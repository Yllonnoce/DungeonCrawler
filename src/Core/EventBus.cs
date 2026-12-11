using DungeonCrawler.Items;
using Godot;

namespace DungeonCrawler.Core;

/// <summary>
/// Gameplay -> UI event hub. Gameplay code raises these; UI subscribes in _Ready and unsubscribes in _ExitTree.
/// Uses plain C# events (not Godot signals) so payloads can be plain C# types.
/// Registered as an autoload so it exists for the whole session.
/// </summary>
public partial class EventBus : Node
{
    public static EventBus Instance { get; private set; } = null!;

    /// <summary>(newFloorIndex, delta) where delta is +1 descending, -1 ascending, 0 reload.</summary>
    public event Action<int, int>? FloorChanged;
    /// <summary>A party member's stats changed (hp, mana, cooldown). Payload is the member index.</summary>
    public event Action<int>? MemberChanged;
    /// <summary>The party purse changed: new total, and the change (0 when a client mirror is set to the same total).</summary>
    public event Action<int, int>? GoldChanged;
    public event Action<ItemInstance>? ItemPickedUp;
    /// <summary>Free-text line for the HUD message log.</summary>
    public event Action<string>? Message;
    /// <summary>A sound cue name (see AudioManager.Cues).</summary>
    public event Action<string>? Sfx;
    /// <summary>An enemy just died (raised once, before loot drops).</summary>
    public event Action<Enemies.Enemy>? EnemyDied;
    public event Action<Adventure.QuestState>? QuestChanged;
    /// <summary>A Recover-quest item entered the bag (payload: live quest key).</summary>
    public event Action<string>? QuestItemPicked;
    public event Action<string, Adventure.NpcEventKind>? NpcEvent;
    /// <summary>The player picked a dialogue option with an effect (npc id, effect).</summary>
    public event Action<string, Adventure.DialogueEffect, string?>? DialogueEffectChosen;
    /// <summary>A dialogue node came up on this screen (npc id, node id): the tavern's deal pays the seed money.</summary>
    public event Action<string, string>? DialogueNode;
    /// <summary>Narrator or character line for the subtitle strip (text, voice line id).</summary>
    public event Action<string, string?>? Narration;
    /// <summary>Narration with its clean twin (text, voice line id, clean text, clean voice line id): what the server sends so each client picks its own.</summary>
    public event Action<string, string?, string?, string?>? NarrationEx;
    /// <summary>The HUD objective line (empty to clear).</summary>
    public event Action<string>? ObjectiveChanged;
    public event Action<int>? BossDefeated;
    /// <summary>A floor objective was met (floor, kind).</summary>
    public event Action<int, Dungeon.Generation.FloorObjectiveKind>? ObjectiveCompleted;
    /// <summary>Something happened inside a floor objective (kind, trigger, detail).</summary>
    public event Action<Dungeon.Generation.FloorObjectiveKind, Adventure.Objectives.ObjectiveTrigger, string?>? ObjectiveEvent;
    /// <summary>One of ours hit something (member, result).</summary>
    public event Action<Characters.CharacterState, Combat.DamageResult>? HitLanded;
    public event Action<int, float>? MemberDamaged;
    public event Action<int>? MemberDowned;
    public event Action? PartyWiped;
    public event Action<int, Combat.AbilityKind>? AbilityUsed;
    public event Action<int>? LeadChanged;
    /// <summary>Members were added, parked or unparked: the HUD rebuilds its portraits.</summary>
    public event Action? RosterChanged;
    /// <summary>The shared bag's contents changed (on a client: the server's BagSync arrived). Open screens redraw.</summary>
    public event Action? BagChanged;
    public event Action<Enemies.Enemy>? BossSeen;
    /// <summary>A tier guardian fell to half its health (once per boss): the moment for its middle line.</summary>
    public event Action<Enemies.Enemy>? BossHalf;
    /// <summary>An alarm runner reached its target collective; hordes set to the alarm break loose.</summary>
    public event Action<string>? AlarmRaised;
    /// <summary>A chest was opened at a world position; hordes set to a chest in their room break loose.</summary>
    public event Action<Vector3>? ChestOpened;
    /// <summary>A member's hit finished off a target.</summary>
    public event Action<Characters.CharacterState>? MemberKill;
    /// <summary>A member's body has begun its victory dance (index into the party).</summary>
    public event Action<int>? MemberDance;
    public event Action<int>? LevelUp;
    public event Action<int>? MemberRevived;
    /// <summary>A party member was killed outright by a lethal hazard (the Press, spikes) and lies Mangled.</summary>
    /// <summary>A lethal hazard changed phase (index on the floor, the new phase as a byte of PressPhase or SpikePhase).</summary>
    public event Action<int, byte>? HazardPhase;
    public event Action<int, string>? MemberKilledByHazard;
    /// <summary>An enemy died to a lethal hazard: an environmental kill, no loot.</summary>
    public event Action<Enemies.Enemy, string>? EnemyKilledByHazard;
    /// <summary>A fighting NPC (a recruited fighter) landed the blow that killed an enemy.</summary>
    public event Action<Adventure.Npc>? NpcKill;
    // ---- world hooks a dedicated server forwards to its clients ----
    public event Action<Items.LootDrop>? LootSpawned;
    public event Action<Guid, int>? LootRemoved;
    /// <summary>(net ref such as "door:1", what happened: opened, pulled, revealed, disarmed, sprung, broken).</summary>
    public event Action<string, string>? PropChanged;
    /// <summary>An enemy took damage: how much, what it read as, and the party index of the striker (-1 for ticks, hazards, thorns and the ignition).</summary>
    public event Action<Enemies.Enemy, float, Combat.HitFlavor, int>? EnemyHurt;
    /// <summary>(kind, where, direction, the enemy hit), all world-space: blood or a stuck arrow where the server or a solo game resolved a hit.</summary>
    public event Action<Net.HitFxKind, Vector3, Vector3, Enemies.Enemy>? HitFx;
    public event Action<Combat.Projectile>? ProjectileFired;
    public event Action<Dungeon.Props.Trap>? TrapPlaced;
    /// <summary>(floor, delta, first visit): Main finished building and restoring a floor.</summary>
    public event Action<int, int, bool>? FloorBuilt;
    /// <summary>An enemy that was not in the plan appeared (summon, horde).</summary>
    public event Action<Enemies.Enemy>? EnemySpawned;
    /// <summary>An enemy began a wind-up or a signature telegraph (the state's name: "Attack", "Shoot", "Signature:Slam"); the server relays it to clients.</summary>
    public event Action<Enemies.Enemy, string>? EnemyTelegraph;
    /// <summary>A server shook a remote player's body (member, amplitude, seconds): its own screen is told (<c>ShakeEvt</c>).</summary>
    public event Action<int, float, float>? RemoteShake;
    public void RaiseRemoteShake(int member, float amplitude, float seconds) => RemoteShake?.Invoke(member, amplitude, seconds);
    public void RaiseEnemyTelegraph(Enemies.Enemy enemy, string state) => EnemyTelegraph?.Invoke(enemy, state);
    public event Action<string>? HordeTriggered;
    public event Action<string>? HordeSpent;
    /// <summary>An ambusher broke cover (its point index on the floor); clients show the burst.</summary>
    public event Action<int>? AmbushSprung;
    /// <summary>A reinforcement portal opened at a world position; clients show the rift.</summary>
    public event Action<Vector3>? PortalOpened;
    public void RaiseAmbushSprung(int index) => AmbushSprung?.Invoke(index);
    public void RaisePortalOpened(Vector3 at) => PortalOpened?.Invoke(at);
    /// <summary>A wild portal (the portal generator's) opened: its id, where, and the seconds it stands (0 or less: it closed early). Never a <see cref="PortalOpened"/>.</summary>
    public event Action<int, Vector3, float>? WildPortalOpened;
    public void RaiseWildPortalOpened(int id, Vector3 at, float seconds) => WildPortalOpened?.Invoke(id, at, seconds);
    /// <summary>A wild portal threw a member (index, from, to): every screen flashes and sounds at both ends.</summary>
    public event Action<int, Vector3, Vector3>? WildJump;
    public void RaiseWildJump(int member, Vector3 from, Vector3 to) => WildJump?.Invoke(member, from, to);
    /// <summary>The party entered (true) or left (false) the safe room.</summary>
    public event Action<bool>? SafeRoomChanged;
    public void RaiseSafeRoomChanged(bool inside) => SafeRoomChanged?.Invoke(inside);
    /// <summary>
    /// The shut-out creatures sent another group to the safe room's door, at least one creature of it made: carries the
    /// number of creatures gathered on this floor so far (since it was built or loaded), not groups; the merchant's
    /// remarks count these. The group count, which the clock and the save use, is <c>SafeRoomController.Gathered</c>.
    /// </summary>
    public event Action<int>? Gathered;
    /// <param name="creaturesTotal">Creatures gathered on this floor so far, this group included.</param>
    public void RaiseGathered(int creaturesTotal) => Gathered?.Invoke(creaturesTotal);
    /// <summary>(member name, line): a companion spoke; a client plays the voice with its own key.</summary>
    public event Action<string, Adventure.Line>? Bark;

    // ---- the Depths update: moments the party and the villain react to (plan: writing owns these) ----
    /// <summary>An elite (named creature) came into the party's sight: the enemy.</summary>
    public event Action<Enemies.Enemy>? EliteSeen;
    public void RaiseEliteSeen(Enemies.Enemy e) => EliteSeen?.Invoke(e);
    /// <summary>An elite died: the enemy.</summary>
    public event Action<Enemies.Enemy>? EliteSlain;
    public void RaiseEliteSlain(Enemies.Enemy e) => EliteSlain?.Invoke(e);
    /// <summary>A chest turned out to have teeth: where it stands.</summary>
    public event Action<Vector3>? MimicSprung;
    public void RaiseMimicSprung(Vector3 at) => MimicSprung?.Invoke(at);
    /// <summary>(member index, isBoon): a member used a shrine and got a boon (true) or a curse (false).</summary>
    public event Action<int, bool>? ShrineUsed;
    public void RaiseShrineUsed(int member, bool isBoon) => ShrineUsed?.Invoke(member, isBoon);
    /// <summary>A hidden room was opened: the floor number.</summary>
    public event Action<int>? SecretFound;
    public void RaiseSecretFound(int floor) => SecretFound?.Invoke(floor);
    /// <summary>A trap sprang under a member: the member index.</summary>
    public event Action<int>? TrapSprung;
    public void RaiseTrapSprung(int member) => TrapSprung?.Invoke(member);
    /// <summary>A member took landing damage from a drop or a pit: the member index.</summary>
    public event Action<int>? MemberFell;
    public void RaiseMemberFell(int member) => MemberFell?.Invoke(member);
    /// <summary>A member landed a perfect heavy blow: the member index.</summary>
    public event Action<int>? PerfectBlow;
    public void RaisePerfectBlow(int member) => PerfectBlow?.Invoke(member);
    /// <summary>A member parried: the member index.</summary>
    public event Action<int>? Parried;
    public void RaiseParried(int member) => Parried?.Invoke(member);
    /// <summary>A member blocked with perfect timing: the member index.</summary>
    public event Action<int>? PerfectBlock;
    public void RaisePerfectBlock(int member) => PerfectBlock?.Invoke(member);
    /// <summary>(member index, win): a member bought the merchant's blind bundle and it was worth it (true) or a dud (false).</summary>
    public event Action<int, bool>? Gambled;
    public void RaiseGambled(int member, bool win) => Gambled?.Invoke(member, win);
    /// <summary>A member pressed Cheer: the member index.</summary>
    public event Action<int>? Cheer;
    public void RaiseCheer(int member) => Cheer?.Invoke(member);
    /// <summary>A member tried to buy something they cannot afford: the member index.</summary>
    public event Action<int>? BrokeAtShop;
    public void RaiseBrokeAtShop(int member) => BrokeAtShop?.Invoke(member);
    /// <summary>A member dropped under a quarter of their health for the first time on this floor: the member index.</summary>
    public event Action<int>? LowHp;
    public void RaiseLowHp(int member) => LowHp?.Invoke(member);
    /// <summary>A boon was taken: its id.</summary>
    public event Action<string>? BoonTaken;
    public void RaiseBoonTaken(string id) => BoonTaken?.Invoke(id);
    /// <summary>A curse was taken: its id.</summary>
    public event Action<string>? CurseTaken;
    public void RaiseCurseTaken(string id) => CurseTaken?.Invoke(id);
    /// <summary>(floor, cause id): the party wiped and the director inferred what killed them (a <c>WipeCause</c> id).</summary>
    public event Action<int, string>? PartyWipedBy;
    public void RaisePartyWipedBy(int floor, string cause) => PartyWipedBy?.Invoke(floor, cause);
    /// <summary>(floor, seconds): a floor's ledger closed with the time spent on it.</summary>
    public event Action<int, int>? FloorLedgerClosed;
    public void RaiseFloorLedgerClosed(int floor, int seconds) => FloorLedgerClosed?.Invoke(floor, seconds);
    /// <summary>A Mangled member was pulled free (member, rescuer): run-structure's ledger and the Pulled Free deed.</summary>
    public event Action<int, int>? MemberRescued;
    public void RaiseMemberRescued(int member, int rescuer) => MemberRescued?.Invoke(member, rescuer);
    /// <summary>Coins found on the floor (after the heat multiplier): the floor card's gold.</summary>
    public event Action<int>? GoldFound;
    public void RaiseGoldFound(int coins) => GoldFound?.Invoke(coins);

    public void PlaySfx(string cue) => Sfx?.Invoke(cue);

    public override void _Ready() => Instance = this;

    public void RaiseFloorChanged(int floorIndex, int delta) => FloorChanged?.Invoke(floorIndex, delta);
    public void RaiseMemberChanged(int index) => MemberChanged?.Invoke(index);
    public void RaiseItemPickedUp(ItemInstance item) => ItemPickedUp?.Invoke(item);
    public void RaiseEnemyDied(Enemies.Enemy enemy) => EnemyDied?.Invoke(enemy);
    public void RaiseQuestChanged(Adventure.QuestState quest) => QuestChanged?.Invoke(quest);
    public void RaiseQuestItemPicked(string questKey) => QuestItemPicked?.Invoke(questKey);
    public void RaiseNpcEvent(string npcId, Adventure.NpcEventKind kind) => NpcEvent?.Invoke(npcId, kind);
    public void RaiseDialogueNode(string npcId, string nodeId) => DialogueNode?.Invoke(npcId, nodeId);
    public void RaiseDialogueEffect(string npcId, Adventure.DialogueEffect effect, string? flag = null) => DialogueEffectChosen?.Invoke(npcId, effect, flag);
    public void RaiseNarration(string text, string? voiceId) { Log(text); Narration?.Invoke(text, voiceId); NarrationEx?.Invoke(text, voiceId, null, null); }
    /// <summary>A line with a coarse and a clean form: the local screen shows what the setting picked; the wire carries both.</summary>
    public void RaiseNarration(string text, string? voiceId, string? cleanText, string? cleanVoiceId) { Log(text); Narration?.Invoke(text, voiceId); NarrationEx?.Invoke(text, voiceId, cleanText, cleanVoiceId); }
    public void RaiseObjectiveChanged(string text) => ObjectiveChanged?.Invoke(text);
    public void RaiseBossDefeated(int floor) => BossDefeated?.Invoke(floor);
    public void RaiseObjectiveCompleted(int floor, Dungeon.Generation.FloorObjectiveKind kind) => ObjectiveCompleted?.Invoke(floor, kind);
    public void RaiseObjectiveEvent(Dungeon.Generation.FloorObjectiveKind kind, Adventure.Objectives.ObjectiveTrigger trigger, string? detail = null) => ObjectiveEvent?.Invoke(kind, trigger, detail);
    public void RaiseHitLanded(Characters.CharacterState m, Combat.DamageResult r) => HitLanded?.Invoke(m, r);
    public void RaiseMemberDamaged(int index, float amount) => MemberDamaged?.Invoke(index, amount);
    public void RaiseMemberDowned(int index) => MemberDowned?.Invoke(index);
    public void RaisePartyWiped() => PartyWiped?.Invoke();
    public void RaiseAbilityUsed(int index, Combat.AbilityKind kind) => AbilityUsed?.Invoke(index, kind);
    public void RaiseGoldChanged(int total, int delta) => GoldChanged?.Invoke(total, delta);
    public void RaiseLeadChanged(int index) => LeadChanged?.Invoke(index);
    public void RaiseRosterChanged() => RosterChanged?.Invoke();
    public void RaiseBagChanged() => BagChanged?.Invoke();
    public void RaiseBossSeen(Enemies.Enemy boss) => BossSeen?.Invoke(boss);
    public void RaiseBossHalf(Enemies.Enemy boss) => BossHalf?.Invoke(boss);
    public void RaiseAlarmRaised(string collectiveId) => AlarmRaised?.Invoke(collectiveId);
    public void RaiseChestOpened(Vector3 at) => ChestOpened?.Invoke(at);
    public void RaiseMemberKill(Characters.CharacterState m) => MemberKill?.Invoke(m);
    public void RaiseMemberDance(int index) => MemberDance?.Invoke(index);
    public void RaiseNpcKill(Adventure.Npc npc) => NpcKill?.Invoke(npc);
    public void RaiseLevelUp(int index) => LevelUp?.Invoke(index);
    public void RaiseHazardPhase(int index, byte phase) => HazardPhase?.Invoke(index, phase);
    public void RaiseMemberKilledByHazard(int index, string source) => MemberKilledByHazard?.Invoke(index, source);
    public void RaiseEnemyKilledByHazard(Enemies.Enemy enemy, string source) => EnemyKilledByHazard?.Invoke(enemy, source);
    public void RaiseMemberRevived(int index) => MemberRevived?.Invoke(index);
    public void RaiseLootSpawned(Items.LootDrop drop) => LootSpawned?.Invoke(drop);
    public void RaiseHitFx(Net.HitFxKind kind, Vector3 pos, Vector3 dir, Enemies.Enemy enemy) => HitFx?.Invoke(kind, pos, dir, enemy);
    public void RaiseLootRemoved(Guid id, int byMember) => LootRemoved?.Invoke(id, byMember);
    public void RaisePropChanged(string netRef, string what) => PropChanged?.Invoke(netRef, what);
    public void RaiseEnemyHurt(Enemies.Enemy enemy, float amount, Combat.HitFlavor flavor, int byMember) => EnemyHurt?.Invoke(enemy, amount, flavor, byMember);
    public void RaiseProjectileFired(Combat.Projectile p) => ProjectileFired?.Invoke(p);
    public void RaiseTrapPlaced(Dungeon.Props.Trap trap) => TrapPlaced?.Invoke(trap);
    public void RaiseFloorBuilt(int floor, int delta, bool firstVisit) => FloorBuilt?.Invoke(floor, delta, firstVisit);
    public void RaiseEnemySpawned(Enemies.Enemy enemy) => EnemySpawned?.Invoke(enemy);
    public void RaiseHordeTriggered(string id) => HordeTriggered?.Invoke(id);
    public void RaiseHordeSpent(string id) => HordeSpent?.Invoke(id);
    public void RaiseBark(string member, Adventure.Line line) => Bark?.Invoke(member, line);
    public void Log(string text)
    {
        GD.Print($"[Log] {text}");
        Message?.Invoke(text);
    }
}
