using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security;
using Microsoft.Win32;

namespace Pel
{
    internal sealed class WebViewEnvironmentOverrides
    {
        public string BrowserExecutableFolderRaw;
        public string BrowserExecutableFolder;
        public string UserDataFolderRaw;
        public string AdditionalBrowserArgumentsRaw;
        public string ReleaseChannelPreference;
        public string RuntimeIssue;
    }

    /// <summary>WebView2 路径约束、用户目录选择与环境覆盖诊断。</summary>
    internal static class WebViewPaths
    {
        private static readonly object EnvironmentGate = new object();
        private static WebViewEnvironmentOverrides capturedOverrides;
        private static readonly HashSet<string> MigrationSkipDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Cache", "Code Cache", "GPUCache", "DawnCache", "GrShaderCache", "ShaderCache",
            "Crashpad", "Crash Reports", "BrowserMetrics", "Safe Browsing", "CacheStorage"
        };
        private static readonly HashSet<string> MigrationSkipFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "SingletonLock", "SingletonCookie", "SingletonSocket", "DevToolsActivePort", "LOCK"
        };

        /// <summary>
        /// 规范化为绝对目录路径。相对路径按 WebView2 约定相对于应用程序目录解析，
        /// 并拒绝把 D:\\root\\D:\\other 这类重复盘符传入 Runtime / UserDataFolder。
        /// </summary>
        internal static string NormalizeDirectory(string path, string applicationBaseDirectory)
        {
            if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("路径为空", "path");
            string value = Environment.ExpandEnvironmentVariables(path.Trim().Trim('"'));
            if (HasEmbeddedDrivePrefix(value)) throw new ArgumentException("路径包含重复盘符：" + value, "path");
            if (HasDriveRelativePrefix(value)) throw new ArgumentException("不支持不完整的盘符相对路径：" + value, "path");

            string baseDirectory = string.IsNullOrWhiteSpace(applicationBaseDirectory)
                ? AppDomain.CurrentDomain.BaseDirectory : applicationBaseDirectory;
            if (!Path.IsPathRooted(baseDirectory)) baseDirectory = Path.GetFullPath(baseDirectory);
            string combined = Path.IsPathRooted(value) ? value : Path.Combine(baseDirectory, value);
            string full = Path.GetFullPath(combined);
            if (!Path.IsPathRooted(full) || HasEmbeddedDrivePrefix(full))
                throw new ArgumentException("无法解析为有效的绝对目录路径：" + full, "path");
            return TrimEndingSeparator(full);
        }

        internal static bool IsWellFormedAbsoluteDirectory(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathRooted(path) || HasEmbeddedDrivePrefix(path)) return false;
            try { return string.Equals(NormalizeDirectory(path, null), TrimEndingSeparator(Path.GetFullPath(path)), StringComparison.OrdinalIgnoreCase); }
            catch { return false; }
        }

        /// <summary>
        /// WebView2 用户数据目录必须是本地固定卷：网络/漫游/可移动盘上的 UDF 会让浏览器
        /// 进程起不来或直接崩溃（见 Microsoft WebView2 文档 user-data-folder 的注意事项）。
        /// </summary>
        internal static bool IsLocalFixedDirectory(string path)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(path)) return false;
                string full = Path.GetFullPath(Environment.ExpandEnvironmentVariables(path));
                if (full.StartsWith(@"\\", StringComparison.Ordinal)) return false; // UNC 共享
                string root = Path.GetPathRoot(full);
                if (string.IsNullOrWhiteSpace(root)) return false;
                return new DriveInfo(root).DriveType == DriveType.Fixed;
            }
            catch { return false; }
        }

        internal static string BuildProfileDirectory(string localAppData, string productFolder, string profileName)
        {
            if (string.IsNullOrWhiteSpace(localAppData)) throw new ArgumentException("LocalAppData 未提供", "localAppData");
            if (!IsSafeSegment(productFolder) || !IsSafeSegment(profileName)) throw new ArgumentException("WebView2 配置目录名无效");
            return NormalizeDirectory(Path.Combine(localAppData, productFolder, "WebView2", profileName), localAppData);
        }

        /// <summary>捕获并清除会覆盖显式 CreateAsync 参数的进程级路径/启动参数。</summary>
        internal static WebViewEnvironmentOverrides CaptureAndClearEnvironmentOverrides(string applicationBaseDirectory)
        {
            lock (EnvironmentGate)
            {
                if (capturedOverrides != null)
                {
                    ClearPathOverrides();
                    return capturedOverrides;
                }

                var result = new WebViewEnvironmentOverrides
                {
                    BrowserExecutableFolderRaw = Environment.GetEnvironmentVariable("WEBVIEW2_BROWSER_EXECUTABLE_FOLDER"),
                    UserDataFolderRaw = Environment.GetEnvironmentVariable("WEBVIEW2_USER_DATA_FOLDER"),
                    AdditionalBrowserArgumentsRaw = Environment.GetEnvironmentVariable("WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS"),
                    ReleaseChannelPreference = Environment.GetEnvironmentVariable("WEBVIEW2_RELEASE_CHANNEL_PREFERENCE")
                };
                if (!string.IsNullOrWhiteSpace(result.BrowserExecutableFolderRaw))
                {
                    try
                    {
                        string runtime = NormalizeDirectory(result.BrowserExecutableFolderRaw, applicationBaseDirectory);
                        if (File.Exists(Path.Combine(runtime, "msedgewebview2.exe"))) result.BrowserExecutableFolder = runtime;
                        else result.RuntimeIssue = "WEBVIEW2_BROWSER_EXECUTABLE_FOLDER 指向的目录中没有 msedgewebview2.exe，已改用系统安装 Runtime";
                    }
                    catch (Exception ex)
                    {
                        result.RuntimeIssue = "WEBVIEW2_BROWSER_EXECUTABLE_FOLDER 路径无效，已改用系统安装 Runtime（" + ex.GetType().Name + "）";
                    }
                }

                capturedOverrides = result;
                ClearPathOverrides();
                return result;
            }
        }

        internal static WebViewEnvironmentOverrides CapturedEnvironmentOverrides
        {
            get { lock (EnvironmentGate) return capturedOverrides; }
        }

        internal static string BrowserExecutableFolder
        {
            get { lock (EnvironmentGate) return capturedOverrides == null ? null : capturedOverrides.BrowserExecutableFolder; }
        }

        internal static void ApplyRegistryRuntimeOverride(string path, string applicationBaseDirectory)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            string runtime = NormalizeDirectory(path, applicationBaseDirectory);
            if (!File.Exists(Path.Combine(runtime, "msedgewebview2.exe")))
                throw new InvalidOperationException("WebView2 组策略指定的 Runtime 目录无效，找不到 msedgewebview2.exe：" + runtime);
            lock (EnvironmentGate)
            {
                if (capturedOverrides == null) capturedOverrides = new WebViewEnvironmentOverrides();
                capturedOverrides.BrowserExecutableFolder = runtime;
            }
        }

        internal static string GetRegistryPolicyOverride(string setting)
        {
            if (string.IsNullOrWhiteSpace(setting)) return null;
            string[] appIds = GetRegistryPolicyAppIds(setting);
            var hives = new[] { RegistryHive.LocalMachine, RegistryHive.CurrentUser };
            var views = Environment.Is64BitOperatingSystem
                ? new[] { RegistryView.Registry64, RegistryView.Registry32 }
                : new[] { RegistryView.Registry32 };
            foreach (RegistryHive hive in hives)
                foreach (RegistryView view in views)
                    foreach (string appId in appIds)
                    {
                        try
                        {
                            using (var root = RegistryKey.OpenBaseKey(hive, view))
                            using (var key = root.OpenSubKey(@"SOFTWARE\Policies\Microsoft\Edge\WebView2\" + setting, false))
                            {
                                if (key == null) continue;
                                object raw = key.GetValue(appId, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                                string value = raw == null ? null : Convert.ToString(raw);
                                if (!string.IsNullOrWhiteSpace(value)) return value;
                            }
                        }
                        catch { }
                    }
            return null;
        }

        internal static string PrepareExplicitUserDataFolder(string path, string applicationBaseDirectory,
            IEnumerable<string> legacyDirectories, Action<string> diagnostic)
        {
            string target = NormalizeDirectory(path, applicationBaseDirectory);
            EnsureWritableProfile(target);
            if (legacyDirectories != null && IsDirectoryEmpty(target))
            {
                foreach (string legacy in legacyDirectories)
                {
                    if (string.IsNullOrWhiteSpace(legacy)) continue;
                    string source;
                    try { source = NormalizeDirectory(legacy, applicationBaseDirectory); }
                    catch { continue; }
                    if (!Directory.Exists(source) || string.Equals(source, target, StringComparison.OrdinalIgnoreCase)) continue;
                    int copied;
                    if (TryMigrateProfile(source, target, diagnostic, out copied))
                    {
                        if (diagnostic != null) diagnostic("已复制旧 WebView2 用户数据（" + copied + " 个文件）；旧目录保留：" + source);
                        break;
                    }
                }
            }
            if (diagnostic != null) diagnostic("WebView2 组策略指定的用户数据目录已校验为可写绝对路径：" + target);
            return target;
        }

        private static void EnsureWritableProfile(string target)
        {
            Directory.CreateDirectory(target);
            string probe = Path.Combine(target, ".pel-webview-write-" + Guid.NewGuid().ToString("N"));
            using (new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
            File.Delete(probe);
        }

        internal static bool RegistryAdditionalArgumentsOverrideUserDataFolder()
        {
            string value = GetRegistryPolicyOverride("AdditionalBrowserArguments");
            return !string.IsNullOrWhiteSpace(value) && value.IndexOf("--user-data-dir", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        internal static string DescribeAdditionalArguments(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return "未设置";
            string lower = value.ToLowerInvariant();
            return "已设置（长度=" + value.Length
                + "，含--user-data-dir=" + lower.Contains("--user-data-dir")
                + "，含remote-debugging=" + lower.Contains("--remote-debugging") + "）";
        }

        /// <summary>只读检查 WebView2 组策略中的路径/参数覆盖，便于解释环境变量以外的路径覆盖。</summary>
        internal static string DescribeRegistryOverrides()
        {
            var lines = new List<string>();
            var settings = new[] { "BrowserExecutableFolder", "UserDataFolder", "AdditionalBrowserArguments", "ReleaseChannelPreference" };
            var hives = new[] { RegistryHive.LocalMachine, RegistryHive.CurrentUser };
            var views = Environment.Is64BitOperatingSystem
                ? new[] { RegistryView.Registry64, RegistryView.Registry32 }
                : new[] { RegistryView.Registry32 };
            foreach (RegistryHive hive in hives)
                foreach (RegistryView view in views)
                    foreach (string setting in settings)
                        foreach (string appId in GetRegistryPolicyAppIds(setting))
                        {
                            try
                            {
                                using (var root = RegistryKey.OpenBaseKey(hive, view))
                                using (var key = root.OpenSubKey(@"SOFTWARE\Policies\Microsoft\Edge\WebView2\" + setting, false))
                                {
                                    if (key == null) continue;
                                    object raw = key.GetValue(appId, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                                    if (raw == null) continue;
                                    string value = Convert.ToString(raw);
                                    if (string.IsNullOrWhiteSpace(value)) continue;
                                    if (setting == "AdditionalBrowserArguments") value = DescribeAdditionalArguments(value);
                                    else value = value.Replace('\r', ' ').Replace('\n', ' ');
                                    lines.Add(hive + "/" + view + "/" + setting + "[" + appId + "]=" + value);
                                }
                            }
                            catch (SecurityException) { lines.Add(hive + "/" + view + "/" + setting + "[" + appId + "]=读取被拒绝"); }
                            catch { }
                        }
            return lines.Count == 0 ? "未发现 WebView2 组策略路径/参数覆盖" : string.Join("；", lines.ToArray());
        }

        // .NET Framework 查询 ProcessName 会枚举进程。只复用本进程名称，策略值仍实时读取。
        private static readonly Lazy<string> PolicyProcessName = new Lazy<string>(() =>
        {
            using (var process = System.Diagnostics.Process.GetCurrentProcess()) return process.ProcessName;
        });

        private static string[] GetRegistryPolicyAppIds(string setting)
        {
            // WebView2 resolves policy AppId by executable filename, then its compiled name,
            // and finally '*'. The wildcard is not supported for UserDataFolder policies.
            string processName = PolicyProcessName.Value;
            var appIds = new List<string> { processName + ".exe", processName };
            if (!string.Equals(setting, "UserDataFolder", StringComparison.OrdinalIgnoreCase)) appIds.Add("*");
            return appIds.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        }

        /// <summary>LocalAppData 优先；目录不可写时才降级到 Roaming / 当前用户 Temp。</summary>
        internal static string PrepareUserDataFolder(string profileName, IEnumerable<string> legacyDirectories, Action<string> diagnostic)
        {
            if (!IsSafeSegment(profileName)) throw new ArgumentException("WebView2 配置目录名无效", "profileName");
            // 同一个 UDF 只能被同一个登录会话共享（Microsoft WebView2 文档：user-data-folder）。
            // 提权会话与普通会话属于同一用户但完整性级别不同，共用一个 UDF 时低完整性一方连不上
            // 高完整性一方的浏览器进程，表现为 CreateAsync/EnsureCoreWebView2Async 抛 RPC 断开。
            // 因此提权会话使用独立后缀；普通会话保持原目录名，现有用户配置不受影响。
            WebViewAccount account = WebViewAccount.Current();
            string scopedName = profileName + account.ProfileScopeSuffix;
            if (!IsSafeSegment(scopedName)) scopedName = profileName;
            if (account.Elevated && diagnostic != null)
                diagnostic("提权会话使用独立 WebView2 配置目录（" + scopedName + "），避免与普通会话共用同一个 UDF");
            var candidates = new List<string>();
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            if (!string.IsNullOrWhiteSpace(local))
            {
                candidates.Add(Path.Combine(Distribution.UserDataRoot, "WebView2", scopedName));
                candidates.Add(Path.Combine(local, "PeacefulEcoLauncher", "WebView2", scopedName));
            }
            if (!string.IsNullOrWhiteSpace(roaming)) candidates.Add(Path.Combine(roaming, "PeacefulEcoLauncher", "WebView2", scopedName));
            candidates.Add(Path.Combine(Path.GetTempPath(), "PeacefulEcoLauncher", "WebView2", scopedName));

            var failures = new List<string>();
            var errors = new List<Exception>();
            foreach (string candidate in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                string target = null;
                // WebView2 文档明确建议不要把 UDF 放到网络盘（会变慢、崩溃或丢数据）；
                // 被文件夹重定向的 Roaming/漫游配置就会命中这一点，而浏览器进程起不来时
                // 宿主侧只能看到 RPC 断开。这里只接受本地固定卷，并把跳过的候选写进日志。
                if (!IsLocalFixedDirectory(candidate))
                {
                    failures.Add(candidate + "（不是本地固定卷，WebView2 不支持在网络上保存用户数据）");
                    if (diagnostic != null) diagnostic("跳过非本地固定卷的 WebView2 用户数据目录候选：" + candidate);
                    continue;
                }
                try
                {
                    target = NormalizeDirectory(candidate, AppDomain.CurrentDomain.BaseDirectory);
                    EnsureWritableProfile(target);

                    bool migrated = false;
                    if (legacyDirectories != null && IsDirectoryEmpty(target))
                    {
                        foreach (string legacy in legacyDirectories)
                        {
                            if (string.IsNullOrWhiteSpace(legacy)) continue;
                            string source;
                            try { source = NormalizeDirectory(legacy, AppDomain.CurrentDomain.BaseDirectory); }
                            catch (Exception ex) { failures.Add("旧目录路径无效(" + ex.GetType().Name + ")"); continue; }
                            if (!Directory.Exists(source) || string.Equals(source, target, StringComparison.OrdinalIgnoreCase)) continue;
                            int copied;
                            if (TryMigrateProfile(source, target, diagnostic, out copied))
                            {
                                migrated = true;
                                if (diagnostic != null) diagnostic("已复制旧 WebView2 用户数据（" + copied + " 个文件）；旧目录保留：" + source);
                                break;
                            }
                        }
                    }
                    if (diagnostic != null)
                        diagnostic("WebView2 用户数据目录已就绪：" + target + (migrated ? "（旧数据已迁移且未删除旧目录）" : ""));
                    return target;
                }
                catch (Exception ex)
                {
                    string failure = (target ?? candidate) + "（" + ex.GetType().Name
                        + "，HRESULT=0x" + ex.HResult.ToString("X8") + "）";
                    failures.Add(failure);
                    errors.Add(ex);
                    if (diagnostic != null) diagnostic("WebView2 用户数据目录候选失败：" + failure + Environment.NewLine + ex);
                }
            }
            throw new IOException("无法建立可写的 WebView2 用户数据目录。UDF 必须是本地固定卷上的可写目录"
                + "（WebView2 不支持在网络盘保存用户数据）。已尝试：" + string.Join("；", failures.ToArray()),
                errors.Count == 0 ? null : new AggregateException(errors));
        }

        private static bool TryMigrateProfile(string source, string target, Action<string> diagnostic, out int copiedFiles)
        {
            copiedFiles = 0;
            string parent = Path.GetDirectoryName(target);
            string staging = Path.Combine(parent, ".pel-webview-migrate-" + Guid.NewGuid().ToString("N"));
            try
            {
                if (!Directory.Exists(source) || !IsDirectoryEmpty(target)) return false;
                Directory.CreateDirectory(staging);
                CopyProfileTree(source, staging, ref copiedFiles);
                if (copiedFiles == 0) { TryDeleteOwnedDirectory(staging); return false; }
                if (!IsDirectoryEmpty(target)) { TryDeleteOwnedDirectory(staging); return false; }
                Directory.Delete(target, false); // target is the new, empty directory created by this method.
                Directory.Move(staging, target);
                return true;
            }
            catch (Exception error)
            {
                TryDeleteOwnedDirectory(staging);
                if (diagnostic != null)
                    diagnostic("WebView2 旧数据迁移失败；旧目录保留：" + source + "；目标=" + target
                        + "；HRESULT=0x" + error.HResult.ToString("X8") + Environment.NewLine + error);
                // The publish step may have removed the empty target before Directory.Move failed.
                // Never hand an unverified target back to the caller; failure here is not optional.
                try { EnsureWritableProfile(target); }
                catch (Exception recoveryError)
                {
                    throw new IOException("WebView2 旧数据迁移失败，且无法恢复可写的目标目录：" + target,
                        new AggregateException(error, recoveryError));
                }
                copiedFiles = 0;
                return false;
            }
        }

        private static void CopyProfileTree(string source, string target, ref int copiedFiles)
        {
            var sourceInfo = new DirectoryInfo(source);
            if ((sourceInfo.Attributes & FileAttributes.ReparsePoint) != 0) return;
            foreach (string file in Directory.GetFiles(source))
            {
                string name = Path.GetFileName(file);
                if (MigrationSkipFiles.Contains(name) || name.EndsWith(".lock", StringComparison.OrdinalIgnoreCase)) continue;
                string destination = Path.Combine(target, name);
                if (File.Exists(destination)) continue;
                File.Copy(file, destination, false);
                copiedFiles++;
            }
            foreach (string directory in Directory.GetDirectories(source))
            {
                string name = Path.GetFileName(directory);
                if (MigrationSkipDirectories.Contains(name)) continue;
                var info = new DirectoryInfo(directory);
                if ((info.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                string destination = Path.Combine(target, name);
                if (Directory.Exists(destination)) continue;
                Directory.CreateDirectory(destination);
                CopyProfileTree(directory, destination, ref copiedFiles);
            }
        }

        private static bool IsDirectoryEmpty(string path)
        {
            if (!Directory.Exists(path)) return true;
            using (var entries = Directory.EnumerateFileSystemEntries(path).GetEnumerator()) return !entries.MoveNext();
        }

        private static void TryDeleteOwnedDirectory(string path)
        {
            try { if (Directory.Exists(path)) Directory.Delete(path, true); } catch { }
        }

        private static void ClearPathOverrides()
        {
            // WebView2 gives these process variables priority over CreateAsync arguments.
            // Preserve the captured fixed runtime by passing it explicitly instead.
            Environment.SetEnvironmentVariable("WEBVIEW2_BROWSER_EXECUTABLE_FOLDER", null, EnvironmentVariableTarget.Process);
            Environment.SetEnvironmentVariable("WEBVIEW2_USER_DATA_FOLDER", null, EnvironmentVariableTarget.Process);
            Environment.SetEnvironmentVariable("WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS", null, EnvironmentVariableTarget.Process);
        }

        private static bool HasEmbeddedDrivePrefix(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            int first = FindDrivePrefix(path, 0);
            if (first < 0) return false;
            // Allow a single drive prefix in the standard Win32 device forms \\?\C:\ and \\.\C:\.
            bool devicePath = (path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\\.\", StringComparison.Ordinal))
                && first == 4;
            if (first != 0 && !devicePath) return true;
            return FindDrivePrefix(path, first + 3) >= 0;
        }

        private static int FindDrivePrefix(string path, int start)
        {
            for (int i = Math.Max(0, start); i + 2 < path.Length; i++)
                if (IsAsciiLetter(path[i]) && path[i + 1] == ':' && (path[i + 2] == '\\' || path[i + 2] == '/')) return i;
            return -1;
        }

        private static bool HasDriveRelativePrefix(string path)
        {
            return path != null && path.Length >= 2 && IsAsciiLetter(path[0]) && path[1] == ':'
                && (path.Length == 2 || (path[2] != '\\' && path[2] != '/'));
        }

        private static bool IsAsciiLetter(char c) { return (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z'); }

        private static bool IsSafeSegment(string value)
        {
            return !string.IsNullOrWhiteSpace(value) && value != "." && value != ".."
                && value.IndexOfAny(Path.GetInvalidFileNameChars()) < 0
                && value.IndexOf(Path.DirectorySeparatorChar) < 0
                && value.IndexOf(Path.AltDirectorySeparatorChar) < 0;
        }

        private static string TrimEndingSeparator(string path)
        {
            string root = Path.GetPathRoot(path);
            while (path.Length > (root == null ? 0 : root.Length)
                && (path[path.Length - 1] == Path.DirectorySeparatorChar || path[path.Length - 1] == Path.AltDirectorySeparatorChar))
                path = path.Substring(0, path.Length - 1);
            return path;
        }
    }
}
