using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Pel
{
    /// <summary>GDK-only Bedrock catalog and resumable .msixvc downloader. Deployment lives in <see cref="BedrockGame"/>.</summary>
    internal static class BedrockDownloader
    {
        private const string CacheKey = "bedrock-gdk-versions.json";
        private static readonly string[] Sources = {
            "https://raw.githubusercontent.com/LiteLDev/minecraft-windows-gdk-version-db/refs/heads/main/historical_versions.json",
            "https://github.bibk.top/LiteLDev/minecraft-windows-gdk-version-db/raw/refs/heads/main/historical_versions.json",
            "https://raw.gitcode.com/dreamguxiang/minecraft-windows-gdk-version-db/raw/main/historical_versions.json"
        };
        private static readonly SemaphoreSlim CatalogGate = new SemaphoreSlim(1, 1);
        private static List<Dictionary<string, object>> memoryCatalog;
        private static DateTime memoryAt = DateTime.MinValue;

        internal static async Task<List<Dictionary<string, object>>> CatalogAsync(bool force = false,
            CancellationToken ct = default(CancellationToken))
        {
            await CatalogGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                ct.ThrowIfCancellationRequested();
                if (!force && memoryCatalog != null && (DateTime.UtcNow - memoryAt).TotalMinutes < 10)
                    return memoryCatalog.Select(Clone).ToList();

                if (!force)
                {
                    var cached = ReadCatalogCache(6);
                    if (cached.Count > 0)
                    {
                        memoryCatalog = cached; memoryAt = DateTime.UtcNow;
                        return memoryCatalog.Select(Clone).ToList();
                    }
                }

                Exception last = null;
                foreach (var source in Sources)
                {
                    try
                    {
                        string text;
                        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
                        {
                            timeout.CancelAfter(TimeSpan.FromSeconds(15));
                            using (var response = await Geode.Core.Downloader.MetadataClient.GetAsync(source, timeout.Token).ConfigureAwait(false))
                            {
                                response.EnsureSuccessStatusCode();
                                text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                            }
                        }
                        ct.ThrowIfCancellationRequested();
                        var parsed = ParseCatalog(text);
                        if (parsed.Count == 0) throw new InvalidDataException("版本目录没有有效记录");
                        Cache.Write(CacheKey, Json.Stringify(parsed));
                        memoryCatalog = parsed; memoryAt = DateTime.UtcNow;
                        return parsed.Select(Clone).ToList();
                    }
                    catch (Exception ex) { ct.ThrowIfCancellationRequested(); last = ex; }
                }

                // If all online mirrors fail, a stale disk copy is still better than an empty page.
                var stale = ReadCatalogCache(0);
                if (stale.Count > 0) { memoryCatalog = stale; memoryAt = DateTime.UtcNow; return stale.Select(Clone).ToList(); }
                throw new IOException("基岩版 GDK 版本目录读取失败：" + (last == null ? "无可用镜像" : last.Message), last);
            }
            finally { CatalogGate.Release(); }
        }

        private static Dictionary<string, object> Clone(Dictionary<string, object> source)
            => source == null ? new Dictionary<string, object>() : source.ToDictionary(x => x.Key, x => x.Value);

        private static bool HasChecksum(string md5) => md5 != null && md5.Length == 32 && md5.All(Uri.IsHexDigit);

        private static List<Dictionary<string, object>> ReadCatalogCache(int hours)
        {
            var cached = Json.Arr(Cache.Read(CacheKey, hours)).Select(Json.Obj).Where(x => x != null).ToList();
            // Older or incomplete metadata must not exempt a cached .msixvc from
            // verification, or silently promote an older version to "latest".
            if (cached.Any(row => !HasChecksum(Json.Str(Json.Pick(row, "md5"))))) cached.Clear();
            return cached;
        }

        private static List<Dictionary<string, object>> ParseCatalog(string text)
        {
            var root = Json.Obj(Json.Parse(text));
            if (root == null) throw new InvalidDataException("GDK JSON 根节点无效");
            var result = new List<Dictionary<string, object>>();
            foreach (var group in new[] { new { key = "releaseVersions", kind = "release" }, new { key = "previewVersions", kind = "preview" } })
            foreach (var value in Json.Arr(Json.Pick(root, group.key)))
            {
                var row = Json.Obj(value); if (row == null) continue;
                var version = Json.Str(Json.Pick(row, "version"), "");
                var id = version.StartsWith("Release ", StringComparison.OrdinalIgnoreCase) || version.StartsWith("Preview ", StringComparison.OrdinalIgnoreCase)
                    ? version.Substring(version.IndexOf(' ') + 1).Trim() : version.Trim();
                if (id.Length == 0 || id.Length > 64 || id.Any(c => !(char.IsLetterOrDigit(c) || c == '.' || c == '-' || c == '_'))) continue;
                var urls = Json.Arr(Json.Pick(row, "urls")).Select(x => Json.Str(x)).Where(IsOfficialCdn).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                if (urls.Count == 0) continue;
                urls = urls.OrderByDescending(x => new Uri(x).Host.EndsWith("xboxlive.cn", StringComparison.OrdinalIgnoreCase)).ToList();
                var md5 = Json.Str(Json.Pick(row, "md5"), "");
                if (!HasChecksum(md5)) continue;
                var timestamp = Json.Long(Json.Pick(row, "timestamp"));
                result.Add(new Dictionary<string, object> {
                    { "version", version }, { "id", id }, { "kind", group.kind }, { "urls", urls.ToArray() },
                    { "url", urls[0] }, { "timestamp", timestamp }, { "md5", md5.ToLowerInvariant() },
                    { "packageType", "GDK" }, { "size", 0L }
                });
            }
            return result.OrderByDescending(x => Json.Long(Json.Pick(x, "timestamp"))).ThenByDescending(x => Json.Str(Json.Pick(x, "id")), StringComparer.OrdinalIgnoreCase).ToList();
        }

        private static bool IsOfficialCdn(string value)
        {
            Uri uri;
            if (!Uri.TryCreate(value, UriKind.Absolute, out uri) || (uri.Scheme != "https" && uri.Scheme != "http")) return false;
            var host = uri.Host;
            return host.Equals("assets1.xboxlive.com", StringComparison.OrdinalIgnoreCase) || host.Equals("assets2.xboxlive.com", StringComparison.OrdinalIgnoreCase)
                || host.Equals("assets1.xboxlive.cn", StringComparison.OrdinalIgnoreCase) || host.Equals("assets2.xboxlive.cn", StringComparison.OrdinalIgnoreCase)
                || host.Equals("d1.xboxlive.com", StringComparison.OrdinalIgnoreCase) || host.Equals("d2.xboxlive.com", StringComparison.OrdinalIgnoreCase)
                || host.Equals("d1.xboxlive.cn", StringComparison.OrdinalIgnoreCase) || host.Equals("d2.xboxlive.cn", StringComparison.OrdinalIgnoreCase)
                || host.Equals("xvcf1.xboxlive.com", StringComparison.OrdinalIgnoreCase) || host.Equals("xvcf2.xboxlive.com", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>目录里最新的一个正式版（预览版与历史版本不再对外提供）。</summary>
        internal static Dictionary<string, object> LatestRelease(List<Dictionary<string, object>> catalog)
        {
            if (catalog == null) return null;
            return catalog.FirstOrDefault(x => string.Equals(Json.Str(Json.Pick(x, "kind")), "release", StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>由 CDN 文件名（如 MICROSOFT.MINECRAFTUWP_1.26.7101.0_x64__8wekyb3d8bbwe.msixvc）取出系统包版本号。</summary>
        internal static string PackageVersionOf(Dictionary<string, object> item)
        {
            if (item == null) return "";
            foreach (var raw in Json.Arr(Json.Pick(item, "urls")))
            {
                var url = Json.Str(raw);
                if (string.IsNullOrEmpty(url)) continue;
                string name;
                try { name = Path.GetFileName(new Uri(url).AbsolutePath); } catch { continue; }
                foreach (var part in (name ?? "").Split('_'))
                {
                    Version parsed;
                    if (part.Count(c => c == '.') == 3 && Version.TryParse(part, out parsed)) return part;
                }
            }
            // 兜底：GDK 目录的 id 与系统版本对应，1.26.71.01 → 1.26.7101.0
            var id = Json.Str(Json.Pick(item, "id"), "");
            var pieces = id.Split('.');
            if (pieces.Length == 4) return pieces[0] + "." + pieces[1] + "." + pieces[2] + pieces[3] + ".0";
            return "";
        }

        /// <summary>基岩版安装包的暂存目录：当前游戏目录下的 bedrock 子目录。安装完成后安装包会被删掉。</summary>
        internal static string BedrockFolder
        {
            get { return Path.Combine(Store.McDir, "bedrock"); }
        }

        /// <summary>当前磁盘上已下载的安装包（没有则返回 null）。</summary>
        internal static Dictionary<string, object> Downloaded()
        {
            try
            {
                var folder = BedrockFolder;
                if (!Directory.Exists(folder)) return null;
                var file = Directory.GetFiles(folder, "Minecraft Bedrock *.msixvc").Select(path => new FileInfo(path))
                    .OrderByDescending(info => info.LastWriteTimeUtc).FirstOrDefault();
                if (file == null || file.Length <= 0) return null;
                var id = file.Name.Substring(0, file.Name.Length - ".msixvc".Length);
                const string prefix = "Minecraft Bedrock ";
                if (id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) id = id.Substring(prefix.Length);
                return new Dictionary<string, object>
                {
                    { "id", id }, { "name", file.Name }, { "path", file.FullName }, { "bytes", file.Length },
                };
            }
            catch { return null; }
        }

        // Use the exact release chosen during preflight. Looking up the display
        // version again can select a preview or a different manifest after refresh.
        internal static async Task<Dictionary<string, object>> DownloadAsync(Dictionary<string, object> item, Action<InstallProgress> report,
            CancellationToken ct = default(CancellationToken))
        {
            ct.ThrowIfCancellationRequested();
            var urls = Json.Arr(Json.Pick(item, "urls")).Select(value => Json.Str(value)).Where(IsOfficialCdn).ToArray();
            var md5 = Json.Str(Json.Pick(item, "md5")); var id = Json.Str(Json.Pick(item, "id"));
            if (!string.Equals(Json.Str(Json.Pick(item, "kind")), "release", StringComparison.OrdinalIgnoreCase) ||
                !HasChecksum(md5) || string.IsNullOrEmpty(id) || id.Length > 64 ||
                id.Any(c => !(char.IsLetterOrDigit(c) || c == '.' || c == '-' || c == '_')))
                throw new InvalidDataException("基岩版正式版目录缺少有效版本或校验值，请刷新后重试。");
            var folder = BedrockFolder; Directory.CreateDirectory(folder);
            var destination = Path.Combine(folder, "Minecraft Bedrock " + id + ".msixvc");
            var temporary = destination + ".download";
            Exception last = null;

            // 同一版本已经下载过就复用，避免重复几个 GB 的下载；但复用前必须重新计算 MD5 与版本目录比对，
            // 文件被改动过或残缺时删掉重下，不能把没校验过的安装包直接交给系统部署。
            if (File.Exists(destination) && new FileInfo(destination).Length > 0)
            {
                var existing = new FileInfo(destination).Length;
                if (report != null) report(new InstallProgress { Phase = "校验已下载的安装包", Done = 0, Total = 1, Bytes = 0, TotalBytes = existing, ByteTotalExact = true, OverallPercent = 0 });
                var checksum = await HashFileAsync(destination, count => report?.Invoke(new InstallProgress
                {
                    Phase = "校验已下载的安装包", Total = 1, Bytes = count, TotalBytes = existing,
                    ByteTotalExact = true, OverallPercent = 5.0 * Math.Min(count, existing) / existing
                }), ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (string.Equals(checksum, md5, StringComparison.OrdinalIgnoreCase))
                {
                    TryDelete(temporary);
                    if (report != null) report(new InstallProgress { Phase = "使用已下载的安装包", Done = 1, Total = 1, Bytes = existing, TotalBytes = existing, ByteTotalExact = true, OverallPercent = 85 });
                    return new Dictionary<string, object> { { "id", id }, { "version", Json.Str(Json.Pick(item, "version")) }, { "path", destination }, { "bytes", existing }, { "reused", true } };
                }
                TryDelete(destination);
                if (report != null) report(new InstallProgress { Phase = "已下载的安装包校验不符，重新下载", Done = 0, Total = 1, Bytes = 0, TotalBytes = 0, ByteTotalExact = false, OverallPercent = 0 });
            }

            // Retry checksum failures with a fresh partial, and rotate through every official CDN mirror.
            for (int attempt = 0; attempt < 3; attempt++)
            {
                foreach (var url in urls)
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        await DownloadOptimizedAsync(url, temporary, report, ct).ConfigureAwait(false);
                        ct.ThrowIfCancellationRequested();
                        var length = new FileInfo(temporary).Length;
                        if (length == 0) throw new InvalidDataException("下载的基岩版安装包为空");
                        var actual = await HashFileAsync(temporary, LocalProgress("校验新下载的安装包", length, report), ct)
                            .ConfigureAwait(false);
                        ct.ThrowIfCancellationRequested();
                        if (!actual.Equals(md5, StringComparison.OrdinalIgnoreCase))
                        { TryDelete(temporary); throw new InvalidDataException("MD5 校验失败，已删除错误文件"); }
                        if (File.Exists(destination)) File.Delete(destination);
                        File.Move(temporary, destination);
                        if (report != null) report(new InstallProgress { Phase = "基岩版安装包下载完成", Done = 1, Total = 1, Bytes = length, TotalBytes = length, ByteTotalExact = true, OverallPercent = 85 });
                        return new Dictionary<string, object> { { "id", id }, { "version", Json.Str(Json.Pick(item, "version")) }, { "path", destination }, { "bytes", length } };
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex) { last = ex; }
                }
                TryDelete(temporary);
            }
            throw new IOException("基岩版下载失败：所有 CDN 镜像及 MD5 重试均失败。" + (last == null ? "" : " " + last.Message), last);
        }

        private static async Task DownloadOneAsync(string url, string partial, Action<InstallProgress> report, CancellationToken ct)
        {
            using (var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = true }))
            {
                client.Timeout = Timeout.InfiniteTimeSpan;
                var offset = File.Exists(partial) ? new FileInfo(partial).Length : 0;
                using (var request = new HttpRequestMessage(HttpMethod.Get, url))
                {
                    if (offset > 0) request.Headers.Range = new RangeHeaderValue(offset, null);
                    using (var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
                    {
                        if (offset > 0 && response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
                        { TryDelete(partial); throw new IOException("CDN 拒绝续传，清理临时文件后重试"); }
                        response.EnsureSuccessStatusCode();
                        var append = offset > 0 && response.StatusCode == HttpStatusCode.PartialContent;
                        if (offset > 0 && !append) offset = 0; // 200 means server ignored Range: restart the file.
                        var total = response.Content.Headers.ContentLength.HasValue ? response.Content.Headers.ContentLength.Value + offset : 0;
                        using (var input = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                        using (var output = new FileStream(partial, append ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None, 1024 * 1024, true))
                        {
                            var buffer = new byte[1024 * 1024]; int read; long current = offset;
                            if (report != null) report(new InstallProgress { Phase = "下载基岩版", Done = total > 0 && current >= total ? 1 : 0, Total = total > 0 ? 1 : 0, Bytes = current, TotalBytes = total, ByteTotalExact = total > 0, OverallPercent = total > 0 ? 5 + 80.0 * Math.Min(current, total) / total : 5 });
                            while ((read = await input.ReadAsync(buffer, 0, buffer.Length, ct).ConfigureAwait(false)) > 0)
                            {
                                await output.WriteAsync(buffer, 0, read, ct).ConfigureAwait(false); current += read;
                                Geode.Core.TransferMetrics.Network(read);
                                Geode.Core.TransferMetrics.Written(read);
                                if (report != null) report(new InstallProgress { Phase = "下载基岩版", Done = total > 0 && current >= total ? 1 : 0, Total = total > 0 ? 1 : 0, Bytes = current, TotalBytes = total, ByteTotalExact = total > 0, OverallPercent = total > 0 ? 5 + 80.0 * Math.Min(current, total) / total : 5 });
                            }
                        }
                    }
                }
            }
        }

        // Probe CDN range support first. Large GDK packages are then fetched in parallel
        // independent ranges; unsupported/ignored ranges transparently use the old resumable stream.
        private static async Task DownloadOptimizedAsync(string url, string target, Action<InstallProgress> report, CancellationToken ct)
        {
            using (var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = true }))
            using (var request = new HttpRequestMessage(HttpMethod.Get, url))
            {
                request.Headers.Range = new RangeHeaderValue(0, 0);
                using (var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
                {
                    var range = response.Content.Headers.ContentRange;
                    if (response.StatusCode != HttpStatusCode.PartialContent || range == null || !range.Length.HasValue || range.Length.Value < 32L * 1024 * 1024)
                    {
                        await DownloadOneAsync(url, target, report, ct).ConfigureAwait(false);
                        return;
                    }
                    long length = range.Length.Value;
                    // 8 balanced requests; each part is an isolated temporary file so retries
                    // cannot publish a partially interleaved package.
                    const int count = 8;
                    var parts = new string[count];
                    long done = 0;
                    var jobs = new Task[count];
                    for (int i = 0; i < count; i++)
                    {
                        int index = i;
                        long start = length * index / count;
                        long end = length * (index + 1) / count - 1;
                        parts[index] = target + ".range." + index;
                        jobs[index] = DownloadRangeAsync(url, parts[index], start, end, length, n =>
                        {
                            var current = Interlocked.Add(ref done, n);
                            report?.Invoke(new InstallProgress { Phase = "并行下载基岩版", Bytes = current, TotalBytes = length, ByteTotalExact = true,
                                Done = current >= length ? 1 : 0, Total = 1, OverallPercent = 5 + 80.0 * Math.Min(current, length) / length });
                        }, ct);
                    }
                    try
                    {
                        await Task.WhenAll(jobs).ConfigureAwait(false);
                        ct.ThrowIfCancellationRequested();
                        var merge = LocalProgress("合并基岩版安装包", length, report);
                        using (var output = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None, 1024 * 1024, true))
                        {
                            var buffer = new byte[1024 * 1024];
                            foreach (var part in parts)
                            using (var input = new FileStream(part, FileMode.Open, FileAccess.Read, FileShare.Read, buffer.Length, true))
                            {
                                int read;
                                while ((read = await input.ReadAsync(buffer, 0, buffer.Length, ct).ConfigureAwait(false)) > 0)
                                {
                                    await output.WriteAsync(buffer, 0, read, ct).ConfigureAwait(false);
                                    merge(output.Position);
                                }
                            }
                        }
                    }
                    finally { foreach (var part in parts) if (part != null) TryDelete(part); }
                }
            }
        }

        private static async Task DownloadRangeAsync(string url, string path, long start, long end, long total,
            Action<long> progress, CancellationToken ct)
        {
            using (var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = true }))
            using (var request = new HttpRequestMessage(HttpMethod.Get, url))
            {
                request.Headers.Range = new RangeHeaderValue(start, end);
                using (var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
                {
                    var actual = response.Content.Headers.ContentRange;
                    if (response.StatusCode != HttpStatusCode.PartialContent || actual == null || actual.From != start || actual.To != end || actual.Length != total)
                        throw new IOException("CDN 未按请求返回有效分片");
                    response.EnsureSuccessStatusCode();
                    using (var input = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                    using (var output = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1024 * 1024, true))
                    {
                        var buffer = new byte[1024 * 1024]; int read;
                        while ((read = await input.ReadAsync(buffer, 0, buffer.Length, ct).ConfigureAwait(false)) > 0)
                        {
                            await output.WriteAsync(buffer, 0, read, ct).ConfigureAwait(false);
                            Geode.Core.TransferMetrics.Network(read);
                            Geode.Core.TransferMetrics.Written(read);
                            progress(read);
                        }
                    }
                }
            }
        }

        // Only release the cache entry this task actually installed. A retry
        // must not clear another version, a user's own package or a partial.
        internal static void RemoveInstalledPackage(string id, string downloadedPath, long bytes)
        {
            if (bytes <= 0 || string.IsNullOrEmpty(id) || id.Any(c => !(char.IsLetterOrDigit(c) || c == '.' || c == '-' || c == '_'))) return;
            try
            {
                // The user may have switched game directories during deployment.
                var expected = Path.Combine(BedrockFolder, "Minecraft Bedrock " + id + ".msixvc");
                if (string.Equals(expected, downloadedPath, StringComparison.OrdinalIgnoreCase) &&
                    new FileInfo(expected).Length == bytes) TryDelete(expected);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        private static void TryDelete(string path) { try { if (File.Exists(path)) File.Delete(path); } catch { } }

        // Local steps after the transfer are not Windows deployment progress.
        // Keep downloaded bytes constant and emit at most once per whole percent.
        internal static Action<long> LocalProgress(string phase, long bytes, Action<InstallProgress> report)
        {
            int previous = -1;
            void Progress(long processed)
            {
                int percent = (int)Math.Min(100, 100.0 * processed / bytes);
                if (percent == previous) return;
                previous = percent;
                report?.Invoke(new InstallProgress
                {
                    Phase = phase, Done = percent, Total = 100, OverallPercent = 85,
                    Bytes = bytes, TotalBytes = bytes, ByteTotalExact = true
                });
            }
            Progress(0);
            return Progress;
        }

        internal static async Task<string> HashFileAsync(string path, Action<long> report, CancellationToken ct)
        {
            using (var hasher = MD5.Create())
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, true))
            {
                var buffer = new byte[1024 * 1024];
                long readTotal = 0; int read;
                while ((read = await stream.ReadAsync(buffer, 0, buffer.Length, ct).ConfigureAwait(false)) > 0)
                {
                    hasher.TransformBlock(buffer, 0, read, null, 0);
                    readTotal += read;
                    report?.Invoke(readTotal);
                }
                ct.ThrowIfCancellationRequested();
                hasher.TransformFinalBlock(new byte[0], 0, 0);
                return BitConverter.ToString(hasher.Hash).Replace("-", "").ToLowerInvariant();
            }
        }
    }
}
