using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Geode.Core
{
    /// <summary>
    /// 镜像池：为同一个文件生成多个候选地址，并按实测速度 / 失败次数动态排序。
    /// 国内访问 Maven 与 Mojang 资源经常断流，单一源不可靠。
    /// </summary>
    public static class MirrorPool
    {
        private static readonly object Sync = new object();
        private static readonly Dictionary<string, double> Speed = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, int> Failures = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, DateTime> Blocked = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        /// <summary>连续超时（含连接被掐断）计数；与普通失败分开，因为超时是"源不可用"的最强信号。</summary>
        private static readonly Dictionary<string, int> Timeouts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        private const int TimeoutBlockThreshold = 2;
        private const int TimeoutCooldownSeconds = 60;
        /// <summary>该时间窗内的多次超时只计一次（一次集中卡顿会让几十个流同时超时）。</summary>
        private const int TimeoutBurstSeconds = 10;
        /// <summary>该时间窗内有成功完成的流，就不熔断该主机。</summary>
        private const int HealthySuccessSeconds = 30;
        private static readonly Dictionary<string, DateTime> LastTimeoutCounted = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, DateTime> LastSuccess = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);

        /// <summary>记录一次成功的传输。</summary>
        public static void ReportSuccess(string url, double bytesPerSecond) => ReportSuccessAt(url, bytesPerSecond, DateTime.UtcNow);

        internal static void ReportSuccessAt(string url, double bytesPerSecond, DateTime nowUtc)
        {
            string host = HostOf(url);
            if (host == null) return;
            lock (Sync)
            {
                LastSuccess[host] = nowUtc;
                double old;
                if (Speed.TryGetValue(host, out old) && old > 0)
                    Speed[host] = old * 0.6 + bytesPerSecond * 0.4;
                else
                    Speed[host] = bytesPerSecond;
                int f;
                if (Failures.TryGetValue(host, out f) && f > 0) Failures[host] = f - 1;
                Timeouts.Remove(host);
                Blocked.Remove(host);
            }
        }

        /// <summary>
        /// 记录一次超时 / 传输流被掐断。超时是最明确的"源不可用"信号，
        /// 连续两次就先熔断一小段时间，别让它继续吃重试预算（实测这类源会连续几十次超时）。
        /// 冷却到期后自动恢复尝试；任意一次成功都会立即清零。
        /// </summary>
        public static void ReportTimeout(string url) => ReportTimeoutAt(url, DateTime.UtcNow);

        /// <summary>
        /// 带时间戳的超时记录（便于测试）。两条保护避免误熔断一个整体可用的镜像：
        /// 1) 同一主机一次集中卡顿会让几十个流在几秒内一起超时，这只算一次；
        /// 2) 最近仍有流成功完成的主机不熔断，只是慢，而不是不可用。
        /// </summary>
        internal static void ReportTimeoutAt(string url, DateTime nowUtc)
        {
            string host = HostOf(url);
            if (host == null) return;
            lock (Sync)
            {
                DateTime lastCounted;
                if (LastTimeoutCounted.TryGetValue(host, out lastCounted)
                    && (nowUtc - lastCounted).TotalSeconds < TimeoutBurstSeconds) return;
                LastTimeoutCounted[host] = nowUtc;
                int t;
                Timeouts.TryGetValue(host, out t);
                t++;
                Timeouts[host] = t;
                DateTime lastSuccess;
                bool recentlyHealthy = LastSuccess.TryGetValue(host, out lastSuccess)
                    && (nowUtc - lastSuccess).TotalSeconds < HealthySuccessSeconds;
                if (t >= TimeoutBlockThreshold && !recentlyHealthy)
                    Blocked[host] = nowUtc.AddSeconds(TimeoutCooldownSeconds);
            }
        }

        /// <summary>该主机是否还在熔断冷却期。</summary>
        public static bool IsCoolingDown(string url) => IsBlocked(url);

        /// <summary>记录一次失败；连续失败会被短暂拉黑。</summary>
        public static void ReportFailure(string url)
        {
            string host = HostOf(url);
            if (host == null) return;
            lock (Sync)
            {
                int f;
                Failures.TryGetValue(host, out f);
                f++;
                Failures[host] = f;
                if (f >= 3) Blocked[host] = DateTime.UtcNow.AddMinutes(5);
            }
        }

        public static bool IsBlocked(string url)
        {
            string host = HostOf(url);
            if (host == null) return false;
            lock (Sync)
            {
                DateTime until;
                if (!Blocked.TryGetValue(host, out until)) return false;
                if (until <= DateTime.UtcNow) { Blocked.Remove(host); return false; }
                return true;
            }
        }

        public static string HostOf(string url)
        {
            if (string.IsNullOrEmpty(url)) return null;
            try { return new Uri(url).Host; }
            catch { return null; }
        }

        /// <summary>按历史表现给候选地址排序：速度快的优先，被拉黑的排到最后。</summary>
        public static List<string> Order(IEnumerable<string> urls)
        {
            var list = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string u in urls)
            {
                if (string.IsNullOrEmpty(u)) continue;
                if (seen.Add(u)) list.Add(u);
            }
            lock (Sync)
            {
                // Stable ties are important: otherwise ranking an already ranked
                // pair can invert it and make the primary and hedge hit one URL.
                return list.OrderBy(Score).ToList();
            }
        }

        private static double Score(string url)
        {
            string host = HostOf(url);
            if (host == null) return 0;
            double score = 0;
            DateTime until;
            if (Blocked.TryGetValue(host, out until) && until > DateTime.UtcNow) score += 100000;
            int f;
            if (Failures.TryGetValue(host, out f)) score += f * 5000;
            double speed;
            if (Speed.TryGetValue(host, out speed) && speed > 1)
                score -= Math.Min(4000, Math.Log(speed) * 400);
            return score;
        }

        public static void Clear()
        {
            lock (Sync) { Speed.Clear(); Failures.Clear(); Blocked.Clear(); Timeouts.Clear(); LastTimeoutCounted.Clear(); LastSuccess.Clear(); }
        }

        /// <summary>镜像站的 Maven 根地址（相对路径直接拼接）。</summary>
        public static readonly string[] MavenMirrors =
        {
            "https://bmclapi2.bangbang93.com/maven/",
            "https://maven.aliyun.com/repository/public/",
            "https://maven.minecraftforge.net/",
            "https://maven.neoforged.net/releases/"
        };
    }

    /// <summary>负责把「官方地址」翻译成「一组可尝试的地址」。</summary>
    public static class UrlMap
    {
        /// <summary>Forge / NeoForge 安装包与库的镜像候选。</summary>
        public static List<string> ForgeCandidates(string officialUrl)
        {
            var list = new List<string>();
            const string forgeMaven = "https://maven.minecraftforge.net/";
            const string neoMaven = "https://maven.neoforged.net/releases/";
            if (officialUrl.StartsWith(forgeMaven, StringComparison.OrdinalIgnoreCase))
            {
                string rel = officialUrl.Substring(forgeMaven.Length);
                // 国内直连 Forge 官方 maven 经常几十秒才响应，BMCLAPI 镜像通常秒回
                list.Add("https://bmclapi2.bangbang93.com/maven/" + rel);
                list.Add("https://maven.minecraftforge.net/" + rel);
            }
            else if (officialUrl.StartsWith(neoMaven, StringComparison.OrdinalIgnoreCase))
            {
                string rel = officialUrl.Substring(neoMaven.Length);
                list.Add("https://bmclapi2.bangbang93.com/maven/" + rel);
                list.Add("https://maven.neoforged.net/releases/" + rel);
            }
            else
            {
                list.Add(officialUrl);
            }
            return list;
        }
        /// <summary>把官方库地址拆成仓库根 + 相对路径。</summary>
        public static bool TrySplitLibrary(string url, out string relative)
        {
            relative = null;
            if (string.IsNullOrEmpty(url)) return false;
            string[] roots =
            {
                "https://libraries.minecraft.net/",
                "https://maven.fabricmc.net/",
                "https://maven.quiltmc.org/repository/release/",
                "https://maven.quiltmc.org/repository/snapshot/",
                "https://maven.minecraftforge.net/",
                "https://maven.neoforged.net/releases/",
                "https://maven.aliyun.com/repository/public/",
                "https://maven.aliyun.com/repository/central/",
                "https://bmclapi2.bangbang93.com/maven/",
                "https://repo1.maven.org/maven2/",
                "https://repo.maven.apache.org/maven2/"
            };
            foreach (string root in roots)
            {
                if (url.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                {
                    relative = url.Substring(root.Length);
                    return true;
                }
            }
            return false;
        }

        /// <summary>生成库文件的候选地址：按 group 判断正确的仓库，再叠加各镜像。</summary>
        public static List<string> LibraryCandidates(string officialUrl) => VerifiedLibraryCandidates(officialUrl, null);

        internal static List<string> VerifiedLibraryCandidates(string officialUrl, string expectedSha1)
        {
            var urls = new List<string>();
            bool preferMirror = PreferMirrorSource();
            string relative;
            bool split = TrySplitLibrary(officialUrl, out relative);

            if (split)
            {
                // 该构件真正所在的仓库（Forge / NeoForge 的库不在 libraries.minecraft.net 上）
                string origin = OriginFor(relative, officialUrl);
                var mirrors = new List<string>();
                // Do not probe unrelated repositories for Fabric/Quilt-owned libraries.
                if (IsFabricRepository(origin))
                {
                    mirrors.Add(origin + relative);
                    mirrors.AddRange(FabricAsmFallbacks(officialUrl, preferMirror));
                    if (Pel.Store.SourceMode() != 1 && Pel.LaunchDependencies.HasDigest(expectedSha1))
                        mirrors.AddRange(FabricLoaderFallbacks(officialUrl));
                }
                else if (preferMirror)
                {
                    foreach (string m in MavenMirrorsFor(relative)) mirrors.Add(m + relative);
                    mirrors.Add(origin + relative);
                }
                else
                {
                    mirrors.Add(origin + relative);
                    foreach (string m in MavenMirrorsFor(relative)) mirrors.Add(m + relative);
                }
                urls.AddRange(mirrors);
                bool neoForgeProcessorArtifact = relative.StartsWith("cpw/mods/", StringComparison.OrdinalIgnoreCase);
                bool officialIsNeoForge = officialUrl.StartsWith("https://maven.neoforged.net/releases/", StringComparison.OrdinalIgnoreCase);
                if (!urls.Contains(officialUrl) && (!neoForgeProcessorArtifact || officialIsNeoForge)) urls.Add(officialUrl);
            }
            else
            {
                // 未知仓库（例如第三方 maven），只能用原址
                string mapped = Sources.Map(Sources.Current, officialUrl);
                bool mappedIsDifferent = !string.IsNullOrEmpty(mapped) &&
                    !string.Equals(mapped, officialUrl, StringComparison.OrdinalIgnoreCase);
                if (preferMirror && mappedIsDifferent) urls.Add(mapped);
                urls.Add(officialUrl);
                if (!preferMirror && mappedIsDifferent) urls.Add(mapped);
            }
            int sourceMode = Pel.Store.SourceMode();
            urls.AddRange(PublicMavenFallbacks(officialUrl, expectedSha1, sourceMode));
            return MirrorPool.Order(urls);
        }

        /// <summary>
        /// 库/元数据下载时的源优先级，跟随启动器「下载源」设置（settings.json 的 source）。
        /// 1=仅官方 → 官方优先；2=仅镜像 → 镜像优先；0=自动 → 镜像优先、官方兜底。
        /// 这里不能读 <see cref="Sources.Current"/>：那个开关读的是 Config 的 downloadSource 键且默认
        /// official，而设置界面写的是 settings.json 的 source，两者从未同步，导致自动模式实际上
        /// 一直是官方优先（墙内库阶段只有 ~70 KB/s）。
        /// </summary>
        internal static bool PreferMirrorSource() => Pel.Store.SourceMode() != 1;

        // Some loader repositories also serve upstream third-party releases.
        // Try the same Maven coordinate on Central only if the plan can verify
        // that the bytes are identical. Never re-route loader-owned artifacts.
        internal static IEnumerable<string> PublicMavenFallbacks(string url, string expectedSha1, int sourceMode)
        {
            if (string.IsNullOrEmpty(expectedSha1) ||
                !System.Text.RegularExpressions.Regex.IsMatch(expectedSha1, @"\A[0-9a-fA-F]{40}\z") ||
                !TrySplitLibrary(url, out var path) ||
                url.StartsWith("https://maven.quiltmc.org/repository/snapshot/", StringComparison.OrdinalIgnoreCase) ||
                new[] { "net/neoforged/", "net/minecraftforge/", "net/fabricmc/", "org/quiltmc/", "com/mojang/", "net/minecraft/", "cpw/mods/" }
                    .Any(prefix => path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))) yield break;
            var coordinate = System.Text.RegularExpressions.Regex.Match(path,
                @"\A(?:[A-Za-z0-9_][A-Za-z0-9_.-]*/)+(?<artifact>[A-Za-z0-9_][A-Za-z0-9_.-]*)/(?<version>[A-Za-z0-9][A-Za-z0-9_.+-]*)/\k<artifact>-\k<version>(?:-[A-Za-z0-9][A-Za-z0-9_.+-]*)?\.jar\z");
            if (!coordinate.Success || coordinate.Groups["version"].Value.EndsWith("-SNAPSHOT", StringComparison.OrdinalIgnoreCase)) yield break;
            if (sourceMode != 2) yield return "https://repo.maven.apache.org/maven2/" + path;
            if (sourceMode != 1) yield return "https://maven.aliyun.com/repository/central/" + path;
        }

        /// <summary>根据 Maven 相对路径推测构件所属仓库。</summary>
        public static string OriginFor(string relative) { return OriginFor(relative, null); }

        public static string OriginFor(string relative, string sourceUrl)
        {
            Uri source;
            if (Uri.TryCreate(sourceUrl, UriKind.Absolute, out source))
            {
                if (source.Host.Equals("maven.fabricmc.net", StringComparison.OrdinalIgnoreCase)) return "https://maven.fabricmc.net/";
                if (source.Host.Equals("maven.quiltmc.org", StringComparison.OrdinalIgnoreCase)) return "https://maven.quiltmc.org/repository/release/";
                if (source.Host.Equals("maven.minecraftforge.net", StringComparison.OrdinalIgnoreCase)) return "https://maven.minecraftforge.net/";
                if (source.Host.Equals("maven.neoforged.net", StringComparison.OrdinalIgnoreCase)) return "https://maven.neoforged.net/releases/";
                if (source.Host.Equals("repo.maven.apache.org", StringComparison.OrdinalIgnoreCase)) return "https://repo.maven.apache.org/maven2/";
                if (source.Host.Equals("repo1.maven.org", StringComparison.OrdinalIgnoreCase)) return "https://repo1.maven.org/maven2/";
            }
            if (string.IsNullOrEmpty(relative)) return "https://libraries.minecraft.net/";
            if (relative.StartsWith("net/minecraftforge/", StringComparison.OrdinalIgnoreCase))
                return "https://maven.minecraftforge.net/";
            if (relative.StartsWith("net/neoforged/", StringComparison.OrdinalIgnoreCase))
                return "https://maven.neoforged.net/releases/";
            // NeoForge installer processors also publish runtime artifacts under
            // cpw.mods; those coordinates are not available from Maven Central.
            if (relative.StartsWith("cpw/mods/", StringComparison.OrdinalIgnoreCase))
                return "https://maven.neoforged.net/releases/";
            if (relative.StartsWith("net/fabricmc/", StringComparison.OrdinalIgnoreCase))
                return "https://maven.fabricmc.net/";
            if (relative.StartsWith("org/quiltmc/", StringComparison.OrdinalIgnoreCase))
                return "https://maven.quiltmc.org/repository/release/";
            return "https://libraries.minecraft.net/";
        }

        private static bool IsFabricRepository(string origin)
        { return origin.StartsWith("https://maven.fabricmc.net/", StringComparison.OrdinalIgnoreCase)
            || origin.StartsWith("https://maven.quiltmc.org/", StringComparison.OrdinalIgnoreCase); }

        // Fabric profiles normally omit hashes and declare only the Fabric Maven
        // repository. BMCLAPI also serves this exact loader coordinate. Keep the
        // official URL first and do not rewrite arbitrary third-party libraries.
        internal static IEnumerable<string> FabricLoaderFallbacks(string url)
        {
            const string root = "https://maven.fabricmc.net/";
            if (string.IsNullOrEmpty(url) || !url.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                yield break;
            string path = url.Substring(root.Length);
            var match = System.Text.RegularExpressions.Regex.Match(path,
                @"\Anet/fabricmc/fabric-loader/(?<v>[A-Za-z0-9][A-Za-z0-9_.+-]*)/fabric-loader-\k<v>\.jar\z");
            if (match.Success) yield return "https://bmclapi2.bangbang93.com/maven/" + path;
        }

        // Fabric also serves upstream ASM under its original Maven Central coordinates.
        // Do not apply this fallback to Fabric-owned or patched artifacts.
        internal static IEnumerable<string> FabricAsmFallbacks(string url, bool includeMirror)
        {
            const string root = "https://maven.fabricmc.net/";
            if (string.IsNullOrEmpty(url) || !url.StartsWith(root + "org/ow2/asm/", StringComparison.OrdinalIgnoreCase)) yield break;
            string path = url.Substring(root.Length);
            var coordinate = System.Text.RegularExpressions.Regex.Match(path,
                @"\Aorg/ow2/asm/(?<module>asm(?:-[a-z]+)?)/(?<version>[0-9]+(?:\.[0-9]+)+)/\k<module>-\k<version>\.jar\z");
            if (!coordinate.Success) yield break;
            yield return "https://repo.maven.apache.org/maven2/" + path;
            if (includeMirror) yield return "https://maven.aliyun.com/repository/central/" + path;
        }

        private static IEnumerable<string> MavenMirrorsFor(string relative)
        {
            // Forge and NeoForge own distinct repositories; only BMCLAPI exposes the
            // corresponding consolidated Maven mirror. Avoid querying each other's
            // origins (which otherwise turn a successful install into extra 404s).
            if (relative.StartsWith("net/minecraftforge/", StringComparison.OrdinalIgnoreCase)
                || relative.StartsWith("net/neoforged/", StringComparison.OrdinalIgnoreCase)
                || relative.StartsWith("cpw/mods/", StringComparison.OrdinalIgnoreCase))
                return new[] { MirrorPool.MavenMirrors[0] };
            return new[] { MirrorPool.MavenMirrors[0], MirrorPool.MavenMirrors[1] };
        }

        /// <summary>生成资源对象文件的候选地址。</summary>
        public static List<string> AssetCandidates(string hash)
        {
            if (string.IsNullOrEmpty(hash) || hash.Length < 2) return new List<string>();
            string sub = hash.Substring(0, 2);
            string official = "https://resources.download.minecraft.net/" + sub + "/" + hash;
            var urls = new List<string>();
            if (PreferMirrorSource())
            {
                urls.Add("https://bmclapi2.bangbang93.com/assets/" + sub + "/" + hash);
                urls.Add(official);
                urls.Add("https://mc.mirroredge.top/assets/" + sub + "/" + hash);
            }
            else
            {
                urls.Add(official);
                urls.Add("https://bmclapi2.bangbang93.com/assets/" + sub + "/" + hash);
            }
            return MirrorPool.Order(urls);
        }

        /// <summary>生成版本元数据（JSON / jar）的候选地址。</summary>
        private static string ObjectMirror(string url)
        {
            const string pistonData = "https://piston-data.mojang.com/v1/objects/";
            const string launcher = "https://launcher.mojang.com/v1/objects/";
            string tail;
            if (url.StartsWith(pistonData, StringComparison.OrdinalIgnoreCase)) tail = url.Substring(pistonData.Length);
            else if (url.StartsWith(launcher, StringComparison.OrdinalIgnoreCase)) tail = url.Substring(launcher.Length);
            else return null;
            return string.IsNullOrEmpty(tail) ? null : "https://bmclapi2.bangbang93.com/v1/objects/" + tail;
        }

        public static List<string> MetaCandidates(string officialUrl)
        {
            var urls = new List<string>();
            // Client jars live on piston-data. The official host often stalls at well under
            // 100 KB/s without ever erroring, so a slow candidate never loses and the mirror
            // is never tried. Add the BMCLAPI object mirror explicitly and honour the source
            // preference: auto/mirror put it first, "official only" keeps it last.
            bool preferMirror = PreferMirrorSource();
            string objectMirror = ObjectMirror(officialUrl);
            if (preferMirror && !string.IsNullOrEmpty(objectMirror)) urls.Add(objectMirror);
            urls.Add(Sources.Map(Sources.Current, officialUrl));
            urls.Add(officialUrl);
            if (!preferMirror && !string.IsNullOrEmpty(objectMirror)) urls.Add(objectMirror);
            // BMCLAPI 的 /mc/ 前缀只接受 piston-meta / launchermeta 的路径。
            // 直接拼 piston-data（例如客户端 jar 的 /v1/objects/<sha1>/client.jar）会 404，
            // 以前每个分片都要白跑一次重试，日志里全是 404。
            string mirrored = Sources.Current.Kind == SourceKind.Official ? StripMojangMeta(officialUrl) : null;
            if (!string.IsNullOrEmpty(mirrored))
                urls.Add("https://bmclapi2.bangbang93.com/mc/" + mirrored);
            return MirrorPool.Order(urls);
        }

        private static string StripMojangMeta(string url)
        {
            const string a = "https://piston-meta.mojang.com/";
            const string b = "https://launchermeta.mojang.com/";
            if (url.StartsWith(a, StringComparison.OrdinalIgnoreCase)) return url.Substring(a.Length);
            if (url.StartsWith(b, StringComparison.OrdinalIgnoreCase)) return url.Substring(b.Length);
            return null;   // piston-data 等其它主机没有对应的 /mc/ 映射
        }
    }
}
