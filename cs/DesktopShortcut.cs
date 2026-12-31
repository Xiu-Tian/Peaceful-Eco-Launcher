using System;
using System.IO;
using System.Text;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace Pel
{
    internal static class DesktopShortcut
    {
        internal static Task<object> CreateAsync()
        {
            // Shell automation is apartment-bound; do not run it on a thread-pool MTA.
            var result = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
            var thread = new Thread(() =>
            {
                try { result.SetResult(Create()); }
                catch (Exception ex) { result.SetException(ex.GetBaseException()); }
            });
            thread.IsBackground = true;
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            return result.Task;
        }

        private static object Create()
        {
            string exe = Environment.GetEnvironmentVariable("PEL_DISTRIBUTION_EXE");
            if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe))
                throw new InvalidOperationException("无法定位启动器发行版 EXE，未创建快捷方式。");
            exe = Path.GetFullPath(exe);
            string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            if (string.IsNullOrWhiteSpace(desktop) || !Directory.Exists(desktop))
                throw new IOException("无法定位 Windows 桌面目录。");

            return CreateAt(exe, desktop);
        }

        internal static object CreateAt(string exe, string desktop)
        {
            if (!File.Exists(exe)) throw new FileNotFoundException("启动器程序不存在。", exe);
            if (!Directory.Exists(desktop)) throw new DirectoryNotFoundException("Windows 桌面目录不存在。");
            for (int i = 1; i <= 100; i++)
            {
                string name = "Peaceful Eco Launcher" + (i == 1 ? "" : " (" + i + ")") + ".lnk";
                string target = Path.Combine(desktop, name);
                if (Directory.Exists(target)) continue;
                bool exists = File.Exists(target);
                if (exists)
                {
                    try { if (!Matches(target, exe)) continue; }
                    catch (COMException) { continue; } // Preserve unrelated or malformed files.
                }
                else
                {
                    string temp = Path.Combine(desktop, ".pel-" + Guid.NewGuid().ToString("N") + ".lnk");
                    try
                    {
                        var link = (IShellLinkW)new ShellLink();
                        try
                        {
                            link.SetPath(exe);
                            link.SetWorkingDirectory(Path.GetDirectoryName(exe));
                            link.SetIconLocation(exe, 0);
                            link.SetDescription("Peaceful Eco Launcher");
                            ((System.Runtime.InteropServices.ComTypes.IPersistFile)link).Save(temp, true);
                        }
                        finally { Marshal.FinalReleaseComObject(link); }
                        if (!Matches(temp, exe)) throw new IOException("快捷方式目标与启动器不一致。");
                        File.Move(temp, target);
                    }
                    finally { try { File.Delete(temp); } catch (IOException) { } }
                }
                if (!File.Exists(target) || !Matches(target, exe))
                    throw new IOException("无法确认桌面快捷方式：" + target);
                // SHCNE_UPDATEITEM / SHCNE_CREATE, SHCNF_PATHW | SHCNF_FLUSHNOWAIT
                SHChangeNotify(exists ? 0x2000 : 2, 0x2005, target, IntPtr.Zero);
                return new System.Collections.Generic.Dictionary<string, object> { { "path", target } };
            }
            throw new IOException("桌面上已有过多同名文件。");
        }

        private static bool Matches(string file, string exe)
        {
            var link = (IShellLinkW)new ShellLink();
            try
            {
                ((System.Runtime.InteropServices.ComTypes.IPersistFile)link).Load(file, 0);
                var path = new StringBuilder(32768);
                link.GetPath(path, path.Capacity, IntPtr.Zero, 0);
                return string.Equals(path.ToString(), exe, StringComparison.OrdinalIgnoreCase);
            }
            finally { Marshal.FinalReleaseComObject(link); }
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern void SHChangeNotify(int change, uint flags, string item, IntPtr unused);

        [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
        private class ShellLink { }

        [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellLinkW
        {
            void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder path, int size, IntPtr data, uint flags);
            void GetIDList(out IntPtr pidl);
            void SetIDList(IntPtr pidl);
            void GetDescription(IntPtr buffer, int size);
            void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string value);
            void GetWorkingDirectory(IntPtr buffer, int size);
            void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string value);
            void GetArguments(IntPtr buffer, int size);
            void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string value);
            void GetHotkey(out short key);
            void SetHotkey(short key);
            void GetShowCmd(out int cmd);
            void SetShowCmd(int cmd);
            void GetIconLocation(IntPtr buffer, int size, out int index);
            void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string value, int index);
            void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string value, uint reserved);
            void Resolve(IntPtr window, uint flags);
            void SetPath([MarshalAs(UnmanagedType.LPWStr)] string value);
        }
    }
}
