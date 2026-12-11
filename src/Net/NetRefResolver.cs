using DungeonCrawler.Adventure;
using DungeonCrawler.Dungeon;
using DungeonCrawler.Dungeon.Props;
using DungeonCrawler.Dungeon.Rails;
using DungeonCrawler.Items;
using DungeonCrawler.Party;
using Godot;

namespace DungeonCrawler.Net;

/// <summary>Interactable nodes to their wire names and back. Floors build identically, so the names agree on every peer.</summary>
public static class NetRefResolver
{
    public static string? RefOf(IInteractable target) => target switch
    {
        Chest c => NetRefs.Chest(c.SpawnIndex),
        Door d => NetRefs.Door(d.VaultIndex),
        Lever l => NetRefs.Lever(l.VaultIndex),
        SecretWall s => NetRefs.Secret(s.Index),
        Trap t when t.SpawnIndex >= 0 => NetRefs.Trap(t.SpawnIndex),
        Stairs st => st.Direction > 0 ? NetRefs.StairsDown : NetRefs.StairsUp,
        LootDrop ld => NetRefs.Loot(ld.Item.Id),
        Npc n => NetRefs.Npc(n.Id),
        Plaque pl => NetRefs.Plaque(pl.Index),
        Shrine => NetRefs.Shrine(0),
        // ride 5's parked train's cart (the lift's, plan 15 Task 5) is parked:{piece}; its wagons are "liftwagon:{k}" (TrainWagon.WireRef, below)
        MineCart c when c.GetParent() is ParkedTrain parked => parked.NetRef.Length > 0 ? parked.NetRef : null,
        // the party's cart is cart:0; a stop's spare is spare:{stop}, parked or running after the train (a chaser: its rider gets out by it); a runaway wagon has none
        MineCart c => NetRefs.CartRef(c.Kind, c == RailController.Instance?.Cart, c.Kind == CartKind.Chaser ? c.CartId - CartIds.ChaserBase : RailController.Instance?.SpareStopOf(c) ?? -1),
        TrackSwitch sw => sw.NetRef.Length > 0 ? sw.NetRef : null, // "switch:{piece}", or "spur:{piece}" for a spur's lever
        SlagCart slag => slag.NetRef, // "slag:{cartId}": ride 4's leap across (plan 13)
        RailGate.WinchPost w => NetRefs.Winch(w.Gate.Stop),
        TrainWagon w => w.NetRef, // "wagon:{number}": a wagon of the party's train; a parked tub's own "liftwagon:{k}" (plan 15 Task 5)
        PlatformCage c => c.NetRef, // "cage:{stop}"
        Adventure.Objectives.OrcKeyring => NetRefs.Keyring,
        _ => null,
    };

    public static string? RefOf(Breakable b) => b.SpawnIndex >= 0 ? NetRefs.Barrel(b.SpawnIndex) : null;

    public static Node3D? Resolve(Node3D root, string netRef)
    {
        if (!NetRefs.TryParse(netRef, out var kind, out var id)) return null;
        var children = root.GetChildren();
        switch (kind)
        {
            case NetRefs.ChestKind: return NetRefs.TryIndex(id, out var ci) ? children.OfType<Chest>().FirstOrDefault(c => c.SpawnIndex == ci) : null;
            case NetRefs.DoorKind: return NetRefs.TryIndex(id, out var di) ? children.OfType<Door>().FirstOrDefault(d => d.VaultIndex == di) : null;
            case NetRefs.LeverKind: return NetRefs.TryIndex(id, out var li) ? children.OfType<Lever>().FirstOrDefault(l => l.VaultIndex == li) : null;
            case NetRefs.SecretKind: return NetRefs.TryIndex(id, out var si) ? children.OfType<SecretWall>().FirstOrDefault(s => s.Index == si) : null;
            case NetRefs.TrapKind: return NetRefs.TryIndex(id, out var ti) ? children.OfType<Trap>().FirstOrDefault(t => t.SpawnIndex == ti) : null; // the party's own traps too: their ids start at PropCheck.PlacedTrapBase
            case NetRefs.BarrelKind: return NetRefs.TryIndex(id, out var bi) ? children.OfType<Breakable>().FirstOrDefault(b => b.SpawnIndex == bi) : null;
            case NetRefs.StairsKind: return root.GetNodeOrNull<Stairs>(id == "down" ? "DownStairs" : "UpStairs");
            case NetRefs.NpcKind: return children.OfType<Npc>().FirstOrDefault(n => n.Id == id);
            case NetRefs.HazardKind: return NetRefs.TryIndex(id, out var hi) ? children.FirstOrDefault(n => n is Press { Index: var pi } && pi == hi || n is SpikeBed { Index: var bi2 } && bi2 == hi) as Node3D : null;
            case NetRefs.ShrineKind: return children.OfType<Shrine>().FirstOrDefault();
            case NetRefs.GeneratorKind: return id == "0" ? children.OfType<PortalGeneratorProp>().FirstOrDefault() : null;
            case NetRefs.PlaqueKind: return NetRefs.TryIndex(id, out var pi) ? children.OfType<Plaque>().FirstOrDefault(p => p.Index == pi) : null;
            case NetRefs.LootKind: return Guid.TryParseExact(id, "N", out var g) ? children.OfType<LootDrop>().FirstOrDefault(l => l.Item.Id == g && !l.IsQueuedForDeletion()) : null;
            default: return ResolveRail(root, kind, id);
        }
    }

    /// <summary>
    /// A railed floor's props, found through their owners (not the root's direct children): the stops' gates, winches and
    /// spares and the train's wagons through the <see cref="RailController"/>, the set pieces through the <see cref="RailEncounterController"/>,
    /// the cages and the keyring through the crew objective. Only the owners of this very floor root answer.
    /// </summary>
    private static Node3D? ResolveRail(Node3D root, string kind, string id)
    {
        if (!NetRefs.TryIndex(id, out var index)) return null;
        var rails = RailController.Instance is { } rc && GodotObject.IsInstanceValid(rc) && rc.GetParent() == root ? rc : null;
        switch (kind)
        {
            case NetRefs.GateKind: return rails?.GateAt(index);
            case NetRefs.WinchKind: return rails?.GateAt(index)?.Winch;
            case NetRefs.SpareKind: return rails?.ChaserStop == index && rails.Chaser is { } chaser ? chaser : rails?.SpareAt(index); // a spare running after the train is its chaser
            case NetRefs.CartKind: return index == 0 && rails != null && GodotObject.IsInstanceValid(rails.Cart) ? rails.Cart : null;
            case NetRefs.WagonKind: return rails?.WagonAt(index);
            case NetRefs.SlagKind:
                foreach (var slag in SlagCart.Live) // by its wire id: the server's own carts (a client's copies carry the server's ids)
                    if (slag.CartId == index && GodotObject.IsInstanceValid(slag) && !slag.IsQueuedForDeletion() && !slag.Derailed && slag.GetParent() == root) return slag;
                return null;
            case NetRefs.SwitchKind or NetRefs.SpurKind or NetRefs.HeapKind or NetRefs.ValveKind or NetRefs.TrestleKind or NetRefs.BufferKind or NetRefs.BarricadeKind or NetRefs.BridgeKind or NetRefs.LeapKind or NetRefs.ParkedKind:
                return RailEncounterController.Instance is { } enc && GodotObject.IsInstanceValid(enc) && enc.GetParent() == root ? enc.NetNode(kind, index) : null;
            case NetRefs.LiftWagonKind: // the parked train's wagons (plan 15 Task 5): never the party's
                return RailEncounterController.Instance is { } lift && GodotObject.IsInstanceValid(lift) && lift.GetParent() == root ? lift.ParkedWagon(index) : null;
            case NetRefs.CageKind or NetRefs.KeyringKind:
                if (Adventure.Objectives.ObjectiveController.Instance is not Adventure.Objectives.CrewRescueController crew || !GodotObject.IsInstanceValid(crew) || crew.GetParent() != root) return null;
                if (kind == NetRefs.KeyringKind) return index == 0 ? crew.Keyring : null;
                foreach (var cage in crew.Cages) if (cage.Stop == index && GodotObject.IsInstanceValid(cage)) return cage;
                return null;
            default: return null;
        }
    }
}
