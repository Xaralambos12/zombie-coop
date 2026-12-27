using System.Net.WebSockets;
using System.Text.Json;
using TichuGame;   // reuses TClient (per-connection send queue)

namespace ChessGame;

sealed class CSeat
{
    public string Name = "";
    public TClient? C;
    public bool Taken, Bot, Rematch;
}

// One chess table: seat 0 = White, seat 1 = Black; extra connections are spectators.
// Solo tables are private (you vs the computer); shared tables are human vs human.
sealed class ChessTable
{
    enum Ph { Waiting, Playing, Over }
    record ChatLine(string N, string M);

    readonly object _lock = new();
    readonly CSeat[] S = { new(), new() };
    readonly List<TClient> _spec = new();
    readonly bool _solo;
    readonly List<ChatLine> _chat = new();
    readonly Random _rng = new();

    Ph _ph = Ph.Waiting;
    Pos _pos = Pos.Start();
    List<Mv> _legal = new();
    readonly List<string> _san = new();
    readonly List<string> _keys = new();
    Mv? _last;
    string _result = "", _reason = "";
    int _draw = -1;          // seat that offered a draw, or -1
    int _version;            // bumps on every position change (lets a thinking bot notice it is stale)
    int _level = 3;

    public ChessTable(bool solo) { _solo = solo; }

    public object Info(int id)
    {
        lock (_lock)
            return new
            {
                id,
                players = S.Count(s => s.C != null),
                max = 2,
                spectators = _spec.Count,
                state = _ph switch { Ph.Waiting => "Waiting for an opponent", Ph.Playing => $"Move {_pos.Full}", _ => "Game over" },
                names = S.Where(s => s.C != null).Select(s => s.Name).ToList()
            };
    }

    // ---------------- networking ----------------

    public async Task HandleClientAsync(WebSocket ws, CancellationToken ct)
    {
        var c = new TClient { Ws = ws };
        var pump = c.PumpAsync();
        var buf = new byte[2048];
        try
        {
            while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                var r = await ws.ReceiveAsync(buf, ct);
                if (r.MessageType == WebSocketMessageType.Close) break;
                if (!r.EndOfMessage) continue;
                try { OnMessage(c, JsonDocument.Parse(buf.AsMemory(0, r.Count)).RootElement); }
                catch (JsonException) { }
            }
        }
        catch { }
        finally
        {
            Leave(c);
            c.Stop();
            try { await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None); } catch { }
        }
    }

    static byte[] Json(object o) => JsonSerializer.SerializeToUtf8Bytes(o);
    void Err(TClient c, string m) => c.Send(Json(new { t = "err", m }));

    void Broadcast()
    {
        for (int i = 0; i < 2; i++) S[i].C?.Send(Snapshot(i));
        foreach (var c in _spec) c.Send(Snapshot(2));
    }

    static string Clean(string? s, int max) =>
        new string((s ?? "").Where(ch => !char.IsControl(ch)).Take(max).ToArray()).Trim();

    static int Int(JsonElement m, string key, int def = -1) =>
        m.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : def;

    static string Str(JsonElement m, string key) =>
        m.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    void OnMessage(TClient c, JsonElement m)
    {
        var type = Str(m, "t");
        lock (_lock)
        {
            try
            {
                if (type == "join") Join(c, m);
                else if (c.Seat != -1) Handle(c, type, m);
                Broadcast();
            }
            catch (Exception ex) { Console.WriteLine("Chess message error: " + ex); }
        }
    }

    void Join(TClient c, JsonElement m)
    {
        if (c.Seat != -1) return;
        var name = Clean(Str(m, "name"), 12);
        if (name.Length == 0) name = "Player";

        if (_solo)
        {
            _level = Math.Clamp(Int(m, "level", 3), 1, 4);
            var pref = Str(m, "color");
            int mine = pref == "w" ? 0 : pref == "b" ? 1 : _rng.Next(2);
            Seat(mine, c, name);
            var bot = S[1 - mine];
            bot.Taken = true; bot.Bot = true; bot.C = null; bot.Name = "Computer (" + ChessBot.LevelNames[_level] + ")";
            StartGame();
            return;
        }

        int i = S[0].Taken ? (S[1].Taken ? -1 : 1) : (S[1].Taken ? 0 : _rng.Next(2));
        if (i < 0) { c.Seat = 2; _spec.Add(c); return; }       // table full: watch
        Seat(i, c, name);
        if (S[0].Taken && S[1].Taken && _ph == Ph.Waiting) StartGame();
    }

    void Seat(int i, TClient c, string name)
    {
        var s = S[i];
        s.C = c; s.Taken = true; s.Bot = false; s.Name = name; s.Rematch = false;
        c.Seat = i;
    }

    void Leave(TClient c)
    {
        lock (_lock)
        {
            if (c.Seat == -1) return;
            int seat = c.Seat; c.Seat = -1;
            if (seat == 2) { _spec.Remove(c); return; }
            var s = S[seat];
            if (s.C != c) return;
            string who = s.Name;
            s.C = null; s.Taken = false; s.Name = ""; s.Rematch = false;
            if (_ph == Ph.Playing)
            {
                _result = seat == 0 ? "0-1" : "1-0";
                _reason = $"{who} left the game";
                _ph = Ph.Over; _version++;
            }
            if (S[0].C == null && S[1].C == null) ResetGame();
            Broadcast();
        }
    }

    void ResetGame()
    {
        _ph = Ph.Waiting; _version++;
        _pos = Pos.Start(); _legal = new(); _san.Clear(); _keys.Clear(); _last = null;
        _result = ""; _reason = ""; _draw = -1;
        foreach (var s in S) { s.Taken = false; s.Bot = false; s.Name = ""; s.Rematch = false; }
        // spectators can take the free seats
        foreach (var sp in _spec.ToList())
        {
            int free = Array.FindIndex(S, x => !x.Taken);
            if (free < 0) break;
            _spec.Remove(sp);
            Seat(free, sp, "Player");
        }
    }

    // ---------------- game flow ----------------

    void StartGame()
    {
        _pos = Pos.Start(); _legal = Chess.Legal(_pos);
        _san.Clear(); _keys.Clear(); _keys.Add(_pos.Key());
        _last = null; _result = ""; _reason = ""; _draw = -1;
        foreach (var s in S) s.Rematch = false;
        _ph = Ph.Playing; _version++;
        BotMaybeMove();
    }

    void Finish(string result, string reason)
    {
        _ph = Ph.Over; _result = result; _reason = reason; _draw = -1; _version++;
        foreach (var s in S) s.Rematch = false;
    }

    void Handle(TClient c, string type, JsonElement m)
    {
        int me = c.Seat;
        switch (type)
        {
            case "sit":
                if (me == 2 && !_solo)
                {
                    int free = Array.FindIndex(S, x => !x.Taken);
                    if (free < 0) { Err(c, "Both seats are taken."); return; }
                    _spec.Remove(c);
                    Seat(free, c, "Player" + (free + 1));
                    if (S[0].Taken && S[1].Taken && _ph == Ph.Waiting) StartGame();
                }
                break;

            case "move":
                {
                    if (_ph != Ph.Playing || me > 1 || me != _pos.Side) { Err(c, "It isn't your turn."); return; }
                    int from = Int(m, "from"), to = Int(m, "to"), promo = Int(m, "promo", 0);
                    var cands = _legal.Where(x => x.From == from && x.To == to).ToList();
                    if (cands.Count == 0) { Err(c, "Illegal move."); return; }
                    var mv = cands.FirstOrDefault(x => x.Promo == promo);
                    if (mv == default) mv = cands.First(x => x.Promo == 0 || x.Promo == 5);     // default promotion: queen
                    ApplyMove(mv);
                    break;
                }

            case "resign":
                if (_ph == Ph.Playing && me <= 1) Finish(me == 0 ? "0-1" : "1-0", $"{S[me].Name} resigned");
                break;

            case "draw":
                if (_ph != Ph.Playing || me > 1) break;
                if (S[1 - me].Bot)
                {
                    int ev = ChessBot.EvalFor(_pos, 1 - me);
                    if (ev <= 30) Finish("1/2-1/2", "Draw by agreement");
                    else Err(c, "The computer declines your draw offer.");
                }
                else _draw = me;
                break;

            case "acceptDraw":
                if (_ph == Ph.Playing && _draw == 1 - me && me <= 1) Finish("1/2-1/2", "Draw by agreement");
                break;

            case "declineDraw":
                if (_ph == Ph.Playing && _draw == 1 - me) _draw = -1;
                break;

            case "rematch":
                if (_ph == Ph.Over && me <= 1)
                {
                    S[me].Rematch = true;
                    if (S[0].Taken && S[1].Taken && S.All(s => s.Bot || s.Rematch))
                    {
                        (S[0], S[1]) = (S[1], S[0]);                 // swap colours
                        for (int i = 0; i < 2; i++) if (S[i].C != null) S[i].C!.Seat = i;
                        StartGame();
                    }
                }
                break;

            case "chat":
                {
                    if (_solo) return;
                    long now = Environment.TickCount64;
                    if (now - c.LastChatMs < 500) return;
                    var text = Clean(Str(m, "m"), 120);
                    if (text.Length == 0) return;
                    c.LastChatMs = now;
                    string n = me <= 1 ? S[me].Name : "Spectator";
                    _chat.Add(new ChatLine(n, text));
                    if (_chat.Count > 40) _chat.RemoveAt(0);
                    break;
                }
        }
    }

    void ApplyMove(Mv mv)
    {
        var before = _pos;
        var after = Chess.Apply(before, mv);
        bool check = Chess.InCheck(after);
        var legalAfter = Chess.Legal(after);
        bool mate = check && legalAfter.Count == 0;
        _san.Add(Chess.San(before, mv, _legal, check, mate));
        _pos = after; _legal = legalAfter; _last = mv; _draw = -1; _version++;
        var key = after.Key(); _keys.Add(key);

        if (mate) Finish(before.Side == 0 ? "1-0" : "0-1", "Checkmate");
        else if (legalAfter.Count == 0) Finish("1/2-1/2", "Stalemate");
        else if (Chess.InsufficientMaterial(after)) Finish("1/2-1/2", "Insufficient material");
        else if (after.Half >= 100) Finish("1/2-1/2", "Fifty-move rule");
        else if (_keys.Count(k => k == key) >= 3) Finish("1/2-1/2", "Threefold repetition");
        else BotMaybeMove();
    }

    // The computer thinks off the lock; its move is applied only if the position hasn't changed meanwhile.
    void BotMaybeMove()
    {
        if (_ph != Ph.Playing || !S[_pos.Side].Bot) return;
        int version = _version, level = _level;
        var snap = _pos.Clone();
        _ = Task.Run(async () =>
        {
            Mv? mv = null;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            try { mv = ChessBot.Choose(snap, level, new Random()); }
            catch (Exception ex) { Console.WriteLine("Chess bot error: " + ex); }
            long wait = 600 - sw.ElapsedMilliseconds;
            if (wait > 0) await Task.Delay((int)wait);
            lock (_lock)
            {
                if (_version != version || _ph != Ph.Playing) return;
                if (mv == null) { var l = Chess.Legal(_pos); if (l.Count == 0) return; mv = l[0]; }
                ApplyMove(mv.Value);
                Broadcast();
            }
        });
    }

    // ---------------- per-viewer state ----------------

    byte[] Snapshot(int v)
    {
        bool myMove = _ph == Ph.Playing && v <= 1 && v == _pos.Side;
        int check = _ph != Ph.Waiting && Chess.InCheck(_pos) ? Chess.KingSq(_pos.B, _pos.Side) : -1;
        return Json(new
        {
            t = "st",
            ph = (int)_ph,
            you = v,
            solo = _solo,
            players = S.Select(s => new { name = s.Name, bot = s.Bot, on = s.Taken, rematch = s.Rematch || s.Bot }),
            board = _pos.B.Select(x => (int)x).ToArray(),
            turn = _pos.Side,
            last = _last is { } l ? new[] { l.From, l.To } : null,
            check,
            legal = myMove ? _legal.Select(x => x.From * 64 + x.To).Distinct().ToArray() : Array.Empty<int>(),
            moves = _san,
            result = _result,
            reason = _reason,
            draw = _draw,
            spectators = _spec.Count,
            chat = _solo ? null : _chat.Select(x => new { n = x.N, m = x.M })
        });
    }
}
