using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Pel
{
    /// <summary>一个已创建的实例（同一 MC 版本可以有很多个）</summary>
    internal sealed class InstanceRecord
    {
        public string Id = "";
        public string GameDir = "";
        public string ModpackIconUrl = "";
        public string Name = "";
        public string Mc = "";
        public string Loader = "vanilla";      // vanilla | fabric | forge | neoforge | optifine
        public string LoaderVersion = "";
        public bool Optifine;
        public string OptifineVersion = "";
        public bool Optifabric;
        public string OptifabricVersion = "";
        public bool LiteLoader;
        public string LiteLoaderVersion = "";
        public int MemoryMb;
        public string JavaPath = "";
        public long CreatedAt;
        public List<ModRecord> Mods = new List<ModRecord>();

        // Only clones of this live instance share the marker. Reusing its ID later
        // must never redirect a retired launch alias to an unrelated installation.
        private readonly object identity = new object();
        internal bool SameIdentity(InstanceRecord other) => other != null && ReferenceEquals(identity, other.identity);

        internal InstanceRecord Clone()
        {
            var copy = (InstanceRecord)MemberwiseClone();
            copy.Mods = Mods.Select(mod => mod.Clone()).ToList();
            return copy;
        }

        public Dictionary<string, object> ToJson()
        {
            return new Dictionary<string, object>
            {
                { "id", Id }, { "gameDir", string.IsNullOrWhiteSpace(GameDir) ? Store.McDir : GameDir }, { "name", Name }, { "mc", Mc },
                { "modpackIconUrl", ModpackIconUrl },
                { "loader", Loader }, { "loaderVersion", LoaderVersion },
                { "optifine", Optifine }, { "optifineVersion", OptifineVersion },
                { "optifabric", Optifabric }, { "optifabricVersion", OptifabricVersion },
                { "liteloader", LiteLoader }, { "liteloaderVersion", LiteLoaderVersion },
                { "javaPath", JavaPath }, { "memoryMb", MemoryMb }, { "createdAt", CreatedAt },
                { "mods", Mods.Select(m => (object)m.ToJson()).ToList() },
            };
        }
    }

    internal sealed class ModRecord
    {
        public string ProjectId = "";
        public string VersionId = "";
        public string Name = "";
        public string FileName = "";
        public string Sha1 = "";
        public long Size;
        internal ModRecord Clone() => (ModRecord)MemberwiseClone();

        public Dictionary<string, object> ToJson()
        {
            return new Dictionary<string, object>
            {
                { "projectId", ProjectId }, { "versionId", VersionId }, { "name", Name },
                { "fileName", FileName }, { "sha1", Sha1 }, { "size", Size },
            };
        }
    }

    /// <summary>实例元数据按 .minecraft 根目录分区保存，路径在默认目录变化时保持稳定。</summary>
    internal static class Instances
    {
        private static readonly object CacheGate = new object();
        private sealed class Snapshot
        {
            internal List<InstanceRecord> Records;
            internal string Original;
        }
        private static readonly Dictionary<string, Snapshot> CacheByFile = new Dictionary<string, Snapshot>(StringComparer.OrdinalIgnoreCase);

        private static string FilePath
        {
            get
            {
                string root = Path.GetFullPath(Store.McDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                using (var sha = System.Security.Cryptography.SHA256.Create())
                {
                    string hash = BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(root))).Replace("-", "").Substring(0, 16).ToLowerInvariant();
                    return Path.Combine(Store.AppDir, "instances-" + hash + ".json");
                }
            }
        }

        private static string LegacyFilePath { get { return Path.Combine(Store.AppDir, "instances.json"); } }

        private static string ReadPath(string metadataPath)
        {
            if (File.Exists(metadataPath) || File.Exists(metadataPath + ".bak") ||
                !File.Exists(LegacyFilePath)) return metadataPath;
            try
            {
                string current = Path.GetFullPath(Store.McDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string legacyRoot = Path.GetFullPath(Store.LoadSettings().GameDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (string.Equals(current, legacyRoot, StringComparison.OrdinalIgnoreCase) && File.Exists(LegacyFilePath))
                    return LegacyFilePath;
            }
            catch { }
            return metadataPath;
        }

        internal static string MetadataPath { get { return FilePath; } }

        public static List<InstanceRecord> Load()
        {
            lock (CacheGate) return ReadSnapshot(FilePath).Records.Select(record => record.Clone()).ToList();
        }

        // Caller holds CacheGate. Parsing failures never enter the cache as an empty list.
        private static Snapshot ReadSnapshot(string filePath)
        {
            if (CacheByFile.TryGetValue(filePath, out var snapshot)) return snapshot;
            string path = ReadPath(filePath);
            var records = Store.ReadMetadata(path, "实例清单", ParseInstances, out var original);
            snapshot = new Snapshot
            {
                Records = records ?? new List<InstanceRecord>(),
                Original = path == filePath ? original : null
            };
            if (records != null) CacheByFile[filePath] = snapshot;
            return snapshot;
        }

        private static List<InstanceRecord> ParseInstances(string text)
        {
            if (!(Json.Parse(text) is object[] arr)) return null;
            var list = new List<InstanceRecord>();
            foreach (var raw in arr)
            {
                var o = Json.Obj(raw);
                if (o == null || string.IsNullOrWhiteSpace(Json.Pick(o, "id") as string)) return null;
                if (o.TryGetValue("mods", out var mods) && mods != null && !(mods is object[])) return null;
                var rec = new InstanceRecord
                {
                    Id = Json.Str(o.ContainsKey("id") ? o["id"] : null),
                    // The metadata file is rooted to this .minecraft directory. Treat that
                    // location as authoritative so copied/legacy records cannot bind to a
                    // different registered root merely because they contain a stale path.
                    GameDir = Store.McDir,
                    ModpackIconUrl = Json.Str(Json.Pick(o, "modpackIconUrl"), ""),
                    Name = Json.Str(o.ContainsKey("name") ? o["name"] : null),
                    Mc = Json.Str(o.ContainsKey("mc") ? o["mc"] : null),
                    Loader = Json.Str(o.ContainsKey("loader") ? o["loader"] : null, "vanilla"),
                    LoaderVersion = Json.Str(o.ContainsKey("loaderVersion") ? o["loaderVersion"] : null),
                    Optifine = Json.Bool(o.ContainsKey("optifine") ? o["optifine"] : null),
                    OptifineVersion = Json.Str(o.ContainsKey("optifineVersion") ? o["optifineVersion"] : null),
                    Optifabric = Json.Bool(o.ContainsKey("optifabric") ? o["optifabric"] : null),
                    OptifabricVersion = Json.Str(o.ContainsKey("optifabricVersion") ? o["optifabricVersion"] : null),
                    LiteLoader = Json.Bool(o.ContainsKey("liteloader") ? o["liteloader"] : null),
                    LiteLoaderVersion = Json.Str(o.ContainsKey("liteloaderVersion") ? o["liteloaderVersion"] : null),
                    JavaPath = Json.Str(o.ContainsKey("javaPath") ? o["javaPath"] : null),
                    MemoryMb = (int)Json.Long(o.ContainsKey("memoryMb") ? o["memoryMb"] : null, 0),
                    CreatedAt = Json.Long(o.ContainsKey("createdAt") ? o["createdAt"] : null),
                };
                foreach (var m in Json.Arr(o.ContainsKey("mods") ? o["mods"] : null))
                {
                    var mo = Json.Obj(m);
                    if (mo == null) return null;
                    rec.Mods.Add(new ModRecord
                    {
                        ProjectId = Json.Str(mo.ContainsKey("projectId") ? mo["projectId"] : null),
                        VersionId = Json.Str(mo.ContainsKey("versionId") ? mo["versionId"] : null),
                        Name = Json.Str(mo.ContainsKey("name") ? mo["name"] : null),
                        FileName = Json.Str(mo.ContainsKey("fileName") ? mo["fileName"] : null),
                        Sha1 = Json.Str(mo.ContainsKey("sha1") ? mo["sha1"] : null),
                        Size = Json.Long(mo.ContainsKey("size") ? mo["size"] : null),
                    });
                }
                list.Add(rec);
            }
            return list;
        }

        // Keep the read, change and write together. A lease protects the selected
        // version, not other versions that share this metadata file. Null skips a write.
        internal static bool Update(Func<List<InstanceRecord>, List<InstanceRecord>> change)
        {
            lock (CacheGate)
            {
                var next = change(Load());
                if (next == null) return false;
                SaveLocked(next);
                return true;
            }
        }

        private static void SaveRenamed(InstanceRecord previous, InstanceRecord renamed)
        {
            Update(current =>
            {
                int index = current.FindIndex(r => string.Equals(r.Id, previous.Id, StringComparison.OrdinalIgnoreCase));
                if (index < 0 || Json.Stringify(current[index].ToJson()) != Json.Stringify(previous.ToJson())
                    || current.Any(r => string.Equals(r.Id, renamed.Id, StringComparison.OrdinalIgnoreCase)))
                    throw new IOException("重命名期间实例登记已变化，请刷新后重试。");
                current[index] = renamed;
                return current;
            });
        }

        private static void SaveLocked(List<InstanceRecord> list)
        {
            string filePath = FilePath;
            var snapshot = ReadSnapshot(filePath);
            Directory.CreateDirectory(Store.AppDir);
            var records = list.Select(r => r.Clone()).ToList();
            if (records.Any(r => string.IsNullOrWhiteSpace(r.Id))) throw new InvalidDataException("实例 ID 不能为空");
            foreach (var record in records) record.GameDir = Store.McDir;
            string text = Json.Stringify(records.Select(r => (object)r.ToJson()).ToList());
            try { Store.WriteMetadata(filePath, text, snapshot.Original); }
            catch { CacheByFile.Remove(filePath); throw; }
            CacheByFile[filePath] = new Snapshot { Records = records, Original = text };
            try
            {
                string primary = Path.GetFullPath(Store.LoadSettings().GameDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string current = Path.GetFullPath(Store.McDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (string.Equals(primary, current, StringComparison.OrdinalIgnoreCase) && File.Exists(LegacyFilePath)) File.Delete(LegacyFilePath);
            }
            catch { }
        }

        public static List<InstanceRecord> LoadAll()
        {
            var all = new List<InstanceRecord>();
            foreach (string root in Store.RegisteredGameDirs())
                using (Store.UseGameDir(root)) all.AddRange(Load());
            return all;
        }

        public static void RemoveRoot(string root)
        {
            string full = Store.NormalizeMcDir(root);
            using (Store.UseGameDir(full))
            {
                string filePath = FilePath;
                lock (CacheGate)
                {
                    CacheByFile.Remove(filePath);
                    CacheByFile.Remove(LegacyFilePath);
                    try { File.Delete(filePath + ".bak"); File.Delete(filePath); } catch { }
                }
                try
                {
                    string defaultRoot = Path.GetFullPath(Store.LoadSettings().GameDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    if (string.Equals(full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), defaultRoot, StringComparison.OrdinalIgnoreCase)
                        && File.Exists(LegacyFilePath)) File.Delete(LegacyFilePath);
                }
                catch { }
            }
            LibraryFolders.RemoveRoot(full);
            StartupVersions.RemoveRootCache(full);
            InstallationRecovery.RemoveRootCache(full);
        }

        public static InstanceRecord Find(string id)
        {
            lock (CacheGate) return ReadSnapshot(FilePath).Records.FirstOrDefault(r => string.Equals(r.Id, id, StringComparison.OrdinalIgnoreCase))?.Clone();
        }

        /// <summary>实例的游戏目录（存档 / 模组 / 配置都在这里，和别的实例隔离）</summary>
        public static string DirOf(string id)
        {
            var rec = Find(id);
            if (rec == null) return null;
            var versionDir = Store.VersionDir(Store.LoadSettings(), rec.Id);
            return versionDir;
        }

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, InstanceRecord> MigratedIds =
            new System.Collections.Concurrent.ConcurrentDictionary<string, InstanceRecord>(StringComparer.OrdinalIgnoreCase);
        private static string RootedId(string id) => Path.GetFullPath(Store.McDir).TrimEnd(Path.DirectorySeparatorChar) + "|" + id;

        internal static void MigrateAtStartup(Settings settings)
        {
            foreach (string root in Store.RegisteredGameDirs(settings))
            using (Store.UseResolvedGameDir(root))
            {
                // Read paths still accept the legacy file. Only this explicit
                // maintenance step copies it to the root-qualified location.
                string destination = FilePath;
                string legacy = ReadPath(destination);
                if (!string.Equals(legacy, destination, StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        lock (CacheGate)
                        {
                            Store.ReadMetadata(legacy, "旧实例清单", ParseInstances, out _);
                            File.Copy(legacy, destination, false);
                            CacheByFile.Remove(destination);
                        }
                    }
                    catch (Exception ex) { Geode.Core.Log.Warn("旧实例元数据迁移失败：" + ex.Message); }
                }
                AlignVersionFolderNames(Store.LoadSettings());
            }
        }

        private static string ResolveLaunchId(Settings settings, string requested)
        {
            if (string.IsNullOrWhiteSpace(requested) || requested == "." || requested == ".." ||
                requested.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                requested.EndsWith(".", StringComparison.Ordinal) || requested.EndsWith(" ", StringComparison.Ordinal))
                return requested;
            // A new installation may reuse either name. Only follow the alias
            // while its original instance object still owns the new identity.
            if (!MigratedIds.TryGetValue(RootedId(requested), out var migrated)
                || Directory.Exists(Store.VersionDir(settings, requested))) return requested;
            lock (CacheGate)
                return ReadSnapshot(FilePath).Records.FirstOrDefault(migrated.SameIdentity)?.Id ?? requested;
        }

        internal static bool TryAcquireLaunchOperation(Settings settings, string requested,
            out string id, out IDisposable lease, out string reason)
        {
            id = ResolveLaunchId(settings, requested);
            if (!VersionDeletionService.TryAcquireOperation(Store.McDir, id, out lease, out reason)) return false;

            // If migration finished between lookup and acquisition, don't
            // run on the retired ID. A move cannot start while either ID is leased.
            string latest = ResolveLaunchId(settings, requested);
            if (string.Equals(latest, id, StringComparison.OrdinalIgnoreCase)) return true;
            lease.Dispose();
            id = latest;
            return VersionDeletionService.TryAcquireOperation(Store.McDir, id, out lease, out reason);
        }

        /// <summary>Align old random instance IDs/folders to the PCL2-style visible instance name.</summary>
        public static void AlignVersionFolderNames(Settings settings)
        {
            var list = Load();
            foreach (var rec in list)
            {
                var previousId = rec.Id;
                var desired = (rec.Name ?? "").Trim();
                if (string.IsNullOrEmpty(desired) || string.Equals(desired, rec.Id, StringComparison.OrdinalIgnoreCase)) continue;
                if (desired.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || desired.EndsWith(".", StringComparison.Ordinal)
                    || desired.EndsWith(" ", StringComparison.Ordinal)) continue;
                if (!VersionDeletionService.TryReserveIdentityChange(Store.McDir, previousId, desired, out var reserved, out _)) continue;
                using var reservation = reserved;
                if (!string.Equals(rec.Id, previousId, StringComparison.OrdinalIgnoreCase) ||
                    Launcher.IsRunning(previousId) || Launcher.IsRunning(desired)) continue;
                if (list.Any(other => other != rec && string.Equals(other.Id, desired, StringComparison.OrdinalIgnoreCase))) continue;

                var source = Store.VersionDir(settings, rec.Id);
                var folderId = LibraryFolders.FolderId(rec.Id);
                var destination = LibraryFolders.VersionDirectory(settings, desired, folderId);
                if (!Directory.Exists(source) || Directory.Exists(destination)
                    || File.Exists(Path.Combine(source, ".installing"))) continue;

                var oldJson = Path.Combine(source, rec.Id + ".json");
                if (!File.Exists(oldJson)) continue;
                var jsonText = File.ReadAllText(oldJson, Encoding.UTF8);
                try
                {
                    Directory.Move(source, destination);
                    var movedJson = Path.Combine(destination, rec.Id + ".json");
                    var movedJar = Path.Combine(destination, rec.Id + ".jar");
                    var newJson = Path.Combine(destination, desired + ".json");
                    var newJar = Path.Combine(destination, desired + ".jar");
                    File.Move(movedJson, newJson);
                    if (File.Exists(movedJar)) File.Move(movedJar, newJar);
                    var data = Json.Obj(Json.Parse(File.ReadAllText(newJson, Encoding.UTF8)));
                    data["id"] = desired;
                    File.WriteAllText(newJson, Json.Stringify(data), new UTF8Encoding(false));

                    var previous = rec.Clone();
                    rec.Id = desired;
                    LibraryFolders.RenameVersion(previousId, desired);
                    SaveRenamed(previous, rec);
                    if (settings.IndieOverride.ContainsKey(previousId))
                    {
                        var value = settings.IndieOverride[previousId];
                        settings.IndieOverride.Remove(previousId);
                        settings.IndieOverride[desired] = value;
                    }
                    if (string.Equals(settings.LastVersion, previousId, StringComparison.OrdinalIgnoreCase))
                        settings.LastVersion = desired;
                }
                catch
                {
                    // Roll back a partially renamed version folder; never discard user files.
                    try
                    {
                        if (!string.Equals(rec.Id, previousId, StringComparison.OrdinalIgnoreCase))
                        {
                            LibraryFolders.RenameVersion(rec.Id, previousId);
                            rec.Id = previousId;
                        }
                        if (Directory.Exists(destination))
                        {
                            var movedJson = Path.Combine(destination, rec.Id + ".json");
                            var newJson = Path.Combine(destination, desired + ".json");
                            if (File.Exists(newJson))
                            {
                                File.WriteAllText(newJson, jsonText, new UTF8Encoding(false));
                                if (!File.Exists(movedJson)) File.Move(newJson, movedJson);
                            }
                            var movedJar = Path.Combine(destination, rec.Id + ".jar");
                            var newJar = Path.Combine(destination, desired + ".jar");
                            if (File.Exists(newJar) && !File.Exists(movedJar)) File.Move(newJar, movedJar);
                            if (!Directory.Exists(source)) Directory.Move(destination, source);
                        }
                    }
                    catch { }
                    continue;
                }
                Store.SaveSettings(settings);
                MigratedIds[RootedId(previousId)] = rec;
            }
        }

        public static void Add(InstanceRecord rec)
        {
            if (string.IsNullOrWhiteSpace(rec.GameDir)) rec.GameDir = Store.McDir;
            lock (CacheGate)
            {
                var list = new List<InstanceRecord>(ReadSnapshot(FilePath).Records);
                list.RemoveAll(r => string.Equals(r.Id, rec.Id, StringComparison.OrdinalIgnoreCase));
                list.Add(rec);
                SaveLocked(list);
            }
        }

        internal static void RemoveRecord(string id)
        {
            lock (CacheGate)
            {
                var list = new List<InstanceRecord>(ReadSnapshot(FilePath).Records);
                if (list.RemoveAll(r => string.Equals(r.Id, id, StringComparison.OrdinalIgnoreCase)) > 0)
                    SaveLocked(list);
            }
        }

        public static void Remove(string id)
        {
            RemoveRecord(id);
            LibraryFolders.RemoveVersion(id);
        }

        public static string Rename(Settings settings, string id, string requestedName)
        {
            if (settings == null) throw new InvalidOperationException("无法读取启动器设置");
            if (string.IsNullOrWhiteSpace(id)) throw new InvalidOperationException("缺少实例 ID");
            var list = Load();
            var record = list.FirstOrDefault(r => string.Equals(r.Id, id, StringComparison.OrdinalIgnoreCase));
            if (record == null) throw new InvalidOperationException("只能重命名由启动器管理的游戏实例");

            string name = (requestedName ?? "").Trim();
            VersionLifecycle.RequireInstanceName(name);
            if (string.Equals(name, record.Id, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("新名称与当前实例名称相同");

            if (list.Any(r => !string.Equals(r.Id, record.Id, StringComparison.OrdinalIgnoreCase)
                && (string.Equals(r.Id, name, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(r.Name, name, StringComparison.OrdinalIgnoreCase))))
                throw new InvalidOperationException("不可与现有游戏实例重名");
            if (settings.IndieOverride.Keys.Any(k => string.Equals(k, name, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(k, record.Id, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("目标名称仍被旧版本隔离设置占用，请先刷新游戏库后重试");

            if (!VersionDeletionService.TryReserveIdentityChange(Store.McDir, id, name, out var reserved, out var reason))
                throw new InvalidOperationException(reason);
            using var reservation = reserved;

            string folderId = LibraryFolders.FolderId(record.Id);
            string source = VersionLifecycle.CheckedDirectory(settings, record.Id, folderId);
            string destination = VersionLifecycle.CheckedDirectory(settings, name, folderId);
            VersionLifecycle.RequireInstanceDirectory(destination, name);
            if (!Directory.Exists(source)) throw new DirectoryNotFoundException("找不到当前实例目录：" + source);
            if (Directory.Exists(destination) || File.Exists(destination))
                throw new InvalidOperationException("目标名称已被游戏库中的版本或目录占用");
            if (File.Exists(Path.Combine(source, ".installing")))
                throw new InvalidOperationException("实例正在安装或修复，完成后再重命名");
            if (Launcher.IsRunning(record.Id))
                throw new InvalidOperationException("游戏正在运行，关闭游戏后再重命名");

            var versions = VersionLifecycle.ReadAll(settings);
            foreach (var version in versions)
            {
                if (!string.Equals(version.Key, record.Id, StringComparison.OrdinalIgnoreCase)
                    && VersionLifecycle.HasReference(version.Value, record.Id))
                    throw new InvalidOperationException("版本「" + version.Key + "」引用了此实例，暂时不能重命名");
            }

            string oldJson = Path.Combine(source, record.Id + ".json");
            string oldJar = Path.Combine(source, record.Id + ".jar");
            if (!File.Exists(oldJson)) throw new FileNotFoundException("实例缺少版本配置文件，不能安全重命名", oldJson);
            var metadata = Json.Obj(Json.Parse(File.ReadAllText(oldJson, Encoding.UTF8)));
            if (metadata == null || !string.Equals(Json.Str(metadata.ContainsKey("id") ? metadata["id"] : null), record.Id, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("版本配置中的 ID 与实例记录不一致，已停止重命名以保护启动配置");

            string newJson = Path.Combine(destination, name + ".json");
            string newJar = Path.Combine(destination, name + ".jar");
            string tempLeaf = ".pel-" + Guid.NewGuid().ToString("N") + ".tmp";
            string backupLeaf = ".pel-" + Guid.NewGuid().ToString("N") + ".bak";
            string stagedJson = Path.Combine(source, tempLeaf);
            string stagedAfterMove = Path.Combine(destination, tempLeaf);
            string backupJson = Path.Combine(destination, backupLeaf);
            VersionLifecycle.RequirePathLength(stagedJson);
            VersionLifecycle.RequirePathLength(stagedAfterMove);
            VersionLifecycle.RequirePathLength(backupJson);
            VersionLifecycle.RequirePathLength(Path.Combine(destination, record.Id + ".json"));
            string previousLastVersion = settings.LastVersion;
            string oldOverrideKey = settings.IndieOverride.Keys.FirstOrDefault(k => string.Equals(k, record.Id, StringComparison.OrdinalIgnoreCase));
            bool hadOldOverride = oldOverrideKey != null;
            bool oldOverride = hadOldOverride ? settings.IndieOverride[oldOverrideKey] : false;
            string previousId = record.Id;
            var previous = record.Clone();
            bool recordSaved = false;
            bool jsonMoved = false;
            bool jarMoved = false;
            bool metadataReplaced = false;
            try
            {
                metadata["id"] = name;
                File.WriteAllText(stagedJson, Json.Stringify(metadata), new UTF8Encoding(false));

                Directory.Move(source, destination);
                if (File.Exists(newJson) || File.Exists(newJar))
                    throw new IOException("目标实例配置文件已存在，未覆盖任何文件");

                File.Move(Path.Combine(destination, record.Id + ".json"), newJson);
                jsonMoved = true;
                if (File.Exists(Path.Combine(destination, record.Id + ".jar")))
                {
                    File.Move(Path.Combine(destination, record.Id + ".jar"), newJar);
                    jarMoved = true;
                }
                File.Replace(stagedAfterMove, newJson, backupJson);
                metadataReplaced = true;

                record.Id = name;
                record.Name = name;
                LibraryFolders.RenameVersion(previousId, name);
                bool overrideValue = false;
                bool hasOverride = false;
                if (oldOverrideKey != null)
                {
                    overrideValue = settings.IndieOverride[oldOverrideKey];
                    settings.IndieOverride.Remove(oldOverrideKey);
                    hasOverride = true;
                }
                settings.IndieOverride.Remove(name);
                if (hasOverride) settings.IndieOverride[name] = overrideValue;
                if (string.Equals(settings.LastVersion, previousId, StringComparison.OrdinalIgnoreCase)) settings.LastVersion = name;

                SaveRenamed(previous, record);
                recordSaved = true;
                Store.SaveSettings(settings);
                try { if (File.Exists(backupJson)) File.Delete(backupJson); } catch { }
                return name;
            }
            catch
            {
                try { LibraryFolders.RenameVersion(name, previousId); } catch { }
                settings.LastVersion = previousLastVersion;
                settings.IndieOverride.Remove(name);
                if (hadOldOverride) settings.IndieOverride[oldOverrideKey] = oldOverride;
                try
                {
                    if (Directory.Exists(destination))
                    {
                        if (metadataReplaced && File.Exists(backupJson))
                        {
                            File.Copy(backupJson, newJson, true);
                            File.Delete(backupJson);
                        }
                        if (jarMoved && File.Exists(newJar)) File.Move(newJar, Path.Combine(destination, previousId + ".jar"));
                        if (jsonMoved && File.Exists(newJson)) File.Move(newJson, Path.Combine(destination, previousId + ".json"));
                        if (File.Exists(stagedAfterMove)) File.Delete(stagedAfterMove);
                        if (!Directory.Exists(source)) Directory.Move(destination, source);
                    }
                    else if (File.Exists(stagedJson)) File.Delete(stagedJson);
                }
                catch { }
                if (recordSaved)
                {
                    try { SaveRenamed(record, previous); } catch { }
                }
                try { Store.SaveSettings(settings); } catch { }
                throw;
            }
        }

    }

    internal sealed class ModuleRef
    {
        public string Name;
        public string Url;      // maven 基址
        public string Path;     // 相对 maven 的路径
        public long Size;
        public string Sha1;
    }

    /// <summary>Fabric 官方元数据：https://meta.fabricmc.net</summary>
    internal static class FabricMeta
    {
        private const string Base = "https://meta.fabricmc.net";

        /// <summary>BMCLAPI 镜像（国内快），失败再回退官方</summary>
        private const string Mirror = "https://bmclapi2.bangbang93.com/fabric-meta";

        private static async Task<object> GetJsonAsync(string path, string cacheKey, Action<object> validate = null,
            System.Threading.CancellationToken ct = default(System.Threading.CancellationToken))
        {
            try
            {
                return await Net.GetJsonAsync(Mirror + path, cacheKey + "-bmcl", 6, validate: validate, ct: ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch
            {
                return await Net.GetJsonAsync(Base + path, cacheKey, 6, validate: validate, ct: ct).ConfigureAwait(false);
            }
        }

        /// <summary>某个 MC 版本可用的 loader 版本（真实列表，空数组表示不兼容）</summary>
        public static async Task<List<Dictionary<string, object>>> LoadersAsync(string mc)
        {
            return await LoadersAsync(mc, null).ConfigureAwait(false);
        }

        /// <summary>带读取错误回调的 Loader 查询：用于区分“确实没有”与“网络读取失败”。</summary>
        public static async Task<List<Dictionary<string, object>>> LoadersAsync(string mc, Action<string> onError)
        {
            var list = new List<Dictionary<string, object>>();
            object[] arr;
            try
            {
                arr = Json.Arr(await GetJsonAsync("/v2/versions/loader/" + Uri.EscapeDataString(mc),
                    "fabric/loaders-" + mc).ConfigureAwait(false));
            }
            catch (Exception ex)
            {
                // 官方元数据对不支持的版本直接返回 400；网络错误则交给调用方区分。
                if (onError != null) onError(ex.Message);
                return list;
            }
            foreach (var raw in arr)
            {
                var o = Json.Obj(raw);
                var loader = Json.Obj(o != null && o.ContainsKey("loader") ? o["loader"] : null);
                if (loader == null) continue;
                list.Add(new Dictionary<string, object>
                {
                    { "version", Json.Str(loader.ContainsKey("version") ? loader["version"] : null) },
                    { "stable", Json.Bool(loader.ContainsKey("stable") ? loader["stable"] : null) },
                });
            }
            return list;
        }

        /// <summary>装载器详情：主类 + 需要的库（这才是真正安装要用的东西）</summary>
        public static Task<Dictionary<string, object>> ProfileAsync(string mc, string loaderVersion)
            => CancelableProfileAsync(mc, loaderVersion, System.Threading.CancellationToken.None);

        internal static async Task<Dictionary<string, object>> CancelableProfileAsync(string mc, string loaderVersion,
            System.Threading.CancellationToken ct)
        {
            var path = "/v2/versions/loader/" + Uri.EscapeDataString(mc) + "/" + Uri.EscapeDataString(loaderVersion) + "/profile/json";
            return Json.Obj(await GetJsonAsync(path, "fabric/profile-" + mc + "-" + loaderVersion,
                value => ValidateProfile(Json.Obj(value), mc, loaderVersion), ct).ConfigureAwait(false));
        }

        internal static void ValidateProfile(Dictionary<string, object> profile, string mc, string loaderVersion)
        {
            string parent = Json.Str(Json.Pick(profile, "inheritsFrom"));
            if (profile == null || (!string.IsNullOrEmpty(parent) && parent != mc))
                throw new InvalidDataException("Fabric 元数据无效或游戏版本不匹配");
            var normalized = new Dictionary<string, object>();
            InstanceService.ApplyFabricProfile(normalized, profile);
            string main = Json.Str(Json.Pick(normalized, "mainClass"));
            if (string.IsNullOrEmpty(main) || (!main.StartsWith("net.fabricmc.", StringComparison.Ordinal)
                && main != "net.minecraft.launchwrapper.Launch"))
                throw new InvalidDataException("Fabric 元数据的客户端入口无效");
            if (!Json.Arr(Json.Pick(normalized, "libraries")).Any(lib =>
                string.Equals(Json.Str(Json.Pick(lib, "name")), "net.fabricmc:fabric-loader:" + loaderVersion, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("Fabric 元数据没有声明选定版本的 Loader 运行库：" + loaderVersion);
        }
    }

    /// <summary>Modrinth 官方 API：模组搜索 / 版本 / 依赖</summary>
    internal static class Modrinth
    {
        private const string Base = "https://api.modrinth.com/v2";

        public static async Task<List<Dictionary<string, object>>> SearchAsync(string query, string mc, string loader, int limit = 20)
        {
            var facets = "[%5B%22project_type%3Amod%22%5D";
            if (!string.IsNullOrEmpty(mc)) facets += ",%5B%22versions%3A" + Uri.EscapeDataString(mc) + "%22%5D";
            if (!string.IsNullOrEmpty(loader)) facets += ",%5B%22categories%3A" + Uri.EscapeDataString(loader) + "%22%5D";
            facets += "]";

            var url = Base + "/search?limit=" + limit + "&index=relevance&query=" + Uri.EscapeDataString(query ?? "") + "&facets=" + facets;
            var data = Json.Obj(await Net.GetJsonAsync(url, null, 0).ConfigureAwait(false));
            var list = new List<Dictionary<string, object>>();
            foreach (var raw in Json.Arr(data != null && data.ContainsKey("hits") ? data["hits"] : null))
            {
                var h = Json.Obj(raw);
                if (h == null) continue;
                list.Add(new Dictionary<string, object>
                {
                    { "projectId", Json.Str(h.ContainsKey("project_id") ? h["project_id"] : null) },
                    { "slug", Json.Str(h.ContainsKey("slug") ? h["slug"] : null) },
                    { "title", Json.Str(h.ContainsKey("title") ? h["title"] : null) },
                    { "description", Json.Str(h.ContainsKey("description") ? h["description"] : null) },
                    { "downloads", Json.Long(h.ContainsKey("downloads") ? h["downloads"] : null) },
                    { "icon", Json.Str(h.ContainsKey("icon_url") ? h["icon_url"] : null) },
                });
            }
            return list;
        }

        /// <summary>某模组在某 MC + 加载器下的可用版本（真实筛选）</summary>
        public static async Task<List<Dictionary<string, object>>> VersionsAsync(string project, string mc, string loader)
        {
            var url = Base + "/project/" + Uri.EscapeDataString(project) + "/version?game_versions=%5B%22" +
                      Uri.EscapeDataString(mc) + "%22%5D&loaders=%5B%22" + Uri.EscapeDataString(loader) + "%22%5D";
            var arr = Json.Arr(await Net.GetJsonAsync(url, null, 0).ConfigureAwait(false));
            var list = new List<Dictionary<string, object>>();
            foreach (var raw in arr)
            {
                var v = Json.Obj(raw);
                if (v == null) continue;
                if (!Json.Arr(Json.Pick(v, "game_versions")).Any(x => Json.Str(x) == mc)
                    || !Json.Arr(Json.Pick(v, "loaders")).Any(x => Json.Str(x) == loader)) continue;
                var files = Json.Arr(v.ContainsKey("files") ? v["files"] : null);
                if (files.Length == 0) continue;
                var fileObjects = files.Select(Json.Obj).Where(file => file != null).ToList();
                var f = fileObjects.FirstOrDefault(file => Json.Bool(file.ContainsKey("primary") ? file["primary"] : null))
                    ?? fileObjects.FirstOrDefault(file => Path.GetExtension(Json.Str(file.ContainsKey("filename") ? file["filename"] : null))
                        .Equals(".jar", StringComparison.OrdinalIgnoreCase))
                    ?? fileObjects.FirstOrDefault();
                if (f == null) continue;
                var hashes = Json.Obj(f != null && f.ContainsKey("hashes") ? f["hashes"] : null);

                var deps = new List<object>();
                foreach (var d in Json.Arr(v.ContainsKey("dependencies") ? v["dependencies"] : null))
                {
                    var o = Json.Obj(d);
                    if (o == null) continue;
                    deps.Add(new Dictionary<string, object>
                    {
                        { "versionId", Json.Str(o.ContainsKey("version_id") ? o["version_id"] : null) },
                        { "projectId", Json.Str(o.ContainsKey("project_id") ? o["project_id"] : null) },
                        { "type", Json.Str(o.ContainsKey("dependency_type") ? o["dependency_type"] : null) },
                    });
                }

                list.Add(new Dictionary<string, object>
                {
                    { "versionId", Json.Str(v.ContainsKey("id") ? v["id"] : null) },
                    { "name", Json.Str(v.ContainsKey("name") ? v["name"] : null) },
                    { "versionNumber", Json.Str(v.ContainsKey("version_number") ? v["version_number"] : null) },
                    { "gameVersions", Json.Arr(Json.Pick(v, "game_versions")) }, { "loaders", Json.Arr(Json.Pick(v, "loaders")) },
                    { "fileName", Json.Str(f != null && f.ContainsKey("filename") ? f["filename"] : null) },
                    { "url", Json.Str(f != null && f.ContainsKey("url") ? f["url"] : null) },
                    { "size", Json.Long(f != null && f.ContainsKey("size") ? f["size"] : null) },
                    { "sha1", Json.Str(hashes != null && hashes.ContainsKey("sha1") ? hashes["sha1"] : null) },
                    { "dependencies", deps },
                });
            }
            return list;
        }

        public static async Task<Dictionary<string, object>> ProjectAsync(string project)
        {
            return Json.Obj(await Net.GetJsonAsync(Base + "/project/" + Uri.EscapeDataString(project), "modrinth/project-" + project + ".json", 24).ConfigureAwait(false));
        }
    }

    /// <summary>Forge / NeoForge 元数据（BMCLAPI 镜像列表）</summary>
    internal static class ForgeMeta
    {
        public static async Task<List<Dictionary<string, object>>> VersionsAsync(string mc, string loader)
        {
            var path = loader == "neoforge" ? "/neoforge/list/" : "/forge/minecraft/";
            var arr = Json.Arr(await Net.GetJsonAsync(Net.Bmcl + path + Uri.EscapeDataString(mc),
                "forge/" + loader + "-" + mc + ".json", 12).ConfigureAwait(false));
            var list = new List<Dictionary<string, object>>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var raw in arr)
            {
                var o = Json.Obj(raw);
                if (o == null) continue;
                // Keep the API's display version and canonical Maven data separate.
                // In legacy NeoForge entries these can be "47.1.5" and
                // "1.20.1-47.1.5" respectively; collapsing them loses the artifact path.
                var displayVersion = Json.Str(o.ContainsKey("version") ? o["version"] : null, "");
                var rawVersion = Json.Str(o.ContainsKey("rawVersion") ? o["rawVersion"] : null, "");
                var ver = string.IsNullOrEmpty(displayVersion) ? rawVersion : displayVersion;
                if (string.IsNullOrEmpty(ver) || !seen.Add(ver)) continue;
                var branch = Json.Str(o.ContainsKey("branch") ? o["branch"] : null, "");
                list.Add(new Dictionary<string, object>
                {
                    { "version", ver },
                    { "displayVersion", ver },
                    { "rawVersion", rawVersion },
                    { "maven", Json.Str(o.ContainsKey("maven") ? o["maven"] : null, "") },
                    { "installerPath", Json.Str(o.ContainsKey("installerPath") ? o["installerPath"] : null, "") },
                    { "branch", branch },
                    { "stable", true },
                    { "build", Json.Long(o.ContainsKey("build") ? o["build"] : null) },
                    { "latest", false },
                    { "recommended", string.Equals(branch, "recommended", StringComparison.OrdinalIgnoreCase) },
                });
            }

            // BMCLAPI 返回的是按发布时间穿插的数组，不是版本号顺序。
            // Forge 必须按数字段比较（36.0.9 < 36.0.10 < 36.1.0 < 36.2.42），
            // 不能使用字符串排序；相同版本号时再用 build 号兜底。
            if (string.Equals(loader, "forge", StringComparison.OrdinalIgnoreCase))
            {
                list.Sort(delegate(Dictionary<string, object> a, Dictionary<string, object> b)
                {
                    int byVersion = Geode.Core.U.CompareVersion(
                        Json.Str(b["version"]), Json.Str(a["version"]));
                    if (byVersion != 0) return byVersion;
                    long ba = Json.Long(a["build"]);
                    long bb = Json.Long(b["build"]);
                    return bb.CompareTo(ba);
                });
                if (list.Count > 0) list[0]["latest"] = true;
            }
            return list;
        }

        /// <summary>installer 候选地址：BMCL maven 镜像优先，失败再回官方</summary>
        public static async Task<string[]> ResolveInstallerUrlsAsync(string mc, string loader, string ver)
        {
            if (string.Equals(loader, "neoforge", StringComparison.OrdinalIgnoreCase))
            {
                var versions = await VersionsAsync(mc, loader).ConfigureAwait(false);
                var match = versions.FirstOrDefault(v =>
                    string.Equals(Json.Str(v["displayVersion"]), ver, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(Json.Str(v["rawVersion"]), ver, StringComparison.OrdinalIgnoreCase));
                string display = match == null ? ver : Json.Str(match["displayVersion"]);
                string raw = match == null ? "" : Json.Str(match["rawVersion"]);
                string maven = match == null ? "" : Json.Str(match["maven"]);
                string installerPath = match == null ? "" : Json.Str(match["installerPath"]);
                string relativePath = await Geode.Core.NeoForgeMavenResolver.ResolveInstallerRelativePathAsync(
                    display, raw, maven, installerPath).ConfigureAwait(false);
                return Geode.Core.NeoForgeMavenResolver.InstallerUrls(relativePath);
            }

            string branch = "";
            if (loader == "forge")
            {
                try
                {
                    var versions = await VersionsAsync(mc, loader).ConfigureAwait(false);
                    var match = versions.FirstOrDefault(v => Json.Str(v["version"]) == ver);
                    if (match != null) branch = Json.Str(match["branch"]);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { Geode.Core.Log.Warn("查询 Forge 分支失败：" + ex.Message); }
            }
            return InstallerUrls(mc, loader, ver, branch);
        }

        public static string[] InstallerUrls(string mc, string loader, string ver, string branch = "")
        {
            if (string.Equals(loader, "neoforge", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("NeoForge installer URL 必须根据版本元数据中的 Maven 坐标解析");

            var coordinate = mc + "-" + ver;
            if (!string.IsNullOrWhiteSpace(branch) && !coordinate.EndsWith("-" + branch, StringComparison.OrdinalIgnoreCase))
                coordinate += "-" + branch;
            var rel = "net/minecraftforge/forge/" + coordinate + "/forge-" + coordinate + "-installer.jar";
            return new[]
            {
                Net.Bmcl + "/maven/" + rel,
                "https://maven.minecraftforge.net/" + rel,
            };
        }
    }
}
