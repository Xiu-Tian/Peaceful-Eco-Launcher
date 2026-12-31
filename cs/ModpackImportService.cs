using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Geode.Core;

namespace Pel
{
    /// <summary>本地 CurseForge ZIP / Modrinth MRPACK 导入，共用安装队列和任务进度。</summary>
    internal static partial class ModpackImportService
    {
        private sealed class ImportInfo
        {
            public string Format;
            public string Name;
            public string Version;
            public string Minecraft;
            public string Loader;
            public string LoaderVersion;
            public string OverrideRoot;
            // Prefix selected during inspection is retained through installation; this
            // prevents a nested manifest from being parsed while root-level files are copied.
            public string BaseFolder;
            public string ContentRoot;
            public string SelectedManifest;
            public string WrapperEntry;
            public int FileCount;
            public List<ClientVersionInfo> ClientVersions = new List<ClientVersionInfo>();
            public string ManualFilesDir;
            public List<Dictionary<string, object>> CurseFiles = new List<Dictionary<string, object>>();
            public Dictionary<string, string> McbbsAddons = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }

        private sealed class ClientVersionInfo
        {
            public string Id;
            public string Minecraft;
            public string Loader;
            public string LoaderVersion;
            public string JsonEntry;
        }

        private static readonly object Gate = new object();
        private static readonly HashSet<string> ReservedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private static readonly HashSet<string> ReservedClientRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public static object Inspect(string path)
        {
            ImportInfo info = ReadInfo(path);
            bool hasKey = info.CurseFiles.Count == 0 || HasCurseForgeKey();
            return new Dictionary<string, object>
            {
                { "format", info.Format }, { "name", info.Name }, { "version", info.Version },
                { "minecraft", info.Minecraft }, { "loader", info.Loader }, { "loaderVersion", info.LoaderVersion },
                { "fileCount", info.Format == "curseforge" ? info.CurseFiles.Count : info.FileCount },
                { "versions", info.ClientVersions.Select(v => v.Id).ToArray() },
                { "hasCurseForgeKey", hasKey },
            };
        }

        public static object Enqueue(Dictionary<string, object> body)
        {
            string source = Json.Str(body != null && body.ContainsKey("path") ? body["path"] : null);
            ImportInfo info = ReadInfo(source);
            if (info.Format == "client") RejectNonEmptyRequestedClientTarget(Json.Str(body != null && body.ContainsKey("gameDir") ? body["gameDir"] : null));
            string gameDir = Store.ResolveRequestGameDir("/api/modpack/import", body);
            if (info.Format == "client")
            {
                EnsureEmptyClientTarget(gameDir);
                string rootKey = Path.GetFullPath(gameDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                lock (Gate)
                    if (!ReservedClientRoots.Add(rootKey)) throw new InvalidOperationException("该空游戏目录已有完整客户端导入任务");
                string clientStage = null;
                try
                {
                    string clientCache = Path.Combine(Store.StagingDir, "modpacks", "imports");
                    Directory.CreateDirectory(clientCache);
                    clientStage = Path.Combine(clientCache, Guid.NewGuid().ToString("N") + ".zip");
                    if (!string.IsNullOrEmpty(info.WrapperEntry)) ExtractWrappedArchive(source, info.WrapperEntry, clientStage);
                    else File.Copy(source, clientStage, false);
                    int clientPosition;
                    string stageFile = clientStage;
                    string key = InstallQueue.AddWithKey("install", "完整客户端", () =>
                    {
                        Tasks.Run("install", "导入完整客户端", tick => RunCompleteClientImport(stageFile, info, gameDir, tick),
                            () => { TryDeleteFile(stageFile); ReleaseClientRoot(rootKey); }, gameDir, null, gameDir);
                        return null;
                    }, () => { TryDeleteFile(stageFile); ReleaseClientRoot(rootKey); }, out clientPosition, gameDir);
                    InstallQueue.Pump();
                    return new Dictionary<string, object> { { "queued", true }, { "key", key }, { "position", clientPosition }, { "name", "完整客户端" } };
                }
                catch { TryDeleteFile(clientStage); ReleaseClientRoot(rootKey); throw; }
            }
            string manualFilesDir = info.CurseFiles.Count > 0 ? ValidateManualDirectory(Json.Str(Json.Pick(body, "manualFilesDir"))) : null;
            string optifineVersion = Json.Str(Json.Pick(body, "optifineVersion"));
            if (!string.IsNullOrEmpty(optifineVersion) && info.Loader != "forge") throw new InvalidOperationException("OptiFine 运行组件需要 Forge");
            string liteLoaderVersion = Json.Str(Json.Pick(body, "liteloaderVersion"));
            if (!string.IsNullOrEmpty(liteLoaderVersion))
            {
                if (info.Loader != "forge") throw new InvalidOperationException("LiteLoader 附加组件需要旧版 Forge");
                LiteLoaderSupport.Require(info.Minecraft, liteLoaderVersion);
            }

            string requestedName = Json.Str(body != null && body.ContainsKey("name") ? body["name"] : null, info.Name).Trim();
            string name = ValidateName(requestedName);
            string id = U.NormalizeVersionName(name);
            EnsureNameAvailable(id);

            lock (Gate)
            {
                if (ReservedNames.Contains(id)) throw new InvalidOperationException("已有同名整合包正在等待安装：" + name);
                ReservedNames.Add(id);
            }

            string cache = Path.Combine(Store.StagingDir, "modpacks", "imports");
            string staged = null;

            int position;
            try
            {
                Directory.CreateDirectory(cache);
                string ext = info.Format == "mrpack" ? ".mrpack" : ".zip";
                staged = Path.Combine(cache, Guid.NewGuid().ToString("N") + ext);
                if (!string.IsNullOrEmpty(info.WrapperEntry)) ExtractWrappedArchive(source, info.WrapperEntry, staged);
                else File.Copy(source, staged, false);
                string marker = Guid.NewGuid().ToString("N");
                string key = null;
                key = InstallQueue.AddWithKey("install", name, () =>
                {
                    Tasks.Run("install", name, tick => RunImport(staged, info.Format, name, id, marker, tick, optifineVersion, liteLoaderVersion, manualFilesDir),
                        () => { TryDeleteFile(staged); ReleaseName(id); }, Store.VersionDir(Store.LoadSettings(), id), key, gameDir, staged: true);
                    return null;
                }, () => { TryDeleteFile(staged); ReleaseName(id); }, out position, gameDir);
                InstallQueue.Pump();
                return new Dictionary<string, object>
                {
                    { "queued", true }, { "key", key }, { "position", position }, { "name", name },
                };
            }
            catch
            {
                TryDeleteFile(staged);
                ReleaseName(id);
                throw;
            }
        }

        internal static object StartCurseForgeDownload(string requestedName, IList<string> candidates, string sha1, long size, string modpackIconUrl = null)
        {
            const double archiveWeight = 10;
            string name = ValidateName(requestedName);
            string id = U.NormalizeVersionName(name);
            EnsureNameAvailable(id);
            string archive = Path.Combine(Store.StagingDir, "modpacks", "search-download", Guid.NewGuid().ToString("N") + ".zip");
            string destination = Store.VersionDir(Store.LoadSettings(), id);
            lock (Gate)
            {
                if (!ReservedNames.Add(id)) throw new InvalidOperationException("已有同名整合包正在等待安装：" + name);
            }
            try
            {
                Tasks.Run("install", name, async tick =>
                {
                    bool importOwnsCleanup = false;
                    try
                    {
                        const string phase = "下载 CurseForge 整合包 ZIP";
                        long received = 0;
                        object progressGate = new object();
                        tick(new InstallProgress { Phase = phase, TotalBytes = size, ByteTotalExact = true, OverallPercent = 0 });
                        using (DownloadPerformance.UseTransferGroup("modpack-archive"))
                            await Downloader.DownloadFileAsync(candidates, archive, sha1, size, null, true, null, delta =>
                            {
                                lock (progressGate)
                                {
                                    received += delta;
                                    long bytes = Math.Min(size, Math.Max(0, received));
                                    tick(new InstallProgress { Phase = bytes >= size ? "合并并校验 CurseForge 整合包 ZIP" : phase,
                                        Bytes = bytes, TotalBytes = size, ByteTotalExact = true,
                                        OverallPercent = archiveWeight * bytes / size });
                                }
                            }, Tasks.Token).ConfigureAwait(false);
                        Tasks.ThrowIfCancelled();
                        tick(new InstallProgress { Phase = "校验整合包清单", Bytes = size, OverallPercent = archiveWeight });
                        // Keep the same task (timer, cancellation and history); the verified
                        // archive is already staged and does not need to be copied again.
                        importOwnsCleanup = true;
                        return await RunImport(archive, "curseforge-download", name, id, Guid.NewGuid().ToString("N"), progress =>
                        {
                            if (progress.OverallPercent >= 0)
                                progress.OverallPercent = archiveWeight + (99 - archiveWeight) * Math.Min(100, progress.OverallPercent) / 100;
                            tick(progress);
                        }, modpackIconUrl: modpackIconUrl).ConfigureAwait(false);
                    }
                    finally
                    {
                        if (!importOwnsCleanup) { TryDeleteFile(archive); ReleaseName(id); }
                    }
                }, null, destination, staged: true);
                return new Dictionary<string, object> { { "started", true }, { "task", Tasks.Current.ToJson() } };
            }
            catch { ReleaseName(id); throw; }
        }

        public static object CurseForgeKeyStatus()
        {
            bool personal = !string.IsNullOrWhiteSpace(LocalApiKeys.CurseForge.Read());
            return new Dictionary<string, object>
            {
                { "configured", personal },
                { "usingBuiltIn", !personal && !SuppressEmbeddedKey && BuiltInCurseForgeKey.Value.Length > 0 }
            };
        }

        public static object SaveCurseForgeKey(Dictionary<string, object> body)
        {
            string key = Json.Str(Json.Pick(body, "key"), "").Trim();
            if (key.Length < 20 || key.Length > 512 || key.Any(char.IsControl))
                throw new InvalidOperationException("请输入有效的 CurseForge API Key（20–512 个字符）。");
            LocalApiKeys.CurseForge.Write(key);
            return CurseForgeKeyStatus();
        }

        public static object ClearCurseForgeKey()
        {
            LocalApiKeys.CurseForge.Write("");
            return CurseForgeKeyStatus();
        }

        private static async Task<Dictionary<string, object>> RunImport(string staged, string format, string name,
            string id, string marker, Action<InstallProgress> tick, string optifineVersion = null, string liteLoaderVersion = null, string manualFilesDir = null,
            string modpackIconUrl = null)
        {
            bool registered = false;
            Settings settings = Store.LoadSettings();
            bool hadOverride = settings.IndieOverride.ContainsKey(id);
            bool previousOverride = hadOverride && settings.IndieOverride[id];
            try
            {
                ImportInfo info = ReadInfo(staged);
                info.ManualFilesDir = manualFilesDir;
                if (format == "curseforge-download" && (info.Format == "curseforge" || info.Format == "mcbbs"))
                    format = info.Format;
                if (!string.Equals(info.Format, format, StringComparison.Ordinal)) throw new IOException("暂存的整合包格式与预检结果不一致");
                EnsureNameAvailable(id);
                using var stage = new VersionInstallStage();
                string stagedId = stage.Id;
                using var stagingRoot = Store.UseResolvedGameDir(stage.Root);
                using var downloadReuse = stage.UseDownloadReuse();
                string versionDir = Store.VersionDir(settings, stagedId);
                tick(new InstallProgress { Phase = "准备导入 " + name });
                Exception failure = null;
                var skippedMods = new List<string>();
                string parent = null;
                var finished = new ManualResetEventSlim(false);
                var job = new ActionJob("导入整合包 " + name, j =>
                {
                    try
                    {
                        if (format == "mrpack")
                        {
                            parent = ModpackInstaller.InstallFreshFromFile(staged, j, stagedId, marker, info.BaseFolder);
                        }
                        else if ((format == "mcbbs" && info.CurseFiles.Count == 0) || format == "hmcl" || format == "multimc")
                        {
                            string dir = ModpackInstaller.CreateFreshImportContentStage(stagedId, marker);
                            ExtractImportContent(staged, dir, info, j);
                            parent = ModpackInstaller.PrepareBaseForImport(info.Minecraft, j);
                            if (!string.IsNullOrEmpty(info.Loader))
                            {
                                j.Phase = "安装 " + info.Loader + " " + info.LoaderVersion;
                                using (j.ScopeProgress(60, 82))
                                    parent = Loaders.Install(new LoaderChoice { Kind = info.Loader, GameVersion = info.Minecraft, LoaderVersion = info.LoaderVersion }, j);
                            }
                            ModpackInstaller.CompleteFreshImportContentStage(stagedId, parent, info.Minecraft,
                                info.Loader ?? "vanilla", info.LoaderVersion ?? "", marker);
                        }
                        else
                        {
                            string dir = ModpackInstaller.CreateFreshImportContentStage(stagedId, marker);
                            string parallelRoot = Path.Combine(stage.Root, "p" + Guid.NewGuid().ToString("N").Substring(0, 5));
                            Directory.CreateDirectory(parallelRoot);
                            string filesRoot = Path.Combine(parallelRoot, "d");
                            string overridesRoot = Path.Combine(parallelRoot, "o");
                            TaskProgress prepared = ModpackInstaller.PreparePackBranches(j, info.Minecraft, info.Loader,
                                info.LoaderVersion, out parent,
                                new ParallelInstallBranches.Branch("CurseForge 文件", 0.5, child =>
                                    InstallCurseForgeFiles(staged, info, filesRoot, child, skippedMods), estimateDownload: true),
                                new ParallelInstallBranches.Branch("配置解压", 0.1, child =>
                                    ExtractImportContent(staged, overridesRoot, info, child)));
                            try
                            {
                                ModpackInstaller.MergeImportContentDirectories(dir, new[] { filesRoot, overridesRoot }, j);
                            }
                            finally
                            {
                                try { if (Directory.Exists(parallelRoot)) Directory.Delete(parallelRoot, true); } catch { }
                            }

                            if (!string.IsNullOrEmpty(info.Loader) && !ModpackInstaller.CanOverlapPackLoader(info.Loader))
                            {
                                j.Phase = "安装 " + info.Loader + " " + info.LoaderVersion;
                                using (j.ScopeProgress(60, 82))
                                parent = Loaders.Install(new LoaderChoice
                                {
                                    Kind = info.Loader, GameVersion = info.Minecraft, LoaderVersion = info.LoaderVersion,
                                }, j);
                            }

                            ModpackInstaller.CompleteFreshImportContentStage(stagedId, parent, info.Minecraft,
                                info.Loader ?? "vanilla", info.LoaderVersion ?? "", marker);
                            j.ReportProgressSnapshot(prepared, 100, "整合包内容已准备完成");
                        }
                        if (!string.IsNullOrEmpty(optifineVersion) || !string.IsNullOrEmpty(liteLoaderVersion))
                        {
                            StagedDownloadReuse.MaterializeBorrowedAssets(j);
                            string jsonPath = Path.Combine(versionDir, stagedId + ".json");
                            var json = Json.Obj(Json.Parse(File.ReadAllText(jsonPath, Encoding.UTF8)));
                            if (!string.IsNullOrEmpty(optifineVersion))
                            {
                                j.Phase = "安装光影运行组件 OptiFine " + optifineVersion;
                                string profile = OptifineInstaller.Install(new LoaderChoice { Kind = "optifine", GameVersion = info.Minecraft, LoaderVersion = optifineVersion }, j, true);
                                InstanceService.ApplyForgeOptifine(json, profile, stagedId, settings);
                            }
                            if (!string.IsNullOrEmpty(liteLoaderVersion))
                            {
                                var build = LiteLoaderSupport.Require(info.Minecraft, liteLoaderVersion);
                                LiteLoaderSupport.ApplyProfile(json, Json.Str(Json.Pick(json, "inheritsFrom"), parent), build, false);
                                j.Phase = "下载并校验 LiteLoader";
                                LiteLoaderSupport.EnsureAsync(build, Store.LibrariesDir(settings), j.CancellationToken).GetAwaiter().GetResult();
                            }
                            File.WriteAllText(jsonPath, Json.Stringify(json), new UTF8Encoding(false));
                        }
                    }
                    catch (Exception ex) { failure = ex; }
                    finally { finished.Set(); }
                }, true);
                job.ProgressChanged += (sender, progress) => tick(new InstallProgress
                {
                    Phase = progress.Phase, Done = progress.DoneFiles, Total = progress.TotalFiles,
                    Failed = progress.FailedFiles,
                    Bytes = progress.DoneBytes, TotalBytes = progress.TotalBytes, ByteTotalExact = progress.ByteTotalExact,
                    EtaDownload = progress.EtaDownload, OverallPercent = progress.OverallPercent,
                });
                using (Tasks.Token.Register(job.Cancel))
                {
                    job.RunAsync(null);
                    while (!finished.Wait(100))
                    {
                        TaskProgress p = job.Progress;
                        tick(new InstallProgress { Phase = p.Phase, Done = p.DoneFiles, Total = p.TotalFiles,
                            Failed = p.FailedFiles,
                            Bytes = p.DoneBytes, TotalBytes = p.TotalBytes, ByteTotalExact = p.ByteTotalExact,
                            EtaDownload = p.EtaDownload, OverallPercent = p.OverallPercent });
                    }
                }
                Tasks.ThrowIfCancelled();
                if (failure != null) throw failure;

                tick(new InstallProgress { Phase = "整理整合包版本文件", OverallPercent = 99 });
                await VersionLifecycle.FlattenAsync(stagedId, settings).ConfigureAwait(false);
                stagingRoot.Dispose();
                stage.Publish(settings, stagedId, id);
                await stage.VerifyLaunchAsync(settings, id, info.Loader).ConfigureAwait(false);

                var record = new InstanceRecord
                {
                    Id = id, Name = name, Mc = info.Minecraft,
                    ModpackIconUrl = modpackIconUrl ?? "",
                    Loader = string.IsNullOrEmpty(info.Loader) ? "vanilla" : info.Loader,
                    Optifine = !string.IsNullOrEmpty(optifineVersion), OptifineVersion = optifineVersion ?? "",
                    LiteLoader = !string.IsNullOrEmpty(liteLoaderVersion), LiteLoaderVersion = liteLoaderVersion ?? "",
                    LoaderVersion = info.LoaderVersion ?? "", CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                };
                Instances.Add(record);
                registered = true;
                settings.IndieOverride[id] = true;
                Store.SaveSettings(settings);
                stage.Commit();
                tick(new InstallProgress { Phase = skippedMods.Count == 0
                    ? "整合包安装完成"
                    : "整合包安装完成（跳过 " + skippedMods.Count + " 个无法获取的 Mod）" });
                return new Dictionary<string, object> { { "id", id }, { "name", name }, { "format", format },
                    { "optifine", !string.IsNullOrEmpty(optifineVersion) }, { "optifineVersion", optifineVersion ?? "" },
                    { "liteloader", !string.IsNullOrEmpty(liteLoaderVersion) }, { "liteloaderVersion", liteLoaderVersion ?? "" },
                    { "skippedMods", skippedMods.ToArray() } };
            }
            catch
            {
                if (registered)
                {
                    try { Instances.Remove(id); } catch { }
                    try
                    {
                        if (hadOverride) settings.IndieOverride[id] = previousOverride;
                        else settings.IndieOverride.Remove(id);
                        Store.SaveSettings(settings);
                    }
                    catch { }
                }
                throw;
            }
            finally
            {
                TryDeleteFile(staged);
                ReleaseName(id);
            }
        }

        private sealed class CurseForgeManifestFile
        {
            public long ProjectId;
            public long FileId;
            public bool Required;
            public string Pair;
            public string FileName;
            public string FilePage;
            public string DiagnosticId;
            public string InvalidReason;
            public CurseForgeFileDiagnostic Diagnostic;
            public Geode.Core.DownloadPerformance.FileTrace TransferTrace;
            public int DiagnosticLogged;
        }

        private sealed class CurseForgeResolvedFile
        {
            public string FileName;
            public string Url;
            public string Sha1;
            public long Size;
            public string Folder;
            public string ManualReason;
        }

        private sealed class CurseForgeFileDiagnostic
        {
            public readonly string Id = Guid.NewGuid().ToString("N").Substring(0, 12);
            public long MetadataMs;
            public long SourceMs;
            public long DownloadMs;
            public double QueueMs;
        }

        /// <summary>Small adaptive cap for CurseForge metadata calls; file transfers still use FileTransfer's global slots.</summary>
        private sealed class CurseForgeMetadataGate
        {
            private readonly object sync = new object();
            private readonly int maximum;
            private int current;
            private int active;
            private int successStreak;
            private int backoffMs = 1000;
            private DateTime blockedUntil = DateTime.MinValue;

            public CurseForgeMetadataGate(int maximum) { this.maximum = Math.Max(1, maximum); current = this.maximum; }

            public async Task<IDisposable> EnterAsync(CancellationToken ct)
            {
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    int delayMs;
                    lock (sync)
                    {
                        TimeSpan cooling = blockedUntil - DateTime.UtcNow;
                        if (cooling > TimeSpan.Zero) delayMs = Math.Max(1, (int)Math.Min(1000, cooling.TotalMilliseconds));
                        else if (active < current) { active++; return new GateLease(this); }
                        else delayMs = 40;
                    }
                    long started = Stopwatch.GetTimestamp();
                    await Task.Delay(delayMs, ct).ConfigureAwait(false);
                    Geode.Core.DownloadPerformance.TraceWait(Stopwatch.GetTimestamp() - started);
                }
            }

            public void Success()
            {
                lock (sync)
                {
                    if (++successStreak >= 12) { if (current < maximum) current++; successStreak = 0; }
                    backoffMs = 1000;
                }
            }

            public void RateLimited(TimeSpan? retryAfter)
            {
                lock (sync)
                {
                    current = Math.Max(1, current / 2);
                    successStreak = 0;
                    int requested = retryAfter.HasValue
                        ? (int)Math.Max(500, Math.Min(30000, retryAfter.Value.TotalMilliseconds))
                        : backoffMs;
                    if (requested <= 0) requested = backoffMs;
                    blockedUntil = DateTime.UtcNow.AddMilliseconds(Math.Max(requested,
                        Math.Max(0, (blockedUntil - DateTime.UtcNow).TotalMilliseconds)));
                    backoffMs = Math.Min(30000, Math.Max(1000, backoffMs * 2));
                }
            }

            public void TransientFailure()
            {
                lock (sync)
                {
                    current = Math.Max(1, current / 2);
                    successStreak = 0;
                }
            }

            private void Leave() { lock (sync) { if (active > 0) active--; } }
            private sealed class GateLease : IDisposable
            {
                private CurseForgeMetadataGate owner;
                public GateLease(CurseForgeMetadataGate value) { owner = value; }
                public void Dispose() { var value = Interlocked.Exchange(ref owner, null); if (value != null) value.Leave(); }
            }
        }

        private static void InstallCurseForgeFiles(string zipPath, ImportInfo info, string targetDir, Job job, List<string> skipped)
        {
            InstallCurseForgeFilesAsync(zipPath, info, targetDir, job, skipped).GetAwaiter().GetResult();
        }

        private static async Task InstallCurseForgeFilesAsync(string zipPath, ImportInfo info, string targetDir, Job job, List<string> skipped)
        {
            using var downloadGroup = DownloadPerformance.UseTransferGroup("modpack-files");
            using var routeHealth = new ModpackRouteHealth();
            string apiKey = "";
            // A key encrypted under another Windows account must not block the public mirror import route.
            try { apiKey = ReadCurseForgeKey(); } catch { }
            string verifiedCache = PrepareCurseForgeVerifiedCache();
            job.BeginPhase("并行查询并下载 CurseForge 模组", info.CurseFiles.Count, 0);

            var entries = new List<CurseForgeManifestFile>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var destinationClaims = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var skippedConcurrent = new ConcurrentQueue<string>();
            foreach (Dictionary<string, object> item in info.CurseFiles)
            {
                job.Pump();
                var entry = new CurseForgeManifestFile
                {
                    ProjectId = Json.Long(item != null && item.ContainsKey("projectID") ? item["projectID"] : null),
                    FileId = Json.Long(item != null && item.ContainsKey("fileID") ? item["fileID"] : null),
                    Required = item == null || !item.ContainsKey("required") || Json.Bool(item["required"], true),
                };
                entry.Pair = entry.ProjectId + "/" + entry.FileId;
                entry.Diagnostic = new CurseForgeFileDiagnostic();
                entry.DiagnosticId = entry.Diagnostic.Id;
                entry.TransferTrace = new Geode.Core.DownloadPerformance.FileTrace(entry.DiagnosticId);

                if (!entry.Required)
                {
                    job.AddFile(0);
                    LogCurseForgeDiagnostic(entry, "not-required", null);
                    continue;
                }
                if (entry.ProjectId <= 0 || entry.FileId <= 0)
                    entry.InvalidReason = "清单包含无效的项目或文件 ID";
                else if (!seen.Add(entry.Pair))
                {
                    job.AddFile(0);
                    LogCurseForgeDiagnostic(entry, "duplicate", null);
                    continue;
                }
                entries.Add(entry);
            }

            if (entries.Count == 0)
            {
                job.Phase = "CurseForge 文件已下载";
                return;
            }

            int globalLimit = Math.Max(1, Math.Min(64, Store.LoadSettings().DownloadThreads));
            int producerCount = Math.Min(4, Math.Min(globalLimit, entries.Count));
            // Keep CurseForge metadata calls conservative, but let file downloads
            // use the configured connection budget. The old four-consumer cap
            // left most of the 64-request pool idle for small mod files.
            int consumerCount = Math.Min(globalLimit, entries.Count);
            var metadataGate = new CurseForgeMetadataGate(producerCount);
            var deferredMetadata = new ConcurrentQueue<CurseForgeManifestFile>();
            bool recoveringMetadata = false;
            var projectMetadata = new ConcurrentDictionary<long, Lazy<Task<Dictionary<string, object>>>>();
            var downloadRecovery = new ConcurrentQueue<Tuple<CurseForgeManifestFile, CurseForgeResolvedFile, Exception>>();

            Action<CurseForgeManifestFile, string, Exception> markSkipped = (entry, reason, error) =>
            {
                string shownName = string.IsNullOrWhiteSpace(entry.FileName) ? "CurseForge" : entry.FileName;
                string notice = shownName + " [" + entry.Pair + "]：" + reason
                    + (string.IsNullOrEmpty(entry.FilePage) ? "" : " · " + entry.FilePage);
                skippedConcurrent.Enqueue(notice);
                job.AddFailedFile();
                job.AddFile(0);
                Log.Warn(notice);
                LogCurseForgeDiagnostic(entry, "failed", error);
            };
            Func<CurseForgeManifestFile, CancellationToken, Task<CurseForgeResolvedFile>> produce = async (entry, ct) =>
            {
                job.Pump();
                if (entry.InvalidReason != null) throw new IOException(entry.InvalidReason);
                using (Geode.Core.DownloadPerformance.UseFileTrace(entry.TransferTrace))
                {
                    long started = Stopwatch.GetTimestamp();
                    try { return await ResolveCurseForgeImportFileAsync(entry, apiKey, metadataGate, projectMetadata, ct).ConfigureAwait(false); }
                    catch (Exception ex) when (!ct.IsCancellationRequested && !recoveringMetadata && IsCurseForgeTransient(ex))
                    { deferredMetadata.Enqueue(entry); return null; }
                    finally { entry.Diagnostic.MetadataMs += ElapsedMilliseconds(started); }
                }
            };

            Func<CurseForgeManifestFile, CurseForgeResolvedFile, double, CancellationToken, Task> consume = async (entry, resolved, queueMs, ct) =>
            {
                entry.Diagnostic.QueueMs += queueMs;
                string destination = Path.Combine(targetDir, resolved.Folder, resolved.FileName);
                if (destinationClaims.GetOrAdd(destination, entry.DiagnosticId) != entry.DiagnosticId)
                    throw new IOException("多个清单文件映射到同一个目标文件名；请联系整合包作者");
                try
                {
                    await InstallVerifiedCurseForgeFileAsync(entry, resolved, destination, verifiedCache, info.ManualFilesDir, job, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (resolved.Url != null && !ct.IsCancellationRequested && !FileTransfer.IsDiskFull(ex)
                    && (ex is InvalidDataException || FileTransfer.IsRetryableNetworkFailure(ex)
                        || new[] { 403, 404, 410 }.Contains(FindHttpStatusCode(ex))))
                { downloadRecovery.Enqueue(Tuple.Create(entry, resolved, ex)); }
            };

            Action<CurseForgeManifestFile, Exception> failed = (entry, error) =>
            {
                string category;
                int status = FindHttpStatusCode(error);
                if (IsTimeoutError(error)) category = "超时";
                else if (status > 0) category = "HTTP " + status.ToString(CultureInfo.InvariantCulture);
                else if (FileTransfer.IsDiskFull(error)) category = "磁盘空间不足";
                else category = "下载或元数据错误";
                markSkipped(entry, category + "：" + (error == null ? "未知错误" : error.Message)
                    + "。可在问题解决后重新导入原整合包。", error);
            };

            try
            {
                await Geode.Core.BoundedWorkPipeline.RunAsync(entries, producerCount, consumerCount,
                    Math.Max(4, consumerCount * 2), produce, consume, failed, job.CancellationToken).ConfigureAwait(false);
                var pending = deferredMetadata.ToArray();
                if (pending.Length > 0)
                {
                    recoveringMetadata = true;
                    job.Phase = "补查暂时失败的 CurseForge 文件信息（" + pending.Length + " 个）";
                    await Geode.Core.BoundedWorkPipeline.RunAsync(pending, 1, consumerCount,
                        Math.Max(4, consumerCount * 2), produce, consume, failed, job.CancellationToken).ConfigureAwait(false);
                }
                if (!downloadRecovery.IsEmpty)
                {
                    job.Phase = "补查失败的 CurseForge 文件下载地址";
                    await Geode.Core.BoundedWorkPipeline.RunAsync(downloadRecovery.ToArray(), Math.Min(2, producerCount),
                        Math.Min(4, consumerCount), 4, async (retry, ct) =>
                    {
                        job.Pump();
                        var original = retry.Item2;
                        var recovered = await ResolveCurseForgeImportFileAsync(retry.Item1, apiKey, metadataGate,
                            projectMetadata, ct, original.Url).ConfigureAwait(false);
                        if (!string.Equals(original.Sha1, recovered.Sha1, StringComparison.OrdinalIgnoreCase)
                            || original.Size != recovered.Size || original.Folder != recovered.Folder || original.FileName != recovered.FileName)
                            throw new IOException("补查返回的文件身份或哈希已变化；不会替换清单文件");
                        if (recovered.Url == null)
                        {
                            recovered.ManualReason = retry.Item3.Message + "；" + recovered.ManualReason;
                            // A one-off truncated response may leave no alternate URL even
                            // though the authoritative URL is still valid. The failed transfer
                            // has discarded its unverified temporary bytes, so make this single
                            // bounded recovery attempt against that same source. Persistent
                            // same-size corruption still fails SHA-1 and is never published.
                            if (!DisableSameSourceRetryForTests) recovered.Url = original.Url;
                        }
                        return recovered;
                    }, (retry, recovered, queueMs, ct) => InstallVerifiedCurseForgeFileAsync(retry.Item1, recovered,
                        Path.Combine(targetDir, recovered.Folder, recovered.FileName), verifiedCache, info.ManualFilesDir, job, ct),
                        (retry, ex) => failed(retry.Item1, ex), job.CancellationToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                foreach (CurseForgeManifestFile entry in entries) LogCurseForgeDiagnostic(entry, "cancelled", null);
                throw;
            }
            finally
            {
                // Verified network transfers use shared hash-and-size checkpoint keys,
                // so a fresh import can resume without this instance's staging directory.
                PruneCurseForgeVerifiedCache(verifiedCache);
            }
            while (skippedConcurrent.TryDequeue(out string notice)) skipped.Add(notice);
            int failedCount = skipped.Count;
            job.Phase = failedCount == 0
                ? "CurseForge 文件已下载"
                : "CurseForge 文件处理完成（失败 " + failedCount + " 个；详情见任务日志）";
            if (failedCount > 0)
            {
                // Required files must not be silently omitted from an imported pack.
                // The private stage is rolled back by the caller on this exception.
                string details = string.Join("\n", skipped);
                throw new IOException("整合包有 " + failedCount + " 个必需文件未能下载，已停止导入，避免生成不完整实例。\n"
                    + details);
            }
        }

        private static CurseForgeResolvedFile KnownCurseForgeResource(long projectId, long fileId)
        {
            // Squareful additional files are listed publicly but missing from MCIM.
            // Pin exact ID, filename, size and SHA-1 (verified against both official CDN hosts).
            if (projectId != 338808) return null;
            string name, sha1;
            long size;
            switch (fileId)
            {
                case 3811549: // https://www.curseforge.com/minecraft/texture-packs/xekr-square-pattern/files/3811549
                    name = "XKSP 花团锦簇 lush flowers.zip"; size = 213889L; sha1 = "4a3e8512007d224535adc94640ba0a43ab01a2b6"; break;
                case 3811554: // https://www.curseforge.com/minecraft/texture-packs/xekr-square-pattern/files/3811554
                    name = "XKSP 披花戴叶 flower armor.zip"; size = 131951L; sha1 = "c3e8c41abed1631f9efc486a5c48ba8fd2f8231a"; break;
                default: return null;
            }
            return new CurseForgeResolvedFile { FileName = name, Size = size, Sha1 = sha1,
                Folder = "resourcepacks", ManualReason = "来源未提供可用下载地址" };
        }

        private static int FindHttpStatusCode(Exception error)
        {
            HttpStatusException typed = Downloader.FindHttpStatusException(error);
            if (typed != null) return typed.Status;
            int[] common = { 403, 404, 410, 408, 429, 500, 502, 503, 504 };
            for (Exception current = error; current != null; current = current.InnerException)
            {
                string message = current.Message ?? "";
                foreach (int code in common)
                    if (message.IndexOf("HTTP " + code.ToString(CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase) >= 0)
                        return code;
            }
            return 0;
        }

        private static bool IsTimeoutError(Exception error)
        {
            for (Exception current = error; current != null; current = current.InnerException)
                if (current is TimeoutException || current is OperationCanceledException
                    || (current.Message ?? "").IndexOf("超时", StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            return false;
        }

        private static long ElapsedMilliseconds(long started)
        { return Math.Max(0, (long)((Stopwatch.GetTimestamp() - started) * 1000.0 / Stopwatch.Frequency)); }

        private static void LogCurseForgeDiagnostic(CurseForgeManifestFile entry, string result, Exception error)
        {
            if (entry == null || entry.Diagnostic == null || Interlocked.Exchange(ref entry.DiagnosticLogged, 1) != 0) return;
            int status = FindHttpStatusCode(error);
            string statusText = status <= 0 ? "" : " http=" + status.ToString(CultureInfo.InvariantCulture);
            Geode.Core.Log.Info("CurseForge 模组匿名诊断 id=" + entry.Diagnostic.Id
                + " result=" + result + statusText
                + " metadataMs=" + entry.Diagnostic.MetadataMs.ToString(CultureInfo.InvariantCulture)
                + " sourceMs=" + entry.Diagnostic.SourceMs.ToString(CultureInfo.InvariantCulture)
                + " networkMs=" + (entry.TransferTrace == null ? 0 : entry.TransferTrace.NetworkMs).ToString("F1", CultureInfo.InvariantCulture)
                + " downloadWallMs=" + entry.Diagnostic.DownloadMs.ToString(CultureInfo.InvariantCulture)
                + " retryCount=" + (entry.TransferTrace == null ? 0 : entry.TransferTrace.Retries).ToString(CultureInfo.InvariantCulture)
                + " waitMs=" + (entry.Diagnostic.QueueMs + (entry.TransferTrace == null ? 0 : entry.TransferTrace.WaitMs)).ToString("F1", CultureInfo.InvariantCulture));
        }

        private static string FindIdenticalDownload(Dictionary<string, object> version, string sha1, long size)
        {
            if (version == null || string.IsNullOrEmpty(sha1) || sha1.Length != 40 || !sha1.All(Uri.IsHexDigit)) return null;
            foreach (var raw in Json.Arr(version.ContainsKey("files") ? version["files"] : null))
            {
                var file = Json.Obj(raw);
                if (file == null) continue;
                var hashes = Json.Obj(file.ContainsKey("hashes") ? file["hashes"] : null);
                if (hashes == null || !string.Equals(sha1, Json.Str(hashes.ContainsKey("sha1") ? hashes["sha1"] : null), StringComparison.OrdinalIgnoreCase)) continue;
                if (size > 0 && Json.Long(file.ContainsKey("size") ? file["size"] : null, -1) != size) continue;
                string url = Json.Str(file.ContainsKey("url") ? file["url"] : null);
                Uri uri;
                if (Uri.TryCreate(url, UriKind.Absolute, out uri) && uri.Scheme == Uri.UriSchemeHttps
                    && uri.Host.Equals("cdn.modrinth.com", StringComparison.OrdinalIgnoreCase)
                    && string.IsNullOrEmpty(uri.UserInfo) && uri.IsDefaultPort) return url;
            }
            return null;
        }

        private static string FindCurseForgeHash(List<object> hashes)
        {
            if (hashes == null) return null;
            foreach (object raw in hashes)
            {
                var hash = Json.Obj(raw);
                if (hash == null) continue;
                long algo = Json.Long(hash.ContainsKey("algo") ? hash["algo"] : null);
                if (algo == 1) return Json.Str(hash.ContainsKey("value") ? hash["value"] : null);
            }
            return null;
        }

        private static ImportInfo ReadInfo(string path, int nesting = 0)
        {
            if (nesting > 2) throw new IOException("启动器分发包内嵌层数超过安全上限");
            if (string.IsNullOrWhiteSpace(path)) throw new InvalidOperationException("没有选择整合包文件");
            string full = Path.GetFullPath(path);
            if (!File.Exists(full)) throw new FileNotFoundException("找不到整合包文件", full);
            string ext = Path.GetExtension(full);
            if (!ext.Equals(".mrpack", StringComparison.OrdinalIgnoreCase)
                && !ext.Equals(".zip", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("仅支持 ZIP 或 MRPACK 格式的整合包文件");
            ModpackInstaller.ValidateImportArchive(full);

            // Match PCL2's marker precedence, but resolve candidates deterministically.
            // Root entries win over one-level wrapped directories; multiple candidate
            // roots are rejected instead of depending on ZIP enumeration order.
            string format = null, baseFolder = null, manifest = null;
            using (var archive = ZipFile.OpenRead(full))
            {
                var all = archive.Entries.Select(e => e.FullName.Replace('\\', '/')).ToList();
                string[] markers = { "mcbbs.packmeta", "mmc-pack.json", "modrinth.index.json", "manifest.json", "modpack.json" };
                var candidateFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (string candidateMarker in markers)
                foreach (string candidatePath in all.Where(n => string.Equals(n, candidateMarker, StringComparison.OrdinalIgnoreCase)
                    || (n.Count(c => c == '/') == 1 && n.EndsWith("/" + candidateMarker, StringComparison.OrdinalIgnoreCase))))
                {
                    if (candidateMarker == "manifest.json")
                    {
                        try
                        {
                            var manifestObject = Json.Obj(Json.Parse(ReadEntry(archive.GetEntry(candidatePath), 16 * 1024 * 1024)));
                            if (manifestObject == null || (!manifestObject.ContainsKey("addons") && !string.Equals(Json.Str(manifestObject.ContainsKey("manifestType") ? manifestObject["manifestType"] : null), "minecraftModpack", StringComparison.OrdinalIgnoreCase))) continue;
                        }
                        catch { continue; }
                    }
                    candidateFolders.Add(candidatePath.Substring(0, candidatePath.Length - candidateMarker.Length));
                }
                if (candidateFolders.Count > 1) throw new IOException("压缩包包含多个独立整合包候选目录，无法唯一确定要导入的实例");
                foreach (string marker in markers)
                {
                    var roots = all.Where(n => string.Equals(n, marker, StringComparison.OrdinalIgnoreCase)
                        || (n.Count(c => c == '/') == 1 && n.EndsWith("/" + marker, StringComparison.OrdinalIgnoreCase)))
                        .Select(n => n.Substring(0, n.Length - marker.Length)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                    if (marker == "manifest.json")
                    {
                        roots = roots.Where(root =>
                        {
                            var entry = archive.GetEntry(root + marker);
                            try { var obj = Json.Obj(Json.Parse(ReadEntry(entry, 16 * 1024 * 1024))); return obj != null; }
                            catch { return false; }
                        }).ToList();
                    }
                    if (roots.Count > 1) throw new IOException("压缩包中存在多个独立整合包候选目录，无法唯一确定要导入的实例：" + marker);
                    if (roots.Count == 0) continue;
                    baseFolder = roots[0];
                    manifest = marker;
                    if (marker == "mcbbs.packmeta") format = "mcbbs";
                    else if (marker == "mmc-pack.json") format = "multimc";
                    else if (marker == "modrinth.index.json") format = "mrpack";
                    else if (marker == "modpack.json") format = "hmcl";
                    else
                    {
                        var obj = Json.Obj(Json.Parse(ReadEntry(archive.GetEntry(baseFolder + marker), 16 * 1024 * 1024)));
                        format = obj != null && obj.ContainsKey("addons") && obj["addons"] != null ? "mcbbs" : "curseforge";
                    }
                    break;
                }
                if (format == null)
                {
                    var inner = all.Where(n => n.Equals("modpack.zip", StringComparison.OrdinalIgnoreCase)
                        || n.Equals("modpack.mrpack", StringComparison.OrdinalIgnoreCase)
                        || (n.Count(c => c == '/') == 1 && (n.EndsWith("/modpack.zip", StringComparison.OrdinalIgnoreCase)
                            || n.EndsWith("/modpack.mrpack", StringComparison.OrdinalIgnoreCase)))).ToList();
                    if (inner.Count == 1)
                    {
                        string temp = Path.Combine(Store.StagingDir, "modpacks", "inspect-" + Guid.NewGuid().ToString("N") + Path.GetExtension(inner[0]));
                        try
                        {
                            Directory.CreateDirectory(Path.GetDirectoryName(temp));
                            ExtractWrappedArchive(full, inner[0], temp);
                            var nested = ReadInfo(temp, nesting + 1);
                            nested.WrapperEntry = inner[0];
                            return nested;
                        }
                        finally { try { if (File.Exists(temp)) File.Delete(temp); } catch { } }
                    }
                    if (inner.Count > 1) throw new IOException("分发包中含有多个内置整合包，无法唯一确定安装目标");
                    var client = ReadCompleteClientInfo(archive);
                    if (client != null) return client;
                    if (all.Any(n => n.StartsWith("mods/", StringComparison.OrdinalIgnoreCase)
                        || n.IndexOf("/mods/", StringComparison.OrdinalIgnoreCase) >= 0))
                        throw new IOException("ZIP 只有 mods/ 内容或缺少完整客户端版本清单；不能据此猜测 Minecraft 版本。请使用完整客户端 ZIP");
                    throw new IOException("不支持的 ZIP 包格式：没有找到可识别的整合包清单");
                }
            }

            string entryName = baseFolder + manifest;
            string jsonText = ReadArchiveEntry(full, entryName, 16 * 1024 * 1024);
            if (string.IsNullOrWhiteSpace(jsonText)) throw new IOException("整合包清单为空：" + entryName);
            var root = Json.Obj(Json.Parse(jsonText));
            if (root == null) throw new IOException("整合包索引格式错误");
            ImportInfo info;
            if (format == "mrpack") info = ReadModrinthInfo(root);
            else if (format == "curseforge") info = ReadCurseForgeInfo(root);
            else if (format == "mcbbs") info = ReadMcbbsInfo(root, manifest);
            else if (format == "hmcl") info = ReadHmclInfo(root);
            else info = ReadMultiMcInfo(root, ReadArchiveEntry(full, baseFolder + "instance.cfg", 1024 * 1024));
            info.BaseFolder = baseFolder;
            info.SelectedManifest = manifest;
            if (format == "mrpack") info.FileCount = Json.Arr(root.ContainsKey("files") ? root["files"] : null).Length;
            if (format == "curseforge" && !string.IsNullOrEmpty(baseFolder)) info.OverrideRoot = baseFolder + info.OverrideRoot;
            if (format == "mcbbs") ReadMcbbsFiles(info, root, full);
            if (format == "hmcl" || format == "multimc")
            {
                using var archive = ZipFile.OpenRead(full);
                var paths = archive.Entries.Select(e => e.FullName.Replace('\\', '/')).Where(n => !n.EndsWith("/")).ToList();
                var roots = new[] { baseFolder + ".minecraft", baseFolder + "minecraft" }
                    .Where(r => paths.Any(n => n.StartsWith(r + "/", StringComparison.OrdinalIgnoreCase))).ToList();
                if (roots.Count > 1) throw new IOException("整合包同时包含 .minecraft 和 minecraft 两个非空目录，无法确定要导入的内容");
                info.ContentRoot = roots.FirstOrDefault() ?? baseFolder + "minecraft";
                info.FileCount = paths.Count(n => n.StartsWith(info.ContentRoot + "/", StringComparison.OrdinalIgnoreCase));
            }
            return info;
        }

        private static string ReadEntry(ZipArchiveEntry entry, int maxBytes)
        {
            if (entry == null) return null;
            if (entry.Length > maxBytes) throw new IOException("整合包索引文件超过安全上限：" + entry.FullName);
            using (var input = entry.Open()) using (var reader = new StreamReader(input, Encoding.UTF8, true)) return reader.ReadToEnd();
        }

        private static string ReadArchiveEntry(string path, string entry, int maxBytes)
        {
            using (var zip = ZipFile.OpenRead(path)) return ReadEntry(zip.GetEntry(entry), maxBytes);
        }

        private static void ExtractWrappedArchive(string outerPath, string entryName, string destination)
        {
            string normalized = (entryName ?? "").Replace('\\', '/');
            if (string.IsNullOrWhiteSpace(normalized) || normalized.StartsWith("/", StringComparison.Ordinal) || normalized.Contains(".."))
                throw new IOException("启动器分发包中的内包路径无效");
            using (var zip = ZipFile.OpenRead(outerPath))
            {
                var entry = zip.GetEntry(normalized);
                if (entry == null || entry.Length <= 0 || entry.Length > 2L * 1024 * 1024 * 1024)
                    throw new IOException("分发包内的整合包不存在或超过 2 GiB 安全上限：" + normalized);
                using (var input = entry.Open())
                using (var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    input.CopyTo(output);
            }
            ModpackInstaller.ValidateImportArchive(destination);
        }

        private static ImportInfo ReadCompleteClientInfo(ZipArchive archive)
        {
            var groups = new Dictionary<string, List<ClientVersionInfo>>(StringComparer.OrdinalIgnoreCase);
            foreach (ZipArchiveEntry entry in archive.Entries)
            {
                string path = entry.FullName.Replace('\\', '/').TrimEnd('/');
                string[] parts = path.Split('/');
                for (int i = 0; i + 2 < parts.Length; i++)
                {
                    if (!string.Equals(parts[i], "versions", StringComparison.OrdinalIgnoreCase) || i + 3 != parts.Length) continue;
                    string id = parts[i + 1];
                    if (string.IsNullOrWhiteSpace(id) || !string.Equals(parts[i + 2], id + ".json", StringComparison.OrdinalIgnoreCase)) continue;
                    string root = i == 0 ? "" : string.Join("/", parts.Take(i)) + "/";
                    var obj = Json.Obj(Json.Parse(ReadEntry(entry, 16 * 1024 * 1024)));
                    if (obj == null) throw new IOException("完整客户端版本清单 JSON 格式无效：" + entry.FullName);
                    string declaredId = Json.Str(obj.ContainsKey("id") ? obj["id"] : null);
                    if (!string.Equals(declaredId, id, StringComparison.OrdinalIgnoreCase))
                        throw new IOException("完整客户端版本目录与清单 ID 不一致：" + entry.FullName);
                    string mc = Json.Str(Pel.VersionBranding.Read(obj, Pel.VersionBranding.Minecraft));
                    if (string.IsNullOrWhiteSpace(mc)) mc = Json.Str(obj.ContainsKey("inheritsFrom") ? obj["inheritsFrom"] : null, id);
                    string loader = Json.Str(Pel.VersionBranding.Read(obj, Pel.VersionBranding.Loader), "vanilla");
                    string loaderVersion = Json.Str(Pel.VersionBranding.Read(obj, Pel.VersionBranding.LoaderVersion));
                    var candidate = new ClientVersionInfo { Id = id, Minecraft = mc, Loader = loader, LoaderVersion = loaderVersion, JsonEntry = entry.FullName.Replace('\\', '/') };
                    if (!groups.TryGetValue(root, out var versions)) groups[root] = versions = new List<ClientVersionInfo>();
                    if (versions.Any(v => string.Equals(v.Id, id, StringComparison.OrdinalIgnoreCase)))
                        throw new IOException("完整客户端重复包含版本 ID：" + id);
                    versions.Add(candidate);
                }
            }
            if (groups.Count == 0) return null;
            if (groups.Count > 1) throw new IOException("ZIP 中发现多个彼此独立的完整游戏根目录，无法唯一确定导入目标");
            var chosen = groups.Single();
            var ordered = chosen.Value.OrderBy(v => v.Id, StringComparer.OrdinalIgnoreCase).ToList();
            return new ImportInfo
            {
                Format = "client", Name = "完整客户端（" + ordered.Count + " 个版本）", BaseFolder = chosen.Key,
                Minecraft = ordered.Count == 1 ? ordered[0].Minecraft : null,
                Loader = ordered.Count == 1 && ordered[0].Loader != "vanilla" ? ordered[0].Loader : null,
                LoaderVersion = ordered.Count == 1 ? ordered[0].LoaderVersion : null,
                FileCount = ordered.Count, ClientVersions = ordered,
            };
        }

        private static void EnsureEmptyClientTarget(string gameDir)
        {
            if (string.IsNullOrWhiteSpace(gameDir)) throw new IOException("请先选择一个空的游戏目录用于导入完整客户端");
            string full = Store.NormalizeMcDir(gameDir);
            if (!Directory.Exists(full)) Directory.CreateDirectory(full);
            var info = new DirectoryInfo(full);
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("完整客户端目标目录不能是链接或重解析点");
            if (Directory.EnumerateFileSystemEntries(full).Any()) throw new IOException("完整客户端只能导入到空游戏目录；目录中仍有文件，未做任何修改");
        }

        private static void RejectNonEmptyRequestedClientTarget(string requested)
        {
            // Validate the exact folder selected for import, not a child directory.
            if (string.IsNullOrWhiteSpace(requested)) return;
            string full = Path.GetFullPath(requested.Trim());
            if (File.Exists(full)) throw new IOException("完整客户端目标必须是空文件夹；所选路径是一个文件，未做任何修改");
            if (!Directory.Exists(full)) return;
            var info = new DirectoryInfo(full);
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("完整客户端目标目录不能是链接或重解析点");
            if (Directory.EnumerateFileSystemEntries(full).Any())
                throw new IOException("完整客户端只能导入到空游戏目录；目录中仍有文件，未做任何修改");
        }

        private static void ReleaseClientRoot(string path) { lock (Gate) ReservedClientRoots.Remove(path); }

        private static async Task<Dictionary<string, object>> RunCompleteClientImport(string staged, ImportInfo info, string gameDir,
            Action<InstallProgress> tick)
        {
            string target = Store.NormalizeMcDir(gameDir);
            string parent = Path.GetDirectoryName(target);
            string token = Guid.NewGuid().ToString("N");
            string extracted = Path.Combine(parent, ".pel-client-import-" + token);
            string backup = Path.Combine(parent, ".pel-client-empty-" + token);
            bool targetMoved = false, published = false;
            var records = new List<string>();
            Settings settings = Store.LoadSettings();
            List<string> previousDirs = new List<string>(settings.GameDirs ?? new List<string>());
            string previousLast = settings.LastGameInstallDir;
            try
            {
                EnsureEmptyClientTarget(target);
                Directory.CreateDirectory(extracted);
                tick(new InstallProgress { Phase = "安全解压完整客户端文件" });
                ModpackInstaller.ExtractFullClientArchive(staged, extracted, info.BaseFolder, Tasks.Token, bytes =>
                    tick(new InstallProgress { Phase = "解压完整客户端", Bytes = bytes }));
                Tasks.ThrowIfCancelled();
                var extractedVersions = new List<ClientVersionInfo>();
                foreach (var expected in info.ClientVersions)
                {
                    string json = Path.Combine(extracted, "versions", expected.Id, expected.Id + ".json");
                    if (!File.Exists(json)) throw new IOException("客户端导出缺少版本文件：" + expected.JsonEntry);
                    var data = Json.Obj(Json.Parse(File.ReadAllText(json, Encoding.UTF8)));
                    if (data == null || !string.Equals(Json.Str(data.ContainsKey("id") ? data["id"] : null), expected.Id, StringComparison.OrdinalIgnoreCase))
                        throw new IOException("完整客户端版本 JSON 与预检不一致：" + expected.Id);
                    extractedVersions.Add(expected);
                }
                if (extractedVersions.Count == 0) throw new IOException("完整客户端中没有可登记的版本");
                Tasks.ThrowIfCancelled();
                EnsureEmptyClientTarget(target);
                // Move the existing empty directory aside, then atomically move the staged
                // game root into place. If publication fails, restore the empty directory.
                Directory.Move(target, backup);
                targetMoved = true;
                try { Directory.Move(extracted, target); published = true; }
                catch { if (!Directory.Exists(target) && Directory.Exists(backup)) { Directory.Move(backup, target); targetMoved = false; } throw; }

                using (Store.UseGameDir(target))
                {
                    settings = Store.LoadSettings();
                    if (settings.GameDirs == null) settings.GameDirs = new List<string>();
                    if (!settings.GameDirs.Any(x => string.Equals(Store.NormalizeMcDir(x), target, StringComparison.OrdinalIgnoreCase))) settings.GameDirs.Add(target);
                    settings.LastGameInstallDir = target;
                    foreach (var version in extractedVersions)
                    {
                        string jsonPath = Path.Combine(target, "versions", version.Id, version.Id + ".json");
                        var data = Json.Obj(Json.Parse(File.ReadAllText(jsonPath, Encoding.UTF8)));
                        string loader = string.IsNullOrWhiteSpace(version.Loader) ? "vanilla" : version.Loader;
                        // Record before Add: if persistence throws after mutating the cache,
                        // rollback must still remove this ID from the per-root catalog.
                        records.Add(version.Id);
                        Instances.Add(new InstanceRecord { Id = version.Id, Name = version.Id, Mc = version.Minecraft,
                            Loader = loader, LoaderVersion = version.LoaderVersion ?? "", GameDir = target,
                            CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() });
                    }
                    Store.SaveSettings(settings);
                    tick(new InstallProgress { Phase = "完整客户端已登记（" + records.Count + " 个版本）", OverallPercent = 100 });
                }
                try { if (Directory.Exists(backup)) Directory.Delete(backup, true); } catch { }
                targetMoved = false;
                return new Dictionary<string, object> { { "format", "client" }, { "gameDir", target }, { "versions", records.ToArray() } };
            }
            catch
            {
                using (Store.UseGameDir(target))
                {
                    foreach (string id in records) try { Instances.Remove(id); } catch { }
                }
                if (published && Directory.Exists(target))
                {
                    try { Directory.Move(target, extracted); } catch { }
                }
                if (targetMoved && Directory.Exists(backup) && !Directory.Exists(target))
                    try { Directory.Move(backup, target); } catch { }
                settings.GameDirs = previousDirs; settings.LastGameInstallDir = previousLast;
                try { Store.SaveSettings(settings); } catch { }
                throw;
            }
            finally
            {
                try { if (Directory.Exists(extracted)) Directory.Delete(extracted, true); } catch { }
                // Never delete the backup in finally: if rollback itself cannot restore the
                // original empty target, retaining the uniquely named backup is safer than
                // silently removing the directory the user selected.
                TryDeleteFile(staged);
                ReleaseClientRoot(target.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            }
        }

        private static void ExtractImportContent(string archive, string dir, ImportInfo info, Job job)
        {
            ModpackInstaller.ExtractCurseForgeOverrides(archive, dir, info.ContentRoot ?? info.OverrideRoot, job);
            foreach (var addon in info.McbbsAddons)
            {
                job?.Pump();
                string path = ModpackContentPath.Resolve(dir, addon.Key);
                if (!string.Equals(U.FileSha1(path), addon.Value, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("MCBBS 内置文件 SHA-1 校验失败：" + addon.Key);
            }
        }

        private static void ReadMcbbsFiles(ImportInfo info, Dictionary<string, object> root, string archive)
        {
            info.ContentRoot = info.BaseFolder + "overrides";
            var remote = new HashSet<string>(StringComparer.Ordinal);
            void AddRemote(Dictionary<string, object> item)
            {
                long project = Json.Long(Json.Pick(item, "projectID")), file = Json.Long(Json.Pick(item, "fileID"));
                if (project <= 0 || file <= 0) throw new IOException("MCBBS curse 文件缺少有效的 projectID 或 fileID");
                if (!remote.Add(project + "/" + file)) return;
                if (remote.Count > 10000) throw new IOException("MCBBS 远程文件数量超过安全上限");
                info.CurseFiles.Add(item);
            }

            using var zip = ZipFile.OpenRead(archive);
            var entries = new HashSet<string>(zip.Entries.Select(e => e.FullName.Replace('\\', '/')), StringComparer.OrdinalIgnoreCase);
            // Legacy overrides-only packs omit files entirely. A malformed list is not an empty list.
            if (root.TryGetValue("files", out var files) && !(files is System.Collections.IList))
                throw new IOException("MCBBS files 文件清单格式错误");
            foreach (var raw in Json.Arr(files))
            {
                var item = Json.Obj(raw);
                string type = Json.Str(Json.Pick(item, "type"), "").ToLowerInvariant();
                if (type == "curse")
                {
                    if (Json.Bool(Json.Pick(item, "required"), true)) AddRemote(item);
                    continue;
                }
                if (type != "addon") throw new IOException("MCBBS 文件类型缺失或不支持：" + type);
                string path = Json.Str(Json.Pick(item, "path"), "").Replace('\\', '/');
                ModpackInstaller.ValidateRelativePath(path);
                string hash = Json.Str(Json.Pick(item, "hash"), "");
                if (hash.Length != 40 || !hash.All(Uri.IsHexDigit))
                    throw new IOException("MCBBS 文件缺少有效 SHA-1：" + path);
                if (!entries.Contains(info.ContentRoot + "/" + path))
                    throw new IOException("MCBBS 压缩包缺少内置文件：" + path + "。请导入包含完整 overrides 的离线包。");
                if (info.McbbsAddons.TryGetValue(path, out var prior) && !string.Equals(prior, hash, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("MCBBS 同一文件声明了不同的 SHA-1：" + path);
                info.McbbsAddons[path] = hash;
            }

            // A dual-format export can list additional remote files in the sibling CF manifest.
            var companion = info.SelectedManifest == "mcbbs.packmeta" ? zip.GetEntry(info.BaseFolder + "manifest.json") : null;
            if (companion != null)
            {
                var cf = Json.Obj(Json.Parse(ReadEntry(companion, 16 * 1024 * 1024)));
                if (cf != null && !cf.ContainsKey("addons") && Json.Str(Json.Pick(cf, "manifestType")) == "minecraftModpack")
                {
                    var other = ReadCurseForgeInfo(cf);
                    if (other.CurseFiles.Count > 0 && (other.Minecraft != info.Minecraft ||
                        (!string.IsNullOrEmpty(other.Loader) && (other.Loader != info.Loader || other.LoaderVersion != info.LoaderVersion))))
                        throw new IOException("MCBBS 与 CurseForge 清单的游戏版本或加载器不一致");
                    foreach (var item in other.CurseFiles)
                        if (Json.Bool(Json.Pick(item, "required"), true)) AddRemote(item);
                }
            }
            info.FileCount = info.McbbsAddons.Count + info.CurseFiles.Count;
        }

        private static ImportInfo ReadMcbbsInfo(Dictionary<string, object> root, string marker)
        {
            var addonList = Json.Arr(root.ContainsKey("addons") ? root["addons"] : null).Select(Json.Obj).Where(x => x != null).ToList();
            var addons = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in addonList)
            {
                string key = Json.Str(item.ContainsKey("id") ? item["id"] : null);
                string value = Json.Str(item.ContainsKey("version") ? item["version"] : null);
                if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(value))
                    throw new IOException("MCBBS addons 中有组件缺少 id 或 version，不能安全安装");
                if (!new[] { "game", "forge", "neoforge", "fabric", "quilt" }.Contains(key, StringComparer.OrdinalIgnoreCase))
                    throw new IOException("MCBBS 清单包含 PEL 当前未映射的必要组件：" + key);
                if (addons.ContainsKey(key)) throw new IOException("MCBBS 清单重复声明组件：" + key);
                addons[key] = value;
            }
            string mc = addons.ContainsKey("game") ? addons["game"] : null;
            if (string.IsNullOrWhiteSpace(mc)) throw new IOException("MCBBS 清单缺少必要组件 addons.game（Minecraft 版本）");
            var loaders = new[] { "forge", "neoforge", "fabric", "quilt" }.Where(addons.ContainsKey).ToList();
            if (loaders.Count > 1) throw new IOException("MCBBS 清单声明了多个加载器，无法安全确定安装方式：" + string.Join(", ", loaders));
            string kind = loaders.SingleOrDefault();
            return new ImportInfo { Format = "mcbbs", Name = Json.Str(Json.Pick(root, "name"), "MCBBS 整合包"),
                Version = Json.Str(Json.Pick(root, "version")), Minecraft = mc, Loader = kind, LoaderVersion = kind == null ? "" : addons[kind] };
        }

        private static ImportInfo ReadHmclInfo(Dictionary<string, object> root)
        {
            string mc = Json.Str(root.ContainsKey("gameVersion") ? root["gameVersion"] : null);
            if (string.IsNullOrWhiteSpace(mc)) throw new IOException("HMCL modpack.json 缺少必要字段 gameVersion");
            return new ImportInfo { Format = "hmcl", Name = Json.Str(root.ContainsKey("name") ? root["name"] : null, "HMCL 整合包"), Version = Json.Str(root.ContainsKey("version") ? root["version"] : null), Minecraft = mc };
        }

        private static ImportInfo ReadMultiMcInfo(Dictionary<string, object> root, string instanceCfg)
        {
            if (string.IsNullOrWhiteSpace(instanceCfg)) throw new IOException("MultiMC 包缺少 instance.cfg");
            var components = Json.Arr(root.ContainsKey("components") ? root["components"] : null).Select(Json.Obj).Where(x => x != null).ToList();
            string mc = null, loader = null, loaderVersion = null;
            foreach (var component in components)
            {
                string uid = Json.Str(component.ContainsKey("uid") ? component["uid"] : null);
                string version = Json.Str(component.ContainsKey("version") ? component["version"] : null);
                if (string.IsNullOrWhiteSpace(uid)) throw new IOException("MultiMC 组件缺少 uid");
                if (uid == "net.fabricmc.intermediary" || uid.StartsWith("org.lwjgl", StringComparison.OrdinalIgnoreCase)) continue;
                if (string.IsNullOrWhiteSpace(version)) throw new IOException("MultiMC 组件缺少版本：" + uid);
                if (uid == "net.minecraft") mc = version;
                else if (uid == "net.minecraftforge") { loader = UniqueComponentLoader(loader, "forge", uid); loaderVersion = version; }
                else if (uid == "net.neoforged") { loader = UniqueComponentLoader(loader, "neoforge", uid); loaderVersion = version; }
                else if (uid == "net.fabricmc.fabric-loader") { loader = UniqueComponentLoader(loader, "fabric", uid); loaderVersion = version; }
                else if (uid == "org.quiltmc.quilt-loader") { loader = UniqueComponentLoader(loader, "quilt", uid); loaderVersion = version; }
                else throw new IOException("MultiMC 清单包含 PEL 无法映射的必要组件：" + uid);
            }
            if (string.IsNullOrWhiteSpace(mc)) throw new IOException("MultiMC 清单缺少必要组件 net.minecraft");
            string name = instanceCfg.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).Select(line => line.Trim())
                .Where(line => line.StartsWith("name=", StringComparison.OrdinalIgnoreCase)).Select(line => line.Substring(5).Trim()).FirstOrDefault();
            return new ImportInfo { Format = "multimc", Name = string.IsNullOrWhiteSpace(name) ? "MultiMC 整合包" : name, Minecraft = mc, Loader = loader, LoaderVersion = loaderVersion };
        }

        private static string UniqueComponentLoader(string existing, string candidate, string uid)
        {
            if (existing != null) throw new IOException("MultiMC 包声明多个加载器组件，无法确定安装方式：" + uid);
            return candidate;
        }

        private static ImportInfo ReadModrinthInfo(Dictionary<string, object> root)
        {
            if (!string.Equals(Json.Str(root.ContainsKey("formatVersion") ? root["formatVersion"] : null), "1", StringComparison.Ordinal)
                && Json.Long(root.ContainsKey("formatVersion") ? root["formatVersion"] : null) != 1)
                throw new IOException("不支持此 Modrinth 整合包索引版本");
            if (!root.TryGetValue("files", out var files) || !(files is System.Collections.IList))
                throw new IOException("Modrinth 整合包索引缺少 files 数组或格式错误，已停止导入");
            var deps = Json.Obj(root.ContainsKey("dependencies") ? root["dependencies"] : null);
            string mc = Json.Str(deps != null && deps.ContainsKey("minecraft") ? deps["minecraft"] : null);
            if (string.IsNullOrWhiteSpace(mc)) throw new IOException("Modrinth 整合包没有指定 Minecraft 版本");
            string[] loaders = { "fabric-loader", "quilt-loader", "forge", "neoforge" };
            var found = loaders.Where(k => !string.IsNullOrWhiteSpace(Json.Str(deps != null && deps.ContainsKey(k) ? deps[k] : null))).ToList();
            if (found.Count > 1) throw new IOException("整合包声明了多个加载器，无法安全确定安装方式");
            string loader = found.Count == 0 ? null : found[0] == "fabric-loader" ? "fabric"
                : found[0] == "quilt-loader" ? "quilt" : found[0];
            string loaderVersion = found.Count == 0 ? "" : Json.Str(deps[found[0]]);
            return new ImportInfo
            {
                Format = "mrpack", Name = Json.Str(root.ContainsKey("name") ? root["name"] : null, "Modrinth 整合包"),
                Version = Json.Str(root.ContainsKey("versionId") ? root["versionId"] : null),
                Minecraft = mc, Loader = loader, LoaderVersion = loaderVersion,
            };
        }

        private static ImportInfo ReadCurseForgeInfo(Dictionary<string, object> root)
        {
            string manifestType = Json.Str(root.ContainsKey("manifestType") ? root["manifestType"] : null);
            if (!string.Equals(manifestType, "minecraftModpack", StringComparison.OrdinalIgnoreCase)
                || Json.Long(root.ContainsKey("manifestVersion") ? root["manifestVersion"] : null) != 1)
                throw new IOException("CurseForge manifestType 不是 minecraftModpack");
            var minecraft = Json.Obj(root.ContainsKey("minecraft") ? root["minecraft"] : null);
            string mc = Json.Str(minecraft != null && minecraft.ContainsKey("version") ? minecraft["version"] : null);
            if (string.IsNullOrWhiteSpace(mc)) throw new IOException("CurseForge 整合包没有指定 Minecraft 版本");
            object[] loaderItems = Json.Arr(minecraft != null && minecraft.ContainsKey("modLoaders") ? minecraft["modLoaders"] : null);
            var primaries = new List<string>();
            foreach (object raw in loaderItems)
            {
                var item = Json.Obj(raw);
                string loaderId = Json.Str(item != null && item.ContainsKey("id") ? item["id"] : null);
                if (!string.IsNullOrWhiteSpace(loaderId) && item != null && Json.Bool(item.ContainsKey("primary") ? item["primary"] : null)) primaries.Add(loaderId);
            }
            var candidates = primaries.Count > 0 ? primaries : loaderItems.Select(raw => Json.Str(Json.Obj(raw) != null && Json.Obj(raw).ContainsKey("id") ? Json.Obj(raw)["id"] : null)).Where(x => !string.IsNullOrWhiteSpace(x)).ToList();
            if (candidates.Count > 1) throw new IOException("CurseForge manifest 指定了多个加载器，无法安全确定安装方式");
            string loader = null, loaderVersion = "";
            if (candidates.Count == 1)
            {
                string loaderId = candidates[0];
                int dash = loaderId.IndexOf('-');
                if (dash <= 0 || dash == loaderId.Length - 1) throw new IOException("CurseForge 加载器 ID 格式无效：" + loaderId);
                string prefix = loaderId.Substring(0, dash).ToLowerInvariant();
                if (prefix != "fabric" && prefix != "quilt" && prefix != "forge" && prefix != "neoforge")
                    throw new IOException("暂不支持 CurseForge 加载器：" + prefix);
                loader = prefix;
                loaderVersion = loaderId.Substring(dash + 1);
            }
            var files = new List<Dictionary<string, object>>();
            if (!root.TryGetValue("files", out var fileList) || !(fileList is System.Collections.IList))
                throw new IOException("CurseForge manifest 缺少 files 数组或格式错误");
            foreach (object raw in Json.Arr(fileList))
            {
                var item = Json.Obj(raw);
                if (item == null) throw new IOException("CurseForge manifest 文件清单格式错误");
                files.Add(item);
                if (files.Count > 10000) throw new IOException("整合包需要的 CurseForge 文件数量超过安全上限");
            }
            string name = Json.Str(root.ContainsKey("name") ? root["name"] : null, "CurseForge 整合包");
            return new ImportInfo
            {
                Format = "curseforge", Name = name, Version = Json.Str(root.ContainsKey("version") ? root["version"] : null),
                Minecraft = mc, Loader = loader, LoaderVersion = loaderVersion,
                OverrideRoot = Json.Str(root.ContainsKey("overrides") ? root["overrides"] : null, "overrides"), CurseFiles = files,
            };
        }

        private static int CountModrinthFiles(string path, string baseFolder)
        {
            string text = ReadArchiveEntry(path, (baseFolder ?? "") + "modrinth.index.json", 16 * 1024 * 1024);
            var root = Json.Obj(Json.Parse(text));
            return Json.Arr(root != null && root.ContainsKey("files") ? root["files"] : null).Length;
        }

        private static string ValidateName(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) throw new InvalidOperationException("请输入整合包实例名称");
            string name = value.Trim();
            if (name.Length > 80 || name == "." || name == ".." || name.EndsWith(".", StringComparison.Ordinal)
                || name.EndsWith(" ", StringComparison.Ordinal) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
                || name.IndexOf('/') >= 0 || name.IndexOf('\\') >= 0)
                throw new InvalidOperationException("实例名称无效：最多 80 个字符，不能包含路径分隔符或以空格、句点结尾");
            string stem = name.Split('.')[0].TrimEnd(' ', '.').ToUpperInvariant();
            string[] reserved = { "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9" };
            if (reserved.Contains(stem)) throw new InvalidOperationException("实例名称不能使用 Windows 保留设备名");
            VersionLifecycle.RequireInstanceTarget(Store.McDir, name);
            return name;
        }

        private static void EnsureNameAvailable(string id)
        {
            if (Directory.Exists(Store.VersionDir(Store.LoadSettings(), id)) || Instances.Find(id) != null
                || Store.ListInstalled(Store.LoadSettings()).Any(v => string.Equals(Json.Str(v.ContainsKey("id") ? v["id"] : null), id, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("不可与现有游戏实例重名：" + id);
        }

        private static void ReleaseName(string id) { lock (Gate) ReservedNames.Remove(id); }

        private static void ValidateLeafFileName(string name)
        {
            if (string.IsNullOrWhiteSpace(name) || name.EndsWith(".", StringComparison.Ordinal)
                || name.EndsWith(" ", StringComparison.Ordinal) || Path.GetFileName(name) != name
                || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.IndexOf('/') >= 0 || name.IndexOf('\\') >= 0)
                throw new IOException("CurseForge API 返回了无效的模组文件名");
            string stem = name.Split('.')[0].TrimEnd(' ').ToUpperInvariant();
            if (stem == "CON" || stem == "PRN" || stem == "AUX" || stem == "NUL" || stem == "CONIN$" || stem == "CONOUT$"
                || (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal))
                    && "123456789¹²³".IndexOf(stem[3]) >= 0))
                throw new IOException("CurseForge 文件名使用了 Windows 保留设备名");
        }

        private static bool HasCurseForgeKey()
        {
            try { return !string.IsNullOrWhiteSpace(ReadCurseForgeKey()); } catch { return false; }
        }

        // 地图、资源搜索和整合包共用同一套选择逻辑。前端只接收状态，不接收密钥。
        internal static string ReadCurseForgeApiKeyForSearch()
        {
            try { return ReadCurseForgeKey(); } catch { return ""; }
        }

        // KeyOverride / SuppressEmbeddedKey 仅供自动化测试使用，不暴露给界面：
        // 测试要固定"有 key / 无 key"两种场景，否则内置 key 会把镜像路径的用例带到官方路径。
        internal static volatile string KeyOverride;
        internal static volatile bool SuppressEmbeddedKey;
        internal static volatile bool DisableSameSourceRetryForTests;

        private static readonly Lazy<string> BuiltInCurseForgeKey = new Lazy<string>(() =>
        {
            using var stream = typeof(ModpackImportService).Assembly.GetManifestResourceStream("curseforge-default.gz");
            if (stream == null) return "";
            using var compressed = new GZipStream(stream, CompressionMode.Decompress);
            using var reader = new StreamReader(compressed, Encoding.UTF8);
            return reader.ReadToEnd();
        });

        private static string ReadCurseForgeKey()
        {
            if (!string.IsNullOrWhiteSpace(KeyOverride)) return KeyOverride;
            if (SuppressEmbeddedKey) return "";
            string personal = LocalApiKeys.CurseForge.Read();
            return string.IsNullOrWhiteSpace(personal) ? BuiltInCurseForgeKey.Value : personal;
        }

        private static void TryDeleteFile(string path) { try { if (!string.IsNullOrEmpty(path) && File.Exists(path)) File.Delete(path); } catch { } }
    }
}
