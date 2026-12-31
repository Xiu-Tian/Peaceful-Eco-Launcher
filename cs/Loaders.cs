using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Geode.Core
{
    public class LoaderVersion
    {
        public string Version;
        public bool Stable;
        public string Maven;
        public override string ToString() { return Version + (Stable ? "" : "（快照）"); }
    }

    public class LoaderChoice
    {
        public string Kind;      // fabric / quilt / forge / neoforge / optifine
        public string GameVersion;
        public string LoaderVersion;
        public string LoaderTitle;
        public string InstallerUrl;
        public string InstallerSha1;
        public string ResultVersionId;
        public override string ToString() { return Kind + " " + LoaderVersion + " → " + ResultVersionId; }
    }

    internal enum PackBaseReadiness { Runtime, Complete }

    /// <summary>NeoForge Maven 坐标解析。版本显示名不参与 artifact 布局判断。</summary>
    internal static class NeoForgeMavenResolver
    {
        private const string OfficialRoot = "https://maven.neoforged.net/releases/";
        private const string BmclRoot = "https://bmclapi2.bangbang93.com/maven/";
        private const string GroupId = "net.neoforged";
        private static readonly object MetadataSync = new object();
        private static readonly Dictionary<string, List<string>> MetadataCache = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, DateTime> MetadataExpiry = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, System.Threading.SemaphoreSlim> MetadataLocks = new Dictionary<string, System.Threading.SemaphoreSlim>(StringComparer.OrdinalIgnoreCase);

        public static string ResolveInstallerRelativePath(string displayVersion, string rawVersion, string mavenCoordinate,
            string installerPath, List<string> forgeVersions, List<string> neoForgeVersions)
        {
            if (!string.IsNullOrWhiteSpace(installerPath)) return NormalizeInstallerPath(installerPath);

            string group, artifact, version;
            if (TryParseCoordinate(mavenCoordinate, out group, out artifact, out version))
                return BuildInstallerRelativePath(group, artifact, version);

            var candidates = new List<string>();
            AddCandidate(candidates, rawVersion);
            AddCandidate(candidates, displayVersion);

            string forgeMatch = MatchVersion(candidates, forgeVersions);
            string neoMatch = MatchVersion(candidates, neoForgeVersions);
            if (forgeMatch != null && neoMatch != null)
                throw new InvalidOperationException("NeoForge 元数据中的版本同时匹配多个 Maven artifact，无法安全确定安装器坐标");
            if (forgeMatch != null) return BuildInstallerRelativePath(GroupId, "forge", forgeMatch);
            if (neoMatch != null) return BuildInstallerRelativePath(GroupId, "neoforge", neoMatch);
            throw new InvalidOperationException("NeoForge 版本元数据缺少可验证的 installerPath/Maven 坐标：displayVersion="
                + (displayVersion ?? "") + "，rawVersion=" + (rawVersion ?? ""));
        }

        public static async Task<string> ResolveInstallerRelativePathAsync(string displayVersion, string rawVersion,
            string mavenCoordinate, string installerPath)
        {
            if (!string.IsNullOrWhiteSpace(installerPath)) return NormalizeInstallerPath(installerPath);

            string group, artifact, version;
            if (TryParseCoordinate(mavenCoordinate, out group, out artifact, out version))
                return BuildInstallerRelativePath(group, artifact, version);

            Exception forgeError = null;
            Exception neoError = null;
            List<string> forgeVersions = null;
            List<string> neoVersions = null;
            try { forgeVersions = await GetMavenVersionsAsync("forge").ConfigureAwait(false); }
            catch (Exception ex) { forgeError = ex; }
            try { neoVersions = await GetMavenVersionsAsync("neoforge").ConfigureAwait(false); }
            catch (Exception ex) { neoError = ex; }

            try { return ResolveInstallerRelativePath(displayVersion, rawVersion, mavenCoordinate, null,
                    forgeVersions ?? new List<string>(), neoVersions ?? new List<string>()); }
            catch (InvalidOperationException ex)
            {
                if (forgeError != null || neoError != null)
                    throw new InvalidOperationException("无法从 NeoForge 官方 Maven 元数据确定安装器坐标。forge 元数据："
                        + (forgeError == null ? "已读取" : forgeError.Message) + "；neoforge 元数据："
                        + (neoError == null ? "已读取" : neoError.Message), ex);
                throw;
            }
        }

        public static string[] InstallerUrls(string relativePath)
        {
            string safe = ValidateRelativePath(relativePath);
            return new[] { BmclRoot + safe, OfficialRoot + safe };
        }

        public static List<LoaderVersion> BuildVersionsForMinecraft(string mcVersion, string forgeMetadata, string neoForgeMetadata)
        {
            var list = new List<LoaderVersion>();
            string legacyPrefix = mcVersion + "-";
            foreach (string version in ParseMavenVersions(forgeMetadata))
            {
                if (!version.StartsWith(legacyPrefix, StringComparison.OrdinalIgnoreCase)) continue;
                string display = version.Substring(legacyPrefix.Length);
                if (display.Length == 0) continue;
                list.Add(new LoaderVersion
                {
                    Version = display,
                    Stable = !display.Contains("-beta"),
                    Maven = GroupId + ":forge:" + version,
                });
            }

            string prefix = NeoForgePrefix(mcVersion);
            foreach (string version in ParseMavenVersions(neoForgeMetadata))
            {
                if (!version.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                list.Add(new LoaderVersion
                {
                    Version = version,
                    Stable = !version.Contains("-beta"),
                    Maven = GroupId + ":neoforge:" + version,
                });
            }
            list.Sort(delegate(LoaderVersion a, LoaderVersion b)
            {
                int c = U.CompareVersion(b.Version, a.Version);
                return c != 0 ? c : string.Compare(a.Maven, b.Maven, StringComparison.OrdinalIgnoreCase);
            });
            return list;
        }

        public static string BuildInstallerRelativePath(string groupId, string artifactId, string version)
        {
            if (!string.Equals(groupId, GroupId, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("不支持的 NeoForge Maven groupId：" + (groupId ?? ""));
            if (!string.Equals(artifactId, "forge", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(artifactId, "neoforge", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("不支持的 NeoForge Maven artifactId：" + (artifactId ?? ""));
            if (string.IsNullOrWhiteSpace(version) || version.IndexOfAny(new[] { '/', '\\', '?', '#' }) >= 0 || version.Contains(".."))
                throw new InvalidOperationException("NeoForge Maven version 无效：" + (version ?? ""));
            return "net/neoforged/" + artifactId.ToLowerInvariant() + "/" + version + "/"
                + artifactId.ToLowerInvariant() + "-" + version + "-installer.jar";
        }

        private static string NormalizeInstallerPath(string value)
        {
            string path = value;
            Uri uri;
            if (Uri.TryCreate(value, UriKind.Absolute, out uri)) path = uri.AbsolutePath;
            path = path.Replace('\\', '/').TrimStart('/');
            if (path.StartsWith("maven/", StringComparison.OrdinalIgnoreCase)) path = path.Substring("maven/".Length);
            else if (path.StartsWith("releases/", StringComparison.OrdinalIgnoreCase)) path = path.Substring("releases/".Length);
            string[] pieces = path.Split('/');
            if (pieces.Length != 5 || !string.Equals(pieces[0] + "." + pieces[1], GroupId, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("NeoForge installerPath 不是可识别的 Maven 相对路径：" + value);
            string expected = BuildInstallerRelativePath(pieces[0] + "." + pieces[1], pieces[2], pieces[3]);
            if (!string.Equals(expected, path, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("NeoForge installerPath 与 Maven 坐标不一致：" + value);
            return expected;
        }

        private static bool TryParseCoordinate(string coordinate, out string group, out string artifact, out string version)
        {
            group = artifact = version = null;
            if (string.IsNullOrWhiteSpace(coordinate)) return false;
            string[] parts = coordinate.Trim().Split(':');
            if (parts.Length < 3 || !string.Equals(parts[0], GroupId, StringComparison.OrdinalIgnoreCase)) return false;
            group = parts[0]; artifact = parts[1]; version = parts[2];
            if (!string.Equals(artifact, "forge", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(artifact, "neoforge", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("NeoForge Maven 坐标包含未知 artifactId：" + artifact);
            return true;
        }

        private static string ValidateRelativePath(string value)
        {
            string normalized = NormalizeInstallerPath(value);
            return normalized;
        }

        private static void AddCandidate(List<string> candidates, string value)
        {
            if (!string.IsNullOrWhiteSpace(value) && !candidates.Contains(value)) candidates.Add(value);
        }

        private static string MatchVersion(List<string> candidates, List<string> versions)
        {
            if (versions == null) return null;
            foreach (string candidate in candidates)
                if (versions.Contains(candidate, StringComparer.OrdinalIgnoreCase)) return candidate;
            return null;
        }

        private static async Task<List<string>> GetMavenVersionsAsync(string artifact)
        {
            DateTime expires;
            List<string> cached;
            lock (MetadataSync)
            {
                if (MetadataCache.TryGetValue(artifact, out cached)
                    && MetadataExpiry.TryGetValue(artifact, out expires) && expires > DateTime.UtcNow)
                    return new List<string>(cached);
                if (!MetadataLocks.ContainsKey(artifact)) MetadataLocks[artifact] = new System.Threading.SemaphoreSlim(1, 1);
            }
            var gate = MetadataLocks[artifact];
            await gate.WaitAsync().ConfigureAwait(false);
            try
            {
                lock (MetadataSync)
                {
                    if (MetadataCache.TryGetValue(artifact, out cached)
                        && MetadataExpiry.TryGetValue(artifact, out expires) && expires > DateTime.UtcNow)
                        return new List<string>(cached);
                }
                string url = OfficialRoot + "net/neoforged/" + artifact + "/maven-metadata.xml";
                string xml = await Pel.Net.GetStringAsync(url).ConfigureAwait(false);
                var versions = ParseMavenVersions(xml);
                if (versions.Count == 0) throw new InvalidOperationException("Maven metadata 未包含版本列表：" + artifact);
                lock (MetadataSync)
                {
                    MetadataCache[artifact] = versions;
                    MetadataExpiry[artifact] = DateTime.UtcNow.AddHours(6);
                }
                return new List<string>(versions);
            }
            finally { gate.Release(); }
        }

        private static List<string> ParseMavenVersions(string xml)
        {
            var versions = new List<string>();
            if (string.IsNullOrEmpty(xml)) return versions;
            const string open = "<version>";
            const string close = "</version>";
            int index = 0;
            while (true)
            {
                int start = xml.IndexOf(open, index, StringComparison.OrdinalIgnoreCase);
                if (start < 0) break;
                start += open.Length;
                int end = xml.IndexOf(close, start, StringComparison.OrdinalIgnoreCase);
                if (end < 0) break;
                string version = xml.Substring(start, end - start).Trim();
                if (version.Length > 0 && !versions.Contains(version, StringComparer.OrdinalIgnoreCase)) versions.Add(version);
                index = end + close.Length;
            }
            return versions;
        }

        private static string NeoForgePrefix(string mcVersion)
        {
            string[] parts = (mcVersion ?? "").Split('.');
            if (parts.Length >= 2 && parts[0] == "1")
            {
                int minor;
                if (int.TryParse(parts[1], out minor)) return minor + "." + (parts.Length > 2 ? parts[2] : "0") + ".";
            }
            return mcVersion ?? "";
        }
    }

    /// <summary>模组加载器：版本查询 + 元数据生成 / 安装。</summary>
    public static class Loaders
    {
        public const string FabricMeta = "https://meta.fabricmc.net";
        public const string QuiltMeta = "https://meta.quiltmc.org";
        public const string FabricMaven = "https://maven.fabricmc.net/";
        public const string QuiltMaven = "https://maven.quiltmc.org/repository/release/";
        public const string MojangMaven = "https://libraries.minecraft.net/";

        #region 版本列表

        /// <summary>加载器元数据镜像（国内访问官方源经常超时，按顺序回退）。</summary>
        private static readonly string[] FabricMirrors =
        {
            "https://bmclapi2.bangbang93.com/fabric-meta",
            "https://meta.fabricmc.net",
            "https://fabricmc.cn"
        };

        private static readonly string[] QuiltMirrors =
        {
            "https://bmclapi2.bangbang93.com/quilt-meta",
            "https://meta.quiltmc.org"
        };

        private static readonly object MirrorSync = new object();
        private static readonly Dictionary<string, string> GoodMirror = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// 直接把所有镜像串行试一遍即可：单个请求有 20s 超时，正常镜像 1s 内就会返回，
        /// 没必要再做额外的并发测速（那样反而要等最慢的那个超时）。
        /// 一旦某镜像成功，本轮后续请求会优先使用它。
        /// </summary>
        private static List<string> MirrorOrder(string[] mirrors, string kind)
        {
            var list = new List<string>();
            string cached;
            lock (MirrorSync)
            {
                if (GoodMirror.TryGetValue(kind, out cached) && !string.IsNullOrEmpty(cached)) list.Add(cached);
            }
            foreach (string m in mirrors) if (!list.Contains(m)) list.Add(m);
            return list;
        }

        private static void RememberMirror(string kind, string baseUrl)
        {
            lock (MirrorSync) { GoodMirror[kind] = baseUrl; }
        }

        public static string CachedMirror(string kind)
        {
            lock (MirrorSync)
            {
                string cached;
                return GoodMirror.TryGetValue(kind, out cached) ? cached : null;
            }
        }

        private static string GetFromMirrors(string[] mirrors, string path, Job job, string kind, Action<string> validate = null)
        {
            Exception last = null;
            foreach (string baseUrl in MirrorOrder(mirrors, kind))
            {
                try
                {
                    if (job != null) job.Phase = "查询" + kind + "元数据（" + new Uri(baseUrl).Host + "）";
                    string text = Downloader.GetString(baseUrl + path, null, job);
                    if (string.IsNullOrEmpty(text)) throw new Exception("返回内容为空");
                    validate?.Invoke(text);
                    RememberMirror(kind, baseUrl);
                    return text;
                }
                catch (OperationCanceledException) when (job != null && job.CancellationToken.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    last = ex;
                    Log.Warn("加载器镜像不可用：" + baseUrl + " → " + ex.Message);
                }
            }
            throw last ?? new Exception("所有加载器镜像都不可用，请检查网络或切换下载源");
        }

        public static List<LoaderVersion> FetchVersions(string kind, string gameVersion, Job job)
        {
            var list = new List<LoaderVersion>();
            if (kind == "fabric")
            {
                string text = GetFromMirrors(FabricMirrors, "/v2/versions/loader/" + Uri.EscapeDataString(gameVersion), job, "fabric");
                var arr = Json.AsArray(Json.Parse(text));
                if (arr != null)
                {
                    foreach (object o in arr)
                    {
                        var d = Json.AsObject(o);
                        var loader = Json.Obj(d, "loader");
                        string ver = Json.Str(loader, "version");
                        if (string.IsNullOrEmpty(ver)) continue;
                        list.Add(new LoaderVersion { Version = ver, Stable = Json.Bool(loader, "stable", true), Maven = Json.Str(loader, "maven") });
                    }
                }
            }
            else if (kind == "quilt")
            {
                string text = GetFromMirrors(QuiltMirrors, "/v3/versions/loader/" + Uri.EscapeDataString(gameVersion), job, "quilt");
                var arr = Json.AsArray(Json.Parse(text));
                if (arr != null)
                {
                    foreach (object o in arr)
                    {
                        var d = Json.AsObject(o);
                        var loader = Json.Obj(d, "loader");
                        string ver = Json.Str(loader, "version");
                        if (string.IsNullOrEmpty(ver)) continue;
                        list.Add(new LoaderVersion { Version = ver, Stable = true, Maven = Json.Str(loader, "maven") });
                    }
                }
                if (list.Count > 0) list[0].Stable = true;
            }
            else if (kind == "optifine")
            {
                foreach (OptifineBuild b in OptifineInstaller.FetchBuilds(gameVersion, job))
                    list.Add(new LoaderVersion { Version = b.CleanDisplay, Stable = !b.Preview, Maven = null });
            }
            else if (kind == "forge" || kind == "neoforge")
            {
                string url = kind == "forge"
                    ? "https://files.minecraftforge.net/net/minecraftforge/forge/promotions_slim.json"
                    : "https://maven.neoforged.net/releases/net/neoforged/neoforge/maven-metadata.xml";
                if (kind == "forge")
                {
                    var promotions = Downloader.GetJson(url, null, false, 60 * 12, job);
                    var promos = Json.Obj(promotions, "promos");
                    var versions = new SortedSet<string>(Comparer<string>.Create(CompareSemver));
                    foreach (KeyValuePair<string, object> kv in promos)
                    {
                        // 键形如 1.20.1-latest / 1.20.1-recommended
                        if (!kv.Key.StartsWith(gameVersion + "-", StringComparison.OrdinalIgnoreCase)) continue;
                        versions.Add(Convert.ToString(kv.Value));
                    }
                    foreach (string v in versions.Reverse())
                        list.Add(new LoaderVersion { Version = v, Stable = true, Maven = "net.minecraftforge:forge:" + v });
                }
                else
                {
                    string forgeXml = Downloader.GetString(
                        "https://maven.neoforged.net/releases/net/neoforged/forge/maven-metadata.xml", null, job);
                    string neoForgeXml = Downloader.GetString(url, null, job);
                    list.AddRange(NeoForgeMavenResolver.BuildVersionsForMinecraft(gameVersion, forgeXml, neoForgeXml));
                }
            }
            return list;
        }

        private static int CompareSemver(string a, string b)
        {
            return U.CompareVersion(a, b);
        }

        #endregion

        #region 安装

        /// <summary>安装指定的加载器，返回生成的版本 ID。</summary>
        public static string Install(LoaderChoice choice, Job job)
        {
            switch (choice.Kind)
            {
                case "fabric": return InstallViaMeta(choice, job, true);
                case "quilt": return InstallViaMeta(choice, job, false);
                case "forge": return ForgeInstaller.Install(choice, job, false);
                case "neoforge": return ForgeInstaller.Install(choice, job, true);
                case "optifine": return OptifineInstaller.Install(choice, job);
                default: throw new Exception("不支持的加载器类型：" + choice.Kind);
            }
        }

        internal static bool SupportsStagedPackInstall(string kind) =>
            kind == "forge" || kind == "neoforge" || kind == "fabric" || kind == "quilt";

        internal static string InstallForStagedPack(LoaderChoice choice, Job job, Action<Job, PackBaseReadiness> awaitBase)
        {
            switch (choice.Kind)
            {
                case "forge": return ForgeInstaller.Install(choice, job, false, awaitBase);
                case "neoforge": return ForgeInstaller.Install(choice, job, true, awaitBase);
                case "fabric": return InstallViaMeta(choice, job, true, awaitBase);
                case "quilt": return InstallViaMeta(choice, job, false, awaitBase);
                default: throw new InvalidOperationException("加载器不支持暂存并行安装：" + choice.Kind);
            }
        }

        internal static bool UsesOnlyParentAssets(Dictionary<string, object> profile, string game, string id) =>
            string.Equals(Json.Str(profile, "inheritsFrom"), game, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(id, game, StringComparison.OrdinalIgnoreCase)
            && !Json.Has(profile, "assetIndex") && !Json.Has(profile, "assets");

        internal static void AwaitPackBase(Job job, Action<Job, PackBaseReadiness> awaitBase, bool runtimeOnly)
        {
            if (awaitBase == null) return;
            job.Phase = runtimeOnly ? "等待原版运行文件就绪" : "等待原版完整就绪";
            awaitBase(job, runtimeOnly ? PackBaseReadiness.Runtime : PackBaseReadiness.Complete);
            job.Pump();
            if (!runtimeOnly) Pel.StagedDownloadReuse.MaterializeBorrowedAssets(job);
        }

        private static string InstallViaMeta(LoaderChoice choice, Job job, bool fabric, Action<Job, PackBaseReadiness> awaitBase = null)
        {
            string game = choice.GameVersion;
            string loaderVer = choice.LoaderVersion;
            if (string.IsNullOrEmpty(loaderVer))
            {
                List<LoaderVersion> versions = FetchVersions(choice.Kind, game, job);
                if (versions.Count == 0) throw new Exception("没有找到 " + game + " 可用的 " + (fabric ? "Fabric" : "Quilt") + " 版本");
                loaderVer = versions[0].Version;
            }
            job.Phase = "获取 " + (fabric ? "Fabric" : "Quilt") + " 元数据";
            string path = (fabric ? "/v2/versions/loader/" : "/v3/versions/loader/")
                + Uri.EscapeDataString(game) + "/" + Uri.EscapeDataString(loaderVer) + "/profile/json";
            Dictionary<string, object> profile = null;
            GetFromMirrors(fabric ? FabricMirrors : QuiltMirrors, path, job, fabric ? "fabric" : "quilt", text =>
            {
                var parsed = Json.AsObject(Json.Parse(text));
                if (fabric) Pel.FabricMeta.ValidateProfile(parsed, game, loaderVer);
                else ValidateQuiltProfile(parsed, game, loaderVer);
                profile = parsed;
            });
            if (profile == null) throw new Exception("加载器元数据格式错误");

            string id = Json.Str(profile, "id");
            if (string.IsNullOrEmpty(id)) id = (fabric ? "fabric-loader-" : "quilt-loader-") + loaderVer + "-" + game;
            id = U.NormalizeVersionName(id);
            profile["inheritsFrom"] = game;
            if (!Json.Has(profile, "type")) profile["type"] = "release";
            profile[Pel.VersionBranding.Loader] = choice.Kind;
            profile[Pel.VersionBranding.LoaderVersion] = loaderVer;
            profile[Pel.VersionBranding.InstalledAt] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
            if (fabric) Pel.InstanceService.ApplyFabricProfile(profile, profile);

            if (string.Equals(id, game, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("加载器配置不能覆盖原版：" + id);
            bool runtimeOnly = awaitBase != null && UsesOnlyParentAssets(profile, game, id);
            AwaitPackBase(job, awaitBase, runtimeOnly);
            Paths.EnsureStructure();
            U.WriteAllText(Paths.VersionJson(id), Json.Stringify(profile, true));
            Log.Info("已生成版本配置：" + Paths.VersionJson(id));

            // 下载加载器本身的库文件
            var meta = VersionMeta.LoadChain(id);
            if (meta?.Parent == null) throw new InvalidDataException("无法读取完整的加载器继承链：" + id);
            Installer.Prepare(id, job, awaitBase == null || runtimeOnly);
            return id;
        }

        internal static void ValidateQuiltProfile(Dictionary<string, object> profile, string game, string loaderVersion)
        {
            string main = Json.Str(profile, "mainClass");
            if (profile == null || !string.Equals(Json.Str(profile, "inheritsFrom"), game, StringComparison.Ordinal)
                || string.IsNullOrEmpty(main) || !main.StartsWith("org.quiltmc.loader.", StringComparison.Ordinal)
                || !Json.Arr(profile, "libraries").Any(lib => string.Equals(
                    Json.Str(Json.AsObject(lib), "name"), "org.quiltmc:quilt-loader:" + loaderVersion, StringComparison.Ordinal)))
                throw new InvalidDataException("Quilt 配置与请求的 Minecraft、加载器版本或启动入口不匹配");
        }

        #endregion

        /// <summary>从版本 JSON 推断加载器信息，供界面展示。</summary>
        public static string Describe(VersionMeta meta)
        {
            if (meta == null) return "";
            string loader = Pel.Json.Str(Pel.VersionBranding.Read(meta.Raw, Pel.VersionBranding.Loader), "");
            string loaderVer = Pel.Json.Str(Pel.VersionBranding.Read(meta.Raw, Pel.VersionBranding.LoaderVersion), "");
            if (!string.IsNullOrEmpty(loader))
            {
                string name = loader == "fabric" ? "Fabric" : loader == "quilt" ? "Quilt"
                    : loader == "forge" ? "Forge" : loader == "optifine" ? "OptiFine" : "NeoForge";
                return name + (string.IsNullOrEmpty(loaderVer) ? "" : " " + loaderVer);
            }
            // OptiFine 安装器生成的版本通常叫 1.21.4-OptiFine_HD_U_J3
            string rawId = meta.Id ?? "";
            int ofIdx = rawId.IndexOf("OptiFine", StringComparison.OrdinalIgnoreCase);
            if (ofIdx >= 0)
            {
                string tail = rawId.Substring(ofIdx + "OptiFine".Length).Trim('_', '-');
                return tail.Length > 0 ? "OptiFine " + tail : "OptiFine";
            }
            string mc = meta.MainClass ?? "";
            if (mc.StartsWith("net.fabricmc", StringComparison.OrdinalIgnoreCase)) return "Fabric";
            if (mc.StartsWith("org.quiltmc", StringComparison.OrdinalIgnoreCase)) return "Quilt";
            if (mc.StartsWith("cpw.mods", StringComparison.OrdinalIgnoreCase) || mc.StartsWith("net.minecraftforge", StringComparison.OrdinalIgnoreCase)) return "Forge";
            if (mc.StartsWith("net.neoforged", StringComparison.OrdinalIgnoreCase)) return "NeoForge";
            return "";
        }

        /// <summary>原版版本（用于筛选可安装加载器的游戏版本）。</summary>
        public static bool IsVanillaInstallable(VersionSummary v)
        {
            return v.IsRelease || v.IsSnapshot;
        }
    }
}
