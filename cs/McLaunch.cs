using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Pel
{
    internal sealed class LaunchCommand
    {
        public string FileName;
        public List<string> Args = new List<string>();
        public string WorkingDir;
        public bool Indie;
        public Dictionary<string, object> Version;
        internal int MainClassIndex;
        internal readonly List<LaunchLibrary> LaunchLibraries = new List<LaunchLibrary>();
    }

    internal sealed class RunningGame
    {
        public int Pid;
        public string Key;
        public string Version;
        public string GameDir;
        public string WorkingDir;
        public string LogPath;
        public long StartedAt;
        public readonly List<string> Tail = new List<string>();
        public int? ExitCode;
        public Process Process;
        public bool StopRequested;
        /// <summary>starting = 进程已起但游戏还没初始化好；running = 主循环已跑起来</summary>
        public string State = "starting";
    }

    internal static class Launcher
    {
        public static readonly Dictionary<string, RunningGame> Running = new Dictionary<string, RunningGame>();
        // Synchronizes option-file updates with process startup and runtime checks.
        public static readonly object OptionsGate = new object();

        public static bool IsRunning(string version, string gameDir = null)
        {
            string root = gameDir ?? Store.McDir;
            lock (Running) return Running.Values.Any(r =>
            {
                if (!string.Equals(r.Version, version, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(r.GameDir, root, StringComparison.OrdinalIgnoreCase)) return false;
                try { if (r.Process != null && r.Process.HasExited) return false; }
                catch { }
                return true;
            });
        }

        /// <summary>arguments 数组里既有字符串也有 {rules, value}</summary>
        private static List<string> PickArgs(object listObj, OsCtx ctx, Dictionary<string, object> features)
        {
            var outList = new List<string>();
            foreach (var item in Json.Arr(listObj))
            {
                if (item is string) { outList.Add((string)item); continue; }
                var o = Json.Obj(item);
                if (o == null) continue;
                if (!Rules.Check(o.ContainsKey("rules") ? o["rules"] : null, ctx, features)) continue;
                var v = o.ContainsKey("value") ? o["value"] : null;
                var arr = v as object[];
                if (arr != null) outList.AddRange(arr.Select(x => Json.Str(x)));
                else if (v is string) outList.Add((string)v);
            }
            return outList;
        }

        internal static List<string> PickGameArguments(Dictionary<string, object> data, OsCtx ctx,
            Dictionary<string, object> features)
        {
            var args = Json.Obj(Json.Pick(data, "arguments"));
            if (args != null && args.ContainsKey("game")) return PickArgs(args["game"], ctx, features);
            return Json.Str(Json.Pick(data, "minecraftArguments"), "")
                .Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries).ToList();
        }

        public static async Task<LaunchCommand> BuildAsync(string versionId, Settings s, OsCtx ctx, Dictionary<string, object> profile)
            => await BuildCommandAsync(versionId, s, ctx, profile, true).ConfigureAwait(false);

        internal static Task<LaunchCommand> BuildInstallCheckAsync(string versionId, Settings s, OsCtx ctx)
            => BuildCommandAsync(versionId, s, ctx, new Dictionary<string, object>
            {
                ["name"] = "PELInstallCheck", ["uuid"] = "00000000000000000000000000000001",
                ["accessToken"] = "0", ["userType"] = "legacy",
            }, false);

        private static async Task<LaunchCommand> BuildCommandAsync(string versionId, Settings s, OsCtx ctx,
            Dictionary<string, object> profile, bool prepareGameDirectory)
        {
            var vr = await McVersion.ResolveAsync(versionId).ConfigureAwait(false);
            var data = vr.Data;
            var id = Json.Str(data["id"]);
            var features = new Dictionary<string, object>();

            // 版本隔离：隔离时游戏档案目录是整个 versions\<id>\，否则是 .minecraft 根
            var indie = Store.ResolveIndie(s, id, data);
            var gameRoot = Store.GameRoot(s, id, indie);
            var launchInstance = Instances.Find(id);
            string mcVersion = launchInstance != null && !string.IsNullOrEmpty(launchInstance.Mc)
                ? launchInstance.Mc
                : Json.Str(data.ContainsKey("inheritsFrom") ? data["inheritsFrom"] : null, id);
            if (prepareGameDirectory) EnsureChineseLanguage(gameRoot, mcVersion);

            // 26.3 的 JVM 参数使用 ${natives_directory}/java 作为 java.library.path；
            // 原生解压目录不存在时 LWJGL 会直接报「Failed to find an appropriate directory」。
            string nativesDir = Store.NativesDir(s, id);
            string nativeTemp = Path.Combine(nativesDir, "tmp");
            if (prepareGameDirectory)
            {
                Directory.CreateDirectory(Path.Combine(nativesDir, "java"));
                Directory.CreateDirectory(nativeTemp);
            }

            var libs = McVersion.RuntimeLibraries(data, ctx, features);

            var cpParts = new List<string>();
            var launchLibraries = new List<LaunchLibrary>();
            foreach (var l in libs)
            {
                var library = LaunchLibrary.FromMetadata(l, Store.LibrariesDir(s));
                if (library == null) continue;
                if (string.IsNullOrWhiteSpace(library.Url) && !File.Exists(Geode.Core.U.IoPath(library.Path)))
                    throw new IOException("安装器提供的本地运行库缺失：" + library.Coordinate + "。该库没有下载地址，请修复或重新安装对应加载器。");
                cpParts.Add(library.Path);
                launchLibraries.Add(library);
            }
            // OptiFine 的安装 jar 里也带了一份打过补丁的 Minecraft 类
            // （例如 1.8.9 的 aly.class）。如果它排在客户端 jar 前面，
            // FML 的 deobf 校验会先读到 OptiFine 的类并报 binary discrepancy。
            // 把客户端 jar 放到 classpath 最前面，保证 FML 校验的是干净类。
            cpParts.Insert(0, Store.ClientJar(s, id));
            foreach (string path in cpParts) VersionLifecycle.RequireLaunchPath(path);
            var classpath = string.Join(";", cpParts.Distinct(StringComparer.OrdinalIgnoreCase));

            var assetIndex = Json.Obj(Json.Pick(data, "assetIndex"));
            var assetsId = Json.Str(Json.Pick(assetIndex, "id"), Json.Str(Json.Pick(data, "assets"), "legacy"));
            if (assetIndex != null)
                assetsId = AssetIndexPaths.Resolve(Path.Combine(Store.AssetsDir(s), "indexes"), assetsId,
                    Json.Str(Json.Pick(assetIndex, "sha1")), Json.Long(Json.Pick(assetIndex, "size"))).Id;

            var subs = new Dictionary<string, string>
            {
                { "auth_player_name", Json.Str(profile["name"]) },
                { "auth_uuid", Json.Str(profile["uuid"]) },
                { "auth_access_token", Json.Str(profile["accessToken"]) },
                { "auth_session", Json.Str(profile["accessToken"]) },
                { "user_type", Json.Str(profile["userType"]) },
                { "version_name", id },
                { "version_type", Geode.Core.Launcher.GameVersionType(Json.Str(data.ContainsKey("type") ? data["type"] : null, "release")) },
                { "game_directory", gameRoot },
                { "game_assets", Path.Combine(Store.AssetsDir(s), "virtual", assetsId) },
                { "assets_root", Store.AssetsDir(s) },
                { "assets_index_name", assetsId },
                { "natives_directory", Store.NativesDir(s, id) },
                { "library_directory", Store.LibrariesDir(s) },
                { "classpath", classpath },
                { "classpath_separator", ";" },
                { "launcher_name", "PEL" },
                { "launcher_version", LauncherUpdater.CurrentVersion() },
                { "user_properties", "{}" },
                { "clientid", "" },
                { "auth_xuid", Json.Str(profile.ContainsKey("xuid") ? profile["xuid"] : null, "") },
                { "resolution_width", "1280" },
                { "resolution_height", "720" },
            };

            Func<string, string> sub = text =>
            {
                if (string.IsNullOrEmpty(text)) return text;
                var sb = new StringBuilder(text);
                foreach (var kv in subs) sb.Replace("${" + kv.Key + "}", kv.Value);
                return sb.ToString();
            };

            List<string> jvm;
            var argsObj = Json.Obj(data.ContainsKey("arguments") ? data["arguments"] : null);
            if (argsObj != null && argsObj.ContainsKey("jvm"))
            {
                jvm = PickArgs(argsObj["jvm"], ctx, features).ToList();
                LaunchDependencies.NormalizeGeneratedClasspath(jvm, classpath);
                jvm = jvm.Select(sub).ToList();
                if (!jvm.Any(a => a.StartsWith("-Djava.library.path")))
                    jvm.Add("-Djava.library.path=" + Store.NativesDir(s, id));
            }
            else
            {
                jvm = new List<string>
                {
                    "-Djava.library.path=" + Store.NativesDir(s, id),
                    "-cp", classpath,
                };
            }

            // 保证 LWJGL 有一个确定可写的临时解压目录，避免继承到无效的 TEMP，
            // 同时移除版本 JSON 里可能指向不存在目录的 SharedLibraryExtractPath。
            jvm.RemoveAll(a => a.StartsWith("-Djava.io.tmpdir", StringComparison.OrdinalIgnoreCase));
            jvm.RemoveAll(a => a.StartsWith("-Dorg.lwjgl.system.SharedLibraryExtractPath", StringComparison.OrdinalIgnoreCase));
            jvm.Add("-Djava.io.tmpdir=" + nativeTemp);

            // 外置 Yggdrasil 账号必须通过 authlib-injector 将会话请求路由到对应认证服务器。
            // 两个参数都放在 mainClass 之前；普通/微软账号完全不改变启动参数。
            if (Json.Bool(profile.ContainsKey("authlib") ? profile["authlib"] : null))
            {
                jvm.AddRange(AuthlibInjector.BuildJvmArguments(
                    Json.Str(profile.ContainsKey("authlibInjectorPath") ? profile["authlibInjectorPath"] : null),
                    Json.Str(profile.ContainsKey("authlibApiRoot") ? profile["authlibApiRoot"] : null),
                    Json.Str(profile.ContainsKey("authlibPrefetchedMetadata") ? profile["authlibPrefetchedMetadata"] : null)));
            }

            var game = PickGameArguments(data, ctx, features).Select(sub).ToList();

            Geode.Core.Launcher.NormalizeVersionTypeArguments(game);
            var cmd = new LaunchCommand
            {
                WorkingDir = gameRoot,
                Indie = indie,
                Version = data,
            };
            var instanceRecord = Instances.Find(versionId);
            int memMb;
            // Installation verification only inspects the launch classpath; it never starts a JVM.
            // Do not let the user's current free memory block downloads/imports at this stage.
            if (!prepareGameDirectory)
                memMb = instanceRecord != null && instanceRecord.MemoryMb > 0
                    ? instanceRecord.MemoryMb
                    : s.MemoryMb > 0 ? s.MemoryMb : 2048;
            else if (instanceRecord != null && instanceRecord.MemoryMb > 0) memMb = instanceRecord.MemoryMb;
            else if (!s.MemoryAuto) memMb = s.MemoryMb;
            else
            {
                var memory = await Task.Run(() => AutoMemory.ForInstance(s, instanceRecord, versionId)).ConfigureAwait(false);
                if (!memory.CanLaunch)
                    throw new InvalidOperationException(memory.Reason);
                memMb = memory.AllocatedMb;
            }
            cmd.Args.Add("-Xms" + Math.Min(512, memMb) + "M");
            cmd.Args.Add("-Xmx" + memMb + "M");
            cmd.Args.AddRange(jvm);
            cmd.MainClassIndex = cmd.Args.Count;
            cmd.LaunchLibraries.AddRange(launchLibraries);
            cmd.Args.Add(Json.Str(data["mainClass"]));
            cmd.Args.AddRange(game);
            return cmd;
        }

        /// <summary>
        /// 启动前把游戏语言固定为简体中文；Minecraft 的语言保存在 options.txt 的 lang 键。
        /// </summary>
        private static void EnsureChineseLanguage(string gameDir, string versionId)
        {
            try
            {
                lock (OptionsGate)
                {
                    Directory.CreateDirectory(gameDir);
                    string path = Path.Combine(gameDir, "options.txt");
                    // 1.12.2 及以前的资源包语言键是 zh_CN，1.13+ 改成了 zh_cn。
                    // 写错大小写时 Minecraft 会静默回退英文，所以必须按版本选择。
                    string wanted = UsesLegacyLanguageKey(versionId) ? "lang:zh_CN" : "lang:zh_cn";
                    if (!File.Exists(path))
                    {
                        File.WriteAllText(path, wanted + Environment.NewLine, new UTF8Encoding(false));
                        return;
                    }

                    var lines = File.ReadAllLines(path, Encoding.UTF8).ToList();
                    bool found = false;
                    for (int i = 0; i < lines.Count; i++)
                    {
                        if (lines[i].StartsWith("lang:", StringComparison.OrdinalIgnoreCase))
                        {
                            lines[i] = wanted;
                            found = true;
                            break;
                        }
                    }
                    if (!found) lines.Insert(0, wanted);
                    File.WriteAllLines(path, lines, new UTF8Encoding(false));
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("设置中文语言失败（不影响启动）：" + ex.Message);
            }
        }

        private static bool UsesLegacyLanguageKey(string versionId)
        {
            string id = versionId ?? "";
            int dash = id.IndexOf('-');
            if (dash > 0) id = id.Substring(0, dash);
            string[] parts = id.Split('.');
            int major, minor;
            if (parts.Length < 2 || !int.TryParse(parts[0], out major) || !int.TryParse(parts[1], out minor))
                return false;
            return major == 1 && minor < 13;
        }

        /// <summary>.NET Framework 没有 ArgumentList，自己拼引号</summary>
        private static string Quote(string a)
        {
            if (a == null) return "\"\"";
            if (a.Length > 0 && a.IndexOfAny(new[] { ' ', '\t', '"' }) < 0) return a;
            var sb = new StringBuilder("\"");
            int backslashes = 0;
            foreach (var c in a)
            {
                if (c == '\\') { backslashes++; continue; }
                if (c == '"')
                {
                    sb.Append('\\', backslashes * 2 + 1);
                    sb.Append('"');
                }
                else
                {
                    sb.Append('\\', backslashes);
                    sb.Append(c);
                }
                backslashes = 0;
            }
            sb.Append('\\', backslashes * 2);
            sb.Append('"');
            return sb.ToString();
        }

        internal static string[] ConfigureJavaEnvironment(ProcessStartInfo startInfo)
        {
            if (startInfo == null) throw new ArgumentNullException(nameof(startInfo));
            var removed = new List<string>();
            foreach (string name in new[] { "JAVA_TOOL_OPTIONS", "JDK_JAVA_OPTIONS", "_JAVA_OPTIONS" })
            {
                if (!startInfo.EnvironmentVariables.ContainsKey(name)) continue;
                startInfo.EnvironmentVariables.Remove(name);
                removed.Add(name);
            }
            // Deliberately retain PATH, JAVA_HOME and all unrelated application/system variables.
            return removed.ToArray();
        }

        /// <summary>日志中脱敏认证参数，避免 access token / session 进入明文日志。</summary>
        private static string SafeArgLine(IEnumerable<string> args)
        {
            var safe = new List<string>();
            bool redactNext = false;
            foreach (string a in args)
            {
                if (redactNext) { safe.Add("<redacted>"); redactNext = false; continue; }
                safe.Add(a);
                if (string.Equals(a, "--accessToken", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(a, "--session", StringComparison.OrdinalIgnoreCase))
                    redactNext = true;
            }
            return string.Join(" ", safe.Select(Quote));
        }

        public static RunningGame Start(string javaCmd, LaunchCommand cmd, Settings s)
        {
            Directory.CreateDirectory(cmd.WorkingDir);
            // 启动器自己的日志放 Launcher\logs，不污染 .minecraft
            var logDir = LogPaths.Games;
            Directory.CreateDirectory(logDir);
            var stamp = DateTime.Now.ToString("yyyy-MM-dd-HHmmss");
            string rootToken;
            using (var sha = System.Security.Cryptography.SHA256.Create())
                rootToken = BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(Store.McDir))).Replace("-", "").Substring(0, 8).ToLowerInvariant();
            var logPath = Path.Combine(logDir, Json.Str(cmd.Version["id"]) + "-" + rootToken + "-" + stamp + "-" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".log");

            var psi = new ProcessStartInfo(javaCmd, string.Join(" ", cmd.Args.Select(Quote)))
            {
                WorkingDirectory = cmd.WorkingDir,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            string[] isolatedJavaOptions = ConfigureJavaEnvironment(psi);

            var log = new StreamWriter(new FileStream(logPath, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite), Encoding.UTF8);
            log.WriteLine("# " + DateTime.Now.ToString("s") + "  " + Json.Str(cmd.Version["id"]));
            log.WriteLine("# " + javaCmd + " " + SafeArgLine(cmd.Args));
            if (isolatedJavaOptions.Length > 0)
                log.WriteLine("# 已隔离继承的 JVM 参数注入变量（未记录变量值）：" + string.Join(", ", isolatedJavaOptions));
            log.WriteLine();

            var game = new RunningGame
            {
                Version = Json.Str(cmd.Version["id"]),
                GameDir = Store.McDir,
                WorkingDir = cmd.WorkingDir,
                LogPath = logPath,
                StartedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            };

            game.Key = game.Version + "#" + Guid.NewGuid().ToString("N");
            var capture = new GameProcessLog(log, game.Tail, line => UpdateGameReadiness(game, line),
                (stage, ex) => LaunchFailure.Warn("game-process-log", stage, ex));
            var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
            p.OutputDataReceived += (o, e) => capture.Stdout(e.Data);
            p.ErrorDataReceived += (o, e) => capture.Stderr(e.Data);
            p.Exited += (o, e) =>
            {
                try { game.ExitCode = p.ExitCode; } catch { }
                Geode.Core.Log.Info("游戏退出：" + game.Version + "；PID=" + game.Pid + "；退出码=" + game.ExitCode + "；详细日志=" + logPath);
                lock (Running) { if (!string.IsNullOrEmpty(game.Key)) Running.Remove(game.Key); }
                _ = FinalizeGameLogAsync(game, capture);
            };
            lock (OptionsGate)
            {
                game.Process = p;
                lock (Running) { Running[game.Key] = game; }
                try
                {
                    p.Start();
                    game.Pid = p.Id;
                    ModUpdates.Track(game);
                }
                catch
                {
                    lock (Running) Running.Remove(game.Key);
                    capture.Dispose();
                    try { p.Dispose(); } catch { }
                    throw;
                }
            }
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            Geode.Core.Log.Info("游戏进程已启动：" + game.Version + "；PID=" + game.Pid + "；Java=" + javaCmd + "；详细日志=" + logPath);
            return game;
        }

        private static readonly string[] ReadyMarkers =
        {
            "Sound engine started",
            "Created: 1024x512",
            "Backend library: LWJGL",
            "OpenAL initialized",
        };

        private static async Task FinalizeGameLogAsync(RunningGame game, GameProcessLog capture)
        {
            try
            {
                var tail = await capture.FinishAsync(game.ExitCode, TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                // 主动结束游戏不弹崩溃提示。
                if (!game.StopRequested && game.ExitCode.HasValue && game.ExitCode.Value != 0)
                    CrashDialog.ShowGameCrash(game.Version, game.ExitCode, game.LogPath, tail,
                        game.WorkingDir, game.GameDir, game.StartedAt, game.Pid, game.State == "running");
            }
            catch (Exception ex) { Geode.Core.Log.Warn("完成游戏日志或显示崩溃提示失败：" + ex.Message); }
        }

        private static void UpdateGameReadiness(RunningGame game, string line)
        {
            // 真实信号：客户端把声音/渲染初始化完了才算"运行中"
            if (game.State == "starting")
            {
                for (int i = 0; i < ReadyMarkers.Length; i++)
                {
                    if (line.IndexOf(ReadyMarkers[i], StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        game.State = "running";
                        break;
                    }
                }
            }
        }
    }
}
