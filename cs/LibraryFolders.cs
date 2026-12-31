using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace Pel
{
    internal sealed class LibraryFolder
    {
        public string Id = "";
        public string Name = "";
        public string Source = "";

        public Dictionary<string, object> ToJson(int count, IEnumerable<string> order = null)
        {
            return new Dictionary<string, object>
            {
                { "id", Id }, { "name", Name }, { "source", Source }, { "count", count },
                { "versionOrder", (order ?? Enumerable.Empty<string>()).ToArray() },
            };
        }
    }

    /// <summary>游戏库分组及版本物理目录映射。自定义组目录位于 .minecraft/versions/.pel-folders。</summary>
    internal static class LibraryFolders
    {
        private const string DefaultId = "pel";
        private static readonly object Gate = new object();
        private static volatile bool _loaded;
        private static string _original;
        private static readonly List<LibraryFolder> Folders = new List<LibraryFolder>();
        private static readonly Dictionary<string, string> Assignments = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, List<string>> VersionOrders = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        private static string FilePath { get { return Path.Combine(Store.AppDir, "library-folders.json"); } }
        private static string MoveJournalPath { get { return Path.Combine(Store.AppDir, "library-folder-move.json"); } }
        private static string AssignmentKey(string versionId)
        {
            return Path.GetFullPath(Store.McDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + "|" + (versionId ?? "");
        }

        private static string OrderKey(string folderId)
        {
            return Path.GetFullPath(Store.McDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + "|@order|" + (folderId ?? DefaultId);
        }

        private static string StringValue(object value, string fallback)
        {
            if (value == null) return fallback;
            return value as string ?? Convert.ToString(value);
        }

        private static Dictionary<string, object> ParseFolders(string text)
        {
            var data = Geode.Core.Json.AsObject(Geode.Core.Json.Parse(text));
            if (data == null || !(Geode.Core.Json.Get(data, "folders") is List<object> folders) || folders.Count == 0) return null;
            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in folders)
            {
                var item = Geode.Core.Json.AsObject(entry);
                var id = Geode.Core.Json.Get(item, "id") as string;
                if (!IsSafeFolderId(id) || !ids.Add(id)
                    || string.IsNullOrWhiteSpace(Geode.Core.Json.Get(item, "name") as string)) return null;
            }
            if (data.TryGetValue("assignments", out var map) &&
                (!(map is Dictionary<string, object> assignments) || assignments.Values.Any(v => !(v is string)))) return null;
            if (data.TryGetValue("versionOrders", out var order) &&
                (!(order is Dictionary<string, object> orders) || orders.Values.Any(v =>
                    !(v is List<object> list) || list.Any(x => !(x is string))))) return null;
            return data;
        }

        private static void EnsureLoaded()
        {
            if (_loaded) return;
            lock (Gate)
            {
                if (_loaded) return;
                var root = Store.ReadMetadata(FilePath, "游戏库分组", ParseFolders, out _original);
                bool persist = root == null;
                Folders.Clear();
                Assignments.Clear();
                VersionOrders.Clear();
                if (root != null)
                {
                    foreach (var raw in Geode.Core.Json.Arr(root, "folders"))
                    {
                        var item = Geode.Core.Json.AsObject(raw);
                        string id = (string)item["id"];
                        string name = (string)item["name"];
                        Folders.Add(new LibraryFolder
                        {
                            Id = id,
                            Name = name.Trim(),
                            Source = StringValue(item.ContainsKey("source") ? item["source"] : null, ""),
                        });
                    }
                    var assignments = Geode.Core.Json.AsObject(Geode.Core.Json.Get(root, "assignments"));
                    if (assignments != null)
                        foreach (var item in assignments)
                        {
                            string key = item.Key;
                            string folderId = StringValue(item.Value, "");
                            if (!Folders.Any(f => f.Id == folderId)) continue;
                            if (key.IndexOf('|') >= 0) Assignments[key] = folderId;
                            else
                            {
                                // Pre-multi-root settings stored assignments by version ID only.
                                // Preserve them under the legacy default root; new writes are
                                // always root-qualified so equal IDs in other roots stay separate.
                                string legacyRoot = Store.LoadSettings().GameDir;
                                string rootPath = Path.GetFullPath(legacyRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                                Assignments[rootPath + "|" + key] = folderId;
                                persist = true;
                            }
                        }
                    var orders = Geode.Core.Json.AsObject(Geode.Core.Json.Get(root, "versionOrders"));
                    if (orders != null)
                        foreach (var item in orders)
                        {
                            var rawOrder = Geode.Core.Json.AsArray(item.Value);
                            if (rawOrder == null) continue;
                            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                            var order = rawOrder.Select(v => StringValue(v, ""))
                                .Where(IsSafeVersionId).Where(id => seen.Add(id)).ToList();
                            if (item.Key.IndexOf('|') >= 0) VersionOrders[item.Key] = order;
                            else
                            {
                                string legacyRoot = Store.LoadSettings().GameDir;
                                string rootPath = Path.GetFullPath(legacyRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                                VersionOrders[rootPath + "|@order|" + item.Key] = order;
                                persist = true;
                            }
                        }
                }
                if (!Folders.Any(f => f.Id == DefaultId))
                {
                    Folders.Insert(0, new LibraryFolder { Id = DefaultId, Name = "PEL", Source = "pel" });
                    persist = true;
                }
                else
                {
                    var defaults = Folders.First(f => f.Id == DefaultId);
                    if (Folders[0] != defaults || defaults.Name != "PEL" || defaults.Source != "pel") persist = true;
                    defaults.Name = "PEL";
                    defaults.Source = "pel";
                    Folders.Remove(defaults);
                    Folders.Insert(0, defaults);
                }
                _needsStartupPersist = persist;
                _loaded = true;
            }
        }

        private static bool _needsStartupPersist;

        // Loading the folder map for a query is read-only. Recover journals
        // and persist old-format assignments at the explicit startup boundary.
        internal static void PrepareAtStartup(Settings settings)
        {
            EnsureLoaded();
            lock (Gate)
            {
                if (_needsStartupPersist)
                {
                    Persist();
                    _needsStartupPersist = false;
                }
                foreach (string root in Store.RegisteredGameDirs(settings))
                    using (Store.UseResolvedGameDir(root)) RecoverPendingMove();
            }
        }

        private static void RecoverPendingMove()
        {
            if (!File.Exists(MoveJournalPath)) return;
            try
            {
                var journal = Geode.Core.Json.AsObject(Geode.Core.Json.Parse(File.ReadAllText(MoveJournalPath, Encoding.UTF8)));
                if (journal == null) return;
                string versionId = StringValue(journal.ContainsKey("id") ? journal["id"] : null, "");
                string fromId = StringValue(journal.ContainsKey("from") ? journal["from"] : null, DefaultId);
                string toId = StringValue(journal.ContainsKey("to") ? journal["to"] : null, DefaultId);
                string gameRoot = StringValue(journal.ContainsKey("gameRoot") ? journal["gameRoot"] : null, "");
                if (!IsSafeVersionId(versionId) || !Folders.Any(f => f.Id == fromId) || !Folders.Any(f => f.Id == toId)) return;
                if (!string.Equals(Path.GetFullPath(gameRoot).TrimEnd(Path.DirectorySeparatorChar),
                    Path.GetFullPath(Store.McDir).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase)) return;

                var settings = Store.LoadSettings();
                string source = VersionDirectory(settings, versionId, fromId);
                string destination = VersionDirectory(settings, versionId, toId);
                string key = AssignmentKey(versionId);
                if (!Directory.Exists(source) && Directory.Exists(destination))
                {
                    if (toId == DefaultId) Assignments.Remove(key);
                    else Assignments[key] = toId;
                    string sourceOrder = OrderKey(fromId), targetOrder = OrderKey(toId);
                    if (VersionOrders.ContainsKey(sourceOrder))
                    {
                        VersionOrders[sourceOrder].RemoveAll(id => string.Equals(id, versionId, StringComparison.OrdinalIgnoreCase));
                        if (VersionOrders[sourceOrder].Count == 0) VersionOrders.Remove(sourceOrder);
                    }
                    if (!VersionOrders.ContainsKey(targetOrder)) VersionOrders[targetOrder] = new List<string>();
                    if (!VersionOrders[targetOrder].Contains(versionId, StringComparer.OrdinalIgnoreCase)) VersionOrders[targetOrder].Add(versionId);
                    Persist();
                }
                else if (fromId == DefaultId) Assignments.Remove(key);
                else Assignments[key] = fromId;
                File.Delete(MoveJournalPath);
            }
            catch { }
        }

        private static void WriteMoveJournal(string versionId, string fromId, string toId)
        {
            var data = new Dictionary<string, object>
            {
                { "id", versionId }, { "from", fromId }, { "to", toId }, { "gameRoot", Store.McDir },
            };
            File.WriteAllText(MoveJournalPath + ".tmp", Geode.Core.Json.Stringify(data), new UTF8Encoding(false));
            if (File.Exists(MoveJournalPath)) File.Replace(MoveJournalPath + ".tmp", MoveJournalPath, null);
            else File.Move(MoveJournalPath + ".tmp", MoveJournalPath);
        }

        private static bool IsSafeFolderId(string id)
        {
            return !string.IsNullOrWhiteSpace(id) && id.Length <= 80
                && id.All(ch => (ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9') || ch == '-');
        }

        private static bool IsSafeVersionId(string id)
        {
            return !string.IsNullOrWhiteSpace(id) && id != "." && id != ".."
                && string.Equals(Path.GetFileName(id), id, StringComparison.Ordinal)
                && id.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;
        }

        private static void Persist()
        {
            Directory.CreateDirectory(Store.AppDir);
            var root = new Dictionary<string, object>
            {
                // Geode.Core.Json serializes List<object>, not CLR arrays. Keep
                // these as lists or they become the literal string "System.Object[]".
                { "folders", Folders.Select(f => (object)new Dictionary<string, object>
                    { { "id", f.Id }, { "name", f.Name }, { "source", f.Source } }).ToList() },
                { "assignments", Assignments.ToDictionary(kv => kv.Key, kv => (object)kv.Value, StringComparer.OrdinalIgnoreCase) },
                { "versionOrders", VersionOrders.ToDictionary(kv => kv.Key,
                    kv => (object)kv.Value.Select(id => (object)id).ToList(), StringComparer.OrdinalIgnoreCase) },
            };
            string text = Geode.Core.Json.Stringify(root);
            try
            {
                Store.WriteMetadata(FilePath, text, _original);
                _original = text;
            }
            catch
            {
                _loaded = false;
                throw;
            }
        }

        internal static List<LibraryFolder> All()
        {
            EnsureLoaded();
            lock (Gate) return Folders.Select(f => new LibraryFolder { Id = f.Id, Name = f.Name, Source = f.Source }).ToList();
        }

        /// <summary>
        /// The sidebar no longer exposes custom library groups. Move valid legacy
        /// versions back to versions\&lt;id&gt; and fold their saved order into PEL,
        /// keeping unrecognized files and collision cases untouched.
        /// </summary>
        internal static void FlattenHiddenGroups(Settings settings)
        {
            if (settings == null) return;
            EnsureLoaded();
            bool changed = false;
            foreach (string root in Store.RegisteredGameDirs(settings))
            {
                using (Store.UseGameDir(root))
                {
                    lock (Gate)
                    {
                        string versionsRoot = Path.GetFullPath(Store.VersionsDir(settings));
                        string hiddenRoot = Path.Combine(versionsRoot, ".pel-folders");
                        if (Directory.Exists(hiddenRoot)
                            && (File.GetAttributes(hiddenRoot) & FileAttributes.ReparsePoint) == 0)
                        {
                            foreach (string folderPath in Directory.GetDirectories(hiddenRoot))
                            {
                                if ((File.GetAttributes(folderPath) & FileAttributes.ReparsePoint) != 0) continue;
                                foreach (string source in Directory.GetDirectories(folderPath))
                                {
                                    if ((File.GetAttributes(source) & FileAttributes.ReparsePoint) != 0) continue;
                                    string id = Path.GetFileName(source);
                                    if (!IsSafeVersionId(id) || File.Exists(Path.Combine(source, ".installing"))) continue;
                                    string manifest = Path.Combine(source, id + ".json");
                                    if (!File.Exists(manifest)) continue;
                                    try
                                    {
                                        var data = Geode.Core.Json.AsObject(Geode.Core.Json.Parse(File.ReadAllText(manifest, Encoding.UTF8)));
                                        if (data == null || !string.Equals(StringValue(data.ContainsKey("id") ? data["id"] : null, ""), id, StringComparison.OrdinalIgnoreCase)) continue;
                                    }
                                    catch { continue; }
                                    string destination = Path.Combine(versionsRoot, id);
                                    if (Directory.Exists(destination) || File.Exists(destination)) continue;
                                    try
                                    {
                                        Directory.Move(source, destination);
                                        Assignments.Remove(AssignmentKey(id));
                                        changed = true;
                                    }
                                    catch { /* Keep the original group mapping if Windows cannot move this directory. */ }
                                }
                            }
                        }

                        // Preserve the user's old visible ordering when the former
                        // groups collapse into one flat list.
                        string orderPrefix = Path.GetFullPath(Store.McDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + "|@order|";
                        var flattened = new List<string>();
                        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        foreach (var folder in Folders)
                        {
                            List<string> order;
                            if (!VersionOrders.TryGetValue(orderPrefix + folder.Id, out order)) continue;
                            foreach (string id in order)
                            {
                                if (!IsSafeVersionId(id) || !seen.Add(id)) continue;
                                string direct = Path.Combine(versionsRoot, id);
                                string grouped = Path.Combine(hiddenRoot, folder.Id, id);
                                if (Directory.Exists(direct) || Directory.Exists(grouped)) flattened.Add(id);
                            }
                        }
                        foreach (string key in VersionOrders.Keys.Where(key => key.StartsWith(orderPrefix, StringComparison.OrdinalIgnoreCase)).ToArray())
                        {
                            if (key != orderPrefix + DefaultId) changed = true;
                            VersionOrders.Remove(key);
                        }
                        if (flattened.Count > 0) VersionOrders[orderPrefix + DefaultId] = flattened;

                        string assignmentPrefix = Path.GetFullPath(Store.McDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + "|";
                        foreach (string key in Assignments.Keys.Where(key => key.StartsWith(assignmentPrefix, StringComparison.OrdinalIgnoreCase)).ToArray())
                        {
                            string id = key.Substring(assignmentPrefix.Length);
                            if (id.IndexOf('|') >= 0) continue;
                            string assignedFolder;
                            bool stillGrouped = Assignments.TryGetValue(key, out assignedFolder)
                                && Directory.Exists(Path.Combine(hiddenRoot, assignedFolder, id));
                            if (!stillGrouped && Assignments.Remove(key)) changed = true;
                        }

                        // Remove only empty legacy group containers. Any remaining
                        // unknown/colliding payload stays on disk and keeps its mapping.
                        if (Directory.Exists(hiddenRoot))
                        {
                            foreach (string folderPath in Directory.GetDirectories(hiddenRoot))
                            {
                                try { if (Directory.GetFileSystemEntries(folderPath).Length == 0) Directory.Delete(folderPath, false); } catch { }
                            }
                            try { if (Directory.GetFileSystemEntries(hiddenRoot).Length == 0) Directory.Delete(hiddenRoot, false); } catch { }
                        }
                    }
                }
            }

            lock (Gate)
            {
                var keep = new HashSet<string>(Assignments.Values, StringComparer.OrdinalIgnoreCase);
                foreach (string root in Store.RegisteredGameDirs(settings))
                {
                    using (Store.UseGameDir(root))
                    {
                        string versionsRoot = Store.VersionsDir(settings);
                        foreach (var folder in Folders.Where(f => f.Id != DefaultId).ToArray())
                        {
                            string path = FolderRoot(settings, folder.Id);
                            if (Directory.Exists(path) && Directory.GetFileSystemEntries(path).Length > 0) keep.Add(folder.Id);
                        }
                    }
                }
                if (Folders.RemoveAll(folder => folder.Id != DefaultId && !keep.Contains(folder.Id)) > 0) changed = true;
                if (changed) Persist();
            }
        }

        internal static string FolderId(string versionId)
        {
            EnsureLoaded();
            lock (Gate)
            {
                string id;
                return Assignments.TryGetValue(AssignmentKey(versionId), out id) && Folders.Any(f => f.Id == id) ? id : DefaultId;
            }
        }

        internal static string FolderRoot(Settings settings, string folderId)
        {
            EnsureLoaded();
            lock (Gate)
            {
                if (string.IsNullOrEmpty(folderId) || folderId == DefaultId || !Folders.Any(f => f.Id == folderId))
                    return Store.VersionsDir(settings);
                string root = Path.GetFullPath(Path.Combine(Store.VersionsDir(settings), ".pel-folders", folderId));
                string safeRoot = Path.GetFullPath(Path.Combine(Store.VersionsDir(settings), ".pel-folders"));
                if (!root.StartsWith(safeRoot.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("游戏文件夹路径无效");
                if (Directory.Exists(safeRoot) && (File.GetAttributes(safeRoot) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("游戏文件夹容器不能是重解析目录");
                if (Directory.Exists(root) && (File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("游戏文件夹不能是重解析目录");
                return root;
            }
        }

        internal static string VersionDirectory(Settings settings, string versionId)
        {
            if (!IsSafeVersionId(versionId)) throw new IOException("版本目录名称无效");
            return VersionDirectory(settings, versionId, FolderId(versionId));
        }

        internal static string VersionDirectory(Settings settings, string versionId, string folderId)
        {
            if (!IsSafeVersionId(versionId)) throw new IOException("版本目录名称无效");
            string root = FolderRoot(settings, folderId);
            return Path.GetFullPath(Path.Combine(root, versionId));
        }

        internal static List<string> VersionDirectories(Settings settings)
        {
            EnsureLoaded();
            var output = new List<string>();
            string root = Store.VersionsDir(settings);
            if (Directory.Exists(root))
                foreach (string path in Directory.GetDirectories(root))
                    if (!string.Equals(Path.GetFileName(path), ".pel-folders", StringComparison.OrdinalIgnoreCase)
                        && (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0) output.Add(path);
            foreach (var folder in All())
            {
                if (folder.Id == DefaultId) continue;
                try
                {
                    string folderRoot = FolderRoot(settings, folder.Id);
                    if (Directory.Exists(folderRoot))
                        output.AddRange(Directory.GetDirectories(folderRoot).Where(path => (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0));
                }
                catch { }
            }
            return output;
        }

        internal static object[] ToJson(IEnumerable<Dictionary<string, object>> installed)
        {
            EnsureLoaded();
            var counts = (installed ?? Enumerable.Empty<Dictionary<string, object>>())
                .GroupBy(v => StringValue(v.ContainsKey("folderId") ? v["folderId"] : null, DefaultId), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
            lock (Gate) return Folders.Select(f =>
            {
                var item = f.ToJson(counts.ContainsKey(f.Id) ? counts[f.Id] : 0, null);
                var orders = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                foreach (string root in Store.RegisteredGameDirs())
                {
                    using (Store.UseGameDir(root))
                    {
                        List<string> order;
                        if (VersionOrders.TryGetValue(OrderKey(f.Id), out order)) orders[root] = order.ToArray();
                    }
                }
                item["versionOrderByRoot"] = orders;
                return (object)item;
            }).ToArray();
        }

        private static string FolderIdUnsafe(string versionId)
        {
            string id;
            return Assignments.TryGetValue(AssignmentKey(versionId), out id) && Folders.Any(f => f.Id == id) ? id : DefaultId;
        }

        private static List<string> NormalizeOrder(IEnumerable<string> values, string versionId)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var output = new List<string>();
            foreach (var value in values ?? Enumerable.Empty<string>())
            {
                string id = (value ?? "").Trim();
                if (IsSafeVersionId(id) && seen.Add(id)) output.Add(id);
                if (output.Count > 10000) throw new InvalidOperationException("文件夹中的版本数量超出排序上限");
            }
            if (!string.IsNullOrEmpty(versionId) && seen.Add(versionId)) output.Add(versionId);
            return output;
        }

        private static void SetOrderUnsafe(string folderId, IEnumerable<string> order)
        {
            string key = OrderKey(folderId);
            var list = (order ?? Enumerable.Empty<string>()).ToList();
            if (list.Count == 0) VersionOrders.Remove(key);
            else VersionOrders[key] = list;
        }

        internal static object Move(string versionId, string targetFolderId, IEnumerable<string> requestedOrder)
        {
            var settings = Store.LoadSettings();
            EnsureLoaded();
            if (!IsSafeVersionId(versionId)) throw new InvalidOperationException("版本名称无效");

            lock (Gate)
            {
                var target = Folders.FirstOrDefault(f => f.Id == targetFolderId);
                if (target == null) throw new InvalidOperationException("目标文件夹不存在");
                string key = AssignmentKey(versionId);
                string currentId = FolderIdUnsafe(versionId);
                string source = VersionDirectory(settings, versionId, currentId);
                if (!Directory.Exists(source)) throw new DirectoryNotFoundException("找不到版本目录：" + source);
                if ((File.GetAttributes(source) & FileAttributes.ReparsePoint) != 0) throw new IOException("版本目录是重解析目录，已停止移动以避免搬动外部数据");
                if (File.Exists(Path.Combine(source, ".installing"))) throw new InvalidOperationException("版本正在安装或修复，请完成后再移动");

                List<string> targetOrder;
                if (requestedOrder == null)
                {
                    targetOrder = VersionOrders.ContainsKey(OrderKey(target.Id))
                        ? new List<string>(VersionOrders[OrderKey(target.Id)]) : new List<string>();
                    targetOrder.RemoveAll(id => string.Equals(id, versionId, StringComparison.OrdinalIgnoreCase));
                    if (currentId != target.Id || !targetOrder.Contains(versionId, StringComparer.OrdinalIgnoreCase)) targetOrder.Add(versionId);
                }
                else targetOrder = NormalizeOrder(requestedOrder, versionId);

                foreach (string orderedId in targetOrder)
                {
                    if (string.Equals(orderedId, versionId, StringComparison.OrdinalIgnoreCase)) continue;
                    if (FolderIdUnsafe(orderedId) != target.Id)
                        throw new InvalidOperationException("排序列表中包含其他文件夹的版本，请刷新游戏列表后重试");
                    string orderedPath = VersionDirectory(settings, orderedId, target.Id);
                    if (!Directory.Exists(orderedPath)) throw new InvalidOperationException("排序列表中有已不存在的版本，请刷新游戏列表后重试");
                }

                if (currentId == target.Id)
                {
                    if (requestedOrder == null) return new Dictionary<string, object> { { "ok", true }, { "unchanged", true } };
                    string currentPath = VersionDirectory(settings, versionId, currentId);
                    if (File.Exists(Path.Combine(currentPath, ".installing"))) throw new InvalidOperationException("版本正在安装或修复，请稍后再调整顺序");
                    var previous = VersionOrders.ContainsKey(OrderKey(target.Id)) ? VersionOrders[OrderKey(target.Id)] : null;
                    if (previous != null && previous.SequenceEqual(targetOrder, StringComparer.OrdinalIgnoreCase))
                        return new Dictionary<string, object> { { "ok", true }, { "unchanged", true } };
                    SetOrderUnsafe(target.Id, targetOrder);
                    Persist();
                    return new Dictionary<string, object> { { "ok", true }, { "id", versionId }, { "folderId", target.Id }, { "reordered", true } };
                }

                if (Tasks.Busy) throw new InvalidOperationException("当前有下载或安装任务，完成后再移动版本");
                if (Launcher.IsRunning(versionId)) throw new InvalidOperationException("游戏正在运行，关闭游戏后再移动");

                string destination = VersionDirectory(settings, versionId, target.Id);
                if (Directory.Exists(destination) || File.Exists(destination)) throw new InvalidOperationException("目标文件夹中已经存在同名版本");
                string destinationRoot = FolderRoot(settings, target.Id);
                Directory.CreateDirectory(destinationRoot);
                string sourceOrderKey = OrderKey(currentId), targetOrderKey = OrderKey(target.Id);
                List<string> previousSourceOrder = VersionOrders.ContainsKey(sourceOrderKey) ? new List<string>(VersionOrders[sourceOrderKey]) : null;
                List<string> previousTargetOrder = VersionOrders.ContainsKey(targetOrderKey) ? new List<string>(VersionOrders[targetOrderKey]) : null;
                WriteMoveJournal(versionId, currentId, target.Id);
                try
                {
                    Directory.Move(source, destination);
                    Assignments[key] = target.Id;
                    if (VersionOrders.ContainsKey(sourceOrderKey))
                    {
                        VersionOrders[sourceOrderKey].RemoveAll(id => string.Equals(id, versionId, StringComparison.OrdinalIgnoreCase));
                        if (VersionOrders[sourceOrderKey].Count == 0) VersionOrders.Remove(sourceOrderKey);
                    }
                    SetOrderUnsafe(target.Id, targetOrder);
                    Persist();
                    if (File.Exists(MoveJournalPath)) File.Delete(MoveJournalPath);
                }
                catch
                {
                    Assignments.Remove(key);
                    if (currentId != DefaultId) Assignments[key] = currentId;
                    if (previousSourceOrder == null) VersionOrders.Remove(sourceOrderKey); else VersionOrders[sourceOrderKey] = previousSourceOrder;
                    if (previousTargetOrder == null) VersionOrders.Remove(targetOrderKey); else VersionOrders[targetOrderKey] = previousTargetOrder;
                    try
                    {
                        if (!Directory.Exists(source) && Directory.Exists(destination)) Directory.Move(destination, source);
                        if (Directory.Exists(source) && File.Exists(MoveJournalPath)) File.Delete(MoveJournalPath);
                    }
                    catch { }
                    throw;
                }
                return new Dictionary<string, object> { { "ok", true }, { "id", versionId }, { "folderId", target.Id }, { "path", destination } };
            }
        }

        internal static void RenameVersion(string oldId, string newId)
        {
            EnsureLoaded();
            lock (Gate)
            {
                string oldKey = AssignmentKey(oldId);
                string folderId = FolderIdUnsafe(oldId);
                bool changed = false;
                if (Assignments.ContainsKey(oldKey))
                {
                    Assignments.Remove(oldKey);
                    Assignments[AssignmentKey(newId)] = folderId;
                    changed = true;
                }
                string orderKey = OrderKey(folderId);
                if (VersionOrders.ContainsKey(orderKey))
                    for (int i = 0; i < VersionOrders[orderKey].Count; i++)
                        if (string.Equals(VersionOrders[orderKey][i], oldId, StringComparison.OrdinalIgnoreCase))
                        { VersionOrders[orderKey][i] = newId; changed = true; }
                if (changed) Persist();
            }
        }

        internal static void RemoveVersion(string versionId)
        {
            EnsureLoaded();
            lock (Gate)
            {
                bool changed = Assignments.Remove(AssignmentKey(versionId));
                string prefix = Path.GetFullPath(Store.McDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + "|@order|";
                foreach (var entry in VersionOrders.Where(kv => kv.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToArray())
                {
                    if (entry.Value.RemoveAll(id => string.Equals(id, versionId, StringComparison.OrdinalIgnoreCase)) > 0)
                    {
                        if (entry.Value.Count == 0) VersionOrders.Remove(entry.Key);
                        changed = true;
                    }
                }
                if (changed) Persist();
            }
        }

        internal static void RemoveRoot(string gameDir)
        {
            EnsureLoaded();
            string prefix = Path.GetFullPath(gameDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + "|";
            lock (Gate)
            {
                foreach (string key in Assignments.Keys.Where(key => key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToArray())
                    Assignments.Remove(key);
                foreach (string key in VersionOrders.Keys.Where(key => key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToArray())
                    VersionOrders.Remove(key);
                Persist();
            }
        }

        internal static void MoveVersionRoot(string versionId, string sourceRoot, string targetRoot)
        {
            EnsureLoaded();
            string source = Path.GetFullPath(sourceRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string target = Path.GetFullPath(targetRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            lock (Gate)
            {
                var oldAssignments = new Dictionary<string, string>(Assignments, StringComparer.OrdinalIgnoreCase);
                var oldOrders = VersionOrders.ToDictionary(pair => pair.Key, pair => new List<string>(pair.Value), StringComparer.OrdinalIgnoreCase);
                try
                {
                    Assignments.Remove(source + "|" + versionId);
                    Assignments.Remove(target + "|" + versionId);
                    string sourcePrefix = source + "|@order|";
                    foreach (var pair in VersionOrders.Where(pair => pair.Key.StartsWith(sourcePrefix, StringComparison.OrdinalIgnoreCase)).ToArray())
                    {
                        pair.Value.RemoveAll(id => string.Equals(id, versionId, StringComparison.OrdinalIgnoreCase));
                        if (pair.Value.Count == 0) VersionOrders.Remove(pair.Key);
                    }
                    string targetOrderKey = target + "|@order|" + DefaultId;
                    if (!VersionOrders.ContainsKey(targetOrderKey)) VersionOrders[targetOrderKey] = new List<string>();
                    if (!VersionOrders[targetOrderKey].Contains(versionId, StringComparer.OrdinalIgnoreCase))
                        VersionOrders[targetOrderKey].Add(versionId);
                    Persist();
                }
                catch
                {
                    Assignments.Clear();
                    foreach (var pair in oldAssignments) Assignments[pair.Key] = pair.Value;
                    VersionOrders.Clear();
                    foreach (var pair in oldOrders) VersionOrders[pair.Key] = pair.Value;
                    throw;
                }
            }
        }
    }
}
