using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;

namespace Geode.Core
{
    public enum RuleOutcome { Allow, Disallow, None }

    /// <summary>Minecraft 的 rules 规则处理（操作系统、CPU 架构、特性开关）。</summary>
    public static class Rules
    {
        public static bool IsAllowed(List<object> rules)
        {
            if (rules == null || rules.Count == 0) return true;
            bool allowed = false;
            foreach (object item in rules)
            {
                var rule = Json.AsObject(item);
                if (rule == null) continue;
                RuleOutcome outcome = Match(rule);
                if (outcome == RuleOutcome.None) continue;
                allowed = outcome == RuleOutcome.Allow;
            }
            return allowed;
        }

        private static RuleOutcome Match(Dictionary<string, object> rule)
        {
            if (Json.Has(rule, "features"))
            {
                var features = Json.Obj(rule, "features");
                foreach (KeyValuePair<string, object> kv in features)
                {
                    bool want = kv.Value is bool && (bool)kv.Value;
                    bool actual = FeatureEnabled(kv.Key);
                    if (want != actual) return RuleOutcome.None;
                }
            }
            if (Json.Has(rule, "os"))
            {
                var os = Json.Obj(rule, "os");
                string name = Json.Str(os, "name", "");
                if (name.Length > 0 && !string.Equals(name, OsName, StringComparison.OrdinalIgnoreCase)) return RuleOutcome.None;
                string arch = Json.Str(os, "arch", "");
                if (arch.Length > 0 && !ArchMatches(arch)) return RuleOutcome.None;
            }
            string action = Json.Str(rule, "action", "allow");
            return string.Equals(action, "disallow", StringComparison.OrdinalIgnoreCase) ? RuleOutcome.Disallow : RuleOutcome.Allow;
        }

        public static bool FeatureEnabled(string feature)
        {
            switch (feature)
            {
                case "is_demo_user": return Config.Current.GetBool("demoMode", false);
                case "has_custom_resolution": return Config.Current.GetBool("customResolution", false);
                case "has_quick_plays_support": return false;
                case "is_quick_play_singleplayer": return false;
                case "is_quick_play_multiplayer": return false;
                case "is_quick_play_realms": return false;
                default: return false;
            }
        }

        public static string OsName
        {
            get
            {
                switch (Environment.OSVersion.Platform)
                {
                    case PlatformID.Win32NT: return "windows";
                    case PlatformID.MacOSX: return "osx";
                    case PlatformID.Unix: return "linux";
                    default: return "windows";
                }
            }
        }

        public static string ArchName
        {
            get
            {
                return Environment.Is64BitOperatingSystem ? "x64" : "x86";
            }
        }

        private static bool ArchMatches(string arch)
        {
            arch = arch.ToLowerInvariant();
            string actual = ArchName;
            if (arch == actual) return true;
            if (arch == "x86" && !Environment.Is64BitOperatingSystem) return true;
            if (arch == "arm64" && actual == "arm64") return true;
            if (arch == "arm32") return false;
            return false;
        }

        /// <summary>合并子库的 rules（子库显式 rules 与父级同时满足才允许）。</summary>
        public static bool AllAllowed(params List<object>[] ruleSets)
        {
            foreach (List<object> rules in ruleSets)
            {
                if (rules == null) continue;
                if (!IsAllowed(rules)) return false;
            }
            return true;
        }
    }

    /// <summary>Maven 坐标 tool：group:artifact:version[:classifier][@ext]</summary>
    public class MavenName
    {
        public string Group = "";
        public string Artifact = "";
        public string Version = "";
        public string Classifier = "";
        public string Extension = "jar";

        public static MavenName Parse(string name)
        {
            var m = new MavenName();
            if (string.IsNullOrEmpty(name)) return m;
            int at = name.IndexOf('@');
            if (at >= 0)
            {
                m.Extension = name.Substring(at + 1);
                name = name.Substring(0, at);
            }
            string[] parts = name.Split(':');
            if (parts.Length > 0) m.Group = parts[0];
            if (parts.Length > 1) m.Artifact = parts[1];
            if (parts.Length > 2) m.Version = parts[2];
            if (parts.Length > 3) m.Classifier = parts[3];
            return m;
        }

        /// <summary>仓库中的相对路径。</summary>
        public string Path
        {
            get
            {
                string file = Artifact + "-" + Version + (Classifier.Length > 0 ? "-" + Classifier : "") + "." + Extension;
                return Group.Replace('.', '/') + "/" + Artifact + "/" + Version + "/" + file;
            }
        }

        public bool IsComplete
        {
            get { return Group.Length > 0 && Artifact.Length > 0 && Version.Length > 0; }
        }

        public override string ToString()
        {
            return Group + ":" + Artifact + ":" + Version + (Classifier.Length > 0 ? ":" + Classifier : "");
        }
    }

    /// <summary>版本 JSON 的封装，提供继承链与合并后的最终视图。</summary>
    public class VersionMeta
    {
        public string Id;
        public Dictionary<string, object> Raw;
        public VersionMeta Parent;
        public string JsonPath;
        public string JarPath;          // 该版本自身 jars（继承后可能被父版本覆盖）
        public string InheritsFrom;
        public string Type = "release";

        public static VersionMeta Load(string versionDir, string id)
        {
            string path = Path.Combine(versionDir, id + ".json");
            if (!File.Exists(path)) return null;
            var obj = Json.AsObject(Json.Parse(File.ReadAllText(path)));
            if (obj == null) return null;
            var meta = new VersionMeta { Id = id, Raw = obj, JsonPath = path };
            meta.InheritsFrom = Json.Str(obj, "inheritsFrom");
            return meta;
        }

        /// <summary>读取完整继承链（父版本在最后）。</summary>
        public static VersionMeta LoadChain(string id)
        {
            VersionMeta root = Load(Paths.VersionDir(id), id);
            if (root == null) return null;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            seen.Add(id);
            VersionMeta current = root;
            while (!string.IsNullOrEmpty(current.InheritsFrom))
            {
                if (seen.Contains(current.InheritsFrom))
                {
                    Log.Warn("版本继承出现循环：" + id);
                    break;
                }
                seen.Add(current.InheritsFrom);
                VersionMeta parent = Load(Paths.VersionDir(current.InheritsFrom), current.InheritsFrom);
                if (parent == null)
                {
                    Log.Warn("缺少父版本 " + current.InheritsFrom + "（" + id + " 的依赖）");
                    break;
                }
                current.Parent = parent;
                current = parent;
            }
            return root;
        }

        /// <summary>沿继承链收集所有层的列表（自身在前，父版本在后）。</summary>
        public List<VersionMeta> Layers()
        {
            var list = new List<VersionMeta>();
            var cur = this;
            while (cur != null)
            {
                list.Add(cur);
                cur = cur.Parent;
            }
            return list;
        }

        public Dictionary<string, object> ChainField(string field)
        {
            var merged = new Dictionary<string, object>(StringComparer.Ordinal);
            var layers = Layers();
            for (int i = layers.Count - 1; i >= 0; i--)
            {
                var d = Json.Obj(layers[i].Raw, field);
                foreach (KeyValuePair<string, object> kv in d) merged[kv.Key] = kv.Value;
            }
            return merged;
        }

        public List<object> MergedLibraries()
        {
            var data = new Dictionary<string, object>
            {
                { "mainClass", MainClass },
                { "libraries", Pel.McVersion.MergeLibraryDeclarations(Layers().AsEnumerable().Reverse()
                    .SelectMany(layer => Pel.Json.Arr(Pel.Json.Pick(layer.Raw, "libraries")))) },
            };
            return Pel.McVersion.RuntimeLibraries(data, Pel.OsCtx.Current(), null);
        }

        public string JarId
        {
            get
            {
                VersionMeta cur = this;
                while (cur != null)
                {
                    if (Json.Has(cur.Raw, "jar")) return Json.Str(cur.Raw, "jar");
                    if (!string.IsNullOrEmpty(cur.InheritsFrom) && cur.Parent == null) return null;
                    cur = cur.Parent;
                }
                return null;
            }
        }

        public string MainClass
        {
            get
            {
                foreach (VersionMeta layer in Layers())
                {
                    string mc = Json.Str(layer.Raw, "mainClass");
                    if (!string.IsNullOrEmpty(mc)) return mc;
                }
                return null;
            }
        }

        public string TypeName
        {
            get
            {
                string t = Json.Str(Raw, "type");
                if (!string.IsNullOrEmpty(t)) return t;
                return InheritsFrom != null ? "modded" : "release";
            }
        }

        public Dictionary<string, object> AssetIndex
        {
            get
            {
                foreach (VersionMeta layer in Layers())
                {
                    var idx = Json.Get(layer.Raw, "assetIndex") as Dictionary<string, object>;
                    if (idx != null) return idx;
                }
                return new Dictionary<string, object>();
            }
        }

        public string AssetsId
        {
            get
            {
                string a = Json.Str(Raw, "assets");
                var idx = AssetIndex;
                string id = Json.Str(idx, "id");
                if (!string.IsNullOrEmpty(id)) return id;
                return string.IsNullOrEmpty(a) ? "legacy" : a;
            }
        }

        public bool RequiresAssetsDownload { get { return AssetsId != "legacy" && AssetsId != "pre-1.6"; } }

        public string ClientJarUrl
        {
            get
            {
                var d = Json.Obj(Raw, "downloads");
                var client = Json.Obj(d, "client");
                return Json.Str(client, "url");
            }
        }

        public string ClientJarSha1
        {
            get
            {
                var d = Json.Obj(Raw, "downloads");
                var client = Json.Obj(d, "client");
                return Json.Str(client, "sha1");
            }
        }

        public long ClientJarSize
        {
            get
            {
                var d = Json.Obj(Raw, "downloads");
                var client = Json.Obj(d, "client");
                return Json.Long(client, "size", -1);
            }
        }

        public string ReleaseTimeText()
        {
            string rt = Json.Str(Raw, "releaseTime");
            DateTime dt;
            if (!string.IsNullOrEmpty(rt) && DateTime.TryParse(rt, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out dt))
                return dt.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            return "—";
        }

        public bool IsModded
        {
            get
            {
                if (!string.IsNullOrEmpty(InheritsFrom)) return true;
                string mc = MainClass;
                return mc != null && (mc.StartsWith("net.fabricmc", StringComparison.OrdinalIgnoreCase)
                    || mc.StartsWith("org.quiltmc", StringComparison.OrdinalIgnoreCase)
                    || mc.StartsWith("cpw.mods", StringComparison.OrdinalIgnoreCase)
                    || mc.StartsWith("net.minecraftforge", StringComparison.OrdinalIgnoreCase)
                    || mc.StartsWith("net.neoforged", StringComparison.OrdinalIgnoreCase));
            }
        }

        /// <summary>该版本需要的 Java 主版本号（官方规则优先，缺失时按游戏版本推断）。</summary>
        public int RequiredJavaMajor()
        {
            foreach (VersionMeta layer in Layers())
            {
                var jv = Json.Get(layer.Raw, "javaVersion") as Dictionary<string, object>;
                if (jv != null)
                {
                    int major = Json.Int(jv, "majorVersion", 0);
                    if (major > 0) return major;
                }
            }
            return DefaultJavaMajor(Json.Str(Raw, "id") ?? Id);
        }

        public static int DefaultJavaMajor(string versionId)
        {
            // 官方在 1.18 起要求 Java 17；1.20.5 起要求 Java 21。旧版本读 javaVersion 字段即可。
            string clean = versionId ?? "";
            int dash = clean.IndexOf('-');
            if (dash > 0) clean = clean.Substring(0, dash);
            int snapshotMajor = 0;
            if (int.TryParse(clean.Split('.')[0], out snapshotMajor) && snapshotMajor >= 22)
                return 21; // 新版本号体系（如 25.x / 26.x）默认 Java 21
            if (U.CompareVersion(clean, "1.20.5") >= 0) return 21;
            if (U.CompareVersion(clean, "1.18") >= 0) return 17;
            if (U.CompareVersion(clean, "1.17") >= 0) return 16;
            return 8;
        }
    }

    public class VersionSummary
    {
        public string Id;

        /// <summary>列表里直接显示版本号。</summary>
        public override string ToString() { return Id; }

        public string Type;
        public string ReleaseTime;
        public string Url;

        public DateTime ReleaseDateCache;

        public DateTime ReleaseDate
        {
            get
            {
                if (ReleaseDateCache == DateTime.MinValue)
                {
                    DateTime dt;
                    ReleaseDateCache = DateTime.TryParse(ReleaseTime, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out dt) ? dt : DateTime.MinValue;
                }
                return ReleaseDateCache;
            }
        }

        public bool IsSnapshot
        {
            get { return string.Equals(Type, "snapshot", StringComparison.OrdinalIgnoreCase); }
        }

        public bool IsRelease
        {
            get { return !IsSnapshot && !string.Equals(Type, "old_beta", StringComparison.OrdinalIgnoreCase) && !string.Equals(Type, "old_alpha", StringComparison.OrdinalIgnoreCase); }
        }
    }

    /// <summary>平台相关的判定工具。</summary>
    public static class Platform
    {
        public static bool IsNativeClassifier(string classifier)
        {
            return !string.IsNullOrEmpty(classifier)
                && classifier.StartsWith("natives-", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>判断 natives 分类器是否匹配当前平台（windows / windows-x86 / windows-arm64 等）。</summary>
        public static bool NativeClassifierMatchesOs(string classifier)
        {
            string os = Rules.OsName;
            if (!classifier.StartsWith("natives-" + os, StringComparison.OrdinalIgnoreCase)) return false;
            string suffix = classifier.Substring(("natives-" + os).Length);
            if (suffix.Length == 0) return true;
            if (suffix == "-x86") return !Environment.Is64BitOperatingSystem;
            if (suffix == "-arm64")
            {
                try
                {
                    // 以当前进程的真实架构为准；不要只看环境变量，否则 x64 进程
                    // 也可能把 windows-arm64 的 LWJGL native 放进 classpath。
                    return System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture
                        == System.Runtime.InteropServices.Architecture.Arm64;
                }
                catch
                {
                    return string.Equals(Environment.GetEnvironmentVariable("PROCESSOR_ARCHITECTURE"), "ARM64", StringComparison.OrdinalIgnoreCase);
                }
            }
            if (suffix == "-patch") return os != "windows";
            return false;
        }
    }

    /// <summary>Mojang 版本清单。</summary>
    public static class VersionList
    {
        private static readonly object Sync = new object();
        private static DateTime _fetchedAt = DateTime.MinValue;
        private static List<VersionSummary> _versions;
        private static string _latestRelease;
        private static string _latestSnapshot;

        public static List<VersionSummary> All
        {
            get
            {
                lock (Sync) { return _versions == null ? new List<VersionSummary>() : new List<VersionSummary>(_versions); }
            }
        }

        public static string LatestRelease { get { lock (Sync) return _latestRelease; } }
        public static string LatestSnapshot { get { lock (Sync) return _latestSnapshot; } }
        public static DateTime FetchedAt { get { lock (Sync) return _fetchedAt; } }

        public static List<VersionSummary> Fetch(Job job, bool forceRefresh)
            => FetchCore(job, forceRefresh, null);

        internal static string RequireUrl(string id, Job job)
        {
            var entry = FetchCore(job, false, id).Find(v => string.Equals(v.Id, id, StringComparison.OrdinalIgnoreCase));
            if (entry == null) throw new IOException("版本清单里没有 " + id);
            return entry.Url;
        }

        private static List<VersionSummary> FetchCore(Job job, bool forceRefresh, string requiredId)
        {
            if (job != null) job.Phase = "获取版本清单";
            var manifest = Pel.McVersion.ManifestAsync(forceRefresh, job?.CancellationToken ?? CancellationToken.None,
                requiredId).GetAwaiter().GetResult();
            var list = new List<VersionSummary>();
            foreach (object item in Pel.Json.Arr(Json.Get(manifest, "versions")))
            {
                var v = Json.AsObject(item);
                if (string.IsNullOrWhiteSpace(Json.Str(v, "id")) || string.IsNullOrWhiteSpace(Json.Str(v, "url"))) continue;
                list.Add(new VersionSummary
                {
                    Id = Json.Str(v, "id"),
                    Type = Json.Str(v, "type", "release"),
                    ReleaseTime = Json.Str(v, "releaseTime", ""),
                    Url = Json.Str(v, "url")
                });
            }
            string latestRelease = null, latestSnapshot = null;
            var latest = Json.Obj(manifest, "latest");
            latestRelease = Json.Str(latest, "release");
            latestSnapshot = Json.Str(latest, "snapshot");
            lock (Sync)
            {
                _versions = list;
                _latestRelease = latestRelease;
                _latestSnapshot = latestSnapshot;
                _fetchedAt = DateTime.UtcNow;
            }
            Log.Info("已读取版本清单，共 " + list.Count + " 个版本");
            return new List<VersionSummary>(list);
        }

        /// <summary>获取某个版本的完整 JSON 并写入 versions 目录。</summary>
        public static VersionMeta FetchVersionJson(string id, string url, Job job)
        {
            if (job != null) job.Phase = "下载版本信息 " + id;
            var ct = job?.CancellationToken ?? CancellationToken.None;
            var json = Pel.McVersion.VersionJsonAsync(id, url, ct).GetAwaiter().GetResult();
            ct.ThrowIfCancellationRequested();
            string text = Json.Stringify(json, false);
            string path = Paths.VersionJson(id);
            U.WriteAllText(path, text);
            return VersionMeta.Load(Paths.VersionDir(id), id);
        }

        /// <summary>本地已安装的版本 ID 列表（存在 json 才算）。</summary>
        public static List<string> Installed()
        {
            var list = new List<string>();
            foreach (string dir in Pel.Store.VersionDirectories(Pel.Store.LoadSettings()))
            {
                string id = Path.GetFileName(dir);
                if (File.Exists(Path.Combine(dir, id + ".json"))) list.Add(id);
            }
            list.Sort(delegate (string a, string b) { return -U.CompareVersion(a, b); });
            return list;
        }
    }
}
