using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;

namespace Pel
{
    internal sealed class GameProcessLog : IDisposable
    {
        private readonly StreamWriter writer;
        private readonly List<string> tail;
        private readonly Action<string> onLine;
        private readonly Action<string, IOException> onFailure;
        private readonly TaskCompletionSource<bool> stdoutEof = NewSignal(), stderrEof = NewSignal();
        private bool closed, failureReported;

        internal GameProcessLog(StreamWriter writer, List<string> tail, Action<string> onLine = null,
            Action<string, IOException> onFailure = null)
        {
            this.writer = writer;
            this.tail = tail;
            this.onLine = onLine;
            this.onFailure = onFailure;
        }

        private void ReportFailure(string stage, IOException error)
        {
            if (failureReported) return;
            failureReported = true;
            try { onFailure?.Invoke(stage, error); }
            catch { /* A diagnostic sink must not interrupt child output. */ }
        }

        private static TaskCompletionSource<bool> NewSignal() =>
            new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        internal void Stdout(string line) => Receive(line, stdoutEof);
        internal void Stderr(string line) => Receive(line, stderrEof);

        private void Receive(string line, TaskCompletionSource<bool> eof)
        {
            // Process delivers a null DataReceived value when the pipe is drained.
            if (line == null) { eof.TrySetResult(true); return; }
            lock (tail)
            {
                if (closed) return;
                onLine?.Invoke(line);
                try { writer.WriteLine(line); writer.Flush(); } catch (IOException ex) { ReportFailure("write", ex); }
                tail.Add(line);
                if (tail.Count > 200) tail.RemoveAt(0);
            }
        }

        internal async Task<List<string>> FinishAsync(int? exitCode, TimeSpan drainTimeout)
        {
            var drained = Task.WhenAll(stdoutEof.Task, stderrEof.Task);
            // A descendant can keep an inherited pipe open after the game exits.
            await Task.WhenAny(drained, Task.Delay(drainTimeout)).ConfigureAwait(false);
            lock (tail)
            {
                if (!closed)
                {
                    try
                    {
                        if (!drained.IsCompleted) writer.WriteLine("# 游戏已退出，等待输出结束超时，日志可能不完整。");
                        writer.WriteLine("# 退出码 " + exitCode);
                    }
                    catch (IOException ex) { ReportFailure("finalize", ex); }
                    finally { Dispose(); }
                }
                return new List<string>(tail);
            }
        }

        public void Dispose()
        {
            lock (tail)
            {
                if (closed) return;
                closed = true;
                try { writer.Dispose(); } catch (IOException ex) { ReportFailure("close", ex); }
            }
        }
    }
}
