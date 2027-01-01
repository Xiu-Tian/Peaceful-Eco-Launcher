using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Geode.Core
{
    internal enum ArtifactSizePolicy { Required, Hint }
    internal sealed class CurseForgeFileUnavailableException : IOException
    {
        internal CurseForgeFileUnavailableException(string message, Exception innerException) : base(message, innerException) { }
    }
    // Shared by vanilla installation and community downloads. Independent implementation:
    // bounded connections, checked HTTP ranges, slow-route failover and final hash validation.
    internal static class FileTransfer
    {
        private static int active;
        private static long wireBytes, assistSampleAt, assistSampleBytes, assistSequence;
        private static double assistSpeedFloor = 256 * 1024;
        private static readonly AsyncLocal<bool> SimulateBrowserHeaders = new AsyncLocal<bool>();
        private static readonly Queue<double> AssistRates = new Queue<double>();
        private static readonly Dictionary<object, (long ticket, long at)> AssistOffers =
            new Dictionary<object, (long, long)>();
        // Count waiters as well as the owner. Removing on Release alone would let a
        // new caller create a second semaphore while an existing waiter wakes up.
        private sealed class DestinationGate
        {
            internal readonly SemaphoreSlim Semaphore = new SemaphoreSlim(1, 1);
            internal int Users;
        }
        private static readonly Dictionary<string, DestinationGate> destinations =
            new Dictionary<string, DestinationGate>(StringComparer.OrdinalIgnoreCase);
        private sealed class RangeUnsupported : IOException { }
        private sealed class PackLengthChanged : IOException
        {
            internal readonly long Actual;
            internal PackLengthChanged(long actual) { Actual = actual; }
        }
        // Only callers that explicitly opt in treat size as a planning hint.
        private static readonly AsyncLocal<long> ArtifactLengthHint = new AsyncLocal<long>();
        private static readonly AsyncLocal<long> PinnedArchiveLimit = new AsyncLocal<long>();
        // Each URL describes one artifact here. Do not turn a file-specific
        // 404/410 into a ban on unrelated files from the same host.
        private sealed class TransferRoutes
        {
            private readonly ConcurrentDictionary<string, HttpStatusException> missing =
                new ConcurrentDictionary<string, HttpStatusException>(StringComparer.Ordinal);
            private readonly ConcurrentDictionary<string, long> slowUntil =
                new ConcurrentDictionary<string, long>(StringComparer.Ordinal);
            private readonly ConcurrentDictionary<string, byte> rangeDenied =
                new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
            private readonly ConcurrentDictionary<string, (long Ticks, int Count)> stalls =
                new ConcurrentDictionary<string, (long, int)>(StringComparer.Ordinal);
            private int tailProbe;
            private readonly bool modpack;
            internal readonly bool CleanPackRetry;
            internal TransferRoutes(string path) : this(path, false) { }
            internal TransferRoutes(string path, bool cleanPackRetry)
            {
                modpack = IsModpackContent(path);
                CleanPackRetry = cleanPackRetry;
            }
            internal bool IsMissing(string url) => missing.ContainsKey(url);
            internal bool RangeDenied(string url) => rangeDenied.ContainsKey(url);
            internal void DenyRange(string url) => rangeDenied.TryAdd(url, 0);
            internal HttpStatusException MissingError => missing.Values.FirstOrDefault();
            internal bool IsSlow(string url, bool proxy) =>
                (stalls.TryGetValue(Key(url, proxy), out var state) && state.Count >= 2
                    && DownloadPerformance.Now - state.Ticks < 25L * System.Diagnostics.Stopwatch.Frequency)
                || (slowUntil.TryGetValue(Key(url, proxy), out long until) && until > DateTime.UtcNow.Ticks);
            internal bool ClaimTailProbe() => Interlocked.CompareExchange(ref tailProbe, 1, 0) == 0;
            internal void ReleaseTailProbe() => Volatile.Write(ref tailProbe, 0);
            private static string Key(string url, bool proxy) => (proxy ? "p|" : "d|") + url;
            internal void Success(string url, bool proxy) => slowUntil.TryRemove(Key(url, proxy), out _);
            internal void Failure(string url, bool proxy, Exception error)
            {
                if (error is HttpStatusException status && status.IsNotFound)
                    missing.TryAdd(url, status);
                else if (modpack && (error is TimeoutException || IsRetryableNetworkFailure(error)
                    || error is EndOfStreamException))
                {
                    slowUntil[Key(url, proxy)] = DateTime.UtcNow.AddSeconds(8).Ticks;
                    if (IsConnectionTimeout(error))
                    {
                        long now = DownloadPerformance.Now;
                        long window = 25L * System.Diagnostics.Stopwatch.Frequency;
                        stalls.AddOrUpdate(Key(url, proxy), (now, 1),
                            (_, old) => now - old.Ticks < window ? (Math.Max(now, old.Ticks), Math.Min(2, old.Count + 1)) : (now, 1));
                    }
                }
            }
        }

        private static bool IsModpackContent(string destination) => DownloadPerformance.Group(destination) == "modpack-files";

        private static bool SupportsElasticTransferGroup(string group)
        {
            switch (group)
            {
                case "modpack-files": case "modpack-archive": case "client-or-loader-jar": case "libraries":
                case "pack-vanilla-runtime": case "loader-installer":
                case "forge-processor-dependencies": case "forge-prefetch-dependencies":
                    return true;
                default: return false;
            }
        }
        private sealed class RoutesExhausted : IOException
        {
            public readonly bool HadTransientFailure;
            public RoutesExhausted(string message, bool hadTransientFailure, Exception innerException) : base(message, innerException)
            { HadTransientFailure = hadTransientFailure; }
        }

        internal static bool IsRetryableNetworkFailure(Exception error)
        {
            if (error is OperationCanceledException || IsDiskFull(error)) return false;
            for (var current = error; current != null; current = current.InnerException)
            {
                if (current is RoutesExhausted exhausted) return exhausted.HadTransientFailure;
                if (current is TimeoutException || current is System.Net.Sockets.SocketException) return true;
                if (current is HttpStatusException http)
                    return http.Status == 408 || http.Status == 429 || http.Status >= 500;
                if (current is WebException web)
                    switch (web.Status)
                    {
                        case WebExceptionStatus.ConnectFailure:
                        case WebExceptionStatus.ConnectionClosed:
                        case WebExceptionStatus.ReceiveFailure:
                        case WebExceptionStatus.SendFailure:
                        case WebExceptionStatus.KeepAliveFailure:
                        case WebExceptionStatus.NameResolutionFailure:
                        case WebExceptionStatus.ProxyNameResolutionFailure:
                        case WebExceptionStatus.Timeout:
                            return true;
                    }
            }
            return false;
        }

        // A permanent HTTP rejection can be caused by a proxy or egress route
        // (not only by the origin). Keep it scoped to the URL + channel so a
        // 403 from the system proxy does not suppress a direct retry.
        internal static string UnavailableRouteKey(string url, bool proxy)
            => (proxy ? "proxy|" : "direct|") + (url ?? "");

        internal static bool ShouldPersistCheckpoint(bool trusted, bool checkedArtifact, long expectedSize)
            => !(trusted && !checkedArtifact && expectedSize > 0 && expectedSize <= 1024 * 1024);
        internal static readonly AsyncLocal<bool> RestoredProgress = new AsyncLocal<bool>();
        private static void RestoreProgress(Action<long> progress, long bytes)
        {
            DownloadPerformance.Count("progress.local-credit", bytes);
            bool previous = RestoredProgress.Value;
            try { RestoredProgress.Value = true; if (progress != null) progress(bytes); }
            finally { RestoredProgress.Value = previous; }
        }

        public static bool IsUsable(string path, string sha1, long size)
            => CheckExisting(path, sha1, size, CancellationToken.None);

        private static bool CheckExisting(string path, string sha1, long size, CancellationToken ct)
        {
            path = U.IoPath(path);
            if (!File.Exists(path)) return false;
            try
            {
                using (var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    if (input.Length <= 0 || (size > 0 && input.Length != size)) return false;
                    if (!string.IsNullOrEmpty(sha1))
                        using (DownloadPerformance.Measure("verify.sha1.existing"))
                        using (var hash = SHA1.Create())
                        {
                            DownloadPerformance.Count("verify.sha1.existing-bytes", input.Length);
                            return string.Equals(U.Hex(hash.ComputeHash(input)), sha1, StringComparison.OrdinalIgnoreCase);
                        }
                    if (path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                    {
                        ZipIntegrity.Verify(input, ct);
                        return true;
                    }
                    // Maven loader metadata may omit the hash even when size is known. A readable JAR's
                    // central directory distinguishes an installed library from a truncated file.
                    if (string.Equals(Path.GetExtension(path), ".jar", StringComparison.OrdinalIgnoreCase))
                        using (var archive = new ZipArchive(input, ZipArchiveMode.Read, false))
                            return archive.Entries.Count > 0;
                    return true;
                }
            }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
            catch (InvalidDataException) { return false; }
            catch (IOException ex) { throw new IOException("无法读取并校验文件，请关闭占用它的游戏后重试：" + path, ex); }
        }

        private static bool IsUsableArtifact(string path, string sha1, long size,
            Action<string, CancellationToken> verifyArtifact, CancellationToken ct)
        {
            if (verifyArtifact == null) return CheckExisting(path, sha1, size, ct);
            path = U.IoPath(path);
            if (!File.Exists(path)) return false;
            try { verifyArtifact(path, ct); return true; }
            catch (InvalidDataException) { return false; }
        }

        // 抢不到连接槽时最多等这么久。正常情况 64 个槽位不会同时卡住 5 分钟；一旦超过，
        // 说明有槽位泄漏或对端完全无响应。宁可让这一个文件失败并留下原因，
        // 也不要让整个安装任务无声停住（界面表现为停在某个文件、速率显示 —）。
        private const int SlotWaitTimeoutMs = 300000;
        private const int LockWaitTimeoutMs = 120000;
        private static readonly object SlotGate = new object();
        private static readonly LinkedList<SlotWaiter> CriticalWaiters = new LinkedList<SlotWaiter>();
        private static readonly LinkedList<SlotWaiter> RegularWaiters = new LinkedList<SlotWaiter>();
        private static int criticalStreak;

        private sealed class SlotWaiter
        {
            internal int Limit;
            /// <summary>用户设置的线程数上限：自适应限流压到很低时，排队过久的请求用它兜底，避免被饿死。</summary>
            internal int FullLimit;
            internal long Started;
            internal LinkedListNode<SlotWaiter> Node;
            internal readonly TaskCompletionSource<bool> Ready =
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        private static bool IsCriticalSlot(string group) => group == "metadata" || group == "asset-index"
            || group == "pack-vanilla-runtime"
            || group == "client-or-loader-jar" || group == "loader-installer" || group == "forge-processor-dependencies";

        /// <summary>
        /// 按"实测吞吐增益"自适应决定并发连接数，而不是把用户设的线程数直接用到每一条分片上。
        /// 低带宽线路上 64 条并发只会把带宽切碎（实测 2 Mbps 拆 64 份 = 每份几 KB/s），
        /// 这里从小并发起步，只有"加并发确实带来了吞吐提升"才继续加，否则立刻回退并保持。
        /// </summary>
        private static class AdaptivePieces
        {
            private static readonly object Gate = new object();
            private const long SampleWindowMs = 2000;
            /// <summary>停在最佳并发后，每隔这么多个采样窗口再往上探一次。</summary>
            private const int ProbeEverySamples = 2;
            /// <summary>并发下限：低于这个数就没必要再降（实测再低只会更慢）。</summary>
            private const int MinConcurrent = 8;
            /// <summary>起步并发：先开够再按实测收益收敛，与 PCL 的多线程策略一致。</summary>
            private const int StartConcurrent = 16;
            private static int permit = StartConcurrent;
            private static int bestPermit = StartConcurrent;
            private static int cap;
            private static long sampleAt;
            private static long sampleWire;
            private static double lastRate;
            private static double bestRate;
            private static int samples;

            internal static int Permit { get { lock (Gate) return permit; } }

            /// <summary>当前允许的并发上限：不超过用户设置的线程数。</summary>
            internal static int Resolve(int threadLimit)
            {
                lock (Gate)
                {
                    threadLimit = Math.Max(1, threadLimit);
                    if (cap != threadLimit)
                    {
                        cap = threadLimit;
                        permit = Math.Max(1, Math.Min(cap, StartConcurrent));
                        bestPermit = permit;
                        sampleAt = 0;
                        lastRate = 0;
                        bestRate = 0;
                        samples = 0;
                    }
                    return permit;
                }
            }

            /// <summary>每个采样窗口比较吞吐增益：明显变快就加，没收益就退回历史最佳，并按周期再探一次。</summary>
            internal static void Observe()
            {
                lock (Gate)
                {
                    long now = DownloadPerformance.Now;
                    long hz = System.Diagnostics.Stopwatch.Frequency;
                    long wire = Interlocked.Read(ref wireBytes);
                    if (sampleAt == 0) { sampleAt = now; sampleWire = wire; return; }
                    long elapsed = now - sampleAt;
                    if (elapsed < SampleWindowMs * hz / 1000) return;
                    double rate = (wire - sampleWire) * (double)hz / Math.Max(1L, elapsed);
                    sampleAt = now;
                    sampleWire = wire;
                    if (lastRate <= 0) { lastRate = rate; bestRate = rate; bestPermit = permit; return; }
                    // 记录历史最好的并发档位：回退时只退到这里，绝不一路衰减到 1 路。
                    if (rate > bestRate * 1.05) { bestRate = rate; bestPermit = permit; }
                    permit = Decide(permit, cap, bestPermit, lastRate, rate);
                    lastRate = rate;
                    // 停在最佳档位后周期性再探一级：条件变好时能重新吃满带宽，
                    // 探高没收益会在下一个窗口自动退回。
                    if (++samples % ProbeEverySamples == 0 && permit < cap) permit++;
                    // 每 5 个采样窗口（约 10 秒）留一行诊断，便于判断是否吃满带宽。
                    if (samples % 5 == 0)
                        Log.Info("下载并发诊断：permit=" + permit + "，活跃流=" + Volatile.Read(ref active)
                            + "，吞吐≈" + Math.Round(rate / 1024 / 1024 * 8, 2) + " Mbps");
                }
            }

            /// <summary>
            /// 纯决策函数：比较上一窗口与本窗口的吞吐，判断"加并发是否真的换来更快"。
            /// 有 15% 以上增益就快速上调；增益不足 5% 时退回历史最佳档位，不会持续衰减。
            /// 下限固定为 MinConcurrent，避免把带宽砍到只剩一两条流。
            /// </summary>
            internal static int Decide(int current, int max, int best, double previousRate, double currentRate)
            {
                int capValue = Math.Max(1, max);
                int floorValue = Math.Min(capValue, MinConcurrent);
                int level = Math.Max(floorValue, Math.Min(capValue, current));
                int bestLevel = Math.Max(floorValue, Math.Min(level, best));
                if (previousRate <= 0) return level;
                double gain = (currentRate - previousRate) / Math.Max(1024.0, previousRate);
                if (gain >= 0.15 && level < capValue) return Math.Min(capValue, level + 2);
                if (gain < 0.05 && level > bestLevel) return Math.Max(floorValue, level - 2);
                return level;
            }

            internal static void Reset()
            {
                lock (Gate) { cap = 0; permit = 4; bestPermit = 4; sampleAt = 0; sampleWire = 0; lastRate = 0; bestRate = 0; samples = 0; }
            }
        }

        private static int EffectiveLimit(int limit, string group)
            => IsCriticalSlot(group) ? Math.Max(1, limit) : Math.Max(1, Math.Min(limit, AdaptivePieces.Resolve(limit)));

        private static LinkedListNode<SlotWaiter> FirstEligible(LinkedList<SlotWaiter> queue)
        {
            long now = DownloadPerformance.Now;
            long hz = System.Diagnostics.Stopwatch.Frequency;
            for (var node = queue.First; node != null; node = node.Next)
            {
                var waiter = node.Value;
                // 自适应并发只用来"别把带宽切碎"，绝不能把已经排队的下载饿死：
                // 排队超过 2 秒就放宽到用户设置的线程上限，否则会一直等到槽位超时直接失败。
                int cap = now - waiter.Started >= 2L * hz
                    ? Math.Max(waiter.Limit, waiter.FullLimit)
                    : waiter.Limit;
                if (active < cap) return node;
            }
            return null;
        }

        private static void GrantWaitingSlots()
        {
            while (true)
            {
                var critical = FirstEligible(CriticalWaiters);
                var regular = FirstEligible(RegularWaiters);
                if (critical == null && regular == null) return;
                bool aged = regular != null && DownloadPerformance.Now - regular.Value.Started >= 4L * System.Diagnostics.Stopwatch.Frequency;
                bool priority = critical != null && (regular == null || !aged || criticalStreak < 4);
                var next = priority ? critical : regular;
                next.List.Remove(next);
                if (priority) criticalStreak = Math.Min(4, criticalStreak + 1);
                else criticalStreak = 0;
                Interlocked.Increment(ref active);
                next.Value.Ready.TrySetResult(true);
            }
        }

        private static void ReleaseSlot()
        {
            lock (SlotGate)
            {
                Interlocked.Decrement(ref active);
                GrantWaitingSlots();
            }
            // 采样放在槽锁外面：Observe 只做算术，但没必要持着调度锁。
            AdaptivePieces.Observe();
        }

        private static async Task<long> Enter(int limit, CancellationToken ct, string group)
        {
            using var performance = DownloadPerformance.Measure("wait.connection-slot");
            using var grouped = DownloadPerformance.Measure("queue.wait|" + group);
            long waitStarted = DownloadPerformance.Now;
            ct.ThrowIfCancellationRequested();
            int slotLimit = EffectiveLimit(limit, group);
            SlotWaiter waiter;
            lock (SlotGate)
            {
                if (active < slotLimit && CriticalWaiters.Count == 0 && RegularWaiters.Count == 0)
                {
                    Interlocked.Increment(ref active);
                    long ticks = DownloadPerformance.Now - waitStarted;
                    DownloadPerformance.TraceWait(ticks);
                    return ticks;
                }
                DownloadPerformance.ObserveSaturation(group);
                waiter = new SlotWaiter { Limit = slotLimit, FullLimit = Math.Max(slotLimit, limit), Started = waitStarted };
                waiter.Node = (IsCriticalSlot(group) ? CriticalWaiters : RegularWaiters).AddLast(waiter);
                GrantWaitingSlots();
            }
            using (var stop = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                stop.CancelAfter(SlotWaitTimeoutMs);
                using (stop.Token.Register(() =>
                {
                    lock (SlotGate)
                    {
                        if (waiter.Node.List == null) return;
                        waiter.Node.List.Remove(waiter.Node);
                        waiter.Ready.TrySetCanceled();
                        GrantWaitingSlots();
                    }
                }))
                try { await waiter.Ready.Task.ConfigureAwait(false); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    DownloadPerformance.Count("queue.timeout|" + group);
                    throw new TimeoutException("等待下载连接槽超时（active=" + Volatile.Read(ref active) + "，limit=" + limit + "）");
                }
            }
            long elapsed = DownloadPerformance.Now - waitStarted;
            DownloadPerformance.TraceWait(elapsed);
            DownloadPerformance.Duration("queue.saturated-wait|" + group, elapsed);
            return elapsed;
        }

        // Metadata and file-body requests must obey the same active-request budget.
        // This lease only reserves a connection slot; it does not alter the file
        // transfer retry, Range, or publication behavior.
        internal static async Task<IDisposable> AcquireRequestSlotAsync(CancellationToken ct)
        {
            int limit = Math.Max(1, Math.Min(64, Pel.Store.LoadSettings().DownloadThreads));
            await Enter(limit, ct, "metadata").ConfigureAwait(false);
            DownloadPerformance.Request(true, "metadata");
            return new RequestSlot();
        }

        private sealed class RequestSlot : IDisposable
        {
            private int disposed;
            public void Dispose()
            {
                if (Interlocked.Exchange(ref disposed, 1) != 0) return;
                DownloadPerformance.Request(false, "metadata");
                ReleaseSlot();
            }
        }
        private static async Task<FileStream> LockFile(string path, CancellationToken ct)
        {
            using var performance = DownloadPerformance.Measure("wait.file-lock");
            var waited = System.Diagnostics.Stopwatch.StartNew();
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                try { return new FileStream(U.IoPath(path), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
                catch (IOException ex)
                {
                    if ((ex.HResult & 65535) != 32 && (ex.HResult & 65535) != 33) throw;
                    if (waited.ElapsedMilliseconds > LockWaitTimeoutMs)
                    {
                        Log.Warn("下载文件锁等待超时：" + path + "；可能有其他启动器实例或残留进程占用同一文件");
                        throw new IOException("下载文件被其他进程占用，等待锁超时：" + path, ex);
                    }
                    await Task.Delay(100, ct).ConfigureAwait(false);
                }
            }
        }

        public static List<string> ResourceCandidates(IEnumerable<string> urls)
        {
            var result = new List<string>();
            foreach (string url in urls)
            {
                if (string.IsNullOrWhiteSpace(url)) continue;
                Uri uri;
                bool canUseMirror = Uri.TryCreate(url, UriKind.Absolute, out uri) && Pel.Store.SourceMode() != 1
                    && ((uri.Host.Equals("cdn.modrinth.com", StringComparison.OrdinalIgnoreCase)
                            && !uri.AbsolutePath.EndsWith(".mrpack", StringComparison.OrdinalIgnoreCase))
                        || (uri.Host.EndsWith(".forgecdn.net", StringComparison.OrdinalIgnoreCase)
                            && uri.AbsolutePath.StartsWith("/files/", StringComparison.Ordinal)));
                // PCL2 keeps the manifest/provider URL first. Mirrors are only
                // a later fallback; never let a global speed history reorder it.
                result.Add(url);
                if (canUseMirror)
                    result.Add("https://mod.mcimirror.top" + uri.PathAndQuery);
            }
            return result.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        internal static List<string> OrderTransferRoutes(IEnumerable<string> candidates)
        {
            // Candidate order is part of the manifest contract. PCL2 does not
            // promote a previously fast host or demote a source because another
            // file timed out; host health is local to the current file instead.
            var result = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string url in candidates ?? Enumerable.Empty<string>())
                if (!string.IsNullOrWhiteSpace(url) && seen.Add(url)) result.Add(url);
            return result;
        }

        // Match PCL 2.13.1.1's Modrinth-pack source construction: repair
        // CurseForge's stale edge/media host to mediafilez first, keep the
        // remaining official candidates in manifest order, and append mirrors
        // only after all official URLs. Do not let generic speed ranking promote
        // a flaky mirror ahead of a known-good provider URL.
        internal static List<string> ModpackResourceCandidates(IEnumerable<string> candidates)
            => ModpackResourceCandidates(candidates, PackSourcePreference());

        /// <summary>读取"下载源"设置：2=仅 BMCLAPI 镜像，1=仅官方，0=自动。</summary>
        private static int PackSourcePreference()
        {
            try { return Pel.Store.LoadSettings().Source; } catch { return 0; }
        }

        internal static List<string> ModpackResourceCandidates(IEnumerable<string> candidates, int source)
        {
            var providerUrls = new List<string>();
            var suppliedMirrors = new List<string>();
            foreach (string url in candidates ?? Enumerable.Empty<string>())
            {
                if (string.IsNullOrWhiteSpace(url)) continue;
                // Never rewrite a signed or credential-bearing provider URL.
                if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
                {
                    if (uri.Host.Equals("mod.mcimirror.top", StringComparison.OrdinalIgnoreCase))
                    { suppliedMirrors.Add(url); continue; }
                    if (uri.Query.Length != 0 || uri.UserInfo.Length != 0 || !uri.IsDefaultPort)
                    { providerUrls.Add(url); continue; }
                    if (uri.Host.Equals("edge.forgecdn.net", StringComparison.OrdinalIgnoreCase)
                        || uri.Host.Equals("media.forgecdn.net", StringComparison.OrdinalIgnoreCase)
                        || uri.Host.EndsWith("-service.overwolf.wtf", StringComparison.OrdinalIgnoreCase))
                    {
                        // Prefer the mediafilez route, but retain the official edge host as
                        // an authenticated fallback. CurseForge now requires x-api-key on
                        // CDN requests; edge.forgecdn.net is the documented download host.
                        providerUrls.Add(new UriBuilder(uri) { Host = "mediafilez.forgecdn.net" }.Uri.AbsoluteUri);
                        if (uri.Host.Equals("edge.forgecdn.net", StringComparison.OrdinalIgnoreCase))
                            providerUrls.Add(uri.AbsoluteUri);
                        continue;
                    }
                }
                providerUrls.Add(url);
            }

            var ordered = new List<string>();
            // CDN object names can differ by case even on Windows.
            var seen = new HashSet<string>(StringComparer.Ordinal);
            Action<string> add = value =>
            {
                if (!string.IsNullOrWhiteSpace(value) && seen.Add(value)) ordered.Add(value);
            };
            var mirrorUrls = new List<string>();
            foreach (string url in providerUrls)
            {
                if (!Uri.TryCreate(url, UriKind.Absolute, out var origin) || origin.Scheme != Uri.UriSchemeHttps
                    || origin.Query.Length != 0 || origin.UserInfo.Length != 0 || !origin.IsDefaultPort) continue;
                string prefix;
                switch (origin.Host)
                {
                    case "api.modrinth.com": case "staging-api.modrinth.com": prefix = "/modrinth"; break;
                    case "api.curseforge.com": prefix = "/curseforge"; break;
                    case "cdn.modrinth.com": case "edge.forgecdn.net": case "mediafilez.forgecdn.net":
                    case "media.forgecdn.net": prefix = ""; break;
                    default: continue;
                }
                mirrorUrls.Add("https://mod.mcimirror.top" + prefix + origin.AbsolutePath);
            }
            foreach (string url in providerUrls) add(url);
            // This source setting is for Mojang files. For third-party packs
            // an available provider route always goes before optional mirrors.
            if (source != 1)
            {
                foreach (string mirror in suppliedMirrors) add(mirror);
                foreach (string mirror in mirrorUrls) add(mirror);
            }
            return ordered;
        }

        private sealed class BrowserHeaderScope : IDisposable
        {
            private readonly bool previous;
            internal BrowserHeaderScope(bool enabled)
            {
                previous = SimulateBrowserHeaders.Value;
                if (enabled) SimulateBrowserHeaders.Value = true;
            }
            public void Dispose() { SimulateBrowserHeaders.Value = previous; }
        }

        private static bool IsCurseForgeRoute(string url) => Uri.TryCreate(url, UriKind.Absolute, out var uri)
            && (uri.Host.EndsWith(".forgecdn.net", StringComparison.OrdinalIgnoreCase)
                || (uri.Host.Equals("mod.mcimirror.top", StringComparison.OrdinalIgnoreCase) && uri.AbsolutePath.StartsWith("/files/", StringComparison.Ordinal)));

        private static bool IsModrinthRoute(string url) => Uri.TryCreate(url, UriKind.Absolute, out var uri)
            && (uri.Host.Equals("cdn.modrinth.com", StringComparison.OrdinalIgnoreCase)
                || (uri.Host.Equals("mod.mcimirror.top", StringComparison.OrdinalIgnoreCase) && uri.AbsolutePath.StartsWith("/data/", StringComparison.Ordinal)));

        public static async Task<long> DownloadAsync(IEnumerable<string> candidates, string dest, string sha1, long size,
            Action<long> progress, CancellationToken ct)
        { return await DownloadAsync(candidates, dest, sha1, size, progress, ct, null, null).ConfigureAwait(false); }

        internal static Task DownloadVerifiedArtifactAsync(IEnumerable<string> candidates, string dest, string sha1,
            long size, ArtifactSizePolicy sizePolicy, Action<long> progress, CancellationToken ct,
            IDictionary<string, string> requestHeaders = null)
        { return DownloadVerifiedArtifactCoreAsync(candidates, dest, sha1, size, sizePolicy, progress, ct, requestHeaders, false); }

        internal static Task DownloadVerifiedPackArtifactAsync(IEnumerable<string> candidates, string dest, string sha1,
            long size, ArtifactSizePolicy sizePolicy, Action<long> progress, CancellationToken ct,
            IDictionary<string, string> requestHeaders = null)
        { return DownloadVerifiedArtifactCoreAsync(candidates, dest, sha1, size, sizePolicy, progress, ct, requestHeaders, true); }

        // Some .mrpack entries point to a previous release. Only accept a file
        // identified by the original digest, within the same public CDN project.
        private static async Task<string> ResolvePackUrlAsync(IEnumerable<string> candidates, string sha1, long size, CancellationToken ct)
        {
            const string pattern = @"^https://cdn\.modrinth\.com/data/([A-Za-z0-9]+)/versions/[A-Za-z0-9]+/[^/?#]+$";
            var source = candidates.Select(url => Regex.Match(url ?? "", pattern)).FirstOrDefault(m => m.Success);
            if (source == null) return null;
            string project = source.Groups[1].Value;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(8000);
            try
            {
                var response = await HttpApi.GetJsonAsync(Modrinth.BaseUrl + "/version_file/" + Uri.EscapeDataString(sha1)
                    + "?algorithm=sha1", timeout.Token).ConfigureAwait(false);
                var version = Json.AsObject(response.Json);
                if (version == null || Json.Str(version, "project_id") != project) return null;
                foreach (var row in Json.Arr(version, "files") ?? new List<object>())
                {
                    var file = Json.AsObject(row);
                    if (file == null || (size > 0 && Json.Long(file, "size", 0) != size)) continue;
                    var hashes = Json.Obj(file, "hashes");
                    if (hashes == null || !string.Equals(Json.Str(hashes, "sha1"), sha1, StringComparison.OrdinalIgnoreCase)) continue;
                    var url = Json.Str(file, "url") ?? "";
                    if (Regex.Match(url, pattern).Groups[1].Value == project && !candidates.Contains(url))
                        return url;
                }
            }
            catch (Exception ex)
            {
                ct.ThrowIfCancellationRequested();
                Log.Warn("Modrinth 哈希查询失败，保留原重试策略：" + ex.GetType().Name);
            }
            return null;
        }

        private static async Task DownloadVerifiedArtifactCoreAsync(IEnumerable<string> candidates, string dest, string sha1,
            long size, ArtifactSizePolicy sizePolicy, Action<long> progress, CancellationToken ct,
            IDictionary<string, string> requestHeaders, bool simulateBrowserHeaders)
        {
            using var browserHeaders = new BrowserHeaderScope(simulateBrowserHeaders);
            if (!Pel.LaunchDependencies.HasDigest(sha1))
                throw new InvalidDataException("下载清单缺少有效 SHA-1");
            if (sizePolicy == ArtifactSizePolicy.Required)
            {
                long savedHint = ArtifactLengthHint.Value;
                try
                {
                    ArtifactLengthHint.Value = 0;
                    await DownloadAsync(candidates, dest, sha1, size, progress, ct, requestHeaders).ConfigureAwait(false);
                }
                finally { ArtifactLengthHint.Value = savedHint; }
                return;
            }
            long planned = size > 0 ? size : -1;
            long previousHint = ArtifactLengthHint.Value;
            try
            {
                for (int attempt = 0; ; attempt++)
                {
                    ArtifactLengthHint.Value = planned;
                    long credited = 0;
                    try
                    {
                        await DownloadWithModeAsync(candidates, dest, sha1, planned, bytes =>
                        {
                            Interlocked.Add(ref credited, bytes);
                            progress?.Invoke(bytes);
                        }, ct, requestHeaders, null, null, false, planned <= 0).ConfigureAwait(false);
                        return;
                    }
                    catch (PackLengthChanged ex)
                    {
                        ct.ThrowIfCancellationRequested();
                        long rollback = Interlocked.Read(ref credited);
                        if (rollback != 0) progress?.Invoke(-rollback);
                        if (attempt == 0 && requestHeaders == null && IsModpackContent(dest))
                        {
                            var url = await ResolvePackUrlAsync(candidates, sha1, size, ct).ConfigureAwait(false);
                            if (url != null)
                            {
                                Log.Warn("整合包下载地址与清单大小不符，已按 SHA1 定位同项目文件：" + SafePath(dest));
                                candidates = new[] { url };
                                continue;
                            }
                        }
                        planned = attempt == 0 ? ex.Actual : -1;
                        DownloadPerformance.Count("modpack.manifest-size-replanned");
                    }
                }
            }
            finally { ArtifactLengthHint.Value = previousHint; }
        }

        public static async Task<long> DownloadAsync(IEnumerable<string> candidates, string dest, string sha1, long size,
            Action<long> progress, CancellationToken ct, IDictionary<string, string> requestHeaders, Action<long> discoveredSize = null,
            Action<string, CancellationToken> verifyArtifact = null)
        {
            return await DownloadWithModeAsync(candidates, dest, sha1, size, progress, ct, requestHeaders, discoveredSize,
                verifyArtifact, false, true).ConfigureAwait(false);
        }

        // Vendor metadata pins the URL and digest. No redirect or oversized
        // response (including one without Content-Length) may reach publication.
        internal static async Task<long> DownloadPinnedArchiveAsync(string url, string dest, long maxBytes,
            Action<long> progress, CancellationToken ct, Action<string, CancellationToken> verify)
        {
            if (maxBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maxBytes));
            if (verify == null) throw new ArgumentNullException(nameof(verify));
            long previous = PinnedArchiveLimit.Value;
            try
            {
                PinnedArchiveLimit.Value = maxBytes;
                return await DownloadWithModeAsync(new[] { url }, dest, null, -1, progress, ct,
                    null, null, verify, true, false).ConfigureAwait(false);
            }
            finally { PinnedArchiveLimit.Value = previous; }
        }

        internal static Task<long> DownloadSingleStreamAsync(IEnumerable<string> candidates, string dest, string sha1, long size,
            Action<long> progress, CancellationToken ct)
            => DownloadWithModeAsync(candidates, dest, sha1, size, progress, ct, null, null, null, true, true);

        internal static Task<long> DownloadRecoveryStreamAsync(IEnumerable<string> candidates, string dest, string sha1, long size,
            Action<long> progress, CancellationToken ct)
            => DownloadWithModeAsync(candidates, dest, sha1, size, progress, ct, null, null, null, true, false);

        private static async Task<long> DownloadWithModeAsync(IEnumerable<string> candidates, string dest, string sha1, long size,
            Action<long> progress, CancellationToken ct, IDictionary<string, string> requestHeaders, Action<long> discoveredSize,
            Action<string, CancellationToken> verifyArtifact, bool singleStream, bool allowHedge)
        {
            using var performance = DownloadPerformance.Measure("file.total|" + DownloadPerformance.Group(dest));
            DownloadPerformance.Count("file.requested|" + DownloadPerformance.Group(dest));
            string key = Path.GetFullPath(dest);
            FileStream lease = null;
            string leasePath = null;
            DestinationGate gate;
            lock (destinations)
            {
                if (!destinations.TryGetValue(key, out gate)) destinations.Add(key, gate = new DestinationGate());
                gate.Users++;
            }
            bool acquired = false;
            try
            {
                using (DownloadPerformance.Measure("wait.destination-gate"))
                {
                    await gate.Semaphore.WaitAsync(ct).ConfigureAwait(false);
                    acquired = true;
                }
                ct.ThrowIfCancellationRequested();
                U.EnsureParent(dest);
                leasePath = Path.Combine(Path.GetDirectoryName(key), ".pel-download-" + DownloadResume.Token(key.ToUpperInvariant()).Substring(0, 32) + ".lock");
                lease = await LockFile(leasePath, ct).ConfigureAwait(false);
                if (IsUsableArtifact(dest, sha1, size, verifyArtifact, ct)) { DownloadPerformance.Count("file.cache-hit|" + DownloadPerformance.Group(dest)); return 0; }
                if (verifyArtifact == null && Pel.StagedDownloadReuse.TryCopy(dest, sha1, size, ct)) return 0;
                // 共享缓存：内容寻址且已校验过的文件直接硬链接过来，不再产生网络请求。
                // 复用后仍会重新校验哈希；不匹配时 TryLink 会丢弃链接并返回 false。
                if (verifyArtifact == null && SharedObjectCache.TryLink(sha1, size, dest))
                {
                    long reused = new FileInfo(U.IoPath(dest)).Length;
                    DownloadPerformance.Count("file.shared-reuse|" + DownloadPerformance.Group(dest), reused);
                    return reused;
                }
                Pel.InstallationRollback.TrackDownload(dest);
                long downloaded = await DownloadCoreAsync(candidates, dest, sha1, size, progress, ct, requestHeaders, discoveredSize, verifyArtifact, singleStream, allowHedge).ConfigureAwait(false);
                if (verifyArtifact == null) SharedObjectCache.Store(sha1, size, dest);
                return downloaded;
            }
            finally
            {
                try { if (lease != null) { lease.Dispose(); U.TryDelete(leasePath); } }
                finally
                {
                    if (acquired) gate.Semaphore.Release();
                    lock (destinations)
                    {
                        if (--gate.Users == 0)
                        {
                            destinations.Remove(key);
                            gate.Semaphore.Dispose();
                        }
                    }
                }
            }
        }

        private static async Task<long> DownloadCoreAsync(IEnumerable<string> candidates, string dest, string sha1, long size,
            Action<long> progress, CancellationToken ct, IDictionary<string, string> requestHeaders, Action<long> discoveredSize,
            Action<string, CancellationToken> verifyArtifact, bool singleStream, bool allowHedge)
        {
            ct.ThrowIfCancellationRequested();
            // Authenticated CurseForge links are already authoritative API results. Do not
            // rewrite them through mirrors or race an alternate URL with the credential.
            var urls = requestHeaders == null && PinnedArchiveLimit.Value == 0
                ? (IsModpackContent(dest) ? ModpackResourceCandidates(candidates) : OrderTransferRoutes(ResourceCandidates(candidates)))
                : (candidates ?? Enumerable.Empty<string>()).Where(u => !string.IsNullOrWhiteSpace(u)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (urls.Count == 0) throw new IOException("没有可用下载地址：" + dest);
            int limit = Math.Max(1, Math.Min(64, Pel.Store.LoadSettings().DownloadThreads));
            // Start one connection per file. Only verified, known-size
            // files on eligible sources may claim extra slots for ranges.
            bool elastic = !singleStream && !NeedsAuthenticatedClient(requestHeaders) && verifyArtifact == null
                && size >= 1024 * 1024 && Pel.LaunchDependencies.HasDigest(sha1) && limit > 1
                && MaySplitPackSource(urls[0]);
            int parts = elastic ? Math.Min(PartCountFor(size), limit) : 1;
            U.EnsureParent(dest);
            // Do not append a long nonce to already long Maven filenames.
            string temp = U.IoPath(DownloadResume.CachePath(dest, (sha1 ?? "").ToLowerInvariant(), size));
            FileStream ownership = await LockFile(temp + ".lock", ct).ConfigureAwait(false);
            bool completed = false;
            bool publishValidated = false;
            string publish = U.IoPath(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(dest)), ".pel-" + DownloadResume.Token(Path.GetFullPath(dest).ToUpperInvariant()).Substring(0, 24) + ".part"));
            string destIo = U.IoPath(dest);
            long counted = 0;
            Action<long> report = n => { Interlocked.Add(ref counted, n); if (progress != null) progress(n); };
            try
            {
                if (IsUsableArtifact(dest, sha1, size, verifyArtifact, ct)) { completed = true; return 0; }
                if (!string.IsNullOrEmpty(sha1) && IsUsableArtifact(publish, sha1, size, verifyArtifact, ct))
                {
                    publishValidated = true;
                    long ready = U.FileSize(publish); RestoreProgress(report, ready);
                    if (File.Exists(destIo)) File.Replace(publish, destIo, null); else File.Move(publish, destIo);
                    completed = true; return ready;
                }
                bool cleanPackRetry = false;
                for (int verifyAttempt = 0; ; verifyAttempt++)
                {
                    try { await DownloadTailAware(urls, temp, dest, sha1, size, cleanPackRetry ? 1 : parts, limit, report, ct, requestHeaders, discoveredSize, verifyArtifact,
                        verifyAttempt == 0, allowHedge, cleanPackRetry).ConfigureAwait(false); break; }
                    catch (PackLengthChanged)
                    {
                        DownloadResume.DeleteSet(temp);
                        throw;
                    }
                    catch (InvalidDataException error)
                    {
                        if (verifyArtifact != null || verifyAttempt >= 1) throw;
                        ct.ThrowIfCancellationRequested();
                        cleanPackRetry = IsModpackContent(dest) && error.Data.Contains("PackIntegrityMismatch");
                        DownloadPerformance.TraceRetry();
                        report(-Interlocked.Read(ref counted)); Interlocked.Exchange(ref counted, 0);
                        urls = urls.Skip(1).Concat(urls.Take(1)).ToList();
                        if (cleanPackRetry && requestHeaders == null && ArtifactLengthHint.Value > 0)
                        {
                            var corrected = await ResolvePackUrlAsync(urls, sha1, size, ct).ConfigureAwait(false);
                            if (corrected != null) urls = new List<string> { corrected };
                        }
                        Log.Warn((cleanPackRetry ? "整合包文件校验失败，改用单连接从头下载一次：" : "完整性校验失败，清理后重新下载一次：") + SafePath(dest));
                    }
                }
                ct.ThrowIfCancellationRequested();
                long length = U.FileSize(temp);
                // Attempt validates size/hash before a candidate can win the race.
                // Do not reread the complete file for the same validation here.
                // Another launcher process may have completed this shared library meanwhile.
                if (!IsUsableArtifact(dest, sha1, size, verifyArtifact, ct))
                {
                    // Cache and destination can reside on different volumes. Publish
                    // from a sibling staging file so final replacement stays atomic.
                    U.TryDelete(publish);
                    using var publishing = DownloadPerformance.Measure("disk.publish|" + DownloadPerformance.Group(dest));
                    bool moved = false;
                    if (string.Equals(Path.GetPathRoot(temp), Path.GetPathRoot(dest), StringComparison.OrdinalIgnoreCase))
                        try { File.Move(temp, publish); moved = true; }
                        catch (IOException ex) { if ((ex.HResult & 65535) != 17) throw; }
                    if (!moved) using (var input = File.OpenRead(temp))
                    using (var output = new FileStream(publish, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    { await input.CopyToAsync(output, 65536, ct).ConfigureAwait(false); output.Flush(true); }
                    publishValidated = true;
                    ct.ThrowIfCancellationRequested();
                    if (File.Exists(destIo)) File.Replace(publish, destIo, null); else File.Move(publish, destIo);
                }
                completed = true;
                return length;
            }
            finally
            {
                if (completed || string.IsNullOrEmpty(sha1)) DownloadResume.DeleteSet(temp);
                // A validated sibling may be the only surviving complete copy after
                // a failed rename. Keep it when a reliable hash can verify it later.
                if (!publishValidated || completed || string.IsNullOrEmpty(sha1)) U.TryDelete(publish);
                foreach (string piece in PartPieces(temp))
                    if (U.FileSize(piece) == 0) DownloadResume.Delete(piece);
                ownership.Dispose();
                U.TryDelete(temp + ".lock");
            }
        }

        /// <summary>分片数上限；PartCountFor 决定实际分片，临时分片清理按这个上限遍历。</summary>
        internal const int MaxPartCount = 20;
        internal const int MaxElasticPieces = 128;

        /// <summary>
        /// 单个分片的吞吐受"往返延迟 + 单连接限速"限制，分片太少就吃不满带宽：
        /// 一个 200MB 的 Java 包用 4 片，在 200ms 延迟的线路上单连接常常只有几百 KB/s。
        /// 按体积分档：1、4、16、64 MiB 起分别用 4、8、16、20 片。
        /// 最终仍受全局并发上限约束，不会突破用户设置的连接总数。
        /// </summary>
        private static int PartCountFor(long size)
        {
            if (size >= 64L * 1024 * 1024) return MaxPartCount;
            if (size >= 16L * 1024 * 1024) return 16;
            if (size >= 4L * 1024 * 1024) return 8;
            if (size >= 1024 * 1024) return 4;
            return 1;
        }

        /// <summary>临时文件与所有可能存在的分片路径，用于清理零字节残留。</summary>
        private static IEnumerable<string> PartPieces(string temp)
        {
            yield return temp;
            yield return temp + ".hedge";
            for (int i = 0, count = DownloadResume.ElasticCheckpointCount(temp); i < count; i++) yield return temp + "." + i;
        }

        private static readonly Random Jitter = new Random();

        /// <summary>
        /// 请求是否真的携带了需要保密的请求头。只有这种情况才必须禁用重定向
        /// （重定向目标可能不在授权范围内）；空字典应当按普通下载处理。
        /// </summary>
        internal static bool NeedsAuthenticatedClient(IDictionary<string, string> requestHeaders)
        {
            return requestHeaders != null && requestHeaders.Count > 0;
        }

        /// <summary>重试退避：250/500/1000/2000ms 上限，再加 0~50% 随机抖动。</summary>
        private static int RetryBackoffMs(int attempt)
        {
            int cap = 250 << Math.Min(3, Math.Max(0, attempt - 1));
            lock (Jitter) return cap + Jitter.Next(0, Math.Max(1, cap / 2));
        }

        private static async Task<string> Attempt(List<string> urls, string temp, string target, string sha1, long size, int parts,
            int limit, Action<long> progress, CancellationToken ct, IDictionary<string, string> requestHeaders, Action<long> discoveredSize,
            Action<string, CancellationToken> verifyArtifact, TransferRoutes routes, bool allowMirrorResume = false)
        {
            long counted = 0;
            Action<long> report = n => { Interlocked.Add(ref counted, n); progress(n); };
            {
                try { await DownloadParts(urls, temp, target, size, parts, limit, report, ct, requestHeaders, discoveredSize,
                    !string.IsNullOrEmpty(sha1), verifyArtifact != null, routes, allowMirrorResume).ConfigureAwait(false); }
                catch (RangeUnsupported)
                {
                    DownloadPerformance.TraceRetry();
                    DownloadPerformance.Count("fallback.range-unsupported");
                    report(-Interlocked.Read(ref counted));
                    Interlocked.Exchange(ref counted, 0);
                    // Keep other valid ranges for a later attempt. A temporary
                    // range denial does not invalidate their local bytes.
                    Log.Warn("下载服务器不支持所需的分片范围，改用单连接下载：" + SafePath(target));
                    await DownloadParts(urls, temp, target, size, 1, limit, report, ct, requestHeaders, discoveredSize, !string.IsNullOrEmpty(sha1), verifyArtifact != null, routes).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    if (parts <= 1 || !CanFallbackToSingle(ex)) throw;
                    DownloadPerformance.TraceRetry();
                    DownloadPerformance.Count("fallback.multipart-to-single");
                    report(-Interlocked.Read(ref counted));
                    Interlocked.Exchange(ref counted, 0);
                    // Keep valid segments for a later retry even if the fallback fails.
                    Log.Warn("分片下载失败，改用单连接下载：目标文件=" + SafePath(target)
                        + "；异常=" + SafeExceptionMessage(ex));
                    await DownloadParts(urls, temp, target, size, 1, limit, report, ct, requestHeaders, discoveredSize, !string.IsNullOrEmpty(sha1), verifyArtifact != null, routes).ConfigureAwait(false);
                }
                if ((size > 0 && ArtifactLengthHint.Value <= 0 && U.FileSize(temp) != size)
                    || (!string.IsNullOrEmpty(sha1) && !U.FileSha1Matches(temp, sha1)))
                {
                    var error = new InvalidDataException("下载文件大小或 SHA1 校验失败，已丢弃无效续传数据");
                    if (IsModpackContent(target) && Pel.LaunchDependencies.HasDigest(sha1))
                    {
                        error.Data["PackIntegrityMismatch"] = true;
                        Log.Warn("整合包文件校验失败：清单字节=" + size + "；实际字节=" + U.FileSize(temp)
                            + "；分片上限=" + parts + "；目标=" + SafePath(target));
                    }
                    DownloadResume.DeleteSet(temp);
                    throw error;
                }
                if (U.FileSize(temp) <= 0 || (string.IsNullOrEmpty(sha1) && !IsUsable(temp, null, size)))
                { DownloadResume.DeleteSet(temp); throw new IOException("下载文件完整性校验失败"); }
                if (verifyArtifact != null)
                {
                    try { verifyArtifact(temp, ct); }
                    catch (InvalidDataException) { DownloadResume.DeleteSet(temp); throw; }
                }
                else if (string.IsNullOrEmpty(sha1) && target.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                    using (var input = File.OpenRead(temp)) ZipIntegrity.Verify(input, ct);
                else if (string.IsNullOrEmpty(sha1) && target.EndsWith(".jar", StringComparison.OrdinalIgnoreCase))
                    using (var archive = ZipFile.OpenRead(temp))
                        if (archive.Entries.Count == 0) throw new InvalidDataException("下载的压缩包没有有效目录");
                return temp;
            }
        }

        // Keep the small-file race. For multipart files, retry only the
        // outstanding ranges rather than competing with another full download.
        private static async Task DownloadTailAware(List<string> urls, string temp, string target, string sha1, long size, int parts,
            int limit, Action<long> progress, CancellationToken ct, IDictionary<string, string> requestHeaders, Action<long> discoveredSize,
            Action<string, CancellationToken> verifyArtifact, bool allowMirrorResume, bool allowHedge, bool cleanPackRetry)
        {
            using (var stop = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                var routes = new TransferRoutes(target, cleanPackRetry);
                long primaryBytes = 0;
                var primary = Attempt(urls, temp, target, sha1, size, parts, limit,
                    n => { Interlocked.Add(ref primaryBytes, n); progress(n); }, stop.Token, requestHeaders, discoveredSize,
                    verifyArtifact, routes, allowMirrorResume);
                var work = new List<Task<string>> { primary };
                // Client jars and loader installers used to be excluded outright, which left a
                // stalled single stream with no way out: it kept trickling at ~140 KB/s for
                // minutes because a "slow but alive" route never counts as a failed one.
                // Keep them hedged, but only when the primary really is slow - StartAlternate
                // measures it first so a healthy download never pays for a second copy.
                if (allowHedge && !IsModpackContent(target)
                    && ShouldRaceWholeFile(parts, urls.Count, requestHeaders != null, !string.IsNullOrEmpty(sha1)))
                    work.Add(StartAlternate(urls, temp + ".hedge", target, sha1, size, limit, stop.Token, discoveredSize, routes,
                        DownloadPerformance.Group(target) == "client-or-loader-jar"
                            ? (Func<long>)(() => Interlocked.Read(ref primaryBytes))
                            : null));
                var all = work.ToArray();
                string winner = null;
                Exception error = null;
                while (work.Count > 0)
                {
                    var done = await Task.WhenAny(work).ConfigureAwait(false);
                    work.Remove(done);
                    try { winner = await done.ConfigureAwait(false); if (winner != null) break; }
                    catch (Exception ex) { error = ex; }
                }
                stop.Cancel();
                try { await Task.WhenAll(all).ConfigureAwait(false); } catch { }
                ct.ThrowIfCancellationRequested();
                if (winner == null) throw error ?? new IOException("所有下载地址均失败");
                if (winner != temp)
                {
                    DownloadPerformance.Count("hedge.won");
                    progress(-Interlocked.Read(ref primaryBytes));
                    RestoreProgress(progress, U.FileSize(winner));
                    U.TryDelete(temp);
                    File.Move(winner, temp);
                    Log.Info("尾部慢连接已由备用源完成：" + Path.GetFileName(temp));
                }
            }
        }

        internal static bool ShouldRaceWholeFile(int parts, int routeCount, bool authenticated, bool hasHash)
            => parts == 1 && !authenticated && routeCount > 1 && hasHash;

        private static async Task<string> StartAlternate(List<string> urls, string temp, string target, string sha1, long size,
            int limit, CancellationToken ct, Action<long> discoveredSize, TransferRoutes routes,
            Func<long> primaryBytes = null)
        {
            using var delayTiming = DownloadPerformance.Measure("hedge.lifetime");
            await Task.Delay(3000, ct).ConfigureAwait(false);
            if (primaryBytes != null)
            {
                // Sample the primary for another 2.5 s: below ~512 KB/s a 26 MB jar costs more
                // than a minute, so racing a mirror is cheap by comparison. Above it, bail out
                // and let the primary finish alone.
                long before = primaryBytes();
                await Task.Delay(2500, ct).ConfigureAwait(false);
                long delta = primaryBytes() - before;
                if (delta >= 512L * 1024 * 5 / 2)
                {
                    DownloadPerformance.Count("hedge.skipped-fast");
                    return null;
                }
            }
            // The pool may still be busy at the initial check and become idle
            // later, exactly when a queued request turns into the final straggler.
            while (Volatile.Read(ref active) >= Math.Max(2, limit / 2))
                await Task.Delay(500, ct).ConfigureAwait(false);
            // Retry ranking must not promote the original route back to the
            // front of the hedge; that would race two copies on the same source.
            var alternate = urls.Skip(1).ToList();
            DownloadPerformance.TraceRetry();
            DownloadPerformance.Count("hedge.started");
            return await Attempt(alternate, temp, target, sha1, size, 1, limit, n => { }, ct, null, discoveredSize, null, routes).ConfigureAwait(false);
        }

        private static bool CanFallbackToSingle(Exception error)
        {
            if (error is OperationCanceledException || error is PackLengthChanged) return false;
            if (IsDiskFull(error)) return false;
            var status = error as HttpStatusException;
            return status == null || !status.IsNotFound;
        }

        private sealed class ElasticPiece
        {
            internal readonly long Start, RequestedEnd;
            internal long End, Reserved, Total;
            internal bool Reading, Done;
            internal string PreferredSource;
            internal Func<int> ActivePieces;
            internal Task Work;
            internal ElasticPiece(long start, long requestedEnd, long end)
            { Start = start; RequestedEnd = requestedEnd; End = end; }
        }

        private static bool TryClaimAssist(object owner, int limit)
        {
            lock (SlotGate)
            {
                long now = DownloadPerformance.Now;
                long hz = System.Diagnostics.Stopwatch.Frequency;
                long wire = Interlocked.Read(ref wireBytes);
                if (assistSampleAt == 0 || now - assistSampleAt >= 3 * hz)
                {
                    AssistRates.Clear();
                    assistSampleAt = now;
                    assistSampleBytes = wire;
                }
                else if (now - assistSampleAt >= hz / 10)
                {
                    AssistRates.Enqueue((wire - assistSampleBytes) * (double)hz / (now - assistSampleAt));
                    while (AssistRates.Count > 30) AssistRates.Dequeue();
                    if (AssistRates.Count >= 10)
                        assistSpeedFloor = Math.Max(assistSpeedFloor, AssistRates.Skip(AssistRates.Count - 10).Average() * 0.85);
                    assistSampleAt = now;
                    assistSampleBytes = wire;
                }
                foreach (var stale in AssistOffers.Where(row => now - row.Value.at >= hz).Select(row => row.Key).ToArray())
                    AssistOffers.Remove(stale);
                AssistOffers[owner] = (AssistOffers.TryGetValue(owner, out var old) ? old.ticket : ++assistSequence, now);
                if (active >= EffectiveLimit(limit, "assist") || CriticalWaiters.Count != 0 || RegularWaiters.Count != 0) return false;
                int weight = 0;
                double weighted = AssistRates.Sum(rate => rate * ++weight);
                if (weight != 0 && weighted / (weight * (weight + 1) / 2.0) >= assistSpeedFloor) return false;
                if (AssistOffers.Any(row => row.Value.ticket < AssistOffers[owner].ticket)) return false;
                AssistOffers.Remove(owner);
                return true;
            }
        }

        private static bool MaySplitPackSource(string url)
        {
            var host = MirrorPool.HostOf(url) ?? "";
            // BMCLAPI 支持 Range 且带宽充足，和 PCL2 一样按 256 KB 分片拉满连接；
            // 之前把它排除在分片之外，导致"镜像优先"之后每个大文件都退回单流。
            return host.Length > 0 && !new[] { "github.com", "githubusercontent.com", "optifine.net",
                "momot.rs", "meloong.com", "pcl2-server" }.Any(value => host.IndexOf(value, StringComparison.OrdinalIgnoreCase) >= 0);
        }

        // Alternate candidates are for fallback, not for spreading each file
        // across every mirror while its first route is still working.
        internal static string PickSplitSource(IEnumerable<string> urls, Func<string, bool> usable)
        {
            string first = urls.FirstOrDefault(usable);
            return first != null && MaySplitPackSource(first) ? first : null;
        }

        internal static bool ShouldProbePackTail(int activePieces, long bytesLeft, double bytesPerSecond, int slowWindows)
            => activePieces <= 2 && bytesLeft >= 32 * 1024 && bytesLeft <= 2 * 1024 * 1024
                && slowWindows >= 2 && bytesPerSecond > 0 && bytesPerSecond < 64 * 1024
                && bytesLeft / bytesPerSecond >= 8;

        private static string TailFileName(string url, string target)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return Path.GetFileName(SafePath(target));
            string name = Uri.UnescapeDataString(uri.AbsolutePath.Split('/').Last());
            name = new string(name.Where(c => !char.IsControl(c) && c != '/' && c != '\\').Take(160).ToArray());
            return name.Length == 0 ? Path.GetFileName(SafePath(target)) : name;
        }

        private static async Task<byte[]> ProbePackTail(string url, bool proxy, int limit, long from, long end,
            long total, string etag, string fileName, double primaryRate, CancellationToken ct)
        {
            const string group = "modpack-files";
            int cap = EffectiveLimit(limit, group);
            lock (SlotGate)
            {
                if (active >= cap || CriticalWaiters.Count != 0 || RegularWaiters.Count != 0) return null;
                Interlocked.Increment(ref active);
            }
            DownloadPerformance.Request(true, group);
            try
            {
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
                stop.CancelAfter(6000);
                string route = SafeUrlForLog(url) + "（" + (proxy ? "系统代理" : "直连") + "）";
                long left = end - from + 1;
                Log.Info("整合包尾段试跑：文件=" + fileName + "；剩余=" + left + " B；原流≈"
                    + Math.Round(primaryRate / 1024, 1) + " KB/s；备用=" + route);
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Properties[AbortableFileTransport.FileRequest] = true;
                request.Headers.TryAddWithoutValidation("Accept-Encoding", "identity");
                request.Headers.TryAddWithoutValidation("If-Range", etag);
                request.Headers.Range = new RangeHeaderValue(from, end);
                using var response = await Downloader.TransferClientFor(proxy)
                    .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, stop.Token).ConfigureAwait(false);
                var headers = response.Content.Headers;
                var range = headers.ContentRange;
                if (response.StatusCode != HttpStatusCode.PartialContent || range == null || range.Unit != "bytes"
                    || range.From != from || range.To != end || range.Length != total
                    || (headers.ContentLength.HasValue && headers.ContentLength != left)
                    || response.Headers.ETag == null || response.Headers.ETag.IsWeak || response.Headers.ETag.ToString() != etag
                    || headers.ContentEncoding.Any(e => !string.Equals(e, "identity", StringComparison.OrdinalIgnoreCase))
                    || (request.RequestUri.Scheme == Uri.UriSchemeHttps && response.RequestMessage?.RequestUri?.Scheme != Uri.UriSchemeHttps))
                {
                    Log.Info("整合包尾段试跑未通过校验，保留原连接：" + fileName + "；备用=" + route);
                    return null;
                }
                using var input = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
                var data = new byte[(int)left];
                int offset = 0;
                bool cached = request.Properties.ContainsKey(AbortableFileTransport.CachedResponse);
                while (offset < data.Length)
                {
                    int n = await input.ReadAsync(data, offset, data.Length - offset, stop.Token).ConfigureAwait(false);
                    if (n == 0)
                    {
                        Log.Info("整合包尾段试跑提前结束，保留原连接：" + fileName + "；备用=" + route);
                        return null;
                    }
                    if (!cached) { TransferMetrics.Network(n); Interlocked.Add(ref wireBytes, n); }
                    offset += n;
                }
                DownloadPerformance.Count("tail.probe-ready|" + group, offset);
                return data;
            }
            catch (Exception)
            {
                if (!ct.IsCancellationRequested) Log.Info("整合包尾段试跑失败或超时，保留原连接：" + fileName);
                return null;
            }
            finally { DownloadPerformance.Request(false, group); ReleaseSlot(); }
        }

        private static List<ElasticPiece> LoadElasticLayout(string temp, long size, int fallbackParts)
        {
            var layout = new List<ElasticPiece>();
            try
            {
                string path = temp + ".layout";
                string content = DownloadResume.ReadSmall(path, 16384);
                if (content != null)
                {
                    foreach (string line in content.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        var fields = line.Split(',');
                        if (fields.Length != 3 || !long.TryParse(fields[0], out var start)
                            || !long.TryParse(fields[1], out var requestEnd) || !long.TryParse(fields[2], out var end)
                            || start < 0 || end < start || requestEnd < end || requestEnd >= size)
                        { layout.Clear(); break; }
                        layout.Add(new ElasticPiece(start, requestEnd, end));
                    }
                    var ordered = layout.OrderBy(piece => piece.Start).ToList();
                    long next = 0;
                    foreach (var piece in ordered)
                    {
                        if (piece.Start != next) { next = -1; break; }
                        next = piece.End + 1;
                    }
                    if (next == size && layout.Count <= MaxElasticPieces) return layout;
                    layout.Clear();
                }
            }
            catch (IOException) { layout.Clear(); }
            // Preserve checkpoints made by the earlier fixed-part downloader.
            int count = File.Exists(temp + ".0.json") && !File.Exists(temp + ".layout") ? fallbackParts : 1;
            for (int i = 0; i < count; i++)
            {
                long end = size * (i + 1) / count - 1;
                layout.Add(new ElasticPiece(size * i / count, end, end));
            }
            return layout;
        }

        private static void SaveElasticLayout(string temp, List<ElasticPiece> pieces)
        {
            DownloadResume.WriteCheckpoint(temp + ".layout",
                string.Join(Environment.NewLine, pieces.Select(p => p.Start + "," + p.RequestedEnd + "," + p.End)));
        }

        private static async Task DownloadElasticArtifact(List<string> urls, string temp, string target, long size,
            int count, int limit, Action<long> progress, CancellationToken ct, Action<long> discoveredSize,
            TransferRoutes routes, bool allowMirrorResume, IDictionary<string, string> requestHeaders)
        {
            bool pack = IsModpackContent(target);
            // Cold modpack installs start many file workers at once. If every
            // large jar starts as one stream, those workers fill the global
            // queue and the elastic scheduler cannot split the long stragglers
            // until the queue drains. Start large, verified modpack artifacts
            // with a few checked ranges so large-file bytes can use the same
            // parallel budget from the beginning; keep small files one-piece to
            // avoid turning hundreds of tiny HTTP requests into extra overhead.
            int initialPackParts = pack && size >= 16L * 1024 * 1024
                ? Math.Min(4, Math.Max(1, limit)) : 1;
            var pieces = LoadElasticLayout(temp, size, pack ? initialPackParts : Math.Min(PartCountFor(size), limit));
            var gate = new object();
            var offer = new object();
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            Exception failure = null;
            void Start(ElasticPiece piece, int index)
            {
                piece.Total = size;
                piece.ActivePieces = () => { lock (gate) return pieces.Count(p => !p.Done); };
                piece.Work = Run();
                async Task Run()
                {
                    try
                    {
                        await ReadPart(urls, temp + "." + index, target, index, piece.Start, piece.RequestedEnd,
                            limit, progress, stop.Token, requestHeaders, discoveredSize, true, false, routes,
                            allowMirrorResume ? size : -1, piece, gate).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        Interlocked.CompareExchange(ref failure, ex, null);
                        stop.Cancel();
                        throw;
                    }
                    finally { lock (gate) { piece.Done = true; piece.Reading = false; } }
                }
            }
            SaveElasticLayout(temp, pieces);
            for (int i = 0; i < pieces.Count; i++) Start(pieces[i], i);
            try
            {
                while (pieces.Any(p => !p.Work.IsCompleted))
                {
                    await Task.Delay(110, stop.Token).ConfigureAwait(false);
                    // 让自适应并发也能在长时间下载中拿到采样点（不只依赖请求完成时）。
                    AdaptivePieces.Observe();
                    if (pieces.Count >= MaxElasticPieces) continue;
                    lock (gate)
                    {
                        int running = pieces.Count(p => !p.Done);
                        int reading = pieces.Count(p => p.Reading && !p.Done);
                        // Bound assists per pack file; leave global slots for other files.
                        if (running >= (pack ? Math.Min(20, count) : count) || reading == 0 || running - reading >= reading) continue;
                        var donor = pieces.Where(p => p.Reading && !p.Done)
                            .OrderByDescending(p => p.End + 1 - p.Start - p.Reserved).First();
                        long left = donor.End + 1 - donor.Start - donor.Reserved;
                        if (left < 256 * 1024) continue;
                        string preferred = PickSplitSource(urls, u => !routes.IsMissing(u) && !routes.RangeDenied(u));
                        if (preferred == null || !TryClaimAssist(offer, limit)) continue;
                        long oldEnd = donor.End;
                        long stolen = Math.Max(1, left * 2 / 5);
                        var next = new ElasticPiece(oldEnd + 1 - stolen, oldEnd, oldEnd) { PreferredSource = preferred };
                        donor.End = next.Start - 1;
                        pieces.Add(next);
                        // Commit the boundary before any connection can write to it.
                        SaveElasticLayout(temp, pieces);
                        DownloadPerformance.Count("scheduler.split-largest-range", stolen);
                        Start(next, pieces.Count - 1);
                    }
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            catch { stop.Cancel(); throw; }
            finally
            {
                lock (SlotGate) AssistOffers.Remove(offer);
                try { await Task.WhenAll(pieces.Where(p => p.Work != null).Select(p => p.Work)).ConfigureAwait(false); }
                catch { ct.ThrowIfCancellationRequested(); throw failure ?? new IOException("整合包区间下载失败"); }
            }
            ct.ThrowIfCancellationRequested();
            if (pieces.Count == 1)
            {
                string single = temp + ".0";
                if (U.FileSize(single) != size) throw new InvalidDataException("整合包分段长度与清单不一致");
                U.TryDelete(temp);
                File.Move(single, temp);
                return;
            }
            using (DownloadPerformance.Measure("disk.merge|" + DownloadPerformance.Group(target)))
            using (var output = File.Create(temp))
                foreach (var item in pieces.Select((piece, i) => (piece, i)).OrderBy(item => item.piece.Start))
                {
                    using var input = File.OpenRead(temp + "." + item.i);
                    if (input.Length != item.piece.End - item.piece.Start + 1)
                        throw new InvalidDataException("整合包分段长度与调度范围不一致");
                    await TransferMetrics.CopyAsync(input, output, ct).ConfigureAwait(false);
                }
        }

        private static async Task DownloadParts(List<string> urls, string temp, string target, long size, int count, int limit,
            Action<long> progress, CancellationToken ct, IDictionary<string, string> requestHeaders, Action<long> discoveredSize,
            bool trusted, bool checkedArtifact, TransferRoutes routes, bool allowMirrorResume = false)
        {
            if (count == 1)
            {
                // Stream directly into the staging file; no split-file merge is needed.
                // Although the HTTP request is open-ended, the manifest size is
                // authoritative and lets ReadPart avoid per-read checkpoints for
                // small trusted assets and flush a coalesced write at EOF.
                await ReadPart(urls, temp, target, 0, 0, -1, limit, progress, ct, requestHeaders, discoveredSize, trusted, checkedArtifact, routes, size).ConfigureAwait(false);
                return;
            }
            await DownloadElasticArtifact(urls, temp, target, size, count, limit, progress, ct, discoveredSize,
                routes, allowMirrorResume, requestHeaders).ConfigureAwait(false);
        }

        private static bool TryCreateFirstCheckpoint(DownloadResume state, string path)
        {
            // The part is empty and owned by this transfer. No payload is written
            // until the sidecar is closed, so a torn first write cannot validate
            // newly downloaded bytes. Never overwrite an existing sidecar here.
            long started = DownloadPerformance.Now;
            FileStream sidecar;
            try { sidecar = new FileStream(path + ".json", FileMode.CreateNew, FileAccess.Write, FileShare.None); }
            catch (IOException ex) when ((ex.HResult & 65535) == 80 || (ex.HResult & 65535) == 183) { return false; }
            try
            {
                using (sidecar)
                using (var writer = new StreamWriter(sidecar))
                    writer.Write(new System.Web.Script.Serialization.JavaScriptSerializer().Serialize(state));
            }
            finally { DownloadPerformance.End("checkpoint.write", started); }
            return true;
        }

        private static async Task ReadPart(List<string> urls, string path, string target, int partIndex, long start, long end, int limit,
            Action<long> progress, CancellationToken ct, IDictionary<string, string> requestHeaders, Action<long> discoveredSize,
            bool trusted, bool checkedArtifact, TransferRoutes routes, long expectedFileSize = -1,
            ElasticPiece piece = null, object pieceGate = null)
        {
            Exception last = null;
            bool hadTransientFailure = false;
            long pinnedLimit = PinnedArchiveLimit.Value;
            long maxBytes = pinnedLimit > 0 ? pinnedLimit : checkedArtifact ? OptifineJar.MaxBytes : 0;
            string ioGroup = DownloadPerformance.Group(target);
            // Authenticated transport has its own fixed proxy policy. Do not
            // attribute those requests to the per-candidate proxy preference.
            var batchRoutes = NeedsAuthenticatedClient(requestHeaders) ? null : ModpackRouteHealth.Current;
            long received = 0;
            // The latest cold-install trace showed BMCLAPI asset requests failing TLS
            // validation / getting throttled on direct routes, while the configured
            // system proxy completed those same immutable asset objects faster. Keep
            // an explicit user proxy choice authoritative, but prefer it by default
            // for Minecraft assets just as for modpack files.
            bool[] proxyModes = Downloader.TransferProxyModes(IsModpackContent(target)
                || ioGroup == "assets" || urls.Any(IsModrinthRoute));
            int routeCount = checkedArtifact ? 1 : Math.Max(1, urls.Count) * proxyModes.Length;
            // For pack ranges, make one pass across each distinct source/channel
            // before failing over. Repeating the same full route cycle was
            // multiplying long CDN timeouts (the install trace showed 10 tries
            // per range); PCL's downloader advances through candidate sources
            // instead of repeatedly retrying a known-slow route first.
            int attempts = checkedArtifact ? proxyModes.Length * 2
                : IsModpackContent(target) ? Math.Max(6, routeCount * 3)
                : Math.Max(3, routeCount * 2);
            int attempted = 0;
            bool lastUseProxy = proxyModes[0];
            string lastUrl = urls.FirstOrDefault();
            var unavailable = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var tried = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var incompatibleResume = new HashSet<string>(StringComparer.Ordinal);
            // Most Minecraft assets are tiny and cheap to restart. Avoid creating
            // a durable sidecar for each one; any interrupted partial is safely
            // truncated on the next attempt. Keep resumable checkpoints for larger
            // artifacts where restarting would waste meaningful network time.
            bool lightweightCheckpoint = !ShouldPersistCheckpoint(trusted, checkedArtifact, expectedFileSize);
            var saved = !routes.CleanPackRetry && (trusted || checkedArtifact) ? DownloadResume.Load(path, start, end) : null;
            if (lightweightCheckpoint) saved = null;
            long Wanted() => piece == null ? (end >= 0 ? end - start + 1 : -1) : piece.End - start + 1;
            using (var file = new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None, 65536, true))
            {
            if (saved == null || (end >= 0 && file.Length > end - start + 1) || (saved.Total > 0 && file.Length > saved.Total))
            { file.SetLength(0); saved = null; }
            if (piece != null && file.Length > Wanted()) file.SetLength(Wanted());
            received = file.Length; file.Position = received;
            if (piece != null) lock (pieceGate) piece.Reserved = received;
            if (received > 0) RestoreProgress(progress, received);
            if (trusted && end >= 0 && received == Wanted()) return;
            // 传输流被掐断时允许"同源立刻重开一次"，不再等退避、也不换源。
            var eofRetryUsed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool skipBackoff = false;
            for (int attempt = 0; attempt < attempts; attempt++)
            {
                // 失败重试要错开：同步重试会让同一批分片在同一秒一起撞回同一个源，
                // 把限流变成"整片失败再整片重试"。抖动退避只在重试时生效，不占连接槽。
                if (attempt > 0 && !skipBackoff)
                    using (DownloadPerformance.Measure("retry.backoff|" + ioGroup))
                        await Task.Delay(RetryBackoffMs(attempt), ct).ConfigureAwait(false);
                skipBackoff = false;
                long queueTicks = await Enter(limit, ct, ioGroup).ConfigureAwait(false);
                long slotAcquiredAt = DownloadPerformance.Now;
                bool routeSelectionRecorded = false;
                // 从这里到下面 body 的 try 之间只做"选源 + 记账"。这段代码原本在 try 之外，
                // 任何异常都会让连接槽永久泄漏：槽位耗尽后所有下载都卡在 Enter 里轮询，
                // 界面表现就是"停在某个文件上、下载速率显示 —"。
                // 用内层 try/catch 兜住，保证挑源阶段抛异常也一定归还槽位。
                string url = null;
                bool useProxy = false;
                string routeHost = null;
                string timingKey = null;
                IDisposable routeLease = null;
                long attemptStarted = 0;
                long responseStageStarted = 0;
                long responseStepStarted = 0;
                string responseStep = null;
                void ChangeResponseStep(string next, long now)
                {
                    if (responseStep != null)
                        DownloadPerformance.Duration("slot.response." + responseStep + "|" + ioGroup, now - responseStepStarted);
                    responseStep = next;
                    responseStepStarted = now;
                    if (next == null && responseStageStarted != 0)
                    {
                        DownloadPerformance.Duration("slot.response-validate-open|" + ioGroup, now - responseStageStarted);
                        responseStageStarted = 0;
                    }
                }
                void ResetResponseFile()
                {
                    string prior = responseStep;
                    ChangeResponseStep("file-reset", DownloadPerformance.Now);
                    try { file.SetLength(0); file.Position = 0; }
                    finally { ChangeResponseStep(prior, DownloadPerformance.Now); }
                }
                long previous = received;
                bool gotHeaders = false;
                var elapsed = System.Diagnostics.Stopwatch.StartNew();
                try
                {
                    // Reevaluate after waiting for a slot: other downloads may have
                    // established that the initially preferred node is unavailable.
                    var ordered = (requestHeaders == null && !IsModpackContent(target) ? OrderTransferRoutes(urls) : urls)
                        .Where(u => !routes.IsMissing(u)
                            && (piece == null || !routes.RangeDenied(u))).ToList();
                    // Cooldown lowers priority, but must not remove a backup for
                    // the entire retry cycle when the preferred route is failing.
                    if (ordered.Count == 0)
                    {
                        last = last ?? routes.MissingError;
                        DownloadPerformance.End("slot.route-select|" + ioGroup, slotAcquiredAt);
                        routeSelectionRecorded = true;
                        DownloadPerformance.End("slot.lease|" + ioGroup, slotAcquiredAt);
                        ReleaseSlot();
                        break;
                    }
                    var ranked = ordered.SelectMany(candidate => proxyModes.Select(proxy =>
                        (Url: candidate, Proxy: proxy, Key: candidate + "|" + (proxy ? "proxy" : "direct"),
                        Host: batchRoutes == null ? null : MirrorPool.HostOf(candidate))))
                        .Where(route => !unavailable.Contains(UnavailableRouteKey(route.Url, route.Proxy))).ToList();
                    if (batchRoutes != null)
                    {
                        long now = DownloadPerformance.Now;
                        ranked = ranked.OrderBy(route => batchRoutes.IsCooling(route.Host, route.Proxy, now))
                            .ThenBy(route => routes.IsSlow(route.Url, route.Proxy)).ToList();
                    }
                    else ranked = ranked.OrderBy(route => routes.IsSlow(route.Url, route.Proxy)).ToList();
                    var choices = ranked.Where(route => !tried.Contains(route.Key)).ToList();
                    if (choices.Count == 0)
                    {
                        tried.Clear();
                        choices = ranked;
                    }
                    if (choices.Count == 0)
                    {
                        last = last ?? routes.MissingError;
                        DownloadPerformance.End("slot.route-select|" + ioGroup, slotAcquiredAt);
                        routeSelectionRecorded = true;
                        DownloadPerformance.End("slot.lease|" + ioGroup, slotAcquiredAt);
                        ReleaseSlot();
                        break;
                    }
                    if (last is TimeoutException
                        && (ioGroup == "client-or-loader-jar" || (end >= 0 && SupportsElasticTransferGroup(ioGroup)))
                        && !NeedsAuthenticatedClient(requestHeaders))
                        choices = choices.OrderBy(route => string.Equals(route.Url, lastUrl, StringComparison.Ordinal)).ToList();
                    if (attempt == 0 && piece?.PreferredSource != null)
                        choices = choices.OrderBy(route => batchRoutes != null && batchRoutes.IsCooling(route.Host, route.Proxy, DownloadPerformance.Now)).ThenBy(route => routes.IsSlow(route.Url, route.Proxy)).ThenByDescending(route => string.Equals(route.Url, piece.PreferredSource, StringComparison.Ordinal)).ToList();
                    var next = choices[0];
                    if (batchRoutes != null)
                    {
                        long now = DownloadPerformance.Now;
                        foreach (var candidate in choices)
                        {
                            routeLease = batchRoutes.TryAcquire(candidate.Host, candidate.Proxy, now, false);
                            if (routeLease != null) { next = candidate; break; }
                            DownloadPerformance.Count("route.cooldown-busy|" + ioGroup + "|" + (candidate.Host ?? "unknown")
                                + "|" + (candidate.Proxy ? "proxy" : "direct"));
                        }
                        // No usable alternative left for this attempt. Don't
                        // starve an artifact available only via a cooled route.
                        if (routeLease == null)
                            routeLease = batchRoutes.TryAcquire(next.Host, next.Proxy, now, true);
                    }
                    url = next.Url;
                    useProxy = next.Proxy;
                    routeHost = next.Host ?? MirrorPool.HostOf(url);
                    tried.Add(next.Key);
                    attempted++;
                    timingKey = ioGroup + "|" + (routeHost ?? "unknown") + "|" + (useProxy ? "proxy" : "direct");
                    DownloadPerformance.Duration("queue.before-route|" + timingKey, queueTicks);
                    if (attempt > 0)
                    {
                        DownloadPerformance.Count("retry.attempt|" + timingKey);
                        DownloadPerformance.TraceRetry();
                        if (!string.Equals(lastUrl, url, StringComparison.Ordinal) || lastUseProxy != useProxy)
                            DownloadPerformance.Count("retry.route-switch|" + timingKey);
                    }
                    DownloadPerformance.Request(true, ioGroup);
                    attemptStarted = DownloadPerformance.Now;
                    lastUseProxy = useProxy;
                    lastUrl = url;
                }
                catch
                {
                    if (!routeSelectionRecorded) DownloadPerformance.End("slot.route-select|" + ioGroup, slotAcquiredAt);
                    DownloadPerformance.End("slot.lease|" + ioGroup, slotAcquiredAt);
                    routeLease?.Dispose(); ReleaseSlot(); throw;
                }
                try
                {
                    bool fastCoreRange = attempt == 0 && trusted && !checkedArtifact
                        && !NeedsAuthenticatedClient(requestHeaders) && ioGroup == "client-or-loader-jar"
                        && urls.Count * proxyModes.Length > 1;
                    // Generic low-speed recovery applies to every verified
                    // multi-source download group (vanilla, libraries/loaders,
                    // and all modpack import formats).
                    bool steerRange = end >= 0 && trusted
                        && !checkedArtifact && !NeedsAuthenticatedClient(requestHeaders)
                        && SupportsElasticTransferGroup(ioGroup)
                        && attempt < Math.Max(1, urls.Count * proxyModes.Length - 1)
                        && urls.Count * proxyModes.Length > 1;
                    int ioTimeoutMs = fastCoreRange ? 6500 : 12000;
                    // 正文阶段只要还在收到数据就不打断。低速线路靠自适应并发解决，
                    // 这里只负责"完全无进度"：连续这么久没有任何新字节就换连接。
                    // 15 秒与 PCL 的单请求超时一致，坏连接能更快被替换。
                    const int BodyIdleTimeoutMs = 15000;
                    long setupStarted = DownloadPerformance.Now;
                    DownloadPerformance.End("slot.route-select|" + ioGroup, slotAcquiredAt);
                    routeSelectionRecorded = true;
                    string source = DownloadResume.Token(url);
                    bool changedSource = saved != null && saved.Source != source;
                    // A matching strong validator and exact range/size are
                    // required before appending any bytes from another URL.
                    bool probeMirrorResume = received > 0 && changedSource && end >= 0 && !NeedsAuthenticatedClient(requestHeaders)
                        && trusted && !checkedArtifact && expectedFileSize > 0 && saved.Total == expectedFileSize
                        && !string.IsNullOrEmpty(saved.ETag) && !incompatibleResume.Contains(source);
                    if (received > 0 && !probeMirrorResume && (routes.CleanPackRetry || saved == null || changedSource || (!trusted && string.IsNullOrEmpty(saved.ETag) && string.IsNullOrEmpty(saved.Modified))))
                    { progress(-received); received = 0; file.SetLength(0); file.Position = 0; saved = null; }
                    using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
                    using (var request = new HttpRequestMessage(HttpMethod.Get, url))
                    {
                        request.Properties[AbortableFileTransport.FileRequest] = true;
                        if (SimulateBrowserHeaders.Value)
                        {
                            request.Headers.UserAgent.Clear();
                            request.Headers.TryAddWithoutValidation("User-Agent", AppInfo.Name + "/" + AppInfo.Version
                                + " Mozilla/5.0 AppleWebKit/537.36 Chrome/63.0.3239.132 Safari/537.36");
                        }
                        string requestedHost = request.RequestUri == null ? null : request.RequestUri.Host;
                        var routeHeaders = RequestHeadersForUrl(url, requestHeaders);
                        if (routeHeaders != null)
                        {
                            Downloader.ValidateCurseForgeUrl(url);
                            foreach (var header in routeHeaders) request.Headers.TryAddWithoutValidation(header.Key, header.Value);
                        }
                        timeout.CancelAfter(ioTimeoutMs);
                        request.Headers.TryAddWithoutValidation("Accept-Encoding", "identity");
                        long from = start + received;
                        bool range = from > 0 || end >= 0;
                        if (range) request.Headers.Range = new RangeHeaderValue(from, end >= 0 ? (long?)end : null);
                        if (range && saved != null)
                        {
                            string validator = !string.IsNullOrEmpty(saved.ETag) ? saved.ETag : saved.Modified;
                            if (!string.IsNullOrEmpty(validator)) request.Headers.IfRange = RangeConditionHeaderValue.Parse(validator);
                        }
                        DownloadPerformance.End("request.setup|" + ioGroup, setupStarted);
                        HttpResponseMessage response;
                        long headersStarted = DownloadPerformance.Now;
                        using (DownloadPerformance.Measure("network.headers|" + timingKey))
                        {
                            try
                            {
                                // 空字典不等于"带密钥"：只有真的携带请求头时才用禁用重定向的客户端。
                                // ForgeCDN 会返回 302 跳到区域节点；禁用重定向会把正常的 302 当成失败
                                // （日志表现：异常=HTTP 302 Found，重试 4/4 耗尽）。
                                response = await SendWithTrustedForgeRedirectsAsync(request, useProxy, pinnedLimit == 0,
                                    routeHeaders, timeout.Token).ConfigureAwait(false);
                            }
                            finally { DownloadPerformance.TraceNetwork(DownloadPerformance.Now - headersStarted); }
                        }
                        using (response)
                        {
                            responseStageStarted = DownloadPerformance.Now;
                            ChangeResponseStep("fields", responseStageStarted);
                            try
                            {
                            gotHeaders = true;
                            DownloadPerformance.Count("http." + (int)response.StatusCode + "|" + timingKey);
                            Uri finalUri = response.RequestMessage == null ? null : response.RequestMessage.RequestUri;
                            if (finalUri != null && !string.IsNullOrEmpty(requestedHost)
                                && !string.Equals(finalUri.Host, requestedHost, StringComparison.OrdinalIgnoreCase))
                                DownloadPerformance.Count("network.redirect|" + ioGroup + "|" + requestedHost + "|" + finalUri.Host + "|" + (useProxy ? "proxy" : "direct"));
                            var reported = response.Content.Headers.ContentRange?.Length
                                ?? (response.StatusCode == HttpStatusCode.OK ? response.Content.Headers.ContentLength : null);
                            long hint = ArtifactLengthHint.Value;
                            ChangeResponseStep("range-validation", DownloadPerformance.Now);
                            if (pinnedLimit > 0 && (int)response.StatusCode >= 300 && (int)response.StatusCode < 400)
                                throw new InvalidDataException("固定地址安装包不允许重定向");
                            if (checkedArtifact && request.RequestUri.Scheme == Uri.UriSchemeHttps
                                && response.RequestMessage?.RequestUri?.Scheme != Uri.UriSchemeHttps)
                                throw new InvalidDataException("安装包下载重定向到了非 HTTPS 地址");
                            if (hint > 0 && reported.HasValue && reported.Value > 0 && reported.Value != hint
                                && (response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable))
                                throw new PackLengthChanged(reported.Value);
                            if (!response.IsSuccessStatusCode)
                            {
                                if (range && response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
                                {
                                    if (probeMirrorResume)
                                    {
                                        incompatibleResume.Add(source);
                                        tried.Remove(url + "|" + (useProxy ? "proxy" : "direct"));
                                        throw new IOException("备用源拒绝剩余字节范围，未接入已下载分片");
                                    }
                                    var unsatisfied = response.Content.Headers.ContentRange;
                                    if (trusted && end < 0 && unsatisfied != null && unsatisfied.Length == received) return;
                                    if (end < 0)
                                    { progress(-received); received = 0; ResetResponseFile(); saved = null; continue; }
                                    throw new RangeUnsupported();
                                }
                                throw new HttpStatusException((int)response.StatusCode,
                                    "HTTP " + (int)response.StatusCode + " " + response.ReasonPhrase);
                            }
                            ChangeResponseStep("fields", DownloadPerformance.Now);
                            var contentRange = response.Content.Headers.ContentRange;
                            var encoding = response.Content.Headers.ContentEncoding;
                            string etag = response.Headers.ETag != null && !response.Headers.ETag.IsWeak ? response.Headers.ETag.ToString() : null;
                            string modified = response.Content.Headers.LastModified.HasValue ? response.Content.Headers.LastModified.Value.ToString("R") : null;
                            long? contentLength = response.Content.Headers.ContentLength;
                            long remoteTotal = contentRange?.Length ?? contentLength ?? -1;
                            string media = checkedArtifact ? response.Content.Headers.ContentType?.MediaType : null;
                            ChangeResponseStep("range-validation", DownloadPerformance.Now);
                            if (encoding.Any(e => !string.Equals(e, "identity", StringComparison.OrdinalIgnoreCase)))
                                throw new IOException("文件传输源忽略 identity 编码要求，无法安全使用字节范围");
                            if (!range && response.StatusCode != HttpStatusCode.OK) throw new IOException("完整下载收到非完整响应");
                            if (probeMirrorResume && (response.StatusCode != HttpStatusCode.PartialContent || remoteTotal != expectedFileSize
                                || !string.Equals(etag, saved.ETag, StringComparison.Ordinal) || contentRange == null
                                || contentRange.Unit != "bytes" || contentRange.From != from || contentRange.To != end
                                || (contentLength.HasValue && contentLength != end - from + 1)))
                            {
                                incompatibleResume.Add(source);
                                tried.Remove(url + "|" + (useProxy ? "proxy" : "direct"));
                                throw new IOException("备用源无法确认是同一文件，未接入已下载分片");
                            }
                            if (piece != null && (response.StatusCode != HttpStatusCode.PartialContent || remoteTotal != piece.Total))
                                throw new RangeUnsupported();
                            if (!probeMirrorResume && response.StatusCode == HttpStatusCode.PartialContent && saved != null && received > 0
                                && ((!string.IsNullOrEmpty(saved.ETag) && saved.ETag != etag)
                                || (!string.IsNullOrEmpty(saved.Modified) && saved.Modified != modified)
                                || (saved.Total > 0 && saved.Total != remoteTotal)))
                            { progress(-received); received = 0; ResetResponseFile(); saved = null; throw new IOException("远端文件已变化，重新下载当前分段"); }
                            if (range && (response.StatusCode != HttpStatusCode.PartialContent || contentRange == null || contentRange.Unit != "bytes" || contentRange.From != from
                                || !contentRange.To.HasValue || contentRange.To < from
                                || (contentRange.Length.HasValue && contentRange.To >= contentRange.Length)
                                || (contentLength.HasValue && contentLength != contentRange.To - from + 1)
                                || (end >= 0 && contentRange.To != end)))
                            {
                                if (end >= 0)
                                {
                                    throw new RangeUnsupported();
                                }
                                // Full-file retry on a host without resume support.
                                progress(-received); received = 0; ResetResponseFile();
                                if (response.StatusCode != HttpStatusCode.OK) { saved = null; throw new IOException("服务器返回了错误的 Content-Range，已重置分段"); }
                            }
                            if (checkedArtifact)
                            {
                                if (media != null && (media.StartsWith("text/", StringComparison.OrdinalIgnoreCase)
                                    || media.IndexOf("html", StringComparison.OrdinalIgnoreCase) >= 0
                                    || media.IndexOf("json", StringComparison.OrdinalIgnoreCase) >= 0
                                    || media.IndexOf("xml", StringComparison.OrdinalIgnoreCase) >= 0))
                                    throw new InvalidDataException("下载地址返回了网页或错误文档（" + media + "），不是安装包");
                            }
                            long bodyLength = contentLength ?? -1;
                            if (checkedArtifact && response.StatusCode == HttpStatusCode.PartialContent)
                            {
                                if (!contentRange.Length.HasValue || contentRange.To.Value + 1 != contentRange.Length.Value)
                                    throw new InvalidDataException("服务器未返回完整的剩余安装包");
                                bodyLength = contentRange.To.Value - contentRange.From.Value + 1;
                            }
                            if (!trusted && !checkedArtifact && end < 0 && bodyLength < 0) throw new IOException("下载源未提供可验证的文件长度");
                            if (maxBytes > 0 && remoteTotal > maxBytes)
                                throw new InvalidDataException("安装包超过大小上限");
                            bool firstCheckpoint = received == 0 && saved == null;
                            saved = new DownloadResume { Source = source, ETag = etag, Modified = modified, Start = start, End = end, Total = remoteTotal };
                            ChangeResponseStep("checkpoint-save", DownloadPerformance.Now);
                            if (lightweightCheckpoint)
                            {
                                saved = null;
                                if (File.Exists(path + ".json")) U.TryDelete(path + ".json");
                                if (File.Exists(path + ".json.tmp")) U.TryDelete(path + ".json.tmp");
                            }
                            else if (!firstCheckpoint || !TryCreateFirstCheckpoint(saved, path)) saved.Save(path);
                            ChangeResponseStep("body-setup", DownloadPerformance.Now);
                            if (probeMirrorResume) DownloadPerformance.Count("retry.mirror-range-reused|" + ioGroup, received);
                            long expected = end >= 0 ? end - start + 1 : (bodyLength >= 0 ? received + bodyLength : -1);
                            if (discoveredSize != null && bodyLength >= 0)
                            {
                                long fileSize = contentRange != null && contentRange.Length.HasValue
                                    ? contentRange.Length.Value
                                    : (range ? received + bodyLength : bodyLength);
                                if (fileSize > 0) discoveredSize(fileSize);
                            }
                            Stream inputStream;
                            bool fromLocalHttpCache = request.Properties.ContainsKey(AbortableFileTransport.CachedResponse);
                            ChangeResponseStep("open-stream", DownloadPerformance.Now);
                            using (DownloadPerformance.Measure("network.open-stream|" + timingKey))
                                inputStream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
                            ChangeResponseStep("before-first-read", DownloadPerformance.Now);
                            // The file transport aborts its owned request on cancellation.
                            // Release the response only after the pending read unwinds.
                            bool probeWon = false;
                            using (var input = inputStream)
                            {
                                if (piece != null) lock (pieceGate)
                                { piece.Reserved = received; piece.Reading = MaySplitPackSource(url); }
                                // Append socket reads directly to the pending batch. Each write is
                                // awaited before reuse; assets can overshoot the flush mark by one read.
                                const int readSize = 64 * 1024, flushSize = 256 * 1024;
                                bool batchAssets = ioGroup == "assets" && piece == null;
                                bool batchWrites = batchAssets || ioGroup == "modpack-files";
                                int capacity = batchAssets ? flushSize + readSize : batchWrites ? flushSize : readSize;
                                if (expected > received) capacity = (int)Math.Min(capacity, expected - received);
                                var buffer = new byte[capacity];
                                int writeBatchBytes = 0;
                                long networkReadTicks = 0, receivedAtStart = received;
                                long sampleTicks = 0, sampleBytes = 0, probeFrom = 0;
                                int slowWindows = 0;
                                bool probeTried = false;
                                Task<byte[]> probe = null;
                                CancellationTokenSource probeStop = null;
                                long lastDataAt = DownloadPerformance.Now;
                                try
                                {
                                while (true)
                                {
                                    int readLimit = Math.Min(readSize, buffer.Length - writeBatchBytes);
                                    if (piece != null) lock (pieceGate)
                                    {
                                        // A donor may have yielded part of this HTTP response.
                                        // Never pull bytes already owned by the new shard.
                                        readLimit = (int)Math.Min(readLimit, Math.Max(0, Wanted() - received));
                                    }
                                    if (readLimit == 0) break;
                                    timeout.CancelAfter(fastCoreRange || steerRange ? BodyIdleTimeoutMs : ioTimeoutMs);
                                    int read;
                                    long readStarted = DownloadPerformance.Now;
                                    if (responseStageStarted != 0) ChangeResponseStep(null, readStarted);
                                    try
                                    {
                                        var readTask = input.ReadAsync(buffer, writeBatchBytes, readLimit, timeout.Token);
                                        if (probe != null && (probe.IsCompleted ||
                                            await Task.WhenAny(readTask, probe).ConfigureAwait(false) == probe))
                                        {
                                            byte[] alternate = await probe.ConfigureAwait(false);
                                            probe = null;
                                            if (alternate != null)
                                            {
                                                ct.ThrowIfCancellationRequested();
                                                timeout.Cancel();
                                                try { await readTask.ConfigureAwait(false); } catch (Exception) { ct.ThrowIfCancellationRequested(); }
                                                int count;
                                                lock (pieceGate)
                                                {
                                                    count = (int)(Wanted() - received);
                                                    piece.Reserved = Wanted(); piece.Reading = false;
                                                }
                                                if (count > 0)
                                                {
                                                    // Modpack socket reads are coalesced in the buffer.
                                                    // `received` already includes that prefix, but the
                                                    // stream position does not until it is flushed. Write
                                                    // it before the probed suffix or the suffix lands at
                                                    // the wrong offset and the final SHA-1 forces a full
                                                    // redownload (seen in the cold-install trace).
                                                    if (writeBatchBytes > 0)
                                                    {
                                                        int pendingBytes = writeBatchBytes;
                                                        await file.WriteAsync(buffer, 0, pendingBytes, ct).ConfigureAwait(false);
                                                        TransferMetrics.Written(pendingBytes);
                                                        progress(pendingBytes);
                                                        writeBatchBytes = 0;
                                                    }
                                                    await file.WriteAsync(alternate, (int)(start + received - probeFrom), count, ct).ConfigureAwait(false);
                                                    TransferMetrics.Written(count);
                                                    received += count;
                                                    progress(count);
                                                }
                                                DownloadPerformance.Count("tail.probe-won|" + ioGroup, count);
                                                Log.Info("整合包尾段由备用线路完成：文件=" + TailFileName(url, target) + "；接续=" + count + " B；分片=" + partIndex);
                                                probeWon = true;
                                                break;
                                            }
                                        }
                                        read = await readTask.ConfigureAwait(false);
                                    }
                                    catch
                                    {
                                        DownloadPerformance.End("network.read-failed|" + timingKey, readStarted);
                                        DownloadPerformance.TraceNetwork(DownloadPerformance.Now - readStarted);
                                        throw;
                                    }
                                    DownloadPerformance.End("network.body-read|" + timingKey, readStarted, read);
                                    DownloadPerformance.TraceNetwork(DownloadPerformance.Now - readStarted);
                                    long dataAt = DownloadPerformance.Now;
                                    if (fastCoreRange || steerRange) timeout.CancelAfter(BodyIdleTimeoutMs);
                                    networkReadTicks += DownloadPerformance.Now - readStarted;
                                    if (read == 0) break;
                                    long interDataTicks = dataAt - lastDataAt;
                                    double interDataMs = interDataTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                                    lastDataAt = dataAt;
                                    long writePrepareStarted = DownloadPerformance.Now;
                                    if (!fromLocalHttpCache)
                                    {
                                        TransferMetrics.Network(read);
                                        Interlocked.Add(ref wireBytes, read);
                                    }
                                    if (maxBytes > 0 && received + read > maxBytes)
                                        throw new InvalidDataException("安装包超过大小上限");
                                    if (expected > 0 && received + read > expected) throw new IOException("服务器返回了超出请求范围的数据");
                                    if (piece != null) lock (pieceGate)
                                    {
                                        read = (int)Math.Min(read, Math.Max(0, Wanted() - received));
                                        piece.Reserved = received + read;
                                        if (piece.Reserved == Wanted()) piece.Reading = false;
                                    }
                                    if (read == 0) break;
                                    long writeStarted = DownloadPerformance.Now;
                                    DownloadPerformance.Duration("disk.write.prepare|" + ioGroup, writeStarted - writePrepareStarted);
                                    if (batchWrites)
                                    {
                                        writeBatchBytes += read;
                                        received += read;
                                        if (writeBatchBytes >= flushSize || (expected >= 0 && received == expected))
                                        {
                                            int count = writeBatchBytes;
                                            Task writeTask = null;
                                            long writeReturned = writeStarted;
                                            try
                                            {
                                                writeTask = file.WriteAsync(buffer, 0, count, ct);
                                                writeReturned = DownloadPerformance.Now;
                                                DownloadPerformance.Duration("disk.write.invoke|" + ioGroup, writeReturned - writeStarted);
                                                await writeTask.ConfigureAwait(false);
                                            }
                                            finally
                                            {
                                                long finished = DownloadPerformance.Now;
                                                DownloadPerformance.End("disk.write|" + ioGroup, writeStarted, count);
                                                DownloadPerformance.Duration("disk.write.await|" + ioGroup, Math.Max(0, finished - writeReturned));
                                                DownloadPerformance.ObserveWriteLatency(finished - writeStarted);
                                            }
                                            TransferMetrics.Written(count);
                                            using (DownloadPerformance.Measure("callback.progress|" + ioGroup)) progress(count);
                                            writeBatchBytes = 0;
                                        }
                                    }
                                    else
                                    {
                                        Task writeTask = null;
                                        long writeReturned = writeStarted;
                                        try
                                        {
                                            writeTask = file.WriteAsync(buffer, 0, read, ct);
                                            writeReturned = DownloadPerformance.Now;
                                            DownloadPerformance.Duration("disk.write.invoke|" + ioGroup, writeReturned - writeStarted);
                                            await writeTask.ConfigureAwait(false);
                                        }
                                        finally
                                        {
                                            long finished = DownloadPerformance.Now;
                                            DownloadPerformance.End("disk.write|" + ioGroup, writeStarted, read);
                                            DownloadPerformance.Duration("disk.write.await|" + ioGroup, Math.Max(0, finished - writeReturned));
                                            DownloadPerformance.ObserveWriteLatency(finished - writeStarted);
                                        }
                                        TransferMetrics.Written(read);
                                        received += read;
                                        using (DownloadPerformance.Measure("callback.progress|" + ioGroup)) progress(read);
                                    }
                                    if (!checkedArtifact && expected >= 0 && received == (piece == null ? expected : Wanted())) break;
                                    if (!probeTried && piece != null && ioGroup == "modpack-files" && trusted && !checkedArtifact
                                        && !NeedsAuthenticatedClient(requestHeaders) && !fromLocalHttpCache
                                        && expectedFileSize > 0 && !string.IsNullOrEmpty(etag) && urls.Count * proxyModes.Length > 1)
                                    {
                                        sampleTicks += dataAt - readStarted;
                                        sampleBytes += read;
                                        long hz = System.Diagnostics.Stopwatch.Frequency;
                                        if (sampleTicks >= 2L * hz)
                                        {
                                            double rate = sampleBytes * (double)hz / sampleTicks;
                                            slowWindows = rate < 64 * 1024 ? slowWindows + 1 : 0;
                                            long left = Wanted() - received;
                                            if (ShouldProbePackTail(piece.ActivePieces(), left, rate, slowWindows))
                                            {
                                                var alternate = urls.Where(u => !routes.IsMissing(u) && !routes.RangeDenied(u))
                                                    .SelectMany(u => proxyModes.Select(p => (Url: u, Proxy: p)))
                                                    .Where(r => r.Url != url || r.Proxy != useProxy)
                                                    .OrderBy(r => batchRoutes != null && batchRoutes.IsCooling(MirrorPool.HostOf(r.Url), r.Proxy, DownloadPerformance.Now))
                                                    .ThenBy(r => routes.IsSlow(r.Url, r.Proxy)).ThenBy(r => r.Url == url).FirstOrDefault();
                                                if (alternate.Url != null && routes.ClaimTailProbe())
                                                {
                                                    probeTried = true;
                                                    probeStop = CancellationTokenSource.CreateLinkedTokenSource(ct);
                                                    probeFrom = start + received;
                                                    probe = ProbePackTail(alternate.Url, alternate.Proxy, limit, probeFrom,
                                                        probeFrom + left - 1, expectedFileSize, etag, TailFileName(url, target), rate, probeStop.Token);
                                                }
                                            }
                                            sampleTicks = sampleBytes = 0;
                                        }
                                    }
                                    // 低速不再中断连接：只要还在持续收到数据就继续下载。
                                    // 速度太慢由自适应并发（AdaptivePieces）降并发来缓解，
                                    // 完全无进度则由上面的 BodyIdleTimeoutMs 读超时兜底。
                                    if ((fastCoreRange || steerRange) && expected - received > 64 * 1024)
                                    {
                                        double seconds = networkReadTicks / (double)System.Diagnostics.Stopwatch.Frequency;
                                        if (seconds >= 3)
                                        {
                                            double kbps = (received - receivedAtStart) / seconds / 1024.0;
                                            if (kbps < 64)
                                            {
                                                DownloadPerformance.Count("slow.stream.observed|" + timingKey);
                                                // 收尾诊断：大分片持续低速时每 10 秒记一行，
                                                // 下次能直接看出"备用线路也慢"还是"调度器没切换"。
                                                long remain = expected - received;
                                                if (remain >= (ioGroup == "modpack-files" ? 64 * 1024 : 4L * 1024 * 1024) && ShouldLogSlowShard(path))
                                                    Log.Warn("低速分片：文件=" + TailFileName(url, target)
                                                        + "；剩余=" + remain + " B"
                                                        + "；源=" + SafeUrlForLog(url)
                                                        + "；通道=" + (useProxy ? "系统代理" : "直连")
                                                        + "；本分片≈" + Math.Round(kbps, 1) + " KB/s"
                                                        + "；分片=" + partIndex);
                                            }
                                        }
                                    }
                                }
                                if (writeBatchBytes > 0)
                                {
                                    int count = writeBatchBytes;
                                    long writeStarted = DownloadPerformance.Now;
                                    Task writeTask = null;
                                    long writeReturned = writeStarted;
                                    try
                                    {
                                        writeTask = file.WriteAsync(buffer, 0, count, ct);
                                        writeReturned = DownloadPerformance.Now;
                                        DownloadPerformance.Duration("disk.write.invoke|" + ioGroup, writeReturned - writeStarted);
                                        await writeTask.ConfigureAwait(false);
                                    }
                                    finally
                                    {
                                        long finished = DownloadPerformance.Now;
                                        DownloadPerformance.End("disk.write|" + ioGroup, writeStarted, count);
                                        DownloadPerformance.Duration("disk.write.await|" + ioGroup, Math.Max(0, finished - writeReturned));
                                        DownloadPerformance.ObserveWriteLatency(finished - writeStarted);
                                    }
                                    TransferMetrics.Written(count);
                                    using (DownloadPerformance.Measure("callback.progress|" + ioGroup)) progress(count);
                                    writeBatchBytes = 0;
                                }
                                }
                                catch
                                {
                                    if (writeBatchBytes > 0)
                                    {
                                        long persisted = Math.Max(0, received - writeBatchBytes);
                                        file.SetLength(persisted);
                                        file.Position = persisted;
                                        received = persisted;
                                        if (piece != null) lock (pieceGate) piece.Reserved = persisted;
                                        writeBatchBytes = 0;
                                    }
                                    throw;
                                }
                                finally
                                {
                                    if (probeTried)
                                    {
                                        probeStop?.Cancel();
                                        try { if (probe != null) await probe.ConfigureAwait(false); }
                                        finally { probeStop?.Dispose(); routes.ReleaseTailProbe(); }
                                    }
                                }
                            }
                            if (expected > 0 && received != (piece == null ? expected : Wanted()))
                                throw new EndOfStreamException("分段数据不完整");
                            // Trusted, known-size artifacts are SHA-1 checked before
                            // publication. An explicit per-file async flush does not
                            // make those bytes durable against power loss, but it can
                            // serialize hundreds of modpack file completions on slow
                            // disks. Closing the stream flushes buffered writes to the
                            // OS; the final digest still gates publication. Keep the
                            // explicit flush for unpinned downloads and custom validators.
                            bool skipDurableFlush = trusted && !checkedArtifact && expectedFileSize > 0;
                            if (skipDurableFlush) DownloadPerformance.Count("disk.flush.skipped-verified");
                            else using (DownloadPerformance.Measure("disk.flush|" + ioGroup)) await file.FlushAsync(ct).ConfigureAwait(false);
                            if (!probeWon)
                            {
                                MirrorPool.ReportSuccess(url, Math.Max(0, received - previous) / Math.Max(.001, elapsed.Elapsed.TotalSeconds));
                                routes.Success(url, useProxy);
                                batchRoutes?.ReportSuccess(routeHost, useProxy, DownloadPerformance.Now);
                            }
                            return;
                            }
                            finally
                            {
                                if (responseStageStarted != 0) ChangeResponseStep(null, DownloadPerformance.Now);
                            }
                        }
                    }
                }
                catch (PackLengthChanged) { throw; }
                catch (RangeUnsupported ex) when (piece != null)
                {
                    // A server that ignores Range is still a candidate for the
                    // final single-stream fallback, not for this segment.
                    routes.DenyRange(url);
                    last = ex;
                }
                catch (RangeUnsupported) { throw; }
                catch (InvalidDataException) when (checkedArtifact)
                {
                    file.SetLength(0);
                    throw;
                }
                catch (OperationCanceledException ex)
                {
                    ct.ThrowIfCancellationRequested();
                    DownloadPerformance.Count((gotHeaders ? "timeout.body|" : "timeout.headers|") + timingKey);
                    last = new TimeoutException("连接或读取超时", ex);
                    routes.Failure(url, useProxy, last);
                }
                catch (Exception ex)
                {
                    ct.ThrowIfCancellationRequested();
                    if (IsDiskFull(ex)) throw new IOException("磁盘空间不足，已保留有效下载进度", ex);
                    last = ex;
                    routes.Failure(url, useProxy, last);
                }
                finally
                {
                    if (piece != null) lock (pieceGate) piece.Reading = false;
                    routeLease?.Dispose(); DownloadPerformance.Request(false, ioGroup);
                    DownloadPerformance.End("request.total|" + timingKey, attemptStarted);
                    DownloadPerformance.End("slot.lease|" + ioGroup, slotAcquiredAt);
                    ReleaseSlot();
                }
                DownloadPerformance.End("retry.failed-attempt|" + timingKey, attemptStarted);
                DownloadPerformance.Count("failure." + last.GetType().Name + "|" + timingKey);
                var statusError = last as HttpStatusException;
                hadTransientFailure |= IsRetryableNetworkFailure(last);
                if (statusError != null && IsPermanentHttpFailure(statusError.Status))
                    unavailable.Add(UnavailableRouteKey(url, useProxy));
                if (IsModpackContent(target) && statusError != null && statusError.Status == 403)
                {
                    string unavailableMessage = await ExplainUnavailableCurseForgeFileAsync(url, ct).ConfigureAwait(false);
                    if (!string.IsNullOrEmpty(unavailableMessage))
                        throw new CurseForgeFileUnavailableException(unavailableMessage, statusError);
                }
                if (IsConnectionTimeout(last) || last is EndOfStreamException)
                    // 超时与传输流被掐断属于"源不可用"：计入熔断计数，连续命中就临时跳过该主机。
                    MirrorPool.ReportTimeout(url);
                else if (!(last is HttpStatusException) || !((HttpStatusException)last).IsNotFound) MirrorPool.ReportFailure(url);
                if (batchRoutes != null && IsConnectionTimeout(last))
                {
                    if (batchRoutes.ReportTimeout(routeHost, useProxy, DownloadPerformance.Now))
                        DownloadPerformance.Count("route.cooldown|" + timingKey);
                }
                Log.Error("下载分片失败：目标文件=" + SafePath(target)
                    + "；临时分片=" + SafePath(path)
                    + "；源=" + SafeUrlForLog(url)
                    + "；分片=" + partIndex
                    + "；范围=" + start + "-" + (end >= 0 ? end.ToString() : "末尾")
                    + "；通道=" + (useProxy ? "系统代理" : "直连")
                    + "；重试=" + attempted + "/" + attempts
                    + "；异常=" + SafeExceptionText(last));
                // EOF / 连接重置时，若只有一个候选源，同源立即重开一次，避免瞬时抖动
                // 直接判失败；有多个候选源时优先切换线路，避免 BMCLAPI 等源断流后
                // 把一次重试预算浪费在同一条已断开的连接上。
                string failedKey = (url ?? "") + "|" + (useProxy ? "proxy" : "direct");
                if (IsStreamInterruption(last) && (urls.Count <= 1 || HasOnlyOneCandidateHost(urls))
                    && eofRetryUsed.Add(failedKey))
                {
                    tried.Remove(failedKey);
                    skipBackoff = true;
                    DownloadPerformance.Count("retry.immediate-eof|" + timingKey);
                    continue;
                }
            }
            throw new RoutesExhausted("下载失败：目标文件=" + SafePath(target)
                + "；临时分片=" + SafePath(path)
                + "；源=" + SafeUrlForLog(lastUrl)
                + "；分片=" + partIndex
                + "；范围=" + start + "-" + (end >= 0 ? end.ToString() : "末尾")
                + "；通道=" + (lastUseProxy ? "系统代理" : "直连")
                + "；重试耗尽=" + attempted + "/" + attempts
                + (unavailable.Count > 0 ? "；已跳过返回不可重试 HTTP 状态的下载源" : "")
                + "；异常=" + SafeExceptionMessage(last), hadTransientFailure, last);
            }
        }

        private static bool TrustedForgeFile(Uri uri) =>
            uri != null && uri.IsAbsoluteUri && uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort
            && uri.UserInfo.Length == 0 && uri.Fragment.Length == 0
            && (uri.Host == "mediafilez.forgecdn.net" || uri.Host == "edge.forgecdn.net" || uri.Host == "media.forgecdn.net")
            && uri.AbsolutePath.StartsWith("/files/", StringComparison.Ordinal);

        private static IDictionary<string, string> RequestHeadersForUrl(string url, IDictionary<string, string> supplied)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !TrustedForgeFile(uri)) return null;
            if (supplied != null) return supplied;
            string apiKey = Pel.ModpackImportService.ReadCurseForgeApiKeyForSearch();
            if (string.IsNullOrWhiteSpace(apiKey)) return null;
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { { "x-api-key", apiKey } };
        }

        private static async Task<string> ExplainUnavailableCurseForgeFileAsync(string url, CancellationToken ct)
        {
            string apiKey = Pel.ModpackImportService.ReadCurseForgeApiKeyForSearch();
            if (string.IsNullOrWhiteSpace(apiKey) || !Uri.TryCreate(url, UriKind.Absolute, out var uri)
                || !(uri.Host.EndsWith(".forgecdn.net", StringComparison.OrdinalIgnoreCase)
                    || (uri.Host.Equals("mod.mcimirror.top", StringComparison.OrdinalIgnoreCase)
                        && uri.AbsolutePath.StartsWith("/files/", StringComparison.Ordinal)))) return "";
            string[] parts = uri.AbsolutePath.Split('/');
            int files = Array.FindIndex(parts, p => string.Equals(p, "files", StringComparison.OrdinalIgnoreCase));
            long major, minor;
            if (files < 0 || files + 2 >= parts.Length
                || !long.TryParse(parts[files + 1], out major) || !long.TryParse(parts[files + 2], out minor)
                || major <= 0 || minor < 0 || minor >= 1000) return "";
            long fileId = major * 1000 + minor;
            try
            {
                Downloader.TransferClientFor(false, allowRedirect: false); // initialize shared TLS/SChannel defaults
                string json = await Downloader.CurseForgeImportMetadataAsync("/v1/mods/files", apiKey, true, fileId, ct).ConfigureAwait(false);
                var root = Json.AsObject(Json.Parse(json));
                var rows = Json.AsArray(Json.Get(root, "data")) ?? new List<object>();
                var file = rows.Select(Json.AsObject).FirstOrDefault(x => x != null && Json.Long(x, "id", 0) == fileId);
                if (file == null || Json.Bool(file, "isAvailable", true)) return "";
                string name = Json.Str(file, "fileName", "CurseForge 文件");
                return "CurseForge 已将必需文件“" + name + "”（文件 ID " + fileId
                    + "）标记为不可用；这份整合包引用了已下架文件，需要整合包作者更新/重新发布该文件后才能完整导入。";
            }
            catch (OperationCanceledException) { throw; }
            catch { return ""; }
        }

        // GitHub release links return short-lived HTTPS storage URLs. Keep all
        // other pinned downloads redirect-free and never copy credentials.
        private static bool JavaReleaseHop(Uri from, Uri to)
        {
            if (from == null || to == null || !from.IsAbsoluteUri || !to.IsAbsoluteUri
                || from.Scheme != "https" || to.Scheme != "https" || !from.IsDefaultPort || !to.IsDefaultPort
                || from.UserInfo.Length != 0 || to.UserInfo.Length != 0 || to.Fragment.Length != 0) return false;
            if (from.Host == "api.adoptium.net" && from.AbsolutePath.StartsWith("/v3/binary/", StringComparison.Ordinal))
                return to.Host == "github.com" && to.AbsolutePath.StartsWith("/adoptium/temurin", StringComparison.Ordinal);
            return from.Host == "github.com"
                && (from.AbsolutePath.StartsWith("/adoptium/temurin", StringComparison.Ordinal)
                    || from.AbsolutePath.StartsWith("/dragonwell-project/dragonwell", StringComparison.Ordinal))
                && from.AbsolutePath.Contains("/releases/download/")
                && (to.Host == "release-assets.githubusercontent.com" || to.Host == "objects.githubusercontent.com");
        }

        private static async Task<HttpResponseMessage> SendWithTrustedForgeRedirectsAsync(HttpRequestMessage original,
            bool useProxy, bool allowRedirect, IDictionary<string, string> headers, CancellationToken ct)
        {
            bool authenticated = NeedsAuthenticatedClient(headers);
            if (!authenticated && allowRedirect)
                return await Downloader.TransferClientFor(useProxy, allowRedirect)
                    .SendAsync(original, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);

            HttpRequestMessage current = original;
            for (int hop = 0; ; hop++)
            {
                var response = await Downloader.TransferClientFor(useProxy, allowRedirect: false)
                    .SendAsync(current, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                Uri location = response.Headers.Location;
                if ((int)response.StatusCode < 300 || (int)response.StatusCode >= 400 || location == null)
                {
                    if (!ReferenceEquals(current, original)) current.Dispose();
                    return response;
                }

                Uri next = location.IsAbsoluteUri ? location : new Uri(current.RequestUri, location);
                // Follow only HTTPS redirects within CurseForge's own CDN, keeping the
                // credential away from arbitrary package-provided redirect targets.
                if (hop >= 4 || !(authenticated ? TrustedForgeFile(next) : JavaReleaseHop(current.RequestUri, next)))
                {
                    if (!ReferenceEquals(current, original)) current.Dispose();
                    return response;
                }
                response.Dispose();
                if (!ReferenceEquals(current, original)) current.Dispose();
                current = new HttpRequestMessage(original.Method, next);
                foreach (var header in original.Headers)
                    if (authenticated || header.Key == "Range" || header.Key == "If-Range"
                        || header.Key == "User-Agent" || header.Key == "Accept-Encoding")
                        current.Headers.TryAddWithoutValidation(header.Key, header.Value);
                foreach (var property in original.Properties) current.Properties[property.Key] = property.Value;
            }
        }

        private static bool IsConnectionTimeout(Exception error)
        {
            for (var cause = error; cause != null; cause = cause.InnerException)
                if (cause is TimeoutException || (cause is WebException web && web.Status == WebExceptionStatus.Timeout)) return true;
            return false;
        }

        internal static bool IsDiskFull(Exception error)
        { for (var e = error; e != null; e = e.InnerException) if ((e.HResult & 65535) == 112 || (e.HResult & 65535) == 39) return true; return false; }

        /// <summary>低速分片日志节流：同一分片最多每 10 秒记一行。</summary>
        private static readonly ConcurrentDictionary<string, long> SlowShardLogAt =
            new ConcurrentDictionary<string, long>(StringComparer.OrdinalIgnoreCase);

        private static bool ShouldLogSlowShard(string path)
        {
            long now = DownloadPerformance.Now;
            long hz = System.Diagnostics.Stopwatch.Frequency;
            long last;
            if (SlowShardLogAt.TryGetValue(path ?? "", out last) && now - last < 10L * hz) return false;
            SlowShardLogAt[path ?? ""] = now;
            return true;
        }

        /// <summary>传输流被掐断（EOF / 连接被重置），区别于磁盘与解析错误。</summary>
        private static bool IsStreamInterruption(Exception error)
        {
            for (var cause = error; cause != null; cause = cause.InnerException)
            {
                if (cause is EndOfStreamException || cause is System.Net.Sockets.SocketException) return true;
                var io = cause as IOException;
                if (io == null || IsDiskFull(io)) continue;
                string message = io.Message ?? "";
                if (message.IndexOf("EOF", StringComparison.OrdinalIgnoreCase) >= 0
                    || message.IndexOf("0 个字节", StringComparison.Ordinal) >= 0) return true;
            }
            return false;
        }

        private static bool HasOnlyOneCandidateHost(IEnumerable<string> urls)
        {
            var hosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string url in urls ?? Enumerable.Empty<string>())
            {
                string host = MirrorPool.HostOf(url);
                if (!string.IsNullOrEmpty(host)) hosts.Add(host);
                if (hosts.Count > 1) return false;
            }
            return hosts.Count <= 1;
        }

        private static bool IsPermanentHttpFailure(int status)
        {
            return status >= 400 && status < 500 && status != 408 && status != 416 && status != 429;
        }

        private static string SafePath(string path)
        {
            try { return Path.GetFullPath(path); }
            catch { return path ?? ""; }
        }

        // Never persist URL user-info, query parameters, or fragments: these commonly
        // contain access tokens, signed URLs, or other credentials.
        private static string SafeUrlForLog(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return "<未知下载源>";
            Uri uri;
            if (Uri.TryCreate(value, UriKind.Absolute, out uri))
            {
                try
                {
                    var clean = new UriBuilder(uri) { UserName = "", Password = "", Query = "", Fragment = "" };
                    return clean.Uri.GetLeftPart(UriPartial.Path);
                }
                catch { }
            }
            int query = value.IndexOfAny(new[] { '?', '#' });
            return query >= 0 ? value.Substring(0, query) : value;
        }

        private static string SafeExceptionText(Exception error)
        {
            if (error == null) return "未知异常";
            return Regex.Replace(error.ToString(), @"https?://\S+", match => SafeUrlForLog(match.Value), RegexOptions.IgnoreCase);
        }

        private static string SafeExceptionMessage(Exception error)
        {
            if (error == null) return "未知错误";
            var messages = new List<string>();
            int depth = 0;
            for (Exception current = error; current != null && depth++ < 4; current = current.InnerException)
            {
                string message = current.Message;
                if (string.IsNullOrWhiteSpace(message)) message = current.GetType().Name;
                message = Regex.Replace(message, @"https?://\S+", match => SafeUrlForLog(match.Value), RegexOptions.IgnoreCase);
                if (!messages.Contains(message)) messages.Add(message);
            }
            return string.Join(" → ", messages);
        }
    }
}
