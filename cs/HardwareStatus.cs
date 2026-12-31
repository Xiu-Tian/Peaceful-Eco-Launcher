using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Pel
{
    internal static class HardwareStatus
    {
        private static readonly object Gate = new object();
        private static object cached;
        private static DateTime sampled;
        private static readonly Lazy<string> Cpu = new Lazy<string>(() =>
        {
            try
            {
                using (var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0"))
                    return Convert.ToString(key.GetValue("ProcessorNameString")).Trim();
            }
            catch { return "未能读取处理器"; }
        });

        [StructLayout(LayoutKind.Sequential)]
        private struct Adapter { public uint Handle; public uint LuidLow; public int LuidHigh; public uint Sources; public int Preferred; }
        // D3DKMT_PTR is 8-byte aligned, including in a 32-bit process.
        [StructLayout(LayoutKind.Explicit, Size = 16)]
        private struct Enumeration { [FieldOffset(0)] public uint Count; [FieldOffset(8)] public IntPtr Adapters; }
        [StructLayout(LayoutKind.Explicit, Size = 24)]
        private struct Query { [FieldOffset(0)] public uint Handle; [FieldOffset(4)] public uint Type; [FieldOffset(8)] public IntPtr Data; [FieldOffset(16)] public uint Size; }
        [DllImport("gdi32.dll")] private static extern int D3DKMTEnumAdapters2(ref Enumeration data);
        [DllImport("gdi32.dll")] private static extern int D3DKMTQueryAdapterInfo(ref Query data);
        [DllImport("gdi32.dll")] private static extern int D3DKMTCloseAdapter(ref uint handle);
        [DllImport("kernel32.dll")] private static extern bool GetPhysicallyInstalledSystemMemory(out ulong kilobytes);

        private static IntPtr Buffer(int size)
        {
            var ptr = Marshal.AllocHGlobal(size);
            Marshal.Copy(new byte[size], 0, ptr, size);
            return ptr;
        }

        private static List<object> ReadGpus()
        {
            var result = new List<object>();
            const int capacity = 64;
            int stride = Marshal.SizeOf(typeof(Adapter));
            var storage = Buffer(capacity * stride);
            var enumeration = new Enumeration { Count = capacity, Adapters = storage };
            bool opened = false;
            try
            {
                if (D3DKMTEnumAdapters2(ref enumeration) < 0) return result;
                opened = true;
                for (int i = 0; i < Math.Min(enumeration.Count, capacity); i++)
                {
                    var adapter = (Adapter)Marshal.PtrToStructure(IntPtr.Add(storage, i * stride), typeof(Adapter));
                    var registry = Buffer(260 * 2 * 4);
                    var performance = Buffer(64);
                    var segments = Buffer(24);
                    try
                    {
                        var query = new Query { Handle = adapter.Handle, Type = 8, Data = registry, Size = 260 * 2 * 4 };
                        if (D3DKMTQueryAdapterInfo(ref query) < 0) continue;
                        string name = Marshal.PtrToStringUni(registry, 260).TrimEnd('\0').Trim();
                        if (string.IsNullOrWhiteSpace(name) || name.IndexOf("Basic Render", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                        // D3DKMT_SEGMENTSIZEINFO contains three 64-bit byte counts.
                        // Read dedicated video memory for this adapter, excluding shared RAM.
                        query.Type = 3; // KMTQAITYPE_GETSEGMENTSIZE
                        query.Data = segments;
                        query.Size = 24;
                        double? dedicatedMemoryMb = null;
                        if (D3DKMTQueryAdapterInfo(ref query) >= 0)
                        {
                            long bytes = Marshal.ReadInt64(segments);
                            if (bytes >= 0) dedicatedMemoryMb = bytes / (1024.0 * 1024.0);
                        }
                        query.Type = 62; // KMTQAITYPE_ADAPTERPERFDATA (WDDM 2.4+)
                        query.Data = performance;
                        query.Size = 64;
                        double? temperature = null;
                        if (D3DKMTQueryAdapterInfo(ref query) >= 0)
                        {
                            int deciCelsius = Marshal.ReadInt32(performance, 56);
                            if (deciCelsius > 0 && deciCelsius < 1500) temperature = deciCelsius / 10.0;
                        }
                        result.Add(new Dictionary<string, object> { { "name", name }, { "temperature", temperature }, { "dedicatedMemoryMb", dedicatedMemoryMb } });
                    }
                    finally { Marshal.FreeHGlobal(registry); Marshal.FreeHGlobal(performance); Marshal.FreeHGlobal(segments); }
                }
            }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }
            finally
            {
                if (opened)
                    for (int i = 0; i < Math.Min(enumeration.Count, capacity); i++)
                    {
                        uint handle = (uint)Marshal.ReadInt32(storage, i * stride);
                        if (handle != 0) D3DKMTCloseAdapter(ref handle);
                    }
                Marshal.FreeHGlobal(storage);
            }
            return result;
        }

        public static object Snapshot()
        {
            lock (Gate)
            {
                if (cached != null && (DateTime.UtcNow - sampled).TotalMilliseconds < 800) return cached;
                Mem.Refresh();
                ulong installedKb;
                double memoryMb = GetPhysicallyInstalledSystemMemory(out installedKb) ? installedKb / 1024.0 : Mem.TotalMb;
                cached = new Dictionary<string, object> {
                    { "cpu", Cpu.Value }, { "memoryMb", memoryMb }, { "gpus", ReadGpus() }
                };
                sampled = DateTime.UtcNow;
                return cached;
            }
        }
    }
}
