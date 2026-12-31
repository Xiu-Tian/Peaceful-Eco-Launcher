using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace Pel
{
    /// <summary>JSON 读写（用 .NET Framework 自带的 JavaScriptSerializer，零第三方依赖）</summary>
    internal static class Json
    {
        private static readonly JavaScriptSerializer Ser = new JavaScriptSerializer { MaxJsonLength = int.MaxValue, RecursionLimit = 200 };

        public static object Parse(string text)
        {
            if (string.IsNullOrEmpty(text)) return null;
            return Ser.DeserializeObject(text);
        }

        public static string Stringify(object value)
        {
            return Ser.Serialize(value);
        }

        public static Dictionary<string, object> Obj(object v)
        {
            return v as Dictionary<string, object>;
        }

        public static object[] Arr(object v)
        {
            var a = v as object[];
            if (a != null) return a;
            var al = v as ArrayList;
            if (al != null) return al.ToArray();
            // Geode.Core.Json / JavaScriptSerializer 都可能把数组解析成 List<object>，
            // 这里不能只认 object[]，否则 profile 的 skins/capes 会被错误地读成空数组。
            if (v is IEnumerable && !(v is string))
            {
                var list = new List<object>();
                foreach (object item in (IEnumerable)v) list.Add(item);
                return list.ToArray();
            }
            return new object[0];
        }

        public static string Str(object o, string fallback = null)
        {
            if (o == null) return fallback;
            return o as string ?? Convert.ToString(o, CultureInfo.InvariantCulture) ?? fallback;
        }

        public static long Long(object o, long fallback = 0)
        {
            if (o == null) return fallback;
            try { return Convert.ToInt64(o, CultureInfo.InvariantCulture); } catch { return fallback; }
        }

        public static double Num(object o, double fallback = 0)
        {
            if (o == null) return fallback;
            try { return Convert.ToDouble(o, CultureInfo.InvariantCulture); } catch { return fallback; }
        }

        public static bool Bool(object o, bool fallback = false)
        {
            if (o == null) return fallback;
            if (o is bool) return (bool)o;
            try { return Convert.ToBoolean(o, CultureInfo.InvariantCulture); } catch { return fallback; }
        }

        /// <summary>安全取多层字段：Pick(obj, "downloads", "client", "url")</summary>
        public static object Pick(object root, params string[] path)
        {
            object cur = root;
            foreach (var key in path)
            {
                var d = Obj(cur);
                if (d == null) return null;
                if (!d.ContainsKey(key)) return null;
                cur = d[key];
            }
            return cur;
        }

        public static Dictionary<string, object> NewObj()
        {
            return new Dictionary<string, object>();
        }
    }

    /// <summary>HTTP：带重试的取文本 / 取 JSON / 下载文件（含 sha1 校验）</summary>
    internal static class Net
    {
        /// <summary>BMCLAPI 镜像站（bangbang93 维护的国内镜像）</summary>
        public const string Bmcl = "https://bmclapi2.bangbang93.com";

        /// <summary>最近一次实际成功的 URL，用于日志排查</summary>
        public static string LastUrl = "";

        private static readonly HttpClient Client = CreateClient();

        /// <summary>把官方地址映射成 BMCLAPI 上的对应路径；不认识的域名原样返回</summary>
        public static string Mirrored(string url)
        {
            if (string.IsNullOrEmpty(url)) return url;
            if (url.StartsWith(Bmcl, StringComparison.OrdinalIgnoreCase)) return url;

            var m = System.Text.RegularExpressions.Regex.Match(url, "^https?://[^/]+");
            if (!m.Success) return url;
            var host = m.Value;
            var path = url.Substring(host.Length);

            // 注意顺序：libraries / resources 的完整域名也以 minecraft.net 结尾，必须放在前面判断
            if (host.EndsWith("libraries.minecraft.net", StringComparison.OrdinalIgnoreCase))
                return Bmcl + "/maven" + path;

            if (host.EndsWith("resources.download.minecraft.net", StringComparison.OrdinalIgnoreCase))
                return Bmcl + "/assets" + path;

            if (host.EndsWith("maven.neoforged.net", StringComparison.OrdinalIgnoreCase) && path.StartsWith("/releases/"))
                return Bmcl + "/maven/" + path.Substring("/releases/".Length);
            if (host.EndsWith("maven.minecraftforge.net", StringComparison.OrdinalIgnoreCase))
                return Bmcl + "/maven" + path;

            // 元数据 / 版本清单 / 版本 json / 客户端与服务端 jar
            if (host.EndsWith("launchermeta.mojang.com", StringComparison.OrdinalIgnoreCase) ||
                host.EndsWith("piston-meta.mojang.com", StringComparison.OrdinalIgnoreCase) ||
                host.EndsWith("launcher.mojang.com", StringComparison.OrdinalIgnoreCase) ||
                host.EndsWith("piston-data.mojang.com", StringComparison.OrdinalIgnoreCase))
                return Bmcl + path;

            return url;
        }

        /// <summary>
        /// 自动模式镜像优先、官方兜底（对齐 PCL2 的 DlSourceOrder）；仅官方和仅镜像模式保持显式设置。
        /// </summary>
        public static string[] Candidates(string url) => CandidatesForMode(url, Store.SourceMode());

        private static string[] CandidatesForMode(string url, int src)
        {
            var fabricFallbacks = Geode.Core.UrlMap.FabricAsmFallbacks(url, src != 1).ToArray();
            if (fabricFallbacks.Length > 0) return new[] { url }.Concat(fabricFallbacks).ToArray();
            var mirror = Mirrored(url);
            var same = string.Equals(mirror, url, StringComparison.OrdinalIgnoreCase);

            if (src == 1 || same) return new[] { url };
            if (src == 2) return new[] { mirror };
            // A cold 1.21.1 asset-index install measured 103 s from Mojang's
            // resource host versus 164–245 s in earlier BMCLAPI-first runs on
            // this machine. Keep the mirror as fallback, but start asset
            // objects on the faster official CDN in Auto mode.
            if (Uri.TryCreate(url, UriKind.Absolute, out var assetUri)
                && assetUri.Host.Equals("resources.download.minecraft.net", StringComparison.OrdinalIgnoreCase))
                return new[] { url, mirror };
            // 自动模式：镜像在前、官方兜底（对齐 PCL2 的 DlSourceOrder）。
            // 原先这里是「官方在前」，而下载只有超时/失败才会换候选，慢速流会一路拖到底；
            // 实测官方域名在墙内 maven.neoforged.net 55~100 KB/s、piston-data 160 KB/s，
            // 同一条链路上的 BMCLAPI 是 MB/s 级。镜像仍保留为后备，所以不会因为镜像
            // 临时故障而装不上。
            return new[] { mirror, url };
        }

        internal static string[] LibraryDownloadCandidates(string url, string expectedSha1, int sourceMode)
        {
            return CandidatesForMode(url, sourceMode).Concat(Geode.Core.UrlMap.PublicMavenFallbacks(url, expectedSha1, sourceMode))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        }

        private sealed class MetadataHttpException : IOException
        {
            internal readonly int Status;
            internal MetadataHttpException(int status, string message) : base(message) { Status = status; }
        }

        private static HttpClient CreateClient()
        {
            // 静态初始化顺序不确定：这里不要用“=”覆盖 Downloader 已配置好的安全协议，
            // 否则会把 TLS 1.3(12288)/TLS 1.1 去掉（协议降级），并把 DefaultConnectionLimit
            // 从 128 压回 64。
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            if (ServicePointManager.DefaultConnectionLimit < 64) ServicePointManager.DefaultConnectionLimit = 64;
            var c = new HttpClient(new HttpClientHandler
            {
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
                AllowAutoRedirect = true,
            });
            c.Timeout = TimeSpan.FromSeconds(180);
            c.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "PEL/" + LauncherUpdater.CurrentVersion() + " (.NET Framework)");
            return c;
        }

        public static async Task<string> GetStringAsync(string url, int retries = 2, CancellationToken ct = default(CancellationToken))
        {
            using var performance = Geode.Core.DownloadPerformance.Measure("metadata.pel-total");
            Exception last = null;
            foreach (var candidate in Candidates(url))
            {
                for (int i = 0; i < retries; i++)
                {
                    try
                    {
                        string text;
                        using (var slot = await Geode.Core.FileTransfer.AcquireRequestSlotAsync(ct).ConfigureAwait(false))
                        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
                        using (var request = new HttpRequestMessage(HttpMethod.Get, candidate))
                        {
                            timeout.CancelAfter(30000);
                            using (Geode.Core.DownloadPerformance.Measure("metadata.pel-request|" + (Geode.Core.MirrorPool.HostOf(candidate) ?? "unknown")))
                            using (var response = await Client.SendAsync(request, HttpCompletionOption.ResponseContentRead, timeout.Token).ConfigureAwait(false))
                            {
                                if (!response.IsSuccessStatusCode)
                                    throw new MetadataHttpException((int)response.StatusCode, "HTTP " + (int)response.StatusCode + " " + response.ReasonPhrase);
                                text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                            }
                        }
                        LastUrl = candidate;
                        return text;
                    }
                    catch (Exception e)
                    {
                        ct.ThrowIfCancellationRequested();
                        last = e;
                        var status = e as MetadataHttpException;
                        if (status != null && (status.Status == 400 || status.Status == 401 || status.Status == 403 || status.Status == 404 || status.Status == 410)) break;
                        // A timed-out node is already known to be too slow for this
                        // metadata request; retrying it before trying the next source
                        // doubles the failover delay without adding useful information.
                        if (e is OperationCanceledException || e is TaskCanceledException) break;
                        if (i < retries - 1) using (Geode.Core.DownloadPerformance.Measure("wait.metadata-backoff")) await Task.Delay(250 * (i + 1), ct).ConfigureAwait(false);
                    }
                }
            }
            throw new InvalidOperationException("GET " + url + " 失败: " + (last != null ? last.Message : "unknown"));
        }

        public static async Task<object> GetJsonAsync(string url, string cacheKey = null, double ttlHours = 0, bool force = false,
            Action<object> validate = null, CancellationToken ct = default(CancellationToken))
        {
            ct.ThrowIfCancellationRequested();
            if (!string.IsNullOrEmpty(cacheKey) && !force)
            {
                var hit = Cache.Read(cacheKey, ttlHours);
                if (hit != null)
                {
                    validate?.Invoke(hit);
                    Geode.Core.DownloadPerformance.Count("metadata.pel-cache-hit");
                    return hit;
                }
            }
            string text;
            try
            {
                text = await GetStringAsync(url, ct: ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (!string.IsNullOrEmpty(cacheKey) && !(ex is OperationCanceledException && ct.IsCancellationRequested))
            {
                // 元数据源暂时连不上时，宁可继续用上一次的缓存，也不要把整个安装任务判死
                // （之前 bmclapi 的 neoforge 列表超时 12 秒，直接让整次安装以 error 收场）。
                object stale = Cache.Read(cacheKey, 24 * 365 * 10);
                if (stale == null) throw;
                Geode.Core.Log.Warn("元数据请求失败，改用旧缓存 " + cacheKey + "：" + ex.GetBaseException().Message);
                validate?.Invoke(stale);
                return stale;
            }
            var data = Json.Parse(text);
            validate?.Invoke(data);
            if (!string.IsNullOrEmpty(cacheKey)) Cache.Write(cacheKey, text);
            return data;
        }

        /// <summary>下载到磁盘：已存在且大小吻合直接跳过，下完校验大小和 sha1</summary>
        public static async Task<long> DownloadAsync(string url, string dest, long size, string sha1, Action<long> onBytes, CancellationToken ct = default(CancellationToken))
        {
            long downloaded = await Geode.Core.FileTransfer.DownloadAsync(Candidates(url), dest, sha1, size, onBytes, ct).ConfigureAwait(false);
            LastUrl = url;
            return downloaded;
        }

        public static async Task<long> DownloadAsync(IEnumerable<string> urls, string dest, long size, string sha1,
            Action<long> onBytes, CancellationToken ct = default(CancellationToken))
        {
            var candidates = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string url in urls ?? new string[0])
            {
                if (string.IsNullOrWhiteSpace(url)) continue;
                foreach (string candidate in Candidates(url))
                    if (!string.IsNullOrWhiteSpace(candidate) && seen.Add(candidate)) candidates.Add(candidate);
            }
            if (candidates.Count == 0) throw new InvalidOperationException("没有可用下载地址：" + dest);
            long downloaded = await Geode.Core.FileTransfer.DownloadAsync(candidates, dest, sha1, size, onBytes, ct).ConfigureAwait(false);
            LastUrl = candidates[0];
            return downloaded;
        }

        public static string Sha1File(string path)
        {
            using (var sha = SHA1.Create())
            using (var fs = File.OpenRead(path))
            {
                var hash = sha.ComputeHash(fs);
                var sb = new StringBuilder(hash.Length * 2);
                foreach (var b in hash) sb.Append(b.ToString("x2"));
                return sb.ToString();
            }
        }

        private static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }
    }

    /// <summary>接口结果磁盘缓存（.cache 目录）</summary>
    internal static class Cache
    {
        public static string Dir;

        private static string PathFor(string key)
        {
            return Path.Combine(Dir, key.Replace('/', Path.DirectorySeparatorChar));
        }

        public static object Read(string key, double ttlHours)
        {
            try
            {
                var p = PathFor(key);
                if (!File.Exists(p)) return null;
                if (ttlHours > 0)
                {
                    var age = (DateTime.UtcNow - File.GetLastWriteTimeUtc(p)).TotalHours;
                    if (age > ttlHours) return null;
                }
                return Json.Parse(File.ReadAllText(p, Encoding.UTF8));
            }
            catch { return null; }
        }

        public static void Write(string key, string text)
        {
            try
            {
                var p = PathFor(key);
                Directory.CreateDirectory(Path.GetDirectoryName(p));
                File.WriteAllText(p, text, Encoding.UTF8);
            }
            catch { }
        }
    }
}
