using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace Pel
{
    internal sealed class MainForm : Form
    {
        private readonly Dictionary<string, string> gameCrashLogs = new Dictionary<string, string>();

        private readonly Dictionary<string, FeedbackDependencyContext> crashDependencies = new Dictionary<string, FeedbackDependencyContext>();
        private readonly Dictionary<string, string> pendingGameCrashes = new Dictionary<string, string>();

        private void ShowGameCrashPanel(string summary, string report, string logPath, FeedbackDependencyContext context)
        {
            if (IsDisposed || _exitCleanupStarted) return;
            if (gameCrashLogs.Count >= 20)
            {
                string oldest = gameCrashLogs.Keys.First();
                gameCrashLogs.Remove(oldest);
                crashDependencies.Remove(oldest);
                pendingGameCrashes.Remove(oldest);
            }
            string id = Guid.NewGuid().ToString("N");
            gameCrashLogs[id] = logPath;
            crashDependencies[id] = context;
            pendingGameCrashes[id] = Json.Stringify(new { gameCrash = new {
                id, summary, report, missing = context.Missing.Keys.ToArray(), recommendFabricApi = context.RecommendFabricApi
            } });
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            if (_revealed && !Visible) Show();
            PostGameCrash(pendingGameCrashes[id]);
        }

        private void PostGameCrash(string message)
        {
            try
            {
                if (webView21?.CoreWebView2 != null && IsLauncherDocument(webView21.Source?.AbsoluteUri))
                    webView21.CoreWebView2.PostWebMessageAsJson(message);
            }
            catch (Exception ex) { Geode.Core.Log.Warn("游戏报错等待页面重新就绪：" + ex.GetType().Name); }
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr ShellExecuteW(IntPtr hwnd, string operation, string file, string parameters, string directory, int showCmd);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SystemParametersInfo(uint uiAction, uint uiParam, out int pvParam, uint fWinIni);

        [DllImport("user32.dll")]
        private static extern bool ReleaseCapture();

        [DllImport("user32.dll")]
        private static extern bool IsZoomed(IntPtr window);

        [DllImport("user32.dll")]
        private static extern int GetWindowLongW(IntPtr window, int index);

        [DllImport("user32.dll")]
        private static extern int SetWindowLongW(IntPtr window, int index, int value);

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern int SetWindowRgn(IntPtr hWnd, IntPtr hRgn, bool bRedraw);

        [DllImport("gdi32.dll")]
        private static extern bool DeleteObject(IntPtr handle);

        [DllImport("dwmapi.dll", PreserveSig = true)]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

        private const int WM_NCCALCSIZE = 0x0083;
        private const int WM_NCPAINT = 0x0085;
        private const int WM_NCACTIVATE = 0x0086;
        private const int WM_NCUAHDRAWCAPTION = 0x00AE;
        private const int WM_NCUAHDRAWFRAME = 0x00AF;
        private const int WM_NCLBUTTONDOWN = 0xA1;
        private const int WM_SYSCOMMAND = 0x0112;
        private const int SC_MINIMIZE = 0xF020;
        private const int SC_MAXIMIZE = 0xF030;
        private const int SC_RESTORE = 0xF120;
        private const int WM_SIZE = 0x0005;
        private const int WM_WINDOWPOSCHANGING = 0x0046;
        private const int WM_WINDOWPOSCHANGED = 0x0047;
        private const int WM_SIZING = 0x0214;
        private const int WM_ENTERSIZEMOVE = 0x0231;
        private const int WM_EXITSIZEMOVE = 0x0232;
        private const int GWL_STYLE = -16;
        private const int WS_MAXIMIZE = 0x01000000;
        private const int WS_CAPTION = 0x00C00000;
        private const int WS_SYSMENU = 0x00080000;
        private const int WS_THICKFRAME = 0x00040000;
        private const int WS_MINIMIZEBOX = 0x00020000;
        private const int WS_MAXIMIZEBOX = 0x00010000;
        private const int CS_DBLCLKS = 0x0008;
        private const int DWMWA_TRANSITIONS_FORCEDISABLED = 3;
        private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
        private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
        private const int DWMWCP_DONOTROUND = 1;
        private const int DWMWCP_ROUND = 2;
        private const int DWMWA_BORDER_COLOR = 34;
        private const int DWMWA_COLOR_NONE = unchecked((int)0xFFFFFFFE);
        private const int CornerRadius = 13; // CSS px @ 100% 缩放
        private const int SystemCornerRadius = 8; // DWMWCP_ROUND, in DIPs

        // HT 命中码：让系统自己去跑拖动 / 缩放循环
        private static readonly Dictionary<string, int> HitTest = new Dictionary<string, int>
        {
            { "caption", 2 },      // HTCAPTION
            { "left", 10 },        // HTLEFT
            { "right", 11 },       // HTRIGHT
            { "top", 12 },         // HTTOP
            { "topleft", 13 },     // HTTOPLEFT
            { "topright", 14 },    // HTTOPRIGHT
            { "bottom", 15 },      // HTBOTTOM
            { "bottomleft", 16 },  // HTBOTTOMLEFT
            { "bottomright", 17 }, // HTBOTTOMRIGHT
        };

        private WebView2 webView21;
        private sealed class WebViewEnvironmentWatch
        {
            public CoreWebView2Environment Environment;
            public EventHandler<CoreWebView2BrowserProcessExitedEventArgs> BrowserExited;
            public EventHandler<object> ProcessInfosChanged;
            public string Profile;
            public string RuntimeVersion;
            public string RuntimePathHint;
            public readonly object ProcessGate = new object();
            public readonly Dictionary<int, string> Processes = new Dictionary<int, string>();
        }
        private readonly object _webViewEnvironmentGate = new object();
        private readonly List<WebViewEnvironmentWatch> _webViewEnvironmentWatches = new List<WebViewEnvironmentWatch>();
        private int _webViewInitializationStarted;
        private int _webViewControlSerial;
        private int _webViewEnvironmentSerial;
        private WebViewAccount _webViewAccount;
        private string _webViewStartupStage = "尚未开始";
        private string _webViewRuntimeVersion = "尚未探测";
        private string _webViewRuntimePath = "尚未定位";
        private string _webViewProfile;
        private bool _webViewDiagnosticNoGpu = HasWebViewNoGpuDiagnosticArgument();
        private BrowserHost _externalBrowser;
        private readonly WindowPlate _plate = new WindowPlate(CornerRadius, 18);
        private string _webDir;
        private bool _revealed;
        private bool _systemMoveLoop;
        private bool _processingWindowPosition;
        private bool _webViewMinimized;
        private bool _interactiveResizeActive;
        private bool _resizeRegionSuspended;
        private bool _systemCorners;
        private int WindowCornerRadius => _systemCorners ? SystemCornerRadius : CornerRadius;
        private ResizePress _resizePress;
        private FormWindowState? _publishedWindowState;
        private string _themeStyle = "classic";
        private bool _darkThemeEnabled;
        private bool _desktopGlassRequested;
        private bool _desktopGlass;
        private bool _desktopGlassPending;
        private int _crystalTransparency = 78;
        private System.Windows.Forms.Timer _revealTimer;
        private System.Windows.Forms.Timer _backgroundMemoryTimer;
        private string _lastDroppedModpackPath;
        private long _lastDroppedModpackAt;

        // Keep the normal Windows frame styles for taskbar commands, snapping
        // and DWM's minimize/maximize transitions. PEL still draws the frame.
        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams parameters = base.CreateParams;
                parameters.Style |= WS_CAPTION | WS_SYSMENU | WS_THICKFRAME | WS_MINIMIZEBOX | WS_MAXIMIZEBOX;
                parameters.ClassStyle |= CS_DBLCLKS;
                return parameters;
            }
        }

        public WebView2 Browser { get { return webView21; } }
        public event Action Ready;

        private static string ThemePreferenceFile
        {
            get { return string.IsNullOrEmpty(Store.AppDir) ? null : Path.Combine(Store.AppDir, "theme.txt"); }
        }

        private static bool IsThemeStyle(string style)
        {
            return style == "classic" || style == "liquid" || style == "crystal";
        }

        internal static string SavedThemeChoice()
        {
            try
            {
                string file = ThemePreferenceFile;
                if (string.IsNullOrEmpty(file) || !File.Exists(file)) return null;
                string[] parts = File.ReadAllText(file).Trim().ToLowerInvariant().Split('|');
                if (parts.Length > 2 || (parts[0] != "light" && parts[0] != "dark")) return null;
                // Legacy preferences stored just the mode, before the classic pair was added.
                string style = parts.Length == 1 ? "liquid" : parts[1];
                if (!IsThemeStyle(style)) return null;
                // Crystal is a single theme, including earlier dark|crystal saves.
                return style == "crystal" ? style : style + "-" + parts[0];
            }
            catch { return null; }
        }

        internal static bool SavedDarkTheme()
        {
            return (SavedThemeChoice() ?? "").EndsWith("-dark", StringComparison.Ordinal);
        }

        internal static bool ReduceMotion()
        {
            return SystemInformation.HighContrast ||
                (SystemParametersInfo(0x1042 /* SPI_GETCLIENTAREAANIMATION */, 0, out int enabled, 0) && enabled == 0);
        }

        // WebView localStorage is unavailable until after the native splash.
        private static bool IsLanguage(string code) => code == "zh-CN" || code == "zh-TW" || code == "en-US";

        internal static string SavedLanguage()
        {
            try
            {
                string file = Path.Combine(Store.AppDir, "language.txt");
                if (!File.Exists(file)) return null;
                string code = File.ReadAllText(file).Trim();
                return IsLanguage(code) ? code : null;
            }
            catch { return null; }
        }

        private static void SaveLanguage(string code)
        {
            if (!IsLanguage(code)) throw new ArgumentException("未知的界面语言");
            if (code != SavedLanguage())
                File.WriteAllText(Path.Combine(Store.AppDir, "language.txt"), code);
        }

        private static bool IsWindows11OrLater()
        {
            try
            {
                Version os = Environment.OSVersion.Version;
                return os.Major > 10 || (os.Major == 10 && os.Build >= 22000);
            }
            catch { return false; }
        }

        private void ApplySystemWindowFrame()
        {
            if (!IsHandleCreated || !IsWindows11OrLater()) return;
            int borderColor = DWMWA_COLOR_NONE;
            // A custom HRGN opts the entire HWND out of Win11's antialiased
            // corners. Give DWM both the client and the backdrop, on every theme.
            int corners = _interactiveResizeActive ? DWMWCP_DONOTROUND : DWMWCP_ROUND;
            bool systemCorners = false;
            try
            {
                systemCorners = !SystemInformation.TerminalServerSession &&
                    DwmSetWindowAttribute(Handle, DWMWA_WINDOW_CORNER_PREFERENCE, ref corners, sizeof(int)) == 0;
                DwmSetWindowAttribute(Handle, DWMWA_BORDER_COLOR, ref borderColor, sizeof(int));
            }
            catch { }
            SetSystemCorners(systemCorners);
        }

        private void SetSystemCorners(bool systemCorners)
        {
            if (_systemCorners == systemCorners) return;
            _systemCorners = systemCorners;
            if (systemCorners) SetWindowRgn(Handle, IntPtr.Zero, true);
            else ApplyRoundedCorners();
            SyncPlate();
            PublishWindowState(force: true);
        }

        private void SetGlassTransitions(bool desktop)
        {
            // Win11 drops the accent blur while animating the saved window
            // surface. Keep the live HWND for Crystal and restore the OS
            // default when the page switches themes or falls back to solid.
            if (!IsHandleCreated || !IsWindows11OrLater()) return;
            int disabled = desktop ? 1 : 0;
            try { DwmSetWindowAttribute(Handle, DWMWA_TRANSITIONS_FORCEDISABLED, ref disabled, sizeof(int)); }
            catch { }
        }

        private Color OpaqueThemeColor()
        {
            // Match the web canvas during startup and when DWM is unavailable.
            // Do not make text and controls translucent along with the backdrop.
            if (_themeStyle == "liquid" || _themeStyle == "crystal")
                return _darkThemeEnabled ? Color.FromArgb(15, 28, 29) : Color.FromArgb(225, 238, 236);
            return _darkThemeEnabled ? Color.FromArgb(20, 35, 34) : Color.FromArgb(247, 251, 248);
        }

        private void SetCrystalTransparency(Dictionary<string, object> body)
        {
            long percent = Json.Long(Json.Pick(body, "transparency"));
            if (percent >= 20 && percent <= 100) _crystalTransparency = (int)percent;
        }

        // Only the subpixel fragments cut off by the Win10 region. Match the
        // outermost CSS pixel, not the opaque fallback behind the WebView.
        private Color CornerFringeColor()
        {
            if (_desktopGlass)
            {
                // White #6e rim over the Crystal wash. At 100% only the rim remains.
                int wash = (int)Math.Round((255 - 0x6e) * (100 - _crystalTransparency) / 100.0);
                return Color.FromArgb(0x6e + wash, Color.White);
            }
            if (_themeStyle == "crystal")
                return _desktopGlassRequested ? Color.FromArgb(246, 248, 251) : Color.FromArgb(230, 235, 243);
            if (_themeStyle == "liquid" && _darkThemeEnabled && !SystemInformation.HighContrast)
                return Color.FromArgb(26, 42, 43); // #ade7e512 over #0f1c1d
            return OpaqueThemeColor();
        }

        private void ApplyWindowTheme(string style, bool desktop, bool notify = false)
        {
            _themeStyle = style;
            if (style == "crystal") _darkThemeEnabled = false;
            // A saved style alone must never turn on the desktop backdrop. The
            // page explicitly opts in after checking the background preference.
            _desktopGlassRequested = style == "crystal" && desktop;
            if (IsHandleCreated && IsWindows11OrLater())
            {
                int immersiveDark = _darkThemeEnabled ? 1 : 0;
                try { DwmSetWindowAttribute(Handle, DWMWA_USE_IMMERSIVE_DARK_MODE, ref immersiveDark, sizeof(int)); }
                catch { }
            }
            UpdateDesktopGlass(notify);
        }

        private void UpdateDesktopGlass(bool notify)
        {
            // The reveal animation temporarily uses a layered HWND. Wait for it
            // to finish before applying the compositor backdrop to the final HWND.
            bool previous = _desktopGlass;
            bool pending = _desktopGlassPending;
            _desktopGlassPending = _desktopGlassRequested && Opacity < 1;
            bool hasWeb = webView21 != null && !webView21.IsDisposed;
            bool backdrop = _desktopGlassRequested && !_desktopGlassPending && IsHandleCreated &&
                !_webViewDiagnosticNoGpu && hasWeb && DesktopBackdrop.TryEnable(Handle, useWindowRegion: !_systemCorners);
            bool transparent = false;
            try
            {
                if (backdrop)
                {
                    webView21.DefaultBackgroundColor = Color.Transparent;
                    transparent = webView21.DefaultBackgroundColor.A == 0;
                }
            }
            catch { }
            if (!transparent)
            {
                if (IsHandleCreated && (previous || backdrop || IsWindows11OrLater())) DesktopBackdrop.Disable(Handle);
                try { if (hasWeb) webView21.DefaultBackgroundColor = OpaqueThemeColor(); }
                catch { }
            }
            _desktopGlass = transparent;
            if (transparent || previous) SetGlassTransitions(transparent);
            // Windows 11 can restore its own frame as the backdrop changes,
            // including after reveal, HWND recreation or a compositor restart.
            ApplySystemWindowFrame();
            // GDI black leaves zero RGB/alpha in the client, including
            // the WebView's inherited WinForms background. Never fade the HWND.
            BackColor = transparent ? Color.Black : OpaqueThemeColor();
            SyncPlate();
            Invalidate(true);
            // A pending startup request needs a final answer even when the
            // compositor declines (false -> false), not only on state changes.
            if (notify && !_desktopGlassPending && (pending || previous != _desktopGlass))
                Reply(new Dictionary<string, object> { { "desktopGlass", _desktopGlass } });
        }

        private void RefreshDesktopGlass()
        {
            if (!_desktopGlassRequested || !IsHandleCreated || _exitCleanupStarted) return;
            UpdateDesktopGlass(true);
        }

        private WebView2 CreateWebViewControl()
        {
            var web = new WebView2
            {
                // 每次都新建控件：失败重试绝不能复用已经 Dispose 过的 WebView2 控件，
                // 否则 CoreWebView2 的 COM 对象已失效，后续调用只会拿到 RPC 断开。
                Name = "webView21#" + Interlocked.Increment(ref _webViewControlSerial),
                DefaultBackgroundColor = OpaqueThemeColor(),
                Dock = DockStyle.Fill,
                AllowExternalDrop = true,
            };
            web.DragEnter += OnModpackDragEnter;
            web.DragLeave += OnModpackDragLeave;
            web.DragDrop += OnModpackDragDrop;
            Controls.Add(web);
            return web;
        }

        private void ReplaceWebViewControl()
        {
            var previous = webView21;
            if (previous != null)
            {
                try { Controls.Remove(previous); } catch { }
                try { previous.Dispose(); } catch { }
            }
            webView21 = CreateWebViewControl();
        }

        private static bool HasWebViewNoGpuDiagnosticArgument()
        {
            string[] args = Environment.GetCommandLineArgs();
            for (int i = 1; i < args.Length; i++)
                if (string.Equals(args[i], "--pel-diagnostic-no-gpu", StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        private CoreWebView2EnvironmentOptions CreateWebViewEnvironmentOptions()
        {
            // Keep WebView2's default GPU compositor in every supported Windows
            // version. Forcing software compositing caused the page surface to
            // disappear after resize/minimize on Windows 11.
            return WebViewStartupPolicy.Options(_webViewDiagnosticNoGpu);
        }

        private static string RegisteredWebViewRuntimeFolder(string runtimeVersion)
        {
            const string runtimeId = "{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}";
            var hives = new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine };
            var views = Environment.Is64BitOperatingSystem
                ? new[] { RegistryView.Registry64, RegistryView.Registry32 }
                : new[] { RegistryView.Registry32 };
            foreach (var hive in hives)
                foreach (var view in views)
                {
                    try
                    {
                        using (var root = RegistryKey.OpenBaseKey(hive, view))
                        using (var key = root.OpenSubKey(@"SOFTWARE\Microsoft\EdgeUpdate\ClientState\" + runtimeId, false))
                        {
                            if (key == null) continue;
                            string version = key.GetValue("pv") as string;
                            string folder = key.GetValue("EBWebView") as string;
                            if (string.IsNullOrWhiteSpace(folder)) continue;
                            if (!string.IsNullOrWhiteSpace(runtimeVersion)
                                && !string.IsNullOrWhiteSpace(version)
                                && !string.Equals(runtimeVersion, version, StringComparison.OrdinalIgnoreCase)) continue;
                            if (File.Exists(Path.Combine(folder, "msedgewebview2.exe"))) return folder;
                        }
                    }
                    catch { }
                }
            return "未能从 EdgeUpdate 注册信息定位";
        }

        private static string WebViewProcessImage(int processId, out string fileVersion)
        {
            fileVersion = "未知";
            try
            {
                string path = WebViewDiagnostics.TryGetProcessImagePath(processId);
                if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                {
                    using (var process = Process.GetProcessById(processId))
                        path = process.MainModule?.FileName;
                    if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return "进程映像路径暂不可读";
                }
                try { fileVersion = FileVersionInfo.GetVersionInfo(path).FileVersion ?? "未知"; } catch { }
                return path;
            }
            catch { }
            return "进程映像路径暂不可读";
        }

        private void WatchWebViewEnvironment(CoreWebView2Environment env, string profile, string runtimeVersion, string runtimePathHint)
        {
            var watch = new WebViewEnvironmentWatch
            {
                Environment = env,
                Profile = profile,
                RuntimeVersion = runtimeVersion,
                RuntimePathHint = runtimePathHint
            };
            watch.ProcessInfosChanged = (s, e) => LogWebViewEnvironmentProcesses(watch, "进程列表变化");
            watch.BrowserExited = (s, e) =>
            {
                string imageVersion;
                string image = WebViewProcessImage(unchecked((int)e.BrowserProcessId), out imageVersion);
                string detail = "WebView2 BrowserProcessExited；阶段=" + _webViewStartupStage
                    + "；profile=" + WebViewDiagnostics.SafePath(watch.Profile) + "；runtime=" + watch.RuntimeVersion
                    + "；runtimePathHint=" + WebViewDiagnostics.SafePath(watch.RuntimePathHint) + "；browserImage=" + WebViewDiagnostics.SafePath(image)
                    + "；imageVersion=" + imageVersion + "；pid=" + e.BrowserProcessId
                    + "；exitKind=" + e.BrowserProcessExitKind + "；GPU禁用诊断=" + _webViewDiagnosticNoGpu;
                Geode.Core.Log.Warn(WebViewDiagnostics.SafeText("[webview2] " + detail));
                StartupTrace.Mark(WebViewDiagnostics.SafeText(detail));
                UnwatchWebViewEnvironment(watch);
            };
            lock (_webViewEnvironmentGate) _webViewEnvironmentWatches.Add(watch);
            try { env.BrowserProcessExited += watch.BrowserExited; } catch { }
            try { env.ProcessInfosChanged += watch.ProcessInfosChanged; } catch { }
            LogWebViewEnvironmentProcesses(watch, "环境创建后");
        }

        private void LogWebViewEnvironmentProcesses(WebViewEnvironmentWatch watch, string cause)
        {
            try
            {
                var env = watch.Environment;
                var processes = env == null ? null : env.GetProcessInfos();
                var current = new Dictionary<int, string>();
                if (processes != null)
                {
                    foreach (var item in processes) current[unchecked((int)item.ProcessId)] = item.Kind.ToString();
                }

                lock (watch.ProcessGate)
                {
                    foreach (var item in processes ?? new List<CoreWebView2ProcessInfo>())
                    {
                        int pid = unchecked((int)item.ProcessId);
                        string kind = item.Kind.ToString();
                        string priorKind;
                        if (watch.Processes.TryGetValue(pid, out priorKind) && string.Equals(priorKind, kind, StringComparison.Ordinal)) continue;
                        string imageVersion;
                        string image = WebViewProcessImage(pid, out imageVersion);
                        if (string.Equals(kind, "Browser", StringComparison.OrdinalIgnoreCase))
                        {
                            _webViewRuntimePath = image;
                            _webViewRuntimeVersion = imageVersion;
                        }
                        Geode.Core.Log.Info(WebViewDiagnostics.SafeText("[webview2] 子进程启动；cause=" + cause + "；stage=" + _webViewStartupStage
                            + "；profile=" + WebViewDiagnostics.SafePath(watch.Profile) + "；runtime=" + watch.RuntimeVersion
                            + "；kind=" + kind + "；pid=" + pid + "；image=" + WebViewDiagnostics.SafePath(image)
                            + "；imageVersion=" + imageVersion + "；GPU禁用诊断=" + _webViewDiagnosticNoGpu));
                    }

                    foreach (var previous in watch.Processes)
                        if (!current.ContainsKey(previous.Key))
                            Geode.Core.Log.Warn(WebViewDiagnostics.SafeText("[webview2] 子进程退出；cause=" + cause + "；stage=" + _webViewStartupStage
                                + "；profile=" + WebViewDiagnostics.SafePath(watch.Profile) + "；runtime=" + watch.RuntimeVersion
                                + "；kind=" + previous.Value + "；pid=" + previous.Key + "；GPU禁用诊断=" + _webViewDiagnosticNoGpu));

                    watch.Processes.Clear();
                    foreach (var item in current) watch.Processes[item.Key] = item.Value;
                }
            }
            catch (Exception ex)
            {
                Geode.Core.Log.Warn(WebViewDiagnostics.SafeText("[webview2] ProcessInfos 读取失败；阶段=" + _webViewStartupStage
                    + "；profile=" + WebViewDiagnostics.SafePath(watch.Profile) + "；runtime=" + watch.RuntimeVersion + "；错误=" + ex));
            }
        }

        private void UnwatchWebViewEnvironment(WebViewEnvironmentWatch watch)
        {
            if (watch == null) return;
            var env = watch.Environment;
            if (env != null)
            {
                try { if (watch.BrowserExited != null) env.BrowserProcessExited -= watch.BrowserExited; } catch { }
                try { if (watch.ProcessInfosChanged != null) env.ProcessInfosChanged -= watch.ProcessInfosChanged; } catch { }
            }
            lock (_webViewEnvironmentGate) _webViewEnvironmentWatches.Remove(watch);
            watch.Environment = null;
        }

        private void UnwatchAllWebViewEnvironments()
        {
            WebViewEnvironmentWatch[] watches;
            lock (_webViewEnvironmentGate) watches = _webViewEnvironmentWatches.ToArray();
            foreach (var watch in watches) UnwatchWebViewEnvironment(watch);
        }

        private static string NewWebViewRecoveryProfile()
        {
            return WebViewPaths.PrepareUserDataFolder("recovery-" + Guid.NewGuid().ToString("N"), null,
                message => Geode.Core.Log.Info(WebViewDiagnostics.SafeText("[webview2] " + message)));
        }

        private static void SaveThemePreference(bool dark, string style)
        {
            if (!IsThemeStyle(style)) return;
            try
            {
                string file = ThemePreferenceFile;
                if (string.IsNullOrEmpty(file)) return;
                Directory.CreateDirectory(Path.GetDirectoryName(file));
                File.WriteAllText(file, (dark && style != "crystal" ? "dark" : "light") + "|" + style);
            }
            catch { }
        }

        public MainForm()
        {
            Text = "Peaceful Eco Launcher";
            FormBorderStyle = FormBorderStyle.None;   // 自绘标题栏：用网页里的窗口控件
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            Width = 1360;
            Height = 840;
            MinimumSize = new Size(1120, 640);
            StartPosition = FormStartPosition.CenterScreen;
            // 主窗口先隐藏：由 SplashForm 显示 Logo，WebView2 加载完成后再淡入。
            Opacity = 0;
            ShowInTaskbar = false;
            // 启动时先用上次主题的底色，避免 WebView2 初始化阶段闪白。
            string savedTheme = SavedThemeChoice() ?? "classic-light";
            _darkThemeEnabled = savedTheme.EndsWith("-dark", StringComparison.Ordinal);
            _themeStyle = savedTheme.Split('-')[0];
            BackColor = OpaqueThemeColor();
            Padding = new Padding(0);
            try
            {
                using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("app.ico"))
                    if (s != null) Icon = new Icon(s);
            }
            catch { }
            AllowDrop = true;
            DragEnter += OnModpackDragEnter;
            DragLeave += OnModpackDragLeave;
            DragDrop += OnModpackDragDrop;
            // Chromium receives the drop; the page cancels navigation and passes the File
            // through postMessageWithAdditionalObjects to preserve its real local path.
            webView21 = CreateWebViewControl();
            Shown += OnShownAsync;
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            _resizePress = null;
            base.OnHandleCreated(e);
            ApplyWindowTheme(_themeStyle, _desktopGlassRequested, notify: true);
            // ShowInTaskbar recreates the HWND during reveal without necessarily
            // changing the client size. The old HWND owned its clipping region.
            ApplyRoundedCorners();
        }

        // WinForms fallback: pass only a one-use handle to the UI, never let a
        // web message supply arbitrary source paths. Chromium uses AdditionalObjects.
        private string _dropToken;
        private string[] _dropFiles;
        private string _previewToken;
        private string[] _previewFiles;
        private ContentDrop.Preview[] _previewItems;
        private static string[] DroppedPaths(IDataObject data)
        {
            try { return data?.GetData(DataFormats.FileDrop) as string[]; }
            catch { return null; }
        }

        private void OnModpackDragEnter(object sender, DragEventArgs e)
        {
            bool active = DroppedPaths(e.Data)?.Length > 0;
            e.Effect = active ? DragDropEffects.Copy : DragDropEffects.None;
            if (active) SendModpackUiEvent("pel-modpack-drag", new Dictionary<string, object> { { "active", true } });
        }

        private void OnModpackDragLeave(object sender, EventArgs e)
        {
            SendModpackUiEvent("pel-modpack-drag", new Dictionary<string, object> { { "active", false } });
        }

        private void OnModpackDragDrop(object sender, DragEventArgs e)
        {
            OnModpackDragLeave(sender, e);
            var paths = DroppedPaths(e.Data);
            if (paths == null || paths.Length == 0) return;
            _dropFiles = paths;
            _dropToken = Guid.NewGuid().ToString("N");
            SendModpackUiEvent("pel-local-drop", new Dictionary<string, object> {
                { "token", _dropToken }, { "names", paths.Select(p => Path.GetFileName(p)).ToArray() }
            });
        }

        private string[] TakeDrop(string token)
        {
            if (_dropFiles == null || token != _dropToken) throw new InvalidOperationException("拖入已失效，请重试");
            var files = _dropFiles;
            _dropToken = null;
            _dropFiles = null;
            return files;
        }

        private void AcceptDroppedModpack(string path)
        {
            if (path == null) return;
            string ext = Path.GetExtension(path);
            if (!File.Exists(path) || (!string.Equals(ext, ".zip", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(ext, ".mrpack", StringComparison.OrdinalIgnoreCase))) return;
            long now = Environment.TickCount;
            if (string.Equals(path, _lastDroppedModpackPath, StringComparison.OrdinalIgnoreCase)
                && unchecked(now - _lastDroppedModpackAt) < 1200) return;
            _lastDroppedModpackPath = path;
            _lastDroppedModpackAt = now;
            SendModpackUiEvent("pel-modpack-file", new Dictionary<string, object> { { "path", path } });
        }

        private void SendModpackUiEvent(string eventName, Dictionary<string, object> detail)
        {
            try
            {
                if (webView21 == null || webView21.IsDisposed || webView21.CoreWebView2 == null) return;
                string json = Json.Stringify(detail ?? new Dictionary<string, object>());
                webView21.ExecuteScriptAsync("window.dispatchEvent(new CustomEvent(" + Json.Stringify(eventName)
                    + ",{detail:" + json + "}));");
            }
            catch { }
        }

        /// <summary>Windows 10 没有系统级圆角窗口，用窗口区域裁剪出圆角（最大化时恢复直角）</summary>
        private void ApplyRoundedCorners()
        {
            try
            {
                if (!IsHandleCreated || _systemCorners || _resizeRegionSuspended || WindowState == FormWindowState.Minimized) return;
                if (WindowState == FormWindowState.Maximized)
                {
                    SetWindowRgn(Handle, IntPtr.Zero, true);
                    return;
                }
                int r = WindowPlate.ScaleRadius(CornerRadius, WindowDpi() / 96f);
                var rgn = WindowPlate.CreateWindowRegion(Width, Height, r);
                // Only a successful SetWindowRgn transfers ownership to Windows.
                if (rgn != IntPtr.Zero && SetWindowRgn(Handle, rgn, true) == 0) DeleteObject(rgn);
            }
            catch { }
        }

        protected override void SetBoundsCore(int x, int y, int width, int height, BoundsSpecified specified)
        {
            // Windows has already restored the full client rectangle. WinForms can
            // then request that same size plus the WS_CAPTION/WS_THICKFRAME insets.
            // WM_NCCALCSIZE removes those insets; never add them back on restore.
            if (_processingWindowPosition && specified == BoundsSpecified.All &&
                WindowState == FormWindowState.Normal && Size == ClientSize &&
                base.SizeFromClientSize(ClientSize) == new Size(width, height))
            {
                // A native caption drag may already have anchored the restored
                // rectangle under the pointer, not at its last saved location.
                x = Left;
                y = Top;
                width = Width;
                height = Height;
            }
            base.SetBoundsCore(x, y, width, height, specified);
        }

        private void SyncWebViewVisibility(bool refresh = false)
        {
            bool minimized = WindowState == FormWindowState.Minimized;
            if (webView21 == null || webView21.IsDisposed || (!refresh && minimized == _webViewMinimized)) return;
            _webViewMinimized = minimized;
            webView21.Visible = !minimized;
            if (!minimized)
            {
                PerformLayout();
                webView21.Invalidate(true);
            }
        }

        private void ActivateFromSecondLaunch()
        {
            // 启动画面结束时 RevealWindow 会自己激活；不要提前显示透明宿主。
            if (!_revealed || _exitCleanupStarted || IsDisposed) return;
            if (WindowState == FormWindowState.Minimized)
                SendMessage(Handle, WM_SYSCOMMAND, (IntPtr)SC_RESTORE, IntPtr.Zero);
            if (!Visible) Show();
            Activate();
            // 被遮挡的窗口不一定收到 WM_SIZE。重新同步网页可见性并重绘，
            // 不重载页面，也不改变最大化状态或当前输入焦点。
            SyncWebViewVisibility(refresh: true);
            SyncPlate();
        }

        protected override void OnResize(EventArgs e)
        {
            // Hide before DockStyle.Fill can shrink Chromium to the iconic bounds.
            if (WindowState == FormWindowState.Minimized) SyncWebViewVisibility();
            base.OnResize(e);
            ApplyRoundedCorners();
            SyncPlate();
        }

        protected override void OnDeactivate(EventArgs e)
        {
            _resizePress = null;
            base.OnDeactivate(e);
            if (!_revealed || _exitCleanupStarted || WindowState == FormWindowState.Minimized) return;
            // Don't evict working data on brief Alt+Tab switches or native dialogs.
            if (_backgroundMemoryTimer == null)
            {
                _backgroundMemoryTimer = new System.Windows.Forms.Timer { Interval = 8000 };
                _backgroundMemoryTimer.Tick += (sender, args) =>
                {
                    _backgroundMemoryTimer.Stop();
                    if (!ContainsFocus && !_exitCleanupStarted) SetWebViewMemoryTarget(webView21, false);
                };
            }
            _backgroundMemoryTimer.Start();
        }

        protected override void OnActivated(EventArgs e)
        {
            base.OnActivated(e);
            _backgroundMemoryTimer?.Stop();
            if (_revealed && WindowState != FormWindowState.Minimized) SetWebViewMemoryTarget(webView21, true);
        }

        internal static void SetWebViewMemoryTarget(WebView2 view, bool active)
        {
            // Best effort only; keep scripts running for background tasks.
            try
            {
                if (view == null || view.IsDisposed || view.CoreWebView2 == null) return;
                view.CoreWebView2.MemoryUsageTargetLevel = active
                    ? CoreWebView2MemoryUsageTargetLevel.Normal : CoreWebView2MemoryUsageTargetLevel.Low;
            }
            catch (NotImplementedException) { }
            catch (COMException) { }
            catch (InvalidOperationException) { }
        }

        private void PublishWindowState(bool force = false)
        {
            if ((force || _publishedWindowState != WindowState) && webView21 != null &&
                !webView21.IsDisposed && webView21.CoreWebView2 != null)
            {
                bool minimized = WindowState == FormWindowState.Minimized;
                if (minimized) _backgroundMemoryTimer?.Stop();
                if (minimized || _publishedWindowState == FormWindowState.Minimized)
                    SetWebViewMemoryTarget(webView21, !minimized);
                _publishedWindowState = WindowState;
                Reply(new Dictionary<string, object> {
                    { "windowState", WindowState.ToString() }, { "windowCornerRadius", WindowCornerRadius }
                });
            }
        }

        protected override void OnMove(EventArgs e)
        {
            base.OnMove(e);
            SyncPlate();
        }

        protected override void OnShown(EventArgs e)
        {
            // RevealWindow changes ShowInTaskbar and can recreate the native handle.
            // Dispatch to the UI thread directly instead of rediscovering this form via OpenForms.
            var ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
            void Deliver(string summary, string report, string path, FeedbackDependencyContext context)
            {
                ui.Post(_ => ShowGameCrashPanel(summary, report, path, context), null);
            }
            CrashDialog.GameReportReady += Deliver;
            Disposed += (sender, args) => CrashDialog.GameReportReady -= Deliver;
            base.OnShown(e);
            FitCurrentDisplay();
            ApplyRoundedCorners();
            SyncPlate();
        }

        /// <summary>WebView2 首屏完成后，主窗口从启动画面中淡入。</summary>
        public void RevealWindow()
        {
            if (_revealed || IsDisposed) return;
            _revealed = true;
            ShowInTaskbar = true;
            SyncPlate();
            // Fade in place: moving the whole WebView also moves its glass plate
            // and forces desktop composition on every frame.
            void Finish()
            {
                _revealTimer?.Dispose();
                _revealTimer = null;
                Opacity = 1;
                if (_desktopGlassRequested) RefreshDesktopGlass();
                else
                {
                    ApplySystemWindowFrame();
                    SyncPlate();
                }
                Activate();
                BringToFront();
            }
            if (ReduceMotion()) { Finish(); return; }
            var clock = System.Diagnostics.Stopwatch.StartNew();
            _revealTimer = new System.Windows.Forms.Timer { Interval = 15 };
            _revealTimer.Tick += (s, e) =>
            {
                double t = clock.Elapsed.TotalMilliseconds / 245;
                if (t >= 1) Finish();
                else Opacity = 1 - (1 - t) * (1 - t);
            };
            _revealTimer.Start();
        }

        protected override void OnDpiChanged(DpiChangedEventArgs e)
        {
            _resizePress = null;
            base.OnDpiChanged(e);
            FitCurrentDisplay();
            ApplyRoundedCorners();
            SyncPlate();
        }

        internal static Rectangle FitDisplayBounds(Rectangle bounds, Rectangle work, int dpi)
        {
            int margin = Math.Min(12, Math.Max(0, Math.Min(work.Width, work.Height) / 40));
            var available = Rectangle.Inflate(work, -margin, -margin);
            int width = Math.Min(available.Width, Math.Max(1, bounds.Width));
            int height = Math.Min(available.Height, Math.Max(1, bounds.Height));
            return new Rectangle(Math.Max(available.Left, Math.Min(bounds.X, available.Right - width)),
                Math.Max(available.Top, Math.Min(bounds.Y, available.Bottom - height)), width, height);
        }

        [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr hwnd);
        private int WindowDpi()
        {
            try { uint dpi = GetDpiForWindow(Handle); if (dpi > 0) return (int)dpi; } catch { }
            return Math.Max(96, DeviceDpi);
        }
        internal static Size MinimumForDisplay(Rectangle area, int dpi)
        {
            double scale = Math.Max(96, dpi) / 96.0;
            int margin = Math.Min(12, Math.Max(0, Math.Min(area.Width, area.Height) / 40));
            return new Size(Math.Max(1, Math.Min((int)Math.Round(1120 * scale), area.Width - margin * 2)),
                Math.Max(1, Math.Min((int)Math.Round(640 * scale), area.Height - margin * 2)));
        }
        [StructLayout(LayoutKind.Sequential)]
        private struct WindowMinMax { public Point Reserved, MaxSize, MaxPosition, MinTrackSize, MaxTrackSize; }
        [StructLayout(LayoutKind.Sequential)]
        private struct WindowRect { public int Left, Top, Right, Bottom; }

        protected override void WndProc(ref Message message)
        {
            if (message.Msg == Program.ActivateMessage)
            {
                ActivateFromSecondLaunch();
                message.Result = IntPtr.Zero;
                return;
            }
            if (message.Msg == WM_WINDOWPOSCHANGING)
            {
                // With WS_CAPTION Windows can inflate the maximized HWND *after*
                // WM_GETMINMAXINFO. Clipping just the client leaves an offset
                // surface. Use the incoming native state (WinForms still reports
                // the old one) and restore the caption before the next layout.
                int style = GetWindowLongW(message.HWnd, GWL_STYLE);
                int target = (style & WS_MAXIMIZE) != 0 ? style & ~WS_CAPTION : style | WS_CAPTION;
                if (style != target) SetWindowLongW(message.HWnd, GWL_STYLE, target);
            }
            // Both forms of WM_NCCALCSIZE start with the proposed window RECT.
            // Normally WebView2 fills it, including the caption and resize hits.
            if (message.Msg == WM_NCCALCSIZE)
            {
                // Windows can still add invisible resize borders outside the work
                // area after WM_GETMINMAXINFO. Keep those out of the web canvas.
                if (message.LParam != IntPtr.Zero && IsZoomed(message.HWnd))
                {
                    var rect = (WindowRect)Marshal.PtrToStructure(message.LParam, typeof(WindowRect));
                    var proposed = Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom);
                    var work = Screen.FromRectangle(proposed).WorkingArea;
                    if (proposed != work && proposed.Contains(work))
                    {
                        var client = new WindowRect { Left = work.Left, Top = work.Top, Right = work.Right, Bottom = work.Bottom };
                        Marshal.StructureToPtr(client, message.LParam, false);
                    }
                }
                // Keep WebView2 anchored to the client origin on top/left
                // resizes and restore. WVR_REDRAW can displace the child HWND.
                message.Result = IntPtr.Zero;
                return;
            }
            // Windows can repaint its resize frame over a transparent client
            // on deactivation, including via the themed caption/frame messages.
            // Keep WS_THICKFRAME, hit testing and the normal activation path;
            // lParam=-1 suppresses only the NC repaint.
            if (_desktopGlass && (message.Msg == WM_NCACTIVATE || message.Msg == WM_NCPAINT ||
                message.Msg == WM_NCUAHDRAWCAPTION || message.Msg == WM_NCUAHDRAWFRAME) &&
                WindowState != FormWindowState.Minimized)
            {
                if (message.Msg == WM_NCACTIVATE) message.LParam = new IntPtr(-1);
                else
                {
                    message.Result = IntPtr.Zero;
                    return;
                }
            }
            // Unlike WM_ENTERSIZEMOVE, WM_SIZING distinguishes an edge drag
            // from a title-bar move and arrives before the new size is applied.
            if (message.Msg == WM_SIZING && _systemMoveLoop) BeginInteractiveResize();
            if (message.Msg == WM_WINDOWPOSCHANGED)
            {
                // Position notifications can nest (e.g. SetWindowRgn during resize).
                bool previous = _processingWindowPosition;
                _processingWindowPosition = true;
                try { base.WndProc(ref message); }
                finally { _processingWindowPosition = previous; }
                return;
            }
            base.WndProc(ref message);
            // DWM can reset its border on activation even with NC painting off.
            if (message.Msg == WM_NCACTIVATE && _desktopGlass && WindowState != FormWindowState.Minimized)
            {
                ApplySystemWindowFrame();
                // Repaint once after activation changes, without toggling the
                // material or clearing WebView2 on every resize message.
                Invalidate(true);
            }
            if (message.Msg == 0x001A /* WM_SETTINGCHANGE */ || message.Msg == 0x031E /* WM_DWMCOMPOSITIONCHANGED */ ||
                message.Msg == 0x0320 /* WM_DWMCOLORIZATIONCOLORCHANGED */)
            {
                if (_desktopGlassRequested) RefreshDesktopGlass();
                else ApplySystemWindowFrame();
            }
            // A restore can report the same client size without firing OnResize.
            if (message.Msg == WM_SIZE)
            {
                SyncWebViewVisibility();
                PublishWindowState();
            }
            if (message.Msg == WM_ENTERSIZEMOVE)
            {
                BeginSystemMoveLoop();
                return;
            }
            if (message.Msg == WM_EXITSIZEMOVE)
            {
                EndSystemMoveLoop();
                return;
            }
            if (message.Msg == 0x24 && message.LParam != IntPtr.Zero && IsHandleCreated) // WM_GETMINMAXINFO
            {
                var limits = (WindowMinMax)Marshal.PtrToStructure(message.LParam, typeof(WindowMinMax));
                var display = Screen.FromHandle(Handle);
                var work = display.WorkingArea;
                var minimum = MinimumForDisplay(work, WindowDpi());
                limits.MinTrackSize = new Point(minimum.Width, minimum.Height);
                // MINMAXINFO expects the maximized origin relative to the monitor,
                // not the desktop origin (which can be negative on a secondary screen).
                limits.MaxPosition = new Point(work.Left - display.Bounds.Left, work.Top - display.Bounds.Top);
                limits.MaxSize = new Point(work.Width, work.Height);
                Marshal.StructureToPtr(limits, message.LParam, false);
            }
        }

        private void FitCurrentDisplay()
        {
            if (WindowState != FormWindowState.Normal) return;
            var area = Screen.FromRectangle(Bounds).WorkingArea;
            MinimumSize = MinimumForDisplay(area, WindowDpi());
            var desired = new Rectangle(Location, new Size(Math.Max(Width, MinimumSize.Width), Math.Max(Height, MinimumSize.Height)));
            var target = FitDisplayBounds(desired, area, DeviceDpi);
            if (Bounds != target) Bounds = target;
        }

        /// <summary>让底板层跟着主窗口走；最小化 / 最大化时藏掉</summary>
        private void SyncPlate()
        {
            try
            {
                // UpdateLayeredWindow + full-window bitmap generation is expensive.
                // The plate is hidden once on entering the native move/size loop and
                // restored once on exit, rather than rebuilt for every WM_SIZE/WM_MOVE.
                if (!IsHandleCreated || _systemMoveLoop) return;
                // Win11 composes its own rounded shadow. Never stack the
                // Win10 shadow and its larger corner radius underneath it.
                bool visible = !_systemCorners && _revealed && Opacity >= 1 && Visible && WindowState == FormWindowState.Normal;
                if (visible)
                {
                    _plate.EnsureCreated(Handle);
                    _plate.SetCornerColor(CornerFringeColor());
                }
                _plate.Sync(Handle, Bounds, visible, dpiScale: WindowDpi() / 96f);
            }
            catch { }
        }

        private void BeginSystemMoveLoop()
        {
            if (_systemMoveLoop) return;
            _resizePress = null;
            _systemMoveLoop = true;
            _plate.Hide();
        }

        private void BeginInteractiveResize()
        {
            if (_interactiveResizeActive) return;
            _interactiveResizeActive = true;
            SetFrontendResizeMode(true);
            // Replacing the region during every WM_SIZE makes DWM recompose
            // the resized HWND while WebView2 is still presenting its old
            // surface. Keep rectangular bounds until the native drag ends.
            if (_systemCorners) ApplySystemWindowFrame();
            _resizeRegionSuspended = _systemCorners || (IsHandleCreated && SetWindowRgn(Handle, IntPtr.Zero, true) != 0);
        }

        private void EndSystemMoveLoop()
        {
            if (!_systemMoveLoop) return;
            _systemMoveLoop = false;
            if (_interactiveResizeActive)
            {
                _interactiveResizeActive = false;
                _resizeRegionSuspended = false;
                ApplySystemWindowFrame();
                ApplyRoundedCorners();
                SetFrontendResizeMode(false);
            }
            SyncPlate();
        }

        private void SetFrontendResizeMode(bool active)
        {
            // Queue only the start/end notifications on the same ordered
            // channel as maximize/restore. No script execution on the drag path.
            if (webView21 != null && !webView21.IsDisposed && webView21.CoreWebView2 != null)
                Reply(new Dictionary<string, object> { { "windowResizing", active } });
        }

        private bool _exitCleanupStarted;
        private bool _exitCleanupDone;
        protected override async void OnFormClosing(FormClosingEventArgs e)
        {
            if (!_exitCleanupDone)
            {
                base.OnFormClosing(e);
                e.Cancel = true;
                if (_exitCleanupStarted) return;
                _exitCleanupStarted = true;
                _revealTimer?.Dispose();
                _revealTimer = null;
                _backgroundMemoryTimer?.Dispose();
                _backgroundMemoryTimer = null;
                // 收尾要有上限：联机服务若卡住，窗口已经消失、进程却还活着并长期占用
                // 单实例互斥量，用户下一次双击就会「没有窗口也没有日志」。
                try
                {
                    Task shutdown = Task.Run(() => MultiplayerService.Shutdown());
                    await Task.WhenAny(shutdown, Task.Delay(8000));
                }
                finally
                {
                    _exitCleanupDone = true;
                    if (!IsDisposed) Close();
                }
                return;
            }
            if (_externalBrowser != null) _externalBrowser.Dispose();
            try { if (webView21 != null) webView21.Dispose(); } catch { }
            UnwatchAllWebViewEnvironments();
            try { _plate.Dispose(); } catch { }
            base.OnFormClosing(e);
        }

        // Keep system sizing, snapping and restore bounds even for Crystal.
        private void RunWindowCommand(int command)
        {
            if (IsHandleCreated && WindowState != FormWindowState.Minimized)
                SendMessage(Handle, WM_SYSCOMMAND, (IntPtr)command, IntPtr.Zero);
        }

        // One hand-off, two possible owners: the native sizing loop, or a DOM
        // mouseup that beat it. Never use a later cursor position after release.
        private sealed class ResizePress
        {
            public long Gesture;
            public string Edge;
            public Point Origin;
            public Rectangle Initial;
            public readonly int Started = Environment.TickCount;
        }

        private bool IsCurrentPress(ResizePress press)
        {
            return press != null && press == _resizePress && press.Initial == Bounds &&
                WindowState == FormWindowState.Normal && !_systemMoveLoop && !_exitCleanupStarted &&
                unchecked((uint)(Environment.TickCount - press.Started)) < 500;
        }

        private static Rectangle DraggedBounds(Rectangle rect, string edge, int dx, int dy, Size min)
        {
            int left = rect.Left, top = rect.Top, right = rect.Right, bottom = rect.Bottom;
            if (edge.EndsWith("left", StringComparison.Ordinal)) left = Math.Min(left + dx, right - min.Width);
            if (edge.EndsWith("right", StringComparison.Ordinal)) right = Math.Max(right + dx, left + min.Width);
            if (edge.StartsWith("top", StringComparison.Ordinal)) top = Math.Min(top + dy, bottom - min.Height);
            if (edge.StartsWith("bottom", StringComparison.Ordinal)) bottom = Math.Max(bottom + dy, top + min.Height);
            return Rectangle.FromLTRB(left, top, right, bottom);
        }

        private void FinishQuickResize(long gesture, long dx, long dy)
        {
            var press = _resizePress;
            if (!IsCurrentPress(press) || gesture != press.Gesture) return;
            _resizePress = null;
            var screen = SystemInformation.VirtualScreen;
            if (dx < -screen.Width || dx > screen.Width || dy < -screen.Height || dy > screen.Height) return;
            var target = DraggedBounds(press.Initial, press.Edge, (int)dx, (int)dy, MinimumSize);
            if (target == Bounds) return;
            Bounds = target;
        }

        /// <summary>把鼠标交给系统，进入原生的窗口拖动或缩放流程</summary>
        private void BeginSystemMove(string dir, Dictionary<string, object> body = null)
        {
            int ht;
            if (!HitTest.TryGetValue(dir ?? "", out ht) || !IsHandleCreated) return;
            _resizePress = null;
            if (dir != "caption" && body != null)
            {
                long gesture = Json.Long(Json.Pick(body, "gesture"));
                long x = Json.Long(Json.Pick(body, "x"), -1), y = Json.Long(Json.Pick(body, "y"), -1);
                if (gesture > 0 && x >= 0 && x <= ClientSize.Width && y >= 0 && y <= ClientSize.Height)
                    _resizePress = new ResizePress { Gesture = gesture, Edge = dir, Initial = Bounds,
                        Origin = PointToScreen(new Point((int)x, (int)y)) };
            }
            var press = _resizePress;
            // Leave the WebView2 message callback before entering a native modal loop.
            BeginInvoke((Action)(() =>
            {
                if (IsDisposed || !IsHandleCreated || _systemMoveLoop || _exitCleanupStarted ||
                    WindowState == FormWindowState.Minimized ||
                    (WindowState == FormWindowState.Maximized && dir != "caption") ||
                    (press != null && !IsCurrentPress(press)) ||
                    (Control.MouseButtons & MouseButtons.Left) == 0) return;
                _resizePress = null;
                // HTCAPTION lets Windows restore under the pointer in one operation.
                // Do not first paint the old normal position and then move it again.
                var point = press?.Origin ?? Cursor.Position;
                ReleaseCapture();
                SendMessage(Handle, WM_NCLBUTTONDOWN, (IntPtr)ht,
                    (IntPtr)((point.Y << 16) | (point.X & 0xffff)));
            }));
        }

        private async void OnShownAsync(object sender, EventArgs e)
        {
            if (Interlocked.Exchange(ref _webViewInitializationStarted, 1) != 0)
            {
                Geode.Core.Log.Warn("[webview2] 忽略重复的主界面初始化请求；stage=" + _webViewStartupStage);
                StartupTrace.Mark("忽略重复的 WebView2 初始化请求");
                return;
            }
            var startupTimer = Stopwatch.StartNew();
            string startupStage = "准备界面资源";
            string profile = null;
            string webViewRuntime = "尚未创建环境";
            string webViewRuntimePath = "尚未定位";
            bool userDataPathPolicyLocked = false;
            bool administrator = false;
            bool creatingController = false;
            bool elevatedGraphicsRetry = false;
            WebViewEnvironmentOverrides environmentOverrides = null;
            try
            {
                // 让 Shown 完成窗口布局，再回到同一 UI 线程；只有失败重试才需要定时等待。
                await Task.Yield();
                if (_exitCleanupStarted || IsDisposed) return;
                // 精确账户快照：内置 Administrator / 提升管理员 / 未提升管理员 / 标准用户
                // 的 WebView2 失败方向不同，重试策略和现场取证都要用它。
                _webViewAccount = WebViewAccount.Current();
                administrator = _webViewAccount.Elevated;
                _webViewStartupStage = startupStage;
                if (_webViewAccount.IntegrityCapped)
                {
                    Geode.Core.Log.Warn("[webview2] 启动器 EXE 的完整性标签把已提权令牌压到了 "
                        + _webViewAccount.IntegrityLevel + "；Windows 会用较低的级别启动进程，"
                        + "WebView2 在该组合下无法创建浏览器进程。请用未设置完整性标签的启动器重新发布，"
                        + "或运行修复脚本把标签恢复为高完整性。");
                    StartupTrace.Mark("检测到完整性标签限制：" + _webViewAccount.IntegrityLevel);
                }
                StartupTrace.Mark("开始准备 WebView2");
                Geode.Core.Log.Info(WebViewDiagnostics.SafeText("[webview2] 主界面诊断基线；" + WebViewDiagnostics.WindowsAndProcess
                    + ";accountKind=" + _webViewAccount.Kind
                    + ";WebView2SDK=" + WebViewDiagnostics.SdkVersion
                    + ";uiThreadId=" + Thread.CurrentThread.ManagedThreadId
                    + ";invokeRequired=" + (IsHandleCreated && InvokeRequired)));
                // WebView2 can initialize independently of unpacking the local files.
                var webDirectory = WebAssets.PreparedDirectory();
                startupTimer.Restart();
                _webViewStartupStage = startupStage = "检查 WebView2 路径覆盖";
                environmentOverrides = WebViewPaths.CaptureAndClearEnvironmentOverrides(Distribution.Root);
                string userDataOverride = environmentOverrides.UserDataFolderRaw;
                string userDataOverrideIssue = null;
                if (!string.IsNullOrWhiteSpace(userDataOverride))
                {
                    try { userDataOverride = WebViewPaths.NormalizeDirectory(userDataOverride, Distribution.Root); }
                    catch (Exception pathError)
                    {
                        userDataOverrideIssue = "WEBVIEW2_USER_DATA_FOLDER 路径异常，已忽略该覆盖（" + pathError.GetType().Name + "）";
                        userDataOverride = null;
                    }
                }
                Geode.Core.Log.Info(WebViewDiagnostics.SafeText("[webview2] 环境覆盖检查：WEBVIEW2_BROWSER_EXECUTABLE_FOLDER="
                    + (string.IsNullOrWhiteSpace(environmentOverrides.BrowserExecutableFolderRaw) ? "未设置" : WebViewDiagnostics.SafePath(environmentOverrides.BrowserExecutableFolderRaw))
                    + "；选用 Runtime=" + (environmentOverrides.BrowserExecutableFolder == null ? "系统已安装 Runtime（browserExecutableFolder=null）" : WebViewDiagnostics.SafePath(environmentOverrides.BrowserExecutableFolder))
                    + "；WEBVIEW2_USER_DATA_FOLDER=" + (environmentOverrides.UserDataFolderRaw == null ? "未设置" : WebViewDiagnostics.SafePath(environmentOverrides.UserDataFolderRaw))
                    + "；WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS=" + WebViewPaths.DescribeAdditionalArguments(environmentOverrides.AdditionalBrowserArgumentsRaw)
                    + "；WEBVIEW2_RELEASE_CHANNEL_PREFERENCE=" + (environmentOverrides.ReleaseChannelPreference ?? "未设置")
                    + "；进程级路径和启动参数覆盖已清除；Runtime诊断=" + (environmentOverrides.RuntimeIssue ?? "无")
                    + "；用户路径诊断=" + (userDataOverrideIssue ?? "无")));
                string registryOverrides = WebViewDiagnostics.SafeText(WebViewPaths.DescribeRegistryOverrides());
                Geode.Core.Log.Info("[webview2] 注册表策略覆盖：" + registryOverrides);
                string policyRuntime = WebViewPaths.GetRegistryPolicyOverride("BrowserExecutableFolder");
                string policyUserData = WebViewPaths.GetRegistryPolicyOverride("UserDataFolder");
                userDataPathPolicyLocked = !string.IsNullOrWhiteSpace(policyUserData);
                if (!string.IsNullOrWhiteSpace(policyRuntime))
                {
                    WebViewPaths.ApplyRegistryRuntimeOverride(policyRuntime, Distribution.Root);
                    Geode.Core.Log.Info("[webview2] 使用已校验的 WebView2 组策略 Runtime：" + WebViewDiagnostics.SafePath(WebViewPaths.BrowserExecutableFolder));
                }
                if (WebViewPaths.RegistryAdditionalArgumentsOverrideUserDataFolder())
                    throw new InvalidOperationException("检测到 WebView2 组策略 AdditionalBrowserArguments 包含 --user-data-dir，\n这会与启动器指定的用户数据目录冲突。请管理员调整该策略后重试。");
                _webViewStartupStage = startupStage = "准备 WebView2 用户数据目录";
                var legacyProfiles = new List<string>
                {
                    Path.Combine(Distribution.UserDataRoot, "WebView2", "legacy-main"),
                    Path.Combine(Store.AppDir, "wv2profile"),
                    Path.Combine(Distribution.Root, "wv2profile")
                };
                if (!string.IsNullOrWhiteSpace(userDataOverride)) legacyProfiles.Insert(0, userDataOverride);
                profile = string.IsNullOrWhiteSpace(policyUserData)
                    ? WebViewPaths.PrepareUserDataFolder("main", legacyProfiles,
                        message => Geode.Core.Log.Info(WebViewDiagnostics.SafeText("[webview2] " + message)))
                    : WebViewPaths.PrepareExplicitUserDataFolder(policyUserData, Distribution.Root, legacyProfiles,
                        message => Geode.Core.Log.Info(WebViewDiagnostics.SafeText("[webview2] " + message)));
                _webViewProfile = profile;
                // Versioned resources invalidate assets; preserve Chromium caches across launches.
                startupStage = "预探测 WebView2 Runtime";
                _webViewStartupStage = startupStage;
                var environmentOptions = CreateWebViewEnvironmentOptions();
                try
                {
                    webViewRuntime = CoreWebView2Environment.GetAvailableBrowserVersionString(WebViewPaths.BrowserExecutableFolder, environmentOptions);
                    _webViewRuntimeVersion = webViewRuntime;
                    webViewRuntimePath = WebViewPaths.BrowserExecutableFolder ?? RegisteredWebViewRuntimeFolder(webViewRuntime);
                    _webViewRuntimePath = webViewRuntimePath;
                }
                catch (Exception versionException)
                {
                    Geode.Core.Log.Warn(WebViewDiagnostics.SafeText("[webview2] Runtime 预探测失败；HRESULT=0x"
                        + versionException.HResult.ToString("X8") + "；exception=" + WebViewDiagnostics.SafeException(versionException)));
                }
                Geode.Core.Log.Info(WebViewDiagnostics.SafeText("[webview2] 初始化参数；stage=" + startupStage + "；profile=" + WebViewDiagnostics.SafePath(profile)
                    + "；userDataFolderArgument=" + WebViewDiagnostics.SafePath(profile)
                    + "；browserExecutableFolder=" + (WebViewPaths.BrowserExecutableFolder == null ? "null（系统已安装 Runtime）" : WebViewDiagnostics.SafePath(WebViewPaths.BrowserExecutableFolder))
                    + "；runtimeVersion=" + webViewRuntime + "；runtimePathHint=" + webViewRuntimePath
                    + "；GPU禁用诊断=" + _webViewDiagnosticNoGpu
                    + "；browserArgs=" + environmentOptions.AdditionalBrowserArguments));
                if (_webViewDiagnosticNoGpu)
                    StartupTrace.Mark("WebView2 GPU 禁用诊断模式已启用（--disable-gpu）");
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    creatingController = false;
                    if (_exitCleanupStarted || IsDisposed) throw new OperationCanceledException();
                    environmentOptions = CreateWebViewEnvironmentOptions();
                    CoreWebView2Environment env = null;
                    var attemptTimer = Stopwatch.StartNew();
                    try
                    {
                        startupStage = "创建 WebView2 环境（尝试 " + (attempt + 1) + "/3）";
                        _webViewStartupStage = startupStage;
                        string requestedUserDataFolder = profile;
                        Geode.Core.Log.Info(WebViewDiagnostics.SafeText("[webview2] " + startupStage + "；profile=" + WebViewDiagnostics.SafePath(profile)
                            + "；control=" + (webView21 == null ? "(none)" : webView21.Name)
                            + "；account=" + (_webViewAccount == null ? "未知" : _webViewAccount.Describe())
                            + "；accountKind=" + (_webViewAccount == null ? "未知" : _webViewAccount.Kind)
                            + "；browserExecutableFolder=" + (WebViewPaths.BrowserExecutableFolder == null ? "null（系统已安装 Runtime）" : WebViewDiagnostics.SafePath(WebViewPaths.BrowserExecutableFolder))
                            + "；browserArgs=" + environmentOptions.AdditionalBrowserArguments
                            + "；threadId=" + Thread.CurrentThread.ManagedThreadId + "；invokeRequired=" + (IsHandleCreated && InvokeRequired)));
                        var createTimer = Stopwatch.StartNew();
                        try
                        {
                            env = await CoreWebView2Environment.CreateAsync(WebViewPaths.BrowserExecutableFolder, profile, environmentOptions).ConfigureAwait(true);
                            Geode.Core.Log.Info("[webview2] CreateAsync 成功；attempt=" + (attempt + 1)
                                + "；envInstance=" + Interlocked.Increment(ref _webViewEnvironmentSerial)
                                + "；elapsedMs=" + createTimer.ElapsedMilliseconds);
                        }
                        catch (Exception createError)
                        {
                            Geode.Core.Log.Warn(WebViewDiagnostics.SafeText("[webview2] CreateAsync 失败；attempt=" + (attempt + 1)
                                + "；elapsedMs=" + createTimer.ElapsedMilliseconds + "；HRESULT=0x" + createError.HResult.ToString("X8")
                                + "；exception=" + WebViewDiagnostics.SafeException(createError)));
                            throw;
                        }
                        if (_exitCleanupStarted || IsDisposed) throw new OperationCanceledException();
                        _webViewStartupStage = startupStage = "检查 WebView2 实际用户数据目录";
                        webViewRuntime = env.BrowserVersionString;
                        RuntimeEnvironmentCheck.WebViewVersion = webViewRuntime;
                        string effectiveUserDataFolder = env.UserDataFolder;
                        if (!WebViewPaths.IsWellFormedAbsoluteDirectory(effectiveUserDataFolder))
                            throw new InvalidOperationException("WebView2 实际用户数据目录不是有效绝对路径：" + effectiveUserDataFolder);
                        if (!string.Equals(profile, effectiveUserDataFolder, StringComparison.OrdinalIgnoreCase))
                            Geode.Core.Log.Warn(WebViewDiagnostics.SafeText("[webview2] 实际 UserDataFolder 与显式参数不同；可能受组策略覆盖；argument="
                                + WebViewDiagnostics.SafePath(profile) + "；effective=" + WebViewDiagnostics.SafePath(effectiveUserDataFolder)));
                        profile = effectiveUserDataFolder;
                        _webViewProfile = profile;
                        webViewRuntimePath = WebViewPaths.BrowserExecutableFolder ?? RegisteredWebViewRuntimeFolder(webViewRuntime);
                        _webViewRuntimeVersion = webViewRuntime;
                        _webViewRuntimePath = webViewRuntimePath;
                        Geode.Core.Log.Info(WebViewDiagnostics.SafeText("[webview2] CreateAsync 完成；browserExecutableFolder="
                            + (WebViewPaths.BrowserExecutableFolder == null ? "null（系统已安装 Runtime）" : WebViewDiagnostics.SafePath(WebViewPaths.BrowserExecutableFolder))
                            + "；requestedUserDataFolder=" + WebViewDiagnostics.SafePath(requestedUserDataFolder)
                            + "；effectiveUserDataFolder=" + WebViewDiagnostics.SafePath(effectiveUserDataFolder)
                            + "；runtimeVersion=" + webViewRuntime + "；runtimePath=" + WebViewDiagnostics.SafePath(webViewRuntimePath)
                            + "；elapsedMs=" + createTimer.ElapsedMilliseconds));
                        WatchWebViewEnvironment(env, profile, webViewRuntime, webViewRuntimePath);
                        startupStage = "初始化 WebView2 控件（尝试 " + (attempt + 1) + "）";
                        _webViewStartupStage = startupStage;
                        var ensureTimer = Stopwatch.StartNew();
                        creatingController = true;
                        try
                        {
                            await webView21.EnsureCoreWebView2Async(env).ConfigureAwait(true);
                            creatingController = false;
                            Geode.Core.Log.Info("[webview2] EnsureCoreWebView2Async 成功；attempt=" + (attempt + 1) + "；elapsedMs=" + ensureTimer.ElapsedMilliseconds
                                + "；browserPid=" + (webView21.CoreWebView2 == null ? 0 : webView21.CoreWebView2.BrowserProcessId));
                        }
                        catch (Exception ensureError)
                        {
                            Geode.Core.Log.Warn(WebViewDiagnostics.SafeText("[webview2] EnsureCoreWebView2Async 失败；attempt=" + (attempt + 1)
                                + "；elapsedMs=" + ensureTimer.ElapsedMilliseconds + "；HRESULT=0x" + ensureError.HResult.ToString("X8")
                                + "；browserPid=" + (webView21.CoreWebView2 == null ? 0 : webView21.CoreWebView2.BrowserProcessId)
                                + "；processes=" + WebViewDiagnostics.ProcessSnapshot(env)
                                + "；exception=" + WebViewDiagnostics.SafeException(ensureError)));
                            throw;
                        }
                        if (_exitCleanupStarted || IsDisposed) throw new OperationCanceledException();
                        StartupTrace.Mark("WebView2 初始化成功；尝试=" + (attempt + 1)
                            + "；sandbox=enabled；profile=" + WebViewDiagnostics.SafePath(profile));
                        break;
                    }
                    catch (Exception attemptError)
                    {
                        Geode.Core.Log.Warn(WebViewDiagnostics.SafeText("[webview2] 初始化尝试失败；attempt=" + (attempt + 1)
                            + "；elapsedMs=" + attemptTimer.ElapsedMilliseconds
                            + "；HRESULT=0x" + attemptError.HResult.ToString("X8")
                            + "；profile=" + WebViewDiagnostics.SafePath(profile)
                            + "；accountKind=" + (_webViewAccount == null ? "未知" : _webViewAccount.Kind)
                            + "；UDF证据=" + WebViewDiagnostics.UserDataFolderEvidence(profile)
                            + "；processes=" + WebViewDiagnostics.ProcessSnapshot(env)
                            + "；exception=" + WebViewDiagnostics.SafeException(attemptError)));
                        // Dispose closes the failed controller; Environment has no IDisposable API.
                        try { if (webView21 != null) webView21.Dispose(); } catch { }
                        // Keep the failed Environment's exit watcher until BrowserProcessExited;
                        // otherwise disposing the controller here would hide the child-process exit.
                        env = null;
                        bool retry = !elevatedGraphicsRetry && WebViewStartupPolicy.ShouldRetry(attemptError, attempt, !userDataPathPolicyLocked,
                            administrator, creatingController, _webViewDiagnosticNoGpu);
                        if (WebViewStartupPolicy.IsElevatedControllerDisconnect(attemptError, administrator, creatingController))
                        {
                            if (retry)
                            {
                                elevatedGraphicsRetry = true;
                                _webViewDiagnosticNoGpu = true;
                                StartupTrace.Mark("管理员会话 WebView2 控件 RPC 断开；使用隔离配置尝试一次 --disable-gpu，沙箱保持开启");
                            }
                        }
                        if (userDataPathPolicyLocked)
                        {
                            // The WebView2 UserDataFolder policy overrides even a new recovery path,
                            // so another environment would not provide a clean-profile experiment.
                            Geode.Core.Log.Warn("[webview2] 未安排新的配置目录重试：UserDataFolder 组策略会强制覆盖恢复目录；为避免重复使用同一有效目录，停止自动重试。");
                        }
                        if (_exitCleanupStarted || IsDisposed || !retry) throw;
                        creatingController = false;
                        _webViewStartupStage = startupStage = "准备 WebView2 隔离恢复";
                        ReplaceWebViewControl();
                        profile = NewWebViewRecoveryProfile();
                        _webViewProfile = profile;
                        Geode.Core.Log.Info("[webview2] 恢复尝试用户数据目录：" + WebViewDiagnostics.SafePath(profile));
                        StartupTrace.Mark("WebView2 准备下一次尝试；attempt=" + (attempt + 2)
                            + "；sandbox=enabled；profile=" + WebViewDiagnostics.SafePath(profile));
                        await Task.Delay(150).ConfigureAwait(true);
                    }
                }

                Geode.Core.Log.Info("[startup] WebView2 初始化 " + startupTimer.ElapsedMilliseconds + "ms");
                StartupTrace.Mark("WebView2 初始化完成");
                var core = webView21.CoreWebView2;
                startupStage = "配置 WebView2";
                _webViewStartupStage = startupStage;
                string browserImageVersion;
                string browserImage = WebViewProcessImage(unchecked((int)core.BrowserProcessId), out browserImageVersion);
                if (browserImage != "进程映像路径暂不可读") _webViewRuntimePath = browserImage;
                if (browserImageVersion != "未知") _webViewRuntimeVersion = browserImageVersion;
                Geode.Core.Log.Info(WebViewDiagnostics.SafeText("[webview2] Controller 已建立；stage=" + startupStage + "；pid=" + core.BrowserProcessId
                    + "；profile=" + WebViewDiagnostics.SafePath(profile) + "；runtimeVersion=" + webViewRuntime
                    + "；runtimePath=" + WebViewDiagnostics.SafePath(_webViewRuntimePath) + "；imageVersion=" + browserImageVersion
                    + "；processes=" + WebViewDiagnostics.ProcessSnapshot(core.Environment)
                    + "；GPU禁用诊断=" + _webViewDiagnosticNoGpu));
                // Page zoom is separate from monitor DPI. Let the WinForms WebView2
                // controller detect monitor rasterization scale; never apply DPI twice.
                webView21.ZoomFactor = 1.0;
                // 首帧底色使用上次主题，避免深色主题启动时闪白。
                try
                {
                    webView21.DefaultBackgroundColor = OpaqueThemeColor();
                }
                catch { }

                core.Settings.AreDevToolsEnabled = false;
                core.Settings.AreHostObjectsAllowed = false;
                core.Settings.AreDefaultContextMenusEnabled = false;
                try
                {
                    core.ContextMenuRequested += OnLauncherContextMenuRequested;
                    core.Settings.AreDefaultContextMenusEnabled = true;
                }
                catch (NotImplementedException) { } // Older runtimes keep menus disabled.
                core.Settings.IsStatusBarEnabled = false;
                core.Settings.IsZoomControlEnabled = false;
                try
                {
                    string savedTheme = SavedThemeChoice();
                    string language = SavedLanguage();
                    await core.AddScriptToExecuteOnDocumentCreatedAsync(
                        "window.__reduceMotion = " + (ReduceMotion() ? "true" : "false") + ";"
                        + (Onboarding.Completed() ? "window.__pelOnboardingCompleted = true;" : "")
                        + (language == null ? "" : "window.__pelSavedLanguage = '" + language + "';")
                        + (savedTheme == null ? "" : "window.__pelSavedTheme = '" + savedTheme + "';")).ConfigureAwait(true);
                }
                catch { }

                _webViewStartupStage = startupStage = "解压前端资源";
                var waitForAssets = Stopwatch.StartNew();
                _webDir = await webDirectory.ConfigureAwait(true);
                if (_exitCleanupStarted || IsDisposed) return;
                StartupTrace.Mark("前端资源就绪");
                Geode.Core.Log.Info("[startup] 等待前端资源 " + waitForAssets.ElapsedMilliseconds + "ms");
                _webViewStartupStage = startupStage = "映射启动器页面目录";
                core.SetVirtualHostNameToFolderMapping("mcl.local", _webDir, CoreWebView2HostResourceAccessKind.Allow);
                core.SetVirtualHostNameToFolderMapping("pel-cache.local", ReleaseImageCache.CacheDirectory, CoreWebView2HostResourceAccessKind.Allow);
                try
                {
                    Directory.CreateDirectory(HomeMusicCache.MusicDirectory);
                    core.SetVirtualHostNameToFolderMapping("pel-music.local", HomeMusicCache.MusicDirectory, CoreWebView2HostResourceAccessKind.Allow);
                }
                catch (Exception ex) { Geode.Core.Log.Warn("音乐目录初始化失败：" + ex.Message); }
                core.NavigationStarting += (s, ev) => { ev.Cancel = !IsLauncherDocument(ev.Uri); };
                core.FrameNavigationStarting += (s, ev) => { ev.Cancel = true; };
                core.NewWindowRequested += (s, ev) => { ev.Handled = true; };
                core.PermissionRequested += (s, ev) => { ev.State = CoreWebView2PermissionState.Deny; };
                core.DownloadStarting += (s, ev) => { ev.Cancel = true; ev.Handled = true; };
                core.LaunchingExternalUriScheme += (s, ev) => { ev.Cancel = true; };
                core.WebMessageReceived += OnWebMessage;
                PublishWindowState();
                var browserPid = core.BrowserProcessId;
                var startView = Environment.GetEnvironmentVariable("MCL_VIEW");
                string startUrl = "https://mcl.local/index.html" + (string.IsNullOrEmpty(startView) ? "" : "#" + startView);
                bool pageLoaded = false, retryUsed = false, recoveryQueued = false, startupFailed = false;
                void RecoverNavigation(string detail, bool browserExited)
                {
                    if (_exitCleanupStarted || IsDisposed || startupFailed) return;
                    if (browserExited) retryUsed = true; // The controller cannot navigate again.
                    if (recoveryQueued) return;
                    recoveryQueued = true;
                    BeginInvoke(new Action(() =>
                    {
                        recoveryQueued = false;
                        if (_exitCleanupStarted || IsDisposed || pageLoaded || startupFailed) return;
                        if (!retryUsed)
                        {
                            retryUsed = true;
                            StartupTrace.Mark("启动页面重试 1/1：" + detail);
                            try { core.Navigate(startUrl); return; }
                            catch (Exception error)
                            {
                                detail += "；重试失败 HRESULT=0x" + error.HResult.ToString("X8");
                            }
                        }
                        startupFailed = true;
                        StartupTrace.Mark(detail);
                        SplashForm.DismissForError();
                        MessageBox.Show(detail + "\n请重新启动 PEL，诊断信息已写入启动日志。",
                            "Peaceful Eco Launcher", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        if (!IsDisposed && !_exitCleanupStarted) Close();
                    }));
                }
                core.ProcessFailed += (sender, ev) =>
                {
                    if (_exitCleanupStarted || IsDisposed) return;
                    try
                    {
                        var kind = ev.ProcessFailedKind;
                        if (!pageLoaded && (kind == CoreWebView2ProcessFailedKind.RenderProcessExited ||
                            kind == CoreWebView2ProcessFailedKind.BrowserProcessExited))
                            RecoverNavigation("启动页面进程退出：" + kind, kind == CoreWebView2ProcessFailedKind.BrowserProcessExited);
                        string failedProcessPath = _webViewRuntimePath;
                        string failedProcessVersion = _webViewRuntimeVersion;
                        string failure = "WebView2 ProcessFailed；stage=" + _webViewStartupStage
                            + "；kind=" + ev.ProcessFailedKind + "；reason=" + ev.Reason
                            + "；description=" + ev.ProcessDescription + "；exitCode=" + ev.ExitCode
                            + "；failureModule=" + (string.IsNullOrWhiteSpace(ev.FailureSourceModulePath) ? "(none)" : WebViewDiagnostics.SafePath(ev.FailureSourceModulePath))
                            + "；browserPid=" + browserPid + "；runtime=" + webViewRuntime
                            + "；runtimePath=" + WebViewDiagnostics.SafePath(failedProcessPath) + "；imageVersion=" + failedProcessVersion
                            + "；profile=" + WebViewDiagnostics.SafePath(profile) + "；GPU禁用诊断=" + _webViewDiagnosticNoGpu;
                        StartupTrace.Mark(WebViewDiagnostics.SafeText(failure));
                        Geode.Core.Log.Error(WebViewDiagnostics.SafeText("[webview2] " + failure));
                    }
                    catch (Exception error)
                    {
                        StartupTrace.Mark("WebView2 ProcessFailed；诊断异常 HRESULT=0x" + error.HResult.ToString("X8"));
                    }
                };
                core.NavigationCompleted += (s, ev) =>
                {
                    try
                    {
                        LogPaths.Append("WebView", "导航 success=" + ev.IsSuccess + " status=" + ev.WebErrorStatus);
                    }
                    catch { }
                    if (ev.IsSuccess)
                    {
                        if (pageLoaded || startupFailed || _exitCleanupStarted || IsDisposed) return;
                        pageLoaded = true;
                        _webViewStartupStage = "等待首屏初始化";
                        StartupTrace.Mark("页面导航完成");
                        var handler = Ready;
                        if (handler != null) handler();
                    }
                    else if (!_exitCleanupStarted && !IsDisposed)
                    {
                        string detail = "启动页面导航失败：" + ev.WebErrorStatus;
                        StartupTrace.Mark(detail);
                        Geode.Core.Log.Warn("[webview2] " + detail);
                        if (!pageLoaded) RecoverNavigation(detail, false);
                    }
                };
                startupStage = "加载启动器页面";
                _webViewStartupStage = startupStage;
                core.Navigate(startUrl);
            }
            catch (OperationCanceledException) when (_exitCleanupStarted || IsDisposed) { }
            catch (Exception ex)
            {
                if (_exitCleanupStarted || IsDisposed) return;
                if (!string.IsNullOrWhiteSpace(_webViewRuntimePath) && _webViewRuntimePath != "尚未定位")
                    webViewRuntimePath = _webViewRuntimePath;
                string hresult = "0x" + ex.HResult.ToString("X8");
                string diagnostic = "界面初始化失败：阶段=" + startupStage + "；总耗时=" + startupTimer.ElapsedMilliseconds + "ms；HRESULT=" + hresult
                    + "；账户类型=" + (_webViewAccount == null ? "未知" : _webViewAccount.Kind)
                    + "；账户=" + (_webViewAccount == null ? "未知" : _webViewAccount.Describe())
                    + "；UDF证据=" + WebViewDiagnostics.UserDataFolderEvidence(profile)
                    + "；WebView2 Runtime=" + webViewRuntime + "；Runtime 路径线索=" + webViewRuntimePath
                    + "；browserExecutableFolder=" + (WebViewPaths.BrowserExecutableFolder == null ? "null（系统已安装 Runtime）" : WebViewDiagnostics.SafePath(WebViewPaths.BrowserExecutableFolder))
                    + "；GPU禁用诊断=" + _webViewDiagnosticNoGpu + "；sandbox=enabled"
                    + "；administrator=" + administrator
                    + "；请求/实际用户数据目录=" + WebViewDiagnostics.SafePath(profile ?? "未知")
                    + "；WEBVIEW2_USER_DATA_FOLDER原值=" + (environmentOverrides == null ? "未读取" : environmentOverrides.UserDataFolderRaw == null ? "未设置" : WebViewDiagnostics.SafePath(environmentOverrides.UserDataFolderRaw))
                    + "；WEBVIEW2_BROWSER_EXECUTABLE_FOLDER原值=" + (environmentOverrides == null ? "未读取" : environmentOverrides.BrowserExecutableFolderRaw == null ? "未设置" : WebViewDiagnostics.SafePath(environmentOverrides.BrowserExecutableFolderRaw))
                    + "；WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS=" + (environmentOverrides == null ? "未读取" : WebViewPaths.DescribeAdditionalArguments(environmentOverrides.AdditionalBrowserArgumentsRaw))
                    + "；注册表策略=" + (environmentOverrides == null ? "未读取" : WebViewDiagnostics.SafeText(WebViewPaths.DescribeRegistryOverrides()))
                    + "；完整性限制=" + (_webViewAccount == null ? "未知" : _webViewAccount.IntegrityCapped ? "管理员令牌被 EXE 标签压到 " + _webViewAccount.IntegrityLevel : "无")
                    + "；发行目录=" + WebViewDiagnostics.SafePath(Distribution.Root)
                    + "；托管程序目录=" + WebViewDiagnostics.SafePath(AppDomain.CurrentDomain.BaseDirectory)
                    + "；工作目录=" + WebViewDiagnostics.SafePath(Environment.CurrentDirectory)
                    + "；日志目录=" + WebViewDiagnostics.SafePath(Store.LogsDir)
                    + "；诊断基线=" + WebViewDiagnostics.WindowsAndProcess + "；WebView2SDK=" + WebViewDiagnostics.SdkVersion;
                string safeDiagnostic = WebViewDiagnostics.SafeText(diagnostic + Environment.NewLine + WebViewDiagnostics.SafeException(ex));
                Geode.Core.Log.Error(safeDiagnostic);
                StartupTrace.Mark("界面初始化失败：" + startupStage + "；HRESULT=" + hresult);
                SplashForm.DismissForError();
                string help = creatingController && WebViewStartupPolicy.HasHResult(ex, unchecked((int)0x80010108))
                    ? "\n\n" + WebViewStartupPolicy.ControllerDisconnectHelp(
                        _webViewAccount == null ? (administrator ? "提升的普通管理员" : "标准用户") : _webViewAccount.Kind,
                        administrator) : "";
                // 被标签压低完整性时，HRESULT 会随机器变成 0x80070005 或 0x80010108；
                // 直接给出已证实的原因，避免继续按 Runtime/UDF/杀毒软件方向排查。
                help += WebViewStartupPolicy.IntegrityCapHelp(_webViewAccount);
                MessageBox.Show("界面初始化失败（" + startupStage + "，" + hresult + "）：\n" + ex.Message
                    + help
                    + "\n\n诊断日志：" + LogPaths.UnifiedFile,
                    "Peaceful Eco Launcher", MessageBoxButtons.OK, MessageBoxIcon.Error);
                Close();
            }
        }

        private static bool IsLauncherDocument(string value)
            => Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
                && uri.Host == "mcl.local" && uri.IsDefaultPort && uri.UserInfo.Length == 0
                && uri.AbsolutePath == "/index.html" && uri.Query.Length == 0;

        private static void OnLauncherContextMenuRequested(object sender, CoreWebView2ContextMenuRequestedEventArgs e)
        {
            e.Handled = true;
            var target = e.ContextMenuTarget;
            if (!target.IsEditable || !target.IsRequestedForMainFrame || !IsLauncherDocument(target.PageUri)) return;

            // The page limits this to the resources search box. Preserve native
            // editing commands only; never expose browser or page commands.
            var items = e.MenuItems;
            for (int i = items.Count - 1; i >= 0; i--)
            {
                switch (items[i].Name.ToLowerInvariant())
                {
                    case "undo": case "redo": case "cut": case "copy": case "paste":
                    case "pasteandmatchstyle": case "delete": case "selectall":
                        break;
                    default: items.RemoveAt(i); break;
                }
            }
            e.Handled = items.Count == 0;
        }

        private async void OnWebMessage(object sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            int id = 0;
            string requestRoute = "未知";
            string loginNonce = null;
            try
            {
                // Source getters may throw when the browser disconnects during delivery.
                if (!IsLauncherDocument(e.Source) || !IsLauncherDocument(webView21.Source?.AbsoluteUri)) return;
                var msg = Json.Obj(Json.Parse(e.WebMessageAsJson));
                id = (int)Json.Long(msg.ContainsKey("id") ? msg["id"] : null);
                var path = Json.Str(msg.ContainsKey("path") ? msg["path"] : null);
                requestRoute = (path ?? "未知").Split('?')[0];
                Guid nonce;
                if (requestRoute.StartsWith("/api/accounts/microsoft/", StringComparison.Ordinal)
                    && Guid.TryParseExact(Json.Str(Json.Pick(msg, "loginNonce")), "D", out nonce))
                    loginNonce = nonce.ToString("D");
                var body = Json.Obj(msg.ContainsKey("body") ? msg["body"] : null);

                if (path == "/api/storage/pick")
                {
                    var picked = Api.PickStorageFolder(body, this);
                    Reply(new Dictionary<string, object> { { "id", id }, { "data", picked } });
                    return;
                }

                if (path == "/sys/multiplayer/import")
                {
                    bool started = false;
                    using (var dialog = new OpenFileDialog { Title = "选择从夸克下载的联机模块",
                        Filter = "联机模块 (*.zip)|*.zip", CheckFileExists = true, RestoreDirectory = true })
                    {
                        if (dialog.ShowDialog(this) == DialogResult.OK)
                        {
                            MultiplayerService.EnqueueModuleInstall(dialog.FileName);
                            if (_externalBrowser != null)
                                await _externalBrowser.Handle(new Dictionary<string, object> { { "action", "cancel-module-download" } });
                            started = true;
                        }
                    }
                    Reply(new Dictionary<string, object> { { "id", id }, { "data", new { started } } });
                    return;
                }
                if (path == "/sys/launcher/update/import")
                {
                    object result;
                    using (var dialog = new OpenFileDialog { Title = "选择从夸克下载的 PEL 更新包",
                        Filter = "启动器更新包 (*.exe)|*.exe", CheckFileExists = true, RestoreDirectory = true })
                    {
                        if (dialog.ShowDialog(this) == DialogResult.OK)
                            result = await LauncherUpdater.VerifyAndStageAsync(dialog.FileName, false);
                        else result = LauncherUpdater.Status();
                    }
                    Reply(new Dictionary<string, object> { { "id", id }, { "data", result } });
                    return;
                }
                if (path == "/sys/browser")
                {
                    if (_externalBrowser == null) _externalBrowser = new BrowserHost(this, webView21, SendModpackUiEvent);
                    var result = await _externalBrowser.Handle(body ?? new Dictionary<string, object>());
                    Reply(new Dictionary<string, object> { { "id", id }, { "data", result } });
                    return;
                }
                if (path == "/sys/browser/copy-log")
                {
                    string instanceId = Json.Str(Json.Pick(body, "id"));
                    GameLogSnapshot snapshot;
                    using (Store.UseGameDir(Store.ResolveRequestGameDir(path, body)))
                        snapshot = await Task.Run(() => GameLogClipboard.Read(instanceId));
                    await Task.Yield();
                    ClipboardSafe.SetText(snapshot.Text);
                    Reply(new Dictionary<string, object> { { "id", id }, { "data", new {
                        ok = true, fileName = snapshot.FileName, lastWriteTime = snapshot.LastWriteTime.ToString("s")
                    } } });
                    return;
                }

                if (path == "/sys/content/import-detected" || path == "/sys/content/cancel-preview")
                {
                    if (_previewToken == null || Json.Str(Json.Pick(body, "token")) != _previewToken)
                        throw new InvalidOperationException("拖入已失效，请重新拖入文件");
                    var files = _previewFiles;
                    var items = _previewItems;
                    _previewToken = null;
                    _previewFiles = null;
                    _previewItems = null;
                    if (path == "/sys/content/cancel-preview")
                    {
                        Reply(new Dictionary<string, object> { { "id", id }, { "data", true } });
                        return;
                    }
                    if (string.IsNullOrWhiteSpace(Json.Str(Json.Pick(body, "gameDir"))))
                        throw new InvalidOperationException("请选择实例目录");
                    var result = await Task.Run(() =>
                    {
                        using (Store.UseGameDir(Store.ResolveRequestGameDir(path, body)))
                            return GameContent.ImportDetected(Json.Str(Json.Pick(body, "id")), files, items);
                    });
                    Reply(new Dictionary<string, object> { { "id", id }, { "data", result } });
                    return;
                }
                if (path == "/sys/content/drop" || path == "/sys/content/inspect")
                {
                    string token = Json.Str(Json.Pick(body, "dropToken"));
                    var files = new List<string>();
                    if (!string.IsNullOrEmpty(token)) files.AddRange(TakeDrop(token));
                    else
                    {
                        if (e.AdditionalObjects == null || e.AdditionalObjects.Count == 0) throw new InvalidOperationException("没有收到本地文件");
                        foreach (var item in e.AdditionalObjects)
                        {
                            var file = item as CoreWebView2File;
                            if (file == null) throw new InvalidOperationException("请拖入本地文件");
                            files.Add(file.Path);
                        }
                    }
                    if (path == "/sys/content/inspect")
                    {
                        if (files.Count < 1 || files.Count > 100) throw new InvalidOperationException("每次请拖入 1–100 项");
                        var items = await Task.Run(() => files.Select(ContentDrop.Inspect).ToArray());
                        if (items.Length == 1 && items[0].kind == "modpack")
                        {
                            AcceptDroppedModpack(files[0]);
                            Reply(new Dictionary<string, object> { { "id", id }, { "data", new { items } } });
                            return;
                        }
                        if (Json.Str(Json.Pick(body, "fallback")) == "saves" && items.All(item => item.kind == ""))
                        {
                            _dropFiles = files.ToArray();
                            _dropToken = Guid.NewGuid().ToString("N");
                            Reply(new Dictionary<string, object> { { "id", id }, { "data", new { saveToken = _dropToken } } });
                            return;
                        }
                        // Only a one-shot handle crosses the bridge, never user-supplied source paths.
                        _previewToken = Guid.NewGuid().ToString("N");
                        _previewFiles = files.ToArray();
                        _previewItems = items;
                        Reply(new Dictionary<string, object> { { "id", id }, { "data", new { token = _previewToken, items } } });
                        return;
                    }
                    object result;
                    using (Store.UseGameDir(Store.ResolveRequestGameDir(path, body)))
                        result = await Task.Run(() => GameContent.ImportLocal(Json.Str(Json.Pick(body, "id")), Json.Str(Json.Pick(body, "kind")), files.ToArray()));
                    Reply(new Dictionary<string, object> { { "id", id }, { "data", result } });
                    return;
                }
                if (path == "/sys/bedrock/world/export")
                {
                    string source = Json.Str(Json.Pick(body, "path"));
                    using (var dialog = new SaveFileDialog { Title = "导出地图（请先退出世界）", Filter = "基岩版地图 (*.mcworld)|*.mcworld", DefaultExt = "mcworld", AddExtension = true, RestoreDirectory = true })
                    {
                        bool saved = dialog.ShowDialog(this) == DialogResult.OK;
                        string destination = dialog.FileName;
                        if (saved) await Task.Run(() => BedrockContent.ExportWorld(source, destination)).ConfigureAwait(false);
                        Reply(new Dictionary<string, object> { { "id", id }, { "data", new { saved } } });
                    }
                    return;
                }
                if (path == "/sys/bedrock/content/drop")
                {
                    string token = Json.Str(Json.Pick(body, "dropToken"));
                    var files = new List<string>();
                    if (!string.IsNullOrEmpty(token)) files.AddRange(TakeDrop(token));
                    else
                    {
                        if (e.AdditionalObjects == null || e.AdditionalObjects.Count == 0)
                            throw new InvalidOperationException("没有收到本地基岩版资源");
                        foreach (var item in e.AdditionalObjects)
                        {
                            var file = item as CoreWebView2File;
                            if (file == null) throw new InvalidOperationException("请拖入本地 .mcpack、.mcaddon、.mcworld 或 .mctemplate 文件");
                            files.Add(file.Path);
                        }
                    }
                    var result = await Task.Run(() => BedrockContent.ImportLocal(files.ToArray())).ConfigureAwait(false);
                    Reply(new Dictionary<string, object> { { "id", id }, { "data", result } });
                    return;
                }
                if (path == "/sys/modpack/drop")
                {
                    // Only accept native File objects from our current application page.
                    if (webView21.Source == null || !string.Equals(new Uri(e.Source).GetLeftPart(UriPartial.Path),
                        webView21.Source.GetLeftPart(UriPartial.Path), StringComparison.OrdinalIgnoreCase)) return;
                    string token = Json.Str(Json.Pick(body, "dropToken"));
                    if (!string.IsNullOrEmpty(token))
                    {
                        var paths = TakeDrop(token);
                        if (paths.Length == 1) AcceptDroppedModpack(paths[0]);
                        return;
                    }
                    if (e.AdditionalObjects == null || e.AdditionalObjects.Count != 1) return;
                    var droppedFile = e.AdditionalObjects[0] as CoreWebView2File;
                    if (droppedFile != null) AcceptDroppedModpack(droppedFile.Path);
                    return;
                }

                // 窗口与系统操作在这里就地处理
                if (path == "/win/theme")
                {
                    string mode = Json.Pick(body, "theme") as string;
                    string style = Json.Pick(body, "style") as string;
                    if (!IsThemeStyle(style) || (style != "crystal" && mode != "dark" && mode != "light"))
                        throw new ArgumentException("未知的外观主题");
                    _darkThemeEnabled = mode == "dark";
                    if (style == "crystal") SetCrystalTransparency(body);
                    if (Json.Bool(Json.Pick(body, "persist"), true)) SaveThemePreference(_darkThemeEnabled, style);
                    ApplyWindowTheme(style, Json.Pick(body, "crystal") is true);
                    Reply(new Dictionary<string, object> { { "id", id }, { "data", new {
                        ok = true, desktopGlass = _desktopGlass, desktopGlassPending = _desktopGlassPending
                    } } });
                    return;
                }

                if (path != null && path.StartsWith("/win/"))
                {
                    switch (path)
                    {
                        case "/win/memory-target":
                            bool idle = Json.Bool(Json.Pick(body, "idle"));
                            if (idle || WindowState != FormWindowState.Minimized)
                                SetWebViewMemoryTarget(webView21, !idle);
                            break;
                        case "/win/language":
                            SaveLanguage(Json.Pick(body, "language") as string);
                            break;
                        case "/win/minimize":
                            RunWindowCommand(SC_MINIMIZE);
                            break;
                        case "/win/toggle-maximize":
                            RunWindowCommand(WindowState == FormWindowState.Maximized ? SC_RESTORE : SC_MAXIMIZE);
                            break;
                        case "/win/state":
                            break;
                        case "/win/corner-tint":
                            if (_desktopGlass && !_systemCorners)
                            {
                                SetCrystalTransparency(body);
                                SyncPlate();
                            }
                            break;
                        case "/win/close":
                            Close();
                            break;
                        case "/win/drag":
                            BeginSystemMove("caption");
                            break;
                        case "/win/resize":
                            string dir = Json.Str(body != null && body.ContainsKey("dir") ? body["dir"] : null, "");
                            if (dir != "caption" && WindowState == FormWindowState.Normal) BeginSystemMove(dir, body);
                            break;
                        case "/win/resize-release":
                            FinishQuickResize(Json.Long(Json.Pick(body, "gesture")),
                                Json.Long(Json.Pick(body, "dx")), Json.Long(Json.Pick(body, "dy")));
                            break;
                    }
                    Reply(new Dictionary<string, object> { { "id", id }, { "data", new Dictionary<string, object>
                        { { "ok", true }, { "windowState", WindowState.ToString() },
                          { "windowCornerRadius", WindowCornerRadius } } } });
                    return;
                }

                if (path == "/sys/log")
                {
                    var logMsg = Json.Str(body != null && body.ContainsKey("msg") ? body["msg"] : null, "") ?? "";
                    // Log.Write redacts before fan-out; keep a single copy in the unified log.
                    if (logMsg.StartsWith("[boot] 首屏 ", StringComparison.Ordinal))
                    {
                        _webViewStartupStage = "首页已就绪";
                        Geode.Core.Log.Info(StartupTrace.Format("首页解锁：" + logMsg));
                        LauncherUpdater.MarkHealthy();
                    }
                    else if (logMsg.StartsWith("[boot]", StringComparison.Ordinal))
                        Geode.Core.Log.Warn(StartupTrace.Format("前端：" + logMsg));
                    else Geode.Core.Log.Warn("前端：" + logMsg);
                    Reply(new Dictionary<string, object> { { "id", id }, { "data", new Dictionary<string, object> { { "ok", true } } } });
                    return;
                }

                // Keep undelivered reports until the WebView has actually shown the dialog.
                if (path == "/sys/game-crash/ready" || path == "/sys/game-crash/shown")
                {
                    if (path == "/sys/game-crash/ready")
                    {
                        foreach (var report in pendingGameCrashes.Values) PostGameCrash(report);
                    }
                    else if (pendingGameCrashes.Remove(Json.Str(Json.Pick(body, "id"), "")))
                        Geode.Core.Log.Info("游戏报错已在启动器内显示。");
                    Reply(new Dictionary<string, object> { { "id", id }, { "data", true } });
                    return;
                }
                if (path == "/sys/game-crash/dependencies" || path == "/sys/game-crash/install-dependency")
                {
                    string crashId = Json.Str(Json.Pick(body, "id"));
                    FeedbackDependencyContext context;
                    if (!crashDependencies.TryGetValue(crashId, out context)) throw new InvalidOperationException("报告已过期。");
                    string action = path;
                    var result = await Task.Run(() => action.EndsWith("/dependencies")
                        ? CrashDependencies.Find(context) : CrashDependencies.Install(context, body)).ConfigureAwait(true);
                    Reply(new Dictionary<string, object> { { "id", id }, { "data", result } });
                    return;
                }
                if (path == "/sys/game-crash/folder")
                {
                    string crashId = Json.Str(Json.Pick(body, "id"));
                    string log;
                    if (!gameCrashLogs.TryGetValue(crashId, out log)) throw new InvalidOperationException("报告已过期。");
                    string folder = string.IsNullOrEmpty(log) ? null : Path.GetDirectoryName(log);
                    if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder)) folder = LogPaths.Launcher;
                    Directory.CreateDirectory(folder);
                    FolderAccess.Open(folder);
                    Reply(new Dictionary<string, object> { { "id", id }, { "data", new { ok = true } } });
                    return;
                }
                if (path == "/sys/feedback/attachments")
                {
                    using (var dialog = new OpenFileDialog { Title = "选择反馈附件", Multiselect = true,
                        CheckFileExists = true, RestoreDirectory = true, Filter = "所有文件 (*.*)|*.*" })
                    {
                        var files = dialog.ShowDialog(this) == DialogResult.OK
                            ? InlineFeedback.Register(dialog.FileNames) : new object[0];
                        Reply(new Dictionary<string, object> { { "id", id }, { "data", new { files } } });
                    }
                    return;
                }
                if (path == "/sys/feedback/capture")
                {
                    var web = webView21?.CoreWebView2;
                    if (web == null) throw new IOException("启动器页面尚未就绪，暂不能截图。");
                    string token;
                    using (var preview = new MemoryStream())
                    {
                        await web.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, preview);
                        token = InlineFeedback.RegisterScreenshot(preview.ToArray());
                    }
                    Reply(new Dictionary<string, object> { { "id", id }, { "data", new { token } } });
                    return;
                }
                if (path == "/sys/feedback/submit")
                {
                    var bounds = Bounds;
                    var result = await Task.Run(() => InlineFeedback.Submit(body, bounds)).ConfigureAwait(true);
                    Reply(new Dictionary<string, object> { { "id", id }, { "data", result } });
                    return;
                }
                if (path == "/sys/feedback")
                {
                    var feedbackTheme = Json.Str(body != null && body.ContainsKey("theme") ? body["theme"] : null, "dark");
                    ShowFeedbackDialogAsync(id, string.Equals(feedbackTheme, "dark", StringComparison.OrdinalIgnoreCase));
                    return;
                }

                if (path == "/sys/resource/pick-jar")
                {
                    using (var dialog = new OpenFileDialog { Title = "选择从 CurseForge 下载的模组", Filter = "模组 (*.jar)|*.jar",
                        CheckFileExists = true, RestoreDirectory = true })
                        Reply(new Dictionary<string, object> { { "id", id }, { "data", new Dictionary<string, object> {
                            { "path", dialog.ShowDialog(this) == DialogResult.OK ? dialog.FileName : "" } } } });
                    return;
                }

                if (path == "/sys/maps/pick" || path == "/sys/maps/save")
                {
                    string selected = "";
                    if (path == "/sys/maps/pick")
                    {
                        using (var dialog = new OpenFileDialog { Title = "选择地图 ZIP", Filter = "ZIP 压缩包 (*.zip)|*.zip", CheckFileExists = true })
                            if (dialog.ShowDialog(this) == DialogResult.OK) selected = dialog.FileName;
                    }
                    else
                    {
                        using (var dialog = new SaveFileDialog { Title = "另存地图压缩包", Filter = "ZIP 压缩包 (*.zip)|*.zip", DefaultExt = "zip", AddExtension = true })
                            if (dialog.ShowDialog(this) == DialogResult.OK) selected = dialog.FileName;
                    }
                    Reply(new Dictionary<string, object> { { "id", id }, { "data", new { path = selected } } });
                    return;
                }
                if (path == "/sys/modpack/pick")
                {
                    using (var dialog = new OpenFileDialog())
                    {
                        dialog.Title = "选择要导入的整合包";
                        dialog.Filter = "整合包文件 (*.zip;*.mrpack)|*.zip;*.mrpack";
                        dialog.Multiselect = false;
                        dialog.CheckFileExists = true;
                        dialog.RestoreDirectory = true;
                        if (dialog.ShowDialog(this) == DialogResult.OK)
                        {
                            SendModpackUiEvent("pel-modpack-file", new Dictionary<string, object> { { "path", dialog.FileName } });
                            Reply(new Dictionary<string, object> { { "id", id }, { "data", new Dictionary<string, object> { { "selected", true } } } });
                        }
                        else Reply(new Dictionary<string, object> { { "id", id }, { "data", new Dictionary<string, object> { { "selected", false } } } });
                    }
                    return;
                }

                if (path == "/sys/keybind/import-file")
                {
                    using (var dialog = new OpenFileDialog())
                    {
                        dialog.Title = "选择 Minecraft 游戏设置文件";
                        dialog.Filter = "Minecraft 游戏设置（options.txt）|options.txt|文本配置文件（*.txt）|*.txt|所有文件（*.*）|*.*";
                        dialog.Multiselect = false;
                        dialog.CheckFileExists = true;
                        dialog.RestoreDirectory = true;
                        if (dialog.ShowDialog(this) != DialogResult.OK)
                        {
                            Reply(new Dictionary<string, object> { { "id", id }, { "data", new Dictionary<string, object> { { "cancelled", true } } } });
                            return;
                        }
                        var imported = await Task.Run(() => KeybindProfiles.ImportFile(dialog.FileName)).ConfigureAwait(true);
                        Reply(new Dictionary<string, object> { { "id", id }, { "data", imported } });
                    }
                    return;
                }

                if (path == "/sys/clipboard/invite")
                {
                    string text = ClipboardSafe.ReadText();
                    Reply(new Dictionary<string, object> { { "id", id }, { "data", new { text } } });
                    return;
                }
                if (path == "/sys/clipboard")
                {
                    var text = Json.Str(body != null && body.ContainsKey("text") ? body["text"] : null, "");
                    if (string.IsNullOrEmpty(text)) throw new InvalidOperationException("剪贴板内容为空");
                    await ClipboardSafe.SetTextAsync(text).ConfigureAwait(true);
                    Reply(new Dictionary<string, object> { { "id", id }, { "data", new Dictionary<string, object> { { "ok", true } } } });
                    return;
                }

                IProgress<object> progress = null;
                if (requestRoute == "/api/storage/discover-launchers" || requestRoute == "/api/multiplayer/landlord-audio")
                    progress = new Progress<object>(snapshot =>
                    {
                        if (!IsDisposed && IsLauncherDocument(webView21.Source?.AbsoluteUri))
                            Reply(new Dictionary<string, object> { { "id", id }, { "progress", snapshot } });
                    });
                // Directory resolution and settings reads run synchronously before the first await.
                bool startupRead = requestRoute == "/api/bootstrap" || requestRoute == "/api/privacy/consent";
                var data = startupRead
                    ? await Task.Run(() => Api.DispatchWithProgress(path, body, progress))
                    : await Api.DispatchWithProgress(path, body, progress).ConfigureAwait(true);
                var reply = new Dictionary<string, object> { { "id", id }, { "data", data } };
                if (loginNonce != null) reply["loginNonce"] = loginNonce;
                if (requestRoute == "/api/bootstrap" || Api.IsContentScanRequest(requestRoute) || requestRoute == "/api/multiplayer/landlord-audio")
                {
                    var serialized = await Task.Run(() => Json.Stringify(reply));
                    if (!IsDisposed && IsLauncherDocument(webView21.Source?.AbsoluteUri))
                        webView21.CoreWebView2.PostWebMessageAsJson(serialized);
                    return;
                }
                Reply(reply);
                if (path == "/api/launcher/update/apply")
                {
                    var apply = data as Dictionary<string, object>;
                    if (apply != null && Json.Bool(Json.Pick(apply, "started")))
                        _ = Task.Delay(450).ContinueWith(_ => { try { BeginInvoke((MethodInvoker)delegate { Close(); }); } catch { } });
                }
            }
            catch (Exception ex)
            {
                string requestFailure = "界面请求处理失败：" + requestRoute + "（请求编号 " + id + "）";
                if (requestRoute.StartsWith("/sys/browser", StringComparison.OrdinalIgnoreCase))
                    Geode.Core.Log.Error(WebViewDiagnostics.SafeText(requestFailure + Environment.NewLine + WebViewDiagnostics.SafeException(ex)));
                else if (requestRoute.StartsWith("/api/accounts/microsoft/", StringComparison.Ordinal))
                    Geode.Core.Log.Error(requestFailure + "；异常类型=" + ex.GetType().Name);
                else Geode.Core.Log.Error(requestFailure, ex);
                var reply = new Dictionary<string, object> { { "id", id }, { "error", ex.Message } };
                if (loginNonce != null) reply["loginNonce"] = loginNonce;
                Reply(reply);
            }
        }

        private void Reply(Dictionary<string, object> payload)
        {
            try { webView21.CoreWebView2.PostWebMessageAsJson(Json.Stringify(payload)); } catch { }
        }

        private void ShowFeedbackDialogAsync(int requestId, bool darkTheme)
        {
            Thread feedbackThread = new Thread(delegate()
            {
                bool submitted = false;
                try { submitted = global::Launcher.BugReport.BugReporter.ShowFeedbackDialog(null, null, darkTheme); }
                catch (Exception ex)
                {
                    try { Geode.Core.Log.Error("打开意见反馈窗口失败", ex); } catch { }
                }

                try
                {
                    if (IsDisposed || !IsHandleCreated) return;
                    BeginInvoke((MethodInvoker)delegate
                    {
                        Reply(new Dictionary<string, object> { { "id", requestId }, { "data", new Dictionary<string, object> {
                            { "ok", true }, { "submitted", submitted } } } });
                    });
                }
                catch { }
            });
            feedbackThread.IsBackground = true;
            feedbackThread.SetApartmentState(ApartmentState.STA);
            feedbackThread.Start();
        }
    }

    /// <summary>把打进 exe 的 web.zip 解到 data/web，并保证 WebView2Loader.dll 可被加载</summary>
}
