using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;

namespace Geode.Core
{
    // Persistent state for FileTransfer, not a second transfer engine. No URLs or
    // authentication headers are written to disk. Segment boundaries are immutable.
    internal sealed class DownloadResume
    {
        private static int pruned;
        internal const int CheckpointMaxAgeDays = 1;
        public int Version = 1;
        public string Source, ETag, Modified;
        public long Start, End, Total;

        internal static string Token(string value)
        {
            using (var hash = SHA256.Create())
                return BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(value))).Replace("-", "").ToLowerInvariant();
        }
        internal static string CachePath(string target, string hash, long size)
        {
            using var performance = DownloadPerformance.Measure("checkpoint.locate");
            string dir = Path.Combine(Pel.Store.CacheDir, "download-parts");
            string full = Path.GetFullPath(target);
            string stagingRoot = Path.GetFullPath(Pel.Store.StagingDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (full.StartsWith(stagingRoot, StringComparison.OrdinalIgnoreCase))
                dir = Path.Combine(Pel.Store.StagingDir, "download-parts");
            // Game-root checkpoints survive versions/instance rollback and remain
            // on the target volume, allowing a rename rather than a full copy.
            foreach (string gameRoot in Pel.Store.RegisteredGameDirs(Pel.Store.LoadSettings()).OrderByDescending(p => p.Length))
            {
                string normalized = Path.GetFullPath(gameRoot).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                if (full.StartsWith(normalized, StringComparison.OrdinalIgnoreCase))
                { dir = Path.Combine(gameRoot, ".pel-download-parts"); break; }
            }
            U.EnsureDir(dir);
            if (Interlocked.Exchange(ref pruned, 1) == 0) Cleanup(false);
            // Staged pack filenames are random on every install, so bind their
            // checkpoint to verified content within this game's cache instead.
            bool packArtifact = DownloadPerformance.Group(full) == "modpack-files"
                && size > 0 && Pel.LaunchDependencies.HasDigest(hash);
            string identity = packArtifact ? "pack-content" : full.ToUpperInvariant();
            return Path.Combine(dir, Token(identity + "|" + hash + "|" + size) + ".part");
        }
        internal static DownloadResume Load(string path, long start, long end)
        {
            using var performance = DownloadPerformance.Measure("checkpoint.read");
            try
            {
                var info = new FileInfo(path + ".json");
                if (!info.Exists || info.Length > 8192 || info.LastWriteTimeUtc < DateTime.UtcNow.AddDays(-CheckpointMaxAgeDays)) return null;
                var state = new JavaScriptSerializer().Deserialize<DownloadResume>(File.ReadAllText(info.FullName));
                return state != null && state.Version == 1 && state.Start == start && state.End == end ? state : null;
            }
            catch { return null; }
        }
        internal void Save(string path)
        {
            using var performance = DownloadPerformance.Measure("checkpoint.write");
            string meta = path + ".json", staging = meta + ".tmp";
            File.WriteAllText(staging, new JavaScriptSerializer().Serialize(this));
            if (File.Exists(meta)) File.Replace(staging, meta, null); else File.Move(staging, meta);
        }
        internal static void Delete(string path)
        {
            U.TryDelete(path); U.TryDelete(path + ".json"); U.TryDelete(path + ".json.tmp");
        }
        internal static void DeleteSet(string path)
        {
            Delete(path); Delete(path + ".hedge");
            int count = ElasticCheckpointCount(path);
            U.TryDelete(path + ".layout"); U.TryDelete(path + ".layout.tmp");
            for (int i = 0; i < count; i++) Delete(path + "." + i);
            for (int i = 0; i < FileTransfer.MaxPartCount; i++) Delete(path + ".hedge." + i);
        }
        internal static int ElasticCheckpointCount(string path)
        {
            try
            {
                string layout = path + ".layout";
                if (File.Exists(layout) && U.FileSize(layout) <= 16384)
                    return Math.Max(FileTransfer.MaxPartCount, Math.Min(FileTransfer.MaxElasticPieces, File.ReadAllLines(layout).Length));
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return FileTransfer.MaxPartCount;
        }
        // Explicit history deletion drops inactive checkpoints. Automatic cleanup
        // expires untouched checkpoints after one day; active writers own a lock.
        internal static void Cleanup(bool all)
        {
            using var performance = DownloadPerformance.Measure("checkpoint.cleanup");
            var dirs = Pel.Store.RegisteredGameDirs(Pel.Store.LoadSettings()).Select(p => Path.Combine(p, ".pel-download-parts"))
                .Concat(new[] { Path.Combine(Pel.Store.CacheDir, "download-parts"), Path.Combine(Pel.Store.StagingDir, "download-parts") })
                .Distinct(StringComparer.OrdinalIgnoreCase);
            foreach (string dir in dirs)
            {
            try
            {
                if (!Directory.Exists(dir) || (File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) continue;
                var groups = Directory.GetFiles(dir).Select(Path.GetFileName)
                    .Where(n => Regex.IsMatch(n, "^[a-f0-9]{64}\\.part(?:$|\\.)"))
                    .Select(n => n.Substring(0, 69)).Distinct().ToArray();
                foreach (string name in groups)
                {
                    string path = Path.Combine(dir, name);
                    try
                    {
                        using (var guard = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
                        {
                            var files = Directory.GetFiles(dir, name + "*").Where(f => f != path + ".lock").ToArray();
                            if (all || files.All(f => File.GetLastWriteTimeUtc(f) < DateTime.UtcNow.AddDays(-CheckpointMaxAgeDays))) DeleteSet(path);
                        }
                        U.TryDelete(path + ".lock");
                    }
                    catch (IOException) { } catch (UnauthorizedAccessException) { }
                }
            }
            catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }
    }
}
