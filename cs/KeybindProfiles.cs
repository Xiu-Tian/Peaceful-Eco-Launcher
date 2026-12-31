using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Pel
{
    /// <summary>Exact-byte options.txt presets with backups and atomic destination replacement.</summary>
    internal static class KeybindProfiles
    {
        private sealed class ApplyItem
        {
            public ConfigurationTarget Target;
            public string Destination;
            public string TempPath;
            public string BackupPath;
            public byte[] Original;
            public bool HadOriginal;
            public bool Committed;
        }

        private static string ProfilesDir { get { return Path.Combine(Store.AppDir, "KeybindProfiles"); } }

        public static object List()
        {
            var profilesDir = ProfilesDir;
            Directory.CreateDirectory(profilesDir);
            var profiles = Directory.GetFiles(profilesDir, "*.txt", SearchOption.TopDirectoryOnly)
                .Select(path => new FileInfo(path))
                .Where(file => file.Exists)
                .OrderByDescending(file => file.LastWriteTimeUtc)
                .Select(file => (object)new Dictionary<string, object>
                {
                    { "name", Path.GetFileNameWithoutExtension(file.Name) },
                    { "bytes", file.Length },
                    { "updatedAt", new DateTimeOffset(file.LastWriteTimeUtc).ToUnixTimeMilliseconds() },
                }).ToList();

            var versions = ConfigurationTargets.ReadAll().Select(target => (object)new Dictionary<string, object>
            {
                { "id", target.Id }, { "key", target.Key }, { "name", target.Name },
                { "storageRoot", target.StorageRoot }, { "gameDir", target.GameDir }, { "loader", target.Loader },
                { "optionsExists", File.Exists(Path.Combine(target.GameDir, "options.txt")) },
            }).ToList();
            return new Dictionary<string, object>
            {
                { "profiles", profiles }, { "versions", versions }, { "directory", profilesDir },
            };
        }

        public static object Save(Dictionary<string, object> body)
        {
            string key = Json.Str(Json.Pick(body, "sourceKey"));
            string name = CleanName(Json.Str(body != null && body.ContainsKey("name") ? body["name"] : null));
            var target = ConfigurationTargets.ReadAll()
                .FirstOrDefault(item => string.Equals(item.Key, key, StringComparison.OrdinalIgnoreCase));
            if (target == null) throw new InvalidOperationException("来源游戏实例不存在或尚未安装，请刷新列表。");
            string source = Path.Combine(target.GameDir, "options.txt");
            if (!File.Exists(source))
                throw new InvalidOperationException("未找到该版本的 options.txt。请先启动一次游戏，再保存键位配置。");

            lock (Launcher.OptionsGate)
            {
                byte[] contents;
                try { contents = File.ReadAllBytes(source); }
                catch (Exception ex) { throw new IOException("无法读取游戏设置文件：" + source + "；" + ex.Message, ex); }
                Directory.CreateDirectory(ProfilesDir);
                string destination = ProfilePath(ProfilesDir, name);
                if (File.Exists(destination)) throw new InvalidOperationException("已有同名配置，请换一个名称或先删除旧配置。");
                WriteNewFile(destination, contents);
            }
            return new Dictionary<string, object> { { "name", name }, { "directory", ProfilesDir } };
        }

        public static object ImportFile(string sourcePath)
        {
            if (string.IsNullOrWhiteSpace(sourcePath)) throw new InvalidOperationException("没有选择配置文件。");
            string source = Path.GetFullPath(sourcePath);
            if (!File.Exists(source)) throw new FileNotFoundException("找不到所选配置文件。", source);
            if (!string.Equals(Path.GetExtension(source), ".txt", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("键位配置文件必须是 .txt 格式（Minecraft options.txt）。");
            var info = new FileInfo(source);
            if (info.Length == 0) throw new InvalidDataException("所选配置文件为空。");
            if (info.Length > 16L * 1024 * 1024) throw new InvalidDataException("配置文件过大，无法导入（上限 16 MB）。");

            byte[] contents = File.ReadAllBytes(source);
            string name = CleanName(Path.GetFileNameWithoutExtension(source));
            Directory.CreateDirectory(ProfilesDir);
            string destination = ProfilePath(ProfilesDir, name);
            lock (Launcher.OptionsGate)
            {
                if (File.Exists(destination)) throw new InvalidOperationException("已有同名配置「" + name + "」，请先重命名现有配置或选择其他文件名。");
                WriteNewFile(destination, contents);
            }
            return new Dictionary<string, object> { { "name", name }, { "directory", ProfilesDir } };
        }

        public static object Rename(Dictionary<string, object> body)
        {
            string oldName = CleanName(Json.Str(body != null && body.ContainsKey("name") ? body["name"] : null));
            string newName = CleanName(Json.Str(body != null && body.ContainsKey("newName") ? body["newName"] : null));
            lock (Launcher.OptionsGate)
            {
                Directory.CreateDirectory(ProfilesDir);
                string source = ProfilePath(ProfilesDir, oldName);
                string destination = ProfilePath(ProfilesDir, newName);
                if (!File.Exists(source)) throw new FileNotFoundException("找不到要重命名的配置：" + oldName);
                if (string.Equals(oldName, newName, StringComparison.Ordinal))
                    return new Dictionary<string, object> { { "name", newName } };
                if (!string.Equals(source, destination, StringComparison.OrdinalIgnoreCase) && File.Exists(destination))
                    throw new InvalidOperationException("已有同名配置，请使用其他名称。");

                if (string.Equals(source, destination, StringComparison.OrdinalIgnoreCase))
                {
                    string temp = source + ".rename-" + Guid.NewGuid().ToString("N");
                    File.Move(source, temp);
                    try { File.Move(temp, destination); }
                    catch { if (File.Exists(temp) && !File.Exists(source)) File.Move(temp, source); throw; }
                }
                else File.Move(source, destination);
            }
            return new Dictionary<string, object> { { "name", newName } };
        }

        public static object Delete(Dictionary<string, object> body)
        {
            string name = CleanName(Json.Str(body != null && body.ContainsKey("name") ? body["name"] : null));
            lock (Launcher.OptionsGate)
            {
                string path = ProfilePath(ProfilesDir, name);
                if (!File.Exists(path)) throw new FileNotFoundException("找不到要删除的配置：" + name);
                File.Delete(path);
            }
            return new Dictionary<string, object> { { "deleted", true }, { "name", name } };
        }

        public static object Apply(Dictionary<string, object> body)
        {
            if (!Json.Bool(body != null && body.ContainsKey("confirmed") ? body["confirmed"] : null))
                throw new InvalidOperationException("请先确认覆盖将同时替换画面、声音、语言等游戏设置。");
            string profileName = CleanName(Json.Str(body != null && body.ContainsKey("profile") ? body["profile"] : null));
            bool all = Json.Bool(body != null && body.ContainsKey("all") ? body["all"] : null);
            string targetKey = Json.Str(Json.Pick(body, "targetKey"));
            var available = ConfigurationTargets.ReadAll();
            var targets = all
                ? available
                : available.Where(target => string.Equals(target.Key, targetKey, StringComparison.OrdinalIgnoreCase)).ToList();
            if (targets.Count == 0) throw new InvalidOperationException(all ? "没有可应用配置的已安装版本。" : "目标游戏版本不存在或尚未安装。");

            lock (Launcher.OptionsGate)
            {
                var blocked = targets.Where(ConfigurationTargets.IsRunning)
                    .Select(target => target.Name + " · " + target.StorageRoot).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                if (blocked.Count > 0)
                    throw new InvalidOperationException("以下版本正在运行，已取消覆盖：" + string.Join("、", blocked));

                return ApplyFiles(ProfilesDir, profileName, targets);
            }
        }

        // Kept independent from launcher state so file behavior can be exercised against temp directories.
        internal static object ApplyFiles(string profilesDir, string profileName, IList<ConfigurationTarget> targets)
        {
            string profilePath = ProfilePath(profilesDir, CleanName(profileName));
            if (!File.Exists(profilePath)) throw new FileNotFoundException("找不到键位配置：" + profileName);
            byte[] contents = File.ReadAllBytes(profilePath);
            var unique = targets
                .Where(target => target != null && !string.IsNullOrWhiteSpace(target.GameDir))
                .GroupBy(target => Path.GetFullPath(target.GameDir), StringComparer.OrdinalIgnoreCase)
                .Select(group => group.First()).ToList();
            if (unique.Count == 0) throw new InvalidOperationException("没有有效的游戏目录可应用配置。");

            var items = new List<ApplyItem>();
            try
            {
                foreach (var target in unique)
                {
                    string gameDir = Path.GetFullPath(target.GameDir);
                    string destination = Path.Combine(gameDir, "options.txt");
                    if (Directory.Exists(destination)) throw new IOException("目标 options.txt 是一个目录：" + destination);
                    Directory.CreateDirectory(gameDir);
                    var item = new ApplyItem { Target = target, Destination = destination, HadOriginal = File.Exists(destination) };
                    if (item.HadOriginal) item.Original = File.ReadAllBytes(destination);
                    items.Add(item);
                }

                // Create every backup and staging file before changing any destination.
                Directory.CreateDirectory(BackupsDirFor(profilesDir));
                foreach (var item in items)
                {
                    if (item.HadOriginal)
                    {
                        string stem = SafeStem(item.Target.Id);
                        string stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff");
                        item.BackupPath = Path.Combine(BackupsDirFor(profilesDir), stamp + "_" + stem + "_" + Guid.NewGuid().ToString("N") + ".options.txt");
                        WriteNewFile(item.BackupPath, item.Original);
                    }
                    item.TempPath = Path.Combine(Path.GetDirectoryName(item.Destination), ".pel-options-" + Guid.NewGuid().ToString("N") + ".tmp");
                    WriteNewFile(item.TempPath, contents);
                }

                foreach (var item in items)
                {
                    CommitTemp(item.TempPath, item.Destination);
                    item.TempPath = null;
                    item.Committed = true;
                }
            }
            catch (Exception ex)
            {
                // Restore already-committed destinations if a later target fails.
                foreach (var item in items.Where(entry => entry.Committed).Reverse())
                {
                    try
                    {
                        if (item.HadOriginal) WriteAtomic(item.Destination, item.Original);
                        else if (File.Exists(item.Destination)) File.Delete(item.Destination);
                    }
                    catch { /* The external backup remains available if rollback itself is blocked. */ }
                }
                foreach (var item in items)
                    try { if (!string.IsNullOrEmpty(item.TempPath) && File.Exists(item.TempPath)) File.Delete(item.TempPath); } catch { }
                throw new IOException("应用键位配置失败，原始文件已尽力恢复；请查看 PEL\\KeybindProfiles\\Backups 中的备份。" + Environment.NewLine + ex.Message, ex);
            }

            return new Dictionary<string, object>
            {
                { "applied", items.Count },
                { "targets", items.Select(item => item.Target.Name).ToArray() },
                { "backups", items.Where(item => !string.IsNullOrEmpty(item.BackupPath)).Select(item => item.BackupPath).ToArray() },
            };
        }

        private static string BackupsDirFor(string profilesDir) { return Path.Combine(profilesDir, "Backups"); }

        private static string CleanName(string input)
        {
            string name = (input ?? "").Trim();
            if (name.Length == 0) throw new InvalidOperationException("请输入配置名称。");
            if (name.Length > 80) throw new InvalidOperationException("配置名称不能超过 80 个字符。");
            if (name == "." || name == ".." || name.EndsWith(".", StringComparison.Ordinal) || name.EndsWith(" ", StringComparison.Ordinal)
                || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.IndexOf('/') >= 0 || name.IndexOf('\\') >= 0)
                throw new InvalidOperationException("配置名称包含不支持的文件名字符。");
            string deviceStem = name.Split('.')[0];
            if (new[] { "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9" }
                .Contains(deviceStem, StringComparer.OrdinalIgnoreCase))
                throw new InvalidOperationException("该名称是 Windows 保留设备名，请换一个名称。");
            return name;
        }

        private static string ProfilePath(string profilesDir, string name)
        {
            string clean = CleanName(name);
            string path = Path.GetFullPath(Path.Combine(profilesDir, clean + ".txt"));
            string root = Path.GetFullPath(profilesDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("配置路径无效。");
            return path;
        }

        private static string SafeStem(string value)
        {
            string stem = string.IsNullOrWhiteSpace(value) ? "version" : value;
            foreach (char c in Path.GetInvalidFileNameChars()) stem = stem.Replace(c, '_');
            stem = stem.Replace(Path.DirectorySeparatorChar, '_').Replace(Path.AltDirectorySeparatorChar, '_');
            return stem.Length > 48 ? stem.Substring(0, 48) : stem;
        }

        private static void WriteNewFile(string path, byte[] contents)
        {
            string directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(contents, 0, contents.Length);
                stream.Flush(true);
            }
        }

        private static void WriteAtomic(string destination, byte[] contents)
        {
            string directory = Path.GetDirectoryName(destination);
            Directory.CreateDirectory(directory);
            string temp = Path.Combine(directory, ".pel-options-" + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                WriteNewFile(temp, contents);
                CommitTemp(temp, destination);
                temp = null;
            }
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
            string previous = destination + ".pel-previous-" + Guid.NewGuid().ToString("N");
            File.Move(destination, previous);
            try
            {
                File.Move(temp, destination);
                try { File.Delete(previous); } catch { }
            }
            catch
            {
                try { if (!File.Exists(destination) && File.Exists(previous)) File.Move(previous, destination); } catch { }
                throw;
            }
        }
    }
}
