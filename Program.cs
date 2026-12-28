using System.Buffers;
using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using TichuGame;

// Dev check: run bot-only Tichu games to completion to catch rule/flow bugs
if (args.Length >= 1 && args[0] == "--tichu-sim")
{
    TichuTable.Simulate(args.Length > 1 && int.TryParse(args[1], out var simGames) ? simGames : 20);
    return;
}

if (args.Length >= 1 && args[0] == "--chess-test")
{
    ChessGame.ChessSelfTest.Run();
    return;
}

var builder = WebApplication.CreateBuilder(args);
// Hosting platforms provide the port via PORT; locally we default to 5000
var port = Environment.GetEnvironmentVariable("PORT") ?? "5000";
bool hosted = Environment.GetEnvironmentVariable("PORT") != null;
builder.WebHost.UseUrls($"http://0.0.0.0:{port}");
var app = builder.Build();

app.UseWebSockets();
app.UseDefaultFiles();
app.UseStaticFiles();

// Three shared multiplayer lobbies, each its own independent game with up to 4 players
var lobbies = Enumerable.Range(0, 3).Select(_ => new Game(solo: false)).ToArray();
foreach (var l in lobbies) _ = l.RunAsync(app.Lifetime.ApplicationStopping);

app.MapGet("/api/zombie/lobbies", () => Results.Json(lobbies.Select((g, i) => g.Info(i + 1))));

// Zombie Co-op leaderboard; ?mode=solo or ?mode=multi (separate boards)
app.MapGet("/api/zombie/leaderboard", (string? mode) => Results.Json(Leaderboard.Top(mode == "solo", 20)));

app.Map("/ws", async ctx =>
{
    if (!ctx.WebSockets.IsWebSocketRequest) { ctx.Response.StatusCode = 400; return; }
    bool solo = ctx.Request.Query["mode"] == "solo";
    using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
    if (!solo)
    {
        int.TryParse(ctx.Request.Query["lobby"], out int lobbyNo);
        await lobbies[Math.Clamp(lobbyNo, 1, lobbies.Length) - 1].HandleClientAsync(ws, ctx.RequestAborted);
        return;
    }

    // Solo: a private game instance that lives as long as this connection
    var soloGame = new Game(solo: true);
    using var cts = CancellationTokenSource.CreateLinkedTokenSource(app.Lifetime.ApplicationStopping);
    _ = soloGame.RunAsync(cts.Token);
    try { await soloGame.HandleClientAsync(ws, ctx.RequestAborted); }
    finally { cts.Cancel(); }
});

// ---- Tichu: three shared tables, plus private solo tables (you + 3 bots) ----
var tichuTables = Enumerable.Range(0, 3).Select(_ => new TichuTable(solo: false)).ToArray();
foreach (var t in tichuTables) _ = t.RunAsync(app.Lifetime.ApplicationStopping);

app.MapGet("/api/tichu/tables", () => Results.Json(tichuTables.Select((t, i) => t.Info(i + 1))));

app.Map("/ws/tichu", async ctx =>
{
    if (!ctx.WebSockets.IsWebSocketRequest) { ctx.Response.StatusCode = 400; return; }
    bool solo = ctx.Request.Query["mode"] == "solo";
    using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
    if (!solo)
    {
        int.TryParse(ctx.Request.Query["table"], out int no);
        await tichuTables[Math.Clamp(no, 1, tichuTables.Length) - 1].HandleClientAsync(ws, ctx.RequestAborted);
        return;
    }
    var table = new TichuTable(solo: true);
    using var cts = CancellationTokenSource.CreateLinkedTokenSource(app.Lifetime.ApplicationStopping);
    _ = table.RunAsync(cts.Token);
    try { await table.HandleClientAsync(ws, ctx.RequestAborted); }
    finally { cts.Cancel(); }
});

// ---- Chess: three shared tables (2 players + spectators), plus private solo tables vs the computer ----
var chessTables = Enumerable.Range(0, 3).Select(_ => new ChessGame.ChessTable(solo: false)).ToArray();

app.MapGet("/api/chess/tables", () => Results.Json(chessTables.Select((t, i) => t.Info(i + 1))));

app.Map("/ws/chess", async ctx =>
{
    if (!ctx.WebSockets.IsWebSocketRequest) { ctx.Response.StatusCode = 400; return; }
    bool solo = ctx.Request.Query["mode"] == "solo";
    using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
    if (!solo)
    {
        int.TryParse(ctx.Request.Query["table"], out int no);
        await chessTables[Math.Clamp(no, 1, chessTables.Length) - 1].HandleClientAsync(ws, ctx.RequestAborted);
        return;
    }
    await new ChessGame.ChessTable(solo: true).HandleClientAsync(ws, ctx.RequestAborted);
});

// ---- Catan: three shared tables (humans + bots fill the 4 seats), plus private solo tables (you + 3 bots) ----
var catanTables = Enumerable.Range(0, 3).Select(_ => new CatanGame.CatanTable(solo: false)).ToArray();
// Each table runs its own bot/timer loop for as long as the server is up
foreach (var t in catanTables) _ = t.RunAsync(app.Lifetime.ApplicationStopping);

app.MapGet("/api/catan/tables", () => Results.Json(catanTables.Select((t, i) => t.Info(i + 1))));

app.Map("/ws/catan", async ctx =>
{
    if (!ctx.WebSockets.IsWebSocketRequest) { ctx.Response.StatusCode = 400; return; }
    bool solo = ctx.Request.Query["mode"] == "solo";
    using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
    if (!solo)
    {
        int.TryParse(ctx.Request.Query["table"], out int no);
        await catanTables[Math.Clamp(no, 1, catanTables.Length) - 1].HandleClientAsync(ws, ctx.RequestAborted);
        return;
    }
    // Solo: a private table whose bot loop lives only as long as this connection
    var table = new CatanGame.CatanTable(solo: true);
    using var cts = CancellationTokenSource.CreateLinkedTokenSource(app.Lifetime.ApplicationStopping);
    _ = table.RunAsync(cts.Token);
    try { await table.HandleClientAsync(ws, ctx.RequestAborted); }
    finally { cts.Cancel(); }
});

// ---- Munchkin: base game + 4 original expansions. Each edition id has its own 3 shared tables (plus private solo tables). ----
var mkEditions = new[] { "base", "undead", "space", "pirates", "wizards" };
var mkTables = mkEditions.ToDictionary(e => e, e => Enumerable.Range(0, 3).Select(_ => new MunchkinGame.MunchkinTable(false, e)).ToArray());
foreach (var arr in mkTables.Values) foreach (var t in arr) _ = t.RunAsync(app.Lifetime.ApplicationStopping);

foreach (var (edition, arr) in mkTables)
{
    var tables = arr;   // captured per edition for the lobby list endpoint
    app.MapGet($"/api/munchkin/{edition}/tables", () => Results.Json(tables.Select((t, i) => t.Info(i + 1))));
}

app.Map("/ws/munchkin", async ctx =>
{
    if (!ctx.WebSockets.IsWebSocketRequest) { ctx.Response.StatusCode = 400; return; }
    string ed = ctx.Request.Query["edition"].ToString();
    if (!mkTables.ContainsKey(ed)) ed = "base";
    bool solo = ctx.Request.Query["mode"] == "solo";
    using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
    if (!solo)
    {
        int.TryParse(ctx.Request.Query["table"], out int no);
        await mkTables[ed][Math.Clamp(no, 1, 3) - 1].HandleClientAsync(ws, ctx.RequestAborted);
        return;
    }
    // Solo: a private table whose bot loop lives only as long as this connection
    var table = new MunchkinGame.MunchkinTable(true, ed);
    using var cts = CancellationTokenSource.CreateLinkedTokenSource(app.Lifetime.ApplicationStopping);
    _ = table.RunAsync(cts.Token);
    try { await table.HandleClientAsync(ws, ctx.RequestAborted); }
    finally { cts.Cancel(); }
});

// ---- Catan: Seafarers (separate game): 3 shared tables + private solo tables ----
var sfTables = Enumerable.Range(0, 3).Select(_ => new CatanSeafarers.SeafarersTable(solo: false)).ToArray();
foreach (var t in sfTables) _ = t.RunAsync(app.Lifetime.ApplicationStopping);

app.MapGet("/api/catan-seafarers/tables", () => Results.Json(sfTables.Select((t, i) => t.Info(i + 1))));

app.Map("/ws/catan-seafarers", async ctx =>
{
    if (!ctx.WebSockets.IsWebSocketRequest) { ctx.Response.StatusCode = 400; return; }
    bool solo = ctx.Request.Query["mode"] == "solo";
    using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
    if (!solo)
    {
        int.TryParse(ctx.Request.Query["table"], out int no);
        await sfTables[Math.Clamp(no, 1, sfTables.Length) - 1].HandleClientAsync(ws, ctx.RequestAborted);
        return;
    }
    // Solo: a private table whose bot loop lives only as long as this connection
    var table = new CatanSeafarers.SeafarersTable(solo: true);
    using var cts = CancellationTokenSource.CreateLinkedTokenSource(app.Lifetime.ApplicationStopping);
    _ = table.RunAsync(cts.Token);
    try { await table.HandleClientAsync(ws, ctx.RequestAborted); }
    finally { cts.Cancel(); }
});

// ---- Catan: Explorers & Pirates (separate game): 3 shared tables + private solo tables ----
var epTables = Enumerable.Range(0, 3).Select(_ => new CatanEP.ExplorersPiratesTable(solo: false)).ToArray();
foreach (var t in epTables) _ = t.RunAsync(app.Lifetime.ApplicationStopping);

app.MapGet("/api/catan-ep/tables", () => Results.Json(epTables.Select((t, i) => t.Info(i + 1))));

app.Map("/ws/catan-ep", async ctx =>
{
    if (!ctx.WebSockets.IsWebSocketRequest) { ctx.Response.StatusCode = 400; return; }
    bool solo = ctx.Request.Query["mode"] == "solo";
    using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
    if (!solo)
    {
        int.TryParse(ctx.Request.Query["table"], out int no);
        await epTables[Math.Clamp(no, 1, epTables.Length) - 1].HandleClientAsync(ws, ctx.RequestAborted);
        return;
    }
    // Solo: a private table whose bot loop lives only as long as this connection
    var table = new CatanEP.ExplorersPiratesTable(solo: true);
    using var cts = CancellationTokenSource.CreateLinkedTokenSource(app.Lifetime.ApplicationStopping);
    _ = table.RunAsync(cts.Token);
    try { await table.HandleClientAsync(ws, ctx.RequestAborted); }
    finally { cts.Cancel(); }
});

// ---- Catan: Traders & Barbarians (separate game): 3 shared tables + private solo tables ----
// The scenario (fishermen/rivers/caravans/barbarians/traders) is chosen by the client: solo sends it in its join
// message, shared tables let the first seated player pick it in the waiting room.
var tbTables = Enumerable.Range(0, 3).Select(_ => new CatanTB.TradersBarbariansTable(solo: false)).ToArray();
foreach (var t in tbTables) _ = t.RunAsync(app.Lifetime.ApplicationStopping);

app.MapGet("/api/catan-tb/tables", () => Results.Json(tbTables.Select((t, i) => t.Info(i + 1))));

app.Map("/ws/catan-tb", async ctx =>
{
    if (!ctx.WebSockets.IsWebSocketRequest) { ctx.Response.StatusCode = 400; return; }
    bool solo = ctx.Request.Query["mode"] == "solo";
    using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
    if (!solo)
    {
        int.TryParse(ctx.Request.Query["table"], out int no);
        await tbTables[Math.Clamp(no, 1, tbTables.Length) - 1].HandleClientAsync(ws, ctx.RequestAborted);
        return;
    }
    // Solo: a private table whose bot loop lives only as long as this connection
    var table = new CatanTB.TradersBarbariansTable(solo: true, scenario: ctx.Request.Query["scenario"]);
    using var cts = CancellationTokenSource.CreateLinkedTokenSource(app.Lifetime.ApplicationStopping);
    _ = table.RunAsync(cts.Token);
    try { await table.HandleClientAsync(ws, ctx.RequestAborted); }
    finally { cts.Cancel(); }
});

// ---- Catan: Cities & Knights (separate game): 3 shared tables + private solo tables ----
var ckTables = Enumerable.Range(0, 3).Select(_ => new CatanCK.CitiesKnightsTable(solo: false)).ToArray();
foreach (var t in ckTables) _ = t.RunAsync(app.Lifetime.ApplicationStopping);

app.MapGet("/api/catan-ck/tables", () => Results.Json(ckTables.Select((t, i) => t.Info(i + 1))));

app.Map("/ws/catan-ck", async ctx =>
{
    if (!ctx.WebSockets.IsWebSocketRequest) { ctx.Response.StatusCode = 400; return; }
    bool solo = ctx.Request.Query["mode"] == "solo";
    using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
    if (!solo)
    {
        int.TryParse(ctx.Request.Query["table"], out int no);
        await ckTables[Math.Clamp(no, 1, ckTables.Length) - 1].HandleClientAsync(ws, ctx.RequestAborted);
        return;
    }
    // Solo: a private table whose bot loop lives only as long as this connection
    var table = new CatanCK.CitiesKnightsTable(solo: true);
    using var cts = CancellationTokenSource.CreateLinkedTokenSource(app.Lifetime.ApplicationStopping);
    _ = table.RunAsync(cts.Token);
    try { await table.HandleClientAsync(ws, ctx.RequestAborted); }
    finally { cts.Cancel(); }
});

app.Lifetime.ApplicationStarted.Register(() =>
{
    Console.WriteLine("Zombie Co-op server running. Friends on your network can join at http://<your-PC-IP>:5000");
    Console.WriteLine("Close this window to stop the server.");
    if (!hosted) try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("http://localhost:5000") { UseShellExecute = true }); }
    catch { }
});

app.Run();

// ---------------------------------------------------------------------------

record LobbyInfo(int Id, int Players, int Max, string State, int Stage, List<string> Names);
record Member(string Name, int Score);
record RunEntry(int Score, int Stage, bool Solo, string Date, List<Member> Members);

// Best runs, kept in a JSON file next to the program (set LEADERBOARD_PATH to store it elsewhere)
static class Leaderboard
{
    static readonly string PathFile = Environment.GetEnvironmentVariable("LEADERBOARD_PATH")
        ?? Path.Combine(AppContext.BaseDirectory, "leaderboard.json");
    static readonly object L = new();
    static readonly List<RunEntry> List = Load();

    static List<RunEntry> Load()
    {
        try { if (File.Exists(PathFile)) return JsonSerializer.Deserialize<List<RunEntry>>(File.ReadAllText(PathFile)) ?? new(); }
        catch { }
        return new();
    }

    public static void Add(RunEntry e)
    {
        lock (L)
        {
            List.Add(e);
            // Solo and Multiplayer are separate boards: keep the best 50 of each
            var keep = List.GroupBy(x => x.Solo).SelectMany(g => g.OrderByDescending(x => x.Score).Take(50)).OrderByDescending(x => x.Score).ToList();
            List.Clear(); List.AddRange(keep);
            try { File.WriteAllText(PathFile, JsonSerializer.Serialize(List)); } catch { }
        }
    }

    public static List<RunEntry> Top(bool solo, int n) { lock (L) return List.Where(x => x.Solo == solo).OrderByDescending(x => x.Score).Take(n).ToList(); }
}

class Client
{
    public int Id;
    public WebSocket Ws = null!;
    public Player? Player;      // null until "join" received
    public long LastChatMs, LastPauseMs;
    int _busy;
    readonly ConcurrentQueue<byte[]> _priority = new();   // small must-deliver messages (e.g. ping replies)

    public void SendPriority(byte[] data) => _priority.Enqueue(data);

    // Latest-snapshot-wins: if the previous send is still in flight, skip this one.
    public void TrySend(byte[] data)
    {
        if (Ws.State != WebSocketState.Open) return;
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0) return;
        _ = Task.Run(async () =>
        {
            try
            {
                while (_priority.TryDequeue(out var pm))
                    await Ws.SendAsync(pm, WebSocketMessageType.Text, true, CancellationToken.None);
                await Ws.SendAsync(data, WebSocketMessageType.Text, true, CancellationToken.None);
            }
            catch { }
            finally { Interlocked.Exchange(ref _busy, 0); }
        });
    }
}

class Player
{
    public int Id;
    public string Name = "";
    public float X, Y, Angle;
    public int Hp = 100;
    public int Color;
    public int Kills, Score;
    public bool Alive = true;
    public float MoveX, MoveY;
    public bool Run, Fire, Auto;
    public float FireCd, HurtCd, RegenAcc;
    // upgrades: levels per upgrade id (see Game.UpgradeCaps)
    public int[] Lv = new int[Game.UpgradeCount];
    public int[] Offers = Array.Empty<int>();
    public bool Picked;
    public int MaxHp => 100 + 25 * Lv[0];
    public float SpeedMul => 1f + 0.10f * Lv[3];
    public float Damage => 1f + 0.25f * Lv[1];
    public float Cooldown => 0.16f * MathF.Pow(0.87f, Lv[2]);
    public int Pierce => Lv[4];
    public int Shots => 1 + Lv[5];
    public float RegenPerSec => 2f * Lv[6];
    public float Range => 750f * (1f + 0.2f * Lv[7]);
}

class Zombie
{
    public int Id;
    public float X, Y;
    public float Hp, MaxHp;
    public float Speed;
    public float R = 14;
}

class Boss : Zombie
{
    public float FireCd = 1.5f;
    public int Volley;
}

class Bullet
{
    public float X, Y, Dx, Dy, Dist, Dmg, Range;
    public int Pierce;
    public List<Zombie>? Hit;
    public Player Owner = null!;
}

class EnemyBullet
{
    public float X, Y, Dx, Dy, Dist;
}

class ChatMsg
{
    public int Id, Color;
    public string Name = "", Text = "";
    public long T;
}

enum Phase { Lobby, Playing, StageClear, GameOver }

class Game
{
    // ---- tunables ----
    const int MaxPlayers = 4;
    const int ColorCount = 10;
    readonly bool _solo;
    public Game(bool solo) { _solo = solo; }
    const float Dt = 1f / 60f;   // 60 Hz simulation + snapshots for snappy controls
    public const int UpgradeCount = 8;
    // caps per upgrade id: 0 maxHP, 1 damage, 2 fire rate, 3 speed, 4 pierce, 5 extra bullet, 6 regen, 7 range
    static readonly int[] UpgradeCaps = { 10, 10, 10, 8, 4, 3, 5, 5 };
    const float ArenaW = 2000, ArenaH = 1400;
    const float PlayerR = 14, ZombieR = 14, BossR = 42;
    const float WalkSpeed = 170, RunSpeed = 290;
    const float BulletSpeed = 950;
    const float EnemyBulletSpeed = 260, EnemyBulletRange = 1300, EnemyBulletR = 7;
    const int ScorePerKill = 10, ScorePerWave = 100, BossKillCredit = 50;
    const int MaxZombiesAlive = 150;
    static readonly int[] SpawnPerSecond = { 0, 1, 2, 4, 7 };   // index = player count

    static int KillTarget(int stage) => 15 + 10 * stage;
    static int ZombieHp(int stage) => 2 + stage / 2;
    static float ZombieSpeed(int stage) => Math.Min(55 + stage * 6, 140);

    readonly object _lock = new();
    readonly List<Client> _clients = new();
    readonly List<Zombie> _zombies = new();
    readonly List<Bullet> _bullets = new();
    readonly List<EnemyBullet> _enemyBullets = new();
    readonly Random _rng = new();

    Phase _phase = Phase.Lobby;
    int _stage = 1, _kills, _nextId = 1, _nextZid = 1;
    float _spawnAcc, _timer;
    bool _paused;
    string _pausedBy = "";
    Boss? _boss;
    bool _bossSpawned;
    readonly List<Member> _departed = new();   // players who left during the current run (their score still counts for the team)
    bool _recorded;
    readonly List<ChatMsg> _chat = new();
    int _chatSeq;
    readonly ArrayBufferWriter<byte> _buf = new(32768);

    // Summary for the lobby browser
    public LobbyInfo Info(int id)
    {
        lock (_lock)
        {
            string state = _phase switch
            {
                Phase.Lobby => "Waiting for players",
                Phase.GameOver => "Game over",
                _ => "In game - wave " + _stage
            };
            return new LobbyInfo(id, _clients.Count, MaxPlayers, state, _stage, Players().Select(p => p.Name).ToList());
        }
    }

    // ---------------- networking ----------------

    public async Task HandleClientAsync(WebSocket ws, CancellationToken ct)
    {
        var c = new Client { Ws = ws };
        bool full;
        lock (_lock)
        {
            full = _clients.Count >= MaxPlayers;
            if (!full)
            {
                c.Id = _nextId++;
                _clients.Add(c);
            }
        }
        if (full)
        {
            await ws.SendAsync(Encoding.UTF8.GetBytes("{\"t\":\"full\"}"), WebSocketMessageType.Text, true, CancellationToken.None);
            await ws.CloseAsync(WebSocketCloseStatus.PolicyViolation, "Lobby full", CancellationToken.None);
            return;
        }
        c.SendPriority(Encoding.UTF8.GetBytes($"{{\"t\":\"welcome\",\"id\":{c.Id}}}"));

        var buf = new byte[2048];
        try
        {
            while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                var r = await ws.ReceiveAsync(buf, ct);
                if (r.MessageType == WebSocketMessageType.Close) break;
                if (!r.EndOfMessage) continue; // we only expect tiny messages
                try { OnMessage(c, JsonDocument.Parse(buf.AsMemory(0, r.Count)).RootElement); }
                catch (JsonException) { }
            }
        }
        catch { }
        finally
        {
            lock (_lock)
            {
                _clients.Remove(c);
                // keep a leaver's score in the team's total; if the last player leaves mid-run, the run is recorded now
                if (c.Player != null && (_phase == Phase.Playing || _phase == Phase.StageClear))
                {
                    _departed.Add(new Member(c.Player.Name, c.Player.Score));
                    if (Players().Count == 0) RecordRun();
                }
            }
            try { await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None); } catch { }
        }
    }

    void OnMessage(Client c, JsonElement m)
    {
        var type = m.TryGetProperty("t", out var tp) ? tp.GetString() : null;
        lock (_lock)
        {
            switch (type)
            {
                case "ping":
                    // echo the client's timestamp so it can measure round-trip time
                    c.SendPriority(Encoding.UTF8.GetBytes($"{{\"t\":\"pong\",\"ts\":{Num(m, "ts").ToString(System.Globalization.CultureInfo.InvariantCulture)}}}"));
                    break;

                case "join":
                    if (c.Player != null) return;
                    var name = m.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                    name = new string(name.Where(ch => !char.IsControl(ch)).Take(12).ToArray()).Trim();
                    if (name.Length == 0) name = "Soldier" + c.Id;
                    c.Player = new Player { Id = c.Id, Name = name };
                    c.Player.Color = Enumerable.Range(0, ColorCount).First(i => Players().All(q => q == c.Player || q.Color != i));
                    SpawnPlayer(c.Player);
                    if (_solo) StartGame();
                    break;

                case "color":
                    // Costume (colour) choice: lobby only, each colour used by at most one player
                    if (c.Player == null || _phase != Phase.Lobby) return;
                    int ci = (int)Num(m, "c");
                    if (ci >= 0 && ci < ColorCount && Players().All(q => q.Id == c.Id || q.Color != ci)) c.Player.Color = ci;
                    break;

                case "in":
                    var p = c.Player;
                    if (p == null) return;
                    float mx = Num(m, "x"), my = Num(m, "y");
                    float len = MathF.Sqrt(mx * mx + my * my);
                    if (len > 1) { mx /= len; my /= len; }
                    p.MoveX = mx; p.MoveY = my;
                    p.Angle = Num(m, "a");
                    p.Run = m.TryGetProperty("run", out var rn) && rn.ValueKind == JsonValueKind.True;
                    p.Fire = m.TryGetProperty("fire", out var fr) && fr.ValueKind == JsonValueKind.True;
                    p.Auto = m.TryGetProperty("auto", out var au) && au.ValueKind == JsonValueKind.True;
                    break;

                case "chat":
                    // Multiplayer only; short text, rate limited (one message per 0.5 s per player)
                    if (c.Player == null || _solo) return;
                    long nowMs = Environment.TickCount64;
                    if (nowMs - c.LastChatMs < 500) return;
                    var text = m.TryGetProperty("m", out var tx) ? tx.GetString() ?? "" : "";
                    text = new string(text.Where(ch => !char.IsControl(ch)).Take(120).ToArray()).Trim();
                    if (text.Length == 0) return;
                    c.LastChatMs = nowMs;
                    _chat.Add(new ChatMsg { Id = ++_chatSeq, Name = c.Player.Name, Color = c.Player.Color, Text = text, T = nowMs });
                    break;

                case "pick":
                    if (c.Player is { } pp && _phase == Phase.StageClear && !pp.Picked)
                    {
                        int oi = (int)Num(m, "i");
                        if (oi >= 0 && oi < pp.Offers.Length) Apply(pp, pp.Offers[oi]);
                    }
                    break;

                case "pause":
                    // Solo and Multiplayer: any player can pause/resume (1 s cooldown per player against toggle spam)
                    if (c.Player != null && _phase == Phase.Playing && Environment.TickCount64 - c.LastPauseMs >= 1000)
                    {
                        c.LastPauseMs = Environment.TickCount64;
                        _paused = !_paused;
                        _pausedBy = _paused ? c.Player.Name : "";
                    }
                    break;

                case "start":
                    if (c.Player != null && _phase == Phase.Lobby) StartGame();
                    break;
            }
        }
    }

    static float Num(JsonElement m, string key) =>
        m.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetSingle(out var f) && float.IsFinite(f) ? f : 0;

    // ---------------- game loop ----------------

    public async Task RunAsync(CancellationToken ct)
    {
        var timer = new PeriodicTimer(TimeSpan.FromSeconds(Dt));
        var sw = System.Diagnostics.Stopwatch.StartNew();
        double acc = 0, last = 0;
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                double now = sw.Elapsed.TotalSeconds; acc += now - last; last = now;
                byte[] snap;
                List<Client> targets;
                lock (_lock)
                {
                    int steps = 0;
                    while (acc >= Dt && steps < 4) { Step(); acc -= Dt; steps++; }
                    if (acc > Dt * 4) acc = 0;   // fell far behind: drop the backlog
                    if (steps == 0) continue;
                    snap = BuildSnapshot();
                    targets = _clients.ToList();
                }
                foreach (var c in targets) c.TrySend(snap);
            }
        }
        catch (OperationCanceledException) { }
    }

    List<Player> Players() => _clients.Where(c => c.Player != null).Select(c => c.Player!).ToList();

    void SpawnPlayer(Player p)
    {
        p.X = ArenaW / 2 + (_rng.NextSingle() - .5f) * 120;
        p.Y = ArenaH / 2 + (_rng.NextSingle() - .5f) * 120;
        p.Hp = p.MaxHp; p.Alive = true;
    }

    void StartGame()
    {
        _stage = 1;
        _departed.Clear(); _recorded = false;
        foreach (var p in Players()) { p.Kills = 0; p.Score = 0; p.Lv = new int[UpgradeCount]; p.Offers = Array.Empty<int>(); SpawnPlayer(p); }
        BeginStage();
    }

    void BeginStage()
    {
        _phase = Phase.Playing;
        _kills = 0; _spawnAcc = 0;
        _boss = null; _bossSpawned = false;
        _zombies.Clear(); _bullets.Clear(); _enemyBullets.Clear();
        foreach (var p in Players()) SpawnPlayer(p);
    }

    // Save the finished run (team score + who was on the team) to the leaderboard, once per run
    void RecordRun()
    {
        if (_recorded) return;
        _recorded = true;
        var members = Players().Select(p => new Member(p.Name, p.Score)).Concat(_departed).OrderByDescending(x => x.Score).ToList();
        _departed.Clear();
        int total = members.Sum(x => x.Score);
        if (total <= 0) return;
        Leaderboard.Add(new RunEntry(total, _stage, _solo, DateTime.UtcNow.ToString("yyyy-MM-dd"), members));
    }

    void Step()
    {
        var players = Players();

        if (_phase == Phase.Lobby) return;

        // everyone left a running game: reset to an empty lobby
        if (players.Count == 0) { _phase = Phase.Lobby; _paused = false; _zombies.Clear(); _bullets.Clear(); _enemyBullets.Clear(); _boss = null; return; }

        if (_phase == Phase.StageClear)
        {
            _timer -= Dt;
            // wait until everyone picked an upgrade (or time runs out -> random pick)
            if (_timer <= 0 || players.All(p => p.Picked || p.Offers.Length == 0))
            {
                foreach (var p in players)
                    if (!p.Picked && p.Offers.Length > 0) Apply(p, p.Offers[_rng.Next(p.Offers.Length)]);
                _stage++; BeginStage();
            }
            return;
        }
        if (_phase == Phase.GameOver)
        {
            _timer -= Dt;
            if (_timer <= 0) { _phase = Phase.Lobby; _zombies.Clear(); _bullets.Clear(); _enemyBullets.Clear(); _boss = null; foreach (var p in players) SpawnPlayer(p); }
            return;
        }

        // ---- Playing ----
        if (_paused) return;
        foreach (var p in players)
        {
            if (!p.Alive) continue;
            float sp = (p.Run ? RunSpeed : WalkSpeed) * p.SpeedMul;
            if (p.RegenPerSec > 0 && p.Hp < p.MaxHp)
            {
                p.RegenAcc += p.RegenPerSec * Dt;
                if (p.RegenAcc >= 1f) { p.RegenAcc -= 1f; p.Hp = Math.Min(p.MaxHp, p.Hp + 1); }
            }
            p.X = Math.Clamp(p.X + p.MoveX * sp * Dt, PlayerR, ArenaW - PlayerR);
            p.Y = Math.Clamp(p.Y + p.MoveY * sp * Dt, PlayerR, ArenaH - PlayerR);

            p.FireCd -= Dt; p.HurtCd -= Dt;
            // Auto-fire: when enabled and the player isn't shooting manually, aim at the nearest zombie in range
            bool autoShot = false;
            if (p.Auto && !p.Fire && _zombies.Count > 0)
            {
                float reach = p.Range * 0.95f, bestD = reach * reach; Zombie? tz = null;
                foreach (var z in _zombies)
                {
                    float d = (z.X - p.X) * (z.X - p.X) + (z.Y - p.Y) * (z.Y - p.Y);
                    if (d < bestD) { bestD = d; tz = z; }
                }
                if (tz != null) { p.Angle = MathF.Atan2(tz.Y - p.Y, tz.X - p.X); autoShot = true; }
            }
            if ((p.Fire || autoShot) && p.FireCd <= 0)
            {
                p.FireCd = p.Cooldown;
                int shots = p.Shots;
                for (int k = 0; k < shots; k++)
                {
                    float a = p.Angle + (k - (shots - 1) / 2f) * 0.12f + (_rng.NextSingle() - .5f) * 0.06f;
                    _bullets.Add(new Bullet
                    {
                        X = p.X + MathF.Cos(a) * 20, Y = p.Y + MathF.Sin(a) * 20,
                        Dx = MathF.Cos(a) * BulletSpeed * Dt, Dy = MathF.Sin(a) * BulletSpeed * Dt, Owner = p,
                        Dmg = p.Damage, Pierce = p.Pierce, Range = p.Range
                    });
                }
            }
        }

        // spawning: rate depends on connected player count
        int count = Math.Clamp(players.Count, 1, MaxPlayers);
        _spawnAcc += SpawnPerSecond[count] * Dt;
        while (_spawnAcc >= 1f)
        {
            _spawnAcc -= 1f;
            if (_zombies.Count < MaxZombiesAlive) SpawnZombie(players);
        }

        // kill target reached: the wave's boss arrives (the wave ends when the boss dies)
        if (!_bossSpawned && _kills >= KillTarget(_stage)) SpawnBoss(players);

        // zombies chase nearest living player
        var alive = players.Where(p => p.Alive).ToList();
        foreach (var z in _zombies)
        {
            Player? target = null; float best = float.MaxValue;
            foreach (var p in alive)
            {
                float d = (p.X - z.X) * (p.X - z.X) + (p.Y - z.Y) * (p.Y - z.Y);
                if (d < best) { best = d; target = p; }
            }
            if (target == null) continue;
            float dist = MathF.Sqrt(best);
            if (dist > PlayerR + z.R - 2)
            {
                z.X += (target.X - z.X) / dist * z.Speed * Dt;
                z.Y += (target.Y - z.Y) / dist * z.Speed * Dt;
            }
            else if (target.HurtCd <= 0)
            {
                target.HurtCd = 0.6f;
                target.Hp -= z is Boss ? 25 : 10;
                if (target.Hp <= 0) { target.Hp = 0; target.Alive = false; target.Fire = false; }
            }
        }

        // the boss shoots: fans of bullets at the nearest player, and a full ring every 4th volley
        if (_boss != null && alive.Count > 0)
        {
            _boss.FireCd -= Dt;
            if (_boss.FireCd <= 0)
            {
                Player? tgt = null; float bd = float.MaxValue;
                foreach (var p in alive) { float d = (p.X - _boss.X) * (p.X - _boss.X) + (p.Y - _boss.Y) * (p.Y - _boss.Y); if (d < bd) { bd = d; tgt = p; } }
                float baseA = MathF.Atan2(tgt!.Y - _boss.Y, tgt.X - _boss.X);
                _boss.Volley++;
                _boss.FireCd = Math.Max(0.8f, 1.7f - 0.05f * _stage);
                if (_boss.Volley % 4 == 0)
                {
                    int n = 16; float off = _rng.NextSingle() * MathF.Tau;
                    for (int i = 0; i < n; i++) FireEnemy(_boss, off + i * MathF.Tau / n);
                }
                else
                {
                    int n = 3 + Math.Min(_stage / 3, 4);
                    for (int i = 0; i < n; i++) FireEnemy(_boss, baseA + (i - (n - 1) / 2f) * 0.26f);
                }
            }
        }

        // enemy bullets
        for (int i = _enemyBullets.Count - 1; i >= 0; i--)
        {
            var eb = _enemyBullets[i];
            eb.X += eb.Dx; eb.Y += eb.Dy; eb.Dist += EnemyBulletSpeed * Dt;
            bool gone = eb.Dist > EnemyBulletRange || eb.X < -20 || eb.Y < -20 || eb.X > ArenaW + 20 || eb.Y > ArenaH + 20;
            if (!gone)
                foreach (var p in alive)
                {
                    float dx = p.X - eb.X, dy = p.Y - eb.Y, rr = PlayerR + EnemyBulletR;
                    if (dx * dx + dy * dy <= rr * rr)
                    {
                        p.Hp -= 15; gone = true;
                        if (p.Hp <= 0) { p.Hp = 0; p.Alive = false; p.Fire = false; }
                        break;
                    }
                }
            if (gone) _enemyBullets.RemoveAt(i);
        }

        // keep zombies from stacking on each other (the boss shoves others aside, it isn't pushed)
        for (int i = 0; i < _zombies.Count; i++)
            for (int j = i + 1; j < _zombies.Count; j++)
            {
                var a = _zombies[i]; var b = _zombies[j];
                float dx = b.X - a.X, dy = b.Y - a.Y, d2 = dx * dx + dy * dy, min = a.R + b.R;
                if (d2 < min * min && d2 > 0.0001f)
                {
                    float d = MathF.Sqrt(d2), push = (min - d) * 0.5f;
                    dx /= d; dy /= d;
                    float wa = a is Boss ? 0 : (b is Boss ? 2 : 1), wb = b is Boss ? 0 : (a is Boss ? 2 : 1);
                    a.X -= dx * push * wa; a.Y -= dy * push * wa; b.X += dx * push * wb; b.Y += dy * push * wb;
                }
            }

        // player bullets
        for (int i = _bullets.Count - 1; i >= 0; i--)
        {
            var b = _bullets[i];
            float x0 = b.X, y0 = b.Y;
            b.X += b.Dx; b.Y += b.Dy; b.Dist += BulletSpeed * Dt;
            bool remove = b.Dist > b.Range || b.X < 0 || b.Y < 0 || b.X > ArenaW || b.Y > ArenaH;
            if (!remove)
            {
                Zombie? hit = null; float hitT = float.MaxValue;
                foreach (var z in _zombies)
                {
                    if (b.Hit != null && b.Hit.Contains(z)) continue;
                    float t = SegmentCircle(x0, y0, b.X, b.Y, z.X, z.Y, z.R + 2);
                    if (t >= 0 && t < hitT) { hitT = t; hit = z; }
                }
                if (hit != null)
                {
                    hit.Hp -= b.Dmg;
                    if (b.Pierce > 0) { b.Pierce--; (b.Hit ??= new()).Add(hit); } else remove = true;
                    if (hit.Hp <= 0)
                    {
                        _zombies.Remove(hit);
                        if (hit is Boss)
                        {
                            // a boss counts as 50 normal kills on the board (and in score)
                            _boss = null;
                            _kills += BossKillCredit; b.Owner.Kills += BossKillCredit; b.Owner.Score += BossKillCredit * ScorePerKill;
                            _enemyBullets.Clear();
                        }
                        else { _kills++; b.Owner.Kills++; b.Owner.Score += ScorePerKill; }
                    }
                }
            }
            if (remove) _bullets.RemoveAt(i);
        }

        // win / lose
        if (_bossSpawned && _boss == null)
        {
            _phase = Phase.StageClear; _timer = 20f;
            _zombies.Clear(); _bullets.Clear(); _enemyBullets.Clear();
            foreach (var p in players) { p.Score += ScorePerWave; p.Picked = false; p.Offers = RollOffers(p); p.Fire = false; }
        }
        else if (players.Count > 0 && !players.Any(p => p.Alive))
        {
            _phase = Phase.GameOver; _timer = 7f;
            _enemyBullets.Clear();
            RecordRun();
        }
    }

    void FireEnemy(Boss boss, float a) =>
        _enemyBullets.Add(new EnemyBullet
        {
            X = boss.X + MathF.Cos(a) * (BossR + 4), Y = boss.Y + MathF.Sin(a) * (BossR + 4),
            Dx = MathF.Cos(a) * EnemyBulletSpeed * Dt, Dy = MathF.Sin(a) * EnemyBulletSpeed * Dt
        });

    void SpawnBoss(List<Player> players)
    {
        _bossSpawned = true;
        var (x, y) = EdgeSpawnPoint(players);
        float hp = 30f * ZombieHp(_stage);    // 30x the HP of this wave's normal zombie
        _boss = new Boss { Id = _nextZid++, X = x, Y = y, Hp = hp, MaxHp = hp, Speed = 42, R = BossR };
        _zombies.Add(_boss);
    }

    int[] RollOffers(Player p) =>
        Enumerable.Range(0, UpgradeCount).Where(i => p.Lv[i] < UpgradeCaps[i]).OrderBy(_ => _rng.Next()).Take(3).ToArray();

    static void Apply(Player p, int id) { p.Lv[id]++; p.Picked = true; }

    // returns fraction along segment of the closest approach if within radius, else -1
    static float SegmentCircle(float x0, float y0, float x1, float y1, float cx, float cy, float r)
    {
        float dx = x1 - x0, dy = y1 - y0, l2 = dx * dx + dy * dy;
        float t = l2 < 1e-6f ? 0 : Math.Clamp(((cx - x0) * dx + (cy - y0) * dy) / l2, 0, 1);
        float px = x0 + dx * t - cx, py = y0 + dy * t - cy;
        return px * px + py * py <= r * r ? t : -1;
    }

    (float, float) EdgeSpawnPoint(List<Player> players)
    {
        float x = 0, y = 0;
        for (int tries = 0; tries < 8; tries++)
        {
            switch (_rng.Next(4))
            {
                case 0: x = _rng.NextSingle() * ArenaW; y = 0; break;
                case 1: x = _rng.NextSingle() * ArenaW; y = ArenaH; break;
                case 2: x = 0; y = _rng.NextSingle() * ArenaH; break;
                default: x = ArenaW; y = _rng.NextSingle() * ArenaH; break;
            }
            if (!players.Any(p => p.Alive && (p.X - x) * (p.X - x) + (p.Y - y) * (p.Y - y) < 400 * 400)) break;
        }
        return (x, y);
    }

    void SpawnZombie(List<Player> players)
    {
        var (x, y) = EdgeSpawnPoint(players);
        int hp = ZombieHp(_stage);
        _zombies.Add(new Zombie { Id = _nextZid++, X = x, Y = y, Hp = hp, MaxHp = hp, Speed = ZombieSpeed(_stage) * (0.85f + _rng.NextSingle() * 0.3f) });
    }

    // Snapshot written straight to JSON (no LINQ / anonymous objects) so the 60 Hz broadcast stays cheap
    byte[] BuildSnapshot()
    {
        var players = Players();
        // Chat rides along in snapshots for ~2 s (clients dedupe by id), so a skipped snapshot can't lose a message
        long nowMs = Environment.TickCount64;
        _chat.RemoveAll(x => nowMs - x.T > 2000);

        _buf.Clear();
        using (var w = new Utf8JsonWriter(_buf))
        {
            w.WriteStartObject();
            w.WriteString("t", "s");
            w.WriteNumber("ph", (int)_phase);
            w.WriteBoolean("solo", _solo);
            w.WriteBoolean("pa", _paused);
            w.WriteString("pb", _pausedBy);
            w.WriteNumber("st", _stage);
            w.WriteNumber("k", _kills);
            w.WriteNumber("tg", KillTarget(_stage));
            w.WriteBoolean("bs", _bossSpawned);
            w.WriteNumber("tm", (int)MathF.Ceiling(Math.Max(_timer, 0)));
            w.WriteNumber("rate", SpawnPerSecond[Math.Clamp(players.Count, 1, MaxPlayers)]);
            w.WriteNumber("lobby", _clients.Count);
            int team = 0; foreach (var p in players) team += p.Score;
            w.WriteNumber("sc", team);

            w.WriteStartArray("ch");
            foreach (var x in _chat)
            {
                w.WriteStartObject();
                w.WriteNumber("id", x.Id); w.WriteString("n", x.Name); w.WriteNumber("c", x.Color); w.WriteString("m", x.Text);
                w.WriteEndObject();
            }
            w.WriteEndArray();

            w.WriteStartArray("p");
            foreach (var p in players)
            {
                w.WriteStartObject();
                w.WriteNumber("i", p.Id); w.WriteString("n", p.Name);
                w.WriteNumber("x", (int)p.X); w.WriteNumber("y", (int)p.Y); w.WriteNumber("a", MathF.Round(p.Angle, 2));
                w.WriteNumber("h", p.Hp); w.WriteNumber("mh", p.MaxHp); w.WriteNumber("c", p.Color);
                w.WriteNumber("k", p.Kills); w.WriteNumber("s", p.Score);
                w.WriteNumber("d", p.Alive ? 0 : 1); w.WriteBoolean("pk", p.Picked);
                w.WriteStartArray("u"); foreach (var l in p.Lv) w.WriteNumberValue(l); w.WriteEndArray();
                w.WriteStartArray("o");
                if (_phase == Phase.StageClear && !p.Picked) foreach (var o in p.Offers) w.WriteNumberValue(o);
                w.WriteEndArray();
                w.WriteEndObject();
            }
            w.WriteEndArray();

            // zombies: [id, x, y, hp*100, maxHp*100, radius]  (radius > 14 = boss)
            w.WriteStartArray("z");
            foreach (var z in _zombies)
            {
                w.WriteStartArray();
                w.WriteNumberValue(z.Id); w.WriteNumberValue((int)z.X); w.WriteNumberValue((int)z.Y);
                w.WriteNumberValue((int)(z.Hp * 100)); w.WriteNumberValue((int)(z.MaxHp * 100)); w.WriteNumberValue((int)z.R);
                w.WriteEndArray();
            }
            w.WriteEndArray();

            // player bullets: [x, y, ownerId]
            w.WriteStartArray("b");
            foreach (var b in _bullets)
            {
                w.WriteStartArray(); w.WriteNumberValue((int)b.X); w.WriteNumberValue((int)b.Y); w.WriteNumberValue(b.Owner.Id); w.WriteEndArray();
            }
            w.WriteEndArray();

            // boss bullets: [x, y]
            w.WriteStartArray("eb");
            foreach (var b in _enemyBullets)
            {
                w.WriteStartArray(); w.WriteNumberValue((int)b.X); w.WriteNumberValue((int)b.Y); w.WriteEndArray();
            }
            w.WriteEndArray();

            w.WriteEndObject();
        }
        return _buf.WrittenSpan.ToArray();
    }
}
