using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using Launcher.BugReport;

namespace Pel
{
    internal static class InlineFeedback
    {
        private static readonly object Gate = new object();
        private static readonly Dictionary<string, Tuple<string, DateTime>> Files = new Dictionary<string, Tuple<string, DateTime>>();
        private static readonly Dictionary<string, Tuple<byte[], DateTime>> Screenshots = new Dictionary<string, Tuple<byte[], DateTime>>();

        internal static string RegisterScreenshot(byte[] png)
        {
            if (png == null || png.Length == 0 || png.Length > 5 * 1024 * 1024) throw new IOException("截图失败或超过 5MB，请取消截图后重试。");
            lock (Gate)
            {
                foreach (var key in Screenshots.Where(p => p.Value.Item2 < DateTime.UtcNow).Select(p => p.Key).ToArray()) Screenshots.Remove(key);
                string id = Guid.NewGuid().ToString("N");
                Screenshots[id] = Tuple.Create(png, DateTime.UtcNow.AddMinutes(5));
                return id;
            }
        }

        internal static object[] Register(string[] paths)
        {
            if (paths.Length > 3) throw new InvalidOperationException("最多添加 3 个附件（含截图）。");
            var result = new List<object>();
            lock (Gate)
            {
                foreach (var key in Files.Where(p => p.Value.Item2 < DateTime.UtcNow).Select(p => p.Key).ToArray()) Files.Remove(key);
                foreach (string path in paths)
                {
                    // Validate the selection using the same rules as the native form.
                    BugReporter.ReadAttachment(path);
                    string id = Guid.NewGuid().ToString("N");
                    Files[id] = Tuple.Create(path, DateTime.UtcNow.AddMinutes(30));
                    result.Add(new { id, name = Path.GetFileName(path) });
                }
            }
            return result.ToArray();
        }

        internal static object Submit(Dictionary<string, object> body, Rectangle bounds)
        {
            string detail = Json.Str(Json.Pick(body, "detail"), "").Trim();
            if (detail.Length == 0 || detail.Length > 10000) throw new InvalidOperationException("请填写反馈描述（最多 10000 字）。");
            bool logs = Json.Bool(Json.Pick(body, "logs"));
            bool screenshot = Json.Bool(Json.Pick(body, "screenshot"));
            var ids = Json.Arr(Json.Pick(body, "files")).Select(v => Json.Str(v)).Distinct().ToArray();
            if (ids.Length + (screenshot ? 1 : 0) > 3) throw new InvalidOperationException("最多添加 3 个附件（含截图）。");
            var paths = new List<string>();
            lock (Gate)
            {
                foreach (string id in ids)
                {
                    Tuple<string, DateTime> item;
                    if (!Files.TryGetValue(id, out item) || item.Item2 < DateTime.UtcNow)
                        throw new InvalidOperationException("附件已过期，请重新选择。");
                    paths.Add(item.Item1);
                }
            }
            var report = new BugReport { Type = "feedback", Title = detail.Substring(0, Math.Min(40, detail.Length)),
                Detail = detail, AppVersion = BugReporter.AppVersion, Channel = BugReporter.Channel,
                Logs = logs ? BugLogBuffer.Dump() : "", Device = BugReporter.CollectDevice(),
                OccurredAt = DateTime.UtcNow.ToString("o") };
            foreach (string path in paths)
                report.Attachments.Add(new KeyValuePair<string, byte[]>(Path.GetFileName(path), BugReporter.ReadAttachment(path)));
            if (screenshot)
            {
                byte[] png;
                lock (Gate)
                {
                    Tuple<byte[], DateTime> shot;
                    if (!Screenshots.TryGetValue(Json.Str(Json.Pick(body, "screenshotToken")), out shot) || shot.Item2 < DateTime.UtcNow)
                        throw new IOException("截图已过期，请重试。");
                    png = shot.Item1;
                }
                report.Attachments.Add(new KeyValuePair<string, byte[]>("screenshot.png", png));
            }
            bool sent = BugReporter.Send(report).Ok;
            bool queued = !sent && BugReporter.Enqueue(report);
            if (sent || queued) lock (Gate) foreach (string id in ids) Files.Remove(id);
            if (!sent && !queued) throw new IOException("发送失败且未能保存，请重试。");
            return new { sent, queued };
        }
    }
}
