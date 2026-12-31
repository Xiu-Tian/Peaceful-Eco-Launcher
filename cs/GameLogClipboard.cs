using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Pel
{
    internal sealed class GameLogSnapshot
    {
        public string Text;
        public string FileName;
        public DateTime LastWriteTime;
    }

    internal static class GameLogClipboard
    {
        internal static string Redact(string text)
        {
            text = DiagnosticLogs.Redact(text);
            text = Regex.Replace(text, @"(?im)^.*(?:cookie|authorization)\s*[:=].*$", "[已隐藏认证信息]");
            text = Regex.Replace(text, @"(?i)(--(?:username|uuid|session)\s+)(?:""[^""]*""|\S+)", "$1[已隐藏]");
            text = Regex.Replace(text, @"(?i)([?&](?:token|key|code|secret|session|auth)[^=\s]*=)[^&\s]+", "$1[已隐藏]");
            text = Regex.Replace(text, @"\beyJ[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+\b", "[已隐藏令牌]");
            text = Regex.Replace(text, @"(?i)[A-Z0-9._%+-]+@[A-Z0-9.-]+\.[A-Z]{2,}", "[已隐藏邮箱]");
            text = Regex.Replace(text, @"\b(?:\d{1,3}\.){3}\d{1,3}(?::\d{1,5})?\b", "[已隐藏 IP]");
            text = Regex.Replace(text, @"(?i)\b[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}\b", "[已隐藏 UUID]");
            string user = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrEmpty(user)) text = Regex.Replace(text, Regex.Escape(user), "%USERPROFILE%", RegexOptions.IgnoreCase);
            text = Regex.Replace(text, @"(?i)([A-Z]:[\\/]Users[\\/])[^\\/\r\n]+", "$1[用户]");
            foreach (var account in Geode.Core.Accounts.All)
                foreach (string secret in new[] { account.AccessToken, account.RefreshToken, account.Uuid, account.Name })
                    if (!string.IsNullOrEmpty(secret) && secret.Length >= 3) text = text.Replace(secret, "[已隐藏账户信息]");
            return text;
        }

        /// <summary>
        /// 选取该实例当前真正最新的日志。PEL 正在运行时直接取该进程的实时日志；
        /// 否则比较版本隔离目录、Minecraft 公共 logs/latest.log 与 PEL 历史采集日志的写入时间。
        /// </summary>
        internal static string FindLatestLogPath(string id, string gameDir, string gameRoot, string launcherLogsDir, string activeLogPath = null)
        {
            if (!string.IsNullOrWhiteSpace(activeLogPath) && IsReadableLog(activeLogPath))
                return Path.GetFullPath(activeLogPath);

            var candidates = new List<FileInfo>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            Action<string> add = path =>
            {
                if (string.IsNullOrWhiteSpace(path)) return;
                try
                {
                    string full = Path.GetFullPath(path);
                    if (!seen.Add(full) || !File.Exists(full)) return;
                    var info = new FileInfo(full);
                    if ((info.Attributes & FileAttributes.ReparsePoint) != 0) return;
                    candidates.Add(info);
                }
                catch { }
            };

            // 优先在选中版本的隔离游戏目录内寻找标准 Minecraft 日志。
            AddMinecraftLogs(add, gameRoot);
            // 导入的旧启动器可能仍将所有版本写到 .minecraft/logs/latest.log。
            // 只有当其时间戳比所选版本自己的日志更新时才会选中它。
            if (!string.Equals(NormalizePath(gameDir), NormalizePath(gameRoot), StringComparison.OrdinalIgnoreCase))
                AddMinecraftLogs(add, gameDir);

            // PEL 的采集日志按版本 ID 和游戏目录哈希隔离，排除同名版本的其他游戏目录。
            if (!string.IsNullOrWhiteSpace(id) && Directory.Exists(launcherLogsDir))
            {
                string token = RootToken(gameDir);
                string pattern = "^" + Regex.Escape(id) + "-" + Regex.Escape(token) + @"-\d{4}-\d{2}-\d{2}-\d{6}(?:-[0-9a-f]{8})?\.log$";
                try
                {
                    foreach (string path in Directory.GetFiles(launcherLogsDir, "*.log", SearchOption.TopDirectoryOnly))
                        if (Regex.IsMatch(Path.GetFileName(path), pattern, RegexOptions.IgnoreCase)) add(path);
                }
                catch { }
            }

            return candidates.OrderByDescending(file => file.LastWriteTimeUtc).FirstOrDefault()?.FullName;
        }

        private static void AddMinecraftLogs(Action<string> add, string root)
        {
            if (string.IsNullOrWhiteSpace(root)) return;
            add(Path.Combine(root, "logs", "latest.log"));
            add(Path.Combine(root, "logs", "debug.log"));
        }

        private static bool IsReadableLog(string path)
        {
            try
            {
                var info = new FileInfo(Path.GetFullPath(path));
                return info.Exists && (info.Attributes & FileAttributes.ReparsePoint) == 0;
            }
            catch { return false; }
        }

        private static string NormalizePath(string path)
        {
            try { return Path.GetFullPath(path ?? "").TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar); }
            catch { return path ?? ""; }
        }

        internal static string RootToken(string gameDir)
        {
            using (var sha = System.Security.Cryptography.SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(gameDir ?? ""))).Replace("-", "").Substring(0, 8).ToLowerInvariant();
        }

        internal static GameLogSnapshot Read(string id)
        {
            if (string.IsNullOrWhiteSpace(id)) throw new InvalidOperationException("请先在左侧选择一个游戏实例，再打开 DeepSeek 网页。");
            var settings = Store.LoadSettings();
            var installed = Store.ListInstalled(settings).FirstOrDefault(v => Json.Str(Json.Pick(v, "id")) == id);
            if (installed == null) throw new InvalidOperationException("选中的实例已不存在，请重新选择。");

            string activeLogPath = null;
            lock (Launcher.Running)
            {
                activeLogPath = Launcher.Running.Values
                    .Where(game => string.Equals(game.Version, id, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(NormalizePath(game.GameDir), NormalizePath(Store.McDir), StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(game => game.StartedAt)
                    .Select(game => game.LogPath)
                    .FirstOrDefault(IsReadableLog);
            }

            string gameRoot = Json.Str(Json.Pick(installed, "gameRoot"));
            if (string.IsNullOrWhiteSpace(gameRoot))
            {
                try { gameRoot = Store.GameRoot(settings, id, installed); }
                catch { gameRoot = Store.VersionDir(settings, id); }
            }
            string path = FindLatestLogPath(id, Store.McDir, gameRoot, LogPaths.Games, activeLogPath);
            if (string.IsNullOrWhiteSpace(path))
                throw new InvalidOperationException("未找到此版本的游戏日志。请先启动该版本一次；PEL 会优先使用本次运行日志，也会读取 Minecraft 的 logs/latest.log。");

            string text;
            bool shortened;
            FileInfo file = new FileInfo(path);
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                const int head = 48 * 1024, tail = 192 * 1024;
                shortened = stream.Length > head + tail;
                var bytes = new byte[head + tail];
                int count = stream.Read(bytes, 0, shortened ? head : bytes.Length);
                text = Encoding.UTF8.GetString(bytes, 0, count);
                if (shortened)
                {
                    stream.Position = Math.Max(0, stream.Length - tail);
                    using (var reader = new StreamReader(stream, Encoding.UTF8, true))
                    { reader.ReadLine(); text += "\n[中间日志已截断]\n" + reader.ReadToEnd(); }
                }
            }
            if (string.IsNullOrWhiteSpace(text)) throw new InvalidOperationException("最新游戏日志为空，请稍后重试。");
            file.Refresh();
            string exit = Regex.Matches(text, @"# 退出码\s+(-?\d+)").Cast<Match>().Select(m => m.Groups[1].Value).LastOrDefault() ?? "尚未记录（可能仍在运行或异常中断）";
            var analysis = GameCrashAnalysis.Analyze(text);
            var errors = string.Join("\n", text.Split('\n').Where(l => Regex.IsMatch(l, @"(?i)error|exception|fatal|caused by|失败|错误")).Take(35));
            string body = Redact(text);
            if (body.Length > 28000) { body = body.Substring(0, 6000) + "\n[中间内容已截断]\n" + body.Substring(body.Length - 22000); shortened = true; }
            string time = file.LastWriteTime.ToString("s");
            string report = Redact("PEL 游戏诊断日志\r\n实例：" + id + "\r\n所属游戏目录：" + Store.McDir + "\r\nMinecraft：" + Json.Str(Json.Pick(installed, "mc"), "未知")
                + "\r\n加载器：" + Json.Str(Json.Pick(installed, "loader"), "未知") + " " + Json.Str(Json.Pick(installed, "loaderVersion"), "")
                + "\r\n日志文件：" + Path.GetFileName(path) + "\r\n日志时间：" + time + "\r\n退出码：" + exit
                + "\r\n" + (shortened ? "日志过长，保留开头、结尾与关键报错。" : "")
                + "\r\n\r\n" + analysis.Report() + "\r\n关键报错：\r\n" + errors.Substring(0, Math.Min(errors.Length, 4000)) + "\r\n\r\n" + body);
            return new GameLogSnapshot { Text = report, FileName = Path.GetFileName(path), LastWriteTime = file.LastWriteTime };
        }
    }
}
