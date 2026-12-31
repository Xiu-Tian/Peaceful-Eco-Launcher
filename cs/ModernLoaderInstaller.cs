using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Pel
{
    // Modern installers describe both the downloads and the local processors.
    // Execute that plan without delegating hidden HTTP requests to a Java installer.
    internal static class ModernLoaderInstaller
    {
        private static bool ClientProcessor(object item)
        {
            var sides = Json.Arr(Json.Pick(item, "sides"));
            return sides.Length == 0 || sides.Any(x => Json.Str(x) == "client");
        }

        internal static bool Supports(string jar, string mc, string loader, string ver)
        {
            using (var zip = ZipFile.OpenRead(jar))
            {
                if (zip.GetEntry("version.json") == null) return false;
                if (loader == "neoforge") return true;
                if (loader != "forge" || zip.GetEntry("install_profile.json") == null) return false;
                var profile = Read(zip, "install_profile.json");
                var version = Read(zip, "version.json");
                if (Json.Long(Json.Pick(profile, "spec")) != 1 ||
                    Json.Str(Json.Pick(version, "mainClass")) != "cpw.mods.bootstraplauncher.BootstrapLauncher") return false;

                // Only the standard client patch recipe is handled here. Other
                // installers may transform mappings or need additional inputs.
                var processors = Json.Arr(Json.Pick(profile, "processors")).Where(ClientProcessor).Select(Json.Obj).ToArray();
                if (processors.Length != 6 || processors.Any(p => p == null) ||
                    !Geode.Core.ForgeProcessors.IsRawMojangMappingsTask(processors[1], mc)) return false;
                string Tool(int index) => Json.Str(Json.Pick(processors[index], "jar"), "");
                bool rename = Tool(4).StartsWith("net.minecraftforge:ForgeAutoRenamingTool:", StringComparison.Ordinal)
                    || (mc == "1.17.1" && Tool(4) == "net.minecraftforge.lex:vignette:0.2.0.16");
                if (Tool(0) != Tool(1) || Tool(2) != Tool(1) || !rename ||
                    !Json.Arr(Json.Pick(processors[0], "args")).Contains("MCP_DATA") ||
                    !Json.Arr(Json.Pick(processors[2], "args")).Contains("MERGE_MAPPING") ||
                    !Tool(3).StartsWith("net.minecraftforge:jarsplitter:", StringComparison.Ordinal) ||
                    !Tool(5).StartsWith("net.minecraftforge:binarypatcher:", StringComparison.Ordinal))
                    return false;
                string expected = mc + "-forge-" + ver;
                if (Json.Str(Json.Pick(profile, "minecraft")) != mc || Json.Str(Json.Pick(version, "inheritsFrom")) != mc ||
                    Json.Str(Json.Pick(profile, "version")) != expected || Json.Str(Json.Pick(version, "id")) != expected)
                    throw new InvalidDataException("Forge 安装包与所选版本不匹配：" + expected);
                if (Json.Str(Json.Pick(profile, "data", "PATCHED", "client")) != "[net.minecraftforge:forge:" + mc + "-" + ver + ":client]")
                    return false;
                // Only route precisely identified remote files through mirrors.
                // Processor outputs are local, not extra Maven downloads.
                var inputs = Json.Arr(Json.Pick(profile, "libraries"));
                var available = new HashSet<string>(inputs.Select(lib => Json.Str(Json.Pick(lib, "name"))), StringComparer.Ordinal);
                if (processors.Any(p => !available.Contains(Json.Str(Json.Pick(p, "jar"))) ||
                    Json.Arr(Json.Pick(p, "classpath")).Any(cp => !available.Contains(Json.Str(cp))))) return false;
                var dependencies = inputs.Concat(Json.Arr(Json.Pick(version, "libraries")));
                return dependencies.All(lib => LaunchDependencies.HasDigest(Json.Str(Json.Pick(lib, "downloads", "artifact", "sha1")))
                    && Uri.TryCreate(Json.Str(Json.Pick(lib, "downloads", "artifact", "url")), UriKind.Absolute, out var uri)
                    && uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort && uri.UserInfo.Length == 0
                    && (uri.Host == "maven.minecraftforge.net" || uri.Host == "libraries.minecraft.net"));
            }
        }

        private static Dictionary<string, object> Read(ZipArchive zip, string name)
        {
            var entry = zip.GetEntry(name);
            if (entry == null || entry.Length == 0 || entry.Length > 16L * 1024 * 1024) throw new IOException("安装包缺少有效的 " + name);
            using (var reader = new StreamReader(entry.Open()))
                return Json.Obj(Json.Parse(reader.ReadToEnd())) ?? throw new InvalidDataException("安装配置无效：" + name);
        }

        private static string Library(Settings s, string coordinate)
        {
            var m = Geode.Core.MavenName.Parse(coordinate);
            if (!m.IsComplete) throw new IOException("无效的安装组件坐标：" + coordinate);
            string root = Path.GetFullPath(Store.LibrariesDir(s)) + Path.DirectorySeparatorChar;
            string dest = Path.GetFullPath(Path.Combine(root, m.Path.Replace('/', Path.DirectorySeparatorChar)));
            if (!dest.StartsWith(root, StringComparison.OrdinalIgnoreCase)) throw new IOException("安装组件路径越界");
            return dest;
        }

        internal static async Task<string> InstallAsync(string mc, string installer, string java, Settings s,
            Action<string, int, int> report, Action<InstallProgress> progressReport, string loader)
        {
            using var performance = Geode.Core.DownloadPerformance.Measure("stage.modern-loader-install");
            var ct = Tasks.Token;
            var baseVersion = await McVersion.ResolveAsync(mc).ConfigureAwait(false);
            Dictionary<string, object> profile, version;
            using (var zip = ZipFile.OpenRead(installer))
            { profile = Read(zip, "install_profile.json"); version = Read(zip, "version.json"); }
            string id = Json.Str(Json.Pick(version, "id"));
            string display = loader == "forge" ? "Forge" : "NeoForge";
            if (loader == "forge")
            {
                // Only remember module names, never a new download URL or path.
                // The launch/repair plan still verifies any missing files itself.
                string release = id.Replace("-forge-", "-");
                version["pelForgeBootstrapModules"] = Json.Arr(Json.Pick(profile, "libraries"))
                    .Select(x => Json.Str(Json.Pick(x, "name"), ""))
                    .Where(name => name.StartsWith("net.minecraftforge:", StringComparison.Ordinal) &&
                        (name.EndsWith(":" + release, StringComparison.Ordinal) ||
                         name == "net.minecraftforge:forge:" + release + ":universal")).ToArray();
            }
            Geode.Core.Log.Info("使用 PEL 下载器和官方安装步骤：" + id);
            string dir = VersionLifecycle.CheckedDirectory(s, id);
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, ".installing"), System.Diagnostics.Process.GetCurrentProcess().Id.ToString());
            string staging = Path.Combine(Store.StagingDir, "loader-work", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(staging);
            try
            {
                // Processor recipes reference exact coordinates, not the merged runtime
                // set. Retain them separately while using the runtime rule/path resolver
                // for version libraries (including explicit artifact.path).
                var inputs = Json.Arr(Json.Pick(profile, "libraries")).Where(x => Json.Obj(x) != null)
                    .Select(lib => new { Metadata = lib, Dest = Library(s, Json.Str(Json.Pick(lib, "name"))), Runtime = (LaunchLibrary)null });
                var runtime = McVersion.RuntimeLibraries(version, OsCtx.Current(), null)
                    .Select(lib => LaunchLibrary.FromMetadata(lib, Store.LibrariesDir(s))).Where(lib => lib != null)
                    .Select(lib => new { Metadata = (object)null, Dest = lib.Path, Runtime = lib });
                var libraries = inputs.Concat(runtime).GroupBy(lib => lib.Dest, StringComparer.OrdinalIgnoreCase)
                    .Select(g => g.First()).ToArray();
                int completed = 0;
                long received = 0;
                var progressGate = new object();
                var clock = System.Diagnostics.Stopwatch.StartNew();
                void Update(string phase, int done, int total, double percent)
                {
                    if (progressReport != null)
                        progressReport(new InstallProgress { Phase = phase, Done = done, Total = total,
                            Bytes = received, OverallPercent = percent });
                    else report?.Invoke(phase, done, total);
                }
                // Report real network bytes (including transfer retry rollbacks).
                // Cache hits still advance the file count, not the byte count.
                Action<long> TrackBytes(Action publish) => delta =>
                {
                    lock (progressGate)
                    {
                        received += delta;
                        if (clock.ElapsedMilliseconds < 180) return;
                        clock.Restart();
                        publish();
                    }
                };
                void DependencyProgress() => Update("准备 " + display + " 安装依赖", completed, libraries.Length,
                    65.0 * completed / Math.Max(1, libraries.Length));
                var dependencyBytes = TrackBytes(DependencyProgress);
                DependencyProgress();
                // 原先硬性封顶 12 路，设置里的“下载线程数”（默认 64）根本传不进来，而这一阶段
                // 正好是 Forge/NeoForge 库最密集的下载（实测这段只有 ~71 KB/s）。放到 32 路：
                // 单个文件仍由 FileTransfer 分片，这里只放大文件级并发。
                var sem = new System.Threading.SemaphoreSlim(Math.Min(32, Math.Max(4, s.DownloadThreads)));
                try
                {
                    await Task.WhenAll(libraries.Select(async lib =>
                    {
                        await sem.WaitAsync(ct).ConfigureAwait(false);
                        try
                        {
                            string dest = lib.Dest;
                            var art = Json.Obj(Json.Pick(lib.Metadata, "downloads", "artifact"));
                            string url = lib.Runtime != null ? lib.Runtime.Url : Json.Str(Json.Pick(art, "url"));
                            string sha = lib.Runtime != null ? lib.Runtime.Sha1 : Json.Str(Json.Pick(art, "sha1"));
                            long size = lib.Runtime != null ? lib.Runtime.Size : Json.Long(Json.Pick(art, "size"));
                            // Embedded libraries and processor outputs have no remote URL.
                            if (string.IsNullOrEmpty(url))
                            {
                                string relative = lib.Runtime != null ? lib.Runtime.Relative.Replace('\\', '/') :
                                    Geode.Core.MavenName.Parse(Json.Str(Json.Pick(lib.Metadata, "name"))).Path;
                                using (var zip = ZipFile.OpenRead(installer))
                                {
                                    var embedded = zip.GetEntry("maven/" + relative);
                                    if (embedded != null && !Geode.Core.FileTransfer.IsUsable(dest, sha, size))
                                    {
                                        InstallationRollback.TrackDownload(dest);
                                        Geode.Core.U.EnsureParent(dest);
                                        using (var input = embedded.Open()) using (var output = File.Create(Geode.Core.U.IoPath(dest))) input.CopyTo(output);
                                    }
                                }
                            }
                            else await Geode.Core.FileTransfer.DownloadAsync(Net.LibraryDownloadCandidates(url, sha, s.Source),
                                dest, sha, size, dependencyBytes, ct).ConfigureAwait(false);
                            lock (progressGate) { completed++; DependencyProgress(); }
                        }
                        finally { sem.Release(); }
                    })).ConfigureAwait(false);
                }
                finally { sem.Dispose(); }

                var map = new Dictionary<string, string>
                {
                    {"ROOT", Store.McDir}, {"INSTALLER", installer}, {"SIDE", "client"},
                    {"MINECRAFT_JAR", Store.ClientJar(s, baseVersion.ClientFrom)}, {"MINECRAFT_VERSION", mc},
                    {"LIBRARY_DIR", Store.LibrariesDir(s)}
                };
                foreach (var pair in Json.Obj(Json.Pick(profile, "data")) ?? new Dictionary<string, object>())
                {
                    string raw = Json.Str(Json.Pick(pair.Value, "client"));
                    if (string.IsNullOrEmpty(raw)) continue;
                    if (raw.StartsWith("/"))
                    {
                        string target = Path.Combine(staging, Path.GetFileName(raw));
                        using (var zip = ZipFile.OpenRead(installer))
                        {
                            var entry = zip.GetEntry(raw.TrimStart('/'));
                            if (entry == null) throw new IOException("安装包缺少输入：" + raw);
                            using (var input = entry.Open()) using (var output = File.Create(target)) input.CopyTo(output);
                        }
                        map[pair.Key] = target;
                    }
                    else map[pair.Key] = Expand(raw.Trim('\''), map, s);
                }
                var processors = Json.Arr(Json.Pick(profile, "processors")).Where(ClientProcessor).ToArray();
                void StepProgress(string phase, int done) => Update(phase, done, processors.Length,
                    65 + 35.0 * done / Math.Max(1, processors.Length));
                int step = 0;
                foreach (var item in processors)
                {
                    ct.ThrowIfCancellationRequested();
                    var proc = Json.Obj(item);
                    var args = Json.Arr(Json.Pick(proc, "args")).Select(x => Expand(Json.Str(x), map, s)).ToArray();
                    int taskIndex = Array.IndexOf(args, "--task");
                    string task = taskIndex >= 0 && taskIndex + 1 < args.Length ? args[taskIndex + 1] : Json.Str(Json.Pick(proc, "jar"));
                    string label = task == "DOWNLOAD_MOJMAPS" ? "下载官方映射"
                        : task == "MCP_DATA" ? "提取版本映射"
                        : task == "MERGE_MAPPING" ? "合并版本映射"
                        : task == "PROCESS_MINECRAFT_JAR" || task.Contains("binarypatcher") ? "生成补丁客户端"
                        : task.Contains("jarsplitter") ? "拆分游戏核心"
                        : task.Contains("AutoRenamingTool") || task.Contains(":vignette:") ? "转换游戏核心名称" : "处理客户端文件";
                    string phase = "安装步骤 " + (++step) + "/" + processors.Length + "：" + label;
                    StepProgress(phase, step - 1);
                    Geode.Core.Log.Info("执行加载器步骤：" + task);
                    if (task == "DOWNLOAD_MOJMAPS")
                    {
                        int index = Array.IndexOf(args, "--output");
                        if (index < 0 || index + 1 >= args.Length) throw new IOException("映射下载步骤缺少输出路径");
                        var mapping = Json.Obj(Json.Pick(baseVersion.Data, "downloads", "client_mappings"));
                        if (mapping == null || (loader == "forge" && !LaunchDependencies.HasDigest(Json.Str(Json.Pick(mapping, "sha1")))))
                            throw new IOException("版本元数据缺少客户端映射地址或校验值");
                        await Net.DownloadAsync(Json.Str(Json.Pick(mapping, "url")), args[index + 1],
                            Json.Long(Json.Pick(mapping, "size")), Json.Str(Json.Pick(mapping, "sha1")),
                            TrackBytes(() => StepProgress(phase, step - 1)), ct).ConfigureAwait(false);
                        StepProgress(phase + "（完成）", step);
                        continue;
                    }
                    var cp = new[] { Json.Str(Json.Pick(proc, "jar")) }.Concat(Json.Arr(Json.Pick(proc, "classpath")).Select(x => Json.Str(x)))
                        .Distinct().Select(x => Library(s, x)).ToArray();
                    foreach (string file in cp) if (!File.Exists(Geode.Core.U.IoPath(file))) throw new IOException("安装步骤缺少组件：" + file);
                    string main;
                    using (var zip = ZipFile.OpenRead(Geode.Core.U.IoPath(cp[0])))
                    using (var reader = new StreamReader(zip.GetEntry("META-INF/MANIFEST.MF").Open()))
                        main = reader.ReadToEnd().Split('\n').First(x => x.StartsWith("Main-Class:")).Substring(11).Trim();
                    foreach (var output in Json.Obj(Json.Pick(proc, "outputs")) ?? new Dictionary<string, object>())
                    {
                        string file = Expand(output.Key, map, s);
                        InstallationRollback.TrackDownload(file);
                        Directory.CreateDirectory(Path.GetDirectoryName(file));
                    }
                    foreach (var value in map.Values)
                        if (Path.IsPathRooted(value) && value.StartsWith(Store.LibrariesDir(s), StringComparison.OrdinalIgnoreCase))
                        { InstallationRollback.TrackDownload(value); Directory.CreateDirectory(Path.GetDirectoryName(value)); }
                    var start = new System.Diagnostics.ProcessStartInfo(java,
                        string.Join(" ", new[] { "-cp", string.Join(";", cp), main }.Concat(args).Select(Quote)))
                    { WorkingDirectory = Store.McDir, UseShellExecute = false, CreateNoWindow = true,
                        RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8 };
                    var result = await InstallerProcess.RunAsync(start, ct, TimeSpan.FromMinutes(5)).ConfigureAwait(false);
                    Geode.Core.Log.Info("[安装步骤 " + task + "] " + result.Output);
                    if (result.ExitCode != 0) throw new IOException("安装步骤 " + task + " 失败：" + result.Output);
                    foreach (var output in Json.Obj(Json.Pick(proc, "outputs")) ?? new Dictionary<string, object>())
                    {
                        string file = Expand(output.Key, map, s), sha = Expand(Json.Str(output.Value), map, s).Trim('\'');
                        if (!Geode.Core.FileTransfer.IsUsable(file, sha, 0)) throw new IOException("安装产物校验失败：" + file);
                    }
                    StepProgress(phase + "（完成）", step);
                }
                foreach (string generated in new[] { "PATCHED", "MC_PATCHED", "MC_SRG" })
                    if (map.TryGetValue(generated, out var artifact)
                        && !Geode.Core.FileTransfer.IsUsable(artifact, null, -1))
                        throw new IOException("客户端核心未生成或内容损坏：" + generated);
                if (loader == "forge" && (!map.TryGetValue("PATCHED", out var patched) ||
                    !Geode.Core.ForgeProcessors.IsPatchedJarValid(patched)))
                    throw new InvalidDataException("未生成有效的 Forge 客户端核心，请重试安装。");
                ct.ThrowIfCancellationRequested();
                File.WriteAllText(Path.Combine(dir, id + ".json"), Json.Stringify(version), new UTF8Encoding(false));
                File.Delete(Path.Combine(dir, ".installing"));
                return id;
            }
            finally { try { Directory.Delete(staging, true); } catch { } }
        }

        private static string Expand(string raw, Dictionary<string, string> map, Settings s)
        {
            foreach (var value in map) raw = raw.Replace("{" + value.Key + "}", value.Value);
            return raw.StartsWith("[") && raw.EndsWith("]") ? Library(s, raw.Substring(1, raw.Length - 2)) : raw;
        }

        private static string Quote(string arg)
        {
            var result = new StringBuilder("\""); int slashes = 0;
            foreach (char c in arg)
            {
                if (c == '\\') { slashes++; continue; }
                result.Append('\\', c == '"' ? slashes * 2 + 1 : slashes); result.Append(c); slashes = 0;
            }
            return result.Append('\\', slashes * 2).Append('"').ToString();
        }
    }
}
