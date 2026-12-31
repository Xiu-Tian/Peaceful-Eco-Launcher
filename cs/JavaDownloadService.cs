using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Pel
{
    /// <summary>把 Geode.Core.Job 的进度桥接到当前启动器的任务面板。</summary>
    internal sealed class JavaProgressJob : Geode.Core.Job
    {
        public JavaProgressJob(string title, Action<InstallProgress> report) : base(title)
        {
            ProgressChanged += (job, progress) =>
            {
                if (report == null) return;
                report(new InstallProgress
                {
                    Phase = progress.Phase,
                    Done = progress.DoneFiles,
                    Total = progress.TotalFiles,
                    Bytes = progress.DoneBytes,
                    TotalBytes = progress.TotalBytes, ByteTotalExact = progress.ByteTotalExact, OverallPercent = progress.OverallPercent,
                });
            };
        }

        protected override void Execute() { }
    }

    internal static class JavaDownloadService
    {
        private static bool AllowedVendor(string vendor)
        {
            return vendor == "auto" || vendor == "temurin" || vendor == "zulu" || vendor == "dragonwell" || vendor == "microsoft";
        }

        private static readonly object ScanGate = new object();
        // Configured Java paths can differ between game directories.
        private static readonly Dictionary<string, Lazy<object>> PendingScans =
            new Dictionary<string, Lazy<object>>(StringComparer.OrdinalIgnoreCase);

        public static object Scan()
        {
            // Share in-flight work only. A subsequent explicit refresh must discover new installs.
            string root = Store.McDir;
            Lazy<object> scan;
            lock (ScanGate)
            {
                if (!PendingScans.TryGetValue(root, out scan))
                    PendingScans[root] = scan = new Lazy<object>(ScanCore);
            }
            try { return scan.Value; }
            finally
            {
                lock (ScanGate)
                    if (PendingScans.TryGetValue(root, out var current) && ReferenceEquals(current, scan))
                        PendingScans.Remove(root);
            }
        }

        private static void InvalidateScan()
        {
            lock (ScanGate) PendingScans.Clear();
            Geode.Core.Java.InvalidateCache();
        }

        private static object ScanCore()
        {
            List<Geode.Core.JavaInfo> found;
            try
            {
                found = Geode.Core.Java.Detect(true, Store.LoadSettings().JavaPath, Instances.Load().Select(i => i.JavaPath));
            }
            catch (Exception ex)
            {
                Geode.Core.Log.Error("Java 扫描失败", ex);
                throw new InvalidOperationException("Java 扫描失败：" + ex.GetBaseException().Message, ex);
            }
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var javas = new List<object>();
            foreach (var j in found)
            {
                if (j == null || string.IsNullOrEmpty(j.Path) || !seen.Add(j.Path)) continue;
                javas.Add(new Dictionary<string, object>
                {
                    { "path", j.Path },
                    { "major", j.Major },
                    { "version", j.Version ?? "" },
                    { "vendor", j.Vendor ?? "" },
                    { "arch", j.Arch ?? "" },
                    { "is64Bit", j.Is64Bit },
                    { "source", j.Source ?? "" },
                    { "managedByPel", IsPelManaged(j.Path) },
                });
            }
            return new Dictionary<string, object>
            {
                { "javas", javas.ToArray() },
                { "drives", LocalDrives() },
            };
        }

        internal static object DriveSnapshot()
        {
            return new Dictionary<string, object> { { "drives", LocalDrives() } };
        }

        private static object[] LocalDrives()
        {
            var drives = new List<object>();
            try
            {
                foreach (DriveInfo drive in DriveInfo.GetDrives())
                {
                    try
                    {
                        var type = drive.DriveType;
                        if ((type != DriveType.Fixed && type != DriveType.Removable) || !drive.IsReady) continue;
                        long free = 0, total = 0;
                        try { free = drive.AvailableFreeSpace / 1024 / 1024; } catch { }
                        try { total = drive.TotalSize / 1024 / 1024; } catch { }
                        drives.Add(new Dictionary<string, object>
                        {
                            { "root", drive.RootDirectory.FullName },
                            { "label", drive.VolumeLabel ?? "" },
                            { "freeMb", free },
                            { "totalMb", total },
                            { "type", type.ToString() },
                        });
                    }
                    catch { }
                }
            }
            catch { }

            return drives.ToArray();
        }

        private static string InstallRecordsFile
        {
            get { return Path.Combine(Geode.Core.Paths.DataRoot, "java-installs.txt"); }
        }

        private static string RuntimeHome(string javaPath)
        {
            string fullPath = Path.GetFullPath(javaPath ?? "");
            string bin = Path.GetDirectoryName(fullPath);
            if (bin == null || !string.Equals(Path.GetFileName(bin), "bin", StringComparison.OrdinalIgnoreCase)) return null;
            return Path.GetFullPath(Path.Combine(bin, ".."));
        }

        private static string LauncherRootForHome(string home)
        {
            if (string.IsNullOrWhiteSpace(home)) return null;
            string fullHome = Path.GetFullPath(home).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string volumeRoot = Path.GetPathRoot(fullHome);
            if (string.IsNullOrWhiteSpace(volumeRoot)) return null;
            string launcherRoot = Path.GetFullPath(Path.Combine(volumeRoot, "PeacefulEcoLauncher"))
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string prefix = launcherRoot + Path.DirectorySeparatorChar;
            // Only allow a runtime strictly inside X:\PeacefulEcoLauncher. Never
            // treat the launcher directory itself (or similarly named siblings) as deletable.
            if (string.Equals(fullHome, launcherRoot, StringComparison.OrdinalIgnoreCase)
                || !fullHome.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return null;
            return launcherRoot;
        }

        private static bool IsPelManaged(string javaPath)
        {
            try
            {
                string home = RuntimeHome(javaPath);
                return home != null && LauncherRootForHome(home) != null;
            }
            catch { return false; }
        }

        public static object DeleteManaged(Dictionary<string, object> body)
        {
            if (Tasks.Busy) throw new InvalidOperationException("有下载或安装任务正在进行，请完成后再删除 Java。");
            string javaPath = Json.Str(Json.Pick(body, "path"), "");
            ValidateDeletion(javaPath);
            string home = RuntimeHome(javaPath);
            var stamp = File.GetLastWriteTimeUtc(javaPath);
            _ = Tasks.Run("java-delete", Path.GetFileName(home), async report =>
            {
                bool waiting = false;
                while (RuntimeInUse(home))
                {
                    if (!waiting) report(new InstallProgress { Phase = "等待游戏退出" });
                    waiting = true;
                    await Task.Delay(1500, Tasks.Token).ConfigureAwait(false);
                }
                Tasks.BeginDeletion(report);
                ValidateDeletion(javaPath);
                if (File.GetLastWriteTimeUtc(javaPath) != stamp || RuntimeInUse(home))
                    throw new InvalidOperationException("Java 已变化或正在使用，请重新确认");
                return RemoveHome(home);
            }, destination: home);
            return new Dictionary<string, object> { ["started"] = true, ["task"] = Tasks.Current.ToJson() };
        }

        private static void ValidateDeletion(string javaPath)
        {
            string home = RuntimeHome(javaPath);
            string launcherRoot = LauncherRootForHome(home);
            string executableName = Path.GetFileName(javaPath);
            if (( !string.Equals(executableName, "java.exe", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(executableName, "javaw.exe", StringComparison.OrdinalIgnoreCase))
                || launcherRoot == null)
                throw new InvalidOperationException("只能删除盘符根目录下 PeacefulEcoLauncher 文件夹中的 Java。");
            if (!File.Exists(javaPath) || !Directory.Exists(home))
                throw new FileNotFoundException("该 Java 运行时已不存在，请重新扫描。", javaPath);

            string fullHome = Path.GetFullPath(home).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string fullLauncherRoot = Path.GetFullPath(launcherRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string currentDirectory = fullHome;
            while (true)
            {
                FileAttributes attributes = File.GetAttributes(currentDirectory);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidOperationException("检测到符号链接或重解析目录，为避免误删数据，已阻止删除。");
                if (string.Equals(currentDirectory, fullLauncherRoot, StringComparison.OrdinalIgnoreCase)) break;
                DirectoryInfo parent = Directory.GetParent(currentDirectory);
                if (parent == null || (!string.Equals(parent.FullName, fullLauncherRoot, StringComparison.OrdinalIgnoreCase)
                    && !parent.FullName.StartsWith(fullLauncherRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException("Java 路径不在允许删除的 PEL 目录范围内。");
                currentDirectory = parent.FullName;
            }
            FileAttributes javaAttributes = File.GetAttributes(javaPath);
            if ((javaAttributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("Java 可执行文件是符号链接或重解析文件，为避免误删数据，已阻止删除。");
            string binDirectory = Path.GetDirectoryName(Path.GetFullPath(javaPath));
            FileAttributes binAttributes = File.GetAttributes(binDirectory);
            if ((binAttributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("Java bin 目录是符号链接或重解析目录，为避免误删数据，已阻止删除。");

        }

        private static bool RuntimeInUse(string home)
        {
            string homePrefix = home.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            foreach (Process process in Process.GetProcesses())
            {
                bool inUse = false;
                try
                {
                    using (process)
                    {
                        if (process.HasExited) continue;
                        string executable = Path.GetFullPath(process.MainModule.FileName);
                        inUse = executable.StartsWith(homePrefix, StringComparison.OrdinalIgnoreCase);
                    }
                }
                catch { try { process.Dispose(); } catch { } }
                if (inUse) return true;
            }
            return false;
        }

        private static Dictionary<string, object> RemoveHome(string home)
        {
            Directory.Delete(home, true);
            try
            {
                File.WriteAllLines(InstallRecordsFile, File.ReadAllLines(InstallRecordsFile).Where(line =>
                {
                    try { return !string.Equals(Path.GetFullPath((line ?? "").Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), home.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), StringComparison.OrdinalIgnoreCase); }
                    catch { return true; }
                }).ToArray());
            }
            catch { }
            InvalidateScan();
            return new Dictionary<string, object> { { "deleted", true }, { "home", home } };
        }

        private static void RecordInstall(string home)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(home)) return;
                string file = InstallRecordsFile;
                Directory.CreateDirectory(Path.GetDirectoryName(file));
                if (File.Exists(file))
                {
                    foreach (string line in File.ReadAllLines(file))
                        if (string.Equals((line ?? "").Trim(), home.Trim(), StringComparison.OrdinalIgnoreCase)) return;
                }
                File.AppendAllText(file, home.Trim() + Environment.NewLine);
            }
            catch { }
        }



        public static object PickFolder(string initial)
        {
            try
            {
                using (var dialog = new System.Windows.Forms.FolderBrowserDialog())
                {
                    dialog.Description = "选择 Java 安装目录";
                    dialog.ShowNewFolderButton = true;
                    if (!string.IsNullOrWhiteSpace(initial) && Directory.Exists(initial))
                        dialog.SelectedPath = initial;
                    if (dialog.ShowDialog() != System.Windows.Forms.DialogResult.OK)
                        return new Dictionary<string, object> { { "ok", false }, { "cancelled", true } };
                    return new Dictionary<string, object> { { "ok", true }, { "path", dialog.SelectedPath } };
                }
            }
            catch (Exception ex)
            {
                return new Dictionary<string, object> { { "ok", false }, { "reason", ex.Message } };
            }
        }

        public static object CheckDuplicate(string vendor, int major)
        {
            var data = (Dictionary<string, object>)Scan();
            var existing = ((object[])data["javas"]).Cast<Dictionary<string, object>>()
                .Where(j => Convert.ToInt32(j["major"]) == major)
                .Select(j => (object)j)
                .ToArray();
            return new Dictionary<string, object>
            {
                { "duplicate", existing.Length > 0 },
                { "major", major },
                { "vendor", vendor ?? "temurin" },
                { "existing", existing },
            };
        }

        private static void EnsureWritableDirectory(string dir)
        {
            string probe = null;
            try
            {
                Directory.CreateDirectory(dir);
                probe = Path.Combine(dir, ".pel-write-test-" + Guid.NewGuid().ToString("N"));
                using (var stream = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    stream.WriteByte(0);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException("无法写入 Java 安装目录：" + dir + "。原因：" + ex.Message, ex);
            }
            finally
            {
                if (probe != null) { try { File.Delete(probe); } catch { } }
            }
        }

        private static string ResolveInstallRoot(string drive, string installPath)
        {
            string requested;
            if (!string.IsNullOrWhiteSpace(installPath))
            {
                string path = installPath.Trim().Replace('/', '\\');
                // Path.IsPathRooted 同样接受 C:relative 和 \relative，二者都依赖进程当前目录。
                if (!System.Text.RegularExpressions.Regex.IsMatch(path, @"^(?:[A-Za-z]:\\|\\\\[^\\]+\\[^\\]+)"))
                    throw new InvalidOperationException("安装目录必须是绝对路径");
                requested = Path.GetFullPath(path);
            }
            else
            {
                if (string.IsNullOrWhiteSpace(drive))
                    return Geode.Core.Paths.JavaCacheDir;
                string root = drive.Trim();
                if (!Path.IsPathRooted(root))
                    throw new InvalidOperationException("下载盘符无效");
                var info = new DriveInfo(Path.GetPathRoot(root));
                if (!info.IsReady)
                    throw new InvalidOperationException("目标磁盘不可用");
                requested = Path.Combine(info.RootDirectory.FullName, "PeacefulEcoLauncher", "Java");
            }

            return requested;
        }

        private static void CheckInstallAccess(string installRoot)
        {
            // 不自动改写到启动器所在的 C 盘；目标不可写时明确让用户换一个目录。
            EnsureWritableDirectory(installRoot);
            EnsureWritableDirectory(Path.Combine(installRoot, ".cache"));
        }

        // 从决定排队开始一直保留到任务结束。出队和 Tasks.Run 发布任务之间也不能再次提交。
        private static readonly HashSet<string> Downloads = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        private static void ReleaseDownload(string key)
        {
            lock (Downloads) Downloads.Remove(key);
        }

        public static object Start(string vendor, int major, string drive, string installPath = null)
        {
            vendor = (vendor ?? "auto").Trim().ToLowerInvariant();
            if (!AllowedVendor(vendor))
                return new Dictionary<string, object> { { "started", false }, { "reason", "不支持的 Java 发行版" } };
            if (major < 8 || major > 30)
                return new Dictionary<string, object> { { "started", false }, { "reason", "不支持的 Java 主版本" } };
            if (vendor == "dragonwell" && major != 8 && major != 11 && major != 17 && major != 21)
                return new Dictionary<string, object> { { "started", false }, { "reason", "Dragonwell 当前只提供 8 / 11 / 17 / 21" } };
            string installRoot;
            try { installRoot = ResolveInstallRoot(drive, installPath); }
            catch (Exception ex) { return new Dictionary<string, object> { { "started", false }, { "reason", ex.Message } }; }

            string key = vendor + "|" + major + "|" + installRoot.TrimEnd('\\', '/');
            lock (Downloads)
                if (!Downloads.Add(key))
                    return new Dictionary<string, object> { { "started", false }, { "reason", "相同的 Java 下载已在进行或排队中。" } };

            if (Tasks.Busy)
            {
                int position;
                try
                {
                    position = InstallQueue.Add("java", "Java " + major,
                        () => BeginDownload(vendor, major, installRoot, key, true), () => ReleaseDownload(key));
                }
                catch { ReleaseDownload(key); throw; }
                InstallQueue.Pump();
                return new Dictionary<string, object>
                {
                    { "started", false }, { "queued", true }, { "position", position },
                    { "task", Tasks.Current.ToJson() },
                };
            }
            return BeginDownload(vendor, major, installRoot, key, false);
        }

        private static object BeginDownload(string vendor, int major, string installRoot, string key, bool queued)
        {
            Task<TaskState> download;
            try
            {
                // A different task may have taken the slot since the queue check.
                if (Tasks.DownloadBusy)
                    throw new InvalidOperationException("已有任务正在进行，请先等待完成");
                if (!queued) CheckInstallAccess(installRoot);
                download = Tasks.Run("java", "Java " + major, tick =>
                {
                    // 排队不提前创建目录；轮到本任务时再验证可写，失败计入任务历史。
                    if (queued) CheckInstallAccess(installRoot);
                    var job = new JavaProgressJob("Java " + major, tick);
                    using (Tasks.Token.Register(job.Cancel))
                    {
                        var result = Geode.Core.Java.Download(major, vendor, installRoot, job);
                        RecordInstall(result.Home);
                        InvalidateScan();
                        return Task.FromResult(new Dictionary<string, object>
                        {
                            { "javaPath", result.JavaPath },
                            { "home", result.Home },
                            { "installRoot", installRoot },
                            { "version", result.Version },
                            { "vendor", vendor },
                            { "major", major },
                        });
                    }
                }, null, installRoot);
            }
            catch (Exception ex)
            {
                if (queued) throw; // InstallQueue releases this reservation on a rejected start.
                ReleaseDownload(key);
                return new Dictionary<string, object> { { "started", false }, { "reason", ex.Message } };
            }
            _ = download.ContinueWith(_ => ReleaseDownload(key), CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

            return new Dictionary<string, object>
            {
                { "started", true },
                { "task", Tasks.Current.ToJson() },
                { "installRoot", installRoot },
            };
        }
    }
}
