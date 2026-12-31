using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;
using Microsoft.Web.WebView2.Core;

namespace Pel
{
    /// <summary>WebView2 diagnostic formatting. Keep account and profile data out of logs.</summary>
    internal static class WebViewDiagnostics
    {
        internal static string SdkVersion
        {
            get
            {
                try
                {
                    Assembly assembly = typeof(CoreWebView2Environment).Assembly;
                    string assemblyVersion = assembly.GetName().Version == null ? "未知" : assembly.GetName().Version.ToString();
                    string fileVersion = string.IsNullOrWhiteSpace(assembly.Location)
                        ? "未知" : FileVersionInfo.GetVersionInfo(assembly.Location).FileVersion;
                    return "assembly=" + assemblyVersion + ";file=" + (fileVersion ?? "未知");
                }
                catch { return "未知"; }
            }
        }

        internal static string WindowsAndProcess
        {
            get
            {
                return "Windows=" + Environment.OSVersion + ";WindowsVersion=" + Environment.OSVersion.Version
                    + ";processArchitecture=" + (IntPtr.Size == 8 ? "64-bit" : "32-bit")
                    + ";processBits=" + (IntPtr.Size * 8)
                    + ";osBits=" + (Environment.Is64BitOperatingSystem ? 64 : 32)
                    + ";account=" + Account;
            }
        }

        /// <summary>账户/提权/完整性快照；失败时返回可读占位，不抛异常。</summary>
        internal static string Account
        {
            get
            {
                try { return WebViewAccount.Current().Describe(); }
                catch (Exception ex) { return "不可读(" + ex.GetType().Name + ")"; }
            }
        }

        /// <summary>
        /// UserDataFolder 现场证据：属主、残留锁文件、Crashpad 报告、当前 WebView2 进程数量与提权状态。
        /// 这些是判断「同一个 UDF 被别的会话/别的权限级别占用」与「浏览器进程被外部终止」的关键。
        /// </summary>
        internal static string UserDataFolderEvidence(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return "path=(none)";
            var parts = new List<string>();
            try
            {
                bool exists = Directory.Exists(path);
                parts.Add("exists=" + exists);
                if (exists)
                {
                    try
                    {
                        var security = new DirectorySecurity(path, AccessControlSections.Owner);
                        var owner = security.GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
                        parts.Add("owner=" + (owner == null ? "未知" : MaskSid(owner.Value)));
                    }
                    catch (Exception ex) { parts.Add("owner=不可读(" + ex.GetType().Name + ")"); }
                    foreach (string lockName in new[] { "SingletonLock", "SingletonCookie", "lockfile", @"EBWebView\lockfile" })
                    {
                        try { if (File.Exists(Path.Combine(path, lockName))) parts.Add("lock:" + lockName); }
                        catch { }
                    }
                    try
                    {
                        string crashpad = Path.Combine(path, "EBWebView", "Crashpad", "reports");
                        if (Directory.Exists(crashpad))
                        {
                            string[] reports = Directory.GetFiles(crashpad);
                            string newest = reports.OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
                            parts.Add("crashpadReports=" + reports.Length
                                + (newest == null ? "" : "；newest=" + Path.GetFileName(newest)
                                    + "@" + File.GetLastWriteTimeUtc(newest).ToString("yyyy-MM-dd HH:mm:ss") + "Z"));
                        }
                    }
                    catch { }
                }
                int total = 0, elevated = 0;
                try
                {
                    foreach (Process process in Process.GetProcessesByName("msedgewebview2"))
                    {
                        total++;
                        try { if (Geode.Core.U.IsProcessElevated(process.Id)) elevated++; }
                        finally { try { process.Dispose(); } catch { } }
                    }
                }
                catch { }
                parts.Add("webview2Procs=" + total + (elevated > 0 ? "(其中提权=" + elevated + ")" : ""));
            }
            catch (Exception ex) { parts.Add("evidence=失败(" + ex.GetType().Name + ")"); }
            return SafeText(string.Join("；", parts.ToArray()));
        }

        /// <summary>属主 SID 不进日志，只保留稳定的短哈希，便于跨日志比对同一个人。</summary>
        private static string MaskSid(string sid)
        {
            if (string.IsNullOrEmpty(sid)) return "未知";
            try
            {
                using (var sha = System.Security.Cryptography.SHA256.Create())
                {
                    byte[] hash = sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(sid));
                    var text = new System.Text.StringBuilder("sid#");
                    for (int i = 0; i < 4; i++) text.Append(hash[i].ToString("x2"));
                    return text.ToString();
                }
            }
            catch { return "未知"; }
        }

        internal static string SafePath(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return path;
            string safe = path;
            ReplaceRoot(ref safe, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "%USERPROFILE%");
            ReplaceRoot(ref safe, Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "%LOCALAPPDATA%");
            ReplaceRoot(ref safe, Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "%APPDATA%");
            try { ReplaceRoot(ref safe, Distribution.Root, "%PEL_ROOT%"); } catch { }
            // Also mask a Windows profile root if a non-standard profile path was not returned by .NET.
            safe = Regex.Replace(safe, @"(?i)[A-Z]:\\Users\\[^\\/\s""'<>;|]+", "%USERPROFILE%");
            return SafeText(safe);
        }

        internal static string SafeText(string value)
        {
            if (string.IsNullOrEmpty(value)) return value;
            string safe = value;
            ReplaceRoot(ref safe, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "%USERPROFILE%");
            ReplaceRoot(ref safe, Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "%LOCALAPPDATA%");
            ReplaceRoot(ref safe, Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "%APPDATA%");
            try { ReplaceRoot(ref safe, Distribution.Root, "%PEL_ROOT%"); } catch { }
            safe = Regex.Replace(safe, @"(?i)[A-Z]:\\Users\\[^\\/\s""'<>;|]+", "%USERPROFILE%");
            return DiagnosticLogs.Redact(safe);
        }

        internal static string SafeException(Exception error)
        {
            return error == null ? "(none)" : SafeText(error.ToString());
        }

        [DllImport("kernel32.dll")]
        private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int processId);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern bool QueryFullProcessImageNameW(SafeProcessHandle process, uint flags, StringBuilder path, ref uint size);

        // WebView2 在 UI 线程连续通知子进程启动，避免每次为读取路径枚举进程和模块。
        internal static string TryGetProcessImagePath(int processId)
        {
            const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
            if (processId <= 0) return null;
            using (var process = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, processId))
            {
                if (process.IsInvalid) return null;
                var path = new StringBuilder(512);
                uint size = (uint)path.Capacity;
                return QueryFullProcessImageNameW(process, 0, path, ref size) ? path.ToString() : null;
            }
        }

        internal static string ProcessSnapshot(CoreWebView2Environment environment)
        {
            try
            {
                var infos = environment == null ? null : environment.GetProcessInfos();
                if (infos == null) return "unavailable";
                return string.Join(",", infos.Select(item => item.Kind + ":pid=" + item.ProcessId).ToArray());
            }
            catch (Exception ex) { return "unavailable(" + SafeText(ex.GetType().Name + ": " + ex.Message) + ")"; }
        }

        private static void ReplaceRoot(ref string value, string root, string token)
        {
            if (string.IsNullOrWhiteSpace(root)) return;
            string normalized = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (value.Equals(normalized, StringComparison.OrdinalIgnoreCase))
            {
                value = token;
                return;
            }
            if (value.StartsWith(normalized + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                || value.StartsWith(normalized + Path.AltDirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                value = token + value.Substring(normalized.Length);
        }
    }
}
