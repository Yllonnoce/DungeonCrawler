# The broken portal generator (floor 13) — design

Date: 2026-12-11. Branch: `feature/portal-generator`. Owner request: "Build 1 and 3".

## Why

The owner finds story floor 13 ("The Mould Room") tedious "once it has been done once before". The survey shows why:
it is a labyrinth **and**, because its outline leaves `Objective` null, the seed's deal gives it a jailbreak. Floor 2 is
a labyrinth jailbreak and floor 12 is a jailbreak, so floor 13 repeats both. The owner proposed a broken portal
generator that throws portals to random spots on the level, and chose two of the four ideas offered:

1. **Wild shortcuts on a walkable floor.** Ordinary rooms and corridors; portals flicker open and drop whoever steps in
   somewhere else on the floor. Walking always works; the portal is a gamble.
3. **Shut the generator down.** The machine sits in a room of its own and is the floor's objective: pull the regulators
   in outlying rooms, then break it.

## Goals

- A fifth floor objective kind, `PortalGenerator` (id `portalgenerator`), playable solo and in co-op, saved and loaded.
- Wild portals that make each run of the floor play differently.
- Story floor 13 becomes a standard-layout portal-generator floor, keeping the mould story and its recorded lines.
- New Descent and Daily runs can be dealt the new objective.

## Non-goals

- Enemies using wild portals, loot falling out of them (idea 4). Not asked for.
- Floor 8 (the other late labyrinth) and the late-tier labyrinth weights in the random deal. Not asked for.
- Voice recording for new lines (paid; the owner decides). New lines ship as subtitles with no `VoiceId`.
- Installers, server release, merge to main, push. The owner asks for those.

## Anti-goals

- A floor nobody can finish: the stairs must always be openable, and a wild portal must never put anyone somewhere they
  cannot walk out of.
- Any change to what existing shipped floors generate, other than floor 13.
- A portal that moves a player who did not walk into it.

## Approaches considered

- **A. Wild portals as the objective's own furniture (chosen).** One new objective kind owns the generator, the
  regulators and the wild portals. Everything lives and dies with the objective controller, so floors without the
  objective are untouched byte for byte.
- **B. Wild portals as a floor hazard (`HazardPlacement`) plus a separate objective.** Lets wild portals appear on other
  floors later, but two systems must agree about one machine, and hazards have their own deal and settings.
- **C. A new layout kind ("portal floor").** Rejected: the owner picked the walkable floor; the shape is not the point.

## Rulings (mine; the owner left these open)

1. **Who goes through.** A wild portal takes the human player who walks into it, and the companions, bots and escorting
   NPCs that follow that player (they arrive beside them a moment later). Other human players are not pulled; the portal
   keeps one destination for its whole life, so they can follow through if they want. In co-op the party can therefore
   split, but only by choice.
2. Companions and bots never trigger a wild portal themselves. Enemies never use one.
3. The kind joins `FloorObjectives.All`, so the deal changes for every seed. Shipped story floors are first pinned to
   their present objectives by name so that nothing but floor 13 moves. `Protocol.Version` goes 18 → 19.
4. Floor 13 keeps its title, clue (`clue_moulds`), Ulf, the quest `q_moulds` and every recorded line whose text is
   unchanged. The generator is one more thing cast from Ulf's moulds.
5. Regulators: three (two when the floor cannot seat three; fewer than two and the floor plays as an ordinary one).
6. The generator is broken with weapons (several blows), and takes no harm while a regulator still holds.

## The objective

**Generation** (engine-free, `src/Dungeon/Generation`):

- Compatible with every layout except Labyrinth. `LocksStairs` is true. `Tune` raises `MinRooms` to at least 6.
- Early pass: the generator room is a room at least 5×5 that is not the start, exit, arena, a vault, the safe room, a
  cellar or a ledge room; prefer two or more entrances, two or more room-hops from the start, then the largest. The
  generator stands on its centre cell (reserved). The room is kept clear of structures, water, pits, nests, spike beds,
  drifts, the fortune shrine and the safe room, the same way the ritual's shrine room is.
- Late pass: one regulator lever in each of up to three other rooms, spread as far apart by room-hops as possible; never
  the start room, a vault, the safe room, a secret room or a cellar. Lever cells are reserved and stand beside a wall,
  using the helper the puzzle levers use.
- When it does not fit, `layout.Objective = null` and the floor is ordinary. Floors with `Objective == None` stay
  byte-identical (`NoObjective_GeneratesExactlyAsBefore`).
- `FloorSolvability` proves the generator and every regulator can be reached from the up stairs with hidden passages
  shut and every lock still locked.

**Play** (`PortalGeneratorController : ObjectiveController`):

- HUD: "Shut down the portal generator: regulators N of M", then "Break the portal generator".
- Each regulator is an objective lever (`ExtraIndexBase + i`, not a toggle). Pulling one raises `RegulatorPulled`.
- The generator is a solid prop and a combat target modelled on `Barricade`. While any regulator holds, a blow does
  nothing but spark and log "The regulators still hold it." With all pulled it takes 8 blows, then breaks: raises
  `GeneratorBroken` (the villain's last word), every wild portal collapses, reinforcement portals stand down for the
  floor, the stairs unlock.
- Enemy reinforcement portals come faster while it runs: grace 30 s, and the wait between portals is multiplied by
  0.55 / 0.70 / 0.85 / 1.0 with 3 / 2 / 1 / 0 regulators holding. The Reinforcements setting at 0 and `--no-portals`
  still silence them.
- Saved in `ObjectiveStateDto` as new nullable fields (`RegulatorsPulled` bitmask, `GeneratorBlows`); no save version
  bump. The same DTO carries state to co-op clients (on join and every 2 s). Wild portals are not saved.
- `Hurry()` (tests): pulls every regulator and breaks the generator.

## Wild portals

Rules are engine-free (`WildPortalRules`, with xUnit tests); the runtime node belongs to the controller and runs on the
server or solo only. Clients are told.

- **How many:** 2 + (regulators still holding) open at once; a closed one is replaced after 2–5 s. Each lives 20 s.
- **Where they open:** a safe cell 5–16 cells from a human hero (players are served in turn) and at least 3 cells from
  every hero and every other wild portal.
- **Where they lead:** fixed when the portal opens. A safe cell at least 15 cells from the entrance (8 when the floor is
  small), at least 4 cells from every other portal mouth and destination. A room is chosen first, then a cell in it; the
  generator's room counts (1 + regulators pulled) times, so pulling regulators steadies the portals toward the machine.
- **Safe cell:** `Cell.Floor` on the main layer, reachable from the up stairs with doors as they stand; not water,
  reserved, a ledge, a ramp end, a bridge, chasm or rail cell; not in a vault, the safe room or the boss arena; not a
  chest, trap, key or breakable spawn; not blocked by a prop or closed door; not within 2 cells of either staircase.
- **Stepping in:** a human-controlled hero (local or remote), not downed, seated, fallen, bound or parked, within 0.9 m
  of the mouth on the same level. They are moved at once, face the destination room's centre, get a short shake, a
  sound, a flash at both ends and the log line "The portal spits you out somewhere else." Each hero then ignores wild
  portals for 3 s. Followers (ruling 1) are set down on nearby safe cells 0.4 s later.
- **Co-op:** a remote player is moved with the established pair `Shove` (ForcePose + pose guard) then `Teleport`.
- **Look:** the reinforcement portal's ring, recoloured sickly green and flickering, so it never reads as an enemy
  portal. `ShowPortal` gains a colour and a hold time; wild portals do **not** raise `PortalOpened` (the floor-12 siege
  test counts those).
- **Messages:** two new kinds in the free numbers 16–19: a wild portal opened (id, position, seconds) and a wild jump
  (member, from, to) for the flash and sound. `MessageKindCount` 114 → 116.
- The villain taunts a jump (`PortalJump`), under the usual cooldowns.

## Story floor 13

- `campaign.json`: every floor's `Objective` is written out by name as it generates today (`none` included); floor 13
  becomes `Layout: standard`, `Objective: portalgenerator`. `--rehash-plans` must show that only floor 13 moved.
- Floor 13's `Story`, `Mood` and tier text gain the generator: among the things cast from Ulf's moulds is the frame of
  the Herald's door-engine, the machine his reinforcements have come through all along, and it has run wild since the
  Casting Hall was wrecked. The mould beats, the clue and the flags are unchanged.
- `floor_13.json` is rewritten by hand against the new layout's rooms: Ulf's hall, the nest room behind it ("the hole
  behind"), the exit room ("by the stair") keep their meaning so the recorded lines stay true. The jail room and the
  jailbreak taunts go; portal-generator taunts (FloorEnter, RegulatorPulled, GeneratorBroken, each with a clean twin)
  and an intro and narration for the generator room come in unvoiced. The floor must load with no "repaired",
  "dropped", "demoted" or "adapted" line.
- `TauntTests.Generated`, `scripts/story_script.py` and the generated story docs follow.

## Tests and proof

- xUnit: a `PortalGeneratorFloorTests` (rooms, regulators, reservation, fallback), `WildPortalRulesTests`, the deal,
  solvability and design sweeps (automatic through `All` / `Implemented`), taunt stock, save and net round trips, the
  protocol pins.
- In game: `--test-objective=portalgenerator` (built props, hurry, completion, save round trip) and a new
  `--test-wild-portals` (a portal opens, a hero walked into it lands on a safe cell far away, followers arrive, the
  cooldown holds, breaking the generator closes them all).
- Sweep: full xUnit suite, `--test-vault-puzzle --no-ai`, the 20-floor load sweep, `scripts/net_test.sh`, `--smoke`.

## Left to the builder

Mesh and particle detail of the generator and regulators, exact taunt and narration wording (within the story tests'
banned words and the 220-character limit), and the numeric serialisation safety of the two new trigger names.
