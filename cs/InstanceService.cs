using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Pel
{
    internal sealed class InstanceSpec
    {
        public string Mc = "";
        public string Loader = "vanilla";
        public string LoaderVersion = "";
        public string Name = "";
        public int MemoryMb;
        public List<ModPick> Mods = new List<ModPick>();
        public bool AddOptifine;
        public string OptifineVersion = "";
        public string OptifineProfileId = "";
        public bool AddOptiFabric;
        public string OptifabricVersion = "";
        public bool AddLiteLoader;
        public string LiteLoaderVersion = "";
    }

    internal sealed class ModPick
    {
        public string ProjectId = "";
        public string VersionId = "";
    }

    internal sealed class ModPlan
    {
        public string ProjectId = "";
        public string VersionId = "";
        public string Name = "";
        public string FileName = "";
        public string Url = "";
        public string AlternateUrl = "";
        public string Sha1 = "";
        public long Size;
    }

    /// <summary>创建实例：基础版本 → 实例版本 json → 加载器 → 模组（含依赖）</summary>
    internal static class InstanceService
    {
        /// <summary>把 启动器核心层的 Job 式接口跑成同步调用（沿用同一个取消令牌）。</summary>
        internal static string RunCoreJob(string title, Func<Geode.Core.Job, string> body,
            System.Threading.CancellationToken ct)
        {
            string result = null;
            Exception err = null;
            var done = new System.Threading.ManualResetEventSlim(false);
            var job = new Geode.Core.ActionJob(title, j =>
            {
                try { result = body(j); }
                catch (Exception ex) { err = ex; }
                finally { done.Set(); }
            }, false);
            using (ct.Register(job.Cancel))
            {
                job.RunAsync(null);
                while (!done.Wait(100)) { }
            }
            ct.ThrowIfCancellationRequested();
            if (err != null) throw err;
            return result;
        }

        internal static void ApplyFabricProfile(Dictionary<string, object> json, Dictionary<string, object> profile)
        {
            var libs = new List<object>();
            foreach (var raw in Json.Arr(profile.ContainsKey("libraries") ? profile["libraries"] : null))
            {
                var lib = Json.Obj(raw);
                if (lib != null && !string.IsNullOrEmpty(Json.Str(lib.ContainsKey("name") ? lib["name"] : null)))
                    libs.Add(lib);
            }

            // Older Fabric metadata wrapped libraries in launcherMeta.client/common.
            var launcherMeta = Json.Obj(profile.ContainsKey("launcherMeta") ? profile["launcherMeta"] : null);
            if (libs.Count == 0)
            {
                var group = Json.Obj(launcherMeta != null && launcherMeta.ContainsKey("libraries") ? launcherMeta["libraries"] : null);
                if (group != null)
                    foreach (var key in new[] { "client", "common" })
                        foreach (var raw in Json.Arr(group.ContainsKey(key) ? group[key] : null))
                        {
                            var lib = Json.Obj(raw);
                            var name = Json.Str(lib != null && lib.ContainsKey("name") ? lib["name"] : null);
                            if (string.IsNullOrEmpty(name)) continue;
                            var normalized = new Dictionary<string, object>(lib);
                            normalized["url"] = Json.Str(Json.Pick(lib, "url"), "https://maven.fabricmc.net/");
                            libs.Add(normalized);
                        }
            }
            if (libs.Count == 0) throw new InvalidOperationException("Fabric 元数据没有提供可用的加载器库");

            json["libraries"] = libs.ToArray();
            object mainClass = Json.Pick(profile, "mainClass") ?? Json.Pick(launcherMeta, "mainClass");
            json["mainClass"] = mainClass as string ?? Json.Str(Json.Pick(mainClass, "client"),
                "net.fabricmc.loader.impl.launch.knot.KnotClient");
            if (profile.ContainsKey("arguments")) json["arguments"] = profile["arguments"];
            else json["arguments"] = new Dictionary<string, object>
            {
                { "game", new object[0] }, { "jvm", new object[0] },
            };
        }

        internal static bool IsFabricLoaderCoordinate(string name)
        {
            var m = Geode.Core.MavenName.Parse(name);
            return m.Group == "net.fabricmc" && m.Artifact == "fabric-loader" && m.Classifier.Length == 0 && m.Extension == "jar";
        }

        internal static bool CanRepairFabricMain(string main) =>
            string.IsNullOrWhiteSpace(main) || main == "net.minecraft.client.main.Main" ||
            main == "net.minecraft.launchwrapper.Launch" || main.StartsWith("net.fabricmc.loader.", StringComparison.Ordinal);

        internal static bool NeedsFabricProfileRepair(InstanceRecord instance, Dictionary<string, object> inspection)
        {
            if (instance == null || !string.Equals(instance.Loader, "fabric", StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrWhiteSpace(instance.Mc) || string.IsNullOrWhiteSpace(instance.LoaderVersion)) return false;
            string main = Json.Str(Json.Pick(inspection, "mainClass"), "");
            if (!CanRepairFabricMain(main)) return false; // profile explicitly uses a custom launcher
            string selected = Json.Str(Json.Pick(inspection, "fabricLoader"), "");
            return main.Length == 0 || main == "net.minecraft.client.main.Main" ||
                !IsFabricLoaderCoordinate(selected) || Geode.Core.MavenName.Parse(selected).Version != instance.LoaderVersion ||
                Json.Bool(Json.Pick(inspection, "fabricMainMismatch"));
        }

        internal static void MergeFabricRepairProfile(Dictionary<string, object> json, Dictionary<string, object> profile)
        {
            var normalized = new Dictionary<string, object>();
            ApplyFabricProfile(normalized, profile);
            var local = Json.Arr(Json.Pick(json, "libraries")).Where(lib =>
                !IsFabricLoaderCoordinate(Json.Str(Json.Pick(lib, "name"), ""))).ToList();
            var keys = new HashSet<string>(local.Select(lib => McVersion.LibraryIdentity(lib, false)), StringComparer.Ordinal);
            foreach (var lib in Json.Arr(Json.Pick(normalized, "libraries")))
                if (keys.Add(McVersion.LibraryIdentity(lib, false))) local.Add(lib);
            json["libraries"] = local.ToArray();
            json["mainClass"] = normalized["mainClass"];
            if (!json.ContainsKey("arguments") && !json.ContainsKey("minecraftArguments") && profile.ContainsKey("arguments"))
                json["arguments"] = profile["arguments"];
        }

        /// <summary>只修复 PEL 登记的 Fabric 实例中可确认的加载器字段，不替换其它配置。</summary>
        internal static async Task RepairFabricInstanceAsync(InstanceRecord instance, Settings settings, System.Threading.CancellationToken ct)
        {
            var versionDir = Store.VersionDir(settings, instance.Id);
            var jsonPath = Path.Combine(versionDir, instance.Id + ".json");
            if (!File.Exists(jsonPath)) throw new IOException("Fabric 实例缺少版本配置");
            if ((File.GetAttributes(jsonPath) & FileAttributes.ReparsePoint) != 0 ||
                (File.GetAttributes(versionDir) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Fabric 实例版本配置指向外部文件，未自动修改");
            var json = Json.Obj(Json.Parse(File.ReadAllText(jsonPath, Encoding.UTF8)));
            if (json == null || !CanRepairFabricMain(Json.Str(Json.Pick(json, "mainClass"), "")))
                throw new InvalidDataException("Fabric 实例使用无法安全替换的启动配置");
            using var deadline = System.Threading.CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(60));
            Dictionary<string, object> profile;
            try { profile = await FabricMeta.CancelableProfileAsync(instance.Mc, instance.LoaderVersion, deadline.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            { throw new TimeoutException("读取 Fabric Loader 元数据超时"); }
            ct.ThrowIfCancellationRequested();
            MergeFabricRepairProfile(json, profile);
            string temp = jsonPath + ".pel-repair-" + Guid.NewGuid().ToString("N");
            try
            {
                File.WriteAllText(temp, Json.Stringify(json), new UTF8Encoding(false));
                File.Replace(temp, jsonPath, null);
            }
            finally { try { if (File.Exists(temp)) File.Delete(temp); } catch { } }
        }

        internal static void RepairForgeClient(string id, LocalVersionIdentity identity, System.Threading.CancellationToken ct)
        {
            RunCoreJob("修复 Forge / NeoForge 客户端核心", job =>
            {
                Geode.Core.ForgeInstaller.RepairDamagedClient(identity.Mc, identity.LoaderVersion, identity.Loader == "neoforge", job, id);
                return null;
            }, ct);
        }

        public static async Task<Dictionary<string, object>> CreateAsync(InstanceSpec spec, Settings s, OsCtx ctx,
            Action<InstallProgress> report)
        {
            var ct = Tasks.Token;
            var prog = new InstallProgress();
            double stageStart = 0, stageEnd = 55;
            Action<string, int, int> phase = (p, d, t) =>
            {
                ct.ThrowIfCancellationRequested();
                if (!string.Equals(prog.Phase, p, StringComparison.Ordinal))
                {
                    prog.Bytes = 0;
                    prog.TotalBytes = 0;
                }
                prog.Phase = p;
                prog.PendingFiles = "";
                prog.Done = d;
                prog.Total = t;
                prog.OverallPercent = stageStart + (stageEnd - stageStart) * prog.Fraction;
                if (report != null) report(prog);
            };
            Action<InstallProgress> nestedProgress = p =>
            {
                if (p == null) return;
                ct.ThrowIfCancellationRequested();
                if (!string.Equals(prog.Phase, p.Phase, StringComparison.Ordinal))
                {
                    prog.Bytes = 0;
                    prog.TotalBytes = 0;
                }
                prog.Phase = p.Phase ?? "安装加载器";
                prog.PendingFiles = p.PendingFiles ?? "";
                prog.Done = p.Done;
                prog.Total = p.Total;
                prog.Bytes = p.Bytes;
                prog.TotalBytes = p.TotalBytes;
                prog.ByteTotalExact = p.ByteTotalExact;
                if (p.OverallPercent >= 0)
                    prog.OverallPercent = stageStart + (stageEnd - stageStart)
                        * Math.Max(0, Math.Min(100, p.OverallPercent)) / 100;
                if (report != null) report(prog);
            };

            LiteLoaderSupport.ValidateSpec(spec);

            if (string.IsNullOrWhiteSpace(spec.Name))
            {
                string loaderName = spec.Loader == "fabric" ? "Fabric"
                    : spec.Loader == "quilt" ? "Quilt"
                    : spec.Loader == "forge" ? "Forge"
                    : spec.Loader == "neoforge" ? "NeoForge"
                    : spec.Loader == "optifine" ? "OptiFine"
                    : spec.Loader == "liteloader" ? "LiteLoader"
                    : "";
                spec.Name = spec.Mc + (loaderName.Length > 0
                    ? "-" + loaderName + (string.IsNullOrEmpty(spec.LoaderVersion) ? "" : " " + spec.LoaderVersion)
                    : "");
                if (spec.Loader == "forge" && spec.AddOptifine && !string.IsNullOrEmpty(spec.OptifineVersion))
                    spec.Name = ForgeOptifineName(spec);
            }

            VersionLifecycle.RequireInstanceName(spec.Name);
            VersionLifecycle.RequireInstanceTarget(Store.McDir, spec.Name);
            using var stage = new VersionInstallStage();
            // The target game directory may already contain immutable, SHA-1
            // addressed assets/libraries. Let the private stage safely reuse
            // those verified files instead of fetching the same 800+ MB again.
            using var downloadReuse = stage.UseDownloadReuse();
            using var stagingRoot = Store.UseGameDir(stage.Root);
            // 1) 基础版本只在私有工作区准备。
            var baseOk = Store.ListInstalled(s).Any(v =>
                string.Equals(Json.Str(v["id"]), spec.Mc, StringComparison.OrdinalIgnoreCase) && Json.Bool(v["playable"]));
            bool baseInstalledForThisOperation = false;
            if (!baseOk)
            {
                phase("安装基础版本 " + spec.Mc, 0, 1);
                await Installer.InstallAsync(spec.Mc, s, ctx, p =>
                {
                    if (!string.Equals(prog.Phase, p.Phase, StringComparison.Ordinal))
                    {
                        prog.Bytes = 0;
                        prog.TotalBytes = 0;
                    }
                    prog.Phase = p.Phase;
                    prog.PendingFiles = p.PendingFiles;
                    prog.Done = p.Done;
                    prog.Total = p.Total;
                    prog.Bytes = p.Bytes;
                    prog.TotalBytes = p.TotalBytes;
                    prog.OverallPercent = stageStart + (stageEnd - stageStart) * Math.Max(0, p.OverallPercent) / 100;
                    if (report != null) report(prog);
                }).ConfigureAwait(false);
                baseInstalledForThisOperation = true;
            }

            ct.ThrowIfCancellationRequested();

            // 2) 实例 ID + 版本 json
            stageStart = 55; stageEnd = 70;
            phase("生成实例配置", 0, 1);
            // 1.5) Forge / NeoForge：按安装器配置生成可继承的本地版本
            var inheritFrom = spec.Mc;
            if (spec.Loader == "forge" || spec.Loader == "neoforge")
            {
                phase("安装 " + spec.Loader + " " + spec.LoaderVersion, 0, 1);
                inheritFrom = await ForgeInstaller.EnsureAsync(spec.Mc, spec.Loader, spec.LoaderVersion, s, ctx,
                    phase, nestedProgress).ConfigureAwait(false);
            }
            else if (spec.Loader == "quilt")
            {
                phase("安装 Quilt " + spec.LoaderVersion, 0, 1);
                inheritFrom = RunCoreJob("安装 Quilt", j => Geode.Core.Loaders.Install(
                    new Geode.Core.LoaderChoice { Kind = "quilt", GameVersion = spec.Mc, LoaderVersion = spec.LoaderVersion }, j), ct);
            }
            else if (spec.Loader == "optifine")
            {
                phase("安装 OptiFine " + spec.LoaderVersion, 0, 1);
                var choice = new Geode.Core.LoaderChoice
                {
                    Kind = "optifine",
                    GameVersion = spec.Mc,
                    LoaderVersion = spec.LoaderVersion,
                    LoaderTitle = "OptiFine " + spec.LoaderVersion,
                };
                inheritFrom = RunCoreJob("安装 OptiFine",
                    j => Geode.Core.OptifineInstaller.Install(choice, j, true), ct);
            }

            // Forge + OptiFine：先装 Forge，再由 OptiFine 安装器准备类库；
            // 实例 JSON 直接继承 Forge，并只追加 OptiFine 的 tweaker 与类库，
            // 避免把两个完整版本配置互相覆盖。
            if (spec.AddOptifine)
            {
                stageStart = 70; stageEnd = 78;
                if (spec.Loader != "forge")
                    throw new InvalidOperationException("OptiFine 附加组件只能和 Forge 一起安装");
                phase("安装 OptiFine " + (spec.OptifineVersion ?? ""), 0, 1);
                var choice = new Geode.Core.LoaderChoice
                {
                    Kind = "optifine",
                    GameVersion = spec.Mc,
                    LoaderVersion = spec.OptifineVersion,
                    LoaderTitle = "OptiFine " + (spec.OptifineVersion ?? ""),
                };
                spec.OptifineProfileId = RunCoreJob("安装 OptiFine",
                    j => Geode.Core.OptifineInstaller.Install(choice, j, true), ct);
            }
            if (spec.AddOptiFabric && spec.Loader != "fabric")
                throw new InvalidOperationException("OptiFabric 附加组件只能和 Fabric 一起安装");

            var id = stage.Id;
            var child = await BuildVersionJsonAsync(spec, id, inheritFrom, s).ConfigureAwait(false);

            var vdir = Store.VersionDir(s, id);
            Directory.CreateDirectory(vdir);
            // 安装中标记：没装完的不会出现在游戏列表里
            try { File.WriteAllText(Path.Combine(vdir, ".installing"), System.Diagnostics.Process.GetCurrentProcess().Id.ToString()); } catch { }
            File.WriteAllText(Path.Combine(vdir, id + ".json"), Json.Stringify(child), new UTF8Encoding(false));

            // PCL2 目录规则：实例的档案数据与版本 JSON/JAR 一起放在 versions\<实例名>。
            var dir = vdir;
            foreach (var sub in new[] { "mods", "saves", "config", "logs", "resourcepacks", "shaderpacks" })
                Directory.CreateDirectory(Path.Combine(dir, sub));

            // 3) 实例自身文件（客户端 jar、加载器库）
            stageStart = 78; stageEnd = 90;
            ct.ThrowIfCancellationRequested();
            phase("安装实例文件", 0, 1);
            await Installer.InstallAsync(id, s, ctx, p =>
            {
                if (!string.Equals(prog.Phase, p.Phase, StringComparison.Ordinal))
                {
                    prog.Bytes = 0;
                    prog.TotalBytes = 0;
                }
                prog.Phase = p.Phase;
                prog.PendingFiles = p.PendingFiles;
                prog.Done = p.Done;
                prog.Total = p.Total;
                prog.Bytes = p.Bytes;
                prog.TotalBytes = p.TotalBytes;
                prog.OverallPercent = stageStart + (stageEnd - stageStart) * Math.Max(0, p.OverallPercent) / 100;
                if (report != null) report(prog);
            }, skipAssets: baseInstalledForThisOperation).ConfigureAwait(false);

            // 4) 模组 + 依赖
            stageStart = 90; stageEnd = 95;
            phase(spec.Loader == "fabric" && spec.Mods != null && spec.Mods.Any(m => m != null
                && string.Equals(m.ProjectId, "P7dR8mSH", StringComparison.OrdinalIgnoreCase))
                ? "检查 Fabric API 的 CurseForge 备用下载源" : "解析模组版本与依赖", 0, 1);
            var plans = await ResolveModsAsync(spec).ConfigureAwait(false);
            var modsDir = Path.Combine(dir, "mods");
            var records = new List<ModRecord>();
            if (plans.Count > 0)
            {
                // Download identical artifacts once. Different artifacts with the same
                // target filename must not race and overwrite each other.
                var downloadPlans = new List<ModPlan>();
                var destinations = new Dictionary<string, ModPlan>(StringComparer.OrdinalIgnoreCase);
                foreach (var plan in plans)
                {
                    var dest = Path.Combine(modsDir, plan.FileName);
                    ModPlan existing;
                    if (destinations.TryGetValue(dest, out existing))
                    {
                        bool sameArtifact = (!string.IsNullOrWhiteSpace(plan.Sha1)
                                && string.Equals(existing.Sha1, plan.Sha1, StringComparison.OrdinalIgnoreCase))
                            || string.Equals(existing.Url, plan.Url, StringComparison.OrdinalIgnoreCase);
                        if (!sameArtifact)
                            throw new InvalidOperationException("模组文件名冲突「" + plan.FileName + "」，为避免覆盖请先调整模组版本");
                        continue;
                    }
                    destinations[dest] = plan;
                    downloadPlans.Add(plan);
                }

                long totalBytes = downloadPlans.All(p => p.Size > 0) ? downloadPlans.Sum(p => p.Size) : 0;
                phase("下载模组（" + downloadPlans.Count + " 个）", 0, downloadPlans.Count);
                var progressGate = new object();
                long transferredBytes = 0, doneFiles = 0, failedFiles = 0;
                long lastProgressAt = 0;
                Action<bool> publishProgress = force =>
                {
                    long now = System.Diagnostics.Stopwatch.GetTimestamp();
                    long previous = System.Threading.Interlocked.Read(ref lastProgressAt);
                    if (!force && now - previous < System.Diagnostics.Stopwatch.Frequency / 4) return;
                    if (force) System.Threading.Interlocked.Exchange(ref lastProgressAt, now);
                    else if (System.Threading.Interlocked.CompareExchange(ref lastProgressAt, now, previous) != previous) return;
                    lock (progressGate)
                    {
                        prog.Bytes = Math.Max(0, System.Threading.Interlocked.Read(ref transferredBytes));
                        prog.TotalBytes = totalBytes;
                        prog.Done = (int)System.Threading.Interlocked.Read(ref doneFiles);
                        prog.Total = downloadPlans.Count;
                        prog.Failed = (int)System.Threading.Interlocked.Read(ref failedFiles);
                        prog.OverallPercent = stageStart + (stageEnd - stageStart) * prog.Fraction;
                        if (report != null) report(prog);
                    }
                };
                publishProgress(true);

                // A few independent mod files may run together. Every request still
                // acquires FileTransfer's shared global connection slots; large files
                // can keep their existing adaptive range workers.
                int workerCount = Math.Max(1, Math.Min(4, Math.Max(1, s.DownloadThreads / 4)));
                using (var workers = new System.Threading.SemaphoreSlim(workerCount, workerCount))
                {
                    var failures = new List<string>();
                    var failureGate = new object();
                    var tasks = downloadPlans.Select(async plan =>
                    {
                        await workers.WaitAsync(ct).ConfigureAwait(false);
                        try
                        {
                            ct.ThrowIfCancellationRequested();
                            string dest = Path.Combine(modsDir, plan.FileName);
                            long fileReportedBytes = 0;
                            var urls = new List<string>();
                            if (!string.IsNullOrWhiteSpace(plan.AlternateUrl)) urls.Add(plan.AlternateUrl);
                            urls.Add(plan.Url);
                            long downloaded = await Net.DownloadAsync(urls, dest, plan.Size, plan.Sha1, n =>
                            {
                                System.Threading.Interlocked.Add(ref fileReportedBytes, n);
                                System.Threading.Interlocked.Add(ref transferredBytes, n);
                                publishProgress(false);
                            }, ct).ConfigureAwait(false);

                            // A verified file already present in the resume/cache path returns
                            // zero network bytes and does not invoke the transfer callback.
                            if (downloaded == 0 && System.Threading.Interlocked.Read(ref fileReportedBytes) == 0)
                                System.Threading.Interlocked.Add(ref transferredBytes, Geode.Core.U.FileSize(dest));
                            System.Threading.Interlocked.Increment(ref doneFiles);
                            publishProgress(true);
                        }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                        catch (Exception ex)
                        {
                            lock (failureGate) failures.Add(plan.FileName + "：" + ex.Message);
                            System.Threading.Interlocked.Increment(ref failedFiles);
                            System.Threading.Interlocked.Increment(ref doneFiles);
                            publishProgress(true);
                        }
                        finally { workers.Release(); }
                    }).ToArray();
                    await Task.WhenAll(tasks).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                    if (failures.Count > 0)
                        throw new IOException("模组下载失败（" + failures.Count + " 个）：" + string.Join("；", failures));
                }

                foreach (var plan in plans)
                {
                    records.Add(new ModRecord
                    {
                        ProjectId = plan.ProjectId,
                        VersionId = plan.VersionId,
                        Name = plan.Name,
                        FileName = plan.FileName,
                        Sha1 = plan.Sha1,
                        Size = plan.Size,
                    });
                }
            }

            // Fabric + OptiFabric：只把 OptiFabric 和 OptiFine 安装包放进当前实例的 mods 目录，
            // 不修改 Fabric 的继承版本，也不执行 Forge 的 OptiFine 安装器。
            if (spec.AddOptiFabric)
            {
                stageStart = 95; stageEnd = 98;
                var resolution = await Optifabric.ResolveAsync(spec.Mc, spec.LoaderVersion,
                    spec.OptifineVersion, spec.OptifabricVersion, "").ConfigureAwait(false);
                var installable = string.Equals(resolution.Status, "verified", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(resolution.Status, "metadata", StringComparison.OrdinalIgnoreCase);
                if (!installable || resolution.Selected == null)
                    throw new InvalidOperationException("OptiFabric 组合不可安装：" + resolution.Reason);
                var art = resolution.Selected;

                spec.OptifabricVersion = art.Version;
                spec.OptifineVersion = art.OptifineVersion;

                phase("下载 OptiFabric " + art.Version, 0, 1);
                var optifabricDest = Path.Combine(modsDir, art.FileName);
                await Net.DownloadAsync(art.Url, optifabricDest, art.Size, "", null, ct).ConfigureAwait(false);
                if (Geode.Core.U.FileSize(optifabricDest) != art.Size)
                    throw new IOException("OptiFabric 文件大小与 CurseForge 元数据不一致");
                string packageError;
                if (!Optifabric.ValidatePackage(optifabricDest, art, out packageError))
                    throw new IOException("OptiFabric 文件内容校验失败：" + packageError);
                records.Add(new ModRecord
                {
                    ProjectId = "optifabric",
                    VersionId = art.Version,
                    Name = "OptiFabric " + art.Version,
                    FileName = art.FileName,
                    Sha1 = Geode.Core.U.FileSha1(optifabricDest),
                    Size = Geode.Core.U.FileSize(optifabricDest),
                });

                stageStart = 98; stageEnd = 99;
                phase("准备 OptiFine 安装包", 0, 1);
                var optifineCache = RunCoreJob("下载 OptiFine 安装包",
                    j => Geode.Core.OptifineInstaller.EnsureModJar(spec.Mc, art.OptifineVersion, j), ct);
                var optifineFile = Path.GetFileName(optifineCache);
                if (!string.Equals(optifineFile, art.OptifineFileName, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("OptiFine 文件名与目标 Minecraft/版本不匹配（"
                        + optifineFile + "，期望 " + art.OptifineFileName + "）");
                var optifineDest = Path.Combine(modsDir, optifineFile);
                File.Copy(optifineCache, optifineDest, true);
                records.Add(new ModRecord
                {
                    ProjectId = "optifine",
                    VersionId = art.OptifineVersion,
                    Name = "OptiFine " + art.OptifineVersion,
                    FileName = optifineFile,
                    Sha1 = Geode.Core.U.FileSha1(optifineDest),
                    Size = Geode.Core.U.FileSize(optifineDest),
                });
            }

            // Save the merged launch configuration alongside the instance's own JAR.
            phase("整理实例文件", 0, 1);
            await VersionLifecycle.FlattenAsync(id, s).ConfigureAwait(false);
            stagingRoot.Dispose();
            dir = stage.Publish(s, id, spec.Name);
            await stage.VerifyLaunchAsync(s, spec.Name, spec.Loader).ConfigureAwait(false);
            id = spec.Name;

            // 5) 落库
            var rec = new InstanceRecord
            {
                Id = id,
                Name = spec.Name,
                Mc = spec.Mc,
                Loader = spec.Loader,
                LoaderVersion = spec.LoaderVersion,
                Optifine = spec.AddOptifine,
                OptifineVersion = spec.OptifineVersion,
                Optifabric = spec.AddOptiFabric,
                OptifabricVersion = spec.OptifabricVersion,
                LiteLoader = spec.Loader == "liteloader" || spec.AddLiteLoader,
                LiteLoaderVersion = spec.LiteLoaderVersion,
                MemoryMb = spec.MemoryMb,
                CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                Mods = records,
            };
            Instances.Add(rec);
            try { stage.Commit(); }
            catch { Instances.Remove(id); throw; }

            return new Dictionary<string, object>
            {
                { "id", id }, { "name", spec.Name }, { "mc", spec.Mc },
                { "loader", spec.Loader }, { "loaderVersion", spec.LoaderVersion },
                { "optifine", spec.AddOptifine }, { "optifineVersion", spec.OptifineVersion },
                { "optifabric", spec.AddOptiFabric }, { "optifabricVersion", spec.OptifabricVersion },
                { "liteloader", spec.Loader == "liteloader" || spec.AddLiteLoader },
                { "liteloaderVersion", spec.LiteLoaderVersion },
                { "mods", records.Count }, { "dir", dir },
            };
        }

        /// <summary>实例 id：mc-loader-随机短码，同一版本可建无数个</summary>
        internal static void ApplyForgeOptifine(Dictionary<string, object> json, string optifineProfileId, string inheritFrom, Settings s)
        {
                if (string.IsNullOrEmpty(optifineProfileId))
                    throw new InvalidOperationException("缺少 OptiFine 安装结果");
                var ofDir = Store.VersionDir(s, optifineProfileId);
                var ofPath = Path.Combine(ofDir, optifineProfileId + ".json");
                if (!File.Exists(ofPath))
                    throw new InvalidOperationException("找不到 OptiFine 版本配置：" + optifineProfileId);
                var ofJson = Json.Obj(Json.Parse(File.ReadAllText(ofPath, Encoding.UTF8)));
                var ofLibs = new List<object>();
                foreach (var l in Json.Arr(ofJson.ContainsKey("libraries") ? ofJson["libraries"] : null))
                    ofLibs.Add(l);
                if (ofLibs.Count == 0)
                    throw new InvalidOperationException("OptiFine 版本配置里没有可用的类库");
                json["libraries"] = ofLibs.ToArray();

                // 1.13+ 的版本使用 arguments.game；1.8.9 等老版本使用
                // minecraftArguments 字符串。两种格式分别追加 OptiFine 的 tweaker。
                bool modernArgs = false;
                var forgeMeta = Geode.Core.VersionMeta.LoadChain(inheritFrom);
                if (forgeMeta != null)
                {
                    // JSON arrays are lists, not objects. An empty array also
                    // declares modern arguments and must not use the legacy path.
                    modernArgs = Geode.Core.Json.Get(forgeMeta.ChainField("arguments"), "game") is IList<object>;
                }
                if (modernArgs)
                {
                    json["arguments"] = new Dictionary<string, object>
                    {
                        { "game", new object[] { "--tweakClass", "optifine.OptiFineForgeTweaker" } },
                        { "jvm", new object[0] },
                    };
                }
                else
                {
                    json["minecraftArguments"] = "--tweakClass optifine.OptiFineForgeTweaker";
                }
        }

        internal static string ForgeOptifineName(InstanceSpec spec)
        {
            string optifine = spec.OptifineVersion ?? "";
            if (optifine.StartsWith("HD_U_", StringComparison.Ordinal)) optifine = optifine.Substring(5);
            return spec.Mc + "-Forge_" + spec.LoaderVersion + "-OptiFine_" + optifine;
        }


        private static async Task<Dictionary<string, object>> BuildVersionJsonAsync(InstanceSpec spec, string id, string inheritFrom, Settings s)
        {
            var now = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss+00:00");
            string parentId = string.IsNullOrEmpty(inheritFrom) ? spec.Mc : inheritFrom;
            if (string.Equals(id, parentId, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("实例目录不能与基础版本同名，否则会形成自继承：" + id);
            var json = new Dictionary<string, object>
            {
                { "id", id },
                { "inheritsFrom", parentId },
                { "type", "instance" },
                { "time", now },
                { "releaseTime", now },
            };

            if (spec.Loader == "fabric")
            {
                var profile = await FabricMeta.ProfileAsync(spec.Mc, spec.LoaderVersion).ConfigureAwait(false);
                if (profile == null) throw new InvalidOperationException("Fabric 元数据里没有这个装载器版本");
                ApplyFabricProfile(json, profile);
            }

            // Forge + OptiFine：OptiFine 安装器生成的版本是独立继承原版的。
            // 这里只把它的类库和 Forge 专用的 tweaker 叠加到 Forge 实例上，
            // 主类和 Forge 的 tweaker 由父版本提供。
            if (spec.Loader == "forge" && spec.AddOptifine)
            {
                ApplyForgeOptifine(json, spec.OptifineProfileId, inheritFrom, s);
            }

            if (spec.Loader == "liteloader" || spec.AddLiteLoader)
                LiteLoaderSupport.ApplyProfile(json, parentId, LiteLoaderSupport.Require(spec.Mc, spec.LiteLoaderVersion), spec.Loader == "liteloader");

            return json;
        }

        /// <summary>
        /// 把用户选的模组 + 必需依赖展开成下载清单；冲突直接报错。
        /// Fabric API 不因模组元数据里的 required 声明而自动安装；用户明确选择时仍正常安装。
        /// </summary>
        public static async Task<List<ModPlan>> ResolveModsAsync(InstanceSpec spec)
        {
            var result = new List<ModPlan>();
            var picks = new List<ModPick>();
            if (spec.Mods != null) picks.AddRange(spec.Mods);
            if (picks.Count == 0) return result;

            Task<List<Geode.Core.ModrinthVersion>> curseForgeFabricApiVersionsTask = null;
            if (spec.Loader == "fabric" && picks.Any(p => p != null
                && string.Equals(p.ProjectId, "P7dR8mSH", StringComparison.OrdinalIgnoreCase)))
                curseForgeFabricApiVersionsTask = TryLoadCurseForgeFabricApiVersionsAsync(spec.Mc, Tasks.Token);

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var queue = new Queue<ModPick>(picks);

            while (queue.Count > 0)
            {
                Tasks.ThrowIfCancelled();
                var pick = queue.Dequeue();
                if (pick == null || string.IsNullOrEmpty(pick.ProjectId)) continue;
                if (seen.Contains(pick.ProjectId)) continue;

                var versions = await Modrinth.VersionsAsync(pick.ProjectId, spec.Mc, spec.Loader).ConfigureAwait(false);
                if (versions.Count == 0)
                {
                    throw new InvalidOperationException("模组 " + pick.ProjectId + " 没有适用于 " + spec.Mc + " / " + spec.Loader + " 的版本");
                }

                Dictionary<string, object> ver = null;
                if (!string.IsNullOrEmpty(pick.VersionId))
                    ver = versions.FirstOrDefault(v => string.Equals(Json.Str(v["versionId"]), pick.VersionId, StringComparison.OrdinalIgnoreCase));
                else
                    ver = versions[0];

                if (ver == null)
                    throw new InvalidOperationException("模组 " + pick.ProjectId + " 的指定版本不适用于当前实例（" + spec.Mc + " / " + spec.Loader + "）");

                seen.Add(pick.ProjectId);
                var plan = new ModPlan
                {
                    ProjectId = pick.ProjectId,
                    VersionId = Json.Str(ver["versionId"]),
                    Name = Json.Str(ver["name"]),
                    FileName = Json.Str(ver["fileName"]),
                    Url = Json.Str(ver["url"]),
                    Sha1 = Json.Str(ver["sha1"]),
                    Size = Json.Long(ver["size"]),
                };
                if (spec.Loader == "fabric" && string.Equals(pick.ProjectId, "P7dR8mSH", StringComparison.OrdinalIgnoreCase))
                {
                    if (curseForgeFabricApiVersionsTask == null)
                        curseForgeFabricApiVersionsTask = TryLoadCurseForgeFabricApiVersionsAsync(spec.Mc, Tasks.Token);
                    var curseForgeVersions = await curseForgeFabricApiVersionsTask.ConfigureAwait(false);
                    plan.AlternateUrl = CurseForgeSearch.MatchingFabricApiFileUrl(curseForgeVersions, plan.Sha1, plan.Size);
                    if (!string.IsNullOrWhiteSpace(plan.AlternateUrl))
                        Geode.Core.Log.Info("Fabric API 找到 SHA-1 与 Modrinth 完全一致的 CurseForge 下载源，将作为首选并保留 Modrinth 回退。");
                }
                result.Add(plan);

                foreach (var raw in Json.Arr(ver["dependencies"]))
                {
                    var dep = Json.Obj(raw);
                    if (dep == null) continue;
                    var type = Json.Str(dep.ContainsKey("type") ? dep["type"] : null);
                    var pid = Json.Str(dep.ContainsKey("projectId") ? dep["projectId"] : null);
                    if (string.IsNullOrEmpty(pid)) continue;

                    if (type == "incompatible")
                        throw new InvalidOperationException("模组冲突：" + pick.ProjectId + " 与 " + pid + " 声明为互不兼容");
                    if (type == "required" && !seen.Contains(pid)
                        && !Geode.Core.Modrinth.IsFabricApiDependency(pid, spec.Loader))
                        queue.Enqueue(new ModPick { ProjectId = pid, VersionId = Json.Str(dep.ContainsKey("versionId") ? dep["versionId"] : null) });
                }
            }

            return result;
        }

        private static async Task<List<Geode.Core.ModrinthVersion>> TryLoadCurseForgeFabricApiVersionsAsync(string mc,
            System.Threading.CancellationToken cancellationToken)
        {
            using (var timeout = System.Threading.CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(2.5));
                try
                {
                    return await Task.Run(() => CurseForgeSearch.Versions(CurseForgeSearch.FabricApiProjectId, mc, "fabric", timeout.Token), timeout.Token)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    Geode.Core.Log.Warn("查询 Fabric API 的 CurseForge 备用源超时，继续使用 Modrinth 下载源。");
                }
                catch (Exception ex)
                {
                    Geode.Core.Log.Warn("查询 Fabric API 的 CurseForge 备用源失败，继续使用 Modrinth 下载源：「" + ex.Message + "」");
                }
                return new List<Geode.Core.ModrinthVersion>();
            }
        }
    }
}
