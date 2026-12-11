using DungeonCrawler.Audio;
using DungeonCrawler.Characters;
using DungeonCrawler.Combat;
using DungeonCrawler.Combat.Fx;
using DungeonCrawler.Core;
using DungeonCrawler.Dungeon;
using DungeonCrawler.Dungeon.Generation;
using DungeonCrawler.Enemies.Ai;
using DungeonCrawler.Enemies.Collectives;
using DungeonCrawler.Items;
using DungeonCrawler.Party;
using Godot;

namespace DungeonCrawler.Enemies;

/// <summary>An enemy driven by a small FSM, built from an EnemyProfile scaled to its floor.</summary>
public partial class Enemy : CharacterBody3D, ICombatTarget, IHazardVictim
{
    /// <summary>Set before adding to the tree.</summary>
    public EnemyProfile Profile { get; set; } = new();
    public int Floor { get; set; } = 1;
    public int SpawnIndex { get; set; } = -1;
    /// <summary>Network identity, identical on every peer: the spawn index for planned enemies, 100000 for the boss, 200000+ for summoned/horde/wave ones in spawn order.</summary>
    public int NetId { get; set; } = -1;
    public const int BossNetId = 100000;
    public const int DynamicNetIdBase = 200000;
    /// <summary>How much keener than their data enemies are: sight range and how far they will chase.</summary>
    public const float BaseAggression = 1.4f;
    /// <summary>How far creatures notice: the base times the Loud curse's factor (fortune).</summary>
    public static float Aggression => BaseAggression * Adventure.Fortune.FortuneRules.DetectFactor(Game.Instance?.Adventure);
    /// <summary>A fight wakes every unaware enemy within this many metres, whatever its kind.</summary>
    public const float NoiseRadius = 10f;
    [Export] public float GiveUpSeconds { get; set; } = 9f;
    [Export] public float CorpseSeconds { get; set; } = 1.2f;
    [Export] public PackedScene? LootDropScene { get; set; }

    /// <summary>A turned NPC keeps their name on the creature they became.</summary>
    public string? NameOverride { get; set; }
    /// <summary>Counts for a quest as if part of this collective (a turned NPC's creatures).</summary>
    public string? QuestGroupId { get; set; }
    public string DisplayName => NameOverride ?? Profile.EliteName ?? Profile.Name;
    public EnemyKind Kind => Profile.Kind;
    public bool IsBoss => Profile.IsBoss;
    public bool IsElite => Profile.IsElite;
    /// <summary>Reeling from a heavy blow, a parry or a perfect block: no swing until it ends.</summary>
    public bool Staggered => _staggerLeft > 0f;
    /// <summary>Never staggers (the elites plan sets it for Juggernaut).</summary>
    public bool StaggerImmune { get; set; }
    private float _staggerLeft;
    /// <summary>Seconds left of the current wind-up; -1 when not winding up.</summary>
    public float WindupLeft { get; private set; } = -1f;
    /// <summary>Counts the signatures this body has telegraphed; -1 before the first. Companions decide once per id.</summary>
    public int TelegraphId { get; private set; } = -1;
    /// <summary>Seconds until the telegraphed signature lands; -1 when none is drawn.</summary>
    public float TelegraphRemaining { get; private set; } = -1f;
    public string CurrentAnim => _currentAnim;
    private bool _reenterAfterStagger;
    /// <summary>How long the hit-react clip plays, which is how long a blow staggers.</summary>
    public float HitReactSeconds => ClipLength("HitReact") ?? TelegraphRules.DefaultHitReactSeconds;

    /// <summary>The grunt set this enemy speaks with: its definition's, or by size and boss flag (resolved in <c>_Ready</c>).</summary>
    public string VoiceSet { get; private set; } = VoiceSets.Medium;
    /// <summary>The cue played when hurt: the set's grunt when its clips loaded, else the generic thud.</summary>
    public string HurtCue => CueOrFallback(VoiceSets.HurtCue(VoiceSet), "enemy_hurt", AudioManager.Instance is { } a ? a.Has : null);
    /// <summary>The cue played on death: the set's death grunt when its clips loaded, else the generic thud.</summary>
    public string DeathCue => CueOrFallback(VoiceSets.DeathCue(VoiceSet), "enemy_die", AudioManager.Instance is { } a ? a.Has : null);

    /// <summary>The grunt when <paramref name="has"/> says its clips exist, otherwise <paramref name="fallback"/> (also with no audio at all).</summary>
    public static string CueOrFallback(string grunt, string fallback, Func<string, bool>? has) => has?.Invoke(grunt) == true ? grunt : fallback;

    /// <summary>Test hook: re-resolve the voice as if the definition had named <paramref name="voiceSet"/>.</summary>
    public void OverrideVoiceSet(string voiceSet) => VoiceSet = VoiceSets.Resolve(voiceSet, Profile.Scale, IsBoss);
    public float MaxHp { get; private set; }
    public float Hp { get; private set; }
    public bool IsAlive => Hp > 0;
    /// <summary>Test hook (plan 14, Task 4: <c>RailEncounterController.DebugBoard</c>'s holdHp): hits and ticks never take it below 1 HP, so only a wagon's grip ends it.</summary>
    internal bool DebugHoldHp { get; set; }
    private float HpFloor => DebugHoldHp ? 1f : 0f;
    /// <summary>Test hook (plan 16, --test-perf=crowd): back to full HP while alive, so no wound-driven behaviour (a flee) changes the measured load.</summary>
    internal void DebugFillHp() { if (IsAlive) Hp = MaxHp; }
    public bool IsUnaware => Net.NetSession.IsClient ? (_netFlags & Net.EntityState.FlagAware) == 0 : State.Unaware;
    /// <summary>The collective this enemy belongs to, if any (set before entering the tree).</summary>
    public Collective? Group { get; set; }
    public int GroupOrdinal { get; set; }
    /// <summary>Where it was posted; grouped enemies return here.</summary>
    public Vector3 HomePosition { get; set; }
    /// <summary>Latest group order; states poll it.</summary>
    public OrderKind Order { get; set; } = OrderKind.HoldPost;
    public int PatrolIndex { get; set; }
    public Vector3 PostPosition => Group?.PostFor(this) ?? HomePosition;
    public float DistanceToPost() { var p = PostPosition; return new Vector3(GlobalPosition.X - p.X, 0, GlobalPosition.Z - p.Z).Length(); }
    public PartyController? Party { get; private set; }
    /// <summary>The party member this enemy is after (by threat and proximity).</summary>
    public Adventurer? Target { get; private set; }
    public bool HasTarget => Target != null && IsInstanceValid(Target) && !Target.Downed && !Target.Parked; // a parked body is out of the world
    /// <summary>Position to chase: the target, else the nearest living member, else our own spot.</summary>
    public Vector3 TargetPosition => HasBoardTarget ? BoardTarget!.GlobalPosition + Vector3.Up * 1f : HasTarget ? Target!.GlobalPosition : (Party?.NearestAlive(GlobalPosition)?.GlobalPosition ?? GlobalPosition);
    /// <summary>Actively fighting (companions in Defensive stance react to these).</summary>
    public bool IsHostile => IsAlive && !State.Unaware;
    private readonly Dictionary<int, float> _threat = new(); // keyed by member index: stable across parking and peers
    private float _retargetTimer;
    public AiState State { get; private set; } = new IdleState();
    public Stats Stats { get; private set; } = Stats.Empty;
    public StatusEffectController Effects { get; } = new();
    public AttackProfile Attack { get; private set; } = new();
    /// <summary>Arrows that hit and stayed in: half of them (rounded up) drop as pickups on death. Saved.</summary>
    public int EmbeddedArrows { get; set; }
    /// <summary>The most arrows drawn stuck in one body, however many it took (a pincushion of 40 would cost 40 meshes).</summary>
    public const int MaxStuckArrows = 6;
    /// <summary>The arrows drawn in it: <see cref="Model"/>'s children named StuckArrow.</summary>
    public int StuckArrowCount => _model == null ? 0 : _model.GetChildren().Count(c => c.Name.ToString().StartsWith(HitFx.StuckArrowName) && !c.IsQueuedForDeletion());
    public float AttackRange => Profile.AttackRange;
    /// <summary>Frost (and Haste) stretch or shorten the wind-up and the recovery with the attack-speed factor.</summary>
    public float WindupSeconds => TelegraphRules.Scaled(Profile.WindupSeconds, AttackSpeedFactor);
    public float RecoverSeconds => TelegraphRules.Scaled(Profile.RecoverSeconds, AttackSpeedFactor);
    private float AttackSpeedFactor => Stats[Stat.AttackSpeed] * Effects.Multiplier(Stat.AttackSpeed);
    public float EffectiveMoveSpeed => Profile.MoveSpeed * Effects.Multiplier(Stat.MoveSpeed) * _speedBoost * RunBoost * (InWater ? WaterSlow : 1f) * (Phase == 2 ? BossRules.PhaseTwoSpeed : 1f);
    /// <summary>A boss's phase: 1 until half health, 2 after the roar (or at once when loaded below half).</summary>
    public int Phase { get; private set; } = 1;
    /// <summary>Roaring: every attack misses it.</summary>
    public bool Untargetable { get; private set; }
    public void SetUntargetable(bool on) => Untargetable = on;
    private bool _useSecond;
    /// <summary>A white body pulse (the roar's flash, a bomber's fuse).</summary>
    public void FlashWhite(float seconds) => _flash = Math.Max(_flash, seconds);

    /// <summary>A Slow aura around this creature (the Herald's gravity well); 0 for none.</summary>
    public float SlowAuraRadius { get; set; }
    private float _auraTimer;

    /// <summary>Phase two: speed ×1.2, the second kit on the shared cooldown, the arena changed once.</summary>
    public void EnterPhaseTwo(bool silent)
    {
        if (Phase == 2) return;
        Phase = 2;
        BossArena.Change(this);
        if (!silent) EventBus.Instance.Log($"{DisplayName} is enraged!");
    }
    /// <summary>Wading through a pond or stream costs everyone the same share of their pace.</summary>
    public const float WaterSlow = 0.65f;
    public bool InWater { get; private set; }
    /// <summary>Swarm fodder from a nest: worth a little XP, drops almost nothing, never saved.</summary>
    public bool IsHorde { get; set; }
    /// <summary>Came through a boss's portal: worth its XP, but rarely carries loot, so lingering never pays.</summary>
    public bool IsReinforcement { get; set; }
    /// <summary>The NPC this creature hunts (a ritual's attackers); it goes for the party only when the party gets in its face.</summary>
    public Adventure.Npc? NpcTarget { get; set; }
    /// <summary>The prisoner this creature is marching to the jail (Jailbreak).</summary>
    public Adventure.Npc? Captive { get; set; }
    /// <summary>A jailer: drops an iron key when it dies.</summary>
    public bool CarriesJailKey { get; set; }
    /// <summary>Seconds since the party last hurt this creature.</summary>
    public float SinceHurt { get; private set; } = 999f;
    /// <summary>A post to hold (<see cref="HoldAt"/>, the safe room's gatherers): losing the party sends it back there, awake.</summary>
    public bool HoldsPost { get; private set; }
    /// <summary>What to do with nothing to chase: hunt the NPC again, go back to the post it holds, or stand.</summary>
    public AiState RestState() => NpcTarget is { IsAlive: true } ? new HuntNpcState() : HoldsPost ? new HoldState() : new IdleState();
    /// <summary>The horde this creature came out of (server bookkeeping for joiners).</summary>
    public string? HordeId { get; set; }
    private bool _animPaused;
    private float _detailTimer;

    /// <summary>
    /// Fifty of these at once must stay cheap: no shadows, coarser mesh LODs sooner, shared materials instead of a tinted
    /// copy each, culled past fifty metres, and the skeleton only animates within twenty metres of the party (see Tick).
    /// </summary>
    public void SetSwarmDetail()
    {
        IsHorde = true;
        if (_model == null) return;
        foreach (var mi in FindMeshes(_model))
        {
            mi.CastShadow = GeometryInstance3D.ShadowCastingSetting.Off;
            mi.LodBias = 0.35f;
            mi.VisibilityRangeEnd = 50f;
            for (var i = 0; i < mi.GetSurfaceOverrideMaterialCount(); i++) mi.SetSurfaceOverrideMaterial(i, null);
        }
        _modelMaterials.Clear();
        _mesh.CastShadow = GeometryInstance3D.ShadowCastingSetting.Off;
    }

    private void TickSwarmDetail(float dt)
    {
        _detailTimer -= dt;
        if (_detailTimer > 0f || _anim == null || Party == null || !Party.HasBodies) return;
        _detailTimer = 0.4f;
        var far = GlobalPosition.DistanceSquaredTo(Party.Anchor.GlobalPosition) > 20f * 20f;
        if (far && !_animPaused) { _anim.Pause(); _animPaused = true; }
        else if (!far && _animPaused) { _anim.Play(); _animPaused = false; }
    }
    private float _rippleTimer;

    private void Wade(float dt, bool entered)
    {
        var builder = Main.Instance!.Builder;
        var at = GlobalPosition with { Y = builder.WaterLevel(DungeonBuilder.WorldToCell(GlobalPosition)) + 0.02f };
        var root = builder.FloorRoot ?? GetParent();
        if (entered) { Dungeon.Props.WaterAudio.SplashAt(root, at, -9f); Dungeon.Props.Ripple.Spawn(root, at, 1.4f); }
        _rippleTimer -= dt;
        if (_rippleTimer <= 0f && new Vector2(Velocity.X, Velocity.Z).Length() > 0.6f) { Dungeon.Props.Ripple.Spawn(root, at); _rippleTimer = 0.35f; }
    }
    /// <summary>Sustained speed multiplier set by states (alarm runners sprint).</summary>
    public float RunBoost { get; set; } = 1f;
    /// <summary>Actually fighting or hunting with eyes on the party (a blind chase does not count).</summary>
    public bool IsEngaged => IsAlive && (State is AttackState or ShootState or SignatureState || (State is ChaseState && CanSeeParty()));
    /// <summary>Total ground covered; used by the pathing tests.</summary>
    public float DistanceTravelled { get; private set; }

    private MeshInstance3D _mesh = null!;
    private StandardMaterial3D _material = null!;
    private Color _baseColor;
    private float _gravity;
    private float _flash;
    private bool _dying;
    private float _speedBoost = 1f;
    private float _signatureTimer;
    private Random _rng = new(1);
    private PackedScene _projectileScene = null!;

    private List<PathNode>? _path;
    private int _pathIndex;
    public string PathDebug => $"cell={DungeonBuilder.WorldToCell(GlobalPosition)} pos=({GlobalPosition.X:0.0},{GlobalPosition.Z:0.0}) path={(_path == null ? "none" : _path.Count.ToString())} idx={_pathIndex} next={(_path != null && _pathIndex < _path.Count ? _path[_pathIndex].Cell.ToString() + (_path[_pathIndex].Under ? "u" : "") : "-")} vel=({Velocity.X:0.0},{Velocity.Z:0.0}) onFloor={IsOnFloor()} speed={EffectiveMoveSpeed:0.0} y={GlobalPosition.Y:0.00} hit={(GetSlideCollisionCount() > 0 ? (GetLastSlideCollision().GetCollider() as Node)?.Name + " n=" + GetLastSlideCollision().GetNormal().ToString("0.0") : "-")}";
    private float _repathTimer;
    private GridPos _pathTarget;

    public override void _Ready()
    {
        AddToGroup("enemies");
        _rng = new Random(Rng.ActorSeed(Game.Instance?.GameSeed ?? 0UL, Floor, NetId)); // the same rolls on every peer and run
        MaxHp = Profile.ScaledHp(Floor);
        Hp = MaxHp;
        Stats = Profile.BuildStats();
        Attack = EliteRules.ApplyAttack(Profile.BuildAttack(Floor), Profile.Affixes);
        if (Profile.Has(EliteAffix.Juggernaut)) StaggerImmune = true;
        if (Profile.Has(EliteAffix.Warded)) ApplyWard();
        if (Profile.Has(EliteAffix.Shrouded)) Shrouds.Add(this);
        _signatureTimer = Profile.SignatureCooldown * 0.5f;
        VoiceSet = VoiceSets.Resolve(Profile.VoiceSet, Profile.Scale, IsBoss);

        _mesh = GetNode<MeshInstance3D>("Mesh");
        _material = new StandardMaterial3D { AlbedoColor = new Color(Profile.Color), Roughness = 0.8f };
        _baseColor = EliteVisuals.Tint(_material.AlbedoColor, Profile.Affixes);
        _material.AlbedoColor = _baseColor;
        _mesh.SetSurfaceOverrideMaterial(0, _material);
        if (Math.Abs(Profile.Scale - 1f) > 0.01f)
        {
            _mesh.Scale = Vector3.One * Profile.Scale;
            _mesh.Position = new Vector3(0, 0.9f * Profile.Scale, 0);
            var col = GetNode<CollisionShape3D>("Collision");
            col.Shape = new CapsuleShape3D { Radius = 0.45f * Profile.Scale, Height = 1.8f * Profile.Scale };
            col.Position = new Vector3(0, 0.9f * Profile.Scale, 0);
        }
        LoadModel();
        if (IsElite) EliteVisuals.Dress(this);
        _gravity = (float)ProjectSettings.GetSetting("physics/3d/default_gravity", 9.8f).AsDouble();
        Party = Main.Instance?.Party;
        LootDropScene ??= GD.Load<PackedScene>("res://scenes/Props/LootDrop.tscn");
        _projectileScene = GD.Load<PackedScene>("res://scenes/Props/Projectile.tscn");
        if (HomePosition == Vector3.Zero) HomePosition = GlobalPosition;
        if (Group != null) State = Group.RestState(this);
        State.Enter(this);
        if (EmbeddedArrows > 0) RestoreStuckArrows(); // restored before it joined the tree: the model exists only now
    }

    /// <summary>
    /// Draws up to <see cref="MaxStuckArrows"/> of the saved <see cref="EmbeddedArrows"/> at torso points seeded by
    /// <see cref="NetId"/> (the same on every load), replacing any already drawn. Needs the model, so it runs from
    /// <see cref="RestoreFrom"/> when the enemy is ready and from <c>_Ready</c> otherwise.
    /// </summary>
    private void RestoreStuckArrows()
    {
        if (_model == null) return;
        foreach (var old in _model.GetChildren().Where(c => c.Name.ToString().StartsWith(HitFx.StuckArrowName)).ToList()) { _model.RemoveChild(old); old.QueueFree(); }
        var rng = new Random(NetId);
        var s = Profile.Scale;
        var tilt = Mathf.DegToRad(15f);
        for (var i = 0; i < Math.Min(EmbeddedArrows, MaxStuckArrows); i++)
        {
            var angle = rng.NextSingle() * Mathf.Tau;
            var height = (0.6f + rng.NextSingle() * 0.7f) * s;
            var outward = new Vector3(Mathf.Cos(angle), 0f, Mathf.Sin(angle));
            var point = GlobalPosition + Vector3.Up * height + outward * 0.25f * s;
            var dir = (-outward * Mathf.Cos(tilt) + Vector3.Down * Mathf.Sin(tilt)).Normalized(); // inward, 15 degrees down
            HitFx.StickArrow(this, point, dir);
        }
    }

    // ---- animated model ------------------------------------------------------------------------

    private Node3D? _model;
    /// <summary>The animated body's root (scaled to the profile's height); null for a stock capsule.</summary>
    public Node3D? Model => _model;
    private AnimationPlayer? _anim;
    private string _currentAnim = "";
    private readonly List<StandardMaterial3D> _modelMaterials = new();

    /// <summary>Weapon meshes KayKit characters carry all at once; every one but the kind's own is hidden.</summary>
    private static readonly HashSet<string> KayKitWeapons = new() { "Knife_Offhand", "1H_Crossbow", "2H_Crossbow", "Knife", "Throwable", "1H_Axe_Offhand", "Barbarian_Round_Shield", "1H_Axe", "2H_Axe", "Mug", "1H_Sword_Offhand", "Badge_Shield", "Rectangle_Shield", "Round_Shield", "Spike_Shield", "1H_Sword", "2H_Sword" };

    /// <summary>Clip names per logical animation: the Quaternius names first, then KayKit's.</summary>
    private static readonly Dictionary<string, string[]> Clips = new()
    {
        ["Idle"] = new[] { "Idle" },
        ["Walk"] = new[] { "Walk", "Walking_A" },
        ["Run"] = new[] { "Run", "Running_A" },
        ["Punch"] = new[] { "Punch", "1H_Melee_Attack_Chop", "Unarmed_Melee_Attack_Punch_A" },
        ["Shoot"] = new[] { "Punch", "2H_Ranged_Shoot", "1H_Ranged_Shoot" },
        ["HitReact"] = new[] { "HitReact", "Hit_A" },
        ["Death"] = new[] { "Death", "Death_A" },
    };

    private void LoadModel()
    {
        // a plain name is a Quaternius monster; a path under assets/models is any other pack (KayKit characters are .glb); loaded once a session
        if (EnemyModels.Scene(Profile.Model) is not { } scene) return;
        _model = scene.Instantiate<Node3D>();
        _model.Name = "Model";
        AddChild(_model);
        var keep = Profile.Kind == EnemyKind.Ranged ? "2H_Crossbow" : FindMeshes(_model).Select(m => m.Name.ToString()).FirstOrDefault(n => n is "Knife" or "1H_Axe" or "1H_Sword") ?? "";
        foreach (var mi in FindMeshes(_model))
            if (KayKitWeapons.Contains(mi.Name.ToString())) mi.Visible = mi.Name == keep;
        // Pose the rig before measuring: a character from the 3dObject viewer stands differently in its saved pose
        // than in its bind pose, and the feet have to be measured where Idle puts them (see AnimatedModel.Attach).
        _anim = FindAnimationPlayer(_model);
        PlayAnim("Idle");
        _anim?.Seek(0, update: true);
        // scale the model so it stands 1.8 m tall times the profile scale; its Idle stance is measured once a session per model
        // and weapon shown (the skinned box reads every vertex: ~1 ms and ~190 KB a spawn), the same box every time
        if (!EnemyModels.TryStandBox(Profile.Model, keep, out var aabb))
        {
            var first = true;
            foreach (var mi in FindMeshes(_model))
            {
                if (!mi.Visible || HairChainRules.IsHairMesh(mi.Name.ToString())) continue; // a hair piece does not make its wearer taller
                var box = (AnimatedModel.SkinnedBox(mi) ?? mi.GetAabb()).Abs(); // the local box
                aabb = first ? box : aabb.Merge(box);
                first = false;
            }
            EnemyModels.KeepStandBox(Profile.Model, keep, aabb);
        }
        var height = Math.Max(0.5f, aabb.Size.Y);
        var scale = 1.8f * Profile.Scale / height;
        _model.Scale = Vector3.One * scale;
        _model.Position = new Vector3(0, -aabb.Position.Y * scale, 0);
        _model.RotateY(Mathf.Pi); // glTF forward is +Z; our LookAt faces -Z
        HairChains.Attach(_model, scale); // hair chains from the 3dObject viewer swing with the body (no-op without them)
        _mesh.Visible = false;

        foreach (var mi in FindMeshes(_model))
            for (var i = 0; i < mi.GetSurfaceOverrideMaterialCount(); i++)
            {
                if (mi.GetActiveMaterial(i)?.Duplicate() is not StandardMaterial3D mat) continue;
                mat.AlbedoColor = Colors.White.Lerp(new Color(Profile.Color), 0.25f);
                mi.SetSurfaceOverrideMaterial(i, mat);
                _modelMaterials.Add(mat);
            }
        if (Profile.Weapon != "" && WeaponGrip.Attach(_model, Profile.Weapon, "Right", GripMath.HeldScale(Profile.Weapon)) == null) GD.Print($"[Enemy] {Profile.Id}: no grip bone or no file for weapon {Profile.Weapon}");
        if (Profile.Model.Contains('/')) GD.Print($"[Enemy] {Profile.Id}: {EnemyModels.PathOf(Profile.Model)} box {aabb.Position:0.000} size {aabb.Size:0.000} scale {_model.Scale.Y:0.00} lift {_model.Position.Y:0.000}");
    }

    private static IEnumerable<MeshInstance3D> FindMeshes(Node n)
    {
        if (n is MeshInstance3D mi) yield return mi;
        foreach (var c in n.GetChildren()) foreach (var m in FindMeshes(c)) yield return m;
    }

    private static AnimationPlayer? FindAnimationPlayer(Node n)
    {
        if (n is AnimationPlayer ap) return ap;
        foreach (var c in n.GetChildren()) if (FindAnimationPlayer(c) is { } found) return found;
        return null;
    }

    /// <summary>Play a clip if the model has it; Idle/Walk/Run loop, the rest play once.</summary>
    public void PlayAnim(string name, bool force = false, float speed = 1f)
    {
        if (_anim == null || (!force && _currentAnim == name)) return;
        var key = name == "Punch" && Profile.Kind == EnemyKind.Ranged ? "Shoot" : name;
        var clip = (Clips.TryGetValue(key, out var options) ? options : new[] { name }).FirstOrDefault(c => _anim.HasAnimation(c));
        if (clip == null) return;
        var loop = name is "Idle" or "Walk" or "Run";
        _anim.GetAnimation(clip).LoopMode = loop ? Animation.LoopModeEnum.Linear : Animation.LoopModeEnum.None;
        _anim.SpeedScale = speed;
        _anim.Play(clip, customBlend: 0.15);
        _currentAnim = name;
    }

    private void UpdateAnimation()
    {
        if (_anim == null || !IsAlive) return;
        if (_currentAnim is "Punch" or "HitReact" && _anim.IsPlaying()) return;   // one-shots keep the pace they were started at (a wind-up's clip is paced to the wind-up)
        var ground = new Vector2(Velocity.X, Velocity.Z).Length();
        var moving = ground > 0.3f;
        var viewer = Profile.Model.StartsWith("viewer/");
        PlayAnim(viewer ? ViewerGait.GaitFor(1.8f * Profile.Scale, ground, _currentAnim is "Walk" or "Run" ? _currentAnim : null) : moving ? (EffectiveMoveSpeed > 3.2f ? "Run" : "Walk") : "Idle");
        // a viewer-rigged character picks the cycle nearest its pace and plays it at the pace the ground actually passes, so the feet stay planted
        if (viewer) _anim.SpeedScale = moving ? ViewerGait.SpeedScaleFor(_currentAnim, 1.8f * Profile.Scale, ground) : 1f;
    }

    // ---- networking: a client shows what the server streams --------------------------------------

    private Net.PoseBuffer? _net;
    private byte _netState, _netFlags;
    private bool _clientDead;
    /// <summary>EliteSeen is raised once per body: on the server when it first gives chase, on a client when a snapshot first says aware.</summary>
    private bool _eliteSeen;
    private void NoteEliteSeen() { if (!IsElite || _eliteSeen) return; _eliteSeen = true; EventBus.Instance.RaiseEliteSeen(this); }
    private float _corpseTimer;

    /// <summary>A snapshot entry for this enemy (client only): where it is, how hurt it is, what it is doing.</summary>
    public void ApplyNetState(Net.EntityState s, int tick, double now)
    {
        _net ??= new Net.PoseBuffer(16);
        _net.Push(now, tick, s.Position, s.Yaw, 0f, Net.NetVec.Zero, Net.PoseFlags.None);
        Hp = s.Hp;
        if (IsHorde && IsAlive && s.State == Net.EnemyStateCodes.Encode("Attack") && _netState != s.State) BeginWindup(WindupSeconds); // hordes get no telegraph message; the snapshot's state change is their wind-up
        _netState = s.State;
        _netFlags = s.Flags;
        if ((s.Flags & Net.EntityState.FlagAware) != 0 && IsAlive) NoteEliteSeen();
        if ((s.Flags & Net.EntityState.FlagAlive) == 0 && !_clientDead) ClientDie();
    }

    /// <summary>A client showing a hit the server resolved.</summary>
    public void ClientHurt(float amount, float hp, HitFlavor flavor, int byMember)
    {
        Hp = hp;
        if (IsBoss && Phase == 1 && BossRules.PhaseTwoAt(hp, MaxHp)) EnterPhaseTwo(silent: true); // the arena's cosmetics on a client
        _flash = 0.25f;
        EventBus.Instance.RaiseEnemyHurt(this, amount, flavor, byMember);
        if (hp <= 0f) { if (!_clientDead) ClientDie(); }
        else if (WindupLeft <= 0f && !FeedbackRules.IsTick(flavor)) PlayAnim("HitReact", force: true); // ticks and mid-wind-up hits only flash
    }

    /// <summary>Cosmetic death: the server already handed out XP and loot.</summary>
    public void ClientDie()
    {
        if (_clientDead) return; // a killing blow's EnemyHurt (hp 0), or a snapshot, can get here before the EnemyDied message
        _clientDead = true;
        Hp = 0;
        PlayAnim("Death", force: true);
        CollisionLayer = 0;
        CollisionMask = 1 | Dungeon.Props.Door.SafeDoorBarrierLayer; // the world, and the open safe door's barrier
        _material.AlbedoColor = _baseColor.Darkened(0.6f);
        Effects.Clear();
        EventBus.Instance.PlaySfx(DeathCue); // the server keeps death cues local (ServerWorld.LocalCues), so this is the only one a client hears; the boss bell comes relayed
    }

    private void ClientTick(float dt)
    {
        var now = Net.NetSession.Instance.Now - Net.Protocol.InterpolationMs / 1000.0;
        var before = GlobalPosition;
        if (_net?.At(now) is { } s)
        {
            // carried on a cart the client runs itself (RailNet), or in the air on a leap it flies itself (a LeapMsg): the cart or the
            // arc puts it there; the snapshot only turns a carried one
            if (!Carried && !Leaping)
            {
                var target = new Vector3(s.Position.X, s.Position.Y, s.Position.Z);
                GlobalPosition = before.DistanceSquaredTo(target) > 9f ? target : before.Lerp(target, Math.Min(1f, dt * 15f));
            }
            if (!Leaping) Rotation = new Vector3(0, Net.PoseBuffer.LerpAngle(Rotation.Y, s.Yaw, Math.Min(1f, dt * 12f)), 0);
        }
        Velocity = Carried || Leaping ? Vector3.Zero : (GlobalPosition - before) / Math.Max(dt, 0.0001f);
        if (IsHorde) TickSwarmDetail(dt);
        if (WindupLeft > 0f) WindupLeft -= dt;
        if (TelegraphRemaining > 0f) TelegraphRemaining -= dt;
        UpdateAnimation();
        UpdateTint(dt);
        if (!_clientDead) return;
        _corpseTimer += dt;
        if (_corpseTimer > CorpseSeconds) Position += Vector3.Down * dt * 0.8f;
        if (_corpseTimer >= CorpseSeconds + 1.5f) QueueFree();
    }

    public override void _PhysicsProcess(double delta)
    {
        var dt = (float)delta;
        if (Party == null || !IsInstanceValid(Party)) Party = Main.Instance?.Party;
        if (Net.NetSession.IsClient) { ClientTick(dt); return; }
        var wasInWater = InWater;
        InWater = Main.Instance?.Builder.IsInWater(GlobalPosition) == true;
        if (InWater && IsAlive) Wade(dt, !wasInWater);
        if (IsHorde) TickSwarmDetail(dt);
        if (!Carried && !Leaping) TickUnstick(dt); // a carried body is posed by its carrier: nothing to unstick
        if (Party == null || !IsInstanceValid(Party)) return;
        UpdateAnimation();

        if (IsAlive)
        {
            Effects.Update(dt, _effectTicks);
            foreach (var tick in _effectTicks)
            {
                if (tick.IsHeal) { Hp = Math.Min(MaxHp, Hp + tick.Amount * Effects.HealingMultiplier); continue; }
                var mitigated = DamagePipeline.Mitigate(tick.Amount, tick.Type, Stats, Effects);
                Hp = Math.Max(HpFloor, Hp - mitigated);
                EventBus.Instance.RaiseEnemyHurt(this, mitigated, FeedbackRules.TickFlavor(tick.Kind), -1);
                if (Hp <= 0) { EventBus.Instance.Log($"{DisplayName} succumbs to {tick.Kind.ToString().ToLower()}."); _dying = true; break; }
            }
            _signatureTimer -= dt;
            if (_vampFlash > 0f) _vampFlash -= dt;
            if (_supportTimer > 0f) _supportTimer -= dt;
            if (_kiteCooldown > 0f) _kiteCooldown -= dt;
            if (SlowAuraRadius > 0f && (_auraTimer -= dt) <= 0f)
            {
                _auraTimer = BossRules.GravityWellTick;
                foreach (var adv in Party.AdventurersWithin(GlobalPosition, SlowAuraRadius)) { adv.State.Effects.Apply(new StatusApplication(StatusKind.Slow, BossRules.GravityWellSlowSeconds, 0f)); adv.State.Recalculate(); }
            }
            if (Profile.Has(EliteAffix.Warded))
            {
                if (_wardUp && Effects.ShieldPoints <= 0f) { _wardUp = false; _wardTimer = EliteRules.WardRegrowSeconds; EventBus.Instance.Log($"{DisplayName}'s ward shatters."); }
                else if (!_wardUp && (_wardTimer -= dt) <= 0f) ApplyWard();
            }
        }

        if (_dying && DeathDrop != null)
        {
            // a boarder dies where it hangs: its body (and what it leaves) goes down beside the lane rather than ride off on the cart
            if (Carried) Drop(DeathDrop());
            else if (Leaping) LandAt(DeathDrop());
        }
        if (_dying && State is not DeadState) ChangeState(new DeadState());

        if (Leaping) { Asleep = false; UpdateTint(dt); return; } // in the air between two carts: its leap owner poses it, no AI until it lands
        if (IsAlive && !State.Unaware) Retarget(dt);
        Asleep = SleepsNow();
        if (IsAlive && (Effects.IsStunned || _staggerLeft > 0f))
        {
            _staggerLeft -= dt;
            MoveToward(GlobalPosition, dt);
        }
        else
        {
            if (_reenterAfterStagger) { _reenterAfterStagger = false; if (State is AttackState or ShootState) State.Enter(this); } // the attack cycle starts over once the reel (and any stun past it) ends
            if (StateStep(dt) is { } step) // a sleeper's state runs one tick in four, with the seconds it banked
            {
                if (WindupLeft > 0f) WindupLeft -= step;
                if (TelegraphRemaining > 0f) TelegraphRemaining -= step;
                State.Update(this, step);
            }
        }

        UpdateTint(dt);
    }

    private void UpdateTint(float dt)
    {
        if (_flash > 0f)
        {
            _flash -= dt;
            _material.Emission = Colors.White * Mathf.Max(0f, _flash * 3f);
            _material.EmissionEnabled = _flash > 0f;
        }
        if (!IsAlive) return;
        var tint = _baseColor;
        if (Effects.Has(StatusKind.Frost)) tint = tint.Lerp(new Color(0.5f, 0.8f, 1f), 0.6f);
        else if (Effects.Has(StatusKind.Poison)) tint = tint.Lerp(new Color(0.3f, 0.9f, 0.3f), 0.5f);
        else if (Effects.Has(StatusKind.Burn)) tint = tint.Lerp(new Color(1f, 0.6f, 0.1f), 0.5f);
        if (Effects.IsStunned) tint = tint.Lerp(Colors.Yellow, 0.5f);
        tint = tint.Lerp(Colors.White, TelegraphRules.TintAmount(WindupLeft)); // the flash before the blow
        _material.AlbedoColor = tint;
        foreach (var m in _modelMaterials)
        {
            m.AlbedoColor = Colors.White.Lerp(tint, 0.35f);
            m.EmissionEnabled = _flash > 0f;
            m.Emission = Colors.White * Mathf.Max(0f, _flash * 2f);
        }
        if (IsElite) EliteVisuals.Tick(this, dt);
    }

    /// <summary>The body's own material and the model's (EliteVisuals glows them); seconds of white hit-flash left.</summary>
    public StandardMaterial3D BodyMaterial => _material;
    public IReadOnlyList<StandardMaterial3D> ModelMaterials => _modelMaterials;
    public float FlashLeft => _flash;

    /// <summary>Stands here, awake, until it sees the party (the safe room's gatherers).</summary>
    public void HoldAt(Vector3 at)
    {
        HomePosition = at;
        HoldsPost = true;
        Order = OrderKind.HoldPost;
        IsReinforcement = true;
        ChangeState(new HoldState());
    }

    /// <summary>
    /// Pinned to its post (plan 16's alcove shooters): <see cref="ChangeState"/> refuses every state but <see cref="DeadState"/>, so nothing (a hurt,
    /// an alarm, a flee, a hold) takes it out of its own. Set after the pinned state is entered. Server and solo.
    /// </summary>
    public bool Pinned { get; set; }

    public void ChangeState(AiState next)
    {
        if (Pinned && next is not DeadState) return;
        if (DebugTools.TraceAi) GD.Print($"[ai] {Name}: {State.Name} -> {next.Name} (hp {Hp:0}, dist {DistanceToParty():0.0})");
        var wasUnaware = State.Unaware;
        State.Exit(this);
        State = next;
        State.Enter(this);
        if (wasUnaware && next is ChaseState)
        {
            AlertPack();
            if (Profile.Has(EliteAffix.Alarmist))
            {
                EventBus.Instance.Log($"{DisplayName} sounds the alarm!");
                if (GetParent() is { } parent) Audio.Synth.PlayAt(parent, Audio.Synth.Horn(), GlobalPosition, 0f, 40f);
                WakeNearby(EliteRules.AlarmRadius);
            }
            else WakeNearby();
            Group?.Notify(this); if (IsBoss) EventBus.Instance.RaiseBossSeen(this); NoteEliteSeen();
        }
    }

    /// <summary>Run directly away from the party (used by FleeState).</summary>
    public void FleeStep(float dt)
    {
        if (Party == null) return;
        var away = GlobalPosition - TargetPosition;
        away.Y = 0;
        if (away.LengthSquared() < 0.01f) away = Vector3.Forward;
        MoveToward(GlobalPosition + away.Normalized() * 3f, dt);
    }

    /// <summary>Debug: notice the party regardless of range.</summary>
    public void ForceAggro() { if (IsAlive && State.Unaware) ChangeState(new ChaseState()); }

    /// <summary>
    /// Reel for <paramref name="seconds"/>: the wind-up is lost and the attack cycle starts over afterwards. A boss reels only for a parry or a
    /// perfect block (<paramref name="fromDefense"/>); a Juggernaut never does.
    /// </summary>
    public void Stagger(float seconds, bool fromDefense)
    {
        if (!IsAlive || StaggerImmune) return;
        if (IsBoss && !fromDefense) return;
        _staggerLeft = Math.Max(_staggerLeft, seconds);
        WindupLeft = -1f; // the wind-up is lost; the attack cycle starts over when the reel ends
        foreach (var glow in GetChildren().OfType<HandGlowNode>()) glow.QueueFree();
        if (State is SignatureState) ChangeState(new ChaseState());
        else if (State is AttackState or ShootState) _reenterAfterStagger = true;
        PlayAnim("HitReact", force: true);
        if (!Net.NetSession.IsClient) EventBus.Instance.RaiseEnemyTelegraph(this, "Stagger"); // clients drop the decal, the tint and the glow too
    }

    /// <summary>The attack clip from the start of the wind-up, paced so its strike frame falls at the blow; a shooter's hand glows; the bus hears it (clients are told).</summary>
    public void BeginWindup(float seconds)
    {
        WindupLeft = seconds;
        var clipKey = Profile.Kind == EnemyKind.Ranged ? "Shoot" : "Punch";
        PlayAnim("Punch", force: true, TelegraphRules.ClipSpeed(ClipLength(clipKey) ?? seconds / TelegraphRules.StrikeFraction, seconds));
        if (Kind != EnemyKind.Melee) TelegraphFx.HandGlow(this, seconds);
        if (!Net.NetSession.IsClient) EventBus.Instance.RaiseEnemyTelegraph(this, State.Name);
    }

    /// <summary>A boss draws its signature on the floor for the delay and says its line.</summary>
    public void BeginSignatureTelegraph(Signature sig)
    {
        TelegraphId++;
        TelegraphRemaining = TelegraphRules.Delay(sig);
        TelegraphDecal.Show(this, sig, TelegraphRemaining);
        AnnounceSignature(sig);
        if (!Net.NetSession.IsClient) EventBus.Instance.RaiseEnemyTelegraph(this, State.Name);
    }

    public void EndTelegraph()
    {
        TelegraphRemaining = -1f;
        TelegraphDecal.Hide(this);
    }

    /// <summary>
    /// Client only: the server said this enemy began a wind-up (any state <see cref="TelegraphRules.WindsUp"/> accepts: an Attack, a Shoot, an alcove
    /// shooter's, a caster's Support), a signature ("Signature:Slam"), a kiln golem's <see cref="TelegraphRules.RailSlam"/>, a boarder's
    /// <see cref="TelegraphRules.BoarderThrow"/>, or a Stagger that ends any of them.
    /// </summary>
    public void ClientTelegraph(string state)
    {
        if (!IsAlive) return;
        if (state == "Stagger")
        {
            WindupLeft = -1f;
            EndTelegraph();
            foreach (var glow in GetChildren().OfType<HandGlowNode>()) glow.QueueFree();
            PlayAnim("HitReact", force: true);
            return;
        }
        if (TelegraphRules.WindsUp(state)) BeginWindup(WindupSeconds); // an Attack, a Shoot, an alcove shooter's or a caster's Support
        else if (state == TelegraphRules.RailSlam)
        {
            TelegraphFx.HandGlow(this, TelegraphRules.RailSlamWindup); // the kiln golem's fist, as the server's glows
            if (Dungeon.Rails.RideSound.TelegraphCue(state) is { } cue) Dungeon.Rails.RideAudio.At(cue, GlobalPosition); // and its wind-up heard here
        }
        else if (state == TelegraphRules.BoarderThrow) TelegraphFx.HandGlow(this, Dungeon.Rails.BoarderRules.ThrowGlow); // a wagon boarder's crouch before a throw, as the server's glows
        else if (state.StartsWith("Signature:") && Enum.TryParse<Signature>(state[10..], out var sig) && sig != Signature.None) BeginSignatureTelegraph(sig);
    }

    /// <summary>Debug: a boss uses its signature now, cooldown or not.</summary>
    public void ForceSignature() { _signatureTimer = 0f; TrySignature(); }

    /// <summary>The length of the first clip the model has for <paramref name="key"/>, or null when it has none.</summary>
    public float? ClipLength(string key)
    {
        if (_anim == null) return null;
        var clip = (Clips.TryGetValue(key, out var options) ? options : new[] { key }).FirstOrDefault(c => _anim.HasAnimation(c));
        return clip == null ? null : (float)_anim.GetAnimation(clip).Length;
    }

    // ---- perception --------------------------------------------------------------------------

    public float DistanceToParty() => Party == null || !Party.PartyAlive ? float.MaxValue : GlobalPosition.DistanceTo(TargetPosition);

    private PhysicsRayQueryParameters3D? _sightRay; // one per enemy, re-aimed per ray (sight asks up to four a tick)

    internal bool LineOfSightTo(Vector3 point)
    {
        var space = GetWorld3D().DirectSpaceState;
        _sightRay ??= PhysicsRayQueryParameters3D.Create(Vector3.Zero, Vector3.Up, collisionMask: 1);
        _sightRay.From = GlobalPosition + Vector3.Up * 1.2f;
        _sightRay.To = point + Vector3.Up * 1.2f;
        return space.IntersectRay(_sightRay).Count == 0;
    }

    public bool HasLineOfSight() => Party != null && Party.PartyAlive && LineOfSightTo(TargetPosition);

    /// <summary>Noticed anyone? Each member is checked against their own stealth; the first seen becomes the target.</summary>
    public bool CanSeeParty()
    {
        if (Party == null || !Party.PartyAlive) return false;
        if (HasTarget)
        {
            var range = Profile.DetectRange * Aggression * Mathf.Clamp(1f - Target!.State.Stats[Stat.Stealth] / 200f, 0.25f, 1f) * (Target.Crouching ? 0.6f : 1f) * (Target.InWater ? 1.3f : 1f);
            if (GlobalPosition.DistanceTo(Target.GlobalPosition) <= range && LineOfSightTo(Target.GlobalPosition)) return true;
        }
        foreach (var adv in Party.Adventurers)
        {
            if (adv.Downed) continue;
            var range = Profile.DetectRange * Aggression * Mathf.Clamp(1f - adv.State.Stats[Stat.Stealth] / 200f, 0.25f, 1f) * (adv.Crouching ? 0.6f : 1f) * (adv.InWater ? 1.3f : 1f); // splashing carries
            if (GlobalPosition.DistanceTo(adv.GlobalPosition) > range || !LineOfSightTo(adv.GlobalPosition)) continue;
            Target = adv;
            return true;
        }
        return false;
    }

    public void NoteThreat(Adventurer from, float amount)
    {
        var id = from.Index;
        _threat[id] = _threat.GetValueOrDefault(id) + amount;
        if (!HasTarget) Target = from;
    }

    /// <summary>Re-pick the target every half second: recent damage plus proximity, preferring members we can see.</summary>
    private void Retarget(float dt)
    {
        SinceHurt += dt;
        if (Party == null) return;
        _threatKeys.Clear();
        foreach (var k in _threat.Keys) _threatKeys.Add(k);
        var decay = MathF.Pow(0.85f, dt);
        foreach (var k in _threatKeys) _threat[k] *= decay;
        _retargetTimer -= dt;
        if (_retargetTimer > 0) return;
        _retargetTimer = 0.5f;
        Adventurer? best = null;
        var bestScore = float.MinValue;
        foreach (var adv in Party.Adventurers)
        {
            if (adv.Downed || adv.Parked) continue;
            var dist = GlobalPosition.DistanceTo(adv.GlobalPosition);
            if (dist > Profile.DetectRange * Aggression * 1.5f) continue;
            var score = _threat.GetValueOrDefault(adv.Index) + 12f / (dist + 1f) + (LineOfSightTo(adv.GlobalPosition) ? 4f : 0f);
            if (score > bestScore) { bestScore = score; best = adv; }
        }
        if (best != null) Target = best;
        else if (!HasTarget) Target = Party.NearestAlive(GlobalPosition);
    }

    // ---- carried (a slag cart's rider) ---------------------------------------------------------

    /// <summary>What carries this creature (a slag cart), or null on its own feet. Its owner calls <see cref="FollowCarrier"/>.</summary>
    public Node3D? Carrier { get; private set; }
    /// <summary>Riding a carrier: it neither walks, falls nor is pushed; it still picks targets, winds up, strikes in reach and fires.</summary>
    public bool Carried => Carrier != null;
    private Func<Transform3D>? _carrySpot;
    private uint _maskOnFoot;

    /// <summary>In the air on a leap between two carriers (<see cref="BeginLeap"/>): carried by neither, no AI, no walking; the leap's owner poses it.</summary>
    public bool Leaping { get; private set; }

    /// <summary>
    /// A crew member this creature has boarded a wagon to bite: its melee goes for them (their chest, not their feet) instead of
    /// the party, and it turns to face them. Set by the rail encounter controller on a wagon boarder; null otherwise.
    /// </summary>
    public Adventure.Npc? BoardTarget { get; set; }
    /// <summary>Where this creature's body goes if it dies carried or in the air (a boarder: beside the lane). Set by its leap owner.</summary>
    public Func<Vector3>? DeathDrop { get; set; }
    private bool HasBoardTarget => BoardTarget is { IsAlive: true } npc && IsInstanceValid(npc);

    /// <summary>Leave the carrier for the air: still on layer 4 (hittable), colliding with nothing, not walking. Server only.</summary>
    public void BeginLeap()
    {
        if (!Carried || Leaping) return;
        Carrier = null;
        _carrySpot = null; // the mask stays 0 and _maskOnFoot is kept for the landing
        Leaping = true;
        Velocity = Vector3.Zero;
        _path = null;
    }

    /// <summary>
    /// Client: a leap the server announced (a <c>LeapMsg</c>) starts here, from a slag cart or from wherever the snapshots had it: off any
    /// carrier and into the air, posed by the client's flight until <see cref="LandOn"/> or <see cref="LandAt"/>.
    /// </summary>
    public void BeginNetLeap()
    {
        if (Leaping) return;
        if (!Carried) _maskOnFoot = CollisionMask;
        Carrier = null;
        _carrySpot = null;
        CollisionMask = 0;
        Leaping = true;
        Velocity = Vector3.Zero;
        _path = null;
    }

    /// <summary>The leap ends on a carrier: it rides at <paramref name="spot"/> from now on.</summary>
    public void LandOn(Node3D carrier, Func<Transform3D> spot)
    {
        if (!Leaping) return;
        Carry(carrier, spot);
        Leaping = false;
    }

    /// <summary>The leap ends on the ground at <paramref name="at"/>: a normal creature on its own feet again.</summary>
    public void LandAt(Vector3 at)
    {
        if (!Leaping) return;
        Leaping = false;
        if (IsAlive) CollisionMask = _maskOnFoot; // a corpse keeps the mask its death gave it
        Velocity = Vector3.Zero;
        GlobalPosition = at;
        _path = null;
        _repathTimer = 0f;
        _lastFree = at;
    }

    /// <summary>
    /// Ride <paramref name="carrier"/> at the pose <paramref name="spot"/> gives (world space, −Z forward): the body stays on
    /// layer 4 (heroes can hit it) but collides with nothing, and is posed there at once. On a client, a rider of a cart the client
    /// runs from the server's cart state (RailNet binds it by net id): the snapshots then only turn it.
    /// </summary>
    public void Carry(Node3D carrier, Func<Transform3D> spot)
    {
        if (!Carried && !Leaping) _maskOnFoot = CollisionMask;
        Carrier = carrier;
        _carrySpot = spot;
        CollisionMask = 0;
        Velocity = Vector3.Zero;
        _path = null;
        FollowCarrier();
    }

    /// <summary>Off the carrier and onto its own feet at <paramref name="at"/>: the body collides as before and walks again.</summary>
    public void Drop(Vector3 at)
    {
        if (!Carried) return;
        Carrier = null;
        _carrySpot = null;
        if (IsAlive) CollisionMask = _maskOnFoot; // a corpse keeps the mask its death gave it
        Velocity = Vector3.Zero;
        GlobalPosition = at;
        _path = null;
        _repathTimer = 0f;
        _lastFree = at;
    }

    /// <summary>
    /// Stand at the carrier's spot, upright, facing the target while it has one (else the carrier's way). A carrier gone: dropped
    /// where it stands. On a client only the place is the spot's: it faces the way the snapshots say (the server's aim).
    /// </summary>
    public void FollowCarrier()
    {
        if (!Carried) return;
        if (!IsInstanceValid(Carrier) || _carrySpot == null) { Drop(GlobalPosition); return; }
        var spot = _carrySpot();
        if (Net.NetSession.IsClient) { GlobalPosition = spot.Origin; return; }
        var f = -spot.Basis.Z;
        GlobalTransform = new Transform3D(new Basis(Vector3.Up, Mathf.Atan2(-f.X, -f.Z)), spot.Origin);
        if (IsAlive && (HasBoardTarget || HasTarget)) FaceToward(TargetPosition);
    }

    // ---- locomotion --------------------------------------------------------------------------

    /// <summary>Enemies do not collide with each other (they would block corridors); a soft push keeps them from stacking.</summary>
    private Vector3 Separation()
    {
        var push = Vector3.Zero;
        foreach (var e in LiveList) // the enemies among this one's siblings, in the order they joined: the same pushes, summed the same way
        {
            if (e._treeParent != _treeParent || e == this || !e.IsAlive || e.Carried) continue; // one riding a cart pushes nobody
            var d = GlobalPosition - e.GlobalPosition;
            d.Y = 0;
            var len = d.Length();
            var radius = 0.9f * (Profile.Scale + e.Profile.Scale) * 0.5f;
            if (len > radius || len < 0.001f) continue;
            push += d / len * (radius - len) / radius;
        }
        return push;
    }

    /// <summary>Test hook (plan 16, Ruling 24): no hazard kills it (a cart running it over, a fall): the stop siege's rooted stragglers live to be freed.</summary>
    internal bool DebugHazardProof { get; set; }

    /// <summary>Test hook (plan 16, Ruling 24): rooted where it stands, it neither steers nor walks a path (<see cref="MoveToward"/> and <see cref="MoveAlongPathToward"/> do nothing).</summary>
    internal bool DebugRooted { get; set; }

    public void MoveToward(Vector3 target, float dt)
    {
        if (Carried || DebugRooted) return; // its carrier moves it (FollowCarrier): no steering, gravity, separation or sliding of its own; a test's rooted creature stays put
        var v = Velocity;
        v.Y = IsOnFloor() ? 0f : v.Y - _gravity * dt;
        var to = target - GlobalPosition;
        to.Y = 0;
        var planar = to.LengthSquared() > 0.01f ? to.Normalized() * EffectiveMoveSpeed : Vector3.Zero;
        // separation only nudges sideways, so a blocker straight ahead never cancels forward progress
        var push = Separation();
        if (planar != Vector3.Zero)
        {
            var dir = planar.Normalized();
            push -= dir * push.Dot(dir);
        }
        planar += push * EffectiveMoveSpeed * 0.8f;
        v.X = planar.X;
        v.Z = planar.Z;
        Velocity = v;
        var before = GlobalPosition;
        MoveAndSlide();
        var moved = GlobalPosition - before; moved.Y = 0;
        DistanceTravelled += moved.Length();
        if (planar != Vector3.Zero) FaceToward(target);
    }

    /// <summary>Follow an A* path through the corridors; go straight when the target is close and visible.</summary>
    /// <summary>How much this creature avoids an arming hazard: a swarm or a bandit pours straight in, a thinking creature detours when the detour is short.</summary>
    public float DangerWeight => IsHorde || Profile.Faction == "bandits" ? DungeonBuilder.DangerWeightMindless : DungeonBuilder.DangerWeightSmart;

    /// <summary>The last path request found no way (a closed door, a prop in a doorway): states that walk a fixed route read it to skip the stop.</summary>
    public bool PathFailed { get; private set; }

    public void MoveAlongPathToward(Vector3 target, float dt)
    {
        if (Carried || DebugRooted) return; // no path to walk while carried (and no search to pay for), nor rooted by a test
        var builder = Main.Instance?.Builder;
        var layout = builder?.Layout;
        if (layout == null) { MoveToward(target, dt); return; }

        var dist = GlobalPosition.DistanceTo(target);
        // the straight shortcut only on the same layer: from a cellar tunnel to a ramp beside it the line runs through the
        // ramp's side, and the creature pushed into it for good
        if (dist < 5f && Math.Abs(GlobalPosition.Y - target.Y) < 1.5f && builder!.IsUnderAt(GlobalPosition) == builder.IsUnderAt(target) && HasLineOfSight() && !(DangerWeight > 0f && builder.DangerAlong(GlobalPosition, target))) { _path = null; MoveToward(target, dt); return; }

        var me = new PathNode(DungeonBuilder.WorldToCell(GlobalPosition), builder!.IsUnderAt(GlobalPosition));
        var goal = new PathNode(DungeonBuilder.WorldToCell(target), builder.IsUnderAt(target));
        _repathTimer -= dt;
        if (_path == null || goal.Cell != _pathTarget || _repathTimer <= 0f)
        {
            _path = GridPathfinder.FindPath(layout, me, goal, Adventure.Objectives.JailbreakRules.BlockedFor(CarriesJailKey, builder.JailDoorCell, builder.IsCellBlockedForEnemies), builder.IsSecretOpen, danger: builder.DangerAt, dangerWeight: DangerWeight);
            _pathIndex = 1;
            _pathTarget = goal.Cell;
            _repathTimer = IsHorde ? 0.9f : 0.5f; // a swarm can afford a staler path
        }
        PathFailed = _path == null;
        // no way there: on the same layer press on (a shut safe-room door is met face to face); from a cellar to the floor
        // above (or back) close in only when it is right here, since walking straight at it pinned creatures in a ramp's side
        if (_path == null) { MoveToward(dist < 2.5f || builder.IsUnderAt(GlobalPosition) == builder.IsUnderAt(target) ? target : GlobalPosition, dt); return; }
        if (_path.Count < 2) { MoveToward(target, dt); return; }

        _pathIndex = Math.Clamp(_pathIndex, 1, _path.Count - 1);
        var wp = Waypoint(_path[_pathIndex]);
        if (Flat(GlobalPosition).DistanceTo(Flat(wp)) < 0.7f && _pathIndex < _path.Count - 1) { _pathIndex++; wp = Waypoint(_path[_pathIndex]); }
        MoveToward(_pathIndex >= _path.Count - 1 ? target : wp, dt);
    }

    private Vector3 Waypoint(PathNode n) => Main.Instance!.Builder.Surface(n.Cell, n.Under) with { Y = GlobalPosition.Y };
    private static Vector3 Flat(Vector3 v) => new(v.X, 0, v.Z);

    public void ChargeStep(float dt)
    {
        if (Party == null) return;
        _speedBoost = 3.5f;
        MoveToward(TargetPosition, dt);
        _speedBoost = 1f;
    }

    public void FaceToward(Vector3 target)
    {
        var flat = new Vector3(target.X, GlobalPosition.Y, target.Z);
        if (flat.DistanceSquaredTo(GlobalPosition) > 0.001f) LookAt(flat, Vector3.Up);
    }

    // ---- attacks -----------------------------------------------------------------------------

    public void StrikeParty()
    {
        WindupLeft = -1f; // the clip has been running since the wind-up began
        if (HasBoardTarget)
        {
            // a boarder on a wagon bites the crew inside it: their chest is the mark (the roof is above their heads)
            if (GlobalPosition.DistanceTo(TargetPosition) <= AttackRange * 1.15f)
                BoardTarget!.ReceiveAttack(Stats, Attack, new HitContext(), Party?.Rng ?? new Random(), DisplayName);
            return;
        }
        if (!HasTarget || DistanceToParty() > AttackRange * 1.15f) return;
        OnDealtDamage(Target!.ReceiveAttack(Stats, Attack, DisplayName, this));
    }

    // ---- archetypes: Support, Bomber -------------------------------------------------------------

    private float _supportTimer, _kiteCooldown;
    private bool _noCorpse;
    /// <summary>Seconds before a kiting shooter may back off again (set when a retreat ran out of time).</summary>
    public float KiteCooldownLeft => _kiteCooldown;
    public void NoteKiteGaveUp() => _kiteCooldown = KiteRules.CooldownSeconds;
    /// <summary>A bomber that went off: nothing to leave behind.</summary>
    public bool NoCorpse => _noCorpse;
    public bool SupportReady => _supportTimer <= 0f;

    /// <summary>The nearest other living creature within 8 m below 70% HP, or null when there is none to help.</summary>
    public Enemy? SupportAlly()
        => GetParent()?.GetChildren().OfType<Enemy>()
            .Where(e => e != this && e.IsAlive && e.Hp < e.MaxHp * SupportRules.AllyHpFraction && e.GlobalPosition.DistanceTo(GlobalPosition) <= SupportRules.Range)
            .OrderBy(e => e.GlobalPosition.DistanceSquaredTo(GlobalPosition)).FirstOrDefault();

    /// <summary>The cast: a Shield or a Regen on the ally, by the data's SupportKind; every 8 s.</summary>
    public void CastSupport(Enemy ally)
    {
        _supportTimer = SupportRules.Cooldown;
        PlayAnim("Punch", force: true);
        if (Profile.SupportKind == SupportKind.Regen) ally.ApplyStatus(new StatusApplication(StatusKind.Regen, SupportRules.RegenSeconds, SupportRules.RegenPerSecond));
        else ally.ApplyStatus(new StatusApplication(StatusKind.Shield, SupportRules.ShieldSeconds, SupportRules.ShieldPoints));
        HitFx.SpellBurst(GetParent(), ally.GlobalPosition + Vector3.Up * 1f, new Color(Profile.Color));
        EventBus.Instance.Log($"{DisplayName} {(Profile.SupportKind == SupportKind.Regen ? "mends" : "shields")} {ally.DisplayName}.");
    }

    /// <summary>A bomber's blast: fire in 3 m at three times its damage, then nothing left of it. Server only.</summary>
    public void Detonate()
    {
        if (!IsAlive) return;
        if (!Net.NetSession.IsClient && Party != null)
        {
            var blast = Attack with { MinDamage = Attack.MinDamage * BomberRules.DamageMultiplier, MaxDamage = Attack.MaxDamage * BomberRules.DamageMultiplier, Type = DamageType.Fire, Kind = AttackKind.Spell };
            Adventure.AdventureDirector.Instance?.NoteDeathCause(Adventure.Voice.WipeCause.Bomber);
            foreach (var v in Party.AdventurersWithin(GlobalPosition, BomberRules.Radius).ToList()) v.ReceiveAttack(Stats, blast, $"{DisplayName}'s blast");
            HitFx.SpellBurst(GetParent(), GlobalPosition + Vector3.Up * 0.6f, new Color(1f, 0.4f, 0.1f));
            Dungeon.Props.Tremor.ShakeOnly(0.04f, 0.3f);
        }
        _noCorpse = true;
        Kill();
    }

    // ---- elite affixes -----------------------------------------------------------------------

    private bool _wardUp;
    private float _wardTimer, _vampFlash;
    /// <summary>A Warded elite's shell, in shield points (0 while it regrows).</summary>
    public float WardPoints => Effects.ShieldPoints;
    /// <summary>Seconds left of the red glow a Vampiric elite shows after feeding (EliteVisuals draws it).</summary>
    public float VampFlash => _vampFlash;

    /// <summary>Every living Shrouded elite on the floor (joined in _Ready, left in _ExitTree): projectiles and novas ask them.</summary>
    public static readonly List<Enemy> Shrouds = new();
    /// <summary>A bolt from <paramref name="from"/> to <paramref name="to"/> enters some other living shroud's dome.</summary>
    public static bool ShroudBlocks(Vector3 from, Vector3 to, Enemy? shooter)
        => Shrouds.Any(s => s != shooter && IsInstanceValid(s) && s.IsAlive && ShroudRules.SegmentEntersDisc(from.X, from.Z, to.X, to.Z, s.GlobalPosition.X, s.GlobalPosition.Z, ShroudRules.Radius));
    /// <summary>A spell cast from outside a living shroud's dome at something inside it.</summary>
    public static bool ShroudSeparates(Vector3 caster, Vector3 target)
        => Shrouds.Any(s => IsInstanceValid(s) && s.IsAlive && !ShroudRules.Inside(caster.X, caster.Z, s.GlobalPosition.X, s.GlobalPosition.Z, ShroudRules.Radius) && ShroudRules.Inside(target.X, target.Z, s.GlobalPosition.X, s.GlobalPosition.Z, ShroudRules.Radius));

    public override void _ExitTree() { Shrouds.Remove(this); LeaveLive(); }

    private AttackKind _lastHitKind;
    /// <summary>The kind of attack its last <see cref="ReceiveAttack"/> took (a wagon boarder's grip weighs the hit by it, plan 14 Ruling 14).</summary>
    public AttackKind LastHitKind => _lastHitKind;

    /// <summary>A party member's blow has landed (PartyController.OnHitLanded): Thorned pays melee back, Hexed slows the hand that struck. Server only.</summary>
    public void OnStruckBy(CharacterState striker, DamageResult r)
    {
        if (!r.Hit || _lastHitKind != AttackKind.Melee || Net.NetSession.IsClient || Party == null) return;
        if (Profile.Has(EliteAffix.Thorned) && r.Amount > 0f)
        {
            var adv = Party.Adventurers.FirstOrDefault(a => a.State == striker);
            var back = r.Amount * EliteRules.ThornedFraction;
            adv?.ReceiveAttack(Dungeon.Props.Trap.TrapStats, new AttackProfile { MinDamage = back, MaxDamage = back }, $"{DisplayName}'s spines");
        }
        if (Profile.Has(EliteAffix.Hexed))
        {
            striker.Effects.Apply(new StatusApplication(StatusKind.Slow, EliteRules.HexSlowSeconds, 0f));
            striker.Recalculate();
            EventBus.Instance.Log($"{striker.Name} is hexed: slowed.");
        }
    }

    private void ApplyWard()
    {
        Effects.Apply(new StatusApplication(StatusKind.Shield, 3600f, Math.Min(MaxHp * EliteRules.WardFraction, StatusEffectController.MaxShield)));
        _wardUp = true;
    }

    /// <summary>A blow this creature struck has been judged: a Vampiric elite drinks from it; an elite's hit keeps the ledger's cause fresh.</summary>
    public void OnDealtDamage(DamageResult r)
    {
        if (!r.Hit || !IsAlive || Net.NetSession.IsClient) return;
        if (IsElite && Adventure.AdventureDirector.Instance is { } director) director.NoteDeathCause(Adventure.Voice.WipeCause.Elite);
        if (!Profile.Has(EliteAffix.Vampiric) || r.Amount <= 0f) return;
        Hp = Math.Min(MaxHp, Hp + r.Amount * EliteRules.VampiricFraction);
        _vampFlash = 0.3f;
    }

    /// <summary>A blow at the NPC this creature hunts.</summary>
    public void StrikeNpc(Adventure.Npc npc)
    {
        PlayAnim("Punch", force: true);
        if (!npc.IsAlive || GlobalPosition.DistanceTo(npc.GlobalPosition) > AttackRange * 1.15f) return;
        npc.ReceiveAttack(Stats, Attack, new HitContext(), Party?.Rng ?? new Random(), DisplayName);
    }

    public void FireAtParty() { WindupLeft = -1f; Fire(Attack, 0f, playClip: false); }

    /// <summary>Where its bolts leave from.</summary>
    public Vector3 Muzzle => GlobalPosition + Vector3.Up * (1.3f * Profile.Scale);

    /// <summary>A bolt at <paramref name="aim"/> (a world point: an alcove shooter's lead aim, plan 16), at the end of a wind-up begun by its state.</summary>
    public void FireAt(Vector3 aim)
    {
        WindupLeft = -1f;
        if (Party == null || Main.Instance?.Builder.FloorRoot is not { } root) return;
        var dir = aim - Muzzle;
        if (dir.LengthSquared() < 1e-6f) return;
        Launch(root, Attack, dir.Normalized());
    }

    private void Fire(AttackProfile attack, float yawOffsetDegrees, bool playClip = true)
    {
        if (playClip) PlayAnim("Punch", force: true);
        if (Party == null || Main.Instance?.Builder.FloorRoot is not { } root) return;
        var to = TargetPosition + Vector3.Up * 1.2f;
        Launch(root, attack, (to - Muzzle).Normalized().Rotated(Vector3.Up, Mathf.DegToRad(yawOffsetDegrees)));
    }

    private void Launch(Node3D root, AttackProfile attack, Vector3 dir)
    {
        var from = Muzzle;
        var p = _projectileScene.Instantiate<Projectile>();
        root.AddChild(p);
        p.GlobalPosition = from + dir * 0.8f;
        var velocity = dir * Profile.ProjectileSpeed;
        if (Carrier is Dungeon.Rails.ICartBody ride && IsInstanceValid(Carrier)) velocity += ride.Velocity; // thrown from a moving cart, it carries the cart's speed (and so keeps up with a cart riding alongside)
        p.SetupEnemy(this, attack, velocity, new Color(Profile.Color).Lightened(0.3f));
    }

    public bool TrySignature()
    {
        if (!IsBoss || Profile.Signature == Signature.None || _signatureTimer > 0f || Party == null || !HasTarget) return false;
        if (DistanceToParty() > 9f || !HasLineOfSight()) return false;
        _signatureTimer = Profile.SignatureCooldown;
        ChangeState(new SignatureState(BossRules.NextSignature(Profile.Signature, Profile.SecondSignature, Phase, ref _useSecond)));
        return true;
    }

    public void AnnounceSignature(Signature sig)
    {
        EventBus.Instance.Log(sig switch
        {
            Signature.Slam => $"{DisplayName} raises its fists!",
            Signature.Volley => $"{DisplayName} rears back!",
            Signature.Charge => $"{DisplayName} lowers its head and charges!",
            Signature.Summon => $"{DisplayName} calls into the dark!",
            _ => $"{DisplayName} does something.",
        });
    }

    public void PerformSignature(Signature sig)
    {
        if (Party == null) return;
        switch (sig)
        {
            case Signature.Slam:
                var victims = Party.AdventurersWithin(GlobalPosition, TelegraphRules.SlamRadius).ToList();
                if (victims.Count > 0)
                {
                    var slam = Attack with { MinDamage = Attack.MinDamage * 1.4f, MaxDamage = Attack.MaxDamage * 1.4f, OnHit = Attack.OnHit.Append(new StatusApplication(StatusKind.Stun, 1.2f, 0)).ToArray() };
                    foreach (var v in victims) OnDealtDamage(v.ReceiveAttack(Stats, slam, $"{DisplayName}'s slam", this));
                }
                else EventBus.Instance.Log("The ground shakes, but no one is in reach.");
                break;
            case Signature.Volley:
                Fire(Attack, -14f); Fire(Attack, 0f); Fire(Attack, 14f);
                break;
            case Signature.Charge:
                var charge = Attack with { MinDamage = Attack.MinDamage * 2f, MaxDamage = Attack.MaxDamage * 2f, OnHit = Attack.OnHit.Append(new StatusApplication(StatusKind.Stun, 1f, 0)).ToArray() };
                if (HasTarget) OnDealtDamage(Target!.ReceiveAttack(Stats, charge, $"{DisplayName}'s charge", this));
                break;
            case Signature.Summon:
                var builder = Main.Instance!.Builder;
                var summonId = BossRules.SummonFor(Profile.SummonId, Floor);
                var alive = GetParent().GetChildren().OfType<Enemy>().Count(e => e.IsAlive && e.Profile.Id == summonId);
                var spawned = 0;
                for (var i = 0; i < 2 && alive + spawned < 4; i++)
                {
                    var offset = new Vector3(i == 0 ? 1.5f : -1.5f, 0, 1f);
                    if (builder.SpawnEnemy(summonId, GlobalPosition + offset, Floor) is { } minion) { minion.ForceAggro(); spawned++; }
                }
                if (spawned > 0) EventBus.Instance.Log($"{spawned} {(spawned == 1 ? "creature answers" : "creatures answer")} the call.");
                break;
        }
    }

    // ---- damage ------------------------------------------------------------------------------

    private bool _halfSaid; // a boss speaks its middle line once

    public DamageResult ReceiveAttack(Stats attackerStats, AttackProfile attack, HitContext ctx, Random rng, string attackerName)
    {
        if (!IsAlive || Untargetable) return DamageResult.Miss(attack.Type);
        _lastHitKind = attack.Kind;
        var result = HitResolver.Resolve(attackerStats, Stats, Effects, attack, ctx, rng);
        if (!result.Hit) return result;
        if (Profile.Has(EliteAffix.Juggernaut)) Effects.Remove(StatusKind.Stun); // nothing stuns a Juggernaut
        Hp = Math.Max(HpFloor, Hp - result.Amount);
        _flash = 0.25f;
        SinceHurt = 0f;
        var by = Party == null ? -1 : Array.FindIndex(Party.Members, x => x.Name == attackerName); // "Brand's thorns" and "the ignition" give -1
        EventBus.Instance.RaiseEnemyHurt(this, result.Amount, FeedbackRules.FlavorOf(result, ctx.PerfectBlow), by);
        if (attack.Type == DamageType.Physical && attack.Kind == AttackKind.Melee && result.Amount > 0) Bleed(); // a blow the shield takes whole draws no blood
        if (result.IgniteBurst > 0f) IgniteAround(attackerStats, result.IgniteBurst, rng);
        if (IsBoss && !_halfSaid && BossRules.PhaseTwoAt(Hp, MaxHp)) { _halfSaid = true; EventBus.Instance.RaiseBossHalf(this); ChangeState(new RoarState()); }
        if (Hp <= 0) _dying = true;
        else { if (WindupLeft <= 0f) PlayAnim("HitReact", force: true); EventBus.Instance.PlaySfx(HurtCue); } // a light hit mid-wind-up flashes but leaves the telegraph clip running
        if (Hp > 0 && State.Unaware) ChangeState(new ChaseState());
        else if (!_fled && Profile.FleeHpFraction > 0 && Hp / MaxHp < Profile.FleeHpFraction && State is not FleeState)
        {
            _fled = true;
            ChangeState(new FleeState());
        }
        return result;
    }

    /// <summary>Ignite: the Burn that just landed on this poisoned body bursts into every other living enemy within <see cref="CombatRules.IgniteRadius"/>.</summary>
    private void IgniteAround(Stats attackerStats, float burst, Random rng)
    {
        EventBus.Instance.Log($"{DisplayName} ignites!");
        HitFx.SpellBurst(GetParent(), GlobalPosition + Vector3.Up * 0.9f, new Color("#ff8a20"));
        var fire = new AttackProfile { MinDamage = burst, MaxDamage = burst, Type = DamageType.Fire, Kind = AttackKind.Spell };
        foreach (var other in GetTree().GetNodesInGroup("enemies").OfType<Enemy>().ToArray())
        {
            if (other == this || !other.IsAlive || !IsInstanceValid(other)) continue;
            if (other.GlobalPosition.DistanceTo(GlobalPosition) > Adventure.Fortune.FortuneRules.IgniteRadius(Game.Instance?.Adventure, CombatRules.IgniteRadius)) continue; // Ember Crown: a 4 m nova
            other.ReceiveAttack(attackerStats, fire, new HitContext { DefenderStunned = true }, rng, "the ignition");
        }
    }

    /// <summary>A blade is about to land here, travelling this way: the next melee blow bleeds from that spot, along the cut.</summary>
    public void AimBlood(Vector3 at, Vector3 along) => _bloodAt = (at, along);
    private (Vector3 at, Vector3 dir)? _bloodAt;

    /// <summary>Blood from a melee blow, thrown toward the nearest adventurer (the enemy is not told who struck it) unless a blade marked the spot.</summary>
    private void Bleed()
    {
        if (_bloodAt is { } cut)
        {
            _bloodAt = null;
            HitFx.Blood(GetParent(), cut.at, cut.dir);
            EventBus.Instance.RaiseHitFx(Net.HitFxKind.Blood, cut.at, cut.dir, this);
            return;
        }
        var chest = GlobalPosition + Vector3.Up * 0.9f * Profile.Scale;
        var toward = Party?.NearestAlive(GlobalPosition) is { } adv ? adv.GlobalPosition - GlobalPosition : -GlobalTransform.Basis.Z;
        var flat = new Vector3(toward.X, 0f, toward.Z);
        flat = flat.LengthSquared() > 1e-6f ? flat.Normalized() : Vector3.Forward;
        var at = chest + flat * 0.2f * Profile.Scale; // from the side that faces the striker
        HitFx.Blood(GetParent(), at, flat);
        EventBus.Instance.RaiseHitFx(Net.HitFxKind.Blood, at, flat, this); // a dedicated server relays it to its clients
    }

    public void ApplyStatus(StatusApplication status)
    {
        if (!IsAlive) return;
        if (status.Kind == StatusKind.Stun && Profile.Has(EliteAffix.Juggernaut)) return;
        Effects.Apply(status);
    }

    private bool _fled;

    /// <summary>Pack hunters wake their idle kin nearby when they notice the party.</summary>
    public void AlertPack()
    {
        if (!Profile.PackHunter) return;
        foreach (var other in GetParent().GetChildren().OfType<Enemy>())
            if (other != this && other.IsAlive && other.Profile.Id == Profile.Id && other.State is IdleState && other.Group == null && other.GlobalPosition.DistanceTo(GlobalPosition) < 12f)
                other.ChangeState(new ChaseState());
    }

    /// <summary>The noise of one enemy joining a fight rouses anything unaware nearby, so rooms answer as a whole.</summary>
    public void WakeNearby(float radius = NoiseRadius)
    {
        if (GetParent() is not { } parent) return;
        foreach (var other in parent.GetChildren().OfType<Enemy>())
            if (other != this && other.IsAlive && other.State.Unaware && other.GlobalPosition.DistanceTo(GlobalPosition) < radius
                && Main.Instance?.Builder.IsUnderAt(other.GlobalPosition) == Main.Instance?.Builder.IsUnderAt(GlobalPosition))
                other.ChangeState(new ChaseState());
    }

    public void RestoreFrom(Save.EnemyDto dto)
    {
        Hp = Math.Clamp(dto.Hp, 1, MaxHp);
        if (IsBoss && BossRules.PhaseTwoAt(Hp, MaxHp)) { _halfSaid = true; EnterPhaseTwo(silent: true); } // loaded below half: already enraged, no second roar
        EmbeddedArrows = dto.EmbeddedArrows;
        GlobalPosition = new Vector3(dto.X, dto.Y, dto.Z);
        if (IsNodeReady()) RestoreStuckArrows(); // else _Ready draws them
    }

    public void Kill()
    {
        if (!IsAlive) return;
        Hp = 0;
        _dying = true;
    }

    public VictimKind HazardVictimKind => IsBoss ? VictimKind.Boss : VictimKind.Enemy;

    private bool _environmentalKill;
    /// <summary>The death was already told (<see cref="KillByEnvironment"/> quiet): no "dies" line.</summary>
    private bool _quietDeath;

    /// <summary>The dungeon itself caught this creature. Regulars die (no loot; XP if a member saw it); bosses stagger.</summary>
    public void ReceiveHazard(HazardDamage kind, HazardOutcome outcome, string sourceName, int hazardIndex)
    {
        if (!IsAlive) return;
        if (outcome.Lethal) { KillByEnvironment(sourceName, kind); return; }
        var amount = MaxHp * outcome.HpFraction;
        Hp = Math.Max(1, Hp - amount);
        _flash = 0.25f;
        SinceHurt = 0f;
        EventBus.Instance.RaiseEnemyHurt(this, amount, HitFlavor.Hit, -1);
        if (outcome.StunSeconds > 0 && !Profile.Has(EliteAffix.Juggernaut)) Effects.Apply(new StatusApplication(StatusKind.Stun, outcome.StunSeconds, 0));
        PlayAnim("HitReact", force: true);
        EventBus.Instance.Log($"{sourceName} staggers {DisplayName} for {amount:0}.");
    }

    /// <summary>
    /// An environmental kill: the death sequence without the loot, and only the XP if the party was close enough to count it.
    /// <paramref name="quiet"/>: the caller has already told it (a slag cart's rider thrown under it), so neither the hazard's
    /// line nor the "dies" line is logged; listeners still hear of the kill.
    /// </summary>
    public void KillByEnvironment(string sourceName, HazardDamage kind, bool quiet = false)
    {
        if (!IsAlive || DebugHazardProof) return;
        _environmentalKill = true;
        _quietDeath = quiet;
        if (!quiet) EventBus.Instance.Log($"{sourceName} {HazardRules.Verb(kind)} {DisplayName}.");
        EventBus.Instance.RaiseEnemyKilledByHazard(this, sourceName);
        Kill();
    }

    public void OnDeath()
    {
        PlayAnim("Death", force: true);
        EventBus.Instance.PlaySfx(DeathCue);
        if (IsBoss) EventBus.Instance.PlaySfx("boss");
        if (!_quietDeath) EventBus.Instance.Log(IsBoss ? $"{DisplayName} falls! The way down is open." : $"{DisplayName} dies.");
        CollisionLayer = 0;
        CollisionMask = 1 | Dungeon.Props.Door.SafeDoorBarrierLayer; // the world, and the open safe door's barrier
        _material.AlbedoColor = _baseColor.Darkened(0.6f);
        Effects.Clear();

        if (!_environmentalKill || Party?.Active.Any(a => !a.Downed && a.GlobalPosition.DistanceTo(GlobalPosition) <= 10f) == true) Party?.AwardXp((int)MathF.Round(Profile.ScaledXp(Floor) * (IsElite ? EliteRules.XpMultiplier : 1f)));
        Group?.OnMemberDied(this);
        EventBus.Instance.RaiseEnemyDied(this);
        if (IsElite) EventBus.Instance.RaiseEliteSlain(this);
        if (IsElite && !Net.NetSession.IsClient) DeathEffects(); // before the hazard return: a Press kill still bursts or splits
        if (_environmentalKill) { if (IsBoss) Main.Instance?.OnBossDefeated(Floor); return; } // the dungeon's kills leave no loot
        if (_noCorpse) return; // a bomber leaves nothing

        var cat = Game.Instance.Catalog;
        var level = TierRules.ItemLevel(Floor);
        if (CarriesJailKey && cat.TryBase("item.iron_key", out _)) Drop(cat.Create("item.iron_key"), new Vector3(0, 0, 0.5f)); // the jailer's key, whatever else it had
        if (IsHorde && _rng.NextDouble() > 0.04) return; // fifty of them would bury the floor in bones
        if (IsReinforcement && !IsElite && _rng.NextDouble() > 0.15) return; // an endless stream must not be a loot farm; an elite in it still pays
        if (!IsHorde && _rng.NextDouble() < 0.5 && cat.TryBase("item.bone_shard", out _)) Drop(cat.Create("item.bone_shard"), Vector3.Zero);
        var coins = IsBoss ? CoinRules.BossCoins(TierRules.TierIndex(Floor) + 1) : IsElite ? CoinRules.ChestCoins(Floor, _rng) : CoinRules.EnemyCoins(Floor, _rng);
        if (coins > 0) Party?.SpawnCoins(coins, GlobalPosition + Vector3.Up * 0.4f + new Vector3(0.3f, 0, -0.5f));
        var tableId = IsBoss ? Adventure.Fortune.ChestRules.BossTable : IsElite ? "table.elite" : "table.enemy"; // fortune: the boss table (3 rolls, no common) two item levels up; elites: table.elite
        if (cat.Tables.TryGetValue(tableId, out var table))
        {
            var drops = IsBoss ? LootRoller.RollMany(cat, table, level + Adventure.Fortune.ChestRules.BossItemLevelBonus, _rng) : LootRoller.RollMany(cat, table, level, _rng);
            for (var i = 0; i < drops.Count; i++) Drop(drops[i], new Vector3(-0.6f + i * 0.6f, 0, 0.4f));
        }
        var arrows = (EmbeddedArrows + 1) / 2;
        if (arrows > 0 && cat.TryBase("item.arrow", out _)) Drop(cat.Create("item.arrow", arrows), new Vector3(0.6f, 0, -0.3f));

        if (IsBoss) Main.Instance?.OnBossDefeated(Floor);
    }

    /// <summary>Volatile bursts (fire in 4 m, 60% of its hit, Burn); Splitting leaves two of the tier's horde brutes. Server only.</summary>
    private void DeathEffects()
    {
        if (Profile.Has(EliteAffix.Volatile) && Party != null)
        {
            EventBus.Instance.Log($"{DisplayName} bursts!");
            var burst = Attack with
            {
                MinDamage = Attack.MinDamage * EliteRules.VolatileFraction, MaxDamage = Attack.MaxDamage * EliteRules.VolatileFraction, Type = DamageType.Fire, Kind = AttackKind.Spell,
                OnHit = new[] { new StatusApplication(StatusKind.Burn, EliteRules.VolatileBurnSeconds, Math.Max(1f, Attack.MaxDamage * 0.15f)) },
            };
            foreach (var v in Party.AdventurersWithin(GlobalPosition, EliteRules.VolatileRadius).ToList()) v.ReceiveAttack(Stats, burst, $"{DisplayName}'s death");
            HitFx.SpellBurst(GetParent(), GlobalPosition + Vector3.Up * 0.8f, new Color(1f, 0.5f, 0.1f));
            Dungeon.Props.Tremor.ShakeOnly(0.05f, 0.4f);
        }
        if (Profile.Has(EliteAffix.Splitting) && Main.Instance?.Builder is { } builder && EliteRules.HordeBruteFor(builder.Roster, TierRules.TierIndex(Floor)) is { } brute)
        {
            EventBus.Instance.Log($"{DisplayName} splits!");
            for (var i = 0; i < EliteRules.SplitCount; i++)
                if (builder.SpawnEnemy(brute, GlobalPosition + (i == 0 ? Vector3.Left : Vector3.Right) * 0.8f, Floor) is { } b) { b.SetSwarmDetail(); b.ForceAggro(); }
        }
    }

    private void Drop(ItemInstance item, Vector3 offset)
    {
        if (LootDropScene?.Instantiate() is not LootDrop drop) return;
        drop.Item = item;
        GetParent().AddChild(drop);
        drop.GlobalPosition = GlobalPosition + Vector3.Up * 0.4f + offset;
        EventBus.Instance.RaiseLootSpawned(drop);
    }
}
