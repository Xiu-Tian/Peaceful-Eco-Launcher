using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Pel
{
    internal static class DiagnosticLogs
    {
        private static System.Threading.Timer retentionTimer;
        internal static void StartRetention()
        {
            // Run once at startup, then every six hours while the launcher stays open.
            CleanupOldLauncherLogs(Store.LogsDir, Geode.Core.Log.LogFile, DateTime.UtcNow.AddDays(-14), true);
            retentionTimer = new System.Threading.Timer(_ =>
                CleanupOldLauncherLogs(Store.LogsDir, Geode.Core.Log.LogFile, DateTime.UtcNow.AddDays(-14), false),
                null, TimeSpan.FromHours(6), TimeSpan.FromHours(6));
        }
        internal static void CleanupOldLauncherLogs(string directory, string current, DateTime cutoff, bool rotate)
        {
            try
            {
                if (!Directory.Exists(directory) || (File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) return;
                foreach (var file in AllLogFiles(directory))
                {
                    try
                    {
                        if ((file.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                        if (string.Equals(file.FullName, current, StringComparison.OrdinalIgnoreCase)) continue;
                        bool rolling = file.Name == "bootstrap.log" || file.Name == "web.log" || file.Name == "launcher-errors.log";
                        bool dated = Regex.IsMatch(file.Name, @"^launcher-[0-9]{8}[.]log$", RegexOptions.IgnoreCase)
                            || file.Name.StartsWith("launcher-archive-", StringComparison.OrdinalIgnoreCase);
                        if (!rolling && !dated) continue; // Game/session logs are not launcher logs.
                        if (rolling && rotate && (file.LastWriteTimeUtc < cutoff || file.Length > 8L * 1024 * 1024))
                        {
                            var archive = Path.Combine(file.DirectoryName, "launcher-archive-" + Path.GetFileNameWithoutExtension(file.Name)
                                + "-" + Guid.NewGuid().ToString("N") + ".log");
                            DateTime modified = file.LastWriteTimeUtc;
                            File.Move(file.FullName, archive);
                            File.SetLastWriteTimeUtc(archive, modified);
                            if (modified < cutoff) File.Delete(archive);
                        }
                        else if (dated && file.LastWriteTimeUtc < cutoff) File.Delete(file.FullName);
                    }
                    catch (IOException) { } // A log in use by another process is retained.
                    catch (UnauthorizedAccessException) { }
                }
            }
            catch { } // Retention must never prevent the launcher from starting.
        }

        private sealed class SnapshotStream : Stream
        {
            private readonly Stream source;
            private long remaining;
            internal SnapshotStream(Stream source) { this.source = source; remaining = source.Length; }
            public override int Read(byte[] buffer, int offset, int count)
            { int read = source.Read(buffer, offset, (int)Math.Min(count, remaining)); remaining -= read; return read; }
            public override bool CanRead { get { return true; } }
            public override bool CanSeek { get { return false; } }
            public override bool CanWrite { get { return false; } }
            public override long Length { get { throw new NotSupportedException(); } }
            public override long Position { get { throw new NotSupportedException(); } set { throw new NotSupportedException(); } }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) { throw new NotSupportedException(); }
            public override void SetLength(long value) { throw new NotSupportedException(); }
            public override void Write(byte[] buffer, int offset, int count) { throw new NotSupportedException(); }
        }

        // Apply at capture, preview and export, including legacy log files.
        internal static string Redact(string text)
        {
            if (string.IsNullOrEmpty(text)) return text;
            text = Regex.Replace(text, @"(?i)(Bearer\s+)[A-Za-z0-9._~+/=-]+", "$1[已隐藏]");
            text = Regex.Replace(text, @"(?im)(\b(?:cookie|set-cookie|authorization|proxy-authorization)\s*:\s*)[^\r\n]+", "$1[已隐藏]");
            text = Regex.Replace(text, @"(?i)((?:""|')?(?:cookie|cookies|set-cookie|authorization|proxy-authorization)(?:""|')?\s*[:=]\s*(?:""|')?)([^""'\r\n]+)", "$1[已隐藏]");
            text = Regex.Replace(text, @"(?i)((?:--)?(?:access[_-]?token|refresh[_-]?token|id[_-]?token|client[_-]?secret|password|aiTranslateKey|api[_-]?key|auth_session)\b[""']?\s*(?:[:=]\s*|\s+)[""']?)([^\s,""'<>]+)", "$1[已隐藏]");
            text = Regex.Replace(text, @"(?i)([?&](?:access[_-]?token|refresh[_-]?token|id[_-]?token|token|session|auth|signature|sig|code)=)[^&#\s""'<>]*", "$1[已隐藏]");
            return Regex.Replace(text, @"\bsk-[A-Za-z0-9_-]{12,}\b", "[已隐藏的 API Key]");
        }

        private static FileInfo[] AllLogFiles(string directory)
        {
            var files = new List<FileInfo>();
            var root = new DirectoryInfo(directory);
            files.AddRange(root.GetFiles("*", SearchOption.TopDirectoryOnly).Where(f =>
                f.Extension.Equals(".log", StringComparison.OrdinalIgnoreCase)
                || f.Extension.Equals(".txt", StringComparison.OrdinalIgnoreCase)
                || f.Extension.Equals(".json", StringComparison.OrdinalIgnoreCase)));
            foreach (string category in new[] { LogPaths.LauncherCategory, LogPaths.StartupCategory, LogPaths.GameCategory, LogPaths.DownloadCategory })
            {
                string path = Path.Combine(directory, category);
                try
                {
                    if (!Directory.Exists(path) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) continue;
                    files.AddRange(new DirectoryInfo(path).GetFiles("*", SearchOption.TopDirectoryOnly).Where(f =>
                        f.Extension.Equals(".log", StringComparison.OrdinalIgnoreCase)
                        || f.Extension.Equals(".txt", StringComparison.OrdinalIgnoreCase)
                        || f.Extension.Equals(".json", StringComparison.OrdinalIgnoreCase)));
                }
                catch { }
            }
            return files.Where(f => (f.Attributes & FileAttributes.ReparsePoint) == 0)
                .OrderByDescending(f => f.LastWriteTimeUtc).ToArray();
        }

        private static FileInfo[] Files()
        {
            Directory.CreateDirectory(Store.LogsDir);
            return AllLogFiles(Store.LogsDir);
        }

        public static object List()
        {
            return new Dictionary<string, object> {
                { "directory", Store.LogsDir }, { "current", LogPaths.RelativeName(Geode.Core.Log.LogFile) },
                { "files", Files().Select(f => (object)new Dictionary<string, object> {
                    { "name", LogPaths.RelativeName(f.FullName) },
                    { "category", CategoryLabel(f.DirectoryName) },
                    { "fileName", f.Name }, { "size", f.Length }, { "modified", f.LastWriteTime.ToString("s") }
                }).ToArray() }
            };
        }

        private static string CategoryLabel(string directory)
        {
            if (string.Equals(directory, Store.LogsDir, StringComparison.OrdinalIgnoreCase)) return "未分类";
            string name = Path.GetFileName(directory);
            if (name == LogPaths.LauncherCategory) return "启动器";
            if (name == LogPaths.StartupCategory) return "启动诊断";
            if (name == LogPaths.GameCategory) return "游戏启动";
            if (name == LogPaths.DownloadCategory) return "下载性能";
            return name;
        }

        public static object Read(string name)
        {
            if (string.IsNullOrEmpty(name)) throw new IOException("无效的日志文件名");
            string relative = name.Replace('\\', '/').TrimStart('/');
            if (relative.Split('/').Any(part => part.Length == 0 || part == "." || part == "..")) throw new IOException("无效的日志文件名");
            var file = Files().FirstOrDefault(f => string.Equals(LogPaths.RelativeName(f.FullName), relative, StringComparison.OrdinalIgnoreCase));
            if (file == null) throw new FileNotFoundException("日志文件不存在");
            using (var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                long start = Math.Max(0, stream.Length - 128 * 1024);
                stream.Seek(start, SeekOrigin.Begin);
                using (var reader = new StreamReader(stream, Encoding.UTF8, true))
                {
                    if (start > 0) reader.ReadLine(); // Discard the partial UTF-8 line.
                    return new Dictionary<string, object> {
                        { "name", file.Name }, { "text", Redact(reader.ReadToEnd()) }, { "truncated", start > 0 }
                    };
                }
            }
        }

        internal static string ExportTo(string destination)
        {
            if (!destination.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) throw new IOException("请保存为 ZIP 文件");
            string temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var zip = ZipFile.Open(temporary, ZipArchiveMode.Create))
                {
                    var errors = new List<string>();
                    foreach (var file in Files())
                    {
                        try
                        {
                            using (var input = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                            using (var reader = new StreamReader(new SnapshotStream(input), Encoding.UTF8, true))
                            using (var writer = new StreamWriter(zip.CreateEntry("logs/" + LogPaths.RelativeName(file.FullName)).Open(), new UTF8Encoding(false)))
                            {
                                // Snapshot length: exporting must not chase an actively growing log forever.
                                string line;
                                while ((line = reader.ReadLine()) != null)
                                    writer.WriteLine(Redact(line));
                            }
                        }
                        catch (Exception ex) { errors.Add(LogPaths.RelativeName(file.FullName) + ": " + ex.Message); }
                    }
                    var settings = Store.LoadSettings();
                    using (var writer = new StreamWriter(zip.CreateEntry("诊断说明.txt").Open(), new UTF8Encoding(false)))
                    {
                        writer.WriteLine("Peaceful Eco Launcher " + LauncherUpdater.CurrentVersion() + " 诊断日志\n导出时间：" + DateTime.Now.ToString("s"));
                        writer.WriteLine("Windows：" + Environment.OSVersion + "\n.NET：" + Environment.Version + "\n64 位进程：" + Environment.Is64BitProcess);
                        writer.WriteLine("日志目录：" + Store.LogsDir + "\n游戏目录：" + Store.McDir);
                        writer.WriteLine("下载源：" + settings.Source + "\n下载线程数：" + settings.DownloadThreads);
                        writer.WriteLine("包含启动器、界面错误和游戏启动输出日志；不包含账户配置、密码或设置文件。已自动隐藏常见令牌与 API Key。分享前仍可自行检查日志内容。");
                        foreach (string error in errors) writer.WriteLine("未能导出：" + error);
                    }
                }
                File.Copy(temporary, destination, true);
                return destination;
            }
            finally { try { File.Delete(temporary); } catch { } }
        }

        public static async Task<object> Export()
        {
            // Leave WebView2's COM callback before opening a modal native dialog.
            await Task.Yield();
            string path;
            using (var dialog = new SaveFileDialog {
                Title = "导出启动器诊断日志", Filter = "诊断日志压缩包 (*.zip)|*.zip", DefaultExt = "zip",
                AddExtension = true, OverwritePrompt = true,
                FileName = "PeacefulEco-诊断日志-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".zip"
            })
            {
                if (dialog.ShowDialog() != DialogResult.OK) return new Dictionary<string, object> { { "cancelled", true } };
                path = dialog.FileName;
            }
            await Task.Run(() => ExportTo(path)).ConfigureAwait(false);
            return new Dictionary<string, object> { { "ok", true }, { "path", path } };
        }
    }
}
