using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Web.Script.Serialization;

namespace Geode.Core
{
    // Diagnostic only: no scheduling, source ranking, timeout or retry decisions.
    internal static class DownloadPerformance
    {
        private static readonly AsyncLocal<Session> Active = new AsyncLocal<Session>();
        private static readonly AsyncLocal<FileTrace> ActiveFile = new AsyncLocal<FileTrace>();
        private static readonly AsyncLocal<string> TransferGroup = new AsyncLocal<string>();
        private static readonly object OutputGate = new object();
        internal sealed class Counter { internal long Count, Ticks, Bytes, MaxTicks; }
        internal sealed class Session
        {
            internal readonly ConcurrentDictionary<string, Counter> Counters = new ConcurrentDictionary<string, Counter>();
            internal readonly long Started = Stopwatch.GetTimestamp();
            internal readonly string Kind, Directory;
            internal int Requests, Peak;
            internal int SpanCount;
            internal readonly ConcurrentDictionary<string, Counter> ActiveByGroup = new ConcurrentDictionary<string, Counter>();
            internal readonly ConcurrentQueue<object> Spans = new ConcurrentQueue<object>();
            internal readonly object WriteLatencyGate = new object();
            internal readonly List<double> WriteLatencyMs = new List<double>();
            internal Session(string kind) { Kind = kind; Directory = Pel.LogPaths.Downloads; }
        }
        internal sealed class FileTrace
        {
            internal readonly string Id;
            private long waitTicks;
            private long networkTicks;
            private int retries;
            internal FileTrace(string id) { Id = id; }
            internal double WaitMs { get { return Math.Round(Interlocked.Read(ref waitTicks) * 1000.0 / Stopwatch.Frequency, 1); } }
            internal double NetworkMs { get { return Math.Round(Interlocked.Read(ref networkTicks) * 1000.0 / Stopwatch.Frequency, 1); } }
            internal int Retries { get { return Volatile.Read(ref retries); } }
            internal void AddWait(long ticks) { if (ticks > 0) Interlocked.Add(ref waitTicks, ticks); }
            internal void AddNetwork(long ticks) { if (ticks > 0) Interlocked.Add(ref networkTicks, ticks); }
            internal void AddRetry() { Interlocked.Increment(ref retries); }
        }
        private sealed class FileTraceScope : IDisposable
        {
            private readonly FileTrace previous;
            private int disposed;
            internal FileTraceScope(FileTrace value) { previous = ActiveFile.Value; ActiveFile.Value = value; }
            public void Dispose() { if (Interlocked.Exchange(ref disposed, 1) == 0) ActiveFile.Value = previous; }
        }
        internal sealed class Lease : IDisposable
        {
            private Session session;
            private readonly bool owned;
            private string outcome = "unknown";
            internal Lease(Session value, bool owner) { session = value; owned = owner; }
            internal void Outcome(string value) { outcome = value; }
            public void Dispose()
            {
                if (!owned || session == null) return;
                var value = session; session = null; Active.Value = null;
                try
                {
                    var rows = value.Counters.OrderBy(p => p.Key).Select(p => new Dictionary<string, object> {
                        { "metric", p.Key }, { "count", Interlocked.Read(ref p.Value.Count) },
                        { "workerMs", Milliseconds(Interlocked.Read(ref p.Value.Ticks)) },
                        { "maxMs", Milliseconds(Interlocked.Read(ref p.Value.MaxTicks)) }, { "bytes", Interlocked.Read(ref p.Value.Bytes) }
                    }).ToArray();
                    double[] writeSamples;
                    lock(value.WriteLatencyGate) writeSamples=value.WriteLatencyMs.OrderBy(x=>x).ToArray();
                    double Quantile(double q) => writeSamples.Length==0?0:writeSamples[Math.Min(writeSamples.Length-1,(int)Math.Ceiling(q*writeSamples.Length)-1)];
                    var report = new Dictionary<string, object> {
                        { "schema", 1 }, { "utc", DateTime.UtcNow.ToString("O") }, { "kind", value.Kind }, { "outcome", outcome },
                        { "version", Pel.LauncherUpdater.CurrentVersion() }, { "wallMs", Milliseconds(Stopwatch.GetTimestamp()-value.Started) },
                        { "peakActiveRequests", value.Peak },
                        { "writeLatencyMs", new Dictionary<string,object>{{"count",writeSamples.Length},{"p50",Math.Round(Quantile(.50),3)},{"p95",Math.Round(Quantile(.95),3)},{"p99",Math.Round(Quantile(.99),3)},{"max",writeSamples.Length==0?0:Math.Round(writeSamples[writeSamples.Length-1],3)}} },
                        { "configuredConnections", Pel.Store.LoadSettings().DownloadThreads },
                        { "timingNote", "workerMs overlaps across threads. queue.before-route attributes the slot wait to the subsequently selected source; not server latency. queue.occupied samples the active mix once at the start of each saturated wait (bytes unused). headers includes DNS/TCP/TLS/proxy/TTFB." }, { "metrics", rows }, { "stageSpans", value.Spans.ToArray() }
                    };
                    string json = new JavaScriptSerializer { MaxJsonLength = 1024*1024 }.Serialize(report);
                    lock (OutputGate)
                    {
                        Pel.LogPaths.Append("下载性能", json);
                    }
                }
                catch { /* Diagnostics must not change the task result. */ }
            }
        }
        private sealed class Timer : IDisposable
        {
            private int disposed;
            private readonly Session session;
            private readonly string key;
            private readonly long started = Stopwatch.GetTimestamp();
            internal Timer(Session owner,string metric) { session=owner; key=metric; }
            public void Dispose()
            {
                if(Interlocked.Exchange(ref disposed,1)!=0)return;
                long end=Stopwatch.GetTimestamp();Record(session,key,end-started,0);
                if((key.StartsWith("stage.")||key.StartsWith("install."))&&Interlocked.Increment(ref session.SpanCount)<=256)
                    session.Spans.Enqueue(new Dictionary<string,object>{{"stage",key},{"startMs",Milliseconds(started-session.Started)},{"endMs",Milliseconds(end-session.Started)}});
            }
        }
        private sealed class Empty : IDisposable { public void Dispose() { } }
        private sealed class GroupScope : IDisposable
        {
            private readonly string previous = TransferGroup.Value;
            internal GroupScope(string value) { TransferGroup.Value = value; }
            public void Dispose() { TransferGroup.Value = previous; }
        }
        private static readonly IDisposable None = new Empty();
        internal static Lease Begin(string kind)
        {
            if(Active.Value!=null)return new Lease(Active.Value,false);
            var session=new Session(kind);Active.Value=session;return new Lease(session,true);
        }
        internal static IDisposable Measure(string metric)
        { var session=Active.Value;return session==null?None:new Timer(session,metric); }
        internal static IDisposable UseFileTrace(FileTrace trace) { return new FileTraceScope(trace); }
        internal static IDisposable UseTransferGroup(string name) => new GroupScope(name);
        internal static void TraceWait(long ticks) { var trace = ActiveFile.Value; if (trace != null) trace.AddWait(ticks); }
        internal static void TraceNetwork(long ticks) { var trace = ActiveFile.Value; if (trace != null) trace.AddNetwork(ticks); }
        internal static void TraceRetry() { var trace = ActiveFile.Value; if (trace != null) trace.AddRetry(); }
        internal static long Now { get { return Stopwatch.GetTimestamp(); } }
        internal static void End(string metric,long started,long bytes=0) { Record(Active.Value,metric,Stopwatch.GetTimestamp()-started,bytes); }
        internal static void Count(string metric,long bytes=0) { Record(Active.Value,metric,0,bytes); }
        internal static void ObserveWriteLatency(long ticks)
        {
            var s=Active.Value;if(s==null)return;
            lock(s.WriteLatencyGate)if(s.WriteLatencyMs.Count<100000)s.WriteLatencyMs.Add(Milliseconds(ticks));
        }
        internal static void Duration(string metric,long ticks) { if(ticks>=0)Record(Active.Value,metric,ticks,0); }
        internal static void Items(string metric,long count)
        { var s=Active.Value;if(s!=null)Interlocked.Add(ref s.Counters.GetOrAdd(metric,_=>new Counter()).Count,count); }
        private static double Milliseconds(long ticks) { return Math.Round(ticks*1000.0/Stopwatch.Frequency,3); }
        private static void Record(Session session,string key,long ticks,long bytes)
        {
            if(session==null)return;
            var c=session.Counters.GetOrAdd(key,_=>new Counter());Interlocked.Increment(ref c.Count);Interlocked.Add(ref c.Ticks,ticks);Interlocked.Add(ref c.Bytes,bytes);
            long old;do { old=Interlocked.Read(ref c.MaxTicks);if(old>=ticks)break; } while(Interlocked.CompareExchange(ref c.MaxTicks,ticks,old)!=old);
        }
        internal static void Request(bool start, string group)
        {
            var session=Active.Value;if(session==null)return;
            var groupActive = session.ActiveByGroup.GetOrAdd(group, _ => new Counter());
            if (start) Interlocked.Increment(ref groupActive.Count); else Interlocked.Decrement(ref groupActive.Count);
            int active=start?Interlocked.Increment(ref session.Requests):Interlocked.Decrement(ref session.Requests),old;
            do { old=session.Peak;if(old>=active)break; }while(Interlocked.CompareExchange(ref session.Peak,active,old)!=old);
        }
        internal static void ObserveSaturation(string waitingGroup)
        {
            var session = Active.Value;
            if (session == null) return;
            Record(session, "queue.saturated|" + waitingGroup, 0, 0);
            foreach (var row in session.ActiveByGroup)
            {
                int occupied = (int)Math.Max(0, Interlocked.Read(ref row.Value.Count));
                if (occupied > 0)
                    Items("queue.occupied|" + waitingGroup + "|" + row.Key, occupied);
            }
        }
        internal static string Group(string path)
        {
            if (TransferGroup.Value != null) return TransferGroup.Value;
            string p=(path??"").Replace('\\','/').ToLowerInvariant();
            if(p.Contains("/.pel-pack-downloads/"))return "modpack-files";
            if(p.Contains("/assets/indexes/"))return "asset-index";
            if(p.Contains("/assets/objects/"))return "assets";
            if(p.Contains("/libraries/"))return "libraries";
            if(p.Contains("/installers/") || (p.Contains("/installer-work/") && p.EndsWith("-installer.jar")))return "loader-installer";
            if(p.Contains("/versions/")&&p.EndsWith(".jar"))return "client-or-loader-jar";
            return "other";
        }
    }
}
