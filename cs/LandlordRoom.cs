using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

namespace Pel
{
    // Lives with RoomControl on the host. The client never supplies a player ID.
    // Selection and seating are one transaction even if two guests race for #3.
    internal sealed class LandlordRoom
    {
        // The existing room supports up to 254 endpoints. Compact lobby rows
        // for all 85 possible three-seat desks fit in the 4096-byte envelope.
        private const int MaxDesks = 85;
        private readonly SortedDictionary<int, LandlordTable> desks = new SortedDictionary<int, LandlordTable>();
        private readonly string lobbyId = Guid.NewGuid().ToString("N");
        private readonly Func<long> elapsed;

        internal LandlordRoom(Func<long> clock = null)
        {
            var timer = Stopwatch.StartNew();
            elapsed = clock ?? (() => timer.ElapsedMilliseconds);
        }

        private void Prune()
        {
            long now = elapsed();
            foreach (var table in desks.Values) table.ExpireSeats(now);
            foreach (var key in desks.Where(p => p.Value.Population == 0).Select(p => p.Key).ToArray())
                desks.Remove(key);
        }

        private object Lobby(string error = null)
        {
            // Never return a hand, bid, last play, player identity or table ID
            // from another desk. Rows are [display number, humans, phase code].
            return new {
                id = lobbyId, desk = 0, revision = 0, me = -1, phase = "waiting",
                online = true, open = true, hand = Array.Empty<int>(), error,
                desks = desks.Values.Select(t => new[] { t.Desk, t.Population, t.Stage }).ToArray()
            };
        }

        private LandlordTable Match(string user)
        {
            // Fill waiting/finished groups before replacing a bot mid-game.
            // Prefer the fullest group, breaking ties by its stable desk number.
            return desks.Values.Where(t => t.FreeSeat(user) >= 0)
                .OrderBy(t => t.Stage == 1).ThenByDescending(t => t.Population).FirstOrDefault();
        }

        private LandlordTable CreateDesk()
        {
            if (desks.Count >= MaxDesks) return null;
            int number = 1;
            while (desks.ContainsKey(number)) number++;
            var table = new LandlordTable(elapsed, number);
            desks.Add(number, table);
            return table;
        }

        internal object Request(string user, int number, Dictionary<string, object> body)
        {
            string action = Json.Str(Json.Pick(body, "action"), "poll");
            string id = Json.Str(Json.Pick(body, "id"));
            lock (desks)
            {
                var seated = desks.Values.FirstOrDefault(t => t.HasPlayer(user));
                if (seated != null)
                {
                    // Commands always route by authenticated membership, never by
                    // the requested desk number. The table checks ID and revision.
                    if (action != "leave" || id != seated.Id)
                        return seated.Request(user, number, body);
                    seated.Request(user, number, body);
                    Prune();
                    return Lobby();
                }

                Prune();
                if (action == "poll" || action == "leave") return Lobby();
                if (action != "join") return Lobby("changed");

                long target = Json.Long(Json.Pick(body, "desk"));
                if (target < -1 || target > MaxDesks) return Lobby("changed");
                if (id != lobbyId && !(target == 0 && desks.Values.Any(t => t.Id == id)))
                    return Lobby("changed");

                LandlordTable table;
                if (target > 0)
                {
                    // Do not quietly move friends to a different table when
                    // their explicitly selected desk fills or disappears.
                    if (!desks.TryGetValue((int)target, out table)) return Lobby("changed");
                    if (table.FreeSeat(user) < 0) return Lobby("full");
                }
                else table = target == -1 ? CreateDesk() : Match(user) ?? CreateDesk();
                if (table == null) return Lobby("full");
                return table.Request(user, number, new Dictionary<string, object> {
                    { "id", table.Id }, { "action", "join" }, { "value", Json.Pick(body, "value") }
                });
            }
        }
    }
}
