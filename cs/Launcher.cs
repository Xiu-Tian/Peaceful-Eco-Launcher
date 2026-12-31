using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;

namespace Geode.Core
{
    public class LaunchOptions
    {
        public string VersionId;
        public Account Account;
        public int MemoryMb = 4096;
        public bool CustomMemory;
        public bool Isolated;
        public string JavaPath;
        public string ExtraJvmArgs = "";
        public string ExtraGameArgs = "";
        public int Width = 854;
        public int Height = 480;
        public bool Fullscreen;
        public bool CustomResolution;
        public bool SkipAssets;

        public string GameDir
        {
            get { return Paths.GameDir(VersionId, Isolated); }
        }
    }

    /// <summary>启动参数构建与进程管理。</summary>
    public static class Launcher
    {
        /// <summary>构建最终命令行参数列表。</summary>
        public static List<string> BuildArgs(LaunchOptions options, VersionMeta meta, out string gameDir, out string javaPath)
        {
            gameDir = options.GameDir;
            javaPath = options.JavaPath;
            U.EnsureDir(gameDir);
            SourceInfo src = Sources.Current;

            var args = new List<string>();
            var layers = meta.Layers();

            // ---- JVM 参数 ----
            var jvm = new List<string>();
            for (int i = layers.Count - 1; i >= 0; i--)
            {
                var d = Json.Obj(layers[i].Raw, "arguments");
                foreach (object o in Json.Arr(d, "jvm"))
                {
                    string s = Substitute(o, options, meta, gameDir, null);
                    if (s != null) jvm.Add(s);
                }
            }

            // 使用版本 JSON 中的版本类型做新旧判断
            var modern = Json.Obj(Json.Obj(meta.Raw, "arguments"), "jvm");
            bool useModern = modern.Count > 0;
            if (!useModern)
            {
                // 旧版：拼接 legacy JVM 参数
                jvm.Clear();
                jvm.Add("-Djava.library.path=" + Paths.VersionNatives(meta.Id));
                jvm.Add("-cp");
                jvm.Add(ClassPath(meta, gameDir, src));
                foreach (VersionMeta layer in layers)
                    foreach (object o in Json.Arr(layer.Raw, "jvmArgs")) { string s = Convert.ToString(o); if (s != null) jvm.Add(s); }
            }

            if (useModern && !ContainsToken(jvm, "-cp") && !ContainsToken(jvm, "-classpath"))
            {
                jvm.Add("-cp");
                jvm.Add(ClassPath(meta, gameDir, src));
            }

            // 内存
            jvm.Add("-Xmx" + options.MemoryMb + "m");
            if (options.MemoryMb >= 4096) jvm.Add("-Xms" + (options.MemoryMb / 2) + "m");
            else jvm.Add("-Xms" + Math.Max(512, options.MemoryMb / 2) + "m");

            // 启动器自定义 JVM 参数
            foreach (string s in SmartSplit(options.ExtraJvmArgs)) jvm.Add(s);

            // 日志配置
            string loggingArg = BuildLogging(meta, gameDir);
            if (loggingArg != null) jvm.Insert(0, loggingArg);

            // 版本隔离的启动图标 / 崩溃转储目录
            jvm.Add("-Dlog4j2.formatMsgNoLookups=true");
            jvm.Add("-Dfile.encoding=UTF-8");

            args.AddRange(jvm);

            // ---- 主类 ----
            string mainClass = meta.MainClass;
            if (string.IsNullOrEmpty(mainClass)) throw new Exception("版本 JSON 缺少 mainClass，无法启动");
            args.Add(mainClass);

            // ---- 游戏参数 ----
            var game = new List<string>();
            bool modernGame = Json.Arr(Json.Obj(meta.Raw, "arguments"), "game").Count > 0
                              || Json.Arr(meta.ChainField("arguments"), "game").Count > 0;
            if (modernGame)
            {
                for (int i = layers.Count - 1; i >= 0; i--)
                {
                    var d = Json.Obj(layers[i].Raw, "arguments");
                    foreach (object o in Json.Arr(d, "game"))
                    {
                        string s = Substitute(o, options, meta, gameDir, src);
                        if (s != null) game.Add(s);
                    }
                }
            }
            else
            {
                // 旧版格式的 minecraftArguments 是字符串；按父 → 子顺序拼接，
                // 这样 Forge 的 tweaker 会排在 OptiFine 附加 tweaker 前面。
                for (int i = layers.Count - 1; i >= 0; i--)
                {
                    object rawArgs = layers[i].Raw.ContainsKey("minecraftArguments")
                        ? layers[i].Raw["minecraftArguments"] : null;
                    if (rawArgs is string)
                    {
                        game.Add(Substitute(rawArgs, options, meta, gameDir, src));
                    }
                    else
                    {
                        var argArray = Json.AsArray(rawArgs);
                        if (argArray != null)
                            foreach (object o in argArray)
                                game.Add(Substitute(o, options, meta, gameDir, src));
                    }
                }
                game = SplitLegacyArgs(game);
            }

            // 旧版本没有 --versionType 等参数时补齐
            if (!game.Contains("--versionType")) { game.Add("--versionType"); game.Add(GetVersionType(meta)); }
            if (options.Fullscreen && !game.Contains("--fullscreen")) game.Add("--fullscreen");
            if (options.CustomResolution)
            {
                if (!game.Contains("--width")) { game.Add("--width"); game.Add(options.Width.ToString()); }
                if (!game.Contains("--height")) { game.Add("--height"); game.Add(options.Height.ToString()); }
            }

            foreach (string s in SmartSplit(options.ExtraGameArgs)) game.Add(s);
            NormalizeVersionTypeArguments(game);

            args.AddRange(game);
            return args;
        }

        private static bool ContainsToken(List<string> list, string token)
        {
            foreach (string s in list) if (string.Equals(s, token, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        /// <summary>
        /// 判断是否 Forge / NeoForge 系（1.13+ 走 bootstraplauncher/modlauncher）。
        /// 用于只对这类版本追加 fml.earlyprogresswindow 之类的 FML 专属参数。
        /// </summary>
        private static bool IsForgeFamily(VersionMeta meta)
        {
            if (meta == null) return false;
            string main = Json.Str(meta.Raw, "mainClass");
            if (!string.IsNullOrEmpty(main)
                && (main.IndexOf("bootstraplauncher", StringComparison.OrdinalIgnoreCase) >= 0
                    || main.IndexOf("modlauncher", StringComparison.OrdinalIgnoreCase) >= 0)) return true;
            string id = (meta.Id ?? "").ToLowerInvariant();
            return id.Contains("forge") || id.Contains("neoforge");
        }

        /// <summary>替换参数占位符；返回 null 表示该参数被规则排除。</summary>
        private static string Substitute(object item, LaunchOptions options, VersionMeta meta, string gameDir, SourceInfo src)
        {
            var d = item as Dictionary<string, object>;
            if (d != null)
            {
                if (!Rules.IsAllowed(Json.Arr(d, "rules"))) return null;
                string value = Json.Str(d, "value");
                if (value == null)
                {
                    var list = Json.Arr(d, "value");
                    if (list.Count > 0) value = Convert.ToString(list[0]);
                }
                if (value == null) return null;
                return Replace(value, options, meta, gameDir, src);
            }
            string s = Convert.ToString(item);
            return s == null ? null : Replace(s, options, meta, gameDir, src);
        }

        private static string Replace(string s, LaunchOptions options, VersionMeta meta, string gameDir, SourceInfo src)
        {
            if (s.IndexOf("${", StringComparison.Ordinal) < 0) return s;
            Account acc = options.Account;
            string uuid = acc == null ? "" : OfflineIdentity.LaunchUuid(acc);
            s = s.Replace("${auth_player_name}", acc == null ? "Player" : acc.Name);
            s = s.Replace("${version_name}", meta.Id);
            s = s.Replace("${game_directory}", gameDir);
            s = s.Replace("${assets_root}", Paths.AssetsDir);
            s = s.Replace("${game_assets}", Path.Combine(Paths.AssetsDir, "virtual", "legacy"));
            s = s.Replace("${assets_index_name}", meta.AssetsId ?? "legacy");
            s = s.Replace("${auth_uuid}", uuid ?? "");
            s = s.Replace("${auth_session}", acc == null ? "-" : (string.IsNullOrEmpty(acc.AccessToken) ? "-" : acc.AccessToken));
            s = s.Replace("${auth_access_token}", acc == null ? "-" : (string.IsNullOrEmpty(acc.AccessToken) ? "-" : acc.AccessToken));
            s = s.Replace("${user_type}", acc != null && acc.Type == AccountKind.Microsoft ? "msa" : (acc != null && acc.Type == AccountKind.Authlib ? "mojang" : "legacy"));
            s = s.Replace("${version_type}", GetVersionType(meta));
            s = s.Replace("${user_properties}", "{}");
            s = s.Replace("${clientid}", "pel");
            s = s.Replace("${auth_xuid}", acc == null ? "" : (acc.Xuid ?? ""));
            s = s.Replace("${resolution_width}", options.Width.ToString());
            s = s.Replace("${resolution_height}", options.Height.ToString());
            s = s.Replace("${library_directory}", Paths.LibrariesDir);
            s = s.Replace("${classpath_separator}", ";");
            s = s.Replace("${launcher_name}", AppInfo.Name);
            s = s.Replace("${launcher_version}", AppInfo.Version);
            s = s.Replace("${primary_jar}", Paths.VersionJar(ResolveJarId(meta)));
            s = s.Replace("${natives_directory}", Paths.VersionNatives(meta.Id));
            return s;
        }

        private static string GetVersionType(VersionMeta meta)
        {
            return GameVersionType(Json.Str(meta.Raw, "type"));
        }

        internal static string GameVersionType(string type)
        {
            // "instance" is PEL's library marker, not a Minecraft release channel.
            return string.IsNullOrWhiteSpace(type) || string.Equals(type, "instance", StringComparison.OrdinalIgnoreCase)
                ? "release" : type;
        }

        internal static void NormalizeVersionTypeArguments(IList<string> args)
        {
            for (int i = 0; i + 1 < args.Count; i++)
                if (args[i] == "--versionType") args[i + 1] = GameVersionType(args[i + 1]);
        }

        /// <summary>构造 classpath：原版 jar + 所有不重复的库。</summary>
        public static string ClassPath(VersionMeta meta, string gameDir, SourceInfo src)
        {
            var sb = new StringBuilder();
            string jarId = ResolveJarId(meta);
            string jar = Paths.VersionJar(jarId);
            sb.Append(jar);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (object item in meta.MergedLibraries())
            {
                var library = Pel.LaunchLibrary.FromMetadata(item, Paths.LibrariesDir);
                if (library != null && seen.Add(library.Path)) sb.Append(';').Append(library.Path);
            }
            return sb.ToString();
        }

        private sealed class PendingRepair
        {
            public string Dest;
            public string Url;
            public string Sha1;
            public long Size;
            public string Label;
        }

        /// <summary>
        /// 启动前完整性检查（对齐 PCL2 的核对范围）：
        ///   1. 客户端 jar —— 大小与官方清单一致
        ///   2. 全部库文件（含本平台 natives）—— 大小一致，小文件再校 SHA-1
        ///   3. 资源索引 assets/indexes/&lt;id&gt;.json —— 必须存在
        ///   4. 日志配置 logging.client.file —— 由 BuildLogging 负责补齐
        /// 缺失或损坏的条目自动重新下载（带 SHA-1 + 大小校验）；修不了就明确报出文件名，
        /// 而不是带着坏文件启动、在 mixin 阶段莫名崩溃。
        /// </summary>
        private static void VerifyAndRepairFiles(VersionMeta meta)
        {
            const long Sha1VerifyLimit = 4L * 1024 * 1024;   // 4 MB 内的库顺手校验 SHA-1，代价可忽略
            var repairs = new List<PendingRepair>();
            var damaged = new List<string>();                 // 修不了/不该自动修的，直接报

            // ---- 1) 客户端 jar ----
            string jarId = ResolveJarId(meta);
            string clientJar = Paths.VersionJar(jarId);
            var clientInfo = MergedDownload(meta, "client");
            long clientSize = Json.Long(clientInfo, "size", 0L);
            string clientSha1 = Json.Str(clientInfo, "sha1");
            string clientUrl = Json.Str(clientInfo, "url");
            long actualClient = File.Exists(clientJar) ? U.FileSize(clientJar) : -1;
            if (actualClient <= 0)
            {
                if (!string.IsNullOrEmpty(clientUrl))
                    repairs.Add(new PendingRepair { Dest = clientJar, Url = clientUrl, Sha1 = clientSha1, Size = clientSize, Label = "游戏本体" });
                else
                    damaged.Add(Path.GetFileName(clientJar) + "（缺失且清单里没有下载地址）");
            }
            else if (clientSize > 0 && actualClient != clientSize)
            {
                if (!string.IsNullOrEmpty(clientUrl))
                    repairs.Add(new PendingRepair { Dest = clientJar, Url = clientUrl, Sha1 = clientSha1, Size = clientSize, Label = "游戏本体" });
                else
                    damaged.Add(Path.GetFileName(clientJar) + "（大小不符：" + actualClient + "/" + clientSize + "）");
            }

            // ---- 2) 库文件 ----
            foreach (object item in meta.MergedLibraries())
            {
                var library = Pel.LaunchLibrary.FromMetadata(item, Paths.LibrariesDir);
                if (library == null) continue;
                string full = library.Path;
                long expected = library.Size;
                string sha1 = library.Sha1;
                long actual = File.Exists(full) ? U.FileSize(full) : -1;

                bool bad = actual <= 0
                    || (expected > 0 && actual != expected)
                    || (actual > 0 && actual <= Sha1VerifyLimit && !string.IsNullOrEmpty(sha1) && !U.FileSha1Matches(full, sha1));
                if (!bad) continue;

                string url = library.Url;
                if (string.IsNullOrEmpty(url)) { damaged.Add(Path.GetFileName(full) + "（清单缺少下载地址）"); continue; }
                repairs.Add(new PendingRepair { Dest = full, Url = url, Sha1 = sha1, Size = expected, Label = "库文件" });
            }

            // Shared indexes must not pass through the generic delete-and-replace repair loop.
            var indexInfo = MergedAssetIndex(meta);
            string indexId = Json.Str(indexInfo, "id");
            if (!string.IsNullOrEmpty(indexId))
            {
                var sha1 = Json.Str(indexInfo, "sha1", "");
                var size = Json.Long(indexInfo, "size", 0L);
                var selected = Pel.AssetIndexPaths.Resolve(Paths.IndexesDir, indexId, sha1, size);
                if (!selected.Usable)
                    selected = Pel.AssetIndexPaths.DownloadAsync(selected, Json.Str(indexInfo, "url"), sha1, size,
                        System.Threading.CancellationToken.None).GetAwaiter().GetResult();
                Installer.AdoptAssetIndex(meta, new InstallPlan { AssetIndexId = indexId }, meta.AssetIndex, selected.Id);
            }

            if (repairs.Count > 0)
            {
                Log.Warn("启动前检查：发现 " + repairs.Count + " 个文件缺失或损坏，正在自动修复");
                foreach (var item in repairs)
                {
                    try
                    {
                        if (File.Exists(item.Dest)) File.Delete(item.Dest);
                        U.EnsureParent(item.Dest);
                        Downloader.DownloadFile(new List<string> { item.Url }, item.Dest, item.Sha1, item.Size, null, false, null);
                        if (U.FileSize(item.Dest) <= 0) throw new IOException("下载后仍为空");
                        Log.Info("已修复" + item.Label + "：" + Path.GetFileName(item.Dest));
                    }
                    catch (Exception ex)
                    {
                        damaged.Add(Path.GetFileName(item.Dest) + "（" + ex.Message + "）");
                    }
                }
            }
            if (damaged.Count > 0)
                throw new IOException("启动文件检查未通过：" + string.Join("、", damaged.ToArray())
                    + "。请重新安装该版本/加载器，或检查网络后重试。");
        }

        /// <summary>沿继承链找 downloads 里的条目（client / client_mappings 等）。</summary>
        private static Dictionary<string, object> MergedDownload(VersionMeta meta, string key)
        {
            foreach (VersionMeta layer in meta.Layers())
            {
                var found = Json.Obj(Json.Obj(layer.Raw, "downloads"), key);
                if (found.Count > 0) return found;
            }
            return new Dictionary<string, object>();
        }

        private static Dictionary<string, object> MergedAssetIndex(VersionMeta meta)
        {
            foreach (VersionMeta layer in meta.Layers())
            {
                var found = Json.Obj(layer.Raw, "assetIndex");
                if (found.Count > 0) return found;
            }
            return new Dictionary<string, object>();
        }

        /// <summary>找到真正包含客户端 jar 的版本 ID（沿继承链回溯）。</summary>
        public static string ResolveJarId(VersionMeta meta)
        {
            string jarId = meta.JarId ?? meta.Id;
            if (File.Exists(Paths.VersionJar(jarId))) return jarId;
            foreach (VersionMeta layer in meta.Layers())
            {
                string candidate = Paths.VersionJar(layer.Id);
                if (File.Exists(candidate)) return layer.Id;
            }
            return jarId;
        }

        private static string BuildLogging(VersionMeta meta, string gameDir)
        {
            var logging = Json.Obj(meta.Raw, "logging");
            var client = Json.Obj(logging, "client");
            if (client.Count == 0)
            {
                // 尝试父版本
                foreach (VersionMeta layer in meta.Layers())
                {
                    var l = Json.Obj(layer.Raw, "logging");
                    var c = Json.Obj(l, "client");
                    if (c.Count > 0) { client = c; break; }
                }
            }
            string arg = Json.Str(client, "argument");
            var file = Json.Obj(client, "file");
            string url = Json.Str(file, "url");
            if (string.IsNullOrEmpty(arg) || string.IsNullOrEmpty(url)) return null;
            string name = url.Substring(url.LastIndexOf('/') + 1);
            string path = Path.Combine(Paths.AssetsDir, "log_configs", name);
            if (!File.Exists(path))
            {
                try
                {
                    Downloader.DownloadFile(Sources.Map(Sources.Current, url), url, path, Json.Str(file, "sha1"), Json.Long(file, "size", -1), null, false);
                }
                catch (Exception ex)
                {
                    Log.Warn("日志配置下载失败（不影响启动）：" + ex.Message);
                    return null;
                }
            }
            return arg.Replace("${path}", path);
        }

        /// <summary>把 legacy minecraftArguments 拆分成参数列表（保留引号内的内容）。</summary>
        private static List<string> SplitLegacyArgs(List<string> raw)
        {
            var result = new List<string>();
            foreach (string item in raw)
            {
                if (item == null) continue;
                result.AddRange(SmartSplit(item));
            }
            return result;
        }

        public static List<string> SmartSplit(string text)
        {
            var list = new List<string>();
            if (string.IsNullOrEmpty(text)) return list;
            var sb = new StringBuilder();
            bool inQuote = false;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (c == '"') { inQuote = !inQuote; continue; }
                if (!inQuote && (c == ' ' || c == '\t'))
                {
                    if (sb.Length > 0) { list.Add(sb.ToString()); sb.Length = 0; }
                    continue;
                }
                sb.Append(c);
            }
            if (sb.Length > 0) list.Add(sb.ToString());
            return list;
        }

        /// <summary>启动游戏进程，返回进程对象。</summary>
        public static Process Launch(LaunchOptions options, VersionMeta meta)
        {
            if (options.Account != null) OfflineIdentity.LaunchUuid(options.Account);
            string gameDir, javaPath;
            // 补全可能为版本选定独立资源索引，必须先完成再生成参数。
            VerifyAndRepairFiles(meta);
            List<string> args = BuildArgs(options, meta, out gameDir, out javaPath);
            if (string.IsNullOrEmpty(javaPath) || !File.Exists(javaPath))
                throw new FileNotFoundException("没有可用的 Java，请先在设置中检测或安装 Java");

            string argLine = U.JoinArgs(args);
            Log.Info("启动版本 " + meta.Id + "，Java：" + javaPath);
            Log.Info("游戏目录：" + gameDir);
            if (Config.Current.GetBool("showLaunchArgs", false)) Log.Info("参数：" + argLine);

            var psi = new ProcessStartInfo(javaPath, argLine)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                WorkingDirectory = gameDir,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
            process.OutputDataReceived += delegate (object s, DataReceivedEventArgs e) { if (e.Data != null) Log.Game(e.Data); };
            process.ErrorDataReceived += delegate (object s, DataReceivedEventArgs e) { if (e.Data != null) Log.Game(e.Data); };
            try
            {
                process.Start();
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
                Log.Info("游戏已启动（PID " + process.Id + "）");
                return process;
            }
            catch (Exception ex)
            {
                throw new Exception("启动游戏进程失败：" + ex.Message, ex);
            }
        }

        /// <summary>生成便于粘贴的完整命令（用于排错）。</summary>
        public static string DescribeCommand(LaunchOptions options, VersionMeta meta)
        {
            string gameDir, javaPath;
            List<string> args = BuildArgs(options, meta, out gameDir, out javaPath);
            return "\"" + javaPath + "\" " + U.JoinArgs(args);
        }
    }

    /// <summary>启动任务：准备文件 + 校验 Java + 起进程。</summary>
    public class LaunchJob : Job
    {
        public LaunchOptions Options;
        public VersionMeta Meta;
        public Process Process;
        public Exception Failure2;

        public LaunchJob(LaunchOptions options) : base("启动 " + options.VersionId)
        {
            Options = options;
        }

        protected override void Execute()
        {
            Meta = VersionMeta.LoadChain(Options.VersionId);
            if (Meta == null) throw new FileNotFoundException("版本不存在或损坏：" + Options.VersionId);
            Phase = "检查游戏文件";
            Installer.Prepare(Options.VersionId, this, Options.SkipAssets);
            Phase = "检查 Java";
            var javaInfo = Java.Probe(Options.JavaPath);
            if (javaInfo == null) throw new Exception("Java 无效：" + Options.JavaPath);
            int need = Meta.RequiredJavaMajor();
            if (javaInfo.Major < need)
                throw new Exception("该版本需要 Java " + need + " 或更高，当前为 Java " + javaInfo.Major + "，请在设置中更换 Java");
            Accounts.RefreshIfNeeded(Options.Account, this);
            Phase = "启动游戏";
            Process = Launcher.Launch(Options, Meta);
            Phase = "游戏已启动";
        }
    }
}
