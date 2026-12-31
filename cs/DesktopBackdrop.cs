using System;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Win32;

namespace Pel
{
    // Operates on PEL's top-level HWND only. The compositor owns the desktop
    // pixels. Neither WebView2 nor the launcher captures or copies them.
    internal static class DesktopBackdrop
    {
        private const int DWMWA_SYSTEMBACKDROP_TYPE = 38;
        private const int DWMSBT_NONE = 1;
        private const int WCA_ACCENT_POLICY = 19;
        private const int ACCENT_ENABLE_BLURBEHIND = 3;
        private const int ACCENT_ENABLE_ACRYLICBLURBEHIND = 4;
        // Clip the blur to the custom HWND region, not its bounding rectangle.
        // This is the mask bit, not an accent border (0x20 through 0x100).
        private const int ACCENT_USE_WINDOW_REGION = 0x10;

        internal enum BackdropMode { None, LegacyBlur, AccentAcrylic }

        // Win11's system acrylic adds a light tint and becomes opaque when
        // inactive. Use the accent policy so only the web slider tints Crystal.
        internal static BackdropMode ModeForVersion(Version os)
        {
            if (os.Major < 10) return BackdropMode.None;
            return os.Major > 10 || os.Build >= 22000 ? BackdropMode.AccentAcrylic : BackdropMode.LegacyBlur;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct AccentPolicy { public int State, Flags, Gradient, Animation; }

        [StructLayout(LayoutKind.Sequential)]
        private struct CompositionAttribute
        {
            public int Attribute;
            public IntPtr Data;
            public UIntPtr Size;
        }

        [DllImport("dwmapi.dll")]
        private static extern int DwmIsCompositionEnabled(out bool enabled);

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

        [DllImport("user32.dll")]
        private static extern bool SetWindowCompositionAttribute(IntPtr window, ref CompositionAttribute data);

        private static AccentPolicy CreateAccent(BackdropMode mode, bool useWindowRegion)
        {
            // Keep Win10's fast blur during moves and resizes. Win11 needs
            // a nonzero alpha for acrylic. Leave all accent border flags off.
            if (mode == BackdropMode.None) return default;
            var accent = new AccentPolicy { Flags = useWindowRegion ? ACCENT_USE_WINDOW_REGION : 0 };
            if (mode == BackdropMode.LegacyBlur)
                accent.State = ACCENT_ENABLE_BLURBEHIND;
            else if (mode == BackdropMode.AccentAcrylic)
            {
                accent.State = ACCENT_ENABLE_ACRYLICBLURBEHIND;
                accent.Gradient = 0x01000000;
            }
            return accent;
        }

        private static bool SetAccent(IntPtr window, BackdropMode mode, bool useWindowRegion = false)
        {
            var accent = CreateAccent(mode, useWindowRegion);
            int size = Marshal.SizeOf(typeof(AccentPolicy));
            var data = new CompositionAttribute {
                Attribute = WCA_ACCENT_POLICY, Size = (UIntPtr)size, Data = Marshal.AllocHGlobal(size)
            };
            try
            {
                Marshal.StructureToPtr(accent, data.Data, false);
                return SetWindowCompositionAttribute(window, ref data);
            }
            finally { Marshal.FreeHGlobal(data.Data); }
        }

        internal static bool TryEnable(IntPtr window, bool useWindowRegion)
        {
            try
            {
                var mode = ModeForVersion(Environment.OSVersion.Version);
                if (mode == BackdropMode.None || SystemInformation.HighContrast || SystemInformation.TerminalServerSession ||
                    DwmIsCompositionEnabled(out bool composed) != 0 || !composed) return false;
                using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                    if (!Equals(key?.GetValue("EnableTransparency", 1), 1)) return false;
                // Do not extend the nonclient frame into WebView2. Disable
                // the automatic system backdrop before installing the accent.
                DisableSystemBackdrop(window);
                if (SetAccent(window, mode, useWindowRegion)) return true;
            }
            catch { } // Missing legacy entry point, restricted session or incompatible compositor.
            Disable(window);
            return false;
        }

        private static void DisableSystemBackdrop(IntPtr window)
        {
            var os = Environment.OSVersion.Version;
            if (os.Major < 10 || (os.Major == 10 && os.Build < 22621)) return;
            int type = DWMSBT_NONE;
            DwmSetWindowAttribute(window, DWMWA_SYSTEMBACKDROP_TYPE, ref type, sizeof(int));
        }

        internal static void Disable(IntPtr window)
        {
            try
            {
                if (ModeForVersion(Environment.OSVersion.Version) == BackdropMode.None) return;
                SetAccent(window, BackdropMode.None);
                DisableSystemBackdrop(window);
            }
            catch { } // An opaque WebView2 + form still cover any residual material.
        }
    }
}
