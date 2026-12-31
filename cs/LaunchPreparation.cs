using System;
using System.Collections.Generic;
using System.Threading;

namespace Pel
{
    // Startup inspection has its own transient status, outside Tasks and download history.
    internal static class LaunchPreparation
    {
        private static readonly object Sync = new object();
        private static string id = "", gameDir = "", state = "idle", phase = "", runId = "";
        private static int percent;
        private static bool cancelRequested;
        private static CancellationTokenSource cancellation = new CancellationTokenSource();
        public static bool Inspecting { get { lock (Sync) return IsActiveState(state); } }
        public static CancellationToken Token { get { lock (Sync) return cancellation.Token; } }
        public static bool CancelRequested { get { lock (Sync) return cancelRequested; } }
        public static bool IsRepairing { get { lock (Sync) return state == "repairing"; } }

        private static bool IsActiveState(string value)
        {
            return value == "checking" || value == "account" || value == "authlib" || value == "repairing"
                || value == "starting" || value == "memoryCleanup" || value == "launching";
        }

        public static void Begin(string version, string root)
        {
            lock (Sync)
            {
                try { cancellation.Dispose(); } catch { }
                cancellation = new CancellationTokenSource();
                cancelRequested = false;
                runId = Guid.NewGuid().ToString("N");
                id = version; gameDir = root ?? ""; state = "checking"; phase = "检查启动文件"; percent = 0;
            }
        }

        public static bool Cancel(string expectedRunId)
        {
            CancellationTokenSource source;
            lock (Sync)
            {
                if (string.IsNullOrEmpty(expectedRunId) || expectedRunId != runId
                    || !IsActiveState(state) || state == "launching") return false;
                if (cancelRequested) return true;
                cancelRequested = true;
                phase = "正在取消启动…";
                source = cancellation;
            }
            try { source.Cancel(); } catch { }
            return true;
        }

        public static void ThrowIfCancellationRequested()
        { Token.ThrowIfCancellationRequested(); }

        /// <summary>与取消请求原子竞争；进入创建游戏进程阶段后不再接受取消。</summary>
        public static bool TryBeginProcessStart()
        {
            lock (Sync)
            {
                if (cancelRequested || cancellation.IsCancellationRequested) return false;
                state = "launching";
                phase = "正在创建游戏进程…";
                percent = 100;
                return true;
            }
        }

        public static void Report(InstallProgress progress)
        {
            ThrowIfCancellationRequested();
            lock (Sync)
            {
                phase = progress.Phase;
                double ratio = progress.Total > 0 ? (double)progress.Done / progress.Total : 0;
                int next = phase.Contains("资源文件") ? (int)(30 + 70 * ratio)
                    : phase.Contains("运行库") ? (int)(5 + 25 * ratio) : 5;
                percent = Math.Min(100, Math.Max(percent, next));
                if (progress.Total > 0) phase += "（" + progress.Done + "/" + progress.Total + "）";
            }
        }
        public static void Change(string value)
        {
            lock (Sync)
            {
                state = value;
                phase = value == "repairing" ? "正在补全缺失文件，可在任务页查看"
                    : value == "account" ? "正在检查账号凭据"
                    : value == "authlib" ? "正在准备外置登录组件并读取验证服务器配置"
                    : value == "memoryCleanup" ? "正在清理系统内存；若出现 Windows 授权窗口，可取消并继续启动"
                    : "文件检查完成，正在启动";
                percent = value == "account" || value == "authlib" ? Math.Max(percent, 5)
                    : value == "repairing" ? Math.Min(percent, 99) : 100;
            }
        }
        public static void Reset()
        {
            lock (Sync)
            {
                try { cancellation.Dispose(); } catch { }
                cancellation = new CancellationTokenSource();
                cancelRequested = false;
                runId = ""; id = ""; gameDir = ""; state = "idle"; phase = ""; percent = 0;
            }
        }
        public static object Snapshot()
        {
            lock (Sync) return new Dictionary<string, object>
            {
                { "id", id }, { "gameDir", gameDir }, { "runId", runId }, { "state", state }, { "phase", phase },
                { "percent", percent }, { "cancelRequested", cancelRequested },
                { "cancellable", IsActiveState(state) && state != "launching" && !cancelRequested },
            };
        }
    }
}
