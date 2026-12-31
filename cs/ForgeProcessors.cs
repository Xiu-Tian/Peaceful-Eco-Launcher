using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace Geode.Core
{
    /// <summary>
    /// Forge / NeoForge 安装器的 processor 执行器。
    ///
    /// 客户端安装并不只是「解压 version.json」：还需要执行 install_profile.json 里的
    /// processors，把原版 jar 重命名（官方映射）后打上二进制补丁，生成 forge:client 构件。
    /// 缺少这一步，Forge 启动时会报 "Could not find net/minecraft/client/Minecraft.class"。
    /// </summary>
    public static class ForgeProcessors
    {
        private static readonly HashSet<string> ProcessorOutputFlags = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "--output", "--slim", "--extra", "--srg", "--to"
        };

        public class Result
        {
            public string VersionId;
            public int Executed;
            public int Skipped;
        }

        public static Result Run(string installerJar, string game, string loaderVer, bool neo, Job job, string repairVersionId = null,
            string damagedClient = null, string repairOutput = null)
            => RunWithPrefetchedLibraries(installerJar, game, loaderVer, neo, job, null, repairVersionId, damagedClient, repairOutput);

        internal static Result RunWithPrefetchedLibraries(string installerJar, string game, string loaderVer, bool neo, Job job,
            string prefetchedLibraries, string repairVersionId = null, string damagedClient = null, string repairOutput = null)
        {
            // Processors need these inputs until the last Java step has exited.
            // Persistent cache eviction can run in parallel with installation.
            string workDir = Pel.ForgeInstaller.CreateInstallerWorkDirectory("processors");
            try { return RunWithWorkDirectory(installerJar, game, loaderVer, neo, job, repairVersionId, damagedClient, repairOutput, workDir, prefetchedLibraries); }
            finally { Pel.ForgeInstaller.RemoveInstallerWorkDirectory(workDir); }
        }

        private static Result RunWithWorkDirectory(string installerJar, string game, string loaderVer, bool neo, Job job,
            string repairVersionId, string damagedClient, string repairOutput, string workDir, string prefetchedLibraries)
        {
            job.Phase = "解析安装配置";
            Dictionary<string, object> profile;
            using (var zip = ZipFile.OpenRead(installerJar))
            {
                profile = ReadEntry(zip, "install_profile.json");
            }
            if (profile == null) throw new Exception("安装包缺少 install_profile.json");

            string versionId = Json.Str(profile, "version");
            if (string.IsNullOrEmpty(versionId)) versionId = game + "-" + (neo ? "neoforge-" : "forge-") + loaderVer;
            versionId = U.NormalizeVersionName(versionId);

            // 1) 确认 version.json 已存在（由 ForgeInstaller 负责），并补齐安装器自带的库
            var result = new Result { VersionId = versionId };
            var data = ResolveData(profile, installerJar, game, versionId, job, repairVersionId, workDir, neo,
                prefetchedLibraries != null);
            if (damagedClient != null)
            {
                if (!data.TryGetValue("PATCHED", out var patched) ||
                    !string.Equals(Path.GetFullPath(patched), Path.GetFullPath(damagedClient), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("安装包与需要修复的客户端核心不匹配。");
                data["PATCHED"] = repairOutput;
            }
            var processors = Json.Arr(profile, "processors");
            if (processors.Count == 0)
            {
                Log.Info("该安装包没有需要执行的 processor（老版本结构）");
                return result;
            }

            var pending = new List<Tuple<int, Dictionary<string, object>>>();
            bool mappingsPrepared = false;

            // 3) 依次执行客户端相关的 processor
            string side = "client";
            for (int i = 0; i < processors.Count; i++)
            {
                var proc = Json.AsObject(processors[i]);
                if (proc == null) continue;
                job.Pump();

                var sides = Json.Arr(proc, "sides");
                if (sides.Count > 0)
                {
                    bool match = false;
                    foreach (object s in sides) if (string.Equals(Convert.ToString(s), side, StringComparison.OrdinalIgnoreCase)) match = true;
                    if (!match) { result.Skipped++; continue; }
                }

                // outputs 都已存在且校验通过 → 跳过
                if (OutputsValid(proc, data, job, damagedClient == null)) { result.Skipped++; continue; }
                pending.Add(Tuple.Create(i, proc));
            }
            if (pending.Count > 0)
            {
                // Do not guess Java 21 or start downloading installer libraries
                // before confirming the correct Java for this Minecraft version.
                string java;
                using (DownloadPerformance.Measure("forge.prepare-java")) java = PrepareJava(game, job);
                if (prefetchedLibraries == null)
                    EnsureProcessorLibraries(profile, pending.Select(entry => entry.Item2), neo, job, null);
                foreach (var entry in pending)
                {
                    job.Pump();
                    // An earlier processor can generate the output of a later one.
                    if (OutputsValid(entry.Item2, data)) { result.Skipped++; continue; }
                    if (!mappingsPrepared && prefetchedLibraries != null
                        && TryMaterializeMojangMappings(entry.Item2, data, game, prefetchedLibraries, job.CancellationToken))
                    {
                        mappingsPrepared = true;
                        result.Skipped++;
                        continue;
                    }
                    if (prefetchedLibraries != null)
                        EnsureProcessorLibraries(profile, new[] { entry.Item2 }, neo, job, prefetchedLibraries);
                    job.Phase = "执行安装步骤 " + (entry.Item1 + 1) + "/" + processors.Count;
                    try
                    {
                        ExecuteProcessor(entry.Item2, data, job, java, neo);
                    }
                    catch
                    {
                        // 失败时清掉这一步的半成品，避免重试时把损坏的输出当成有效产物继续用。
                        CleanOutputs(entry.Item2, data);
                        throw;
                    }
                    result.Executed++;
                    // 只有明确声明 outputs 的步骤才能可靠校验产物。MCP_DATA 这类步骤没有
                    // outputs 字段，产出通过 --output 写成目录（config/joined.tsrg 等），
                    // 拿文件校验去判它"没产出"会误报失败。
                    if (Json.Obj(entry.Item2, "outputs").Count > 0 && !OutputsValid(entry.Item2, data))
                        throw new IOException("安装步骤 " + (entry.Item1 + 1) + "/" + processors.Count
                            + " 执行完成但没有产出预期文件（可能上一步产物损坏或磁盘写入失败）");
                }
            }

            // 4) 核对关键产物
            VerifyPatchedJar(data);
            Log.Info("Forge 安装步骤完成：执行 " + result.Executed + " 个，跳过 " + result.Skipped + " 个");
            return result;
        }

        private static string PrepareJava(string game, Job job)
        {
            int major = VersionMeta.LoadChain(game)?.RequiredJavaMajor() ?? VersionMeta.DefaultJavaMajor(game);
            job.Phase = "检查 Forge 安装所需 Java " + major;
            var current = Pel.Java.Detect(null, major, major <= 8 ? 8 : int.MaxValue);
            if (!string.IsNullOrWhiteSpace(current.Cmd) && current.Major >= major) return current.Cmd;
            try
            {
                var installed = Java.Download(major, "auto", Paths.JavaCacheDir, job);
                Java.InvalidateCache();
                return installed.JavaPath;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                throw new IOException("Forge 安装需要 Java " + major + "，自动下载安装失败：" + ex.Message, ex);
            }
        }

        /// <summary>把 {KEY} 占位符与 [maven] 坐标解析成具体路径。</summary>
        private static Dictionary<string, string> ResolveData(Dictionary<string, object> profile,
            string installerJar, string game, string versionId, Job job, string repairVersionId, string workDir,
            bool neo, bool deferPlannedInputs)
        {
            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            string root = Paths.Root;
            string libraries = Paths.LibrariesDir;

            map["INSTALLER"] = installerJar;
            map["ROOT"] = root;
            var baseMeta = VersionMeta.LoadChain(game);
            string client = baseMeta == null ? Paths.VersionJar(game) : Paths.VersionJar(Launcher.ResolveJarId(baseMeta));
            if (!File.Exists(client) && !string.IsNullOrEmpty(repairVersionId))
            {
                // Imported packs can retain only their flattened profile and the copied vanilla JAR.
                var installed = VersionMeta.LoadChain(repairVersionId);
                if (installed != null) client = Paths.VersionJar(Launcher.ResolveJarId(installed));
            }
            map["MINECRAFT_JAR"] = client;
            map["SIDE"] = "client";
            map["VERSION"] = versionId;
            map["MINECRAFT_VERSION"] = game;
            map["LIBRARY_DIR"] = libraries;

            // 收集 profile.outputs 与处理器输出参数中的占位符。
            // Forge 1.20.1 的 MCP_DATA / DOWNLOAD_MOJMAPS 等步骤没有 outputs 字段，
            // 但会通过 --output 写出文件；把它们误当成 Maven 输入会产生无效 404。
            var outputs = new HashSet<string>(StringComparer.Ordinal);
            foreach (object item in Json.Arr(profile, "processors"))
            {
                var proc = Json.AsObject(item);
                if (proc == null) continue;
                foreach (KeyValuePair<string, object> kv in Json.Obj(proc, "outputs"))
                {
                    foreach (string placeholder in ExtractPlaceholders(kv.Key)) outputs.Add(placeholder);
                    foreach (string placeholder in ExtractPlaceholders(Convert.ToString(kv.Value))) outputs.Add(placeholder);
                }
                var args = Json.Arr(proc, "args");
                for (int i = 0; i + 1 < args.Count; i++)
                {
                    string flag = Convert.ToString(args[i]);
                    if (!ProcessorOutputFlags.Contains(flag)) continue;
                    foreach (string placeholder in ExtractPlaceholders(Convert.ToString(args[i + 1]))) outputs.Add(placeholder);
                }
            }

            var data = Json.Obj(profile, "data");
            var plannedInputs = deferPlannedInputs
                ? new HashSet<string>(ProcessorLibraries(profile, Json.Arr(profile, "processors").Select(Json.AsObject)
                    .Where(IsClientProcessor), neo).Select(file => file.RelPath), StringComparer.OrdinalIgnoreCase)
                : null;
            foreach (KeyValuePair<string, object> kv in data)
            {
                var entry = kv.Value as Dictionary<string, object>;
                if (entry == null) continue;
                string raw = Json.Str(entry, "client");
                if (raw == null) raw = Json.Str(entry, "server");
                if (raw == null) continue;
                bool isOutput = outputs.Contains(kv.Key) || kv.Key.EndsWith("_SHA", StringComparison.Ordinal);
                map[kv.Key] = ResolveValue(raw, installerJar, isOutput, job, workDir, plannedInputs, neo);
            }
            return map;
        }

        private static List<string> ExtractPlaceholders(string text)
        {
            var list = new List<string>();
            if (string.IsNullOrEmpty(text)) return list;
            int idx = 0;
            while (true)
            {
                int start = text.IndexOf('{', idx);
                if (start < 0) break;
                int end = text.IndexOf('}', start + 1);
                if (end < 0) break;
                list.Add(text.Substring(start + 1, end - start - 1));
                idx = end + 1;
            }
            return list;
        }

        /// <summary>解析单个值：字面量、[maven 坐标] 或 /data/ 内的安装包内文件。</summary>
        private static string ResolveValue(string raw, string installerJar, bool isOutput, Job job, string workDir,
            HashSet<string> plannedInputs, bool neo)
        {
            if (string.IsNullOrEmpty(raw)) return raw;
            raw = raw.Trim();

            // 带引号的字面量：'abc' 或 "abc"（多为 SHA1 值）
            if ((raw.StartsWith("'") && raw.EndsWith("'")) || (raw.StartsWith("\"") && raw.EndsWith("\"")))
                return raw.Substring(1, raw.Length - 2);

            // [group:artifact:version:classifier@ext]
            if (raw.StartsWith("[") && raw.EndsWith("]"))
            {
                string coord = raw.Substring(1, raw.Length - 2);
                var maven = MavenName.Parse(coord);
                string dest = Paths.LibraryPath(maven.Path);
                // 产物路径：直接返回，由 processor 自己写出来
                if (isOutput || plannedInputs?.Contains(maven.Path) == true) return dest;
                if (!ProcessorInputPresent(maven, dest)) EnsureArtifactDownloaded(maven, dest, job, neo);
                return dest;
            }

            // /data/xxx.lzma 之类的安装包内文件，需要先解出来
            if (raw.StartsWith("/data/", StringComparison.OrdinalIgnoreCase))
                return ExtractInstallerData(installerJar, raw.Substring(1), workDir);

            return raw;
        }

        private static string ExtractInstallerData(string installerJar, string entryName, string workDir)
        {
            // The work directory is unique per run. Key by full ZIP entry name
            // within that run so entries with the same basename cannot collide.
            using (var zip = ZipFile.OpenRead(U.IoPath(installerJar)))
            using (var sha = SHA256.Create())
            {
                string entryKey = BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(entryName))).Replace("-", "");
                var entry = zip.GetEntry(entryName);
                if (entry == null || entry.Length <= 0)
                    throw new InvalidDataException("安装包缺少有效的补丁数据：" + entryName);
                string target = Path.Combine(workDir, entryKey + "-" + Path.GetFileName(entryName));
                if (U.FileSize(target) == entry.Length) return target;
                U.EnsureParent(target);
                // A deep TEMP plus the entry digest can exceed MAX_PATH.
                // Use extended paths only for file I/O, not in Java arguments.
                string ioTarget = U.IoPath(target);
                string temporary = U.IoPath(Path.Combine(workDir, Guid.NewGuid().ToString("N") + ".tmp"));
                try
                {
                    entry.ExtractToFile(temporary);
                    if (U.FileSize(temporary) != entry.Length)
                        throw new InvalidDataException("安装包内文件提取不完整：" + entryName);
                    if (File.Exists(ioTarget)) File.Replace(temporary, ioTarget, null);
                    else File.Move(temporary, ioTarget);
                }
                finally { if (File.Exists(temporary)) File.Delete(temporary); }
                return target;
            }
        }

        private const string NeoMaven = "https://maven.neoforged.net/releases/";
        private const string ForgeMaven = "https://maven.minecraftforge.net/";
        private static bool NeoOwned(string relative) => relative.StartsWith("net/neoforged/", StringComparison.OrdinalIgnoreCase);
        private static bool IsNeoForm(string relative) => relative.StartsWith("net/neoforged/neoform/", StringComparison.OrdinalIgnoreCase);
        private static bool IsArchive(string relative) => relative.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
            || relative.EndsWith(".jar", StringComparison.OrdinalIgnoreCase);

        internal static string ProcessorArtifactOrigin(MavenName maven, bool neo)
        {
            string relative = maven.Path;
            if (!maven.IsComplete || relative.IndexOfAny(new[] { '\\', '?', '#', '%' }) >= 0 ||
                relative.Split('/').Any(part => part == "" || part == "." || part == ".."))
                throw new InvalidDataException("无效的处理器 Maven 坐标");
            return (NeoOwned(relative) || neo && relative.StartsWith("cpw/mods/", StringComparison.OrdinalIgnoreCase)
                ? NeoMaven : ForgeMaven) + relative;
        }

        internal static List<string> NeoProcessorRoutes(string relative, string sha1, int sourceMode)
        {
            string official = NeoMaven + relative;
            // Only accept mirror bytes when the installer or the official
            // Maven provided the digest; otherwise use the real origin.
            return sourceMode == 1 || !Pel.LaunchDependencies.HasDigest(sha1)
                ? new List<string> { official }
                : UrlMap.ForgeCandidates(official);
        }

        /// <summary>取 maven 仓库上的 .sha1 旁文件（拿不到就返回 null，不阻塞安装）。</summary>
        private static string FetchRemoteSha1(string url)
        {
            try
            {
                HttpApi.Response resp = HttpApi.GetWithTimeout(url + ".sha1", 4500);
                if (resp == null || !resp.Ok || string.IsNullOrEmpty(resp.Body)) return null;
                string text = resp.Body.Trim();
                int cut = text.IndexOfAny(new[] { ' ', '\t', '\r', '\n' });
                if (cut > 0) text = text.Substring(0, cut);
                if (text.Length != 40) return null;
                foreach (char c in text)
                    if (!Uri.IsHexDigit(c)) return null;
                return text.ToLowerInvariant();
            }
            catch { return null; }
        }

        /// <summary>
        /// 确认文件是真正能打开的 jar。镜像出错时会把 HTML 错误页存成 ".jar"，
        /// binarypatcher 随后就报 “Patch expected”（输入内容与期望不符）。
        /// </summary>
        internal static bool LooksLikeProcessorArchive(string path, string relative)
        {
            try
            {
                if (!File.Exists(U.IoPath(path)) || U.FileSize(path) < 4) return false;
                using (var zip = ZipFile.OpenRead(U.IoPath(path)))
                    return zip.Entries.Count > 0 && (!IsNeoForm(relative) || (zip.GetEntry("config.json")?.Length ?? 0) > 0);
            }
            catch { return false; }
        }
        private static bool LooksLikeJar(string path) => LooksLikeProcessorArchive(path, "");

        private static bool ProcessorInputPresent(MavenName maven, string path)
        {
            // NeoForm needs digest verification even when a prior run left a
            // non-empty file. Other archives still reject corrupt caches.
            if (IsNeoForm(maven.Path)) return false;
            return IsArchive(maven.Path) ? LooksLikeProcessorArchive(path, maven.Path) : U.FileSize(path) > 0;
        }

        /// <summary>
        /// 确保安装步骤需要的构件可用且内容正确。
        /// binarypatcher 会按官方 client jar 的校验和打补丁，输入文件只要被镜像改写或下载损坏，
        /// 就会以 “Patch expected” 退出码 1 失败——所以不能只看"文件存在"。
        /// </summary>
        private static void EnsureArtifactDownloaded(MavenName maven, string dest, Job job, bool neo)
        {
            using var transferGroup = DownloadPerformance.UseTransferGroup("forge-processor-dependencies");
            string url = ProcessorArtifactOrigin(maven, neo);
            string sha1 = FetchRemoteSha1(url);
            var file = new LibFile { Url = url, RelPath = maven.Path, Sha1 = sha1 };
            var routes = NeoOwned(maven.Path) ? NeoProcessorRoutes(maven.Path, sha1, Pel.Store.SourceMode())
                : Pel.Store.SourceMode() == 1 ? new List<string> { url } : UrlMap.ForgeCandidates(url);
            DownloadProcessorFromRoutes(file, dest, job, routes);
        }

        internal static void TryProcessorRoutes(IEnumerable<string> routes, string relative, Action<string> attempt)
        {
            var failures = new List<string>();
            Exception last = null;
            foreach (string route in routes)
            {
                try { attempt(route); return; }
                catch (Exception ex) when (!(ex is OperationCanceledException) && !FileTransfer.IsDiskFull(ex))
                {
                    last = ex;
                    var host = new Uri(route).Host;
                    failures.Add(host + "：" + U.Trim(ex.GetBaseException().Message, 160));
                    Log.Warn("处理器依赖下载或校验失败，将尝试下一来源：" + relative + " · " + host);
                }
            }
            throw new IOException("加载器安装依赖不可用：" + relative + "；" + string.Join("；", failures), last);
        }

        private static void DownloadProcessorFromRoutes(LibFile file, string dest, Job job, IEnumerable<string> routes)
        {
            TryProcessorRoutes(routes, file.RelPath, route =>
            {
                var ct = job?.CancellationToken ?? System.Threading.CancellationToken.None;
                ct.ThrowIfCancellationRequested();
                if (job != null) job.Phase = "下载安装依赖 " + Path.GetFileName(file.RelPath);
                FileTransfer.DownloadAsync(new[] { route }, dest, file.Sha1, file.Size, null, ct, null, verifyArtifact: (candidate, token) =>
                {
                    token.ThrowIfCancellationRequested();
                    if (!LooksLikeProcessorArchive(candidate, file.RelPath))
                        throw new InvalidDataException("下载内容不是有效的处理器归档（JAR / ZIP）");
                }).GetAwaiter().GetResult();
            });
        }

        private static string Expand(string text, Dictionary<string, string> map)
        {
            if (string.IsNullOrEmpty(text)) return text;
            foreach (KeyValuePair<string, string> kv in map)
            {
                if (string.IsNullOrEmpty(kv.Value)) continue;
                text = text.Replace("{" + kv.Key + "}", kv.Value);
            }
            return text;
        }

        private static bool OutputsValid(Dictionary<string, object> proc, Dictionary<string, string> data,
            Job job = null, bool reuse = false)
        {
            var outputs = Json.Obj(proc, "outputs");
            if (outputs.Count == 0) return false;
            foreach (KeyValuePair<string, object> kv in outputs)
            {
                string path = Expand(kv.Key, data);
                string sha = Expand(Convert.ToString(kv.Value), data).Trim('\'', '"');
                if (string.IsNullOrEmpty(path)) return false;
                // Only restore a complete single-output step, not a subset of a
                // multi-output step the installer would have to run again.
                bool restored = !File.Exists(path) && outputs.Count == 1 && reuse && job != null
                    && ProcessorWritesOnlyDeclaredFile(proc, data, path)
                    && Pel.StagedDownloadReuse.TryCopy(path, sha, -1, job.CancellationToken);
                if (!restored && !File.Exists(path)) return false;
                if (data.TryGetValue("PATCHED", out var patched)
                    && string.Equals(path, patched, StringComparison.OrdinalIgnoreCase) && !IsPatchedJarValid(path))
                {
                    if (restored) U.TryDelete(path);
                    return false;
                }
                if (!restored && !string.IsNullOrEmpty(sha) && !U.FileSha1Matches(path, sha)) return false;
                if (restored) DownloadPerformance.Count("forge.output-reused", U.FileSize(path));
            }
            return true;
        }

        private static bool ProcessorWritesOnlyDeclaredFile(Dictionary<string, object> proc,
            Dictionary<string, string> data, string expected)
        {
            var args = Json.Arr(proc, "args");
            for (int i = 0; i + 1 < args.Count; i++)
                if (ProcessorOutputFlags.Contains(Convert.ToString(args[i]))
                    && !string.Equals(Expand(Convert.ToString(args[i + 1]), data), expected, StringComparison.OrdinalIgnoreCase))
                    return false;
            return true;
        }

        internal static bool IsRawMojangMappingsTask(Dictionary<string, object> proc, string game)
        {
            // These recipes copy Mojang's file verbatim. The 1.17.1 installer's
            // mapping output was also checked against Mojang's client_mappings.
            // Leave transformed mappings (--sanitize etc.) and other tools to Java.
            string tool = Json.Str(proc, "jar");
            if (tool != "net.minecraftforge:installertools:1.4.1"
                && !(game == "1.17.1" && tool == "net.minecraftforge:installertools:1.2.7")) return false;
            if (Json.Obj(proc, "outputs").Count != 0) return false;
            // The same recipe is read by both Geode (List<object>) and PEL
            // (JavaScriptSerializer: object[]). Match the exact argument pairs in both.
            var args = Json.Get(proc, "args") as IList<object>;
            if (args == null || args.Count != 8) return false;
            var options = new Dictionary<string, string>(StringComparer.Ordinal);
            for (int i = 0; i < args.Count; i += 2)
            {
                string key = Convert.ToString(args[i]);
                if (options.ContainsKey(key)) return false;
                options.Add(key, Convert.ToString(args[i + 1]));
            }
            return options.TryGetValue("--task", out var task) && task == "DOWNLOAD_MOJMAPS"
                && options.TryGetValue("--version", out var version) && (version == "{MINECRAFT_VERSION}" || version == game)
                && options.TryGetValue("--side", out var side) && (side == "client" || side == "{SIDE}")
                && options.TryGetValue("--output", out var output) && output == "{MOJMAPS}";
        }

        private static bool PrepareMojangMappings(string game, string scratch, System.Threading.CancellationToken ct,
            out string path, out string sha, out long size)
        {
            path = null;
            var meta = VersionMeta.LoadChain(game);
            var mapping = Json.Obj(Json.Obj(meta?.Raw, "downloads"), "client_mappings");
            sha = Json.Str(mapping, "sha1");
            size = Json.Long(mapping, "size", -1);
            string url = Json.Str(mapping, "url");
            if (!Pel.LaunchDependencies.HasDigest(sha) || size <= 0 || size > 64L * 1024 * 1024
                || !Uri.TryCreate(url, UriKind.Absolute, out var uri)
                || uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || uri.UserInfo.Length != 0
                || (uri.Host != "piston-data.mojang.com" && uri.Host != "launcher.mojang.com")
                || uri.AbsolutePath != "/v1/objects/" + sha.ToLowerInvariant() + "/client.txt"
                || uri.Query.Length != 0 || uri.Fragment.Length != 0) return false;
            path = Path.Combine(scratch, "map.txt");
            using var group = DownloadPerformance.UseTransferGroup("forge-processor-dependencies");
            // 原来是「官方单流、单地址」：5.5 MB 的 client.txt 在 piston-data 上只有 ~160 KB/s，
            // 单流要 34 s，直接顶穿下面的 18 s/55 s 预取时限，于是 Java 处理器里又重下一遍。
            // 改成与库文件同一套候选顺序（自动模式下镜像在前）+ 分片下载。
            FileTransfer.DownloadAsync(UrlMap.VerifiedLibraryCandidates(url, sha), path, sha, size, null, ct)
                .GetAwaiter().GetResult();
            return FileTransfer.IsUsable(path, sha, size);
        }

        internal static void PrefetchMojangMappings(string installer, string game, string scratch, System.Threading.CancellationToken ct)
        {
            try
            {
                Dictionary<string, object> profile;
                using (var zip = ZipFile.OpenRead(installer)) profile = ReadEntry(zip, "install_profile.json");
                if (!Json.Arr(profile, "processors").Select(Json.AsObject).Any(proc => IsRawMojangMappingsTask(proc, game))) return;
                using var deadline = System.Threading.CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(TimeSpan.FromSeconds(55));
                // The vanilla branch writes the profile as soon as metadata arrives.
                while (!File.Exists(Paths.VersionJson(game)))
                    System.Threading.Tasks.Task.Delay(240, deadline.Token).GetAwaiter().GetResult();
                if (PrepareMojangMappings(game, scratch, deadline.Token, out _, out _, out _))
                    Log.Info("已提前校验 Mojang 客户端映射");
            }
            catch (Exception ex) when (!(ex is OperationCanceledException && ct.IsCancellationRequested))
            { Log.Info("Mojang 映射预取未完成，保留官方处理步骤：" + ex.GetType().Name); }
        }

        private static bool TryMaterializeMojangMappings(Dictionary<string, object> proc, Dictionary<string, string> data,
            string game, string scratch, System.Threading.CancellationToken ct)
        {
            if (!IsRawMojangMappingsTask(proc, game) || !data.TryGetValue("MOJMAPS", out string destination)
                || string.IsNullOrEmpty(destination) || !Path.IsPathRooted(destination) || File.Exists(destination)
                || !Path.GetFullPath(destination).StartsWith(Path.GetFullPath(Paths.LibrariesDir).TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))
                return false;
            string temporary = null;
            try
            {
                using var deadline = System.Threading.CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(TimeSpan.FromSeconds(18));
                if (!PrepareMojangMappings(game, scratch, deadline.Token, out var path, out var sha, out var size)) return false;
                using var parent = new ModpackContentPath.PinnedDirectory(Path.GetDirectoryName(destination), create: true);
                temporary = Path.Combine(Path.GetDirectoryName(destination), ".maps-" + Guid.NewGuid().ToString("N").Substring(0, 10));
                File.Copy(path, temporary);
                if (!FileTransfer.IsUsable(temporary, sha, size)) return false;
                ct.ThrowIfCancellationRequested();
                File.Move(temporary, destination);
                Log.Info("已使用提前校验的 Mojang 映射，跳过 Java 联网下载");
                return true;
            }
            catch (Exception ex) when (!(ex is OperationCanceledException && ct.IsCancellationRequested) && !FileTransfer.IsDiskFull(ex))
            { Log.Info("Mojang 映射改走官方处理步骤：" + ex.GetType().Name); return false; }
            finally { if (temporary != null) U.TryDelete(temporary); }
        }

        private static bool IsClientProcessor(Dictionary<string, object> proc) => proc != null &&
            (Json.Arr(proc, "sides").Count == 0 || Json.Arr(proc, "sides").Any(side =>
                string.Equals(Convert.ToString(side), "client", StringComparison.OrdinalIgnoreCase)));

        private static IEnumerable<string> ProcessorArchiveInputs(Dictionary<string, object> profile,
            Dictionary<string, object> proc)
        {
            var data = Json.Obj(profile, "data");
            var args = Json.Arr(proc, "args");
            for (int i = 0; i < args.Count; i++)
            {
                if (i > 0 && ProcessorOutputFlags.Contains(Convert.ToString(args[i - 1]))) continue;
                string raw = Convert.ToString(args[i]);
                if (raw.Length >= 3 && raw[0] == '{' && raw[raw.Length - 1] == '}')
                    raw = Json.Str(Json.Obj(data, raw.Substring(1, raw.Length - 2)), "client", "") ?? "";
                if (raw.Length < 3 || raw[0] != '[' || raw[raw.Length - 1] != ']') continue;
                yield return raw.Substring(1, raw.Length - 2);
            }
        }

        private static IEnumerable<LibFile> ProcessorLibraries(Dictionary<string, object> profile,
            IEnumerable<Dictionary<string, object>> processors, bool neo)
        {
            var required = new HashSet<string>(processors.SelectMany(proc =>
                Json.Arr(proc, "classpath").Select(Convert.ToString).Concat(new[] { Json.Str(proc, "jar") })),
                StringComparer.OrdinalIgnoreCase);
            var extra = new HashSet<string>(processors.SelectMany(proc => ProcessorArchiveInputs(profile, proc)),
                StringComparer.OrdinalIgnoreCase);
            foreach (object item in Json.Arr(profile, "libraries"))
            {
                var lib = Json.AsObject(item);
                if (lib == null) continue;
                string name = Json.Str(lib, "name");
                bool classpath = required.Remove(name);
                bool argument = extra.Remove(name);
                if (!classpath && !argument) continue;
                var maven = MavenName.Parse(name);
                if (!maven.IsComplete) continue;
                var artifact = Json.Obj(Json.Obj(lib, "downloads"), "artifact");
                string sha1 = Json.Str(artifact, "sha1");
                long size = Json.Long(artifact, "size", -1);
                string root = Json.Str(lib, "url", null);
                if (string.IsNullOrEmpty(root))
                    root = neo ? "https://maven.neoforged.net/releases/" : "https://maven.minecraftforge.net/";
                string url = Json.Str(artifact, "url");
                // Command-line archives must be explicitly declared and verified.
                // Generated or embedded inputs must not be fetched as Maven artifacts.
                if (!classpath && (!Pel.LaunchDependencies.HasDigest(sha1) || size <= 0
                    || string.IsNullOrWhiteSpace(url) || (maven.Extension != "zip" && maven.Extension != "jar")
                    || !string.Equals(Json.Str(artifact, "path", maven.Path), maven.Path, StringComparison.Ordinal))) continue;
                if (string.IsNullOrWhiteSpace(url)) url = root.TrimEnd('/') + "/" + maven.Path;
                yield return new LibFile { RelPath = maven.Path, Url = url, Sha1 = sha1, Size = size };
            }
        }

        private static string PrefetchPath(string root, LibFile file) => Path.Combine(root,
            file.Sha1.ToLowerInvariant() + Path.GetExtension(file.RelPath).ToLowerInvariant());

        /// <summary>
        /// 文件级并发：跟随设置里的“下载线程数”，但压在 8~32 之间。单个文件内部仍由
        /// FileTransfer 自己分片，所以这里放大不会把连接数乘以 64。
        /// </summary>
        private static int FileConcurrency(int floor)
        {
            int threads;
            try { threads = Pel.Store.LoadSettings().DownloadThreads; } catch { threads = floor; }
            return Math.Max(floor, Math.Min(32, threads));
        }

        internal static void PrefetchLibraries(string installer, string root, Job job, bool neo)
        {
            try
            {
                Dictionary<string, object> profile;
                using (var zip = ZipFile.OpenRead(installer))
                {
                    if (zip.GetEntry("version.json") == null) return;
                    profile = ReadEntry(zip, "install_profile.json");
                }
                if (profile == null) return;
                var processors = Json.Arr(profile, "processors").Select(Json.AsObject).Where(IsClientProcessor).ToArray();
                var firstUse = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < processors.Length; i++)
                    foreach (string jar in Json.Arr(processors[i], "classpath").Select(Convert.ToString)
                        .Concat(new[] { Json.Str(processors[i], "jar") }).Concat(ProcessorArchiveInputs(profile, processors[i])))
                    {
                        var coordinate = MavenName.Parse(jar);
                        if (coordinate.IsComplete && !firstUse.ContainsKey(coordinate.Path)) firstUse.Add(coordinate.Path, i);
                    }
                var files = ProcessorLibraries(profile, processors, neo)
                    .Where(file => Pel.LaunchDependencies.HasDigest(file.Sha1))
                    .OrderBy(file => firstUse.TryGetValue(file.RelPath, out int order) ? order : int.MaxValue)
                    .GroupBy(file => PrefetchPath(root, file), StringComparer.OrdinalIgnoreCase).Select(group => group.First()).ToList();
                if (files.Count == 0) return;
                job.BeginPhase("提前下载 Forge 安装依赖", files.Count, 0);
                int prepared = 0;
                Downloader.RunParallel(files, file =>
                {
                    try
                    {
                        DownloadProcessorScratch(file, root, job, true);
                        System.Threading.Interlocked.Increment(ref prepared);
                    }
                    catch (Exception ex) when (!(ex is OperationCanceledException) && !FileTransfer.IsDiskFull(ex))
                    { Log.Warn("提前下载 Forge 依赖未成功，安装时重新检查：" + file.RelPath + "（" + ex.GetType().Name + "）"); }
                    job.AddFile(0);
                }, FileConcurrency(8), job);
                Log.Info("Forge 安装依赖提前准备：" + prepared + "/" + files.Count);
            }
            catch (Exception ex) when (!(ex is OperationCanceledException) && !FileTransfer.IsDiskFull(ex))
            { Log.Warn("跳过 Forge 依赖预下载，回退到正常安装：" + ex.GetType().Name); }
        }

        /// <summary>下载 processor 自身需要的 jar（installertools / binarypatcher 等），并行进行。</summary>
        private static void EnsureProcessorLibraries(Dictionary<string, object> profile,
            IEnumerable<Dictionary<string, object>> processors, bool neo, Job job, string prefetchedLibraries)
        {
            var pending = new List<LibFile>();
            int existing = 0;
            foreach (LibFile file in ProcessorLibraries(profile, processors, neo))
            {
                string dest = Paths.LibraryPath(file.RelPath);
                if (LooksLikeProcessorArchive(dest, file.RelPath) && FileTransfer.IsUsable(dest, file.Sha1, file.Size)) { existing++; continue; }
                if (TryUsePrefetchedLibrary(file, dest, prefetchedLibraries, job)) { existing++; continue; }
                pending.Add(file);
            }
            Log.Info("安装依赖：已有 " + existing + " 个，需要下载 " + pending.Count + " 个");
            if (pending.Count == 0) return;

            job.Phase = "下载安装依赖";
            var throttle = new Throttle(150);
            Downloader.RunParallel(pending, delegate (LibFile file)
            {
                string dest = Paths.LibraryPath(file.RelPath);
                try
                {
                    if (prefetchedLibraries != null && Pel.LaunchDependencies.HasDigest(file.Sha1) && !File.Exists(U.IoPath(dest)))
                    {
                        try
                        {
                            // Share the destination gate with the optional
                            // prefetch, so only this processor's inputs are awaited.
                            DownloadProcessorScratch(file, prefetchedLibraries, job, false);
                        }
                        catch (Exception ex) when (!(ex is OperationCanceledException) && !FileTransfer.IsDiskFull(ex))
                        { Log.Warn("当前处理器依赖未能从预下载目录取得，按正常流程补齐：" + file.RelPath); }
                        if (TryUsePrefetchedLibrary(file, dest, prefetchedLibraries, job)) return;
                    }
                    DownloadProcessorLibrary(file, dest, job);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    throw new IOException("无法准备加载器处理器依赖：" + file.RelPath + "：" + ex.GetBaseException().Message, ex);
                }
                if (throttle.Check()) job.Phase = "下载安装依赖 " + Path.GetFileName(dest);
            }, FileConcurrency(6), job);
            Log.Info("安装依赖下载完成");
        }

        private static bool TryUsePrefetchedLibrary(LibFile file, string dest, string root, Job job)
        {
            if (root == null || !Pel.LaunchDependencies.HasDigest(file.Sha1) || File.Exists(U.IoPath(dest))) return false;
            string source = PrefetchPath(root, file);
            if (!LooksLikeProcessorArchive(source, file.RelPath) || !FileTransfer.IsUsable(source, file.Sha1, file.Size)) return false;
            job.Pump();
            U.EnsureParent(dest);
            // The installer scratch directory and game directory can be on different volumes.
            string copy = U.IoPath(Path.Combine(Path.GetDirectoryName(dest), ".pel-forge-" + Guid.NewGuid().ToString("N")));
            try
            {
                File.Copy(source, copy);
                job.CancellationToken.ThrowIfCancellationRequested();
                File.Move(copy, U.IoPath(dest));
            }
            finally { U.TryDelete(copy); }
            return true;
        }

        private static void DownloadProcessorScratch(LibFile file, string root, Job job, bool prefetch)
        {
            string scratch = PrefetchPath(root, file);
            if (!Pel.StagedDownloadReuse.TryCopyLibraryToScratch(Paths.LibraryPath(file.RelPath), scratch,
                file.Sha1, file.Size, job.CancellationToken))
                DownloadProcessorLibrary(file, scratch, job, prefetch);
        }

        private static void DownloadProcessorLibrary(LibFile file, string destination, Job job, bool prefetch = false)
        {
            using var group = DownloadPerformance.UseTransferGroup(prefetch && !file.RelPath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
                ? "forge-prefetch-dependencies" : "forge-processor-dependencies");
            if (NeoOwned(file.RelPath))
            {
                DownloadProcessorFromRoutes(file, destination, job, NeoProcessorRoutes(file.RelPath, file.Sha1, Pel.Store.SourceMode()));
                return;
            }
            FileTransfer.DownloadAsync(UrlMap.VerifiedLibraryCandidates(file.Url, file.Sha1), destination, file.Sha1, file.Size,
                null, job.CancellationToken, null, verifyArtifact: (candidate, ct) =>
                {
                    ct.ThrowIfCancellationRequested();
                    if (!LooksLikeJar(candidate) || !FileTransfer.IsUsable(candidate, file.Sha1, file.Size))
                        throw new InvalidDataException("处理器依赖不是有效 JAR 或与声明的校验值不一致");
                }).GetAwaiter().GetResult();
        }

        private static void ExecuteProcessor(Dictionary<string, object> proc, Dictionary<string, string> data,
            Job job, string java, bool neo)
        {
            string jarCoord = Json.Str(proc, "jar");
            var mainJar = MavenName.Parse(jarCoord);
            string mainJarPath = Paths.LibraryPath(mainJar.Path);
            // 主类优先从 jar 清单读取，读不到再按名称猜测
            string mainClass = ReadMainClass(mainJarPath) ?? GuessMainClass(mainJar.Artifact, mainJar.Group);

            var classpath = new List<string>();
            classpath.Add(mainJarPath);
            foreach (object cp in Json.Arr(proc, "classpath"))
            {
                var m = MavenName.Parse(Convert.ToString(cp));
                if (m.IsComplete) classpath.Add(Paths.LibraryPath(m.Path));
            }
            foreach (string jar in classpath)
            {
                if (!LooksLikeJar(jar)) throw new IOException("安装步骤需要的组件缺失或损坏：" + jar);
            }

            var args = new List<string>();
            args.Add("-cp");
            args.Add(string.Join(";", classpath));
            args.Add(mainClass);
            var processorArgs = Json.Arr(proc, "args");
            for (int i = 0; i < processorArgs.Count; i++)
            {
                string value = Expand(Convert.ToString(processorArgs[i]), data);
                if (value == null) continue;
                bool output = i > 0 && ProcessorOutputFlags.Contains(Convert.ToString(processorArgs[i - 1]));
                args.Add(ResolveProcessorArgument(value, job, output, neo));
            }

            // 输出目录可能不存在，先建好，否则 processor 会直接失败
            foreach (KeyValuePair<string, object> kv in Json.Obj(proc, "outputs"))
            {
                string outPath = Expand(kv.Key, data);
                if (!string.IsNullOrEmpty(outPath))
                {
                    try { U.EnsureParent(outPath); } catch { }
                }
            }
            for (int i = 0; i + 1 < processorArgs.Count; i++)
            {
                if (!ProcessorOutputFlags.Contains(Convert.ToString(processorArgs[i]))) continue;
                string outPath = Expand(Convert.ToString(processorArgs[i + 1]), data);
                if (string.IsNullOrEmpty(outPath)) continue;
                try
                {
                    if (outPath.EndsWith("/", StringComparison.Ordinal) || outPath.EndsWith("\\", StringComparison.Ordinal))
                        Directory.CreateDirectory(outPath);
                    else
                        U.EnsureParent(outPath);
                }
                catch { }
            }

            Launch(java, args, job, mainClass);
        }

        private static string ResolveProcessorArgument(string value, Job job, bool output, bool neo)
        {
            // Processor 参数除了 {DATA} 占位符，也可以直接写 [maven 坐标]。
            // Forge 的 MCP_DATA 就用这种形式引用 mcp_config ZIP。
            if (!value.StartsWith("[", StringComparison.Ordinal) ||
                !value.EndsWith("]", StringComparison.Ordinal)) return value;

            var maven = MavenName.Parse(value.Substring(1, value.Length - 2));
            if (!maven.IsComplete) throw new InvalidDataException("无效的 Forge 安装依赖：" + value);
            string path = Paths.LibraryPath(maven.Path);
            if (output) return path;
            if (!ProcessorInputPresent(maven, path))
                EnsureArtifactDownloaded(maven, path, job, neo);
            return path;
        }

        /// <summary>删除某个 processor 的输出文件，供失败重试前清理半成品。</summary>
        private static void CleanOutputs(Dictionary<string, object> proc, Dictionary<string, string> data)
        {
            var paths = new List<string>();
            foreach (KeyValuePair<string, object> kv in Json.Obj(proc, "outputs"))
            {
                string path = Expand(kv.Key, data);
                if (!string.IsNullOrEmpty(path)) paths.Add(path);
            }
            var args = Json.Arr(proc, "args");
            for (int i = 0; i + 1 < args.Count; i++)
            {
                if (!ProcessorOutputFlags.Contains(Convert.ToString(args[i]))) continue;
                string path = Expand(Convert.ToString(args[i + 1]), data);
                if (!string.IsNullOrEmpty(path) && !path.EndsWith("/", StringComparison.Ordinal)
                    && !path.EndsWith("\\", StringComparison.Ordinal)) paths.Add(path);
            }
            foreach (string path in paths)
            {
                try { if (File.Exists(path)) File.Delete(path); } catch { }
            }
        }

        /// <summary>
        /// 读取某个 java 可执行文件的版本行（结果缓存），用于把"Java 版本不对"这类原因
        /// 直接写进失败信息，而不是只给一个路径让人自己猜。
        /// </summary>
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> JavaVersionCache =
            new System.Collections.Concurrent.ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        private static string DescribeJava(string java)
        {
            if (string.IsNullOrWhiteSpace(java)) return "未知";
            string cached;
            if (JavaVersionCache.TryGetValue(java, out cached)) return cached;
            string text = "版本未知";
            try
            {
                var psi = new ProcessStartInfo(java, "-version")
                {
                    UseShellExecute = false,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                    WorkingDirectory = Paths.Root
                };
                using (var p = Process.Start(psi))
                {
                    string err = p.StandardError.ReadToEnd();
                    p.WaitForExit(5000);
                    string first = (err ?? "").Split('\n').Select(line => line.Trim())
                        .FirstOrDefault(line => line.Length > 0);
                    if (!string.IsNullOrEmpty(first)) text = first;
                }
            }
            catch { }
            if (text.Length > 120) text = text.Substring(0, 120);
            JavaVersionCache[java] = text;
            return text;
        }

        private static void Launch(string java, List<string> args, Job job, string label)
        {
            using var timing = DownloadPerformance.Measure("forge.processor-java");
            var psi = new ProcessStartInfo(java, U.JoinArgs(args))
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                WorkingDirectory = Paths.Root,
                StandardOutputEncoding = System.Text.Encoding.UTF8,
                StandardErrorEncoding = System.Text.Encoding.UTF8
            };
            long javaStarted = DownloadPerformance.Now;
            using (var p = Process.Start(psi))
            {
                // 留最后几行输出，失败时直接写进错误信息；否则界面只有"退出码 1，请查看日志"，
                // 用户与支持都无法判断是 Java 版本、缺库还是输入产物损坏。
                var tail = new System.Collections.Generic.Queue<string>();
                int stdoutLines = 0, firstOutput = 0;
                Action<string> remember = line =>
                {
                    if (string.IsNullOrWhiteSpace(line)) return;
                    if (System.Threading.Interlocked.CompareExchange(ref firstOutput, 1, 0) == 0)
                        DownloadPerformance.End("forge.processor-first-output", javaStarted);
                    string trimmed = line.Length > 200 ? line.Substring(0, 200) : line;
                    lock (tail)
                    {
                        if (tail.Count >= 10) tail.Dequeue();
                        tail.Enqueue(trimmed);
                    }
                };
                p.OutputDataReceived += delegate (object s, DataReceivedEventArgs e)
                {
                    if (e.Data == null) return;
                    remember(e.Data);
                    // Split/rename tools can emit tens of thousands of classes.
                    // Keep startup context and the error tail without synchronous
                    // per-class writes contending with the rest of the install.
                    if (++stdoutLines <= 32) Log.Info("[" + label + "] " + e.Data);
                };
                p.ErrorDataReceived += delegate (object s, DataReceivedEventArgs e)
                { if (e.Data != null) { Log.Warn("[" + label + "] " + e.Data); remember(e.Data); } };
                p.BeginOutputReadLine();
                p.BeginErrorReadLine();
                DateTime start = DateTime.UtcNow;
                try
                {
                    while (!p.WaitForExit(500))
                    {
                        job.Pump();
                        if ((DateTime.UtcNow - start).TotalMinutes > 20)
                            throw new Exception("安装步骤超时：" + label + "（java=" + java + "，" + DescribeJava(java) + "）");
                    }
                    p.WaitForExit(); // Drain redirected output before building the error.
                }
                catch
                {
                    // A cancelled or timed-out Java step must stop before staging cleanup.
                    try { if (!p.HasExited) { p.Kill(); p.WaitForExit(5000); } } catch { }
                    throw;
                }
                if (p.ExitCode != 0)
                {
                    string detail = tail.Count == 0 ? "" : "：" + string.Join(" | ", tail.ToArray());
                    throw new Exception("安装步骤失败（" + label + "，退出码 " + p.ExitCode
                        + "，java=" + java + "，" + DescribeJava(java) + "）" + detail);
                }
                if (stdoutLines > 32) Log.Info("[" + label + "] 已省略 " + (stdoutLines - 32) + " 行重复安装输出");
            }
        }

        /// <summary>从 jar 的 MANIFEST.MF 里读取 Main-Class。</summary>
        private static string ReadMainClass(string jarPath)
        {
            try
            {
                if (!File.Exists(jarPath)) return null;
                using (var zip = ZipFile.OpenRead(jarPath))
                {
                    var entry = zip.GetEntry("META-INF/MANIFEST.MF");
                    if (entry == null) return null;
                    using (Stream s = entry.Open())
                    using (var reader = new StreamReader(s))
                    {
                        string line;
                        while ((line = reader.ReadLine()) != null)
                        {
                            if (line.StartsWith("Main-Class:", StringComparison.OrdinalIgnoreCase))
                                return line.Substring("Main-Class:".Length).Trim();
                        }
                    }
                }
            }
            catch { }
            return null;
        }

        private static string GuessMainClass(string artifact, string group)
        {
            string a = (artifact ?? "").ToLowerInvariant();
            if (a.Contains("installertools")) return "net.minecraftforge.installertools.ConsoleTool";
            if (a.Contains("binarypatcher")) return "net.minecraftforge.binarypatcher.ConsoleTool";
            if (a.Contains("jarsplitter")) return "net.minecraftforge.jarcompatibilitychecker.JarSplitter";
            if (a.Contains("autorenamingtool")) return "net.minecraftforge.fart.Main";
            if (a.Contains("unsafe")) return "net.minecraftforge.unsafe.UnsafeWrapper";
            if (a.Contains("srgutils")) return "net.minecraftforge.srgutils.Main";
            // NeoForge 用同名工具
            if (a.Contains("fart")) return "net.neoforged.fart.Main";
            if (a.Contains("installertools")) return "net.neoforged.installertools.ConsoleTool";
            return "net.minecraftforge.installertools.ConsoleTool";
        }

        internal static bool IsPatchedJarValid(string path)
        {
            if (string.IsNullOrEmpty(path) || U.FileSize(path) <= 22) return false;
            try
            {
                using (var zip = ZipFile.OpenRead(U.IoPath(path)))
                    return zip.Entries.Any(entry => entry.Length > 0 && entry.FullName.EndsWith(".class", StringComparison.Ordinal));
            }
            catch (IOException) { return false; }
            catch (InvalidDataException) { return false; }
        }

        private static void VerifyPatchedJar(Dictionary<string, string> data)
        {
            if (!data.TryGetValue("PATCHED", out var patched) || !IsPatchedJarValid(patched))
                throw new InvalidDataException("安装未生成有效的 Forge 客户端核心（" + patched + "），请重试安装。");
            Log.Info("已生成 Forge 客户端核心：" + U.Bytes(U.FileSize(patched)));
        }

        private static Dictionary<string, object> ReadEntry(ZipArchive zip, string name)
        {
            var e = zip.GetEntry(name);
            if (e == null) return null;
            using (Stream s = e.Open())
            using (var r = new StreamReader(s))
                return Json.AsObject(Json.Parse(r.ReadToEnd()));
        }
    }
}
