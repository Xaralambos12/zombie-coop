using System.Diagnostics;

namespace ChessGame;

// Squares: index = rank*8 + file (0 = a1, 63 = h8). Pieces: +white / -black; 1 P, 2 N, 3 B, 4 R, 5 Q, 6 K.
readonly record struct Mv(int From, int To, int Promo);   // Promo = 0 or piece type 2..5

sealed class Pos
{
    public sbyte[] B = new sbyte[64];
    public int Side;            // 0 white to move, 1 black
    public int Castle = 15;     // 1 white O-O, 2 white O-O-O, 4 black O-O, 8 black O-O-O
    public int Ep = -1;         // en-passant target square
    public int Half;            // halfmove clock (50-move rule)
    public int Full = 1;

    public Pos Clone() { var p = (Pos)MemberwiseClone(); p.B = (sbyte[])B.Clone(); return p; }

    public static Pos Start()
    {
        var p = new Pos();
        int[] back = { 4, 2, 3, 5, 6, 3, 2, 4 };
        for (int f = 0; f < 8; f++)
        {
            p.B[f] = (sbyte)back[f]; p.B[8 + f] = 1;
            p.B[48 + f] = -1; p.B[56 + f] = (sbyte)-back[f];
        }
        return p;
    }

    // Identity of a position for repetition detection
    public string Key()
    {
        var c = new char[67];
        for (int i = 0; i < 64; i++) c[i] = (char)(B[i] + 8);
        c[64] = (char)('a' + Side); c[65] = (char)('a' + Castle); c[66] = (char)('a' + (Ep < 0 ? 0 : (Ep & 7) + 1));
        return new string(c);
    }
}

static class Chess
{
    static readonly int[,] KN = { { 1, 2 }, { 2, 1 }, { 2, -1 }, { 1, -2 }, { -1, -2 }, { -2, -1 }, { -2, 1 }, { -1, 2 } };
    static readonly int[,] KG = { { 1, 0 }, { 1, 1 }, { 0, 1 }, { -1, 1 }, { -1, 0 }, { -1, -1 }, { 0, -1 }, { 1, -1 } };
    static readonly int[,] DIAG = { { 1, 1 }, { -1, 1 }, { -1, -1 }, { 1, -1 } };
    static readonly int[,] ORTH = { { 1, 0 }, { 0, 1 }, { -1, 0 }, { 0, -1 } };

    // squares whose moves/captures remove castling rights
    static readonly int[] CastleMask = BuildMask();
    static int[] BuildMask()
    {
        var m = new int[64]; Array.Fill(m, 15);
        m[0] = 15 & ~2; m[7] = 15 & ~1; m[4] = 15 & ~3;
        m[56] = 15 & ~8; m[63] = 15 & ~4; m[60] = 15 & ~12;
        return m;
    }

    public static int KingSq(sbyte[] b, int side)
    {
        sbyte k = (sbyte)(side == 0 ? 6 : -6);
        for (int i = 0; i < 64; i++) if (b[i] == k) return i;
        return -1;
    }

    public static bool Attacked(sbyte[] b, int sq, int by)
    {
        int f = sq & 7, r = sq >> 3, sgn = by == 0 ? 1 : -1;
        int pr = r - sgn;                                   // a pawn of side `by` attacking sq stands one rank behind it
        if (pr >= 0 && pr < 8)
        {
            if (f > 0 && b[pr * 8 + f - 1] == sgn) return true;
            if (f < 7 && b[pr * 8 + f + 1] == sgn) return true;
        }
        for (int i = 0; i < 8; i++)
        {
            int nf = f + KN[i, 0], nr = r + KN[i, 1];
            if (nf >= 0 && nf < 8 && nr >= 0 && nr < 8 && b[nr * 8 + nf] == sgn * 2) return true;
            nf = f + KG[i, 0]; nr = r + KG[i, 1];
            if (nf >= 0 && nf < 8 && nr >= 0 && nr < 8 && b[nr * 8 + nf] == sgn * 6) return true;
        }
        for (int d = 0; d < 4; d++)
        {
            int nf = f + DIAG[d, 0], nr = r + DIAG[d, 1];
            while (nf >= 0 && nf < 8 && nr >= 0 && nr < 8)
            {
                int pc = b[nr * 8 + nf];
                if (pc != 0) { if (pc == sgn * 3 || pc == sgn * 5) return true; break; }
                nf += DIAG[d, 0]; nr += DIAG[d, 1];
            }
            nf = f + ORTH[d, 0]; nr = r + ORTH[d, 1];
            while (nf >= 0 && nf < 8 && nr >= 0 && nr < 8)
            {
                int pc = b[nr * 8 + nf];
                if (pc != 0) { if (pc == sgn * 4 || pc == sgn * 5) return true; break; }
                nf += ORTH[d, 0]; nr += ORTH[d, 1];
            }
        }
        return false;
    }

    public static bool InCheck(Pos p) => Attacked(p.B, KingSq(p.B, p.Side), 1 - p.Side);

    static void AddPawn(List<Mv> res, int from, int to, bool promo)
    {
        if (promo) { res.Add(new Mv(from, to, 5)); res.Add(new Mv(from, to, 4)); res.Add(new Mv(from, to, 3)); res.Add(new Mv(from, to, 2)); }
        else res.Add(new Mv(from, to, 0));
    }

    // Pseudo-legal moves (may leave own king in check). capsOnly = captures and promotions, for quiescence search.
    public static void GenPseudo(Pos p, List<Mv> res, bool capsOnly)
    {
        var b = p.B;
        int side = p.Side, sgn = side == 0 ? 1 : -1;
        for (int sq = 0; sq < 64; sq++)
        {
            int pc = b[sq];
            if (pc == 0 || Math.Sign(pc) != sgn) continue;
            int t = Math.Abs(pc), f = sq & 7, r = sq >> 3;
            switch (t)
            {
                case 1:
                    {
                        int nr = r + sgn, startR = side == 0 ? 1 : 6, promoR = side == 0 ? 7 : 0;
                        if (nr < 0 || nr > 7) break;
                        int to = nr * 8 + f;
                        if (b[to] == 0)
                        {
                            if (nr == promoR) AddPawn(res, sq, to, true);
                            else if (!capsOnly)
                            {
                                res.Add(new Mv(sq, to, 0));
                                if (r == startR && b[to + sgn * 8] == 0) res.Add(new Mv(sq, to + sgn * 8, 0));
                            }
                        }
                        for (int df = -1; df <= 1; df += 2)
                        {
                            int nf = f + df;
                            if (nf < 0 || nf > 7) continue;
                            int ts = nr * 8 + nf, target = b[ts];
                            if ((target != 0 && Math.Sign(target) != sgn) || (target == 0 && ts == p.Ep))
                                AddPawn(res, sq, ts, nr == promoR);
                        }
                        break;
                    }
                case 2:
                case 6:
                    {
                        var d = t == 2 ? KN : KG;
                        for (int i = 0; i < 8; i++)
                        {
                            int nf = f + d[i, 0], nr = r + d[i, 1];
                            if (nf < 0 || nf > 7 || nr < 0 || nr > 7) continue;
                            int ts = nr * 8 + nf, target = b[ts];
                            if (target == 0 ? !capsOnly : Math.Sign(target) != sgn) res.Add(new Mv(sq, ts, 0));
                        }
                        if (t == 6 && !capsOnly) GenCastle(p, res, sq, side, sgn);
                        break;
                    }
                default:
                    for (int pass = 0; pass < 2; pass++)
                    {
                        if (pass == 0 ? t == 4 : t == 3) continue;     // pass 0 = diagonals (bishop/queen), pass 1 = straights (rook/queen)
                        var d = pass == 0 ? DIAG : ORTH;
                        for (int i = 0; i < 4; i++)
                        {
                            int nf = f + d[i, 0], nr = r + d[i, 1];
                            while (nf >= 0 && nf < 8 && nr >= 0 && nr < 8)
                            {
                                int ts = nr * 8 + nf, target = b[ts];
                                if (target == 0) { if (!capsOnly) res.Add(new Mv(sq, ts, 0)); }
                                else { if (Math.Sign(target) != sgn) res.Add(new Mv(sq, ts, 0)); break; }
                                nf += d[i, 0]; nr += d[i, 1];
                            }
                        }
                    }
                    break;
            }
        }
    }

    static void GenCastle(Pos p, List<Mv> res, int sq, int side, int sgn)
    {
        var b = p.B;
        int home = side == 0 ? 4 : 60;
        if (sq != home || Attacked(b, home, 1 - side)) return;
        int kBit = side == 0 ? 1 : 4, qBit = side == 0 ? 2 : 8;
        if ((p.Castle & kBit) != 0 && b[home + 1] == 0 && b[home + 2] == 0 && b[home + 3] == sgn * 4
            && !Attacked(b, home + 1, 1 - side) && !Attacked(b, home + 2, 1 - side))
            res.Add(new Mv(sq, home + 2, 0));
        if ((p.Castle & qBit) != 0 && b[home - 1] == 0 && b[home - 2] == 0 && b[home - 3] == 0 && b[home - 4] == sgn * 4
            && !Attacked(b, home - 1, 1 - side) && !Attacked(b, home - 2, 1 - side))
            res.Add(new Mv(sq, home - 2, 0));
    }

    public static Pos Apply(Pos p, Mv m)
    {
        var n = p.Clone();
        int pc = n.B[m.From], t = Math.Abs(pc), cap = n.B[m.To], sgn = Math.Sign(pc);
        n.Ep = -1;
        if (t == 1 && cap == 0 && m.To == p.Ep && (m.From & 7) != (m.To & 7)) n.B[m.To - sgn * 8] = 0;   // en passant
        if (t == 6 && Math.Abs(m.To - m.From) == 2)                                                        // castling: move the rook too
        {
            if (m.To > m.From) { n.B[m.From + 1] = n.B[m.From + 3]; n.B[m.From + 3] = 0; }
            else { n.B[m.From - 1] = n.B[m.From - 4]; n.B[m.From - 4] = 0; }
        }
        n.B[m.To] = m.Promo != 0 ? (sbyte)(sgn * m.Promo) : (sbyte)pc;
        n.B[m.From] = 0;
        if (t == 1 && Math.Abs(m.To - m.From) == 16) n.Ep = (m.From + m.To) / 2;
        n.Castle = p.Castle & CastleMask[m.From] & CastleMask[m.To];
        n.Half = (t == 1 || cap != 0) ? 0 : p.Half + 1;
        if (p.Side == 1) n.Full++;
        n.Side = 1 - p.Side;
        return n;
    }

    public static List<Mv> Legal(Pos p)
    {
        var ps = new List<Mv>(48);
        GenPseudo(p, ps, false);
        var res = new List<Mv>(ps.Count);
        int side = p.Side;
        foreach (var m in ps)
        {
            var n = Apply(p, m);
            if (!Attacked(n.B, KingSq(n.B, side), 1 - side)) res.Add(m);
        }
        return res;
    }

    public static bool InsufficientMaterial(Pos p)
    {
        int minors = 0, bishopColor = -1; bool mixedBishops = false, onlyBishops = true;
        for (int i = 0; i < 64; i++)
        {
            int t = Math.Abs(p.B[i]);
            if (t == 0 || t == 6) continue;
            if (t == 1 || t == 4 || t == 5) return false;
            minors++;
            if (t == 3) { int col = ((i >> 3) + (i & 7)) & 1; if (bishopColor >= 0 && bishopColor != col) mixedBishops = true; bishopColor = col; }
            else onlyBishops = false;
        }
        if (minors <= 1) return true;
        return onlyBishops && !mixedBishops;    // only same-coloured bishops
    }

    static string Sq(int s) => $"{(char)('a' + (s & 7))}{(char)('1' + (s >> 3))}";

    // Standard algebraic notation for move m, played from position b (legal = all legal moves in b)
    public static string San(Pos b, Mv m, List<Mv> legal, bool check, bool mate)
    {
        int pc = b.B[m.From], t = Math.Abs(pc);
        bool cap = b.B[m.To] != 0 || (t == 1 && (m.From & 7) != (m.To & 7));
        string s;
        if (t == 6 && Math.Abs(m.To - m.From) == 2) s = m.To > m.From ? "O-O" : "O-O-O";
        else
        {
            string dest = Sq(m.To);
            if (t == 1)
            {
                s = cap ? $"{(char)('a' + (m.From & 7))}x{dest}" : dest;
                if (m.Promo != 0) s += "=" + "?PNBRQK"[m.Promo];
            }
            else
            {
                s = "?PNBRQK"[t].ToString();
                var others = legal.Where(o => o.To == m.To && o.From != m.From && Math.Abs(b.B[o.From]) == t).ToList();
                if (others.Count > 0)
                {
                    bool sameFile = others.Any(o => (o.From & 7) == (m.From & 7));
                    bool sameRank = others.Any(o => (o.From >> 3) == (m.From >> 3));
                    if (!sameFile) s += (char)('a' + (m.From & 7));
                    else if (!sameRank) s += (char)('1' + (m.From >> 3));
                    else s += Sq(m.From);
                }
                if (cap) s += "x";
                s += dest;
            }
        }
        return s + (mate ? "#" : check ? "+" : "");
    }
}

// Computer opponent: iterative-deepening alpha-beta with quiescence search and a simple evaluation.
static class ChessBot
{
    const int Inf = 1_000_000, MateScore = 100_000;
    static readonly int[] Val = { 0, 100, 320, 330, 500, 900, 0 };

    public static readonly string[] LevelNames = { "", "Beginner", "Casual", "Strong", "Expert" };

    // Score from the point of view of the side to move
    public static int Eval(Pos p)
    {
        int s = 0;
        for (int sq = 0; sq < 64; sq++)
        {
            int pc = p.B[sq];
            if (pc == 0) continue;
            int t = Math.Abs(pc), sgn = Math.Sign(pc), f = sq & 7, r = sq >> 3;
            int rr = sgn > 0 ? r : 7 - r;                       // rank counted from the owner's side
            int dc = Math.Abs(2 * f - 7) + Math.Abs(2 * r - 7);  // distance from the centre (0..14)
            int v = Val[t];
            switch (t)
            {
                case 1: v += rr * 7 + ((f == 3 || f == 4) ? rr * 3 : 0); break;
                case 2: v += (14 - dc) * 3; break;
                case 3: v += (14 - dc) * 2; break;
                case 4: if (rr == 6) v += 15; break;
                case 6: v += rr == 0 ? 12 : -rr * 6; break;
            }
            s += sgn * v;
        }
        return p.Side == 0 ? s : -s;
    }

    // Evaluation from `side`'s point of view
    public static int EvalFor(Pos p, int side) => p.Side == side ? Eval(p) : -Eval(p);

    sealed class Searcher
    {
        public readonly Stopwatch Sw = Stopwatch.StartNew();
        public long LimitMs;
        public bool Abort;
        int _nodes;

        static int Score(Pos p, Mv m)
        {
            int s = 0, victim = Math.Abs(p.B[m.To]);
            if (victim != 0) s += 10 * Val[victim] - Val[Math.Abs(p.B[m.From])] / 10;
            else if (Math.Abs(p.B[m.From]) == 1 && (m.From & 7) != (m.To & 7)) s += 900;   // en passant
            if (m.Promo != 0) s += Val[m.Promo];
            return s;
        }

        public static Mv[] Order(Pos p, List<Mv> moves)
        {
            var arr = moves.ToArray();
            var keys = new int[arr.Length];
            for (int i = 0; i < arr.Length; i++) keys[i] = -Score(p, arr[i]);
            Array.Sort(keys, arr);
            return arr;
        }

        public int Nega(Pos p, int d, int a, int b, int ply)
        {
            if (Abort) return 0;
            if ((++_nodes & 1023) == 0 && Sw.ElapsedMilliseconds > LimitMs) { Abort = true; return 0; }
            if (p.Half >= 100) return 0;
            if (d <= 0) return Quiesce(p, a, b, 0);
            var moves = Chess.Legal(p);
            if (moves.Count == 0) return Chess.InCheck(p) ? -MateScore + ply : 0;
            foreach (var m in Order(p, moves))
            {
                int sc = -Nega(Chess.Apply(p, m), d - 1, -b, -a, ply + 1);
                if (Abort) return 0;
                if (sc >= b) return b;
                if (sc > a) a = sc;
            }
            return a;
        }

        int Quiesce(Pos p, int a, int b, int qd)
        {
            int stand = Eval(p);
            if (stand >= b) return b;
            if (stand > a) a = stand;
            if (qd >= 6) return a;
            var ps = new List<Mv>(16);
            Chess.GenPseudo(p, ps, true);
            int side = p.Side;
            foreach (var m in Order(p, ps))
            {
                var n = Chess.Apply(p, m);
                if (Chess.Attacked(n.B, Chess.KingSq(n.B, side), 1 - side)) continue;
                int sc = -Quiesce(n, -b, -a, qd + 1);
                if (Abort) return 0;
                if (sc >= b) return b;
                if (sc > a) a = sc;
            }
            return a;
        }
    }

    // level 1..4 -> (search depth, evaluation noise in centipawns, time limit)
    static (int depth, int noise, long ms) Params(int level) => level switch
    {
        1 => (1, 140, 300),
        2 => (2, 30, 800),
        3 => (3, 0, 2000),
        _ => (5, 0, 3500)
    };

    public static Mv? Choose(Pos p, int level, Random rng)
    {
        var legal = Chess.Legal(p);
        if (legal.Count == 0) return null;
        if (legal.Count == 1) return legal[0];
        var (depth, noise, ms) = Params(level);
        var sr = new Searcher { LimitMs = ms };
        var root = Searcher.Order(p, legal);
        Mv best = root[0];

        for (int d = 1; d <= depth; d++)
        {
            var scores = new int[root.Length];
            int alpha = -Inf;
            for (int i = 0; i < root.Length; i++)
            {
                var n = Chess.Apply(p, root[i]);
                int sc = noise > 0 ? -sr.Nega(n, d - 1, -Inf, Inf, 1) : -sr.Nega(n, d - 1, -Inf, -alpha, 1);
                if (sr.Abort) break;
                scores[i] = sc;
                if (sc > alpha) alpha = sc;
            }
            if (sr.Abort) break;                       // keep the previous depth's choice
            int bestIdx = 0, bestVal = int.MinValue;
            for (int i = 0; i < root.Length; i++)
            {
                int v = scores[i] + (noise > 0 && d == depth ? rng.Next(noise + 1) : 0);
                if (v > bestVal) { bestVal = v; bestIdx = i; }
            }
            best = root[bestIdx];
            // search the best move first at the next depth
            var order = Enumerable.Range(0, root.Length).OrderByDescending(i => scores[i]).ToArray();
            root = order.Select(i => root[i]).ToArray();
            if (bestVal >= MateScore - 100) break;      // forced mate found
        }
        return best;
    }
}
