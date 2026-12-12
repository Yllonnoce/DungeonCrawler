namespace DungeonCrawler.Dungeon.Generation;

/// <summary>
/// What a floor asks of the party beyond reaching the stairs. Dealt into the descent like <see cref="LayoutKind"/>,
/// as a second axis on top of the shape; every kind but Toxic seals the down stairs until it is done.
/// </summary>
public enum FloorObjectiveKind : byte
{
    None = 0,
    /// <summary>Villagers flee the patrols; the caught are marched to a jail; free every one to open the way down.</summary>
    Jailbreak = 1,
    /// <summary>Poison rises from the low rooms; the stairs lie low and far; leave before it kills you.</summary>
    Toxic = 2,
    /// <summary>A ritualist channels at a shrine while breaches pour creatures; hold the line until the rite is done.</summary>
    Ritual = 3,
    /// <summary>The stairs sit in a sealed vault; levers shift the floor's gates; find the setting that opens it.</summary>
    ShiftingVault = 4,
    /// <summary>A broken portal generator throws wild portals about; pull its regulators, then break it to open the stairs.</summary>
    PortalGenerator = 5,
}

/// <summary>
/// Which kinds a run's objective deal draws from. A run keeps the deal it began with (<c>AdventureDto.ObjectiveDeal</c>): growing the
/// kinds changes what every seed deals, so a save made before a kind joined must go on building the floors it always did.
/// </summary>
public enum ObjectiveDealVersion : byte
{
    /// <summary>Jailbreak, Toxic, Ritual, ShiftingVault, in that order: every run before the portal generator joined (2026-12-11), and any save with no stamp.</summary>
    FourKinds = 0,
    /// <summary>The four and the portal generator (<see cref="FloorObjectives.All"/>): every run begun since.</summary>
    WithPortalGenerator = 1,
}

/// <summary>
/// Which floors of a descent carry an objective and which. Engine-free and deterministic: the same seed always deals
/// the same eight, two per tier, never floor 1 or a boss floor, never two in a row, every kind at least once, and
/// only ever a kind the floor's shape can hold.
/// </summary>
public static class FloorObjectives
{
    public static readonly FloorObjectiveKind[] All = { FloorObjectiveKind.Jailbreak, FloorObjectiveKind.Toxic, FloorObjectiveKind.Ritual, FloorObjectiveKind.ShiftingVault, FloorObjectiveKind.PortalGenerator };
    /// <summary>The kinds the deal drew from before the portal generator joined, in the order it drew them (an old save's deal).</summary>
    private static readonly FloorObjectiveKind[] FourKinds = { FloorObjectiveKind.Jailbreak, FloorObjectiveKind.Toxic, FloorObjectiveKind.Ritual, FloorObjectiveKind.ShiftingVault };
    /// <summary>The deal a run begun now is stamped with.</summary>
    public const ObjectiveDealVersion CurrentDeal = ObjectiveDealVersion.WithPortalGenerator;
    /// <summary>The deal a run stamped <paramref name="stamped"/> takes: a run with no stamp was saved before the stamp existed, so it keeps the four kinds.</summary>
    public static ObjectiveDealVersion DealOf(ObjectiveDealVersion? stamped) => stamped ?? ObjectiveDealVersion.FourKinds;
    /// <summary>The kinds a deal of this version draws from, in its draw order.</summary>
    public static IReadOnlyList<FloorObjectiveKind> KindsOf(ObjectiveDealVersion deal) => deal == ObjectiveDealVersion.FourKinds ? FourKinds : All;
    /// <summary>
    /// The deal a floor is dealt from: the run's own (<see cref="DealOf"/> its stamp, so an unstamped old run keeps the four kinds), or
    /// today's when there is no run at all (the engine-free tools; <c>DungeonBuilder.ObjectiveFor</c> with no Game).
    /// </summary>
    public static ObjectiveDealVersion RunDeal(bool hasRun, ObjectiveDealVersion? stamped) => hasRun ? DealOf(stamped) : CurrentDeal;

    /// <summary>
    /// A floor's objective, as <c>DungeonBuilder.ObjectiveFor</c> decides it: what the server dealt (a client's <paramref name="served"/>),
    /// else an --objective override (<paramref name="forced"/>), else the kind the campaign's outline names ("none" included) from floor 2,
    /// else the seed's pick from <paramref name="deal"/> (<see cref="RunDeal"/>); never on floor 1 or a boss floor, never one the shape
    /// cannot hold, never one not yet built.
    /// </summary>
    public static FloorObjectiveKind Choose(int floor, ulong gameSeed, LayoutKind layout, ObjectiveDealVersion deal, string? outlineObjective, string? forced = null, FloorObjectiveKind? served = null)
    {
        FloorObjectiveKind kind;
        if (served is { } s) kind = s;
        else if (TryParse(forced, out var f)) kind = f;
        else if (TryParse(outlineObjective, out var wanted) && floor >= 2) kind = wanted;
        else kind = Pick(gameSeed, floor, layout, deal);
        if (floor < 2 || TierRules.IsBossFloor(floor) || !Compatible(kind, layout) || !Implemented.Contains(kind)) return FloorObjectiveKind.None; // floor 1 teaches
        return kind;
    }
    /// <summary>Objective floors per tier: the two quiet-shaped slots between the tier's first floor and its boss.</summary>
    public const int PerTier = 2;
    public const int PerRun = PerTier * TierRules.TierCount;
    /// <summary>Chance an endless floor carries one.</summary>
    public const float EndlessChance = 0.4f;

    /// <summary>Kinds the game can run today. A kind outside this set is never dealt, so the descent stays playable while the rest are built.</summary>
    public static readonly HashSet<FloorObjectiveKind> Implemented = new() { FloorObjectiveKind.Toxic, FloorObjectiveKind.ShiftingVault, FloorObjectiveKind.Ritual, FloorObjectiveKind.Jailbreak, FloorObjectiveKind.PortalGenerator };

    public static string Id(FloorObjectiveKind kind) => kind == FloorObjectiveKind.None ? "none" : kind.ToString().ToLowerInvariant();

    public static bool TryParse(string? id, out FloorObjectiveKind kind)
    {
        kind = FloorObjectiveKind.None;
        if (string.IsNullOrWhiteSpace(id)) return false;
        var s = id.Trim().Replace("_", "").Replace("-", "");
        if (s.Equals("none", StringComparison.OrdinalIgnoreCase)) { kind = FloorObjectiveKind.None; return true; }
        return Enum.TryParse(s, ignoreCase: true, out kind) && Enum.IsDefined(kind) && kind != FloorObjectiveKind.None;
    }

    /// <summary>One line per kind, for the planner's prompt, the debug log and the HUD.</summary>
    public static string Describe(FloorObjectiveKind kind) => kind switch
    {
        FloorObjectiveKind.Jailbreak => "villagers wander the floor fleeing the patrols; any creature that reaches one marches it to a jail; jailers carry the keys; free every prisoner to open the stairs",
        FloorObjectiveKind.Toxic => "poison gas rises room by room from the low ground; the stairs lie low and far behind a lever gate; the party must find them before the gas kills them",
        FloorObjectiveKind.Ritual => "a ritualist channels a rite at a shrine while breaches around it pour creatures; the party closes breaches with levers, lays traps and holds until the rite is done, which opens the stairs",
        FloorObjectiveKind.ShiftingVault => "the stairs sit in a sealed vault; levers about the floor each shift a set of gates (and the patrols reroute with them); plaques hint at the setting that opens the vault",
        FloorObjectiveKind.PortalGenerator => "a broken portal generator throws wild portals across the floor; pull its regulators in the outlying rooms, then break it to open the stairs",
        _ => "nothing beyond reaching the stairs",
    };

    /// <summary>A short name for the HUD and lock text.</summary>
    public static string Title(FloorObjectiveKind kind) => kind switch
    {
        FloorObjectiveKind.Jailbreak => "Jailbreak",
        FloorObjectiveKind.Toxic => "Rising Gas",
        FloorObjectiveKind.Ritual => "The Ritual",
        FloorObjectiveKind.ShiftingVault => "The Shifting Vault",
        FloorObjectiveKind.PortalGenerator => "The Broken Portal Generator",
        _ => "",
    };

    /// <summary>Whether a floor of this shape can hold the objective: gas needs two heights to climb, the vault puzzle needs corridors between rooms.</summary>
    public static bool Compatible(FloorObjectiveKind kind, LayoutKind layout) => kind switch
    {
        FloorObjectiveKind.None => true,
        FloorObjectiveKind.Toxic => layout is not (LayoutKind.Labyrinth or LayoutKind.Flooded),
        FloorObjectiveKind.ShiftingVault => layout != LayoutKind.Labyrinth,
        FloorObjectiveKind.Ritual => layout != LayoutKind.Flooded, // a flooded room's walls take no breach
        FloorObjectiveKind.PortalGenerator => layout is not (LayoutKind.Labyrinth or LayoutKind.Tavern),
        _ => true,
    };

    /// <summary>Every objective but the gas seals the way down until it is met; the gas is its own gate.</summary>
    public static bool LocksStairs(FloorObjectiveKind kind) => kind is FloorObjectiveKind.Jailbreak or FloorObjectiveKind.Ritual or FloorObjectiveKind.ShiftingVault or FloorObjectiveKind.PortalGenerator;

    /// <summary>The knobs an objective needs, over whatever the shape and the campaign asked for.</summary>
    public static FloorSpec Tune(FloorSpec spec) => spec.Objective switch
    {
        FloorObjectiveKind.Toxic => spec with { HighRoomChance = Math.Max(spec.HighRoomChance, 0.45f) },
        FloorObjectiveKind.Ritual => spec with { NestCount = Math.Max(spec.NestCount, 3) },
        FloorObjectiveKind.Jailbreak => spec with { VaultCount = Math.Max(spec.VaultCount, 1) },
        // the generator's room and its regulators' rooms; the cap rises with the floor so the room count's range is never empty
        FloorObjectiveKind.PortalGenerator => spec with { MinRooms = Math.Max(spec.MinRooms, 6), MaxRooms = Math.Max(spec.MaxRooms, Math.Max(spec.MinRooms, 6)) },
        _ => spec,
    };

    /// <summary>The objective a floor carries when the campaign leaves it to the game.</summary>
    /// <param name="deal">The run's deal (<see cref="DealOf"/> its stamp); a run begun now takes <see cref="CurrentDeal"/>.</param>
    public static FloorObjectiveKind Pick(ulong gameSeed, int floor, ObjectiveDealVersion deal = CurrentDeal) => Pick(gameSeed, floor, LayoutKinds.Pick(gameSeed, floor), deal);

    /// <param name="layout">The shape the floor actually takes (a campaign may have overridden the deal), so the pick is always compatible.</param>
    /// <param name="deal">The run's deal (<see cref="DealOf"/> its stamp); a run begun now takes <see cref="CurrentDeal"/>.</param>
    public static FloorObjectiveKind Pick(ulong gameSeed, int floor, LayoutKind layout, ObjectiveDealVersion deal = CurrentDeal)
    {
        if (floor < 2 || TierRules.IsBossFloor(floor)) return FloorObjectiveKind.None;
        if (floor <= TierRules.FinalFloor)
        {
            var dealt = Deal(gameSeed, LayoutKinds.Deal(gameSeed), deal)[floor - 1];
            return dealt == FloorObjectiveKind.None || Compatible(dealt, layout) ? dealt : Substitute(gameSeed, floor, layout, deal);
        }
        // endless: a fair roll, never right after another objective floor
        if (PickEndless(gameSeed, floor - 1, deal) != FloorObjectiveKind.None) return FloorObjectiveKind.None;
        var kind = PickEndless(gameSeed, floor, deal);
        return Compatible(kind, layout) ? kind : FloorObjectiveKind.None;
    }

    /// <summary>A campaign gave the floor a shape the dealt kind cannot live in: the slot keeps an objective, one the shape can hold, chosen from the seed.</summary>
    private static FloorObjectiveKind Substitute(ulong gameSeed, int floor, LayoutKind layout, ObjectiveDealVersion deal)
    {
        var fits = KindsOf(deal).Where(k => Compatible(k, layout)).ToList();
        if (fits.Count == 0) return FloorObjectiveKind.None;
        var rng = new Random(unchecked((int)Core.Rng.Mix(gameSeed ^ ((ulong)floor * 0x5A5A5A5AUL) ^ 0x5B57UL)));
        return fits[rng.Next(fits.Count)];
    }

    private static FloorObjectiveKind PickEndless(ulong gameSeed, int floor, ObjectiveDealVersion deal)
    {
        if (floor <= TierRules.FinalFloor) return floor >= 2 && !TierRules.IsBossFloor(floor) ? Deal(gameSeed, LayoutKinds.Deal(gameSeed), deal)[floor - 1] : FloorObjectiveKind.None;
        var rng = new Random(unchecked((int)Core.Rng.Mix(gameSeed ^ ((ulong)floor * 0xB5B5B5B5UL) ^ 0x0B1EC7UL)));
        if (rng.NextDouble() >= EndlessChance) return FloorObjectiveKind.None;
        var kinds = KindsOf(deal);
        return kinds[rng.Next(kinds.Count)];
    }

    /// <summary>
    /// The objectives of a descent, one entry per floor (None where the floor has none). Each tier gets two on
    /// floors that are neither its boss floor nor adjacent to each other (floor 1 never), each a kind its shape can
    /// hold; then every kind is made to appear at least once by swapping the most repeated kind out where it fits.
    /// </summary>
    /// <param name="deal">The run's deal: the kinds drawn from (<see cref="KindsOf"/>). The slots are drawn before any kind, so every version picks the same eight floors.</param>
    public static FloorObjectiveKind[] Deal(ulong gameSeed, LayoutKind[] layouts, ObjectiveDealVersion deal = CurrentDeal)
    {
        var all = KindsOf(deal);
        var rng = new Random(unchecked((int)Core.Rng.Mix(gameSeed ^ 0x0B1EC7UL)));
        var dealt = new FloorObjectiveKind[TierRules.FinalFloor];
        var slots = new List<int>();
        for (var t = 0; t < TierRules.TierCount; t++)
        {
            var first = t * TierRules.FloorsPerTier;
            var candidates = Enumerable.Range(first, TierRules.FloorsPerTier).Where(i => i > 0 && !TierRules.IsBossFloor(i + 1)).ToList();
            var pairs = new List<(int, int)>();
            for (var a = 0; a < candidates.Count; a++)
                for (var b = a + 1; b < candidates.Count; b++)
                    if (candidates[b] - candidates[a] >= 2) pairs.Add((candidates[a], candidates[b]));
            if (pairs.Count == 0) continue;
            var (x, y) = pairs[rng.Next(pairs.Count)];
            slots.Add(x); slots.Add(y);
        }
        foreach (var i in slots)
        {
            var fits = all.Where(k => Compatible(k, LayoutAt(layouts, i))).ToList();
            if (fits.Count == 0) continue;
            dealt[i] = fits[rng.Next(fits.Count)];
        }
        // every kind at least once: a kind that never came up takes the place of one that came up most, where the shape allows
        foreach (var missing in all.Where(k => !dealt.Contains(k)))
        {
            var counts = all.ToDictionary(k => k, k => dealt.Count(d => d == k));
            var best = -1;
            foreach (var i in slots)
            {
                if (dealt[i] == FloorObjectiveKind.None || counts[dealt[i]] < 2 || !Compatible(missing, LayoutAt(layouts, i))) continue;
                if (best < 0 || counts[dealt[i]] > counts[dealt[best]]) best = i;
            }
            if (best >= 0) dealt[best] = missing;
        }
        return dealt;
    }

    private static LayoutKind LayoutAt(LayoutKind[] layouts, int i) => i >= 0 && i < layouts.Length ? layouts[i] : LayoutKind.Standard;
}
