using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;

namespace Geode.Core
{
    /// <summary>Process-local ownership and rate limiting for Microsoft device login attempts.</summary>
    internal sealed class MicrosoftLoginSessions
    {
        private sealed class Session
        {
            internal MicrosoftAuth.DeviceCode Device;
            internal long ExpiresAt, NextPollAt;
        }

        private readonly object gate = new object();
        private readonly Dictionary<string, Session> sessions = new Dictionary<string, Session>(StringComparer.OrdinalIgnoreCase);
        private readonly Func<long> now;
        private readonly Func<MicrosoftAuth.DeviceCode, long> remainingLifetime;
        private readonly Timer cleanupTimer;

        internal MicrosoftLoginSessions(Func<long> monotonicMilliseconds = null, Func<MicrosoftAuth.DeviceCode, long> remainingLifetimeMilliseconds = null)
        {
            var clock = Stopwatch.StartNew();
            now = monotonicMilliseconds ?? (() => clock.ElapsedMilliseconds);
            remainingLifetime = remainingLifetimeMilliseconds ?? (device => device.RemainingMilliseconds);
            if (monotonicMilliseconds == null)
                cleanupTimer = new Timer(_ => Prune(), null, 15000, 15000);
        }

        internal string Add(MicrosoftAuth.DeviceCode device)
        {
            string id = Guid.NewGuid().ToString("N");
            lock (gate)
            {
                long t = now();
                PruneLocked(t);
                sessions.Add(id, new Session { Device = device, ExpiresAt = t + Math.Max(0L, remainingLifetime(device)),
                    NextPollAt = t + device.Interval * 1000L });
            }
            return id;
        }

        internal void Prune()
        {
            lock (gate) PruneLocked(now());
        }

        private void PruneLocked(long t)
        {
            // Expiry stops new polls, but an already-sent request can still return a valid token.
            foreach (var pair in sessions.Where(p => IsExpired(p.Value, t)
                && Volatile.Read(ref p.Value.Device.PollInProgress) == 0).ToArray())
                End(pair.Key, pair.Value, "expired");
        }

        private static bool IsExpired(Session session, long t)
        {
            // OAuth expiry limits redemption, not downstream work after a successful redemption.
            return t >= session.ExpiresAt && Volatile.Read(ref session.Device.Exchanged) == 0;
        }

        private void End(string id, Session session, string outcome)
        {
            if (sessions.Remove(id)) MicrosoftAuth.LogTerminal(session.Device, outcome);
        }

        private bool IsActive(string id)
        {
            lock (gate) return sessions.ContainsKey(id);
        }

        private static object Pending(int seconds)
            => new Dictionary<string, object> { { "pending", true }, { "interval", seconds } };

        private static InvalidOperationException Closed()
            => new InvalidOperationException("登录会话已结束、取消或过期，请重新开始。");

        internal object Poll(string id, Func<Account, object> commit)
        {
            Session session;
            lock (gate)
            {
                if (string.IsNullOrEmpty(id) || !sessions.TryGetValue(id, out session)) throw Closed();
                long t = now();
                var device = session.Device;
                if (Volatile.Read(ref device.PollInProgress) != 0 || Volatile.Read(ref device.Exchanged) != 0)
                    return Pending(Math.Max(1, Math.Min(device.Interval, 3600)));
                if (IsExpired(session, t))
                {
                    End(id, session, "expired");
                    throw new InvalidOperationException("设备码已过期，请重新开始登录。");
                }
                if (t < session.NextPollAt)
                    return Pending((int)Math.Max(1, (Math.Min(session.NextPollAt, session.ExpiresAt) - t + 999) / 1000));
                if (Interlocked.Exchange(ref device.PollInProgress, 1) != 0)
                    return Pending(Math.Max(1, Math.Min(device.Interval, 3600)));
            }

            try
            {
                var account = MicrosoftAuth.Poll(session.Device, () => IsActive(id));
                lock (gate)
                {
                    if (!sessions.ContainsKey(id)) throw Closed();
                    if (account == null)
                    {
                        long t = now();
                        if (IsExpired(session, t))
                        {
                            End(id, session, "expired");
                            throw new InvalidOperationException("设备码已过期，请重新开始登录。");
                        }
                        session.NextPollAt = t + session.Device.Interval * 1000L;
                        Volatile.Write(ref session.Device.PollInProgress, 0);
                        return Pending((int)Math.Max(1, (Math.Min(session.NextPollAt, session.ExpiresAt) - t + 999) / 1000));
                    }
                    // Cancellation and account commit are ordered by the same lock.
                    var result = commit(account);
                    End(id, session, "completed");
                    return result;
                }
            }
            catch
            {
                lock (gate)
                {
                    End(id, session, Volatile.Read(ref session.Device.Exchanged) != 0
                        ? "post_exchange_failed" : session.Device.PollOutcome);
                }
                throw;
            }
        }

        internal bool Cancel(string id)
        {
            lock (gate)
            {
                Session session;
                if (string.IsNullOrEmpty(id) || !sessions.TryGetValue(id, out session)) return false;
                End(id, session, "cancelled");
                return true;
            }
        }

        internal string VerificationUri(string id)
        {
            lock (gate)
            {
                long t = now();
                PruneLocked(t);
                Session session;
                if (string.IsNullOrEmpty(id) || !sessions.TryGetValue(id, out session) || IsExpired(session, t)) throw Closed();
                return session.Device.VerificationUri;
            }
        }
    }
}
