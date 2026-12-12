using DungeonCrawler.Core;
using DungeonCrawler.Dungeon;
using DungeonCrawler.Dungeon.Generation;
using DungeonCrawler.Dungeon.Props;
using DungeonCrawler.Party;
using DungeonCrawler.Save;
using Godot;

namespace DungeonCrawler.Adventure.Objectives;

/// <summary>
/// The broken portal generator. Its regulators, one lever each in rooms about the floor, shield it; once every one is pulled it
/// takes <see cref="PortalGeneratorRules.Blows"/> counted blows and breaks, and the stairs open (no reward chest: the way down is
/// the reward). While it runs the villain's reinforcement portals come sooner and faster, the more regulators still hold
/// (<see cref="PortalSpawner"/>); once broken they stand down for the floor. A wipe keeps the regulators pulled and the blows landed.
/// </summary>
public partial class PortalGeneratorController : ObjectiveController
{
    /// <summary>Bit i set when regulator i stands pulled.</summary>
    public int Pulled { get; private set; }
    /// <summary>How many regulators the floor has (two or three).</summary>
    public int Count => Layout.Objective?.Regulators.Count ?? 0;
    /// <summary>The regulators still holding the shield up.</summary>
    public int Holding => PortalGeneratorRules.Holding(Pulled, Count);
    /// <summary>Blows that counted (landed with no regulator holding).</summary>
    public int BlowsLanded { get; private set; }
    /// <summary>The generator still runs (the reinforcements' pace and the wild portals hang on it).</summary>
    public bool Running => !Completed;
    public GridPos GeneratorCell => Layout.Objective?.Generator ?? default;
    public PortalGeneratorProp? Prop { get; private set; }
    /// <summary>The wild portals the running generator throws open about the floor (every role: the server runs them, a client shows them).</summary>
    public WildPortals? Wild { get; private set; }
    public IReadOnlyList<Lever> Regulators => _levers;
    /// <summary>A regulator was pulled or a blow counted (server): raised after the state moved, so a listener reads it as it now stands.</summary>
    public event Action? Changed;

    private readonly List<Lever> _levers = new();

    public const string BrokenHud = "The generator is broken. Take the stairs.";
    /// <summary>The rules' line while it runs; once broken a line of its own, so the HUD notices the change and drops the objective.</summary>
    public override string HudText => Completed ? BrokenHud : PortalGeneratorRules.Hud(Count - Holding, Count);

    public override void Build(DungeonBuilder builder, Node3D root)
    {
        var objective = Layout.Objective!;
        if (objective.Generator is { } cell)
        {
            Prop = builder.SpawnPortalGenerator(root, cell);
            Prop.Controller = this;
        }
        for (var i = 0; i < objective.Regulators.Count; i++)
            _levers.Add(builder.SpawnLever(root, objective.Regulators[i], FloorContents.ExtraIndexBase + i, toggle: false, label: "regulator"));
        Wild = new WildPortals();
        Wild.Setup(this, builder);
        AddChild(Wild);
        Apply();
    }

    public override void OnLever(int index, bool pulled)
    {
        if (Net.NetSession.IsClient || !pulled || Completed || index < 0 || index >= Count || (Pulled & (1 << index)) != 0) return;
        Pulled |= 1 << index;
        var holding = Holding;
        EventBus.Instance.Log(holding > 0
            ? $"A regulator shuts down. {holding} still hold{(holding == 1 ? "s" : "")} the generator."
            : "The last regulator shuts down. The generator's shield fails.");
        Raise(ObjectiveTrigger.RegulatorPulled, index.ToString());
        if (holding == 0) { Prop?.SetShielded(false); Prop?.Tell("unshielded"); }
        Changed?.Invoke();
        RefreshHud();
    }

    /// <summary>
    /// A blow on the generator (server): false, and nothing counted, while a regulator holds or once the last blow has landed. The last
    /// counted blow breaks it, deferred: a blow can land inside a physics callback (a projectile's BodyEntered), so the break and every
    /// <see cref="Changed"/> listener (the wild portals collapsing) run after it, as the barricade's cut does. That blow is counted at once,
    /// so a ninth cannot break it twice.
    /// </summary>
    public bool Strike(Adventurer? by)
    {
        if (Net.NetSession.IsClient || Completed || Holding > 0 || BlowsLanded >= PortalGeneratorRules.Blows) return false;
        BlowsLanded++;
        if (BlowsLanded < PortalGeneratorRules.Blows) { Changed?.Invoke(); return true; }
        var name = by?.State.Name;
        Callable.From(() => { if (IsInstanceValid(this) && !IsQueuedForDeletion() && Instance == this) Break(name); }).CallDeferred(); // a wipe or floor change in the gap: the old floor's controller breaks nothing
        return true;
    }

    /// <summary>The eighth blow's break (or <see cref="Hurry"/>'s): raised once; <see cref="Changed"/> follows <see cref="ObjectiveController.Complete"/>, so a listener reads it broken.</summary>
    private void Break(string? by)
    {
        if (Completed) return;
        Prop?.ShowBroken();
        Prop?.Tell("broken");
        EventBus.Instance.Log($"{by ?? "The party"} breaks the portal generator. Its light goes out.");
        Raise(ObjectiveTrigger.GeneratorBroken);
        Complete();
        PortalSpawner.Instance?.RefreshSilence(); // the reinforcements stand down now, not at the next two-second check
        Changed?.Invoke();
    }

    /// <summary>A wild portal threw a hero (server): the villain may crow about it.</summary>
    public void NoteJump(string who) => Raise(ObjectiveTrigger.PortalJump, who);

    protected override void Tick(float dt, Main main) { }

    /// <summary>Every regulator lever and the machine as the state says, quietly (a build, a load, the server's word).</summary>
    private void Apply()
    {
        for (var i = 0; i < _levers.Count; i++) _levers[i].SetPulled((Pulled & (1 << i)) != 0);
        if (Completed) Prop?.ShowBroken(quiet: true);
        else Prop?.SetShielded(Holding > 0);
    }

    public override ObjectiveStateDto Capture()
    {
        var dto = base.Capture();
        dto.RegulatorsPulled = Pulled;
        dto.GeneratorBlows = BlowsLanded;
        return dto;
    }

    public override void Restore(ObjectiveStateDto dto)
    {
        if (!PortalGeneratorRules.Owns(dto)) { GD.PushWarning($"[objective] the portal generator ignores a saved state of kind '{dto.Kind}'"); return; } // another objective's state: nothing of it is ours
        base.Restore(dto);
        Pulled = (dto.RegulatorsPulled ?? 0) & ((1 << Count) - 1);
        BlowsLanded = Completed ? PortalGeneratorRules.Blows : Math.Clamp(dto.GeneratorBlows ?? 0, 0, PortalGeneratorRules.Blows - 1); // a whole machine always has one blow to go (the last one breaks it)
        Apply();
    }

    /// <summary>A client (or a late joiner) takes the server's state: the same as a load (another kind's state ignored), lever handles and the machine's look with it.</summary>
    public override void ApplyNet(ObjectiveStateDto dto) => Restore(dto);

    /// <summary>Pull every regulator and land the blows that break it (tests).</summary>
    public override void Hurry()
    {
        for (var i = 0; i < _levers.Count && !Completed; i++)
        {
            if (!_levers[i].Pulled) _levers[i].Pull();
            if ((Pulled & (1 << i)) == 0) OnLever(i, true); // a lever that did not reach us (another controller is the instance)
        }
        var by = Main.Instance?.Party is { HasBodies: true } party ? party.Lead : null;
        while (!Completed && Strike(by)) { }
        if (!Completed && Holding == 0 && BlowsLanded >= PortalGeneratorRules.Blows) Break(by?.State.Name); // at once, not deferred: a test reads it broken on the next line
    }
}
