using System.Net.WebSockets;
using System.Text.Json;
using TichuGame;   // reuses TClient (per-connection send queue)

namespace CatanEP;

// ===========================================================================
// Catan: Explorers & Pirates - server side (simplified but playable).
//
//  * Board: 91 hexes (radius 5). Rings 0-2 = the HOME ISLAND (19 land hexes, revealed),
//    ring 3 = open sea (revealed), rings 4-5 = 54 HIDDEN tiles (sea / land / gold / fish /
//    spice island / pirate lair) that are flipped face-up when a ship sails next to them.
//  * Ships live on SEA HEXES (one ship per hex), move up to 4 hex-steps per turn and carry
//    one cargo token (settler, crew, fish or spice).
//  * Buildings live on hex corners (vertices), roads on hex sides (edges) - as in base Catan.
//  * Server is authoritative: every client message is validated; nothing here throws on bad input.
//
// Resource indexes: 0 lumber, 1 brick, 2 wool, 3 grain, 4 ore.
// ===========================================================================

// ---------------------------------------------------------------------------
// Static board geometry: 91 pointy-top hexes, their corners (vertices) and sides (edges)
// ---------------------------------------------------------------------------
static class EpGeo
{
    public const int Radius = 5;                    // board radius in hexes
    public static readonly (int Q, int R)[] HexQR;  // axial coordinates of every hex
    public static readonly (double X, double Y)[] HexC; // hex centres (unit hex size = 1)
    public static readonly int[] Ring;              // distance of each hex from the centre
    public static readonly int[][] HexV;            // hex -> its 6 vertex ids
    public static readonly int[][] HexAdj;          // hex -> neighbouring hexes
    public static readonly (double X, double Y)[] V;// vertex positions
    public static readonly int[][] E;               // edge -> [a, b] vertices
    public static readonly int[][] VEdges, VNbr, VHexes, EHexes; // adjacency lists
    public static readonly int[] Home;              // the 19 home-island hexes (ring <= 2)

    static EpGeo()
    {
        // 1. enumerate the hexes of a radius-5 hexagon in axial coordinates
        var hexes = new List<(int, int)>();
        for (int r = -Radius; r <= Radius; r++)
            for (int q = -Radius; q <= Radius; q++)
                if (Math.Abs(q + r) <= Radius) hexes.Add((q, r));
        HexQR = hexes.ToArray();
        int H = HexQR.Length;
        HexC = new (double, double)[H];
        Ring = new int[H];
        HexV = new int[H][];

        // 2. corners: neighbouring hexes share corners, so de-duplicate by rounded position
        var vIdx = new Dictionary<(int, int), int>();
        var vs = new List<(double, double)>();
        for (int h = 0; h < H; h++)
        {
            var (q, r) = HexQR[h];
            double cx = Math.Sqrt(3) * (q + r / 2.0), cy = 1.5 * r;
            HexC[h] = (cx, cy);
            Ring[h] = Math.Max(Math.Abs(q), Math.Max(Math.Abs(r), Math.Abs(q + r)));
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

        // 3. sides (edges) between consecutive corners of each hex, again de-duplicated
        var eIdx = new Dictionary<(int, int), int>();
        var es = new List<int[]>();
        var eh = new List<List<int>>();
        for (int h = 0; h < H; h++)
            for (int k = 0; k < 6; k++)
            {
                int a = HexV[h][k], b = HexV[h][(k + 1) % 6];
                var key = (Math.Min(a, b), Math.Max(a, b));
                if (!eIdx.TryGetValue(key, out int id)) { id = es.Count; eIdx[key] = id; es.Add(new[] { key.Item1, key.Item2 }); eh.Add(new List<int>()); }
                eh[id].Add(h);
            }
        E = es.ToArray();
        EHexes = eh.Select(l => l.ToArray()).ToArray();

        // 4. adjacency lists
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
        Home = Enumerable.Range(0, H).Where(h => Ring[h] <= 2).ToArray();
    }
}

// A seat at the table (human or bot) with its resources, units and mission progress
sealed class EpPl
{
    public string Name = "";
    public TClient? C;
    public bool Taken, Bot;
    public int[] Hand = new int[5];       // lumber, brick, wool, grain, ore
    public int Gold, Settlers, Crews;     // gold coins and the settler / crew units waiting in the harbour
    public int Settles, Cities, Harbours, Roads;
    public int Fish, Spice, Lairs;        // mission progress: fish delivered, spice delivered, lairs destroyed
    public int Cards => Hand.Sum();
    public void ResetGame() { Hand = new int[5]; Gold = Settlers = Crews = Settles = Cities = Harbours = Roads = Fish = Spice = Lairs = 0; }
}

// A ship: sits on one sea hex. Cargo: 0 none, 1 settler, 2 crew, 3 fish, 4 spice.
sealed class EpShip
{
    public int Id, Owner, Hex, Cargo, Used;   // Used = steps already sailed this turn (max 4)
    public bool Attacked;                      // a crew may attack only once per turn per ship
}

// One Explorers & Pirates table: 4 seats (humans and/or bots). Solo tables are private (you + 3 bots).
sealed class ExplorersPiratesTable
{
    enum Ph { Lobby, Setup, Play, Over }
    enum Sub { Roll, Main, Discard, Robber }   // Robber = move the pirate token
    record ChatLine(string N, string M, int Seat);

    // hex kinds (Hid = still face down)
    const int Hid = -1, Sea = 0, Land = 1, GoldK = 2, FishK = 3, SpiceK = 4, LairK = 5, Desert = 6, Ruins = 7;
    const int MaxShips = 5, MaxMove = 4, WinVp = 10;

    static readonly int[] RoadCost = { 1, 1, 0, 0, 0 }, SettleCost = { 1, 1, 1, 1, 0 }, CityCost = { 0, 0, 0, 2, 3 },
        ShipCost = { 1, 0, 1, 0, 0 }, SettlerCost = { 1, 0, 1, 1, 0 }, CrewCost = { 0, 0, 1, 0, 1 };

    readonly object _lock = new();
    int _rollSeq, _rollBy;   // counts dice rolls (and who rolled) so clients can announce every roll, even two identical ones in a row
    readonly EpPl[] P = { new(), new(), new(), new() };
    readonly List<TClient> _spec = new();
    readonly bool _solo;
    readonly Random _rng = new();
    readonly List<string> _log = new();
    readonly List<ChatLine> _chat = new();

    Ph _ph = Ph.Lobby;
    Sub _sub = Sub.Roll;
    readonly int NH = EpGeo.HexQR.Length, NV = EpGeo.V.Length, NE = EpGeo.E.Length;
    readonly int[] _kind, _res, _num, _stock;   // per hex: true kind, resource, dice number, stock (fish/spice left, lair strength)
    readonly bool[] _rev;                       // per hex: face up?
    int _pirate;                                // hex holding the pirate/robber token
    readonly int[] _vOwner, _vLvl, _eOwner;     // vertex owner / level (1 settlement, 2 city, 3 harbour settlement), edge owner
    readonly List<EpShip> _ships = new();
    int _cur, _setupStep, _lastSettle = -1, _d1, _d2, _winner = -1, _botActs, _botTrades, _round;
    bool _needRoad;
    readonly int[] _discard = new int[4];
    readonly HashSet<int> _botIdle = new();     // ships a bot has nothing more to do with this turn
    readonly HashSet<int> _botNoLoad = new();   // ships a bot unloaded / dumped this turn (so it does not reload them in a loop)

    public ExplorersPiratesTable(bool solo)
    {
        _solo = solo;
        _kind = new int[NH]; _res = new int[NH]; _num = new int[NH]; _stock = new int[NH]; _rev = new bool[NH];
        _vOwner = new int[NV]; _vLvl = new int[NV]; _eOwner = new int[NE];
        ClearBoard();
    }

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

    // Bot / timer loop: one bot action per tick, so bot turns are visible to humans
    public async Task RunAsync(CancellationToken ct)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(350));
            while (await timer.WaitForNextTickAsync(ct))
                lock (_lock)
                {
                    try { if (Tick()) Broadcast(); }
                    catch (Exception ex) { Console.WriteLine("EP tick error: " + ex); }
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

    // Fixed geometry, sent once per connection
    static byte[] GeoMessage() => Json(new
    {
        t = "geo",
        v = EpGeo.V.Select(p => new[] { Math.Round(p.X, 3), Math.Round(p.Y, 3) }),
        e = EpGeo.E,
        hexes = Enumerable.Range(0, EpGeo.HexQR.Length).Select(h => new { v = EpGeo.HexV[h], x = Math.Round(EpGeo.HexC[h].X, 3), y = Math.Round(EpGeo.HexC[h].Y, 3), ring = EpGeo.Ring[h] })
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
        if (m.ValueKind != JsonValueKind.Object) return;
        var type = Str(m, "t");
        lock (_lock)
        {
            try
            {
                if (type == "join") Join(c, m);
                else if (c.Seat != -1) Handle(c, type, m);
                Broadcast();
            }
            catch (Exception ex) { Console.WriteLine("EP message error: " + ex); }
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
                if (_ph == Ph.Play && _sub == Sub.Discard && _discard[seat] > 0) { AutoDiscard(seat); if (_discard.All(d => d == 0)) _sub = Sub.Robber; }
            }
            else { s.Taken = false; s.Name = ""; s.Bot = false; }
            if (P.All(x => x.C == null)) ResetAll();
            Broadcast();
        }
    }

    void ResetAll()
    {
        _ph = Ph.Lobby; _winner = -1;
        for (int i = 0; i < 4; i++) P[i] = new EpPl();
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
        Array.Fill(_kind, Sea); Array.Clear(_res); Array.Clear(_num); Array.Clear(_stock); Array.Clear(_rev);
        _ships.Clear(); _botIdle.Clear(); _botNoLoad.Clear();
        _pirate = 0;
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
                    for (int i = 0; i < 4; i++) { if (P[i].Bot) P[i] = new EpPl(); else P[i].ResetGame(); }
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
            case "pirate": err = MovePirate(me, Int(m, "h")); break;
            case "discard": err = DoDiscard(me, Ints(m, "cards")); break;
            case "bank": err = Bank(me, Int(m, "give"), Int(m, "get")); break;
            case "gold": err = GoldTrade(me, Int(m, "get")); break;
            case "buyship": err = BuyShip(me, Int(m, "h")); break;
            case "unit": err = BuyUnit(me, Str(m, "k")); break;
            case "sail": err = Sail(me, Int(m, "ship"), Int(m, "to")); break;
            case "load": err = Load(me, Int(m, "ship"), Str(m, "what")); break;
            case "found": err = Found(me, Int(m, "ship"), Int(m, "v")); break;
            case "deliver": err = Deliver(me, Int(m, "ship")); break;
            case "unload": err = Unload(me, Int(m, "ship")); break;
            case "dump": err = Dump(me, Int(m, "ship")); break;
            case "attack": err = Attack(me, Int(m, "ship"), Int(m, "h")); break;
        }
        if (err != null) Err(c, err); else CheckWin();
    }

    void Log(string s) { _log.Add(s); if (_log.Count > 40) _log.RemoveAt(0); }

    // ---------------- board helpers ----------------

    static bool IsSeaKind(int k) => k == Sea || k == FishK;
    static bool IsLandKind(int k) => k == Land || k == GoldK || k == SpiceK || k == LairK || k == Desert || k == Ruins;
    bool IsSea(int h) => _rev[h] && IsSeaKind(_kind[h]);
    bool IsLand(int h) => _rev[h] && IsLandKind(_kind[h]);
    bool Occupied(int h) => _ships.Any(s => s.Hex == h);
    bool NearPirate(int h) => h == _pirate || EpGeo.HexAdj[_pirate].Contains(h);  // pirate hex and its neighbours stop ships
    static int Pips(int n) => n <= 0 ? 0 : 6 - Math.Abs(7 - n);

    // a corner touches at least one face-up land hex (needed for any building)
    bool LandV(int v) => EpGeo.VHexes[v].Any(IsLand);
    // a corner touches a face-up sea hex (a "coastal" corner where ships can dock)
    bool CoastalV(int v) => EpGeo.VHexes[v].Any(IsSea);
    bool HomeV(int v) => EpGeo.VHexes[v].Any(h => EpGeo.Ring[h] <= 2);
    // distance rule: nobody on this corner or on a directly connected corner
    bool VFree(int v) => _vOwner[v] < 0 && EpGeo.VNbr[v].All(n => _vOwner[n] < 0);
    bool HasCoastal(int p) { for (int v = 0; v < NV; v++) if (_vOwner[v] == p && CoastalV(v)) return true; return false; }

    // Settlement spot: setup = free home-island corner (the 2nd must be coastal if none yet); play = connected by one of my roads
    bool CanSettleAt(int p, int v, bool setup)
    {
        if (!VFree(v) || !LandV(v)) return false;
        if (setup)
        {
            if (!HomeV(v)) return false;
            if (_setupStep >= 4 && !HasCoastal(p) && !CoastalV(v)) return false;
            return true;
        }
        return EpGeo.VEdges[v].Any(e => _eOwner[e] == p);
    }

    // Roads only on sides that touch face-up land (never across open sea)
    bool LandE(int e) => EpGeo.EHexes[e].Any(IsLand);

    bool CanRoadAt(int p, int e)
    {
        if (_eOwner[e] >= 0 || !LandE(e)) return false;
        foreach (var v in EpGeo.E[e])
        {
            if (_vOwner[v] == p) return true;
            if (_vOwner[v] >= 0) continue;           // an opponent's building blocks the connection
            if (EpGeo.VEdges[v].Any(x => x != e && _eOwner[x] == p)) return true;
        }
        return false;
    }

    // A ship on sea hex h can dock if one of the player's buildings touches that hex
    bool Dock(int p, int h) => EpGeo.HexV[h].Any(v => _vOwner[v] == p);

    static bool Afford(EpPl p, int[] cost) { for (int i = 0; i < 5; i++) if (p.Hand[i] < cost[i]) return false; return true; }
    static void Pay(EpPl p, int[] cost) { for (int i = 0; i < 5; i++) p.Hand[i] -= cost[i]; }

    string? Turn(int me, Sub s) =>
        _ph != Ph.Play ? "The game hasn't started." :
        me != _cur ? "It isn't your turn." :
        _sub != s ? "You can't do that right now." : null;

    // ---------------- game flow ----------------

    void StartGame()
    {
        for (int i = 0; i < 4; i++)
            if (!P[i].Taken) { P[i] = new EpPl { Taken = true, Bot = true, Name = "Bot " + (i + 1) }; }
            else P[i].ResetGame();
        ClearBoard();
        GenBoard();
        _log.Clear();
        _setupStep = 0; _cur = 0; _needRoad = false; _lastSettle = -1; _winner = -1; _botTrades = 0; _round = 0;
        _ph = Ph.Setup;
        Log("The game begins. Place your first settlement on the home island.");
    }

    static void Shuffle<T>(List<T> l, Random rng) { for (int i = l.Count - 1; i > 0; i--) { int j = rng.Next(i + 1); (l[i], l[j]) = (l[j], l[i]); } }

    // Builds the randomised map: revealed home island + sea ring, face-down outer rings
    void GenBoard()
    {
        // --- home island (rings 0-2): 18 producing hexes + 1 desert, 6/8 never adjacent ---
        var home = EpGeo.Home;
        var res = new List<int>();
        int[] counts = { 4, 3, 4, 4, 3 };
        for (int r = 0; r < 5; r++) for (int k = 0; k < counts[r]; k++) res.Add(r);
        res.Add(-1);
        int[] nums = { 2, 3, 3, 4, 4, 5, 5, 6, 6, 8, 8, 9, 9, 10, 10, 11, 11, 12 };
        var hn = new Dictionary<int, int>();
        for (int attempt = 0; attempt < 200; attempt++)
        {
            Shuffle(res, _rng);
            var ns = nums.OrderBy(_ => _rng.Next()).ToList();
            int k = 0; hn.Clear();
            for (int i = 0; i < home.Length; i++) hn[home[i]] = res[i] < 0 ? 0 : ns[k++];
            bool ok = true;
            foreach (var h in home)
                if (hn[h] == 6 || hn[h] == 8)
                    foreach (var o in EpGeo.HexAdj[h]) if (hn.TryGetValue(o, out var on) && (on == 6 || on == 8)) { ok = false; break; }
            if (ok) break;
        }
        for (int i = 0; i < home.Length; i++)
        {
            int h = home[i];
            _rev[h] = true; _res[h] = res[i]; _num[h] = hn[h];
            _kind[h] = res[i] < 0 ? Desert : Land;
            if (res[i] < 0) _pirate = h;
        }
        // --- ring 3: revealed open sea around the island, where the first ships start ---
        for (int h = 0; h < NH; h++) if (EpGeo.Ring[h] == 3) { _rev[h] = true; _kind[h] = Sea; _res[h] = -1; }

        // --- rings 4-5: the unexplored tiles (54): 24 sea, 15 land, 4 gold, 5 fish shoals, 2 spice islands, 4 pirate lairs ---
        var numPool = new List<int>();
        for (int c = 0; c < 3; c++) numPool.AddRange(new[] { 2, 3, 4, 5, 6, 8, 9, 10, 11, 12 });
        Shuffle(numPool, _rng);
        int ni = 0;
        var tiles = new List<(int k, int res, int num, int stock)>();
        for (int i = 0; i < 24; i++) tiles.Add((Sea, -1, 0, 0));
        for (int i = 0; i < 15; i++) tiles.Add((Land, i % 5, numPool[ni++], 0));
        for (int i = 0; i < 4; i++) tiles.Add((GoldK, -1, numPool[ni++], 0));
        for (int i = 0; i < 5; i++) tiles.Add((FishK, -1, 0, 3));
        for (int i = 0; i < 2; i++) tiles.Add((SpiceK, -1, 0, 2));
        for (int i = 0; i < 4; i++) tiles.Add((LairK, -1, numPool[ni++], 3));
        var hidden = Enumerable.Range(0, NH).Where(h => EpGeo.Ring[h] >= 4).OrderBy(h => EpGeo.Ring[h]).ToList();
        int ring4 = hidden.Count(h => EpGeo.Ring[h] == 4);
        // shuffle until ring 4 (first thing ships meet) has a fair mix of sea and productive land
        for (int attempt = 0; attempt < 500; attempt++)
        {
            Shuffle(tiles, _rng);
            int land = 0, sea = 0;
            for (int i = 0; i < ring4; i++) { if (tiles[i].k == Land || tiles[i].k == GoldK) land++; if (tiles[i].k == Sea) sea++; }
            if (land >= 6 && land <= 11 && sea >= 8) break;
        }
        for (int i = 0; i < hidden.Count; i++)
        {
            int h = hidden[i]; var t = tiles[i];
            _kind[h] = t.k; _res[h] = t.res; _num[h] = t.num; _stock[h] = t.stock; _rev[h] = false;
        }
    }

    int SetupPlayer(int step) => step < 4 ? step : 7 - step;   // snake order 0,1,2,3,3,2,1,0

    string? PlaceSettle(int p, int v)
    {
        if (v < 0 || v >= NV) return "Invalid spot.";
        var pl = P[p];
        if (_ph == Ph.Setup)
        {
            if (p != _cur || _needRoad) return "It isn't your turn to place a settlement.";
            if (!CanSettleAt(p, v, true)) return _setupStep >= 4 && !HasCoastal(p) ? "Your second settlement must touch the sea." : "You can't build a settlement there.";
            _vOwner[v] = p; _vLvl[v] = 1; pl.Settles++;
            if (_setupStep >= 4)   // second settlement pays out its adjacent resources
                foreach (var h in EpGeo.VHexes[v]) if (_rev[h] && _kind[h] == Land) pl.Hand[_res[h]]++;
            _lastSettle = v; _needRoad = true;
            return null;
        }
        var e = Turn(p, Sub.Main); if (e != null) return e;
        if (pl.Settles >= 5) return "No settlements left.";
        if (!Afford(pl, SettleCost)) return "You can't afford a settlement.";
        if (!CanSettleAt(p, v, false)) return "You can't build a settlement there.";
        Pay(pl, SettleCost); _vOwner[v] = p; _vLvl[v] = 1; pl.Settles++;
        Log($"{pl.Name} built a settlement.");
        return null;
    }

    string? PlaceCity(int p, int v)
    {
        var e = Turn(p, Sub.Main); if (e != null) return e;
        var pl = P[p];
        if (v < 0 || v >= NV || _vOwner[v] != p || _vLvl[v] != 1) return "You need one of your settlements there.";
        if (pl.Cities >= 4) return "No cities left.";
        if (!Afford(pl, CityCost)) return "You can't afford a city.";
        Pay(pl, CityCost); _vLvl[v] = 2; pl.Settles--; pl.Cities++;
        Log($"{pl.Name} upgraded to a city.");
        return null;
    }

    string? PlaceRoad(int p, int ed)
    {
        if (ed < 0 || ed >= NE) return "Invalid spot.";
        var pl = P[p];
        if (_ph == Ph.Setup)
        {
            if (p != _cur || !_needRoad) return "It isn't your turn to place a road.";
            if (_eOwner[ed] >= 0 || !LandE(ed) || !EpGeo.E[ed].Contains(_lastSettle)) return "Place the road next to your new settlement.";
            _eOwner[ed] = p; pl.Roads++; _needRoad = false;
            _setupStep++;
            if (_setupStep >= 8) FinishSetup();
            else _cur = SetupPlayer(_setupStep);
            return null;
        }
        var e = Turn(p, Sub.Main); if (e != null) return e;
        if (pl.Roads >= 15) return "No roads left.";
        if (!CanRoadAt(p, ed)) return "You can't build a road there.";
        if (!Afford(pl, RoadCost)) return "You can't afford a road.";
        Pay(pl, RoadCost);
        _eOwner[ed] = p; pl.Roads++;
        Log($"{pl.Name} built a road.");
        return null;
    }

    // After the 8 setup placements every player receives one free ship next to a coastal building
    void FinishSetup()
    {
        for (int p = 0; p < 4; p++)
        {
            var spots = ShipSpots(p);
            if (spots.Count > 0) _ships.Add(new EpShip { Id = _ships.Count, Owner = p, Hex = spots[_rng.Next(spots.Count)] });
        }
        _ph = Ph.Play; _cur = 0; _sub = Sub.Roll; _botActs = 0; _botIdle.Clear();
        Log("Setup done - every player got a free ship. " + P[0].Name + " rolls first.");
    }

    // sea hexes where a new ship could be launched by player p (free, face-up, touching a building of p)
    List<int> ShipSpots(int p)
    {
        var l = new List<int>();
        for (int h = 0; h < NH; h++)
            if (IsSea(h) && h != _pirate && !Occupied(h) && Dock(p, h)) l.Add(h);
        return l;
    }

    string? Roll(int p)
    {
        var e = Turn(p, Sub.Roll); if (e != null) return e;
        _d1 = _rng.Next(1, 7); _d2 = _rng.Next(1, 7); _rollSeq++; _rollBy = p;
        int n = _d1 + _d2;
        Log($"{P[p].Name} rolled {n}.");
        if (n == 7)
        {
            for (int i = 0; i < 4; i++) _discard[i] = P[i].Cards > 7 ? P[i].Cards / 2 : 0;
            for (int i = 0; i < 4; i++) if (_discard[i] > 0 && P[i].C == null) AutoDiscard(i);
            _sub = _discard.Any(d => d > 0) ? Sub.Discard : Sub.Robber;
        }
        else
        {
            for (int h = 0; h < NH; h++)
            {
                if (!_rev[h] || _num[h] != n) continue;
                if (_kind[h] == Land && h != _pirate)           // normal production (blocked by the pirate token)
                {
                    foreach (var v in EpGeo.HexV[h]) if (_vOwner[v] >= 0) P[_vOwner[v]].Hand[_res[h]] += _vLvl[v] == 2 ? 2 : 1;
                }
                else if (_kind[h] == GoldK && h != _pirate)     // gold fields pay 2 gold per building (4 for cities)
                {
                    foreach (var v in EpGeo.HexV[h]) if (_vOwner[v] >= 0) P[_vOwner[v]].Gold += _vLvl[v] == 2 ? 4 : 2;
                }
                else if (_kind[h] == LairK && _stock[h] > 0)    // a lair raids: ships next to it lose their cargo
                {
                    foreach (var s in _ships)
                        if (s.Cargo != 0 && EpGeo.HexAdj[h].Contains(s.Hex)) { s.Cargo = 0; Log($"Pirates from a lair raided {P[s.Owner].Name}'s ship and took its cargo!"); }
                }
            }
            _sub = Sub.Main;
        }
        _botActs = 0;
        return null;
    }

    void AutoDiscard(int i)
    {
        int need = _discard[i];
        while (need-- > 0)
        {
            var have = Enumerable.Range(0, 5).Where(r => P[i].Hand[r] > 0).ToList();
            if (have.Count == 0) break;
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

    // The pirate token replaces the robber: on a land hex it blocks production and steals a card
    // from a neighbouring owner; on a sea hex it captures the ship there (cargo lost, a card stolen).
    string? MovePirate(int p, int h)
    {
        var e = Turn(p, Sub.Robber); if (e != null) return e;
        if (h < 0 || h >= NH || !_rev[h] || h == _pirate) return "Move the pirate to a different face-up hex.";
        _pirate = h;
        var victims = new List<int>();
        if (IsLand(h)) victims.AddRange(EpGeo.HexV[h].Select(v => _vOwner[v]).Where(o => o >= 0 && o != p && P[o].Cards > 0));
        else
            foreach (var s in _ships.Where(s => s.Hex == h))
            {
                s.Cargo = 0;
                if (s.Owner != p && P[s.Owner].Cards > 0) victims.Add(s.Owner);
            }
        victims = victims.Distinct().ToList();
        if (victims.Count > 0)
        {
            int vic = victims[_rng.Next(victims.Count)];
            var cards = Enumerable.Range(0, 5).SelectMany(r => Enumerable.Repeat(r, P[vic].Hand[r])).ToList();
            int card = cards[_rng.Next(cards.Count)];
            P[vic].Hand[card]--; P[p].Hand[card]++;
            Log($"{P[p].Name} moved the pirate and stole a card from {P[vic].Name}.");
        }
        else Log($"{P[p].Name} moved the pirate.");
        _sub = Sub.Main;
        return null;
    }

    string? EndTurn(int p)
    {
        var e = Turn(p, Sub.Main); if (e != null) return e;
        _botTrades = 0; _botActs = 0; _botIdle.Clear(); _botNoLoad.Clear();
        foreach (var s in _ships) { s.Used = 0; s.Attacked = false; }   // fresh movement for everyone
        _cur = (_cur + 1) % 4; _sub = Sub.Roll;
        if (_cur == 0) _round++;
        return null;
    }

    int Rate(int p, int give)
    {
        // owning a harbour settlement gives a 3:1 bank rate, otherwise 4:1
        for (int v = 0; v < NV; v++) if (_vOwner[v] == p && _vLvl[v] == 3) return 3;
        return 4;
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

    // 2 gold buy any 1 resource
    string? GoldTrade(int p, int get)
    {
        var e = Turn(p, Sub.Main); if (e != null) return e;
        if (get < 0 || get > 4) return "Choose a resource.";
        if (P[p].Gold < 2) return "You need 2 gold.";
        P[p].Gold -= 2; P[p].Hand[get]++;
        Log($"{P[p].Name} exchanged 2 gold for a resource.");
        return null;
    }

    // ---------------- ships, units, missions ----------------

    string? BuyShip(int p, int h)
    {
        var e = Turn(p, Sub.Main); if (e != null) return e;
        if (_ships.Count(s => s.Owner == p) >= MaxShips) return "You have no ships left.";
        if (!Afford(P[p], ShipCost)) return "You can't afford a ship.";
        if (h < 0 || h >= NH || !ShipSpots(p).Contains(h)) return "Ships are launched into free sea next to your buildings.";
        Pay(P[p], ShipCost);
        _ships.Add(new EpShip { Id = _ships.Count, Owner = p, Hex = h, Used = MaxMove });   // a new ship sails next turn
        Log($"{P[p].Name} built a ship.");
        return null;
    }

    int CargoCount(int p, int cargo) => _ships.Count(s => s.Owner == p && s.Cargo == cargo);

    string? BuyUnit(int p, string k)
    {
        var e = Turn(p, Sub.Main); if (e != null) return e;
        var pl = P[p];
        if (k == "settler")
        {
            if (pl.Settlers + CargoCount(p, 1) >= 3) return "You already have enough settlers.";
            if (pl.Harbours >= 4) return "You have no harbour settlements left.";
            if (!Afford(pl, SettlerCost)) return "You can't afford a settler.";
            Pay(pl, SettlerCost); pl.Settlers++;
            Log($"{pl.Name} recruited a settler.");
        }
        else if (k == "crew")
        {
            if (pl.Crews + CargoCount(p, 2) >= 3) return "You already have enough crews.";
            if (!Afford(pl, CrewCost)) return "You can't afford a crew.";
            Pay(pl, CrewCost); pl.Crews++;
            Log($"{pl.Name} hired a crew.");
        }
        else return "Unknown unit.";
        return null;
    }

    // Finds one of my ships, checking it is my turn in the main phase
    EpShip? MyShip(int p, int id, out string? err)
    {
        err = Turn(p, Sub.Main);
        if (err != null) return null;
        var s = id >= 0 && id < _ships.Count ? _ships[id] : null;
        if (s == null || s.Owner != p) { err = "That isn't your ship."; return null; }
        return s;
    }

    // Breadth-first search of where a ship can go this turn.
    // dist  = face-up free sea hexes reachable (cost in steps)
    // expl  = face-down hexes the ship could flip, mapped to the sea hex it flips them from
    // A hex next to the pirate stops the ship: it can enter it, but not sail on from it.
    void Reach(EpShip s, out Dictionary<int, int> dist, out Dictionary<int, int> expl)
    {
        var d = new Dictionary<int, int> { { s.Hex, 0 } };
        expl = new Dictionary<int, int>();
        int limit = MaxMove - s.Used;
        if (limit > 0)
        {
            var q = new Queue<int>(); q.Enqueue(s.Hex);
            while (q.Count > 0)
            {
                int x = q.Dequeue(); int dx = d[x];
                if (dx + 1 > limit) continue;
                bool stop = x != s.Hex && NearPirate(x);
                foreach (var n in EpGeo.HexAdj[x])
                {
                    if (!_rev[n]) { if (!expl.TryGetValue(n, out var from) || d[from] > dx) expl[n] = x; continue; }
                    if (stop || !IsSea(n) || n == _pirate || Occupied(n) || d.ContainsKey(n)) continue;
                    d[n] = dx + 1; q.Enqueue(n);
                }
            }
        }
        d.Remove(s.Hex);
        dist = d;
    }

    // Sail a ship to a free face-up sea hex (within its remaining steps) or flip a face-down hex next to it.
    string? Sail(int p, int id, int to)
    {
        var s = MyShip(p, id, out var err); if (s == null) return err;
        if (to < 0 || to >= NH) return "Invalid hex.";
        if (MaxMove - s.Used <= 0) return "That ship has no moves left this turn.";
        Reach(s, out var dist, out var expl);
        if (_rev[to])
        {
            if (!dist.TryGetValue(to, out int cost)) return "The ship can't reach that hex.";
            s.Hex = to; s.Used += cost;
            if (NearPirate(to)) { s.Used = MaxMove; Log($"{P[p].Name}'s ship was stopped by the pirate!"); }
            return null;
        }
        if (!expl.TryGetValue(to, out int from)) return "The ship can't reach that tile.";
        int c = from == s.Hex ? 0 : dist[from];
        s.Hex = from; s.Used += c + 1;                       // sailing there, plus one step to look at the tile
        Reveal(p, to);
        if (IsSea(to) && !Occupied(to)) { s.Hex = to; if (NearPirate(to)) s.Used = MaxMove; }   // open sea: the ship glides in
        return null;
    }

    // Turn a face-down tile face up and announce what was found
    void Reveal(int p, int h)
    {
        _rev[h] = true;
        string what = _kind[h] switch
        {
            Sea => "open sea",
            Land => $"a {new[] { "forest", "hill", "pasture", "field", "mountain" }[_res[h]]} island ({_num[h]})",
            GoldK => $"a gold field ({_num[h]})",
            FishK => "a fish shoal",
            SpiceK => "a spice island",
            LairK => $"a PIRATE LAIR ({_num[h]})",
            _ => "something"
        };
        Log($"{P[p].Name}'s ship discovered {what}.");
    }

    bool CanLoad(EpPl pl, EpShip s, string what)
    {
        if (s.Cargo != 0) return false;
        switch (what)
        {
            case "settler": return pl.Settlers > 0 && Dock(s.Owner, s.Hex);
            case "crew": return pl.Crews > 0 && Dock(s.Owner, s.Hex);
            case "fish": return _kind[s.Hex] == FishK && _stock[s.Hex] > 0;
            case "spice": return EpGeo.HexAdj[s.Hex].Any(h => _rev[h] && _kind[h] == SpiceK && _stock[h] > 0);
        }
        return false;
    }

    string? Load(int p, int id, string what)
    {
        var s = MyShip(p, id, out var err); if (s == null) return err;
        var pl = P[p];
        if (s.Cargo != 0) return "That ship is already carrying something.";
        if (!CanLoad(pl, s, what))
            return what switch
            {
                "settler" or "crew" => "Load settlers and crews at a harbour (ship next to your building) after hiring them.",
                "fish" => "There are no fish here.",
                "spice" => "No spice island with spices next to this ship.",
                _ => "Unknown cargo."
            };
        switch (what)
        {
            case "settler": pl.Settlers--; s.Cargo = 1; break;
            case "crew": pl.Crews--; s.Cargo = 2; break;
            case "fish":
                s.Cargo = 3; if (--_stock[s.Hex] <= 0) _kind[s.Hex] = Sea;   // empty shoal turns into plain sea
                break;
            case "spice":
                {
                    int h = EpGeo.HexAdj[s.Hex].First(x => _rev[x] && _kind[x] == SpiceK && _stock[x] > 0);
                    _stock[h]--; s.Cargo = 4; break;
                }
        }
        Log($"{pl.Name} loaded a {what}.");
        return null;
    }

    // Found a harbour settlement from a ship carrying a settler (1 VP, produces like a settlement, 3:1 bank)
    string? Found(int p, int id, int v)
    {
        var s = MyShip(p, id, out var err); if (s == null) return err;
        if (s.Cargo != 1) return "The ship isn't carrying a settler.";
        if (v < 0 || v >= NV || !EpGeo.HexV[s.Hex].Contains(v)) return "Pick a corner of the hex your ship is in.";
        if (!VFree(v) || !LandV(v)) return "You can't found a harbour settlement there.";
        if (P[p].Harbours >= 4) return "No harbour settlements left.";
        s.Cargo = 0; _vOwner[v] = p; _vLvl[v] = 3; P[p].Harbours++;
        Log($"{P[p].Name} founded a harbour settlement!");
        return null;
    }

    // Deliver fish (1 gold each; 3 fish = 1 VP, up to 2 VP) or spice (1 VP each) at a harbour
    string? Deliver(int p, int id)
    {
        var s = MyShip(p, id, out var err); if (s == null) return err;
        if (s.Cargo != 3 && s.Cargo != 4) return "The ship carries nothing to deliver.";
        if (!Dock(p, s.Hex)) return "Deliver at one of your harbours (ship next to your building).";
        if (s.Cargo == 3) { P[p].Fish++; P[p].Gold++; Log($"{P[p].Name} delivered a fish (+1 gold)."); }
        else { P[p].Spice++; Log($"{P[p].Name} delivered spice for Catan (+1 VP)!"); }
        s.Cargo = 0;
        return null;
    }

    // Unload a settler / crew back into the harbour supply
    string? Unload(int p, int id)
    {
        var s = MyShip(p, id, out var err); if (s == null) return err;
        if (s.Cargo != 1 && s.Cargo != 2) return "Nothing to unload.";
        if (!Dock(p, s.Hex)) return "Unload at one of your harbours.";
        if (s.Cargo == 1) P[p].Settlers++; else P[p].Crews++;
        s.Cargo = 0;
        return null;
    }

    // Throw cargo overboard (frees the ship when it is stuck)
    string? Dump(int p, int id)
    {
        var s = MyShip(p, id, out var err); if (s == null) return err;
        if (s.Cargo == 0) return "Nothing to dump.";
        s.Cargo = 0;
        return null;
    }

    int AdjacentLair(EpShip s, int want = -1)
    {
        foreach (var h in EpGeo.HexAdj[s.Hex])
            if (_rev[h] && _kind[h] == LairK && _stock[h] > 0 && (want < 0 || want == h)) return h;
        return -1;
    }

    // A crew attacks an adjacent pirate lair: d6, 3+ hits (lair loses 1 of 3 strength), 1-2 and the crew is lost.
    string? Attack(int p, int id, int want)
    {
        var s = MyShip(p, id, out var err); if (s == null) return err;
        if (s.Cargo != 2) return "Only a ship carrying a crew can attack.";
        if (s.Attacked) return "This crew already attacked this turn.";
        int lair = AdjacentLair(s, want);
        if (lair < 0) return "There is no pirate lair next to this ship.";
        s.Attacked = true;
        int d = _rng.Next(1, 7);
        if (d < 3) { s.Cargo = 0; Log($"{P[p].Name}'s crew attacked a lair and rolled {d}: the crew was lost!"); return null; }
        _stock[lair]--;
        if (_stock[lair] <= 0)
        {
            _kind[lair] = Ruins; _num[lair] = 0;
            P[p].Lairs++; P[p].Gold += 2;
            Log($"{P[p].Name}'s crew rolled {d} and DESTROYED a pirate lair! (+1 VP, +2 gold)");
        }
        else Log($"{P[p].Name}'s crew rolled {d}: the lair is weakened ({_stock[lair]} left).");
        return null;
    }

    // ---------------- scoring ----------------

    // buildings + the three missions (fish: 1 VP per 3 fish up to 2; spice: 1 VP each up to 3; lairs: 1 VP each)
    int Vp(int p)
    {
        var s = P[p];
        return s.Settles + 2 * s.Cities + s.Harbours + Math.Min(2, s.Fish / 3) + Math.Min(3, s.Spice) + s.Lairs;
    }

    void CheckWin()
    {
        if (_ph != Ph.Play || Vp(_cur) < WinVp) return;
        _ph = Ph.Over; _winner = _cur;
        Log($"{P[_cur].Name} wins with {Vp(_cur)} victory points!");
    }

    // ---------------- computer players ----------------

    bool Tick()
    {
        if (_ph != Ph.Setup && _ph != Ph.Play) return false;
        if (!P[_cur].Bot) return false;
        BotStep();
        return true;
    }

    double VScore(int v)
    {
        double s = 0; var kinds = new HashSet<int>();
        foreach (var h in EpGeo.VHexes[v])
            if (_rev[h] && (_kind[h] == Land || _kind[h] == GoldK)) { s += Pips(_num[h]); if (_kind[h] == Land) kinds.Add(_res[h]); else s += 1; }
        s += kinds.Count * 1.5;
        if (CoastalV(v)) s += 1.5;
        return s;
    }

    int BestRoad(int p, int onlyAround = -1)
    {
        int best = -1; double bs = -1;
        for (int e = 0; e < NE; e++)
        {
            if (onlyAround >= 0 ? (_eOwner[e] >= 0 || !LandE(e) || !EpGeo.E[e].Contains(onlyAround)) : !CanRoadAt(p, e)) continue;
            double s = _rng.NextDouble();
            foreach (var v in EpGeo.E[e]) if (v != onlyAround && _vOwner[v] < 0 && VFree(v) && LandV(v)) s += VScore(v);
            if (s > bs) { bs = s; best = e; }
        }
        return best;
    }

    int BestSettle(int p, bool setup)
    {
        int best = -1; double bs = -1;
        for (int v = 0; v < NV; v++)
            if (CanSettleAt(p, v, setup)) { double s = VScore(v) + _rng.NextDouble(); if (s > bs) { bs = s; best = v; } }
        return best;
    }

    int Weakest(EpPl pl, int skip = -1)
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
            if (!_needRoad) { if (PlaceSettle(p, BestSettle(p, true)) != null) Console.WriteLine("EP bot setup: no settlement spot"); }
            else PlaceRoad(p, BestRoad(p, _lastSettle));
            return;
        }
        switch (_sub)
        {
            case Sub.Roll: Roll(p); break;
            case Sub.Robber: BotPirate(p); break;
            case Sub.Main: BotMain(p); break;
        }
        CheckWin();
    }

    // Pirate: hit the opponent with the most to lose (land production or a loaded ship)
    void BotPirate(int p)
    {
        int best = -1; double bs = double.MinValue;
        for (int h = 0; h < NH; h++)
        {
            if (!_rev[h] || h == _pirate) continue;
            double s = _rng.NextDouble();
            if (IsLand(h))
            {
                foreach (var v in EpGeo.HexV[h])
                {
                    if (_vOwner[v] < 0) continue;
                    double w = Pips(_num[h]) * (_vLvl[v] == 2 ? 2 : 1);
                    s += _vOwner[v] == p ? -2 * w : w;
                }
            }
            else
                foreach (var sh in _ships.Where(x => x.Hex == h))
                    s += sh.Owner == p ? -6 : 2 + (sh.Cargo != 0 ? 4 : 0);
            if (s > bs) { bs = s; best = h; }
        }
        if (best < 0 || MovePirate(p, best) != null)
        {
            // fallback so a bot can never get stuck: any other face-up hex
            int any = Enumerable.Range(0, NH).FirstOrDefault(h => _rev[h] && h != _pirate, -1);
            if (any >= 0) MovePirate(p, any); else _sub = Sub.Main;
        }
    }

    // --- bot ship helpers ---

    // Shortest path (list of hexes starting at the ship) to the nearest hex satisfying goal; ignores the step limit
    List<int>? PathTo(EpShip s, Func<int, bool> goal)
    {
        var prev = new Dictionary<int, int> { { s.Hex, -1 } };
        var q = new Queue<int>(); q.Enqueue(s.Hex);
        while (q.Count > 0)
        {
            int x = q.Dequeue();
            if (goal(x))
            {
                var path = new List<int>();
                for (int c = x; c != -1; c = prev[c]) path.Add(c);
                path.Reverse();
                return path;
            }
            if (x != s.Hex && NearPirate(x)) continue;
            foreach (var n in EpGeo.HexAdj[x])
                if (IsSea(n) && n != _pirate && !Occupied(n) && !prev.ContainsKey(n)) { prev[n] = x; q.Enqueue(n); }
        }
        return null;
    }

    // Sail as far as possible along the path to the nearest goal hex
    bool Go(int p, EpShip s, Func<int, bool> goal)
    {
        int left = MaxMove - s.Used;
        if (left <= 0) return false;
        var path = PathTo(s, goal);
        if (path == null || path.Count < 2) return false;
        return Sail(p, s.Id, path[Math.Min(left, path.Count - 1)]) == null;
    }

    bool Explore(int p, EpShip s)
    {
        if (MaxMove - s.Used <= 0) return false;
        bool Edge(int x) => IsSea(x) && EpGeo.HexAdj[x].Any(n => !_rev[n]);
        if (Edge(s.Hex))
        {
            var hid = EpGeo.HexAdj[s.Hex].Where(n => !_rev[n]).ToList();
            return Sail(p, s.Id, hid[_rng.Next(hid.Count)]) == null;
        }
        return Go(p, s, Edge);
    }

    double FoundScore(int v)
    {
        double sc = 0; var k = new HashSet<int>();
        foreach (var h in EpGeo.VHexes[v])
            if (_rev[h] && (_kind[h] == Land || _kind[h] == GoldK)) { sc += Pips(_num[h]); k.Add(_kind[h] == Land ? _res[h] : 9); }
        return sc + k.Count;
    }

    IEnumerable<int> FoundSpots(int hex) => EpGeo.HexV[hex].Where(v => VFree(v) && LandV(v) && FoundScore(v) >= 4);

    // One action for one bot ship; returns false when the ship has nothing useful left to do this turn
    bool BotShip(int p, EpShip s)
    {
        var pl = P[p];
        bool dock = Dock(p, s.Hex);
        switch (s.Cargo)
        {
            case 1:   // settler: found a harbour settlement where production is good
                {
                    var spots = FoundSpots(s.Hex).OrderByDescending(FoundScore).ToList();
                    if (spots.Count > 0 && pl.Harbours < 4) return Found(p, s.Id, spots[0]) == null;
                    if (Go(p, s, x => FoundSpots(x).Any())) return true;
                    if (Explore(p, s)) return true;
                    if (dock) { _botNoLoad.Add(s.Id); return Unload(p, s.Id) == null; }
                    return false;
                }
            case 2:   // crew: attack lairs
                {
                    if (!s.Attacked && AdjacentLair(s) >= 0) return Attack(p, s.Id, -1) == null;
                    if (AdjacentLair(s) < 0 && Go(p, s, x => EpGeo.HexAdj[x].Any(h => _rev[h] && _kind[h] == LairK && _stock[h] > 0))) return true;
                    if (AdjacentLair(s) >= 0) return false;      // already attacked this turn
                    if (Explore(p, s)) return true;
                    if (dock) { _botNoLoad.Add(s.Id); return Unload(p, s.Id) == null; }
                    return false;
                }
            case 3:
            case 4:   // fish / spice: bring home
                {
                    if (dock) return Deliver(p, s.Id) == null;
                    if (Go(p, s, x => Dock(p, x))) return true;
                    if (MaxMove - s.Used > 0) { _botNoLoad.Add(s.Id); return Dump(p, s.Id) == null; }   // no route home: drop it so the ship isn't wasted
                    return false;
                }
        }
        // empty ship (a ship that just unloaded/dumped stays empty for the rest of the turn)
        if (_botNoLoad.Contains(s.Id)) return Explore(p, s);
        if (dock && pl.Settlers > 0) return Load(p, s.Id, "settler") == null;
        if (dock && pl.Crews > 0 && Enumerable.Range(0, NH).Any(h => _rev[h] && _kind[h] == LairK && _stock[h] > 0)) return Load(p, s.Id, "crew") == null;
        if (CanLoad(pl, s, "spice")) return Load(p, s.Id, "spice") == null;
        if (pl.Fish < 9 && CanLoad(pl, s, "fish")) return Load(p, s.Id, "fish") == null;
        if (Go(p, s, x => EpGeo.HexAdj[x].Any(h => _rev[h] && _kind[h] == SpiceK && _stock[h] > 0))) return true;
        if (pl.Fish < 9 && Go(p, s, x => _kind[x] == FishK && _stock[x] > 0)) return true;
        return Explore(p, s);
    }

    // Is there any face-up coast with a good place for a harbour settlement?
    bool AnyFoundTarget()
    {
        for (int v = 0; v < NV; v++)
            if (VFree(v) && LandV(v) && CoastalV(v) && FoundScore(v) >= 4 && !HomeV(v)) return true;
        return false;
    }

    // One bot action per call; every branch that succeeds returns, so a bot turn is a sequence of single steps.
    // _botActs caps the steps per turn so a bot can never loop forever.
    void BotMain(int p)
    {
        var pl = P[p];
        if (++_botActs > 32) { EndTurn(p); return; }

        // 1. buildings on land
        if (pl.Cities < 4 && Afford(pl, CityCost))
        {
            int best = -1; double bs = -1;
            for (int v = 0; v < NV; v++) if (_vOwner[v] == p && _vLvl[v] == 1 && VScore(v) > bs) { bs = VScore(v); best = v; }
            if (best >= 0 && PlaceCity(p, best) == null) return;
        }
        int spot = pl.Settles < 5 ? BestSettle(p, false) : -1;
        if (spot >= 0 && Afford(pl, SettleCost) && PlaceSettle(p, spot) == null) return;

        // 2. expedition gear
        int myShips = _ships.Count(s => s.Owner == p);
        var launch = ShipSpots(p);
        if (myShips < 2 && Afford(pl, ShipCost) && launch.Count > 0 && BuyShip(p, launch[_rng.Next(launch.Count)]) == null) { _botIdle.Clear(); return; }
        if (pl.Settlers + CargoCount(p, 1) == 0 && pl.Harbours < 4 && myShips > 0 && AnyFoundTarget() && Afford(pl, SettlerCost) && BuyUnit(p, "settler") == null) { _botIdle.Clear(); return; }
        bool lair = Enumerable.Range(0, NH).Any(h => _rev[h] && _kind[h] == LairK && _stock[h] > 0);
        if (lair && pl.Crews + CargoCount(p, 2) == 0 && myShips > 0 && Afford(pl, CrewCost) && BuyUnit(p, "crew") == null) { _botIdle.Clear(); return; }
        if (myShips < 3 && Afford(pl, ShipCost) && launch.Count > 0 && BuyShip(p, launch[_rng.Next(launch.Count)]) == null) { _botIdle.Clear(); return; }

        // 3. move the ships
        foreach (var s in _ships.Where(x => x.Owner == p && !_botIdle.Contains(x.Id)).ToList())
        {
            if (BotShip(p, s)) return;
            _botIdle.Add(s.Id);
        }

        // 4. road, then trade
        if (pl.Roads < 15 && Afford(pl, RoadCost) && (spot < 0 || pl.Cards > 7))
        {
            int e = BestRoad(p);
            if (e >= 0 && PlaceRoad(p, e) == null) return;
        }
        if (pl.Gold >= 2)
        {
            int want = Weakest(pl);
            if (want >= 0 && GoldTrade(p, want) == null) return;
        }
        if (_botTrades < 3)
        {
            var need = spot >= 0 ? SettleCost : pl.Cities < 4 ? CityCost : SettlerCost;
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
        var sCand = new List<int>(); var cCand = new List<int>(); var rCand = new List<int>(); var shipSpots = new List<int>();
        bool active = v < 4 && v == _cur;
        var shipInfo = new List<object>();
        if (active && _ph == Ph.Setup)
        {
            if (!_needRoad) { for (int i = 0; i < NV; i++) if (CanSettleAt(v, i, true)) sCand.Add(i); }
            else for (int e = 0; e < NE; e++) if (_eOwner[e] < 0 && LandE(e) && EpGeo.E[e].Contains(_lastSettle)) rCand.Add(e);
        }
        else if (active && _ph == Ph.Play && _sub == Sub.Main)
        {
            var pl = P[v];
            if (pl.Settles < 5 && Afford(pl, SettleCost)) for (int i = 0; i < NV; i++) if (CanSettleAt(v, i, false)) sCand.Add(i);
            if (pl.Cities < 4 && Afford(pl, CityCost)) for (int i = 0; i < NV; i++) if (_vOwner[i] == v && _vLvl[i] == 1) cCand.Add(i);
            if (pl.Roads < 15 && Afford(pl, RoadCost)) for (int e = 0; e < NE; e++) if (CanRoadAt(v, e)) rCand.Add(e);
            if (_ships.Count(s => s.Owner == v) < MaxShips && Afford(pl, ShipCost)) shipSpots = ShipSpots(v);
            foreach (var s in _ships.Where(s => s.Owner == v))
            {
                Reach(s, out var dist, out var expl);
                var load = new[] { "settler", "crew", "fish", "spice" }.Where(w => CanLoad(pl, s, w)).ToList();
                shipInfo.Add(new
                {
                    id = s.Id,
                    reach = dist.Keys.ToList(),
                    explore = expl.Keys.ToList(),
                    found = s.Cargo == 1 && pl.Harbours < 4 ? EpGeo.HexV[s.Hex].Where(x => VFree(x) && LandV(x)).ToList() : new List<int>(),
                    load,
                    deliver = (s.Cargo == 3 || s.Cargo == 4) && Dock(v, s.Hex),
                    unload = (s.Cargo == 1 || s.Cargo == 2) && Dock(v, s.Hex),
                    attack = s.Cargo == 2 && !s.Attacked ? AdjacentLair(s) : -1,
                    dump = s.Cargo != 0
                });
            }
        }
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
            kind = Enumerable.Range(0, NH).Select(h => _rev[h] ? _kind[h] : Hid),    // face-down tiles are never revealed to clients
            res = Enumerable.Range(0, NH).Select(h => _rev[h] ? _res[h] : -1),
            num = Enumerable.Range(0, NH).Select(h => _rev[h] ? _num[h] : 0),
            stock = Enumerable.Range(0, NH).Select(h => _rev[h] ? _stock[h] : 0),
            pirate = _pirate,
            vOwner = _vOwner,
            vLvl = _vLvl,
            eOwner = _eOwner,
            ships = _ships.Select(s => new { id = s.Id, o = s.Owner, h = s.Hex, c = s.Cargo, used = s.Used }),
            players = P.Select((s, i) => new
            {
                name = s.Name, bot = s.Bot, on = s.Taken,
                cards = s.Cards, gold = s.Gold, settlers = s.Settlers, crews = s.Crews,
                ships = _ships.Count(x => x.Owner == i), vp = Vp(i),
                fish = s.Fish, spice = s.Spice, lairs = s.Lairs, harbours = s.Harbours,
                disc = _discard[i]
            }),
            needRoad = _needRoad,
            hand = me?.Hand,
            gold = me?.Gold ?? 0,
            settlers = me?.Settlers ?? 0,
            crews = me?.Crews ?? 0,
            myVp = me != null ? Vp(v) : 0,
            rates = me != null ? Enumerable.Range(0, 5).Select(r => Rate(v, r)).ToArray() : null,
            canSettle = sCand, canCity = cCand, canRoad = rCand, shipSpots,
            shipInfo,
            discardNeed = v < 4 && _ph == Ph.Play && _sub == Sub.Discard ? _discard[v] : 0,
            winner = _winner,
            log = _log.TakeLast(14),
            chat = _solo ? null : _chat.Select(x => new { n = x.N, m = x.M, s = x.Seat })
        });
    }
}


