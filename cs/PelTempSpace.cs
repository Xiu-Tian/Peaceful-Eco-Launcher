using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;

namespace Pel
{
    /// <summary>
    /// Explicitly manages only PEL-named direct children of the Windows temp directory.
    /// It never scans or deletes the user's game directories or unrelated temp files.
    /// </summary>
    internal static class PelTempSpace
    {
        private static readonly StringComparison PathComparison = StringComparison.OrdinalIgnoreCase;
        private static readonly object Gate = new object();

        internal static object Snapshot()
        {
            string root = TempRoot();
            var items = new List<Dictionary<string, object>>();
            long total = 0;
            foreach (string path in SafeDirectories(root))
            {
                string name = Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                if (!IsManagedName(name)) continue;
                long size = 0;
                bool blocked = IsReparsePoint(path) || SmartCleanup.IsProtected(path);
                bool inUse = !blocked && IsInUse(path);
                if (!blocked && !InspectTree(path, out size)) blocked = true;
                total += size;
                DateTime written;
                try { written = Directory.GetLastWriteTime(path); }
                catch { written = DateTime.MinValue; }
                items.Add(new Dictionary<string, object>
                {
                    { "name", name }, { "path", path }, { "sizeBytes", size },
                    { "lastWrite", written == DateTime.MinValue ? "未知" : written.ToString("yyyy-MM-dd HH:mm") },
                    { "lastWriteUtcTicks", written == DateTime.MinValue ? 0L : written.ToUniversalTime().Ticks },
                    { "inUse", inUse }, { "blocked", blocked },
                    { "reason", blocked ? ProtectedReason : inUse ? "检测到目录中的程序仍在运行" : "" },
                });
            }
            items = items.OrderByDescending(x => Convert.ToInt64(x["sizeBytes"]))
                .ThenBy(x => Convert.ToString(x["name"]), StringComparer.OrdinalIgnoreCase).ToList();

            long free = -1;
            try
            {
                string driveRoot = Path.GetPathRoot(root);
                if (!string.IsNullOrEmpty(driveRoot)) free = new DriveInfo(driveRoot).AvailableFreeSpace;
            }
            catch { }
            string cachePath = Store.CacheDir ?? Distribution.CacheRoot;
            long cacheBytes = CacheQuota.TotalBytes(cachePath);
            return new Dictionary<string, object>
            {
                { "root", root }, { "count", items.Count }, { "totalBytes", total },
                { "freeBytes", free }, { "items", items },
                { "cachePath", cachePath ?? "" }, { "cacheBytes", cacheBytes },
            };
        }

        internal static object Clean(Dictionary<string, object> body)
        {
            if (SmartCleanup.Busy) throw new InvalidOperationException("请等当前下载、安装或启动任务结束后再清理临时目录。");
            var requested = Json.Arr(body != null && body.ContainsKey("names") ? body["names"] : null)
                .Select(value => value == null ? "" : Convert.ToString(value)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (requested.Count == 0) throw new InvalidOperationException("请先选择要清理的临时目录。");
            if (requested.Count > 500) throw new InvalidOperationException("一次最多清理 500 个目录。");

            lock (Gate)
            {
                string root = TempRoot();
                var currentImage = SafeCurrentImage();
                var removed = new List<Dictionary<string, object>>();
                var skipped = new List<Dictionary<string, object>>();
                long freed = 0;
                foreach (string name in requested)
                {
                    string path;
                    if (!TryManagedPath(root, name, out path) || !Directory.Exists(path))
                    {
                        skipped.Add(Result(name, "目录不存在或不属于可管理的 PEL 临时目录。"));
                        continue;
                    }
                    if (IsReparsePoint(path) || SmartCleanup.IsProtected(path))
                    {
                        skipped.Add(Result(name, ProtectedReason));
                        continue;
                    }
                    if (IsInUse(path, currentImage))
                    {
                        skipped.Add(Result(name, "检测到目录中的程序仍在运行，请退出相关程序后重试。"));
                        continue;
                    }
                    // Recheck the actual selection, not a stale UI scan. Only operate
                    // on entries in this snapshot, never recursively delete a new file.
                    var files = new List<string>();
                    var directories = new Stack<string>();
                    if (!InspectTree(path, out long size, files, directories))
                    {
                        skipped.Add(Result(name, ProtectedReason));
                        continue;
                    }
                    try
                    {
                        foreach (string file in files)
                            if (!ManagedCleanupFile.TryDelete(file, DateTime.MaxValue, _ => !SmartCleanup.Busy))
                                throw new IOException("文件正在使用或无法确认文件状态。");
                        foreach (string directory in directories)
                        {
                            if (SmartCleanup.Busy) throw new IOException("任务已开始，清理已停止。");
                            using (new Geode.Core.ModpackContentPath.PinnedDirectory(Path.GetDirectoryName(directory)))
                                Directory.Delete(directory, false);
                        }
                        if (Directory.Exists(path)) throw new IOException("目录仍然存在，可能有文件正在使用。");
                        freed += size;
                        removed.Add(new Dictionary<string, object> { { "name", name }, { "sizeBytes", size } });
                    }
                    catch (Exception ex)
                    {
                        skipped.Add(Result(name, "未能完整清理：" + ex.Message));
                    }
                }
                var snapshot = (Dictionary<string, object>)Snapshot();
                snapshot["removed"] = removed;
                snapshot["skipped"] = skipped;
                snapshot["freedBytes"] = freed;
                return snapshot;
            }
        }

        internal static bool IsManagedName(string name)
        {
            if (string.IsNullOrWhiteSpace(name) || name == "." || name == ".."
                || !string.Equals(Path.GetFileName(name), name, PathComparison)
                || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return false;
            // These are the names used by PEL's test/runtime workspaces. Requiring a
            // PEL prefix and an explicit user selection avoids touching other Temp data.
            return string.Equals(name, "PEL", PathComparison)
                || name.StartsWith("PEL-", PathComparison)
                || name.StartsWith("pel-", PathComparison);
        }

        private static string TempRoot() => Path.GetFullPath(Path.GetTempPath())
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        private static bool TryManagedPath(string root, string name, out string path)
        {
            path = null;
            if (!IsManagedName(name)) return false;
            try
            {
                string fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string full = Path.GetFullPath(Path.Combine(fullRoot, name));
                string parent = Path.GetDirectoryName(full)?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (!string.Equals(parent, fullRoot, PathComparison)) return false;
                path = full;
                return true;
            }
            catch { return false; }
        }

        private static IEnumerable<string> SafeDirectories(string root)
        {
            string[] paths;
            try
            {
                if (IsReparsePoint(root)) return new string[0];
                paths = Directory.EnumerateDirectories(root).ToArray();
            }
            catch (IOException) { return new string[0]; }
            catch (UnauthorizedAccessException) { return new string[0]; }
            return paths;
        }

        private const string ProtectedReason = "含游戏数据、链接或无法确认的文件，已跳过。";

        private static bool InspectTree(string root, out long size, List<string> files = null, Stack<string> directories = null)
        {
            size = 0;
            var pending = new Stack<string>();
            pending.Push(root);
            try
            {
                while (pending.Count > 0)
                {
                    string directory = pending.Pop();
                    directories?.Push(directory);
                    if (IsReparsePoint(directory)) return false;
                    foreach (string entry in Directory.EnumerateFileSystemEntries(directory))
                    {
                        var attributes = File.GetAttributes(entry);
                        if ((attributes & FileAttributes.ReparsePoint) != 0) return false;
                        // Also cover unregistered and portable game data inside a
                        // PEL-named workspace. Never descend into those directories.
                        switch (Path.GetFileName(entry).ToLowerInvariant())
                        {
                            case ".minecraft": case "versions": case "saves": case "level.dat":
                            case "launcher_profiles.json": case "options.txt": case "mods":
                            case "resourcepacks": case "shaderpacks": case "screenshots":
                                return false;
                        }
                        if ((attributes & FileAttributes.Directory) != 0) pending.Push(entry);
                        else
                        {
                            size += new FileInfo(entry).Length;
                            files?.Add(entry);
                        }
                    }
                }
                return true;
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        private static bool IsReparsePoint(string path)
        {
            try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
            catch { return true; }
        }

        private static string SafeCurrentImage()
        {
            try { return Path.GetFullPath(Process.GetCurrentProcess().MainModule.FileName); }
            catch { return ""; }
        }

        private static bool IsInUse(string root, string currentImage = null)
        {
            string fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            bool Inside(string image)
            {
                if (string.IsNullOrWhiteSpace(image)) return false;
                try
                {
                    string full = Path.GetFullPath(image);
                    return string.Equals(full, fullRoot, PathComparison)
                        || full.StartsWith(fullRoot + Path.DirectorySeparatorChar, PathComparison)
                        || full.StartsWith(fullRoot + Path.AltDirectorySeparatorChar, PathComparison);
                }
                catch { return false; }
            }
            if (Inside(currentImage ?? SafeCurrentImage())) return true;
            // Test workspaces record the launcher/game PID in *pid*.txt. Compare the
            // process start time to the marker timestamp so a recycled Windows PID
            // does not permanently make an old directory look busy.
            try
            {
                foreach (string marker in Directory.EnumerateFiles(fullRoot, "*pid*.txt", SearchOption.TopDirectoryOnly))
                {
                    if (IsReparsePoint(marker)) return true;
                    DateTime markerTime = File.GetLastWriteTimeUtc(marker);
                    // A restricted process may not be able to see the just-started
                    // owner yet. A fresh or partially written marker is a lease.
                    if (markerTime >= DateTime.UtcNow.AddMinutes(-10)) return true;
                    int pid;
                    if (!int.TryParse(File.ReadAllText(marker).Trim(), out pid) || pid <= 0) continue;
                    try
                    {
                        using (Process process = Process.GetProcessById(pid))
                        {
                            if (process.StartTime.ToUniversalTime() <= markerTime.AddSeconds(10)) return true;
                        }
                    }
                    catch (ArgumentException) { }
                    catch (InvalidOperationException) { }
                    catch (System.ComponentModel.Win32Exception) { return true; }
                }
            }
            catch (IOException) { return true; }
            catch (UnauthorizedAccessException) { return true; }

            Process[] processes;
            try { processes = Process.GetProcesses(); }
            catch { return true; } // If process state cannot be inspected, fail closed.
            foreach (Process process in processes)
            {
                try { if (Inside(process.MainModule?.FileName)) return true; }
                catch { }
                finally { process.Dispose(); }
            }
            return false;
        }

        private static Dictionary<string, object> Result(string name, string reason) =>
            new Dictionary<string, object> { { "name", name }, { "reason", reason } };
    }
}
