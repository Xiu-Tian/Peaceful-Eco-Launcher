using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Pel
{
    /// <summary>
    /// 版本主页的内容管理：模组、存档、截图、光影、材质包。
    /// 所有路径都从当前版本对应的游戏根目录（通常是 .minecraft/versions/&lt;id&gt;）解析。
    /// </summary>
    internal static partial class GameContent
    {
        private static readonly string[] ModExt = { ".jar", ".jar.disabled" };
        private static readonly string[] ImageExt = { ".png", ".jpg", ".jpeg", ".webp" };

        private static string GameRoot(string id)
        {
            var s = Store.LoadSettings();
            var installed = Store.ListInstalled(s).FirstOrDefault(v => string.Equals(Json.Str(v["id"]), id, StringComparison.OrdinalIgnoreCase));
            if (installed != null) return Json.Str(installed["gameRoot"]);
            if (Instances.Find(id) != null) return Store.VersionDir(s, id);
            string versionDir = Store.VersionDir(s, id);
            if (Directory.Exists(versionDir) &&
                (File.Exists(Path.Combine(versionDir, id + ".json")) || File.Exists(Path.Combine(versionDir, "options.txt"))))
                return versionDir;
            return Store.McDir;
        }

        internal static string GetGameRoot(string id) { return GameRoot(id); }

        private static string Folder(string kind)
        {
            switch (kind)
            {
                case "shaderpacks": return "shaderpacks";
                case "resourcepacks": return "resourcepacks";
                case "datapacks": return "datapacks";
                case "saves": return "saves";
                case "screenshots": return "screenshots";
                default: return "mods";
            }
        }

        internal static object ImportDetected(string id, string[] paths, ContentDrop.Preview[] preview)
        {
            var version = Store.ListInstalled(Store.LoadSettings()).FirstOrDefault(v => Json.Str(v["id"]) == id);
            if (version == null || string.IsNullOrWhiteSpace(id)) throw new InvalidOperationException("实例不存在，请刷新游戏列表");
            string root = Json.Str(version["gameRoot"]);
            if (string.IsNullOrWhiteSpace(root)) throw new InvalidOperationException("无法确定实例目录");
            var results = new List<ContentDrop.Result>();
            // Install mods first: this batch may also contain the shader loader.
            foreach (string kind in new[] { "mods", "resourcepacks", "shaderpacks" })
            {
                var batch = paths.Where((p, i) => preview[i].kind == kind).ToArray();
                if (batch.Length == 0) continue;
                try
                {
                    if (kind == "mods" && string.Equals(Json.Str(version["loader"]), "vanilla", StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("原版实例不能安装模组");
                    if (kind == "shaderpacks" && !HasShaderLoader(id, CancellationToken.None))
                        throw new InvalidOperationException("未检测到光影加载器，请先安装 Iris、Oculus 或 OptiFine");
                    results.AddRange(ContentDrop.Import(Path.Combine(root, Folder(kind)), kind, batch, -1));
                }
                catch (Exception ex)
                {
                    results.AddRange(batch.Select(p => new ContentDrop.Result { name = Path.GetFileName(p), error = ex.Message }));
                }
            }
            return new { results };
        }

        public static object ImportLocal(string id, string kind, string[] paths)
        {
            if (!new[] { "mods", "shaderpacks", "resourcepacks", "saves", "screenshots" }.Contains(kind)) throw new InvalidOperationException("不支持的导入类型");
            if (string.IsNullOrWhiteSpace(id) || !Store.ListInstalled(Store.LoadSettings()).Any(v => Json.Str(v["id"]) == id))
                throw new InvalidOperationException("当前实例不存在，请刷新列表");
            string destination = Path.Combine(GameRoot(id), Folder(kind));
            int version = kind == "saves" ? MapResources.TargetDataVersion(id) : -1;
            return new { results = ContentDrop.Import(destination, kind, paths, version), path = destination };
        }

        public static Dictionary<string, object> List(string id, string kind, CancellationToken cancellation = default(CancellationToken))
        {
            string root = GameRoot(id);
            string dir = Path.Combine(root, Folder(kind));
            var items = new List<object>();
            if (!Directory.Exists(dir))
            {
                return new Dictionary<string, object>
                {
                    { "exists", false }, { "kind", kind }, { "path", dir }, { "items", items }, { "isModpack", kind == "mods" && ModUpdates.IsModpack(id) },
                    { "renameUndoCount", kind == "mods" ? ModFileNames.UndoableCount(id) : 0 }
                };
            }

            try
            {
                if (kind == "mods" || kind == "shaderpacks" || kind == "resourcepacks")
                    AddPacks(items, dir, kind, id, cancellation);
                else if (kind == "saves")
                    AddSaves(items, dir, cancellation);
                else if (kind == "screenshots")
                    AddScreenshots(items, dir, cancellation);
                if (kind == "mods") ModUpdates.ProjectPending(Path.GetDirectoryName(dir), items);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                return new Dictionary<string, object>
                {
                    { "exists", true }, { "kind", kind }, { "path", dir }, { "items", items },
                    { "error", ex.Message }, { "renameUndoCount", kind == "mods" ? ModFileNames.UndoableCount(id) : 0 }
                };
            }

            return new Dictionary<string, object>
            {
                { "exists", true }, { "kind", kind }, { "path", dir }, { "items", items }, { "isModpack", kind == "mods" && ModUpdates.IsModpack(id) },
                { "renameUndoCount", kind == "mods" ? ModFileNames.UndoableCount(id) : 0 }
            };
        }

        private static void AddPacks(List<object> items, string dir, string kind, string instanceId, CancellationToken cancellation)
        {
            var entries = new List<string>();
            foreach (string e in Directory.GetFiles(dir))
            {
                string ext = Path.GetExtension(e).ToLowerInvariant();
                if (kind == "mods")
                {
                    if (e.EndsWith(".jar", StringComparison.OrdinalIgnoreCase) ||
                        e.EndsWith(".jar.pel", StringComparison.OrdinalIgnoreCase) ||
                        e.EndsWith(".jar.disabled", StringComparison.OrdinalIgnoreCase)) entries.Add(e);
                }
                else if (ext == ".zip" || ext == ".jar") entries.Add(e);
            }
            foreach (string d in Directory.GetDirectories(dir))
                if (!Path.GetFileName(d).StartsWith(".pel-", StringComparison.OrdinalIgnoreCase)) entries.Add(d);

            var ordered = entries.OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase).ToArray();
            var mods = kind == "mods" ? Instances.Find(instanceId)?.Mods : null;
            var cached = kind == "mods" ? ScanModMetadata(dir, instanceId, ordered, cancellation) : null;
            foreach (string path in ordered)
            {
                cancellation.ThrowIfCancellationRequested();
                var item = new Dictionary<string, object>();
                string fileName = Path.GetFileName(path);
                string name = fileName;
                string modRealName = "";
                string modId = "";
                string nameChineseSource = "";
                string translationCandidate = "";
                string version = "";
                string icon = null;
                string iconUrl = null;
                long size = 0;
                try
                {
                    if (File.Exists(path))
                    {
                        size = new FileInfo(path).Length;
                        if (kind == "mods")
                        {
                            var meta = cached.TryGetValue(path, out var entry) ? entry.Meta : new LocalMeta();
                            if (!string.IsNullOrEmpty(meta.Name)) name = meta.Name;
                            modRealName = meta.Name ?? "";
                            modId = meta.Id ?? "";
                            version = meta.Version ?? "";
                            icon = meta.Icon;
                            iconUrl = meta.IconUrl;
                            // Reading a local directory must not hash every JAR or wait for
                            // Modrinth network lookups. Use the metadata embedded in the mod.
                        }
                        else
                        {
                            var meta = ReadPackMeta(path);
                            if (!string.IsNullOrEmpty(meta.Name)) name = meta.Name;
                            version = meta.Version ?? "";
                            icon = meta.Icon;
                            if (kind == "shaderpacks" && string.IsNullOrEmpty(icon)) icon = ReadShaderIcon(path);
                        }
                    }
                    else
                    {
                        size = DirSize(path);
                        if (kind == "shaderpacks") icon = ReadShaderIcon(path);
                    }
                }
                catch { }

                string nameChinese = kind == "mods" ? ModFileNames.ChineseName(modId, modRealName, out nameChineseSource) : "";
                if (kind == "mods") translationCandidate = ModFileNames.CachedCandidate(modId, modRealName);
                item["name"] = name;
                item["modNameEnglish"] = modRealName;
                item["nameChinese"] = nameChinese;
                item["nameChineseSource"] = nameChineseSource;
                item["modId"] = modId;
                item["translationCandidate"] = translationCandidate;
                item["version"] = version;
                item["fileName"] = fileName;
                item["size"] = size;
                item["icon"] = icon;
                item["iconUrl"] = iconUrl;
                item["isDirectory"] = Directory.Exists(path);
                item["disabled"] = kind == "mods" &&
                    (fileName.EndsWith(".pel", StringComparison.OrdinalIgnoreCase) ||
                     fileName.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase));
                if (kind == "mods")
                {
                    ModRecord mod = mods?.FirstOrDefault(m =>
                        string.Equals(m.FileName, fileName, StringComparison.OrdinalIgnoreCase)
                        || (!string.IsNullOrEmpty(m.Name) && string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase)));
                    if (mod != null && !string.IsNullOrEmpty(mod.ProjectId)
                        && !string.Equals(mod.ProjectId, "optifine", StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(mod.ProjectId, "optifabric", StringComparison.OrdinalIgnoreCase))
                    {
                        item["projectId"] = mod.ProjectId;
                        item["projectUrl"] = ModNames.ModrinthUrl("mod", "", mod.ProjectId);
                    }
                }
                items.Add(item);
            }
        }

        private static void AddSaves(List<object> items, string dir, CancellationToken cancellation)
        {
            foreach (string save in Directory.GetDirectories(dir).OrderByDescending(Directory.GetLastWriteTime))
            {
                cancellation.ThrowIfCancellationRequested();
                if (Path.GetFileName(save).StartsWith(".pel-", StringComparison.OrdinalIgnoreCase)) continue;
                string cover = null;
                foreach (string candidate in new[] { "icon.png", "icon.jpg" })
                {
                    string p = Path.Combine(save, candidate);
                    if (File.Exists(p)) { cover = Thumbnail(p, 420); break; }
                }
                items.Add(new Dictionary<string, object>
                {
                    { "name", Path.GetFileName(save) },
                    { "fileName", Path.GetFileName(save) },
                    // World folders may contain many gigabytes and hundreds of thousands
                    // of files. Recursive size calculation made merely opening this tab
                    // block on slow disks; show the folder size as unavailable instead.
                    { "size", null },
                    { "modified", Directory.GetLastWriteTime(save).ToString("s") },
                    { "cover", cover }
                });
            }
        }

        private static void AddScreenshots(List<object> items, string dir, CancellationToken cancellation)
        {
            foreach (string file in Directory.GetFiles(dir)
                .Where(f => ImageExt.Contains(Path.GetExtension(f).ToLowerInvariant()))
                .OrderByDescending(File.GetLastWriteTime))
            {
                cancellation.ThrowIfCancellationRequested();
                int width = 0, height = 0;
                string cover = null;
                try
                {
                    using (var img = Image.FromFile(file))
                    {
                        width = img.Width;
                        height = img.Height;
                    }
                    cover = Thumbnail(file, 480);
                }
                catch { }
                items.Add(new Dictionary<string, object>
                {
                    { "name", Path.GetFileNameWithoutExtension(file) },
                    { "fileName", Path.GetFileName(file) },
                    { "size", new FileInfo(file).Length },
                    { "modified", File.GetLastWriteTime(file).ToString("s") },
                    { "width", width },
                    { "height", height },
                    { "cover", cover }
                });
            }
        }

        private sealed class LocalMeta
        {
            public string Id;
            public string Name;
            public string Version;
            public string LogoPath;
            public string Icon;
            public string IconUrl;
            internal bool ParseFailed;
        }

        internal static string ModIdentity(string path) => ReadModMeta(path).Id ?? "";

        internal static string ModIdentity(string path, out string version)
        {
            var meta = ReadModMeta(path, true);
            version = meta.Version ?? "";
            if (version == "${file.jarVersion}")
            {
                using (var zip = ZipFile.OpenRead(path))
                {
                    var manifest = zip.GetEntry("META-INF/MANIFEST.MF");
                    if (manifest != null)
                        version = System.Text.RegularExpressions.Regex.Match(ReadModMetadataText(manifest), @"(?im)^Implementation-Version: ([^\r\n]+)").Groups[1].Value.Trim();
                }
            }
            return meta.Id ?? "";
        }

        private static LocalMeta ReadModMeta(string path, bool throwOnError = false)
            => ReadModArchive(() => ZipFile.OpenRead(path), throwOnError);

        private static LocalMeta ReadModArchive(Func<ZipArchive> open, bool throwOnError)
        {
            var m = new LocalMeta();
            try
            {
                using (var zip = open())
                {
                    var fabric = zip.GetEntry("fabric.mod.json");
                    if (fabric != null)
                    {
                        var o = Json.Obj(Json.Parse(ReadModMetadataText(fabric)));
                        if (o != null)
                        {
                            m.Id = Json.Str(o.ContainsKey("id") ? o["id"] : null);
                            m.Name = Json.Str(o.ContainsKey("name") ? o["name"] : null);
                            m.Version = Json.Str(o.ContainsKey("version") ? o["version"] : null);
                            object iconObj = o.ContainsKey("icon") ? o["icon"] : null;
                            string iconPath = iconObj as string;
                            if (iconPath == null && iconObj is Dictionary<string, object> map)
                            {
                                foreach (var kv in map) { iconPath = Convert.ToString(kv.Value); break; }
                            }
                            if (!string.IsNullOrEmpty(iconPath))
                            {
                                var e = zip.GetEntry(iconPath.Replace('\\', '/'));
                                if (e != null) m.Icon = DataUri(e);
                            }
                        }
                    }

                    var quilt = zip.GetEntry("quilt.mod.json");
                    if (quilt != null)
                    {
                        var o = Json.Obj(Json.Parse(ReadModMetadataText(quilt)));
                        var loader = o != null && o.ContainsKey("quilt_loader") ? Json.Obj(o["quilt_loader"]) : null;
                        var metadata = loader != null && loader.ContainsKey("metadata") ? Json.Obj(loader["metadata"]) : null;
                        if (loader != null)
                        {
                            if (string.IsNullOrEmpty(m.Id)) m.Id = Json.Str(loader.ContainsKey("id") ? loader["id"] : null);
                            if (string.IsNullOrEmpty(m.Version)) m.Version = Json.Str(loader.ContainsKey("version") ? loader["version"] : null);
                        }
                        if (metadata != null)
                        {
                            if (string.IsNullOrEmpty(m.Name)) m.Name = Json.Str(metadata.ContainsKey("name") ? metadata["name"] : null);
                            if (string.IsNullOrEmpty(m.Version)) m.Version = Json.Str(metadata.ContainsKey("version") ? metadata["version"] : null);
                            string quiltIcon = Json.Str(metadata.ContainsKey("icon") ? metadata["icon"] : null);
                            if (!string.IsNullOrEmpty(quiltIcon))
                            {
                                var e = zip.GetEntry(quiltIcon.Replace('\\', '/'));
                                if (e != null && string.IsNullOrEmpty(m.Icon)) m.Icon = DataUri(e);
                            }
                        }
                    }

                    var toml = zip.GetEntry("META-INF/neoforge.mods.toml") ?? zip.GetEntry("META-INF/mods.toml");
                    if (toml != null)
                    {
                        ParseModToml(ReadModMetadataText(toml), m);
                        if (!string.IsNullOrEmpty(m.LogoPath) && string.IsNullOrEmpty(m.Icon))
                        {
                            var e = zip.GetEntry(m.LogoPath.Replace('\\', '/'));
                            if (e != null) m.Icon = DataUri(e);
                        }
                    }

                    var mcmod = zip.GetEntry("mcmod.info");
                    if (mcmod != null && (string.IsNullOrEmpty(m.Name) || string.IsNullOrEmpty(m.Id)))
                    {
                        var list = Json.Arr(Json.Parse(ReadModMetadataText(mcmod)));
                        var first = list.Length > 0 ? Json.Obj(list[0]) : null;
                        if (first != null)
                        {
                            if (string.IsNullOrEmpty(m.Id)) m.Id = Json.Str(first.ContainsKey("modid") ? first["modid"] : null);
                            if (string.IsNullOrEmpty(m.Name)) m.Name = Json.Str(first.ContainsKey("name") ? first["name"] : null);
                            if (string.IsNullOrEmpty(m.Version)) m.Version = Json.Str(first.ContainsKey("version") ? first["version"] : null);
                            string logo = Json.Str(first.ContainsKey("logoFile") ? first["logoFile"] : null);
                            if (!string.IsNullOrEmpty(logo))
                            {
                                var e = zip.GetEntry(logo.Replace('\\', '/'));
                                if (e != null) m.Icon = DataUri(e);
                            }
                        }
                    }
                    if (string.IsNullOrEmpty(m.Icon)) m.Icon = ReadUndeclaredModIcon(zip, m.Id, m.LogoPath);
                }
            }
            catch (Exception ex) when (!throwOnError || ex is InvalidDataException
                || ex is ArgumentException || ex is FormatException || ex is InvalidOperationException)
            {
                // A partial result is useful for display, but not a successful cache fill.
                m.ParseFailed = true;
            }
            return m;
        }

        private static string ReadUndeclaredModIcon(ZipArchive zip, string id, string logoPath)
        {
            if (string.IsNullOrEmpty(id) || id.Length > 64
                || !id.All(c => c >= 'a' && c <= 'z' || c >= '0' && c <= '9' || c == '_' || c == '-'))
                return null;
            string prefix = "assets/" + id + "/";
            var names = new List<string>();
            string declared = (logoPath ?? "").Replace('\\', '/');
            if (declared.StartsWith("assets/", StringComparison.Ordinal) && declared.IndexOf('/', 7) < 0)
                names.Add(prefix + declared.Substring(7));
            names.AddRange(new[] { prefix + "icon.png", prefix + "logo.png", prefix + "pack.png",
                prefix + "textures/misc/mod_logo.png", prefix + "textures/gui/mod_logo.png",
                "icon.png", "logo.png" });
            foreach (string name in names)
            {
                var entry = zip.GetEntry(name);
                if (entry != null && DataUri(entry) is string data) return data;
            }
            return null;
        }

        private static string ReadModMetadataText(ZipArchiveEntry entry)
        {
            if (entry == null || entry.Length < 0 || entry.Length > 1024 * 1024)
                throw new InvalidDataException("模组元数据超过 1 MiB，已跳过解析");
            return ReadText(entry);
        }

        private static void ParseModToml(string text, LocalMeta meta)
        {
            bool inFirstMod = false, foundFirst = false;
            foreach (string line in (text ?? "").Split('\n'))
            {
                string t = line.Trim();
                if (t.StartsWith("[[mods]]", StringComparison.OrdinalIgnoreCase))
                {
                    if (foundFirst) break;
                    foundFirst = true; inFirstMod = true; continue;
                }
                if (t.StartsWith("[", StringComparison.Ordinal) && !t.StartsWith("[[", StringComparison.Ordinal))
                {
                    if (inFirstMod) break;
                    continue;
                }
                if (!inFirstMod || t.StartsWith("#", StringComparison.Ordinal)) continue;
                int equals = t.IndexOf('=');
                if (equals <= 0) continue;
                string key = t.Substring(0, equals).Trim();
                string value = Unquote(t);
                if (key.Equals("modId", StringComparison.OrdinalIgnoreCase) && string.IsNullOrEmpty(meta.Id)) meta.Id = value;
                else if (key.Equals("displayName", StringComparison.OrdinalIgnoreCase) && string.IsNullOrEmpty(meta.Name)) meta.Name = value;
                else if (key.Equals("version", StringComparison.OrdinalIgnoreCase) && string.IsNullOrEmpty(meta.Version)) meta.Version = value;
                else if (key.Equals("logoFile", StringComparison.OrdinalIgnoreCase) && string.IsNullOrEmpty(meta.LogoPath)) meta.LogoPath = value;
            }
        }

        private static LocalMeta ReadPackMeta(string path)
        {
            var m = new LocalMeta();
            try
            {
                using (var zip = ZipFile.OpenRead(path))
                {
                    var icon = zip.GetEntry("pack.png");
                    if (icon != null) m.Icon = DataUri(icon);
                    var meta = zip.GetEntry("pack.mcmeta");
                    if (meta != null)
                    {
                        var o = Json.Obj(Json.Parse(ReadText(meta)));
                        var pack = o != null && o.ContainsKey("pack") ? Json.Obj(o["pack"]) : null;
                        if (pack != null)
                        {
                            m.Version = Json.Str(pack.ContainsKey("pack_format") ? pack["pack_format"] : null);
                            m.Name = Json.Str(pack.ContainsKey("description") ? pack["description"] : null);
                        }
                    }
                }
            }
            catch { }
            return m;
        }

        private static readonly string[] ShaderIconNames =
        {
            "icon.png", "icon.jpg", "icon.jpeg",
            "pack.png", "pack.jpg", "pack.jpeg",
            "preview.png", "preview.jpg", "preview.jpeg",
            "thumbnail.png", "thumbnail.jpg", "thumbnail.jpeg",
            "cover.png", "cover.jpg", "cover.jpeg",
            "logo.png", "logo.jpg", "logo.jpeg",
            "screenshot.png", "screenshot.jpg", "screenshot.jpeg"
        };

        private static string ReadShaderIcon(string path)
        {
            try
            {
                if (Directory.Exists(path)) return ReadShaderIconFromDirectory(path);
                if (!File.Exists(path)) return null;

                using (var zip = ZipFile.OpenRead(path))
                {
                    // Shader packs do not share one required icon filename. Check common
                    // preview names both at the archive root and in a single wrapper folder.
                    foreach (var entry in zip.Entries
                        .Where(e => !string.IsNullOrEmpty(e.Name)
                            && e.FullName.Replace('\\', '/').Split('/').Length <= 2
                            && ShaderIconNames.Contains(e.Name, StringComparer.OrdinalIgnoreCase))
                        .OrderBy(e => Array.FindIndex(ShaderIconNames,
                            name => string.Equals(name, e.Name, StringComparison.OrdinalIgnoreCase)))
                        .ThenBy(e => e.FullName.Replace('\\', '/').Count(c => c == '/')))
                    {
                        string data = DataUri(entry);
                        if (!string.IsNullOrEmpty(data)) return data;
                    }
                }
            }
            catch { }
            return null;
        }

        private static string ReadShaderIconFromDirectory(string path)
        {
            try
            {
                foreach (string name in ShaderIconNames)
                {
                    string candidate = Path.Combine(path, name);
                    string data = DataUri(candidate);
                    if (!string.IsNullOrEmpty(data)) return data;
                }

                // Some shader archives have a single wrapper directory around the pack.
                // Limit the search to one level so opening the tab stays fast on large packs.
                foreach (string subdir in Directory.EnumerateDirectories(path).Take(32))
                {
                    foreach (string name in ShaderIconNames)
                    {
                        string data = DataUri(Path.Combine(subdir, name));
                        if (!string.IsNullOrEmpty(data)) return data;
                    }
                }
            }
            catch { }
            return null;
        }

        private static string DataUri(string path)
        {
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists || info.Length <= 0 || info.Length > 512 * 1024) return null;
                string ext = Path.GetExtension(path).ToLowerInvariant();
                string mime = ext == ".jpg" || ext == ".jpeg" ? "image/jpeg"
                    : ext == ".png" ? "image/png" : null;
                if (mime == null) return null;
                return "data:" + mime + ";base64," + Convert.ToBase64String(File.ReadAllBytes(path));
            }
            catch { return null; }
        }

        private static string Unquote(string line)
        {
            int eq = line.IndexOf('=');
            string v = eq >= 0 ? StripTomlComment(line.Substring(eq + 1)).Trim() : "";
            if (v.Length >= 2 && ((v[0] == '"' && v[v.Length - 1] == '"') || (v[0] == '\'' && v[v.Length - 1] == '\'')))
            {
                char quote = v[0];
                v = v.Substring(1, v.Length - 2);
                if (quote == '"')
                    v = v.Replace("\\\"", "\"").Replace("\\\\", "\\").Replace("\\t", "\t").Replace("\\n", "\n");
            }
            return v;
        }

        private static string StripTomlComment(string value)
        {
            bool quoted = false, escaped = false;
            char quote = '\0';
            for (int i = 0; i < (value ?? "").Length; i++)
            {
                char c = value[i];
                if (quoted)
                {
                    if (quote == '"' && c == '\\' && !escaped) { escaped = true; continue; }
                    if (c == quote && !escaped) quoted = false;
                    escaped = false;
                    continue;
                }
                if (c == '"' || c == '\'') { quoted = true; quote = c; continue; }
                if (c == '#') return value.Substring(0, i);
            }
            return value ?? "";
        }

        private static string ReadText(ZipArchiveEntry entry)
        {
            using (var s = entry.Open())
            using (var r = new StreamReader(s, Encoding.UTF8))
                return r.ReadToEnd();
        }

        private static string DataUri(ZipArchiveEntry entry)
        {
            try
            {
                if (entry.Length <= 0 || entry.Length > 512 * 1024) return null;
                string ext = Path.GetExtension(entry.FullName).ToLowerInvariant();
                string mime = ext == ".jpg" || ext == ".jpeg" ? "image/jpeg" : "image/png";
                using (var s = entry.Open())
                using (var ms = new MemoryStream())
                {
                    s.CopyTo(ms);
                    return "data:" + mime + ";base64," + Convert.ToBase64String(ms.ToArray());
                }
            }
            catch { return null; }
        }

        private static string Sha1(string path)
        {
            try
            {
                using (var sha = SHA1.Create())
                using (var fs = File.OpenRead(path))
                    return BitConverter.ToString(sha.ComputeHash(fs)).Replace("-", "").ToLowerInvariant();
            }
            catch { return null; }
        }

        private static string Thumbnail(string path, int max)
        {
            try
            {
                using (var src = Image.FromFile(path))
                {
                    int w = src.Width, h = src.Height;
                    double scale = Math.Min(1.0, (double)max / Math.Max(w, h));
                    int tw = Math.Max(1, (int)(w * scale)), th = Math.Max(1, (int)(h * scale));
                    using (var bmp = new Bitmap(tw, th))
                    using (var g = Graphics.FromImage(bmp))
                    {
                        g.CompositingQuality = System.Drawing.Drawing2D.CompositingQuality.HighQuality;
                        g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                        g.DrawImage(src, 0, 0, tw, th);
                        using (var ms = new MemoryStream())
                        {
                            bmp.Save(ms, ImageFormat.Jpeg);
                            return "data:image/jpeg;base64," + Convert.ToBase64String(ms.ToArray());
                        }
                    }
                }
            }
            catch { return null; }
        }

        private static long DirSize(string dir)
        {
            try { return Directory.GetFiles(dir, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length); }
            catch { return 0; }
        }

        private static string Target(string id, string kind, string name)
        {
            string root = GameRoot(id);
            string folder = Path.Combine(root, Folder(kind));
            string rootFull = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            string full = Path.GetFullPath(Path.Combine(folder, name));
            if (!full.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("无效的文件名");
            if (!File.Exists(full) && !Directory.Exists(full))
                throw new InvalidOperationException("文件或文件夹不存在");
            return full;
        }

        public static object Delete(Dictionary<string, object> body)
        {
            ModUpdates.ProtectMutation();
            string id = Json.Str(body != null && body.ContainsKey("id") ? body["id"] : null);
            string kind = Json.Str(body != null && body.ContainsKey("kind") ? body["kind"] : null, "mods");
            string name = Json.Str(body != null && body.ContainsKey("name") ? body["name"] : null);
            string path = Target(id, kind, name);
            if (Folder(kind) == "mods" && File.Exists(path))
                return new Dictionary<string, object> { ["ok"] = true, ["pending"] = ModUpdates.ChangeFile(id, path, "delete") };
            if (Directory.Exists(path)) Directory.Delete(path, true);
            else File.Delete(path);
            return new Dictionary<string, object> { { "ok", true } };
        }

        public static object ToggleMod(Dictionary<string, object> body)
        {
            ModUpdates.ProtectMutation();
            string id = Json.Str(body != null && body.ContainsKey("id") ? body["id"] : null);
            string name = Json.Str(body != null && body.ContainsKey("name") ? body["name"] : null);
            bool enabled = Json.Bool(body != null && body.ContainsKey("enabled") ? body["enabled"] : null, false);
            return ToggleModFile(id, name, enabled);
        }

        public static object ToggleMods(Dictionary<string, object> body)
        {
            ModUpdates.ProtectMutation();
            string id = Json.Str(body != null && body.ContainsKey("id") ? body["id"] : null);
            bool enabled = Json.Bool(body != null && body.ContainsKey("enabled") ? body["enabled"] : null, false);
            var rawNames = Json.Arr(body != null && body.ContainsKey("names") ? body["names"] : null);
            if (rawNames.Length == 0) throw new InvalidOperationException("请先选择要批量操作的模组");
            if (rawNames.Length > 500) throw new InvalidOperationException("单次最多批量操作 500 个模组");

            var names = rawNames.Select(value => value as string).Where(name => !string.IsNullOrWhiteSpace(name))
                .Select(name => name.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (names.Length == 0) throw new InvalidOperationException("请先选择要批量操作的模组");

            var results = new List<Dictionary<string, object>>();
            foreach (string name in names)
            {
                try
                {
                    if (!(name.EndsWith(".jar", StringComparison.OrdinalIgnoreCase)
                        || name.EndsWith(".jar.pel", StringComparison.OrdinalIgnoreCase)
                        || name.EndsWith(".jar.disabled", StringComparison.OrdinalIgnoreCase)))
                        throw new InvalidOperationException("仅支持 JAR 模组文件，文件夹不会参与批量操作");
                    var result = ToggleModFile(id, name, enabled);
                    result["name"] = name;
                    result["ok"] = true;
                    results.Add(result);
                }
                catch (Exception ex)
                {
                    results.Add(new Dictionary<string, object>
                    {
                        { "name", name }, { "ok", false }, { "disabled", !enabled }, { "error", ex.Message }
                    });
                }
            }
            int succeeded = results.Count(result => Json.Bool(result["ok"]));
            return new Dictionary<string, object>
            {
                { "enabled", enabled }, { "requested", names.Length }, { "succeeded", succeeded },
                { "failed", results.Count - succeeded }, { "results", results }
            };
        }

        private static Dictionary<string, object> ToggleModFile(string id, string name, bool enabled)
        {
            if (string.IsNullOrWhiteSpace(name)) throw new InvalidOperationException("模组文件名不能为空");
            string path = Target(id, "mods", name);
            bool pending = ModUpdates.ChangeFile(id, path, enabled ? "enable" : "disable");
            bool active = name.EndsWith(".jar", StringComparison.OrdinalIgnoreCase);
            string newName = pending || active == enabled ? name : enabled ? Path.GetFileNameWithoutExtension(name) : name + ".pel";
            return new Dictionary<string, object> { ["ok"] = true, ["fileName"] = newName, ["disabled"] = !enabled, ["pending"] = pending };
        }

        public static object Export(Dictionary<string, object> body)
        {
            string id = Json.Str(body != null && body.ContainsKey("id") ? body["id"] : null);
            string kind = Json.Str(body != null && body.ContainsKey("kind") ? body["kind"] : null, "mods");
            string name = Json.Str(body != null && body.ContainsKey("name") ? body["name"] : null);
            string path = Target(id, kind, name);
            bool isDir = Directory.Exists(path);
            string filter = kind == "saves" ? "ZIP 压缩包|*.zip" : "文件|*.*";
            string ext = Path.GetExtension(path);
            if (string.IsNullOrEmpty(ext)) ext = isDir ? ".zip" : "";
            using (var dialog = new SaveFileDialog
            {
                Title = "导出 " + name,
                FileName = name + (isDir && ext == "" ? ".zip" : ""),
                Filter = filter,
                OverwritePrompt = true
            })
            {
                if (dialog.ShowDialog() != DialogResult.OK) return new Dictionary<string, object> { { "ok", false }, { "canceled", true } };
                if (File.Exists(dialog.FileName)) File.Delete(dialog.FileName);
                if (isDir) ZipFile.CreateFromDirectory(path, dialog.FileName);
                else File.Copy(path, dialog.FileName);
                return new Dictionary<string, object> { { "ok", true }, { "path", dialog.FileName } };
            }
        }

        public static object ExportVersion(Dictionary<string, object> body)
        {
            string id = Json.Str(body != null && body.ContainsKey("id") ? body["id"] : null);
            if (string.IsNullOrWhiteSpace(id)) throw new InvalidOperationException("缺少版本 ID");
            var settings = Store.LoadSettings();
            var instance = Instances.Find(id);
            lock (Launcher.Running)
                if (Launcher.Running.Values.Any(r => string.Equals(r.Version, id, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException("游戏正在运行，请关闭游戏后再导出，以免遗漏正在写入的文件");

            string packName = Json.Str(body != null && body.ContainsKey("packName") ? body["packName"] : null,
                instance != null && !string.IsNullOrWhiteSpace(instance.Name) ? instance.Name : id).Trim();
            string packVersion = Json.Str(body != null && body.ContainsKey("packVersion") ? body["packVersion"] : null, "1.0.0").Trim();
            if (string.IsNullOrWhiteSpace(packName)) throw new InvalidOperationException("请输入整合包名称");
            if (string.IsNullOrWhiteSpace(packVersion)) throw new InvalidOperationException("请输入整合包版本号");
            if (packName.Length > 120 || packVersion.Length > 64) throw new InvalidOperationException("名称或版本号过长");

            string versionDir = VersionLifecycle.CheckedDirectory(settings, id);
            string versionJson = Path.Combine(versionDir, id + ".json");
            if (!File.Exists(versionJson)) throw new FileNotFoundException("找不到游戏版本配置文件", versionJson);
            var metadata = Json.Obj(Json.Parse(File.ReadAllText(versionJson, Encoding.UTF8)));
            if (metadata == null) throw new InvalidOperationException("游戏版本配置文件格式无效，无法导出");

            string minecraft = instance != null && !string.IsNullOrWhiteSpace(instance.Mc)
                ? instance.Mc
                : Json.Str(Pel.VersionBranding.Read(metadata, Pel.VersionBranding.Minecraft),
                    Json.Str(metadata.ContainsKey("inheritsFrom") ? metadata["inheritsFrom"] : null, id));
            string loader = instance != null ? (instance.Loader ?? "vanilla").ToLowerInvariant()
                : Json.Str(Pel.VersionBranding.Read(metadata, Pel.VersionBranding.Loader), "vanilla").ToLowerInvariant();
            string loaderVersion = instance != null ? (instance.LoaderVersion ?? "")
                : Json.Str(Pel.VersionBranding.Read(metadata, Pel.VersionBranding.LoaderVersion));
            if (instance != null && instance.Optifine && !instance.Optifabric)
                throw new InvalidOperationException("当前整合包格式无法可靠还原 Forge + OptiFine 组合，因此已停止导出，避免生成不完整的整合包");
            if (instance != null && instance.LiteLoader)
                throw new InvalidOperationException("当前整合包格式无法可靠还原 LiteLoader 组合，因此已停止导出，避免生成不完整的整合包");
            if (loader != "vanilla" && loader != "fabric" && loader != "forge" && loader != "neoforge" && loader != "quilt")
                throw new InvalidOperationException("当前版本使用的加载器「" + loader + "」暂不支持导出为标准 Modrinth 整合包");
            if (loader != "vanilla" && string.IsNullOrWhiteSpace(loaderVersion))
                throw new InvalidOperationException("无法从版本元数据确定加载器版本，已停止导出以避免生成不能安装的整合包");

            bool includeMods = Json.Bool(body != null && body.ContainsKey("includeMods") ? body["includeMods"] : null, true);
            bool includeOptions = Json.Bool(body != null && body.ContainsKey("includeOptions") ? body["includeOptions"] : null, true);
            bool includeConfig = Json.Bool(body != null && body.ContainsKey("includeConfig") ? body["includeConfig"] : null, true);
            bool includeResourcePacks = Json.Bool(body != null && body.ContainsKey("includeResourcePacks") ? body["includeResourcePacks"] : null, false);
            bool includeShaderPacks = Json.Bool(body != null && body.ContainsKey("includeShaderPacks") ? body["includeShaderPacks"] : null, false);
            bool includeSaves = Json.Bool(body != null && body.ContainsKey("includeSaves") ? body["includeSaves"] : null, false);

            bool indie = instance != null || Store.ResolveIndie(settings, id, metadata);
            string gameRoot = instance != null ? Store.VersionDir(settings, id) : Store.GameRoot(settings, id, indie);
            if (!Directory.Exists(gameRoot)) throw new DirectoryNotFoundException("找不到此版本的游戏数据目录：" + gameRoot);

            var dependencies = new Dictionary<string, object> { { "minecraft", minecraft } };
            if (loader == "fabric") dependencies["fabric-loader"] = loaderVersion;
            else if (loader == "forge") dependencies["forge"] = loaderVersion;
            else if (loader == "neoforge") dependencies["neoforge"] = loaderVersion;
            else if (loader == "quilt") dependencies["quilt-loader"] = loaderVersion;

            bool bundleLauncher = Json.Bool(ExportOption(body, "bundleLauncher"));
            string launcherPath = bundleLauncher ? DistributionForExport() : null;
            string safeName = SanitizeExportName(packName);
            using (var dialog = new SaveFileDialog
            {
                Title = "导出游戏版本整合包",
                FileName = safeName + "-" + SanitizeExportName(packVersion) + (bundleLauncher ? ".zip" : ".mrpack"),
                DefaultExt = bundleLauncher ? "zip" : "mrpack",
                AddExtension = true,
                Filter = bundleLauncher ? "附带 PEL 的整合包 (*.zip)|*.zip"
                    : "Modrinth 整合包 (*.mrpack)|*.mrpack|压缩文件 (*.zip)|*.zip",
                OverwritePrompt = false
            })
            {
                if (dialog.ShowDialog() != DialogResult.OK)
                    return new Dictionary<string, object> { { "ok", false }, { "canceled", true } };

                string target = Path.GetFullPath(dialog.FileName);
                string extension = bundleLauncher || dialog.FilterIndex == 2 ? ".zip" : ".mrpack";
                if (!string.Equals(Path.GetExtension(target), extension, StringComparison.OrdinalIgnoreCase)
                    && new[] { ".zip", ".mrpack" }.Contains(Path.GetExtension(target), StringComparer.OrdinalIgnoreCase))
                    target = Path.ChangeExtension(target, extension);
                if (!string.Equals(Path.GetExtension(target), extension, StringComparison.OrdinalIgnoreCase))
                    target += extension;
                if (Directory.Exists(target)) throw new IOException("导出目标是一个文件夹，请选择文件名");
                if (File.Exists(target)
                    && MessageBox.Show("文件已存在：\r\n" + target + "\r\n\r\n是否覆盖？", "导出整合包",
                        MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                    return new Dictionary<string, object> { { "ok", false }, { "canceled", true } };
                string temp = target + ".pel-export-" + Guid.NewGuid().ToString("N") + ".tmp";
                string backup = target + ".pel-export-" + Guid.NewGuid().ToString("N") + ".bak";
                string inner = bundleLauncher ? temp + ".mrpack" : temp;
                try
                {
                    var manifest = new Dictionary<string, object>
                    {
                        { "formatVersion", 1 },
                        { "game", "minecraft" },
                        { "versionId", packVersion },
                        { "name", packName },
                        { "summary", "Exported from Peaceful Eco Launcher" },
                        { "files", new List<object>() },
                        { "dependencies", dependencies },
                    };

                    var skips = new HashSet<string>(new[] { target, temp, inner, backup }, StringComparer.OrdinalIgnoreCase);
                    using (var file = new FileStream(inner, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
                    using (var archive = new ZipArchive(file, ZipArchiveMode.Create, false, Encoding.UTF8))
                    {
                        var manifestEntry = archive.CreateEntry("modrinth.index.json", CompressionLevel.Optimal);
                        using (var stream = manifestEntry.Open())
                        using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
                            writer.Write(Json.Stringify(manifest));

                        bool includeDisabled = Json.Bool(ExportOption(body, "includeDisabledMods"));
                        if (includeMods || includeDisabled)
                            AddExportDirectory(archive, gameRoot, "mods", "overrides/mods", skips,
                                path => !path.Split('/').Any(part => part.Equals(".connector", StringComparison.OrdinalIgnoreCase))
                                    && (IsDisabledExportMod(path) ? includeDisabled : includeMods));
                        if (includeConfig)
                        {
                            foreach (string folder in new[] { "config", "defaultconfigs", "kubejs", "scripts" })
                                AddExportDirectory(archive, gameRoot, folder, "overrides/" + folder, skips);
                        }
                        if (includeOptions)
                        {
                            AddExportFile(archive, Path.Combine(gameRoot, "options.txt"), "overrides/options.txt");
                            AddExportFile(archive, Path.Combine(gameRoot, "optionsof.txt"), "overrides/optionsof.txt");
                        }
                        if (includeResourcePacks)
                            foreach (string folder in new[] { "resourcepacks", "texturepacks" })
                                AddSelectedExportEntries(archive, gameRoot, folder, ExportOption(body, folder), skips);
                        if (includeShaderPacks)
                            AddSelectedShaderEntries(archive, gameRoot, ExportOption(body, "shaderpacks"),
                                Json.Bool(ExportOption(body, "includeShaderSettings"), true), skips);
                        if (includeSaves) AddSelectedExportEntries(archive, gameRoot, "saves", ExportOption(body, "saves"), skips);
                        if (Json.Bool(ExportOption(body, "includeScreenshots")))
                            AddExportDirectory(archive, gameRoot, "screenshots", "overrides/screenshots", skips);
                        if (Json.Bool(ExportOption(body, "includePersonal")))
                            foreach (string name in new[] { "hotbar.nbt", "command_history.txt" })
                                AddExportFile(archive, Path.Combine(gameRoot, name), "overrides/" + name);
                        if (Json.Bool(ExportOption(body, "includeServers")))
                            AddExportFile(archive, Path.Combine(gameRoot, "servers.dat"), "overrides/servers.dat");
                    }

                    if (bundleLauncher) WriteExportBundle(temp, inner, launcherPath);
                    if (File.Exists(target)) File.Replace(temp, target, backup);
                    else File.Move(temp, target);
                    try { if (File.Exists(backup)) File.Delete(backup); } catch { }
                    return new Dictionary<string, object> { { "ok", true }, { "path", target }, { "format", extension.Substring(1) } };
                }
                catch
                {
                    try { if (File.Exists(temp)) File.Delete(temp); } catch { }
                    try
                    {
                        if (File.Exists(backup))
                        {
                            if (File.Exists(target)) File.Replace(backup, target, null);
                            else File.Move(backup, target);
                        }
                    }
                    catch { /* 保留 .bak 作为恢复副本 */ }
                    throw;
                }
                finally
                {
                    if (bundleLauncher) try { File.Delete(inner); } catch { }
                }
            }
        }

        private static string SanitizeExportName(string name)
        {
            string value = (name ?? "").Trim();
            foreach (char c in Path.GetInvalidFileNameChars()) value = value.Replace(c, '_');
            value = value.TrimEnd('.', ' ');
            return string.IsNullOrWhiteSpace(value) ? "Minecraft" : value;
        }

        private static void AddExportDirectory(ZipArchive archive, string root, string folder, string archiveFolder,
            HashSet<string> skips, Func<string, bool> include = null)
        {
            string source = Path.Combine(root, folder);
            if (!Directory.Exists(source) || (File.GetAttributes(source) & FileAttributes.ReparsePoint) != 0) return;
            string rootPath = Path.GetFullPath(source).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var pending = new Stack<string>();
            pending.Push(rootPath);
            while (pending.Count > 0)
            {
                string current = pending.Pop();
                foreach (string child in Directory.GetDirectories(current))
                {
                    if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) != 0) continue;
                    pending.Push(child);
                }
                foreach (string file in Directory.GetFiles(current))
                {
                    if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) continue;
                    string full = Path.GetFullPath(file);
                    if (!full.StartsWith(rootPath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                        throw new IOException("导出文件超出所选目录：" + full);
                    string relative = full.Substring(rootPath.Length + 1).Replace('\\', '/');
                    if (skips.Contains(full) || (include != null && !include(relative))) continue;
                    AddExportFile(archive, full, archiveFolder + "/" + relative);
                }
            }
        }

        private static void AddExportFile(ZipArchive archive, string source, string entryName)
        {
            if (!File.Exists(source) || (File.GetAttributes(source) & FileAttributes.ReparsePoint) != 0) return;
            CompressionLevel level = source.EndsWith(".jar", StringComparison.OrdinalIgnoreCase)
                || source.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
                ? CompressionLevel.NoCompression : CompressionLevel.Optimal;
            archive.CreateEntryFromFile(source, entryName.Replace('\\', '/'), level);
        }

        public static object Copy(Dictionary<string, object> body)
        {
            string id = Json.Str(body != null && body.ContainsKey("id") ? body["id"] : null);
            string targetId = Json.Str(body != null && body.ContainsKey("targetId") ? body["targetId"] : null);
            string name = Json.Str(body != null && body.ContainsKey("name") ? body["name"] : null);
            string source = Target(id, "saves", name);
            if (!Directory.Exists(source)) throw new InvalidOperationException("存档文件夹不存在");
            string targetRoot = GameRoot(targetId);
            string targetDir = Path.Combine(targetRoot, "saves");
            Directory.CreateDirectory(targetDir);
            string dest = Path.Combine(targetDir, name);
            if (File.Exists(dest) || Directory.Exists(dest)) throw new InvalidOperationException("目标版本已有同名存档");
            string staging = Path.Combine(targetDir, ".pel-save-copy-" + Guid.NewGuid().ToString("N"));
            try
            {
                ContentDrop.CopyDirectory(source, staging);
                Directory.Move(staging, dest); // Publish only a complete copy; never overwrite.
            }
            catch
            {
                try { if (Directory.Exists(staging)) Directory.Delete(staging, true); } catch { }
                throw;
            }
            return new Dictionary<string, object> { { "ok", true }, { "path", dest } };
        }

        internal static async Task<object> RevealMod(Dictionary<string, object> body)
        {
            string id = Json.Str(Json.Pick(body, "id"));
            string name = Json.Str(Json.Pick(body, "name"));
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name)
                || Path.GetFileName(name) != name || name == "." || name == "..")
                throw new ArgumentException("无效的模组文件名");
            if (!Store.ListInstalled(Store.LoadSettings()).Any(row => string.Equals(Json.Str(Json.Pick(row, "id")), id, StringComparison.OrdinalIgnoreCase)))
                throw new IOException("实例不存在，请刷新列表");
            await FolderAccess.OpenAsync(Target(id, "mods", name)).ConfigureAwait(false);
            return new { ok = true };
        }

        public static object Open(Dictionary<string, object> body)
        {
            string id = Json.Str(body != null && body.ContainsKey("id") ? body["id"] : null);
            string name = Json.Str(body != null && body.ContainsKey("name") ? body["name"] : null);
            string path = Target(id, "screenshots", name);
            try
            {
                var psi = new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true };
                System.Diagnostics.Process.Start(psi);
                return new Dictionary<string, object> { { "ok", true } };
            }
            catch (Exception ex)
            {
                return new Dictionary<string, object> { { "ok", false }, { "reason", ex.Message } };
            }
        }
    }
}
