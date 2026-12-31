using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;

namespace Geode.Core
{
    public class LibFile
    {
        public string RelPath;
        public string Url;
        public string Sha1;
        public long Size = -1;
    }

    public class NativeExtractRule
    {
        public List<string> Exclude = new List<string>();
    }

    /// <summary>把版本 JSON 展开成「需要下载的文件清单 + 需要解压的 native 清单」。</summary>
    public class InstallPlan
    {
        public VersionMeta Meta;
        public List<LibFile> Files = new List<LibFile>();
        public List<string> NativeJars = new List<string>();
        public NativeExtractRule NativeRule = new NativeExtractRule();
        public string ClientJarUrl;
        public string ClientJarSha1;
        public long ClientJarSize = -1;
        public string ClientJarId;
        public string AssetIndexUrl;
        public string AssetIndexId;
        public bool NeedsAssets;
        public string LoggingFileUrl;
        public string LoggingFileArg;
        public long TotalBytes;

        private static bool IsRemovedLegacyOptional(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return false;
            return name.StartsWith("tv.twitch:", StringComparison.OrdinalIgnoreCase)
                || name.IndexOf("jinput-platform", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        public static InstallPlan Build(VersionMeta meta, out List<string> problems)
        {
            problems = new List<string>();
            var plan = new InstallPlan { Meta = meta };
            var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            var ctx = Pel.OsCtx.Current();
            foreach (object item in meta.MergedLibraries())
            {
                var lib = Json.AsObject(item);
                if (lib == null) continue;

                string nameStr = Json.Str(lib, "name");
                // 1.8.9 / 1.7.10 的客户端元数据还引用 Twitch 和旧版 jinput-platform，
                // Mojang/Forge 早已下架这些 jar，下载会一直 404 并拖垮整个任务。
                // 它们不是启动所必需的，直接跳过并记录，避免旧版本无法安装。
                if (IsRemovedLegacyOptional(nameStr))
                {
                    string notice = "跳过已下架的旧版可选库：" + nameStr;
                    if (!problems.Contains(notice)) problems.Add(notice);
                    continue;
                }
                var maven = MavenName.Parse(nameStr);
                var downloads = Json.Obj(lib, "downloads");
                var runtime = Pel.LaunchLibrary.FromMetadata(lib, Paths.LibrariesDir);
                if (runtime != null && !string.IsNullOrWhiteSpace(runtime.Url))
                {
                    if (seenPaths.Add(runtime.Path))
                    {
                        var file = new LibFile
                        {
                            RelPath = runtime.Relative, Url = runtime.Url, Sha1 = runtime.Sha1, Size = runtime.Size,
                        };
                        plan.Files.Add(file);
                        if (file.Size > 0) plan.TotalBytes += file.Size;
                        // 新版 natives 以 artifact 形式提供（name 中带 natives-xxx 分类器），
                        // 需要额外解压到 natives 目录，否则 Lwjgl 找不到本地库。
                        if (IsNativeClassifier(maven.Classifier))
                            plan.NativeJars.Add(runtime.Path);
                    }
                }
                else if (runtime != null)
                {
                    string notice = "保留安装器本地生成的构件：" + nameStr;
                    if (!problems.Contains(notice)) problems.Add(notice);
                    if (IsNativeClassifier(maven.Classifier)) plan.NativeJars.Add(runtime.Path);
                }
                else if (!maven.IsComplete)
                {
                    string msg = "无法解析的库：" + (nameStr ?? "?");
                    if (!problems.Contains(msg)) problems.Add(msg);
                }

                // 原生库（旧式 natives 映射 + classifiers）
                var natives = Json.Obj(lib, "natives");
                if (natives.Count > 0)
                {
                    string classifierKey = Pel.Rules.NativeClassifier(lib, ctx);
                    if (classifierKey != null)
                    {
                        var classifiers = Json.Obj(downloads, "classifiers");
                        var nat = Json.Obj(classifiers, classifierKey);
                        string natUrl = Json.Str(nat, "url");
                        if (!string.IsNullOrEmpty(natUrl))
                        {
                            string rel = Pel.LaunchLibrary.RelativePath(nameStr, nat, nameStr + ":" + classifierKey);
                            string full = Pel.LaunchLibrary.ResolvePath(Paths.LibrariesDir, rel);
                            if (full != null && seenPaths.Add(full))
                            {
                                var file = new LibFile
                                {
                                    RelPath = rel,
                                    Url = natUrl,
                                    Sha1 = Json.Str(nat, "sha1"),
                                    Size = Json.Long(nat, "size", -1)
                                };
                                plan.Files.Add(file);
                                if (file.Size > 0) plan.TotalBytes += file.Size;
                                plan.NativeJars.Add(Paths.LibraryPath(rel));
                            }
                            var extract = Json.Obj(lib, "extract");
                            foreach (object ex in Json.Arr(extract, "exclude"))
                                plan.NativeRule.Exclude.Add(Convert.ToString(ex));
                        }
                    }
                }

            }

            plan.NativeJars = Dedupe(plan.NativeJars);

            // 客户端 jar（模组加载器版本通常没有自己的 downloads，需要沿继承链取父版本）
            Dictionary<string, object> client = null;
            string clientLayerId = meta.Id;
            foreach (VersionMeta layer in meta.Layers())
            {
                var d = Json.Obj(Json.Obj(layer.Raw, "downloads"), "client");
                if (d.Count > 0) { client = d; clientLayerId = layer.Id; break; }
            }
            if (client != null)
            {
                plan.ClientJarUrl = Json.Str(client, "url");
                plan.ClientJarSha1 = Json.Str(client, "sha1");
                plan.ClientJarSize = Json.Long(client, "size", -1);
                plan.ClientJarId = clientLayerId;
            }
            else
            {
                plan.ClientJarId = meta.JarId ?? meta.Id;
            }

            // 资源索引
            var assetIndex = meta.AssetIndex;
            plan.AssetIndexId = meta.AssetsId;
            plan.AssetIndexUrl = Json.Str(assetIndex, "url");
            plan.NeedsAssets = meta.RequiresAssetsDownload;

            // 日志配置（1.7+）
            var logging = Json.Obj(meta.Raw, "logging");
            var logClient = Json.Obj(logging, "client");
            var logFile = Json.Obj(logClient, "file");
            plan.LoggingFileUrl = Json.Str(logFile, "url");
            plan.LoggingFileArg = Json.Str(logClient, "argument");

            return plan;
        }

        private static bool IsNativeClassifier(string classifier)
        {
            return Platform.IsNativeClassifier(classifier);
        }

        /// <summary>判断 natives 分类器是否匹配当前平台（windows / windows-x86 / windows-arm64 等）。</summary>
        private static bool NativeClassifierMatchesOs(string classifier)
        {
            return Platform.NativeClassifierMatchesOs(classifier);
        }

        private static List<string> Dedupe(List<string> items)
        {
            var result = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string s in items) if (seen.Add(s)) result.Add(s);
            return result;
        }
    }

    /// <summary>下载安装任务。</summary>
    public class InstallJob : Job
    {
        public readonly string VersionId;
        public readonly string ManifestUrl;
        public readonly bool SkipAssets;

        public InstallJob(string versionId, string manifestUrl, bool skipAssets)
            : base("安装 " + versionId)
        {
            VersionId = versionId;
            ManifestUrl = manifestUrl;
            SkipAssets = skipAssets;
        }

        protected override void Execute()
        {
            Phase = "准备版本信息";
            Installer.Install(this, VersionId, ManifestUrl, SkipAssets);
        }
    }

    public static class Installer
    {
        internal static void DownloadAssetBatch<T>(IList<T> items, int maxDegree, Job job, Action<T, bool> download)
        {
            var indices = Enumerable.Range(0, items.Count).ToArray();
            var done = new bool[items.Count];
            try
            {
                Downloader.RunParallel(indices, i =>
                {
                    download(items[i], false);
                    done[i] = true;
                }, maxDegree, job);
            }
            catch (Exception ex) when (FileTransfer.IsRetryableNetworkFailure(ex))
            {
                // The first batch has drained. Resume only work that didn't
                // complete, including items still queued when it stopped.
                job?.Pump();
                var remaining = indices.Where(i => !done[i]).ToArray();
                int recoveryThreads = Math.Max(1, Math.Min(8, maxDegree / 2));
                string phase = "网络不稳定，正在低并发补下载 " + remaining.Length + " 个游戏资源";
                if (job != null) job.Phase = phase;
                Log.Warn(phase + "（最多 " + recoveryThreads + " 条连接）");
                DownloadPerformance.Count("fallback.assets-low-concurrency");
                Downloader.RunParallel(remaining, i => download(items[i], true), recoveryThreads, job);
            }
        }

        private static int ThreadCount
        {
            get
            {
                int n = Pel.Store.LoadSettings().DownloadThreads;
                return Math.Max(1, Math.Min(64, n));
            }
        }

        /// <summary>完整安装：拉取版本 JSON（若需要）后准备全部文件。</summary>
        public static void Install(Job job, string id, string manifestUrl, bool skipAssets)
            => InstallCore(job, id, manifestUrl, skipAssets, null);

        private static void InstallCore(Job job, string id, string manifestUrl, bool skipAssets, Action runtimeReady)
        {
            using var performance = DownloadPerformance.Measure("stage.vanilla-install");
            Paths.EnsureStructure();
            VersionMeta meta;
            if (!string.IsNullOrEmpty(manifestUrl))
                meta = VersionList.FetchVersionJson(id, manifestUrl, job);
            else
            {
                meta = VersionMeta.Load(Paths.VersionDir(id), id);
                if (meta == null) throw new FileNotFoundException("缺少版本信息：" + Paths.VersionJson(id));
            }
            if (meta == null) throw new Exception("版本信息无效：" + id);
            EnsureParents(meta, job);
            PrepareVersion(meta, job, skipAssets, runtimeReady);
        }

        /// <summary>
        /// 确保某个版本已经装好（版本 JSON 与客户端 jar 都在）。
        /// OptiFine / Forge 这类要在原版 jar 上打补丁的加载器，
        /// 原版没装就会直接失败——这里先把它装上，而不是抛一句「版本不存在」。
        /// </summary>
        public static void EnsureInstalled(string id, Job job)
        {
            EnsureInstalled(id, job, false);
        }

        /// <summary>同上，可选是否跳过资源文件（测试与「只要能进游戏」的场景用）。</summary>
        public static void EnsureInstalled(string id, Job job, bool skipAssets)
            => EnsureInstalledCore(id, job, skipAssets, null);

        internal static void EnsureInstalledForStagedPack(string id, Job job, Action runtimeReady)
            => EnsureInstalledCore(id, job, false, runtimeReady);

        private static void EnsureInstalledCore(string id, Job job, bool skipAssets, Action runtimeReady)
        {
            bool ready = false;
            try
            {
                VersionMeta meta = VersionMeta.LoadChain(id);
                if (meta != null && File.Exists(Paths.VersionJar(Launcher.ResolveJarId(meta)))) ready = true;
            }
            catch (Exception ex) { Log.Warn("检查 " + id + " 是否已安装时出错：" + ex.Message); }

            if (ready)
            {
                PrepareCore(id, job, skipAssets, runtimeReady);
                return;
            }

            Log.Info("原版 " + id + " 还没装好，先安装原版再继续");
            job.Phase = "安装原版 " + id;

            string url = VersionList.RequireUrl(id, job);
            InstallCore(job, id, url, skipAssets, runtimeReady);
        }

        /// <summary>只做安装前准备（下载库、资源、jar、解压 natives），不改版本 JSON。</summary>
        public static void Prepare(string id, Job job, bool skipAssets)
            => PrepareCore(id, job, skipAssets, null);

        private static void PrepareCore(string id, Job job, bool skipAssets, Action runtimeReady)
        {
            var meta = VersionMeta.LoadChain(id);
            if (meta == null) throw new FileNotFoundException("版本不存在：" + id);
            EnsureParents(meta, job);
            PrepareVersion(meta, job, skipAssets, runtimeReady);
        }

        private static void EnsureParents(VersionMeta meta, Job job)
        {
            var current = meta;
            int guard = 0;
            while (current.Parent == null && !string.IsNullOrEmpty(current.InheritsFrom) && guard++ < 8)
            {
                string parentId = current.InheritsFrom;
                Log.Info("安装依赖的原版版本：" + parentId);
                VersionList.FetchVersionJson(parentId, VersionList.RequireUrl(parentId, job), job);
                var parent = VersionMeta.LoadChain(parentId);
                if (parent == null) throw new Exception("父版本 " + parentId + " 安装失败");
                current.Parent = parent;
                current = parent;
            }
        }

        private static void PrepareVersion(VersionMeta meta, Job job, bool skipAssets, Action runtimeReady)
        {
            for (var layer = meta; layer != null; layer = layer.Parent)
            {
                var liteLoader = Pel.LiteLoaderSupport.PinnedInProfile(layer.Raw, true);
                if (liteLoader != null)
                {
                    job.Phase = "下载并校验 LiteLoader";
                    Pel.LiteLoaderSupport.EnsureAsync(liteLoader, Paths.LibrariesDir, job.CancellationToken).GetAwaiter().GetResult();
                }
            }
            using var performance = DownloadPerformance.Measure("stage.prepare-version");
            List<string> problems;
            InstallPlan plan = InstallPlan.Build(meta, out problems);
            foreach (string p in problems) Log.Warn(p);
            if (plan.Files.Count == 0 && string.IsNullOrEmpty(plan.ClientJarUrl))
                throw new Exception("该版本没有可下载的文件，版本 JSON 可能不完整");

            Log.Info("开始安装 " + meta.Id + "：库 " + plan.Files.Count + " 个，约 " + U.Bytes(plan.TotalBytes));
            var todo = new List<LibFile>();
            long already = 0;
            long scanStarted = DownloadPerformance.Now;
            foreach (LibFile f in plan.Files)
            {
                string dest = Paths.LibraryPath(f.RelPath);
                job.Pump();
                if (FileTransfer.IsUsable(dest, f.Sha1, f.Size)
                    || Pel.StagedDownloadReuse.TryCopy(dest, f.Sha1, f.Size, job.CancellationToken))
                {
                    already += f.Size > 0 ? f.Size : Math.Max(0, U.FileSize(dest));
                    continue;
                }
                todo.Add(f);
            }
            DownloadPerformance.End("stage.library-scan", scanStarted);
            DownloadPerformance.Items("plan.library-present", plan.Files.Count - todo.Count);
            DownloadPerformance.Items("plan.library-missing", todo.Count);
            bool hasClientJar = !string.IsNullOrEmpty(plan.ClientJarUrl) && !string.IsNullOrEmpty(plan.ClientJarSha1);
            Log.Info("运行库：已存在 " + (plan.Files.Count - todo.Count) + " 个，需要下载 " + todo.Count + " 个");

            var branches = new List<ParallelInstallBranches.Branch>();
            if (plan.Files.Count > 0)
            {
                branches.Add(new ParallelInstallBranches.Branch("运行库", 0.44, child =>
                {
                    bool exactLibraryTotal = todo.All(f => f.Size > 0);
                    long libraryTotalBytes = exactLibraryTotal ? already + todo.Sum(f => f.Size) : 0;
                    child.BeginPhase("准备运行库（" + plan.Files.Count + " 个）", plan.Files.Count,
                        libraryTotalBytes, exactLibraryTotal);
                    if (exactLibraryTotal && already > 0) child.AddBytes(already);
                    for (int i = 0; i < plan.Files.Count - todo.Count; i++) child.AddFile(0);
                    if (todo.Count == 0) return;
                    var throttle = new Throttle(120);
                    using (DownloadPerformance.Measure("stage.library-download"))
                    Downloader.RunParallel(todo, delegate (LibFile f)
                    {
                        using var priority = runtimeReady == null ? null : DownloadPerformance.UseTransferGroup("pack-vanilla-runtime");
                        // Fabric's profile usually has no digest. Obtain the
                        // upstream checksum before allowing a mirror to supply
                        // the executable loader; failure keeps the official-only path.
                        if (!Pel.LaunchDependencies.HasDigest(f.Sha1) && UrlMap.PreferMirrorSource()
                            && UrlMap.FabricLoaderFallbacks(f.Url).Any())
                        {
                            using var timeout = System.Threading.CancellationTokenSource.CreateLinkedTokenSource(child.CancellationToken);
                            timeout.CancelAfter(10000);
                            try
                            {
                                string digest = Pel.Net.GetStringAsync(f.Url + ".sha1", 1, timeout.Token)
                                    .GetAwaiter().GetResult().Trim();
                                if (Pel.LaunchDependencies.HasDigest(digest)) f.Sha1 = digest;
                            }
                            catch (Exception)
                            {
                                child.CancellationToken.ThrowIfCancellationRequested();
                                Log.Warn("无法读取 Fabric Loader 官方校验值，保留官方源下载。");
                            }
                        }
                        Downloader.DownloadFile(UrlMap.VerifiedLibraryCandidates(f.Url, f.Sha1),
                            Paths.LibraryPath(f.RelPath), f.Sha1, f.Size, child, true, null);
                        if (throttle.Check()) child.Phase = "下载运行库：" + Path.GetFileName(f.RelPath);
                    }, ThreadCount, child);
                }));
            }

            string jarId = plan.ClientJarId ?? meta.JarId ?? meta.Id;
            string jarPath = Paths.VersionJar(jarId);
            if (hasClientJar)
            {
                branches.Add(new ParallelInstallBranches.Branch("游戏核心", 0.09, child =>
                {
                    child.BeginPhase("下载游戏核心 " + jarId + ".jar", 1, plan.ClientJarSize,
                        plan.ClientJarSize > 0);
                    using (DownloadPerformance.Measure("stage.client-download"))
                        Downloader.DownloadFile(UrlMap.MetaCandidates(plan.ClientJarUrl), jarPath,
                            plan.ClientJarSha1, plan.ClientJarSize, child, true, null);
                    Log.Info("客户端核心已就绪：" + U.Bytes(U.FileSize(jarPath)));
                }));
            }
            else if (!File.Exists(jarPath))
            {
                throw new Exception("缺少游戏核心文件 " + jarPath + "，请先安装对应的原版版本（" + jarId + "）");
            }

            if (runtimeReady == null && !skipAssets && plan.NeedsAssets)
            {
                branches.Add(new ParallelInstallBranches.Branch("游戏资源", 0.44, child =>
                    EnsureAssets(plan, meta, child)));
            }

            if (!string.IsNullOrEmpty(plan.LoggingFileUrl) && !string.IsNullOrEmpty(plan.LoggingFileArg))
            {
                string logPath = Path.Combine(Paths.AssetsDir, "log_configs", GetFileName(plan.LoggingFileUrl));
                branches.Add(new ParallelInstallBranches.Branch("日志配置", 0.03, child =>
                {
                    if (File.Exists(logPath)) return;
                    child.Phase = "下载日志配置";
                    try
                    {
                        Downloader.DownloadFile(Sources.Map(Sources.Current, plan.LoggingFileUrl),
                            plan.LoggingFileUrl, logPath, null, -1, child, false);
                    }
                    catch (Exception ex) { Log.Warn("日志配置下载失败（不影响启动）:" + ex.Message); }
                }));
            }

            void PrepareRuntime(Job worker)
            {
                TaskProgress contentProgress = branches.Count > 0
                    ? ParallelInstallBranches.Run(worker, "并行下载 Minecraft 文件", 0, 92, branches.ToArray())
                    : new TaskProgress { Phase = "Minecraft 文件已就绪" };
                // Finish extracting vanilla natives before Forge can prepare another profile.
                using (worker.ScopeProgress(92, 99))
                    ExtractNatives(meta, plan, worker);
                worker.Pump();
                runtimeReady?.Invoke();
                worker.ReportProgressSnapshot(contentProgress, 100, "安装完成");
            }

            if (runtimeReady != null && !skipAssets && plan.NeedsAssets)
            {
                // The asset branch can change the index ID on conflict. Use a separate
                // metadata object and a separate plan from runtime preparation.
                var assetMeta = VersionMeta.LoadChain(meta.Id) ?? throw new IOException("无法读取原版资源清单：" + meta.Id);
                ParallelInstallBranches.Run(job, "并行准备原版运行文件与资源", 0, 99,
                    new ParallelInstallBranches.Branch("原版运行文件", 0.55, PrepareRuntime),
                    new ParallelInstallBranches.Branch("游戏资源", 0.45, child =>
                    {
                        EnsureAssetsCore(null, assetMeta, child, true);
                        Log.Info("整合包：原版资源已就绪");
                    }));
            }
            else PrepareRuntime(job);
        }

        private static string GetFileName(string url)
        {
            int idx = url.LastIndexOf('/');
            return idx >= 0 ? url.Substring(idx + 1) : url;
        }

        /// <summary>确保资源索引与对象文件完整。</summary>
        public static void EnsureAssets(InstallPlan plan, VersionMeta meta, Job job)
            => EnsureAssetsCore(plan, meta, job, false);

        private static void EnsureAssetsCore(InstallPlan plan, VersionMeta meta, Job job, bool allowInPlace)
        {
            using var performance = DownloadPerformance.Measure("stage.assets-total");
            if (plan == null)
            {
                List<string> problems;
                plan = InstallPlan.Build(meta, out problems);
            }
            string indexId = plan.AssetIndexId;
            if (string.IsNullOrEmpty(indexId) || indexId == "legacy" || indexId == "pre-1.6") return;
            job.Phase = "获取资源索引 " + indexId;

            var assetIndex = meta?.AssetIndex;
            string expectedSha1 = Json.Str(assetIndex, "sha1", "");
            long expectedSize = Json.Long(assetIndex, "size", 0L);
            var ct = job == null ? CancellationToken.None : job.CancellationToken;
            var selected = Pel.AssetIndexPaths.Resolve(Paths.IndexesDir, indexId, expectedSha1, expectedSize);
            if (!selected.Usable && Pel.StagedDownloadReuse.TryCopy(selected.Path, expectedSha1, expectedSize, ct))
                selected.Usable = true;
            if (!selected.Usable)
                selected = Pel.AssetIndexPaths.DownloadAsync(selected, plan.AssetIndexUrl, expectedSha1, expectedSize, ct).GetAwaiter().GetResult();
            var index = Pel.AssetIndexPaths.ReadVerified(selected.Path);
            AdoptAssetIndex(meta, plan, assetIndex, selected.Id);
            indexId = selected.Id;
            bool virtualResources = indexId == "legacy" || Json.Bool(index, "virtual", false) || Json.Bool(index, "map_to_resources", false);
            bool borrow = allowInPlace && !virtualResources && Pel.LaunchDependencies.HasDigest(expectedSha1);

            // 收集对象
            var objects = Json.Obj(index, "objects");
            var needed = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            var names = new List<KeyValuePair<string, string>>();
            foreach (KeyValuePair<string, object> kv in objects)
            {
                var entry = kv.Value as Dictionary<string, object>;
                if (entry == null) continue;
                string hash = Json.Str(entry, "hash");
                if (string.IsNullOrEmpty(hash) || hash.Length < 4) continue;
                long size = Json.Long(entry, "size", -1);
                needed[hash] = size;
                names.Add(new KeyValuePair<string, string>(kv.Key, hash));
            }

            var missing = new List<KeyValuePair<string, long>>();
            long have = 0, need = 0;
            int reused = 0, inPlace = 0;
            long assetScanStarted = DownloadPerformance.Now;
            foreach (KeyValuePair<string, long> kv in needed)
            {
                string dest = Paths.ObjectPath(kv.Key);
                long size = U.FileSize(dest);
                job.CancellationToken.ThrowIfCancellationRequested();
                if (size < 0 && borrow)
                {
                    size = Pel.StagedDownloadReuse.TryBorrowAsset(dest, kv.Key, kv.Value, job.CancellationToken);
                    if (size >= 0) inPlace++;
                }
                if (size < 0 && Pel.StagedDownloadReuse.TryCopy(dest, kv.Key, kv.Value, job.CancellationToken))
                {
                    size = U.FileSize(dest);
                    reused++;
                }
                if (size >= 0 && (kv.Value < 0 ? size > 0 : size == kv.Value)) { have += size; }
                else { missing.Add(kv); need += kv.Value > 0 ? kv.Value : 0; }
            }
            DownloadPerformance.End("stage.assets-scan", assetScanStarted);
            DownloadPerformance.Items("plan.asset-present", needed.Count - missing.Count);
            DownloadPerformance.Items("plan.asset-missing", missing.Count);
            bool exactAssetTotal = missing.All(kv => kv.Value > 0);
            long assetTotalBytes = exactAssetTotal ? have + need : 0;
            job.SetTotals(needed.Count, assetTotalBytes, exactAssetTotal);
            if (exactAssetTotal && have > 0) job.AddBytes(have);
            for (int i = 0; i < needed.Count - missing.Count; i++) job.AddFile(0);

            Log.Info("资源文件：" + needed.Count + " 个，已有 " + (needed.Count - missing.Count) + " 个，需下载 " + missing.Count + " 个（" + U.Bytes(need) + "）");
            if (inPlace > 0) Log.Info("已原地校验并复用 " + inPlace + " 个资源对象，无需复制");
            if (reused > 0) Log.Info("已从正式游戏目录校验并复制 " + reused + " 个资源对象");

            if (missing.Count > 0)
            {
                var throttle = new Throttle(150);
                using (DownloadPerformance.Measure("stage.assets-download"))
                DownloadAssetBatch(missing, ThreadCount, job, (kv, recovering) =>
                {
                    string dest = Paths.ObjectPath(kv.Key);
                    if (File.Exists(dest) && U.FileSize(dest) == kv.Value) { job.AddFile(kv.Value); return; }
                    var candidates = UrlMap.AssetCandidates(kv.Key);
                    long credited = 0;
                    Action<long> progress = n =>
                    {
                        job.Pump();
                        Interlocked.Add(ref credited, n);
                        job.AddBytes(n);
                    };
                    try
                    {
                        var download = recovering
                            ? FileTransfer.DownloadRecoveryStreamAsync(candidates, dest, kv.Key, kv.Value, progress, job.CancellationToken)
                            : FileTransfer.DownloadAsync(candidates, dest, kv.Key, kv.Value, progress, job.CancellationToken);
                        download.GetAwaiter().GetResult();
                    }
                    catch
                    {
                        // The retry may credit a saved checkpoint again; don't count it twice.
                        job.AddBytes(-Interlocked.Read(ref credited));
                        throw;
                    }
                    long size = Math.Max(0, U.FileSize(dest));
                    if (!exactAssetTotal) job.AddFileTotalBytes(size);
                    job.AddFile(Math.Max(0, size - Interlocked.Read(ref credited)));
                    if (!recovering && throttle.Check())
                        job.Phase = "下载游戏资源 " + (kv.Key.Length > 8 ? kv.Key.Substring(0, 8) : kv.Key);
                });
            }

            // 旧版虚拟资源（1.6 及更早使用 assets/virtual）
            if (virtualResources)
            {
                string virtualDir = Path.Combine(Paths.AssetsDir, "virtual", indexId);
                foreach (KeyValuePair<string, string> kv in names)
                {
                    string srcFile = Paths.ObjectPath(kv.Value);
                    string dstFile = Path.Combine(virtualDir, kv.Key.Replace('/', Path.DirectorySeparatorChar));
                    if (!File.Exists(dstFile) && File.Exists(srcFile))
                    {
                        try
                        {
                            U.EnsureParent(dstFile);
                            File.Copy(srcFile, dstFile, true);
                        }
                        catch { }
                    }
                }
            }
        }

        internal static Dictionary<string, object> LoadVerifiedAssetIndex(string indexFile, string url,
            string sha1, long size, Job job)
        {
            Dictionary<string, object> index = null;
            bool valid = Geode.Core.FileTransfer.IsUsable(indexFile, sha1, size);
            if (!valid)
                valid = Pel.StagedDownloadReuse.TryCopy(indexFile, sha1, size,
                    job == null ? CancellationToken.None : job.CancellationToken);
            if (valid)
            {
                try { index = Json.AsObject(Json.Parse(File.ReadAllText(indexFile, Encoding.UTF8))); }
                catch { index = null; }
                valid = Json.Get(index, "objects") is Dictionary<string, object>;
            }

            if (!valid)
            {
                if (string.IsNullOrWhiteSpace(url))
                    throw new IOException("资源索引缺失或校验失败，且版本清单未提供下载地址：" + indexFile);
                Pel.Net.DownloadAsync(url, indexFile, size, sha1, null,
                    job == null ? CancellationToken.None : job.CancellationToken).GetAwaiter().GetResult();
                if (!Geode.Core.FileTransfer.IsUsable(indexFile, sha1, size))
                    throw new InvalidDataException("下载后的资源索引未通过 SHA-1/大小校验：" + indexFile);
                try { index = Json.AsObject(Json.Parse(File.ReadAllText(indexFile, Encoding.UTF8))); }
                catch (Exception ex) { throw new InvalidDataException("下载后的资源索引不是有效 JSON：" + indexFile, ex); }
                if (!(Json.Get(index, "objects") is Dictionary<string, object>))
                    throw new InvalidDataException("下载后的资源索引缺少 objects：" + indexFile);
            }
            return index;
        }

        internal static string SelectAssetIndexPath(VersionMeta meta, InstallPlan plan)
        {
            var index = meta?.AssetIndex;
            var selected = Pel.AssetIndexPaths.Resolve(Path.Combine(Paths.AssetsDir, "indexes"), plan.AssetIndexId,
                Json.Str(index, "sha1", ""), Json.Long(index, "size", 0L));
            AdoptAssetIndex(meta, plan, index, selected.Id);
            return selected.Path;
        }

        internal static void AdoptAssetIndex(VersionMeta meta, InstallPlan plan, Dictionary<string, object> index, string id)
        {
            if (string.Equals(id, plan.AssetIndexId, StringComparison.Ordinal)) return;
            Pel.AssetIndexPaths.Apply(meta.Raw, index, id);
            plan.AssetIndexId = id;
            if (!string.IsNullOrWhiteSpace(meta.JsonPath))
                Pel.AssetIndexPaths.WriteProfile(meta.JsonPath, meta.Raw);
        }


        /// <summary>解压原生库到版本隔离目录。</summary>
        private static void ExtractNatives(VersionMeta meta, InstallPlan plan, Job job)
        {
            using var performance = DownloadPerformance.Measure("install.extract-natives");
            if (plan.NativeJars.Count == 0) return;
            job.Phase = "解压原生库";
            string target = Paths.VersionNatives(meta.Id);
            U.EnsureDir(target);
            foreach (string jar in plan.NativeJars)
            {
                if (!File.Exists(jar)) continue;
                try
                {
                    using (var zip = ZipFile.OpenRead(U.IoPath(jar)))
                    {
                        foreach (ZipArchiveEntry entry in zip.Entries)
                        {
                            if (entry.FullName.EndsWith("/", StringComparison.Ordinal)) continue;
                            if (entry.FullName.StartsWith("META-INF/", StringComparison.OrdinalIgnoreCase)) continue;
                            bool skip = false;
                            foreach (string ex in plan.NativeRule.Exclude)
                                if (!string.IsNullOrEmpty(ex) && entry.FullName.StartsWith(ex, StringComparison.OrdinalIgnoreCase)) { skip = true; break; }
                            if (skip) continue;
                            string dst = Path.Combine(target, entry.FullName.Replace('/', Path.DirectorySeparatorChar));
                            if (!U.IsSubPath(target, dst)) continue;
                            // LWJGL 3.3+ 的 natives jar 会把 DLL 放在 windows/x64/org/... 下，
                            // 而 java.library.path 期望的是平铺的 DLL。这里把 DLL/SO/DYLIB 按文件名平铺一份，
                            // 打包目录保留，方便排查。
                            if (IsNativeBinary(entry.Name))
                            {
                                string flat = Path.Combine(target, entry.Name);
                                U.EnsureParent(flat);
                                UnzipEntry(entry, flat);
                            }
                            U.EnsureParent(dst);
                            UnzipEntry(entry, dst);
                        }
                    }
                }
                catch (Exception ex)
                {
                    Log.Warn("解压原生库失败 " + Path.GetFileName(jar) + "：" + ex.Message);
                }
            }
            Log.Info("原生库已解压到 " + target);
        }

        private static bool IsNativeBinary(string fileName)
        {
            string ext = Path.GetExtension(fileName);
            return string.Equals(ext, ".dll", StringComparison.OrdinalIgnoreCase)
                || string.Equals(ext, ".so", StringComparison.OrdinalIgnoreCase)
                || string.Equals(ext, ".dylib", StringComparison.OrdinalIgnoreCase);
        }

        private static void UnzipEntry(ZipArchiveEntry entry, string destination)
        {
            try
            {
                using (Stream input = entry.Open())
                using (var output = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.Read))
                    TransferMetrics.Copy(input, output);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        /// <summary>仅统计本地版本缺什么（用于详情页展示），不做下载。</summary>
        public static string DescribeLocal(string id)
        {
            var meta = VersionMeta.LoadChain(id);
            if (meta == null) return "版本文件缺失";
            List<string> problems;
            InstallPlan plan = InstallPlan.Build(meta, out problems);
            int missingLibs = 0;
            foreach (LibFile f in plan.Files)
                if (!File.Exists(Paths.LibraryPath(f.RelPath))) missingLibs++;
            string jarId = meta.JarId ?? meta.Id;
            bool jarOk = File.Exists(Paths.VersionJar(jarId));
            string text = "库缺失 " + missingLibs + "/" + plan.Files.Count + "，核心 " + (jarOk ? "已就绪" : "缺失");
            if (!string.IsNullOrEmpty(meta.InheritsFrom)) text += "，基于 " + meta.InheritsFrom;
            return text;
        }
    }

    /// <summary>把子步骤的统计合并进主任务的进度显示。</summary>
    public class SubProgress : Job
    {
        private readonly Job _parent;
        public SubProgress(Job parent, string title) : base(title) { _parent = parent; }
        protected override void Execute() { }
        public void Report(string phase) { _parent.Phase = phase; }
    }
}
