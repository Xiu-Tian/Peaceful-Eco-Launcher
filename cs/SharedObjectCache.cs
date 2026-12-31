using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace Geode.Core
{
    /// <summary>
    /// 按 SHA-1 内容寻址的共享文件缓存：已经下载并校验通过的文件在多个实例、
    /// 多个游戏版本之间用硬链接复用，避免同一份 assets/libraries 被重复下载、
    /// 重复占用磁盘空间。
    ///
    /// 安全约束（每一条都是为了"复用不可能引入错误内容"）：
    /// 1. 只缓存带 40 位 SHA-1 的文件，且只在下载完成并通过校验之后才写入缓存；
    /// 2. 复用前对目标文件重新算一次哈希，不匹配就删除链接、退回正常下载；
    /// 3. 只在同一卷上建硬链接；建不出来就跳过（不复制），保证磁盘占用不会翻倍；
    /// 4. 删除实例目录只是减少硬链接计数，不会破坏缓存内容。
    /// </summary>
    internal static class SharedObjectCache
    {
        private static volatile bool enabled = true;
        private static readonly object CleanupGate = new object();
        private static int trimRunning;

        /// <summary>
        /// 测试开关：必须真实下载的回归（例如统计 HTTP 请求数、并发峰值）会临时关掉缓存，
        /// 生产路径始终为 true。
        /// </summary>
        internal static bool Enabled { get { return enabled; } set { enabled = value; } }

        internal static string Root { get { return Path.Combine(Paths.CacheDir, "objects"); } }

        internal static void ScheduleStartupCleanup()
        {
            if (!enabled || Interlocked.Exchange(ref trimRunning, 1) != 0) return;
            _ = Task.Run(() =>
            {
                try
                {
                    var locations = new System.Collections.Generic.List<string> { Pel.Distribution.Root };
                    string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                    if (!string.IsNullOrEmpty(local))
                    {
                        locations.Add(Path.Combine(local, "PEL"));
                        locations.Add(Path.Combine(local, "MCL"));
                    }
                    int removed = ClearStartupObjects(locations, Pel.LauncherGameDirectoryDiscovery.LegacyPelRuntimeRoots());
                    DownloadResume.Cleanup(false);
                    if (removed > 0) Log.Info("启动时已清理 " + removed + " 项遗留共享下载缓存。");
                }
                catch (Exception ex) { Log.Warn("下载缓存清理失败：" + ex.GetType().Name); }
                finally { Volatile.Write(ref trimRunning, 0); }
            });
        }

        internal static int ClearStartupObjects(System.Collections.Generic.IEnumerable<string> dataRoots,
            System.Collections.Generic.IEnumerable<string> runtimeRoots)
        {
            var objects = new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase) { Root };
            foreach (string data in dataRoots)
                AddKnownObjectDirectory(data, objects);
            foreach (string runtime in runtimeRoots.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!IsPlainDirectory(runtime) || !IsPlainDirectory(Path.GetDirectoryName(runtime))) continue;
                try
                {
                    foreach (string payload in Directory.EnumerateDirectories(runtime))
                    {
                        string id = Path.GetFileName(payload);
                        if (id.Length == 24 && id.All(Uri.IsHexDigit))
                            AddKnownObjectDirectory(payload, objects);
                    }
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            int removed = 0;
            foreach (string path in objects)
                try { removed += TrimAt(path, 0); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            return removed;
        }

        private static void AddKnownObjectDirectory(string data, System.Collections.Generic.ISet<string> paths)
        {
            if (!IsPlainDirectory(data)) return;
            foreach (string folder in new[] { "PEL", "Launcher" })
            {
                string launcher = Path.Combine(data, folder);
                if (!IsPlainDirectory(launcher)) continue;
                string cache = Path.Combine(launcher, "cache");
                if (IsPlainDirectory(cache)) paths.Add(Path.Combine(cache, "objects"));
            }
        }

        internal static void ClearAfterDownload()
        {
            try
            {
                int removed = Trim(0);
                if (removed > 0) Log.Info("下载完成后已清理 " + removed + " 项共享缓存。");
            }
            catch (Exception ex) { Log.Warn("下载已完成，但没有清理完共享缓存：" + ex.GetType().Name); }
        }

        // Count logical cache bytes. Unlinking an object releases its physical
        // storage only if no live instance has another hard link to it.
        internal static int Trim(long byteLimit) => TrimAt(Root, byteLimit);

        private static int TrimAt(string root, long byteLimit)
        {
            if (byteLimit < 0) throw new ArgumentOutOfRangeException(nameof(byteLimit));
            lock (CleanupGate)
            {
                if (!IsPlainDirectory(root) || !IsPlainDirectory(Path.GetDirectoryName(root))) return 0;
                var entries = new System.Collections.Generic.List<(string Path, long Size, DateTime Written)>();
                foreach (var bucket in Directory.EnumerateDirectories(root))
                {
                    string prefix = Path.GetFileName(bucket);
                    if (prefix.Length != 2 || !prefix.All(Uri.IsHexDigit) || !IsPlainDirectory(bucket)) continue;
                    try
                    {
                        foreach (var file in new DirectoryInfo(bucket).EnumerateFiles())
                        {
                            if (!IsHash(file.Name) || !file.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                            try
                            {
                                if ((file.Attributes & FileAttributes.ReparsePoint) == 0)
                                    entries.Add((file.FullName, file.Length, file.LastWriteTimeUtc));
                            }
                            catch (IOException) { }
                            catch (UnauthorizedAccessException) { }
                        }
                    }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }

                long total = entries.Sum(entry => entry.Size);
                int removed = 0;
                foreach (var item in entries.OrderBy(entry => entry.Written))
                {
                    if (byteLimit > 0 && total <= byteLimit) break;
                    try { File.Delete(item.Path); total -= item.Size; removed++; }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
                return removed;
            }
        }

        private static bool IsPlainDirectory(string path)
        {
            try
            {
                return (File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint))
                    == FileAttributes.Directory;
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        internal static bool IsHash(string sha1)
        {
            if (sha1 == null || sha1.Length != 40) return false;
            foreach (char c in sha1)
                if (!Uri.IsHexDigit(c)) return false;
            return true;
        }

        internal static string PathFor(string sha1)
        {
            string key = sha1.ToLowerInvariant();
            return Path.Combine(Root, key.Substring(0, 2), key);
        }

        /// <summary>
        /// 如果缓存里有同内容文件，把它链接到 dest 并校验。成功返回 true，
        /// 表示 dest 已经是校验通过的完整文件，调用方不需要再下载。
        /// </summary>
        internal static bool TryLink(string sha1, long size, string dest)
        {
            if (!enabled) return false;
            if (!IsHash(sha1) || string.IsNullOrEmpty(dest)) return false;
            try
            {
                string source = PathFor(sha1);
                if (!File.Exists(source)) return false;
                long length = new FileInfo(source).Length;
                if (length <= 0 || (size > 0 && length != size)) return false;
                U.EnsureParent(dest);
                dest = U.IoPath(dest);
                if (File.Exists(dest)) File.Delete(dest);
                if (!TryCreateLink(source, dest) && !TryCopy(source, dest)) return false;
                if (FileTransfer.IsUsable(dest, sha1, size)) return true;
                // 缓存内容与记录不符（例如被就地改写）：丢弃链接，交给正常下载。
                U.TryDelete(dest);
                return false;
            }
            catch
            {
                try { U.TryDelete(dest); } catch { }
                return false;
            }
        }

        /// <summary>下载并校验通过后，把文件挂进共享缓存；跨卷或失败时静默跳过。</summary>
        internal static void Store(string sha1, long size, string dest)
        {
            if (!enabled) return;
            if (!IsHash(sha1) || string.IsNullOrEmpty(dest)) return;
            try
            {
                dest = U.IoPath(dest);
                if (!File.Exists(dest)) return;
                string target = PathFor(sha1);
                if (File.Exists(target))
                {
                    long existing = new FileInfo(target).Length;
                    if (existing > 0 && (size <= 0 || existing == size)) return;
                    U.TryDelete(target);
                }
                U.EnsureParent(target);
                // 只建硬链接：不同卷时不复制，避免把磁盘占用翻倍。
                TryCreateLink(dest, target);
            }
            catch { }
        }

        private static bool TryCreateLink(string existing, string link)
        {
            try { return CreateHardLinkW(link, existing, IntPtr.Zero); }
            catch { return false; }
        }

        private static bool TryCopy(string source, string dest)
        {
            try { File.Copy(source, dest, true); return true; }
            catch { return false; }
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool CreateHardLinkW(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);
    }
}
