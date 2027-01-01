using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Linq;
using System.Threading.Tasks;

namespace Geode.Core
{
    public class JavaInfo
    {
        public string Path;
        public int Major;
        public string Version;
        public string Vendor;
        public bool Is64Bit;
        public string Arch;
        public string Source;   // detected / settings / jre / download
        // In-memory only. Display metadata loaded from disk never counts as a successful probe.
        internal DateTime ProbedAt;
        internal string ProbeStamp;

        public override string ToString()
        {
            return "Java " + Major + (Is64Bit ? " (64 位)" : " (32 位)") + " · " + (Vendor ?? "未知") + " · " + Version;
        }

        public string ShortName
        {
            get { return "Java " + Major; }
        }
    }

    /// <summary>Java 检测、选择与自动下载（Eclipse Temurin）。</summary>
    public static class Java
    {
        private static readonly object Sync = new object();
        private static List<JavaInfo> _cache;

        public static event Action<string> ProbeMessage;

        public static List<JavaInfo> Cached
        {
            get { lock (Sync) { return _cache == null ? new List<JavaInfo>() : new List<JavaInfo>(_cache); } }
        }

        /// <summary>扫描本机 Java：手动配置、PATH、常见安装位置、启动器内置目录。</summary>
        private static readonly object ScanSync = new object();
        private static DateTime cacheAt;

        private static string RuntimeStamp(string path)
        {
            try
            {
                var stamp = StartupStamp(path);
                if (stamp == null) return null;
                var bin = System.IO.Path.GetDirectoryName(path);
                // Replacing just the VM can break an otherwise unchanged launcher (JDK 8: nested JRE).
                foreach (var dir in new[] { bin, System.IO.Path.Combine(System.IO.Path.GetDirectoryName(bin), "jre", "bin") })
                    foreach (var name in new[] { "server", "client", "default", "compressedrefs" })
                    {
                        var vm = new FileInfo(System.IO.Path.Combine(dir, name, "jvm.dll"));
                        if (vm.Exists) return stamp + ":" + vm.Length + ":" + vm.LastWriteTimeUtc.Ticks;
                    }
                return stamp;
            }
            catch { return null; }
        }

        private static bool ProbeCurrent(JavaInfo info)
        {
            var age = DateTime.UtcNow - info.ProbedAt;
            return age >= TimeSpan.Zero && age.TotalMinutes < 5 && info.ProbeStamp != null
                && info.ProbeStamp == RuntimeStamp(info.Path);
        }

        private static List<JavaInfo> CurrentCache()
        {
            List<JavaInfo> snapshot;
            lock (Sync)
            {
                if (_cache == null || (DateTime.UtcNow - cacheAt).TotalMinutes >= 5) return null;
                snapshot = new List<JavaInfo>(_cache);
            }
            return snapshot.All(ProbeCurrent) ? snapshot : null;
        }

        // Refresh the paths on every scan, but only start JVMs that are new, changed or expired.
        // A scan must not renew the age of a reused result.
        private static List<JavaInfo> ProbeCandidates(IEnumerable<string> candidates)
        {
            var previous = new Dictionary<string, JavaInfo>(StringComparer.OrdinalIgnoreCase);
            foreach (var info in Cached) previous[info.Path] = info;
            var results = new System.Collections.Concurrent.ConcurrentBag<JavaInfo>();
            Parallel.ForEach(candidates, new ParallelOptions { MaxDegreeOfParallelism = 4 }, candidate =>
            {
                if (!previous.TryGetValue(candidate, out var info) || !ProbeCurrent(info)) info = Probe(candidate);
                if (info != null) results.Add(info);
            });
            return results.GroupBy(j => j.Path, StringComparer.OrdinalIgnoreCase).Select(g => g.First())
                .OrderByDescending(j => j.Major).ThenByDescending(j => j.Is64Bit).ThenBy(j => j.Path, StringComparer.OrdinalIgnoreCase).ToList();
        }

        public static List<JavaInfo> Detect(bool includeRegistry, string extraPath = null, IEnumerable<string> extraPaths = null)
        {
            lock (ScanSync)
            {
                var paths = new List<string>(extraPaths ?? Enumerable.Empty<string>());
                paths.Add(extraPath);
                paths.Add(Config.Current.GetString("javaPath", ""));
                var candidates = JavaDiscovery.Candidates(includeRegistry, paths);
                var found = ProbeCandidates(candidates);
                foreach (var info in found) info.Source = "自动检测";
                lock (Sync) { _cache = found; cacheAt = DateTime.UtcNow; }
                try { File.WriteAllLines(System.IO.Path.Combine(Paths.DataRoot, "java-detected.txt"), found.Select(j => j.Path)); } catch { }
                SaveStartup(found);
                string summary = "Java 扫描完成：" + candidates.Count + " 个候选，" + found.Count + " 个可用运行时";
                Log.Info(summary);
                Raise(summary);
                return new List<JavaInfo>(found);
            }
        }

        public static List<JavaInfo> GetDetected()
        {
            return GetForLaunch(0, int.MaxValue);
        }

        internal static List<JavaInfo> GetForLaunch(int requiredMajor, int maximumMajor)
        {
            lock (ScanSync)
            {
                var current = CurrentCache();
                if (current != null && (requiredMajor <= 0 || current.Any(j => j.Major >= requiredMajor && j.Major <= maximumMajor)))
                    return current;
                // A partial startup cache can miss a compatible JVM. Search once, even on a cold miss.
                return Detect(true);
            }
        }

        // Startup validates only previously discovered executables; never walks disks.
        public static List<JavaInfo> ValidateSavedDetected(string explicitPath)
        {
            lock (ScanSync)
            {
                string requested = JavaDiscovery.Executable(explicitPath);
                if (requested != null) requested = JavaDiscovery.Canonical(requested);
                var valid = CurrentCache();
                if (valid != null && valid.Count > 0 && (requested == null || valid.Any(j => string.Equals(j.Path, requested, StringComparison.OrdinalIgnoreCase))))
                    return valid;
                var paths = new List<string>();
                if (requested != null) paths.Add(requested);
                lock (Sync) if (_cache != null) paths.AddRange(_cache.Select(j => j.Path));
                try { string file = System.IO.Path.Combine(Paths.DataRoot, "java-detected.txt");
                    if (File.Exists(file) && new FileInfo(file).Length < 64 * 1024) paths.AddRange(File.ReadAllLines(file)); } catch { }
                var found = ProbeCandidates(paths.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.OrdinalIgnoreCase).Take(32));
                if (found.Count > 0) { lock (Sync) { _cache = found; cacheAt = DateTime.UtcNow; } }
                SaveStartup(found);
                return found;
            }
        }

        private static string StartupStamp(string path)
        {
            var exe = new FileInfo(path);
            if (!exe.Exists) return null;
            string home = System.IO.Path.GetDirectoryName(System.IO.Path.GetDirectoryName(path));
            var release = new FileInfo(System.IO.Path.Combine(home, "release"));
            return exe.Length + ":" + exe.LastWriteTimeUtc.Ticks + ":" + (release.Exists ? release.LastWriteTimeUtc.Ticks : 0);
        }
        private static void SaveStartup(List<JavaInfo> found)
        {
            try { Pel.Cache.Write("startup/java.json", Pel.Json.Stringify(found.Select(j => new Dictionary<string, object> {
                { "path", j.Path }, { "stamp", StartupStamp(j.Path) }, { "major", j.Major }, { "version", j.Version },
                { "vendor", j.Vendor }, { "arch", j.Arch }, { "is64", j.Is64Bit }
            }).ToArray())); } catch { }
        }
        public static List<JavaInfo> GetStartupDetected(string explicitPath)
        {
            var found = new List<JavaInfo>();
            try { foreach (var raw in Pel.Json.Arr(Pel.Cache.Read("startup/java.json", 0))) {
                var row = Pel.Json.Obj(raw); if (row == null) continue;
                string path = Pel.Json.Str(Pel.Json.Pick(row,"path"));
                if (string.IsNullOrWhiteSpace(path) || StartupStamp(path) != Pel.Json.Str(Pel.Json.Pick(row,"stamp"))) continue;
                found.Add(new JavaInfo { Path = path, Major = (int)Pel.Json.Long(Pel.Json.Pick(row,"major")), Version = Pel.Json.Str(Pel.Json.Pick(row,"version")),
                    Vendor = Pel.Json.Str(Pel.Json.Pick(row,"vendor")), Arch = Pel.Json.Str(Pel.Json.Pick(row,"arch")), Is64Bit = Pel.Json.Bool(Pel.Json.Pick(row,"is64")) });
            } } catch { }
            // Metadata is for display only: do not populate the validated launch cache.
            return found.OrderByDescending(j => j.Major).ToList();
        }

        public static void InvalidateCache()
        {
            lock (Sync) { _cache = null; cacheAt = DateTime.MinValue; }
        }

        public static JavaInfo Probe(string javaPath)
        {
            javaPath = JavaDiscovery.Executable(javaPath);
            if (javaPath == null) return null;
            try
            {
                var psi = new ProcessStartInfo(javaPath, "-XshowSettings:properties -version")
                {
                    UseShellExecute = false,
                    RedirectStandardError = true,
                    RedirectStandardOutput = true,
                    CreateNoWindow = true
                };
                using (var p = Process.Start(psi))
                {
                    var stderr = ReadOutput(p.StandardError.BaseStream);
                    var stdout = ReadOutput(p.StandardOutput.BaseStream);
                    if (!p.WaitForExit(6000)) { try { p.Kill(); } catch { } Log.Warn("检测 Java 超时：" + javaPath); return null; }
                    if (!Task.WaitAll(new Task[] { stdout, stderr }, 1000)) { Log.Warn("Java 检测输出读取超时：" + javaPath); return null; }
                    if (p.ExitCode != 0) { Log.Warn("Java 检测退出码 " + p.ExitCode + "：" + javaPath
                        + Environment.NewLine + DecodeOutput(stderr.Result) + Environment.NewLine + DecodeOutput(stdout.Result)); return null; }
                    string all = DecodeOutput(stdout.Result) + "\n" + DecodeOutput(stderr.Result);
                    var info = new JavaInfo { Path = javaPath };
                    Match m = Regex.Match(all, @"java\.version\s*=\s*(\S+)");
                    if (m.Success) info.Version = m.Groups[1].Value.Trim();
                    if (string.IsNullOrEmpty(info.Version))
                    {
                        m = Regex.Match(all, @"(?:version|openjdk version)\s*""([^""]+)""");
                        if (m.Success) info.Version = m.Groups[1].Value.Trim();
                    }
                    m = Regex.Match(all, @"java\.vendor\s*=\s*(.+)");
                    if (m.Success) info.Vendor = m.Groups[1].Value.Trim();
                    if (string.IsNullOrEmpty(info.Vendor))
                    {
                        m = Regex.Match(all, @"(OpenJDK|Oracle|Microsoft|Temurin|Zulu|Corretto|GraalVM|JetBrains|BellSoft)");
                        if (m.Success) info.Vendor = m.Groups[1].Value;
                    }
                    m = Regex.Match(all, @"sun\.arch\.data\.model\s*=\s*(\S+)");
                    if (m.Success) info.Arch = m.Groups[1].Value.Trim();
                    m = Regex.Match(all, @"java\.home\s*=\s*(.+)");
                    string homeExe = m.Success ? JavaDiscovery.Executable(m.Groups[1].Value.Trim()) : null;
                    info.Path = JavaDiscovery.Canonical(homeExe ?? javaPath);
                    info.Major = ParseMajor(info.Version);
                    if (string.IsNullOrEmpty(info.Arch))
                    {
                        m = Regex.Match(all, @"os\.arch\s*=\s*(\S+)");
                        if (m.Success) info.Arch = m.Groups[1].Value;
                    }
                    info.Is64Bit = info.Arch == "64" || info.Arch == "amd64" || info.Arch == "x86_64" || info.Arch == "aarch64" || info.Arch == "arm64";
                    if (info.Major <= 0) return null;
                    if (string.IsNullOrEmpty(info.Version)) return null;
                    info.ProbeStamp = RuntimeStamp(info.Path);
                    info.ProbedAt = DateTime.UtcNow;
                    return info;
                }
            }
            catch (Exception ex)
            {
                Log.Warn("检测 Java 失败：" + javaPath + " → " + ex.Message);
                return null;
            }
        }

        /// <summary>Checks whether a modular Java runtime contains a required module.</summary>
        public static bool? HasModule(string javaPath, int major, string moduleName)
        {
            if (string.IsNullOrWhiteSpace(moduleName)) return null;
            // The jar: provider is built into the Java 8 runtime; from Java 9 onward
            // it is supplied by the jdk.zipfs module and can be omitted by jlink.
            if (major > 0 && major < 9)
                return string.Equals(moduleName, "jdk.zipfs", StringComparison.Ordinal);
            javaPath = JavaDiscovery.Executable(javaPath);
            if (javaPath == null) return null;
            try
            {
                var psi = new ProcessStartInfo(javaPath, "--list-modules")
                {
                    UseShellExecute = false,
                    RedirectStandardError = true,
                    RedirectStandardOutput = true,
                    CreateNoWindow = true
                };
                using (var p = Process.Start(psi))
                {
                    var stdout = ReadOutput(p.StandardOutput.BaseStream);
                    var stderr = ReadOutput(p.StandardError.BaseStream);
                    if (!p.WaitForExit(6000)) { try { p.Kill(); } catch { } return null; }
                    if (!Task.WaitAll(new Task[] { stdout, stderr }, 1000) || p.ExitCode != 0) return null;
                    return ModuleListContains(DecodeOutput(stdout.Result), moduleName);
                }
            }
            catch (Exception ex)
            {
                Log.Warn("检查 Java 模块失败：" + moduleName + "；" + javaPath + " → " + ex.Message);
                return null;
            }
        }

        internal static bool ModuleListContains(string output, string moduleName)
        {
            if (string.IsNullOrWhiteSpace(output) || string.IsNullOrWhiteSpace(moduleName)) return false;
            return output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(line => line.Trim())
                .Any(line => string.Equals(line, moduleName, StringComparison.Ordinal)
                    || line.StartsWith(moduleName + "@", StringComparison.Ordinal));
        }

        private static async Task<byte[]> ReadOutput(Stream stream)
        {
            using (var output = new MemoryStream())
            {
                var buffer = new byte[4096];
                int count;
                while ((count = await stream.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false)) > 0)
                {
                    if (output.Length + count > 1024 * 1024) throw new InvalidDataException("Java 检测输出过大");
                    output.Write(buffer, 0, count);
                }
                return output.ToArray();
            }
        }

        private static string DecodeOutput(byte[] bytes)
        {
            try { return new UTF8Encoding(false, true).GetString(bytes); }
            catch (DecoderFallbackException) { return Encoding.Default.GetString(bytes); }
        }

        private static void Raise(string msg)
        {
            var h = ProbeMessage;
            if (h != null) { try { h(msg); } catch { } }
        }

        public static int ParseMajor(string version)
        {
            if (string.IsNullOrEmpty(version)) return 0;
            string v = version.Trim();
            if (v.StartsWith("1.", StringComparison.Ordinal))
            {
                string[] parts = v.Split('.');
                int minor;
                if (parts.Length > 1 && int.TryParse(parts[1], out minor)) return minor;
                return 8;
            }
            Match m = Regex.Match(v, @"^(\d+)");
            int major;
            if (m.Success && int.TryParse(m.Groups[1].Value, out major)) return major;
            return 0;
        }

        /// <summary>为某个版本挑选合适的 Java，找不到时返回 null。</summary>
        public static JavaInfo Pick(int requiredMajor)
        {
            // 复用最近一次检测结果，避免每次启动都全盘扫描
            List<JavaInfo> all = GetDetected();
            if (all.Count == 0) return null;

            // 手动指定的 Java 优先，即使它不是最优
            string manual = Config.Current.GetString("javaPath", "");
            if (!string.IsNullOrEmpty(manual))
            {
                foreach (JavaInfo info in all)
                    if (string.Equals(info.Path, manual, StringComparison.OrdinalIgnoreCase))
                        return info;
                JavaInfo probed = Probe(manual);
                if (probed != null)
                {
                    var merged = new List<JavaInfo>(all);
                    if (!merged.Any(j => string.Equals(j.Path, probed.Path, StringComparison.OrdinalIgnoreCase))) merged.Add(probed);
                    lock (Sync) { _cache = merged; }
                    return probed;
                }
            }

            JavaInfo best = null;
            int bestScore = int.MinValue;
            foreach (JavaInfo info in all)
            {
                int score;
                if (info.Major == requiredMajor) score = 1000 + (info.Is64Bit ? 10 : 0);
                else if (info.Major > requiredMajor)
                {
                    // 17 需要、21 可用，但 25 跑老版本可能因内部 API 变更失败，所以差距越大分越低
                    int delta = info.Major - requiredMajor;
                    score = 600 - delta * 30;
                }
                else score = 100 - (requiredMajor - info.Major) * 20;
                if (!info.Is64Bit && Environment.Is64BitOperatingSystem) score -= 30;
                if (score > bestScore) { bestScore = score; best = info; }
            }
            return best;
        }

        /// <summary>判断某个 Java 是否明显不适合该游戏版本（如用 Java 21+ 跑 1.16）。</summary>
        public static string CompatibilityWarning(JavaInfo info, int requiredMajor)
        {
            if (info == null) return null;
            if (info.Major < requiredMajor)
                return "该版本需要 Java " + requiredMajor + "+，当前 Java " + info.Major + " 可能无法运行";
            // 1.16 及更早的版本使用 Java 8 编译，Java 17+ 常因反射/内部类变更崩溃
            if (requiredMajor <= 8 && info.Major >= 17)
                return "该版本建议使用 Java 8，当前 Java " + info.Major + " 可能无法正常启动";
            if (info.Major - requiredMajor >= 4)
                return "该版本建议使用 Java " + requiredMajor + "，当前 Java " + info.Major + " 可能存在兼容性问题";
            return null;
        }

        /// <summary>按游戏版本挑选 Java（供 Forge 安装器使用）。</summary>
        public static string FindFor(string gameVersion, Job job)
        {
            JavaInfo info = Pick(VersionMeta.DefaultJavaMajor(gameVersion));
            return info == null ? null : info.Path;
        }

        /// <summary>检查 Java 是否能真正运行游戏（主版本是否达标）。</summary>
        public static bool IsSuitable(JavaInfo info, int requiredMajor)
        {
            return info != null && info.Major >= requiredMajor;
        }

        #region 自动下载

        public class DownloadResult
        {
            public string JavaPath;
            public string Home;
            public string Version;
        }

        /// <summary>从 Adoptium 下载 Temurin JDK 并解压到启动器 java 目录。</summary>
        public static DownloadResult Download(int major, Job job)
        {
            return Download(major, "temurin", job);
        }

        /// <summary>按发行版下载 Java：temurin / zulu / dragonwell。</summary>
        public static DownloadResult Download(int major, string vendor, Job job)
        {
            return Download(major, vendor, null, job);
        }

        public static DownloadResult Download(int major, string vendor, string installRoot, Job job)
        {
            vendor = (vendor ?? "temurin").Trim().ToLowerInvariant();
            if (vendor == "auto")
            {
                string cache = string.IsNullOrEmpty(installRoot)
                    ? Path.Combine(Pel.Store.StagingDir, "java") : Path.Combine(installRoot, ".cache");
                U.EnsureDir(cache);
                string verified;
                JavaAutoDownload.Package selected;
                using (job.ScopeProgress(0, 85)) verified = JavaAutoDownload.Fetch(major, cache, job, out selected);
                try { return InstallArchive(major, selected.Vendor, installRoot, verified, selected.Name, job); }
                finally { U.TryDelete(verified); }
            }
            if (vendor == "microsoft")
            {
                string cache = string.IsNullOrEmpty(installRoot)
                    ? Path.Combine(Pel.Store.StagingDir, "java") : Path.Combine(installRoot, ".cache");
                U.EnsureDir(cache);
                string verified;
                JavaAutoDownload.Package selected;
                using (job.ScopeProgress(0, 85)) verified = JavaAutoDownload.FetchMicrosoft(major, cache, job, out selected);
                try { return InstallArchive(major, selected.Vendor, installRoot, verified, selected.Name, job); }
                finally { U.TryDelete(verified); }
            }
            if (vendor != "temurin" && vendor != "zulu" && vendor != "dragonwell")
                throw new Exception("不支持的 Java 发行版：" + vendor);

            int source = 0;
            try { source = Math.Max(0, Math.Min(2, Pel.Store.LoadSettings().JavaSource)); } catch { }
            if (source == 2 && vendor != "temurin")
                throw new Exception("清华 Adoptium 镜像仅提供 Temurin；请切换到 Eclipse Temurin，或选择自动/仅官方源。");

            job.Phase = "查询 " + VendorLabel(vendor) + " Java " + major + " 下载地址";
            string mirrorError;
            JavaPackage package = ResolveSelectedPackage(vendor, major, source, job, out mirrorError);
            if (package == null || string.IsNullOrEmpty(package.Url))
                throw new Exception(VendorLabel(vendor) + " 没有返回 Java " + major + " 的下载信息");

            string archiveDir = string.IsNullOrEmpty(installRoot)
                ? System.IO.Path.Combine(Pel.Store.StagingDir, "java")
                : System.IO.Path.Combine(installRoot, ".cache");
            U.EnsureDir(archiveDir);
            string archive;
            using (job.ScopeProgress(0, 85))
            {
                job.SetTotals(1, package.Size > 0 ? package.Size : 0);
                job.Phase = "下载 " + VendorLabel(vendor) + " Java " + major + "（"
                    + (package.Size > 0 ? U.Bytes(package.Size) : "大小未知") + "）";
                try
                {
                    archive = DownloadSelectedArchive(package, archiveDir, job);
                }
                catch (Exception downloadError)
                {
                    if (job.CancellationToken.IsCancellationRequested) throw;
                    JavaPackage refreshed = null;
                    try
                    {
                        job.Phase = "下载源失败，正在重新查询 " + VendorLabel(vendor) + " Java " + major + " 地址";
                        // 自动模式下镜像文件下载失败时才回退官方二进制地址；
                        // “仅清华镜像”绝不回退到官方文件源。
                        if (source == 0 && vendor == "temurin" && package.IsMirror)
                            refreshed = ResolvePackage(vendor, major, job);
                        else
                            refreshed = ResolveSelectedPackage(vendor, major, source, job, out mirrorError);
                    }
                    catch (Exception refreshError)
                    {
                        Log.Warn("Java 下载失败后重新查询发行版也失败：" + refreshError.Message);
                    }
                    if (refreshed == null || string.IsNullOrWhiteSpace(refreshed.Url)
                        || string.Equals(refreshed.Url, package.Url, StringComparison.OrdinalIgnoreCase))
                    {
                        Log.Warn("Java 下载失败且重新查询后地址未变化：" + downloadError.Message);
                        throw;
                    }

                    package = refreshed;
                    job.BeginPhase("使用刷新后的下载地址重试 Java " + major, 1, package.Size > 0 ? package.Size : 0, true);
                    archive = DownloadSelectedArchive(package, archiveDir, job);
                }
            }

            try { return InstallArchive(major, vendor, installRoot, archive, package.ReleaseName, job); }
            finally { U.TryDelete(archive); }
        }

        private static string DownloadSelectedArchive(JavaPackage package, string dir, Job job)
        {
            if (!Uri.TryCreate(package.Url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps
                || uri.UserInfo.Length != 0 || !uri.IsDefaultPort || string.IsNullOrEmpty(uri.Host))
                throw new InvalidDataException("Java 下载地址无效");
            string archive = Path.Combine(dir, ".pel-java-" + Guid.NewGuid().ToString("N") + ".zip");
            try
            {
                string expected = PackageHash(package.Hash, true);
                if (package.Size > JavaAutoDownload.ArchiveLimit) throw new InvalidDataException("Java 安装包过大");
                FileTransfer.DownloadPinnedArchiveAsync(package.Url, archive, JavaAutoDownload.ArchiveLimit,
                    delta => { job.AddBytes(delta); job.Pump(); }, job.CancellationToken,
                    (path, ct) =>
                    {
                        if (package.Size > 0 && new FileInfo(path).Length != package.Size)
                            throw new InvalidDataException("Java 安装包与官方大小不符");
                        JavaAutoDownload.VerifyArchive(path, expected, ct);
                    }).GetAwaiter().GetResult();
                job.AddFile(0);
                return archive;
            }
            catch { U.TryDelete(archive); throw; }
        }

        private static DownloadResult InstallArchive(int major, string vendor, string installRoot, string archive, string releaseName, Job job)
        {
            job.CancellationToken.ThrowIfCancellationRequested();
            job.Phase = "解压 Java " + major;
            string baseDir = string.IsNullOrEmpty(installRoot) ? Paths.JavaCacheDir : installRoot;
            U.EnsureDir(baseDir);
            string home = Path.Combine(baseDir, vendor + "-" + major + "-" + Guid.NewGuid().ToString("N").Substring(0, 12));
            string tmp = home + ".tmp";
            if (Directory.Exists(tmp) || Directory.Exists(home)) throw new IOException("Java 安装目录已存在");
            Directory.CreateDirectory(tmp);
            try
            {
                ExtractJavaArchive(archive, tmp, job.CancellationToken);
                string root = tmp;
                if (!File.Exists(Path.Combine(root, "bin", "java.exe")))
                    root = Directory.GetDirectories(tmp).FirstOrDefault(d => File.Exists(Path.Combine(d, "bin", "java.exe")));
                if (root == null) throw new InvalidDataException("Java 解压后未找到 java.exe");
                job.CancellationToken.ThrowIfCancellationRequested();
                Directory.Move(root, home);
            }
            finally { try { if (Directory.Exists(tmp)) Directory.Delete(tmp, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
            string javaExe = Path.Combine(home, "bin", "java.exe");
            Log.Info("Java " + major + " (" + vendor + ") 已安装到 " + home);
            return new DownloadResult { JavaPath = javaExe, Home = home, Version = releaseName };
        }

        private static void ExtractJavaArchive(string archive, string tmp, System.Threading.CancellationToken token)
        {
            using var zip = ZipFile.OpenRead(archive);
            long remaining = 4L * 1024 * 1024 * 1024;
            if (zip.Entries.Count > 100000) throw new InvalidDataException("Java 安装包文件过多");
            var buffer = new byte[65536];
            var invalid = Path.GetInvalidFileNameChars();
            foreach (var entry in zip.Entries)
            {
                token.ThrowIfCancellationRequested();
                string name = entry.FullName.Replace('\\', '/');
                bool directory = name.EndsWith("/", StringComparison.Ordinal);
                string[] parts = (directory ? name.Substring(0, name.Length - 1) : name).Split('/');
                if (parts.Any(p => p.Length == 0 || p.EndsWith(".", StringComparison.Ordinal) || p.EndsWith(" ", StringComparison.Ordinal)
                    || p.IndexOfAny(invalid) >= 0 || Regex.IsMatch(p, @"^(?:con|prn|aux|nul|com[0-9¹²³]|lpt[0-9¹²³]) *(?:\.|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                    || entry.Length > remaining || (directory && entry.Length != 0))
                    throw new InvalidDataException("Java 安装包路径或大小无效");
                string target = Path.Combine(tmp, name);
                if (directory) { Directory.CreateDirectory(target); continue; }
                Directory.CreateDirectory(Path.GetDirectoryName(target));
                using var input = entry.Open();
                using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                int count;
                while ((count = input.Read(buffer, 0, buffer.Length)) > 0)
                {
                    token.ThrowIfCancellationRequested();
                    if (count > entry.Length - output.Position) throw new InvalidDataException("Java 文件超过声明大小");
                    output.Write(buffer, 0, count);
                }
                if (output.Position != entry.Length) throw new InvalidDataException("Java 文件不完整");
                remaining -= output.Position;
            }
        }

        private sealed class JavaPackage
        {
            public string Url = "";
            public string FileName = "";
            public long Size = -1;
            public string ReleaseName = "";
            public string Hash;
            public bool IsMirror;
        }

        private static string VendorLabel(string vendor)
        {
            if (vendor == "zulu") return "Azul Zulu";
            if (vendor == "dragonwell") return "Alibaba Dragonwell";
            if (vendor == "microsoft") return "Microsoft OpenJDK";
            return "Eclipse Temurin";
        }

        private static JavaPackage ResolvePackage(string vendor, int major, Job job)
        {
            if (vendor == "zulu") return ResolveZulu(major, job);
            if (vendor == "dragonwell") return ResolveDragonwell(major, job);
            return ResolveTemurin(major, job);
        }

        private static JavaPackage ResolveSelectedPackage(string vendor, int major, int source, Job job, out string mirrorError)
        {
            mirrorError = "";
            if (vendor == "temurin" && (source == 0 || source == 2))
            {
                JavaPackage mirrored = ResolveTunaTemurin(major, job, out mirrorError);
                if (mirrored != null) return mirrored;
                if (source == 2)
                    throw new Exception("清华 Adoptium 镜像暂不可用或尚未同步 Java " + major + "："
                        + (string.IsNullOrEmpty(mirrorError) ? "未找到对应的 Windows x64 安装包。" : mirrorError));
                Log.Warn("清华 Adoptium 镜像暂不可用，回退官方 Temurin 源：" + mirrorError);
            }
            return ResolvePackage(vendor, major, job);
        }

        /// <summary>清华 TUNA Adoptium 镜像：只使用官方元数据中指定且镜像目录确实存在的同名安装包。</summary>
        private static JavaPackage ResolveTunaTemurin(int major, Job job, out string error)
        {
            string listing = "https://mirrors.tuna.tsinghua.edu.cn/Adoptium/" + major + "/jdk/x64/windows/";
            error = "";
            try
            {
                job.Phase = "查询清华 Temurin Java " + major + " 镜像";
                // 用 Adoptium 正式 API 选定发行版本，再要求 TUNA 目录中存在完全同名文件；
                // 不自行拼装版本号或猜测镜像文件名。
                JavaPackage official = ResolveTemurin(major, job);
                if (official == null || string.IsNullOrWhiteSpace(official.FileName))
                {
                    error = "Adoptium 未返回可用的 Windows x64 安装包信息。";
                    return null;
                }
                string html = Downloader.GetString(listing, null, job);
                if (string.IsNullOrWhiteSpace(html))
                {
                    error = "镜像目录没有返回内容。";
                    return null;
                }
                MatchCollection links = Regex.Matches(html, @"href\s*=\s*[""'](?<href>[^""']+)[""']", RegexOptions.IgnoreCase);
                bool found = links.Cast<Match>().Any(m =>
                {
                    string href = m.Groups["href"].Value.Split('?')[0].TrimEnd('/');
                    string name = href.Substring(href.LastIndexOf('/') + 1);
                    try { name = Uri.UnescapeDataString(name); } catch { }
                    return string.Equals(name, official.FileName, StringComparison.OrdinalIgnoreCase);
                });
                if (!found)
                {
                    error = "镜像尚未同步官方当前版本 " + official.FileName + "。";
                    return null;
                }
                return new JavaPackage
                {
                    Url = listing + Uri.EscapeDataString(official.FileName),
                    FileName = official.FileName,
                    Hash = official.Hash,
                    Size = official.Size,
                    ReleaseName = official.ReleaseName + " (清华镜像)",
                    IsMirror = true,
                };
            }
            catch (Exception ex)
            {
                error = ex.GetBaseException().Message;
                Log.Warn("查询清华 Temurin Java " + major + " 镜像失败：" + error);
                return null;
            }
        }

        private static JavaPackage ResolveTemurin(int major, Job job)
        {
            string api = "https://api.adoptium.net/v3/assets/latest/" + major
                + "/hotspot?architecture=x64&image_type=jdk&os=windows&vendor=eclipse";
            var json = Json.AsArray(Json.Parse(Downloader.GetString(api, null, job)));
            if (json == null || json.Count == 0) return null;
            var first = Json.AsObject(json[0]);
            var binary = Json.Obj(first, "binary");
            var package = Json.Obj(binary, "package");
            string link = Json.Str(package, "link");
            if (!JavaAutoDownload.OfficialUrl(link, "github.com", "/adoptium/temurin" + major + "-binaries/releases/download/")
                && !JavaAutoDownload.OfficialUrl(link, "api.adoptium.net", "/v3/binary/"))
                throw new InvalidDataException("Temurin 下载地址不是官方来源");
            return new JavaPackage
            {
                Hash = PackageHash(Json.Str(package, "checksum"), true),
                Url = link,
                FileName = Json.Str(package, "name"),
                Size = Json.Long(package, "size", -1),
                ReleaseName = Json.Str(first, "release_name", "Temurin " + major),
            };
        }

        private static JavaPackage ResolveZulu(int major, Job job)
        {
            string api = "https://api.azul.com/metadata/v1/zulu/packages/?java_version=" + major
                + "&os=windows&arch=x64&archive_type=zip&java_package_type=jdk&latest=true&release_status=ga&availability_types=CA&certifications=tck";
            var json = Json.AsArray(Json.Parse(Downloader.GetString(api, null, job)));
            if (json == null) return null;
            foreach (object item in json)
            {
                var package = Json.AsObject(item);
                if (package == null) continue;
                string name = Json.Str(package, "name");
                string downloadUrl = Json.Str(package, "download_url");
                if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(downloadUrl)
                    || name.IndexOf("-fx-", StringComparison.OrdinalIgnoreCase) >= 0
                    || name.IndexOf("-crac-", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                if (!JavaAutoDownload.OfficialUrl(downloadUrl, "cdn.azul.com", "/zulu/bin/")
                    || new Uri(downloadUrl).AbsolutePath != "/zulu/bin/" + name) continue;
                string hash = Json.Str(package, "sha256_hash");
                if (string.IsNullOrEmpty(hash))
                {
                    if (!Guid.TryParse(Json.Str(package, "package_uuid"), out var id)) continue;
                    string detailUrl = "https://api.azul.com/metadata/v1/zulu/packages/" + id.ToString("D");
                    var detail = Json.AsObject(Json.Parse(Downloader.GetString(detailUrl, null, job)));
                    if (detail == null || Json.Str(detail, "download_url") != downloadUrl) continue;
                    hash = Json.Str(detail, "sha256_hash");
                }
                return new JavaPackage
                {
                    Hash = PackageHash(hash, true),
                    Url = downloadUrl,
                    FileName = name,
                    Size = Json.Long(package, "size", -1),
                    ReleaseName = name,
                };
            }
            return null;
        }

        private static JavaPackage ResolveDragonwell(int major, Job job)
        {
            string api = "https://api.github.com/repos/dragonwell-project/dragonwell" + major + "/releases/latest";
            var root = Json.AsObject(Json.Parse(Downloader.GetString(api, null, job)));
            if (root == null) return null;
            string releaseName = Json.Str(root, "name", "Dragonwell " + major);
            string tag = Json.Str(root, "tag_name");
            if (string.IsNullOrWhiteSpace(tag)) return null;
            string prefix = "/dragonwell-project/dragonwell" + major + "/releases/download/";
            var files = Json.Arr(root, "assets");
            foreach (object item in files)
            {
                var asset = Json.AsObject(item);
                if (asset == null) continue;
                string name = Json.Str(asset, "name");
                string downloadUrl = Json.Str(asset, "browser_download_url");
                if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(downloadUrl)
                    || name.IndexOf("windows", StringComparison.OrdinalIgnoreCase) < 0
                    || name.IndexOf("x64", StringComparison.OrdinalIgnoreCase) < 0
                    || !name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
                    || name.IndexOf("sbom", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                if (!JavaAutoDownload.OfficialUrl(downloadUrl, "github.com", prefix)
                    || Uri.UnescapeDataString(new Uri(downloadUrl).AbsolutePath) != prefix + tag + "/" + name) continue;
                string digest = Json.Str(asset, "digest");
                if (string.IsNullOrEmpty(digest))
                {
                    foreach (object candidate in files)
                    {
                        var sidecar = Json.AsObject(candidate);
                        if (sidecar == null) continue;
                        string suffix = Json.Str(sidecar, "name") == name + ".sha256" ? ".sha256"
                            : Json.Str(sidecar, "name") == name + ".sha256.txt" ? ".sha256.txt" : null;
                        if (suffix == null || Json.Str(sidecar, "browser_download_url") != downloadUrl + suffix
                            || Json.Long(sidecar, "size", -1) is < 64 or > 4096) continue;
                        digest = SidecarHash(Downloader.GetString(downloadUrl + suffix, null, job), name);
                        break;
                    }
                }
                return new JavaPackage
                {
                    Url = downloadUrl,
                    Hash = PackageHash(digest, true),
                    FileName = name,
                    Size = Json.Long(asset, "size", -1),
                    ReleaseName = releaseName,
                };
            }
            return null;
        }

        private static string SidecarHash(string text, string name)
        {
            if (string.IsNullOrWhiteSpace(text) || text.Length > 4096)
                throw new InvalidDataException("Java 摘要文件无效");
            var parts = text.Trim().Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 1 && (parts.Length != 2 || (parts[1] != name && parts[1] != "*" + name)))
                throw new InvalidDataException("Java 摘要文件名不匹配");
            return PackageHash(parts[0], true);
        }

        private static string PackageHash(string value, bool required)
        {
            if (!required && string.IsNullOrEmpty(value)) return null;
            if (value != null && value.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)) value = value.Substring(7);
            if (value == null || value.Length != 64 || !value.All(Uri.IsHexDigit))
                throw new InvalidDataException("Java 发行版 SHA-256 无效");
            return value;
        }

        #endregion
    }
}
