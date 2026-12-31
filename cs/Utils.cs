using System.Runtime.InteropServices;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace Geode.Core
{
    /// <summary>通用小工具：字节格式化、哈希、安全文件操作、重试。</summary>
    public static class U
    {
        public static string Bytes(long bytes)
        {
            if (bytes < 0) return "0 B";
            string[] units = { "B", "KB", "MB", "GB", "TB" };
            double v = bytes;
            int u = 0;
            while (v >= 1024 && u < units.Length - 1) { v /= 1024; u++; }
            if (u == 0) return ((long)v).ToString(CultureInfo.InvariantCulture) + " B";
            return v.ToString(v >= 100 ? "0" : v >= 10 ? "0.0" : "0.00", CultureInfo.InvariantCulture) + " " + units[u];
        }

        /// <summary>
        /// 下载量、关注数这类「个数」的格式化：1234 → 1.2K，12345678 → 12.3M。
        /// 注意不要和 Bytes（文件大小）混用，否则会出现「12.3 MB 次下载」。
        /// </summary>
        public static string Count(long value)
        {
            if (value < 0) return "0";
            if (value >= 1000000000L)
                return Trim((double)value / 1000000000.0) + "B";
            if (value >= 1000000L)
                return Trim((double)value / 1000000.0) + "M";
            if (value >= 1000L)
                return Trim((double)value / 1000.0) + "K";
            return value.ToString(CultureInfo.InvariantCulture);
        }

        private static string Trim(double v)
        {
            if (v >= 100) return v.ToString("0", CultureInfo.InvariantCulture);
            if (v >= 10) return v.ToString("0.0", CultureInfo.InvariantCulture);
            return v.ToString("0.0", CultureInfo.InvariantCulture);
        }

        public static string Speed(double bytesPerSecond)
        {
            return Bytes((long)Math.Max(0, bytesPerSecond)) + "/s";
        }

        public static string Percent(double v)
        {
            if (double.IsNaN(v) || double.IsInfinity(v)) return "0%";
            return v.ToString("0", CultureInfo.InvariantCulture) + "%";
        }

        public static string Sha1Hex(byte[] data)
        {
            using (var sha = SHA1.Create())
            {
                byte[] h = sha.ComputeHash(data);
                return Hex(h);
            }
        }

        public static string Sha1Hex(string text)
        {
            return Sha1Hex(Encoding.UTF8.GetBytes(text ?? ""));
        }

        public static string Hex(byte[] data)
        {
            var sb = new StringBuilder(data.Length * 2);
            for (int i = 0; i < data.Length; i++) sb.Append(data[i].ToString("x2", CultureInfo.InvariantCulture));
            return sb.ToString();
        }

        // Only use extended syntax at filesystem boundaries, never in metadata or Java arguments.
        internal static string IoPath(string path)
        {
            if (string.IsNullOrEmpty(path) || path.Length < 248 || Path.DirectorySeparatorChar != '\\'
                || path.StartsWith(@"\\?\", StringComparison.Ordinal)
                || path.StartsWith(@"\\.\", StringComparison.Ordinal)) return path;
            string full = Path.GetFullPath(path);
            // Preserve Win32 normalization for names that extended syntax would reinterpret.
            foreach (string part in full.Split('\\'))
                if (part.EndsWith(".", StringComparison.Ordinal) || part.EndsWith(" ", StringComparison.Ordinal)) return path;
            return ModpackInstaller.ExtendedArchiveIoPath(full);
        }

        public static bool FileSha1Matches(string path, string expected)
        {
            using var performance = DownloadPerformance.Measure("verify.sha1");
            path = IoPath(path);
            if (string.IsNullOrEmpty(expected)) return File.Exists(path);
            if (!File.Exists(path)) return false;
            try
            {
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan))
                using (var sha = SHA1.Create())
                {
                    DownloadPerformance.Count("verify.sha1.bytes", fs.Length);
                    byte[] h = sha.ComputeHash(fs);
                    return string.Equals(Hex(h), expected, StringComparison.OrdinalIgnoreCase);
                }
            }
            catch { return false; }
        }

        public static string FileSha1(string path)
        {
            using (var fs = new FileStream(IoPath(path), FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan))
            using (var sha = SHA1.Create())
                return Hex(sha.ComputeHash(fs));
        }

        public static long FileSize(string path)
        {
            try
            {
                var fi = new FileInfo(IoPath(path));
                return fi.Exists ? fi.Length : -1;
            }
            catch { return -1; }
        }

        public static void EnsureDir(string path)
        {
            if (string.IsNullOrEmpty(path)) return;
            path = IoPath(path);
            if (!Directory.Exists(path)) Directory.CreateDirectory(path);
        }

        public static void EnsureParent(string filePath)
        {
            EnsureDir(Path.GetDirectoryName(filePath));
        }

        /// <summary>写入文本文件（自动建目录，先写临时文件再替换，避免半截文件）。</summary>
        public static void WriteAllText(string path, string content)
        {
            EnsureParent(path);
            string tmp = path + ".peltmp";
            File.WriteAllText(tmp, content, new UTF8Encoding(false));
            Replace(tmp, path);
        }

        public static void WriteAllBytes(string path, byte[] content)
        {
            EnsureParent(path);
            string tmp = path + ".peltmp";
            File.WriteAllBytes(tmp, content);
            Replace(tmp, path);
        }

        public static string ReadAllText(string path)
        {
            if (!File.Exists(path)) return null;
            return File.ReadAllText(path, Encoding.UTF8);
        }

        private static void Replace(string tmp, string path)
        {
            if (File.Exists(path))
            {
                try { File.Replace(tmp, path, null); return; }
                catch { try { File.Delete(path); } catch { } }
            }
            File.Move(tmp, path);
        }

        public static void TryDelete(string path)
        {
            try { path = IoPath(path); if (File.Exists(path)) File.Delete(path); } catch { }
        }

        /// <summary>失败重试的封装，用于不稳定的网络操作。</summary>
        public static T Retry<T>(Func<T> action, int attempts, Action<Exception, int> onFail)
        {
            Exception last = null;
            for (int i = 1; i <= attempts; i++)
            {
                try { return action(); }
                catch (Exception ex)
                {
                    last = ex;
                    if (i < attempts)
                    {
                        if (onFail != null) onFail(ex, i);
                        Thread.Sleep(Math.Min(4000, 250 * i * i));
                    }
                }
            }
            throw last;
        }

        public static void Retry(Action action, int attempts, Action<Exception, int> onFail)
        {
            Retry<object>(() => { action(); return null; }, attempts, onFail);
        }

        public static string EscapeArg(string arg)
        {
            if (arg == null) return "\"\"";
            if (arg.Length > 0 && arg.IndexOfAny(new char[] { ' ', '\t', '"' }) < 0) return arg;
            return "\"" + arg.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
        }

        public static string JoinArgs(IEnumerable<string> args)
        {
            var sb = new StringBuilder();
            foreach (string a in args)
            {
                if (sb.Length > 0) sb.Append(' ');
                sb.Append(EscapeArg(a));
            }
            return sb.ToString();
        }

        public static string Trim(string s, int max)
        {
            if (s == null) return "";
            s = s.Trim();
            return s.Length <= max ? s : s.Substring(0, max) + "…";
        }

        public static bool IsSubPath(string root, string path)
        {
            try
            {
                string r = Path.GetFullPath(root).TrimEnd('\\') + "\\";
                string p = Path.GetFullPath(path);
                return p.StartsWith(r, StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        public static string NormalizeVersionName(string name)
        {
            if (string.IsNullOrEmpty(name)) return "";
            name = name.Trim();
            foreach (char c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
            return name;
        }

        /// <summary>把 C# 版本号（如 1.8.9 / 26.3）解析成可比较的数组。</summary>
        public static int CompareVersion(string a, string b)
        {
            int[] pa = ParseVersion(a), pb = ParseVersion(b);
            int n = Math.Max(pa.Length, pb.Length);
            for (int i = 0; i < n; i++)
            {
                int x = i < pa.Length ? pa[i] : 0;
                int y = i < pb.Length ? pb[i] : 0;
                if (x != y) return x < y ? -1 : 1;
            }
            return 0;
        }

        private static int[] ParseVersion(string s)
        {
            var list = new List<int>();
            if (string.IsNullOrEmpty(s)) return list.ToArray();
            var sb = new StringBuilder();
            foreach (char c in s)
            {
                if (c >= '0' && c <= '9') sb.Append(c);
                else if (sb.Length > 0) { list.Add(int.Parse(sb.ToString(), CultureInfo.InvariantCulture)); sb.Length = 0; }
            }
            if (sb.Length > 0) list.Add(int.Parse(sb.ToString(), CultureInfo.InvariantCulture));
            return list.ToArray();
        }

        public static string TimeStamp()
        {
            return DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        }

        public static string ShortTime()
        {
            return DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        }

        public static string FriendlySize(string path)
        {
            if (!Directory.Exists(path)) return "—";
            try
            {
                long total = 0;
                foreach (string f in Directory.GetFiles(path, "*", SearchOption.AllDirectories))
                {
                    try { total += new FileInfo(f).Length; } catch { }
                }
                return Bytes(total);
            }
            catch { return "—"; }
        }

        public static void OpenFolder(string path)
        {
            EnsureDir(path);
            try { System.Diagnostics.Process.Start("explorer.exe", "\"" + path + "\""); } catch { }
        }

        /// <summary>当前进程是否以管理员（提升）权限运行。</summary>
        public static bool IsElevated()
        {
            try
            {
                using (var id = System.Security.Principal.WindowsIdentity.GetCurrent())
                    return new System.Security.Principal.WindowsPrincipal(id)
                        .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
            }
            catch { return false; }
        }

        /// <summary>
        /// 用默认浏览器打开网址。
        ///
        /// 关键点：启动器如果是以管理员身份运行的，直接 Process.Start(url) 会让浏览器
        /// 继承提升权限，Edge / Chrome 就会弹「已有实例正在以提升的权限运行，是否要重启」，
        /// 用户还得点一次确认，登录流程就卡住了。
        /// 所以提权时改走普通权限的桌面 shell：
        ///   1) Shell.Application 的 ShellExecute（由 explorer 代理，权限是登录用户的普通权限）
        ///   2) 退化方案 explorer.exe &lt;url&gt;
        ///   3) 再退化才直接启动
        /// </summary>
        public static bool OpenUrl(string url)
        {
            if (string.IsNullOrEmpty(url)) return false;

            if (IsElevated())
            {
                // 提权时浏览器不能直接启动（会继承提权，Edge/Chrome 会弹
                // 「已有实例正在以提升的权限运行」）。按可靠性依次尝试：
                // 1) 用桌面 shell 的令牌直接以用户身份启动（最确定）
                // 2) Shell.Application COM（由 explorer 代理执行）
                // 3) 交给 explorer 转交默认浏览器
                if (OpenViaShell(url)) { Log.Info("已在浏览器中打开链接（Shell COM）"); return true; }
                if (OpenViaExplorer(url)) { Log.Info("已通过资源管理器打开链接"); return true; }
                if (OpenViaCmd(url)) { Log.Info("已通过 cmd start 打开链接"); return true; }
                Log.Warn("自动打开浏览器失败，请手动访问：" + url);
                return false;
            }

            if (StartUrl(url)) { Log.Info("已在浏览器中打开链接"); return true; }
            if (OpenViaShell(url)) { Log.Info("已在浏览器中打开链接（Shell COM）"); return true; }
            if (OpenViaExplorer(url)) { Log.Info("已通过资源管理器打开链接"); return true; }
            if (OpenViaCmd(url)) { Log.Info("已通过 cmd start 打开链接"); return true; }
            Log.Warn("自动打开浏览器失败，请手动访问：" + url);
            return false;
        }

        /// <summary>交给桌面 Shell 打开（不会继承本进程的提权）。</summary>
        private static bool OpenViaShell(string url)
        {
            try
            {
                Type shellType = Type.GetTypeFromProgID("Shell.Application");
                if (shellType == null) { Log.Warn("找不到 Shell.Application"); return false; }
                object shell = Activator.CreateInstance(shellType);
                if (shell == null) { Log.Warn("无法创建 Shell.Application"); return false; }
                shellType.InvokeMember("ShellExecute",
                    System.Reflection.BindingFlags.InvokeMethod, null, shell,
                    new object[] { url, string.Empty, string.Empty, "open", 1 });
                return true;
            }
            catch (Exception ex)
            {
                Log.Warn("Shell.Application 打开链接失败：" + ex.GetType().Name + " " + ex.Message);
                return false;
            }
        }

        private static bool OpenViaExplorer(string url)
        {
            try
            {
                // explorer.exe 在 %WINDIR% 下，不在 System32，用完整路径更稳
                string explorer = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = System.IO.File.Exists(explorer) ? explorer : "explorer.exe",
                    Arguments = "\"" + url + "\"",
                    UseShellExecute = true
                });
                return true;
            }
            catch { return false; }
        }

        /// <summary>用 cmd 的 start 打开（它内部走 ShellExecute，有些环境这条能通）。</summary>
        private static bool OpenViaCmd(string url)
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = "/c start \"\" \"" + url + "\"",
                    UseShellExecute = false,
                    CreateNoWindow = true
                });
                return true;
            }
            catch { return false; }
        }

        /// <summary>
        /// 以普通权限重新启动自己（经桌面 shell 启动，不会继承本进程的提权）。
        /// 提权运行是浏览器打不开、拖拽失效等问题的根源，能在启动时纠正就一劳永逸。
        /// </summary>
                private static bool StartUrl(string url)
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = url,
                    UseShellExecute = true
                });
                return true;
            }
            catch { return false; }
        }

        public static bool IsWindows()
        {
            return Environment.OSVersion.Platform == PlatformID.Win32NT;
        }

        // ================= 进程提权检测 =================

        private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
        private const uint TOKEN_QUERY = 0x0008;
        private const int TokenElevation = 20;

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool GetTokenInformation(IntPtr token, int infoClass,
            IntPtr info, int infoLength, out int returnLength);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr h);

        /// <summary>某个进程是不是以管理员（提权）权限在跑。</summary>
        public static bool IsProcessElevated(int pid)
        {
            if (!IsWindows() || pid <= 0) return false;
            IntPtr process = IntPtr.Zero, token = IntPtr.Zero;
            IntPtr buffer = IntPtr.Zero;
            try
            {
                process = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
                if (process == IntPtr.Zero)
                {
                    // 打不开句柄通常意味着对方完整性级别更高
                    return Marshal.GetLastWin32Error() == 5;
                }
                if (!OpenProcessToken(process, TOKEN_QUERY, out token))
                {
                    // 同上：普通权限进程读不到提权进程的令牌
                    return Marshal.GetLastWin32Error() == 5;
                }

                int size;
                GetTokenInformation(token, TokenElevation, IntPtr.Zero, 0, out size);
                if (size <= 0) return false;
                buffer = Marshal.AllocHGlobal(size);
                if (!GetTokenInformation(token, TokenElevation, buffer, size, out size)) return false;
                return Marshal.ReadInt32(buffer) != 0;
            }
            catch { return false; }
            finally
            {
                if (buffer != IntPtr.Zero) Marshal.FreeHGlobal(buffer);
                if (token != IntPtr.Zero) CloseHandle(token);
                if (process != IntPtr.Zero) CloseHandle(process);
            }
        }

        /// <summary>
        /// 找出「以管理员权限运行」的浏览器进程。
        ///
        /// 这种进程会让之后所有正常启动的浏览器弹
        /// 「Microsoft Edge 未响应，因为现有实例正在以提升的权限运行」。
        /// </summary>
        public static List<int> ElevatedBrowserProcessIds()
        {
            var ids = new List<int>();
            string[] names = { "msedge", "chrome", "firefox", "brave", "opera", "360se", "360chrome" };
            foreach (string name in names)
            {
                System.Diagnostics.Process[] list;
                try { list = System.Diagnostics.Process.GetProcessesByName(name); }
                catch { continue; }
                foreach (System.Diagnostics.Process p in list)
                {
                    try
                    {
                        if (IsProcessElevated(p.Id)) ids.Add(p.Id);
                    }
                    catch { }
                    finally { try { p.Dispose(); } catch { } }
                }
            }
            return ids;
        }

        /// <summary>结束指定的进程，返回成功结束的个数。</summary>
                public static string OsName()
        {
            try
            {
                var v = Environment.OSVersion.Version;
                if (v.Major >= 10) return "Windows 10/11 (" + v.ToString() + ")";
                return "Windows " + v.ToString();
            }
            catch { return "Windows"; }
        }
    }
}
