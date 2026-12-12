using DungeonCrawler.Core;
using DungeonCrawler.Dungeon;
using DungeonCrawler.Dungeon.Generation;
using DungeonCrawler.Party;
using Godot;

namespace DungeonCrawler.Adventure.Objectives;

/// <summary>
/// The running portal generator's wild portals (spec "Wild portals"; rules in <see cref="WildPortalRules"/>). On the server or solo it
/// keeps <see cref="WildPortalRules.OpenCount"/> of them open about the floor near the players in turn, each for
/// <see cref="WildPortalRules.Life"/> seconds with one destination; a player who walks into a mouth is thrown there, and the companions,
/// bots and escorts following them are set down beside them a moment later. Enemies and companions never step through. A client only
/// shows them on the server's word. It reads the generator's state every tick (a load or a wipe's reload restores it without an event),
/// and everything collapses when the generator breaks or the party wipes. Nothing of it is saved.
/// </summary>
public partial class WildPortals : Node
{
    /// <summary>Sickly green: never the villain's violet.</summary>
    public static readonly Color WildColor = new(0.35f, 1f, 0.45f);
    public const string FizzleLog = "The portal collapses on itself.";
    public const string JumpLog = "The portal spits you out somewhere else.";

    /// <summary>One open wild portal (server or solo): its mouth, the destination fixed for its life, and the seconds left.</summary>
    public sealed class Portal
    {
        public int Id { get; init; }
        public GridPos Mouth { get; init; }
        public GridPos Dest { get; init; }
        public float Left { get; internal set; }
        internal Node3D? Shown;
    }

    /// <summary>Wild portals open now (server or solo).</summary>
    public int OpenNow => _open.Count;
    /// <summary>Heroes thrown since the floor was built.</summary>
    public int Jumps { get; private set; }
    /// <summary>The open portals, oldest first (tests read them).</summary>
    public IReadOnlyList<Portal> Open => _open;
    /// <summary>
    /// Every open portal as a client must be shown it, with the seconds it has left: what a joiner, or a client whose floor was rebuilt,
    /// is sent when it is ready (<c>ServerWorld</c>), so no mouth that can throw it stands unseen.
    /// </summary>
    public List<(int Id, Vector3 At, float Seconds)> CatchUp() => _open.Where(p => p.Left > 0f).Select(p => (p.Id, MouthAt(p.Mouth), Math.Min(p.Left, WildPortalRules.Life))).ToList();
    /// <summary>Seconds before member <paramref name="member"/> may be thrown again (0: they may).</summary>
    public float CooldownLeft(int member) => _cooldown.TryGetValue(member, out var left) ? left : 0f;

    private PortalGeneratorController _gen = null!;
    private DungeonBuilder _builder = null!;
    private Random _rng = new();
    private readonly List<Portal> _open = new();
    /// <summary>The seconds before each portal still to open opens (a closed one is replaced after <see cref="WildPortalRules.Reopen"/>).</summary>
    private readonly List<float> _waiting = new();
    private readonly Dictionary<int, float> _cooldown = new();
    private readonly List<(Adventurer Jumper, GridPos Dest, float Left)> _followers = new();
    /// <summary>A client's portals by the server's id.</summary>
    private readonly Dictionary<int, Node3D> _shown = new();
    private int _nextId;
    private int _served;
    private HashSet<GridPos>? _reach;
    private float _reachAge;
    /// <summary>A prop, a closed door or a trap the plan laid: no mouth opens and nobody lands there (<see cref="WildPortalRules.Blocked"/>).</summary>
    private Func<GridPos, bool> _blocked = _ => false;

    private FloorLayout Layout => _gen.Layout;
    /// <summary>The open, throw and follow lines: only while the debug flow runs (normal play prints nothing).</summary>
    private static bool Trace => DebugTools.Instance?.TraceWild == true;

    public void Setup(PortalGeneratorController generator, DungeonBuilder builder)
    {
        Name = "WildPortals";
        _gen = generator;
        _builder = builder;
        _rng = new Random(generator.Layout.Seed ^ 0x3D17A1);
        _blocked = WildPortalRules.Blocked(builder.IsCellBlocked, builder.Contents?.ExtraTraps.Select(t => t.Cell) ?? Enumerable.Empty<GridPos>());
    }

    public override void _Ready()
    {
        _gen.Changed += OnGeneratorChanged;
        EventBus.Instance.PartyWiped += OnPartyWiped;
    }

    public override void _ExitTree()
    {
        _gen.Changed -= OnGeneratorChanged;
        EventBus.Instance.PartyWiped -= OnPartyWiped;
        Collapse(tell: false); // the floor is going: its visuals go with its root
    }

    /// <summary>The generator broke (server): every wild portal goes at once, not at the next tick.</summary>
    private void OnGeneratorChanged() { if (!_gen.Running) CollapseAll(); }

    /// <summary>A wipe: every portal closes and every hero may step through again at once (the floor reloads around them).</summary>
    private void OnPartyWiped()
    {
        CollapseAll();
        _cooldown.Clear();
    }

    /// <summary>Close every wild portal now (the generator broke, the party wiped; a client told the objective is done). A server tells its clients.</summary>
    public void CollapseAll() => Collapse(tell: true);

    private void Collapse(bool tell)
    {
        foreach (var p in _open)
        {
            Close(p.Shown, flash: tell);
            if (tell && !Net.NetSession.IsClient) EventBus.Instance.RaiseWildPortalOpened(p.Id, MouthAt(p.Mouth), 0f);
        }
        foreach (var shown in _shown.Values) Close(shown, flash: tell);
        _open.Clear();
        _shown.Clear();
        _waiting.Clear();
        _followers.Clear();
    }

    public override void _PhysicsProcess(double delta)
    {
        if (Net.NetSession.IsClient) return;
        if (Main.Instance is not { InGame: true } main || main.Builder.Layout != Layout || !main.Party.HasBodies) return;
        if (!_gen.Running) { if (_open.Count > 0 || _waiting.Count > 0) CollapseAll(); return; }
        var dt = (float)delta;
        _reachAge += dt;
        foreach (var member in _cooldown.Keys.ToList())
            if ((_cooldown[member] -= dt) <= 0f) _cooldown.Remove(member);
        TickFollowers(dt, main);
        for (var i = _open.Count - 1; i >= 0; i--)
            if ((_open[i].Left -= dt) <= 0f) _open.RemoveAt(i); // its visual closes itself on the same clock, here and on every screen
        TickJumps(main);
        TickOpenings(dt, main);
    }

    /// <summary>Keep the count the regulators allow: an empty place fills 2-5 s after it empties; a lowered count is met as portals close, never by closing one.</summary>
    private void TickOpenings(float dt, Main main)
    {
        var target = WildPortalRules.OpenCount(_gen.Holding);
        while (_open.Count + _waiting.Count < target) _waiting.Add(WildPortalRules.Reopen(_rng));
        while (_waiting.Count > 0 && _open.Count + _waiting.Count > target) _waiting.RemoveAt(_waiting.Count - 1);
        for (var i = _waiting.Count - 1; i >= 0; i--)
        {
            if ((_waiting[i] -= dt) > 0f) continue;
            if (TryOpen(main, null) != null) _waiting.RemoveAt(i);
            else _waiting[i] = 1f; // nowhere fits now (the players bunched by the stairs, say): try again in a second
        }
    }

    /// <summary>The bodies a wild portal takes: driven by a player (here or remote), standing, on foot, not fallen, mangled, bound or parked.</summary>
    private static IEnumerable<Adventurer> Walkers(Main main)
        => main.Party.Active.Where(a => a.Control is ControlKind.LocalHuman or ControlKind.Remote && !a.Downed && !a.Seated && !a.State.Fallen && !a.State.Mangled
            && Net.NetSession.Instance?.Server?.Bound.Contains(a.Index) != true);

    private IReadOnlySet<GridPos> Reach(bool fresh = false)
    {
        if (_reach == null || fresh || _reachAge >= 0.5f)
        {   // from the up stairs with the doors as they stand and the found passages open
            _reach = Layout.Reachable(Layout.UpStairs, _builder.IsCellBlocked, _builder.IsSecretOpen);
            _reachAge = 0f;
        }
        return _reach;
    }

    private List<GridPos> Taken() => _open.SelectMany(p => new[] { p.Mouth, p.Dest }).ToList();

    /// <summary>Open one portal serving <paramref name="served"/> (null: the next player in turn). Null when no cell fits.</summary>
    private Portal? TryOpen(Main main, Adventurer? served, GridPos? mouthAt = null)
    {
        var players = Walkers(main).ToList();
        if (served == null)
        {
            if (players.Count == 0) return null;
            served = players[_served++ % players.Count];
        }
        var layout = Layout;
        var reach = Reach();
        var taken = Taken();
        var heroes = main.Party.Active.Select(a => DungeonBuilder.WorldToCell(a.GlobalPosition)).ToList();
        var mouth = mouthAt ?? WildPortalRules.ChooseMouth(layout, DungeonBuilder.WorldToCell(served.GlobalPosition), heroes, taken, _blocked, reach, _rng);
        if (mouth is not { } m) return null;
        if (WildPortalRules.ChooseDestination(layout, m, taken, _gen.Count - _gen.Holding, _blocked, reach, _rng) is not { } dest) return null;
        var portal = new Portal { Id = ++_nextId, Mouth = m, Dest = dest, Left = WildPortalRules.Life };
        var at = MouthAt(m);
        portal.Shown = Visual(at, WildPortalRules.Life, portal.Id);
        _open.Add(portal);
        EventBus.Instance.RaiseWildPortalOpened(portal.Id, at, WildPortalRules.Life); // never RaisePortalOpened: that is the villain's reinforcements (and the siege test counts them)
        if (Trace) GD.Print($"[wild] portal {portal.Id} opens at {m} for {served.State.Name}, leading to {dest} (room {layout.Rooms.IndexOf(layout.RoomAt(dest)!)}), {_open.Count} open");
        return portal;
    }

    private Vector3 MouthAt(GridPos cell) => _builder.Surface(cell) + Vector3.Up * 0.05f;

    /// <summary>A player standing in a mouth (flat distance, the same level, its own cooldown spent) is thrown.</summary>
    private void TickJumps(Main main)
    {
        if (_open.Count == 0) return;
        foreach (var hero in Walkers(main).ToList())
        {
            if (_cooldown.ContainsKey(hero.Index)) continue;
            var pos = hero.GlobalPosition;
            if (_builder.IsUnderAt(pos)) continue; // in a cellar under a mouth
            foreach (var p in _open)
            {
                var mouth = _builder.Surface(p.Mouth);
                if (new Vector2(pos.X - mouth.X, pos.Z - mouth.Z).Length() > WildPortalRules.MouthRadius || Mathf.Abs(pos.Y - mouth.Y) > 1.5f) continue; // a ledge above is not the same level
                Jump(hero, p, main);
                break;
            }
        }
    }

    private void Jump(Adventurer hero, Portal p, Main main)
    {
        // the destination was safe when it opened; a door shut or a prop set since can make it otherwise: nobody moves (Review Focus 3).
        // A body standing on it (another player through first, a creature, an escort): the nearest free safe cell beside it, else nobody moves
        var reach = Reach(fresh: true);
        var occupied = Occupied(main, except: hero);
        GridPos? landing = null;
        if (WildPortalRules.Safe(Layout, p.Dest, _blocked, reach))
            landing = !occupied.Contains(p.Dest) ? p.Dest
                : WildPortalRules.FollowerCells(Layout, p.Dest, int.MaxValue, _blocked, reach).Where(c => !occupied.Contains(c)).Cast<GridPos?>().FirstOrDefault(); // every safe cell within reach, nearest first
        if (landing is not { } land)
        {
            CloseEarly(p);
            EventBus.Instance.Log(FizzleLog);
            if (Trace) GD.Print($"[wild] portal {p.Id} at {p.Mouth} fizzles under {hero.State.Name}: {p.Dest} is no longer safe, or nowhere beside it is free");
            return;
        }
        var from = hero.GlobalPosition;
        var to = _builder.Surface(land) + Vector3.Up * 0.3f;
        var look = _builder.Surface(Layout.RoomAt(land)?.Center ?? land);
        // a remote player: the established pair, a ForcePose with the pose guard, then the reset of velocity, fall and path. The ForcePose
        // carries the body's yaw, so it is turned toward the room first: the player's own screen faces it too
        if (Net.NetSession.IsServer && hero.Control == ControlKind.Remote)
        {
            var flat = new Vector2(look.X - to.X, look.Z - to.Z);
            if (flat.LengthSquared() > 0.001f) hero.Rotation = new Vector3(0f, Mathf.Atan2(-flat.X, -flat.Y), 0f);
            hero.Shove(to);
        }
        hero.Teleport(to, look);
        hero.Shake(0.15f, 0.25f);
        _cooldown[hero.Index] = WildPortalRules.Cooldown;
        Jumps++;
        ShowJump(from, to);
        EventBus.Instance.RaiseWildJump(hero.Index, from, to);
        // the line is the jumper's own: a remote player's screen alone is told (the others see the flash)
        if (Net.NetSession.IsServer && hero.Control == ControlKind.Remote) Net.NetSession.Instance.Server?.TellMember(hero.Index, JumpLog);
        else EventBus.Instance.Log(JumpLog);
        _gen.NoteJump(hero.State.Name);
        _followers.Add((hero, land, WildPortalRules.FollowDelay));
        LastLanding = land;
        LastDestTaken = occupied.Contains(p.Dest);
        if (Trace) GD.Print($"[wild] {hero.State.Name} steps into portal {p.Id} at {p.Mouth} and lands at {land}{(land != p.Dest ? $" beside {p.Dest} (a body stood on it)" : "")}");
    }

    /// <summary>Close <paramref name="p"/> before its time (a fizzle), telling every client: its close form, no seconds left.</summary>
    private void CloseEarly(Portal p)
    {
        _open.Remove(p);
        Close(p.Shown, flash: true);
        EventBus.Instance.RaiseWildPortalOpened(p.Id, MouthAt(p.Mouth), 0f);
    }

    /// <summary>Close open portal <paramref name="id"/> now, as a fizzle closes one, with no line (tests: the co-op pass closes one inside a joiner's join window). False when it is not open here.</summary>
    public bool CloseNow(int id)
    {
        if (Net.NetSession.IsClient || _open.FirstOrDefault(p => p.Id == id) is not { } portal) return false;
        CloseEarly(portal);
        return true;
    }

    /// <summary>Where the last throw set its hero down: the portal's destination, or the free cell beside it when a body stood there (tests).</summary>
    public GridPos? LastLanding { get; private set; }
    /// <summary>A body stood on the last throw's destination as it was thrown, so it landed beside it (tests).</summary>
    public bool LastDestTaken { get; private set; }
    /// <summary>A client's wild portals still showing, by the server's id (tests).</summary>
    public IReadOnlyCollection<int> ShownIds => _shown.Where(kv => IsInstanceValid(kv.Value) && !kv.Value.IsQueuedForDeletion()).Select(kv => kv.Key).ToList();
    /// <summary>Where a client's wild portal <paramref name="id"/> stands: its ring, 1.1 m over the mouth (tests); null when it does not show.</summary>
    public Vector3? ShownAt(int id) => _shown.TryGetValue(id, out var n) && IsInstanceValid(n) && !n.IsQueuedForDeletion() ? n.GlobalPosition : null;

    /// <summary>The main-layer cells a body stands on: every hero in the world but <paramref name="except"/>, every living creature, every NPC.</summary>
    private HashSet<GridPos> Occupied(Main main, Adventurer? except)
    {
        var cells = new HashSet<GridPos>();
        void Add(Node3D n) { if (!_builder.IsUnderAt(n.GlobalPosition)) cells.Add(DungeonBuilder.WorldToCell(n.GlobalPosition)); }
        foreach (var a in main.Party.Active) if (a != except) Add(a);
        foreach (var e in Enemies.Enemy.Live) if (IsInstanceValid(e) && e.IsAlive) Add(e);
        foreach (var n in GetTree().GetNodesInGroup("npcs").OfType<Npc>()) if (IsInstanceValid(n) && !n.Dead) Add(n);
        return cells;
    }

    /// <summary>A moment after a jump, whoever follows the jumper is set down beside them; those already near stay, and any the ground cannot seat walk.</summary>
    private void TickFollowers(float dt, Main main)
    {
        for (var i = _followers.Count - 1; i >= 0; i--)
        {
            var (jumper, dest, left) = _followers[i];
            if ((left -= dt) > 0f) { _followers[i] = (jumper, dest, left); continue; }
            _followers.RemoveAt(i);
            if (IsInstanceValid(jumper) && !jumper.Parked) SetDownFollowers(jumper, dest, main);
        }
    }

    private void SetDownFollowers(Adventurer jumper, GridPos dest, Main main)
    {
        var party = main.Party;
        var landing = _builder.Surface(dest);
        bool Near(Vector3 at) => DungeonBuilder.WorldToCell(at).ManhattanDistance(dest) <= WildPortalRules.FollowerReach && !_builder.IsUnderAt(at) && Mathf.Abs(at.Y - landing.Y) < 1.5f;
        Adventurer LeadOf(Adventurer a) => a.Leader is { } l && IsInstanceValid(l) && !l.Parked ? l : party.Lead; // the body a companion follows (solo: the lead)
        var bodies = party.Active.Where(a => a != jumper && a.Control == ControlKind.Companion && !a.Downed && !a.Seated && LeadOf(a) == jumper && !Near(a.GlobalPosition)).ToList();
        // an escort follows the party's lead (Npc's catch-up); it comes along when that is the jumper
        var escorts = party.Lead == jumper
            ? GetTree().GetNodesInGroup("npcs").OfType<Npc>().Where(n => IsInstanceValid(n) && n.Escorting && !n.Downed && !n.Dead && !n.Seated && !Near(n.GlobalPosition)).ToList()
            : new List<Npc>();
        if (bodies.Count + escorts.Count == 0) { if (Trace) GD.Print($"[wild] everyone following {jumper.State.Name} is already beside {dest}"); return; }
        var occupied = Occupied(main, except: null); // the jumper's own cell and whoever stands near: nobody is set down inside a body
        var need = bodies.Count + escorts.Count;
        var cells = WildPortalRules.FollowerCells(Layout, dest, int.MaxValue, _blocked, Reach(fresh: true)).Where(c => !occupied.Contains(c)).Take(need).ToList(); // every safe cell within reach, nearest first
        var k = 0;
        foreach (var a in bodies)
        {
            if (k >= cells.Count) break;
            a.Teleport(_builder.Surface(cells[k++]) + Vector3.Up * 0.3f, landing);
        }
        foreach (var n in escorts)
        {
            if (k >= cells.Count) break;
            n.GetOut(_builder.Surface(cells[k++]) + Vector3.Up * 0.1f); // on foot this is the catch-up's own reset: placed, stopped, its path dropped; it keeps following
        }
        if (Trace) GD.Print($"[wild] {k} of {bodies.Count + escorts.Count} following {jumper.State.Name} set down beside {dest}");
    }

    /// <summary>Open one beside the first player at once (tests): the nearest fitting cell 2-4 steps from them, else wherever a mouth may open.</summary>
    public void Hurry()
    {
        if (Net.NetSession.IsClient || !_gen.Running || Main.Instance is not { InGame: true } main) return;
        if (Walkers(main).FirstOrDefault() is not { } hero) return;
        var at = DungeonBuilder.WorldToCell(hero.GlobalPosition);
        var taken = Taken();
        var beside = WildPortalRules.FollowerCells(Layout, at, 12, _blocked, Reach(fresh: true))
            .Where(c => c.ManhattanDistance(at) >= 2 && taken.All(t => t.ManhattanDistance(c) >= WildPortalRules.MouthClear)).Cast<GridPos?>().FirstOrDefault();
        if (beside != null && TryOpen(main, hero, beside) != null) return;
        TryOpen(main, hero);
    }

    // ---- what every screen sees ----------------------------------------------------------------------------------

    /// <summary>A client: the server opened wild portal <paramref name="id"/> for <paramref name="seconds"/>, or closed it early (0 or less).</summary>
    public void Show(int id, Vector3 at, float seconds)
    {
        if (_shown.Remove(id, out var old)) Close(old, flash: seconds <= 0f);
        if (seconds > 0f && Visual(at, seconds, id) is { } shown) _shown[id] = shown;
        foreach (var gone in _shown.Where(kv => !IsInstanceValid(kv.Value)).Select(kv => kv.Key).ToList()) _shown.Remove(gone);
    }

    /// <summary>A throw: a green flash and a sound at both ends (every screen; the body itself moves by the server's word).</summary>
    public void ShowJump(Vector3 from, Vector3 to)
    {
        if (_builder.FloorRoot is not { } root || !IsInstanceValid(root)) return;
        foreach (var at in new[] { from, to })
        {
            Combat.Fx.HitFx.SpellBurst(root, at + Vector3.Up * 1.0f, WildColor);
            Audio.Synth.PlayAt(root, Audio.Synth.Thud(), at + Vector3.Up, -6f, pitch: 1.6f);
        }
    }

    /// <summary>The reinforcement portal's ring in green, flickering, standing about <paramref name="seconds"/> in all.</summary>
    private static Node3D? Visual(Vector3 at, float seconds, int id)
    {
        if (PortalSpawner.Instance is not { } spawner || !IsInstanceValid(spawner) || !spawner.IsInsideTree()) return null;
        var node = spawner.ShowPortal(at, WildColor, seconds - 1.3f); // 0.6 s to open and 0.7 s to close around the hold
        node.Name = $"WildPortal{id}";
        return node;
    }

    private static void Close(Node3D? shown, bool flash)
    {
        if (shown == null || !IsInstanceValid(shown) || shown.IsQueuedForDeletion()) return;
        if (flash && shown.GetParent() is Node3D parent) Combat.Fx.HitFx.SpellBurst(parent, shown.GlobalPosition, WildColor);
        shown.QueueFree();
    }
}
