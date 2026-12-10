using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace TichuGame;

sealed class TClient
{
    public WebSocket Ws = null!;
    public int Seat = -1;
    public long LastChatMs;
    readonly Channel<byte[]> _q = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true });

    public void Send(byte[] b) => _q.Writer.TryWrite(b);
    public void Stop() => _q.Writer.TryComplete();

    public async Task PumpAsync()
    {
        try
        {
            await foreach (var m in _q.Reader.ReadAllAsync())
            {
                if (Ws.State != WebSocketState.Open) break;
                await Ws.SendAsync(m, WebSocketMessageType.Text, true, CancellationToken.None);
            }
        }
        catch { }
    }
}

sealed class TSeat
{
    public string Name = "";
    public TClient? C;
    public bool Taken, Bot;
    public List<int> Hand = new(), Won = new(), Pending = new();
    public int Call;                 // 0 none, 1 Tichu, 2 Grand Tichu
    public bool GrandDone, Played, Ready;
    public int[]? Give;              // cards passed to [seat+1, partner, seat+3]
    public int Out;                  // 0 = still in, else finishing position
}

// One Tichu table: 4 seats (partners sit opposite: seats 0+2 vs 1+3), humans and/or bots.
sealed class TichuTable
{
    const int Target = 1000;
    enum Ph { Lobby, Grand, Pass, Play, RoundEnd }
    record LogEntry(int S, string N, string M, bool Chat);

    static readonly string[] BotNames = { "Lotus", "Panda", "Crane", "Jade", "Koi", "Tiger", "Bamboo", "Lantern" };

    readonly object _lock = new();
    readonly TSeat[] S = Enumerable.Range(0, 4).Select(_ => new TSeat()).ToArray();
    readonly bool _solo;
    readonly bool _fast;                       // simulation: bots act instantly
    readonly Random _rng = new();
    readonly List<LogEntry> _log = new();

    Ph _ph = Ph.Lobby;
    readonly int[] _score = new int[2];
    int _round;
    bool _final;
    object? _summary;
    long _readyDeadline;

    // play state
    int _turn, _lastPlayer, _outCount, _wish, _dragonWinner = -1;
    Combo? _top;
    readonly List<(int seat, List<int> cards, Combo combo)> _trick = new();
    readonly bool[] _passed = new bool[4];
    List<int>? _dragonPile;
    long _actAt, _resolveAt;

    public TichuTable(bool solo, bool fast = false) { _solo = solo; _fast = fast; }

    // ---------------- lobby listing ----------------

    public object Info(int id)
    {
        lock (_lock)
            return new
            {
                id,
                players = S.Count(s => s.C != null),
                max = 4,
                state = _ph == Ph.Lobby ? "Waiting for players" : $"Round {_round} - {_score[0]} : {_score[1]}",
                names = S.Where(s => s.C != null).Select(s => s.Name).ToList()
            };
    }

    // ---------------- networking ----------------

    public async Task HandleClientAsync(WebSocket ws, CancellationToken ct)
    {
        var c = new TClient { Ws = ws };
        var pump = c.PumpAsync();
        var buf = new byte[4096];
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

    public async Task RunAsync(CancellationToken ct)
    {
        var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(150));
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
                lock (_lock)
                {
                    try { if (Tick()) Broadcast(); }
                    catch (Exception ex) { Console.WriteLine("Tichu tick error: " + ex); }
                }
        }
        catch (OperationCanceledException) { }
    }

    static byte[] Json(object o) => JsonSerializer.SerializeToUtf8Bytes(o);
    void Err(TClient c, string m) => c.Send(Json(new { t = "err", m }));

    void Broadcast()
    {
        for (int i = 0; i < 4; i++)
            S[i].C?.Send(Snapshot(i));
    }

    void Log(string text, int seat = -1) { _log.Add(new LogEntry(seat, seat >= 0 ? S[seat].Name : "", text, false)); if (_log.Count > 60) _log.RemoveAt(0); }

    static string Clean(string? s, int max)
    {
        s ??= "";
        return new string(s.Where(ch => !char.IsControl(ch)).Take(max).ToArray()).Trim();
    }

    static List<int>? ReadInts(JsonElement m, string key)
    {
        if (!m.TryGetProperty(key, out var a) || a.ValueKind != JsonValueKind.Array) return null;
        var l = new List<int>();
        foreach (var e in a.EnumerateArray())
        {
            if (e.ValueKind != JsonValueKind.Number || !e.TryGetInt32(out var v) || l.Count >= 14) return null;
            l.Add(v);
        }
        return l;
    }

    static int Int(JsonElement m, string key, int def = -1) =>
        m.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : def;

    void OnMessage(TClient c, JsonElement m)
    {
        var type = m.TryGetProperty("t", out var tp) ? tp.GetString() : null;
        lock (_lock)
        {
            try
            {
                if (type == "join") Join(c, m);
                else if (c.Seat >= 0) Handle(c, type, m);
                Progress();
                Broadcast();
            }
            catch (Exception ex) { Console.WriteLine("Tichu message error: " + ex); }
        }
    }

    void Join(TClient c, JsonElement m)
    {
        if (c.Seat >= 0) return;
        int i = Array.FindIndex(S, s => !s.Taken);
        if (i < 0) i = Array.FindIndex(S, s => s.Bot && s.C == null);     // take over a bot's seat (and hand)
        if (i < 0) { c.Send(Json(new { t = "full" })); return; }
        var name = Clean(m.TryGetProperty("name", out var n) ? n.GetString() : "", 12);
        if (name.Length == 0) name = "Player" + (i + 1);
        var s = S[i];
        bool takeover = s.Bot;
        s.C = c; s.Taken = true; s.Bot = false; s.Name = name; s.Ready = false;
        c.Seat = i;
        Log(takeover ? $"{name} takes over a bot's seat." : $"{name} sat down.");
        if (_solo && _ph == Ph.Lobby) StartGame();
    }

    void Leave(TClient c)
    {
        lock (_lock)
        {
            if (c.Seat < 0) return;
            var s = S[c.Seat];
            if (s.C != c) return;
            s.C = null;
            if (_ph == Ph.Lobby) { s.Taken = false; s.Name = ""; Log("A player left."); }
            else { s.Bot = true; Log($"{s.Name} left - a bot takes over.", -1); }
            if (S.All(x => x.C == null)) ResetTable();
            else Broadcast();
        }
    }

    void ResetTable()
    {
        _ph = Ph.Lobby; _round = 0; _final = false; _summary = null;
        _score[0] = _score[1] = 0;
        _top = null; _trick.Clear(); _dragonWinner = -1; _resolveAt = 0; _wish = 0;
        foreach (var s in S) { s.Taken = false; s.Bot = false; s.Name = ""; s.C = null; s.Hand.Clear(); s.Won.Clear(); s.Call = 0; }
        _log.Clear();
    }

    // ---------------- client messages ----------------

    void Handle(TClient c, string? type, JsonElement m)
    {
        int me = c.Seat;
        var s = S[me];
        switch (type)
        {
            case "sit":
                {
                    int to = Int(m, "seat");
                    if (_ph != Ph.Lobby || to < 0 || to > 3 || S[to].Taken) return;
                    var old = S[me];
                    S[to].C = c; S[to].Taken = true; S[to].Name = old.Name; S[to].Bot = false;
                    old.C = null; old.Taken = false; old.Name = "";
                    c.Seat = to;
                    break;
                }
            case "start":
                if (_ph == Ph.Lobby) StartGame();
                break;

            case "grand":
                if (_ph == Ph.Grand && !s.GrandDone)
                {
                    bool yes = m.TryGetProperty("v", out var v) && v.ValueKind == JsonValueKind.True;
                    s.GrandDone = true;
                    if (yes) { s.Call = 2; Log($"{s.Name} calls GRAND TICHU!", me); }
                }
                break;

            case "tichu":
                if (s.Call == 0 && (_ph == Ph.Pass || (_ph == Ph.Play && !s.Played)))
                {
                    s.Call = 1;
                    Log($"{s.Name} calls Tichu!", me);
                }
                else Err(c, "You can only call Tichu before playing your first card.");
                break;

            case "pass3":
                {
                    if (_ph != Ph.Pass || s.Give != null) return;
                    var cs = ReadInts(m, "cards");
                    if (cs == null || cs.Count != 3 || cs.Distinct().Count() != 3 || cs.Any(x => !s.Hand.Contains(x))) { Err(c, "Pick three different cards."); return; }
                    s.Give = cs.ToArray();
                    break;
                }

            case "play": DoPlay(c, m); break;

            case "pass":
                if (!CanAct(me)) { Err(c, "It isn't your turn."); return; }
                if (_top == null) { Err(c, "You have the lead - you must play."); return; }
                if (_wish > 0 && CanFulfill(me)) { Err(c, $"You must play a {RankName(_wish)} (the Mahjong wish)."); return; }
                ApplyPass(me);
                break;

            case "dragon":
                {
                    int to = Int(m, "to");
                    if (_dragonWinner != me || (to != (me + 1) % 4 && to != (me + 3) % 4)) return;
                    GiveDragon(to);
                    break;
                }

            case "chat":
                {
                    long now = Environment.TickCount64;
                    if (now - c.LastChatMs < 500) return;
                    var text = Clean(m.TryGetProperty("m", out var tx) ? tx.GetString() : "", 120);
                    if (text.Length == 0) return;
                    c.LastChatMs = now;
                    _log.Add(new LogEntry(me, s.Name, text, true));
                    if (_log.Count > 60) _log.RemoveAt(0);
                    break;
                }

            case "ready":
                if (_ph == Ph.RoundEnd) s.Ready = true;
                break;

            case "again":
                if (_ph == Ph.RoundEnd && _final)
                {
                    _score[0] = _score[1] = 0; _round = 0; _final = false;
                    StartRound();
                }
                break;
        }
    }

    bool CanAct(int me) => _ph == Ph.Play && _dragonWinner < 0 && _resolveAt == 0 && _turn == me;

    static string RankName(int r) => r switch { 11 => "Jack", 12 => "Queen", 13 => "King", 14 => "Ace", _ => r.ToString() };

    // ---------------- round flow ----------------

    void StartGame()
    {
        for (int i = 0; i < 4; i++)
            if (!S[i].Taken) { S[i].Taken = true; S[i].Bot = true; S[i].Name = BotNames[(i + _rng.Next(BotNames.Length)) % BotNames.Length] + " (bot)"; }
        // make sure bot names are distinct
        var seen = new HashSet<string>();
        foreach (var s in S) { var nm = s.Name; int k = 2; while (!seen.Add(nm)) nm = s.Name + k++; s.Name = nm; }
        _score[0] = _score[1] = 0; _round = 0; _final = false;
        StartRound();
    }

    void StartRound()
    {
        _round++;
        _ph = Ph.Grand; _summary = null;
        var deck = Enumerable.Range(0, 56).OrderBy(_ => _rng.Next()).ToList();
        for (int i = 0; i < 4; i++)
        {
            var s = S[i];
            s.Hand = deck.Skip(i * 8).Take(8).OrderBy(Rules.SortKey).ToList();
            s.Pending = deck.Skip(32 + i * 6).Take(6).ToList();
            s.Won = new(); s.Call = 0; s.GrandDone = false; s.Played = false; s.Give = null; s.Out = 0; s.Ready = false;
        }
        _outCount = 0; _wish = 0; _top = null; _trick.Clear(); Array.Clear(_passed); _dragonWinner = -1; _resolveAt = 0; _actAt = 0;
        Log($"--- Round {_round} ---");
    }

    // Advance phases whenever everyone has decided (bots decide instantly).
    bool Progress()
    {
        bool changed = false;
        if (_ph == Ph.Grand)
        {
            for (int i = 0; i < 4; i++)
                if (S[i].Bot && !S[i].GrandDone)
                {
                    S[i].GrandDone = true; changed = true;
                    if (BotStrength(S[i].Hand) >= 5 && _rng.NextDouble() < 0.8) { S[i].Call = 2; Log($"{S[i].Name} calls GRAND TICHU!", i); }
                }
            if (S.All(s => s.GrandDone))
            {
                foreach (var s in S) { s.Hand.AddRange(s.Pending); s.Pending.Clear(); s.Hand = s.Hand.OrderBy(Rules.SortKey).ToList(); }
                _ph = Ph.Pass; changed = true;
                for (int i = 0; i < 4; i++)
                    if (S[i].Bot && S[i].Call == 0 && BotStrength(S[i].Hand) >= 6 && _rng.NextDouble() < 0.7) { S[i].Call = 1; Log($"{S[i].Name} calls Tichu!", i); }
            }
        }
        if (_ph == Ph.Pass)
        {
            for (int i = 0; i < 4; i++)
                if (S[i].Bot && S[i].Give == null) { S[i].Give = BotPass(S[i].Hand); changed = true; }
            if (S.All(s => s.Give != null)) { Exchange(); changed = true; }
        }
        return changed;
    }

    void Exchange()
    {
        for (int i = 0; i < 4; i++) foreach (var x in S[i].Give!) S[i].Hand.Remove(x);
        for (int i = 0; i < 4; i++)
            for (int k = 0; k < 3; k++) S[(i + 1 + k) % 4].Hand.Add(S[i].Give![k]);
        foreach (var s in S) { s.Hand = s.Hand.OrderBy(Rules.SortKey).ToList(); s.Give = null; }
        _ph = Ph.Play;
        _turn = Array.FindIndex(S, s => s.Hand.Contains(Rules.Mah));
        _lastPlayer = _turn;
        _actAt = 0;
        Log($"Cards passed. {S[_turn].Name} has the Mahjong and leads.", _turn);
    }

    int NextActive(int from)
    {
        for (int i = 1; i <= 4; i++)
        {
            int t = (from + i) % 4;
            if (S[t].Hand.Count > 0) return t;
        }
        return from;
    }

    bool CanFulfill(int seat) =>
        _wish > 0 && Rules.Moves(S[seat].Hand, _top).Any(mv => mv.Cards.Any(x => x < 52 && Rules.Rank(x) == _wish));

    void DoPlay(TClient c, JsonElement m)
    {
        int me = c.Seat;
        var s = S[me];
        if (_ph != Ph.Play || _dragonWinner >= 0 || _resolveAt > 0) { Err(c, "You can't play right now."); return; }
        var cards = ReadInts(m, "cards");
        if (cards == null || cards.Count == 0 || cards.Distinct().Count() != cards.Count || cards.Any(x => !s.Hand.Contains(x)))
        { Err(c, "Invalid selection."); return; }

        Combo? combo;
        if (_turn == me)
        {
            combo = Rules.Best(cards, _top);
            if (combo == null) { Err(c, _top == null ? "That isn't a valid combination." : "That doesn't beat the current play."); return; }
            if (_wish > 0 && !cards.Any(x => x < 52 && Rules.Rank(x) == _wish) && CanFulfill(me))
            { Err(c, $"You must play a {RankName(_wish)} (the Mahjong wish)."); return; }
        }
        else
        {
            if (_top == null || me == _lastPlayer) { Err(c, "It isn't your turn."); return; }
            combo = Rules.Best(cards, _top, bombOnly: true);
            if (combo == null) { Err(c, "Only a bomb can be played out of turn."); return; }
        }
        ApplyPlay(me, cards, combo, Int(m, "wish", 0));
    }

    void ApplyPlay(int me, List<int> cards, Combo combo, int wish)
    {
        var s = S[me];
        foreach (var x in cards) s.Hand.Remove(x);
        s.Played = true;
        _actAt = 0;

        if (cards.Contains(Rules.Mah))
        {
            _wish = wish >= 2 && wish <= 14 ? wish : 0;
            if (_wish > 0) Log($"{s.Name} wishes for a {RankName(_wish)}.", me);
        }
        else if (_wish > 0 && cards.Any(x => x < 52 && Rules.Rank(x) == _wish))
        {
            _wish = 0;
            Log("The wish was fulfilled.");
        }

        if (combo.Type == CT.Dog)
        {
            Log($"{s.Name} plays the Dog.", me);
            _trick.Clear(); _top = null; Array.Clear(_passed);
            if (CheckOut(me)) return;
            int to = (me + 2) % 4;
            if (S[to].Hand.Count == 0) to = NextActive(me);
            _turn = to; _lastPlayer = to;
            return;
        }

        _trick.Add((me, cards, combo));
        _top = combo; _lastPlayer = me;
        Array.Clear(_passed);
        if (Rules.IsBomb(combo)) Log($"{s.Name} plays a BOMB!", me);
        if (CheckOut(me)) return;
        _turn = NextActive(me);
    }

    void ApplyPass(int me)
    {
        _actAt = 0;
        _passed[me] = true;
        if (Enumerable.Range(0, 4).All(i => i == _lastPlayer || S[i].Hand.Count == 0 || _passed[i]))
        {
            _resolveAt = Environment.TickCount64 + (_fast ? 0 : 1200);   // let everyone see the finished trick
            return;
        }
        _turn = NextActive(_turn);
    }

    // returns true if the round just ended
    bool CheckOut(int me)
    {
        var s = S[me];
        if (s.Hand.Count > 0) return false;
        s.Out = ++_outCount;
        Log($"{s.Name} is out ({Ordinal(s.Out)})!", me);
        bool oneTwo = _outCount == 2 && Array.FindIndex(S, x => x.Out == 1) % 2 == Array.FindIndex(S, x => x.Out == 2) % 2;
        if (_outCount >= 3 || oneTwo) { EndRound(); return true; }
        return false;
    }

    static string Ordinal(int n) => n switch { 1 => "1st", 2 => "2nd", 3 => "3rd", _ => n + "th" };

    void ResolveTrick()
    {
        _resolveAt = 0;
        int w = _lastPlayer;
        var pile = _trick.SelectMany(p => p.cards).ToList();
        bool dragon = _top is { Type: CT.Single, Rank: 50 };
        _trick.Clear(); _top = null; Array.Clear(_passed);
        if (dragon)
        {
            _dragonWinner = w; _dragonPile = pile;
            Log($"{S[w].Name} won with the Dragon and must give the trick to an opponent.", w);
            return;
        }
        S[w].Won.AddRange(pile);
        Log($"{S[w].Name} wins the trick ({pile.Sum(Rules.Points)} pts).", w);
        _turn = S[w].Hand.Count > 0 ? w : NextActive(w);
        _lastPlayer = _turn;
    }

    void GiveDragon(int to)
    {
        int w = _dragonWinner;
        S[to].Won.AddRange(_dragonPile!);
        Log($"{S[w].Name} gives the Dragon trick to {S[to].Name}.", w);
        _dragonWinner = -1; _dragonPile = null; _actAt = 0;
        _turn = S[w].Hand.Count > 0 ? w : NextActive(w);
        _lastPlayer = _turn;
    }

    // ---------------- scoring ----------------

    void EndRound()
    {
        _ph = Ph.RoundEnd; _resolveAt = 0; _dragonWinner = -1; _actAt = 0;
        if (_trick.Count > 0)
        {
            int w = _lastPlayer;
            if (_top is { Type: CT.Single, Rank: 50 }) w = (w + 1) % 4;
            S[w].Won.AddRange(_trick.SelectMany(p => p.cards));
            _trick.Clear();
        }
        _top = null;

        int first = Array.FindIndex(S, s => s.Out == 1);
        int second = Array.FindIndex(S, s => s.Out == 2);
        int last = Array.FindIndex(S, s => s.Out == 0 && s.Hand.Count > 0);
        bool oneTwo = second >= 0 && first % 2 == second % 2 && _outCount == 2;

        var cardPts = new int[2]; var oneTwoPts = new int[2]; var bonus = new int[2];
        var notes = new List<string>();
        if (oneTwo)
        {
            oneTwoPts[first % 2] = 200;
            notes.Add($"1-2 finish for {S[first].Name} & {S[second].Name}: +200");
        }
        else
        {
            for (int i = 0; i < 4; i++)
                if (i != last) cardPts[i % 2] += S[i].Won.Sum(Rules.Points);
            if (last >= 0)
            {
                cardPts[first % 2] += S[last].Won.Sum(Rules.Points);          // last player's tricks go to the winner
                cardPts[1 - last % 2] += S[last].Hand.Sum(Rules.Points);      // last player's hand goes to the other team
                notes.Add($"{S[last].Name} finished last: their tricks go to {S[first].Name}, their hand to the opponents.");
            }
        }
        for (int i = 0; i < 4; i++)
        {
            var s = S[i];
            if (s.Call == 0) continue;
            int amt = s.Call == 2 ? 200 : 100;
            bool ok = s.Out == 1;
            bonus[i % 2] += ok ? amt : -amt;
            notes.Add($"{s.Name}: {(s.Call == 2 ? "Grand Tichu" : "Tichu")} {(ok ? "made" : "failed")} ({(ok ? "+" : "-")}{amt})");
        }
        var total = new int[2];
        for (int t = 0; t < 2; t++) { total[t] = cardPts[t] + oneTwoPts[t] + bonus[t]; _score[t] += total[t]; }

        int winner = -1;
        _final = false;
        if ((_score[0] >= Target || _score[1] >= Target) && _score[0] != _score[1])
        {
            _final = true; winner = _score[0] > _score[1] ? 0 : 1;
        }
        _summary = new
        {
            cards = cardPts, oneTwo = oneTwoPts, bonus, total, score = _score.ToArray(), notes,
            final = _final, winner,
            order = S.Select(s => s.Out).ToArray()
        };
        foreach (var s in S) s.Ready = false;
        _readyDeadline = Environment.TickCount64 + 30000;
        Log(_final ? $"Game over! Team {(winner == 0 ? "1" : "2")} wins." : $"Round over: {total[0]} - {total[1]}.");
    }

    // ---------------- timers & bots ----------------

    bool Tick()
    {
        long now = Environment.TickCount64;
        if (_ph == Ph.Grand || _ph == Ph.Pass) return Progress();
        if (_ph == Ph.RoundEnd)
        {
            if (_final) return false;
            if (now >= _readyDeadline || S.All(s => s.C == null || s.Ready)) { StartRound(); return true; }
            return false;
        }
        if (_ph != Ph.Play) return false;

        if (_resolveAt > 0)
        {
            if (now < _resolveAt) return false;
            ResolveTrick(); _actAt = 0;
            return true;
        }
        int actor = _dragonWinner >= 0 ? _dragonWinner : _turn;
        if (!S[actor].Bot) { _actAt = 0; return false; }
        if (_actAt == 0) { _actAt = now + (_fast ? 0 : _rng.Next(800, 1500)); return false; }
        if (now < _actAt) return false;
        _actAt = 0;
        if (_dragonWinner >= 0)
        {
            int a = (_dragonWinner + 1) % 4, b = (_dragonWinner + 3) % 4;
            GiveDragon(S[a].Hand.Count >= S[b].Hand.Count ? a : b);
        }
        else BotPlay(actor);
        return true;
    }

    // Rough hand strength used for Tichu calls
    static int BotStrength(List<int> hand)
    {
        int v = 0;
        foreach (var x in hand)
        {
            if (x == Rules.Dra) v += 2;
            else if (x == Rules.Phx) v += 2;
            else if (x < 52 && Rules.Rank(x) == 14) v += 1;
        }
        foreach (var g in hand.Where(x => x < 52).GroupBy(Rules.Rank)) if (g.Count() == 4) v += 2;
        return v;
    }

    static int[] BotPass(List<int> hand)
    {
        var groups = hand.Where(x => x < 52).GroupBy(Rules.Rank).ToDictionary(g => g.Key, g => g.Count());
        double Keep(int x)
        {
            if (x == Rules.Dra) return 100;
            if (x == Rules.Phx) return 90;
            if (x == Rules.Dog) return 20;
            if (x == Rules.Mah) return 12;
            int r = Rules.Rank(x);
            return r + (groups[r] >= 2 ? 6 : 0) + (groups[r] >= 4 ? 30 : 0);
        }
        var sorted = hand.OrderBy(Keep).ToList();
        int toLeft = sorted[0], toRight = sorted[1];
        // partner gets the best loose card that isn't a King-or-better pair breaker
        int? toPartner = sorted.Skip(2).Where(x => x < 52 && Rules.Rank(x) <= 13 && groups[Rules.Rank(x)] == 1).OrderByDescending(Rules.Rank).Select(x => (int?)x).FirstOrDefault();
        int partner = toPartner ?? sorted[2];
        return new[] { toLeft, partner, toRight };
    }

    static double Val(Combo c) => c.Type switch
    {
        CT.Single => c.Rank / 2.0,
        CT.Bomb4 => 15 + c.Rank,
        CT.BombSF => 30 + c.Rank % 100,
        _ => c.Rank
    };

    static double Cost(Move mv)
    {
        double k = Val(mv.Combo);
        foreach (var x in mv.Cards) { if (x == Rules.Dra) k += 30; else if (x == Rules.Phx) k += 20; }
        if (Rules.IsBomb(mv.Combo)) k += 25;
        k -= 1.2 * mv.Cards.Count;
        if (mv.Cards.Contains(Rules.Mah)) k -= 6;
        return k;
    }

    void BotPlay(int me)
    {
        var s = S[me];
        int partner = (me + 2) % 4;
        var moves = Rules.Moves(s.Hand, _top);
        bool forced = false;
        if (_wish > 0)
        {
            var f = moves.Where(mv => mv.Cards.Any(x => x < 52 && Rules.Rank(x) == _wish)).ToList();
            if (f.Count > 0) { moves = f; forced = true; }
        }
        if (moves.Count == 0) { ApplyPass(me); return; }

        // going out beats everything
        var outMove = moves.FirstOrDefault(mv => mv.Cards.Count == s.Hand.Count);
        if (outMove != null) { BotApply(me, outMove); return; }

        var opps = new[] { (me + 1) % 4, (me + 3) % 4 }.Where(i => S[i].Hand.Count > 0).ToList();
        bool oppClose = opps.Any(i => S[i].Hand.Count <= 2 || (S[i].Call > 0 && S[i].Hand.Count <= 6));
        Move? pick = null;

        if (_top == null)
        {
            var dog = moves.FirstOrDefault(mv => mv.Combo.Type == CT.Dog);
            if (dog != null && !forced && S[partner].Hand.Count > 0 && s.Hand.Count > 2 && _rng.NextDouble() < 0.8) pick = dog;
            else pick = moves.Where(mv => mv.Combo.Type != CT.Dog).OrderBy(Cost).FirstOrDefault() ?? moves[0];
        }
        else
        {
            if (_lastPlayer == partner && !forced) { ApplyPass(me); return; }     // don't take over a trick partner is winning
            var normal = moves.Where(mv => !Rules.IsBomb(mv.Combo)).OrderBy(Cost).ToList();
            if (normal.Count > 0)
            {
                var cheap = normal[0];
                bool expensive = cheap.Cards.Any(x => x == Rules.Dra || x == Rules.Phx);
                if (!expensive || oppClose || s.Hand.Count <= 4 || forced) pick = cheap;
            }
            if (pick == null && oppClose) pick = moves.Where(mv => Rules.IsBomb(mv.Combo)).OrderBy(Cost).FirstOrDefault();
            if (pick == null && forced) pick = moves.OrderBy(Cost).First();
            if (pick == null) { ApplyPass(me); return; }
        }
        BotApply(me, pick);
    }

    void BotApply(int me, Move mv)
    {
        int wish = 0;
        if (mv.Cards.Contains(Rules.Mah))
        {
            var held = S[me].Hand.Where(x => x < 52).Select(Rules.Rank).ToHashSet();
            var options = Enumerable.Range(5, 10).Where(r => !held.Contains(r)).ToList();
            if (options.Count > 0) wish = options[_rng.Next(options.Count)];
        }
        ApplyPlay(me, mv.Cards, mv.Combo, wish);
    }

    // ---------------- per-player view ----------------

    byte[] Snapshot(int v)
    {
        var me = S[v];
        bool myTurn = CanAct(v);
        bool canPass = false; int must = 0;
        if (myTurn && _wish > 0 && CanFulfill(v)) must = _wish;
        if (myTurn && _top != null && must == 0) canPass = true;

        int host = Array.FindIndex(S, s => s.C != null);
        return Json(new
        {
            t = "st",
            ph = (int)_ph,
            you = v,
            host,
            solo = _solo,
            target = Target,
            round = _round,
            score = _score,
            turn = _ph == Ph.Play && _dragonWinner < 0 && _resolveAt == 0 ? _turn : -1,
            seats = S.Select((s, i) => new
            {
                i, name = s.Name, taken = s.Taken, bot = s.Bot,
                n = s.Hand.Count, call = s.Call, gd = s.GrandDone, gave = s.Give != null,
                o = s.Out, ps = _passed[i] && _top != null && s.Hand.Count > 0, rd = s.Ready || s.C == null
            }),
            hand = me.Hand,
            trick = _trick.Select(p => new { s = p.seat, c = p.cards, l = Rules.Label(p.combo, p.cards), b = Rules.IsBomb(p.combo) }),
            wish = _wish,
            dragon = _dragonWinner == v,
            canPass, must,
            sum = _summary,
            log = _log.Skip(Math.Max(0, _log.Count - 40)).Select(e => new { s = e.S, n = e.N, m = e.M, c = e.Chat }),
            deadline = _ph == Ph.RoundEnd && !_final ? Math.Max(0, (_readyDeadline - Environment.TickCount64) / 1000) : 0
        });
    }

    // ---------------- offline self-play (dev check: dotnet run -- --tichu-sim 50) ----------------

    public static void Simulate(int games)
    {
        int ok = 0, stuck = 0; long rounds = 0;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        for (int g = 0; g < games; g++)
        {
            var t = new TichuTable(false, fast: true);
            lock (t._lock)
            {
                for (int i = 0; i < 4; i++) { t.S[i].Taken = true; t.S[i].Bot = true; t.S[i].Name = "B" + i; }
                t.StartGame();
                int steps = 0;
                while (steps++ < 2_000_000)
                {
                    t.Tick();
                    if (t._ph == Ph.RoundEnd && t._final) break;
                }
                if (t._ph == Ph.RoundEnd && t._final) { ok++; rounds += t._round; }
                else { stuck++; Console.WriteLine($"Game {g} stuck in phase {t._ph}, round {t._round}, turn {t._turn}, score {t._score[0]}:{t._score[1]}"); }
            }
        }
        Console.WriteLine($"Tichu sim: {ok} finished, {stuck} stuck, avg {(ok == 0 ? 0 : (double)rounds / ok):0.0} rounds/game, {sw.ElapsedMilliseconds} ms");
    }
}
