using System.Net.WebSockets;
using System.Text.Json;
using CatanGame;   // read-only use of the standard 19-hex board geometry (Geo)
using TichuGame;   // reuses TClient (per-connection send queue)

namespace CatanCK;

// ===========================================================================
//  Catan: Cities & Knights - server engine
//  One table = 4 seats (humans and/or bots). The server is authoritative: clients only
//  send small "intent" messages and receive a full per-viewer snapshot after every change.
//
//  Hand indexes (everywhere, server and client):
//     0 lumber  1 brick  2 wool  3 grain  4 ore      (resources)
//     5 cloth   6 coin   7 paper                      (commodities)
//  City-improvement tracks / progress-card decks (same numbering):
//     0 Trade (yellow, cloth)   1 Politics (blue, coin)   2 Science (green, paper)
// ===========================================================================

// ---------------------------------------------------------------------------
// One seat at the table
// ---------------------------------------------------------------------------
sealed class CkPl
{
    public string Name = "";
    public TClient? C;
    public bool Taken, Bot;
    public int[] Hand = new int[8];                // 5 resources + 3 commodities
    public int[] Imp = new int[3];                 // improvement level (0-5) per track
    public List<int> Prog = new();                 // progress cards in hand (ids into CitiesKnightsTable.Cards)
    public int Roads, Settles, Cities, Walls, LongLen;
    public int Bonus;                              // permanent VPs: Defender of Catan, Constitution, Printer
    public bool Crane, Med, Fleet;                 // pending progress-card effects (Crane/Medicine until used, Fleet for this turn)
    public int Cards => Hand.Sum();
    public void ResetGame()
    {
        Hand = new int[8]; Imp = new int[3]; Prog = new();
        Roads = Settles = Cities = Walls = LongLen = Bonus = 0;
        Crane = Med = Fleet = false;
    }
}

// A pending player-to-player trade offer (arrays of 8 card counts)
sealed class CkOffer { public int From; public int[] Give = new int[8], Get = new int[8]; public bool BotsDone; }

// One progress-card type: Kind tells the client which parameter it must ask for
//   none | res (a = resource 0-4) | com (a = commodity 5-7) | player (a = seat) | hex (a = hex) | dice (a, b = 1-6)
sealed record CkCard(int Deck, string Name, string Kind, int Copies, string Text);

// ---------------------------------------------------------------------------
// The table: game rules + bots + networking
// ---------------------------------------------------------------------------
sealed class CitiesKnightsTable
{
    enum Ph { Lobby, Setup, Play, Over }
    enum Sub { Roll, Main, Discard, Robber }
    record ChatLine(string N, string M, int Seat);

    // ---- card costs (index = hand slot) ----
    static readonly int[] RoadCost = { 1, 1, 0, 0, 0, 0, 0, 0 }, SettleCost = { 1, 1, 1, 1, 0, 0, 0, 0 },
        CityCost = { 0, 0, 0, 2, 3, 0, 0, 0 }, MedCost = { 0, 0, 0, 1, 2, 0, 0, 0 },
        KnightCost = { 0, 0, 1, 0, 1, 0, 0, 0 }, ActivateCost = { 0, 0, 0, 1, 0, 0, 0, 0 }, WallCost = { 0, 2, 0, 0, 0, 0, 0, 0 };

    const int WinVp = 13, MaxKnights = 6, ShipSteps = 7, BotActionCap = 45;

    // ---- progress card catalogue (deck 0 Trade, 1 Politics, 2 Science) ----
    public static readonly CkCard[] Cards =
    {
        new(0, "Resource Monopoly", "res",    3, "Name a resource: every opponent gives you up to 2 of it."),
        new(0, "Trade Monopoly",    "com",    3, "Name a commodity: every opponent gives you 1."),
        new(0, "Master Merchant",   "player", 2, "Take 2 random cards from an opponent."),
        new(0, "Merchant Fleet",    "none",   2, "This turn all bank trades are 2:1."),
        new(0, "Merchant",          "hex",    3, "Place the merchant next to your buildings: +1 VP and 2:1 for that resource."),
        new(0, "Trade Caravan",     "none",   2, "Gain 1 cloth, 1 coin and 1 paper."),
        new(1, "Bishop",            "none",   2, "Move the robber and steal a card (robber must be active)."),
        new(1, "Deserter",          "player", 2, "Remove one of an opponent's knights and place a free basic knight."),
        new(1, "Warlord",           "none",   2, "Activate all your knights for free."),
        new(1, "Constitution",      "none",   1, "+1 victory point."),
        new(1, "Saboteur",          "none",   2, "Every player with at least your VP discards half their cards."),
        new(1, "Spy",               "player", 3, "Steal a random progress card from an opponent."),
        new(1, "Wedding",           "none",   2, "Every player with more VP gives you 2 cards."),
        new(2, "Alchemist",         "dice",   2, "Before rolling: choose both production dice."),
        new(2, "Crane",             "none",   2, "Your next city improvement costs 1 commodity less."),
        new(2, "Engineer",          "none",   1, "Build a city wall for free."),
        new(2, "Medicine",          "none",   2, "Your next city costs only 2 ore + 1 grain."),
        new(2, "Irrigation",        "none",   2, "Gain 2 grain for each field next to your buildings."),
        new(2, "Mining",            "none",   2, "Gain 2 ore for each mountain next to your buildings."),
        new(2, "Printer",           "none",   1, "+1 victory point."),
        new(2, "Smith",             "none",   2, "Promote up to 2 of your knights for free."),
        new(2, "Road Building",     "none",   2, "Build 2 roads for free."),
    };
    // card ids used by name in the code below
    const int C_ResMono = 0, C_ComMono = 1, C_Master = 2, C_Fleet = 3, C_Merchant = 4, C_Caravan = 5, C_Bishop = 6, C_Deserter = 7,
        C_Warlord = 8, C_Constitution = 9, C_Saboteur = 10, C_Spy = 11, C_Wedding = 12, C_Alchemist = 13, C_Crane = 14, C_Engineer = 15,
        C_Medicine = 16, C_Irrigation = 17, C_Mining = 18, C_Printer = 19, C_Smith = 20, C_RoadBuild = 21;

    readonly object _lock = new();
    int _rollSeq, _rollBy;   // counts dice rolls (and who rolled) so clients can announce every roll, even two identical ones in a row
    readonly CkPl[] P = { new(), new(), new(), new() };
    readonly List<TClient> _spec = new();
    readonly bool _solo;
    readonly Random _rng = new();
    readonly List<string> _log = new();
    readonly List<ChatLine> _chat = new();
    readonly int _tickMs;

    Ph _ph = Ph.Lobby;
    Sub _sub = Sub.Roll, _afterRobber = Sub.Main;
    int[] _hexRes = new int[19], _hexNum = new int[19], _portType = new int[9];
    int _robber;
    bool _robberActive;                                   // the robber only starts working after the first barbarian attack
    readonly int[] _vOwner = new int[54], _vLvl = new int[54], _eOwner = new int[72];
    readonly bool[] _vWall = new bool[54];                // city wall on a city
    readonly int[] _kOwner = new int[54], _kLvl = new int[54];   // knight on an intersection: owner (-1 none) and level 1-3
    readonly bool[] _kAct = new bool[54], _kFresh = new bool[54]; // activated / activated-this-turn (cannot act yet)
    readonly int[] _metroOwner = new int[3], _metroV = new int[3];
    readonly List<int>[] _decks = { new(), new(), new() };
    int _cur, _setupStep, _lastSettle = -1, _d1, _d2, _ev, _freeRoads, _freeKnights, _longHolder = -1, _winner = -1, _botTrades, _botActs;
    int _ship, _forceD1, _forceD2, _merchHex = -1, _merchOwner = -1;
    string _lastAttack = "";
    bool _needRoad;
    readonly int[] _discard = new int[4];
    CkOffer? _offer;

    public CitiesKnightsTable(bool solo)
    {
        _solo = solo;
        // CK_TICK_MS lets test scripts speed the bots up; normal play uses 700 ms
        _tickMs = int.TryParse(Environment.GetEnvironmentVariable("CK_TICK_MS"), out var t) && t >= 20 ? t : 700;
        ClearBoard();
    }

    // Lobby entry for GET /api/catan-ck/tables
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

    // ======================================================================
    //  Networking
    // ======================================================================

    // Bot / timer loop: one bot action per tick, under the table lock
    public async Task RunAsync(CancellationToken ct)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(_tickMs));
            while (await timer.WaitForNextTickAsync(ct))
                lock (_lock)
                {
                    try { if (Tick()) Broadcast(); }
                    catch (Exception ex) { Console.WriteLine("CK tick error: " + ex); }
                }
        }
        catch (OperationCanceledException) { }
    }

    // One WebSocket connection: read messages until it closes, then free the seat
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

    // Static data sent once on connect: board geometry plus the progress-card catalogue
    static byte[] GeoMessage() => Json(new
    {
        t = "geo",
        v = Geo.V.Select(p => new[] { Math.Round(p.X, 3), Math.Round(p.Y, 3) }),
        e = Geo.E,
        hexes = Enumerable.Range(0, 19).Select(h => new { v = Geo.HexV[h], x = Math.Round(Geo.HexC[h].X, 3), y = Math.Round(Geo.HexC[h].Y, 3) }),
        ports = Geo.PortV,
        cards = Cards.Select(c => new { d = c.Deck, n = c.Name, k = c.Kind, t = c.Text })
    });

    void Broadcast()
    {
        for (int i = 0; i < 4; i++) P[i].C?.Send(Snapshot(i));
        foreach (var c in _spec) c.Send(Snapshot(4));
    }

    // ---- defensive JSON readers: wrong types simply give the default ----
    static string Clean(string? s, int max) => new string((s ?? "").Where(ch => !char.IsControl(ch)).Take(max).ToArray()).Trim();
    static int Int(JsonElement m, string key, int def = -1) =>
        m.ValueKind == JsonValueKind.Object && m.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : def;
    static string Str(JsonElement m, string key) =>
        m.ValueKind == JsonValueKind.Object && m.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
    static int[]? Ints(JsonElement m, string key)
    {
        if (m.ValueKind != JsonValueKind.Object || !m.TryGetProperty(key, out var v) || v.ValueKind != JsonValueKind.Array || v.GetArrayLength() != 8) return null;
        var a = new int[8]; int i = 0;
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
            catch (Exception ex) { Console.WriteLine("CK message error: " + ex); }
        }
    }

    // ---- seating ----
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

    // A connection closed: in a running game a bot takes the seat so nobody is blocked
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
                s.Bot = true; s.Name += " (bot)";
                if (_offer?.From == seat) _offer = null;
                if (_ph == Ph.Play && _sub == Sub.Discard && _discard[seat] > 0) { AutoDiscard(seat); AfterDiscards(); }
            }
            else { s.Taken = false; s.Name = ""; s.Bot = false; }
            if (P.All(x => x.C == null)) ResetAll();
            Broadcast();
        }
    }

    void ResetAll()
    {
        _ph = Ph.Lobby; _offer = null; _winner = -1;
        for (int i = 0; i < 4; i++) P[i] = new CkPl();
        ClearBoard();
        foreach (var sp in _spec.ToList())
        {
            int free = Array.FindIndex(P, x => !x.Taken);
            if (free < 0) break;
            _spec.Remove(sp);
            Seat(free, sp, "Player");
        }
    }

    // Wipes every piece of per-game board state
    void ClearBoard()
    {
        Array.Fill(_vOwner, -1); Array.Fill(_vLvl, 0); Array.Fill(_eOwner, -1); Array.Fill(_vWall, false);
        Array.Fill(_kOwner, -1); Array.Fill(_kLvl, 0); Array.Fill(_kAct, false); Array.Fill(_kFresh, false);
        Array.Fill(_metroOwner, -1); Array.Fill(_metroV, -1);
        Array.Clear(_discard);
        _robber = -1; _robberActive = false; _longHolder = -1; _freeRoads = _freeKnights = 0; _needRoad = false;
        _ship = 0; _forceD1 = _forceD2 = 0; _merchHex = _merchOwner = -1; _lastAttack = ""; _d1 = _d2 = _ev = 0; _botActs = 0;
        Array.Fill(_hexRes, -1); Array.Clear(_hexNum);
        foreach (var d in _decks) d.Clear();
    }

    // ======================================================================
    //  Message dispatch (validates seat and phase; the per-action methods validate the rest)
    // ======================================================================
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
                    for (int i = 0; i < 4; i++) { if (P[i].Bot) P[i] = new CkPl(); else P[i].ResetGame(); }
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
            case "knight": err = PlaceKnight(me, Int(m, "v")); break;
            case "kact": err = ActivateKnight(me, Int(m, "v")); break;
            case "kup": err = PromoteKnight(me, Int(m, "v"), false); break;
            case "kmove": err = MoveKnight(me, Int(m, "from"), Int(m, "to")); break;
            case "kchase": err = ChaseRobber(me, Int(m, "v")); break;
            case "wall": err = BuildWall(me, Int(m, "v")); break;
            case "improve": err = Improve(me, Int(m, "track")); break;
            case "pc": err = PlayProgress(me, Int(m, "card"), Int(m, "a"), Int(m, "b")); break;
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

    // ======================================================================
    //  Game flow
    // ======================================================================

    // Empty seats become bots, a fresh island is generated, progress decks are shuffled
    void StartGame()
    {
        for (int i = 0; i < 4; i++)
            if (!P[i].Taken) P[i] = new CkPl { Taken = true, Bot = true, Name = "Bot " + (i + 1) };
            else P[i].ResetGame();
        ClearBoard();
        GenBoard();
        _log.Clear();
        _setupStep = 0; _cur = 0; _needRoad = false; _lastSettle = -1; _offer = null; _winner = -1; _botTrades = 0;
        for (int id = 0; id < Cards.Length; id++)
            for (int k = 0; k < Cards[id].Copies; k++) _decks[Cards[id].Deck].Add(id);
        for (int d = 0; d < 3; d++) _decks[d] = _decks[d].OrderBy(_ => _rng.Next()).ToList();
        _ph = Ph.Setup;
        Log("The game begins. Place your first settlement (your second piece will be a city).");
    }

    // Random standard island: 19 hexes, number tokens (no adjacent 6/8), 9 harbours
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

    // Snake order: 0 1 2 3 3 2 1 0
    int SetupPlayer(int step) => step < 4 ? step : 7 - step;
    static int Pips(int n) => n <= 0 ? 0 : 6 - Math.Abs(7 - n);

    // A spot for a new settlement: empty (no building, no knight) and no building next to it
    bool VFree(int v) => _vOwner[v] < 0 && _kOwner[v] < 0 && Geo.VNbr[v].All(n => _vOwner[n] < 0);
    bool CanSettleAt(int p, int v, bool setup) => VFree(v) && (setup || Geo.VEdges[v].Any(e => _eOwner[e] == p));

    // A road may be built next to your own road/building, but an opponent's building cuts the connection
    bool CanRoadAt(int p, int e)
    {
        if (_eOwner[e] >= 0) return false;
        foreach (var v in Geo.E[e])
        {
            if (_vOwner[v] == p) return true;
            if (_vOwner[v] >= 0) continue;
            if (Geo.VEdges[v].Any(x => x != e && _eOwner[x] == p)) return true;
        }
        return false;
    }

    static bool Afford(CkPl p, int[] cost) { for (int i = 0; i < 8; i++) if (p.Hand[i] < cost[i]) return false; return true; }
    static void Pay(CkPl p, int[] cost) { for (int i = 0; i < 8; i++) p.Hand[i] -= cost[i]; }
    static int[] CostOf(CkPl p) => p.Med ? MedCost : CityCost;

    string? Turn(int me, Sub s) =>
        _ph != Ph.Play ? "The game hasn't started." :
        me != _cur ? "It isn't your turn." :
        _sub != s ? "You can't do that right now." : null;

    // ---- building ----
    // Setup: first round a settlement, second round a CITY (which also pays out the neighbouring hexes)
    string? PlaceSettle(int p, int v)
    {
        if (v < 0 || v >= 54) return "Invalid spot.";
        var pl = P[p];
        if (_ph == Ph.Setup)
        {
            if (p != _cur || _needRoad) return "It isn't your turn to place a piece.";
            if (!CanSettleAt(p, v, true)) return "You can't build there.";
            bool city = _setupStep >= 4;
            _vOwner[v] = p; _vLvl[v] = city ? 2 : 1;
            if (city) pl.Cities++; else pl.Settles++;
            if (city)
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
        var cost = CostOf(pl);
        if (!Afford(pl, cost)) return "You can't afford a city.";
        Pay(pl, cost); pl.Med = false;
        _vLvl[v] = 2; pl.Settles--; pl.Cities++;
        Log($"{pl.Name} upgraded to a city.");
        UpdateMetros();
        return null;
    }

    string? PlaceRoad(int p, int ed)
    {
        if (ed < 0 || ed >= 72) return "Invalid spot.";
        var pl = P[p];
        if (_ph == Ph.Setup)
        {
            if (p != _cur || !_needRoad) return "It isn't your turn to place a road.";
            if (_eOwner[ed] >= 0 || !Geo.E[ed].Contains(_lastSettle)) return "Place the road next to your new piece.";
            _eOwner[ed] = p; pl.Roads++; _needRoad = false;
            _setupStep++;
            if (_setupStep >= 8) { _ph = Ph.Play; _cur = 0; _sub = Sub.Roll; _botActs = 0; Log("Setup done - " + P[0].Name + " rolls first."); }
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

    string? BuildWall(int p, int v)
    {
        var e = Turn(p, Sub.Main); if (e != null) return e;
        var pl = P[p];
        if (v < 0 || v >= 54 || _vOwner[v] != p || _vLvl[v] != 2) return "You need one of your cities there.";
        if (_vWall[v]) return "That city already has a wall.";
        if (pl.Walls >= 3) return "You can only have 3 city walls.";
        if (!Afford(pl, WallCost)) return "A city wall costs 2 brick.";
        Pay(pl, WallCost); _vWall[v] = true; pl.Walls++;
        Log($"{pl.Name} built a city wall.");
        return null;
    }

    // ======================================================================
    //  City improvements and metropolises
    // ======================================================================

    // Level L -> L+1 costs (L+1) commodities of the track's kind (Crane: 1 less)
    int ImproveCost(CkPl pl, int t) => Math.Max(1, pl.Imp[t] + 1 - (pl.Crane ? 1 : 0));

    string? Improve(int p, int t)
    {
        var e = Turn(p, Sub.Main); if (e != null) return e;
        var pl = P[p];
        if (t < 0 || t > 2) return "Unknown improvement.";
        if (pl.Cities == 0) return "You need a city to improve.";
        if (pl.Imp[t] >= 5) return "That track is already at the top level.";
        int cost = ImproveCost(pl, t), ci = 5 + t;
        if (pl.Hand[ci] < cost) return $"You need {cost} {CommName(ci)} for that improvement.";
        pl.Hand[ci] -= cost; pl.Crane = false; pl.Imp[t]++;
        Log($"{pl.Name} improved {TrackName(t)} to level {pl.Imp[t]}.");
        UpdateMetros();
        return null;
    }

    static string TrackName(int t) => t == 0 ? "Trade" : t == 1 ? "Politics" : "Science";
    static string CommName(int i) => i == 5 ? "cloth" : i == 6 ? "coin" : "paper";

    // Re-evaluates who owns each Metropolis. Level 4 lets a player claim an unowned one (it sits on one of his
    // cities); a player who reaches a strictly higher level than the owner steals it. Owners that lost
    // the city (or the level) forfeit it.
    void UpdateMetros()
    {
        for (int t = 0; t < 3; t++)
        {
            int owner = _metroOwner[t];
            if (owner >= 0 && (P[owner].Imp[t] < 4 || _metroV[t] < 0 || _vOwner[_metroV[t]] != owner || _vLvl[_metroV[t]] != 2))
            { owner = -1; _metroOwner[t] = -1; _metroV[t] = -1; }
            int best = -1, bl = owner >= 0 ? P[owner].Imp[t] : 3;     // challenger must beat the owner / reach level 4
            for (int k = 0; k < 4; k++)
            {
                int q = (_cur + k) % 4;
                if (q == owner || P[q].Imp[t] <= bl || FreeCityFor(q) < 0) continue;
                best = q; bl = P[q].Imp[t];
            }
            if (best < 0) continue;
            _metroOwner[t] = best; _metroV[t] = FreeCityFor(best);
            Log($"{P[best].Name} {(owner >= 0 ? "takes" : "founds")} the {TrackName(t)} Metropolis!");
        }
    }

    // One of q's cities that is not yet a metropolis (highest pip count first)
    int FreeCityFor(int q)
    {
        int best = -1; double bs = -1;
        for (int v = 0; v < 54; v++)
            if (_vOwner[v] == q && _vLvl[v] == 2 && !_metroV.Contains(v)) { double s = VScore(v); if (s > bs) { bs = s; best = v; } }
        return best;
    }

    // ======================================================================
    //  Knights
    // ======================================================================
    int KnightCount(int p) { int n = 0; for (int v = 0; v < 54; v++) if (_kOwner[v] == p) n++; return n; }
    int KnightStr(int p) { int n = 0; for (int v = 0; v < 54; v++) if (_kOwner[v] == p && _kAct[v]) n += _kLvl[v]; return n; }
    int KnightStrAll(int p) { int n = 0; for (int v = 0; v < 54; v++) if (_kOwner[v] == p) n += _kLvl[v]; return n; }

    // Free intersections next to one of p's roads
    List<int> KnightSpots(int p)
    {
        var l = new List<int>();
        for (int v = 0; v < 54; v++)
            if (_vOwner[v] < 0 && _kOwner[v] < 0 && Geo.VEdges[v].Any(e => _eOwner[e] == p)) l.Add(v);
        return l;
    }

    // Build a knight (1 wool + 1 ore) - or place a free one (Deserter card). New knights are inactive.
    string? PlaceKnight(int p, int v)
    {
        var e = Turn(p, Sub.Main); if (e != null) return e;
        var pl = P[p];
        if (v < 0 || v >= 54) return "Invalid spot.";
        if (KnightCount(p) >= MaxKnights) return "You have no knights left.";
        if (_vOwner[v] >= 0 || _kOwner[v] >= 0 || !Geo.VEdges[v].Any(x => _eOwner[x] == p)) return "Knights go on empty intersections next to your roads.";
        if (_freeKnights > 0) _freeKnights--;
        else
        {
            if (!Afford(pl, KnightCost)) return "A knight costs 1 wool + 1 ore.";
            Pay(pl, KnightCost);
        }
        _kOwner[v] = p; _kLvl[v] = 1; _kAct[v] = false; _kFresh[v] = false;
        Log($"{pl.Name} recruited a knight.");
        return null;
    }

    string? ActivateKnight(int p, int v)
    {
        var e = Turn(p, Sub.Main); if (e != null) return e;
        if (v < 0 || v >= 54 || _kOwner[v] != p) return "That isn't your knight.";
        if (_kAct[v]) return "That knight is already active.";
        if (!Afford(P[p], ActivateCost)) return "Activating a knight costs 1 grain.";
        Pay(P[p], ActivateCost);
        _kAct[v] = true; _kFresh[v] = true;      // fresh: it may not move or chase the robber until next turn
        Log($"{P[p].Name} activated a knight.");
        return null;
    }

    // Basic -> strong -> mighty. Mighty needs the Politics level 3 ability (Fortress). free = Smith card.
    string? PromoteKnight(int p, int v, bool free)
    {
        if (!free) { var e = Turn(p, Sub.Main); if (e != null) return e; }
        if (v < 0 || v >= 54 || _kOwner[v] != p) return "That isn't your knight.";
        if (_kLvl[v] >= 3) return "That knight is already mighty.";
        if (_kLvl[v] == 2 && P[p].Imp[1] < 3) return "Mighty knights need Politics level 3 (Fortress).";
        if (!free)
        {
            if (!Afford(P[p], KnightCost)) return "Promoting costs 1 wool + 1 ore.";
            Pay(P[p], KnightCost);
        }
        _kLvl[v]++;
        Log($"{P[p].Name} promoted a knight to {(_kLvl[v] == 2 ? "strong" : "mighty")}.");
        return null;
    }

    // All intersections knight `from` could move to along p's own roads (empty spots, or weaker enemy knights to displace)
    List<int> KnightTargets(int p, int from)
    {
        var res = new List<int>(); var seen = new HashSet<int> { from }; var q = new Queue<int>(); q.Enqueue(from);
        while (q.Count > 0)
        {
            int v = q.Dequeue();
            foreach (var ed in Geo.VEdges[v])
            {
                if (_eOwner[ed] != p) continue;
                int o = Geo.E[ed][0] == v ? Geo.E[ed][1] : Geo.E[ed][0];
                if (!seen.Add(o)) continue;
                if (_vOwner[o] >= 0 && _vOwner[o] != p) continue;                       // enemy building blocks the way
                if (_kOwner[o] >= 0 && _kOwner[o] != p) { if (_kLvl[o] < _kLvl[from]) res.Add(o); continue; }   // displace weaker, never pass
                if (_vOwner[o] == p || _kOwner[o] == p) { q.Enqueue(o); continue; }    // pass through own pieces, can't stop there
                res.Add(o); q.Enqueue(o);
            }
        }
        return res;
    }

    // Move an active knight; it becomes inactive. A weaker enemy knight there is pushed to the nearest free spot of its owner.
    string? MoveKnight(int p, int from, int to)
    {
        var e = Turn(p, Sub.Main); if (e != null) return e;
        if (from < 0 || from >= 54 || to < 0 || to >= 54 || _kOwner[from] != p) return "That isn't your knight.";
        if (!_kAct[from] || _kFresh[from]) return "Only an active knight that wasn't activated this turn can move.";
        if (!KnightTargets(p, from).Contains(to)) return "That knight can't go there.";
        int lvl = _kLvl[from], eo = _kOwner[to], el = _kLvl[to];
        _kOwner[from] = -1; _kLvl[from] = 0; _kAct[from] = false; _kFresh[from] = false;
        _kOwner[to] = p; _kLvl[to] = lvl; _kAct[to] = false; _kFresh[to] = false;
        if (eo >= 0)
        {
            Log($"{P[p].Name}'s knight chased away a knight of {P[eo].Name}.");
            Relocate(eo, to, el);
        }
        else Log($"{P[p].Name} moved a knight.");
        return null;
    }

    // Puts a displaced knight on the nearest free intersection along its owner's roads (or removes it if there is none)
    void Relocate(int owner, int start, int lvl)
    {
        var seen = new HashSet<int> { start }; var q = new Queue<int>(); q.Enqueue(start);
        while (q.Count > 0)
        {
            int v = q.Dequeue();
            foreach (var ed in Geo.VEdges[v])
            {
                if (_eOwner[ed] != owner) continue;
                int o = Geo.E[ed][0] == v ? Geo.E[ed][1] : Geo.E[ed][0];
                if (!seen.Add(o)) continue;
                if (_vOwner[o] < 0 && _kOwner[o] < 0) { _kOwner[o] = owner; _kLvl[o] = lvl; _kAct[o] = false; _kFresh[o] = false; return; }
                if (_vOwner[o] < 0 || _vOwner[o] == owner) q.Enqueue(o);
            }
        }
    }

    // An active knight next to the robber's hex can drive the robber away (the knight becomes inactive)
    string? ChaseRobber(int p, int v)
    {
        var e = Turn(p, Sub.Main); if (e != null) return e;
        if (v < 0 || v >= 54 || _kOwner[v] != p) return "That isn't your knight.";
        if (!_robberActive) return "The robber is not active yet (it wakes up after the first barbarian attack).";
        if (!_kAct[v] || _kFresh[v]) return "Only an active knight that wasn't activated this turn can do that.";
        if (!Geo.VHexes[v].Contains(_robber)) return "That knight isn't next to the robber.";
        _kAct[v] = false;
        _afterRobber = Sub.Main; _sub = Sub.Robber;
        Log($"{P[p].Name}'s knight chases the robber!");
        return null;
    }

    // ======================================================================
    //  Dice, production, barbarians, progress-card draws
    // ======================================================================
    // Yellow + red die = production number, red die also gates progress draws; event die: 0-2 ship, 3 science, 4 politics, 5 trade.
    string? Roll(int p)
    {
        var e = Turn(p, Sub.Roll); if (e != null) return e;
        _d1 = _forceD1 > 0 ? _forceD1 : _rng.Next(1, 7);
        _d2 = _forceD2 > 0 ? _forceD2 : _rng.Next(1, 7);
        _forceD1 = _forceD2 = 0;
        _ev = _rng.Next(0, 6); _rollSeq++; _rollBy = p;
        int n = _d1 + _d2;
        Log($"{P[p].Name} rolled {n} ({_d1}+{_d2}), event: {EventName(_ev)}.");

        // 1. the barbarian ship moves first (and may attack before anything is produced)
        if (_ev < 3)
        {
            _ship++;
            if (_ship >= ShipSteps) Attack();
            else Log($"The barbarian ship sails closer ({_ship}/{ShipSteps}).");
        }

        // 2. production (or the 7)
        if (n == 7)
        {
            for (int i = 0; i < 4; i++) _discard[i] = P[i].Cards > HandLimit(i) ? P[i].Cards / 2 : 0;
            for (int i = 0; i < 4; i++) if (_discard[i] > 0 && P[i].C == null) AutoDiscard(i);
            _afterRobber = Sub.Main;
            if (_discard.Any(d => d > 0)) _sub = Sub.Discard; else AfterDiscards();
        }
        else { Produce(n); _sub = Sub.Main; }

        // 3. city gate: progress cards for players whose improvement level is high enough
        if (_ev >= 3)
        {
            int t = _ev == 5 ? 0 : _ev == 4 ? 1 : 2;   // yellow = Trade, blue = Politics, green = Science
            for (int k = 0; k < 4; k++)
            {
                int q = (_cur + k) % 4;
                if (P[q].Imp[t] >= 1 && _d1 <= P[q].Imp[t] + 1) DrawProgress(q, t);
            }
        }
        return null;
    }

    static string EventName(int ev) => ev < 3 ? "barbarian ship" : ev == 3 ? "Science gate" : ev == 4 ? "Politics gate" : "Trade gate";

    int HandLimit(int p) => 7 + 2 * P[p].Walls;

    // Hex production: settlements give the plain resource; cities give 2 of it (hills, fields) or resource + commodity
    // (forest: lumber+paper, pasture: wool+cloth) or 2 coin (mountains, no ore).
    void Produce(int n)
    {
        var got = new bool[4];
        for (int h = 0; h < 19; h++)
        {
            if (_hexNum[h] != n || (h == _robber && _robberActive) || _hexRes[h] < 0) continue;
            int r = _hexRes[h];
            foreach (var v in Geo.HexV[h])
            {
                int o = _vOwner[v]; if (o < 0) continue;
                var hand = P[o].Hand;
                got[o] = true;
                if (_vLvl[v] == 1) { hand[r]++; continue; }
                switch (r)
                {
                    case 0: hand[0]++; hand[7]++; break;       // forest: lumber + paper
                    case 2: hand[2]++; hand[5]++; break;       // pasture: wool + cloth
                    case 4: hand[6] += 2; break;               // mountains: 2 coin
                    default: hand[r] += 2; break;              // hills / fields
                }
            }
        }
        // Science level 3 "Aqueduct": a player who received nothing gets 1 resource (the one he has least of)
        for (int i = 0; i < 4; i++)
            if (!got[i] && P[i].Imp[2] >= 3)
            {
                int best = 0;
                for (int r = 1; r < 5; r++) if (P[i].Hand[r] < P[i].Hand[best]) best = r;
                P[i].Hand[best]++;
                Log($"{P[i].Name}'s aqueduct provides 1 {Res(best)}.");
            }
    }

    static string Res(int r) => new[] { "lumber", "brick", "wool", "grain", "ore", "cloth", "coin", "paper" }[r];

    void DrawProgress(int p, int deck)
    {
        if (_decks[deck].Count == 0) return;
        int id = _decks[deck][^1]; _decks[deck].RemoveAt(_decks[deck].Count - 1);
        var pl = P[p];
        if (pl.Prog.Count >= 4) { Log($"{pl.Name} had to discard a progress card (hand limit 4)."); pl.Prog.RemoveAt(0); }
        pl.Prog.Add(id);
        Log($"{pl.Name} drew a {TrackName(deck)} progress card.");
    }

    // After the 6th... 7th ship step: barbarians (strength = cities on the board) meet the active knights.
    void Attack()
    {
        int barb = P.Sum(x => x.Cities);
        var str = Enumerable.Range(0, 4).Select(KnightStr).ToArray();
        int def = str.Sum();
        if (def >= barb)
        {
            _lastAttack = $"Barbarians ({barb}) were beaten by the knights ({def})!";
            int max = str.Max();
            if (max > 0)
            {
                var top = Enumerable.Range(0, 4).Where(i => str[i] == max).ToList();
                if (top.Count == 1) { P[top[0]].Bonus++; Log($"{P[top[0]].Name} is Defender of Catan (+1 VP)!"); }
                else foreach (var i in top) DrawProgress(i, _rng.Next(3));
            }
        }
        else
        {
            _lastAttack = $"Barbarians ({barb}) overran the knights ({def})!";
            var withCity = Enumerable.Range(0, 4).Where(i => P[i].Cities > 0).ToList();
            if (withCity.Count > 0)
            {
                int min = withCity.Min(i => str[i]);
                foreach (var i in withCity.Where(i => str[i] == min)) LoseCity(i);
            }
        }
        Log(_lastAttack);
        for (int v = 0; v < 54; v++) { _kAct[v] = false; _kFresh[v] = false; }   // all knights tire out
        _ship = 0; _robberActive = true;
        UpdateMetros();
    }

    // A pillaged city goes back to being a settlement (metropolises are immune; the wall is lost)
    void LoseCity(int p)
    {
        var cand = Enumerable.Range(0, 54).Where(v => _vOwner[v] == p && _vLvl[v] == 2 && !_metroV.Contains(v)).ToList();
        if (cand.Count == 0) { Log($"{P[p].Name}'s cities are all metropolises and survive."); return; }
        int c = cand[_rng.Next(cand.Count)];
        _vLvl[c] = 1; P[p].Cities--; P[p].Settles++;
        if (_vWall[c]) { _vWall[c] = false; P[p].Walls--; }
        Log($"{P[p].Name} lost a city to the barbarians!");
    }

    // ======================================================================
    //  Discarding and the robber
    // ======================================================================
    void AutoDiscard(int i)
    {
        int need = _discard[i];
        while (need-- > 0)
        {
            var have = Enumerable.Range(0, 8).Where(r => P[i].Hand[r] > 0).ToList();
            if (have.Count == 0) break;
            P[i].Hand[have[_rng.Next(have.Count)]]--;
        }
        Log($"{P[i].Name} discarded {_discard[i]} cards.");
        _discard[i] = 0;
    }

    // When nobody still has to discard: move on to the robber (if it is awake) or straight to the main phase
    void AfterDiscards()
    {
        if (_ph != Ph.Play) return;
        if (_discard.Any(d => d > 0)) { _sub = Sub.Discard; return; }
        _sub = _robberActive ? Sub.Robber : Sub.Main;
        if (_sub == Sub.Robber) _afterRobber = Sub.Main;
    }

    string? DoDiscard(int me, int[]? cards)
    {
        if (_ph != Ph.Play || _sub != Sub.Discard || _discard[me] <= 0) return "You don't have to discard.";
        if (cards == null || cards.Sum() != _discard[me]) return $"Choose exactly {_discard[me]} cards.";
        for (int r = 0; r < 8; r++) if (cards[r] > P[me].Hand[r]) return "You don't have those cards.";
        for (int r = 0; r < 8; r++) P[me].Hand[r] -= cards[r];
        Log($"{P[me].Name} discarded {_discard[me]} cards.");
        _discard[me] = 0;
        AfterDiscards();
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
            int card = RandomCard(vic);
            P[vic].Hand[card]--; P[p].Hand[card]++;
            Log($"{P[p].Name} moved the robber and stole a card from {P[vic].Name}.");
        }
        else Log($"{P[p].Name} moved the robber.");
        _sub = _afterRobber;
        return null;
    }

    // A random card (weighted by count) from a player's hand, or -1
    int RandomCard(int p)
    {
        var cards = Enumerable.Range(0, 8).SelectMany(r => Enumerable.Repeat(r, P[p].Hand[r])).ToList();
        return cards.Count == 0 ? -1 : cards[_rng.Next(cards.Count)];
    }

    // Steals up to n random cards from `from` to `to`
    int Steal(int from, int to, int n)
    {
        int got = 0;
        for (int i = 0; i < n; i++)
        {
            int c = RandomCard(from);
            if (c < 0) break;
            P[from].Hand[c]--; P[to].Hand[c]++; got++;
        }
        return got;
    }

    string? EndTurn(int p)
    {
        var e = Turn(p, Sub.Main); if (e != null) return e;
        for (int v = 0; v < 54; v++) _kFresh[v] = false;
        P[p].Fleet = false;
        _offer = null; _botTrades = 0; _botActs = 0; _freeRoads = 0; _freeKnights = 0;
        _cur = (_cur + 1) % 4; _sub = Sub.Roll;
        return null;
    }

    // ======================================================================
    //  Progress cards
    // ======================================================================
    string? PlayProgress(int p, int card, int a, int b)
    {
        if (_ph != Ph.Play || p != _cur) return "It isn't your turn.";
        if (card < 0 || card >= Cards.Length) return "Unknown card.";
        var pl = P[p]; var def = Cards[card];
        if (!pl.Prog.Contains(card)) return "You don't have that card.";
        if (card == C_Alchemist ? _sub != Sub.Roll : _sub != Sub.Main) return card == C_Alchemist ? "Play the Alchemist before rolling." : "You can't play that now.";
        if (_freeRoads > 0 || _freeKnights > 0) return "Place your free pieces first.";

        // ---- validate parameters and preconditions (nothing is spent until everything passes) ----
        switch (def.Kind)
        {
            case "res": if (a < 0 || a > 4) return "Choose a resource."; break;
            case "com": if (a < 5 || a > 7) return "Choose a commodity."; break;
            case "player": if (a < 0 || a > 3 || a == p || !P[a].Taken) return "Choose an opponent."; break;
            case "hex": if (a < 0 || a > 18) return "Choose a hex."; break;
            case "dice": if (a < 1 || a > 6 || b < 1 || b > 6) return "Choose two dice values."; break;
        }
        switch (card)
        {
            case C_Master: if (P[a].Cards == 0) return "That player has no cards."; break;
            case C_Merchant: if (!Geo.HexV[a].Any(v => _vOwner[v] == p)) return "The merchant must go next to one of your buildings."; break;
            case C_Bishop: if (!_robberActive) return "The robber isn't active yet."; break;
            case C_Deserter: if (KnightCount(a) == 0) return "That player has no knights."; break;
            case C_Spy: if (P[a].Prog.Count == 0) return "That player has no progress cards."; break;
            case C_Engineer: if (pl.Walls >= 3 || !Enumerable.Range(0, 54).Any(v => _vOwner[v] == p && _vLvl[v] == 2 && !_vWall[v])) return "You have no city to wall."; break;
            case C_Smith: if (!Enumerable.Range(0, 54).Any(v => _kOwner[v] == p && CanFreePromote(p, v))) return "You have no knight to promote."; break;
            case C_RoadBuild: if (pl.Roads >= 15 || !Enumerable.Range(0, 72).Any(x => CanRoadAt(p, x))) return "You have nowhere to build a road."; break;
        }

        pl.Prog.Remove(card);
        Log($"{pl.Name} played {def.Name}.");
        switch (card)
        {
            case C_ResMono:
                { int got = 0; for (int i = 0; i < 4; i++) if (i != p) { int t = Math.Min(2, P[i].Hand[a]); P[i].Hand[a] -= t; pl.Hand[a] += t; got += t; } Log($"...taking {got} {Res(a)}."); break; }
            case C_ComMono:
                { int got = 0; for (int i = 0; i < 4; i++) if (i != p) { int t = Math.Min(1, P[i].Hand[a]); P[i].Hand[a] -= t; pl.Hand[a] += t; got += t; } Log($"...taking {got} {Res(a)}."); break; }
            case C_Master: Steal(a, p, 2); break;
            case C_Fleet: pl.Fleet = true; break;
            case C_Merchant: _merchHex = a; _merchOwner = p; break;
            case C_Caravan: pl.Hand[5]++; pl.Hand[6]++; pl.Hand[7]++; break;
            case C_Bishop: _afterRobber = Sub.Main; _sub = Sub.Robber; break;
            case C_Deserter:
                {
                    int bv = -1;
                    for (int v = 0; v < 54; v++) if (_kOwner[v] == a && (bv < 0 || _kLvl[v] > _kLvl[bv])) bv = v;
                    _kOwner[bv] = -1; _kLvl[bv] = 0; _kAct[bv] = false; _kFresh[bv] = false;
                    if (KnightCount(p) < MaxKnights && KnightSpots(p).Count > 0) _freeKnights = 1;
                    break;
                }
            case C_Warlord: for (int v = 0; v < 54; v++) if (_kOwner[v] == p) _kAct[v] = true; break;
            case C_Constitution: case C_Printer: pl.Bonus++; break;
            case C_Saboteur:
                {
                    int my = Vp(p);
                    for (int i = 0; i < 4; i++)
                        if (i != p && Vp(i) >= my) { int n = P[i].Cards / 2; for (int k = 0; k < n; k++) { int c = RandomCard(i); if (c >= 0) P[i].Hand[c]--; } }
                    break;
                }
            case C_Spy:
                { int i = _rng.Next(P[a].Prog.Count); int id = P[a].Prog[i]; P[a].Prog.RemoveAt(i); if (pl.Prog.Count >= 4) pl.Prog.RemoveAt(0); pl.Prog.Add(id); break; }
            case C_Wedding:
                { int my = Vp(p); for (int i = 0; i < 4; i++) if (i != p && Vp(i) > my) Steal(i, p, 2); break; }
            case C_Alchemist: _forceD1 = a; _forceD2 = b; break;
            case C_Crane: pl.Crane = true; break;
            case C_Engineer:
                {
                    int v = Enumerable.Range(0, 54).First(x => _vOwner[x] == p && _vLvl[x] == 2 && !_vWall[x]);
                    _vWall[v] = true; pl.Walls++; break;
                }
            case C_Medicine: pl.Med = true; break;
            case C_Irrigation: pl.Hand[3] += 2 * AdjacentHexes(p, 3); break;
            case C_Mining: pl.Hand[4] += 2 * AdjacentHexes(p, 4); break;
            case C_Smith:
                for (int k = 0; k < 2; k++)
                {
                    int bv = -1;
                    for (int v = 0; v < 54; v++) if (_kOwner[v] == p && CanFreePromote(p, v) && (bv < 0 || _kLvl[v] < _kLvl[bv])) bv = v;
                    if (bv >= 0) PromoteKnight(p, bv, true);
                }
                break;
            case C_RoadBuild: _freeRoads = Math.Min(2, 15 - pl.Roads); break;
        }
        UpdateMetros();
        return null;
    }

    bool CanFreePromote(int p, int v) => _kLvl[v] < 3 && (_kLvl[v] < 2 || P[p].Imp[1] >= 3);

    // Number of (building, hex of resource r) pairs for player p
    int AdjacentHexes(int p, int r)
    {
        int n = 0;
        for (int v = 0; v < 54; v++) if (_vOwner[v] == p) foreach (var h in Geo.VHexes[v]) if (_hexRes[h] == r) n++;
        return n;
    }

    // ======================================================================
    //  Trading
    // ======================================================================
    // Bank rate for giving one card type. Resources: 4:1, 3:1 / 2:1 harbours. Commodities: 4:1, 3:1 with a general
    // harbour, 2:1 with Trade level 3 (Trading House). Merchant Fleet: everything 2:1. Merchant hex: that resource 2:1.
    int Rate(int p, int give)
    {
        if (P[p].Fleet) return 2;
        int rate = 4;
        for (int v = 0; v < 54; v++)
        {
            if (_vOwner[v] != p || Geo.VPort[v] < 0) continue;
            int t = _portType[Geo.VPort[v]];
            if (t == 5) rate = Math.Min(rate, 3); else if (t == give) rate = 2;
        }
        if (give >= 5 && P[p].Imp[0] >= 3) rate = 2;
        if (give < 5 && _merchOwner == p && _merchHex >= 0 && _hexRes[_merchHex] == give) rate = 2;
        return rate;
    }

    string? Bank(int p, int give, int get)
    {
        var e = Turn(p, Sub.Main); if (e != null) return e;
        if (give < 0 || give > 7 || get < 0 || get > 7 || give == get) return "Choose two different cards.";
        int rate = Rate(p, give);
        if (P[p].Hand[give] < rate) return $"You need {rate} of that card to trade with the bank.";
        P[p].Hand[give] -= rate; P[p].Hand[get]++;
        Log($"{P[p].Name} traded {rate} for 1 with the bank.");
        return null;
    }

    string? MakeOffer(int p, int[]? give, int[]? get)
    {
        var e = Turn(p, Sub.Main); if (e != null) return e;
        if (give == null || get == null || give.Sum() == 0 || get.Sum() == 0) return "Offer something and ask for something.";
        for (int r = 0; r < 8; r++)
        {
            if (give[r] > P[p].Hand[r]) return "You don't have those cards.";
            if (give[r] > 0 && get[r] > 0) return "You can't offer and ask for the same card.";
        }
        _offer = new CkOffer { From = p, Give = give, Get = get };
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
        for (int r = 0; r < 8; r++) if (a.Hand[r] < o.Give[r] || b.Hand[r] < o.Get[r]) return "The trade is no longer possible.";
        for (int r = 0; r < 8; r++) { a.Hand[r] += o.Get[r] - o.Give[r]; b.Hand[r] += o.Give[r] - o.Get[r]; }
        Log($"{b.Name} accepted {a.Name}'s trade.");
        _offer = null;
        return null;
    }

    // ======================================================================
    //  Scoring
    // ======================================================================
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

    int Metros(int p) => _metroOwner.Count(o => o == p);

    // All VPs are public in Cities & Knights (progress VP cards are played openly)
    int Vp(int p)
    {
        var s = P[p];
        return s.Settles + 2 * s.Cities + 2 * Metros(p) + s.Bonus + (_longHolder == p ? 2 : 0) + (_merchOwner == p ? 1 : 0);
    }

    void CheckWin()
    {
        if (_ph != Ph.Play || Vp(_cur) < WinVp) return;
        _ph = Ph.Over; _winner = _cur; _offer = null;
        Log($"{P[_cur].Name} wins with {Vp(_cur)} victory points!");
    }

    // ======================================================================
    //  Computer players
    // ======================================================================
    bool Tick()
    {
        if (_ph != Ph.Setup && _ph != Ph.Play) return false;
        // safety net: a seat without a human never blocks the discard phase
        if (_ph == Ph.Play && _sub == Sub.Discard)
        {
            bool any = false;
            for (int i = 0; i < 4; i++) if (_discard[i] > 0 && P[i].C == null) { AutoDiscard(i); any = true; }
            if (any) { AfterDiscards(); return true; }
        }
        if (_offer != null && !_offer.BotsDone) { BotsRespond(); return true; }
        if (!P[_cur].Bot) return false;
        BotStep();
        return true;
    }

    // Bots accept a human offer when they can pay and the deal is not worse than 1:1 in card count
    void BotsRespond()
    {
        var o = _offer!; o.BotsDone = true;
        for (int s = 0; s < 4; s++)
        {
            if (s == o.From || !P[s].Bot) continue;
            bool can = Enumerable.Range(0, 8).All(r => P[s].Hand[r] >= o.Get[r]);
            if (can && o.Give.Sum() >= o.Get.Sum() && _rng.NextDouble() < 0.6) { ExecuteTrade(s); return; }
        }
    }

    // Value of an intersection: pips of neighbouring hexes + variety + harbour bonus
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

    int BestKnightSpot(int p)
    {
        int best = -1; double bs = -1;
        foreach (var v in KnightSpots(p))
        {
            double s = _rng.NextDouble() * 2;
            foreach (var n in Geo.VNbr[v]) if (_vOwner[n] == p) s += 3;      // guard our own buildings
            s += VScore(v) * 0.2;
            if (s > bs) { bs = s; best = v; }
        }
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
        if (MoveRobber(p, best) != null) { _sub = Sub.Main; }   // can never happen, but never leave a bot stuck
    }

    // What the bots want to hold in total to survive an attack: about a quarter of the barbarian strength, plus one
    int WantStrength() => P.Sum(x => x.Cities) / 4 + 1;

    // One bot decision per tick, in priority order. Every branch returns after a successful action; the per-turn
    // action cap guarantees a turn always ends.
    void BotMain(int p)
    {
        var pl = P[p];
        if (++_botActs > BotActionCap) { EndTurn(p); return; }

        if (_freeRoads > 0)
        {
            int fr = BestRoad(p);
            if (fr >= 0 && PlaceRoad(p, fr) == null) return;
            _freeRoads = 0;
        }
        if (_freeKnights > 0)
        {
            int ks = BestKnightSpot(p);
            if (ks >= 0 && PlaceKnight(p, ks) == null) return;
            _freeKnights = 0;
        }
        if (BotPlayCard(p)) return;

        // chase the robber off our production hex with an active knight
        if (_robberActive && Geo.HexV[_robber].Any(v => _vOwner[v] == p))
            for (int v = 0; v < 54; v++)
                if (_kOwner[v] == p && _kAct[v] && !_kFresh[v] && Geo.VHexes[v].Contains(_robber) && ChaseRobber(p, v) == null) return;

        // city upgrade
        var cc = CostOf(pl);
        if (pl.Cities < 4 && Afford(pl, cc))
        {
            int best = -1; double bs = -1;
            for (int v = 0; v < 54; v++) if (_vOwner[v] == p && _vLvl[v] == 1 && VScore(v) > bs) { bs = VScore(v); best = v; }
            if (best >= 0 && PlaceCity(p, best) == null) return;
        }

        // knights: activate when the barbarians come close, recruit/promote to keep up
        int str = KnightStrAll(p);
        if (_ship >= 3)
            for (int v = 0; v < 54; v++)
                if (_kOwner[v] == p && !_kAct[v] && pl.Hand[3] >= 1 && (pl.Hand[3] > 2 || pl.Cities == 4 || !Afford(pl, CityCost)) && ActivateKnight(p, v) == null) return;
        if (str < WantStrength() + (_ship >= 4 ? 1 : 0) && Afford(pl, KnightCost))
        {
            if (KnightCount(p) < MaxKnights && (KnightCount(p) < 2 || _rng.Next(2) == 0))
            { int ks = BestKnightSpot(p); if (ks >= 0 && PlaceKnight(p, ks) == null) return; }
            for (int v = 0; v < 54; v++) if (_kOwner[v] == p && PromoteKnight(p, v, false) == null) return;
        }

        // settlement
        int spot = pl.Settles < 5 ? BestSettle(p, false) : -1;
        if (spot >= 0 && Afford(pl, SettleCost) && PlaceSettle(p, spot) == null) return;

        // city improvement: cheapest affordable level, rotating the preferred track by seat
        if (pl.Cities > 0)
        {
            int bt = -1, bl = 99;
            for (int k = 0; k < 3; k++)
            {
                int t = (p + k) % 3;
                if (pl.Imp[t] < 5 && pl.Hand[5 + t] >= ImproveCost(pl, t) && pl.Imp[t] < bl) { bl = pl.Imp[t]; bt = t; }
            }
            if (bt >= 0 && Improve(p, bt) == null) return;
        }

        // wall when the hand is getting big
        if (pl.Cards >= HandLimit(p) - 1 && Afford(pl, WallCost))
        {
            int cv = Enumerable.Range(0, 54).FirstOrDefault(v => _vOwner[v] == p && _vLvl[v] == 2 && !_vWall[v], -1);
            if (cv >= 0 && BuildWall(p, cv) == null) return;
        }
        if (pl.Roads < 15 && Afford(pl, RoadCost) && (spot < 0 || pl.Cards > 7))
        {
            int e = BestRoad(p);
            if (e >= 0 && PlaceRoad(p, e) == null) return;
        }

        // bank trade toward the next goal (a bank trade never changes the total number of goals reachable, capped to 4)
        if (_botTrades < 4)
        {
            var need = new int[8];
            if (pl.Cities < 4 && pl.Settles > 0) Array.Copy(cc, need, 8);
            else if (spot >= 0) Array.Copy(SettleCost, need, 8);
            else if (pl.Cities > 0 && pl.Imp.Min() < 5) { int t = Enumerable.Range(0, 3).OrderBy(x => pl.Imp[x]).First(); need[5 + t] = ImproveCost(pl, t); }
            else Array.Copy(KnightCost, need, 8);
            int miss = Enumerable.Range(0, 8).FirstOrDefault(r => pl.Hand[r] < need[r], -1);
            if (miss >= 0)
                for (int r = 0; r < 8; r++)
                    if (r != miss && pl.Hand[r] - need[r] >= Rate(p, r) && Bank(p, r, miss) == null) { _botTrades++; return; }
        }
        EndTurn(p);
    }

    // Decides whether a bot plays one of its progress cards now; returns true if it did
    bool BotPlayCard(int p)
    {
        var pl = P[p];
        foreach (var card in pl.Prog.Distinct().ToList())
        {
            int a = 0, b = 0; bool ok = false;
            int mine = Vp(p);
            switch (card)
            {
                case C_ResMono:
                    { int best = -1, bn = 3; for (int r = 0; r < 5; r++) { int s = 0; for (int i = 0; i < 4; i++) if (i != p) s += Math.Min(2, P[i].Hand[r]); if (s > bn) { bn = s; best = r; } } ok = best >= 0; a = best; break; }
                case C_ComMono:
                    { int best = -1, bn = 1; for (int r = 5; r < 8; r++) { int s = 0; for (int i = 0; i < 4; i++) if (i != p) s += Math.Min(1, P[i].Hand[r]); if (s > bn) { bn = s; best = r; } } ok = best >= 0; a = best; break; }
                case C_Master:
                    { a = Enumerable.Range(0, 4).Where(i => i != p).OrderByDescending(i => P[i].Cards).First(); ok = P[a].Cards >= 3; break; }
                case C_Fleet: ok = pl.Cards >= 8; break;
                case C_Merchant:
                    {
                        double bs = -1;
                        for (int h = 0; h < 19; h++) if (_hexRes[h] >= 0 && Geo.HexV[h].Any(v => _vOwner[v] == p)) { double s = Pips(_hexNum[h]) + _rng.NextDouble(); if (s > bs) { bs = s; a = h; } }
                        ok = bs >= 0 && _merchOwner != p; break;
                    }
                case C_Caravan: ok = true; break;
                case C_Bishop: ok = _robberActive && Geo.HexV[_robber].All(v => _vOwner[v] != p); break;
                case C_Deserter:
                    {
                        var tg = Enumerable.Range(0, 4).Where(i => i != p && KnightCount(i) > 0).OrderByDescending(KnightStr).ToList();
                        ok = tg.Count > 0 && KnightCount(p) < MaxKnights && KnightSpots(p).Count > 0; if (ok) a = tg[0]; break;
                    }
                case C_Warlord: ok = _ship >= 2 && Enumerable.Range(0, 54).Any(v => _kOwner[v] == p && !_kAct[v]); break;
                case C_Constitution: case C_Printer: ok = true; break;
                case C_Saboteur: ok = Enumerable.Range(0, 4).Count(i => i != p && Vp(i) >= mine && P[i].Cards >= 4) >= 2; break;
                case C_Spy: { var tg = Enumerable.Range(0, 4).Where(i => i != p && P[i].Prog.Count > 0).ToList(); ok = tg.Count > 0; if (ok) a = tg[_rng.Next(tg.Count)]; break; }
                case C_Wedding: ok = Enumerable.Range(0, 4).Any(i => i != p && Vp(i) > mine && P[i].Cards >= 2); break;
                case C_Crane: ok = pl.Cities > 0 && Enumerable.Range(0, 3).Any(t => pl.Imp[t] < 5 && pl.Hand[5 + t] == pl.Imp[t]); break;
                case C_Engineer: ok = pl.Walls < 3 && Enumerable.Range(0, 54).Any(v => _vOwner[v] == p && _vLvl[v] == 2 && !_vWall[v]); break;
                case C_Medicine: ok = pl.Cities < 4 && pl.Settles > 0 && !pl.Med && Afford(pl, MedCost); break;
                case C_Irrigation: ok = AdjacentHexes(p, 3) > 0; break;
                case C_Mining: ok = AdjacentHexes(p, 4) > 0; break;
                case C_Smith: ok = Enumerable.Range(0, 54).Any(v => _kOwner[v] == p && CanFreePromote(p, v)); break;
                case C_RoadBuild: ok = pl.Roads <= 12 && BestRoad(p) >= 0; break;
                default: ok = false; break;      // Alchemist is only legal before the roll: bots just keep it
            }
            if (ok && PlayProgress(p, card, a, b) == null) return true;
        }
        return false;
    }

    // ======================================================================
    //  Per-viewer state (what one connection is allowed to see)
    // ======================================================================
    byte[] Snapshot(int v)
    {
        var sCand = new List<int>(); var cCand = new List<int>(); var rCand = new List<int>(); var kCand = new List<int>(); var wCand = new List<int>();
        bool active = v < 4 && v == _cur;
        bool mainTurn = active && _ph == Ph.Play && _sub == Sub.Main;
        var me = v < 4 ? P[v] : null;
        if (active && _ph == Ph.Setup)
        {
            if (!_needRoad) { for (int i = 0; i < 54; i++) if (VFree(i)) sCand.Add(i); }
            else for (int e = 0; e < 72; e++) if (_eOwner[e] < 0 && Geo.E[e].Contains(_lastSettle)) rCand.Add(e);
        }
        else if (mainTurn)
        {
            var pl = P[v];
            if (pl.Settles < 5 && Afford(pl, SettleCost)) for (int i = 0; i < 54; i++) if (CanSettleAt(v, i, false)) sCand.Add(i);
            if (pl.Cities < 4 && Afford(pl, CostOf(pl))) for (int i = 0; i < 54; i++) if (_vOwner[i] == v && _vLvl[i] == 1) cCand.Add(i);
            if (pl.Roads < 15 && (_freeRoads > 0 || Afford(pl, RoadCost))) for (int e = 0; e < 72; e++) if (CanRoadAt(v, e)) rCand.Add(e);
            if (KnightCount(v) < MaxKnights && (_freeKnights > 0 || Afford(pl, KnightCost))) kCand = KnightSpots(v);
            if (pl.Walls < 3 && Afford(pl, WallCost)) for (int i = 0; i < 54; i++) if (_vOwner[i] == v && _vLvl[i] == 2 && !_vWall[i]) wCand.Add(i);
        }

        // knights are public; the move lists are only computed for the player whose turn it is
        var knights = new List<object>();
        for (int i = 0; i < 54; i++)
        {
            if (_kOwner[i] < 0) continue;
            bool own = mainTurn && _kOwner[i] == v;
            knights.Add(new
            {
                v = i, o = _kOwner[i], l = _kLvl[i], a = _kAct[i], f = _kFresh[i],
                ac = own && !_kAct[i] && Afford(P[v], ActivateCost),
                up = own && _kLvl[i] < 3 && (_kLvl[i] < 2 || P[v].Imp[1] >= 3) && Afford(P[v], KnightCost),
                ch = own && _kAct[i] && !_kFresh[i] && _robberActive && Geo.VHexes[i].Contains(_robber),
                mv = own && _kAct[i] && !_kFresh[i] ? KnightTargets(v, i) : new List<int>()
            });
        }
        var vMetro = Enumerable.Repeat(-1, 54).ToArray();
        for (int t = 0; t < 3; t++) if (_metroV[t] >= 0) vMetro[_metroV[t]] = t;

        return Json(new
        {
            t = "st",
            ph = (int)_ph,
            sub = (int)_sub,
            you = v,
            cur = _cur,
            solo = _solo,
            dice = new[] { _d1, _d2, _ev }, rollSeq = _rollSeq, rollBy = _rollBy,
            hexRes = _hexRes,
            hexNum = _hexNum,
            robber = _robber,
            robberOn = _robberActive,
            portType = _portType,
            vOwner = _vOwner,
            vLvl = _vLvl,
            vWall = _vWall.Select(b => b ? 1 : 0),
            vMetro,
            eOwner = _eOwner,
            knights,
            ship = _ship,
            shipMax = ShipSteps,
            barb = P.Sum(x => x.Cities),
            lastAttack = _lastAttack,
            metroOwner = _metroOwner,
            merchant = new { hex = _merchHex, owner = _merchOwner },
            players = P.Select((s, i) => new
            {
                name = s.Name, bot = s.Bot, on = s.Taken,
                cards = s.Cards, prog = s.Prog.Count, knights = KnightCount(i), kstr = KnightStr(i),
                road = s.LongLen, vp = Vp(i),
                longest = _longHolder == i,
                imp = s.Imp, walls = s.Walls, metros = Metros(i), bonus = s.Bonus,
                disc = _discard[i]
            }),
            needRoad = _needRoad,
            hand = me?.Hand,
            prog = me?.Prog,
            myVp = me != null ? Vp(v) : 0,
            limit = me != null ? HandLimit(v) : 7,
            rates = me != null ? Enumerable.Range(0, 8).Select(r => Rate(v, r)).ToArray() : null,
            improve = me != null ? Enumerable.Range(0, 3).Select(t => new { lvl = me.Imp[t], cost = ImproveCost(me, t), can = mainTurn && me.Cities > 0 && me.Imp[t] < 5 && me.Hand[5 + t] >= ImproveCost(me, t) }) : null,
            canSettle = sCand, canCity = cCand, canRoad = rCand, canKnight = kCand, canWall = wCand,
            cityCost = me != null ? CostOf(me) : CityCost,
            freeRoads = _freeRoads,
            freeKnights = _freeKnights,
            discardNeed = v < 4 && _ph == Ph.Play && _sub == Sub.Discard ? _discard[v] : 0,
            offer = _offer == null ? null : new { from = _offer.From, give = _offer.Give, get = _offer.Get },
            decks = _decks.Select(d => d.Count),
            winner = _winner,
            log = _log.TakeLast(14),
            chat = _solo ? null : _chat.Select(x => new { n = x.N, m = x.M, s = x.Seat })
        });
    }
}
