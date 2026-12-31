using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Geode.Core
{
    /// <summary>
    /// Runs independent preparation branches concurrently while keeping each branch's
    /// phase counters isolated. This is used for modpack base/content/override work.
    /// </summary>
    internal static class ParallelInstallBranches
    {
        internal sealed class Branch
        {
            internal string Name;
            internal double Weight;
            internal Action<Job> Run;
            internal bool EstimateDownload;

            internal Branch(string name, double weight, Action<Job> run, bool estimateDownload = false)
            {
                Name = name;
                Weight = weight;
                Run = run;
                EstimateDownload = estimateDownload;
            }
        }

        internal static TaskProgress Run(Job parent, string title, double startPercent, double endPercent,
            params Branch[] branches)
        {
            if (parent == null) throw new ArgumentNullException("parent");
            if (branches == null || branches.Length == 0) return new TaskProgress { Phase = title };
            if (branches.Any(branch => branch == null || branch.Run == null || branch.Weight < 0
                || double.IsNaN(branch.Weight) || double.IsInfinity(branch.Weight)))
                throw new ArgumentException("并行安装阶段定义无效", "branches");

            double weightTotal = branches.Sum(branch => branch.Weight);
            if (weightTotal <= 0) throw new ArgumentException("并行安装阶段缺少有效权重", "branches");

            var gate = new object();
            var complete = new bool[branches.Length];
            var children = new ActionJob[branches.Length];
            Exception firstFailure = null;
            int remaining = branches.Length;
            var finished = new ManualResetEventSlim(false);
            var parentStateHandler = new Action<Job>(_ =>
            {
                lock (gate)
                {
                    foreach (ActionJob child in children)
                    {
                        if (child == null) continue;
                        if (parent.State == JobState.Paused) child.Pause();
                        else if (parent.State == JobState.Running) child.Resume();
                    }
                }
            });

            TaskProgress latest = new TaskProgress { Phase = title };
            Action report = () =>
            {
                TaskProgress combined;
                double donePercent = 0;
                lock (gate)
                {
                    double totalBytes = 0, doneBytes = 0, speed = 0;
                    int totalFiles = 0, doneFiles = 0, failedFiles = 0;
                    bool byteTotalExact = true, hasByteTotal = false;
                    var active = new System.Collections.Generic.List<string>();
                    TaskProgress etaDownload = null;
                    for (int i = 0; i < branches.Length; i++)
                    {
                        double weight = branches[i].Weight / weightTotal;
                        TaskProgress branchProgress = children[i].Progress;
                        double branchPercent = complete[i] ? 100 : branchProgress.Percent;
                        donePercent += weight * branchPercent;
                        totalBytes += branchProgress.TotalBytes;
                        doneBytes += branchProgress.DoneBytes;
                        speed += branchProgress.SpeedBps;
                        totalFiles += branchProgress.TotalFiles;
                        doneFiles += branchProgress.DoneFiles;
                        failedFiles += branchProgress.FailedFiles;
                        if (branchProgress.TotalBytes > 0)
                        {
                            hasByteTotal = true;
                            byteTotalExact &= branchProgress.ByteTotalExact;
                        }
                        if (!complete[i])
                        {
                            // Keep the phase stable while file names and hashes change.
                            // The task logger treats every phase change as a new event.
                            active.Add(branches[i].Name);
                            if (branches[i].EstimateDownload && branchProgress.ByteTotalExact
                                && branchProgress.TotalBytes > 0 && branchProgress.DoneBytes < branchProgress.TotalBytes)
                            {
                                etaDownload = branchProgress.Clone();
                                etaDownload.Phase = branches[i].Name;
                            }
                            else if (etaDownload == null) etaDownload = branchProgress.EtaDownload;
                        }
                    }

                    string phaseText = active.Count == 0 ? title + "：完成" : title + "（" + string.Join("；", active) + "）";
                    combined = new TaskProgress
                    {
                        Phase = phaseText,
                        TotalBytes = (long)Math.Min(long.MaxValue, totalBytes),
                        DoneBytes = (long)Math.Min(long.MaxValue, doneBytes),
                        TotalFiles = totalFiles,
                        DoneFiles = doneFiles,
                        FailedFiles = failedFiles,
                        SpeedBps = speed,
                        ByteTotalExact = active.Count == 1 && hasByteTotal && byteTotalExact,
                        EtaDownload = etaDownload,
                    };
                    latest = combined;
                }

                double mapped = startPercent + (endPercent - startPercent) * donePercent / 100.0;
                parent.ReportProgressSnapshot(combined, mapped, combined.Phase);
            };

            parent.StateChanged += parentStateHandler;
            try
            {
                for (int i = 0; i < branches.Length; i++)
                {
                    int slot = i;
                    children[i] = new ActionJob(title + " / " + branches[i].Name, child =>
                    {
                        if (parent.State == JobState.Paused) child.Pause();
                        child.CancellationToken.ThrowIfCancellationRequested();
                        branches[slot].Run(child);
                    }, true);
                    children[i].StateChanged += sender =>
                    {
                        bool failed = sender.State == JobState.Failed;
                        lock (gate)
                        {
                            if (sender.State == JobState.Done) complete[slot] = true;
                            if (failed && firstFailure == null) firstFailure = sender.Failure;
                        }
                        if (failed)
                        {
                            foreach (ActionJob peer in children)
                                if (peer != null && !ReferenceEquals(peer, sender)) peer.Cancel();
                        }
                    };
                }

                // Cancellation and pause always flow from the visible parent job to
                // the private workers. Workers never mutate the parent's phase scopes.
                CancellationTokenRegistration[] registrations = children
                    .Select(child => parent.CancellationToken.Register(child.Cancel)).ToArray();
                try
                {
                    report();
                    foreach (ActionJob child in children) child.RunAsync(() =>
                    {
                        if (Interlocked.Decrement(ref remaining) == 0) finished.Set();
                    });

                    try
                    {
                        // Sample on the coordinator so worker callbacks cannot
                        // publish stale snapshots or block on UI/logging.
                        while (!finished.Wait(250))
                        {
                            parent.CancellationToken.ThrowIfCancellationRequested();
                            report();
                            if (parent.State == JobState.Paused) parent.Pump();
                        }
                        parent.Pump();
                    }
                    catch
                    {
                        foreach (ActionJob child in children) child.Cancel();
                        finished.Wait();
                        throw;
                    }
                }
                finally
                {
                    foreach (CancellationTokenRegistration registration in registrations) registration.Dispose();
                }

                if (parent.CancellationToken.IsCancellationRequested)
                    throw new OperationCanceledException("整合包并行准备已取消", parent.CancellationToken);
                if (firstFailure != null)
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(firstFailure).Throw();
                if (children.Any(child => child.State != JobState.Done))
                    throw new OperationCanceledException("整合包并行准备未全部完成");
                report();
                return latest;
            }
            finally
            {
                parent.StateChanged -= parentStateHandler;
                finished.Dispose();
            }
        }
    }
}
