using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Pel
{
    /// <summary>PeacefulEcoLauncher.exe --screenshot out.png：加载完界面后把 WebView2 渲染成 PNG，方便自查</summary>
    internal static class Screenshot
    {
        public static void Run(string outPath, int waitMs = 6500)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            // 按真实窗口尺寸截图（MainForm 默认 1360x840），否则会和用户实际看到的不一致
            var form = new MainForm { StartPosition = FormStartPosition.Manual };
            form.Location = new Point(0, 0);

            form.Ready += async () =>
            {
                await Task.Delay(waitMs);
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath)));
                    using (var fs = File.Create(outPath))
                    {
                        await form.Browser.CoreWebView2.CapturePreviewAsync(
                            Microsoft.Web.WebView2.Core.CoreWebView2CapturePreviewImageFormat.Png, fs);
                    }
                    // 再抓一次屏幕：这一步能看出窗口本身的圆角裁剪切得怎么样
                    var bounds = Rectangle.Inflate(form.Bounds, 30, 30);
                    using (var bmp = new Bitmap(bounds.Width, bounds.Height))
                    using (var g = Graphics.FromImage(bmp))
                    {
                        g.CopyFromScreen(bounds.Left, bounds.Top, 0, 0, bounds.Size);
                        bmp.Save(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(outPath)),
                            Path.GetFileNameWithoutExtension(outPath) + "-window.png"), ImageFormat.Png);
                    }
                    Log("screenshot ok: " + outPath);
                }
                catch (Exception e)
                {
                    Log("screenshot failed: " + e.Message);
                }
                form.Close();
            };

            Application.Run(form);
        }

        private static void Log(string s)
        {
            try
            {
                LogPaths.Append("截图", s);
            }
            catch { }
        }
    }
}
