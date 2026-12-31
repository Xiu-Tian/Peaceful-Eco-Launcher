using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace Pel
{
    // Protected cleanup must never use the system-wide working-set command: it has no exclusion list.
    internal static class MemoryWorkingSetCleanup
    {
        private const uint TH32CS_SNAPPROCESS = 2;
        private const uint PROCESS_SET_QUOTA = 0x100;
        private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
        private const int ERROR_NO_MORE_FILES = 18;

        private static readonly HashSet<string> ProtectedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "PEL.Managed.exe", "PeacefulEcoLauncher.exe", "msedgewebview2.exe",
            "easytier-core.exe", "easytier-cli.exe",
        };
        private static readonly HashSet<string> ShellNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "explorer.exe", "dwm.exe", "sihost.exe", "taskmgr.exe", "StartMenuExperienceHost.exe",
            "ShellExperienceHost.exe", "SearchHost.exe", "SearchApp.exe", "LockApp.exe", "TextInputHost.exe",
            "ApplicationFrameHost.exe", "SystemSettings.exe",
        };

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct ProcessEntry
        {
            public uint Size, Usage, Id;
            public UIntPtr DefaultHeap;
            public uint ModuleId, Threads, ParentId;
            public int Priority;
            public uint Flags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            public string Name;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern bool Process32FirstW(IntPtr snapshot, ref ProcessEntry entry);
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern bool Process32NextW(IntPtr snapshot, ref ProcessEntry entry);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint access, bool inherit, uint processId);
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern bool QueryFullProcessImageNameW(IntPtr process, uint flags, StringBuilder path, ref uint size);
        [DllImport("kernel32.dll")]
        private static extern bool CloseHandle(IntPtr handle);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetProcessTimes(IntPtr process, out long creation, out long exit, out long kernel, out long user);
        [DllImport("psapi.dll", SetLastError = true)]
        private static extern bool EmptyWorkingSet(IntPtr process);

        internal sealed class Entry
        {
            internal readonly uint Id, ParentId;
            internal readonly string Name;
            internal Entry(uint id, uint parentId, string name) { Id = id; ParentId = parentId; Name = name; }
        }

        private static List<Entry> Snapshot()
        {
            IntPtr snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
            if (snapshot == new IntPtr(-1) || snapshot == IntPtr.Zero) return null;
            try
            {
                var entry = new ProcessEntry { Size = (uint)Marshal.SizeOf(typeof(ProcessEntry)) };
                if (!Process32FirstW(snapshot, ref entry)) return null;
                var result = new List<Entry>();
                do { result.Add(new Entry(entry.Id, entry.ParentId, entry.Name)); }
                while (Process32NextW(snapshot, ref entry));
                return Marshal.GetLastWin32Error() == ERROR_NO_MORE_FILES ? result : null;
            }
            finally { CloseHandle(snapshot); }
        }

        private static bool IsProtectedName(string name, string launcherName)
        {
            return ProtectedNames.Contains(name) || string.Equals(name, launcherName, StringComparison.OrdinalIgnoreCase);
        }

        internal static HashSet<uint> ProtectedProcessIds(IList<Entry> processes, uint self, string launcherName)
        {
            var protect = new HashSet<uint> { self };
            var children = new Dictionary<uint, List<uint>>();
            foreach (Entry process in processes)
            {
                if (IsProtectedName(process.Name, launcherName)) protect.Add(process.Id);
                if (!children.TryGetValue(process.ParentId, out var list))
                    children[process.ParentId] = list = new List<uint>();
                list.Add(process.Id);
            }
            var pending = new Queue<uint>(protect);
            while (pending.Count != 0)
            {
                if (!children.TryGetValue(pending.Dequeue(), out var list)) continue;
                foreach (uint child in list)
                    if (protect.Add(child)) pending.Enqueue(child);
            }
            return protect;
        }

        internal static bool TrimOtherDesktopApps()
        {
            var processes = Snapshot();
            if (processes == null) return false; // Unknown relationships: don't trim any app.
            using (var self = Process.GetCurrentProcess())
            {
                int session = self.SessionId;
                if (session == 0) return false;
                string launcherName = Path.GetFileName(typeof(MemoryWorkingSetCleanup).Assembly.Location);
                var protect = ProtectedProcessIds(processes, (uint)self.Id, launcherName);
                bool any = false;
                foreach (Entry entry in processes)
                {
                    if (entry.Id == 0 || protect.Contains(entry.Id) || ShellNames.Contains(entry.Name)) continue;
                    try
                    {
                        long started;
                        using (var process = Process.GetProcessById((int)entry.Id))
                        {
                            if (process.SessionId != session || process.MainWindowHandle == IntPtr.Zero) continue;
                            started = process.StartTime.ToFileTimeUtc();
                        }
                        if (TrimOne(entry, started, launcherName)) any = true;
                    }
                    catch (ArgumentException) { } // Exited after the snapshot.
                    catch (InvalidOperationException) { }
                    catch (System.ComponentModel.Win32Exception) { }
                }
                return any;
            }
        }

        private static bool TrimOne(Entry entry, long started, string launcherName)
        {
            IntPtr handle = OpenProcess(PROCESS_SET_QUOTA | PROCESS_QUERY_LIMITED_INFORMATION, false, entry.Id);
            if (handle == IntPtr.Zero) return false;
            try
            {
                // Recheck the image at the time of trimming; the snapshot PID may have been reused.
                if (!GetProcessTimes(handle, out long creation, out _, out _, out _) || creation != started) return false;
                var path = new StringBuilder(32768);
                uint size = (uint)path.Capacity;
                if (!QueryFullProcessImageNameW(handle, 0, path, ref size)) return false;
                string name = Path.GetFileName(path.ToString());
                if (!string.Equals(name, entry.Name, StringComparison.OrdinalIgnoreCase)
                    || IsProtectedName(name, launcherName) || ShellNames.Contains(name)) return false;
                return EmptyWorkingSet(handle);
            }
            finally { CloseHandle(handle); }
        }
    }
}
