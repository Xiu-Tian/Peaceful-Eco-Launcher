using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Pel
{
    /// <summary>Persistent cache for official Mojang release-note artwork.</summary>
    internal static class ReleaseImageCache
    {
        private const string OfficialHost = "launchercontent.mojang.com";
        private const int MaxImageBytes = 8 * 1024 * 1024;
        private const long MaxCacheBytes = 8L * 1024 * 1024;
        private static readonly SemaphoreSlim DownloadSlots = new SemaphoreSlim(3, 3);
        private static readonly ConcurrentDictionary<string, byte> InFlight = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        private static readonly ConcurrentDictionary<string, DateTime> RetryAfter = new ConcurrentDictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        private static readonly HttpClient Client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromSeconds(20)
        };

        public static string CacheDirectory
        {
            get
            {
                string cacheDir = string.IsNullOrWhiteSpace(Store.CacheDir)
                    ? Distribution.CacheRoot : Store.CacheDir;
                string directory = Path.Combine(cacheDir, "release-images");
                Directory.CreateDirectory(directory);
                return directory;
            }
        }

        public static object ResolveAndPrefetch(Dictionary<string, object> body)
        {
            var urls = Json.Arr(body != null && body.ContainsKey("urls") ? body["urls"] : null)
                .Select(value => Json.Str(value))
                .Where(value => !string.IsNullOrWhiteSpace(value))
                .Distinct(StringComparer.Ordinal)
                .Take(80)
                .ToArray();
            var cached = new Dictionary<string, string>(StringComparer.Ordinal);
            var thumbnails = new Dictionary<string, string>(StringComparer.Ordinal);
            var pending = new List<string>();
            string directory = CacheDirectory;
            foreach (string value in urls)
            {
                Uri uri;
                string key;
                string extension;
                if (!TryGetKey(value, out uri, out key, out extension)) continue;

                string file = Path.Combine(directory, key + extension);
                try
                {
                    var info = new FileInfo(file);
                    if (info.Exists && info.Length > 0 && info.Length <= MaxImageBytes)
                    {
                        cached[value] = "https://pel-cache.local/" + key + extension;
                        string thumb = EnsureThumbnail(file);
                        if (thumb != null) thumbnails[value] = "https://pel-cache.local/" + Path.GetFileName(thumb);
                        continue;
                    }
                    if (info.Exists) info.Delete();
                }
                catch { }

                if (StartPrefetch(value, key, extension, file)) pending.Add(value);
            }
            return new Dictionary<string, object> { { "images", cached }, { "thumbnails", thumbnails }, { "pending", pending } };
        }

        // Small library cards don't need to decode multi-megapixel artwork.
        // Keep the original for detail views; thumbnail failure is non-fatal.
        private static readonly object ThumbnailGate = new object();
        private static string EnsureThumbnail(string original)
        {
            string thumbnail = original + ".card384.png";
            lock (ThumbnailGate)
            {
                string temp = thumbnail + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    if (File.Exists(thumbnail) && File.GetLastWriteTimeUtc(thumbnail) >= File.GetLastWriteTimeUtc(original))
                        return thumbnail;
                    using (var stream = File.OpenRead(original))
                    using (var image = System.Drawing.Image.FromStream(stream, false, false))
                    {
                        if (image.Width <= 384 && image.Height <= 384 || (long)image.Width * image.Height > 16000000) return null;
                        double scale = 384.0 / Math.Max(image.Width, image.Height);
                        using (var bitmap = new System.Drawing.Bitmap(Math.Max(1, (int)(image.Width * scale)), Math.Max(1, (int)(image.Height * scale))))
                        {
                            using (var graphics = System.Drawing.Graphics.FromImage(bitmap))
                            {
                                graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                                graphics.DrawImage(image, 0, 0, bitmap.Width, bitmap.Height);
                            }
                            bitmap.Save(temp, System.Drawing.Imaging.ImageFormat.Png);
                        }
                    }
                    if (File.Exists(thumbnail)) File.Delete(thumbnail);
                    File.Move(temp, thumbnail);
                    return thumbnail;
                }
                catch { return null; }
                finally { try { if (File.Exists(temp)) File.Delete(temp); } catch { } }
            }
        }

        private static bool TryGetKey(string value, out Uri uri, out string key, out string extension)
        {
            uri = null;
            key = null;
            extension = null;
            if (!Uri.TryCreate(value, UriKind.Absolute, out uri)
                || uri.Scheme != Uri.UriSchemeHttps
                || !string.Equals(uri.Host, OfficialHost, StringComparison.OrdinalIgnoreCase)
                || !uri.IsDefaultPort
                || !string.IsNullOrEmpty(uri.UserInfo)
                || !uri.AbsolutePath.StartsWith("/v2/images/", StringComparison.OrdinalIgnoreCase)) return false;

            extension = Path.GetExtension(uri.AbsolutePath).ToLowerInvariant();
            if (extension != ".jpg" && extension != ".jpeg" && extension != ".png" && extension != ".webp") return false;
            using (var sha = SHA256.Create())
                key = BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(uri.AbsoluteUri))).Replace("-", "").ToLowerInvariant();
            return true;
        }

        private static bool StartPrefetch(string url, string key, string extension, string file)
        {
            DateTime retry;
            if (RetryAfter.TryGetValue(key, out retry) && retry > DateTime.UtcNow) return false;
            if (!InFlight.TryAdd(key, 0)) return true;
            Task.Run(async () =>
            {
                try
                {
                    await DownloadSlots.WaitAsync().ConfigureAwait(false);
                    try { await DownloadAsync(url, key, extension).ConfigureAwait(false); }
                    finally { DownloadSlots.Release(); }
                }
                catch (Exception ex) { Geode.Core.Log.Info("版本封面缓存失败：" + ex.Message); }
                finally
                {
                    try
                    {
                        if (File.Exists(file))
                            RetryAfter.TryRemove(key, out _);
                        else
                            RetryAfter[key] = DateTime.UtcNow.AddSeconds(30);
                    }
                    finally { InFlight.TryRemove(key, out _); }
                }
            });
            return true;
        }

        private static async Task DownloadAsync(string url, string key, string extension)
        {
            string directory = CacheDirectory;
            string destination = Path.Combine(directory, key + extension);
            if (File.Exists(destination)) return;

            Uri current;
            if (!Uri.TryCreate(url, UriKind.Absolute, out current))
            {
                Geode.Core.Log.Warn("封面缓存跳过：地址不是绝对 URL（" + url + "）");
                return;
            }
            for (int redirects = 0; redirects <= 3; redirects++)
            {
                if (!IsOfficialUri(current))
                {
                    Geode.Core.Log.Warn("封面缓存跳过：地址不在官方域名内（" + current + "）");
                    return;
                }
                using (var request = new HttpRequestMessage(HttpMethod.Get, current))
                using (var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false))
                {
                    int status = (int)response.StatusCode;
                    if (status >= 300 && status < 400)
                    {
                        if (redirects != 3 && response.Headers.Location != null)
                        {
                            current = response.Headers.Location.IsAbsoluteUri
                                ? response.Headers.Location
                                : new Uri(current, response.Headers.Location);
                            continue;
                        }
                        Geode.Core.Log.Warn("封面缓存失败：重定向无法继续（HTTP " + status + "）" + url);
                        return;
                    }
                    if (!response.IsSuccessStatusCode)
                    {
                        Geode.Core.Log.Warn("封面缓存失败：HTTP " + status + " " + url);
                        return;
                    }
                    long? contentLength = response.Content.Headers.ContentLength;
                    if (contentLength.HasValue && (contentLength.Value <= 0 || contentLength.Value > MaxImageBytes))
                    {
                        Geode.Core.Log.Warn("封面缓存跳过：大小异常（" + contentLength.Value + "）" + url);
                        return;
                    }
                    string contentType = response.Content.Headers.ContentType == null ? "" : response.Content.Headers.ContentType.MediaType;
                    if (!string.IsNullOrEmpty(contentType) && !contentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                    {
                        Geode.Core.Log.Warn("封面缓存跳过：返回类型是 " + contentType + " 而非图片（" + url + "）");
                        return;
                    }

                    string temp = destination + ".tmp-" + Guid.NewGuid().ToString("N");
                    try
                    {
                        using (var input = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                        using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 4096, true))
                        {
                            var buffer = new byte[32 * 1024];
                            int read;
                            while ((read = await input.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false)) > 0)
                            {
                                if (output.Position + read > MaxImageBytes) return;
                                await output.WriteAsync(buffer, 0, read).ConfigureAwait(false);
                            }
                            if (contentLength.HasValue && output.Position != contentLength.Value) return;
                            output.Position = 0;
                            using (var reader = new BinaryReader(output, Encoding.UTF8, true))
                                if (!LooksLikeImage(reader.ReadBytes(12), extension)) return;
                        }
                        if (!File.Exists(destination)) File.Move(temp, destination);
                        PruneIfNeeded(directory, destination);
                        CacheQuota.Trim();
                    }
                    finally { try { if (File.Exists(temp)) File.Delete(temp); } catch { } }
                    return;
                }
            }
        }

        private static bool IsOfficialUri(Uri uri)
        {
            return uri != null && uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort
                && string.Equals(uri.Host, OfficialHost, StringComparison.OrdinalIgnoreCase)
                && string.IsNullOrEmpty(uri.UserInfo)
                && uri.AbsolutePath.StartsWith("/v2/images/", StringComparison.OrdinalIgnoreCase);
        }

        private static bool LooksLikeImage(byte[] bytes, string extension)
        {
            if (bytes == null) return false;
            if ((extension == ".jpg" || extension == ".jpeg") && bytes.Length >= 3
                && bytes[0] == 0xff && bytes[1] == 0xd8 && bytes[2] == 0xff) return true;
            if (extension == ".png" && bytes.Length >= 8
                && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4e && bytes[3] == 0x47
                && bytes[4] == 0x0d && bytes[5] == 0x0a && bytes[6] == 0x1a && bytes[7] == 0x0a) return true;
            if (extension == ".webp" && bytes.Length >= 12
                && Encoding.ASCII.GetString(bytes, 0, 4) == "RIFF" && Encoding.ASCII.GetString(bytes, 8, 4) == "WEBP") return true;
            return false;
        }

        private static void PruneIfNeeded(string directory, string preserve)
        {
            try
            {
                var files = new DirectoryInfo(directory).GetFiles()
                    .Where(file => file.Name.IndexOf(".tmp-", StringComparison.OrdinalIgnoreCase) < 0
                        && !file.FullName.Equals(preserve, StringComparison.OrdinalIgnoreCase))
                    .OrderBy(file => file.LastWriteTimeUtc)
                    .ToList();
                long total = files.Sum(file => file.Length) + new FileInfo(preserve).Length;
                foreach (var file in files)
                {
                    if (total <= MaxCacheBytes) break;
                    long length = file.Length;
                    file.Delete();
                    total -= length;
                }
            }
            catch { }
        }
    }
}
