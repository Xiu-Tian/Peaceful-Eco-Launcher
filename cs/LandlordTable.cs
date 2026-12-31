using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Security.Cryptography;
using static Pel.LandlordCards;

namespace Pel
{
    // One independent deal per desk. Time advances on polls, even when
    // only guests are playing and the room owner's lobby is closed.
    internal sealed class LandlordTable
    {
        internal readonly string Id = Guid.NewGuid().ToString("N");
        internal readonly int Desk;
        private readonly Func<long> elapsed;
        internal LandlordTable(Func<long> clock = null, int desk = 0)
        {
            Desk = desk;
            if (clock != null) elapsed = clock;
            else
            {
                var timer = Stopwatch.StartNew();
                elapsed = () => timer.ElapsedMilliseconds;
            }
        }
        private readonly string[] owners = new string[3];
        private readonly Dictionary<string, int> dealtSeats = new Dictionary<string, int>();
        private readonly int[] players = new int[3];
        private readonly long[] seen = new long[3];
        // Only predefined line numbers cross the wire. Capture the voice at send
        // time, independently of the gameplay revision and subsequent changes.
        private readonly int[] voices = { 1, 2, 1 };
        private readonly long[] nextChat = new long[3];
        private readonly List<(long At, int Seq, int Seat, int Voice, int Line)> chats =
            new List<(long, int, int, int, int)>(6);
        private int chatSequence;
        private readonly string[] bids = new string[3];
        private readonly List<int>[] hands = { new List<int>(), new List<int>(), new List<int>() };
        private int[] bottom = new int[0];
        private string phase = "waiting";
        private int revision, turn = -1, landlord = -1, leader = -1, winner = -1, passes;
        private Move last;
        private long since;
        private bool Active => phase == "bid" || phase == "play";
        private int[] Counts => hands.Select(h => h.Count).ToArray();

        // The room holds its seating lock while inspecting these. A lobby poll
        // need not run the AI or serialize a private game to find a free seat.
        internal int Population => owners.Count(o => o != null);
        internal int Stage => Active ? 1 : phase == "over" ? 2 : 0;
        internal bool HasPlayer(string user) => Array.IndexOf(owners, user) >= 0;

        internal int FreeSeat(string user)
        {
            if (Active && dealtSeats.TryGetValue(user, out int original))
                return owners[original] == null ? original : -1;
            return Array.IndexOf(owners, null);
        }

        private void Deal()
        {
            int[] deck = Enumerable.Range(0, 54).ToArray();
            using (var random = RandomNumberGenerator.Create())
            {
                var bytes = new byte[4];
                for (int i = deck.Length - 1; i > 0; i--)
                {
                    random.GetBytes(bytes);
                    int j = (int)(BitConverter.ToUInt32(bytes, 0) % (i + 1));
                    int c = deck[i]; deck[i] = deck[j]; deck[j] = c;
                }
                random.GetBytes(bytes);
                turn = bytes[0] % 3;
            }
            dealtSeats.Clear();
            for (int i = 0; i < 3; i++)
            {
                hands[i] = deck.Skip(i * 17).Take(17).OrderByDescending(c => c).ToList();
                bids[i] = null;
                if (owners[i] != null) dealtSeats[owners[i]] = i;
            }
            bottom = deck.Skip(51).ToArray();
            landlord = leader = winner = -1;
            passes = 0;
            last = null;
            phase = "bid";
        }

        private bool Call(int bid)
        {
            if (bid != 0 && bid != 1) return false;
            bool finalChoice = bids[turn] != null;
            bids[turn] = landlord < 0 ? (bid == 1 ? "叫地主" : "不叫") : (bid == 1 ? "抢地主" : "不抢");
            if (bid == 1) landlord = turn;
            if (!finalChoice)
            {
                turn = (turn + 1) % 3;
                if (bids[turn] == null) return true;
                if (landlord < 0) { Deal(); return true; }
                // 被抢后，最先叫地主的玩家还有一次抢回机会。
                int caller = Array.IndexOf(bids, "叫地主");
                if (caller != landlord) { turn = caller; return true; }
            }
            turn = landlord;
            hands[turn].AddRange(bottom);
            hands[turn].Sort((a,b) => b.CompareTo(a));
            phase = "play";
            return true;
        }

        private bool Play(Move move)
        {
            if (move == null)
            {
                if (last == null) return false;
                if (++passes == 2) { last = null; passes = 0; }
            }
            else
            {
                if (!move.Beats(last)) return false;
                foreach (int card in move.Cards) hands[turn].Remove(card);
                last = move;
                leader = turn;
                passes = 0;
                if (hands[turn].Count == 0)
                {
                    phase = "over";
                    winner = turn;
                    return true;
                }
            }
            turn = (turn + 1) % 3;
            return true;
        }

        private bool Submit(int[] cards)
        {
            if (cards.Length == 0 || cards.Length > 20 || cards.Distinct().Count() != cards.Length ||
                cards.Any(c => !hands[turn].Contains(c))) return false;
            var move = Moves(cards).FirstOrDefault(m => m.Cards.Length == cards.Length && m.Beats(last));
            return move != null && Play(move);
        }

        private void Vacate(int seat)
        {
            players[seat] = 0;
            owners[seat] = null;
            voices[seat] = seat == 1 ? 2 : 1;
            nextChat[seat] = 0;
            chats.RemoveAll(c => c.Seat == seat);
            revision++;
        }

        internal void ExpireSeats(long now)
        {
            for (int i = 0; i < 3; i++)
            {
                if (players[i] == 0 || now - seen[i] <= 12000) continue;
                Vacate(i);
            }
        }

        private void Advance(long now)
        {
            ExpireSeats(now);
            if (!Active || now - since < (players[turn] == 0 ? 950 : 45000)) return;
            if (phase == "bid") Call(WantsLandlord(hands[turn], landlord >= 0) ? 1 : 0);
            else Play(Choices(hands[turn], last, turn, landlord, leader, Counts, true).FirstOrDefault());
            since = now;
            revision++;
        }

        private void Reset()
        {
            dealtSeats.Clear();
            Array.Clear(bids, 0, 3);
            foreach (var hand in hands) hand.Clear();
            phase = "waiting";
            turn = landlord = leader = winner = -1;
            passes = 0;
            last = null;
            revision++;
        }

        internal object Request(string user, int number, Dictionary<string, object> body)
        {
            lock (hands)
            {
                long now = elapsed();
                int me = Array.IndexOf(owners, user);
                if (me >= 0 && players[me] != 0) seen[me] = now;
                Advance(now);
                if (chats.Count > 0) chats.RemoveAll(c => now - c.At >= 5000);
                if (me >= 0 && players[me] == 0) me = -1;
                string command = Json.Str(Json.Pick(body, "action"), "poll");
                long requested = Json.Long(Json.Pick(body, "value"), -1);
                int value = requested >= 0 && requested <= int.MaxValue ? (int)requested : -1;
                string error = null;
                int[] hint = null;
                if (command != "poll" && Json.Str(Json.Pick(body, "id")) != Id) error = "changed";
                else if (command == "join" && me < 0)
                {
                    // A returning player cannot switch hands to see another seat.
                    me = FreeSeat(user);
                    if (me < 0) error = "full";
                    else
                    {
                        // A new player was not a participant in the last result.
                        if (phase == "over") Reset();
                        owners[me] = user;
                        if (Active) dealtSeats[user] = me;
                        players[me] = number;
                        if (value == 1 || value == 2) voices[me] = value;
                        seen[me] = now;
                        if (me == turn) since = now;
                        revision++;
                    }
                }
                else if (command == "leave" && me >= 0)
                {
                    Vacate(me);
                    me = -1;
                }
                else if (command == "voice" || command == "chat")
                {
                    if (me < 0) error = "changed";
                    else if (command == "voice")
                    {
                        if (value == 1 || value == 2) voices[me] = value;
                        else error = "invalid";
                    }
                    else if (value < 0 || value >= 12) error = "invalid";
                    else if (now < nextChat[me]) error = "cooldown";
                    else
                    {
                        nextChat[me] = now + 3000;
                        // Three seats, at most two messages per seat in five seconds.
                        chats.Add((now, ++chatSequence, me, voices[me], value));
                    }
                }
                else if (command != "poll" && command != "join" && command != "leave")
                {
                    if (me < 0 || Json.Long(Json.Pick(body, "revision"), -1) != revision) error = "changed";
                    else if (command == "start" && !Active)
                    {
                        Deal();
                        since = now;
                        revision++;
                    }
                    else if (me != turn || !Active) error = "changed";
                    else if (command == "hint" && phase == "play")
                    {
                        var choices = Choices(hands[me], last, me, landlord, leader, Counts, false);
                        if (choices.Count > 0) hint = choices[Math.Max(0, value) % choices.Count].Cards;
                        else error = "pass";
                    }
                    else
                    {
                        bool accepted = phase == "bid" ? command == "bid" && Call(value)
                            : command == "pass" ? Play(null)
                            : command == "play" && Submit(Json.Arr(Json.Pick(body, "cards"))
                                .Select(c => (int)Json.Long(c, -1)).ToArray());
                        if (!accepted) error = "invalid";
                        else { since = now; revision++; }
                    }
                }
                if (players.All(p => p == 0) && phase != "waiting") Reset();
                bool over = phase == "over";
                // Freeze arrays before releasing the lock. Do not serialize other hands.
                return new {
                    id = Id, desk = Desk, revision, me, phase, online = number != -1, players = players.ToArray(),
                    voices = me >= 0 ? voices.ToArray() : null,
                    chats = me >= 0 ? chats.Select(c => new[] { c.Seq, c.Seat, c.Voice, c.Line }).ToArray() : null,
                    open = owners.Contains(null) || owners.Contains(user), counts = Counts,
                    hand = me >= 0 ? hands[me].ToArray() : new int[0],
                    bottom = phase == "play" || over ? bottom : new int[0],
                    bids = bids.ToArray(), turn, landlord, leader, winner,
                    previous = last?.Cards, kind = last?.Kind, passes, hint, error,
                    seconds = Active ? Math.Max(0, 45 - (now - since) / 1000) : 0
                };
            }
        }
    }
}
