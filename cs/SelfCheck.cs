using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Pel
{
    /// <summary>PeacefulEcoLauncher.exe --selftest 走一遍后端逻辑，结果写到 selftest.txt（winexe 没有控制台）</summary>
    internal static class SelfTest
    {
        private static readonly StringBuilder Sb = new StringBuilder();

        private static void Line(string s)
        {
            Sb.AppendLine(s);
            Console.WriteLine(s);
        }

        internal static void CheckFabricCartApi()
        {
            const string mrApi = "P7dR8mSH", cfApi = "cf-306612";
            var rows = new Dictionary<string, Dictionary<string, object>>();
            void Add(string project, string file, char sha, string loader, params Dictionary<string, object>[] dependencies)
            {
                rows[project] = new Dictionary<string, object>
                {
                    ["id"] = file, ["project_id"] = project, ["pelProjectType"] = "mod",
                    ["version_type"] = "release", ["game_versions"] = new[] { "1.21.1" }, ["loaders"] = new[] { loader },
                    ["files"] = new object[] { new Dictionary<string, object> {
                        ["filename"] = file + ".jar", ["url"] = "https://cdn.modrinth.com/data/test/" + file + ".jar",
                        ["primary"] = true, ["size"] = 100L,
                        ["hashes"] = new Dictionary<string, object> { ["sha1"] = new string(sha, 40) },
                    }},
                    ["dependencies"] = dependencies,
                };
            }
            Add(mrApi, "api-mr", 'a', "fabric");
            Add(cfApi, "cfv-306612", 'b', "fabric");
            Add("fabric-root", "example", 'c', "fabric");
            Add("forge-root", "forge-example", 'd', "forge");
            Add("with-shared-api", "shared", 'e', "fabric",
                new Dictionary<string, object> { ["project_id"] = cfApi, ["dependency_type"] = "required" },
                new Dictionary<string, object> { ["project_id"] = mrApi, ["dependency_type"] = "required" });
            Add("with-pinned-api", "pinned", 'f', "fabric",
                new Dictionary<string, object> { ["project_id"] = cfApi, ["version_id"] = "cfv-306612", ["dependency_type"] = "required" });

            ModCart.Solver CartSolver(params string[] unavailable)
            {
                return new ModCart.Solver(id => unavailable.Contains(id)
                        ? new List<Dictionary<string, object>>() : new List<Dictionary<string, object>> { rows[id] },
                    id => rows.Values.Single(row => Json.Str(row["id"]) == id), id => id, System.Threading.CancellationToken.None)
                    { RequireFabricApi = true };
            }
            var pins = new Dictionary<string, string>();
            var mandatory = CartSolver().Solve("1.21.1", "fabric", new[] { "fabric-root" }, pins);
            var shared = CartSolver().Solve("1.21.1", "fabric", new[] { "with-shared-api", mrApi, cfApi }, pins);
            var fallback = CartSolver(mrApi).Solve("1.21.1", "fabric", new[] { "fabric-root" }, pins);
            var missing = CartSolver(mrApi, cfApi).Solve("1.21.1", "fabric", new[] { "fabric-root" }, pins);
            var exactApi = CartSolver().Solve("1.21.1", "fabric", new[] { "with-pinned-api" }, pins);
            var nonFabric = CartSolver().Solve("1.21.1", "forge", new[] { "forge-root" }, pins);
            if (mandatory == null || !mandatory.ContainsKey(mrApi) || mandatory.Count != 2
                || shared == null || shared.Count != 2 || shared.Keys.Count(k => k == mrApi || k == cfApi) != 1
                || fallback == null || !fallback.ContainsKey(cfApi) || fallback.Count != 2
                || missing != null
                || exactApi == null || !exactApi.TryGetValue(cfApi, out var exact) || Json.Str(exact["id"]) != "cfv-306612"
                || nonFabric == null || nonFabric.Count != 1 || !nonFabric.ContainsKey("forge-root"))
                throw new InvalidOperationException("购物车的 Fabric API 强制安装、合并、精确版本或来源回退错误");
            string fallbackFailure = ModCart.Catalog.CurseForgeFallbackFailureMessage("ModernFix", "26.3",
                new IOException("metadata request failed", new TaskCanceledException()), true);
            if (!fallbackFailure.Contains("ModernFix") || !fallbackFailure.Contains("Minecraft 26.3")
                || !fallbackFailure.Contains("CurseForge") || !fallbackFailure.Contains("Modrinth")
                || fallbackFailure.Contains("TaskCanceledException") || fallbackFailure.Contains("/project/"))
                throw new InvalidOperationException("购物车备用来源失败时没有提供资源名、目标版本和可读原因");
        }

        public static void Run(string logPath)
        {
            Sb.Clear();
            int step = 1;
            try
            {
                Line("PEL 自检  " + DateTime.Now.ToString("s"));
                Line("exe: " + AppDomain.CurrentDomain.BaseDirectory);
                Line("数据目录: " + Store.AppDir);
                Line("系统: " + OsCtx.Current().Name + "/" + OsCtx.Current().Arch);
                Line("");

                var s = Store.LoadSettings();

                var java = Java.Detect(s.JavaPath);
                Line("[1] Java 探测        " + (string.IsNullOrEmpty(java.Cmd) ? "未找到" : java.Version + " (major " + java.Major + ")"));

                step = 2;
                var manifest = McVersion.ManifestAsync().GetAwaiter().GetResult();
                var latest = Json.Obj(manifest["latest"]);
                Line("[2] 版本清单         " + Json.Arr(manifest["versions"]).Length + " 个版本, 最新 " + Json.Str(latest["release"]));

                step = 3;
                var notes = Changelog.NotesAsync().GetAwaiter().GetResult();
                Line("[3] 更新日志         " + notes.Count + " 篇");

                step = 4;
                var installed = Store.ListInstalled(s);
                Line("[4] 已装版本         " + (installed.Count == 0
                    ? "无"
                    : string.Join(", ", installed.Select(v => Json.Str(v["id"]) + (Json.Bool(v["playable"]) ? "" : "(不完整)")))));

                step = 5;
                var target = installed.Count > 0 ? Json.Str(installed[0]["id"]) : "1.12.2";
                var vr = McVersion.ResolveAsync(target).GetAwaiter().GetResult();
                var features = new Dictionary<string, object>();
                var libs = Json.Arr(vr.Data.ContainsKey("libraries") ? vr.Data["libraries"] : null)
                    .Where(l => Rules.Check(Json.Pick(l, "rules"), OsCtx.Current(), features)).ToList();
                Line("[5] 解析 " + target + "  主类 " + Json.Str(vr.Data["mainClass"]) + ", 库 " + libs.Count +
                     ", Java 要求 " + Json.Long(Json.Pick(vr.Data, "javaVersion", "majorVersion"), 8) + "+");

                step = 6;
                var profile = Auth.OfflineProfile(s.PlayerName);
                Line("[6] 离线账户         " + Json.Str(profile["name"]) + "  " + Json.Str(profile["uuid"]));

                step = 7;
                var cmd = Launcher.BuildAsync(target, s, OsCtx.Current(), profile).GetAwaiter().GetResult();
                var cpIdx = cmd.Args.IndexOf("-cp");
                var cp = cpIdx >= 0 ? cmd.Args[cpIdx + 1] : "";
                var entries = cp.Split(';').Where(x => x.Length > 0).ToList();
                var missing = entries.Count(p => !File.Exists(p));
                var gdIdx = cmd.Args.IndexOf("--gameDir");
                Line("[7] 启动参数         " + cmd.Args.Count + " 项, classpath " + entries.Count + " 条, 缺失 " + missing);
                Line("     --gameDir  " + (gdIdx >= 0 && gdIdx + 1 < cmd.Args.Count ? cmd.Args[gdIdx + 1] : "(老版本无此参数)"));
                Line("     工作目录   " + cmd.WorkingDir);

                step = 8;
                var d = Json.Obj(Api.Detail(target).GetAwaiter().GetResult());
                var text = Json.Str(Json.Pick(d, "bodyText"));
                Line("[8] 详情接口         java=" + Json.Long(d["javaMajor"]) + " 库=" + Json.Long(Json.Pick(d, "libraries", "allowed")) +
                     " 已装=" + Json.Bool(d["installed"]) + " 正文=" + (string.IsNullOrEmpty(text) ? "无" : text.Length + " 字符"));

                step = 9;
                var boot = Json.Obj(Api.Bootstrap().GetAwaiter().GetResult());
                var bootInstalled = Json.Arr(Json.Parse(Json.Stringify(boot["installed"]))).Length;
                Line("[9] bootstrap        java=" + Json.Long(Json.Pick(boot, "java", "major")) + " 已装=" +
                     bootInstalled + " 日志=" + Json.Long(Json.Pick(boot, "counts", "notes")) + " 篇");

                Line("");
                Mem.Refresh();
                var eff = Store.EffectiveMemoryMb(s);
                Line("[9c] 内存         物理 " + Mem.TotalMb + "MB / 可用 " + Mem.FreeMb + "MB / 自动 " + Mem.AutoMb() +
                     "MB / 生效 " + eff + "MB / 模式 " + (s.MemoryAuto ? "自动" : "自定义 " + s.MemoryMb + "MB"));
                var srcName = s.Source == 1 ? "仅官方" : (s.Source == 2 ? "仅 BMCLAPI 镜像" : "自动（镜像优先）");
                Line("[9b] 下载源      " + srcName + "   最近成功 URL: " + (string.IsNullOrEmpty(Net.LastUrl) ? "(无)" : Net.LastUrl));
                Line("     镜像示例    " + Net.Mirrored("https://piston-meta.mojang.com/v1/packages/x/1.12.2.json"));
                Line("     库镜像示例  " + Net.Mirrored("https://libraries.minecraft.net/org/ow2/asm/asm-all/5.2/asm-all-5.2.jar"));
                Line("     资源镜像示例 " + Net.Mirrored("https://resources.download.minecraft.net/ab/abcdef"));

                step = 10;
                Line("[10] 目录结构");
                Line("     .minecraft  " + Store.McDir);
                Line("     启动器数据  " + Store.AppDir);
                Line("     版本隔离策略 固定开启");
                foreach (var v in Store.ListInstalled(s))
                    Line("     " + Json.Str(v["id"]).PadRight(10) + " 隔离=" + (Json.Bool(v["indie"]) ? "开" : "关") +
                         "  游戏目录=" + Json.Str(v["gameRoot"]));

                Line("");
                step = 11;
                Line("[11] 强制版本隔离");
                var isolated = Store.ResolveIndie(s, target, vr.Raw);
                var forced = Json.Obj(Api.SetIndie(new Dictionary<string, object> { { "id", target }, { "value", false } }));
                if (!isolated || !Json.Bool(forced["indie"])) throw new InvalidOperationException("版本隔离未被强制开启");
                Line("     旧版关闭请求仍保持隔离 → 游戏目录=" + Json.Str(forced["gameRoot"]));
                var cmd2 = Launcher.BuildAsync(target, Store.LoadSettings(), OsCtx.Current(), profile).GetAwaiter().GetResult();
                var gd2 = cmd2.Args.IndexOf("--gameDir");
                Line("     实际启动的 --gameDir = " + (gd2 >= 0 ? cmd2.Args[gd2 + 1] : "(无)"));
                var xmx = cmd2.Args.FirstOrDefault(a => a.StartsWith("-Xmx"));
                Line("     实际启动的 " + (xmx ?? "(无 -Xmx)") + "（内存模式：" + (s.MemoryAuto ? "自动" : "自定义") + "）");
                Line("");
                Line("全部通过");
            }
            catch (Exception e)
            {
                Line("");
                Environment.ExitCode = 1;
                Line("失败: [" + step + "] " + e);
            }
            finally
            {
                try { File.WriteAllText(logPath, Sb.ToString(), Encoding.UTF8); }
                catch (Exception ex)
                {
                    Environment.ExitCode = 1;
                    Console.Error.WriteLine("写入自检报告失败: " + ex.Message);
                }
            }
        }

        internal static void CheckFabricDependencyVersions(string directory)
        {
            const string required = "0.9.3-beta.5+mc26.3";
            Directory.CreateDirectory(directory);
            Geode.Core.FabricModCompatibility.Metadata Jar(string file, string text)
            {
                string path = Path.Combine(directory, file);
                using (var zip = System.IO.Compression.ZipFile.Open(path, System.IO.Compression.ZipArchiveMode.Create))
                using (var writer = new StreamWriter(zip.CreateEntry("fabric.mod.json").Open()))
                    writer.Write(text);
                return Geode.Core.FabricModCompatibility.Read(path)
                    ?? throw new InvalidOperationException("无法读取测试 JAR 元数据");
            }
            var extra = Jar("extra.jar", "{\"id\":\"sodium-extra\",\"version\":\"0.9.6-beta.4+mc26.3\",\"depends\":{\"sodium\":\"" + required + "\"}}");
            var stable = Jar("stable.jar", "{\"id\":\"sodium\",\"version\":\"0.9.2+mc26.3\"}");
            var wrongBeta = Jar("wrong-beta.jar", "{\"id\":\"sodium\",\"version\":\"0.9.3-beta.6+mc26.3\"}");
            var beta = Jar("beta.jar", "{\"id\":\"sodium\",\"version\":\"" + required + "\"}");
            Dictionary<string, object> Row(string id, string project, string channel, string date, params object[] dependencies)
            {
                var typed = new Geode.Core.ModrinthVersion
                {
                    Id = id, ProjectId = project, VersionType = channel, DatePublished = date,
                    GameVersions = new List<string> { "26.3" }, Loaders = new List<string> { "fabric" },
                    Files = new List<Geode.Core.ModrinthFile> { new Geode.Core.ModrinthFile {
                        Filename = id + ".jar", Url = "https://cdn.modrinth.com/data/" + id + ".jar",
                        Size = 100, Sha1 = new string('a', 40), Primary = true,
                    } }
                };
                typed.Dependencies.AddRange(dependencies.Cast<Geode.Core.ModrinthDependency>());
                return ModCart.Catalog.ModrinthModRow(typed);
            }
            var root = Row("extra-file", "extra", "beta", "2026-11-01",
                new Geode.Core.ModrinthDependency { Type = "required", ProjectId = "sodium" });
            var rows = new List<Dictionary<string, object>> {
                Row("stable", "sodium", "release", "2026-11-01"),
                Row("wrong-beta", "sodium", "beta", "2026-11-02"),
                Row("beta", "sodium", "beta", "2026-11-01")
            };
            var jars = new Dictionary<string, Geode.Core.FabricModCompatibility.Metadata> {
                ["extra-file"] = extra, ["stable"] = stable, ["wrong-beta"] = wrongBeta, ["beta"] = beta
            };
            var solver = new ModCart.Solver(_ => rows, _ => root, id => id, System.Threading.CancellationToken.None)
            {
                ExplicitRootFile = "extra-file",
                InspectFabric = row => jars[Json.Str(row["id"])],
            };
            var pins = new Dictionary<string, string> { ["extra"] = "extra-file" };
            var solution = solver.Solve("26.3", "fabric", new[] { "extra" }, pins);
            if (solution == null || Json.Str(solution["sodium"]["id"]) != "beta")
                throw new InvalidOperationException("求解器没有跳过正式版和不匹配的更新 Beta");
            rows.RemoveAt(2);
            if (solver.Solve("26.3", "fabric", new[] { "extra" }, pins) != null)
                throw new InvalidOperationException("没有兼容前置时不应选择不匹配文件");
            if (Geode.Core.FabricModCompatibility.Conflict(new[] { extra, beta }) != null
                || Geode.Core.FabricModCompatibility.Conflict(new[] { extra }, new[] { stable }) == null
                || Geode.Core.FabricModCompatibility.Conflict(new[] { beta }, new[] { extra, stable }) == null
                || !Geode.Core.FabricModCompatibility.Matches("0.9.3-beta.10", ">=0.9.3-beta.5 <0.9.3")
                || !Geode.Core.FabricModCompatibility.Matches("26.3", "26.3.x")
                || Geode.Core.FabricModCompatibility.Matches("0.9.4", "~0.9.5"))
                throw new InvalidOperationException("Fabric 版本范围或已安装模组冲突校验错误");
        }

        internal static void RunMultiRootOnly(string reportPath)
        {
            var lines = new List<string>();
            string testRoot = Path.Combine(Path.GetTempPath(), "PEL-multiroot-" + Guid.NewGuid().ToString("N"));
            // This self-test is sometimes launched from the release EXE. Keep it
            // isolated from the user's real launcher preferences and folder map.
            byte[] savedSettings = null;
            byte[] savedLibraryFolders = null;
            byte[] savedTaskHistory = null;
            string settingsPath = Store.SettingsFile;
            string libraryFoldersPath = Path.Combine(Store.AppDir, "library-folders.json");
            string taskHistoryPath = Path.Combine(Store.AppDir, "download-history.json");
            try { if (File.Exists(settingsPath)) savedSettings = File.ReadAllBytes(settingsPath); } catch { }
            try { if (File.Exists(libraryFoldersPath)) savedLibraryFolders = File.ReadAllBytes(libraryFoldersPath); } catch { }
            try { if (File.Exists(taskHistoryPath)) savedTaskHistory = File.ReadAllBytes(taskHistoryPath); } catch { }
            var testMetadataFiles = new List<string>();
            try
            {
                string bulkId = "PEL-BulkToggle-" + Guid.NewGuid().ToString("N");
                string bulkRoot = Path.Combine(testRoot, "bulk-toggle-root");
                using (Store.UseGameDir(bulkRoot))
                {
                    string versionDir = Store.VersionDir(Store.LoadSettings(), bulkId);
                    string modsDir = Path.Combine(versionDir, "mods");
                    Directory.CreateDirectory(modsDir);
                    File.WriteAllText(Path.Combine(versionDir, bulkId + ".json"), "{}");
                    File.WriteAllBytes(Path.Combine(modsDir, "batch-active.jar"), new byte[] { 1 });
                    File.WriteAllBytes(Path.Combine(modsDir, "batch-pel.jar.pel"), new byte[] { 2 });
                    File.WriteAllBytes(Path.Combine(modsDir, "batch-disabled.jar.disabled"), new byte[] { 3 });
                    Directory.CreateDirectory(Path.Combine(modsDir, "folder-mod"));
                    var disabledBatch = Json.Obj(GameContent.ToggleMods(new Dictionary<string, object>
                    {
                        { "id", bulkId }, { "enabled", false },
                        { "names", new object[] { "batch-active.jar", "batch-pel.jar.pel", "folder-mod" } }
                    }));
                    if (disabledBatch == null || Convert.ToInt32(disabledBatch["succeeded"]) != 2 || Convert.ToInt32(disabledBatch["failed"]) != 1
                        || !File.Exists(Path.Combine(modsDir, "batch-active.jar.pel"))
                        || !File.Exists(Path.Combine(modsDir, "batch-pel.jar.pel"))
                        || File.Exists(Path.Combine(modsDir, "batch-active.jar")))
                        throw new InvalidOperationException("批量禁用模组或跳过目录时结果不正确");
                    var enabledBatch = Json.Obj(GameContent.ToggleMods(new Dictionary<string, object>
                    {
                        { "id", bulkId }, { "enabled", true },
                        { "names", new object[] { "batch-active.jar.pel", "batch-pel.jar.pel", "batch-disabled.jar.disabled" } }
                    }));
                    if (enabledBatch == null || Convert.ToInt32(enabledBatch["succeeded"]) != 3 || Convert.ToInt32(enabledBatch["failed"]) != 0
                        || !File.Exists(Path.Combine(modsDir, "batch-active.jar"))
                        || !File.Exists(Path.Combine(modsDir, "batch-pel.jar"))
                        || !File.Exists(Path.Combine(modsDir, "batch-disabled.jar")))
                        throw new InvalidOperationException("批量启用模组失败");
                }
                lines.Add("PASS 模组批量启用/禁用、.pel/.disabled 后缀处理及目录项部分失败");

                LauncherGameDirectoryDiscovery.RunFixtureChecks(Path.Combine(testRoot, "discovery-fixtures"), lines);

                const string nettyUrl = "https://libraries.minecraft.net/io/netty/netty-all/4.1.9.Final/netty-all-4.1.9.Final.jar";
                var nettyCandidates = Geode.Core.UrlMap.LibraryCandidates(nettyUrl);
                if (!nettyCandidates.Contains("https://bmclapi2.bangbang93.com/maven/io/netty/netty-all/4.1.9.Final/netty-all-4.1.9.Final.jar")
                    || !nettyCandidates.Contains("https://maven.aliyun.com/repository/public/io/netty/netty-all/4.1.9.Final/netty-all-4.1.9.Final.jar")
                    || !nettyCandidates.Contains(nettyUrl))
                    throw new InvalidOperationException("Mojang Maven 库没有同时保留镜像与官方回退地址");
                lines.Add("PASS netty Maven 依赖保留 BMCLAPI、Aliyun 与 libraries.minecraft.net 多源回退");

                const string neoForgeRuntimeUrl = "https://maven.neoforged.net/releases/cpw/mods/modlauncher/11.0.5/modlauncher-11.0.5.jar";
                var neoForgeRuntimeCandidates = Geode.Core.UrlMap.LibraryCandidates(neoForgeRuntimeUrl);
                if (!neoForgeRuntimeCandidates.Contains(neoForgeRuntimeUrl)
                    || !neoForgeRuntimeCandidates.Contains("https://bmclapi2.bangbang93.com/maven/cpw/mods/modlauncher/11.0.5/modlauncher-11.0.5.jar")
                    || neoForgeRuntimeCandidates.Any(url => url.StartsWith("https://repo.maven.apache.org/", StringComparison.OrdinalIgnoreCase)
                        || url.StartsWith("https://maven.aliyun.com/repository/central/", StringComparison.OrdinalIgnoreCase)
                        || url.StartsWith("https://maven.aliyun.com/repository/public/", StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException("NeoForge cpw.mods 运行库错误地回退到不包含该构件的公共 Maven 仓库");
                lines.Add("PASS NeoForge cpw.mods 运行库只查询 NeoForge/BMCLAPI 仓库，跳过 Maven Central/Aliyun 404 源");

                var irisModrinth = new Geode.Core.ModrinthHit
                {
                    Id = "iris", Slug = "iris", Title = "Iris Shaders", Author = "Iris Team",
                    Source = "Modrinth", ProjectType = "mod",
                };
                var irisCurseForge = new Geode.Core.ModrinthHit
                {
                    Id = "455508", Slug = "irisshaders", Title = "Iris Shaders", Author = "Iris",
                    Source = "CurseForge", ProjectType = "mod",
                };
                if (!Api.SameResourceProject(irisModrinth, irisCurseForge))
                    throw new InvalidOperationException("Iris 的 Modrinth/CurseForge 项目未正确配对");
                var unrelatedMod = new Geode.Core.ModrinthHit
                {
                    Id = "unrelated", Slug = "unrelated-iris-tool", Title = "Iris Shaders", Author = "Other Author",
                    Source = "CurseForge", ProjectType = "mod",
                };
                if (Api.SameResourceProject(irisModrinth, unrelatedMod))
                    throw new InvalidOperationException("Iris 项目配对规则错误地合并了无关项目");
                Api.MergeResourceProviders(irisModrinth, irisCurseForge);
                if (irisModrinth.Source != "CurseForge" || irisModrinth.Id != "455508"
                    || irisModrinth.AlternateSource != "Modrinth" || irisModrinth.AlternateId != "iris")
                    throw new InvalidOperationException("Iris 配对后没有将 CurseForge 设为默认下载来源");
                var aliasModrinth = new Geode.Core.ModrinthHit
                {
                    Id = "alias-mod", Slug = "alias-mod", Title = "Example Utility", Author = "MR Team",
                    Source = "Modrinth", ProjectType = "mod",
                };
                var aliasCurseForge = new Geode.Core.ModrinthHit
                {
                    Id = "123456", Slug = "example-utility-forge", Title = "Example Utility", Author = "Different CF Team",
                    Source = "CurseForge", ProjectType = "mod",
                };
                if (!object.ReferenceEquals(Api.MatchCurseForgeProvider(aliasModrinth, new[] { aliasCurseForge }), aliasCurseForge))
                    throw new InvalidOperationException("不同作者/slug 的唯一同名 CurseForge 项目没有被识别");
                var ambiguousCurseForge = new[]
                {
                    aliasCurseForge,
                    new Geode.Core.ModrinthHit { Id = "654321", Slug = "other-utility", Title = "Example Utility", Author = "Another Team", Source = "CurseForge", ProjectType = "mod" },
                };
                if (Api.MatchCurseForgeProvider(aliasModrinth, ambiguousCurseForge) != null)
                    throw new InvalidOperationException("多个同名 CurseForge 项目时不应猜测来源");
                var compatibleCfVersion = new Dictionary<string, object>
                {
                    { "id", "cfv-1" }, { "project_id", "cf-123456" }, { "pelProjectType", "mod" },
                    { "version_type", "release" }, { "game_versions", new[] { "1.21.1" } }, { "loaders", new[] { "fabric" } },
                    { "files", new object[] { new Dictionary<string, object>
                        {
                            { "filename", "example.jar" }, { "url", "https://mod.mcimirror.top/files/example.jar" },
                            { "source", "CurseForge" }, { "primary", true }, { "size", 100L },
                            { "hashes", new Dictionary<string, object> { { "sha1", new string('a', 40) } } },
                        } } },
                };
                if (!ModCart.HasCompatibleFiles(new[] { compatibleCfVersion }, new[] { "1.21.1" }, new[] { "fabric" })
                    || ModCart.HasCompatibleFiles(new[] { compatibleCfVersion }, new[] { "1.20.1" }, new[] { "forge" }))
                    throw new InvalidOperationException("购物车 CurseForge 兼容性回退判定错误");
                var indexed = ModCart.SupportedIndex(new[] { compatibleCfVersion },
                    new HashSet<string> { "1.21.1", "1.20.1" }, new[] { "fabric", "forge", "neoforge", "vanilla" },
                    System.Threading.CancellationToken.None);
                foreach (string game in new[] { "1.21.1", "1.20.1" })
                foreach (string loader in new[] { "fabric", "forge", "neoforge", "vanilla" })
                    if (indexed.Contains(game + "|" + loader) != ModCart.HasCompatibleFiles(
                        new[] { compatibleCfVersion }, new[] { game }, new[] { loader }))
                        throw new InvalidOperationException("兼容性索引与原判定不一致");
                lines.Add("PASS Iris 与通用跨平台项目优先匹配 CurseForge；同名歧义安全回退，目标环境无 CF 文件时可回退 Modrinth");

                var graph = new Dictionary<string, Dictionary<string, object>>();
                foreach (string fixtureId in new[] { "100", "200", "300", "306612" })
                {
                    var row = new Dictionary<string, object>(compatibleCfVersion)
                    {
                        ["id"] = "cfv-" + fixtureId, ["project_id"] = "cf-" + fixtureId,
                        ["files"] = new object[] { new Dictionary<string, object>(Json.Obj(Json.Arr(compatibleCfVersion["files"])[0]))
                            { ["filename"] = fixtureId + ".jar" } },
                    };
                    if (fixtureId == "100") row["dependencies"] = new object[] {
                        new Dictionary<string, object> { ["project_id"] = "cf-200", ["dependency_type"] = "required" },
                        new Dictionary<string, object> { ["project_id"] = "cf-306612", ["dependency_type"] = "required" },
                    };
                    else if (fixtureId == "200") row["dependencies"] = new object[] { new Dictionary<string, object>
                        { ["project_id"] = "cf-300", ["dependency_type"] = "required" } };
                    graph.Add("cf-" + fixtureId, row);
                }
                graph["P7dR8mSH"] = new Dictionary<string, object>(compatibleCfVersion)
                {
                    ["id"] = "fabric-api-fixture", ["project_id"] = "P7dR8mSH",
                    ["files"] = new object[] { new Dictionary<string, object>(Json.Obj(Json.Arr(compatibleCfVersion["files"])[0]))
                        { ["filename"] = "fabric-api.jar" } },
                };
                var singleModSolver = new ModCart.Solver(id => new List<Dictionary<string, object>> { graph[id] },
                    id => graph.Values.Single(row => Json.Str(row["id"]) == id), id => id, System.Threading.CancellationToken.None)
                    { ExplicitRootFile = "cfv-100" };
                var solution = singleModSolver.Solve("1.21.1", "fabric", new[] { "cf-100" },
                    new Dictionary<string, string> { ["cf-100"] = "cfv-100" });
                if (solution == null || solution.Count != 3 || !solution.ContainsKey("cf-300")
                    || solution.ContainsKey("P7dR8mSH") || solution.ContainsKey("cf-306612") || !singleModSolver.SkippedFabricApi)
                    throw new InvalidOperationException("单独下载 CurseForge 模组时未递归解析前置");
                string dependencySource, dependencyProjectId, dependencyVersionId;
                ModCart.ResolveCurseForgeDependencyIdentity("cf-306612", "cfv-3496769",
                    out dependencySource, out dependencyProjectId, out dependencyVersionId);
                if (dependencySource != "CurseForge" || dependencyProjectId != "306612" || dependencyVersionId != "3496769")
                    throw new InvalidOperationException("CurseForge 前置来源或文件 ID 转换错误");
                ModCart.ResolveCurseForgeDependencyIdentity("P7dR8mSH", "0.166.2+26.3",
                    out dependencySource, out dependencyProjectId, out dependencyVersionId);
                if (dependencySource != "Modrinth" || dependencyProjectId != "P7dR8mSH" || dependencyVersionId != "0.166.2+26.3")
                    throw new InvalidOperationException("Modrinth 前置 ID 被错误地当作 CurseForge ID 或被截断");
                lines.Add("PASS CurseForge 依赖图可混合保留 CurseForge 与 Modrinth 项目 ID，不再把 Fabric API 的 Modrinth ID 传给 CurseForge API");

                string dependencyMods = Path.Combine(testRoot, "resource-dependency-fixture", "mods");
                Directory.CreateDirectory(dependencyMods);
                byte[] dependencyBytes = { 1, 2, 3, 4, 5 };
                string dependencySha1;
                using (var hash = System.Security.Cryptography.SHA1.Create())
                    dependencySha1 = BitConverter.ToString(hash.ComputeHash(dependencyBytes)).Replace("-", "").ToLowerInvariant();
                string prefixedDependency = Path.Combine(dependencyMods, "manually-renamed-fabric-api-copy.jar");
                File.WriteAllBytes(prefixedDependency, dependencyBytes);
                string matchedDependency = Geode.Core.Modrinth.FindVerifiedEquivalentInstalledMod(dependencyMods,
                    new Geode.Core.ModrinthFile { Filename = "fabric-api-fixture.jar", Sha1 = dependencySha1, Size = dependencyBytes.Length });
                if (!string.Equals(matchedDependency, prefixedDependency, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("已安装的改名 Fabric API 文件没有被识别为同一校验文件");
                File.Delete(prefixedDependency);
                File.WriteAllBytes(Path.Combine(dependencyMods, "fabric-api-fixture.jar.disabled"), dependencyBytes);
                if (!string.IsNullOrEmpty(Geode.Core.Modrinth.FindVerifiedEquivalentInstalledMod(dependencyMods,
                    new Geode.Core.ModrinthFile { Filename = "fabric-api-fixture.jar", Sha1 = dependencySha1, Size = dependencyBytes.Length })))
                    throw new InvalidOperationException("已禁用的模组 JAR 被误当作已启用前置");
                File.WriteAllBytes(Path.Combine(dependencyMods, "fabric-api-fixture.jar"), new byte[] { 9, 8, 7, 6, 5 });
                if (!string.IsNullOrEmpty(Geode.Core.Modrinth.FindVerifiedEquivalentInstalledMod(dependencyMods,
                    new Geode.Core.ModrinthFile { Filename = "fabric-api-fixture.jar", Sha1 = dependencySha1, Size = dependencyBytes.Length })))
                    throw new InvalidOperationException("未校验 SHA-1 的同名模组被误当作已安装前置");
                lines.Add("PASS 安装时按 SHA-1 识别已存在的同一 JAR（不依赖文件名），跳过重复下载，忽略 .disabled 与不匹配内容");
                var fabricBaselineSolver = new ModCart.Solver(id => new List<Dictionary<string, object>> { graph[id] },
                    id => graph.Values.Single(row => Json.Str(row["id"]) == id), id => id, System.Threading.CancellationToken.None);
                var fabricBaseline = fabricBaselineSolver.Solve("1.21.1", "fabric", new[] { "cf-300" }, new Dictionary<string, string>());
                var pinnedApiRoot = new Dictionary<string, object>(graph["cf-100"])
                {
                    ["id"] = "cfv-777", ["project_id"] = "cf-777",
                    ["dependencies"] = new object[] { new Dictionary<string, object>
                        { ["project_id"] = "cf-306612", ["version_id"] = "cfv-306612", ["dependency_type"] = "required" } },
                };
                graph["cf-777"] = pinnedApiRoot;
                var pinnedApiSolver = new ModCart.Solver(id => new List<Dictionary<string, object>> { graph[id] },
                    id => graph.Values.Single(row => Json.Str(row["id"]) == id), id => id, System.Threading.CancellationToken.None)
                    { ExplicitRootFile = "cfv-777" };
                var pinnedApi = pinnedApiSolver.Solve("1.21.1", "fabric", new[] { "cf-777" },
                    new Dictionary<string, string> { ["cf-777"] = "cfv-777" });
                var explicitCurseForgeApiSolver = new ModCart.Solver(id => new List<Dictionary<string, object>> { graph[id] },
                    id => graph.Values.Single(row => Json.Str(row["id"]) == id), id => id, System.Threading.CancellationToken.None);
                var explicitCurseForgeApi = explicitCurseForgeApiSolver.Solve("1.21.1", "fabric", new[] { "cf-306612" },
                    new Dictionary<string, string> { ["cf-306612"] = "cfv-306612" });
                var explicitModrinthApiSolver = new ModCart.Solver(id => new List<Dictionary<string, object>> { graph[id] },
                    id => graph.Values.Single(row => Json.Str(row["id"]) == id), id => id, System.Threading.CancellationToken.None);
                var explicitModrinthApi = explicitModrinthApiSolver.Solve("1.21.1", "fabric", new[] { "P7dR8mSH" },
                    new Dictionary<string, string> { ["P7dR8mSH"] = "fabric-api-fixture" });
                if (fabricBaseline == null || fabricBaseline.Count != 1 || fabricBaseline.ContainsKey("P7dR8mSH")
                    || pinnedApi == null || pinnedApi.Count != 1 || pinnedApi.ContainsKey("cf-306612") || !pinnedApiSolver.SkippedFabricApi
                    || explicitCurseForgeApi == null || explicitCurseForgeApi.Count != 1 || !explicitCurseForgeApi.ContainsKey("cf-306612")
                    || explicitModrinthApi == null || explicitModrinthApi.Count != 1 || !explicitModrinthApi.ContainsKey("P7dR8mSH")
                    || !Geode.Core.Modrinth.IsFabricApiDependency("P7dR8mSH", "fabric")
                    || Geode.Core.Modrinth.IsFabricApiDependency("P7dR8mSH", "forge"))
                    throw new InvalidOperationException("Fabric 方案仍无条件附加 API，或 Fabric API 依赖过滤 / 显式根项目处理错误");
                lines.Add("PASS 单模组前置流程维持原策略，显式选择 API 只安装一份");

                CheckFabricCartApi();
                lines.Add("PASS 购物车 Fabric 方案无条件包含一份兼容 Fabric API，保留精确依赖，跨源去重，缺少 API 时不生成方案");

                const string cfRoute = "https://edge.forgecdn.net/files/1/2/fixture.jar";
                const string mrRoute = "https://cdn.modrinth.com/data/fixture/versions/1/fixture.jar";
                var sameFile = new Geode.Core.ModrinthVersion { Files = new List<Geode.Core.ModrinthFile> {
                    new Geode.Core.ModrinthFile { Url = cfRoute, Sha1 = new string('a', 40), Size = 100, Primary = true }
                } };
                if (CurseForgeSearch.MatchingModFile(new[] { sameFile }, new string('a', 40), 100) != sameFile
                    || CurseForgeSearch.MatchingModFile(new[] { sameFile }, new string('a', 40), 101) != null
                    || CurseForgeSearch.MatchingModFile(new[] { sameFile }, new string('b', 40), 100) != null
                    || Geode.Core.FileTransfer.OrderTransferRoutes(new[] { cfRoute, mrRoute })[0] != cfRoute
                    || Geode.Core.FileTransfer.OrderTransferRoutes(new[] {
                        "https://mod.mcimirror.top/files/1/2/fixture.jar", mrRoute })[0] == mrRoute)
                    throw new InvalidOperationException("购物车模组及前置的同文件匹配或 CurseForge 首选路由失效");
                lines.Add("PASS 购物车模组和前置仅在 SHA-1 与大小一致时优先 CurseForge");

                var cfRangeRoutes = Geode.Core.FileTransfer.ModpackResourceCandidates(new[] {
                    "https://edge.forgecdn.net/files/7787/515/idas_forge-1.13.0%2b1.20.1.jar",
                    "https://mod.mcimirror.top/files/7787/515/idas_forge-1.13.0%2b1.20.1.jar",
                    "https://mediafilez.forgecdn.net/files/7787/515/idas_forge-1.13.0%2b1.20.1.jar" }, 0);
                if (!cfRangeRoutes[0].StartsWith("https://mediafilez.forgecdn.net/", StringComparison.OrdinalIgnoreCase)
                    || Geode.Core.ModpackInstaller.DownloadNoProgressTimeoutSeconds < 180
                    || !Geode.Core.Java.ModuleListContains("java.base@21.0.1\r\njdk.zipfs@21.0.1\r\n", "jdk.zipfs")
                    || Geode.Core.Java.ModuleListContains("java.base@21.0.1\r\n", "jdk.zipfs"))
                    throw new InvalidOperationException("CurseForge Range 首选节点、整合包下载等待时间或 Java zipfs 模块检测回归");
                lines.Add("PASS CurseForge Range 优先使用 mediafilez，Java 模块检测识别缺失 jdk.zipfs，整合包网络重试有足够空闲窗口");

                string recentFolder = Environment.GetFolderPath(Environment.SpecialFolder.Recent);
                string desktopFolder = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                if (!string.IsNullOrWhiteSpace(recentFolder) && Directory.Exists(desktopFolder))
                {
                    string resolvedSaveFolder = Api.NormalizeResourceSaveFolder(recentFolder);
                    if (!string.Equals(Path.GetFullPath(resolvedSaveFolder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                        Path.GetFullPath(desktopFolder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("Windows Recent 保存路径没有回退到桌面目录");
                    lines.Add("PASS 资源保存目标误指向 Windows Recent 时自动改到桌面，并返回规范路径");
                }

                var vanillaProfile = new Dictionary<string, object> { { "id", "1.21.11" }, { "type", "release" } };
                var fabricProfile = new Dictionary<string, object>
                {
                    { "id", "fabric-loader-0.19.3-1.21.11" }, { "inheritsFrom", "1.21.11" }, { "type", "release" },
                };
                var sourceWithFabric = new Dictionary<string, Dictionary<string, object>>(StringComparer.OrdinalIgnoreCase)
                {
                    { "1.21.11", vanillaProfile }, { "fabric-loader-0.19.3-1.21.11", fabricProfile },
                };
                var targetWithVanilla = new Dictionary<string, Dictionary<string, object>>(StringComparer.OrdinalIgnoreCase)
                {
                    { "1.21.11", vanillaProfile },
                };
                VersionTransfer.ValidateVersionDependencies("fabric-loader-0.19.3-1.21.11", sourceWithFabric, targetWithVanilla);
                bool blockedRequiredBaseMove = false;
                try { VersionTransfer.ValidateVersionDependencies("1.21.11", sourceWithFabric, targetWithVanilla); }
                catch (InvalidOperationException ex) { blockedRequiredBaseMove = ex.Message.Contains("fabric-loader-0.19.3-1.21.11"); }
                if (!blockedRequiredBaseMove)
                    throw new InvalidOperationException("转移被 Fabric 引用的基础版本时没有阻止单独移动");
                bool blockedMissingTargetBase = false;
                try
                {
                    VersionTransfer.ValidateVersionDependencies("fabric-loader-0.19.3-1.21.11", sourceWithFabric,
                        new Dictionary<string, Dictionary<string, object>>(StringComparer.OrdinalIgnoreCase));
                }
                catch (InvalidOperationException ex) { blockedMissingTargetBase = ex.Message.Contains("1.21.11"); }
                if (!blockedMissingTargetBase)
                    throw new InvalidOperationException("目标目录缺少继承基础版本时仍允许转移加载器配置");
                VersionTransfer.ValidateVersionDependencies("1.21.11", targetWithVanilla,
                    new Dictionary<string, Dictionary<string, object>>(StringComparer.OrdinalIgnoreCase));
                lines.Add("PASS PCL2 风格单目录转移保留继承关系，仅在父版本齐全且无子版本引用时移动一个版本文件夹");

                var displayGraph = new Dictionary<string, Dictionary<string, object>>(StringComparer.OrdinalIgnoreCase)
                {
                    { "1.21.1", new Dictionary<string, object> { { "id", "1.21.1" }, { "mc", "1.21.1" }, { "loader", "vanilla" }, { "type", "release" } } },
                    { "1.21.1-Fabric", new Dictionary<string, object>
                        { { "id", "1.21.1-Fabric" }, { "inheritsFrom", "1.21.1" }, { "type", "instance" } } },
                    { "1.21.1-Forge", new Dictionary<string, object>
                        { { "id", "1.21.1-Forge" }, { "inheritsFrom", "1.21.1" }, { "type", "instance" } } },
                    { "1.21.1-Fabric-0.16", new Dictionary<string, object>
                        { { "id", "1.21.1-Fabric-0.16" }, { "inheritsFrom", "1.21.1" }, { "type", "instance" } } },
                    { "External-Profile", new Dictionary<string, object>
                        { { "id", "External-Profile" }, { "inheritsFrom", "1.21.1" }, { "type", "release" } } },
                    { "Fabric-Intermediate", new Dictionary<string, object>
                        { { "id", "Fabric-Intermediate" }, { "inheritsFrom", "1.21.1" }, { "type", "release" } } },
                    { "Fabric-Intermediate-Instance", new Dictionary<string, object>
                        { { "id", "Fabric-Intermediate-Instance" }, { "inheritsFrom", "Fabric-Intermediate" }, { "type", "instance" } } },
                };
                var layoutGraph = new Dictionary<string, Dictionary<string, object>>(StringComparer.OrdinalIgnoreCase)
                {
                    { "1.21.11", vanillaProfile },
                    { "fabric-loader-0.19.3-1.21.11", new Dictionary<string, object>
                        { { "id", "fabric-loader-0.19.3-1.21.11" }, { "inheritsFrom", "1.21.11" }, { "type", "release" }, { "geodeLoader", "fabric" } } },
                    { "Fabulously Optimized", new Dictionary<string, object>
                        { { "id", "Fabulously Optimized" }, { "inheritsFrom", "fabric-loader-0.19.3-1.21.11" }, { "type", "release" }, { "geodeModpack", "Fabulously Optimized" } } },
                };
                var loaderHelpers = VersionLifecycle.LoaderDependencies(layoutGraph, "Fabulously Optimized");
                if (!loaderHelpers.SetEquals(new[] { "fabric-loader-0.19.3-1.21.11" }))
                    throw new InvalidOperationException("整合包物理布局整理候选包含原版基础版本或漏掉加载器中间目录");
                lines.Add("PASS 整合包布局整理只选中未被实例引用的加载器中间配置，保留原版基础版本");
                var staleTargetRecord = new InstanceRecord { Id = "transfer-fixture", Name = "过期登记", Mc = "1.20.1" };
                var retainedTargetRecord = new InstanceRecord { Id = "unrelated-fixture", Name = "保留实例", Mc = "1.21.1" };
                var sourceTransferRecord = new InstanceRecord { Id = "transfer-fixture", Name = "源实例", Mc = "1.21.4", Loader = "fabric" };
                var targetRecordsAfterTransfer = VersionTransfer.BuildTargetInstanceRecords(
                    new[] { staleTargetRecord, retainedTargetRecord }, "transfer-fixture", sourceTransferRecord);
                if (targetRecordsAfterTransfer.Count != 2
                    || targetRecordsAfterTransfer.Count(record => record.Id == "transfer-fixture" && record.Name == "源实例" && record.Mc == "1.21.4") != 1
                    || targetRecordsAfterTransfer.Any(record => record.Id == "transfer-fixture" && record.Name == "过期登记")
                    || !targetRecordsAfterTransfer.Any(record => record.Id == "unrelated-fixture"))
                    throw new InvalidOperationException("版本转移没有替换目标中的过期登记，或影响了无关实例");
                lines.Add("PASS 目标缺少版本文件夹时，转移会替换同 ID 过期登记并保留无关实例");
                Action<string, string[], InstanceRecord[], string[]> checkDisplay = (name, ids, records, expected) =>
                {
                    var rows = ids.Select(id => new Dictionary<string, object>(displayGraph[id])).ToList();
                    var actual = StartupVersions.FilterDisplayDependencies(rows, records, displayGraph)
                        .Select(row => Json.Str(row["id"]))
                        .OrderBy(id => id, StringComparer.OrdinalIgnoreCase).ToArray();
                    var wanted = expected.OrderBy(id => id, StringComparer.OrdinalIgnoreCase).ToArray();
                    if (!actual.SequenceEqual(wanted, StringComparer.OrdinalIgnoreCase))
                        throw new InvalidOperationException("版本显示过滤测试失败：" + name + "；实际=" + string.Join(",", actual));
                    lines.Add("PASS 版本显示过滤：" + name);
                };
                var fabricRecord = new InstanceRecord { Id = "1.21.1-Fabric", Mc = "1.21.1", Loader = "fabric" };
                var forgeRecord = new InstanceRecord { Id = "1.21.1-Forge", Mc = "1.21.1", Loader = "forge" };
                var fabricOldRecord = new InstanceRecord { Id = "1.21.1-Fabric-0.16", Mc = "1.21.1", Loader = "fabric" };
                var helperRecord = new InstanceRecord { Id = "Fabric-Intermediate-Instance", Mc = "1.21.1", Loader = "fabric" };
                checkDisplay("只有原版（无实例登记）", new[] { "1.21.1" }, new InstanceRecord[0], new[] { "1.21.1" });
                checkDisplay("只有 Fabric 实例", new[] { "1.21.1-Fabric" },
                    new[] { fabricRecord }, new[] { "1.21.1-Fabric" });
                checkDisplay("原版 + Fabric", new[] { "1.21.1", "1.21.1-Fabric" },
                    new[] { fabricRecord }, new[] { "1.21.1", "1.21.1-Fabric" });
                checkDisplay("原版 + Forge", new[] { "1.21.1", "1.21.1-Forge" },
                    new[] { forgeRecord }, new[] { "1.21.1", "1.21.1-Forge" });
                checkDisplay("原版 + Fabric + Forge", new[] { "1.21.1", "1.21.1-Fabric", "1.21.1-Forge" },
                    new[] { fabricRecord, forgeRecord }, new[] { "1.21.1", "1.21.1-Fabric", "1.21.1-Forge" });
                checkDisplay("多个不同 Fabric Loader 版本不互相覆盖", new[] { "1.21.1", "1.21.1-Fabric", "1.21.1-Fabric-0.16" },
                    new[] { fabricRecord, fabricOldRecord }, new[] { "1.21.1", "1.21.1-Fabric", "1.21.1-Fabric-0.16" });
                checkDisplay("外部继承配置不隐藏独立原版", new[] { "1.21.1", "External-Profile" },
                    new InstanceRecord[0], new[] { "1.21.1", "External-Profile" });
                checkDisplay("纯中间配置仍折叠，独立原版保留", new[] { "1.21.1", "Fabric-Intermediate", "Fabric-Intermediate-Instance" },
                    new[] { helperRecord }, new[] { "1.21.1", "Fabric-Intermediate-Instance" });

                string displayCacheRoot = Path.Combine(testRoot, "display-cache", ".minecraft");
                Directory.CreateDirectory(displayCacheRoot);
                try
                {
                    using (Store.UseGameDir(displayCacheRoot))
                    {
                        var displaySettings = new Settings { GameDir = displayCacheRoot, GameDirs = new List<string> { displayCacheRoot }, PlayerName = "PELTest" };
                        testMetadataFiles.Add(Instances.MetadataPath);
                        Action<string, Dictionary<string, object>> writeVersion = (id, profile) =>
                        {
                            string versionDir = Store.VersionDir(displaySettings, id);
                            Directory.CreateDirectory(versionDir);
                            File.WriteAllBytes(Path.Combine(versionDir, id + ".jar"), new byte[] { 1, 2, 3, 4 });
                            File.WriteAllText(Path.Combine(versionDir, id + ".json"), Json.Stringify(profile), Encoding.UTF8);
                        };
                        writeVersion("1.21.1", new Dictionary<string, object>
                        {
                            { "id", "1.21.1" }, { "type", "release" }, { "mainClass", "net.minecraft.client.main.Main" },
                            { "releaseTime", "2026-11-22T00:00:00Z" }, { "libraries", new object[0] },
                        });
                        writeVersion("1.21.1-Fabric", new Dictionary<string, object>
                        {
                            { "id", "1.21.1-Fabric" }, { "type", "instance" }, { "inheritsFrom", "1.21.1" },
                            { "geodeMinecraft", "1.21.1" }, { "geodeLoader", "fabric" }, { "geodeLoaderVersion", "0.16.0" },
                            { "mainClass", "net.minecraft.client.main.Main" }, { "releaseTime", "2026-11-22T00:00:00Z" },
                            { "libraries", new object[0] },
                        });
                        Instances.Add(new InstanceRecord { Id = "1.21.1-Fabric", Name = "1.21.1-Fabric", Mc = "1.21.1", Loader = "fabric" });

                        string cacheKey = StartupVersions.CacheKeyForRoot(displayCacheRoot);
                        StartupVersions.RemoveRootCache(displayCacheRoot);
                        Cache.Write(cacheKey, Json.Stringify(new Dictionary<string, object>
                        {
                            { "fingerprint", "v5|legacy-filtered-cache" },
                            { "versions", new List<object> { new Dictionary<string, object> { { "id", "1.21.1-Fabric" }, { "type", "instance" } } } },
                        }));
                        int logStart = Geode.Core.Log.Snapshot().Length;
                        var rebuilt = StartupVersions.Read(displaySettings);
                        string[] rebuiltIds = rebuilt.Select(row => Json.Str(row["id"])).OrderBy(id => id, StringComparer.OrdinalIgnoreCase).ToArray();
                        var rebuildLogs = Geode.Core.Log.Snapshot().Skip(logStart);
                        if (!rebuiltIds.SequenceEqual(new[] { "1.21.1", "1.21.1-Fabric" }, StringComparer.OrdinalIgnoreCase)
                            || !rebuildLogs.Any(line => line.Contains("版本列表重建")))
                            throw new InvalidOperationException("旧缓存重建没有恢复独立原版版本；实际=" + string.Join(",", rebuiltIds)
                                + "；日志=" + string.Join(" | ", rebuildLogs));

                        // Normal reads are side-effect free. Only the real startup warm-up
                        // is allowed to persist a rebuilt, stable version snapshot.
                        StartupVersions.WarmAtStartup(displaySettings);
                        var stored = Json.Obj(Cache.Read(cacheKey, 0));
                        if (Json.Str(Json.Pick(stored, "fingerprint")) != StartupVersions.Fingerprint(displaySettings)
                            || !Json.Arr(Json.Pick(stored, "versions")).Select(Json.Obj).Any(row => Json.Str(row["id"]) == "1.21.1"))
                            throw new InvalidOperationException("重建后的版本缓存未保存原版项或新指纹");

                        int cacheLogStart = Geode.Core.Log.Snapshot().Length;
                        var cached = StartupVersions.Read(displaySettings);
                        if (!cached.Select(row => Json.Str(row["id"]))
                                .OrderBy(id => id, StringComparer.OrdinalIgnoreCase)
                                .SequenceEqual(new[] { "1.21.1", "1.21.1-Fabric" }, StringComparer.OrdinalIgnoreCase)
                            || !Geode.Core.Log.Snapshot().Skip(cacheLogStart).Any(line => line.Contains("版本列表缓存命中")))
                            throw new InvalidOperationException("缓存命中时原版版本显示状态不一致");
                        lines.Add("PASS 版本列表缓存：旧指纹重建后，缓存命中仍保留独立原版");
                    }
                }
                finally { StartupVersions.RemoveRootCache(displayCacheRoot); }

                string rootA = Path.Combine(testRoot, "A", ".minecraft");
                string rootB = Path.Combine(testRoot, "B", ".minecraft");
                string id = "duplicate-test-instance";
                Directory.CreateDirectory(rootA);
                Directory.CreateDirectory(rootB);
                using (Store.UseGameDir(rootB))
                {
                    var contextTask = Tasks.Run("selftest", "game-root-context", async tick =>
                    {
                        if (!string.Equals(Store.McDir, rootB, StringComparison.OrdinalIgnoreCase))
                            throw new InvalidOperationException("后台任务启动时没有保留请求指定的游戏目录");
                        await Task.Delay(10).ConfigureAwait(false);
                        if (!string.Equals(Store.McDir, rootB, StringComparison.OrdinalIgnoreCase))
                            throw new InvalidOperationException("后台任务异步续接后丢失请求指定的游戏目录");
                        return new Dictionary<string, object>();
                    }, taskGameDir: rootB);
                    contextTask.GetAwaiter().GetResult();
                }
                if (Tasks.Current.State != "done") throw new InvalidOperationException("后台任务目录上下文检查未成功完成");
                lines.Add("PASS 后台安装任务跨 Task.Run/await 后仍固定使用请求指定的游戏目录");
                var settings = new Settings { GameDir = rootA, GameDirs = new List<string> { rootA, rootB }, PlayerName = "PELTest" };
                Store.SaveSettings(settings);
                Store.ApplySavedDefaultGameDir();
                Geode.Core.Paths.InitFromLauncher();
                settings = Store.LoadSettings();
                byte[] beforeReadOnlyDetection = File.ReadAllBytes(settingsPath);
                LauncherGameDirectoryDiscovery.Discover(true);
                if (!File.ReadAllBytes(settingsPath).SequenceEqual(beforeReadOnlyDetection))
                    throw new InvalidOperationException("仅检测目录时修改了 PEL 的存储设置");
                lines.Add("PASS 只读检测不会自动导入或更改 PEL 存储设置");
                using (Store.UseGameDir(rootA)) testMetadataFiles.Add(Instances.MetadataPath);
                using (Store.UseGameDir(rootB)) testMetadataFiles.Add(Instances.MetadataPath);

                Action<string, string> createFixture = (root, mc) =>
                {
                    using (Store.UseGameDir(root))
                    {
                        string versionDir = Store.VersionDir(settings, id);
                        Directory.CreateDirectory(versionDir);
                        File.WriteAllBytes(Path.Combine(versionDir, id + ".jar"), new byte[] { 1, 2, 3, 4 });
                        var json = new Dictionary<string, object>
                        {
                            { "id", id }, { "type", "instance" }, { "mainClass", "net.minecraft.client.main.Main" },
                            { "geodeMinecraft", mc }, { "geodeLoader", "fabric" }, { "geodeLoaderVersion", "0.15.0" },
                            { "libraries", new object[0] },
                            { "minecraftArguments", "--username ${auth_player_name} --version ${version_name} --gameDir ${game_directory} --assetsDir ${assets_root} --assetIndex ${assets_index_name} --uuid ${auth_uuid} --accessToken ${auth_access_token}" },
                        };
                        File.WriteAllText(Path.Combine(versionDir, id + ".json"), Json.Stringify(json), Encoding.UTF8);
                        Instances.Add(new InstanceRecord { Id = id, Name = id, Mc = mc, Loader = "fabric", LoaderVersion = "0.15.0" });
                    }
                };

                createFixture(rootA, "1.20.1");
                createFixture(rootB, "1.21.1");

                var rows = StartupVersions.ReadAll(settings).Where(v => Json.Str(v["id"]) == id).ToList();
                if (rows.Count != 2 || !rows.Any(v => string.Equals(Json.Str(v["gameDir"]), rootA, StringComparison.OrdinalIgnoreCase))
                    || !rows.Any(v => string.Equals(Json.Str(v["gameDir"]), rootB, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException("多目录扫描未将同名实例识别为两条独立记录");
                lines.Add("PASS 同名版本在两个目录中分别扫描");

                var keybindTargets = Json.Arr(Json.Pick(KeybindProfiles.List(), "versions")).Select(Json.Obj)
                    .Where(v => Json.Str(Json.Pick(v, "id")) == id).ToList();
                var configTargets = Json.Arr(Json.Pick(ModConfigProfiles.List(), "versions")).Select(Json.Obj)
                    .Where(v => Json.Str(Json.Pick(v, "id")) == id).ToList();
                var keybindKeys = new HashSet<string>(keybindTargets.Select(v => Json.Str(v["key"])), StringComparer.OrdinalIgnoreCase);
                if (keybindTargets.Count != 2 || configTargets.Count != 2 || keybindKeys.Count != 2
                    || !keybindKeys.SetEquals(configTargets.Select(v => Json.Str(v["key"]))))
                    throw new InvalidOperationException("键位/模组配置实例列表未与多目录游戏库对齐");
                lines.Add("PASS 键位和模组配置管理均识别两个实际目录的同名实例，操作标识不冲突");

                var profile = Auth.OfflineProfile("PELTest");
                foreach (string root in new[] { rootA, rootB })
                {
                    using (Store.UseGameDir(root))
                    {
                        var command = Launcher.BuildAsync(id, settings, OsCtx.Current(), profile).GetAwaiter().GetResult();
                        string expected = Path.GetFullPath(Store.VersionDir(settings, id));
                        int gameDirArg = command.Args.IndexOf("--gameDir");
                        if (!string.Equals(Path.GetFullPath(command.WorkingDir), expected, StringComparison.OrdinalIgnoreCase)
                            || gameDirArg < 0 || !string.Equals(Path.GetFullPath(command.Args[gameDirArg + 1]), expected, StringComparison.OrdinalIgnoreCase))
                            throw new InvalidOperationException("启动参数没有绑定到实例所属目录：" + root);
                    }
                }
                RunningGame processA = null, processB = null;
                string expectedA, expectedB;
                using (Store.UseGameDir(rootA)) expectedA = Path.GetFullPath(Store.VersionDir(settings, id));
                using (Store.UseGameDir(rootB)) expectedB = Path.GetFullPath(Store.VersionDir(settings, id));
                string shell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");
                Func<string, RunningGame> startProbe = root =>
                {
                    using (Store.UseGameDir(root))
                    {
                        var probe = new LaunchCommand
                        {
                            WorkingDir = Store.VersionDir(settings, id),
                            Version = new Dictionary<string, object> { { "id", id } },
                            Args = new List<string> { "/c", "ping", "-n", "5", "127.0.0.1", ">nul" },
                        };
                        return Launcher.Start(shell, probe, settings);
                    }
                };
                try
                {
                    processA = startProbe(rootA);
                    processB = startProbe(rootB);
                    if (!Launcher.IsRunning(id, rootA) || !Launcher.IsRunning(id, rootB)
                        || !string.Equals(Path.GetFullPath(processA.Process.StartInfo.WorkingDirectory), expectedA, StringComparison.OrdinalIgnoreCase)
                        || !string.Equals(Path.GetFullPath(processB.Process.StartInfo.WorkingDirectory), expectedB, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("相同 ID 的两个目录未能独立启动或保留各自工作目录");
                }
                finally
                {
                    foreach (var game in new[] { processA, processB }.Where(g => g != null))
                    {
                        try { game.StopRequested = true; if (game.Process != null && !game.Process.HasExited) game.Process.Kill(); } catch { }
                        try { if (game.Process != null) game.Process.WaitForExit(5000); } catch { }
                    }
                }
                lines.Add("PASS 同名实例分别构造启动参数并启动独立工作目录进程");

                string modA, modB;
                using (Store.UseGameDir(rootA))
                {
                    modA = Path.Combine(Store.VersionDir(settings, id), "mods", "fixture.jar");
                    Directory.CreateDirectory(Path.GetDirectoryName(modA));
                    File.WriteAllBytes(modA, new byte[] { 5, 6, 7 });
                }
                using (Store.UseGameDir(rootB))
                {
                    modB = Path.Combine(Store.VersionDir(settings, id), "mods", "fixture.jar");
                    Directory.CreateDirectory(Path.GetDirectoryName(modB));
                    File.WriteAllBytes(modB, new byte[] { 8, 9, 10 });
                }
                using (Store.UseGameDir(rootA))
                {
                    var requestRoot = Store.ResolveRequestGameDir("/api/resource/install", new Dictionary<string, object> { { "id", id }, { "gameDir", rootA } });
                    if (!string.Equals(requestRoot, Store.NormalizeMcDir(rootA), StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("资源安装请求没有保留明确的目标目录");
                    GameContent.ToggleMod(new Dictionary<string, object> { { "id", id }, { "name", "fixture.jar" }, { "enabled", false } });
                }
                if (File.Exists(modA) || !File.Exists(modA + ".pel") || !File.Exists(modB))
                    throw new InvalidOperationException("模组管理操作影响了错误的游戏目录");
                lines.Add("PASS 模组操作按目录隔离，未改动另一目录的同名实例");

                using (Store.UseGameDir(rootA))
                {
                    var deletion = Json.Obj(Api.Dispatch("/api/version/delete",
                        new Dictionary<string, object> { { "id", id }, { "gameDir", rootA } }).GetAwaiter().GetResult());
                    if (deletion == null || !Json.Bool(Json.Pick(deletion, "started")))
                        throw new InvalidOperationException("删除请求没有启动后台任务");
                }
                var deletionWait = System.Diagnostics.Stopwatch.StartNew();
                while (Tasks.Busy && deletionWait.Elapsed < TimeSpan.FromSeconds(30)) Task.Delay(50).GetAwaiter().GetResult();
                if (Tasks.Current.State != "done") throw new InvalidOperationException("后台删除任务未成功完成：" + Tasks.Current.Error);
                if (Directory.Exists(Path.Combine(rootA, "versions", id)) || !Directory.Exists(Path.Combine(rootB, "versions", id))
                    || Instances.LoadAll().Count(r => string.Equals(r.Id, id, StringComparison.OrdinalIgnoreCase)) != 1)
                    throw new InvalidOperationException("删除实例时未能只删除指定目录中的同名版本");
                lines.Add("PASS 删除实例只移除指定目录中的版本与元数据");

                string retainedWorld = Path.Combine(rootA, "saves", "keep-world");
                Directory.CreateDirectory(retainedWorld);
                File.WriteAllText(Path.Combine(retainedWorld, "level.dat"), "keep");
                Api.Dispatch("/api/storage/remove", new Dictionary<string, object> { { "path", rootA } }).GetAwaiter().GetResult();
                var saved = Store.LoadSettings();
                var persistedFolders = Geode.Core.Json.AsObject(Geode.Core.Json.Parse(File.ReadAllText(libraryFoldersPath, Encoding.UTF8)));
                if (persistedFolders == null
                    || Geode.Core.Json.AsArray(persistedFolders.ContainsKey("folders") ? persistedFolders["folders"] : null) == null
                    || Geode.Core.Json.AsObject(persistedFolders.ContainsKey("assignments") ? persistedFolders["assignments"] : null) == null
                    || Geode.Core.Json.AsObject(persistedFolders.ContainsKey("versionOrders") ? persistedFolders["versionOrders"] : null) == null)
                    throw new InvalidOperationException("保存后的游戏文件夹映射 JSON 结构不完整");
                lines.Add("PASS 游戏文件夹映射保存为有效 JSON 数组并隔离测试配置");
                var remaining = StartupVersions.ReadAll(saved);
                if (!Directory.Exists(retainedWorld) || saved.GameDirs.Any(path => string.Equals(path, rootA, StringComparison.OrdinalIgnoreCase))
                    || remaining.Any(v => string.Equals(Json.Str(v["gameDir"]), rootA, StringComparison.OrdinalIgnoreCase))
                    || !remaining.Any(v => string.Equals(Json.Str(v["gameDir"]), rootB, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException("移除目录时未保留磁盘文件，或仍显示已移除目录的实例");
                lines.Add("PASS 移除目录清除 PEL 引用并保留磁盘文件");

                string rootC = Path.Combine(testRoot, "C", ".minecraft");
                Directory.CreateDirectory(rootC);
                createFixture(rootC, "1.22-test");
                using (Store.UseGameDir(rootC)) testMetadataFiles.Add(Instances.MetadataPath);
                Api.AddImportedLauncherDirectories(new List<string> { rootC });
                var afterImportScan = StartupVersions.ReadAll(Store.LoadSettings());
                if (!Store.LoadSettings().GameDirs.Any(path => string.Equals(path, rootC, StringComparison.OrdinalIgnoreCase))
                    || !afterImportScan.Any(v => string.Equals(Json.Str(v["gameDir"]), rootC, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(Json.Str(v["id"]), id, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException("通过现有存储添加逻辑加入目录后，版本扫描未刷新出新实例");
                lines.Add("PASS 复用存储添加逻辑后，游戏库版本扫描显示新目录实例");

                string deletionRoot = Path.Combine(testRoot, "delete-performance", ".minecraft");
                using (Store.UseGameDir(deletionRoot)) testMetadataFiles.Add(Instances.MetadataPath);
                VersionDeletionService.RunSelfChecks(testRoot, lines);
                lines.Add("全部多目录检查通过");
            }
            catch (Exception ex)
            {
                lines.Add("FAIL " + ex);
                Environment.ExitCode = 1;
            }
            finally
            {
                foreach (string metadataPath in testMetadataFiles.Distinct(StringComparer.OrdinalIgnoreCase))
                    try { if (File.Exists(metadataPath)) File.Delete(metadataPath); } catch { }
                try
                {
                    if (savedSettings != null) File.WriteAllBytes(settingsPath, savedSettings);
                    else if (File.Exists(settingsPath)) File.Delete(settingsPath);
                }
                catch { }
                try
                {
                    if (savedLibraryFolders != null) File.WriteAllBytes(libraryFoldersPath, savedLibraryFolders);
                    else if (File.Exists(libraryFoldersPath)) File.Delete(libraryFoldersPath);
                }
                catch { }
                try
                {
                    if (savedTaskHistory != null) File.WriteAllBytes(taskHistoryPath, savedTaskHistory);
                    else if (File.Exists(taskHistoryPath)) File.Delete(taskHistoryPath);
                }
                catch { }
                try { Store.ApplySavedDefaultGameDir(); Geode.Core.Paths.InitFromLauncher(); } catch { }
                try { if (Directory.Exists(testRoot)) Directory.Delete(testRoot, true); } catch { }
                try { Directory.CreateDirectory(Path.GetDirectoryName(reportPath)); File.WriteAllLines(reportPath, lines, new UTF8Encoding(false)); } catch { }
            }
        }
    }
}
