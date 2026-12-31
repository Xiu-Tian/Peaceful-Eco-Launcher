using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Pel
{
    /// <summary>Discovers direct MP3 tracks and album artwork in Picture folders under GitHub music folders.</summary>
    internal static class HomeMusicCache
    {
        private const string BaseUrl = "https://raw.githubusercontent.com/Xiu-Tian/Peaceful-Eco-Launcher/main/music/";
        private const string TreeUrl = "https://api.github.com/repos/Xiu-Tian/Peaceful-Eco-Launcher/git/trees/main?recursive=1";
        private const long MaxTrackBytes = 64L * 1024 * 1024;
        private const long MaxCoverBytes = 8L * 1024 * 1024;
        private const long MaxLyricsBytes = 2L * 1024 * 1024;
        private const string LyricsExtension = ".lrc";
        private static readonly HashSet<string> ImageExts = new HashSet<string>(
            new[] { ".png", ".jpg", ".jpeg", ".webp", ".gif", ".avif", ".bmp" }, StringComparer.OrdinalIgnoreCase);
        private static volatile Dictionary<string, string> KnownPaths = new Dictionary<string, string>(StringComparer.Ordinal);
        private static readonly SemaphoreSlim LibraryGate = new SemaphoreSlim(1, 1);
        private static byte[] lastTreeHash;
        private static List<Dictionary<string, object>> lastOnlineTracks;
        private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates =
            new ConcurrentDictionary<string, SemaphoreSlim>(StringComparer.Ordinal);
        private static readonly object MigrationLock = new object();
        private static bool migrationDone;
        private static readonly HttpClient TagClient = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        private static readonly SemaphoreSlim TagSlots = new SemaphoreSlim(3);

        // Keep music beside the multiplayer module, outside the disposable cache quota.
        internal static string MusicDirectory
        {
            get
            {
                string configured = Environment.GetEnvironmentVariable("PEL_MUSIC_DIR");
                if (!string.IsNullOrWhiteSpace(configured)) return Path.GetFullPath(configured);
                string root = Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.System));
                if (string.IsNullOrWhiteSpace(root)) throw new IOException("无法识别 Windows 系统盘。");
                return Path.Combine(root, "PeacefulEcoLauncher", "Music");
            }
        }

        private static void PrepareMusicDirectory()
        {
            lock (MigrationLock)
            {
                string directory = MusicDirectory;
                Directory.CreateDirectory(directory);
                if (migrationDone) return;
                try
                {
                    string old = Path.Combine(ReleaseImageCache.CacheDirectory, "home-music");
                    if (Directory.Exists(old))
                    {
                        foreach (string source in Directory.GetFiles(old))
                        {
                            string name = Path.GetFileName(source);
                            if (name != "library.json" && !Regex.IsMatch(name,
                                @"^(track-[a-f0-9]{20}\.mp3|lyrics-[a-f0-9]{20}\.lrc|cover-[a-f0-9]{20}\.[a-z0-9]+(?:\.192\.png)?)$",
                                RegexOptions.IgnoreCase)) continue;
                            string target = Path.Combine(directory, name);
                            if (!File.Exists(target))
                            {
                                string temp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
                                try
                                {
                                    File.Copy(source, temp, false);
                                    File.Move(temp, target);
                                }
                                finally { try { if (File.Exists(temp)) File.Delete(temp); } catch { } }
                            }
                        }
                    }
                    migrationDone = true;
                }
                catch (Exception ex) { Geode.Core.Log.Info("旧音乐缓存迁移失败，下次重试：" + ex.Message); }
            }
        }

        internal static async Task<object> LibraryAsync(bool force = false)
        {
            await LibraryGate.WaitAsync().ConfigureAwait(false);
            try { return await Task.Run(() => LoadLibrary(force)).ConfigureAwait(false); }
            finally { LibraryGate.Release(); }
        }

        private static object LoadLibrary(bool force)
        {
            PrepareMusicDirectory();
            string cacheFile = Path.Combine(MusicDirectory, "library.json");
            // A quick relaunch need not download and parse the entire Git tree.
            if (!force && File.Exists(cacheFile))
            {
                var age = DateTime.UtcNow - File.GetLastWriteTimeUtc(cacheFile);
                if (age >= TimeSpan.Zero && age < TimeSpan.FromMinutes(15))
                {
                    var recent = ReadSavedLibrary(cacheFile);
                    if (recent != null)
                    {
                        SetKnownTracks(recent);
                        return new Dictionary<string, object> { { "tracks", recent }, { "source", "cache" }, { "cacheHit", true } };
                    }
                }
            }
            List<Dictionary<string, object>> tracks = null;
            try
            {
                byte[] bytes = Geode.Core.Downloader.GetBytes(TreeUrl, TreeUrl, null);
                byte[] hash;
                using (var sha = SHA256.Create()) hash = sha.ComputeHash(bytes);
                if (lastTreeHash == null || !lastTreeHash.SequenceEqual(hash))
                {
                    lastOnlineTracks = ParseLibraryTree(new UTF8Encoding(false, true).GetString(bytes));
                    lastTreeHash = hash;
                }
                tracks = lastOnlineTracks;
            }
            catch (Exception ex) { Geode.Core.Log.Info("音乐库目录同步失败，沿用上次缓存：" + ex.Message); }

            // An empty, complete online tree is authoritative, not a sync failure.
            if (tracks != null)
            {
                string json = Json.Stringify(tracks);
                string temp = cacheFile + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    if (!File.Exists(cacheFile) || File.ReadAllText(cacheFile, Encoding.UTF8) != json)
                    {
                        File.WriteAllText(temp, json, Encoding.UTF8);
                        if (File.Exists(cacheFile)) File.Replace(temp, cacheFile, null);
                        else File.Move(temp, cacheFile);
                    }
                }
                catch (Exception ex) { Geode.Core.Log.Info("音乐库缓存写入失败，使用本次在线曲库：" + ex.Message); }
                finally { try { if (File.Exists(temp)) File.Delete(temp); } catch { } }
                SetKnownTracks(tracks);
                return new Dictionary<string, object> { { "tracks", tracks }, { "source", "online" } };
            }

            var saved = ReadSavedLibrary(cacheFile);
            if (saved != null)
            {
                SetKnownTracks(saved);
                return new Dictionary<string, object> { { "tracks", saved }, { "source", "cache" } };
            }
            return new Dictionary<string, object>
            {
                { "tracks", new List<Dictionary<string, object>>() },
                { "source", "unavailable" }
            };
        }

        private static List<Dictionary<string, object>> ReadSavedLibrary(string file)
        {
            try
            {
                // Only a real JSON array can represent a saved empty library.
                var rows = Json.Parse(File.ReadAllText(file, Encoding.UTF8)) as System.Collections.IList;
                if (rows == null) return null;
                var saved = rows.Cast<object>().Select(Json.Obj).ToList();
                return saved.All(track => IsTrackPath(Json.Pick(track, "path") as string)
                    && !string.IsNullOrWhiteSpace(Json.Pick(track, "fileName") as string)) ? saved : null;
            }
            catch { return null; }
        }

        private static bool IsSafePart(string part)
        {
            return !string.IsNullOrWhiteSpace(part) && part.Length <= 180 && part != "." && part != ".."
                && !part.Any(char.IsControl) && part.IndexOfAny(new[] { '/', (char)92, ':' }) < 0;
        }

        private static bool IsSafeMusicPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || path.Length > 400 || path.StartsWith("/", StringComparison.Ordinal)) return false;
            string[] parts = path.Split('/');
            return (parts.Length == 2 || (parts.Length == 3 && string.Equals(parts[1], "Picture", StringComparison.OrdinalIgnoreCase)))
                && parts.All(IsSafePart);
        }

        private static bool IsTrackPath(string path)
        {
            return IsSafeMusicPath(path) && path.Split('/').Length == 2
                && path.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase);
        }

        private static void SetKnownTracks(List<Dictionary<string, object>> tracks)
        {
            var paths = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var track in tracks)
            {
                string path = Json.Str(Json.Pick(track, "path"), "");
                if (IsTrackPath(path)) paths[path] = Json.Str(Json.Pick(track, "trackRevision"), "");
                string cover = Json.Str(Json.Pick(track, "coverPath"), "");
                if (IsSafeMusicPath(cover) && ImageExts.Contains(Path.GetExtension(cover)))
                    paths[cover] = Json.Str(Json.Pick(track, "coverRevision"), "");
                string lyrics = Json.Str(Json.Pick(track, "lyricPath"), "");
                if (IsSafeMusicPath(lyrics) && string.Equals(Path.GetExtension(lyrics), LyricsExtension, StringComparison.OrdinalIgnoreCase))
                    paths[lyrics] = Json.Str(Json.Pick(track, "lyricRevision"), "");
            }
            KnownPaths = paths;
        }

        internal static List<Dictionary<string, object>> ParseLibraryTree(string json)
        {
            object root = Json.Parse(json);
            var tree = Json.Pick(root, "tree") as System.Collections.IList;
            if (tree == null || !(Json.Pick(root, "truncated") is bool truncated) || truncated)
                throw new InvalidDataException("音乐库目录列表不完整");
            var files = tree.Cast<object>()
                .Select(row =>
                {
                    string path = Json.Pick(row, "path") as string, type = Json.Pick(row, "type") as string;
                    string mode = Json.Pick(row, "mode") as string, sha = Json.Pick(row, "sha") as string;
                    bool validMode = (type == "blob" && (mode == "100644" || mode == "100755" || mode == "120000"))
                        || (type == "tree" && mode == "040000") || (type == "commit" && mode == "160000");
                    if (!validMode || string.IsNullOrWhiteSpace(sha) || string.IsNullOrWhiteSpace(path)
                        || path.Split('/').Any(part => part == "" || part == "." || part == ".."))
                        throw new InvalidDataException("音乐库目录条目无效");
                    return new { Path = path, Type = type, Mode = mode, Sha = sha };
                })
                .Where(row => row.Type == "blob" && (row.Mode == "100644" || row.Mode == "100755")
                    && row.Path.StartsWith("music/", StringComparison.Ordinal)
                    && (row.Path.Substring("music/".Length).Split('/').Length == 2
                        || (row.Path.Substring("music/".Length).Split('/').Length == 3
                            && string.Equals(row.Path.Substring("music/".Length).Split('/')[1], "Picture", StringComparison.OrdinalIgnoreCase)))
                    && row.Path.Substring("music/".Length).Split('/').All(IsSafePart))
                .OrderBy(row => row.Path, StringComparer.OrdinalIgnoreCase).ThenBy(row => row.Path, StringComparer.Ordinal).ToList();

            var songs = files.Where(row => row.Path.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase)).ToList();
            var lyrics = files.Where(row => string.Equals(Path.GetExtension(row.Path), LyricsExtension, StringComparison.OrdinalIgnoreCase))
                .GroupBy(row => Path.ChangeExtension(row.Path, LyricsExtension), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
            var singlesHashes = new HashSet<string>(songs
                .Where(row => row.Path.StartsWith("music/singles/", StringComparison.Ordinal) && !string.IsNullOrEmpty(row.Sha))
                .Select(row => row.Sha), StringComparer.OrdinalIgnoreCase);
            songs = songs.Where(row => !row.Path.StartsWith("music/life-ost/", StringComparison.Ordinal)
                || string.IsNullOrEmpty(row.Sha) || !singlesHashes.Contains(row.Sha)).ToList();

            var covers = files.Where(row => ImageExts.Contains(Path.GetExtension(row.Path)))
                .GroupBy(row =>
                {
                    string[] parts = row.Path.Substring("music/".Length).Split('/');
                    return parts.Length == 3 ? parts[0] : parts[0];
                }, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.ToList(), StringComparer.Ordinal);

            var tracks = new List<Dictionary<string, object>>();
            foreach (var row in songs)
            {
                string relative = row.Path.Substring("music/".Length);
                string[] parts = relative.Split('/');
                var track = ToTrack(parts[1]);
                track["path"] = relative;
                track["trackRevision"] = row.Sha;
                track["albumId"] = parts[0];
                track["albumTitle"] = parts[0];
                string lyricKey = Path.ChangeExtension(row.Path, LyricsExtension);
                if (lyrics.TryGetValue(lyricKey, out var lyric))
                {
                    track["lyricPath"] = lyric.Path.Substring("music/".Length);
                    track["lyricRevision"] = lyric.Sha;
                }
                if (covers.TryGetValue(parts[0], out var albumCovers))
                {
                    string stem = Path.GetFileNameWithoutExtension(parts[1]);
                    var pictureCovers = albumCovers.Where(cover =>
                    {
                        string[] coverParts = cover.Path.Substring("music/".Length).Split('/');
                        return coverParts.Length == 3 && string.Equals(coverParts[1], "Picture", StringComparison.OrdinalIgnoreCase);
                    }).ToList();
                    var directCovers = albumCovers.Where(cover =>
                    {
                        string[] coverParts = cover.Path.Substring("music/".Length).Split('/');
                        return coverParts.Length == 2;
                    }).ToList();
                    bool single = string.Equals(parts[0], "singles", StringComparison.OrdinalIgnoreCase);
                    // Singles use a same-basename image (e.g. song.mp3 + song.png). Albums
                    // keep their artwork in Picture/; a matching image may be per-track, with
                    // cover.* or the first image as the shared album artwork fallback.
                    var matching = (single ? directCovers.Concat(pictureCovers) : pictureCovers.Concat(directCovers))
                        .FirstOrDefault(cover => string.Equals(Path.GetFileNameWithoutExtension(cover.Path), stem, StringComparison.OrdinalIgnoreCase));
                    var cover = matching;
                    if (cover == null && !single)
                    {
                        var ordered = pictureCovers.Concat(directCovers)
                            .OrderByDescending(item => string.Equals(Path.GetFileNameWithoutExtension(item.Path), "cover", StringComparison.OrdinalIgnoreCase))
                            .ThenBy(item => Path.GetFileName(item.Path), StringComparer.OrdinalIgnoreCase)
                            .ThenBy(item => Path.GetFileName(item.Path), StringComparer.Ordinal).ToList();
                        cover = ordered.FirstOrDefault();
                    }
                    if (cover != null)
                    {
                        track["coverPath"] = cover.Path.Substring("music/".Length);
                        track["coverRevision"] = cover.Sha;
                    }
                }
                tracks.Add(track);
            }
            return tracks.OrderBy(x => Json.Str(Json.Pick(x, "albumId"), ""), StringComparer.OrdinalIgnoreCase)
                .ThenBy(x => Json.Str(Json.Pick(x, "albumId"), ""), StringComparer.Ordinal)
                .ThenBy(x => Json.Str(Json.Pick(x, "fileName"), ""), StringComparer.OrdinalIgnoreCase)
                .ThenBy(x => Json.Str(Json.Pick(x, "fileName"), ""), StringComparer.Ordinal).ToList();
        }

        private static Dictionary<string, object> ToTrack(string fileName)
        {
            string stem = Path.GetFileNameWithoutExtension(fileName);
            int separator = stem.IndexOf(" - ", StringComparison.Ordinal);
            string artist = separator > 0 ? stem.Substring(0, separator) : "未知艺术家";
            string title = separator > 0 ? stem.Substring(separator + 3) : stem;
            return new Dictionary<string, object> { { "title", title }, { "artist", artist }, { "fileName", fileName } };
        }

        internal static object TrackCacheStatus(Dictionary<string, object> body)
        {
            string directory = MusicDirectory;
            var cached = new List<string>();
            foreach (object entry in Json.Arr(Json.Pick(body, "paths")))
            {
                string path = Json.Str(entry, "");
                if (!IsTrackPath(path) || !KnownPaths.ContainsKey(path)) continue;
                var file = new FileInfo(Path.Combine(directory, TrackCacheName(EncodePath(path))));
                if (file.Exists && file.Length > 0 && file.Length <= MaxTrackBytes) cached.Add(path);
            }
            return new Dictionary<string, object> { { "cached", cached } };
        }

        private static string TrackCacheName(string encodedPath)
        {
            return "track-" + Sha256(encodedPath).Substring(0, 20) + ".mp3";
        }

        internal static async Task<object> DeleteTrackCacheAsync(Dictionary<string, object> body)
        {
            string path = Json.Str(Json.Pick(body, "path"), "");
            if (!IsTrackPath(path) || !KnownPaths.ContainsKey(path))
                throw new InvalidOperationException("无效的歌曲路径");
            string name = TrackCacheName(EncodePath(path));
            var gate = Gates.GetOrAdd(name, _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync().ConfigureAwait(false);
            try
            {
                string file = Path.Combine(MusicDirectory, name);
                if (File.Exists(file)) File.Delete(file);
                return new Dictionary<string, object> { { "deleted", true } };
            }
            finally { gate.Release(); }
        }

        // Read only the ID3 header, never download an entire song just to sort it.
        internal static async Task<object> TrackOrderAsync(Dictionary<string, object> body)
        {
            var paths = Json.Arr(Json.Pick(body, "paths")).Select(x => Json.Str(x, ""))
                .Where(x => IsTrackPath(x) && KnownPaths.ContainsKey(x)).Distinct().Take(500).ToArray();
            var tasks = paths.Select(async path =>
            {
                await TagSlots.WaitAsync().ConfigureAwait(false);
                try
                {
                    string encoded = EncodePath(path);
                    string revision = KnownPaths.TryGetValue(path, out var rev) ? rev : "";
                    string dir = MusicDirectory;
                    string tagDir = Path.Combine(dir, "order-metadata");
                    string tagFile = Path.Combine(tagDir, Sha256(encoded + "@" + revision) + ".txt");
                    int disc = 0, number = 0;
                    string saved = null;
                    try { if (File.Exists(tagFile)) saved = File.ReadAllText(tagFile); } catch { }
                    if (saved != null)
                    {
                        string[] parts = saved.Split(':');
                        if (parts.Length == 2 && int.TryParse(parts[0], out disc) && int.TryParse(parts[1], out number))
                            return new Dictionary<string, object> { { "path", path }, { "disc", disc }, { "number", number } };
                    }
                    byte[] header;
                    string local = Path.Combine(dir, TrackCacheName(encoded));
                    if (File.Exists(local))
                    {
                        using (var stream = File.OpenRead(local)) header = await ReadTagHeader(stream).ConfigureAwait(false);
                    }
                    else
                    {
                        using (var request = new HttpRequestMessage(HttpMethod.Get, BaseUrl + encoded))
                        {
                            request.Headers.Range = new RangeHeaderValue(0, 524297);
                            using (var response = await TagClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false))
                            {
                                response.EnsureSuccessStatusCode();
                                using (var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                                    header = await ReadTagHeader(stream).ConfigureAwait(false);
                            }
                        }
                    }
                    ParseTrackTag(header, out disc, out number);
                    try
                    {
                        Directory.CreateDirectory(tagDir);
                        File.WriteAllText(tagFile, disc + ":" + number);
                    }
                    catch { }
                    return new Dictionary<string, object> { { "path", path }, { "disc", disc }, { "number", number } };
                }
                catch { return null; } // Network failure is not cached as a missing tag.
                finally { TagSlots.Release(); }
            });
            var results = await Task.WhenAll(tasks).ConfigureAwait(false);
            return new Dictionary<string, object> { { "tracks", results.Where(x => x != null).ToArray() } };
        }

        private static async Task<byte[]> ReadTagHeader(Stream stream, int limit = 524288)
        {
            using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20)))
                return await ReadTagHeaderCore(stream, timeout.Token, limit).ConfigureAwait(false);
        }
        private static async Task<byte[]> ReadTagHeaderCore(Stream stream, CancellationToken token, int limit)
        {
            var head = new byte[10];
            int read = 0;
            while (read < head.Length)
            {
                int n = await stream.ReadAsync(head, read, head.Length - read, token).ConfigureAwait(false);
                if (n == 0) return new byte[0];
                read += n;
            }
            if (head[0] != 'I' || head[1] != 'D' || head[2] != '3' || head.Skip(6).Any(x => x > 127)) return new byte[0];
            int size = (head[6] << 21) | (head[7] << 14) | (head[8] << 7) | head[9];
            if (size > limit) return new byte[0];
            var data = new byte[size + 10];
            Array.Copy(head, data, 10);
            read = 10;
            while (read < data.Length)
            {
                int n = await stream.ReadAsync(data, read, data.Length - read, token).ConfigureAwait(false);
                if (n == 0) return new byte[0];
                read += n;
            }
            return data;
        }

        internal static void ParseTrackTag(byte[] data, out int disc, out int number)
        {
            disc = number = 0;
            if (data.Length < 10 || data[0] != 'I' || data[1] != 'D' || data[2] != '3') return;
            int version = data[3];
            if (version < 2 || version > 4 || (data[5] & 0x80) != 0) return;
            int pos = 10;
            if ((data[5] & 0x40) != 0)
            {
                if (version == 2 || data.Length < 14) return;
                int ext = version == 4 ? SyncSize(data, 10) : BigSize(data, 10);
                if (ext < 4 || ext > data.Length - 10) return;
                pos += version == 4 ? ext : ext + 4;
            }
            while (pos + (version == 2 ? 6 : 10) <= data.Length)
            {
                int idSize = version == 2 ? 3 : 4;
                string id = Encoding.ASCII.GetString(data, pos, idSize);
                if (id.Any(c => !(c >= 'A' && c <= 'Z') && !(c >= '0' && c <= '9'))) break;
                int length = version == 2 ? (data[pos + 3] << 16) | (data[pos + 4] << 8) | data[pos + 5]
                    : version == 4 ? SyncSize(data, pos + 4) : BigSize(data, pos + 4);
                int flags = version == 2 ? 0 : data[pos + 9];
                pos += version == 2 ? 6 : 10;
                if (length <= 0 || length > data.Length - pos) break;
                if (flags == 0 && (id == "TRCK" || id == "TRK" || id == "TPOS" || id == "TPA"))
                {
                    int enc = data[pos];
                    bool bigEndian = enc == 1 && length >= 3 && data[pos + 1] == 0xFE && data[pos + 2] == 0xFF;
                    string value = enc == 1 ? (bigEndian ? Encoding.BigEndianUnicode : Encoding.Unicode).GetString(data, pos + 1, length - 1)
                        : enc == 2 ? Encoding.BigEndianUnicode.GetString(data, pos + 1, length - 1)
                        : enc == 3 ? Encoding.UTF8.GetString(data, pos + 1, length - 1)
                        : enc == 0 ? Encoding.GetEncoding(28591).GetString(data, pos + 1, length - 1) : "";
                    var match = Regex.Match(value.TrimStart('\uFEFF', '\uFFFE', '\0', ' '), @"^\d{1,4}");
                    if (match.Success && int.TryParse(match.Value, out int n) && n > 0)
                    {
                        if (id == "TRCK" || id == "TRK") number = n; else disc = n;
                    }
                }
                pos += length;
            }
        }
        private static int SyncSize(byte[] data, int p) { return (data[p] & 127) << 21 | (data[p + 1] & 127) << 14 | (data[p + 2] & 127) << 7 | (data[p + 3] & 127); }
        private static int BigSize(byte[] data, int p) { return data[p] > 127 ? -1 : data[p] << 24 | data[p + 1] << 16 | data[p + 2] << 8 | data[p + 3]; }

        // Extract only embedded artwork; never use a separate repository image.
        internal static byte[] ParseEmbeddedCover(byte[] data, out string extension)
        {
            extension = "";
            if (data.Length < 10 || data[0] != 'I' || data[1] != 'D' || data[2] != '3') return null;
            int version = data[3];
            if (version < 2 || version > 4 || (data[5] & 0x80) != 0) return null;
            int pos = 10;
            if ((data[5] & 0x40) != 0)
            {
                if (version == 2 || data.Length < 14) return null;
                int ext = version == 4 ? SyncSize(data, 10) : BigSize(data, 10);
                if (ext < 4 || ext > data.Length - 10) return null;
                pos += version == 4 ? ext : ext + 4;
            }
            byte[] fallback = null;
            string fallbackExt = "";
            while (pos + (version == 2 ? 6 : 10) <= data.Length)
            {
                string id = Encoding.ASCII.GetString(data, pos, version == 2 ? 3 : 4);
                int length = version == 2 ? (data[pos + 3] << 16) | (data[pos + 4] << 8) | data[pos + 5]
                    : version == 4 ? SyncSize(data, pos + 4) : BigSize(data, pos + 4);
                int flags = version == 2 ? 0 : data[pos + 9];
                pos += version == 2 ? 6 : 10;
                if (length <= 0 || length > data.Length - pos) break;
                int end = pos + length;
                if (flags == 0 && (id == "APIC" || id == "PIC") && length > 5)
                {
                    int enc = data[pos], p = pos + 1;
                    if (version == 2) p += 3;
                    else { while (p < end && data[p] != 0) p++; p++; }
                    if (p < end && enc <= 3)
                    {
                        int type = data[p++];
                        if (enc == 1 || enc == 2)
                        {
                            while (p + 1 < end && (data[p] != 0 || data[p + 1] != 0)) p += 2;
                            p += 2;
                        }
                        else { while (p < end && data[p] != 0) p++; p++; }
                        string ext = p + 3 <= end && data[p] == 0xFF && data[p + 1] == 0xD8 && data[p + 2] == 0xFF ? ".jpg"
                            : p + 8 <= end && data[p] == 0x89 && data[p + 1] == 0x50 && data[p + 2] == 0x4E && data[p + 3] == 0x47 ? ".png" : "";
                        if (ext.Length > 0 && end - p <= MaxCoverBytes)
                        {
                            var image = new byte[end - p];
                            Array.Copy(data, p, image, 0, image.Length);
                            if (type == 3) { extension = ext; return image; }
                            if (fallback == null) { fallback = image; fallbackExt = ext; }
                        }
                    }
                }
                pos = end;
            }
            extension = fallbackExt;
            return fallback;
        }

        private static async Task<object> EmbeddedCoverAsync(string path)
        {
            if (!IsTrackPath(path) || !KnownPaths.TryGetValue(path, out var revision))
                throw new InvalidOperationException("无效的歌曲路径");
            await Task.Run(() => PrepareMusicDirectory()).ConfigureAwait(false);
            string encoded = EncodePath(path);
            string key = "cover-" + Sha256(encoded + "@" + revision + ":embedded").Substring(0, 20);
            var gate = Gates.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync().ConfigureAwait(false);
            try
            {
                string dir = MusicDirectory;
                foreach (string ext in new[] { ".jpg", ".png" })
                    if (File.Exists(Path.Combine(dir, key + ext)))
                        return new Dictionary<string, object> { { "url", "https://pel-music.local/" + key + ext } };
                if (File.Exists(Path.Combine(dir, key + ".none")))
                    return new Dictionary<string, object> { { "url", "" } };
                byte[] header;
                string local = Path.Combine(dir, TrackCacheName(encoded));
                if (File.Exists(local))
                {
                    using (var stream = File.OpenRead(local))
                        header = await ReadTagHeader(stream, (int)MaxCoverBytes).ConfigureAwait(false);
                }
                else
                {
                    using (var request = new HttpRequestMessage(HttpMethod.Get, BaseUrl + encoded))
                    {
                        request.Headers.Range = new RangeHeaderValue(0, MaxCoverBytes + 9);
                        using (var response = await TagClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false))
                        {
                            response.EnsureSuccessStatusCode();
                            using (var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                                header = await ReadTagHeader(stream, (int)MaxCoverBytes).ConfigureAwait(false);
                        }
                    }
                }
                byte[] image = ParseEmbeddedCover(header, out string extension);
                if (image == null)
                {
                    File.WriteAllText(Path.Combine(dir, key + ".none"), "");
                    return new Dictionary<string, object> { { "url", "" } };
                }
                string file = Path.Combine(dir, key + extension);
                File.WriteAllBytes(file, image);
                string name = CoverThumbnail(file);
                return new Dictionary<string, object> { { "url", "https://pel-music.local/" + name } };
            }
            finally { gate.Release(); }
        }

        internal static async Task<object> ResolveAsync(Dictionary<string, object> body)
        {
            string kind = Json.Str(Json.Pick(body, "kind"), "");
            string path = Json.Str(Json.Pick(body, "path"), "");
            if (kind == "embedded-cover") return await EmbeddedCoverAsync(path).ConfigureAwait(false);
            long maxBytes;
            if (kind == "cover")
            {
                if (!IsSafeMusicPath(path) || !ImageExts.Contains(Path.GetExtension(path)) || !KnownPaths.ContainsKey(path))
                    throw new InvalidOperationException("无效的专辑封面");
                maxBytes = MaxCoverBytes;
            }
            else if (kind == "lyrics")
            {
                // The local catalog can be older than a newly uploaded same-name LRC.
                // Allow that companion only when its MP3 is already in the known music library.
                bool knownCompanion = IsSafeMusicPath(path) && path.Split('/').Length == 2
                    && KnownPaths.ContainsKey(Path.ChangeExtension(path, ".mp3"));
                if (!IsSafeMusicPath(path) || path.Split('/').Length != 2
                    || !string.Equals(Path.GetExtension(path), LyricsExtension, StringComparison.OrdinalIgnoreCase)
                    || (!KnownPaths.ContainsKey(path) && !knownCompanion))
                    throw new InvalidOperationException("无效的歌词文件");
                maxBytes = MaxLyricsBytes;
            }
            else if (kind == "track")
            {
                if (string.IsNullOrEmpty(path))
                {
                    string fileName = Json.Str(Json.Pick(body, "fileName"), "");
                    if (!IsSafePart(fileName) || !fileName.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("无效的歌曲文件");
                    string[] matches = KnownPaths.Keys.Where(x => string.Equals(Path.GetFileName(x), fileName, StringComparison.Ordinal)).ToArray();
                    if (matches.Length != 1) throw new InvalidOperationException("歌曲路径不唯一或未登记");
                    path = matches[0];
                }
                if (!IsTrackPath(path) || !KnownPaths.ContainsKey(path))
                    throw new InvalidOperationException("无效的歌曲路径");
                maxBytes = MaxTrackBytes;
            }
            else throw new InvalidOperationException("无效的音乐资源类型");

            await Task.Run(() => PrepareMusicDirectory()).ConfigureAwait(false);
            string directory = MusicDirectory;
            string revision = "";
            if (kind != "track") KnownPaths.TryGetValue(path, out revision);
            if (!Regex.IsMatch(revision ?? "", "^[a-fA-F0-9]{40}$")) revision = "";
            string relativePath = EncodePath(path);
            string outputName = kind == "cover"
                ? "cover-" + Sha256(relativePath + "@" + revision).Substring(0, 20) + Path.GetExtension(path).ToLowerInvariant()
                : kind == "lyrics"
                    ? "lyrics-" + Sha256(relativePath + "@" + revision).Substring(0, 20) + LyricsExtension
                    : TrackCacheName(relativePath);
            string filePath = Path.Combine(directory, outputName);
            var gate = Gates.GetOrAdd(outputName, _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync().ConfigureAwait(false);
            try
            {
                var existing = new FileInfo(filePath);
                if (!existing.Exists || existing.Length <= 0 || existing.Length > maxBytes)
                {
                    if (existing.Exists) existing.Delete();
                    string url = BaseUrl + relativePath;
                    string temp = filePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                    try
                    {
                        await Geode.Core.Downloader.DownloadMediaAsync(url, temp, maxBytes).ConfigureAwait(false);
                        if (File.Exists(filePath)) File.Delete(filePath);
                        File.Move(temp, filePath);
                    }
                    finally { try { if (File.Exists(temp)) File.Delete(temp); } catch { } }
                }
                if (kind == "cover")
                    outputName = await Task.Run(() => CoverThumbnail(filePath)).ConfigureAwait(false);
                // Return text directly because the player permits only same-origin fetches.
                if (kind == "lyrics")
                {
                    string text = await Task.Run(() => File.ReadAllText(filePath, Encoding.UTF8)).ConfigureAwait(false);
                    return new Dictionary<string, object> { { "text", text } };
                }
            }
            finally { gate.Release(); }
            return new Dictionary<string, object> { { "url", "https://pel-music.local/" + outputName } };
        }

        // The compact player only needs a small cover, even at high DPI. Keep
        // the original and let the browser handle animated/unsupported formats.
        private static string CoverThumbnail(string file)
        {
            const int edge = 192;
            string original = Path.GetFileName(file);
            string ext = Path.GetExtension(file);
            if (ext != ".jpg" && ext != ".jpeg" && ext != ".png") return original;
            string thumbnail = file + ".192.png";
            string temp = thumbnail + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                if (File.Exists(thumbnail) && File.GetLastWriteTimeUtc(thumbnail) >= File.GetLastWriteTimeUtc(file))
                    return Path.GetFileName(thumbnail);
                using (var stream = File.OpenRead(file))
                using (var source = System.Drawing.Image.FromStream(stream, false, false))
                {
                    int side = Math.Min(source.Width, source.Height);
                    if (side <= edge || (long)source.Width * source.Height > 16000000) return original;
                    using (var bitmap = new System.Drawing.Bitmap(edge, edge))
                    {
                        using (var graphics = System.Drawing.Graphics.FromImage(bitmap))
                        {
                            graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                            graphics.DrawImage(source, new System.Drawing.Rectangle(0, 0, edge, edge),
                                (source.Width - side) / 2, (source.Height - side) / 2, side, side, System.Drawing.GraphicsUnit.Pixel);
                        }
                        bitmap.Save(temp, System.Drawing.Imaging.ImageFormat.Png);
                    }
                }
                if (File.Exists(thumbnail)) File.Replace(temp, thumbnail, null);
                else File.Move(temp, thumbnail);
                return Path.GetFileName(thumbnail);
            }
            catch { return original; }
            finally { try { if (File.Exists(temp)) File.Delete(temp); } catch { } }
        }

        private static string EncodePath(string path) { return string.Join("/", path.Split('/').Select(Uri.EscapeDataString)); }

        private static string Sha256(string value)
        {
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(value))).Replace("-", "").ToLowerInvariant();
        }
    }
}
