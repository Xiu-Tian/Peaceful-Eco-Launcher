using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Pel
{
    // Display cache only. Launch/install paths still call Store.ListInstalled directly.
    internal static class StartupVersions
    {
        internal static string Fingerprint(Settings settings)
        {
            // Each .minecraft root has an independent display cache.
            // v8: foreign jar and inheritance references do not establish PEL ownership.
            var text = new StringBuilder("v8|" + Store.McDir);
            Action<FileInfo> add = file => {
                string path = file.FullName;
                text.Append('|').Append(path).Append(':').Append(file.Exists ? file.Length : -1).Append(':').Append(file.Exists ? file.LastWriteTimeUtc.Ticks : 0);
            };
            LibraryFolders.All();
            add(new FileInfo(Instances.MetadataPath));
            add(new FileInfo(Path.Combine(Store.AppDir, "library-folders.json")));
            foreach (string dir in Store.VersionDirectories(settings).OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
            {
                text.Append('|').Append(dir);
                // Directory enumeration already returns length and last-write time.
                foreach (var file in new DirectoryInfo(dir).EnumerateFiles().OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase)) add(file);
                foreach (string child in new[] { "mods", "saves" }) {
                    string path = Path.Combine(dir, child);
                    text.Append('|').Append(path).Append(':').Append(Directory.Exists(path) ? Directory.GetLastWriteTimeUtc(path).Ticks : 0);
                }
            }
            using (var sha = SHA256.Create()) return Convert.ToBase64String(sha.ComputeHash(Encoding.UTF8.GetBytes(text.ToString())));
        }
        internal static List<Dictionary<string, object>> Read(Settings settings) => ReadCore(settings, false);

        internal static void WarmAtStartup(Settings settings)
        {
            foreach (string root in Store.RegisteredGameDirs(settings))
                using (Store.UseResolvedGameDir(root)) ReadCore(settings, true);
        }

        private static List<Dictionary<string, object>> ReadCore(Settings settings, bool writeCache)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                string cachePath = CacheKeyForRoot(Store.McDir);
                if (Store.VersionDirectories(settings).Any(InstallationVisibility.IsPending))
                    return ReadDisplayVersions(settings);
                string key = Fingerprint(settings);
                var cached = Json.Obj(Cache.Read(cachePath, 0));
                if (cached != null && Json.Str(Json.Pick(cached, "fingerprint")) == key && cached.ContainsKey("versions")) {
                    var rows = Json.Arr(cached["versions"]).Select(Json.Obj).Where(v => v != null).ToList();
                    Geode.Core.Log.Info("[startup] 版本列表缓存命中 " + watch.ElapsedMilliseconds + "ms");
                    return rows;
                }
                var result = ReadDisplayVersions(settings);
                // Never cache an inconsistent snapshot or installation visibility state.
                if (writeCache && key == Fingerprint(settings)) Cache.Write(cachePath, Json.Stringify(new Dictionary<string, object> { { "fingerprint", key }, { "versions", result } }));
                Geode.Core.Log.Info("[startup] 版本列表重建 " + watch.ElapsedMilliseconds + "ms");
                return result;
            }
            catch { return ReadDisplayVersions(settings); }
        }

        private static List<Dictionary<string, object>> ReadDisplayVersions(Settings settings)
        {
            var installed = Store.ScanInstalled(settings, true);
            try
            {
                var instances = Instances.Load();
                // Only registered instances or profiles marked "instance" can own hidden layers.
                if (instances.Count == 0 && !installed.Any(v =>
                    string.Equals(Json.Str(Json.Pick(v, "type")), "instance", StringComparison.OrdinalIgnoreCase)))
                    return installed;
                return FilterDisplayDependencies(installed, instances, ReadVersionGraph(settings));
            }
            catch { return installed; }
        }

        private static Dictionary<string, Dictionary<string, object>> ReadVersionGraph(Settings settings)
        {
            var graph = new Dictionary<string, Dictionary<string, object>>(StringComparer.OrdinalIgnoreCase);
            foreach (string dir in Store.VersionDirectories(settings))
            {
                string id = Path.GetFileName(dir);
                if (string.IsNullOrWhiteSpace(id) || id == "." || id == "..") continue;
                string file = LocalVersionIdentity.FindManifestFile(dir, id);
                try
                {
                    if (file == null || new FileInfo(file).Length > 8 * 1024 * 1024) continue;
                    var data = Json.Obj(Json.Parse(File.ReadAllText(file, Encoding.UTF8)));
                    // ParentIds only follows these two fields. Do not retain every version's
                    // libraries, arguments and downloads while scanning the remaining manifests.
                    if (data == null) continue;
                    data.TryGetValue("inheritsFrom", out var inherits);
                    data.TryGetValue("jar", out var jar);
                    if (inherits == null && jar == null)
                    {
                        // Duplicate IDs in legacy library folders still use the last valid manifest.
                        graph.Remove(id);
                        continue;
                    }
                    graph[id] = new Dictionary<string, object>(2)
                    {
                        { "inheritsFrom", Json.Str(inherits) }, { "jar", Json.Str(jar) }
                    };
                }
                catch { }
            }
            return graph;
        }

        internal static List<Dictionary<string, object>> FilterDisplayDependencies(
            List<Dictionary<string, object>> visibleVersions,
            IEnumerable<InstanceRecord> instances,
            Dictionary<string, Dictionary<string, object>> versionGraph)
        {
            var hidden = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            // Exact version IDs are instance identities; the same Minecraft base version may also
            // be installed as a standalone playable entry and must not be folded into a loader.
            var independentVersionIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var managed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var instance in instances ?? Enumerable.Empty<InstanceRecord>())
            {
                if (!string.IsNullOrWhiteSpace(instance.Id))
                {
                    managed.Add(instance.Id);
                    independentVersionIds.Add(instance.Id);
                }
                if (!string.IsNullOrWhiteSpace(instance.Mc)
                    && !string.Equals(instance.Id, instance.Mc, StringComparison.OrdinalIgnoreCase))
                    AddParentChain(instance.Mc, instance.Id, versionGraph, hidden);
            }

            foreach (var version in visibleVersions ?? new List<Dictionary<string, object>>())
            {
                string id = Json.Str(version.ContainsKey("id") ? version["id"] : null);
                if (string.IsNullOrWhiteSpace(id)) continue;
                string type = Json.Str(version.ContainsKey("type") ? version["type"] : null);
                if (string.Equals(type, "instance", StringComparison.OrdinalIgnoreCase)) independentVersionIds.Add(id);
                else if (IsStandaloneVanillaVersion(version)) independentVersionIds.Add(id);

                // Only PEL instances own their installation layers. External profiles can
                // share clients or inherit from another independently selectable profile.
                if (!managed.Contains(id) && !string.Equals(type, "instance", StringComparison.OrdinalIgnoreCase)) continue;
                Dictionary<string, object> profile;
                if (version.TryGetValue("playable", out var playable) && playable is bool && !(bool)playable) continue;
                if (versionGraph == null || !versionGraph.TryGetValue(id, out profile)) continue;
                foreach (string parent in ParentIds(profile))
                    AddParentChain(parent, id, versionGraph, hidden);
            }

            // Dependency relationships may mark the exact ID hidden, but an explicitly registered
            // playable instance (including vanilla) always remains visible in its own right.
            hidden.ExceptWith(independentVersionIds);

            return (visibleVersions ?? new List<Dictionary<string, object>>())
                .Where(version =>
                {
                    string id = Json.Str(version.ContainsKey("id") ? version["id"] : null);
                    string type = Json.Str(version.ContainsKey("type") ? version["type"] : null);
                    return string.IsNullOrWhiteSpace(id) || independentVersionIds.Contains(id)
                        || string.Equals(type, "instance", StringComparison.OrdinalIgnoreCase) || !hidden.Contains(id);
                }).ToList();
        }

        private static bool IsStandaloneVanillaVersion(Dictionary<string, object> version)
        {
            if (version == null) return false;
            string id = Json.Str(version.ContainsKey("id") ? version["id"] : null);
            string mc = Json.Str(version.ContainsKey("mc") ? version["mc"] : null);
            string loader = Json.Str(version.ContainsKey("loader") ? version["loader"] : null);
            string type = Json.Str(version.ContainsKey("type") ? version["type"] : null);
            return !string.IsNullOrWhiteSpace(id)
                && string.Equals(id, mc, StringComparison.OrdinalIgnoreCase)
                && string.Equals(loader, "vanilla", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(type, "instance", StringComparison.OrdinalIgnoreCase);
        }

        private static void AddParentChain(string start, string child,
            Dictionary<string, Dictionary<string, object>> versionGraph, HashSet<string> hidden)
        {
            if (versionGraph == null) return;
            var pending = new Queue<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            pending.Enqueue(start);
            while (pending.Count > 0)
            {
                string current = pending.Dequeue();
                if (string.IsNullOrWhiteSpace(current) || !seen.Add(current)
                    || string.Equals(current, child, StringComparison.OrdinalIgnoreCase)) continue;
                hidden.Add(current);
                Dictionary<string, object> config;
                if (!versionGraph.TryGetValue(current, out config)) continue;
                foreach (string parent in ParentIds(config)) pending.Enqueue(parent);
            }
        }

        private static IEnumerable<string> ParentIds(Dictionary<string, object> config)
        {
            if (config == null) yield break;
            string inherits = Json.Str(config.ContainsKey("inheritsFrom") ? config["inheritsFrom"] : null);
            string jar = Json.Str(config.ContainsKey("jar") ? config["jar"] : null);
            if (!string.IsNullOrWhiteSpace(inherits)) yield return inherits;
            if (!string.IsNullOrWhiteSpace(jar) && !string.Equals(jar, inherits, StringComparison.OrdinalIgnoreCase)) yield return jar;
        }

        // Start only after recovery and migration have completed. The first
        // bootstrap consumes this scan once; refresh and retry always rescan.
        private static Task<List<Dictionary<string, object>>> _startupScan;
        private static string[] _startupRoots;
        private static readonly TimeSpan SnapshotLifetime = TimeSpan.FromSeconds(10);
        private static readonly System.Diagnostics.Stopwatch ScanAge = new System.Diagnostics.Stopwatch();

        internal static void BeginStartupScan(Settings settings)
        {
            _startupRoots = Store.RegisteredGameDirs(settings).ToArray();
            _startupScan = Task.Run(() =>
            {
                var rows = ReadRoots(settings, _startupRoots, true);
                ScanAge.Restart();
                return rows;
            });
        }

        internal static async Task<List<Dictionary<string, object>>> ForBootstrap(Settings settings)
        {
            var scan = Interlocked.Exchange(ref _startupScan, null);
            if (scan != null)
            {
                var rows = await scan.ConfigureAwait(false);
                if (ScanAge.Elapsed < SnapshotLifetime &&
                    _startupRoots.SequenceEqual(Store.RegisteredGameDirs(settings), StringComparer.OrdinalIgnoreCase))
                    return rows;
            }
            return await Task.Run(() => ReadAll(settings)).ConfigureAwait(false);
        }

        internal static List<Dictionary<string, object>> ReadAll(Settings settings)
        {
            return ReadRoots(settings, Store.RegisteredGameDirs(settings), false);
        }

        private static List<Dictionary<string, object>> ReadRoots(Settings settings, IEnumerable<string> roots, bool writeCache)
        {
            var all = new List<Dictionary<string, object>>();
            foreach (string root in roots)
            {
                try { using (Store.UseGameDir(root)) all.AddRange(ReadCore(settings, writeCache)); }
                catch (Exception ex) { Geode.Core.Log.Warn("读取游戏实例列表失败：" + root + "；" + ex.Message); }
            }
            return all.OrderByDescending(v => Json.Str(v.ContainsKey("releaseTime") ? v["releaseTime"] : null)).ToList();
        }

        internal static void RemoveRootCache(string root)
        {
            try { File.Delete(Path.Combine(Cache.Dir, CacheKeyForRoot(Store.NormalizeMcDir(root)).Replace('/', Path.DirectorySeparatorChar))); } catch { }
        }

        internal static string CacheKeyForRoot(string root)
        {
            return "startup/versions-" + RootToken(root) + ".json";
        }

        private static string RootToken(string root)
        {
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(Path.GetFullPath(root)))).Replace("-", "").Substring(0, 16).ToLowerInvariant();
        }
    }
}
