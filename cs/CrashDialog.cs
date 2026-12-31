using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Pel
{
    /// <summary>
    /// 仅启动器自身异常使用原生窗口。游戏异常由主窗口内的 WebView2 弹层展示。
    /// </summary>
    internal sealed class CrashDialog : Form
    {
        private readonly string _details;
        private readonly string _logPath;

        private CrashDialog(string title, string summary, string details, string logPath)
        {
            _details = details ?? "";
            _logPath = logPath ?? "";
            bool dark = MainForm.SavedDarkTheme();

            Text = title;
            StartPosition = FormStartPosition.CenterParent;
            FormBorderStyle = FormBorderStyle.Sizable;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = true;
            TopMost = true;
            ClientSize = new Size(800, 620);
            MinimumSize = new Size(650, 550);
            DoubleBuffered = true;
            BackColor = dark ? Color.FromArgb(20, 35, 34) : Color.FromArgb(245, 250, 247);
            ForeColor = dark ? Color.FromArgb(229, 247, 238) : Color.FromArgb(31, 45, 37);
            Font = new Font("Microsoft YaHei UI", 9f);
            AutoScaleMode = AutoScaleMode.Dpi;
            try
            {
                using (var stream = typeof(CrashDialog).Assembly.GetManifestResourceStream("app.ico"))
                    if (stream != null) Icon = new Icon(stream);
            }
            catch { }

            Color surface = dark ? Color.FromArgb(29, 49, 45) : Color.White;
            Color muted = dark ? Color.FromArgb(167, 192, 181) : Color.FromArgb(105, 126, 115);
            Color accent = dark ? Color.FromArgb(110, 234, 174) : Color.FromArgb(27, 133, 84);
            Color border = dark ? Color.FromArgb(51, 76, 66) : Color.FromArgb(218, 233, 224);
            var header = new Panel { Dock = DockStyle.Fill, Margin = new Padding(0, 0, 0, 14) };
            var eyebrow = new Label { Text = "PEACEFUL ECO  /  问题报告", Dock = DockStyle.Top,
                Height = 25, Font = new Font(Font.FontFamily, 8f, FontStyle.Bold), ForeColor = accent };
            var titleLabel = new Label { Text = title, Dock = DockStyle.Fill,
                Font = new Font(Font.FontFamily, 19f, FontStyle.Bold), ForeColor = ForeColor };
            header.Controls.Add(titleLabel);
            header.Controls.Add(eyebrow);

            string reason = summary ?? "";
            string advice = "复制下方报告并反馈，帮助定位问题。";
            string category = "启动器异常";
            string logText = _details;
            var analysisCard = new ReportCard(surface, border) { Dock = DockStyle.Fill,
                Padding = new Padding(18), Margin = new Padding(0, 0, 0, 14) };
            var flow = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown,
                WrapContents = false, AutoScroll = true, BackColor = surface };
            var categoryLabel = new Label { Text = "问题分析  ·  " + category, AutoSize = true,
                ForeColor = accent, Font = new Font(Font.FontFamily, 10f, FontStyle.Bold), Margin = new Padding(0, 0, 0, 10) };
            var reasonLabel = new Label { Text = reason, AutoSize = true, ForeColor = ForeColor,
                Font = new Font(Font.FontFamily, 10.5f), Margin = new Padding(0, 0, 0, 12) };
            var adviceLabel = new Label { Text = "建议  /  " + advice, AutoSize = true, ForeColor = muted,
                Font = new Font(Font.FontFamily, 9.5f), Margin = new Padding(0) };
            flow.Controls.Add(categoryLabel); flow.Controls.Add(reasonLabel); flow.Controls.Add(adviceLabel);
            Action wrap = () => {
                int width = Math.Max(100, flow.ClientSize.Width - SystemInformation.VerticalScrollBarWidth - 6);
                foreach (var label in new[] { categoryLabel, reasonLabel, adviceLabel })
                    if (label != null) label.MaximumSize = new Size(width, 0);
            };
            flow.SizeChanged += (s, e) => wrap();
            analysisCard.Controls.Add(flow);
            var logCard = new ReportCard(surface, border) { Dock = DockStyle.Fill,
                Padding = new Padding(18), Margin = new Padding(0) };
            var heading = new Label { Dock = DockStyle.Top, Height = 30, Text = "日志详情",
                ForeColor = ForeColor, BackColor = surface, Font = new Font(Font.FontFamily, 10f, FontStyle.Bold) };
            var detailsBox = new TextBox { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true,
                WordWrap = true, ScrollBars = ScrollBars.Vertical, BorderStyle = BorderStyle.None,
                Font = new Font("Microsoft YaHei UI", 9f), BackColor = surface, ForeColor = muted, Text = logText };
            logCard.Controls.Add(detailsBox); logCard.Controls.Add(heading);
            var footer = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft,
                WrapContents = false, Margin = new Padding(0), Padding = new Padding(0, 15, 0, 0) };
            var close = MakeButton("关闭", dark);
            close.DialogResult = DialogResult.OK;
            close.Click += (s, e) => Close();
            var copy = MakeButton("复制错误报告", dark);
            copy.Click += (s, e) => CopyDetails();
            var folder = MakeButton("打开日志目录", dark);
            folder.Click += (s, e) => OpenLogFolder();
            footer.Controls.Add(close); footer.Controls.Add(copy); footer.Controls.Add(folder);
            var restart = MakeButton("重启启动器", dark);
            restart.Click += (s, e) => RestartLauncher();
            footer.Controls.Add(restart);
            var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4,
                Padding = new Padding(24, 22, 24, 12), Margin = new Padding(0), BackColor = BackColor };
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 84));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 196));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 62));
            root.Controls.Add(header, 0, 0); root.Controls.Add(analysisCard, 0, 1);
            root.Controls.Add(logCard, 0, 2); root.Controls.Add(footer, 0, 3);
            Controls.Add(root); AcceptButton = close; CancelButton = close;
            Shown += (s, e) =>
            {
                var area = Screen.FromControl(this).WorkingArea;
                MinimumSize = new Size(Math.Min(MinimumSize.Width, area.Width), Math.Min(MinimumSize.Height, area.Height));
                Size = new Size(Math.Min(Width, area.Width), Math.Min(Height, area.Height));
                Left = Math.Max(area.Left, Math.Min(Left, area.Right - Width));
                Top = Math.Max(area.Top, Math.Min(Top, area.Bottom - Height));
                wrap(); detailsBox.SelectionStart = 0; detailsBox.SelectionLength = 0; detailsBox.ScrollToCaret();
            };
        }

        private static GraphicsPath Rounded(Rectangle bounds, int radius)
        {
            int d = Math.Min(radius * 2, Math.Min(bounds.Width, bounds.Height));
            var path = new GraphicsPath();
            path.AddArc(bounds.Left, bounds.Top, d, d, 180, 90);
            path.AddArc(bounds.Right - d, bounds.Top, d, d, 270, 90);
            path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
            path.AddArc(bounds.Left, bounds.Bottom - d, d, d, 90, 90);
            path.CloseFigure(); return path;
        }
        private sealed class ReportCard : Panel
        {
            private readonly Color surface, border;
            public ReportCard(Color surface, Color border) { this.surface = surface; this.border = border; DoubleBuffered = true; }
            protected override void OnPaintBackground(PaintEventArgs e)
            {
                e.Graphics.Clear(Parent == null ? BackColor : Parent.BackColor);
                if (Width < 2 || Height < 2) return;
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                using (var path = Rounded(new Rectangle(0, 0, Width - 1, Height - 1), Math.Max(10, (int)(16 * e.Graphics.DpiX / 96f))))
                using (var fill = new SolidBrush(surface))
                using (var pen = new Pen(border)) { e.Graphics.FillPath(fill, path); e.Graphics.DrawPath(pen, path); }
            }
        }
        private sealed class ReportButton : Button
        {
            private readonly bool dark, primary;
            private bool hovering, pressing;
            public ReportButton(string text, bool dark)
            {
                this.dark = dark; primary = text == "复制错误报告";
                Text = text; Width = text == "关闭" ? 80 : 126; Height = 38;
                Margin = new Padding(8, 0, 0, 0); FlatStyle = FlatStyle.Flat;
                FlatAppearance.BorderSize = 0; Cursor = Cursors.Hand;
                Font = new Font("Microsoft YaHei UI", 9f, primary ? FontStyle.Bold : FontStyle.Regular);
                SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
            }
            protected override void OnKeyDown(KeyEventArgs e)
            {
                if (e.KeyCode == Keys.Space) { e.SuppressKeyPress = true; return; }
                base.OnKeyDown(e);
            }
            protected override void OnKeyUp(KeyEventArgs e)
            {
                if (e.KeyCode == Keys.Space) { e.Handled = true; return; }
                base.OnKeyUp(e);
            }
            protected override void OnMouseEnter(EventArgs e) { hovering = true; Invalidate(); base.OnMouseEnter(e); }
            protected override void OnMouseLeave(EventArgs e) { hovering = pressing = false; Invalidate(); base.OnMouseLeave(e); }
            protected override void OnMouseDown(MouseEventArgs e) { pressing = true; Invalidate(); base.OnMouseDown(e); }
            protected override void OnMouseUp(MouseEventArgs e) { pressing = false; Invalidate(); base.OnMouseUp(e); }
            protected override void OnPaint(PaintEventArgs e)
            {
                e.Graphics.Clear(Parent == null ? BackColor : Parent.BackColor);
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                Color fill = primary ? (dark ? Color.FromArgb(71, 217, 151) : Color.FromArgb(47, 181, 117))
                    : dark ? Color.FromArgb(34, 59, 50) : Color.FromArgb(245, 250, 247);
                if (hovering) fill = ControlPaint.Light(fill, pressing ? .03f : .10f);
                Color edge = primary ? fill : dark ? Color.FromArgb(58, 86, 72) : Color.FromArgb(216, 232, 223);
                using (var path = Rounded(new Rectangle(0, 0, Width - 1, Height - 1), Height / 2))
                using (var brush = new SolidBrush(fill))
                using (var pen = new Pen(edge)) { e.Graphics.FillPath(brush, path); e.Graphics.DrawPath(pen, path); }
                TextRenderer.DrawText(e.Graphics, Text, Font, ClientRectangle,
                    primary ? (dark ? Color.FromArgb(14, 53, 35) : Color.White) : dark ? Color.FromArgb(218, 239, 228) : Color.FromArgb(54, 88, 68),
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
                if (Focused && ShowFocusCues) ControlPaint.DrawFocusRectangle(e.Graphics, Rectangle.Inflate(ClientRectangle, -6, -6));
            }
        }
        private static Button MakeButton(string text, bool dark) { return new ReportButton(text, dark); }
        private void CopyDetails()
        {
            try
            {
                ClipboardSafe.SetText(_details);
                MessageBox.Show(this, "日志已复制到剪贴板。", "Peaceful Eco Launcher",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "复制失败：" + ex.Message, "Peaceful Eco Launcher",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private void OpenLogFolder()
        {
            try
            {
                string folder = !string.IsNullOrEmpty(_logPath)
                    ? Path.GetDirectoryName(_logPath)
                    : LogPaths.Launcher;
                if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder))
                    folder = LogPaths.Launcher;
                Directory.CreateDirectory(folder);
                FolderAccess.Open(folder);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "无法打开日志文件夹：" + ex.Message, "Peaceful Eco Launcher",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private void RestartLauncher()
        {
            try
            {
                Program.ReleaseInstanceMutex();
                string executable = Environment.GetEnvironmentVariable("PEL_DISTRIBUTION_EXE");
                if (string.IsNullOrWhiteSpace(executable) || !File.Exists(executable)) executable = Application.ExecutablePath;
                Process.Start(new ProcessStartInfo(executable) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(executable) });
                Close();
                Application.Exit();
                Environment.Exit(0);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "重启启动器失败：" + ex.Message, "Peaceful Eco Launcher",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private static Form FindOwner()
        {
            try
            {
                return Application.OpenForms.Cast<Form>()
                    .FirstOrDefault(f => f is MainForm && !f.IsDisposed)
                    ?? Application.OpenForms.Cast<Form>().FirstOrDefault(f => !(f is SplashForm) && !f.IsDisposed);
            }
            catch { return null; }
        }

        private static void OnUi(Action action, bool wait)
        {
            Form owner = FindOwner();
            if (owner == null || !owner.IsHandleCreated)
            {
                action();
                return;
            }
            try
            {
                if (owner.InvokeRequired)
                {
                    if (wait) owner.Invoke(action);
                    else owner.BeginInvoke(action);
                }
                else action();
            }
            catch
            {
                try { action(); } catch { }
            }
        }

        internal static event Action<string, string, string, FeedbackDependencyContext> GameReportReady;

        public static void ShowGameCrash(string version, int? exitCode, string logPath, IEnumerable<string> tail,
            string workingDir, string gameDir, long startedAt, int pid, bool reachedRunning)
        {
            string code = exitCode.HasValue ? exitCode.Value.ToString() : "未知";
            var lines = tail == null ? new List<string>() : tail.ToList();
            string details = "游戏崩溃日志\n"
                + "版本：" + (version ?? "未知") + "\r\n"
                + "退出码：" + code + "\r\n"
                + "游戏阶段：" + (reachedRunning ? "已进入运行阶段" : "未检测到运行就绪信号") + "\r\n"
                + "进程 PID：" + (pid > 0 ? pid.ToString() : "未知") + "\r\n"
                + "日志文件：" + (logPath ?? "未知") + "\r\n"
                + "时间：" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "\r\n\r\n"
                + string.Join("\r\n", lines);
            // Keep bounded log reading and analysis off the window thread.
            Task.Run(() =>
            {
                string summary = "游戏异常退出，退出码：" + code;
                string report = "未能生成诊断报告，请打开日志目录查看本次启动日志。";
                var missing = new Dictionary<string, string[]>();
                try
                {
                    var analysis = GameCrashAnalysis.FromLog(logPath, lines, workingDir, startedAt, pid, exitCode);
                    missing = analysis.Missing;
                    string extra = string.IsNullOrEmpty(analysis.ArtifactEvidence) ? "" : "\r\n\r\n" + analysis.ArtifactEvidence;
                    report = GameLogClipboard.Redact(analysis.Report() + details + extra);
                    summary = GameLogClipboard.Redact("日志诊断：" + analysis.Category + "\r\n" + analysis.Reason);
                }
                catch (Exception ex) { Geode.Core.Log.Warn("游戏报错分析失败：" + ex.GetType().Name); }
                var context = new FeedbackDependencyContext { Version = version, GameDir = gameDir, Missing = missing };
                try
                {
                    using (Store.UseGameDir(gameDir))
                    {
                        var identity = new LocalVersionIdentity.Reader(Store.LoadSettings()).Read(version);
                        context.CheckFabricApi(identity.Loader, workingDir);
                    }
                }
                catch (Exception ex) { Geode.Core.Log.Warn("游戏报错检查 Fabric API 失败：" + ex.GetType().Name); }
                var deliver = GameReportReady;
                if (deliver == null)
                {
                    Geode.Core.Log.Warn("游戏异常退出时主窗口未注册，已保留游戏日志。");
                    return;
                }
                try { deliver(summary, report, logPath, context); }
                catch (Exception ex) { Geode.Core.Log.Warn("游戏报错投递失败：" + ex.GetType().Name); }
            });
        }

        public static void ShowLauncherCrash(Exception ex, string context, bool wait = false)
        {
            string details = "启动器崩溃报告\n"
                + "位置：" + (context ?? "启动器") + "\r\n"
                + "时间：" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "\r\n"
                + "版本：" + LauncherUpdater.CurrentVersion() + "\r\n\r\n"
                + (ex == null ? "没有异常详情。" : DiagnosticLogs.Redact(ex.ToString()));
            string logPath = "";
            try { logPath = LogPaths.UnifiedFile; } catch { }
            OnUi(() =>
            {
                SplashForm.DismissForError();
                Form owner = FindOwner();
                if (owner != null && (!owner.Visible || owner.Opacity <= 0 || owner.WindowState == FormWindowState.Minimized))
                    owner = null;
                using (var dialog = new CrashDialog("启动器崩溃了",
                    "启动器遇到未处理的异常。你可以复制错误信息发给开发者，或打开日志文件夹。",
                    details, logPath))
                {
                    if (owner == null) dialog.StartPosition = FormStartPosition.CenterScreen;
                    dialog.ShowDialog(owner);
                }
            }, wait);
        }
    }
}
