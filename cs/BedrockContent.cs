using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.IO.Compression;

namespace Pel
{
    /// <summary>Discover local content and export world backups; Minecraft handles imports via Windows file associations.</summary>
    internal static class BedrockContent
    {
        internal static readonly IList<string> ImportExtensions =
            Array.AsReadOnly(new[] { ".mcpack", ".mcaddon", ".mcworld", ".mctemplate" });

        internal static bool IsImportExtension(string extension) =>
            ImportExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase);

        internal static void OpenFile(string path)
        {
            string file = Path.GetFullPath(path);
            if (!IsImportExtension(Path.GetExtension(file)))
                throw new InvalidDataException("仅支持 .mcpack、.mcaddon、.mcworld 和 .mctemplate 文件");
            if (!File.Exists(file)) throw new FileNotFoundException("文件不存在或无法访问");
            Process.Start(new ProcessStartInfo(file) { UseShellExecute = true });
        }

        internal static object ImportLocal(string[] paths)
        {
            if (paths == null || paths.Length == 0 || paths.Length > 100)
                throw new InvalidOperationException("每次请拖入 1–100 个基岩版资源文件");
            var results = new List<Dictionary<string, object>>();
            foreach (string raw in paths)
            {
                string file = raw ?? "";
                string name = Path.GetFileName(file);
                try
                {
                    OpenFile(file);
                    results.Add(new Dictionary<string, object> { { "name", name }, { "ok", true }, { "error", "" } });
                }
                catch (Exception ex)
                {
                    results.Add(new Dictionary<string, object> { { "name", name }, { "ok", false }, { "error", ex.Message } });
                }
            }
            return new Dictionary<string, object> { { "results", results.Cast<object>().ToArray() } };
        }

        internal static object Catalog()
        {
            string users = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Minecraft Bedrock", "Users");
            string legacy = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Packages", "Microsoft.MinecraftUWP_8wekyb3d8bbwe", "LocalState", "games", "com.mojang");
            return Catalog(users, legacy);
        }

        private static bool Linked(string path) => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

        private static string[] Folders(string parent)
        {
            try
            {
                if (Directory.Exists(parent) && !Linked(parent))
                    return Directory.GetDirectories(parent).Where(p => !Linked(p)).ToArray();
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return new string[0];
        }

        // GDK stores worlds per profile, while installed packs usually live in shared.
        internal static Dictionary<string, object> Catalog(string users, string legacy)
        {
            var shared = Path.Combine(users, "shared", "games", "com.mojang");
            var roots = Folders(users).Select(p => Path.Combine(p, "games", "com.mojang"))
                .OrderByDescending(p => string.Equals(p, shared, StringComparison.OrdinalIgnoreCase))
                .Concat(new[] { legacy }).Where(p => Directory.Exists(p) && !Linked(p)).ToArray();
            var result = new Dictionary<string, object> { { "root", roots.FirstOrDefault() ?? shared } };
            foreach (var pair in new Dictionary<string, string> {
                { "resource", "resource_packs" }, { "behavior", "behavior_packs" },
                { "skin", "skin_packs" }, { "template", "world_templates" }, { "world", "minecraftWorlds" }
            })
            {
                var dirs = roots.Select(p => Path.Combine(p, pair.Value)).Where(p => Directory.Exists(p) && !Linked(p)).ToArray();
                var items = pair.Key == "world"
                    ? dirs.SelectMany(ReadWorlds).OrderByDescending(w => w["modified"]).Cast<object>().ToArray()
                    : dirs.SelectMany(ReadPacks).ToArray();
                result[pair.Key + "Packs"] = items;
                result[pair.Key + "Path"] = items.Length > 0
                    ? Path.GetDirectoryName((string)((Dictionary<string, object>)items[0])["path"])
                    : dirs.FirstOrDefault() ?? roots.FirstOrDefault() ?? "";
            }
            return result;
        }

        private static IEnumerable<Dictionary<string, object>> ReadWorlds(string directory)
        {
            foreach (string folder in Folders(directory))
            {
                string level = Path.Combine(folder, "level.dat");
                string label = Path.Combine(folder, "levelname.txt");
                if (!File.Exists(level)) continue;
                string name = "";
                try
                {
                    if (File.Exists(label) && !Linked(label) && new FileInfo(label).Length <= 16384)
                        name = File.ReadAllText(label).Trim();
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                yield return new Dictionary<string, object> {
                    { "name", name.Length == 0 ? Path.GetFileName(folder) : name },
                    { "path", folder }, { "modified", File.GetLastWriteTime(level).ToString("yyyy-MM-dd HH:mm") }
                };
            }
        }

        internal static void ExportWorld(string source, string destination)
        {
            var worlds = (object[])((Dictionary<string, object>)Catalog())["worldPacks"];
            if (!worlds.Any(w => string.Equals((string)((Dictionary<string, object>)w)["path"], source, StringComparison.Ordinal)))
                throw new InvalidOperationException("地图已移动，请刷新列表");
            WriteBackup(source, destination);
        }

        internal static void WriteBackup(string source, string destination)
        {
            destination = Path.GetFullPath(destination);
            if (!Path.GetExtension(destination).Equals(".mcworld", StringComparison.OrdinalIgnoreCase)
                || destination.StartsWith(source + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new IOException("请选择地图目录之外的 .mcworld 文件");
            string temp = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var zip = ZipFile.Open(temp, ZipArchiveMode.Create))
                {
                    var pending = new Stack<string>();
                    pending.Push(source);
                    while (pending.Count > 0)
                    {
                        string dir = pending.Pop();
                        if (Linked(dir)) throw new IOException("地图包含链接目录，无法完整备份");
                        foreach (string entry in Directory.EnumerateFileSystemEntries(dir))
                        {
                            if (Linked(entry)) throw new IOException("地图包含链接，无法完整备份");
                            if (Directory.Exists(entry)) pending.Push(entry);
                            else zip.CreateEntryFromFile(entry, entry.Substring(source.Length + 1).Replace('\\', '/'));
                        }
                    }
                    if (!File.Exists(Path.Combine(source, "level.dat"))) throw new IOException("地图文件已丢失");
                }
                if (File.Exists(destination)) File.Replace(temp, destination, null);
                else File.Move(temp, destination);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }

        private static object[] ReadPacks(string directory)
        {
            if (!Directory.Exists(directory)) return new object[0];
            var items = new List<Dictionary<string, object>>();
            foreach (string folder in Folders(directory))
            {
                try
                {
                    string manifest = Path.Combine(folder, "manifest.json");
                    if (!File.Exists(manifest)) continue;
                    var json = Json.Obj(Json.Parse(File.ReadAllText(manifest, System.Text.Encoding.UTF8)));
                    var header = Json.Obj(Json.Pick(json, "header"));
                    if (header == null) continue;
                    items.Add(new Dictionary<string, object>
                    {
                        { "name", Json.Str(Json.Pick(header, "name"), Path.GetFileName(folder)) },
                        { "description", Json.Str(Json.Pick(header, "description"), "") },
                        { "version", string.Join(".", Json.Arr(Json.Pick(header, "version")).Select(v => Json.Str(v, "0"))) },
                        { "path", folder },
                    });
                }
                catch { /* Ignore malformed/unreadable third-party pack manifests. */ }
            }
            return items.OrderBy(item => Json.Str(item["name"]), StringComparer.OrdinalIgnoreCase).Cast<object>().ToArray();
        }
    }
}
