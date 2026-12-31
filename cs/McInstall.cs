using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Pel
{
    internal sealed class InstallProgress
    {
        public string Phase = "";
        public string PendingFiles = "";
        public string DeploymentStatus = "";
        public int DeploymentSeconds;
        public bool DeploymentFinalizing;
        public bool BedrockRetryAttempted;
        public string Destination;
        public int Done;
        public int Total;
        public int Failed;
        public long Bytes;
        public long TotalBytes;
        public bool ByteTotalExact;
        internal Geode.Core.TaskProgress EtaDownload;
        public double OverallPercent = -1;
        public double Fraction
        {
            get { return Math.Max(0, Math.Min(1, TotalBytes > 0 && Total <= 1
                ? Bytes / (double)TotalBytes : Total > 0 ? Done / (double)Total : 0)); }
        }
    }

    /// <summary>安装一个版本所需的全部文件：本体 + 库 + natives + 资源</summary>
    internal static class Installer
    {
        private static int DownloadThreadCount
        {
            get { return Math.Max(1, Math.Min(64, Store.LoadSettings().DownloadThreads)); }
        }

        private const string AssetBase = "https://resources.download.minecraft.net";

        public static Task<Dictionary<string, object>> InstallAsync(string want, Settings s, OsCtx ctx,
            Action<InstallProgress> report, bool skipAssets = false)
        { return ProcessAsync(want, s, ctx, report, skipAssets, false, Tasks.Token); }

        internal static Task<Dictionary<string, object>> RepairLaunchFilesAsync(string want, Settings s, OsCtx ctx,
            Action<InstallProgress> report)
            => ProcessAsync(want, s, ctx, report, false, false, Tasks.Token, true);

        public static Task<Dictionary<string, object>> CheckAsync(string want, Settings s, OsCtx ctx, Action<InstallProgress> report,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            // Do not resolve absent parent metadata through the network during inspection.
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string current = want;
            while (!string.IsNullOrEmpty(current))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!visited.Add(current)) throw new InvalidDataException("版本配置的继承链出现循环");
                string path = Path.Combine(Store.VersionDir(s, current), current + ".json");
                Dictionary<string, object> raw = null;
                if (File.Exists(path))
                {
                    string text = File.ReadAllText(path);
                    try { raw = Json.Obj(Json.Parse(text)); } catch { }
                }
                if (raw == null || !raw.ContainsKey("id"))
                    return Task.FromResult(new Dictionary<string, object> { { "missing", 1 } });
                current = Json.Str(Json.Pick(raw, "inheritsFrom"));
            }
            return ProcessAsync(want, s, ctx, report, false, true, cancellationToken, true);
        }

        private static async Task<Dictionary<string, object>> ProcessAsync(string want, Settings s, OsCtx ctx,
            Action<InstallProgress> report, bool skipAssets, bool checkOnly, CancellationToken ct, bool launchRepair = false)
        {
            using var performance = Geode.Core.DownloadPerformance.Measure(checkOnly ? "stage.primary-check" : "stage.primary-install");
            var features = new Dictionary<string, object>();
            var vr = await McVersion.ResolveAsync(want).ConfigureAwait(false);
            var data = vr.Data;
            var liteLoader = LiteLoaderSupport.PinnedInProfile(data, !checkOnly);
            var liteLoaderPath = liteLoader == null ? null : LaunchLibrary.ResolvePath(Store.LibrariesDir(s), liteLoader.Relative);
            if (!checkOnly && liteLoader != null)
            {
                report?.Invoke(new InstallProgress { Phase = "下载并校验 LiteLoader" });
                await LiteLoaderSupport.EnsureAsync(liteLoader, Store.LibrariesDir(s), ct).ConfigureAwait(false);
            }
            var id = Json.Str(data["id"]);
            var vdir = Store.VersionDir(s, id);
            if (!checkOnly)
            {
                VersionLifecycle.RequireInstanceDirectory(vdir, id);
                Directory.CreateDirectory(vdir);
            }

            var prog = new InstallProgress { Phase = "写入版本清单" };
            var stats = new Dictionary<string, object> { { "version", id }, { "files", 0 }, { "bytes", 0L }, { "skipped", 0 }, { "missing", 0 } };
            stats["mainClass"] = Json.Str(Json.Pick(data, "mainClass"), "");
            if (checkOnly && LocalVersionIdentity.FromData(data).Loader == "neoforge")
                stats["neoForgeRuntimeMissing"] = Geode.Core.ForgeInstaller.NeedsNeoForgeRuntime(
                    Launcher.PickGameArguments(data, ctx, features), Store.LibrariesDir(s));
            int lastTick = 0;
            var progressSync = new object();
            double stageStart = 0, stageEnd = 2;
            Action publish = () =>
            {
                prog.OverallPercent = stageStart + (stageEnd - stageStart) * prog.Fraction;
                if (report != null) report(prog);
            };
            Action tick = () =>
            {
                lock (progressSync)
                {
                    var now = Environment.TickCount;
                    if (now - lastTick < 300) return;
                    lastTick = now;
                    publish();
                }
            };

            Action<string, int, int> setPhase = (phase, done, total) =>
            {
                ct.ThrowIfCancellationRequested();
                lock (progressSync)
                {
                    prog.Phase = phase;
                    prog.Done = done;
                    prog.Total = total;
                    publish();
                }
            };

            if (!checkOnly)
            {
                setPhase("写入版本清单", 0, 1);
                string profilePath = Path.Combine(vdir, id + ".json");
                string profile = Json.Stringify(vr.Raw);
                if (!File.Exists(profilePath) || !string.Equals(File.ReadAllText(profilePath), profile, StringComparison.Ordinal))
                    File.WriteAllText(profilePath, profile);
            }

            // 1) 游戏本体
            using var clientTiming = Geode.Core.DownloadPerformance.Measure("stage.primary-client");
            stageStart = 2; stageEnd = 22;
            long clientSize = 0;
            string clientUrl = null, clientSha1 = null;
            var clientSrc = vr.ClientFrom != id
                ? (await McVersion.ResolveAsync(vr.ClientFrom).ConfigureAwait(false)).Data
                : data;
            var client = Json.Obj(Json.Pick(clientSrc, "downloads", "client"));
            var jarPath = Store.ClientJar(s, id);
            if (client != null && Json.Str(client.ContainsKey("url") ? client["url"] : null) != null)
            {
                clientSize = Json.Long(client.ContainsKey("size") ? client["size"] : null);
                clientUrl = Json.Str(client["url"]);
                clientSha1 = Json.Str(client.ContainsKey("sha1") ? client["sha1"] : null);
                prog.TotalBytes = clientSize;
                prog.ByteTotalExact = clientSize > 0;
                setPhase("检查游戏本体", 0, 1);
                bool clientMissing = !Geode.Core.FileTransfer.IsUsable(jarPath, Json.Str(Json.Pick(client, "sha1")), Json.Long(Json.Pick(client, "size")));
                if (clientMissing && !checkOnly && vr.ClientFrom != id)
                {
                    string baseJar = Store.ClientJar(s, vr.ClientFrom);
                    if (Geode.Core.FileTransfer.IsUsable(baseJar, Json.Str(Json.Pick(client, "sha1")), Json.Long(Json.Pick(client, "size"))))
                    {
                        InstallationRollback.TrackDownload(jarPath);
                        File.Copy(baseJar, jarPath, true);
                        clientMissing = false;
                    }
                }
                if (clientMissing) stats["missing"] = Json.Long(stats["missing"]) + 1;
                if (clientMissing && !checkOnly)
                    setPhase("补全游戏本体", 0, 1);
                if (checkOnly)
                {
                    stats["files"] = Json.Long(stats["files"]) + 1;
                    if (!clientMissing) stats["skipped"] = Json.Long(stats["skipped"]) + 1;
                }
                if (!clientMissing) clientUrl = null;
            }
            else if (!File.Exists(jarPath) || new FileInfo(jarPath).Length == 0)
            {
                if (!checkOnly) throw new IOException("缺少实例自己的游戏核心：" + id);
                stats["missing"] = Json.Long(stats["missing"]) + 1;
            }

            // 2) 库 + natives
            clientTiming.Dispose();
            using var libraryScanTiming = Geode.Core.DownloadPerformance.Measure("stage.primary-library-scan");
            var libJobs = new List<LibJob>();
            var nativeJobs = new List<LibJob>();
            var effectiveLibraries = McVersion.RuntimeLibraries(data, ctx, features);
            var loaderIdentity = launchRepair ? LocalVersionIdentity.FromData(data) : null;
            stats["fabricLoader"] = "";
            foreach (var raw in effectiveLibraries)
            {
                var name = Json.Str(Json.Pick(raw, "name"));
                var runtime = LaunchLibrary.FromMetadata(raw, Store.LibrariesDir(s));
                // Generated Forge/NeoForge clients are rebuilt by the loader's
                // processors, not fetched as generic Maven libraries.
                if (runtime != null && !Geode.Core.ForgeInstaller.IsGeneratedClient(loaderIdentity, runtime))
                {
                    if (InstanceService.IsFabricLoaderCoordinate(runtime.Coordinate)) stats["fabricLoader"] = runtime.Coordinate;
                    libJobs.Add(new LibJob
                    {
                        Url = runtime.Url,
                        LegacyForgeVersion = string.IsNullOrWhiteSpace(runtime.Url)
                            ? Geode.Core.LegacyForgeRuntime.Identify(name, runtime.Relative) : null,
                        Dest = runtime.Path, Size = runtime.Size, Sha1 = runtime.Sha1,
                        FabricLoader = InstanceService.IsFabricLoaderCoordinate(runtime.Coordinate),
                    });
                }

                var classifier = Rules.NativeClassifier(raw, ctx);
                if (classifier != null)
                {
                    var nat = Json.Obj(Json.Pick(raw, "downloads", "classifiers", classifier));
                    var natUrl = Json.Str(nat != null ? (nat.ContainsKey("url") ? nat["url"] : null) : null);
                    if (nat != null)
                    {
                        string relative = LaunchLibrary.RelativePath(name, nat, name + ":" + classifier);
                        if (relative == null) continue;
                        nativeJobs.Add(new LibJob
                        {
                            Url = natUrl,
                            Dest = LaunchLibrary.ResolvePath(Store.LibrariesDir(s), relative),
                            Size = Json.Long(nat.ContainsKey("size") ? nat["size"] : null),
                            Sha1 = Json.Str(nat.ContainsKey("sha1") ? nat["sha1"] : null),
                        });
                    }
                }
            }

            // Forge's install_profile.json contains bootstrap modules that are
            // intentionally absent from version.json (fmlcore, language modules,
            // and the universal Forge jar). BootstrapLauncher discovers these
            // from libraries/ at runtime, so include them in install/check plans
            // without adding them to the Java classpath.
            foreach (var runtime in ForgeRuntimeLibraries(data, Store.LibrariesDir(s)))
                if (!libJobs.Any(existing => string.Equals(existing.Dest, runtime.Dest, StringComparison.OrdinalIgnoreCase)))
                    libJobs.Add(runtime);

            var allLibs = libJobs.Concat(nativeJobs).GroupBy(j => j.Dest, StringComparer.OrdinalIgnoreCase).Select(g => g.First()).ToList();
            var missingLibs = new List<LibJob>();
            int repairableLoaderLibraries = 0;
            stageStart = 22; stageEnd = 28;
            setPhase("检查本地运行库", 0, allLibs.Count);
            foreach (var library in allLibs)
            {
                ct.ThrowIfCancellationRequested();
                if (checkOnly && liteLoaderPath != null && string.Equals(library.Dest, liteLoaderPath, StringComparison.OrdinalIgnoreCase))
                {
                    if (!LiteLoaderSupport.IsVerified(liteLoaderPath, liteLoader)) repairableLoaderLibraries++;
                    setPhase("检查本地运行库", allLibs.IndexOf(library) + 1, allLibs.Count);
                    continue;
                }
                if (!Geode.Core.FileTransfer.IsUsable(library.Dest, library.Sha1, library.Size))
                {
                    if (library.LegacyForgeVersion != null)
                    {
                        if (checkOnly) repairableLoaderLibraries++;
                        else
                        {
                            setPhase("补齐 Forge 运行库 " + library.LegacyForgeVersion, 0, 1);
                            string archive = await Geode.Core.LegacyForgeRuntime.GetInstallerAsync(library.LegacyForgeVersion, ct).ConfigureAwait(false);
                            Geode.Core.LegacyForgeRuntime.Restore(archive, library.LegacyForgeVersion,
                                Store.LibrariesDir(s), library.Sha1, library.Size, ct);
                        }
                    }
                    else if (string.IsNullOrWhiteSpace(library.Url))
                        throw new IOException("安装器提供的本地运行库缺失或校验失败：" + library.Dest
                            + "。该库没有下载地址，请修复或重新安装对应加载器。");
                    else missingLibs.Add(library);
                }
                else if (checkOnly && library.FabricLoader && LaunchDependencies.HasDigest(library.Sha1) &&
                    LaunchDependencies.VerifiedArchiveLacksFabricMain(library.Dest, Json.Str(stats["mainClass"], "")))
                    stats["fabricMainMismatch"] = true;
                if (checkOnly) setPhase("检查本地运行库", allLibs.IndexOf(library) + 1, allLibs.Count);
            }
            stats["missing"] = Json.Long(stats["missing"]) + missingLibs.Count + repairableLoaderLibraries;
            libraryScanTiming.Dispose();
            Geode.Core.DownloadPerformance.Items("plan.primary-library-present",allLibs.Count-missingLibs.Count);
            Geode.Core.DownloadPerformance.Items("plan.primary-library-missing",missingLibs.Count);
            missingLibs.Sort((a, b) => b.Size.CompareTo(a.Size));
            if (!checkOnly)
            {
                stageStart = 28; stageEnd = 98;
                setPhase("正在准备资源清单", 0, 1);
            }

            async Task DownloadMinecraftFiles(List<DownloadWork> files)
            {
                files.Sort((a, b) => b.Size.CompareTo(a.Size));
                if (clientUrl != null)
                    files.Insert(0, new DownloadWork { Url = clientUrl, Dest = jarPath, Size = clientSize,
                        Sha1 = clientSha1, Kind = "游戏本体", Name = Path.GetFileName(jarPath), IsClient = true });
                var pending = new HashSet<DownloadWork>(files);
                using var downloads = CancellationTokenSource.CreateLinkedTokenSource(ct);
                using var tailStalled = new CancellationTokenSource();
                using var parallel = CancellationTokenSource.CreateLinkedTokenSource(downloads.Token, tailStalled.Token);
                const int tailIdleMs = 45000;
                const string phase = "并行补全 Minecraft 文件";
                stageStart = 28; stageEnd = 98;
                prog.Bytes = 0;
                prog.TotalBytes = files.All(f => f.Size > 0) ? files.Sum(f => f.Size) : 0;
                prog.ByteTotalExact = prog.TotalBytes > 0;
                string PendingNames() => pending.Count <= 16
                    ? string.Join("、", pending.Take(3).Select(f => f.Kind + "：" + f.Name))
                        + (pending.Count > 3 ? " 等 " + pending.Count + " 个文件" : "")
                    : "";
                prog.PendingFiles = PendingNames();
                setPhase(phase, 0, files.Count);
                if (pending.Count == 1) tailStalled.CancelAfter(tailIdleMs);
                async Task DownloadOne(DownloadWork file, bool recovery)
                {
                    using var timing = file.IsClient ? Geode.Core.DownloadPerformance.Measure("stage.primary-client-download") : null;
                    long got;
                    long fileBytes = 0, highWater = 0;
                    void Report(long n)
                    {
                        lock (progressSync)
                        {
                            fileBytes += n;
                            prog.Bytes += n;
                            if (fileBytes > highWater)
                            {
                                highWater = fileBytes;
                                if (!recovery && pending.Count == 1 && !tailStalled.IsCancellationRequested)
                                    tailStalled.CancelAfter(tailIdleMs);
                            }
                            tick();
                        }
                    }
                    try
                    {
                        if (recovery)
                            got = await RetryMinecraftTailWithCandidates(file.LibraryCandidates ?? Net.Candidates(file.Url),
                                file.Dest, file.Sha1, file.Size, Report, downloads.Token, 60000).ConfigureAwait(false);
                        else if (file.LibraryCandidates != null)
                            got = await Geode.Core.FileTransfer.DownloadAsync(file.LibraryCandidates, file.Dest, file.Sha1,
                                file.Size, Report, parallel.Token).ConfigureAwait(false);
                        else
                            got = await Net.DownloadAsync(file.Url, file.Dest, file.Size, file.Sha1, Report, parallel.Token).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        lock (progressSync) prog.Bytes -= fileBytes;
                        if (ex is OperationCanceledException)
                        {
                            downloads.Token.ThrowIfCancellationRequested();
                            if (!recovery && tailStalled.IsCancellationRequested)
                                throw new TimeoutException(file.Kind + " " + file.Name + " 下载无进度", ex);
                            throw;
                        }
                        throw new IOException(file.Kind + " " + file.Name + " 下载失败：" + ex.Message, ex);
                    }
                    lock (stats)
                    {
                        stats["files"] = Json.Long(stats["files"]) + 1;
                        if (got == 0) stats["skipped"] = Json.Long(stats["skipped"]) + 1;
                    }
                    lock (progressSync)
                    {
                        pending.Remove(file);
                        int done = files.Count - pending.Count;
                        if (!recovery && !tailStalled.IsCancellationRequested)
                        {
                            if (pending.Count == 1) tailStalled.CancelAfter(tailIdleMs);
                            if (pending.Count == 0) tailStalled.CancelAfter(Timeout.Infinite);
                        }
                        prog.Done = done;
                        prog.PendingFiles = PendingNames();
                        if (done % 25 == 0 || pending.Count <= 16) setPhase(recovery ? "正在逐个补齐失败文件" : phase, done, files.Count);
                    }
                }
                using (Geode.Core.DownloadPerformance.Measure("stage.primary-parallel-library-assets"))
                    await RunWithNetworkRecovery(files, DownloadThreadCount, file => DownloadOne(file, false),
                        file =>
                        {
                            lock (progressSync)
                                setPhase("正在单流补下：" + file.Name, files.Count - pending.Count, files.Count);
                            return DownloadOne(file, true);
                        }, downloads).ConfigureAwait(false);
                setPhase("Minecraft 文件下载完成", files.Count, files.Count);
            }

            async Task<List<DownloadWork>> LibraryWorkAsync()
            {
                var files = new List<DownloadWork>();
                foreach (var j in missingLibs)
                {
                    string sha1 = j.Sha1;
                    if (j.RequireOfficialSha1)
                    {
                        // This supplemental Forge metadata is not embedded in
                        // version.json. Fetch the official Maven checksum before
                        // allowing mirror candidates to participate in the repair.
                        var sidecar = await Net.GetStringAsync(j.Url + ".sha1", 2, ct).ConfigureAwait(false);
                        sha1 = sidecar == null ? "" : sidecar.Trim();
                        if (!LaunchDependencies.HasDigest(sha1))
                            throw new IOException("Forge 运行库官方 SHA-1 无效：" + Path.GetFileName(j.Dest));
                        j.Sha1 = sha1;
                    }
                    files.Add(new DownloadWork
                    {
                        Url = j.Url, Dest = j.Dest, Size = j.Size, Sha1 = sha1, Kind = "运行库", Name = Path.GetFileName(j.Dest),
                        LibraryCandidates = Net.LibraryDownloadCandidates(j.Url, sha1, s.Source),
                    });
                }
                return files;
            }

            // 3) Build the Assets plan first: objects depend on its verified index.
            // The independent client/library/assets file transfers join the same
            // bounded pool after this preflight completes.
            var assetIndexObj = Json.Obj(data.ContainsKey("assetIndex") ? data["assetIndex"] : null);
            if (assetIndexObj != null && !skipAssets)
            {
                using var assetsTiming = Geode.Core.DownloadPerformance.Measure("stage.primary-assets");
                var aiId = Json.Str(Json.Pick(assetIndexObj, "id"), Json.Str(Json.Pick(data, "assets"), "legacy"));
                var aiUrl = Json.Str(Json.Pick(assetIndexObj, "url"));
                var sha1 = Json.Str(Json.Pick(assetIndexObj, "sha1"));
                var size = Json.Long(Json.Pick(assetIndexObj, "size"));
                var selected = AssetIndexPaths.Resolve(Path.Combine(Store.AssetsDir(s), "indexes"), aiId, sha1, size);
                if (!selected.Usable)
                {
                    stats["missing"] = Json.Long(stats["missing"]) + 1;
                    if (checkOnly) return stats;
                    selected = await AssetIndexPaths.DownloadAsync(selected, aiUrl, sha1, size, ct).ConfigureAwait(false);
                }
                var index = AssetIndexPaths.ReadVerified(selected.Path);
                if (!checkOnly && !string.Equals(selected.Id, aiId, StringComparison.Ordinal))
                {
                    // Persist the override in this instance, not the inherited parent.
                    AssetIndexPaths.Apply(vr.Raw, assetIndexObj, selected.Id);
                    AssetIndexPaths.WriteProfile(Path.Combine(vdir, id + ".json"), vr.Raw);
                }
                aiId = selected.Id;

                bool isVirtual = Json.Bool(Json.Pick(index, "virtual"));
                bool mapToResources = Json.Bool(Json.Pick(index, "map_to_resources"));
                string materializationRoot = isVirtual ? Path.Combine(Store.AssetsDir(s), "virtual", aiId)
                    : mapToResources ? Path.Combine(Store.McDir, "resources") : null;
                var logicalPaths = materializationRoot == null ? null : new List<AssetJob>();
                var content = new Dictionary<string, AssetJob>(StringComparer.OrdinalIgnoreCase);
                foreach (var kv in Json.Obj(index["objects"]))
                {
                    var o = Json.Obj(kv.Value);
                    var hash = Json.Str(o["hash"]);
                    if (!content.TryGetValue(hash, out var asset))
                    {
                        asset = new AssetJob
                        {
                            Name = kv.Key,
                            Hash = hash,
                            Url = AssetBase + "/" + hash.Substring(0, 2) + "/" + hash,
                            Dest = Path.Combine(Store.AssetsDir(s), "objects", hash.Substring(0, 2), hash),
                            Size = Json.Long(o["size"]),
                        };
                        content.Add(hash, asset);
                    }
                    // Several logical names can reference this one object. Keep
                    // each target even though only the content is checked/downloaded once.
                    if (logicalPaths != null)
                        logicalPaths.Add(new AssetJob { Name = kv.Key, Hash = asset.Hash, Dest = asset.Dest, Size = asset.Size });
                }
                var jobs = content.Values;
                var missingAssets = new List<AssetJob>();
                if (checkOnly)
                {
                    stageStart = 62; stageEnd = 68;
                    setPhase("检查本地资源文件", 0, jobs.Count);
                }
                int checkedAssets = 0;
                int borrowedAssets = 0;
                using var assetScanTiming = Geode.Core.DownloadPerformance.Measure("stage.primary-asset-scan");
                foreach (var asset in jobs)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!Geode.Core.FileTransfer.IsUsable(asset.Dest, asset.Hash, asset.Size))
                    {
                        // Asset objects are immutable SHA-1-addressed files. If
                        // the target game root already has one, pin and verify it
                        // in place instead of copying hundreds of MB into the
                        // private install workspace only to merge them back.
                        long borrowed = !checkOnly
                            ? Pel.StagedDownloadReuse.TryBorrowAsset(asset.Dest, asset.Hash, asset.Size, ct)
                            : -1;
                        if (borrowed >= 0) borrowedAssets++;
                        else missingAssets.Add(asset);
                    }
                    checkedAssets++;
                    if (checkOnly && (checkedAssets % 25 == 0 || checkedAssets == jobs.Count)) setPhase("检查本地资源文件", checkedAssets, jobs.Count);
                }
                stats["missing"] = Json.Long(stats["missing"]) + missingAssets.Count;
                assetScanTiming.Dispose();
                Geode.Core.DownloadPerformance.Items("plan.primary-asset-present",jobs.Count-missingAssets.Count);
                Geode.Core.DownloadPerformance.Items("plan.primary-asset-missing",missingAssets.Count);
                if (borrowedAssets > 0)
                {
                    Geode.Core.Log.Info("已原地校验并复用 " + borrowedAssets + " 个游戏资源对象，无需复制或下载");
                    Geode.Core.DownloadPerformance.Items("plan.primary-asset-borrowed", borrowedAssets);
                }
                missingAssets.Sort((a, b) => b.Size.CompareTo(a.Size));
                if (!checkOnly)
                {
                    var files = await LibraryWorkAsync().ConfigureAwait(false);
                    files.AddRange(missingAssets.Select(j => new DownloadWork
                    {
                        Url = j.Url, Dest = j.Dest, Size = j.Size, Sha1 = j.Hash, Kind = "资源", Name = j.Name,
                    }));
                    await DownloadMinecraftFiles(files).ConfigureAwait(false);
                }

                if (logicalPaths != null)
                {
                    using var legacyTiming = Geode.Core.DownloadPerformance.Measure("install.legacy-assets-copy");
                    stageStart = 98; stageEnd = 99;
                    setPhase(checkOnly ? "检查 legacy 资源目录" : "生成 legacy 资源目录", 0, logicalPaths.Count);
                    string prefix = Path.GetFullPath(materializationRoot).TrimEnd(Path.DirectorySeparatorChar)
                        + Path.DirectorySeparatorChar;
                    foreach (var job in logicalPaths)
                    {
                        ct.ThrowIfCancellationRequested();
                        string target = Path.GetFullPath(Path.Combine(prefix, job.Name));
                        if (!target.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                            throw new InvalidDataException("旧版资源路径超出资源目录：" + job.Name);
                        if (Geode.Core.FileTransfer.IsUsable(target, job.Hash, job.Size)) continue;
                        if (checkOnly)
                        {
                            stats["missing"] = Json.Long(stats["missing"]) + 1;
                            continue;
                        }
                        Directory.CreateDirectory(Geode.Core.U.IoPath(Path.GetDirectoryName(target)));
                        File.Copy(Geode.Core.U.IoPath(job.Dest), Geode.Core.U.IoPath(target), true);
                    }
                }
            }

            // Versions without an asset index (and callers intentionally skipping
            // Assets, such as loader installation) still run client + Libraries
            // through one bounded parallel phase.
            if (!checkOnly && (assetIndexObj == null || skipAssets))
                await DownloadMinecraftFiles(await LibraryWorkAsync().ConfigureAwait(false)).ConfigureAwait(false);

            // natives must wait for the corresponding libraries, but Assets have no
            // dependency on extraction, so extracting here preserves order and overlaps
            // with the parallel download batches above only when safe.
            if (nativeJobs.Count > 0)
            {
                using var nativeTiming = Geode.Core.DownloadPerformance.Measure("install.primary-natives");
                stageStart = 98; stageEnd = 99;
                setPhase(checkOnly ? "检查原生库解压文件" : "补齐原生库解压文件", 0, 0);
                // Unusable source JARs are already in the download plan.
                var pending = new HashSet<string>(missingLibs.Select(job => job.Dest), StringComparer.OrdinalIgnoreCase);
                if (!checkOnly || !nativeJobs.Any(job => pending.Contains(job.Dest)))
                {
                    int damaged = PrepareNativeFiles(nativeJobs.Select(job => job.Dest), Store.NativesDir(s, id), !checkOnly, ct);
                    if (checkOnly) stats["missing"] = Json.Long(stats["missing"]) + damaged;
                }
            }

            stats["done"] = true;
            stats["bytes"] = prog.Bytes;
            return stats;
        }


        private sealed class LibJob
        {
            public string Url;
            public string LegacyForgeVersion;
            public bool RequireOfficialSha1;
            public bool FabricLoader;
            public string Dest;
            public long Size;
            public string Sha1;
        }

        private static List<LibJob> ForgeRuntimeLibraries(Dictionary<string, object> data, string librariesRoot)
        {
            var result = new List<LibJob>();
            var identity = LocalVersionIdentity.FromData(data);
            if (!string.Equals(identity.Loader, "forge", StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(Json.Str(Json.Pick(data, "mainClass")), "cpw.mods.bootstraplauncher.BootstrapLauncher", StringComparison.Ordinal))
                return result;

            string game = identity.Mc;
            string forgeVersion = identity.LoaderVersion;
            if (!SafeMavenVersion(game) || !SafeMavenVersion(forgeVersion) ||
                Geode.Core.LegacyForgeRuntime.Supports(game + "-" + forgeVersion))
                return result;

            string version = game + "-" + forgeVersion;
            var coordinates = new List<string>
            {
                "net.minecraftforge:fmlcore:" + version,
                "net.minecraftforge:forge:" + version + ":universal",
                "net.minecraftforge:javafmllanguage:" + version,
                "net.minecraftforge:mclanguage:" + version,
            };
            // LowCode was first published with Forge 40.1.41 (MC 1.18.2).
            // A 37.x BootstrapLauncher needs the other four modules, but asking
            // Maven for its nonexistent LowCode SHA-1 aborts both install and repair.
            // Prefer this exact installer's declaration; imported/older instances
            // only have the loader version. Never turn a real 404 into success.
            var declared = Json.Arr(Json.Pick(data, "pelForgeBootstrapModules")).OfType<string>().ToArray();
            string lowCode = "net.minecraftforge:lowcodelanguage:" + version;
            if (coordinates.All(c => declared.Contains(c, StringComparer.Ordinal))
                ? declared.Contains(lowCode, StringComparer.Ordinal)
                : Version.TryParse(forgeVersion.Split('-', '+')[0], out var build) && build >= new Version(40, 1, 41))
                coordinates.Add(lowCode);
            foreach (string coordinate in coordinates)
            {
                var maven = Geode.Core.MavenName.Parse(coordinate);
                if (!maven.IsComplete || maven.Group != "net.minecraftforge" || maven.Extension != "jar")
                    continue;
                string relative = maven.Path;
                result.Add(new LibJob
                {
                    Url = "https://maven.minecraftforge.net/" + relative,
                    Dest = LaunchLibrary.ResolvePath(librariesRoot, relative),
                    Size = -1,
                    RequireOfficialSha1 = true,
                });
            }
            return result;
        }

        private static bool SafeMavenVersion(string value)
        {
            if (string.IsNullOrWhiteSpace(value) || value.Length > 100) return false;
            foreach (char c in value)
                if (!((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') ||
                    c == '.' || c == '_' || c == '-' || c == '+')) return false;
            return true;
        }

        private sealed class AssetJob
        {
            public string Name;
            public string Hash;
            public string Url;
            public string Dest;
            public long Size;
        }

        private sealed class DownloadWork
        {
            public string Url, Dest, Sha1, Kind, Name;
            public string[] LibraryCandidates;
            public bool IsClient;
            public long Size;
        }

        internal static Task<long> RetryMinecraftTail(string url, string dest, string sha1, long size,
            Action<long> progress, CancellationToken ct, int idleMs)
            => RetryMinecraftTailWithCandidates(Net.Candidates(url), dest, sha1, size, progress, ct, idleMs);

        private static async Task<long> RetryMinecraftTailWithCandidates(IEnumerable<string> candidates, string dest, string sha1, long size,
            Action<long> progress, CancellationToken ct, int idleMs)
        {
            using var retry = CancellationTokenSource.CreateLinkedTokenSource(ct);
            retry.CancelAfter(idleMs);
            object sync = new object();
            long bytes = 0, highWater = 0;
            try
            {
                return await Geode.Core.FileTransfer.DownloadSingleStreamAsync(candidates, dest, sha1, size, n =>
                {
                    lock (sync)
                    {
                        bytes += n;
                        // Replaying discarded bytes after a retry is not new progress.
                        if (bytes > highWater && !retry.IsCancellationRequested)
                        {
                            highWater = bytes;
                            retry.CancelAfter(idleMs);
                        }
                    }
                    progress?.Invoke(n);
                }, retry.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException ex) when (!ct.IsCancellationRequested && retry.IsCancellationRequested)
            {
                throw new TimeoutException("单流重试仍无下载进度。可切换下载源后重试，无需清空已下载文件。", ex);
            }
        }

        internal static async Task RunWithNetworkRecovery<T>(List<T> items, int limit, Func<T, Task> primary,
            Func<T, Task> recover, CancellationTokenSource downloads)
        {
            // A few failed tail files should not cancel the siblings or restart
            // the whole batch. If the connection is broadly broken, fail fast.
            const int maxDeferred = 8;
            var deferred = new List<T>();
            var ct = downloads.Token;
            await RunPool(items, limit, async item =>
            {
                try { await primary(item).ConfigureAwait(false); }
                catch (Exception ex) when (Geode.Core.FileTransfer.IsRetryableNetworkFailure(ex))
                {
                    ct.ThrowIfCancellationRequested();
                    lock (deferred)
                    {
                        if (deferred.Count >= maxDeferred) throw;
                        deferred.Add(item);
                    }
                    Geode.Core.Log.Warn("Minecraft 文件下载遇到网络错误，将在并行队列结束后单流补下：" + ex.Message);
                }
            }, ct, downloads.Cancel).ConfigureAwait(false);
            // Recovery is deliberately less aggressive than the primary pool,
            // but it must not be serialized: a large asset batch can have many
            // transient mirror failures, and one-by-one retries turn a short
            // route interruption into minutes of idle network capacity.
            const int recoveryLimit = 8;
            await RunPool(deferred, Math.Min(Math.Max(1, limit), recoveryLimit), recover,
                ct, cancelSiblings: null).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
        }

        private static async Task RunPool<T>(List<T> items, int limit, Func<T, Task> worker,
            CancellationToken ct, Action cancelSiblings)
        {
            using var performance = Geode.Core.DownloadPerformance.Measure("batch.primary-total");
            if (items.Count == 0) return;
            var errors = new List<Exception>();
            using (var sem = new SemaphoreSlim(limit))
            {
                var tasks = items.Select(async item =>
                {
                    bool acquired = false;
                    try
                    {
                        using (Geode.Core.DownloadPerformance.Measure("wait.primary-worker")) await sem.WaitAsync(ct).ConfigureAwait(false);
                        acquired = true;
                        await worker(item).ConfigureAwait(false);
                    }
                    catch (Exception e)
                    {
                        lock (errors) { errors.Add(e); }
                        if (!(e is OperationCanceledException) && cancelSiblings != null) cancelSiblings();
                    }
                    finally { if (acquired) sem.Release(); }
                }).ToArray();
                await Task.WhenAll(tasks).ConfigureAwait(false);
            }
            if (errors.Count > 0)
            {
                var failures = errors.Where(e => !(e is OperationCanceledException)).ToList();
                if (failures.Count > 0) throw new InvalidOperationException(failures.Count + " 个文件下载失败：" + failures[0].Message, failures[0]);
                throw new OperationCanceledException(ct);
            }
        }

        internal static int PrepareNativeFiles(IEnumerable<string> archives, string destDir, bool repair, CancellationToken ct)
        {
            var opened = new List<ZipArchive>();
            var files = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (string archive in archives)
                {
                    ct.ThrowIfCancellationRequested();
                    var zip = ZipFile.OpenRead(Geode.Core.U.IoPath(archive));
                    opened.Add(zip);
                    foreach (var entry in zip.Entries)
                    {
                        var relative = entry.FullName.Replace('\\', '/');
                        if (relative.EndsWith("/") || relative.StartsWith("META-INF/", StringComparison.OrdinalIgnoreCase)) continue;
                        files[LaunchLibrary.ResolvePath(destDir, relative)] = entry;
                    }
                }
                int damaged = 0;
                foreach (var file in files)
                {
                    ct.ThrowIfCancellationRequested();
                    string target = Geode.Core.U.IoPath(file.Key);
                    if (NativeMatches(file.Value, target)) continue;
                    damaged++;
                    if (!repair) continue;
                    using var parent = new Geode.Core.ModpackContentPath.PinnedDirectory(Path.GetDirectoryName(file.Key), create: true);
                    string temp = target + ".pel-" + Guid.NewGuid().ToString("N") + ".tmp";
                    try
                    {
                        using (var input = file.Value.Open())
                        using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write))
                            Geode.Core.TransferMetrics.Copy(input, output);
                        ct.ThrowIfCancellationRequested();
                        if (File.Exists(target))
                        {
                            if ((File.GetAttributes(target) & FileAttributes.ReparsePoint) != 0)
                                throw new IOException("原生库文件路径被重定向，未覆盖：" + file.Key);
                            File.Replace(temp, target, null);
                        }
                        else File.Move(temp, target);
                    }
                    finally { Geode.Core.U.TryDelete(temp); }
                }
                return damaged;
            }
            finally { foreach (var zip in opened) zip.Dispose(); }
        }

        private static bool NativeMatches(ZipArchiveEntry entry, string path)
        {
            if (!File.Exists(path) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0 ||
                new FileInfo(path).Length != entry.Length) return false;
            using (var sha = System.Security.Cryptography.SHA256.Create())
            using (var original = entry.Open())
            using (var local = File.OpenRead(path))
            {
                return sha.ComputeHash(original).SequenceEqual(sha.ComputeHash(local));
            }
        }
    }
}
