# The Broken Portal Generator (floor 13) Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** A fifth floor objective, the broken portal generator (pull the regulators, break the machine), with wild portals that throw whoever walks in to another spot on the floor; story floor 13 becomes that floor instead of a labyrinth jailbreak.

**Architecture:**
- The objective is one more `FloorObjectiveKind` with its generator passes in `FloorGenerator.Objectives.cs`, a `PortalGeneratorController : ObjectiveController`, and a breakable machine prop modelled on `Barricade`.
- Wild portals belong to the controller: engine-free `WildPortalRules` decide where they open and lead; a `WildPortals` node runs them on the server or solo and tells clients with two new messages.
- Shipped story floors are pinned to their present objectives by name first, so growing the deal moves nothing but floor 13.

**Tech Stack:** Godot 4.7.2 .NET, C# (.NET 8), xUnit (`tests/`, not in git: never `git add tests`).

**Spec:** `docs/superpowers/specs/2026-12-11-portal-generator-design.md`. Its numbers are the values below.

Recon (facts with file:line, read the one your task names before touching code): `.superpowers/sdd/portal-generator-recon/objectives.md`, `portals-teleport.md`, `floor13-data.md`. Line numbers drift: find code by name.

## Global Constraints

- Build before any headless run: `dotnet build DungeonCrawler.csproj -v q --nologo -clp:ErrorsOnly`. Game flags go after a bare `--`. Check the log carries your new print lines, not only `RESULT ok`.
- Unit tests: `dotnet test tests/DungeonCrawler.Tests.csproj` (full suite at the end of every task; a filter while iterating).
- Never pass `--ai`. Never run a voice bake, `scripts/export_all.sh`, `scripts/package.sh`, `publish_*.sh`. No push, no merge.
- Run headless flows with `XDG_DATA_HOME=$(mktemp -d)` so no user copy of a campaign shadows `res://`.
- Floors with `Objective == None` generate byte-identically (`NoObjective_GeneratesExactlyAsBefore`, `StandardShape_Unchanged`). Every new generator pass is gated on the kind and draws only from the objective passes' own `Random`.
- Server authority: every effect starts with `if (Net.NetSession.IsClient) return;`. A remote player is moved with `Shove(at)` then `Teleport(at, look)`; nobody else needs the `Shove`.
- New player-facing lines: 220 characters at most, none of the story tests' banned words, every taunt with a clean twin, `VoiceId` null.
- Shipped JSON is edited the way System.Text.Json writes it (two-space indent, `'`-style escapes): see `headless-test-gotchas` in `docs/development.md` ("Edit with a .NET-compatible JSON writer").
- Commit after each task with a `feat:`/`test:`/`docs:` message; the working tree is clean before the next task.

## Review Focus

1. **Save and load mid-objective** (two regulators pulled, three blows landed): the floor comes back with those levers down, the blow count kept, the stairs still locked, wild portals running again. Test in Task 3 (`--test-objective` capture round trip is extended to a mid-state).
2. **A co-op joiner mid-objective** sees the pulled levers, the unshielded generator and the right HUD line. Test in Task 3 (`ApplyNet` unit-level check through `ObjectiveStateDto`) and Task 7 (net flow).
3. **A destination that stopped being safe after the portal opened** (a door shut, a prop moved in): the jump re-checks the cell; an unsafe one makes the portal fizzle and close, nobody moves. Test in Task 4.
4. **A floor too small or too cramped for any legal mouth or destination:** no portal opens, nothing throws, the objective still completes. Test in Task 4 (`WildPortalRulesTests` on a 3-room layout).
5. **A party wipe while the generator runs:** regulators already pulled stay pulled, blows stay, the heroes rise at the stairs and no hero is inside a portal's cooldown or mouth. Test in Task 4 (`--test-wild-portals` wipe step).

---

### Task 1: Pin every shipped floor's objective by name

Recon: `floor13-data.md` sections 1, 3 (rehash), 7.

**Files:**
- Modify: `data/adventures/builtin/campaign.json` (the 20 `Floors[].Objective` values only)
- Test: `tests/Adventure/GulletCampaignTests.cs`

**Interfaces:**
- Produces: no shipped floor has `Objective: null`; floors that generate nothing say `"none"`.

- [ ] **Step 1: Failing test** `ShippedOutline_NamesEveryFloorsObjective` in `GulletCampaignTests`: for every outline floor ≥ 2, `FloorObjectives.TryParse(f.Objective, out _)` is true.
- [ ] **Step 2:** Run it; it fails on floors 3, 5, 6, 8, 10, 11, 13, 15, 16, 18, 20.
- [ ] **Step 3:** Record today's truth: `godot --headless --path . -- --builtin --floor=N --quit-after=4 --no-ambush --no-portals --no-gathering` for N = 1..20, keeping each `[DungeonBuilder] floor N (` line (objective and `hash=`). Expected from the tests' own table: 11 = shiftingvault, 13 = jailbreak, the other null floors none.
- [ ] **Step 4:** Write those ids into `campaign.json` (`"shiftingvault"`, `"jailbreak"`, `"none"`). Floor 1 stays as it is.
- [ ] **Step 5:** Repeat step 3; every floor's objective and `hash=` equals the recording. `--rehash-plans=data/adventures/builtin --quit-after=2` leaves `git diff --stat` showing only `campaign.json`.
- [ ] **Step 6:** Full unit suite passes. Commit: `chore(story): name every shipped floor's objective, so the deal can grow`.

### Task 2: The kind and its generation

Recon: `objectives.md` sections 1 and 6.

**Files:**
- Modify: `src/Dungeon/Generation/FloorObjectives.cs`, `ObjectiveLayout.cs`, `FloorGenerator.Objectives.cs`, `FloorSolvability.cs`, `LayoutReport.cs`, and each shrine/jail room exclusion listed in recon 1f (`FloorGenerator.cs` structures, nests, water; `FloorGenerator.Kinds.cs` drifts; `FloorGenerator.Rails.cs`; `FloorGenerator.Chasms.cs`; `HazardPlacement.cs`; `Verticality.cs`; `Adventure/Core/SafeRoomRules.cs`; `Adventure/Core/Fortune/ShrineRules.cs`)
- Modify: `src/Adventure/Core/Objectives/ObjectiveText.cs`
- Create: `tests/Dungeon/PortalGeneratorFloorTests.cs`
- Modify: `tests/Dungeon/FloorObjectiveTests.cs`

**Interfaces:**
- Produces:
  - `FloorObjectiveKind.PortalGenerator = 5`; in `Implemented`, **not yet in `All`** (Task 6).
  - `ObjectiveLayout.GeneratorRoom` (`Room?`), `ObjectiveLayout.Generator` (`GridPos?`), `ObjectiveLayout.Regulators` (`List<GridPos>`), all three also in `Reserved`.
  - `Describe` → "a broken portal generator throws wild portals across the floor; pull its regulators in the outlying rooms, then break it to open the stairs"; `Title` → "The Broken Portal Generator".
  - `ObjectiveText.LockReason(PortalGenerator, _)` → "The stairs are sealed while the portal generator runs."; `Completed` → "The generator dies. The way down opens."

- [ ] **Step 1: Failing tests** in `PortalGeneratorFloorTests` (floors 2, 6, 9, 13, 17; 40 seeds; layouts Standard, Ring, Mine, Flooded, Burning via the same spec helper `RitualFloorTests` uses):
  - `Generator_HasARoomAndRegulators`: where `layout.Objective != null`: the generator room is at least 5×5 and is not the start room, the exit room, the arena, a vault room, the safe room; `Generator == GeneratorRoom.Center`; `Regulators.Count` is 2 or 3, each in a different room, none in the generator room, the start room, a vault or the safe room; every one of those cells `IsReserved`, walkable and reachable from `UpStairs`.
  - `GeneratorRoom_IsKeptClear`: no structure, water, pit, nest mouth, fire, press or spike bed cell inside the generator room.
  - `MostFloors_GetAGenerator`: on Standard, at least 38 of 40 seeds keep the objective.
  - `Labyrinth_IsNotCompatible`; and a floor that cannot seat it has `Objective == null` (drive with a spec of `MinRooms = MaxRooms = 3`).
  - In `FloorObjectiveTests`: `LocksStairs(PortalGenerator)` is true; `Tune` raises `MinRooms` to 6 and changes nothing else; `Ids_RoundTrip` covers the new id `portalgenerator`.
- [ ] **Step 2:** Run them; they fail to compile, then fail.
- [ ] **Step 3:** Add the enum value and the table cases named under Produces (`Compatible`: false for Labyrinth only).
- [ ] **Step 4:** `PlaceGenerator(FloorSpec spec, Random rng, FloorLayout layout)` from `PlaceObjective`: room choice exactly as the spec's "Early pass" (reuse `RoomHops`, `Entrances`; model on `PlaceRitual`). No room → `layout.Objective = null`.
- [ ] **Step 5:** `PlaceRegulators(FloorSpec spec, Random rng, FloorLayout layout)` from `PlaceObjectiveLate`: farthest-point choice by `RoomHops` (first the room farthest from the generator room, then each next the one maximising its least distance to those chosen); lever cell with the helper `PlaceShiftingVaultPuzzle` uses for its levers; fewer than 2 seated → clear the fields, drop their cells from `Reserved`, `layout.Objective = null`.
- [ ] **Step 6:** Add `GeneratorRoom` beside `ShrineRoom` at every exclusion site in the Files list; `FloorSolvability.ObjectiveCells` and its per-kind switch prove the generator's four neighbours include a reachable cell and every regulator is reachable with locks locked.
- [ ] **Step 7:** The new tests pass; `FloorSolvabilityTests` (iterates `Implemented`, about 7 minutes) passes; full suite passes.
- [ ] **Step 8:** Commit: `feat(objectives): the portal generator's room and regulators are generated`.

### Task 3: The generator, the regulators and the controller

Recon: `objectives.md` sections 2–6; `portals-teleport.md` section 1 (silences, pacing).

**Files:**
- Create: `src/Adventure/Core/Objectives/PortalGeneratorRules.cs`, `src/Adventure/Objectives/PortalGeneratorController.cs`, `src/Dungeon/Props/PortalGeneratorProp.cs`
- Modify: `src/Adventure/Core/Objectives/ObjectiveText.cs` (triggers), `Taunts.cs`, `src/Adventure/AdventureDirector.cs` (`OnObjectiveEvent`), `src/Dungeon/DungeonBuilder.cs` (`PlaceObjective` switch, a `SpawnPortalGenerator` helper), `src/Adventure/PortalSpawner.cs` + `src/Adventure/Core/Design/Reinforcements.cs` (pace), `src/Save/Core/SaveDtos.cs`, `src/Net/Core/NetRefs.cs`, `src/Net/NetRefResolver.cs`, `src/Net/ClientWorld.cs` (`OnProp`), `src/Core/DebugTools.cs` (`RunObjectiveTest`)
- Test: `tests/Adventure/PortalGeneratorRulesTests.cs` (new), `tests/Adventure/TauntTests.cs`, `tests/Adventure/BarkTriggerTests.cs`, `tests/Save/SaveRunFieldsTests.cs`, `tests/Net/NetCodecTests.cs`

**Interfaces:**
- Consumes: Task 2's `ObjectiveLayout.Generator`, `GeneratorRoom`, `Regulators`.
- Produces:
  - `ObjectiveTrigger.RegulatorPulled`, `GeneratorBroken`, `PortalJump`, and the same three names in `TauntTrigger` placed directly after the block that mirrors `ObjectiveTrigger` (not at the end: `BarkTriggerTests` pins the last 13). If any wire or save format writes `TauntTrigger` as a number, give the three explicit unused numbers instead and leave every existing number alone; say which in the commit.
  - `static class PortalGeneratorRules { const int Blows = 8; const float Grace = 30f; static float Pace(int holding); static int Holding(int pulledMask, int count); static string Hud(int pulled, int count); }` — `Pace` returns 0.55, 0.70, 0.85, 1.0 for 3, 2, 1, 0 holding (clamped).
  - `ObjectiveStateDto.RegulatorsPulled` (`int?`, bitmask) and `GeneratorBlows` (`int?`).
  - `PortalGeneratorController`: `int Pulled`, `int Count`, `int Holding`, `int BlowsLanded`, `bool Running => !Completed`, `GridPos GeneratorCell`, `bool Strike(Adventurer by)` (false while a regulator holds), `event Action? Changed` (raised on every lever and blow; Task 4 listens), `override void OnLever(int index, bool pulled)`.
  - `PortalGeneratorProp : StaticBody3D, ICombatTarget` with `SetShielded(bool)`, `ShowBroken()`; net ref `NetRefs.Generator` = `"generator"`; prop events `"struck"`, `"unshielded"`, `"broken"`.

- [ ] **Step 1: Failing unit tests.** `PortalGeneratorRulesTests`: the `Pace` table; `Holding(0b101, 3) == 1`; `Hud(1, 3) == "Shut down the portal generator: regulators 1 of 3"`; `Hud(3, 3) == "Break the portal generator"`. `TauntTests.Stock_CoversEveryTrigger_WithCleanTwins` now needs two stock lines for each new trigger and a `FloorEnter` stock line tagged `portalgenerator` (add the kind to that test's kind list by hand, since it is not in `All` yet). `SaveRunFieldsTests`: old JSON reads both new fields as null. `NetCodecTests`: an `ObjectiveStateMsg` with both fields set round-trips.
- [ ] **Step 2:** Run; they fail.
- [ ] **Step 3:** Rules, triggers, stock taunts (the villain mocks the machine and the party's fumbling with it; `GeneratorBroken` is a last word: add it to the urgent list and `HoldSeconds`' wait-forever set, and add the kind to the "ObjectiveDone already spoken" kinds in `OnObjectiveEvent`).
- [ ] **Step 4:** The prop, modelled on `src/Dungeon/Rails/SetPieces/Barricade.cs`: a ring frame about 2.4 m tall on a plinth with an emissive core (green while shielded-and-running, flickering once unshielded, dark and split when broken), all built in code. `ReceiveAttack` returns `Miss` on a client; otherwise calls the controller's `Strike`. A blow while shielded sparks, logs "The regulators still hold it." at most once every 4 s, and does not count.
- [ ] **Step 5:** The controller: `Build` spawns the prop and one `SpawnLever(root, cell, FloorContents.ExtraIndexBase + i, toggle: false, label: "regulator")` per regulator. `OnLever` sets the bit, raises `RegulatorPulled`, unshields at zero holding. The eighth counted blow raises `GeneratorBroken` then `Complete()`. `Capture`/`Restore`/`ApplyNet` carry the two fields and re-apply lever and prop looks. `Hurry()` pulls every regulator and lands 8 blows. A party wipe keeps `Pulled` and `BlowsLanded`.
- [ ] **Step 6:** Portal pace. `PortalSpawner.Silence` gains a clause: a `PortalGeneratorController` that is `Completed` on this floor silences with reason "the generator is broken". While one is `Running`, the grace is `min(grace, PortalGeneratorRules.Grace)` and each interval is multiplied by `Pace(Holding)`. Intensity 0 and `--no-portals` still silence first.
- [ ] **Step 7:** `DungeonBuilder.PlaceObjective` switch case; net ref and `OnProp` cases so a client's blow reaches the server and every client sees the three prop events.
- [ ] **Step 8:** `RunObjectiveTest`: a `case PortalGeneratorController` in step 1 (prop and `Count` levers exist; a blow while shielded leaves `BlowsLanded == 0`; pull two regulators and, when `Count == 3`, capture and restore the floor and assert `Pulled` kept, stairs still locked — Review Focus 1; then `Hurry()`), and in step 2 (`GeneratorBroken` was raised, the prop shows broken, `PortalSpawner.Silence` is true).
- [ ] **Step 9:** Run `--test-objective=portalgenerator`; the log shows the new assertions and `RESULT ok`. Run the other four kinds; unchanged. Full unit suite.
- [ ] **Step 10:** Commit: `feat(objectives): pull the regulators, break the portal generator`.

### Task 4: Wild portals

Recon: `portals-teleport.md` (all of it; "Safest existing functions to reuse" last).

**Files:**
- Create: `src/Adventure/Core/Objectives/WildPortalRules.cs`, `src/Adventure/Objectives/WildPortals.cs`, `src/Core/DebugTools.WildPortals.cs`, `tests/Adventure/WildPortalRulesTests.cs`
- Modify: `src/Adventure/Objectives/PortalGeneratorController.cs` (owns the node), `src/Adventure/PortalSpawner.cs` (`ShowPortal` overload), `src/Net/Core/Protocol.cs`, `src/Net/Core/Messages.cs`, `src/Net/ServerWorld.cs`, `src/Net/ClientWorld.cs`, `src/Core/EventBus.cs`, `src/Core/DebugTools.cs` (flag), `src/Party/Adventurer.cs` only if a follower hook is needed
- Test: `tests/Net/NetCodecTests.cs`

**Interfaces:**
- Consumes: Task 3's controller (`Holding`, `Pulled`, `Changed`, `Running`), `PortalGeneratorRules`.
- Produces:
  - `static class WildPortalRules`: `const float Life = 20f; const float Cooldown = 3f; const float MouthRadius = 0.9f; const float FollowDelay = 0.4f; const int MinFar = 15; const int MinFarSmall = 8;`
    - `static int OpenCount(int holding) => 2 + holding;`
    - `static float Reopen(Random rng)` → 2–5 s.
    - `static bool Safe(FloorLayout layout, GridPos c, Func<GridPos, bool> blocked, IReadOnlySet<GridPos> reachable)` — the spec's "Safe cell" list.
    - `static GridPos? ChooseMouth(FloorLayout layout, GridPos servedHero, IReadOnlyList<GridPos> heroes, IReadOnlyList<GridPos> taken, Func<GridPos, bool> blocked, IReadOnlySet<GridPos> reachable, Random rng)` — 5–16 cells (Manhattan) from `servedHero`, at least 3 from every hero and every `taken`.
    - `static GridPos? ChooseDestination(FloorLayout layout, GridPos mouth, IReadOnlyList<GridPos> taken, int pulled, Func<GridPos, bool> blocked, IReadOnlySet<GridPos> reachable, Random rng)` — room first (the generator room weighted `1 + pulled`, others 1), then a cell; at least `MinFar` from the mouth, falling back once to `MinFarSmall`; at least 4 from every `taken`.
    - `static List<GridPos> FollowerCells(FloorLayout layout, GridPos dest, int count, Func<GridPos, bool> blocked, IReadOnlySet<GridPos> reachable)` — nearest safe cells within 4 of `dest`, never `dest`.
  - `PortalSpawner.ShowPortal(Vector3 at, Color color, float holdSeconds)` returning the `Node3D` (the old one-argument call keeps its look and 4.0 s hold).
  - `MsgKind.WildPortalOpened = 16`, `MsgKind.WildJump = 17`; `WildPortalOpenedEvt(int Id, float X, float Y, float Z, float Seconds)`, `WildJumpEvt(int Member, float FromX, float FromY, float FromZ, float ToX, float ToY, float ToZ)`. `Protocol.Version = 19`, `MessageKindCount = 116`.
  - `WildPortals : Node` with `int OpenNow`, `int Jumps`, `void CollapseAll()`, `void Hurry()` (opens one beside the first human hero at once; tests).
  - Debug flag `--test-wild-portals`.

- [ ] **Step 1: Failing unit tests** in `WildPortalRulesTests` on generated Standard floors (20 seeds) with `blocked = _ => false` and `reachable = layout.Reachable(UpStairs, …)`:
  - `OpenCount`: 5, 4, 3, 2 for 3, 2, 1, 0 holding.
  - `Safe_RefusesEveryUnsafeKind`: a water cell, a reserved cell, a vault cell, a safe-room cell, a cell beside the stairs, a chest spawn, a blocked cell and an unreachable cell are each refused; an open room-centre cell is accepted.
  - `Mouth_KeepsItsDistances` and `Destination_KeepsItsDistances`: every returned cell is `Safe` and meets the distances above (1,000 draws).
  - `Destination_LeansToTheGenerator`: over 2,000 draws the generator room is chosen more often with `pulled = 3` than with `pulled = 0`.
  - `CrampedFloor_GivesNull_NotAThrow` (Review Focus 4): a 3-room layout where no cell is 8 away returns null from `ChooseDestination`.
  - `FollowerCells_AreSafe_Distinct_AndNear`.
  - `NetCodecTests`: both messages round-trip; the pins read 19 and 116 with a history comment.
- [ ] **Step 2:** Run; they fail.
- [ ] **Step 3:** Implement `WildPortalRules`.
- [ ] **Step 4:** `ShowPortal` overload; wild colour `new Color(0.35f, 1f, 0.45f)` with a flicker on the light's energy. Wild portals never call `RaisePortalOpened`.
- [ ] **Step 5:** `WildPortals` (server or solo): keeps `OpenCount(Holding)` portals, each `{ Id, MouthCell, DestCell, Left }`; serves human heroes in turn; each tick checks every human-controlled hero (`ControlKind.LocalHuman` or `Remote`; not downed, seated, fallen, bound, mangled or parked; own cooldown spent) against every mouth (horizontal distance ≤ `MouthRadius`, same level).
  - **Jump:** re-check `Safe(dest)` now; unsafe → the portal closes with a fizzle log "The portal collapses on itself." and nobody moves (Review Focus 3). Otherwise: the remote-player pair or plain `Teleport(Surface(dest) + Up * 0.3f, look: destination room centre)`, `Shake(0.15f, 0.25f)`, cooldown 3 s, `Jumps++`, `Raise(PortalJump)`, a wild-jump event (bus → `WildJumpEvt` on a server), log "The portal spits you out somewhere else."
  - **Followers:** after `FollowDelay`, every `Companion` body whose leader is the jumper (solo: every active companion), not downed or seated, and every NPC escorting that hero, is put on a `FollowerCells` cell. Fewer cells than followers: the rest stay and walk.
  - The portal stays open for its remaining life with the same destination.
  - `CollapseAll()` on `GeneratorBroken`, on a party wipe (and every cooldown cleared — Review Focus 5) and in `_ExitTree`.
- [ ] **Step 6:** Clients: `WildPortalOpenedEvt` → `ShowPortal(at, wild, Seconds)`; `WildJumpEvt` → a `OneShotFx` flash and `Audio.Synth.PlayAt` at both ends; `ObjectiveDoneEvt` for this kind frees any wild portal still showing. Solo does the same effects directly.
- [ ] **Step 7:** `--test-wild-portals` (forces `portalgenerator` on floor 2, standard, lethality 1, quits itself): (a) within 10 s `OpenNow == 5`; (b) `Hurry()`, walk the local hero into the mouth: it lands on the recorded destination, `Safe` there, at least 8 cells away, and every companion is within 5 cells of it 2 s later; (c) standing in a second mouth during the cooldown does not jump; (d) block the destination of a third (`builder.BlockCell`), step in: no move, the portal closed; (e) pull one regulator: `OpenNow` settles at 4; (f) wipe the party: `OpenNow == 0` at once, then portals return and `Pulled` is kept; (g) `controller.Hurry()`: `OpenNow == 0` for 10 s and no reinforcement portal opens. Prints `[wild] RESULT ok|FAIL` with one line per check.
- [ ] **Step 8:** Run it, `--test-objective=portalgenerator`, `--test-stop-trap` (or the siege flow named in `DebugTools.StopTrap.Siege.cs`: its no-portal window still holds), and the full unit suite.
- [ ] **Step 9:** Commit: `feat(objectives): wild portals throw whoever walks in across the floor (protocol 19)`.

### Task 5: Story floor 13

Recon: `floor13-data.md` (all of it).

**Files:**
- Modify: `data/adventures/builtin/campaign.json` (floor 13's entry, `Tiers[2].Beat`, `cast_ulf.Secret`), `data/adventures/builtin/floor_13.json` (rewritten), `scripts/story_script.py` (`GENERATED`), `docs/story/*` (regenerated by the script), `docs/superpowers/specs/2026-11-12-gullet-story-arc.md` (the floor-13 lines)
- Test: `tests/Adventure/TauntTests.cs` (`Generated[13]`), `tests/Adventure/GulletCampaignTests.cs`

**Interfaces:**
- Consumes: the kind id `portalgenerator`; triggers `RegulatorPulled`, `GeneratorBroken`, `PortalJump`.

- [ ] **Step 1: Failing tests:** `Generated[13] = FloorObjectiveKind.PortalGenerator`; new `GulletCampaignTests.Floor13_IsThePortalGenerator`: outline layout `standard`, objective `portalgenerator`; the plan keeps `npc_ulf`, `q_moulds`, and every line whose text is unchanged keeps its `VoiceId`; no taunt on the floor names `jailbreak`.
- [ ] **Step 2:** `campaign.json` floor 13: `"Layout": "standard"`, `"Objective": "portalgenerator"`; `Mood` "cold steel plate, white lamps, shelves of moulds, a green ring humming"; `Story` keeps its sentences and gains the generator as written in the spec's "Story floor 13"; `SpecOverrides` keep their counts except `VaultCount: 1` if the Defend group's chest needs a vault (decide from the generated floor) and whatever `Tune` overrides. Add one sentence to `cast_ulf.Secret` and to the tier beat.
- [ ] **Step 3:** Print the new floor: `--builtin --floor=13 --print-map --quit-after=4` (rooms, roles, hash). Rewrite `floor_13.json` by hand against those rooms: Ulf in a plain hall; the horde in the room with the nest ("the hole behind"); the stair narration and its Fire trap on the exit room; the quest's `ClueRooms` = hall, nest room, exit room; the four collectives re-seated (a Defend group on the generator room in place of the vault if no vault exists); a `RoomEnter` narration for the generator room; a new `IntroLine` only if the old one is false now (then `VoiceId` null). Taunts: `FloorEnter` (Objective `portalgenerator`), `RegulatorPulled`, `PortalJump`, `GeneratorBroken`, plus the existing `Descend`; each new one with a `CleanLine`, no `VoiceId`. Remove the jailbreak taunts and the Jail room.
- [ ] **Step 4:** `--rehash-plans=data/adventures/builtin --quit-after=2`, then the 20-floor load sweep from `docs/development.md` ("Every shipped floor must load with no repair line"): zero lines for every floor, and `git diff --stat` shows no other floor file changed.
- [ ] **Step 5:** `python3 scripts/story_script.py` regenerates `docs/story/`; fix the three floor-13 lines in the story-arc spec.
- [ ] **Step 6:** `StoryRewireTests`, `GulletCampaignTests`, `TauntTests` and the full suite pass; `--builtin --floor=13 --quit-after=20` prints `[builtin] RESULT ok` with the portal-generator controller named in the log; `--test-crevasse=survivor` and `--test-runaway=after` (they descend from 12 into 13) pass.
- [ ] **Step 7:** Commit: `feat(story): floor 13 is the broken portal generator, not a second labyrinth jailbreak`.

### Task 6: The kind joins the deal; planner text; the manual

Recon: `objectives.md` sections 1b, 1c, 5, 7.

**Files:**
- Modify: `src/Dungeon/Generation/FloorObjectives.cs` (`All`), `src/Adventure/Core/Plans/CampaignPlan.cs` (the three `AiDescription` strings), `src/Adventure/Core/Ai/PromptBuilder.cs` (`DefaultRules`, room flag line), `src/Adventure/Core/Menu/FloorMenu.cs` (`MenuRoom.IsGenerator`), `src/Adventure/Core/Validate/PlanValidator.cs` and `src/Adventure/Core/Design/OfflineDesigner.cs` (no horde and no NPC in the generator room; the offline designer does not put them there), `docs/development.md` ("Floor objectives", "The dungeon's master", the `--test-objective` line, a new "Wild portals" part, the protocol history), `scripts/net_test.sh` only if a pinned objective moves
- Test: `tests/Dungeon/FloorObjectiveTests.cs`, `tests/Adventure/ObjectiveDesignTests.cs`, `tests/Adventure/TauntTests.cs`

- [ ] **Step 1:** Add `PortalGenerator` to `All`. Run `FloorObjectiveTests` (`Deal_KeepsItsRules` over 60 seeds: every kind appears), `ObjectiveDesignTests` (zero repairs for the new kind × 8 seeds), `TauntTests`, `FloorSolvabilityTests`. Fix what they show (remove Task 3's hand-added kind in the taunt test).
- [ ] **Step 2:** Prove the story did not move: the Task 1 recording of 20 objectives and hashes still matches for every floor but 13, and floor 13 matches Task 5. `--test-vault-puzzle --no-ai` passes (story plus 150 seeded runs, 3,000 floors solvable).
- [ ] **Step 3:** Planner text and the manual. Full suite.
- [ ] **Step 4:** Commit: `feat(objectives): the portal generator is dealt in New Descent and Daily runs`.

### Task 7: The sweep

- [ ] **Step 1:** Full unit suite; `--smoke`; every `--test-objective=KIND` (five); `--test-wild-portals`; `--test-floors`; `--test-vault-puzzle --no-ai`; the 20-floor load sweep.
- [ ] **Step 2:** `scripts/net_test.sh` (baseline co-op). Then a co-op pass on the generator floor (Review Focus 2): server with `--objective=portalgenerator`, the client takes the stairs to floor 2, pulls a regulator, a second client joins and must see that lever pulled and the HUD line "regulators 1 of N"; the first client walks into a wild portal and both clients agree on its new cell within 1 s. Add it to `NetTestFlow` behind `GENERATOR=1` the way `RIDE=1` is.
- [ ] **Step 3:** Fix what the sweep shows, commit, and write the ledger of every review's Minor findings with a ruling for each.
