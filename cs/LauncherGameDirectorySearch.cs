using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Pel
{
    internal static partial class LauncherGameDirectoryDiscovery
    {
        // A name, empty directory or PCL\Setup.ini alone is not evidence for a guessed root.
        private static bool HasGameStructure(string path)
        {
            var versions = new DirectoryInfo(Path.Combine(path, "versions"));
            bool standard = string.Equals(Path.GetFileName(path), ".minecraft", StringComparison.OrdinalIgnoreCase);
            if (versions.Exists)
            {
                if ((versions.Attributes & FileAttributes.ReparsePoint) != 0) return false;
                if (standard) return true;
                if (versions.EnumerateDirectories().Take(256)
                    .Any(v => (v.Attributes & FileAttributes.ReparsePoint) == 0 && File.Exists(Path.Combine(v.FullName, v.Name + ".json"))))
                    return true;
            }
            return Directory.Exists(Path.Combine(path, "assets")) && Directory.Exists(Path.Combine(path, "libraries"))
                && (standard || versions.Exists || File.Exists(Path.Combine(path, "launcher_profiles.json")));
        }

        private static bool ProbeGameRoot(ScanResult result, string path, string source)
        {
            try
            {
                var directory = new DirectoryInfo(path);
                if (!directory.Exists || (directory.Attributes & FileAttributes.ReparsePoint) != 0 || !HasGameStructure(path)) return false;
                AddCandidate(result, path, "", source);
                return true;
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        private static List<string> CollectCommonLocations(LauncherLocations locations)
        {
            var paths = new List<string>();
            foreach (var drive in DriveInfo.GetDrives())
            {
                try
                {
                    if (drive.DriveType != DriveType.Fixed || !drive.IsReady) continue;
                    foreach (var parent in new[] { "", "Games", "Game", "游戏" })
                    {
                        string baseDir = Path.Combine(drive.Name, parent);
                        paths.Add(Path.Combine(baseDir, ".minecraft"));
                        foreach (var name in new[] { "PCL", "PCL2", "Minecraft", "我的世界", "MC", "HMCL" })
                        {
                            string dir = Path.Combine(baseDir, name);
                            if (!Directory.Exists(dir)) continue;
                            if (HasPclExecutable(dir)) locations.PclInstallDirs.Add(dir);
                            if (name == "HMCL") locations.HmclDirs.Add(dir);
                            paths.Add(dir);
                            paths.Add(Path.Combine(dir, ".minecraft"));
                        }
                    }
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            return paths;
        }

        private static readonly HashSet<string> SkipSubtrees = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "$Recycle.Bin", "System Volume Information", "$Windows.~BT", "node_modules", ".git"
        };

        // These are OS components only when their parent is the real Windows directory.
        private static readonly HashSet<string> WindowsComponents = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "System32", "SysWOW64", "WinSxS", "Installer", "servicing", "SoftwareDistribution", "assembly"
        };

        private static readonly HashSet<string> DeferredFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Windows", "Program Files", "Program Files (x86)", "ProgramData", "Cache", "Code Cache", "GPUCache", "Temp"
        };

        private static readonly HashSet<string> PreferredFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".minecraft", "Minecraft", "我的世界", "MC", "PCL", "PCL2", "HMCL", "Game", "Games", "游戏", "整合包"
        };

        // One set of queues per root: shallow folders on a large system disk must not
        // keep the game disk from reaching its deeper directories before the deadline.
        private sealed class SearchQueue
        {
            public readonly Queue<string> Preferred = new Queue<string>();
            public readonly Queue<string> Normal = new Queue<string>();
            public readonly Queue<string> Deferred = new Queue<string>();
            private int normalTurns;
            public bool HasWork => Preferred.Count != 0 || Normal.Count != 0 || Deferred.Count != 0;

            public (SearchQueue Queue, string Path, bool Deferred) Next()
            {
                if (Preferred.Count != 0) return (this, Preferred.Dequeue(), false);
                // Give large software/cache trees a share of the budget even if Normal never empties.
                if (Deferred.Count != 0 && (Normal.Count == 0 || ++normalTurns >= 5))
                {
                    normalTurns = 0;
                    return (this, Deferred.Dequeue(), true);
                }
                return (this, Normal.Dequeue(), false);
            }
        }

        // Keep only the last manual search. Import revalidates each selected path, never repeats
        // a whole tree walk, and cannot be extended to arbitrary directories by the client.
        private sealed class FolderSearch
        {
            public readonly string Id = Guid.NewGuid().ToString("N");
            public readonly HashSet<string> Matches = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            public readonly HashSet<string> Roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }
        private static volatile FolderSearch lastSearch;

        private static void RecordGameRoot(FolderSearch search, ScanResult result, string path, int limit)
        {
            string key = NormalizeForCompare(path);
            lock (search)
            {
                if (search.Matches.Count >= limit) return;
                if (!result.Candidates.ContainsKey(key)) AddCandidate(result, path, "", "其他游戏目录");
                if (result.Candidates.TryGetValue(key, out var known) && known.Valid) search.Matches.Add(key);
            }
        }

        private static string SearchOtherMinecraftFolders(ScanResult result, Action<string> publish)
        {
            var index = StartIndexQuery();
            var roots = new List<string>();
            bool unreadable = false;
            foreach (var drive in DriveInfo.GetDrives())
            {
                try
                {
                    var type = drive.DriveType;
                    if ((type == DriveType.Fixed || type == DriveType.Removable) && drive.IsReady)
                        roots.Add(drive.RootDirectory.FullName);
                }
                catch (IOException) { unreadable = true; }
                catch (UnauthorizedAccessException) { unreadable = true; }
            }
            if (unreadable || roots.Count == 0)
                AddIssue(result, "游戏目录搜索", roots.Count == 0 ? "没有可搜索的本地磁盘。" : "部分磁盘无法读取，已跳过。", "");
            string file = string.IsNullOrWhiteSpace(Store.CacheDir) ? null : Path.Combine(Store.CacheDir, "game-roots-v1.txt");
            return SearchMinecraftFolders(roots, result, true, publish, index, file);
        }

        private static string SearchMinecraftFolders(IEnumerable<string> roots, ScanResult result, bool all = false,
            Action<string> publish = null, Task<string[]> index = null, string cacheFile = null)
        {
            int maxFolders = all ? 200000 : 12000, maxMillis = all ? 60000 : 12000, maxResults = all ? MaxIndexedGames : 150;
            string windowsDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            var search = new FolderSearch();
            var queues = new List<SearchQueue>();
            int unreadable = 0;
            foreach (string raw in roots)
            {
                try
                {
                    string root = NormalizeForCompare(raw);
                    if (!IsOrdinaryDirectory(root) || !search.Roots.Add(root)) continue;
                    var queue = new SearchQueue();
                    queue.Normal.Enqueue(root);
                    queues.Add(queue);
                }
                catch (IOException) { unreadable++; }
                catch (UnauthorizedAccessException) { unreadable++; }
            }
            var timer = Stopwatch.StartNew();
            lastSearch = search;
            int published = result.Candidates.Count;
            long nextUpdate = 0;
            if (all) ProbeIndexPaths(ReadGameIndex(cacheFile), search, result, windowsDirectory);
            // Only publish between parallel batches, when no worker can mutate the snapshot.
            void UpdateResults()
            {
                if (index != null && index.Status == TaskStatus.RanToCompletion)
                {
                    ProbeIndexPaths(index.Result, search, result, windowsDirectory);
                    index = null;
                }
                if (result.Candidates.Count == published || timer.ElapsedMilliseconds < nextUpdate) return;
                published = result.Candidates.Count;
                nextUpdate = timer.ElapsedMilliseconds + 750;
                publish?.Invoke(search.Id);
            }
            int scheduled = queues.Count;
            void Inspect((SearchQueue Queue, string Path, bool Deferred) item)
            {
                string path = item.Path;
                try
                {
                    // Check immediately before traversal, not when adding to a potentially long queue.
                    if (timer.ElapsedMilliseconds >= maxMillis || !IsOrdinaryDirectory(path)) return;
                    if (path.EndsWith(@"\.minecraft", StringComparison.OrdinalIgnoreCase) && HasGameStructure(path))
                    {
                        RecordGameRoot(search, result, path, maxResults);
                        return; // Don't walk the assets of a verified game.
                    }
                    if (Volatile.Read(ref scheduled) >= maxFolders) return;
                    bool windows = string.Equals(path, windowsDirectory, StringComparison.OrdinalIgnoreCase);
                    foreach (string child in Directory.EnumerateDirectories(path))
                    {
                        if (timer.ElapsedMilliseconds >= maxMillis) break;
                        string name = Path.GetFileName(child);
                        if (SkipSubtrees.Contains(name) || (windows && WindowsComponents.Contains(name))) continue;
                        if (Interlocked.Increment(ref scheduled) > maxFolders) break;
                        var target = PreferredFolders.Contains(name) ? item.Queue.Preferred
                            : item.Deferred || DeferredFolders.Contains(name) ? item.Queue.Deferred : item.Queue.Normal;
                        lock (item.Queue) target.Enqueue(child);
                    }
                }
                catch (UnauthorizedAccessException) { Interlocked.Increment(ref unreadable); }
                catch (IOException) { Interlocked.Increment(ref unreadable); }
            }

            // Drain only between batches: never race a dequeue against workers adding children.
            // Limit outstanding disk reads and keep rotating over drives even if one has a large backlog.
            var batch = new List<(SearchQueue Queue, string Path, bool Deferred)>(64);
            var options = new ParallelOptions { MaxDegreeOfParallelism = 4 };
            int cursor = 0;
            while (timer.ElapsedMilliseconds < maxMillis && search.Matches.Count < maxResults)
            {
                UpdateResults();
                if (search.Matches.Count >= maxResults) break;
                batch.Clear();
                int empty = 0;
                while (empty < queues.Count && batch.Count < 64)
                {
                    var queue = queues[cursor++ % queues.Count];
                    if (!queue.HasWork) { empty++; continue; }
                    empty = 0;
                    batch.Add(queue.Next());
                }
                if (batch.Count == 0) break;
                if (batch.Count == 1) Inspect(batch[0]);
                else Parallel.ForEach(batch, options, Inspect);
            }
            if (scheduled >= maxFolders || timer.ElapsedMilliseconds >= maxMillis || search.Matches.Count >= maxResults)
                AddIssue(result, "游戏目录搜索", "已达到搜索上限，部分目录未检查。", "");
            if (unreadable > 0) AddIssue(result, "游戏目录搜索", "部分目录无法读取，已跳过。", "");
            if (all && lastSearch == search) SaveGameIndex(cacheFile, search.Matches);
            return search.Id;
        }

        private static string SearchSelectedFolder(string directory, ScanResult result)
        {
            var root = NormalizeForCompare(directory);
            if (!Path.IsPathRooted(directory) || !Directory.Exists(root) || !IsOrdinaryDirectory(root))
                throw new InvalidOperationException("请选择实际存在的文件夹，不能选择目录链接。");
            return SearchMinecraftFolders(new[] { root }, result);
        }

        private static void RecheckSearchResults(string searchId, IEnumerable<string> requested, ScanResult result)
        {
            var search = lastSearch;
            if (search == null || search.Id != searchId) throw new InvalidOperationException("搜索结果已过期，请重新搜索。");
            foreach (var path in requested.Select(NormalizeForCompare).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                lock (search) { if (!search.Matches.Contains(path)) continue; }
                for (var dir = new DirectoryInfo(path); ; dir = dir.Parent)
                {
                    if (dir == null || !dir.Exists || !IsOrdinaryDirectory(dir.FullName))
                        throw new InvalidOperationException("搜索目录已移动或变为链接，请重新搜索。");
                    if (search.Roots.Contains(NormalizeForCompare(dir.FullName))) break;
                }
                if (!ProbeGameRoot(result, path, "游戏目录搜索"))
                    throw new InvalidOperationException("目录不再包含游戏文件，请重新搜索。");
            }
        }
    }
}
