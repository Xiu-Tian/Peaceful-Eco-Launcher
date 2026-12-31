using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading.Tasks;

namespace Pel
{
    /// <summary>
    /// 系统内存监控、待机缓存回收和手动深度清理。
    ///
    /// 监控使用公开 API：
    /// - GlobalMemoryStatusEx：物理内存
    /// - GetPerformanceInfo：提交量、提交上限、系统缓存
    ///
    /// 系统回收使用 Windows Native API：
    /// NtSetSystemInformation(SystemMemoryListInformation = 0x50)
    /// + MemoryEmptyWorkingSets (2，仅全系统) / MemoryFlushModifiedList (3，仅深度清理) / MemoryPurgeStandbyList (4)
    ///
    /// 该 Native 接口不是公开受支持的 SDK API；只在独立的管理员 helper 进程中执行，
    /// 普通清理只回收待机缓存；深度清理额外裁剪应用工作集、系统文件缓存并请求写回修改页。
    /// </summary>
    internal static class SystemMemoryCleanup
    {
        internal enum Mode { Standby, Protected, SystemWide }
        private const int SystemMemoryListInformation = 0x50;
        private const int MemoryEmptyWorkingSets = 2;
        private const int MemoryFlushModifiedList = 3;
        private const int MemoryPurgeStandbyList = 4;

        private const uint TOKEN_QUERY = 0x0008;
        private const uint TOKEN_ADJUST_PRIVILEGES = 0x0020;
        private const uint SE_PRIVILEGE_ENABLED = 0x00000002;
        private const int ERROR_NOT_ALL_ASSIGNED = 1300;
        private const int ERROR_CANCELLED = 1223;
        private const int HelperTimeoutMs = 15000;
        private const int DeepHelperTimeoutMs = 60000;
        private const uint StatusPrivilegeNotHeld = 0xC0000061u;
        // Only this explicit exit value is success. A normal or crashed process cannot
        // be mistaken for a successful cleanup just because it produced no result.
        private const int HelperSuccess = 0x50454C00;
        private const int HelperFailed = 0x50454C01;
        private const int HelperDeep = 0x50454D00;
        private const int HelperSystemWide = 0x50454E00;
        [Flags]
        private enum DeepSteps
        {
            WorkingSets = 1, FileCache = 2, Modified = 4, Standby = 8,
            All = WorkingSets | FileCache | Modified | Standby
        }
        private const uint HelperWin32 = 0x504D0000;

        [StructLayout(LayoutKind.Sequential)]
        private struct MEMORYSTATUSEX
        {
            public uint dwLength;
            public uint dwMemoryLoad;
            public ulong ullTotalPhys;
            public ulong ullAvailPhys;
            public ulong ullTotalPageFile;
            public ulong ullAvailPageFile;
            public ulong ullTotalVirtual;
            public ulong ullAvailVirtual;
            public ulong ullAvailExtendedVirtual;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PERFORMANCE_INFORMATION
        {
            public uint cb;
            public UIntPtr CommitTotal;
            public UIntPtr CommitLimit;
            public UIntPtr CommitPeak;
            public UIntPtr PhysicalTotal;
            public UIntPtr PhysicalAvailable;
            public UIntPtr SystemCache;
            public UIntPtr KernelTotal;
            public UIntPtr KernelPaged;
            public UIntPtr KernelNonpaged;
            public UIntPtr PageSize;
            public uint HandleCount;
            public uint ProcessCount;
            public uint ThreadCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct LUID
        {
            public uint LowPart;
            public int HighPart;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct LUID_AND_ATTRIBUTES
        {
            public LUID Luid;
            public uint Attributes;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct TOKEN_PRIVILEGES
        {
            public uint PrivilegeCount;
            public LUID_AND_ATTRIBUTES Privilege;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetSystemFileCacheSize(UIntPtr minimum, UIntPtr maximum, uint flags);

        [DllImport("psapi.dll", SetLastError = true)]
        private static extern bool GetPerformanceInfo(out PERFORMANCE_INFORMATION pPerformanceInformation, uint cb);

        [DllImport("ntdll.dll")]
        private static extern uint NtSetSystemInformation(int systemInformationClass, ref int systemInformation, int systemInformationLength);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool LookupPrivilegeValue(string systemName, string name, out LUID luid);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool AdjustTokenPrivileges(IntPtr tokenHandle, bool disableAllPrivileges,
            ref TOKEN_PRIVILEGES newState, uint bufferLength, IntPtr previousState, IntPtr returnLength);

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr handle);

        [StructLayout(LayoutKind.Sequential)]
        private struct PdhLargeValue
        {
            public uint Status;
            public long Value;
        }

        [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
        private static extern uint PdhOpenQueryW(string dataSource, UIntPtr userData, out IntPtr query);
        [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
        private static extern uint PdhAddEnglishCounterW(IntPtr query, string path, UIntPtr userData, out IntPtr counter);
        [DllImport("pdh.dll")]
        private static extern uint PdhCollectQueryData(IntPtr query);
        [DllImport("pdh.dll")]
        private static extern uint PdhGetFormattedCounterValue(IntPtr counter, uint format, IntPtr type, out PdhLargeValue value);
        [DllImport("pdh.dll")]
        private static extern uint PdhCloseQuery(IntPtr query);

        private static readonly string[] StandbyCounterPaths =
        {
            @"\Memory\Standby Cache Core Bytes",
            @"\Memory\Standby Cache Normal Priority Bytes",
            @"\Memory\Standby Cache Reserve Bytes",
        };

        internal static long? ReadStandbyBytes()
        {
            const uint formatLargeNoScaleNoCap = 0x400 | 0x1000 | 0x8000;
            IntPtr query = IntPtr.Zero;
            try
            {
                if (PdhOpenQueryW(null, UIntPtr.Zero, out query) != 0) return null;
                var counters = new IntPtr[StandbyCounterPaths.Length];
                for (int i = 0; i < counters.Length; i++)
                    if (PdhAddEnglishCounterW(query, StandbyCounterPaths[i], UIntPtr.Zero, out counters[i]) != 0)
                        return null;
                if (PdhCollectQueryData(query) != 0) return null;
                long total = 0;
                foreach (IntPtr counter in counters)
                {
                    if (PdhGetFormattedCounterValue(counter, formatLargeNoScaleNoCap, IntPtr.Zero, out var value) != 0
                        || value.Status > 1 || value.Value < 0) return null;
                    total = checked(total + value.Value);
                }
                return total;
            }
            catch { return null; } // Counter availability is independent of cleanup success.
            finally { if (query != IntPtr.Zero) PdhCloseQuery(query); }
        }

        private static MemorySnapshot CaptureCleanupSnapshot()
        {
            var snapshot = CaptureSnapshot();
            snapshot.StandbyBytes = ReadStandbyBytes();
            return snapshot;
        }

        public sealed class MemorySnapshot
        {
            public bool Available;
            public string CapturedAt = "";
            public long TotalPhysicalMb;
            public long AvailablePhysicalMb;
            public long? CommitUsedMb;
            public long? CommitLimitMb;
            public long? SystemCacheMb;
            public long? StandbyBytes;  // 只在清理前后采样，不加入常规内存轮询
            public long? ModifiedMb;   // 公开 API 无法可靠获取
            public string Error = "";

            public Dictionary<string, object> ToJson()
            {
                return new Dictionary<string, object>
                {
                    { "available", Available },
                    { "capturedAt", CapturedAt },
                    { "totalPhysicalMb", TotalPhysicalMb },
                    { "availablePhysicalMb", AvailablePhysicalMb },
                    { "commitUsedMb", CommitUsedMb.HasValue ? (object)CommitUsedMb.Value : null },
                    { "commitLimitMb", CommitLimitMb.HasValue ? (object)CommitLimitMb.Value : null },
                    { "systemCacheMb", SystemCacheMb.HasValue ? (object)SystemCacheMb.Value : null },
                    { "standbyMb", StandbyBytes.HasValue ? (object)(StandbyBytes.Value / (1024L * 1024L)) : null },
                    { "modifiedMb", ModifiedMb.HasValue ? (object)ModifiedMb.Value : null },
                    { "error", Error ?? "" },
                };
            }
        }

        public sealed class CleanupResult
        {
            public bool Enabled;
            public bool Attempted;
            public bool Success;
            internal Mode Scope;
            public bool Deep => Scope != Mode.Standby;
            public bool StandbyCleared;
            public bool WorkingSetsTrimmed;
            public bool FileCacheTrimmed;
            public bool ModifiedFlushed;
            public string Status = "skipped";
            public string Message = "";
            public string Operation = "回收 Standby Page List";
            public long DurationMs;
            public uint? NtStatus;
            public int Win32Error;
            public bool RequiresElevation;
            public MemorySnapshot Before;
            public MemorySnapshot After;

            // 净变化是估算：Windows 和其他程序可能在两次采样之间使用或重建缓存。
            public long? StandbyReducedBytes
            {
                get
                {
                    if (!(StandbyCleared || (Success && !Deep)) || Before?.StandbyBytes == null || After?.StandbyBytes == null) return null;
                    return Math.Max(0L, Before.StandbyBytes.Value - After.StandbyBytes.Value);
                }
            }

            public Dictionary<string, object> ToJson()
            {
                return new Dictionary<string, object>
                {
                    { "enabled", Enabled },
                    { "attempted", Attempted },
                    { "standbyReducedBytes", StandbyReducedBytes },
                    { "success", Success },
                    { "status", Status },
                    { "deep", Deep },
                    { "systemWide", Scope == Mode.SystemWide },
                    { "standbyCleared", StandbyCleared },
                    { "workingSetsTrimmed", WorkingSetsTrimmed },
                    { "fileCacheTrimmed", FileCacheTrimmed },
                    { "modifiedFlushed", ModifiedFlushed },
                    { "message", Message ?? "" },
                    { "operation", Operation ?? "" },
                    { "durationMs", DurationMs },
                    { "ntStatus", NtStatus.HasValue ? "0x" + NtStatus.Value.ToString("X8") : null },
                    { "win32Error", Win32Error },
                    { "requiresElevation", RequiresElevation },
                    { "before", Before != null ? Before.ToJson() : null },
                    { "after", After != null ? After.ToJson() : null },
                };
            }
        }

        public static MemorySnapshot CaptureSnapshot()
        {
            var snapshot = new MemorySnapshot
            {
                CapturedAt = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss zzz"),
                StandbyBytes = null,
                ModifiedMb = null,
            };
            try
            {
                var mem = new MEMORYSTATUSEX();
                mem.dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX));
                if (!GlobalMemoryStatusEx(ref mem))
                {
                    snapshot.Error = "GlobalMemoryStatusEx 失败，Win32=" + Marshal.GetLastWin32Error();
                    return snapshot;
                }
                snapshot.Available = true;
                snapshot.TotalPhysicalMb = ToMb(mem.ullTotalPhys);
                snapshot.AvailablePhysicalMb = ToMb(mem.ullAvailPhys);

                var pi = new PERFORMANCE_INFORMATION();
                pi.cb = (uint)Marshal.SizeOf(typeof(PERFORMANCE_INFORMATION));
                if (GetPerformanceInfo(out pi, pi.cb))
                {
                    ulong pageSize = pi.PageSize.ToUInt64();
                    snapshot.CommitUsedMb = ToMb(pi.CommitTotal.ToUInt64() * pageSize);
                    snapshot.CommitLimitMb = ToMb(pi.CommitLimit.ToUInt64() * pageSize);
                    snapshot.SystemCacheMb = ToMb(pi.SystemCache.ToUInt64() * pageSize);
                }
                else
                {
                    snapshot.Error = "GetPerformanceInfo 失败，Win32=" + Marshal.GetLastWin32Error();
                }
            }
            catch (Exception ex)
            {
                snapshot.Error = ex.Message;
            }
            return snapshot;
        }

        private static long ToMb(ulong bytes)
        {
            return (long)(bytes / 1024UL / 1024UL);
        }

        private static readonly object CleanupGate = new object();
        private static Task<CleanupResult> _activeCleanup;
        private static Mode _activeMode;

        public static Task<CleanupResult> RunAsync(bool enabled, Mode mode = Mode.Standby)
        {
            if (!enabled) return Task.FromResult(new CleanupResult());
            return RunOnceAsync(() => Run(true, CaptureCleanupSnapshot, IsAdministrator,
                elevate => LaunchHelper(elevate, mode), mode), mode);
        }

        // 同种清理共享 helper；不同模式不叠加，不占用第二个 UAC，也不改变自动清理范围。
        internal static Task<CleanupResult> RunOnceAsync(Func<CleanupResult> work, Mode mode = Mode.Standby)
        {
            lock (CleanupGate)
            {
                if (_activeCleanup != null && !_activeCleanup.IsCompleted)
                {
                    if (_activeMode == mode) return _activeCleanup;
                    return Task.FromResult(new CleanupResult
                    {
                        Enabled = true, Scope = mode, Message = "已有另一种内存清理正在进行",
                    });
                }
                _activeMode = mode;
                _activeCleanup = Task.Run(work);
                return _activeCleanup;
            }
        }

        // Dependencies are isolated so cancellation, timeouts and native failures can be
        // tested without opening UAC or modifying the machine's memory.
        internal static CleanupResult Run(bool enabled, Func<MemorySnapshot> capture,
            Func<bool> isAdministrator, Func<bool, int> launchHelper, Mode mode = Mode.Standby)
        {
            var result = new CleanupResult { Enabled = enabled, Scope = mode };
            if (result.Deep) result.Operation = (mode == Mode.SystemWide ? "裁剪全系统工作集" : "裁剪桌面应用工作集")
                + "和系统文件缓存、写回修改页并回收待机缓存";
            if (!enabled) return result;

            var stopwatch = Stopwatch.StartNew();
            try
            {
                result.Before = TryCapture(capture);
                result.RequiresElevation = !isAdministrator();
                int exitCode = launchHelper(result.RequiresElevation);
                result.Attempted = true;
                ApplyHelperExitCode(result, exitCode);
            }
            catch (Win32Exception ex) when (result.RequiresElevation && ex.NativeErrorCode == ERROR_CANCELLED)
            {
                result.Message = "已取消 Windows 管理员授权";
                result.Win32Error = ex.NativeErrorCode;
            }
            catch (Exception ex)
            {
                result.Status = "failed";
                result.Attempted = ex is TimeoutException;
                result.Message = ex.Message;
                if (ex is Win32Exception win32) result.Win32Error = win32.NativeErrorCode;
            }
            result.After = TryCapture(capture);
            result.DurationMs = stopwatch.ElapsedMilliseconds;
            return result;
        }

        private static MemorySnapshot TryCapture(Func<MemorySnapshot> capture)
        {
            try { return capture(); }
            catch (Exception ex) { return new MemorySnapshot { Error = ex.Message }; }
        }

        internal static string HelperArgument(Mode mode)
        {
            switch (mode)
            {
                case Mode.Standby: return "--memory-clean";
                case Mode.Protected: return "--memory-clean-deep";
                case Mode.SystemWide: return "--memory-clean-system";
                default: throw new ArgumentOutOfRangeException(nameof(mode));
            }
        }

        private static int LaunchHelper(bool elevate, Mode mode)
        {
            var start = new ProcessStartInfo(Assembly.GetExecutingAssembly().Location, HelperArgument(mode))
            {
                UseShellExecute = elevate,
                Verb = elevate ? "runas" : "",
                CreateNoWindow = !elevate,
                WindowStyle = ProcessWindowStyle.Hidden,
                WorkingDirectory = Environment.SystemDirectory,
            };
            // ShellExecute may wait for the user's UAC choice. The child timeout starts
            // only once consent is given and the OS returns a process handle.
            using (var process = Process.Start(start))
            {
                if (process == null) throw new InvalidOperationException("未能获取内存清理进程");
                if (!process.WaitForExit(mode == Mode.Standby ? HelperTimeoutMs : DeepHelperTimeoutMs))
                {
                    try { process.Kill(); } catch (Win32Exception) { } catch (InvalidOperationException) { }
                    throw new TimeoutException("内存清理进程超时，未确认清理结果");
                }
                return process.ExitCode;
            }
        }

        private static void ApplyHelperExitCode(CleanupResult result, int exitCode)
        {
            uint code = unchecked((uint)exitCode);
            result.Status = "failed";
            if (!result.Deep && exitCode == HelperSuccess)
            {
                result.Success = true;
                result.Status = "success";
                result.NtStatus = 0;
                result.StandbyCleared = true;
                result.Message = "Windows 已完成 Standby 缓存回收";
            }
            else if (result.Deep && (exitCode & ~(int)DeepSteps.All) == (result.Scope == Mode.SystemWide ? HelperSystemWide : HelperDeep))
            {
                string workingSets = result.Scope == Mode.SystemWide ? "全系统工作集" : "应用工作集";
                var steps = (DeepSteps)(exitCode & (int)DeepSteps.All);
                result.WorkingSetsTrimmed = (steps & DeepSteps.WorkingSets) != 0;
                result.FileCacheTrimmed = (steps & DeepSteps.FileCache) != 0;
                result.ModifiedFlushed = (steps & DeepSteps.Modified) != 0;
                result.StandbyCleared = (steps & DeepSteps.Standby) != 0;
                result.Success = steps == DeepSteps.All;
                if (result.Success)
                {
                    result.Status = "success";
                    result.NtStatus = 0;
                    result.Message = "已裁剪" + workingSets + "和系统文件缓存，已请求写回修改页并回收待机缓存";
                    return;
                }
                if (steps != 0) result.Status = "partial";
                var missing = new List<string>();
                if (!result.WorkingSetsTrimmed) missing.Add(workingSets);
                if (!result.FileCacheTrimmed) missing.Add("系统文件缓存");
                if (!result.ModifiedFlushed) missing.Add("修改页写回");
                if (!result.StandbyCleared) missing.Add("待机缓存");
                result.Message = "未完成：" + string.Join("、", missing);
            }
            else if ((code & 0xFFFF0000u) == HelperWin32)
            {
                result.Win32Error = (int)(code & 0xFFFFu);
                result.Message = "无法启用内存清理权限（Win32=" + result.Win32Error + "）";
            }
            else if ((code & 0xC0000000u) == 0xC0000000u)
            {
                result.NtStatus = code;
                result.Message = "Windows 拒绝清理或辅助进程异常退出（0x" + code.ToString("X8") + "）";
            }
            else
            {
                result.Message = "内存清理辅助进程未确认成功（退出码 0x" + code.ToString("X8") + "）";
            }
        }

        /// <summary>只在短生命周期子进程中执行，不写文件、不初始化 WebView2 或 Store。</summary>
        public static int RunHelper(Mode mode)
        {
            try
            {
                bool canManageLists = EnablePrivilege("SeProfileSingleProcessPrivilege", out int win32);
                if (mode == Mode.Standby && !canManageLists)
                    return win32 > 0 && win32 <= ushort.MaxValue ? (int)(HelperWin32 | (uint)win32) : HelperFailed;
                return ExecuteCleanupCommands(mode, MemoryWorkingSetCleanup.TrimOtherDesktopApps, TrimFileCache,
                    command => canManageLists ? RunListCommand(command) : StatusPrivilegeNotHeld);
            }
            catch { return HelperFailed; }
        }

        private static uint RunListCommand(int command)
        {
            return NtSetSystemInformation(SystemMemoryListInformation, ref command, sizeof(int));
        }

        private static bool TrimFileCache()
        {
            if (!EnablePrivilege("SeIncreaseQuotaPrivilege", out _)) return false;
            // SIZE_T(-1) trims the cache once. Zero flags preserve the current hard-limit policy.
            var flush = UIntPtr.Size == 8 ? new UIntPtr(ulong.MaxValue) : new UIntPtr(uint.MaxValue);
            return SetSystemFileCacheSize(flush, flush, 0);
        }

        internal static int ExecuteCleanupCommands(Mode mode, Func<bool> trimOtherApps,
            Func<bool> trimFileCache, Func<int, uint> listCommand)
        {
            if (mode == Mode.Standby)
            {
                uint status = listCommand(MemoryPurgeStandbyList);
                return status == 0 ? HelperSuccess : unchecked((int)status);
            }
            if (mode != Mode.Protected && mode != Mode.SystemWide) return HelperFailed;

            // Each step can fail independently. Purge last so newly reclaimable pages are included.
            DeepSteps completed = 0;
            void TryStep(DeepSteps step, Func<bool> run)
            {
                try { if (run()) completed |= step; }
                catch { /* Missing API or unsupported operation: report the missing step. */ }
            }
            // 系统命令不能排除游戏或启动器，只允许用户明确选择的全系统模式使用。
            if (mode == Mode.SystemWide)
                TryStep(DeepSteps.WorkingSets, () => listCommand(MemoryEmptyWorkingSets) == 0);
            else
                TryStep(DeepSteps.WorkingSets, trimOtherApps);
            TryStep(DeepSteps.FileCache, trimFileCache);
            TryStep(DeepSteps.Modified, () => listCommand(MemoryFlushModifiedList) == 0);
            TryStep(DeepSteps.Standby, () => listCommand(MemoryPurgeStandbyList) == 0);
            return (mode == Mode.SystemWide ? HelperSystemWide : HelperDeep) | (int)completed;
        }

        private static bool IsAdministrator()
        {
            try
            {
                using (var identity = WindowsIdentity.GetCurrent())
                    return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch { return false; }
        }

        private static bool EnablePrivilege(string privilegeName, out int win32Error)
        {
            win32Error = 0;
            IntPtr token = IntPtr.Zero;
            try
            {
                if (!OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY | TOKEN_ADJUST_PRIVILEGES, out token))
                {
                    win32Error = Marshal.GetLastWin32Error();
                    return false;
                }
                LUID luid;
                if (!LookupPrivilegeValue(null, privilegeName, out luid))
                {
                    win32Error = Marshal.GetLastWin32Error();
                    return false;
                }
                var tp = new TOKEN_PRIVILEGES
                {
                    PrivilegeCount = 1,
                    Privilege = new LUID_AND_ATTRIBUTES
                    {
                        Luid = luid,
                        Attributes = SE_PRIVILEGE_ENABLED,
                    },
                };
                SetLastError(0);
                bool ok = AdjustTokenPrivileges(token, false, ref tp,
                    (uint)Marshal.SizeOf(typeof(TOKEN_PRIVILEGES)), IntPtr.Zero, IntPtr.Zero);
                int last = Marshal.GetLastWin32Error();
                if (!ok || last == ERROR_NOT_ALL_ASSIGNED)
                {
                    win32Error = last;
                    return false;
                }
                return true;
            }
            finally
            {
                if (token != IntPtr.Zero) CloseHandle(token);
            }
        }

        [DllImport("kernel32.dll")]
        private static extern void SetLastError(uint errorCode);
    }
}
