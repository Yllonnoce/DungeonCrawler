using DungeonCrawler.Core;
using DungeonCrawler.Dungeon;
using DungeonCrawler.Dungeon.Generation;
using DungeonCrawler.Enemies;
using Godot;

namespace DungeonCrawler.Adventure;

/// <summary>
/// The boss's reinforcements on one floor. After a grace period the pressure starts: portals tear open in explored
/// rooms behind the party and let a few creatures through, more often the longer the party stays (pacing in
/// <see cref="PortalRules"/>). Descending ends it; a slain tier boss silences the whole tier. Time under pressure is
/// saved with the floor so a quick load does not reset it.
/// </summary>
public partial class PortalSpawner : Node
{
    public static PortalSpawner? Instance { get; private set; }
    /// <summary>What the HUD appends while reinforcements are loose (hordes own the objective line when they are).</summary>
    public static string HudSuffix => Instance is { Alive: > 0 } p ? $"   Reinforcements: {p.Alive} hunting you" : "";

    /// <summary>Seconds the party has spent on this floor with the pressure running (grace included).</summary>
    public float PressureSeconds { get; private set; }
    public int Waves { get; private set; }
    public int Alive => _alive.Count(e => IsInstanceValid(e) && e.IsAlive);
    public bool Silenced { get; private set; }
    public string SilencedWhy { get; private set; } = "";
    public float Intensity { get; private set; } = 1f;
    public int LastPortalRoom { get; private set; } = -1;

    private FloorLayout _layout = null!;
    private int _floor;
    private Random _rng = new();
    private float _timer;
    private float _silenceCheck;
    private float _hudTimer;
    private bool _announced;
    private readonly List<Enemy> _alive = new();
    private readonly List<string> _enemyIds = new();

    /// <summary>A portal still letting creatures through: the floor-wide one (<see cref="Stop"/> −1) or one of a siege wave's (plan 16).</summary>
    private sealed class PendingPortal
    {
        public Vector3 At;
        public int Count;
        public float Timer;
        /// <summary>The sieged stop this portal belongs to, or −1 for a floor-wide portal.</summary>
        public int Stop = -1;
        public int Wave;
    }
    // the portals open now, each streaming its own creatures (a siege wave opens several at once)
    private readonly List<PendingPortal> _pending = new();
    /// <summary>Creatures still to come through every open portal.</summary>
    private int PendingCount { get { var n = 0; foreach (var p in _pending) n += p.Count; return n; } }

    public void Setup(FloorLayout layout, int floor, IReadOnlyList<string> enemyIds, int seed, float pressureSeconds, int waves)
    {
        Instance = this;
        Name = "Portals";
        _layout = layout;
        _floor = floor;
        _enemyIds.AddRange(enemyIds);
        _rng = new Random(seed ^ 0x7047A1);
        PressureSeconds = pressureSeconds;
        Waves = waves;
        Intensity = Settings.Reinforcements;
        _timer = 0f;
        RefreshSilence();
    }

    public override void _ExitTree() { if (Instance == this) Instance = null; }

    public void Restore(float pressureSeconds, int waves) { PressureSeconds = Math.Max(PressureSeconds, pressureSeconds); Waves = Math.Max(Waves, waves); }

    /// <summary>Skip the grace and open the next portal within a second (tests).</summary>
    public void Hurry() { PressureSeconds = Math.Max(PressureSeconds, PortalRules.Grace(Intensity, Run.ClauseRules.Active.ExpeditedRank) + 1f); _timer = 0.5f; }

    /// <summary>Re-read everything that can silence the reinforcements: the setting, a debug flag, a dead tier boss, no creatures to send.</summary>
    public void RefreshSilence()
    {
        Intensity = Settings.Reinforcements;
        (Silenced, SilencedWhy) = Silence(rosterCounts: true);
    }

    /// <summary>
    /// Every silence, in order: the setting, --no-portals, an empty roster (when <paramref name="rosterCounts"/>: the stop siege has its
    /// own roster, plan 16 Ruling 5), a dead tier boss, an active ritual, this floor's portal generator broken. One list for both modes, so a silence added here reaches both.
    /// </summary>
    private (bool Silent, string Why) Silence(bool rosterCounts)
    {
        var bossFloor = PortalRules.BossFloorFor(_floor);
        var bossDead = (Game.Instance?.Floors.TryGetValue(bossFloor, out var s) == true && s.BossDefeated) || (bossFloor == _floor && Main.Instance?.BossDefeatedThisFloor == true);
        return !PortalRules.Enabled(Intensity) ? (true, "reinforcements are off in Settings")
            : DebugTools.Instance?.NoPortals == true ? (true, "--no-portals")
            : rosterCounts && _enemyIds.Count == 0 ? (true, "no creatures in the roster")
            : bossDead ? (true, $"the boss of floor {bossFloor} is dead")
            : Objectives.ObjectiveController.Instance is Objectives.RitualController { Active: true } ? (true, "the ritual's breaches are enough")
            : Generator is { Completed: true } ? (true, "the generator is broken")
            : (false, "");
    }

    /// <summary>This floor's portal generator objective, broken or running; null on any other floor.</summary>
    private Objectives.PortalGeneratorController? Generator
        => Objectives.ObjectiveController.Instance is Objectives.PortalGeneratorController g && IsInstanceValid(g) && g.Floor == _floor ? g : null;

    /// <summary>The regulators still holding while this floor's portal generator runs (it quickens the portals); null when none runs.</summary>
    private int? GeneratorHolding => Generator is { Running: true } g ? g.Holding : null;

    public override void _PhysicsProcess(double delta)
    {
        if (Net.NetSession.IsClient) return;
        var dt = (float)delta;
        _silenceCheck -= dt;
        if (_silenceCheck <= 0f) { _silenceCheck = 2f; RefreshSilence(); CheckSiegeSilence(); }
        var main = Main.Instance;
        if (main == null || !main.InGame || main.Builder.Layout != _layout) return;
        _alive.RemoveAll(e => !IsInstanceValid(e) || !e.IsAlive);
        TickSpawns(dt, main);
        TickHud(dt);
        TickSiege(dt, main); // plan 16: the stop siege's waves and the stragglers of an ended one
        if (Silenced || SiegeStop >= 1) return; // a siege pauses the floor-wide pressure (spec Ruling 6): its clock and timer keep their values
        PressureSeconds += dt;
        var holding = GeneratorHolding;
        var grace = PortalRules.Paced(PortalRules.Grace(Intensity, Run.ClauseRules.Active.ExpeditedRank), 0f, holding).Grace; // Expedited Delivery: 45 s, and the ramp halves per rank; a running generator: 30 s at most
        if (PressureSeconds < grace) return;
        _timer -= dt;
        if (_timer > 0f) return;
        if (_alive.Count + PendingCount >= PortalRules.MaxAliveFor(Intensity)) { _timer = 5f; return; } // a siege's stragglers count (Ruling 4)
        var party = main.Party.Active.Where(a => !a.Downed).Select(a => DungeonBuilder.WorldToCell(a.GlobalPosition)).ToList();
        if (main.Exploration == null || party.Count == 0) { _timer = 5f; return; }
        var site = PortalRules.ChooseSite(_layout, main.Exploration.Seen, party, _rng);
        if (site == null) { _timer = 5f; return; }
        _timer = PortalRules.Paced(grace, PortalRules.Interval(PressureSeconds - grace, Intensity, Run.ClauseRules.Active.ExpeditedRank), holding).Interval; // a running generator: quicker, the more regulators hold
        Open(site.Value.Room, site.Value.Cell, PortalRules.GroupSize(PressureSeconds - grace, Intensity, _rng), main);
    }

    private void Open(Room room, GridPos cell, int count, Main main)
    {
        Waves++;
        LastPortalRoom = _layout.Rooms.IndexOf(room);
        var at = main.Builder.Surface(cell) + Vector3.Up * 0.05f;
        _pending.Add(new PendingPortal { At = at, Count = count, Timer = 1.1f });
        var boss = Game.Instance.Adventure.Campaign?.Antagonist.Name;
        if (!_announced)
        {
            _announced = true;
            if (AdventureDirector.Instance?.Taunt(Objectives.TauntTrigger.Reinforcements, urgent: true) != true)
                EventBus.Instance.RaiseNarration(string.IsNullOrWhiteSpace(boss) ? "The dungeon's master sends reinforcements. Push deeper; they will keep coming." : $"{boss} sends reinforcements. Push deeper; they will keep coming.", null);
        }
        else EventBus.Instance.Log("A portal tears open behind you.");
        EventBus.Instance.RaisePortalOpened(at);
        ShowPortal(at);
        GD.Print($"[portal] floor {_floor} wave {Waves}: {count} creature{(count == 1 ? "" : "s")} in room {LastPortalRoom} after {PressureSeconds:0} s (next in {_timer:0} s)");
    }

    /// <summary>Every open portal lets one creature through each 0.45 s (the first 1.1 s after it opens), each portal on its own clock.</summary>
    private void TickSpawns(float dt, Main main)
    {
        for (var i = 0; i < _pending.Count; i++)
        {
            var p = _pending[i];
            p.Timer -= dt;
            if (p.Timer > 0f) continue;
            p.Timer = 0.45f;
            p.Count--;
            var jitter = new Vector3((float)(_rng.NextDouble() - 0.5) * 1.2f, 0.15f, (float)(_rng.NextDouble() - 0.5) * 1.2f);
            var id = p.Stop >= 1 ? SiegePick(p) : _enemyIds[_rng.Next(_enemyIds.Count)];
            if (main.Builder.SpawnEnemy(id, p.At + jitter, _floor) is not { } e) { p.Count = 0; continue; }
            e.IsReinforcement = true;
            e.RunBoost = 1.15f;
            e.ForceAggro();
            _alive.Add(e);
            if (p.Stop >= 1) SiegeCreature(e, p);
        }
        _pending.RemoveAll(p => p.Count <= 0);
    }

    private void TickHud(float dt)
    {
        _hudTimer -= dt;
        if (_hudTimer > 0f) return;
        _hudTimer = 0.5f;
        var text = HudSuffix;
        if (text == _lastHud) return;
        _lastHud = text;
        AdventureDirector.Instance?.RefreshObjective();
    }
    private string _lastHud = "";

    /// <summary>The rift itself: a glowing ring, a violet light and a spray of sparks that fade after a few seconds. Clients show it on the server's word.</summary>
    public void ShowPortal(Vector3 at)
        => BuildPortal(at, new Color(0.55f, 0.2f, 0.9f), new Color(0.6f, 0.25f, 1f), new Color(0.65f, 0.3f, 1f), new Color(0.8f, 0.5f, 1f, 0.7f), 4.0f, flicker: false);

    /// <summary>
    /// A rift of another colour, held <paramref name="holdSeconds"/> between opening and closing, its light flickering so it never reads
    /// as the villain's steady violet (the portal generator's wild portals). Returns the portal's root, so its owner can close it early.
    /// </summary>
    public Node3D ShowPortal(Vector3 at, Color color, float holdSeconds)
        => BuildPortal(at, color, color.Lightened(0.1f), color, new Color(color.Lightened(0.4f), 0.7f), Math.Max(0f, holdSeconds), flicker: true);

    private Node3D BuildPortal(Vector3 at, Color albedo, Color emission, Color lightColor, Color sparkColor, float holdSeconds, bool flicker)
    {
        var parent = GetParent();
        var root = new Node3D { Name = $"Portal{Waves}" };
        parent.AddChild(root);
        root.GlobalPosition = at + Vector3.Up * 1.1f;
        var ring = new MeshInstance3D
        {
            Mesh = new TorusMesh { InnerRadius = 0.75f, OuterRadius = 1.0f },
            MaterialOverride = new StandardMaterial3D { AlbedoColor = albedo, EmissionEnabled = true, Emission = emission, EmissionEnergyMultiplier = 3f, ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded },
            RotationDegrees = new Vector3(90f, 0, 0),
        };
        root.AddChild(ring);
        var light = new OmniLight3D { LightColor = lightColor, LightEnergy = 3.5f, OmniRange = 7f, ShadowEnabled = false };
        root.AddChild(light);
        if (flicker)
        {   // an unsteady sputter, never a pulse: uneven steps between dim and bright, round and round until the portal goes
            var sputter = light.CreateTween().SetLoops();
            foreach (var (energy, seconds) in new[] { (1.4f, 0.07f), (4.2f, 0.11f), (2.2f, 0.05f), (3.8f, 0.16f), (0.9f, 0.06f), (3.5f, 0.21f) })
                sputter.TweenProperty(light, "light_energy", energy, seconds);
        }
        var sparks = new GpuParticles3D
        {
            Amount = 70, Lifetime = 1.2, Emitting = true,
            ProcessMaterial = new ParticleProcessMaterial { Direction = Vector3.Up, Spread = 180f, InitialVelocityMin = 0.5f, InitialVelocityMax = 2.5f, Gravity = Vector3.Zero, ScaleMin = 0.12f, ScaleMax = 0.35f, EmissionShape = ParticleProcessMaterial.EmissionShapeEnum.Ring, EmissionRingRadius = 0.9f, EmissionRingInnerRadius = 0.6f, EmissionRingHeight = 0.1f, EmissionRingAxis = Vector3.Up },
            DrawPass1 = new QuadMesh { Size = new Vector2(0.3f, 0.3f) },
            MaterialOverride = new StandardMaterial3D { AlbedoColor = sparkColor, AlbedoTexture = Dungeon.Props.Fire.Puff(), Transparency = BaseMaterial3D.TransparencyEnum.Alpha, BillboardMode = BaseMaterial3D.BillboardModeEnum.Particles, ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded },
        };
        root.AddChild(sparks);
        Audio.Synth.PlayAt(parent, Audio.Synth.Rumble(), at + Vector3.Up, -4f);
        root.Scale = Vector3.One * 0.05f;
        var tween = root.CreateTween();
        tween.TweenProperty(root, "scale", Vector3.One, 0.6f).SetTrans(Tween.TransitionType.Back).SetEase(Tween.EaseType.Out);
        tween.TweenInterval(holdSeconds);
        tween.TweenProperty(root, "scale", Vector3.One * 0.05f, 0.7f).SetTrans(Tween.TransitionType.Sine).SetEase(Tween.EaseType.In);
        tween.TweenCallback(Callable.From(() => { if (IsInstanceValid(root)) root.QueueFree(); }));
        return root;
    }
}
