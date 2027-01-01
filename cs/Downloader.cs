using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Geode.Core
{
    /// <summary>带 HTTP 状态码的下载异常，用于区分「文件不存在」和「网络故障」。</summary>
    public class HttpStatusException : IOException
    {
        public readonly int Status;
        public readonly TimeSpan? RetryAfter;
        public HttpStatusException(int status, string message) : this(status, message, null) { }
        public HttpStatusException(int status, string message, TimeSpan? retryAfter) : base(message)
        { Status = status; RetryAfter = retryAfter; }
        public bool IsNotFound { get { return Status == 404 || Status == 410; } }
    }

    /// <summary>
    /// 下载引擎：候选源自动回退、断点续传、SHA1 校验、失败重试、元数据磁盘缓存。
    /// 使用 HttpClient（直连 + 系统代理两条通道）。
    /// </summary>
    public static class Downloader
    {
        private static readonly object InitSync = new object();
        private static HttpClient _direct;
        private static HttpClient _proxied;
        private static HttpClient _headerDirect;
        private static HttpClient _headerProxied;
        private static readonly Dictionary<string, HttpClient> TransferClients = new Dictionary<string, HttpClient>();
        private const int IdleTimeoutMs = 45000;

        public static string UserAgent { get { return AppInfo.Name + "/" + AppInfo.Version + " (Minecraft Launcher)"; } }

        /// <summary>单次请求的超时（毫秒）。元数据请求比大文件更敏感，单独给一个更短的窗口。</summary>
        public static int MetaTimeoutMs
        {
            get
            {
                int v = Config.Current.GetInt("metaTimeoutMs", 10000);
                return Math.Max(5000, Math.Min(15000, v));
            }
        }

        /// <summary>建立连接的超时（毫秒）。慢源不该让用户干等一分钟。</summary>
        public static int ConnectionTimeoutMs
        {
            get { return Math.Max(8000, Math.Min(120000, Config.Current.GetInt("connectTimeoutMs", 25000))); }
        }

        private static HttpClient Get(bool proxied)
        {
            lock (InitSync)
            {
                if (_direct == null)
                {
                    // TLS 1.3 只有 Windows 11 / 新版 SChannel 支持；在 Win10 上强开会触发
                    // “安全包中没有可用的凭证”，导致所有 HTTPS 请求直接失败。
                    ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
                    try
                    {
                        if (Environment.OSVersion.Version.Build >= 22000)
                            ServicePointManager.SecurityProtocol |= (SecurityProtocolType)12288;
                    }
                    catch { }
                    ServicePointManager.DefaultConnectionLimit = 128;
                    int workerMin, completionMin;
                    ThreadPool.GetMinThreads(out workerMin, out completionMin);
                    ThreadPool.SetMinThreads(Math.Max(workerMin, 128), Math.Max(completionMin, 128));
                    ServicePointManager.Expect100Continue = false;

                    var dh = new HttpClientHandler();
                    dh.UseProxy = false;
                    dh.AutomaticDecompression = System.Net.DecompressionMethods.GZip | System.Net.DecompressionMethods.Deflate;
                    dh.AllowAutoRedirect = true;
                    _direct = new HttpClient(dh);
                    _direct.Timeout = Timeout.InfiniteTimeSpan;
                    _direct.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);

                    var ph = new HttpClientHandler();
                    ph.UseProxy = true;
                    ph.AutomaticDecompression = System.Net.DecompressionMethods.GZip | System.Net.DecompressionMethods.Deflate;
                    ph.AllowAutoRedirect = true;
                    _proxied = new HttpClient(ph);
                    _proxied.Timeout = Timeout.InfiniteTimeSpan;
                    _proxied.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
                }
            }
            return proxied ? _proxied : _direct;
        }

        public static bool UseSystemProxy { get { return Config.Current.GetBool("useSystemProxy", false); } }
        internal static HttpClient MetadataClient { get { return Get(UseSystemProxy); } }
        internal static HttpClient TransferClient { get { return GetTransfer(UseSystemProxy, false); } }
        internal static HttpClient TransferClientFor(bool useSystemProxy, bool allowRedirect = true) { return GetTransfer(useSystemProxy, !allowRedirect); }
        private static HttpClient GetTransfer(bool useProxy, bool authenticated)
        {
            Get(useProxy); // Retain shared TLS, thread-pool and connection initialization.
            lock (InitSync)
            {
                string key = useProxy + "|" + authenticated;
                HttpClient client;
                if (!TransferClients.TryGetValue(key, out client))
                {
                    // HTTP Range addresses representation bytes. Automatic gzip
                    // decompression would make persisted offsets ambiguous.
                    var handler = new HttpClientHandler { UseProxy = useProxy, AllowAutoRedirect = !authenticated,
                        AutomaticDecompression = DecompressionMethods.None };
                    client = new HttpClient(new AbortableFileTransport(handler, useProxy, !authenticated)) { Timeout = Timeout.InfiniteTimeSpan };
                    client.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
                    TransferClients[key] = client;
                }
                return client;
            }
        }
        internal static bool[] TransferProxyModes(bool preferSystemProxyWhenUnspecified)
        {
            // An explicitly stored choice remains authoritative. For Modrinth
            // artifacts, a configured Windows proxy is the default first route;
            // other downloads keep their existing direct-first behavior.
            object storedPreference = Config.Current.Get("useSystemProxy", null);
            return ResolveTransferProxyModes(UseSystemProxy, storedPreference != null, ProxyConfigured(), preferSystemProxyWhenUnspecified);
        }

        internal static bool[] ResolveTransferProxyModes(bool useProxyPreference, bool hasPreference, bool proxyConfigured, bool preferSystemProxyWhenUnspecified)
        {
            bool preferred = hasPreference ? useProxyPreference : (proxyConfigured && preferSystemProxyWhenUnspecified);
            if (preferred || proxyConfigured) return new[] { preferred, !preferred };
            return new[] { false };
        }

        // Secret-bearing downloads must not follow redirects: redirect targets may be
        // outside the authenticated service and must never receive the API key.
        internal static HttpClient TransferClientWithHeaders { get { return GetTransfer(UseSystemProxy, true); } }

        private static HttpClient GetWithHeaders(bool proxied)
        {
            lock (InitSync)
            {
                if (_headerDirect == null)
                {
                    var directHandler = new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false,
                        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate };
                    var proxyHandler = new HttpClientHandler { UseProxy = true, AllowAutoRedirect = false,
                        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate };
                    _headerDirect = new HttpClient(directHandler) { Timeout = Timeout.InfiniteTimeSpan };
                    _headerProxied = new HttpClient(proxyHandler) { Timeout = Timeout.InfiniteTimeSpan };
                    _headerDirect.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
                    _headerProxied.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
                }
            }
            return proxied ? _headerProxied : _headerDirect;
        }

        private static void AddCurseForgeKey(HttpRequestMessage request, string key)
        {
            var uri = request.RequestUri;
            if (uri == null || !uri.IsAbsoluteUri || uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort
                || uri.Host != "api.curseforge.com" || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0
                || !uri.AbsolutePath.StartsWith("/v1/", StringComparison.Ordinal)
                || string.IsNullOrWhiteSpace(key) || key.Length > 512 || Array.Exists(key.ToCharArray(), char.IsControl))
                throw new InvalidOperationException("CurseForge 凭据或请求目标无效");
            request.Headers.Add("x-api-key", key);
        }

        internal static void ValidateCurseForgeUrl(string value)
        {
            Uri uri;
            if (!Uri.TryCreate(value, UriKind.Absolute, out uri) || uri.Scheme != Uri.UriSchemeHttps
                || !uri.IsDefaultPort || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0
                || !(uri.Host.Equals("api.curseforge.com", StringComparison.OrdinalIgnoreCase)
                    || uri.Host.EndsWith(".curseforge.com", StringComparison.OrdinalIgnoreCase)
                    || uri.Host.Equals("curseforge.com", StringComparison.OrdinalIgnoreCase)
                    || uri.Host.EndsWith(".forgecdn.net", StringComparison.OrdinalIgnoreCase)
                    || (uri.Host.Equals("mod.mcimirror.top", StringComparison.OrdinalIgnoreCase)
                        && uri.AbsolutePath.StartsWith("/files/", StringComparison.Ordinal))))
                throw new InvalidOperationException("CurseForge 返回了非受信任的下载地址");
        }

        /// <summary>
        /// 是否属于"这条通道不通"（换直连/代理可能就好），而不是服务端明确拒绝。
        /// 403/404/429 这类确定性结果不应再换通道重试。
        /// </summary>
        private static bool IsRouteFailure(Exception error)
        {
            if (error == null) return false;
            if (error is HttpRequestException || error is System.Net.WebException
                || error is System.Net.Sockets.SocketException) return true;
            return error.InnerException != null && IsRouteFailure(error.InnerException);
        }

        // Import-only route: callers can validate each response before trying another endpoint.
        internal static async Task<string> CurseForgeImportMetadataAsync(string endpoint, string apiKey,
            bool official, long batchFileId, CancellationToken ct)
        {
            if (!endpoint.StartsWith("/v1/mods/", StringComparison.Ordinal) || endpoint.Contains(".."))
                throw new InvalidOperationException("CurseForge 元数据接口地址无效");
            string host = official ? "https://api.curseforge.com" : "https://mod.mcimirror.top/curseforge";
            using (var slot = await FileTransfer.AcquireRequestSlotAsync(ct).ConfigureAwait(false))
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                timeout.CancelAfter(MetaTimeoutMs);
                // 直连与系统代理各试一次：镜像站经常只有其中一条通道可达，
                // 固定走直连时整包都会以「发送请求时出错」失败。
                Exception transport = null;
                foreach (bool proxied in TransferProxyModes(true))
                {
                    using (var request = new HttpRequestMessage(batchFileId > 0 ? HttpMethod.Post : HttpMethod.Get,
                        host + (batchFileId > 0 ? "/v1/mods/files" : endpoint)))
                    {
                        if (official) AddCurseForgeKey(request, apiKey);
                        if (batchFileId > 0) request.Content = new StringContent("{\"fileIds\":["
                            + batchFileId.ToString(System.Globalization.CultureInfo.InvariantCulture) + "]}", System.Text.Encoding.UTF8, "application/json");
                        try
                        {
                            using (var response = await GetWithHeaders(proxied).SendAsync(request,
                                HttpCompletionOption.ResponseContentRead, timeout.Token).ConfigureAwait(false))
                            {
                                if (!response.IsSuccessStatusCode)
                                    throw CreateHttpStatusException(response, official ? "CurseForge 官方 API" : "MCIM CurseForge");
                                return await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                            }
                        }
                        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
                        { throw new TimeoutException((official ? "CurseForge 官方 API" : "MCIM CurseForge") + " 请求超时", ex); }
                        catch (HttpStatusException) { throw; }
                        catch (Exception ex) when (IsRouteFailure(ex)) { ct.ThrowIfCancellationRequested(); transport = ex; }
                    }
                }
                throw transport ?? new IOException("CurseForge 元数据请求失败");
            }
        }

        internal static Task<string> CurseForgeFingerprintAsync(uint fingerprint, string apiKey, CancellationToken ct)
            => CurseForgeFingerprintsAsync(new[] { fingerprint }, apiKey, ct);

        internal static async Task<string> CurseForgeFingerprintsAsync(uint[] fingerprints, string apiKey, CancellationToken ct)
        {
            if (fingerprints == null || fingerprints.Length == 0 || fingerprints.Length > 40)
                throw new ArgumentException("CurseForge 文件指纹批次无效");
            bool official = !string.IsNullOrWhiteSpace(apiKey);
            string host = official ? "https://api.curseforge.com" : "https://mod.mcimirror.top/curseforge";
            using (await FileTransfer.AcquireRequestSlotAsync(ct).ConfigureAwait(false))
            using (var request = new HttpRequestMessage(HttpMethod.Post, host + "/v1/fingerprints/432"))
            {
                if (official) AddCurseForgeKey(request, apiKey);
                string values = string.Join(",", fingerprints.Distinct().Select(n => n.ToString(System.Globalization.CultureInfo.InvariantCulture)));
                request.Content = new StringContent("{\"fingerprints\":[" + values + "]}", Encoding.UTF8, "application/json");
                Get(UseSystemProxy); // initialize TLS defaults before the no-redirect client
                using (var response = await GetWithHeaders(UseSystemProxy).SendAsync(request, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false))
                {
                    if (!response.IsSuccessStatusCode) throw CreateHttpStatusException(response, "CurseForge");
                    return await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                }
            }
        }

        internal static Task<string> CurseForgeGetString(string url, string apiKey, CancellationToken ct)
            => ReadCurseForgeMetadataAsync(url, apiKey, ct);

        internal static Task<string> CurseForgeSearchGetString(string url, string apiKey, CancellationToken ct)
            => ReadCurseForgeInteractiveAsync(url, apiKey, ct);

        private static string CurseForgeMetadataMirror(string url)
        {
            ValidateCurseForgeUrl(url);
            Uri endpoint = new Uri(url);
            if (endpoint.Host != "api.curseforge.com" || !endpoint.AbsolutePath.StartsWith("/v1/mods/", StringComparison.Ordinal))
                throw new InvalidOperationException("CurseForge 元数据接口地址无效");
            return "https://mod.mcimirror.top/curseforge" + endpoint.PathAndQuery;
        }

        private static async Task<string> ReadCurseForgeInteractiveAsync(string url, string apiKey, CancellationToken ct)
        {
            string mirror = CurseForgeMetadataMirror(url);
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                deadline.CancelAfter(TimeSpan.FromSeconds(7));
                var routes = TransferProxyModes(true);
                var candidates = new List<Func<CancellationToken, Task<string>>>();
                if (!string.IsNullOrWhiteSpace(apiKey) && apiKey.Length <= 512)
                {
                    // Prefer the configured route for the authenticated endpoint.
                    // Hedge against a slow direct/proxy connection or stalled mirror.
                    candidates.Add(token => ReadCurseForgeInteractiveRoute(url, apiKey, routes[0], token));
                    candidates.Add(token => ReadCurseForgeInteractiveRoute(mirror, null, routes[0], token));
                    if (routes.Length > 1) candidates.Add(token => ReadCurseForgeInteractiveRoute(url, apiKey, routes[1], token));
                }
                else
                {
                    candidates.Add(token => ReadCurseForgeInteractiveRoute(mirror, null, routes[0], token));
                    if (routes.Length > 1) candidates.Add(token => ReadCurseForgeInteractiveRoute(mirror, null, routes[1], token));
                }
                try { return await ReadFirstMetadataAsync(candidates, 500, deadline.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                { throw new TimeoutException("CurseForge 元数据请求超时"); }
            }
        }

        private static async Task<string> ReadCurseForgeInteractiveRoute(string url, string key, bool proxy, CancellationToken token)
        {
            using (var slot = await FileTransfer.AcquireRequestSlotAsync(token).ConfigureAwait(false))
            using (var request = new HttpRequestMessage(HttpMethod.Get, url))
            {
                if (key != null) AddCurseForgeKey(request, key);
                // The header client never follows redirects, on either route.
                using (var response = await GetWithHeaders(proxy).SendAsync(request, HttpCompletionOption.ResponseContentRead, token).ConfigureAwait(false))
                {
                    if (!response.IsSuccessStatusCode)
                        throw CreateHttpStatusException(response, key == null ? "MCIM CurseForge" : "CurseForge API");
                    return await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                }
            }
        }

        internal static async Task<string> ReadFirstMetadataAsync(IList<Func<CancellationToken, Task<string>>> routes, int staggerMs, CancellationToken token)
        {
            using (var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                var pending = new List<Task<string>>();
                var canceled = Task.Delay(Timeout.Infinite, lifetime.Token);
                int next = 0;
                Exception last = null;
                Task delay = null;
                try
                {
                    while (pending.Count > 0 || next < routes.Count)
                    {
                        token.ThrowIfCancellationRequested();
                        if (pending.Count == 0 || (delay?.IsCompleted == true && next < routes.Count))
                        {
                            pending.Add(routes[next++](lifetime.Token));
                            delay = next < routes.Count ? Task.Delay(staggerMs, lifetime.Token) : null;
                        }
                        var waits = pending.Cast<Task>().Concat(new[] { canceled });
                        if (delay != null) waits = waits.Concat(new[] { delay });
                        var ready = await Task.WhenAny(waits).ConfigureAwait(false);
                        token.ThrowIfCancellationRequested();
                        if (ready == delay) continue;
                        var attempt = (Task<string>)ready;
                        pending.Remove(attempt);
                        try { return await attempt.ConfigureAwait(false); }
                        catch (Exception ex) { last = ex; }
                    }
                    throw new IOException("CurseForge 元数据不可用" + (last == null ? "" : "：" + last.Message), last);
                }
                finally
                {
                    lifetime.Cancel();
                    foreach (var task in pending)
                        _ = task.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None,
                            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                }
            }
        }

        private static async Task<string> ReadCurseForgeMetadataAsync(string url, string apiKey, CancellationToken ct)
        {
            string mirror = CurseForgeMetadataMirror(url);
            Exception mirrorError = null;
            try
            {
                using (var mirrorBudget = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    using (var slot = await FileTransfer.AcquireRequestSlotAsync(mirrorBudget.Token).ConfigureAwait(false))
                    using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(mirrorBudget.Token))
                    {
                        timeout.CancelAfter(MetaTimeoutMs);
                        Exception transport = null;
                        foreach (bool proxied in TransferProxyModes(true))
                        {
                            using (var request = new HttpRequestMessage(HttpMethod.Get, mirror))
                            {
                                try
                                {
                                    using (var response = await GetWithHeaders(proxied).SendAsync(request, HttpCompletionOption.ResponseContentRead, timeout.Token).ConfigureAwait(false))
                                    {
                                        if (!response.IsSuccessStatusCode)
                                            throw CreateHttpStatusException(response, "MCIM CurseForge");
                                        return await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                                    }
                                }
                                catch (HttpStatusException) { throw; }
                                catch (Exception ex) when (IsRouteFailure(ex)) { mirrorBudget.Token.ThrowIfCancellationRequested(); transport = ex; }
                            }
                        }
                        if (transport != null) throw transport;
                    }
                }
            }
            catch (Exception ex) { ct.ThrowIfCancellationRequested(); mirrorError = ex; }
            if (string.IsNullOrWhiteSpace(apiKey))
            {
                HttpStatusException mirrorStatus = FindHttpStatusException(mirrorError);
                if (mirrorStatus != null) throw new HttpStatusException(mirrorStatus.Status,
                    "CurseForge 数据请求失败：" + mirrorStatus.Message + "。请稍后重试。", mirrorStatus.RetryAfter);
                throw new IOException("CurseForge 数据请求失败：" + mirrorError.Message + "。请稍后重试。", mirrorError);
            }
            if (apiKey.Length > 512) throw new InvalidOperationException("CurseForge API Key 无效");
            Exception last = null;
            foreach (bool proxy in new[] { false, true })
            {
                if (proxy && !UseSystemProxy && !ProxyConfigured()) continue;
                try
                {
                    using (var slot = await FileTransfer.AcquireRequestSlotAsync(ct).ConfigureAwait(false))
                    using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
                    using (var request = new HttpRequestMessage(HttpMethod.Get, url))
                    {
                        timeout.CancelAfter(MetaTimeoutMs);
                        AddCurseForgeKey(request, apiKey);
                        using (var response = await GetWithHeaders(proxy).SendAsync(request, HttpCompletionOption.ResponseContentRead, timeout.Token).ConfigureAwait(false))
                        {
                            if ((int)response.StatusCode >= 300 && (int)response.StatusCode < 400)
                                throw new IOException("CurseForge API 返回重定向；为保护 API Key 已拒绝跟随");
                            if (!response.IsSuccessStatusCode)
                                throw CreateHttpStatusException(response, "CurseForge API");
                            return await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                        }
                    }
                }
                catch (Exception ex)
                {
                    ct.ThrowIfCancellationRequested(); last = ex;
                    HttpStatusException routeStatus = FindHttpStatusException(ex);
                    // Authentication, absent files and rate limits are deterministic; changing
                    // proxy routes immediately only repeats the same rejected request.
                    if (routeStatus != null && (routeStatus.Status == 403 || routeStatus.Status == 404
                        || routeStatus.Status == 410 || routeStatus.Status == 429)) break;
                }
            }
            HttpStatusException status = FindHttpStatusException(last);
            if (status != null) throw new HttpStatusException(status.Status,
                "CurseForge API 请求失败：" + status.Message, status.RetryAfter);
            throw new IOException("CurseForge API 请求失败：" + (last == null ? "网络错误" : last.Message), last);
        }

        private static HttpStatusException CreateHttpStatusException(HttpResponseMessage response, string source)
        {
            TimeSpan? retryAfter = null;
            try
            {
                if (response.Headers.RetryAfter != null)
                {
                    if (response.Headers.RetryAfter.Delta.HasValue) retryAfter = response.Headers.RetryAfter.Delta.Value;
                    else if (response.Headers.RetryAfter.Date.HasValue)
                    {
                        TimeSpan delta = response.Headers.RetryAfter.Date.Value - DateTimeOffset.UtcNow;
                        if (delta > TimeSpan.Zero) retryAfter = delta;
                    }
                }
            }
            catch { }
            return new HttpStatusException((int)response.StatusCode,
                source + " 请求失败（HTTP " + (int)response.StatusCode + " " + response.ReasonPhrase + "）", retryAfter);
        }

        internal static HttpStatusException FindHttpStatusException(Exception error)
        {
            for (Exception current = error; current != null; current = current.InnerException)
            {
                var status = current as HttpStatusException;
                if (status != null) return status;
            }
            return null;
        }

        /// <summary>构造候选 URL 列表：当前源优先，官方源作为兜底。</summary>
        private static List<string> Candidates(string url, string officialUrl)
        {
            var list = new List<string>();
            if (!string.IsNullOrEmpty(url)) list.Add(url);
            if (!string.IsNullOrEmpty(officialUrl) && !list.Contains(officialUrl)) list.Add(officialUrl);
            return list;
        }

        #region 文本 / JSON

        // 同一版本元数据地址的直连和代理共用超时预算。HTTP 错误由上层换源，
        // 只有连接失败才换通道，避免单个坏域名反复拖住整合包安装。
        internal static async Task<string> ReadVersionMetadataAsync(string url, CancellationToken ct)
        {
            using var slot = await FileTransfer.AcquireRequestSlotAsync(ct).ConfigureAwait(false);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(Math.Min(8000, MetaTimeoutMs));
            var modes = TransferProxyModes(false);
            for (int i = 0; ; i++)
            {
                try
                {
                    using var timing = DownloadPerformance.Measure("metadata.request|" + MirrorPool.HostOf(url)
                        + (modes[i] ? "|proxy" : "|direct"));
                    using var response = await Get(modes[i]).GetAsync(url, timeout.Token).ConfigureAwait(false);
                    if (!response.IsSuccessStatusCode) throw CreateHttpStatusException(response, "Minecraft");
                    return await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                }
                catch (Exception ex) when (i + 1 < modes.Length && IsRouteFailure(ex))
                {
                    timeout.Token.ThrowIfCancellationRequested();
                }
            }
        }

        // ResponseContentRead includes the body. Pass cancellation to the actual send as
        // well as the synchronous wait: some .NET Framework transports finish aborting
        // after the deadline. The caller or the continuation always owns the result.
        private static HttpResponseMessage SendBuffered(HttpClient client, HttpRequestMessage request,
            int timeoutMs, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(timeoutMs);
            var send = client.SendAsync(request, HttpCompletionOption.ResponseContentRead, deadline.Token);
            try
            {
                send.Wait(deadline.Token);
                return send.GetAwaiter().GetResult();
            }
            catch (OperationCanceledException)
            {
                _ = send.ContinueWith(done =>
                {
                    if (done.IsFaulted) _ = done.Exception;
                    else if (done.Status == TaskStatus.RanToCompletion) done.Result.Dispose();
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                ct.ThrowIfCancellationRequested();
                throw new TimeoutException("请求超时");
            }
            catch (AggregateException) when (deadline.IsCancellationRequested)
            {
                // Wait observed a terminal fault/cancellation before the wait was interrupted.
                ct.ThrowIfCancellationRequested();
                throw new TimeoutException("请求超时");
            }
        }

        public static string GetString(string url, string officialUrl, Job job)
        { return GetString(url, officialUrl, job, CancellationToken.None); }

        /// <summary>可由启动准备流程取消的元数据请求。</summary>
        public static string GetString(string url, string officialUrl, Job job, CancellationToken cancellationToken)
        {
            using var performance = DownloadPerformance.Measure("metadata.total");
            using var linkedCancellation = job == null ? null
                : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, job.CancellationToken);
            CancellationToken ct = linkedCancellation == null ? cancellationToken : linkedCancellation.Token;
            Exception last = null;
            int timeout = MetaTimeoutMs;
            foreach (string candidate in Candidates(url, officialUrl))
            {
                ct.ThrowIfCancellationRequested();
                // 先用直连；直连失败再尝试系统代理（而不是无条件两次，否则超时会翻倍）
                for (int mode = 0; mode < 2; mode++)
                {
                    ct.ThrowIfCancellationRequested();
                    bool proxy = mode == 1;
                    if (proxy && !UseSystemProxy && ProxyConfigured() == false) continue;
                    try
                    {
                        using var slot = FileTransfer.AcquireRequestSlotAsync(ct).GetAwaiter().GetResult();
                        using var requestTiming = DownloadPerformance.Measure("metadata.request|" + (MirrorPool.HostOf(candidate) ?? "unknown") + "|" + (proxy ? "proxy" : "direct"));
                        using (var req = new HttpRequestMessage(HttpMethod.Get, candidate))
                        {
                            req.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
                            using (var resp = SendBuffered(Get(proxy), req, timeout, ct))
                            {
                                if (!resp.IsSuccessStatusCode) throw new HttpRequestException("HTTP " + (int)resp.StatusCode + " " + resp.ReasonPhrase + " :: " + candidate);
                                return resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        ct.ThrowIfCancellationRequested();
                        DownloadPerformance.Count("metadata.failure|" + (MirrorPool.HostOf(candidate) ?? "unknown"));
                        last = Unwrap(ex);
                        Log.Warn("请求失败（" + (proxy ? "代理" : "直连") + "）：" + candidate + " → " + last.Message);
                    }
                }
            }
            throw last ?? new Exception("无可用的下载地址：" + url);
        }

        /// <summary>本机是否配置了系统代理。</summary>
        public static bool ProxyConfigured()
        {
            try
            {
                using (var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Internet Settings"))
                {
                    if (key == null) return false;
                    object enabled = key.GetValue("ProxyEnable");
                    object server = key.GetValue("ProxyServer");
                    object autoDetect = key.GetValue("AutoDetect");
                    object autoConfig = key.GetValue("AutoConfigURL");
                    return (enabled != null && Convert.ToInt32(enabled) == 1 && server != null)
                        || (autoDetect != null && Convert.ToInt32(autoDetect) == 1)
                        || (autoConfig != null && !string.IsNullOrWhiteSpace(Convert.ToString(autoConfig)));
                }
            }
            catch { return false; }
        }

        /// <summary>获取 JSON，带磁盘缓存与离线回退。</summary>
        public static Dictionary<string, object> GetJson(string url, string officialUrl, bool forceRefresh, int maxAgeMinutes, Job job)
        {
            string cacheFile = Path.Combine(Paths.MetaCacheDir, U.Sha1Hex(url) + ".json");
            bool fresh = false;
            if (!forceRefresh && File.Exists(cacheFile))
            {
                TimeSpan age = DateTime.UtcNow - File.GetLastWriteTimeUtc(cacheFile);
                fresh = age.TotalMinutes < maxAgeMinutes;
            }
            if (fresh)
            {
                try
                {
                    var cached = Json.AsObject(Json.Parse(File.ReadAllText(cacheFile)));
                    if (cached != null) { DownloadPerformance.Count("metadata.cache-hit"); return cached; }
                }
                catch { }
            }
            string text = null;
            try
            {
                text = GetString(url, officialUrl, job);
                var obj = Json.AsObject(Json.Parse(text));
                if (obj == null) throw new JsonException("返回值不是 JSON 对象");
                try { U.WriteAllText(cacheFile, text); } catch { }
                return obj;
            }
            catch (Exception ex)
            {
                if (File.Exists(cacheFile))
                {
                    Log.Warn("网络获取失败，改用本地缓存：" + url + " → " + ex.Message);
                    try
                    {
                        var cached = Json.AsObject(Json.Parse(File.ReadAllText(cacheFile)));
                        if (cached != null) return cached;
                    }
                    catch { }
                }
                throw;
            }
        }

        // Write to a caller-owned temporary file. Don't buffer large audio/cover
        // responses in HttpClient and then duplicate them as a managed byte array.
        internal static async Task DownloadMediaAsync(string url, string temp, long limit)
        {
            var buffer = new byte[32 * 1024];
            foreach (bool proxy in new[] { false, true })
            {
                try
                {
                    using (var timeout = new CancellationTokenSource(60000))
                    using (var response = await Get(proxy).GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false))
                    {
                        response.EnsureSuccessStatusCode();
                        long? length = response.Content.Headers.ContentLength;
                        if (length <= 0 || length > limit) throw new InvalidDataException("音乐资源大小无效");
                        using (var input = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                        using (timeout.Token.Register(input.Dispose))
                        using (var output = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 4096, true))
                        {
                            int count;
                            while ((count = await input.ReadAsync(buffer, 0, buffer.Length, timeout.Token).ConfigureAwait(false)) > 0)
                            {
                                if (output.Position + count > limit) throw new InvalidDataException("音乐资源过大");
                                await output.WriteAsync(buffer, 0, count, timeout.Token).ConfigureAwait(false);
                            }
                            timeout.Token.ThrowIfCancellationRequested();
                            if (output.Position == 0 || (length.HasValue && output.Position != length.Value))
                                throw new IOException("音乐资源不完整");
                        }
                    }
                    return;
                }
                catch (Exception ex) when (!proxy && (IsRouteFailure(ex) || ex is IOException
                    || ex is OperationCanceledException || ex is ObjectDisposedException)) { }
            }
        }

        public static byte[] GetBytes(string url, string officialUrl, Job job)
        {
            var ct = job == null ? CancellationToken.None : job.CancellationToken;
            Exception last = null;
            foreach (string candidate in Candidates(url, officialUrl))
            {
                foreach (bool proxy in new[] { false, true })
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        using (var req = new HttpRequestMessage(HttpMethod.Get, candidate))
                        using (var response = SendBuffered(Get(proxy), req, 60000, ct))
                        {
                            response.EnsureSuccessStatusCode();
                            return response.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
                        }
                    }
                    catch (Exception ex)
                    {
                        ct.ThrowIfCancellationRequested();
                        last = Unwrap(ex);
                    }
                }
            }
            throw last ?? new Exception("下载失败：" + url);
        }

        #endregion

        #region 文件下载

        /// <summary>
        /// 下载单个文件到 dest。支持断点续传与 SHA1 校验。
        /// </summary>
        /// <summary>
        /// 下载单个文件到 dest。支持多候选地址（镜像池）、断点续传、SHA1 校验与失败重试。
        /// 传入 candidates 时优先按其顺序尝试；否则用 url/officialUrl 生成。
        /// </summary>
        public static void DownloadFile(string url, string officialUrl, string dest, string expectedSha1, long expectedSize, Job job, bool countProgress)
        {
            DownloadFile(new List<string>(new[] { url, officialUrl }), dest, expectedSha1, expectedSize, job, countProgress, null);
        }

        public static void DownloadFile(IList<string> candidates, string dest, string expectedSha1, long expectedSize, Job job, bool countProgress, IList<string> retainedOrder)
        {
            DownloadFileAsync(candidates, dest, expectedSha1, expectedSize, job, countProgress, retainedOrder)
                .GetAwaiter().GetResult();
        }

        public static async Task<long> DownloadFileAsync(IList<string> candidates, string dest, string expectedSha1,
            long expectedSize, Job job, bool countProgress, IList<string> retainedOrder, Action<long> progressOverride = null,
            CancellationToken? cancellationToken = null)
        {
            if (countProgress && job != null && expectedSize > 0)
                job.AddFileTotalBytes(expectedSize);
            int reportedUnknownSize = 0;
            Action<long> reportUnknownSize = discovered =>
            {
                if (countProgress && job != null && expectedSize <= 0 && discovered > 0
                    && Interlocked.CompareExchange(ref reportedUnknownSize, 1, 0) == 0)
                    job.AddFileTotalBytes(discovered);
            };
            long bytes = await FileTransfer.DownloadAsync(candidates, dest, expectedSha1, expectedSize,
                n => { if (job != null) job.Pump(); if (countProgress) { if (progressOverride != null) progressOverride(n); else if (job != null) job.AddBytes(n); } },
                cancellationToken ?? (job == null ? CancellationToken.None : job.CancellationToken), null, reportUnknownSize).ConfigureAwait(false);
            // 落盘校验：分片下载失败、连接中断等情况会在目标位置留下 0 字节文件。
            // 旧逻辑只检查"文件是否存在"，于是后续所有步骤都把它当成已装好，
            // 直到启动时才在 mixin/类加载阶段莫名崩溃（例如 Forge 的 *-client.jar 为空）。
            if (U.FileSize(dest) <= 0)
            {
                try { if (File.Exists(dest)) File.Delete(dest); } catch { }
                throw new IOException("下载失败：文件为空（" + ShortUrl(candidates != null && candidates.Count > 0 ? candidates[0] : "") + "）");
            }
            if (countProgress && job != null && expectedSize <= 0
                && Interlocked.CompareExchange(ref reportedUnknownSize, 1, 0) == 0)
                job.AddFileTotalBytes(bytes > 0 ? bytes : Math.Max(0, U.FileSize(dest)));
            if (countProgress && job != null) job.AddFile(bytes == 0 ? Math.Max(0, U.FileSize(dest)) : 0);
            return bytes;
        }

        public static string ShortUrl(string url)
        {
            if (string.IsNullOrEmpty(url)) return "";
            int idx = url.IndexOf("://", StringComparison.Ordinal);
            string s = idx >= 0 ? url.Substring(idx + 3) : url;
            return s.Length <= 64 ? s : s.Substring(0, 61) + "…";
        }

        #endregion

        #region 并行

        /// <summary>受限并行执行；任一失败即取消其余任务并抛出首个异常。</summary>
        public static void RunParallel<T>(IList<T> items, Action<T> action, int maxDegree, Job job)
        {
            using var performance = DownloadPerformance.Measure("batch.total");
            long queuedAt = DownloadPerformance.Now;
            if (items == null || items.Count == 0) return;
            if (maxDegree < 1) maxDegree = 1;
            var failures = new ConcurrentQueue<Exception>();
            var cancel = new CancellationTokenSource();
            int index = -1;
            int workerCount = Math.Min(maxDegree, items.Count);
            var threads = new List<Thread>();
            for (int w = 0; w < workerCount; w++)
            {
                var t = new Thread(() =>
                {
                    while (true)
                    {
                        if (cancel.IsCancellationRequested) return;
                        int i = Interlocked.Increment(ref index);
                        if (i >= items.Count) return;
                        DownloadPerformance.End("wait.batch-dispatch", queuedAt);
                        try
                        {
                            if (job != null) job.Pump();
                            action(items[i]);
                        }
                        catch (OperationCanceledException)
                        {
                            cancel.Cancel();
                            return;
                        }
                        catch (Exception ex)
                        {
                            failures.Enqueue(Unwrap(ex));
                            cancel.Cancel();
                            return;
                        }
                    }
                });
                t.IsBackground = true;
                t.Start();
                threads.Add(t);
            }
            foreach (Thread t in threads) t.Join();
            if (job != null && job.IsCancelled) throw new OperationCanceledException("任务已取消");
            Exception first;
            if (failures.TryDequeue(out first)) throw first;
        }

        #endregion

        public static Exception Unwrap(Exception ex)
        {
            var agg = ex as AggregateException;
            if (agg != null)
            {
                var flat = agg.Flatten();
                if (flat.InnerExceptions.Count > 0) return Unwrap(flat.InnerExceptions[0]);
            }
            if (ex is TaskCanceledException) return new TimeoutException("请求超时");
            if (ex.InnerException != null && (ex is HttpRequestException || ex is System.Net.WebException))
                return Unwrap(ex.InnerException);
            return ex;
        }
    }
}
