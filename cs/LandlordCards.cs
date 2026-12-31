using System;
using System.Collections.Generic;
using System.Linq;

namespace Pel
{
    // Card IDs 0..51 are grouped by rank (3 through 2); 52 and 53 are the jokers.
    internal static class LandlordCards
    {
        internal static int Rank(int id) => id < 52 ? id / 4 : id - 39;

        internal sealed class Move
        {
            internal string Kind;
            internal int High;
            internal int[] Cards;
            internal ulong Counts;
            internal int Power => Kind == "火箭" ? 2 : Kind == "炸弹" ? 1 : 0;
            internal bool Beats(Move old) => old == null || Power > old.Power ||
                (Kind == old.Kind && Cards.Length == old.Cards.Length && High > old.High);
        }

        // One generator for validation, hints and bots. At most one representative
        // of each rank combination; validation runs on the actual selected suits.
        internal static List<Move> Moves(IEnumerable<int> hand)
        {
            var groups = Enumerable.Range(0, 15).Select(_ => new List<int>()).ToArray();
            foreach (int card in hand) groups[Rank(card)].Add(card);
            var moves = new List<Move>();
            var used = new int[15];

            void Add(string kind, int high)
            {
                ulong mask = 0;
                var cards = new List<int>();
                for (int r = 14; r >= 0; r--)
                {
                    mask |= (ulong)used[r] << (3 * r);
                    for (int j = 0; j < used[r]; j++) cards.Add(groups[r][j]);
                }
                moves.Add(new Move { Kind = kind, High = high, Cards = cards.ToArray(), Counts = mask });
            }

            void Attach(string kind, int high, int count, int size, int start = 0)
            {
                if (count == 0) { Add(kind, high); return; }
                for (int r = start; r < 15; r++)
                {
                    // Single wings may form a pair, but cannot come from the body.
                    if (used[r] + size > Math.Min(2, groups[r].Count)) continue;
                    used[r] += size;
                    Attach(kind, high, count - 1, size, r);
                    used[r] -= size;
                }
            }

            if (groups[13].Count + groups[14].Count == 2)
            {
                used[13] = used[14] = 1;
                Add("火箭", 14);
                used[13] = used[14] = 0;
            }
            for (int start = 0; start < 15; start++)
            {
                for (int size = 1; size <= groups[start].Count; size++)
                {
                    for (int end = start; end < 15 && groups[end].Count >= size; end++)
                    {
                        int n = end - start + 1;
                        if (n > 1 && (end >= 12 || size == 4)) break;
                        used[end] = size;
                        if (size == 1 && (n == 1 || n >= 5)) Add(n == 1 ? "单张" : "顺子", end);
                        if (size == 2 && (n == 1 || n >= 3)) Add(n == 1 ? "对子" : "连对", end);
                        if (size == 3)
                        {
                            Add(n == 1 ? "三张" : "飞机", end);
                            Attach(n == 1 ? "三带一" : "飞机带单", end, n, 1);
                            Attach(n == 1 ? "三带二" : "飞机带对", end, n, 2);
                        }
                        if (size == 4)
                        {
                            Add("炸弹", end);
                            Attach("四带二", end, 2, 1);
                            Attach("四带两对", end, 2, 2);
                        }
                    }
                    Array.Clear(used, 0, used.Length);
                }
            }
            return moves;
        }

        internal static bool WantsLandlord(List<int> hand, bool contested)
        {
            int strength = hand.Sum(c => Math.Max(0, Rank(c) - 10))
                + hand.GroupBy(Rank).Count(g => g.Count() == 4) * 6
                + (hand.Contains(52) && hand.Contains(53) ? 3 : 0);
            return strength >= (contested ? 9 : 6);
        }

        // Search decompositions of the remaining hand. The lowest rank must
        // occur in one group, so we needn't try all orders of the same groups.
        private sealed class Planner
        {
            private readonly List<ulong>[] groups = Enumerable.Range(0, 15).Select(_ => new List<ulong>()).ToArray();
            private readonly Dictionary<ulong, int> memo = new Dictionary<ulong, int>();
            private int budget = 60000;

            internal Planner(List<Move> moves)
            {
                foreach (var m in moves.OrderByDescending(x => x.Cards.Length))
                    groups[First(m.Counts)].Add(m.Counts);
            }

            private static int First(ulong mask)
            {
                int r = 0;
                while ((mask & 7) == 0) { mask >>= 3; r++; }
                return r;
            }
            private static bool Fits(ulong mask, ulong part)
            {
                while (part > 0)
                {
                    if ((part & 7) > (mask & 7)) return false;
                    mask >>= 3;
                    part >>= 3;
                }
                return true;
            }

            internal int Turns(ulong mask)
            {
                if (mask == 0) return 0;
                if (memo.TryGetValue(mask, out int n)) return n;
                n = 20;
                foreach (ulong part in groups[First(mask)])
                {
                    if (--budget < 0)
                    {
                        int estimate = 0;
                        for (ulong left = mask; left > 0; left >>= 3) if ((left & 7) != 0) estimate++;
                        return Math.Min(n, estimate);
                    }
                    if (Fits(mask, part)) n = Math.Min(n, 1 + Turns(mask - part));
                    if (n == 1) break;
                }
                return memo[mask] = n;
            }
        }

        // Only the acting hand, exposed play, roles and public counts are available.
        internal static List<Move> Choices(List<int> hand, Move previous, int seat, int landlord,
            int leader, int[] remaining, bool automatic)
        {
            var moves = Moves(hand);
            var legal = moves.Where(m => m.Beats(previous)).ToList();
            if (legal.Count == 0) return legal;
            var finish = legal.FirstOrDefault(m => m.Cards.Length == hand.Count);
            if (automatic && finish != null) return new List<Move> { finish };
            bool ally = previous != null && seat != landlord && leader != landlord;
            int next = (seat + 1) % 3;
            bool threat = Enumerable.Range(0, 3).Any(i => (i == landlord) != (seat == landlord) && remaining[i] <= 2);
            if (automatic && ally && (remaining[leader] <= 2 || previous.High >= 9 || !threat)) return new List<Move>();
            var planner = new Planner(moves);
            ulong mask = 0;
            foreach (int c in hand) mask += 1UL << (3 * Rank(c));
            var bombs = moves.Where(m => m.Power > 0).ToList();
            int Score(Move m)
            {
                if (m == finish) return -10000;
                int turns = planner.Turns(mask - m.Counts);
                int cost = 45 * turns + m.High * 2 - m.Cards.Length;
                if (m.Power > 0 && turns > 1) cost += 60;
                foreach (var b in bombs)
                    if (m != b && m.Cards.Intersect(b.Cards).Any()) cost += 70;
                if (previous == null && remaining[next] == 1 && m.Kind == "单张")
                    cost += next != landlord && seat != landlord ? -55 : 90;
                if (threat && previous != null && m.Power == 0 && !ally) cost -= m.High * 4;
                return cost;
            }
            var ordered = legal.OrderBy(Score).ToList();
            if (automatic && previous != null && !threat && ordered[0].Power > 0 &&
                planner.Turns(mask - ordered[0].Counts) > 1) ordered.Clear();
            return ordered;
        }
    }
}
