# Villager combat: can a villager fight? (Living Legends' Sidekicks and Vanguards)

Lane dev31/ll-combat, 2026-11-29. Asked by Marshall (Living Legends, issue #1): his Sidekicks (7, travel with you) and
Vanguards (5, guard a base) are the game's own survivors (Gunther Galeforth, Hannah Reed, the assistants...), not Kiln
NPC blocks, and they must fight on a dedicated server with clients, in a hosted world and solo.

Client Steam 26430625 (`enshrouded.exe` `5d9ef2f1…`), dedicated server Steam 26430253 (`enshrouded_server.exe`
`f0d824be…`), svn 1287369. RVAs are server RVAs. Sources:
- the server KFC of a lab copy of the SteamCMD install (graphs, skeletons, sequences, arsenals), read with `tools/kfc`
  and the client exe's reflection; the 12,269-template decode of dev32/registry-r2a (`out/registry-r2a/kfc/survey`);
- the program catalog `sigdb/programs/server/f0d824be….json`; capstone on the server exe;
- five lab sessions on Kiln 0.2.0-dev.31.31's own server package (a dedicated server, **no player, no client**) with a
  probe mod: a boot resource patch and the `/creature` console commands.

Tags: **[data]** game files, with counts; **[static]** code or the program catalog; **[rt]** seen in the lab, server
only; **[hyp]** not verified. Nothing here was seen drawn or seen with a player near.

## Short answers

- **A villager can carry the game's own enemy brain and fight with it [rt].** Kiln's existing boot resource patches
  (`copyComponents`) gave a villager template (`Base_NPC_Townfolk`: villager graph, player skeleton) 21 components of
  the Vukah and the player. The world booted. The spawned villager got level scaling (119/119 HP), perception and
  targets, and went into Combat against a Vukah. His own state machine was still there (state Start, as every villager
  without a player). Nothing in the program catalog keeps the two brains apart.
- **He can be attacked and hurt once he has Health and combat colliders [rt].** A Vukah took a level-40 villager from
  3,903 to 2,415 HP in under a minute. A vanilla villager can't be: no Health, and his colliders are only Interaction and
  Steering. The enemy target gather skips a candidate without Health or a Destructible template [static].
- **A villager with the enemy brain who dies is deleted by the game [rt]:** "tracked … (Base_NPC_Townfolk, entity 2022)
  is gone (removed by the game)", 1.6 s after a look that found him dead. For Gunther that would lose him from the world. A death
  guard is not optional.
- **A creature's attack set does not work on a villager body [rt]:** with the Vukah's arsenal he went into Combat and
  never hurt the Vukah (119/119 throughout). The Vukah's sequences name animation states the villager's graph doesn't
  have, and the Scavenger (the human enemy) is on another skeleton too (`c09e1dfc`, 78 joints) [data].
- **The player's own moves are the right attack set [data].** 39 of the 58 villager templates use graph `402df515`
  on the **player's skeleton** `87b29df6` (102 joints): all 10 Townsfolk, the 9 assistants, the fisher, Mei-Yin,
  Loraine, the Alchemist's 8k copies. The player's graph `21319e83` has every combat state on that skeleton (sword and
  shield, greatsword, hammer, dual daggers, unarmed, block, hit, die, stun). The player's sword combo spawns **the same
  impact program (`0c3a7176`) with the same damage config (`0xa1946b32`, 17.5) as the Vukah's swing**, with
  `copyCombatAttributes`/`copyFaction` and no weapon reference. So those sequences can go into a villager's arsenal as
  they are, once his graph has their states.
- **The villager graph needs a merge, as kiln.playeranim does for the player's.** Only 11 of the villager graph's 32
  state ids are in the player's graph (Talk variants, turns, Inspect, Walk/Run ids are missing). So swapping graphs
  breaks his routines. `402df515` belongs to villagers alone, so merging the player's combat machines into it at boot
  changes no template. The 8 crafters (Oswald, Cade, Balthazar, Emily, Athalan, Valory, Elio, the Collector) have
  skeletons of their own and need retargeted clips: a second phase.
- **Saves survive both ways [rt].** A villager saved with the patch loads as a plain villager without it (no AI,
  no Health, FSM Start, no load error). A villager saved without it gets the brain when the patch is back. Per-entity
  combat values (a level of 40) are not saved: Kiln must put them back after a load.
- **Recommendation: route (a), the villager himself fights,** through a boot "combat body" patch of the villager
  templates a mod names, the villager-graph merge, and Kiln switching between his two brains. Death becomes "downed",
  never deletion. Sizes and the API are in sections 5 and 6.

## 1. How a villager's NPC differs from a creature

### 1.1 Components [data]
All 58 villager templates (`ActiveNpcState`) against all 538 enemy-AI templates: the enemy common set has **10**
components the villagers lack: `Enemy01BehaviorState`, `EnemyArsenalReference`, `FleeSensor`, `Health`,
`HitReactionBehavior`, `Level`, `NetworkEnemy`, `NetworkLevel`, `SpawnTime`, `Stamina`. Villagers already have the
movement chassis an enemy brain drives (`PathWalker`, `PathFinder`, `Locomotion`, `SteeringAgent`, `Movement`,
`ActorInput`, `SelectedTargets`, `CombatTargetActor`, `Faction`). The enemy brain's program also needs `Aggro`
(target gather), `ClearPathToTarget`, and for being hit `CombatFlags`, `DamageSusceptibility`, `DamageMod` and Combat
collider shapes. The probe copied 20 of these from the Vukah, plus the player's `ColliderResourceComponent`.

### 1.2 The two brains [static] [rt]
| | Villager | Enemy |
|---|---|---|
| Program | `npc_active_behavior` (worker `0x1f7850`, 18 states, decisions) | `enemy01` (30 states × 33 conditions, arsenal) |
| Off switch | none in the game; Kiln's routines hook already detours the worker per villager | `DynamicEnemy01BehaviorState.enabled +0x498` [rt], or a gate on `Enemy01Entity` (in sigdb) |
| Pause | worker pauses ≥ 150 m from players; stays in Start without one | none by distance; Spawning until ready (Actor bit 50) |
| Home | `ActiveNpcStateSaved.spawnPosition`, saved, the bed's anchor | `DynamicEnemy01BehaviorState.homeZonePosition`, not saved |

- Both programs write `Actor`, `ActorInput`, `DynamicPathWalker`, `DynamicLocomotion`, `DynamicNetworkLocomotion`,
  `SteeringAgent` and the graph input, so only one may act on a step. No program of the catalog has a `without` list
  that keeps them apart: only the two shelter programs skip `ActiveNpcState` [static].
- **enemy01 never writes `ActiveNpcStateSaved`** (its write list, [static]): a fighting villager's home and bed stay as
  they were as long as Kiln moves him with its own teleport, never the game's Reset (`NpcCommandEvent` 0, the cause of
  Marshall's bed loss, issue #6).
- With faction Environment both brains ignored each other, but his enemy brain still roamed (`AI Roaming`) [rt]. So a
  peaceful villager needs the enemy switch off, not just a faction change.
- With the switch off (`creature aiswitch off`) he dropped his target and was still hit [rt].

### 1.3 Faction [data] [static]
Villagers are `Faction Player` (7), on the players' side with AutomatedPlayer and PlayerAlly. Hostile (`0x94a0a0`) is
true against the creature factions, and Friend (`0x94a650`) keeps players and PlayerAlly creatures from fighting him.
No faction change is needed for him to fight. kiln.npcai can give him relations of his own.

### 1.4 Health and taking damage [data] [static] [rt]
- **No Health, NetworkHealth, CombatFlags or DamageSusceptibility on any villager.** Colliders: 6 Interaction and 5
  Steering shapes over 11 modes (Gunther). The Vukah has Combat (10), Solid/BlockCamera (10), Steering, Interaction; the
  player has Combat (9), Solid/BlockCamera (10), Steering (8), Interaction (2).
- **The sight gather** `0x13fdf0`: the candidate's `CurrentTransform` (iterator `+0x148`) must exist, then its `Health`
  (`+0x160`) or a `Destructible` template (`+0x138`), then the hostile test on its `Faction` (`+0x158`, passed to
  `0x13c9e0` → `0x94a0a0`). The slots follow the program's other-read order; Faction is the one the filter takes,
  which fixes the rest [static]. So a vanilla villager is never an enemy's target, which matches play.
- **What Health alone switches on:** every game program that writes Health needs a component of its own besides
  (`FallDamage`, `Oxygen`, `FogResistance`, `BodyHeat`+`PlayerState`, `HealthRecharge`, `EnemyScaling`...), except
  `death`, `health_init` and the hit conclusion [static]. So a villager given Health loses it only to hits and to
  Kiln, unless those components are added too.
- **Death:** `death` `0x89660` marks the actor dead at Health < 1. With the enemy brain the game then removed the
  villager entity [rt]. The pre-death MID (S `0x8971a` / C `0x277a1a`, combat.md) and kiln.combat's hit detour are the
  places to stop it.

### 1.5 Animation set and weapon slots [data]
| Villagers | Graph | Skeleton | Combat states |
|---|---|---|---|
| 39 templates: Townsfolk (10), assistants (9), fisher, Mei-Yin, Loraine, Alchemist 8k ×4, test/base | `402df515`, 269 nodes, used by villagers only | **`87b29df6`, the player's** (102 joints) | none: 32 state ids (idle, walk, run, sit, sleep, talk, greet, inspect, turns, open door, swim idle) |
| Crafters: Blacksmith, Carpenter, Alchemist, Farmer, Hunter, Bard, Barber, Cryptkeeper (+ their 8k copies: 19) | own graph each, 124 nodes | own skeleton each, 103-168 joints, 79-100 joint names shared with the player's; **Carpenter's shares 1** | none |
| Player | `21319e83`, 2,944 nodes | `87b29df6` | all: `SM_Attack_Sword_Shield_FullBody`, `_Greatsword_`, `_Hammer_`, `_Dual_Daggers_`, `_Unarmed_`, `_Staff_`, `_Wand_`, `_Ranged_`, `SM_Block_Locomotion`, `SM_Stun_FullBody`, `Hit_FullBody`, `Die_FullBody`, `SM_Die_Idle_Fullbody`, `Idle_Combat` |
| Scavenger (human enemy) | `89643f29`, 216 nodes | `c09e1dfc`, 78 joints | its own |

- The villager graph's Main machine holds 33 states of the 34 a machine may have: combat machines go in as a nested
  machine (as kiln.playeranim and animcook already do).
- Only 11 of the villager's 32 state ids are in the player's graph. So "use the player's graph" breaks talk, turns,
  inspect and the villager walk/run ids. Merge instead.
- The player-skeleton villagers carry the player's equipment system: `Inventory` (8 slots, `IsNpc`), `SlotSelection`
  (armour, shield, ranged weapon, action item), `RenderEquipment`, `EquipmentCheck`. A held weapon or shield is
  probably an item in those slots [hyp, client check].
- 19 sequences enter the player's sword-and-shield states. Their `SpawnImpact` (sword 01: HandR, box 1.2 × 1.3 × 0.6 m
  checking Combat, 0.217 s in, 0.15 s long) uses impact program `0c3a7176-9336-47a3-ae98-d9433ac5ffbb`, the Vukah
  swing's, with `FloatImpactConfig` `0xa1946b32` = 17.5 and `addWeaponReference false`. Player-ability events
  (`Enable/DisableAbilityEvent`, `ActivateCombatStanceEvent`, `SetActionOportunity`) are in them too; on an NPC they
  are expected to do nothing [hyp].
- **Walk and run (dev.32 lane gaby-villager-run) [data] [static]:** all 39 templates have `ClientLocomotion` with
  `runSpeed` 6.5 and `sprintSpeed` 10.0, in both the client's data (Steam 27234833) and the server's (27235125); their real
  speeds are `Movement`'s (walk 2.3, run 7.5 m/s). The brains' templates: `Enemy_Vukah_Melee` 4.5, the necromancy
  companion skeleton and `Enemy_Scavenger_Melee01` 6.0 (sprint 0). `locomotion_animation`'s state table (client RVA
  `0x155f674`: Walk `0x1a8dbbbb`, Run `0x28689701`, Sprint `0x25369c6d`) gives Run from about `runSpeed` (6.435 m/s for
  6.5, the lane's reading of the code), and none of it while the brain's `currentWalkAnimation` is set: a chasing fighter
  stays in Walk. Graph `402df515` enters Run on one compare of Run's id and has no Sprint state; its Walk and Run are a gender
  `SelectPoseByBool` over two clips each (`Villager_Walk_M/F` 0.900 s, `Villager_Run_M/F` 0.667 s, no root motion, ~2.9 m/s
  upright jog), and it declares no ground-speed input, which the player's graph has (`0x251ea4f4`, written every tick by
  `locomotion_animation` and lerped by `client_animationgraph_input_lerp`). At a villager's 7.5 m/s run speed, unscaled
  `Villager_Run` at 1.0x covers 5.0 m per cycle (2.58x sliding, 1.50 cycles/s, +19/+13 deg lean) next to a sprinting player
  in `Player_Sprint` (0.517 s, 1.93 cycles/s, +44/+37 deg lean, phase-aligned at t = 0). So the body sets `runSpeed` 4.5 and
  the merge wires speed-driven `BlendSpace_1D` nodes on `0x251ea4f4` into both `Main/Walk` (Walk 2.625 m/s at 1.0x -> Run
  4.5 m/s at 1.125x -> Player Sprint 6.75 m/s at 1.0x) and `Main/Run` (Run 4.5 m/s at 1.125x -> Player Sprint 6.75 m/s at
  1.0x), synced across `Main/Walk` <-> `Main/Run` via `syncNodes` (docs/kiln/services/villager-moves.md).

### 1.6 His graph and the enemy brain's motions [data]
Server 27410843: the three brain templates, the sequences they name, villager graph `402df515` and the player's `21319e83`
read with `tools/kfc`. A state's id is the FNV-1a of its GUID. The merge copies the player's `Block_FullBody`,
`Hit_FullBody`, `Stun_FullBody`, `Die_FullBody` and `Idle_Combat_FullBody` with the melee states (`playeranim/villager.cpp`
`kTransplant`).

| Motion | Field | State | In his graph |
|---|---|---|---|
| Sleep | `sleepSetup.sleepAnimation` `ea9acc29` (every brain) | `0x44e4f057` | yes: his own `Sleep` |
| Idle turn | `turnSetup.turn*Sequence` (12 sequences) | `0x108329b9`, `0x06ce1743`, `0xaf4cab42`, `0xc81c7d33` | yes: his own four `Turn_*` |
| Block | `blockingSetup.blockSequence` | `0xeb2a5b2e` | yes: the player's `Block_FullBody`, merged |
| Combat idle | `combatSetup.combatIdleAnimation` `3f4d9c3e` | `0x5d8fed2b` | yes: merged |
| Flee | `fleeSetup.fleeAnimation` `1a892ccd` (companion, Scavenger), `903e834c` (Vukah) | `0x4f93c537`, `0x000f8e2b` | no; `Walk` `0x1a8dbbbb` is |
| Taunt | `tauntSetup.tauntSequence` | `0x2f52ce18` | no |
| Call for help | `callForHelpSequence` | `0x436f1bff` | no |
| Spawn show | `spawnSequence` | `0x3c8b0d84` (companion); `Idle` `0x1490bed7` (Vukah, Scavenger) | companion no, the others yes |

- The Flee state (`0x138c15`) is the only reader of `fleeAnimation`. It reads it through the entity's template slot, so a
  per-entity value counts [static].
- Flee ends by itself: at `maxFleeDuration`, 0.2 s after the last danger, or when the walk arrived, is stuck or stood still
  for 1 s (`0x138a30`). IsFinished then leads to `WaitAfterFlee` (17), whose handler (`0x13ce14`) never raises IsFinished and
  whose row of the transition table ignores TargetSelected. Only death, a hit, a stun, a fall, an attack that controls him or
  an IsFinished from a rule ends it [static].
- The game's own arsenals show both uses. Three of the four that raise WantsToFlee leave the creature cowering there. The
  fourth (`553c27d7`, birds) has rule `8929a7c9` for it: OnEnterState, StateConstrain `WaitAfterFlee`, interval and cooldown
  0, TriggerStateConditionAction IsFinished [data]. Kiln adds the same rule to a villager who can flee. IsFinished leads to
  Idle, and the state change clears the target counter, so TargetSelected is raised again (`0x12ced0`) [static].
- The states that play a sequence (Taunt `0x13631a`, CallForHelp `0x136347`, Block `0x13625b`, Turn `0x13da00`, the spawn show
  `0x13c4e0`) wait while a sequence is playing on him, not for a state of his graph. One that never started, or whose length is
  over, lets them go on. All of their sequences have a fixed length and do not loop. Interact (`0x13cfb0`) waits for the entity it
  spawned [static].
- Combat's feature bit is read only where a state change into Combat is looked up (`0x12e5ac`). Turning it off leaves him in the
  fight he is in. Every state that leads to Combat has other ways out, so none of them holds him [static].
- `DynamicEnemy01BehaviorState.enabledFeatures` is read first: with its bit there, a feature is on. Otherwise its bit in
  `disabledFeatures` turns it off, and without either the template decides (Combat: `0x12e5ac`, `0x12e5bd`, `0x12e5d2`). The
  arsenal's enable and disable actions move the bit between the two masks (`0x121e71`, `0x121259`) [static].
- None of these motions has been seen live on a villager.

### 1.7 A villager without a combat body: what his own brain reads [static]
Server 27410843 (`8fbc801b…`) and its game data. Nothing in this section was run in a game.

- His worker (`npc_active_behavior`) reads `ActiveNpcState`, `NpcState`, `PathWalker` and `MovementColliderConfig`, each through his own
  template slot, so a per-entity value counts. It has no senses, target, health, arsenal or flight.
- DecideTask (`0x1ff3c0`) takes what is asked of him first: scripted flags, sleep, a pending target. Then comes the weighted draw
  (`0x1ff460`-`0x1ff4fb`, picker `0x4a260`) over `decisionSetup`: idle 2, inspect 6, sit 3, roam 1 on all 58 villager templates [data]. The
  action he did last counts 0. With every weight at 0 the picker answers error 0x16 and he stays in DecideTask, standing; commands, sleep,
  talks and water still come first. A neighbour's call is taken only in Idle or Roam.
- `roamingSetup` (shortest distance from where he is, farthest from his spawn place): (2, 10) on 31 templates, (4, 30) on 17, (4, 10) on 8,
  (1.5, 10) and (5, 30) on one each [data].
- The Roam state (`0x200f60`) uses the range saved on him (`ActiveNpcStateSaved` +0x10, when the flag at +0xc is set), else his template's.
  The server writes that range from a player's input: `0x1feb15` sets the flag and `0x1feb50` the value, taken from
  `ClientPlayerInputData.npcInputAction.roamingRange` (+0x1c0) when its `targetNpc` (+0x1bc) is the id of this villager (`0x1feade`). Besides
  it only the reader of saved worlds (`0x717420`, `0x6e41a0`) writes both. The roster's `NpcResource.npcRoamingRange` is not copied into
  them there.
  **A range of 0 ends the state at once** (`0x20108a` to FinishState `0x1fb250`). A GoTo is a Roam too, so with a range of 0 it ends as well.
  After a talk the game puts him in Roam by itself.
- `Faction` is on all 58 templates (`Player`) and is read on others by `impact_simulation`, `movement_collider`, `friend_sensor`, `flee_sensor`
  and `player_target_selector` [data] [static].
- A mod's brain needs no enemy brain: Kiln's movement lease works on any body with the input components. Both it and the worker write the same
  movement, so the worker rests meanwhile ([routines.md](../kiln/services/routines.md)).
- **The movement lease stops his worker by itself.** `SteeringAgent` is in the required write list of `npc_active_behavior`, so the game
  calls the worker only for a villager who has one, and the lease takes it away. [rt server] in a lab of 2026-12-23: a brain whose hold
  counted only the updates the worker was called in lost him two steps after it had him, about four times a second, for as long as leases
  lasted. So while he is driven, whatever wants him has to be seen without the worker (1.9).
- What else writes to him [static], from the server's program list: `npc_socializing` writes his state (`DynamicActiveNpcState`), and
  `npc_behavior` the talk bits (`NpcCommon`); neither needs his `SteeringAgent`. His bed is read only by the worker's own day.

### 1.8 The chase leash [static] [data]
Server 27410843 and client 27410447. Nothing in this section was run in a game.

- enemy01 reads `EnemySettings.maxTargetDistanceToHomeZone` (+0x3c, float32) per entity while it fights (server `0x1353af`-`0x1354f0`,
  client `0x377d2f`): the straight distance from the target to `homeZonePosition`. Without the component, or with 0, there is no limit.
- With the target outside, the inside flag (dynamic state +0x151) goes off and combat goes to its sub-state `TargetOutsideLeash` (16)
  for 15 to 20 s, unless it is in the middle of an attack. Nothing in 16 attacks, and the flag is one of the attack choice's conditions, so
  no attack starts from where he stands either. He strolls around home meanwhile (`0x12bba9`) and fights on when the target is inside again
  (`0x1368e9`). His target stays set the whole time: the game neither drops it nor picks another for this reason. That is why Kiln's
  `Hold` adds its own part (VillagerFights.Leash.cs).
- `homeZoneSetup.radius` is another thing: where the walk home ends. It limits no chase.
- **The first step writes over two things, once.** Entering Start, enemy01 copies `EnemySettings`' two feature masks over its own when the
  creature has that component (`0x1258d6`, client `0x368256`); entering Spawning, it makes the place it stands its home (`0x13c781`). On a
  villager the first step comes only after an order turned `Combat` on, so an empty component alone would turn it off again. Kiln puts its
  layers back at the first Pre after that step.
- The game's own use [data]: 544 of 552 enemy templates have `homeZoneSetup.radius` 10. 108 templates carry `EnemySettings`, all of them
  spawners, all with leash 0. 58 of the 4,249 placed spawn points set one, 20 to 200 m.

### 1.9 What wakes a villager's worker [static]
Server 27410843.

- Reset and GoTo reach him only through the event list in the worker's context; nothing but the worker takes them. While Kiln rests it for
  a mod's brain, Kiln therefore looks into that list before each update and runs the whole worker when a command for him is there, or when the
  list does not look as expected ([routines.md](../kiln/services/routines.md); `sigdb/capabilities/routines.json`, `routines.rest_worker`).
- Calling the game's own command function (`routines/ProcessCommands`) by itself is no way to do it: the worker seeds its random numbers from
  the entity id and the frame first, so on its own it would draw from a generator that was never set.
- A talk is read from his interaction state (turning, greeting, playing a sequence), which the worker also ends.
- **While a brain drives him the worker isn't called** (1.7), and a command is an event that is gone after its step. Kiln's own program
  `kiln_routines_commands` reads `NpcCommandEvent` in those steps. The worker takes only the first command for a villager in an update, and
  in Start only a Reset, so Kiln keeps the first of each step and hands the kept ones to `ProcessCommands` one an update.

## 2. The lab proof (server only, no player, readiness forced)

Kiln 0.2.0-dev.31.31's server package, a fresh world, one lab at a time. The probe mod is a boot resource patch on
`Base_NPC_Townfolk` (`8f86c68d-…`, not in the roster, so it lives without an unlock): `copyComponents` of
`Enemy01BehaviorState`, `EnemyArsenalReference`, `Aggro`, `HitReactionBehavior`, `FleeSensor`, `Health`,
`NetworkHealth`, `Stamina`, `NetworkStamina`, `NetworkEnemy`, `Level`, `NetworkLevel`, `CombatFlags`,
`DamageSusceptibility`, `DamageMod`, `ClearPathToTarget`, `EnemyScaling`, `Strength`, `Dexterity`, `Intelligence` from
`Enemy_Vukah_Melee` and `ColliderResourceComponent` from `1_Player`. Plus three lines of C# that register
`/creature`. Evidence: `/mnt/Dongus/kiln-wave/dev31/out/ll-combat/lab2..lab5/` (drive.log, kiln.log, server.log).

```
boot: resource patch ll-combat-probe/villager-fighter: keen::ecs::TemplateResource 8f86c68d-…: 21 component(s) copied
spawned Base_NPC_Townfolk as 2022 / Enemy_Vukah_Melee as 2023
2022 Base_NPC_Townfolk (Villager): level 1/105, health 119/119, faction Player | AI Spawning, target 2023
2023 Enemy_Vukah_Melee (Enemy): level 1/105, health 119/119, faction Vukah   | AI Spawning, target 2022
-- ready forced on both, 8 s:
2022 … health 0/119 | AI Dead … dead                                         2023 … AI Combat
kiln.spawn: tracked #1 (Base_NPC_Townfolk, entity 2022) is gone (removed by the game)
-- lab 3: level 40, faction Environment, ready:
villager 2022 (0x0045d8ec) Start   |   2022 … health 3903/3903, faction Environment | AI Roaming, target 0;  2023 AI Roaming, target 0
-- faction Player, 15 s, 31 s:  2022 AI Combat, target 2023, health 3423, 3135;   2023 AI Combat, target 2022, health 119/119
-- aiswitch off, 10 s:          2022 AI off, target 0, health 2847 (still hit)
-- aiswitch on, 12 s:           2022 AI Combat, target 2023, health 2415;  villager 2022 … Start
-- lab 4, the save loaded without the patch:  1025 Base_NPC_Townfolk (Villager): level 0/0, health 0/0, no AI;  villager 1025 … Start
-- lab 5, the same save with the patch again: 1025 … level 1/105, health 119/119, AI Spawning;  villager 1025 … Start
```
What this does not show: a player near (the villager worker was paused, so the two brains never both moved him), any
walking, any client, a merged graph, the player's moves on a villager, a hosted world.

## 3. The routes

| | (a) The villager fights | (b) A stand-in fighter | (c) Can be hit, doesn't fight | (d1) Kiln's own brain on the villager |
|---|---|---|---|---|
| How | Boot patch: combat body + enemy brain on the named villager templates; villager-graph merge; Kiln switches brains | A Kiln creature (enemy chassis, his CharacterSetup look, player graph, player moves) replaces him while he fights; he is parked | (a)'s body without the brain; creatures guard him | Worker skipped; Kiln C# perceives, walks (broker), plays player-move sequences; Health/hitbox optional |
| Feasible | **yes** [rt server] | yes [hyp]: pets machinery fits | yes [rt server] | yes [hyp] |
| Fights like | the game's enemies (aggro, threat, block, hit reactions) | the same | doesn't | what Kiln writes |
| Clients | `mod` (graph, template patch) | `mod` (new template) | `mod` | `mod` (graph) |
| Dedicated + clients | server-authoritative; same patch on every client at boot; join check by resource hash | stand-in replicated as a creature | as (a) | as (a) |
| Hosted, solo | one process, one patch (template memory is shared); hooks at client RVAs (routines, creatures already have both) | same | same | same |
| Save | the entity is the vanilla one; patch on/off both load [rt]; combat values re-applied | stand-in never saved; **the parked villager is the risk**: a crash or uninstall leaves him wherever he was parked | as (a) | nothing new saved |
| Beds, home | untouched: enemy01 never writes home [static]; Kiln never uses Reset | parked without Reset: untouched | untouched | untouched |
| Routines, sleep | suspended while he fights (worker skipped), resumed after; fixes "a follower isn't woken" while he is a fighter | suspended while parked | unchanged | suspended while he fights |
| Quests, dialogue, roster | same entity, NpcId and dialogue: all keep working, even mid-fight [hyp: a talk mid-fight plays his dialogue sequence over the fight] | split: "talk to Gunther" can't be done while the stand-in is out; two Gunthers if anyone is at home | unchanged | unchanged |
| Cost | M-L | L | S on top of (a) | L (a combat AI written in Kiln) |
| Risk | dual brain; deletion at death [rt]; a vanilla template change | identity split, parking, uninstall | death handling as (a) | quality; enemies won't fight back without Health |

(d) also covers:
- **(d2) companions now.** A Sidekick's or Vanguard's own fighting creatures: `Creatures.Spawn` with faction PlayerAlly
  and `CreatureCommands.Guard(villager)`. This works on 31.31 with no Kiln change, but the villager himself doesn't
  fight (and can't be hurt).
- **(d3) per-entity runtime adds.** `queue_add` can add Health and the other dynamic components to one live villager,
  and replication carries a component set's added/removed entries (dev.28 chapter 11). It can't add template
  components (the enemy brain, colliders), so it is only (c) with a hitbox child entity: more parts, less game.

**Why not (b):** it brings the game's AI and dev.32's pet machinery, but Marshall's Sidekicks talk, have quests and
lines. A double breaks all of that, and the parked original is the worst place for an uninstall or a crash to leave a
survivor. dev.32 pets also refuse villager creatures (`CreatureUnsupported`) and are records per character, while a
survivor belongs to the world.

## 4. Recommendation: (a), the villager himself fights

1. **Boot: a combat body for the villagers a mod names** (Kiln's resource patches as the probe used them, built by a
   typed block): enemy brain components from a Kiln tuning premade (a companion's, with roaming, investigate, flee,
   alarm and the "guard me" interaction off), `Health`/`NetworkHealth`/`Level`/`NetworkLevel`/`Stamina`/`CombatFlags`/
   `DamageSusceptibility`/`DamageMod`, Combat and Solid shapes added beside his own Interaction and Steering shapes,
   the player's `HitReactionBehavior`, and client `HealthBar`. No `EnemyScaling` (Kiln sets health and level), no
   loot, no XP source, no fall/oxygen components.
2. **Boot: the villager-graph merge** (kiln.playeranim's merge pointed at `402df515`): the player's melee machines,
   block, hit overlay, stun, die and combat idle, nested under the villager's Main machine. Villager states stay
   byte for byte, and the merge fails closed as playeranim does.
3. **Tick: two brains, one switch.** Civilian: enemy gate off from his first step (creation and load), villager worker
   on, his colliders not hittable and not a target unless the mod says so (kiln.npcai's sense filter and kiln.combat's
   hit detour). Fighting: worker skipped (kiln.routines' hook), enemy gate on, the order applied: Kiln.Creatures'
   `Guarding` keeper for an escort (follow, defend, assist, catch-up by Kiln teleport, never Reset), a home zone and
   leash for a post, `PreferTarget` for an attack. Back to civilian: gate off, worker on, nothing moved but him.
4. **Never deleted:** lethal hits clamp at 1 HP (kiln.combat's hit detour; the pre-death MID as a backstop) and he
   becomes **Downed**. The mod chooses the outcome; Kiln's default is: down for 20 s at 1 HP, then up at a quarter of
   his health, as a civilian, walking home.
5. **His attacks are the player's moves:** an arsenal per style from the player's own sequences (sword and shield first,
   then greatsword, hammer, dual daggers, unarmed). Per villager by Kiln's per-entity arsenal (`cr.Arsenal`, [rt] in
   creatures.md 11).
6. **Phase 2:** the 8 crafter bodies, by retargeting the same clips to their skeletons (animcook; Carpenter needs a
   joint map). **Phase 3:** bows and staffs (projectiles).

### NPC block clones

The knowledge collector indexes the winning game-body NPC blocks by mod and original key, including code exports.
The patches collector consumes that index on the same boot attempt. It checks the source against the 39 templates,
checks the death guard, and prepares a separate copy of the same combat patch for each requested clone. A patched
original supplies the body directly. This avoids merging the player's colliders twice.

At resource start, the assets callback snapshots the player and brain donors before writing game patches.
The quest compiler then passes its served base snapshot and resolved GUID to kiln.content. For a clone with its
own patch, the private helper checks the source GUID and guard again and edits a copy. Only the quest pack publishes
the new GUID. Refusing or withdrawing the pack leaves the source untouched. This path has host coverage with
synthetic resources. Fighting and animation on a live NPC block remain unverified.

## 5. Draft API (not built; lanes add it to PublicAPI.Unshipped.txt)

```csharp
// Boot (a mod with "boot": true, "side": "both", "clients": "mod"): which villagers can fight in this start.
public sealed record VillagerCombatBlock                                  // blocks/*.json "villagerCombat": { "<name>": { … } }
{
    public IReadOnlyList<string> Villagers { get; init; } = [];          // creatures registry ids ("game:townsfolk_male_villager_01_gunthergaleforth"),
                                                                         // or Kiln NPC blocks ("<mod>:<name>")
    public IReadOnlyList<VillagerFightStyle> Styles { get; init; } = [VillagerFightStyle.SwordAndShield];  // moves merged into his graph
    public string Brain { get; init; } = "companion";                    // tuning premade (AIs.*): aggro, distances, blocking
}
public enum VillagerFightStyle { Unarmed, SwordAndShield, Greatsword, Hammer, DualDaggers }   // ranged and magic later

[ServerOnly, TickThreadOnly]
public static class VillagerCombat
{
    public static bool Available { get; }                                // capability villagers.combat
    public static bool CanFight(Villager villager);                      // his template got a combat body in this start
    public static VillagerCombatSnapshot? Get(Villager villager);
    public static IReadOnlyList<VillagerCombatSnapshot> Fighting { get; }
    public static VillagerCombatResult Fight(Villager villager, VillagerFightOrder order, VillagerFightOptions? options = null);
    public static VillagerCombatResult Order(Villager villager, VillagerFightOrder order);   // a new order while he fights
    public static VillagerCombatResult Stand(Villager villager);         // back to civilian; his routine resumes; home untouched
}

public abstract record VillagerFightOrder
{
    public sealed record Escort(EntityId Player, double Distance = 4, double CatchUp = 40) : VillagerFightOrder; // a Sidekick
    public sealed record Hold(WorldPosition Post, double Radius = 15, double Leash = 30) : VillagerFightOrder;   // a Vanguard
    public sealed record Watch(WorldPosition Post, double AlertRadius = 25, TimeSpan CalmAfter = default)        // civilian until
        : VillagerFightOrder;                                                                                    // a hostile comes near
    public sealed record Attack(EntityId Target) : VillagerFightOrder;
}

public sealed record VillagerFightOptions
{
    public VillagerFightStyle Style { get; init; } = VillagerFightStyle.SwordAndShield;  // one his block merged
    public int? Level { get; init; }                                     // null: the escorted player's level, else 1
    public double HealthFactor { get; init; } = 1, DamageFactor { get; init; } = 1;
    public bool Targetable { get; init; } = true;                        // enemies may attack him while he fights
    public VillagerDownedPolicy Downed { get; init; } = VillagerDownedPolicy.Default;   // 20 s at 1 HP, up at 25 %, walks home
}

public enum VillagerCombatMode { Civilian, Fighting, Downed }
public sealed record VillagerCombatSnapshot(Villager Villager, VillagerCombatMode Mode, VillagerFightOrder? Order,
    EntityId Target, float Health, float MaxHealth, int Level, VillagerFightStyle Style, ModInfo? Owner);
public sealed record VillagerCombatResult(bool Ok, VillagerCombatRefusal Refusal, string Reason);
public enum VillagerCombatRefusal { None, NotCombatReady, Busy, PlayerOffline, Downed, OrderedByAnotherMod, Unavailable, Other }

// Events (server tick, after the change): VillagerCombatChangedEvent (from, to, reason: order, stand, downed, owner left,
// mod unloaded), VillagerDowningEvent (the mod picks Recover / GoHome / Stay down, per villager), VillagerRecoveredEvent.
// Hits and kills by and on him are kiln.combat's damage and death events, with him as attacker or victim.
```

- **Capabilities:** `villagers.combat` (body patch, switch, guard; off when any of kiln.routines' worker hook,
  kiln.creatures' gate or kiln.combat's hit detour is off), `anim.villager_states` (the merge; `Styles` refused when
  off). Both reported before mods load, so a manifest can require them.
- **Safe defaults (mechanism, not policy):** Kiln never makes a villager fight by itself (a `Watch` is the mod's
  order). He never hits players or PlayerAlly creatures, never dies, and is never a target while civilian. An escort
  whose player leaves ends in `Stand`. A mod that unloads gets its fighters stood down. One owner per villager: another
  mod's order is `OrderedByAnotherMod`.
- **What Marshall writes:** `VillagerCombat.Fight(v, new VillagerFightOrder.Escort(player))` when a Sidekick joins
  (instead of `Follow`), `Watch(post)` for each Vanguard, `Stand(v)` when they go home.

## 6. Size

Phase 1, the 39 player-skeleton villagers with melee styles, as lanes (agent hours, run in parallel):

| Lane | Work | Estimate |
|---|---|---|
| villager-anim | kiln.playeranim's merge on `402df515`: the player's melee, block, hit, stun, die machines nested; host tests byte for byte | 5-6 h |
| combat-body | `VillagerCombatBlock` → resource patches; the companion tuning premade; collider union; client HealthBar | 4-5 h |
| brains | native: worker skip in kiln.routines, enemy gate from the first step, mode switches without Reset, both exes | 5-6 h |
| guard | lethal-hit clamp, Downed and its default, civilian sense filter and hit rule | 4 h |
| api | `VillagerCombat`, orders on `Guarding`, events, TestKit fake, docs, release notes, the NpcCompiler `combat` key | 5-6 h |
| moves | arsenals per style from the player's sequences (kiln.content arsenals) | 2-3 h |
| lab gate | server labs: switch, guard, save both ways, merge hash | 2 h |

About 27-32 agent hours. My best guess is a day of parallel lanes, then the owner's in-game check (hosted, and a client
joined to a lab). What could make it slip: the merged graph looking wrong in the client, or the two brains fighting
once a player is near. Phase 2 (the 8 crafters) adds about half a day of lanes. Phase 3 (ranged) is about the same.

## 7. Risks and what only a game can show

1. **Deletion at death [rt].** The guard must be on before any combat-bodied villager can be hit, and the boot patch
   must not be published when the guard's hooks don't resolve (fail closed: such a start keeps vanilla villagers).
2. **Two brains with a player near:** unseen (the lab's worker was paused). Every step needs exactly one brain,
   including the first after a load (lab 5: the loaded villager came up in Spawning with the brain on).
3. **A vanilla template change for every world on that server:** only the villagers a mod names. Every client
   needs the same patch and graph (`clients: mod`, already true for Living Legends' chapters); Kiln's join check must
   cover the template and the villager graph.
4. **Presentation:** combat states on a CharacterSetup body, the gender variants (the player graph has gender mapping,
   the villager graph doesn't), hit flinches through the player's overlay, the health bar, a held weapon: all client
   checks.
5. **Values not saved [rt]:** level and health factor come back from Kiln's world data after a load.
6. **Quests mid-fight:** a talk during a fight, quest queries on a villager far from home (shelter, happiness) [hyp].
7. **Multiplayer orders:** two players and one survivor. Kiln keeps one owner mod and one order. Who may give it is
   the mod's rule.
8. **Game updates:** two hooks Kiln already has (worker, enemy gate), the hit detour, the merge (fails closed).

**Client checklist (owner, real game):** C1 hosted world: Gunther escorts you, fights a Vukah with sword moves, flinches,
goes down at 1 HP and gets up, walks home after `Stand`, keeps his bed. C2 the same with a second player joined to a
lab. C3 a Vanguard on `Watch` at a base: calm, then fights when Vukahs come, then calm again; talk to him after. C4 a
female villager's moves. C5 the save with the mod, then without it.

## 8. Reproduce

Scripts in `/mnt/Dongus/kiln-wave/dev31/out/ll-combat/scripts` (not in the repo): `index.py` (component index of the
template decode), `graphs.py` (every graph's skeleton and state ids), `skel.py` (joint-name overlap), `seqs.py` (the
sequences entering the player's sword states), `dis.py` (capstone), `drive*.py` and `labrun.sh` (the labs, run under
`dev31/tools/lab`). The probe mod is in `out/ll-combat/probe/ll-combat-probe` (boot patch) and
`out/ll-combat/probe-src` (the C# that registers `/creature` and reads a villager's state). The labs ran Kiln
0.2.0-dev.31.31's server package (`release-3131/…/kiln-server-0.2.0-dev.31.31.zip`), policy any, the force-ready
switch, a fresh world, spawn at (3845, 900, 1463).
