using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Pel
{
    /// <summary>
    /// 剪贴板只能在 STA 线程访问。WinForms 的 Clipboard.SetText 在后台线程（MTA）会抛
    /// “在可以调用 OLE 之前，必须将当前线程设置为单线程单元(STA) 模式”，
    /// 表现为“复制失败”。所有复制入口统一走这里：
    /// 当前线程已是 STA 就直接执行，否则起一个 STA 线程并等它完成。
    /// </summary>
    internal static class ClipboardSafe
    {
        private const int CannotOpenClipboard = unchecked((int)0x800401D0);
        private static readonly int[] BusyRetryDelays = { 100, 200, 350, 500, 600 };

        internal static void SetText(string text)
        {
            if (text == null) throw new ArgumentNullException("text");
            // SetDataObject 自带“剪贴板被占用”重试，比 SetText 稳。
            Run(delegate { Clipboard.SetDataObject(text, true, 5, 100); });
        }

        internal static string ReadText()
        {
            string text = "";
            Run(() => { if (Clipboard.ContainsText()) text = Clipboard.GetText(); });
            return text;
        }

        internal static Task SetTextAsync(string text) =>
            WriteOnStaAsync(() => Clipboard.SetDataObject(text ?? throw new ArgumentNullException(nameof(text)), true, 1, 0), Thread.Sleep);

        internal static Task WriteOnStaAsync(Action write, Action<int> wait)
        {
            var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var thread = new Thread(() =>
            {
                try
                {
                    for (int attempt = 0; ; attempt++)
                    {
                        try { write(); break; }
                        catch (ExternalException ex) when (ex.ErrorCode == CannotOpenClipboard)
                        {
                            if (attempt == BusyRetryDelays.Length)
                                throw new InvalidOperationException("Windows 剪贴板暂时无法访问，请稍后重试。", ex);
                            wait(BusyRetryDelays[attempt]);
                        }
                    }
                    done.SetResult(true);
                }
                catch (Exception ex) { done.SetException(ex); }
            }) { IsBackground = true, Name = "PEL Clipboard" };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            return done.Task;
        }

        private static void Run(Action action)
        {
            if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
            {
                action();
                return;
            }
            Exception failure = null;
            var thread = new Thread(delegate ()
            {
                try { action(); }
                catch (Exception ex) { failure = ex; }
            });
            thread.IsBackground = true;
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            if (!thread.Join(5000)) throw new TimeoutException("访问剪贴板超时");
            if (failure != null) throw new InvalidOperationException(failure.Message, failure);
        }
    }
}
