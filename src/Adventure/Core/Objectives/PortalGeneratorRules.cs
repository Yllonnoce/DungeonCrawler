namespace DungeonCrawler.Adventure.Objectives;

/// <summary>
/// The broken portal generator's numbers (floor objective): its regulators shield it, <see cref="Blows"/> counted blows
/// break it once none holds, and while it runs the villain's reinforcement portals come sooner and faster, the more
/// regulators still hold. Engine-free.
/// </summary>
public static class PortalGeneratorRules
{
    /// <summary>Counted blows (any hit, once no regulator holds) that break it.</summary>
    public const int Blows = 8;
    /// <summary>The longest the reinforcements' grace lasts while it runs.</summary>
    public const float Grace = 30f;

    /// <summary>What every wait between reinforcement portals is multiplied by: 0.55, 0.70, 0.85, 1.0 with 3, 2, 1, 0 regulators holding.</summary>
    public static float Pace(int holding) => 1f - 0.15f * Math.Clamp(holding, 0, 3);

    /// <summary>The regulators still holding: those of the first <paramref name="count"/> whose bit in <paramref name="pulledMask"/> is clear.</summary>
    public static int Holding(int pulledMask, int count)
    {
        var holding = 0;
        for (var i = 0; i < Math.Clamp(count, 0, 31); i++) if ((pulledMask & (1 << i)) == 0) holding++;
        return holding;
    }

    /// <summary>
    /// Whether a saved or sent objective state is the generator's: one of another kind (a stale message, a floor's old save of another
    /// objective) must not mark regulators pulled or the machine broken, so the controller ignores it.
    /// </summary>
    public static bool Owns(Save.ObjectiveStateDto dto) => dto.Kind == Dungeon.Generation.FloorObjectives.Id(Dungeon.Generation.FloorObjectiveKind.PortalGenerator);

    /// <summary>The objective's HUD line (the director puts the villain's prefix before it).</summary>
    public static string Hud(int pulled, int count) => pulled >= count ? "Break the portal generator" : $"Shut down the portal generator: regulators {pulled} of {count}";
}
