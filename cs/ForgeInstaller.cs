using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Pel
{
    /// <summary>执行 Forge / NeoForge 官方安装步骤，兼容旧版安装器。</summary>
    internal static class ForgeInstaller
    {
        /// <summary>确保 loader 已安装，返回可继承的本地版本 id</summary>
        public static async Task<string> EnsureAsync(string mc, string loader, string ver, Settings s, OsCtx ctx,
            Action<string, int, int> report = null, Action<InstallProgress> progressReport = null)
        {
            using var performance = Geode.Core.DownloadPerformance.Measure("stage.forge-ensure");
            var expect = mc + "-" + loader + "-" + ver;
            var vdir = Store.VersionDir(s, expect);
            if (IsMatchingProfile(Path.Combine(vdir, expect + ".json"), expect, mc))
                return expect;

            // 老版本 Forge 安装器（例如 1.8.9 的 11.15.1.1902）必须用 Java 8；
            // 新版本安装器则按版本要求选择。不要盲目使用最高版本 Java。
            int requiredJava = Geode.Core.VersionMeta.DefaultJavaMajor(mc);
            ReportProgress(progressReport, "检查 Forge 安装器所需 Java " + requiredJava, 0, 1);
            var java = Java.Detect(null, requiredJava, requiredJava <= 8 ? 8 : int.MaxValue);

            // PCL2 之所以看起来“不用自己装 Java 8”，是因为它会在需要时自动下载
            // 对应版本的 Java。这里也自动补一个安装器可用的 Java，避免老 Forge
            // 被 Java 25 的 jopt-simple 直接打崩。
            if (java.Major < requiredJava)
            {
                try
                {
                    Action<InstallProgress> javaProgress = progressReport == null ? null : new Action<InstallProgress>(p =>
                    {
                        if (p != null) p.Phase = "下载 Forge 安装器所需 Java " + requiredJava + " · " + p.Phase;
                        progressReport(p);
                    });
                    var downloadJob = new JavaProgressJob("下载 Forge 安装器所需 Java " + requiredJava, javaProgress);
                    using (Tasks.Token.Register(downloadJob.Cancel))
                    {
                        ReportProgress(progressReport, "下载 Forge 安装器所需 Java " + requiredJava, 0, 1);
                        var downloaded = Geode.Core.Java.Download(requiredJava, "auto", Geode.Core.Paths.JavaCacheDir, downloadJob);
                        Tasks.ThrowIfCancelled();
                        Geode.Core.Java.InvalidateCache();
                        java = new JavaInfo
                        {
                            Cmd = downloaded.JavaPath,
                            Version = downloaded.Version,
                            Major = requiredJava,
                        };
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    throw new InvalidOperationException(
                        loader + " " + mc + " 安装器需要 Java " + requiredJava + "+，自动下载 Java 失败：" +
                        ex.GetBaseException().Message + "。也可以手动在「Java 环境」里安装 Java " + requiredJava + " 后重试。", ex);
                }
            }
            if (string.IsNullOrEmpty(java.Cmd))
                throw new InvalidOperationException("没找到 Java，无法运行 " + loader + " 安装器");

            string fileName = loader + "-" + mc + "-" + ver + "-installer.jar";
            string cache = Path.Combine(Store.CacheDir, "installers", fileName);
            string work = CreateInstallerWorkDirectory("forge-instance");
            try
            {
                string jar = await Geode.Core.ForgeInstaller.StageInstallerAsync(cache, Path.Combine(work, fileName), async target =>
                {
                    ReportProgress(progressReport, "查询 " + loader + " 安装器地址", 0, 1);
                    var urls = await ForgeMeta.ResolveInstallerUrlsAsync(mc, loader, ver).ConfigureAwait(false);
                    Tasks.ThrowIfCancelled();
                    if (urls == null || urls.Length == 0)
                        throw new InvalidOperationException("没有找到 " + loader + " " + ver + " 的安装器下载地址");
                    long received = 0;
                    ReportProgress(progressReport, "下载 " + loader + " 安装器", 0, 1);
                    await Geode.Core.FileTransfer.DownloadAsync(urls, target, null, -1, n =>
                    {
                        long current = System.Threading.Interlocked.Add(ref received, n);
                        ReportProgress(progressReport, "下载 " + loader + " 安装器", 0, 0, current, 0);
                    }, Tasks.Token, null, verifyArtifact: Geode.Core.ForgeInstaller.VerifyInstaller).ConfigureAwait(false);
                }, Tasks.Token, true).ConfigureAwait(false);
                return await InstallSnapshotAsync(mc, loader, ver, s, report, progressReport, expect, vdir, java.Cmd, jar)
                    .ConfigureAwait(false);
            }
            finally { RemoveInstallerWorkDirectory(work); }
        }

        private static async Task<string> InstallSnapshotAsync(string mc, string loader, string ver, Settings s,
            Action<string, int, int> report, Action<InstallProgress> progressReport, string expect, string vdir,
            string javaCmd, string jar)
        {
            // Select a recipe before doing any work. Do not run a second installer
            // on top of a partially applied recipe after a cancellation or failure.
            if (ModernLoaderInstaller.Supports(jar, mc, loader, ver))
                return await ModernLoaderInstaller.InstallAsync(mc, jar, javaCmd, s, report, progressReport, loader)
                    .ConfigureAwait(false);

            // Forge 1.8.9 / 1.7.10 的旧安装器没有 --installClient，只有
            // --installServer / --extract。硬跑会直接抛 joptsimple 的
            // “installClient is not a recognized option”。这类安装包内部带
            // install_profile.json 和 universal jar，直接生成版本配置更稳。
            ReportProgress(progressReport, "检查 " + loader + " 安装器兼容性", 0, 1);
            if (loader == "forge" && HasLegacyEmbeddedProfile(jar))
            {
                Geode.Core.Log.Info("检测到旧版 Forge 安装器，使用内置 install_profile 安装");
                return InstallEmbeddedProfile(mc, ver, jar, s);
            }

            // Forge/NeoForge 安装器要求目标目录里有 launcher_profiles.json，否则直接报错退出
            var profiles = Path.Combine(Store.McDir, "launcher_profiles.json");
            if (!File.Exists(profiles))
                File.WriteAllText(profiles,
                    "{\"profiles\":{},\"settings\":{\"enableSnapshots\":false,\"enableAdvanced\":false},\"version\":3}",
                    new UTF8Encoding(false));

            var psi = new ProcessStartInfo(javaCmd,
                "-jar \"" + jar + "\" --installClient \"" + Store.McDir + "\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };

            InstallerProcess.Result result;
            string installWorkDir = CreateInstallerWorkDirectory("install");
            try
            {
                psi.WorkingDirectory = installWorkDir;
                ReportProgress(progressReport, "运行 " + loader + " 官方安装器（首次安装可能需要下载组件）", 0, 1);
                var outputClock = Stopwatch.StartNew();
                var outputGate = new object();
                bool outputReported = false;
                string lastOutput = "";
                result = await InstallerProcess.RunAsync(psi, Tasks.Token, TimeSpan.FromMinutes(10), line =>
                {
                    if (progressReport == null || string.IsNullOrWhiteSpace(line)) return;
                    string summary;
                    lock (outputGate)
                    {
                        summary = new string(line.Where(ch => !char.IsControl(ch)).ToArray()).Trim();
                        if (summary.Length == 0 || string.Equals(summary, lastOutput, StringComparison.Ordinal)) return;
                        lastOutput = summary;
                        if (outputReported && outputClock.ElapsedMilliseconds < 700) return;
                        outputReported = true;
                        outputClock.Restart();
                    }
                    if (summary.Length > 120) summary = summary.Substring(0, 120) + "…";
                    ReportProgress(progressReport, loader + " 安装器：" + summary, 0, 0);
                }).ConfigureAwait(false);
            }
            finally { RemoveInstallerWorkDirectory(installWorkDir); }
            ReportProgress(progressReport, "整理 " + loader + " 安装结果", 0, 1);
            if (!string.IsNullOrWhiteSpace(result.Output))
                Geode.Core.Log.Info("[" + loader + " 安装器] " + result.Output);
            if (result.ExitCode != 0)
            {
                string tail = string.Join(" | ", result.Output.Split('\n').Select(x => x.Trim())
                    .Where(x => x.Length > 0).Reverse().Take(8).Reverse());
                throw new InvalidOperationException(loader + " 安装器失败（退出码 " + result.ExitCode + "）：" + tail);
            }

            if (IsMatchingProfile(Path.Combine(vdir, expect + ".json"), expect, mc)) return expect;

            return FindInstallerProfile(s, mc, loader, ver);
        }

        private static void ReportProgress(Action<InstallProgress> report, string phase, int done, int total,
            long bytes = 0, long totalBytes = 0)
        {
            if (report == null) return;
            report(new InstallProgress
            {
                Phase = phase ?? "",
                Done = done,
                Total = total,
                Bytes = bytes,
                TotalBytes = totalBytes,
                OverallPercent = -1,
            });
        }

        internal static string FindInstallerProfile(Settings settings, string mc, string loader, string loaderVersion)
        {
            var matches = new List<string>();
            var mismatches = new List<string>();
            string suffix = loader + "-" + loaderVersion;
            string expected = mc + "-" + suffix;
            foreach (string dir in Store.VersionDirectories(settings))
            {
                string id = Path.GetFileName(dir);
                if (!string.Equals(id, suffix, StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(id, expected, StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(id, suffix + "-" + mc, StringComparison.OrdinalIgnoreCase)) continue;
                string json = Path.Combine(dir, id + ".json");
                if (IsMatchingProfile(json, id, mc)) matches.Add(id);
                else if (File.Exists(json)) mismatches.Add(id + ".json");
            }
            if (matches.Count == 1) return matches[0];
            if (matches.Count > 1)
                throw new IOException("找到多份匹配 " + expected + " 的加载器配置：" + string.Join("、", matches));
            if (mismatches.Count > 0)
                throw new IOException("加载器配置与 " + expected + " 不符：" + string.Join("、", mismatches)
                    + "。id 应与目录名一致，inheritsFrom 应为 " + mc + "。");
            // Some installers exit with code 0 even when a download or processor failed.
            throw new IOException("安装器已退出，但未生成 " + expected + " 的版本配置。请查看安装器日志后重试。");
        }

        private static bool IsMatchingProfile(string path, string id, string mc)
        {
            if (!File.Exists(path)) return false;
            string content = File.ReadAllText(path, Encoding.UTF8);
            Dictionary<string, object> meta;
            try { meta = Json.Obj(Json.Parse(content)); }
            catch (Exception ex) when (ex is ArgumentException || ex is InvalidOperationException || ex is FormatException)
            {
                throw new InvalidDataException("加载器配置 JSON 无效：" + Path.GetFileName(path), ex);
            }
            return string.Equals(Json.Str(Json.Pick(meta, "id")), id, StringComparison.OrdinalIgnoreCase)
                && string.Equals(Json.Str(Json.Pick(meta, "inheritsFrom")), mc, StringComparison.OrdinalIgnoreCase);
        }

        internal static bool HasLegacyEmbeddedProfile(string jar)
        {
            using (var zip = ZipFile.OpenRead(jar))
            {
                if (zip.GetEntry("version.json") != null) return false;
                var profile = ReadZipJson(zip, "install_profile.json");
                return Json.Obj(Json.Pick(profile, "versionInfo")) != null
                    && Json.Obj(Json.Pick(profile, "install")) != null;
            }
        }

        internal static string CreateInstallerWorkDirectory(string purpose)
        {
            string root = Path.Combine(Store.StagingDir, "installer-work");
            Geode.Core.U.EnsureDir(root);
            string workDir = Path.Combine(root, purpose + "-" + Guid.NewGuid().ToString("N"));
            Geode.Core.U.EnsureDir(workDir);
            return workDir;
        }

        internal static void RemoveInstallerWorkDirectory(string workDir)
        {
            if (string.IsNullOrEmpty(workDir)) return;
            try
            {
                // Even a short workspace can contain patch paths over MAX_PATH.
                // Only clean the per-run directory we created, never its parent.
                string parent = Path.GetFullPath(Path.Combine(Store.StagingDir, "installer-work"));
                string full = Path.GetFullPath(workDir);
                string name = Path.GetFileName(full);
                int suffix = name.LastIndexOf('-');
                if (!string.Equals(Path.GetDirectoryName(full), parent, StringComparison.OrdinalIgnoreCase) ||
                    suffix <= 0 || !Guid.TryParseExact(name.Substring(suffix + 1), "N", out _)) return;
                string io = Geode.Core.ModpackInstaller.ExtendedArchiveIoPath(full);
                if (Directory.Exists(io) && (File.GetAttributes(io) & FileAttributes.ReparsePoint) == 0)
                    Directory.Delete(io, true);
            }
            catch (Exception ex) { Geode.Core.Log.Warn("清理安装器临时目录失败：" + ex.Message); }
        }

        private static Dictionary<string, object> ReadZipJson(ZipArchive zip, string name)
        {
            var entry = zip.GetEntry(name);
            if (entry == null) return null;
            using (var stream = entry.Open())
            using (var reader = new StreamReader(stream))
                return Json.Obj(Json.Parse(reader.ReadToEnd()));
        }

        /// <summary>
        /// 旧版 Forge 安装包没有 headless client 参数，但 install_profile.json
        /// 内含完整的 versionInfo 和 universal jar，按 PCL2 的方式直接落盘。
        /// </summary>
        private static string InstallEmbeddedProfile(string mc, string ver, string jar, Settings s)
        {
            Tasks.ThrowIfCancelled();
            using (var zip = ZipFile.OpenRead(jar))
            {
                var profile = ReadZipJson(zip, "install_profile.json");
                if (profile == null) throw new InvalidOperationException("Forge 安装包缺少 install_profile.json");
                var versionInfo = Json.Obj(profile.ContainsKey("versionInfo") ? profile["versionInfo"] : null);
                if (versionInfo == null) versionInfo = ReadZipJson(zip, "version.json");
                if (versionInfo == null || !versionInfo.ContainsKey("libraries"))
                    throw new InvalidOperationException("Forge 安装包缺少可用的 versionInfo");

                // 使用与 EnsureAsync 的 expect 相同的 id，重试时可以直接复用。
                string id = Geode.Core.U.NormalizeVersionName(mc + "-forge-" + ver);
                versionInfo["id"] = id;
                if (!versionInfo.ContainsKey("inheritsFrom")) versionInfo["inheritsFrom"] = mc;

                bool restored = false;
                foreach (var item in Json.Arr(Json.Pick(versionInfo, "libraries")))
                {
                    var artifact = Json.Obj(Json.Pick(item, "downloads", "artifact"));
                    if (artifact == null || !string.IsNullOrWhiteSpace(Json.Str(Json.Pick(artifact, "url")))) continue;
                    string runtimeVersion = Geode.Core.LegacyForgeRuntime.Identify(
                        Json.Str(Json.Pick(item, "name")), Json.Str(Json.Pick(artifact, "path")));
                    if (runtimeVersion != mc + "-" + ver) continue;
                    Geode.Core.LegacyForgeRuntime.Restore(jar, runtimeVersion, Store.LibrariesDir(s),
                        Json.Str(Json.Pick(artifact, "sha1")), Json.Long(Json.Pick(artifact, "size")), Tasks.Token);
                    restored = true;
                    break;
                }

                var dir = Store.VersionDir(s, id);
                Directory.CreateDirectory(dir);
                File.WriteAllText(Path.Combine(dir, id + ".json"),
                    Json.Stringify(versionInfo), new UTF8Encoding(false));

                var install = Json.Obj(profile.ContainsKey("install") ? profile["install"] : null);
                string universal = Json.Str(install != null && install.ContainsKey("filePath") ? install["filePath"] : null);
                var entry = string.IsNullOrWhiteSpace(universal) ? null : zip.GetEntry(universal);
                if (entry != null && !restored)
                {
                    string coordinate = Json.Str(install != null && install.ContainsKey("path") ? install["path"] : null);
                    if (string.IsNullOrWhiteSpace(coordinate))
                    {
                        foreach (var raw in Json.Arr(versionInfo.ContainsKey("libraries") ? versionInfo["libraries"] : null))
                        {
                            var lib = Json.Obj(raw);
                            string name = Json.Str(lib != null && lib.ContainsKey("name") ? lib["name"] : null);
                            if (!string.IsNullOrEmpty(name) && name.StartsWith("net.minecraftforge:forge:", StringComparison.OrdinalIgnoreCase))
                            {
                                coordinate = name;
                                break;
                            }
                        }
                    }
                    if (!string.IsNullOrWhiteSpace(coordinate))
                    {
                        string dest = Path.Combine(Store.LibrariesDir(s), Store.LibraryPath(coordinate));
                        Directory.CreateDirectory(Path.GetDirectoryName(dest));
                        entry.ExtractToFile(dest, true);
                    }
                }

                Geode.Core.Log.Info("旧版 Forge 配置已生成：" + id);
                return id;
            }
        }
    }
}
