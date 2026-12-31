using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace Pel
{
    /// <summary>逐像素透明的窗口阴影层，在系统不支持圆角时补齐弧线的半透明像素。</summary>
    internal sealed class WindowPlate : IDisposable
    {
        private const int WS_POPUP = unchecked((int)0x80000000);
        private const int WS_EX_LAYERED = 0x00080000;
        private const int WS_EX_TOOLWINDOW = 0x00000080;
        private const int WS_EX_NOACTIVATE = 0x08000000;
        private const int WS_EX_TRANSPARENT = 0x00000020;
        private const int ULW_ALPHA = 0x00000002;
        private const byte AC_SRC_ALPHA = 1;
        private const int SW_SHOWNOACTIVATE = 4;
        private const int SW_HIDE = 0;
        private const int SWP_NOSIZE = 0x0001;
        private const int SWP_NOMOVE = 0x0002;
        private const int SWP_NOACTIVATE = 0x0010;

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT { public int X, Y; public POINT(int x, int y) { X = x; Y = y; } }

        [StructLayout(LayoutKind.Sequential)]
        private struct SIZE { public int W, H; public SIZE(int w, int h) { W = w; H = h; } }

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        private struct BLENDFUNCTION { public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat; }

        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr CreateWindowEx(int exStyle, string cls, string name, int style,
            int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);

        [DllImport("user32.dll")]
        private static extern bool DestroyWindow(IntPtr hwnd);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hwnd, int cmd);

        [DllImport("user32.dll")]
        private static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst, ref POINT dst, ref SIZE size,
            IntPtr hdcSrc, ref POINT src, int crKey, ref BLENDFUNCTION blend, int flags);

        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, int flags);

        [DllImport("gdi32.dll")]
        private static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);

        [DllImport("gdi32.dll")]
        private static extern bool DeleteObject(IntPtr obj);

        [DllImport("gdi32.dll")]
        private static extern IntPtr CreateRoundRectRgn(int left, int top, int right, int bottom, int w, int h);

        [DllImport("gdi32.dll")]
        private static extern bool PtInRegion(IntPtr region, int x, int y);

        // GDI excludes the last column and row. The shadow must use exactly
        // the same pixel mask as the main HWND, including at fractional DPI.
        internal static IntPtr CreateWindowRegion(int width, int height, int radius) =>
            CreateRoundRectRgn(0, 0, width + 1, height + 1, radius * 2, radius * 2);

        [DllImport("gdi32.dll")]
        private static extern bool DeleteDC(IntPtr hdc);

        private IntPtr _hwnd = IntPtr.Zero;
        private readonly int _margin;
        private readonly int _radius;
        private readonly bool _popupShadow;
        private bool _darkTheme;
        private Color _cornerColor;
        private Size _uploadedSize;
        private byte _uploadedOpacity;

        public WindowPlate(int radius, int margin, bool popupShadow = false)
        {
            _radius = radius;
            _margin = margin;
            _popupShadow = popupShadow;
        }

        public void SetDarkTheme(bool dark)
        {
            if (_darkTheme == dark) return;
            _darkTheme = dark;
            InvalidateSurface();
        }

        public void SetCornerColor(Color color)
        {
            if (_cornerColor == color) return;
            _cornerColor = color;
            InvalidateSurface();
        }

        private void InvalidateSurface()
        {
            _uploadedSize = Size.Empty;
            if (_lastBitmap != null) { _lastBitmap.Dispose(); _lastBitmap = null; }
        }

        public void EnsureCreated(IntPtr owner)
        {
            if (_hwnd != IntPtr.Zero) return;
            _hwnd = CreateWindowEx(
                WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TRANSPARENT,
                "STATIC", "pel-plate", WS_POPUP,
                -30000, -30000, 10, 10, _popupShadow ? owner : IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        }

        /// <summary>Hide the decorative shadow/edge layer during a native move or resize loop.</summary>
        public void Hide()
        {
            if (_hwnd != IntPtr.Zero) ShowWindow(_hwnd, SW_HIDE);
        }

        /// <summary>主窗口位置/尺寸变化时调用；keepBehind 传主窗口句柄</summary>
        public void Sync(IntPtr mainHwnd, Rectangle mainBounds, bool visible, byte opacity = 255, float dpiScale = 1f)
        {
            if (_hwnd == IntPtr.Zero) return;
            if (!visible)
            {
                ShowWindow(_hwnd, SW_HIDE);
                return;
            }

            // Popup callers already provide physical-pixel dimensions.
            int m = _popupShadow ? _margin : ScaleRadius(_margin, dpiScale);
            int radius = _popupShadow ? _radius : ScaleRadius(_radius, dpiScale);
            int w = mainBounds.Width + m * 2;
            int h = mainBounds.Height + m * 2;
            var outer = new Rectangle(mainBounds.X - m, mainBounds.Y - m, w, h);

            // UpdateLayeredWindow copies the pixels. Move that surface rather than
            // retaining another window-sized bitmap or uploading it on every WM_MOVE.
            if (_uploadedSize == outer.Size && _lastMargin == m && _lastRadius == radius
                && _uploadedOpacity == opacity)
            {
                SetWindowPos(_hwnd, mainHwnd, outer.X, outer.Y, 0, 0,
                    SWP_NOSIZE | SWP_NOACTIVATE | (_popupShadow ? 0x0004 /* SWP_NOZORDER */ : 0));
                ShowWindow(_hwnd, SW_SHOWNOACTIVATE);
                return;
            }
            Render(w, h, m, radius);

            var dst = new POINT(outer.X, outer.Y);
            var size = new SIZE(w, h);
            var src = new POINT(0, 0);
            var blend = new BLENDFUNCTION { BlendOp = 0, BlendFlags = 0, SourceConstantAlpha = opacity, AlphaFormat = AC_SRC_ALPHA };

            // Only the small popup needs its bitmap across opacity animation frames.
            var bmp = _lastBitmap;
            if (bmp != null)
            {
                IntPtr screenDc = GetDC(IntPtr.Zero);
                IntPtr memDc = CreateCompatibleDC(screenDc);
                IntPtr hBitmap = bmp.GetHbitmap(Color.FromArgb(0));
                IntPtr old = SelectObject(memDc, hBitmap);
                try
                {
                    if (UpdateLayeredWindow(_hwnd, screenDc, ref dst, ref size, memDc, ref src, 0, ref blend, ULW_ALPHA))
                    {
                        _uploadedSize = outer.Size;
                        _uploadedOpacity = opacity;
                    }
                    else _uploadedSize = Size.Empty;
                }
                finally
                {
                    SelectObject(memDc, old);
                    DeleteObject(hBitmap);
                    DeleteDC(memDc);
                    ReleaseDC(IntPtr.Zero, screenDc);
                    if (!_popupShadow) { bmp.Dispose(); _lastBitmap = null; }
                }
            }

            // 让底板正好贴在主窗口下面
            if (!_popupShadow)
                SetWindowPos(_hwnd, mainHwnd, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
            ShowWindow(_hwnd, SW_SHOWNOACTIVATE);
        }

        [DllImport("user32.dll")]
        private static extern IntPtr GetDC(IntPtr hwnd);
        [DllImport("user32.dll")]
        private static extern int ReleaseDC(IntPtr hwnd, IntPtr hdc);
        [DllImport("gdi32.dll")]
        private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

        private Bitmap _lastBitmap;
        private int _lastMargin, _lastRadius;

        internal static int ScaleRadius(int pixels, float dpiScale) => Math.Max(1, (int)Math.Round(pixels * dpiScale));

        private void Render(int w, int h, int m, int radius)
        {
            if (_lastBitmap != null && _lastBitmap.Width == w && _lastBitmap.Height == h && _lastMargin == m && _lastRadius == radius) return;
            var bmp = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);

                var inner = new RectangleF(m, m, w - m * 2, h - m * 2);

                // 柔和阴影：路径渐变，中心深、边缘透明
                if (!_popupShadow)
                {
                    var shadowRect = RectangleF.Inflate(inner, m * 0.45f, m * 0.45f);
                    shadowRect.Offset(0, 2);
                    using (var path = RoundedRect(shadowRect, radius + m * 0.45f))
                    using (var pgb = new PathGradientBrush(path))
                    {
                        pgb.CenterColor = Color.FromArgb(70, 26, 48, 40);
                        pgb.SurroundColors = new[] { Color.FromArgb(0, 26, 48, 40) };
                        g.FillPath(pgb, path);
                    }
                }

                if (_popupShadow)
                {
                    // Soft, click-through shadow above the child HWNDs; leave the menu itself untouched.
                    Color tint = _darkTheme ? Color.Black : Color.FromArgb(31, 45, 37);
                    for (int i = m - 2; i >= 1; i--)
                    {
                        float fraction = 1f - (float)i / m;
                        var shadow = RectangleF.Inflate(inner, i, i);
                        shadow.Offset(0, m * .22f);
                        using (var path = RoundedRect(shadow, radius + i))
                        using (var brush = new SolidBrush(Color.FromArgb(1 + (int)(8 * fraction * fraction), tint)))
                            g.FillPath(brush, path);
                    }
                }

                // Never paint over WebView2 or add a second straight rim.
                g.CompositingMode = CompositingMode.SourceCopy;
                using (var path = RoundedRect(inner, radius))
                using (var clear = new SolidBrush(Color.Transparent))
                    g.FillPath(clear, path);
            }
            if (!_popupShadow && _cornerColor.A != 0)
                SmoothCorners(bmp, m, radius);
            if (_lastBitmap != null) _lastBitmap.Dispose();
            _lastBitmap = bmp;
            _lastMargin = m;
            _lastRadius = radius;
        }

        // SetWindowRgn is binary. Draw only the fractional coverage *outside*
        // that mask, on the existing click-through alpha surface. No desktop
        // capture, extra HWND or per-frame upload during interactive resizing.
        private void SmoothCorners(Bitmap bitmap, int margin, int radius)
        {
            int width = bitmap.Width - 2 * margin, height = bitmap.Height - 2 * margin;
            IntPtr mask = CreateWindowRegion(width, height, radius);
            if (mask == IntPtr.Zero) return;
            try
            {
                // Distance from the pixel centre to the arc gives a one-pixel
                // alpha ramp. Mirror it so opposite corners round identically.
                for (int y = 0; y < radius; y++)
                for (int x = 0; x < radius && !PtInRegion(mask, x, y); x++)
                {
                    double dx = radius - x - 0.5, dy = radius - y - 0.5;
                    double coverage = radius + 0.5 - Math.Sqrt(dx * dx + dy * dy);
                    if (coverage <= 0) continue;
                    int alpha = (int)Math.Round(_cornerColor.A * Math.Min(1, coverage));
                    var pixel = Color.FromArgb(alpha, _cornerColor);
                    int left = margin + x, right = margin + width - 1 - x;
                    int top = margin + y, bottom = margin + height - 1 - y;
                    bitmap.SetPixel(left, top, pixel);
                    bitmap.SetPixel(right, top, pixel);
                    bitmap.SetPixel(left, bottom, pixel);
                    bitmap.SetPixel(right, bottom, pixel);
                }
            }
            finally { DeleteObject(mask); }
        }

        private static GraphicsPath RoundedRect(RectangleF r, float radius)
        {
            var path = new GraphicsPath();
            float d = Math.Max(1f, Math.Min(radius * 2, Math.Min(r.Width, r.Height)));
            path.AddArc(r.X, r.Y, d, d, 180, 90);
            path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        public void Dispose()
        {
            if (_lastBitmap != null) { _lastBitmap.Dispose(); _lastBitmap = null; }
            if (_hwnd != IntPtr.Zero) { DestroyWindow(_hwnd); _hwnd = IntPtr.Zero; }
        }
    }
}
