using DungeonCrawler.Characters;
using DungeonCrawler.Combat;
using DungeonCrawler.Core;
using DungeonCrawler.Net;
using Godot;

namespace DungeonCrawler.Dungeon.Props;

/// <summary>
/// The broken portal generator (floor objective): a ring frame about 2.4 m tall on a stone plinth, an emissive core in its
/// middle, all built in code. Green and steady behind a pale shield while a regulator holds (<see cref="SetShielded"/>), flickering once
/// none does, dark and split in two when broken (<see cref="ShowBroken"/>). Solid (layer 1) and something to hit (layer 4) until broken,
/// then only solid. The server judges a blow through its <see cref="Controller"/> (<see cref="Adventure.Objectives.PortalGeneratorController.Strike"/>);
/// a blow the regulators turn sparks and does not count. The server tells "struck", "unshielded" and "broken" (<see cref="NetRefs.Generator"/>);
/// a client's copy only shows them.
/// </summary>
public partial class PortalGeneratorProp : StaticBody3D, ICombatTarget
{
    const float PlinthHeight = 0.4f, Radius = 1.0f, Bar = 0.2f;
    /// <summary>Segments around the ring: half of them on each side, which part when it breaks.</summary>
    const int Segments = 16;
    /// <summary>The shortest gap between two "The regulators still hold it." lines.</summary>
    const double HoldLogSeconds = 4.0;

    static readonly Color Green = new(0.35f, 1f, 0.45f);

    /// <summary>The objective that judges its blows (server); null on a bare copy.</summary>
    public Adventure.Objectives.PortalGeneratorController? Controller { get; set; }
    /// <summary>A regulator still holds: blows spark off the shield.</summary>
    public bool Shielded { get; private set; } = true;
    public bool Broken { get; private set; }
    /// <summary>The middle of the ring, where blows land and its sounds come from.</summary>
    public Vector3 CorePoint => ToGlobal(new Vector3(0, PlinthHeight + Radius, 0));

    private Node3D _left = null!, _right = null!;
    private MeshInstance3D _shield = null!;
    private OmniLight3D _light = null!;
    private GpuParticles3D _sparks = null!;
    private readonly StandardMaterial3D _core = new() { AlbedoColor = Green, EmissionEnabled = true, Emission = Green, EmissionEnergyMultiplier = 3f };
    private float _flicker, _flash;
    private double _lastHoldLog = double.NegativeInfinity;

    public PortalGeneratorProp()
    {
        Name = "PortalGenerator";
        CollisionLayer = 1u | 4u;
        CollisionMask = 0;
    }

    public override void _Ready()
    {
        var stone = DungeonBuilder.Material("", new Color(0.36f, 0.34f, 0.33f), 1f);
        var iron = new StandardMaterial3D { AlbedoColor = new Color(0.22f, 0.22f, 0.24f), Metallic = 0.7f, Roughness = 0.45f };
        AddChild(new MeshInstance3D { Name = "Plinth", Mesh = new BoxMesh { Size = new Vector3(2.6f, PlinthHeight, 1.4f) }, MaterialOverride = stone, Position = new Vector3(0, PlinthHeight / 2f, 0) });
        AddChild(new CollisionShape3D { Shape = new BoxShape3D { Size = new Vector3(2.6f, PlinthHeight, 1.4f) }, Position = new Vector3(0, PlinthHeight / 2f, 0) });
        AddChild(new CollisionShape3D { Shape = new BoxShape3D { Size = new Vector3(2f * Radius + Bar, 2f * Radius + Bar, 0.5f) }, Position = new Vector3(0, PlinthHeight + Radius, 0) });
        // the ring, in two halves of segments that part when it breaks; a foot under each half
        _left = new Node3D { Name = "Left" };
        _right = new Node3D { Name = "Right" };
        AddChild(_left);
        AddChild(_right);
        var centre = new Vector3(0, PlinthHeight + Radius, 0);
        var length = Mathf.Tau * Radius / Segments * 1.08f;
        for (var k = 0; k < Segments; k++)
        {
            var a = (k + 0.5f) * Mathf.Tau / Segments;
            var at = centre + new Vector3(Mathf.Cos(a) * Radius, Mathf.Sin(a) * Radius, 0);
            var half = Mathf.Cos(a) < 0f ? _left : _right;
            half.AddChild(new MeshInstance3D { Mesh = new BoxMesh { Size = new Vector3(length, Bar, 0.32f) }, MaterialOverride = iron, Transform = new Transform3D(new Basis(Vector3.Back, a + Mathf.Pi / 2f), at) });
        }
        foreach (var (half, side) in new[] { (_left, -1f), (_right, 1f) })
            half.AddChild(new MeshInstance3D { Mesh = new BoxMesh { Size = new Vector3(0.25f, 0.5f, 0.4f) }, MaterialOverride = iron, Position = new Vector3(side * 0.55f, PlinthHeight + 0.2f, 0) });
        AddChild(new MeshInstance3D { Name = "Core", Mesh = new SphereMesh { Radius = 0.32f, Height = 0.64f }, MaterialOverride = _core, Position = centre });
        _shield = new MeshInstance3D
        {
            Name = "Shield", Mesh = new CylinderMesh { TopRadius = Radius - Bar / 2f, BottomRadius = Radius - Bar / 2f, Height = 0.04f },
            MaterialOverride = new StandardMaterial3D { AlbedoColor = new Color(0.5f, 1f, 0.6f, 0.22f), Transparency = BaseMaterial3D.TransparencyEnum.Alpha, ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded, CullMode = BaseMaterial3D.CullModeEnum.Disabled },
            Position = centre, RotationDegrees = new Vector3(90f, 0, 0),
        };
        AddChild(_shield);
        _light = new OmniLight3D { LightColor = Green, LightEnergy = 2.2f, OmniRange = 8f, ShadowEnabled = false, Position = centre };
        AddChild(_light);
        _sparks = new GpuParticles3D
        {
            Amount = 28, Lifetime = 0.5, OneShot = true, Explosiveness = 1f, Emitting = false, Position = centre + new Vector3(0, 0, 0.3f),
            ProcessMaterial = new ParticleProcessMaterial { Direction = Vector3.Back, Spread = 75f, InitialVelocityMin = 2f, InitialVelocityMax = 5f, Gravity = new Vector3(0, -9f, 0), ScaleMin = 0.4f, ScaleMax = 1f },
            DrawPass1 = new QuadMesh { Size = new Vector2(0.08f, 0.08f) },
            MaterialOverride = new StandardMaterial3D { AlbedoColor = new Color(0.85f, 1f, 0.8f), EmissionEnabled = true, Emission = new Color(0.8f, 1f, 0.6f), EmissionEnergyMultiplier = 4f, BillboardMode = BaseMaterial3D.BillboardModeEnum.Particles, ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded },
        };
        AddChild(_sparks);
        Look();
    }

    public override void _Process(double delta)
    {
        if (Broken || _light == null) return;
        var dt = (float)delta;
        _flash = Math.Max(0f, _flash - dt * 4f);
        var energy = 1f;
        if (!Shielded)
        {   // running wild: a ragged flicker
            _flicker += dt * 13f;
            energy = 0.55f + 0.45f * Mathf.Abs(Mathf.Sin(_flicker) * Mathf.Sin(_flicker * 2.3f + 1f));
        }
        _core.EmissionEnergyMultiplier = 3f * energy + 4f * _flash;
        _light.LightEnergy = 2.2f * energy + 3f * _flash;
    }

    public string DisplayName => "portal generator";
    public bool IsAlive => !Broken;
    public bool IsUnaware => false;
    public bool IsCreature => false;
    public void ApplyStatus(StatusApplication status) { }

    /// <summary>
    /// Any blow, blade, arrow or spell, is one blow: counted once no regulator holds (the owner says), else turned by the shield with a spark
    /// and, at most every <see cref="HoldLogSeconds"/>, the line that says why. A client's copy is never hit (the server swings for it).
    /// </summary>
    public DamageResult ReceiveAttack(Stats attackerStats, AttackProfile attack, HitContext ctx, Random rng, string attackerName)
    {
        if (Broken || NetSession.IsClient) return DamageResult.Miss(attack.Type);
        var by = Main.Instance?.Party?.Adventurers.FirstOrDefault(a => a.State.Name == attackerName);
        var counted = Controller?.Strike(by) == true;
        if (!Broken) { ShowStruck(); Tell("struck"); }
        if (!counted)
        {
            var now = Time.GetTicksMsec() / 1000.0;
            if (Controller is { Holding: > 0 } && now - _lastHoldLog >= HoldLogSeconds) { _lastHoldLog = now; EventBus.Instance.Log("The regulators still hold it."); } // not a blow after the last, in the frame before the break shows
            return new DamageResult(true, false, true, false, 0, attack.Type, Array.Empty<StatusApplication>());
        }
        return new DamageResult(true, false, false, false, 1, attack.Type, Array.Empty<StatusApplication>());
    }

    /// <summary>Shielded (a regulator holds) or open to blows; standing whole either way (a restore can stand a broken one again). Every role.</summary>
    public void SetShielded(bool shielded)
    {
        Shielded = shielded;
        Broken = false;
        Look();
    }

    /// <summary>Broken: dark, split in two, nothing to hit (still solid). Every role; quiet when <paramref name="quiet"/> (a load, a late join).</summary>
    public void ShowBroken(bool quiet = false)
    {
        if (Broken) return;
        Broken = true;
        Shielded = false;
        Look();
        if (quiet || !IsInsideTree()) return;
        _sparks.Restart();
        Audio.Synth.PlayAt(GetParent(), Audio.Synth.Rumble(), CorePoint, -2f, 40f, 0.8f);
    }

    /// <summary>A blow landed: a spark and a knock, pale off the shield or a flare of the core. Every role (a client's on the server's "struck").</summary>
    public void ShowStruck()
    {
        if (Broken || !IsInsideTree()) return;
        _flash = 1f;
        _sparks.Restart();
        Audio.Synth.PlayAt(GetParent(), Audio.Synth.Thud(), CorePoint, -6f, 30f, Shielded ? 1.8f : 1.1f);
    }

    /// <summary>The look the state asks for: the shield, the halves together or parted, the core lit or dark, and whether it can be hit.</summary>
    private void Look()
    {
        if (_light == null) return; // not built yet: _Ready applies it
        _shield.Visible = Shielded && !Broken;
        var part = Broken ? 1f : 0f;
        _left.Transform = new Transform3D(new Basis(Vector3.Back, 0.3f * part), new Vector3(-0.35f * part, -0.3f * part, 0));
        _right.Transform = new Transform3D(new Basis(Vector3.Back, -0.3f * part), new Vector3(0.35f * part, -0.3f * part, 0));
        _core.AlbedoColor = Broken ? new Color(0.08f, 0.1f, 0.08f) : Green;
        _core.EmissionEnabled = !Broken;
        _core.EmissionEnergyMultiplier = 3f;
        _light.Visible = !Broken;
        _light.LightEnergy = 2.2f;
        SetDeferred(CollisionObject3D.PropertyName.CollisionLayer, Broken ? 1u : 1u | 4u); // a blow can land inside a physics query
    }

    /// <summary>The server tells the clients (and the tests) what happened to it.</summary>
    public void Tell(string what)
    {
        if (!NetSession.IsClient) EventBus.Instance?.RaisePropChanged(NetRefs.Generator, what);
    }
}
