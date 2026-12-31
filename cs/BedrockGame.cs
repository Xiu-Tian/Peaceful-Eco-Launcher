using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Pel
{
    /// <summary>
    /// Windows 打包版 Minecraft（GDK）的本机检测、部署与启动。
    /// 安装调用系统自带的 Deployment API（PackageManager.AddPackageAsync），
    /// 启动调用 ApplicationActivationManager（AUMID 激活）。
    /// 两步都在当前用户范围内完成：不需要管理员权限，也不需要开发者模式。
    /// </summary>
    internal static partial class BedrockGame
    {
        internal const string PackageName = "Microsoft.MinecraftUWP";
        internal const string GamingServicesName = "Microsoft.GamingServices";
        private const string Aumid = "Microsoft.MinecraftUWP_8wekyb3d8bbwe!Game";
        private const string GamingServicesStoreId = "9MWPM2CQNLHN";

        private static readonly object QueryGate = new object();
        private static volatile BedrockRegistration _registration;
        internal static string InstalledVersion => _registration?.Installed ?? "";
        internal static string InstalledFullName => _registration?.FullName ?? "";
        internal static string InstalledLocation => _registration?.Location ?? "";
        internal static string GamingServicesVersion => _registration?.Gaming ?? "";

        /// <summary>界面可复用 10 秒内的状态。安装决策只用本次查询返回的完整快照。</summary>
        internal static BedrockRegistration Query(bool force = false, bool requireGamingStatus = false,
            CancellationToken ct = default(CancellationToken), bool requireInstalled = false)
        {
            force = force || requireGamingStatus || requireInstalled;
            var state = _registration;
            if (!force && state?.IsFresh == true) return state;
            while (!Monitor.TryEnter(QueryGate, 100)) ct.ThrowIfCancellationRequested();
            try
            {
                ct.ThrowIfCancellationRequested();
                state = _registration;
                if (!force && state?.IsFresh == true) return state;
                try
                {
                    var result = RunPowerShell(QueryScript, 30000, null, null, ct);
                    ct.ThrowIfCancellationRequested();
                    state = BedrockRegistration.Parse(result.Output, result.ExitCode);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    ct.ThrowIfCancellationRequested();
                    if (requireInstalled) throw new IOException("Windows 已处理完请求，但无法确认结果：" + ex.Message, ex);
                    if (requireGamingStatus) throw new IOException("无法确认 Gaming Services 状态：" + ex.Message, ex);
                    try { Geode.Core.Log.Warn("查询已安装的基岩版失败：" + ex.Message); } catch { }
                    state = new BedrockRegistration();
                }
                _registration = state;
                if (requireInstalled && (state.Problem.Length != 0 || state.Installed.Length == 0))
                    throw new IOException("Windows 已处理完请求，但无法确认结果：" + (state.Problem.Length > 0
                        ? state.Problem : "Windows 未返回已安装的 Minecraft 基岩版版本，请刷新核对。"));
                if (requireGamingStatus) state.RequireGamingStatus();
                return state;
            }
            finally { Monitor.Exit(QueryGate); }
        }

        /// <summary>Deployment API 部署 .msixvc 安装包（首次安装和覆盖更新走同一条路）。</summary>
        internal static void InstallPackage(string packagePath, Action<InstallProgress> report, CancellationToken ct, string volumePath = null)
        {
            if (string.IsNullOrEmpty(packagePath) || !File.Exists(packagePath))
                throw new FileNotFoundException("基岩版安装包不存在：" + packagePath);
            var env = new Dictionary<string, string>
            {
                { "PEL_BEDROCK_PACKAGE", packagePath },
                { "PEL_BEDROCK_VOLUME", (volumePath ?? "").Trim() }
            };
            RunDeploymentScript(InstallScript, false, env, report, ct, DeploymentTimeoutMs);
        }

        /// <summary>通过 Windows 包管理器卸载当前用户安装的 Minecraft；不删除启动器下载缓存或用户目录。</summary>
        internal static void UninstallPackage()
        {
            Query(true);
            var fullName = InstalledFullName;
            if (string.IsNullOrWhiteSpace(fullName)) throw new InvalidOperationException("本机没有检测到已安装的 Minecraft 基岩版");
            if (FindLaunchedProcess(new HashSet<int>()) != 0) throw new InvalidOperationException("Minecraft 正在运行，请先退出游戏再卸载");
            var env = new Dictionary<string, string> { { "PEL_BEDROCK_PACKAGE_FULL_NAME", fullName } };
            var result = RunPowerShell(UninstallScript, 5 * 60 * 1000, env, null, CancellationToken.None);
            if (result.ExitCode != 0) throw new IOException("卸载 Minecraft 基岩版失败：" + (result.Output ?? "Windows 包管理器未提供错误详情").Trim());
            Query(true);
            if (!string.IsNullOrEmpty(InstalledVersion)) throw new IOException("Windows 卸载命令已结束，但仍检测到 Minecraft 基岩版已安装");
        }

        private static string DescribeDeploymentError(string raw)
        {
            var text = BedrockDeploymentDiagnostics.Clean(raw, 8192);
            if (text.StartsWith("VOLUME_OFFLINE", StringComparison.Ordinal)) return OfflineVolume;
            if (text.StartsWith("VOLUME_UNSUPPORTED", StringComparison.Ordinal)) return UnsupportedVolume;
            if (text.IndexOf("package volume not found", StringComparison.OrdinalIgnoreCase) >= 0)
                return "找不到你选择的基岩版安装位置：" + text + "。请在「安装位置」里重新选择。";
            // The task UI provides the short explanation and diagnosis action.
            // Preserve the outer code, nested HRESULT, ActivityId and manifest detail.
            if (BedrockDeploymentDiagnostics.IsInstallFailure(text)) return text;
            if (text.IndexOf("0x8007000D", StringComparison.OrdinalIgnoreCase) >= 0)
                return "Windows 无法识别安装数据：" + text;
            if (text.IndexOf("0x80073D06", StringComparison.OrdinalIgnoreCase) >= 0)
                return "系统里已安装了更新的版本，无法降级安装（0x80073D06）。";
            if (text.IndexOf("0x80073D02", StringComparison.OrdinalIgnoreCase) >= 0)
                return "Minecraft 正在运行或相关文件被占用，请先完全退出游戏再重试。（" + text + "）";
            if (text.IndexOf("0x80070005", StringComparison.OrdinalIgnoreCase) >= 0)
                return "Windows 不允许安装这个游戏包（0x80070005）。" + text;
            return text;
        }

        /// <summary>Gaming Services 是 GDK 包部署的前提；缺失时用 winget 从 Microsoft Store 安装。</summary>
        internal static void EnsureGamingServices(Action<InstallProgress> report, CancellationToken ct, bool confirmed,
            BedrockRegistration current, bool checkUpdates = false)
        {
            ct.ThrowIfCancellationRequested();
            report?.Invoke(new InstallProgress { Phase = "检查 Gaming Services" });
            current.RequireGamingStatus();
            if (current.Gaming.Length > 0)
            {
                if (checkUpdates && confirmed)
                    RefreshGamingServices(current, report, ct, () => Query(requireGamingStatus: true, ct: ct), () =>
                    {
                        var alias = WingetPath();
                        if (alias == null) throw new IOException("当前用户没有可用的 WinGet。");
                        return RunWingetInstaller(alias, "upgrade --id " + GamingServicesStoreId + " --exact --source msstore",
                            "Gaming Services", report, ct);
                    });
                else current.RequireHealthyGaming();
                return;
            }
            if (!confirmed) throw new InvalidOperationException("未检测到 Gaming Services，请重新开始安装并确认安装该组件。");
            var winget = WingetPath();
            if (winget == null)
                throw new IOException("缺少 Microsoft Gaming Services，且本机没有可用的 winget。请在 Microsoft Store 安装“Gaming Services”后重试。");

            report?.Invoke(new InstallProgress { Phase = "安装 Gaming Services · 等待 Microsoft Store" });
            int? code = RunWingetInstaller(winget, "install --id " + GamingServicesStoreId + " --source msstore",
                "Gaming Services", report, ct);
            ct.ThrowIfCancellationRequested();
            string status = code.HasValue ? "winget 退出码 0x" + code.Value.ToString("X8") : "winget 等待超时（15 分钟）";
            report?.Invoke(new InstallProgress { Phase = "验证 Gaming Services · " + status });
            // 商店可能已完成安装但 winget 返回非零；以当前用户的实际注册结果为准。
            current = Query(requireGamingStatus: true, ct: ct);
            if (code == 0 && current.Gaming.Length == 0)
            {
                report?.Invoke(new InstallProgress { Phase = "正在确认 Xbox 游戏服务是否装好" });
                if (ct.WaitHandle.WaitOne(3000)) ct.ThrowIfCancellationRequested();
                current = Query(requireGamingStatus: true, ct: ct);
            }
            ct.ThrowIfCancellationRequested();
            if (current.Gaming.Length == 0)
                throw new IOException("仍未检测到 Gaming Services（" + status + "）。请在 Microsoft Store 手动安装“Gaming Services”后重试，已下载的基岩版安装包会保留。");
            current.RequireHealthyGaming();
        }

        // An optional Store update must never reset, remove or forcibly reinstall
        // Gaming Services. A missing WinGet or "no applicable update" does not
        // invalidate a healthy package. Check the real registration afterwards.
        private static void RefreshGamingServices(BedrockRegistration before, Action<InstallProgress> report,
            CancellationToken ct, Func<BedrockRegistration> query, Func<int?> update)
        {
            ct.ThrowIfCancellationRequested();
            report?.Invoke(new InstallProgress { Phase = "检查 Gaming Services 更新 · Microsoft Store" });
            int? exit;
            try { exit = update(); }
            catch (IOException)
            {
                ct.ThrowIfCancellationRequested();
                before.RequireHealthyGaming();
                report?.Invoke(new InstallProgress { Phase = "WinGet 不可用，使用已注册的 Gaming Services" });
                return;
            }
            ct.ThrowIfCancellationRequested();
            if (!exit.HasValue) throw new TimeoutException("Gaming Services 更新超时。请确认商店更新结束后再安装游戏。");
            var after = query();
            ct.ThrowIfCancellationRequested();
            after.RequireHealthyGaming();
            string status = after.Gaming != before.Gaming ? "已检测到 Gaming Services " + after.Gaming
                : "Gaming Services 版本未变，使用已注册版本（WinGet 0x" + exit.Value.ToString("X8") + "）";
            report?.Invoke(new InstallProgress { Phase = status });
        }

        private static int? RunWingetInstaller(string winget, string arguments, string component,
            Action<InstallProgress> report, CancellationToken ct)
        {
            const int timeoutMs = 15 * 60 * 1000, intervalMs = 15000;
            ct.ThrowIfCancellationRequested();
            var psi = new ProcessStartInfo(winget,
                arguments + " --silent --disable-interactivity --accept-package-agreements --accept-source-agreements")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            using (var process = new Process { StartInfo = psi })
            {
                try { process.Start(); }
                catch (Exception ex) { throw new IOException("无法启动 winget，请手动安装 " + component + " 后重试：" + ex.Message, ex); }
                // 仅排空管道，不保存商店输出，也不无限等待子进程关闭继承的管道。
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
                var elapsed = Stopwatch.StartNew();
                Action stop = () => { try { if (!process.HasExited) process.Kill(); } catch { } };
                using (ct.Register(stop))
                {
                    while (true)
                    {
                        ct.ThrowIfCancellationRequested();
                        long remaining = timeoutMs - elapsed.ElapsedMilliseconds;
                        if (remaining <= 0) { stop(); return null; }
                        if (process.WaitForExit((int)Math.Min(intervalMs, remaining)))
                        {
                            ct.ThrowIfCancellationRequested();
                            return process.ExitCode;
                        }
                        ct.ThrowIfCancellationRequested();
                        if (elapsed.ElapsedMilliseconds < timeoutMs)
                            report?.Invoke(new InstallProgress { Phase = "安装 " + component + " · 已等待 " + (int)elapsed.Elapsed.TotalSeconds + " 秒" });
                    }
                }
            }
        }

        // Only use the current user's Windows app execution alias, never a
        // program from the game folder or a user-supplied PATH entry.
        private static string WingetPath()
        {
            try
            {
                var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                var candidate = Path.Combine(local, "Microsoft", "WindowsApps", "winget.exe");
                if (Path.IsPathRooted(local) && File.Exists(candidate)) return candidate;
            }
            catch { }
            return null;
        }

        [ComImport, Guid("2e941141-7f97-4756-ba1d-9decde894a3d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IApplicationActivationManager
        {
            [PreserveSig]
            int ActivateApplication([MarshalAs(UnmanagedType.LPWStr)] string appUserModelId, [MarshalAs(UnmanagedType.LPWStr)] string arguments, int options, out uint processId);
        }

        /// <summary>用 AAM 激活已安装的 Minecraft；返回游戏进程号。</summary>
        internal static uint Launch()
        {
            var before = new HashSet<int>();
            var existing = FindLaunchedProcess(before);
            if (existing != 0)
            {
                // 游戏已经在运行：AAM 只会把现有窗口切到前台，不会再开新进程。
                try { Geode.Core.Log.Info("[bedrock] 已有运行中的游戏实例 pid=" + existing); } catch { }
                try { ActivateApplicationOnSta(Aumid, out _); } catch { }
                return unchecked((uint)existing);
            }
            uint pid;
            int hr = ActivateApplicationOnSta(Aumid, out pid);
            if (hr != 0)
                throw new COMException("启动 Minecraft 基岩版失败（HRESULT 0x" + hr.ToString("X8") + "）", hr);
            return VerifyLaunchedProcess(pid, before);
        }

        private const string XboxFamily = "Microsoft.GamingApp_8wekyb3d8bbwe";
        private const string GameBarFamily = "Microsoft.XboxGamingOverlay_8wekyb3d8bbwe";

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int GetPackagesByPackageFamily(string family, ref uint count,
            IntPtr names, ref uint length, IntPtr buffer);

        private static bool HasPackage(string family)
        {
            // 只查询当前用户的注册数量，不启动 PowerShell，也不把旧版主机小帮手当作 Xbox 应用。
            uint count = 0, length = 0;
            int result = GetPackagesByPackageFamily(family, ref count, IntPtr.Zero, ref length, IntPtr.Zero);
            const int insufficientBuffer = 122;
            return (result == 0 || result == insufficientBuffer) && count > 0;
        }

        internal static string XboxLoginTarget()
        {
            if (HasPackage(XboxFamily)) return "xbox";
            return HasPackage(GameBarFamily) ? "gamebar" : "store";
        }

        // 主入口与开始菜单相同。备用入口只能由用户明确点击，避免再次激活收起已显示的游戏栏。
        private static string XboxLoginEntry(string target, bool fallback)
        {
            if (target == "gamebar") return fallback ? "ms-gamebar://launch/" : GameBarFamily + "!App";
            if (target == "xbox")
            {
                const string xboxApp = XboxFamily + "!Microsoft.Xbox.App";
                return fallback ? @"shell:AppsFolder\" + xboxApp : xboxApp;
            }
            throw new InvalidOperationException("未知的 Xbox 登录入口。");
        }

        internal static bool? OpenXboxLogin(string target, bool fallback)
        {
            string entry = XboxLoginEntry(target, fallback);
            if (!HasPackage(target == "gamebar" ? GameBarFamily : XboxFamily))
                throw new InvalidOperationException("未找到登录应用，请刷新账号或安装 Xbox 应用。");
            if (fallback)
            {
                Process.Start(new ProcessStartInfo(entry) { UseShellExecute = true })?.Dispose();
            }
            else
            {
                int hr = ActivateApplicationOnSta(entry, out uint pid);
                if (hr != 0) throw new COMException("无法打开 Xbox 登录入口（HRESULT 0x" + hr.ToString("X8") + "）", hr);
                if (pid == 0) throw new InvalidOperationException("Windows 未返回 Xbox 登录入口的进程。");
            }
            // GameBar.exe 常驻后台。激活成功不等于浮层已显示，更不代表账号已切换。
            return target == "gamebar" ? WaitForGameBar() : null;
        }

        private static bool? WaitForGameBar()
        {
            try
            {
                var visible = Type.GetType("Windows.Gaming.UI.GameBar, Windows.Gaming, ContentType=WindowsRuntime")
                    ?.GetProperty("Visible");
                if (visible == null) return null;
                // 在登录请求的工作线程上短暂等待，不阻塞窗口；不支持该 API 时只报告已请求。
                for (int i = 0; i < 15; ++i)
                {
                    if ((bool)visible.GetValue(null)) return true;
                    Thread.Sleep(100);
                }
                return (bool)visible.GetValue(null);
            }
            catch (Exception) { return null; }
        }

        /// <summary>从专用 STA 线程调用 Shell 的应用激活管理器，避免请求继承 WebView/API 工作线程的 MTA apartment。</summary>
        private static int ActivateApplicationOnSta(string appId, out uint processId)
        {
            int result = 0;
            uint activatedPid = 0;
            Exception failure = null;
            var thread = new Thread(() =>
            {
                object manager = null;
                try
                {
                    var type = Type.GetTypeFromCLSID(new Guid("45BA127D-10A8-46EA-8AB7-56EA9078943C"));
                    manager = Activator.CreateInstance(type);
                    result = ((IApplicationActivationManager)manager).ActivateApplication(appId, "", 0, out activatedPid);
                }
                catch (Exception ex) { failure = ex; }
                finally
                {
                    if (manager != null && Marshal.IsComObject(manager))
                        try { Marshal.FinalReleaseComObject(manager); } catch { }
                }
            });
            thread.IsBackground = true;
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join();
            processId = activatedPid;
            if (failure != null) throw new InvalidOperationException("无法通过 STA 线程请求启动应用：" + failure.Message, failure);
            return result;
        }

        private const string GameProcessName = "Minecraft.Windows";

        /// <summary>正在运行的 Minecraft.Windows 里，属于已安装包的那一个进程号；同时把本次扫描到的 id 记到 before。没有则返回 0。</summary>
        private static int FindLaunchedProcess(HashSet<int> before)
        {
            var expected = ExpectedPackageDirectory();
            int found = 0;
            try
            {
                foreach (var process in Process.GetProcessesByName(GameProcessName))
                {
                    int id = process.Id;
                    before.Add(id);
                    if (found != 0) continue;
                    string file = "";
                    try { file = process.MainModule != null ? process.MainModule.FileName ?? "" : ""; } catch { }
                    if (file.Length > 0 && file.StartsWith(expected, StringComparison.OrdinalIgnoreCase)) found = id;
                }
            }
            catch { }
            return found;
        }

        /// <summary>已安装的 Minecraft 包的目录前缀（含结尾反斜杠）。</summary>
        private static string ExpectedPackageDirectory()
        {
            // 包可能被用户挪到别的盘（包卷），以系统报告的实际安装目录为准。
            var location = InstalledLocation;
            if (string.IsNullOrEmpty(location)) { Query(true); location = InstalledLocation; }
            if (!string.IsNullOrEmpty(location)) return location.TrimEnd('\\') + "\\";
            var fullName = InstalledFullName;
            if (string.IsNullOrEmpty(fullName)) { Query(true); fullName = InstalledFullName; }
            return string.IsNullOrEmpty(fullName)
                ? "windowsapps\\microsoft.minecraftuwp_"
                : Path.Combine(WindowsAppsDirectory(), fullName) + "\\";
        }

        /// <summary>
        /// AAM 只是“发出激活请求”。这里确认真的出现了属于已安装包的 Minecraft.Windows 进程：
        /// 进程映像路径必须位于 WindowsApps\&lt;PackageFullName&gt;\ 目录下（读不到包全名时只核对 WindowsApps\microsoft.minecraftuwp_ 前缀）。
        /// </summary>
        private static uint VerifyLaunchedProcess(uint pid, HashSet<int> before)
        {
            var expected = ExpectedPackageDirectory();
            // 包被移动到别的包卷后，游戏进程的映像路径仍可能通过系统盘上的联接（Junction）路径报告出来，两种形式都认。
            var linkedFullName = InstalledFullName;
            if (string.IsNullOrEmpty(linkedFullName)) { Query(true); linkedFullName = InstalledFullName; }
            var linked = string.IsNullOrEmpty(linkedFullName) ? "" : Path.Combine(WindowsAppsDirectory(), linkedFullName) + "\\";
            var deadline = DateTime.UtcNow.AddSeconds(20);
            var seen = "未检测到 Minecraft.Windows 进程";
            while (DateTime.UtcNow < deadline)
            {
                try
                {
                    foreach (var process in Process.GetProcessesByName(GameProcessName))
                    {
                        int id = process.Id;
                        if (before.Contains(id)) continue; // 启动前就在运行的老进程不算
                        string file = "";
                        try { file = process.MainModule != null ? process.MainModule.FileName ?? "" : ""; } catch { }
                        if (file.Length == 0) { seen = "检测到进程 " + id + " 但读取不到程序路径"; continue; }
                        if (file.StartsWith(expected, StringComparison.OrdinalIgnoreCase) || (linked.Length > 0 && file.StartsWith(linked, StringComparison.OrdinalIgnoreCase)))
                        {
                            try { Geode.Core.Log.Info("[bedrock] 已确认游戏进程 pid=" + id + " path=" + file); } catch { }
                            return unchecked((uint)id);
                        }
                        seen = "进程 " + id + " 的路径不在已安装的包目录里：" + file;
                    }
                }
                catch (Exception ex) { seen = ex.Message; }
                Thread.Sleep(400);
            }
            throw new InvalidOperationException("Minecraft 基岩版已发出启动请求，但没能确认游戏以已安装的包运行（PID " + pid + "：" + seen + "）。");
        }

        private static string WindowsAppsDirectory()
        {
            var programFiles = Environment.GetEnvironmentVariable("ProgramW6432");
            if (string.IsNullOrEmpty(programFiles)) programFiles = Environment.GetEnvironmentVariable("ProgramFiles") ?? "";
            return Path.Combine(programFiles, "WindowsApps");
        }

        // ===== 安装位置：Windows 包卷（PackageVolume）=====

        internal sealed class VolumeInfo
        {
            public string Path = "";
            public bool IsDefault;
            public bool Offline;
            public string Problem = "";
        }

        private const string OfflineVolume = "Windows 暂时无法使用这个安装盘。请连接原来的磁盘，或更改安装位置。";
        private const string UnsupportedVolume = "Windows 报告该卷不支持安装此桌面游戏，请更改安装位置。";

        private static List<VolumeInfo> ParseVolumes(string output)
        {
            var list = new List<VolumeInfo>();
            string def = "";
            foreach (var raw in (output ?? "").Split('\n'))
            {
                var line = raw.Trim();
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                var state = line.Substring(0, eq);
                var path = line.Substring(eq + 1).Trim();
                if (state == "DEF") { def = path; continue; }
                if (path.Length == 0 || (state != "VOL" && state != "OFFLINE" && state != "UNSUPPORTED")) continue;
                var existing = list.Find(x => string.Equals(x.Path, path, StringComparison.OrdinalIgnoreCase));
                // A reconnected disk can share its drive letter with an old offline volume.
                if (existing != null)
                {
                    if (state == "VOL") { existing.Problem = ""; existing.Offline = false; }
                    else if (state == "UNSUPPORTED" && existing.Offline) { existing.Problem = UnsupportedVolume; existing.Offline = false; }
                    continue;
                }
                list.Add(new VolumeInfo { Path = path, Offline = state == "OFFLINE", Problem = state == "OFFLINE" ? OfflineVolume
                    : state == "UNSUPPORTED" ? UnsupportedVolume : "" });
            }
            foreach (var v in list) v.IsDefault = string.Equals(v.Path, def, StringComparison.OrdinalIgnoreCase);
            return list;
        }

        private static readonly object VolumeGate = new object();
        private static List<VolumeInfo> _volumes = new List<VolumeInfo>();
        private static DateTime _volumesAt = DateTime.MinValue;

        /// <summary>枚举本机已注册的 Windows 包卷（如 C:\Program Files\WindowsApps）。结果缓存 20 秒。</summary>
        internal static List<VolumeInfo> ListVolumes(bool force = false, CancellationToken ct = default(CancellationToken))
        {
            while (!Monitor.TryEnter(VolumeGate, 100)) ct.ThrowIfCancellationRequested();
            try
            {
                ct.ThrowIfCancellationRequested();
                if (!force && _volumesAt != DateTime.MinValue && (DateTime.UtcNow - _volumesAt).TotalSeconds < 20) return new List<VolumeInfo>(_volumes);
                var list = new List<VolumeInfo>();
                try
                {
                    var result = RunPowerShell(VolumeQueryScript, 30000, null, null, ct);
                    list = ParseVolumes(result.Output);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { try { Geode.Core.Log.Warn("枚举 Windows 包卷失败：" + ex.Message); } catch { } }
                _volumes = list;
                _volumesAt = DateTime.UtcNow;
                return new List<VolumeInfo>(list);
            }
            finally { Monitor.Exit(VolumeGate); }
        }

        internal static string DefaultVolumePath()
        {
            foreach (var v in ListVolumes()) if (v.IsDefault) return v.Path;
            return "";
        }

        /// <summary>
        /// 安装包所在盘对应的 Windows 包卷路径。
        /// InstallLocation 解析联接后可能指向包卷里的普通目录（如 D:\WindowsApps\Microsoft...），
        /// 也可能指向 XboxGames 这样的游戏内容布局（如 C:\XboxGames\Minecraft for Windows\Content），
        /// 所以按盘符去匹配已注册的包卷，而不是按目录名去比较。
        /// </summary>
        internal static string InstalledVolumePath()
        {
            var location = (InstalledLocation ?? "").Trim().TrimEnd('\\');
            if (location.Length == 0) return "";
            string root = "";
            try { root = Path.GetPathRoot(location) ?? ""; } catch { }
            if (root.Length == 0) return "";
            foreach (var v in ListVolumes())
            {
                string volumeRoot = "";
                try { volumeRoot = Path.GetPathRoot((v.Path ?? "").TrimEnd('\\')) ?? ""; } catch { }
                if (volumeRoot.Length > 0 && string.Equals(volumeRoot, root, StringComparison.OrdinalIgnoreCase)) return v.Path;
            }
            return root;
        }

        /// <summary>
        /// 让 storePath 成为一个 Windows 包卷。本来就是包卷时直接成功；
        /// 否则通过 UAC 提权运行一个 PowerShell 脚本调用 PackageManager.AddPackageVolumeAsync（这一步必须管理员）。
        /// </summary>
        internal static bool EnsureVolume(string storePath, out string error)
        {
            error = "";
            if (string.IsNullOrWhiteSpace(storePath)) { error = "安装位置为空"; return false; }
            storePath = storePath.Trim();
            var registered = ListVolumes(true).Find(v => string.Equals(v.Path, storePath, StringComparison.OrdinalIgnoreCase));
            if (registered != null) { error = registered.Problem; return error.Length == 0; }

            var parent = Path.GetDirectoryName(storePath.TrimEnd('\\'));
            try
            {
                if (string.IsNullOrEmpty(parent) || !Directory.Exists(parent)) { error = "找不到磁盘：" + storePath; return false; }
                if (!Directory.Exists(storePath)) Directory.CreateDirectory(storePath);
            }
            catch (Exception ex) { error = "无法创建文件夹 " + storePath + "：" + ex.Message; return false; }

            var scriptPath = Path.Combine(Path.GetTempPath(), "pel-bedrock-volume-" + Guid.NewGuid().ToString("N") + ".ps1");
            var resultPath = Path.ChangeExtension(scriptPath, ".txt");
            try
            {
                var script = VolumeCreateScript.Replace("@STORE@", storePath.Replace("'", "''")).Replace("@RESULT@", resultPath.Replace("'", "''"));
                File.WriteAllText(scriptPath, script, new UTF8Encoding(true));
                var args = "-NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"" + scriptPath + "\"";
                var outer = "$ErrorActionPreference='Stop'; try { $p = Start-Process -FilePath 'powershell.exe' -Verb RunAs -Wait -PassThru -ArgumentList '" + args.Replace("'", "''") + "'; Write-Output ('EXIT=' + $p.ExitCode) } catch { Write-Output ('CANCEL ' + $_.Exception.Message) }";
                var result = RunPowerShell(outer, 5 * 60 * 1000, null, null, CancellationToken.None);
                var output = (result.Output ?? "").Trim();
                var detail = "";
                try { if (File.Exists(resultPath)) detail = File.ReadAllText(resultPath, Encoding.UTF8).Trim(); } catch { }
                if (output.IndexOf("CANCEL", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    error = "需要管理员同意：把 " + storePath + " 设为安装位置时会弹出 UAC 提示，点「是」后才会生效。已取消或未获同意。";
                    return false;
                }
                registered = ListVolumes(true).Find(v => string.Equals(v.Path, storePath, StringComparison.OrdinalIgnoreCase));
                if (registered != null) { error = registered.Problem; return error.Length == 0; }
                if (detail.StartsWith("OK", StringComparison.OrdinalIgnoreCase)) return true;
                error = "Windows 无法在这个盘上设置应用安装位置：" + (detail.Length > 0 ? detail : (output.Length > 0 ? output : "系统没有返回结果"));
                return false;
            }
            catch (Exception ex) { error = "Windows 无法在这个盘上设置应用安装位置：" + ex.Message; return false; }
            finally
            {
                try { if (File.Exists(scriptPath)) File.Delete(scriptPath); } catch { }
                try { if (File.Exists(resultPath)) File.Delete(resultPath); } catch { }
            }
        }

        // Mount only an existing AppX volume. A reused drive letter is not proof
        // that the original physical volume is present. Recheck after UAC.
        private const string VolumeMountScript = @"
$ErrorActionPreference = 'Stop'
$env:PSModulePath = $PSHOME + '\Modules'
$letter = '@LETTER@:'
try {
  $disks = @(Get-CimInstance -ClassName Win32_Volume -Filter ('DriveType=3 AND DriveLetter=''' + $letter + ''''))
  if ($disks.Count -ne 1 -or !$disks[0].DeviceID) { exit 10 }
  $id = $disks[0].DeviceID.TrimEnd('\')
  $vols = @(Get-AppxVolume | Where-Object { $_.PackageStorePath -eq ($letter + '\WindowsApps') -and $_.Name.TrimEnd('\') -eq $id })
  if ($vols.Count -ne 1 -or $vols[0].IsSystemVolume) { exit 11 }
  if ($vols[0].IsOffline -ne $true) { exit 12 }
  Mount-AppxVolume -Volume $vols[0] -Confirm:$false -ErrorAction Stop
  $online = @(Get-AppxVolume -Online | Where-Object { $_.Name.TrimEnd('\') -eq $id -and $_.PackageStorePath -eq ($letter + '\WindowsApps') })
  if ($online.Count -ne 1) { exit 13 }
  exit 0
} catch {
  $e = $_.Exception.GetBaseException()
  if ($e.HResult -lt 0) { exit $e.HResult }
  exit 14
}";

        private static int _mountPending;
        internal static void MountOfflineVolume(string storePath)
        {
            if (Interlocked.Exchange(ref _mountPending, 1) != 0)
                throw new InvalidOperationException("正在修复另一个安装位置，请稍候。");
            try
            {
                if (string.IsNullOrEmpty(storePath) || storePath[0] < 'A' || storePath[0] > 'Z'
                    || !string.Equals(storePath, storePath[0] + @":\WindowsApps", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("只能修复本机固定磁盘上已有的 WindowsApps 安装位置。");
                var drive = new DriveInfo(storePath.Substring(0, 1));
                if (!drive.IsReady || drive.DriveType != DriveType.Fixed)
                    throw new InvalidOperationException("找不到原固定磁盘，请检查连接。");
                var volume = ListVolumes(true).Find(v => string.Equals(v.Path, storePath, StringComparison.OrdinalIgnoreCase));
                if (volume == null || !volume.Offline)
                    throw new InvalidOperationException("安装盘的状态可能已改变，请刷新列表后重试。");

                // The only parameter is one validated A-Z letter. Do not execute
                // an editable temp file or accept commands from the WebView.
                var script = VolumeMountScript.Replace("@LETTER@", storePath.Substring(0, 1));
                var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"),
                    "-NoProfile -NonInteractive -EncodedCommand " + Convert.ToBase64String(Encoding.Unicode.GetBytes(script)))
                {
                    UseShellExecute = true, Verb = "runas", WorkingDirectory = Environment.SystemDirectory,
                    WindowStyle = ProcessWindowStyle.Hidden
                };
                using (var process = Process.Start(psi))
                {
                    if (process == null) throw new InvalidOperationException("Windows 无法启动修复工具，请稍后重试。");
                    if (!process.WaitForExit(120000)) throw new TimeoutException("重新连接安装盘花的时间较长，Windows 可能还在处理。请稍后刷新列表。");
                    switch (process.ExitCode)
                    {
                        case 0: break;
                        case 10: throw new InvalidOperationException("磁盘已断开或盘符已变化，请重新连接原磁盘。");
                        case 11: throw new InvalidOperationException("这个盘可能不是原来的安装盘。为避免连错，已停止修复。请检查磁盘后刷新列表。");
                        case 12: throw new InvalidOperationException("安装盘的状态已改变，请刷新列表。");
                        case 13: throw new InvalidOperationException("暂时无法确认安装盘是否可用，请稍后刷新列表。");
                        default:
                            var code = process.ExitCode;
                            var reason = code == unchecked((int)0x80070005) ? "访问被拒绝，请检查管理员权限。" : "请检查原磁盘和 Windows 应用部署服务。";
                            throw new InvalidOperationException("Windows 无法重新连接安装盘（0x" + code.ToString("X8") + "）。" + reason);
                    }
                }
            }
            catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                throw new InvalidOperationException("已取消管理员授权，没有重新连接安装盘。");
            }
            finally { Interlocked.Exchange(ref _mountPending, 0); }
        }

        /// <summary>把已安装的 Minecraft 包移动到另一个包卷（MovePackageToVolumeAsync，不需要管理员）。</summary>
        internal static void MovePackageToVolume(string volumePath, Action<InstallProgress> report, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(volumePath)) throw new ArgumentException("缺少目标安装位置");
            var env = new Dictionary<string, string> { { "PEL_BEDROCK_VOLUME", volumePath.Trim() } };
            RunDeploymentScript(MoveScript, true, env, report, ct, DeploymentTimeoutMs);
        }

        // Missing properties on older systems are unknown, not an explicit refusal.
        private const string VolumeStatusScript = @"
function Get-VolumeState($volume) {
  try { if ($volume.IsOffline -eq $true) { return 'OFFLINE' } } catch { }
  try { if ($volume.IsAppxInstallSupported -eq $false) { return 'UNSUPPORTED' } } catch { }
  try { if ($volume.IsFullTrustPackageSupported -eq $false) { return 'UNSUPPORTED' } } catch { }
  return 'VOL'
}
";

        private const string VolumeQueryScript = VolumeStatusScript + @"
$ErrorActionPreference = 'SilentlyContinue'
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
Add-Type -AssemblyName System.Runtime.WindowsRuntime
$null = [Windows.Management.Deployment.PackageManager, Windows.Management.Deployment, ContentType=WindowsRuntime]
$null = [Windows.Management.Deployment.PackageVolume, Windows.Management.Deployment, ContentType=WindowsRuntime]
$def = ''
try { $pm = New-Object Windows.Management.Deployment.PackageManager; $def = [string]$pm.GetDefaultPackageVolume().PackageStorePath } catch { }
Write-Output ('DEF=' + $def)
try { foreach ($v in $pm.FindPackageVolumes()) { Write-Output ((Get-VolumeState $v) + '=' + [string]$v.PackageStorePath) } } catch { }
";

        // 由 UAC 提权后的 PowerShell 以 -File 运行，结果写进 @RESULT@ 文本文件。
        private const string VolumeCreateScript = @"
$ErrorActionPreference = 'Stop'
$StorePath = '@STORE@'
$ResultPath = '@RESULT@'
function Write-Result([string]$s) { try { Set-Content -LiteralPath $ResultPath -Value $s -Encoding UTF8 } catch { } }
try {
  Add-Type -AssemblyName System.Runtime.WindowsRuntime
  $null = [Windows.Management.Deployment.PackageManager, Windows.Management.Deployment, ContentType=WindowsRuntime]
  $null = [Windows.Management.Deployment.PackageVolume, Windows.Management.Deployment, ContentType=WindowsRuntime]
  $pm = New-Object Windows.Management.Deployment.PackageManager
  $op = $pm.AddPackageVolumeAsync($StorePath)
  $asTask = [System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object { $_.Name -eq 'AsTask' -and $_.IsGenericMethod -and $_.GetParameters().Count -eq 1 -and $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperation`1' } | Select-Object -First 1
  if (-not $asTask) { Write-Result 'ERR 0x80131500 AsTask helper not found'; exit 4 }
  $task = $asTask.MakeGenericMethod([Windows.Management.Deployment.PackageVolume]).Invoke($null, @($op))
  $null = $task.Wait(-1)
  $v = $task.Result
  Write-Result ('OK ' + [string]$v.PackageStorePath)
  exit 0
}
catch {
  $e = $_.Exception
  while ($e.InnerException -and ($e -is [System.AggregateException] -or $e.GetType().Name -eq 'TargetInvocationException' -or $e.GetType().Name -eq 'MethodInvocationException')) { $e = $e.InnerException }
  $code = ''
  try { $code = ('0x{0:X8}' -f $e.HResult) } catch { }
  $msg = ''
  try { $msg = [string]$e.Message } catch { }
  Write-Result ('ERR ' + $code + ' ' + ($msg -replace '[\r\n]+', ' '))
  exit 1
}
";

        private sealed class ScriptResult
        {
            public int ExitCode;
            public string Output = "";
        }

        /// <summary>用 EncodedCommand 执行一段 PowerShell（脚本只含 ASCII，中文提示都在 C# 里拼）。</summary>
        private static ScriptResult RunPowerShell(string script, int timeoutMs, Dictionary<string, string> env, DeploymentMonitor deployment, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
            var powershell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
            var psi = new ProcessStartInfo(powershell, "-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand " + encoded)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            if (env != null) foreach (var pair in env) psi.EnvironmentVariables[pair.Key] = pair.Value;
            var output = new StringBuilder();
            using (var process = new Process { StartInfo = psi })
            {
                var stdoutDone = new TaskCompletionSource<bool>();
                var stderrDone = new TaskCompletionSource<bool>();
                process.OutputDataReceived += (sender, e) =>
                {
                    if (e.Data == null) { stdoutDone.TrySetResult(true); return; }
                    lock (output) output.AppendLine(e.Data);
                    deployment?.ReadLine(e.Data);
                };
                process.ErrorDataReceived += (sender, e) =>
                {
                    if (e.Data == null) { stderrDone.TrySetResult(true); return; }
                    lock (output) output.AppendLine(e.Data);
                };
                process.Start();
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
                if (deployment != null)
                {
                    // Signal WinRT first. Killing PowerShell alone does not cancel AppX.
                    deployment.WaitForExit(process, timeoutMs, ct);
                    ct = CancellationToken.None; // Drain the terminal reply even on late cancellation.
                }
                else
                {
                    using (ct.Register(() => { try { if (!process.HasExited) process.Kill(); } catch { } }))
                    {
                        if (!process.WaitForExit(timeoutMs))
                        {
                            try { process.Kill(); } catch { }
                            ct.ThrowIfCancellationRequested();
                            throw new TimeoutException("PowerShell 脚本执行超时");
                        }
                    }
                    ct.ThrowIfCancellationRequested();
                }
                if (!Task.WaitAll(new Task[] { stdoutDone.Task, stderrDone.Task }, 3000, ct))
                    throw new TimeoutException("PowerShell 已退出，但输出未完整返回");
                lock (output) return new ScriptResult { ExitCode = process.ExitCode, Output = output.ToString() };
            }
        }

        private const string QueryScript = @"
$ErrorActionPreference = 'SilentlyContinue'
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
$mc = $null
$mcState = 'unknown'
try {
  $mc = Get-AppxPackage -Name Microsoft.MinecraftUWP -PackageTypeFilter Main -ErrorAction Stop |
    Sort-Object { [version]$_.Version } -Descending | Select-Object -First 1
  if (!$mc) { $mcState = 'missing' }
  elseif ($mc.PackageFamilyName -eq 'Microsoft.MinecraftUWP_8wekyb3d8bbwe' -and
          $mc.Status -eq 'Ok' -and !$mc.IsPartiallyStaged) { $mcState = 'ok' }
  else { $mcState = 'unhealthy' }
} catch { $mc = $null }
$gsOk = $false
try {
  $gs = Get-AppxPackage -Name Microsoft.GamingServices -ErrorAction Stop |
    Sort-Object { [version]$_.Version } -Descending | Select-Object -First 1
  $gsOk = $true
} catch [System.UnauthorizedAccessException] {
  Write-Output 'GS_ACCESS_DENIED'
  $gs = $null
} catch { $gs = $null }
$mv = ''
$gv = ''
$mf = ''
$il = ''
# 包被移到别的包卷后，InstallLocation 会变成指向真实位置（如 D:\WindowsApps\...）的联接（Junction），
# 这里解析到真实目录，界面和「使用中」的判断才不会再显示原来的系统盘路径。
if ($mc) { $mv = $mc.Version.ToString(); $mf = [string]$mc.PackageFullName; $il = [string]$mc.InstallLocation; if ($il) { try { $jt = (Get-Item -LiteralPath $il).Target; if ($jt) { $il = ([string](@($jt)[0])).TrimEnd('\') } } catch { } } }
if ($gs) {
  $gv = $gs.Version.ToString()
  if ($gs.PackageFamilyName -ne 'Microsoft.GamingServices_8wekyb3d8bbwe' -or $gs.Status -ne 'Ok' -or $gs.IsPartiallyStaged) {
    Write-Output 'GS_UNHEALTHY'
  }
}
Write-Output ('MC=' + $mv)
Write-Output ('MCS=' + $mcState)
if ($gsOk) { Write-Output ('GS=' + $gv) }
Write-Output ('MF=' + $mf)
Write-Output ('IL=' + $il)
";

        private const string UninstallScript = @"
$ErrorActionPreference = 'Stop'
try {
  $pkg = Get-AppxPackage -PackageTypeFilter Main | Where-Object { $_.PackageFullName -eq $env:PEL_BEDROCK_PACKAGE_FULL_NAME } | Select-Object -First 1
  if (-not $pkg) { throw 'Installed Minecraft package was not found' }
  Remove-AppxPackage -Package $pkg.PackageFullName -ErrorAction Stop
  exit 0
} catch {
  [Console]::Error.WriteLine($_.Exception.Message)
  exit 1
}
";
    }
}
