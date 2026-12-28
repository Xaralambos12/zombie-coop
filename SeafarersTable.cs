using System.Net.WebSockets;
using System.Text.Json;
using TichuGame;   // reuses TClient (per-connection send queue)

namespace CatanSeafarers;

// ===========================================================================
// Catan: Seafarers - one game table (4 seats, humans and/or bots).
//
// This file is self-contained: it has its own board geometry (SfGeo), seat type (SfPl),
// trade offer type (SfOffer) and the table/game/bot engine (SeafarersTable).
// It was adapted from the base game's CatanTable.cs and extended with:
//   * a big board of 11x8 hexes: sea everywhere, one main island + two small islands
//   * gold fields (the owner of a settlement/city next to a rolled gold hex picks any resource)
//   * ships (1 lumber + 1 wool, built on sea/coast edges, one ship may be moved per turn)
//   * the pirate (7 / Knight: move the robber on land OR the pirate at sea)
//   * island bonus (+1 VP for your first settlement on each new island)
//   * Longest Route made of roads AND ships (they connect only at your own settlements/cities)
//   * win at 12 victory points
// Simplifications are documented where they occur.
// ===========================================================================

// ---------------------------------------------------------------------------
// Static board geometry. Built once from a text layout.
//   - every grid cell is a hex (sea or land); sea hexes matter because ships sail on their edges
//   - hexes are pointy-top, odd rows are shifted right by half a hex ("odd-r" offset layout)
//   - vertices (corners), edges (sides), harbours and islands are derived from the hexes
// ---------------------------------------------------------------------------
static class SfGeo
{
    public const int Cols = 11, Rows = 8;

    // '.' = sea, anything else = land. The three groups are: main island (15 hexes) and two small islands (4 hexes each).
    static readonly string[] Layout =
    {
        "...........",
        "...MM...AA.",
        "..MMMM..AA.",
        "..MMMM.....",
        "..MMM......",
        "...MM..BB..",
        ".......BB..",
        "..........."
    };

    public static readonly int NH, NV, NE, NIsl;
    public static readonly (double X, double Y)[] HexC;     // hex centres
    public static readonly bool[] Land;                     // hex is land?
    public static readonly int[] Island;                    // hex -> island id (0 = main island), -1 for sea
    public static readonly bool[] NearSea;                  // sea hexes the pirate may visit (within 2 hexes of land)
    public static readonly int[][] HexV, HexE, HexAdj;      // hex -> its 6 vertices / 6 edges / neighbouring hexes
    public static readonly (double X, double Y)[] V;        // vertex positions
    public static readonly int[][] E;                       // edge -> [a, b]
    public static readonly int[][] VEdges, VNbr, VHexes;    // vertex -> incident edges / neighbouring vertices / touching hexes
    public static readonly int[][] EHexes;                  // edge -> the 1 or 2 hexes it borders
    public static readonly bool[] RoadOk, ShipOk;           // edge may hold a road (touches land) / a ship (touches sea)
    public static readonly bool[] VLand;                    // vertex touches land (settlements are only allowed there)
    public static readonly int[] VIsland;                   // vertex -> island id, -1 for open sea
    public static readonly int[][] PortV;                   // harbour -> its two vertices
    public static readonly double[][] PortDir;              // harbour -> outward unit vector (towards the sea)
    public static readonly int[] VPort;                     // vertex -> harbour index or -1

    public static int HexAt(int c, int r) => r * Cols + c;

    static SfGeo()
    {
        NH = Cols * Rows;
        HexC = new (double, double)[NH];
        Land = new bool[NH];
        HexV = new int[NH][];
        var vIdx = new Dictionary<(int, int), int>();
        var vs = new List<(double, double)>();

        // 1. hex centres and their six corner vertices (corners are merged by rounded position)
        for (int h = 0; h < NH; h++)
        {
            int c = h % Cols, r = h / Cols;
            double cx = Math.Sqrt(3) * (c + 0.5 * (r & 1)), cy = 1.5 * r;
            HexC[h] = (cx, cy);
            Land[h] = Layout[r][c] != '.';
            HexV[h] = new int[6];
            for (int k = 0; k < 6; k++)
            {
                double a = (60 * k - 30) * Math.PI / 180, x = cx + Math.Cos(a), y = cy + Math.Sin(a);
                var key = ((int)Math.Round(x * 1000), (int)Math.Round(y * 1000));
                if (!vIdx.TryGetValue(key, out int id)) { id = vs.Count; vIdx[key] = id; vs.Add((x, y)); }
                HexV[h][k] = id;
            }
        }
        V = vs.ToArray(); NV = V.Length;

        // 2. edges (side k of a hex joins corner k and k+1) and the hexes each edge borders
        var eIdx = new Dictionary<(int, int), int>();
        var es = new List<int[]>();
        var eh = new List<List<int>>();
        HexE = new int[NH][];
        for (int h = 0; h < NH; h++)
        {
            HexE[h] = new int[6];
            for (int k = 0; k < 6; k++)
            {
                int a = HexV[h][k], b = HexV[h][(k + 1) % 6];
                var key = (Math.Min(a, b), Math.Max(a, b));
                if (!eIdx.TryGetValue(key, out int id)) { id = es.Count; eIdx[key] = id; es.Add(new[] { key.Item1, key.Item2 }); eh.Add(new List<int>()); }
                eh[id].Add(h);
                HexE[h][k] = id;
            }
        }
        E = es.ToArray(); NE = E.Length;
        EHexes = eh.Select(l => l.ToArray()).ToArray();
        RoadOk = EHexes.Select(l => l.Any(h => Land[h])).ToArray();
        ShipOk = EHexes.Select(l => l.Any(h => !Land[h])).ToArray();

        // 3. vertex adjacency tables
        var ve = V.Select(_ => new List<int>()).ToArray();
        var vn = V.Select(_ => new List<int>()).ToArray();
        var vh = V.Select(_ => new List<int>()).ToArray();
        for (int e = 0; e < NE; e++)
        {
            ve[E[e][0]].Add(e); ve[E[e][1]].Add(e);
            vn[E[e][0]].Add(E[e][1]); vn[E[e][1]].Add(E[e][0]);
        }
        for (int h = 0; h < NH; h++) foreach (var v in HexV[h]) vh[v].Add(h);
        VEdges = ve.Select(l => l.ToArray()).ToArray();
        VNbr = vn.Select(l => l.ToArray()).ToArray();
        VHexes = vh.Select(l => l.ToArray()).ToArray();

        HexAdj = new int[NH][];
        for (int h = 0; h < NH; h++)
            HexAdj[h] = Enumerable.Range(0, NH).Where(o => o != h && HexV[h].Intersect(HexV[o]).Count() >= 2).ToArray();

        // 4. islands: flood-fill the land hexes, then number them biggest first (0 = the main island)
        var raw = Enumerable.Repeat(-1, NH).ToArray();
        var sizes = new List<int>();
        for (int h = 0; h < NH; h++)
        {
            if (!Land[h] || raw[h] >= 0) continue;
            int id = sizes.Count, n = 0;
            var q = new Queue<int>(); q.Enqueue(h); raw[h] = id;
            while (q.Count > 0)
            {
                int x = q.Dequeue(); n++;
                foreach (var o in HexAdj[x]) if (Land[o] && raw[o] < 0) { raw[o] = id; q.Enqueue(o); }
            }
            sizes.Add(n);
        }
        NIsl = sizes.Count;
        var order = Enumerable.Range(0, NIsl).OrderByDescending(i => sizes[i]).ToArray();
        var remap = new int[NIsl];
        for (int i = 0; i < NIsl; i++) remap[order[i]] = i;
        Island = raw.Select(x => x < 0 ? -1 : remap[x]).ToArray();

        VLand = new bool[NV]; VIsland = new int[NV];
        for (int v = 0; v < NV; v++)
        {
            VIsland[v] = -1;
            foreach (var h in VHexes[v]) if (Land[h]) { VLand[v] = true; VIsland[v] = Island[h]; }
        }

        // 5. sea hexes close to land are where the pirate may be placed
        var dist = Enumerable.Repeat(int.MaxValue, NH).ToArray();
        var bq = new Queue<int>();
        for (int h = 0; h < NH; h++) if (Land[h]) { dist[h] = 0; bq.Enqueue(h); }
        while (bq.Count > 0)
        {
            int x = bq.Dequeue();
            foreach (var o in HexAdj[x]) if (dist[o] == int.MaxValue) { dist[o] = dist[x] + 1; bq.Enqueue(o); }
        }
        NearSea = Enumerable.Range(0, NH).Select(h => !Land[h] && dist[h] <= 2).ToArray();

        // 6. harbours: coast edges (land on one side, sea on the other) spread around each island.
        //    The main island gets 5, every small island 2 (9 in total, like the base game).
        var ports = new List<int>();
        var usedV = new HashSet<int>();
        for (int isl = 0; isl < NIsl; isl++)
        {
            var coast = Enumerable.Range(0, NE).Where(e => RoadOk[e] && ShipOk[e] && Island[EHexes[e].First(h => Land[h])] == isl).ToList();
            var lands = Enumerable.Range(0, NH).Where(h => Island[h] == isl).ToList();
            double mx = lands.Average(h => HexC[h].X), my = lands.Average(h => HexC[h].Y);
            coast = coast.OrderBy(e => Math.Atan2((V[E[e][0]].Y + V[E[e][1]].Y) / 2 - my, (V[E[e][0]].X + V[E[e][1]].X) / 2 - mx)).ToList();
            int want = isl == 0 ? 5 : 2;
            for (int k = 0; k < want && coast.Count > 0; k++)
            {
                int start = (int)((k + 0.5) * coast.Count / want);
                for (int s = 0; s < coast.Count; s++)
                {
                    int e = coast[(start + s) % coast.Count];
                    if (usedV.Contains(E[e][0]) || usedV.Contains(E[e][1])) continue;
                    ports.Add(e); usedV.Add(E[e][0]); usedV.Add(E[e][1]);
                    break;
                }
            }
        }
        PortV = ports.Select(e => new[] { E[e][0], E[e][1] }).ToArray();
        PortDir = ports.Select(e =>
        {
            int lh = EHexes[e].First(h => Land[h]);
            double px = (V[E[e][0]].X + V[E[e][1]].X) / 2 - HexC[lh].X, py = (V[E[e][0]].Y + V[E[e][1]].Y) / 2 - HexC[lh].Y, l = Math.Sqrt(px * px + py * py);
            return new[] { Math.Round(px / l, 3), Math.Round(py / l, 3) };
        }).ToArray();
        VPort = Enumerable.Repeat(-1, NV).ToArray();
        for (int i = 0; i < PortV.Length; i++) foreach (var v in PortV[i]) VPort[v] = i;
    }
}

// One player seat (human or bot)
sealed class SfPl
{
    public string Name = "";
    public TClient? C;
    public bool Taken, Bot;
    public int[] Hand = new int[5];                 // lumber, brick, wool, grain, ore
    public List<int> Dev = new(), DevNew = new();   // 0 knight, 1 victory point, 2 road building, 3 year of plenty, 4 monopoly
    public int Knights, Roads, Ships, Settles, Cities, LongLen, Bonus;
    public bool[] IslandDone = new bool[8];         // islands where this player already got the +1 VP bonus
    public int Cards => Hand.Sum();
    public void ResetGame()
    {
        Hand = new int[5]; Dev = new(); DevNew = new(); IslandDone = new bool[8];
        Knights = Roads = Ships = Settles = Cities = LongLen = Bonus = 0;
    }
}

sealed class SfOffer { public int From; public int[] Give = new int[5], Get = new int[5]; public bool BotsDone; }

// A suggestion for the next road/ship a bot should build (first piece on the way to a settlement spot)
readonly record struct SfPlan(int Edge, bool Ship, double Score, int Dist);

// ---------------------------------------------------------------------------
// One Seafarers table. Solo tables are private (you + 3 bots).
// ---------------------------------------------------------------------------
sealed class SeafarersTable
{
    enum Ph { Lobby, Setup, Play, Over }
    enum Sub { Roll, Main, Discard, Robber, Gold }
    record ChatLine(string N, string M, int Seat);

    // hex content codes: 0..4 = lumber, brick, wool, grain, ore ; 5 = gold ; 6 = desert ; 7 = sea
    const int GoldHex = 5, DesertHex = 6, SeaHex = 7;
    const int WinVp = 12, MaxRoads = 15, MaxShips = 15;

    static readonly int[] RoadCost = { 1, 1, 0, 0, 0 }, ShipCost = { 1, 0, 1, 0, 0 }, SettleCost = { 1, 1, 1, 1, 0 }, CityCost = { 0, 0, 0, 2, 3 }, DevCost = { 0, 0, 1, 1, 1 };

    readonly object _lock = new();
    int _rollSeq, _rollBy;   // counts dice rolls (and who rolled) so clients can announce every roll, even two identical ones in a row
    readonly SfPl[] P = { new(), new(), new(), new() };
    readonly List<TClient> _spec = new();
    readonly bool _solo;
    readonly Random _rng = new();
    readonly List<string> _log = new();
    readonly List<ChatLine> _chat = new();

    Ph _ph = Ph.Lobby;
    Sub _sub = Sub.Roll, _afterRobber = Sub.Main;
    int[] _hexRes = new int[SfGeo.NH], _hexNum = new int[SfGeo.NH], _portType = new int[9];
    int _robber = -1, _pirate = -1;
    readonly int[] _vOwner = new int[SfGeo.NV], _vLvl = new int[SfGeo.NV], _eOwner = new int[SfGeo.NE];
    readonly bool[] _eShip = new bool[SfGeo.NE];           // the piece on this edge is a ship (otherwise a road)
    readonly HashSet<int> _newShips = new();               // ships built this turn (they cannot be moved yet)
    List<int> _deck = new();
    int _cur, _setupStep, _lastSettle = -1, _d1, _d2, _freeRoads, _longHolder = -1, _armyHolder = -1, _winner = -1, _botTrades, _botActs;
    bool _needRoad, _devPlayed, _shipMoved;
    readonly int[] _discard = new int[4];                  // cards each player still has to discard after a 7
    readonly int[] _gold = new int[4];                     // gold-field resources each player still has to choose
    SfOffer? _offer;

    public SeafarersTable(bool solo) { _solo = solo; ClearBoard(); }

    // Summary for the table browser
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

    // Bot / timer loop: every 0.7 s the current bot (if any) performs one action
    public async Task RunAsync(CancellationToken ct)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(700));
            while (await timer.WaitForNextTickAsync(ct))
                lock (_lock)
                {
                    try { if (Tick()) Broadcast(); }
                    catch (Exception ex) { Console.WriteLine("Seafarers tick error: " + ex); }
                }
        }
        catch (OperationCanceledException) { }
    }

    // One call per WebSocket connection; returns when the client disconnects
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

    // The fixed board geometry, sent once when a client connects
    static byte[] GeoMessage() => Json(new
    {
        t = "geo",
        v = SfGeo.V.Select(p => new[] { Math.Round(p.X, 3), Math.Round(p.Y, 3) }),
        e = SfGeo.E,
        hexes = Enumerable.Range(0, SfGeo.NH).Select(h => new { v = SfGeo.HexV[h], x = Math.Round(SfGeo.HexC[h].X, 3), y = Math.Round(SfGeo.HexC[h].Y, 3) }),
        ports = SfGeo.PortV.Select((pv, i) => new { v = pv, d = SfGeo.PortDir[i] })
    });

    void Broadcast()
    {
        for (int i = 0; i < 4; i++) P[i].C?.Send(Snapshot(i));
        foreach (var c in _spec) c.Send(Snapshot(4));
    }

    // ---- small JSON helpers: never throw on bad client input ----
    static string Clean(string? s, int max) => new string((s ?? "").Where(ch => !char.IsControl(ch)).Take(max).ToArray()).Trim();
    static int Int(JsonElement m, string key, int def = -1) =>
        m.ValueKind == JsonValueKind.Object && m.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : def;
    static string Str(JsonElement m, string key) =>
        m.ValueKind == JsonValueKind.Object && m.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
    static int[]? Ints(JsonElement m, string key)
    {
        if (m.ValueKind != JsonValueKind.Object || !m.TryGetProperty(key, out var v) || v.ValueKind != JsonValueKind.Array || v.GetArrayLength() != 5) return null;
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
            catch (Exception ex) { Console.WriteLine("Seafarers message error: " + ex); }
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

    // A client disconnected: a bot takes over a seat that was in play, so the others can finish
    void Leave(TClient c)
    {
        lock (_lock)
        {
            try
            {
                if (c.Seat == -1) return;
                int seat = c.Seat; c.Seat = -1;
                if (seat == 4) { _spec.Remove(c); return; }
                var s = P[seat];
                if (s.C != c) return;
                s.C = null;
                if (_ph == Ph.Setup || _ph == Ph.Play)
                {
                    s.Bot = true; s.Name += " (bot)";
                    if (_offer?.From == seat) _offer = null;
                    if (_ph == Ph.Play && _sub == Sub.Discard && _discard[seat] > 0) { AutoDiscard(seat); if (_discard.All(d => d == 0)) _sub = Sub.Robber; }
                    if (_ph == Ph.Play && _sub == Sub.Gold && _gold[seat] > 0) { AutoGold(seat); if (_gold.All(g => g == 0)) _sub = Sub.Main; }
                }
                else { s.Taken = false; s.Name = ""; s.Bot = false; }
                if (P.All(x => x.C == null)) ResetAll();
                Broadcast();
            }
            catch (Exception ex) { Console.WriteLine("Seafarers leave error: " + ex); }
        }
    }

    // Everybody left: back to an empty lobby (spectators get the free seats)
    void ResetAll()
    {
        _ph = Ph.Lobby; _offer = null; _winner = -1;
        for (int i = 0; i < 4; i++) P[i] = new SfPl();
        ClearBoard();
        foreach (var sp in _spec.ToList())
        {
            int free = Array.FindIndex(P, x => !x.Taken);
            if (free < 0) break;
            _spec.Remove(sp);
            Seat(free, sp, "Player");
        }
    }

    // Empty board: all sea, no pieces
    void ClearBoard()
    {
        Array.Fill(_vOwner, -1); Array.Fill(_vLvl, 0); Array.Fill(_eOwner, -1); Array.Fill(_eShip, false);
        Array.Clear(_discard); Array.Clear(_gold); _newShips.Clear();
        _robber = _pirate = -1; _longHolder = _armyHolder = -1; _freeRoads = 0; _devPlayed = false; _needRoad = false; _shipMoved = false;
        Array.Fill(_hexRes, SeaHex); Array.Clear(_hexNum);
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
        if (me == 4) return;   // spectators can only chat / sit

        switch (type)
        {
            case "start":
                if (_ph == Ph.Lobby) StartGame();
                return;
            case "again":
                if (_ph == Ph.Over)
                {
                    _ph = Ph.Lobby; ClearBoard();
                    for (int i = 0; i < 4; i++) { if (P[i].Bot) P[i] = new SfPl(); else P[i].ResetGame(); }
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
            case "ship": err = PlaceShip(me, Int(m, "e")); break;
            case "move": err = MoveShip(me, Int(m, "from"), Int(m, "to")); break;
            case "roll": err = Roll(me); break;
            case "end": err = EndTurn(me); break;
            case "buy": err = BuyDev(me); break;
            case "play": err = PlayDev(me, Int(m, "card"), Int(m, "r1"), Int(m, "r2")); break;
            case "robber": err = MoveRobber(me, Int(m, "h")); break;
            case "discard": err = DoDiscard(me, Ints(m, "cards")); break;
            case "gold": err = DoGold(me, Ints(m, "cards")); break;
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
            if (!P[i].Taken) { P[i] = new SfPl { Taken = true, Bot = true, Name = "Bot " + (i + 1) }; }
            else P[i].ResetGame();
        ClearBoard();
        GenBoard();
        _log.Clear();
        _setupStep = 0; _cur = 0; _needRoad = false; _lastSettle = -1; _offer = null; _winner = -1; _botTrades = 0; _botActs = 0;
        _deck = Enumerable.Repeat(0, 14).Concat(Enumerable.Repeat(1, 5)).Concat(Enumerable.Repeat(2, 2)).Concat(Enumerable.Repeat(3, 2)).Concat(Enumerable.Repeat(4, 2))
            .OrderBy(_ => _rng.Next()).ToList();
        _ph = Ph.Setup;
        Log("The game begins. Place your first settlement on the main island.");
    }

    // Randomise terrain, number tokens and harbour types.
    //   desert: random main-island hex      gold: one hex on each small island
    //   the 20 resource hexes (4 of each) fill everything else; retried until the main island offers all 5 resources
    //   number tokens: 22 of them; red numbers (6/8) are never adjacent
    void GenBoard()
    {
        var lands = Enumerable.Range(0, SfGeo.NH).Where(h => SfGeo.Land[h]).ToList();
        int[] nums = { 2, 3, 3, 4, 4, 5, 5, 6, 6, 8, 8, 9, 9, 10, 10, 11, 11, 12, 4, 5, 9, 10 };
        for (int attempt = 0; attempt < 400; attempt++)
        {
            foreach (var h in lands) _hexRes[h] = -1;
            var main = lands.Where(h => SfGeo.Island[h] == 0).ToList();
            _hexRes[main[_rng.Next(main.Count)]] = DesertHex;
            for (int isl = 1; isl < SfGeo.NIsl; isl++)
            {
                var il = lands.Where(h => SfGeo.Island[h] == isl).ToList();
                _hexRes[il[_rng.Next(il.Count)]] = GoldHex;
            }
            var open = lands.Where(h => _hexRes[h] < 0).OrderBy(_ => _rng.Next()).ToList();
            var pool = Enumerable.Range(0, open.Count).Select(i => i % 5).OrderBy(_ => _rng.Next()).ToList();
            for (int i = 0; i < open.Count; i++) _hexRes[open[i]] = pool[i];
            // the home island must offer every resource
            if (Enumerable.Range(0, 5).Any(r => !main.Any(h => _hexRes[h] == r)) && attempt < 399) continue;

            var tokenHexes = lands.Where(h => _hexRes[h] != DesertHex).ToList();
            var ns = Enumerable.Range(0, tokenHexes.Count).Select(i => nums[i % nums.Length]).OrderBy(_ => _rng.Next()).ToList();
            Array.Clear(_hexNum);
            for (int i = 0; i < tokenHexes.Count; i++) _hexNum[tokenHexes[i]] = ns[i];
            bool ok = true;
            foreach (var h in tokenHexes)
                if (_hexNum[h] == 6 || _hexNum[h] == 8)
                    foreach (var o in SfGeo.HexAdj[h]) if (_hexNum[o] == 6 || _hexNum[o] == 8) { ok = false; break; }
            if (ok || attempt == 399) break;
        }
        _robber = Array.IndexOf(_hexRes, DesertHex);
        _pirate = SfGeo.HexAt(6, 3);
        if (SfGeo.Land[_pirate]) _pirate = Enumerable.Range(0, SfGeo.NH).First(h => SfGeo.NearSea[h]);
        // 5 = 3:1 harbour, 0..4 = 2:1 for that resource
        var pt = new List<int> { 5, 5, 5, 5, 0, 1, 2, 3, 4 };
        while (pt.Count < SfGeo.PortV.Length) pt.Add(5);
        _portType = pt.Take(SfGeo.PortV.Length).OrderBy(_ => _rng.Next()).ToArray();
    }

    int SetupPlayer(int step) => step < 4 ? step : 7 - step;

    static int Pips(int n) => n <= 0 ? 0 : 6 - Math.Abs(7 - n);

    // ---- placement rules ----

    // A vertex is free if it touches land, nobody built there and no neighbour vertex is built on (distance rule)
    bool VFree(int v) => SfGeo.VLand[v] && _vOwner[v] < 0 && SfGeo.VNbr[v].All(n => _vOwner[n] < 0);

    // Setup: only on the home island. Later: must touch one of my roads or ships.
    bool CanSettleAt(int p, int v, bool setup) =>
        VFree(v) && (setup ? SfGeo.VIsland[v] == 0 : SfGeo.VEdges[v].Any(e => _eOwner[e] == p));

    bool PirateAdj(int e) => _pirate >= 0 && SfGeo.EHexes[e].Contains(_pirate);

    // May player p put a road (ship=false) or ship (ship=true) on edge e?
    //   - the edge must be free and suit the piece (roads need land beside them, ships need sea beside them)
    //   - ships cannot touch the pirate's hex
    //   - it must connect to my own settlement/city or to my own piece of the SAME kind at an endpoint
    //     (roads and ships only link at settlements). An opponent's building blocks the connection.
    bool CanPieceAt(int p, int e, bool ship)
    {
        if (_eOwner[e] >= 0) return false;
        if (!(ship ? SfGeo.ShipOk[e] : SfGeo.RoadOk[e])) return false;
        if (ship && PirateAdj(e)) return false;
        foreach (var v in SfGeo.E[e])
        {
            if (_vOwner[v] == p) return true;
            if (_vOwner[v] >= 0) continue;
            foreach (var x in SfGeo.VEdges[v]) if (x != e && _eOwner[x] == p && _eShip[x] == ship) return true;
        }
        return false;
    }

    // Can player p still place any road or ship (used by Road Building)?
    bool AnyPiece(int p)
    {
        var pl = P[p];
        for (int e = 0; e < SfGeo.NE; e++)
        {
            if (pl.Roads < MaxRoads && CanPieceAt(p, e, false)) return true;
            if (pl.Ships < MaxShips && CanPieceAt(p, e, true)) return true;
        }
        return false;
    }

    static bool Afford(SfPl p, int[] cost) { for (int i = 0; i < 5; i++) if (p.Hand[i] < cost[i]) return false; return true; }
    static void Pay(SfPl p, int[] cost) { for (int i = 0; i < 5; i++) p.Hand[i] -= cost[i]; }

    string? Turn(int me, Sub s) =>
        _ph != Ph.Play ? "The game hasn't started." :
        me != _cur ? "It isn't your turn." :
        _sub != s ? "You can't do that right now." : null;

    string? PlaceSettle(int p, int v)
    {
        if (v < 0 || v >= SfGeo.NV) return "Invalid spot.";
        var pl = P[p];
        if (_ph == Ph.Setup)
        {
            if (p != _cur || _needRoad) return "It isn't your turn to place a settlement.";
            if (!CanSettleAt(p, v, true)) return "You can't build a settlement there (home island only).";
            _vOwner[v] = p; _vLvl[v] = 1; pl.Settles++;
            // second settlement pays out one card per adjacent resource hex (gold cannot occur on the home island)
            if (_setupStep >= 4)
                foreach (var h in SfGeo.VHexes[v]) if (_hexRes[h] >= 0 && _hexRes[h] < 5) pl.Hand[_hexRes[h]]++;
            _lastSettle = v; _needRoad = true;
            return null;
        }
        var e = Turn(p, Sub.Main); if (e != null) return e;
        if (pl.Settles >= 5) return "No settlements left.";
        if (!Afford(pl, SettleCost)) return "You can't afford a settlement.";
        if (!CanSettleAt(p, v, false)) return "You can't build a settlement there.";
        Pay(pl, SettleCost); _vOwner[v] = p; _vLvl[v] = 1; pl.Settles++;
        Log($"{pl.Name} built a settlement.");
        // island bonus: +1 VP for my first settlement on each island other than the home island
        int isl = SfGeo.VIsland[v];
        if (isl > 0 && isl < pl.IslandDone.Length && !pl.IslandDone[isl])
        {
            pl.IslandDone[isl] = true; pl.Bonus++;
            Log($"{pl.Name} settled a new island: +1 victory point!");
        }
        UpdateLongest();   // a new building can cut an opponent's route
        return null;
    }

    string? PlaceCity(int p, int v)
    {
        var e = Turn(p, Sub.Main); if (e != null) return e;
        var pl = P[p];
        if (v < 0 || v >= SfGeo.NV || _vOwner[v] != p || _vLvl[v] != 1) return "You need one of your settlements there.";
        if (pl.Cities >= 4) return "No cities left.";
        if (!Afford(pl, CityCost)) return "You can't afford a city.";
        Pay(pl, CityCost); _vLvl[v] = 2; pl.Settles--; pl.Cities++;
        Log($"{pl.Name} upgraded to a city.");
        return null;
    }

    string? PlaceRoad(int p, int ed)
    {
        if (ed < 0 || ed >= SfGeo.NE) return "Invalid spot.";
        var pl = P[p];
        if (_ph == Ph.Setup)
        {
            if (p != _cur || !_needRoad) return "It isn't your turn to place a road.";
            if (_eOwner[ed] >= 0 || !SfGeo.RoadOk[ed] || !SfGeo.E[ed].Contains(_lastSettle)) return "Place the road next to your new settlement.";
            _eOwner[ed] = p; _eShip[ed] = false; pl.Roads++; _needRoad = false;
            _setupStep++;
            if (_setupStep >= 8) { _ph = Ph.Play; _cur = 0; _sub = Sub.Roll; Log("Setup done - " + P[0].Name + " rolls first."); }
            else _cur = SetupPlayer(_setupStep);
            UpdateLongest();
            return null;
        }
        var e = Turn(p, Sub.Main); if (e != null) return e;
        if (pl.Roads >= MaxRoads) return "No roads left.";
        if (!CanPieceAt(p, ed, false)) return "You can't build a road there.";
        return Finish(p, ed, false, RoadCost, "a road");
    }

    string? PlaceShip(int p, int ed)
    {
        var e = Turn(p, Sub.Main); if (e != null) return e;
        if (ed < 0 || ed >= SfGeo.NE) return "Invalid spot.";
        var pl = P[p];
        if (pl.Ships >= MaxShips) return "No ships left.";
        if (!CanPieceAt(p, ed, true)) return "You can't build a ship there.";
        return Finish(p, ed, true, ShipCost, "a ship");
    }

    // Shared tail of road/ship building: pay (unless Road Building gave a free piece) and place
    string? Finish(int p, int ed, bool ship, int[] cost, string what)
    {
        var pl = P[p];
        if (_freeRoads > 0) _freeRoads--;
        else
        {
            if (!Afford(pl, cost)) return $"You can't afford {what}.";
            Pay(pl, cost);
        }
        _eOwner[ed] = p; _eShip[ed] = ship;
        if (ship) { pl.Ships++; _newShips.Add(ed); } else pl.Roads++;
        Log($"{pl.Name} built {what}.");
        UpdateLongest();
        if (_freeRoads > 0 && !AnyPiece(p)) _freeRoads = 0;
        return null;
    }

    // A ship has an "open end" when at least one endpoint is not linked to my own settlement/city or another of my ships
    bool OpenEnd(int p, int e)
    {
        foreach (var v in SfGeo.E[e])
            if (_vOwner[v] != p && !SfGeo.VEdges[v].Any(x => x != e && _eOwner[x] == p && _eShip[x])) return true;
        return false;
    }

    // Ships that may be moved: mine, not built this turn, not next to the pirate, with an open end
    bool Movable(int p, int e) =>
        _eOwner[e] == p && _eShip[e] && !_newShips.Contains(e) && !PirateAdj(e) && OpenEnd(p, e);

    // Legal destinations for ship `from`, computed as if it had been lifted off the board
    List<int> ShipDests(int p, int from)
    {
        var res = new List<int>();
        _eOwner[from] = -1;
        for (int e = 0; e < SfGeo.NE; e++) if (e != from && CanPieceAt(p, e, true)) res.Add(e);
        _eOwner[from] = p;
        return res;
    }

    // Move one ship per turn (free of charge)
    string? MoveShip(int p, int from, int to)
    {
        var e = Turn(p, Sub.Main); if (e != null) return e;
        if (_freeRoads > 0) return "Place your free pieces first.";
        if (_shipMoved) return "You already moved a ship this turn.";
        if (from < 0 || from >= SfGeo.NE || to < 0 || to >= SfGeo.NE || from == to) return "Invalid ship move.";
        if (!Movable(p, from)) return "That ship can't be moved (new, blocked by the pirate or not an open end).";
        if (!ShipDests(p, from).Contains(to)) return "The ship can't go there.";
        _eOwner[from] = -1; _eShip[from] = false;
        _eOwner[to] = p; _eShip[to] = true;
        _shipMoved = true;
        Log($"{P[p].Name} moved a ship.");
        UpdateLongest();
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
            // production: resource hexes pay cards, gold hexes create "pick any resource" credits
            for (int h = 0; h < SfGeo.NH; h++)
            {
                if (_hexNum[h] != n || h == _robber || !SfGeo.Land[h] || _hexRes[h] < 0 || _hexRes[h] >= DesertHex) continue;
                foreach (var v in SfGeo.HexV[h])
                    if (_vOwner[v] >= 0)
                    {
                        if (_hexRes[h] == GoldHex) _gold[_vOwner[v]] += _vLvl[v];
                        else P[_vOwner[v]].Hand[_hexRes[h]] += _vLvl[v];
                    }
            }
            for (int i = 0; i < 4; i++) if (_gold[i] > 0 && P[i].C == null) AutoGold(i);   // bots choose immediately
            _sub = _gold.Any(g => g > 0) ? Sub.Gold : Sub.Main;
        }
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

    // Bot (or departed human) takes its gold credits: always the resource it is currently shortest of for
    // ships / settlements / cities, re-evaluated after every single card.
    void AutoGold(int i)
    {
        var pl = P[i]; int n = _gold[i]; var got = new int[5];
        for (int k = 0; k < n; k++)
        {
            int best = 0; double bs = double.MinValue;
            for (int r = 0; r < 5; r++)
            {
                double want = SettleCost[r] + ShipCost[r] + (pl.Cities < 4 ? CityCost[r] * 0.6 : 0) + DevCost[r] * 0.3;
                double s = want - pl.Hand[r] + _rng.NextDouble() * 0.4;
                if (s > bs) { bs = s; best = r; }
            }
            pl.Hand[best]++; got[best]++;
        }
        _gold[i] = 0;
        Log($"{pl.Name} took {n} gold: {string.Join(", ", Enumerable.Range(0, 5).Where(r => got[r] > 0).Select(r => got[r] + " " + new[] { "lumber", "brick", "wool", "grain", "ore" }[r]))}.");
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

    // A human chooses what a gold hex pays
    string? DoGold(int me, int[]? cards)
    {
        if (_ph != Ph.Play || _sub != Sub.Gold || _gold[me] <= 0) return "You don't have any gold to spend.";
        if (cards == null || cards.Sum() != _gold[me]) return $"Choose exactly {_gold[me]} resource(s).";
        for (int r = 0; r < 5; r++) P[me].Hand[r] += cards[r];
        Log($"{P[me].Name} took {_gold[me]} resource(s) from gold.");
        _gold[me] = 0;
        if (_gold.All(g => g == 0)) _sub = Sub.Main;
        return null;
    }

    // 7 / Knight: the roller moves the robber (land hex) or the pirate (sea hex) and steals from a neighbour
    string? MoveRobber(int p, int h)
    {
        var e = Turn(p, Sub.Robber); if (e != null) return e;
        if (h < 0 || h >= SfGeo.NH || h == _robber || h == _pirate) return "Choose a different hex.";
        bool land = SfGeo.Land[h];
        if (!land && !SfGeo.NearSea[h]) return "The pirate can't sail that far.";
        List<int> victims;
        if (land)
        {
            _robber = h;
            victims = SfGeo.HexV[h].Select(v => _vOwner[v]).Where(o => o >= 0 && o != p && P[o].Cards > 0).Distinct().ToList();
        }
        else
        {
            _pirate = h;
            // the pirate steals from owners of ships on its hex's edges
            victims = SfGeo.HexE[h].Select(x => _eShip[x] ? _eOwner[x] : -1).Where(o => o >= 0 && o != p && P[o].Cards > 0).Distinct().ToList();
        }
        string who = land ? "robber" : "pirate";
        if (victims.Count > 0)
        {
            int vic = victims[_rng.Next(victims.Count)];
            var cards = Enumerable.Range(0, 5).SelectMany(r => Enumerable.Repeat(r, P[vic].Hand[r])).ToList();
            int card = cards[_rng.Next(cards.Count)];
            P[vic].Hand[card]--; P[p].Hand[card]++;
            Log($"{P[p].Name} moved the {who} and stole a card from {P[vic].Name}.");
        }
        else Log($"{P[p].Name} moved the {who}.");
        _sub = _afterRobber;
        return null;
    }

    string? EndTurn(int p)
    {
        var e = Turn(p, Sub.Main); if (e != null) return e;
        if (_freeRoads > 0) return "Place your free pieces first.";
        P[p].Dev.AddRange(P[p].DevNew); P[p].DevNew.Clear();
        _offer = null; _devPlayed = false; _botTrades = 0; _botActs = 0; _shipMoved = false; _newShips.Clear();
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
            case 2:   // Road Building: two free pieces, any mix of roads and ships
                if (_freeRoads > 0 || !AnyPiece(p)) return "You have nowhere to build.";
                pl.Dev.Remove(2); _devPlayed = true;
                _freeRoads = 2;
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

    // ---------------- trading ----------------

    // Best bank rate for p when giving resource `give`: 4:1, 3:1 with a generic harbour, 2:1 with the matching one
    int Rate(int p, int give)
    {
        int rate = 4;
        for (int v = 0; v < SfGeo.NV; v++)
        {
            if (_vOwner[v] != p || SfGeo.VPort[v] < 0) continue;
            int t = _portType[SfGeo.VPort[v]];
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
        _offer = new SfOffer { From = p, Give = give, Get = get };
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

    // Longest route of player p: roads and ships together, depth-first over every simple path.
    //  - an opponent's settlement/city ends a path
    //  - a road and a ship only connect at one of my own settlements/cities
    //  - a work budget stops pathological networks from stalling the server
    int RouteLen(int p)
    {
        var used = new bool[SfGeo.NE];
        int budget = 300000;
        int Dfs(int v, int last)
        {
            int best = 0;
            foreach (var e in SfGeo.VEdges[v])
            {
                if (_eOwner[e] != p || used[e]) continue;
                int t = _eShip[e] ? 1 : 0;
                if (last >= 0 && t != last && _vOwner[v] != p) continue;   // kind change needs my own building here
                if (--budget < 0) return best;
                used[e] = true;
                int o = SfGeo.E[e][0] == v ? SfGeo.E[e][1] : SfGeo.E[e][0];
                int len = 1;
                if (!(_vOwner[o] >= 0 && _vOwner[o] != p)) len += Dfs(o, t);
                used[e] = false;
                if (len > best) best = len;
            }
            return best;
        }
        int m = 0;
        for (int v = 0; v < SfGeo.NV; v++)
            if (SfGeo.VEdges[v].Any(e => _eOwner[e] == p)) m = Math.Max(m, Dfs(v, -1));
        return m;
    }

    void UpdateLongest()
    {
        for (int i = 0; i < 4; i++) P[i].LongLen = RouteLen(i);
        int max = P.Max(x => x.LongLen);
        int old = _longHolder;
        if (max < 5) _longHolder = -1;
        else if (_longHolder >= 0 && P[_longHolder].LongLen == max) { }
        else
        {
            var top = Enumerable.Range(0, 4).Where(i => P[i].LongLen == max).ToList();
            _longHolder = top.Count == 1 ? top[0] : -1;
        }
        if (_longHolder >= 0 && _longHolder != old) Log($"{P[_longHolder].Name} has the Longest Route!");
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
        int v = s.Settles + 2 * s.Cities + s.Bonus + (_longHolder == p ? 2 : 0) + (_armyHolder == p ? 2 : 0);
        if (hidden) v += s.Dev.Count(c => c == 1) + s.DevNew.Count(c => c == 1);
        return v;
    }

    void CheckWin()
    {
        if (_ph != Ph.Play || Vp(_cur, true) < WinVp) return;
        _ph = Ph.Over; _winner = _cur; _offer = null;
        Log($"{P[_cur].Name} wins with {Vp(_cur, true)} victory points!");
    }

    // ---------------- computer players ----------------

    // One timer tick: answer open trade offers, or let the current bot act once. Returns true if something may have changed.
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

    // Value of a settlement spot: production pips of its hexes, variety of resources, harbour bonus
    double VScore(int v)
    {
        double s = 0; var kinds = new HashSet<int>();
        foreach (var h in SfGeo.VHexes[v])
            if (SfGeo.Land[h] && _hexRes[h] >= 0 && _hexRes[h] != DesertHex)
            {
                s += Pips(_hexNum[h]) * (_hexRes[h] == GoldHex ? 0.9 : 1.0);
                kinds.Add(_hexRes[h]);
            }
        s += kinds.Count * 1.5;
        if (SfGeo.VPort[v] >= 0) s += 1.5;
        return s;
    }

    // Setup road: next to the new settlement, pointing at the best free spot
    int BestSetupRoad(int p, int around)
    {
        int best = -1; double bs = -1;
        foreach (var e in SfGeo.VEdges[around])
        {
            if (_eOwner[e] >= 0 || !SfGeo.RoadOk[e]) continue;
            double s = _rng.NextDouble();
            foreach (var v in SfGeo.E[e]) if (v != around && VFree(v)) s += VScore(v);
            if (s > bs) { bs = s; best = e; }
        }
        return best;
    }

    int BestSettle(int p, bool setup)
    {
        int best = -1; double bs = -1;
        for (int v = 0; v < SfGeo.NV; v++)
            if (CanSettleAt(p, v, setup))
            {
                double s = VScore(v) + _rng.NextDouble();
                if (!setup && SfGeo.VIsland[v] > 0 && !P[p].IslandDone[SfGeo.VIsland[v]]) s += 6;   // island bonus
                if (s > bs) { bs = s; best = v; }
            }
        return best;
    }

    // Expansion planner: breadth-first search outwards from my network, once with ship edges and once with road edges.
    // Every free settlement spot within 6 new pieces becomes a target (new-island spots are worth extra).
    // Returns the best target's FIRST piece to build. With includeZero it also counts spots reachable right now
    // (used when judging ship moves).
    SfPlan? ExpansionPlan(int p, bool includeZero = false)
    {
        SfPlan? best = null;
        for (int pass = 0; pass < 2; pass++)
        {
            bool ship = pass == 0;
            var dist = new int[SfGeo.NV]; var first = new int[SfGeo.NV];
            Array.Fill(dist, int.MaxValue); Array.Fill(first, -1);
            var q = new Queue<int>();
            for (int v = 0; v < SfGeo.NV; v++)
            {
                bool src = _vOwner[v] == p || SfGeo.VEdges[v].Any(x => _eOwner[x] == p && _eShip[x] == ship);
                if (src && (_vOwner[v] < 0 || _vOwner[v] == p)) { dist[v] = 0; q.Enqueue(v); }
            }
            while (q.Count > 0)
            {
                int v = q.Dequeue();
                if (dist[v] >= 6) continue;
                foreach (var e in SfGeo.VEdges[v])
                {
                    if (_eOwner[e] >= 0 || !(ship ? SfGeo.ShipOk[e] && !PirateAdj(e) : SfGeo.RoadOk[e])) continue;
                    int o = SfGeo.E[e][0] == v ? SfGeo.E[e][1] : SfGeo.E[e][0];
                    if (dist[o] <= dist[v] + 1 || (_vOwner[o] >= 0 && _vOwner[o] != p)) continue;
                    dist[o] = dist[v] + 1; first[o] = dist[v] == 0 ? e : first[v]; q.Enqueue(o);
                }
            }
            for (int v = 0; v < SfGeo.NV; v++)
            {
                if (!VFree(v) || dist[v] == int.MaxValue) continue;
                if (dist[v] == 0 ? !(includeZero && CanSettleAt(p, v, false)) : first[v] < 0) continue;
                double s = VScore(v) - 2.2 * dist[v] + (ship ? -0.3 : 0);
                if (SfGeo.VIsland[v] > 0 && !P[p].IslandDone[SfGeo.VIsland[v]]) s += 7;
                if (best == null || s > best.Value.Score) best = new SfPlan(first[v], ship, s, dist[v]);
            }
        }
        return best;
    }

    int Weakest(SfPl pl, int skip = -1)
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
            else PlaceRoad(p, BestSetupRoad(p, _lastSettle));
            return;
        }
        switch (_sub)
        {
            case Sub.Roll: Roll(p); break;
            case Sub.Robber: BotRobber(p); break;
            case Sub.Main: BotMain(p); break;
            // Discard / Gold: waiting for human players (bots already answered when the dice were rolled)
        }
        CheckWin();
    }

    // Robber or pirate? Score every land hex (opponent production) and every sea hex (opponent ships) and take the best.
    void BotRobber(int p)
    {
        int best = -1; double bs = double.MinValue;
        for (int h = 0; h < SfGeo.NH; h++)
        {
            if (h == _robber || h == _pirate) continue;
            double s = _rng.NextDouble();
            if (SfGeo.Land[h])
            {
                foreach (var v in SfGeo.HexV[h])
                {
                    if (_vOwner[v] < 0) continue;
                    double w = Pips(_hexNum[h]) * _vLvl[v];
                    s += _vOwner[v] == p ? -2 * w : w;
                }
                if (_hexRes[h] == DesertHex) s -= 1;
            }
            else if (SfGeo.NearSea[h])
            {
                foreach (var e in SfGeo.HexE[h])
                    if (_eShip[e] && _eOwner[e] >= 0) s += _eOwner[e] == p ? -6 : 3.5;
                s -= 1;
            }
            else continue;
            if (s > bs) { bs = s; best = h; }
        }
        if (best < 0 || MoveRobber(p, best) != null)
        {
            // fallback so a bot never stalls the game: any legal hex
            for (int h = 0; h < SfGeo.NH; h++) if (MoveRobber(p, h) == null) return;
        }
    }

    // Free road/ship (Road Building): follow the expansion plan, else any legal piece
    void BotFreePiece(int p)
    {
        var plan = ExpansionPlan(p);
        if (plan is { } pl && (pl.Ship ? PlaceShip(p, pl.Edge) : PlaceRoad(p, pl.Edge)) == null) return;
        for (int e = 0; e < SfGeo.NE; e++)
        {
            if (P[p].Roads < MaxRoads && CanPieceAt(p, e, false) && PlaceRoad(p, e) == null) return;
            if (P[p].Ships < MaxShips && CanPieceAt(p, e, true) && PlaceShip(p, e) == null) return;
        }
        _freeRoads = 0;
    }

    // Bot ship move: try every movable ship and destination; make the move that brings a settlement spot closest
    bool BotMoveShip(int p)
    {
        if (_shipMoved) return false;
        double baseScore = ExpansionPlan(p, true)?.Score ?? -100;
        int bf = -1, bt = -1; double bs = baseScore + 1.5;   // demand a clear improvement
        for (int from = 0; from < SfGeo.NE; from++)
        {
            if (!Movable(p, from)) continue;
            foreach (var to in ShipDests(p, from))
            {
                _eOwner[from] = -1; _eShip[from] = false; _eOwner[to] = p; _eShip[to] = true;
                double s = ExpansionPlan(p, true)?.Score ?? -100;
                _eOwner[to] = -1; _eShip[to] = false; _eOwner[from] = p; _eShip[from] = true;
                if (s > bs) { bs = s; bf = from; bt = to; }
            }
        }
        return bf >= 0 && MoveShip(p, bf, bt) == null;
    }

    // One bot action in the main phase; ends the turn when nothing useful is left to do
    void BotMain(int p)
    {
        var pl = P[p];
        if (++_botActs > 40) { _freeRoads = 0; EndTurn(p); return; }   // safety valve: a bot can never loop forever

        if (_freeRoads > 0) { BotFreePiece(p); return; }
        if (!_devPlayed)
        {
            if (pl.Dev.Contains(0) && _rng.Next(2) == 0) { PlayDev(p, 0, 0, 0); return; }
            if (pl.Dev.Contains(4)) { PlayDev(p, 4, Weakest(pl), 0); return; }
            if (pl.Dev.Contains(3)) { int a = Weakest(pl); PlayDev(p, 3, a, Weakest(pl, a)); return; }
            if (pl.Dev.Contains(2) && pl.Roads < 13 && pl.Ships < 13 && ExpansionPlan(p) != null && PlayDev(p, 2, 0, 0) == null) return;
        }
        if (pl.Cities < 4 && Afford(pl, CityCost))
        {
            int best = -1; double bs = -1;
            for (int v = 0; v < SfGeo.NV; v++) if (_vOwner[v] == p && _vLvl[v] == 1 && VScore(v) > bs) { bs = VScore(v); best = v; }
            if (best >= 0 && PlaceCity(p, best) == null) return;
        }
        int spot = pl.Settles < 5 ? BestSettle(p, false) : -1;
        if (spot >= 0 && Afford(pl, SettleCost) && PlaceSettle(p, spot) == null) return;
        if (_deck.Count > 0 && Afford(pl, DevCost) && _rng.NextDouble() < 0.5 && BuyDev(p) == null) return;

        // expand (road or ship) when there is no settlement spot to build on, or when cards pile up
        var plan = (spot < 0 || pl.Cards > 5 || pl.Ships > 0) ? ExpansionPlan(p) : null;
        if (plan is { } pn)
        {
            var cost = pn.Ship ? ShipCost : RoadCost;
            if (Afford(pl, cost) && (pn.Ship ? pl.Ships < MaxShips : pl.Roads < MaxRoads))
                if ((pn.Ship ? PlaceShip(p, pn.Edge) : PlaceRoad(p, pn.Edge)) == null) return;
        }

        // bank trade toward the next thing it wants
        if (_botTrades < 4)
        {
            var need = spot >= 0 ? SettleCost : plan is { } pp ? (pp.Ship ? ShipCost : RoadCost) : pl.Cities < 4 ? CityCost : DevCost;
            int miss = Enumerable.Range(0, 5).FirstOrDefault(r => pl.Hand[r] < need[r], -1);
            if (miss >= 0)
                for (int r = 0; r < 5; r++)
                    if (r != miss && pl.Hand[r] - need[r] >= Rate(p, r) && Bank(p, r, miss) == null) { _botTrades++; return; }
        }
        if (pl.Ships > 0 && !_shipMoved && BotMoveShip(p)) return;
        EndTurn(p);
    }

    // ---------------- per-viewer state ----------------

    // Everything one viewer (seat 0-3, or 4 = spectator) may see, plus the legal-move candidate lists for the active player
    byte[] Snapshot(int v)
    {
        var sCand = new List<int>(); var cCand = new List<int>(); var rCand = new List<int>(); var shCand = new List<int>();
        var moves = new List<object>(); var hexCand = new List<int>();
        bool active = v < 4 && v == _cur;
        if (active && _ph == Ph.Setup)
        {
            if (!_needRoad) { for (int i = 0; i < SfGeo.NV; i++) if (VFree(i) && SfGeo.VIsland[i] == 0) sCand.Add(i); }
            else foreach (var e in SfGeo.VEdges[_lastSettle]) if (_eOwner[e] < 0 && SfGeo.RoadOk[e]) rCand.Add(e);
        }
        else if (active && _ph == Ph.Play && _sub == Sub.Main)
        {
            var pl = P[v];
            if (_freeRoads == 0)
            {
                if (pl.Settles < 5 && Afford(pl, SettleCost)) for (int i = 0; i < SfGeo.NV; i++) if (CanSettleAt(v, i, false)) sCand.Add(i);
                if (pl.Cities < 4 && Afford(pl, CityCost)) for (int i = 0; i < SfGeo.NV; i++) if (_vOwner[i] == v && _vLvl[i] == 1) cCand.Add(i);
            }
            bool roadOk = pl.Roads < MaxRoads && (_freeRoads > 0 || Afford(pl, RoadCost));
            bool shipOk = pl.Ships < MaxShips && (_freeRoads > 0 || Afford(pl, ShipCost));
            for (int e = 0; e < SfGeo.NE; e++)
            {
                if (roadOk && CanPieceAt(v, e, false)) rCand.Add(e);
                if (shipOk && CanPieceAt(v, e, true)) shCand.Add(e);
            }
            if (!_shipMoved && _freeRoads == 0)
                for (int e = 0; e < SfGeo.NE; e++)
                    if (Movable(v, e)) { var d = ShipDests(v, e); if (d.Count > 0) moves.Add(new { f = e, to = d }); }
        }
        else if (active && _ph == Ph.Play && _sub == Sub.Robber)
        {
            for (int h = 0; h < SfGeo.NH; h++)
                if (h != _robber && h != _pirate && (SfGeo.Land[h] || SfGeo.NearSea[h])) hexCand.Add(h);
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
            pirate = _pirate,
            portType = _portType,
            vOwner = _vOwner,
            vLvl = _vLvl,
            eOwner = _eOwner,
            eShip = _eShip.Select(b => b ? 1 : 0),
            players = P.Select((s, i) => new
            {
                name = s.Name, bot = s.Bot, on = s.Taken,
                cards = s.Cards, dev = s.Dev.Count + s.DevNew.Count, knights = s.Knights,
                route = s.LongLen, ships = s.Ships, bonus = s.Bonus, vp = Vp(i, false),
                longest = _longHolder == i, army = _armyHolder == i,
                disc = _discard[i], gold = _gold[i]
            }),
            needRoad = _needRoad,
            hand = me?.Hand,
            devs = me != null ? DevCounts(me.Dev) : null,
            devNew = me != null ? DevCounts(me.DevNew) : null,
            myVp = me != null ? Vp(v, true) : 0,
            rates = me != null ? Enumerable.Range(0, 5).Select(r => Rate(v, r)).ToArray() : null,
            canSettle = sCand, canCity = cCand, canRoad = rCand, canShip = shCand, moves, canHex = hexCand,
            freeRoads = _freeRoads,
            devPlayed = _devPlayed,
            shipMoved = _shipMoved,
            discardNeed = v < 4 && _ph == Ph.Play && _sub == Sub.Discard ? _discard[v] : 0,
            goldNeed = v < 4 && _ph == Ph.Play && _sub == Sub.Gold ? _gold[v] : 0,
            offer = _offer == null ? null : new { from = _offer.From, give = _offer.Give, get = _offer.Get },
            deck = _deck.Count,
            winner = _winner,
            log = _log.TakeLast(14),
            chat = _solo ? null : _chat.Select(x => new { n = x.N, m = x.M, s = x.Seat })
        });
    }
}

