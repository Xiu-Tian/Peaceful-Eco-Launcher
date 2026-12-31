using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;

namespace Geode.Core
{
    /// <summary>下载源。official 为官方源，其余均为镜像（路径规则由各镜像自行改写）。</summary>
    public enum SourceKind
    {
        Official,
        BmclApi,
        MirrorEdge
    }

    public class SourceInfo
    {
        public string Id;
        public string Title;
        public string Host;
        public SourceKind Kind;
        public string Note;

        public override string ToString() { return Title; }
    }

    /// <summary>下载源管理：官方 / 国内镜像，可按内容类型切换。</summary>
    public static class Sources
    {
        public static readonly List<SourceInfo> All = new List<SourceInfo>
        {
            new SourceInfo { Id = "official", Title = "官方源（Mojang / FabricMC）", Host = MojangMeta, Kind = SourceKind.Official, Note = "最权威，海外访问可能较慢" },
            new SourceInfo { Id = "bmclapi", Title = "BMCLAPI 镜像（bangbang93）", Host = Pel.Net.Bmcl, Kind = SourceKind.BmclApi, Note = "国内镜像，版本/资源文件加速" },
            new SourceInfo { Id = "mirror", Title = "MirrorEdge 备用镜像", Host = "https://mc.mirroredge.top", Kind = SourceKind.MirrorEdge, Note = "备用线路" },
        };

        public static SourceInfo Current
        {
            get
            {
                string id = Config.Current.GetString("downloadSource", "official");
                foreach (SourceInfo s in All) if (s.Id == id) return s;
                return All[0];
            }
        }

        public static void SetCurrent(string id)
        {
            foreach (SourceInfo s in All) if (s.Id == id) { Config.Current.SetAndSave("downloadSource", id); return; }
        }

        internal const string MojangMeta = "https://piston-meta.mojang.com";
        internal const string LegacyMeta = "https://launchermeta.mojang.com";
        internal const string ManifestPath = "/mc/game/version_manifest_v2.json";

        public static string VersionManifestUrl(SourceInfo s) => s.Host + ManifestPath;

        // 下载页与整合包共用 settings.source。清单和版本 JSON 在 BMCLAPI 上
        // 均保留原始路径，不能再补 /mc/，也不能让仅官方/仅镜像跨源重试。
        internal static string[] VersionMetadataCandidates(string url, int mode)
        {
            string mirror = All.Find(s => s.Kind == SourceKind.BmclApi).Host;
            string path;
            if (url.StartsWith(MojangMeta + "/", StringComparison.OrdinalIgnoreCase)) path = url.Substring(MojangMeta.Length);
            else if (url.StartsWith(LegacyMeta + "/", StringComparison.OrdinalIgnoreCase)) path = url.Substring(LegacyMeta.Length);
            else if (url.StartsWith(mirror + "/v1/packages/", StringComparison.OrdinalIgnoreCase)) path = url.Substring(mirror.Length);
            else return new[] { url };
            if (mode == 1) return new[] { MojangMeta + path, LegacyMeta + path };
            if (mode == 2) return new[] { mirror + path };
            return new[] { mirror + path, MojangMeta + path, LegacyMeta + path };
        }

        /// <summary>将官方 URL 转换为当前源的等价 URL。</summary>
        public static string Map(SourceInfo s, string officialUrl)
        {
            if (officialUrl == null) return null;
            if (s.Kind == SourceKind.Official) return officialUrl;

            // 资源文件 objects：resources.download.minecraft.net/<hh>/<hash>
            const string resPrefix = "https://resources.download.minecraft.net/";
            if (officialUrl.StartsWith(resPrefix, StringComparison.OrdinalIgnoreCase))
            {
                string tail = officialUrl.Substring(resPrefix.Length);
                if (s.Kind == SourceKind.BmclApi) return s.Host + "/assets/" + tail;
                return s.Host + "/assets/" + tail;
            }

            // 版本 JSON / jar：piston-meta 或 launchermeta
            const string pistonMeta = "https://piston-meta.mojang.com/";
            if (officialUrl.StartsWith(pistonMeta, StringComparison.OrdinalIgnoreCase))
                return s.Host + "/mc/" + RemapPistonPath(officialUrl.Substring(pistonMeta.Length));

            const string launcherMeta = "https://launchermeta.mojang.com/";
            if (officialUrl.StartsWith(launcherMeta, StringComparison.OrdinalIgnoreCase))
                return s.Host + "/mc/" + officialUrl.Substring(launcherMeta.Length);

            const string launcher = "https://launcher.mojang.com/";
            if (officialUrl.StartsWith(launcher, StringComparison.OrdinalIgnoreCase))
                return s.Host + "/" + officialUrl.Substring(launcher.Length);

            const string libs = "https://libraries.minecraft.net/";
            if (officialUrl.StartsWith(libs, StringComparison.OrdinalIgnoreCase))
            {
                string tail = officialUrl.Substring(libs.Length);
                // BMCLAPI 的库镜像把 group 的 . 换成 /
                if (s.Kind == SourceKind.BmclApi) return s.Host + "/maven/" + DartToSlash(tail);
                return s.Host + "/libraries/" + tail;
            }

            return officialUrl;
        }

        private static string RemapPistonPath(string path)
        {
            // v1/packages/... 与 v2/objects/... 在镜像上保持不变
            return path;
        }

        /// <summary>BMCLAPI 的 maven 镜像把 net/minecraft/xxx 之类路径保留原样，仅 . 转 /。</summary>
        private static string DartToSlash(string path)
        {
            int lastSlash = path.LastIndexOf('/');
            int lastDot = path.LastIndexOf('.');
            if (lastDot > lastSlash) return path; // 已含扩展名且没有 dot-group
            return path;
        }

        public static string Map(SourceInfo s, string officialUrl, bool forLibrary)
        {
            if (s.Kind == SourceKind.BmclApi && forLibrary)
            {
                const string libs = "https://libraries.minecraft.net/";
                if (officialUrl != null && officialUrl.StartsWith(libs, StringComparison.OrdinalIgnoreCase))
                    return s.Host + "/maven/" + officialUrl.Substring(libs.Length);
            }
            return Map(s, officialUrl);
        }
    }

    public enum JobState { Idle, Running, Paused, Done, Failed, Cancelled }

    /// <summary>下载任务的进度快照。</summary>
    public class TaskProgress
    {
        public string Phase = "准备中";
        public long TotalBytes;
        public long DoneBytes;
        public int TotalFiles;
        public int DoneFiles;
        public int FailedFiles;
        public double SpeedBps;
        public double OverallPercent;
        public bool ByteTotalExact;
        internal TaskProgress EtaDownload;
        // Composite install tasks can combine independently progressing branches.
        // When present, this is the weighted completion ratio for the whole task;
        // file/byte counters remain useful for display and diagnostics.
        internal double? PercentOverride;
        public double Percent
        {
            get
            {
                if (PercentOverride.HasValue)
                    return Math.Max(0, Math.Min(100, PercentOverride.Value));
                if (TotalBytes > 0 && (TotalFiles <= 1 || ByteTotalExact)) return Math.Max(0, Math.Min(100, DoneBytes * 100.0 / TotalBytes));
                if (TotalFiles > 0)
                    return Math.Min(100, TotalFiles == 0 ? 0 : DoneFiles * 100.0 / TotalFiles);
                if (TotalBytes > 0) return Math.Min(100, DoneBytes * 100.0 / TotalBytes);
                return 0;
            }
        }

        public TaskProgress Clone()
        {
            return (TaskProgress)MemberwiseClone();
        }
    }

    /// <summary>可取消的后台任务：支持暂停、恢复、取消，并聚合进度与速度。</summary>
    public abstract class Job
    {
        private readonly object _sync = new object();
        private readonly ManualResetEvent _resume = new ManualResetEvent(true);
        private readonly CancellationTokenSource _cancelSource = new CancellationTokenSource();
        private volatile bool _cancelled;
        private TaskProgress _progress = new TaskProgress();
        private long _lastBytes;
        private long _speedBytes;
        private DateTime _lastTick = DateTime.UtcNow;
        private volatile JobState _state = JobState.Idle;
        private double overallStart, overallEnd = 99;
        private bool _hasDeclaredTotalBytes;

        public IDisposable ScopeProgress(double start, double end)
        {
            lock (_sync)
            {
                var scope = new ProgressScope(this, overallStart, overallEnd);
                double width = overallEnd - overallStart;
                overallEnd = overallStart + width * end / 100;
                overallStart += width * start / 100;
                _progress = new TaskProgress { Phase = _progress.Phase };
                _hasDeclaredTotalBytes = false;
                return scope;
            }
        }

        private sealed class ProgressScope : IDisposable
        {
            private readonly Job job;
            private readonly double start, end;
            internal ProgressScope(Job job, double start, double end) { this.job = job; this.start = start; this.end = end; }
            public void Dispose()
            {
                lock (job._sync)
                {
                    job.overallStart = start; job.overallEnd = end;
                    job._progress = new TaskProgress { Phase = job._progress.Phase };
                    job._hasDeclaredTotalBytes = false;
                }
            }
        }

        public event Action<Job, TaskProgress> ProgressChanged;
        public event Action<Job> StateChanged;

        public string Title { get; protected set; }
        public Exception Failure { get; protected set; }
        public CancellationToken CancellationToken { get { return _cancelSource.Token; } }
        public TaskProgress Progress
        {
            get
            {
                lock (_sync)
                {
                    var progress = _progress.Clone();
                    progress.OverallPercent = overallStart + (overallEnd - overallStart) * progress.Percent / 100;
                    return progress;
                }
            }
        }
        public JobState State { get { return _state; } }
        public bool IsCancelled { get { return _cancelled; } }

        protected Job(string title) { Title = title; }

        /// <summary>人类可读的当前阶段。</summary>
        public string Phase
        {
            get { return Progress.Phase; }
            set { lock (_sync) { _progress.Phase = value; } RaiseProgress(); }
        }

        /// <summary>记录一个文件的完成情况。</summary>
        public void AddFile(long bytes)
        {
            lock (_sync)
            {
                _progress.DoneFiles++;
                _progress.TotalFiles = Math.Max(_progress.TotalFiles, _progress.DoneFiles);
                _progress.DoneBytes += bytes;
            }
            RaiseProgress();
        }

        /// <summary>记录当前阶段中已完成处理但失败的文件数。</summary>
        public void AddFailedFile()
        {
            lock (_sync) { _progress.FailedFiles++; }
            RaiseProgress();
        }

        public void SetTotals(int totalFiles, long totalBytes, bool byteTotalExact = false)
        {
            lock (_sync)
            {
                if (totalFiles > 0) _progress.TotalFiles = totalFiles;
                if (totalBytes > 0)
                {
                    _progress.TotalBytes = totalBytes;
                    _progress.ByteTotalExact = totalFiles <= 1 || byteTotalExact;
                    _hasDeclaredTotalBytes = true;
                }
            }
            RaiseProgress();
        }

        public void BeginPhase(string phase, int files, long bytes, bool byteTotalExact = false)
        {
            lock (_sync)
            {
                _progress = new TaskProgress
                {
                    Phase = phase, TotalFiles = files, TotalBytes = bytes,
                    ByteTotalExact = bytes > 0 && (files <= 1 || byteTotalExact),
                };
                _hasDeclaredTotalBytes = bytes > 0;
                _lastBytes = _speedBytes;
                _lastTick = DateTime.UtcNow;
            }
            RaiseProgress();
        }

        /// <summary>
        /// Publishes an aggregate snapshot from independent child jobs without making
        /// those jobs share phase counters or progress scopes.
        /// </summary>
        public void ReportProgressSnapshot(TaskProgress snapshot, double percent, string phase = null)
        {
            if (snapshot == null) snapshot = new TaskProgress();
            lock (_sync)
            {
                _progress = snapshot.Clone();
                if (!string.IsNullOrEmpty(phase)) _progress.Phase = phase;
                _progress.PercentOverride = Math.Max(0, Math.Min(100, percent));
                _hasDeclaredTotalBytes = _progress.TotalBytes > 0;
            }
            RaiseProgress();
        }

        public void AddTotalBytes(long bytes)
        {
            if (bytes <= 0) return;
            lock (_sync)
            {
                _progress.TotalBytes += bytes;
                _progress.ByteTotalExact = _progress.TotalFiles <= 1;
            }
            RaiseProgress();
        }

        /// <summary>Corrects a file-size estimate when a missing file is replaced by a compatible newer file.</summary>
        public void AdjustTotalBytes(long delta)
        {
            if (delta == 0) return;
            lock (_sync)
            {
                long next = _progress.TotalBytes + delta;
                _progress.TotalBytes = Math.Max(0, next);
                _progress.ByteTotalExact = _progress.TotalFiles <= 1;
            }
            RaiseProgress();
        }

        /// <summary>将已知单文件大小计入阶段总量；若阶段已提供聚合总量则避免重复计算。</summary>
        public void AddFileTotalBytes(long bytes)
        {
            if (bytes <= 0) return;
            lock (_sync)
            {
                if (!_hasDeclaredTotalBytes)
                {
                    _progress.TotalBytes += bytes;
                    _progress.ByteTotalExact = _progress.TotalFiles <= 1;
                }
            }
            RaiseProgress();
        }

        /// <summary>在线程内推进少量字节（大文件流式下载时调用）。</summary>
        public void AddBytes(long bytes)
        {
            lock (_sync) { _progress.DoneBytes += bytes; if (bytes > 0 && !FileTransfer.RestoredProgress.Value) _speedBytes += bytes; }
        }

        /// <summary>下载线程中周期性调用：检查取消、等待暂停、刷新速度。</summary>
        public void Pump()
        {
            if (_cancelled) throw new OperationCanceledException("任务已取消");
            if (!_resume.WaitOne(0))
            {
                Phase = "已暂停";
                _resume.WaitOne();
                if (_cancelled) throw new OperationCanceledException("任务已取消");
            }
            RaiseProgress();
        }

        public void Pause()
        {
            if (_state == JobState.Running)
            {
                _resume.Reset();
                _state = JobState.Paused;
                RaiseState();
            }
        }

        public void Resume()
        {
            if (_state == JobState.Paused)
            {
                _resume.Set();
                _state = JobState.Running;
                RaiseState();
            }
        }

        public void Cancel()
        {
            _cancelled = true;
            _resume.Set();
            try { _cancelSource.Cancel(); } catch { }
        }

        public void RunAsync(Action onDone)
        {
            _state = JobState.Running;
            _lastTick = DateTime.UtcNow;
            _lastBytes = _speedBytes;
            RaiseState();
            var t = new Thread(() =>
            {
                var performance = DownloadPerformance.Begin("job");
                try
                {
                    Execute();
                    _state = _cancelled ? JobState.Cancelled : JobState.Done;
                }
                catch (OperationCanceledException)
                {
                    _state = JobState.Cancelled;
                    Log.Warn(Title + "：已取消");
                }
                catch (Exception ex)
                {
                    Failure = ex;
                    _state = JobState.Failed;
                    Log.Error(Title + "：失败", ex);
                }
                finally
                {
                    performance.Outcome(_state.ToString());
                    performance.Dispose();
                    RaiseState();
                    if (onDone != null)
                    {
                        try { onDone(); } catch (Exception ex) { Log.Error("任务回调异常", ex); }
                    }
                }
            });
            t.IsBackground = true;
            t.Name = Title;
            t.Start();
        }

        protected abstract void Execute();

        private void RaiseProgress()
        {
            lock (_sync)
            {
                DateTime now = DateTime.UtcNow;
                double secs = (now - _lastTick).TotalSeconds;
                if (secs >= 0.35)
                {
                    double inst = (_speedBytes - _lastBytes) / secs;
                    if (inst < 0) inst = 0;
                    _progress.SpeedBps = _progress.SpeedBps <= 0 ? inst : _progress.SpeedBps * 0.65 + inst * 0.35;
                    _lastTick = now;
                    _lastBytes = _speedBytes;
                }
            }
            var h = ProgressChanged;
            if (h != null)
            {
                try { h(this, Progress); } catch { }
            }
        }

        private void RaiseState()
        {
            var h = StateChanged;
            if (h != null)
            {
                try { h(this); } catch { }
            }
        }
    }

    /// <summary>进度节流器：避免 UI 被高频进度刷新淹没。</summary>
    public class Throttle
    {
        private DateTime _last = DateTime.MinValue;
        private readonly double _intervalMs;
        public Throttle(double intervalMs) { _intervalMs = intervalMs; }
        public bool Check()
        {
            DateTime now = DateTime.UtcNow;
            if ((now - _last).TotalMilliseconds < _intervalMs) return false;
            _last = now;
            return true;
        }
    }

    public static class Num
    {
        public static string Format(double v, int digits)
        {
            return v.ToString("N" + digits, CultureInfo.InvariantCulture);
        }
    }
}
