using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.Web.WebView2.Core;

namespace Pel
{
    // One opt-in, automatic toolbar click. Nothing survives a navigation,
    // cancellation or another update. Never inspect headers or request bodies.
    internal sealed class QuarkRecycle : IDisposable
    {
        internal const string Skipped = "未确认本次新副本，已跳过网盘清理。";
        private const string Unknown = "未能确认夸克回收结果。";
        private readonly CoreWebView2 core;
        private readonly string page, share, moduleName;
        private readonly long started = Now();
        private bool disposed, clicked, observedSave, observedDownload, bound, used;
        private string taskId, downloadFid, pendingKey;
        private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        internal QuarkRecycle(CoreWebView2 core, string share, string moduleName)
        {
            this.core = core;
            this.share = share;
            this.moduleName = moduleName;
            page = core.Source;
            try
            {
                // Attachment downloads can start a provisional navigation
                // without ever changing the document. Reject actual changes.
                core.SourceChanged += OnSourceChanged;
                core.ContentLoading += OnContentLoading;
                core.WebResourceResponseReceived += OnResponse;
            }
            catch { Dispose(); throw; }
        }

        internal void ConfirmClick() { clicked = true; }

        private void OnSourceChanged(object sender, CoreWebView2SourceChangedEventArgs e) => Dispose();
        private void OnContentLoading(object sender, CoreWebView2ContentLoadingEventArgs e) => Dispose();

        internal void BindDownload()
        {
            // Never associate a subsequent manual attempt with a past click.
            if (disposed || bound || !observedSave || !observedDownload || Now() - started > 10000)
            { Dispose(); return; }
            bound = true;
        }

        internal static string ReceiptKind(string method, string url)
        {
            if (method != "POST" || !Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
                uri.Scheme != "https" || !uri.IsDefaultPort || uri.UserInfo.Length != 0 ||
                uri.Fragment.Length != 0) return null;
            // Quark Web 4.6.11 uses a separate share host. Only the save
            // receipt can come from there; downloads still use the PC host.
            bool pc = uri.Host == "drive-pc.quark.cn";
            if ((pc || uri.Host == "drive-h.quark.cn") &&
                uri.AbsolutePath == "/1/clouddrive/share/sharepage/save") return "save";
            return pc && uri.AbsolutePath == "/1/clouddrive/file/download" ? "download" : null;
        }

        internal static string ReadReceiptId(string json, bool save)
        {
            var result = Json.Parse(json);
            if (!Equals(Json.Pick(result, "status"), 200) || !Equals(Json.Pick(result, "code"), 0)) return null;
            string id;
            if (save) id = Json.Pick(result, "data", "task_id") as string;
            else
            {
                var files = Json.Arr(Json.Pick(result, "data"));
                if (files.Length != 1) return null;
                id = Json.Pick(files[0], "fid") as string;
            }
            return id != null && Regex.IsMatch(id, @"\A[0-9a-fA-F]{32}\z") ? id : null;
        }

        private async void OnResponse(object sender, CoreWebView2WebResourceResponseReceivedEventArgs e)
        {
            try
            {
                if (disposed) return;
                string kind = ReceiptKind(e.Request.Method, e.Request.Uri);
                if (kind == null) return;
                bool save = kind == "save";
                if (used || (save ? observedSave : observedDownload) || page != core.Source ||
                    Now() - started > 10000 || e.Response.StatusCode != 200)
                { Dispose(); return; }
                if (save) observedSave = true; else observedDownload = true;
                using (var stream = await e.Response.GetContentAsync())
                using (var reader = new StreamReader(stream, Encoding.UTF8))
                {
                    var buffer = new char[32769];
                    int count = await reader.ReadBlockAsync(buffer, 0, buffer.Length);
                    if (disposed || used || count == buffer.Length) return;
                    string id = ReadReceiptId(new string(buffer, 0, count), save);
                    if (save) taskId = id; else downloadFid = id;
                }
            }
            catch { Dispose(); }
        }

        internal async Task<string> AfterVerificationAsync(string path)
        {
            if (disposed || used || !clicked || !bound || taskId == null || downloadFid == null || Now() - started > 180000)
            {
                Geode.Core.Log.Info("[updater] 夸克回收跳过：click=" + clicked + ", bound=" + bound
                    + ", saveResponse=" + observedSave + ", downloadResponse=" + observedDownload
                    + ", validPair=" + (taskId != null && downloadFid != null) + ", canceled=" + disposed);
                return Skipped;
            }
            used = true;
            // MD5 is only a compatibility check against Quark file metadata.
            // The updater or module installer already checked the pinned SHA-256.
            var fingerprint = await Task.Run(() =>
            {
                using (var file = File.OpenRead(path))
                using (var hash = MD5.Create())
                    return (file.Length, BitConverter.ToString(hash.ComputeHash(file)).Replace("-", "").ToLowerInvariant());
            });
            if (disposed || page != core.Source) return Skipped;
            string script;
            using (var stream = typeof(QuarkRecycle).Assembly.GetManifestResourceStream("QuarkRecycle.js"))
            using (var reader = new StreamReader(stream)) script = reader.ReadToEnd();
            var key = pendingKey = "__pelRecycle" + Guid.NewGuid().ToString("N");
            long deadline = Now() + 5500;
            var args = Json.Stringify(new object[] { share, key, taskId, downloadFid, started,
                fingerprint.Item1, fingerprint.Item2, deadline, moduleName });
            var attempt = RunAsync(script + "(..." + args + ")", key, deadline);
            return await Task.WhenAny(attempt, Task.Delay(6000)) == attempt ? await attempt : Unknown;
        }

        private async Task<string> RunAsync(string script, string key, long deadline)
        {
            try
            {
                if (await core.ExecuteScriptAsync(script) != "true") { pendingKey = null; return Skipped; }
                while (!disposed && Now() < deadline)
                {
                    await Task.Delay(180);
                    if (disposed) break;
                    string status = await core.ExecuteScriptAsync("(() => {const v=window." + key +
                        "; if(v!=='waiting') delete window." + key + "; return v;})()");
                    if (status != "\"waiting\"") pendingKey = null;
                    switch (status)
                    {
                        case "\"waiting\"": continue;
                        case "\"skip\"":
                        case "\"skip-task\"":
                        case "\"skip-fid\"":
                        case "\"skip-file\"":
                            // Log only fixed stage labels, never page data, IDs or URLs.
                            Geode.Core.Log.Info("[updater] 夸克回收跳过：stage=" + status);
                            return Skipped;
                        case "\"done\"": return moduleName == null ? "本次转存的更新包已移到夸克回收站。"
                            : "本次转存的联机模块 ZIP 已移到夸克回收站。";
                        case "\"submitted\"": return "夸克已受理本次副本的回收请求。";
                        default: return Unknown;
                    }
                }
            }
            catch { }
            return Unknown;
        }

        private async Task AbortPageAsync(string key)
        {
            try { await core.ExecuteScriptAsync("delete window." + key + "; window.dispatchEvent(new Event('" + key + "'));"); }
            catch { /* The document may already be gone. */ }
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            taskId = downloadFid = null;
            if (pendingKey != null) _ = AbortPageAsync(pendingKey);
            try { core.WebResourceResponseReceived -= OnResponse; } catch { }
            try { core.SourceChanged -= OnSourceChanged; } catch { }
            try { core.ContentLoading -= OnContentLoading; } catch { }
        }
    }
}
