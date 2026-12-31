using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Geode.Core;

namespace Pel
{
    internal static class LandlordAudio
    {
        // Pin each resource. Neither a room peer nor the WebView supplies a URL, hash or path.
        private const string DirectoryPath = @"C:\PeacefulEcoLauncher\Games\斗地主\Audio";
        private const string LegacyDirectoryPath = @"C:\Peaceful Eco Launcher\Games\斗地主\Audio";
        private const string FileName = "pel-table-v2.json";
        private const string BaseUrl = "https://raw.githubusercontent.com/Xiu-Tian/Peaceful-Eco-Launcher/main/games/斗地主/";
        private const int ExpectedBytes = 93290;
        private const string ExpectedSha256 = "5ed400d7424daee650c619a97554f2fe9867e959bc18662c1e38888c968cd16e";
        private const string MusicFileName = "pel-music-v1.zip";
        private const int MusicBytes = 2443739;
        private const string MusicSha256 = "6d6ddd18a4b1296f82835e9169782827beb366a59751e7261224cf46f319e09e";
        private const string ClassicFileName = "landlord-classic-v1.json";
        private const int ClassicBytes = 3328945;
        private const string ClassicSha256 = "21e26571e78b16ef298294206ae89ed464bdf3cb0e8b465e72fa2cbcc43fbcef";
        private static readonly string[] TrackNames = {
            "lobby1.mp3", "lobby2.mp3", "lobby3.mp3", "tense1.mp3", "tense2.mp3",
            "win1.mp3", "win2.mp3", "lose1.mp3", "lose2.mp3"
        };

        private sealed class Pack
        {
            internal readonly string Name, Hash;
            internal readonly int Size;
            internal readonly SemaphoreSlim Gate = new SemaphoreSlim(1, 1);
            internal Pack(string name, int size, string hash) { Name = name; Size = size; Hash = hash; }
        }
        private static readonly Pack Table = new Pack(FileName, ExpectedBytes, ExpectedSha256);
        private static readonly Pack Music = new Pack(MusicFileName, MusicBytes, MusicSha256);
        private static readonly Pack Classic = new Pack(ClassicFileName, ClassicBytes, ClassicSha256);

        internal static async Task<object> RequestAsync(string action, IProgress<object> progress)
        {
            string track = action?.StartsWith("track:", StringComparison.Ordinal) == true ? action.Substring(6) : null;
            if (track != null && Array.IndexOf(TrackNames, track) < 0)
                throw new ArgumentException("无效的斗地主音乐曲目。");
            var pack = action == "classic" ? Classic : action == "music" || track != null ? Music : Table;
            if (pack == Table && action != "status" && action != "load" && action != "install")
                throw new ArgumentException("无效的斗地主资源操作。");
            try
            {
                string path = Path.Combine(DirectoryPath, pack.Name);
                var directory = new DirectoryInfo(DirectoryPath);
                var bytes = CheckDirectory(directory, false) ? ReadCache(path, pack) : null;
                if (bytes == null)
                {
                    // A status check can report an offline copy without writing
                    // anything. Migrate it only when the table actually needs it.
                    if (pack == Table) bytes = ReadLegacy();
                    if (action == "install" || action == "music" || action == "classic" || (action == "load" && bytes != null))
                    {
                        await pack.Gate.WaitAsync().ConfigureAwait(false);
                        try
                        {
                            CheckDirectory(new DirectoryInfo(DirectoryPath), true);
                            bytes = ReadCache(path, pack) ?? await InstallAsync(path, pack, bytes, progress).ConfigureAwait(false);
                        }
                        finally { pack.Gate.Release(); }
                    }
                }
                if (pack == Music) return MusicResponse(bytes, track);
                if (pack == Classic) return new { ready = true, bytes = pack.Size, data = Encoding.UTF8.GetString(bytes) };
                return new {
                    ready = bytes != null, bytes = ExpectedBytes,
                    data = action == "status" || bytes == null ? null : Convert.ToBase64String(bytes)
                };
            }
            catch (UnauthorizedAccessException)
            {
                throw new IOException("没有权限读写斗地主资源目录，请检查 " + DirectoryPath + " 的访问权限。");
            }
        }

        // Inspect only the verified bytes. No entry is ever extracted to disk or
        // used as a filesystem path; a track request cannot trigger a download.
        private static object MusicResponse(byte[] bytes, string track)
        {
            if (bytes == null) return new { ready = false, data = (string)null };
            using var zip = new ZipArchive(new MemoryStream(bytes, false), ZipArchiveMode.Read);
            if (zip.Entries.Count != TrackNames.Length) throw new InvalidDataException("斗地主音乐包曲目数量不符。");
            var tracks = new List<object>();
            foreach (string name in TrackNames)
            {
                if (track != null && track != name) continue;
                var entry = zip.GetEntry(name);
                if (entry == null || entry.Length <= 0 || entry.Length > 16 * 1024 * 1024)
                    throw new InvalidDataException("斗地主音乐包曲目无效。");
                using var reader = new BinaryReader(entry.Open());
                byte[] content = reader.ReadBytes((int)entry.Length);
                if (content.Length != entry.Length || reader.BaseStream.ReadByte() != -1)
                    throw new InvalidDataException("斗地主音乐曲目大小不符。");
                if (track != null) return new { ready = true, data = Convert.ToBase64String(content) };
                tracks.Add(new { name, id = Sha256(content) });
            }
            return new { ready = true, tracks };
        }

        // Validate each existing ancestor before creating the next directory.
        private static bool CheckDirectory(DirectoryInfo directory, bool create)
        {
            if (directory.Parent == null) return true;
            if (!CheckDirectory(directory.Parent, create)) return false;
            if (!directory.Exists)
            {
                if (File.Exists(directory.FullName))
                    throw new IOException("斗地主资源目录被同名文件占用，请检查 " + directory.FullName + "。");
                if (!create) return false;
                directory.Create();
            }
            if ((File.GetAttributes(directory.FullName) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("斗地主资源目录包含链接，已停止访问。");
            return true;
        }

        private static bool RegularFile(string path)
        {
            try
            {
                if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                    throw new IOException("斗地主资源路径不是普通文件，已停止访问。");
                return true;
            }
            catch (FileNotFoundException) { return false; }
        }

        private static string Sha256(byte[] bytes)
        {
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
        }

        private static bool Matches(byte[] bytes, Pack pack) =>
            bytes.Length == pack.Size && string.Equals(Sha256(bytes), pack.Hash, StringComparison.OrdinalIgnoreCase);

        private static byte[] ReadCache(string path, Pack pack)
        {
            if (!RegularFile(path)) return null;
            using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            using (var reader = new BinaryReader(file))
            {
                if (file.Length != pack.Size) return null;
                byte[] bytes = reader.ReadBytes(pack.Size);
                return Matches(bytes, pack) ? bytes : null;
            }
        }

        private static byte[] ReadLegacy()
        {
            try
            {
                if (CheckDirectory(new DirectoryInfo(LegacyDirectoryPath), false))
                    return ReadCache(Path.Combine(LegacyDirectoryPath, FileName), Table);
            }
            // An unreadable or linked legacy folder must not block a fresh install.
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return null;
        }

        private static async Task<byte[]> InstallAsync(string path, Pack pack, byte[] legacy, IProgress<object> progress)
        {
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            byte[] bytes;
            try
            {
                // Fail on unwritable storage before starting any network request.
                using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    bytes = legacy ?? await DownloadAsync(pack, progress).ConfigureAwait(false);
                    if (!Matches(bytes, pack)) throw new InvalidDataException("斗地主资源校验失败，请重新下载。");
                    output.Write(bytes, 0, bytes.Length);
                }
                if (!CheckDirectory(new DirectoryInfo(DirectoryPath), false) || !RegularFile(temp))
                    throw new IOException("斗地主资源目录已变化，请重试。");
                if (RegularFile(path)) File.Replace(temp, path, null);
                else File.Move(temp, path);
                if (legacy != null) progress?.Report(new { received = bytes.Length, total = pack.Size });
                return bytes;
            }
            finally
            {
                try { if (CheckDirectory(new DirectoryInfo(DirectoryPath), false) && File.Exists(temp)) File.Delete(temp); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        private static async Task<byte[]> DownloadAsync(Pack pack, IProgress<object> progress)
        {
            var client = Downloader.TransferClientFor(Downloader.UseSystemProxy, allowRedirect: false);
            using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45)))
            using (var request = new HttpRequestMessage(HttpMethod.Get, BaseUrl + (pack == Classic ? "" : "Effects/") + pack.Name))
            {
                request.Properties[AbortableFileTransport.FileRequest] = true;
                var ct = timeout.Token;
                try
                {
                    using (var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
                    {
                        if (response.StatusCode != HttpStatusCode.OK)
                            throw new IOException("斗地主资源下载失败，HTTP " + (int)response.StatusCode + "。");
                        long? length = response.Content.Headers.ContentLength;
                        if (length.HasValue && length.Value != pack.Size)
                            throw new InvalidDataException("斗地主资源大小不符，请重新下载。");
                        using (var input = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                        {
                            int received = 0, reported = 0;
                            var bytes = new byte[pack.Size];
                            while (received < bytes.Length)
                            {
                                int read = await input.ReadAsync(bytes, received, Math.Min(32768, bytes.Length - received), ct).ConfigureAwait(false);
                                if (read == 0) throw new InvalidDataException("斗地主资源下载不完整，请重试。");
                                received += read;
                                if (received - reported >= 32768 || received == bytes.Length)
                                {
                                    progress?.Report(new { received, total = pack.Size });
                                    reported = received;
                                }
                            }
                            if (await input.ReadAsync(new byte[1], 0, 1, ct).ConfigureAwait(false) != 0)
                                throw new InvalidDataException("斗地主资源超出大小限制。");
                            return bytes;
                        }
                    }
                }
                catch (OperationCanceledException) { throw new IOException("斗地主资源下载超时，请重试。"); }
                catch (Exception ex) when (ex is HttpRequestException || ex is WebException)
                {
                    throw new IOException("斗地主资源下载失败，请检查网络连接后重试。", ex);
                }
            }
        }
    }
}
