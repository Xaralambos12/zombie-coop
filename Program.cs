using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

var builder = WebApplication.CreateBuilder(args);
// Hosting platforms provide the port via PORT; locally we default to 5000
var port = Environment.GetEnvironmentVariable("PORT") ?? "5000";
bool hosted = Environment.GetEnvironmentVariable("PORT") != null;
builder.WebHost.UseUrls($"http://0.0.0.0:{port}");
var app = builder.Build();

app.UseWebSockets();
app.UseDefaultFiles();
app.UseStaticFiles();

var multiGame = new Game(solo: false);   // one shared lobby for everyone who picks Multiplayer
_ = multiGame.RunAsync(app.Lifetime.ApplicationStopping);

app.Map("/ws", async ctx =>
{
    if (!ctx.WebSockets.IsWebSocketRequest) { ctx.Response.StatusCode = 400; return; }
    bool solo = ctx.Request.Query["mode"] == "solo";
    using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
    if (!solo) { await multiGame.HandleClientAsync(ws, ctx.RequestAborted); return; }

    // Solo: a private game instance that lives as long as this connection
    var soloGame = new Game(solo: true);
    using var cts = CancellationTokenSource.CreateLinkedTokenSource(app.Lifetime.ApplicationStopping);
    _ = soloGame.RunAsync(cts.Token);
    try { await soloGame.HandleClientAsync(ws, ctx.RequestAborted); }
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

class Client
{
    public int Id;
    public WebSocket Ws = null!;
    public Player? Player;      // null until "join" received
    public long LastChatMs, LastPauseMs;
    int _busy;

    // Latest-snapshot-wins: if the previous send is still in flight, skip this one.
    public void TrySend(byte[] data)
    {
        if (Ws.State != WebSocketState.Open) return;
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0) return;
        _ = Task.Run(async () =>
        {
            try { await Ws.SendAsync(data, WebSocketMessageType.Text, true, CancellationToken.None); }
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
    public int Kills;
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
    public float X, Y;
    public float Hp, MaxHp;
    public float Speed;
}

class Bullet
{
    public float X, Y, Dx, Dy, Dist, Dmg, Range;
    public int Pierce;
    public List<Zombie>? Hit;
    public Player Owner = null!;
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
    const float PlayerR = 14, ZombieR = 14;
    const float WalkSpeed = 170, RunSpeed = 290;
    const float BulletSpeed = 950;
    const int MaxZombiesAlive = 150;
    static readonly int[] SpawnPerSecond = { 0, 1, 2, 4, 7 };   // index = player count

    static int KillTarget(int stage) => 15 + 10 * stage;
    static int ZombieHp(int stage) => 2 + stage / 2;
    static float ZombieSpeed(int stage) => Math.Min(55 + stage * 6, 140);

    readonly object _lock = new();
    readonly List<Client> _clients = new();
    readonly List<Zombie> _zombies = new();
    readonly List<Bullet> _bullets = new();
    readonly Random _rng = new();

    Phase _phase = Phase.Lobby;
    int _stage = 1, _kills, _nextId = 1;
    float _spawnAcc, _timer;
    bool _paused;
    string _pausedBy = "";
    readonly List<ChatMsg> _chat = new();
    int _chatSeq;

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
        c.TrySend(Encoding.UTF8.GetBytes($"{{\"t\":\"welcome\",\"id\":{c.Id}}}"));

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
            lock (_lock) { _clients.Remove(c); }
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
        foreach (var p in Players()) { p.Kills = 0; p.Lv = new int[UpgradeCount]; p.Offers = Array.Empty<int>(); SpawnPlayer(p); }
        BeginStage();
    }

    void BeginStage()
    {
        _phase = Phase.Playing;
        _kills = 0; _spawnAcc = 0;
        _zombies.Clear(); _bullets.Clear();
        foreach (var p in Players()) SpawnPlayer(p);
    }

    void Step()
    {
        var players = Players();

        if (_phase == Phase.Lobby) return;

        // everyone left a running game: reset to an empty lobby
        if (players.Count == 0) { _phase = Phase.Lobby; _paused = false; _zombies.Clear(); _bullets.Clear(); return; }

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
            if (_timer <= 0) { _phase = Phase.Lobby; _zombies.Clear(); _bullets.Clear(); foreach (var p in players) SpawnPlayer(p); }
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
            if (dist > PlayerR + ZombieR - 2)
            {
                z.X += (target.X - z.X) / dist * z.Speed * Dt;
                z.Y += (target.Y - z.Y) / dist * z.Speed * Dt;
            }
            else if (target.HurtCd <= 0)
            {
                target.HurtCd = 0.6f;
                target.Hp -= 10;
                if (target.Hp <= 0) { target.Hp = 0; target.Alive = false; target.Fire = false; }
            }
        }

        // keep zombies from stacking on each other
        for (int i = 0; i < _zombies.Count; i++)
            for (int j = i + 1; j < _zombies.Count; j++)
            {
                var a = _zombies[i]; var b = _zombies[j];
                float dx = b.X - a.X, dy = b.Y - a.Y, d2 = dx * dx + dy * dy, min = ZombieR * 2;
                if (d2 < min * min && d2 > 0.0001f)
                {
                    float d = MathF.Sqrt(d2), push = (min - d) * 0.5f;
                    dx /= d; dy /= d;
                    a.X -= dx * push; a.Y -= dy * push; b.X += dx * push; b.Y += dy * push;
                }
            }

        // bullets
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
                    float t = SegmentCircle(x0, y0, b.X, b.Y, z.X, z.Y, ZombieR + 2);
                    if (t >= 0 && t < hitT) { hitT = t; hit = z; }
                }
                if (hit != null)
                {
                    hit.Hp -= b.Dmg;
                    if (b.Pierce > 0) { b.Pierce--; (b.Hit ??= new()).Add(hit); } else remove = true;
                    if (hit.Hp <= 0)
                    {
                        _zombies.Remove(hit);
                        _kills++; b.Owner.Kills++;
                    }
                }
            }
            if (remove) _bullets.RemoveAt(i);
        }

        // win / lose
        if (_kills >= KillTarget(_stage))
        {
            _phase = Phase.StageClear; _timer = 20f;
            _zombies.Clear(); _bullets.Clear();
            foreach (var p in players) { p.Picked = false; p.Offers = RollOffers(p); p.Fire = false; }
        }
        else if (players.Count > 0 && !players.Any(p => p.Alive))
        {
            _phase = Phase.GameOver; _timer = 7f;
        }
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

    void SpawnZombie(List<Player> players)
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
        int hp = ZombieHp(_stage);
        _zombies.Add(new Zombie { X = x, Y = y, Hp = hp, MaxHp = hp, Speed = ZombieSpeed(_stage) * (0.85f + _rng.NextSingle() * 0.3f) });
    }

    byte[] BuildSnapshot()
    {
        var players = Players();
        // Chat rides along in snapshots for ~2 s (clients dedupe by id), so a skipped snapshot can't lose a message
        long nowMs = Environment.TickCount64;
        _chat.RemoveAll(x => nowMs - x.T > 2000);
        var snap = new
        {
            t = "s",
            ch = _chat.Select(x => new { id = x.Id, n = x.Name, c = x.Color, m = x.Text }),
            ph = (int)_phase,
            solo = _solo,
            pa = _paused,
            pb = _pausedBy,
            st = _stage,
            k = _kills,
            tg = KillTarget(_stage),
            tm = (int)MathF.Ceiling(Math.Max(_timer, 0)),
            rate = SpawnPerSecond[Math.Clamp(players.Count, 1, MaxPlayers)],
            lobby = _clients.Count,
            p = players.Select(p => new { i = p.Id, n = p.Name, x = (int)p.X, y = (int)p.Y, a = MathF.Round(p.Angle, 2), h = p.Hp, mh = p.MaxHp, c = p.Color, u = p.Lv, o = _phase == Phase.StageClear && !p.Picked ? p.Offers : Array.Empty<int>(), pk = p.Picked, k = p.Kills, d = p.Alive ? 0 : 1 }),
            z = _zombies.Select(z => new[] { (int)z.X, (int)z.Y, (int)(z.Hp * 100), (int)(z.MaxHp * 100) }),
            b = _bullets.Select(b => new[] { (int)b.X, (int)b.Y }),
        };
        return JsonSerializer.SerializeToUtf8Bytes(snap);
    }
}





