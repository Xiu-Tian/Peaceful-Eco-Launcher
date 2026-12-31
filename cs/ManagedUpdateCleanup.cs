using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace Pel
{
    internal static partial class LauncherUpdater
    {
        private static readonly Regex DownloadName = new Regex(@"\A(?:pel-)?quark-[0-9a-f]{32}\.(?:exe|zip)\z");
        private static readonly Regex InterruptedName = new Regex(@"\Apel-quark-[0-9a-f]{32}\.(?:exe|zip)\.crdownload\z");

        // Best effort, on the startup maintenance worker. Never traverse subdirectories
        // or sweep a custom PEL_UPDATES_DIR that may double as someone's Downloads.
        internal static int CleanupStaleDownloads()
        {
            int removed = 0;
            try
            {
                var current = ParseVersion(CurrentVersion());
                if (current == null || string.IsNullOrWhiteSpace(Store.UpdatesDir)) return 0;
                var root = new DirectoryInfo(Store.UpdatesDir);
                string expected = Path.GetFullPath(Path.Combine(Distribution.UserDataRoot, "Updates"));
                if (!string.Equals(root.FullName.TrimEnd(Path.DirectorySeparatorChar), expected, StringComparison.OrdinalIgnoreCase)
                    || SmartCleanup.IsProtected(expected)) return 0;

                DateTime now = DateTime.UtcNow;
                DateTime cutoff = now.AddDays(-1), retryCutoff = now.AddDays(-7);
                bool keptRetry = false;
                string launcher = Environment.GetEnvironmentVariable("PEL_DISTRIBUTION_EXE");
                using (new Geode.Core.ModpackContentPath.PinnedDirectory(expected))
                {
                    foreach (var item in root.EnumerateFiles().Where(f => f.LastWriteTimeUtc < cutoff && f.CreationTimeUtc < cutoff)
                        .OrderByDescending(f => f.LastWriteTimeUtc))
                    {
                        if (SmartCleanup.Busy) break;
                        string name = item.Name, path = item.FullName;
                        bool legacyHelper = name == "apply-helper.exe";
                        bool interrupted = InterruptedName.IsMatch(name);
                        if (!legacyHelper && !interrupted && !DownloadName.IsMatch(name)) continue;
                        if (string.Equals(path, launcher, StringComparison.OrdinalIgnoreCase)) continue;
                        lock (Gate)
                        {
                            if (state == "applying" || state == "verifying") break;
                            if (string.Equals(path, stagedPath, StringComparison.OrdinalIgnoreCase)) continue;
                        }
                        if (ManagedCleanupFile.TryDelete(path, cutoff, stream =>
                        {
                            if (stream.Length > MaxDownloadBytes || File.GetCreationTimeUtc(path) >= cutoff) return false;
                            // A partial cannot be authenticated as a complete archive.
                            // Only our new, unambiguous PEL-specific partial names qualify.
                            if (interrupted) return true;
                            if (item.Extension == ".zip") return IsPinnedModuleZip(stream);
                            var info = FileVersionInfo.GetVersionInfo(path);
                            var version = ParseVersion(info.ProductVersion);
                            if (version == null || info.OriginalFilename != AssetName
                                || info.ProductName != "Peaceful Eco Launcher") return false;
                            int order = Compare(version, current);
                            if (legacyHelper) return order < 0 && File.GetLastWriteTimeUtc(path) < retryCutoff;
                            if (order < 0) return true;
                            // Keep the most recent outstanding newer package, plus a
                            // retry window for manual installs, failed UAC and rollback.
                            if (order > 0 && !keptRetry) { keptRetry = true; return false; }
                            return File.GetLastWriteTimeUtc(path) < retryCutoff;
                        })) removed++;
                    }
                }
            }
            catch (Exception ex)
            {
                try { Geode.Core.Log.Warn("[updater] 跳过无法核对的更新缓存：" + ex.GetType().Name); } catch { }
            }
            return removed;
        }

        private static bool IsPinnedModuleZip(FileStream stream)
        {
            using (var reader = new StreamReader(typeof(LauncherUpdater).Assembly
                .GetManifestResourceStream("multiplayer-module-manifest.json")))
            {
                var manifest = Json.Obj(Json.Parse(reader.ReadToEnd()));
                var quark = Json.Obj(Json.Pick(manifest, "quarkArchive"));
                foreach (var archive in new[] { quark, manifest })
                {
                    if (stream.Length <= 0 || stream.Length != Json.Long(Json.Pick(archive, "size"))) continue;
                    stream.Position = 0;
                    using (var sha = SHA256.Create())
                    {
                        string digest = BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "");
                        if (string.Equals(digest, Json.Str(Json.Pick(archive, "sha256")), StringComparison.OrdinalIgnoreCase))
                            return true;
                    }
                }
            }
            return false;
        }
    }
}
