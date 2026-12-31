using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

namespace Geode.Core
{
    // A modpack batch shares observations across its files. This state is
    // deliberately not persisted and never removes a route from the candidates.
    internal sealed class ModpackRouteHealth : IDisposable
    {
        private const int TimeoutThreshold = 3;
        private const int MaxRoutes = 128;
        private const int CoolingConcurrency = 2;
        private static readonly long FailureWindow = 45L * Stopwatch.Frequency;
        private static readonly long Cooldown = 30L * Stopwatch.Frequency;
        private static readonly AsyncLocal<ModpackRouteHealth> CurrentBatch = new AsyncLocal<ModpackRouteHealth>();
        private readonly object sync = new object();
        private readonly Dictionary<string, Route> routes = new Dictionary<string, Route>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, int> active = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        private readonly ModpackRouteHealth previous;
        private sealed class Route { internal int Timeouts; internal long FirstTimeout, Until; }
        internal static ModpackRouteHealth Current => CurrentBatch.Value;

        internal ModpackRouteHealth()
        {
            previous = CurrentBatch.Value;
            CurrentBatch.Value = this;
        }

        private static string Key(string host, bool useProxy) => (useProxy ? "proxy|" : "direct|") + host;

        internal bool IsCooling(string host, bool useProxy, long now)
        {
            if (string.IsNullOrEmpty(host)) return false;
            lock (sync) return routes.TryGetValue(Key(host, useProxy), out var route) && route.Until > now;
        }

        // Called after obtaining a global slot. Never wait while holding it:
        // the caller tries another eligible route if a cooled one is busy.
        internal IDisposable TryAcquire(string host, bool useProxy, long now, bool allowOnlyRoute)
        {
            if (string.IsNullOrEmpty(host)) return EmptyLease.Instance;
            string key = Key(host, useProxy);
            lock (sync)
            {
                active.TryGetValue(key, out int used);
                if (!allowOnlyRoute && used >= CoolingConcurrency
                    && routes.TryGetValue(key, out var route) && route.Until > now) return null;
                active[key] = used + 1;
                return new RouteLease(this, key);
            }
        }

        private sealed class EmptyLease : IDisposable
        {
            internal static readonly EmptyLease Instance = new EmptyLease();
            public void Dispose() { }
        }

        private sealed class RouteLease : IDisposable
        {
            private ModpackRouteHealth owner;
            private readonly string key;
            internal RouteLease(ModpackRouteHealth owner, string key) { this.owner = owner; this.key = key; }
            public void Dispose()
            {
                var value = Interlocked.Exchange(ref owner, null);
                if (value == null) return;
                lock (value.sync)
                {
                    if (value.active[key] <= 1) value.active.Remove(key);
                    else value.active[key]--;
                }
            }
        }

        // True only when entering a new cooldown, for diagnostic counters.
        internal bool ReportTimeout(string host, bool useProxy, long now)
        {
            if (string.IsNullOrEmpty(host)) return false;
            string key = Key(host, useProxy);
            lock (sync)
            {
                if (!routes.TryGetValue(key, out var route))
                {
                    if (routes.Count >= MaxRoutes)
                    {
                        string expired = null;
                        foreach (var candidate in routes)
                        {
                            if (candidate.Value.Until <= now && now - candidate.Value.FirstTimeout >= FailureWindow)
                            { expired = candidate.Key; break; }
                        }
                        if (expired == null) return false;
                        routes.Remove(expired);
                    }
                    routes[key] = route = new Route();
                }
                if (route.Until > now) return false; // concurrent in-flight timeouts don't extend the cooldown
                if (route.Until != 0 || now - route.FirstTimeout >= FailureWindow)
                {
                    route.Until = 0;
                    route.Timeouts = 0;
                }
                if (route.Timeouts == 0) route.FirstTimeout = now;
                if (++route.Timeouts < TimeoutThreshold) return false;
                route.Until = now + Cooldown;
                return true;
            }
        }

        internal void ReportSuccess(string host, bool useProxy, long now)
        {
            if (string.IsNullOrEmpty(host)) return;
            string key = Key(host, useProxy);
            lock (sync)
                if (routes.TryGetValue(key, out var route) && route.Until <= now) routes.Remove(key);
        }

        public void Dispose() { CurrentBatch.Value = previous; }
    }
}
