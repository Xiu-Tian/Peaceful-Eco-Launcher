using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Pel
{
    internal static class LoaderModAudit
    {
        internal sealed class Mod
        {
            public string File, Status, Reason;
            internal readonly Dictionary<string, string> Ids = new Dictionary<string, string>(StringComparer.Ordinal);
            internal readonly Dictionary<string, string> Requires = new Dictionary<string, string>(StringComparer.Ordinal);
            internal readonly HashSet<string> Loaders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            internal bool Complete = true;
            public object ToJson() => new { file = File, status = Status, reason = Reason };
        }

        private static string Read(ZipArchive zip, string name)
        {
            var entry = zip.GetEntry(name);
            if (entry == null) return null;
            if (entry.Length <= 0 || entry.Length > 1024 * 1024) throw new InvalidDataException();
            using (var reader = new StreamReader(entry.Open(), Encoding.UTF8, true))
                return reader.ReadToEnd();
        }

        private static void JsonMetadata(Mod m, string text, bool quilt)
        {
            var root = Json.Obj(Json.Parse(text));
            var data = quilt ? Json.Obj(Json.Pick(root, "quilt_loader")) : root;
            string id = Json.Str(Json.Pick(data, "id")), version = Json.Str(Json.Pick(data, "version"));
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(version)) { m.Complete = false; return; }
            m.Ids[id] = version;
            m.Loaders.Add(quilt ? "quilt" : "fabric");
            if (quilt)
            {
                foreach (object raw in Json.Arr(Json.Pick(data, "depends")))
                {
                    var dep = Json.Obj(raw);
                    if (dep == null) { m.Complete = false; continue; }
                    if (Json.Bool(Json.Pick(dep, "optional"))) continue;
                    string key = Json.Str(Json.Pick(dep, "id"));
                    var range = Json.Pick(dep, "versions");
                    if (string.IsNullOrEmpty(key) || !(range is string)) { m.Complete = false; continue; }
                    m.Requires[key] = (string)range;
                }
                if (Json.Pick(data, "breaks") != null) m.Complete = false;
            }
            else
            {
                var deps = Json.Obj(Json.Pick(data, "depends"));
                if (deps != null) foreach (var kv in deps)
                {
                    if (kv.Value is string range) m.Requires[kv.Key] = range;
                    else if (Json.Arr(kv.Value).Length == 1 && Json.Arr(kv.Value)[0] is string one) m.Requires[kv.Key] = one;
                    else m.Complete = false;
                }
                if (Json.Pick(data, "breaks") != null || Json.Pick(data, "jars") != null) m.Complete = false;
            }
        }

        private static string TomlValue(string block, string key)
        {
            var match = Regex.Match(block, @"(?m)^\s*" + Regex.Escape(key) + @"\s*=\s*[""']([^""'\r\n]+)[""']\s*(?:#.*)?$");
            return match.Success ? match.Groups[1].Value : null;
        }

        private static void TomlMetadata(Mod m, string text, string loader)
        {
            m.Loaders.Add(loader);
            var sections = Regex.Split(text, @"(?m)(?=^\s*\[\[)");
            foreach (string block in sections)
            {
                if (Regex.IsMatch(block, @"^\s*\[\[mods\]\]"))
                {
                    string id = TomlValue(block, "modId"), version = TomlValue(block, "version");
                    if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(version) || version.Contains("$" + "{")) m.Complete = false;
                    else m.Ids[id] = version;
                }
                else if (Regex.IsMatch(block, @"^\s*\[\[dependencies\."))
                {
                    string id = TomlValue(block, "modId"), range = TomlValue(block, "versionRange");
                    if (Regex.IsMatch(block, @"(?m)^\s*mandatory\s*=\s*false") ||
                        Regex.IsMatch(block, @"(?m)^\s*type\s*=\s*[""']optional[""']")) continue;
                    if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(range)) m.Complete = false;
                    else m.Requires[id] = range;
                }
                else if (block.TrimStart().StartsWith("[[")) m.Complete = false;
            }
            if (m.Ids.Count == 0) m.Complete = false;
            // Maven ranges and substitution are not Fabric version predicates.
            // Keep complex or unrecognized constraints unknown rather than guessing.
        }

        internal static Mod ReadMod(string path)
        {
            var m = new Mod { File = Path.GetFileName(path) };
            try
            {
                using (var zip = ZipFile.OpenRead(path))
                {
                    string fabric = Read(zip, "fabric.mod.json"), quilt = Read(zip, "quilt.mod.json");
                    string neo = Read(zip, "META-INF/neoforge.mods.toml"), forge = Read(zip, "META-INF/mods.toml");
                    // Multi-loader archives can have different dependency sets; do not
                    // combine their declarations into a false positive.
                    int count = new[] { fabric, quilt, neo, forge }.Count(x => x != null);
                    if (count != 1) m.Complete = false;
                    if (fabric != null) JsonMetadata(m, fabric, false);
                    if (quilt != null) JsonMetadata(m, quilt, true);
                    if (neo != null) TomlMetadata(m, neo, "neoforge");
                    if (forge != null) TomlMetadata(m, forge, "forge");
                    if (zip.GetEntry("META-INF/jarjar/metadata.json") != null) m.Complete = false;
                }
            }
            catch (Exception ex) when (ex is IOException || ex is InvalidDataException || ex is UnauthorizedAccessException || ex is Geode.Core.JsonException || ex is ArgumentException)
            { m.Complete = false; m.Loaders.Clear(); }
            return m;
        }

        private static bool TryMatch(string version, string range, out bool matches)
        {
            matches = false;
            if (string.IsNullOrWhiteSpace(version) || string.IsNullOrWhiteSpace(range)) return false;
            // Handle a simple Maven interval only when both bounds are numeric.
            var interval = Regex.Match(range, @"^(\[|\()(\d+(?:\.\d+)*),(\d+(?:\.\d+)*)(\]|\))$");
            if (interval.Success)
            {
                string lower = (interval.Groups[1].Value == "[" ? ">=" : ">") + interval.Groups[2].Value;
                string upper = (interval.Groups[4].Value == "]" ? "<=" : "<") + interval.Groups[3].Value;
                return TryMatch(version, lower + " " + upper, out matches);
            }
            var exact = Regex.Match(range, @"^\[(\d+(?:\.\d+)*)\]$");
            if (exact.Success) return TryMatch(version, "=" + exact.Groups[1].Value, out matches);
            // Only evaluate a deliberately small, unambiguous subset.
            if (range == "*") { matches = true; return true; }
            if (!Regex.IsMatch(version, @"^\d+(?:\.\d+)*$") ||
                !Regex.IsMatch(range, @"^(?:>=|<=|>|<|=)?\d+(?:\.\d+)*(?:\s+(?:>=|<=|>|<|=)?\d+(?:\.\d+)*)*$")) return false;
            matches = Geode.Core.FabricModCompatibility.Matches(version, range);
            return true;
        }

        internal static List<Mod> Inspect(string modsDir, string mc, string loader, string loaderVersion)
        {
            var result = new List<Mod>();
            if (Directory.Exists(modsDir))
                foreach (string path in Directory.EnumerateFiles(modsDir, "*.jar", SearchOption.TopDirectoryOnly))
                {
                    result.Add(ReadMod(path));
                }
            var ids = new Dictionary<string, string>(StringComparer.Ordinal) { ["minecraft"] = mc };
            if (loader == "fabric") ids["fabricloader"] = loaderVersion;
            if (loader == "quilt") ids["quilt_loader"] = loaderVersion;
            if (loader == "forge") ids["forge"] = loaderVersion;
            if (loader == "neoforge") ids["neoforge"] = loaderVersion;
            var candidates = result.Where(m => m.Loaders.Contains(loader)).ToList();
            foreach (var mod in candidates)
                foreach (var kv in mod.Ids)
                    if (!ids.ContainsKey(kv.Key)) ids[kv.Key] = kv.Value;
            foreach (var m in result)
            {
                m.Status = "unknown"; m.Reason = "元数据不足或依赖约束无法确认";
                if (loader == "vanilla") { m.Status = "incompatible"; m.Reason = "原版不加载模组"; continue; }
                if (m.Loaders.Count == 0) continue;
                if (!m.Loaders.Contains(loader))
                {
                    // Quilt may load some Fabric mods; legacy NeoForge can use Forge metadata.
                    if ((loader == "quilt" && m.Loaders.Contains("fabric")) ||
                        (loader == "neoforge" && m.Loaders.Contains("forge"))) continue;
                    m.Status = "incompatible"; m.Reason = "未声明目标加载器"; continue;
                }
                bool complete = m.Complete && m.Requires.ContainsKey("minecraft"), bad = false;
                foreach (var dep in m.Requires)
                {
                    if (!ids.TryGetValue(dep.Key, out string version)) { complete = false; continue; }
                    if (!TryMatch(version, dep.Value, out bool match)) { complete = false; continue; }
                    if (!match) { bad = true; m.Reason = dep.Key + " 版本不满足 " + dep.Value; break; }
                }
                if (bad) m.Status = "incompatible";
                else if (complete) { m.Status = "compatible"; m.Reason = "声明的加载器和已知依赖约束匹配"; }
            }
            // A dependency on a mod that cannot be loaded is not a confirmed match.
            for (int pass = 0; pass < result.Count; pass++)
            {
                bool changed = false;
                foreach (var m in result.Where(x => x.Status == "compatible"))
                foreach (string dependency in m.Requires.Keys)
                {
                    var providers = candidates.Where(x => x.Ids.ContainsKey(dependency)).ToList();
                    if (providers.Count > 1 || (providers.Count == 1 && providers[0].Status != "compatible"))
                    {
                        m.Status = "unknown"; m.Reason = "依赖模组状态无法确认：" + dependency;
                        changed = true; break;
                    }
                }
                if (!changed) break;
            }
            return result;
        }
    }
}
