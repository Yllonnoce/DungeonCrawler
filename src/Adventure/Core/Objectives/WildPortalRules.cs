using DungeonCrawler.Dungeon.Generation;

namespace DungeonCrawler.Adventure.Objectives;

/// <summary>
/// The portal generator's wild portals (floor objective): how many stand open while it runs, where one opens near a player,
/// where it throws whoever walks in, and where the followers are set down beside them. Engine-free; the runtime is
/// <c>WildPortals</c>, which owns the clocks and passes in the floor's blocked cells and what is reachable from the up stairs.
/// </summary>
public static class WildPortalRules
{
    /// <summary>Seconds a wild portal stands open.</summary>
    public const float Life = 20f;
    /// <summary>Seconds a hero ignores wild portals after one threw them.</summary>
    public const float Cooldown = 3f;
    /// <summary>Metres (flat) from the mouth's centre that count as stepping in.</summary>
    public const float MouthRadius = 0.9f;
    /// <summary>Seconds after a jump before the jumper's followers are set down beside them.</summary>
    public const float FollowDelay = 0.4f;
    /// <summary>Cells (Manhattan) a destination keeps from its mouth; <see cref="MinFarSmall"/> once when no room offers that.</summary>
    public const int MinFar = 15;
    public const int MinFarSmall = 8;
    /// <summary>A mouth opens this many cells (Manhattan) from the player it serves.</summary>
    public const int MouthNear = 5, MouthFar = 16;
    /// <summary>Cells a mouth keeps from every hero and every other portal's ends.</summary>
    public const int MouthClear = 3;
    /// <summary>Cells a destination keeps from every other portal's ends.</summary>
    public const int DestClear = 4;
    /// <summary>Steps from the destination a follower may be set down.</summary>
    public const int FollowerReach = 4;
    /// <summary>Cells (Manhattan) kept clear of either staircase: "not within 2".</summary>
    public const int StairsClear = 3;

    /// <summary>
    /// What a wild portal treats as blocked: a prop or a closed door (<paramref name="props"/>), and every trap the floor's plan laid
    /// (<c>FloorContents.ExtraTraps</c>; the generator's own trap spawns are refused by <see cref="Safe"/> already), so neither a mouth nor a
    /// landing sits on a hidden trap. Pass the result as <c>blocked</c> to every rule here.
    /// </summary>
    public static Func<GridPos, bool> Blocked(Func<GridPos, bool> props, IEnumerable<GridPos> planTraps)
    {
        var traps = planTraps.ToHashSet();
        return c => props(c) || traps.Contains(c);
    }

    /// <summary>Two, and one more for each regulator still holding.</summary>
    public static int OpenCount(int holding) => 2 + Math.Max(0, holding);

    /// <summary>Seconds before a closed wild portal is replaced: 2 to 5.</summary>
    public static float Reopen(Random rng) => 2f + 3f * (float)rng.NextDouble();

    /// <summary>
    /// A cell a wild portal may open on or throw a body onto: plain floor on the main layer, reachable from the up stairs as the doors
    /// stand (<paramref name="reachable"/>), not blocked by a prop or a closed door (<paramref name="blocked"/>); never water, a reserved
    /// cell, a ledge, a ramp's end, a bridge, chasm or rail; never in a vault, the safe room or the boss arena; never a chest, trap, key
    /// or breakable spawn; never within 2 cells of either staircase.
    /// </summary>
    public static bool Safe(FloorLayout layout, GridPos c, Func<GridPos, bool> blocked, IReadOnlySet<GridPos> reachable)
    {
        if (layout[c] != Cell.Floor || !reachable.Contains(c) || blocked(c)) return false;
        if (layout.IsWater(c) || layout.IsReserved(c) || layout.IsBridge(c) || layout.IsChasm(c) || layout.IsRail(c)) return false;
        if (layout.IsInVault(c) || layout.IsInSafeRoom(c) || layout.BossArena?.Contains(c) == true) return false;
        if (layout.ChestSpawns.Contains(c) || layout.TrapSpawns.Contains(c) || layout.KeySpawns.Contains(c) || layout.BreakableSpawns.Contains(c)) return false;
        if (c.ManhattanDistance(layout.UpStairs) < StairsClear || c.ManhattanDistance(layout.DownStairs) < StairsClear) return false;
        foreach (var l in layout.Ledges) if (l.RampBottom == c || l.RampTop == c || l.Cells.Contains(c)) return false;
        foreach (var d in Steps) if (layout[c + d] == Cell.Ramp) return false; // the foot or head of any ramp
        return true;
    }

    private static readonly GridPos[] Steps = { new(1, 0), new(-1, 0), new(0, 1), new(0, -1) };

    /// <summary>
    /// Where a wild portal serving the hero at <paramref name="servedHero"/> opens: a <see cref="Safe"/> cell 5 to 16 cells from them,
    /// at least 3 from every hero and every cell in <paramref name="taken"/> (the other portals' mouths and destinations). Null when none.
    /// </summary>
    public static GridPos? ChooseMouth(FloorLayout layout, GridPos servedHero, IReadOnlyList<GridPos> heroes, IReadOnlyList<GridPos> taken,
        Func<GridPos, bool> blocked, IReadOnlySet<GridPos> reachable, Random rng)
    {
        var cells = new List<GridPos>();
        for (var dy = -MouthFar; dy <= MouthFar; dy++)
            for (var dx = -MouthFar; dx <= MouthFar; dx++)
            {
                var d = Math.Abs(dx) + Math.Abs(dy);
                if (d < MouthNear || d > MouthFar) continue;
                var c = new GridPos(servedHero.X + dx, servedHero.Y + dy);
                if (Clear(c, heroes, MouthClear) && Clear(c, taken, MouthClear) && Safe(layout, c, blocked, reachable)) cells.Add(c);
            }
        return cells.Count == 0 ? null : cells[rng.Next(cells.Count)];
    }

    /// <summary>
    /// Where a wild portal opening at <paramref name="mouth"/> throws its walkers, fixed for its life: a room first, the generator's room
    /// counted 1 + <paramref name="pulled"/> times (pulling regulators steadies the portals toward the machine) and every other room once,
    /// then a cell in it; <see cref="Safe"/>, at least <see cref="MinFar"/> cells from the mouth (once <see cref="MinFarSmall"/> when no
    /// room offers that), at least 4 from every cell in <paramref name="taken"/>. Null when nothing qualifies (a cramped floor).
    /// </summary>
    public static GridPos? ChooseDestination(FloorLayout layout, GridPos mouth, IReadOnlyList<GridPos> taken, int pulled,
        Func<GridPos, bool> blocked, IReadOnlySet<GridPos> reachable, Random rng)
        => ChooseDestination(layout, mouth, taken, pulled, blocked, reachable, rng, MinFar)
            ?? ChooseDestination(layout, mouth, taken, pulled, blocked, reachable, rng, MinFarSmall);

    private static GridPos? ChooseDestination(FloorLayout layout, GridPos mouth, IReadOnlyList<GridPos> taken, int pulled,
        Func<GridPos, bool> blocked, IReadOnlySet<GridPos> reachable, Random rng, int far)
    {
        var generator = layout.Objective?.GeneratorRoom;
        var rooms = new List<(Room Room, List<GridPos> Cells, int Weight)>();
        var total = 0;
        foreach (var room in layout.Rooms)
        {
            var cells = room.Cells().Where(c => c.ManhattanDistance(mouth) >= far && Clear(c, taken, DestClear) && Safe(layout, c, blocked, reachable)).ToList();
            if (cells.Count == 0) continue;
            var weight = room == generator ? 1 + Math.Max(0, pulled) : 1;
            rooms.Add((room, cells, weight));
            total += weight;
        }
        if (total == 0) return null;
        var pick = rng.Next(total);
        foreach (var (_, cells, weight) in rooms)
        {
            if (pick < weight) return cells[rng.Next(cells.Count)];
            pick -= weight;
        }
        return null; // unreachable: the weights sum to total
    }

    /// <summary>
    /// Up to <paramref name="count"/> distinct <see cref="Safe"/> cells within 4 steps of <paramref name="dest"/> (a walk, not through a
    /// wall), nearest first, never <paramref name="dest"/> itself: where the jumper's companions and escorts are set down, and where a
    /// jumper lands when a body stands on the destination (both pass <c>int.MaxValue</c> and take the first free ones, so no free cell
    /// within reach is missed). Fewer when the ground there is tight; the rest walk.
    /// </summary>
    public static List<GridPos> FollowerCells(FloorLayout layout, GridPos dest, int count, Func<GridPos, bool> blocked, IReadOnlySet<GridPos> reachable)
    {
        var found = new List<GridPos>();
        if (count <= 0) return found;
        var steps = new Dictionary<GridPos, int> { [dest] = 0 };
        var queue = new Queue<GridPos>();
        queue.Enqueue(dest);
        while (queue.Count > 0 && found.Count < count)
        {
            var p = queue.Dequeue();
            if (p != dest && Safe(layout, p, blocked, reachable)) found.Add(p);
            if (steps[p] >= FollowerReach) continue;
            foreach (var d in Steps)
            {
                var n = p + d;
                if (steps.ContainsKey(n) || !layout.CanStep(p, n) || blocked(n)) continue;
                steps[n] = steps[p] + 1;
                queue.Enqueue(n);
            }
        }
        return found;
    }

    private static bool Clear(GridPos c, IReadOnlyList<GridPos> others, int clear)
    {
        foreach (var o in others) if (c.ManhattanDistance(o) < clear) return false;
        return true;
    }
}
