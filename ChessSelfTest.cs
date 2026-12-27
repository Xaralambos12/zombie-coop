namespace ChessGame;

// Dev check (dotnet run -- --chess-test): perft counts against published values + computer-vs-computer games.
static class ChessSelfTest
{
    static Pos FromFen(string fen)
    {
        var parts = fen.Split(' ');
        var p = new Pos { Castle = 0 };
        int rank = 7, file = 0;
        foreach (char ch in parts[0])
        {
            if (ch == '/') { rank--; file = 0; }
            else if (char.IsDigit(ch)) file += ch - '0';
            else
            {
                int t = char.ToLower(ch) switch { 'p' => 1, 'n' => 2, 'b' => 3, 'r' => 4, 'q' => 5, _ => 6 };
                p.B[rank * 8 + file++] = (sbyte)(char.IsUpper(ch) ? t : -t);
            }
        }
        p.Side = parts[1] == "w" ? 0 : 1;
        foreach (char ch in parts[2]) p.Castle |= ch switch { 'K' => 1, 'Q' => 2, 'k' => 4, 'q' => 8, _ => 0 };
        if (parts[3] != "-") p.Ep = (parts[3][1] - '1') * 8 + (parts[3][0] - 'a');
        return p;
    }

    static long Perft(Pos p, int d)
    {
        var moves = Chess.Legal(p);
        if (d == 1) return moves.Count;
        long n = 0;
        foreach (var m in moves) n += Perft(Chess.Apply(p, m), d - 1);
        return n;
    }

    public static void Run()
    {
        var cases = new (string name, string fen, int depth, long expected)[]
        {
            ("start", "rnbqkbnr/pppppppp/8/8/8/8/PPPPPPPP/RNBQKBNR w KQkq - 0 1", 4, 197281),
            ("kiwipete (castling, pins)", "r3k2r/p1ppqpb1/bn2pnp1/3PN3/1p2P3/2N2Q1p/PPPBBPPP/R3K2R w KQkq - 0 1", 3, 97862),
            ("endgame (en passant)", "8/2p5/3p4/KP5r/1R3p1k/8/4P1P1/8 w - - 0 1", 4, 43238),
            ("promotions", "rnbq1k1r/pp1Pbppp/2p5/8/2B5/8/PPP1NnPP/RNBQK2R w KQ - 1 8", 3, 62379),
            ("mirrored", "r2q1rk1/pP1p2pp/Q4n2/bbp1p3/Np6/1B3NBn/pPPP1PPP/R3K2R b KQ - 0 1", 3, 9467),
        };
        bool allOk = true;
        foreach (var c in cases)
        {
            long got = Perft(FromFen(c.fen), c.depth);
            bool ok = got == c.expected;
            allOk &= ok;
            Console.WriteLine($"perft {c.name,-28} depth {c.depth}: {got,9} (expected {c.expected}) {(ok ? "OK" : "MISMATCH")}");
        }

        // computer vs computer: games must finish legally
        var rng = new Random(1);
        for (int g = 0; g < 4; g++)
        {
            var p = Pos.Start();
            int plies = 0; string end = "move limit";
            while (plies < 300)
            {
                var legal = Chess.Legal(p);
                if (legal.Count == 0) { end = Chess.InCheck(p) ? "checkmate" : "stalemate"; break; }
                if (p.Half >= 100) { end = "50-move"; break; }
                if (Chess.InsufficientMaterial(p)) { end = "insufficient material"; break; }
                var mv = ChessBot.Choose(p, g % 2 == 0 ? 1 : 2, rng);
                if (mv == null || !legal.Contains(mv.Value)) { Console.WriteLine("bot returned an illegal move!"); allOk = false; break; }
                p = Chess.Apply(p, mv.Value); plies++;
            }
            Console.WriteLine($"bot game {g + 1}: {plies} plies, {end}");
        }
        Console.WriteLine(allOk ? "CHESS SELF-TEST PASSED" : "CHESS SELF-TEST FAILED");
    }
}
