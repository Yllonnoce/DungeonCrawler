using System.Text.Json.Serialization;
using DungeonCrawler.Adventure;
using DungeonCrawler.Party;
using DungeonCrawler.Save;

namespace DungeonCrawler.Net;

/// <summary>Tags a message record with its wire kind. Every concrete message carries exactly one.</summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class MsgAttribute : Attribute
{
    public MsgKind Kind { get; }
    public MsgAttribute(MsgKind kind) => Kind = kind;
}

/// <summary>Base of everything that crosses the wire. Plain records, JSON by default, binary for the hot three.</summary>
public abstract record NetMessage
{
    [JsonIgnore] public MsgKind Kind => MsgRegistry.KindOf(GetType());
}

// ---- handshake and roster ----------------------------------------------------------------------

/// <summary>A hero on the server: a player (PeerId &gt; 0 when online) or a hero bot (<paramref name="BotOwner"/> set, Online while it is in the world).</summary>
public sealed record NetPlayerDto(string Name, int MemberIndex, string ClassId, int PeerId, bool Online, string? BotOwner = null);

/// <summary>An enemy that was not part of the floor plan (summoned, horde) and so must be described to a joiner.</summary>
/// <summary>
/// A dynamic enemy for a joiner or a spawn message; EliteName/EliteAffixes (v8, comma-joined enum names) when it is an elite.
/// SpawnIndex (v14): a planned enemy's index (-2 the boss, -1 dynamic), so one the enemy check sends again keeps its identity.
/// </summary>
public sealed record DynamicEnemyDto(int NetId, string DefId, float X, float Y, float Z, float Yaw, float Hp, string? HordeId = null, string? EliteName = null, string? EliteAffixes = null, int SpawnIndex = -1);

[Msg(MsgKind.Hello)] public sealed record Hello(int Protocol, string PlayerName, string ClassId, string Build) : NetMessage;
[Msg(MsgKind.Reject)] public sealed record Reject(string Reason) : NetMessage;
[Msg(MsgKind.Welcome)] public sealed record Welcome(
    int YourPeerId, int YourMemberIndex, ulong GameSeed, int CurrentFloor, double PlaySeconds, bool Victory,
    AdventureDto? Adventure, PartySnapshot BuildSnapshot, FloorStateDto FloorState, List<DynamicEnemyDto> DynamicEnemies,
    PartyDto Party, List<NetPlayerDto> Players, string Objective, int ServerTick, ulong LayoutHash = 0, string? FloorObjective = null,
    int FloorEpoch = 0, double ServerTime = 0, double FloorSeconds = 0) : NetMessage; // FloorEpoch (v14): which build of the floor the state describes (the server counts every build; see WorldCheck.SameBuild)
// ServerTime, FloorSeconds (v17): the server's clock as it sent this (seeds the client's NetClock) and its floor's seconds then (the FloorClock's first pair)
[Msg(MsgKind.Ready)] public sealed record Ready(int Floor) : NetMessage;
[Msg(MsgKind.PlayerJoined)] public sealed record PlayerJoined(NetPlayerDto Player) : NetMessage;
[Msg(MsgKind.PlayerLeft)] public sealed record PlayerLeft(int MemberIndex, string Name) : NetMessage;

// ---- movement (binary, see Snapshot.cs) --------------------------------------------------------

/// <summary>
/// A client's own body (binary, 45 bytes with the kind). While seated (<see cref="PoseFlags2.Seated"/>) <paramref name="SeatYaw"/> is where it
/// looks relative to its seat's forward; the server then takes only that, the pitch and the flags (its own seat places the body).
/// </summary>
[Msg(MsgKind.Pose)] public sealed record Pose(int Tick, int Member, NetVec Position, float Yaw, float Pitch, NetVec Velocity, PoseFlags Flags, float SeatYaw = 0f, PoseFlags2 Flags2 = PoseFlags2.None) : NetMessage;
[Msg(MsgKind.WorldSnapshot)] public sealed record WorldSnapshot(int Tick, double ServerTime, EntityState[] Enemies, NpcState[] Npcs, PlayerPoseState[] Players) : NetMessage;
[Msg(MsgKind.Vitals)] public sealed record Vitals(MemberVitals[] Members) : NetMessage;

// ---- intents client -> server ------------------------------------------------------------------

[Msg(MsgKind.AttackIntent)] public sealed record AttackIntent(bool Heavy, bool Perfect, NetVec Position, float Yaw, float Pitch) : NetMessage;
[Msg(MsgKind.InteractIntent)] public sealed record InteractIntent(string Ref) : NetMessage;
// v14: a bag intent names the item the client saw in the cell it acts on (Expect; Guid.Empty asks no check). The bag is shared
// and changed by many hands at once (bots drink and pick up, arrows run out, other players move things), so an index alone can
// point at a different item by the time it lands: the server refuses a mismatch and re-sends the bag instead of destroying,
// selling or dropping the wrong thing. Member (v14) is the hero the screen acts for (-1: the sender's own); the server allows
// the sender's own hero and the bots they own.
[Msg(MsgKind.BagMoveIntent)] public sealed record BagMoveIntent(BagSlot From, BagSlot To, Guid Expect = default) : NetMessage;
[Msg(MsgKind.QuickActionIntent)] public sealed record QuickActionIntent(BagSlot Slot, int Member = -1, Guid Expect = default) : NetMessage;
[Msg(MsgKind.CycleAbilityIntent)] public sealed record CycleAbilityIntent(int Dir) : NetMessage;
[Msg(MsgKind.AllocateStatIntent)] public sealed record AllocateStatIntent(string Stat, int Member = -1) : NetMessage;
[Msg(MsgKind.LearnSkillIntent)] public sealed record LearnSkillIntent(string SkillId, int Member = -1) : NetMessage;
[Msg(MsgKind.RespecIntent)] public sealed record RespecIntent : NetMessage;
[Msg(MsgKind.DialogueChoiceIntent)] public sealed record DialogueChoiceIntent(string NpcId, DialogueEffect Effect, string? Flag = null) : NetMessage;
[Msg(MsgKind.ChatIntent)] public sealed record ChatIntent(string Text) : NetMessage;
[Msg(MsgKind.StanceIntent)] public sealed record StanceIntent(int Member) : NetMessage;

// ---- server state ------------------------------------------------------------------------------

[Msg(MsgKind.FloorChangeBegin)] public sealed record FloorChangeBegin(int Floor, string Status) : NetMessage;
[Msg(MsgKind.FloorChange)] public sealed record FloorChange(
    int Floor, int Delta, FloorPlan? Plan, PartySnapshot BuildSnapshot, FloorStateDto? State,
    List<PoseDto> SpawnPoses, List<DynamicEnemyDto> DynamicEnemies, bool FirstVisit, ulong LayoutHash = 0, string? Objective = null,
    List<int>? EliteSpawns = null, int Epoch = 0, bool Resync = false, double ServerTime = 0, double FloorSeconds = 0) : NetMessage; // EliteSpawns (v10): the floor's elite spawn indices, so a first visit's roster is the server's and never the client's own roll.
// Epoch (v14): the server's count of floor builds (a wipe's rebuild of the same number is a new one). Resync (v14): the answer to a
// FloorResyncIntent, the floor as it stands now (State is a live capture), to one client whose change never arrived or failed to build.
// ServerTime, FloorSeconds (v17): the floor clock's pair for the new floor (see FloorClockMsg)
/// <summary>
/// The floor clock (v17): the server's floor <paramref name="Floor"/>, build <paramref name="Epoch"/>, had run
/// <paramref name="FloorSeconds"/> at its time <paramref name="ServerTime"/>. Every second on a railed floor, every two elsewhere,
/// and to a peer when it is ready; a client drops one about another floor or build. Transient (the next one replaces it).
/// </summary>
[Msg(MsgKind.FloorClock)] public sealed record FloorClockMsg(int Floor, int Epoch, double FloorSeconds, double ServerTime) : NetMessage;
[Msg(MsgKind.PartySync)] public sealed record PartySync(int Index, CharacterDto Member) : NetMessage;
[Msg(MsgKind.BagSync)] public sealed record BagSync(List<BagCellDto> Bag) : NetMessage;
[Msg(MsgKind.GoldSync)] public sealed record GoldSync(int Gold) : NetMessage;
[Msg(MsgKind.ShopBuyIntent)] public sealed record ShopBuyIntent(int StockIndex) : NetMessage;
[Msg(MsgKind.ShopSellIntent)] public sealed record ShopSellIntent(BagSlot Slot, Guid Expect = default) : NetMessage; // Expect (v14): as BagMoveIntent's
/// <summary>The floor's sold slots, the purse and (v7) the merchant's buyback ledger; a null ledger leaves the client's as it is.</summary>
[Msg(MsgKind.ShopSync)] public sealed record ShopSync(int Floor, List<int> Sold, int Gold, List<Save.SoldDto>? Buyback = null) : NetMessage;
[Msg(MsgKind.ShopBuybackIntent)] public sealed record ShopBuybackIntent(int Index) : NetMessage;
/// <summary>An NPC's spoken line, raised on the server (the merchant's remarks): clients show the subtitle, play the voice and move the pose.</summary>
[Msg(MsgKind.NpcSay)] public sealed record NpcSay(string NpcId, Adventure.Line Line) : NetMessage;
/// <summary>A client's dialogue reached a node (the briefing is local to each screen): the server raises it as <c>EventBus.DialogueNode</c>, and the director decides what it pays.</summary>
[Msg(MsgKind.DialogueNodeIntent)] public sealed record DialogueNodeIntent(string NpcId, string NodeId) : NetMessage;
[Msg(MsgKind.QuestSync)] public sealed record QuestSync(QuestState Quest) : NetMessage;
[Msg(MsgKind.Objective)] public sealed record ObjectiveMsg(string Text) : NetMessage;
[Msg(MsgKind.Log)] public sealed record LogMsg(List<string> Lines) : NetMessage;
[Msg(MsgKind.Sfx)] public sealed record SfxMsg(string Name, float Volume = 0f) : NetMessage;
[Msg(MsgKind.Narration)] public sealed record NarrationMsg(string Text, string? VoiceId, string? CleanText = null, string? CleanVoiceId = null) : NetMessage;
[Msg(MsgKind.Bark)] public sealed record BarkMsg(int Member, string Text, string? VoiceId) : NetMessage;
[Msg(MsgKind.Chat)] public sealed record ChatMsg(string From, string Text) : NetMessage;
/// <summary>A client's clock probe; <paramref name="Rtt"/> is its own median round trip so far (0 before the first pong): the server allows a seated thrower's lag from it.</summary>
[Msg(MsgKind.Ping)] public sealed record Ping(int Tick, double SentAt, double Rtt = 0) : NetMessage;
[Msg(MsgKind.Pong)] public sealed record Pong(int Tick, double SentAt, double ServerTime) : NetMessage;

// ---- world events ------------------------------------------------------------------------------

[Msg(MsgKind.EnemySpawned)] public sealed record EnemySpawned(DynamicEnemyDto Enemy) : NetMessage;
[Msg(MsgKind.EnemyDied)] public sealed record EnemyDied(int NetId, int KillerMember) : NetMessage;
/// <summary>Flavor is a <c>Combat.HitFlavor</c>; ByMember the striker's party index or -1.</summary>
[Msg(MsgKind.EnemyHurt)] public sealed record EnemyHurt(int NetId, float Amount, byte Flavor, float Hp, int ByMember) : NetMessage;
[Msg(MsgKind.EnemyState)] public sealed record EnemyStateMsg(int NetId, string State) : NetMessage;
[Msg(MsgKind.ProjectileSpawned)] public sealed record ProjectileSpawned(int Id, NetVec Position, NetVec Velocity, bool Arrow, uint Color, int SourceMember) : NetMessage;
[Msg(MsgKind.ProjectileEnded)] public sealed record ProjectileEnded(int Id, NetVec Position) : NetMessage;
[Msg(MsgKind.LootSpawned)] public sealed record LootSpawned(ItemDto Item, NetVec Position, int KeyIndex, string? QuestKey, int Coins = 0) : NetMessage;
[Msg(MsgKind.LootRemoved)] public sealed record LootRemoved(Guid Id, int ByMember) : NetMessage;
[Msg(MsgKind.ChestOpened)] public sealed record ChestOpenedEvt(int Index) : NetMessage;
[Msg(MsgKind.ChestLocked)] public sealed record ChestLockedEvt(int Index, bool Locked) : NetMessage;
[Msg(MsgKind.DoorOpened)] public sealed record DoorOpenedEvt(int Vault) : NetMessage;
[Msg(MsgKind.LeverPulled)] public sealed record LeverPulledEvt(int Vault) : NetMessage;
[Msg(MsgKind.SecretRevealed)] public sealed record SecretRevealedEvt(int Index) : NetMessage;
[Msg(MsgKind.SecretOpened)] public sealed record SecretOpenedEvt(int Index) : NetMessage;
[Msg(MsgKind.TrapRevealed)] public sealed record TrapRevealedEvt(int Index) : NetMessage;
[Msg(MsgKind.TrapDisarmed)] public sealed record TrapDisarmedEvt(int Index) : NetMessage;
[Msg(MsgKind.TrapTriggered)] public sealed record TrapTriggeredEvt(int Index) : NetMessage;
[Msg(MsgKind.TrapPlaced)] public sealed record TrapPlacedEvt(PlacedTrapDto Trap) : NetMessage;
[Msg(MsgKind.BarrelBroken)] public sealed record BarrelBrokenEvt(int Index) : NetMessage;
[Msg(MsgKind.NpcChanged)] public sealed record NpcChangedEvt(NpcDto Npc) : NetMessage;
[Msg(MsgKind.HordeTriggered)] public sealed record HordeTriggeredEvt(string Id) : NetMessage;
[Msg(MsgKind.HordeSpent)] public sealed record HordeSpentEvt(string Id) : NetMessage;
[Msg(MsgKind.BossDefeated)] public sealed record BossDefeatedEvt(int Floor) : NetMessage;
[Msg(MsgKind.AmbushSprung)] public sealed record AmbushSprungEvt(int Index) : NetMessage;
[Msg(MsgKind.PortalOpened)] public sealed record PortalOpenedEvt(float X, float Y, float Z) : NetMessage;
/// <summary>A wild portal (the portal generator's) opened at a world position, to stand <see cref="Seconds"/> more; 0 or less: it closed early (it collapsed, or the generator broke).</summary>
[Msg(MsgKind.WildPortalOpened)] public sealed record WildPortalOpenedEvt(int Id, float X, float Y, float Z, float Seconds) : NetMessage;
/// <summary>A wild portal threw member <see cref="Member"/> from one spot to another: every screen flashes and sounds at both ends (the body moves by ForcePose and snapshots).</summary>
[Msg(MsgKind.WildJump)] public sealed record WildJumpEvt(int Member, float FromX, float FromY, float FromZ, float ToX, float ToY, float ToZ) : NetMessage;
/// <summary>Where the floor objective stands (every couple of seconds, and on Ready).</summary>
[Msg(MsgKind.ObjectiveState)] public sealed record ObjectiveStateMsg(ObjectiveStateDto State) : NetMessage;
/// <summary>The floor objective is met: the stairs open.</summary>
[Msg(MsgKind.ObjectiveDone)] public sealed record ObjectiveDoneEvt(int Floor, string ObjectiveKind) : NetMessage;

// lethal hazards: the server owns every phase; a client animates from the server time the phase began
/// <summary>
/// A hazard entered a phase. Hazard is a (byte)HazardKind; Phase a PressPhase or SpikePhase byte; ServerTime the server's clock
/// when it began; DurationSeconds how long it lasts (0 open-ended, see <see cref="HazardSync"/>). Seconds since v17 (were ticks).
/// </summary>
[Msg(MsgKind.HazardPhase)] public sealed record HazardPhaseMsg(int Index, byte Hazard, byte Phase, double ServerTime, float DurationSeconds, bool Jammed, int Spent) : NetMessage;
/// <summary>The sender wants to pull a Mangled member clear; the server runs the hold.</summary>
[Msg(MsgKind.RescueIntent)] public sealed record RescueIntent(int Member) : NetMessage;
/// <summary>A downed player calling for help; everyone reads it in the log.</summary>
[Msg(MsgKind.ShoutIntent)] public sealed record ShoutIntent : NetMessage;
[Msg(MsgKind.MemberDowned)] public sealed record MemberDownedEvt(int Index) : NetMessage;
[Msg(MsgKind.MemberRevived)] public sealed record MemberRevivedEvt(int Index) : NetMessage;
[Msg(MsgKind.PartyWiped)] public sealed record PartyWipedEvt : NetMessage;
[Msg(MsgKind.LevelUp)] public sealed record LevelUpEvt(int Index) : NetMessage;
[Msg(MsgKind.ForcePose)] public sealed record ForcePose(int Member, PoseDto Pose) : NetMessage;
[Msg(MsgKind.Shake)] public sealed record ShakeEvt(float Amplitude, float Seconds) : NetMessage;
[Msg(MsgKind.Victory)] public sealed record VictoryEvt : NetMessage;
/// <summary>Something on the floor changed state: the client applies it to the node the ref names.</summary>
[Msg(MsgKind.Prop)] public sealed record PropEvt(string Ref, string What) : NetMessage;
/// <summary>A member's body performs for show: "victory" is the dance over a kill. Every screen plays it on that member.</summary>
[Msg(MsgKind.Emote)] public sealed record EmoteEvt(int Member, string Emote) : NetMessage;
/// <summary>The server's verdict on a client's "will you fight alongside us?": the fighter said yes (and now follows) or no.</summary>
[Msg(MsgKind.DialogueAnswer)] public sealed record DialogueAnswer(string NpcId, bool Accepted) : NetMessage;
/// <summary>
/// A hit left something to see (<see cref="FxKind"/> is a <see cref="HitFxKind"/>; not `Kind`, which every
/// <see cref="NetMessage"/> already has). Blood: <see cref="Pos"/> and <see cref="Dir"/> are world space, where it sprays
/// and toward whom. Arrow: <see cref="Pos"/> (the entry point) and <see cref="Dir"/> (the flight) are in the local frame of
/// the enemy <see cref="EnemyNetId"/>'s GlobalTransform, so a client rebuilds them from its own, interpolated copy and the
/// arrow lands in the body it draws. <see cref="Color"/> is reserved (always 0).
/// </summary>
[Msg(MsgKind.HitFxEvt)] public sealed record HitFxEvt(byte FxKind, NetVec Pos, NetVec Dir, int EnemyNetId, uint Color) : NetMessage;
/// <summary>A client pressed Cheer (v7): the server picks the lines and relays the bodies' emote.</summary>
[Msg(MsgKind.CheerIntent)] public sealed record CheerIntent : NetMessage;

// ---- fortune (v8) ---------------------------------------------------------------------------------------
/// <summary>The shrine's card: the boons on offer, a curse that may be lifted and its price, what walking away pays, the price line, who touched the altar.</summary>
[Msg(MsgKind.ShrineCard)] public sealed record ShrineCardMsg(List<string> Boons, string? LiftCurse, int LiftPrice, int SkipGold, string PriceLine, int Opener) : NetMessage;
/// <summary>A client's pick: 0..n-1 a boon, -1 walk away, -2 lift the curse. The server takes the first.</summary>
[Msg(MsgKind.ShrineChoiceIntent)] public sealed record ShrineChoiceIntent(int Choice) : NetMessage;
/// <summary>The card closes everywhere: "boon:id", "skip" or "lift:id".</summary>
[Msg(MsgKind.ShrineClosed)] public sealed record ShrineClosedEvt(string Outcome) : NetMessage;
/// <summary>The party's boons and curses, whole, whenever they change.</summary>
[Msg(MsgKind.FortuneSync)] public sealed record FortuneSync(List<string> Boons, List<string> Curses) : NetMessage;
/// <summary>A client buys Lucky Dip bundle <paramref name="Slot"/> (0..2) on its floor.</summary>
[Msg(MsgKind.LuckyDipIntent)] public sealed record LuckyDipIntent(int Slot) : NetMessage;
/// <summary>The floor's bought bundles and the purse, like ShopSync.</summary>
[Msg(MsgKind.LuckyDipSync)] public sealed record LuckyDipSync(int Floor, List<int> Bought, int Gold) : NetMessage;

// ---- run-structure (v9) ---------------------------------------------------------------------------------
/// <summary>The party wiped: the server's death card (epitaph, cause, killer, floor, wipe count, whether the run is over, the button's word).</summary>
[Msg(MsgKind.DeathCardEvt)] public sealed record DeathCardEvt(Adventure.Run.DeathCardModel Card) : NetMessage;
/// <summary>The floor card for the floor just left, sent as the next one is built.</summary>
[Msg(MsgKind.FloorCardEvt)] public sealed record FloorCardEvt(Adventure.Run.FloorCardModel Card) : NetMessage;
/// <summary>The run recap and its button's word (victory, or the Death Clause's end).</summary>
[Msg(MsgKind.RunRecapEvt)] public sealed record RunRecapEvt(Adventure.Run.RunRecapModel Recap, string Button) : NetMessage;

// ---- friends (v10) ---------------------------------------------------------------------------------------
/// <summary>A client's Yes or No on the stairs <paramref name="Ref"/> names (e.g. "stairs:down"); the server runs the ready-check.</summary>
[Msg(MsgKind.StairsReadyIntent)] public sealed record StairsReadyIntent(string Ref, bool Ready) : NetMessage;
/// <summary>Where the ready-check stands, for every HUD: "Descend? Count/Total ready · SecondsLeft s". Total == 0 means the check is over: hide the line.</summary>
[Msg(MsgKind.StairsReadyMsg)] public sealed record StairsReadyMsg(int Count, int Total, int SecondsLeft, int Direction) : NetMessage;
/// <summary>A client pinged this world point (where its camera looked); the server checks the cooldown and the range.</summary>
[Msg(MsgKind.PingIntent)] public sealed record PingIntent(NetVec At) : NetMessage;
/// <summary>A player's ping: a 2 s marker with their name, on every screen.</summary>
[Msg(MsgKind.PingEvt)] public sealed record PingEvt(string Name, NetVec At) : NetMessage;
/// <summary>A player brings a story hero in as a bot (the server runs it; it follows that player).</summary>
[Msg(MsgKind.AddBotIntent)] public sealed record AddBotIntent(string Hero) : NetMessage;
/// <summary>A player sends their bot (by member index) out of the party; it keeps its level and gear for next time.</summary>
[Msg(MsgKind.DismissBotIntent)] public sealed record DismissBotIntent(int Member) : NetMessage;
/// <summary>A member swung, shot or cast (the server saw it): every other screen plays the clip on that body.</summary>
[Msg(MsgKind.SwingEvt)] public sealed record SwingEvt(int Member, byte AbilityKind, bool Ranged) : NetMessage;
/// <summary>
/// Every item lying on the server's current floor, by id (the item check): a client drops any it shows that is not listed and
/// asks for the listed ones it lacks. Epoch (v14) names the floor build, so a check about a rebuilt floor of the same number is
/// not applied to the old one; Counts (v14, parallel to Ids: a pile's coins or a stack's count) let a client ask again for an
/// item whose count it shows wrong.
/// </summary>
[Msg(MsgKind.LootManifest)] public sealed record LootManifest(int Floor, List<Guid> Ids, int Epoch = 0, List<int>? Counts = null) : NetMessage;
/// <summary>A client lacks these listed items (the item check): the server sends each one's LootSpawned to that client. Epoch (v14): an ask about an older build is ignored.</summary>
[Msg(MsgKind.LootResyncIntent)] public sealed record LootResyncIntent(int Floor, List<Guid> Missing, int Epoch = 0) : NetMessage;
/// <summary>The state check: fingerprints of the shared bag, each member's lasting state, the purse, and whether the way down is sealed (see <see cref="StateCheck"/>).</summary>
[Msg(MsgKind.StateCheckMsg)] public sealed record StateCheckMsg(int Floor, uint Bag, int Gold, List<uint> Members, bool StairsLocked) : NetMessage;
/// <summary>A client's copy differs from the state check: send these again (the server answers at most once per check interval).</summary>
[Msg(MsgKind.StateResyncIntent)] public sealed record StateResyncIntent(bool Bag, List<int> Members, bool Gold) : NetMessage;
/// <summary>The prop check: the fingerprint of the server's props on <paramref name="Floor"/> (<see cref="PropCheck.Hash"/>), sent with each item check.</summary>
[Msg(MsgKind.PropCheckMsg)] public sealed record PropCheckMsg(int Floor, uint Hash) : NetMessage;
/// <summary>A client's props differ from the prop check: send it the whole prop state (answered at most once per check interval).</summary>
[Msg(MsgKind.PropResyncIntent)] public sealed record PropResyncIntent(int Floor) : NetMessage;
/// <summary>The server's props on <paramref name="Floor"/>, to one client: it moves its own to match, silently (<c>PropSync.ApplyLive</c>).</summary>
[Msg(MsgKind.PropStateMsg)] public sealed record PropStateMsg(int Floor, PropStateDto State) : NetMessage;
/// <summary>The enemy check: the net ids of every living enemy on the server's floor build <paramref name="Epoch"/>, with each item check (<see cref="WorldCheck.CompareEnemies"/>).</summary>
[Msg(MsgKind.EnemyCheckMsg)] public sealed record EnemyCheckMsg(int Floor, int Epoch, List<int> Alive) : NetMessage;
/// <summary>A client has no living copy of these listed enemies: the server sends each one's EnemySpawned to that client (once per check interval).</summary>
[Msg(MsgKind.EnemyResyncIntent)] public sealed record EnemyResyncIntent(int Floor, int Epoch, List<int> Missing) : NetMessage;
/// <summary>A client's floor change never arrived or failed to build (its watchdog): the server sends it the floor as it stands, as a FloorChange with Resync set.</summary>
[Msg(MsgKind.FloorResyncIntent)] public sealed record FloorResyncIntent(int Floor, int Epoch, string Reason) : NetMessage;

/// <summary>Kind &lt;-&gt; type, built once from the <see cref="MsgAttribute"/> tags.</summary>
public static class MsgRegistry
{
    private static readonly Dictionary<Type, MsgKind> KindByType = new();
    private static readonly Dictionary<MsgKind, Type> TypeByKind = new();

    static MsgRegistry()
    {
        foreach (var t in typeof(NetMessage).Assembly.GetTypes())
        {
            if (!t.IsSubclassOf(typeof(NetMessage)) || t.IsAbstract) continue;
            var attr = (MsgAttribute?)Attribute.GetCustomAttribute(t, typeof(MsgAttribute));
            if (attr == null) throw new InvalidOperationException($"{t.Name} needs a [Msg] attribute");
            if ((byte)attr.Kind >= 0x80) throw new InvalidOperationException($"{t.Name} has kind {(byte)attr.Kind}: the kind byte's top bit is the gzip flag, so kinds stop at 127 (use a free number below)");
            if (TypeByKind.ContainsKey(attr.Kind)) throw new InvalidOperationException($"{t.Name} reuses kind {attr.Kind} of {TypeByKind[attr.Kind].Name}");
            KindByType[t] = attr.Kind;
            TypeByKind[attr.Kind] = t;
        }
    }

    public static MsgKind KindOf(Type t) => KindByType.TryGetValue(t, out var k) ? k : throw new InvalidOperationException($"{t.Name} is not a registered message");
    public static Type? TypeOf(MsgKind kind) => TypeByKind.TryGetValue(kind, out var t) ? t : null;
    public static IEnumerable<Type> AllTypes => TypeByKind.Values;
}
