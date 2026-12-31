using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace Pel
{
    // One instance installation owns its newly created versions and downloads.
    // Existing files are never enrolled, including libraries reused by other games.
    internal sealed class InstallationRollback : IDisposable
    {
        private static readonly AsyncLocal<InstallationRollback> Current = new AsyncLocal<InstallationRollback>();
        private readonly InstallationRollback previous;
        private readonly string versions;
        private readonly HashSet<string> existingVersions;
        private readonly HashSet<string> files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly object gate = new object();
        private bool committed;
        private readonly Settings settings;

        public InstallationRollback(Settings settings)
        {
            this.settings = settings;
            versions = Path.GetFullPath(Store.VersionsDir(settings));
            existingVersions = new HashSet<string>(Store.VersionDirectories(settings).Select(Path.GetFullPath), StringComparer.OrdinalIgnoreCase);
            previous = Current.Value;
            Current.Value = this;
        }

        public static void TrackDownload(string path)
        {
            var scope = Current.Value;
            if (scope == null) return;
            string full = Path.GetFullPath(path);
            lock (scope.gate)
                if (!File.Exists(Geode.Core.U.IoPath(full))) scope.files.Add(full);
        }

        public void Commit()
        {
            using var performance = Geode.Core.DownloadPerformance.Measure("install.rollback-commit-prune");
            // Commit before pruning so a cleanup failure can never roll back a completed game.
            committed = true;
            VersionLifecycle.RemoveUnused(settings, Store.VersionDirectories(settings)
                .Where(d => !existingVersions.Contains(Path.GetFullPath(d))).Select(Path.GetFileName));
        }

        public void Dispose()
        {
            using var performance = Geode.Core.DownloadPerformance.Measure("install.rollback-cleanup");
            Current.Value = previous;
            if (committed) return;
            var errors = new List<string>();
            string[] downloaded;
            lock (gate) downloaded = files.ToArray();
            foreach (string file in downloaded)
                try { var io = Geode.Core.U.IoPath(file); if (File.Exists(io)) File.Delete(io); }
                catch (Exception ex) { errors.Add(file + ": " + ex.Message); }

            if (Directory.Exists(versions))
                foreach (string dir in Store.VersionDirectories(settings))
                {
                    if (existingVersions.Contains(Path.GetFullPath(dir))) continue;
                    // Validate that the actual deletion target remains inside the active version store.
                    string full = Path.GetFullPath(dir);
                    if (!full.StartsWith(versions.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                        throw new IOException("清理目录超出版本库：" + full);
                    try
                    {
                        if ((File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0)
                            throw new IOException("无法自动清理重解析目录");
                        Directory.Delete(full, true);
                        Instances.Remove(Path.GetFileName(full));
                    }
                    catch (Exception ex)
                    {
                        try { File.WriteAllText(Path.Combine(full, ".installing"), "failed"); } catch { }
                        errors.Add(full + ": " + ex.Message);
                    }
                }
            if (errors.Count > 0)
                throw new IOException("安装失败，部分文件清理失败，请关闭占用程序后处理：" + string.Join("；", errors));
        }
    }
}
