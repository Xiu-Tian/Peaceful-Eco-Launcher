// ============================================================================
//  BugReporter.cs —— 启动器 Bug 上报客户端
//
//  目标框架：.NET Framework 4.8（WinForms / WebView2）
//  与 PEL 一起编译；崩溃和主动反馈共用 Pel.DiagnosticLogs 的文本脱敏规则。
// ============================================================================

using System;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;

namespace Launcher.BugReport
{
    /// <summary>一次上报的内容。字段都可空，填多少报多少。</summary>
    public class BugReport
    {
        /// <summary>crash / error / feedback / manual</summary>
        public string Type = "error";
        internal bool CrashSubmissionConfirmed; // 仅反馈窗中点击发送时设置，不持久化。
        public string Title = "";
        public string Detail = "";
        public string Stack = "";
        public string Logs = "";
        public string AppVersion = "";
        public string Channel = "stable";
        public string OccurredAt = "";
        public string SessionId = "";
        public Dictionary<string, object> Device = new Dictionary<string, object>();
        public Dictionary<string, object> User = new Dictionary<string, object>();
        public Dictionary<string, object> Extra = new Dictionary<string, object>();
        /// <summary>附件：文件名 -> 原始字节。建议只放截图，单文件 <= 5MB。</summary>
        public List<KeyValuePair<string, byte[]>> Attachments =
            new List<KeyValuePair<string, byte[]>>();
    }

    public class ReportResult
    {
        public bool Ok;
        public bool Duplicate;
        public string Id = "";
        public string Fingerprint = "";
        public int IssueCount;
        public string Error = "";
        public int HttpStatus;
    }

    /// <summary>环形日志缓冲，挂到现有日志输出上，崩溃时自动带最近 N 行。</summary>
    public static class BugLogBuffer
    {
        private static readonly object Sync = new object();
        private static readonly Queue<string> Lines = new Queue<string>();
        private static int _capacity = 200;

        public static int Capacity
        {
            get { return _capacity; }
            set { if (value > 10) _capacity = value; }
        }

        public static void Add(string line)
        {
            if (line == null) return;
            lock (Sync)
            {
                string stamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture);
                Lines.Enqueue(stamp + "  " + line);
                while (Lines.Count > _capacity) Lines.Dequeue();
            }
        }

        public static string Dump()
        {
            lock (Sync)
            {
                StringBuilder sb = new StringBuilder();
                foreach (string line in Lines) sb.AppendLine(line);
                return sb.ToString();
            }
        }

        public static void Clear()
        {
            lock (Sync) Lines.Clear();
        }
    }

    /// <summary>把 Trace.WriteLine 的内容也收进缓冲，项目已有日志的话一行就能接上。</summary>
    public class BugTraceListener : System.Diagnostics.TraceListener
    {
        public override void Write(string message) { BugLogBuffer.Add(message); }
        public override void WriteLine(string message) { BugLogBuffer.Add(message); }
    }

    // ========================================================================
    //  主体
    // ========================================================================
    public static class BugReporter
    {
        // ---- 这几项在启动时填一次 ----
        public static string Endpoint = Environment.GetEnvironmentVariable("PEL_FEEDBACK_ENDPOINT") ?? "";
        public static string ReportKey = Environment.GetEnvironmentVariable("PEL_FEEDBACK_KEY") ?? "";
        public static bool Configured => !string.IsNullOrWhiteSpace(ReportKey) && Endpoint.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
        public static string AppVersion = "1.1.2 BetaFix";
        public static string Channel = "stable";
        public static int TimeoutMs = 10000;
        /// <summary>崩溃时自动弹窗让用户补充描述；不想弹就设 false。</summary>
        public static bool ShowDialogOnCrash = false;
        /// <summary>同一秒内最多发几次，防崩溃循环刷屏。</summary>
        public static int MinIntervalMs = 3000;

        private static string _clientId;
        private static DateTime _lastSent = DateTime.MinValue;
        private static readonly object SendLock = new object();
        private static string _queueDir;
        private static bool _installed;

        // ---------------------------------------------------------------- 初始化

        /// <summary>
        /// 在 Program.Main 里调一次即可。
        /// appName 用来分隔不同程序的队列目录和 client_id。
        /// </summary>
        public static void Init(string appName, string appVersion, string reportKey)
        {
            if (!string.IsNullOrEmpty(appVersion)) AppVersion = appVersion;
            if (!string.IsNullOrEmpty(reportKey)) ReportKey = reportKey;

            _queueDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                string.IsNullOrEmpty(appName) ? "Launcher" : appName,
                "bugreport", "pending-feedback-v2"); // 旧队列中可能有未经用户确认的崩溃报告，不自动补发。
            try { Directory.CreateDirectory(_queueDir); } catch { }

            TryEnableTls12();

            // 后台补发上次没发出去的
            ThreadPool.QueueUserWorkItem(delegate { FlushQueue(); });
        }

        /// <summary>挂全局异常钩子。调了就再也不用在每个 try/catch 里手写上报。</summary>
        public static void Install()
        {
            if (_installed) return;
            _installed = true;
            Application.ThreadException += OnThreadException;
            AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;
            // Late task faults are handled by the host as non-fatal diagnostics;
            // a finalizer notification alone isn't evidence of a launcher crash.
        }

        // ---------------------------------------------------------------- 对外接口

        /// <summary>异常路径仅保留本地诊断；上传须由用户在反馈窗口主动确认。</summary>
        public static void ReportCrash(Exception ex)
        {
            ReportCrash(ex, null, null);
        }

        /// <summary>崩溃上报，可附一句用户描述。</summary>
        public static void ReportCrash(Exception ex, string userNote, Form ownerForm)
        {
            if (ex == null) return;
            BugLogBuffer.Add(Safe(ex.ToString()));
            if (ShowDialogOnCrash) ShowFeedbackDialog(ownerForm, ex);
        }

        /// <summary>用户主动反馈。WinForms 里直接传文本框内容。</summary>
        public static void ReportFeedback(string title, string detail)
        {
            ReportFeedback(title, detail, null);
        }

        public static void ReportFeedback(string title, string detail, Form ownerForm)
        {
            BugReport r = new BugReport();
            r.Type = "feedback";
            r.Title = string.IsNullOrEmpty(title) ? "用户反馈" : title;
            r.Detail = detail ?? "";
            r.Logs = Safe(BugLogBuffer.Dump());
            r.Device = CollectDevice();
            r.OccurredAt = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
            if (ownerForm != null) AddScreenshot(r, ownerForm);
            ReportAsync(r);
        }

        private static bool MaySubmit(BugReport report)
        {
            if (!Configured) return false;
            return report != null && (report.Type == "feedback" ||
                (report.Type == "crash" && report.CrashSubmissionConfirmed));
        }

        /// <summary>只有主动反馈可以进入补发队列，崩溃报告仅允许单次确认发送。</summary>
        public static void ReportAsync(BugReport report)
        {
            if (!MaySubmit(report)) return;
            if (string.IsNullOrEmpty(report.AppVersion)) report.AppVersion = AppVersion;
            if (string.IsNullOrEmpty(report.Channel)) report.Channel = Channel;
            if (string.IsNullOrEmpty(report.OccurredAt))
                report.OccurredAt = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);

            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    ReportResult result = Send(report);
                    if (!result.Ok && result.HttpStatus != 429)
                    {
                        Enqueue(report);
                    }
                }
                catch
                {
                    // 上报本身绝不能让程序崩
                }
            });
        }

        /// <summary>同步发送，返回服务端结果。一般不用直接调。</summary>
        public static ReportResult Send(BugReport report)
        {
            if (!Configured) return new ReportResult { Error = "此构建未配置反馈服务" };
            if (!MaySubmit(report)) return new ReportResult { Error = "尚未确认发送报告" };
            lock (SendLock)
            {
                // 简单节流，避免崩溃循环里几百条一起冲
                TimeSpan gap = DateTime.Now - _lastSent;
                if (gap.TotalMilliseconds < MinIntervalMs)
                {
                    Thread.Sleep(MinIntervalMs - (int)gap.TotalMilliseconds);
                }
                _lastSent = DateTime.Now;
            }

            ReportResult result = new ReportResult();
            try
            {
                string json = Serialize(report);
                byte[] body = Encoding.UTF8.GetBytes(json);

                HttpWebRequest req = (HttpWebRequest)WebRequest.Create(Endpoint);
                req.Method = "POST";
                req.ContentType = "application/json; charset=utf-8";
                req.Timeout = TimeoutMs;
                req.ReadWriteTimeout = TimeoutMs;
                req.UserAgent = "LauncherBugReporter/1.0";
                req.Headers.Add("X-Report-Key", ReportKey);
                req.KeepAlive = false;
                req.ContentLength = body.Length;

                using (Stream s = req.GetRequestStream())
                {
                    s.Write(body, 0, body.Length);
                }

                using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                {
                    result.HttpStatus = (int)resp.StatusCode;
                    string text = ReadAll(resp);
                    result.Ok = resp.StatusCode == HttpStatusCode.OK;
                    result.Id = Pick(text, "id");
                    result.Fingerprint = Pick(text, "fingerprint");
                    result.Duplicate = text.IndexOf("\"duplicate\":true", StringComparison.Ordinal) >= 0;
                    string cnt = Regex.Match(text, "\"issue_count\"\\s*:\\s*(\\d+)").Groups[1].Value;
                    if (cnt.Length > 0) result.IssueCount = int.Parse(cnt, CultureInfo.InvariantCulture);
                }
            }
            catch (WebException wex)
            {
                result.Ok = false;
                HttpWebResponse err = wex.Response as HttpWebResponse;
                if (err != null)
                {
                    result.HttpStatus = (int)err.StatusCode;
                    try { result.Error = ReadAll(err); } catch { }
                }
                else
                {
                    result.Error = wex.Message;
                }
            }
            catch (Exception ex)
            {
                result.Ok = false;
                result.Error = ex.Message;
            }
            return result;
        }

        // ---------------------------------------------------------------- 弹窗

        /// <summary>
        /// 弹出反馈窗口，用户填完点发送。返回 true 表示已提交。
        /// 用法： BugReporter.ShowFeedbackDialog(this, null);
        /// </summary>
        public static bool ShowFeedbackDialog(IWin32Window owner, Exception ex)
        {
            return ShowFeedbackDialog(owner, ex, false);
        }

        public static bool ShowFeedbackDialog(IWin32Window owner, Exception ex, bool darkTheme)
        {
            using (BugReportForm form = new BugReportForm(ex, darkTheme))
            {
                DialogResult r = owner == null ? form.ShowDialog() : form.ShowDialog(owner);
                return r == DialogResult.OK;
            }
        }

        // ---------------------------------------------------------------- 内部：异常与设备

        private static BugReport BuildFromException(Exception ex)
        {
            BugReport r = new BugReport();
            r.Type = "crash";
            r.Stack = ex == null ? "" : Safe(ex.ToString());
            r.Title = ex == null ? "未知异常" : Safe(ex.GetType().Name + ": " + ex.Message);
            if (r.Title.Length > 180) r.Title = r.Title.Substring(0, 180);
            r.Logs = Safe(BugLogBuffer.Dump());
            r.Device = CollectDevice();
            r.OccurredAt = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
            return r;
        }

        private static string Safe(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            // 堆栈里偶尔有不可见字符，会让 JSON 序列化出错
            StringBuilder sb = new StringBuilder(text.Length);
            foreach (char c in text)
            {
                if (c == '\t' || c == '\n' || c == '\r' || c >= ' ') sb.Append(c);
            }
            return Pel.DiagnosticLogs.Redact(sb.ToString());
        }

        internal static Dictionary<string, object> CollectDevice()
        {
            Dictionary<string, object> d = new Dictionary<string, object>();
            try { d["os"] = Environment.OSVersion.VersionString; } catch { }
            try
            {
                Version v = Environment.OSVersion.Version;
                d["os_version"] = v.Major + "." + v.Minor + "." + v.Build;
            }
            catch { }
            try { d["arch"] = Environment.Is64BitProcess ? "x64" : "x86"; } catch { }
            try { d["cpu"] = Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER"); } catch { }
            try { d["cpu_count"] = Environment.ProcessorCount; } catch { }
            try { d["dotnet"] = Environment.Version.ToString(); } catch { }
            try { d["mem"] = (GetTotalMemoryMb() + " MB"); } catch { }
            try { d["screen"] = Screen.PrimaryScreen.Bounds.Width + "x" + Screen.PrimaryScreen.Bounds.Height; } catch { }
            try
            {
                string wv = WebView2Version();
                if (!string.IsNullOrEmpty(wv)) d["webview2"] = wv;
            }
            catch { }
            return d;
        }

        private static string WebView2Version()
        {
            try
            {
                string dir = Path.GetDirectoryName(Application.ExecutablePath);
                string dll = Path.Combine(dir, "Microsoft.Web.WebView2.Core.dll");
                if (File.Exists(dll))
                {
                    return System.Diagnostics.FileVersionInfo.GetVersionInfo(dll).FileVersion;
                }
            }
            catch { }
            return "";
        }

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

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

        private static long GetTotalMemoryMb()
        {
            MEMORYSTATUSEX mem = new MEMORYSTATUSEX();
            mem.dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX));
            if (GlobalMemoryStatusEx(ref mem))
                return (long)(mem.ullTotalPhys / (1024 * 1024));
            return 0;
        }

        private static void AddScreenshot(BugReport report, Form form)
        {
            try
            {
                byte[] png = CaptureScreenshot(form);
                if (png != null && png.Length > 0 && png.Length < 5 * 1024 * 1024)
                {
                    report.Attachments.Add(
                        new KeyValuePair<string, byte[]>("screenshot.png", png));
                }
            }
            catch { }
        }

        /// <summary>截当前窗口。WebView2 的内容用屏幕抓取才不会是黑块。</summary>
        public static byte[] CaptureScreenshot(Form form)
        {
            if (form == null || form.IsDisposed) return null;
            return CaptureScreenshotBounds(form.Bounds);
        }

        internal static byte[] CaptureScreenshotBounds(Rectangle bounds)
        {
            try
            {
                if (bounds.Width <= 0 || bounds.Height <= 0) return null;
                using (Bitmap bmp = new Bitmap(bounds.Width, bounds.Height))
                {
                    using (Graphics g = Graphics.FromImage(bmp))
                    {
                        g.CopyFromScreen(bounds.Location, Point.Empty, bounds.Size);
                    }
                    using (MemoryStream ms = new MemoryStream())
                    {
                        bmp.Save(ms, ImageFormat.Png);
                        return ms.ToArray();
                    }
                }
            }
            catch
            {
                return null;
            }
        }

        // ---------------------------------------------------------------- 内部：队列

        internal static bool Enqueue(BugReport report)
        {
            if (!Configured) return false;
            if (report == null || report.Type != "feedback" || string.IsNullOrEmpty(_queueDir)) return false;
            try
            {
                Directory.CreateDirectory(_queueDir);
                string name = DateTime.Now.ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture)
                              + "-" + Guid.NewGuid().ToString("N").Substring(0, 6) + ".json";
                string path = Path.Combine(_queueDir, name);
                File.WriteAllText(path, Serialize(report), new UTF8Encoding(false));
                // 队列堆太多说明网络长期不通，留最近 30 条就够
                string[] files = Directory.GetFiles(_queueDir, "*.json");
                if (files.Length > 30)
                {
                    Array.Sort(files, StringComparer.Ordinal);
                    for (int i = 0; i < files.Length - 30; i++)
                    {
                        try { File.Delete(files[i]); } catch { }
                    }
                }
                return true;
            }
            catch { return false; }
        }

        private static string PrepareQueuedFeedback(string json)
        {
            var data = Pel.Json.Obj(Pel.Json.Parse(json));
            if (data == null || Pel.Json.Str(Pel.Json.Pick(data, "report_type")) != "feedback") return null;
            foreach (string field in new[] { "title", "detail", "stack", "logs" })
                data[field] = Safe(Pel.Json.Str(Pel.Json.Pick(data, field), ""));
            return Pel.Json.Stringify(data);
        }

        /// <summary>仅补发新版主动反馈，重新套用当前脱敏规则。</summary>
        public static void FlushQueue()
        {
            if (!Configured) return;
            if (string.IsNullOrEmpty(_queueDir) || !Directory.Exists(_queueDir)) return;
            string[] files;
            try { files = Directory.GetFiles(_queueDir, "*.json"); }
            catch { return; }
            Array.Sort(files, StringComparer.Ordinal);
            foreach (string file in files)
            {
                try
                {
                    string json = PrepareQueuedFeedback(File.ReadAllText(file, Encoding.UTF8));
                    if (json == null) continue;
                    ReportResult r = SendRaw(json);
                    if (r.Ok || r.HttpStatus == 429) File.Delete(file);
                    else return; // 还是不通，下次再说
                }
                catch
                {
                    return;
                }
            }
        }

        private static ReportResult SendRaw(string json)
        {
            ReportResult result = new ReportResult();
            try
            {
                byte[] body = Encoding.UTF8.GetBytes(json);
                HttpWebRequest req = (HttpWebRequest)WebRequest.Create(Endpoint);
                req.Method = "POST";
                req.ContentType = "application/json; charset=utf-8";
                req.Timeout = TimeoutMs;
                req.ReadWriteTimeout = TimeoutMs;
                req.UserAgent = "LauncherBugReporter/1.0";
                req.Headers.Add("X-Report-Key", ReportKey);
                req.KeepAlive = false;
                req.ContentLength = body.Length;
                using (Stream s = req.GetRequestStream()) s.Write(body, 0, body.Length);
                using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                {
                    result.HttpStatus = (int)resp.StatusCode;
                    result.Ok = resp.StatusCode == HttpStatusCode.OK;
                    ReadAll(resp);
                }
            }
            catch (WebException wex)
            {
                HttpWebResponse err = wex.Response as HttpWebResponse;
                if (err != null) result.HttpStatus = (int)err.StatusCode;
                result.Ok = false;
            }
            catch
            {
                result.Ok = false;
            }
            return result;
        }

        // ---------------------------------------------------------------- 内部：全局钩子

        private static void OnThreadException(object sender, ThreadExceptionEventArgs e)
        {
            HandleFatal(e.Exception);
        }

        private static void OnUnhandledException(object sender, UnhandledExceptionEventArgs e)
        {
            HandleFatal(e.ExceptionObject as Exception);
        }

        private static void HandleFatal(Exception ex)
        {
            if (ex == null) return;
            try
            {
                ReportCrash(ex);
            }
            catch { /* 崩溃处理和用户取消均不得触发备用自动上传。 */ }
        }

        // ---------------------------------------------------------------- 内部：序列化

        private static string Serialize(BugReport r)
        {
            Dictionary<string, object> root = new Dictionary<string, object>();
            root["app"] = "launcher";
            root["app_version"] = r.AppVersion;
            root["channel"] = r.Channel;
            root["report_type"] = r.Type;
            root["title"] = Safe(r.Title);
            root["detail"] = Safe(r.Detail);
            root["stack"] = Safe(r.Stack);
            root["logs"] = Safe(r.Logs);
            root["occurred_at"] = r.OccurredAt;
            root["session_id"] = r.SessionId;
            root["client_id"] = ClientId();
            root["device"] = r.Device;
            root["user"] = r.User;
            root["extra"] = r.Extra;
            root["fingerprint"] = LocalFingerprint(r.Type, (string)root["title"], (string)root["stack"]);

            List<object> atts = new List<object>();
            if (r.Attachments.Count > 3) throw new InvalidOperationException("附件最多 3 个（包含当前截图），请移除部分附件。");
            foreach (KeyValuePair<string, byte[]> item in r.Attachments)
            {
                if (item.Value == null || item.Value.Length == 0 || item.Value.Length > 5 * 1024 * 1024)
                    throw new InvalidOperationException("附件为空或超过单文件 5MB：" + Path.GetFileName(item.Key));
                Dictionary<string, object> a = new Dictionary<string, object>();
                a["name"] = Path.GetFileName(item.Key);
                a["data"] = Convert.ToBase64String(item.Value);
                a["size"] = item.Value.Length;
                a["content_type"] = AttachmentContentType(item.Key);
                using (SHA256 sha = SHA256.Create()) a["sha256"] = BitConverter.ToString(sha.ComputeHash(item.Value)).Replace("-", "").ToLowerInvariant();
                atts.Add(a);
                if (atts.Count >= 3) break;
            }
            root["attachments"] = atts;

            StringBuilder sb = new StringBuilder(4096);
            WriteJson(sb, root);
            return sb.ToString();
        }

        internal static string AttachmentContentType(string name)
        {
            switch (Path.GetExtension(name).ToLowerInvariant())
            {
                case ".png": return "image/png";
                case ".jpg": case ".jpeg": return "image/jpeg";
                case ".webp": return "image/webp";
                case ".zip": return "application/zip";
                case ".json": return "application/json";
                case ".log": case ".txt": return "text/plain";
                default: return "application/octet-stream";
            }
        }

        internal static byte[] ReadAttachment(string path)
        {
            string extension = Path.GetExtension(path).ToLowerInvariant();
            if (Array.IndexOf(new string[] { ".log", ".txt", ".json", ".zip", ".png", ".jpg", ".jpeg", ".webp" }, extension) < 0)
                throw new InvalidOperationException("不支持此附件类型：" + Path.GetFileName(path));
            using (FileStream file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                if (file.Length <= 0 || file.Length > 5 * 1024 * 1024) throw new InvalidOperationException("附件为空或超过 5MB：" + Path.GetFileName(path));
                byte[] bytes = new byte[(int)file.Length];
                int offset = 0;
                while (offset < bytes.Length) { int read = file.Read(bytes, offset, bytes.Length - offset); if (read == 0) throw new IOException("附件读取不完整：" + Path.GetFileName(path)); offset += read; }
                return bytes;
            }
        }

        private static void WriteJson(StringBuilder sb, object value)
        {
            if (value == null) { sb.Append("null"); return; }

            string s = value as string;
            if (s != null) { WriteString(sb, s); return; }

            if (value is bool) { sb.Append(((bool)value) ? "true" : "false"); return; }

            if (value is int || value is long || value is short || value is byte)
            {
                sb.Append(Convert.ToString(value, CultureInfo.InvariantCulture));
                return;
            }
            if (value is double || value is float || value is decimal)
            {
                sb.Append(Convert.ToDouble(value).ToString("R", CultureInfo.InvariantCulture));
                return;
            }
            if (value is DateTime)
            {
                WriteString(sb, ((DateTime)value).ToString("o", CultureInfo.InvariantCulture));
                return;
            }

            IDictionary dict = value as IDictionary;
            if (dict != null)
            {
                sb.Append('{');
                bool first = true;
                foreach (DictionaryEntry entry in dict)
                {
                    if (!first) sb.Append(',');
                    first = false;
                    WriteString(sb, Convert.ToString(entry.Key, CultureInfo.InvariantCulture));
                    sb.Append(':');
                    WriteJson(sb, entry.Value);
                }
                sb.Append('}');
                return;
            }

            IEnumerable list = value as IEnumerable;
            if (list != null)
            {
                sb.Append('[');
                bool first = true;
                foreach (object item in list)
                {
                    if (!first) sb.Append(',');
                    first = false;
                    WriteJson(sb, item);
                }
                sb.Append(']');
                return;
            }

            WriteString(sb, value.ToString());
        }

        private static void WriteString(StringBuilder sb, string s)
        {
            sb.Append('"');
            foreach (char c in s)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    case '\b': sb.Append("\\b"); break;
                    case '\f': sb.Append("\\f"); break;
                    default:
                        if (c < ' ' || c == '\u2028' || c == '\u2029')
                            sb.Append("\\u").Append(((int)c).ToString("x4"));
                        else
                            sb.Append(c);
                        break;
                }
            }
            sb.Append('"');
        }

        private static string Pick(string json, string key)
        {
            Match m = Regex.Match(json, "\"" + key + "\"\\s*:\\s*\"([^\"]*)\"");
            return m.Success ? m.Groups[1].Value : "";
        }

        private static string ReadAll(HttpWebResponse resp)
        {
            using (Stream s = resp.GetResponseStream())
            {
                if (s == null) return "";
                using (StreamReader reader = new StreamReader(s, Encoding.UTF8))
                {
                    return reader.ReadToEnd();
                }
            }
        }

        // ---------------------------------------------------------------- 内部：杂项

        private static void TryEnableTls12()
        {
            try
            {
                ServicePointManager.SecurityProtocol =
                    SecurityProtocolType.Tls12 | SecurityProtocolType.Tls11;
            }
            catch { }
            try
            {
                ServicePointManager.ServerCertificateValidationCallback =
                    delegate(object sender, System.Security.Cryptography.X509Certificates.X509Certificate cert,
                             System.Security.Cryptography.X509Certificates.X509Chain chain,
                             SslPolicyErrors errors)
                    {
                        return errors == SslPolicyErrors.None;
                    };
            }
            catch { }
        }

        /// <summary>匿名安装 ID：首次运行生成，存注册表；读不到就退化为文件。</summary>
        public static string ClientId()
        {
            if (!string.IsNullOrEmpty(_clientId)) return _clientId;
            try
            {
                using (Microsoft.Win32.RegistryKey key =
                    Microsoft.Win32.Registry.CurrentUser.CreateSubKey("Software\\Launcher\\BugReport"))
                {
                    object v = key.GetValue("client_id");
                    if (v != null && v.ToString().Length > 8)
                    {
                        _clientId = v.ToString();
                        return _clientId;
                    }
                    _clientId = Guid.NewGuid().ToString("N");
                    key.SetValue("client_id", _clientId);
                    return _clientId;
                }
            }
            catch
            {
                _clientId = "unknown";
                return _clientId;
            }
        }

        /// <summary>
        /// 本地指纹，只用于同一台机器上的去重；
        /// 服务端会用堆栈重新算一遍，那边才是权威。
        /// </summary>
        private static string LocalFingerprint(string type, string title, string stack)
        {
            string basis;
            string norm = NormalizeStack(stack);
            if (!string.IsNullOrEmpty(norm))
            {
                string[] lines = norm.Split('\n');
                StringBuilder frames = new StringBuilder();
                int taken = 0;
                foreach (string line in lines)
                {
                    if (line.Trim().Length == 0) continue;
                    if (line.TrimStart().StartsWith("at System.")) continue;
                    if (taken >= 6) break;
                    frames.Append(line.Trim()).Append('\n');
                    taken++;
                }
                basis = type + "|" + (taken > 0 ? frames.ToString() : lines[0]);
            }
            else
            {
                basis = type + "|" + title;
            }
            using (SHA1 sha = SHA1.Create())
            {
                byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(basis));
                StringBuilder sb = new StringBuilder();
                for (int i = 0; i < 8; i++) sb.Append(hash[i].ToString("x2"));
                return sb.ToString();
            }
        }

        private static string NormalizeStack(string stack)
        {
            if (string.IsNullOrEmpty(stack)) return "";
            string[] lines = stack.Replace("\r\n", "\n").Split('\n');
            int limit = Math.Min(lines.Length, 40);
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < limit; i++)
            {
                string line = lines[i];
                line = Regex.Replace(line, "0x[0-9a-fA-F]+", "0xX");
                line = Regex.Replace(line, "\\b\\d{3,}\\b", "N");
                line = Regex.Replace(line, "GUID[: ]?[0-9a-fA-F-]{36}", "GUID");
                sb.AppendLine(line.Trim());
            }
            return sb.ToString();
        }
    }

    // ========================================================================
    //  反馈窗口（可不用，也可以自己画 UI 只调 BugReporter.ReportFeedback）
    // ========================================================================
    public class BugReportForm : Form
    {
        private readonly Exception _exception;
        private RichTextBox _detail;
        private CheckBox _withLogs;
        private CheckBox _withShot;
        private Label _status;
        private Button _send;
        private Button _addAttachment;
        private Button _removeAttachment;
        private ListBox _attachmentList;
        private Label _attachmentEmpty;
        private Label _attachmentCount;
        private readonly List<string> _attachmentPaths = new List<string>();
        private readonly bool _darkTheme;
        private Color _surface;
        private Color _textColor;
        private Color _mutedColor;
        private Color _borderColor;
        private Color _inputColor;
        private Color _accentColor;
        private Color _accentTextColor;
        private System.Windows.Forms.Timer _entranceTimer;

        public BugReportForm() : this(null, false) { }

        public BugReportForm(Exception ex) : this(ex, false) { }

        public BugReportForm(Exception ex, bool darkTheme)
        {
            _exception = ex; _darkTheme = darkTheme;
            Text = "Peaceful Eco Launcher · " + (ex == null ? "意见反馈" : "问题报告");
            StartPosition = FormStartPosition.CenterScreen;
            FormBorderStyle = FormBorderStyle.None; MaximizeBox = false; MinimizeBox = false;
            ShowInTaskbar = false; KeyPreview = true; DoubleBuffered = true;
            AutoScaleDimensions = new SizeF(96F, 96F); AutoScaleMode = AutoScaleMode.Dpi;
            ClientSize = new Size(660, 718);
            Font = new Font("Microsoft YaHei UI", 9.5f); ApplyTheme();

            var shell = new TableLayoutPanel();
            shell.Dock = DockStyle.Fill; shell.Padding = new Padding(1); shell.ColumnCount = 1; shell.RowCount = 3;
            shell.RowStyles.Add(new RowStyle(SizeType.Absolute, 112));
            shell.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            shell.RowStyles.Add(new RowStyle(SizeType.Absolute, 82));
            Controls.Add(shell);

            var header = new Panel(); header.Dock = DockStyle.Fill; header.Margin = Padding.Empty;
            header.MouseDown += OnHeaderMouseDown; shell.Controls.Add(header, 0, 0);
            var logo = new PictureBox(); logo.SetBounds(26, 30, 44, 44); logo.SizeMode = PictureBoxSizeMode.Zoom;
            try { using (var stream = typeof(BugReportForm).Assembly.GetManifestResourceStream("logo-mark.png"))
                if (stream != null) using (var original = Image.FromStream(stream)) logo.Image = new Bitmap(original); } catch { }
            logo.MouseDown += OnHeaderMouseDown; header.Controls.Add(logo);
            Disposed += delegate { if (logo.Image != null) logo.Image.Dispose(); };
            var brand = MakeLabel("PEACEFUL ECO  /  FEEDBACK", _mutedColor, 8.5f, true);
            brand.SetBounds(84, 21, 430, 18); brand.MouseDown += OnHeaderMouseDown; header.Controls.Add(brand);
            var title = MakeLabel(ex == null ? "意见反馈" : "问题报告", _textColor, 18f, true);
            title.SetBounds(81, 43, 440, 44); title.MouseDown += OnHeaderMouseDown; header.Controls.Add(title);
            var subtitle = MakeLabel("遇到问题，或有新的想法？告诉我们。", _mutedColor, 9f, false);
            subtitle.SetBounds(84, 90, 470, 20); subtitle.MouseDown += OnHeaderMouseDown; header.Controls.Add(subtitle);
            Button close = new FeedbackButton(drawCloseGlyph: true); close.Text = "×"; close.AccessibleName = "关闭反馈";
            close.SetBounds(600, 27, 34, 34); close.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            StyleButton(close, false);
            close.Click += delegate { DialogResult = DialogResult.Cancel; Close(); }; header.Controls.Add(close);

            var scroll = new Panel(); scroll.Dock = DockStyle.Fill; scroll.AutoScroll = true; scroll.Margin = Padding.Empty;
            shell.Controls.Add(scroll, 0, 1);
            var content = new TableLayoutPanel(); content.Dock = DockStyle.Top; content.AutoSize = true;
            content.AutoSizeMode = AutoSizeMode.GrowAndShrink; content.ColumnCount = 1; content.Padding = new Padding(26, 6, 26, 16);
            content.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100)); scroll.Controls.Add(content);
            var detailTitle = MakeLabel("问题描述", _textColor, 11f, true); detailTitle.Height = 27;
            AddFeedbackRow(content, detailTitle, 0);
            var tip = MakeLabel(ex == null ? "请描述操作步骤、实际表现与预期结果。" : "点击发送将提交异常摘要、堆栈、设备信息和所选附件；关闭不会上传。", _mutedColor, 9f, false);
            tip.Height = 30; AddFeedbackRow(content, tip, 0);
            var detailFrame = new FeedbackSurface(_inputColor, _borderColor); detailFrame.Height = 190;
            detailFrame.Padding = new Padding(15, 13, 15, 13); AddFeedbackRow(content, detailFrame, 20);
            _detail = new RichTextBox(); _detail.Multiline = true; _detail.ScrollBars = RichTextBoxScrollBars.Vertical;
            _detail.DetectUrls = false; _detail.EnableAutoDragDrop = false;
            _detail.WordWrap = true; _detail.BorderStyle = BorderStyle.None;
            _detail.Dock = DockStyle.Fill; _detail.BackColor = _inputColor; _detail.ForeColor = _textColor;
            _detail.Font = new Font("Microsoft YaHei UI", 10f); _detail.AccessibleName = "问题描述";
            detailFrame.Controls.Add(_detail);

            var attachments = new FeedbackSurface(_darkTheme ? Color.FromArgb(27, 48, 43) : Color.FromArgb(241, 248, 244), _borderColor);
            attachments.Height = 228; attachments.Padding = new Padding(16); AddFeedbackRow(content, attachments, 0);
            var attachmentLayout = new TableLayoutPanel(); attachmentLayout.Dock = DockStyle.Fill;
            attachmentLayout.ColumnCount = 1; attachmentLayout.RowCount = 4;
            attachmentLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 27));
            attachmentLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 42));
            attachmentLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            attachmentLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 27)); attachments.Controls.Add(attachmentLayout);
            var attachedTitle = MakeLabel("附加信息", _textColor, 11f, true); attachedTitle.Dock = DockStyle.Fill;
            attachmentLayout.Controls.Add(attachedTitle, 0, 0);
            var options = new TableLayoutPanel(); options.Dock = DockStyle.Fill; options.Margin = Padding.Empty; options.ColumnCount = 4;
            options.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50)); options.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            options.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 92)); options.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 66));
            attachmentLayout.Controls.Add(options, 0, 1);
            _withLogs = MakeCheckBox("最近日志"); _withShot = MakeCheckBox("当前截图");
            options.Controls.Add(_withLogs, 0, 0); options.Controls.Add(_withShot, 1, 0);
            _addAttachment = new FeedbackButton(); _addAttachment.Text = "添加附件"; StyleButton(_addAttachment, false);
            _addAttachment.Dock = DockStyle.Fill; _addAttachment.Margin = new Padding(0, 0, 6, 6); _addAttachment.Click += OnAddAttachment;
            options.Controls.Add(_addAttachment, 2, 0);
            _removeAttachment = new FeedbackButton(); _removeAttachment.Text = "移除"; StyleButton(_removeAttachment, false);
            _removeAttachment.Dock = DockStyle.Fill; _removeAttachment.Margin = new Padding(0, 0, 0, 6);
            _removeAttachment.Click += delegate {
                int index = _attachmentList.SelectedIndex; if (index < 0) return;
                _attachmentPaths.RemoveAt(index); _attachmentList.Items.RemoveAt(index); UpdateAttachmentState();
            }; options.Controls.Add(_removeAttachment, 3, 0);
            var filesFrame = new FeedbackSurface(_inputColor, _borderColor); filesFrame.Dock = DockStyle.Fill;
            filesFrame.Padding = new Padding(10, 7, 10, 7); filesFrame.Margin = new Padding(0, 3, 0, 5);
            attachmentLayout.Controls.Add(filesFrame, 0, 2);
            _attachmentList = new ListBox(); _attachmentList.Dock = DockStyle.Fill; _attachmentList.BackColor = _inputColor;
            _attachmentList.ForeColor = _textColor; _attachmentList.BorderStyle = BorderStyle.None;
            _attachmentList.IntegralHeight = false; _attachmentList.HorizontalScrollbar = true; _attachmentList.AccessibleName = "反馈附件";
            _attachmentList.SelectedIndexChanged += delegate { UpdateAttachmentState(); }; filesFrame.Controls.Add(_attachmentList);
            _attachmentEmpty = MakeLabel("暂无附件 · 可添加图片、日志或压缩包", _mutedColor, 8.5f, false);
            _attachmentEmpty.Dock = DockStyle.Fill; _attachmentEmpty.TextAlign = ContentAlignment.MiddleCenter; filesFrame.Controls.Add(_attachmentEmpty);
            _attachmentCount = MakeLabel("最多 3 个附件（含截图），每个不超过 5 MB", _mutedColor, 8f, false);
            _attachmentCount.Dock = DockStyle.Fill; _attachmentCount.TextAlign = ContentAlignment.BottomLeft;
            attachmentLayout.Controls.Add(_attachmentCount, 0, 3);
            UpdateAttachmentState();

            var footer = new TableLayoutPanel(); footer.Dock = DockStyle.Fill; footer.Margin = Padding.Empty;
            footer.Padding = new Padding(26, 18, 26, 20); footer.ColumnCount = 3;
            footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100)); footer.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 88)); footer.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 128));
            footer.Paint += delegate(object sender, PaintEventArgs e) { using (var pen = new Pen(_borderColor)) e.Graphics.DrawLine(pen, 26, 0, footer.Width - 26, 0); };
            shell.Controls.Add(footer, 0, 2);
            _status = MakeLabel("填写描述后，点击发送反馈。", _mutedColor, 8f, false); _status.Dock = DockStyle.Fill;
            _status.TextAlign = ContentAlignment.MiddleLeft; _status.Margin = new Padding(0, 0, 14, 0); footer.Controls.Add(_status, 0, 0);
            Button cancel = new FeedbackButton(); cancel.Text = "取消"; StyleButton(cancel, false); cancel.Dock = DockStyle.Fill;
            cancel.Margin = new Padding(0, 0, 8, 0); cancel.Click += delegate { DialogResult = DialogResult.Cancel; Close(); }; footer.Controls.Add(cancel, 1, 0);
            _send = new FeedbackButton(); _send.Text = "发送反馈"; StyleButton(_send, true); _send.Dock = DockStyle.Fill;
            _send.Margin = Padding.Empty; _send.Click += OnSendClick; footer.Controls.Add(_send, 2, 0);
            AcceptButton = _send; CancelButton = cancel;
        }
        private Label MakeLabel(string text, Color color, float size, bool bold)
        {
            var label = new Label(); label.Text = text; label.ForeColor = color;
            label.Font = new Font("Microsoft YaHei UI", size, bold ? FontStyle.Bold : FontStyle.Regular);
            label.BackColor = Color.Transparent; label.Margin = Padding.Empty; return label;
        }
        private void AddFeedbackRow(TableLayoutPanel layout, Control control, int bottomGap)
        {
            int row = layout.RowCount++; layout.RowStyles.Add(new RowStyle(SizeType.Absolute, control.Height + bottomGap));
            control.Dock = DockStyle.Fill; control.Margin = new Padding(0, 0, 0, bottomGap); layout.Controls.Add(control, 0, row);
        }
        private CheckBox MakeCheckBox(string text)
        {
            var check = new FeedbackCheckBox(_accentColor, _accentTextColor, _borderColor); check.Text = text; check.Checked = true; check.Dock = DockStyle.Fill;
            check.Margin = new Padding(0, 0, 4, 6); check.FlatStyle = FlatStyle.Flat; check.ForeColor = _textColor;
            check.BackColor = _darkTheme ? Color.FromArgb(27, 48, 43) : Color.FromArgb(241, 248, 244); check.FlatAppearance.BorderColor = _borderColor;
            check.FlatAppearance.CheckedBackColor = _accentColor; check.Cursor = Cursors.Hand; return check;
        }
        private void UpdateAttachmentState()
        {
            if (_attachmentList == null || _attachmentEmpty == null) return;
            bool hasFiles = _attachmentList.Items.Count > 0;
            _attachmentList.Visible = hasFiles; _attachmentEmpty.Visible = !hasFiles;
            _removeAttachment.Enabled = (_send == null || _send.Enabled) ? _attachmentList.SelectedIndex >= 0 : false;
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            FitFeedbackDisplay();
            if (SystemInformation.IsMenuAnimationEnabled)
            {
                Opacity = 0;
                var target = Location;
                Location = new Point(target.X, target.Y + Math.Max(3, DeviceDpi / 16));
                var elapsed = System.Diagnostics.Stopwatch.StartNew();
                _entranceTimer = new System.Windows.Forms.Timer();
                _entranceTimer.Interval = 15;
                _entranceTimer.Tick += delegate
                {
                    double t = Math.Min(1.0, elapsed.ElapsedMilliseconds / 200.0);
                    double eased = 1 - Math.Pow(1 - t, 3);
                    Opacity = eased;
                    Location = new Point(target.X, target.Y + (int)Math.Round((1 - eased) * Math.Max(3, DeviceDpi / 16)));
                    if (t >= 1) StopEntrance();
                };
                _entranceTimer.Start();
            }
        }

        private void StopEntrance()
        {
            if (_entranceTimer == null) return;
            _entranceTimer.Stop(); _entranceTimer.Dispose(); _entranceTimer = null;
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            StopEntrance();
            base.OnFormClosed(e);
        }

        protected override void OnDpiChanged(DpiChangedEventArgs e)
        {
            base.OnDpiChanged(e);
            FitFeedbackDisplay();
        }

        private void FitFeedbackDisplay()
        {
            Rectangle area = Screen.FromControl(Owner ?? this).WorkingArea;
            int width = Math.Min(Width, Math.Max(1, area.Width - 32));
            int height = Math.Min(Height, Math.Max(1, area.Height - 32));
            Bounds = new Rectangle(area.Left + (area.Width - width) / 2, area.Top + (area.Height - height) / 2, width, height);
            UpdateFeedbackRegion();
        }
        protected override void OnResize(EventArgs e) { base.OnResize(e); UpdateFeedbackRegion(); }
        private void UpdateFeedbackRegion()
        {
            if (Width <= 0 || Height <= 0) return;
            using (var path = FeedbackPath(new Rectangle(0, 0, Width, Height), Math.Max(16, (int)(24 * DeviceDpi / 96f))))
            { var old = Region; Region = new Region(path); if (old != null) old.Dispose(); }
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e); e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (var path = FeedbackPath(new Rectangle(0, 0, Width - 1, Height - 1), Math.Max(16, (int)(24 * DeviceDpi / 96f))))
            using (var pen = new Pen(_borderColor)) e.Graphics.DrawPath(pen, path);
        }

        private void OnAddAttachment(object sender, EventArgs e)
        {
            using (OpenFileDialog dialog = new OpenFileDialog())
            {
                dialog.Title = "选择反馈附件";
                dialog.Filter = "反馈附件|*.log;*.txt;*.json;*.zip;*.png;*.jpg;*.jpeg;*.webp";
                dialog.Multiselect = true;
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                foreach (string path in dialog.FileNames)
                {
                    bool exists = _attachmentPaths.Exists(delegate(string value) { return string.Equals(value, path, StringComparison.OrdinalIgnoreCase); });
                    if (exists) continue;
                    if (_attachmentPaths.Count + (_withShot.Checked ? 1 : 0) >= 3) { _status.Text = "附件已达 3 个；可移除文件或取消当前截图。"; break; }
                    try
                    {
                        FileInfo info = new FileInfo(path);
                        if (info.Length <= 0 || info.Length > 5 * 1024 * 1024) { _status.Text = "附件为空或超过 5MB：" + info.Name; continue; }
                        _attachmentPaths.Add(path);
                        _attachmentList.Items.Add(info.Name + "  (" + Math.Ceiling(info.Length / 1024.0).ToString(CultureInfo.InvariantCulture) + " KB)");
                        UpdateAttachmentState();
                    }
                    catch (Exception ex) { _status.Text = "无法添加附件：" + ex.Message; }
                }
            }
        }

        private void ApplyTheme()
        {
            if (_darkTheme)
            {
                _surface = Color.FromArgb(20, 38, 35);
                _textColor = Color.FromArgb(235, 244, 239);
                _mutedColor = Color.FromArgb(155, 178, 166);
                _borderColor = Color.FromArgb(54, 78, 70);
                _inputColor = Color.FromArgb(17, 29, 27);
                _accentColor = Color.FromArgb(55, 113, 89);
                _accentTextColor = Color.FromArgb(220, 247, 230);
            }
            else
            {
                _surface = Color.FromArgb(248, 251, 249);
                _textColor = Color.FromArgb(36, 55, 45);
                _mutedColor = Color.FromArgb(111, 134, 120);
                _borderColor = Color.FromArgb(213, 230, 219);
                _inputColor = Color.FromArgb(255, 255, 255);
                _accentColor = Color.FromArgb(215, 240, 226);
                _accentTextColor = Color.FromArgb(39, 107, 77);
            }
            BackColor = _surface;
            ForeColor = _textColor;
        }

        private void StyleButton(Button button, bool primary)
        {
            button.FlatStyle = FlatStyle.Flat;
            button.FlatAppearance.BorderSize = 1;
            button.FlatAppearance.BorderColor = primary ? _accentColor : _borderColor;
            button.FlatAppearance.MouseOverBackColor = primary
                ? Color.FromArgb(Math.Min(255, _accentColor.R + 12), Math.Min(255, _accentColor.G + 12), Math.Min(255, _accentColor.B + 12))
                : (_darkTheme ? Color.FromArgb(37, 59, 52) : Color.FromArgb(237, 247, 240));
            button.FlatAppearance.MouseDownBackColor = primary
                ? Color.FromArgb(Math.Max(0, _accentColor.R - 12), Math.Max(0, _accentColor.G - 12), Math.Max(0, _accentColor.B - 12))
                : (_darkTheme ? Color.FromArgb(31, 51, 46) : Color.FromArgb(229, 242, 233));
            button.BackColor = primary ? _accentColor : _surface;
            button.ForeColor = primary ? _accentTextColor : _textColor;
            button.UseVisualStyleBackColor = false;
            button.Cursor = Cursors.Hand;
            button.Font = new Font("Microsoft YaHei UI", 9f, FontStyle.Bold);
        }

        private static GraphicsPath FeedbackPath(Rectangle bounds, int radius)
        {
            var path = new GraphicsPath(); int diameter = Math.Min(radius * 2, Math.Min(bounds.Width, bounds.Height));
            if (diameter < 2) { path.AddRectangle(bounds); return path; }
            path.AddArc(bounds.Left, bounds.Top, diameter, diameter, 180, 90);
            path.AddArc(bounds.Right - diameter, bounds.Top, diameter, diameter, 270, 90);
            path.AddArc(bounds.Right - diameter, bounds.Bottom - diameter, diameter, diameter, 0, 90);
            path.AddArc(bounds.Left, bounds.Bottom - diameter, diameter, diameter, 90, 90); path.CloseFigure(); return path;
        }
        private sealed class FeedbackSurface : Panel
        {
            private readonly Color border;
            internal FeedbackSurface(Color fill, Color line) { BackColor = fill; border = line; DoubleBuffered = true; }
            protected override void OnSizeChanged(EventArgs e)
            {
                base.OnSizeChanged(e); if (Width < 2 || Height < 2) return;
                using (var path = FeedbackPath(new Rectangle(0, 0, Width, Height), (int)(14 * DeviceDpi / 96f)))
                { var old = Region; Region = new Region(path); if (old != null) old.Dispose(); }
            }
            protected override void OnPaint(PaintEventArgs e)
            {
                base.OnPaint(e); e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                using (var path = FeedbackPath(new Rectangle(0, 0, Width - 1, Height - 1), (int)(14 * DeviceDpi / 96f)))
                using (var pen = new Pen(border)) e.Graphics.DrawPath(pen, path);
            }
        }
        private sealed class FeedbackCheckBox : CheckBox
        {
            private readonly Color accent, accentText, line;
            internal FeedbackCheckBox(Color fill, Color ink, Color border)
            {
                accent = fill; accentText = ink; line = border;
                SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.Opaque, true);
            }
            protected override void OnCheckedChanged(EventArgs e) { base.OnCheckedChanged(e); Invalidate(); }
            protected override void OnPaint(PaintEventArgs e)
            {
                using (var background = new SolidBrush(BackColor)) e.Graphics.FillRectangle(background, ClientRectangle);
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                int size = (int)(17 * DeviceDpi / 96f), top = (Height - size) / 2;
                var box = new Rectangle(1, top, size, size);
                using (var path = FeedbackPath(box, (int)(5 * DeviceDpi / 96f)))
                using (var pen = new Pen(line))
                { if (Checked) using (var brush = new SolidBrush(accent)) e.Graphics.FillPath(brush, path); e.Graphics.DrawPath(pen, path); }
                if (Checked) using (var pen = new Pen(accentText, Math.Max(1.5f, 1.8f * DeviceDpi / 96f)))
                { e.Graphics.DrawLines(pen, new PointF[] { new PointF(box.Left + size * .23f, top + size * .5f), new PointF(box.Left + size * .43f, top + size * .7f), new PointF(box.Left + size * .79f, top + size * .3f) }); }
                var textBounds = new Rectangle(size + 9, 0, Math.Max(0, Width - size - 9), Height);
                TextRenderer.DrawText(e.Graphics, Text, Font, textBounds, Enabled ? ForeColor : SystemColors.GrayText, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.PreserveGraphicsClipping | TextFormatFlags.PreserveGraphicsTranslateTransform);
                if (Focused && ShowFocusCues) ControlPaint.DrawFocusRectangle(e.Graphics, textBounds);
            }
        }
        private sealed class FeedbackButton : Button
        {
            private readonly bool drawCloseGlyph;
            private bool pressed;
            internal FeedbackButton(bool drawCloseGlyph = false)
            {
                this.drawCloseGlyph = drawCloseGlyph;
                SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.Opaque, true);
            }
            protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); Invalidate(); }
            protected override void OnMouseLeave(EventArgs e) { pressed = false; base.OnMouseLeave(e); Invalidate(); }
            protected override void OnMouseDown(MouseEventArgs e) { pressed = true; base.OnMouseDown(e); Invalidate(); }
            protected override void OnMouseUp(MouseEventArgs e) { pressed = false; base.OnMouseUp(e); Invalidate(); }
            protected override void OnPaint(PaintEventArgs e)
            {
                Color backgroundColor = Parent == null ? BackColor : Parent.BackColor;
                if (backgroundColor.A != 255) backgroundColor = BackColor;
                // Fill only this control's clipped surface; Graphics.Clear can erase siblings in WM_PRINT.
                using (var background = new SolidBrush(backgroundColor)) e.Graphics.FillRectangle(background, ClientRectangle);
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                bool hover = ClientRectangle.Contains(PointToClient(Cursor.Position));
                Color fill = Enabled && hover ? (pressed ? FlatAppearance.MouseDownBackColor : FlatAppearance.MouseOverBackColor) : BackColor;
                Color text = Enabled ? ForeColor : SystemColors.GrayText;
                using (var path = FeedbackPath(new Rectangle(0, 0, Width - 1, Height - 1), (int)(12 * DeviceDpi / 96f)))
                using (var brush = new SolidBrush(fill)) using (var pen = new Pen(FlatAppearance.BorderColor))
                { e.Graphics.FillPath(brush, path); e.Graphics.DrawPath(pen, path); }
                if (drawCloseGlyph)
                {
                    // Match the painted border's center rather than the font's baseline.
                    float x = (ClientSize.Width - 1) / 2f, y = (ClientSize.Height - 1) / 2f;
                    float scale = DeviceDpi / 96f, half = 4f * scale;
                    using (var pen = new Pen(text, 1.4f * scale) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                    {
                        e.Graphics.DrawLine(pen, x - half, y - half, x + half, y + half);
                        e.Graphics.DrawLine(pen, x - half, y + half, x + half, y - half);
                    }
                }
                else
                    TextRenderer.DrawText(e.Graphics, Text, Font, ClientRectangle, text, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.PreserveGraphicsClipping | TextFormatFlags.PreserveGraphicsTranslateTransform);
                if (Focused && ShowFocusCues) ControlPaint.DrawFocusRectangle(e.Graphics, Rectangle.Inflate(ClientRectangle, -5, -5), ForeColor, fill);
            }
        }

        private void OnHeaderMouseDown(object sender, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left) return;
            ReleaseCapture();
            SendMessage(Handle, 0xA1, (IntPtr)2, IntPtr.Zero);
        }

        [DllImport("user32.dll")]
        private static extern bool ReleaseCapture();

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        private void OnSendClick(object sender, EventArgs e)
        {
            if (_attachmentPaths.Count + (_withShot.Checked ? 1 : 0) > 3) { _status.Text = "最多 3 个附件（含截图），请先移除文件或取消截图。"; return; }
            _send.Enabled = false;
            _addAttachment.Enabled = _removeAttachment.Enabled = false;
            _withLogs.Enabled = _withShot.Enabled = false;
            _status.Text = "正在发送…";
            try
            {
                BugReport r;
                if (_exception != null)
                {
                    r = new BugReport();
                    r.Type = "crash";
                    r.CrashSubmissionConfirmed = true;
                    r.Title = _exception.GetType().Name + ": " + _exception.Message;
                    r.Stack = _exception.ToString();
                }
                else
                {
                    r = new BugReport();
                    r.Type = "feedback";
                    r.Title = _detail.Text.Length > 0
                        ? _detail.Text.Substring(0, Math.Min(40, _detail.Text.Length))
                        : "用户反馈";
                }
                r.Detail = _detail.Text;
                r.AppVersion = BugReporter.AppVersion;
                r.Channel = BugReporter.Channel;
                if (_withLogs.Checked) r.Logs = BugLogBuffer.Dump();
                r.Device = CollectDeviceSafe();
                r.OccurredAt = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
                bool withScreenshot = _withShot.Checked;
                Rectangle screenshotBounds = (Owner ?? this).Bounds;
                string[] files = _attachmentPaths.ToArray();
                ThreadPool.QueueUserWorkItem(delegate
                {
                    string message; bool ok = false;
                    try
                    {
                        if (withScreenshot)
                        {
                            byte[] png = BugReporter.CaptureScreenshotBounds(screenshotBounds);
                            if (png == null || png.Length == 0) throw new IOException("无法截取当前窗口，请取消截图后重试。");
                            r.Attachments.Add(new KeyValuePair<string, byte[]>("screenshot.png", png));
                        }
                        foreach (string path in files) r.Attachments.Add(new KeyValuePair<string, byte[]>(Path.GetFileName(path), BugReporter.ReadAttachment(path)));
                        // Validate before queueing; oversized screenshots/files must never be silently dropped.
                        foreach (KeyValuePair<string, byte[]> file in r.Attachments)
                            if (file.Value.Length > 5 * 1024 * 1024) throw new InvalidOperationException("附件超过 5MB：" + file.Key);
                        ReportResult result = BugReporter.Send(r);
                        ok = result.Ok;
                        message = ok ? "已收到，谢谢反馈" : BugReporter.Enqueue(r)
                            ? "发送失败，已保存到本地（含附件），下次启动重试。"
                            : "发送失败，请手动重试。";
                    }
                    catch (Exception ex) { message = "附件或发送失败：" + ex.Message; }
                    try
                    {
                        if (IsDisposed || !IsHandleCreated) return;
                        BeginInvoke((Action)delegate {
                            if (IsDisposed) return;
                            _status.Text = message;
                            _send.Enabled = _addAttachment.Enabled = _removeAttachment.Enabled = true;
                            _withLogs.Enabled = _withShot.Enabled = true;
                            if (ok) { DialogResult = DialogResult.OK; Close(); }
                        });
                    }
                    catch { }
                });
            }
            catch
            {
                _status.Text = "未能发送，请重试。";
                _send.Enabled = true;
                _addAttachment.Enabled = _removeAttachment.Enabled = _withLogs.Enabled = _withShot.Enabled = true;
            }
        }

        private static Dictionary<string, object> CollectDeviceSafe()
        {
            Dictionary<string, object> d = new Dictionary<string, object>();
            try { d["os"] = Environment.OSVersion.VersionString; } catch { }
            try { d["arch"] = Environment.Is64BitProcess ? "x64" : "x86"; } catch { }
            try { d["dotnet"] = Environment.Version.ToString(); } catch { }
            return d;
        }
    }
}
