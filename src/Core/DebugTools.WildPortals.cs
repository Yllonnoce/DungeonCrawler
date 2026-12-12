using DungeonCrawler.Adventure;
using DungeonCrawler.Adventure.Objectives;
using DungeonCrawler.Dungeon;
using DungeonCrawler.Dungeon.Generation;
using DungeonCrawler.Enemies;
using DungeonCrawler.Party;
using Godot;

namespace DungeonCrawler.Core;

/// <summary>
/// --test-wild-portals (floor 2 forced to the portal generator, standard, lethality 1; quits itself): (a) the wild portals open to the
/// count the regulators allow within 10 s, every one on safe ground; (b) one opened beside the hero, the hero set on its mouth: the
/// node's own tick throws them onto the recorded destination (or the free safe cell beside it when a body stood there at that moment),
/// safe and at least 8 cells off, and every companion and an escort NPC (set down by Npc.GetOut) is within 5 cells of it 2 s later;
/// (c) a second mouth during the cooldown does not throw; (d) a third whose destination a prop now blocks fizzles under the hero, who
/// does not move; (d2) a companion stands on a destination: the hero lands on the free safe cell beside it; (e) one regulator pulled:
/// the count settles one lower; (f) a wipe (the party struck down by the test's hand, with the hero on a cooldown): nothing open and
/// every cooldown cleared at once, then the portals come back to the count on the reloaded floor with the regulators kept; (g) the
/// generator broken by every regulator and eight blows through the prop (a ninth refused, the break deferred a frame): nothing open
/// for 10 s and no reinforcement portal either.
/// </summary>
public partial class DebugTools
{
    private bool _testWildPortals;
    private int _wpStep;
    private float _wpClock;
    private float _wpTopUp;
    private bool _wpNoTopUp;
    private int _wpJumps;
    private int _wpPulled;
    private int _wpWipeOpen = -1;
    private float _wpWipeCooldown = -1f;
    private bool _wpWiped;
    private int _wpTarget;
    private int _wpMaxOpen;
    private bool _wpSawTarget;
    private bool _wpFizzled, _wpThrownLog, _wpJumpEvent;
    private int _wpReinforcements;
    private WildPortals.Portal? _wpFirst, _wpSecond, _wpThird;
    private Vector3 _wpStood;
    private PortalGeneratorController? _wpGen;
    private readonly Dictionary<Adventurer, Characters.Stance> _wpStances = new();
    private int _wpBroken;
    private Adventurer? _wpBlocker;
    private Npc? _wpEscort;

    /// <summary>The wild portals' open, throw and follow lines print only while this flow runs, or on the server of the GENERATOR net pass.</summary>
    public bool TraceWild => _testWildPortals || (Net.NetSession.IsServer && Net.NetSession.Instance.TestGenerator);

    private void RunWildPortalsTest()
    {
        if (_quitAfter > 0 && _elapsed >= _quitAfter - 1.0) { GD.Print($"[wild] RESULT FAIL (timeout at step {_wpStep})"); _testWildPortals = false; return; }
        var main = Main.Instance;
        if (main == null || main.Builder.FloorRoot is not { } root || main.Builder.Layout is not { } layout || main.Rebuilding) return;
        var dt = (float)GetProcessDeltaTime();
        _wpClock += dt;
        void Done(string? fail)
        {
            GD.Print(fail == null ? "[wild] RESULT ok" : $"[wild] RESULT FAIL ({fail})");
            _testWildPortals = false;
            _quitAfter = _elapsed + 0.5;
        }
        void Next() { _wpStep++; _wpClock = 0f; }
        var party = main.Party;
        if (!_wpNoTopUp) WildTopUp(party, dt);
        var gen = ObjectiveController.Instance as PortalGeneratorController;
        var wild = gen?.Wild;
        var hero = party.Local;
        var builder = main.Builder;
        HashSet<GridPos> Reach() => layout.Reachable(layout.UpStairs, builder.IsCellBlocked, builder.IsSecretOpen);
        GridPos Cell(Node3D n) => DungeonBuilder.WorldToCell(n.GlobalPosition);
        void StandOn(GridPos c) => hero!.Teleport(builder.Surface(c) + Vector3.Up * 0.3f);
        switch (_wpStep)
        {
            case 0 when _elapsed >= 0.5:
                EventBus.Instance.Message += line => { if (line == WildPortals.FizzleLog) _wpFizzled = true; if (line == WildPortals.JumpLog) _wpThrownLog = true; };
                EventBus.Instance.ObjectiveEvent += (_, trigger, arg) =>
                {
                    if (trigger == ObjectiveTrigger.PortalJump) { _wpJumpEvent = true; GD.Print($"[wild] PortalJump raised ({arg})"); }
                    if (trigger == ObjectiveTrigger.GeneratorBroken) { _wpBroken++; GD.Print($"[wild] GeneratorBroken raised ({_wpBroken})"); }
                };
                EventBus.Instance.PortalOpened += _ => _wpReinforcements++;
                Game.Instance.JumpToFloor(2);
                Next();
                break;
            case 1 when _elapsed >= 2.0:
            {
                GD.Print($"[wild] floor {Game.Instance.CurrentFloor}: objective={FloorObjectives.Id(layout.Objective?.Kind ?? FloorObjectiveKind.None)} regulators={gen?.Count} holding={gen?.Holding} wild={(wild != null)}");
                if (Game.Instance.CurrentFloor != 2 || gen == null || wild == null || hero == null) { Done("floor 2 is not a portal generator floor with its wild portals and a local hero"); return; }
                _wpGen = gen;
                Next();
                break;
            }
            case 2: // (a)
            {
                var want = WildPortalRules.OpenCount(gen!.Holding);
                if (wild!.OpenNow < want) { if (_wpClock > 10f) Done($"(a) {wild.OpenNow} wild portals open after 10 s, wanted {want}"); return; }
                var reach = Reach();
                foreach (var p in wild.Open)
                {
                    GD.Print($"[wild] (a) portal {p.Id}: mouth {p.Mouth} -> {p.Dest} ({p.Mouth.ManhattanDistance(p.Dest)} cells), {p.Left:0.0} s left");
                    if (!WildPortalRules.Safe(layout, p.Mouth, builder.IsCellBlocked, reach) || !WildPortalRules.Safe(layout, p.Dest, builder.IsCellBlocked, reach)) { Done($"(a) portal {p.Id} opened or leads onto unsafe ground"); return; }
                    if (p.Mouth.ManhattanDistance(p.Dest) < WildPortalRules.MinFarSmall) { Done($"(a) portal {p.Id} leads only {p.Mouth.ManhattanDistance(p.Dest)} cells"); return; }
                }
                if (_wpReinforcements > 0) { Done("(a) a wild portal raised PortalOpened"); return; }
                if (!WildCatchUpHolds(wild, builder, "(a)", Done)) return;
                GD.Print($"[wild] check (a) ok: {wild.OpenNow} open {_wpClock:0.0} s into the check (want {want}), every mouth and destination safe, no PortalOpened raised");
                Next();
                break;
            }
            case 3: // (b) one beside the hero; set on its mouth, the node throws them
            {
                var before = wild!.Open.Select(p => p.Id).ToHashSet();
                wild.Hurry();
                _wpFirst = wild.Open.FirstOrDefault(p => !before.Contains(p.Id));
                if (_wpFirst == null) { Done("(b) Hurry opened nothing"); return; }
                GD.Print($"[wild] (b) hurried portal {_wpFirst.Id} at {_wpFirst.Mouth} ({_wpFirst.Mouth.ManhattanDistance(Cell(hero!))} from the hero at {Cell(hero!)}), leading to {_wpFirst.Dest}");
                _wpJumps = wild.Jumps;
                // the companions hold their ground meanwhile: a solo companion far from its lead regroups on its own, so only the node's
                // follower step can bring a holding one across the floor
                foreach (var a in party.Active.Where(a => a.Control == ControlKind.Companion)) { _wpStances[a] = a.Stance; a.Stance = Characters.Stance.Hold; }
                // an escort beside the hero (as a freed prisoner is): it follows the party's lead on foot, so only the node's set-down
                // (Npc.GetOut) brings it across the floor within 2 s (its own catch-up waits 5 s out of reach)
                var escortCell = DungeonBuilder.WalkableNeighbor(layout, Cell(hero!));
                _wpEscort = builder.SpawnObjectiveNpc(root, "wp_escort", "Wenna Hale", escortCell, NpcMode.Quest);
                _wpEscort.StartFollowing();
                GD.Print($"[wild] (b) escort {_wpEscort.NpcName} at {escortCell} follows the party's lead ({party.Lead.State.Name}; the hero is {hero!.State.Name})");
                StandOn(_wpFirst.Mouth);
                Next();
                break;
            }
            case 4:
            {
                if (wild!.Jumps == _wpJumps) { if (_wpClock > 2f) Done("(b) the hero stood in the mouth 2 s and was not thrown"); return; }
                var at = Cell(hero!);
                var d = _wpFirst!.Mouth.ManhattanDistance(at);
                var safe = WildPortalRules.Safe(layout, at, builder.IsCellBlocked, Reach());
                GD.Print($"[wild] (b) thrown: landed at {at} (recorded {_wpFirst.Dest}), {d} cells from the mouth, safe={safe}, cooldown {wild.CooldownLeft(hero!.Index):0.00} s, jump log {_wpThrownLog}");
                // on the recorded destination, or, when a body stood there as the hero was thrown (a creature or a companion wanders onto it), on
                // the free safe cell beside it the throw chose (d2 checks that case on purpose)
                var beside = at != _wpFirst.Dest && at == wild.LastLanding && wild.LastDestTaken && at.ManhattanDistance(_wpFirst.Dest) <= WildPortalRules.FollowerReach;
                if (beside) GD.Print($"[wild] (b) {_wpFirst.Dest} was taken as the hero was thrown: landed beside it at {at}, {at.ManhattanDistance(_wpFirst.Dest)} cell(s) off");
                if (at != _wpFirst.Dest && !beside) { Done($"(b) landed at {at}, not the recorded {_wpFirst.Dest} (nor beside it with the destination taken: last landing {wild.LastLanding}, taken {wild.LastDestTaken})"); return; }
                if (!safe || d < WildPortalRules.MinFarSmall) { Done($"(b) the landing is unsafe or only {d} cells off"); return; }
                if (!_wpThrownLog) { Done("(b) no jump line in the log"); return; }
                Next();
                break;
            }
            case 5 when _wpClock >= 2f:
            {
                var companions = party.Active.Where(a => a.Control == ControlKind.Companion && !a.Downed).ToList();
                foreach (var a in companions) GD.Print($"[wild] (b) {a.State.Name} at {Cell(a)}: {Cell(a).ManhattanDistance(_wpFirst!.Dest)} cells from the landing");
                if (companions.Count == 0) { Done("(b) no companion to follow"); return; }
                if (companions.Any(a => Cell(a).ManhattanDistance(_wpFirst!.Dest) > 5)) { Done("(b) a companion is more than 5 cells from the landing 2 s on"); return; }
                if (!_wpJumpEvent) { Done("(b) PortalJump was never raised"); return; }
                if (_wpEscort is not { } escort || !IsInstanceValid(escort)) { Done("(b) the escort is gone"); return; }
                var escortSteps = Cell(escort).ManhattanDistance(_wpFirst!.Dest);
                GD.Print($"[wild] (b) escort {escort.NpcName} at {Cell(escort)}: {escortSteps} cells from the landing, still following {escort.Escorting}");
                if (escortSteps > 5 || !escort.Escorting) { Done("(b) the escort was not set down beside the landing"); return; }
                escort.QueueFree(); // its part is done: it must not stand on a later check's destination
                _wpEscort = null;
                foreach (var (a, stance) in _wpStances) if (IsInstanceValid(a)) a.Stance = stance;
                GD.Print($"[wild] check (b) ok: thrown {_wpFirst!.Mouth} -> {_wpFirst.Dest} ({_wpFirst.Mouth.ManhattanDistance(_wpFirst.Dest)} cells), {companions.Count} companions and the escort within 5 cells 2 s on");
                // (c) a second mouth while the cooldown runs
                _wpSecond = wild!.Open.Where(p => p.Id != _wpFirst.Id && p.Left > 3f).OrderBy(p => p.Mouth.ManhattanDistance(_wpFirst.Dest)).FirstOrDefault();
                if (_wpSecond == null) { Done("(c) no second portal open"); return; }
                if (wild.CooldownLeft(hero!.Index) < 0.6f) { Done($"(c) the cooldown is already down to {wild.CooldownLeft(hero.Index):0.00} s"); return; }
                _wpJumps = wild.Jumps;
                StandOn(_wpSecond.Mouth);
                GD.Print($"[wild] (c) set on portal {_wpSecond.Id}'s mouth {_wpSecond.Mouth} with {wild.CooldownLeft(hero.Index):0.00} s of cooldown left");
                Next();
                break;
            }
            case 6 when wild!.CooldownLeft(hero!.Index) <= 0.25f:
            {
                var at = Cell(hero);
                GD.Print($"[wild] (c) {wild.CooldownLeft(hero.Index):0.00} s of cooldown left: at {at}, jumps {wild.Jumps} (were {_wpJumps})");
                if (wild.Jumps != _wpJumps || at != _wpSecond!.Mouth) { Done("(c) a mouth threw the hero during the cooldown"); return; }
                StandOn(_wpFirst!.Dest); // off the mouth before the cooldown runs out
                GD.Print("[wild] check (c) ok: standing in a second mouth during the cooldown threw nobody");
                Next();
                break;
            }
            case 7 when _wpClock >= 0.5f && wild!.CooldownLeft(hero!.Index) <= 0f: // (d) a spoiled destination
            {
                _wpThird = wild.Open.Where(p => p.Id != _wpFirst!.Id && p.Id != _wpSecond!.Id && p.Left > 3f).FirstOrDefault();
                if (_wpThird == null) { Done("(d) no third portal open"); return; }
                builder.BlockCell(_wpThird.Dest);
                _wpJumps = wild.Jumps;
                _wpFizzled = false;
                StandOn(_wpThird.Mouth);
                _wpStood = hero.GlobalPosition;
                GD.Print($"[wild] (d) {_wpThird.Dest} blocked by a prop; the hero set on portal {_wpThird.Id}'s mouth {_wpThird.Mouth}");
                Next();
                break;
            }
            case 8 when _wpClock >= 0.5f:
            {
                var still = wild!.Open.Any(p => p.Id == _wpThird!.Id);
                var moved = hero!.GlobalPosition.DistanceTo(_wpStood);
                GD.Print($"[wild] (d) portal {_wpThird!.Id} open={still}, the hero moved {moved:0.00} m, jumps {wild.Jumps} (were {_wpJumps}), fizzle line {_wpFizzled}");
                if (still || wild.Jumps != _wpJumps || moved > 0.5f || !_wpFizzled) { Done("(d) the spoiled portal did not fizzle in place"); return; }
                GD.Print("[wild] check (d) ok: the portal collapsed on itself and nobody moved");
                StandOn(_wpFirst!.Dest);
                Next();
                break;
            }
            case 9 when _wpClock >= 0.3f: // (d2) a body stands on the destination: the hero lands on the free cell beside it
            {
                _wpThird = wild!.Open.Where(p => p.Left > 3f && p.Mouth.ManhattanDistance(Cell(hero!)) >= 3).FirstOrDefault();
                _wpBlocker = party.Active.FirstOrDefault(a => a.Control == ControlKind.Companion && !a.Downed);
                if (_wpThird == null || _wpBlocker == null) { Done("(d2) no portal or no companion to stand on its destination"); return; }
                if (!WildCatchUpHolds(wild, builder, "(d2)", Done)) return;
                _wpStances[_wpBlocker] = _wpBlocker.Stance;
                _wpBlocker.Stance = Characters.Stance.Hold;
                _wpBlocker.Teleport(builder.Surface(_wpThird.Dest) + Vector3.Up * 0.3f);
                _wpJumps = wild.Jumps;
                StandOn(_wpThird.Mouth);
                GD.Print($"[wild] (d2) {_wpBlocker.State.Name} stands on portal {_wpThird.Id}'s destination {_wpThird.Dest}; the hero set on its mouth {_wpThird.Mouth}");
                Next();
                break;
            }
            case 10:
            {
                if (wild!.Jumps == _wpJumps) { if (_wpClock > 2f) Done("(d2) the hero was not thrown onto the occupied destination's neighbour"); return; }
                var at = Cell(hero!);
                var blockerAt = Cell(_wpBlocker!);
                var safe = WildPortalRules.Safe(layout, at, builder.IsCellBlocked, Reach());
                GD.Print($"[wild] (d2) landed at {at} (LastLanding {wild.LastLanding}), {at.ManhattanDistance(_wpThird!.Dest)} from the destination {_wpThird.Dest}; {_wpBlocker!.State.Name} at {blockerAt}; safe={safe}");
                if (at == _wpThird.Dest || at == blockerAt || at != wild.LastLanding) { Done("(d2) the hero landed inside the body on the destination"); return; }
                if (!safe || at.ManhattanDistance(_wpThird.Dest) > WildPortalRules.FollowerReach) { Done("(d2) the landing beside the occupied destination is unsafe or far"); return; }
                GD.Print("[wild] check (d2) ok: a body on the destination, the hero set down on the free safe cell beside it");
                if (_wpStances.TryGetValue(_wpBlocker, out var stance)) _wpBlocker.Stance = stance;
                Next();
                break;
            }
            case 11 when wild!.CooldownLeft(hero!.Index) <= 0f:
            {
                StandOn(_wpFirst!.Dest);
                // (e) one regulator pulled
                var lever = gen!.Regulators.FirstOrDefault(l => !l.Pulled);
                if (lever == null) { Done("(e) no regulator left to pull"); return; }
                lever.Pull();
                _wpTarget = WildPortalRules.OpenCount(gen.Holding);
                _wpMaxOpen = 0;
                _wpSawTarget = false;
                GD.Print($"[wild] (e) a regulator pulled: holding {gen.Holding}, the count should settle at {_wpTarget} (open now {wild.OpenNow})");
                Next();
                break;
            }
            case 12:
            {
                if (_wpClock >= WildPortalRules.Life + 1.5f) // every portal opened before the pull has run its life
                {
                    _wpMaxOpen = Math.Max(_wpMaxOpen, wild!.OpenNow);
                    _wpSawTarget |= wild.OpenNow == _wpTarget;
                }
                if (_wpClock < WildPortalRules.Life + 8f) return;
                GD.Print($"[wild] (e) {WildPortalRules.Life + 1.5f:0}-{WildPortalRules.Life + 8f:0} s after the pull: at most {_wpMaxOpen} open, {_wpTarget} seen={_wpSawTarget}");
                if (_wpMaxOpen > _wpTarget || !_wpSawTarget) { Done($"(e) the count did not settle at {_wpTarget}"); return; }
                GD.Print($"[wild] check (e) ok: settled at {_wpTarget}");
                // (f) a wipe with the hero still on a cooldown: put them through a mouth first
                var p = wild!.Open.FirstOrDefault(q => q.Left > 2f);
                if (p == null) { Done("(f) no portal to step through before the wipe"); return; }
                _wpJumps = wild.Jumps;
                StandOn(p.Mouth);
                Next();
                break;
            }
            case 13:
            {
                if (wild!.Jumps == _wpJumps) { if (_wpClock > 2f) Done("(f) the hero was not thrown before the wipe"); return; }
                var enemy = root.GetChildren().OfType<Enemy>().FirstOrDefault(e => e.IsAlive && !e.IsBoss);
                if (enemy == null) { Done("(f) no creature to wipe the party with"); return; }
                _wpPulled = gen!.Pulled;
                var node = wild;
                var member = hero!.Index;
                GD.Print($"[wild] (f) the hero on a {wild.CooldownLeft(member):0.00} s cooldown, {wild.OpenNow} open, regulators {gen.Pulled}; {enemy.DisplayName} strikes every hero down");
                EventBus.Instance.PartyWiped += () =>
                {
                    if (_wpWiped || !IsInstanceValid(node)) return;
                    _wpWiped = true; // after the node's own handler (it hooked the bus first)
                    _wpWipeOpen = node.OpenNow;
                    _wpWipeCooldown = node.CooldownLeft(member);
                    GD.Print($"[wild] (f) at the wipe: {_wpWipeOpen} open, cooldown {_wpWipeCooldown:0.00} s");
                };
                _wpNoTopUp = true;
                foreach (var a in party.Active)
                    for (var i = 0; i < 12 && !a.Downed; i++) a.ReceiveAttack(enemy.Stats, new Combat.AttackProfile { MinDamage = 9999, MaxDamage = 9999 }, enemy.DisplayName, enemy);
                Next();
                break;
            }
            case 14:
            {
                if (!_wpWiped) { if (_wpClock > 5f) Done("(f) the party did not wipe"); return; }
                if (_wpWipeOpen != 0 || _wpWipeCooldown != 0f) { Done($"(f) at the wipe {_wpWipeOpen} still open, cooldown {_wpWipeCooldown:0.00} s"); return; }
                if (_wpClock >= 1f) { _wpNoTopUp = false; main.Hud?.CloseCard(); }
                if (gen == null || gen == _wpGen || wild == null) { if (_wpClock > 10f) Done("(f) the floor did not come back with a portal generator"); return; }
                var want = WildPortalRules.OpenCount(gen.Holding);
                if (wild.OpenNow < want) { if (_wpClock > 15f) Done($"(f) {wild.OpenNow} portals back after the reload, wanted {want}"); return; }
                GD.Print($"[wild] (f) after the reload: regulators {gen.Pulled} (were {_wpPulled}), holding {gen.Holding}, {wild.OpenNow} open (want {want})");
                if (gen.Pulled != _wpPulled) { Done("(f) the reload lost the regulators"); return; }
                GD.Print($"[wild] check (f) ok: nothing open and no cooldown at the wipe; {want} back on the reloaded floor with the regulators kept");
                _wpGen = gen;
                main.Hud?.CloseCard();
                Next();
                break;
            }
            case 15 when _wpClock >= 0.5f: // (g) the break the player's way: every regulator, then eight blows through the prop
            {
                foreach (var lever in gen!.Regulators.Where(l => !l.Pulled)) lever.Pull();
                if (gen.Holding != 0 || gen.Prop is not { } prop) { Done($"(g) {gen.Holding} regulators still hold after every lever, or no prop"); return; }
                var lead = party.Lead;
                var counted = 0;
                for (var i = 0; i < Adventure.Objectives.PortalGeneratorRules.Blows; i++)
                    if (prop.ReceiveAttack(lead.State.Stats, lead.State.WeaponProfile.ToAttack(), new Combat.HitContext(), party.Rng, lead.State.Name) is { Hit: true, Blocked: false }) counted++;
                var ninth = prop.ReceiveAttack(lead.State.Stats, lead.State.WeaponProfile.ToAttack(), new Combat.HitContext(), party.Rng, lead.State.Name);
                GD.Print($"[wild] (g) eight blows through the prop: {counted} counted, blows {gen.BlowsLanded}; a ninth in the same frame: blocked={ninth.Blocked} amount={ninth.Amount}; completed={gen.Completed} (the break waits for the frame's end), {wild.OpenNow} open");
                if (counted != Adventure.Objectives.PortalGeneratorRules.Blows || gen.BlowsLanded != Adventure.Objectives.PortalGeneratorRules.Blows) { Done("(g) the eight blows did not all count"); return; }
                if (gen.Completed) { Done("(g) the break ran inside the blow, not deferred"); return; }
                if (!ninth.Blocked || ninth.Amount != 0 || gen.BlowsLanded != Adventure.Objectives.PortalGeneratorRules.Blows) { Done("(g) a ninth blow counted"); return; }
                _wpBroken = 0;
                _wpReinforcements = 0;
                Next();
                break;
            }
            case 16 when _wpClock > 0f: // the next frame: the deferred break has run
            {
                var stairs = root.GetNodeOrNull<Stairs>("DownStairs");
                GD.Print($"[wild] (g) a frame on: completed={gen!.Completed}, GeneratorBroken raised {_wpBroken} time(s), stairs locked={stairs?.Locked}, {wild!.OpenNow} open, reinforcements silenced={Adventure.PortalSpawner.Instance?.Silenced} ({Adventure.PortalSpawner.Instance?.SilencedWhy})");
                if (!gen.Completed || _wpBroken != 1) { Done($"(g) completed={gen.Completed}, GeneratorBroken raised {_wpBroken} times"); return; }
                if (stairs is not { Locked: false }) { Done("(g) the stairs did not unlock"); return; }
                if (wild.OpenNow != 0) { Done("(g) the break left wild portals open"); return; }
                var after = gen.Prop!.ReceiveAttack(party.Lead.State.Stats, party.Lead.State.WeaponProfile.ToAttack(), new Combat.HitContext(), party.Rng, party.Lead.State.Name);
                if (after.Hit || _wpBroken != 1) { Done("(g) the broken generator took another blow"); return; }
                Next();
                break;
            }
            case 17:
            {
                if (wild == null || gen != _wpGen) { Done("(g) the floor changed under the check"); return; }
                if (wild.OpenNow != 0) { Done($"(g) {wild.OpenNow} wild portals opened {_wpClock:0.0} s after the break"); return; }
                if (_wpReinforcements > 0) { Done($"(g) a reinforcement portal opened {_wpClock:0.0} s after the break"); return; }
                if (_wpClock < 10f) return;
                GD.Print("[wild] check (g) ok: broken by eight real blows (the ninth refused, the break deferred, raised once, the stairs open), then nothing open and no reinforcement portal for 10 s");
                Done(null);
                break;
            }
        }
    }

    /// <summary>
    /// What a joiner is sent (<c>ServerWorld.SendWildPortals</c> hands each entry of <see cref="WildPortals.CatchUp"/> to that peer as a
    /// WildPortalOpenedEvt): one per open portal, at its mouth, with its seconds left, in (0, 20].
    /// </summary>
    private static bool WildCatchUpHolds(WildPortals wild, DungeonBuilder builder, string step, Action<string> done)
    {
        var list = wild.CatchUp();
        var ok = list.Count == wild.OpenNow && list.Select(e => e.Id).OrderBy(i => i).SequenceEqual(wild.Open.Select(p => p.Id).OrderBy(i => i))
            && list.All(e => e.Seconds > 0f && e.Seconds <= WildPortalRules.Life && wild.Open.First(p => p.Id == e.Id) is var p
                && Mathf.IsEqualApprox(e.Seconds, p.Left) && e.At.DistanceTo(builder.Surface(p.Mouth)) < 0.1f);
        GD.Print($"[wild] {step} a joiner would be sent {list.Count} portal(s) for {wild.OpenNow} open: {string.Join(", ", list.Select(e => $"#{e.Id} {e.Seconds:0.0} s"))}");
        if (!ok) done($"{step} the joiner's list does not match the open portals");
        return ok;
    }

    /// <summary>Every second until the wipe, every hero back to full HP (a downed one stood up first): the flow's own creatures do not end it early.</summary>
    private void WildTopUp(PartyController party, float dt)
    {
        if ((_wpTopUp -= dt) > 0f) return;
        _wpTopUp = 1f;
        foreach (var a in party.Adventurers)
        {
            if (!IsInstanceValid(a) || a.Parked || a.State.Fallen) continue;
            if (a.Downed) a.Revive();
            a.State.Hp = a.State.Stats[Characters.Stat.MaxHp];
        }
    }
}
