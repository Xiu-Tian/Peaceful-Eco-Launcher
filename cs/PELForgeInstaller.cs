using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Geode.Core
{
    /// <summary>
    /// Forge / NeoForge 安装：直接从官方安装器 jar 里取出内嵌的 version.json，
    /// 在安装工作区写入加载器配置，下载库并运行客户端 processors。
    /// 若内嵌元数据缺失（很老的版本），回退到执行官方安装器。
    /// </summary>
    public static class ForgeInstaller
    {
        public static string Install(LoaderChoice choice, Job job, bool neo)
        {
            return Install(choice, job, neo, null);
        }

        // Used only for staged modpack installs. Until it returns, this
        // branch may read the installer and fill its private work directory,
        // but must not modify the Minecraft workspace.
        internal static string Install(LoaderChoice choice, Job job, bool neo, Action<Job, PackBaseReadiness> awaitBase)
        {
            using var performance = DownloadPerformance.Measure("stage.pel-forge-install");
            string game = choice.GameVersion;
            string loaderVer = choice.LoaderVersion;
            if (string.IsNullOrEmpty(loaderVer))
            {
                List<LoaderVersion> versions = Loaders.FetchVersions(choice.Kind, game, job);
                if (versions.Count == 0) throw new Exception("没有找到 " + game + " 可用的 " + (neo ? "NeoForge" : "Forge") + " 版本");
                loaderVer = versions[0].Version;
            }

            string work = Pel.ForgeInstaller.CreateInstallerWorkDirectory("forge");
            try
            {
                string installer = GetInstaller(game, loaderVer, neo, job, work, out var legacy, out var embeddedLegacy);
                if (awaitBase != null)
                {
                    string prefetched = Path.Combine(work, "p"); // Leave headroom for download lock/temp names on Windows.
                    Log.Info((neo ? "NeoForge" : "Forge") + " 安装器已提前准备：" + game + " / " + loaderVer);
                    if (embeddedLegacy)
                        return InstallFromCache(game, loaderVer, neo, job, installer, legacy, true, null, awaitBase);
                    // Keep the private installer and scratch directory alive
                    // until both the installer and its optional prefetch exit.
                    var prefetchJob = new ActionJob("预下载加载器依赖", null, true);
                    using var stopPrefetch = job.CancellationToken.Register(prefetchJob.Cancel);
                    var prefetch = Task.Run(() => ForgeProcessors.PrefetchLibraries(installer, prefetched, prefetchJob, neo));
                    var mappings = Task.Run(() => ForgeProcessors.PrefetchMojangMappings(installer, game, prefetched, prefetchJob.CancellationToken));
                    try
                    {
                        return InstallFromCache(game, loaderVer, neo, job, installer, legacy, false, prefetched, awaitBase);
                    }
                    finally
                    {
                        prefetchJob.Cancel();
                        try { Task.WhenAll(prefetch, mappings).GetAwaiter().GetResult(); }
                        catch (OperationCanceledException) { }
                        catch (Exception ex) { Log.Warn("加载器后台预下载结束：" + ex.GetType().Name); }
                    }
                }
                return InstallFromCache(game, loaderVer, neo, job, installer, legacy, embeddedLegacy);
            }
            finally { Pel.ForgeInstaller.RemoveInstallerWorkDirectory(work); }
        }

        internal static string FindDamagedClient(string game, string loaderVersion, bool neo) =>
            FindClientToRepair(game, loaderVersion, neo, null);

        internal enum NeoForgeRuntimeResult { NotApplicable, Present, Repaired }

        private const string MavenVersionPart = @"\A[0-9][a-zA-Z0-9.+_-]{0,63}\z";

        internal static string FindNeoForgeRuntimeVersion(IEnumerable<string> gameArguments)
        {
            var args = gameArguments.ToArray();
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] != "--fml.neoForgeVersion") continue;
                if (i + 1 >= args.Length ||
                    !System.Text.RegularExpressions.Regex.IsMatch(args[i + 1] ?? "", MavenVersionPart))
                    throw new InvalidDataException("NeoForge 运行组件版本参数无效");
                return args[i + 1];
            }
            return null;
        }

        private static string NeoForgeUniversalCoordinate(string version) => "net.neoforged:neoforge:" + version + ":universal";

        private static bool NeoForgeRuntimePresent(string version, string libraries)
        {
            string relative = MavenName.Parse(NeoForgeUniversalCoordinate(version)).Path;
            return HasNeoForgeModManifest(Pel.LaunchLibrary.ResolvePath(libraries, relative));
        }

        internal static bool NeedsNeoForgeRuntime(IEnumerable<string> gameArguments, string libraries)
        {
            string version = FindNeoForgeRuntimeVersion(gameArguments);
            return version != null && !NeoForgeRuntimePresent(version, libraries);
        }

        internal static Pel.LaunchLibrary ReadNeoForgeUniversal(string installer, string version, string libraries)
        {
            string coordinate = NeoForgeUniversalCoordinate(version);
            Dictionary<string, object> profile;
            using (var zip = ZipFile.OpenRead(installer)) profile = ReadJsonEntry(zip, "install_profile.json");
            var row = Json.Arr(profile, "libraries").Select(Json.AsObject)
                .FirstOrDefault(lib => lib != null && Json.Str(lib, "name") == coordinate);
            if (row == null) return null;
            var artifact = Pel.LaunchLibrary.FromMetadata(row, libraries);
            string relative = MavenName.Parse(coordinate).Path;
            if (artifact == null || artifact.Relative != relative || !Pel.LaunchDependencies.HasDigest(artifact.Sha1)
                || artifact.Size <= 0 || artifact.Url != "https://maven.neoforged.net/releases/" + relative)
                throw new InvalidDataException("NeoForge 安装清单未提供可验证的运行组件：" + coordinate);
            return artifact;
        }

        private static bool HasNeoForgeModManifest(string file)
        {
            try
            {
                using (var stream = new FileStream(U.IoPath(file), FileMode.Open, FileAccess.Read, FileShare.Read))
                using (var zip = new ZipArchive(stream, ZipArchiveMode.Read))
                {
                    var entry = zip.GetEntry("META-INF/neoforge.mods.toml") ?? zip.GetEntry("META-INF/mods.toml");
                    if (entry == null || entry.Length <= 0 || entry.Length > 256 * 1024) return false;
                    using (var reader = new StreamReader(entry.Open()))
                        return System.Text.RegularExpressions.Regex.IsMatch(reader.ReadToEnd(), "^\\s*modId\\s*=\\s*[\"']neoforge[\"']",
                            System.Text.RegularExpressions.RegexOptions.Multiline);
                }
            }
            catch (IOException) { return false; }
            catch (InvalidDataException) { return false; }
        }

        private static NeoForgeRuntimeResult CompleteNeoForgeUniversal(string installer, string version, string libraries, Job job)
        {
            var artifact = ReadNeoForgeUniversal(installer, version, libraries);
            // FML locates this mod directly in libraries. It is not a processor input
            // or a classpath library: do not add it to version.json's classpath.
            if (artifact == null)
            {
                if (NeoForgeRuntimePresent(version, libraries)) return NeoForgeRuntimeResult.Present;
                throw new InvalidDataException("NeoForge 安装清单未声明所需的 universal 运行组件：" + NeoForgeUniversalCoordinate(version));
            }
            job.Phase = "补齐 NeoForge 运行组件";
            if (!Pel.LaunchDependencies.CanRepair(artifact, libraries))
                throw new InvalidDataException("NeoForge 运行组件不能安全写入：" + artifact.Coordinate);
            long transferred = FileTransfer.DownloadAsync(Pel.Net.LibraryDownloadCandidates(artifact.Url, artifact.Sha1, Pel.Store.SourceMode()),
                artifact.Path, artifact.Sha1, artifact.Size, null, job.CancellationToken).GetAwaiter().GetResult();
            if (!HasNeoForgeModManifest(artifact.Path))
                throw new InvalidDataException("NeoForge 运行组件缺少模组清单：" + artifact.Coordinate);
            return transferred > 0 ? NeoForgeRuntimeResult.Repaired : NeoForgeRuntimeResult.Present;
        }

        internal static NeoForgeRuntimeResult EnsureNeoForgeRuntime(Pel.LaunchCommand cmd, string libraries, string loader, CancellationToken ct, Action repairing)
        {
            if (!string.Equals(loader, "neoforge", StringComparison.OrdinalIgnoreCase)) return NeoForgeRuntimeResult.NotApplicable;
            var args = cmd.Args.Skip(cmd.MainClassIndex + 1).ToArray();
            string version = FindNeoForgeRuntimeVersion(args);
            if (version == null) return NeoForgeRuntimeResult.NotApplicable; // Older NeoForge layout.
            if (NeoForgeRuntimePresent(version, libraries)) return NeoForgeRuntimeResult.Present;
            int mcIndex = Array.IndexOf(args, "--fml.mcVersion") + 1;
            string game = mcIndex > 0 && mcIndex < args.Length ? args[mcIndex] : null;
            if (!System.Text.RegularExpressions.Regex.IsMatch(game ?? "", @"\A[0-9][a-zA-Z0-9.+_-]{0,63}\z"))
                throw new InvalidDataException("无法确定 NeoForge 运行组件对应的 Minecraft 版本");
            ct.ThrowIfCancellationRequested();
            repairing?.Invoke();
            var job = new ActionJob("补齐 NeoForge 运行组件", null, true);
            using var stop = ct.Register(job.Cancel);
            string work = Pel.ForgeInstaller.CreateInstallerWorkDirectory("neo-runtime");
            try
            {
                string installer = GetInstaller(game, version, true, job, work, out _, out _);
                var result = CompleteNeoForgeUniversal(installer, version, libraries, job);
                ct.ThrowIfCancellationRequested();
                return result;
            }
            finally { Pel.ForgeInstaller.RemoveInstallerWorkDirectory(work); }
        }

        internal static string FindClientToRepair(string game, string loaderVersion, bool neo, string installedVersionId)
        {
            const string component = @"\A[0-9][a-zA-Z0-9.+_-]{0,63}\z";
            if (!System.Text.RegularExpressions.Regex.IsMatch(game ?? "", component)
                || !System.Text.RegularExpressions.Regex.IsMatch(loaderVersion ?? "", component)) return null;
            var coordinates = neo
                ? new[] { "net.neoforged:neoforge:" + loaderVersion + ":client", "net.neoforged:forge:" + game + "-" + loaderVersion + ":client" }
                : new[] { "net.minecraftforge:forge:" + game + "-" + loaderVersion + ":client" };
            var libraries = string.IsNullOrWhiteSpace(installedVersionId) ? null : VersionMeta.LoadChain(installedVersionId)?.MergedLibraries();
            foreach (string coordinate in coordinates)
            {
                string relative = MavenName.Parse(coordinate).Path;
                string path = Paths.LibraryPath(relative);
                if (File.Exists(path))
                {
                    if (!ForgeProcessors.IsPatchedJarValid(path)) return path;
                    continue;
                }
                if (libraries != null && libraries.Any(raw => DeclaresGeneratedClient(raw, coordinate, relative))) return path;
            }
            return null;
        }

        private static bool DeclaresGeneratedClient(object raw, string coordinate, string relative)
        {
            var library = Json.AsObject(raw);
            if (library == null || !string.Equals(Json.Str(library, "name"), coordinate, StringComparison.OrdinalIgnoreCase))
                return false;
            var artifact = Json.Obj(Json.Obj(library, "downloads"), "artifact");
            string declared = Json.Str(artifact, "path");
            return string.IsNullOrWhiteSpace(Json.Str(artifact, "url")) && string.IsNullOrWhiteSpace(Json.Str(library, "url"))
                && (string.IsNullOrEmpty(declared) || string.Equals(declared.Replace('\\', '/'), relative, StringComparison.OrdinalIgnoreCase));
        }

        internal static bool IsGeneratedClient(Pel.LocalVersionIdentity identity, Pel.LaunchLibrary library)
        {
            if (identity == null || library == null || string.IsNullOrWhiteSpace(identity.Mc)
                || string.IsNullOrWhiteSpace(identity.LoaderVersion) || !string.IsNullOrWhiteSpace(library.Url))
                return false;
            string[] coordinates = identity.Loader == "neoforge"
                ? new[] { "net.neoforged:neoforge:" + identity.LoaderVersion + ":client",
                    "net.neoforged:forge:" + identity.Mc + "-" + identity.LoaderVersion + ":client" }
                : identity.Loader == "forge" ? new[] { "net.minecraftforge:forge:" + identity.Mc + "-" + identity.LoaderVersion + ":client" }
                : Array.Empty<string>();
            return coordinates.Contains(library.Coordinate, StringComparer.OrdinalIgnoreCase)
                && string.Equals(MavenName.Parse(library.Coordinate).Path, library.Relative, StringComparison.OrdinalIgnoreCase);
        }

        internal static void RepairDamagedClient(string game, string loaderVersion, bool neo, Job job, string installedVersionId)
        {
            string damaged = FindClientToRepair(game, loaderVersion, neo, installedVersionId);
            if (damaged == null) return;
            string work = Pel.ForgeInstaller.CreateInstallerWorkDirectory("forge-repair");
            string temporary = damaged + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                string installer = GetInstaller(game, loaderVersion, neo, job, work, out _, out _);
                Directory.CreateDirectory(Path.GetDirectoryName(temporary));
                ForgeProcessors.Run(installer, game, loaderVersion, neo, job, installedVersionId, damaged, temporary);
                if (!ForgeProcessors.IsPatchedJarValid(temporary))
                    throw new InvalidDataException("修复后加载器核心仍无效：" + Path.GetFileName(damaged));
                job.Pump();
                if (File.Exists(damaged)) File.Replace(temporary, damaged, null);
                else File.Move(temporary, damaged);
            }
            finally { U.TryDelete(temporary); Pel.ForgeInstaller.RemoveInstallerWorkDirectory(work); }
        }

        private static string GetInstaller(string game, string loaderVer, bool neo, Job job, string work,
            out string legacy, out bool embeddedLegacy)
        {
            // NeoForge has two Maven artifact layouts (legacy net.neoforged:forge
            // and modern net.neoforged:neoforge). Reuse the same metadata-backed
            // resolver as instance creation instead of guessing from LoaderVersion.
            IList<string> installerCandidates = neo
                ? Pel.ForgeMeta.ResolveInstallerUrlsAsync(game, "neoforge", loaderVer).GetAwaiter().GetResult()
                : UrlMap.ForgeCandidates(InstallerUrl(game, loaderVer));
            job.Phase = "下载安装包";
            legacy = game + "-" + loaderVer;
            embeddedLegacy = !neo && LegacyForgeRuntime.Supports(legacy);
            string fileName = Path.GetFileName(new Uri(installerCandidates[0]).AbsolutePath);
            string installer = Path.Combine(work, fileName);
            if (embeddedLegacy)
            {
                // Keep the legacy path's official SHA-1 policy.
                string version = legacy;
                string cached = LegacyForgeRuntime.GetInstallerAsync(version, job.CancellationToken).GetAwaiter().GetResult();
                return StageInstaller(cached, installer, path =>
                {
                    string refreshed = LegacyForgeRuntime.GetInstallerAsync(version, job.CancellationToken).GetAwaiter().GetResult();
                    File.Copy(refreshed, path, false);
                }, job.CancellationToken, false);
            }

            string cache = Path.Combine(Pel.Store.CacheDir, "installers", fileName);
            return StageInstaller(cache, installer, path =>
            {
                FileTransfer.DownloadAsync(installerCandidates, path, null, -1,
                    n => { job.Pump(); job.AddBytes(n); }, job.CancellationToken, null,
                    size => job.AddFileTotalBytes(size), VerifyInstaller).GetAwaiter().GetResult();
                job.AddFile(0);
                Log.Info("安装包已下载：" + U.Bytes(U.FileSize(path)));
            }, job.CancellationToken, true);
        }

        internal static string StageInstaller(string cache, string installer, Action<string> download,
            CancellationToken ct, bool updateCache)
        {
            return StageInstallerAsync(cache, installer, path =>
            {
                download(path);
                return Task.CompletedTask;
            }, ct, updateCache).GetAwaiter().GetResult();
        }

        internal static async Task<string> StageInstallerAsync(string cache, string installer, Func<string, Task> download,
            CancellationToken ct, bool updateCache)
        {
            ct.ThrowIfCancellationRequested();
            if (File.Exists(cache))
            {
                try { File.Copy(cache, installer, false); }
                catch (FileNotFoundException) { } // Cache trimmer won the race before the copy.
                catch (DirectoryNotFoundException) when (!File.Exists(cache)) { }
                if (File.Exists(installer))
                {
                    try { VerifyInstaller(installer, ct); return installer; }
                    catch (InvalidDataException)
                    {
                        U.TryDelete(installer);
                        Log.Warn("加载器安装器缓存已损坏，将重新下载：" + Path.GetFileName(cache));
                    }
                }
            }

            await download(installer).ConfigureAwait(false);
            VerifyInstaller(installer, ct);
            if (updateCache) StoreVerifiedInstaller(cache, installer);
            return installer;
        }

        private static void StoreVerifiedInstaller(string cache, string installer)
        {
            string temp = cache + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                U.EnsureParent(cache);
                File.Copy(installer, temp, false);
                if (File.Exists(cache)) File.Replace(temp, cache, null);
                else File.Move(temp, cache);
            }
            catch (IOException ex) { Log.Warn("安装器缓存写入失败，继续使用任务副本：" + ex.Message); }
            catch (UnauthorizedAccessException ex) { Log.Warn("安装器缓存不可写，继续使用任务副本：" + ex.Message); }
            finally { U.TryDelete(temp); }
        }

        internal static void VerifyInstaller(string path, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using (var zip = ZipFile.OpenRead(path))
                {
                    var entry = zip.GetEntry("install_profile.json");
                    if (entry == null || entry.Length <= 0 || entry.Length > 16L * 1024 * 1024
                        || (ReadJsonEntry(zip, "install_profile.json")?.Count ?? 0) == 0)
                        throw new InvalidDataException("缺少有效的 install_profile.json");
                }
            }
            catch (Exception ex) when (ex is InvalidDataException || ex is ArgumentException || ex is InvalidOperationException || ex is FormatException)
            {
                throw new InvalidDataException("Forge / NeoForge 安装器不是有效的 JAR：" + ex.Message, ex);
            }
            ct.ThrowIfCancellationRequested();
        }

        private static string InstallFromCache(string game, string loaderVer, bool neo, Job job, string cache, string legacy, bool embeddedLegacy,
            string prefetchedLibraries = null, Action<Job, PackBaseReadiness> awaitBase = null)
        {
            job.Phase = "解析安装包";
            Dictionary<string, object> versionJson = null;
            try
            {
                using (var zip = ZipFile.OpenRead(cache))
                {
                    versionJson = ReadJsonEntry(zip, "version.json");
                    if (versionJson == null)
                    {
                        // 有些版本把元数据放在 install_profile.json 的 versionInfo 字段里
                        var profile = ReadJsonEntry(zip, "install_profile.json");
                        if (profile != null)
                            versionJson = Json.Obj(profile, "versionInfo");
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Warn("读取安装包失败，将回退到运行官方安装器：" + ex.Message);
            }

            if (versionJson == null || versionJson.Count == 0 || !Json.Has(versionJson, "libraries"))
            {
                Log.Warn("安装包内没有可用的版本元数据，改用官方安装器");
                Loaders.AwaitPackBase(job, awaitBase, false);
                return RunOfficialInstaller(cache, game, loaderVer, job, neo);
            }

            string id = Json.Str(versionJson, "id");
            if (string.IsNullOrEmpty(id)) id = game + "-" + (neo ? "neoforge-" : "forge-") + loaderVer;
            id = U.NormalizeVersionName(id);
            if (!Json.Has(versionJson, "inheritsFrom")) versionJson["inheritsFrom"] = game;
            if (string.Equals(id, game, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("加载器配置不能覆盖原版：" + id);
            // Only the built-in Forge path with the exact vanilla parent may
            // omit its asset pass. Legacy/foreign profiles may have their own assets.
            bool runtimeOnly = awaitBase != null && !embeddedLegacy && Loaders.UsesOnlyParentAssets(versionJson, game, id);
            Loaders.AwaitPackBase(job, awaitBase, runtimeOnly);
            if (awaitBase != null)
            {
                Log.Info((runtimeOnly ? "原版运行文件已就绪，无需等待资源，开始安装 " : "原版已就绪，开始安装 ")
                    + (neo ? "NeoForge：" : "Forge：")
                    + game + " / " + loaderVer);
            }
            versionJson[Pel.VersionBranding.Loader] = neo ? "neoforge" : "forge";
            versionJson[Pel.VersionBranding.LoaderVersion] = loaderVer;
            versionJson[Pel.VersionBranding.InstalledAt] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");

            Paths.EnsureStructure();
            if (embeddedLegacy)
            {
                foreach (var item in Json.Arr(versionJson, "libraries"))
                {
                    var library = Json.AsObject(item);
                    var artifact = Json.Obj(Json.Obj(library, "downloads"), "artifact");
                    if (artifact.Count == 0) continue;
                    string name = Json.Str(library, "name");
                    string localVersion = LegacyForgeRuntime.Identify(name, Json.Str(artifact, "path", LegacyForgeRuntime.RelativePath(legacy)));
                    if (localVersion != legacy || !string.IsNullOrWhiteSpace(Json.Str(artifact, "url"))) continue;
                    job.Phase = "从 Forge 安装包提取运行库";
                    LegacyForgeRuntime.Restore(cache, legacy, Paths.LibrariesDir, Json.Str(artifact, "sha1"),
                        Json.Long(artifact, "size", -1), job.CancellationToken);
                }
            }
            U.WriteAllText(Paths.VersionJson(id), Json.Stringify(versionJson, true));
            Log.Info("已写入版本配置：" + Paths.VersionJson(id));

            job.Phase = "下载加载器文件";
            var meta = VersionMeta.LoadChain(id);
            if (meta == null) throw new Exception("版本配置写入后无法读取：" + id);
            if (!runtimeOnly || prefetchedLibraries == null)
                Installer.Prepare(id, job, runtimeOnly);

            // 执行安装器的 processor 步骤，生成打补丁的游戏核心（forge:client）
            job.Phase = "生成打补丁的游戏核心";
            ForgeProcessors.RunWithPrefetchedLibraries(cache, game, loaderVer, neo, job, prefetchedLibraries);
            if (neo)
            {
                string runtimeVersion = FindNeoForgeRuntimeVersion(Pel.Launcher.PickGameArguments(versionJson, Pel.OsCtx.Current(),
                    new Dictionary<string, object>()));
                if (runtimeVersion != null) CompleteNeoForgeUniversal(cache, runtimeVersion, Paths.LibrariesDir, job);
            }

            // The modern staged path already has vanilla runtime and checked
            // processor inputs: resolve the final loader libraries after patching.
            Installer.Prepare(id, job, true);
            return id;
        }

        private static Dictionary<string, object> ReadJsonEntry(ZipArchive zip, string entryName)
        {
            ZipArchiveEntry entry = zip.GetEntry(entryName);
            if (entry == null) return null;
            using (Stream s = entry.Open())
            using (var reader = new StreamReader(s))
                return Json.AsObject(Json.Parse(reader.ReadToEnd()));
        }

        private static string InstallerUrl(string game, string loaderVer)
        {
            return "https://maven.minecraftforge.net/net/minecraftforge/forge/" + game + "-" + loaderVer
                + "/forge-" + game + "-" + loaderVer + "-installer.jar";
        }

        /// <summary>老版本回退路径：执行官方安装器。</summary>
        private static string RunOfficialInstaller(string cache, string game, string loaderVersion, Job job, bool neo)
        {
            job.Phase = "运行官方安装器";
            string java = Java.FindFor(game, job);
            if (string.IsNullOrEmpty(java))
                throw new Exception("该版本的安装包需要 Java 才能处理，请先在设置中配置 Java");
            string profiles = Path.Combine(Paths.Root, "launcher_profiles.json");
            if (!File.Exists(profiles)) U.WriteAllText(profiles, "{\"profiles\":{},\"version\":3}");
            var psi = new System.Diagnostics.ProcessStartInfo(java, "-jar \"" + cache + "\" --installClient \"" + Paths.Root + "\"")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                WorkingDirectory = Paths.Root
            };
            var result = Pel.InstallerProcess.RunAsync(psi, job.CancellationToken, TimeSpan.FromMinutes(10)).GetAwaiter().GetResult();
            if (!string.IsNullOrWhiteSpace(result.Output)) Log.Info("[安装器] " + result.Output);
            if (result.ExitCode != 0) throw new IOException("安装器退出码 " + result.ExitCode + "，请查看日志");
            return Pel.ForgeInstaller.FindInstallerProfile(Pel.Store.LoadSettings(), game,
                neo ? "neoforge" : "forge", loaderVersion);
        }
    }
}
