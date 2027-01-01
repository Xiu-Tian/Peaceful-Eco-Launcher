using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace Pel
{
    internal class TaskState
    {
        // A version can be installed more than once, even back to back in the same queue.
        public readonly string RunId = Guid.NewGuid().ToString("N");
        public string State = "idle";
        public string Id = "";
        public string DisplayName = "";
        public string ResultId = "";
        public string GameDir = "";
        public string Kind = "";
        internal bool Staged;
        public string QueueKey = "";
        public string Phase = "";
        public string PendingFiles = "";
        private string DeploymentStatus = "";
        private int DeploymentSeconds;
        private bool DeploymentFinalizing;
        internal string BedrockInstalledBefore, BedrockGamingBefore;
        internal string BedrockOutcome;
        internal bool BedrockRetryAttempted;
        public int Done;
        public int Total;
        public int Failed;
        public long Bytes;
        public long TotalBytes;
        public bool ByteTotalExact;
        internal Geode.Core.TaskProgress EtaDownload;
        public double OverallPercent;
        public readonly Geode.Core.TransferMetrics Writes = new Geode.Core.TransferMetrics();
        public string Error;
        public string Warning = "";
        public string Destination = "";
        public long StartedAt;
        public long EndedAt;
        public bool CancelRequested;
        public List<string> RemovedVersionIds = new List<string>();
        public readonly List<string> Lines = new List<string>();

        internal void ApplyProgress(InstallProgress progress)
        {
            if (!string.IsNullOrEmpty(progress.Phase) && progress.Phase != Phase)
            {
                Phase = progress.Phase;
                Log("阶段 → " + Phase);
            }
            Done = progress.Done;
            if (!string.IsNullOrEmpty(progress.Destination)) Destination = progress.Destination;
            PendingFiles = progress.PendingFiles;
            DeploymentStatus = progress.DeploymentStatus;
            DeploymentSeconds = progress.DeploymentSeconds;
            DeploymentFinalizing = progress.DeploymentFinalizing;
            if (Kind == "bedrock" && progress.BedrockRetryAttempted) BedrockRetryAttempted = true;
            // Use the preflight already performed for this task. Looking up the
            // current package when opening an old failure gives misleading data.
            if (Kind == "bedrock" && BedrockGamingBefore == null && !string.IsNullOrEmpty(DeploymentStatus))
            {
                BedrockInstalledBefore = BedrockGame.InstalledVersion;
                BedrockGamingBefore = BedrockGame.GamingServicesVersion;
            }
            // Windows may have committed the package just before a cancellation arrived.
            if (DeploymentFinalizing) CancelRequested = false;
            Total = progress.Total;
            Failed = progress.Failed;
            // A retry can discard bytes from the current attempt. Keep those
            // counters honest for the phase and ETA, but don't rewind the task bar.
            // The Bedrock package has already been downloaded and verified. Gaming
            // Services and Windows deployment report no additional download bytes.
            if (!(Kind == "bedrock" && OverallPercent >= 85 && Bytes == TotalBytes
                && progress.Bytes == 0 && progress.TotalBytes == 0 && progress.OverallPercent != 0))
            {
                Bytes = progress.Bytes;
                TotalBytes = progress.TotalBytes;
                ByteTotalExact = progress.ByteTotalExact;
            }
            EtaDownload = progress.EtaDownload;
            if (progress.OverallPercent >= 0)
                OverallPercent = Math.Max(OverallPercent, Math.Min(99, progress.OverallPercent));
        }

        public void Log(string line)
        {
            if (string.IsNullOrEmpty(line)) return;
            Geode.Core.Log.Info("任务[" + Kind + "/" + Id + "] " + line);
            lock (Lines)
            {
                Lines.Add(line);
                if (Lines.Count > 200) Lines.RemoveAt(0);
            }
        }

        internal bool CanCancel => State == "running" && ((Kind != "delete" && Kind != "java-delete") || Phase == "等待游戏退出") && !DeploymentFinalizing
            && !(Kind == "transfer" && (Phase == "提交版本登记" || Phase == "清理源目录" || Phase == "转移完成"));

        public Dictionary<string, object> ToJson()
        {
            long networkSpeed = Writes.SampleNetwork(State == "running");
            var eta = EtaDownload;
            string[] lines;
            lock (Lines) lines = Lines.ToArray();
            var result = new Dictionary<string, object>
            {
                { "state", State }, { "id", Id }, { "displayName", DisplayName }, { "resultId", ResultId }, { "gameDir", GameDir }, { "kind", Kind }, { "phase", Phase },
                { "runId", RunId }, { "queueKey", QueueKey },
                { "pendingFiles", PendingFiles },
                { "deploymentStatus", DeploymentStatus }, { "deploymentSeconds", DeploymentSeconds },
                { "cancelRequested", CancelRequested }, { "warning", Warning },
                { "removedVersionIds", RemovedVersionIds.ToArray() },
                { "done", Done }, { "total", Total }, { "failed", Failed }, { "bytes", Bytes }, { "error", Error }, { "destination", Destination },
                { "startedAt", StartedAt }, { "endedAt", EndedAt },
                { "lines", lines },
                { "speedBps", networkSpeed },
                { "speedUnverified", Writes.NetworkEstimateUnverified },
                { "totalBytes", TotalBytes },
                { "byteTotalExact", ByteTotalExact },
                { "etaDownload", eta == null ? null : new Dictionary<string, object>
                    { { "phase", eta.Phase }, { "bytes", eta.DoneBytes }, { "totalBytes", eta.TotalBytes } } },
                { "overallPercent", State == "done" ? 100 : Math.Min(99, OverallPercent) },
                { "writeSpeedBps", Writes.Sample(State == "running") },
                { "canCancel", CanCancel },
            };
            if (BedrockRetryAttempted) result["bedrockRetryAttempted"] = true;
            if (Kind == "bedrock" && State == "error") BedrockDeploymentDiagnostics.AddRepairInfo(result);
            if (!string.IsNullOrEmpty(BedrockOutcome)) result["bedrockOutcome"] = BedrockOutcome;
            return result;
        }
    }

    /// <summary>安装队列：任务忙时后续请求排队，一次只跑一个但可以连续装多个版本</summary>
    internal static class InstallQueue
    {
        private sealed class PendingItem
        {
            public string Key;
            public string Kind;
            public string Label;
            public string GameDir;
            public Func<object> Start;
            public Action Cancel;
            public long EnqueuedAt;
            public bool Started;
        }

        private static readonly List<PendingItem> Pending = new List<PendingItem>();
        private static readonly object Gate = new object();
        private static bool _pumping;
        internal static bool HasPending { get { lock (Gate) return _pumping || Pending.Count != 0; } }
        private static readonly AsyncLocal<PendingItem> Starting = new AsyncLocal<PendingItem>();
        internal static long QueueTicks => Starting.Value == null ? 0 : System.Diagnostics.Stopwatch.GetTimestamp() - Starting.Value.EnqueuedAt;

        // Tasks.Run takes ownership only after its gate and target checks succeed.
        // A rejected start must release the queue reservation, not a running job.
        internal static string ClaimKey(string key)
        {
            var item = Starting.Value;
            if (item == null) return key ?? "";
            item.Started = true;
            Starting.Value = null;
            return item.Key;
        }

        public static List<object> Snapshot()
        {
            lock (Gate) return Pending.Select((item, i) => (object)new Dictionary<string, object>
            {
                { "index", i + 1 }, { "key", item.Key }, { "id", item.Label }, { "label", item.Label }, { "kind", item.Kind },
                { "gameDir", item.GameDir },
            }).ToList();
        }

        public static int Add(string id)
        {
            return Add("install", id, () => Api.Install(id));
        }

        public static int Add(string kind, string label, Func<object> start)
        {
            return Add(kind, label, start, null);
        }

        public static int Add(string kind, string label, Func<object> start, Action onCancel)
        {
            int position;
            AddWithKey(kind, label, start, onCancel, out position);
            return position;
        }

        public static string AddWithKey(string kind, string label, Func<object> start, Action onCancel, out int position, string gameDir = null)
        {
            lock (Gate)
            {
                var item = new PendingItem
                {
                    Key = Guid.NewGuid().ToString("n"),
                    Kind = kind ?? "download",
                    Label = label ?? "下载任务",
                    GameDir = string.IsNullOrWhiteSpace(gameDir) ? Store.McDir : Store.NormalizeMcDir(gameDir),
                    Start = start,
                    Cancel = onCancel,
                    EnqueuedAt = System.Diagnostics.Stopwatch.GetTimestamp(),
                };
                if (item.Kind == "create" && (Tasks.IsCreating(item.Label, item.GameDir) ||
                    Pending.Any(x => x.Kind == "create" && string.Equals(x.Label, item.Label, StringComparison.OrdinalIgnoreCase)
                        && ConfigurationTargets.SameDirectory(x.GameDir, item.GameDir))))
                    throw new InvalidOperationException("该目录已有同名实例正在创建或排队：「" + item.Label + "」");
                Pending.Add(item);
                position = Pending.Count;
                return item.Key;
            }
        }

        public static void Remove(string id)
        {
            lock (Gate) Pending.RemoveAll(x => string.Equals(x.Label, id, StringComparison.OrdinalIgnoreCase));
        }

        public static bool Cancel(string key)
        {
            Action onCancel = null;
            lock (Gate)
            {
                int index = Pending.FindIndex(x => string.Equals(x.Key, key, StringComparison.OrdinalIgnoreCase));
                if (index < 0) return false;
                onCancel = Pending[index].Cancel;
                Pending.RemoveAt(index);
            }
            try { if (onCancel != null) onCancel(); } catch { }
            return true;
        }

        /// <summary>空闲时自动取下一个排队任务</summary>
        public static void Pump()
        {
            lock (Gate)
            {
                if (_pumping || Tasks.Busy || Pending.Count == 0) return;
                _pumping = true;
            }
            Task.Run(async () =>
            {
                try
                {
                    while (true)
                    {
                        PendingItem next;
                        lock (Gate)
                        {
                            if (Tasks.Busy || Pending.Count == 0) break;
                            next = Pending[0];
                            Pending.RemoveAt(0);
                        }
                        try
                        {
                            Starting.Value = next;
                            using (Store.UseGameDir(next.GameDir))
                            {
                                var result = next.Start() as Dictionary<string, object>;
                                if (!next.Started && result != null && object.Equals(Json.Pick(result, "started"), false)
                                    && !object.Equals(Json.Pick(result, "queued"), true))
                                    throw new InvalidOperationException(Json.Str(Json.Pick(result, "reason"),
                                        object.Equals(Json.Pick(result, "manualDownload"), true)
                                            ? "此文件需要手动下载，请返回资源页重新选择。" : "排队任务未能启动"));
                            }
                        }
                        catch (Exception error)
                        {
                            if (!next.Started)
                            {
                                try { next.Cancel?.Invoke(); } catch { }
                                long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                                TaskHistory.Record(new TaskState {
                                    Id = next.Label, Kind = next.Kind, QueueKey = next.Key, GameDir = next.GameDir,
                                    State = "error", Phase = "排队任务未能启动", Error = error.Message,
                                    StartedAt = now, EndedAt = now,
                                });
                            }
                            else Geode.Core.Log.Error("排队任务已启动，返回状态失败", error);
                        }
                        finally { Starting.Value = null; }
                        // 等这个任务结束
                        while (Tasks.Busy) await Task.Delay(500).ConfigureAwait(false);
                    }
                }
                finally
                {
                    lock (Gate) _pumping = false;
                    Pump();
                }
            });
        }
    }

    internal static class Tasks
    {
        private static CancellationTokenSource _cts = new CancellationTokenSource();

        /// <summary>当前任务的取消令牌，下载/解压循环里检查它</summary>
        public static CancellationToken Token { get { return _cts.Token; } }

        public static void ThrowIfCancelled() { _cts.Token.ThrowIfCancellationRequested(); }

        /// <summary>只取消按下按钮时显示的那次任务，不能把过时的请求转给下一项。</summary>
        public static bool Cancel(string runId) => CancelTask(null, runId);

        private static bool CancelTask(TaskState expected, string runId = null)
        {
            CancellationTokenSource cancellation;
            lock (Gate)
            {
                var task = Current;
                if (expected != null ? !ReferenceEquals(task, expected) : task.RunId != runId) return false;
                if (!task.CanCancel || task.CancelRequested) return false;
                task.CancelRequested = true;
                task.Log("收到取消请求，正在中断…");
                cancellation = _cts;
            }
            try { cancellation.Cancel(); } catch { }
            return true;
        }


        internal static void BeginDeletion(Action<InstallProgress> report)
        {
            lock (Gate)
            {
                if (Current.CancelRequested) throw new OperationCanceledException();
                report(new InstallProgress { Phase = "准备删除", OverallPercent = 0 });
            }
        }

        private static string FormatBytes(long b)
        {
            if (b < 1024) return b + " B";
            if (b < 1024 * 1024) return (b / 1024.0).ToString("0.1") + " KB";
            if (b < 1024 * 1024 * 1024) return (b / 1024.0 / 1024).ToString("0.1") + " MB";
            return (b / 1024.0 / 1024 / 1024).ToString("0.2") + " GB";
        }

        private static string EndPhase(string kind, bool success)
        {
            if (kind == "loader") return success ? "加载器变更完成" : "加载器变更失败";
            if (kind == "delete" || kind == "java-delete") return success ? "删除完成" : "删除失败";
            if (kind == "bedrock-uninstall") return success ? "卸载完成" : "卸载失败";
            if (kind == "bedrock-move") return success ? "移动完成" : "移动失败";
            if (kind == "modupdate") return success ? "模组更新完成" : "模组更新失败";
            if (kind == "repair") return success ? "修复完成" : "修复失败";
            if (kind == "transfer") return success ? "转移完成" : "转移失败";
            if (kind == "create" || kind == "install" || kind == "bedrock" || kind == MultiplayerService.ModuleInstallTaskKind) return success ? "安装完成" : "安装失败";
            if (kind == "resource" || kind == "bedrock-resource" || kind == "java") return success ? "下载完成" : "下载失败";
            return success ? "完成" : "失败";
        }

        internal static bool IsDownloadTask(string kind)
        {
            return kind == "create" || kind == "install" || kind == "bedrock" || kind == "resource" || kind == "java"
                || kind == "bedrock-resource" || kind == "modupdate" || kind == "repair";
        }

        private static readonly object Gate = new object();
        public static TaskState Current = new TaskState();
        internal static bool AllowsLaunch(string kind, bool staged) =>
            staged || kind == "java" || kind == "bedrock" || kind == "bedrock-resource"
            || kind == "modupdate" || kind == "create" || kind == "loader";

        // Reserve startup under the same gate that publishes a download. Unknown jobs stay exclusive.
        internal static bool TryBeginLaunch(string id)
        {
            lock (Gate)
            {
                if (LaunchPreparation.Inspecting || (Current.State == "running" && !AllowsLaunch(Current.Kind, Current.Staged))) return false;
                LaunchPreparation.Begin(id, Store.McDir);
                return true;
            }
        }

        /// <summary>任务结束后清掉记录，界面不会一直挂着这条任务。</summary>
        private static async Task ScheduleReset(TaskState task, int ms)
        {
            await Task.Delay(ms).ConfigureAwait(false);
            lock (Gate)
            {
                if (ReferenceEquals(Current, task) &&
                    (task.State == "done" || task.State == "error" || task.State == "cancelled"))
                    Current = new TaskState();
            }
        }


        public static bool DownloadBusy { get { lock (Gate) return Current.State == "running"; } }
        internal static bool IsCreating(string name, string gameDir)
        {
            lock (Gate) return Current.State == "running" && Current.Kind == "create"
                && string.Equals(Current.Id, name, StringComparison.OrdinalIgnoreCase)
                && ConfigurationTargets.SameDirectory(Current.GameDir, gameDir);
        }
        public static bool Busy { get { lock (Gate) return Current.State == "running" || LaunchPreparation.Inspecting; } }

        /// <summary>同一时间只跑一个安装任务，进度通过 Current 暴露给前端轮询</summary>
        public static Task<TaskState> Run(string kind, string id, Func<Action<InstallProgress>, Task<Dictionary<string, object>>> fn, Action onAbort = null, string destination = null, string queueKey = null, string taskGameDir = null, CancellationToken launchToken = default(CancellationToken), string displayName = null, bool bedrockRetry = false, bool staged = false)
        {
            long queueTicks = InstallQueue.QueueTicks;
            // Pin the request's game root before the worker is scheduled. The task's
            // displayed destination (taskGameDir) can be different from the active
            // storage root, so it must not be used as the filesystem context.
            string executionGameDir = Store.McDir;
            TaskState task;
            lock (Gate)
            {
                if (Current.State == "running") throw new InvalidOperationException("已有下载任务正在进行，请等待完成");
                bool compatible = AllowsLaunch(kind, staged);
                if (LaunchPreparation.Inspecting && !compatible && !launchToken.CanBeCanceled)
                    throw new InvalidOperationException("正在准备启动，请稍后再修改游戏文件");
                _cts = new CancellationTokenSource();
                task = new TaskState
                {
                    State = "running",
                    Kind = kind,
                    Staged = staged,
                    Id = id,
                    DisplayName = displayName ?? "",
                    BedrockRetryAttempted = bedrockRetry,
                    GameDir = string.IsNullOrWhiteSpace(taskGameDir) ? Store.McDir : Store.NormalizeMcDir(taskGameDir),
                    Phase = kind == "transfer" ? "准备转移" : kind == "delete" ? "准备删除" : "准备中",
                    Destination = destination ?? "",
                    StartedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                };
                task.QueueKey = InstallQueue.ClaimKey(queueKey);
                Current = task;
            }

            // A launch cancellation must also interrupt a repair download. Register only after
            // this run has installed its own CTS/Current state so an already-cancelled launch
            // cannot accidentally cancel a previous, unrelated task.
            CancellationTokenRegistration launchCancellation = default(CancellationTokenRegistration);
            if (launchToken.CanBeCanceled)
                launchCancellation = launchToken.Register(() => CancelTask(task));

            return Task.Run(async () =>
            {
                // AsyncLocal normally flows into Task.Run, but installs may be started
                // from queued/API continuations. Re-establish the captured root explicitly
                // so staging, libraries, assets and final publication all use one root.
                using (Store.UseResolvedGameDir(executionGameDir))
                {
                    var performance = Geode.Core.DownloadPerformance.Begin(kind);
                    Geode.Core.DownloadPerformance.Duration("wait.task-queue", queueTicks);
                    Geode.Core.TransferMetrics.Active.Value = task.Writes;
                    InstallationVisibility visibility = null;
                    try
                    {
                        if (kind == "create" || kind == "install" || kind == "resource")
                            visibility = new InstallationVisibility(Store.McDir);
                        var result = await fn(p =>
                        {
                            lock (Gate)
                            {
                                task.ApplyProgress(p);
                            }
                        }).ConfigureAwait(false);

                        // Clean once after the whole task has committed, not after
                        // individual files. Errors/cancellation bypass this branch
                        // so checkpoint data stays available for retries.
                        var bedrockOutcome = kind == "bedrock" ? Json.Str(Json.Pick(result, "bedrockOutcome")) : "";
                        if (IsDownloadTask(kind) && string.IsNullOrEmpty(bedrockOutcome))
                            Geode.Core.SharedObjectCache.ClearAfterDownload();

                        // Publish the finished library before the UI observes "done".
                        if (visibility != null) { visibility.Dispose(); visibility = null; }
                        lock (Gate)
                        {
                            task.State = "done";
                            task.ResultId = Json.Str(result != null && result.ContainsKey("id") ? result["id"] : null, task.Id);
                            task.BedrockOutcome = bedrockOutcome;
                            if (string.IsNullOrEmpty(task.BedrockOutcome)) task.Phase = EndPhase(kind, true);
                            task.EndedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                            if (result != null && result.ContainsKey("bytes")) task.Bytes = Json.Long(result["bytes"]);
                            if (result != null && (kind == "create" || kind == "install") && result.ContainsKey("dir"))
                            {
                                string actualDir = Json.Str(result["dir"]);
                                if (!string.IsNullOrWhiteSpace(actualDir) && Path.IsPathRooted(actualDir)) task.Destination = actualDir;
                            }
                            if (result != null && result.ContainsKey("removedVersionIds"))
                                task.RemovedVersionIds = Json.Arr(result["removedVersionIds"]).Select(value => Json.Str(value))
                                    .Where(x => !string.IsNullOrWhiteSpace(x)).ToList();
                            string warning = Json.Str(result != null && result.ContainsKey("warning") ? result["warning"] : null);
                            if (!string.IsNullOrWhiteSpace(warning))
                            {
                                task.Warning = warning;
                                task.Log("提示：" + warning);
                            }
                        }
                        _ = ScheduleReset(task, kind == "delete" ? 30000 : 5000);
                        TaskHistory.Record(task);
                    }
                    catch (OperationCanceledException)
                    {
                        // 取消后由具体任务决定回滚或保留续传断点。
                        if (onAbort != null)
                        {
                            try { onAbort(); }
                            catch (Exception ce) { try { lock (Gate) task.Log("清理未完成文件时出错：" + ce.Message); } catch { } }
                        }
                        lock (Gate)
                        {
                            task.State = "cancelled";
                            task.Phase = "已取消";
                            task.EndedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                            task.Log(kind == "bedrock" ? "任务已取消，已下载的基岩版安装包可在重试时校验复用" : kind == "transfer" ? "转移已取消，源版本保留" : "任务已取消，可用下载断点已保留");
                        }
                        _ = ScheduleReset(task, 1500);
                        TaskHistory.Record(task);
                    }
                    catch (Exception e)
                    {
                        // 失败信息保留久一点，避免用户刚打开任务页任务就消失。
                        try { Geode.Core.Log.Error("任务失败：" + kind + " " + id, e); } catch { }
                        lock (Gate)
                        {
                            task.State = "error";
                            task.Error = e.Message;
                            task.Phase = EndPhase(kind, false);
                            task.Log((kind == "bedrock" || kind == "bedrock-move") && BedrockDeploymentDiagnostics.IsInstallFailure(e.Message)
                                ? e.Message : "失败：" + e.Message);
                            task.EndedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                        }
                        _ = ScheduleReset(task, 30000);
                        TaskHistory.Record(task);
                    }
                    finally
                    {
                        launchCancellation.Dispose();
                        if (visibility != null) visibility.Dispose();
                        performance.Outcome(task.State);
                        performance.Dispose();
                        Geode.Core.TransferMetrics.Active.Value = null;
                        CacheQuota.Trim();
                        // 当前任务结束后，自动启动下一项排队下载。
                        InstallQueue.Pump();
                    }
                    return task;
                }
            });
        }
    }

    /// <summary>前端通过 WebView2 的 postMessage 调用这些接口，路径和原来 Node 版的 /api/* 一致</summary>
    internal static class Api
    {
        private static OsCtx Ctx { get { return OsCtx.Current(); } }

        private static List<Dictionary<string, object>> _notesCache;
        private static DateTime _notesAt = DateTime.MinValue;
        private static readonly object BootstrapGate = new object();
        private static Task<object> _bootstrapInFlight;

        private static readonly object NotesGate = new object();
        private static Task<List<Dictionary<string, object>>> _notesInFlight;

        private static Task<List<Dictionary<string, object>>> NotesAsync()
        {
            lock (NotesGate)
            {
                if (_notesInFlight != null && !_notesInFlight.IsCompleted) return _notesInFlight;
                return _notesInFlight = LoadNotesAsync();
            }
        }

        private static async Task<List<Dictionary<string, object>>> LoadNotesAsync()
        {
            if (_notesCache != null && (DateTime.UtcNow - _notesAt).TotalMinutes < 10) return _notesCache;
            try
            {
                _notesCache = await Changelog.NotesAsync().ConfigureAwait(false);
                _notesAt = DateTime.UtcNow;
            }
            catch (Exception ex)
            {
                // 更新日志只影响展示，不能让目录页或已安装版本详情因 Mojang
                // 的 launchercontent 服务不可达而整体加载失败。
                Geode.Core.Log.Warn("Mojang 更新日志暂不可用，继续使用本地缓存：" + ex.Message);
                var cached = Changelog.CachedNotes();
                if (cached.Count > 0 || _notesCache == null) _notesCache = cached;
                // 失败后留出一分钟再试，避免切换版本时连续请求故障服务。
                _notesAt = DateTime.UtcNow.AddMinutes(-9);
            }
            return _notesCache;
        }

        private static async Task<object> LibraryCovers(Dictionary<string, object> body)
        {
            var requested = Json.Arr(Json.Pick(body, "versions")).Select(value => Json.Str(value))
                .Where(version => !string.IsNullOrWhiteSpace(version) && version.Length <= 96)
                .Distinct(StringComparer.OrdinalIgnoreCase).Take(256).ToArray();
            var covers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (requested.Length == 0) return covers;
            var notes = await NotesAsync().ConfigureAwait(false);
            foreach (string version in requested)
            {
                var note = Changelog.Find(notes, version);
                string image = Json.Str(Json.Pick(note, "image"));
                if (!string.IsNullOrEmpty(image)) covers[version] = image;
            }
            return covers;
        }

        private static void AttachVersionNotes(List<Dictionary<string, object>> installed, List<Dictionary<string, object>> notes)
        {
            foreach (var item in installed)
            {
                var version = Json.Str(Json.Pick(item, "mc"));
                item["note"] = JavaNotes.Brief(version, Changelog.Find(notes, version));
            }
        }

        public static Task<object> Bootstrap()
        {
            // 多个首屏/后台请求撞在一起时共享同一次本地版本与实例扫描。
            // 扫描结束后，后续普通刷新仍会重新读取最新状态。
            lock (BootstrapGate)
            {
                if (_bootstrapInFlight != null && !_bootstrapInFlight.IsCompleted)
                    return _bootstrapInFlight;
                var pending = _bootstrapInFlight = BootstrapCore();
                pending.ContinueWith(completed =>
                {
                    lock (BootstrapGate)
                        if (_bootstrapInFlight == completed) _bootstrapInFlight = null;
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                return pending;
            }
        }

        private static object StartupJava()
        {
            string configured = Store.LoadSettings().JavaPath;
            var verified = Geode.Core.Java.ValidateSavedDetected(configured);
            var requested = Geode.Core.JavaDiscovery.Executable(configured);
            if (requested != null) requested = Geode.Core.JavaDiscovery.Canonical(requested);
            // Reuse the actual startup probes, not the display-only metadata from bootstrap.
            var selected = requested == null
                ? Java.ChooseCompatible(verified, 0, int.MaxValue)
                : verified.FirstOrDefault(j => string.Equals(j.Path, requested, StringComparison.OrdinalIgnoreCase));
            var detected = selected == null ? Java.Detect(configured)
                : new JavaInfo { Cmd = selected.Path, Version = selected.Version, Major = selected.Major };
            return new Dictionary<string, object> { { "cmd", detected.Cmd }, { "version", detected.Version }, { "major", detected.Major } };
        }

        private static async Task<object> BootstrapCore()
        {
            StartupTrace.Mark("开始读取本地首屏数据");
            var s = Store.LoadSettings();
            var savedJava = await Task.Run(() => Geode.Core.Java.GetStartupDetected(s.JavaPath)).ConfigureAwait(false);
            var selectedJava = savedJava.FirstOrDefault(j => string.Equals(j.Path, Geode.Core.JavaDiscovery.Executable(s.JavaPath), StringComparison.OrdinalIgnoreCase)) ?? savedJava.FirstOrDefault();
            var java = selectedJava == null ? new JavaInfo() : new JavaInfo { Cmd = selectedJava.Path, Version = selectedJava.Version, Major = selectedJava.Major };
            var installed = await StartupVersions.ForBootstrap(s).ConfigureAwait(false);
            StartupTrace.Mark("版本列表就绪");
            // The download view gets latest/count from /api/catalog. Don't deserialize
            // the entire cached manifest for two fields the dashboard doesn't use.
            var notes = installed.Count > 0 ? _notesCache ?? Changelog.CachedNotes() : null;
            AttachVersionNotes(installed, notes);
            string recoveryNotice = InstallationRecovery.LastNotice ?? "";
            InstallationRecovery.LastNotice = "";

            List<object> running;
            lock (Launcher.Running)
                running = Launcher.Running.Values.Select(r => (object)new Dictionary<string, object>
                {
                    { "version", r.Version }, { "pid", r.Pid }, { "startedAt", r.StartedAt },
                    { "state", EffectiveState(r) }, { "gameDir", r.GameDir },
                }).ToList();

            return new Dictionary<string, object>
            {
                { "settings", s.ToJson() },
                { "instances", Instances.LoadAll().Select(r => (object)r.ToJson()).ToList() },
                { "folders", LibraryFolders.ToJson(installed) },
                { "queue", InstallQueue.Snapshot() },
                { "memory", MemoryInfo() },
                { "liteLoaderSupportedMc", LiteLoaderSupport.SupportedVersions() },
                { "os", new Dictionary<string, object> { { "name", Ctx.Name }, { "arch", Ctx.Arch } } },
                { "java", new Dictionary<string, object> { { "cmd", java.Cmd }, { "version", java.Version }, { "major", java.Major } } },
                { "latest", new Dictionary<string, object>() },
                { "installed", installed },
                { "recoveryNotice", recoveryNotice },
                { "onboardingCompleted", Onboarding.Completed() },
                { "running", running },
                { "task", Tasks.Current.ToJson() },
                { "counts", new Dictionary<string, object> { { "versions", null }, { "notes", notes?.Count } } },
                { "accounts", Geode.Core.Accounts.PublicList() },
                { "currentAccount", Geode.Core.Accounts.Current == null ? null : Geode.Core.Accounts.Current.ToJson() },
            };
        }

        /// <summary>只刷新一个游戏目录的版本、实例与分组数据，避免删除完成后重复执行完整 bootstrap。</summary>
        public static object VersionSnapshot()
        {
            var settings = Store.LoadSettings();
            var installed = StartupVersions.Read(settings);
            foreach (var version in installed) version["gameDir"] = Store.McDir;
            AttachVersionNotes(installed, _notesCache);
            return new Dictionary<string, object>
            {
                { "installed", installed },
                { "instances", Instances.Load().Select(record => (object)record.ToJson()).ToList() },
                { "folders", LibraryFolders.ToJson(installed) },
                { "lastVersion", settings.LastVersion },
            };
        }

        public static async Task<object> Catalog(bool all)
        {
            var s = Store.LoadSettings();
            var manifest = await McVersion.ManifestAsync().ConfigureAwait(false);
            var notes = await NotesAsync().ConfigureAwait(false);
            var installed = new HashSet<string>(StartupVersions.ReadAll(s).Select(v => Json.Str(v["id"])));

            // 预先建索引：原来每个版本都线性扫一遍 419 篇日志（921×838 次字符串比较）
            var noteByVersion = new Dictionary<string, Dictionary<string, object>>(StringComparer.OrdinalIgnoreCase);
            var noteByPrefix = new Dictionary<string, Dictionary<string, object>>(StringComparer.OrdinalIgnoreCase);
            foreach (var n in notes)
            {
                var nv = Json.Str(n.ContainsKey("version") ? n["version"] : null);
                if (string.IsNullOrEmpty(nv)) continue;
                if (!noteByVersion.ContainsKey(nv)) noteByVersion[nv] = n;
                var stem = nv.Split('-')[0];
                var parts = stem.Split('.');
                var prefix = parts.Length >= 2 ? parts[0] + "." + parts[1] : stem;
                if (!noteByPrefix.ContainsKey(prefix)) noteByPrefix[prefix] = n;
            }

            var list = new List<object>();
            foreach (var raw in Json.Arr(manifest["versions"]))
            {
                var v = Json.Obj(raw);
                var type = Json.Str(v.ContainsKey("type") ? v["type"] : null);
                if (!all && type != "release") continue;
                var id = Json.Str(v["id"]);
                Dictionary<string, object> note;
                if (!noteByVersion.TryGetValue(id ?? "", out note))
                {
                    var stem2 = (id ?? "").Split('-')[0];
                    var parts2 = stem2.Split('.');
                    var prefix2 = parts2.Length >= 2 ? parts2[0] + "." + parts2[1] : stem2;
                    if (!noteByPrefix.TryGetValue(prefix2, out note)) note = null;
                }
                var brief = JavaNotes.Brief(id, note);
                list.Add(new Dictionary<string, object>
                {
                    { "id", id },
                    { "type", type },
                    { "releaseTime", Json.Str(Json.Pick(v, "releaseTime"), Json.Str(Json.Pick(brief, "date"), "")) },
                    { "note", brief },
                    { "installed", installed.Contains(id) },
                });
            }
            return new Dictionary<string, object>
            {
                { "latest", manifest["latest"] },
                { "total", list.Count },
                { "versions", list },
            };
        }

        /// <summary>
        /// 基岩版状态：只暴露最新的一个正式版（预览版和历史版本不对外），
        /// 附带本机已安装版本、已下载的安装包和 Gaming Services 是否就绪。
        /// </summary>
        public static async Task<object> BedrockCatalog(bool force = false)
        {
            var versions = await BedrockDownloader.CatalogAsync(force).ConfigureAwait(false);
            var latest = BedrockDownloader.LatestRelease(versions);
            Dictionary<string, object> item = null;
            if (latest != null)
            {
                item = latest.ToDictionary(pair => pair.Key, pair => pair.Value);
                item["packageVersion"] = BedrockDownloader.PackageVersionOf(latest);
                item["note"] = await BedrockNoteAsync(force).ConfigureAwait(false);
            }
            var snapshot = BedrockGame.Query(force);
            return new Dictionary<string, object>
            {
                { "item", item },
                { "installed", snapshot.Installed },
                { "installedLocation", snapshot.Location },
                { "installationIssue", snapshot.Problem },
                { "gamingServices", snapshot.Gaming },
                { "gamingNeedsRepair", snapshot.GamingNeedsRepair },
                { "downloaded", BedrockDownloader.Downloaded() },
                { "installDir", (Store.LoadSettings().BedrockInstallDir ?? "").Trim() },
                { "installDirCustom", (Store.LoadSettings().BedrockInstallDir ?? "").Trim().Length > 0 },
                { "defaultVolume", BedrockGame.DefaultVolumePath() },
                { "busy", Tasks.Busy },
            };
        }

        /// <summary>Fast local-only status probe for the sidebar; does not wait for online catalogs or patch notes.</summary>
        public static object BedrockStatus(bool force = false)
        {
            var snapshot = BedrockGame.Query(force);
            return new Dictionary<string, object>
            {
                { "installed", snapshot.Installed },
                { "installedLocation", snapshot.Location },
                { "installationIssue", snapshot.Problem },
                { "gamingServices", snapshot.Gaming },
                { "gamingNeedsRepair", snapshot.GamingNeedsRepair },
                { "downloaded", BedrockDownloader.Downloaded() },
            };
        }

        /// <summary>读取 Mojang 官方 Bedrock 更新公告，复用 Java 详情页的横幅和公告卡片数据结构。</summary>
        private static async Task<Dictionary<string, object>> BedrockNoteAsync(bool force)
        {
            const string baseUrl = "https://launchercontent.mojang.com";
            try
            {
                var root = Json.Obj(await Net.GetJsonAsync(baseUrl + "/v2/bedrockPatchNotes.json",
                    "patchnotes/bedrock-index.json", 1, force).ConfigureAwait(false));
                var entries = Json.Arr(Json.Pick(root, "entries")).Select(Json.Obj).Where(x => x != null).ToList();
                var entry = entries.FirstOrDefault(x => string.Equals(Json.Str(Json.Pick(x, "patchNoteType")), "retail", StringComparison.OrdinalIgnoreCase))
                    ?? entries.FirstOrDefault();
                if (entry == null) return null;

                var image = Json.Str(Json.Pick(entry, "image", "url"));
                if (!string.IsNullOrWhiteSpace(image) && image.StartsWith("/", StringComparison.Ordinal)) image = baseUrl + image;
                var originalShort = Json.Str(Json.Pick(entry, "shortText"), "");
                return new Dictionary<string, object>
                {
                    { "title", Json.Str(Json.Pick(entry, "title"), "Minecraft 基岩版更新") },
                    { "version", Json.Str(Json.Pick(entry, "version"), "") },
                    { "date", Json.Str(Json.Pick(entry, "date"), "") },
                    { "short", originalShort }, { "originalShort", originalShort },
                    { "image", image },
                    { "contentPath", Json.Str(Json.Pick(entry, "contentPath"), "") },
                };
            }
            catch (Exception ex)
            {
                try { Geode.Core.Log.Warn("读取 Mojang 基岩版更新公告失败：" + ex.Message); } catch { }
                return null;
            }
        }

        public static object BedrockInstall(string version, bool confirmGamingServices = false, Version runtimeMinimum = null, bool compatibility = false)
        {
            if (Tasks.DownloadBusy) throw new InvalidOperationException("请等待当前下载或安装任务完成");
            var requested = string.IsNullOrWhiteSpace(version) ? "最新正式版" : version.Trim();
            // The task owns the preflight too: do not wait for AppX/PowerShell on WebView's UI thread.
            Tasks.Run("bedrock", requested, async tick =>
            {
                var ct = Tasks.Token;
                tick(new InstallProgress { Phase = "读取基岩版目录" });
                var catalog = await BedrockDownloader.CatalogAsync(ct: ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                var latest = BedrockDownloader.LatestRelease(catalog);
                if (latest == null) throw new InvalidDataException("基岩版目录中没有可用的正式版");
                var id = Json.Str(Json.Pick(latest, "id"));
                if (!string.IsNullOrWhiteSpace(version) && !string.Equals(requested, id, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("只提供最新的基岩版正式版（" + id + "），无法安装 " + version);

                // Never download, change components or check another disk for a
                // release the current user already has. Do not trust UI state.
                var packageVersion = BedrockDownloader.PackageVersionOf(latest);
                var guard = new BedrockInstallGuard(id, packageVersion, tick, ct);
                tick(new InstallProgress { Phase = "检查已安装的基岩版" });
                var current = BedrockGame.Query(force: true, ct: ct);
                var skipped = guard.SkipIfInstalled(current, 0);
                if (skipped != null) return skipped;
                current.RequireGamingStatus();
                if (current.Gaming.Length == 0 && !confirmGamingServices)
                    throw new InvalidOperationException("这台电脑还没有 Microsoft Gaming Services。请刷新基岩版页面并明确同意后再继续。");
                if (current.GamingNeedsRepair && !confirmGamingServices) current.RequireHealthyGaming();

                tick(new InstallProgress { Phase = "检查基岩版安装位置" });
                var volumes = BedrockGame.ListVolumes(true, ct);
                ct.ThrowIfCancellationRequested();
                var installVolume = compatibility ? BedrockPackageStage.InstallVolume(volumes, current)
                    : (Store.LoadSettings().BedrockInstallDir ?? "").Trim();
                var selected = installVolume.Length > 0
                    ? volumes.Find(v => string.Equals(v.Path, installVolume, StringComparison.OrdinalIgnoreCase))
                    : volumes.Find(v => v.IsDefault);
                if (installVolume.Length > 0 && selected == null)
                    throw new InvalidOperationException("设置的基岩版安装位置（" + installVolume + "）已不是可用的 Windows 包卷，请在「安装位置」里重新选择。");
                if (selected != null && selected.Problem.Length > 0 &&
                    (installVolume.Length > 0 || current.Installed.Length == 0))
                    throw new InvalidOperationException(selected.Path + "：" + selected.Problem);
                tick(new InstallProgress { Phase = "准备基岩版安装包", Destination = installVolume.Length == 0 && current.Location.Length > 0
                    ? current.Location : selected?.Path ?? "Windows 默认包卷" });

                ct.ThrowIfCancellationRequested();
                var downloaded = await BedrockDownloader.DownloadAsync(latest, tick, ct).ConfigureAwait(false);
                var path = Json.Str(downloaded != null && downloaded.ContainsKey("path") ? downloaded["path"] : null);
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) throw new FileNotFoundException("基岩版安装包不存在");

                var bytes = Json.Long(Json.Pick(downloaded, "bytes"));
                tick(new InstallProgress { Phase = "核对已安装的基岩版" });
                current = BedrockGame.Query(force: true, ct: ct);
                skipped = guard.SkipIfInstalled(current, bytes);
                if (skipped != null) return skipped;
                bool checkUpdates = confirmGamingServices && (compatibility || current.GamingNeedsRepair);
                BedrockGame.EnsureGamingServices(tick, ct, confirmGamingServices, current, checkUpdates);
                Tasks.ThrowIfCancelled();
                if (runtimeMinimum != null)
                {
                    BedrockGame.EnsureAppRuntime(runtimeMinimum, tick, ct);
                    Tasks.ThrowIfCancelled();
                }
                // Automatic recovery changes only the source, never the selected
                // package volume or consent to install/update system components.
                for (int attempt = compatibility ? 1 : 0; attempt <= 1; attempt++)
                using (var stage = attempt == 1
                    ? await BedrockPackageStage.PrepareAsync(path, bytes, Json.Str(Json.Pick(latest, "md5")),
                        current.Installed.Length == 0 ? selected?.Path : null, tick, ct).ConfigureAwait(false)
                    : null)
                {
                    if (stage != null || current.Gaming.Length == 0 || checkUpdates || runtimeMinimum != null)
                    {
                        // The Store can finish while WinGet or a local copy is running.
                        tick(new InstallProgress { Phase = "核对已安装的基岩版" });
                        current = BedrockGame.Query(force: true, ct: ct);
                        skipped = guard.SkipIfInstalled(current, bytes);
                        if (skipped != null) return skipped;
                        current.RequireHealthyGaming();
                        if (compatibility) installVolume = BedrockPackageStage.InstallVolume(volumes, current);
                    }
                    try
                    {
                        skipped = guard.Deploy(
                            () => BedrockGame.InstallPackage(stage?.FileName ?? path, tick, ct, installVolume.Length > 0 ? installVolume : null),
                            () => BedrockGame.Query(force: true, ct: ct), bytes);
                        if (skipped != null) return skipped;
                    }
                    catch (IOException ex) when (attempt == 0 && BedrockDeploymentDiagnostics.StageableOpenCode(ex.Message) is string openCode)
                    {
                        ct.ThrowIfCancellationRequested();
                        var activity = BedrockDeploymentDiagnostics.Activity(ex.Message);
                        tick(new InstallProgress {
                            Phase = "Windows 无法打开安装包（0x80073CF0 / " + openCode + "），将使用本地副本重试一次"
                                + (activity == Guid.Empty ? "" : " · ActivityId=" + activity),
                            BedrockRetryAttempted = true
                        });
                        // Windows may have registered the game despite the failure.
                        current = BedrockGame.Query(force: true, ct: ct);
                        skipped = guard.SkipIfInstalled(current, bytes);
                        if (skipped != null) return skipped;
                        current.RequireHealthyGaming();
                        continue;
                    }
                    catch (IOException ex) when (runtimeMinimum != null && BedrockDeploymentDiagnostics.AppRuntimeMinimum(ex.Message) != null)
                    {
                        throw new IOException(BedrockGame.RuntimeRepairFailed + "已检测到运行库，但 Windows 仍无法使用它。" + ex.Message, ex);
                    }
                    guard.Confirm(BedrockGame.ConfirmDeployment(packageVersion));
                    break;
                }
                BedrockDownloader.RemoveInstalledPackage(id, path, bytes);
                return new Dictionary<string, object> { { "id", id }, { "bytes", bytes }, { "path", path } };
            }, displayName: "Minecraft 基岩版 " + requested, bedrockRetry: compatibility);
            return new Dictionary<string, object> { { "started", true }, { "id", version } };
        }

        public static object BedrockLaunch()
        {
            if (Tasks.Busy) throw new InvalidOperationException("有安装任务正在进行，请等它完成后再启动");
            BedrockGame.Query(true);
            if (string.IsNullOrEmpty(BedrockGame.InstalledVersion))
                throw new InvalidOperationException("还没有安装 Minecraft 基岩版");
            uint pid = BedrockGame.Launch();
            return new Dictionary<string, object> { { "started", true }, { "pid", (long)pid } };
        }

        public static object BedrockUninstall()
        {
            if (Tasks.Busy) throw new InvalidOperationException("有安装任务正在进行，请等它完成后再卸载");
            // Capture the package's actual WindowsApps location before Windows removes it;
            // task history can then show the deleted path and open its parent volume.
            BedrockGame.Query(true);
            var uninstallPath = BedrockGame.InstalledLocation ?? "";
            Tasks.Run("bedrock-uninstall", "Minecraft 基岩版", async tick =>
            {
                tick(new InstallProgress { Phase = "正在从 Windows 卸载基岩版" });
                await Task.Run(() => BedrockGame.UninstallPackage(), Tasks.Token).ConfigureAwait(false);
                return new Dictionary<string, object> { { "id", "Minecraft 基岩版" }, { "uninstalled", true } };
            }, destination: uninstallPath, displayName: "Minecraft 基岩版");
            return new Dictionary<string, object> { { "started", true }, { "task", Tasks.Current.ToJson() } };
        }

        /// <summary>基岩版安装位置（Windows 包卷）的候选项与当前设置。</summary>
        public static object BedrockVolumes()
        {
            var volumes = BedrockGame.ListVolumes(true);
            string defaultPath = "";
            foreach (var v in volumes) if (v.IsDefault) { defaultPath = v.Path; break; }
            var drives = new List<object>();
            try
            {
                foreach (var d in DriveInfo.GetDrives())
                {
                    if (d.DriveType != DriveType.Fixed || !d.IsReady) continue;
                    var root = d.RootDirectory.FullName;
                    // 已有包卷的盘用真实的包卷路径（系统盘是 C:\Program Files\WindowsApps，别的盘一般是 <盘>:\WindowsApps）
                    var existingVolume = volumes.Find(v => !v.Offline && v.Path.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                        ?? volumes.Find(v => v.Path.StartsWith(root, StringComparison.OrdinalIgnoreCase));
                    var store = existingVolume != null ? existingVolume.Path : Path.Combine(root, "WindowsApps");
                    drives.Add(new Dictionary<string, object>
                    {
                        { "letter", root.TrimEnd('\\') },
                        { "root", root },
                        { "storePath", store },
                        { "label", d.VolumeLabel ?? "" },
                        { "format", d.DriveFormat ?? "" },
                        { "freeBytes", d.TotalFreeSpace },
                        { "totalBytes", d.TotalSize },
                        { "hasVolume", existingVolume != null },
                        { "volumeProblem", existingVolume?.Problem ?? "" },
                        { "canMount", existingVolume?.Offline == true && string.Equals(store, Path.Combine(root, "WindowsApps"), StringComparison.OrdinalIgnoreCase) },
                        { "isSystem", string.Equals(root, Path.GetPathRoot(Environment.SystemDirectory) ?? "", StringComparison.OrdinalIgnoreCase) },
                    });
                }
            }
            catch (Exception ex) { try { Geode.Core.Log.Warn("枚举磁盘失败：" + ex.Message); } catch { } }
            var installDir = (Store.LoadSettings().BedrockInstallDir ?? "").Trim();
            var volumeRows = new List<object>();
            foreach (var v in volumes) volumeRows.Add(new Dictionary<string, object> { { "path", v.Path }, { "isDefault", v.IsDefault } });
            return new Dictionary<string, object>
            {
                { "ok", true },
                { "volumes", volumeRows },
                { "defaultVolume", defaultPath },
                { "drives", drives },
                { "installDir", installDir },
                { "installDirCustom", installDir.Length > 0 },
                { "installed", BedrockGame.InstalledVersion },
                { "installedLocation", BedrockGame.InstalledLocation },
                { "busy", Tasks.Busy },
            };
        }

        public static object BedrockMountVolume(Dictionary<string, object> body)
        {
            if (Tasks.Busy) throw new InvalidOperationException("请等待当前下载或安装任务完成。");
            if (!Json.Bool(Json.Pick(body, "confirmed"))) throw new InvalidOperationException("请先确认是否重新连接安装盘。");
            BedrockGame.MountOfflineVolume(Json.Str(Json.Pick(body, "storePath")));
            return BedrockVolumes();
        }

        /// <summary>设置基岩版安装位置：传 storePath（如 D:\WindowsApps）或空串恢复默认卷。没有该包卷时弹 UAC 创建。</summary>
        public static object BedrockSetInstallLocation(Dictionary<string, object> body)
        {
            if (Tasks.Busy) throw new InvalidOperationException("请等待当前下载或安装任务完成");
            var storePath = Json.Str(body != null && body.ContainsKey("storePath") ? body["storePath"] : null, "").Trim();
            if (storePath.Length > 0)
            {
                if (!Path.IsPathRooted(storePath) || storePath.Length < 3 || storePath[1] != ':') throw new InvalidOperationException("安装位置必须是完整的文件夹路径（例如 D:\\WindowsApps）");
                storePath = Path.GetFullPath(storePath).TrimEnd('\\');
                var parent = Path.GetDirectoryName(storePath) ?? "";
                if (parent.Length == 0 || !Directory.Exists(parent)) throw new InvalidOperationException("找不到安装位置所在的磁盘：" + storePath);
                try
                {
                    var di = new DriveInfo(Path.GetPathRoot(storePath) ?? "");
                    if (di.DriveType != DriveType.Fixed) throw new InvalidOperationException("只能把基岩版装到本机固定的磁盘（" + storePath + " 不是固定磁盘）");
                }
                catch (InvalidOperationException) { throw; }
                catch (Exception ex) { throw new InvalidOperationException("无法读取磁盘信息：" + ex.Message); }
                string error;
                if (!BedrockGame.EnsureVolume(storePath, out error)) throw new InvalidOperationException(error);
            }
            var s = Store.LoadSettings();
            s.BedrockInstallDir = storePath;
            Store.SaveSettings(s);

            BedrockGame.Query(true);
            var installedLocation = BedrockGame.InstalledLocation ?? "";
            var installedVolume = installedLocation.Length > 0 ? BedrockGame.InstalledVolumePath() : "";
            var targetVolume = storePath.Length > 0 ? storePath : BedrockGame.DefaultVolumePath();
            bool needsMove = installedLocation.Length > 0 && targetVolume.Length > 0 && !string.Equals(installedVolume, targetVolume, StringComparison.OrdinalIgnoreCase);
            return new Dictionary<string, object>
            {
                { "ok", true },
                { "installDir", storePath },
                { "installDirCustom", storePath.Length > 0 },
                { "targetVolume", targetVolume },
                { "installedLocation", installedLocation },
                { "installedVolume", installedVolume },
                { "needsMove", needsMove },
            };
        }

        /// <summary>把已安装的基岩版移动到当前设置的安装位置（Windows 包卷）。</summary>
        public static object BedrockMoveInstall()
        {
            if (Tasks.Busy) throw new InvalidOperationException("请等待当前下载或安装任务完成");
            BedrockGame.Query(true);
            if (string.IsNullOrEmpty(BedrockGame.InstalledVersion)) throw new InvalidOperationException("本机还没有安装 Minecraft 基岩版，不需要移动");
            if (Process.GetProcessesByName("Minecraft.Windows").Length > 0) throw new InvalidOperationException("Minecraft 正在运行，请先退出游戏再移动安装位置");
            var installDir = (Store.LoadSettings().BedrockInstallDir ?? "").Trim();
            var target = installDir.Length > 0 ? installDir : BedrockGame.DefaultVolumePath();
            if (target.Length == 0) throw new InvalidOperationException("没有可用的安装盘，请在「安装位置」重新选一个盘。");
            var volumes = BedrockGame.ListVolumes();
            var selected = volumes.Find(v => string.Equals(v.Path, target, StringComparison.OrdinalIgnoreCase));
            if (selected == null) throw new InvalidOperationException("Windows 无法使用这个安装位置，请换个盘：" + target);
            if (selected.Problem.Length > 0) throw new InvalidOperationException(selected.Problem);
            var currentVolume = BedrockGame.InstalledVolumePath();
            if (string.Equals(currentVolume, target, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("基岩版已经装在 " + target + "，不需要移动");
            Tasks.Run("bedrock-move", "Minecraft 基岩版", async tick =>
            {
                await Task.Run(() => BedrockGame.MovePackageToVolume(target, tick, Tasks.Token), Tasks.Token).ConfigureAwait(false);
                BedrockGame.ConfirmDeployment();
                return new Dictionary<string, object> { { "id", "Minecraft 基岩版" }, { "location", BedrockGame.InstalledLocation }, { "volume", target } };
            }, displayName: "Minecraft 基岩版", destination: target);
            return new Dictionary<string, object> { { "started", true }, { "task", Tasks.Current.ToJson() } };
        }

        public static object BedrockContentImport()
        {
            using (var dialog = new OpenFileDialog
            {
                Title = "导入基岩版资源或世界",
                Filter = "基岩版资源 (*.mcpack;*.mcaddon;*.mcworld;*.mctemplate)|*.mcpack;*.mcaddon;*.mcworld;*.mctemplate",
                CheckFileExists = true,
                Multiselect = false,
            })
            {
                if (dialog.ShowDialog() != DialogResult.OK)
                    return new Dictionary<string, object> { { "cancelled", true } };
                try
                {
                    BedrockContent.OpenFile(dialog.FileName);
                    return new Dictionary<string, object> { { "opened", true }, { "file", Path.GetFileName(dialog.FileName) } };
                }
                catch (Exception ex)
                {
                    throw new InvalidOperationException("无法交给 Minecraft 导入此资源：" + ex.Message, ex);
                }
            }
        }

        public static async Task<object> Detail(string id)
        {
            var s = Store.LoadSettings();
            // 先用磁盘/内存缓存构造详情；Mojang 更新日志是可选展示内容，
            // 新电脑没有缓存或网络无法访问 launchercontent 时不能阻断启动。
            var notes = _notesCache ?? Changelog.CachedNotes();
            if (_notesCache == null || (DateTime.UtcNow - _notesAt).TotalMinutes >= 10)
            {
                _ = Task.Run(async () =>
                {
                    try { await NotesAsync().ConfigureAwait(false); }
                    catch (Exception ex) { Geode.Core.Log.Warn("后台更新 Mojang 公告缓存失败：" + ex.Message); }
                });
            }
            var vr = await McVersion.ResolveAsync(string.IsNullOrEmpty(id) ? "latest-release" : id).ConfigureAwait(false);
            var data = vr.Data;
            var features = new Dictionary<string, object>();
            var libs = Json.Arr(data.ContainsKey("libraries") ? data["libraries"] : null)
                .Where(l => Rules.Check(Json.Pick(l, "rules"), Ctx, features)).ToList();
            var natives = libs.Count(l => Rules.NativeClassifier(l, Ctx) != null);
            var verId = Json.Str(data["id"]);
            var instance = Instances.Find(verId);
            var identity = new LocalVersionIdentity.Reader(s).Read(verId, vr.Raw ?? data);
            string launchMc = Java.ResolveLaunchMinecraft(vr, identity.Mc);
            int requiredJava = Java.RequiredLaunchMajor(data, launchMc);
            int maximumJava = Java.MaximumLaunchMajor(data, requiredJava, launchMc);
            string noteVersion = !string.IsNullOrEmpty(identity.Mc) ? identity.Mc
                : instance != null && LocalVersionIdentity.IsGameVersion(instance.Mc) ? instance.Mc : "";
            var noteBrief = JavaNotes.Brief(noteVersion, Changelog.Find(notes, noteVersion), true);

            // 详情页的主要数据都在本地。公告正文是可选内容，绝不能让网络慢源
            // 卡住所有版本详情；已有正文缓存可立即展示，缺失时由前端另行后台加载。
            string contentPath = Json.Str(Json.Pick(noteBrief, "contentPath"));
            var article = Changelog.CachedBody(contentPath);

            var jar = File.Exists(Store.ClientJar(s, verId)) ? new FileInfo(Store.ClientJar(s, verId)).Length : 0;
            var assetId = Json.Str(Json.Pick(data, "assetIndex", "id"));
            var indexOk = string.IsNullOrEmpty(assetId) || File.Exists(Path.Combine(Store.AssetsDir(s), "indexes", assetId + ".json"));

            bool isRunning;
            RunningGame runningGame = null;
            lock (Launcher.Running)
            {
                runningGame = Launcher.Running.Values.FirstOrDefault(r => r.Version == verId
                    && string.Equals(r.GameDir, Store.McDir, StringComparison.OrdinalIgnoreCase));
                isRunning = runningGame != null;
            }

            return new Dictionary<string, object>
            {
                { "id", verId },
                { "mc", noteVersion },
                { "loader", !string.IsNullOrEmpty(identity.Loader) ? identity.Loader : instance == null ? "unknown" : instance.Loader },
                { "loaderVersion", !string.IsNullOrEmpty(identity.LoaderVersion) ? identity.LoaderVersion
                    : instance != null && (string.IsNullOrEmpty(identity.Loader) || identity.Loader == instance.Loader) ? instance.LoaderVersion : "" },
                { "type", Json.Str(data.ContainsKey("type") ? data["type"] : null, "release") },
                { "releaseTime", Json.Str(data.ContainsKey("releaseTime") ? data["releaseTime"] : null, vr.ReleaseTime) },
                { "mainClass", Json.Str(data.ContainsKey("mainClass") ? data["mainClass"] : null) },
                { "inheritsFrom", data.ContainsKey("inheritsFrom") ? data["inheritsFrom"] : null },
                { "javaMajor", requiredJava },
                { "maximumJavaMajor", maximumJava == int.MaxValue ? 0 : maximumJava },
                { "javaComponent", Json.Pick(data, "javaVersion", "component") },
                { "libraries", new Dictionary<string, object> { { "allowed", libs.Count }, { "total", Json.Arr(data.ContainsKey("libraries") ? data["libraries"] : null).Length }, { "natives", natives } } },
                { "assetBytes", Json.Pick(data, "assetIndex", "totalSize") },
                { "clientBytes", Json.Pick(data, "downloads", "client", "size") },
                { "argsStyle", data.ContainsKey("arguments") ? "arguments" : (data.ContainsKey("minecraftArguments") ? "minecraftArguments" : "?") },
                // 与游戏列表同一口径：列表里没有的，主页也不认已安装
                { "installed", SafeInstalled(s, verId) },
                { "indie", Store.ResolveIndie(s, verId, data) },
                { "indieOverride", s.IndieOverride.ContainsKey(verId) ? (object)s.IndieOverride[verId] : null },
                { "gameRoot", Store.GameRoot(s, verId, Store.ResolveIndie(s, verId, data)) },
                { "versionDir", Store.VersionDir(s, verId) },
                { "mcDir", Store.McDir },
                { "gameDir", Store.McDir },
                { "note", noteBrief },
                { "bodyText", article?.Text },
                { "bodyLinks", article?.Links },
                { "running", isRunning ? (object)new Dictionary<string, object> { { "pid", runningGame.Pid }, { "gameDir", runningGame.GameDir } } : null },
            };
        }

        /// <summary>内存模块用的实时数据：物理内存、已用、自动值、实际分配</summary>
        private static void LogMemoryCleanup(string origin, SystemMemoryCleanup.CleanupResult cleanup)
        {
            var before = cleanup.Before?.Available == true ? cleanup.Before.AvailablePhysicalMb + " MB" : "未知";
            var after = cleanup.After?.Available == true ? cleanup.After.AvailablePhysicalMb + " MB" : "未知";
            var reduced = cleanup.StandbyReducedBytes.HasValue
                ? "；待机缓存净减少约 " + cleanup.StandbyReducedBytes.Value + " 字节" : "";
            Geode.Core.Log.Info(origin + "：" + cleanup.Status + "，" + cleanup.Message + reduced
                + "；可用物理内存 " + before + " → " + after + "；耗时 " + cleanup.DurationMs + " ms");
        }

        private static async Task<object> CleanupMemoryNow(Dictionary<string, object> body)
        {
            if (!(Json.Pick(body, "manual") is bool requested) || !requested)
                throw new InvalidOperationException("请通过设置页的内存清理按钮发起操作");
            bool deep = Json.Pick(body, "deep") is bool useDeep && useDeep;
            bool systemWide = deep && Json.Pick(body, "systemWide") is bool all && all;
            var mode = systemWide ? SystemMemoryCleanup.Mode.SystemWide
                : deep ? SystemMemoryCleanup.Mode.Protected : SystemMemoryCleanup.Mode.Standby;
            var cleanup = await SystemMemoryCleanup.RunAsync(true, mode).ConfigureAwait(false);
            LogMemoryCleanup(systemWide ? "深度清理（六项）" : deep ? "立即清理（低优先级待机缓存）" : "手动内存清理", cleanup);
            return cleanup.ToJson();
        }

        public static object MemoryInfo(Dictionary<string, object> request = null)
        {
            Mem.Refresh();
            var s = Store.LoadSettings();
            string id = Json.Str(Json.Pick(request, "id"));
            var instance = string.IsNullOrWhiteSpace(id) ? null : Instances.Find(id);
            AutoMemoryDecision recommendation = AutoMemory.ForInstance(s, instance, id);
            int assigned = instance != null && instance.MemoryMb > 0 ? instance.MemoryMb
                : !s.MemoryAuto ? s.MemoryMb : recommendation.AllocatedMb;
            return new Dictionary<string, object>
            {
                { "totalMb", Mem.TotalMb },
                { "usedMb", Mem.UsedMb },
                { "freeMb", Mem.FreeMb },
                { "autoMb", recommendation.AllocatedMb },
                { "assignedMb", assigned },
                { "minimumMb", recommendation.MinimumMb },
                { "recommendedMb", recommendation.RecommendedMb },
                { "highLoadMb", recommendation.HighLoadMb },
                { "safeHeapMb", recommendation.SafeHeapMb },
                { "enabledModCount", recommendation.EnabledModCount },
                { "loader", recommendation.Loader },
                { "packRecommendedMb", recommendation.PackRecommendedMb },
                { "canLaunch", recommendation.CanLaunch },
                { "memoryWarning", recommendation.Reason },
                { "instanceMemoryMb", instance?.MemoryMb ?? 0 },
                { "instanceId", id ?? "" },
                { "memoryMb", s.MemoryMb },
                { "memoryAuto", s.MemoryAuto },
                { "memoryOptimize", s.MemoryOptimize },
            };
        }

        /// <summary>超过 45 秒还没识别到 ready 标记，就按运行中处理</summary>
        private static string EffectiveState(RunningGame g)
        {
            if (g.State == "running") return "running";
            var ms = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - g.StartedAt;
            return ms > 45000 ? "running" : "starting";
        }

        /// <summary>只返回运行列表，给前端轻量轮询用</summary>
        public static object RunningList()
        {
            lock (Launcher.Running)
            {
                var list = Launcher.Running.Values.Select(r => (object)new Dictionary<string, object>
                {
                    { "version", r.Version }, { "pid", r.Pid }, { "startedAt", r.StartedAt },
                    { "state", EffectiveState(r) }, { "gameDir", r.GameDir },
                }).ToList();
                return new Dictionary<string, object> { { "running", list } };
            }
        }

        /// <summary>Fabric 官方元数据：某 MC 版本可用的 loader 版本</summary>
        public static object FabricLoaders(string mc)
        {
            if (string.IsNullOrEmpty(mc)) throw new InvalidOperationException("缺少 mc 参数");
            var list = FabricMeta.LoadersAsync(mc).GetAwaiter().GetResult();
            return new Dictionary<string, object>
            {
                { "mc", mc },
                { "loaders", list },
                { "count", list.Count },
            };
        }

        public static object ModSearch(Dictionary<string, string> query)
        {
            var keyword = query.ContainsKey("q") ? query["q"] : "";
            var q = query.TryGetValue("originalQuery", out var raw) && raw == "1" ? keyword : ModNames.SearchEnglish(keyword);
            var mc = query.ContainsKey("mc") ? query["mc"] : "";
            var loader = query.ContainsKey("loader") ? query["loader"] : "fabric";
            var list = Modrinth.SearchAsync(q, mc, loader).GetAwaiter().GetResult();
            foreach (var mod in list)
            {
                string title = Json.Str(mod.ContainsKey("title") ? mod["title"] : null);
                string slug = Json.Str(mod.ContainsKey("slug") ? mod["slug"] : null);
                string id = Json.Str(mod.ContainsKey("id") ? mod["id"] : null);
                var local = ModNameIndex.Resolve("mod", title, slug, id);
                string translated = string.IsNullOrEmpty(local.Name) ? ModNames.ChineseName(title) : local.Name;
                mod["titleChinese"] = translated;
                mod["titleSource"] = string.IsNullOrEmpty(translated) ? "" : "local";
            }
            return new Dictionary<string, object> { { "mods", list }, { "count", list.Count } };
        }

        public static object ModVersions(Dictionary<string, string> query)
        {
            var project = query.ContainsKey("project") ? query["project"] : "";
            var mc = query.ContainsKey("mc") ? query["mc"] : "";
            var loader = query.ContainsKey("loader") ? query["loader"] : "fabric";
            if (string.IsNullOrEmpty(project)) throw new InvalidOperationException("缺少 project 参数");
            var list = Modrinth.VersionsAsync(project, mc, loader).GetAwaiter().GetResult();
            return new Dictionary<string, object>
            {
                { "project", project }, { "mc", mc }, { "loader", loader },
                { "versions", list }, { "count", list.Count },
                { "compatible", list.Count > 0 },
            };
        }

        // ===== Modrinth 资源中心 =====
        private static Dictionary<string, object> ResourceHitJson(Geode.Core.ModrinthHit hit)
        {
            var local = ModNameIndex.Resolve(hit.ProjectType, hit.Title, hit.Slug, hit.Id);
            string chineseName = !string.IsNullOrEmpty(local.Name) ? local.Name : hit.TitleChinese;
            string titleSource = !string.IsNullOrEmpty(local.Name) || !string.IsNullOrEmpty(hit.TitleChinese) ? "local" : "";
            if (string.IsNullOrEmpty(chineseName)) chineseName = ModNames.ChineseName(hit.Title, hit.Slug);
            if (!string.IsNullOrEmpty(chineseName)) titleSource = "local";
            string projectUrl = hit.Source == "CurseForge" && !string.IsNullOrEmpty(hit.ProjectUrl)
                ? hit.ProjectUrl : ModNames.ModrinthUrl(hit.ProjectType, hit.Slug, hit.Id);
            return ResourceLocalization.Apply(new Dictionary<string, object>
            {
                { "id", hit.Id },
                { "referenceOnly", hit.ReferenceOnly },
                { "slug", hit.Slug },
                { "title", hit.Title },
                { "titleChinese", chineseName },
                { "titleSource", titleSource },
                { "projectUrl", projectUrl },
                { "source", hit.Source },
                { "description", hit.Description },
                { "author", hit.Author },
                { "iconUrl", hit.IconUrl },
                { "projectType", hit.ProjectType },
                { "downloads", hit.HasCombinedDownloads ? hit.CombinedDownloads : hit.Downloads },
                { "downloadsCombined", hit.HasCombinedDownloads },
                { "alternateId", hit.AlternateId }, { "alternateSource", hit.AlternateSource }, { "alternateProjectUrl", hit.AlternateProjectUrl },
                { "gameVersions", hit.GameVersions.ToArray() },
                { "categories", hit.Categories.ToArray() },
            });
        }

        private static Dictionary<string, object> ResourceVersionJson(Geode.Core.ModrinthVersion v)
        {
            var files = new List<object>();
            foreach (Geode.Core.ModrinthFile f in v.Files)
                files.Add(new Dictionary<string, object>
                {
                    { "url", f.Url }, { "filename", f.Filename },
                    { "sha1", f.Sha1 }, { "primary", f.Primary }, { "size", f.Size },
                });
            var deps = new List<object>();
            foreach (Geode.Core.ModrinthDependency d in v.Dependencies)
                deps.Add(new Dictionary<string, object>
                {
                    { "projectId", d.ProjectId }, { "versionId", d.VersionId }, { "type", d.Type },
                });
            return new Dictionary<string, object>
            {
                { "id", v.Id }, { "projectId", v.ProjectId }, { "name", v.Name }, { "versionNumber", v.VersionNumber },
                { "versionType", v.VersionType }, { "gameVersions", v.GameVersions.ToArray() },
                { "datePublished", v.DatePublished }, { "loaders", v.Loaders.ToArray() }, { "files", files.ToArray() },
                { "dependencies", deps.ToArray() },
            };
        }

        private static string ResourceIdentity(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return "";
            return new string(value.Normalize(System.Text.NormalizationForm.FormKC).ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());
        }

        private static string ResourceFilterCacheKey(params string[] values)
        {
            return "filters|" + string.Concat(values.Select(value =>
            {
                value = value ?? "";
                return value.Length + ":" + value;
            }));
        }

        private static bool ResourceMatchesQuery(Geode.Core.ModrinthHit hit, string query)
        {
            string needle = ResourceIdentity(query);
            if (needle.Length == 0 || hit == null) return true;
            string chineseName = ModNames.ChineseName(hit.Title, hit.Slug);
            var names = new[] { hit.Title, hit.Slug, hit.Author, chineseName };
            if (names.Any(value => ResourceIdentity(value).Contains(needle))) return true;
            // Match words independently so "better end" also finds names with
            // separators or intervening words; accept prefixes of the last word.
            var words = System.Text.RegularExpressions.Regex.Matches(query ?? "", @"[\p{L}\p{N}]+")
                .Cast<System.Text.RegularExpressions.Match>().Select(m => m.Value.ToLowerInvariant()).ToArray();
            if (words.Length < 2 || words.Any(w => w.Length < 2)) return false;
            return names.Where(value => !string.IsNullOrEmpty(value)).Any(value =>
            {
                var tokens = System.Text.RegularExpressions.Regex.Matches(value.ToLowerInvariant(), @"[\p{L}\p{N}]+")
                    .Cast<System.Text.RegularExpressions.Match>().Select(m => m.Value).ToArray();
                return words.All(word => tokens.Any(token => token.StartsWith(word, StringComparison.Ordinal)));
            });
        }

        internal static bool SameResourceProject(Geode.Core.ModrinthHit a, Geode.Core.ModrinthHit b)
        {
            if (a == null || b == null || !string.Equals(a.ProjectType, b.ProjectType, StringComparison.OrdinalIgnoreCase)) return false;
            string aSlug = ResourceIdentity(a.Slug), bSlug = ResourceIdentity(b.Slug);
            if (aSlug.Length > 0 && bSlug.Length > 0 && aSlug == bSlug) return true;
            if (!string.Equals(a.Source, b.Source, StringComparison.OrdinalIgnoreCase)
                && ResourceAliasIndex.AreCrossPlatformSlugsMapped(a.Slug, b.Slug)) return true;
            string aTitle = ResourceIdentity(a.Title), bTitle = ResourceIdentity(b.Title);
            if (aTitle.Length == 0 || aTitle != bTitle) return false;
            string aAuthor = ResourceIdentity(a.Author), bAuthor = ResourceIdentity(b.Author);
            return aAuthor.Length == 0 || bAuthor.Length == 0 || aAuthor == bAuthor;
        }

        internal static Geode.Core.ModrinthHit MatchCurseForgeProvider(Geode.Core.ModrinthHit modrinth,
            IEnumerable<Geode.Core.ModrinthHit> candidates)
        {
            if (modrinth == null || candidates == null) return null;
            var curseForge = candidates.Where(hit => hit != null
                && string.Equals(hit.Source, "CurseForge", StringComparison.OrdinalIgnoreCase)
                && string.Equals(hit.ProjectType, "mod", StringComparison.OrdinalIgnoreCase)).ToList();
            var exactSlug = curseForge.Where(hit => !string.IsNullOrWhiteSpace(modrinth.Slug)
                && string.Equals(ResourceIdentity(hit.Slug), ResourceIdentity(modrinth.Slug), StringComparison.Ordinal)).ToList();
            if (exactSlug.Count == 1) return exactSlug[0];

            var confirmed = curseForge.Where(hit => SameResourceProject(modrinth, hit)).ToList();
            if (confirmed.Count == 1) return confirmed[0];
            if (confirmed.Count > 1) return null;

            // Some projects use different provider accounts/slugs. Accept an exact,
            // unique title match from CurseForge's title query, but never guess when
            // multiple projects share that title.
            string title = ResourceIdentity(modrinth.Title);
            if (title.Length == 0) return null;
            var uniqueTitle = curseForge.Where(hit => ResourceIdentity(hit.Title) == title).ToList();
            return uniqueTitle.Count == 1 ? uniqueTitle[0] : null;
        }

        internal static Geode.Core.ModrinthHit ResolveCurseForgeProvider(string id, string title, string slug, string author,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            if (string.IsNullOrWhiteSpace(title) && string.IsNullOrWhiteSpace(slug)) return null;
            var modrinth = new Geode.Core.ModrinthHit
            {
                Id = id ?? "", Title = title ?? "", Slug = slug ?? "", Author = author ?? "",
                Source = "Modrinth", ProjectType = "mod",
            };
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(7));
                try
                {
                    string mappedSlug = ResourceAliasIndex.CurseForgeSlugForModrinth(slug);
                    if (!string.IsNullOrEmpty(mappedSlug) && !string.Equals(mappedSlug, slug, StringComparison.OrdinalIgnoreCase))
                    {
                        var mapped = CurseForgeSearch.Search("", "mod", "", "", 10, 0, "downloads", "", mappedSlug, timeout.Token);
                        var match = mapped.Hits.Where(hit => string.Equals(hit.Slug, mappedSlug, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
                        if (match.Length == 1) return match[0];
                    }
                    if (!string.IsNullOrWhiteSpace(slug))
                    {
                        var exact = CurseForgeSearch.Search("", "mod", "", "", 10, 0,
                            "downloads", "", slug, timeout.Token);
                        var match = MatchCurseForgeProvider(modrinth, exact.Hits);
                        if (match != null) return match;
                    }
                    if (!string.IsNullOrWhiteSpace(title))
                    {
                        var byTitle = CurseForgeSearch.Search(title, "mod", "", "", 50, 0,
                            "relevance", "", "", timeout.Token);
                        return MatchCurseForgeProvider(modrinth, byTitle.Hits);
                    }
                }
                catch (OperationCanceledException) { Geode.Core.Log.Warn("查询模组的 CurseForge 对应项目超时，回退 Modrinth：" + title); }
                catch (Exception ex) { Geode.Core.Log.Warn("查询模组的 CurseForge 对应项目失败，回退 Modrinth：「" + ex.Message + "」"); }
            }
            return null;
        }

        internal static void MergeResourceProviders(Geode.Core.ModrinthHit primary, Geode.Core.ModrinthHit curseForge)
        {
            primary.HasCombinedDownloads = true;
            primary.CombinedDownloads = primary.Downloads + curseForge.Downloads;
            // Preserve both verified catalog identities, with CurseForge as the default for mods.
            string modrinthId = primary.Id;
            string modrinthUrl = ModNames.ModrinthUrl(primary.ProjectType, primary.Slug, primary.Id);
            if (primary.ProjectType == "mod")
            {
                primary.Id = curseForge.Id; primary.Source = "CurseForge"; primary.ProjectUrl = curseForge.ProjectUrl;
                primary.AlternateId = modrinthId; primary.AlternateSource = "Modrinth"; primary.AlternateProjectUrl = modrinthUrl;
            }
            else
            {
                primary.AlternateId = curseForge.Id; primary.AlternateSource = "CurseForge";
                primary.AlternateProjectUrl = curseForge.ProjectUrl;
            }
        }

        private static object ModrinthResourceBrowse(string type, string sort, int page, int limit)
        {
            string key = "home|" + type + "|" + sort + "|" + page + "|" + limit;
            if (ResourceSearchCache.TryGetValue(key, out var cached)
                && DateTime.UtcNow - cached.Item1 < TimeSpan.FromMinutes(5)) return cached.Item2;

            int offset = (int)Math.Min(int.MaxValue, ((long)page - 1) * limit);
            var response = Geode.Core.Modrinth.Search("", type, "", "", limit, offset, sort, timeoutMs: 3500);
            foreach (var hit in response.Hits) hit.ProjectType = type;
            var hits = response.Hits.Select(ResourceHitJson).ToArray();
            long total = Math.Max(0, response.TotalHits);
            int pages = (int)Math.Min(int.MaxValue, Math.Ceiling((double)total / limit));
            var result = new Dictionary<string, object>
            {
                { "hits", hits }, { "count", hits.Length }, { "offset", offset },
                { "rangeStart", hits.Length == 0 ? 0L : (long)offset + 1 },
                { "rangeEnd", hits.Length == 0 ? 0L : (long)offset + hits.Length },
                { "page", page }, { "pageSize", limit }, { "totalHits", total }, { "totalPages", pages },
                { "hasMore", page < pages }, { "source", "Modrinth" },
            };
            if (ResourceSearchCache.Count > 120) ResourceSearchCache.Clear();
            ResourceSearchCache[key] = Tuple.Create(DateTime.UtcNow, (object)result);
            return result;
        }

        private sealed class ResourceSearchFlight
        {
            internal readonly TaskCompletionSource<object> Preview =
                new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
            internal Task<object> Full;
        }

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Lazy<ResourceSearchFlight>> ResourceSearchFlights =
            new System.Collections.Concurrent.ConcurrentDictionary<string, Lazy<ResourceSearchFlight>>(StringComparer.Ordinal);

        public static object ResourceSearch(Dictionary<string, string> query)
            => ResourceSearchAsync(query).GetAwaiter().GetResult();

        private static async Task<object> ResourceSearchAsync(Dictionary<string, string> query)
        {
            if (!query.TryGetValue("q", out var keyword) || string.IsNullOrWhiteSpace(keyword))
                return await Task.Run(() => BuildResourceSearchAsync(query, null)).ConfigureAwait(false);

            string[] fields = { "type", "q", "mc", "loader", "modCategory", "sort", "page", "limit", "originalQuery" };
            string key = string.Concat(fields.Select(field =>
            {
                string value = query.TryGetValue(field, out var param) ? param : "";
                return value.Length + ":" + value;
            })) + "|" + query.ContainsKey("snapshots");
            if (ResourceSearchCache.TryGetValue(key, out var cached) && DateTime.UtcNow - cached.Item1 < TimeSpan.FromMinutes(5))
                return cached.Item2;
            // Both frontend reads subscribe to one search; neither restarts either provider.
            var flight = ResourceSearchFlights.GetOrAdd(key, _ => new Lazy<ResourceSearchFlight>(() =>
            {
                var request = new ResourceSearchFlight();
                request.Full = Task.Run(async () =>
                {
                    try
                    {
                        var result = await BuildResourceSearchAsync(query, request.Preview).ConfigureAwait(false);
                        if (string.IsNullOrEmpty(Json.Str(result, "modrinthError"))
                            && string.IsNullOrEmpty(Json.Str(result, "curseForgeError")))
                        {
                            if (ResourceSearchCache.Count > 120) ResourceSearchCache.Clear();
                            ResourceSearchCache[key] = Tuple.Create(DateTime.UtcNow, (object)result);
                        }
                        return (object)result;
                    }
                    finally { ResourceSearchFlights.TryRemove(key, out var ignored); }
                });
                return request;
            })).Value;
            bool preview = query.TryGetValue("primary", out var stage) && stage == "1";
            if (preview && !flight.Full.IsCompleted)
                return await (await Task.WhenAny(flight.Full, flight.Preview.Task).ConfigureAwait(false)).ConfigureAwait(false);
            return await flight.Full.ConfigureAwait(false);
        }

        private static async Task<Dictionary<string, object>> BuildResourceSearchAsync(Dictionary<string, string> query, TaskCompletionSource<object> preview)
        {
            string type = query.ContainsKey("type") ? query["type"] : "mod";
            if (type == "all") type = "";
            string qOriginal = (query.ContainsKey("q") ? query["q"] ?? "" : "").Trim().Normalize(System.Text.NormalizationForm.FormKC);
            bool chineseQuery = Geode.Core.Translate.HasChinese(qOriginal);
            var alias = ResourceAliasIndex.Find(type, qOriginal);
            ModNameIndex.SearchCandidate[] expandedNames = new ModNameIndex.SearchCandidate[0];
            bool pokemon = type == "mod" && (qOriginal == "宝可梦" || qOriginal == "寶可夢" || qOriginal == "神奇宝贝");
            var wiki = new McmodLinks.ModEntry[0];
            if ((type == "mod" || type == "") && chineseQuery && qOriginal.Length >= 2 && qOriginal.Length <= 64 && alias == null)
                wiki = await McmodLinks.SearchChinese(qOriginal).ConfigureAwait(false);
            var exactWiki = wiki.Where(row => row.Chinese == qOriginal).ToArray();
            if (exactWiki.Length == 1)
                alias = new ResourceAliasIndex.Entry("mod", qOriginal, exactWiki[0].English, "");
            else if (alias == null) alias = ResourceAliasIndex.FindForSearch(type, qOriginal);
            if (alias == null && chineseQuery) expandedNames = ModNameIndex.Search(type, qOriginal);
            string canonicalSlug = alias?.ExactCurseForge == true ? alias.CurseForge : "";
            string expandedQuery = string.Join(" ", expandedNames.Take(3).Select(row => row.Item.Keyword).Where(value => !string.IsNullOrWhiteSpace(value)));
            // Keep exact project aliases, but do not submit English-mode queries to translation services.
            bool originalQuery = query.TryGetValue("originalQuery", out var rawQuery) && rawQuery == "1";
            string q = pokemon ? "Cobblemon" : alias?.Keyword ?? (expandedQuery.Length > 0 ? expandedQuery
                : originalQuery ? qOriginal : ModNames.SearchEnglish(qOriginal, type));
            // Catalog queries must not depend on the casing typed into the UI.
            if (!Geode.Core.Translate.HasChinese(q)) q = (q ?? "").ToLowerInvariant();
            string mc = query.ContainsKey("mc") ? query["mc"] : "";
            string loader = query.ContainsKey("loader") ? query["loader"] : "";
            string modCategory = query.ContainsKey("modCategory") ? query["modCategory"] : "";
            modCategory = string.Join(",", ResourceModCategory.Values(modCategory).Where(ResourceModCategory.IsKnown));
            int limit = 48;
            int page = 1;
            int.TryParse(query.ContainsKey("limit") ? query["limit"] : "24", out limit);
            int.TryParse(query.ContainsKey("page") ? query["page"] : "1", out page);
            limit = Math.Max(1, Math.Min(48, limit));
            page = Math.Max(1, page);
            var officialReference = alias?.OfficialReference(page, mc, loader, modCategory);
            int sourceLimit = Math.Max(1, (limit + 1) / 2);
            int sourceOffset = (int)Math.Min(int.MaxValue, ((long)page - 1) * sourceLimit);
            string index = query.ContainsKey("sort") ? query["sort"] : "downloads";
            if (index != "relevance" && index != "downloads" && index != "follows" && index != "newest" && index != "updated")
                index = "downloads";
            // 无筛选浏览用同一目录分页，不阻塞等待 CurseForge 镜像。
            // 有关键词或筛选时仍联合搜索两个来源；主目录不可用时也保留回退。
            if ((type == "mod" || type == "modpack" || type == "resourcepack" || type == "shader" || type == "datapack")
                && string.IsNullOrWhiteSpace(qOriginal)
                && string.IsNullOrEmpty(mc) && string.IsNullOrEmpty(loader) && string.IsNullOrEmpty(modCategory))
            {
                try { return Json.Obj(ModrinthResourceBrowse(type, index, page, limit)); }
                catch (Exception ex) { Geode.Core.Log.Warn("读取资源分类失败，回退联合搜索：" + ex.Message); }
            }
            // 同一组筛选条件 5 分钟内直接命中缓存：切页/切筛选回来不再等两个远端源。
            string searchCacheKey = ResourceFilterCacheKey(qOriginal, type, mc, loader, modCategory,
                index, page.ToString(), limit.ToString(), query.ContainsKey("snapshots").ToString(), originalQuery.ToString());
            Tuple<DateTime, object> cachedSearch;
            if (preview == null && ResourceSearchCache.TryGetValue(searchCacheKey, out cachedSearch)
                && DateTime.UtcNow - cachedSearch.Item1 < TimeSpan.FromMinutes(5))
                return Json.Obj(cachedSearch.Item2);
            string searchHint = "", externalUrl = "";
            bool showReferences = type == "mod" && page == 1 && string.IsNullOrEmpty(mc)
                && string.IsNullOrEmpty(loader) && string.IsNullOrEmpty(modCategory);
            string modrinthError = "";
            string curseForgeError = "";
            bool IsCanonical(Geode.Core.ModrinthHit hit) => hit.Source == "CurseForge"
                && canonicalSlug.Length > 0 && string.Equals(hit.Slug, canonicalSlug, StringComparison.OrdinalIgnoreCase);
            bool MatchesAlias(Geode.Core.ModrinthHit hit) => alias != null && alias.MatchesProject(hit.Source, hit.Slug, hit.Title);
            bool MatchesExpanded(Geode.Core.ModrinthHit hit) => expandedNames.Any(candidate =>
                ResourceMatchesQuery(hit, candidate.Item.Keyword)
                || candidate.Item.Aliases.Any(keyword => ResourceMatchesQuery(hit, keyword))
                || (!string.IsNullOrEmpty(candidate.Item.English) && ResourceIdentity(hit.Title).Contains(ResourceIdentity(candidate.Item.English)))
                || (!string.IsNullOrEmpty(candidate.Item.ModrinthSlug) && ResourceIdentity(hit.Slug).Contains(ResourceIdentity(candidate.Item.ModrinthSlug))));
            bool Matches(Geode.Core.ModrinthHit hit) => IsCanonical(hit) || MatchesAlias(hit) || ResourceMatchesQuery(hit, q)
                || (pokemon && ResourceMatchesQuery(hit, "pixelmon"))
                || (expandedNames.Length > 0 && (MatchesExpanded(hit)
                    || expandedNames.Any(candidate => candidate.Item.ChineseNames.Any(name => ResourceMatchesQuery(hit, name)))
                    || ResourceMatchesQuery(hit, qOriginal)))
                || (alias == null && (ResourceAliasIndex.IsCloseTitle(q, hit.Title) || ResourceAliasIndex.IsCloseTitle(q, hit.Slug)
                    || (chineseQuery && ResourceMatchesQuery(hit, qOriginal))));
            void LabelKnownProject(IEnumerable<Geode.Core.ModrinthHit> hits)
            {
                foreach (var hit in hits.Where(MatchesAlias)) hit.TitleChinese = alias.Chinese;
            }
            void PublishPreview(IEnumerable<Geode.Core.ModrinthHit> hits)
            {
                if (preview == null || preview.Task.IsCompleted || page != 1) return;
                // For an exact alias never put ports ahead of the known original.
                var visible = hits.Where(hit => Matches(hit) && (canonicalSlug.Length == 0 || IsCanonical(hit)))
                    .Select(hit =>
                    {
                        var copy = hit.CloneForSearch();
                        if (!string.IsNullOrEmpty(type)) copy.ProjectType = type;
                        return ResourceHitJson(copy);
                    }).ToArray();
                if (visible.Length > 0)
                    preview.TrySetResult(new Dictionary<string, object> { { "preview", true }, { "hits", visible }, { "page", page } });
            }
            if (officialReference != null) PublishPreview(new[] { officialReference });
            // Both catalogs are remote requests. Query them concurrently so a normal
            // search waits for the slower provider once, rather than adding both delays.
            Task<Geode.Core.ModrinthSearchResult> modrinthTask = Task.Run(() =>
            {
                Geode.Core.ModrinthSearchResult result;
                try
                {
                    result = Geode.Core.Modrinth.Search(q, type, mc, loader, sourceLimit, sourceOffset, index, modCategory, 4500);
                    LabelKnownProject(result.Hits);
                }
                catch (Exception ex)
                {
                    modrinthError = ex.Message;
                    Geode.Core.Log.Warn("Modrinth 资源搜索失败：" + ex.Message);
                    result = new Geode.Core.ModrinthSearchResult();
                }
                PublishPreview(result.Hits);
                return result;
            });
            Task<CurseForgeSearchResult> curseForgeTask = Task.Run(() =>
            {
                try
                {
                    using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8)))
                    {
                        var result = officialReference != null
                            ? CurseForgeSearch.SearchExactProject(officialReference.Id, canonicalSlug, officialReference.ProjectType, timeout.Token)
                            : CurseForgeSearch.Search(pokemon ? "pixelmon" : q, type, mc, loader, sourceLimit, sourceOffset, index, modCategory, canonicalSlug, timeout.Token);
                        LabelKnownProject(result.Hits);
                        PublishPreview(result.Hits);
                        return result;
                    }
                }
                catch (Exception ex)
                {
                    curseForgeError = ex.Message;
                    Geode.Core.Log.Warn("CurseForge 资源搜索失败：" + ex.Message);
                    return new CurseForgeSearchResult();
                }
            });
            await Task.WhenAll(modrinthTask, curseForgeTask).ConfigureAwait(false);
            var modrinth = modrinthTask.Result;
            CurseForgeSearchResult curseForge = curseForgeTask.Result;
            bool usingOfficialReference = officialReference != null && !curseForge.Hits.Any(IsCanonical);
            if (usingOfficialReference)
            {
                curseForge.Hits.Insert(0, officialReference);
                curseForge.TotalHits = Math.Max(1, curseForge.TotalHits);
                if (string.IsNullOrEmpty(curseForgeError)) curseForgeError = "未返回已核验的官方项目";
            }
            if (!string.IsNullOrWhiteSpace(q))
            {
                int mrBefore = modrinth.Hits.Count, cfBefore = curseForge.Hits.Count;
                modrinth.Hits = modrinth.Hits.Where(Matches).ToList();
                curseForge.Hits = curseForge.Hits.Where(Matches).ToList();
                // Some public CurseForge mirrors ignore searchFilter and return popular
                // projects. For translated Chinese searches, report the filtered page so
                // unrelated English projects never masquerade as translation matches.
                if (chineseQuery)
                {
                    if (mrBefore != modrinth.Hits.Count) modrinth.TotalHits = sourceOffset + modrinth.Hits.Count;
                    if (cfBefore != curseForge.Hits.Count) curseForge.TotalHits = sourceOffset + curseForge.Hits.Count;
                }
            }
            // Merge only projects present in the two search pages. Resolving every
            // unmatched Modrinth slug via a separate CurseForge request made a single
            // search wait for extra requests. Fetch project details only after the user
            // opens one.
            var matchedCurseForge = new HashSet<Geode.Core.ModrinthHit>();
            foreach (Geode.Core.ModrinthHit mrHit in modrinth.Hits)
            {
                Geode.Core.ModrinthHit cfHit = curseForge.Hits.FirstOrDefault(candidate => !matchedCurseForge.Contains(candidate)
                    && !IsCanonical(candidate)
                    && SameResourceProject(mrHit, candidate));
                if (cfHit == null) continue;
                MergeResourceProviders(mrHit, cfHit);
                if (mrHit.Source == "CurseForge" && MatchesAlias(cfHit))
                {
                    mrHit.Slug = cfHit.Slug;
                    mrHit.TitleChinese = cfHit.TitleChinese;
                }
                matchedCurseForge.Add(cfHit);
            }
            List<Geode.Core.ModrinthHit> remainingCurseForge = curseForge.Hits.Where(hit => !matchedCurseForge.Contains(hit)).ToList();
            var combined = new List<Geode.Core.ModrinthHit>(limit);
            if (index == "downloads")
            {
                combined.AddRange(modrinth.Hits);
                combined.AddRange(remainingCurseForge);
            }
            else
            {
                int mrIndex = 0, cfIndex = 0;
                while (mrIndex < modrinth.Hits.Count || cfIndex < remainingCurseForge.Count)
                {
                    if (mrIndex < modrinth.Hits.Count) combined.Add(modrinth.Hits[mrIndex++]);
                    if (cfIndex < remainingCurseForge.Count) combined.Add(remainingCurseForge[cfIndex++]);
                }
            }
            if (index == "downloads")
            {
                combined = combined.OrderByDescending(hit => hit.HasCombinedDownloads ? hit.CombinedDownloads : hit.Downloads)
                    .ToList();
            }
            if (alias != null) combined = combined.OrderByDescending(hit => IsCanonical(hit) ? 2 : MatchesAlias(hit) ? 1 : 0).ToList();
            else if (expandedNames.Length > 0)
            {
                double ChineseScore(Geode.Core.ModrinthHit hit)
                {
                    string translated = ModNameIndex.Resolve(hit.ProjectType, hit.Title, hit.Slug, hit.Id).Name;
                    if (string.IsNullOrEmpty(translated)) translated = hit.TitleChinese;
                    string queryKey = ResourceIdentity(qOriginal);
                    string nameKey = ResourceIdentity(translated);
                    string descriptionKey = ResourceIdentity(hit.Description);
                    double titleScore = queryKey.Length > 0 && nameKey.Length > 0
                        ? (nameKey == queryKey ? 120 : nameKey.Contains(queryKey) || queryKey.Contains(nameKey) ? 75 : 0) : 0;
                    double descriptionScore = descriptionKey.Contains(queryKey) ? 20 : 0;
                    long downloads = hit.HasCombinedDownloads ? hit.CombinedDownloads : hit.Downloads;
                    double activityScore = Math.Log10(Math.Max(1, downloads));
                    return titleScore + descriptionScore * 0.05 + activityScore * 0.05;
                }
                combined = combined.OrderByDescending(ChineseScore).ToList();
            }
            if (pokemon)
            {
                void Promote(string source, string id, string title, string chinese, string url)
                {
                    var hit = combined.FirstOrDefault(h => (h.Source == source && h.Id == id)
                        || (h.AlternateSource == source && h.AlternateId == id));
                    if (hit == null)
                    {
                        if (!showReferences) return;
                        hit = new Geode.Core.ModrinthHit { Source = source, Id = id, Title = title,
                            Slug = title.ToLowerInvariant(), ProjectUrl = url, ReferenceOnly = true };
                        if (source == "CurseForge") curseForge.TotalHits++; else modrinth.TotalHits++;
                    }
                    hit.TitleChinese = chinese;
                    combined.Remove(hit);
                    combined.Insert(0, hit);
                }
                Promote("CurseForge", "389487", "Pixelmon", "宝可梦", "https://www.curseforge.com/minecraft/mc-mods/pixelmon");
                Promote("Modrinth", "MdwFAVRL", "Cobblemon", "方块宝可梦", "https://modrinth.com/mod/cobblemon");
            }
            combined = combined.Take(limit).ToList();
            var wikiCards = wiki.Where(row => showReferences && !combined.Any(hit =>
                ResourceIdentity(hit.Title) == ResourceIdentity(row.English) || ResourceIdentity(hit.Slug) == ResourceIdentity(row.English)))
                .Take(Math.Max(0, limit - combined.Count))
                .Select(row => new { name = row.Chinese, title = row.English, summary = row.Summary, url = row.Url }).ToArray();
            var list = new List<object>();
            // Modrinth 把数据包登记成 project_type=mod（只靠 categories 里的 datapack 标签区分），
            // 直接沿用会让数据包以「模组」身份进入购物车、并装进 mods 目录。
            // 当前是按具体分类浏览时，分类就是权威答案，统一纠正命中的项目类型。
            if (!string.IsNullOrEmpty(type))
                foreach (Geode.Core.ModrinthHit hit in combined) hit.ProjectType = type;
            foreach (Geode.Core.ModrinthHit hit in combined) list.Add(ResourceHitJson(hit));
            long mrTotal = modrinth.TotalHits > 0 ? modrinth.TotalHits : (modrinth.Hits.Count > 0 ? sourceOffset + modrinth.Hits.Count : 0);
            long cfTotal = curseForge.TotalHits > 0 ? curseForge.TotalHits : (curseForge.Hits.Count > 0 ? sourceOffset + curseForge.Hits.Count : 0);
            long totalHits = mrTotal + cfTotal + wikiCards.Length;
            int totalPages = totalHits > 0 ? (int)Math.Max(Math.Ceiling((double)mrTotal / sourceLimit), Math.Ceiling((double)cfTotal / sourceLimit)) : 0;
            long rangeStart = Math.Min(mrTotal, sourceOffset) + Math.Min(cfTotal, sourceOffset) + 1;
            long rangeEnd = rangeStart + combined.Count + wikiCards.Length - 1;
            // 不再默认提示「已联合搜索、无需填写 API Key」——每个分类都不需要这条说明。
            // 只在某个通道真的不可用时给一句必要的说明。
            if (!string.IsNullOrWhiteSpace(modrinthError))
                searchHint = "Modrinth 暂时不可用，仍可查看 CurseForge 结果或网页搜索。";
            if (!usingOfficialReference && !string.IsNullOrWhiteSpace(curseForgeError))
            {
                searchHint = (string.IsNullOrWhiteSpace(searchHint) ? "" : searchHint + " ")
                    + (canonicalSlug.Length > 0 ? "暂时无法读取官方项目。" : "CurseForge 搜索暂时不可用。");
                if (canonicalSlug.Length > 0) externalUrl = CurseForgeSearch.ProjectUrl(canonicalSlug);
            }
            var searchResult = new Dictionary<string, object>
            {
                { "hits", list.ToArray() }, { "count", list.Count + wikiCards.Length },
                { "offset", rangeStart - 1 }, { "rangeStart", rangeEnd >= rangeStart ? rangeStart : 0 }, { "rangeEnd", rangeEnd >= rangeStart ? rangeEnd : 0 },
                { "page", page }, { "pageSize", limit },
                { "totalHits", totalHits }, { "totalPages", totalPages },
                { "hasMore", page < totalPages },
                { "source", "Modrinth + CurseForge" }, { "queryOriginal", qOriginal }, { "queryEnglish", q },
                { "searchHint", searchHint }, { "externalProjectUrl", externalUrl },
                { "wikiCards", wikiCards },
                { "curseForgeError", curseForgeError }, { "modrinthError", modrinthError },
            };
            // 搜索结果缓存：同样的筛选条件 5 分钟内直接命中，切页/切筛选回来不再等两个远端源。
            if (preview == null && string.IsNullOrEmpty(modrinthError) && string.IsNullOrEmpty(curseForgeError))
            {
                if (ResourceSearchCache.Count > 120) ResourceSearchCache.Clear();
                ResourceSearchCache[searchCacheKey] = Tuple.Create(DateTime.UtcNow, (object)searchResult);
            }
            return searchResult;
        }

        // 资源搜索是纯查询：同一组条件短时间内结果不变，做进程内记忆化避免重复打远端。
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Tuple<DateTime, object>> ResourceSearchCache =
            new System.Collections.Concurrent.ConcurrentDictionary<string, Tuple<DateTime, object>>(StringComparer.Ordinal);

        // Expired entries otherwise stay rooted until the cache fills up.
        private static readonly System.Threading.Timer ResourceExpiryTimer = new System.Threading.Timer(_ =>
        {
            var now = DateTime.UtcNow;
            RemoveExpiredResources(ResourceSearchCache, now.AddMinutes(-5));
            RemoveExpiredResources(ResourceDependencyCache, now.AddMinutes(-10));
        }, null, 60000, 60000);

        private static void RemoveExpiredResources(
            System.Collections.Concurrent.ConcurrentDictionary<string, Tuple<DateTime, object>> cache, DateTime cutoff)
        {
            // Compare key AND value so a concurrent refresh survives the sweep.
            var entries = (ICollection<KeyValuePair<string, Tuple<DateTime, object>>>)cache;
            foreach (var entry in cache)
                if (entry.Value.Item1 < cutoff) entries.Remove(entry);
        }

        public static object ResourceProject(Dictionary<string, string> query)
        {
            string id = query.ContainsKey("id") ? query["id"] : "";
            if (string.IsNullOrEmpty(id)) throw new InvalidOperationException("缺少资源项目 ID");
            string source = query.ContainsKey("source") ? query["source"] : "Modrinth";
            string requestedType = query.ContainsKey("type") ? query["type"] : "mod";
            bool exactProject = query.TryGetValue("exact", out var exact) && exact == "1";
            if (string.Equals(source, "CurseForge", StringComparison.OrdinalIgnoreCase))
            {
                var result = Json.Obj(ResourceCurseForgeProject(id, requestedType));
                if (exactProject) return result;
                var detail = Json.Obj(Json.Pick(result, "project"));
                // Direct CurseForge hits may not have been paired during search.
                // Only attach a same-slug, same-title Modrinth project, not a fuzzy match.
                string slug = Json.Str(Json.Pick(detail, "slug"), "");
                if (Json.Str(Json.Pick(detail, "projectType"), "") == "mod" && !string.IsNullOrWhiteSpace(slug))
                {
                    try
                    {
                        string mapped = ResourceAliasIndex.ModrinthSlugForCurseForge(slug);
                        var alternate = Geode.Core.Modrinth.Project(string.IsNullOrEmpty(mapped) ? slug : mapped);
                        if (alternate != null && alternate.ProjectType == "mod" && !string.IsNullOrWhiteSpace(alternate.Id)
                            && (ResourceAliasIndex.AreCrossPlatformSlugsMapped(slug, alternate.Slug)
                                || (string.Equals(alternate.Slug, slug, StringComparison.OrdinalIgnoreCase)
                                    && ResourceProviderTitle(alternate.Title) == ResourceProviderTitle(Json.Str(Json.Pick(detail, "title"), "")))))
                        {
                            detail["alternateId"] = alternate.Id;
                            detail["alternateSource"] = "Modrinth";
                            ResourceLocalization.Apply(detail);
                            detail["alternateLoaders"] = alternate.Loaders.ToArray();
                            detail["alternateProjectUrl"] = ModNames.ModrinthUrl("mod", alternate.Slug, alternate.Id);
                            detail["gameVersions"] = Json.Arr(Json.Pick(detail, "gameVersions")).Select(v => Json.Str(v, ""))
                                .Concat(alternate.GameVersions).Where(v => !string.IsNullOrWhiteSpace(v)).Distinct().ToArray();
                        }
                    }
                    catch (Exception ex) { Geode.Core.Log.Warn("读取 Modrinth 对应项目失败：" + ex.Message); }
                }
                return result;
            }
            var project = Geode.Core.Modrinth.Project(id);
            if (project == null) throw new InvalidOperationException("找不到 Modrinth 项目");
            string suppliedTitle = string.IsNullOrWhiteSpace(project.Title)
                ? (query.ContainsKey("title") ? query["title"] : "") : project.Title;
            string suppliedSlug = string.IsNullOrWhiteSpace(project.Slug)
                ? (query.ContainsKey("slug") ? query["slug"] : "") : project.Slug;
            string suppliedAuthor = query.ContainsKey("author") ? query["author"] : "";
            if (!exactProject && string.Equals(project.ProjectType, "mod", StringComparison.OrdinalIgnoreCase))
            {
                Geode.Core.ModrinthHit curseForgeMatch = ResolveCurseForgeProvider(id, suppliedTitle, suppliedSlug, suppliedAuthor);
                if (curseForgeMatch != null)
                {
                    Dictionary<string, object> resolved = null;
                    try { resolved = Json.Obj(ResourceCurseForgeProject(curseForgeMatch.Id)); }
                    catch (Exception ex)
                    {
                        Geode.Core.Log.Warn("读取首选 CurseForge 项目资料失败，保留 Modrinth 版本索引：" + ex.Message);
                    }
                    Dictionary<string, object> resolvedProject = Json.Obj(Json.Pick(resolved, "project"));
                    if (resolvedProject != null)
                    {
                        resolvedProject["alternateId"] = project.Id;
                        resolvedProject["alternateSource"] = "Modrinth";
                        ResourceLocalization.Apply(resolvedProject);
                        resolvedProject["alternateLoaders"] = project.Loaders.ToArray();
                        resolvedProject["gameVersions"] = Json.Arr(Json.Pick(resolvedProject, "gameVersions")).Select(v => Json.Str(v, ""))
                            .Concat(project.GameVersions).Where(v => !string.IsNullOrWhiteSpace(v)).Distinct().ToArray();
                        resolvedProject["alternateProjectUrl"] = ModNames.ModrinthUrl(project.ProjectType, project.Slug, project.Id);
                        resolvedProject["alternateTitle"] = suppliedTitle;
                        resolvedProject["alternateSlug"] = suppliedSlug;
                        resolvedProject["alternateAuthor"] = suppliedAuthor;
                        resolvedProject["providerResolved"] = true;
                        return resolved;
                    }
                }
            }
            string originalDescription = project.Description;
            // Never wait for online translation on the project detail path.
            var localTitle = ModNameIndex.Resolve(project.ProjectType, project.Title, project.Slug, project.Id);
            string projectChinese = string.IsNullOrEmpty(localTitle.Name) ? ModNames.ChineseName(project.Title, project.Slug) : localTitle.Name;
            return new Dictionary<string, object>
            {
                { "project", ResourceLocalization.Apply(new Dictionary<string, object>
                    {
                        { "id", project.Id }, { "slug", project.Slug }, { "title", project.Title },
                        { "titleChinese", projectChinese },
                        { "titleSource", string.IsNullOrEmpty(projectChinese) ? "" : "local" },
                        { "projectUrl", ModNames.ModrinthUrl(project.ProjectType, project.Slug, project.Id) },
                        { "description", originalDescription }, { "descriptionOriginal", originalDescription },
                        { "descriptionTranslated", false }, { "descriptionLocal", false },
                        { "iconUrl", project.IconUrl },
                        { "projectType", project.ProjectType }, { "downloads", project.Downloads },
                        { "categories", project.Categories.ToArray() }, { "gameVersions", project.GameVersions.ToArray() },
                        { "loaders", project.Loaders.ToArray() },
                    })
                },
                { "versions", new object[0] },
            };
        }

        private static string ResourceProviderTitle(string title)
        {
            return ResourceIdentity(System.Text.RegularExpressions.Regex.Replace(title ?? "",
                @"\s*\(\s*(?:fabric|forge|neoforge|quilt)(?:\s*[/,|+]\s*(?:fabric|forge|neoforge|quilt))*\s*\)\s*$",
                "", System.Text.RegularExpressions.RegexOptions.IgnoreCase));
        }

        public static object ResourcePreferredProvider(Dictionary<string, string> query)
        {
            string id = query.ContainsKey("id") ? query["id"] : "";
            string source = query.ContainsKey("source") ? query["source"] : "Modrinth";
            string type = query.ContainsKey("type") ? query["type"] : "mod";
            string title = query.ContainsKey("title") ? query["title"] : "";
            string slug = query.ContainsKey("slug") ? query["slug"] : "";
            string author = query.ContainsKey("author") ? query["author"] : "";
            if (string.IsNullOrWhiteSpace(id)) throw new InvalidOperationException("缺少资源项目 ID");
            if (!string.Equals(type, "mod", StringComparison.OrdinalIgnoreCase)
                || string.Equals(source, "CurseForge", StringComparison.OrdinalIgnoreCase))
                return new Dictionary<string, object> { { "id", id }, { "source", source }, { "projectUrl", "" }, { "matchedCurseForge", false } };
            if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(slug))
            {
                Geode.Core.ModrinthProject modrinthProject = Geode.Core.Modrinth.Project(id);
                if (modrinthProject != null)
                {
                    if (!string.IsNullOrWhiteSpace(modrinthProject.Title)) title = modrinthProject.Title;
                    if (!string.IsNullOrWhiteSpace(modrinthProject.Slug)) slug = modrinthProject.Slug;
                }
            }
            Geode.Core.ModrinthHit match = ResolveCurseForgeProvider(id, title, slug, author);
            return match == null
                ? (object)new Dictionary<string, object> { { "id", id }, { "source", "Modrinth" }, { "projectUrl", ModNames.ModrinthUrl("mod", slug, id) }, { "matchedCurseForge", false } }
                : new Dictionary<string, object> { { "id", match.Id }, { "source", "CurseForge" }, { "projectUrl", match.ProjectUrl }, { "alternateId", id }, { "matchedCurseForge", true } };
        }

        // Explicitly verified official continuations. Never group forks or addons by title similarity.
        private static readonly string[][] CurseForgeContinuationGroups =
        {
            new[] { "233785", "261348" }, // Avaritia: the original project explicitly links to the authorized 1.1x successor.
        };

        private static void AttachCurseForgeContinuations(string id, Dictionary<string, object> project)
        {
            var group = CurseForgeContinuationGroups.FirstOrDefault(ids => ids.Contains(id, StringComparer.Ordinal));
            if (group == null) return;
            var related = new List<object>();
            using (var budget = new CancellationTokenSource(TimeSpan.FromSeconds(4)))
            {
                foreach (string relatedId in group.Where(candidate => candidate != id))
                {
                    var provider = new Dictionary<string, object> { { "id", relatedId }, { "source", "CurseForge" } };
                    try
                    {
                        var raw = CurseForgeSearch.Project(relatedId, budget.Token);
                        ReadCurseForgeProjectCompatibility(raw, out var games, out var loaders);
                        provider["title"] = Json.Str(Json.Pick(raw, "name"), "");
                        provider["gameVersions"] = games.ToArray();
                        provider["loaders"] = loaders.ToArray();
                    }
                    catch (Exception ex) { Geode.Core.Log.Warn("读取同系列 CurseForge 项目索引失败：" + ex.Message); }
                    // Even if the summary lookup failed, try the verified project ID for the selected game.
                    related.Add(provider);
                }
            }
            project["relatedProviders"] = related.ToArray();
        }

        private static void ReadCurseForgeProjectCompatibility(Dictionary<string, object> raw, out List<string> gameVersions, out List<string> loaders)
        {
            var games = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var kinds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (object index in Json.Arr(Json.Pick(raw, "latestFilesIndexes")))
            {
                string game = Json.Str(Json.Pick(index, "gameVersion"), "");
                if (!string.IsNullOrWhiteSpace(game)) games.Add(game);
                string loader = CurseForgeLoaderName(Json.Long(Json.Pick(index, "modLoader"), 0));
                if (!string.IsNullOrWhiteSpace(loader)) kinds.Add(loader);
            }
            foreach (object file in Json.Arr(Json.Pick(raw, "latestFiles")))
            {
                CurseForgeSearch.ParseGameVersions(Json.Arr(Json.Pick(file, "gameVersions")), out var fileGames, out var fileLoaders);
                games.UnionWith(fileGames);
                kinds.UnionWith(fileLoaders);
            }
            gameVersions = games.ToList();
            loaders = kinds.ToList();
        }

        private static object ResourceCurseForgeProject(string id)
            => ResourceCurseForgeProject(id, "mod");

        private static object ResourceCurseForgeProject(string id, string projectType)
        {
            string catalogType = CurseForgeSearch.NormalizeCatalogType(projectType);
            if (catalogType.Length == 0) catalogType = "mod";
            Dictionary<string, object> raw = CurseForgeSearch.Project(id, catalogType);
            string title = Json.Str(Json.Pick(raw, "name"), "CurseForge 资源");
            string slug = Json.Str(Json.Pick(raw, "slug"), "");
            string description = Json.Str(Json.Pick(raw, "summary"), "");
            string projectUrl = Json.Str(Json.Pick(raw, "links", "websiteUrl"), "");
            if (string.IsNullOrWhiteSpace(projectUrl))
                projectUrl = CurseForgeSearch.ProjectUrl(slug, catalogType);
            string author = "";
            object[] authors = Json.Arr(Json.Pick(raw, "authors"));
            if (authors.Length > 0) author = Json.Str(Json.Pick(authors[0], "name"), author);
            var categories = new List<string>();
            foreach (object category in Json.Arr(Json.Pick(raw, "categories")))
            {
                string name = Json.Str(Json.Pick(category, "name"), "");
                if (!string.IsNullOrWhiteSpace(name) && !categories.Contains(name, StringComparer.OrdinalIgnoreCase)) categories.Add(name);
            }
            var localTitle = ModNameIndex.Resolve(catalogType, title, slug, id);
            string chineseName = string.IsNullOrEmpty(localTitle.Name) ? ModNames.ChineseName(title, slug) : localTitle.Name;
            ReadCurseForgeProjectCompatibility(raw, out var gameVersions, out var loaders);
            var detail = new Dictionary<string, object>
            {
                { "id", id }, { "slug", slug }, { "title", title }, { "titleChinese", chineseName },
                { "titleSource", string.IsNullOrEmpty(chineseName) ? "" : "local" },
                { "source", "CurseForge" }, { "projectUrl", projectUrl }, { "description", description },
                { "descriptionOriginal", description }, { "descriptionTranslated", false }, { "descriptionLocal", false },
                { "author", author }, { "iconUrl", Json.Str(Json.Pick(raw, "logo", "url"), "") },
                { "projectType", catalogType }, { "downloads", Json.Long(Json.Pick(raw, "downloadCount"), 0) },
                { "categories", categories.ToArray() }, { "gameVersions", gameVersions.ToArray() }, { "loaders", loaders.ToArray() },
            };
            if (catalogType == "mod") AttachCurseForgeContinuations(id, detail);
            return new Dictionary<string, object>
            {
                { "project", ResourceLocalization.Apply(detail) }, { "versions", new object[0] },
            };
        }

        private static bool ResourceUsesArchive(string type)
            => type == "modpack" || type == "resourcepack" || type == "shader" || type == "datapack";

        public static object ResourceVersions(Dictionary<string, string> query)
        {
            string id = query.ContainsKey("id") ? query["id"] : "";
            if (string.IsNullOrWhiteSpace(id)) throw new InvalidOperationException("缺少资源项目 ID");
            string source = query.ContainsKey("source") ? query["source"] : "Modrinth";
            string projectType = query.ContainsKey("type") ? query["type"] : "mod";
            string mc = query.ContainsKey("mc") ? query["mc"] : "";
            string loader = query.ContainsKey("loader") ? query["loader"] : "";
            bool isCurseForge = string.Equals(source, "CurseForge", StringComparison.OrdinalIgnoreCase);
            List<Geode.Core.ModrinthVersion> versions = isCurseForge
                ? (ResourceUsesArchive(projectType)
                    ? CurseForgeSearch.ModpackVersions(id, mc, projectType == "modpack" ? loader : "")
                    : CurseForgeSearch.Versions(id, mc, CurseForgeSearch.UsesLoaderFilter(projectType) ? loader : ""))
                : Geode.Core.Modrinth.Versions(id, mc, projectType == "datapack" ? "datapack" : loader);
            // Keep the initial list bounded without letting a popular loader crowd out every other loader.
            var visible = versions.Take(100).ToList();
            var coveredLoaders = new HashSet<string>(visible.SelectMany(v => v.Loaders), StringComparer.OrdinalIgnoreCase);
            foreach (var version in versions.Skip(100))
                if (version.Loaders.Any(l => !coveredLoaders.Contains(l)))
                {
                    visible.Add(version);
                    coveredLoaders.UnionWith(version.Loaders);
                }
            // The index fallback can take several network round trips. Do not
            // delay already usable files for optional index verification.
            if (isCurseForge && projectType == "mod" && visible.Count == 0
                && !string.IsNullOrWhiteSpace(mc) && string.IsNullOrWhiteSpace(loader))
            {
                // The project index sometimes lists a file absent from the paged files response.
                // Treat it only as a lead; verify the actual file, project, game and loader before offering it.
                try
                {
                    var project = CurseForgeSearch.Project(id, projectType);
                    var missing = Json.Arr(Json.Pick(project, "latestFilesIndexes"))
                        .Where(row => string.Equals(Json.Str(Json.Pick(row, "gameVersion"), ""), mc, StringComparison.OrdinalIgnoreCase))
                        .Select(row => new { Loader = CurseForgeLoaderName(Json.Long(Json.Pick(row, "modLoader"), 0)),
                            File = Json.Long(Json.Pick(row, "fileId"), 0) })
                        .Where(row => row.File > 0 && row.Loader.Length > 0 && !coveredLoaders.Contains(row.Loader))
                        .GroupBy(row => row.Loader).SelectMany(group => group.Take(2)).Take(8).ToArray();
                    using (var budget = new CancellationTokenSource(TimeSpan.FromSeconds(4)))
                    {
                        var checks = missing.Select(row => Task.Run(() =>
                        {
                            try { return CurseForgeSearch.ExactVersion(id, row.File.ToString(), mc, row.Loader, budget.Token); }
                            catch (Exception) { return null; }
                        })).ToArray();
                        foreach (var version in Task.WhenAll(checks).GetAwaiter().GetResult())
                            if (version != null && !visible.Any(v => v.Id == version.Id)) visible.Add(version);
                    }
                }
                catch (Exception ex) { Geode.Core.Log.Warn("补查 CurseForge 游戏版本与加载器文件失败：" + ex.Message); }
            }
            var vlist = new List<object>();
            foreach (var version in visible)
            {
                var item = ResourceVersionJson(version);
                if (isCurseForge && CurseForgeSearch.IsLegacyForgeCandidate(mc, loader, version.Loaders))
                    item["legacyForgeCandidate"] = true;
                vlist.Add(item);
            }
            var loaderGames = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            if (query.ContainsKey("compatibility") && string.IsNullOrWhiteSpace(mc) && string.IsNullOrWhiteSpace(loader))
            {
                Action<string, string> add = (kind, game) =>
                {
                    if (string.IsNullOrWhiteSpace(kind) || string.IsNullOrWhiteSpace(game)) return;
                    if (!loaderGames.TryGetValue(kind, out var games))
                        loaderGames[kind] = games = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    games.Add(game);
                };
                foreach (var version in versions)
                    foreach (var game in version.GameVersions)
                    {
                        foreach (var kind in version.Loaders) add(kind, game);
                        if (isCurseForge && CurseForgeSearch.IsLegacyForgeCandidate(game, "forge", version.Loaders)) add("forge", game);
                    }
                if (isCurseForge && projectType != "modpack")
                {
                    try
                    {
                        var project = CurseForgeSearch.Project(id, projectType);
                        foreach (var row in Json.Arr(Json.Pick(project, "latestFilesIndexes")))
                            if (Json.Long(Json.Pick(row, "fileId"), 0) > 0)
                                add(CurseForgeLoaderName(Json.Long(Json.Pick(row, "modLoader"), 0)), Json.Str(Json.Pick(row, "gameVersion"), ""));
                    }
                    catch (Exception ex) { Geode.Core.Log.Warn("读取 CurseForge 加载器与游戏版本索引失败：" + ex.Message); }
                }
            }
            return new Dictionary<string, object>
            {
                { "projectId", id }, { "source", source }, { "mc", mc }, { "loader", loader },
                { "versions", vlist.ToArray() }, { "count", vlist.Count },
                { "loaderGames", loaderGames.ToDictionary(pair => pair.Key, pair => pair.Value.ToArray()) },
            };
        }

        private static string CurseForgeLoaderName(long id)
        {
            switch (id)
            {
                case 1: return "forge";
                case 4: return "fabric";
                case 5: return "quilt";
                case 6: return "neoforge";
                default: return "";
            }
        }

        // 前置检测是只读查询：同一「来源/项目/版本/游戏版本/加载器」组合短时间内结果不会变。
        // 进程内记忆化，避免每次切换加载器都重新拉文件列表并逐个探测前置（这是"检测贼久"的主因）。
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Tuple<DateTime, object>> ResourceDependencyCache =
            new System.Collections.Concurrent.ConcurrentDictionary<string, Tuple<DateTime, object>>(StringComparer.Ordinal);
        // A -> B -> A 切源时，旧查询仍可能在运行。仅同一键最后发起的查询有权更新缓存。
        private static readonly Dictionary<string, object> LatestDependencyRequests = new Dictionary<string, object>(StringComparer.Ordinal);

        public static object ResourceDependencies(Dictionary<string, object> body)
        {
            if (body == null) throw new InvalidOperationException("缺少依赖检测参数");
            string projectId = Json.Str(body.ContainsKey("projectId") ? body["projectId"] : null);
            string versionId = Json.Str(body.ContainsKey("versionId") ? body["versionId"] : null);
            string mc = Json.Str(body.ContainsKey("mc") ? body["mc"] : null);
            string loader = Json.Str(body.ContainsKey("loader") ? body["loader"] : null);
            bool curseForge = string.Equals(Json.Str(Json.Pick(body, "source")), "CurseForge", StringComparison.OrdinalIgnoreCase);
            string cacheKey = (curseForge ? "cf" : "mr") + "|" + projectId + "|" + versionId + "|" + mc + "|" + loader;
            bool fresh = Json.Bool(Json.Pick(body, "fresh"));
            var request = new object();
            lock (LatestDependencyRequests)
            {
                if (!fresh && ResourceDependencyCache.TryGetValue(cacheKey, out var cached)
                    && DateTime.UtcNow - cached.Item1 < TimeSpan.FromMinutes(10)) return cached.Item2;
                if (fresh) ResourceDependencyCache.TryRemove(cacheKey, out _);
                LatestDependencyRequests[cacheKey] = request;
            }

            object cacheable = null;
            try
            {
                var resolution = curseForge
                    ? ModCart.ResolveCurseForgeDependencies(projectId,
                        CurseForgeSearch.Versions(projectId, mc, loader).FirstOrDefault(v => v.Id == versionId)
                            ?? CurseForgeSearch.ExactVersion(projectId, versionId, mc, loader), mc, loader)
                    : Geode.Core.Modrinth.ResolveRequiredDependencies(projectId, versionId, mc, loader);
                var result = ResourceDependencyReply(resolution);
                // 网络故障也会以 issues 返回；不能将它当作成功结果保存十分钟。
                if (resolution.Issues.Count == 0 && resolution.Items.All(item => !string.IsNullOrWhiteSpace(item.VersionId)))
                    cacheable = result;
                return result;
            }
            finally
            {
                lock (LatestDependencyRequests)
                {
                    if (LatestDependencyRequests.TryGetValue(cacheKey, out var latest) && latest == request)
                    {
                        LatestDependencyRequests.Remove(cacheKey);
                        if (cacheable != null)
                        {
                            if (ResourceDependencyCache.Count >= 200) ResourceDependencyCache.Clear();
                            ResourceDependencyCache[cacheKey] = Tuple.Create(DateTime.UtcNow, cacheable);
                        }
                    }
                }
            }
        }

        private static object ResourceDependencyReply(Geode.Core.ModrinthDependencyResolution resolution)
        {
            return new Dictionary<string, object>
            {
                { "gameVersion", resolution.GameVersion }, { "loader", resolution.Loader },
                { "canAdd", resolution.CanAdd },
                { "skippedFabricApi", resolution.SkippedFabricApi },
                { "items", resolution.Items.Select(item => (object)new Dictionary<string, object>
                    {
                        { "source", item.Source }, { "projectId", item.ProjectId }, { "slug", item.Slug }, { "title", item.Title },
                        { "versionId", item.VersionId }, { "versionNumber", item.VersionNumber },
                        { "versionType", item.VersionType }, { "fileName", item.FileName }, { "size", item.Size },
                    }).ToArray() },
                { "issues", resolution.Issues.Select(issue => (object)new Dictionary<string, object>
                    {
                        { "projectId", issue.ProjectId }, { "title", issue.Title }, { "reason", issue.Reason },
                    }).ToArray() },
            };
        }

        private static void PreferCurseForgeForFabricApi(Geode.Core.ModrinthVersion version, string projectId,
            string mc, string loader)
        {
            if (!string.Equals(projectId, "P7dR8mSH", StringComparison.OrdinalIgnoreCase)
                || !string.Equals(loader, "fabric", StringComparison.OrdinalIgnoreCase) || version == null) return;
            Geode.Core.ModrinthFile file = version.PrimaryFile();
            if (file == null || string.IsNullOrWhiteSpace(file.Sha1) || file.Size <= 0) return;
            using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2.5)))
            {
                try
                {
                    var versions = CurseForgeSearch.Versions(CurseForgeSearch.FabricApiProjectId, mc, "fabric", timeout.Token);
                    file.PreferredUrl = CurseForgeSearch.MatchingFabricApiFileUrl(versions, file.Sha1, file.Size);
                    if (!string.IsNullOrWhiteSpace(file.PreferredUrl))
                        Geode.Core.Log.Info("Fabric API 默认优先使用经 SHA-1 验证的 CurseForge 下载源，失败时回退 Modrinth。");
                }
                catch (OperationCanceledException)
                {
                    Geode.Core.Log.Warn("查询 Fabric API 的 CurseForge 下载源超时，继续使用 Modrinth。");
                }
                catch (Exception ex)
                {
                    Geode.Core.Log.Warn("查询 Fabric API 的 CurseForge 下载源失败，继续使用 Modrinth：「" + ex.Message + "」");
                }
            }
        }

        internal static string NormalizeResourceSaveFolder(string selectedPath)
        {
            string folder = Path.GetFullPath(selectedPath);
            string recent = Environment.GetFolderPath(Environment.SpecialFolder.Recent);
            string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            string normalizedRecent = string.IsNullOrWhiteSpace(recent) ? "" : Path.GetFullPath(recent)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string normalizedFolder = folder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (!string.IsNullOrEmpty(normalizedRecent)
                && (string.Equals(normalizedFolder, normalizedRecent, StringComparison.OrdinalIgnoreCase)
                    || normalizedFolder.StartsWith(normalizedRecent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
            {
                if (string.IsNullOrWhiteSpace(desktop) || !Directory.Exists(desktop))
                    throw new InvalidOperationException("保存位置意外指向 Windows“最近使用”目录，且无法定位桌面；请重新选择保存文件夹");
                string corrected = Path.GetFullPath(desktop);
                Geode.Core.Log.Warn("资源中心保存路径指向 Windows Recent，已安全改为桌面：" + folder + " → " + corrected);
                folder = corrected;
            }
            if (!Directory.Exists(folder)) throw new InvalidOperationException("保存文件夹不存在，请重新选择");
            return folder;
        }

        /// <summary>
        /// 数据包装进指定存档时解析 saves/&lt;存档名&gt;/datapacks。
        /// 存档名必须是叶子目录名，并拒绝符号链接，避免写到实例目录之外。
        /// </summary>
        internal static string ResolveDatapackSaveFolder(string gameDir, string saveName)
        {
            if (string.IsNullOrWhiteSpace(saveName) || saveName == "." || saveName == ".."
                || saveName != Path.GetFileName(saveName) || saveName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                throw new InvalidOperationException("存档名称无效：" + saveName);
            if (string.IsNullOrWhiteSpace(gameDir)) throw new InvalidOperationException("缺少游戏目录，无法定位存档");
            string saveDir = Path.Combine(gameDir, "saves", saveName);
            if (!Directory.Exists(saveDir)) throw new DirectoryNotFoundException("找不到存档：" + saveName);
            if ((File.GetAttributes(saveDir) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("存档目录指向外部位置，未自动写入：" + saveName);
            return Path.Combine(saveDir, "datapacks");
        }

        public static object ResourceInstall(Dictionary<string, object> body)
        {
            if (body == null) throw new InvalidOperationException("缺少安装参数");
            string projectId = Json.Str(body.ContainsKey("projectId") ? body["projectId"] : null);
            string projectType = Json.Str(body.ContainsKey("projectType") ? body["projectType"] : null, "mod");
            string instanceId = Json.Str(body.ContainsKey("instanceId") ? body["instanceId"] : null);
            if (string.Equals(instanceId, "bedrock:windows", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("资源中心只支持 Java 版实例，不会向基岩版安装内容");
            string versionId = Json.Str(body.ContainsKey("versionId") ? body["versionId"] : null);
            string mc = Json.Str(body.ContainsKey("mc") ? body["mc"] : null);
            string loader = Json.Str(body.ContainsKey("loader") ? body["loader"] : null);
            string source = Json.Str(body.ContainsKey("source") ? body["source"] : null, "Modrinth");
            string installName = Json.Str(body.ContainsKey("name") ? body["name"] : null, "").Trim();
            // 数据包可以只装进某个存档（saves/<存档>/datapacks）；其它类型忽略该参数。
            string targetSave = Json.Str(Json.Pick(body, "saveName"), "").Trim();
            string savePath = Json.Str(Json.Pick(body, "savePath"));
            var requestedDependencyIds = new List<string>();
            if (body.ContainsKey("dependencyVersionIds"))
                foreach (object rawId in Json.Arr(body["dependencyVersionIds"]))
                {
                    string dependencyId = Convert.ToString(rawId);
                    if (!string.IsNullOrWhiteSpace(dependencyId) && !requestedDependencyIds.Contains(dependencyId))
                        requestedDependencyIds.Add(dependencyId);
                }
            if (string.IsNullOrEmpty(projectId)) throw new InvalidOperationException("缺少资源项目 ID");
            bool isCurseForge = string.Equals(source, "CurseForge", StringComparison.OrdinalIgnoreCase);
            Dictionary<string, object> cfProject = null;
            string localJar = Json.Str(Json.Pick(body, "localJar"));
            Geode.Core.ModrinthFile manualFile = null;
            Geode.Core.ModrinthProject project;
            List<Geode.Core.ModrinthVersion> versions;
            bool archive = ResourceUsesArchive(projectType);
            if (isCurseForge)
            {
                cfProject = CurseForgeSearch.Project(projectId,
                    CurseForgeSearch.NormalizeCatalogType(projectType) is var catalogType && catalogType.Length > 0 ? catalogType : "mod");
                project = new Geode.Core.ModrinthProject
                {
                    Id = projectId,
                    Slug = Json.Str(Json.Pick(cfProject, "slug"), ""),
                    Title = Json.Str(Json.Pick(cfProject, "name"), installName),
                    Description = Json.Str(Json.Pick(cfProject, "summary"), ""),
                    IconUrl = Json.Str(Json.Pick(cfProject, "logo", "url"), ""),
                    ProjectType = CurseForgeSearch.NormalizeCatalogType(projectType) is var kind && kind.Length > 0 ? kind : "mod",
                    Downloads = Json.Long(Json.Pick(cfProject, "downloadCount"), 0),
                };
                if (string.IsNullOrWhiteSpace(project.Title))
                    project.Title = "CurseForge " + (projectType == "modpack" ? "整合包 " : projectType == "shader" ? "光影 "
                        : projectType == "resourcepack" ? "资源包 " : projectType == "datapack" ? "数据包 " : "模组 ") + projectId;
                versions = archive
                    ? CurseForgeSearch.ModpackVersions(projectId, mc, projectType == "modpack" ? loader : "")
                    : CurseForgeSearch.Versions(projectId, mc, CurseForgeSearch.UsesLoaderFilter(projectType) ? loader : "");
            }
            else
            {
                project = Geode.Core.Modrinth.Project(projectId);
                if (project == null) throw new InvalidOperationException("找不到 Modrinth 项目");
                versions = Geode.Core.Modrinth.Versions(projectId, mc, projectType == "datapack" ? "datapack" : loader);
            }
            // Modrinth v2 calls some projects "mod" even when they publish a
            // separate datapack. Only the filtered datapack files were read above.
            if (projectType != "datapack" && !string.IsNullOrEmpty(project.ProjectType)) projectType = project.ProjectType;
            Geode.Core.ModrinthVersion version;
            if (!string.IsNullOrEmpty(versionId))
            {
                version = versions.FirstOrDefault(v => v.Id == versionId);
                if (version == null && isCurseForge)
                    version = archive
                        ? CurseForgeSearch.ExactArchiveVersion(projectId, versionId, mc, projectType == "modpack" ? loader : "")
                        : CurseForgeSearch.ExactVersion(projectId, versionId, mc, loader);
                if (version == null)
                    throw new InvalidOperationException("选择的资源版本与当前游戏版本或加载器不兼容");
            }
            else
            {
                version = versions.FirstOrDefault();
            }
            if (version == null) throw new InvalidOperationException("没有找到兼容当前版本和加载器的资源文件");
            if (isCurseForge && projectType == "mod" && CurseForgeSearch.IsLegacyForgeCandidate(mc, loader, version.Loaders)
                && !Json.Bool(Json.Pick(body, "legacyForgeConfirmed"), false))
                throw new InvalidOperationException("CurseForge 未提供该旧版文件的加载器标签；请核对官方文件说明后再继续");
            if (!isCurseForge) PreferCurseForgeForFabricApi(version, projectId, mc, loader);
            if (isCurseForge && (projectType != "modpack" || !string.IsNullOrWhiteSpace(savePath)))
            {
                Geode.Core.ModrinthFile selectedFile = version.PrimaryFile();
                if (selectedFile == null) throw new InvalidOperationException("所选 CurseForge 版本没有可下载的文件");
                bool restricted = CurseForgeManual.Restricted(cfProject);
                string url = selectedFile.Url;
                if (string.IsNullOrWhiteSpace(localJar) && string.IsNullOrWhiteSpace(url))
                    // 作者关闭第三方分发时与 PCL2 一致：按文件 ID + 文件名拼官方 CDN 直链，
                    // 安装前仍用 API 给出的 SHA-1 与大小校验。
                    url = restricted
                        ? CurseForgeDirect.Url(version.Id, selectedFile.Filename)
                        : CurseForgeSearch.DownloadUrl(projectId, version.Id);
                if (!string.IsNullOrWhiteSpace(localJar) || string.IsNullOrWhiteSpace(url))
                {
                    if (archive) throw new InvalidOperationException("该压缩包没有可用的直接下载地址，请前往 CurseForge 项目页下载");
                    if (string.IsNullOrWhiteSpace(localJar)) return new Dictionary<string, object> {
                        { "started", false }, { "manualDownload", true }, { "restricted", restricted },
                        { "verifiable", selectedFile.Size > 0 && (selectedFile.Sha1 ?? "").Length == 40 },
                        { "fileName", selectedFile.Filename }, { "officialUrl", CurseForgeManual.Official(cfProject, version.Id) },
                        { "sha1", selectedFile.Sha1 }, { "size", selectedFile.Size },
                    };
                    manualFile = selectedFile;
                }
                else selectedFile.Url = url;
            }

            // For CurseForge instance installs, collect any browser-only files before enqueueing:
            // a queued background callback cannot show a manual-download prompt.
            if (Tasks.DownloadBusy && (!isCurseForge || !string.IsNullOrWhiteSpace(savePath)))
            {
                var copy = new Dictionary<string, object>(body);
                var queueLabel = (string.IsNullOrEmpty(installName) ? projectType + " " : installName + " · ") + projectId;
                var position = InstallQueue.Add("resource", queueLabel, () => ResourceInstall(copy));
                InstallQueue.Pump();
                return new Dictionary<string, object>
                {
                    { "started", false }, { "queued", true }, { "position", position },
                    { "task", Tasks.Current.ToJson() },
                };
            }
            if (!string.IsNullOrWhiteSpace(savePath))
            {
                if (projectType != "mod" && !ResourceUsesArchive(projectType))
                    throw new InvalidOperationException("此资源类型不支持另存到文件夹");
                if (string.IsNullOrEmpty(versionId)) throw new InvalidOperationException("请选择要保存的文件版本");
                string folder = NormalizeResourceSaveFolder(savePath);
                var file = version.PrimaryFile();
                if (file == null) throw new InvalidOperationException("所选版本没有可下载的文件");
                string destination = Path.Combine(folder, Geode.Core.Modrinth.SanitizeFileName(file.Filename));
                if (File.Exists(destination)) throw new IOException("保存位置已有同名文件，请选择其他文件夹：" + destination);
                Geode.Core.Log.Info("资源中心保存目标：「" + file.Filename + "」→ " + destination);
                Tasks.Run("resource", project.Title, tick =>
                {
                    string staging = Path.Combine(folder, ".pel-resource-" + Guid.NewGuid().ToString("N"));
                    var job = new JavaProgressJob(project.Title, tick);
                    try
                    {
                        using (Tasks.Token.Register(job.Cancel))
                        {
                            if (manualFile != null)
                            {
                                CurseForgeManual.Install(localJar, folder, manualFile);
                                return Task.FromResult(new Dictionary<string, object> { { "path", destination } });
                            }
                            string downloaded = Geode.Core.Modrinth.InstallIntoFolder(staging, version, job);
                            Tasks.ThrowIfCancelled();
                            File.Move(downloaded, destination); // Never overwrite a file created meanwhile.
                        }
                        return Task.FromResult(new Dictionary<string, object> { { "path", destination } });
                    }
                    finally { if (Directory.Exists(staging)) Directory.Delete(staging, true); }
                }, null, folder, staged: true);
                return new Dictionary<string, object> { { "started", true }, { "path", destination }, { "task", Tasks.Current.ToJson() } };
            }

            if (projectType == "mod")
            {
                if (string.IsNullOrWhiteSpace(mc) || string.IsNullOrWhiteSpace(loader)
                    || string.Equals(loader, "vanilla", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("模组文件必须对应明确的 Minecraft 版本和加载器");
                if (!CurseForgeSearch.IsCompatibleVersion(version, mc, loader, isCurseForge))
                    throw new InvalidOperationException("选择的模组文件与目标 Minecraft 版本或加载器不匹配");
            }

            var modInstallItems = new List<Geode.Core.ModrinthModInstallItem>();
            if (projectType == "mod")
            {
                modInstallItems.Add(new Geode.Core.ModrinthModInstallItem
                {
                    // A CurseForge numeric ID is not a Modrinth project ID. Leave it empty
                    // in the shared local mod record so PEL never builds a wrong Modrinth URL.
                    ProjectId = isCurseForge ? "" : projectId, Slug = project.Slug, Title = project.Title, Version = version,
                    VerifiedCurseForgeLocalPath = manualFile != null ? localJar : "",
                });
                if (isCurseForge)
                {
                    var resolution = ModCart.ResolveCurseForgeDependencies(projectId, version, mc, loader);
                    if (resolution.Issues.Count > 0)
                        throw new InvalidOperationException("无法安全安装全部必需前置：" + resolution.Issues[0].Reason);
                    if (body.ContainsKey("dependencyVersionIds")
                        && !new HashSet<string>(resolution.Items.Select(d => d.VersionId), StringComparer.Ordinal).SetEquals(requestedDependencyIds))
                        throw new InvalidOperationException("CurseForge 前置版本已变化，请重新检测后再安装");
                    foreach (var dependency in resolution.Items)
                    {
                        var file = dependency.Version.PrimaryFile();
                        string fileKey = dependency.ProjectId + ":" + dependency.VersionId;
                        string localDependency = Json.Str(Json.Pick(body, "localDependencies", fileKey));
                        if (string.Equals(dependency.Source, "CurseForge", StringComparison.OrdinalIgnoreCase))
                        {
                            var metadata = CurseForgeSearch.Project(dependency.ProjectId);
                            bool restricted = CurseForgeManual.Restricted(metadata);
                            if (string.IsNullOrWhiteSpace(file.Url) && string.IsNullOrWhiteSpace(localDependency))
                                // 受限前置同样走 CDN 直链；直链不可构造时才落到手动补下载。
                                file.Url = restricted
                                    ? CurseForgeDirect.Url(dependency.VersionId, file.Filename)
                                    : CurseForgeSearch.DownloadUrl(dependency.ProjectId, dependency.VersionId);
                            if (string.IsNullOrWhiteSpace(file.Url) && string.IsNullOrWhiteSpace(localDependency))
                                return new Dictionary<string, object> {
                                    { "started", false }, { "manualDownload", true }, { "restricted", restricted },
                                    { "dependencyKey", fileKey }, { "verifiable", true }, { "fileName", file.Filename },
                                    { "officialUrl", CurseForgeManual.Official(metadata, dependency.VersionId) },
                                    { "sha1", file.Sha1 }, { "size", file.Size },
                                };
                            modInstallItems.Add(new Geode.Core.ModrinthModInstallItem {
                                Slug = Json.Str(Json.Pick(metadata, "slug")), Title = dependency.Title, Version = dependency.Version,
                                VerifiedCurseForgeLocalPath = localDependency, IsDependency = true,
                            });
                        }
                        else if (string.Equals(dependency.Source, "Modrinth", StringComparison.OrdinalIgnoreCase))
                        {
                            if (file == null || string.IsNullOrWhiteSpace(file.Url))
                                throw new InvalidOperationException("Modrinth 前置没有可用下载地址：「" + dependency.Title + "」");
                            // 若 CurseForge 提供的是 SHA-1 和大小完全相同的 Fabric API 文件，
                            // 继续优先使用该已验证路由；不把 Modrinth ID 误传给 CurseForge API。
                            PreferCurseForgeForFabricApi(dependency.Version, dependency.ProjectId, mc, loader);
                            modInstallItems.Add(new Geode.Core.ModrinthModInstallItem {
                                ProjectId = dependency.ProjectId, Slug = dependency.Slug,
                                Title = dependency.Title, Version = dependency.Version, IsDependency = true,
                            });
                        }
                        else throw new InvalidOperationException("未知前置资源来源：「" + dependency.Source + "」");
                    }
                }
                else
                {
                    // 空列表也必须复核：不能把尚未完成的前置检测当成“没有前置”。
                    Geode.Core.ModrinthDependencyResolution resolution = Geode.Core.Modrinth.ResolveRequiredDependencies(
                        projectId, version.Id, mc, loader);
                    if (resolution.Issues.Count > 0)
                        throw new InvalidOperationException("无法安全安装全部必需前置：「"
                            + resolution.Issues[0].Title + "」" + resolution.Issues[0].Reason);
                    var resolvedIds = new HashSet<string>(resolution.Items.Select(d => d.VersionId), StringComparer.Ordinal);
                    var suppliedIds = new HashSet<string>(requestedDependencyIds, StringComparer.Ordinal);
                    if (!resolvedIds.SetEquals(suppliedIds))
                        throw new InvalidOperationException("前置列表已变化或不完整，请返回模组版本窗口重新检测后再试");
                    foreach (Geode.Core.ModrinthResolvedDependency dependency in resolution.Items)
                    {
                        PreferCurseForgeForFabricApi(dependency.Version, dependency.ProjectId, mc, loader);
                        modInstallItems.Add(new Geode.Core.ModrinthModInstallItem
                        {
                            ProjectId = dependency.ProjectId, Slug = dependency.Slug,
                            Title = dependency.Title, Version = dependency.Version, IsDependency = true,
                        });
                    }
                }
            }

            string title = project.Title;
            if (isCurseForge && Tasks.DownloadBusy)
            {
                var copy = new Dictionary<string, object>(body);
                var position = InstallQueue.Add("resource", title, () => ResourceInstall(copy));
                InstallQueue.Pump();
                return new Dictionary<string, object> { { "started", false }, { "queued", true },
                    { "position", position }, { "task", Tasks.Current.ToJson() } };
            }
            if (projectType != "modpack" && string.IsNullOrEmpty(instanceId))
                throw new InvalidOperationException("请先选择要安装到的游戏实例");
            if (projectType == "modpack")
            {
                if (string.IsNullOrWhiteSpace(installName)) throw new InvalidOperationException("请填写整合包实例名称");
                VersionLifecycle.RequireInstanceName(installName);
                string normalizedName = Geode.Core.U.NormalizeVersionName(installName);
                VersionLifecycle.RequireInstanceTarget(Store.McDir, normalizedName);
                var settings = Store.LoadSettings();
                if (Store.ListInstalled(settings).Any(v => string.Equals(Json.Str(v["id"]), normalizedName, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(Json.Str(v["name"]), installName, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException("不可与现有游戏实例重名");
                // 同名未完成目录的保留式恢复延后，先完成暂存内的包校验与安装。
            }
            if (isCurseForge && projectType == "modpack")
                return StartCurseForgeModpackInstall(projectId, project, version, installName);
            string gameDir = null;
            Dictionary<string, object> installedTarget = null;
            if (projectType != "modpack")
            {
                var settings = Store.LoadSettings();
                installedTarget = Store.ListInstalled(settings)
                    .FirstOrDefault(v => string.Equals(Json.Str(v["id"]), instanceId, StringComparison.OrdinalIgnoreCase));
                if (projectType == "mod" && (installedTarget == null
                    || string.Equals(Json.Str(installedTarget["loader"]), "vanilla", StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException("模组必须安装到 Fabric、Forge 或 NeoForge 实例，请先创建对应加载器实例");

                if (projectType == "mod" && (!string.Equals(Json.Str(installedTarget["mc"]), mc, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(Json.Str(installedTarget["loader"]), loader, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException("目标游戏实例的 Minecraft 版本或加载器与所选模组文件不匹配");

                gameDir = projectType == "mod"
                    ? Json.Str(installedTarget["gameRoot"])
                    : Instances.DirOf(instanceId);
                if (string.IsNullOrEmpty(gameDir))
                {
                    // 兼容没有 instances.json 记录的已安装版本目录。
                    var installed = Store.ListInstalled(Store.LoadSettings())
                        .FirstOrDefault(v => string.Equals(Json.Str(v["id"]), instanceId, StringComparison.OrdinalIgnoreCase));
                    if (installed != null) gameDir = Json.Str(installed["gameRoot"]);
                }
                if (string.IsNullOrEmpty(gameDir)) throw new InvalidOperationException("游戏实例不存在或已被删除");
            }

            string resourcePath = null;
            List<Geode.Core.ModrinthInstalledMod> installedModFiles = null;
            Tasks.Run("resource", title, tick =>
            {
                using var packStage = projectType == "modpack" ? new VersionInstallStage() : null;
                tick(new InstallProgress { Phase = "准备下载 " + title });
                Exception failure = null;
                var finished = new ManualResetEventSlim(false);
                var job = new Geode.Core.ActionJob("下载 " + title, j =>
                {
                    try
                    {
                        if (projectType == "mod")
                        {
                            installedModFiles = Geode.Core.Modrinth.InstallMods(gameDir, modInstallItems, j, loader,
                                minecraftVersion: mc, loaderVersion: Json.Str(installedTarget["loaderVersion"]));
                            resourcePath = installedModFiles.Count > 0 ? installedModFiles[0].Path : null;
                        }
                        else if (packStage != null)
                        {
                            var settings = Store.LoadSettings();
                            string stagedId;
                            using (Store.UseGameDir(packStage.Root))
                            using (packStage.UseDownloadReuse())
                            {
                                stagedId = Geode.Core.Modrinth.Install(null, projectType, version, j, packStage.Id);
                                VersionLifecycle.FlattenAsync(stagedId, settings).GetAwaiter().GetResult();
                            }
                            resourcePath = Geode.Core.U.NormalizeVersionName(installName);
                            Tasks.ThrowIfCancelled();
                            Geode.Core.ModpackInstaller.PrepareTarget(resourcePath);
                            packStage.Publish(settings, stagedId, resourcePath);
                            packStage.VerifyLaunchAsync(settings, resourcePath).GetAwaiter().GetResult();
                        }
                        else
                        {
                            // 数据包可以指定装进某个存档（saves/<存档>/datapacks），其余类型仍装实例目录。
                            string saveFolder = projectType == "datapack" && !string.IsNullOrEmpty(targetSave)
                                ? ResolveDatapackSaveFolder(gameDir, targetSave) : null;
                            resourcePath = saveFolder == null
                                ? Geode.Core.Modrinth.Install(gameDir, projectType, version, j, installName)
                                : Geode.Core.Modrinth.InstallIntoFolder(saveFolder, version, j);
                        }
                    }
                    catch (Exception ex) { failure = ex; }
                    finally { finished.Set(); }
                }, true);
                job.ProgressChanged += (sender, progress) => tick(new InstallProgress
                {
                    Phase = progress.Phase, Done = progress.DoneFiles, Total = progress.TotalFiles, Failed = progress.FailedFiles,
                    Bytes = progress.DoneBytes, TotalBytes = progress.TotalBytes, ByteTotalExact = progress.ByteTotalExact,
                    EtaDownload = progress.EtaDownload, OverallPercent = progress.OverallPercent
                });
                using (Tasks.Token.Register(job.Cancel))
                {
                    job.RunAsync(null);
                    while (!finished.Wait(100))
                    {
                        var progress = job.Progress;
                        tick(new InstallProgress { Phase = progress.Phase, Done = progress.DoneFiles,
                            Total = progress.TotalFiles, Failed = progress.FailedFiles, Bytes = progress.DoneBytes,
                            TotalBytes = progress.TotalBytes, ByteTotalExact = progress.ByteTotalExact,
                            EtaDownload = progress.EtaDownload, OverallPercent = progress.OverallPercent });
                    }
                }
                // InstallMods checks cancellation before committing its staged batch. If it returned,
                // the complete set is already committed and must not be removed by a late cancel.
                if (projectType != "mod") Tasks.ThrowIfCancelled();
                if (failure != null) throw failure;
                if (projectType == "mod" && !string.IsNullOrEmpty(instanceId) && installedModFiles != null)
                {
                    var rec = Instances.Find(instanceId);
                    if (rec != null)
                    {
                        foreach (Geode.Core.ModrinthInstalledMod installedMod in installedModFiles)
                        {
                            if (installedMod.ReusedInstalledVersion) continue;
                            var old = rec.Mods.FirstOrDefault(m =>
                                string.Equals(m.FileName, installedMod.FileName, StringComparison.OrdinalIgnoreCase));
                            if (old != null) rec.Mods.Remove(old);
                            rec.Mods.Add(new ModRecord
                            {
                                ProjectId = installedMod.ProjectId, VersionId = installedMod.VersionId,
                                Name = installedMod.Name, FileName = installedMod.FileName,
                                Sha1 = installedMod.Sha1, Size = installedMod.Size,
                            });
                        }
                        Instances.Add(rec);
                    }
                }
                if (projectType == "modpack")
                {
                    var settings = Store.LoadSettings();
                    var metadata = Json.Obj(Json.Parse(File.ReadAllText(Path.Combine(Store.VersionDir(settings, resourcePath), resourcePath + ".json"))));
                    Instances.Add(new InstanceRecord { Id = resourcePath, Name = installName,
                        ModpackIconUrl = project.IconUrl ?? "",
                        Mc = Json.Str(Pel.VersionBranding.Read(metadata, Pel.VersionBranding.Minecraft)), Loader = Json.Str(Pel.VersionBranding.Read(metadata, Pel.VersionBranding.Loader)),
                        LoaderVersion = Json.Str(Pel.VersionBranding.Read(metadata, Pel.VersionBranding.LoaderVersion)), CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() });
                    settings.IndieOverride[resourcePath] = true;
                    try
                    {
                        Store.SaveSettings(settings);
                        packStage.Commit();
                    }
                    catch
                    {
                        Instances.Remove(resourcePath);
                        settings.IndieOverride.Remove(resourcePath);
                        try { Store.SaveSettings(settings); } catch { }
                        throw;
                    }
                }
                return Task.FromResult(new Dictionary<string, object>
                {
                    { "project", projectId }, { "title", title },
                    { "projectType", projectType }, { "path", resourcePath },
                    { "files", installedModFiles == null ? new object[0] : installedModFiles.Select(f => (object)new Dictionary<string, object>
                        { { "name", f.Name }, { "versionId", f.VersionId }, { "fileName", f.FileName }, { "path", f.Path },
                            { "reusedInstalledVersion", f.ReusedInstalledVersion } }).ToArray() },
                });
            }, () =>
            {
                if (projectType == "mod") return;
                if (projectType == "modpack")
                {
                    return;
                }
                try { if (!string.IsNullOrEmpty(resourcePath) && File.Exists(resourcePath)) File.Delete(resourcePath); } catch { }
                try { if (!string.IsNullOrEmpty(resourcePath)) File.Delete(resourcePath + ".part"); } catch { }
            }, projectType == "modpack" ? Store.VersionDir(Store.LoadSettings(), Geode.Core.U.NormalizeVersionName(installName)) : gameDir, staged: true);
            return new Dictionary<string, object> { { "started", true }, { "task", Tasks.Current.ToJson() } };
        }

        private static object StartCurseForgeModpackInstall(string projectId, Geode.Core.ModrinthProject project,
            Geode.Core.ModrinthVersion version, string installName)
        {
            Geode.Core.ModrinthFile file = version == null ? null : version.PrimaryFile();
            if (file == null || !file.Filename.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("所选 CurseForge 整合包版本不是有效 ZIP 文件");
            if (file.Size <= 0 || string.IsNullOrWhiteSpace(file.Sha1) || file.Sha1.Length != 40 || !file.Sha1.All(Uri.IsHexDigit))
                throw new InvalidOperationException("CurseForge 未提供可验证的整合包大小或 SHA-1，已停止安装");

            var candidates = new List<string>();
            if (!string.IsNullOrWhiteSpace(file.Url)) candidates.Add(file.Url);
            else
            {
                string downloadUrl = CurseForgeSearch.DownloadUrl(projectId, version.Id);
                if (!string.IsNullOrWhiteSpace(downloadUrl)) candidates.Add(downloadUrl);
            }
            candidates.AddRange(CurseForgeDirect.Candidates(version.Id, file.Filename));
            candidates = candidates.Where(url =>
            {
                try { Geode.Core.Downloader.ValidateCurseForgeUrl(url); return true; }
                catch { return false; }
            }).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (candidates.Count == 0)
                throw new IOException("CurseForge 没有提供可用的整合包下载地址，请从项目官方下载 ZIP 后用“导入整合包”安装");

            return ModpackImportService.StartCurseForgeDownload(installName, candidates, file.Sha1, file.Size, project.IconUrl);
        }

        /// <summary>创建实例（异步任务，进度走 /api/task）</summary>
        public static object CreateInstance(Dictionary<string, object> body)
        {
            if (body == null) throw new InvalidOperationException("缺少参数");
            var spec = new InstanceSpec
            {
                Mc = Json.Str(body.ContainsKey("mc") ? body["mc"] : null),
                Loader = Json.Str(body.ContainsKey("loader") ? body["loader"] : null, "vanilla"),
                LoaderVersion = Json.Str(body.ContainsKey("loaderVersion") ? body["loaderVersion"] : null),
                AddOptifine = Json.Bool(body.ContainsKey("optifine") ? body["optifine"] : null),
                OptifineVersion = Json.Str(body.ContainsKey("optifineVersion") ? body["optifineVersion"] : null),
                AddOptiFabric = Json.Bool(body.ContainsKey("optifabric") ? body["optifabric"] : null),
                OptifabricVersion = Json.Str(body.ContainsKey("optifabricVersion") ? body["optifabricVersion"] : null),
                AddLiteLoader = Json.Bool(body.ContainsKey("liteloader") ? body["liteloader"] : null),
                LiteLoaderVersion = Json.Str(body.ContainsKey("liteloaderVersion") ? body["liteloaderVersion"] : null),
                Name = Json.Str(body.ContainsKey("name") ? body["name"] : null),
                MemoryMb = (int)Json.Long(body.ContainsKey("memoryMb") ? body["memoryMb"] : null, 0),
            };
            if (string.IsNullOrEmpty(spec.Mc)) throw new InvalidOperationException("没有选择 Minecraft 版本");
            if ((spec.Loader == "fabric" || spec.Loader == "quilt" || spec.Loader == "forge" || spec.Loader == "neoforge" || spec.Loader == "optifine") && string.IsNullOrEmpty(spec.LoaderVersion))
                throw new InvalidOperationException("这个加载器必须选择版本");
            if (spec.AddOptifine && spec.Loader != "forge")
                throw new InvalidOperationException("OptiFine 附加组件只能和 Forge 一起安装");
            if (spec.AddOptiFabric && spec.Loader != "fabric")
                throw new InvalidOperationException("OptiFabric 附加组件只能和 Fabric 一起安装");
            if (spec.AddOptiFabric && spec.AddOptifine)
                throw new InvalidOperationException("OptiFabric 和 Forge 的 OptiFine 附加组件不能同时启用");
            LiteLoaderSupport.ValidateSpec(spec);

            if (string.IsNullOrWhiteSpace(spec.Name))
            {
                string loaderName = spec.Loader == "fabric" ? "Fabric"
                    : spec.Loader == "quilt" ? "Quilt"
                    : spec.Loader == "forge" ? "Forge"
                    : spec.Loader == "neoforge" ? "NeoForge"
                    : spec.Loader == "optifine" ? "OptiFine"
                    : spec.Loader == "liteloader" ? "LiteLoader" : "";
                spec.Name = spec.Mc + (loaderName.Length > 0
                    ? "-" + loaderName + (string.IsNullOrEmpty(spec.LoaderVersion) ? "" : " " + spec.LoaderVersion)
                    : "");
                if (spec.Loader == "forge" && spec.AddOptifine && !string.IsNullOrEmpty(spec.OptifineVersion))
                    spec.Name = InstanceService.ForgeOptifineName(spec);
            }
            spec.Name = spec.Name.Trim();
            VersionLifecycle.RequireInstanceName(spec.Name);
            VersionLifecycle.RequireInstanceTarget(Store.McDir, spec.Name);
            if (Tasks.Busy)
            {
                var copy = new Dictionary<string, object>(body);
                int position = InstallQueue.Add("create", spec.Name, () => CreateInstance(copy));
                InstallQueue.Pump();
                return new Dictionary<string, object>
                {
                    { "started", false }, { "queued", true }, { "position", position },
                    { "task", Tasks.Current.ToJson() },
                };
            }

            foreach (var raw in Json.Arr(body.ContainsKey("mods") ? body["mods"] : null))
            {
                var o = Json.Obj(raw);
                if (o == null) continue;
                var pid = Json.Str(o.ContainsKey("projectId") ? o["projectId"] : null);
                if (string.IsNullOrEmpty(pid)) continue;
                spec.Mods.Add(new ModPick
                {
                    ProjectId = pid,
                    VersionId = Json.Str(o.ContainsKey("versionId") ? o["versionId"] : null),
                });
            }

            var s = Store.LoadSettings();
            var duplicate = Store.ListInstalled(s).FirstOrDefault(v =>
                string.Equals(Json.Str(Json.Pick(v, "id")), spec.Name, StringComparison.OrdinalIgnoreCase)
                || string.Equals(Json.Str(Json.Pick(v, "name")), spec.Name, StringComparison.OrdinalIgnoreCase));
            if (duplicate != null)
            {
                string duplicateId = Json.Str(duplicate.ContainsKey("id") ? duplicate["id"] : null, spec.Name);
                string duplicatePath = Store.VersionDir(s, duplicateId);
                throw new InvalidOperationException("已存在同名游戏实例「" + duplicateId + "」，实际目录：" + duplicatePath
                    + "。如果 versions 根目录中看不到它，请检查自定义版本库目录。");
            }
            string conflictingDir = Store.VersionDirectories(s).FirstOrDefault(path =>
                string.Equals(Path.GetFileName(path), spec.Name, StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrEmpty(conflictingDir))
                throw new InvalidOperationException("同名版本文件夹仍存在，无法覆盖；实际目录：" + conflictingDir);
            Tasks.Run("create", spec.Name, tick => InstanceService.CreateAsync(spec, s, Ctx, tick),
                destination: string.IsNullOrWhiteSpace(spec.Name) ? "" : Store.VersionDir(s, spec.Name));
            return new Dictionary<string, object> { { "started", true }, { "task", Tasks.Current.ToJson() } };
        }

        private static readonly object SettingsUpdateGate = Store.SettingsGate;

        public static object SaveSettings(Dictionary<string, object> body)
        {
            lock (SettingsUpdateGate) return SaveSettingsCore(body);
        }

        private static object SaveSettingsCore(Dictionary<string, object> body)
        {
            var s = Store.LoadSettings();
            if (body != null)
            {
                if (body.TryGetValue("quarkAutoDownloadEnabled", out var mode))
                {
                    if (!(mode is bool autoDownload)) throw new InvalidOperationException("夸克下载模式必须为布尔值。");
                    s.QuarkAutoDownloadEnabled = autoDownload;
                }
                if (body.ContainsKey("playerName")) s.PlayerName = Json.Str(body["playerName"], "Steve");
                if (body.ContainsKey("memoryMb")) s.MemoryMb = (int)Json.Long(body["memoryMb"], 2048);
                if (body.ContainsKey("lastVersion")) s.LastVersion = Json.Str(body["lastVersion"], "");
                if (body.ContainsKey("lastGameInstallDir")) s.LastGameInstallDir = Json.Str(body["lastGameInstallDir"], "");
                if (body.ContainsKey("lastModCartGameDir")) s.LastModCartGameDir = Json.Str(body["lastModCartGameDir"], "");
                if (body.ContainsKey("lastResourceSavePath")) s.LastResourceSavePath = Json.Str(body["lastResourceSavePath"], "");
                if (body.ContainsKey("source")) s.Source = (int)Json.Long(body["source"], 0);
                if (body.ContainsKey("javaSource")) s.JavaSource = (int)Json.Long(body["javaSource"], 0);
                if (body.ContainsKey("aiTranslateKey"))
                {
                    LocalApiKeys.Translation.Write(Json.Str(body["aiTranslateKey"], ""));
                    Geode.Core.Translate.ResetAiCooldown();
                }
                if (body.ContainsKey("downloadThreads")) s.DownloadThreads = (int)Json.Long(body["downloadThreads"], 64);
                if (body.ContainsKey("autoUpdate")) s.AutoUpdate = Json.Bool(body["autoUpdate"], true);
                if (body.ContainsKey("snoozeLauncherUpdate"))
                    s.UpdateSnoozeUntil = Json.Bool(body["snoozeLauncherUpdate"])
                        ? DateTimeOffset.UtcNow.AddDays(7).ToUnixTimeMilliseconds() : 0;
                if (body.ContainsKey("autoDetectLauncherDirs")) s.AutoDetectLauncherDirs = Json.Bool(body["autoDetectLauncherDirs"], true);
                if (body.ContainsKey("memoryAuto")) s.MemoryAuto = Json.Bool(body["memoryAuto"], true);
                if (body.ContainsKey("memoryOptimize")) s.MemoryOptimize = Json.Bool(body["memoryOptimize"], false);
            }
            if (s.MemoryMb < 512) s.MemoryMb = 512;
            if (s.MemoryMb > 32768) s.MemoryMb = 32768;
            if (s.Source < 0 || s.Source > 2) s.Source = 0;
            if (s.JavaSource < 0 || s.JavaSource > 2) s.JavaSource = 0;
            if (s.DownloadThreads < 1) s.DownloadThreads = 1;
            if (s.DownloadThreads > 64) s.DownloadThreads = 64;
            if (string.IsNullOrWhiteSpace(s.PlayerName)) s.PlayerName = "Steve";
            if (s.PlayerName.Length > 16) s.PlayerName = s.PlayerName.Substring(0, 16);
            s = Store.SaveSettings(s, body != null && (body.ContainsKey("memoryAuto") || body.ContainsKey("memoryMb")));
            return new Dictionary<string, object> { { "settings", s.ToJson() } };
        }

        public static object SaveInstanceSettings(Dictionary<string, object> body)
        {
            string id = Json.Str(body != null && body.ContainsKey("id") ? body["id"] : null);
            if (string.IsNullOrEmpty(id)) throw new InvalidOperationException("缺少实例 id");
            if (!VersionDeletionService.TryAcquireOperation(Store.McDir, id, out var lease, out var reason))
                throw new InvalidOperationException(reason);
            using var reservation = lease;
            var rec = Instances.Find(id);
            if (rec == null) throw new InvalidOperationException("实例不存在或已被删除");
            if (body.ContainsKey("memoryMb"))
            {
                int mem = (int)Json.Long(body["memoryMb"], rec.MemoryMb);
                if (mem != 0 && mem < 512) mem = 512;
                if (mem > 32768) mem = 32768;
                rec.MemoryMb = mem;
            }
            if (body.ContainsKey("javaPath")) rec.JavaPath = Json.Str(body["javaPath"]);
            Instances.Add(rec);
            return new Dictionary<string, object> { { "ok", true }, { "instance", rec.ToJson() } };
        }

        /// <summary>加载器版本列表：Forge / NeoForge 走 BMCL 元数据，OptiFine 走官方构建列表。</summary>
        private static object LoaderVersions(Dictionary<string, string> query)
        {
            string mc = query.ContainsKey("mc") ? query["mc"] : "";
            string loader = (query.ContainsKey("loader") ? query["loader"] : "forge") ?? "forge";

            if (string.Equals(loader, "optifine", StringComparison.OrdinalIgnoreCase))
            {
                var job = new Geode.Core.ActionJob("读取 OptiFine 构建", j => { }, false);
                string optifineError;
                var builds = Geode.Core.OptifineInstaller.FetchBuilds(mc, job, out optifineError);
                var list = new List<Dictionary<string, object>>();
                foreach (var b in builds)
                {
                    list.Add(new Dictionary<string, object>
                    {
                        { "version", b.Display },
                        { "stable", !b.Preview },
                        { "forge", b.ForgeVersion ?? "" },
                    });
                }
                return new Dictionary<string, object>
                {
                    { "mc", mc }, { "loader", loader }, { "versions", list.ToArray() }, { "error", optifineError ?? "" },
                };
            }

            return new Dictionary<string, object>
            {
                { "mc", mc },
                { "loader", loader },
                { "versions", ForgeMeta.VersionsAsync(mc, loader).GetAwaiter().GetResult() },
            };
        }

        private static object StartLoaderChange(Dictionary<string, object> body)
        {
            string id = Json.Str(Json.Pick(body, "id")), kind = Json.Str(Json.Pick(body, "kind"));
            string version = Json.Str(Json.Pick(body, "version")) ?? "";
            string fingerprint = Json.Str(Json.Pick(body, "fingerprint"));
            if (!Json.Bool(Json.Pick(body, "confirmed")) || string.IsNullOrEmpty(fingerprint))
                throw new InvalidOperationException("请先预览并确认变更");
            string root = Store.McDir;
            if (!VersionDeletionService.TryReserveIdentityChange(root, id, id, out var lease, out var reason))
                throw new InvalidOperationException(reason);
            try
            {
                if (Launcher.IsRunning(id, root) || LoaderManagement.HasPending(id))
                    throw new InvalidOperationException("游戏正在运行或存在待恢复事务");
                if (Tasks.Busy) throw new InvalidOperationException("请等待当前下载任务完成");
                Tasks.Run("loader", id, async tick =>
                {
                    string name = (Json.Str(Json.Pick(body, "name")) ?? "").Trim();
                    try
                    {
                        var result = await LoaderManagement.Apply(id, kind, version, fingerprint, name, tick).ConfigureAwait(false);
                        lease.Dispose();
                        if (!string.Equals(id, name, StringComparison.OrdinalIgnoreCase))
                        {
                            try
                            {
                                tick(new InstallProgress { Phase = "重命名版本目录", OverallPercent = 99 });
                                Instances.Rename(Store.LoadSettings(), id, name);
                                result["id"] = name;
                            }
                            catch (Exception ex) { result["warning"] = "加载器已变更，但版本目录重命名失败：" + ex.Message; }
                        }
                        return result;
                    }
                    finally { lease.Dispose(); }
                }, taskGameDir: root, displayName: (Json.Str(Json.Pick(body, "name")) ?? "").Trim());
                return new { started = true, task = Tasks.Current.ToJson() };
            }
            catch { lease.Dispose(); throw; }
        }

        private static object RestoreLoaderMod(Dictionary<string, object> body)
        {
            string id = Json.Str(Json.Pick(body, "id")), root = Store.McDir;
            if (!VersionDeletionService.TryReserveIdentityChange(root, id, id, out var lease, out var reason))
                throw new InvalidOperationException(reason);
            using (lease)
            {
                if (Launcher.IsRunning(id, root) || LoaderManagement.HasPending(id))
                    throw new InvalidOperationException("游戏正在运行或存在待恢复事务");
                LoaderManagement.Restore(id, Json.Str(Json.Pick(body, "transaction")), Json.Str(Json.Pick(body, "file")));
            }
            return new { restored = true };
        }

        public static object RenameVersion(Dictionary<string, object> body)
        {
            if (Tasks.Busy) throw new InvalidOperationException("当前有安装或下载任务，完成后再重命名实例");
            string id = Json.Str(body != null && body.ContainsKey("id") ? body["id"] : null);
            string name = Json.Str(body != null && body.ContainsKey("name") ? body["name"] : null);
            if (VersionDeletionService.IsDeleting(Store.McDir, id)) throw new InvalidOperationException("该版本有待完成的删除任务，暂时不能重命名");
            string renamed = Instances.Rename(Store.LoadSettings(), id, name);
            return new Dictionary<string, object> { { "ok", true }, { "id", renamed }, { "name", renamed } };
        }

        /// <summary>删除一个已安装版本（连同它的实例目录）；被依赖时拒绝。</summary>
        public static object DeleteVersion(Dictionary<string, object> body)
        {
            var id = Json.Str(body != null && body.ContainsKey("id") ? body["id"] : null);
            if (string.IsNullOrEmpty(id)) throw new InvalidOperationException("缺少版本 id");
            if (Tasks.Busy) throw new InvalidOperationException("当前有安装、启动或下载任务，完成后再删除版本");
            ModUpdates.ProtectMutation();

            string gameDir = Store.McDir;
            var deleteSettings = Store.LoadSettings();
            string deletePath = Store.VersionDir(deleteSettings, id);
            string reservationReason;
            if (!VersionDeletionService.TryReserveDelete(gameDir, id, out reservationReason))
                throw new InvalidOperationException(reservationReason);

            try
            {
                Tasks.Run("delete", id, async tick =>
                {
                    VersionDeletionService.Plan plan = null;
                    try
                    {
                        await ModUpdates.WaitForExit(id, tick).ConfigureAwait(false);
                        Tasks.BeginDeletion(tick);
                        if (!ConfigurationTargets.SameDirectory(deletePath, Store.VersionDir(Store.LoadSettings(), id)))
                            throw new IOException("删除目标已变化，请重新确认");
                        ModUpdates.ProtectMutation();
                        var settings = Store.LoadSettings();
                        var versionGraph = VersionLifecycle.ReadAll(settings);
                        foreach (var version in versionGraph)
                        {
                            if (!string.Equals(version.Key, id, StringComparison.OrdinalIgnoreCase)
                                && VersionLifecycle.HasReference(version.Value, id))
                                throw new InvalidOperationException("「" + version.Key + "」依赖这个版本，先删掉它再删 " + id);
                        }
                        plan = VersionDeletionService.BuildPlan(settings, id, versionGraph);
                        return await VersionDeletionService.ExecuteAsync(plan, tick).ConfigureAwait(false);
                    }
                    catch
                    {
                        if (plan == null || !plan.Durable) VersionDeletionService.ReleaseDelete(gameDir, id);
                        throw;
                    }
                }, destination: deletePath, taskGameDir: gameDir);
                return new Dictionary<string, object> { { "started", true }, { "id", id }, { "task", Tasks.Current.ToJson() } };
            }
            catch
            {
                VersionDeletionService.ReleaseDelete(gameDir, id);
                throw;
            }
        }

        /// <summary>启动器自身信息 + 最近更新说明（主页展示用）。</summary>
        public static object About()
        {
            string[] notes = Array.Empty<string>();
            using (var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("release-notes.txt"))
                if (stream != null)
                    using (var reader = new StreamReader(stream, Encoding.UTF8))
                        notes = reader.ReadToEnd().Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            return new Dictionary<string, object>
            {
                { "name", "Peaceful Eco Launcher" },
                { "version", LauncherUpdater.VersionNumber() },
                { "buildId", StartupTrace.Build },
                { "buildTag", LauncherUpdater.BuildTag() },
                { "channel", string.IsNullOrEmpty(LauncherUpdater.BuildTag()) ? "正式版" : "测试版" },
                { "dataDir", Store.AppDir },
                { "gameDir", Store.McDir },
                { "notes", notes },
            };
        }

        /// <summary>某版本是否算「已安装」——直接复用列表的判定，避免两处口径打架。</summary>
        private static bool SafeInstalled(Settings s, string id)
        {
            try
            {
                foreach (var v in Store.ListInstalled(s))
                    if (string.Equals(Json.Str(v["id"]), id, StringComparison.OrdinalIgnoreCase)) return true;
                return false;
            }
            catch { return false; }
        }

        private static object RepairVersionFiles(string id, string gameDir)
        {
            string root = string.IsNullOrWhiteSpace(gameDir) ? Store.McDir : Store.NormalizeMcDir(gameDir);
            if (!VersionDeletionService.TryAcquireOperation(root, id, out var lease, out var reason))
                throw new InvalidOperationException(reason);
            try
            {
                if (Tasks.Busy) throw new InvalidOperationException("请等待当前任务完成");
                using (Store.UseResolvedGameDir(root))
                {
                    var settings = Store.LoadSettings();
                    Tasks.Run("repair", id, async tick =>
                    {
                        try
                        {
                            var ct = Tasks.Token;
                            await ModUpdates.WaitForExit(id, tick).ConfigureAwait(false);
                            tick(new InstallProgress { Phase = "检查版本文件" });
                            var inspection = await Installer.CheckAsync(id, settings, Ctx, tick, ct).ConfigureAwait(false);
                            var identity = new LocalVersionIdentity.Reader(settings).Read(id);
                            var fabric = identity.Loader == "fabric"
                                ? new InstanceRecord { Id = id, Mc = identity.Mc, Loader = identity.Loader, LoaderVersion = identity.LoaderVersion } : null;
                            bool repairFabric = InstanceService.NeedsFabricProfileRepair(fabric, inspection);
                            bool forge = identity.Loader == "forge" || identity.Loader == "neoforge";
                            bool repairForge = forge && Geode.Core.ForgeInstaller.FindClientToRepair(identity.Mc, identity.LoaderVersion, identity.Loader == "neoforge", id) != null;
                            if (repairFabric) await InstanceService.RepairFabricInstanceAsync(fabric, settings, ct).ConfigureAwait(false);
                            var result = await Installer.RepairLaunchFilesAsync(id, settings, Ctx, tick).ConfigureAwait(false);
                            if (repairForge)
                                await Task.Run(() => InstanceService.RepairForgeClient(id, identity, ct), ct).ConfigureAwait(false);
                            if (identity.Loader == "neoforge" && Json.Bool(Json.Pick(inspection, "neoForgeRuntimeMissing")))
                            {
                                var command = await Launcher.BuildInstallCheckAsync(id, settings, Ctx).ConfigureAwait(false);
                                Geode.Core.ForgeInstaller.EnsureNeoForgeRuntime(command, Store.LibrariesDir(settings), identity.Loader, ct, null);
                            }
                            tick(new InstallProgress { Phase = "复检版本文件" });
                            var verified = await Installer.CheckAsync(id, settings, Ctx, null, ct).ConfigureAwait(false);
                            if (Json.Long(Json.Pick(verified, "missing")) > 0
                                || InstanceService.NeedsFabricProfileRepair(fabric, verified)
                                || Json.Bool(Json.Pick(verified, "neoForgeRuntimeMissing"))
                                || (forge && Geode.Core.ForgeInstaller.FindClientToRepair(identity.Mc, identity.LoaderVersion, identity.Loader == "neoforge", id) != null))
                                throw new InvalidDataException("复检仍有缺失或损坏的文件");
                            return result;
                        }
                        finally { lease.Dispose(); }
                    }, destination: Store.VersionDir(settings, id), taskGameDir: root);
                }
                return new { started = true };
            }
            catch { lease.Dispose(); throw; }
        }

        public static object Install(string id, string gameDir = null)
        {
            string targetGameDir = string.IsNullOrWhiteSpace(gameDir) ? Store.McDir : Store.NormalizeMcDir(gameDir);
            VersionLifecycle.RequireInstanceTarget(targetGameDir, id);
            string operationReason;
            IDisposable operationLease;
            if (!VersionDeletionService.TryAcquireOperation(targetGameDir, id, out operationLease, out operationReason))
                return new Dictionary<string, object> { { "started", false }, { "reason", operationReason } };
            try
            {
                using (Store.UseResolvedGameDir(targetGameDir))
                {
                    if (Tasks.Busy)
                    {
                        int position;
                        string queueKey = InstallQueue.AddWithKey("install", id,
                            () => StartInstallTask(id, targetGameDir, operationLease),
                            () => operationLease.Dispose(), out position, targetGameDir);
                    InstallQueue.Pump();
                        return new Dictionary<string, object>
                        {
                            { "started", false }, { "queued", true }, { "position", position }, { "queueKey", queueKey },
                            { "task", Tasks.Current.ToJson() },
                        };
                    }
                    return StartInstallTask(id, targetGameDir, operationLease);
                }
            }
            catch
            {
                operationLease.Dispose();
                throw;
            }
        }

        private static object StartInstallTask(string id, string targetGameDir, IDisposable operationLease)
        {
            try
            {
                using (Store.UseResolvedGameDir(targetGameDir))
                {
                var s = Store.LoadSettings();
                bool newVersion = !Directory.Exists(Store.VersionDir(s, id));
                Tasks.Run("install", id, async tick =>
                {
                    try
                    {
                        if (!newVersion)
                        {
                            await ModUpdates.WaitForExit(id, tick).ConfigureAwait(false);
                            return await Installer.InstallAsync(id, s, Ctx, tick).ConfigureAwait(false);
                        }
                        using var stage = new VersionInstallStage();
                        using (Store.UseGameDir(stage.Root))
                        {
                            var result = await Installer.InstallAsync(id, s, Ctx, tick).ConfigureAwait(false);
                            string resolvedId = Json.Str(Json.Pick(result, "version"));
                            await VersionLifecycle.FlattenAsync(resolvedId, s, false).ConfigureAwait(false);
                            stage.Publish(s, resolvedId, resolvedId);
                            await stage.VerifyLaunchAsync(s, resolvedId, "vanilla").ConfigureAwait(false);
                            stage.Commit();
                            return result;
                        }
                    }
                    finally { operationLease.Dispose(); }
                }, destination: Store.VersionDir(s, id), taskGameDir: targetGameDir, staged: newVersion);
                return new Dictionary<string, object> { { "started", true }, { "task", Tasks.Current.ToJson() } };
            }
            }
            catch
            {
                operationLease.Dispose();
                throw;
            }
        }

        /// <summary>兼容旧版客户端的接口；PEL 现在始终强制使用版本隔离。</summary>
        public static object SetIndie(Dictionary<string, object> body)
        {
            var s = Store.LoadSettings();
            var id = Json.Str(body != null && body.ContainsKey("id") ? body["id"] : null);
            if (string.IsNullOrEmpty(id)) throw new InvalidOperationException("缺少版本 id");
            var vr = McVersion.ResolveAsync(id).GetAwaiter().GetResult();
            return new Dictionary<string, object>
            {
                { "id", id },
                { "indie", true },
                { "indieOverride", true },
                { "gameRoot", Store.VersionDir(s, id) },
            };
        }

        private static readonly SemaphoreSlim LaunchGate = new SemaphoreSlim(1, 1);

        public static async Task<object> Launch(string id, string javaMismatchKey = null, bool skipFabricApiPrompt = false)
        {
            if (!await LaunchGate.WaitAsync(0).ConfigureAwait(false))
                return new Dictionary<string, object> { { "started", false }, { "reason", "正在准备启动游戏，请稍候" } };
            IDisposable operationLease = null;
            try
            {
                var settings = Store.LoadSettings();
                if (!Instances.TryAcquireLaunchOperation(settings, id, out var resolvedId, out operationLease, out var reason))
                    return new Dictionary<string, object> { { "started", false }, { "reason", reason } };
                return await LaunchCore(resolvedId, javaMismatchKey, skipFabricApiPrompt).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                if (!LaunchPreparation.CancelRequested) throw;
                return new Dictionary<string, object> { { "started", false }, { "cancelled", true }, { "reason", "已中断启动" } };
            }
            finally
            {
                operationLease?.Dispose();
                ModUpdates.EndLaunch();
                LaunchPreparation.Reset();
                LaunchGate.Release();
                InstallQueue.Pump();
            }
        }

        public static object CancelLaunch(string runId)
        {
            return new Dictionary<string, object>
            {
                { "cancelled", LaunchPreparation.Cancel(runId) },
                { "status", LaunchPreparation.Snapshot() },
            };
        }

        private static string JavaMismatchKey(string id, string gameDir, string configuredPath, JavaInfo java, int required, int maximum)
        {
            string path = Geode.Core.JavaDiscovery.Executable(configuredPath) ?? "";
            long modified = 0, length = 0;
            try { var file = new FileInfo(path); modified = file.LastWriteTimeUtc.Ticks; length = file.Length; } catch { }
            string value = string.Join("|", id ?? "", Path.GetFullPath(gameDir ?? ""), path.ToUpperInvariant(),
                java.Major, java.Version ?? "", modified, length, required, maximum);
            using (var sha = System.Security.Cryptography.SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(value))).Replace("-", "").ToLowerInvariant();
        }

        // Only diagnostics need a machine-wide inventory. A valid manual Java can launch without one.
        private static int HighestDetectedJavaMajor()
        {
            try { return Geode.Core.Java.GetDetected().Select(j => j.Major).DefaultIfEmpty(0).Max(); }
            catch { return 0; }
        }

        private static async Task<object> LaunchCore(string id, string javaMismatchKey, bool skipFabricApiPrompt)
        {
            if (!Tasks.TryBeginLaunch(id))
                return new Dictionary<string, object> { { "started", false }, { "reason", "正在修改游戏文件，请等待当前任务完成后再启动" } };
            var activeAccount = Geode.Core.Accounts.Current;
            if (activeAccount == null)
                return new Dictionary<string, object> { { "started", false }, { "reason", "请先到「账户」页添加并选择账号，再启动游戏" } };
            string identityIssue = Geode.Core.OfflineIdentity.Issue(activeAccount);
            if (identityIssue != "") return new Dictionary<string, object> { ["started"] = false, ["reason"] = identityIssue };
            var s = Store.LoadSettings();
            var inst = Store.ListInstalled(s).FirstOrDefault(v => Json.Str(v["id"]) == id);
            if (inst == null || !Json.Bool(inst["playable"]))
                return new Dictionary<string, object> { { "started", false }, { "reason", "这个版本还没装完，先点「下载并启动」" } };

            string pathError = VersionLifecycle.LaunchPathError(Store.VersionDir(s, id));
            if (pathError != null)
                return new Dictionary<string, object> { { "started", false }, { "reason", pathError } };
            ModUpdates.PrepareLaunch(Json.Str(inst["gameRoot"]));
            // Ask before doing account refresh, repairs or any game directory writes.
            if (!skipFabricApiPrompt && await Task.Run(() => Geode.Core.FabricModCompatibility.NeedsApi(
                Json.Str(inst["loader"]), Json.Str(inst["gameRoot"]))).ConfigureAwait(false))
                return new Dictionary<string, object> {
                    ["started"] = false, ["fabricApiMissing"] = true, ["mc"] = Json.Str(inst["mc"]),
                    ["id"] = id, ["gameDir"] = Store.McDir
                };

            var launchInstance = Instances.Find(id);
            if ((launchInstance == null || launchInstance.MemoryMb <= 0) && s.MemoryAuto)
            {
                var memory = await Task.Run(() => AutoMemory.ForInstance(s, launchInstance, id)).ConfigureAwait(false);
                if (!memory.CanLaunch)
                    return new Dictionary<string, object>
                    {
                        { "started", false }, { "memoryInsufficient", true }, { "reason", memory.Reason },
                        { "minimumMemoryMb", memory.MinimumMb }, { "safeMemoryMb", memory.SafeHeapMb },
                    };
            }

            LaunchPreparation.Change("account");
            LaunchPreparation.ThrowIfCancellationRequested();
            Dictionary<string, object> profile;
            {
                try { Geode.Core.Accounts.RefreshIfNeeded(activeAccount, null); }
                catch (Geode.Core.MicrosoftReauthException ex)
                {
                    return new Dictionary<string, object> { { "started", false }, { "reauthRequired", true }, { "reason", ex.Message },
                        { "accountCredential", AccountCredential(activeAccount, true) } };
                }
                LaunchPreparation.ThrowIfCancellationRequested();
                if (activeAccount.NeedsReauth)
                    return new Dictionary<string, object> { { "started", false }, { "reason", "当前账号凭据已失效，请到「账户」页重新授权" } };
                profile = Geode.Core.OfflineIdentity.LaunchProfile(activeAccount);
            }
            LaunchPreparation.ThrowIfCancellationRequested();
            if (activeAccount.Type == Geode.Core.AccountKind.Authlib)
            {
                LaunchPreparation.Change("authlib");
                var authlib = await AuthlibInjector.PrepareAsync(activeAccount.AuthServer, LaunchPreparation.Token).ConfigureAwait(false);
                profile["authlibInjectorPath"] = authlib.JarPath;
                profile["authlibApiRoot"] = authlib.ApiRoot;
                profile["authlibPrefetchedMetadata"] = authlib.PrefetchedMetadata;
            }
            LaunchPreparation.ThrowIfCancellationRequested();
            var inspection = await Task.Run(
                () => Installer.CheckAsync(id, s, Ctx, LaunchPreparation.Report, LaunchPreparation.Token),
                LaunchPreparation.Token).ConfigureAwait(false);
            LaunchPreparation.ThrowIfCancellationRequested();
            var loaderIdentity = new LocalVersionIdentity.Reader(s).Read(id);
            var fabricInstance = launchInstance ?? (loaderIdentity.Loader == "fabric"
                ? new InstanceRecord { Id = id, Mc = loaderIdentity.Mc, Loader = loaderIdentity.Loader, LoaderVersion = loaderIdentity.LoaderVersion }
                : null);
            bool loaderNeedsRepair = InstanceService.NeedsFabricProfileRepair(fabricInstance, inspection);
            bool forgeClientNeedsRepair = (loaderIdentity.Loader == "forge" || loaderIdentity.Loader == "neoforge")
                && Geode.Core.ForgeInstaller.FindClientToRepair(loaderIdentity.Mc, loaderIdentity.LoaderVersion, loaderIdentity.Loader == "neoforge", id) != null;
            bool baseNeedsRepair = Json.Long(inspection["missing"]) > 0 || loaderNeedsRepair;
            bool neoRuntimeNeedsRepair = loaderIdentity.Loader == "neoforge" && Json.Bool(Json.Pick(inspection, "neoForgeRuntimeMissing"));
            if (baseNeedsRepair || forgeClientNeedsRepair || neoRuntimeNeedsRepair)
            {
                LaunchPreparation.ThrowIfCancellationRequested();
                if (Tasks.Current.State == "running")
                    return new Dictionary<string, object> { ["started"] = false, ["reason"] = "此实例缺少启动文件，需等下载完成后再启动以自动修复" };
                LaunchPreparation.Change("repairing");
                var repairResult = await Tasks.Run("repair", id, async tick =>
                {
                    tick(new InstallProgress { Phase = "补全缺失启动文件" });
                    if (loaderNeedsRepair)
                    {
                        tick(new InstallProgress { Phase = "修复 Fabric 实例的加载器配置" });
                        await InstanceService.RepairFabricInstanceAsync(fabricInstance, s, Tasks.Token).ConfigureAwait(false);
                    }
                    var repaired = baseNeedsRepair
                        ? await Installer.RepairLaunchFilesAsync(id, s, Ctx, tick).ConfigureAwait(false)
                        : new Dictionary<string, object>();
                    if (forgeClientNeedsRepair)
                    {
                        tick(new InstallProgress { Phase = "重建缺失或损坏的 Forge / NeoForge 客户端核心" });
                        var token = Tasks.Token;
                        await Task.Run(() => InstanceService.RepairForgeClient(id, loaderIdentity, token), token).ConfigureAwait(false);
                    }
                    if (neoRuntimeNeedsRepair)
                    {
                        tick(new InstallProgress { Phase = "补齐 NeoForge 运行组件" });
                        var command = await Launcher.BuildInstallCheckAsync(id, s, Ctx).ConfigureAwait(false);
                        Geode.Core.ForgeInstaller.EnsureNeoForgeRuntime(command, Store.LibrariesDir(s), loaderIdentity.Loader, Tasks.Token, null);
                    }
                    tick(new InstallProgress { Phase = "复检启动文件" });
                    var verified = await Installer.CheckAsync(id, s, Ctx, null, Tasks.Token).ConfigureAwait(false);
                    if (Json.Long(Json.Pick(verified, "missing")) > 0 || (forgeClientNeedsRepair &&
                        Geode.Core.ForgeInstaller.FindClientToRepair(loaderIdentity.Mc, loaderIdentity.LoaderVersion, loaderIdentity.Loader == "neoforge", id) != null))
                        throw new InvalidDataException("补全后仍有启动文件缺失或损坏，已停止启动");
                    if (neoRuntimeNeedsRepair && Json.Bool(Json.Pick(verified, "neoForgeRuntimeMissing")))
                        throw new InvalidDataException("NeoForge 运行组件补全后仍缺失，已停止启动");
                    if (loaderNeedsRepair && InstanceService.NeedsFabricProfileRepair(fabricInstance, verified))
                        throw new InvalidDataException("Fabric 加载器配置修复后仍不一致，已停止自动修复");
                    return repaired;
                }, null, Store.VersionDir(s, id), taskGameDir: Store.McDir, launchToken: LaunchPreparation.Token).ConfigureAwait(false);
                LaunchPreparation.ThrowIfCancellationRequested();
                if (repairResult.State != "done")
                    return new Dictionary<string, object>
                    {
                        { "started", false },
                        { "reason", repairResult.State == "cancelled" ? "已取消文件补全" : "启动文件补全失败：" + repairResult.Error }
                    };
            }
            LaunchPreparation.ThrowIfCancellationRequested();
            LaunchPreparation.Change("starting");
            var vr = await McVersion.ResolveAsync(id).ConfigureAwait(false);
            LaunchPreparation.ThrowIfCancellationRequested();
            string mc = Java.ResolveLaunchMinecraft(vr, loaderIdentity.Mc);
            int need = Java.RequiredLaunchMajor(vr.Data, mc);
            int maximumJava = Java.MaximumLaunchMajor(vr.Data, need, mc);
            string javaRequirement = Java.LaunchMajorLabel(need, maximumJava);
            string manualJavaPath = launchInstance?.JavaPath;
            bool useManualJava = !string.IsNullOrWhiteSpace(manualJavaPath);
            var manualJava = useManualJava ? Geode.Core.Java.Probe(manualJavaPath) : null;
            if (useManualJava && manualJava == null)
            {
                return new Dictionary<string, object> { { "started", false }, { "reason", "实例指定的 Java 不存在或无法运行。请在实例设置中选择有效的 Java 后重试。" } };
            }
            JavaInfo java;
            try
            {
                java = manualJava == null
                    ? Java.Detect(null, need, maximumJava)
                    : new JavaInfo { Cmd = manualJava.Path, Version = manualJava.Version, Major = manualJava.Major };
            }
            catch (InvalidOperationException ex)
            {
                if (ex.Message.IndexOf("Java", StringComparison.OrdinalIgnoreCase) < 0) throw;
                return new Dictionary<string, object>
                {
                    { "started", false }, { "reason", ex.Message }, { "javaRequirement", true },
                    { "requiredJavaMajor", need }, { "maximumJavaMajor", maximumJava == int.MaxValue ? 0 : maximumJava },
                    { "availableJavaMajor", HighestDetectedJavaMajor() },
                    { "selectedJavaMajor", manualJava?.Major ?? 0 },
                };
            }
            if (string.IsNullOrEmpty(java.Cmd))
                return new Dictionary<string, object>
                {
                    { "started", false },
                    { "reason", "此实例需要 " + javaRequirement + "，但未检测到兼容的 Java。" },
                    { "javaRequirement", true }, { "requiredJavaMajor", need },
                    { "maximumJavaMajor", maximumJava == int.MaxValue ? 0 : maximumJava },
                    { "availableJavaMajor", HighestDetectedJavaMajor() }, { "selectedJavaMajor", 0 },
                };
            bool versionMismatch = java.Major < need || java.Major > maximumJava;
            string mismatchKey = versionMismatch && !string.IsNullOrWhiteSpace(manualJavaPath)
                ? JavaMismatchKey(id, Store.McDir, manualJavaPath, java, need, maximumJava) : null;
            bool acknowledgedMismatch = !string.IsNullOrEmpty(mismatchKey)
                && string.Equals(javaMismatchKey, mismatchKey, StringComparison.Ordinal);
            if (versionMismatch && !acknowledgedMismatch)
                return new Dictionary<string, object>
                {
                    { "started", false }, { "reason", "此实例需要 " + javaRequirement + "，当前选中的是 Java " + java.Major + "。" },
                    { "javaRequirement", true }, { "requiredJavaMajor", need },
                    { "maximumJavaMajor", maximumJava == int.MaxValue ? 0 : maximumJava },
                    { "availableJavaMajor", HighestDetectedJavaMajor() },
                    { "selectedJavaMajor", string.IsNullOrWhiteSpace(manualJavaPath) ? 0 : java.Major },
                    { "manualJavaMismatch", !string.IsNullOrEmpty(mismatchKey) }, { "javaMismatchKey", mismatchKey ?? "" },
                };

            // Fabric's first-launch remapper opens JARs through the jar: NIO provider.
            // A jlink-trimmed Java can report a valid version while omitting jdk.zipfs.
            if (string.Equals(loaderIdentity.Loader, "fabric", StringComparison.OrdinalIgnoreCase) && java.Major >= 9)
            {
                bool? hasZipFs = Geode.Core.Java.HasModule(java.Cmd, java.Major, "jdk.zipfs");
                if (hasZipFs == false)
                {
                    Geode.Core.JavaInfo alternative = null;
                    foreach (var candidate in Geode.Core.Java.GetDetected()
                        .Where(j => j.Major >= need && j.Major <= maximumJava
                            && !string.Equals(j.Path, java.Cmd, StringComparison.OrdinalIgnoreCase))
                        .OrderBy(j => j.Major).ThenByDescending(j => j.Is64Bit))
                    {
                        if (Geode.Core.Java.HasModule(candidate.Path, candidate.Major, "jdk.zipfs") == true)
                        { alternative = candidate; break; }
                    }
                    if (alternative == null)
                    {
                        string reason = "Fabric 首次重映射需要 Java 的 jdk.zipfs（jar: 文件系统）模块；当前所选 Java "
                            + java.Major + " 是不含该模块的裁剪运行时，且未检测到可替换的完整 Java。请安装或选择包含 jdk.zipfs 的完整 Java "
                            + need + " 运行时后重试。";
                        Geode.Core.Log.Error(reason);
                        return new Dictionary<string, object>
                        {
                            { "started", false }, { "reason", reason }, { "javaRequirement", true },
                            { "requiredJavaMajor", need }, { "maximumJavaMajor", maximumJava == int.MaxValue ? 0 : maximumJava },
                            { "availableJavaMajor", HighestDetectedJavaMajor() }, { "selectedJavaMajor", java.Major },
                        };
                    }
                    Geode.Core.Log.Warn("所选 Java 缺少 jdk.zipfs，Fabric 初始化需要该模块；本次启动改用 Java "
                        + alternative.Major + "：" + alternative.Path);
                    java = new JavaInfo { Cmd = alternative.Path, Version = alternative.Version, Major = alternative.Major };
                }
                else if (hasZipFs == null)
                    Geode.Core.Log.Warn("无法确认所选 Java 是否包含 jdk.zipfs；继续启动，若 Fabric 报 Provider \"jar\" not found，请更换为完整 Java 运行时");
            }
            Geode.Core.Log.Info("启动 Java 选择：" + id + "；要求=" + javaRequirement
                + "；实际=" + java.Version + "；路径=" + java.Cmd);
            LaunchPreparation.ThrowIfCancellationRequested();
            var cmd = await Launcher.BuildAsync(id, s, Ctx, profile).ConfigureAwait(false);
            LaunchPreparation.ThrowIfCancellationRequested();
            var dependencyResult = await Task.Run(() => LaunchDependencies.EnsureAsync(cmd, Store.LibrariesDir(s),
                loaderIdentity.Loader, LaunchPreparation.Token, () => LaunchPreparation.Change("repairing")),
                LaunchPreparation.Token).ConfigureAwait(false);
            if (dependencyResult != null)
                return new Dictionary<string, object> { { "started", false }, { "reason", dependencyResult } };
            LaunchPreparation.Change("starting");

            // 只在实际启动路径执行；SelfCheck 只调用 BuildAsync，不会触发系统清理。
            Dictionary<string, object> cleanupView = null;
            bool cleanupEnabled = s.MemoryOptimize;
            try
            {
                // 文件检查可能耗时很长；以真正准备执行清理时的开关为准。
                lock (SettingsUpdateGate) cleanupEnabled = Store.LoadSettings().MemoryOptimize;
                if (cleanupEnabled) LaunchPreparation.Change("memoryCleanup");
                var cleanup = await SystemMemoryCleanup.RunAsync(cleanupEnabled).ConfigureAwait(false);
                LaunchPreparation.ThrowIfCancellationRequested();
                cleanupView = cleanup.ToJson();
                if (cleanup.Enabled) LogMemoryCleanup("启动前内存清理", cleanup);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                // 清理失败绝不能阻断游戏启动。
                cleanupView = new Dictionary<string, object>
                {
                    { "enabled", cleanupEnabled },
                    { "attempted", false },
                    { "success", false },
                    { "status", "failed" },
                    { "message", "系统内存清理失败：" + ex.Message },
                };
            }

            if (!LaunchPreparation.TryBeginProcessStart())
                throw new OperationCanceledException("启动已取消");
            var game = Launcher.Start(java.Cmd, cmd, s);
            // 只更新最后启动版本，避免把等待 UAC 时保存的设置覆盖为旧快照。
            try { SaveSettings(new Dictionary<string, object> { { "lastVersion", id } }); }
            catch (Exception ex) { Geode.Core.Log.Warn("无法保存最后启动版本：" + ex.Message); }
            return new Dictionary<string, object>
            {
                { "started", true },
                { "pid", game.Pid },
                { "logPath", game.LogPath },
                { "memoryCleanup", cleanupView },
                { "accountCredential", AccountCredential(activeAccount) },
            };
        }

        public static object Stop(string id)
        {
            lock (Launcher.Running)
            {
                RunningGame g = Launcher.Running.Values.FirstOrDefault(r => r.Version == id
                    && string.Equals(r.GameDir, Store.McDir, StringComparison.OrdinalIgnoreCase));
                if (g == null) return new Dictionary<string, object> { { "stopped", false } };
                g.StopRequested = true;
                try { g.Process.Kill(); } catch { }
                return new Dictionary<string, object> { { "stopped", true } };
            }
        }

        public static object Log(string id)
        {
            lock (Launcher.Running)
            {
                RunningGame g = Launcher.Running.Values.FirstOrDefault(r => r.Version == id
                    && string.Equals(r.GameDir, Store.McDir, StringComparison.OrdinalIgnoreCase));
                if (g == null) return new Dictionary<string, object> { { "text", "(无运行日志)" } };
                lock (g.Tail) return new Dictionary<string, object> { { "text", string.Join("\n", g.Tail) } };
            }
        }

        // ===== 账号管理 API =====
        private static readonly Geode.Core.MicrosoftLoginSessions MsSessions = new Geode.Core.MicrosoftLoginSessions();
        // 授权目的在创建设备码时确定。基岩版会话不能在 Java 登录接口兑换，反之亦然。
        private static readonly Geode.Core.MicrosoftLoginSessions XboxSessions = new Geode.Core.MicrosoftLoginSessions();

        private static Geode.Core.Account FindAccount(Dictionary<string, object> body)
        {
            string id = Json.Str(body != null && body.ContainsKey("id") ? body["id"] : null);
            if (string.IsNullOrEmpty(id)) throw new InvalidOperationException("缺少账号 ID");
            var account = Geode.Core.Accounts.Find(id);
            if (account == null) throw new InvalidOperationException("账号不存在或已被删除");
            return account;
        }

        public static object AccountSnapshot()
        {
            var current = Geode.Core.Accounts.Current;
            return new Dictionary<string, object>
            {
                { "accounts", Geode.Core.Accounts.PublicList() },
                { "current", current == null ? null : current.ToJson() },
            };
        }

        public static object AccountsList() { return AccountSnapshot(); }

        private static object AccountCredential(Geode.Core.Account account, bool reauthRequired = false)
            => new Dictionary<string, object> { { "id", account.Id }, { "expiresAt", (double)account.ExpiresAtUnix },
                { "credentialStatus", reauthRequired ? "reauth-required" : account.CredentialStatus } };

        public static object AddOfflineAccount(Dictionary<string, object> body)
        {
            string name = Json.Str(body != null && body.ContainsKey("name") ? body["name"] : null);
            string error = Geode.Core.Accounts.ValidateName(name);
            if (error != null) throw new InvalidOperationException(error);
            name = name.Trim();
            var existing = Geode.Core.Accounts.All.FirstOrDefault(a =>
                a.Type == Geode.Core.AccountKind.Offline &&
                string.Equals(a.Name, name, StringComparison.Ordinal));
            if (existing != null) throw new InvalidOperationException("这个离线账号已经存在");
            var account = Geode.Core.Accounts.CreateOffline(name);
            account.LastLoginUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            Geode.Core.Accounts.Upsert(account);
            SyncOfflineName(account);
            return AccountSnapshot();
        }

        public static object ActivateAccount(Dictionary<string, object> body)
        {
            var account = FindAccount(body);
            try { Geode.Core.Accounts.RefreshIfNeeded(account, null); }
            catch (Geode.Core.MicrosoftReauthException ex)
            {
                return new Dictionary<string, object> { { "reauthRequired", true }, { "message", ex.Message },
                    { "accountCredential", AccountCredential(account, true) } };
            }
            if (account.NeedsReauth) throw new InvalidOperationException("账号凭据已失效，请重新授权或登录");
            account.LastLoginUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            Geode.Core.Accounts.Upsert(account);
            SyncOfflineName(account);
            return AccountSnapshot();
        }

        public static object DeleteAccount(Dictionary<string, object> body)
        {
            var account = FindAccount(body);
            bool wasCurrent = Geode.Core.Accounts.Current != null && Geode.Core.Accounts.Current.Id == account.Id;
            if (!Geode.Core.Accounts.Remove(account.Id)) throw new InvalidOperationException("账号不存在或已被删除");
            if (wasCurrent && account.Type == Geode.Core.AccountKind.Offline)
            {
                var settings = Store.LoadSettings();
                settings.PlayerName = "Steve";
                Store.SaveSettings(settings);
            }
            return new Dictionary<string, object>
            {
                { "deleted", true },
                { "wasCurrent", wasCurrent },
                { "accounts", Geode.Core.Accounts.PublicList() },
                { "current", Geode.Core.Accounts.Current == null ? null : Geode.Core.Accounts.Current.ToJson() },
            };
        }

        public static object StartMicrosoftLogin()
            => BeginMicrosoftLogin(Geode.Core.MicrosoftAuth.Start());

        private static object BeginMicrosoftLogin(Geode.Core.MicrosoftAuth.DeviceCode device)
        {
            string session = (device.XboxOnly ? XboxSessions : MsSessions).Add(device);
            return new Dictionary<string, object>
            {
                { "session", session },
                { "userCode", device.UserCode },
                { "verificationUri", device.VerificationUri },
                { "interval", device.Interval },
                { "expiresIn", device.ExpiresIn },
            };
        }

        public static object PollMicrosoftLogin(Dictionary<string, object> body)
        {
            string session = Json.Str(body != null && body.ContainsKey("session") ? body["session"] : null);
            try
            {
                return MsSessions.Poll(session, account =>
                {
                    account.DisplayName = string.IsNullOrEmpty(account.DisplayName) ? account.Name : account.DisplayName;
                    account.LastLoginUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                    Geode.Core.Accounts.Upsert(account);
                    return AccountSnapshot();
                });
            }
            catch (Geode.Core.MicrosoftReauthException ex)
            {
                return new Dictionary<string, object> { { "reauthRequired", true }, { "message", ex.Message } };
            }
            catch (Geode.Core.MinecraftProfileMissingException ex)
            {
                return new Dictionary<string, object>
                {
                    { "profileMissing", true },
                    { "message", ex.Message },
                    { "profileUrl", "https://www.minecraft.net/en-us/msaprofile" }
                };
            }
        }

        private static object CancelMicrosoftLogin(Dictionary<string, object> body, Geode.Core.MicrosoftLoginSessions sessions)
        {
            string session = Json.Str(Json.Pick(body, "session"));
            return new Dictionary<string, object> { { "cancelled", sessions.Cancel(session) } };
        }

        private static async Task<object> OpenMicrosoftLogin(Dictionary<string, object> body, Geode.Core.MicrosoftLoginSessions sessions)
        {
            string session = Json.Str(Json.Pick(body, "session"));
            string url = sessions.VerificationUri(session);
            try { await FolderAccess.OpenUrlAsync(url).ConfigureAwait(false); }
            catch { throw new InvalidOperationException("无法打开 Microsoft 授权页，请手动在浏览器打开。"); }
            return new Dictionary<string, object> { { "ok", true } };
        }

        public static object LoginThirdParty(Dictionary<string, object> body)
        {
            string authServer = Json.Str(body != null && body.ContainsKey("authServer") ? body["authServer"] : null, "https://littleskin.cn/api/yggdrasil");
            string username = Json.Str(body != null && body.ContainsKey("username") ? body["username"] : null);
            string password = Json.Str(body != null && body.ContainsKey("password") ? body["password"] : null);
            if (string.IsNullOrWhiteSpace(username) || string.IsNullOrEmpty(password))
                throw new InvalidOperationException("请输入第三方账号和密码");
            var login = Geode.Core.AuthlibAuth.Login(authServer, username.Trim(), password);
            if (login.Account == null)
                return new Dictionary<string, object>
                {
                    { "requiresProfileSelection", true }, { "session", login.Session },
                    { "profiles", login.Profiles.Select(profile => (object)profile.ToJson()).ToList() }
                };
            return SaveThirdPartyAccount(login.Account);
        }

        public static object SelectThirdPartyProfile(Dictionary<string, object> body)
        {
            string session = Json.Str(body != null && body.ContainsKey("session") ? body["session"] : null);
            string profileId = Json.Str(body != null && body.ContainsKey("profileId") ? body["profileId"] : null);
            var account = Geode.Core.AuthlibAuth.SelectProfile(session, profileId);
            return SaveThirdPartyAccount(account);
        }

        public static object CancelThirdPartyLogin(Dictionary<string, object> body)
        {
            string session = Json.Str(body != null && body.ContainsKey("session") ? body["session"] : null);
            return new Dictionary<string, object> { { "cancelled", Geode.Core.AuthlibAuth.CancelLogin(session) } };
        }

        private static object SaveThirdPartyAccount(Geode.Core.Account account)
        {
            // 只保留玩家角色名作为显示名，不把登录邮箱复制到账号资料中。
            account.DisplayName = account.Name;
            account.LastLoginUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            Geode.Core.Accounts.Upsert(account);
            return AccountSnapshot();
        }

        public static object AccountAvatar(Dictionary<string, string> query)
        {
            string id = query.ContainsKey("id") ? query["id"] : "";
            var account = Geode.Core.Accounts.Find(id);
            if (account == null) return new Dictionary<string, object> { { "data", "" } };
            try
            {
                bool slim = string.Equals(account.SkinModel, "slim", StringComparison.OrdinalIgnoreCase);
                Bitmap face = account.Type == Geode.Core.AccountKind.Offline
                    ? (OfflineAccountSkin.Face(account) ?? Geode.Core.Skins.DefaultFace(slim))
                    : Geode.Core.Skins.Face(account);
                bool fallback = face == null;
                if (fallback) face = Geode.Core.Skins.DefaultFace(slim);
                if (face == null) return new Dictionary<string, object> { { "data", "" }, { "fallback", true } };
                using (var ms = new MemoryStream())
                {
                    face.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
                    return new Dictionary<string, object>
                    {
                        { "data", "data:image/png;base64," + Convert.ToBase64String(ms.ToArray()) },
                        { "fallback", fallback }
                    };
                }
            }
            catch { return new Dictionary<string, object> { { "data", "" } }; }
        }

        // ===== Minecraft 正版皮肤 / 披风 =====
        private static Geode.Core.Account RequireMicrosoftAccount(Dictionary<string, object> body)
        {
            var account = FindAccount(body);
            if (account.Type != Geode.Core.AccountKind.Microsoft)
                throw new InvalidOperationException("只有正版 Microsoft 账号支持皮肤和披风管理");
            Geode.Core.Accounts.RefreshIfNeeded(account, null);
            if (account.NeedsReauth) throw new InvalidOperationException("正版账号凭据已失效，请重新授权");
            return account;
        }

        private static string JsonField(Dictionary<string, object> data, string key, string fallback = "")
        {
            return data != null && data.ContainsKey(key) ? Json.Str(data[key], fallback) : fallback;
        }

        private static object JsonMember(Dictionary<string, object> data, string key)
        {
            return data != null && data.ContainsKey(key) ? data[key] : null;
        }

        private static string NormalizeMinecraftCapeTextureUrl(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return "";
            Uri uri;
            if (!Uri.TryCreate(value, UriKind.Absolute, out uri)
                || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
                || !string.Equals(uri.Host, "textures.minecraft.net", StringComparison.OrdinalIgnoreCase)
                || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment)) return "";
            const string prefix = "/texture/";
            if (!uri.AbsolutePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return "";
            string textureId = uri.AbsolutePath.Substring(prefix.Length);
            if (textureId.Length != 64 || textureId.Any(c => !Uri.IsHexDigit(c))) return "";
            return "https://textures.minecraft.net/texture/" + textureId.ToLowerInvariant();
        }

        private static void AddCapeEntries(List<object> capes, object root)
        {
            if (root == null) return;
            var rootObj = Json.Obj(root);
            object listRoot = rootObj != null && rootObj.ContainsKey("capes") ? rootObj["capes"] : root;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (object existing in capes)
            {
                var existingObj = Json.Obj(existing);
                if (existingObj != null) seen.Add(JsonField(existingObj, "id"));
            }
            foreach (object raw in Json.Arr(listRoot))
            {
                var d = Json.Obj(raw);
                if (d == null) continue;
                string id = JsonField(d, "id");
                if (string.IsNullOrEmpty(id) || !seen.Add(id)) continue;
                capes.Add(new Dictionary<string, object>
                {
                    { "id", id },
                    { "state", JsonField(d, "state") },
                    // Use the official texture URL (HTTPS only); the UI turns the cape's
                    // front-face UV region into the same portrait-style thumbnail as minecraft.net.
                    { "url", NormalizeMinecraftCapeTextureUrl(JsonField(d, "url")) },
                    // 披风接口部分版本只返回 alias，留空时前端显示“官方披风”
                    { "alias", JsonField(d, "alias", "官方披风") },
                });
            }
        }

        private static Dictionary<string, object> FetchMinecraftProfile(Geode.Core.Account account, bool updateSkin)
        {
            var resp = Geode.Core.HttpApi.Get("https://api.minecraftservices.com/minecraft/profile", account.AccessToken);
            if (!resp.Ok || resp.Json == null)
            {
                string message = resp.Json == null ? null : JsonField(resp.Json, "errorMessage");
                throw new InvalidOperationException(string.IsNullOrEmpty(message) ? "获取 Minecraft 档案失败" : message);
            }
            if (updateSkin) Geode.Core.MicrosoftAuth.UpdateSkinFromProfile(account, resp.Json);
            var skins = new List<object>();
            foreach (object raw in Json.Arr(JsonMember(resp.Json, "skins")))
            {
                var d = Json.Obj(raw);
                if (d == null) continue;
                skins.Add(new Dictionary<string, object>
                {
                    { "id", JsonField(d, "id") },
                    { "state", JsonField(d, "state") },
                    { "url", JsonField(d, "url") },
                    { "variant", JsonField(d, "variant", "classic") },
                });
            }
            var capes = new List<object>();
            // 1) 新版本 profile 里可能直接带 capes
            AddCapeEntries(capes, JsonMember(resp.Json, "capes"));
            // 2) 兼容 profile 不返回 capes 的账号：单独的披风列表接口
            try
            {
                var capeResp = Geode.Core.HttpApi.Get("https://api.minecraftservices.com/minecraft/profile/capes", account.AccessToken);
                if (capeResp.Ok && !string.IsNullOrEmpty(capeResp.Body))
                    AddCapeEntries(capes, Json.Parse(capeResp.Body));
            }
            catch { /* 披风接口不可用时保留 profile 中的结果 */ }
            return new Dictionary<string, object>
            {
                { "id", JsonField(resp.Json, "id") },
                { "name", JsonField(resp.Json, "name", account.Name) },
                { "skins", skins.ToArray() },
                { "capes", capes.ToArray() },
            };
        }

        private static Dictionary<string, object> MinecraftProfileResult(Geode.Core.Account account, bool updateSkin = false)
        {
            var profile = FetchMinecraftProfile(account, updateSkin);
            return new Dictionary<string, object>
            {
                { "account", account.ToJson() },
                { "profile", profile },
            };
        }

        private static void AddSkinLibraryResult(Dictionary<string, object> result, MinecraftSkinLibrary library,
            string activeId, string warning)
        {
            try
            {
                result["skinLibrary"] = library.List().Select(entry => new Dictionary<string, object>
                {
                    { "id", entry.Id }, { "name", entry.Name }, { "variant", entry.Variant },
                    { "preview", entry.Preview }, { "active", entry.Id == activeId },
                }).ToArray();
            }
            catch { if (string.IsNullOrEmpty(warning)) warning = "无法读取本地皮肤库，请检查 PEL 目录权限。"; }
            if (!string.IsNullOrEmpty(warning)) result["skinLibraryWarning"] = warning;
        }

        public static object MinecraftProfile(Dictionary<string, string> query)
        {
            var account = RequireMicrosoftAccount(query.ContainsKey("id")
                ? new Dictionary<string, object> { { "id", query["id"] } } : null);
            var library = new MinecraftSkinLibrary(account.Uuid);
            lock (library.Gate)
            {
                var result = MinecraftProfileResult(account);
                MinecraftSkinLibrary.Entry active = null;
                string warning = "";
                try { active = library.Capture(account.Uuid, Json.Obj(result["profile"])); }
                catch { warning = "暂时无法导入当前皮肤，仍可使用已保存的皮肤；可刷新后重试。"; }
                AddSkinLibraryResult(result, library, active == null ? "" : active.Id, warning);
                return result;
            }
        }

        public static object UploadMinecraftSkin(Dictionary<string, object> body)
        {
            var account = RequireMicrosoftAccount(body);
            string data = JsonField(body, "data", "");
            int comma = data.IndexOf(',');
            if (comma >= 0) data = data.Substring(comma + 1);
            if (data.Length > ((MinecraftSkinLibrary.MaxSkinBytes + 2) / 3) * 4)
                throw new InvalidOperationException("皮肤文件不能超过 8 MB");
            byte[] bytes;
            try { bytes = Convert.FromBase64String(data); }
            catch (FormatException) { throw new InvalidOperationException("皮肤文件不是有效的 Base64 数据"); }
            string preview = MinecraftSkinLibrary.MakePreview(bytes);
            string variant = MinecraftSkinLibrary.Variant(JsonField(body, "variant"));
            string fileName = Path.GetFileName(JsonField(body, "fileName", "skin.png"));
            if (string.IsNullOrWhiteSpace(fileName)) fileName = "skin.png";
            var library = new MinecraftSkinLibrary(account.Uuid);
            lock (library.Gate)
                return ApplyMinecraftSkin(account, library, bytes, fileName, variant, preview, true);
        }

        public static object InstallCatalogueSkin(Dictionary<string, object> body)
        {
            var account = FindAccount(body);
            if (account.Type == Geode.Core.AccountKind.Authlib)
                throw new InvalidOperationException("不支持第三方账号安装皮肤");
            if (account.Type == Geode.Core.AccountKind.Microsoft)
                return UploadMinecraftSkin(body);
            string data = JsonField(body, "data");
            int comma = data.IndexOf(',');
            if (comma >= 0) data = data.Substring(comma + 1);
            if (data.Length > ((MinecraftSkinLibrary.MaxSkinBytes + 2) / 3) * 4)
                throw new InvalidOperationException("皮肤文件过大");
            byte[] bytes;
            try { bytes = Convert.FromBase64String(data); }
            catch (FormatException) { throw new InvalidOperationException("皮肤数据无效"); }
            MinecraftSkinLibrary.MakePreview(bytes);
            OfflineAccountSkin.Save(account, bytes);
            account.SkinModel = MinecraftSkinLibrary.Variant(JsonField(body, "variant"));
            Geode.Core.Accounts.Save();
            return AccountSnapshot();
        }

        public static object SwitchMinecraftSkin(Dictionary<string, object> body)
        {
            var account = RequireMicrosoftAccount(body);
            var library = new MinecraftSkinLibrary(account.Uuid);
            lock (library.Gate)
            {
                byte[] bytes;
                var entry = library.Get(JsonField(body, "skinId"), out bytes);
                // 本地文件名仅用于展示；切换时无需将它提供给 Minecraft。
                return ApplyMinecraftSkin(account, library, bytes, "skin.png", entry.Variant, entry.Preview, false);
            }
        }

        private static object ApplyMinecraftSkin(Geode.Core.Account account, MinecraftSkinLibrary library,
            byte[] bytes, string fileName, string variant, string preview, bool newUpload)
        {
            var resp = Geode.Core.HttpApi.PostMultipart(
                "https://api.minecraftservices.com/minecraft/profile/skins",
                bytes, fileName, variant, account.AccessToken);
            if (!resp.Ok)
            {
                string message = resp.Json == null ? null : Json.Str(resp.Json, "errorMessage");
                throw new InvalidOperationException(string.IsNullOrEmpty(message) ? "皮肤应用失败：" + resp.Status : message);
            }

            string confirmedVariant;
            string texture = MinecraftSkinLibrary.ActiveTexture(account.Uuid, resp.Json, out confirmedVariant);
            account.MinecraftSkinUrl = texture;
            account.SkinModel = variant;
            var result = new Dictionary<string, object>();
            string warning = "";
            if (texture.Length == 0)
            {
                try
                {
                    var profile = FetchMinecraftProfile(account, true);
                    result["profile"] = profile;
                    texture = MinecraftSkinLibrary.ActiveTexture(account.Uuid, profile, out confirmedVariant);
                }
                catch { warning = "皮肤已应用，暂时无法刷新正版档案。"; }
            }
            MinecraftSkinLibrary.Entry entry = null;
            try
            {
                entry = library.Save(bytes, variant, newUpload ? fileName : "", preview,
                    variant == confirmedVariant ? texture : "");
            }
            catch { warning = "皮肤已应用，但无法保存到本地皮肤库，请检查 PEL 目录权限。"; }
            try { Geode.Core.Accounts.Save(); }
            catch { if (warning.Length == 0) warning = "皮肤已应用，但无法更新本地账号数据。"; }
            Geode.Core.Skins.Invalidate(account.Uuid);
            result["account"] = account.ToJson();
            AddSkinLibraryResult(result, library, entry == null ? "" : entry.Id, warning);
            return result;
        }

        public static object SetMinecraftCape(Dictionary<string, object> body)
        {
            var account = RequireMicrosoftAccount(body);
            string capeId = Json.Str(body != null && body.ContainsKey("capeId") ? body["capeId"] : null);
            Geode.Core.HttpApi.Response resp = string.IsNullOrEmpty(capeId)
                ? Geode.Core.HttpApi.Delete("https://api.minecraftservices.com/minecraft/profile/capes/active", account.AccessToken)
                : Geode.Core.HttpApi.PutJson("https://api.minecraftservices.com/minecraft/profile/capes/active",
                    new Dictionary<string, object> { { "capeId", capeId } }, account.AccessToken);
            if (!resp.Ok)
            {
                string message = resp.Json == null ? null : Json.Str(resp.Json, "errorMessage");
                throw new InvalidOperationException(string.IsNullOrEmpty(message) ? "披风设置失败：" + resp.Status : message);
            }
            return MinecraftProfileResult(account);
        }

        public static object RefreshAccount(Dictionary<string, object> body)
        {
            var account = FindAccount(body);
            bool alreadyAuthorized = !account.NeedsReauth && account.ExpiresAtUnix > 0;
            Geode.Core.Accounts.RefreshIfNeeded(account, null);
            Dictionary<string, object> profile;
            if (account.Type == Geode.Core.AccountKind.Microsoft && alreadyAuthorized
                && Geode.Core.MicrosoftAuth.TryFetchSkinProfile(account, out profile))
            {
                Geode.Core.MicrosoftAuth.UpdateSkinFromProfile(account, profile);
                Geode.Core.Accounts.Save();
            }
            Geode.Core.Skins.Invalidate(account.Uuid);
            return AccountSnapshot();
        }

        private static void SyncOfflineName(Geode.Core.Account account)
        {
            if (account == null || account.Type != Geode.Core.AccountKind.Offline) return;
            var s = Store.LoadSettings();
            s.PlayerName = account.Name;
            Store.SaveSettings(s);
        }

        public static async Task<object> OpenExternal(Dictionary<string, object> body)
        {
            string url = Json.Str(body != null && body.ContainsKey("url") ? body["url"] : null);
            Uri uri;
            if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out uri)
                || (uri.Scheme != "http" && uri.Scheme != "https"))
                throw new InvalidOperationException("无效的外部链接");
            try
            {
                await FolderAccess.OpenUrlAsync(uri.AbsoluteUri).ConfigureAwait(false);
                return new Dictionary<string, object> { { "ok", true } };
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException("无法打开浏览器：" + ex.Message, ex);
            }
        }

        public static object TranslateText(Dictionary<string, object> body)
        {
            string text = Json.Str(body != null && body.ContainsKey("text") ? body["text"] : null);
            return new Dictionary<string, object> { { "text", Geode.Core.Translate.ToChinese(text) } };
        }

        public static object TranslateBatch(Dictionary<string, object> body)
        {
            var input = Json.Arr(body != null && body.ContainsKey("texts") ? body["texts"] : null);
            var output = new string[input.Length];
            string kind = Json.Str(body != null && body.ContainsKey("kind") ? body["kind"] : null, "text");
            if (kind == "description")
                McimDescriptions.Fill(input, Json.Arr(Json.Pick(body, "items")), output);
            var scopes = Json.Arr(Json.Pick(body, "scopes"));
            // Only untranslated items reach the optional AI fallback.
            var groups = Enumerable.Range(0, input.Length).Where(i => output[i] == null).GroupBy(i => new
            {
                Text = Json.Str(input[i], ""),
                Scope = kind == "name" && i < scopes.Length ? Json.Str(scopes[i], "") : ""
            }).ToArray();
            Parallel.ForEach(groups, new ParallelOptions { MaxDegreeOfParallelism = 4 }, group =>
            {
                string text = group.Key.Text;
                string translated;
                try { translated = TranslateScopedItem(text, kind, group.Key.Scope); }
                catch { translated = text; }
                foreach (int i in group) output[i] = translated;
            });
            return new Dictionary<string, object> { { "texts", output } };
        }

        internal static string TranslateBatchItem(string text, string kind)
            => TranslateScopedItem(text, kind, "");

        private static string TranslateScopedItem(string text, string kind, string scope)
        {
            if (kind == "description") return Geode.Core.Translate.TranslateDescription(text);
            if (string.IsNullOrEmpty(text) || Geode.Core.Translate.HasChinese(text)) return text;
            if (!string.Equals(kind, "name", StringComparison.OrdinalIgnoreCase)) return Geode.Core.Translate.ToChinese(text);
            using (var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
            {
                string candidate = Geode.Core.Translate.TryNameCandidateAsync(text, deadline.Token, scope).GetAwaiter().GetResult();
                return string.IsNullOrWhiteSpace(candidate) ? text : candidate;
            }
        }

        private static string NormalizeStoragePath(string input)
        {
            if (string.IsNullOrWhiteSpace(input)) throw new InvalidOperationException("没有选择文件夹");
            string full = Path.GetFullPath(input.Trim());
            if (full.Length > Path.GetPathRoot(full).Length)
                full = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (!string.Equals(Path.GetFileName(full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)), ".minecraft", StringComparison.OrdinalIgnoreCase)
                && !Store.IsMinecraftRoot(full))
                full = Path.Combine(full, ".minecraft");
            VersionLifecycle.RequireLaunchPath(full);
            Directory.CreateDirectory(full);
            return full;
        }

        private static string CanonicalStoragePath(string path)
        {
            string full = Store.NormalizeMcDir(path);
            string root = Path.GetPathRoot(full) ?? "";
            return full.Length > root.Length
                ? full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                : full;
        }

        private static object StorageSnapshot()
        {
            var s = Store.LoadSettings();
            var dirs = s.GameDirs
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(x =>
                {
                    bool exists = Directory.Exists(x);
                    int instances = 0;
                    long? freeBytes = null;
                    long? totalBytes = null;
                    try
                    {
                        string versions = Path.Combine(x, "versions");
                        if (Directory.Exists(versions))
                            instances = Directory.EnumerateDirectories(versions).Count(version =>
                            {
                                string id = Path.GetFileName(version);
                                return !string.IsNullOrWhiteSpace(id) && File.Exists(Path.Combine(version, id + ".json"));
                            });
                    }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                    try
                    {
                        string root = Path.GetPathRoot(Path.GetFullPath(x));
                        if (!string.IsNullOrWhiteSpace(root))
                        {
                            var drive = new DriveInfo(root);
                            if (drive.IsReady) { freeBytes = drive.AvailableFreeSpace; totalBytes = drive.TotalSize; }
                        }
                    }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                    catch (ArgumentException) { }
                    return (object)new Dictionary<string, object>
                    {
                        { "path", x },
                        { "name", Path.GetFileName(x.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)) },
                        { "exists", exists },
                        { "isDefault", string.Equals(x, s.GameDir, StringComparison.OrdinalIgnoreCase) },
                        { "instanceCount", instances },
                        { "freeBytes", freeBytes.HasValue ? (object)freeBytes.Value : null },
                        { "totalBytes", totalBytes.HasValue ? (object)totalBytes.Value : null },
                    };
                }).ToList();
            var drives = new List<object>();
            try
            {
                foreach (var drive in DriveInfo.GetDrives())
                {
                    string name = drive.Name.TrimEnd(Path.DirectorySeparatorChar);
                    if (!string.IsNullOrWhiteSpace(name) && !drives.Contains(name)) drives.Add(name);
                }
            }
            catch { }
            return new Dictionary<string, object>
            {
                { "defaultPath", s.GameDir }, { "dirs", dirs }, { "drives", drives },
                { "cacheBytes", StorageCacheBytes() },
            };
        }

        private static long StorageCacheBytes()
        {
            var roots = new List<string> { Geode.Core.SharedObjectCache.Root };
            if (!string.IsNullOrWhiteSpace(Store.CacheDir)) roots.Add(Path.Combine(Store.CacheDir, "download-parts"));
            if (!string.IsNullOrWhiteSpace(Store.StagingDir)) roots.Add(Path.Combine(Store.StagingDir, "download-parts"));
            roots.AddRange(Store.RegisteredGameDirs(Store.LoadSettings()).Select(path => Path.Combine(path, ".pel-download-parts")));
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            long total = 0;
            foreach (string root in roots)
            {
                if (string.IsNullOrWhiteSpace(root) || !visited.Add(Path.GetFullPath(root))) continue;
                var pending = new Stack<string>();
                pending.Push(root);
                while (pending.Count > 0)
                {
                    string dir = pending.Pop();
                    try
                    {
                        if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) continue;
                        foreach (string file in Directory.EnumerateFiles(dir))
                        {
                            try
                            {
                                var info = new FileInfo(file);
                                if ((info.Attributes & FileAttributes.ReparsePoint) == 0) total = checked(total + info.Length);
                            }
                            catch (IOException) { }
                            catch (UnauthorizedAccessException) { }
                        }
                        foreach (string child in Directory.EnumerateDirectories(dir)) pending.Push(child);
                    }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }
            return total;
        }

        public static object PickStorageFolder(Dictionary<string, object> body, IWin32Window owner = null)
        {
            string initial = Json.Str(body != null && body.ContainsKey("initial") ? body["initial"] : null);
            bool search = Json.Bool(Json.Pick(body, "search"));
            using (var dialog = new System.Windows.Forms.FolderBrowserDialog
            {
                Description = search ? "选择游戏所在的上级文件夹，仅搜索此范围，不会移动游戏文件"
                    : "选择存放 .minecraft 的文件夹（若文件夹中没有 .minecraft 会自动创建）",
                ShowNewFolderButton = !search,
            })
            {
                try
                {
                    string full = string.IsNullOrWhiteSpace(initial) ? "" : Path.GetFullPath(initial);
                    if (!string.IsNullOrWhiteSpace(full) && Directory.Exists(full)) dialog.SelectedPath = full;
                }
                catch { }
                if (dialog.ShowDialog(owner) != DialogResult.OK)
                    return new Dictionary<string, object> { { "ok", false }, { "canceled", true } };
                return new Dictionary<string, object> { { "ok", true }, { "path", dialog.SelectedPath } };
            }
        }

        public static object AddStorage(Dictionary<string, object> body)
        {
            string path = NormalizeStoragePath(Json.Str(Json.Pick(body, "path")));
            lock (SettingsUpdateGate)
            {
                var s = Store.LoadSettings();
                if (!s.GameDirs.Exists(x => string.Equals(x, path, StringComparison.OrdinalIgnoreCase)))
                    s.GameDirs.Add(path);
                Store.SaveSettings(s);
                return StorageSnapshot();
            }
        }

        public static object SetDefaultStorage(Dictionary<string, object> body)
        {
            string raw = Json.Str(Json.Pick(body, "path"));
            if (string.IsNullOrWhiteSpace(raw)) throw new InvalidOperationException("请先选择游戏目录");
            lock (SettingsUpdateGate)
            {
                var settings = Store.LoadSettings();
                string path = settings.GameDirs.Find(dir => string.Equals(dir, raw, StringComparison.OrdinalIgnoreCase));
                if (path == null) throw new InvalidOperationException("该游戏目录未添加，请先添加后重试");
                VersionLifecycle.RequireLaunchPath(path);
                if (!Directory.Exists(path)) throw new InvalidOperationException("目录不存在，请先添加实际的游戏目录");
                settings.GameDir = path;
                settings.LastGameInstallDir = path;
                settings.LastModCartGameDir = path;
                Store.SaveSettings(settings);
                return StorageSnapshot();
            }
        }

        private static object ImportLauncherDirectories(Dictionary<string, object> body)
        {
            var requested = Json.Arr(body != null && body.ContainsKey("paths") ? body["paths"] : null)
                .Select(value => Json.Str(value, "")).ToList();
            // Re-detect and validate the complete selection before the first settings write.
            var paths = LauncherGameDirectoryDiscovery.ValidateImportSelection(requested, Json.Str(Json.Pick(body, "searchId")));
            return AddImportedLauncherDirectories(paths);
        }

        internal static object AddImportedLauncherDirectories(List<string> paths)
        {
            if (paths == null || paths.Count == 0) throw new InvalidOperationException("没有可导入的游戏目录");
            foreach (string path in paths)
            {
                if (!Directory.Exists(path) || !string.IsNullOrEmpty(LauncherGameDirectoryDiscovery.GameDirectoryError(path)))
                    throw new InvalidOperationException("导入前目录验证失败：" + path);
                VersionLifecycle.RequireLaunchPath(path);
            }
            lock (SettingsUpdateGate)
            {
                var settings = Store.LoadSettings();
                foreach (string path in paths)
                {
                    if (settings.GameDirs.Exists(x => string.Equals(x, path, StringComparison.OrdinalIgnoreCase)))
                        throw new InvalidOperationException("目录已添加，请重新检测：" + path);
                    settings.GameDirs.Add(path);
                }
                Store.SaveSettings(settings);
            }
            return new Dictionary<string, object>
            {
                { "importedCount", paths.Count }, { "paths", paths.ToArray() }, { "storage", StorageSnapshot() },
            };
        }

        public static object RemoveStorage(Dictionary<string, object> body)
        {
            lock (SettingsUpdateGate)
            {
                string raw = Json.Str(body != null && body.ContainsKey("path") ? body["path"] : null);
                string path = CanonicalStoragePath(raw);
                var s = Store.LoadSettings();
                if (!s.GameDirs.Exists(x => string.Equals(CanonicalStoragePath(x), path, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException("存储位置不存在或已移除");

                // Only unregister the location; the game's actual files are not deleted.
                Instances.RemoveRoot(path);
                s.GameDirs.RemoveAll(x => string.Equals(CanonicalStoragePath(x), path, StringComparison.OrdinalIgnoreCase));
                if (string.Equals(CanonicalStoragePath(s.GameDir), path, StringComparison.OrdinalIgnoreCase))
                    s.GameDir = s.GameDirs.FirstOrDefault(Directory.Exists)
                        ?? s.GameDirs.FirstOrDefault()
                        ?? Store.NormalizeMcDir(Path.Combine(Store.BaseDir, ".minecraft"));
                if (s.GameDirs.Count == 0) s.GameDirs.Add(s.GameDir);

                // A removed remembered install target must not become preferred again
                // if that same path is registered later. LoadSettings normalizes paths;
                // compare case-insensitively for Windows and tolerate malformed legacy values.
                try
                {
                    if (!string.IsNullOrWhiteSpace(s.LastGameInstallDir)
                        && string.Equals(CanonicalStoragePath(s.LastGameInstallDir), path, StringComparison.OrdinalIgnoreCase))
                        s.LastGameInstallDir = "";
                }
                catch { s.LastGameInstallDir = ""; }

                Store.SaveSettings(s);
                return StorageSnapshot();
            }
        }

        /// <summary>按 "path?query" 分发</summary>
        public static Task<object> Dispatch(string path, Dictionary<string, object> body)
            => DispatchWithProgress(path, body, null);

        internal static Task<object> DispatchWithProgress(string path, Dictionary<string, object> body, IProgress<object> progress)
        {
            if (IsContentScanRequest((path ?? "").Split('?')[0]))
                return Task.Run(() => DispatchInGameDir(path, body, Store.ResolveRequestGameDir(path, body)));
            string gameDir = Store.ResolveRequestGameDir(path, body);
            return DispatchInGameDir(path, body, gameDir, progress);
        }

        internal static bool IsContentScanRequest(string route) => route == "/api/version/contents"
            || route == "/api/version/contents/begin" || route == "/api/version/contents/page"
            || route == "/api/version/contents/release" || route == "/api/version/content/delete"
            || route == "/api/version/content/toggle-mod" || route == "/api/version/content/toggle-mods";

        private static async Task<object> DispatchInGameDir(string path, Dictionary<string, object> body, string gameDir, IProgress<object> progress = null)
        {
            using (Store.UseGameDir(gameDir))
                return await DispatchCore(path, body, progress).ConfigureAwait(false);
        }

        private static async Task<object> DispatchCore(string path, Dictionary<string, object> body, IProgress<object> progress)
        {
            var q = "";
            var idx = path.IndexOf('?');
            if (idx >= 0) { q = path.Substring(idx + 1); path = path.Substring(0, idx); }
            var query = new Dictionary<string, string>();
            foreach (var part in q.Split(new[] { '&' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var kv = part.Split('=');
                query[Uri.UnescapeDataString(kv[0])] = kv.Length > 1 ? Uri.UnescapeDataString(kv[1]) : "";
            }

            switch (path)
            {
                case "/sys/reveal": return await FolderAccess.RevealAsync(body).ConfigureAwait(false);
                case "/api/first-run/platform": return await Task.Run(RuntimeEnvironmentCheck.Platform).ConfigureAwait(false);
                case "/api/first-run/java": return await RuntimeEnvironmentCheck.JavaInventoryAsync().ConfigureAwait(false);
                case "/api/first-run/gaming-services": return await Task.Run(RuntimeEnvironmentCheck.GamingServices).ConfigureAwait(false);
                case "/api/first-run/complete": return await Task.Run(Onboarding.Complete).ConfigureAwait(false);
                case "/api/first-run/complete-shortcut":
                {
                    if (body == null || !object.Equals(Json.Pick(body, "wizardCompleted"), true)
                        || !object.Equals(Json.Pick(body, "shortcutConfirmed"), true))
                        throw new InvalidOperationException("引导未完成或未确认创建桌面快捷方式。");
                    Geode.Core.Log.Info("首次引导结束，用户已确认创建桌面快捷方式");
                    var shortcut = await DesktopShortcut.CreateAsync().ConfigureAwait(false);
                    Geode.Core.Log.Info("桌面快捷方式已确认存在");
                    return shortcut;
                }
                case "/api/launcher/update/check": return await LauncherUpdater.CheckAsync().ConfigureAwait(false);
                case "/api/launcher/update/status": return LauncherUpdater.Status();
                case "/api/launcher/update/apply": return LauncherUpdater.ApplyAndRestart();
                case "/api/launcher/update/reveal": return await LauncherUpdater.RevealStagedUpdateAsync().ConfigureAwait(false);
                case "/api/multiplayer/status": return await Task.Run(() => MultiplayerService.Status()).ConfigureAwait(false);
                case "/api/multiplayer/environment": return await Task.Run(() => MultiplayerService.EnvironmentRequest(body)).ConfigureAwait(false);
                case "/api/multiplayer/environment/prepare": return await Task.Run(() => MultiplayerService.PrepareEnvironment(body)).ConfigureAwait(false);
                case "/api/multiplayer/environment/install": return await Task.Run(() => MultiplayerService.InstallEnvironment(body)).ConfigureAwait(false);
                case "/api/multiplayer/landlord": return await Task.Run(() => MultiplayerService.Landlord(body)).ConfigureAwait(false);
                case "/api/multiplayer/landlord-audio": return await Task.Run(() => LandlordAudio.RequestAsync(Json.Str(Json.Pick(body, "action")), progress)).ConfigureAwait(false);
                case "/api/multiplayer/landlord-music": return await Task.Run(LandlordMusic.Library).ConfigureAwait(false);
                case "/api/multiplayer/host": return await Task.Run(() => MultiplayerService.Host(body)).ConfigureAwait(false);
                case "/api/multiplayer/join": return await Task.Run(() => MultiplayerService.Join(body)).ConfigureAwait(false);
                case "/api/multiplayer/transfer": return await Task.Run(() => MultiplayerService.Transfer(body)).ConfigureAwait(false);
                case "/api/multiplayer/stop": return await Task.Run(() => MultiplayerService.Stop(body)).ConfigureAwait(false);
                case "/api/multiplayer/doctor": return await Task.Run(() => MultiplayerService.Doctor(body)).ConfigureAwait(false);
                case "/api/privacy/consent":
                    if (body != null && body.ContainsKey("consent"))
                    {
                        if (!(body["consent"] is bool consent)) throw new InvalidOperationException("隐私授权必须是明确的布尔值");
                        return await Task.Run(() => PrivacyTelemetry.SetConsent(consent)).ConfigureAwait(false);
                    }
                    return await Task.Run(() => PrivacyTelemetry.Status()).ConfigureAwait(false);
                case "/api/startup/java":
                    return await Task.Run(StartupJava).ConfigureAwait(false);
                case "/api/bootstrap": return await Bootstrap().ConfigureAwait(false);
                case "/api/library/covers": return await LibraryCovers(body).ConfigureAwait(false);
                case "/api/home/music/library": return await HomeMusicCache.LibraryAsync(body != null && Json.Bool(Json.Pick(body, "force"))).ConfigureAwait(false);
                case "/api/home/music/cache-status": return HomeMusicCache.TrackCacheStatus(body);
                case "/api/home/music/delete-cache": return await HomeMusicCache.DeleteTrackCacheAsync(body).ConfigureAwait(false);
                case "/api/home/music/track-order": return await HomeMusicCache.TrackOrderAsync(body).ConfigureAwait(false);
                case "/api/home/music/asset": return await HomeMusicCache.ResolveAsync(body).ConfigureAwait(false);
                case "/api/versions/snapshot": return await Task.Run(() => VersionSnapshot()).ConfigureAwait(false);
                case "/api/catalog": return await Catalog(query.ContainsKey("all") && query["all"] == "1").ConfigureAwait(false);
                case "/api/bedrock/catalog": return await Task.Run(() => BedrockCatalog(query.ContainsKey("force") && query["force"] == "1")).ConfigureAwait(false);
                case "/api/bedrock/status": return await Task.Run(() => BedrockStatus(query.ContainsKey("force") && query["force"] == "1")).ConfigureAwait(false);
                case "/api/bedrock/diagnose": return await Task.Run(() => BedrockDeploymentDiagnostics.Inspect(body)).ConfigureAwait(false);
                case "/api/bedrock/content": return BedrockContent.Catalog();
                case "/api/bedrock/content/import": return BedrockContentImport();
                case "/api/bedrock/resources/search": return await Task.Run(() => BedrockResourceCatalog.Search(query)).ConfigureAwait(false);
                case "/api/bedrock/resources/files": return await Task.Run(() => BedrockResourceCatalog.Files(query)).ConfigureAwait(false);
                case "/api/bedrock/resources/install": return await Task.Run(() => BedrockResourceInstall.Start(body)).ConfigureAwait(false);
                case "/api/bedrock/resources/folder":
                    Directory.CreateDirectory(BedrockResourceInstall.DownloadDirectory);
                    await FolderAccess.OpenAsync(BedrockResourceInstall.DownloadDirectory).ConfigureAwait(false);
                    return new { ok = true };
                case "/api/bedrock/install":
                    if (object.Equals(Json.Pick(body, "confirmDeploymentRetry"), true))
                    {
                        if (object.Equals(Json.Pick(body, "confirmAppRuntime"), true))
                            throw new InvalidOperationException("请选择一种修复方式。");
                        return BedrockInstall(TaskHistory.ResolveBedrockRetry(body),
                            object.Equals(Json.Pick(body, "confirmGamingServices"), true), compatibility: true);
                    }
                    if (object.Equals(Json.Pick(body, "confirmAppRuntime"), true))
                        return BedrockInstall(Json.Str(Json.Pick(body, "id")), runtimeMinimum: BedrockGame.ResolveRuntimeRepair(body));
                    return BedrockInstall(Json.Str(Json.Pick(body, "id")), Json.Bool(Json.Pick(body, "confirmGamingServices")));
                case "/api/bedrock/launch": return await Task.Run(() => BedrockLaunch()).ConfigureAwait(false);
                case "/api/bedrock/uninstall": return await Task.Run(() => BedrockUninstall()).ConfigureAwait(false);
                case "/api/bedrock/accounts": return BedrockAccounts.State();
                case "/api/bedrock/accounts/import": return BedrockAccounts.Import(body);
                case "/api/bedrock/accounts/login": return await Task.Run(() => BedrockAccounts.Login(body)).ConfigureAwait(false);
                case "/api/bedrock/accounts/save": return BedrockAccounts.SaveCurrent(body);
                case "/api/bedrock/accounts/switch": return BedrockAccounts.Switch(body);
                case "/api/bedrock/accounts/remove": return BedrockAccounts.Remove(body);
                case "/api/bedrock/volumes": return await Task.Run(() => BedrockVolumes()).ConfigureAwait(false);
                case "/api/bedrock/mount-volume": return await Task.Run(() => BedrockMountVolume(body)).ConfigureAwait(false);
                case "/api/bedrock/install-location": return await Task.Run(() => BedrockSetInstallLocation(body)).ConfigureAwait(false);
                case "/api/bedrock/move-install": return BedrockMoveInstall();
                case "/api/detail": return await Detail(query.ContainsKey("id") ? query["id"] : "latest-release").ConfigureAwait(false);
                case "/api/images/resolve": return ReleaseImageCache.ResolveAndPrefetch(body);
                case "/api/bedrock/notes/zh-CN": return await BedrockNotes.FetchAsync(body).ConfigureAwait(false);
                case "/api/changelog/body":
                    var article = await Changelog.BodyAsync(Json.Str(Json.Pick(body, "contentPath"))).ConfigureAwait(false);
                    return new Dictionary<string, object> { { "bodyText", article?.Text }, { "bodyLinks", article?.Links } };
                case "/api/home/announcement": return await HomeAnnouncement.FetchAsync().ConfigureAwait(false);
                case "/api/task":
                {
                    var snapshot = Tasks.Current.ToJson();
                    snapshot["queue"] = InstallQueue.Snapshot();
                    return snapshot;
                }
                case "/api/launch/status": return LaunchPreparation.Snapshot();
                case "/api/launch/cancel": return CancelLaunch(Json.Str(Json.Pick(body, "runId")));
                case "/api/task/history": return TaskHistory.List();
                case "/api/task/history/clear": return TaskHistory.Clear();
                case "/api/memory": return await Task.Run(() => MemoryInfo(body)).ConfigureAwait(false);
                case "/api/memory/cleanup": return await CleanupMemoryNow(body).ConfigureAwait(false);
                case "/api/hardware": return await Task.Run(() => HardwareStatus.Snapshot()).ConfigureAwait(false);
                case "/api/hardware/gpu-drivers": return await GpuDriverCheck.CheckAsync().ConfigureAwait(false);
                case "/api/running": return RunningList();
                case "/api/queue": return new Dictionary<string, object> { { "pending", InstallQueue.Snapshot() }, { "busy", Tasks.Busy } };
                case "/api/queue/cancel":
                    {
                        string key = Json.Str(body != null && body.ContainsKey("key") ? body["key"] : null);
                        return new Dictionary<string, object>
                        {
                            { "cancelled", InstallQueue.Cancel(key) },
                            { "pending", InstallQueue.Snapshot() },
                        };
                    }
                case "/api/accounts": return AccountsList();
                case "/api/accounts/avatar": return await Task.Run(() => AccountAvatar(query)).ConfigureAwait(false);
                case "/api/accounts/offline": return AddOfflineAccount(body);
                case "/api/accounts/offline/preview": return Geode.Core.Accounts.EditOffline(body, false);
                case "/api/accounts/offline/commit": Geode.Core.Accounts.EditOffline(body, true); return AccountSnapshot();
                case "/api/accounts/activate": return ActivateAccount(body);
                case "/api/accounts/delete": return DeleteAccount(body);
                case "/api/accounts/microsoft/start": return await Task.Run(StartMicrosoftLogin).ConfigureAwait(false);
                case "/api/accounts/microsoft/poll": return await Task.Run(() => PollMicrosoftLogin(body)).ConfigureAwait(false);
                case "/api/accounts/microsoft/cancel": return CancelMicrosoftLogin(body, MsSessions);
                case "/api/accounts/microsoft/open": return await OpenMicrosoftLogin(body, MsSessions).ConfigureAwait(false);
                case "/api/accounts/microsoft/bedrock/start":
                    return await Task.Run(() => BeginMicrosoftLogin(Geode.Core.MicrosoftAuth.StartXbox())).ConfigureAwait(false);
                case "/api/accounts/microsoft/bedrock/poll":
                    return await Task.Run(() => XboxSessions.Poll(Json.Str(Json.Pick(body, "session")), BedrockAccounts.AddAuthorized)).ConfigureAwait(false);
                case "/api/accounts/microsoft/bedrock/cancel": return CancelMicrosoftLogin(body, XboxSessions);
                case "/api/accounts/microsoft/bedrock/open": return await OpenMicrosoftLogin(body, XboxSessions).ConfigureAwait(false);
                case "/api/accounts/refresh": return RefreshAccount(body);
                case "/api/accounts/authlib/select-profile": return SelectThirdPartyProfile(body);
                case "/api/accounts/authlib/cancel": return CancelThirdPartyLogin(body);
                case "/api/accounts/minecraft/profile": return await Task.Run(() => MinecraftProfile(query)).ConfigureAwait(false);
                case "/api/accounts/minecraft/skin": return await Task.Run(() => UploadMinecraftSkin(body)).ConfigureAwait(false);
                case "/api/accounts/minecraft/skin/switch": return await Task.Run(() => SwitchMinecraftSkin(body)).ConfigureAwait(false);
                case "/api/accounts/minecraft/cape": return SetMinecraftCape(body);
                case "/api/accounts/authlib/login": return LoginThirdParty(body);
                case "/api/instances": return new Dictionary<string, object> { { "instances", Instances.Load().Select(r => (object)r.ToJson()).ToList() } };
                case "/api/instances/create": return CreateInstance(body);
                case "/api/maps/search": return await MapResources.Search(body).ConfigureAwait(false);
                case "/api/maps/cancel": return MapResources.Cancel(body);
                case "/api/maps/detail": return await MapResources.Detail(body).ConfigureAwait(false);
                case "/api/maps/files": return await MapResources.MoreFiles(body).ConfigureAwait(false);
                case "/api/maps/targets": return await Task.Run(() => MapResources.Targets()).ConfigureAwait(false);
                case "/api/maps/install": return MapResources.Start(body, false);
                case "/api/maps/import": return MapResources.Start(body, true);
                case "/api/version/rename": return RenameVersion(body);
                case "/api/version/delete": return DeleteVersion(body);
                case "/api/version/transfer": return VersionTransfer.Start(body);
                case "/api/version/contents": return GameContent.List(
                    query.ContainsKey("id") ? query["id"] : "",
                    query.ContainsKey("kind") ? query["kind"] : "mods");
                case "/api/version/forge-shader": return await Task.Run(() => GameContent.ForgeShaderSetup(body)).ConfigureAwait(false);
                case "/api/version/contents/begin": return await GameContent.BeginScan(body).ConfigureAwait(false);
                case "/api/version/contents/page": return await GameContent.ScanPage(body).ConfigureAwait(false);
                case "/api/version/contents/release": return GameContent.ReleaseScan(body);
                case "/api/version/mod-detail": return await GameContent.FindInstalledModDetail(body).ConfigureAwait(false);
                case "/api/version/mod-detail/cancel": return GameContent.CancelInstalledModDetail(body);
                case "/api/version/logs":
                    return await Task.Run(() => InstanceLogs.List(query.TryGetValue("id", out var id) ? id : "")).ConfigureAwait(false);
                case "/api/version/log/read":
                    return await Task.Run(() => InstanceLogs.Read(query.TryGetValue("id", out var id) ? id : "",
                        query.TryGetValue("kind", out var kind) ? kind : "", query.TryGetValue("name", out var name) ? name : "")).ConfigureAwait(false);
                case "/api/version/content/delete": return GameContent.Delete(body);
                case "/api/version/save-identity/scan": return await Task.Run(() => GameContent.PlayerIdentityRequest("scan", body)).ConfigureAwait(false);
                case "/api/version/save-identity/inspect": return await Task.Run(() => GameContent.PlayerIdentityRequest("inspect", body)).ConfigureAwait(false);
                case "/api/version/save-identity/preview": return await Task.Run(() => GameContent.PlayerIdentityRequest("preview", body)).ConfigureAwait(false);
                case "/api/version/save-identity/commit": return await Task.Run(() => GameContent.PlayerIdentityRequest("commit", body)).ConfigureAwait(false);
                case "/api/version/save-identity/rollback": return await Task.Run(() => GameContent.PlayerIdentityRequest("rollback", body)).ConfigureAwait(false);
                case "/api/version/content/toggle-mod": return GameContent.ToggleMod(body);
                case "/api/version/content/toggle-mods": return GameContent.ToggleMods(body);
                case "/api/version/mod-names/custom": return await Task.Run(() => ModFileNames.SetCustomName(body)).ConfigureAwait(false);
                case "/api/version/mod-names/display": return await Task.Run(() => ModFileNames.ResolveDisplayTranslation(body)).ConfigureAwait(false);
                case "/api/version/mod-names/preview": return await Task.Run(() => ModFileNames.Preview(body)).ConfigureAwait(false);
                case "/api/version/mod-names/apply": return await Task.Run(() => ModFileNames.Apply(body)).ConfigureAwait(false);
                case "/api/version/mod-names/undo": return await Task.Run(() => ModFileNames.Undo(body)).ConfigureAwait(false);
                case "/api/version/mod-names/translate/start": return await Task.Run(() => ModFileNames.StartTranslation(body)).ConfigureAwait(false);
                case "/api/version/mod-names/translate/status": return ModFileNames.TranslationStatus(body);
                case "/api/version/mod-names/translate/cancel": return ModFileNames.CancelTranslation(body);
                case "/api/version/mod-updates/check": return await Task.Run(() => ModUpdates.Check(body)).ConfigureAwait(false);
                case "/api/version/mod-updates/start": return ModUpdates.Start(body);
                case "/api/version/content/export": return GameContent.Export(body);
                case "/api/version/export": return GameContent.ExportVersion(body);
                case "/api/version/export/choices": return GameContent.ExportChoices(body);
                case "/api/version/export/config": return GameContent.SaveExportConfig(body);
                case "/api/version/content/move": // Compatibility: old pages must also preserve the source.
                case "/api/version/content/copy": return await Task.Run(() => GameContent.Copy(body)).ConfigureAwait(false);
                case "/api/version/content/open": return GameContent.Open(body);
                case "/api/version/content/reveal-mod": return await Task.Run(() => GameContent.RevealMod(body)).ConfigureAwait(false);
                case "/api/fabric/loaders": return FabricLoaders(query.ContainsKey("mc") ? query["mc"] : "");
                case "/api/liteloader/versions":
                    {
                        string mc = query.ContainsKey("mc") ? query["mc"] : "";
                        return await Task.Run(() => LiteLoaderSupport.ToJson(LiteLoaderSupport.Latest(mc), mc)).ConfigureAwait(false);
                    }
                case "/api/optifabric/versions":
                    {
                        var resolution = Optifabric.ResolveAsync(
                            query.ContainsKey("mc") ? query["mc"] : "",
                            query.ContainsKey("loaderVersion") ? query["loaderVersion"] : "",
                            query.ContainsKey("optifineVersion") ? query["optifineVersion"] : "",
                            query.ContainsKey("optifabricVersion") ? query["optifabricVersion"] : "",
                            query.ContainsKey("fabricApiVersion") ? query["fabricApiVersion"] : "")
                            .GetAwaiter().GetResult();
                        var answer = resolution.ToJson();
                        answer["mc"] = query.ContainsKey("mc") ? query["mc"] : "";
                        answer["loader"] = query.ContainsKey("loader") ? query["loader"] : "fabric";
                        answer["loaderVersion"] = query.ContainsKey("loaderVersion") ? query["loaderVersion"] : "";
                        return answer;
                    }
                case "/api/loader-management/versions":
                    return await LoaderManagement.Versions(query.TryGetValue("mc", out var lmMc) ? lmMc : "",
                        query.TryGetValue("kind", out var lmKind) ? lmKind : "").ConfigureAwait(false);
                case "/api/loader-management/preview":
                    return await Task.Run(() => LoaderManagement.Preview(Json.Str(Json.Pick(body, "id")),
                        Json.Str(Json.Pick(body, "kind")), Json.Str(Json.Pick(body, "version")) ?? "")).ConfigureAwait(false);
                case "/api/loader-management/addons":
                    return await Task.Run(() => LoaderManagement.ForgeAddons(query.TryGetValue("mc", out var addonMc) ? addonMc : "",
                        query.TryGetValue("forge", out var addonForge) ? addonForge : "")).ConfigureAwait(false);
                case "/api/loader-management/start": return StartLoaderChange(body);
                case "/api/loader-management/isolated":
                    return await Task.Run(() => LoaderManagement.Isolated(Json.Str(Json.Pick(body, "id")))).ConfigureAwait(false);
                case "/api/loader-management/restore":
                    return await Task.Run(() => RestoreLoaderMod(body)).ConfigureAwait(false);
                case "/api/forge/versions": return LoaderVersions(query);
                case "/api/mods/search": return ModSearch(query);
                case "/api/mods/versions": return ModVersions(query);
                case "/api/skins/browse": return await SkinCatalogue.Browse(query).ConfigureAwait(false);
                case "/api/skins/cancel": return SkinCatalogue.Cancel(query.ContainsKey("request") ? query["request"] : "");
                case "/api/skins/preview": return await SkinCatalogue.Preview(query.ContainsKey("id") ? query["id"] : "").ConfigureAwait(false);
                case "/api/skins/install": return await Task.Run(() => InstallCatalogueSkin(body)).ConfigureAwait(false);
                case "/api/resource/search": return await ResourceSearchAsync(query).ConfigureAwait(false);
                case "/api/resource/servers": return await MinecraftServersDirectory.Search(query).ConfigureAwait(false);
                case "/api/resource/server-versions": return MinecraftServersDirectory.VersionOptions();
                case "/api/resource/server-details": return await MinecraftServersDirectory.Details(body).ConfigureAwait(false);
                case "/api/resource/links": return await McmodLinks.Check(body).ConfigureAwait(false);
                case "/api/resource/mcmod": return await McmodLinks.Resolve(body).ConfigureAwait(false);
                case "/api/resource/project": return await Task.Run(() => ResourceProject(query)).ConfigureAwait(false);
                case "/api/resource/provider": return await Task.Run(() => ResourcePreferredProvider(query)).ConfigureAwait(false);
                case "/api/resource/versions": return await Task.Run(() => ResourceVersions(query)).ConfigureAwait(false);
                case "/api/resource/dependencies": return await Task.Run(() => ResourceDependencies(body)).ConfigureAwait(false);
                case "/api/modcart/options": return await Task.Run(() => ModCart.Options()).ConfigureAwait(false);
                case "/api/modcart/targets": return await Task.Run(() => ModCart.ExistingTargets()).ConfigureAwait(false);
                case "/api/modcart/analyze": return await ModCart.StartAnalysis(body).ConfigureAwait(false);
                case "/api/modcart/analysis-status": return ModCart.AnalysisStatus(body, false);
                case "/api/modcart/analysis-cancel": return ModCart.AnalysisStatus(body, true);
                case "/api/modcart/verify-manual": return await Task.Run(() => ModCart.VerifyManualFile(body)).ConfigureAwait(false);
                case "/api/modcart/install": return await Task.Run(() => ModCart.Install(body)).ConfigureAwait(false);
                case "/api/translate/batch": return await Task.Run(() => TranslateBatch(body)).ConfigureAwait(false);
                case "/api/open-url": return await OpenExternal(body).ConfigureAwait(false);
                case "/api/resource/install": return await Task.Run(() => ResourceInstall(body)).ConfigureAwait(false);
                case "/api/resource/pick-folder":
                    using (var dialog = new FolderBrowserDialog
                    {
                        Description = "选择资源文件保存位置",
                        ShowNewFolderButton = true,
                        SelectedPath = Directory.Exists(Json.Str(Json.Pick(body, "initial")))
                            ? Json.Str(Json.Pick(body, "initial")) : Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                    })
                    {
                        if (dialog.ShowDialog() != DialogResult.OK)
                            return new Dictionary<string, object> { { "cancelled", true } };
                        return new Dictionary<string, object> { { "path", dialog.SelectedPath } };
                    }
                case "/api/modpack/inspect": return await Task.Run(() => ModpackImportService.Inspect(
                    Json.Str(body != null && body.ContainsKey("path") ? body["path"] : null))).ConfigureAwait(false);
                case "/api/modpack/import": return await Task.Run(() => ModpackImportService.Enqueue(body)).ConfigureAwait(false);
                case "/api/modpack/curseforge-key/status": return await Task.Run(() => ModpackImportService.CurseForgeKeyStatus()).ConfigureAwait(false);
                case "/api/modpack/curseforge-key/save": return ModpackImportService.SaveCurseForgeKey(body);
                case "/api/modpack/curseforge-key/clear": return ModpackImportService.ClearCurseForgeKey();
                case "/api/settings/translation-key":
                    if (body != null && body.ContainsKey("key"))
                    {
                        LocalApiKeys.Translation.Write(Json.Str(body["key"], ""));
                        Geode.Core.Translate.ResetAiCooldown();
                    }
                    return new { configured = LocalApiKeys.Translation.Read().Length > 0 };
                case "/api/cancel": return new Dictionary<string, object>
                {
                    { "cancelled", Tasks.Cancel(Json.Str(Json.Pick(body, "runId"))) },
                    { "task", Tasks.Current.ToJson() },
                };
                case "/api/java/scan": return await Task.Run(() => JavaDownloadService.Scan()).ConfigureAwait(false);
                case "/api/java/drives": return await Task.Run(JavaDownloadService.DriveSnapshot).ConfigureAwait(false);
                case "/api/java/delete": return await Task.Run(() => JavaDownloadService.DeleteManaged(body)).ConfigureAwait(false);
                case "/api/java/pick-folder": return JavaDownloadService.PickFolder(
                    Json.Str(body != null && body.ContainsKey("initial") ? body["initial"] : null));
                case "/api/java/check": return await Task.Run(() => JavaDownloadService.CheckDuplicate(
                    Json.Str(body != null && body.ContainsKey("vendor") ? body["vendor"] : null, "temurin"),
                    (int)Json.Long(body != null && body.ContainsKey("major") ? body["major"] : null, 21))).ConfigureAwait(false);
                case "/api/java/download":
                    {
                        string vendor = Json.Str(body != null && body.ContainsKey("vendor") ? body["vendor"] : null, "auto");
                        int major = (int)Json.Long(body != null && body.ContainsKey("major") ? body["major"] : null, 21);
                        string drive = Json.Str(body != null && body.ContainsKey("drive") ? body["drive"] : null);
                        string installPath = Json.Str(body != null && body.ContainsKey("installPath") ? body["installPath"] : null);
                        return JavaDownloadService.Start(vendor, major, drive, installPath);
                    }
                case "/api/logs/list": return await Task.Run(() => DiagnosticLogs.List()).ConfigureAwait(false);
                case "/api/logs/read": return await Task.Run(() => DiagnosticLogs.Read(query.ContainsKey("name") ? query["name"] : "")).ConfigureAwait(false);
                case "/api/logs/export": return await DiagnosticLogs.Export().ConfigureAwait(false);
                case "/api/keybind/list": return await Task.Run(() => KeybindProfiles.List()).ConfigureAwait(false);
                case "/api/keybind/save": return await Task.Run(() => KeybindProfiles.Save(body)).ConfigureAwait(false);
                case "/api/keybind/rename": return await Task.Run(() => KeybindProfiles.Rename(body)).ConfigureAwait(false);
                case "/api/keybind/delete": return await Task.Run(() => KeybindProfiles.Delete(body)).ConfigureAwait(false);
                case "/api/keybind/apply": return await Task.Run(() => KeybindProfiles.Apply(body)).ConfigureAwait(false);
                case "/api/modconfig/list": return await Task.Run(() => ModConfigProfiles.List()).ConfigureAwait(false);
                case "/api/modconfig/scan": return await Task.Run(() => ModConfigProfiles.Scan(body)).ConfigureAwait(false);
                case "/api/modconfig/detail": return await Task.Run(() => ModConfigProfiles.Detail(body)).ConfigureAwait(false);
                case "/api/modconfig/save": return await Task.Run(() => ModConfigProfiles.Save(body)).ConfigureAwait(false);
                case "/api/modconfig/rename": return await Task.Run(() => ModConfigProfiles.Rename(body)).ConfigureAwait(false);
                case "/api/modconfig/delete": return await Task.Run(() => ModConfigProfiles.Delete(body)).ConfigureAwait(false);
                case "/api/modconfig/preview": return await Task.Run(() => ModConfigProfiles.Preview(body)).ConfigureAwait(false);
                case "/api/modconfig/apply": return await Task.Run(() => ModConfigProfiles.Apply(body)).ConfigureAwait(false);
                case "/api/settings": return SaveSettings(body);
                case "/api/storage/discover-launchers": return await Task.Run(() => LauncherGameDirectoryDiscovery.Discover(
                    Json.Bool(Json.Pick(body, "force")), Json.Str(Json.Pick(body, "searchRoot")),
                    Json.Bool(Json.Pick(body, "deepAll")), progress)).ConfigureAwait(false);
                case "/api/storage/import-launchers": return await Task.Run(() => ImportLauncherDirectories(body)).ConfigureAwait(false);
                case "/api/library/folder/move": return LibraryFolders.Move(
                    Json.Str(body != null && body.ContainsKey("id") ? body["id"] : null),
                    Json.Str(body != null && body.ContainsKey("folderId") ? body["folderId"] : null),
                    Json.Arr(body != null && body.ContainsKey("order") ? body["order"] : null)
                        .Select(value => value == null ? "" : Convert.ToString(value)).ToList());
                case "/api/storage/list": return await Task.Run(() => StorageSnapshot()).ConfigureAwait(false);
                case "/api/storage/pel-temp/list": return await Task.Run(() => PelTempSpace.Snapshot()).ConfigureAwait(false);
                case "/api/storage/pel-temp/clean":
                    if (Tasks.Busy) throw new InvalidOperationException("请等当前下载、安装或启动任务结束后再清理临时目录。");
                    return await Task.Run<object>(() => PelTempSpace.Clean(body)).ConfigureAwait(false);
                case "/api/storage/clear-download-cache":
                    if (Tasks.Busy) throw new InvalidOperationException("请等当前下载、安装或启动任务结束后再清理缓存。");
                    return await Task.Run<object>(() =>
                    {
                        bool preserveResume = Json.Bool(body != null && body.ContainsKey("preserveResume") ? body["preserveResume"] : null);
                        // The storage manager preserves every checkpoint; the existing temp-space action may still explicitly clear them.
                        if (!preserveResume) Geode.Core.DownloadResume.Cleanup(true);
                        return new Dictionary<string, object> { { "removed", Geode.Core.SharedObjectCache.Trim(0) } };
                    }).ConfigureAwait(false);
                case "/api/storage/pick": return PickStorageFolder(body);
                case "/api/storage/add": return await Task.Run(() => AddStorage(body)).ConfigureAwait(false);
                case "/api/storage/set-default": return await Task.Run(() => SetDefaultStorage(body)).ConfigureAwait(false);
                case "/api/storage/remove": return RemoveStorage(body);
                case "/api/instance/settings": return SaveInstanceSettings(body);
                case "/api/version/repair": return RepairVersionFiles(Json.Str(Json.Pick(body, "id")), Json.Str(Json.Pick(body, "gameDir")));
                case "/api/install": return Install(
                    Json.Str(body != null && body.ContainsKey("id") ? body["id"] : null), Store.McDir);
                case "/api/launch": return await Launch(Json.Str(Json.Pick(body, "id")),
                    Json.Str(Json.Pick(body, "javaMismatchKey")), Json.Bool(Json.Pick(body, "skipFabricApiPrompt"))).ConfigureAwait(false);
                case "/api/stop": return Stop(Json.Str(body != null && body.ContainsKey("id") ? body["id"] : null));
                case "/api/indie": return SetIndie(body);
                case "/api/about": return About();
                case "/api/log": return Log(query.ContainsKey("id") ? query["id"] : "");
                default: throw new InvalidOperationException("未知接口 " + path);
            }
        }
    }

    internal static class WebAssets
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool SetDllDirectory(string path);

        private static ZipArchive OpenWebViewSdk()
        {
            var stream = typeof(WebAssets).Assembly.GetManifestResourceStream("webview2.zip");
            if (stream == null) throw new InvalidDataException("缺少内嵌 WebView2 SDK");
            return new ZipArchive(stream, ZipArchiveMode.Read);
        }

        internal static void RegisterWebViewDependencies()
        {
            AppDomain.CurrentDomain.AssemblyResolve += ResolveWebViewAssembly;
        }

        private static Assembly ResolveWebViewAssembly(object sender, ResolveEventArgs args)
        {
            var name = new AssemblyName(args.Name).Name;
            if (name != "Microsoft.Web.WebView2.Core" && name != "Microsoft.Web.WebView2.WinForms") return null;
            using (var sdk = OpenWebViewSdk())
            {
                var entry = sdk.GetEntry("lib/net462/" + name + ".dll");
                if (entry == null) throw new InvalidDataException("缺少内嵌组件：" + name);
                using (var reader = new BinaryReader(entry.Open()))
                {
                    var bytes = reader.ReadBytes(checked((int)entry.Length));
                    if (bytes.Length != entry.Length) throw new EndOfStreamException(name);
                    return Assembly.Load(bytes);
                }
            }
        }

        public static void PrepareNativeLoader()
        {
            var dir = Path.Combine(Store.AppDir, "native");
            var target = Path.Combine(dir, "WebView2Loader.dll");
            try
            {
                Directory.CreateDirectory(dir);
                using (var sdk = OpenWebViewSdk())
                {
                    var arch = Environment.Is64BitProcess ? "win-x64" : "win-x86";
                    var loader = sdk.GetEntry("runtimes/" + arch + "/native/WebView2Loader.dll");
                    if (loader == null) throw new InvalidDataException("缺少 WebView2Loader：" + arch);
                    if (!File.Exists(target) || new FileInfo(target).Length != loader.Length)
                        loader.ExtractToFile(target, true);
                }
            }
            catch (Exception error)
            {
                Geode.Core.Log.Warn(WebViewDiagnostics.SafeText("[webview2] Loader 释放失败；path=" + target
                    + "；HRESULT=0x" + error.HResult.ToString("X8") + Environment.NewLine + error));
            }
            try
            {
                if (!SetDllDirectory(dir))
                    Geode.Core.Log.Warn(WebViewDiagnostics.SafeText("[webview2] SetDllDirectory 失败；Windows error="
                        + Marshal.GetLastWin32Error() + "；path=" + dir));
            }
            catch (Exception error)
            {
                Geode.Core.Log.Warn(WebViewDiagnostics.SafeText("[webview2] Loader 搜索目录设置失败；path=" + dir
                    + Environment.NewLine + error));
            }
        }

        private static Task<string> _preparation;

        // Unpacking only needs the resolved app directory. Overlap it with
        // instance recovery, never block the UI thread on a first install.
        internal static void BeginPreparation()
        {
            _preparation = Task.Run(() => EnsureExtracted());
        }

        internal static Task<string> PreparedDirectory()
        {
            return _preparation ?? Task.Run(() => EnsureExtracted());
        }

        public static string EnsureExtracted()
        {
            var dir = Path.Combine(Store.AppDir, "web");
            var stamp = Path.Combine(dir, ".version");
            var asm = Assembly.GetExecutingAssembly();
            using (var zipStream = asm.GetManifestResourceStream("web.zip"))
            {
                if (zipStream == null)
                {
                    if (Directory.Exists(dir)) return dir;
                    throw new InvalidOperationException("缺少内嵌前端资源");
                }
                // Refresh embedded assets only when this assembly build changes.
                var marker = asm.ManifestModule.ModuleVersionId.ToString("N");
                if (File.Exists(stamp) && File.ReadAllText(stamp) == marker && File.Exists(Path.Combine(dir, "index.html")) && File.Exists(Path.Combine(dir, "app.js")))
                    return dir;
                if (Directory.Exists(dir)) Directory.Delete(dir, true);
                Directory.CreateDirectory(dir);
                using (var zip = new ZipArchive(zipStream, ZipArchiveMode.Read))
                {
                    foreach (var entry in zip.Entries)
                    {
                        if (entry.FullName.EndsWith("/")) continue;
                        var target = Path.Combine(dir, entry.FullName.Replace('/', '\\'));
                        Directory.CreateDirectory(Path.GetDirectoryName(target));
                        entry.ExtractToFile(target, true);
                    }
                }
                File.WriteAllText(stamp, marker);
            }
            return dir;
        }
    }

    internal static class Program
    {
        private static Mutex _singleInstance;
        private static void OnUnobservedBackgroundTask(object sender, UnobservedTaskExceptionEventArgs e)
        {
            e.SetObserved();
            // May run on the finalizer thread: no UI, network or crash report here.
            try { Geode.Core.Log.Error("未观察的后台任务异常（非致命）", e.Exception); }
            catch { /* Diagnostics must not throw from the finalizer thread. */ }
        }

        [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern bool ShowWindowAsync(IntPtr hWnd, int command);
        [DllImport("user32.dll")] private static extern bool AllowSetForegroundWindow(uint processId);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
        [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr hWnd, int message, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool SetProp(IntPtr hWnd, string name, IntPtr value);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetProp(IntPtr hWnd, string name);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr RemoveProp(IntPtr hWnd, string name);
        private delegate bool WindowCallback(IntPtr hWnd, IntPtr data);
        [DllImport("user32.dll")] private static extern bool EnumWindows(WindowCallback callback, IntPtr data);

        private const string MainWindowProperty = "PeacefulEcoLauncher.MainForm.1";
        internal const int ActivateMessage = 0x8000 + 0x504; // WM_APP

        // 只标记持有互斥量的主窗。启动画面同名，阴影也有独立 HWND；
        // ShowInTaskbar 在首屏显示时还会重建句柄。
        private static void RegisterMainWindow(MainForm main)
        {
            IntPtr registered = IntPtr.Zero;
            main.HandleCreated += (sender, args) =>
            {
                registered = main.Handle;
                SetProp(registered, MainWindowProperty, new IntPtr(1));
            };
            main.HandleDestroyed += (sender, args) =>
            {
                if (registered != IntPtr.Zero) RemoveProp(registered, MainWindowProperty);
                registered = IntPtr.Zero;
            };
        }

        private static IntPtr FindMainWindow()
        {
            IntPtr result = IntPtr.Zero;
            EnumWindows((window, data) =>
            {
                if (GetProp(window, MainWindowProperty) == IntPtr.Zero) return true;
                result = window;
                return false;
            }, IntPtr.Zero);
            return result;
        }

        internal static void ReleaseInstanceMutex()
        {
            try { if (_singleInstance != null) _singleInstance.ReleaseMutex(); } catch { }
            try { if (_singleInstance != null) _singleInstance.Dispose(); } catch { }
            _singleInstance = null;
        }

        /// <summary>
        /// 激活已有实例的窗口。匹配过程不依赖当前 EXE 的文件名：发布产物是带版本名的
        /// （PeacefulEcoLauncher 1.1.x Beta.exe），bootstrap 启动的托管进程又叫 PEL.Managed，
        /// 只按当前文件名去查会漏掉正在运行的实例。
        ///
        /// 更关键的是：上一个实例可能已经把窗口关掉、但进程还在退出（联机/下载后台任务未退完），
        /// 此时它仍持有单实例互斥量却没有可激活的窗口。以前这里会静默 return，
        /// 用户看到的就是「第二次打开没有窗口、也没有任何日志」。
        /// 现在会等待一小段时间重试，仍找不到就明确提示，而不是静默消失。
        /// </summary>
        private static bool FocusExistingInstance()
        {
            for (int attempt = 0; attempt < 6; attempt++)
            {
                IntPtr handle = FindMainWindow();
                if (handle != IntPtr.Zero && GetWindowThreadProcessId(handle, out uint pid) != 0)
                {
                    AllowSetForegroundWindow(pid);
                    if (PostMessage(handle, ActivateMessage, IntPtr.Zero, IntPtr.Zero))
                    {
                        StartupTrace.Mark("已请求已有启动器在界面线程唤醒主窗口；attempt=" + (attempt + 1));
                        return true;
                    }
                }
                System.Threading.Thread.Sleep(300);
            }
            // 兼容尚未退出的旧版本，不对普通或最大化窗口强制 SW_RESTORE。
            IntPtr legacy = FindLauncherWindow();
            if (legacy == IntPtr.Zero) return false;
            if (IsIconic(legacy)) ShowWindowAsync(legacy, 9); // SW_RESTORE
            SetForegroundWindow(legacy);
            return true;
        }

        private static IntPtr FindLauncherWindow()
        {
            int self = Process.GetCurrentProcess().Id;
            Process[] all;
            try { all = Process.GetProcesses(); }
            catch { return IntPtr.Zero; }
            foreach (Process p in all)
            {
                try
                {
                    if (p.Id == self) continue;
                    string name = p.ProcessName ?? "";
                    bool launcher = name.StartsWith("PeacefulEcoLauncher", StringComparison.OrdinalIgnoreCase)
                        || name.Equals("PEL.Managed", StringComparison.OrdinalIgnoreCase);
                    if (!launcher) continue;
                    if (p.MainWindowHandle != IntPtr.Zero && p.MainWindowTitle == "Peaceful Eco Launcher")
                        return p.MainWindowHandle;
                }
                catch { }
                finally { try { p.Dispose(); } catch { } }
            }
            return IntPtr.Zero;
        }

        public static void Run()
        {
            bool failed = false;
            try
            {
                // Must precede BugReporter.Install and every other WinForms API.
                Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
                RunCore();
            }
            catch (Exception ex)
            {
                failed = true;
                try { Geode.Core.Log.Error("启动器启动失败", ex); } catch { }
                try { global::Launcher.BugReport.BugReporter.ReportCrash(ex); } catch { }
                try { CrashDialog.ShowLauncherCrash(ex, "启动器启动失败", true); } catch { }
            }
            finally { ReleaseInstanceMutex(); }
            // Startup can create foreground workers before the main message loop.
            // Closing a fatal report must also terminate those workers.
            if (failed) Environment.Exit(1);
        }

        private static void RunCore()
        {
            WebAssets.RegisterWebViewDependencies();

            var argv = Environment.GetCommandLineArgs();
            if (argv.Length >= 3 && argv[1] == "--open-url")
            {
                try
                {
                    var url = Encoding.UTF8.GetString(Convert.FromBase64String(argv[2])); Uri uri;
                    if (!Uri.TryCreate(url, UriKind.Absolute, out uri) || (uri.Scheme != "https" && uri.Scheme != "http")) throw new InvalidOperationException("无效的浏览器链接");
                    Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
                }
                catch (Exception ex) { Console.Error.WriteLine(ex.Message); Environment.ExitCode = 1; }
                return;
            }
            if (argv.Length >= 3 && argv[1] == "--open-folder")
            {
                try { FolderAccess.Open(Encoding.UTF8.GetString(Convert.FromBase64String(argv[2]))); }
                catch (Exception ex) { Console.Error.WriteLine(ex.GetBaseException().Message); Environment.ExitCode = 1; }
                return;
            }


            // UAC 最小化 helper：只执行内存列表回收，不初始化 WebView2 或启动器数据目录。
            if (argv.Length > 1 && argv[1].StartsWith("--memory-clean", StringComparison.Ordinal))
            {
                Environment.ExitCode = 87;
                if (argv.Length == 2)
                    foreach (SystemMemoryCleanup.Mode mode in Enum.GetValues(typeof(SystemMemoryCleanup.Mode)))
                        if (argv[1] == SystemMemoryCleanup.HelperArgument(mode))
                        {
                            Environment.ExitCode = SystemMemoryCleanup.RunHelper(mode);
                            break;
                        }
                return;
            }

            bool toolMode = argv.Length > 1
                && (argv[1] == "--selftest" || argv[1] == "--multiroot-selftest" || argv[1] == "--screenshot");
            if (!toolMode)
            {
                _singleInstance = new Mutex(false, @"Local\PeacefulEcoLauncher-1.0");
                bool acquired;
                try { acquired = _singleInstance.WaitOne(0); }
                catch (AbandonedMutexException) { acquired = true; }
                if (!acquired)
                {
                    StartupTrace.Mark("检测到已有启动器实例，本次进程不再初始化，转到已有窗口");
                    if (!FocusExistingInstance())
                    {
                        // 不要静默退出：这正是「第二次打开就消失」的表现。
                        StartupTrace.Mark("未找到可激活的已有窗口；改为明确提示用户");
                        MessageBox.Show("PEL 的另一份进程还在运行，但当前没有可激活的窗口。\n\n"
                            + "通常发生在刚刚关闭启动器、联机或下载的后台任务还没退完的时候。"
                            + "请稍等几秒再打开；若一直如此，请在任务管理器中结束所有 "
                            + "PeacefulEcoLauncher 与 PEL.Managed 进程后重试。",
                            "Peaceful Eco Launcher", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    }
                    return;
                }
            }

            var baseDir = Distribution.Root;
            try
            {
                Store.Init(baseDir);
                File.WriteAllText(Path.Combine(Store.AppDir, ".writable"), "");
            }
            catch
            {
                var fallback = Distribution.UserDataRoot;
                Store.Init(fallback);
            }

            // 迁移旧版保存的默认安装目录，再初始化 PEL 的默认路径层。
            bool prepareUi = !toolMode || argv[1] == "--screenshot";
            if (prepareUi) WebAssets.BeginPreparation();
            Store.DetectOfficialGameDir();
            Store.ApplySavedDefaultGameDir();
            Geode.Core.Paths.InitFromLauncher();
            try
            {
                var versionSettings = Store.LoadSettings();
                LibraryFolders.PrepareAtStartup(versionSettings);
                LibraryFolders.FlattenHiddenGroups(versionSettings);
            }
            catch (Exception ex) { Geode.Core.Log.Warn("游戏库元数据恢复失败：" + ex.Message); }
            ModUpdates.StartRecovery();
            CacheQuota.SchedulePeriodicTrim();
            DiagnosticLogs.StartRetention();
            Geode.Core.SharedObjectCache.ScheduleStartupCleanup();
            try
            {
                var recoveryStage = Stopwatch.StartNew();
                InstallationRecovery.RecoverAll(Store.LoadSettings());
                VersionDeletionService.StartStartupRecovery();
                Geode.Core.Log.Info("[startup] 安装恢复检查 " + recoveryStage.ElapsedMilliseconds + "ms");
                if (!string.IsNullOrEmpty(InstallationRecovery.LastNotice))
                    Geode.Core.Log.Info(InstallationRecovery.LastNotice);
            }
            catch (Exception ex)
            {
                Geode.Core.Log.Warn("安装恢复检查失败：" + ex.Message);
            }

            try
            {
                // Compatibility migrations run before version queries and
                // before launch requests can acquire an operation lease.
                LoaderManagement.RecoverAll();
                Instances.MigrateAtStartup(Store.LoadSettings());
                if (prepareUi) StartupVersions.BeginStartupScan(Store.LoadSettings());
                else StartupVersions.WarmAtStartup(Store.LoadSettings());
            }
            catch (Exception ex) { Geode.Core.Log.Warn("旧实例迁移或版本缓存预热失败：" + ex.Message); }
            if (!toolMode) _ = SmartCleanup.Schedule();

            Geode.Core.Log.Info("启动器启动：" + LauncherUpdater.CurrentVersion() + "；" + WebViewDiagnostics.WindowsAndProcess
                + "；.NET=" + Environment.Version + "；WebView2SDK=" + WebViewDiagnostics.SdkVersion
                + "；游戏目录=" + WebViewDiagnostics.SafePath(Store.McDir));
            // 主程序已有统一崩溃提示窗；崩溃信息仅在本地记录，不自动上报。
            global::Launcher.BugReport.BugReporter.ShowDialogOnCrash = false;
            global::Launcher.BugReport.BugReporter.Init("PeacefulEcoLauncher", Application.ProductVersion, null);
            global::Launcher.BugReport.BugReporter.Install();
            AppDomain.CurrentDomain.UnhandledException += (sender, e) =>
            {
                var ex = e.ExceptionObject as Exception;
                Geode.Core.Log.Error("未处理的进程异常", ex);
                try { CrashDialog.ShowLauncherCrash(ex, "未处理的进程异常", true); }
                catch { }
            };
            TaskScheduler.UnobservedTaskException += OnUnobservedBackgroundTask;

            StartupTrace.Mark("基础初始化完成");
            WebAssets.PrepareNativeLoader();
            StartupTrace.Mark("原生加载器就绪");

            if (argv.Length > 1 && argv[1] == "--selftest")
            {
                SelfTest.Run(Path.Combine(Store.BaseDir, "selftest.txt"));
                return;
            }
            if (argv.Length > 1 && argv[1] == "--multiroot-selftest")
            {
                SelfTest.RunMultiRootOnly(Path.Combine(Store.BaseDir, "multiroot-selftest.txt"));
                return;
            }
            if (argv.Length > 2 && argv[1] == "--screenshot")
            {
                // Optional longer observation window for isolated UI checks.
                int waitMs;
                Screenshot.Run(argv[2], argv.Length > 3 && int.TryParse(argv[3], out waitMs)
                    ? Math.Max(1000, Math.Min(600000, waitMs)) : 6500);
                return;
            }

            Application.ThreadException += (sender, e) =>
            {
                Geode.Core.Log.Error("界面线程异常", e.Exception);
                try
                {
                    CrashDialog.ShowLauncherCrash(e.Exception, "界面线程异常");
                }
                catch
                {
                    SplashForm.DismissForError();
                    MessageBox.Show("启动器遇到一个问题：\n" + e.Exception.Message,
                        "Peaceful Eco Launcher", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
                Application.Exit();
                ReleaseInstanceMutex();
                Environment.Exit(1);
            };
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            StartupTrace.Mark("管理员权限检测：" + WebViewStartupPolicy.IsAdministratorSession());
            SplashForm.Start();
            try
            {
                var main = new MainForm();
                RegisterMainWindow(main);
                main.Ready += () =>
                {
                    SplashForm.Finish();
                    main.RevealWindow();
                };
                Application.Run(main);
            }
            finally
            {
                SplashForm.DismissForError();
                MultiplayerService.Shutdown();
                ReleaseInstanceMutex();
            }
        }
    }
}
