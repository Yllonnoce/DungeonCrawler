using DungeonCrawler.Dungeon.Generation;

namespace DungeonCrawler.Adventure.Objectives;

/// <summary>Which saved or sent objective state a controller may take (<c>ObjectiveController.Restore</c> and <c>ApplyNet</c>).</summary>
public static class ObjectiveStateRules
{
    /// <summary>
    /// Whether a state of kind <paramref name="stateKind"/> (<c>ObjectiveStateDto.Kind</c>) is the objective <paramref name="own"/>'s: one
    /// of another kind (a stale message, a floor's old save of another objective) must not mark anything done, so it is ignored. Every
    /// state written since the field existed names its kind (<c>FloorObjectives.Id</c>, lower case). One that names none (null, empty, or
    /// "none", what a state without the field reads as) restores as it always did into the four kinds older than the portal generator;
    /// the generator, which no such save can hold, refuses it.
    /// </summary>
    public static bool Owns(FloorObjectiveKind own, string? stateKind)
    {
        if (string.IsNullOrEmpty(stateKind) || stateKind == FloorObjectives.Id(FloorObjectiveKind.None)) return own != FloorObjectiveKind.PortalGenerator && own != FloorObjectiveKind.None;
        return own != FloorObjectiveKind.None && stateKind == FloorObjectives.Id(own);
    }
}
