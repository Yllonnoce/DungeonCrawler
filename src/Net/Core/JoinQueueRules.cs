namespace DungeonCrawler.Net;

/// <summary>
/// What the server holds for a player between its Welcome and its Ready (<c>ServerWorld.HoldForJoiner</c>): every broadcast but the moments,
/// which are delivered in order on Ready. A moment is something a joiner has no use for once it is past (the next Vitals, snapshot or swing
/// replaces it), or something the catch-up sent on Ready says again as it stands then.
/// </summary>
public static class JoinQueueRules
{
    /// <summary>
    /// Not held for a joiner. Wild portals (v19): an open held through a long join would be flushed with its whole life still to run, after its
    /// portal had closed on the server, and stand as a phantom mouth; the close form (no seconds left) is the same kind. The wild-portal
    /// catch-up sent on Ready (<c>WildPortals.CatchUp</c>) lists every portal open then with the seconds it has left, so nothing is lost. A
    /// throw's flash and sound (<see cref="MsgKind.WildJump"/>) are a moment too: the body itself reaches the joiner by its snapshot.
    /// </summary>
    public static bool Transient(MsgKind kind) => kind is MsgKind.Vitals or MsgKind.Sfx or MsgKind.EnemyHurt
        or MsgKind.HitFxEvt or MsgKind.SwingEvt or MsgKind.Emote or MsgKind.ProjectileSpawned or MsgKind.ProjectileEnded or MsgKind.Bark
        or MsgKind.FloorClock or MsgKind.CartCorrection or MsgKind.Leap // a stale leap must not fly twice: the rail catch-up resends the ones in the air
        or MsgKind.WildPortalOpened or MsgKind.WildJump;

    /// <summary>The one thing the catch-up cannot redo: kept even when the queue overflows.</summary>
    public static bool FloorKind(MsgKind kind) => kind is MsgKind.FloorChangeBegin or MsgKind.FloorChange;

    /// <summary>The kind of an encoded message (its first byte, the gzip flag masked off).</summary>
    public static MsgKind KindOf(byte kindByte) => (MsgKind)(kindByte & 0x7F);
}
