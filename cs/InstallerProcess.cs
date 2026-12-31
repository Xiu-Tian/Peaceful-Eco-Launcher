using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Pel
{
    internal static class InstallerProcess
    {
        internal sealed class Result { public int ExitCode; public string Output; }

        internal static async Task<Result> RunAsync(ProcessStartInfo start, CancellationToken ct, TimeSpan limit,
            Action<string> onOutputLine = null)
        {
            using var performance = Geode.Core.DownloadPerformance.Measure("install.external-process");
            ct.ThrowIfCancellationRequested();
            using (var process = Process.Start(start))
            {
                var log = new StringBuilder();
                object gate = new object();
                DataReceivedEventHandler append = (sender, args) =>
                {
                    if (args.Data == null) return;
                    lock (gate)
                    {
                        if (log.Length > 128 * 1024) log.Remove(0, 64 * 1024);
                        log.AppendLine(args.Data);
                    }
                    if (onOutputLine != null)
                    {
                        try { onOutputLine(args.Data); }
                        catch (Exception ex) { Geode.Core.Log.Warn("安装器进度回调失败：" + ex.Message); }
                    }
                };
                process.OutputDataReceived += append;
                process.ErrorDataReceived += append;
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
                var timer = Stopwatch.StartNew();
                try
                {
                    while (!process.WaitForExit(0))
                    {
                        ct.ThrowIfCancellationRequested();
                        if (timer.Elapsed > limit) throw new TimeoutException("安装器执行超时");
                        await Task.Delay(150, ct).ConfigureAwait(false);
                    }
                    ct.ThrowIfCancellationRequested();
                    process.WaitForExit(3000);
                    lock (gate) return new Result { ExitCode = process.ExitCode, Output = log.ToString() };
                }
                finally
                {
                    // Disposing Process only closes our handle. It does not stop Java,
                    // which would keep installer JARs locked during installation rollback.
                    if (!process.HasExited) StopOwnedTree(process);
                }
            }
        }

        private static void StopOwnedTree(Process process)
        {
            try
            {
                var start = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "taskkill.exe"),
                    "/PID " + process.Id + " /T /F")
                {
                    UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardOutput = true, RedirectStandardError = true
                };
                using (var kill = Process.Start(start))
                {
                    kill.BeginOutputReadLine(); kill.BeginErrorReadLine();
                    if (!kill.WaitForExit(5000)) { try { kill.Kill(); } catch { } }
                }
            }
            catch (Exception ex) { Geode.Core.Log.Warn("停止安装器进程树失败：" + ex.Message); }
            if (!process.WaitForExit(3000))
            {
                process.Kill();
                if (!process.WaitForExit(3000)) throw new IOException("无法停止本次安装器，请关闭其 Java 进程后重试");
            }
        }
    }
}
