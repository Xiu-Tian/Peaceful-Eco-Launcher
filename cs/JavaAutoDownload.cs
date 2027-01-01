using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading;

namespace Geode.Core
{
    internal static class JavaAutoDownload
    {
        internal const long ArchiveLimit = 512L * 1024 * 1024;
        internal sealed class Package
        {
            public string Vendor, Url, Hash, Name;
            public long Size;
        }

        internal static string Fetch(int major, string cache, Job job, out Package selected)
        {
            var failures = new List<string>();
            foreach (string vendor in Vendors(major))
            {
                job.CancellationToken.ThrowIfCancellationRequested();
                string label = vendor == "zulu" ? "Azul Zulu" : vendor == "corretto" ? "Amazon Corretto" : "Microsoft OpenJDK";
                string path = Path.Combine(cache, ".pel-java-" + Guid.NewGuid().ToString("N") + ".zip");
                try
                {
                    job.BeginPhase("查询 " + label + " 官方下载地址", 0, 0);
                    var package = vendor == "zulu" ? Zulu(major, cache, job)
                        : vendor == "corretto" ? Corretto(major, cache, job) : Microsoft(major, cache, job);
                    job.BeginPhase("下载 " + label + " Java " + major, 1, package.Size);
                    long credited = 0;
                    using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(job.CancellationToken))
                    {
                        deadline.CancelAfter(TimeSpan.FromMinutes(20));
                        try
                        {
                            FileTransfer.DownloadPinnedArchiveAsync(package.Url, path, ArchiveLimit, delta =>
                            {
                                credited += delta;
                                job.AddBytes(delta);
                                job.Pump();
                            }, deadline.Token, (archive, ct) =>
                            {
                                job.Phase = "校验 " + label + " 安装包 SHA-256";
                                VerifyArchive(archive, package.Hash, ct);
                            })
                                .GetAwaiter().GetResult();
                        }
                        catch
                        {
                            if (credited != 0) job.AddBytes(-credited);
                            job.CancellationToken.ThrowIfCancellationRequested();
                            if (deadline.IsCancellationRequested) throw new TimeoutException("Java 安装包下载超时");
                            throw;
                        }
                    }
                    job.CancellationToken.ThrowIfCancellationRequested();
                    job.AddFile(0);
                    selected = package;
                    return path;
                }
                catch (OperationCanceledException) { U.TryDelete(path); throw; }
                catch (Exception ex)
                {
                    U.TryDelete(path);
                    job.CancellationToken.ThrowIfCancellationRequested();
                    failures.Add(label + "：" + ex.Message);
                    Log.Warn("Java 自动下载失败；" + failures.Last());
                }
            }
            throw new IOException("Java " + major + " 的 " + failures.Count + " 个官方下载源均未成功（未使用 GitHub）。" + string.Join("；", failures));
        }

        private static string[] Vendors(int major) => major == 11 || major == 17 || major == 21 || major == 25
            ? new[] { "microsoft", "corretto", "zulu" } : new[] { "corretto", "zulu" };

        internal static string FetchMicrosoft(int major, string cache, Job job, out Package selected)
        {
            selected = null;
            job.CancellationToken.ThrowIfCancellationRequested();
            string path = Path.Combine(cache, ".pel-java-" + Guid.NewGuid().ToString("N") + ".zip");
            try
            {
                job.BeginPhase("查询 Microsoft OpenJDK 官方下载地址", 0, 0);
                var package = Microsoft(major, cache, job);
                job.BeginPhase("下载 Microsoft OpenJDK Java " + major, 1, package.Size);
                FileTransfer.DownloadPinnedArchiveAsync(package.Url, path, ArchiveLimit, delta =>
                    { job.AddBytes(delta); job.Pump(); }, job.CancellationToken,
                    (archive, ct) => { job.Phase = "校验 Microsoft OpenJDK 安装包 SHA-256"; VerifyArchive(archive, package.Hash, ct); })
                    .GetAwaiter().GetResult();
                job.CancellationToken.ThrowIfCancellationRequested();
                job.AddFile(0);
                selected = package;
                return path;
            }
            catch { U.TryDelete(path); throw; }
        }

        internal static void VerifyArchive(string path, string expectedHash, CancellationToken ct)
        {
            using var stream = File.OpenRead(path);
            using var sha = SHA256.Create();
            if (stream.Length <= 0 || stream.Length > ArchiveLimit)
                throw new InvalidDataException("Java 安装包大小无效");
            var buffer = new byte[65536];
            int read;
            while ((read = stream.Read(buffer, 0, buffer.Length)) != 0)
            {
                ct.ThrowIfCancellationRequested();
                sha.TransformBlock(buffer, 0, read, null, 0);
            }
            sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            if (!string.Equals(U.Hex(sha.Hash), expectedHash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("安装包 SHA-256 与官方元数据不符");
        }

        private static Package Zulu(int major, string cache, Job job)
        {
            const string api = "https://api.azul.com/metadata/v1/zulu/packages/";
            var entries = Json.AsArray(Json.Parse(Metadata(api + "?java_version=" + major
                + "&os=windows&arch=x64&archive_type=zip&java_package_type=jdk&latest=true&release_status=ga&availability_types=CA&certifications=tck", cache, job)));
            foreach (var item in entries ?? new List<object>())
            {
                var entry = Json.AsObject(item);
                string name = Json.Str(entry, "name");
                if (!Regex.IsMatch(name ?? "", @"^zulu[0-9][0-9.]*-ca-jdk[0-9][0-9.u]*-win_x64\.zip$", RegexOptions.IgnoreCase)
                    || !Guid.TryParse(Json.Str(entry, "package_uuid"), out var id)) continue;
                var detail = Json.AsObject(Json.Parse(Metadata(api + id.ToString("D"), cache, job)));
                string url = Json.Str(detail, "download_url"), hash = Json.Str(detail, "sha256_hash");
                if (!OfficialUrl(url, "cdn.azul.com", "/zulu/bin/")
                    || !string.Equals(new Uri(url).AbsolutePath, "/zulu/bin/" + name, StringComparison.Ordinal)
                    || !IsSha256(hash)) continue;
                return new Package { Vendor = "zulu", Name = name, Url = new Uri(url).AbsoluteUri, Hash = hash, Size = Json.Long(detail, "size", -1) };
            }
            throw new IOException("Azul 未提供可验证的 Windows x64 JDK ZIP");
        }

        private static Package Corretto(int major, string cache, Job job)
        {
            const string host = "corretto.aws";
            string name = "amazon-corretto-" + major + "-x64-windows-jdk.zip";
            string latest = "https://" + host + "/downloads/latest/" + name;
            // Resolve the official alias manually. Never follow arbitrary redirects (including GitHub).
            string headers = Metadata(latest, cache, job, head: true, allowRedirect: true);
            var location = Regex.Match(headers, @"(?im)^location:\s*([^\r\n]+)");
            if (!location.Success || !Uri.TryCreate(new Uri(latest), location.Groups[1].Value.Trim(), out var pinned)
                || !OfficialUrl(pinned.AbsoluteUri, host, "/downloads/resources/")
                || !Regex.IsMatch(pinned.AbsolutePath, @"^/downloads/resources/" + major
                    + @"(?:\.[0-9]+)+/amazon-corretto-[0-9.]+-windows-x64-jdk\.zip$"))
                throw new IOException("Corretto 未提供预期的固定版本下载地址");
            string hash = Metadata("https://" + host + "/downloads/latest_sha256/" + name, cache, job).Trim();
            if (!IsSha256(hash)) throw new IOException("Corretto 官方 SHA-256 无效");
            return new Package { Vendor = "corretto", Name = Path.GetFileName(pinned.AbsolutePath), Url = pinned.AbsoluteUri, Hash = hash };
        }

        private static Package Microsoft(int major, string cache, Job job)
        {
            const string aliasPrefix = "/download-jdk/";
            string latest = "https://aka.ms" + aliasPrefix + "microsoft-jdk-" + major + "-windows-x64.zip";
            string pattern = "microsoft-jdk-" + major + @"(?:\.[0-9]+)+(?:-[0-9]+)?-windows-x64\.zip";
            var alias = RedirectLocation(latest, cache, job);
            if (!OfficialUrl(alias, "aka.ms", aliasPrefix)
                || !Regex.IsMatch(new Uri(alias).AbsolutePath, "^" + aliasPrefix + pattern + "$"))
                throw new IOException("Microsoft 未提供预期的固定版本下载地址");

            var archive = RedirectLocation(alias, cache, job);
            var checksum = RedirectLocation(alias + ".sha256sum.txt", cache, job);
            const string cdn = "download.visualstudio.microsoft.com", cdnPrefix = "/download/pr/";
            const string cdnPath = @"^/download/pr/[a-fA-F0-9-]{36}/[a-fA-F0-9]+/";
            if (!OfficialUrl(archive, cdn, cdnPrefix) || !OfficialUrl(checksum, cdn, cdnPrefix)
                || !Regex.IsMatch(new Uri(archive).AbsolutePath, cdnPath + pattern + "$")
                || !Regex.IsMatch(new Uri(checksum).AbsolutePath, cdnPath
                    + Regex.Escape(Path.GetFileName(new Uri(archive).AbsolutePath)) + @"\.sha256sum\.txt$"))
                throw new IOException("Microsoft 未提供预期的 CDN 安装包或校验文件");

            string name = Path.GetFileName(new Uri(archive).AbsolutePath);
            string hash = MicrosoftHash(Metadata(checksum, cache, job), name);
            return new Package { Vendor = "microsoft", Name = name, Url = archive, Hash = hash, Size = -1 };
        }

        private static string MicrosoftHash(string metadata, string archiveName)
        {
            var fields = metadata.Trim().Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length != 2 || !IsSha256(fields[0])
                || !string.Equals(fields[1], archiveName, StringComparison.Ordinal))
                throw new IOException("Microsoft 官方 SHA-256 无效或文件名不匹配");
            return fields[0];
        }

        private static string RedirectLocation(string url, string cache, Job job)
        {
            string headers = Metadata(url, cache, job, head: true, allowRedirect: true);
            var match = Regex.Match(headers, @"(?im)^location:[ \t]*([^\r\n]+)");
            if (!match.Success || !Uri.TryCreate(new Uri(url), match.Groups[1].Value.Trim(), out var target))
                throw new IOException("官方下载源未返回有效的重定向地址");
            return target.AbsoluteUri;
        }

        internal static bool OfficialUrl(string value, string host, string prefix) =>
            Uri.TryCreate(value, UriKind.Absolute, out var u) && u.Scheme == "https" && u.IsDefaultPort
            && string.IsNullOrEmpty(u.UserInfo) && string.IsNullOrEmpty(u.Fragment) && string.IsNullOrEmpty(u.Query)
            && string.Equals(u.Host, host, StringComparison.OrdinalIgnoreCase) && u.AbsolutePath.StartsWith(prefix, StringComparison.Ordinal);

        private static bool IsSha256(string hash) => hash != null && hash.Length == 64 && hash.All(Uri.IsHexDigit);

        private static string Metadata(string url, string cache, Job job, bool head = false, bool allowRedirect = false)
        {
            string path = Path.Combine(cache, ".pel-java-meta-" + Guid.NewGuid().ToString("N"));
            try
            {
                Request(url, path, 1024 * 1024, 18, job, head, allowRedirect);
                return File.ReadAllText(path);
            }
            finally { U.TryDelete(path); }
        }

        private static void Request(string url, string output, long limit, int timeoutSeconds, Job job,
            bool head = false, bool allowRedirect = false)
        {
            string curl = Path.Combine(Environment.SystemDirectory, "curl.exe");
            if (!File.Exists(curl)) throw new IOException("系统缺少 curl.exe，无法使用防卡死的自动下载");
            // -q disables user curl config; no -L, so metadata cannot jump to GitHub.
            string args = "-q --silent --show-error --fail --proto =https --connect-timeout 12 --speed-limit 1 --speed-time 20"
                + " --max-time " + timeoutSeconds + " --max-filesize " + limit + " --write-out \"%{http_code}\""
                + (head ? " --head" : "") + " --output \"" + output + "\" \"" + url + "\"";
            using (var process = Process.Start(new ProcessStartInfo(curl, args) {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
            }))
            {
                var result = process.StandardOutput.ReadToEndAsync();
                var errors = process.StandardError.ReadToEndAsync();
                var watch = Stopwatch.StartNew();
                try
                {
                    while (!process.WaitForExit(250))
                    {
                        job.CancellationToken.ThrowIfCancellationRequested();
                        if (watch.Elapsed.TotalSeconds > timeoutSeconds + 3) throw new TimeoutException("下载进程超时");
                        var file = new FileInfo(output);
                        if (file.Exists && file.Length > limit) throw new IOException("下载文件超过大小限制");
                        }
                    job.CancellationToken.ThrowIfCancellationRequested();
                    string status = result.GetAwaiter().GetResult().Trim();
                    if (process.ExitCode != 0)
                        throw new IOException("官方下载请求失败（curl " + process.ExitCode + "）：" + errors.GetAwaiter().GetResult().Trim());
                    if (status != "200" && !(allowRedirect && (status == "301" || status == "302" || status == "307" || status == "308")))
                        throw new IOException("官方下载返回 HTTP " + status + "，未跟随重定向");
                    if (new FileInfo(output).Length > limit) throw new IOException("下载文件超过大小限制");
                }
                finally { if (!process.HasExited) { try { process.Kill(); process.WaitForExit(3000); } catch { } } }
            }
        }
    }
}
