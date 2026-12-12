using DungeonCrawler.Adventure.Objectives;
using DungeonCrawler.Characters;
using DungeonCrawler.Core;
using DungeonCrawler.Dungeon;
using DungeonCrawler.Party;
using Godot;

namespace DungeonCrawler.Net;

/// <summary>
/// The GENERATOR pass (<c>GENERATOR=1 scripts/net_test.sh</c>, <c>--net-test-generator</c>): a server forced to the portal generator (standard
/// layout, floor 2), a first client ("Tester") with its bot Sable, and a second client ("Joiner", <c>--net-test-generator-join</c>) the script
/// starts once the first regulator is pulled. Each process prints a <c>generator:</c> line per check and one RESULT line:
/// (1) both clients build floor 2 with the generator, the stairs sealed and the HUD's "regulators K of N"; (2) the first client pulls a
/// regulator through its own E press (the InteractIntent) and the server, its lever and its HUD move; (3) the joiner sees that lever pulled, the
/// HUD line, and exactly the wild portals the server had open at its Ready (the catch-up, its seconds in (0, 20], nothing else held for it);
/// (4) every 2 s the server lists its open portals to each ready client (a chat line from <see cref="GenMarkFrom"/>), and each client's shown
/// mouths must be that list by id, portals opened and run out after the join included; (5) the first client stands in a wild mouth it was
/// shown and the server's tick throws it: its ForcePose lands it within 1.5 m of the throw's landing and it stays there 3 s, the joiner sees
/// its body there within 1 s, and the jump line reaches the jumper only; (6) Sable, held in place by the server, is set down beside the landing;
/// (7) the joiner is never moved by a portal; (8) the rest of the regulators, then blows of the first client's own swings (AttackIntent) until
/// it breaks: "unshielded", every "struck" and "broken" on both clients, every mouth closed, the stairs open, the objective gone from the HUD;
/// (9) the joiner leaves and rejoins after the break and sees it broken, no mouth and the stairs open.
/// (A1) While the joiner is between its Welcome and its Ready (its join queue held), the server opens two wild portals, closes one of them
/// early and throws the first client through the other: none of those moments may reach the joiner (<c>JoinQueueRules</c>), and after its
/// Ready it shows exactly the server's open portals, by id and place. (A2) The first client asks for floor 2 again with portals open
/// (<c>ClientWorld.TestAskFloorAgain</c>): rebuilt, it shows them again from <c>OnFloorReady</c>'s catch-up. Before the main throw, Sable is
/// put beside the landing-to-be, so the throw's record must move it well away first (the trap-aware cell search) and the follower step
/// must bring it back.
/// </summary>
public partial class NetTestFlow
{
    private const string GenJoinerName = "Joiner";
    private const string GenBotName = "Sable";
    /// <summary>The test server's markers to its clients: "catch-up: id@seconds,…" at a client's Ready, "open: id@seconds,…" every 2 s.</summary>
    private const string GenMarkFrom = "test-server";
    /// <summary>A body within this of the throw's landing stands where it was thrown.</summary>
    private const float GenNear = 1.5f;
    private const string GenTesterName = "Tester";

    private static PortalGeneratorController? Generator => ObjectiveController.Instance as PortalGeneratorController is { } g && IsInstanceValid(g) ? g : null;

    private static string GenList(IEnumerable<(int Id, float Seconds)> list)
        => string.Join(",", list.Select(e => FormattableString.Invariant($"{e.Id}@{e.Seconds:0.00}")));

    /// <summary>A catch-up list with each mouth's place: "id@seconds@x;y;z,…".</summary>
    private static string GenListAt(IEnumerable<(int Id, Vector3 At, float Seconds)> list)
        => string.Join(",", list.Select(e => FormattableString.Invariant($"{e.Id}@{e.Seconds:0.00}@{e.At.X:0.000};{e.At.Y:0.000};{e.At.Z:0.000}")));

    private static List<(int Id, float Seconds)> GenParse(string text) => GenParseAt(text).Select(e => (e.Id, e.Seconds)).ToList();

    /// <summary>"id@seconds" or "id@seconds@x;y;z" entries (the place is null where the list carries none).</summary>
    private static List<(int Id, float Seconds, Vector3? At)> GenParseAt(string text)
    {
        static bool Num(string t, out float v) => float.TryParse(t, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out v);
        var list = new List<(int, float, Vector3?)>();
        foreach (var part in text.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var bits = part.Split('@');
            if (bits.Length < 2 || !int.TryParse(bits[0], out var id) || !Num(bits[1], out var s)) continue;
            Vector3? at = null;
            if (bits.Length >= 3 && bits[2].Split(';') is { Length: 3 } xyz && Num(xyz[0], out var x) && Num(xyz[1], out var y) && Num(xyz[2], out var z)) at = new Vector3(x, y, z);
            list.Add((id, s, at));
        }
        return list;
    }

    private static string Cells(IEnumerable<int> ids) => $"[{string.Join(",", ids.OrderBy(i => i))}]";

    // ---- the server's half -------------------------------------------------------------------------------------------

    private bool _genHooked, _genFloorTold, _genBotHeld, _genBrokeSrv, _genBotChecked, _genWatchTold;
    private double _genTopUpAt, _genMarkAt, _genSrvJumpAt = -1;
    private int _genLastPull = -1, _genPullsByIntent, _genAttacks, _genStruckSrv, _genCatchUps;
    private readonly Dictionary<string, int> _genJumpsBy = new();
    private Vector3 _genSrvLanding;
    private int _genSrvJumper = -1;
    private float _genSrvStray;
    private bool _genBotOk;
    /// <summary>Sable's cells from the landing as the throw happened (-1: not recorded): the set-down is proven only from beyond the follower reach.</summary>
    private int _genBotStepsBefore = -1;
    private Vector3 _genBotBefore;
    private Adventurer? _genBotBody;
    private Stance _genBotStance;
    private string _genBotWhy = "not checked";
    /// <summary>(6) The open portal whose mouth the first client stood beside when Sable was put by its destination (-1: none yet).</summary>
    private int _genBotPlacedFor = -1;
    /// <summary>(6) The record at the throw found Sable within the follower reach and moved it well away first (the branch the check needs).</summary>
    private bool _genBotRelocated;
    // (A1) the joiner's join window: what the server did in it
    private bool _genWindowDone, _genWindowThrowPending, _genWindowThrowInWindow, _genWindowMarkSent;
    private int _genWindowPeer = -1, _genWindowOpened = -1, _genWindowClosed = -1, _genWindowJumps;
    private double _genWindowAt;
    private string _genWindowWhy = "Joiner's join window was never seen";
    // (A2) the first client's floor rebuilt with portals open
    private bool _genRebuildWaiting;
    private int _genResentSeen, _genRebuildMarks, _genRebuildOpen = -1;

    private static PlayerSlot? GenTesterSlot(ServerWorld world) => world.Registry.Online.FirstOrDefault(s => s.Name == GenTesterName && s.BotOwner == null);

    /// <summary>The cells no wild portal opens on or lands anyone on: a prop, a closed door, a trap the plan laid (what <see cref="WildPortals"/> refuses).</summary>
    private static Func<Dungeon.Generation.GridPos, bool> GenBlocked(DungeonBuilder builder)
        => WildPortalRules.Blocked(builder.IsCellBlocked, builder.Contents?.ExtraTraps.Select(t => t.Cell) ?? Enumerable.Empty<Dungeon.Generation.GridPos>());

    private string NameOf(ServerWorld world, int member)
        => world.Registry.Online.FirstOrDefault(s => s.MemberIndex == member)?.Name ?? (Main.Instance?.Party is { } p && member >= 0 && member < p.Members.Length ? p.Members[member].Name : $"member {member}");

    private void GeneratorServerTick(ServerWorld world)
    {
        if (!_genHooked) GenServerHooks(world);
        if (Main.Instance is not { InGame: true } main || main.Rebuilding) return;
        var party = main.Party;
        if (_elapsed - _genTopUpAt >= 1)
        {   // the pass checks the wire, not the fight: nobody goes down to the floor's creatures, and a swing always has the stamina
            _genTopUpAt = _elapsed;
            foreach (var a in party.Adventurers)
            {
                if (!IsInstanceValid(a) || a.Parked) continue;
                if (a.Downed) a.Revive();
                a.State.Hp = a.State.Stats[Stat.MaxHp];
                a.State.Stamina = a.State.Stats[Stat.MaxStamina];
            }
        }
        var gen = Generator;
        if (gen != null && main.Builder.CurrentFloor == 2 && !_genFloorTold && gen.Prop != null)
        {
            _genFloorTold = true;
            var stairs = main.Builder.FloorRoot?.GetNodeOrNull<Stairs>("DownStairs");
            GD.Print($"[net-server] generator: floor 2 built: objective {Dungeon.Generation.FloorObjectives.Id(gen.Kind)}, layout {main.Builder.Layout?.Kind}, {gen.Count} regulators at [{string.Join(" ", gen.Layout.Objective!.Regulators)}], the generator at {gen.GeneratorCell}, stairs locked {stairs?.Locked}, HUD \"{gen.HudText}\"");
        }
        // Sable holds its ground until the throw: only the wild portal's follower step can bring it across the floor (a bot far from its
        // owner regroups on its own otherwise)
        if (gen != null && _genFloorTold && !_genBotHeld && world.Registry.All.FirstOrDefault(s => s.IsBot && s.BotActive && s.Name == GenBotName) is { } bot
            && bot.MemberIndex < party.Adventurers.Length && party.Adventurers[bot.MemberIndex] is { Parked: false } botBody)
        {
            _genBotHeld = true;
            _genBotBody = botBody;
            _genBotStance = botBody.Stance;
            botBody.Stance = Stance.Hold;
            GD.Print($"[net-server] generator: {GenBotName} (bot of {bot.BotOwner}) holds its ground at {DungeonBuilder.WorldToCell(botBody.GlobalPosition)} until the throw");
        }
        if (gen?.Wild is { } wilds && _genFloorTold && main.Builder.CurrentFloor == 2)
        {
            if (!_genWindowDone && gen.Running) GenJoinWindow(world, main, wilds);
            if (_genWindowThrowPending && _elapsed - _genWindowAt > 1.0)
            {
                _genWindowThrowPending = false;
                _genWindowWhy = $"{GenTesterName}, set on wild portal #{_genWindowOpened}'s mouth in {GenJoinerName}'s join window, was NOT thrown within 1 s";
                GD.Print($"[net-server] generator: (A1) {_genWindowWhy}");
            }
            if (gen.Running) GenPlaceBotByApproach(world, main, wilds);
            GenWatchRebuild(world, wilds);
        }
        if (gen?.Wild is { } wild && _genFloorTold && _elapsed - _genMarkAt >= 2)
        {
            _genMarkAt = _elapsed;
            var open = new ChatMsg(GenMarkFrom, "open: " + GenList(wild.Open.Select(p => (p.Id, p.Left))));
            foreach (var slot in world.Registry.Online.Where(s => s.BotOwner == null && s.Ready && s.PeerId > 0)) world.SendTo(slot.PeerId, open);
        }
        if (_genSrvJumpAt >= 0 && _genSrvJumper >= 0 && _genSrvJumper < party.Adventurers.Length)
        {
            var since = _elapsed - _genSrvJumpAt;
            var jumper = party.Adventurers[_genSrvJumper];
            if (since <= 3.0) _genSrvStray = Math.Max(_genSrvStray, jumper.GlobalPosition.DistanceTo(_genSrvLanding));
            if (since >= 2.0 && !_genBotChecked) GenCheckBot(main, jumper);
            if (since > 3.0 && !_genWatchTold)
            {
                _genWatchTold = true;
                GD.Print(FormattableString.Invariant($"[net-server] generator: watch: {jumper.State.Name}'s body stayed at most {_genSrvStray:0.00} m from its landing for 3 s after the throw ({(_genSrvStray <= GenNear ? "ok" : "FAIL")}); {world.ShovedPosesDropped} stale pose(s) dropped by the shove guard"));
            }
        }
        if (world.Trace.Contains("empty") || _elapsed > 290)
        {
            var jumps = string.Join(", ", _genJumpsBy.Select(kv => $"{kv.Key} {kv.Value}"));
            var tester = _genJumpsBy.GetValueOrDefault("Tester");
            var joiner = _genJumpsBy.GetValueOrDefault(GenJoinerName);
            var want = new[] { "join:Tester", "ready:Tester", "bot:Sable", "floor:2", $"join:{GenJoinerName}", $"ready:{GenJoinerName}", $"left:{GenJoinerName}", $"rejoin:{GenJoinerName}" };
            var missing = want.Where(w => !world.Trace.Contains(w)).ToList();
            var regs = gen?.Count ?? 0;
            var ok = world.Trace.Contains("empty") && missing.Count == 0 && gen != null && _genBrokeSrv && gen.Completed && gen.BlowsLanded == PortalGeneratorRules.Blows
                && _genPullsByIntent == regs && regs >= 2 && _genStruckSrv >= PortalGeneratorRules.Blows && _genAttacks >= PortalGeneratorRules.Blows
                && tester == 2 && _genWindowJumps == 1 && _genWindowThrowInWindow && joiner == 0 && _genSrvStray <= GenNear && _genWatchTold && _genBotOk && _genBotRelocated && _genCatchUps >= 2
                && _genRebuildMarks >= 1 && _genRebuildOpen >= 1;
            Finish("[net-server]", ok, $"generator: {_genPullsByIntent} of {regs} regulator(s) pulled through InteractIntents; {_genAttacks} AttackIntent(s), {_genStruckSrv} \"struck\", {gen?.BlowsLanded} blow(s) counted, broken {Yes(_genBrokeSrv)}; jumps by member [{jumps}] (Tester 2, one of them in {GenJoinerName}'s join window, and {GenJoinerName} 0 wanted); (A1) {_genWindowWhy}; the jumper stayed within {_genSrvStray:0.00} m of its landing; {GenBotName}: {_genBotWhy}{(_genBotRelocated ? " (moved away from the landing first)" : " (NOT moved away first: the relocation never ran)")}; catch-ups sent {_genCatchUps}; (A2) rebuild markers {_genRebuildMarks}, {_genRebuildOpen} open at the first; trace=[{string.Join(", ", world.Trace)}]" + (missing.Count > 0 ? $" missing=[{string.Join(", ", missing)}]" : "") + (world.Trace.Contains("empty") ? "" : " (timed out)"));
        }
    }

    private void GenServerHooks(ServerWorld world)
    {
        _genHooked = true;
        var bus = EventBus.Instance;
        bus.WildPortalOpened += (id, at, seconds) => { if (seconds <= 0f) GD.Print($"[net-server] generator: wild portal #{id} closed early (told to every client)"); };
        bus.WildJump += (member, from, to) =>
        {
            var name = NameOf(world, member);
            _genJumpsBy[name] = _genJumpsBy.GetValueOrDefault(name) + 1;
            if (_genWindowThrowPending)
            {   // (A1) the throw the server arranged in the joiner's join window: not the watched throw of (5) and (6)
                _genWindowThrowPending = false;
                _genWindowJumps++;
                _genWindowThrowInWindow = world.Handshake.WelcomedPeers.Contains(_genWindowPeer);
                _genWindowWhy = $"wild portal #{_genWindowOpened} opened, #{_genWindowClosed} opened and closed early, and {name} thrown {from.DistanceTo(to):0.0} m by the server's tick, while {GenJoinerName} was welcomed and not ready: {Yes(_genWindowThrowInWindow)}";
                GD.Print($"[net-server] generator: (A1) {_genWindowWhy}");
                return;
            }
            _genSrvJumper = member;
            _genSrvJumpAt = _elapsed;
            _genSrvLanding = to;
            _genSrvStray = 0f;
            GD.Print(FormattableString.Invariant($"[net-server] generator: {name} (member {member}) thrown from ({from.X:0.00}, {from.Y:0.00}, {from.Z:0.00}) to ({to.X:0.00}, {to.Y:0.00}, {to.Z:0.00}) by the server's tick, {from.DistanceTo(to):0.0} m"));
            GenRecordBotBefore(to);
        };
        bus.ObjectiveEvent += (_, trigger, arg) =>
        {
            if (trigger == ObjectiveTrigger.RegulatorPulled && int.TryParse(arg, out var i)) _genLastPull = i;
            if (trigger == ObjectiveTrigger.GeneratorBroken) { _genBrokeSrv = true; GD.Print($"[net-server] generator: GeneratorBroken raised; blows {Generator?.BlowsLanded}"); }
        };
        bus.PropChanged += (netRef, what) =>
        {
            if (netRef != NetRefs.Generator) return;
            if (what == "struck") _genStruckSrv++;
            GD.Print($"[net-server] generator: told \"{what}\" ({NetRefs.Generator}); blows counted {Generator?.BlowsLanded}, holding {Generator?.Holding}");
        };
        world.IntentReceived += (peer, m) =>
        {
            var who = world.Registry.ByPeer(peer)?.Name ?? $"peer {peer}";
            if (m is AttackIntent && Generator is { Running: true, Holding: 0 }) _genAttacks++;
            if (m is not InteractIntent ii || Generator is not { } gen || !NetRefs.TryParse(ii.Ref, out var kind, out var id) || kind != NetRefs.LeverKind || !int.TryParse(id, out var vault)) return;
            var index = vault - Adventure.FloorContents.ExtraIndexBase;
            if (index < 0 || index >= gen.Count) return;
            var pulledNow = _genLastPull == index && (gen.Pulled & (1 << index)) != 0;
            if (pulledNow) _genPullsByIntent++;
            GD.Print($"[net-server] generator: regulator {index} {(pulledNow ? "pulled" : "NOT pulled")} through {who}'s InteractIntent ({ii.Ref}): mask {gen.Pulled}, {gen.Count - gen.Holding} of {gen.Count} pulled, HUD \"{gen.HudText}\"");
            _genLastPull = -1;
        };
        world.PlayerReady += slot =>
        {
            // after OnPlayerReady's own wild-portal catch-up, in the same call: the joiner reads this right after the last of them
            if (!slot.Ready || Generator?.Wild is not { } wild) return;
            if (slot.Name == GenJoinerName && !_genWindowMarkSent)
            {   // (A1) what the server did while this joiner's queue was held, ahead of the catch-up marker the joiner checks it with
                _genWindowMarkSent = true;
                var said = _genWindowJumps > 0 ? $"opened {_genWindowOpened}, closed {_genWindowClosed}, thrown {_genWindowJumps}, in the window {(_genWindowThrowInWindow ? "yes" : "no")}" : $"none: {_genWindowWhy}";
                world.SendTo(slot.PeerId, new ChatMsg(GenMarkFrom, "window: " + said));
            }
            var list = wild.CatchUp();
            world.SendTo(slot.PeerId, new ChatMsg(GenMarkFrom, "catch-up: " + GenListAt(list)));
            _genCatchUps++;
            GD.Print($"[net-server] generator: catch-up sent to {slot.Name} at its Ready: {list.Count} open [{GenListAt(list)}]");
        };
    }

    /// <summary>
    /// At the throw (the follower step comes <see cref="WildPortalRules.FollowerDelay"/> later): where Sable stands from the landing. Already
    /// within the follower reach it would be left where it is ("those already near stay") and the check would prove nothing, so it is put
    /// on a safe cell well away first (logged), and that distance is the one recorded.
    /// </summary>
    private void GenRecordBotBefore(Vector3 to)
    {
        if (_done || _genBotBody is not { } bot || !IsInstanceValid(bot) || _genBotStepsBefore >= 0 || Main.Instance is not { Builder.Layout: { } layout } main) return;
        var landing = DungeonBuilder.WorldToCell(to);
        var steps = DungeonBuilder.WorldToCell(bot.GlobalPosition).ManhattanDistance(landing);
        if (steps <= WildPortalRules.FollowerReach + 1)
        {
            // the cells the wild portals themselves would take: reach as they reckon it, safe with the plan's traps refused too
            var builder = main.Builder;
            var blocked = GenBlocked(builder);
            var reach = layout.Reachable(layout.UpStairs, builder.IsCellBlocked, builder.IsSecretOpen);
            var far = reach.Where(c => c.ManhattanDistance(landing) >= 3 * WildPortalRules.FollowerReach && WildPortalRules.Safe(layout, c, blocked, reach))
                .OrderBy(c => c.ManhattanDistance(landing)).Cast<Dungeon.Generation.GridPos?>().FirstOrDefault();
            if (far is not { } cell)
            {
                _genBotWhy = $"stood {steps} cell(s) from the landing {landing} at the throw and NO safe cell {3 * WildPortalRules.FollowerReach} or more cells from it was free to put it on, so the set-down could not be proven";
                Finish("[net-server]", false, $"generator: (6) {GenBotName} {_genBotWhy}");
                return;
            }
            bot.Teleport(builder.Surface(cell) + Vector3.Up * 0.3f, to);
            _genBotRelocated = true;
            GD.Print($"[net-server] generator: {GenBotName} stood {steps} cell(s) from the landing at the throw, where the follower step leaves it; put at {cell}, {cell.ManhattanDistance(landing)} cells off, before that step");
            steps = cell.ManhattanDistance(landing);
        }
        _genBotStepsBefore = steps;
        _genBotBefore = bot.GlobalPosition;
        GD.Print($"[net-server] generator: {GenBotName} {steps} cell(s) from the landing {landing} as the throw lands");
    }

    /// <summary>2 s after the throw: the jumper's bot, held in place until now and beyond the follower reach at the throw, stands beside the landing (the follower step set it down); it may move again.</summary>
    private void GenCheckBot(Main main, Adventurer jumper)
    {
        _genBotChecked = true;
        if (_genBotBody is not { } bot || !IsInstanceValid(bot)) { _genBotWhy = "NO bot held before the throw"; GD.Print($"[net-server] generator: {_genBotWhy}"); return; }
        var landing = DungeonBuilder.WorldToCell(_genSrvLanding);
        var at = DungeonBuilder.WorldToCell(bot.GlobalPosition);
        var steps = at.ManhattanDistance(landing);
        var carried = bot.GlobalPosition.DistanceTo(_genBotBefore);
        _genBotOk = bot.Leader == jumper && !bot.Parked && steps <= WildPortalRules.FollowerReach + 1 && _genBotStepsBefore > WildPortalRules.FollowerReach + 1;
        _genBotWhy = FormattableString.Invariant($"{(_genBotOk ? "set down beside the landing" : "NOT set down beside the landing")}: {_genBotStepsBefore} cell(s) from it at the throw, {steps} now at {at} ({carried:0.0} m carried), its leader {bot.Leader?.State.Name ?? "none"}");
        GD.Print($"[net-server] generator: {GenBotName} 2 s after the throw: {_genBotWhy} ({(_genBotOk ? "ok" : "FAIL")})");
        bot.Stance = _genBotStance;
    }

    /// <summary>
    /// (A1) The joiner is welcomed and building floor 2 (its join queue holds what is broadcast): open two wild portals beside the first
    /// client, close one of them early, and set the first client on the other's mouth, so the server's tick (later this same physics frame:
    /// this flow is an autoload's child and ticks first) throws it. Each moment is broadcast while the joiner is in the window.
    /// </summary>
    private void GenJoinWindow(ServerWorld world, Main main, WildPortals wild)
    {
        var peer = world.Handshake.WelcomedPeers.Where(p => world.Registry.ByPeer(p)?.Name == GenJoinerName).DefaultIfEmpty(-1).First();
        if (peer < 0) return;
        _genWindowDone = true;
        _genWindowPeer = peer;
        var party = main.Party;
        if (GenTesterSlot(world) is not { } slot || slot.MemberIndex >= party.Adventurers.Length || party.Adventurers[slot.MemberIndex] is not { Parked: false } tester)
        { _genWindowWhy = $"NO {GenTesterName} body to throw in {GenJoinerName}'s join window"; GD.Print($"[net-server] generator: (A1) {_genWindowWhy}"); return; }
        int OpenOne()
        {
            var before = wild.Open.Select(p => p.Id).ToHashSet();
            wild.Hurry();
            return wild.Open.Select(p => p.Id).Where(id => !before.Contains(id)).DefaultIfEmpty(-1).First();
        }
        var kept = OpenOne();
        var closed = OpenOne();
        if (kept < 0 || closed < 0 || !wild.CloseNow(closed) || wild.Open.FirstOrDefault(p => p.Id == kept) is not { } portal)
        { _genWindowWhy = $"in {GenJoinerName}'s join window NO two wild portals would open beside {GenTesterName} (opened #{kept} and #{closed})"; GD.Print($"[net-server] generator: (A1) {_genWindowWhy}"); return; }
        var at = main.Builder.Surface(portal.Mouth) + Vector3.Up * 0.3f;
        tester.Shove(at); // a remote player: the established pair (its ForcePose, the pose guard), then the reset
        tester.Teleport(at);
        _genWindowOpened = kept;
        _genWindowClosed = closed;
        _genWindowThrowPending = true;
        _genWindowAt = _elapsed;
        GD.Print($"[net-server] generator: (A1) in {GenJoinerName}'s join window (peer {peer} welcomed, not ready: {Yes(world.Handshake.WelcomedPeers.Contains(peer))}): wild portal #{kept} opened at {portal.Mouth} (to {portal.Dest}), #{closed} opened and closed early; {GenTesterName} set on #{kept}'s mouth for the server's tick to throw");
    }

    /// <summary>
    /// (6) Before the watched throw: the first client stands a cell from the mouth it chose (its step 105) for a second; Sable is put on a
    /// free safe cell beside that portal's destination, inside the follower reach, so the record at the throw must move it well away
    /// (<see cref="GenRecordBotBefore"/>) and the follower step must bring it back. Done again if the client moves beside another mouth.
    /// </summary>
    private void GenPlaceBotByApproach(ServerWorld world, Main main, WildPortals wild)
    {
        if (_genSrvJumper >= 0 || _genBotBody is not { } bot || !IsInstanceValid(bot) || !world.Trace.Contains($"ready:{GenJoinerName}") || main.Builder.Layout is not { } layout) return;
        var party = main.Party;
        if (GenTesterSlot(world) is not { } slot || slot.MemberIndex >= party.Adventurers.Length) return;
        var cell = DungeonBuilder.WorldToCell(party.Adventurers[slot.MemberIndex].GlobalPosition);
        if (wild.Open.FirstOrDefault(p => p.Mouth.ManhattanDistance(cell) == 1) is not { } portal || portal.Id == _genBotPlacedFor) return;
        var builder = main.Builder;
        var reach = layout.Reachable(layout.UpStairs, builder.IsCellBlocked, builder.IsSecretOpen);
        var spots = WildPortalRules.FollowerCells(layout, portal.Dest, 12, GenBlocked(builder), reach).Where(c => c != portal.Dest && c != cell).ToList();
        _genBotPlacedFor = portal.Id;
        if (spots.Count == 0) { GD.Print($"[net-server] generator: (6) {GenTesterName} stands beside wild portal #{portal.Id}'s mouth, but no free safe cell beside its destination {portal.Dest} for {GenBotName}"); return; }
        bot.Teleport(builder.Surface(spots[0]) + Vector3.Up * 0.3f, builder.Surface(portal.Dest));
        GD.Print($"[net-server] generator: (6) {GenTesterName} stands beside wild portal #{portal.Id}'s mouth: {GenBotName} put at {spots[0]}, {spots[0].ManhattanDistance(portal.Dest)} cell(s) from its destination {portal.Dest}, inside the follower reach, so the throw must move it away first");
    }

    /// <summary>
    /// (A2) The first client asked for floor 2 again (the server resent it and holds its poses until its Ready): once it is ready again
    /// (<c>OnFloorReady</c> has sent it the open wild portals), tell it the server's open set with places, so it can check what it shows.
    /// </summary>
    private void GenWatchRebuild(ServerWorld world, WildPortals wild)
    {
        if (GenTesterSlot(world) is not { } slot) return;
        var resent = world.Trace.Count(t => t == "floor-resent");
        if (!slot.Ready && resent > _genResentSeen)
        {
            _genResentSeen = resent;
            _genRebuildWaiting = true;
            GD.Print($"[net-server] generator: (A2) {GenTesterName} asked for floor 2 again and is rebuilding it; {wild.OpenNow} wild portal(s) open [{GenListAt(wild.CatchUp())}]");
            return;
        }
        if (!_genRebuildWaiting || !slot.Ready) return;
        _genRebuildWaiting = false;
        var list = wild.CatchUp();
        if (_genRebuildMarks++ == 0) _genRebuildOpen = list.Count;
        world.SendTo(slot.PeerId, new ChatMsg(GenMarkFrom, "rebuilt: " + GenListAt(list)));
        GD.Print($"[net-server] generator: (A2) {GenTesterName} rebuilt floor 2 and is ready again (OnFloorReady sent it the open wild portals): {list.Count} open now [{GenListAt(list)}]");
    }

    // ---- what each client hears ----------------------------------------------------------------------------------------

    private ClientWorld? _genWired;
    private bool _genLogHooked;
    /// <summary>Every wild portal shown here: when it came (our clock) and the seconds it was given.</summary>
    private readonly Dictionary<int, (double At, float Seconds, Vector3 Mouth)> _genSeen = new();
    /// <summary>The joiner: the wild-portal messages that came before the catch-up marker, in order.</summary>
    private readonly List<(int Id, float Seconds)> _genBeforeMark = new();
    private List<(int Id, float Seconds)>? _genCatchUp;
    private double _genCatchUpAt = -1;
    private int _genForcePosesAtStairs;
    private int _genStruck, _genUnshielded, _genBrokenEvt, _genJumpLines, _genOwnForcePoses, _genOwnJumps;
    private int _genOpenChecks, _genOpenMismatches;
    private string _genFirstMismatch = "";
    /// <summary>Ids opened after the joiner was in, matched to the server's list; and those of them that later ran out on both ends.</summary>
    private readonly HashSet<int> _genLiveMatched = new(), _genLiveClosed = new();
    private readonly HashSet<int> _genShownBefore = new();
    private double _genLiveFrom = double.MaxValue;
    private WildJumpEvt? _genJump;
    private double _genJumpAt = -1;
    // (A1) the joiner: what the server did in our join window, the catch-up's places, and what reached us before the marker
    private string? _genWindowMark;
    private readonly Dictionary<int, Vector3> _genCatchUpMouths = new();
    private int _genJumpsBeforeMark;
    private readonly HashSet<int> _genIdsHeard = new();
    private string _genWindowLine = "";
    // (A2) the first client: floor 2 rebuilt here from the server's resend with wild portals open
    private bool _genRebuildAsked, _genRebuildFc;
    private double _genRebuildAskAt;
    private WildPortals? _genRebuildWild;
    private HashSet<int> _genRebuildFrom = new();
    /// <summary>The wild-portal opens that came after the resent FloorChange (the rebuilt floor's), before the server's "rebuilt" marker.</summary>
    private readonly List<(int Id, float Seconds, Vector3 At)> _genAfterRebuild = new();
    private string _genRebuildLine = "", _genRebuildProblem = "";

    /// <summary>
    /// The GENERATOR pass's message hook, from the first tick a client exists (<c>ClientTick</c>, before its Ready): the joiner's catch-up
    /// comes right behind its Ready, so the hook must be in place before the handshake ends, not a frame or two after.
    /// </summary>
    private void GenWire(ClientWorld client)
    {
        if (_genWired == client) return;
        _genWired = client;
        client.MessageReceived += m => OnGenWire(client, m);
        if (!_genLogHooked)
        {
            _genLogHooked = true;
            EventBus.Instance.Message += line => { if (line == WildPortals.JumpLog) { _genJumpLines++; GD.Print($"[net] generator: \"{line}\" in our log"); } };
        }
    }

    /// <summary>A message as it arrives, before it is applied (<see cref="ClientWorld.MessageReceived"/>): everything before it has been applied.</summary>
    private void OnGenWire(ClientWorld client, NetMessage m)
    {
        var now = Time.GetTicksMsec() / 1000.0;
        switch (m)
        {
            case WildPortalOpenedEvt wp:
                if (wp.Seconds > 0f) _genSeen[wp.Id] = (now, wp.Seconds, new Vector3(wp.X, wp.Y, wp.Z));
                else _genSeen.Remove(wp.Id);
                _genIdsHeard.Add(wp.Id);
                if (NetSession.Instance.TestGeneratorJoin && _genCatchUp == null) _genBeforeMark.Add((wp.Id, wp.Seconds));
                if (_genRebuildFc && _genRebuildLine == "" && _genRebuildProblem == "" && wp.Seconds > 0f) _genAfterRebuild.Add((wp.Id, wp.Seconds, new Vector3(wp.X, wp.Y, wp.Z)));
                break;
            case FloorChange fc when fc.Resync && _genRebuildAsked && !_genRebuildFc:
                _genRebuildFc = true; // what follows is applied to the floor this change rebuilds
                _genAfterRebuild.Clear();
                GD.Print($"[net] generator: (A2) the server resent floor {fc.Floor} (build {fc.Epoch}); rebuilding it here");
                break;
            case WildJumpEvt wj:
                if (wj.Member == client.MemberIndex) _genOwnJumps++;
                if (NetSession.Instance.TestGeneratorJoin && _genCatchUp == null) _genJumpsBeforeMark++;
                // the jumper: our own throw on the first client; the first client's ("Tester", from our roster) on the joiner
                if (NetSession.Instance.TestGeneratorJoin ? client.Roster.Values.FirstOrDefault(p => p.Name == "Tester") is { } tester && wj.Member == tester.MemberIndex : wj.Member == client.MemberIndex) { _genJump = wj; _genJumpAt = now; }
                GD.Print(FormattableString.Invariant($"[net] generator: WildJumpEvt for member {wj.Member} to ({wj.ToX:0.00}, {wj.ToY:0.00}, {wj.ToZ:0.00})"));
                break;
            case ForcePose fp when fp.Member == client.MemberIndex:
                _genOwnForcePoses++;
                break;
            case PropEvt pe when pe.Ref == NetRefs.Generator:
                if (pe.What == "struck") _genStruck++;
                else if (pe.What == "unshielded") _genUnshielded++;
                else if (pe.What == "broken") _genBrokenEvt++;
                GD.Print($"[net] generator: \"{pe.What}\" reached us ({NetRefs.Generator}; {_genStruck} struck so far)");
                break;
            case ChatMsg chat when chat.From == GenMarkFrom && chat.Text.StartsWith("window: ", StringComparison.Ordinal):
                _genWindowMark = chat.Text["window: ".Length..];
                break;
            case ChatMsg chat when chat.From == GenMarkFrom && chat.Text.StartsWith("catch-up: ", StringComparison.Ordinal):
            {
                var list = GenParseAt(chat.Text["catch-up: ".Length..]);
                _genCatchUpMouths.Clear();
                foreach (var e in list) if (e.At is { } at) _genCatchUpMouths[e.Id] = at;
                _genCatchUp = list.Select(e => (e.Id, e.Seconds)).ToList();
                _genCatchUpAt = now;
                break;
            }
            case ChatMsg chat when chat.From == GenMarkFrom && chat.Text.StartsWith("rebuilt: ", StringComparison.Ordinal) && _genRebuildAsked && _genRebuildLine == "" && _genRebuildProblem == "":
                GenCheckRebuild(client, GenParseAt(chat.Text["rebuilt: ".Length..]), now);
                break;
            case ChatMsg chat when chat.From == GenMarkFrom && chat.Text.StartsWith("open: ", StringComparison.Ordinal):
                GenCompareOpen(GenParse(chat.Text["open: ".Length..]), now);
                break;
        }
    }

    /// <summary>
    /// The server's open portals against ours (every message before the list has been applied): each it lists with more than 0.6 s left must
    /// show here, and each shown here must be listed unless its own clock has less than 0.6 s to run (the two clocks close it a frame apart).
    /// </summary>
    private void GenCompareOpen(List<(int Id, float Seconds)> server, double now)
    {
        if (Main.Instance is not { InGame: true, Rebuilding: false } main || main.Builder.CurrentFloor != 2 || Generator?.Wild is not { } wild) return;
        var shown = wild.ShownIds.ToHashSet();
        var listed = server.Select(e => e.Id).ToHashSet();
        float Left(int id) => _genSeen.TryGetValue(id, out var s) ? (float)(s.Seconds - (now - s.At)) : 0f;
        var missing = server.Where(e => e.Seconds > 0.6f && !shown.Contains(e.Id)).Select(e => e.Id).ToList();
        var phantom = shown.Where(id => !listed.Contains(id) && Left(id) > 0.6f).ToList();
        _genOpenChecks++;
        if (missing.Count > 0 || phantom.Count > 0)
        {
            _genOpenMismatches++;
            var line = FormattableString.Invariant($"server open [{GenList(server)}], shown here {Cells(shown)}: missing {Cells(missing)}, phantom {Cells(phantom)}");
            if (_genFirstMismatch == "") _genFirstMismatch = line;
            GD.Print($"[net] generator: open check MISMATCH: {line}");
        }
        foreach (var e in server.Where(e => shown.Contains(e.Id) && _genSeen.TryGetValue(e.Id, out var s) && s.At >= _genLiveFrom)) _genLiveMatched.Add(e.Id);
        foreach (var id in _genShownBefore.Where(id => _genLiveMatched.Contains(id) && !shown.Contains(id) && !listed.Contains(id))) _genLiveClosed.Add(id); // ran out on both ends
        _genShownBefore.Clear();
        _genShownBefore.UnionWith(shown);
    }

    /// <summary>
    /// Where each listed mouth shows here against the server's place for it (the message's, and the ring's own, 1.1 m over it); the ids
    /// whose place is off, or that carry none.
    /// </summary>
    private List<int> GenMisplaced(WildPortals wild, IEnumerable<(int Id, Vector3 At)> server)
    {
        var off = new List<int>();
        foreach (var (id, at) in server)
        {
            if (!wild.ShownIds.Contains(id)) continue;
            var heard = _genSeen.TryGetValue(id, out var s) ? s.Mouth : (Vector3?)null;
            var ring = wild.ShownAt(id);
            if (heard is not { } h || h.DistanceTo(at) > 0.01f || ring is not { } r || new Vector2(r.X - at.X, r.Z - at.Z).Length() > 0.01f || Math.Abs(r.Y - 1.1f - at.Y) > 0.01f) off.Add(id);
        }
        return off;
    }

    /// <summary>
    /// (A2) The server's "rebuilt" marker, every message before it applied: our floor 2 was rebuilt from its resend (a new set of wild
    /// portals), and the portals open across it show again, sent by <c>OnFloorReady</c> after our Ready (each as a catch-up, its seconds
    /// left under the 20 s a fresh one opens with), by id and place; no other shows.
    /// </summary>
    private void GenCheckRebuild(ClientWorld client, List<(int Id, float Seconds, Vector3? At)> server, double now)
    {
        if (Main.Instance is not { InGame: true, Rebuilding: false } main || main.Builder.CurrentFloor != 2 || Generator?.Wild is not { } wild) { _genRebuildProblem = "no floor 2 with its generator here at the server's rebuilt marker"; return; }
        if (!client.Trace.Contains("floor-resync") || !_genRebuildFc) { _genRebuildProblem = $"the server says we are ready again but the floor was never rebuilt here from its resend (resent change seen {Yes(_genRebuildFc)})"; return; }
        if (ReferenceEquals(wild, _genRebuildWild)) { _genRebuildProblem = "the wild portals here are still the ones from before the rebuild"; return; }
        var shown = wild.ShownIds.ToHashSet();
        var listed = server.Select(e => e.Id).ToHashSet();
        float Left(int id) => _genSeen.TryGetValue(id, out var s) ? (float)(s.Seconds - (now - s.At)) : 0f;
        var missing = server.Where(e => e.Seconds > 0.6f && !shown.Contains(e.Id)).Select(e => e.Id).ToList();
        var phantom = shown.Where(id => !listed.Contains(id) && Left(id) > 0.6f).ToList();
        var across = _genRebuildFrom.Where(listed.Contains).ToList(); // open before our ask, still open now: only the catch-up can show them again
        var caught = across.Where(id => _genAfterRebuild.Any(e => e.Id == id && e.Seconds < WildPortalRules.Life - 0.05f)).ToList();
        var misplaced = GenMisplaced(wild, server.Where(e => e.At != null).Select(e => (e.Id, e.At!.Value)));
        var line = FormattableString.Invariant($"server open [{string.Join(",", server.Select(e => $"{e.Id}@{e.Seconds:0.00}"))}]; open here before our ask {Cells(_genRebuildFrom)}; after the rebuild we heard [{string.Join(",", _genAfterRebuild.Select(e => $"{e.Id}@{e.Seconds:0.00}"))}]; shown {Cells(shown)}");
        GD.Print($"[net] generator: (A2) ready again after the rebuild: {line}");
        if (server.Count == 0) _genRebuildProblem = $"no wild portal was open on the server when we were ready again: {line}";
        else if (missing.Count > 0 || phantom.Count > 0) _genRebuildProblem = $"after the rebuild the portals shown are not the server's (missing {Cells(missing)}, phantom {Cells(phantom)}): {line}";
        else if (across.Count == 0 || caught.Count != across.Count) _genRebuildProblem = $"the portals open across the rebuild {Cells(across)} were not all sent again as a catch-up (sent {Cells(caught)}): {line}";
        else if (misplaced.Count > 0) _genRebuildProblem = $"portals {Cells(misplaced)} show away from the server's place for them: {line}";
        else _genRebuildLine = $"{across.Count} open across the rebuild {Cells(across)} came back from OnFloorReady's catch-up with their seconds left; shown {Cells(shown)} = the server's open set, every mouth at its place";
        if (_genRebuildLine != "") GD.Print($"[net] generator: (A2) {_genRebuildLine}");
    }

    private string GenOpenSummary() => $"{_genOpenChecks} open check(s), {_genOpenMismatches} mismatch(es){(_genFirstMismatch != "" ? $" (first: {_genFirstMismatch})" : "")}; opened after the join and matched {Cells(_genLiveMatched)}, of them run out on both ends {Cells(_genLiveClosed)}";

    // ---- the clients' halves ---------------------------------------------------------------------------------------------

    private double _genAt;
    private int _genLever = -1;
    private double _genLeverAimAt;
    private int _genAim;
    private bool _genOfferSeen;
    private string _genFail = "";
    private string _genFloorLine = "", _genPullLine = "", _genJumpLine = "", _genBreakLine = "";
    private int _genSwings;
    private double _genSwingAt;
    private Vector3 _genMouth;
    private int _genMouthId = -1;
    private float _genStayMax, _genSeenAfter = -1f;
    private bool _genHereFired, _genArrived;
    private double _genJoinerInAt = -1;
    private int _genJoinerLeaves;
    private bool _genJoinerWasOnline;
    private double _genRejoinedAt = -1;
    /// <summary>Our throws and jump lines before the one we step into ourselves (the server's in the joiner's window comes first).</summary>
    private int _genJumpsBase, _genLinesBase, _genJumpsBeforeJoiner = -1;
    private double _genApproachAt = -1;

    private void GenNext(int step) { _step = step; _clock = 0; _genAt = 0; }

    /// <summary>Seconds before --quit-after a client half gives up (the step budgets add up to more than the process is given).</summary>
    private const double GenDeadlineMargin = 8;

    /// <summary>
    /// The client halves' overall deadline: a run still going this close to --quit-after prints RESULT FAIL with the step it was in, so no
    /// exit path is silent. True when it fired.
    /// </summary>
    private bool GenPastDeadline(NetSession net)
    {
        if (DebugTools.Instance is not { QuitAfter: > 0 } debug || debug.Elapsed < debug.QuitAfter - GenDeadlineMargin) return false;
        GenFail(net, FormattableString.Invariant($"overall deadline: {debug.Elapsed:0} s of --quit-after={debug.QuitAfter:0}, still at step {_step} ({(net.TestGeneratorJoin ? "the joiner" : "the first client")}, {_genAt:0.0} s into it)"));
        return true;
    }

    private bool GenFail(NetSession net, string why)
    {
        Finish("[net]", false, $"generator: {why}");
        net.Disconnect("test finished");
        return true;
    }

    private static string Hud(Main main) => main.Hud?.ObjectiveText ?? "";
    private static Stairs? DownStairs(Main main) => main.Builder.FloorRoot?.GetNodeOrNull<Stairs>("DownStairs");

    /// <summary>The floor-2 state every client checks on arriving: the generator objective, its regulators, the sealed stairs; null when it holds.</summary>
    private static string? GenFloorProblem(Main main, PortalGeneratorController? gen)
    {
        if (gen == null || gen.Prop == null) return "no portal generator here";
        if (!main.LayoutHashMatched) return "the layout hash does not match the server's";
        if (gen.Kind != Dungeon.Generation.FloorObjectiveKind.PortalGenerator || main.Builder.Layout?.Kind != Dungeon.Generation.LayoutKind.Standard) return $"objective {gen.Kind}, layout {main.Builder.Layout?.Kind}";
        if (gen.Count < 2 || gen.Regulators.Count != gen.Count) return $"{gen.Regulators.Count} levers for {gen.Count} regulators";
        return null;
    }

    /// <summary>Stand beside regulator <paramref name="index"/> and press E on it the player's way (what this body looks at; a client sends the InteractIntent). True once pressed.</summary>
    private bool GenPressLever(NetSession net, Main main, PortalGeneratorController gen, int index, double delta)
    {
        var me = main.Party.Local!;
        var lever = gen.Regulators[index];
        if (_genLever != index)
        {
            _genLever = index;
            _genAim = 0;
            _genOfferSeen = false;
            var layout = main.Builder.Layout!;
            var cell = DungeonBuilder.WorldToCell(lever.GlobalPosition);
            var toward = main.Builder.Surface(DungeonBuilder.WalkableNeighbor(layout, cell)) - main.Builder.Surface(cell);
            toward.Y = 0;
            var stand = lever.GlobalPosition + (toward.LengthSquared() > 0.01f ? toward.Normalized() : Vector3.Back) * 1.4f; // inside the lever's own cell: no wild mouth is within reach of it
            me.Teleport(stand + Vector3.Up * 0.3f, lever.GlobalPosition);
            _genLeverAimAt = _clock;
            return false;
        }
        if (_clock - _genLeverAimAt < 0.3) return false;
        if (!ReferenceEquals(me.LookingAt, lever))
        {
            // the look ray finds the lever's handle at some height: try a few
            var heights = new[] { 0.7f, 0.5f, 0.9f, 0.3f, 1.1f };
            me.AimAt(lever.GlobalPosition + Vector3.Up * heights[_genAim % heights.Length]);
            _genAim++;
            _genLeverAimAt = _clock;
            if (_genAim > 15) GenFail(net, $"regulator {index}'s lever never came under our look (prompt \"{lever.Prompt}\", {me.GlobalPosition.DistanceTo(lever.GlobalPosition):0.00} m away)");
            return false;
        }
        GD.Print($"[net] generator: regulator {index}'s lever offers \"{lever.Prompt}\" to our look, {me.GlobalPosition.DistanceTo(lever.GlobalPosition):0.00} m away; pressing E (the InteractIntent {NetRefResolver.RefOf(lever)})");
        me.TryInteract();
        return true;
    }

    /// <summary>The first client ("Tester"): steps 100-111.</summary>
    private void GeneratorClientTick(NetSession net, ClientWorld client, Main main, double delta)
    {
        GenWire(client);
        _genAt += delta;
        if (GenPastDeadline(net)) return;
        if (net.TestGeneratorJoin) { GeneratorJoinerTick(net, client, main); return; }
        var me = main.Party.Local;
        if (me == null) return;
        var gen = Generator;
        // the joiner coming and going, as our roster shows it
        var joinerEntry = client.Roster.Values.FirstOrDefault(p => p.Name == GenJoinerName);
        var joinerOnline = joinerEntry is { Online: true };
        if (joinerOnline && _genJoinerInAt < 0)
        {
            _genJoinerInAt = _elapsed;
            _genLiveFrom = Time.GetTicksMsec() / 1000.0;
            _genJumpsBeforeJoiner = _genOwnJumps; // (A1) the server threw us while the joiner was welcomed and not yet in
            GD.Print($"[net] generator: {GenJoinerName} is in (member {joinerEntry!.MemberIndex}); we were thrown {_genOwnJumps} time(s) before (the server's throw in its join window)");
        }
        if (_genJoinerWasOnline && !joinerOnline) _genJoinerLeaves++;
        _genJoinerWasOnline = joinerOnline;
        switch (_step)
        {
            case 100: // our bot first: Sable follows us down the stairs
            {
                if (_genAt < 0.5) return;
                if (!_botAsked) { _botAsked = true; net.Send(new AddBotIntent(GenBotName)); return; }
                var entry = client.Roster.Values.FirstOrDefault(p => p.Name == GenBotName);
                if (entry is { Online: true } && entry.BotOwner == net.JoinName) { GD.Print($"[net] generator: bot {GenBotName} joined as member {entry.MemberIndex}, ours"); GenNext(101); }
                else if (_genAt > 10) GenFail(net, $"the bot {GenBotName} never joined");
                return;
            }
            case 101: // the stairs down from floor 1, the player's way: on the landing, the question, Yes
            {
                var layout = main.Builder.Layout!;
                var stairs = main.Builder.FloorRoot?.GetChildren().OfType<Stairs>().FirstOrDefault(s => s.Direction > 0);
                if (stairs == null) { GenFail(net, "no down stairs on floor 1"); return; }
                if (!_placed4)
                {
                    var down = main.Builder.Surface(layout.DownStairs);
                    var away = (main.Builder.Surface(DungeonBuilder.WalkableNeighbor(layout, layout.DownStairs)) - down) with { Y = 0 };
                    me.Teleport((down + (away.LengthSquared() > 0.01f ? away.Normalized() : Vector3.Forward) * 1.3f) with { Y = down.Y + 0.3f }, down);
                    _placed4 = true;
                    return;
                }
                if (!main.Hud.StairsPromptOpen)
                {
                    if (_genAt > 0.5) { me.FaceToward(stairs.GlobalPosition); main.Party.ForcedMoveInput = new Vector2(0, -1); }
                    if (_genAt > 6) { main.Party.ForcedMoveInput = null; GenFail(net, "the stairs on floor 1 never asked"); }
                    return;
                }
                main.Party.ForcedMoveInput = null;
                stairs.Confirm(main.Party, me);
                _genForcePosesAtStairs = _genOwnForcePoses;
                GenNext(102);
                return;
            }
            case 102: // (1) floor 2 here as the server built it, the stairs sealed, the HUD's count at 0
            {
                // built, and the server's floor-ready ForcePose has placed us (a move of ours before it would be undone by it)
                if (Game.Instance.CurrentFloor != 2 || main.Builder.CurrentFloor != 2 || main.Rebuilding || gen?.Prop == null || _genOwnForcePoses == _genForcePosesAtStairs) { if (_genAt > 40) GenFail(net, $"floor 2 never built here, or the server never placed us on it (floor {Game.Instance.CurrentFloor})"); return; }
                if (GenFloorProblem(main, gen) is { } problem) { GenFail(net, $"(1) {problem}"); return; }
                var want = $"regulators 0 of {gen.Count}";
                if (!Hud(main).Contains(want) || DownStairs(main) is not { Locked: true }) { if (_genAt > 6) GenFail(net, $"(1) HUD \"{Hud(main)}\" (wanted \"{want}\"), stairs locked {DownStairs(main)?.Locked}"); return; }
                _genFloorLine = $"layout hash match, objective portalgenerator, {gen.Count} regulators, the generator at {gen.GeneratorCell}, stairs locked, HUD \"{Hud(main)}\"";
                GD.Print($"[net] generator: (1) floor 2 here: {_genFloorLine}");
                GenNext(103);
                return;
            }
            case 103: // (2) the first regulator, by our own E press
                if (GenPressLever(net, main, gen!, 0, delta)) GenNext(104);
                return;
            case 104:
            {
                var want = $"regulators 1 of {gen!.Count}";
                if (!gen.Regulators[0].Pulled || (gen.Pulled & 1) == 0 || !Hud(main).Contains(want)) { if (_genAt > 6) GenFail(net, $"(2) after our press: lever pulled {gen.Regulators[0].Pulled}, mask {gen.Pulled}, HUD \"{Hud(main)}\" (wanted \"{want}\")"); return; }
                _genPullLine = $"the lever shows pulled, mask {gen.Pulled}, HUD \"{Hud(main)}\" {_genAt:0.0} s after our press";
                GD.Print($"[net] generator: (2) regulator 0 pulled by our InteractIntent: {_genPullLine}");
                GenNext(105);
                return;
            }
            case 105: // (5) once the joiner is in, a mouth opened since then with time to spare: we stand in it, the server throws us
            {
                if (_genJoinerInAt < 0 || _elapsed - _genJoinerInAt < 4) { if (_genAt > 120) GenFail(net, $"{GenJoinerName} never joined"); return; }
                var now = Time.GetTicksMsec() / 1000.0;
                if (_genMouthId < 0)
                {
                    var shown = gen!.Wild!.ShownIds.ToHashSet();
                    var pick = _genSeen.Where(kv => kv.Value.At >= _genLiveFrom + 0.5 && shown.Contains(kv.Key) && kv.Value.Seconds - (now - kv.Value.At) >= 9.0).Select(kv => kv.Key).Cast<int?>().FirstOrDefault();
                    if (pick is not { } id) { if (_genAt > 60) GenFail(net, "(5) no wild portal opened after the join with 9 s to run"); return; }
                    _genMouthId = id;
                    _genMouth = _genSeen[id].Mouth; // where the server's message put the mouth
                    // (6) a cell from the mouth first, for a second: the server puts Sable beside this portal's landing, inside the follower reach
                    var layout = main.Builder.Layout!;
                    var beside = main.Builder.Surface(DungeonBuilder.WalkableNeighbor(layout, DungeonBuilder.WorldToCell(_genMouth)));
                    me.Teleport(beside + Vector3.Up * 0.3f, _genMouth);
                    _genApproachAt = _genAt;
                    GD.Print(FormattableString.Invariant($"[net] generator: (5) a cell from wild portal #{id} at ({_genMouth.X:0.00}, {_genMouth.Y:0.00}, {_genMouth.Z:0.00}), {_genSeen[id].Seconds - (now - _genSeen[id].At):0.0} s left"));
                    return;
                }
                if (_genAt - _genApproachAt < 1.0) return;
                if (!gen!.Wild!.ShownIds.Contains(_genMouthId)) { GenFail(net, $"(5) wild portal #{_genMouthId} closed while we stood beside it"); return; }
                _genJumpsBase = _genOwnJumps;
                _genLinesBase = _genJumpLines;
                _genJump = null;
                me.Teleport(_genMouth + Vector3.Up * 0.3f);
                GD.Print(FormattableString.Invariant($"[net] generator: (5) stepping into wild portal #{_genMouthId}, {_genSeen[_genMouthId].Seconds - (now - _genSeen[_genMouthId].At):0.0} s left; only the server's tick may throw us"));
                GenNext(106);
                return;
            }
            case 106:
            {
                if (_genJump == null || _genOwnJumps == _genJumpsBase) { if (_genAt > 3) GenFail(net, $"(5) we stood in wild portal #{_genMouthId} 3 s and the server did not throw us"); return; }
                var to = new Vector3(_genJump.ToX, _genJump.ToY, _genJump.ToZ);
                var d = me.GlobalPosition.DistanceTo(to);
                if (!_genArrived)
                {
                    if (d > GenNear) { if (_genAt > 2) GenFail(net, $"(5) 2 s after the throw we stand {d:0.00} m from the server's landing"); return; }
                    _genArrived = true;
                    _genAt = 0;
                    GD.Print(FormattableString.Invariant($"[net] generator: (5) the server's ForcePose put us {d:0.00} m from its landing ({_genOwnForcePoses} ForcePose(s) for us so far)"));
                    return;
                }
                _genStayMax = Math.Max(_genStayMax, d);
                if (_genAt < 4.5) return; // 3 s watched here and on the joiner's screen, with room for the joiner's clock
                var bot = client.Roster.Values.FirstOrDefault(p => p.Name == GenBotName) is { } b && b.MemberIndex < main.Party.Adventurers.Length ? main.Party.Adventurers[b.MemberIndex] : null;
                var botGap = bot != null ? bot.GlobalPosition.DistanceTo(to) : -1f;
                var mouthGap = me.GlobalPosition.DistanceTo(_genMouth);
                _genJumpLine = FormattableString.Invariant($"thrown from wild portal #{_genMouthId} by the server's tick; at most {_genStayMax:0.00} m from the landing for 3 s, {mouthGap:0.0} m from the mouth now; the jump line {_genJumpLines - _genLinesBase} time(s) here for it; {GenBotName} {botGap:0.0} m from the landing");
                GD.Print($"[net] generator: (5) {_genJumpLine}");
                if (_genStayMax > GenNear) { GenFail(net, "(5) our body went back toward the mouth after the throw"); return; }
                if (_genJumpLines - _genLinesBase != 1) { GenFail(net, $"(5) the jump line reached us {_genJumpLines - _genLinesBase} time(s) for this throw"); return; }
                if (bot == null || botGap > (WildPortalRules.FollowerReach + 1) * DungeonBuilder.CellSize) { GenFail(net, $"(6) {GenBotName} is {botGap:0.0} m from the landing here"); return; }
                GenNext(107);
                return;
            }
            case 107: // (8) the rest of the regulators, by our own presses; then the shield drops on our screen
            {
                var next = Enumerable.Range(0, gen!.Count).FirstOrDefault(i => !gen.Regulators[i].Pulled, -1);
                if (next >= 0)
                {
                    if (_genLever == next && _genOfferSeen) { if (_genAt > 6) GenFail(net, $"(8) regulator {next} never showed pulled after our press"); return; }
                    if (GenPressLever(net, main, gen, next, delta)) { _genOfferSeen = true; _genAt = 0; }
                    return;
                }
                // the shield's PropEvt at once, our controller's mask with the server's next state (every 2 s)
                if (_genUnshielded == 0 || gen.Prop!.Shielded || gen.Holding != 0 || !Hud(main).Contains("Break the portal generator")) { if (_genAt > 6) GenFail(net, $"(8) every regulator pulled here but \"unshielded\" {_genUnshielded}, shielded {gen.Prop!.Shielded}, HUD \"{Hud(main)}\""); return; }
                GD.Print($"[net] generator: (8) every regulator pulled by our presses: mask {gen.Pulled}, \"unshielded\" reached us, the generator shows unshielded, HUD \"{Hud(main)}\"");
                GenNext(108);
                return;
            }
            case 108: // (A2) our floor rebuilt with portals open; then portals open and run out after the join, on both ends, before the break
            {
                if (_genRebuildProblem != "") { GenFail(net, $"(A2) {_genRebuildProblem}"); return; }
                if (!_genRebuildAsked)
                {
                    var nowS = Time.GetTicksMsec() / 1000.0;
                    var shownIds = gen!.Wild!.ShownIds.ToHashSet();
                    var lasting = shownIds.Where(id => _genSeen.TryGetValue(id, out var e) && e.Seconds - (nowS - e.At) >= 8.0).ToList();
                    if (lasting.Count == 0) { if (_genAt > 30) GenFail(net, "(A2) no wild portal shown here with 8 s to run, to rebuild the floor under"); return; }
                    _genRebuildAsked = true;
                    _genRebuildAskAt = _genAt;
                    _genRebuildWild = gen.Wild;
                    _genRebuildFrom = shownIds;
                    client.TestAskFloorAgain("generator: (A2) floor 2 rebuilt with wild portals open");
                    GD.Print($"[net] generator: (A2) asking the server for floor 2 again with wild portals {Cells(shownIds)} shown here ({Cells(lasting)} with 8 s or more to run)");
                    return;
                }
                if (_genRebuildLine == "") { if (_genAt - _genRebuildAskAt > 20) GenFail(net, $"(A2) 20 s after asking for floor 2 again: rebuilt from the resend {Yes(_genRebuildFc)}, the server's ready marker never came"); return; }
                if ((_genLiveClosed.Count == 0 || _elapsed - _genJoinerInAt < 25) && _genAt < 50) return;
                var prop = gen!.Prop!;
                var stand = prop.GlobalPosition + new Vector3(0f, 0.3f, 1.3f); // in front of the ring, inside the machine's own cell
                me.Teleport(stand, prop.CorePoint);
                GD.Print($"[net] generator: (4) {GenOpenSummary()}; to the machine at {gen.GeneratorCell}");
                GenNext(109);
                return;
            }
            case 109: // our own swings, the player's way: Attack() on a client sends the AttackIntent and the server swings our body
            {
                if (_genBrokenEvt > 0) { GenNext(110); return; }
                if (_genAt < 0.5 || _clock - _genSwingAt < 1.0) return;
                if (_genSwings >= 24) { GenFail(net, $"(8) {_genSwings} swings and the generator is not broken ({_genStruck} struck reached us, blows {gen!.BlowsLanded})"); return; }
                me.AimAt(gen!.Prop!.CorePoint);
                me.Attack();
                _genSwings++;
                _genSwingAt = _clock;
                return;
            }
            case 110:
            {
                if (GenBreakProblem(main, gen) is { } problem) { if (_genAt > 4) GenFail(net, $"(8) {problem}"); return; }
                if (_genStruck < PortalGeneratorRules.Blows || _genUnshielded == 0) { GenFail(net, $"(8) {_genStruck} \"struck\" and {_genUnshielded} \"unshielded\" reached us ({PortalGeneratorRules.Blows} struck wanted)"); return; }
                _genBreakLine = $"{_genSwings} swing(s) of ours, {_genStruck} \"struck\" and \"broken\" reached us; the generator shows broken, no mouth shows, the stairs are open, HUD \"{Hud(main)}\"";
                GD.Print($"[net] generator: (8) broken by our blows: {_genBreakLine}");
                GenNext(111);
                return;
            }
            case 111: // the joiner leaves, rejoins and leaves again: we stay so the server is never empty in between
            {
                if (_genJoinerLeaves < 2 && _genAt < 90) return;
                var ok = _genJoinerLeaves >= 2 && _genOpenMismatches == 0 && _genOpenChecks >= 5 && _genLiveMatched.Count > 0 && _genLiveClosed.Count > 0 && _genOwnJumps == 2 && _genJumpsBeforeJoiner == 1 && _genRebuildLine != "";
                Finish("[net]", ok, $"generator: (1) {_genFloorLine}; (2) {_genPullLine}; (4) {GenOpenSummary()}; (5) {_genJumpLine}; thrown {_genOwnJumps} time(s) in all, {_genJumpsBeforeJoiner} of them in {GenJoinerName}'s join window (2 and 1 wanted); (A2) {(_genRebuildLine != "" ? _genRebuildLine : "NOT proven")}; (8) {_genBreakLine}; {GenJoinerName} left {_genJoinerLeaves} time(s)");
                net.Disconnect("test finished");
                return;
            }
        }
    }

    /// <summary>After the break, on any client: broken, nothing shown, the stairs open, the objective gone from the HUD, the controller done; null when it holds.</summary>
    private static string? GenBreakProblem(Main main, PortalGeneratorController? gen)
    {
        if (gen?.Prop is not { } prop || gen.Wild is not { } wild) return "no generator here";
        var hud = Hud(main);
        if (!prop.Broken || prop.IsAlive) return "the generator does not show broken";
        if (wild.ShownIds.Count > 0) return $"wild portals {Cells(wild.ShownIds)} still show";
        if (DownStairs(main) is not { Locked: false }) return "the stairs are still sealed";
        if (!gen.Completed) return "the objective is not done here";
        if (hud.Contains("portal generator") || hud.Contains("regulators")) return $"the HUD still asks for the generator: \"{hud}\"";
        return null;
    }

    /// <summary>The joiner: steps 130-135.</summary>
    private void GeneratorJoinerTick(NetSession net, ClientWorld client, Main main)
    {
        var gen = Generator;
        var now = Time.GetTicksMsec() / 1000.0;
        // (7) we never walk into a mouth: nothing may move us
        if (_genOwnJumps > 0 && _genFail == "") _genFail = $"(7) a wild portal threw us ({_genOwnJumps} WildJumpEvt for our member)";
        // (5) the jumper as our screen shows it
        if (_genJump != null && client.Roster.Values.FirstOrDefault(p => p.Name == "Tester") is { } tester && tester.MemberIndex < main.Party.Adventurers.Length)
        {
            var to = new Vector3(_genJump.ToX, _genJump.ToY, _genJump.ToZ);
            var d = main.Party.Adventurers[tester.MemberIndex].GlobalPosition.DistanceTo(to);
            var since = (float)(now - _genJumpAt);
            if (_genSeenAfter < 0 && d <= GenNear) { _genSeenAfter = since; GD.Print(FormattableString.Invariant($"[net] generator: (5) Tester's body shows {d:0.00} m from the landing here {since:0.00} s after the throw")); }
            if (_genSeenAfter >= 0 && since <= _genSeenAfter + 3f) _genStayMax = Math.Max(_genStayMax, d);
            // the 3 s stay is watched from the first sight of the body here; unseen, the verdict comes at 3.5 s
            if (!_genHereFired && (_genSeenAfter >= 0 ? since > _genSeenAfter + 3f : since > 3.5f))
            {
                _genHereFired = true;
                _genJumpLine = FormattableString.Invariant($"Tester shown at the landing {_genSeenAfter:0.00} s after the throw, then at most {_genStayMax:0.00} m from it for the 3 s after that");
                GD.Print($"[net] generator: (5) {_genJumpLine}");
                if (_genSeenAfter < 0 || _genSeenAfter > 1f) { GenFail(net, $"(5) Tester's body reached the landing here {(_genSeenAfter < 0 ? "never" : $"{_genSeenAfter:0.00} s")} after the throw (1 s allowed)"); return; }
                if (_genStayMax > GenNear) { GenFail(net, $"(5) Tester's body went {_genStayMax:0.00} m from the landing here within 3 s of reaching it (a snap back)"); return; }
            }
        }
        switch (_step)
        {
            case 130: // (1) and (3): built as the server's floor, the first lever down, the HUD's count at 1, and the catch-up exactly what the server had open
            {
                if (_genCatchUp == null || gen?.Prop == null || main.Rebuilding) { if (_clock > 8) GenFail(net, "(3) no catch-up marker came after our Ready"); return; }
                if (GenFloorProblem(main, gen) is { } problem) { GenFail(net, $"(1) {problem}"); return; }
                var want = $"regulators 1 of {gen.Count}";
                var levers = string.Concat(gen.Regulators.Select(l => l.Pulled ? "1" : "0"));
                if (!gen.Regulators[0].Pulled || gen.Regulators.Skip(1).Any(l => l.Pulled) || gen.Pulled != 1 || !Hud(main).Contains(want) || DownStairs(main) is not { Locked: true })
                {
                    if (_clock > 4) GenFail(net, $"(3) levers {levers}, mask {gen.Pulled}, HUD \"{Hud(main)}\" (wanted \"{want}\"), stairs locked {DownStairs(main)?.Locked}");
                    return;
                }
                _genFloorLine = $"layout hash match, objective portalgenerator, {gen.Count} regulators, the generator at {gen.GeneratorCell}, stairs locked, levers {levers}, HUD \"{Hud(main)}\"";
                GD.Print($"[net] generator: (1) floor 2 here: {_genFloorLine}");
                // the catch-up: the server's list, what came before it (nothing held through the join but these), what shows
                var listed = _genCatchUp.Select(e => e.Id).ToHashSet();
                var before = _genBeforeMark.Where(e => e.Seconds > 0f).ToList();
                var shown = gen.Wild!.ShownIds.ToHashSet();
                var secondsOk = _genCatchUp.All(e => e.Seconds > 0f && e.Seconds <= WildPortalRules.Life);
                var sameMessages = before.Count == _genCatchUp.Count && before.Select(e => e.Id).ToHashSet().SetEquals(listed)
                    && before.All(b => _genCatchUp.Any(c => c.Id == b.Id && Math.Abs(c.Seconds - b.Seconds) < 0.05f));
                var line = $"the server's list at our Ready [{GenList(_genCatchUp)}]; came before it [{GenList(_genBeforeMark)}]; shown {Cells(shown)}";
                GD.Print($"[net] generator: (3) catch-up: {line}");
                if (_genCatchUp.Count == 0) { GenFail(net, "(3) the server had no wild portal open at our Ready (nothing to catch up)"); return; }
                if (!secondsOk) { GenFail(net, $"(3) a catch-up portal's seconds are outside (0, 20]: {line}"); return; }
                if (!sameMessages) { GenFail(net, $"(3) the wild-portal messages before the marker are not the server's catch-up (a held one was flushed, or one is missing): {line}"); return; }
                if (!shown.SetEquals(listed)) { GenFail(net, $"(3) the portals shown are not the server's open set: {line}"); return; }
                // (A1) the moments of our join window were dropped from our held queue, not flushed: no close form, no throw, nothing of the
                // portal that opened and closed in it; the one still open comes once, from the catch-up; every mouth at the server's place
                var window = _genWindowMark is { } wm ? System.Text.RegularExpressions.Regex.Match(wm, @"opened (-?\d+), closed (-?\d+), thrown (\d+), in the window (yes|no)") : null;
                if (window is not { Success: true }) { GenFail(net, $"(A1) the server did not act in our join window: \"{_genWindowMark ?? "no window marker"}\""); return; }
                var kept = int.Parse(window.Groups[1].Value);
                var closed = int.Parse(window.Groups[2].Value);
                if (window.Groups[3].Value != "1" || window.Groups[4].Value != "yes") { GenFail(net, $"(A1) the server's moments were not all inside our join window: \"{_genWindowMark}\""); return; }
                var closesBefore = _genBeforeMark.Count(e => e.Seconds <= 0f);
                if (closesBefore > 0) { GenFail(net, $"(A1) {closesBefore} close form(s) reached us before the catch-up (held through our join and flushed): {line}"); return; }
                if (_genJumpsBeforeMark > 0) { GenFail(net, $"(A1) {_genJumpsBeforeMark} WildJumpEvt(s) reached us before the catch-up (the window's throw, held and flushed)"); return; }
                if (!listed.Contains(kept) || !shown.Contains(kept)) { GenFail(net, $"(A1) wild portal #{kept}, opened in our window and still open, is not in the catch-up and shown here: {line}"); return; }
                if (_genIdsHeard.Contains(closed) || shown.Contains(closed) || listed.Contains(closed)) { GenFail(net, $"(A1) wild portal #{closed}, opened and closed early in our window, reached us (heard {Yes(_genIdsHeard.Contains(closed))}, shown {Yes(shown.Contains(closed))}): {line}"); return; }
                if (listed.Any(id => !_genCatchUpMouths.ContainsKey(id))) { GenFail(net, $"(A1) the catch-up marker carries no place for {Cells(listed.Where(id => !_genCatchUpMouths.ContainsKey(id)))}"); return; }
                var misplaced = GenMisplaced(gen.Wild!, _genCatchUpMouths.Select(kv => (kv.Key, kv.Value)));
                if (misplaced.Count > 0) { GenFail(net, $"(A1) wild portals {Cells(misplaced)} show away from the catch-up's place for them: {line}"); return; }
                _genWindowLine = $"in our join window the server opened #{kept} and #{closed}, closed #{closed} early and threw {GenTesterName}; before the catch-up marker {before.Count} open(s) (the catch-up's), 0 closes, 0 throws reached us; #{kept} shows once, #{closed} never reached us; every shown mouth at the catch-up's place";
                GD.Print($"[net] generator: (A1) {_genWindowLine}");
                _genPullLine = $"{_genCatchUp.Count} open, ids {Cells(listed)}, seconds in (0, 20], shown here by id and place";
                _genLiveFrom = _genCatchUpAt + 0.001;
                GenNext(131);
                return;
            }
            case 131: // watching: the open checks run, the throw is seen, the regulators fall and the blows land, until the break
            {
                if (_genBrokenEvt == 0) { if (_clock > 200) GenFail(net, "(8) the generator never broke"); return; }
                GenNext(132);
                return;
            }
            case 132:
            {
                if (GenBreakProblem(main, gen) is { } problem) { if (_clock > 4) GenFail(net, $"(8) {problem}"); return; }
                if (_genFail != "") { GenFail(net, _genFail); return; }
                if (!_genHereFired) { GenFail(net, "(5) the throw was never seen here"); return; }
                if (_genStruck < PortalGeneratorRules.Blows || _genUnshielded == 0) { GenFail(net, $"(8) {_genStruck} \"struck\" and {_genUnshielded} \"unshielded\" reached us"); return; }
                if (_genJumpLines > 0) { GenFail(net, $"(5) the jumper's line reached our log {_genJumpLines} time(s)"); return; }
                if (_genOwnForcePoses > 1) { GenFail(net, $"(7) {_genOwnForcePoses} ForcePoses for our member since the join (the join's own only)"); return; }
                if (_genOpenMismatches > 0 || _genOpenChecks < 5 || _genLiveMatched.Count == 0 || _genLiveClosed.Count == 0) { GenFail(net, $"(4) {GenOpenSummary()}"); return; }
                _genBreakLine = $"{_genStruck} \"struck\", \"unshielded\" and \"broken\" reached us; the generator shows broken, no mouth shows, the stairs are open, HUD \"{Hud(main)}\"; never thrown ({_genOwnForcePoses} ForcePose for us: the join's), the jump line never in our log";
                GD.Print($"[net] generator: (8) {_genBreakLine}");
                GD.Print($"[net] generator: (4) {GenOpenSummary()}");
                GD.Print("[net] generator: (9) leaving to rejoin after the break");
                net.Disconnect("test: leaving to rejoin");
                _genCatchUp = null;
                _genBeforeMark.Clear();
                _genSeen.Clear();
                GenNext(133);
                return;
            }
            case 134: // (9) back in after the break
            {
                if (!client.Trace.Contains("ready") || gen?.Prop == null || main.Rebuilding || _genCatchUp == null) { if (_clock > 40) GenFail(net, "(9) the rejoin never became ready with its catch-up"); return; }
                if (_genRejoinedAt < 0) { _genRejoinedAt = _clock; return; }
                if (_clock - _genRejoinedAt < 4) return; // no mouth may open meanwhile
                var opened = _genSeen.Count;
                if (GenBreakProblem(main, gen) is { } problem || _genCatchUp.Count > 0 || opened > 0)
                { GenFail(net, $"(9) after the rejoin: {GenBreakProblem(main, gen) ?? "ok"}; catch-up [{GenList(_genCatchUp)}]; {opened} portal(s) opened since"); return; }
                var late = $"the generator shows broken, the catch-up empty, no mouth for 4 s, the stairs open, HUD \"{Hud(main)}\"";
                GD.Print($"[net] generator: (9) rejoined after the break: {late}");
                Finish("[net]", true, $"generator: (1) {_genFloorLine}; (3) catch-up {_genPullLine}; (A1) {_genWindowLine}; (4) {GenOpenSummary()}; (5) {_genJumpLine}; (7) never thrown; (8) {_genBreakLine}; (9) {late}");
                net.Disconnect("test finished");
                return;
            }
        }
    }

    /// <summary>The joiner between its leave and its rejoin (no client): after 1.5 s it dials the same server under the same name. True when handled.</summary>
    private bool GeneratorNoClient(NetSession net, double delta)
    {
        if (!net.TestGenerator || _step != 133) return false;
        _clock += delta;
        if (GenPastDeadline(net)) return true;
        if (_clock < 1.5) return true;
        _genWired = null;
        net.Connect(net.JoinUrl!, net.JoinName == "" ? "Player" : net.JoinName, net.JoinClass);
        GD.Print("[net] generator: (9) rejoining");
        GenNext(134);
        return true;
    }
}
