using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace Geode.Core
{
    /// <summary>
    /// A bounded producer/consumer stage. Producers resolve metadata; ready items
    /// enter the download queue immediately while other producers keep resolving.
    /// Per-item failures are reported without cancelling unrelated work.
    /// </summary>
    internal static class BoundedWorkPipeline
    {
        private sealed class Entry<TInput, TReady> where TReady : class
        {
            internal TInput Input;
            internal TReady Ready;
            internal long EnqueuedAt;
        }

        internal static async Task RunAsync<TInput, TReady>(IList<TInput> inputs, int producerCount,
            int consumerCount, int queueCapacity,
            Func<TInput, CancellationToken, Task<TReady>> produce,
            Func<TInput, TReady, double, CancellationToken, Task> consume,
            Action<TInput, Exception> failed, CancellationToken cancellationToken) where TReady : class
        {
            if (inputs == null || inputs.Count == 0) return;
            if (producerCount < 1) producerCount = 1;
            if (consumerCount < 1) consumerCount = 1;
            if (queueCapacity < 1) queueCapacity = consumerCount;
            var queue = new BlockingCollection<Entry<TInput, TReady>>(queueCapacity);
            int next = -1;
            var producers = new Task[Math.Min(producerCount, inputs.Count)];
            var consumers = new Task[Math.Min(consumerCount, inputs.Count)];

            for (int i = 0; i < consumers.Length; i++)
            {
                consumers[i] = Task.Run(async () =>
                {
                    foreach (Entry<TInput, TReady> entry in queue.GetConsumingEnumerable(cancellationToken))
                    {
                        try
                        {
                            double queuedMs = (Stopwatch.GetTimestamp() - entry.EnqueuedAt) * 1000.0 / Stopwatch.Frequency;
                            await consume(entry.Input, entry.Ready, queuedMs, cancellationToken).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                        catch (Exception ex) { failed(entry.Input, ex); }
                    }
                }, cancellationToken);
            }

            for (int i = 0; i < producers.Length; i++)
            {
                producers[i] = Task.Run(async () =>
                {
                    while (true)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        int index = Interlocked.Increment(ref next);
                        if (index >= inputs.Count) return;
                        TInput input = inputs[index];
                        try
                        {
                            TReady ready = await produce(input, cancellationToken).ConfigureAwait(false);
                            if (ready == null) continue;
                            queue.Add(new Entry<TInput, TReady>
                            { Input = input, Ready = ready, EnqueuedAt = Stopwatch.GetTimestamp() }, cancellationToken);
                        }
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                        catch (Exception ex) { failed(input, ex); }
                    }
                }, cancellationToken);
            }

            Task producerCompletion = Task.WhenAll(producers);
            Task closeQueue = producerCompletion.ContinueWith(_ => queue.CompleteAdding(),
                CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            try { await Task.WhenAll(producerCompletion, closeQueue, Task.WhenAll(consumers)).ConfigureAwait(false); }
            finally { queue.Dispose(); }
        }
    }
}
