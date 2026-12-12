using DungeonCrawler.Core;
using Godot;

namespace DungeonCrawler.Net;

public enum NetRole { Single, Server, Client }

/// <summary>
/// Autoload that owns the transport and the role. Single-player never touches it. A dedicated server is started from
/// the command line (<c>--server</c>); a client connects from the title screen or <c>--join=</c>. Everything that
/// crosses the wire goes through <see cref="ServerWorld"/> or <see cref="ClientWorld"/>.
/// </summary>
public partial class NetSession : Node
{
    public static NetSession Instance { get; private set; } = null!;
    public static bool IsServer => Instance?.Role == NetRole.Server;
    public static bool IsClient => Instance?.Role == NetRole.Client;
    public static bool IsNetworked => Instance != null && Instance.Role != NetRole.Single;

    public NetRole Role { get; private set; } = NetRole.Single;
    public INetTransport? Transport { get; private set; }
    public ServerWorld? Server { get; private set; }
    public ClientWorld? Client { get; private set; }
    public int Tick { get; private set; }
    public double Now => Time.GetTicksMsec() / 1000.0;
    public string Status { get; private set; } = "";
    public event Action<string>? StatusChanged;

    // command-line requests
    public bool ServerRequested { get; private set; }
    public int Port { get; private set; } = Protocol.DefaultPort;
    public string Bind { get; private set; } = "*";
    public string Campaign { get; private set; } = "offline";
    public ulong? Seed { get; private set; }
    public string SaveSlot { get; private set; } = "server";
    public int MaxPlayers { get; private set; } = Protocol.MaxPlayers;
    public bool QuitWhenEmpty { get; private set; }
    public string? StatusFile { get; private set; }
    public float AutosaveSeconds { get; private set; } = 60f;
    public string? JoinUrl { get; private set; }
    /// <summary>The server this client last dialled: the floor watchdog rejoins it as a last resort.</summary>
    public string? ServerUrl { get; private set; }
    public string JoinName { get; private set; } = "";
    public string JoinClass { get; private set; } = "class.warrior";
    public bool TestServer { get; private set; }
    public bool TestClient { get; private set; }
    /// <summary>The short client check: join a resumed server, confirm the character came back, leave.</summary>
    public bool TestRejoinOnly { get; private set; }
    /// <summary>The short client check against a server in the tavern: join, check the floor, strike the merchant's deal, leave.</summary>
    public bool TestJoinOnly { get; private set; }
    /// <summary>--net-test-ride (RIDE=1 scripts/net_test.sh): the server takes the party to floor 12 once a client is ready; the client checks the rides' set pieces and props there, and leaves.</summary>
    public bool TestRide { get; private set; }
    /// <summary>--net-test-ride-join (with --net-test-ride): the RIDE pass's second client, which joins during ride 2, checks that it sees the ride as it is within 1 s of its Ready, boards at stop 2 and rides ride 3.</summary>
    public bool TestRideJoin { get; private set; }
    /// <summary>--net-test-generator (GENERATOR=1 scripts/net_test.sh): floor 2 is the portal generator's; the first client pulls a regulator, walks into a wild portal with its bot, pulls the rest and breaks the machine with its blows (NetTestFlow.Generator.cs).</summary>
    public bool TestGenerator { get; private set; }
    /// <summary>--net-test-generator-join (with --net-test-generator): the GENERATOR pass's second client, which joins after the first pull, checks the catch-up and watches, then leaves and rejoins after the break.</summary>
    public bool TestGeneratorJoin { get; private set; }
    /// <summary>The server resumed a save at start (the scripted check expects a rejoin, not a fresh join).</summary>
    public bool Resumed { get; set; }
    /// <summary>--clauses=a,b:2 (run-structure): the contract every new game in this process signs (a server's world too), normalized by ClauseRules.</summary>
    public List<string>? Clauses { get; private set; }
    /// <summary>--net-stats: the server prints a traffic line every minute (and a table on quit); a client prints the table when it leaves.</summary>
    public bool NetStats { get; private set; }
    /// <summary>--net-soak: a joining client keeps its hero fighting (<see cref="Net.NetSoak"/>), for traffic measurements.</summary>
    public bool NetSoak { get; private set; }
    /// <summary>The live transport's per-kind counters (null in single player or on a test transport).</summary>
    public TrafficStats? Traffic => (Transport as WebSocketTransport)?.Stats;
    private double _nextStatsLine = 60;

    public override void _Ready()
    {
        Instance = this;
        ProcessMode = ProcessModeEnum.Always;
        foreach (var arg in OS.GetCmdlineUserArgs())
        {
            if (arg == "--server") ServerRequested = true;
            else if (arg.StartsWith("--port=")) Port = int.Parse(arg["--port=".Length..]);
            else if (arg.StartsWith("--bind=")) Bind = arg["--bind=".Length..];
            else if (arg.StartsWith("--campaign=")) Campaign = arg["--campaign=".Length..];
            else if (arg.StartsWith("--seed=")) Seed = ulong.Parse(arg["--seed=".Length..]);
            else if (arg.StartsWith("--clauses=")) Clauses = Adventure.Run.ClauseRules.Parse(arg["--clauses=".Length..]);
            else if (arg.StartsWith("--save=")) SaveSlot = arg["--save=".Length..];
            else if (arg.StartsWith("--max-players=")) MaxPlayers = Math.Clamp(int.Parse(arg["--max-players=".Length..]), 1, 8);
            else if (arg == "--quit-when-empty") QuitWhenEmpty = true;
            else if (arg.StartsWith("--status-file=")) StatusFile = arg["--status-file=".Length..];
            else if (arg.StartsWith("--autosave=")) AutosaveSeconds = float.Parse(arg["--autosave=".Length..], System.Globalization.CultureInfo.InvariantCulture);
            else if (arg.StartsWith("--join=")) JoinUrl = arg["--join=".Length..];
            else if (arg.StartsWith("--name=")) JoinName = arg["--name=".Length..];
            else if (arg.StartsWith("--class=")) JoinClass = arg["--class=".Length..];
            else if (arg == "--test-net-server") { TestServer = true; ServerRequested = true; }
            else if (arg == "--test-net-client") TestClient = true;
            else if (arg == "--test-net-rejoin") { TestClient = true; TestRejoinOnly = true; }
            else if (arg == "--net-test-join-only") TestJoinOnly = true;
            else if (arg == "--net-test-ride") TestRide = true;
            else if (arg == "--net-test-ride-join") TestRideJoin = true;
            else if (arg == "--net-test-generator") TestGenerator = true;
            else if (arg == "--net-test-generator-join") TestGeneratorJoin = true;
            else if (arg == "--net-stats") NetStats = true;
            else if (arg == "--net-soak") NetSoak = true;
        }
        if (ServerRequested || JoinUrl != null) CallDeferred(nameof(AutoStart));
    }

    private void AutoStart()
    {
        if (Main.Instance == null) { CallDeferred(nameof(AutoStart)); return; }
        if (ServerRequested) StartServer();
        else if (JoinUrl != null) Connect(JoinUrl, JoinName == "" ? "Player" : JoinName, JoinClass);
    }

    public void SetStatus(string text)
    {
        Status = text;
        GD.Print($"[net] {text}");
        StatusChanged?.Invoke(text);
    }

    // ---- server ------------------------------------------------------------------------------

    public bool StartServer()
    {
        if (Role != NetRole.Single) return false;
        var t = new WebSocketTransport();
        // the previous instance may still be letting go of the port (a restart, a redeploy): keep trying for a while
        var attempt = 0;
        while (!t.Listen(Port, Bind))
        {
            if (++attempt >= 30) { SetStatus(t.LastError); return false; }
            GD.Print($"[net] {t.LastError}; retrying ({attempt}/30)");
            OS.DelayMsec(1000);
            t = new WebSocketTransport();
        }
        Transport = t;
        Role = NetRole.Server;
        Engine.MaxFps = 60;
        Server = new ServerWorld { Name = "ServerWorld" };
        AddChild(Server);
        Server.Start(t);
        if (TestServer) AddChild(new NetTestFlow { Name = "TestFlow", ServerSide = true });
        SetStatus($"server listening on {Bind}:{Port} ({Campaign}, max {MaxPlayers})");
        Main.Instance.StartServerSession();
        return true;
    }

    // ---- client ------------------------------------------------------------------------------

    public bool Connect(string url, string playerName, string classId)
    {
        if (Role != NetRole.Single) Disconnect();
        var t = new WebSocketTransport();
        if (!t.Dial(url)) { SetStatus(t.LastError); return false; }
        Transport = t;
        Role = NetRole.Client;
        ServerUrl = url;
        Client = new ClientWorld { Name = "ClientWorld" };
        AddChild(Client);
        Client.Start(t, playerName, classId);
        if (TestClient && GetNodeOrNull("TestFlow") == null) AddChild(new NetTestFlow { Name = "TestFlow" }); // a watchdog rejoin reconnects: one flow only
        if (NetSoak && GetNodeOrNull("Soak") == null) AddChild(new NetSoak { Name = "Soak" });
        SetStatus($"connecting to {url}...");
        return true;
    }

    /// <summary>Leave the server (or stop it) and go back to single-player mode. The caller decides what the screen shows.</summary>
    public void Disconnect(string? reason = null)
    {
        if (Role == NetRole.Single) return;
        PrintTraffic("disconnect");
        Transport?.Close();
        Transport = null;
        if (Server != null) { Server.QueueFree(); Server = null; }
        if (Client != null) { Client.QueueFree(); Client = null; }
        Role = NetRole.Single;
        SetStatus(reason ?? "disconnected");
    }

    public void Send(NetMessage m, NetChannel channel = NetChannel.Reliable) => Transport?.Send(NetPeers.Server, NetCodec.Encode(m), channel);

    public override void _Process(double delta)
    {
        Transport?.Poll();
        if (Traffic is not { } stats) return;
        stats.Sample(Now);
        if (NetStats && Role == NetRole.Server && stats.Seconds(Now) >= _nextStatsLine)
        {
            _nextStatsLine += 60;
            GD.Print($"[net-stats] {stats.Summary(Now)}");
        }
    }

    /// <summary>The whole table once, when a --net-stats process leaves the session or quits.</summary>
    private void PrintTraffic(string why)
    {
        if (!NetStats || Traffic is not { } stats || _trafficPrinted.Contains(stats)) return;
        _trafficPrinted.Add(stats);
        GD.Print($"[net-stats] {Role.ToString().ToLowerInvariant()} traffic at {why}:\n{stats.Report(Now)}");
    }
    private readonly HashSet<TrafficStats> _trafficPrinted = new();

    public override void _ExitTree() => PrintTraffic("quit");

    public override void _PhysicsProcess(double delta)
    {
        if (Role == NetRole.Single) return;
        Tick++;
    }
}
