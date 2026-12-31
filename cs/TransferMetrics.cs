using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.NetworkInformation;
using System.Threading;
using System.Threading.Tasks;

namespace Geode.Core
{
    // Logical bytes successfully written by PEL, not the machine's disk throughput.
    internal sealed class TransferMetrics
    {
        internal static readonly AsyncLocal<TransferMetrics> Active = new AsyncLocal<TransferMetrics>();
        private long written;
        private long sampledBytes;
        private long sampledAt = Stopwatch.GetTimestamp();
        private long speed;
        private long network, sampledNetwork, observedNetwork;
        private long networkAt = Stopwatch.GetTimestamp();
        private long networkLastProgress;
        private long verifiedRate, verifiedAt;
        private Dictionary<string, long> lastReceiveCounters;
        private bool receiveBaselineTaken;
        private readonly Queue<(long at, long rate, long receiveRate)> networkWindow =
            new Queue<(long, long, long)>();
        internal bool NetworkEstimateUnverified { get; private set; }
        internal static void Network(int bytes)
        { var current = Active.Value; if (current != null && bytes > 0) Interlocked.Add(ref current.network, bytes); }
        internal long SampleNetwork(bool running)
            => SampleNetworkAt(running, Stopwatch.GetTimestamp(), ReadReceiveCounters);
        private long SampleNetworkAt(bool running, long now, Func<Dictionary<string, long>> readCounters)
        {
            lock (this)
            {
                NetworkEstimateUnverified = false;
                if (!running) return 0;
                long bytes = Interlocked.Read(ref network);
                if (!receiveBaselineTaken)
                {
                    lastReceiveCounters = readCounters();
                    receiveBaselineTaken = true;
                    networkAt = now;
                    sampledNetwork = bytes;
                }
                if (bytes > observedNetwork)
                {
                    observedNetwork = bytes;
                    networkLastProgress = now;
                }
                if (now - networkAt >= Stopwatch.Frequency)
                {
                    long elapsed = now - networkAt;
                    var received = readCounters();
                    if (TryReceiveDelta(lastReceiveCounters, received, out long delta))
                    {
                        double perSecond = (double)Stopwatch.Frequency / elapsed;
                        networkWindow.Enqueue((now, (long)((bytes - sampledNetwork) * perSecond), (long)(delta * perSecond)));
                    }
                    else networkWindow.Clear();
                    lastReceiveCounters = received;
                    networkAt = now;
                    sampledNetwork = bytes;
                }
                while (networkWindow.Count > 5 || (networkWindow.Count > 0
                    && now - networkWindow.Peek().at > 6L * Stopwatch.Frequency))
                    networkWindow.Dequeue();
                long idle = now - networkLastProgress;
                if (networkLastProgress == 0 || idle >= 5L * Stopwatch.Frequency) return 0;
                long HoldVerified()
                {
                    if (verifiedRate <= 0 || now - verifiedAt >= 4L * Stopwatch.Frequency) return 0;
                    return idle <= 2L * Stopwatch.Frequency ? verifiedRate
                        : (long)(verifiedRate * (5L * Stopwatch.Frequency - idle) / (3.0 * Stopwatch.Frequency));
                }
                if (lastReceiveCounters == null) { NetworkEstimateUnverified = true; return HoldVerified(); }
                if (networkWindow.Count < 3) return HoldVerified();
                // Use the lower median of independent one-second-or-longer samples.
                // An isolated burst cannot raise it, but fast sustained traffic can.
                var rates = new long[networkWindow.Count];
                var receiveRates = new long[networkWindow.Count];
                int i = 0;
                foreach (var sample in networkWindow)
                {
                    rates[i] = sample.rate;
                    receiveRates[i++] = sample.receiveRate;
                }
                Array.Sort(rates);
                Array.Sort(receiveRates);
                int median = (rates.Length - 1) / 2;
                long rate = rates[median];
                // These counters include other processes and LAN traffic. They are
                // only a plausibility check, never a replacement for PEL's rate.
                if (rate > receiveRates[median])
                {
                    NetworkEstimateUnverified = true;
                    return HoldVerified();
                }
                // A median of zero over a short pause is not necessarily a stop.
                if (rate > 0 && idle < 2L * Stopwatch.Frequency)
                {
                    verifiedRate = rate;
                    verifiedAt = networkAt;
                }
                return HoldVerified();
            }
        }

        private static Dictionary<string, long> ReadReceiveCounters()
        {
            try
            {
                var counters = new Dictionary<string, long>(StringComparer.Ordinal);
                foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (adapter.OperationalStatus != OperationalStatus.Up
                        || adapter.NetworkInterfaceType == NetworkInterfaceType.Loopback
                        || adapter.NetworkInterfaceType == NetworkInterfaceType.Tunnel
                        || adapter.GetIPProperties().GatewayAddresses.Count == 0) continue;
                    long received = adapter.GetIPStatistics().BytesReceived;
                    if (received < 0) return null;
                    counters[adapter.Id] = received;
                }
                return counters.Count == 0 ? null : counters;
            }
            catch (NetworkInformationException) { return null; }
            catch (PlatformNotSupportedException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
            catch (System.Security.SecurityException) { return null; }
        }

        private static bool TryReceiveDelta(Dictionary<string, long> before, Dictionary<string, long> after, out long delta)
        {
            delta = 0;
            if (before == null || after == null || before.Count != after.Count) return false;
            foreach (var counter in after)
            {
                if (!before.TryGetValue(counter.Key, out long previous) || counter.Value < previous) return false;
                delta += counter.Value - previous;
            }
            return true;
        }
        internal static void Written(int bytes)
        {
            var current = Active.Value;
            if (current != null && bytes > 0) Interlocked.Add(ref current.written, bytes);
        }
        internal long Sample(bool running)
        {
            lock (this)
            {
                long now = Stopwatch.GetTimestamp();
                double seconds = (now - sampledAt) / (double)Stopwatch.Frequency;
                if (!running) return speed = 0;
                if (seconds >= 0.4)
                {
                    long bytes = Interlocked.Read(ref written);
                    speed = (long)(Math.Max(0, bytes - sampledBytes) / seconds);
                    sampledBytes = bytes;
                    sampledAt = now;
                }
                return speed;
            }
        }
        internal static async Task CopyAsync(Stream input, Stream output, CancellationToken ct)
        {
            var buffer = new byte[65536];
            int count;
            while ((count = await input.ReadAsync(buffer, 0, buffer.Length, ct).ConfigureAwait(false)) > 0)
            {
                await output.WriteAsync(buffer, 0, count, ct).ConfigureAwait(false);
                Written(count);
            }
        }
        internal static void Copy(Stream input, Stream output)
        {
            var buffer = new byte[65536];
            int count;
            while ((count = input.Read(buffer, 0, buffer.Length)) > 0)
            {
                output.Write(buffer, 0, count);
                Written(count);
            }
        }
    }
}
