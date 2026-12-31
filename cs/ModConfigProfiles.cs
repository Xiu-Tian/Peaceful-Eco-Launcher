using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Pel
{
    internal sealed class ModConfigMod
    {
        public string Id, Name, Version, FileName;
    }

    internal sealed class ModConfigFile
    {
        public string RelativePath, ModId, ModName, ModVersion, Sha256;
        public long Length;
        public long ModifiedAt;
    }

    /// <summary>
    /// 独立存储的模组配置快照。只接受 config/ 下明确选中的相对路径；恢复前备份，
    /// 先准备全部文件，再逐项提交，失败时尽力回滚。绝不删除目标目录中的其他配置。
    /// </summary>
    internal static class ModConfigProfiles
    {
        private const int MaxFiles = 2000;
        private const long MaxFileBytes = 32L * 1024 * 1024;
        private const long MaxProfileBytes = 256L * 1024 * 1024;
        private const long MaxApplyBytes = 512L * 1024 * 1024;
        private static readonly HashSet<string> SupportedExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { ".json", ".toml", ".properties", ".cfg", ".yaml", ".yml" };
        private static string ProfilesDir { get { return Path.Combine(Store.AppDir, "ModConfigProfiles"); } }
        internal static int TestFailCommitIndex = -1;

        private sealed class ApplyItem
        {
            public ConfigurationTarget Target;
            public string RelativePath, Destination, TempPath, BackupPath;
            public byte[] Original, Content;
            public bool HadOriginal, Committed;
        }

        public static object List()
        {
            EnsureProfileStore();
            var profiles = ReadProfiles(ProfilesDir).Select(p => (object)new Dictionary<string, object>
            {
                { "name", p.Name }, { "sourceName", p.SourceName }, { "mcVersion", p.McVersion }, { "loader", p.Loader }, { "loaderVersion", p.LoaderVersion },
                { "fileCount", p.Files.Count }, { "unrecognizedCount", p.Files.Count(f => string.IsNullOrWhiteSpace(f.ModId)) }, { "updatedAt", p.UpdatedAt },
            }).ToArray();
            return new Dictionary<string, object>
            {
                { "profiles", profiles }, { "versions", ConfigurationTargets.ReadAll().Select(TargetJson).ToArray() },
                { "directory", ProfilesDir },
            };
        }

        public static object Scan(Dictionary<string, object> body)
        {
            string key = Json.Str(body != null && body.ContainsKey("sourceKey") ? body["sourceKey"] : null);
            ConfigurationTarget target = FindTarget(key);
            string configRoot = ConfigRoot(target.GameDir);
            if (!Directory.Exists(configRoot))
                throw new DirectoryNotFoundException("此实例还没有 config 文件夹：" + configRoot + "。请先启动一次游戏或安装模组。扫描不会创建或修改该目录。");
            EnsureNoReparsePath(target.GameDir, "config");

            List<ModConfigMod> mods = ReadInstalledMods(target.GameDir);
            int skippedLinks = 0, inaccessible = 0;
            var files = EnumerateConfigFiles(configRoot, ref skippedLinks, ref inaccessible)
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase).Take(MaxFiles + 1).ToList();
            if (files.Count > MaxFiles) throw new InvalidDataException("配置文件超过 " + MaxFiles + " 个，请先缩小 config 文件夹范围。");
            var rows = new List<object>();
            foreach (string fullPath in files)
            {
                try
                {
                    var info = new FileInfo(fullPath);
                    string relative = RelativeTo(configRoot, fullPath);
                    ModConfigMod owner = DetectOwner(relative, mods);
                    rows.Add(new Dictionary<string, object>
                    {
                        { "relativePath", relative }, { "length", info.Length },
                        { "modifiedAt", new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeMilliseconds() },
                        { "modId", owner == null ? "" : owner.Id }, { "modName", owner == null ? "未识别配置" : owner.Name },
                        { "modVersion", owner == null ? "" : owner.Version },
                    });
                }
                catch (Exception ex) { inaccessible++; Geode.Core.Log.Warn("扫描模组配置文件失败：" + fullPath + "；" + ex.Message); }
            }
            return new Dictionary<string, object>
            {
                { "source", TargetJson(target) }, { "files", rows }, { "mods", mods.Select(ModJson).ToArray() },
                { "skippedLinks", skippedLinks }, { "inaccessible", inaccessible },
                { "message", rows.Count == 0 ? "没有找到支持的配置文件。" : "勾选要保存的文件即可；未识别的配置也可以保存。" },
            };
        }

        public static object Detail(Dictionary<string, object> body)
        {
            EnsureProfileStore();
            string name = CleanName(Json.Str(body != null && body.ContainsKey("name") ? body["name"] : null));
            var profile = ReadProfile(Path.Combine(ProfilePath(ProfilesDir, name), "profile.json"));
            return ProfileJson(profile, true);
        }

        public static object Save(Dictionary<string, object> body)
        {
            string sourceKey = Json.Str(body != null && body.ContainsKey("sourceKey") ? body["sourceKey"] : null);
            string name = CleanName(Json.Str(body != null && body.ContainsKey("name") ? body["name"] : null));
            bool overwrite = Json.Bool(body != null && body.ContainsKey("overwrite") ? body["overwrite"] : null);
            ConfigurationTarget source = FindTarget(sourceKey);
            string configRoot = ConfigRoot(source.GameDir);
            EnsureNoReparsePath(source.GameDir, "config");
            if (!Directory.Exists(configRoot)) throw new DirectoryNotFoundException("来源实例的 config 文件夹不存在。");

            var detectedMods = ReadInstalledMods(source.GameDir);
            var requested = Json.Arr(body != null && body.ContainsKey("files") ? body["files"] : null);
            if (requested.Length == 0) throw new InvalidOperationException("请先扫描并至少选择一个配置文件。");
            if (requested.Length > MaxFiles) throw new InvalidDataException("一次最多保存 " + MaxFiles + " 个配置文件。");

            var selected = new List<ModConfigFile>();
            var unique = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            long total = 0;
            foreach (object entry in requested)
            {
                var row = Json.Obj(entry);
                string relative = NormalizeRelativePath(Json.Str(row != null && row.ContainsKey("relativePath") ? row["relativePath"] : null));
                if (!unique.Add(relative)) continue;
                string full = ResolveConfigPath(configRoot, relative);
                EnsureNoReparsePath(source.GameDir, Path.Combine("config", relative.Replace('/', Path.DirectorySeparatorChar)));
                if (!File.Exists(full)) throw new FileNotFoundException("扫描后配置文件已不存在，请重新扫描：" + relative);
                var info = new FileInfo(full);
                if (info.Length > MaxFileBytes) throw new InvalidDataException("配置文件过大（单文件上限 32 MB）：" + relative);
                total += info.Length;
                if (total > MaxProfileBytes) throw new InvalidDataException("配置预设总大小超过 256 MB。");
                ModConfigMod mod = DetectOwner(relative, detectedMods);
                byte[] bytes = ReadLimited(full, MaxFileBytes);
                selected.Add(new ModConfigFile
                {
                    RelativePath = relative, ModId = mod == null ? "" : mod.Id,
                    ModName = mod == null ? "未识别配置" : mod.Name,
                    ModVersion = mod == null ? "" : mod.Version,
                    Length = bytes.Length, Sha256 = Sha256(bytes), ModifiedAt = new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeMilliseconds(),
                });
            }
            if (selected.Count == 0) throw new InvalidOperationException("没有可保存的配置文件。");

            var profile = new ModConfigProfileData
            {
                Name = name, SourceId = source.Id, SourceKey = source.Key, SourceName = source.Name,
                SourceGameDir = source.GameDir, McVersion = source.McVersion, Loader = source.Loader,
                LoaderVersion = source.LoaderVersion, CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), Files = selected,
            };
            lock (Launcher.OptionsGate)
            {
                EnsureProfileStore();
                if (ConfigurationTargets.IsRunning(source)) throw new InvalidOperationException("此实例正在运行，配置文件可能尚未写盘。请退出游戏后再保存预设。");
                SaveSnapshot(ProfilesDir, profile, configRoot, overwrite);
            }
            return new Dictionary<string, object> { { "name", name }, { "fileCount", selected.Count }, { "directory", ProfilesDir } };
        }

        public static object Rename(Dictionary<string, object> body)
        {
            string oldName = CleanName(Json.Str(body != null && body.ContainsKey("name") ? body["name"] : null));
            string newName = CleanName(Json.Str(body != null && body.ContainsKey("newName") ? body["newName"] : null));
            lock (Launcher.OptionsGate)
            {
                EnsureProfileStore();
                string source = ProfilePath(ProfilesDir, oldName), destination = ProfilePath(ProfilesDir, newName);
                if (!Directory.Exists(source)) throw new DirectoryNotFoundException("找不到模组配置预设：「" + oldName + "」。");
                EnsureNoReparseBelow(ProfilesDir, source);
                if (!string.Equals(source, destination, StringComparison.OrdinalIgnoreCase) && Directory.Exists(destination))
                    throw new InvalidOperationException("已有同名预设，请换一个名称。");
                if (string.Equals(source, destination, StringComparison.OrdinalIgnoreCase))
                {
                    if (string.Equals(oldName, newName, StringComparison.Ordinal)) return new Dictionary<string, object> { { "name", newName } };
                    string temp = source + ".rename-" + Guid.NewGuid().ToString("N");
                    Directory.Move(source, temp);
                    try { Directory.Move(temp, destination); }
                    catch { if (Directory.Exists(temp) && !Directory.Exists(source)) Directory.Move(temp, source); throw; }
                }
                else Directory.Move(source, destination);
                try
                {
                    var path = Path.Combine(destination, "profile.json");
                    var profile = ReadProfile(path); profile.Name = newName; profile.UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    WriteJsonAtomic(path, ProfileObject(profile));
                }
                catch
                {
                    try { if (Directory.Exists(destination) && !Directory.Exists(source)) Directory.Move(destination, source); } catch { }
                    throw;
                }
            }
            return new Dictionary<string, object> { { "name", newName } };
        }

        public static object Delete(Dictionary<string, object> body)
        {
            string name = CleanName(Json.Str(body != null && body.ContainsKey("name") ? body["name"] : null));
            lock (Launcher.OptionsGate)
            {
                EnsureProfileStore();
                string path = ProfilePath(ProfilesDir, name);
                if (!Directory.Exists(path)) throw new DirectoryNotFoundException("找不到模组配置预设：「" + name + "」。");
                EnsureNoReparseBelow(ProfilesDir, path);
                DeleteTreeWithoutFollowingLinks(path);
            }
            return new Dictionary<string, object> { { "deleted", true }, { "name", name } };
        }

        public static object Apply(Dictionary<string, object> body)
        {
            if (!Json.Bool(body != null && body.ContainsKey("confirmed") ? body["confirmed"] : null))
                throw new InvalidOperationException("请先确认覆盖操作。目标文件会先备份；目标版本不兼容或包含未识别配置时，请仔细核对。");
            string name = CleanName(Json.Str(body != null && body.ContainsKey("profile") ? body["profile"] : null));
            bool all = Json.Bool(body != null && body.ContainsKey("all") ? body["all"] : null);
            bool allowUnknown = Json.Bool(body != null && body.ContainsKey("allowUnrecognized") ? body["allowUnrecognized"] : null);
            string targetKey = Json.Str(body != null && body.ContainsKey("targetKey") ? body["targetKey"] : null);
            EnsureProfileStore();
            var profile = ReadProfile(Path.Combine(ProfilePath(ProfilesDir, name), "profile.json"));
            if (!allowUnknown && profile.Files.Any(f => string.IsNullOrWhiteSpace(f.ModId)))
                throw new InvalidOperationException("预设含有未识别配置。请在确认窗口中确认这些文件是你明确选择要恢复的配置后再继续。");

            var available = ConfigurationTargets.ReadAll();
            List<ConfigurationTarget> candidates = all
                ? available
                : available.Where(t => string.Equals(t.Key, targetKey, StringComparison.OrdinalIgnoreCase)).ToList();
            if (candidates.Count == 0) throw new InvalidOperationException(all ? "没有已安装的游戏实例可应用。" : "目标游戏实例不存在或尚未安装。");

            lock (Launcher.OptionsGate)
            {
                var skipped = new List<object>();
                var targets = new List<ConfigurationTarget>();
                foreach (var target in candidates)
                {
                    string reason = null;
                    if (ConfigurationTargets.IsRunning(target)) reason = "游戏正在运行";
                    else if (all && !IsCompatible(profile, target, out reason)) { }

                    if (reason != null)
                    {
                        if (all) skipped.Add(new Dictionary<string, object> { { "name", target.Name }, { "reason", reason } });
                        else throw new InvalidOperationException("无法应用到「" + target.Name + "」：" + reason + "。请退出游戏或选择其他目标版本。");
                    }
                    else targets.Add(target);
                }
                if (all && targets.Count == 0)
                    return new Dictionary<string, object> { { "applied", 0 }, { "targets", new object[0] }, { "backups", new object[0] }, { "skipped", skipped.ToArray() } };
                var result = ApplyFiles(ProfilesDir, profile, targets);
                var obj = (Dictionary<string, object>)result;
                obj["skipped"] = skipped.ToArray();
                obj["warnings"] = WarningList(profile, targets);
                return obj;
            }
        }

        public static object Preview(Dictionary<string, object> body)
        {
            EnsureProfileStore();
            string name = CleanName(Json.Str(body != null && body.ContainsKey("profile") ? body["profile"] : null));
            bool all = Json.Bool(body != null && body.ContainsKey("all") ? body["all"] : null);
            string targetKey = Json.Str(body != null && body.ContainsKey("targetKey") ? body["targetKey"] : null);
            var profile = ReadProfile(Path.Combine(ProfilePath(ProfilesDir, name), "profile.json"));
            var available = ConfigurationTargets.ReadAll();
            var candidates = all ? available : available.Where(t => string.Equals(t.Key, targetKey, StringComparison.OrdinalIgnoreCase)).ToList();
            if (!all && candidates.Count == 0) throw new InvalidOperationException("目标游戏实例不存在或尚未安装。");
            var compatible = new List<ConfigurationTarget>(); var skipped = new List<object>();
            foreach (var target in candidates)
            {
                if (ConfigurationTargets.IsRunning(target))
                {
                    skipped.Add(new Dictionary<string, object> { { "name", target.Name }, { "reason", "游戏正在运行" } });
                    continue;
                }
                string reason = null;
                if (all && !IsCompatible(profile, target, out reason))
                    skipped.Add(new Dictionary<string, object> { { "name", target.Name }, { "reason", reason } });
                else compatible.Add(target);
            }
            return new Dictionary<string, object>
            {
                { "profile", name }, { "all", all }, { "compatibleCount", compatible.Count },
                { "targets", compatible.Select(t => t.Name).ToArray() }, { "skipped", skipped.ToArray() },
                { "warnings", WarningList(profile, compatible).Cast<object>().ToArray() },
                { "unrecognizedCount", profile.Files.Count(f => string.IsNullOrWhiteSpace(f.ModId)) },
            };
        }

        // Internal seams are deliberately filesystem-rooted for repeatable regression tests.
        internal static List<ModConfigFile> ScanFilesForTest(string configRoot, IEnumerable<ModConfigMod> mods)
        {
            int links = 0, inaccessible = 0;
            var result = new List<ModConfigFile>();
            foreach (string path in EnumerateConfigFiles(configRoot, ref links, ref inaccessible))
            {
                var info = new FileInfo(path); string relative = RelativeTo(configRoot, path); var owner = DetectOwner(relative, mods.ToList());
                result.Add(new ModConfigFile { RelativePath = relative, Length = info.Length, ModId = owner == null ? "" : owner.Id, ModName = owner == null ? "未识别配置" : owner.Name, ModVersion = owner == null ? "" : owner.Version });
            }
            return result;
        }

        internal static List<ModConfigMod> ReadInstalledModsForTest(string gameDir) { return ReadInstalledMods(gameDir); }

        internal static object ApplyFilesForTest(string profilesDir, string profileName, string sourceGameDir, string sourceMc, string sourceLoader, string sourceLoaderVersion, IList<ModConfigFile> files, IList<ConfigurationTarget> targets)
        {
            var profile = new ModConfigProfileData { Name = profileName, SourceGameDir = sourceGameDir, McVersion = sourceMc, Loader = sourceLoader, LoaderVersion = sourceLoaderVersion, Files = files.ToList() };
            return ApplyFiles(profilesDir, profile, targets);
        }

        internal static void SaveSnapshotForTest(string profilesDir, string name, string sourceId, string sourceName, string sourceGameDir,
            string mcVersion, string loader, string loaderVersion, string sourceConfigRoot, IList<ModConfigFile> files, bool overwrite)
        {
            var profile = new ModConfigProfileData { Name = name, SourceId = sourceId, SourceName = sourceName, SourceGameDir = sourceGameDir,
                McVersion = mcVersion, Loader = loader, LoaderVersion = loaderVersion, CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), Files = files.ToList() };
            SaveSnapshot(profilesDir, profile, sourceConfigRoot, overwrite);
        }

        private sealed class ModConfigProfileData
        {
            public string Name = "", SourceId = "", SourceKey = "", SourceName = "", SourceGameDir = "", McVersion = "", Loader = "", LoaderVersion = "";
            public long CreatedAt, UpdatedAt;
            public List<ModConfigFile> Files = new List<ModConfigFile>();
        }

        private static object ApplyFiles(string profilesDir, ModConfigProfileData profile, IList<ConfigurationTarget> targets)
        {
            string profileRoot = ProfilePath(profilesDir, profile.Name);
            var unique = targets.Where(t => t != null && !string.IsNullOrWhiteSpace(t.GameDir))
                .GroupBy(t => Path.GetFullPath(t.GameDir), StringComparer.OrdinalIgnoreCase).Select(g => g.First()).ToList();
            if (unique.Count == 0) throw new InvalidOperationException("没有兼容且可用的目标游戏目录。");

            var items = new List<ApplyItem>(); long total = 0;
            foreach (ConfigurationTarget target in unique)
            {
                string gameRoot = Path.GetFullPath(target.GameDir), configRoot = ConfigRoot(gameRoot);
                EnsureNoReparsePath(gameRoot, "config");
                foreach (ModConfigFile file in profile.Files)
                {
                    string relative = NormalizeRelativePath(file.RelativePath);
                    string source = ResolveProfileFile(profileRoot, relative);
                    EnsureNoReparseBelow(profileRoot, source);
                    if (!File.Exists(source)) throw new FileNotFoundException("预设文件缺失，未修改目标目录：" + relative, source);
                    byte[] content = ReadLimited(source, MaxFileBytes);
                    if (!string.IsNullOrWhiteSpace(file.Sha256) && !string.Equals(Sha256(content), file.Sha256, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("预设文件校验失败，未修改目标目录：" + relative);
                    total += content.Length;
                    if (total > MaxApplyBytes) throw new InvalidDataException("本次应用文件总量超过 512 MB 安全上限，请减少目标实例或配置文件数量。");
                    string destination = ResolveConfigPath(configRoot, relative);
                    EnsureNoReparsePath(gameRoot, Path.Combine("config", relative.Replace('/', Path.DirectorySeparatorChar)));
                    if (Directory.Exists(destination)) throw new IOException("目标配置路径是目录，已取消：" + relative);
                    var item = new ApplyItem { Target = target, RelativePath = relative, Destination = destination, Content = content, HadOriginal = File.Exists(destination) };
                    if (item.HadOriginal)
                    {
                        if ((File.GetAttributes(destination) & FileAttributes.ReparsePoint) != 0) throw new IOException("目标配置是重定向文件，为保护目录未覆盖：" + relative);
                        item.Original = ReadLimited(destination, MaxFileBytes);
                        total += item.Original.LongLength;
                        if (total > MaxApplyBytes) throw new InvalidDataException("本次应用文件与原文件总量超过 512 MB 安全上限，请减少目标实例或配置文件数量。");
                    }
                    items.Add(item);
                }
            }
            if (items.Count == 0) throw new InvalidOperationException("预设中没有配置文件。");

            string backupRoot = Path.Combine(profilesDir, "Backups", DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff") + "_" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(Path.Combine(profilesDir, "Backups"));
                EnsureNoReparseBelow(profilesDir, Path.Combine(profilesDir, "Backups"));
                Directory.CreateDirectory(backupRoot);
                EnsureNoReparseBelow(profilesDir, backupRoot);
                // All backups and temporary files are durable before the first destination changes.
                foreach (var item in items)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(item.Destination));
                    EnsureNoReparsePath(item.Target.GameDir, Path.Combine("config", Path.GetDirectoryName(item.RelativePath.Replace('/', Path.DirectorySeparatorChar)) ?? ""));
                    if (item.HadOriginal)
                    {
                        string targetStem = SafeStem(item.Target.Id + "_" + ConfigurationTargets.KeyFor(item.Target.Id, item.Target.GameDir).Split('@').Last().Substring(0, 8));
                        item.BackupPath = Path.Combine(backupRoot, targetStem, "config", item.RelativePath.Replace('/', Path.DirectorySeparatorChar));
                        WriteNewFile(item.BackupPath, item.Original);
                    }
                    item.TempPath = Path.Combine(Path.GetDirectoryName(item.Destination), ".pel-modconfig-" + Guid.NewGuid().ToString("N") + ".tmp");
                    WriteNewFile(item.TempPath, item.Content);
                }
                WriteJsonAtomic(Path.Combine(backupRoot, "manifest.json"), new Dictionary<string, object>
                {
                    { "profile", profile.Name }, { "createdAt", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() },
                    { "entries", items.Select(i => (object)new Dictionary<string, object> { { "target", i.Target.Name }, { "gameDir", i.Target.GameDir }, { "path", i.RelativePath }, { "hadOriginal", i.HadOriginal } }).ToArray() },
                });
                foreach (var item in items)
                {
                    if (TestFailCommitIndex >= 0 && items.Where(i => i.Committed).Count() == TestFailCommitIndex)
                        throw new IOException("测试注入的提交失败。");
                    CommitTemp(item.TempPath, item.Destination); item.TempPath = null; item.Committed = true;
                }
            }
            catch (Exception ex)
            {
                foreach (var item in items.Where(i => i.Committed).Reverse())
                {
                    try { if (item.HadOriginal) WriteAtomic(item.Destination, item.Original); else if (File.Exists(item.Destination)) File.Delete(item.Destination); }
                    catch { }
                }
                foreach (var item in items)
                    try { if (!string.IsNullOrEmpty(item.TempPath) && File.Exists(item.TempPath)) File.Delete(item.TempPath); } catch { }
                throw new IOException("应用模组配置失败，已尽力回滚已写入文件；原配置备份位于 PEL\\ModConfigProfiles\\Backups。" + Environment.NewLine + ex.Message, ex);
            }
            return new Dictionary<string, object>
            {
                { "applied", unique.Count }, { "files", profile.Files.Count }, { "targets", unique.Select(t => t.Name).ToArray() },
                { "backups", items.Where(i => !string.IsNullOrEmpty(i.BackupPath)).Select(i => i.BackupPath).ToArray() },
            };
        }

        private static void SaveSnapshot(string root, ModConfigProfileData profile, string sourceConfigRoot, bool overwrite)
        {
            Directory.CreateDirectory(root);
            string parentRoot = Path.GetDirectoryName(Path.GetFullPath(root));
            if (string.IsNullOrEmpty(parentRoot)) throw new IOException("预设存储路径无效。");
            EnsureNoReparseBelow(parentRoot, root);
            string destination = ProfilePath(root, profile.Name);
            EnsureNoReparseBelow(root, destination);
            if (Directory.Exists(destination) && !overwrite) throw new InvalidOperationException("已有同名预设；如需更新其内容，请点击“覆盖保存”。");
            string staging = Path.Combine(root, ".tmp-" + Guid.NewGuid().ToString("N"));
            string old = null;
            try
            {
                Directory.CreateDirectory(Path.Combine(staging, "files"));
                foreach (var file in profile.Files)
                {
                    string relative = NormalizeRelativePath(file.RelativePath);
                    string source = ResolveConfigPath(sourceConfigRoot, relative);
                    EnsureNoReparsePath(profile.SourceGameDir, Path.Combine("config", relative.Replace('/', Path.DirectorySeparatorChar)));
                    byte[] bytes = ReadLimited(source, MaxFileBytes);
                    if (bytes.LongLength != file.Length || !string.Equals(Sha256(bytes), file.Sha256, StringComparison.OrdinalIgnoreCase))
                        throw new IOException("配置文件在扫描后发生变化，请重新扫描再保存：" + relative);
                    WriteNewFile(ResolveProfileFile(staging, relative), bytes);
                }
                WriteNewFile(Path.Combine(staging, "profile.json"), Encoding.UTF8.GetBytes(Json.Stringify(ProfileObject(profile))));
                if (Directory.Exists(destination)) { old = Path.Combine(root, ".old-" + Guid.NewGuid().ToString("N")); Directory.Move(destination, old); }
                try { Directory.Move(staging, destination); staging = null; }
                catch { if (old != null && Directory.Exists(old) && !Directory.Exists(destination)) Directory.Move(old, destination); throw; }
                if (old != null)
                {
                    try { DeleteTreeWithoutFollowingLinks(old); old = null; }
                    catch (Exception cleanupError) { Geode.Core.Log.Warn("新预设已保存，但清理旧快照失败：" + old + "；" + cleanupError.Message); }
                }
            }
            finally
            {
                if (staging != null && Directory.Exists(staging)) DeleteTreeWithoutFollowingLinks(staging);
                if (old != null && Directory.Exists(old) && !Directory.Exists(destination))
                    try { Directory.Move(old, destination); } catch { }
            }
        }

        private static bool IsCompatible(ModConfigProfileData profile, ConfigurationTarget target, out string reason)
        {
            reason = null;
            if (string.Equals(profile.SourceId, target.Id, StringComparison.OrdinalIgnoreCase)
                && ConfigurationTargets.SameDirectory(profile.SourceGameDir, target.GameDir)) return true;
            if (string.IsNullOrWhiteSpace(profile.McVersion) || string.IsNullOrWhiteSpace(target.McVersion))
            { reason = "Minecraft 版本信息不足，无法确认兼容性"; return false; }
            if (!string.Equals(profile.McVersion, target.McVersion, StringComparison.OrdinalIgnoreCase))
            { reason = "Minecraft 版本不一致"; return false; }
            if (!LoaderCompatible(profile, target)) { reason = "加载器版本不一致"; return false; }
            if (profile.Files.Any(f => string.IsNullOrWhiteSpace(f.ModId)))
            { reason = "预设含未识别配置，无法自动确认兼容性"; return false; }
            var targetMods = ReadInstalledMods(target.GameDir).ToDictionary(m => m.Id, StringComparer.OrdinalIgnoreCase);
            foreach (var file in profile.Files.GroupBy(f => f.ModId, StringComparer.OrdinalIgnoreCase).Select(g => g.First()))
            {
                ModConfigMod mod;
                if (!targetMods.TryGetValue(file.ModId, out mod)) { reason = "目标缺少模组 " + file.ModId; return false; }
                if (string.IsNullOrWhiteSpace(file.ModVersion) || string.IsNullOrWhiteSpace(mod.Version)
                    || !string.Equals(file.ModVersion, mod.Version, StringComparison.OrdinalIgnoreCase))
                { reason = "模组版本不一致或无法确认：" + file.ModId; return false; }
            }
            return true;
        }

        private static bool LoaderCompatible(ModConfigProfileData profile, ConfigurationTarget target)
        {
            if (!string.Equals(profile.Loader ?? "", target.Loader ?? "", StringComparison.OrdinalIgnoreCase)) return false;
            if (string.Equals(profile.Loader, "vanilla", StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(profile.Loader)) return true;
            return !string.IsNullOrWhiteSpace(profile.LoaderVersion) && !string.IsNullOrWhiteSpace(target.LoaderVersion)
                && string.Equals(profile.LoaderVersion, target.LoaderVersion, StringComparison.OrdinalIgnoreCase);
        }

        private static object[] WarningList(ModConfigProfileData profile, IEnumerable<ConfigurationTarget> targets)
        {
            var warnings = new List<string>();
            foreach (var target in targets)
            {
                if (string.IsNullOrWhiteSpace(profile.McVersion) || string.IsNullOrWhiteSpace(target.McVersion)) warnings.Add("无法确认 Minecraft 版本兼容性：" + target.Name);
                else if (!string.Equals(profile.McVersion, target.McVersion, StringComparison.OrdinalIgnoreCase)) warnings.Add("Minecraft 版本不同：" + target.Name);
                if (!LoaderCompatible(profile, target)) warnings.Add("加载器版本不同：" + target.Name);
                if (profile.Files.Any(f => string.IsNullOrWhiteSpace(f.ModId))) warnings.Add("预设包含未识别配置，请确认文件用途：" + target.Name);
                foreach (var modId in profile.Files.Where(f => !string.IsNullOrWhiteSpace(f.ModId)).Select(f => f.ModId).Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    var targetMod = ReadInstalledMods(target.GameDir).FirstOrDefault(m => string.Equals(m.Id, modId, StringComparison.OrdinalIgnoreCase));
                    var sourceFile = profile.Files.First(f => string.Equals(f.ModId, modId, StringComparison.OrdinalIgnoreCase));
                    if (targetMod == null || string.IsNullOrWhiteSpace(targetMod.Version) || string.IsNullOrWhiteSpace(sourceFile.ModVersion)
                        || !string.Equals(targetMod.Version, sourceFile.ModVersion, StringComparison.OrdinalIgnoreCase))
                        warnings.Add("模组版本可能不同：" + modId + "（" + target.Name + "）");
                }
            }
            return warnings.Distinct(StringComparer.Ordinal).ToArray();
        }

        private static ConfigurationTarget FindTarget(string key)
        {
            var target = ConfigurationTargets.ReadAll().FirstOrDefault(t => string.Equals(t.Key, key, StringComparison.OrdinalIgnoreCase));
            if (target == null) throw new InvalidOperationException("游戏实例不存在或尚未安装；请刷新版本列表。");
            return target;
        }

        private static List<ModConfigMod> ReadInstalledMods(string gameDir)
        {
            string root = Path.Combine(gameDir, "mods");
            var mods = new Dictionary<string, ModConfigMod>(StringComparer.OrdinalIgnoreCase);
            if (!Directory.Exists(root)) return mods.Values.ToList();
            EnsureNoReparsePath(gameDir, "mods");
            int count = 0;
            List<string> jars;
            try { jars = Directory.EnumerateFiles(root, "*.jar", SearchOption.TopDirectoryOnly).Take(1001).ToList(); }
            catch (Exception ex) { Geode.Core.Log.Warn("无法读取模组元数据目录：" + root + "；" + ex.Message); return mods.Values.ToList(); }
            foreach (string file in jars)
            {
                if (++count > 1000) break;
                try
                {
                    if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) continue;
                    using (var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    using (var archive = new ZipArchive(stream, ZipArchiveMode.Read))
                    {
                        ReadFabricMod(archive, "fabric.mod.json", file, mods);
                        ReadQuiltMod(archive, file, mods);
                        ReadForgeMods(archive, file, mods);
                        ReadMcmodInfo(archive, file, mods);
                    }
                }
                catch (Exception ex) { Geode.Core.Log.Warn("读取模组元数据失败：" + Path.GetFileName(file) + "；" + ex.Message); }
            }
            return mods.Values.OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }

        private static void ReadFabricMod(ZipArchive archive, string path, string jar, Dictionary<string, ModConfigMod> mods)
        {
            var entry = archive.GetEntry(path); if (entry == null || entry.Length > 1024 * 1024) return;
            using (var reader = new StreamReader(entry.Open(), Encoding.UTF8))
            {
                var data = Json.Obj(Json.Parse(reader.ReadToEnd()));
                AddMod(mods, Json.Str(Json.Pick(data, "id")), Json.Str(Json.Pick(data, "name")), Json.Str(Json.Pick(data, "version")), jar);
            }
        }

        private static void ReadQuiltMod(ZipArchive archive, string jar, Dictionary<string, ModConfigMod> mods)
        {
            var entry = archive.GetEntry("quilt.mod.json"); if (entry == null || entry.Length > 1024 * 1024) return;
            using (var reader = new StreamReader(entry.Open(), Encoding.UTF8))
            {
                var data = Json.Obj(Json.Parse(reader.ReadToEnd()));
                AddMod(mods, Json.Str(Json.Pick(data, "quilt_loader", "id")), Json.Str(Json.Pick(data, "quilt_loader", "metadata", "name")),
                    Json.Str(Json.Pick(data, "quilt_loader", "version")), jar);
            }
        }

        private static void ReadForgeMods(ZipArchive archive, string jar, Dictionary<string, ModConfigMod> mods)
        {
            var entry = archive.GetEntry("META-INF/mods.toml"); if (entry == null || entry.Length > 1024 * 1024) return;
            using (var reader = new StreamReader(entry.Open(), Encoding.UTF8))
            {
                string text = reader.ReadToEnd();
                foreach (Match section in Regex.Matches(text, @"(?ms)^\s*\[\[mods\]\]\s*(.*?)(?=^\s*\[\[|\z)"))
                {
                    string block = section.Groups[1].Value;
                    string id = TomlValue(block, "modId"), name = TomlValue(block, "displayName"), version = TomlValue(block, "version");
                    if (version.StartsWith("${", StringComparison.Ordinal)) version = "";
                    AddMod(mods, id, name, version, jar);
                }
            }
        }

        private static string TomlValue(string block, string key)
        {
            var match = Regex.Match(block, @"(?m)^\s*" + Regex.Escape(key) + @"\s*=\s*""(.*?)""");
            return match.Success ? match.Groups[1].Value.Trim() : "";
        }

        private static void ReadMcmodInfo(ZipArchive archive, string jar, Dictionary<string, ModConfigMod> mods)
        {
            var entry = archive.GetEntry("mcmod.info"); if (entry == null || entry.Length > 1024 * 1024) return;
            try
            {
                using (var reader = new StreamReader(entry.Open(), Encoding.UTF8))
                {
                    object raw = Json.Parse(reader.ReadToEnd());
                    object list = Json.Pick(raw, "modList");
                    if (list == null) list = raw;
                    foreach (var item in Json.Arr(list))
                    {
                        var data = Json.Obj(item);
                        AddMod(mods, Json.Str(Json.Pick(data, "modid")), Json.Str(Json.Pick(data, "name")), Json.Str(Json.Pick(data, "version")), jar);
                    }
                }
            }
            catch { }
        }

        private static void AddMod(Dictionary<string, ModConfigMod> mods, string id, string name, string version, string jar)
        {
            id = (id ?? "").Trim();
            if (id.Length == 0 || id.Length > 128 || id.Any(c => !(char.IsLetterOrDigit(c) || c == '_' || c == '-' || c == '.'))) return;
            if (!mods.ContainsKey(id)) mods[id] = new ModConfigMod { Id = id, Name = string.IsNullOrWhiteSpace(name) ? id : name.Trim(), Version = version ?? "", FileName = Path.GetFileName(jar) };
        }

        private static ModConfigMod DetectOwner(string relative, List<ModConfigMod> mods)
        {
            string normalized = relative.Replace('\\', '/');
            var matches = new List<ModConfigMod>();
            foreach (var mod in mods)
            {
                // Only exact ID tokens in a directory segment or file-stem token count. Display-name
                // similarity is intentionally ignored; ambiguous/missing matches remain unrecognized.
                string id = Regex.Escape(mod.Id);
                if (Regex.IsMatch(normalized, @"(?:^|/)" + id + @"(?:/|\.|-|_)", RegexOptions.IgnoreCase)
                    || Regex.IsMatch(Path.GetFileNameWithoutExtension(normalized), @"(?:^|[-_.])" + id + @"(?:$|[-_.])", RegexOptions.IgnoreCase))
                    matches.Add(mod);
            }
            return matches.Count == 1 ? matches[0] : null;
        }

        private static IEnumerable<string> EnumerateConfigFiles(string root, ref int skippedLinks, ref int inaccessible)
        {
            var output = new List<string>(); var pending = new Stack<string>(); pending.Push(Path.GetFullPath(root));
            while (pending.Count > 0)
            {
                string dir = pending.Pop();
                try
                {
                    if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) { skippedLinks++; continue; }
                    foreach (string child in Directory.EnumerateDirectories(dir))
                    {
                        try { if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) != 0) skippedLinks++; else pending.Push(child); }
                        catch { inaccessible++; }
                    }
                    foreach (string file in Directory.EnumerateFiles(dir))
                    {
                        try
                        {
                            if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) { skippedLinks++; continue; }
                            if (SupportedExtensions.Contains(Path.GetExtension(file)))
                            {
                                output.Add(file);
                                if (output.Count > MaxFiles) return output;
                            }
                        }
                        catch { inaccessible++; }
                    }
                }
                catch (Exception ex) { inaccessible++; Geode.Core.Log.Warn("无法访问配置目录：" + dir + "；" + ex.Message); }
            }
            return output;
        }

        private static object TargetJson(ConfigurationTarget target)
        {
            return new Dictionary<string, object> { { "key", target.Key }, { "id", target.Id }, { "name", target.Name }, { "gameDir", target.GameDir },
                { "storageRoot", target.StorageRoot ?? "" }, { "mcVersion", target.McVersion }, { "loader", target.Loader }, { "loaderVersion", target.LoaderVersion },
                { "configExists", Directory.Exists(ConfigRoot(target.GameDir)) } };
        }

        private static object ModJson(ModConfigMod mod)
        {
            return new Dictionary<string, object> { { "id", mod.Id }, { "name", mod.Name }, { "version", mod.Version }, { "fileName", mod.FileName } };
        }

        private static List<ModConfigProfileData> ReadProfiles(string root)
        {
            var result = new List<ModConfigProfileData>(); if (!Directory.Exists(root)) return result;
            foreach (string dir in Directory.EnumerateDirectories(root))
            {
                try
                {
                    if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0 || Path.GetFileName(dir).StartsWith(".", StringComparison.Ordinal)) continue;
                    string path = Path.Combine(dir, "profile.json"); if (File.Exists(path)) result.Add(ReadProfile(path));
                }
                catch (Exception ex) { Geode.Core.Log.Warn("忽略无效的模组配置预设：" + dir + "；" + ex.Message); }
            }
            return result.OrderByDescending(p => p.UpdatedAt).ToList();
        }

        private static ModConfigProfileData ReadProfile(string path)
        {
            if (!File.Exists(path)) throw new FileNotFoundException("找不到模组配置预设。", path);
            EnsureNoReparseBelow(Path.GetDirectoryName(path), path);
            if (new FileInfo(path).Length > 8 * 1024 * 1024) throw new InvalidDataException("预设元数据异常：文件过大。");
            var data = Json.Obj(Json.Parse(File.ReadAllText(path, Encoding.UTF8)));
            if (data == null || Json.Str(Json.Pick(data, "format")) != "pel-modconfig-1") throw new InvalidDataException("预设格式无效或版本不受支持。");
            var profile = new ModConfigProfileData
            {
                Name = CleanName(Json.Str(Json.Pick(data, "name"))), SourceId = Json.Str(Json.Pick(data, "sourceId"), ""),
                SourceKey = Json.Str(Json.Pick(data, "sourceKey"), ""), SourceName = Json.Str(Json.Pick(data, "sourceName"), "未知实例"),
                SourceGameDir = Json.Str(Json.Pick(data, "sourceGameDir"), ""), McVersion = Json.Str(Json.Pick(data, "mcVersion"), ""),
                Loader = Json.Str(Json.Pick(data, "loader"), ""), LoaderVersion = Json.Str(Json.Pick(data, "loaderVersion"), ""),
                CreatedAt = Json.Long(Json.Pick(data, "createdAt")), UpdatedAt = Json.Long(Json.Pick(data, "updatedAt")),
            };
            var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (object raw in Json.Arr(Json.Pick(data, "files")))
            {
                var row = Json.Obj(raw); if (row == null) continue;
                string relative = NormalizeRelativePath(Json.Str(Json.Pick(row, "relativePath")));
                if (!seenPaths.Add(relative)) throw new InvalidDataException("预设包含重复配置路径：" + relative);
                profile.Files.Add(new ModConfigFile { RelativePath = relative, ModId = Json.Str(Json.Pick(row, "modId"), ""),
                    ModName = Json.Str(Json.Pick(row, "modName"), "未识别配置"), ModVersion = Json.Str(Json.Pick(row, "modVersion"), ""),
                    Length = Json.Long(Json.Pick(row, "length")), Sha256 = Json.Str(Json.Pick(row, "sha256"), ""), ModifiedAt = Json.Long(Json.Pick(row, "modifiedAt")) });
                if (profile.Files.Count > MaxFiles) throw new InvalidDataException("预设包含过多文件。");
            }
            if (profile.Files.Count == 0) throw new InvalidDataException("预设不包含配置文件。");
            return profile;
        }

        private static object ProfileJson(ModConfigProfileData profile, bool includeFiles)
        {
            var result = ProfileObject(profile);
            if (!includeFiles) result.Remove("files");
            return result;
        }

        private static Dictionary<string, object> ProfileObject(ModConfigProfileData p)
        {
            return new Dictionary<string, object>
            {
                { "format", "pel-modconfig-1" }, { "name", p.Name }, { "sourceId", p.SourceId }, { "sourceKey", p.SourceKey },
                { "sourceName", p.SourceName }, { "sourceGameDir", p.SourceGameDir }, { "mcVersion", p.McVersion },
                { "loader", p.Loader }, { "loaderVersion", p.LoaderVersion }, { "createdAt", p.CreatedAt }, { "updatedAt", p.UpdatedAt },
                { "files", p.Files.Select(f => (object)new Dictionary<string, object>
                    { { "relativePath", f.RelativePath }, { "modId", f.ModId }, { "modName", f.ModName }, { "modVersion", f.ModVersion },
                      { "length", f.Length }, { "sha256", f.Sha256 }, { "modifiedAt", f.ModifiedAt } }).ToArray() },
            };
        }

        private static string ProfilePath(string root, string name)
        {
            string path = Path.GetFullPath(Path.Combine(root, CleanName(name)));
            if (!IsInside(root, path)) throw new InvalidOperationException("预设存储路径无效。");
            return path;
        }

        private static void EnsureProfileStore()
        {
            string root = Path.GetFullPath(ProfilesDir);
            Directory.CreateDirectory(root);
            string parent = Path.GetDirectoryName(root);
            if (string.IsNullOrEmpty(parent)) throw new IOException("模组配置预设存储路径无效。");
            EnsureNoReparseBelow(parent, root);
        }

        private static string ProfileFilePath(string profileRoot, string relative)
        {
            string normalized = NormalizeRelativePath(relative);
            string path = Path.GetFullPath(Path.Combine(profileRoot, "files", normalized.Replace('/', Path.DirectorySeparatorChar)));
            if (!IsInside(Path.Combine(profileRoot, "files"), path)) throw new InvalidOperationException("预设文件路径超出存储范围。");
            return path;
        }

        private static string ResolveProfileFile(string profileRoot, string relative) { return ProfileFilePath(profileRoot, relative); }
        private static string ConfigRoot(string gameDir) { return Path.GetFullPath(Path.Combine(gameDir, "config")); }

        private static string ResolveConfigPath(string configRoot, string relative)
        {
            string normalized = NormalizeRelativePath(relative);
            string path = Path.GetFullPath(Path.Combine(configRoot, normalized.Replace('/', Path.DirectorySeparatorChar)));
            if (!IsInside(configRoot, path)) throw new InvalidOperationException("配置文件路径超出了 config 目录。");
            return path;
        }

        private static string NormalizeRelativePath(string path)
        {
            string value = (path ?? "").Replace('\\', '/');
            if (string.IsNullOrWhiteSpace(value) || value.StartsWith("/", StringComparison.Ordinal) || value.IndexOf(':') >= 0 || value.IndexOf('\0') >= 0)
                throw new InvalidOperationException("配置相对路径无效。");
            string[] parts = value.Split('/');
            if (parts.Length == 0 || parts.Any(part => part.Length == 0 || part == "." || part == ".." || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
                throw new InvalidOperationException("配置相对路径包含无效目录名。");
            string normalized = string.Join("/", parts);
            if (!SupportedExtensions.Contains(Path.GetExtension(normalized))) throw new InvalidOperationException("不支持的配置文件格式：" + normalized);
            return normalized;
        }

        private static string RelativeTo(string root, string path)
        {
            string normalizedRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            string full = Path.GetFullPath(path);
            if (!full.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("扫描结果不在 config 目录内。");
            return full.Substring(normalizedRoot.Length).Replace(Path.DirectorySeparatorChar, '/');
        }

        private static bool IsInside(string root, string path)
        {
            string normalized = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            return Path.GetFullPath(path).StartsWith(normalized, StringComparison.OrdinalIgnoreCase);
        }

        private static void EnsureNoReparsePath(string gameDir, string relative)
        {
            string root = Path.GetFullPath(gameDir); string path = Path.GetFullPath(Path.Combine(root, relative));
            if (!IsInside(root, path)) throw new InvalidOperationException("文件路径超出游戏实例目录。");
            for (var ancestor = new DirectoryInfo(root); ancestor != null; ancestor = ancestor.Parent)
                if (ancestor.Exists && (ancestor.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("游戏实例路径包含重定向目录，出于安全考虑已停止操作：" + ancestor.FullName);
            string rel = path.Substring(root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Length).TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string cursor = root;
            foreach (string part in rel.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries))
            {
                cursor = Path.Combine(cursor, part);
                if (File.Exists(cursor) || Directory.Exists(cursor))
                    if ((File.GetAttributes(cursor) & FileAttributes.ReparsePoint) != 0) throw new IOException("遇到重定向文件/目录，出于安全考虑已停止操作：" + cursor);
            }
        }

        private static void EnsureNoReparseBelow(string trustedRoot, string path)
        {
            string root = Path.GetFullPath(trustedRoot), full = Path.GetFullPath(path);
            if (!IsInside(root, full)) throw new InvalidOperationException("文件路径超出了受信任的预设目录。");
            if (Directory.Exists(root) && (File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("预设目录是重定向目录，已停止访问：" + root);
            string relative = full.Substring(root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Length).TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string cursor = root;
            foreach (string part in relative.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries))
            {
                cursor = Path.Combine(cursor, part);
                if (File.Exists(cursor) || Directory.Exists(cursor))
                    if ((File.GetAttributes(cursor) & FileAttributes.ReparsePoint) != 0) throw new IOException("预设文件包含重定向路径，已停止访问：" + cursor);
            }
        }

        private static byte[] ReadLimited(string path, long limit)
        {
            var info = new FileInfo(path); if (!info.Exists) throw new FileNotFoundException("配置文件不存在。", path);
            if (info.Length > limit) throw new InvalidDataException("文件超过允许大小：" + path);
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                if (stream.Length > limit) throw new InvalidDataException("文件超过允许大小：" + path);
                using (var output = new MemoryStream()) { stream.CopyTo(output); if (output.Length > limit) throw new InvalidDataException("文件超过允许大小：" + path); return output.ToArray(); }
            }
        }

        private static string Sha256(byte[] bytes)
        {
            using (var sha = SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
        }

        private static string CleanName(string input)
        {
            string name = (input ?? "").Trim();
            if (name.Length == 0) throw new InvalidOperationException("请输入预设名称。");
            if (name.Length > 80 || name == "." || name == ".." || name.EndsWith(".", StringComparison.Ordinal) || name.EndsWith(" ", StringComparison.Ordinal)
                || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.IndexOf('/') >= 0 || name.IndexOf('\\') >= 0)
                throw new InvalidOperationException("预设名称包含不支持的文件名字符。");
            string stem = name.Split('.')[0];
            if (new[] { "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9" }.Contains(stem, StringComparer.OrdinalIgnoreCase))
                throw new InvalidOperationException("预设名称是 Windows 保留设备名，请换一个名称。");
            return name;
        }

        private static string SafeStem(string value)
        {
            string result = string.IsNullOrWhiteSpace(value) ? "instance" : value;
            foreach (char c in Path.GetInvalidFileNameChars()) result = result.Replace(c, '_');
            result = result.Replace(Path.DirectorySeparatorChar, '_').Replace(Path.AltDirectorySeparatorChar, '_');
            return result.Length > 48 ? result.Substring(0, 48) : result;
        }

        private static string Display(string value) { return string.IsNullOrWhiteSpace(value) ? "未知" : value; }

        private static void WriteNewFile(string path, byte[] contents)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { stream.Write(contents, 0, contents.Length); stream.Flush(true); }
        }

        private static void WriteJsonAtomic(string path, object value) { WriteAtomic(path, Encoding.UTF8.GetBytes(Json.Stringify(value))); }

        private static void WriteAtomic(string path, byte[] contents)
        {
            string temp = path + ".pel-tmp-" + Guid.NewGuid().ToString("N");
            try { WriteNewFile(temp, contents); CommitTemp(temp, path); temp = null; }
            finally { try { if (!string.IsNullOrEmpty(temp) && File.Exists(temp)) File.Delete(temp); } catch { } }
        }

        private static void CommitTemp(string temp, string destination)
        {
            if (!File.Exists(destination)) { File.Move(temp, destination); return; }
            try { File.Replace(temp, destination, null); }
            catch (PlatformNotSupportedException) { ReplaceWithRollbackMove(temp, destination); }
            catch (IOException) { ReplaceWithRollbackMove(temp, destination); }
        }

        private static void ReplaceWithRollbackMove(string temp, string destination)
        {
            string previous = destination + ".pel-previous-" + Guid.NewGuid().ToString("N"); File.Move(destination, previous);
            try { File.Move(temp, destination); try { File.Delete(previous); } catch { } }
            catch { try { if (!File.Exists(destination) && File.Exists(previous)) File.Move(previous, destination); } catch { } throw; }
        }

        private static void DeleteTreeWithoutFollowingLinks(string path)
        {
            if (!Directory.Exists(path)) return;
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) { Directory.Delete(path, false); return; }
            foreach (string file in Directory.EnumerateFiles(path))
            {
                if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) File.Delete(file); else File.Delete(file);
            }
            foreach (string dir in Directory.EnumerateDirectories(path)) DeleteTreeWithoutFollowingLinks(dir);
            Directory.Delete(path, false);
        }
    }
}
