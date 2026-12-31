using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Pel
{
    internal sealed class OsCtx
    {
        public string Name;   // windows / osx / linux
        public string Arch;   // x86 / x86_64 / arm64
        public string Version;

        public static OsCtx Current()
        {
            string name = Environment.OSVersion.Platform == PlatformID.MacOSX ? "osx" : "windows";
            string arch = Environment.Is64BitProcess ? "x86_64" : "x86";
            try
            {
                if (System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture == System.Runtime.InteropServices.Architecture.Arm64)
                    arch = "arm64";
            }
            catch (TypeLoadException) { }
            return new OsCtx { Name = name, Arch = arch, Version = Environment.OSVersion.Version.ToString(2) };
        }
    }

    /// <summary>Mojang 的 rules 求值：决定某条库 / 某个参数在当前离线系统上是否生效</summary>
    internal static class Rules
    {
        public static bool Match(object ruleObj, OsCtx ctx, Dictionary<string, object> features)
        {
            var rule = Json.Obj(ruleObj);
            if (rule == null) return false;

            var os = Json.Obj(rule.ContainsKey("os") ? rule["os"] : null);
            if (os != null)
            {
                var name = Json.Str(os.ContainsKey("name") ? os["name"] : null);
                if (!string.IsNullOrEmpty(name) && !string.Equals(name, ctx.Name, StringComparison.OrdinalIgnoreCase)) return false;
                var arch = Json.Str(os.ContainsKey("arch") ? os["arch"] : null);
                if (!string.IsNullOrEmpty(arch) && !string.Equals(NormalizeArch(arch), NormalizeArch(ctx.Arch), StringComparison.OrdinalIgnoreCase)) return false;
                var version = Json.Str(Json.Pick(os, "version"), "");
                if (version.Length != 0)
                {
                    if (string.IsNullOrEmpty(ctx.Version)) return false;
                    try
                    {
                        if (!System.Text.RegularExpressions.Regex.IsMatch(ctx.Version, version,
                            System.Text.RegularExpressions.RegexOptions.None, TimeSpan.FromMilliseconds(100))) return false;
                    }
                    catch (ArgumentException) { return false; }
                    catch (System.Text.RegularExpressions.RegexMatchTimeoutException) { return false; }
                }
            }

            var feat = Json.Obj(rule.ContainsKey("features") ? rule["features"] : null);
            if (feat != null)
            {
                foreach (var kv in feat)
                {
                    bool want = Json.Bool(kv.Value);
                    bool has = features != null && features.ContainsKey(kv.Key) && Json.Bool(features[kv.Key]);
                    if (want != has) return false;
                }
            }
            return true;
        }

        private static string NormalizeArch(string arch)
        {
            if (string.Equals(arch, "x64", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(arch, "amd64", StringComparison.OrdinalIgnoreCase)) return "x86_64";
            return string.Equals(arch, "aarch64", StringComparison.OrdinalIgnoreCase) ? "arm64" : arch;
        }

        internal static bool MatchesNative(string classifier, OsCtx ctx)
        {
            if (!Geode.Core.Platform.IsNativeClassifier(classifier)) return true;
            string prefix = "natives-" + ctx.Name;
            if (!classifier.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
            string suffix = classifier.Substring(prefix.Length);
            return suffix.Length == 0 || (suffix == "-patch" && ctx.Name != "windows") ||
                (suffix.StartsWith("-", StringComparison.Ordinal) &&
                 string.Equals(NormalizeArch(suffix.Substring(1)), NormalizeArch(ctx.Arch), StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>没有 rules = 一律允许；有 rules 则从「不允许」开始，最后命中的 action 说了算</summary>
        public static bool Check(object rulesObj, OsCtx ctx, Dictionary<string, object> features = null)
        {
            var rules = Json.Arr(rulesObj);
            if (rules.Length == 0) return true;
            bool allowed = false;
            foreach (var r in rules)
            {
                if (Match(r, ctx, features))
                {
                    var action = Json.Str(Json.Pick(r, "action"));
                    allowed = action == "allow";
                }
            }
            return allowed;
        }

        /// <summary>老版本库的 natives 字段：{ windows: "natives-windows-${arch}" }</summary>
        public static string NativeClassifier(object libObj, OsCtx ctx)
        {
            var one = Json.Str(Json.Pick(libObj, "natives", ctx.Name));
            if (string.IsNullOrEmpty(one)) return null;
            return one.Replace("${arch}", ctx.Arch == "x86" ? "32" : "64");
        }
    }

    internal sealed class VersionRef
    {
        public Dictionary<string, object> Data;   // 合并 inheritsFrom 之后的结果，用于启动
        public Dictionary<string, object> Raw;    // 原始 JSON，写进 versions/<id>/<id>.json
        public string ClientFrom;
        public string ReleaseTime;
    }

    internal static class McVersion
    {
        public const string ManifestUrl = Geode.Core.Sources.MojangMeta + Geode.Core.Sources.ManifestPath;

        private static Dictionary<string, object> _manifestCache;
        private static DateTime _manifestAt = DateTime.MinValue;
        private static readonly SemaphoreSlim ManifestGate = new SemaphoreSlim(1, 1);

        public static async Task<Dictionary<string, object>> ManifestAsync(bool force = false,
            CancellationToken ct = default, string requiredId = null)
        {
            // 镜像可能还没同步新版本。指定版本时，缓存或在线清单里找不到它就继续换源。
            bool Usable(Dictionary<string, object> manifest)
            {
                if (string.IsNullOrWhiteSpace(Json.Pick(manifest, "latest", "release") as string)) return false;
                foreach (var row in Json.Arr(Json.Pick(manifest, "versions")))
                {
                    var id = Json.Pick(row, "id") as string;
                    if (string.IsNullOrWhiteSpace(id) || (requiredId != null
                        && !string.Equals(id, requiredId, StringComparison.OrdinalIgnoreCase))) continue;
                    if (Uri.TryCreate(Json.Pick(row, "url") as string, UriKind.Absolute, out var uri)
                        && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)) return true;
                }
                return false;
            }

            await ManifestGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (!force && (DateTime.UtcNow - _manifestAt).TotalMinutes < 10 && Usable(_manifestCache))
                    return _manifestCache;
                var data = await ReadMetadataAsync(ManifestUrl, "version_manifest_v2.json", 6, force,
                    "Minecraft 版本清单", Usable, ct, requiredId).ConfigureAwait(false);
                _manifestCache = data;
                _manifestAt = DateTime.UtcNow;
                return data;
            }
            finally { ManifestGate.Release(); }
        }

        internal static Task<Dictionary<string, object>> VersionJsonAsync(string id, string url, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(id) || id.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                throw new IOException("Minecraft 版本名称无效");
            return ReadMetadataAsync(url, "versions/" + id + ".json", 24 * 7, false, "Minecraft " + id + " 版本信息",
                data => string.Equals(Json.Str(Json.Pick(data, "id")), id, StringComparison.OrdinalIgnoreCase)
                    && (Json.Pick(data, "mainClass") != null || Json.Pick(data, "inheritsFrom") != null), ct);
        }

        private static async Task<Dictionary<string, object>> ReadMetadataAsync(string url, string key, int hours,
            bool force, string label, Func<Dictionary<string, object>, bool> usable, CancellationToken ct, string requiredId = null)
        {
            ct.ThrowIfCancellationRequested();
            // 旧版整合包安装器按 URL 的哈希另存一份缓存，升级后离线时仍可复用。
            string legacyUrl = url == ManifestUrl ? Geode.Core.Sources.LegacyMeta + Geode.Core.Sources.ManifestPath : url;
            Dictionary<string, object> Cached(int age)
            {
                var data = Json.Obj(Cache.Read(key, age));
                if (usable(data)) return data;
                data = Json.Obj(Cache.Read("meta/" + Geode.Core.U.Sha1Hex(legacyUrl) + ".json", age));
                return usable(data) ? data : null;
            }

            var hit = force ? null : Cached(hours);
            if (hit != null) return hit;
            int mode = Store.SourceMode();
            Exception last = null;
            foreach (string candidate in Geode.Core.Sources.VersionMetadataCandidates(url, mode))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    string text = await Geode.Core.Downloader.ReadVersionMetadataAsync(candidate, ct).ConfigureAwait(false);
                    var data = Json.Obj(Json.Parse(text));
                    if (!usable(data)) throw new InvalidDataException(requiredId == null
                        ? label + "格式无效" : "版本清单中找不到 Minecraft " + requiredId + " 的有效下载地址");
                    ct.ThrowIfCancellationRequested();
                    Cache.Write(key, text);
                    return data;
                }
                catch (Exception ex)
                {
                    ct.ThrowIfCancellationRequested();
                    last = Geode.Core.Downloader.Unwrap(ex);
                    Geode.Core.Log.Warn(label + "请求失败（" + Geode.Core.MirrorPool.HostOf(candidate) + "）：" + last.Message);
                }
            }
            ct.ThrowIfCancellationRequested();
            hit = Cached(24 * 365 * 10);
            if (hit != null)
            {
                Geode.Core.Log.Warn(label + "更新失败，改用本地缓存");
                return hit;
            }
            if (last is InvalidDataException) throw new IOException(last.Message, last);
            string hint = mode == 0 ? "请检查网络、DNS 或系统代理后重试" : "请在「设置 → 下载」将下载源改为「自动」后重试";
            throw new IOException("无法获取" + label + "，" + hint + "。最后一次请求：" + last?.Message, last);
        }

        public static Dictionary<string, object> ResolveEntry(Dictionary<string, object> manifest, string want)
        {
            var latest = Json.Obj(manifest["latest"]);
            if (want == null || want == "latest" || want == "latest-release") want = Json.Str(latest["release"]);
            else if (want == "latest-snapshot") want = Json.Str(latest["snapshot"]);

            foreach (var raw in Json.Arr(manifest["versions"]))
            {
                var v = Json.Obj(raw);
                if (Json.Str(v["id"]) == want) return v;
            }
            throw new InvalidOperationException("找不到版本 \"" + want + "\"");
        }

        private sealed class VersionCycleException : InvalidOperationException
        {
            public VersionCycleException(string message) : base(message) { }
        }

        public static Task<VersionRef> ResolveAsync(string want)
        {
            return ResolveAsync(want, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        }

        private static async Task<VersionRef> ResolveAsync(string want, HashSet<string> visiting)
        {
            if (string.IsNullOrEmpty(want))
                throw new InvalidOperationException("版本 id 为空");
            if (!visiting.Add(want))
                throw new VersionCycleException("版本继承链出现循环：" + want);
            try
            {
            // 本地版本（实例 / 已安装版本）优先：实例 json 只写增量，靠 inheritsFrom 合并父版本
            try
            {
                var st = Store.LoadSettings();
                var localPath = Path.Combine(Store.VersionDir(st, want), want + ".json");
                if (File.Exists(localPath))
                {
                    var local = Json.Obj(Json.Parse(File.ReadAllText(localPath, Encoding.UTF8)));
                    var localInherits = Json.Str(local.ContainsKey("inheritsFrom") ? local["inheritsFrom"] : null);
                    if (string.IsNullOrEmpty(localInherits))
                        return new VersionRef
                        {
                            Data = local,
                            Raw = local,
                            ClientFrom = Json.Str(local["id"]),
                            ReleaseTime = Json.Str(local.ContainsKey("releaseTime") ? local["releaseTime"] : null, ""),
                        };

                    var lp = await ResolveAsync(localInherits, visiting).ConfigureAwait(false);
                    return new VersionRef
                    {
                        Data = Merge(lp.Data, local),
                        Raw = local,
                        ClientFrom = lp.ClientFrom,
                        ReleaseTime = Json.Str(local.ContainsKey("releaseTime") ? local["releaseTime"] : null, lp.ReleaseTime),
                    };
                }
            }
            catch (VersionCycleException) { throw; }
            catch { }

            bool latest = want == "latest" || want == "latest-release" || want == "latest-snapshot";
            var manifest = await ManifestAsync(requiredId: latest ? null : want).ConfigureAwait(false);
            var entry = ResolveEntry(manifest, want);
            var id = Json.Str(entry["id"]);
            var url = Json.Str(entry["url"]);
            var data = await VersionJsonAsync(id, url, CancellationToken.None).ConfigureAwait(false);

            var inherits = Json.Str(data.ContainsKey("inheritsFrom") ? data["inheritsFrom"] : null);
            if (string.IsNullOrEmpty(inherits))
                return new VersionRef
                {
                    Data = data,
                    Raw = data,
                    ClientFrom = id,
                    ReleaseTime = Json.Str(entry.ContainsKey("releaseTime") ? entry["releaseTime"] : null),
                };

            var parent = await ResolveAsync(inherits, visiting).ConfigureAwait(false);
            return new VersionRef
            {
                Data = Merge(parent.Data, data),
                Raw = data,
                ClientFrom = parent.ClientFrom,
                ReleaseTime = Json.Str(entry.ContainsKey("releaseTime") ? entry["releaseTime"] : null),
            };
            }
            finally
            {
                visiting.Remove(want);
            }
        }

        /// <summary>标准化 Maven 坐标；省略扩展名与显式 @jar 表示同一组件。</summary>
        internal static string LibraryIdentity(object library, bool includeVersion)
        {
            string name = Json.Str(Json.Pick(library, "name"));
            var coordinate = Geode.Core.MavenName.Parse(name);
            if (!coordinate.IsComplete) return name ?? Json.Str(Json.Pick(library, "downloads", "artifact", "path"), Json.Stringify(library));
            return coordinate.Group + ":" + coordinate.Artifact + ":" + coordinate.Classifier + "@" + coordinate.Extension
                + (Json.Pick(library, "downloads") != null && Json.Pick(library, "downloads", "artifact") == null ? ":classifiers-only" : "")
                + (includeVersion ? ":" + coordinate.Version + ":" + Json.Stringify(Json.Pick(library, "rules")) : "");
        }

        internal static IEnumerable<object> CompatibleLibraries(Dictionary<string, object> data)
        {
            foreach (var library in Json.Arr(Json.Pick(data, "libraries")))
            {
                var coordinate = Geode.Core.MavenName.Parse(Json.Str(Json.Pick(library, "name")));
                // Official 8.x maintenance release fixes Java 8u321+'s changed
                // ManifestEntryVerifier constructor. Keep installer/runtime views
                // identical; do not change the user's Forge or OptiFine version.
                if (Json.Str(Json.Pick(data, "mainClass")) == "cpw.mods.modlauncher.Launcher"
                    && coordinate.Group == "cpw.mods" && coordinate.Artifact == "modlauncher"
                    && coordinate.Version.StartsWith("8.", StringComparison.Ordinal)
                    && Geode.Core.U.CompareVersion(coordinate.Version, "8.1.3") < 0)
                {
                    var updated = new Dictionary<string, object>(Json.Obj(library));
                    updated["name"] = "cpw.mods:modlauncher:8.1.3";
                    updated["downloads"] = new Dictionary<string, object> {
                        { "artifact", new Dictionary<string, object> {
                            { "path", "cpw/mods/modlauncher/8.1.3/modlauncher-8.1.3.jar" },
                            { "url", "https://maven.minecraftforge.net/cpw/mods/modlauncher/8.1.3/modlauncher-8.1.3.jar" },
                            { "sha1", "6d0bfd78e025a87d43985e30907aa9ecbc51b2d6" }, { "size", 126747 }
                        } }
                    };
                    yield return updated;
                }
                else yield return library;
            }
        }

        // Filter platform rules before resolving component versions. Later loader
        // entries override vanilla, while native classifiers remain independent.
        internal static List<object> RuntimeLibraries(Dictionary<string, object> data, OsCtx ctx, Dictionary<string, object> features)
        {
            var result = new List<object>();
            var seen = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var library in CompatibleLibraries(data))
            {
                if (!Rules.Check(Json.Pick(library, "rules"), ctx, features)) continue;
                if (!Rules.MatchesNative(Geode.Core.MavenName.Parse(Json.Str(Json.Pick(library, "name"))).Classifier, ctx)) continue;
                string key = LibraryIdentity(library, false);
                int index;
                if (seen.TryGetValue(key, out index)) result[index] = library;
                else { seen[key] = result.Count; result.Add(library); }
            }
            return result;
        }

        internal static object[] MergeLibraryDeclarations(IEnumerable<object> libraries)
        {
            // Keep a child's replacement at its position, after parent declarations.
            // Otherwise a different version declared later in the parent could win.
            var seen = new HashSet<string>(StringComparer.Ordinal);
            return libraries.Reverse().Where(lib => lib != null && seen.Add(LibraryIdentity(lib, true))).Reverse().ToArray();
        }

        /// <summary>子版本覆盖父版本：库按标准坐标去重、参数拼接。</summary>
        private static Dictionary<string, object> Merge(Dictionary<string, object> parent, Dictionary<string, object> child)
        {
            var merged = new Dictionary<string, object>(parent);
            foreach (var kv in child) merged[kv.Key] = kv.Value;
            if (string.IsNullOrWhiteSpace(Json.Str(Json.Pick(child, "mainClass"))))
            {
                string parentMain = Json.Str(Json.Pick(parent, "mainClass"));
                if (!string.IsNullOrWhiteSpace(parentMain)) merged["mainClass"] = parentMain;
            }

            merged["libraries"] = MergeLibraryDeclarations(Json.Arr(Json.Pick(parent, "libraries")).Concat(Json.Arr(Json.Pick(child, "libraries"))));

            var pArgs = Json.Obj(parent.ContainsKey("arguments") ? parent["arguments"] : null);
            var cArgs = Json.Obj(child.ContainsKey("arguments") ? child["arguments"] : null);
            var game = new List<object>();
            var jvm = new List<object>();
            if (pArgs != null)
            {
                game.AddRange(Json.Arr(pArgs.ContainsKey("game") ? pArgs["game"] : null));
                jvm.AddRange(Json.Arr(pArgs.ContainsKey("jvm") ? pArgs["jvm"] : null));
            }
            if (cArgs != null)
            {
                game.AddRange(Json.Arr(cArgs.ContainsKey("game") ? cArgs["game"] : null));
                jvm.AddRange(Json.Arr(cArgs.ContainsKey("jvm") ? cArgs["jvm"] : null));
            }
            // 只有父子任一方真的用 arguments 时才写它；
            // 否则会把老版本（minecraftArguments）覆盖成空数组，启动参数就丢了
            if (pArgs != null || cArgs != null)
                merged["arguments"] = new Dictionary<string, object> { { "game", game.ToArray() }, { "jvm", jvm.ToArray() } };

            // 旧格式版本使用 minecraftArguments。子版本只补充 tweakClass 时，
            // 不能把父版本的 --username/--accessToken/--gameDir 等参数覆盖掉，
            // 否则 Minecraft 会报 Missing required option 'accessToken'。
            string pLegacy = Json.Str(parent.ContainsKey("minecraftArguments") ? parent["minecraftArguments"] : null);
            string cLegacy = Json.Str(child.ContainsKey("minecraftArguments") ? child["minecraftArguments"] : null);
            if (!string.IsNullOrEmpty(cLegacy))
            {
                // Forge / OptiFine 安装器生成的 profile 会带完整基础参数；
                // 实例自己只追加 tweakClass。前者不能再拼父参数，否则
                // --gameDir / --accessToken 会出现两次。
                bool childHasBaseArgs = cLegacy.IndexOf("--accessToken", StringComparison.OrdinalIgnoreCase) >= 0
                    || cLegacy.IndexOf("--gameDir", StringComparison.OrdinalIgnoreCase) >= 0;
                merged["minecraftArguments"] = childHasBaseArgs
                    ? cLegacy.Trim()
                    : ((pLegacy ?? "").Trim() + " " + cLegacy.Trim()).Trim();
            }
            else if (!string.IsNullOrEmpty(pLegacy))
            {
                merged["minecraftArguments"] = pLegacy.Trim();
            }
            return merged;
        }
    }

    internal sealed class Settings
    {
        public string PlayerName = "Steve";
        public int MemoryMb = 2048;
        public string JavaPath = "";
        public string LastVersion = "";

        /// <summary>多个已注册 .minecraft 目录；GameDir 仅作默认安装目录并兼容旧配置。</summary>
        public List<string> GameDirs = new List<string>();
        public bool OfficialGameDirRegistered;
        public string GameDir = "";
        /// <summary>下载游戏或导入整合包时上次选择的 Minecraft 安装目录。</summary>
        public string LastGameInstallDir = "";
        /// <summary>资源购物车上次选中的新实例安装目录；未设置时首次默认使用启动器目录。</summary>
        public string LastModCartGameDir = "";
        /// <summary>资源中心模组上次选择的自定义下载目录。</summary>
        public string LastResourceSavePath = "";

        /// <summary>基岩版游戏本体的安装位置（Windows 包卷路径，如 D:\WindowsApps）；留空时使用 Windows 默认包卷。</summary>
        public string BedrockInstallDir = "";


        /// <summary>旧版设置兼容字段；当前版本始终强制隔离。</summary>
        public int IndiePolicy = 4;

        /// <summary>内存是否交给启动器自动配置（对齐 PCL2 的「自动配置 / 自定义」）</summary>
        public bool MemoryAuto = true;

        /// <summary>启动游戏前是否清理 Windows 系统内存（Standby Page List）</summary>
        public bool MemoryOptimize = false;

        /// <summary>下载源：0 自动（BMCLAPI 镜像优先，失败回退官方）/ 1 仅官方 / 2 仅镜像</summary>
        public int Source = 0;

        /// <summary>Java 下载源：0 自动（Temurin 清华镜像优先，失败回退官方）/ 1 仅官方 / 2 仅清华 Adoptium 镜像</summary>
        public int JavaSource = 0;

        /// <summary>文件下载最大并发线程数（PCL2 同款设置，默认 64）</summary>
        public int DownloadThreads = 64;

        /// <summary>启动时自动检查 PEL 更新；仅在用户确认转存后下载。</summary>
        public bool AutoUpdate = true;
        public long UpdateSnoozeUntil;

        /// <summary>更新与联机模块共用，默认关闭；不继承旧版下载与回收开关。</summary>
        public bool QuarkAutoDownloadEnabled = false;

        /// <summary>启动时后台只读检测 PCL2 / HMCL 游戏目录；导入始终需要用户确认。</summary>
        public bool AutoDetectLauncherDirs = true;

        /// <summary>旧版设置兼容字段；保存时所有值统一为 true。</summary>
        public Dictionary<string, bool> IndieOverride = new Dictionary<string, bool>();

        // 任务可能持有数分钟前的快照。只回写任务自身改过的值，目录和实例按项合并。
        private Settings baseline;
        internal void RememberBaseline()
        {
            baseline = null;
            baseline = (Settings)MemberwiseClone();
            baseline.GameDirs = new List<string>(GameDirs);
            baseline.IndieOverride = new Dictionary<string, bool>(IndieOverride);
        }

        internal void MergeLatest(Settings latest)
        {
            var old = baseline;
            if (old == null) return;
            if (PlayerName == old.PlayerName) PlayerName = latest.PlayerName;
            if (LastVersion == old.LastVersion || latest.LastVersion != old.LastVersion) LastVersion = latest.LastVersion;
            if (GameDir == old.GameDir) GameDir = latest.GameDir;
            if (OfficialGameDirRegistered == old.OfficialGameDirRegistered) OfficialGameDirRegistered = latest.OfficialGameDirRegistered;
            if (LastGameInstallDir == old.LastGameInstallDir) LastGameInstallDir = latest.LastGameInstallDir;
            if (LastModCartGameDir == old.LastModCartGameDir) LastModCartGameDir = latest.LastModCartGameDir;
            if (LastResourceSavePath == old.LastResourceSavePath) LastResourceSavePath = latest.LastResourceSavePath;
            if (BedrockInstallDir == old.BedrockInstallDir) BedrockInstallDir = latest.BedrockInstallDir;
            if (Source == old.Source) Source = latest.Source;
            if (JavaSource == old.JavaSource) JavaSource = latest.JavaSource;
            if (DownloadThreads == old.DownloadThreads) DownloadThreads = latest.DownloadThreads;
            if (AutoUpdate == old.AutoUpdate) AutoUpdate = latest.AutoUpdate;
            if (UpdateSnoozeUntil == old.UpdateSnoozeUntil) UpdateSnoozeUntil = latest.UpdateSnoozeUntil;
            if (QuarkAutoDownloadEnabled == old.QuarkAutoDownloadEnabled) QuarkAutoDownloadEnabled = latest.QuarkAutoDownloadEnabled;
            if (AutoDetectLauncherDirs == old.AutoDetectLauncherDirs) AutoDetectLauncherDirs = latest.AutoDetectLauncherDirs;
            if (MemoryOptimize == old.MemoryOptimize) MemoryOptimize = latest.MemoryOptimize;
            var comparer = StringComparer.OrdinalIgnoreCase;
            if (!latest.GameDirs.SequenceEqual(old.GameDirs, comparer))
            {
                var edited = GameDirs ?? new List<string>();
                GameDirs = latest.GameDirs.Except(old.GameDirs.Except(edited, comparer), comparer)
                    .Union(edited.Except(old.GameDirs, comparer), comparer).ToList();
            }
            var merged = latest.IndieOverride;
            foreach (string id in old.IndieOverride.Keys.Except(IndieOverride.Keys)) merged.Remove(id);
            foreach (string id in IndieOverride.Keys.Except(old.IndieOverride.Keys)) merged[id] = true;
            IndieOverride = merged;
        }

        public Dictionary<string, object> ToJson()
        {
            var map = new Dictionary<string, object>();
            foreach (var kv in IndieOverride) map[kv.Key] = kv.Value;
            return new Dictionary<string, object>
            {
                { "playerName", PlayerName },
                { "memoryMb", MemoryMb },
                { "javaPath", JavaPath },
                { "lastVersion", LastVersion },
                { "indiePolicy", IndiePolicy },
                { "source", Source },
                { "javaSource", JavaSource },
                { "downloadThreads", DownloadThreads },
                { "autoUpdate", AutoUpdate },
                { "updateSnoozeUntil", UpdateSnoozeUntil },
                { "quarkAutoDownloadEnabled", QuarkAutoDownloadEnabled },
                { "autoDetectLauncherDirs", AutoDetectLauncherDirs },
                { "memoryAuto", MemoryAuto },
                { "memoryOptimize", MemoryOptimize },
                { "indie", map },
                { "gameDir", GameDir },
                { "gameDirs", GameDirs.ToArray() },
                { "launcherGameDir", Store.LauncherGameDir },
                { "officialGameDir", Store.OfficialGameDir },
                { "officialGameDirRegistered", OfficialGameDirRegistered },
                { "lastGameInstallDir", LastGameInstallDir },
                { "lastModCartGameDir", LastModCartGameDir },
                { "lastResourceSavePath", LastResourceSavePath },
                { "bedrockInstallDir", BedrockInstallDir },
            };
        }
    }

    internal static class Store
    {
        public static string BaseDir;
        private static string _defaultMcDir; // 默认安装位置；路径操作使用请求级目录上下文
        private static readonly AsyncLocal<string> GameDirContext = new AsyncLocal<string>();
        public static string McDir
        {
            get { return string.IsNullOrWhiteSpace(GameDirContext.Value) ? _defaultMcDir : GameDirContext.Value; }
            private set { _defaultMcDir = value; }
        }
        /// <summary>启动器根目录旁的默认 Minecraft 存储位置，不随用户选择的其他存储位置变化。</summary>
        public static string LauncherGameDir
        {
            get { return Path.GetFullPath(Path.Combine(Distribution.Root, ".minecraft")); }
        }
        internal static string OfficialGameDir { get; private set; } = "";
        internal static void DetectOfficialGameDir()
        {
            string roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            if (!string.IsNullOrWhiteSpace(roaming))
                OfficialGameDir = Path.Combine(roaming, ".minecraft");
        }

        public static bool HasGameDirContext { get { return !string.IsNullOrWhiteSpace(GameDirContext.Value); } }
        public static string AppDir;    // 启动器自己的东西，绝不写进 .minecraft
        public static string SettingsFile;
        public static string LogsDir;
        public static string CacheDir;
        public static string StagingDir;
        public static string RuntimeDir;
        public static string ModulesDir;
        public static string UpdatesDir;
        public static string RecoveryDir;

        public static void Init(string baseDir)
        {
            BaseDir = baseDir;
            McDir = Path.Combine(baseDir, ".minecraft");
            string preferred = Distribution.LauncherDataDirectory(baseDir);
            string legacy = Path.Combine(baseDir, "Launcher");
            string fallback = Distribution.DefaultAppDirectory(Distribution.UserDataRoot);
            try { InitDataDirectories(preferred, legacy); }
            catch when (!string.Equals(Path.GetFullPath(preferred), Path.GetFullPath(fallback), StringComparison.OrdinalIgnoreCase))
            {
                // Executable folders such as Program Files may be read-only. Only then
                // fall back to per-user settings; caches/runtime remain external either way.
                // Preserve readable settings when the portable copy cannot be written.
                // Never change permissions on the original file.
                try
                {
                    string oldSettings = Path.Combine(preferred, "settings.json");
                    if (!File.Exists(oldSettings) && IsPreviousLauncher(legacy))
                        oldSettings = Path.Combine(legacy, "settings.json");
                    string newSettings = Path.Combine(fallback, "settings.json");
                    if (File.Exists(oldSettings) && !File.Exists(newSettings))
                    {
                        Directory.CreateDirectory(fallback);
                        File.Copy(oldSettings, newSettings, false);
                        File.SetAttributes(newSettings, File.GetAttributes(newSettings) & ~FileAttributes.ReadOnly);
                    }
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                // Do not move files out of the inaccessible portable directory.
                InitDataDirectories(fallback, fallback);
            }
        }

        private static bool IsPreviousLauncher(string directory)
        {
            if (LauncherDataMigration.IsLauncherDirectory(directory)) return true;
            // A generic settings.json alone may belong to a different launcher.
            try
            {
                string file = Path.Combine(directory, "settings.json");
                return File.Exists(file) && ParseMetadata(ReadMetadataText(file), ParseSettings) != null;
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        private static void InitDataDirectories(string appDir, string legacyDir)
        {
            AppDir = appDir;
            SettingsFile = Path.Combine(AppDir, "settings.json");
            LogsDir = Distribution.LogsRoot;
            CacheDir = Distribution.CacheRoot;
            StagingDir = Distribution.StagingRoot;
            RuntimeDir = Distribution.RuntimeRoot;
            ModulesDir = Distribution.ModulesRoot;
            UpdatesDir = Distribution.UpdatesRoot;
            RecoveryDir = Distribution.RecoveryRoot;
            Directory.CreateDirectory(AppDir);
            Directory.CreateDirectory(McDir);
            Directory.CreateDirectory(LogsDir);
            LogPaths.EnsureCategories();
            Directory.CreateDirectory(CacheDir);
            Directory.CreateDirectory(StagingDir);
            Directory.CreateDirectory(RuntimeDir);
            Directory.CreateDirectory(ModulesDir);
            Directory.CreateDirectory(UpdatesDir);
            Directory.CreateDirectory(RecoveryDir);
            Directory.CreateDirectory(Distribution.JavaRoot);
            // Check real write access before committing to the per-user location.
            string probe = Path.Combine(AppDir, ".pel-write-test-" + Guid.NewGuid().ToString("N"));
            using (var stream = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None)) stream.WriteByte(1);
            File.Delete(probe);
            EnsureSettingsWritable();
            Cache.Dir = CacheDir;

            // Prefer this installation, then the new per-user fallback, then older per-user data.
            // Never pull a fallback into an explicit custom app directory.
            string user = Distribution.UserDataRoot;
            string fallback = Distribution.DefaultAppDirectory(user);
            bool portable = string.Equals(Path.GetFullPath(AppDir), Path.GetFullPath(Distribution.DefaultAppDirectory(BaseDir)), StringComparison.OrdinalIgnoreCase);
            bool perUser = string.Equals(Path.GetFullPath(AppDir), Path.GetFullPath(fallback), StringComparison.OrdinalIgnoreCase);
            foreach (string source in new[] { legacyDir, portable ? fallback : null, Path.Combine(user, "Launcher") })
            {
                if (source == null || (!portable && !perUser) ||
                    string.Equals(Path.GetFullPath(source), Path.GetFullPath(AppDir), StringComparison.OrdinalIgnoreCase)) continue;
                if (source == legacyDir && !IsPreviousLauncher(source)) continue;
                try { LauncherDataMigration.Migrate(source, AppDir, RuntimeDir, LogsDir,
                    ModulesDir, UpdatesDir, RecoveryDir, Distribution.JavaRoot); }
                catch (Exception ex)
                {
                    try { LogPaths.Append("数据迁移", ex.ToString()); }
                    catch { }
                }
            }
            LauncherDataMigration.RelocateLargeData(AppDir, RuntimeDir, LogsDir,
                ModulesDir, UpdatesDir, RecoveryDir, Distribution.JavaRoot,
                Path.Combine(Distribution.UserDataRoot, "WebView2"));
            EnsureSettingsWritable();
            CacheQuota.Trim();
        }

        private static void EnsureSettingsWritable()
        {
            if (!File.Exists(SettingsFile)) return;
            // Verify access to the existing file without truncating it.
            using (var stream = new FileStream(SettingsFile, FileMode.Open, FileAccess.Write,
                FileShare.ReadWrite | FileShare.Delete)) { }
        }

        /// <summary>把旧版“当前目录”设置迁移为默认安装目录，不再激活单个游戏目录。</summary>
        public static void ApplySavedDefaultGameDir()
        {
            try
            {
                var s = LoadSettings();
                string path = s.GameDir;
                if (!string.IsNullOrWhiteSpace(path) && Directory.Exists(path))
                    _defaultMcDir = NormalizeMcDir(path);
            }
            catch { }
        }

        /// <summary>为一个请求设置独立目录上下文，异步工作会继承该上下文。</summary>
        public static IDisposable UseGameDir(string path)
        {
            return UseResolvedGameDir(string.IsNullOrWhiteSpace(path) ? null : NormalizeMcDir(path));
        }

        internal static IDisposable UseResolvedGameDir(string path)
        {
            string previous = GameDirContext.Value;
            GameDirContext.Value = path;
            return new GameDirScope(previous);
        }

        private sealed class GameDirScope : IDisposable
        {
            private readonly string _previous;
            private bool _disposed;
            public GameDirScope(string previous) { _previous = previous; }
            public void Dispose()
            {
                if (_disposed) return;
                GameDirContext.Value = _previous;
                _disposed = true;
            }
        }

        public static string NormalizeMcDir(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) throw new InvalidOperationException("存储位置不能为空");
            string full = Path.GetFullPath(path.Trim());
            // 目录选择时由 AddStorage / 导入逻辑决定是否附加 .minecraft。
            // 已登记的根目录不能因新增文件、未挂载或暂时不可读而改变。
            return full.Length > Path.GetPathRoot(full).Length
                ? full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                : full;
        }

        /// <summary>识别一个已存在的 Minecraft 游戏根目录，不依赖其文件夹是否命名为 .minecraft。</summary>
        public static bool IsMinecraftRoot(string path)
        {
            try
            {
                return Directory.Exists(path)
                    && (Directory.Exists(Path.Combine(path, "versions"))
                        || (Directory.Exists(Path.Combine(path, "assets")) && Directory.Exists(Path.Combine(path, "libraries")))
                        || Directory.Exists(Path.Combine(path, "saves"))
                        || File.Exists(Path.Combine(path, "options.txt"))
                        || File.Exists(Path.Combine(path, "launcher_profiles.json"))
                        || File.Exists(Path.Combine(path, "PCL", "Setup.ini")));
            }
            catch { return false; }
        }

        public static List<string> RegisteredGameDirs(Settings settings = null)
        {
            settings = settings ?? LoadSettings();
            var result = new List<string>();
            foreach (string raw in settings.GameDirs ?? new List<string>())
            {
                try
                {
                    string full = NormalizeMcDir(raw);
                    if (!result.Exists(x => string.Equals(x, full, StringComparison.OrdinalIgnoreCase))) result.Add(full);
                }
                catch { }
            }
            if (result.Count == 0) result.Add(NormalizeMcDir(_defaultMcDir));
            return result;
        }

        public static string ResolveRequestGameDir(string requestPath, Dictionary<string, object> body)
        {
            string requested = Json.Str(body != null && body.ContainsKey("gameDir") ? body["gameDir"] : null);
            if (string.IsNullOrWhiteSpace(requested) && !string.IsNullOrEmpty(requestPath))
            {
                int queryAt = requestPath.IndexOf('?');
                if (queryAt >= 0)
                    foreach (string part in requestPath.Substring(queryAt + 1).Split('&'))
                    {
                        string[] pair = part.Split(new[] { '=' }, 2);
                        if (pair.Length > 0 && Uri.UnescapeDataString(pair[0]) == "gameDir")
                        { requested = pair.Length > 1 ? Uri.UnescapeDataString(pair[1]) : ""; break; }
                    }
            }
            if (string.IsNullOrWhiteSpace(requested))
            {
                string requestRoute = (requestPath ?? "").Split('?')[0];
                if (string.Equals(requestRoute, "/api/modcart/install", StringComparison.OrdinalIgnoreCase))
                {
                    string recent = LoadSettings().LastModCartGameDir;
                    return string.IsNullOrWhiteSpace(recent) ? LauncherGameDir : recent;
                }
                return McDir;
            }
            string full = NormalizeMcDir(requested);
            if (string.Equals(full, LauncherGameDir, StringComparison.OrdinalIgnoreCase)) return full;
            if (!RegisteredGameDirs().Exists(x => string.Equals(x, full, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("该游戏目录未添加到存储位置列表，请先添加后重试");
            return full;
        }

        /// <summary>兼容旧内部调用；只设置默认安装目录，不改变其他请求的上下文。</summary>
        /// <summary>实际生效的运行内存（自动配置时按物理内存推算）</summary>
        public static int EffectiveMemoryMb(Settings s)
        {
            if (s == null) return 2048;
            return s.MemoryAuto ? Mem.AutoMb() : s.MemoryMb;
        }

        /// <summary>取当前下载源模式（0 自动 / 1 仅官方 / 2 仅镜像）。读设置失败时按自动处理</summary>
        public static int SourceMode()
        {
            try { return LoadSettings().Source; } catch { return 0; }
        }

        internal static readonly object SettingsGate = new object();
        public static Settings LoadSettings()
        {
            lock (SettingsGate) return LoadSettingsCore();
        }

        // 只把缺失当作首次运行。占用、权限错误直接上报，损坏文件保留作诊断。
        internal static string ReadMetadataText(string path)
        {
            try { return File.ReadAllText(path, Encoding.UTF8); }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
        }

        private static T ParseMetadata<T>(string text, Func<string, T> parse) where T : class
        {
            if (text == null) return null;
            try { return parse(text); }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
            catch (Geode.Core.JsonException) { }
            return null;
        }

        // 仅解析失败时尝试恢复。文件独占、权限和磁盘错误必须向调用方报告。
        internal static T ReadMetadata<T>(string path, string label, Func<string, T> parse, out string original) where T : class
        {
            original = ReadMetadataText(path);
            var value = ParseMetadata(original, parse);
            if (value != null) return value;
            string backup = ReadMetadataText(path + ".bak");
            if (original == null && backup == null) return null;
            var previous = ParseMetadata(backup, parse);
            if (previous == null)
                throw new InvalidDataException(label + "损坏且没有可用备份，已保留原文件。请修复或移走后再启动：" + path);
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temp, backup, new UTF8Encoding(false));
                if (original != null) File.Replace(temp, path, path + ".corrupt-" + Guid.NewGuid().ToString("N"));
                else File.Move(temp, path);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
            original = backup;
            return previous;
        }

        // 调用方持有对应元数据锁。拒绝用旧缓存覆盖被外部改写或损坏的文件。
        internal static void WriteMetadata(string path, string text, string original)
        {
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temp, text, new UTF8Encoding(false));
                if (ReadMetadataText(path) != original)
                    throw new IOException("文件已被其他操作修改，请刷新后重试：" + path);
                if (original != null) File.Replace(temp, path, path + ".bak");
                else
                {
                    File.Move(temp, path);
                    File.Copy(path, path + ".bak", true);
                }
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }

        private static Dictionary<string, object> ParseSettings(string text)
        {
            var doc = Json.Obj(Json.Parse(text));
            // 接受只写部分字段的旧版配置，但不接受空对象、无关对象或错误的根目录结构。
            if (doc == null || doc.Count == 0) return null;
            if (doc.TryGetValue("gameDirs", out var dirs) && dirs != null &&
                (!(dirs is object[] paths) || paths.Any(p => !(p is string)))) return null;
            if (doc.TryGetValue("gameDir", out var root) && root != null && !(root is string)) return null;
            if (doc.TryGetValue("indie", out var indie) && indie != null && Json.Obj(indie) == null) return null;
            // A legacy partial file containing only the obsolete switch is still
            // valid input, but the switch is never applied or written back.
            if (doc.Keys.Any(key => key == "aiTranslateKey" || key == "pelTempAutoCleanup"
                || key == "quarkAutoDownload" || SettingsFields.Contains(key))) return doc;
            return null;
        }

        private static readonly HashSet<string> SettingsFields =
            new HashSet<string>(new Settings().ToJson().Keys, StringComparer.Ordinal);

        private static void WriteMigratedSettings(string path, Dictionary<string, object> doc)
        {
            string tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(tmp, Json.Stringify(doc), new UTF8Encoding(false));
                if (File.Exists(path)) File.Replace(tmp, path, null);
                else File.Move(tmp, path);
            }
            finally { if (File.Exists(tmp)) File.Delete(tmp); }
        }

        private static Settings LoadSettingsCore()
        {
            var s = new Settings();
            var d = string.IsNullOrEmpty(SettingsFile) ? null :
                ReadMetadata(SettingsFile, "启动器设置", ParseSettings, out _);
            if (d != null)
            {
                s.PlayerName = Json.Str(d.ContainsKey("playerName") ? d["playerName"] : null, "Steve");
                s.MemoryMb = (int)Json.Long(d.ContainsKey("memoryMb") ? d["memoryMb"] : null, 2048);
                // 不再保留“全局当前 Java”：后续按游戏版本匹配 Java。
                s.JavaPath = "";
                s.LastVersion = Json.Str(d.ContainsKey("lastVersion") ? d["lastVersion"] : null, "");
                s.GameDir = Json.Str(d.ContainsKey("gameDir") ? d["gameDir"] : null, "");
                s.OfficialGameDirRegistered = Json.Bool(Json.Pick(d, "officialGameDirRegistered"));
                s.LastGameInstallDir = Json.Str(d.ContainsKey("lastGameInstallDir") ? d["lastGameInstallDir"] : null, "");
                s.LastModCartGameDir = Json.Str(d.ContainsKey("lastModCartGameDir") ? d["lastModCartGameDir"] : null, "");
                s.LastResourceSavePath = Json.Str(d.ContainsKey("lastResourceSavePath") ? d["lastResourceSavePath"] : null, "");
                s.BedrockInstallDir = Json.Str(d.ContainsKey("bedrockInstallDir") ? d["bedrockInstallDir"] : null, "");
                if (d.TryGetValue("aiTranslateKey", out object legacy))
                {
                    string key = Json.Str(legacy, "").Trim();
                    if (key.Length > 0 && LocalApiKeys.Translation.Read().Length == 0)
                        LocalApiKeys.Translation.Write(key);
                    d.Remove("aiTranslateKey");
                    // Sanitize an old backup before committing the migration, without
                    // discarding its other settings or overwriting a damaged backup.
                    string backupPath = SettingsFile + ".bak";
                    string backupText = ReadMetadataText(backupPath);
                    var backup = ParseMetadata(backupText, ParseSettings);
                    if (d.Count == 0) d["playerName"] = s.PlayerName;
                    if (backupText == null) WriteMigratedSettings(backupPath, d);
                    else if (backup != null && backup.Remove("aiTranslateKey")) WriteMigratedSettings(backupPath, backup.Count == 0 ? d : backup);
                    WriteMigratedSettings(SettingsFile, d);
                }
                foreach (var item in Json.Arr(d.ContainsKey("gameDirs") ? d["gameDirs"] : null))
                {
                    string dir = Json.Str(item);
                    if (!string.IsNullOrWhiteSpace(dir) && !s.GameDirs.Exists(x => string.Equals(x, dir, StringComparison.OrdinalIgnoreCase)))
                        s.GameDirs.Add(dir);
                }
                s.IndiePolicy = 4;
                s.Source = (int)Json.Long(d.ContainsKey("source") ? d["source"] : null, 0);
                s.JavaSource = (int)Json.Long(d.ContainsKey("javaSource") ? d["javaSource"] : null, 0);
                s.DownloadThreads = (int)Json.Long(d.ContainsKey("downloadThreads") ? d["downloadThreads"] : null, 64);
                s.AutoUpdate = Json.Bool(d.ContainsKey("autoUpdate") ? d["autoUpdate"] : null, true);
                s.UpdateSnoozeUntil = Math.Max(0, Json.Long(Json.Pick(d, "updateSnoozeUntil")));
                s.QuarkAutoDownloadEnabled = Json.Pick(d, "quarkAutoDownloadEnabled") is bool autoDownload && autoDownload;
                s.AutoDetectLauncherDirs = Json.Bool(d.ContainsKey("autoDetectLauncherDirs") ? d["autoDetectLauncherDirs"] : null, true);
                s.MemoryAuto = Json.Bool(d.ContainsKey("memoryAuto") ? d["memoryAuto"] : null, true);
                s.MemoryOptimize = Json.Bool(d.ContainsKey("memoryOptimize") ? d["memoryOptimize"] : null, false);
                var map = Json.Obj(d.ContainsKey("indie") ? d["indie"] : null);
                if (map != null)
                    foreach (var kv in map) s.IndieOverride[kv.Key] = true;
            }
            if (s.MemoryMb < 512) s.MemoryMb = 512;
            if (s.MemoryMb > 32768) s.MemoryMb = 32768;
            s.IndiePolicy = 4;
            if (s.Source < 0 || s.Source > 2) s.Source = 0;
            if (s.JavaSource < 0 || s.JavaSource > 2) s.JavaSource = 0;
            if (s.DownloadThreads < 1) s.DownloadThreads = 1;
            if (s.DownloadThreads > 64) s.DownloadThreads = 64;
            if (string.IsNullOrWhiteSpace(s.PlayerName)) s.PlayerName = "Steve";
            if (s.PlayerName.Length > 16) s.PlayerName = s.PlayerName.Substring(0, 16);
            var normalizedDirs = new List<string>();
            foreach (string raw in s.GameDirs)
            {
                try
                {
                    string full = NormalizeMcDir(raw);
                    if (!normalizedDirs.Exists(x => string.Equals(x, full, StringComparison.OrdinalIgnoreCase))) normalizedDirs.Add(full);
                }
                catch { }
            }
            s.GameDirs = normalizedDirs;
            if (string.IsNullOrWhiteSpace(s.GameDir)) s.GameDir = s.GameDirs.FirstOrDefault() ?? McDir;
            else
            {
                try { s.GameDir = NormalizeMcDir(s.GameDir); } catch { s.GameDir = McDir; }
            }
            if (!s.GameDirs.Exists(x => string.Equals(x, s.GameDir, StringComparison.OrdinalIgnoreCase)))
                s.GameDirs.Insert(0, s.GameDir);
            // 先确定原有默认路径，再追加官方目录。标记随设置一同保存，手动移除后不会再次注册。
            if (!s.OfficialGameDirRegistered && !string.IsNullOrEmpty(OfficialGameDir))
            {
                bool registered = s.GameDirs.Exists(x => string.Equals(
                    x.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                    OfficialGameDir, StringComparison.OrdinalIgnoreCase));
                if (!registered && s.AutoDetectLauncherDirs && Directory.Exists(OfficialGameDir))
                {
                    s.GameDirs.Add(OfficialGameDir);
                    registered = true;
                }
                s.OfficialGameDirRegistered = registered;
            }
            try
            {
                string last = NormalizeMcDir(s.LastModCartGameDir);
                s.LastModCartGameDir = string.Equals(last, LauncherGameDir, StringComparison.OrdinalIgnoreCase)
                    || s.GameDirs.Exists(x => string.Equals(x, last, StringComparison.OrdinalIgnoreCase)) ? last : "";
            }
            catch { s.LastModCartGameDir = ""; }
            s.RememberBaseline();
            return s;
        }

        public static Settings SaveSettings(Settings s, bool updateMemoryAllocation = false)
        {
            lock (SettingsGate) return SaveSettingsCore(s, updateMemoryAllocation);
        }
        private static Settings SaveSettingsCore(Settings s, bool updateMemoryAllocation)
        {
            // Background tasks may hold an older Settings snapshot. They must
            // not reset a memory choice made while that task was running.
            if (File.Exists(SettingsFile) || File.Exists(SettingsFile + ".bak"))
            {
                var current = LoadSettingsCore();
                s.MergeLatest(current);
                if (!updateMemoryAllocation)
                {
                    s.MemoryAuto = current.MemoryAuto;
                    s.MemoryMb = current.MemoryMb;
                }
            }
            s.IndiePolicy = 4;
            if (s.GameDirs == null) s.GameDirs = new List<string>();
            var dirs = new List<string>();
            foreach (string raw in s.GameDirs)
            {
                try
                {
                    string full = NormalizeMcDir(raw);
                    if (!dirs.Exists(x => string.Equals(x, full, StringComparison.OrdinalIgnoreCase))) dirs.Add(full);
                }
                catch { }
            }
            s.GameDirs = dirs;
            try { s.GameDir = NormalizeMcDir(s.GameDir); } catch { s.GameDir = dirs.FirstOrDefault() ?? NormalizeMcDir(_defaultMcDir); }
            if (!s.GameDirs.Exists(x => string.Equals(x, s.GameDir, StringComparison.OrdinalIgnoreCase))) s.GameDirs.Insert(0, s.GameDir);
            try
            {
                string last = NormalizeMcDir(s.LastModCartGameDir);
                s.LastModCartGameDir = string.Equals(last, LauncherGameDir, StringComparison.OrdinalIgnoreCase)
                    || dirs.Exists(x => string.Equals(x, last, StringComparison.OrdinalIgnoreCase)) ? last : "";
            }
            catch { s.LastModCartGameDir = ""; }
            try { s.BedrockInstallDir = string.IsNullOrWhiteSpace(s.BedrockInstallDir) ? "" : s.BedrockInstallDir.Trim().TrimEnd('\\'); }
            catch { s.BedrockInstallDir = ""; }
            // GameDir now names only the default install target. Keep the no-context
            // path fallback synchronized when that target is removed or reassigned.
            foreach (var key in s.IndieOverride.Keys.ToList()) s.IndieOverride[key] = true;
            Directory.CreateDirectory(AppDir);
            string temporary = SettingsFile + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temporary, Json.Stringify(s.ToJson()), new UTF8Encoding(false));
                if (File.Exists(SettingsFile)) File.Replace(temporary, SettingsFile, SettingsFile + ".bak");
                else
                {
                    File.Move(temporary, SettingsFile);
                    File.Copy(SettingsFile, SettingsFile + ".bak");
                }
            }
            finally { try { if (File.Exists(temporary)) File.Delete(temporary); } catch { } }
            McDir = s.GameDir;
            s.RememberBaseline();
            return s;
        }

        /// <summary>库名 group:artifact:version[:classifier] → libraries 下的相对路径</summary>
        public static string LibraryPath(string name)
        {
            var parts = name.Split(':');
            var group = parts[0];
            var artifact = parts.Length > 1 ? parts[1] : "";
            var version = parts.Length > 2 ? parts[2] : "";
            var classifier = parts.Length > 3 ? parts[3] : null;
            var file = artifact + "-" + version + (classifier != null ? "-" + classifier : "") + ".jar";
            return Path.Combine(Path.Combine(group.Split('.')), artifact, version, file);
        }

        public static string VersionsDir(Settings s) { return Path.Combine(McDir, "versions"); }
        public static string VersionDir(Settings s, string id) { return LibraryFolders.VersionDirectory(s, id); }
        public static List<string> VersionDirectories(Settings s) { return LibraryFolders.VersionDirectories(s); }

        /// <summary>每个版本均使用独立游戏目录。</summary>
        public static string GameRoot(Settings s, string id, bool indie)
        {
            return VersionDir(s, id);
        }
        public static string ClientJar(Settings s, string id) { return Path.Combine(VersionDir(s, id), id + ".jar"); }
        public static string NativesDir(Settings s, string id) { return Path.Combine(VersionDir(s, id), "natives"); }
        public static string LibrariesDir(Settings s) { return Path.Combine(McDir, "libraries"); }
        public static string AssetsDir(Settings s) { return Path.Combine(McDir, "assets"); }

        // ===== 版本隔离：所有非实例版本都固定使用 versions\<id>\ =====
        public static bool ResolveIndie(Settings s, string id, Dictionary<string, object> json)
        {
            return true;
        }

        /// <summary>游戏档案目录固定为 versions\&lt;id&gt;\。</summary>
        public static string GameRoot(Settings s, string id, Dictionary<string, object> json)
        {
            return ResolveIndie(s, id, json) ? VersionDir(s, id) : McDir;
        }

        /// <summary>安装和启动逻辑只接收已有本地核心的版本。</summary>
        public static List<Dictionary<string, object>> ListInstalled(Settings s)
            => ScanInstalled(s, false);

        internal static List<Dictionary<string, object>> ScanInstalled(Settings s, bool includeRepairable)
        {
            var result = new List<Dictionary<string, object>>();
            try
            {
                var dir = VersionsDir(s);
                if (!Directory.Exists(dir)) return result;
                var identities = new LocalVersionIdentity.Reader(s);
                // Only hide dependencies owned by PEL instances, not every foreign inherited profile.
                foreach (var record in Instances.Load()) identities.Read(record.Id);
                var ownedParents = new HashSet<string>(identities.Parents, StringComparer.OrdinalIgnoreCase);
                foreach (var sub in VersionDirectories(s))
                {
                    if (InstallationVisibility.IsPending(sub)) continue;
                    var id = Path.GetFileName(sub);
                    // 安装中的版本暂不展示；扫描是只读操作，取消清理由所属任务负责。
                    var installing = Path.Combine(sub, ".installing");
                    if (File.Exists(installing))
                    {
                        continue;
                    }
                    var jsonPath = LocalVersionIdentity.FindManifestFile(sub, id);
                    if (jsonPath == null) continue;
                    try
                    {
                        var d = Json.Obj(Json.Parse(File.ReadAllText(jsonPath, Encoding.UTF8)));
                        var identity = identities.Read(id, d, jsonPath);
                        var jarPath = identity.ClientJar;
                        var jar = File.Exists(jarPath) ? new FileInfo(jarPath).Length : 0;
                        var indie = ResolveIndie(s, id, d);

                        // A recognizable external game profile is still a library entry when its
                        // client is missing. Never treat arbitrary JSON or active installs as games.
                        if (d == null || (jar <= 0 && !(includeRepairable && IsRepairableProfile(d, identity))))
                            continue;

                        // 资源页需要知道“这个版本对应的 Minecraft 版本和加载器”，
                        // 否则资源筛选和安装目标只能拿到裸目录名。
                        var instance = Instances.Find(id);
                        string versionType = Json.Str(d.ContainsKey("type") ? d["type"] : null, "");
                        // Forge / OptiFine / Fabric 生成的派生配置只是安装中间层，
                        // 真正给用户看的应该是它下面创建的 type=instance 实例。
                        // 否则下载一个整合包/加载器实例会同时冒出两个游戏条目。
                        if (d.ContainsKey("inheritsFrom")
                            && !string.Equals(versionType, "instance", StringComparison.OrdinalIgnoreCase)
                            && instance == null && (ownedParents.Contains(id)
                                || (Pel.VersionBranding.Has(d, Pel.VersionBranding.Loader) && !Pel.VersionBranding.Has(d, Pel.VersionBranding.Modpack))))
                            continue;
                        string mc = !string.IsNullOrEmpty(identity.Mc) ? identity.Mc
                            : instance != null && LocalVersionIdentity.IsGameVersion(instance.Mc) ? instance.Mc : "";
                        string loader = !string.IsNullOrEmpty(identity.Loader) ? identity.Loader
                            : instance != null && !string.IsNullOrEmpty(instance.Loader) ? instance.Loader : "unknown";

                        result.Add(new Dictionary<string, object>
                        {
                            { "id", id },
                            { "gameDir", McDir },
                            { "key", Path.GetFullPath(McDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + "|" + id },
                            { "folderId", LibraryFolders.FolderId(id) },
                            { "name", instance != null && !string.IsNullOrEmpty(instance.Name) ? instance.Name : id },
                            { "mc", mc },
                            { "loader", loader },
                            { "loaderVersion", !string.IsNullOrEmpty(identity.LoaderVersion) ? identity.LoaderVersion
                                : instance != null && (string.IsNullOrEmpty(identity.Loader) || identity.Loader == instance.Loader) ? instance.LoaderVersion : "" },
                            { "type", Json.Str(d.ContainsKey("type") ? d["type"] : null, "unknown") },
                            { "releaseTime", Json.Str(d.ContainsKey("releaseTime") ? d["releaseTime"] : null, "") },
                            { "javaMajor", Json.Pick(d, "javaVersion", "majorVersion") },
                            { "inheritsFrom", d.ContainsKey("inheritsFrom") ? d["inheritsFrom"] : null },
                            { "jarBytes", jar },
                            { "playable", jar > 0 }, // 资源索引及对象由启动前校验补齐，不能据此删除版本。
                            { "indie", indie },
                            { "indieOverride", s.IndieOverride.ContainsKey(id) ? (object)s.IndieOverride[id] : null },
                            { "gameRoot", GameRoot(s, id, indie) },
                        });
                    }
                    catch { }
                }
            }
            catch { }
            return result.OrderByDescending(v => Json.Str(v["releaseTime"])).ToList();
        }

        private static bool IsRepairableProfile(Dictionary<string, object> profile, LocalVersionIdentity identity)
        {
            if (string.IsNullOrWhiteSpace(Json.Str(Json.Pick(profile, "id")))) return false;
            return !string.IsNullOrWhiteSpace(Json.Str(Json.Pick(profile, "mainClass")))
                || !string.IsNullOrWhiteSpace(Json.Str(Json.Pick(profile, "inheritsFrom")))
                || Json.Obj(Json.Pick(profile, "downloads", "client")) != null
                || !string.IsNullOrEmpty(identity.Loader);
        }
    }

    internal sealed class JavaInfo
    {
        public string Cmd;
        public string Version;
        public int Major;
    }

    internal static class Java
    {
        public static JavaInfo Detect(string explicitPath)
        {
            return Detect(explicitPath, 0);
        }

        /// <summary>
        /// 检测 Java；requiredMajor 大于 0 时优先选择满足该版本要求的最低可用 Java。
        /// 同时扫描启动器下载目录和自定义安装记录，避免下载了 Java 25 却仍用 PATH 里的 Java 21。
        /// </summary>
        public static JavaInfo Detect(string explicitPath, int requiredMajor)
        {
            return Detect(explicitPath, requiredMajor, int.MaxValue);
        }

        internal static string ResolveLaunchMinecraft(VersionRef version, string localMc)
        {
            if (LocalVersionIdentity.IsGameVersion(localMc)) return localMc;
            string resolvedMc = LocalVersionIdentity.FromData(version.Data).Mc;
            if (!string.IsNullOrEmpty(resolvedMc)) return resolvedMc;
            return LocalVersionIdentity.IsGameVersion(version.ClientFrom) ? version.ClientFrom : "";
        }

        internal static int RequiredLaunchMajor(Dictionary<string, object> data, string mc)
        {
            int declared = (int)Json.Long(Json.Pick(data, "javaVersion", "majorVersion"), 0);
            if (declared > 0) return declared;
            return LocalVersionIdentity.IsGameVersion(mc) ? Geode.Core.VersionMeta.DefaultJavaMajor(mc) : 8;
        }

        internal static int MaximumLaunchMajor(Dictionary<string, object> data, int requiredMajor, string mc)
        {
            // Use the tested runtime for 1.20.1. A higher JDK may break the
            // loader or mods even when it satisfies the class-file minimum.
            if (mc == "1.20.1" && requiredMajor == 17) return 17;
            if (requiredMajor > 8) return int.MaxValue;
            string main = Json.Str(Json.Pick(data, "mainClass"));
            if (main == "net.minecraft.launchwrapper.Launch") return 8;
            if (main == "cpw.mods.modlauncher.Launcher")
                foreach (var library in Json.Arr(Json.Pick(data, "libraries")))
                {
                    var name = Geode.Core.MavenName.Parse(Json.Str(Json.Pick(library, "name")));
                    int generation;
                    if (name.Group == "cpw.mods" && name.Artifact == "modlauncher"
                        && int.TryParse(name.Version.Split('.')[0], out generation) && generation <= 8)
                        return 8;
                }
            return int.MaxValue;
        }

        internal static string LaunchMajorLabel(int requiredMajor, int maximumMajor)
        {
            return maximumMajor == requiredMajor ? "Java " + requiredMajor
                : maximumMajor == int.MaxValue ? "Java " + requiredMajor + " 或更高版本"
                : "Java " + requiredMajor + "–" + maximumMajor;
        }

        internal static JavaInfo Detect(string explicitPath, int requiredMajor, int maximumMajor)
        {
            if (!string.IsNullOrWhiteSpace(explicitPath))
            {
                var manual = Geode.Core.Java.Probe(explicitPath);
                if (manual != null)
                {
                    return new JavaInfo { Cmd = manual.Path, Version = manual.Version, Major = manual.Major };
                }
            }
            var all = Geode.Core.Java.GetForLaunch(requiredMajor, maximumMajor);
            var best = ChooseCompatible(all, requiredMajor, maximumMajor);
            return best == null ? new JavaInfo { Cmd = null, Version = null, Major = 0 }
                : new JavaInfo { Cmd = best.Path, Version = best.Version, Major = best.Major };
        }

        internal static Geode.Core.JavaInfo ChooseCompatible(IEnumerable<Geode.Core.JavaInfo> all, int requiredMajor, int maximumMajor)
        {
            return all.Where(j => (requiredMajor <= 0 || j.Major >= requiredMajor) && j.Major <= maximumMajor)
                .OrderBy(j => requiredMajor > 0 && j.Major == requiredMajor ? 0 : 1)
                .ThenBy(j => Geode.Core.JavaDiscovery.IsLikelyApplicationBundledRuntime(j.Path) ? 1 : 0)
                .ThenBy(j => requiredMajor > 0 ? j.Major : -j.Major)
                .ThenByDescending(j => j.Is64Bit).FirstOrDefault()
                ?? (maximumMajor == int.MaxValue ? all.OrderByDescending(j => j.Major).ThenByDescending(j => j.Is64Bit).FirstOrDefault() : null);
        }
    }

    internal static class Auth
    {
        /// <summary>离线 UUID：md5("OfflinePlayer:"+name) 改成 v3 UUID</summary>
        public static Dictionary<string, object> OfflineProfile(string name)
        {
            var safe = string.IsNullOrWhiteSpace(name) ? "Steve" : name.Trim();
            if (safe.Length > 16) safe = safe.Substring(0, 16);
            return new Dictionary<string, object>
            {
                { "name", safe }, { "uuid", Geode.Core.OfflineIdentity.Standard(safe) },
                { "accessToken", "0" }, { "userType", "legacy" },
            };
        }
    }

    /// <summary>Mojang 官方更新日志（官方启动器同款数据）</summary>
    internal static class Changelog
    {
        private const string Base = "https://launchercontent.mojang.com";

        public static async Task<List<Dictionary<string, object>>> NotesAsync(bool force = false)
        {
            var data = Json.Obj(await Net.GetJsonAsync(Base + "/v2/javaPatchNotes.json", "patchnotes/index.json", 1, force).ConfigureAwait(false));
            return ParseNotes(data);
        }

        internal static List<Dictionary<string, object>> CachedNotes() { return ParseNotes(Json.Obj(Cache.Read("patchnotes/index.json", 0))); }

        private static List<Dictionary<string, object>> ParseNotes(Dictionary<string, object> data)
        {
            var list = new List<Dictionary<string, object>>();
            if (data == null) return list;
            foreach (var raw in Json.Arr(data.ContainsKey("entries") ? data["entries"] : null))
            {
                var e = Json.Obj(raw);
                if (e == null) continue;
                var img = Json.Str(Json.Pick(e, "image", "url"));
                list.Add(new Dictionary<string, object>
                {
                    { "version", Json.Str(e.ContainsKey("version") ? e["version"] : null) },
                    { "type", Json.Str(e.ContainsKey("type") ? e["type"] : null) },
                    { "title", Json.Str(e.ContainsKey("title") ? e["title"] : null) },
                    { "date", Json.Str(e.ContainsKey("date") ? e["date"] : null) },
                    { "short", Json.Str(e.ContainsKey("shortText") ? e["shortText"] : null, "") },
                    { "image", Abs(img) },
                    { "contentPath", Json.Str(e.ContainsKey("contentPath") ? e["contentPath"] : null) },
                });
            }
            return list;
        }

        private static string Abs(string url)
        {
            if (string.IsNullOrEmpty(url)) return null;
            if (url.StartsWith("http")) return url;
            return Base + (url.StartsWith("/") ? "" : "/v2/") + url;
        }

        public static Dictionary<string, object> Find(List<Dictionary<string, object>> notes, string versionId)
        {
            if (notes == null || string.IsNullOrEmpty(versionId)) return null;

            // 相邻版本只能借用封面。正文、日期和简介由 JavaNotes.Brief 严格匹配。
            // 实例 ID 通常带有随机短码（如 26.3-fccd24），先按原样找，
            // 找不到再回退到基础游戏版本 26.3 的官方日志。
            foreach (var n in notes)
                if (string.Equals(Json.Str(n["version"]), versionId, StringComparison.OrdinalIgnoreCase)) return n;

            var stem = versionId.Split('-')[0];
            if (!string.Equals(stem, versionId, StringComparison.OrdinalIgnoreCase))
                foreach (var n in notes)
                    if (string.Equals(Json.Str(n["version"]), stem, StringComparison.OrdinalIgnoreCase)) return n;

            var parts = stem.Split('.');
            var prefix = parts.Length >= 2 ? parts[0] + "." + parts[1] : stem;
            foreach (var n in notes)
                if (Json.Str(n["version"]).Split('-')[0].StartsWith(prefix + ".")) return n;
            return null;
        }

        public static async Task<Article> BodyAsync(string contentPath)
        {
            if (string.IsNullOrEmpty(contentPath)) return null;
            var clean = contentPath.TrimStart('/');
            var url = Base + "/v2/" + clean;
            var data = Json.Obj(await Net.GetJsonAsync(url, "patchnotes/" + clean.Replace('/', '_'), 24 * 30).ConfigureAwait(false));
            if (data == null) return null;
            var body = Json.Str(data.ContainsKey("body") ? data["body"] : null, "");
            return ReadArticle(body);
        }

        public static Article CachedBody(string contentPath)
        {
            if (string.IsNullOrWhiteSpace(contentPath)) return null;
            var clean = contentPath.TrimStart('/');
            var data = Json.Obj(Cache.Read("patchnotes/" + clean.Replace('/', '_'), 24 * 30));
            if (data == null) return null;
            return ReadArticle(Json.Str(data.ContainsKey("body") ? data["body"] : null, ""));
        }

        internal sealed class Article
        {
            public string Text;
            public string[] Links;
        }

        internal static Article ReadArticle(string html)
        {
            html = html ?? "";
            var links = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            // Extract only link data; never return HTML, attributes, or event handlers to the UI.
            var origin = new Uri(Base + "/v2/");
            const string anchors = @"<a(?=\s)[^>]*?\s+href\s*=\s*(?:""([^""]*)""|'([^']*)'|([^\s>]+))";
            try
            {
                foreach (System.Text.RegularExpressions.Match match in System.Text.RegularExpressions.Regex.Matches(
                    html.Length > 256 * 1024 ? html.Substring(0, 256 * 1024) : html, anchors, System.Text.RegularExpressions.RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(250)))
                {
                    string href = System.Net.WebUtility.HtmlDecode(match.Groups.Cast<System.Text.RegularExpressions.Group>()
                        .Skip(1).First(g => g.Success).Value).Trim();
                    if (href.Length == 0 || href.Length > 2048 || !Uri.TryCreate(origin, href, out var url)
                        || url.Scheme != Uri.UriSchemeHttps || url.UserInfo.Length != 0
                        || !seen.Add(url.AbsoluteUri)) continue;
                    links.Add(url.AbsoluteUri);
                    if (links.Count == 24) break;
                }
            }
            catch (System.Text.RegularExpressions.RegexMatchTimeoutException) { /* Keep the plain text. */ }
            return new Article { Text = Geode.Core.PatchNotes.HtmlToText(html), Links = links.ToArray() };
        }
    }

    /// <summary>系统内存信息（PCL2 内存模块用）</summary>
    internal static class Mem
    {
        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        private struct MEMORYSTATUSEX
        {
            public uint dwLength;
            public uint dwMemoryLoad;
            public ulong ullTotalPhys;
            public ulong ullAvailPhys;
            public ulong ullTotalPageFile;
            public ulong ullAvailPageFile;
            public ulong ullTotalVirtual;
            public ulong ullAvailVirtual;
            public ulong ullAvailExtendedVirtual;
        }

        [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
        [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
        private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX buffer);

        public static long TotalMb { get; private set; }
        public static long FreeMb { get; private set; }
        public static long UsedMb { get { return TotalMb - FreeMb; } }

        public static void Refresh()
        {
            try
            {
                var st = new MEMORYSTATUSEX();
                st.dwLength = (uint)System.Runtime.InteropServices.Marshal.SizeOf(typeof(MEMORYSTATUSEX));
                if (!GlobalMemoryStatusEx(ref st)) return;
                TotalMb = (long)(st.ullTotalPhys / 1024 / 1024);
                FreeMb = (long)(st.ullAvailPhys / 1024 / 1024);
            }
            catch { }
        }

        /// <summary>
        /// 自动内存档位（对齐 PCL2 的思路：按物理内存分档，再按可用内存与总量夹紧）
        /// </summary>
        public static int AutoMb()
        {
            Refresh();
            if (TotalMb <= 0) return 2048;

            double gb = TotalMb / 1024.0;
            int auto;
            if (gb < 4) auto = 768;
            else if (gb < 8) auto = 2048;
            else if (gb < 16) auto = 4096;
            else if (gb < 32) auto = 6144;
            else auto = 8192;

            // 不超过物理内存的 65%，也不低于 512
            int cap = (int)(TotalMb * 0.65);
            if (auto > cap) auto = cap;
            if (auto < 512) auto = 512;
            return auto;
        }
    }
}
