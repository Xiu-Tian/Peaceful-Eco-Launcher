using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO.Compression;
using System.Threading;
using System.Windows.Forms;

namespace Pel
{
    /// <summary>Keep the splash responsive while WebView2 starts on the main STA.</summary>
    internal sealed class SplashForm : Form
    {
        private static volatile SplashForm _active;
        private static volatile bool _finished;

        internal static void Start()
        {
            var thread = new Thread(() =>
            {
                try
                {
                    using (var splash = new SplashForm(MainForm.SavedThemeChoice() ?? "classic-light",
                        MainForm.SavedLanguage(), MainForm.ReduceMotion()))
                    {
                        if (!_finished) Application.Run(splash);
                    }
                }
                catch (Exception ex) { Trace.WriteLine("Splash: " + ex.GetType().Name); }
                finally { _active = null; }
            }) { IsBackground = true, Name = "PEL Splash" };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
        }

        internal static void Finish() => RequestClose(false);
        internal static void DismissForError() => RequestClose(true);

        private static void RequestClose(bool immediate)
        {
            _finished = true;
            var splash = _active;
            if (splash == null) return;
            try
            {
                // A modal error must not start pumping messages behind the splash.
                if (immediate)
                {
                    if (splash.InvokeRequired) splash.Invoke(new Action(splash.Close));
                    else splash.Close();
                }
                else splash.BeginInvoke(new Action(splash.FadeOut));
            }
            catch (InvalidOperationException) { } // Already closed by the other STA.
        }

        private readonly Image _logo;
        private readonly string _subtitle;
        private readonly Color _glow, _ink, _muted, _accent;
        private readonly bool _reduce;
        private readonly System.Windows.Forms.Timer _timer = new System.Windows.Forms.Timer { Interval = 15 };
        private readonly Stopwatch _clock = new Stopwatch();
        private double? _closingAt;
        private double _closingOpacity;
        private Bitmap _scene, _shine;
        private Rectangle _track;

        public SplashForm(string theme, string language, bool reduce)
        {
            bool dark = theme.EndsWith("-dark", StringComparison.Ordinal);
            bool crystal = theme == "crystal";
            bool liquid = theme.StartsWith("liquid-", StringComparison.Ordinal);
            bool contrast = SystemInformation.HighContrast;
            _reduce = reduce || contrast;
            _subtitle = language == "en-US" ? "Starting, please wait" :
                language == "zh-TW" ? "正在啟動，請稍候" : "正在启动，请稍候";
            Text = "Peaceful Eco Launcher";
            AccessibleDescription = _subtitle;
            BackColor = contrast ? SystemColors.Window : ColorFrom(crystal ? 0xf5f7fc :
                liquid ? (dark ? 0x0e1c29 : 0xedf9fb) : (dark ? 0x102321 : 0xf6fcf9));
            _glow = contrast ? BackColor : ColorFrom(crystal ? 0xd6e1fa :
                liquid ? (dark ? 0x15455a : 0xb4f2f1) : (dark ? 0x194b3c : 0xcefae6));
            _ink = contrast ? SystemColors.WindowText : ColorFrom(dark ? 0xf2fffb : crystal ? 0x192335 : 0x123b34);
            _muted = contrast ? _ink : ColorFrom(dark ? 0xcbe6e4 : crystal ? 0x394960 : 0x33564e);
            _accent = contrast ? _ink : ColorFrom(crystal ? 0x526896 :
                liquid ? (dark ? 0x69e8ff : 0x008899) : (dark ? 0x58efb4 : 0x009c73));

            // Match .brandmark in the web UI, including its transparent dark variant.
            // Only Crystal needs a lossless raster of the original SVG for GDI+.
            try
            {
                using (var stream = typeof(SplashForm).Assembly.GetManifestResourceStream("web.zip"))
                using (var zip = new ZipArchive(stream, ZipArchiveMode.Read))
                    _logo = LoadImage(zip, crystal ? "splash/logo-crystal" : dark ? "logo-mark" : "logo");
            }
            catch (Exception ex) { Trace.WriteLine("Splash artwork: " + ex.GetType().Name); }

            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.CenterScreen;
            ShowInTaskbar = false;
            AutoScaleDimensions = new SizeF(96, 96);
            AutoScaleMode = AutoScaleMode.Dpi;
            ClientSize = new Size(420, 272);
            DoubleBuffered = true;
            SetStyle(ControlStyles.Opaque, true);
            if (!_reduce) Opacity = 0;
            _timer.Tick += (s, e) => Tick();
        }

        private static Color ColorFrom(int rgb) => Color.FromArgb(255, Color.FromArgb(rgb));

        private static Bitmap LoadImage(ZipArchive zip, string name)
        {
            string path = "assets/" + name + ".png";
            var entry = zip.GetEntry("./" + path) ?? zip.GetEntry(path);
            if (entry == null) return null;
            using (var png = entry.Open())
            using (var image = Image.FromStream(png)) return new Bitmap(image);
        }

        protected override bool ShowWithoutActivation => true;

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            _active = this;
            if (_finished) { Close(); return; }
            _clock.Start();
            if (!_reduce) _timer.Start();
        }

        private void FadeOut()
        {
            if (_closingAt.HasValue || IsDisposed) return;
            if (_reduce || Opacity <= 0) { Close(); return; }
            _closingOpacity = Opacity;
            _closingAt = _clock.Elapsed.TotalMilliseconds;
        }

        private void Tick()
        {
            double ms = _clock.Elapsed.TotalMilliseconds;
            if (_closingAt.HasValue)
            {
                double remaining = 1 - (ms - _closingAt.Value) / 140;
                if (remaining <= 0) { Close(); return; }
                Opacity = _closingOpacity * remaining * remaining;
            }
            else if (Opacity < 1)
            {
                double remaining = Math.Max(0, 1 - ms / 245);
                Opacity = 1 - remaining * remaining * remaining;
            }
            if (!_track.IsEmpty) Invalidate(_track);
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            _scene?.Dispose();
            _scene = null;
            _shine?.Dispose();
            _shine = null;
            if (Width < 2 || Height < 2) return;
            using (var path = Rounded(ClientRectangle, Math.Max(1, Width / 20)))
                Region = new Region(path);
            Invalidate();
        }

        private int Px(int value) => (int)Math.Round(value * ClientSize.Width / 420d, MidpointRounding.AwayFromZero);

        private void BuildScene()
        {
            _scene = new Bitmap(ClientSize.Width, ClientSize.Height, PixelFormat.Format32bppRgb);
            using (Graphics g = Graphics.FromImage(_scene))
            {
                g.Clear(BackColor);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                using (var halo = new GraphicsPath())
                {
                    halo.AddEllipse(Px(32), Px(-48), Px(356), Px(260));
                    using (var glow = new PathGradientBrush(halo))
                    {
                        glow.CenterColor = _glow;
                        glow.SurroundColors = new[] { BackColor };
                        g.FillPath(glow, halo);
                    }
                }
                int logoSize = Px(88);
                if (_logo != null) g.DrawImage(_logo, (ClientSize.Width - logoSize) / 2, Px(38), logoSize, logoSize);

                int width = Px(168);
                _track = new Rectangle((ClientSize.Width - width) / 2, Px(220), width, Px(4));
                using (var path = Rounded(_track, _track.Height / 2))
                using (var track = new SolidBrush(Color.FromArgb(_reduce ? 155 : 45, _accent)))
                    g.FillPath(track, path);
            }
            if (_reduce) return;
            _shine = new Bitmap((int)(_track.Width * .6), _track.Height, PixelFormat.Format32bppPArgb);
            var area = new Rectangle(Point.Empty, _shine.Size);
            using (var g = Graphics.FromImage(_shine))
            using (var light = new LinearGradientBrush(area, Color.FromArgb(0, _accent), _accent, 0f))
            {
                light.SetSigmaBellShape(.65f);
                g.FillRectangle(light, area);
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            if (_scene == null) BuildScene();
            var g = e.Graphics;
            g.DrawImageUnscaled(_scene, 0, 0);
            // ClearType must blend against the actual pixels in the window DC,
            // not a write-only GDI+ bitmap DC. Skip text on progress-only frames.
            if (e.ClipRectangle.Top < _track.Top)
            {
                g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                const TextFormatFlags flags = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter
                    | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix;
                using (var title = new Font("Segoe UI Semibold", Px(23), FontStyle.Regular, GraphicsUnit.Pixel))
                using (var status = new Font("Microsoft YaHei UI", Px(15), FontStyle.Regular, GraphicsUnit.Pixel))
                {
                    TextRenderer.DrawText(g, Text, title, new Rectangle(0, Px(136), ClientSize.Width, Px(34)), _ink, flags);
                    TextRenderer.DrawText(g, _subtitle, status, new Rectangle(0, Px(174), ClientSize.Width, Px(24)), _muted, flags);
                }
            }
            if (_reduce) return;
            // A single feathered sweep. Both ends of the loop are off the track.
            float phase = (float)((_clock.Elapsed.TotalMilliseconds / 1350 + .42) % 1);
            int x = _track.X - _shine.Width + (int)Math.Round(phase * (_track.Width + _shine.Width));
            g.IntersectClip(_track);
            g.DrawImageUnscaled(_shine, x, _track.Y);
        }

        private static GraphicsPath Rounded(Rectangle rect, int radius)
        {
            var path = new GraphicsPath();
            int d = radius * 2;
            path.AddArc(rect.X, rect.Y, d, d, 180, 90);
            path.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);
            path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
            path.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _timer?.Dispose();
                _scene?.Dispose();
                _shine?.Dispose();
                _logo?.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
