using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Geode.Core
{
    /// <summary>需要带请求头 / POST 的简化 HTTP 客户端（账号、API 调用用）。</summary>
    public static class HttpApi
    {
        private static HttpClient _client;
        private static HttpClient _systemProxyClient;
        private static readonly object Sync = new object();

        private static HttpClient Client
        {
            get { return GetClient(Downloader.UseSystemProxy); }
        }

        private static HttpClient GetClient(bool useSystemProxy)
        {
            lock (Sync)
            {
                HttpClient client = useSystemProxy ? _systemProxyClient : _client;
                if (client == null)
                {
                    var handler = new HttpClientHandler
                    {
                        UseProxy = useSystemProxy,
                        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
                        AllowAutoRedirect = true
                    };
                    client = new HttpClient(handler);
                    client.Timeout = TimeSpan.FromSeconds(45);
                    client.DefaultRequestHeaders.UserAgent.ParseAdd(Downloader.UserAgent);
                    if (useSystemProxy) _systemProxyClient = client;
                    else _client = client;
                }
                return client;
            }
        }

        /// <summary>
        /// .NET Framework 在部分系统上默认只启用 Ssl3 / Tls(1.0)，
        /// 会导致不少站点（例如翻译接口）握手直接失败，所以要显式打开 TLS 1.2。
        ///
        /// 注意：TLS 1.3 (0x3000) 只有 Windows 11 / 新版本 .NET 支持。
        /// 在 Win10 上把这个位加进去会让 SChannel 直接报
        /// 「安全包中没有可用的凭证」，**所有 HTTPS 请求全部失败**，
        /// 所以必须按系统版本判断，不能无脑加。
        /// </summary>
        static HttpApi()
        {
            try { System.Net.ServicePointManager.SecurityProtocol |= System.Net.SecurityProtocolType.Tls12; }
            catch { }
            try
            {
                if (Environment.OSVersion.Version.Build >= 22000)   // Windows 11 起才支持 TLS 1.3
                    System.Net.ServicePointManager.SecurityProtocol |= (System.Net.SecurityProtocolType)12288;
            }
            catch { }
        }

        public class Response
        {
            public int Status;
            public string Body;
            public string ContentType;
            public string RequestId;
            public string CorrelationId;
            public string TraceId;
            public Dictionary<string, object> Json;
            public bool Ok { get { return Status >= 200 && Status < 300; } }
        }

        public static Response PostJson(string url, Dictionary<string, object> payload, string bearer, string contentType)
        {
            return PostJsonWithHeaders(url, payload, bearer, contentType, null);
        }

        public static Response PostJson(string url, Dictionary<string, object> payload, string bearer,
            string contentType, bool useSystemProxy)
        {
            return PostJsonWithHeaders(url, payload, bearer, contentType, null, useSystemProxy);
        }

        /// <summary>发送 JSON POST，并允许认证协议附加专用请求头。</summary>
        public static Response PostJsonWithHeaders(string url, Dictionary<string, object> payload, string bearer,
            string contentType, IDictionary<string, string> headers)
        {
            return PostJsonWithHeaders(url, payload, bearer, contentType, headers, null);
        }

        public static Response PostJsonWithHeaders(string url, Dictionary<string, object> payload, string bearer,
            string contentType, IDictionary<string, string> headers, bool useSystemProxy)
        {
            return PostJsonWithHeaders(url, payload, bearer, contentType, headers, (bool?)useSystemProxy);
        }

        private static Response PostJsonWithHeaders(string url, Dictionary<string, object> payload, string bearer,
            string contentType, IDictionary<string, string> headers, bool? useSystemProxy)
        {
            var req = new HttpRequestMessage(HttpMethod.Post, url);
            req.Content = new StringContent(Json.Stringify(payload), Encoding.UTF8,
                contentType ?? "application/json");
            if (!string.IsNullOrEmpty(bearer))
                req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", bearer);
            if (headers != null)
            {
                foreach (KeyValuePair<string, string> header in headers)
                {
                    if (string.IsNullOrWhiteSpace(header.Key) || header.Value == null) continue;
                    req.Headers.TryAddWithoutValidation(header.Key, header.Value);
                }
            }
            return Send(req, useSystemProxy);
        }

        public static Response PostForm(string url, Dictionary<string, string> form)
        {
            return PostForm(url, form, null);
        }

        public static Response PostForm(string url, Dictionary<string, string> form, bool useSystemProxy)
        {
            return PostForm(url, form, (bool?)useSystemProxy);
        }

        private static Response PostForm(string url, Dictionary<string, string> form, bool? useSystemProxy)
        {
            var req = new HttpRequestMessage(HttpMethod.Post, url);
            req.Content = new FormUrlEncodedContent(form);
            return Send(req, useSystemProxy);
        }

        public static Response Get(string url, string bearer)
        {
            return Get(url, bearer, null);
        }

        public static Response Get(string url, string bearer, bool useSystemProxy)
        {
            return Get(url, bearer, (bool?)useSystemProxy);
        }

        internal static Response GetWithTimeout(string url, int timeoutMs)
        {
            using (var req = new HttpRequestMessage(HttpMethod.Get, url))
            using (var cancellation = new CancellationTokenSource())
                return Send(req, null, timeoutMs, cancellation);
        }

        internal static Response PostJsonWithTimeout(string url, Dictionary<string, object> payload, int timeoutMs)
        {
            using (var req = new HttpRequestMessage(HttpMethod.Post, url))
            using (var cancellation = new CancellationTokenSource())
            {
                req.Content = new StringContent(Json.Stringify(payload), Encoding.UTF8, "application/json");
                return Send(req, null, timeoutMs, cancellation);
            }
        }

        internal static async Task<Response> GetJsonAsync(string url, CancellationToken token)
        {
            using (var request = new HttpRequestMessage(HttpMethod.Get, url))
            using (var response = await Client.SendAsync(request, HttpCompletionOption.ResponseContentRead, token).ConfigureAwait(false))
            {
                var result = new Response { Status = (int)response.StatusCode };
                if (result.Ok)
                    result.Json = Json.AsObject(Json.Parse(await response.Content.ReadAsStringAsync().ConfigureAwait(false)));
                return result;
            }
        }

        private static Response Get(string url, string bearer, bool? useSystemProxy)
        {
            var req = new HttpRequestMessage(HttpMethod.Get, url);
            if (!string.IsNullOrEmpty(bearer))
                req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", bearer);
            return Send(req, useSystemProxy);
        }

        public static Response PutJson(string url, Dictionary<string, object> payload, string bearer)
        {
            var req = new HttpRequestMessage(HttpMethod.Put, url);
            req.Content = new StringContent(Json.Stringify(payload), Encoding.UTF8, "application/json");
            if (!string.IsNullOrEmpty(bearer))
                req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", bearer);
            return Send(req);
        }

        public static Response Delete(string url, string bearer)
        {
            var req = new HttpRequestMessage(HttpMethod.Delete, url);
            if (!string.IsNullOrEmpty(bearer))
                req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", bearer);
            return Send(req);
        }

        /// <summary>Minecraft 皮肤接口要求的 multipart/form-data 上传。</summary>
        public static Response PostMultipart(string url, byte[] file, string fileName, string variant, string bearer)
        {
            var content = new MultipartFormDataContent();
            var filePart = new ByteArrayContent(file);
            filePart.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/png");
            content.Add(filePart, "file", string.IsNullOrEmpty(fileName) ? "skin.png" : fileName);
            content.Add(new StringContent(variant ?? "classic"), "variant");
            var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = content };
            if (!string.IsNullOrEmpty(bearer))
                req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", bearer);
            return Send(req);
        }

        private static Response Send(HttpRequestMessage req)
        {
            return Send(req, null);
        }

        private static Response Send(HttpRequestMessage req, bool? useSystemProxy,
            int timeoutMs = 60000, CancellationTokenSource cancellation = null)
        {
            var resp = new Response();
            try
            {
                HttpClient client = useSystemProxy.HasValue ? GetClient(useSystemProxy.Value) : Client;
                var task = client.SendAsync(req, HttpCompletionOption.ResponseContentRead,
                    cancellation == null ? CancellationToken.None : cancellation.Token);
                if (!task.Wait(timeoutMs))
                {
                    // The wait ended, not necessarily the HTTP task. Consume any late
                    // failure (or dispose a response that races with cancellation).
                    _ = task.ContinueWith(completed =>
                    {
                        if (completed.IsFaulted) _ = completed.Exception;
                        else if (completed.Status == TaskStatus.RanToCompletion) completed.Result.Dispose();
                    }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                    if (cancellation == null) throw new TimeoutException("请求超时");
                    cancellation.Cancel();
                    return null;
                }
                using (HttpResponseMessage msg = task.Result)
                {
                    resp.Status = (int)msg.StatusCode;
                    resp.ContentType = msg.Content.Headers.ContentType == null ? "" : msg.Content.Headers.ContentType.MediaType;
                    // Capture distinct, allowlisted diagnostic identifiers only.
                    resp.RequestId = ReadDiagnosticId(msg, "x-ms-request-id", "request-id");
                    resp.CorrelationId = ReadDiagnosticId(msg, "x-ms-correlation-id", "correlation-id");
                    resp.TraceId = ReadDiagnosticId(msg, "x-ms-trace-id", "trace-id");
                    resp.Body = msg.Content.ReadAsStringAsync().Result;
                    resp.Json = ParseResponseObject(resp.Body);
                }
            }
            catch (Exception ex)
            {
                Exception inner = Downloader.Unwrap(ex);
                throw new IOException("网络请求失败：" + inner.Message, inner);
            }
            return resp;
        }

        private static Dictionary<string, object> ParseResponseObject(string body)
        {
            // Array endpoints (e.g. Modrinth versions) parse Body themselves.
            // Avoid building a full object graph only to discard it in AsObject.
            int i = 0;
            while (i < body.Length && char.IsWhiteSpace(body[i])) i++;
            if (i == body.Length || body[i] != '{') return null;
            try { return Json.AsObject(Json.Parse(body)); }
            catch { return null; }
        }

        private static string ReadDiagnosticId(HttpResponseMessage response, params string[] names)
        {
            foreach (string name in names)
                if (response.Headers.TryGetValues(name, out var values))
                    foreach (string value in values)
                        if (Guid.TryParseExact(value, "D", out var id)) return id.ToString("D");
            return null;
        }

        /// <summary>生成离线模式 UUID（与主流启动器一致的 v3 方案）。</summary>
        public static string OfflineUuid(string name) => OfflineIdentity.Standard(name).Replace("-", "");

        public static string DashUuid(string uuid)
        {
            if (string.IsNullOrEmpty(uuid)) return "";
            string u = uuid.Replace("-", "");
            if (u.Length != 32) return uuid;
            return u.Substring(0, 8) + "-" + u.Substring(8, 4) + "-" + u.Substring(12, 4) + "-" + u.Substring(16, 4) + "-" + u.Substring(20, 12);
        }

        public static string RandomToken()
        {
            var bytes = new byte[16];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(bytes);
            return U.Hex(bytes);
        }
    }
}
