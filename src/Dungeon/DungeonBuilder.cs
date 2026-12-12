using DungeonCrawler.Adventure;
using DungeonCrawler.Core;
using DungeonCrawler.Dungeon.Defs;
using DungeonCrawler.Dungeon.Generation;
using DungeonCrawler.Dungeon.Props;
using DungeonCrawler.Enemies;
using DungeonCrawler.Enemies.Defs;
using DungeonCrawler.Items;
using Godot;

namespace DungeonCrawler.Dungeon;

/// <summary>
/// Turns a <see cref="FloorLayout"/> into scene nodes: one GridMap for structure and instanced scenes for stairs,
/// enemies and props. Only one floor exists at a time; <see cref="Build"/> frees the previous one.
/// </summary>
public partial class DungeonBuilder : Node3D
{
    public const float CellSize = 4f;
    public const float FloorTop = 0.2f;

    private const int ItemFloor = 0;
    private const int ItemWall = 1;
    private const int ItemCeiling = 2;
    private const int ItemRampBase = 3; // 3..10: 4 directions x {low half, high half}
    private const int ItemChamferBase = 11; // 11..14: a 45° wall piece per open diagonal
    // 15 is free: water cells get no floor item at all; WaterSurface builds their sunken bed
    private const int ItemBuckledBase = 16; // 16..19: floor slabs heaved into ridges and domes
    private const int ItemVaultBase = 20; // 20..22: vaulted ceiling pieces, see VaultPiece (barrel along X, barrel along Z, groin)
    private const int ItemVaultBrokenBase = 23; // 23..25: the same pieces with the crown fallen in (a ruin's collapse)
    private const int ItemRampVaultBase = 26; // 26..33: the ceiling over a ramp, a vault that climbs with it, 4 directions x {low half, high half}
    /// <summary>Floor cells whose slab is tilted or heaved this floor; picked from the seed before the grid is built.</summary>
    private readonly Dictionary<GridPos, int> _buckled = new();
    private List<GridPos> _sparedRailBuckles = new();
    private int _dynamicSerial;
    private readonly HashSet<int> _spawnedPlanned = new();
    /// <summary>
    /// Every planned spawn index (0 and up: the layout's, the viewer orc's, the drift ambushers') this build has placed. A
    /// planned enemy that is no longer under the floor root died and its corpse was freed, so <c>FloorStateCapture</c>
    /// saves it dead whatever range its index is in (the viewer orc's 90000 used to come back on every reload and revisit).
    /// </summary>
    public IReadOnlySet<int> SpawnedPlanned => _spawnedPlanned;
    /// <summary>Game seed of the floor being built (for per-actor seeds placed by the builder).</summary>
    public ulong GameSeed { get; private set; }
    public IReadOnlyDictionary<GridPos, int> BuckledCells => _buckled;
    /// <summary>The rail lane cells this floor's buckle roll picked and laid flat instead (the track lies on a flat slab); empty before a build.</summary>
    public IReadOnlyList<GridPos> SparedRailBuckles => _sparedRailBuckles;
    public const float LevelHeight = 4f;
    private static readonly GridPos[] RampDirs = { new(1, 0), new(-1, 0), new(0, 1), new(0, -1) };

    private readonly Dictionary<string, MeshLibrary> _libraries = new();
    private readonly List<ThemeDef> _themes = new();
    private readonly Dictionary<string, EnemyProfile> _enemies = new();
    private readonly List<TierDef> _tiers = new();
    private readonly HashSet<GridPos> _closedDoors = new();
    private readonly HashSet<GridPos> _openSecrets = new();
    private GridMap? _grid;

    private Node3D? _floorRoot;
    private PackedScene _enemyScene = null!, _stairsScene = null!, _chestScene = null!, _barrelScene = null!, _trapScene = null!, _doorScene = null!, _leverScene = null!, _lootScene = null!, _secretScene = null!, _npcScene = null!;

    public FloorLayout? Layout { get; private set; }
    /// <summary>
    /// The objective the current floor was dealt (its spec's), which the layout may have given up (<c>Layout.Objective</c> null: no room
    /// could seat it, so the floor plays as an ordinary one). A server sends this kind, not the layout's, so a client generates from the
    /// same spec and falls back the same way; the objective that runs is always the layout's.
    /// </summary>
    public FloorObjectiveKind DealtObjective { get; private set; }
    public IReadOnlyDictionary<string, EnemyProfile> Roster => _enemies;
    /// <summary>What populated the current layout (enemy placements with their save indices).</summary>
    public FloorContents? Contents { get; private set; }
    public Node3D? FloorRoot => _floorRoot;
    public TierDef? CurrentTier { get; private set; }
    /// <summary>The look the current floor wears (textures and lighting).</summary>
    public ThemeDef? CurrentTheme { get; private set; }
    public IReadOnlyList<ThemeDef> Themes => _themes;
    public List<ThemeProfile> ThemeProfiles() => _themes.Select(t => t.ToProfile()).ToList();
    public int CurrentFloor { get; private set; }

    public override void _Ready()
    {
        _enemyScene = GD.Load<PackedScene>("res://scenes/Enemies/Enemy.tscn");
        _stairsScene = GD.Load<PackedScene>("res://scenes/Props/Stairs.tscn");
        _chestScene = GD.Load<PackedScene>("res://scenes/Props/Chest.tscn");
        _barrelScene = GD.Load<PackedScene>("res://scenes/Props/Barrel.tscn");
        _trapScene = GD.Load<PackedScene>("res://scenes/Props/Trap.tscn");
        _doorScene = GD.Load<PackedScene>("res://scenes/Props/Door.tscn");
        _leverScene = GD.Load<PackedScene>("res://scenes/Props/Lever.tscn");
        _lootScene = GD.Load<PackedScene>("res://scenes/Props/LootDrop.tscn");
        _secretScene = GD.Load<PackedScene>("res://scenes/Props/SecretWall.tscn");
        _npcScene = GD.Load<PackedScene>("res://scenes/Props/Npc.tscn");
        foreach (var def in Registry.Instance.All<EnemyDef>()) _enemies[def.Id] = def.ToProfile();
        _tiers.AddRange(Registry.Instance.All<TierDef>().OrderBy(t => t.Index));
        _themes.AddRange(Registry.Instance.All<ThemeDef>().OrderBy(t => t.TierIndex).ThenBy(t => t.Id));
        foreach (var tier in _tiers) if (_themes.All(t => t.TierIndex != tier.Index)) _themes.Add(ThemeDef.FromTier(tier)); // every tier has at least its own look
        GD.Print($"[DungeonBuilder] {_tiers.Count} tiers, {_themes.Count} themes, {_enemies.Count} enemy types");
    }

    public static GridPos WorldToCell(Vector3 world) => new((int)Mathf.Floor(world.X / CellSize), (int)Mathf.Floor(world.Z / CellSize));
    /// <summary>Cell centre at ground level (no height). Prefer <see cref="Surface"/> for placing things.</summary>
    public static Vector3 CellToWorld(GridPos p) => new(p.X * CellSize + CellSize / 2f, FloorTop, p.Y * CellSize + CellSize / 2f);

    /// <summary>Cell centre on its walking surface, on the main or under layer.</summary>
    public Vector3 Surface(GridPos p, bool under = false)
    {
        var c = CellToWorld(p);
        if (under || Layout == null) return c;
        c.Y = FloorTop + Layout.HeightOf(p);
        return c;
    }

    /// <summary>Is a position on the under layer (a cellar or its tunnel)?</summary>
    public bool IsUnderAt(Vector3 world)
    {
        if (Layout == null) return false;
        var cell = WorldToCell(world);
        return Layout.IsUnder(cell) && world.Y < LevelHeight * 0.5f;
    }

    public bool IsSecretOpen(GridPos cell) => _openSecrets.Contains(cell);

    /// <summary>Debug: which library items occupy a cell at y indices 0..2.</summary>
    public string DebugCell(GridPos c)
    {
        if (_grid == null) return "?";
        string Item(int y) { var i = _grid.GetCellItem(new Vector3I(c.X, y, c.Y)); return i == GridMap.InvalidCellItem ? "-" : _grid.MeshLibrary!.GetItemName(i); }
        return $"{c}[{Item(0)}|{Item(1)}|{Item(2)}]";
    }

    /// <summary>Turn a secret wall into a doorway: the cube goes, a floor slab takes its place, and the gap above is roofed.</summary>
    public void OpenSecret(GridPos cell, int level)
    {
        _openSecrets.Add(cell);
        if (_grid == null) return;
        _grid.SetCellItem(new Vector3I(cell.X, level, cell.Y), ItemFloor);
        var above = new Vector3I(cell.X, level + 1, cell.Y);
        if (_grid.GetCellItem(above) == GridMap.InvalidCellItem) _grid.SetCellItem(above, Layout != null ? CeilingFor(Layout, cell, level, asOpen: true) : ItemCeiling);
    }

    public TierDef? TierFor(int floor) => _tiers.Count == 0 ? null : _tiers[Math.Min(_tiers.Count - 1, TierRules.TierIndex(floor))];

    /// <summary>
    /// Generator knobs for a floor: the tier's defaults, adjusted by the campaign's per-floor overrides, in the shape the
    /// floor takes (see <see cref="LayoutFor"/>). <paramref name="gameSeed"/> defaults to the running game's seed.
    /// </summary>
    public FloorSpec SpecFor(int floor, ulong? gameSeed = null)
    {
        var spec = TierFor(floor)?.ToSpec(floor) ?? new FloorSpec
        {
            EnemyCount = Math.Min(4 + floor, 14), ChestCount = 2, BossFloor = TierRules.IsBossFloor(floor), LockedChestCount = floor >= 2 ? 1 : 0, Floor = floor,
        };
        var seed = gameSeed ?? Game.Instance?.GameSeed ?? GameSeed;
        var layout = LayoutFor(floor, seed);
        // an old save's floors were built before the hazards existed: they stay as they were, reserved cells and all
        spec = spec with { Layout = layout, Objective = ObjectiveFor(floor, seed, layout), HazardsEnabled = floor >= (Game.Instance?.Adventure?.HazardsFromFloor ?? 1), SafeRoom = floor == 0 || !Adventure.Run.ClauseRules.Active.NoSafeRoom }; // No Rest for the Hired: no safe room below the tavern
        if (DebugTools.Instance?.ForcedHazard is { } fh && (DebugTools.Instance.ForcedHazardFloor is not { } onFloor || onFloor == floor)) spec = spec with { ForceHazard = fh.StartsWith("spike") ? HazardKind.SpikeBed : HazardKind.Press };
        var overrides = Game.Instance?.Adventure?.Campaign?.OutlineFor(floor)?.SpecOverrides;
        return overrides is { IsEmpty: false } ? overrides.Apply(spec) : spec;
    }

    /// <summary>
    /// The floor's objective: what the server dealt (a client), else an --objective override, else the campaign's
    /// choice, else the seed's deal (the run's own deal: an old save's is the four kinds it began with, see
    /// <see cref="FloorObjectives.DealOf"/>); never on a boss floor, never one the shape cannot hold, never one not yet built.
    /// </summary>
    public FloorObjectiveKind ObjectiveFor(int floor, ulong gameSeed, LayoutKind layout)
    {
        FloorObjectiveKind kind;
        if (Net.NetSession.IsClient && Game.Instance?.ServerObjectives.TryGetValue(floor, out var served) == true) kind = served;
        else if (FloorObjectives.TryParse(DebugTools.Instance?.ForcedObjective, out var forced)) kind = forced;
        else if (FloorObjectives.TryParse(Game.Instance?.Adventure?.Campaign?.OutlineFor(floor)?.Objective, out var wanted) && floor >= 2) kind = wanted;
        else kind = FloorObjectives.Pick(gameSeed, floor, layout, Game.Instance?.Adventure is { } adventure ? FloorObjectives.DealOf(adventure.ObjectiveDeal) : FloorObjectives.CurrentDeal);
        if (floor < 2 || TierRules.IsBossFloor(floor) || !FloorObjectives.Compatible(kind, layout) || !FloorObjectives.Implemented.Contains(kind)) return FloorObjectiveKind.None; // floor 1 teaches
        return kind;
    }

    /// <summary>The floor's shape: the tavern on floor 0, else a --layout override, else the campaign's choice when it names one (never the tavern), else the seed's deal.</summary>
    public LayoutKind LayoutFor(int floor, ulong gameSeed)
    {
        if (floor == 0) return LayoutKind.Tavern; // the tavern is the tavern, whatever --layout or the outline say
        if (LayoutKinds.TryParse(DebugTools.Instance?.ForcedLayout, out var forced)) return forced;
        var wanted = Game.Instance?.Adventure?.Campaign?.OutlineFor(floor)?.Layout;
        if (LayoutKinds.TryParse(wanted, out var chosen) && chosen != LayoutKind.Tavern && (!TierRules.IsBossFloor(floor) || LayoutKinds.BossKinds.Contains(chosen))) return chosen;
        return LayoutKinds.Pick(gameSeed, floor);
    }

    private readonly HashSet<GridPos> _propCells = new();
    /// <summary>Closed doors and solid props (chests) that enemies must path around.</summary>
    public bool IsCellBlocked(GridPos cell) => _closedDoors.Contains(cell) || _propCells.Contains(cell);
    public void SetDoorOpen(GridPos cell) => _closedDoors.Remove(cell);
    public void SetDoorClosed(GridPos cell) => _closedDoors.Add(cell);
    public void BlockCell(GridPos cell) => _propCells.Add(cell);
    /// <summary>A prop that blocked <paramref name="cell"/> has gone (a cage wagon coupled off its siding).</summary>
    public void UnblockCell(GridPos cell) => _propCells.Remove(cell);
    private readonly HashSet<GridPos> _enemyOnlyCells = new();
    /// <summary>Everything <see cref="IsCellBlocked"/> blocks, plus the safe room and its door cell: only enemies are kept out of it.</summary>
    public bool IsCellBlockedForEnemies(GridPos cell) => IsCellBlocked(cell) || _enemyOnlyCells.Contains(cell);

    public const float DangerWeightCompanion = 50f;
    public const float DangerWeightSmart = 12f;
    public const float DangerWeightMindless = 0f;
    private readonly Dictionary<GridPos, float> _danger = new();
    /// <summary>How dangerous a cell is right now, 0..1: a lethal hazard arming or closing over it. Pathfinders add it to their step cost.</summary>
    public float DangerAt(GridPos cell) => _danger.TryGetValue(cell, out var d) ? d : 0f;
    public void SetDanger(GridPos cell, float value) { if (value <= 0f) _danger.Remove(cell); else _danger[cell] = Math.Min(1f, value); }
    public void ClearDanger(IEnumerable<GridPos> cells) { foreach (var c in cells) _danger.Remove(c); }
    /// <summary>Any cell between two points (sampled every half cell) carrying danger.</summary>
    public bool DangerAlong(Vector3 from, Vector3 to)
    {
        if (_danger.Count == 0) return false;
        var steps = Math.Max(1, (int)(from.DistanceTo(to) / (CellSize * 0.5f)));
        for (var i = 0; i <= steps; i++) if (DangerAt(WorldToCell(from.Lerp(to, i / (float)steps))) > 0f) return true;
        return false;
    }

    /// <summary>The straight way between two points leaves a steered body's footing (<see cref="CrevasseRules.FootingAlong"/>): over a chasm, or off a plank's boards.</summary>
    public bool DropAlong(Vector3 from, Vector3 to)
        => Layout is { ChasmCount: > 0 } layout && !CrevasseRules.FootingAlong(layout, CellSize, new System.Numerics.Vector2(from.X, from.Z), new System.Numerics.Vector2(to.X, to.Z));

    /// <summary>
    /// Seconds this floor has run: on the server and in single player the sum of the physics steps since it was built (1/60 s a
    /// tick at 60 Hz, 1/90 s at 90 Hz), so the floor keeps real time at any rate; on a client the server's floor clock
    /// (<see cref="Net.FloorClock"/>, fed by the server's pairs; 0 before the first).
    /// </summary>
    public double FloorSeconds { get; private set; }
    /// <summary>
    /// The floor's 60 Hz metronome (<see cref="Net.FloorClock.TickOf"/> of <see cref="FloorSeconds"/>): periodic hazards and the
    /// set pieces run on it. At 60 Hz it counts the physics ticks as it always did; at 90 Hz it still counts 60 a second; on a
    /// client it follows the server's.
    /// </summary>
    public int FloorTick { get; private set; }
    /// <summary>
    /// The server's clock (<c>NetSession.Instance.Now</c>) when <see cref="FloorSeconds"/> was last set here (a server or single player):
    /// the floor clock's pair is (FloorSeconds, this), stamped where the floor time is made, never a step later.
    /// </summary>
    public double FloorStampNow { get; private set; }
    private Net.ElapsedSeconds _floorElapsed;
    public override void _PhysicsProcess(double delta)
    {
        if (Net.NetSession.IsClient) FloorSeconds = Net.NetSession.Instance.Client?.ReadFloorSeconds() ?? 0;
        else
        {
            _floorElapsed.Add(delta);
            FloorSeconds = _floorElapsed.Value;
            FloorStampNow = Net.NetSession.Instance?.Now ?? 0;
        }
        FloorTick = Net.FloorClock.TickOf(FloorSeconds);
    }

    private readonly List<Node3D> _hazards = new();
    /// <summary>The lethal hazard nodes on this floor (Press, SpikeBed), by placement index.</summary>
    public IReadOnlyList<Node3D> Hazards => _hazards;
    /// <summary>Whether the lethal hazard with this placement index is back at rest (a Mangled body may be pulled free). True when no such hazard exists.</summary>
    /// <summary>Something landed on this cell (an arrow, a trap going off): a hazard plate there counts it as a step.</summary>
    public void TripPlateAt(Vector3 at, Node3D by)
    {
        var cell = WorldToCell(at);
        foreach (var h in _hazards)
        {
            switch (h)
            {
                case Props.Press p when p.Placement.Plate == cell: p.Plate.Trip(by); break;
                case Props.SpikeBed b when b.Variant == HazardVariant.Pressure && b.Placement.Plate == cell: b.Plate.Trip(by); break;
            }
        }
    }

    public bool HazardArmed(int index)
    {
        foreach (var h in _hazards)
        {
            if (!IsInstanceValid(h)) continue;
            if (h is Props.Press p && p.Index == index) return p.Armed;
            if (h is Props.SpikeBed b && b.Index == index) return b.Armed;
        }
        return true;
    }

    public EnemyProfile? EnemyProfile(string id) => _enemies.TryGetValue(id, out var p) ? p : null;

    /// <summary>Build a floor. With a plan, enemies and extras follow it (falling back to legacy population if it no longer fits the layout).</summary>
    public FloorLayout Build(int floorIndex, ulong gameSeed, FloorPlan? plan = null, PartySnapshot? party = null)
    {
        Clear();
        GameSeed = gameSeed;
        var seed = Rng.FloorSeed(gameSeed, floorIndex);
        var tier = TierFor(floorIndex);
        var spec = SpecFor(floorIndex, gameSeed);
        var layout = FloorGenerator.Generate(spec, seed);
        Layout = layout;
        DealtObjective = spec.Objective;
        if (spec.RailCount > 0 && layout.Kind == LayoutKind.Ring && layout.Rail == null)
            GD.PushWarning($"[rails] floor {floorIndex} asked for rails but got none: {layout.RailFailure}");
        CurrentTier = tier;
        CurrentFloor = floorIndex;
        CurrentTheme = ThemeFor(floorIndex, gameSeed);
        FloorContents? contents = null;
        if (plan != null)
        {
            contents = AdventurePlanning.ResolveStored(layout, spec, plan, tier?.ToProfile(), _enemies, floorIndex, seed, party ?? PartySnapshot.Expected(floorIndex), out var report, Game.Instance?.Adventure.Memory.Flags, ExtraElites);
            if (contents == null) GD.PushWarning($"[DungeonBuilder] floor {floorIndex}: stored plan rejected ({report}), using legacy population");
            else if (report.Repairs.Count > 0) GD.Print($"[DungeonBuilder] floor {floorIndex}: plan repaired: {string.Join("; ", report.Repairs)}");
            if (contents is { Dropped.Count: > 0 }) GD.Print($"[DungeonBuilder] floor {floorIndex}: could not place: {string.Join("; ", contents.Dropped)}");
        }
        contents ??= LegacyPopulator.Populate(layout, tier?.ToProfile(), _enemies, floorIndex, seed, ExtraElites);
        if (Adventure.Run.ClauseRules.Active.Rank(Adventure.Run.Clause.FullOccupancy) is > 0 and var occupancy && layout.Kind != LayoutKind.Tavern)
        {
            var added = Adventure.Run.OccupancyRules.Apply(contents, layout, occupancy, seed);
            GD.Print($"[DungeonBuilder] floor {floorIndex}: Full Occupancy {occupancy} adds {added} creatures");
        }
        Contents = contents;

        _floorRoot = new Node3D { Name = $"Floor{floorIndex}" };
        AddChild(_floorRoot);

        PickBuckled(layout);
        _dynamicSerial = 0;
        _spawnedPlanned.Clear();
        GameSeed = gameSeed;
        _grid = BuildGridMap(layout, CurrentTheme);
        _floorRoot.AddChild(_grid);
        WallRampSides(layout, _floorRoot);
        PlaceStairs(layout, _floorRoot, floorIndex);
        PlaceViewerCast(layout, _floorRoot, floorIndex);
        PlaceMerchant(layout, _floorRoot, floorIndex);
        var floorState = Game.Instance != null && Game.Instance.Floors.TryGetValue(floorIndex, out var fs) ? fs : null;
        PlaceEnemies(contents, floorIndex, floorState);
        PlaceProps(layout, contents, _floorRoot, floorIndex, seed);
        PlaceSecretRooms(layout, _floorRoot, floorIndex);
        PlaceFires(layout, _floorRoot, floorIndex);
        PlaceStructures(layout, _floorRoot, seed);
        PlaceRails(layout, _floorRoot);
        if (PartyTrack != null && layout.Rail is { Stops.Count: >= 2 }) // the party's cart and its ride; it dies with the floor root
        {
            var rails = new Rails.RailController();
            rails.Setup(this, layout, PartyTrack, _floorRoot);
            if (rails.StopS.Length >= 2)
            {
                _floorRoot.AddChild(rails);
                if (Net.NetSession.IsNetworked) _floorRoot.AddChild(new Rails.RailNet(rails)); // the carts on the wire (sent on the server, followed on a client)
            }
            else { rails.Cart.QueueFree(); rails.QueueFree(); }
        }
        PlaceNestMouths(layout, _floorRoot, seed);
        PlaceHordes(layout, contents, floorIndex, Game.Instance?.SpentHordes(floorIndex) ?? Array.Empty<string>());
        PlaceAmbushes(layout, floorIndex, seed, floorState);
        PlacePortals(layout, floorIndex, seed, floorState);
        PlaceSafeRoom(layout, floorIndex, floorState);
        PlaceShrine(layout, floorIndex);
        PlaceObjective(layout, contents, _floorRoot, floorIndex, seed);
        PlaceRailEncounters(layout, contents);
        PlaceStopTrap(layout);
        if (layout.Water.Count > 0)
        {
            var tile = CurrentTheme?.MetersPerTile ?? 2f;
            var bedMat = Material(CurrentTheme?.FloorTexture ?? "", (CurrentTheme?.FloorColor ?? new Color(0.32f, 0.30f, 0.28f)).Darkened(0.2f).Lerp(new Color(0.2f, 0.34f, 0.36f), 0.4f), tile);
            var plank = Material("weathered_planks", new Color(0.5f, 0.38f, 0.24f), 1.6f);
            foreach (var water in layout.Water) _floorRoot.AddChild(WaterSurface.Build(layout, water, cell => Surface(cell), CellSize, bedMat, plank));
        }
        if (layout.ChasmCount > 0) // the drops and the bridges' footings, which stand on every role (the look is skipped headless)
        {
            _floorRoot.AddChild(ChasmDressing.Build(layout, cell => Surface(cell), CellSize, Material("weathered_planks", new Color(0.5f, 0.38f, 0.24f), 1.6f)));
            if (!Net.NetSession.IsClient) _floorRoot.AddChild(CrevasseWatch.Build(this, layout)); // falls are the server's (or single player's) to judge
            if (layout.Rail?.Island != null) DressCaveIns(_floorRoot);
        }
        PlaceLightsAndDecor(layout, _floorRoot, tier, seed);
        if (layout.Kind == LayoutKind.Tavern) { DressTavern(layout, _floorRoot); PlaceTavernMerchant(layout, _floorRoot); }
        var tremor = new Tremor { Name = "Tremor" };
        tremor.SetStone(Material(CurrentTheme?.WallTexture ?? "", CurrentTheme?.WallColor ?? new Color(0.45f, 0.42f, 0.40f), CurrentTheme?.MetersPerTile ?? 2f));
        _floorRoot.AddChild(tremor);

        GD.Print($"[DungeonBuilder] floor {floorIndex} ({tier?.DisplayName ?? "default"}{(CurrentTheme != null ? "/" + CurrentTheme.Id : "")}{(TierRules.IsBossFloor(floorIndex) ? ", boss" : "")}, {LayoutKinds.Id(layout.Kind)}) seed={seed} rooms={layout.Rooms.Count} fires={layout.Fires.Count} enemies={contents.EnemyCount} elites=[{string.Join("; ", _floorRoot.GetChildren().OfType<Enemy>().Where(e => e.IsElite && e.SpawnIndex >= 0).Select(e => e.DisplayName))}] plan={contents.Plan?.Source ?? "legacy"} groups={contents.Collectives.Count} vaults={layout.Vaults.Count} traps={layout.TrapSpawns.Count} ramps={layout.Ramps.Count} ledges={layout.Ledges.Count} cellars={layout.Cellars.Count} secrets={layout.Secrets.Count} structures=[{string.Join(",", layout.Structures.Select(s => s.Kind))}] water=[{string.Join(",", layout.Water.Select(w => w.Kind))}] nests={layout.Nests.Count} objective={FloorObjectives.Id(layout.Objective?.Kind ?? FloorObjectiveKind.None)} rails={layout.Rail?.Stops.Count ?? 0} hordes={contents.Hordes.Count} ambushes={AmbushSpawner.Instance?.Points.Count ?? 0} hash={layout.ContentHash():X16}");
        foreach (var line in layout.GenLog) GD.Print($"[gen] {line}"); // what the generator changed that a plan cannot see
        return layout;
    }

    /// <summary>The jail's key door (Jailbreak floors), or null: a creature that carries the jail key paths through it, nobody else.</summary>
    public GridPos? JailDoorCell { get; private set; }

    public void Clear()
    {
        JailDoorCell = null;
        CaveInFaces = 0;
        PartyTrack = EnemyTrack = null;
        _closedDoors.Clear();
        _openSecrets.Clear();
        _propCells.Clear();
        _enemyOnlyCells.Clear();
        _danger.Clear();
        _hazards.Clear();
        _floorElapsed.Reset();
        FloorSeconds = 0;
        FloorStampNow = Net.NetSession.Instance?.Now ?? 0;
        FloorTick = 0;
        _grid = null;
        if (_floorRoot == null) return;
        _floorRoot.QueueFree();
        _floorRoot = null;
        Layout = null;
        DealtObjective = FloorObjectiveKind.None;
    }

    /// <summary>Characters from the 3dObject viewer: the fighter by floor 1's stairs and an orc to try fighting.</summary>
    public const string FoehammerModel = "res://assets/models/viewer/foehammer.glb";
    public const string ViewerOrcId = "enemy.viewer_orc";
    /// <summary>
    /// The showpiece orc's spawn index, far above any layout enemy's: a fixed index makes it a static enemy, so the
    /// server and every client build the same orc under the same net id (no second copy from the server's dynamic
    /// list), and its death is saved with the floor instead of coming back on every server restart.
    /// </summary>
    public const int ViewerOrcSpawnIndex = 90000;
    /// <summary>Spawn indices of the mine drifts' ambushers (fortune): CacheAmbusherBase + cache index.</summary>
    public const int CacheAmbusherBase = 91000;

    /// <summary>
    /// A fighter who can be asked to join, standing a few steps from the entrance of their floor: Foehammer on floor 1
    /// and the campaign's three (the bible's cast), each on the first floor of their tier. Each needs their viewer
    /// export in assets/models/viewer; a missing file just leaves that floor without them.
    /// </summary>
    private sealed record ViewerFighter(string Id, string Name, string Model, int Floor, string? Weapon, string Hello, string Yes, string No);
    private static readonly ViewerFighter[] ViewerFighters =
    {
        new("viewer_foehammer", "Foehammer", FoehammerModel, 1, null,
            "Ha! That orc came up my mine stair and through my gate, and I mean to finish him at the bottom of these mines, however many times it takes. Take me down with you. Want to see how I swing first? Pick a move.",
            "Ha! Good. My hammer's wanted that orc since he came through my gate. Down we go, and keep clear of my swing; it doesn't know you yet.",
            "Not yet! Show me you can hold your own down here first, then ask again. I'm not chasing that orc with folk I'd have to carry."),
        new("fighter_tamsin", "Tamsin Rook", "res://assets/models/viewer/tamsin_rook.glb", 6, "axe_1handed",
            "Mind the wet. My partner Jory went under in this muck with our tools, and he hasn't come up. Help me find him and I'll fight for a share. You lot look like you could carry.",
            "Ha! Done. Keep an eye out for Jory as we go, and I'll keep the vermin off you. Even shares of whatever else we find.",
            "Not yet. I'm not leaving this water till I've had one more look for him. Ask me again when I'm done."),
        new("fighter_oskar", "Oskar Vell", "res://assets/models/viewer/oskar_vell.glb", 11, "axe_2handed",
            "Oskar Vell, Old Ulf's journeyman. The old man thinks we cast tools. I've seen the drawings: it's all for the orc, and the orc swore to kill Ulf if I talked. I want it broken.",
            "Good. I'll go in front. Don't thank me, and don't ask about the old man.",
            "Not yet. The old man's fire wants banking, or he'll pour alone and burn himself. Ask me again in a bit."),
        new("fighter_ione", "Sister Ione", "res://assets/models/viewer/sister_ione.glb", 16, "staff",
            "Sister Ione. I kept the Verger's candles for six years and never saw what he was. He took the church's silver ewer down to wake the god with. Help me take it back from him. Please.",
            "Thank you. Let me carry the lantern; I can do that much. Stay close to the light. I am not brave, but I am not alone now.",
            "Forgive me. My hands won't stop shaking. Give me a moment, and ask me again."),
    };

    /// <summary>
    /// The campaign's merchant, on the safe room's cell farthest from the door and facing it. Every machine builds him
    /// (the floor build is shared); none on a floor without a safe room or in a campaign without a merchant.
    /// </summary>
    /// <param name="at">The hidden stall's cell (fortune): the merchant stands there instead of the safe room.</param>
    /// <param name="hidden">The stall that is not here: "I was never here", its own wares after the regular stock, and no safe room needed. A campaign without a merchant cast still gets one ("The Merchant", the generic body).</param>
    private void PlaceMerchant(FloorLayout layout, Node3D root, int floor, GridPos? at = null, bool hidden = false)
    {
        if (layout.Kind == LayoutKind.Tavern) return; // the tavern has its own: PlaceTavernMerchant
        var campaign = Game.Instance?.Adventure?.Campaign;
        var cast = campaign?.MerchantCast();
        var noRest = !hidden && layout.SafeRoom < 0 && Adventure.Run.ClauseRules.Active.NoSafeRoom && cast != null; // No Rest for the Hired: he waits in the open by the stairs
        if (!hidden && !noRest && (layout.SafeRoom < 0 || cast == null))
        {
            GD.Print($"[DungeonBuilder] floor {floor}: no safe room, no merchant");
            return;
        }
        var lines = campaign?.MerchantOrGeneric().For(floor);
        if (hidden)
        {
            var hiddenLine = new Line(Adventure.Voice.MerchantLineBank.HiddenGreetingFor(floor)); // the deeds' unlocked lines join the stock ones
            lines = new MerchantFloorLines { Floor = floor, Greeting = hiddenLine, Progress = lines?.Progress ?? hiddenLine, Trade = hiddenLine };
        }
        var npc = _npcScene.Instantiate<Npc>();
        npc.Id = hidden ? "merchant_hidden" : "merchant";
        npc.NpcName = cast?.Name ?? "The Merchant";
        npc.IsMerchant = true;
        npc.HiddenStall = hidden;
        npc.MerchantLines = lines;
        npc.Floor = floor;
        npc.ModelPath = BodyPath(cast != null ? Adventure.NpcBodies.ForCast(cast) : "npc_merchant");
        // one node, only the dialogue's opening text: the merchant's talk is the shop dialogue, not a script
        npc.Script = new NpcScript { Start = "trade", Nodes = { new DialogueNode { Id = "trade", Line = lines?.Trade ?? new Line("") } } };
        npc.Name = hidden ? "Npc_merchant_hidden" : "Npc_merchant";
        root.AddChild(npc);
        var cell = at ?? (noRest ? Adventure.Run.NoRestRules.MerchantCell(layout) : SafeRoomRules.MerchantCell(layout));
        npc.GlobalPosition = Surface(cell) + Vector3.Up * 0.1f;
        if (hidden) { if (layout.SecretRooms.FirstOrDefault(r => r.Merchant == cell) is { } room) npc.FaceToward(Surface(room.Doorway)); }
        else if (noRest) npc.FaceToward(Surface(layout.UpStairs));
        else npc.FaceToward(Surface(SafeRoomRules.DoorCell(layout, layout.SafeRoom)));
        GD.Print($"[DungeonBuilder] floor {floor}: {(hidden ? "hidden stall" : noRest ? "merchant in the open by the stairs (No Rest)" : "merchant")} {npc.NpcName} at {cell} (model {(npc.HasModel ? "loaded" : "missing")}, lines {(lines != null ? "yes" : "none")})");
    }

    /// <summary>
    /// Secret rooms (fortune): a plaque in each (the campaign's clue for this floor when it carries one, else a stock epigraph)
    /// and, on the tier's seeded hidden-stall floor, a merchant who was never here in the first room. The merchant cell is
    /// decided here because the generator has no game seed; the layout records it so the shop knows the floor has a stall.
    /// </summary>
    private void PlaceSecretRooms(FloorLayout layout, Node3D root, int floor)
    {
        if (layout.SecretRooms.Count == 0) return;
        var campaign = Game.Instance?.Adventure?.Campaign;
        var stallFloor = floor == Adventure.Fortune.SecretRoomRules.HiddenStallFloor(TierRules.TierIndex(floor), GameSeed);
        for (var i = 0; i < layout.SecretRooms.Count; i++)
        {
            var r = layout.SecretRooms[i];
            var clue = campaign?.Mystery.Clues.FirstOrDefault(c => c.Floor == floor)?.Text;
            var text = !string.IsNullOrWhiteSpace(clue) ? clue! : Adventure.Fortune.Epigraphs.For(GameSeed, floor, r.SecretIndex);
            SpawnPlaque(root, r.Plaque, 100 + r.SecretIndex, text);
            if (stallFloor && i == 0)
            {
                var cell = Adventure.Fortune.SecretRoomRules.MerchantCell(r.Room, r.Doorway, r.Chest, r.Plaque);
                layout.SecretRooms[i] = r = r with { Merchant = cell };
                PlaceMerchant(layout, root, floor, at: cell, hidden: true);
            }
            GD.Print($"[DungeonBuilder] floor {floor}: secret room {r.SecretIndex} at {r.Room.Center} (chest {r.Chest}, plaque {r.Plaque}{(r.Merchant != null ? ", stall " + r.Merchant : "")})");
        }
    }

    /// <summary>
    /// The campaign's merchant in the middle of the tavern, facing the way the party comes in: he greets them within
    /// <see cref="TavernRules.GreetRadius"/> with his briefing (no shop up here). Every machine builds him; a campaign
    /// without a merchant still gets one ("The Merchant", the generic briefing), since the seed money hangs on him.
    /// </summary>
    private void PlaceTavernMerchant(FloorLayout layout, Node3D root)
    {
        if (layout.Rooms.Count == 0) return;
        var campaign = Game.Instance?.Adventure?.Campaign;
        var cast = campaign?.MerchantCast();
        var npc = _npcScene.Instantiate<Npc>();
        npc.Id = "merchant";
        npc.NpcName = cast?.Name ?? "The Merchant";
        npc.Mode = NpcMode.Quest;
        npc.IsMerchant = true;
        npc.GreetRadius = TavernRules.GreetRadius;
        npc.Floor = 0;
        npc.ModelPath = BodyPath(cast != null ? Adventure.NpcBodies.ForCast(cast) : "npc_merchant");
        npc.Script = TavernRules.BriefingFor(campaign); // E on him repeats the briefing
        npc.Name = "Npc_merchant";
        root.AddChild(npc);
        var cell = layout.Rooms[0].Center;
        npc.GlobalPosition = Surface(cell) + Vector3.Up * 0.1f;
        npc.FaceToward(Surface(WalkableNeighbor(layout, layout.UpStairs)));
        GD.Print($"[DungeonBuilder] floor 0: tavern merchant {npc.NpcName} at {cell} (model {(npc.HasModel ? "loaded" : "missing")}, briefing {npc.Script.Nodes.Count} nodes)");
    }

    private void PlaceViewerCast(FloorLayout layout, Node3D root, int floorIndex)
    {
        var arrival = WalkableNeighbor(layout, layout.UpStairs);
        if (arrival == layout.UpStairs) return;
        foreach (var f in ViewerFighters)
        {
            if (f.Floor != floorIndex || !ResourceLoader.Exists(f.Model) || Main.Instance?.Companions.Contains(f.Id) == true) continue;
            if ((StepsFrom(layout, arrival, 7) ?? StepsFrom(layout, arrival, 6) ?? StepsFrom(layout, arrival, 5)) is not { } fCell) continue;
            var npc = SpawnObjectiveNpc(root, f.Id, f.Name, fCell, NpcMode.Fighter, f.Model);
            npc.ShowMoves = f.Floor == 1; // the floor-1 demo cast offers its moves grid; the campaign's fighters are story characters
            var armed = f.Weapon != null && npc.HoldWeapon(f.Weapon, 0.75f);
            npc.Script = new NpcScript
            {
                Start = "hello",
                Nodes =
                {
                    new DialogueNode
                    {
                        Id = "hello",
                        Line = new Line(f.Hello),
                        Choices =
                        {
                            new ChoicePlan { Text = "Will you fight alongside us?", Effect = DialogueEffect.Join, Next = "yes", NextIfRefused = "no" },
                            new ChoicePlan { Text = "Farewell.", Effect = DialogueEffect.Farewell },
                        },
                    },
                    new DialogueNode { Id = "yes", Line = new Line(f.Yes), Choices = { new ChoicePlan { Text = "Welcome aboard.", Effect = DialogueEffect.Farewell } } },
                    new DialogueNode { Id = "no", Line = new Line(f.No), Choices = { new ChoicePlan { Text = "Fair enough.", Effect = DialogueEffect.Farewell } } },
                },
            };
            npc.LookAt(Surface(arrival) + Vector3.Up * 0.1f, Vector3.Up);
            GD.Print($"[DungeonBuilder] floor {floorIndex}: fighter {f.Name} at {fCell} (model {(npc.HasModel ? "loaded" : "missing")}{(armed ? ", holds " + f.Weapon : "")})");
        }
        if (floorIndex == 1 && _enemies.ContainsKey(ViewerOrcId) && (StepsFrom(layout, arrival, 8) ?? StepsFrom(layout, arrival, 7) ?? StepsFrom(layout, arrival, 6)) is { } oCell)
        {
            var orc = SpawnEnemy(ViewerOrcId, Surface(oCell) + Vector3.Up * 0.1f, floorIndex, ViewerOrcSpawnIndex);
            GD.Print($"[DungeonBuilder] floor {floorIndex}: viewer orc at {oCell} ({(orc != null ? "spawned" : "not spawned")})");
        }
    }

    /// <summary>A plain floor cell exactly <paramref name="steps"/> walkable steps from <paramref name="from"/>, outside the safe room and every vault, or null when there is none.</summary>
    private static GridPos? StepsFrom(FloorLayout layout, GridPos from, int steps)
    {
        ReadOnlySpan<GridPos> dirs = stackalloc GridPos[] { new(0, 1), new(1, 0), new(0, -1), new(-1, 0) };
        var seen = new HashSet<GridPos> { from };
        var ring = new List<GridPos> { from };
        for (var d = 0; d < steps && ring.Count > 0; d++)
        {
            var next = new List<GridPos>();
            foreach (var c in ring)
                foreach (var dir in dirs)
                {
                    var n = c + dir;
                    if (!layout.IsWalkable(n) || !layout.CanStep(c, n) || !seen.Add(n)) continue;
                    next.Add(n);
                }
            ring = next;
        }
        foreach (var c in ring)
            if (layout[c] is Cell.Floor && c != layout.UpStairs && c != layout.DownStairs && !layout.IsWater(c) && !layout.IsUnder(c) && !layout.IsReserved(c)
                && !layout.IsInSafeRoom(c) && !layout.IsInVault(c)) return c; // never a body in the safe room or behind a vault door
        return null;
    }

    /// <summary>A plain floor cell beside <paramref name="cell"/> a body may be set down on (never a drop: <see cref="CrevasseRules.SetDownOk"/>), else the cell itself.</summary>
    public static GridPos WalkableNeighbor(FloorLayout layout, GridPos cell)
    {
        ReadOnlySpan<GridPos> dirs = stackalloc GridPos[] { new(0, 1), new(1, 0), new(0, -1), new(-1, 0) };
        foreach (var d in dirs)
        {
            var n = cell + d;
            if (CrevasseRules.SetDownOk(layout, n) && n != layout.UpStairs && n != layout.DownStairs && layout[n] is Cell.Floor && layout.CanStep(cell, n)) return n;
        }
        return cell;
    }

    // ---- structure ---------------------------------------------------------------------------

    /// <summary>The floor's look: the campaign's choice when it names a valid theme of this tier, else the seed's weighted pick.</summary>
    public ThemeDef? ThemeFor(int floor, ulong gameSeed)
    {
        if (floor == 0) return _themes.FirstOrDefault(t => t.Id == "tavern"); // null until the theme exists: the tier's default look
        var tierIndex = TierRules.TierIndex(floor);
        if (DebugTools.Instance?.ForcedTheme is { } forced && _themes.FirstOrDefault(t => t.Id == forced) is { } forcedTheme) return forcedTheme;
        var wanted = Game.Instance?.Adventure?.Campaign?.OutlineFor(floor)?.Theme;
        if (wanted != null && _themes.FirstOrDefault(t => t.Id == wanted && (t.TierIndex == tierIndex || t.TierIndex < 0)) is { } chosen) return chosen;
        var pick = ThemeProfile.Pick(ThemeProfiles(), tierIndex, gameSeed, floor);
        return pick == null ? null : _themes.FirstOrDefault(t => t.Id == pick.Id);
    }

    private GridMap BuildGridMap(FloorLayout layout, ThemeDef? theme)
    {
        _vaultKind = VaultRules.Parse(DebugTools.Instance?.ForcedVault ?? theme?.Vault, theme?.TierIndex ?? 0);
        var key = (theme?.Id ?? "default") + ":" + _vaultKind;
        if (!_libraries.TryGetValue(key, out var lib))
        {
            lib = BuildLibrary(theme);
            _libraries[key] = lib;
        }
        var grid = new GridMap
        {
            Name = "Structure", MeshLibrary = lib, CellSize = new Vector3(CellSize, CellSize, CellSize), CollisionLayer = 1, CollisionMask = 0,
        };
        for (var y = 0; y < layout.Height; y++)
            for (var x = 0; x < layout.Width; x++)
            {
                var p = new GridPos(x, y);
                var level = layout.LevelOf(p);
                var under = layout.IsUnder(p);
                var ceilingLayer = layout.CeilingLayer(p); // two above the floor in a ledge's tall room, else one
                switch (layout[p])
                {
                    case Cell.Floor or Cell.Door:
                        // the down-stairs cell is a well the stairs prop floors itself; a bridge cell stands on its deck or plank (ChasmDressing)
                        var bridge = layout.IsBridge(p);
                        if (!layout.IsWater(p) && p != layout.DownStairs && !bridge) grid.SetCellItem(new Vector3I(x, level, y), _buckled.TryGetValue(p, out var variant) ? ItemBuckledBase + variant : ItemFloor);
                        // a low cell beside a taller one (an upper room, a ledge's tall room) gets a wall cube above it: its
                        // ceiling doubles as the taller space's side, a lintel over the doorway rather than a view over the vault
                        var besideUpper = level == 0 && Neighbours4(p).Any(n => layout[n] is Cell.Floor or Cell.Door && layout.CeilingLayer(n) > ceilingLayer);
                        if (besideUpper) grid.SetCellItem(new Vector3I(x, level + 1, y), ItemWall);
                        else grid.SetCellItem(new Vector3I(x, ceilingLayer, y), CeilingFor(layout, p, level));
                        // an upper floor stands on a solid plinth unless a cellar or tunnel runs beneath it, or a bridge's drop
                        // (kept under a bridge beside lower ground, so nobody walks in under its deck: FloorLayout.IsShutUnder)
                        if (level == 1 && !under && p != layout.DownStairs && (!bridge || layout.IsShutUnder(p))) grid.SetCellItem(new Vector3I(x, 0, y), ItemWall);
                        break;
                    case Cell.Pit or Cell.Chasm: // a crevasse is open below (ChasmDressing draws its drop), roofed like a pit
                        grid.SetCellItem(new Vector3I(x, ceilingLayer, y), CeilingFor(layout, p, level));
                        break;
                    case Cell.Ramp:
                        var ramp = layout.Ramps[p];
                        var dirIndex = Array.IndexOf(RampDirs, ramp.Dir);
                        grid.SetCellItem(new Vector3I(x, level, y), ItemRampBase + dirIndex * 2 + (ramp.LowHeight % 4 == 2 ? 1 : 0));
                        // the ceiling climbs with the ramp, 4 m over it, from the lower level's vault to the upper's: a flat
                        // ceiling one layer up would leave the void above the lower corridor's ceiling open to view from the slope.
                        // A ledge's ramp stands inside its tall room and shares the room's high vault instead.
                        if (layout.IsTall(p)) grid.SetCellItem(new Vector3I(x, level + 2, y), CeilingFor(layout, p, level));
                        else grid.SetCellItem(new Vector3I(x, level + 1, y), ItemRampVaultBase + dirIndex * 2 + (ramp.LowHeight % 4 == 2 ? 1 : 0));
                        break;
                    case Cell.Wall when layout.IsChamfer(p, out var open):
                        // a corner cut at 45°: the solid half faces away from the floors, the open half gets its own floor
                        grid.SetCellItem(new Vector3I(x, 0, y), ItemChamferBase + ChamferIndex(open));
                        if (layout.IsTall(p)) grid.SetCellItem(new Vector3I(x, 1, y), ItemChamferBase + ChamferIndex(open)); // the cut corner rises with the tall room
                        grid.SetCellItem(new Vector3I(x, ceilingLayer, y), CeilingFor(layout, p, 0));
                        break;
                    case Cell.Wall or Cell.Secret:
                        if (!under) grid.SetCellItem(new Vector3I(x, 0, y), ItemWall);
                        grid.SetCellItem(new Vector3I(x, 1, y), ItemWall);
                        break;
                }
                if (under)
                {
                    grid.SetCellItem(new Vector3I(x, 0, y), ItemFloor);
                    // a tunnel is roofed by a full cube (nothing can walk on it); a cellar under an upper room is roofed by that room's floor
                    if (layout[p] is not (Cell.Floor or Cell.Door or Cell.Pit)) grid.SetCellItem(new Vector3I(x, 1, y), ItemWall);
                    else if (level != 1) grid.SetCellItem(new Vector3I(x, ceilingLayer, y), CeilingFor(layout, p, 0));
                }
            }
        // enclose the under layer: cells beside a cellar/tunnel that are open at ground level get a low wall cube
        for (var y = 0; y < layout.Height; y++)
            for (var x = 0; x < layout.Width; x++)
            {
                var p = new GridPos(x, y);
                if (layout.IsUnder(p)) continue;
                if (layout[p] is Cell.Wall or Cell.Secret) continue;
                if (layout[p] is Cell.Floor or Cell.Door && layout.LevelOf(p) == 0) continue;
                if (layout[p] == Cell.Ramp && layout.Ramps[p].LowHeight < 4) continue;
                var touches = false;
                for (var oy = -1; oy <= 1 && !touches; oy++)
                    for (var ox = -1; ox <= 1; ox++)
                        if ((ox != 0 || oy != 0) && layout.IsUnder(new GridPos(x + ox, y + oy))) { touches = true; break; }
                if (!touches) continue;
                if (grid.GetCellItem(new Vector3I(x, 0, y)) == GridMap.InvalidCellItem) grid.SetCellItem(new Vector3I(x, 0, y), ItemWall);
                // full height on empty cells, so the cube's top is never a step from anything walkable
                if (layout[p] == Cell.Void && grid.GetCellItem(new Vector3I(x, 1, y)) == GridMap.InvalidCellItem) grid.SetCellItem(new Vector3I(x, 1, y), ItemWall);
            }
        return grid;
    }

    private static int ChamferIndex(GridPos open) => (open.X > 0 ? 0 : 1) + (open.Y > 0 ? 0 : 2);

    /// <summary>The yaw that lays a box's X axis along <paramref name="along"/> (RotateY sends +X to (cos t, 0, -sin t)).</summary>
    public static float Yaw(Vector3 along) => Mathf.Atan2(-along.Z, along.X);

    /// <summary>Which floor slabs are buckled (<see cref="BuckleRules.Pick"/>): never a rail lane cell, whose roll is kept in <see cref="_sparedRailBuckles"/>.</summary>
    private void PickBuckled(FloorLayout layout)
    {
        var (buckled, spared) = BuckleRules.Pick(layout);
        _buckled.Clear();
        foreach (var (p, variant) in buckled) _buckled[p] = variant;
        _sparedRailBuckles = spared;
    }

    /// <summary>Height of the water in a pond or stream cell (the floor top, less the drop).</summary>
    public float WaterLevel(GridPos cell) => Surface(cell).Y - WaterSurface.SurfaceDrop;

    /// <summary>Is this position (a body's feet) down in a pond or stream, rather than on a bridge or bank above it?</summary>
    public bool IsInWater(Vector3 world)
    {
        if (Layout == null) return false;
        var cell = WorldToCell(world);
        return Layout.IsWater(cell) && world.Y < WaterLevel(cell) + 0.12f;
    }

    /// <summary>
    /// The ceiling piece over a cell: the flat slab where the theme wants none, else a barrel vault along a corridor's
    /// run and a groin bay over rooms, corners and junctions. A side is open when the next cell is floor at the same
    /// level (ramps always count, so the vault runs on up a climb).
    /// </summary>
    private int CeilingFor(FloorLayout layout, GridPos p, int level, bool asOpen = false)
    {
        if (_vaultKind == ArchKind.Flat) return ItemCeiling;
        bool Open(GridPos n)
        {
            if (!layout.InBounds(n.X, n.Y)) return false;
            var c = layout[n];
            if (c == Cell.Ramp || layout[p] == Cell.Ramp) return c is Cell.Floor or Cell.Door or Cell.Pit or Cell.Ramp;
            if (c == Cell.Secret && _openSecrets.Contains(n)) return true;
            if (c is not (Cell.Floor or Cell.Door or Cell.Pit)) return false;
            return asOpen || layout.CeilingLayer(n) == layout.CeilingLayer(p); // the vault runs on where the next ceiling is at the same height
        }
        var piece = VaultRules.PieceFor(Open(new GridPos(p.X - 1, p.Y)), Open(new GridPos(p.X + 1, p.Y)), Open(new GridPos(p.X, p.Y - 1)), Open(new GridPos(p.X, p.Y + 1)));
        return ItemVaultBase + (int)piece;
    }

    private ArchKind _vaultKind = ArchKind.Semicircular;

    /// <summary>How far above the wall tops the ceiling sits at a cell's centre: a vault's apex, or just under a flat slab.</summary>
    public float CeilingRise => _vaultKind == ArchKind.Flat ? -0.2f : VaultRules.Rise(_vaultKind, CellSize / 2f);
    /// <summary>Height of the ceiling above a cell's floor surface, at the cell's centre.</summary>
    public float CeilingAbove => LevelHeight + CeilingRise;
    /// <summary>The same for a particular cell: a ledge's tall room has its vault a whole level higher.</summary>
    public float CeilingAboveAt(GridPos cell) => CeilingAbove + (Layout != null && Layout.IsTall(cell) ? LevelHeight : 0f);

    private static IEnumerable<GridPos> Neighbours4(GridPos p)
    {
        yield return new GridPos(p.X + 1, p.Y);
        yield return new GridPos(p.X - 1, p.Y);
        yield return new GridPos(p.X, p.Y + 1);
        yield return new GridPos(p.X, p.Y - 1);
    }

    /// <summary>PBR material from a Poly Haven texture folder, triplanar so it tiles across box geometry; falls back to a flat color.</summary>
    public static StandardMaterial3D Material(string textureName, Color tint, float metersPerTile = 2f)
    {
        var mat = new StandardMaterial3D { AlbedoColor = tint, Roughness = 0.9f };
        if (textureName == "") return mat;
        Texture2D? Load(string suffix)
        {
            var path = $"res://assets/textures/{textureName}/{textureName}_{suffix}_1k.jpg";
            return ResourceLoader.Exists(path) ? GD.Load<Texture2D>(path) : null;
        }
        var diff = Load("diff");
        if (diff == null) { GD.PushWarning($"[DungeonBuilder] texture {textureName} not imported; using flat color"); return mat; }
        mat.AlbedoTexture = diff;
        mat.AlbedoColor = Colors.White.Lerp(tint, 0.35f);
        if (Load("nor") is { } nor) { mat.NormalEnabled = true; mat.NormalTexture = nor; mat.NormalScale = 1.0f; }
        if (Load("rough") is { } rough) { mat.RoughnessTexture = rough; mat.Roughness = 1f; }
        mat.Uv1Triplanar = true;
        mat.Uv1Scale = Vector3.One / metersPerTile;
        mat.TextureFilter = BaseMaterial3D.TextureFilterEnum.LinearWithMipmapsAnisotropic;
        return mat;
    }

    public const string LavaEmission = "res://assets/textures/lava004/lava004_emit_1k.jpg";

    /// <summary>
    /// Molten slag, glowing coals and cinders: ambientCG's Lava004 (<see cref="Material"/>), glowing in <paramref name="emission"/> at
    /// <paramref name="energy"/> through its own emission map (the glowing cracks); without the map it glows flat, as before the textures came.
    /// </summary>
    public static StandardMaterial3D Lava(Color tint, Color emission, float energy, float metersPerTile = 1f)
    {
        var mat = Material("lava004", tint, metersPerTile);
        mat.EmissionEnabled = true;
        mat.Emission = emission; // times the map: a white emission burns the map out to white at the coals' strength
        mat.EmissionEnergyMultiplier = energy;
        if (ResourceLoader.Exists(LavaEmission)) mat.EmissionTexture = GD.Load<Texture2D>(LavaEmission);
        return mat;
    }

    private static MeshLibrary BuildLibrary(ThemeDef? tier)
    {
        var lib = new MeshLibrary();
        var slabOffset = new Vector3(0, -CellSize / 2f + 0.1f, 0);
        var tile = tier?.MetersPerTile ?? 2f;
        var floorMat = Material(tier?.FloorTexture ?? "", tier?.FloorColor ?? new Color(0.32f, 0.30f, 0.28f), tile);
        var wallMat = Material(tier?.WallTexture ?? "", tier?.WallColor ?? new Color(0.45f, 0.42f, 0.40f), tile);
        var ceilMat = Material(tier?.CeilingTexture ?? "", tier?.CeilingColor ?? new Color(0.18f, 0.17f, 0.17f), tile);
        AddBoxItem(lib, ItemFloor, "Floor", new Vector3(CellSize, 0.2f, CellSize), slabOffset, floorMat);
        AddBoxItem(lib, ItemWall, "Wall", new Vector3(CellSize, CellSize, CellSize), Vector3.Zero, wallMat);
        AddBoxItem(lib, ItemCeiling, "Ceiling", new Vector3(CellSize, 0.2f, CellSize), slabOffset, ceilMat);
        AddVaultItems(lib, VaultRules.Parse(DebugTools.Instance?.ForcedVault ?? tier?.Vault, tier?.TierIndex ?? 0), ceilMat);
        AddRampVaultItems(lib, VaultRules.Parse(DebugTools.Instance?.ForcedVault ?? tier?.Vault, tier?.TierIndex ?? 0), ceilMat);

        // ramps: a slab rising 2 m over one cell, in four directions, for the lower and upper half of a climb
        var rampMat = Material(tier?.FloorTexture ?? "", (tier?.FloorColor ?? new Color(0.32f, 0.30f, 0.28f)).Lerp(new Color(0.9f, 0.7f, 0.4f), 0.5f), tile); // warmer tint marks a ramp
        var angle = Mathf.Atan2(2f, CellSize);
        var length = Mathf.Sqrt(CellSize * CellSize + 4f);
        for (var d = 0; d < RampDirs.Length; d++)
            for (var half = 0; half < 2; half++)
            {
                var dir = RampDirs[d];
                var alongX = dir.X != 0;
                var size = alongX ? new Vector3(length, 0.2f, CellSize) : new Vector3(CellSize, 0.2f, length);
                // rotate so the +dir end is higher
                var basis = alongX ? new Basis(Vector3.Back, dir.X > 0 ? angle : -angle) : new Basis(Vector3.Right, dir.Y > 0 ? -angle : angle);
                var lowHeight = half * 2f;
                var offset = new Vector3(0, lowHeight + 1f - CellSize / 2f + 0.1f, 0);
                var id = ItemRampBase + d * 2 + half;
                var xf = new Transform3D(basis, offset);
                // the slope plus a floor slab underneath: the space below a ramp must never be a hole (tunnels can run beside it)
                var slope = new BoxMesh { Size = size };
                var slab = new BoxMesh { Size = new Vector3(CellSize, 0.2f, CellSize) };
                var slabXf = new Transform3D(Basis.Identity, slabOffset);
                var st = new SurfaceTool();
                st.Begin(Mesh.PrimitiveType.Triangles);
                st.AppendFrom(slope, 0, xf);
                st.AppendFrom(slab, 0, slabXf);
                var mesh = st.Commit();
                mesh.SurfaceSetMaterial(0, rampMat);
                lib.CreateItem(id);
                lib.SetItemName(id, $"Ramp{dir}{half}");
                lib.SetItemMesh(id, mesh);
                lib.SetItemMeshTransform(id, Transform3D.Identity);
                lib.SetItemShapes(id, new Godot.Collections.Array { new BoxShape3D { Size = size }, xf, new BoxShape3D { Size = slab.Size }, slabXf });
            }

        // 45° wall pieces: a triangular prism filling the half of the cell away from the open diagonal, over a full floor slab
        var hc = CellSize / 2f;
        for (var i = 0; i < 4; i++)
        {
            var dx = i % 2 == 0 ? 1 : -1;
            var dy = i < 2 ? 1 : -1;
            var corner = new Vector3(-dx * hc, 0, -dy * hc);
            var alongX = new Vector3(dx * hc, 0, -dy * hc);
            var alongZ = new Vector3(-dx * hc, 0, dy * hc);
            var st = new SurfaceTool();
            st.Begin(Mesh.PrimitiveType.Triangles);
            var lo = -hc;
            var hi = hc;
            void Tri(Vector3 a, Vector3 b, Vector3 c)
            {
                var n = (b - a).Cross(c - a).Normalized();
                var centre = (a + b + c) / 3f;
                var outward = centre - new Vector3(corner.X * 0.5f, 0, corner.Z * 0.5f); // the prism's centroid sits a quarter cell in from the corner
                // Godot's front faces wind clockwise seen from outside, so the right-hand normal of a front face points inward
                if (n.Dot(outward) > 0) { (b, c) = (c, b); n = -n; }
                n = -n;
                st.SetNormal(n); st.AddVertex(a); st.SetNormal(n); st.AddVertex(b); st.SetNormal(n); st.AddVertex(c);
            }
            Vector3 At(Vector3 p, float y) => new(p.X, y, p.Z);
            // top and bottom
            Tri(At(corner, hi), At(alongX, hi), At(alongZ, hi));
            Tri(At(corner, lo), At(alongX, lo), At(alongZ, lo));
            // the cut face
            Tri(At(alongX, lo), At(alongZ, lo), At(alongZ, hi));
            Tri(At(alongX, lo), At(alongZ, hi), At(alongX, hi));
            // the two sides along the cell boundary
            Tri(At(corner, lo), At(alongX, lo), At(alongX, hi));
            Tri(At(corner, lo), At(alongX, hi), At(corner, hi));
            Tri(At(corner, lo), At(alongZ, lo), At(alongZ, hi));
            Tri(At(corner, lo), At(alongZ, hi), At(corner, hi));
            var prism = st.Commit();
            prism.SurfaceSetMaterial(0, wallMat);
            var slabTool = new SurfaceTool();
            slabTool.Begin(Mesh.PrimitiveType.Triangles);
            slabTool.AppendFrom(new BoxMesh { Size = new Vector3(CellSize, 0.2f, CellSize) }, 0, new Transform3D(Basis.Identity, slabOffset));
            var mesh = slabTool.Commit(prism);
            mesh.SurfaceSetMaterial(1, floorMat);
            var id = ItemChamferBase + i;
            lib.CreateItem(id);
            lib.SetItemName(id, $"Chamfer{dx},{dy}");
            lib.SetItemMesh(id, mesh);
            lib.SetItemMeshTransform(id, Transform3D.Identity);
            var points = new[] { At(corner, lo), At(alongX, lo), At(alongZ, lo), At(corner, hi), At(alongX, hi), At(alongZ, hi) };
            lib.SetItemShapes(id, new Godot.Collections.Array { new ConvexPolygonShape3D { Points = points }, Transform3D.Identity, new BoxShape3D { Size = new Vector3(CellSize, 0.2f, CellSize) }, new Transform3D(Basis.Identity, slabOffset) });
        }

        // buckled floors: the slab's top heaved into a ridge or a dome that settles back to floor level at the cell's
        // edge, so it is a bump underfoot and never a step (a step taller than a hand blocks a capsule)
        for (var v = 0; v < BuckleRules.Variants; v++)
        {
            var id = ItemBuckledBase + v;
            var st = new SurfaceTool();
            st.Begin(Mesh.PrimitiveType.Triangles);
            const int n = 6;
            var half = CellSize / 2f;
            var top = slabOffset.Y + 0.1f; // the plain slab's top
            float Bump(float u, float w) // u, w in -1..1 across the cell
            {
                var edge = Mathf.Clamp(1f - Math.Max(Math.Abs(u), Math.Abs(w)), 0f, 1f);
                edge = edge * edge * (3f - 2f * edge);
                var shape = v switch
                {
                    0 => 1f - Math.Abs(w),                                   // ridge along X
                    1 => 1f - Math.Abs(u),                                   // ridge along Z
                    2 => 1f - Mathf.Clamp(MathF.Sqrt(u * u + w * w), 0f, 1f), // dome
                    _ => 1f - Math.Abs(u + w) / 1.4f,                        // diagonal ridge
                };
                return top + Mathf.Clamp(shape, 0f, 1f) * edge * (0.3f + v * 0.03f);
            }
            for (var i = 0; i < n; i++)
                for (var j = 0; j < n; j++)
                {
                    float u0 = -1f + 2f * i / n, u1 = -1f + 2f * (i + 1) / n, w0 = -1f + 2f * j / n, w1 = -1f + 2f * (j + 1) / n;
                    var a = new Vector3(u0 * half, Bump(u0, w0), w0 * half);
                    var b = new Vector3(u1 * half, Bump(u1, w0), w0 * half);
                    var c = new Vector3(u1 * half, Bump(u1, w1), w1 * half);
                    var d = new Vector3(u0 * half, Bump(u0, w1), w1 * half);
                    st.AddVertex(a); st.AddVertex(b); st.AddVertex(c); // clockwise from above: front faces
                    st.AddVertex(a); st.AddVertex(c); st.AddVertex(d);
                }
            st.GenerateNormals();
            var bump = st.Commit();
            var slabTool = new SurfaceTool();
            slabTool.Begin(Mesh.PrimitiveType.Triangles);
            slabTool.AppendFrom(new BoxMesh { Size = new Vector3(CellSize, 0.2f, CellSize) }, 0, new Transform3D(Basis.Identity, slabOffset));
            var mesh = slabTool.Commit(bump);
            mesh.SurfaceSetMaterial(0, floorMat);
            mesh.SurfaceSetMaterial(1, floorMat);
            lib.CreateItem(id);
            lib.SetItemName(id, $"Buckled{v}");
            lib.SetItemMesh(id, mesh);
            lib.SetItemMeshTransform(id, Transform3D.Identity);
            lib.SetItemShapes(id, new Godot.Collections.Array { bump.CreateTrimeshShape(), Transform3D.Identity, new BoxShape3D { Size = new Vector3(CellSize, 0.2f, CellSize) }, new Transform3D(Basis.Identity, slabOffset) });
        }

        return lib;
    }

    /// <summary>
    /// Vaulted ceiling pieces: the vault springs from the top of the walls (the bottom of the ceiling layer) and rises
    /// into the layer, where the taller wall cubes beside a corridor close its sides. A barrel keeps one profile along
    /// its run; a groin bay is two barrels crossing, the ceiling following whichever is higher, so each of its four
    /// edges is an arch that meets the next bay's (or a wall cube) without a seam. Faces wind clockwise seen from below.
    /// </summary>
    private static void AddVaultItems(MeshLibrary lib, ArchKind kind, Material material)
    {
        const int n = 12;
        var half = CellSize / 2f;
        var spring = -CellSize / 2f;
        foreach (var (piece, broken) in new[] { VaultPiece.BarrelX, VaultPiece.BarrelZ, VaultPiece.Groin }.SelectMany(p => new[] { (p, false), (p, true) }))
        {
            var id = (broken ? ItemVaultBrokenBase : ItemVaultBase) + (int)piece;
            const float holeRadius = 1.25f; // a broken piece has its crown missing: a ruin's collapse hangs its throat over the gap
            float Height(float u, float w) => kind == ArchKind.Flat ? 0.1f : piece switch
            {
                VaultPiece.BarrelX => VaultRules.Height(kind, w, half),
                VaultPiece.BarrelZ => VaultRules.Height(kind, u, half),
                _ => VaultRules.GroinHeight(kind, u, w, half),
            };
            var st = new SurfaceTool();
            st.Begin(Mesh.PrimitiveType.Triangles);
            for (var i = 0; i < n; i++)
                for (var j = 0; j < n; j++)
                {
                    float u0 = -1f + 2f * i / n, u1 = -1f + 2f * (i + 1) / n, w0 = -1f + 2f * j / n, w1 = -1f + 2f * (j + 1) / n;
                    // each web of a groin is its own smoothing group so the crossing shows a crisp edge
                    var uc = (u0 + u1) / 2f; var wc = (w0 + w1) / 2f;
                    if (broken && (uc * uc + wc * wc) * half * half < holeRadius * holeRadius) continue;
                    st.SetSmoothGroup(piece == VaultPiece.Groin && VaultRules.Height(kind, uc, half) < VaultRules.Height(kind, wc, half) ? 2u : 1u);
                    var a = new Vector3(u0 * half, spring + Height(u0, w0), w0 * half);
                    var b = new Vector3(u1 * half, spring + Height(u1, w0), w0 * half);
                    var c = new Vector3(u1 * half, spring + Height(u1, w1), w1 * half);
                    var d = new Vector3(u0 * half, spring + Height(u0, w1), w1 * half);
                    st.AddVertex(a); st.AddVertex(c); st.AddVertex(b); // clockwise from below: front faces
                    st.AddVertex(a); st.AddVertex(d); st.AddVertex(c);
                }
            st.GenerateNormals();
            var mesh = st.Commit();
            mesh.SurfaceSetMaterial(0, material);
            lib.CreateItem(id);
            lib.SetItemName(id, broken ? $"Vault{piece}Broken" : $"Vault{piece}");
            lib.SetItemMesh(id, mesh);
            lib.SetItemMeshTransform(id, Transform3D.Identity);
            lib.SetItemShapes(id, new Godot.Collections.Array { mesh.CreateTrimeshShape(), Transform3D.Identity });
        }
    }

    /// <summary>
    /// The ceiling over a ramp cell: the theme's barrel vault (a flat slab for a flat theme) run along the ramp and
    /// sheared upward 2 m across the cell, so the lower half springs from the lower level's ceiling height and the
    /// upper half ends at the upper level's. Both halves sit in the layer above the ramp.
    /// </summary>
    private static void AddRampVaultItems(MeshLibrary lib, ArchKind kind, Material material)
    {
        const int n = 12;
        var half = CellSize / 2f;
        var spring = -CellSize / 2f;
        for (var d = 0; d < RampDirs.Length; d++)
            for (var part = 0; part < 2; part++)
            {
                var dir = RampDirs[d];
                var alongX = dir.X != 0;
                var rising = alongX ? dir.X > 0 : dir.Y > 0;
                float Height(float u, float w) => (kind == ArchKind.Flat ? 0.1f : VaultRules.Height(kind, alongX ? w : u, half)) + VaultRules.RampRise(alongX ? u : w, part, rising);
                var st = new SurfaceTool();
                st.Begin(Mesh.PrimitiveType.Triangles);
                for (var i = 0; i < n; i++)
                    for (var j = 0; j < n; j++)
                    {
                        float u0 = -1f + 2f * i / n, u1 = -1f + 2f * (i + 1) / n, w0 = -1f + 2f * j / n, w1 = -1f + 2f * (j + 1) / n;
                        var a = new Vector3(u0 * half, spring + Height(u0, w0), w0 * half);
                        var b = new Vector3(u1 * half, spring + Height(u1, w0), w0 * half);
                        var c = new Vector3(u1 * half, spring + Height(u1, w1), w1 * half);
                        var dd = new Vector3(u0 * half, spring + Height(u0, w1), w1 * half);
                        st.AddVertex(a); st.AddVertex(c); st.AddVertex(b); // clockwise from below: front faces
                        st.AddVertex(a); st.AddVertex(dd); st.AddVertex(c);
                    }
                st.GenerateNormals();
                var mesh = st.Commit();
                mesh.SurfaceSetMaterial(0, material);
                var id = ItemRampVaultBase + d * 2 + part;
                lib.CreateItem(id);
                lib.SetItemName(id, $"RampVault{dir}{part}");
                lib.SetItemMesh(id, mesh);
                lib.SetItemMeshTransform(id, Transform3D.Identity);
                lib.SetItemShapes(id, new Godot.Collections.Array { mesh.CreateTrimeshShape(), Transform3D.Identity });
            }
    }

    private static void AddBoxItem(MeshLibrary lib, int id, string name, Vector3 size, Vector3 offset, Material material)
    {
        var mesh = new BoxMesh { Size = size, Material = material };
        var xf = new Transform3D(Basis.Identity, offset);
        lib.CreateItem(id);
        lib.SetItemName(id, name);
        lib.SetItemMesh(id, mesh);
        lib.SetItemMeshTransform(id, xf);
        lib.SetItemShapes(id, new Godot.Collections.Array { new BoxShape3D { Size = size }, xf });
    }

    // ---- contents ----------------------------------------------------------------------------

    private void PlaceStairs(FloorLayout layout, Node3D root, int floor)
    {
        if (floor > 0) // the tavern has no way up: the party just stands beside its corner
        {
            var up = _stairsScene.Instantiate<Stairs>();
            up.Direction = -1;
            up.Name = "UpStairs";
            root.AddChild(up);
            up.GlobalTransform = StairsTransform(layout, layout.UpStairs);
        }

        var down = _stairsScene.Instantiate<Stairs>();
        down.Direction = 1;
        down.Name = "DownStairs";
        var objective = layout.Objective?.Kind ?? FloorObjectiveKind.None;
        down.Locked = TierRules.IsBossFloor(floor) || FloorObjectives.LocksStairs(objective);
        if (FloorObjectives.LocksStairs(objective)) down.LockReason = Adventure.Objectives.ObjectiveText.LockReason(objective, Game.Instance?.Adventure?.Campaign?.Antagonist?.Name);
        root.AddChild(down);
        down.GlobalTransform = StairsTransform(layout, layout.DownStairs);
        // the flights are walled: nothing paths through them
        _propCells.Add(layout.UpStairs);
        _propCells.Add(layout.DownStairs);
    }

    /// <summary>The floor objective's controller and its props, once every other prop stands (it may lean on the portals and hordes).</summary>
    private void PlaceObjective(FloorLayout layout, FloorContents contents, Node3D root, int floor, int seed)
    {
        if (layout.Objective is not { } objective || contents.Objective is not { } oc) return;
        Adventure.Objectives.ObjectiveController? controller = objective.Kind switch
        {
            FloorObjectiveKind.Toxic => new Adventure.Objectives.ToxicController(),
            FloorObjectiveKind.ShiftingVault => new Adventure.Objectives.ShiftingVaultController(),
            FloorObjectiveKind.Ritual => new Adventure.Objectives.RitualController(),
            FloorObjectiveKind.PortalGenerator => new Adventure.Objectives.PortalGeneratorController(),
            // a railed floor's jailbreak is Grisel's crew in cage wagons along the line; a walk-in jail everywhere else
            FloorObjectiveKind.Jailbreak when Rails.RailController.Instance is { } rails && rails.GetParent() == root && layout.Rail is { Stops.Count: >= 3 } => new Adventure.Objectives.CrewRescueController(),
            FloorObjectiveKind.Jailbreak => new Adventure.Objectives.JailbreakController(),
            _ => null,
        };
        if (controller == null) return;
        controller.Setup(layout, oc, floor, seed);
        root.AddChild(controller);
        controller.Build(this, root);
    }

    /// <summary>A railed floor's authored rides (slag carts and the rest): only when this floor has the party's cart and either list.</summary>
    private void PlaceRailEncounters(FloorLayout layout, FloorContents contents)
    {
        if (_floorRoot == null || EnemyTrack == null || contents.RailEncounters.Count == 0 && contents.RailSetPieces.Count == 0) return;
        if (Rails.RailController.Instance is not { } rails || rails.GetParent() != _floorRoot) return;
        var encounters = new Rails.RailEncounterController();
        encounters.Setup(this, layout, rails, EnemyTrack, contents);
        _floorRoot.AddChild(encounters);
    }

    /// <summary>The stop trap (plan 16: the siege at the cage stops; later the wall ambushers and the hijack): on every role, on a floor with the party's cart on a line of three stops or more.</summary>
    private void PlaceStopTrap(FloorLayout layout)
    {
        if (_floorRoot == null || layout.Rail is not { Stops.Count: >= 3 }) return;
        if (Rails.RailController.Instance is not { } rails || rails.GetParent() != _floorRoot) return;
        var trap = new Rails.StopTrapController();
        trap.Setup(this, layout, rails);
        _floorRoot.AddChild(trap);
    }

    /// <summary>A puzzle gate: a lever-gate door that shows from the start, named, owned by the objective (index from <see cref="FloorContents.ExtraIndexBase"/>).</summary>
    public Door SpawnGate(Node3D root, GridPos cell, int index, string label)
    {
        var door = _doorScene.Instantiate<Door>();
        door.Kind = VaultKind.LeverGate;
        door.VaultIndex = index;
        door.Cell = cell;
        door.GateLabel = label;
        door.Name = $"Door{index}";
        root.AddChild(door);
        door.GlobalPosition = Surface(cell) with { Y = Layout!.LevelOf(cell) * LevelHeight };
        _closedDoors.Add(cell);
        door.Reveal();
        return door;
    }

    public Lever SpawnLever(Node3D root, GridPos cell, int index, bool toggle, string? label = null)
    {
        var l = _leverScene.Instantiate<Lever>();
        l.VaultIndex = index;
        l.Toggle = toggle;
        l.Label = label;
        l.Name = $"Lever{index}";
        root.AddChild(l);
        l.GlobalPosition = Surface(cell);
        return l;
    }

    /// <summary>One of the objective's people: no script, no quest, a mode instead.</summary>
    public Npc SpawnObjectiveNpc(Node3D root, string id, string name, GridPos cell, NpcMode mode, string? modelPath = null)
    {
        var npc = _npcScene.Instantiate<Npc>();
        npc.Id = id;
        npc.NpcName = name;
        npc.Mode = mode;
        var cast = CastWords(null, name);
        npc.ModelPath = modelPath ?? BodyPath(NotTheMerchants(Adventure.NpcBodies.For(id, name, mode == NpcMode.Prisoner, cast.Role, cast.Style)));
        npc.Floor = CurrentFloor;
        npc.Name = $"Npc_{id}";
        root.AddChild(npc);
        npc.GlobalPosition = Surface(cell) + Vector3.Up * 0.1f;
        return npc;
    }

    /// <summary>The merchant body is his alone: anyone else whose words point at it wears the old man (as <see cref="Adventure.NpcBodies.ForCast"/> does for the cast).</summary>
    private static string NotTheMerchants(string body) => body == "npc_merchant" ? "npc_old_man" : body;

    /// <summary>The viewer body file for an archetype, or null when the owner has not exported that one yet (the stock body stays).</summary>
    private static string? BodyPath(string? body) => body != null && ResourceLoader.Exists(Adventure.NpcBodies.Path(body)) ? Adventure.NpcBodies.Path(body) : null;

    /// <summary>What the campaign says about a cast member, by id or by name, so their body follows their role.</summary>
    private static (string? Role, string? Style) CastWords(string? castId, string name)
    {
        if (Game.Instance?.Adventure?.Campaign is not { } campaign) return (null, null);
        var cast = campaign.CastFor(castId) ?? campaign.Cast.FirstOrDefault(c => c.Name == name);
        return (cast?.Role, cast?.Persona?.VoiceStyle);
    }

    /// <summary>The villain's own body on the last floor, when the campaign's antagonist has one; null keeps the tier's creature.</summary>
    private static string? VillainBody(int floor)
    {
        if (!TierRules.IsFinalBossFloor(floor) || Game.Instance?.Adventure?.Campaign?.Antagonist is not { } villain) return null;
        var body = Adventure.NpcBodies.Villain(villain.Name, villain.Epithet, villain.Persona?.VoiceStyle);
        return body != null && ResourceLoader.Exists(Adventure.NpcBodies.Path(body)) ? body : null;
    }

    /// <summary>The shrine's altar: a stone block with candles, solid, in the middle of the room.</summary>
    public void SpawnAltar(Node3D root, GridPos cell)
    {
        var altar = new StaticBody3D { Name = "Altar", CollisionLayer = 1, CollisionMask = 0 };
        AltarMeshes(altar);
        root.AddChild(altar);
        altar.GlobalPosition = Surface(cell);
        _propCells.Add(cell);
    }

    /// <summary>The portal generator objective's machine on its reserved cell: solid, something to hit, nothing paths through it.</summary>
    public PortalGeneratorProp SpawnPortalGenerator(Node3D root, GridPos cell)
    {
        var generator = new PortalGeneratorProp();
        root.AddChild(generator);
        generator.GlobalPosition = Surface(cell);
        _propCells.Add(cell);
        return generator;
    }

    /// <summary>The altar's stone, cloth, candles and light on any body (the objective's altar and the fortune shrine share them).</summary>
    public void AltarMeshes(StaticBody3D altar)
    {
        var stone = Material(CurrentTheme?.WallTexture ?? "", (CurrentTheme?.WallColor ?? new Color(0.45f, 0.42f, 0.40f)).Darkened(0.15f), 1f);
        var cloth = new StandardMaterial3D { AlbedoColor = new Color(0.35f, 0.08f, 0.1f), Roughness = 0.95f };
        altar.AddChild(new MeshInstance3D { Mesh = new BoxMesh { Size = new Vector3(1.8f, 1.0f, 1.0f) }, MaterialOverride = stone, Position = new Vector3(0, 0.5f, 0) });
        altar.AddChild(new MeshInstance3D { Mesh = new BoxMesh { Size = new Vector3(1.9f, 0.06f, 1.1f) }, MaterialOverride = cloth, Position = new Vector3(0, 1.03f, 0) });
        altar.AddChild(new CollisionShape3D { Shape = new BoxShape3D { Size = new Vector3(1.8f, 1.05f, 1.0f) }, Position = new Vector3(0, 0.525f, 0) });
        var candle = new StandardMaterial3D { AlbedoColor = new Color(0.9f, 0.85f, 0.7f), EmissionEnabled = true, Emission = new Color(1f, 0.7f, 0.3f), EmissionEnergyMultiplier = 1.5f };
        foreach (var x in new[] { -0.6f, 0.6f })
            altar.AddChild(new MeshInstance3D { Mesh = new CylinderMesh { TopRadius = 0.05f, BottomRadius = 0.06f, Height = 0.3f }, MaterialOverride = candle, Position = new Vector3(x, 1.2f, 0.25f) });
        altar.AddChild(new OmniLight3D { LightColor = new Color(1f, 0.75f, 0.4f), LightEnergy = 1.6f, OmniRange = 7f, ShadowEnabled = false, Position = new Vector3(0, 1.8f, 0) });
    }

    /// <summary>The fortune shrine on its reserved cell (floor 2 on), its price written over it; the saved "used" state is re-applied by FloorStateCapture.</summary>
    private void PlaceShrine(FloorLayout layout, int floor)
    {
        if (layout.ShrineCell is not { } cell || _floorRoot == null) return;
        var shrine = new Shrine { Price = Adventure.Fortune.ShrineRules.PriceFor(GameSeed, floor), Floor = floor };
        AltarMeshes(shrine);
        _floorRoot.AddChild(shrine);
        shrine.GlobalPosition = Surface(cell);
        BlockCell(cell);
        GD.Print($"[DungeonBuilder] floor {floor}: shrine at {cell} (price {shrine.Price})");
    }

    /// <summary>A breach mouth falls shut: rubble to the ceiling, the cell blocked for paths.</summary>
    /// <summary>The breach closes over whatever stands in its mouth: a creature there is crushed (it was encased in the rubble, alive and stuck, and kept a ritual wave's place); a companion steps aside. Authority only; clients follow.</summary>
    private void ClearMouth(Node3D root, FloorLayout layout, GridPos mouth)
    {
        var floorY = Surface(mouth).Y;
        foreach (var e in root.GetChildren().OfType<Enemies.Enemy>().ToList())
            if (e.IsAlive && WorldToCell(e.GlobalPosition) == mouth && Math.Abs(e.GlobalPosition.Y - floorY) < 2.5f)
                e.KillByEnvironment("The falling stone", HazardDamage.Crush);
        var aside = WalkableNeighbor(layout, mouth);
        foreach (var a in Core.Main.Instance?.Party?.Active ?? Enumerable.Empty<Party.Adventurer>())
            if (a.Control == Party.ControlKind.Companion && !a.Seated && WorldToCell(a.GlobalPosition) == mouth) a.Teleport(Surface(aside) + Vector3.Up * 0.3f); // a rider passing the mouth stays in the cart
    }

    /// <summary>
    /// A cellar tunnel can run beside a lower-level ramp. The ramp is a sloped plank over a slab, so its side lay open to
    /// the tunnel: creatures walked in under the plank or wedged against its edge for good (and a body could fall in from
    /// the slope). A thin wall closes each such side from the cellar floor to the level above. The layout is unchanged,
    /// so the content hash and saves are too; every peer builds the same wall.
    /// </summary>
    private void WallRampSides(FloorLayout layout, Node3D root)
    {
        StandardMaterial3D? wallMat = null;
        var height = LevelHeight - FloorTop;
        var sides = 0;
        for (var y = 0; y < layout.Height; y++)
            for (var x = 0; x < layout.Width; x++)
            {
                var u = new GridPos(x, y);
                if (!layout.IsUnder(u)) continue;
                foreach (var d in new[] { new GridPos(1, 0), new GridPos(-1, 0), new GridPos(0, 1), new GridPos(0, -1) })
                {
                    var n = new GridPos(x + d.X, y + d.Y);
                    if (!layout.Ramps.TryGetValue(n, out var ramp) || ramp.LowHeight >= LevelHeight || d.IsParallelTo(ramp.Dir)) continue; // a side, never the ends the slope is walked through
                    wallMat ??= Material(CurrentTheme?.WallTexture ?? "", CurrentTheme?.WallColor ?? new Color(0.45f, 0.42f, 0.40f), CurrentTheme?.MetersPerTile ?? 2f);
                    var size = d.X != 0 ? new Vector3(0.2f, height, CellSize) : new Vector3(CellSize, height, 0.2f);
                    var body = new StaticBody3D { Name = $"RampSide_{x}_{y}_{d.X}_{d.Y}", CollisionLayer = 1, CollisionMask = 0 };
                    body.AddChild(new MeshInstance3D { Mesh = new BoxMesh { Size = size }, MaterialOverride = wallMat });
                    body.AddChild(new CollisionShape3D { Shape = new BoxShape3D { Size = size } });
                    root.AddChild(body);
                    var centre = CellToWorld(u);
                    body.GlobalPosition = new Vector3(centre.X + d.X * CellSize / 2f, FloorTop + height / 2f, centre.Z + d.Y * CellSize / 2f);
                    sides++;
                }
            }
        if (sides > 0) GD.Print($"[DungeonBuilder] floor {CurrentFloor}: walled {sides} ramp side(s) beside cellar tunnels");
    }

    /// <summary>The exit island's cave-in faces dressed on this floor (<see cref="DressCaveIns"/>; 0 without an island). Tests read it.</summary>
    public int CaveInFaces { get; private set; }

    /// <summary>
    /// The exit island's cave-ins (plan 15, Ruling 40): each face of a cave-in cell toward a walkable or chasm cell
    /// gets a rockfall, the mine pack's rocks (<see cref="RockfallAt"/>) piled against it from wall to wall and up to near the ceiling, big
    /// boulders at the base and smaller ones above, a broken post fallen across it, and a light on it. Each face's look comes from a local
    /// <see cref="Random"/> seeded by the cell and the floor as <see cref="SealMouth"/>'s is (no gameplay stream), so every role draws the same.
    /// Look only: no collision (the cave-in cell is wall already), nothing built headless. The face count is printed on every role.
    /// </summary>
    private void DressCaveIns(Node3D root)
    {
        if (Layout?.Rail?.Island is not { } island) return;
        var caveIns = island.CaveIns.ToHashSet();
        var faces = new List<(GridPos Cell, GridPos Dir)>();
        foreach (var cell in island.CaveIns)
            foreach (var n in cell.Neighbours4())
                if (!caveIns.Contains(n) && (Layout.IsWalkable(n) || Layout.IsChasm(n))) faces.Add((cell, n - cell));
        CaveInFaces = faces.Count;
        GD.Print($"[DungeonBuilder] floor {CurrentFloor}: {faces.Count} cave-in face(s)");
        if (!ChasmDressing.DrawsLook || faces.Count == 0) return;
        var rock = Material("rock_boulder_dry", new Color(0.36f, 0.32f, 0.29f), 1.5f);
        var wood = Material("weathered_planks", new Color(0.42f, 0.3f, 0.19f), 1.6f);
        var node = new Node3D { Name = "CaveIns" };
        root.AddChild(node);
        var boulders = 0;
        foreach (var (cell, d) in faces) boulders += RockfallAt(node, cell, d, rock, wood);
        GD.Print($"[DungeonBuilder] floor {CurrentFloor}: the cave-ins' rockfalls: {boulders} boulder(s) on {faces.Count} face(s)");
    }

    /// <summary>A rock fitted to a <c>s</c> × <c>s</c> footprint reaches this times <c>s</c> from its middle, whatever its yaw and small tilt.</summary>
    private const float Turned = 0.72f;

    /// <summary>
    /// One cave-in face's rockfall (<see cref="DressCaveIns"/>), on cave-in cell <paramref name="cell"/>'s side toward <paramref name="d"/>.
    /// Rows of the mine pack's rocks rise from the open cell's floor (a trench's from the lava) to near the ceiling, the face's full width,
    /// the top following the vault (lower at the walls). Every boulder stays within a metre of the face (half that over a rail cell), its
    /// back half in the wall, and inside the open cell's span across the face but where that side is rock, which may take a stone's far
    /// half: none reaches a walkable cell beyond the open one, or the rails. A broken post
    /// leans across the heap and a dim warm light stands off the face. Returns the boulders laid.
    /// </summary>
    private int RockfallAt(Node3D parent, GridPos cell, GridPos d, Material rock, Material wood)
    {
        var layout = Layout!;
        var rng = new Random(cell.X * 73856093 ^ cell.Y * 19349663 ^ CurrentFloor);
        var open = cell + d;
        var outward = new Vector3(d.X, 0, d.Y);
        var across = new Vector3(-d.Y, 0, d.X);
        var floorY = Surface(cell).Y;
        var chasm = layout.IsChasm(open);
        var baseY = chasm ? floorY - Rails.ExitBridgeRules.LavaDepth - 0.3f : floorY; // over a trench the heap rises out of the lava
        var face = Surface(cell) with { Y = 0f } + outward * (CellSize / 2f);
        var reach = layout.IsRail(open) ? 0.5f : 1.0f; // how far into the open cell any stone may come
        var half = CellSize / 2f - 0.08f;                // the open cell's half width across the face
        // a side wall (rock beside the open cell) may take a stone's far half: the heap then fills the passage wall to wall. Beside a
        // walkable cell (a face onto a room) every stone stays inside the open cell's span.
        bool Solid(GridPos c) => !layout.IsWalkable(c) && !layout.IsChasm(c);
        bool wallLeft = Solid(open - new GridPos(-d.Y, d.X)), wallRight = Solid(open + new GridPos(-d.Y, d.X));
        float sideTop = floorY + LevelHeight - 0.45f, midTop = floorY + Mathf.Max(LevelHeight, CeilingAboveAt(cell)) - 0.45f;
        float TopAt(float x) => sideTop + (midTop - sideTop) * Mathf.Max(0f, 1f - x * x / (half * half));
        var mound = new Node3D { Name = $"Rockfall_{cell.X}_{cell.Y}_{d.X}_{d.Y}" };
        parent.AddChild(mound);
        var laid = 0;
        var y = baseY;
        for (var row = 0; y < midTop - 0.2f && row < 12; row++)
        {
            var t = Mathf.Clamp((y - floorY) / (midTop - floorY), 0f, 1f);
            var size = Mathf.Lerp(1.6f, 0.6f, t) * (0.9f + 0.2f * (float)rng.NextDouble());
            if (y < floorY) size = 1.6f; // the trench's courses, under the lip, are the biggest
            var x = -half + (wallLeft ? 0.15f : size / 2f) * (0.85f + 0.3f * (float)rng.NextDouble());
            while (x <= half - (wallRight ? 0.15f : size / 2f) + 0.01f)
            {
                var s = size * (0.85f + 0.3f * (float)rng.NextDouble());
                var r = s * Turned; // its reach from its middle, turned any way on the ground
                var cx = Mathf.Clamp(x + ((float)rng.NextDouble() - 0.5f) * 0.2f * s, wallLeft ? -half : -half + r, wallRight ? half : half - r);
                var top = TopAt(cx);
                if (y + s / 2f > top) s = Mathf.Max(0.35f, 2f * (top - y));
                if (y + s * 0.3f <= top)
                {
                    // the back half in the wall; the front within reach of the face, less the higher it sits (the heap slopes back)
                    var lean = Mathf.Lerp(0.55f, 0.15f, Mathf.Clamp((y - floorY) / (midTop - floorY), 0f, 1f));
                    var depth = Mathf.Min(reach - r, s * lean);
                    var at = face + across * cx + outward * depth + Vector3.Up * y;
                    var piece = MinePack.Paint(MinePack.Piece($"Rocks_{1 + rng.Next(8)}", new Vector3(s, 0, s)), rock);
                    Node3D boulder = piece ?? new MeshInstance3D { Mesh = new SphereMesh { Radius = s / 2f, Height = s * 0.8f, RadialSegments = 8, Rings = 5 }, MaterialOverride = rock };
                    mound.AddChild(boulder);
                    boulder.GlobalPosition = piece != null ? at : at + Vector3.Up * (s * 0.4f);
                    boulder.Rotation = new Vector3(((float)rng.NextDouble() - 0.5f) * 0.6f, (float)rng.NextDouble() * Mathf.Tau, ((float)rng.NextDouble() - 0.5f) * 0.6f);
                    laid++;
                }
                x += s * (0.5f + 0.15f * (float)rng.NextDouble());
            }
            y += size * (0.55f + 0.1f * (float)rng.NextDouble());
        }
        // a broken post fallen across the heap, against the face
        var post = MinePack.Paint(MinePack.Piece(rng.Next(2) == 0 ? "Post_Half_1" : "Post_Half_2", new Vector3(0, 1.6f, 0)), wood);
        if (post != null)
        {
            mound.AddChild(post);
            // its foot near one wall, its top leaning in toward the middle (about 1.4 m across) and back against the face
            var side = rng.Next(2) == 0 ? -1f : 1f;
            post.GlobalPosition = face + across * (side * (half - 0.45f)) + outward * Mathf.Min(0.35f, reach - 0.35f) + Vector3.Up * (Mathf.Max(baseY, floorY) + 0.9f);
            post.Basis = new Basis(outward, -side * 1.1f) * new Basis(across, 0.25f);
        }
        // the face reads in the dark: a dim warm light standing off it at mid-height (over a trench the lava lights it too)
        mound.AddChild(new OmniLight3D
        {
            Name = "FaceLight", LightColor = new Color(1f, 0.78f, 0.55f), LightEnergy = chasm ? 0.6f : 0.9f, OmniRange = 5.5f, OmniAttenuation = 1.2f, ShadowEnabled = false,
            Position = face + outward * 1.8f + Vector3.Up * (floorY + 2.2f),
        });
        return laid;
    }

    public void SealMouth(Node3D root, GridPos mouth, bool silent)
    {
        if (Layout is not { } layout) return;
        var wallMat = Material(CurrentTheme?.WallTexture ?? "", CurrentTheme?.WallColor ?? new Color(0.45f, 0.42f, 0.40f), CurrentTheme?.MetersPerTile ?? 2f);
        var rng = new Random(mouth.X * 73856093 ^ mouth.Y * 19349663 ^ CurrentFloor);
        if (!Net.NetSession.IsClient) ClearMouth(root, layout, mouth);
        var node = new StaticBody3D { Name = $"Sealed_{mouth.X}_{mouth.Y}", CollisionLayer = 1, CollisionMask = 0 };
        var height = LevelHeight - 0.2f;
        node.AddChild(new MeshInstance3D { Mesh = new BoxMesh { Size = new Vector3(CellSize * 0.98f, height, CellSize * 0.98f) }, MaterialOverride = wallMat, Position = new Vector3(0, height / 2f, 0) });
        node.AddChild(new CollisionShape3D { Shape = new BoxShape3D { Size = new Vector3(CellSize * 0.98f, height, CellSize * 0.98f) }, Position = new Vector3(0, height / 2f, 0) });
        root.AddChild(node);
        node.GlobalPosition = Surface(mouth) with { Y = layout.LevelOf(mouth) * LevelHeight };
        Rubble.Collapse(root, Surface(mouth), height, wallMat, rng);
        _propCells.Add(mouth);
        if (!silent) EventBus.Instance.PlaySfx("door");
    }

    public Plaque SpawnPlaque(Node3D root, GridPos cell, int index, string text)
    {
        var plaque = new Plaque { Index = index, Text = text };
        root.AddChild(plaque);
        plaque.GlobalPosition = Surface(cell);
        // face the middle of its room
        if (Layout?.RoomAt(cell) is { } room) { var centre = Surface(room.Center); if (centre.DistanceSquaredTo(plaque.GlobalPosition) > 0.01f) plaque.LookAt(new Vector3(centre.X, plaque.GlobalPosition.Y, centre.Z), Vector3.Up); }
        _propCells.Add(cell);
        return plaque;
    }

    /// <summary>Stairs open toward the cell the party spawns on (the first walkable neighbour), their back to the far side.</summary>
    private Transform3D StairsTransform(FloorLayout layout, GridPos cell)
    {
        var front = WalkableNeighbor(layout, cell);
        var back = front == cell ? new Vector3(0, 0, -1) : (CellToWorld(cell) - CellToWorld(front)) with { Y = 0 };
        return new Transform3D(Basis.LookingAt(back.Normalized(), Vector3.Up), Surface(cell));
    }

    public CollectiveRegistry? Collectives { get; private set; }

    /// <summary>Hordes waiting in the walls; spent ones (from a save) stay quiet.</summary>
    /// <summary>The tier's ordinary creatures (its enemy pool, no boss): what ambushes and portals draw on.</summary>
    public List<string> RegularEnemies(int floor)
    {
        var pool = TierFor(floor)?.ToProfile().EnemyPool ?? Array.Empty<string>();
        var ids = pool.Where(id => _enemies.TryGetValue(id, out var p) && !p.IsBoss).Distinct().ToList();
        if (ids.Count == 0) ids = _enemies.Values.Where(p => !p.IsBoss && p.Faction == "").Select(p => p.Id).OrderBy(id => id).ToList();
        return ids;
    }

    /// <summary>Seeded ambushers along the corridors (see <see cref="AmbushRules"/>); none when the setting or a debug flag says so.</summary>
    public void PlaceAmbushes(FloorLayout layout, int floor, int seed, Save.FloorStateDto? state)
    {
        if (layout.Kind == LayoutKind.Tavern) return; // nothing lies in wait in the tavern
        var count = Settings.Ambushes && DebugTools.Instance?.NoAmbush != true ? AmbushRules.Count(floor, Adventure.Run.ClauseRules.Active.AmbushesDoubled) : 0;
        var points = AmbushRules.Place(layout, RegularEnemies(floor), seed, count);
        var spawner = new AmbushSpawner();
        _floorRoot!.AddChild(spawner);
        spawner.Setup(layout, floor, points, state?.SprungAmbushes);
    }

    /// <summary>The boss's reinforcement portals for this floor (see <see cref="PortalRules"/>), with the saved pressure clock.</summary>
    public void PlacePortals(FloorLayout layout, int floor, int seed, Save.FloorStateDto? state)
    {
        if (layout.Kind == LayoutKind.Tavern) return; // no rift opens in the tavern, whatever room the party stands in
        var spawner = new PortalSpawner();
        _floorRoot!.AddChild(spawner);
        spawner.Setup(layout, floor, RegularEnemies(floor), seed, state?.PressureSeconds ?? 0f, state?.PortalWaves ?? 0);
    }

    /// <summary>The safe room's keeper (see <see cref="SafeRoomController"/>), with the saved count of groups gathered; none on a floor without a safe room.</summary>
    public void PlaceSafeRoom(FloorLayout layout, int floor, Save.FloorStateDto? state)
    {
        if (layout.SafeRoom < 0) return;
        var controller = new SafeRoomController();
        _floorRoot!.AddChild(controller);
        controller.Setup(layout, floor, RegularEnemies(floor), state?.Gathered ?? 0);
    }

    public void PlaceHordes(FloorLayout layout, FloorContents contents, int floor, IReadOnlyCollection<string> spent)
    {
        foreach (var h in contents.Hordes)
        {
            var spawner = new HordeSpawner();
            _floorRoot!.AddChild(spawner);
            spawner.Setup(h, layout, floor, spent.Contains(h.Id));
        }
    }

    /// <summary>Elites on top of the floor's schedule (a curse, a clause); read when a floor is resolved.</summary>
    public static int ExtraElitesPerFloor { get; set; }
    /// <summary>What a floor's elite count adds beyond the schedule: the test hook plus fortune's Marked curse (run-structure's Hostile Tenants adds to the hook).</summary>
    public static int ExtraElites => ExtraElitesPerFloor + Adventure.Fortune.FortuneRules.ExtraElites(Game.Instance?.Adventure);

    /// <summary>A client's FloorChange names the server's elites (co-op): while set, these spawn indices are the roster, even when the floor has no saved state yet.</summary>
    public List<int>? ForcedEliteSpawns { get; set; }

    /// <summary>A floor seen before (a revisit, a load, a client's Welcome) keeps the elites its state names, whatever the schedule says now; a client's first visit keeps the server's (<see cref="ForcedEliteSpawns"/>).</summary>
    private void PlaceEnemies(FloorContents contents, int floor, Save.FloorStateDto? state)
    {
        var registry = new CollectiveRegistry { Name = "Collectives" };
        _floorRoot!.AddChild(registry);
        Collectives = registry;
        foreach (var cc in contents.Collectives) registry.Collectives.Add(new Collective(cc, cell => Surface(cell), registry));
        var roster = state?.EliteSpawns is { Count: > 0 } ? state.EliteSpawns : ForcedEliteSpawns;
        var seed = Rng.FloorSeed(GameSeed, floor);
        foreach (var e in contents.Enemies)
        {
            var group = e.CollectiveId == null ? null : registry.Find(e.CollectiveId);
            var elite = roster != null
                ? roster.Contains(e.SpawnIndex) ? e.Elite ?? EliteRules.Roll(seed, floor, e.SpawnIndex, EnemyProfile(e.EnemyId)?.Faction ?? "") : null
                : e.Elite;
            SpawnEnemy(e.EnemyId, Surface(e.Cell, e.Under) + Vector3.Up * 0.1f, floor, e.SpawnIndex, group, e.Ordinal, elite: elite);
        }
        if (contents.BossId is { } bossId && contents.BossCell is { } bossCell)
        {
            var boss = SpawnEnemy(bossId, Surface(bossCell) + new Vector3(0, 0.1f, 2f), floor, -2);
            if (boss != null && contents.BossSignature is { } sig && Enum.TryParse<Signature>(sig, true, out var parsed)) boss.Profile = boss.Profile with { Signature = parsed };
            if (boss != null && Layout != null) BossArena.Prepare(boss, Layout, _floorRoot!, Rng.FloorSeed(GameSeed, floor));
            if (boss != null) GD.Print($"[Enemy] boss {boss.DisplayName} sig={boss.Profile.Signature}/{boss.Profile.SecondSignature} arena={boss.Profile.ArenaChange}");
        }
    }

    /// <summary>Design a floor with the offline designer against the layout its seed will produce.</summary>
    public (FloorPlan Plan, ValidationReport Report) DesignOffline(int floor, ulong gameSeed, PartySnapshot party, float difficulty = 1f)
    {
        var seed = Rng.FloorSeed(gameSeed, floor);
        var spec = SpecFor(floor);
        var layout = FloorGenerator.Generate(spec, seed);
        return AdventurePlanning.DesignOffline(layout, spec, TierFor(floor)?.ToProfile(), _enemies, floor, seed, party, difficulty);
    }

    /// <summary>Instantiate an enemy by id. SpawnIndex -1 = summoned, -2 = boss.</summary>
    public Enemy? SpawnEnemy(string id, Vector3 position, int floor, int spawnIndex = -1, Collective? group = null, int ordinal = 0, int netId = -1, EliteRoll? elite = null, EnemyProfile? profile = null)
    {
        if (_floorRoot == null) return null;
        profile ??= EnemyProfile(id) ?? EnemyProfile("enemy.ghoul") ?? new EnemyProfile(); // a caller's profile (fortune's mimic brute, the hunter) wins over the lookup
        // the last boss is the campaign's villain in person when the owner built them a body: a tall man, not a 3.8 m demon
        if (spawnIndex == -2 && VillainBody(floor) is { } villain) profile = profile with { Model = $"viewer/{villain}", Scale = villain == "big_baddy" ? 2f : 1.25f, Name = BossRules.ShownName(profile.Name, Contents?.Plan?.Boss?.Name, villainBodied: true) }; // the orc's true form is a hunched, broad body: it needs the scale to read as the last boss; he is shown by his own name, not the stock creature's
        if (spawnIndex == -2 && TierRules.IsEndless(floor)) profile = HeraldProfile(profile, floor); // the Nth Herald: the tier boss re-skinned by the floor's tint, a random second kit, no arena change
        profile = ApplyElite(profile, elite);
        var enemy = _enemyScene.Instantiate<Enemy>();
        enemy.Profile = profile;
        enemy.Floor = floor;
        enemy.SpawnIndex = spawnIndex;
        enemy.Group = group;
        enemy.GroupOrdinal = ordinal;
        enemy.HomePosition = position;
        // a network id every peer agrees on: planned enemies by spawn index, the boss fixed, the rest in spawn order
        enemy.NetId = netId >= 0 ? netId : spawnIndex == -2 ? Enemy.BossNetId : spawnIndex >= 0 ? spawnIndex : Enemy.DynamicNetIdBase + _dynamicSerial++;
        enemy.Name = spawnIndex == -2 ? "Boss" : spawnIndex >= 0 ? $"Enemy{spawnIndex}" : $"Dyn{enemy.NetId - Enemy.DynamicNetIdBase}";
        group?.Add(enemy);
        _floorRoot.AddChild(enemy);
        enemy.GlobalPosition = position;
        if (spawnIndex >= 0) _spawnedPlanned.Add(spawnIndex);
        if (spawnIndex < 0 && spawnIndex != -2) EventBus.Instance.RaiseEnemySpawned(enemy); // dynamic: a server tells its clients
        return enemy;
    }

    private static EnemyProfile ApplyElite(EnemyProfile p, EliteRoll? e) => e == null ? p : EliteRules.Apply(p, e);

    /// <summary>An endless-depth boss: named "the Nth Herald", tinted toward the floor's walls, with a second signature drawn from the boss's actor seed (HP and damage already follow the endless scale).</summary>
    private EnemyProfile HeraldProfile(EnemyProfile profile, int floor)
    {
        var baseColor = new Color(profile.Color);
        var tint = (CurrentTheme?.WallColor ?? baseColor).Lerp(baseColor, 0.5f);
        return profile with
        {
            Name = BossRules.HeraldName(floor), Color = tint.ToHtml(false),
            SecondSignature = BossRules.RandomSecond(profile.Signature, new Random(Rng.ActorSeed(GameSeed, floor, Enemy.BossNetId))),
            ArenaChange = ArenaChange.None,
        };
    }

    private void PlaceProps(FloorLayout layout, FloorContents contents, Node3D root, int floor, int seed)
    {
        var cat = Game.Instance.Catalog;
        for (var i = 0; i < layout.ChestSpawns.Count; i++)
        {
            var chest = _chestScene.Instantiate<Chest>();
            chest.SpawnIndex = i;
            chest.Locked = layout.LockedChests.Contains(i);
            var kind = Adventure.Fortune.ChestRules.KindOf(layout, i);
            chest.TableId = Adventure.Fortune.ChestRules.TableFor(kind); // fortune: a vault's, a secret's, a ledge's or the plain table
            chest.IsMimic = Adventure.Fortune.MimicRules.ForcedSpawnIndex == i || Adventure.Fortune.MimicRules.IsMimic(GameSeed, floor, i, kind);
            if (layout.BoundChest == i) { chest.Bound = true; chest.IsMimic = false; chest.Locked = false; chest.TableId = Adventure.Fortune.ChestRules.VaultTable; } // the bound chest: a vault roll, never a mouth, never locked
            chest.Name = $"Chest{i}";
            root.AddChild(chest);
            chest.GlobalPosition = Surface(layout.ChestSpawns[i]);
            _propCells.Add(layout.ChestSpawns[i]);
            chest.RotateY((float)(Rng.Mix((ulong)seed ^ (ulong)(i + 1)) % 4) * Mathf.Pi / 2f);
        }
        foreach (var extra in contents.ExtraChests)
        {
            var chest = _chestScene.Instantiate<Chest>();
            chest.SpawnIndex = extra.SpawnIndex;
            chest.Locked = extra.Locked;
            chest.IsMimic = Adventure.Fortune.MimicRules.IsMimic(GameSeed, floor, extra.SpawnIndex, Adventure.Fortune.ChestKind.Ordinary);
            chest.Name = $"Chest{extra.SpawnIndex}";
            root.AddChild(chest);
            chest.GlobalPosition = Surface(extra.Cell);
            _propCells.Add(extra.Cell);
            chest.RotateY((float)(Rng.Mix((ulong)seed ^ (ulong)(extra.SpawnIndex + 1)) % 4) * Mathf.Pi / 2f);
        }
        for (var i = 0; i < layout.BreakableSpawns.Count; i++)
        {
            var barrel = _barrelScene.Instantiate<Breakable>();
            barrel.SpawnIndex = i;
            barrel.Name = $"Barrel{i}";
            root.AddChild(barrel);
            var jitter = new Vector3(((int)(Rng.Mix((ulong)seed ^ (ulong)(i * 31 + 7)) % 100) - 50) / 100f, 0, ((int)(Rng.Mix((ulong)seed ^ (ulong)(i * 17 + 3)) % 100) - 50) / 100f);
            barrel.GlobalPosition = Surface(layout.BreakableSpawns[i]) + jitter;
        }
        // the mine drifts' ambushers (fortune): one of the tier's creatures idle at the dead end, saved by spawn index like the viewer orc
        var ambushPool = RegularEnemies(floor);
        for (var i = 0; i < layout.Caches.Count; i++)
        {
            if (layout.Caches[i].Kind != CacheKind.Ambusher || ambushPool.Count == 0) continue;
            var id = ambushPool[(int)(Rng.Mix((ulong)seed ^ (ulong)(i + 77)) % (ulong)ambushPool.Count)];
            SpawnEnemy(id, Surface(layout.Caches[i].Cell) + Vector3.Up * 0.1f, floor, CacheAmbusherBase + i);
        }
        for (var i = 0; i < layout.TrapSpawns.Count; i++)
        {
            var trap = _trapScene.Instantiate<Trap>();
            trap.SpawnIndex = i;
            trap.Floor = floor;
            trap.Kind = (TrapKind)(Rng.Mix((ulong)seed ^ (ulong)(i * 101 + 11)) % 3);
            trap.Name = $"Trap{i}";
            root.AddChild(trap);
            trap.GlobalPosition = Surface(layout.TrapSpawns[i]);
        }
        var stone = Material(CurrentTheme?.WallTexture ?? "", CurrentTheme?.WallColor ?? new Color(0.45f, 0.42f, 0.40f), CurrentTheme?.MetersPerTile ?? 2f);
        foreach (var h in layout.Hazards)
        {
            if (h.Kind == HazardKind.Press)
            {
                var press = new Props.Press { Name = $"Press{h.Index}" };
                press.Configure(h, floor, stone, this);
                root.AddChild(press);
                _hazards.Add(press);
            }
            else
            {
                var bed = new Props.SpikeBed { Name = $"SpikeBed{h.Index}" };
                bed.Configure(h, floor, stone, this);
                root.AddChild(bed);
                _hazards.Add(bed);
            }
        }
        foreach (var n in contents.Npcs)
        {
            var plan = contents.Plan?.Npcs.FirstOrDefault(x => x.Id == n.Id);
            if (plan == null) continue;
            var npc = _npcScene.Instantiate<Npc>();
            npc.Id = plan.Id;
            npc.NpcName = plan.Name;
            npc.Script = plan.Script;
            npc.QuestKey = plan.QuestId == null ? null : QuestKeys.For(floor, plan.QuestId);
            npc.Floor = floor;
            npc.Name = $"Npc_{plan.Id}";
            var castMember = Game.Instance?.Adventure?.Campaign?.CastFor(plan.CastId);
            var cast = CastWords(plan.CastId, plan.Name);
            npc.ModelPath = BodyPath(castMember != null ? Adventure.NpcBodies.ForCast(castMember) : NotTheMerchants(Adventure.NpcBodies.For(plan.Id, plan.Name, false, plan.Persona?.VoiceStyle, cast.Role, cast.Style)));
            root.AddChild(npc);
            npc.GlobalPosition = Surface(n.Cell) + Vector3.Up * 0.1f;
            npc.RotateY((float)(Rng.Mix((ulong)seed ^ (Rng.StableHash(n.Id) & 0xFFFF)) % 8) * Mathf.Pi / 4f);
        }
        foreach (var q in contents.QuestItems)
        {
            var drop = _lootScene.Instantiate<LootDrop>();
            drop.Item = ItemInstance.Simple("item.quest_relic", q.ItemName, id: Rng.StableGuid((ulong)seed ^ Rng.StableHash($"{q.QuestId}#{q.Ordinal}")));
            drop.QuestId = QuestKeys.Item(floor, q.QuestId, q.Ordinal);
            drop.Name = $"QuestItem_{q.QuestId}_{q.Ordinal}";
            root.AddChild(drop);
            drop.GlobalPosition = Surface(q.Cell) + Vector3.Up * 0.4f;
        }
        foreach (var extra in contents.ExtraTraps)
        {
            var trap = _trapScene.Instantiate<Trap>();
            trap.SpawnIndex = extra.SpawnIndex;
            trap.Floor = floor;
            trap.Kind = Enum.TryParse<TrapKind>(extra.Kind, true, out var kind) ? kind : TrapKind.Spikes;
            trap.Name = $"Trap{extra.SpawnIndex}";
            root.AddChild(trap);
            trap.GlobalPosition = Surface(extra.Cell);
        }

        var keyIndex = 0;
        foreach (var v in layout.Vaults)
        {
            var door = _doorScene.Instantiate<Door>();
            door.Kind = v.Kind;
            door.VaultIndex = v.Index;
            door.Cell = v.Door;
            door.Name = $"Door{v.Index}";
            root.AddChild(door);
            door.GlobalPosition = Surface(v.Door) with { Y = layout.LevelOf(v.Door) * LevelHeight }; // a full cube: no orientation to worry about
            _closedDoors.Add(v.Door);
            if (layout.Objective is { } jailObjective && v.Index == jailObjective.JailVault) JailDoorCell = v.Door; // the one closed door a key-carrying jailer may path through
            if (v.Revealed) door.Reveal();

            if (v.Lever is { } lever)
            {
                var l = _leverScene.Instantiate<Lever>();
                l.VaultIndex = v.Index;
                l.Name = $"Lever{v.Index}";
                root.AddChild(l);
                l.GlobalPosition = Surface(lever);
            }
            if (v.Key is { } key) PlaceKey(root, cat, key, keyIndex++);
        }
        foreach (var key in layout.KeySpawns) PlaceKey(root, cat, key, keyIndex++);
        if (layout.SafeRoom >= 0)
        {
            // no enemy may enter the safe room (companions and NPCs may), whatever state its door is in
            foreach (var c in SafeRoomRules.Cells(layout)) _enemyOnlyCells.Add(c);
            _enemyOnlyCells.Add(layout.SafeRoomDoor);
        }

        foreach (var cellar in layout.Cellars)
        {
            var chest = _chestScene.Instantiate<Chest>();
            chest.SpawnIndex = layout.ChestSpawns.Count + layout.Cellars.IndexOf(cellar); // one index per cellar: the old per-cellar cell index gave two cellars' chests the same one (net ref, save key and loot seed)
            chest.TableId = Adventure.Fortune.ChestRules.TableFor(Adventure.Fortune.ChestRules.CellarKind);
            chest.Name = $"CellarChest{chest.SpawnIndex}";
            root.AddChild(chest);
            chest.GlobalPosition = Surface(cellar.Chest, under: true);
        }
        foreach (var secret in layout.Secrets)
        {
            var wall = _secretScene.Instantiate<SecretWall>();
            wall.Index = secret.Index;
            wall.Cell = secret.Wall;
            wall.Level = layout.LevelOf(secret.Wall);
            wall.Name = $"Secret{secret.Index}";
            root.AddChild(wall);
            wall.GlobalPosition = CellToWorld(secret.Wall) with { Y = layout.LevelOf(secret.Wall) * LevelHeight };
            // face the seam toward the room
            var toRoom = secret.Facing - secret.Wall;
            wall.RotateY(toRoom.X > 0 ? -Mathf.Pi / 2f : toRoom.X < 0 ? Mathf.Pi / 2f : toRoom.Y > 0 ? 0f : Mathf.Pi);
        }
    }

    /// <summary>Wall lanterns in rooms (no shadows: many small lights), plus a statue in vaults and the arena.</summary>
    private void PlaceLightsAndDecor(FloorLayout layout, Node3D root, TierDef? tier, int seed)
    {
        var rng = new Random(seed ^ 0x1A17);
        var lantern = ResourceLoader.Exists("res://assets/models/wooden_lantern_01/wooden_lantern_01_1k.gltf") ? GD.Load<PackedScene>("res://assets/models/wooden_lantern_01/wooden_lantern_01_1k.gltf") : null;
        var statue = ResourceLoader.Exists("res://assets/models/gothic_statue/gothic_statue_1k.gltf") ? GD.Load<PackedScene>("res://assets/models/gothic_statue/gothic_statue_1k.gltf") : null;
        var perRoom = CurrentTheme?.WallLightsPerRoom ?? tier?.WallLightsPerRoom ?? 2;
        var torchColor = CurrentTheme?.TorchColor ?? tier?.TorchColor ?? new Color(1f, 0.85f, 0.65f);
        var count = 0;
        // cellars glow faintly so a pit reads as a drop with a floor, not a void; the tunnel mouth gets a spark too
        foreach (var cellar in layout.Cellars)
        {
            var glow = new OmniLight3D { LightColor = torchColor.Lerp(new Color(0.55f, 0.7f, 0.9f), 0.5f), LightEnergy = 1.1f, OmniRange = 11f, OmniAttenuation = 1.2f, ShadowEnabled = false, Name = $"CellarGlow{count++}" };
            root.AddChild(glow);
            glow.GlobalPosition = Surface(cellar.Pit, under: true) + Vector3.Up * 2.6f;
            if (cellar.Exit.Count > 0)
            {
                var mouth = new OmniLight3D { LightColor = torchColor, LightEnergy = 0.8f, OmniRange = 7f, OmniAttenuation = 1.3f, ShadowEnabled = false, Name = $"TunnelGlow{count++}" };
                root.AddChild(mouth);
                mouth.GlobalPosition = Surface(cellar.Exit[^1], under: true) + Vector3.Up * 2.4f;
            }
        }
        if (layout.SafeRoom >= 0)
        {
            // a lit lantern on the corridor side of the safe door, facing it
            var door = layout.SafeRoomDoor;
            foreach (var d in RampDirs)
            {
                var outside = door + d;
                if (!layout.IsWalkable(outside) || layout.IsInSafeRoom(outside)) continue;
                var face = Surface(outside) + new Vector3(-d.X, 0, -d.Y) * (CellSize / 2f - 0.25f);
                var pos = new Vector3(face.X, layout.LevelOf(outside) * LevelHeight + 2.0f, face.Z);
                var light = new OmniLight3D { LightColor = torchColor, LightEnergy = 1.6f, OmniRange = 9f, OmniAttenuation = 1.3f, ShadowEnabled = false, Name = $"SafeLamp{count++}" };
                root.AddChild(light);
                light.GlobalPosition = pos + new Vector3(d.X, 0, d.Y) * 0.4f;
                if (lantern != null)
                {
                    var model = lantern.Instantiate<Node3D>();
                    root.AddChild(model);
                    model.GlobalPosition = pos - Vector3.Up * 0.35f;
                    model.RotateY(Mathf.Atan2(d.X, d.Y));
                }
                break;
            }
        }
        foreach (var room in layout.Rooms)
        {
            // candidate wall cells: walls orthogonally adjacent to the room's floor cells, on the room's own level
            var spots = new List<(GridPos wall, GridPos floor)>();
            foreach (var c in room.Cells())
            {
                if (layout[c] != Cell.Floor) continue;
                foreach (var d in RampDirs)
                {
                    var w = c + d;
                    if (layout[w] == Cell.Wall && !layout.IsUnder(w) && !layout.IsChamfer(w, out _)) spots.Add((w, c));
                }
            }
            if (layout.Kind == LayoutKind.Tavern)
            {
                // the hearth's wall is the fire's, and the flights want their walls bare: no lamp over either
                var hearth = TavernHearth(layout);
                spots.RemoveAll(sp => (hearth is { } h && sp.wall.ManhattanDistance(h.Cell + h.Out) <= 1)
                    || sp.floor.ManhattanDistance(layout.UpStairs) <= 1 || sp.floor.ManhattanDistance(layout.DownStairs) <= 1);
            }
            var wanted = perRoom + (layout.StructureAt(room)?.Kind == StructureKind.Ruin ? 2 : 0); // a ruin shows its bones
            for (var i = 0; i < wanted && spots.Count > 0; i++)
            {
                var (wall, floor) = spots[rng.Next(spots.Count)];
                spots.RemoveAll(sp => sp.wall.ManhattanDistance(wall) < 3);
                var d = wall - floor;
                var wallFace = Surface(floor) + new Vector3(d.X, 0, d.Y) * (CellSize / 2f - 0.25f);
                var pos = new Vector3(wallFace.X, layout.LevelOf(floor) * LevelHeight + 2.0f, wallFace.Z);
                var light = new OmniLight3D { LightColor = torchColor, LightEnergy = 1.6f, OmniRange = 9f, OmniAttenuation = 1.3f, ShadowEnabled = false, Name = $"Lamp{count++}" };
                root.AddChild(light);
                light.GlobalPosition = pos + new Vector3(-d.X, 0, -d.Y) * 0.4f;
                if (lantern != null)
                {
                    var model = lantern.Instantiate<Node3D>();
                    root.AddChild(model);
                    model.GlobalPosition = pos - Vector3.Up * 0.35f;
                    model.RotateY(Mathf.Atan2(-d.X, -d.Y));
                }
            }
        }
        if (statue != null)
        {
            var spots = layout.Vaults.Select(v => v.Room).Where(r => layout.SafeRoom < 0 || r != layout.Rooms[layout.SafeRoom]).ToList();
            if (layout.BossArena is { } arena) spots.Add(arena);
            foreach (var room in spots.Where(r => r.W >= 4 && r.H >= 4))
            {
                var cell = new GridPos(room.X + 1, room.Y + 1);
                if (layout[cell] != Cell.Floor || layout.ChestSpawns.Contains(cell) || layout.EnemySpawns.Contains(cell)) continue;
                var model = statue.Instantiate<Node3D>();
                root.AddChild(model);
                model.GlobalPosition = Surface(cell);
                model.RotateY(rng.Next(4) * Mathf.Pi / 2f);
                _propCells.Add(cell);
                var body = new StaticBody3D { CollisionLayer = 1, CollisionMask = 0 };
                body.AddChild(new CollisionShape3D { Shape = new CylinderShape3D { Radius = 0.5f, Height = 2.4f }, Position = new Vector3(0, 1.2f, 0) });
                model.AddChild(body);
            }
        }
    }

    private const string CratePath = "res://assets/models/wooden_crate_01/wooden_crate_01_1k.gltf";
    private const string BarrelPath = "res://assets/models/wine_barrel_01/wine_barrel_01_1k.gltf";

    /// <summary>
    /// The tavern's furniture: a hearth on a stone plinth against the wall farthest from the way down, three tables with
    /// benches and a candle each, and barrels and crates stacked in the two free corners. Every piece blocks its cell so
    /// companions walk round it; the stairs, the cell the party arrives on and the cell before the down flight stay clear.
    /// </summary>
    /// <summary>The cells the tavern keeps clear: both stairs, the cell the party arrives on and the cell before the down flight.</summary>
    private static HashSet<GridPos> TavernKeepClear(FloorLayout layout)
        => new() { layout.UpStairs, WalkableNeighbor(layout, layout.UpStairs), layout.DownStairs, WalkableNeighbor(layout, layout.DownStairs) };

    /// <summary>
    /// Where the tavern's hearth goes: the middle of the wall farthest from the down stairs (its cell and the way out to
    /// the wall). Asked by the wall lamps too, so none hangs over the fire; null when no middle cell is free.
    /// </summary>
    private (GridPos Cell, GridPos Out)? TavernHearth(FloorLayout layout)
    {
        if (layout.Rooms.Count == 0) return null;
        var room = layout.Rooms[0];
        var keepClear = TavernKeepClear(layout);
        GridPos At(int dx, int dy) => new(room.X + dx, room.Y + dy);
        var walls = new (GridPos Cell, GridPos Out)[]
        {
            (At(0, room.H / 2), new GridPos(-1, 0)), (At(room.W - 1, room.H / 2), new GridPos(1, 0)),
            (At(room.W / 2, 0), new GridPos(0, -1)), (At(room.W / 2, room.H - 1), new GridPos(0, 1)),
        };
        var spots = walls.Where(w => layout.IsWalkable(w.Cell) && !keepClear.Contains(w.Cell) && !_propCells.Contains(w.Cell)).OrderByDescending(w => w.Cell.ManhattanDistance(layout.DownStairs)).ToList();
        return spots.Count > 0 ? spots[0] : null;
    }

    private void DressTavern(FloorLayout layout, Node3D root)
    {
        if (layout.Rooms.Count == 0) return;
        var room = layout.Rooms[0];
        var keepClear = TavernKeepClear(layout);
        GridPos At(int dx, int dy) => new(room.X + dx, room.Y + dy);
        bool Free(GridPos c) => layout.IsWalkable(c) && !keepClear.Contains(c) && !_propCells.Contains(c);

        // the hearth: the middle of the wall farthest from the down stairs
        var hearthCell = default(GridPos?);
        if (TavernHearth(layout) is { } spot)
        {
            var (cell, outward) = spot;
            var at = Surface(cell) + new Vector3(outward.X, 0, outward.Y) * (CellSize / 2f - 0.5f);
            var stone = Material("rustic_stone_wall_02", new Color(0.5f, 0.47f, 0.44f), 1f);
            Box(root, new Vector3(1.6f, 0.3f, 0.9f), at + Vector3.Up * 0.15f, stone, yaw: outward.X != 0 ? Mathf.Pi / 2f : 0f);
            var fire = Fire.Create(0.5f, 1.2f, 2.6f, 11f);
            fire.Name = "Hearth";
            root.AddChild(fire);
            fire.GlobalPosition = at + Vector3.Up * 0.3f;
            BlockCell(cell);
            hearthCell = cell;
        }

        // three tables, each with a bench along both long sides and a candle in the middle
        var plank = Material("weathered_planks", new Color(0.5f, 0.38f, 0.24f), 1.6f);
        var wax = new StandardMaterial3D { AlbedoColor = new Color(0.95f, 0.9f, 0.75f), EmissionEnabled = true, Emission = new Color(1f, 0.8f, 0.5f), EmissionEnergyMultiplier = 0.6f };
        var tables = 0;
        foreach (var cell in new[] { At(2, 1), At(2, 3), At(4, 2) }.Where(Free))
        {
            var table = new Node3D { Name = $"Table{tables++}" };
            root.AddChild(table);
            var c = Surface(cell);
            table.GlobalPosition = c;
            Box(table, new Vector3(1.6f, 0.08f, 0.8f), c + Vector3.Up * 0.82f, plank); // the top rests on legs 0.78 tall
            foreach (var (lx, lz) in new[] { (-0.72f, -0.34f), (0.72f, -0.34f), (-0.72f, 0.34f), (0.72f, 0.34f) })
                Box(table, new Vector3(0.08f, 0.78f, 0.08f), c + new Vector3(lx, 0.39f, lz), plank, collide: false);
            foreach (var side in new[] { -1f, 1f })
            {
                var bench = c + new Vector3(0, 0, side * 0.7f);
                Box(table, new Vector3(1.6f, 0.06f, 0.35f), bench + Vector3.Up * 0.45f, plank);
                foreach (var end in new[] { -0.7f, 0.7f }) Box(table, new Vector3(0.06f, 0.42f, 0.3f), bench + new Vector3(end, 0.21f, 0), plank, collide: false);
            }
            var candle = new MeshInstance3D { Mesh = new CylinderMesh { TopRadius = 0.03f, BottomRadius = 0.03f, Height = 0.12f }, MaterialOverride = wax };
            table.AddChild(candle);
            candle.GlobalPosition = c + Vector3.Up * 0.92f;
            var flame = new OmniLight3D { Name = "Candle", LightColor = new Color(1f, 0.8f, 0.5f), LightEnergy = 0.9f, OmniRange = 3f, ShadowEnabled = false };
            table.AddChild(flame);
            flame.GlobalPosition = c + Vector3.Up * 1.05f;
            BlockCell(cell);
        }

        // stores: two barrels and a crate tucked into each free corner, against both walls
        var barrels = 0;
        var crates = 0;
        foreach (var cell in new[] { At(0, room.H - 1), At(room.W - 1, 0) }.Where(Free))
        {
            var sx = cell.X == room.X ? -1f : 1f;
            var sz = cell.Y == room.Y ? -1f : 1f;
            var c = Surface(cell);
            if (Decor(root, BarrelPath, c + new Vector3(sx * 1.3f, 0, sz * 1.3f), 1.0f, sx * 0.4f, 0.45f) != null) barrels++;
            if (Decor(root, BarrelPath, c + new Vector3(sx * 1.3f, 0, sz * 0.1f), 1.0f, sz * 1.1f, 0.45f) != null) barrels++;
            if (Decor(root, CratePath, c + new Vector3(sx * 0.1f, 0, sz * 1.35f), 0.8f, sx * sz * 0.3f, 0.45f) != null) crates++;
            BlockCell(cell);
        }
        GD.Print($"[DungeonBuilder] floor {CurrentFloor}: tavern dressed: Hearth at {hearthCell?.ToString() ?? "none"}, tables={tables}, barrels={barrels}, crates={crates}");
    }

    // ---- structures: gatehouses and bandit camps ----------------------------------------------

    private void PlaceStructures(FloorLayout layout, Node3D root, int seed)
    {
        var rng = new Random(seed ^ 0x5A5A);
        var theme = CurrentTheme;
        var tile = theme?.MetersPerTile ?? 2f;
        var wallMat = Material(theme?.WallTexture ?? "", theme?.WallColor ?? new Color(0.45f, 0.42f, 0.40f), tile);
        var plankMat = Material("weathered_planks", new Color(0.55f, 0.42f, 0.28f), 1.6f);
        var darkWood = new StandardMaterial3D { AlbedoColor = new Color(0.22f, 0.15f, 0.09f), Roughness = 0.9f };
        var iron = new StandardMaterial3D { AlbedoColor = new Color(0.14f, 0.13f, 0.12f), Metallic = 0.75f, Roughness = 0.5f };
        var index = 0;
        foreach (var s in layout.Structures)
        {
            var node = new Node3D { Name = $"{s.Kind}{index++}" };
            root.AddChild(node);
            node.GlobalPosition = Surface(s.Anchor); // children are placed in world space and made relative to this
            if (s.Kind == StructureKind.Gate) BuildGate(layout, node, s, wallMat, iron);
            else if (s.Kind == StructureKind.Camp) BuildCamp(layout, node, s, rng, plankMat, darkWood);
            else BuildRuin(layout, node, s, rng, wallMat);
        }
        if (layout.Kind == LayoutKind.Mine) PlaceMineTimbers(layout, root, plankMat, darkWood);
        // rubble: the layout's mounds (bodies path around them), then loose scatter along walls and in corridors
        var rubbleRoot = new Node3D { Name = "RubbleField" };
        root.AddChild(rubbleRoot);
        foreach (var cell in layout.Rubble)
        {
            var ruin = layout.RoomAt(cell) is { } r && layout.StructureAt(r)?.Kind == StructureKind.Ruin;
            Rubble.Mound(rubbleRoot, Surface(cell), wallMat, rng, ruin ? 1.15f : 1f);
            _propCells.Add(cell);
            if (ruin && rng.Next(2) == 0)
            {
                // under a vault the crown really falls in: the cell's ceiling piece becomes the holed variant and the
                // prop hangs a dark throat over the gap; under a flat slab the old black disc stands in for the hole
                var vaulted = false;
                if (_grid != null)
                {
                    var above = new Vector3I(cell.X, layout.CeilingLayer(cell), cell.Y);
                    var item = _grid.GetCellItem(above);
                    if (item >= ItemVaultBase && item < ItemVaultBase + 3) { _grid.SetCellItem(above, item - ItemVaultBase + ItemVaultBrokenBase); vaulted = true; }
                }
                Rubble.Collapse(rubbleRoot, Surface(cell), vaulted ? CeilingAboveAt(cell) : LevelHeight - 0.2f + (Layout?.IsTall(cell) == true ? LevelHeight : 0f), wallMat, rng, vaulted);
            }
        }
        var scatterWant = layout.Kind == LayoutKind.Tavern ? 0 : 8 + rng.Next(6); // the tavern's floor is swept
        for (var attempt = 0; attempt < 200 && scatterWant > 0; attempt++)
        {
            var p = new GridPos(rng.Next(layout.Width), rng.Next(layout.Height));
            if (layout[p] != Cell.Floor || layout.IsWater(p) || layout.IsUnder(p) || layout.IsReserved(p) || p == layout.UpStairs || p == layout.DownStairs) continue;
            if (layout.Ledges.Any(l => l.Cells.Contains(p) || l.RampBottom == p || l.RampTop == p) || layout.Structures.Any(s => s.Kind == StructureKind.Camp && s.Cells.Contains(p))) continue;
            // tucked against a wall, out of the walking line
            var walls = RampDirs.Where(d => layout[p + d] is Cell.Wall).ToList();
            if (walls.Count == 0) continue;
            var d = walls[rng.Next(walls.Count)];
            Rubble.Scatter(rubbleRoot, Surface(p) + new Vector3(d.X, 0, d.Y) * 1.25f, wallMat, rng);
            scatterWant--;
        }
    }

    /// <summary>Each breach: a black throat in the back wall, jagged stone around the mouth, a sick glow inside.</summary>
    private void PlaceNestMouths(FloorLayout layout, Node3D root, int seed)
    {
        if (layout.Nests.Count == 0) return;
        var rng = new Random(seed ^ 0x4E57);
        var theme = CurrentTheme;
        var stone = Material(theme?.WallTexture ?? "", theme?.WallColor ?? new Color(0.45f, 0.42f, 0.40f), theme?.MetersPerTile ?? 2f);
        var throat = new StandardMaterial3D { AlbedoColor = new Color(0.01f, 0.01f, 0.01f), ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded };
        var index = 0;
        foreach (var nest in layout.Nests)
            for (var i = 0; i < nest.Mouths.Count; i++)
            {
                var node = new Node3D { Name = $"Nest_{index++}" };
                root.AddChild(node);
                var centre = Surface(nest.Mouths[i]);
                node.GlobalPosition = centre;
                var outward = new Vector3(nest.Outward[i].X, 0, nest.Outward[i].Y);
                var side = new Vector3(-outward.Z, 0, outward.X);
                var yaw = Yaw(side);
                // the throat: a black slab just in front of the back wall, and a ragged ring of stone around it
                Box(node, new Vector3(2.8f, 2.6f, 0.06f), centre - outward * (CellSize / 2f - 0.05f) + Vector3.Up * 1.35f, throat, collide: false, yaw: yaw);
                for (var k = 0; k < 7; k++)
                {
                    var a = k * Mathf.Tau / 7f + (float)rng.NextDouble() * 0.5f;
                    var ring = centre - outward * (CellSize / 2f - 0.25f) + side * Mathf.Cos(a) * 1.55f + Vector3.Up * (1.35f + Mathf.Sin(a) * 1.4f);
                    Box(node, new Vector3(0.35f + (float)rng.NextDouble() * 0.4f, 0.3f + (float)rng.NextDouble() * 0.4f, 0.5f), ring, stone, collide: false, yaw: yaw + ((float)rng.NextDouble() - 0.5f) * 0.8f);
                }
                Rubble.Scatter(node, centre + outward * 1.6f + side * ((float)rng.NextDouble() - 0.5f) * 1.5f, stone, rng);
                var glow = new OmniLight3D { LightColor = new Color(0.55f, 0.75f, 0.35f), LightEnergy = 0.9f, OmniRange = 5f, OmniAttenuation = 1.6f, ShadowEnabled = false };
                node.AddChild(glow);
                glow.GlobalPosition = centre - outward * 1.2f + Vector3.Up * 1.0f;
            }
    }

    /// <summary>A colonnade with a third of its columns down, extra rubble beside them, and the floor heaved (see PickBuckled).</summary>
    private void BuildRuin(FloorLayout layout, Node3D node, Structure ruin, Random rng, Material stone)
    {
        var along = new Vector3(ruin.Facing.X, 0, ruin.Facing.Y);
        var ceiling = CeilingAbove - 0.05f; // capitals meet the crown of the vault above each cell
        var fallenCount = Math.Max(1, ruin.Cells.Count / 3);
        var fallen = ruin.Cells.OrderBy(_ => rng.Next()).Take(fallenCount).ToHashSet();
        foreach (var cell in ruin.Cells)
        {
            var lie = along * (rng.Next(2) == 0 ? 1f : -1f);
            Rubble.Column(node, Surface(cell), ceiling, stone, rng, fallen.Contains(cell), lie);
            _propCells.Add(cell);
            if (fallen.Contains(cell)) Rubble.Scatter(node, Surface(cell) + new Vector3(-lie.Z, 0, lie.X) * 1.4f, stone, rng);
        }
        node.Name = $"Ruin_{ruin.Anchor.X}_{ruin.Anchor.Y}";
    }

    /// <summary>The party's rail track on this floor, or null when the floor has no line.</summary>
    public RailTrack? PartyTrack { get; private set; }
    /// <summary>The enemy's rail track (the party lane's twin), or null.</summary>
    public RailTrack? EnemyTrack { get; private set; }

    /// <summary>
    /// The mine-cart line's dressing: rails and sleepers along each lane, timber frames outside rooms, a lantern in
    /// some pockets and a RailStop marker per stop. The tunnel itself is the ordinary cell grid.
    /// </summary>
    private void PlaceRails(FloorLayout layout, Node3D root)
    {
        PartyTrack = EnemyTrack = null;
        if (layout.Rail is not { } rail) return;
        var node = new Node3D { Name = "Rails" };
        root.AddChild(node);

        // The forge theme has no metal or wood entries, so: rusty iron rails on old planks, over a gravel bed.
        var steel = RailSteel();
        var wood = RailSleeper();
        var ballast = Material("gravel_floor_02", new Color(0.36f, 0.33f, 0.3f), 1.5f);

        RailTrack Lay(IReadOnlyList<GridPos> lane, string name)
        {
            var pts = new List<Vector3>();
            foreach (var p in RailCurves.CentrelineOver(lane, xz => FloorTop + RailBed.SurfaceAt(layout, xz, CellSize), cell: CellSize))
            {
                var v = new Vector3(p.X, p.Y, p.Z);
                if (pts.Count > 0 && pts[^1].DistanceTo(v) < 0.05f) continue;
                pts.Add(v);
            }
            var track = new RailTrack { Name = name };
            node.AddChild(track);
            track.Build(pts, steel, wood, ballast: ballast);
            return track;
        }
        PartyTrack = Lay(rail.Party, "PartyTrack");
        EnemyTrack = Lay(rail.Enemy, "EnemyTrack");

        // Timber frames: two posts and a cap across the lane cell, every 2nd straight cell outside rooms. Each part is a box that
        // the rail code reads (ClearTimber takes a frame down by its boxes, the soundscape creaks at them); with the mine pack loaded
        // the box is not drawn and carries the model: a WoodPost per post, a WoodPostBeams_2 lintel across the lane, in the line's wood.
        var frames = new Node3D { Name = "Timbering" };
        node.AddChild(frames);
        foreach (var lane in new[] { rail.Party, rail.Enemy })
            for (var i = 2; i < lane.Count - 1; i += 2)
            {
                var p = lane[i];
                if (layout.RoomAt(p) != null || layout[p] == Cell.Ramp) continue;
                var along = lane[i + 1] - lane[i - 1];
                if (Math.Abs(along.X) + Math.Abs(along.Y) != 2 || (along.X != 0 && along.Y != 0)) continue; // corners get none
                var centre = Surface(p);
                var side = along.X != 0 ? new Vector3(0, 0, 1) : new Vector3(1, 0, 0);
                var yaw = along.X != 0 ? Mathf.Pi / 2f : 0f; // boxes are wide in local X across the lane
                var post = Mathf.Min(LevelHeight, 3.2f) - 0.3f;
                foreach (var sgn in new[] { -1f, 1f })
                    Dress(Box(frames, new Vector3(0.22f, post, 0.22f), centre + side * (sgn * (CellSize / 2f - 0.2f)) + Vector3.Up * (post / 2f), wood, collide: false),
                        MinePack.Paint(MinePack.Piece("WoodPost", new Vector3(0, post, 0), withChildren: false), wood));
                var cap = new Vector3(CellSize - 0.1f, 0.25f, 0.28f);
                Dress(Box(frames, cap, centre + Vector3.Up * (post + 0.12f), wood, collide: false, yaw: yaw),
                    MinePack.Paint(MinePack.Piece("WoodPostBeams_2", cap, keepAspect: false), wood));
            }
        FadeBeyond(frames);

        // Pocket lanterns: every other pocket (about 45 small lights on a full line).
        var torch = CurrentTheme?.TorchColor ?? new Color(1f, 0.85f, 0.65f);
        var lamp = new StandardMaterial3D { AlbedoColor = torch, EmissionEnabled = true, Emission = torch, EmissionEnergyMultiplier = 2f };
        for (var i = 0; i < rail.Pockets.Count; i += 2)
        {
            var at = Surface(rail.Pockets[i]) + Vector3.Up * 1.5f;
            var light = new OmniLight3D
            {
                LightColor = torch, LightEnergy = 0.8f, OmniRange = 6f, OmniAttenuation = 1.3f, ShadowEnabled = false, Name = $"RailLamp{i}",
                DistanceFadeEnabled = true, DistanceFadeBegin = RailDressingRange - RailDressingFade, DistanceFadeLength = 2f * RailDressingFade,
            };
            node.AddChild(light);
            light.GlobalPosition = at;
            if (MinePack.Piece("PostLight_1", new Vector3(0, 0.36f, 0), keepRotation: true) is { } lantern)
            {
                lantern.Name = $"RailLantern{i}";
                node.AddChild(lantern);
                lantern.GlobalPosition = at - Vector3.Up * 0.18f; // its middle where the box's was
                FadeBeyond(lantern);
            }
            else
            {
                var box = Box(node, new Vector3(0.14f, 0.2f, 0.14f), at, lamp, collide: false);
                box.Name = $"RailLantern{i}"; // the dark stretch finds its lanterns by pocket index, the pack's or this box
                FadeBeyond(box);
            }
        }

        for (var i = 0; i < rail.Stops.Count; i++)
        {
            var plat = rail.Stops[i].Platform;
            if (plat.Count == 0) continue;
            var marker = new Node3D { Name = $"RailStop{i}" };
            root.AddChild(marker);
            marker.GlobalPosition = Surface(plat[plat.Count / 2]);
        }
    }

    /// <summary>The rails' iron: Poly Haven's rusty_metal_02, metallic (the main line, the spur and the crossovers).</summary>
    public static StandardMaterial3D RailSteel()
    {
        var steel = Material("rusty_metal_02", new Color(0.42f, 0.36f, 0.32f), 1f);
        steel.Metallic = 0.8f;
        return steel;
    }

    /// <summary>The sleepers' wood: Poly Haven's old_planks_02.</summary>
    public static StandardMaterial3D RailSleeper() => Material("old_planks_02", new Color(0.42f, 0.32f, 0.22f), 1f);

    /// <summary>A visibility range that starts this far out: the box is never drawn.</summary>
    const float NeverDrawn = 1e7f;

    /// <summary>
    /// How far the rail dressing (timber frames, pocket lanterns and their lamps) is drawn: it fades out from
    /// <see cref="RailDressingFade"/> short of it to as far past (the meshes' Self fade is that margin either side of the end;
    /// the lamps' distance fade runs over the same 35 to 45 m). The floor's fog (exponential, 0.03 to 0.04 a metre on the
    /// forge themes) has taken 65 to 85% of anything that far off, well past the torch's 16 m and any lamp's 6 m, so a seated
    /// rider looking down the longest straight (about 80 m on floor 12) sees the far frames dim into the murk rather than pop.
    /// </summary>
    const float RailDressingRange = 40f, RailDressingFade = 5f;

    /// <summary>Every mesh under <paramref name="node"/> (itself included) fades out <see cref="RailDressingRange"/> off, over <see cref="RailDressingFade"/> either side; a box drawn by its model stays hidden.</summary>
    private static void FadeBeyond(Node node)
    {
        if (node is GeometryInstance3D g && g.VisibilityRangeBegin < NeverDrawn)
        {
            g.VisibilityRangeEnd = RailDressingRange;
            g.VisibilityRangeEndMargin = RailDressingFade;
            g.VisibilityRangeFadeMode = GeometryInstance3D.VisibilityRangeFadeModeEnum.Self;
        }
        foreach (var child in node.GetChildren()) FadeBeyond(child);
    }

    /// <summary>
    /// A box the rail code still reads, dressed with <paramref name="model"/> (null: the box stays as it is): the box is kept with its
    /// size and transform but not drawn, and the model hangs under it standing on the box's bottom, so hiding the box hides both.
    /// A model that cannot be hung (the box is not a BoxMesh) is freed: it is off-tree, and would otherwise be orphaned.
    /// </summary>
    private static void Dress(MeshInstance3D box, Node3D? model)
    {
        if (model == null) return;
        if (box.Mesh is not BoxMesh mesh) { model.Free(); return; }
        box.VisibilityRangeBegin = NeverDrawn; // culled at every distance (a layer mask of 0 upsets the renderer's light pairing)
        box.CastShadow = GeometryInstance3D.ShadowCastingSetting.Off;
        box.AddChild(model);
        model.Position = new Vector3(0, -mesh.Size.Y / 2f, 0);
    }

    private static MeshInstance3D Box(Node3D parent, Vector3 size, Vector3 position, Material material, bool collide = true, float yaw = 0f, float roll = 0f)
    {
        var mi = new MeshInstance3D { Mesh = new BoxMesh { Size = size }, MaterialOverride = material, Position = position - parent.GlobalPosition };
        mi.RotateY(yaw);
        if (roll != 0f) mi.RotateZ(roll);
        parent.AddChild(mi);
        if (collide)
        {
            var body = new StaticBody3D { CollisionLayer = 1, CollisionMask = 0 };
            body.AddChild(new CollisionShape3D { Shape = new BoxShape3D { Size = size } });
            mi.AddChild(body);
        }
        return mi;
    }

    /// <summary>A glTF model scaled so its tallest side is <paramref name="size"/> metres, standing on its base at <paramref name="position"/>.</summary>
    /// <summary>Burning floor patches (Burning floors): a hazard prop on each fire cell, which paths treat as solid.</summary>
    private void PlaceFires(FloorLayout layout, Node3D root, int floor)
    {
        if (layout.Fires.Count == 0) return;
        var node = new Node3D { Name = "Fires" };
        root.AddChild(node);
        var i = 0;
        foreach (var cell in layout.Fires.OrderBy(f => f.Y).ThenBy(f => f.X))
        {
            var fire = new FloorFire { Floor = floor, Name = $"FloorFire{i++}" };
            node.AddChild(fire);
            fire.GlobalPosition = Surface(cell);
            _propCells.Add(cell);
        }
    }

    /// <summary>
    /// Timber sets across a mine's galleries: two posts against the long walls and a cap beam over them every third
    /// cell, decorative only (no collision, so nothing snags on them), never where a passage comes in.
    /// </summary>
    private void PlaceMineTimbers(FloorLayout layout, Node3D root, Material plank, Material darkWood)
    {
        var node = new Node3D { Name = "Timbers" };
        root.AddChild(node);
        var post = new BoxMesh { Size = new Vector3(0.32f, 3.7f, 0.32f) };
        var sets = 0;
        foreach (var room in layout.Rooms)
        {
            var width = Math.Min(room.W, room.H);
            var length = Math.Max(room.W, room.H);
            // ground level only: a beam in an upper gallery would be a step onto the tops of the walls
            if (width > 3 || length < 6 || room == layout.BossArena || (layout.SafeRoom >= 0 && room == layout.Rooms[layout.SafeRoom]) || layout.LevelOf(room.Center) != 0) continue;
            var along = room.W >= room.H; // the long axis runs in x
            var span = width * CellSize;
            var beam = new BoxMesh { Size = new Vector3(along ? 0.34f : span, 0.34f, along ? span : 0.34f) };
            for (var k = 1; k < length; k += 3)
            {
                // the cells the set stands in, and the wall cells beyond each post: an opening there means a doorway
                var a = along ? new GridPos(room.X + k, room.Y) : new GridPos(room.X, room.Y + k);
                var b = along ? new GridPos(room.X + k, room.Bottom) : new GridPos(room.Right, room.Y + k);
                var wallA = along ? new GridPos(a.X, a.Y - 1) : new GridPos(a.X - 1, a.Y);
                var wallB = along ? new GridPos(b.X, b.Y + 1) : new GridPos(b.X + 1, b.Y);
                if (layout[a] != Cell.Floor || layout[b] != Cell.Floor || layout.IsWalkable(wallA) || layout.IsWalkable(wallB)) continue;
                if (layout.IsWater(a) || layout.IsWater(b) || layout.IsUnder(a) || layout.LevelOf(a) != layout.LevelOf(b)) continue;
                if (layout.Ramps.ContainsKey(a) || layout.Ramps.ContainsKey(b)) continue;
                var floorA = Surface(a);
                var floorB = Surface(b);
                var inset = CellSize / 2f - 0.2f;
                var pa = floorA + (along ? new Vector3(0, 0, -inset) : new Vector3(-inset, 0, 0));
                var pb = floorB + (along ? new Vector3(0, 0, inset) : new Vector3(inset, 0, 0));
                foreach (var p in new[] { pa, pb })
                {
                    var m = new MeshInstance3D { Mesh = post, MaterialOverride = darkWood };
                    node.AddChild(m);
                    m.GlobalPosition = p + Vector3.Up * 1.85f;
                }
                var cap = new MeshInstance3D { Mesh = beam, MaterialOverride = plank };
                node.AddChild(cap);
                cap.GlobalPosition = (pa + pb) / 2f + Vector3.Up * 3.55f;
                sets++;
            }
        }
        if (sets == 0) node.QueueFree();
    }

    private static Node3D? Decor(Node3D parent, string path, Vector3 position, float size, float yaw, float collisionRadius = 0f)
    {
        if (!ResourceLoader.Exists(path)) return null;
        var model = GD.Load<PackedScene>(path).Instantiate<Node3D>();
        parent.AddChild(model);
        var aabb = new Aabb();
        var first = true;
        foreach (var mi in Core.AnimatedModel.Meshes(model)) { var box = mi.GetAabb().Abs(); aabb = first ? box : aabb.Merge(box); first = false; }
        var longest = Math.Max(0.05f, Math.Max(aabb.Size.X, Math.Max(aabb.Size.Y, aabb.Size.Z)));
        var scale = size / longest;
        model.Scale = Vector3.One * scale;
        model.Position = position - parent.GlobalPosition + new Vector3(-aabb.GetCenter().X * scale, -aabb.Position.Y * scale, -aabb.GetCenter().Z * scale);
        model.RotateY(yaw);
        if (collisionRadius > 0f)
        {
            var body = new StaticBody3D { CollisionLayer = 1, CollisionMask = 0 };
            body.AddChild(new CollisionShape3D { Shape = new CylinderShape3D { Radius = collisionRadius, Height = aabb.Size.Y * scale }, Position = new Vector3(0, aabb.Size.Y * scale / 2f, 0) });
            body.Position = position - parent.GlobalPosition;
            parent.AddChild(body);
        }
        return model;
    }

    /// <summary>The wall itself is grid cubes; this adds the arch, a raised portcullis and four braziers at the opening.</summary>
    private void BuildGate(FloorLayout layout, Node3D node, Structure gate, Material wallMat, Material iron)
    {
        var centre = Surface(gate.Anchor);
        var facing = new Vector3(gate.Facing.X, 0, gate.Facing.Y);  // through the opening
        var side = new Vector3(-facing.Z, 0, facing.X);            // along the wall
        var yaw = Yaw(side);                      // BoxMesh X axis onto the wall line
        const float thickness = 1.2f;
        // jambs narrow the opening to three metres; the lintel closes the top
        Box(node, new Vector3(0.5f, 3.1f, thickness), centre + side * (CellSize / 2f - 0.25f) + Vector3.Up * 1.55f, wallMat, yaw: yaw);
        Box(node, new Vector3(0.5f, 3.1f, thickness), centre - side * (CellSize / 2f - 0.25f) + Vector3.Up * 1.55f, wallMat, yaw: yaw);
        Box(node, new Vector3(CellSize + 0.2f, 0.9f, thickness), centre + Vector3.Up * 3.55f, wallMat, yaw: yaw);
        Box(node, new Vector3(1.0f, 0.5f, thickness + 0.3f), centre + Vector3.Up * 3.35f, wallMat, collide: false, yaw: yaw); // keystone
        // a portcullis, winched up: bars hang from the lintel to head height
        for (var i = -3; i <= 3; i++)
        {
            var bar = new MeshInstance3D { Mesh = new CylinderMesh { TopRadius = 0.05f, BottomRadius = 0.05f, Height = 1.5f }, MaterialOverride = iron };
            node.AddChild(bar);
            bar.GlobalPosition = centre + side * (i * 0.42f) + Vector3.Up * 3.25f;
        }
        for (var j = 0; j < 2; j++)
            Box(node, new Vector3(3.0f, 0.08f, 0.08f), centre + Vector3.Up * (2.65f + j * 0.7f), iron, collide: false, yaw: yaw);
        foreach (var f in new[] { 1f, -1f })
            foreach (var sd in new[] { 1f, -1f })
            {
                var brazier = new Brazier { Name = $"Brazier{(f > 0 ? "F" : "B")}{(sd > 0 ? "L" : "R")}" };
                node.AddChild(brazier);
                brazier.GlobalPosition = centre + facing * (f * 2.6f) + side * (sd * 1.35f);
            }
        node.Name = $"Gate_{gate.Anchor.X}_{gate.Anchor.Y}";
    }

    /// <summary>A dilapidated plank hut on the hut's blocked edges, its roof, a campfire, seats, a torch and bedding inside.</summary>
    private void BuildCamp(FloorLayout layout, Node3D node, Structure camp, Random rng, Material plankMat, Material darkWood)
    {
        var door = camp.Openings[0];
        var xs = camp.Cells.Select(c => c.X).ToList();
        var ys = camp.Cells.Select(c => c.Y).ToList();
        var hut = new Room(xs.Min(), ys.Min(), xs.Max() - xs.Min() + 1, ys.Max() - ys.Min() + 1);
        var level = layout.LevelOf(camp.Cells[0]) * LevelHeight + FloorTop;
        // walls: one panel per blocked edge around the hut, leaning and uneven; broken ones are knee-high with stubs
        foreach (var c in camp.Cells)
            foreach (var d in RampDirs)
            {
                var n = c + d;
                if (camp.Cells.Contains(n) || !layout.IsEdgeBlocked(c, n)) continue;
                var mid = (Surface(c) + Surface(n)) / 2f;
                var broken = camp.Broken.Contains(FloorLayout.Edge(c, n));
                var along = d.X != 0 ? Mathf.Pi / 2f : 0f;
                var height = broken ? 1.0f + (float)rng.NextDouble() * 0.4f : 2.5f + (float)rng.NextDouble() * 0.7f;
                var lean = ((float)rng.NextDouble() - 0.5f) * 0.09f;
                Box(node, new Vector3(CellSize - 0.1f, height, 0.16f), mid with { Y = level + height / 2f }, plankMat, yaw: along, roll: lean);
                if (broken)
                    for (var k = 0; k < 2; k++)
                    {
                        var offset = (k == 0 ? -1f : 1f) * (CellSize / 2f - 0.35f);
                        var stub = mid + (d.X != 0 ? new Vector3(0, 0, offset) : new Vector3(offset, 0, 0));
                        Box(node, new Vector3(0.25f, 1.4f + (float)rng.NextDouble() * 0.8f, 0.12f), stub with { Y = level + 0.9f }, plankMat, collide: false, yaw: along, roll: ((float)rng.NextDouble() - 0.5f) * 0.5f);
                    }
            }
        // corner posts and the door lintel
        foreach (var (cx, cy) in new[] { (hut.X, hut.Y), (hut.Right + 1, hut.Y), (hut.X, hut.Bottom + 1), (hut.Right + 1, hut.Bottom + 1) })
        {
            var corner = CellToWorld(new GridPos(cx, cy)) - new Vector3(CellSize / 2f, 0, CellSize / 2f);
            var post = new MeshInstance3D { Mesh = new CylinderMesh { TopRadius = 0.11f, BottomRadius = 0.13f, Height = 3.3f }, MaterialOverride = darkWood };
            node.AddChild(post);
            post.GlobalPosition = corner with { Y = level + 1.65f };
        }
        var doorMid = (Surface(door) + Surface(camp.Anchor)) / 2f;
        var doorAlong = camp.Facing.X != 0 ? Mathf.Pi / 2f : 0f;
        Box(node, new Vector3(CellSize - 0.1f, 0.25f, 0.18f), doorMid with { Y = level + 2.75f }, plankMat, collide: false, yaw: doorAlong);
        // roof: two slabs, one corner missing, both sagging a little
        var roofCentre = new Vector3((hut.X + hut.W / 2f) * CellSize, level + 3.15f, (hut.Y + hut.H / 2f) * CellSize);
        var w = hut.W * CellSize + 0.5f;
        var h = hut.H * CellSize + 0.5f;
        Box(node, new Vector3(w * 0.62f, 0.14f, h), roofCentre + new Vector3(-w * 0.19f, 0, 0), plankMat, collide: false, roll: 0.03f);
        Box(node, new Vector3(w * 0.38f, 0.14f, h * 0.55f), roofCentre + new Vector3(w * 0.31f, -0.05f, -h * 0.225f), plankMat, collide: false, roll: -0.04f);
        // inside: bedding and stores; outside: the fire, two log seats and a torch by the door
        var interior = camp.Cells.Where(c => c != door).ToList();
        if (interior.Count == 0) interior.Add(door);
        var bedCell = interior[rng.Next(interior.Count)];
        Decor(node, "res://assets/models/kaykit_dungeon/bed_floor.gltf.glb", Surface(bedCell) + new Vector3(1.1f, 0.02f, -1.0f), 2.0f, rng.Next(4) * Mathf.Pi / 2f);
        if (interior.Count > 1)
            Decor(node, "res://assets/models/kaykit_dungeon/bed_floor.gltf.glb", Surface(interior[(interior.IndexOf(bedCell) + 1) % interior.Count]) + new Vector3(-1.1f, 0.02f, 1.0f), 2.0f, rng.Next(4) * Mathf.Pi / 2f);
        Decor(node, "res://assets/models/wooden_crate_01/wooden_crate_01_1k.gltf", Surface(door) + new Vector3(-1.3f, 0, 1.2f), 0.8f, (float)rng.NextDouble(), 0.5f);
        Decor(node, "res://assets/models/wine_barrel_01/wine_barrel_01_1k.gltf", Surface(door) + new Vector3(1.3f, 0, 1.25f), 1.0f, (float)rng.NextDouble(), 0.45f);
        var lantern = Decor(node, "res://assets/models/wooden_lantern_01/wooden_lantern_01_1k.gltf", roofCentre + new Vector3(0, -0.9f, 0), 0.45f, 0f);
        if (lantern != null)
        {
            var glow = new OmniLight3D { LightColor = new Color(1f, 0.8f, 0.55f), LightEnergy = 1.2f, OmniRange = 7f, ShadowEnabled = false };
            node.AddChild(glow);
            glow.GlobalPosition = roofCentre + new Vector3(0, -1.0f, 0);
        }

        var fireAt = Surface(camp.Anchor);
        var pit = Decor(node, "res://assets/models/stone_fire_pit/stone_fire_pit_1k.gltf", fireAt, 1.6f, (float)rng.NextDouble() * Mathf.Tau);
        var fire = Fire.Create(0.45f, 1.1f, 2.6f, 11f);
        fire.Name = "Campfire";
        node.AddChild(fire);
        fire.GlobalPosition = fireAt + Vector3.Up * (pit != null ? 0.32f : 0.1f);
        var ring = new StaticBody3D { CollisionLayer = 1, CollisionMask = 0 };
        ring.AddChild(new CollisionShape3D { Shape = new CylinderShape3D { Radius = 0.75f, Height = 1.0f }, Position = new Vector3(0, 0.5f, 0) });
        node.AddChild(ring);
        ring.GlobalPosition = fireAt;
        _propCells.Add(camp.Anchor);
        var facing = new Vector3(camp.Facing.X, 0, camp.Facing.Y);
        var sideways = new Vector3(-facing.Z, 0, facing.X);
        foreach (var sd in new[] { 1f, -1f })
        {
            var log = new MeshInstance3D { Mesh = new CylinderMesh { TopRadius = 0.22f, BottomRadius = 0.22f, Height = 1.3f }, MaterialOverride = darkWood };
            node.AddChild(log);
            log.GlobalPosition = fireAt + sideways * (sd * 1.35f) + Vector3.Up * 0.22f;
            log.RotateX(Mathf.Pi / 2f);
            log.RotateY(Mathf.Atan2(facing.X, facing.Z));
        }
        var torchAt = Surface(door) + sideways * 1.6f + facing * 1.4f;
        var pole = new MeshInstance3D { Mesh = new CylinderMesh { TopRadius = 0.05f, BottomRadius = 0.07f, Height = 1.7f }, MaterialOverride = darkWood };
        node.AddChild(pole);
        pole.GlobalPosition = torchAt + Vector3.Up * 0.85f;
        var torch = Fire.Create(0.14f, 0.5f, 1.3f, 6f);
        torch.Name = "Torch";
        node.AddChild(torch);
        torch.GlobalPosition = torchAt + Vector3.Up * 1.75f;
        node.Name = $"Camp_{camp.Anchor.X}_{camp.Anchor.Y}";
    }

    private void PlaceKey(Node3D root, ItemCatalog cat, GridPos cell, int keyIndex)
    {
        if (!cat.TryBase("item.iron_key", out _)) return;
        var drop = _lootScene.Instantiate<LootDrop>();
        drop.Item = cat.Create("item.iron_key", 1, Rng.StableGuid(Rng.Mix((ulong)Rng.FloorSeed(GameSeed, CurrentFloor)) ^ (ulong)(keyIndex + 1) * 0x9E37UL));
        drop.KeyIndex = keyIndex;
        drop.Name = $"Key{keyIndex}";
        root.AddChild(drop);
        drop.GlobalPosition = Surface(cell) + Vector3.Up * 0.3f;
    }
}
