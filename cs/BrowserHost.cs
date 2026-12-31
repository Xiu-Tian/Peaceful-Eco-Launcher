using System;
using System.Collections.Generic;
using System.Drawing;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace Pel
{
    // No host objects, application bridge or virtual-host mappings. Quark
    // assistance runs only on the pinned share and has no native access.
    internal sealed partial class BrowserHost : IDisposable
    {
        internal const string Home = "https://chat.deepseek.com/";
        private readonly Form owner;
        private readonly WebView2 trusted;
        private readonly Action<string, Dictionary<string, object>> notify;
        private WebView2 web;
        private CoreWebView2Environment environment;
        private EventHandler<CoreWebView2BrowserProcessExitedEventArgs> browserExitedHandler;
        private EventHandler<object> processInfosChangedHandler;
        private string profilePath, runtimeVersion, runtimePathHint;
        private int initializationFailures;
        private Panel logPickerOverlay;
        private FlowLayoutPanel logPickerOptions;
        private PickerClickMessageFilter logPickerMessageFilter;
        private bool logPickerFilterAttached;
        private bool logPickerDark;
        private string logPickerSelectedKey = "";
        private string logPickerItemsSignature = "";
        private WindowPlate logPickerShadow;
        private System.Windows.Forms.Timer logPickerAnimation;
        private readonly Stopwatch logPickerClock = new Stopwatch();
        private Rectangle logPickerBounds, logPickerAnchor;
        private double logPickerScale = 1;
        private Task initializing;
        private bool wanted, dark, disposed;
        private bool appliedDark;
        private bool hasAppliedTheme;
        private bool appliedProfileDark;
        private bool hasAppliedProfileTheme;
        private bool? browserActive;
        private Rectangle bounds;
        private const long MaxJarBytes = 256L * 1024 * 1024;
        private const long MaxSessionBytes = 2L * 1024 * 1024 * 1024;
        private string downloadDirectory;
        private long stagedBytes;
        private int stagedFiles;
        private ManualDownload pendingDownload;
        private bool awaitingUpdateDownload;
        private int quarkAttempt;
        private string quarkHint;
        private QuarkRecycle quarkRecycle;
        private bool recycleRequested;
        private bool downloadingModule;
        private MultiplayerService.ModuleDownload moduleDownload;
        private long updateSize;
        private CoreWebView2DownloadOperation updateOperation;
        private long updateBytes;
        private Form updatePopup;
        private string updatePath;
        private static readonly Stopwatch ProgressClock = Stopwatch.StartNew();
        private int downloadGeneration;

        private sealed class ManualDownload
        {
            public string Name, Sha1, Path;
            public long Size;
            public bool Verifying;
            public long LastProgressPublish;
            public CoreWebView2DownloadOperation Operation;
            public readonly TaskCompletionSource<string> Completion =
                new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        private sealed class LogPickerTile : Panel
        {
            private readonly string text;
            private readonly Font rowFont, detailFont;
            private readonly float scale;
            private bool dark, selected, hovered;
            public string VersionKey;
            public Action<string> Chosen;
            public Action CloseRequested;

            public LogPickerTile(string key, string label, string gameDir, double scale, bool dark, bool selected)
            {
                VersionKey = key;
                text = label;
                this.scale = (float)scale;
                rowFont = new Font("Segoe UI Semibold", 13f * this.scale, FontStyle.Regular, GraphicsUnit.Pixel);
                detailFont = new Font("Segoe UI", 11f * this.scale, FontStyle.Regular, GraphicsUnit.Pixel);
                Margin = Padding.Empty;
                Cursor = Cursors.Hand;
                TabStop = true;
                AccessibleRole = AccessibleRole.ListItem;
                AccessibleName = label;
                AccessibleDescription = gameDir;
                SetStyle(ControlStyles.Selectable | ControlStyles.AllPaintingInWmPaint
                    | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
                Height = (int)Math.Round(50 * scale);
                MouseEnter += (s,e) => UpdateHover(); MouseLeave += (s,e) => UpdateHover();
                GotFocus += (s,e) => Invalidate();
                LostFocus += (s,e) => Invalidate();
                MouseDown += (s,e) => Focus();
                Click += (s,e) => RaiseChosen();
                SetTheme(dark, selected);
            }

            public void SetTheme(bool isDark, bool isSelected)
            {
                dark = isDark; selected = isSelected;
                BackColor = LogPickerSurface.SurfaceColor(dark);
                Invalidate();
            }

            private void UpdateHover()
            {
                bool next = ClientRectangle.Contains(PointToClient(Cursor.Position));
                if (hovered == next) return;
                hovered = next;
                Invalidate();
            }

            private void RaiseChosen() { Chosen?.Invoke(VersionKey); }

            protected override void OnPaint(PaintEventArgs e)
            {
                base.OnPaint(e);
                if (Width <= 0 || Height <= 0) return;
                var g = e.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                if (selected || hovered || Focused)
                {
                    Color highlight = dark ? Color.FromArgb(35, 74, 57)
                        : selected ? (hovered ? Color.FromArgb(224, 242, 231) : Color.FromArgb(232, 246, 237))
                        : Color.FromArgb(240, 248, 243);
                    using (var path = LogPickerSurface.RoundedPath(new RectangleF(0, 0, Width, Height), 9 * scale))
                    using (var brush = new SolidBrush(highlight))
                        g.FillPath(brush, path);
                }
                var textColor = selected ? (dark ? Color.FromArgb(156, 231, 186) : Color.FromArgb(34, 115, 75))
                    : dark ? Color.FromArgb(226, 239, 230) : Color.FromArgb(31, 45, 37);
                if (selected)
                {
                    var transform = g.Save();
                    g.TranslateTransform(Width - 26 * scale, (Height - 16 * scale) / 2);
                    g.ScaleTransform(scale, scale);
                    using (var pen = new Pen(textColor, 1.9f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                        g.DrawLines(pen, new[] { new PointF(3, 8), new PointF(6.5f, 11.5f), new PointF(14, 4) });
                    g.Restore(transform);
                }
                var flags = TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine
                    | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding;
                int left = (int)Math.Round(10 * scale);
                int width = Math.Max(0, Width - (int)Math.Round(42 * scale));
                bool hasPath = !String.IsNullOrEmpty(AccessibleDescription);
                var title = hasPath ? new Rectangle(left, (int)(7 * scale), width, (int)(19 * scale)) : new Rectangle(left, 0, width, Height);
                TextRenderer.DrawText(g, text, rowFont, title, textColor, flags | TextFormatFlags.EndEllipsis);
                if (hasPath)
                    TextRenderer.DrawText(g, AccessibleDescription, detailFont,
                        new Rectangle(left, (int)(27 * scale), width, (int)(16 * scale)),
                        dark ? Color.FromArgb(170, 190, 180) : Color.FromArgb(100, 115, 107), flags | TextFormatFlags.PathEllipsis);
            }

            protected override bool IsInputKey(Keys keyData)
            {
                switch (keyData & Keys.KeyCode)
                {
                    case Keys.Up: case Keys.Down: case Keys.Home: case Keys.End: case Keys.Escape: return true;
                    default: return base.IsInputKey(keyData);
                }
            }

            protected override void OnKeyDown(KeyEventArgs e)
            {
                base.OnKeyDown(e);
                if (e.KeyCode == Keys.Space)
                { e.Handled = true; e.SuppressKeyPress = true; return; }
                if (e.KeyCode == Keys.Enter)
                { e.Handled = true; e.SuppressKeyPress = true; RaiseChosen(); return; }
                if (e.KeyCode == Keys.Escape)
                { e.Handled = true; e.SuppressKeyPress = true; CloseRequested?.Invoke(); return; }
                if (e.KeyCode == Keys.Up || e.KeyCode == Keys.Down || e.KeyCode == Keys.Home || e.KeyCode == Keys.End)
                {
                    var siblings = Parent == null ? new LogPickerTile[0] : Parent.Controls.OfType<LogPickerTile>().ToArray();
                    int index = Array.IndexOf(siblings, this);
                    if (index >= 0 && siblings.Length > 1)
                    {
                        int next = e.KeyCode == Keys.Home ? 0 : e.KeyCode == Keys.End ? siblings.Length - 1
                            : Math.Max(0, Math.Min(siblings.Length - 1, index + (e.KeyCode == Keys.Up ? -1 : 1)));
                        (Parent as ScrollableControl)?.ScrollControlIntoView(siblings[next]);
                        siblings[next].Focus();
                        e.Handled = true; e.SuppressKeyPress = true;
                    }
                }
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing) { rowFont.Dispose(); detailFont.Dispose(); }
                base.Dispose(disposing);
            }
        }

        private sealed class LogPickerSurface : Panel
        {
            private Color edge;
            public int Radius = 14;
            public LogPickerSurface()
            {
                BorderStyle = BorderStyle.None;
                Padding = new Padding(6);
                SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer
                    | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            }
            public void SetTheme(bool dark)
            {
                BackColor = SurfaceColor(dark);
                edge = dark ? Color.FromArgb(60, 86, 73) : Color.FromArgb(241, 242, 241);
                ApplyRoundedRegion();
                Invalidate();
            }
            public static Color SurfaceColor(bool dark) => dark ? Color.FromArgb(27, 48, 43) : Color.White;
            internal static GraphicsPath RoundedPath(RectangleF rect, float radius)
            {
                var path = new GraphicsPath();
                float d = Math.Max(1, Math.Min(radius * 2, Math.Min(rect.Width, rect.Height)));
                path.AddArc(rect.X, rect.Y, d, d, 180, 90);
                path.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);
                path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
                path.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);
                path.CloseFigure();
                return path;
            }
            private void ApplyRoundedRegion()
            {
                if (Width <= 0 || Height <= 0) return;
                using (var path = RoundedPath(new RectangleF(0, 0, Width, Height), Radius))
                {
                    var old = Region;
                    Region = new Region(path);
                    old?.Dispose();
                }
            }
            protected override void OnResize(EventArgs e)
            {
                base.OnResize(e);
                ApplyRoundedRegion();
            }
            protected override void OnPaintBackground(PaintEventArgs e)
            {
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                using (var path = RoundedPath(new RectangleF(0, 0, Width, Height), Radius))
                using (var fill = new SolidBrush(BackColor)) e.Graphics.FillPath(fill, path);
            }
            protected override void OnPaint(PaintEventArgs e)
            {
                base.OnPaint(e);
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                using (var path = RoundedPath(new RectangleF(.5f, .5f, Width - 1f, Height - 1f), Radius))
                using (var pen = new Pen(edge, 1f)) e.Graphics.DrawPath(pen, path);
            }
        }

        private sealed class PickerClickMessageFilter : IMessageFilter
        {
            private readonly BrowserHost host;
            public PickerClickMessageFilter(BrowserHost host) { this.host = host; }
            public bool PreFilterMessage(ref Message message)
            {
                if (message.Msg != 0x0201 && message.Msg != 0x0204 && message.Msg != 0x0207 && message.Msg != 0x020B)
                    return false;
                var panel = host.logPickerOverlay;
                if (panel == null || !panel.Visible) return false;
                Point point = host.owner.PointToClient(Control.MousePosition);
                if (!panel.Bounds.Contains(point) && !host.logPickerAnchor.Contains(point)) host.HideLogPickerOverlay(true);
                return false;
            }
        }
        internal BrowserHost(Form owner, WebView2 trusted, Action<string, Dictionary<string, object>> notify)
        {
            this.owner = owner; this.trusted = trusted; this.notify = notify;
            owner.Resize += OnOwnerResize;
            owner.Move += OnOwnerResize;
            owner.Deactivate += OnOwnerResize;
        }
        internal static bool Allowed(string value)
        {
            Uri uri;
            return Uri.TryCreate(value, UriKind.Absolute, out uri) &&
                (uri.Scheme == "https" || uri.Scheme == "http") &&
                !string.Equals(uri.Host.TrimEnd('.'), "mcl.local", StringComparison.OrdinalIgnoreCase) && string.IsNullOrEmpty(uri.UserInfo);
        }
        internal static bool IsOfficialFilePage(string value)
        {
            return TrustedHttps(value, out var uri) && IsCurseForgeSite(uri.Host)
                && System.Text.RegularExpressions.Regex.IsMatch(uri.AbsolutePath,
                    @"^/minecraft/mc-mods/[A-Za-z0-9_-]+/files/[1-9][0-9]*/?$");
        }
        private static bool TrustedHttps(string value, out Uri uri)
            => Uri.TryCreate(value, UriKind.Absolute, out uri) && uri.Scheme == "https"
                && uri.IsDefaultPort && string.IsNullOrEmpty(uri.UserInfo);
        private static bool IsCurseForgeSite(string host) => host == "www.curseforge.com" || host == "curseforge.com";
        internal static bool IsOfficialDownload(string value)
            => TrustedHttps(value, out var uri) && (IsCurseForgeSite(uri.Host)
                || uri.Host == "forgecdn.net" || uri.Host.EndsWith(".forgecdn.net", StringComparison.Ordinal));

        private void FinishDownload(ManualDownload request, string error = "", bool cancelled = false)
        {
            if (pendingDownload != request) return;
            pendingDownload = null;
            if (error != "" || cancelled)
            {
                try { request.Operation?.Cancel(); } catch { }
                try { if (request.Path != null) File.Delete(request.Path); } catch { }
                if (cancelled) request.Completion.TrySetResult("");
                else request.Completion.TrySetException(new IOException(error));
            }
            else
            {
                stagedBytes += request.Size;
                stagedFiles++;
                request.Completion.TrySetResult(request.Path);
            }
            Publish(error);
        }

        private void OnDownloadStarting(CoreWebView2 core, CoreWebView2DownloadStartingEventArgs args)
        {
            if (awaitingUpdateDownload)
            {
                StartQuarkTransfer(core, args);
                return;
            }
            var request = pendingDownload;
            var operation = args.DownloadOperation;
            if (request == null || request.Operation != null || !IsOfficialDownload(core.Source)
                || !IsOfficialDownload(operation.Uri)
                || !string.Equals(Path.GetExtension(args.ResultFilePath), ".jar", StringComparison.OrdinalIgnoreCase)
                || (operation.TotalBytesToReceive.HasValue && operation.TotalBytesToReceive.Value != (ulong)request.Size))
            {
                args.Cancel = true;
                Publish(request == null ? "普通网页下载请使用“外部打开”。" : "已拦截不匹配的下载，请在官方页面选择指定的 JAR。");
                return;
            }
            try
            {
                if (downloadDirectory == null)
                    downloadDirectory = Path.Combine(Path.GetTempPath(), "PEL-CurseForge-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(downloadDirectory);
                request.Path = Path.Combine(downloadDirectory, Guid.NewGuid().ToString("N") + ".jar");
                args.ResultFilePath = request.Path;
                args.Handled = true;
                request.Operation = operation;
                operation.BytesReceivedChanged += (s,e) =>
                {
                    if (pendingDownload != request) return;
                    if (operation.BytesReceived > request.Size)
                    { FinishDownload(request, "下载文件超过预期大小，已拦截。"); return; }
                    long now = ProgressClock.ElapsedMilliseconds;
                    if (now - request.LastProgressPublish >= 150 || operation.BytesReceived == request.Size)
                    { request.LastProgressPublish = now; Publish(); }
                };
                operation.StateChanged += async (s,e) =>
                {
                    if (pendingDownload != request) return;
                    if (operation.State == CoreWebView2DownloadState.Interrupted)
                        FinishDownload(request, "CurseForge 下载中断，可重试或用外部浏览器。");
                    else if (operation.State == CoreWebView2DownloadState.Completed)
                    {
                        request.Verifying = true;
                        Publish("下载完成，正在校验文件…");
                        try
                        {
                            await Task.Run(() => {
                                using (CurseForgeManual.OpenVerified(request.Path, request.Name, request.Size, request.Sha1)) { }
                            });
                            FinishDownload(request);
                        }
                        catch (Exception ex) { FinishDownload(request, ex.Message); }
                    }
                };
                Publish("正在下载并校验指定模组…");
            }
            catch (Exception ex) { args.Cancel = true; FinishDownload(request, ex.Message); }
        }

        private static bool IsQuarkSite(string value)
            => TrustedHttps(value, out var uri) && (uri.Host == "quark.cn"
                || uri.Host.EndsWith(".quark.cn", StringComparison.Ordinal));

        private static string QuarkShare(bool module) => module
            ? MultiplayerModuleBuildInfo.quarkShareUrl + "#/list/share" : LauncherUpdater.QuarkShareUrl;

        private static bool IsExpectedShare(string source, bool module)
        {
            var share = new Uri(QuarkShare(module));
            return TrustedHttps(source, out var uri) && uri.IsDefaultPort && uri.Host == share.Host
                && uri.AbsolutePath == share.AbsolutePath;
        }

        private static string ManualQuarkHint(bool module) => module
            ? "请在夸克页面仅勾选联机模块 ZIP，点击「下载」，或导入本地 ZIP。"
            : "请在 Peaceful Eco Launcher 文件夹内仅勾选启动器 EXE，点击「下载」，或导入本地更新包。";

        private object OpenQuarkShare(CoreWebView2 core, bool module, Dictionary<string, object> body)
        {
            // A saved preference alone or a stale confirmation cannot authorize clicks.
            bool automatic = Store.LoadSettings().QuarkAutoDownloadEnabled;
            if (!Equals(Json.Pick(body, "confirmQuarkSave"), automatic))
                throw new InvalidOperationException("夸克下载模式已更改，请重新发起下载。");
            if (!module && awaitingUpdateDownload && !downloadingModule) return LauncherUpdater.Status();
            if (pendingDownload != null || awaitingUpdateDownload || (module && Tasks.Busy))
                throw new InvalidOperationException("请先结束当前下载或安装任务");

            string moduleName = module ? MultiplayerService.QuarkModuleFileName() : null;
            if (!module) LauncherUpdater.BeginQuarkDownload();
            updateSize = module ? MultiplayerService.ModuleArchiveSize() : 0;
            quarkRecycle?.Dispose();
            quarkRecycle = null;
            recycleRequested = automatic && Equals(Json.Pick(body, "recycleQuarkCopy"), true);
            quarkHint = null;
            downloadingModule = module;
            awaitingUpdateDownload = true;
            int attempt = ++quarkAttempt;
            try
            {
                core.Navigate(QuarkShare(module));
                if (automatic) _ = AssistQuarkDownloadAsync(core, attempt, moduleName);
                else ReportQuarkWaiting(ManualQuarkHint(module));
            }
            catch
            {
                StopQuarkTransfer(module ? "无法打开夸克联机模块分享页" : "无法打开夸克更新页面");
                throw;
            }
            if (module) return new { ok = true };
            return LauncherUpdater.Status();
        }

        private async Task AssistQuarkDownloadAsync(CoreWebView2 core, int attempt, string moduleName)
        {
            bool module = moduleName != null;
            var share = QuarkShare(module);
            bool Active() => !disposed && awaitingUpdateDownload && downloadingModule == module
                && updateOperation == null && attempt == quarkAttempt && web?.CoreWebView2 == core;
            void Hint(string message)
            {
                if (message == quarkHint) return;
                ReportQuarkWaiting(message);
            }
            string manual = ManualQuarkHint(module);
            try
            {
                string script;
                using (var stream = typeof(BrowserHost).Assembly.GetManifestResourceStream("QuarkUpdateStep.js"))
                using (var reader = new StreamReader(stream)) script = reader.ReadToEnd();
                bool login = false, folder = false, selected = false, requested = false;
                long expectedBytes = module ? updateSize : LauncherUpdater.QuarkExpectedSize();
                var target = module ? new { fileName = moduleName } : null;
                string Step(bool prepare) => script + "(..." + Json.Stringify(new object[]
                    { share, login, folder, selected, expectedBytes, prepare, target }) + ")";
                var elapsed = Stopwatch.StartNew();
                long deadline = 20000;
                Hint(module ? "正在打开夸克分享页，查找联机模块 ZIP…" : "正在打开夸克分享页，查找启动器更新包…");
                while (Active() && elapsed.ElapsedMilliseconds < deadline && elapsed.ElapsedMilliseconds < 180000)
                {
                    await Task.Delay(500);
                    if (!Active()) return;
                    if (!wanted || !web.Visible || !IsExpectedShare(core.Source, module) || requested) continue;
                    var result = await core.ExecuteScriptAsync(Step(recycleRequested));
                    if (result == "\"prepare\"" && Active() && recycleRequested && wanted && web.Visible && IsExpectedShare(core.Source, module))
                    {
                        // Arm only around the automatic click. A manual download,
                        // login, repeated selection or unrelated save is not consent.
                        QuarkRecycle receipt = null;
                        try { receipt = quarkRecycle = new QuarkRecycle(core, share, moduleName); }
                        catch { /* Missing WebView support must not block the download. */ }
                        try
                        {
                            result = await core.ExecuteScriptAsync(Step(false));
                            if (result == "\"download\"") receipt?.ConfirmClick();
                        }
                        finally { if (result != "\"download\"") receipt?.Dispose(); }
                    }
                    if (!Active()) return;
                    switch (result)
                    {
                        case "\"login\"":
                            login = true;
                            goto case "\"prompt\"";
                        case "\"prompt\"":
                            deadline = elapsed.ElapsedMilliseconds + 20000;
                            Hint(module ? "请在夸克网页完成登录或验证，完成后将继续查找联机模块 ZIP。"
                                : "请在夸克网页完成登录或验证，完成后将继续查找更新包。");
                            break;
                        case "\"folder\"":
                            folder = true;
                            Hint(module ? "正在打开夸克分享页，查找联机模块 ZIP…" : "已打开分享文件夹，正在查找 PeacefulEcoLauncher.exe…");
                            break;
                        case "\"select\"": selected = true; break;
                        case "\"size-mismatch\"":
                            Hint(module ? "联机模块包大小与发布清单不一致，请下载分享中的原始 ZIP。"
                                : "分享文件大小与发布清单不符（应约为 " + (expectedBytes / 1048576d).ToString("0.00")
                                + " MiB），已暂停自动下载，避免重复转存。请等分享更新或导入对应的本地文件。");
                            return;
                        case "\"download\"":
                            // Do not repeat the click: it may save a new cloud copy.
                            requested = true;
                            deadline = elapsed.ElapsedMilliseconds + 10000;
                            Hint("已请求下载，等待夸克响应。若网页要求确认，请手动完成。");
                            break;
                        case "\"manual\"": Hint(manual); return;
                    }
                }
            }
            catch (Exception) { /* A navigation or page change can interrupt script execution. */ }
            if (Active())
            {
                quarkRecycle?.Dispose();
                Hint(manual);
            }
        }

        private void PublishBlockedNavigation(CoreWebView2 core, string destination)
        {
            quarkRecycle?.Dispose();
            if (awaitingUpdateDownload && updateOperation == null && IsQuarkSite(core.Source)
                && Uri.TryCreate(destination, UriKind.Absolute, out var uri)
                && uri.Scheme != "https" && uri.Scheme != "http" && uri.Scheme != "about")
            {
                ReportQuarkWaiting("已拦截夸克客户端唤起。请在当前页面选择网页下载，或选择「"
                    + (downloadingModule ? "导入联机 ZIP" : "导入更新包") + "」。");
                return;
            }
            Publish("此链接无法在内置浏览器中打开，仅支持 HTTP/HTTPS 网页。");
        }

        private void BlockExternalAppLaunches(CoreWebView2 view, CoreWebView2 reportSource)
        {
            view.LaunchingExternalUriScheme += (s, e) =>
            {
                e.Cancel = true;
                PublishBlockedNavigation(reportSource, e.Uri);
            };
        }

        private void StopQuarkTransfer(string reason)
        {
            quarkRecycle?.Dispose();
            if (!awaitingUpdateDownload) return;
            awaitingUpdateDownload = false;
            quarkAttempt++;
            quarkRecycle = null;
            recycleRequested = false;
            quarkHint = null;
            var operation = updateOperation;
            updateOperation = null;
            var module = moduleDownload;
            moduleDownload = null;
            bool wasModule = downloadingModule;
            downloadingModule = false;
            try { operation?.Cancel(); } catch { }
            LauncherUpdater.TryRemovePackage(updatePath);
            updatePath = null;
            updatePopup?.Close();
            if (wasModule)
            {
                if (module?.Worker.IsCompleted == false) module.Archive.TrySetException(new IOException(reason));
            }
            else LauncherUpdater.ReportQuarkInterrupted(reason);
            Publish(reason);
        }

        private void ReportQuarkWaiting(string reason)
        {
            quarkHint = reason;
            if (!downloadingModule) LauncherUpdater.ReportQuarkWaiting(reason);
            Publish(reason);
        }

        private async Task OpenQuarkPopupAsync(CoreWebView2 opener, CoreWebView2NewWindowRequestedEventArgs args)
        {
            // Preserve the site's actual window.open context (including POST/blob
            // preparation). Navigating the opener to the URL drops that context.
            using (args.GetDeferral())
            {
                if (updatePopup != null) { args.Handled = true; return; }
                var popup = new Form { Text = downloadingModule ? "PEL · 夸克联机模块下载" : "PEL · 夸克更新下载", Width = 840, Height = 620,
                    StartPosition = FormStartPosition.CenterParent, ShowInTaskbar = false };
                updatePopup = popup;
                var view = new WebView2 { Dock = DockStyle.Fill };
                popup.Controls.Add(view);
                popup.FormClosing += (s,e) =>
                {
                    if (updateOperation != null && !disposed) { e.Cancel = true; popup.Hide(); }
                };
                popup.FormClosed += (s,e) => { if (updatePopup == popup) updatePopup = null; };
                try
                {
                    popup.Show(owner);
                    var options = opener.Environment.CreateCoreWebView2ControllerOptions();
                    options.ProfileName = opener.Profile.ProfileName;
                    options.IsInPrivateModeEnabled = opener.Profile.IsInPrivateModeEnabled;
                    await view.EnsureCoreWebView2Async(opener.Environment, options);
                    if (!awaitingUpdateDownload || popup.IsDisposed || disposed)
                    { args.Handled = true; if (!popup.IsDisposed) popup.Close(); return; }
                    var core = view.CoreWebView2;
                    core.Settings.IsWebMessageEnabled = false;
                    // A popup is a separate WebView2; it doesn't inherit the opener's external-protocol handler.
                    BlockExternalAppLaunches(core, opener);
                    core.NavigationStarting += (s,e) =>
                    {
                        if (!Allowed(e.Uri) && e.Uri != "about:blank"
                            && !IsQuarkBlob(e.Uri))
                        { e.Cancel = true; PublishBlockedNavigation(opener, e.Uri); }
                    };
                    core.FrameNavigationStarting += (s,e) =>
                    {
                        if (!Allowed(e.Uri) && e.Uri != "about:blank" && e.Uri != "about:srcdoc" && !IsQuarkBlob(e.Uri))
                        { e.Cancel = true; PublishBlockedNavigation(opener, e.Uri); }
                    };
                    core.NewWindowRequested += (s,e) => { e.Handled = true; PublishBlockedNavigation(opener, e.Uri); };
                    core.PermissionRequested += (s,e) => e.State = CoreWebView2PermissionState.Deny;
                    args.NewWindow = core;
                    core.AddWebResourceRequestedFilter("*://mcl.local/*", CoreWebView2WebResourceContext.All);
                    core.WebResourceRequested += (s,e) => e.Response = opener.Environment.CreateWebResourceResponse(null, 403, "Forbidden", "");
                    core.DownloadStarting += (s,e) =>
                    {
                        // A blank or CDN popup may legitimately initiate the transfer;
                        // the transaction was opened by Quark and still uses the pinned digest.
                        if (awaitingUpdateDownload) StartQuarkTransfer(opener, e, popup);
                        else e.Cancel = true;
                    };
                }
                catch (Exception ex)
                {
                    args.Handled = true;
                    if (!popup.IsDisposed) popup.Close();
                    ReportQuarkWaiting("无法打开夸克下载弹窗，请刷新分享页重试或导入本地文件。");
                    Geode.Core.Log.Warn("[updater] 夸克下载弹窗初始化失败：" + ex.GetType().Name);
                }
            }
        }

        private static bool IsQuarkBlob(string uri) => uri != null
            && uri.StartsWith("blob:", StringComparison.OrdinalIgnoreCase) && IsQuarkSite(uri.Substring(5));

        private void StartQuarkTransfer(CoreWebView2 core, CoreWebView2DownloadStartingEventArgs args, Form popup = null)
        {
            if (updateOperation != null || popup != null || !IsExpectedShare(core.Source, downloadingModule)) quarkRecycle?.Dispose();
            var operation = args.DownloadOperation;
            ulong reportedTotal = operation.TotalBytesToReceive ?? 0;
            // Quark can redirect file delivery to a CDN. The page must be Quark;
            // the response is untrusted until the GitHub digest and version match.
            if (updateOperation != null)
            {
                args.Cancel = true;
                return;
            }
            if (!IsQuarkSite(core.Source) || (!TrustedHttps(operation.Uri, out _) && !IsQuarkBlob(operation.Uri)))
            {
                quarkRecycle?.Dispose();
                args.Cancel = true;
                ReportQuarkWaiting("内置浏览器拦截了非夸克页面或非 HTTPS 下载；请返回夸克重试，或下载后导入。");
                return;
            }
            if (!LauncherUpdater.UpdateTransferSizeAllowed(reportedTotal))
            {
                quarkRecycle?.Dispose();
                args.Cancel = true;
                const string reason = "夸克返回的文件超过 256 MB 更新包大小限制。";
                ReportQuarkWaiting(reason);
                return;
            }
            try
            {
                if (downloadingModule)
                {
                    long expected = MultiplayerService.ModuleArchiveSize(reportedTotal);
                    if (expected == 0)
                    {
                        quarkRecycle?.Dispose();
                        args.Cancel = true;
                        string reason = "夸克返回的文件（" + reportedTotal + " 字节）与发布清单不符。请选择分享中的原始联机模块 ZIP，不要把整个文件夹打包下载。";
                        Geode.Core.Log.Warn("[multiplayer] " + reason);
                        ReportQuarkWaiting(reason);
                        return;
                    }
                    // WebView can supply a generic suggested name. The final ZIP
                    // type and contents are authenticated by the pinned SHA-256.
                    var transfer = new MultiplayerService.ModuleDownload { ExpectedSize = expected,
                        MaxSize = reportedTotal != 0 ? expected : MultiplayerService.MaxModuleArchiveSize() };
                    try { MultiplayerService.EnqueueModuleInstall(null, transfer); }
                    catch (InvalidOperationException ex) { quarkRecycle?.Dispose(); args.Cancel = true; ReportQuarkWaiting(ex.Message); return; }
                    moduleDownload = transfer;
                    updatePath = Path.ChangeExtension(LauncherUpdater.NewDownloadPath(), ".zip");
                    reportedTotal = (ulong)expected;
                }
                else
                {
                    updatePath = LauncherUpdater.NewDownloadPath();
                }
                quarkRecycle?.BindDownload();
                args.ResultFilePath = updatePath;
                args.Handled = true;
                updateOperation = operation;
                quarkHint = null;
                // CDN byte counts are for display only. Authenticity is checked
                // against the trusted SHA-256 and product version after download.
                updateSize = (long)reportedTotal;
                updateBytes = 0;
                operation.BytesReceivedChanged += (s,e) =>
                {
                    if (updateOperation != operation) return;
                    try { updateBytes = operation.BytesReceived; }
                    catch (System.Runtime.InteropServices.COMException) { }
                    catch (InvalidOperationException) { }
                };
                var path = updatePath;
                // Do not change WebView visibility or navigate the host while the
                // synchronous DownloadStarting callback is still on the stack.
                owner.BeginInvoke((MethodInvoker)delegate
                {
                    if (disposed || updateOperation != operation) return;
                    bool isModule = moduleDownload != null;
                    if (!isModule) LauncherUpdater.ReportQuarkProgress(0, updateSize);
                    Geode.Core.Log.Info((isModule ? "[multiplayer]" : "[updater]") + " 夸克浏览器开始下载；total=" + updateSize);
                    _ = WatchUpdateDownloadAsync(operation, path, popup);
                    if (popup != null && !popup.IsDisposed) popup.Hide();
                    notify(isModule ? "pel-multiplayer-download-started" : "pel-launcher-update-started", new Dictionary<string, object>());
                });
            }
            catch (Exception ex) { args.Cancel = true; StopQuarkTransfer(ex.Message); }
        }

        private async Task WatchUpdateDownloadAsync(CoreWebView2DownloadOperation operation, string path, Form popup)
        {
            var module = moduleDownload;
            long lastChange = ProgressClock.ElapsedMilliseconds;
            long lastFileLength = -1;
            long lastBytesSeen = 0;
            while (updateOperation == operation && !disposed)
            {
                await Task.Delay(500);
                if (updateOperation != operation || disposed) return;
                if (module?.Worker.IsCompleted == true)
                { StopQuarkTransfer("联机模块下载任务已结束"); return; }
                // Never synchronously query the hidden WebView2 download on the
                // UI thread. Its COM call can stall the launcher message pump.
                var disk = await Task.Run(() => ReadUpdateDownloadFiles(path));
                if (updateOperation != operation || disposed) return;
                long now = ProgressClock.ElapsedMilliseconds;
                long length = disk.FinalLength;
                long bytesSeen = Math.Max(updateBytes, Math.Max(disk.Written, length));
                if (length != lastFileLength || bytesSeen != lastBytesSeen)
                { lastFileLength = length; lastBytesSeen = bytesSeen; lastChange = now; }
                if (bytesSeen > 0 && !LauncherUpdater.UpdateSizeAllowed(bytesSeen))
                { StopQuarkTransfer("下载文件超过更新包大小限制"); return; }
                if (module != null && bytesSeen > module.MaxSize)
                { StopQuarkTransfer("联机模块下载超过发布清单大小"); return; }

                if (updateSize > 0 && bytesSeen > updateSize) updateSize = 0;
                long quiet = now - lastChange;
                // The destination is a unique final name, not Chromium's partial
                // file. Require no writer and always verify the trusted SHA-256.
                if (UpdateDownloadCanVerify(length, disk.PartialExists, quiet))
                {
                    updateOperation = null; updatePath = null; awaitingUpdateDownload = false;
                    var receipt = quarkRecycle;
                    bool shouldRecycle = recycleRequested;
                    recycleRequested = false;
                    moduleDownload = null; downloadingModule = false;
                    Geode.Core.Log.Info((module != null ? "[multiplayer]" : "[updater]") + " 夸克文件进入校验；bytes=" + length + "；completion=disk");
                    try
                    {
                        if (module != null)
                        {
                            await FinishModuleDownloadAsync(module, path, receipt, shouldRecycle);
                        }
                        else
                        {
                            LauncherUpdater.ReportQuarkProgress(length, length);
                            // No WebView calls until the local package is verified.
                            if (shouldRecycle)
                                await LauncherUpdater.StageAsync(path, true, verified => receipt == null
                                    ? Task.FromResult("未确认本次新副本，已跳过网盘清理。")
                                    : receipt.AfterVerificationAsync(verified));
                            else await LauncherUpdater.VerifyAndStageAsync(path, true);
                        }
                    }
                    catch (Exception ex)
                    {
                        module?.Archive.TrySetException(ex);
                        Geode.Core.Log.Warn((module == null ? "[updater]" : "[multiplayer]") + " 未能准备自动安装：" + ex.Message);
                    }
                    finally
                    {
                        receipt?.Dispose();
                        if (quarkRecycle == receipt) quarkRecycle = null;
                        LauncherUpdater.TryRemovePackage(path);
                        if (popup != null && !popup.IsDisposed) popup.Close();
                    }
                    return;
                }
                if (quiet >= 90000)
                { StopQuarkTransfer("夸克下载 90 秒没有进展，未收到可校验的完整更新包"); return; }
                if (module != null) Interlocked.Exchange(ref module.Bytes, bytesSeen);
                else LauncherUpdater.ReportQuarkProgress(bytesSeen, updateSize,
                    disk.FinalExists ? "浏览器已生成文件，正在等待文件可读并校验…"
                    : quiet >= 12000 ? "夸克暂时没有传来新数据，仍在等待下载恢复…" : null);
            }
        }

        private async Task FinishModuleDownloadAsync(MultiplayerService.ModuleDownload module, string path,
            QuarkRecycle receipt, bool shouldRecycle)
        {
            // Keep the exact ZIP read-only from handoff through the optional
            // fingerprint. A failed extra lock may skip cleanup, not installation.
            FileStream hold = null;
            if (shouldRecycle && receipt != null)
            {
                try { hold = File.OpenRead(path); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            using (hold)
            {
                if (!module.Archive.TrySetResult(path)) return;
                var result = await module.Worker;
                if (disposed || !shouldRecycle || result.State != "done") return;
                string message = QuarkRecycle.Skipped;
                if (module.VerifiedQuarkInstall && hold != null && receipt == quarkRecycle)
                {
                    // Worker runs in the background. WebView2 must only be used
                    // back on the UI thread, after the installer released its lock.
                    try { message = await receipt.AfterVerificationAsync(path); }
                    catch { message = "未能确认夸克回收结果。"; }
                }
                Geode.Core.Log.Info("[multiplayer] " + message);
                if (!disposed) notify("pel-multiplayer-recycle", new Dictionary<string, object> { { "message", message } });
            }
        }

        internal static bool UpdateDownloadCanVerify(long finalLength, bool partialExists, long quietMs)
        {
            // A stable, readable final file (not a partial) can be verified even
            // when WebView2 never reports completion or supplies a total size.
            return finalLength > 0 && !partialExists && quietMs >= 1500;
        }

        private static (long Written, long FinalLength, bool FinalExists, bool PartialExists) ReadUpdateDownloadFiles(string path)
        {
            // The browser can stop emitting progress when hidden. Read only files
            // belonging to this transaction, never another browser download.
            long partial = UpdateFileLength(path + ".crdownload");
            long reportedFinalLength = UpdateFileLength(path);
            return (Math.Max(partial, reportedFinalLength), ReadFinishedUpdateLength(path), reportedFinalLength >= 0, partial >= 0);
        }

        private static long UpdateFileLength(string path)
        {
            try { return new FileInfo(path).Length; }
            catch (IOException) { return -1; }
            catch (UnauthorizedAccessException) { return -1; }
        }

        internal static long ReadFinishedUpdateLength(string path)
        {
            try
            {
                // Other readers (e.g. browser/antivirus scanning) are harmless.
                // Still deny writers, just as VerifyAndStageAsync does.
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                    return stream.Length;
            }
            catch (IOException) { return -1; }
            catch (UnauthorizedAccessException) { return -1; }
        }
        private void Publish(string error = "")
        {
            if (disposed) return;
            var core = web == null ? null : web.CoreWebView2;
            notify("pel-browser-state", new Dictionary<string, object> {
                { "url", core == null ? Home : core.Source }, { "back", core != null && core.CanGoBack },
                { "forward", core != null && core.CanGoForward }, { "error", error },
                { "flashState", flashState }, { "flashBytes", flashBytes }, { "flashTotal", RufflePackage.Size },
                { "downloadPending", pendingDownload != null }, { "downloadName", pendingDownload?.Name ?? "" },
                { "downloadBytes", pendingDownload?.Operation == null ? 0L : pendingDownload.Operation.BytesReceived },
                { "downloadTotal", pendingDownload?.Size ?? 0L }, { "downloadVerifying", pendingDownload?.Verifying ?? false },
                { "updatePending", awaitingUpdateDownload && !downloadingModule }, { "updateDownloading", updateOperation != null && !downloadingModule },
                { "updateHint", quarkHint ?? "" },
                { "modulePending", downloadingModule }, { "moduleDownloading", moduleDownload != null },
                { "updateBytes", updateOperation == null ? 0L : updateBytes },
                { "updateTotal", updateSize }
            });
        }

        private void EnsureLogPickerOverlay()
        {
            if (logPickerOverlay != null) return;
            logPickerOverlay = new LogPickerSurface { Visible = false, TabStop = false };
            logPickerOptions = new FlowLayoutPanel { AutoScroll = true, FlowDirection = FlowDirection.TopDown,
                WrapContents = false, Margin = Padding.Empty, TabStop = false, AccessibleRole = AccessibleRole.List };
            logPickerOverlay.Controls.Add(logPickerOptions);
            logPickerOverlay.Resize += (s,e) => LayoutLogPickerOverlay();
            logPickerOptions.SizeChanged += (s,e) => LayoutLogPickerTiles();
            logPickerOverlay.Leave += (s,e) => owner.BeginInvoke((Action)(() =>
            {
                // The trigger handles its own toggle; don't close it before its click arrives.
                if (Control.MouseButtons != MouseButtons.None
                    && logPickerAnchor.Contains(owner.PointToClient(Control.MousePosition))) return;
                if (!disposed && logPickerOverlay.Visible && !logPickerOverlay.ContainsFocus)
                    HideLogPickerOverlay(true);
            }));
            logPickerAnimation = new System.Windows.Forms.Timer { Interval = 15 };
            logPickerAnimation.Tick += (s,e) => UpdateLogPickerFrame();
            owner.Controls.Add(logPickerOverlay);
            LayoutLogPickerOverlay();
        }

        private void LayoutLogPickerOverlay()
        {
            if (logPickerOverlay == null) return;
            int width = logPickerOverlay.ClientSize.Width - logPickerOverlay.Padding.Horizontal;
            int height = logPickerOverlay.ClientSize.Height - logPickerOverlay.Padding.Vertical;
            int left = logPickerOverlay.Padding.Left;
            int top = logPickerOverlay.Padding.Top;
            SetBoundsIfChanged(logPickerOptions, new Rectangle(left, top, Math.Max(0, width), Math.Max(0, height)));
        }

        private static void SetBoundsIfChanged(Control control, Rectangle bounds)
        {
            if (control != null && control.Bounds != bounds) control.Bounds = bounds;
        }

        private void LayoutLogPickerTiles()
        {
            if (logPickerOptions == null) return;
            bool scrolls = logPickerOptions.Controls.Cast<Control>().Sum(tile => tile.Height) > logPickerOptions.Height;
            int tileWidth = Math.Max(1, logPickerOptions.Width - (scrolls ? SystemInformation.VerticalScrollBarWidth : 0));
            foreach (LogPickerTile tile in logPickerOptions.Controls.OfType<LogPickerTile>())
                if (tile.Width != tileWidth) tile.Width = tileWidth;
        }

        private void ApplyLogPickerTheme()
        {
            if (logPickerOverlay == null) return;
            var surface = logPickerOverlay as LogPickerSurface;
            if (surface != null) surface.SetTheme(logPickerDark);
            logPickerOverlay.ForeColor = logPickerDark ? Color.FromArgb(218, 235, 225) : Color.FromArgb(48, 75, 64);
            logPickerOptions.BackColor = LogPickerSurface.SurfaceColor(logPickerDark);
            foreach (LogPickerTile tile in logPickerOptions.Controls.OfType<LogPickerTile>())
                tile.SetTheme(logPickerDark, tile.VersionKey == logPickerSelectedKey);
        }

        private void ShowLogPicker(Dictionary<string, object> body)
        {
            if (!Json.Bool(Json.Pick(body, "open")))
            {
                HideLogPickerOverlay(false);
                return;
            }
            double viewportWidth = Math.Max(1, Json.Long(Json.Pick(body, "viewportWidth"), 1));
            double scale = trusted.ClientSize.Width / viewportWidth;
            if (scale <= 0) { HideLogPickerOverlay(true); return; }
            int Px(string key) => (int)Math.Round(Json.Long(Json.Pick(body, key)) * scale);
            var requested = new Rectangle(trusted.Left + Px("x"), trusted.Top + Px("y"), Px("width"), Px("height"));
            var safe = Rectangle.Intersect(owner.ClientRectangle, requested);
            if (safe.Width <= 0 || safe.Height <= 0) { HideLogPickerOverlay(true); return; }
            logPickerAnchor = new Rectangle(trusted.Left + Px("anchorX"), trusted.Top + Px("anchorY"),
                Px("anchorWidth"), Px("anchorHeight"));
            EnsureLogPickerOverlay();
            bool scaleChanged = Math.Abs(logPickerScale - scale) > .005;
            if (scaleChanged || logPickerShadow == null)
            {
                logPickerScale = scale;
                var surface = (LogPickerSurface)logPickerOverlay;
                surface.Radius = Math.Max(1, (int)Math.Round(14 * scale));
                surface.Padding = new Padding(Math.Max(1, (int)Math.Round(6 * scale)));
                logPickerShadow?.Dispose();
                logPickerShadow = new WindowPlate(surface.Radius, Math.Max(4, (int)Math.Round(24 * scale)), popupShadow: true);
                logPickerShadow.EnsureCreated(owner.Handle);
            }
            bool wasVisible = logPickerOverlay.Visible;
            bool nextDark = Json.Str(Json.Pick(body, "theme")) == "dark";
            string previousSelectedKey = logPickerSelectedKey;
            bool themeChanged = logPickerDark != nextDark;
            logPickerDark = nextDark;
            logPickerSelectedKey = Json.Str(Json.Pick(body, "selectedKey"), "");
            bool selectionChanged = !string.Equals(previousSelectedKey, logPickerSelectedKey, StringComparison.Ordinal);
            var items = Json.Arr(Json.Pick(body, "items")).Select(Json.Obj).Where(item => item != null).ToList();
            if (items.Count == 0) { HideLogPickerOverlay(false); return; }

            // Resize/scroll updates may reposition an already-open native picker.
            // Reuse its controls when the data is identical instead of disposing
            // and recreating every tile for each WebView2 layout message.
            string itemsSignature = Json.Stringify(items.Select(item => new[] {
                Json.Str(Json.Pick(item, "key")), Json.Str(Json.Pick(item, "label")), Json.Str(Json.Pick(item, "gameDir"))
            }).ToArray());
            bool itemsChanged = scaleChanged || !string.Equals(logPickerItemsSignature, itemsSignature, StringComparison.Ordinal);

            if (itemsChanged)
            {
                logPickerOptions.SuspendLayout();
                foreach (Control child in logPickerOptions.Controls.Cast<Control>().ToArray())
                { logPickerOptions.Controls.Remove(child); child.Dispose(); }
                foreach (var item in items)
                {
                    string key = Json.Str(Json.Pick(item, "key"), "");
                    string label = Json.Str(Json.Pick(item, "label"), "");
                    string gameDir = Json.Str(Json.Pick(item, "gameDir"), "");
                    var tile = new LogPickerTile(key, label, gameDir, scale, logPickerDark, key == logPickerSelectedKey);
                    tile.Chosen = SelectLogPickerOverlay;
                    tile.CloseRequested = () => HideLogPickerOverlay(true, true);
                    logPickerOptions.Controls.Add(tile);
                }
                logPickerOptions.ResumeLayout(true);
                logPickerItemsSignature = itemsSignature;
                LayoutLogPickerTiles();
            }
            if (itemsChanged || themeChanged) ApplyLogPickerTheme();
            else if (selectionChanged)
                foreach (LogPickerTile tile in logPickerOptions.Controls.OfType<LogPickerTile>())
                    if (tile.VersionKey == previousSelectedKey || tile.VersionKey == logPickerSelectedKey)
                        tile.SetTheme(logPickerDark, tile.VersionKey == logPickerSelectedKey);

            logPickerBounds = safe;
            logPickerShadow.SetDarkTheme(logPickerDark);
            if (!wasVisible && !Json.Bool(Json.Pick(body, "reduceMotion")) && SystemInformation.IsMenuAnimationEnabled)
            {
                logPickerClock.Restart();
                logPickerAnimation.Start();
            }
            UpdateLogPickerFrame();
            if (!logPickerOverlay.Visible) logPickerOverlay.Visible = true;
            if (owner.Controls.GetChildIndex(logPickerOverlay) != 0) logPickerOverlay.BringToFront();
            if (!wasVisible || itemsChanged)
            {
                var selectedTile = logPickerOptions.Controls.OfType<LogPickerTile>()
                    .FirstOrDefault(tile => tile.VersionKey == logPickerSelectedKey)
                    ?? logPickerOptions.Controls.OfType<LogPickerTile>().FirstOrDefault();
                if (selectedTile != null)
                {
                    logPickerOptions.ScrollControlIntoView(selectedTile);
                    selectedTile.Focus();
                }
            }
            if (logPickerMessageFilter == null) logPickerMessageFilter = new PickerClickMessageFilter(this);
            if (!logPickerFilterAttached)
            {
                Application.AddMessageFilter(logPickerMessageFilter);
                logPickerFilterAttached = true;
            }
        }

        private void UpdateLogPickerFrame()
        {
            // Only move the launcher-owned popup; the webpage and its HWND stay in place.
            double t = logPickerClock.IsRunning ? Math.Min(1, logPickerClock.Elapsed.TotalMilliseconds / 145) : 1;
            double eased = 1 - Math.Pow(1 - t, 3);
            var frame = logPickerBounds;
            int offset = (int)Math.Round(7 * logPickerScale * (1 - eased));
            frame.Offset(0, frame.Top >= logPickerAnchor.Bottom ? -offset : offset);
            SetBoundsIfChanged(logPickerOverlay, frame);
            logPickerShadow.Sync(owner.Handle, owner.RectangleToScreen(frame), true, (byte)Math.Round(255 * eased));
            if (t >= 1)
            {
                logPickerAnimation.Stop();
                logPickerClock.Reset();
            }
        }

        private void SelectLogPickerOverlay(string key)
        {
            HideLogPickerOverlay(true);
            notify("pel-browser-log-version-selected", new Dictionary<string, object> { { "key", key } });
        }

        private void HideLogPickerOverlay(bool notifyClosed, bool restoreFocus = false)
        {
            logPickerAnimation?.Stop();
            logPickerClock.Reset();
            logPickerShadow?.Hide();
            if (logPickerOverlay == null || !logPickerOverlay.Visible)
            {
                if (logPickerFilterAttached && logPickerMessageFilter != null)
                { Application.RemoveMessageFilter(logPickerMessageFilter); logPickerFilterAttached = false; }
                return;
            }
            logPickerOverlay.Visible = false;
            if (logPickerFilterAttached && logPickerMessageFilter != null)
            { Application.RemoveMessageFilter(logPickerMessageFilter); logPickerFilterAttached = false; }
            if (notifyClosed)
                notify("pel-browser-log-picker-closed", new Dictionary<string, object> { { "restoreFocus", restoreFocus } });
        }

        private void OnOwnerResize(object sender, EventArgs e)
        {
            HideLogPickerOverlay(true);
            SyncBrowserMemoryTarget();
        }

        private void SyncBrowserMemoryTarget()
        {
            // Hidden pages may still be handling downloads; do not suspend them.
            if (disposed || web == null || web.IsDisposed || web.CoreWebView2 == null) return;
            bool active = web.Visible && owner.WindowState != FormWindowState.Minimized;
            if (browserActive == active) return;
            MainForm.SetWebViewMemoryTarget(web, active);
            browserActive = active;
        }

        private void ApplyLayout()
        {
            if (web == null || disposed) return;
            if (web.Bounds != bounds) web.Bounds = bounds;
            bool shouldBeVisible = wanted && owner.WindowState != FormWindowState.Minimized
                && bounds.Width > 0 && bounds.Height > 0;
            bool visibilityChanged = web.Visible != shouldBeVisible;
            if (visibilityChanged) web.Visible = shouldBeVisible;
            SyncBrowserMemoryTarget();
            if (!shouldBeVisible) HideLogPickerOverlay(true);
            else if (visibilityChanged)
            {
                // z-order changes can repaint native child HWNDs; do this only
                // when the browser actually becomes visible, not on each layout frame.
                web.BringToFront();
                if (logPickerOverlay?.Visible == true) logPickerOverlay.BringToFront();
            }
            if (!hasAppliedTheme || appliedDark != dark)
            {
                web.DefaultBackgroundColor = dark ? Color.FromArgb(20,35,34) : Color.FromArgb(247,251,248);
                appliedDark = dark;
                hasAppliedTheme = true;
            }
            var core = web.CoreWebView2;
            if (core != null && (!hasAppliedProfileTheme || appliedProfileDark != dark))
            {
                core.Profile.PreferredColorScheme = dark
                    ? CoreWebView2PreferredColorScheme.Dark : CoreWebView2PreferredColorScheme.Light;
                appliedProfileDark = dark;
                hasAppliedProfileTheme = true;
            }
        }
        private async Task Initialize()
        {
            try
            {
                web = new WebView2 { Visible = false };
                browserActive = null;
                owner.Controls.Add(web);
                WebViewPaths.CaptureAndClearEnvironmentOverrides(Distribution.Root);
                if (WebViewPaths.RegistryAdditionalArgumentsOverrideUserDataFolder())
                    throw new InvalidOperationException("WebView2 组策略 AdditionalBrowserArguments 含 --user-data-dir，与用户数据目录冲突。");
                var legacyProfiles = new[]
                {
                    Path.Combine(Distribution.UserDataRoot, "WebView2", "legacy-browser"),
                    Path.Combine(Store.AppDir, "browser-profile"),
                    Path.Combine(Distribution.Root, "browser-profile")
                };
                string policyUserData = WebViewPaths.GetRegistryPolicyOverride("UserDataFolder");
                bool sharedPolicyProfile = !string.IsNullOrWhiteSpace(policyUserData);
                string runtimeFolder = WebViewPaths.BrowserExecutableFolder;
                string browserProfileName = sharedPolicyProfile ? "PEL-Browser" : "Default";
                profilePath = sharedPolicyProfile
                    ? WebViewDiagnostics.SafePath(trusted.CoreWebView2.Environment.UserDataFolder)
                    : WebViewPaths.PrepareUserDataFolder(initializationFailures == 0
                        ? "browser" : "browser-recovery-" + Guid.NewGuid().ToString("N"), legacyProfiles,
                        message => Geode.Core.Log.Info(WebViewDiagnostics.SafeText("[webview2] " + message)));
                Geode.Core.Log.Info(WebViewDiagnostics.SafeText("[webview2] 内置浏览器诊断基线；" + WebViewDiagnostics.WindowsAndProcess
                    + ";accountKind=" + WebViewAccount.Current().Kind
                    + ";WebView2SDK=" + WebViewDiagnostics.SdkVersion + ";threadId=" + Thread.CurrentThread.ManagedThreadId
                    + ";invokeRequired=" + (owner.IsHandleCreated && owner.InvokeRequired)
                    + ";sharedPolicyProfile=" + sharedPolicyProfile
                    + ";UDF证据=" + WebViewDiagnostics.UserDataFolderEvidence(profilePath)));
                CoreWebView2Environment env;
                CoreWebView2ControllerOptions controllerOptions = null;
                if (sharedPolicyProfile)
                {
                    // The UserDataFolder policy overrides CreateAsync's requested folder. Reuse the
                    // already initialized main environment and an isolated named profile, rather
                    // than creating a second environment with potentially different arguments.
                    env = trusted.CoreWebView2.Environment;
                    try
                    {
                        controllerOptions = env.CreateCoreWebView2ControllerOptions();
                        controllerOptions.ProfileName = browserProfileName;
                    }
                    catch (Exception profileApiError) when (IsProfileApiUnavailable(profileApiError))
                    {
                        // Very old Evergreen runtimes may not expose multi-profile controller APIs.
                        // Reuse the exact main environment (never a second, differently configured
                        // Environment) and preserve legacy behavior with a clearly logged fallback.
                        controllerOptions = null;
                        browserProfileName = "Default (legacy-runtime fallback)";
                        Geode.Core.Log.Warn(WebViewDiagnostics.SafeText("[webview2] Runtime 不支持独立多 profile API；内置浏览器将临时复用主页默认 profile；HRESULT=0x"
                            + profileApiError.HResult.ToString("X8") + "；exception=" + WebViewDiagnostics.SafeException(profileApiError)));
                    }
                    Geode.Core.Log.Info(WebViewDiagnostics.SafeText("[webview2] 内置浏览器复用主页 Environment；同一策略 UDF 下使用 profile="
                        + browserProfileName + "；UDF=" + WebViewDiagnostics.SafePath(env.UserDataFolder) + "；runtime=" + env.BrowserVersionString));
                }
                else
                {
                    Geode.Core.Log.Info(WebViewDiagnostics.SafeText("[webview2] 内置浏览器 CreateAsync；browserExecutableFolder="
                        + (runtimeFolder == null ? "null（系统已安装 Runtime）" : WebViewDiagnostics.SafePath(runtimeFolder))
                        + "；userDataFolderArgument=" + WebViewDiagnostics.SafePath(profilePath)));
                    var createTimer = Stopwatch.StartNew();
                    try
                    {
                        env = await CoreWebView2Environment.CreateAsync(runtimeFolder, profilePath);
                        Geode.Core.Log.Info("[webview2] 内置浏览器 CreateAsync 成功；elapsedMs=" + createTimer.ElapsedMilliseconds);
                    }
                    catch (Exception createError)
                    {
                        Geode.Core.Log.Warn(WebViewDiagnostics.SafeText("[webview2] 内置浏览器 CreateAsync 失败；elapsedMs=" + createTimer.ElapsedMilliseconds
                            + "；HRESULT=0x" + createError.HResult.ToString("X8") + "；exception=" + WebViewDiagnostics.SafeException(createError)));
                        throw;
                    }
                    AttachEnvironmentEvents(env);
                }
                environment = env;
                if (sharedPolicyProfile) profilePath = env.UserDataFolder;
                string effectiveProfile = env.UserDataFolder;
                runtimeVersion = env.BrowserVersionString;
                runtimePathHint = runtimeFolder == null ? "系统已安装 Runtime（由 WebView2 Loader 选择）" : runtimeFolder;
                if (!WebViewPaths.IsWellFormedAbsoluteDirectory(effectiveProfile))
                    throw new InvalidOperationException("内置浏览器实际用户数据目录不是有效绝对路径：" + effectiveProfile);
                if (!sharedPolicyProfile && !string.Equals(profilePath, effectiveProfile, StringComparison.OrdinalIgnoreCase))
                    Geode.Core.Log.Warn(WebViewDiagnostics.SafeText("[webview2] 内置浏览器 UserDataFolder 被策略覆盖；argument="
                        + WebViewDiagnostics.SafePath(profilePath) + "；effective=" + WebViewDiagnostics.SafePath(effectiveProfile)));
                Geode.Core.Log.Info(WebViewDiagnostics.SafeText("[webview2] 内置浏览器环境就绪；runtime=" + runtimeVersion
                    + "；browserExecutableFolder=" + (runtimeFolder == null ? "null（系统已安装 Runtime）" : WebViewDiagnostics.SafePath(runtimeFolder))
                    + "；requestedUserDataFolder=" + WebViewDiagnostics.SafePath(profilePath)
                    + "；effectiveUserDataFolder=" + WebViewDiagnostics.SafePath(effectiveProfile)
                    + "；profileName=" + browserProfileName
                    + "；processes=" + WebViewDiagnostics.ProcessSnapshot(env)));
                if (disposed) return;
                var ensureTimer = Stopwatch.StartNew();
                try
                {
                    if (controllerOptions == null) await web.EnsureCoreWebView2Async(env);
                    else
                    {
                        try { await web.EnsureCoreWebView2Async(env, controllerOptions); }
                        catch (Exception profileApiError) when (IsProfileApiUnavailable(profileApiError))
                        {
                            Geode.Core.Log.Warn(WebViewDiagnostics.SafeText("[webview2] Runtime 拒绝 profile controller API；降级复用主页默认 profile；HRESULT=0x"
                                + profileApiError.HResult.ToString("X8") + "；exception=" + WebViewDiagnostics.SafeException(profileApiError)));
                            controllerOptions = null;
                            browserProfileName = "Default (legacy-runtime fallback)";
                            await web.EnsureCoreWebView2Async(env);
                        }
                    }
                    Geode.Core.Log.Info("[webview2] 内置浏览器 EnsureCoreWebView2Async 成功；elapsedMs=" + ensureTimer.ElapsedMilliseconds
                        + "；browserPid=" + (web.CoreWebView2 == null ? 0 : web.CoreWebView2.BrowserProcessId));
                }
                catch (Exception ensureError)
                {
                    Geode.Core.Log.Warn(WebViewDiagnostics.SafeText("[webview2] 内置浏览器 EnsureCoreWebView2Async 失败；elapsedMs=" + ensureTimer.ElapsedMilliseconds
                        + "；HRESULT=0x" + ensureError.HResult.ToString("X8")
                        + "；UDF证据=" + WebViewDiagnostics.UserDataFolderEvidence(effectiveProfile)
                        + "；processes=" + WebViewDiagnostics.ProcessSnapshot(env)
                        + "；exception=" + WebViewDiagnostics.SafeException(ensureError)));
                    throw;
                }
                if (disposed) return;
                web.MouseDown += (s,e) => HideLogPickerOverlay(true);
                web.Enter += (s,e) => HideLogPickerOverlay(true);
                var core = web.CoreWebView2;
                core.Settings.AreHostObjectsAllowed = false;
                core.Settings.IsWebMessageEnabled = false;
                core.Settings.AreDevToolsEnabled = false;
                await core.AddScriptToExecuteOnDocumentCreatedAsync(@"
document.addEventListener('selectstart', function(event) { event.stopImmediatePropagation(); }, true);
document.addEventListener('DOMContentLoaded', function() {
  var style = document.createElement('style');
  style.textContent = 'html,body,body *{-webkit-user-select:text!important;user-select:text!important}button,button *{-webkit-user-select:none!important;user-select:none!important}::selection{background:rgba(77,177,123,.45)!important}';
  (document.head || document.documentElement).appendChild(style);
});");
                if (disposed) return;
                core.NavigationStarting += (s,e) =>
                {
                    if (!Allowed(e.Uri) && !(awaitingUpdateDownload && IsQuarkSite(core.Source) && IsQuarkBlob(e.Uri)))
                    { e.Cancel = true; PublishBlockedNavigation(core, e.Uri); }
                    else if (pendingDownload != null && !IsOfficialDownload(e.Uri))
                    { e.Cancel = true; Publish("下载期间仅可访问 CurseForge；其他页面请使用外部浏览器。"); }
                    if (!e.Cancel) ResetFlash();
                };
                core.FrameNavigationStarting += (s,e) =>
                {
                    if (!Allowed(e.Uri) && e.Uri != "about:blank" && e.Uri != "about:srcdoc")
                    {
                        e.Cancel = true;
                        if (awaitingUpdateDownload) PublishBlockedNavigation(core, e.Uri);
                    }
                };
                core.AddWebResourceRequestedFilter("*://mcl.local/*", CoreWebView2WebResourceContext.All);
                core.WebResourceRequested += (s,e) =>
                {
                    // Fail closed for all matched requests except the stand-alone
                    // Flash runtime filter, which serves verified in-memory files.
                    if (!e.Request.Uri.StartsWith(FlashOrigin, StringComparison.Ordinal))
                        e.Response = env.CreateWebResourceResponse(null, 403, "Forbidden", "");
                };
                await AttachFlashAsync(core);
                if (disposed) return;
                core.NewWindowRequested += async (s,e) =>
                {
                    if (awaitingUpdateDownload && e.IsUserInitiated && IsQuarkSite(core.Source)
                        && (Allowed(e.Uri) || e.Uri == "about:blank" || IsQuarkBlob(e.Uri)))
                    { await OpenQuarkPopupAsync(core, e); return; }
                    e.Handled = true;
                    if (Allowed(e.Uri)) core.Navigate(e.Uri); else PublishBlockedNavigation(core, e.Uri);
                };
                BlockExternalAppLaunches(core, core);
                core.PermissionRequested += (s,e) => { e.State = CoreWebView2PermissionState.Deny; };
                core.DownloadStarting += (s,e) => OnDownloadStarting(core, e);
                core.HistoryChanged += (s,e) => Publish();
                core.SourceChanged += (s,e) => Publish();
                core.NavigationCompleted += (s,e) => Publish(e.IsSuccess ? "" : "网页加载失败：" + e.WebErrorStatus + "。可刷新或使用外部浏览器打开。");
                core.ProcessFailed += (s,e) =>
                {
                    Geode.Core.Log.Error(WebViewDiagnostics.SafeText("[webview2] 内置浏览器 ProcessFailed；kind=" + e.ProcessFailedKind
                        + "；reason=" + e.Reason + "；description=" + e.ProcessDescription + "；exitCode=" + e.ExitCode
                        + "；failureModule=" + (string.IsNullOrWhiteSpace(e.FailureSourceModulePath) ? "(none)" : WebViewDiagnostics.SafePath(e.FailureSourceModulePath))
                        + "；browserPid=" + core.BrowserProcessId + "；runtime=" + runtimeVersion
                        + "；runtimePath=" + WebViewDiagnostics.SafePath(runtimePathHint)
                        + "；userDataFolder=" + WebViewDiagnostics.SafePath(profilePath)
                        + "；profileName=" + core.Profile.ProfileName + "；processes=" + WebViewDiagnostics.ProcessSnapshot(environment)));
                    if (pendingDownload != null) FinishDownload(pendingDownload, "内置网页进程异常，请使用外部浏览器。");
                    StopQuarkTransfer("内置浏览器进程异常");
                    wanted = false; ApplyLayout(); Publish("网页进程异常，请重新打开启动器或使用外部浏览器。");
                };
                Geode.Core.Log.Info(WebViewDiagnostics.SafeText("[webview2] 内置浏览器 Controller 已建立；browserPid=" + core.BrowserProcessId
                    + "；runtime=" + runtimeVersion + "；runtimePath=" + WebViewDiagnostics.SafePath(runtimePathHint)
                    + "；userDataFolder=" + WebViewDiagnostics.SafePath(profilePath) + "；profileName=" + core.Profile.ProfileName
                    + "；processes=" + WebViewDiagnostics.ProcessSnapshot(environment)));
                ApplyLayout();
                core.Navigate(Home);
            }
            catch (Exception ex)
            {
                if (web != null) { web.Dispose(); web = null; }
                initializationFailures++;
                string failedProcesses = WebViewDiagnostics.ProcessSnapshot(environment);
                if (browserExitedHandler == null || string.IsNullOrWhiteSpace(failedProcesses)) DetachEnvironmentEvents();
                else DetachProcessInfosChanged();
                Geode.Core.Log.Warn(WebViewDiagnostics.SafeText("[webview2] 内置浏览器初始化失败；HRESULT=0x" + ex.HResult.ToString("X8")
                    + "；processes=" + failedProcesses + "；exception=" + WebViewDiagnostics.SafeException(ex)));
                Publish("内置浏览器初始化失败：" + ex.Message + "。请使用外部浏览器。");
                throw;
            }
        }

        private void AttachEnvironmentEvents(CoreWebView2Environment env)
        {
            if (env == null) return;
            environment = env;
            browserExitedHandler = (s, e) =>
            {
                Geode.Core.Log.Warn(WebViewDiagnostics.SafeText("[webview2] 内置浏览器 BrowserProcessExited；pid=" + e.BrowserProcessId
                    + "；exitKind=" + e.BrowserProcessExitKind + "；runtime=" + runtimeVersion
                    + "；runtimePath=" + WebViewDiagnostics.SafePath(runtimePathHint)
                    + "；userDataFolder=" + WebViewDiagnostics.SafePath(profilePath)));
                DetachEnvironmentEvents();
            };
            processInfosChangedHandler = (s, e) =>
                Geode.Core.Log.Info(WebViewDiagnostics.SafeText("[webview2] 内置浏览器 ProcessInfosChanged；userDataFolder="
                    + WebViewDiagnostics.SafePath(profilePath) + "；processes=" + WebViewDiagnostics.ProcessSnapshot(env)));
            try { env.BrowserProcessExited += browserExitedHandler; } catch { }
            try { env.ProcessInfosChanged += processInfosChangedHandler; } catch { }
        }

        private static bool IsProfileApiUnavailable(Exception error)
        {
            return WebViewStartupPolicy.HasHResult(error, unchecked((int)0x80004002)) // E_NOINTERFACE
                || WebViewStartupPolicy.HasHResult(error, unchecked((int)0x80004001)); // E_NOTIMPL
        }

        private void DetachEnvironmentEvents()
        {
            if (environment != null)
            {
                try { if (browserExitedHandler != null) environment.BrowserProcessExited -= browserExitedHandler; } catch { }
            }
            DetachProcessInfosChanged();
            browserExitedHandler = null;
            environment = null;
        }

        private void DetachProcessInfosChanged()
        {
            if (environment != null && processInfosChangedHandler != null)
            {
                try { environment.ProcessInfosChanged -= processInfosChangedHandler; } catch { }
            }
            processInfosChangedHandler = null;
        }
        internal async Task<object> Handle(Dictionary<string, object> body)
        {
            string action = Json.Str(Json.Pick(body, "action"));
            if (action == "flash-install" || action == "flash-cancel")
            {
                HandleFlashAction(action);
                return new { ok = true };
            }
            if (action == "cancel-update-download")
            {
                if (!downloadingModule) StopQuarkTransfer("已取消夸克下载");
                return LauncherUpdater.Status();
            }
            if (action == "cancel-module-download")
            {
                if (downloadingModule && moduleDownload == null) StopQuarkTransfer("已关闭联机模块下载");
                return new { ok = true };
            }
            if (action == "stop-quark-assistance")
            {
                if (awaitingUpdateDownload && updateOperation == null)
                {
                    quarkAttempt++;
                    recycleRequested = false;
                    quarkRecycle?.Dispose();
                    quarkRecycle = null;
                    ReportQuarkWaiting(ManualQuarkHint(downloadingModule));
                }
                return new { ok = true };
            }
            if (action == "resume-update-page")
            {
                if (!awaitingUpdateDownload || downloadingModule || updateOperation != null || web?.CoreWebView2 == null)
                    throw new InvalidOperationException("当前没有等待下载的更新。");
                var updateCore = web.CoreWebView2;
                if (!IsQuarkSite(updateCore.Source)) updateCore.Navigate(LauncherUpdater.QuarkShareUrl);
                Publish();
                return LauncherUpdater.Status();
            }
            if (action == "log-picker")
            {
                ShowLogPicker(body);
                return new { ok = true };
            }
            if (action == "cancel-resource-download")
            {
                downloadGeneration++;
                if (pendingDownload != null) FinishDownload(pendingDownload, cancelled: true);
                return new { ok = true };
            }
            if (action == "layout")
            {
                wanted = Json.Str(Json.Pick(body, "visible")).Equals("True", StringComparison.OrdinalIgnoreCase);
                if (!wanted) HideLogPickerOverlay(true);
                dark = Json.Str(Json.Pick(body, "theme")) == "dark";
                double width = Math.Max(1, Json.Long(Json.Pick(body, "viewportWidth")));
                double scale = trusted.ClientSize.Width / width;
                bounds = Rectangle.Intersect(trusted.Bounds, new Rectangle(
                    trusted.Left + (int)(Json.Long(Json.Pick(body,"x")) * scale), trusted.Top + (int)(Json.Long(Json.Pick(body,"y")) * scale),
                    Math.Max(0,(int)(Json.Long(Json.Pick(body,"width")) * scale)), Math.Max(0,(int)(Json.Long(Json.Pick(body,"height")) * scale))));
                ApplyLayout();
                if (!wanted) return new { ok = true };
            }
            if (action == "external")
            {
                string url = web == null || web.CoreWebView2 == null ? Home : web.CoreWebView2.Source;
                if (!Allowed(url)) url = Home;
                await Task.Yield();
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
                return new { ok = true };
            }
            int generation = downloadGeneration;
            if (initializing == null || initializing.IsFaulted) initializing = Initialize();
            await initializing;
            if (disposed || web == null) return new { ok = false };
            var core = web.CoreWebView2;
            switch(action)
            {
                case "launcher-update":
                case "multiplayer-download":
                    return OpenQuarkShare(core, action == "multiplayer-download", body);
                case "resource-download":
                    if (generation != downloadGeneration) return new { path = "" };
                    if (pendingDownload != null || awaitingUpdateDownload) throw new InvalidOperationException("请先结束内置浏览器中的其他下载。");
                    var request = new ManualDownload {
                        Name = Json.Str(Json.Pick(body, "fileName")),
                        Sha1 = Json.Str(Json.Pick(body, "sha1")),
                        Size = Json.Long(Json.Pick(body, "size")),
                    };
                    string page = Json.Str(Json.Pick(body, "url"));
                    if (!IsOfficialFilePage(page) || request.Name.Length == 0 || request.Name != Path.GetFileName(request.Name)
                        || !request.Name.EndsWith(".jar", StringComparison.OrdinalIgnoreCase)
                        || request.Sha1.Length != 40 || !request.Sha1.All(Uri.IsHexDigit)
                        || request.Size <= 0 || request.Size > MaxJarBytes)
                        throw new InvalidOperationException("缺少可验证的官方 JAR 信息，或文件超过内置下载限制（256 MB）。");
                    if (stagedFiles >= 60 || stagedBytes + request.Size > MaxSessionBytes)
                        throw new InvalidOperationException("本次启动的临时下载空间已达上限，请使用外部浏览器。");
                    pendingDownload = request;
                    try { core.Navigate(page); Publish(); }
                    catch (Exception ex) { FinishDownload(request, ex.Message); }
                    using (var timer = new System.Windows.Forms.Timer { Interval = 10 * 60 * 1000 })
                    {
                        timer.Tick += (s,e) => FinishDownload(request, "等待下载超时，请重试。");
                        timer.Start();
                        string localPath = await request.Completion.Task;
                        return new { path = localPath };
                    }
                case "back": if(core.CanGoBack) core.GoBack(); break;
                case "forward": if(core.CanGoForward) core.GoForward(); break;
                case "reload": core.Reload(); break;
                case "home": core.Navigate(Home); break;
                case "navigate":
                    string url = Json.Str(Json.Pick(body,"url")).Trim();
                    if (!url.Contains(":")) url = "https://" + url;
                    if (!Allowed(url)) throw new InvalidOperationException("请输入有效的 HTTP/HTTPS 网页地址。");
                    core.Navigate(url); break;
            }
            ApplyLayout(); Publish(); return new { ok = true };
        }
        public void Dispose()
        {
            disposed = true;
            ResetFlash();
            owner.Resize -= OnOwnerResize;
            owner.Move -= OnOwnerResize;
            owner.Deactivate -= OnOwnerResize;
            logPickerAnimation?.Dispose();
            logPickerShadow?.Dispose();
            if (pendingDownload != null) FinishDownload(pendingDownload, cancelled: true);
            StopQuarkTransfer("内置浏览器已关闭");
            if (logPickerFilterAttached && logPickerMessageFilter != null)
            { Application.RemoveMessageFilter(logPickerMessageFilter); logPickerFilterAttached = false; }
            if (logPickerOverlay != null)
            {
                try { owner.Controls.Remove(logPickerOverlay); logPickerOverlay.Dispose(); } catch { }
                logPickerOverlay = null;
            }
            if (web != null) web.Dispose();
            // Keep only BrowserProcessExited subscribed while the closing controller's process
            // group drains; its callback detaches itself and records the exact exit PID/kind.
            DetachProcessInfosChanged();
            if (downloadDirectory != null) try { Directory.Delete(downloadDirectory, true); } catch { }
        }
    }
}
