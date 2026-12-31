using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Pel
{
    // Read-only display metadata. Never rewrite a foreign profile or infer identity from its display name.
    internal sealed class LocalVersionIdentity
    {
        public string Mc = "", Loader = "", LoaderVersion = "", ClientJar = "";
        private string clientSha1;
        private static readonly Regex GameVersion = new Regex(@"^(?:\d+\.\d+(?:\.\d+)?(?:-(?:pre|rc)\d+)?|\d{2}w\d{2}[a-z]|[ab]\d+\.\d+(?:\.\d+)?(?:_\d+)?)$", RegexOptions.IgnoreCase);
        internal static bool IsGameVersion(string value) { return !string.IsNullOrEmpty(value) && GameVersion.IsMatch(value); }
        private static string S(Dictionary<string, object> data, params string[] path) { return Json.Str(Json.Pick(data, path), ""); }

        // Minecraft launchers commonly key the instance by its directory, but users may rename
        // that directory without renaming the JSON/JAR inside it. Prefer the canonical filename;
        // otherwise apply HMCL-like manifest selection without modifying any files.
        internal static string FindManifestFile(string directory, string directoryId)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(directory) || string.IsNullOrWhiteSpace(directoryId)
                    || directoryId != Path.GetFileName(directoryId)
                    || directoryId.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return null;
                string canonical = Path.Combine(directory, directoryId + ".json");
                if (File.Exists(canonical)) return canonical;
                var candidates = Directory.GetFiles(directory, "*.json", SearchOption.TopDirectoryOnly)
                    .OrderBy(path => Path.GetFileName(path), StringComparer.OrdinalIgnoreCase)
                    .Take(128).Where(path => new FileInfo(path).Length <= 8 * 1024 * 1024).ToArray();
                if (candidates.Length == 1) return candidates[0];
                foreach (string candidate in candidates)
                {
                    try
                    {
                        var data = Json.Obj(Json.Parse(File.ReadAllText(candidate, Encoding.UTF8)));
                        if (data == null) continue;
                        if (!string.IsNullOrWhiteSpace(S(data, "mainClass"))
                            || !string.IsNullOrWhiteSpace(S(data, "inheritsFrom"))
                            || Json.Arr(Json.Pick(data, "patches")).Length > 0)
                            return candidate;
                    }
                    catch { }
                }
            }
            catch { }
            return null;
        }

        internal sealed class Reader
        {
            private readonly Settings settings;
            private readonly Dictionary<string, LocalVersionIdentity> cache = new Dictionary<string, LocalVersionIdentity>(StringComparer.OrdinalIgnoreCase);
            private readonly HashSet<string> visiting = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            internal readonly HashSet<string> Parents = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            internal Reader(Settings value) { settings = value; }
            private string PathFor(string id, string ext)
            {
                if (string.IsNullOrWhiteSpace(id) || id == "." || id == ".." || id != Path.GetFileName(id) || id.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return null;
                try { return Path.Combine(Store.VersionDir(settings, id), id + ext); }
                catch { return null; }
            }
            private static string SafeSibling(string directory, string name, string ext)
            {
                if (string.IsNullOrWhiteSpace(name) || name == "." || name == ".." || name != Path.GetFileName(name)
                    || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return null;
                return Path.Combine(directory, name + ext);
            }
            internal LocalVersionIdentity Read(string id, Dictionary<string, object> raw = null, string manifestPath = null)
            {
                if (string.IsNullOrWhiteSpace(id)) return new LocalVersionIdentity();
                LocalVersionIdentity known;
                if (cache.TryGetValue(id, out known)) return known;
                if (visiting.Count >= 32 || !visiting.Add(id)) return new LocalVersionIdentity();
                try
                {
                    string path = manifestPath ?? FindManifestFile(Store.VersionDir(settings, id), id);
                    if (path == null) return new LocalVersionIdentity();
                    if (raw == null)
                    {
                        if (!File.Exists(path) || new FileInfo(path).Length > 8 * 1024 * 1024) return new LocalVersionIdentity();
                        raw = Json.Obj(Json.Parse(File.ReadAllText(path, Encoding.UTF8)));
                    }
                    if (raw == null) return new LocalVersionIdentity();
                    var answer = FromData(raw);
                    answer.clientSha1 = S(raw, "downloads", "client", "sha1");
                    string parentId = S(raw, "inheritsFrom");
                    if (!string.IsNullOrEmpty(parentId) && PathFor(parentId, ".json") != null)
                    {
                        Parents.Add(parentId);
                        var parent = Read(parentId);
                        if (string.IsNullOrEmpty(answer.Mc)) answer.Mc = !string.IsNullOrEmpty(parent.Mc) ? parent.Mc : IsGameVersion(parentId) ? parentId : "";
                        if (string.IsNullOrEmpty(answer.Loader)) { answer.Loader = parent.Loader; answer.LoaderVersion = parent.LoaderVersion; }
                        answer.ClientJar = parent.ClientJar;
                        if (string.IsNullOrEmpty(answer.clientSha1)) answer.clientSha1 = parent.clientSha1;
                    }
                    string jarId = S(raw, "jar"), jarPath = PathFor(string.IsNullOrEmpty(jarId) ? id : jarId, ".jar");
                    string localJar = SafeSibling(Path.GetDirectoryName(path), string.IsNullOrEmpty(jarId) ? id : jarId, ".jar");
                    if ((jarPath == null || !File.Exists(jarPath)) && localJar != null && File.Exists(localJar)) jarPath = localJar;
                    if ((jarPath == null || !File.Exists(jarPath))
                        && !string.Equals(Path.GetFileNameWithoutExtension(path), id, StringComparison.OrdinalIgnoreCase))
                    {
                        string manifestJar = SafeSibling(Path.GetDirectoryName(path), Path.GetFileNameWithoutExtension(path), ".jar");
                        if (manifestJar != null && File.Exists(manifestJar)) jarPath = manifestJar;
                    }
                    if (jarPath != null && File.Exists(jarPath) && new FileInfo(jarPath).Length > 0) answer.ClientJar = jarPath;
                    else if (!string.IsNullOrEmpty(jarId) && !string.Equals(jarId, id, StringComparison.OrdinalIgnoreCase)
                        && !string.IsNullOrEmpty(answer.clientSha1) && answer.clientSha1.Length == 40)
                    {
                        // Some foreign launchers retain the original jar alias after copying/renaming
                        // the client. Only prefer that copy if it matches the declared client.
                        string own = PathFor(id, ".jar");
                        if (own != null && Geode.Core.FileTransfer.IsUsable(own, answer.clientSha1, 0)) answer.ClientJar = own;
                    }
                    if (string.IsNullOrEmpty(answer.Mc) && IsGameVersion(jarId)) answer.Mc = jarId;
                    if (string.IsNullOrEmpty(answer.Mc) && !string.IsNullOrEmpty(answer.ClientJar)) answer.Mc = VersionFromJar(answer.ClientJar);
                    if (string.IsNullOrEmpty(answer.Loader) && S(raw, "mainClass") == "net.minecraft.client.main.Main") answer.Loader = "vanilla";
                    cache[id] = answer;
                    return answer;
                }
                catch { return new LocalVersionIdentity(); }
                finally { visiting.Remove(id); }
            }
        }

        private static string VersionFromJar(string path)
        {
            try
            {
                using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var zip = new ZipArchive(file, ZipArchiveMode.Read))
                {
                    var entry = zip.GetEntry("version.json");
                    if (entry == null || entry.Length > 65536) return "";
                    using (var reader = new StreamReader(entry.Open(), Encoding.UTF8))
                    { string id = S(Json.Obj(Json.Parse(reader.ReadToEnd())), "id"); return IsGameVersion(id) ? id : ""; }
                }
            }
            catch { return ""; }
        }

        internal static LocalVersionIdentity FromData(Dictionary<string, object> data)
        {
            var result = new LocalVersionIdentity();
            Action<string> mc = value => { if (string.IsNullOrEmpty(result.Mc) && IsGameVersion(value)) result.Mc = value; };
            mc(Json.Str(Pel.VersionBranding.Read(data, Pel.VersionBranding.Minecraft)));
            foreach (string key in new[] { "minecraftVersion", "clientVersion" }) mc(S(data, key));
            // Arguments can be modern arrays with conditional values, or a legacy command line.
            var args = new List<string>();
            foreach (var raw in Json.Arr(Json.Pick(data, "arguments", "game")))
            {
                var obj = Json.Obj(raw);
                if (obj == null) args.Add(Json.Str(raw));
                else {
                    var value = Json.Pick(obj, "value");
                    if (value is string) args.Add((string)value);
                    else foreach (var v in Json.Arr(value)) args.Add(Json.Str(v));
                }
            }
            string legacy = S(data, "minecraftArguments");
            foreach (Match match in Regex.Matches(legacy ?? "", "(?:\\\"[^\\\"]*\\\"|'[^']*'|\\S+)")) args.Add(match.Value.Trim('"', '\''));
            Func<string, string> argument = key => {
                for (int i = 0; i < args.Count; i++)
                { if (args[i] == key && i + 1 < args.Count) return args[i + 1]; if (args[i] != null && args[i].StartsWith(key + "=", StringComparison.Ordinal)) return args[i].Substring(key.Length + 1); }
                return "";
            };
            mc(argument("--fml.mcVersion"));
            int rank = 0;
            Action<string, string, int> loader = (kind, version, priority) => {
                if (priority < rank) return;
                if (priority > rank || !string.IsNullOrEmpty(version)) { result.Loader = kind; result.LoaderVersion = version ?? ""; rank = priority; }
            };
            string explicitLoader = Json.Str(Pel.VersionBranding.Read(data, Pel.VersionBranding.Loader), "").ToLowerInvariant();
            if (new[] { "fabric", "quilt", "forge", "neoforge", "liteloader", "optifine" }.Contains(explicitLoader)) loader(explicitLoader, Json.Str(Pel.VersionBranding.Read(data, Pel.VersionBranding.LoaderVersion)), 100);
            string forgeGroup = argument("--fml.forgeGroup"), neoVersion = argument("--fml.neoForgeVersion");
            if (!string.IsNullOrEmpty(neoVersion)) loader("neoforge", neoVersion, 90);
            else if (!string.IsNullOrEmpty(argument("--fml.forgeVersion"))) loader(forgeGroup == "net.neoforged" ? "neoforge" : "forge", argument("--fml.forgeVersion"), 90);
            foreach (var raw in Json.Arr(Json.Pick(data, "libraries")))
            {
                string name = S(Json.Obj(raw), "name"); var parts = (name ?? "").Split(':');
                if (parts.Length < 3) continue;
                string group = parts[0], artifact = parts[1], version = parts[2].Split('@')[0];
                if (group == "net.fabricmc" && artifact == "fabric-loader") loader("fabric", version, 80);
                else if (group == "org.quiltmc" && artifact == "quilt-loader") loader("quilt", version, 85);
                else if ((group == "net.minecraftforge" || group == "net.neoforged") && new[] { "forge", "neoforge", "fmlloader" }.Contains(artifact))
                {
                    var split = Regex.Match(version, @"^(\d+\.\d+(?:\.\d+)?)-(\d.+)$");
                    if (split.Success) { mc(split.Groups[1].Value); version = split.Groups[2].Value; }
                    else if (artifact == "fmlloader") version = ""; // Auxiliary FML version is not necessarily the Forge distribution version.
                    loader(group == "net.neoforged" ? "neoforge" : "forge", version,
                        group == "net.neoforged" ? (artifact == "fmlloader" ? 85 : 88) : (artifact == "fmlloader" ? 75 : 80));
                }
                else if (group == "com.mumfrey" && artifact == "liteloader") { mc(version.Split('-')[0]); loader("liteloader", version, 40); }
                else if (group.Equals("optifine", StringComparison.OrdinalIgnoreCase) && artifact.Equals("OptiFine", StringComparison.OrdinalIgnoreCase))
                {
                    var split = Regex.Match(version, @"^(\d+\.\d+(?:\.\d+)?)_(.+)$");
                    if (split.Success) { mc(split.Groups[1].Value); version = split.Groups[2].Value; }
                    loader("optifine", version, 30);
                }
                if ((group == "net.fabricmc" && artifact == "intermediary") || (group == "org.quiltmc" && artifact == "hashed")) mc(version);
                if ((group == "net.minecraft" && artifact == "client") || (group == "de.oceanlabs.mcp" && artifact == "mcp_config")) mc(version.Split('-')[0]);
            }
            foreach (var raw in Json.Arr(Json.Pick(data, "patches")))
            {
                var patch = Json.Obj(raw); string id = S(patch, "id"), version = S(patch, "version");
                mc(S(patch, "gameVersion"));
                if (id == "game" || id == "net.minecraft") mc(version);
                else if (id == "liteloader" || id == "com.mumfrey.liteloader") loader("liteloader", version, 20);
                else if (id == "forge" || id == "net.minecraftforge") loader("forge", version, 80);
                else if (id == "neoforge" || id == "net.neoforged") loader("neoforge", version, 85);
                else if (id == "fabric" || id == "net.fabricmc.fabric-loader") loader("fabric", version, 80);
                else if (id == "quilt" || id == "org.quiltmc.quilt-loader") loader("quilt", version, 85);
            }
            string main = S(data, "mainClass");
            if (args.Any(v => v != null && v.StartsWith("com.mumfrey.liteloader.launch.", StringComparison.Ordinal))) loader("liteloader", "", 20);
            if (args.Any(v => v != null && v.StartsWith("optifine.OptiFine", StringComparison.Ordinal))) loader("optifine", "", 20);
            if (main.StartsWith("net.fabricmc.loader.", StringComparison.Ordinal)) loader("fabric", "", 10);
            else if (main.StartsWith("org.quiltmc.loader.", StringComparison.Ordinal)) loader("quilt", "", 10);
            else if (main.StartsWith("cpw.mods.fml.", StringComparison.Ordinal) || main.StartsWith("net.minecraftforge.", StringComparison.Ordinal)) loader("forge", "", 10);
            mc(S(data, "inheritsFrom")); mc(S(data, "id"));
            return result;
        }
    }
}
