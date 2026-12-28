using System.Net.WebSockets;
using System.Text.Json;
using TichuGame;   // reuses TClient (per-connection send queue)

namespace CatanGame;

// ---------------------------------------------------------------------------
// Static board geometry: 19 pointy-top hexes, 54 vertices, 72 edges, 9 harbours
// ---------------------------------------------------------------------------
static class Geo
{
    public static readonly (int Q, int R)[] HexQR;
    public static readonly (double X, double Y)[] HexC;
    public static readonly int[][] HexV;          // hex -> 6 vertex ids
    public static readonly int[][] HexAdj;        // hex -> neighbouring hexes
    public static readonly (double X, double Y)[] V;
    public static readonly int[][] E;             // edge -> [a, b]
    public static readonly int[][] VEdges, VNbr, VHexes;
    public static readonly int[][] PortV;         // harbour -> its two vertices
    public static readonly int[] VPort;           // vertex -> harbour index or -1

    static Geo()
    {
        var hexes = new List<(int, int)>();
        for (int r = -2; r <= 2; r++) for (int q = -2; q <= 2; q++) if (Math.Abs(q + r) <= 2) hexes.Add((q, r));
        HexQR = hexes.ToArray();
        int H = HexQR.Length;
        HexC = new (double, double)[H];
        HexV = new int[H][];
        var vIdx = new Dictionary<(int, int), int>();
        var vs = new List<(double, double)>();
        for (int h = 0; h < H; h++)
        {
            var (q, r) = HexQR[h];
            double cx = Math.Sqrt(3) * (q + r / 2.0), cy = 1.5 * r;
            HexC[h] = (cx, cy);
            HexV[h] = new int[6];
            for (int k = 0; k < 6; k++)
            {
                double a = (60 * k - 30) * Math.PI / 180, x = cx + Math.Cos(a), y = cy + Math.Sin(a);
                var key = ((int)Math.Round(x * 1000), (int)Math.Round(y * 1000));
                if (!vIdx.TryGetValue(key, out int id)) { id = vs.Count; vIdx[key] = id; vs.Add((x, y)); }
                HexV[h][k] = id;
            }
        }
        V = vs.ToArray();

        var eIdx = new Dictionary<(int, int), int>();
        var es = new List<int[]>();
        var eHexes = new List<int>();
        for (int h = 0; h < H; h++)
            for (int k = 0; k < 6; k++)
            {
                int a = HexV[h][k], b = HexV[h][(k + 1) % 6];
                var key = (Math.Min(a, b), Math.Max(a, b));
                if (!eIdx.TryGetValue(key, out int id)) { id = es.Count; eIdx[key] = id; es.Add(new[] { key.Item1, key.Item2 }); eHexes.Add(0); }
                eHexes[id]++;
            }
        E = es.ToArray();

        var ve = V.Select(_ => new List<int>()).ToArray();
        var vn = V.Select(_ => new List<int>()).ToArray();
        var vh = V.Select(_ => new List<int>()).ToArray();
        for (int e = 0; e < E.Length; e++)
        {
            ve[E[e][0]].Add(e); ve[E[e][1]].Add(e);
            vn[E[e][0]].Add(E[e][1]); vn[E[e][1]].Add(E[e][0]);
        }
        for (int h = 0; h < H; h++) foreach (var v in HexV[h]) vh[v].Add(h);
        VEdges = ve.Select(l => l.ToArray()).ToArray();
        VNbr = vn.Select(l => l.ToArray()).ToArray();
        VHexes = vh.Select(l => l.ToArray()).ToArray();

        HexAdj = new int[H][];
        for (int h = 0; h < H; h++)
            HexAdj[h] = Enumerable.Range(0, H).Where(o => o != h && HexV[h].Intersect(HexV[o]).Count() >= 2).ToArray();

        // harbours sit on the coast: coastal edges sorted around the island, every 3rd/3rd/4th edge
        var coast = Enumerable.Range(0, E.Length).Where(e => eHexes[e] == 1)
            .OrderBy(e => Math.Atan2((V[E[e][0]].Y + V[E[e][1]].Y) / 2, (V[E[e][0]].X + V[E[e][1]].X) / 2)).ToArray();
        int[] at = { 0, 3, 6, 10, 13, 16, 20, 23, 26 };
        PortV = at.Select(i => new[] { E[coast[i]][0], E[coast[i]][1] }).ToArray();
        VPort = Enumerable.Repeat(-1, V.Length).ToArray();
        for (int i = 0; i < PortV.Length; i++) foreach (var v in PortV[i]) VPort[v] = i;
    }
}

sealed class Pl
{
    public string Name = "";
    public TClient? C;
    public bool Taken, Bot;
    public int[] Hand = new int[5];                 // lumber, brick, wool, grain, ore
    public List<int> Dev = new(), DevNew = new();   // 0 knight, 1 victory point, 2 road building, 3 year of plenty, 4 monopoly
    public int Knights, Roads, Settles, Cities, LongLen;
    public int Cards => Hand.Sum();
    public void ResetGame() { Hand = new int[5]; Dev = new(); DevNew = new(); Knights = Roads = Settles = Cities = LongLen = 0; }
}

sealed class Offer { public int From; public int[] Give = new int[5], Get = new int[5]; public bool BotsDone; }

// One Catan table: 4 seats (humans and/or bots). Solo tables are private (you + 3 bots).
sealed class CatanTable
{
    enum Ph { Lobby, Setup, Play, Over }
    enum Sub { Roll, Main, Discard, Robber }
    record ChatLine(string N, string M, int Seat);

    static readonly int[] RoadCost = { 1, 1, 0, 0, 0 }, SettleCost = { 1, 1, 1, 1, 0 }, CityCost = { 0, 0, 0, 2, 3 }, DevCost = { 0, 0, 1, 1, 1 };

    readonly object _lock = new();
    int _rollSeq, _rollBy;   // counts dice rolls (and who rolled) so clients can announce every roll, even two identical ones in a row
    readonly Pl[] P = { new(), new(), new(), new() };
    readonly List<TClient> _spec = new();
    readonly bool _solo;
    readonly Random _rng = new();
    readonly List<string> _log = new();
    readonly List<ChatLine> _chat = new();

    Ph _ph = Ph.Lobby;
    Sub _sub = Sub.Roll, _afterRobber = Sub.Main;
    int[] _hexRes = new int[19], _hexNum = new int[19], _portType = new int[9];
    int _robber;
    readonly int[] _vOwner = new int[54], _vLvl = new int[54], _eOwner = new int[72];
    List<int> _deck = new();
    int _cur, _setupStep, _lastSettle = -1, _d1, _d2, _freeRoads, _longHolder = -1, _armyHolder = -1, _winner = -1, _botTrades;
    bool _needRoad, _devPlayed;
    readonly int[] _discard = new int[4];
    Offer? _offer;

    public CatanTable(bool solo) { _solo = solo; ClearBoard(); }

    public object Info(int id)
    {
        lock (_lock)
            return new
            {
                id,
                players = P.Count(s => s.C != null),
                max = 4,
                spectators = _spec.Count,
                state = _ph switch { Ph.Lobby => "Waiting for players", Ph.Setup => "Setting up", Ph.Play => "In game", _ => "Game over" },
                names = P.Where(s => s.C != null).Select(s => s.Name).ToList()
            };
    }

    // ---------------- networking ----------------

    public async Task RunAsync(CancellationToken ct)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(700));
            while (await timer.WaitForNextTickAsync(ct))
                lock (_lock)
                {
                    try { if (Tick()) Broadcast(); }
                    catch (Exception ex) { Console.WriteLine("Catan tick error: " + ex); }
                }
        }
        catch (OperationCanceledException) { }
    }

    public async Task HandleClientAsync(WebSocket ws, CancellationToken ct)
    {
        var c = new TClient { Ws = ws };
        var pump = c.PumpAsync();
        c.Send(GeoMessage());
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

    static byte[] Json(object o) => JsonSerializer.SerializeToUtf8Bytes(o);
    void Err(TClient c, string m) => c.Send(Json(new { t = "err", m }));

    static byte[] GeoMessage() => Json(new
    {
        t = "geo",
        v = Geo.V.Select(p => new[] { Math.Round(p.X, 3), Math.Round(p.Y, 3) }),
        e = Geo.E,
        hexes = Enumerable.Range(0, 19).Select(h => new { v = Geo.HexV[h], x = Math.Round(Geo.HexC[h].X, 3), y = Math.Round(Geo.HexC[h].Y, 3) }),
        ports = Geo.PortV
    });

    void Broadcast()
    {
        for (int i = 0; i < 4; i++) P[i].C?.Send(Snapshot(i));
        foreach (var c in _spec) c.Send(Snapshot(4));
    }

    static string Clean(string? s, int max) => new string((s ?? "").Where(ch => !char.IsControl(ch)).Take(max).ToArray()).Trim();
    static int Int(JsonElement m, string key, int def = -1) =>
        m.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : def;
    static string Str(JsonElement m, string key) =>
        m.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
    static int[]? Ints(JsonElement m, string key)
    {
        if (!m.TryGetProperty(key, out var v) || v.ValueKind != JsonValueKind.Array || v.GetArrayLength() != 5) return null;
        var a = new int[5]; int i = 0;
        foreach (var x in v.EnumerateArray())
        {
            if (x.ValueKind != JsonValueKind.Number || !x.TryGetInt32(out var k) || k < 0 || k > 99) return null;
            a[i++] = k;
        }
        return a;
    }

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
            catch (Exception ex) { Console.WriteLine("Catan message error: " + ex); }
        }
    }

    void Join(TClient c, JsonElement m)
    {
        if (c.Seat != -1) return;
        var name = Clean(Str(m, "name"), 12);
        if (name.Length == 0) name = "Player";
        if (_solo) { Seat(0, c, name); StartGame(); return; }
        if (_ph == Ph.Lobby)
        {
            int i = Array.FindIndex(P, s => !s.Taken);
            if (i >= 0) { Seat(i, c, name); return; }
        }
        c.Seat = 4; _spec.Add(c);
    }

    void Seat(int i, TClient c, string name)
    {
        var s = P[i];
        s.ResetGame();
        s.C = c; s.Taken = true; s.Bot = false; s.Name = name;
        c.Seat = i;
    }

    void Leave(TClient c)
    {
        lock (_lock)
        {
            if (c.Seat == -1) return;
            int seat = c.Seat; c.Seat = -1;
            if (seat == 4) { _spec.Remove(c); return; }
            var s = P[seat];
            if (s.C != c) return;
            s.C = null;
            if (_ph == Ph.Setup || _ph == Ph.Play)
            {
                // a bot takes over the empty seat so the others can finish the game
                s.Bot = true; s.Name += " (bot)";
                if (_offer?.From == seat) _offer = null;
                if (_ph == Ph.Play && _sub == Sub.Discard && _discard[seat] > 0) { AutoDiscard(seat); if (_discard.All(d => d == 0)) _sub = Sub.Robber; }
            }
            else { s.Taken = false; s.Name = ""; s.Bot = false; }
            if (P.All(x => x.C == null)) ResetAll();
            Broadcast();
        }
    }

    void ResetAll()
    {
        _ph = Ph.Lobby; _offer = null; _winner = -1;
        for (int i = 0; i < 4; i++) P[i] = new Pl();
        ClearBoard();
        foreach (var sp in _spec.ToList())
        {
            int free = Array.FindIndex(P, x => !x.Taken);
            if (free < 0) break;
            _spec.Remove(sp);
            Seat(free, sp, "Player");
        }
    }

    void ClearBoard()
    {
        Array.Fill(_vOwner, -1); Array.Fill(_vLvl, 0); Array.Fill(_eOwner, -1);
        Array.Clear(_discard);
        _robber = -1; _longHolder = _armyHolder = -1; _freeRoads = 0; _devPlayed = false; _needRoad = false;
        Array.Fill(_hexRes, -1); Array.Clear(_hexNum);
        _deck = new();
    }

    // ---------------- message handling ----------------

    void Handle(TClient c, string type, JsonElement m)
    {
        int me = c.Seat;
        switch (type)
        {
            case "chat":
                {
                    if (_solo) return;
                    long now = Environment.TickCount64;
                    if (now - c.LastChatMs < 500) return;
                    var text = Clean(Str(m, "m"), 120);
                    if (text.Length == 0) return;
                    c.LastChatMs = now;
                    _chat.Add(new ChatLine(me < 4 ? P[me].Name : "Spectator", text, me));
                    if (_chat.Count > 40) _chat.RemoveAt(0);
                    return;
                }
            case "sit":
                if (me == 4 && _ph == Ph.Lobby && !_solo)
                {
                    int free = Array.FindIndex(P, x => !x.Taken);
                    if (free < 0) { Err(c, "The table is full."); return; }
                    _spec.Remove(c);
                    Seat(free, c, "Player" + (free + 1));
                }
                return;
        }
        if (me == 4) return;

        switch (type)
        {
            case "start":
                if (_ph == Ph.Lobby) StartGame();
                return;
            case "again":
                if (_ph == Ph.Over)
                {
                    _ph = Ph.Lobby; ClearBoard();
                    for (int i = 0; i < 4; i++) { if (P[i].Bot) P[i] = new Pl(); else P[i].ResetGame(); }
                    if (_solo) StartGame();
                }
                return;
        }
        if (_ph != Ph.Setup && _ph != Ph.Play) return;

        string? err = null;
        switch (type)
        {
            case "settle": err = PlaceSettle(me, Int(m, "v")); break;
            case "city": err = PlaceCity(me, Int(m, "v")); break;
            case "road": err = PlaceRoad(me, Int(m, "e")); break;
            case "roll": err = Roll(me); break;
            case "end": err = EndTurn(me); break;
            case "buy": err = BuyDev(me); break;
            case "play": err = PlayDev(me, Int(m, "card"), Int(m, "r1"), Int(m, "r2")); break;
            case "robber": err = MoveRobber(me, Int(m, "h")); break;
            case "discard": err = DoDiscard(me, Ints(m, "cards")); break;
            case "bank": err = Bank(me, Int(m, "give"), Int(m, "get")); break;
            case "offer": err = MakeOffer(me, Ints(m, "give"), Ints(m, "get")); break;
            case "accept": err = Accept(me); break;
            case "cancel": if (_offer?.From == me) _offer = null; break;
        }
        if (err != null) Err(c, err); else CheckWin();
    }

    void Log(string s) { _log.Add(s); if (_log.Count > 40) _log.RemoveAt(0); }

    // ---------------- game flow ----------------

    void StartGame()
    {
        for (int i = 0; i < 4; i++)
            if (!P[i].Taken) { P[i] = new Pl { Taken = true, Bot = true, Name = "Bot " + (i + 1) }; }
            else P[i].ResetGame();
        ClearBoard();
        GenBoard();
        _log.Clear();
        _setupStep = 0; _cur = 0; _needRoad = false; _lastSettle = -1; _offer = null; _winner = -1; _botTrades = 0;
        _deck = Enumerable.Repeat(0, 14).Concat(Enumerable.Repeat(1, 5)).Concat(Enumerable.Repeat(2, 2)).Concat(Enumerable.Repeat(3, 2)).Concat(Enumerable.Repeat(4, 2))
            .OrderBy(_ => _rng.Next()).ToList();
        _ph = Ph.Setup;
        Log("The game begins. Place your first settlement.");
    }

    void GenBoard()
    {
        var res = Enumerable.Repeat(0, 4).Concat(Enumerable.Repeat(1, 3)).Concat(Enumerable.Repeat(2, 4)).Concat(Enumerable.Repeat(3, 4)).Concat(Enumerable.Repeat(4, 3)).Append(-1).ToList();
        int[] nums = { 2, 3, 3, 4, 4, 5, 5, 6, 6, 8, 8, 9, 9, 10, 10, 11, 11, 12 };
        for (int attempt = 0; attempt < 200; attempt++)
        {
            res = res.OrderBy(_ => _rng.Next()).ToList();
            var ns = nums.OrderBy(_ => _rng.Next()).ToList();
            int k = 0;
            for (int h = 0; h < 19; h++) { _hexRes[h] = res[h]; _hexNum[h] = res[h] < 0 ? 0 : ns[k++]; }
            bool ok = true;
            for (int h = 0; h < 19 && ok; h++)
                if (_hexNum[h] == 6 || _hexNum[h] == 8)
                    foreach (var o in Geo.HexAdj[h]) if (_hexNum[o] == 6 || _hexNum[o] == 8) { ok = false; break; }
            if (ok) break;
        }
        _robber = Array.IndexOf(_hexRes, -1);
        var pt = new List<int> { 5, 5, 5, 5, 0, 1, 2, 3, 4 };   // 5 = 3:1 harbour, 0..4 = 2:1 for that resource
        _portType = pt.OrderBy(_ => _rng.Next()).ToArray();
    }

    int SetupPlayer(int step) => step < 4 ? step : 7 - step;

    static int Pips(int n) => n <= 0 ? 0 : 6 - Math.Abs(7 - n);

    bool VFree(int v) => _vOwner[v] < 0 && Geo.VNbr[v].All(n => _vOwner[n] < 0);
    bool CanSettleAt(int p, int v, bool setup) => VFree(v) && (setup || Geo.VEdges[v].Any(e => _eOwner[e] == p));

    bool CanRoadAt(int p, int e)
    {
        if (_eOwner[e] >= 0) return false;
        foreach (var v in Geo.E[e])
        {
            if (_vOwner[v] == p) return true;
            if (_vOwner[v] >= 0) continue;           // an opponent's building blocks the connection
            if (Geo.VEdges[v].Any(x => x != e && _eOwner[x] == p)) return true;
        }
        return false;
    }

    static bool Afford(Pl p, int[] cost) { for (int i = 0; i < 5; i++) if (p.Hand[i] < cost[i]) return false; return true; }
    static void Pay(Pl p, int[] cost) { for (int i = 0; i < 5; i++) p.Hand[i] -= cost[i]; }

    string? Turn(int me, Sub s) =>
        _ph != Ph.Play ? "The game hasn't started." :
        me != _cur ? "It isn't your turn." :
        _sub != s ? "You can't do that right now." : null;

    string? PlaceSettle(int p, int v)
    {
        if (v < 0 || v >= 54) return "Invalid spot.";
        var pl = P[p];
        if (_ph == Ph.Setup)
        {
            if (p != _cur || _needRoad) return "It isn't your turn to place a settlement.";
            if (!CanSettleAt(p, v, true)) return "You can't build a settlement there.";
            _vOwner[v] = p; _vLvl[v] = 1; pl.Settles++;
            if (_setupStep >= 4)
                foreach (var h in Geo.VHexes[v]) if (_hexRes[h] >= 0) pl.Hand[_hexRes[h]]++;
            _lastSettle = v; _needRoad = true;
            return null;
        }
        var e = Turn(p, Sub.Main); if (e != null) return e;
        if (pl.Settles >= 5) return "No settlements left.";
        if (!Afford(pl, SettleCost)) return "You can't afford a settlement.";
        if (!CanSettleAt(p, v, false)) return "You can't build a settlement there.";
        Pay(pl, SettleCost); _vOwner[v] = p; _vLvl[v] = 1; pl.Settles++;
        Log($"{pl.Name} built a settlement.");
        UpdateLongest();
        return null;
    }

    string? PlaceCity(int p, int v)
    {
        var e = Turn(p, Sub.Main); if (e != null) return e;
        var pl = P[p];
        if (v < 0 || v >= 54 || _vOwner[v] != p || _vLvl[v] != 1) return "You need one of your settlements there.";
        if (pl.Cities >= 4) return "No cities left.";
        if (!Afford(pl, CityCost)) return "You can't afford a city.";
        Pay(pl, CityCost); _vLvl[v] = 2; pl.Settles--; pl.Cities++;
        Log($"{pl.Name} upgraded to a city.");
        return null;
    }

    string? PlaceRoad(int p, int ed)
    {
        if (ed < 0 || ed >= 72) return "Invalid spot.";
        var pl = P[p];
        if (_ph == Ph.Setup)
        {
            if (p != _cur || !_needRoad) return "It isn't your turn to place a road.";
            if (_eOwner[ed] >= 0 || !Geo.E[ed].Contains(_lastSettle)) return "Place the road next to your new settlement.";
            _eOwner[ed] = p; pl.Roads++; _needRoad = false;
            _setupStep++;
            if (_setupStep >= 8) { _ph = Ph.Play; _cur = 0; _sub = Sub.Roll; Log("Setup done - " + P[0].Name + " rolls first."); }
            else _cur = SetupPlayer(_setupStep);
            UpdateLongest();
            return null;
        }
        var e = Turn(p, Sub.Main); if (e != null) return e;
        if (pl.Roads >= 15) return "No roads left.";
        if (!CanRoadAt(p, ed)) return "You can't build a road there.";
        if (_freeRoads > 0) _freeRoads--;
        else
        {
            if (!Afford(pl, RoadCost)) return "You can't afford a road.";
            Pay(pl, RoadCost);
        }
        _eOwner[ed] = p; pl.Roads++;
        Log($"{pl.Name} built a road.");
        UpdateLongest();
        if (_freeRoads > 0 && (pl.Roads >= 15 || !Enumerable.Range(0, 72).Any(x => CanRoadAt(p, x)))) _freeRoads = 0;
        return null;
    }

    string? Roll(int p)
    {
        var e = Turn(p, Sub.Roll); if (e != null) return e;
        _d1 = _rng.Next(1, 7); _d2 = _rng.Next(1, 7); _rollSeq++; _rollBy = p;
        int n = _d1 + _d2;
        Log($"{P[p].Name} rolled {n}.");
        if (n == 7)
        {
            _afterRobber = Sub.Main;
            for (int i = 0; i < 4; i++) _discard[i] = P[i].Cards > 7 ? P[i].Cards / 2 : 0;
            for (int i = 0; i < 4; i++) if (_discard[i] > 0 && P[i].C == null) AutoDiscard(i);
            _sub = _discard.Any(d => d > 0) ? Sub.Discard : Sub.Robber;
        }
        else
        {
            for (int h = 0; h < 19; h++)
            {
                if (_hexNum[h] != n || h == _robber || _hexRes[h] < 0) continue;
                foreach (var v in Geo.HexV[h]) if (_vOwner[v] >= 0) P[_vOwner[v]].Hand[_hexRes[h]] += _vLvl[v];
            }
            _sub = Sub.Main;
        }
        return null;
    }

    void AutoDiscard(int i)
    {
        int need = _discard[i];
        while (need-- > 0)
        {
            var have = Enumerable.Range(0, 5).Where(r => P[i].Hand[r] > 0).ToList();
            P[i].Hand[have[_rng.Next(have.Count)]]--;
        }
        Log($"{P[i].Name} discarded {_discard[i]} cards.");
        _discard[i] = 0;
    }

    string? DoDiscard(int me, int[]? cards)
    {
        if (_ph != Ph.Play || _sub != Sub.Discard || _discard[me] <= 0) return "You don't have to discard.";
        if (cards == null || cards.Sum() != _discard[me]) return $"Choose exactly {_discard[me]} cards.";
        for (int r = 0; r < 5; r++) if (cards[r] > P[me].Hand[r]) return "You don't have those cards.";
        for (int r = 0; r < 5; r++) P[me].Hand[r] -= cards[r];
        Log($"{P[me].Name} discarded {_discard[me]} cards.");
        _discard[me] = 0;
        if (_discard.All(d => d == 0)) _sub = Sub.Robber;
        return null;
    }

    string? MoveRobber(int p, int h)
    {
        var e = Turn(p, Sub.Robber); if (e != null) return e;
        if (h < 0 || h >= 19 || h == _robber) return "Move the robber to a different hex.";
        _robber = h;
        var victims = Geo.HexV[h].Select(v => _vOwner[v]).Where(o => o >= 0 && o != p && P[o].Cards > 0).Distinct().ToList();
        if (victims.Count > 0)
        {
            int vic = victims[_rng.Next(victims.Count)];
            var cards = Enumerable.Range(0, 5).SelectMany(r => Enumerable.Repeat(r, P[vic].Hand[r])).ToList();
            int card = cards[_rng.Next(cards.Count)];
            P[vic].Hand[card]--; P[p].Hand[card]++;
            Log($"{P[p].Name} moved the robber and stole a card from {P[vic].Name}.");
        }
        else Log($"{P[p].Name} moved the robber.");
        _sub = _afterRobber;
        return null;
    }

    string? EndTurn(int p)
    {
        var e = Turn(p, Sub.Main); if (e != null) return e;
        if (_freeRoads > 0) return "Place your free roads first.";
        P[p].Dev.AddRange(P[p].DevNew); P[p].DevNew.Clear();
        _offer = null; _devPlayed = false; _botTrades = 0;
        _cur = (_cur + 1) % 4; _sub = Sub.Roll;
        return null;
    }

    string? BuyDev(int p)
    {
        var e = Turn(p, Sub.Main); if (e != null) return e;
        var pl = P[p];
        if (_deck.Count == 0) return "The development deck is empty.";
        if (!Afford(pl, DevCost)) return "You can't afford a development card.";
        Pay(pl, DevCost);
        int card = _deck[^1]; _deck.RemoveAt(_deck.Count - 1);
        pl.DevNew.Add(card);
        Log($"{pl.Name} bought a development card.");
        return null;
    }

    string? PlayDev(int p, int card, int r1, int r2)
    {
        if (_ph != Ph.Play || p != _cur) return "It isn't your turn.";
        var pl = P[p];
        if (card < 0 || card > 4 || card == 1) return "That card can't be played.";
        if (_devPlayed) return "You can only play one development card per turn.";
        if (!pl.Dev.Contains(card)) return "You can't play that card now.";
        bool main = _sub == Sub.Main;
        if (card == 0 ? !(main || _sub == Sub.Roll) : !main) return "You can't play that card now.";

        switch (card)
        {
            case 0:
                pl.Dev.Remove(0); pl.Knights++; _devPlayed = true;
                _afterRobber = _sub; _sub = Sub.Robber;
                Log($"{pl.Name} played a Knight.");
                UpdateArmy();
                break;
            case 2:
                if (pl.Roads >= 15 || !Enumerable.Range(0, 72).Any(x => CanRoadAt(p, x))) return "You have nowhere to build a road.";
                pl.Dev.Remove(2); _devPlayed = true;
                _freeRoads = Math.Min(2, 15 - pl.Roads);
                Log($"{pl.Name} played Road Building.");
                break;
            case 3:
                if (r1 < 0 || r1 > 4 || r2 < 0 || r2 > 4) return "Choose two resources.";
                pl.Dev.Remove(3); _devPlayed = true;
                pl.Hand[r1]++; pl.Hand[r2]++;
                Log($"{pl.Name} played Year of Plenty.");
                break;
            case 4:
                if (r1 < 0 || r1 > 4) return "Choose a resource.";
                pl.Dev.Remove(4); _devPlayed = true;
                int got = 0;
                for (int i = 0; i < 4; i++) if (i != p) { got += P[i].Hand[r1]; P[p].Hand[r1] += P[i].Hand[r1]; P[i].Hand[r1] = 0; }
                Log($"{pl.Name} played Monopoly and took {got} card(s).");
                break;
        }
        return null;
    }

    int Rate(int p, int give)
    {
        int rate = 4;
        for (int v = 0; v < 54; v++)
        {
            if (_vOwner[v] != p || Geo.VPort[v] < 0) continue;
            int t = _portType[Geo.VPort[v]];
            if (t == 5) rate = Math.Min(rate, 3); else if (t == give) rate = 2;
        }
        return rate;
    }

    string? Bank(int p, int give, int get)
    {
        var e = Turn(p, Sub.Main); if (e != null) return e;
        if (give < 0 || give > 4 || get < 0 || get > 4 || give == get) return "Choose two different resources.";
        int rate = Rate(p, give);
        if (P[p].Hand[give] < rate) return $"You need {rate} of that resource to trade with the bank.";
        P[p].Hand[give] -= rate; P[p].Hand[get]++;
        Log($"{P[p].Name} traded {rate} for 1 with the bank.");
        return null;
    }

    string? MakeOffer(int p, int[]? give, int[]? get)
    {
        var e = Turn(p, Sub.Main); if (e != null) return e;
        if (give == null || get == null || give.Sum() == 0 || get.Sum() == 0) return "Offer something and ask for something.";
        for (int r = 0; r < 5; r++)
        {
            if (give[r] > P[p].Hand[r]) return "You don't have those cards.";
            if (give[r] > 0 && get[r] > 0) return "You can't offer and ask for the same resource.";
        }
        _offer = new Offer { From = p, Give = give, Get = get };
        Log($"{P[p].Name} proposes a trade.");
        return null;
    }

    string? Accept(int me)
    {
        if (_ph != Ph.Play || _offer == null || _offer.From == me) return "There is no offer to accept.";
        return ExecuteTrade(me);
    }

    string? ExecuteTrade(int s)
    {
        var o = _offer!; var a = P[o.From]; var b = P[s];
        for (int r = 0; r < 5; r++) if (a.Hand[r] < o.Give[r] || b.Hand[r] < o.Get[r]) return "The trade is no longer possible.";
        for (int r = 0; r < 5; r++) { a.Hand[r] += o.Get[r] - o.Give[r]; b.Hand[r] += o.Give[r] - o.Get[r]; }
        Log($"{b.Name} accepted {a.Name}'s trade.");
        _offer = null;
        return null;
    }

    // ---------------- scoring ----------------

    int RoadLen(int p)
    {
        var used = new bool[72];
        int Dfs(int v)
        {
            int best = 0;
            foreach (var e in Geo.VEdges[v])
            {
                if (_eOwner[e] != p || used[e]) continue;
                used[e] = true;
                int o = Geo.E[e][0] == v ? Geo.E[e][1] : Geo.E[e][0];
                int len = 1;
                if (!(_vOwner[o] >= 0 && _vOwner[o] != p)) len += Dfs(o);   // an opponent's building cuts the road
                used[e] = false;
                if (len > best) best = len;
            }
            return best;
        }
        int m = 0;
        for (int v = 0; v < 54; v++) m = Math.Max(m, Dfs(v));
        return m;
    }

    void UpdateLongest()
    {
        for (int i = 0; i < 4; i++) P[i].LongLen = RoadLen(i);
        int max = P.Max(x => x.LongLen);
        int old = _longHolder;
        if (max < 5) _longHolder = -1;
        else if (_longHolder >= 0 && P[_longHolder].LongLen == max) { }
        else
        {
            var top = Enumerable.Range(0, 4).Where(i => P[i].LongLen == max).ToList();
            _longHolder = top.Count == 1 ? top[0] : -1;
        }
        if (_longHolder >= 0 && _longHolder != old) Log($"{P[_longHolder].Name} has the Longest Road!");
    }

    void UpdateArmy()
    {
        int best = _armyHolder >= 0 ? P[_armyHolder].Knights : 2;
        for (int i = 0; i < 4; i++)
            if (P[i].Knights > best) { best = P[i].Knights; _armyHolder = i; Log($"{P[i].Name} has the Largest Army!"); }
    }

    int Vp(int p, bool hidden)
    {
        var s = P[p];
        int v = s.Settles + 2 * s.Cities + (_longHolder == p ? 2 : 0) + (_armyHolder == p ? 2 : 0);
        if (hidden) v += s.Dev.Count(c => c == 1) + s.DevNew.Count(c => c == 1);
        return v;
    }

    void CheckWin()
    {
        if (_ph != Ph.Play || Vp(_cur, true) < 10) return;
        _ph = Ph.Over; _winner = _cur; _offer = null;
        Log($"{P[_cur].Name} wins with {Vp(_cur, true)} victory points!");
    }

    // ---------------- computer players ----------------

    bool Tick()
    {
        if (_ph != Ph.Setup && _ph != Ph.Play) return false;
        if (_offer != null && !_offer.BotsDone) { BotsRespond(); return true; }
        if (!P[_cur].Bot) return false;
        BotStep();
        return true;
    }

    void BotsRespond()
    {
        var o = _offer!; o.BotsDone = true;
        for (int s = 0; s < 4; s++)
        {
            if (s == o.From || !P[s].Bot) continue;
            bool can = Enumerable.Range(0, 5).All(r => P[s].Hand[r] >= o.Get[r]);
            if (can && o.Give.Sum() >= o.Get.Sum() && _rng.NextDouble() < 0.6) { ExecuteTrade(s); return; }
        }
    }

    double VScore(int v)
    {
        double s = 0; var kinds = new HashSet<int>();
        foreach (var h in Geo.VHexes[v]) if (_hexRes[h] >= 0) { s += Pips(_hexNum[h]); kinds.Add(_hexRes[h]); }
        s += kinds.Count * 1.5;
        if (Geo.VPort[v] >= 0) s += 1.5;
        return s;
    }

    int BestRoad(int p, int onlyAround = -1)
    {
        int best = -1; double bs = -1;
        for (int e = 0; e < 72; e++)
        {
            if (onlyAround >= 0 ? (_eOwner[e] >= 0 || !Geo.E[e].Contains(onlyAround)) : !CanRoadAt(p, e)) continue;
            double s = _rng.NextDouble();
            foreach (var v in Geo.E[e]) if (v != onlyAround && _vOwner[v] < 0 && VFree(v)) s += VScore(v);
            if (s > bs) { bs = s; best = e; }
        }
        return best;
    }

    int BestSettle(int p, bool setup)
    {
        int best = -1; double bs = -1;
        for (int v = 0; v < 54; v++)
            if (CanSettleAt(p, v, setup)) { double s = VScore(v) + _rng.NextDouble(); if (s > bs) { bs = s; best = v; } }
        return best;
    }

    int Weakest(Pl pl, int skip = -1)
    {
        int best = -1, bv = int.MaxValue;
        foreach (var r in Enumerable.Range(0, 5).OrderBy(_ => _rng.Next()))
            if (r != skip && pl.Hand[r] < bv) { bv = pl.Hand[r]; best = r; }
        return best;
    }

    void BotStep()
    {
        int p = _cur;
        if (_ph == Ph.Setup)
        {
            if (!_needRoad) PlaceSettle(p, BestSettle(p, true));
            else PlaceRoad(p, BestRoad(p, _lastSettle));
            return;
        }
        switch (_sub)
        {
            case Sub.Roll: Roll(p); break;
            case Sub.Robber: BotRobber(p); break;
            case Sub.Main: BotMain(p); break;
        }
        CheckWin();
    }

    void BotRobber(int p)
    {
        int best = -1; double bs = double.MinValue;
        for (int h = 0; h < 19; h++)
        {
            if (h == _robber) continue;
            double s = _rng.NextDouble();
            foreach (var v in Geo.HexV[h])
            {
                if (_vOwner[v] < 0) continue;
                double w = Pips(_hexNum[h]) * _vLvl[v];
                s += _vOwner[v] == p ? -2 * w : w;
            }
            if (_hexRes[h] < 0) s -= 1;
            if (s > bs) { bs = s; best = h; }
        }
        MoveRobber(p, best);
    }

    void BotMain(int p)
    {
        var pl = P[p];
        if (_freeRoads > 0)
        {
            int fr = BestRoad(p);
            if (fr >= 0 && PlaceRoad(p, fr) == null) return;
            _freeRoads = 0;
        }
        if (!_devPlayed)
        {
            if (pl.Dev.Contains(0) && _rng.Next(2) == 0) { PlayDev(p, 0, 0, 0); return; }
            if (pl.Dev.Contains(4)) { PlayDev(p, 4, Weakest(pl), 0); return; }
            if (pl.Dev.Contains(3)) { int a = Weakest(pl); PlayDev(p, 3, a, Weakest(pl, a)); return; }
            if (pl.Dev.Contains(2) && pl.Roads < 13 && BestRoad(p) >= 0) { PlayDev(p, 2, 0, 0); return; }
        }
        if (pl.Cities < 4 && Afford(pl, CityCost))
        {
            int best = -1; double bs = -1;
            for (int v = 0; v < 54; v++) if (_vOwner[v] == p && _vLvl[v] == 1 && VScore(v) > bs) { bs = VScore(v); best = v; }
            if (best >= 0 && PlaceCity(p, best) == null) return;
        }
        int spot = pl.Settles < 5 ? BestSettle(p, false) : -1;
        if (spot >= 0 && Afford(pl, SettleCost) && PlaceSettle(p, spot) == null) return;
        if (_deck.Count > 0 && Afford(pl, DevCost) && _rng.NextDouble() < 0.7 && BuyDev(p) == null) return;
        if (pl.Roads < 15 && Afford(pl, RoadCost) && (spot < 0 || pl.Cards > 7))
        {
            int e = BestRoad(p);
            if (e >= 0 && PlaceRoad(p, e) == null) return;
        }
        // bank trade toward the next thing it wants to build
        if (_botTrades < 3)
        {
            var need = spot >= 0 ? SettleCost : pl.Cities < 4 ? CityCost : DevCost;
            int miss = Enumerable.Range(0, 5).FirstOrDefault(r => pl.Hand[r] < need[r], -1);
            if (miss >= 0)
                for (int r = 0; r < 5; r++)
                    if (r != miss && pl.Hand[r] - need[r] >= Rate(p, r) && Bank(p, r, miss) == null) { _botTrades++; return; }
        }
        EndTurn(p);
    }

    // ---------------- per-viewer state ----------------

    byte[] Snapshot(int v)
    {
        var sCand = new List<int>(); var cCand = new List<int>(); var rCand = new List<int>();
        bool active = v < 4 && v == _cur;
        if (active && _ph == Ph.Setup)
        {
            if (!_needRoad) { for (int i = 0; i < 54; i++) if (VFree(i)) sCand.Add(i); }
            else for (int e = 0; e < 72; e++) if (_eOwner[e] < 0 && Geo.E[e].Contains(_lastSettle)) rCand.Add(e);
        }
        else if (active && _ph == Ph.Play && _sub == Sub.Main)
        {
            var pl = P[v];
            if (pl.Settles < 5 && Afford(pl, SettleCost)) for (int i = 0; i < 54; i++) if (CanSettleAt(v, i, false)) sCand.Add(i);
            if (pl.Cities < 4 && Afford(pl, CityCost)) for (int i = 0; i < 54; i++) if (_vOwner[i] == v && _vLvl[i] == 1) cCand.Add(i);
            if (pl.Roads < 15 && (_freeRoads > 0 || Afford(pl, RoadCost))) for (int e = 0; e < 72; e++) if (CanRoadAt(v, e)) rCand.Add(e);
        }
        int[] DevCounts(List<int> l) => Enumerable.Range(0, 5).Select(k => l.Count(x => x == k)).ToArray();
        var me = v < 4 ? P[v] : null;

        return Json(new
        {
            t = "st",
            ph = (int)_ph,
            sub = (int)_sub,
            you = v,
            cur = _cur,
            solo = _solo,
            dice = new[] { _d1, _d2 }, rollSeq = _rollSeq, rollBy = _rollBy,
            hexRes = _hexRes,
            hexNum = _hexNum,
            robber = _robber,
            portType = _portType,
            vOwner = _vOwner,
            vLvl = _vLvl,
            eOwner = _eOwner,
            players = P.Select((s, i) => new
            {
                name = s.Name, bot = s.Bot, on = s.Taken,
                cards = s.Cards, dev = s.Dev.Count + s.DevNew.Count, knights = s.Knights,
                road = s.LongLen, vp = Vp(i, false),
                longest = _longHolder == i, army = _armyHolder == i,
                disc = _discard[i]
            }),
            needRoad = _needRoad,
            hand = me?.Hand,
            devs = me != null ? DevCounts(me.Dev) : null,
            devNew = me != null ? DevCounts(me.DevNew) : null,
            myVp = me != null ? Vp(v, true) : 0,
            rates = me != null ? Enumerable.Range(0, 5).Select(r => Rate(v, r)).ToArray() : null,
            canSettle = sCand, canCity = cCand, canRoad = rCand,
            freeRoads = _freeRoads,
            devPlayed = _devPlayed,
            discardNeed = v < 4 && _ph == Ph.Play && _sub == Sub.Discard ? _discard[v] : 0,
            offer = _offer == null ? null : new { from = _offer.From, give = _offer.Give, get = _offer.Get },
            deck = _deck.Count,
            winner = _winner,
            log = _log.TakeLast(14),
            chat = _solo ? null : _chat.Select(x => new { n = x.N, m = x.M, s = x.Seat })
        });
    }
}
