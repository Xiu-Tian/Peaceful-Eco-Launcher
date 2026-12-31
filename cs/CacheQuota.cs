using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Pel
{
    /// <summary>Global persistent cache cap. Large downloads and installer work stay in StagingDir instead.</summary>
    internal static class CacheQuota
    {
        internal const long MaxBytes = 100L * 1024 * 1024;
        private static readonly object Gate = new object();
        private static int _timerStarted;

        internal static long Trim()
        {
            string root = Store.CacheDir;
            if (string.IsNullOrWhiteSpace(root)) root = Distribution.CacheRoot;
            return Trim(root, MaxBytes);
        }

        internal static long Trim(string root, long maxBytes)
        {
            if (maxBytes < 0) throw new ArgumentOutOfRangeException(nameof(maxBytes));
            try
            {
                if (!IsPlainDirectory(root)) return 0;
                lock (Gate)
                {
                    var files = EnumerateFiles(root).ToList();
                    long total = files.Sum(file => file.Size);
                    long removed = 0;
                    foreach (var file in files.OrderBy(item => item.LastWriteUtc))
                    {
                        if (total <= maxBytes) break;
                        try
                        {
                            try { File.SetAttributes(file.Path, FileAttributes.Normal); } catch { }
                            File.Delete(file.Path);
                            if (!File.Exists(file.Path))
                            {
                                total -= file.Size;
                                removed += file.Size;
                            }
                        }
                        catch (IOException) { }
                        catch (UnauthorizedAccessException) { }
                    }
                    return removed;
                }
            }
            catch (IOException) { return 0; }
            catch (UnauthorizedAccessException) { return 0; }
        }

        internal static long TotalBytes(string root)
        {
            try { return IsPlainDirectory(root) ? EnumerateFiles(root).Sum(file => file.Size) : 0; }
            catch { return 0; }
        }

        internal static void SchedulePeriodicTrim()
        {
            if (Interlocked.Exchange(ref _timerStarted, 1) != 0) return;
            Task.Run(async () =>
            {
                while (true)
                {
                    await Task.Delay(TimeSpan.FromMinutes(1)).ConfigureAwait(false);
                    Trim();
                }
            });
        }

        private static IEnumerable<(string Path, long Size, DateTime LastWriteUtc)> EnumerateFiles(string root)
        {
            var pending = new Stack<string>();
            pending.Push(root);
            while (pending.Count > 0)
            {
                string directory = pending.Pop();
                IEnumerable<string> entries;
                try { entries = Directory.EnumerateFileSystemEntries(directory).ToArray(); }
                catch (IOException) { continue; }
                catch (UnauthorizedAccessException) { continue; }
                foreach (string path in entries)
                {
                    FileAttributes attributes;
                    try { attributes = File.GetAttributes(path); }
                    catch (IOException) { continue; }
                    catch (UnauthorizedAccessException) { continue; }
                    if ((attributes & FileAttributes.ReparsePoint) != 0) continue;
                    if ((attributes & FileAttributes.Directory) != 0)
                    {
                        pending.Push(path);
                        continue;
                    }
                    long size;
                    DateTime lastWriteUtc;
                    try
                    {
                        var info = new FileInfo(path);
                        size = info.Length;
                        lastWriteUtc = info.LastWriteTimeUtc;
                    }
                    catch (IOException) { continue; }
                    catch (UnauthorizedAccessException) { continue; }
                    yield return (path, size, lastWriteUtc);
                }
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
    }
}
