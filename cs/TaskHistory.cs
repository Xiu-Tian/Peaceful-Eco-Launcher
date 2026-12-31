using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Json = Geode.Core.Json;

namespace Pel
{
    /// <summary>持久化保存已结束的下载/安装任务，供任务页的“下载历史”展示。</summary>
    internal static class TaskHistory
    {
        private const int MaxItems = 100;
        private static readonly object Gate = new object();

        private static string FilePath
        {
            get { return Path.Combine(Store.AppDir, "download-history.json"); }
        }

        public static void Record(TaskState task)
        {
            if (task == null || task.StartedAt <= 0) return;
            if (task.State != "done" && task.State != "error" && task.State != "cancelled") return;

            var item = new Dictionary<string, object>
            {
                { "id", task.Id ?? "" },
                { "runId", task.RunId },
                { "kind", task.Kind ?? "" },
                { "queueKey", task.QueueKey ?? "" },
                { "displayName", task.DisplayName ?? "" },
                { "state", task.State ?? "" },
                { "phase", task.Phase ?? "" },
                { "bytes", task.Bytes },
                { "totalBytes", task.TotalBytes },
                { "error", task.Error ?? "" },
                { "warning", task.Warning ?? "" },
                { "destination", task.Destination ?? "" },
                { "startedAt", task.StartedAt },
                { "endedAt", task.EndedAt > 0 ? task.EndedAt : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() },
            };
            if (task.State == "error" && !string.IsNullOrEmpty(task.QueueKey) && string.IsNullOrEmpty(task.Destination)
                && (task.Kind == "create" || task.Kind == "install" || task.Kind == "transfer"))
                item["gameDir"] = task.GameDir ?? "";
            if (!string.IsNullOrEmpty(task.BedrockOutcome)) item["bedrockOutcome"] = task.BedrockOutcome;
            if (task.Kind == "bedrock-resource") item["resultId"] = task.ResultId;
            if (task.BedrockRetryAttempted) item["bedrockRetryAttempted"] = true;
            if (task.State == "error" && !string.IsNullOrEmpty(task.BedrockGamingBefore))
            {
                item["bedrockInstalledBefore"] = task.BedrockInstalledBefore ?? "";
                item["bedrockGamingBefore"] = task.BedrockGamingBefore;
            }

            lock (Gate)
            {
                var list = Load();
                // Several rejected jobs can have the same name and millisecond.
                // Keep old history entries without a run ID intact.
                list.RemoveAll(x => object.Equals(Pel.Json.Pick(x, "runId"), task.RunId));
                list.Insert(0, item);
                if (list.Count > MaxItems) list.RemoveRange(MaxItems, list.Count - MaxItems);
                Save(list);
            }
        }

        public static object List()
        {
            lock (Gate)
            {
                var items = Load();
                bool latestInstall = true;
                foreach (var item in items)
                {
                    BedrockDeploymentDiagnostics.AddRepairInfo(item);
                    if (!object.Equals(Pel.Json.Pick(item, "kind"), "bedrock")) continue;
                    if (!latestInstall || !ReferenceEquals(FindDeployment(items, item), item))
                        item.Remove("canRetryDeployment");
                    latestInstall = false;
                }
                return new Dictionary<string, object> { { "items", items.ToArray() } };
            }
        }

        // Resolve a specific failed task locally. The WebView cannot supply a log
        // query, package name, activity ID or arbitrary event time range.
        internal static Dictionary<string, object> FindBedrockFailure(Dictionary<string, object> request)
        {
            lock (Gate)
            {
                var match = FindDeployment(Load(), request);
                return match != null && object.Equals(Pel.Json.Pick(match, "state"), "error") &&
                    BedrockDeploymentDiagnostics.IsInstallFailure(Pel.Json.Str(Pel.Json.Pick(match, "error"))) ? match : null;
            }
        }

        private static Dictionary<string, object> FindDeployment(List<Dictionary<string, object>> items, Dictionary<string, object> request)
        {
            if (request == null) return null;
            long start = Pel.Json.Long(Pel.Json.Pick(request, "startedAt"));
            long end = Pel.Json.Long(Pel.Json.Pick(request, "endedAt"));
            string id = Pel.Json.Str(Pel.Json.Pick(request, "id"));
            if (start <= 0 || end < start || string.IsNullOrWhiteSpace(id)) return null;
            string run = Pel.Json.Pick(request, "runId") as string;
            if (request.ContainsKey("runId") && string.IsNullOrEmpty(run)) return null;
            // Match identity before outcome: a newer move, skip or success shadows
            // an older failure with the same legacy id and time range.
            return items.Find(item =>
                Pel.Json.Long(Pel.Json.Pick(item, "startedAt")) == start &&
                Pel.Json.Long(Pel.Json.Pick(item, "endedAt")) == end &&
                object.Equals(Pel.Json.Pick(item, "id"), id) &&
                (run == null || object.Equals(Pel.Json.Pick(item, "runId"), run)) &&
                (object.Equals(Pel.Json.Pick(item, "kind"), "bedrock") || object.Equals(Pel.Json.Pick(item, "kind"), "bedrock-move")));
        }

        // A recovery may only continue the most recent failed install. The UI
        // cannot supply a source file, destination, package identity or HRESULT.
        internal static string ResolveBedrockRetry(Dictionary<string, object> request)
        {
            lock (Gate)
            {
                var items = Load();
                var last = items.Find(row => object.Equals(Pel.Json.Pick(row, "kind"), "bedrock"));
                if (last != null && ReferenceEquals(FindDeployment(items, request), last)
                    && BedrockDeploymentDiagnostics.CanRetryDeployment(last))
                    return Pel.Json.Str(Pel.Json.Pick(last, "id"));
            }
            throw new InvalidOperationException("这条安装记录已失效或已兼容重试，请在下载历史中查看最近一次基岩版安装。");
        }

        public static object Clear()
        {
            lock (Gate)
            {
                // History and download checkpoints have separate lifetimes.
                // File.Delete is idempotent for missing files; locks/permissions must surface.
                File.Delete(FilePath);
                return new Dictionary<string, object> { { "cleared", true } };
            }
        }

        private static List<Dictionary<string, object>> Load()
        {
            var list = new List<Dictionary<string, object>>();
            try
            {
                if (!File.Exists(FilePath)) return list;
                var array = Geode.Core.Json.AsArray(Geode.Core.Json.Parse(File.ReadAllText(FilePath, Encoding.UTF8)));
                if (array == null) return list;
                foreach (var raw in array)
                {
                    var item = Geode.Core.Json.AsObject(raw);
                    if (item != null) list.Add(item);
                }
            }
            catch { }
            return list;
        }

        private static void Save(List<Dictionary<string, object>> list)
        {
            try
            {
                Directory.CreateDirectory(Store.AppDir);
                var payload = new List<object>();
                foreach (var item in list) payload.Add(item);
                File.WriteAllText(FilePath, Geode.Core.Json.Stringify(payload, false), new UTF8Encoding(false));
            }
            catch { }
        }
    }
}
