using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Geode.Core;

namespace Pel
{
    // Only the pinned archive is cached. No origin, path or URL comes from the page.
    internal sealed class RufflePackage
    {
        internal const int Size = 10649994;
        private const string Digest = "9c08a0220a79dbe410435499d576d7ce6d0f146b4691ceb1e4e4d46ed2cf0bc4";
        private const string FileName = "ruffle-0.8.0-web-selfhosted.zip";
        private const string Primary = "https://raw.githubusercontent.com/Xiu-Tian/Peaceful-Eco-Launcher/main/games/Flash/Ruffle/" + FileName;
        private const string Release = "https://github.com/ruffle-rs/ruffle/releases/download/v0.8.0/" + FileName;
        private static readonly string DirectoryPath = Path.Combine(Path.GetPathRoot(Environment.SystemDirectory),
            @"PeacefulEcoLauncher\Games\Flash\Ruffle");
        private static readonly SemaphoreSlim Gate = new SemaphoreSlim(1, 1);
        private static readonly string[] Files = {
            "ruffle.js", "ruffle_web_bg.QDRSAAAZ.wasm", "ruffle_web-wasm_mvp_bg.UMWKJ7EM.wasm"
        };
        private readonly byte[] archive;

        private RufflePackage(byte[] data)
        {
            using var sha = SHA256.Create();
            if (data.Length != Size || !string.Equals(BitConverter.ToString(sha.ComputeHash(data)).Replace("-", ""),
                Digest, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Ruffle 组件校验失败。");
            using var zip = new ZipArchive(new MemoryStream(data, false), ZipArchiveMode.Read);
            var names = new HashSet<string>(StringComparer.Ordinal);
            long remaining = 64L * 1024 * 1024;
            foreach (var entry in zip.Entries)
            {
                string name = entry.FullName;
                if (name.IndexOfAny(new[] { '/', '\\', ':' }) >= 0 || name == "." || name == ".." ||
                    !names.Add(name) || entry.Length <= 0 || entry.Length > remaining)
                    throw new InvalidDataException("Ruffle 组件包含无效文件。");
                remaining -= entry.Length;
            }
            if (!names.IsSupersetOf(Files)) throw new InvalidDataException("Ruffle 组件不完整。");
            archive = data;
        }

        internal bool TryGetFile(string name, out byte[] bytes)
        {
            bytes = null;
            if (Array.IndexOf(Files, name) < 0) return false;
            // Each request has a private reader; uncompressed WASM isn't retained between games.
            using var zip = new ZipArchive(new MemoryStream(archive, false), ZipArchiveMode.Read);
            var entry = zip.GetEntry(name);
            using var stream = entry.Open();
            var data = new byte[(int)entry.Length];
            for (int offset = 0; offset < data.Length;)
            {
                int read = stream.Read(data, offset, data.Length - offset);
                if (read == 0) return false;
                offset += read;
            }
            if (stream.ReadByte() != -1) return false;
            bytes = data;
            return true;
        }

        // Check every ancestor before descending, including when cleaning up a failed install.
        private static bool CheckDirectory(DirectoryInfo directory, bool create)
        {
            if (directory.Parent == null) return true;
            if (!CheckDirectory(directory.Parent, create)) return false;
            if (!directory.Exists)
            {
                if (!create) return false;
                directory.Create();
            }
            if ((File.GetAttributes(directory.FullName) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Ruffle 组件目录包含链接。");
            return true;
        }

        private static bool RegularFile(string path)
        {
            try
            {
                if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                    throw new IOException("Ruffle 组件路径不是普通文件。");
                return true;
            }
            catch (FileNotFoundException) { return false; }
        }

        private static RufflePackage Cached(string path, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (!CheckDirectory(new DirectoryInfo(DirectoryPath), false) || !RegularFile(path)) return null;
            using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (input.Length != Size) return null;
            using var reader = new BinaryReader(input);
            var bytes = reader.ReadBytes(Size);
            token.ThrowIfCancellationRequested();
            try { return new RufflePackage(bytes); }
            catch (InvalidDataException) { return null; }
        }

        internal static Task<RufflePackage> LoadAsync(bool download, IProgress<long> progress, CancellationToken token)
        {
            // Keep disk I/O and hashing off the WebView thread. Cache-only probes never wait for a download.
            return Task.Run(async () => {
                string path = Path.Combine(DirectoryPath, FileName);
                if (!download)
                {
                    try { return Cached(path, token); }
                    catch (IOException) { return null; }
                    catch (UnauthorizedAccessException) { return null; }
                }
                await Gate.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    var cached = Cached(path, token);
                    if (cached != null) return cached;
                    CheckDirectory(new DirectoryInfo(DirectoryPath), true);
                    return await InstallAsync(path, progress, token).ConfigureAwait(false);
                }
                finally { Gate.Release(); }
            }, token);
        }

        private static async Task<RufflePackage> InstallAsync(string path, IProgress<long> progress, CancellationToken token)
        {
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                RufflePackage package;
                using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    try { package = await FetchAsync(Primary, progress, token).ConfigureAwait(false); }
                    catch (Exception ex) when (ex is IOException || ex is InvalidDataException)
                    {
                        token.ThrowIfCancellationRequested();
                        package = await FetchAsync(Release, progress, token).ConfigureAwait(false);
                    }
                    token.ThrowIfCancellationRequested();
                    await output.WriteAsync(package.archive, 0, Size, token).ConfigureAwait(false);
                }
                token.ThrowIfCancellationRequested();
                if (!CheckDirectory(new DirectoryInfo(DirectoryPath), false) || !RegularFile(temp))
                    throw new IOException("Ruffle 组件目录已变化。");
                if (RegularFile(path)) File.Replace(temp, path, null);
                else File.Move(temp, path);
                return package;
            }
            finally
            {
                try { if (CheckDirectory(new DirectoryInfo(DirectoryPath), false) && RegularFile(temp)) File.Delete(temp); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        private static bool ReleaseAsset(Uri uri) =>
            uri != null && uri.IsAbsoluteUri && uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort &&
            uri.UserInfo.Length == 0 && uri.Fragment.Length == 0 &&
            (uri.Host == "release-assets.githubusercontent.com" || uri.Host == "objects.githubusercontent.com") &&
            uri.AbsolutePath.StartsWith("/github-production-release-asset", StringComparison.Ordinal);

        private static async Task<RufflePackage> FetchAsync(string source, IProgress<long> progress, CancellationToken token)
        {
            var client = Downloader.TransferClientFor(Downloader.UseSystemProxy, allowRedirect: false);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromMinutes(5));
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            var ct = idle.Token;
            try
            {
                var uri = new Uri(source);
                for (int hop = 0; ; hop++)
                {
                    idle.CancelAfter(TimeSpan.FromSeconds(45));
                    using var request = new HttpRequestMessage(HttpMethod.Get, uri);
                    request.Properties[AbortableFileTransport.FileRequest] = true;
                    using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                    int status = (int)response.StatusCode;
                    if (hop == 0 && source == Release && (status == 301 || status == 302 || status == 303 || status == 307 || status == 308)
                        && ReleaseAsset(response.Headers.Location))
                    {
                        uri = response.Headers.Location;
                        continue;
                    }
                    if (status != 200) throw new IOException("Ruffle 组件下载失败，HTTP " + status + "。");
                    long? length = response.Content.Headers.ContentLength;
                    if (length.HasValue && length != Size) throw new InvalidDataException("Ruffle 组件大小不符。");
                    using var input = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
                    var data = new byte[Size];
                    int received = 0, reported = 0;
                    while (received < Size)
                    {
                        idle.CancelAfter(TimeSpan.FromSeconds(45));
                        int read = await input.ReadAsync(data, received, Math.Min(65536, Size - received), ct).ConfigureAwait(false);
                        if (read == 0) throw new InvalidDataException("Ruffle 组件下载不完整。");
                        received += read;
                        if (received == Size || received - reported >= 65536)
                        {
                            progress?.Report(received);
                            reported = received;
                        }
                    }
                    if (await input.ReadAsync(new byte[1], 0, 1, ct).ConfigureAwait(false) != 0)
                        throw new InvalidDataException("Ruffle 组件超出大小限制。");
                    return new RufflePackage(data);
                }
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            { throw new IOException("Ruffle 组件下载超时。"); }
            catch (Exception ex) when (ex is HttpRequestException || ex is WebException)
            { throw new IOException("Ruffle 组件下载失败，请检查网络连接。"); }
        }
    }
}
