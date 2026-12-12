using DungeonCrawler.Adventure.Objectives;
using DungeonCrawler.Dungeon;
using DungeonCrawler.Dungeon.Generation;
using Godot;

namespace DungeonCrawler.Core;

/// <summary>
/// --test-objective=portalgenerator's own steps (the switch in <see cref="RunObjectiveTest"/> calls them): every regulator but one pulled by
/// its lever, the floor saved and reloaded (any count of regulators); the last pulled and three blows landed, saved and reloaded again
/// (the blows, the levers and the dropped shield kept, the stairs still sealed); then one real swing of the lead's (<see cref="Party.Adventurer.Attack"/>,
/// the player's own path) counts as the fourth blow before <see cref="PortalGeneratorController.Hurry"/> ends it.
/// </summary>
public partial class DebugTools
{
    private int _generatorBlowsBefore;
    private int _generatorSwings;
    private double _generatorSwingAt;

    /// <summary>The floor captured, round-tripped through the save file's JSON, its clocks restarted as a wipe does, and rebuilt (the wipe's own reload).</summary>
    private void GeneratorSaveAndReload(Main main, Node3D root, FloorLayout layout, PortalGeneratorController gen, string what)
    {
        var floorDto = Save.FloorStateCapture.Capture(root, layout, main.Builder.Contents, main.Exploration!);
        var json = Save.SaveFormat.Serialize(new Save.SaveData { Floors = { [Game.Instance.CurrentFloor] = floorDto } });
        var back = Save.SaveFormat.Deserialize(json).Floors[Game.Instance.CurrentFloor];
        WipeRules.RestartClocks(back.Objective);
        GD.Print($"[objective] generator saved {what}: pulled={back.Objective?.RegulatorsPulled} blows={back.Objective?.GeneratorBlows} completed={back.Objective?.Completed}; reloading the floor");
        Game.Instance.Floors[Game.Instance.CurrentFloor] = back;
        _generatorPulledBefore = gen.Pulled;
        _generatorBlowsBefore = gen.BlowsLanded;
        _generatorReloadAt = _elapsed;
        Game.Instance.ReloadFloor();
    }

    /// <summary>
    /// The first look at the floor: a shielded blow that does not count, then every regulator but the last by its lever (the HUD one short),
    /// the net proof, and the mid-way save and reload. False (and failed) on a miss.
    /// </summary>
    private bool GeneratorFirstSteps(Main main, Node3D root, FloorLayout layout, PortalGeneratorController gen, Action<string> fail)
    {
        var levers = root.GetChildren().OfType<Dungeon.Props.Lever>().Where(l => l.IsObjectiveLever).ToList();
        GD.Print($"[objective] generator at {gen.GeneratorCell}: prop={(gen.Prop != null)} shielded={gen.Prop?.Shielded} regulators={gen.Count} levers={levers.Count} hud=\"{gen.HudText}\"");
        if (gen.Prop is not { } prop || prop.GetParent() != root) { fail("no generator prop"); return false; }
        if (gen.Count < 2 || levers.Count != gen.Count || gen.Regulators.Count != gen.Count) { fail($"{levers.Count} regulator levers for {gen.Count} regulators"); return false; }
        if (!prop.Shielded || gen.Holding != gen.Count) { fail("the generator is not shielded at the start"); return false; }
        // a blow while the regulators hold: it sparks, says why, and does not count
        var lead = main.Party.Lead;
        var blow = prop.ReceiveAttack(lead.State.Stats, lead.State.WeaponProfile.ToAttack(), new Combat.HitContext(), main.Party.Rng, lead.State.Name);
        GD.Print($"[objective] shielded blow: hit={blow.Hit} blocked={blow.Blocked} amount={blow.Amount} blows={gen.BlowsLanded}");
        if (gen.BlowsLanded != 0 || !blow.Blocked) { fail("a blow counted while the regulators hold"); return false; }
        // every regulator but the last, the honest way: their levers
        for (var i = 0; i < gen.Count - 1; i++) gen.Regulators[i].Pull();
        var want = (1 << (gen.Count - 1)) - 1;
        GD.Print($"[objective] pulled {gen.Count - 1} of {gen.Count}: mask={gen.Pulled} holding={gen.Holding} shielded={prop.Shielded} hud=\"{gen.HudText}\"");
        if (gen.Pulled != want || gen.Holding != 1 || !prop.Shielded || !_objectiveTriggers.Contains(ObjectiveTrigger.RegulatorPulled)) { fail("the regulators did not answer their levers"); return false; }
        if (!GeneratorNetProof(gen, fail)) return false;
        // Review Focus 1: save and load mid-objective, for any count of regulators (a floor of two included); the regulators must come back pulled, the stairs still sealed
        GeneratorSaveAndReload(main, root, layout, gen, "mid-way");
        return true;
    }

    /// <summary>After the mid-way reload: kept as saved; then the last regulator, three blows through <see cref="Dungeon.Props.PortalGeneratorProp.ReceiveAttack"/>, and a second save and reload.</summary>
    private bool GeneratorAfterReload(Main main, Node3D root, FloorLayout layout, PortalGeneratorController gen, Dungeon.Stairs? stairs, Action<string> fail)
    {
        if (gen.Prop is not { } prop) { fail("no portal generator after the reload"); return false; }
        var levers = root.GetChildren().OfType<Dungeon.Props.Lever>().Where(l => l.IsObjectiveLever).OrderBy(l => l.VaultIndex).ToList();
        var shown = string.Concat(levers.Select(l => l.Pulled ? "1" : "0"));
        GD.Print($"[objective] reloaded: pulled={gen.Pulled} (was {_generatorPulledBefore}) blows={gen.BlowsLanded} levers={shown} shielded={prop.Shielded} completed={gen.Completed} stairsLocked={stairs?.Locked} hud=\"{gen.HudText}\"");
        if (gen.Pulled != _generatorPulledBefore) { fail("the reload lost the regulators"); return false; }
        if (levers.Count != gen.Count || Enumerable.Range(0, levers.Count).Any(i => levers[i].Pulled != ((gen.Pulled & (1 << i)) != 0))) { fail("the regulator levers do not stand as saved"); return false; }
        if (gen.Completed || stairs is not { Locked: true }) { fail("the reload opened the stairs"); return false; }
        if (!prop.Shielded || prop.Broken) { fail("the reloaded generator lost its shield"); return false; }
        if (!GeneratorNetProof(gen, fail)) return false;
        // the last regulator: the shield drops; three blows land and count
        gen.Regulators[gen.Count - 1].Pull();
        if (gen.Holding != 0 || prop.Shielded) { fail("the last regulator did not drop the shield"); return false; }
        var lead = main.Party.Lead;
        for (var i = 0; i < 3; i++)
        {
            var blow = prop.ReceiveAttack(lead.State.Stats, lead.State.WeaponProfile.ToAttack(), new Combat.HitContext(), main.Party.Rng, lead.State.Name);
            if (!blow.Hit || blow.Blocked) { fail($"blow {i + 1} on the bare generator did not land (hit={blow.Hit} blocked={blow.Blocked})"); return false; }
        }
        GD.Print($"[objective] the last regulator pulled and 3 blows landed: mask={gen.Pulled} blows={gen.BlowsLanded} shielded={prop.Shielded} broken={prop.Broken} hud=\"{gen.HudText}\"");
        if (gen.BlowsLanded != 3 || gen.Completed) { fail($"3 blows counted as {gen.BlowsLanded}"); return false; }
        GeneratorSaveAndReload(main, root, layout, gen, "unshielded with 3 blows");
        return true;
    }

    /// <summary>After the second reload: three blows, every lever down, the shield off, the stairs sealed. Then the lead stands before the machine and swings.</summary>
    private bool GeneratorAfterSecondReload(Main main, Node3D root, PortalGeneratorController gen, Dungeon.Stairs? stairs, Action<string> fail)
    {
        if (gen.Prop is not { } prop) { fail("no portal generator after the second reload"); return false; }
        var levers = root.GetChildren().OfType<Dungeon.Props.Lever>().Where(l => l.IsObjectiveLever).OrderBy(l => l.VaultIndex).ToList();
        var shown = string.Concat(levers.Select(l => l.Pulled ? "1" : "0"));
        var all = (1 << gen.Count) - 1;
        GD.Print($"[objective] reloaded again: pulled={gen.Pulled} blows={gen.BlowsLanded} (was {_generatorBlowsBefore}) levers={shown} shielded={prop.Shielded} broken={prop.Broken} completed={gen.Completed} stairsLocked={stairs?.Locked} hud=\"{gen.HudText}\"");
        if (gen.BlowsLanded != 3 || _generatorBlowsBefore != 3) { fail($"the reload kept {gen.BlowsLanded} blows of 3"); return false; }
        if (gen.Pulled != all || levers.Count != gen.Count || levers.Any(l => !l.Pulled)) { fail("the reload lost a regulator"); return false; }
        if (prop.Shielded || prop.Broken || !prop.IsAlive) { fail("the reloaded generator is not bare and whole"); return false; }
        if (gen.Completed || stairs is not { Locked: true }) { fail("the reload opened the stairs"); return false; }
        if (gen.HudText != PortalGeneratorRules.Hud(gen.Count, gen.Count)) { fail($"the HUD reads \"{gen.HudText}\""); return false; }
        _generatorSwings = 0;
        GeneratorSwing(main, prop);
        return true;
    }

    /// <summary>The lead before the ring, looking at its middle, and its own attack: the player's path (a solo body's blade, not a direct call).</summary>
    private void GeneratorSwing(Main main, Dungeon.Props.PortalGeneratorProp prop)
    {
        var lead = main.Party.Lead;
        lead.Teleport(prop.GlobalPosition + new Vector3(0f, 0.3f, 1.3f), prop.CorePoint);
        lead.AimAt(prop.CorePoint);
        _generatorSwings++;
        _generatorSwingAt = _elapsed;
        GD.Print($"[objective] {lead.State.Name} swings at the generator (weapon {lead.State.WeaponProfile.Kind}, ranged={lead.State.WeaponProfile.IsRanged}, {lead.GlobalPosition.DistanceTo(prop.CorePoint):0.00} m from its core), swing {_generatorSwings}");
        lead.Attack();
    }

    /// <summary>Waiting for the swing's blow: the fourth must come from it. True once it has (then the rest is hurried).</summary>
    private bool GeneratorRealSwingLanded(Main main, PortalGeneratorController gen, Action<string> fail)
    {
        if (gen.BlowsLanded == 4)
        {
            GD.Print($"[objective] the lead's own swing counted: blows={gen.BlowsLanded} after {_generatorSwings} swing(s)");
            return true;
        }
        if (gen.BlowsLanded != 3) { fail($"blows went from 3 to {gen.BlowsLanded} on a swing"); return false; }
        if (_elapsed - _generatorSwingAt < 1.2) return false;
        if (_generatorSwings >= 4) { fail($"{_generatorSwings} swings of the lead's and the generator counted none"); return false; }
        GeneratorSwing(main, gen.Prop!);
        return false;
    }

    /// <summary>
    /// Review Focus 2 for the portal generator: what a joiner sees comes from <see cref="Adventure.Objectives.ObjectiveController.ApplyNet"/> alone. The
    /// live controller is put back to a blank state, then given the server's mid-state, an all-pulled state with blows landed, and a broken one;
    /// each must show its levers, the machine's look and the HUD line. It ends back at the real state. False (and failed) on the first miss.
    /// </summary>
    private static bool GeneratorNetProof(Adventure.Objectives.PortalGeneratorController gen, Action<string> fail)
    {
        var prop = gen.Prop!;
        var all = (1 << gen.Count) - 1;
        var mid = gen.Capture();
        string Levers() => string.Concat(gen.Regulators.Select(l => l.Pulled ? "1" : "0"));
        bool LeversAre(int mask) => Enumerable.Range(0, gen.Regulators.Count).All(i => gen.Regulators[i].Pulled == ((mask & (1 << i)) != 0));
        string Hud(int mask) => Adventure.Objectives.PortalGeneratorRules.Hud(gen.Count - Adventure.Objectives.PortalGeneratorRules.Holding(mask, gen.Count), gen.Count);
        // another objective's state (a broken-looking one) is ignored by a load and by the net alike: nothing moves
        var foreign = new Save.ObjectiveStateDto { Kind = Dungeon.Generation.FloorObjectives.Id(Dungeon.Generation.FloorObjectiveKind.ShiftingVault), Completed = true, RegulatorsPulled = all, GeneratorBlows = Adventure.Objectives.PortalGeneratorRules.Blows };
        var hudBefore = gen.HudText;
        gen.Restore(foreign);
        gen.ApplyNet(foreign);
        GD.Print($"[objective] net proof, another kind's state ({foreign.Kind}, completed, every regulator): pulled={gen.Pulled} blows={gen.BlowsLanded} completed={gen.Completed} broken={prop.Broken} hud=\"{gen.HudText}\"");
        if (gen.Pulled != (mid.RegulatorsPulled ?? 0) || gen.BlowsLanded != (mid.GeneratorBlows ?? 0) || gen.Completed || prop.Broken || gen.HudText != hudBefore || !LeversAre(gen.Pulled)) { fail("a state of another kind moved the generator"); return false; }
        gen.Restore(new Save.ObjectiveStateDto { Kind = mid.Kind });
        GD.Print($"[objective] net proof, blank: levers={Levers()} shielded={prop.Shielded} broken={prop.Broken} hud=\"{gen.HudText}\"");
        if (!LeversAre(0) || !prop.Shielded || prop.Broken || gen.HudText != Hud(0)) { fail("a blank state does not show blank"); return false; }
        var steps = new (string Name, Save.ObjectiveStateDto Dto, bool Shielded, bool Broken)[]
        {
            ("mid", mid, Adventure.Objectives.PortalGeneratorRules.Holding(mid.RegulatorsPulled ?? 0, gen.Count) > 0, false),
            ("unshielded", new Save.ObjectiveStateDto { Kind = mid.Kind, RegulatorsPulled = all, GeneratorBlows = 3 }, false, false),
            ("broken", new Save.ObjectiveStateDto { Kind = mid.Kind, Completed = true, RegulatorsPulled = all, GeneratorBlows = Adventure.Objectives.PortalGeneratorRules.Blows }, false, true),
        };
        foreach (var (name, dto, shielded, broken) in steps)
        {
            gen.ApplyNet(dto);
            var mask = dto.RegulatorsPulled ?? 0;
            GD.Print($"[objective] net proof, {name}: levers={Levers()} shielded={prop.Shielded} broken={prop.Broken} hittable={prop.IsAlive} blows={gen.BlowsLanded} hud=\"{gen.HudText}\"");
            if (!LeversAre(mask)) { fail($"ApplyNet ({name}) left the levers at {Levers()}"); return false; }
            if (prop.Shielded != shielded || prop.Broken != broken || prop.IsAlive == broken) { fail($"ApplyNet ({name}) shows the machine wrong"); return false; }
            if (gen.HudText != (dto.Completed ? Adventure.Objectives.PortalGeneratorController.BrokenHud : Hud(mask)) || gen.BlowsLanded != (dto.GeneratorBlows ?? 0) || gen.Completed != dto.Completed) { fail($"ApplyNet ({name}) shows the wrong progress"); return false; }
        }
        gen.Restore(mid);
        if (gen.Pulled != (mid.RegulatorsPulled ?? 0) || gen.Completed || prop.Broken || !LeversAre(gen.Pulled)) { fail("the net proof did not put the real state back"); return false; }
        return true;
    }
}
