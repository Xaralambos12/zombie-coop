using System.Numerics;

namespace TichuGame;

// Card ids: 0..51 = suit*13 + (rank-2)  (suits 0 Jade, 1 Pagoda, 2 Star, 3 Sword; rank 2..14, 14 = Ace)
//           52 Mahjong, 53 Dog, 54 Phoenix, 55 Dragon
enum CT { Single, Pair, Triple, FullHouse, Straight, PairSeq, Bomb4, BombSF, Dog }

// Rank: Single = rank*2 (so the Phoenix can sit at x.5), Dragon = 50; Straight/PairSeq = top rank;
// Pair/Triple/FullHouse/Bomb4 = the rank of the set; BombSF = len*100 + top rank. Len = number of cards.
sealed record Combo(CT Type, int Rank, int Len);
sealed record Move(List<int> Cards, Combo Combo);

static class Rules
{
    public const int Mah = 52, Dog = 53, Phx = 54, Dra = 55;

    public static int Rank(int id) => id < 52 ? id % 13 + 2 : id == Mah ? 1 : 0;
    public static int Suit(int id) => id < 52 ? id / 13 : 4;

    public static int Points(int id)
    {
        if (id < 52) { int r = id % 13 + 2; return r == 5 ? 5 : (r == 10 || r == 13) ? 10 : 0; }
        return id == Dra ? 25 : id == Phx ? -25 : 0;
    }

    public static int SortKey(int id) => id < 52 ? Rank(id) * 10 + Suit(id) : id == Dog ? 5 : id == Mah ? 10 : id == Phx ? 150 : 160;
    public static bool IsBomb(Combo c) => c.Type is CT.Bomb4 or CT.BombSF;

    // Every way the given cards can be read as one combination (the Phoenix may stand in for several ranks).
    public static List<Combo> Analyze(IList<int> cards)
    {
        var res = new List<Combo>();
        int n = cards.Count;
        if (n == 0) return res;
        if (n == 1)
        {
            int id = cards[0];
            res.Add(id == Dog ? new Combo(CT.Dog, 0, 1)
                  : id == Dra ? new Combo(CT.Single, 50, 1)
                  : id == Phx ? new Combo(CT.Single, -1, 1)      // value resolved against the current trick
                  : new Combo(CT.Single, Rank(id) * 2, 1));
            return res;
        }
        if (cards.Contains(Dog) || cards.Contains(Dra)) return res;
        bool ph = cards.Contains(Phx);
        var basis = new List<(int r, int s)>(n);
        foreach (var id in cards) if (id != Phx) basis.Add((Rank(id), Suit(id)));
        if (!ph)
        {
            var c = EvalPlain(basis, false);
            if (c != null) res.Add(c);
            return res;
        }
        for (int v = 2; v <= 14; v++)
        {
            var l = new List<(int r, int s)>(basis) { (v, 5) };
            var c = EvalPlain(l, true);
            if (c != null) res.Add(c);
        }
        return res;
    }

    static Combo? EvalPlain(List<(int r, int s)> cs, bool sub)
    {
        cs.Sort((a, b) => a.r != b.r ? a.r.CompareTo(b.r) : a.s.CompareTo(b.s));
        int n = cs.Count, r0 = cs[0].r;
        bool same = true;
        for (int i = 1; i < n; i++) if (cs[i].r != r0) { same = false; break; }
        if (same)
        {
            if (r0 < 2) return null;
            return n switch
            {
                2 => new Combo(CT.Pair, r0, 2),
                3 => new Combo(CT.Triple, r0, 3),
                4 when !sub => new Combo(CT.Bomb4, r0, 4),   // the Phoenix can never be part of a bomb
                _ => null
            };
        }
        if (n < 4) return null;

        if (n % 2 == 0 && r0 >= 2)
        {
            bool ok = true;
            for (int i = 0; i < n; i += 2)
                if (cs[i].r != cs[i + 1].r || (i > 0 && cs[i].r != cs[i - 2].r + 1)) { ok = false; break; }
            if (ok) return new Combo(CT.PairSeq, cs[n - 1].r, n);
        }
        if (n == 5 && ((cs[0].r == cs[2].r && cs[3].r == cs[4].r) || (cs[0].r == cs[1].r && cs[2].r == cs[4].r)))
            return new Combo(CT.FullHouse, cs[2].r, 5);
        if (n >= 5)
        {
            bool run = true, flush = !sub;
            for (int i = 0; i < n; i++)
            {
                if (cs[i].r != r0 + i) { run = false; break; }
                if (cs[i].s != cs[0].s || cs[i].s >= 4) flush = false;
            }
            if (run) return flush ? new Combo(CT.BombSF, n * 100 + cs[n - 1].r, n) : new Combo(CT.Straight, cs[n - 1].r, n);
        }
        return null;
    }

    public static bool CanBeat(Combo? top, Combo c)
    {
        if (top == null) return true;                 // leading: anything valid (the Dog included)
        if (c.Type == CT.Dog) return false;
        if (IsBomb(c))
        {
            if (!IsBomb(top)) return true;
            if (c.Type == CT.BombSF && top.Type == CT.Bomb4) return true;
            if (c.Type == CT.Bomb4 && top.Type == CT.BombSF) return false;
            return c.Rank > top.Rank;
        }
        if (IsBomb(top)) return false;
        return c.Type == top.Type && c.Len == top.Len && c.Rank > top.Rank;
    }

    // The strongest reading of these cards that is legal on the given trick top (null = leading), or null.
    public static Combo? Best(IList<int> cards, Combo? top, bool bombOnly = false)
    {
        Combo? best = null;
        foreach (var c0 in Analyze(cards))
        {
            var c = c0;
            if (c.Type == CT.Single && c.Rank == -1)      // lone Phoenix: leads as 1.5, otherwise just over the current single
            {
                if (top == null) c = c with { Rank = 3 };
                else if (top.Type == CT.Single && top.Rank < 50) c = c with { Rank = top.Rank + 1 };
                else continue;
            }
            if (bombOnly && !IsBomb(c)) continue;
            if (!CanBeat(top, c)) continue;
            if (best == null || c.Rank > best.Rank) best = c;
        }
        return best;
    }

    static bool BombShape(List<int> hand, int mask, int pc)
    {
        int first = -1;
        for (int i = 0; i < hand.Count; i++)
        {
            if ((mask & (1 << i)) == 0) continue;
            int id = hand[i];
            if (id >= 52) return false;
            if (first < 0) { first = id; continue; }
            if (pc == 4 ? Rank(id) != Rank(first) : Suit(id) != Suit(first)) return false;
        }
        return true;
    }

    // Every legal play from this hand on the given trick top.
    public static List<Move> Moves(List<int> hand, Combo? top)
    {
        var res = new List<Move>();
        int n = hand.Count, special = 0;
        for (int i = 0; i < n; i++) if (hand[i] == Dog || hand[i] == Dra) special |= 1 << i;
        for (int m = 1; m < (1 << n); m++)
        {
            int pc = BitOperations.PopCount((uint)m);
            if (pc > 1 && (m & special) != 0) continue;
            if (top != null)
            {
                bool lenOk = !IsBomb(top) && pc == top.Len;
                if (!lenOk && (pc < 4 || !BombShape(hand, m, pc))) continue;
            }
            var cs = new List<int>(pc);
            for (int i = 0; i < n; i++) if ((m & (1 << i)) != 0) cs.Add(hand[i]);
            var c = Best(cs, top);
            if (c != null) res.Add(new Move(cs, c));
        }
        return res;
    }

    public static string Label(Combo c, IList<int> cards) => c.Type switch
    {
        CT.Single => cards.Count == 1 && cards[0] == Phx ? $"Phoenix = {c.Rank / 2.0:0.#}" : "",
        CT.Pair => "Pair",
        CT.Triple => "Triple",
        CT.FullHouse => "Full house",
        CT.Straight => $"Straight ({c.Len})",
        CT.PairSeq => $"Pair run ({c.Len / 2} pairs)",
        CT.Bomb4 => "BOMB! Four of a kind",
        CT.BombSF => $"BOMB! Straight flush ({c.Len})",
        _ => "Dog"
    };
}
