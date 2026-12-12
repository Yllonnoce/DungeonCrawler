using DungeonCrawler.Adventure.Ai;
using DungeonCrawler.Dungeon.Generation;

namespace DungeonCrawler.Adventure;

public enum BarkTrigger
{
    Kill, Hurt, Loot, LevelUp, BossSeen, Possess, Downed, Revived, Idle, Dance, Travel,
    // the Depths update (appended in contract order; the shipped campaign stores triggers by name)
    TrapSprung, Fell, PerfectBlow, Parried, Mimic, SecretFound, EliteSeen, Broke, ShrineBoon, ShrineCurse, GambleWin, GambleDud, LowHp, Cheer, CheerAnswer,
    // the mine cart's calls (stock only, never asked of the planner: RideBarks)
    CartComing, AllAboard, Heads, HoundLeap, LineBlocked, JumpCall,
    // a hero on foot nears a crevasse (stock only: RideBarks)
    Crevasse,
    // timber across the line ahead of the cart (plan 11; stock only: RideBarks)
    Barricade,
    // ride 3's live switch back: the early call and the last moment's (plan 11; stock only: RideBarks)
    SwitchBack, SwitchBackNow,
    // ride 4's runaway ore wagon breaking loose behind the train (plan 12; stock only: RideBarks)
    Runaway,
    // ride 4's split: wait to pass it, not yet (thrown short of it: the spur), now (passed: throw it behind us) (plan 12; stock only: RideBarks)
    SplitWait, SplitNotYet, SplitNow,
    // ride 4's cavern: the bridge going behind the train, a brake on it, the slag line's drop (plan 13; stock only: RideBarks)
    BridgeGoing, BridgeBrake, SlagDrop,
    // a boarder alone in a wagon with the prisoners: the call before it throws them off (plan 14 Task 5; stock only: RideBarks)
    BoarderThrow,
    // ride 5's lava pit: the deadly switch round it, called early and at the last moment (plan 15 Task 4; stock only: RideBarks)
    PitSwitch, PitSwitchNow,
    // ride 5's parked train on the line before the exit bridge, called 35 m before it (plan 15 Task 5; stock only: RideBarks)
    ParkedCart,
}

public sealed class VoicedCharacter
{
    public string Name { get; set; } = "";
    public string Epithet { get; set; } = "";
    [AiIgnore] public string? VoiceId { get; set; }
    [AiDescription("How they sound: VoiceStyle (a few words, at most 120 characters), DefaultDelivery (a delivery id), Voice (a listed voice name); null for the game's own villain voice.")]
    [AiNotNull] public Voice.Persona? Persona { get; set; }
}

public sealed class FactionPlan
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public List<string> EnemyIds { get; set; } = new();
}

public sealed class TierPlan
{
    public int Index { get; set; }
    public string Theme { get; set; } = "";
    public string Beat { get; set; } = "";
    public string BossName { get; set; } = "";
    [AiNotNull] public string? BossSignature { get; set; }
    public Line EnterLine { get; set; } = new();
}

/// <summary>Generator knobs a campaign may override per floor. Null keeps the tier's value. Clamped on apply.</summary>
public sealed class SpecOverrides
{
    [AiNotNull] public int? EnemyCount { get; set; }
    [AiNotNull] public int? ChestCount { get; set; }
    [AiNotNull] public int? LockedChestCount { get; set; }
    [AiNotNull] public int? TrapCount { get; set; }
    [AiNotNull] public int? VaultCount { get; set; }
    [AiNotNull] public int? LedgeCount { get; set; }
    [AiNotNull] public int? PitCount { get; set; }
    [AiNotNull] public int? SecretCount { get; set; }
    [AiNotNull] public float? HighRoomChance { get; set; }
    [AiDescription("Gatehouses, bandit camps or ruined colonnades built inside big rooms, 0 to 3.")]
    [AiNotNull] public int? StructureCount { get; set; }
    [AiDescription("Rubble mounds heaped on room floors, 0 to 6.")]
    [AiNotNull] public int? RubbleCount { get; set; }
    [AiDescription("Rooms with breaches in their walls that a horde can pour from, 0 to 8.")]
    [AiNotNull] public int? NestCount { get; set; }
    [AiDescription("Ponds or streams laid in rooms, 0 to 3.")]
    [AiNotNull] public int? WaterCount { get; set; }
    // hidden from the AI planner until a railed floor plays as a chase; hand-written plans may still set it
    [AiDescription("Stops on a mine-cart line round the outside of a ring floor, 0 to 6; 0 means no rails.")]
    [AiIgnore] public int? RailCount { get; set; }
    [AiDescription("True: the mine-cart line runs the whole way round the ring, and the stairs down are beside the start.")]
    [AiIgnore] public bool? RailLoop { get; set; }
    [AiDescription("Cells of rock outside a railed ring's rooms for the line to weave in, 6 to 16.")]
    [AiIgnore] public int? RailBand { get; set; }
    [AiDescription("True: crevasses cut the floor: chasms beside the mine-cart line and plank crossings in the halls.")]
    [AiIgnore] public bool? Crevasses { get; set; }
    [AiDescription("The ride (1-based) whose slag line ends at a broken bridge over a crevasse, 0 for none; needs Crevasses.")]
    [AiIgnore] public int? BrokenBridgeRide { get; set; }
    [AiDescription("The ride (1-based) with the split's crevasse cut outward of the slag line, 0 for none; needs Crevasses.")]
    [AiIgnore] public int? SplitRide { get; set; }
    [AiDescription("The ride (1-based) whose party line has a lava pit with a deadly switch round it, 0 for none; needs Crevasses.")]
    [AiIgnore] public int? PitRide { get; set; }
    [AiDescription("True: the exit room and the rooms off it become an island reached only by a rail bridge over lava; needs Crevasses.")]
    [AiIgnore] public bool? ExitIsland { get; set; }

    public bool IsEmpty => EnemyCount == null && ChestCount == null && LockedChestCount == null && TrapCount == null && VaultCount == null
                           && LedgeCount == null && PitCount == null && SecretCount == null && HighRoomChance == null && StructureCount == null && WaterCount == null && RubbleCount == null && NestCount == null && RailCount == null && RailLoop == null && RailBand == null && Crevasses == null && BrokenBridgeRide == null && SplitRide == null && PitRide == null && ExitIsland == null;

    public FloorSpec Apply(FloorSpec spec) => spec with
    {
        EnemyCount = Math.Clamp(EnemyCount ?? spec.EnemyCount, 3, 16),
        ChestCount = Math.Clamp(ChestCount ?? spec.ChestCount, 1, 4),
        LockedChestCount = Math.Clamp(LockedChestCount ?? spec.LockedChestCount, 0, 2),
        TrapCount = Math.Clamp(TrapCount ?? spec.TrapCount, 0, 8),
        VaultCount = Math.Clamp(VaultCount ?? spec.VaultCount, 0, 2),
        LedgeCount = Math.Clamp(LedgeCount ?? spec.LedgeCount, 0, 2),
        PitCount = spec.BossFloor ? 0 : Math.Clamp(PitCount ?? spec.PitCount, 0, 2),
        SecretCount = Math.Clamp(SecretCount ?? spec.SecretCount, 0, 3),
        HighRoomChance = Math.Clamp(HighRoomChance ?? spec.HighRoomChance, 0f, 1f),
        StructureCount = Math.Clamp(StructureCount ?? spec.StructureCount, 0, 3),
        RubbleCount = Math.Clamp(RubbleCount ?? spec.RubbleCount, 0, 6),
        NestCount = Math.Clamp(NestCount ?? spec.NestCount, 0, 8),
        WaterCount = Math.Clamp(WaterCount ?? spec.WaterCount, 0, 3),
        RailCount = Math.Clamp(RailCount ?? spec.RailCount, 0, 6),
        RailLoop = RailLoop ?? spec.RailLoop,
        RailBand = Math.Clamp(RailBand ?? spec.RailBand, RailRules.Band, 16),
        Crevasses = Crevasses ?? spec.Crevasses,
        BrokenBridgeRide = Math.Clamp(BrokenBridgeRide ?? spec.BrokenBridgeRide, 0, 6),
        SplitRide = Math.Clamp(SplitRide ?? spec.SplitRide, 0, 6),
        PitRide = Math.Clamp(PitRide ?? spec.PitRide, 0, 6),
        ExitIsland = ExitIsland ?? spec.ExitIsland,
    };
}

/// <summary>A recurring character: the same name and voice whenever they turn up, and a secret the run pays off.</summary>
public sealed class CastMember
{
    [AiDescription("Short id such as cast_warden; NPCs on floors refer to it with CastId.")]
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    [AiDescription("Who they are to the party in a few words: a guide who talks too much, a rival captain, a prisoner.")]
    public string Role { get; set; } = "";
    [AiDescription("What they hide and when it should come out; never said outright before its floor.")]
    public string Secret { get; set; } = "";
    [AiIgnore] public string? VoiceId { get; set; }
    [AiDescription("How they sound: VoiceStyle (a few words, at most 120 characters, a distinct person: a boastful captain, a cheerful gravedigger, a sly fence), DefaultDelivery (a delivery id), Voice (a listed voice name).")]
    [AiNotNull] public Voice.Persona? Persona { get; set; }
    [AiDescription("True for the one cast member who sells to the party from the safe rooms; never a story NPC, never a Secret, quest or Betray.")]
    public bool Merchant { get; set; }
}

public sealed class CluePlan
{
    public string Id { get; set; } = "";
    [AiDescription("The floor an Investigate quest will place this clue on.")]
    public int Floor { get; set; }
    [AiDescription("What the clue says or shows, at most 160 characters; each clue points at part of the truth.")]
    public string Text { get; set; } = "";
}

/// <summary>The question the whole descent asks, its hidden answer, the clues that lead there and where it pays off.</summary>
public sealed class MysteryPlan
{
    [AiDescription("The question the party is trying to answer, one sentence.")]
    public string Question { get; set; } = "";
    [AiDescription("The answer, one or two sentences; only the payoff floor may say it.")]
    public string Truth { get; set; } = "";
    public List<CluePlan> Clues { get; set; } = new();
    [AiDescription("The floor where the truth comes out, between 12 and 19.")]
    public int PayoffFloor { get; set; }
    [AiDescription("How the truth changes the payoff floor: what the party finds or who they face, in two sentences.")]
    public string Payoff { get; set; } = "";
}

public sealed class FloorOutline
{
    public int Floor { get; set; }
    public string Title { get; set; } = "";
    public string Mood { get; set; } = "";
    [AiDescription("Empty for a quiet floor (at most one spoken line, no NPC). For a story floor: the beat in one or two sentences naming the cast id who appears, the clue or choice or betrayal that happens, and any earlier flag it answers.")]
    public string Story { get; set; } = "";
    [AiDescription("The floor's look: one of the theme ids listed for its tier, or null for the game's own pick.")]
    [AiNotNull] public string? Theme { get; set; }
    [AiDescription("The floor's shape: one of the layout ids listed (standard, labyrinth, ring, mine, flooded, burning), or null for the game's own deal. Boss floors take standard, ring, flooded or burning only.")]
    [AiNotNull] public string? Layout { get; set; }
    [AiDescription("What the floor asks beyond the stairs: one of the objective ids listed (jailbreak, toxic, ritual, shiftingvault, portalgenerator), or null for none or the game's own deal. Never floor 1 or a boss floor, never two objective floors in a row, about eight in twenty; toxic needs two heights (not labyrinth or flooded), shiftingvault and portalgenerator not labyrinth.")]
    [AiNotNull] public string? Objective { get; set; }
    public SpecOverrides SpecOverrides { get; set; } = new();
}

/// <summary>One thing the antagonist says when something happens. Coarse by default; the clean twin is used when cursing is off or a voice provider refuses the words.</summary>
public sealed class TauntPlan
{
    [AiDescription("When it is said: FloorEnter, Capture, Freed, AllFreed, GasThickens, GasLethal, WrongLever, GateShift, VaultOpened, RitualStart, RitualistDown, WaveBreak, RitualDone, ObjectiveDone, Idle, RegulatorPulled, GeneratorBroken, PortalJump, MemberDowned, PartyWiped, Descend, Reinforcements, Crushed, EliteSlain, ShrineUsed, MimicSprung, AllyDead, AllyLeft, Gamble.")]
    public string Trigger { get; set; } = "";
    [AiDescription("The objective kind the line belongs to (jailbreak, toxic, ritual, shiftingvault, portalgenerator) or null for any floor; FloorEnter lines should name one.")]
    [AiNotNull] public string? Objective { get; set; }
    [AiDescription("What the antagonist says, in their own voice, at most 220 characters; may curse. Tokens {party}, {floor} and {prisoner} are filled in.")]
    public Line Line { get; set; } = new();
    [AiDescription("The same line with the cursing taken out, for players who turned it off.")]
    [AiNotNull] public Line? CleanLine { get; set; }
    [AiNotNull] public string? RequiresFlag { get; set; }
    [AiNotNull] public string? ForbidsFlag { get; set; }
    /// <summary>Added from the stock bank, not written for this campaign.</summary>
    [AiIgnore] public bool FromStock { get; set; }
}

public sealed class BarkLine
{
    public BarkTrigger Trigger { get; set; }
    public Line Line { get; set; } = new();
}

/// <summary>All of one party member's barks.</summary>
public sealed class BarkSet
{
    public string Member { get; set; } = "";
    public List<BarkLine> Lines { get; set; } = new();
}

/// <summary>One line of a banter exchange: who says it (a roster name) and what.</summary>
public sealed class BanterLinePlan
{
    public string Member { get; set; } = "";
    public Line Line { get; set; } = new();
}

/// <summary>
/// An exchange between heroes on a quiet mile: two to four lines, gated by floor, tier, a run flag, a gag counter, and
/// whether it may play more than once a run. Said-state is kept by <see cref="Id"/> through <c>BarkRepeat</c>.
/// </summary>
public sealed class BanterPlan
{
    public string Id { get; set; } = "";
    public List<BanterLinePlan> Lines { get; set; } = new();
    public int MinFloor { get; set; } = 1;
    [AiNotNull] public int? Tier { get; set; }
    [AiNotNull] public string? RequiresFlag { get; set; }
    public bool OncePerRun { get; set; }
    /// <summary>The running-gag counter this exchange reads (gerald, doors, empty); null for none.</summary>
    [AiNotNull] public string? Counter { get; set; }
    /// <summary>The counter must have reached this before the exchange plays.</summary>
    public int MinCount { get; set; }
    /// <summary>Whether playing this exchange adds one to its counter (a new Gerald) or only reads it (the doors already opened).</summary>
    public bool Bumps { get; set; } = true;
    /// <summary>The deed-unlocked set this exchange belongs to (run-structure: wipes, mimic, shrines, guard, parry, elites, rescue, hardcore); null for the stock and a campaign's own.</summary>
    [AiNotNull] public string? Set { get; set; }
}

/// <summary>What the merchant says on one floor: on meeting the party, when asked how it goes, and when opening the shop.</summary>
public sealed class MerchantFloorLines
{
    public int Floor { get; set; }
    [AiDescription("Said as the party walks into the safe room, at most 220 characters.")]
    public Line Greeting { get; set; } = new();
    [AiDescription("His remark on how the descent is going, at most 220 characters; never a truth about the dungeon.")]
    public Line Progress { get; set; } = new();
    [AiDescription("Said as he opens his wares, at most 220 characters.")]
    public Line Trade { get; set; } = new();
}

/// <summary>The trader who follows the party down: one briefing at the hire, a few lines per floor, and what he says when gathered.</summary>
public sealed class MerchantPlan
{
    [AiDescription("The hire conversation: nodes hire, quakes, deal, sendoff; every path reaches deal.")]
    public NpcScript Briefing { get; set; } = new();
    [AiDescription("One entry for each floor 1 to 20.")]
    public List<MerchantFloorLines> FloorLines { get; set; } = new();
    [AiDescription("Three short lines about the enemies gathering outside his door, said as more of them arrive.")]
    public List<Line> Gathering { get; set; } = new();

    /// <summary>An empty section counts as absent.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public bool IsEmpty => Briefing.Nodes.Count == 0 || FloorLines.Count == 0;

    /// <summary>The floor's lines, or past the last authored floor (endless floors 21 and on) the deepest authored floor's below it; null above them all.</summary>
    public MerchantFloorLines? For(int floor) =>
        FloorLines.FirstOrDefault(f => f.Floor == floor) ?? FloorLines.Where(f => f.Floor <= floor).MaxBy(f => f.Floor);

    /// <summary>Every line he speaks: the briefing's nodes, each floor's greeting, progress and trade in floor order, then the gathering calls.</summary>
    public IEnumerable<Line> AllLines()
    {
        foreach (var node in Briefing.Nodes) yield return node.Line;
        foreach (var fl in FloorLines.OrderBy(f => f.Floor)) { yield return fl.Greeting; yield return fl.Progress; yield return fl.Trade; }
        foreach (var l in Gathering) yield return l;
    }
}

/// <summary>The arc of a whole run, written once at New Game. Floors are detailed later as <see cref="FloorPlan"/>s.</summary>
public sealed class CampaignPlan
{
    [AiIgnore] public int SchemaVersion { get; set; } = PlanFormat.CurrentVersion;
    [AiIgnore] public string Source { get; set; } = PlanSources.Offline;
    [AiIgnore] public ulong GameSeed { get; set; }
    public string Title { get; set; } = "";
    public string Synopsis { get; set; } = "";
    public VoicedCharacter Antagonist { get; set; } = new();
    [AiIgnore] public string? NarratorVoiceId { get; set; }
    [AiDescription("Four to six recurring characters the party meets more than once, plus exactly one merchant (Merchant true).")]
    public List<CastMember> Cast { get; set; } = new();
    public MysteryPlan Mystery { get; set; } = new();
    public List<FactionPlan> Factions { get; set; } = new();
    public List<TierPlan> Tiers { get; set; } = new();
    public List<FloorOutline> Floors { get; set; } = new();
    [AiDescription("Leave empty in the outline; barks are written in a separate call.")]
    public List<BarkSet> Barks { get; set; } = new();
    /// <summary>Exchanges written for this campaign, played beside the stock bank; the planner is not asked for these.</summary>
    [AiIgnore] public List<BanterPlan> Banter { get; set; } = new();
    [AiDescription("The antagonist's taunts, thrown at the party as the floors' trials play out: two or three per trigger, spiteful and theatrical, free to curse (period oaths and modern profanity both), each with a clean twin.")]
    public List<TauntPlan> Taunts { get; set; } = new();
    [AiDescription("The merchant's lines: Briefing (nodes hire, quakes, deal, sendoff; two replies on the first three; every path reaches deal), FloorLines for floors 1 to 20 (Greeting, Progress, Trade, each at most 220 characters; floors 1-6 greedy and cheerful, 7-13 uneasy, 14-19 frightened, 20 a send-off), and three Gathering lines. He never states a truth about the dungeon.")]
    [AiNotNull] public MerchantPlan? Merchant { get; set; }
    /// <summary>Free-form continuity notes the planner keeps for itself between floors.</summary>
    public string ArcNotes { get; set; } = "";
    /// <summary>What <see cref="CampaignRepair.MerchantOnLoad"/> changed in memory on a campaign read from disk, so writing it back leaves the file as it was; null when nothing was.</summary>
    [AiIgnore, System.Text.Json.Serialization.JsonIgnore] public MerchantLoadRepair? LoadRepair { get; set; }

    public FloorOutline? OutlineFor(int floor) => Floors.FirstOrDefault(f => f.Floor == floor);
    public CastMember? MerchantCast() => Cast.FirstOrDefault(c => c.Merchant);
    /// <summary>The merchant's lines: the campaign's own, or the generic bank's when the section is missing or empty.</summary>
    public MerchantPlan MerchantOrGeneric() => Merchant is { IsEmpty: false } m ? m : Voice.MerchantLineBank.Generic(Title, Antagonist.Name);
    public CastMember? CastFor(string? id) => id == null ? null : Cast.FirstOrDefault(c => c.Id == id);
    public bool IsStoryFloor(int floor) => !string.IsNullOrWhiteSpace(OutlineFor(floor)?.Story);
    public TierPlan? TierFor(int tierIndex) => Tiers.FirstOrDefault(t => t.Index == tierIndex);
}
