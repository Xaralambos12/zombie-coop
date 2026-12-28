using System.Net.WebSockets;
using System.Text.Json;
using CatanGame;   // Geo: the standard 19-hex board geometry (read-only use)
using TichuGame;   // TClient: per-connection send queue

namespace CatanTB;

// ===========================================================================
//  Catan: Traders & Barbarians - five mini-scenarios on the standard island.
//
//  One table class runs ONE scenario per game (chosen in the lobby / by the solo
//  link).  Base Catan rules always apply (resources, dice, 7 + robber, dev cards,
//  bank / harbour / player trading, Longest Road, Largest Army).  Each scenario
//  adds its own mechanic; every mechanic lives in a clearly marked section:
//
//     SCENARIO 1  Fishermen of Catan   - fish grounds, fish tokens, the Old Boot   (11 VP)
//     SCENARIO 2  Rivers of Catan      - rivers, bridges, gold, poorest/wealthiest (12 VP)
//     SCENARIO 3  The Caravans         - oases, camels vote, caravan route points  (12 VP)
//     SCENARIO 4  Barbarian Attack     - barbarian landings, soldiers on the coast (10 VP)
//     SCENARIO 5  Traders & Barbarians - wagons delivering goods between cities    (12 VP)
//
//  Resource indexes everywhere: 0 lumber, 1 brick, 2 wool, 3 grain, 4 ore.
// ===========================================================================

enum TbScn { Fishermen, Rivers, Caravans, Barbarians, Traders }

// ---------------------------------------------------------------------------
// Extra geometry derived (once) from the shared Geo board: which edges / vertices /
// hexes lie on the coast, edge lookup by its two vertices, hex distance by BFS.
// ---------------------------------------------------------------------------
static class TbGeo
{
    public static readonly int[] EdgeHexCnt = new int[72];     // how many hexes touch each edge (1 = coast edge)
    public static readonly bool[] CoastHex = new bool[19];     // hex touches the sea
    public static readonly bool[] CoastV = new bool[54];       // vertex touches the sea
    static readonly Dictionary<(int, int), int> EdgeMap = new();

    static TbGeo()
    {
        for (int e = 0; e < Geo.E.Length; e++) EdgeMap[(Math.Min(Geo.E[e][0], Geo.E[e][1]), Math.Max(Geo.E[e][0], Geo.E[e][1]))] = e;
        for (int h = 0; h < 19; h++)
        {
            CoastHex[h] = Geo.HexAdj[h].Length < 6;
            for (int k = 0; k < 6; k++) EdgeHexCnt[EdgeIdx(Geo.HexV[h][k], Geo.HexV[h][(k + 1) % 6])]++;
        }
        for (int v = 0; v < 54; v++) CoastV[v] = Geo.VHexes[v].Length < 3;
    }

    public static int EdgeIdx(int a, int b) => EdgeMap.TryGetValue((Math.Min(a, b), Math.Max(a, b)), out var e) ? e : -1;

    /// <summary>Shortest hex path (inclusive of both ends) between two hexes, or empty when unreachable.</summary>
    public static List<int> HexPath(int from, int to)
    {
        var prev = Enumerable.Repeat(-2, 19).ToArray(); prev[from] = -1;
        var q = new Queue<int>(); q.Enqueue(from);
        while (q.Count > 0)
        {
            int h = q.Dequeue();
            if (h == to) break;
            foreach (var o in Geo.HexAdj[h]) if (prev[o] == -2) { prev[o] = h; q.Enqueue(o); }
        }
        var path = new List<int>();
        if (prev[to] == -2) return path;
        for (int x = to; x != -1; x = prev[x]) path.Add(x);
        path.Reverse();
        return path;
    }

    public static int HexDist(int a, int b) => Math.Max(0, HexPath(a, b).Count - 1);
}

// One wagon (scenario 5): where it stands and the city/settlement it last loaded cargo at.
sealed class TbWagon { public int Pos, Origin; public bool Moved; }

// One seat at the table (human or bot) plus every scenario counter.
sealed class TbPl
{
    public string Name = "";
    public TClient? C;
    public bool Taken, Bot;
    public int[] Hand = new int[5];
    public List<int> Dev = new(), DevNew = new();   // 0 knight, 1 victory point, 2 road building, 3 year of plenty, 4 monopoly
    public int Knights, Roads, Settles, Cities, LongLen;
    // scenario counters
    public int Fish;                // 1 fish tokens
    public int Gold, Bridges;       // 2 gold coins, bridges built
    public int CP, CamelsOut;       // 3 caravan points, camels currently on the board
    public int Soldiers, Hero;      // 4 soldiers on the board, barbarian attacks defended
    public int Deliv, FirstSettle = -1;   // 5 completed deliveries, first settlement (home of the first wagon)
    public bool Delivered;                // 5 a delivery was already made this turn (limit: one per turn)
    public List<TbWagon> Wagons = new();
    public HashSet<int> Routes = new();   // completed trade routes (unordered vertex pairs)
    public int Cards => Hand.Sum();
    public void ResetGame()
    {
        Hand = new int[5]; Dev = new(); DevNew = new();
        Knights = Roads = Settles = Cities = LongLen = 0;
        Fish = Gold = Bridges = CP = CamelsOut = Soldiers = Hero = Deliv = 0; FirstSettle = -1; Delivered = false;
        Wagons = new(); Routes = new();
    }
}

sealed class TbOffer { public int From; public int[] Give = new int[5], Get = new int[5]; public bool BotsDone; }

// ---------------------------------------------------------------------------
// One table: 4 seats (humans and/or bots).  Solo tables are private (you + 3 bots).
// ---------------------------------------------------------------------------
sealed class TradersBarbariansTable
{
    enum Ph { Lobby, Setup, Play, Over }
    enum Sub { Roll, Main, Discard, Robber }
    record ChatLine(string N, string M, int Seat);

    static readonly int[] RoadCost = { 1, 1, 0, 0, 0 }, SettleCost = { 1, 1, 1, 1, 0 }, CityCost = { 0, 0, 0, 2, 3 }, DevCost = { 0, 0, 1, 1, 1 };
    static readonly int[] BridgeCost = { 1, 2, 0, 0, 0 }, CamelCost = { 0, 0, 1, 1, 0 }, SoldierCost = { 0, 0, 1, 1, 1 }, WagonCost = { 1, 0, 1, 1, 0 };
    static readonly string[] ScnIds = { "fishermen", "rivers", "caravans", "barbarians", "traders" };
    static readonly string[] ScnNames = { "Fishermen of Catan", "Rivers of Catan", "The Caravans", "Barbarian Attack", "Traders & Barbarians" };
    static readonly int[] ScnTarget = { 11, 12, 12, 10, 12 };      // victory points needed per scenario

    readonly object _lock = new();
    int _rollSeq, _rollBy;   // counts dice rolls (and who rolled) so clients can announce every roll, even two identical ones in a row
    readonly TbPl[] P = { new(), new(), new(), new() };
    readonly List<TClient> _spec = new();
    readonly bool _solo;
    readonly Random _rng = new();
    readonly List<string> _log = new();
    readonly List<ChatLine> _chat = new();

    Ph _ph = Ph.Lobby;
    Sub _sub = Sub.Roll, _afterRobber = Sub.Main;
    TbScn _scn = TbScn.Fishermen;
    int[] _hexRes = new int[19], _hexNum = new int[19], _portType = new int[9];
    int _robber;
    readonly int[] _vOwner = new int[54], _vLvl = new int[54], _eOwner = new int[72];
    List<int> _deck = new();
    int _cur, _setupStep, _lastSettle = -1, _d1, _d2, _freeRoads, _longHolder = -1, _armyHolder = -1, _winner = -1, _botTrades, _actions;
    bool _needRoad, _devPlayed;
    readonly int[] _discard = new int[4];
    TbOffer? _offer;

    // --- scenario state ---
    readonly int[][] _fishV = new int[4][];                 // 1: the two coast vertices touching each fish ground
    readonly int[] _fishN = new int[4];                     // 1: number on each fish ground
    int _boot = -1; bool _bootLake = true;                  // 1: Old Boot holder / still in the lake
    readonly bool[] _river = new bool[72], _bridge = new bool[72], _riverV = new bool[54];   // 2
    List<int> _oases = new(), _route = new();               // 3: oasis hexes, last caravan route
    int _van = -1;                                          // 3: hex the caravan stands on
    int[][] _camel = NewGrid();                             // 3: camels per hex per player; 4: soldiers per hex per player (_sold)
    int[][] _sold = NewGrid();
    int _barb, _barbHex = -1, _barbN;                       // 4: rolls until landing, target hex, attacks so far
    string _barbMsg = "";

    static int[][] NewGrid() => Enumerable.Range(0, 19).Select(_ => new int[4]).ToArray();

    public TradersBarbariansTable(bool solo, string? scenario = null)
    {
        _solo = solo;
        ParseScn(scenario);
        ClearBoard();
    }

    int Target => ScnTarget[(int)_scn];

    /// <summary>Accepts "rivers", "Rivers", or "1"; unknown text leaves the scenario unchanged.</summary>
    bool ParseScn(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return false;
        s = s.Trim().ToLowerInvariant();
        int i = Array.IndexOf(ScnIds, s);
        if (i < 0 && int.TryParse(s, out var n) && n >= 0 && n < 5) i = n;
        if (i < 0) return false;
        _scn = (TbScn)i; return true;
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
                names = P.Where(s => s.C != null).Select(s => s.Name).ToList(),
                scenario = ScnNames[(int)_scn]
            };
    }

    // ===================================================================
    //  NETWORKING (same shape as CatanTable)
    // ===================================================================

    /// <summary>Timer loop: advances bots / auto-trades every 700 ms.</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(700));
            while (await timer.WaitForNextTickAsync(ct))
                lock (_lock)
                {
                    try { if (Tick()) Broadcast(); }
                    catch (Exception ex) { Console.WriteLine("CatanTB tick error: " + ex); }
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
                try { using var doc = JsonDocument.Parse(buf.AsMemory(0, r.Count)); OnMessage(c, doc.RootElement); }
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
    static void Err(TClient c, string m) => c.Send(Json(new { t = "err", m }));

    // The fixed board geometry is sent once per connection.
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
            catch (Exception ex) { Console.WriteLine("CatanTB message error: " + ex); }
        }
    }

    void Join(TClient c, JsonElement m)
    {
        if (c.Seat != -1) return;
        var name = Clean(Str(m, "name"), 12);
        if (name.Length == 0) name = "Player";
        if (_solo) { ParseScn(Str(m, "scenario")); Seat(0, c, name); StartGame(); return; }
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
        for (int i = 0; i < 4; i++) P[i] = new TbPl();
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
        _robber = -1; _longHolder = _armyHolder = -1; _freeRoads = 0; _devPlayed = false; _needRoad = false; _actions = 0;
        Array.Fill(_hexRes, -1); Array.Clear(_hexNum);
        Array.Clear(_river); Array.Clear(_bridge); Array.Clear(_riverV);
        _oases = new(); _route = new(); _van = -1; _camel = NewGrid(); _sold = NewGrid();
        _boot = -1; _bootLake = true; _barb = 0; _barbHex = -1; _barbN = 0; _barbMsg = "";
        for (int i = 0; i < 4; i++) { _fishV[i] = new int[2]; _fishN[i] = 0; }
        _deck = new();
    }

    // ===================================================================
    //  MESSAGE HANDLING
    // ===================================================================

    /// <summary>The lowest-numbered human seat decides the scenario in a shared lobby.</summary>
    int FirstHuman() => Array.FindIndex(P, s => s.C != null);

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
            case "scenario":   // lobby only, first seated human only
                if (_ph == Ph.Lobby && !_solo)
                {
                    if (me != FirstHuman()) { Err(c, "Only the first player can choose the scenario."); return; }
                    ParseScn(Str(m, "s"));
                }
                return;
            case "start":
                if (_ph == Ph.Lobby) StartGame();
                return;
            case "again":
                if (_ph == Ph.Over)
                {
                    _ph = Ph.Lobby; ClearBoard();
                    for (int i = 0; i < 4; i++) { if (P[i].Bot) P[i] = new TbPl(); else P[i].ResetGame(); }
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
            // ---- scenario actions ----
            case "fish": err = SpendFish(me, Int(m, "o"), Int(m, "a")); break;
            case "bridge": err = PlaceBridge(me, Int(m, "e")); break;
            case "gold": err = SpendGold(me, Int(m, "res")); break;
            case "camel": err = PlaceCamel(me, Int(m, "h")); break;
            case "soldier": err = PlaceSoldier(me, Int(m, "h")); break;
            case "wbuy": err = BuyWagon(me); break;
            case "wagon": err = MoveWagon(me, Int(m, "i"), Int(m, "v")); break;
        }
        if (err != null) Err(c, err); else CheckWin();
    }

    void Log(string s) { _log.Add(s); if (_log.Count > 40) _log.RemoveAt(0); }

    // ===================================================================
    //  GAME FLOW
    // ===================================================================

    void StartGame()
    {
        for (int i = 0; i < 4; i++)
            if (!P[i].Taken) { P[i] = new TbPl { Taken = true, Bot = true, Name = "Bot " + (i + 1) }; }
            else P[i].ResetGame();
        ClearBoard();
        GenBoard();
        GenScenario();
        _log.Clear();
        _setupStep = 0; _cur = 0; _needRoad = false; _lastSettle = -1; _offer = null; _winner = -1; _botTrades = 0;
        _deck = Enumerable.Repeat(0, 14).Concat(Enumerable.Repeat(1, 5)).Concat(Enumerable.Repeat(2, 2)).Concat(Enumerable.Repeat(3, 2)).Concat(Enumerable.Repeat(4, 2))
            .OrderBy(_ => _rng.Next()).ToList();
        _ph = Ph.Setup;
        Log($"{ScnNames[(int)_scn]}: first to {Target} victory points wins. Place your first settlement.");
    }

    /// <summary>Standard Catan island: random terrain, numbers (no adjacent 6/8) and harbours.</summary>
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

    /// <summary>Builds the scenario-specific parts of the board (fish grounds, rivers, oases, barbarian target).</summary>
    void GenScenario()
    {
        switch (_scn)
        {
            case TbScn.Fishermen: GenFish(); break;
            case TbScn.Rivers: GenRivers(); break;
            case TbScn.Caravans: GenOases(); break;
            case TbScn.Barbarians: _barb = 10; _barbN = 0; PickBarbTarget(); break;
            case TbScn.Traders: break;   // wagons are handed out when setup ends
        }
    }

    int SetupPlayer(int step) => step < 4 ? step : 7 - step;
    static int Pips(int n) => n <= 0 ? 0 : 6 - Math.Abs(7 - n);

    bool VFree(int v) => _vOwner[v] < 0 && Geo.VNbr[v].All(n => _vOwner[n] < 0);
    /// <summary>In setup the new settlement must still have a free, non-river edge for its road.</summary>
    bool SetupOk(int v) => Geo.VEdges[v].Any(e => _eOwner[e] < 0 && !_river[e]);
    bool CanSettleAt(int p, int v, bool setup) => VFree(v) && (setup ? SetupOk(v) : Geo.VEdges[v].Any(e => _eOwner[e] == p));

    /// <summary>True when edge e touches p's building or connects to p's road (opponent buildings block).</summary>
    bool Connected(int p, int e)
    {
        foreach (var v in Geo.E[e])
        {
            if (_vOwner[v] == p) return true;
            if (_vOwner[v] >= 0) continue;
            if (Geo.VEdges[v].Any(x => x != e && _eOwner[x] == p)) return true;
        }
        return false;
    }
    bool CanRoadAt(int p, int e) => _eOwner[e] < 0 && !_river[e] && Connected(p, e);     // roads never on a river
    bool CanBridgeAt(int p, int e) => _scn == TbScn.Rivers && _river[e] && _eOwner[e] < 0 && Connected(p, e);   // bridges only on a river

    static bool Afford(TbPl p, int[] cost) { for (int i = 0; i < 5; i++) if (p.Hand[i] < cost[i]) return false; return true; }
    static void Pay(TbPl p, int[] cost) { for (int i = 0; i < 5; i++) p.Hand[i] -= cost[i]; }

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
            if (pl.FirstSettle < 0) pl.FirstSettle = v;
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
            if (_eOwner[ed] >= 0 || _river[ed] || !Geo.E[ed].Contains(_lastSettle)) return "Place a road (not on a river) next to your new settlement.";
            _eOwner[ed] = p; pl.Roads++; _needRoad = false;
            _setupStep++;
            if (_setupStep >= 8) EndSetup();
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

    /// <summary>Setup finished: scenario starting pieces are handed out and the first player rolls.</summary>
    void EndSetup()
    {
        _ph = Ph.Play; _cur = 0; _sub = Sub.Roll; _actions = 0;
        if (_scn == TbScn.Traders)
            foreach (var pl in P) if (pl.FirstSettle >= 0) pl.Wagons.Add(new TbWagon { Pos = pl.FirstSettle, Origin = pl.FirstSettle });
        Log("Setup done - " + P[0].Name + " rolls first.");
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
                foreach (var v in Geo.HexV[h])
                    if (_vOwner[v] >= 0)
                    {
                        P[_vOwner[v]].Hand[_hexRes[h]] += _vLvl[v];
                        if (_scn == TbScn.Rivers && _riverV[v]) { P[_vOwner[v]].Gold += _vLvl[v]; Log($"{P[_vOwner[v]].Name} panned {_vLvl[v]} gold from the river."); }
                    }
            }
            _sub = Sub.Main;
            if (_scn == TbScn.Fishermen) FishRoll(n);
        }
        if (_scn == TbScn.Rivers) PoorestBonus(p);
        if (_scn == TbScn.Barbarians) BarbTick();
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
            StealCard(p, vic);
            Log($"{P[p].Name} moved the robber and stole a card from {P[vic].Name}.");
        }
        else Log($"{P[p].Name} moved the robber.");
        _sub = _afterRobber;
        return null;
    }

    /// <summary>Moves one random card from victim to thief (caller checks the victim has cards).</summary>
    void StealCard(int thief, int victim)
    {
        var cards = Enumerable.Range(0, 5).SelectMany(r => Enumerable.Repeat(r, P[victim].Hand[r])).ToList();
        if (cards.Count == 0) return;
        int card = cards[_rng.Next(cards.Count)];
        P[victim].Hand[card]--; P[thief].Hand[card]++;
    }

    string? EndTurn(int p)
    {
        var e = Turn(p, Sub.Main); if (e != null) return e;
        if (_freeRoads > 0) return "Place your free roads first.";
        P[p].Dev.AddRange(P[p].DevNew); P[p].DevNew.Clear();
        foreach (var w in P[p].Wagons) w.Moved = false;
        P[p].Delivered = false;
        if (_scn == TbScn.Fishermen) PassBoot();
        if (_scn == TbScn.Caravans) MoveCaravan();
        _offer = null; _devPlayed = false; _botTrades = 0; _actions = 0;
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
        DrawDev(p);
        Log($"{pl.Name} bought a development card.");
        return null;
    }

    void DrawDev(int p) { int card = _deck[^1]; _deck.RemoveAt(_deck.Count - 1); P[p].DevNew.Add(card); }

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
        _offer = new TbOffer { From = p, Give = give, Get = get };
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

    // ===================================================================
    //  SCORING (base rules + scenario points)
    // ===================================================================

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

    /// <summary>Seat with the strictly highest value of f (at least min), else -1.</summary>
    int UniqueMax(Func<TbPl, int> f, int min)
    {
        int best = -1, bv = min - 1; bool tie = false;
        for (int i = 0; i < 4; i++)
        {
            int x = f(P[i]);
            if (x > bv) { bv = x; best = i; tie = false; }
            else if (x == bv && best >= 0) tie = true;
        }
        return tie ? -1 : best;
    }

    /// <summary>Victory points without hidden cards; scenario bonuses are added per scenario.</summary>
    int Vp(int p, bool hidden)
    {
        var s = P[p];
        int v = s.Settles + 2 * s.Cities + (_longHolder == p ? 2 : 0) + (_armyHolder == p ? 2 : 0);
        switch (_scn)
        {
            case TbScn.Fishermen: if (_boot == p) v -= 1; break;                          // the Old Boot costs a point
            case TbScn.Rivers: if (UniqueMax(x => x.Gold, 4) == p) v += 1; break;         // Wealthiest Settler
            case TbScn.Caravans: v += s.CP / 4; break;                                    // 4 caravan points = 1 VP
            case TbScn.Barbarians: v += s.Hero; break;                                    // 1 VP per defended attack
            case TbScn.Traders: v += s.Deliv / 3 + (UniqueMax(x => x.Deliv, 5) == p ? 2 : 0); break;   // 3 deliveries = 1 VP, Master Trader +2
        }
        if (hidden) v += s.Dev.Count(c => c == 1) + s.DevNew.Count(c => c == 1);
        return Math.Max(v, 0);
    }

    /// <summary>The current player wins first if they reached the target; otherwise anyone who did.</summary>
    void CheckWin()
    {
        if (_ph != Ph.Play) return;
        int w = Vp(_cur, true) >= Target ? _cur : Enumerable.Range(0, 4).FirstOrDefault(i => Vp(i, true) >= Target, -1);
        if (w < 0) return;
        _ph = Ph.Over; _winner = w; _offer = null;
        Log($"{P[w].Name} wins with {Vp(w, true)} victory points!");
    }

    // ===================================================================
    //  SCENARIO 1 - FISHERMEN OF CATAN
    //  Four fish grounds lie off the coast, each with a number.  When that number is
    //  rolled, settlements (1 token) and cities (2 tokens) on the two coast corners
    //  next to it catch fish.  Fish buy: 2 chase the robber away, 3 steal a card,
    //  4 take any resource, 5 build a free road, 7 draw a development card.
    //  The Old Boot (-1 VP) may turn up instead of a fish; it is passed to whoever is
    //  clearly ahead in victory points at the end of a turn.
    // ===================================================================

    void GenFish()
    {
        var coast = Enumerable.Range(0, 72).Where(e => TbGeo.EdgeHexCnt[e] == 1)
            .OrderBy(e => Math.Atan2((Geo.V[Geo.E[e][0]].Y + Geo.V[Geo.E[e][1]].Y) / 2, (Geo.V[Geo.E[e][0]].X + Geo.V[Geo.E[e][1]].X) / 2)).ToArray();
        var portEdges = Geo.PortV.Select(pv => TbGeo.EdgeIdx(pv[0], pv[1])).ToHashSet();
        int n = coast.Length, off = _rng.Next(n);
        var nums = new[] { 4, 5, 9, 10 }.OrderBy(_ => _rng.Next()).ToArray();
        for (int k = 0; k < 4; k++)
        {
            int idx = (off + k * n / 4) % n;
            while (portEdges.Contains(coast[idx])) idx = (idx + 1) % n;   // keep harbours clear
            _fishV[k] = new[] { Geo.E[coast[idx]][0], Geo.E[coast[idx]][1] };
            _fishN[k] = nums[k];
        }
    }

    bool IsFishV(int v) { for (int k = 0; k < 4; k++) if (_fishV[k] != null && (_fishV[k][0] == v || _fishV[k][1] == v)) return true; return false; }

    /// <summary>Dice rolled n: every matching fish ground pays its neighbouring buildings.</summary>
    void FishRoll(int n)
    {
        for (int k = 0; k < 4; k++)
        {
            if (_fishN[k] != n) continue;
            foreach (var v in _fishV[k])
            {
                int o = _vOwner[v]; if (o < 0) continue;
                for (int t = 0; t < _vLvl[v]; t++)
                {
                    if (_bootLake && _rng.NextDouble() < 0.12)   // the Old Boot is in the net!
                    {
                        _bootLake = false; _boot = o;
                        Log($"{P[o].Name} pulled up the Old Boot (-1 VP)!");
                    }
                    else { P[o].Fish++; Log($"{P[o].Name} caught a fish."); }
                }
            }
        }
    }

    /// <summary>At the end of a turn the Old Boot moves to a player with strictly more VP than its holder.</summary>
    void PassBoot()
    {
        if (_boot < 0) return;
        int Base(int i) => Vp(i, false) + (_boot == i ? 1 : 0);   // points ignoring the boot itself
        int best = -1, bv = Base(_boot);
        for (int i = 0; i < 4; i++) if (i != _boot && Base(i) > bv) { bv = Base(i); best = i; }
        if (best >= 0) { Log($"The Old Boot is passed from {P[_boot].Name} to {P[best].Name}."); _boot = best; }
    }

    string? SpendFish(int p, int opt, int a)
    {
        var e = Turn(p, Sub.Main); if (e != null) return e;
        if (_scn != TbScn.Fishermen) return "There are no fish in this scenario.";
        var pl = P[p];
        if (opt != 2 && opt != 3 && opt != 4 && opt != 5 && opt != 7) return "Choose a fish reward.";
        if (pl.Fish < opt) return $"You need {opt} fish.";
        switch (opt)
        {
            case 2:
                if (_robber < 0) return "The robber is already gone.";
                _robber = -1; Log($"{pl.Name} chased the robber away with 2 fish.");
                break;
            case 3:
                if (a < 0 || a > 3 || a == p || P[a].Cards == 0) return "Choose a player who has cards.";
                StealCard(p, a); Log($"{pl.Name} traded 3 fish to steal a card from {P[a].Name}.");
                break;
            case 4:
                if (a < 0 || a > 4) return "Choose a resource.";
                pl.Hand[a]++; Log($"{pl.Name} traded 4 fish for a resource.");
                break;
            case 5:
                if (pl.Roads >= 15 || !Enumerable.Range(0, 72).Any(x => CanRoadAt(p, x))) return "You have nowhere to build a road.";
                _freeRoads++; Log($"{pl.Name} traded 5 fish for a free road.");
                break;
            case 7:
                if (_deck.Count == 0) return "The development deck is empty.";
                DrawDev(p); Log($"{pl.Name} traded 7 fish for a development card.");
                break;
        }
        pl.Fish -= opt;
        return null;
    }

    // ===================================================================
    //  SCENARIO 2 - RIVERS OF CATAN
    //  Two rivers run along hex edges.  Roads cannot be built on a river edge; a
    //  BRIDGE (2 brick + 1 lumber) can, and counts for roads/Longest Road.  Buildings
    //  on a river corner earn GOLD whenever an adjacent hex number is rolled (a
    //  bridge also pays 1 gold).  2 gold buy any resource.  The Wealthiest Settler
    //  (strictly most gold, at least 4) gets +1 VP.  The Poorest Settler (unique
    //  fewest VP, 2+ behind the leader) receives a free card on each of their turns.
    // ===================================================================

    /// <summary>Random self-avoiding walks along inland edges, starting at the coast.</summary>
    void GenRivers()
    {
        int made = 0;
        for (int attempt = 0; attempt < 400 && made < 2; attempt++)
        {
            var starts = Enumerable.Range(0, 54).Where(v => TbGeo.CoastV[v] && !_riverV[v]).ToList();
            int cur = starts[_rng.Next(starts.Count)];
            var vs = new List<int> { cur }; var es = new List<int>();
            bool reachedCoast = false;
            for (int step = 0; step < 9; step++)
            {
                var opts = Geo.VEdges[cur].Where(e => TbGeo.EdgeHexCnt[e] == 2 && !es.Contains(e))
                    .Select(e => (e, o: Geo.E[e][0] == cur ? Geo.E[e][1] : Geo.E[e][0]))
                    .Where(t => !vs.Contains(t.o) && !_riverV[t.o]).ToList();
                if (opts.Count == 0) break;
                var pick = opts[_rng.Next(opts.Count)];
                es.Add(pick.e); vs.Add(pick.o); cur = pick.o;
                if (TbGeo.CoastV[cur]) { reachedCoast = true; break; }
            }
            if (es.Count < 4 || (!reachedCoast && es.Count < 5)) continue;
            foreach (var e in es) _river[e] = true;
            foreach (var v in vs) _riverV[v] = true;
            made++;
        }
    }

    string? PlaceBridge(int p, int ed)
    {
        var e = Turn(p, Sub.Main); if (e != null) return e;
        if (_scn != TbScn.Rivers) return "There are no rivers in this scenario.";
        if (ed < 0 || ed >= 72) return "Invalid spot.";
        var pl = P[p];
        if (pl.Bridges >= 4) return "No bridges left.";
        if (!Afford(pl, BridgeCost)) return "You can't afford a bridge.";
        if (!CanBridgeAt(p, ed)) return "You can't build a bridge there.";
        Pay(pl, BridgeCost); _eOwner[ed] = p; _bridge[ed] = true; pl.Bridges++; pl.Gold++;
        Log($"{pl.Name} built a bridge and earned 1 gold.");
        UpdateLongest();
        return null;
    }

    /// <summary>2 gold coins buy one resource of choice.</summary>
    string? SpendGold(int p, int res)
    {
        var e = Turn(p, Sub.Main); if (e != null) return e;
        if (_scn != TbScn.Rivers) return "There is no gold in this scenario.";
        if (res < 0 || res > 4) return "Choose a resource.";
        if (P[p].Gold < 2) return "You need 2 gold.";
        P[p].Gold -= 2; P[p].Hand[res]++;
        Log($"{P[p].Name} bought a resource with 2 gold.");
        return null;
    }

    /// <summary>Unique lowest public VP, at least 2 behind the leader; else -1.</summary>
    int Poorest()
    {
        var v = Enumerable.Range(0, 4).Select(i => Vp(i, false)).ToArray();
        int min = v.Min(), max = v.Max();
        if (max - min < 2 || v.Count(x => x == min) != 1) return -1;
        return Array.IndexOf(v, min);
    }

    void PoorestBonus(int p)
    {
        if (Poorest() != p) return;
        P[p].Hand[_rng.Next(5)]++;
        Log($"{P[p].Name} is the Poorest Settler and receives a free card.");
    }

    // ===================================================================
    //  SCENARIO 3 - THE CARAVANS
    //  Four oasis hexes dot the island and one caravan rests at an oasis.  A player may
    //  place a CAMEL (1 wool + 1 grain) on any other oasis = a vote for the next
    //  destination.  When a turn ends the oasis with the most camels wins the vote: the
    //  caravan walks the shortest hex route there.  Every building next to a hex of the
    //  route earns caravan points (1 per settlement, 2 per city), and each camel on the
    //  destination earns its owner 1 point.  4 caravan points = 1 VP.  Camels are then
    //  removed.  (No camels placed = the caravan stays.)
    // ===================================================================

    void GenOases()
    {
        var pool = Enumerable.Range(0, 19).Where(h => _hexRes[h] >= 0).OrderBy(_ => _rng.Next()).ToList();
        _oases = new();
        foreach (var h in pool)
            if (_oases.Count < 4 && _oases.All(o => TbGeo.HexDist(o, h) >= 2)) _oases.Add(h);
        _van = _oases[_rng.Next(_oases.Count)];
        _route = new() { _van };
    }

    string? PlaceCamel(int p, int h)
    {
        var e = Turn(p, Sub.Main); if (e != null) return e;
        if (_scn != TbScn.Caravans) return "There are no caravans in this scenario.";
        var pl = P[p];
        if (!_oases.Contains(h) || h == _van) return "Place camels on an oasis the caravan is not at.";
        if (pl.CamelsOut >= 4) return "You already have 4 camels out.";
        if (!Afford(pl, CamelCost)) return "A camel costs 1 wool and 1 grain.";
        Pay(pl, CamelCost); _camel[h][p]++; pl.CamelsOut++;
        Log($"{pl.Name} sent a camel to an oasis.");
        return null;
    }

    /// <summary>End of turn: the caravan travels to the oasis with the most camels and pays out along the route.</summary>
    void MoveCaravan()
    {
        int best = -1, bc = 0; var ties = new List<int>();
        foreach (var o in _oases)
        {
            if (o == _van) continue;
            int c = _camel[o].Sum();
            if (c > bc) { bc = c; ties.Clear(); ties.Add(o); }
            else if (c == bc && c > 0) ties.Add(o);
        }
        if (bc == 0 || ties.Count == 0) return;
        best = ties[_rng.Next(ties.Count)];
        var path = TbGeo.HexPath(_van, best);
        if (path.Count < 2) return;
        var gained = new int[4];
        foreach (var h in path.Skip(1))
            foreach (var v in Geo.HexV[h]) if (_vOwner[v] >= 0) gained[_vOwner[v]] += _vLvl[v];
        for (int i = 0; i < 4; i++) gained[i] += _camel[best][i];
        for (int i = 0; i < 4; i++) { P[i].CP += gained[i]; P[i].CamelsOut = 0; }
        _camel = NewGrid();
        _route = path; _van = best;
        Log("The caravan reached a new oasis. Points: " + string.Join(", ", Enumerable.Range(0, 4).Where(i => gained[i] > 0).Select(i => $"{P[i].Name} +{gained[i]}")) + ".");
    }

    // ===================================================================
    //  SCENARIO 4 - BARBARIAN ATTACK
    //  A countdown (8 rolls) ticks down on every dice roll.  At zero the barbarians land on the
    //  announced coast hex with a strength that grows every second attack (1,1,2,2,3,... max 5).  Players
    //  recruit SOLDIERS (1 wool + 1 grain + 1 ore) and place them on coast hexes.  All
    //  soldiers on the landing hex and its coastal neighbours defend together.  If they
    //  match the strength the attack fails and the best defenders earn a Hero point
    //  (1 VP).  Otherwise the weakest defender among those with buildings on the landing
    //  hex loses one city (reduced to a settlement) or settlement (destroyed), and the
    //  defending soldiers die.
    // ===================================================================

    int BarbStrength() => Math.Min(1 + _barbN / 2, 5);

    /// <summary>Zone of the landing = the target hex plus its coastal neighbours.</summary>
    IEnumerable<int> BarbZone(int h) => new[] { h }.Concat(Geo.HexAdj[h].Where(o => TbGeo.CoastHex[o]));

    /// <summary>Chooses the next coast hex (preferring one with buildings next to it).</summary>
    void PickBarbTarget()
    {
        var coast = Enumerable.Range(0, 19).Where(h => TbGeo.CoastHex[h]).ToList();
        var built = coast.Where(h => Geo.HexV[h].Any(v => _vOwner[v] >= 0)).ToList();
        var pool = built.Count > 0 ? built : coast;
        _barbHex = pool[_rng.Next(pool.Count)];
    }

    void BarbTick()
    {
        if (--_barb > 0) return;
        BarbAttack();
        _barb = 8; _barbN++; PickBarbTarget();
    }

    void BarbAttack()
    {
        int L = _barbHex, str = BarbStrength();
        var zone = BarbZone(L).ToList();
        var def = new int[4];
        foreach (var h in zone) for (int i = 0; i < 4; i++) def[i] += _sold[h][i];
        int total = def.Sum();
        if (total >= str)
        {
            int top = def.Max();
            var heroes = Enumerable.Range(0, 4).Where(i => def[i] == top && top > 0).ToList();
            foreach (var i in heroes) P[i].Hero++;
            _barbMsg = $"Barbarians (strength {str}) were driven off by {total} soldiers!";
            Log(_barbMsg + (heroes.Count > 0 ? " Heroes: " + string.Join(", ", heroes.Select(i => P[i].Name)) + " (+1 VP)." : ""));
            return;
        }
        // defeat: the weakest owner of a building on the landing hex loses one
        var owners = Geo.HexV[L].Select(v => _vOwner[v]).Where(o => o >= 0).Distinct().ToList();
        if (owners.Count == 0) { _barbMsg = $"Barbarians (strength {str}) landed on empty shores."; Log(_barbMsg); }
        else
        {
            int low = owners.Min(o => def[o]);
            var cand = owners.Where(o => def[o] == low).ToList();
            int victim = cand[_rng.Next(cand.Count)];
            var vs = Geo.HexV[L].Where(v => _vOwner[v] == victim).OrderByDescending(v => _vLvl[v]).ToList();
            int target = vs[0];
            if (_vLvl[target] == 2) { _vLvl[target] = 1; P[victim].Cities--; P[victim].Settles++; _barbMsg = $"Barbarians (strength {str}) sacked a city of {P[victim].Name}!"; }
            else { _vOwner[target] = -1; _vLvl[target] = 0; P[victim].Settles--; _barbMsg = $"Barbarians (strength {str}) burned a settlement of {P[victim].Name}!"; }
            Log(_barbMsg);
            UpdateLongest();
        }
        foreach (var h in zone) for (int i = 0; i < 4; i++) { P[i].Soldiers -= _sold[h][i]; _sold[h][i] = 0; }
    }

    string? PlaceSoldier(int p, int h)
    {
        var e = Turn(p, Sub.Main); if (e != null) return e;
        if (_scn != TbScn.Barbarians) return "There are no barbarians in this scenario.";
        var pl = P[p];
        if (h < 0 || h >= 19 || !TbGeo.CoastHex[h]) return "Soldiers guard coast hexes.";
        if (pl.Soldiers >= 6) return "You have 6 soldiers out already.";
        if (!Afford(pl, SoldierCost)) return "A soldier costs 1 wool, 1 grain and 1 ore.";
        Pay(pl, SoldierCost); _sold[h][p]++; pl.Soldiers++;
        Log($"{pl.Name} posted a soldier on the coast.");
        return null;
    }

    // ===================================================================
    //  SCENARIO 5 - TRADERS & BARBARIANS (wagons and trade routes)
    //  Every player starts with a WAGON at their first settlement (a second one can be
    //  bought for 1 lumber + 1 wool + 1 grain).  A wagon may move once per turn up to 4
    //  movement points (a road or bridge segment of any player costs 1, a dirt track without road 2).  Its cargo was loaded at its ORIGIN
    //  building.  Arriving at a different building whose route (origin <-> destination)
    //  you have not yet driven is a DELIVERY (one per player per turn): you get cargo cards (1 for a settlement, 2
    //  for a city), the destination's owner gets 1 card as a trade partner, and the
    //  wagon reloads there.  3 deliveries = 1 VP; the unique leader with 5+ deliveries
    //  is Master Trader (+2 VP).
    // ===================================================================

    static int RouteKey(int a, int b) => Math.Min(a, b) * 64 + Math.Max(a, b);

    /// <summary>BFS over the road network from a vertex; returns distance and predecessor tables.</summary>
    (int[] dist, int[] prev) RoadBfs(int from)
    {
        const int Far = 99;
        var dist = Enumerable.Repeat(Far, 54).ToArray(); var prev = Enumerable.Repeat(-1, 54).ToArray(); var done = new bool[54];
        dist[from] = 0;
        while (true)
        {
            int v = -1;
            for (int i = 0; i < 54; i++) if (!done[i] && dist[i] < Far && (v < 0 || dist[i] < dist[v])) v = i;
            if (v < 0) break;
            done[v] = true;
            foreach (var e in Geo.VEdges[v])
            {
                int o = Geo.E[e][0] == v ? Geo.E[e][1] : Geo.E[e][0], w = _eOwner[e] >= 0 ? 1 : 2;   // a road costs 1, a dirt track 2
                if (dist[v] + w < dist[o]) { dist[o] = dist[v] + w; prev[o] = v; }
            }
        }
        return (dist, prev);
    }

    bool IsDelivery(TbPl pl, TbWagon w, int v) =>
        !pl.Delivered && _vOwner[v] >= 0 && v != w.Origin && _vOwner[w.Origin] >= 0 && !pl.Routes.Contains(RouteKey(w.Origin, v));

    string? BuyWagon(int p)
    {
        var e = Turn(p, Sub.Main); if (e != null) return e;
        if (_scn != TbScn.Traders) return "There are no wagons in this scenario.";
        var pl = P[p];
        if (pl.Wagons.Count >= 2) return "You can have at most 2 wagons.";
        if (!Afford(pl, WagonCost)) return "A wagon costs 1 lumber, 1 wool and 1 grain.";
        int home = _vOwner[pl.FirstSettle] == p ? pl.FirstSettle : Enumerable.Range(0, 54).FirstOrDefault(v => _vOwner[v] == p, -1);
        if (home < 0) return "You have no building to host a wagon.";
        Pay(pl, WagonCost); pl.Wagons.Add(new TbWagon { Pos = home, Origin = home });
        Log($"{pl.Name} bought a wagon.");
        return null;
    }

    string? MoveWagon(int p, int i, int v)
    {
        var e = Turn(p, Sub.Main); if (e != null) return e;
        if (_scn != TbScn.Traders) return "There are no wagons in this scenario.";
        var pl = P[p];
        if (i < 0 || i >= pl.Wagons.Count || v < 0 || v >= 54) return "Invalid wagon move.";
        var w = pl.Wagons[i];
        if (w.Moved) return "That wagon has already moved this turn.";
        var (dist, _) = RoadBfs(w.Pos);
        if (v == w.Pos || dist[v] < 1 || dist[v] > 4) return "That is too far: a wagon travels 4 movement points (road 1, dirt track 2).";
        bool deliver = IsDelivery(pl, w, v);
        w.Moved = true; w.Pos = v;
        if (!deliver) { Log($"{pl.Name} moved a wagon."); return null; }
        int owner = _vOwner[v], cargo = CargoOf(w.Origin), qty = _vLvl[v];
        pl.Hand[cargo] += qty;
        if (owner != p) P[owner].Hand[cargo]++;
        pl.Routes.Add(RouteKey(w.Origin, v)); pl.Deliv++; pl.Delivered = true; w.Origin = v;
        Log($"{pl.Name} delivered goods to {(owner == p ? "their own" : P[owner].Name + "'s")} {(qty == 2 ? "city" : "settlement")} (+{qty} card{(qty > 1 ? "s" : "")}).");
        return null;
    }

    /// <summary>The cargo a wagon loaded at a building: a resource produced next to it.</summary>
    int CargoOf(int v)
    {
        var rs = Geo.VHexes[v].Select(h => _hexRes[h]).Where(r => r >= 0).ToList();
        return rs.Count > 0 ? rs[_rng.Next(rs.Count)] : _rng.Next(5);
    }

    // ===================================================================
    //  COMPUTER PLAYERS
    //  One action per 700 ms tick.  Each turn a bot is capped at 30 actions, after which
    //  it simply ends its turn, so a bot can never get stuck or loop.
    // ===================================================================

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

    /// <summary>Settlement quality: pips, resource variety, harbours plus scenario bonuses.</summary>
    double VScore(int v)
    {
        double s = 0; var kinds = new HashSet<int>();
        foreach (var h in Geo.VHexes[v]) if (_hexRes[h] >= 0) { s += Pips(_hexNum[h]); kinds.Add(_hexRes[h]); }
        s += kinds.Count * 1.5;
        if (Geo.VPort[v] >= 0) s += 1.5;
        if (_scn == TbScn.Rivers && _riverV[v]) s += 3;
        if (_scn == TbScn.Fishermen && IsFishV(v)) s += 3;
        if (_scn == TbScn.Caravans && Geo.VHexes[v].Any(h => _oases.Contains(h))) s += 2;
        return s;
    }

    int BestRoad(int p, int onlyAround = -1)
    {
        int best = -1; double bs = -1;
        for (int e = 0; e < 72; e++)
        {
            if (onlyAround >= 0 ? (_eOwner[e] >= 0 || _river[e] || !Geo.E[e].Contains(onlyAround)) : !CanRoadAt(p, e)) continue;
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

    int Weakest(TbPl pl, int skip = -1)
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
        if (++_actions > 30) { _freeRoads = 0; EndTurn(p); return; }   // hard cap: never loop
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
        if (_scn == TbScn.Barbarians && _barb <= 4 && BotScenario(p)) return;   // landing is near: defence comes first
        if (pl.Cities < 4 && Afford(pl, CityCost))
        {
            int best = -1; double bs = -1;
            for (int v = 0; v < 54; v++) if (_vOwner[v] == p && _vLvl[v] == 1 && VScore(v) > bs) { bs = VScore(v); best = v; }
            if (best >= 0 && PlaceCity(p, best) == null) return;
        }
        int spot = pl.Settles < 5 ? BestSettle(p, false) : -1;
        if (spot >= 0 && Afford(pl, SettleCost) && PlaceSettle(p, spot) == null) return;
        if (BotScenario(p)) return;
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

    /// <summary>Scenario-specific bot behaviour; returns true if it performed an action this tick.</summary>
    bool BotScenario(int p)
    {
        var pl = P[p];
        switch (_scn)
        {
            case TbScn.Fishermen:
                if (pl.Fish >= 7 && _deck.Count > 0 && SpendFish(p, 7, 0) == null) return true;
                if (pl.Fish >= 5 && pl.Roads < 13 && SpendFish(p, 5, 0) == null) return true;
                if (pl.Fish >= 4 && _rng.NextDouble() < 0.5 && SpendFish(p, 4, Weakest(pl)) == null) return true;
                if (pl.Fish >= 3 && _rng.NextDouble() < 0.4)
                {
                    var rich = Enumerable.Range(0, 4).Where(i => i != p && P[i].Cards > 0).OrderByDescending(i => P[i].Cards).ToList();
                    if (rich.Count > 0 && SpendFish(p, 3, rich[0]) == null) return true;
                }
                if (pl.Fish >= 2 && _robber >= 0 && Geo.HexV[_robber].Any(v => _vOwner[v] == p) && SpendFish(p, 2, 0) == null) return true;
                return false;

            case TbScn.Rivers:
                if (pl.Gold >= 2 && SpendGold(p, Weakest(pl)) == null) return true;
                if (pl.Bridges < 4 && Afford(pl, BridgeCost) && _rng.NextDouble() < 0.6)
                {
                    int best = -1; double bs = -1;
                    for (int e = 0; e < 72; e++)
                    {
                        if (!CanBridgeAt(p, e)) continue;
                        double s = _rng.NextDouble();
                        foreach (var v in Geo.E[e]) if (_vOwner[v] < 0 && VFree(v)) s += VScore(v);
                        if (s > bs) { bs = s; best = e; }
                    }
                    if (best >= 0 && PlaceBridge(p, best) == null) return true;
                }
                return false;

            case TbScn.Caravans:
                if (pl.CamelsOut < 4 && Afford(pl, CamelCost) && pl.Cards >= 4 && _rng.NextDouble() < 0.6)
                {
                    // vote for the oasis whose route passes the most of my buildings
                    int best = -1; double bs = -1;
                    foreach (var o in _oases)
                    {
                        if (o == _van) continue;
                        double s = _rng.NextDouble() + _camel[o][p] * 0.3;
                        foreach (var h in TbGeo.HexPath(_van, o).Skip(1))
                            foreach (var v in Geo.HexV[h]) if (_vOwner[v] == p) s += _vLvl[v]; else if (_vOwner[v] >= 0) s -= 0.4;
                        if (s > bs) { bs = s; best = o; }
                    }
                    if (best >= 0 && PlaceCamel(p, best) == null) return true;
                }
                return false;

            case TbScn.Barbarians:
                if (pl.Soldiers < 6 && Afford(pl, SoldierCost) && (_barb <= 4 || _rng.NextDouble() < 0.6))
                {
                    // post soldiers in the landing zone, preferring the hexes next to my own buildings
                    var zone = BarbZone(_barbHex).ToList();
                    int best = -1; double bs = -1;
                    for (int h = 0; h < 19; h++)
                    {
                        if (!TbGeo.CoastHex[h]) continue;
                        double s = _rng.NextDouble() + (zone.Contains(h) ? 4 : 0) + (h == _barbHex ? 2 : 0) + Geo.HexV[h].Count(v => _vOwner[v] == p) * 0.5;
                        if (s > bs) { bs = s; best = h; }
                    }
                    if (best >= 0 && PlaceSoldier(p, best) == null) return true;
                }
                return false;

            case TbScn.Traders:
                if (pl.Wagons.Count < 2 && Afford(pl, WagonCost) && _rng.NextDouble() < 0.6 && BuyWagon(p) == null) return true;
                for (int i = 0; i < pl.Wagons.Count; i++)
                {
                    var w = pl.Wagons[i];
                    if (w.Moved) continue;
                    var (dist, prev) = RoadBfs(w.Pos);
                    int dest = -1;
                    for (int v = 0; v < 54; v++)
                        if (dist[v] >= 1 && IsDelivery(pl, w, v) && (dest < 0 || dist[v] < dist[dest])) dest = v;
                    if (dest < 0) { w.Moved = true; continue; }   // nothing to deliver to: leave the wagon parked this turn
                    int step = dest;
                    while (dist[step] > 4) step = prev[step];     // walk back along the path to a spot within reach
                    if (MoveWagon(p, i, step) == null) return true;
                }
                return false;
        }
        return false;
    }

    // ===================================================================
    //  PER-VIEWER STATE (what each client may see)
    // ===================================================================

    /// <summary>Scenario-specific public state, shipped under "x" in every snapshot.</summary>
    object ScenarioState() => _scn switch
    {
        TbScn.Fishermen => new { fish = Enumerable.Range(0, 4).Select(k => new { v = _fishV[k], n = _fishN[k] }), boot = _boot, lake = _bootLake },
        TbScn.Rivers => new
        {
            river = Enumerable.Range(0, 72).Where(e => _river[e]),
            bridge = Enumerable.Range(0, 72).Where(e => _bridge[e]),
            wealthy = UniqueMax(x => x.Gold, 4),
            poor = Poorest()
        },
        TbScn.Caravans => new { oases = _oases, van = _van, camels = _camel, route = _route },
        TbScn.Barbarians => new { left = _barb, hex = _barbHex, str = BarbStrength(), n = _barbN, soldiers = _sold, zone = _barbHex >= 0 ? BarbZone(_barbHex).ToArray() : Array.Empty<int>(), msg = _barbMsg },
        _ => new
        {
            wagons = P.Select(s => s.Wagons.Select(w => new { pos = w.Pos, origin = w.Origin, moved = w.Moved })),
            master = UniqueMax(x => x.Deliv, 5)
        }
    };

    byte[] Snapshot(int v)
    {
        var sCand = new List<int>(); var cCand = new List<int>(); var rCand = new List<int>();
        var bCand = new List<int>(); var camCand = new List<int>(); var solCand = new List<int>();
        var wOpts = new List<object>();
        bool active = v < 4 && v == _cur;
        if (active && _ph == Ph.Setup)
        {
            if (!_needRoad) { for (int i = 0; i < 54; i++) if (VFree(i) && SetupOk(i)) sCand.Add(i); }
            else for (int e = 0; e < 72; e++) if (_eOwner[e] < 0 && !_river[e] && Geo.E[e].Contains(_lastSettle)) rCand.Add(e);
        }
        else if (active && _ph == Ph.Play && _sub == Sub.Main)
        {
            var pl = P[v];
            if (pl.Settles < 5 && Afford(pl, SettleCost)) for (int i = 0; i < 54; i++) if (CanSettleAt(v, i, false)) sCand.Add(i);
            if (pl.Cities < 4 && Afford(pl, CityCost)) for (int i = 0; i < 54; i++) if (_vOwner[i] == v && _vLvl[i] == 1) cCand.Add(i);
            if (pl.Roads < 15 && (_freeRoads > 0 || Afford(pl, RoadCost))) for (int e = 0; e < 72; e++) if (CanRoadAt(v, e)) rCand.Add(e);
            if (_scn == TbScn.Rivers && pl.Bridges < 4 && Afford(pl, BridgeCost)) for (int e = 0; e < 72; e++) if (CanBridgeAt(v, e)) bCand.Add(e);
            if (_scn == TbScn.Caravans && pl.CamelsOut < 4 && Afford(pl, CamelCost)) camCand.AddRange(_oases.Where(o => o != _van));
            if (_scn == TbScn.Barbarians && pl.Soldiers < 6 && Afford(pl, SoldierCost)) for (int h = 0; h < 19; h++) if (TbGeo.CoastHex[h]) solCand.Add(h);
            if (_scn == TbScn.Traders)
                for (int i = 0; i < pl.Wagons.Count; i++)
                {
                    var w = pl.Wagons[i];
                    var (dist, _) = RoadBfs(w.Pos);
                    var reach = w.Moved ? new List<int[]>() : Enumerable.Range(0, 54).Where(x => dist[x] >= 1 && dist[x] <= 4).Select(x => new[] { x, IsDelivery(pl, w, x) ? 1 : 0 }).ToList();
                    wOpts.Add(new { i, reach });
                }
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
            scn = (int)_scn,
            scnId = ScnIds[(int)_scn],
            scnName = ScnNames[(int)_scn],
            target = Target,
            canPick = _ph == Ph.Lobby && !_solo && v < 4 && v == FirstHuman(),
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
                disc = _discard[i],
                fish = s.Fish, gold = s.Gold, cp = s.CP, soldiers = s.Soldiers, hero = s.Hero, deliv = s.Deliv, wagons = s.Wagons.Count, camels = s.CamelsOut, bridges = s.Bridges
            }),
            needRoad = _needRoad,
            hand = me?.Hand,
            devs = me != null ? DevCounts(me.Dev) : null,
            devNew = me != null ? DevCounts(me.DevNew) : null,
            myVp = me != null ? Vp(v, true) : 0,
            rates = me != null ? Enumerable.Range(0, 5).Select(r => Rate(v, r)).ToArray() : null,
            canSettle = sCand, canCity = cCand, canRoad = rCand, canBridge = bCand, canCamel = camCand, canSoldier = solCand, wagonOpts = wOpts,
            x = ScenarioState(),
            eBridge = _bridge,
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
