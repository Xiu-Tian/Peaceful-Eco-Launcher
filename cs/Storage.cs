using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;

namespace Geode.Core
{
    /// <summary>路径与目录约定；默认将用户数据保存在系统用户目录。</summary>
    public static class Paths
    {
        private static string _root;
        private static string _dataRoot;
        private static string _cacheRoot;
        private static string _javaCacheRoot;
        private static string _logsRoot;

        public static string ExeDir
        {
            get { return Pel.Distribution.Root; }
        }

        private static string CompatibleEnvironment(string suffix)
        {
            string current = Environment.GetEnvironmentVariable("PEL_" + suffix);
            return string.IsNullOrWhiteSpace(current) ? Environment.GetEnvironmentVariable("GEODE_" + suffix) : current;
        }

        private static string CompatibleDirectory(string parent, string current, string legacy)
        {
            string preferred = Path.Combine(parent, current);
            string previous = Path.Combine(parent, legacy);
            return !Directory.Exists(preferred) && Directory.Exists(previous) ? previous : preferred;
        }

        /// <summary>数据目录回退说明（为空表示按默认位置）。</summary>
        public static string DataRootNote { get; private set; }

        /// <summary>
        /// 由宿主指定目录：数据目录 = PEL，游戏目录 = .minecraft。
        /// 必须在任何其他 Paths 成员被访问之前调用。
        /// </summary>
        public static void Init(string dataRoot, string gameRoot)
        {
            InitWithDirectories(dataRoot, gameRoot, CompatibleEnvironment("CACHE_DIR"),
                CompatibleEnvironment("JAVA_DIR"), CompatibleEnvironment("LOG_DIR"));
        }

        internal static void InitFromLauncher()
        {
            InitWithDirectories(Pel.Store.AppDir, Pel.Store.McDir, Pel.Store.CacheDir,
                Pel.Distribution.JavaRoot, Pel.LogPaths.Launcher);
        }

        private static void InitWithDirectories(string dataRoot, string gameRoot, string cache, string java, string logs)
        {
            if (string.IsNullOrEmpty(dataRoot)) return;
            _dataRoot = dataRoot;
            if (!string.IsNullOrEmpty(gameRoot)) _root = gameRoot;
            _cacheRoot = cache;
            if (string.IsNullOrWhiteSpace(_cacheRoot)) _cacheRoot = Path.Combine(_dataRoot, "cache");
            _javaCacheRoot = java;
            if (string.IsNullOrWhiteSpace(_javaCacheRoot)) _javaCacheRoot = Path.Combine(_dataRoot, "java");
            _logsRoot = logs;
            if (string.IsNullOrWhiteSpace(_logsRoot)) _logsRoot = Path.Combine(_dataRoot, "logs");
            U.EnsureDir(_dataRoot);
            U.EnsureDir(_cacheRoot);
            U.EnsureDir(_javaCacheRoot);
            U.EnsureDir(_logsRoot);
            if (!string.IsNullOrEmpty(gameRoot)) U.EnsureDir(gameRoot);
        }

        /// <summary>启动器自身数据目录（配置、日志、缓存）。</summary>
        public static string DataRoot
        {
            get
            {
                if (_dataRoot != null) return _dataRoot;
                string fromEnv = CompatibleEnvironment("DATA_DIR");
                if (!string.IsNullOrEmpty(fromEnv))
                {
                    _dataRoot = fromEnv;
                    U.EnsureDir(_dataRoot);
                    DataRootNote = "由启动器数据目录环境变量指定";
                    return _dataRoot;
                }

                string preferred = CompatibleDirectory(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PEL", "Geode");

                if (IsWritable(preferred))
                {
                    _dataRoot = preferred;
                    return _dataRoot;
                }

                // 默认目录不可写（受限账户、安全软件、OneDrive 重定向等）时回退到程序目录
                string fallback = CompatibleDirectory(ExeDir, "PELData", "GeodeData");
                if (IsWritable(fallback))
                {
                    _dataRoot = fallback;
                    U.EnsureDir(_dataRoot);
                    DataRootNote = "默认目录 " + preferred + " 不可写，已回退到 " + fallback;
                    return _dataRoot;
                }

                _dataRoot = CompatibleDirectory(Path.GetTempPath(), "PELData", "GeodeData");
                U.EnsureDir(_dataRoot);
                DataRootNote = "程序目录也不可写，已改用临时目录 " + _dataRoot;
                return _dataRoot;
            }
        }

        /// <summary>真正验证目录可写（仅检查是否存在不够，受限目录会创建成功但写入失败）。</summary>
        private static bool IsWritable(string dir)
        {
            try
            {
                U.EnsureDir(dir);
                string probe = Path.Combine(dir, ".pel-write-test-" + Guid.NewGuid().ToString("N"));
                File.WriteAllText(probe, "ok");
                U.TryDelete(probe);
                return true;
            }
            catch { return false; }
        }

        /// <summary>游戏目录回退说明（为空表示按默认位置）。</summary>
        public static string GameRootNote { get; private set; }

        /// <summary>Minecraft 数据根目录（与 PCL 的 .minecraft 结构一致）。</summary>
        public static string Root
        {
            get
            {
                if (Pel.Store.HasGameDirContext)
                    return Pel.Store.McDir;
                if (_root != null) return _root;

                string fromEnv = CompatibleEnvironment("GAME_DIR");
                string custom = null;
                if (!string.IsNullOrEmpty(fromEnv)) custom = fromEnv;
                else
                {
                    try { custom = Config.Current == null ? null : Config.Current.GetString("gameDir", null); }
                    catch { }
                }

                // 依次尝试：用户指定 → 数据目录 → exe 目录 → 临时目录，
                // 避免在受限环境（只读 APPDATA、被安全软件锁定的目录）里直接崩溃。
                var candidates = new List<string>();
                if (!string.IsNullOrEmpty(custom)) candidates.Add(custom);
                candidates.Add(Path.Combine(DataRoot, "Minecraft"));
                candidates.Add(Path.Combine(CompatibleDirectory(ExeDir, "PELData", "GeodeData"), "Minecraft"));
                candidates.Add(CompatibleDirectory(Path.GetTempPath(), "PELMinecraft", "GeodeMinecraft"));

                Exception last = null;
                foreach (string candidate in candidates)
                {
                    try
                    {
                        U.EnsureDir(candidate);
                        // 真正验证可写，而不是只看目录是否存在
                        string probe = Path.Combine(candidate, ".pel-write-test-" + Guid.NewGuid().ToString("N"));
                        File.WriteAllText(probe, "ok");
                        File.Delete(probe);
                        _root = candidate;
                        if (candidate != candidates[0])
                        {
                            GameRootNote = "无法使用 " + (string.IsNullOrEmpty(custom) ? "默认游戏目录" : custom)
                                + "（" + (last == null ? "不可写" : last.Message) + "），已改用 " + candidate;
                        }
                        return _root;
                    }
                    catch (Exception ex) { last = ex; }
                }
                throw new IOException("找不到可写的游戏目录，最后错误：" + (last == null ? "未知" : last.Message), last);
            }
        }

        public static void SetRoot(string dir)
        {
            if (string.IsNullOrEmpty(dir)) return;
            _root = dir;
            U.EnsureDir(_root);
        }

        public static string VersionsDir { get { return Path.Combine(Root, "versions"); } }
        public static string LibrariesDir { get { return Path.Combine(Root, "libraries"); } }
        public static string AssetsDir { get { return Path.Combine(Root, "assets"); } }
        public static string IndexesDir { get { return Path.Combine(AssetsDir, "indexes"); } }
        public static string ObjectsDir { get { return Path.Combine(AssetsDir, "objects"); } }
        public static string RuntimesDir { get { return Path.Combine(Root, "runtime"); } }
        public static string JavaCacheDir { get { return _javaCacheRoot ?? Path.Combine(DataRoot, "java"); } }
        public static string LogsDataDir { get { return _logsRoot ?? Path.Combine(DataRoot, "logs"); } }
        public static string CacheDir { get { return _cacheRoot ?? Path.Combine(DataRoot, "cache"); } }
        public static string MetaCacheDir { get { return Path.Combine(CacheDir, "meta"); } }

        public static string VersionDir(string id) { return Pel.Store.VersionDir(Pel.Store.LoadSettings(), id); }
        public static string VersionJson(string id) { return Path.Combine(VersionDir(id), id + ".json"); }
        public static string VersionJar(string id) { return Path.Combine(VersionDir(id), id + ".jar"); }
        public static string VersionNatives(string id) { return Path.Combine(VersionDir(id), id + "-natives"); }

        /// <summary>启动器强制使用版本隔离目录；保留旧参数以兼容调用方。</summary>
        public static string GameDir(string id, bool isolated)
        {
            string dir = Path.Combine(VersionsDir, id);
            U.EnsureDir(dir);
            return dir;
        }

        public static string LibraryPath(string relPath)
        {
            return Path.Combine(LibrariesDir, relPath.Replace('/', Path.DirectorySeparatorChar));
        }

        public static string ObjectPath(string hash)
        {
            if (string.IsNullOrEmpty(hash) || hash.Length < 2) return null;
            return Path.Combine(ObjectsDir, hash.Substring(0, 2), hash);
        }

        public static string IndexFile(string assetIndexId)
        {
            return Path.Combine(IndexesDir, assetIndexId + ".json");
        }

        public static void EnsureStructure()
        {
            U.EnsureDir(VersionsDir);
            U.EnsureDir(LibrariesDir);
            U.EnsureDir(IndexesDir);
            U.EnsureDir(ObjectsDir);
            U.EnsureDir(LogsDataDir);
            U.EnsureDir(MetaCacheDir);
        }    }

    /// <summary>应用图标：优先使用嵌入资源，其次尝试 exe 同目录的 PEL.ico。</summary>
    public static class Branding
    {
        private static Icon _icon;
        private static bool _tried;

        public static Icon AppIcon
        {
            get
            {
                if (_tried) return _icon;
                _tried = true;
                try
                {
                    var asm = System.Reflection.Assembly.GetExecutingAssembly();
                    foreach (string name in asm.GetManifestResourceNames())
                    {
                        if (string.Equals(name, "app.ico", StringComparison.OrdinalIgnoreCase)
                            || name.EndsWith("PEL.ico", StringComparison.OrdinalIgnoreCase))
                        {
                            using (Stream s = asm.GetManifestResourceStream(name))
                            {
                                if (s != null) { _icon = new Icon(s); return _icon; }
                            }
                        }
                    }
                }
                catch { }
                try
                {
                    foreach (string file in new[] { "PEL.ico", "Geode.ico" })
                    {
                        string path = Path.Combine(Paths.ExeDir, file);
                        if (!File.Exists(path)) path = Path.Combine(Paths.ExeDir, "assets", file);
                        if (File.Exists(path)) { _icon = new Icon(path); break; }
                    }
                }
                catch { }
                return _icon;
            }
        }

        /// <summary>取指定尺寸的位图（用于界面里的 logo）。</summary>
        public static Bitmap IconBitmap(int size)
        {
            try
            {
                Icon ico = AppIcon;
                if (ico == null) return null;
                using (var sized = new Icon(ico, new Size(size, size)))
                    return sized.ToBitmap();
            }
            catch { return null; }
        }
    }

    /// <summary>基于 JSON 的配置存储。</summary>
    public class Config
    {
        private static Config _current;
        private readonly Dictionary<string, object> _values = new Dictionary<string, object>(StringComparer.Ordinal);
        private readonly string _path;
        private readonly object _sync = new object();

        public static Config Current
        {
            get
            {
                if (_current == null) _current = Load();
                return _current;
            }
        }

        private Config(string path)
        {
            _path = path;
        }

        public static Config Load()
        {
            string path = Path.Combine(Paths.DataRoot, "config.json");
            var cfg = new Config(path);
            try
            {
                string text = U.ReadAllText(path);
                if (!string.IsNullOrEmpty(text))
                {
                    var obj = Json.AsObject(Json.Parse(text));
                    if (obj != null)
                        foreach (KeyValuePair<string, object> kv in obj) cfg._values[kv.Key] = kv.Value;
                }
            }
            catch (Exception ex)
            {
                Log.Warn("配置文件读取失败，将使用默认配置：" + ex.Message);
            }
            return cfg;
        }

        public void Save()
        {
            lock (_sync)
            {
                try
                {
                    U.WriteAllText(_path, Json.Stringify(new Dictionary<string, object>(_values), true));
                }
                catch (Exception ex)
                {
                    Log.Warn("配置文件保存失败：" + ex.Message);
                }
            }
        }

        public object Get(string key, object fallback)
        {
            lock (_sync)
            {
                object v;
                return _values.TryGetValue(key, out v) ? v : fallback;
            }
        }

        public void Set(string key, object value)
        {
            lock (_sync) { _values[key] = value; }
        }

        public void SetAndSave(string key, object value)
        {
            Set(key, value);
            Save();
        }

        public string GetString(string key, string fallback)
        {
            object v = Get(key, null);
            return v == null ? fallback : Convert.ToString(v);
        }

        public int GetInt(string key, int fallback)
        {
            object v = Get(key, null);
            if (v == null) return fallback;
            try { return (int)Convert.ToDouble(v); } catch { return fallback; }
        }

        public bool GetBool(string key, bool fallback)
        {
            object v = Get(key, null);
            if (v is bool) return (bool)v;
            if (v == null) return fallback;
            bool b;
            return bool.TryParse(Convert.ToString(v), out b) ? b : fallback;
        }
    }

    /// <summary>多路日志：内存环形缓冲（供 UI 显示）+ 文件。</summary>
    public static class Log
    {
        private static readonly object Sync = new object();
        private static readonly List<string> Buffer = new List<string>();
        private const int MaxBuffer = 800;

        public static event Action<string> LineAdded;

        public static string[] Snapshot()
        {
            lock (Sync) { return Buffer.ToArray(); }
        }

        public static string LogFile { get { return Pel.LogPaths.UnifiedFile; } }

        public static void Info(string msg) { Write("INFO", msg); }
        public static void Warn(string msg) { Write("WARN", msg); }
        public static void Error(string msg) { Write("ERR ", msg); }
        public static void Game(string msg) { Write("GAME", msg); }

        public static void Error(string msg, Exception ex)
        {
            Write("ERR ", msg + (ex == null ? "" : Environment.NewLine + ex.ToString()));
        }

        private static void Write(string level, string msg)
        {
            string line = "[" + U.ShortTime() + "][" + level + "] " + Pel.DiagnosticLogs.Redact(msg);
            lock (Sync)
            {
                Buffer.Add(line);
                if (Buffer.Count > MaxBuffer) Buffer.RemoveRange(0, Buffer.Count - MaxBuffer);
                // Serialize writers: concurrent downloads previously disabled file
                // logging permanently after the first sharing violation.
                try
                {
                    U.EnsureDir(Paths.LogsDataDir);
                    Pel.LogPaths.Append("启动器", line);
                }
                catch (Exception ex) { System.Diagnostics.Debug.WriteLine("写入日志失败：" + ex.Message); }
                global::Launcher.BugReport.BugLogBuffer.Add(line);
            }
            var handler = LineAdded;
            if (handler != null)
            {
                try { handler(line); } catch { }
            }
        }
    }
}
