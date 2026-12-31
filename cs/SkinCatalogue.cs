using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

using Geode.Core;
using Json = Geode.Core.Json;

namespace Pel
{
    // Provider boundary: only Mosaicary URLs constructed from validated IDs are fetched.
    internal static class SkinCatalogue
    {
        private const string Origin = "https://mosaicary.com";
        private static readonly HttpClient Client = CreateClient();
        private static readonly object Gate = new object();
        private static readonly Dictionary<string, Tuple<DateTime, string>> Cache = new Dictionary<string, Tuple<DateTime, string>>();
        private static readonly Dictionary<string, CancellationTokenSource> Requests = new Dictionary<string, CancellationTokenSource>();
        private static readonly SemaphoreSlim StoreLock = new SemaphoreSlim(1, 1);
        private static string Folder { get { return Path.Combine(Paths.DataRoot, "Skins"); } }
        private static HttpClient CreateClient()
        {
            var c = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = Downloader.UseSystemProxy });
            c.Timeout = TimeSpan.FromSeconds(20);
            c.DefaultRequestHeaders.UserAgent.ParseAdd("PeacefulEcoLauncher/1.3.5 (+https://github.com/Xiu-Tian/Peaceful-Eco-Launcher)");
            return c;
        }
        private static string Id(string s)
        {
            if (s == null || !System.Text.RegularExpressions.Regex.IsMatch(s, @"\A[a-zA-Z0-9]{12}\z"))
                throw new ArgumentException("无效皮肤 ID");
            return s;
        }
        private static async Task<byte[]> Fetch(string path, int limit, CancellationToken token)
        {
            using (var response = await Client.GetAsync(Origin + path, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false))
            {
                if ((int)response.StatusCode == 429)
                    throw new IOException("Mosaicary 请求过于频繁，请稍后重试。Retry-After: " + response.Headers.RetryAfter);
                if (!response.IsSuccessStatusCode) throw new IOException("Mosaicary HTTP " + (int)response.StatusCode);
                if (response.Content.Headers.ContentLength > limit) throw new IOException("响应过大");
                using (var input = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                using (var output = new MemoryStream())
                {
                    var buffer = new byte[8192]; int n;
                    while ((n = await input.ReadAsync(buffer, 0, buffer.Length, token).ConfigureAwait(false)) > 0)
                    {
                        if (output.Length + n > limit) throw new IOException("响应过大");
                        output.Write(buffer, 0, n);
                    }
                    return output.ToArray();
                }
            }
        }
        internal static object Cancel(string key)
        {
            lock (Gate) { CancellationTokenSource c; if (Requests.TryGetValue(key ?? "", out c)) c.Cancel(); }
            return new Dictionary<string, object> { { "ok", true } };
        }
        internal static async Task<object> Browse(Dictionary<string, string> q)
        {
            Func<string, string> get = k => q.ContainsKey(k) ? q[k] : "";
            var parts = new List<string>();
            foreach (string k in new[] { "q", "arms", "category", "sort", "tag", "page" })
            {
                string v = get(k);
                if (v.Length > 150) throw new ArgumentException("参数过长");
                if (v.Length > 0) parts.Add(k + "=" + Uri.EscapeDataString(v));
            }
            parts.Add("per=24"); parts.Add("size=64");
            string path = get("tags") == "1" ? "/api/skins/tags?size=64" : "/api/skins?" + string.Join("&", parts);
            string key = get("request"); var cts = new CancellationTokenSource();
            lock (Gate)
            {
                Tuple<DateTime, string> hit;
                if (Cache.TryGetValue(path, out hit) && hit.Item1 > DateTime.UtcNow) { cts.Dispose(); return Geode.Core.Json.Parse(hit.Item2); }
                if (key.Length > 0) { CancellationTokenSource old; if (Requests.TryGetValue(key, out old)) old.Cancel(); Requests[key] = cts; }
            }
            try
            {
                string json = System.Text.Encoding.UTF8.GetString(await Fetch(path, 2 * 1024 * 1024, cts.Token).ConfigureAwait(false));
                object parsed = Geode.Core.Json.Parse(json);
                lock (Gate)
                {
                    if (Cache.Count >= 100) Cache.Clear();
                    Cache[path] = Tuple.Create(DateTime.UtcNow.AddSeconds(60), json);
                }
                return parsed;
            }
            finally
            {
                lock (Gate) { CancellationTokenSource current; if (Requests.TryGetValue(key, out current) && current == cts) Requests.Remove(key); cts.Dispose(); }
            }
        }
        internal static async Task<object> Preview(string id)
        {
            byte[] data = await Fetch("/api/skins/" + Id(id) + ".png?for=view", 1024 * 1024, CancellationToken.None).ConfigureAwait(false);
            Validate(data);
            return new Dictionary<string, object> { { "data", Convert.ToBase64String(data) } };
        }
        private static void Validate(byte[] b)
        {
            byte[] sig = { 137,80,78,71,13,10,26,10 };
            if (b.Length < 33 || !sig.SequenceEqual(b.Take(8)) || b[12] != 73 || b[13] != 72 || b[14] != 68 || b[15] != 82)
                throw new IOException("不是有效 PNG");
            Func<int, int> num = i => (b[i] << 24) | (b[i+1] << 16) | (b[i+2] << 8) | b[i+3];
            int w = num(16), h = num(20);
            if (w != 64 || (h != 64 && h != 32)) throw new IOException("仅支持 64×64 或 64×32 皮肤");
            using (var stream = new MemoryStream(b))
            using (var image = System.Drawing.Image.FromStream(stream, false, true))
                if (image.Width != w || image.Height != h) throw new IOException("PNG 尺寸错误");
        }
    }
}
