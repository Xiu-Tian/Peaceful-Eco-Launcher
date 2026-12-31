using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Geode.Core;

namespace Pel
{
    // Automatic maintenance is deliberately NOT a call to the manual Temp
    // cleaner. A PEL prefix alone does not prove ownership of a directory.
    internal static class SmartCleanup
    {
        private static int scheduled;
        private const string Id = "[a-f0-9]{32}";
        private const string Pack = Id + @"\.(?:zip|mrpack)";
        internal static bool Busy => Tasks.Busy || InstallQueue.HasPending;

        internal static Task Schedule()
        {
            if (Interlocked.Exchange(ref scheduled, 1) != 0) return Task.CompletedTask;
            return Task.Run(async () =>
            {
                try
                {
                    // Let startup recovery and the first paint finish. Don't miss
                    // maintenance just because a game/install started immediately.
                    do { await Task.Delay(TimeSpan.FromSeconds(5)).ConfigureAwait(false); } while (Busy);
                    int updates = LauncherUpdater.CleanupStaleDownloads();
                    int scratch = CleanScratch();
                    if (updates + scratch > 0)
                        Log.Info("[cleanup] 已清理过期更新文件 " + updates + " 个，临时文件 " + scratch + " 个。");
                }
                catch (Exception ex) { Log.Warn("[cleanup] 已跳过未能完成的清理：" + ex.Message); }
                finally { Volatile.Write(ref scheduled, 0); }
            });
        }

        private static string Prefix(string path) => Path.GetFullPath(path).TrimEnd('\\', '/') + "\\";

        // Reject overlap in both directions, e.g. a game library registered
        // *under* a scratch location. No instance walk is needed.
        internal static bool IsProtected(string absolutePath)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(absolutePath) || !Path.IsPathRooted(absolutePath)
                    || absolutePath.StartsWith(@"\\", StringComparison.Ordinal)) return true;
                var candidate = Prefix(absolutePath);
                if (candidate.Split('\\').Any(part => part.Equals(".minecraft", StringComparison.OrdinalIgnoreCase)
                    || part.Equals("saves", StringComparison.OrdinalIgnoreCase)
                    || part.Equals("versions", StringComparison.OrdinalIgnoreCase))) return true;
                var settings = Store.LoadSettings();
                var roots = Store.RegisteredGameDirs(settings);
                roots.AddRange(new[] { Store.McDir, Store.OfficialGameDir, Store.LauncherGameDir, Store.AppDir,
                    Store.RecoveryDir, Store.ModulesDir, Store.RuntimeDir, Distribution.JavaRoot,
                    settings.GameDir, settings.BedrockInstallDir, settings.LastGameInstallDir, settings.LastModCartGameDir,
                    settings.LastResourceSavePath, Environment.GetEnvironmentVariable("PEL_MULTIPLAYER_MODULE_DIR") });
                foreach (var path in roots)
                {
                    if (string.IsNullOrWhiteSpace(path)) continue;
                    var root = Prefix(path);
                    if (candidate.StartsWith(root, StringComparison.OrdinalIgnoreCase)
                        || root.StartsWith(candidate, StringComparison.OrdinalIgnoreCase)) return true;
                }
                return false;
            }
            catch { return true; }
        }

        private static bool Matches(string path, string pattern) =>
            Regex.IsMatch(Path.GetFileName(path), @"\A(?:" + pattern + @")\z", RegexOptions.CultureInvariant);

        internal static int CleanScratch()
        {
            // Copying an old archive preserves LastWriteTime. Also require an
            // old creation time so a newly queued copy can never qualify.
            DateTime cutoff = DateTime.UtcNow.AddDays(-1);
            int removed = 0;
            void CleanFiles(string directory, string pattern, bool disposable = false)
            {
                if (Busy || !Directory.Exists(directory) || IsProtected(directory)) return;
                using (new ModpackContentPath.PinnedDirectory(directory))
                {
                    if (disposable && (Directory.GetCreationTimeUtc(directory) >= cutoff
                        || Directory.GetLastWriteTimeUtc(directory) >= cutoff)) return;
                    string[] entries = Directory.GetFileSystemEntries(directory);
                    // Never recurse. Unexpected contents (including subdirectories)
                    // disqualify a private job folder as a whole.
                    if (disposable && entries.Any(path => !Matches(path, pattern)
                        || (File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0
                        || File.GetLastWriteTimeUtc(path) >= cutoff || File.GetCreationTimeUtc(path) >= cutoff)) return;
                    foreach (string path in entries)
                    {
                        if (Busy) return;
                        if (!Matches(path, pattern) || File.GetCreationTimeUtc(path) >= cutoff) continue;
                        if (ManagedCleanupFile.TryDelete(path, cutoff, _ => !Busy)) removed++;
                    }
                }
                // The parent is still pinned by CleanJobs. Only remove an
                // empty private job folder; never delete newly arrived files.
                if (disposable && !Busy && (File.GetAttributes(directory) & FileAttributes.ReparsePoint) == 0
                    && !Directory.EnumerateFileSystemEntries(directory).Any()) Directory.Delete(directory, false);
            }
            void Try(Action action)
            {
                try { action(); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            void CleanJobs(string parent, string folderPattern, string filePattern)
            {
                Try(() =>
                {
                    if (Busy || !Directory.Exists(parent)) return;
                    using (new ModpackContentPath.PinnedDirectory(parent))
                    foreach (string dir in Directory.EnumerateDirectories(parent))
                    {
                        if (Busy) break;
                        if (Matches(dir, folderPattern)) Try(() => CleanFiles(dir, filePattern, true));
                    }
                });
            }

            string temp = Path.GetFullPath(Path.GetTempPath()).TrimEnd('\\', '/');
            if (temp.Length > 2 && !temp.StartsWith(@"\\", StringComparison.Ordinal))
            {
                CleanJobs(temp, "PEL-update-" + Id, @"PELUpdater\.exe|apply-helper\.exe|healthy-" + Id + @"\.marker");
                CleanJobs(temp, "PEL-CurseForge-" + Id, Id + @"\.jar(?:\.crdownload)?");
            }
            string stage = Store.StagingDir;
            if (string.IsNullOrWhiteSpace(stage) || !Directory.Exists(stage)
                || !Prefix(stage).EndsWith(@"\PEL\Staging\", StringComparison.OrdinalIgnoreCase)
                || !string.Equals(Prefix(stage), Prefix(Distribution.StagingRoot), StringComparison.OrdinalIgnoreCase)
                || IsProtected(stage)) return removed;
            // Only random PEL-generated basenames, never user's source packs,
            // game archives, download-parts, or arbitrary installer output.
            Try(() => CleanFiles(Path.Combine(stage, "modpacks"), @"(?:inspect-)?" + Pack));
            Try(() => CleanFiles(Path.Combine(stage, "modpacks", "imports"), Pack));
            Try(() => CleanFiles(Path.Combine(stage, "modpacks", "search-download"), Id + @"\.zip"));
            Try(() => CleanFiles(Path.Combine(stage, "mod-cart"), Id + @"\.mrpack"));
            Try(() => CleanFiles(Path.Combine(stage, "fabric-probe"), Id + @"\.jar"));
            CleanJobs(Path.Combine(stage, "optifine", "helper"), Id, @"PELOptiFineInstall\.class|OptiFine-installer\.jar");
            CleanJobs(Path.Combine(stage, "installer-work"), "forge-instance-" + Id, @"(?:forge|neoforge)-[a-zA-Z0-9.+_-]+-installer\.jar");
            return removed;
        }
    }
}
