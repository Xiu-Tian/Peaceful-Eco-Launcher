using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Pel
{
    internal static class VersionLifecycle
    {
        // Java treats a semicolon inside a quoted Windows classpath as a separator as well.
        // Validate only destinations and launch inputs so existing instances can still be renamed.
        internal static string LaunchPathError(string path)
        {
            if (path.Contains(";")) return "Java 启动路径不能包含英文分号（;），请修改实例名称或游戏目录：" + path;
            // On Windows, Java's native paths use the system code page, not file.encoding.
            // .NET Framework's Default is the process ANSI code page (including UTF-8 mode).
            var encoding = Encoding.Default;
            if (!string.Equals(path, encoding.GetString(encoding.GetBytes(path)), StringComparison.Ordinal))
                return "当前系统编码（" + encoding.CodePage + "）无法完整表示 Java 启动路径，请修改实例名称或游戏目录：" + path;
            return null;
        }

        internal static void RequireLaunchPath(string path)
        {
            string error = LaunchPathError(path);
            if (error != null) throw new InvalidOperationException(error);
        }

        internal static void RequireInstanceName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) throw new InvalidOperationException("请输入新的实例名称");
            if (name.Length > 100) throw new InvalidOperationException("实例名称不能超过 100 个字符");
            if (name == "." || name == ".." || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
                || name.EndsWith(".", StringComparison.Ordinal) || name.EndsWith(" ", StringComparison.Ordinal))
                throw new InvalidOperationException("实例名称不能包含 Windows 文件夹不支持的字符，也不能以空格或句点结尾");
            string deviceName = name.Split('.')[0].TrimEnd(' ').ToUpperInvariant();
            if (deviceName == "CON" || deviceName == "PRN" || deviceName == "AUX" || deviceName == "NUL"
                || System.Text.RegularExpressions.Regex.IsMatch(deviceName, @"^(COM|LPT)[1-9]$"))
                throw new InvalidOperationException("这个名称是 Windows 保留设备名，请换一个实例名称");
        }

        // File.Move / File.Replace and CreateDirectory still use legacy Win32 limits here.
        internal static void RequirePathLength(string path, bool directory = false)
        {
            if (path.Length >= (directory ? 248 : 260))
                throw new InvalidOperationException("实例路径过长，请缩短实例名称或选择更短的游戏目录：" + path);
        }

        internal static void RequireInstanceDirectory(string directory, string id)
        {
            RequireLaunchPath(directory);
            // The .json path also covers the one-character-shorter .jar path.
            RequirePathLength(Path.Combine(directory, id + ".json"));
            RequirePathLength(Path.Combine(directory, "natives", "java"), directory: true);
        }

        internal static void RequireInstanceTarget(string root, string id)
            => RequireInstanceDirectory(Path.Combine(root, "versions", id), id);

        internal static string CheckedDirectory(Settings settings, string id)
        {
            return CheckedDirectory(settings, id, LibraryFolders.FolderId(id));
        }

        internal static string CheckedDirectory(Settings settings, string id, string folderId)
        {
            string root = Path.GetFullPath(Store.VersionsDir(settings)).TrimEnd(Path.DirectorySeparatorChar);
            string path = Path.GetFullPath(LibraryFolders.VersionDirectory(settings, id, folderId));
            if (string.IsNullOrEmpty(id) || !path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                || (Directory.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0))
                throw new IOException("无效的版本目录：" + id);
            return path;
        }

        internal static Dictionary<string, Dictionary<string, object>> ReadAll(Settings settings)
        {
            var result = new Dictionary<string, Dictionary<string, object>>(StringComparer.OrdinalIgnoreCase);
            foreach (string dir in Store.VersionDirectories(settings))
            {
                string id = Path.GetFileName(dir);
                string file = Path.Combine(dir, id + ".json");
                if (!File.Exists(file)) continue;
                // Do not guess that a dependency is unused when its config is unreadable.
                var data = Json.Obj(Json.Parse(File.ReadAllText(file, Encoding.UTF8)));
                if (data == null) throw new IOException("无法检查版本依赖：" + file);
                result[id] = data;
            }
            return result;
        }

        internal static bool HasReference(Dictionary<string, object> data, string id)
        {
            return new[] { "inheritsFrom", "jar" }.Any(key => data.ContainsKey(key)
                && string.Equals(Json.Str(data[key]), id, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>收集版本的完整父链，实例扁平化后可清理不再被引用的基础版和加载器中间目录。</summary>
        internal static HashSet<string> Dependencies(Dictionary<string, Dictionary<string, object>> graph, string id)
        {
            var dependencies = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var pending = new Queue<string>();
            pending.Enqueue(id);
            while (pending.Count > 0)
            {
                string current = pending.Dequeue();
                if (!visited.Add(current)) continue;
                Dictionary<string, object> data;
                if (!graph.TryGetValue(current, out data)) continue;
                foreach (string key in new[] { "inheritsFrom", "jar" })
                {
                    string parent = Json.Str(data.ContainsKey(key) ? data[key] : null);
                    if (string.IsNullOrWhiteSpace(parent) || string.Equals(parent, current, StringComparison.OrdinalIgnoreCase)) continue;
                    if (dependencies.Add(parent)) pending.Enqueue(parent);
                }
            }
            dependencies.Remove(id);
            return dependencies;
        }

        /// <summary>收集整合包继承链中的 PEL 加载器中间配置；原版基础版本不属于清理候选。</summary>
        internal static HashSet<string> LoaderDependencies(Dictionary<string, Dictionary<string, object>> graph, string id)
        {
            var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var pending = new Queue<string>();
            pending.Enqueue(id);
            while (pending.Count > 0)
            {
                string current = pending.Dequeue();
                if (!visited.Add(current)) continue;
                Dictionary<string, object> data;
                if (!graph.TryGetValue(current, out data)) continue;

                if (!string.Equals(current, id, StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(Json.Str(Pel.VersionBranding.Read(data, Pel.VersionBranding.Loader)))
                    && string.IsNullOrWhiteSpace(Json.Str(Pel.VersionBranding.Read(data, Pel.VersionBranding.Modpack))))
                    candidates.Add(current);

                foreach (string key in new[] { "inheritsFrom", "jar" })
                {
                    string parent = Json.Str(data.ContainsKey(key) ? data[key] : null);
                    if (!string.IsNullOrWhiteSpace(parent)) pending.Enqueue(parent);
                }
            }
            return candidates;
        }

        internal static void RemoveUnused(Settings settings, IEnumerable<string> candidates)
        {
            var pending = new HashSet<string>(candidates, StringComparer.OrdinalIgnoreCase);
            bool changed;
            do
            {
                changed = false;
                var all = ReadAll(settings);
                foreach (string id in pending.ToArray())
                {
                    Dictionary<string, object> own;
                    if (Instances.Find(id) != null || (all.TryGetValue(id, out own) && Json.Str(own.ContainsKey("type") ? own["type"] : null) == "instance")
                        || all.Any(kv => !string.Equals(kv.Key, id, StringComparison.OrdinalIgnoreCase)
                        && HasReference(kv.Value, id))) continue;
                    string dir = CheckedDirectory(settings, id);
                    if (!Directory.Exists(dir)) { pending.Remove(id); continue; }
                    // Helpers contain only launch files. Preserve any directory carrying user data.
                    if (Directory.GetFiles(dir).Any(f => !f.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                        && !f.EndsWith(".jar", StringComparison.OrdinalIgnoreCase) && Path.GetFileName(f) != ".installing")) continue;
                    if (Directory.GetDirectories(dir).Any(d => !string.Equals(Path.GetFileName(d), "natives", StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(Path.GetFileName(d), id + "-natives", StringComparison.OrdinalIgnoreCase))) continue;
                    Directory.Delete(dir, true);
                    LibraryFolders.RemoveVersion(id);
                    pending.Remove(id);
                    changed = true;
                }
            } while (changed);
        }

        /// <summary>
        /// Collect the same safe-to-remove loader helper directories without deleting them.
        /// The main instance is treated as already removed so callers can stage all directories
        /// together and perform the actual cleanup on a background worker.
        /// </summary>
        internal static List<string> CollectUnused(Settings settings, IEnumerable<string> candidates, string removedVersionId)
        {
            var pending = new HashSet<string>(candidates ?? Enumerable.Empty<string>(), StringComparer.OrdinalIgnoreCase);
            var collected = new List<string>();
            bool changed;
            do
            {
                changed = false;
                var all = ReadAll(settings);
                foreach (string id in pending.ToArray())
                {
                    Dictionary<string, object> own;
                    if (Instances.Find(id) != null || (all.TryGetValue(id, out own)
                        && Json.Str(own.ContainsKey("type") ? own["type"] : null) == "instance")) continue;
                    if (all.Any(kv => !string.Equals(kv.Key, id, StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(kv.Key, removedVersionId, StringComparison.OrdinalIgnoreCase)
                        && !collected.Contains(kv.Key, StringComparer.OrdinalIgnoreCase)
                        && HasReference(kv.Value, id))) continue;

                    string dir = CheckedDirectory(settings, id);
                    if (!Directory.Exists(dir)) { pending.Remove(id); continue; }
                    // Helpers contain only launch files. Preserve any directory carrying user data.
                    if (Directory.GetFiles(dir).Any(f => !f.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                        && !f.EndsWith(".jar", StringComparison.OrdinalIgnoreCase) && Path.GetFileName(f) != ".installing")) continue;
                    if (Directory.GetDirectories(dir).Any(d => !string.Equals(Path.GetFileName(d), "natives", StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(Path.GetFileName(d), id + "-natives", StringComparison.OrdinalIgnoreCase))) continue;

                    collected.Add(id);
                    pending.Remove(id);
                    changed = true;
                }
            } while (changed);
            return collected;
        }

        internal static async Task FlattenAsync(string id, Settings settings, bool markInstance = true)
        {
            using var performance = Geode.Core.DownloadPerformance.Measure("install.flatten-instance");
            string dir = CheckedDirectory(settings, id);
            string jsonPath = Path.Combine(dir, id + ".json");
            string tempPath = jsonPath + ".tmp-" + Guid.NewGuid().ToString("N");
            RequirePathLength(tempPath);
            var resolved = await McVersion.ResolveAsync(id).ConfigureAwait(false);
            string jar = Path.Combine(dir, id + ".jar");
            var data = new Dictionary<string, object>(resolved.Data);
            string jarId = Json.Str(Json.Pick(data, "jar"));
            if (!string.IsNullOrWhiteSpace(jarId) && !string.Equals(jarId, id, StringComparison.OrdinalIgnoreCase))
            {
                if (jarId == "." || jarId == ".." || jarId.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                    throw new IOException("无效的游戏核心引用：" + jarId);
                string referencedJar = Path.Combine(CheckedDirectory(settings, jarId), jarId + ".jar");
                if (!File.Exists(referencedJar) || new FileInfo(referencedJar).Length == 0
                    || (File.GetAttributes(referencedJar) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("无法独立化实例，缺少版本明确引用的游戏核心：" + jarId);
                File.Copy(referencedJar, jar, true);
            }
            if (!File.Exists(jar) || new FileInfo(jar).Length == 0)
                throw new IOException("实例缺少独立的游戏核心：" + id);

            if (!string.IsNullOrWhiteSpace(jarId))
            {
                // A patched/replaced client must not be repaired with the original Mojang JAR.
                var downloads = Json.Obj(Json.Pick(data, "downloads"));
                var client = Json.Obj(Json.Pick(downloads, "client"));
                if (client != null)
                {
                    string sha1 = Json.Str(Json.Pick(client, "sha1"));
                    if (string.IsNullOrWhiteSpace(sha1) || !Geode.Core.U.FileSha1Matches(jar, sha1))
                    {
                        var localDownloads = new Dictionary<string, object>(downloads);
                        localDownloads.Remove("client");
                        data["downloads"] = localDownloads;
                    }
                }
            }
            data["id"] = id;
            if (markInstance) data["type"] = "instance";
            data.Remove("inheritsFrom");
            data.Remove("jar");
            try
            {
                File.WriteAllText(tempPath, Json.Stringify(data), new UTF8Encoding(false));
                if (File.Exists(jsonPath)) File.Replace(tempPath, jsonPath, null);
                else File.Move(tempPath, jsonPath);
            }
            finally
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            }
        }
    }
}
