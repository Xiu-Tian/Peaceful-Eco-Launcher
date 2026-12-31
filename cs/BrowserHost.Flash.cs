using System;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Web.WebView2.Core;

namespace Pel
{
    internal sealed partial class BrowserHost
    {
        // Synthetic HTTPS origin. No host objects, directories or install commands.
        private const string FlashOrigin = "https://pel-ruffle.invalid/";
        private string flashState = "";
        private long flashBytes;
        private bool flashDismissed;
        private CancellationTokenSource flashOperation;
        private CancellationTokenSource flashMovie;
        private RufflePackage flashPackage;

        internal static bool IsFlashPage(string address)
        {
            return Uri.TryCreate(address, UriKind.Absolute, out var uri)
                && (uri.Scheme == "https" || uri.Scheme == "http") && uri.IsDefaultPort && uri.UserInfo == ""
                && (uri.Host == "www.4399.com" || uri.Host == "4399.com")
                && Regex.IsMatch(uri.AbsolutePath, @"^/flash/(?:[0-9]+(?:_[0-9]+)?|swf(?:_unilogin)?)\.html?$",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }

        private bool CanUseFlash(CoreWebView2 core) =>
            !disposed && core != null && web?.CoreWebView2 == core && !flashDismissed
            && !awaitingUpdateDownload && pendingDownload == null && IsFlashPage(core.Source);

        private void ResetFlash()
        {
            flashOperation?.Cancel();
            flashOperation = null;
            flashMovie?.Cancel();
            flashMovie?.Dispose();
            flashMovie = null;
            flashPackage = null;
            flashDismissed = false;
            flashBytes = 0;
            if (flashState != "") { flashState = ""; Publish(); }
        }

        private async Task AttachFlashAsync(CoreWebView2 core)
        {
            using var stream = typeof(BrowserHost).Assembly.GetManifestResourceStream("BrowserFlash.js");
            if (stream == null) return;
            using var reader = new StreamReader(stream, Encoding.UTF8);
            core.AddWebResourceRequestedFilter(FlashOrigin + "*", CoreWebView2WebResourceContext.All);
            core.WebResourceRequested += (sender, args) =>
            {
                if (args.Request.Uri.StartsWith(FlashOrigin, StringComparison.Ordinal))
                    ServeFlashAsync(core, args);
            };
            await core.AddScriptToExecuteOnDocumentCreatedAsync(reader.ReadToEnd());
        }

        private async void ServeFlashAsync(CoreWebView2 core, CoreWebView2WebResourceRequestedEventArgs args)
        {
            using var pending = args.GetDeferral();
            try
            {
                string headers = "Access-Control-Allow-Origin: *\r\nCache-Control: no-store\r\n" +
                    "X-Content-Type-Options: nosniff\r\nCross-Origin-Resource-Policy: cross-origin\r\n";
                args.Response = environment.CreateWebResourceResponse(null, 403, "Forbidden", headers);
                if (args.Request.Method != "GET" || !CanUseFlash(core)) return;
                string resource = args.Request.Uri.Substring(FlashOrigin.Length);
                string mime = "text/plain";
                byte[] data;
                if (resource == "detect")
                {
                    // The page may only request detection. Installation requires a
                    // separate command from the trusted launcher toolbar.
                    if (flashOperation == null && flashState == "" && flashPackage == null)
                        await LoadFlashAsync(core, false);
                    if (!CanUseFlash(core)) return;
                    data = Encoding.ASCII.GetBytes(flashPackage == null ? "waiting" : "available");
                }
                else if (flashPackage != null && (resource == "ready" || resource == "unsupported"))
                {
                    if (flashState != resource) { flashState = resource; Publish(); }
                    data = Array.Empty<byte>();
                }
                else if (resource.StartsWith("movie/", StringComparison.Ordinal))
                {
                    // At most one public movie per navigation, accessible only
                    // from the site named by the CDN's Flash policy.
                    if (flashPackage == null || flashMovie != null ||
                        new Uri(core.Source).GetLeftPart(UriPartial.Authority) != FlashSiteMovie.Origin ||
                        args.Request.Headers.GetHeader("Origin") != FlashSiteMovie.Origin) return;
                    var operation = flashMovie = new CancellationTokenSource();
                    data = await FlashSiteMovie.ReadAsync(resource.Substring(6), operation.Token);
                    if (data == null || operation != flashMovie || !CanUseFlash(core)) return;
                    mime = "application/octet-stream";
                    headers = "Access-Control-Allow-Origin: " + FlashSiteMovie.Origin + "\r\n" +
                        "Cache-Control: no-store\r\nX-Content-Type-Options: nosniff\r\n";
                }
                else
                {
                    var package = flashPackage;
                    if (package == null || resource.Length > 80) return;
                    data = await Task.Run(() => package.TryGetFile(resource, out var file) ? file : null);
                    if (data == null || package != flashPackage || !CanUseFlash(core)) return;
                    mime = resource.EndsWith(".wasm", StringComparison.Ordinal) ? "application/wasm" : "text/javascript";
                }
                args.Response = environment.CreateWebResourceResponse(new MemoryStream(data, false),
                    200, "OK", headers + "Content-Type: " + mime + "\r\n");
            }
            catch (Exception ex)
            {
                if (!disposed) Geode.Core.Log.Warn("Flash 组件资源读取失败：" + ex.GetType().Name);
            }
        }

        private void HandleFlashAction(string action)
        {
            var core = web?.CoreWebView2;
            if (!CanUseFlash(core)) return;
            if (action == "flash-cancel")
            {
                ResetFlash();
                flashDismissed = true;
                return;
            }
            if (flashOperation == null && (flashState == "offer" || flashState == "failed"))
                _ = LoadFlashAsync(core, true);
        }

        private async Task LoadFlashAsync(CoreWebView2 core, bool download)
        {
            using var request = new CancellationTokenSource();
            flashOperation = request;
            try
            {
                IProgress<long> progress = null;
                if (download)
                {
                    flashState = "downloading";
                    flashBytes = 0;
                    Publish();
                    progress = new Progress<long>(count =>
                    {
                        if (flashOperation != request || !CanUseFlash(core)) return;
                        flashBytes = count;
                        Publish();
                    });
                }
                var package = await RufflePackage.LoadAsync(download, progress, request.Token);
                if (flashOperation != request || !CanUseFlash(core)) return;
                flashPackage = package;
                flashState = package == null ? "offer" : "";
                Publish();
                // Start with the original page, not its "missing plugin" fallback.
                if (download && package != null) core.Reload();
            }
            catch (OperationCanceledException) when (request.IsCancellationRequested) { }
            catch (Exception ex)
            {
                if (flashOperation != request || disposed) return;
                Geode.Core.Log.Warn("Flash 组件加载失败：" + ex.GetType().Name);
                flashState = "failed";
                Publish();
            }
            finally { if (flashOperation == request) flashOperation = null; }
        }
    }
}
