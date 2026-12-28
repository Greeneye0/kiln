# Player state and actions: what the game keeps, and where

Server Steam build 26430253 / client 26430625 (svn 1287369). RVAs are server RVAs unless marked. Sources: the game's reflection read offline with `tools/kfc`, the 652 server and 861 client ECS program descriptors, Ghidra headless decompiles, decoded game data (2,157 sequences, 4,268 items), and a lab with spawned `1_Player` characters and no client. Usage: `docs/kiln/services/player-state.md`. Every state: `docs/kiln/modding/player-states.md`.

Tags: **[refl]** game reflection, **[dis]** decompile or disassembly, **[data]** game resources, **[rt]** seen in the lab, **[hyp]** not proven.

## Short answers
- **The server simulates the player.** `player_control`, `player_control_action_sequence`, `locomotion_state`, `locomotion_execution`, `actor_*` all run in the server world for real players, from replicated `PlayerInput`. So actor state, locomotion and sequences on a dedicated server are the server's own, not a copy of the client's. The client predicts the same programs in its prediction world, except those with flag `0x10` (host only). **[dis]**
- **Nearly every state is a bit or a value of a reflected enum.** Nothing needs a hook to read: `Actor.currentState` (63 bits), `DynamicLocomotion.state` (12 values) and 19 more fields. Table below. **[refl]**
- **Almost every action is an action sequence.** Attacks, casts, jumps, dodges, gliding, grappling, eating, drinking, interacting, emotes, hit reactions, death and respawn all run through `Actor.currentAction`. One poll of `Actor.sequenceRuntimeId` sees them all. **[dis] [data]**
- **Eating is `actor_apply_buff` handling an `ApplyBuffEvent` with `consume`.** No event, function or program is specific to eating. `ItemActionType.Consume` has no handler at all, and `ConsumeItemEvent` is reflected but nothing sends or reads it. **[dis]**
- **A running sequence can be stopped from Pre** with the game's own reset, what it does to a sequence whose keep-alive failed. That is the generic cancel. **[dis] [rt]**

## Where each state lives **[refl]**

| Source | Field | Enum | Kind | Written by |
|---|---|---|---|---|
| Actor flags | `Actor.currentState` +0xBF8, effective with `currentAction.playbackContext.setStateMask` / `unsetStateMask` | `keen::actor::StateFlag` | 63 bits | many programs and every sequence's `SetStateEvent`, table below |
| Locomotion | `DynamicLocomotion.state` +0x59 (`previousState` +0x5A) | `keen::ecs::LocomotionState` | 12 values | `locomotion_state` `0x1e0240`, from the flags |
| Player flags | `PlayerState.playerStateMask` +0x34 | `keen::ecs::PlayerFlags` | 25 bits | `player_control`, `player_control_action_sequence`, `player_sprint`, `player_ui_control` |
| Motion flags | `DynamicLocomotion.flags` +0xF8 | `keen::ecs::LocomotionFlags` | 9 bits | locomotion programs |
| Client UI flags | `PlayerInput.fromClient.mask` | `keen::ecs::ClientPlayerFlags` | 9 bits | the client: replicated input |
| Abilities | `Actor.currentAbilityMask` +0xC00 | `keen::actor::AbilityFlag` | 29 bits | `EnableAbilityEvent` / `DisableAbilityEvent` of sequences |
| Inputs held | `PlayerInput.fromClient.digitalInput` | `keen::ecs::PlayerInputType` | 56 bits | the client: replicated input |
| Movement stick | `PlayerInput.fromClient.movementStick` (PlayerInput +0x2C0, float2: x right, y forward, W +1 / S -1) | - | analog | the client: replicated input; copied to `ActorInput.desiredLocalMoveInput` +0x18C as (x, 0, y) (docs/re/rules.md 7) |
| Action | `Actor.currentAction.triggerContext.triggerType` | `keen::actor::ActionSequenceTrigger` | value | sequences |
| Jump | `DynamicLocomotion.jumpType` +0x154 (`jumpCount` +0x155, `lastJumpTime` +0xB8) | `keen::actor::JumpType` | value | `actor_jump` |
| Speed | `ActorInput.lastLocomotionSpeed` +0x1C5 | `keen::ecs::LocomotionSpeedSelector` | value | `actor_simulation_end` copies `locomotionSpeed` |
| Collider | `Actor.currentColliderMode` +0xEB0 | `keen::ecs::ColliderMode` | value | `actor_collider_from_state` |
| Climb | `Climb.climbState`, `climbType` | `ClimbState`, `ClimbType` | values | `player_locomotion_climb_*` |
| Hook | `HookShot.hookShotState`, `hookShotType` | `HookShotState`, `HookShotType` | values | `hook_shot_*` |
| Ranged | `NetworkRangedWeapon.currentState` | `keen::ranged_weapon::State` | value | `server_player_ranged_weapon` |
| Fishing | `NetworkFishing.state` | `keen::fishing::State` | 29 values | `server_player_fishing` |
| Cooking | `NetworkCookingData.mask` | `keen::ecs::CookingFlags` | 4 bits | `player_cooking` |
| Revive | `NetworkPlayerAttributes.revivieData.state` (the game's spelling) | `keen::ecs::ReviveState` | value | `interaction_player_revive` |
| Environment | `EnvironmentSensor.fogType`, `temperature` | `keen::FogType`, `keen::TemperatureVoxelType` | values | sensors |

Server and client reflection agree on every one of these types, sizes and offsets. **[refl]**

**The effective actor state.** The game's own test (`0x3b7a0`, client `0x21e4f0`): `v = currentState; if (playback.state & 1) v = (v | setStateMask) & ~unsetStateMask`. A sequence's `SetStateEvent` goes into `setStateMask`, so a read of `currentState` alone misses gliding, sitting, dodging. **[dis]**

**The locomotion state is derived from the flags** (`0x1c5180`), in this order: Flying (39), UnderWater (44) and not Attached and `canDive`, FloatingOnWater (43) and not Attached and `canSwim`, HangGliding (37), not Grounded means Falling, then the walking and sliding cases. **[dis]**

### Who writes the actor flags
Survey of every program that writes `Actor` (decompiles), and of `SetStateEvent` / `ClearStateEvent` in the 2,157 sequences. **[dis] [data]**

| Flag | Code | Sequences that set it |
|---|---|---|
| Grounded | `actor_grounded` | 3 |
| Jumping | `actor_jump` | 26 |
| Blocking | `blocking_state_enemy` (enemies) | 4 |
| Dodging | | 11 (`Ability_Movement_Dodge` ...) |
| ParryOportunity, BlockOpportunity | | 166, 69 |
| Exhausted | helper `0x3ce55` in `player_control_action_sequence` | |
| Dead | `death` | 5 |
| Sheltered | `actor_shelter_state`, `npc_shelter` | |
| Sitting | `player_control_action_sequence` | 19 |
| PlayingInstrument | | 15 |
| Sleeping | `animal_behavior` | 1 (`Interaction_Sleep`) |
| Spawning | | 67 |
| InFog | `fog_resistance_update` | |
| InSaveZone | `player_update_insave_zone` | |
| Warm | `warmth` | |
| Wet, Soaked | `actor_wet_soaked_cleanup` | |
| Cold, Freezing | `environmental_hazards` | |
| InSneakMode | `actor_water_locomotion`, `actor_handle_sequence_playback_end`, cleared by `actor_simulation_end` | 11 |
| Unhappy | `wildlife` (not players) | |
| HasAggro | `post_enemy_combat_targets`, on every target an enemy has noticed; cleared each step by `actor_hasaggro_reset` | |
| InCombat | `actor_in_combat`, `set_cluster_combat_state` | |
| InRangeCombat, ...Preparing, ...Shooting | `server_player_ranged_weapon` | 27 |
| HeavyAttack | | 6 |
| Cooking | `player_cooking` | |
| HangGliding | | 3 (`Movement_Tool_HangGlider_Start` ...) |
| AttachedToHook | `hook_pull_impulse` | 3 |
| FloatingOnWater, UnderWater | `actor_water_locomotion` | |
| Suffocating | `oxygen_update` | |
| Invisible | `actor_simulation_start`, others | 117 |
| IsReadyForGameplay | `actor_is_ready_for_gameplay` | |
| Strafing | `strafing_state_player`, `server_player_ranged_weapon` | 14 |
| IsNearBuildingZone | `network_cursor` (bit 2 of `ServerCursor.serverFlags`) | |
| IsSequenceTriggerInputActive | `base_player_action` | |
| IsChargingFishingRod, IsFishing, IsHoldingFish | `server_player_fishing` | |
| Others | not traced | |

**HasAggro and InCombat of a player** (server 27410843 / client 27410447, same code in both) **[dis]**. In this order in a step:
1. `actor_hasaggro_reset` (server `0x7c230`, client `0x26afe0`) takes HasAggro off every actor.
2. `post_enemy_combat_targets` (`0x141480`): for each enemy, HasAggro on the actor of every one of its 6 aggro slots that is Noticed or Alarmed. So it is on for a player while an enemy is after them, in view or not.
3. `actor_to_network` (`0x88200`) sends `Actor.currentState` whole, with InCombat as the step before left it.
4. `actor_in_combat` (`0x7c380`, client `0x26b130`): an actor with `PlayerState` gets InCombat with an `EnemyAttackStartedEvent` aimed at them while HasAggro is on, and loses it when HasAggro is off or they are dead. Any other actor has it while it has a selected target.
5. `set_cluster_combat_state` (`0x10c8e0`) gives InCombat to the other players of the cluster of one who has it.

The client's prediction runs 1 and 4 on its own player and has no enemies for 2, so both bits are off there whatever the server says. `NetworkActor.currentState` in the client world has them, also for the own player; `kiln.playerstate` takes the two from there. Not seen in a running game yet.

## Enemies nearby
What the game means with "not with enemies nearby" (server 27410843 / client 27410447) **[dis]**. Not seen in a running game.
- It is bit 9 (`0x200`) of `keen::ecs::CursorFlag`, set by the building cursor's main checks (`AltarCursorMain`, server
  `0x9fce0`, client `0x29d750`; the bit at server `0xa05e7`), and only when the held item asks for it: the byte
  `ItemInfo+0x1b8`, by its place in the reflected `CursorConfig` the field `checkBuildZoneEnemies` (inferred). With any other
  item in the hand, or none, the bit says nothing.
- The box: `BalancingTable.buildzoneSizesPerAltarLevel` at index 1, 40 m, centred on the cursor, so 20 m to each side.
- The test (server `0x231410`): of at most 64 creatures the query found, each with `CurrentTransform` and `Faction`: strictly
  inside the box, and `FactionHostileValue(Player, faction)`. Awareness, aggro, health and line of sight are not read.
- The query (server `0x233500`, client `0x49e4e0`, asked every step for the cursor, 64 m to each side) wants the component
  `keen::ecs::Enemy01BehaviorState` (its hash `0x52487b01` in both programs). That is a template component: creatures with
  the game's enemy brain, not wildlife and not villagers. A dead creature counts while its entity is there (from the code).
- The client runs the same test on its own world, so a joined client can answer for the creatures it has loaded.

`kiln.playerstate` `enemies_near` asks the same around a player: `Faction` entities (server: `kiln.world` `find`; client: its
bounded `ecs_query`), the box, `FactionHostileValue`, then `GetTemplateComponent(Enemy01BehaviorState)`.

## How an action starts and ends **[dis]**
Program order inside a step, from `RegisterAllPrograms` `0x245960`. Before any of them SimStep copies the clients' input into `PlayerInput` (`InputApply`, below) and delivers last step's events (`DeliverEvents`):
```
37 player_control_not_predicted   emotes
38 player_control
179 player_control_action_sequence  player input to a trigger, TriggerSequence 0x369d0 and its siblings
239 actor_simulation_start         takes ActorInput.triggerContext, starts the sequence in Actor.currentAction (0x36e80)
240 actor_clear_input              clears ActorInput.triggerContext
241-262 actor_basics .. actor_apply_buff, actor_spawn_entity, actor_pay_usage_cost ..  walk this step's window of events
262 actor_simulation_end
331 actor_to_network               Actor to NetworkActor
```
So a trigger is written and consumed inside one step; Kiln's Pre never sees a pending one. Kiln's Pre sees the started sequence in `Actor.currentAction` after its first window of events ran. An event at a time past the first step has not run yet.

`Actor.sequenceRuntimeId` +0xC08 `{sequenceId, triggerTime +8, actorEntityId +0x10, callIndex +0x14}` identifies one start. `Actor.currentAction.triggerContext` keeps what started it: `triggerType` +0x18, `inputType` +0x1A, `costItem` +0x1C, `usedItem` +0x30, `usedAmmunition` +0x44, `jumpType` +0x58, `interactionHostId` +0x78.

**Stopping one.** `0x34040` (client `0x2170a0`) `void (Actor*)`: clears `currentAction` (0xBF8 bytes), resets the ability mask to `0x23c4000`, keeps the SelfDestruct bit, clears `sequenceRuntimeId` and `currentServerAction`. `0x36e80` has the same code inline for a failed keep-alive. Called in Pre, with no job running, the sequence is gone at the next step and `actor_to_network` sends the empty runtime id to clients. **[dis] [rt]**
A sibling at `0x33f30` does the same without clearing `currentServerAction`; the signature takes the longer one.

**What a sequence's name comes from.** `0x932930(ActionSequenceRegistry*, sequenceId, subIndex)` returns the `ActorSubSequenceResource` (72 B), `name` a BlobString at +0x14. Server and client have the same data. **[dis] [rt]**

## Eating, drinking and other consumables **[dis] [data]**
There is no "eat" in the code. `actor_apply_buff` (`0x75bc0`, flags `0x210`: host only), for each `ApplyBuffEvent` (hash `0xf02be4c8`) in the step's window:
```
item = ItemRegistryFind(Actor.currentAction.triggerContext.usedItem.itemId)     (+0x38)
buff = event.buffTypeOverride, else item.equipment.appliedBuff (+0x414)
if no buff: nothing happens
if event.consume (+0x70):
    InventoryTx init; removeItems(tx, self, item, usedItem.slotId, 1)           0x1b0d90
    ok: applyBuffCore(self, self, ..)                                           0x15e130
        error: rollback 0x1b8310, else commit 0x1af860
else:
    applyBuffCore
```
The consumables, over 222 items **[data]**:

| Sub-sequence | Items | Consuming event | At |
|---|---|---|---|
| `UseItem_Food_Buff` | 109 | ApplyBuffEvent | 0.40 s |
| `UseItem_Food_Liquid_Buff` | 32 | ApplyBuffEvent | 0.05 s |
| `UseItem_Drop_Fish_Into_World` | 15 | SpawnEntityEvent | 0.15 s |
| `UseItem_Potion_Health` | 12 | SpawnImpact | 0.30 s |
| `UseItem_Potion_Mana` | 10 | SpawnEntityEvent | 0.30 s |
| `UseItem_Food_Bad` | 9 | ApplyBuffEvent | 0.40 s |
| `UseItem_Food_Heal_Buff` | 7 | SpawnImpact | 0.60 s |
| `UseItem_Bandage_buff` | 4 | ApplyBuffEvent | 0.50 s |
| Antidotes, lotions, flasks, scrolls | 14 | various | 0 to 0.48 s |

`UseItem_Scroll_Meteor`'s consume is at time 0: it has run before Kiln sees the sequence, so a cancel of that one scroll comes too late for the item. Everything else has at least 0.05 s, three steps at 60 Hz, two at the 24 Hz of an idle server.

Food and drink are told apart only by the sequence: the game treats a drink as food (same buff slot, `BuffSlotType.Food`). Items trigger through `ItemInfo.sequences[].triggeredBy = Primary`. **[data]**

`ItemActionType.Consume` (1) in `inventory_actions` (`0x1a5af0`): the dispatch handles 0, 2, 3, 4, 5; a 1 jumps past the code that marks the action consumed. `keen::ecs::ConsumeItemEvent` has no reference to its hash in either exe. **[dis]**

## Vitals and equipment **[refl] [dis]**
`NetworkPlayerAttributes` (256 B, `network_player_attributes`, flags 0) holds, one step old, as `u16`: `health`, `healthMax`, `stamina`, `staminaMax`, `mana`, `manaMax`, `bodyHeat`, `bodyHeatMax`, `specialAbility`, `specialAbilityMax`, `fogResistance`, `fogResistanceMax`, `oxygen`, `oxygenMax`, `level`, `comfortLevel`, and much more. One component read gives all of it. Who else it replicates to, besides its owner, was not traced **[hyp: owner only]**.

`BuffContainer` (472 B, server only): `foodBuffs[4]`, `genericBuffs[16]`, `genericDebuffs[16]`, `restedBuff`, `terrainDebuff`, each `{buffEntityId, typeId, cleansed}`. The buff entity has `BuffNetworkData {lifeTime, endOfLife, buffTypeId, level}`. A food slot does not mean food: `thirst_and_hunger` (`0x5ddd0`) keeps its own marker `0x89cb0b34` in a slot while a character has eaten nothing, and a spawned character starts with it. **[dis] [rt]**

`SlotSelection` (216 B): `equipment` = 20 `InventorySlotId {u32 inventory entity, u8 index}`, `actionbarSlotSelection.index` the selected bar slot, 0..15: slot `index & 7` of `actionbarEntityIds[index >> 3]`. `actionItem` is the running action's used item, copied each step by `player_control_action_sequence`, and wins over the selection (`0x1444a0` with `EquipmentSlot.MainHand`). A slot's item is in that inventory entity's `Inventory` component, 12 bytes per slot. `HandleEquipmentSlotChangedEvent` exists but is only sent from `player_control_action_sequence`; polling the items is simpler and covers every path.

## Bases and the Shroud **[dis] [rt]**
Being in a base is not a flag: `IsNearBuildingZone` is about the cursor (`ServerCursor.serverFlags` bit 2). Kiln tests the player's position against `BuildZoneSystem` list 0 through kiln.build (`docs/re/build.md` 7).

The Shroud is `InFog` (`fog_resistance_update` `0xc1c70`), with `EnvironmentSensor.fogType` (None, NoneTemporary, Dangerous, Death) saying which. `fogResistance` is the timer in seconds: `Dangerous` takes 1 a second, `Death` 100 a second, and it recovers 25 a second outside. A level 1 character has 420. **[dis] [rt]**

## What a client sends **[refl] [dis]**
31 versioned actions in `PlayerInput.fromClient` and 14 in `fromAdminClient`: every field whose struct has a `versionData`. A program compares it with the field of the same name in `ServerConsumedPlayerInput` (`consumedChangeEquipmentAction` ...), runs the action once when they differ, and stores it. Writing the version to the consumed field first makes the program skip it. Three admin ones are named differently (`adminSpawnCommand` and `consumedAdminSpawnAction`, `adminKillFaction` and `consumedAdminKillFactionAction`, `adminDebugEnemyAction` and `consumedDebugEnemyAction`). **[dis]**

**How a client's input gets there.** No program writes `PlayerInput`, but SimStep does, after Kiln's Pre. **[dis]**
```
ServerReceive 0x7bdb20, player channel 8 -> 0x2392d0: deserializes a whole PlayerInput (0x5C0 bytes) and delta-coded
    follow-ups, each for one client tick, and queues them: 0x5fca00(world, player slot + 1, tick, PlayerInput type, data)
    into a per-slot buffer (world+0x15F56C8, up to 64 entries {receive tick, client tick, type, data})
SimStep 0x6c8f10(storage, ticked)
    0x6c7c80
    InputApply 0x600ff0(storage)       ticked steps only: for slots 1..16, the entry whose tick is the world's tick
                                       (storage+0x4DC), else the newest older one not applied yet; memcpy into PlayerInput
    DeliverEvents 0x6c2300(storage)
    ... every program: equipment_actions, inventory_actions, ...
```
Kiln's Pre runs before SimStep, so a client's new version runs in the step it arrives in, and Pre sees it only afterwards, with the consumed version already equal. A cancel written there changes nothing. A real client showed exactly that: an equip "canceled" in Pre was applied anyway. The version a client sends is its own 60 Hz tick count, shared by all its actions. **[rt]**

**Typed input freshness, dev.33.** Dedicated server build 27054986 and client host build 27063612 copy the
selected record at RVAs `0x6050aa` and `0x96bf3a`. Their next instruction loads the mapped 60 Hz input clock from
`[RSI+4]`. `EBX` holds the entity from the component lookup, `R14` is server storage, and `R15D` holds the current
storage clock. The accepted-copy observer uses that site to distinguish a fresh copy of unchanged input from a
component left behind by an earlier packet. The observer reads named fields after the copy; it makes no gameplay
changes. **[dis]** On both measured builds the reflected move and camera orientation are at `0x2c0` and `0x40`.
`digitalInput` moved to `0x3b8` and Sprint/Sneak became bits 54/56. Jump stayed at bit 32. **[refl]** These are
static mappings for the game-replicated path. The dedicated synthetic producer supplies its own observation step
and enters the same session and event history through a separate lab capture.

So kiln.playerstate holds client actions at the start of `DeliverEvents`, after the input copy and before any program. A new version is hidden for one step: `PlayerInput`'s copy shows the consumed version, and the bytes are kept. In the next Pre the handlers decide. Released, the bytes go back and the program runs it a step late; canceled, its version is marked consumed. `ServerConsumedPlayerInput` (replicated back as `NetworkConsumedPlayerInput`) only moves when the game runs an action or Kiln cancels one. **[rt]** Lab, spawned `1_Player` with no client, a `changeEquipmentAction` written from a detour right after `InputApply` (where a client's input lands):
```
before:  client timing, canceled: sent v4, event ... canceled True, ring1 Ring_T6_Ring_of_Shock, consumed v4; events [Ring1:Ring_T3_Ring_of_Light->Ring_T6_Ring_of_Shock]
after:   client timing, canceled: sent v4, event ... canceled True, ring1 Ring_T3_Ring_of_Light, consumed v4; events []
         client timing, not canceled: ... ring1 Ring_T3_Ring_of_Light; events [Ring1:(none)->Ring_T3_Ring_of_Light]
```
Which programs a client predicts (program descriptor `+0x180` flags; `0x10` = host only): `equipment_actions` `0x1472c0` has `0x210`, so a client does not predict an equip and shows the server's equipment; `inventory_actions` `0x1a5af0` has `0x200`, so a client predicts its own inventory moves. **[dis]**

## A character with no client **[dis] [rt]**
`actor_is_ready_for_gameplay` sets `IsReadyForGameplay` only when `PlayerInput.fromClientIsReadyForGameplay` (+0x5B8) is set and the terrain at the character is loaded (`0x176670`). Force those two on a spawned `1_Player` and the game's own control programs act on the input bits in `fromClient.digitalInput`, so the input-to-action path runs in a lab:
```
real input InputGlider: actions [Movement_Tool_HangGlider_Start ActionGlider item Tool_Glider_T1], states [+Gliding -LocomotionFalling +LocomotionHangGliding +ActionGlider ...]
real input InputJump: jumps [JumpDefault], states [-Grounded +Jumping -LocomotionWalking +LocomotionFalling +JumpDefault +Airborne +Falling ...]
real input InputEvade: actions [Ability_Movement_Dodge ActionEvade item (none)], states [+Dodging ...]
```
The glider comes from the equipment slot, as the code says (`0x1444a0` with `EquipmentSlot.Glider`). Item use from the main action and quick use keys did not start on this character: a gate in `0xb1410` stays closed, and which one was not traced. Consumption after the trigger was run instead by writing the used item into the trigger context as the game does: 5 mushrooms to 4 through `actor_apply_buff`, the buff in the food slot.

### The wing and its streaks (client 27410447, game data)

The player flies using the worn glider's `gliderConfig`. The server spawns the wing named by
`equipment.placedEntity` at the start of the glide. A cosmetic swap changes that wing and its sound.
The wing's program `3b2abe6c-be46-4fb9-a8fa-926f960363bd` runs while the player is in `HangGliding`.
It keeps renewing one hidden, unsaved 50 ms buff on the player, using one of the 16 general buff places.
The wing's `GliderTier` (setting `85556d01`, config `0xde60ff50`) selects tiers 0 through 3.
Meteoric Descent selects a fifth buff. An unmatched tier or the end of the glide removes the wing.

All five buffs have no program and no stat values. Their only effect is `whileApplied` on both hands and
both feet, using `cb7d5c91-cf74-482a-a5df-6e9488f12876` with different colours and strengths. None of
the other 571 programs references these buffs. The wing program changes no flight, stamina or damage
values. This check covers the programs and buff data. Native references to the buff ids were not surveyed.

## Ready for gameplay and the client's area latch (0.2.0-dev.32.12) **[dis] [refl]**
Asked for Greeneye's Hollow Halls (its loading screen during a journey waits for the client's "ready for gameplay" byte):
is `PlayerStateId.IsReadyForGameplay` that byte? **No: it is the server's verdict built from it**, later on the way up
and earlier on the way down. Static only (all five pinned exes); no client was run.

**The client's latch** (game client only; a dedicated server has none). One byte of the game client: `+0x47d599` on client
26430625, `+0x480ba9` on 27054636 and 27063612. It is set in one place, the game client's frame (27063612 `0x866e1f`,
27054636 `0x866e5f`, 26430625 `0x86091f`; the pattern Greeneye's Hollow Halls (MIT, Copyright (c) 2026 Greeneye0) scans
for): `latch |= a && b && !c && !d`, four checks of the game client (`0x8678d0`, `0x1161a20` on `+0x46a7d0`,
`0x10e2600` on `+0x46a798`, `0x9d6600` on the client world `+0x1d0`; 27063612), so once set it stays set. It drops to 0 in
one place (27063612 `0x866fba`): when a one-byte counter of the local player in the client world differs from the copy
the game client keeps at `+0x480ba8` (the teleport reaching this client, as Hollow Halls describes it); that also sets
`+0x480bab`. The frame then hands the latch (`+0x480ba9`) and the counter it saw (`+0x480ba8`) to the input writer
(`0x88168a` -> `0x3b30e0`), which stores them in the local player's input record (`+0x2651`, `+0x2650`): the client
sends the latch with its input. That this byte is what arrives as the server's `PlayerInput.fromClientIsReadyForGameplay`
is inferred from the names and the flow, not traced through the serializer.

**The server's verdict.** `actor_is_ready_for_gameplay` (catalog: `read CurrentTransform`, `read_opt PlayerInput,
Teleport`, `write Actor`, `sys_read VoxelWorld`; update server 26430253 `0x7d1a0`, 27054986 `0x7e120`; the client exes
carry the same program, 26430625 `0x26a9c0`, 27054636 / 27063612 `0x26cda0`, flags 0: the client predicts it) keeps the
bit `StateFlag.IsReadyForGameplay` (50) of `BaseActor.currentState` (`+0xbf8` on every build; what `PlayerStates` reads as
`IsReadyForGameplay`). For a player it is on exactly when the terrain at the character is loaded on the server
(`0x1796b0` on 27054986), `PlayerInput.fromClientIsReadyForGameplay` (`+0x5b8` / `+0x5c4` by build, from kiln.types) is
non-zero and the entity has no `Teleport` component; the program flips the bit (`xor` with `1 << 50`) only when it differs,
after a call to `0x672c80` (27054986). So, around a teleport:
- **Down:** the server's bit drops as soon as the server adds the `Teleport` (before the client knows); the client's latch
  drops only when the teleport reaches the client.
- **Up:** the server's bit comes back only after the client's latch is set again, its input carrying it has reached the
  server, and the server has the terrain there: never before the client's latch, about one input round trip after it.

**What to use.** On the server or a host, `PlayerStates.Is(player, PlayerStateId.IsReadyForGameplay)` falling after
`Teleport.To` and rising again means the client has its area (latched) and the server has the terrain: a sufficient,
slightly late "arrived" signal; a mod that needs it on the client sends it over its own channel. On a joined client,
`PlayerStates` reads the local player from the prediction world, where the client runs the same program on its own copy of
`PlayerInput`; whether that copy holds the client's latch at once was not traced, so the client-side read is unproven. A
direct read of the latch needs the game client object, which Kiln does not capture today (a hook on the frame above, a
sigdb capture of the latch offset from its store, and a client run to verify): not done.
Checked by `tools/sigport/tests/test_client_reads.py` (catalog and dumps always; the update's reads and flips and the
latch's single place on the pinned exes).

## Jump-type selection (0.2.0-dev.32.2) **[dis] [refl]**

Both pinned copies (server 26430253 / client 26430625) have the same chooser at **S `0x1c4d50` / C `0x425570`**,
size `0x37e`. Its shared epilogue begins at **S `0x1c50b0` / C `0x4258d0`**, chooser `+0x360`, before
`movaps xmm6,[rsp+0x40]`; the only `ret` is `+0x37d`, and every return path passes the site. `rbx` still holds the result
pointer: type byte at `result+8`, status at `result+0`. `rdi` holds the choice context, `rbp` the DynamicLocomotion pointer,
and `r12` SlopeConfig. **[dis]**

The caller S `0xb4590` / C `0x2c9040` stores its iterator's ProgramContext into the choice context's first slot
(`+0xa7/+0xaa`), passes that block as `rdx` (`+0x31c`) and calls the chooser (`+0x34c`). Entity comes from resolved
`world/CurrentEntityId` (S `0x65b870` / C `0x9bf9e0`). World comes from the ProgramContext's job, resolved
`items/JobStorage` (S `0x65ba10` / C `0x9bfb80`) and `storage.kind` (8 on these copies): 0 authority, 1 prediction.
The process side is not a substitute: a host runs both. The native path refuses an unreadable context or another
storage kind rather than guessing. **[dis]**

`keen::actor::JumpType` is a one-byte `keen::uint8` enum, hash `0x6c948603`, with 20 values 0..19; `Default=1`,
`Mountain=14`. `PlayerStateId.JumpMountain` is the observation id `0x090e`, **not** the raw type byte.
Both hash-qualified records in `sigdb/types/{server,client}` agree. **[refl]**

The ordinary steep-ground branch chooses Mountain for `45 degrees < slope < SlopeConfig.slopeDefinition.slidingAngle`
after its earlier water/climb/hook/double-jump/sliding branches. The lower bound is a literal pi/4, not
`steepFloorAngle`; the Mountain store is chooser `+0x33c`. Other sliding-jump branches can choose Mountain too.
The height dispatch S `0x1c4100` / C `0x424920` supplies 2.0 for Default, 1.25 for Mountain/DoubleMountain;
these are calculation inputs, not measured achieved heights. **[dis]**

### Candidate to applied jump

1. The chooser writes `result+8`; Kiln's synchronous `kiln.jump` callback can replace that candidate at the shared
   return without changing its status. The caller still performs cost lookup, validation and a later Sprint-to-Default fallback.
2. A surviving choice goes into `ActorInput.externalTriggerJumpType +0x179`, at caller `+0x735`.
   `externalTriggerJumpTime +0x180` schedules it.
3. `actor_jump` S `0x7d550` / C `0x26ad70` reads the pending type at `+0x6e6` and calls the executor at `+0x7a6`.
   The executor S `0x1c2040` / C `0x422860` **applies velocity before** its `+0x44f` store into
   `DynamicLocomotion.jumpType +0x154` (count `+0x155` is incremented at `+0x449`). **[dis]**

A later write to DynamicLocomotion changes bookkeeping, not the already-selected impulse. `PlayerJumpEvent` arrives
in the next Pre, so it is observation, not an equivalent writable callback. Changing a slope threshold is not equivalent
either: it also changes sliding behavior. Both builds have the selection/execution paths, and the scheduler permits
`player_control_action_sequence` and `actor_jump` in authority and prediction storage. A prediction-changing mod must
run the same deterministic policy on server and clients; prediction may replay it. **[dis]**

`native/services/players/tests/jump_sigdb_test.py` checks unique resolution, the full chooser control-flow/register
contract, both reflected enums and rejection of mutated guards/epilogues. The signature in
`sigdb/symbols/server.d/player-jump.json` (extended by the client file) scopes the complete return tail to the chooser's
entry register setup and pins the Mountain, Default and result/status writes: no bare-epilogue fallback.
The native loop and managed fake-table tests cover ordering, rollback, ownership and passthrough. These are static and
host checks, **not** observations of live hook execution. Joined-client correction with a deliberately missing mod,
matched server/client prediction and hosted authority/prediction separation remain unverified in game.

## Invisible players (0.2.0-dev.32.37) **[dis] [refl] [data]**
Asked for More Spells' Greater Invisibility (K14): how the game hides a character, and whether that reaches every client.
Static RE, server 27235125 and client 27234833 (the program order and the setter on all five pinned clients), and the
owner's live tests of 2026-12-11 (below). Usage: `Players.SetInvisible`, a status's `"invisible": true` (`docs/kiln/services/players.md`,
`docs/kiln/modding/blocks.md`).

**The game's own path, replicated.**
```
Actor.defaultVisibleState (+0xEA9, bool; true on the 1_Player template)
  actor_simulation_start (253; server 0x87610): if !defaultVisibleState: Actor.currentState |= 1 << Invisible (47)
  actor_hide (265; server 0x7c280, client 0x26b080, flags 0: server and prediction): Hide.isHidden = effective state has Invisible
Hide {isHidden +0, isLocallyHidden +1} (2 B): written by a server program, read by client-world render programs, so it has
  the registry's replication bit (docs/re/network.md "Where usage comes from"): every client's client world gets isHidden
actor_to_network (350): NetworkActor.currentState = Actor.currentState -> actor_network_to_client (547) -> ClientActor
```
Nothing clears a persistent Invisible bit of a player: the only `and` with `~(1 << 47)` in the server is the fishing
fish's (`0x156ee0`); the other setters are sequences' `SetStateEvent` (the playback masks, gone with the sequence: spawns,
teleports) and the enemy/wildlife/loot programs that OR it into their own actors. So Kiln writes `defaultVisibleState`
false (raw: the game reads it in the coming step, neither saves nor sends it) and, to end it, true plus the bit cleared.

**What reads it.** Every test of state 47 (`mov dl, 0x2f; call <state test>`; no direct bit test of `currentState`
+0xBFD or `bt ..., 0x2f` exists in either exe):

| Exe | Program | What it does with Invisible |
|---|---|---|
| server, client | `actor_hide` | `Hide.isHidden` |
| server, client | `actor_collider_from_state` | `ColliderMode.Invisible` (6). On `1_Player` mode 6 has the Default colliders (Combat; Solid + BlockCamera; Steering): hits and movement unchanged |
| server, client | `enemy_attack_attachment` | an enemy's own attack attachments |
| client | `fade` | the dissolve (`DynamicFade`) of entities with a `Fade` template and a `ModelComponent`; a player has `Fade` but no `ModelComponent`, so not players |
| client | `fill_ui_healthbar` | hides an enemy's health bar; it needs `NetworkHealth`, which players lack |

No AI program reads it: enemies see, target and hit an invisible player as before (Kiln.Combat's shelter is the enemy side).

**What `Hide.isHidden` hides on a client** (client programs with `Hide` in their lists, in step order):
`render_equipment_models_ag2` (627: a player's body: all 24 `RenderEquipment.modelHandles`, one per
`keen::VisualEquippedItems`: 15 body parts (head, hair, brows and beard included), 5 armour pieces, 2 rings, `Shield`,
`MainHand`), `dynamic_render_model` (633), `update_vfx` / `_targeted` / `_volatile` (VFX on the entity),
`play_audio_component` (`_volatile`: its sounds), `equipment_visuals`, voxel models. `client_player_spawning` (70) sets
`isHidden` while a player spawns; `local_player_hide` (625) sets `isLocallyHidden` when the camera is too close (a plain
bool: no fade; client 27234833 `0x38d770`).

**Not hidden by the state: the weapons and back items (owner's live test of 3d3bf85f, 2026-12-11).** The held weapons and
the items on the back or hip are entities of their own: the server's `equipment_visuals` keeps their ids in
`Equipment.equipmentVisuals[24].entityId` (`ItemVisual` 24 B, the id at +20); their templates (`Visuals_Sword_01_…`,
docs/re/models.md) have `VisualEquipment`, `Hide`, `ModelComponent`, `SlotAttachment` and a `DespawnLink` to the player, and
`dynamic_render_model` draws them. They have no `Actor`, so `actor_hide` never sets their `Hide`, and no server program
writes it (the server's writers of `Hide`: `actor_hide`, `server_cursor_no_prediction`'s build cursor); on a client
`local_visual_equipment_hide` (client `0x38dc60`: per entity with `DespawnLink.parentEntityId` = the local player,
`isLocallyHidden` = camera too close) touches only byte +1. Kiln.Players therefore writes their `Hide.isHidden` through
the tracked path (replicated: every client, vanilla too) under kiln.players' declared name, every step while the hold
lasts (a weapon drawn, sheathed or swapped is a new entity), and 0 again at the end for the ones it hid.

**Entities linked through another one (owner's live test of the invisible-2 build, merge f9441ef5, 2026-12-11).** Not
every entity drawn on a player links to the player directly: each dagger of a pair has a `DespawnLink` to the pair's entity
(the one in `equipmentVisuals`), and a mod's copy of a weapon (Dressed to Kill's hotbar weapons, `ExtrasServer`) links to
the player while the visuals the game spawns under it link to the copy. The vanilla pair is a template of its own,
`Visuals_DualWield_Daggers_*` (`DoNotSave`, `Hide`, `SubEntities`, `VisualEquipment`: it has `VisualEquipment` itself),
whose `SubEntities` (server-only, so spawned by the server) are the two `Visuals_Daggers_*_L` / `_R` (`Hide`,
`ModelResource`, `SlotAttachment`, `VisualEquipment`, ...) **[data]** (`tools/kfc/kfc.py find-templates Dagger
--components`, game data of client 27234833).

`VisualEquipment` is a client-only component (size 1, no `is_dynamic`; the game's component flags as EMF lists them,
`components.txt`), like `ModelResource`, which a server world does not have on its entities **[rt]**
(`docs/re/creatures.md` 1.3): a server query on `VisualEquipment` finds nothing **[inf]**. So Kiln.Players reads every
entity with a `DespawnLink` and a `Hide` and no `Actor` (`World.Query`, at a hold's first step and every 8 steps; a
creature's `Hide` is its own `actor_hide`'s) and hides the ones whose `DespawnLink` chain goes through one of the held
player's own `equipmentVisuals` entities within 4 links of the player (`InvisibleOwners.UnderRoot`): a pair's daggers.
Nothing else linked to a player is touched on the server (a mount, a build preview, a mod's own entity: the server can't
tell what is drawn on a character). At the end it writes 0 only to the entities it hid that still lead to that player
(`InvisibleOwners.OwnerOf`, the first player id up the chain; an id may name another entity by then).

Dressed to Kill spawns its copies with `isHidden` 1 on the server and shows them **in each client's own world** from its
client program `dressed_look` (`kiln.programs.json`: `with VisualEquipment`, `writeOptional Hide`;
`src/Client/LookPart.cs` writes `isHidden` 0 when it wants the copy shown, without looking at the owner's state), so no
server write can hide those: only the client can (below). A client without Kiln has no `dressed_look` and never shows
them.

**Not hidden: the name plate.** The plates are drawn by the UI from `G38UiPlayData`'s player list (+0x467890, 0x240 B per
player; `player_ui` 663 fills it from `BasicPlayerInfos`) in the plate loop (`rules/client.PlayerNameplates`, client
`0xb763f0`: per plate, the entity is looked up in that list, then `[entry] > distance²` skips it at `0xb7666c`). Neither
reads `Hide` or the state, so other players still see the plate. Hiding it needs a mid hook at that compare (an entity id at
`[rbx - 0x200]`, its distance² in xmm0), on Kiln clients only: not done in 0.2.0-dev.32.37. The same list feeds the
compass and the map's player markers.

**The invisible player's own view.** The replicated `Hide.isHidden` reaches the player's own client.
Kiln leaves that byte alone (`local_player_hide`'s update writes only `isLocallyHidden`, Hide +1). The game hides
the 24 body and equipment slots in `render_equipment_models_ag2` and brings them back when the last hold ends.
Weapons with a separate `visualEntity` need the attachment stage below.

Earlier 32.37 builds cleared the player's `isHidden` after `local_player_hide` to draw a faint body. Skipping worker
slices made the body blink (f9441ef5). Running on all slices exposed the solid body continuously in the owner's
hosted playtest (cf3f436c2): Kiln's "drawn faintly" log line only reported what it meant to do, the dissolve did not show.

On client 27234833, none of the 125 distinct body-part models referenced by item slots uses a material with
`CanDissolve`, nor do 509 of the 522 armour models: eight armour models have mixed materials and five fully support
dissolve.
The flag matches bit 0 of `PbrRfxRenderMaterial.flags` in all 3,471 PBR materials. The discard and hashed-alpha
`Model_Visibility_*GpuCulling2*` fragment shaders in `renderer.gpc` skip the dissolve calculation when that bit
is clear. Changing the amount cannot fade stock player bodies. Kiln no longer writes any player model parameters.

**Weapons and back items on a Kiln client: every invisible player's, a mod's too.** An After stage on
`local_visual_equipment_hide` (DespawnLink READ, Hide WRITE, with VisualEquipment: every entity drawn on a character; the
game's update `0x38dc60` writes only +1, for entities whose parent is the local player) writes `isHidden` 1 on every entity
whose owner is held invisible, the local player's own included, and 0 again for the ones it hid once the owner is no longer
invisible (only those: what the server, the game or a mod hid stays hidden). Who is invisible: the stage on
`render_equipment_models_ag2` reads each player character's `ClientActor.currentState` (its READ slot) every step, from the
client world's first steps, and notes the ones with the Invisible bit; the local player also counts from the Pre's own read.
The owner is the entity's `DespawnLink` parent when that is a player id, else the owner the stage noted for the parent (an
entity it found owned: a pair's entity, a mod's copy), one link further per step, at most 4 links from the player as on
the server (`self_invisible_logic.h`, `kMaxDepth`). Kiln's note of what it hid keeps the owner it hid it for: an id that
names another player's entity by then (the first one despawned and its id was taken) is forgotten, not shown. The stage
is made at the client world's first steps and is idle (one atomic read per slice) while no player is invisible.

Why it wins over a mod's client program: kiln.world registers mods' client programs after the game's
(`docs/kiln/services/world.md`, "Each client world anew"), and a program that writes `Hide` conflicts with
`dynamic_render_model` (reads `Hide`), so it runs after the draw and its write reaches the next step. There
`local_visual_equipment_hide` (registration 627, before `dynamic_render_model` 634: it writes what that one reads) runs
first, with Kiln's stage as its last After (priority `INT32_MAX`, the outermost of kiln.world's onion; another After of the
same priority made earlier would still come after it, which is why the stage is made at the client world's first steps).
No program of the game between the two writes `Hide` (client 27234833, registration order of `RegisterAllPrograms`: the
other writers are `client_player_spawning` 71, `server_cursor_no_prediction` 119, `actor_hide` 266 and
`client_cursor_entity` 622, all before; `render_equipment_models_ag2` 628 and `static_render_model` 633 only read it or
exclude it), and a stage on those programs can't write it (their `Hide` is a READ slot or absent). So in every step Kiln's
write is the last one on those entities' `Hide` before the draw, and before `update_vfx` and `play_audio_component` (705,
702), which read it too (a write from a tick between steps lands before the stage). The one case left: a mod's After on
`local_visual_equipment_hide` at `INT32_MAX` made before the client world's first steps runs after Kiln's. Dressed to Kill's `dressed_look` writes 0 again after each draw (it writes only when the value
differs from what it wants), Kiln writes 1 again before the next: hidden in every frame.

The renderer's per-instance setters (client 27234833; each `Instance(renderer, handle, 1)`, write when changed, mark the
instance dirty with flag 2; RenderScene forwarders `mov rcx, [rcx+0xa0]; jmp` at `0xf8340`..`0xf8490`):

| Setter | Instance field | Default (`0xfeacc`) | Game callers |
|---|---|---|---|
| `0x114190` SetGroups (span) | `+0x78` u8 highlight group | 0 | render programs (outlines) |
| `0x1144d0` SetTransparency (span) | `+0x7c` f32 | 0 | `dynamic_render_model` with the `Transparency` component, whose only writer is `client_cursor_entity`: the **build-placement ghost**; ag2 passes 0 |
| `0x113c60` SetDissolve (one handle, f32 in xmm2) | `+0x80` f32, 1 whole, 0 gone | 1.0 | `fade` (`0x325407`: Fade template, the Invisible state fades an entity out: FadeOut value 1 - t), `dissolve` |
| `0x113f60` SetDissolveEdge | `+0x84` f32 edge brightness | 1.0 | the same two (`Fade.*Settings.dissolveEdgeBrightness`) |
| `0x113fb0` SetDissolveMask (float4*) | `+0x88` offset xyz, 1/radius | (0, 0, 0, 1) | the same two (`dissolveMaskOffset`, `dissolveMaskRadius`) |
| `0x100c20` SetVisibilityMask (span, mask, bool) | `+0x114` u32 view mask | | ag2 (`hideMask` slots off) |

The first self view (32.37 build 3d3bf85f) used SetTransparency 0.65: the owner saw the armour as a flat dark silhouette
while the head, hair, weapons and back items drew normally (the transparency is the build ghost's path, which the
character shaders do not take; the weapons were other entities). The dissolve is the path the game itself uses to fade a
skinned creature out when it turns Invisible, and the 1_Player template carries the same `Fade` settings as the instance
defaults (offset 0, radius 1, edge brightness 1). SetDissolve also skips a value equal to the instance's edge
brightness. The template alone cannot enable the material effect.

## Hide settings: how the player's own Hide menu reaches PlayerState (0.2.0-dev.33.4) **[dis] [refl]**
Asked for V-Astra's HideGear (#suggestions 1581969161633013855): a write to `PlayerState.playerStateMask`'s Hide bits was
undone by the game on a hosted world, `Kept` false. Static RE, server 27235125 (the pinned 33.3 server) and client 27234833
(`598f0973`), headless Ghidra decompiles of the program and its helper.

**The copy.** `player_control_not_predicted` (server `0xd1720`, flags `0x200`; client program in the same registration, its call at
client `0x2e6e81`) runs per player and, for each one that passes its test of state flag `0x32` (50, `IsReadyForGameplay` in the
reflection's `keen::actor::StateFlag`), calls the helper `0xe0350` (client `0x2f5a00`) with the player's slot (call at `0xd17d1`). The helper sets each of five bits of
`PlayerState.playerStateMask` to the matching bit of `PlayerInput.fromClientSettings.flags`, XOR when they differ:

| Setting (`PlayerSettingFlags`, `PlayerInput +0x5b8`, 16-bit) | bit | PlayerState flag (`PlayerFlags`, `+0x34`) | bit | code (server) |
|---|---|---|---|---|
| `HideHelmet` | 6 | `HideHelmet` | 20 | `0xe048d..0xe04d6` |
| `HideUpperbodyArmour` | 7 | `HideUpperbodyArmour` | 21 | `0xe05a7..0xe0609` |
| `HideLowerbodyArmour` | 8 | `HideLowerbodyArmour` | 22 | `0xe0645..0xe06a0` (byte `+0x5b9`) |
| `HideFeetArmour` | 9 | `HideFeetArmour` | 23 | `0xe06d7..0xe071d` |
| `HideGloves` | 10 | `HideGloves` | 24 | `0xe04f1..0xe055e` |

`PlayerInput` is 1480 B; `fromClientSettings` (`keen::ecs::ClientPlayerSettings`, 16 B) is at `+0x5b4`, its `flags` (`PlayerSettingMask`,
`Bitmask16<PlayerSettingFlags>`) at `+4`, so `+0x5b8`. The same helper also sets `IsSpawned` (bit 0) and sends the spawn
event, unrelated to Hide. A search of the server disassembly for `+0x5b8` / `+0x5b9` operands finds the helper's five reads and
unrelated settings only (`DoStickyAim` `0xdd0d1`, `KeepTargetLockWhenSprinting` `0xd0307`, ...); the client has the same copy
(its `xor [reg+0x34], 0x100000` is at `0x2f5b86`). `PlayerInput` itself is filled by `players/InputApply` (server `0x604bb0` on
27235125) from the client's input packet; its `fromClientSettings` is part of every client packet.

So a write to `PlayerState`'s Hide bits lasts until the next step in which the program runs for that player, whatever wrote it.
The first write to a joining player can live a little longer (about 1.6 s on the hosted world of the report): the program's
state-flag test keeps the helper from running for a player until it passes. **[hyp]** That the test is `IsReadyForGameplay` and
the 1.6 s is that wait, not something in the settings; the reported timing was not measured against the flag.

**Why Kiln holds it in `PlayerInput`.** The client's setting is the only input to the copy, so Kiln's choices go there, in the server's
copy, at the one point between the game's input copy and its programs: `gameplay/DeliverEvents`, the point `players.client_action_hold`
already uses (`playerstate.cpp` `on_deliver_events_before`). `gear_visibility.cpp` `hold_point` rewrites the held slots of
`PlayerInput.fromClientSettings.flags` there every step for a live, matching connection; the other settings bits stay as the client sent
them. Nothing is written to the client or to its saved settings: a player's own Hide menu keeps showing what they chose. Layout
(offset of `fromClientSettings`, of `flags`, the five bit numbers) comes from kiln.types by name, `validate_settings_layout`.
A game update that moves or renumbers them is followed; one that removes them turns the hold off (no `HELD` flag, `Kept` honest).

**Auto-collect loose loot (1.0).** The same word carries `PlayerSettingFlags.AutoCollectLooseLoot` (bit 12 on the
builds read), which has no `PlayerState` copy: the server reads it from `PlayerInput` in
`player_control_action_sequence`'s area-loot step, which tags loose pickups near the player for `area_loot` to pull and,
at 0.5 m, sends a `LootInteractionEvent` with offer 0 and `bypassInteraction` (static reading of client 27093864 and
server 27094742, from Auto Loot's work; not read again on the newest builds). `set_auto_collect` holds the bit at the
same point as the Hide bits, resolved by name; `auto_collect` reads it from `PlayerInput`. Whether a joined client's
prediction world draws pickups by its own setting while the server holds the other value is not shown.

**What is not shown.** (1) Nothing here ran on a real client or hosted world: host tests with fakes only. (2) Which copy of
`PlayerState` a joined client's render reads for its own character. `render_equipment_models_ag2` (client world) reads `PlayerState`
with `read_opt`, and a client also runs `player_control_not_predicted` (flags `0x200`, not host-only `0x10`) in its prediction world
from its own settings. Two things point different ways: the owner's own `Hide.isHidden` reaches the owner's client from the server
(section above), but the prediction world rewrites `PlayerState`'s Hide bits from the client's own menu every step. Which copy the
owner's render reads for its own character is not shown, so the owner's own screen may keep following its menu. A hosted world's
host plays through its own client and prediction world, so it is the same case. If the owner's own armour follows its menu, the
missing half is a Kiln client writing the same slots into its own `ClientPlayerSettings`/`PlayerInput` in the prediction world
(`playerstate.cpp` already resolves that world); a server write cannot reach it. Kiln's hold ends with
`release_gear_visibility` (`PlayerStates.ReleaseGear`), the player leaving or the world stopping, and a request that kiln.world
turns down takes its own slots back. (3) The client's own persisted Hide
setting is not read or written.

## Water and somebody seated (0.2.0-dev.33.31) **[dis] [refl]**

The splashes of a player's own game are one client program, `water_fx` (client 27410447: update `0x323b20`; reads
`AnimationGraphSlotComponent` and `DynamicNetworkLocomotion`, writes `ClientWaterFx`). `ClientWaterFx` keeps what the last
frame was: `lastYPosition` (the hips' height, +0), `lastState` (a `LocomotionState`, +8), `flags` (+9:
`LandedInWater` 1, `RightFootForward` 2, `PlayJumpFx` 4, `JumpIn` 8).

- `0x2fd300` writes the height every frame and probes the water's surface from 1 m below to 1 m above the hips. Where there
  is water, `0x2fd750` decides: a splash that is waiting (`PlayJumpFx`) plays now. Then, only for the state **Falling**: a
  change into it asks for a splash in the next frame, and so does going down (the last height above this one) where none has
  been made in this descent; going up forgets that one was made. So somebody who counts as falling and bobs at the water
  splashes every time they turn downward.
- A seated rider counts as Falling for the whole ride (docs/re/rider-recovery.md), so each step of their mount did that.
- A change into or out of **Diving** plays its own effect, at once. **Walking** has the wading effect of the feet
  (`0x2fd9b0`), which a seated rider never is in.

Kiln's stage before the program (`RiderSplash`), for everybody the server says is seated: `lastYPosition` = minus infinity
(not coming down), `lastState` = the state they are in (no change), `PlayJumpFx` and `JumpIn` cleared (nothing waiting). The
program then writes the height and state of this frame as ever, so nothing is left behind after the ride. **[static]**: the
branches are read in the code of client 27410447; no splash has been seen or missed in a running game.

## Blows from a seat (0.2.0-dev.33.31) **[dis] [refl]**

`player_control_action_sequence` picks and runs a player's moves, on the server and ahead of it in the player's own game
(server 27410843: update `0xca800`; client 27410447: `0x2dfe60`). Two things in it go by one bit, `Grounded` (0) of
`Actor.currentState`, and a seated rider never has it: they count as Falling for the whole ride.

- **One blow in the air.** The server's melee start (`0xb7470`) takes no airborne attack while
  `PlayerState.airborneMeleeAttacksCount` (u8, +92) isn't 0, and counts one up after starting such an attack for somebody
  without the bit. The program puts the count back to 0 early in its run for whoever has the bit (server `0xcac2e`, client
  `0x2e028e`). So a rider's first blow was their last. The check (server `0xb7853`) is for every use of a melee weapon, its
  skill too, and a skill in the air counts as well (`0xb7f19`).
- **Which move.** Each variant of a move carries `SequenceRequirements` (u16), and the choice (`0x164110`) checks them
  against the same bit: `IsGrounded` (6) needs it, `IsAirborne` (7), `IsAirborne_Falling` (8) and `IsAirborne_Not_Falling`
  (9) need it gone, as does the check of bit 4 (named `IsAboveTarget`). So a held attack key gave the move for the air in
  place of the heavy blow.

For a seat with `RideSeat.GroundBlows` Kiln sets the bit in a stage before this one program and takes it off in a stage after
it (`RiderBlows`), while a key of `MainhandAction` (with `_Tap`, `_Hold`, `_Release`) is down in
`PlayerInput.fromClient.digitalInput` and none of `SpecialAbility`: a weapon's own skills include some for the ground alone,
a leap for one. The program writes `Actor`, so no other program reads it in between: nobody lands, steps or loses their
seat by it. For a blow the program then clears the count itself. A skill has no bit, so its count would stay and refuse the
next one: the stage before the program puts it back to 0 whenever it isn't, with a marked write of `PlayerState`, as the
game's own is.

Who reads the bit in the program besides these two: the special for somebody in the air (`0xb1cc0`, client `0x2c7d70`: left
out for whoever stands, so the ordinary choice runs), the glider's branch (`0x1c7010`: only while gliding) and the check of a
teleport's action (through `0x3b440`). By weapon: the four heavy sequences of a melee weapon ask for no state while they run,
so they go on once the bit is gone; a wand has only a jump attack that asks for the air, and gives its heavy spell with the
bit; bows, staves, food and tools ask for neither. Bows and staves are fired by `server_player_ranged_weapon` (`0xd9910`),
which reads `Grounded` itself and never sees Kiln's bit.

**[static]** for the reading of the code; the same stages in a mod's hands have struck from a saddle in a running game, with
the count held at 0. Kiln's own have not run in one.

## Wider player action holds and Cut mode (1.0.0) **[dis] [refl]**
Added for kiln#423 (`PlayerActions.Attack`, `Cast`, `Block`, `UseItem`, and `PlayerActionHoldInProgress.Cut`). Static only:
the signatures are in `sigdb/symbols/server.d/player-holds.json` (the same file serves the client, which runs both
worlds' programs), checked on server `27054986`, `27235125`, `27410843` and client `27063612`, `27234833`, `27410447`
by `native/services/players/tests/action_holds_sigdb_test.py`; the callbacks run against host fakes in
`input_callbacks_test.cpp`. Usage: `docs/kiln/services/player-state.md` ("Holding player actions").

**`player_control_action_sequence` (server and prediction), per player:**
- **Frame slots** (captured, not fixed): `ProgramContext*` at `[rbp + pcas.ctx]`; lazy component slots `Actor`
  (`pcas.actor`), `ServerConsumedPlayerInput` read (`pcas.consumed`) and `ActorInput` write (`pcas.actor_input`);
  `ItemRegistry*` at `[rbp + pcas.item_reg]`.
- **`playerHolds/ActionCut`** is before the call that resolves the input to an action, so it sees each player once a step.
  It reads `Actor.currentAction` (`playbackContext.state` bit `IsActive`, `triggerContext.triggerType` and `usedItem`).
- **`playerHolds/ConsumableStart` -> `ConsumableSkip`** and **`playerHolds/WeaponStart`** (skip: 16 bytes on, the same
  landing) are the two calls that start an action from a consumable and from a weapon, tool or empty hand. The game has
  paths of its own that reach that landing without the call. At the weapon call `rsi` is the `ItemInfo`.
- **`playerHolds/SpecialAbility` -> `SpecialAbilitySkip`**: the branch that tests the special ability input; the skip is
  the branch's own "not pressed" exit.
- **Block** has no start call of its own to skip: Kiln clears `PlayerInputType::Block` (bit 30) in
  `ServerConsumedPlayerInput.inputConsumer.logicalStates`. The same input aims a ranged weapon with the right mouse button
  (see "Aiming" in [game-input.md](game-input.md)), so a block hold can stop that aim too.

**`server_player_ranged_weapon`** (`playerHolds/RangedUpdate`, on the call to the state machine's update): `r12` =
`ProgramContext*`, `rcx` = the state machine (byte 0 `keen::ranged_weapon::State`: Holster 0, Aim 1, AimAndCharge 2,
Fire 3, FireEaseOut 4), `rdx` = `keen::ranged_weapon::Input` (aim, charge, fire, specialAbility), `r8` =
`WeaponParameters*` (`weaponType` at +0: Bow 0, Staff 1, Wand 2), `r14b` = force holster. Let-finish clears the input
in Holster and Aim, keeps a charge or shot going and never starts a new one; cut also forces the holster.

**What Attack and Cast are.** The item's `ItemInfo.equipment.slot` (`keen::EquipmentSlotType`): Invalid, MeleeWeapon,
Tool and BuildTool are Attack; Spell is Cast; Consumable (36) is UseItem. Bows and staffs share RangeWeapon, wands and
thrown weapons share MidRangeWeapon, so those two follow the `weaponType` the ranged program last saw for that player
(not known yet: RangeWeapon is Attack, MidRangeWeapon is Cast). The special ability is Attack before it starts.

**What Cut ends.** A running sequence is classified by `keen::actor::ActionSequenceTrigger`: Block and Parry (Block),
Evade (Dodge), Glider (Glider), and Primary, Primary_Tap, Primary_Hold, Heavy, Secondary, Tool and SpecialAbility by the
used item. Every other trigger (HitReaction, so a stun's own stagger; Death, Respawn, Jump, Sit, Climb, Interact,
ExternalAbortAndOverride) is left alone. To end one, Kiln takes the writable `ActorInput` and calls the game's own
cancel (`playerHolds/CancelAction`, `ExternalAbortAndOverride`), as the game does itself in this program.

**`1_Player` hit reactions (`HitReactionBehavior`) [data]** (read from the game's content, build 27410843):
- `LongStun` points to `Enemy_Hit_Reaction_Stun5s_Long`: 5.0 s, with a `SpawnEntityEvent` at 4.37 s. It would outlast a
  short player stun, so `StatusControl.Stun` does not use it on players.
- `TrapStun` points to `Player_Hit_Reaction5_TrapStun`: 1.1 s, the same three stun animations, no spawn event. A player
  stun plays this once as it starts; the hold, not the animation, lasts for the status's time.
- `Heavy` is `Player_Hit_Reaction3_Heavy` (1.6 s), `Medium` is `Player_Hit_Reaction2_Medium` (0.97 s).

**Not seen in the game:** the six new hooks on a running server or client, the client's prediction of the wider holds and
of Cut, and how the trap stagger looks on a player.

## Ranged weapons on a viewing client

Static read for 1.0 on client 27410447. Addresses below are client RVAs. The program and type
catalogs for that build and server 27410843 agree. See also [the scheduler's replication
rule](network.md) and `native/services/characters/tests/ranged_sigdb_test.py`.

* **Other players.** The scheduler (`rules/ComponentUsage`, 0x9faee0) marks a component for
  replication when a server program writes it and a client program reads it. Program 200,
  `server_player_ranged_weapon` (flags 0, 0x2eefc0), writes `NetworkRangedWeapon` and
  `SlotSelection`. Program 589, `client_player_ranged_weapon` (flags 1, descriptor 0x1e62730),
  reads the former for each matching entity. There is no local-player test. At 0x2b8308
  it reads the state byte at +0, sets `ClientRangedWeapon` +1 on change at 0x2b836e and
  copies the state to +0 at 0x2b83b4. Spell charge effects read the weapon owner's
  component through `other_read` (0x31cda0 and 0x31d2d0). This is the ordinary client
  channel. A viewer still needs the server to send that entity.
* **An idle weapon in hand.** The authority and prediction build the held visual. A remote
  viewer receives the child entity. In `equipment_visuals` (279, 0x38d070), 0x38d383 calls
  0x388dc0. At 0x389548 the main hand takes `SlotSelection.actionItem.itemId` (+0xb0)
  when nonzero, else the bar (0x389573, two page ids +0xa0, index +0xc0, eight stacks per
  page). 0x389621 checks the item equipment slot for visual 23. The call at 0x38d42c
  updates the child (0x38b710). 0x38d46a and 0x38d474 read the visual's primary set
  (+0x168), written to `EquipmentAnimationSets` +0 at 0x38d548. Bow, Staff and Wand are
  distinct there even at Holster. Kiln uses this set and the selected item at Holster.
* **Quick aim.** 0x47d120 selects through 0x47b720, with the other candidate for a held
  wand (0x47c3c0, MidRangeWeapon 4 versus RangeWeapon 5). The ranged update calls
  selection at 0x2ef149, advances the state machine (0x47e840) at 0x2ef225, then switches
  at 0x2ef296. Aim (0x2f0cbc) copies the trigger instance from +0x54 to `SlotSelection`
  +0xa8 at 0x2f0ef5. The common writer at 0x2f154c puts the instance at
  `NetworkRangedWeapon` +0x30. Its item is at +0x38 and weapon type at +8. Quick aim
  sets the action item as part of Aim. A bar selection can have put the weapon in hand
  earlier. The old trigger alone is unreliable at Holster.
* **Frame order.** 0xa26e80 calls prediction (0xa080f0 at 0xa26ff8), then 0x97e250, then
  the client SimStep (0xa334b0 at 0xa2703e). The tick flag can be false (0xa2702d).
  Sample the local prediction once after replay, before client programs including
  `render_equipment_models_ag2` (627). Read the client world for other players and
  when local prediction is absent. The two copies can differ. A correction can change the
  hand again. Whether the child and its owner's change reach another client in the same
  frame, and when a try-on disappears on screen, still need a two-client test.

## Signatures
`sigdb/symbols/server.d/players.json`, unique on server 26430253 and 26404334 and client 26430625:

| Symbol | Server | Client | Feature |
|---|---|---|---|
| `players/TypeByHash` | `0x7e15d0` | `0x8de860` | `players.reflection` |
| `players/ActionReset` | `0x34040` | `0x2170a0` | `players.action_cancel` |
| `players/SubSequence` | `0x932930` | `0xe8b7f0` | `players.sequence_names` |
| `players/InputApply`, with SimStep's call order (`@players/SimStep.input`, `@gameplay/SimStep.deliver`) | `0x600ff0` | not ported | `players.client_action_hold` (hooks `gameplay/DeliverEvents` `0x6c2300`) |

Used from other files when present: `GetComponent`, `GetEntityTransform`, `items/ItemRegistryFind`, `gamedata/GetBuffType`. Field offsets and names come from reflection at run time, so a moved field needs no signature change. A symbol that does not resolve turns that one feature off, with a line in kiln.log.

## Open questions
- Which gate keeps item use from starting on a character with no client (`0xb1410`). A real client passes it. For the main hand a press alone starts no blow with a weapon that has a heavy one: `docs/re/labbot.md`, "Blows and guards".
- What a client shows when the server cancels a sequence it predicted (manual test).
- What a client shows when the server refuses a client action: an equip (not predicted) and an inventory move (predicted). Whether holding every client action one step is noticeable (manual test).
- Whether `Actor` and `DynamicLocomotion` in a joined client's prediction world always hold the local player, and how far they run ahead of the server (manual test).
- Which writer sets `Blocking` for players outside the four sequences (none found in the code).
- Hide settings (0.2.0-dev.33.4), real hosted world and joined client: that a held slot stays hidden/shown on the owner's own screen
  and on others' (above, "What is not shown"), and that the player's menu keeps its own value.
- Invisible players (0.2.0-dev.32.37), real game: full local hiding and restoration, whether the server's tracked write
  of the weapon entities' `Hide` replicates (expected because `Hide` has the replication bit),
  whether a server world's entities really lack `VisualEquipment` (inferred from its client-only flag; the server's pass
  over a pair's daggers does not need it); the name plate (above).
