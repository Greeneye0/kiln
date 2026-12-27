# Player rules: the building fly mode, the build cursor, building costs, mining damage, the Shroud timer, gliding, the collision step

Where the game decides what a player may do and what it costs, and where Kiln.Rules changes it
(docs/kiln/services/rules.md). Dedicated server Steam 26430253 (`f0d824be…`), client 26430625 (`5d9ef2f1…`), both svn
1287369. RVAs are the server's unless marked "client"; image base `0x140000000`.

Sources: the game's reflection (`tools/kfc` types), the program catalog of the server exe, Ghidra 12.1.2 headless
decompiles and capstone over both executables, the offline resolver (`tools/sigport/sigdb_check.py`) on both, and a
lab server with a spawned player character and no client (`mods/tests/rules-test`).

Tags: **[refl]** reflection, **[dec]** decompile, **[dis]** disassembly, **[cap]** sigdb typed-hole capture,
**[rt]** seen in the lab, **[hyp]** not proven.

## Short answers
- **The game's fly mode is the building spark.** Pressing the fly key in build mode (`PlayerInputType.BuildingModeFly`
  39) spawns `2_Player_Building_Spark`, an actor with locomotion state `BuildingFlying` (11), stores it in
  `PlayerState.buildingSparkEntityId` (+0x50), and from then on hands the player's input to the spark. The character
  stays behind, in the `Sitting` actor state (bit 9) unless in water. The camera follows the spark
  (`CameraId::PlayerCameraBuildingFlySparkMode`), and so does `PlayerFocus` (what the server streams around).
  **[refl] [dec]**
- **The claim gate is one decision in `player_control_action_sequence`,** on both sides (it runs in the server world
  and in a client's prediction world): the cursor is near a building zone (`IsNearBuildingZone`), the player is not
  dead or gliding, their user group has the building permission (bit 2 of `BasicPlayerInfos.permissions`), and they
  know the fly-mode unlock (a knowledge id). The same decision ends the flight: false (for example after leaving the
  base), the fly key, cancel, or a hit. **[dec]**
- **Any teleport of the player ends the flight** (the program reads an optional `Teleport` component), so the
  character can be brought to where the flight ended, not carried along during it. **[dec] [rt]**
- **Kiln changes the decision, not its inputs** (a mid hook where it is made, `rules/FlyGate`): a player with
  `FlyAnywhere` gets "allowed" unless dead or gliding. No zone, permission or knowledge is changed or granted.
  **[cap] [rt]**
- **The build cursor's refusals are one bit set** (`keen::ecs::CursorFlag`), computed by one function both cursor
  programs call (`rules/CursorFlags`). A building action runs only when the flags are 0. Kiln clears the bits a
  player's rules waive, after the game computed them. **[dec] [cap]**
- **What placing takes is a materials list** handed to `ApplyMaterials` (`rules/ApplyMaterials`): one block per cell a
  blueprint fills, the prop item for a prop. The same function gives materials back (dismantle, undo, terraforming
  loot); Kiln scales the list only for calls from the four building programs. **[dec]**
- **A dig's strength is one function per hit and material** (`rules/TerrainDamage`): `setup[hardness] x the server's
  miningDamageFactor x the class modifier`. Kiln multiplies its result for the player whose `TerraformImpact` runs on
  the thread. **[dis]**
- **"Needs a Flame Altar nearby" is the server's cursor zone test,** not the cursor flags: `server_cursor_no_prediction`
  asks the build-zone system once and the game copies the answer to the actor state and the replicated cursor, which
  the hammer's HUD, the client cursor and the fly-mode gate read. Kiln answers "yes" there for `BuildOutsideBases`
  (`rules/ZoneFlag`). The other in-world refusals (no-build zones, enemies nearby, the Shroud) are cursor flags only and
  were already cleared. **[dec] [dis] [rt]**
- **The Shroud timer is `FogResistance`** (whole seconds), drained by `fog_resistance_update` in the server world; the
  HUD shows the replicated value. Kiln picks the game's "no drain" or "recover" branch for a frozen player
  (`rules/ShroudDrain`). **[dis] [rt]**
- **Gliding is predicted:** the glide step, its gravity and its stamina run in the server world and in the client's
  prediction; Kiln's three glider hooks give the same result on both sides from the same rules and input. **[dis]**
- **Vitals and water need no hook:** Kiln.Abilities' attribute writes (health, stamina, mana) and Kiln.Items' refill
  policies (water) already go through the game's own paths.
- **The game can switch a character's collision off itself:** `resolve_actor_collider`'s per-entity step reads
  `MovementCollider.isEnabled` first; off, it clears the collision results and leaves the position where the velocity
  step put it. Kiln's NoClip holds that switch off during the call for a flying character with the rule, on both
  sides. The game does not push a character out of solid ground: inside rock it falls through (section 8).
  **[dis] [rt]**

## 1. The building fly mode

### 1.1 What it is **[refl] [dec]**
| Piece | Where | What |
|---|---|---|
| Input | `PlayerInputType.BuildingModeFly` (39), `input_mapping` action `BuildingModeFly` | a held key; `CancelAction` (13) also ends it |
| Spark | template `2_Player_Building_Spark` (`f3b1b68d-c96f-4f4a-a248-507524ee64ac`, GUID bytes at `.rdata 0xbe3b30`, client `0x15298e8`) | Actor, ActorInput, Locomotion, Movement, MovementCollider, NetworkLocomotion, `PlayerBuildingSpark` (1 byte marker), Vfx, sounds (`PlayerBuildingSparkSfx`) |
| Link | `PlayerState.buildingSparkEntityId` (+0x50, `PlayerState` 96 B) | 0 = not flying |
| Locomotion | `LocomotionState.BuildingFlying` (11) | the spark's initial `Locomotion` byte (`mov byte [rbp+0x59], 0xb` in the spawn) |
| Program | `player_control_building_fly_mode` (#254, `0xcd080`, flags 0x200) | per flying player: copies the player's `ActorInput` into the spark's (other-write), resets the player's own movement input, and writes `PlayerFocus.position` = the spark's position |
| UI | `FbUiCoverStyle.FlyModeEnter` / `FlyModeExit`, `FbUiLocaHudBuilding.buildFlyModeActivated` | events `0x95da80e9` (enter) and `0x21d0e859` (exit) sent by the two functions below |
| Rules elsewhere | `SequenceRequirements.NotInBuildingFlyMode`, `InteractionOffer.allowedAsBuildingSpark` | sequences that need the player out of it; interactions a spark may use |

- **Enter** (`0xae050`): spawns the spark through the queued create (`0x5fb340`) at the player's position plus an
  offset along the player's rotation, with `CurrentTransform`, `Actor` and `Locomotion` initial data; stores its id in
  `PlayerState+0x50` (marked written); sets the player's `Actor` state bit 9 unless it is `FloatingOnWater` or
  `UnderWater`; sends the enter cover event. **[dec]**
- **Exit** (`0xaebe0`): gives the spark a 0.25 s `LifeTime` (queued component add, hash `0xf22c253c`), clears the
  player's bit 9, sends the exit cover event. **[dec]**
- The cursor function treats a flying player as valid (`PlayerState` flying: no "invalid transform" bit, 2.1).

### 1.2 The gate **[dec] [dis]**
In `player_control_action_sequence` (#248, update `0xc8c40`, flags 0x200: the server world and a client's prediction
world; client `0x2dcca0`):
```
perm   = BasicPlayerInfos[player-1].permissions                      0x163040(out, player, BasicPlayerInfos)
allowed = ActorStateTest(actor, IsNearBuildingZone 54)               0x3b7a0, the actor slot at [rbp+0xa8]
          && !actor has Dead (7) or HangGliding (37)                 0x3ab40 with mask {7, 0x25}
          && (perm & 4)                                              the building permission
          && knows(0xbe3cfc's knowledge id)                          0x94c480(id, player knowledge, registry)
          -> bl                                                      0xc96e8 mov bl,1 / 0xc96ec xor bl,bl; merge 0xc96ee
if not flying:  fly key pressed -> if allowed: Enter (0xae050); consume the key
if flying:      spark gone -> PlayerState+0x50 = 0
                end = !allowed || [rbp+0xa0] != 0 || fly key || cancel key || a matching event without flag 0x4000
                end -> Exit (0xaebe0); consume both keys
```
- `IsNearBuildingZone` comes from the cursor: `server_cursor_no_prediction` sets `ServerCursor.serverFlags` bit 2 from
  `0x94be60(BuildZoneSystem, position)`, and `network_cursor` copies it into the actor state. So leaving the base ends
  the flight from inside the same decision. **[dec]**
- The client has the same code at `0x2dd725`..`0x2dd74e` (same frame offsets: entity id `[rbp+0x6dc]`, actor
  `[rbp+0xa8]`). **[dis]**

### 1.3 Kiln's change **[cap] [rt]**
`rules/FlyGate` = the merge point (`0xc96ee`, client `0x2dd74e`): a mid hook runs before `mov rcx,[rbp+0x2b0]`.
- `rdi` holds the ProgramContext; `JobStorage(*ctx) + storage.kind` gives the world kind (0 = the server world, a
  client's own worlds otherwise); `[rbp+0x6dc]` the player entity (`rules/fly.entity`, captured from the
  `CurrentEntityId` call before the gate); `[rbp+0xa8]` the actor (`rules/fly.actor`, captured from the
  `IsNearBuildingZone` test).
- When `bl` is 0 and the player has `FLY_ANYWHERE` (server: by entity; client: the local player's rules), and the
  game's own state test says neither Dead nor HangGliding, `bl` becomes 1. Enter and every later step then run the
  game's own code; the end conditions other than "not allowed" stay.
- Ending the rule makes `bl` 0 again, so outside a base the game itself ends the flight in the next step.

**Lab** (`mods/tests/rules-test`, a spawned `1_Player` 160 m outside the base, the input bit set in `PlayerInput`):
see docs/kiln/services/rules.md, "Lab results".

### 1.4 The character during a flight (Kiln.Rules, managed) **[rt]**
The game leaves the character sitting where the flight began, and **any teleport ends the flight**: the program reads
an optional `Teleport` component (`[rbp+0xa0]`, read_opt `Teleport`) and ends the mode while one is pending. Lab: a
Teleport added to the character 4 steps into a flight ended it in the next step. So Kiln does not move the character
during a flight. With `FlightCarriesBody`, when the spark goes (any reason) Kiln teleports the character to the
spark's last position, on the ground a voxel column read finds below it (the game's ground search only looks near
its target: a landing 88 m above the ground stayed in the air in the lab), and keeps it invulnerable until it has been
grounded for 12 checks (60 s at most). Corrected 2026-11 (dev.28 RE, S26430253 `f0d824be…`, C26430625
`5d9ef2f1…`) [static] [lab]: direct marked-transform writes are not the only route. Runtime EntityAttachment or
ServerSlotAttachment carries a rider in the same step without Teleport; both have scale/client-prediction caveats.
This has not been integrated with FlightCarriesBody here. See [mounts.md](mounts.md).

## 2. The build cursor **[dec] [cap]**

### 2.0 "Near a building zone": one server test **[dec] [dis] [cap]**
`server_cursor_no_prediction` (#116, `0x9cbd0`, client `0x297840`) asks `IsInBuildZone(BuildZoneSystem, cursor
position)` (`0x94be60`, client `0xea4c10`; its only caller) and stores the answer in `ServerCursor.serverFlags`
(+0x69) bit 2 (`ServerCursorFlag.IsNearBuildingZone`; bit 3 `CanUndoBuildingAction` is decided right after from it and
the player's undo record). `network_cursor` (#118, `0x9c810`) copies the flags into the replicated
`NetworkCursor.serverFlags` (+0x31) and bit 2 into the actor state (`IsNearBuildingZone`, 54, `Actor+0xbf8` bit 54),
both marked written. Everything else reads one of those two:
- the fly-mode gate (1.2), the hookshot targeting (`player_update_hookshot_targeting`, `0xd53c0`: an item's in-base
  targeting byte +0x127 instead of +0x125) and three more state-54 tests on the server (`0xcbee6`, `0xddbae`,
  `0x1bb4d2`, not followed);
- on the client, the HUD: `0x3c47b0` (a `player_ui` helper) turns `!NetworkCursor.serverFlags.IsNearBuildingZone`
  into the hammer's hint **"Needs a Flame Altar nearby."** (loca tag `0x904933e6`, `FbUiLocaHud.multiTool`
  (`FbUiMultiToolMenu` +0x2d0) `.needsFlameAltarHint` +0xa0), and `0x3c4160` (case 0x5c) gates a UI action on the same
  bit. The cursor's own "Needs building area" (`0x8a3deb3c`, `FbUiLocaHudBuildFeedback.cursorOutsideBuildZone`) is
  cursor flag 1.

So clearing cursor flag 1 alone (2.1) is not enough: the hammer still says it needs an altar. Kiln's change is at the
test: `rules/ZoneFlag` is a mid hook right after the `IsInBuildZone` call (`0x9cfaf`, client `0x297c1f`, the hosted
world); `al` is the answer and `r12` the ProgramContext (the program passes it to `CurrentEntityId` a few
instructions later). For a server-world player with `BUILD_OUTSIDE_BASES` a "no" becomes "yes", so the actor state, the
replicated cursor, the HUD and the fly-mode gate all see the player as inside a base. Side effect, by design: the game's
own fly mode then works for that player outside bases (the gate's zone test passes); `FlyAnywhere` stays the rule for a
player who may fly but not build. Server world only: a joined client gets the result through `NetworkCursor`.

### 2.1 The flags function
`rules/CursorFlags` (`0x9fb20`, client `0x29bfb0`) `void (u32* flags, CursorCtx* ctx, Query* q, i64* transform, u8, u8,
u32)`: `0x9e850` (the main checks), then bit 0 (invalid transform) from the actor state unless flying, bit 12
(missing materials) from `0x99750` (client `0x28ab60`), bit 8 (area occupied) from a collider query.
- Callers: `server_cursor_no_prediction` (`ServerCursor.primaryFlags` +0xC and `secondaryFlags` +0x10) and, on the
  client, the same function from `client_cursor` (`ClientCursor` +0x80 / +0x84) and the hosted world's server cursor.
- The cursor context's first qword is the ProgramContext (both programs, both executables), so the current entity
  comes from `CurrentEntityId(ctx)` and the world kind from its job's storage.
- A building program runs its action only when `0x393f0` gives 0: the primary or the secondary flags, by input. The
  terraform impact makes the same test for a player's stroke (S `0x18e8d9`): nonzero flags end it with BuildFinish's
  failure before any terrain work.
- Bit 12 per input (0.2.0-dev.30.8, kiln#133, S `0x9a5b0` / `0x99750`, read-only static [dis]): each input has its own
  query; the builder copies the held item's `equipment.cursorConfig.checkRequiredMaterialsOnPrimaryAction` (ItemInfo
  `+0x1a4`) into the primary query `+0x47` and `...OnSecondaryAction` (`+0x1a8`) into the secondary one. Only with
  that byte set does `0x99750` run: an item with `voxelObject` (`+0x458`) or `terrainVoxelObject` (`+0x468`) takes the
  voxel-object branch (a blueprint registry lookup by item id: no entry passes; with one, no material in the query sets
  the bit, else the blocks needed are compared with stock); otherwise an `IsTerraformer` item needs the query's material
  (`[query+0x68]`, the builder's fourth argument; none sets the bit) and its stock. `Building_Overgrowth_Shape_Small`
  checks on primary (its Add) and not on secondary (its Remove). A Kiln tool brush carries a `terrainVoxelObject` and a
  blueprint registry entry, so a Remove asking on its input has no material and always sets the bit; it turns the
  check off on an input bound to a Remove. The two bytes gate nothing else: the server cursor's only other read of them
  (S `0x9daa8`) computes the float CursorFlags hands `0x99750` alone (its seventh argument, `[rbp+0x90]`).
- **Where Kiln hooks it (0.2.0-dev.31.13): `rules/CursorFlagsStored`, entry + `0xfa` (S `0x9fc1a`, C `0x29c0aa`), not the
  entry** [dis]. The function stores the flags with bit 12 decided (`mov [rbx], edx`, + `0xf8`) and every path passes the
  next instruction (`cmp byte [rdi+0x54], r15b; jne`: no branch before it jumps past it, the one `ret` is after it);
  after it the game only ORs bit 8 into `[rbx]` (the collider query; cleared by the later site since dev.32.2). There `rbx` is the flags
  pointer and `rsi` the cursor context (`mov rbx, rcx` / `mov rsi, rdx` at the entry, the only writes; rsi is the material
  check's `rcx` right before the store). kiln-rules clears the waived bits in `[rbx]`; the patch moves the cmp and the
  jne (10 bytes). Until 31.13 Kiln hooked the entry (a 5-byte jump installed when kiln-rules loads): Building Tools 0.34.0
  finds this function by its first 42 bytes once, 4 s after its DLL loads, and then redirects the game's calls to it (four
  on the client, two on the server), so its "overlap objects" stayed off next to Kiln (XHL, 2026-11-25). Its
  `MissingCall` signature (the material check's call and the store, + `0xe2` .. + `0xfa`) ends right before Kiln's site.
  Other code seen on this function in players' `hooks.json`: Unified Tweaks Live's patch at the epilogue (+ `0x27f`, 8
  bytes) and CarryOn's jump at the entry; both are clear of the site. `native/services/rules/rules_sigdb_test.py` checks
  all of this on both executables, `cursor_hook_test.cpp` runs the hook and Building Tools' lookup without a game.

The bit numbers below are server 26430253's and client 26430625's. kiln-rules takes them from the running build's own
reflection by name (`native/services/rules/game_bits.h`, kiln.types, since the game update of 2026-12-01): server
27054986 split `NoPermission` into `NoPermissionItem` 14 and `NoPermissionMaterial` 15 (both cleared by
`IgnoreBasePermissions`) and moved `DisableCursor` to 16, `MaxTameAnimalCountReached` to 17 and `CursorInsideWater` to 18.

| Bit | `CursorFlag` | Kiln rule that clears it |
|---|---|---|
| 1 | CursorOutsideBuildingZone | `BuildOutsideBases` |
| 2 | CursorInsideFogZone | `BuildInShroud` |
| 4, 5 | CursorInside(Lenient/Strict)BuildInhibitorZone | `IgnoreNoBuildZones` |
| 3 | CursorTooFarAway | `IgnoreTooFarAway` (since 0.2.0-dev.32.2) |
| 8 | AreaOccupied | `IgnoreAreaOccupied` (since 0.2.0-dev.32.2) |
| 10 | InvalidSurfaceNormal | `IgnoreSurfaceAngle` (since 0.2.0-dev.32.2) |
| 11 | InvalidCursorVoxelMaterial | `IgnoreTerrainMaterial` (since 0.2.0-dev.32.2) |
| 17 | CursorInsideWater | `BuildInWater` (since 0.2.0-dev.32.2) |
| 9 | EnemiesNearby | `IgnoreEnemiesNearby` |
| 12 | MissingMaterials | `BuildCost` 0 |
| 14 | NoPermission | `IgnoreBasePermissions` (denied unless the server's rules.json allows it) |
| others | invalid transform, altar and water-source limits, not unlocked, disabled, tame-animal limit, save and factory budgets | never |

#### Additional placement waivers (since 0.2.0-dev.32.2) **[dis] [cap]**
Both pinned executables were read as data. The main checks (S `0x9e850`, C `0x29ad70`) start with
`and [flags], 0xfffc9581`, preserving bits 8 and 10 from the client pre-pass. They set bit 3 at
S `0x9ecb2`/`0x9efd2`, C `0x29b1d2`/`0x29b45d`; bit 11 at S `0x9ed11`/`0x9ed3b`,
C `0x29b231`/`0x29b25b`; bit 17 at S `0x9ea1a`, C `0x29af3a`; and bit 8 at
S `0x9ed1a`/`0x9f12b`/`0x9fa64`, C `0x29b23a`/`0x29b5bb`/`0x29bef4`. These precede the stored-flags hook.
The client pre-pass (`0x2994d0`) sets bit 10 through `0x29c250(flags, 10, value)` at `0x299b5c`
and derives bit 8 from it. The dedicated server has no local client pre-pass.

Two more hook sites close the later paths:
- `rules/CursorFlagsOccupied`, CursorFlags +`0x252` (S `0x9fd72`, C `0x29c202`): after the collider's
  OR of bit 8 at +`0x24c`, where its branches meet. The moved seven bytes are `xor r8d,r8d; lea rcx,[rbp-0x60]`;
  `rbx` still points to the flags and `rsi` to the cursor context. It does not overlap Unified Tweaks Live at +`0x27f`.
- `rules/CursorReported` (S `0x9ded8`, C `0x298b58`): after the server cursor program merges the player's
  ClientCursorInput primary/secondary flags (ClientPlayerInputData +`0x2f8`, flags +`0x70`/`0x74`). It ORs
  bits 0, 10, 15 and 8 into ServerCursor +`0xc`/`0x10` after both CursorFlags calls. The moved instruction is
  `mov rcx,[rbp+0x118]` (seven bytes); `rax` is ServerCursor and `rbp+0x520` the cursor context.
  Captures `rules/cursor.primary`, `.secondary`, `.cctx` guard the layout. The effective **server** rules clear
  waived flags here using server rules, not the client’s policy.

The existing cursor host tests cover unrelated bits, per-player decisions, both new sites and unavailable sites;
`rules_sigdb_test.py` resolves and disassembles both exes. Placement programs may have independent checks after the
cursor; those were not proven in a real game.

### 2.2 What else a placement checks **[dec] [hyp]**
`player_building_blueprints` (`0xc4410`): the cursor's error code must be 0 (2.1); with an undo storage it needs the
player's undo record (`0x230fb0` → `0x230260`); then the cost (3), `PlaceBlueprint` (`0x225c10`), `BuildFinish`. Whether
a player outside every base has an undo record was not followed: if not, a blueprint placed outside a base fails
there even with the cursor clear. Manual test.

The game saves voxels only inside bases (docs/re/build.md); `KeepBuildsOutsideBases` adds the 16 m chunks around a
placement outside bases to Kiln.Build's kept regions.

## 3. What placing costs **[dec]**
- `player_building_blueprints` dry-runs the placement (`0x228f30`) into a materials list: one block per blueprint cell
  that lands on air or a replaceable cell (docs/re/building.md 1.2).
- `rules/ApplyMaterials` (`0x22d480`, client `0x495f20`) `bool (CostCtx* c, {Entry* ptr; u64 count}* list, u8 take)`:
  `c+0` mode (0: the server's inventory transaction at `c+8`; 1, 2: the prediction's), entries of 0x18 bytes with the
  item at +0x10 and the count at +0x14. `take` 1 removes the list (`0x199c80`), 0 adds each entry (`InventoryAddItems`).
  The acting player is the transaction's operator (`items/tx.operator`, +0xe0).
- Call sites: blueprints `0xc4b4b`, place prop `0xc6be4` and `0xc6c41`, undo `0xc72f0`, dismantle `0xc585c`, `0xc5e25`,
  `0xc5f7e`; also impact natives (`0x17bb89`, `0x189f57`) and terraforming loot (`0x18f1d0`, give).
- Kiln's hook takes the caller from its return address: `RtlLookupFunctionEntry` and the chained unwind info give the
  primary function, compared with the update functions of `player_building_blueprints`, `_place_prop`, `_undo` and
  `_dismantle` read by name from the server world's program table (`world/programs.*`). Only those calls are scaled:
  `take` by `BuildCost`, give by `BuildRefund`. Counts round to the nearest whole item; an empty list succeeds.
- Terrain placed with the construction hammer is a blueprint shape (docs/re/building.md 1.2), so it is scaled with the
  blocks. Not scaled: crafting (`handle_crafting_events` → `CraftRecipe` `0x210f00`; kiln.gameplay hooks it),
  terraforming loot, the two impact natives (`0x17b8d0`, `0x189ce0`; what they buy was not followed). A client's
  prediction (mode 1, 2) is not changed: a client may show the items leave and come back.

### 3.1 The storage-chest upgrade (svn 1287369)
Upgrading or converting a storage chest in place does not go through `ApplyMaterials`. `UpgradeStorageAction` (server
`0x1a5af0`, the function that logs `[UpgradeStorageAction] Could not find recipe info with ID %k`) calls the inventory
payment directly at `0x1a74a6` (client `0x4061a6`): `InventoryPay(transaction, costs {ptr, count}, owner, multiplier,
extra)` (server `0x199c80`), 0 when paid; the action goes on only when it returns 0. The same payment is what
`ApplyMaterials` uses to take (`0x22d55d`), plus five other callers. Kiln hooks the payment and waives only the call
whose return address is the upgrade's (`rules/UpgradeStoragePaid`, feature `rules.storage`) for an owner with
`BuildCost` 0: it returns 0 and nothing enters the transaction. The transaction operator must be nonzero and match
the payment owner; `items/tx.operator` is an independent storage-feature dependency. Installation verifies that the
resolved return address follows a direct call to the resolved payment. Missing or ambiguous signatures disable only
`rules.storage`. In a lab (`labs/blocks.furniture-kinds`, server build 27410843) a bot without the ingredients upgraded three chests
with `BuildCost` 0.

**What it does to the chest** (server build 27410843, `inventory_actions` `0x1a8db0`, this part `0x1aa4da` to `0x1ab345`)
**[dis]**. The action in `PlayerInput`: storage entity `+0x10c`, target template GUID `+0x110`, recipe id `+0x120`, ingredients
`+0x124`, version `+0x144`. After the payment it copies the old chest's `InventorySetup` with `isInitialized` 0, spawns the
template the action names (`0x1aad2d`; the server compares it with nothing), makes the new entity the owner of the pages and destroys
the old one. `UsedItem` is what the recipe makes. `inventory_setup` (`0x1ab4b0`) then takes `genericSlotCount` from the new template's
`InventorySetupOverwrite`; `availableSlotCount` stays the old chest's. Its page maker (`0x1a0e10`) counts down by 8 for each page
of the chest without stopping at 0: with more pages than the new count it fills all 16 links. In the lab a chest of 48 slots, upgraded
to the game's 32, had 128 slots with a generic count of 32, and its item in slot 47 was still there after a restart. A chest of exactly
8 slots is its own page (`0x1a0e96`), and the new chest becomes the page in its place: in the lab its items stayed. Whether a player's
screen shows slots above the generic count is unknown.

An inherited `UpgradeStorage` is omitted from a mod's chest unless its author sets a field of it. This changes the template.
The client button itself has not yet been seen in a real game. In particular client build 27410447 at `0x40b497` handles the
action on a host. The popup is in a different function (`0xd05e40`). An older client can still supply a target. When
`gameplay.container_ops` is available the server's `ContainerActionEvent` handler cancels upgrades of those stripped templates.
In Pre, `protect_pre` → `ops_pre` → `scan_one` consumes a canceled version before the game's check at `0x1aa510` and payment
at `0x1aa84d`. The same decision applies to held inputs through `t_held_decide`.

## 4. Mining damage **[dis] [dec]**
`rules/TerrainDamage` (`0x22c970`, client `0x495410`) `{u8 error; u32; float damage}* (out, settings, setup, u8
hardness, u8 class)`: `setup[hardness]` (5 categories), times `miningDamageFactor` (`0x93df20`: the server settings'
float at +0x30), times the class modifier. Callers are the four voxel kernels (`0x227c6f`, `0x2285f5`, `0x22938b`,
`0x229493`), all inside the `terraforming` impact native `TerraformImpact` (`0x18e0b0`, client `0x3ecd30`) on the same
thread. Kiln notes the impact's player argument (arg 0, read as kiln.gameplay does) in a thread-local around
`TerraformImpact`, and multiplies a non-zero damage by the player's `DigDamage`. Zero damage and unbreakable materials
(no table entry) stay. Explosions pass no player and are never scaled.

### 4.1 Tool radius and "mine any" (since 0.2.0-dev.32.16) **[data] [dis]**
- **The hit's arguments.** `TerraformImpact` is the impact native `terraforming` (node `Terraforming`, 9 arguments;
  `tools/impact/data/natives.json`, the vanilla programs' bindings): 0 `root` (`ecs.EntityId`, the acting entity: the
  argument kiln.gameplay and `rules.dig` read), 1 `transform` (`WorldTransform`), 2 `type` (`TerraformingType`, 1 byte),
  3 `damage` (`impact.DamageTerraformingSetup`, 20 bytes), 4 `material`, 5 `range`, 6 `rangeAdd`, 7 `rangeFlatten`, 8
  `specialAbilityGain`. The native reads its argument handles in this order from the handle array (`[rdx + 4 x i]`),
  each through the program's variable table (`gameplay/impact.arg_base`, `arg_offset`, `arg_stride`, the same
  constants kiln.gameplay checks). The places 0, 2, 3, 5 and 7 are sigdb constants (`rules/terraform.arg_root`,
  `arg_type`, `arg_damage`, `arg_range`, `arg_range_flatten`), static on every pinned build. A variable's impact type is
  FNV-1a-32 of its impact name (`tools/impact/data/types.json`: `ecs.EntityId` `0x737c8f86`, `TerraformingType`
  `0x4835c9e9`, `impact.DamageTerraformingSetup` `0xc4b5300b`, `float32` `0xe89f7410`); kiln.rules checks each type
  and size before it reads.
- **The kinds.** `keen::TerraformingType` (reflection, by name through kiln.types): Remove 0 (the pickaxe's dig), Add 1,
  Flatten 2 and FlattenHorizontal 3 (the rake; with `rangeFlatten` bound, the flatten edit takes that radius), OvergrowthAdd
  4, OvergrowthRemove 5, DecayAdd 6, DecayRemove 7. `keen::ds::impact::DamageTerraformingSetup`: `softDamage`,
  `slightlyHardDamage`, `moderatelyHardDamage`, `hardDamage`, `veryHardDamage` (sint32 each, at 0..16), the table
  `rules/TerrainDamage` indexes with the material's `keen::HardnessCategory` (Soft 0 to VeryHard 4; Unbreakable 5 has no
  entry and answers no damage).
- **Kiln's change** (`native/services/rules/tuning.cpp`, `tool_tuning.h`): a link on `TerraformImpact` (owner
  `kiln.rules.tuning`, before kiln.tools, kiln.gameplay and kiln.rules) copies the instance data and the context, scales
  the radius of the kind's factor in the copy (both radii for the rake; for Remove also the five damages by the factor
  cubed, saturating, a positive damage kept at least 1) and runs the game's code with the copy. The program's own data
  is never written. A Kiln tool family's stroke (kind 0xff, not a TerraformingType value) passes untouched. Mine any:
  inside `rules.dig`'s `TerrainDamage` detour, a result with no damage for a player with `MINE_ANY` is asked again with
  each softer breakable category (by name), hardest first; the first that deals damage is the answer.
- **Reach check** (review of K10; coordinator decision: protection stays intact). The game's base rule for a player's
  terraforming is decided at the hit's point (building.md 1.3 "Bases": permission bits, and inside a zone an undo record),
  and kiln.gameplay's zones at the same point (`zone_check(player, x, y, z)`). A scaled hit runs only when the larger
  sphere's fixed-point bounds (widened outward) meet no base box (`BuildZoneSystem` at `iter_ctx + tools/area.access_zones`,
  its list at `tools/area.bases`, records of `build/zone.stride`, lower bound inclusive, upper exclusive) that does not
  hold the hit's point (arg 1 `transform`, `WorldTransform.position`), and kiln.gameplay's `zone_denies_sphere` finds no
  zone denying the player terraforming within it (a `SMALLEST_WINS` zone's deny counts unless the whole sphere lies in a
  flagged zone that ranks before it and allows the player: zones.cpp, zone_rank.h `holds_sphere`). Unreadable or
  untestable (no point, the list changing while read, a
  base shape other than 0, a fault): factor 1. **[dec]** for the point rule; the check itself is host-tested only.
- **Reference (untrusted, read only):** ATE 1.5.3's pickaxe radius (a mid hook in the same native that scales the
  radius and the damage by the cube of the factor) and "All Mats Mineable" (a substituted small positive damage for a
  non-positive table entry) (`dev32/out/ate-rea/ATE-1.5.3-TECHNICAL.md`, P14, P08, P15). Kiln's way is its own: an entry
  link and a copy, not a patch of the body; the game's own answer for a softer category, not a made-up damage.
- **Not seen in a game yet:** how far a 4x dig reaches in practice, whether the dig's volume coupling feels like the
  game's (the voxel kernels' per-voxel use of the damage was not followed), and what a joined client shows before the
  server's edit arrives. **[hyp]**

## 5. The Shroud timer **[dis] [dec] [cap]**
- **Storage:** `keen::ecs::FogResistance` (hash `0x5f4ef514`, 32 B, an attribute component `{u32 group; u16 values
  offset (8); u8 flags (bit 0 valid); u8 count (6); s32 values[6]}`): current `0x6951df16` (whole seconds), max
  `0xb34ad82f`, base max `0x31a34ef4` (flame level x the server's `shroudTimeFactor`, `fog_power_max_scaling`
  `0x56aa0`), maxSubtract `0xb3a1581c`. `FogResistanceState {float accumulatedValue}` (`0xa926ed49`) holds the fraction.
- **Drain:** `fog_resistance_update` (#349, `0xc1c70`, client `0x2d5cd0`; the server world and a client's prediction
  world, program flags 0 on both) clears `InFog` (actor state
  13), skips the dead and the underwater, makes the fog type 1 in a safe zone (state 14), then dispatches on
  `EnvironmentSensor.fogType` (`bl`): 0/1 recover +25/s toward max; 2 (dangerous) -1/s, 3 (deadly) -100/s, then sets
  `InFog`; 2 and above run the death check.
- **Death:** when the timer is below 1 after the drain: deadly fog sets health to 0, dangerous fog takes `dt x
  HealthMax` (dead in about a second), and a `PlayerDeath` with cause Fog is recorded. A direct health write, not a
  hit, so Kiln.Combat's invulnerability does not stop it **[dis]**.
- **HUD:** `network_player_attributes` (#53, `0x8cca1..`) copies current, max and maxSubtract into
  `NetworkPlayerAttributes` +0xac/+0xae/+0xb0 (u16), and the client's `player_ui` copies those into `G38UiPlayData`
  +0x5c0.. (`0x2b8c79`). The countdown is the server's replicated value: a server-side freeze shows a steady timer for
  a host and for a joined client.
- **Kiln's change:** `rules/ShroudDrain`, a mid hook on the dispatch (`movzx ecx, bl`, `0xc1f35`, client `0x2d5f95`).
  `r15` is the ProgramContext, `r13w` / `r12w` the current / max value slots (from the two `AttrFind` calls at the top
  of the program), `[rsp+0x78]` the FogResistance component (`rules/fog.attr`), `[rsp+0x48]` the Actor
  (`rules/fog.actor`), `Actor+0xbf8` its state word (`rules/fog.state`). For a player in the Shroud (`bl >= 2`) with
  `SHROUD_FREEZE`: `bl = 4` (no drain branch; the death check cannot fire with the timer at 1 or more) and `InFog` set
  as the drain branch would; with the timer below the floor (or 0): `bl = 1`, the recovery branch (no death check).
  `shroud_floor` (a fraction of max) holds the timer at the floor the same way. Its margin uses the actual
  `StepDelta` duration times the drain rate, plus one second for the fractional accumulator, so a slow step cannot
  drain through the floor. The dispatch register changes only after the actor write succeeds. The
  accumulator is never touched, so when the rule ends the game counts down from where the timer stands.
- **A joined player's game can predict a death.** The prediction list leaves out only the 16 components with the
  attribute `no_prediction` (docs/re/network.md); `FogResistance`, `FogResistanceState`, `EnvironmentSensor` and `Health`
  are not among them **[dis]**, so the client can run the drain and the death check ahead of the server on its predicted
  copy. There the hook takes the local player's rules (`glide_rules`). Up to 0.2.0-dev.33.36 it took only the server's
  per-entity rules, which a joined client does not have: with the timer below 1 on the server, deadly fog (3) sets the
  predicted health to 0 in the first step ahead, while dangerous fog (2) takes only `dt x HealthMax` a step and the next
  snapshot can put it back. A player who joined a game with creative on reported both symptoms on red ground **[rt]**.
  Once the timer flickered between 0 and 1 without a death, as fog 2 gives. In deadly Shroud the death text
  flickered, E did not respawn them, and after creative was switched off the respawn prompt did not come back until they
  had left and joined again. In the server lab `creative.red-tar`, death after creative off reached `Player_Death`
  just as for a player who never had the rule. Client prediction could explain the report. The server lab cannot show
  what the joined client predicted.
  The corrected hook was not yet seen in a joined game. Hook test: `shroud_hook_test.cpp`.
- **Red ground empties the timer by itself.** Terrain material 16 (`DeadlyFog`) puts the buff
  `60d5ff8d-676d-48a1-b937-78302a7a8dc8` on whoever stands in it; its impact `462c2dad-4633-4527-834c-402298af37a9` takes
  3 % of the most straight off `0x6951df16` every 144 ms **[cap]**. That does not go through `fog_resistance_update`, so
  the freeze does not stop it: with `SHROUD_FREEZE` the timer runs to 0 and then stays between 0 and 1, the server keeps
  the player at full health (lab `creative.red-tar`). Without the rule they are dead within about 2 s in deadly
  Shroud **[rt]**.
- Other levers that do not freeze it: `shroudTimeFactor` (server-wide max), max adders (skills, flame level), the
  debug program `debug_god_mode_fogresistance` (`0x54fd0`, zeroes `0x11c09660`, which the drain never reads).

## 6. Vitals and water (no new hooks)
- Health, stamina, mana: `Kiln.Abilities.Attributes` (the attribute system's own add, its formulas re-run, replicated).
  A floor is kept by adding the difference every 2 steps. Stamina is also spent by a client's prediction: a client may
  show a short dip **[hyp]**.
- Invulnerability: Kiln.Combat (`set_invulnerable`, held by Kiln.Rules as owner).
- Water: Kiln.Items' refill policies (docs/re/items.md section 12).

## 7. Gliding **[refl] [dis] [cap]**
- **State:** `DynamicLocomotion.state` (+0x59) `LocomotionState.HangGliding` (4); the actor state `HangGliding` (37)
  is the other enum. **[refl]**
- **Programs** (server / client, all without the host-only bit, so a client's prediction runs them too):
  `locomotion_execution` (`0x1dcf90` / `0x43d6d0`; case 4 calls the glide step `0x1d2320` / `0x432a80`, its only
  caller), `stamina_depletion_glider` (`0xdcd60` / `0x2f0dc0`), `gravity_apply_velocity_actor` (`0xa0de0` /
  `0x2a3510`), `locomotion_glider_upstream` (`0x1de910`, updrafts), `actor_teleport_glider` (`0xbbe60`: a pending
  Teleport aborts the glide and zeroes Velocity). Order in a step: the glide step, friction, gravity, updrafts, the
  collider move. **[dis]**
- **The glide step** `void (iterator*)`: velocity += `accelerationForward x F x (dt / (1/60))` (F = the transform's
  rotation applied to (0,0,1), ramped in over 0.5 s), then quadratic drag along F, up and sideways
  (`v *= 1 - min(1, |v| k dt)`). Glider values from `ItemInfo.equipment.gliderConfig` (+0x4c0): T1 accel 0.8 / drag
  0.39, 1.8, 0.7125; T4 1.0 / 0.155, 1.5, 3.0. Level speed is the glider's own thrust against drag (about 11 m/s for
  T1, 20 for T4); the sink comes from gravity (`Gravity`+0xc, or PlayerLocomotion +0x3c rising / +0x40 falling),
  about the root of g / k_vertical. No duration limit exists. **[dis] [data]**
- **Stamina:** for an actor HangGliding and not Exhausted, `StaminaDepletion += dt x cost x mod` (an item attribute and
  attribute `0xb22c38ff`); Exhausted (6) aborts the glide. Sprint's own drain needs the ground, water or the fly mode.
- **Ends:** a HitEvent on the entity with a hit reaction and flag bit 14 clear, or a death (the event lists at iterator
  +0x1d0 / +0x1d8), the glider failing its use check, no SlotSelection, a long collision, Exhausted, any Teleport. The
  abort (`0x36990`) sets `ActorInput+0x20` (the trigger, u16) to 24. **[dis]**
- **Input:** `PlayerInputType.Sprint` = 53 on 26430253 / 26430625 (54 on server 27054986, which inserted
  `BuildingModeFlyHorizonLock` at 40; kiln-rules reads the number from the build's reflection, `game_bits.h`), a held bit
  of `PlayerInput`'s digital input (+0x3b0, after the mask +0x3a8).
  The movement keys / left stick: `PlayerInput.fromClient.movementStick` (`keen::float2`, fromClient +0x2b8 = PlayerInput
  +0x2c0; reflection of `ClientPlayerInputData`), replicated with the rest of `fromClient`. The player control program
  right after `player_control_building_fly_mode` (server `0xcd6c1`, client `0x2e1721`) writes, unless the actor is Dead,
  `ActorInput.desiredLocalMoveInput` (+0x18c, float3) = `(stick.x, 0, stick.y)` (xmm15 is zeroed earlier in the
  function), so stick.y is the local forward axis (local +z, the heading's (0,0,1)): W +1, S -1 **[dis]** (the sign by
  the engine's forward convention; a live client flight is still unverified). `locomotion_execution` reads the same field for
  |stick|² (`@rules/Loco.input`). The vanilla glide step itself never reads the stick or ActorInput's move input.
- **Iterator** of `locomotion_execution`: +0 ProgramContext, +0x20 CurrentTransform (rotation +0x18, `keen::Quaternion
  {x,y,z,w}`), +0x50 PlayerInput (null for anything but a player), +0x98 ActorInput, +0xf8 DynamicLocomotion, +0x158
  Velocity. `QuatRotate(float3* out, const Quaternion*, const float3*)` `0x3ba80` / `0x21e760`; `StepDelta(ctx, int64*
  out)` (`0x660d50` / `0x9c4da0`) gives the step's nanoseconds. **[cap]**
- **Each-programs have another context:** these programs (and `fog_resistance_update`) run as parallel each-programs:
  their context's first qword points at a per-chunk job copy inside the context (+0x10) whose storage pointer (+0x30)
  is null, so `world_kind_of` (JobStorage + `storage.kind`) cannot tell the world there **[rt]**. Kiln's glider and
  Shroud hooks therefore take the per-entity rules (which exist only where a server world runs) and the local player's
  rules for the local player (a joined client), without the world kind.

**Kiln's change** (three hooks, all keyed on the entity's rules; the same in the server world and a client's
prediction, so the server agrees with what the player sees):
- `rules/GlideStep` (inline wrap): before, the velocity is copied (v0) and the ActorInput trigger read; after, unless
  the game aborted the glide in this step: with `GLIDE_BOOST` the glider flies like a plane (`glide_math.h`): a path
  with F's horizontal heading and a pitch from the movement stick (`PlayerInput + input.stick`, y: S -1 climbs toward
  60 degrees, W +1 dives toward 60 degrees, centred = level; dead zone 0.2; non-finite stick = centred, finite forward
  axis clamped to -1..1 before use). Pitch starts at `atan2(v0.y, hypot(v0.x, v0.z))`, or level below 0.001 m/s; no previous
  lift is inferred or subtracted. While boosting, the target angle is the angle of the stick's target path velocity
  plus `Lift x dt` vertically, capped to +/-60 degrees. The actual pitch moves toward that target at 0.8 rad/s at most;
  climb/pitch caps and the normal-glide handoff take priority. An updraft feeds into v0, then unwinds toward the target
  after the updraft ends. All math uses the wrapper's step-time budget of at most 0.25 s. The ramp has no per-player
  variable: the same velocity, input, rules and simulation dt produce the same result (different dt subdivisions are
  not promised to match). Fallback when `rules.glide_stick` does not
  resolve: the camera's pitch (the camera's forward = `QuatRotate(PlayerInput + input.camera_rot, (0,0,1))`, the
  replicated `fromClient.camera.orientation`, so the server and the player's prediction see the same;
  `@rules/Input.camera`, the same turn `player_deflect_parried_projectiles` makes, `0xd2cde` / client `0x2e6d3e`);
  the speed along the unlifted ramp changes by `-g sin pitch`, plus `Thrust` while sprint is held (up to `MaxSpeed`),
  minus `Coast` above the path's own glide speed; the climb rate is capped at `glide_climb`; no faster than the
  game's own horizontal glide speed, the game's velocity stands. Without `GLIDE_BOOST`: with `glide_sink` 0 and the
  glider not pointing down (F.y > -0.2), a downward velocity is set to 0. The game has already marked Velocity written
  in this step.
- `rules/GlideGravity` (mid hook, `0xa0f13` / `0x2a3643`, before `StepDelta`): for a HangGliding actor, xmm6 (the
  gravity strength) x `glide_sink`^2 (the steady sink goes with the root of gravity under quadratic drag). rdi is the
  context; the Actor is at `[rbp + (int8)grav.actor]` (`0xaf` = -0x51).
- `rules/GlideStamina` (mid hook, `0xdcfda` / `0x2f103a`, before `addss xmm6,[rax]`): `GLIDE_UNLIMITED` sets this
  step's drain (xmm6) to 0.
Rule updates publish complete snapshots under a short per-slot lock, released before game-memory access. The glide
wrapper keeps the same snapshot across the original game call; extra-entity identities and slot reuse are protected
together.

Guards: `rules/GlideStep` works on a copy and writes back only a finite velocity no faster than 150 m/s (or the
game's own speed in that step when that was faster); a non-finite game velocity, heading or step time is left alone;
the gravity scale is applied only when the result is finite. `set` bounds the values (sink x10, boost 120 m/s,
accelerations 100 m/s²; since 0.2.0-dev.32.17 1750 m/s and 5000 m/s² for values flagged `GLIDE_STRENGTH`, which only
Kiln.Rules sets, for a Creative boost strength over x1). With `GLIDE_BOOST` the write-back bound is the larger of 150 m/s
and `glide_max_speed` (above 150 m/s only with `GLIDE_STRENGTH`). A float the game converts into a 32.32 fixed-point position becomes INT64_MIN when non-finite
or huge, and the client's health-bar line of sight then runs for seconds per entity (docs/re/client.md, "The
camera, health-bar line of sight, and a frozen client").
Not done: a hit still ends a glide (the hit list could be hidden from the step, but its layout was not followed).

### 7.1 The glider's pitch: `actor_rotation` **[refl] [dis] [cap]**
The glide step above never turns the glider. Its orientation is integrated in `actor_rotation` (descriptor server
`0x133e3b0` / client `0x1de6a00`, name `actor_rotation`, update at +0x10 = `0x80720` / `0x26e620`, flags 0: no host-only
bit, so a client's prediction runs it too; reads `ActorInput`, optional `PlayerInput`, writes `Actor`,
`CurrentTransform`) **[dis]**. The two functions are the same code: instruction by instruction over the glider branch
(`0x81300`-`0x81a00` / `0x26f200`-`0x26f900`) only call targets differ, every operand, displacement and constant is the
same **[dis]**. A sweep of both `.text` sections finds no other reader of the glider's three rates **[dis]** (the
researcher's sweep; the hook site's reads were rechecked).

**The glider branch, per step** (server RVAs) **[dis]**:
- **Measure** (`0x81394`-`0x814e2`): yaw `-atan2(...)` into `[rsp+0x40]`, pitch `sign x acos(F . F_horizontal)` into
  `[rsp+0x70]` (-90..90 degrees, + = nose down), roll; from `CurrentTransform`'s rotation against gravity. The four
  helpers are taken to be atan2/acos/fmod/sin **[hyp]**.
- **Inputs** (`0x815a6`): `[rbp-0x28]` = ActorInput; `desiredLocalMoveInput` x, y at +0x18c (x stored at
  `[rbp+0xc60]`), z at +0x194 into edx (W +1, S -1); `[rbp+0x10]` = PlayerInput (null for anything but a player: mode
  0), `fromClient.movementStickInputMode` at +0x2c8 into al (`keen::ecs::DirectionalInputMode`: 0
  `YawSpeedPitchSpeed`, 1 `YawSpeedPitchTargetAngle` **[refl]**; reflection: `fromClient` +8, `movementStick` +0x2b8,
  the mode +0x2c0). xmm14 = the pitch, xmm10 = dt (`[rbp+0x1688]`, the step's ns x 1e-9), rdi = the glider's
  ItemInfo (`gliderConfig` at +0x4c0: `yawAngleSpeed` +0x4d0, `pitchAngleSpeed` +0x4d4, `rollAngleSpeed` +0x4d8
  **[refl]**).
- **Targets** (`0x815e0`-`0x8165c`): yaw `yaw - yawAngleSpeed x deg2rad x x x dt`; pitch by mode: 0 `pitch +
  pitchAngleSpeed x deg2rad x z x dt`, 1 `z x pi/2`, any other value the pitch itself; roll `-x x 55 degrees`. A
  turbulence branch (`[rbp-0x80]` non-null) adds to yaw and roll; its pitch term is multiplied by xmm12 = 0
  (`xorps xmm12, xmm12` in the prologue), so nothing.
- **Bound** (`0x817d8`-`0x81823`): the pitch target is clamped to 5..80 degrees nose down (`0.0872665`, `1.3962634`),
  or set to 5 degrees when the y of a vector from `0x162aa0` (taken to be the `Impulse` sum **[hyp]**) is above 0.
- **Step** (`0x8189e`-`0x818ed`): `xmm2 = pitchAngleSpeed x deg2rad (xmm4) x dt (xmm10)`, `xmm6 = target - xmm14`; if
  `|xmm6| > xmm2` then `xmm6 = sign x xmm2` (0 stays 0). So a negative rate gives a step away from the target, a rate
  of 0 none (what SF Unlimited Flight writes into the shared ItemInfo).
- **Use** (`0x81a55`): `addss xmm6, xmm14`: the new pitch, the angle of the rebuilt orientation's pitch rotation (yaw,
  pitch, roll), written as the rotation target; xmm6 and xmm14 are not written between `0x818f1` and there (callee-saved
  registers across the calls) **[dis]**.

**Kiln's change** (`native/services/rules/steer.cpp`; the math `glide_steer_math.h`): a mid hook on `0x818f1` / client
`0x26f7f1`, the roll-rate load `movss xmm2, [rdi+0x4d8]` (8 bytes; the only branch to it is the step's `jbe` at
`0x818ca`, none lands inside it). For an entity whose rules have `GLIDE_STEER` (keyed as the glide step's: the
per-entity rules, else the local player's for the local player) it replaces xmm6 with `steer_step(xmm6, xmm14, xmm2,
z, mode, limit, factor)`: S `-min(xmm2 x factor x |z|, pitch + limit)` (a factor below 0: down, to 80 degrees),
centred (`|z| <= 0.1`) drops a positive step while the pitch is below 5 degrees, W keeps the game's step (with the
pitch below 5 degrees at most `xmm2 x min(z, 1)`), a nose above the limit comes back at xmm2; mode != 0, a non-finite
value or `xmm2 <= 0` keeps the game's step. Only xmm6 changes, only to a finite value; the ItemInfo is never written. The
ProgramContext is its home slot `[rbp+0x1670]` (the prologue's `mov [rsp+8], rcx`, two pushes, `lea rbp, [rsp-0x1658]`),
which the function passes to `CurrentEntityId` itself (`0x82001`); the install checks that call's target is
`rules/CurrentEntityId`. **[cap]** for the layout, **[dis]** for the roles. Not seen at runtime: the prediction world
running this program for the local player (follows from flags 0, as for the glide step), the order of
`actor_rotation` and `locomotion_execution` within a step (at most one step of lag either way), and which devices
send mode 1 (taken to be gyro aiming: the options have `InputSettingsGyroDeviceConfiguration.glider` **[hyp]**).

With steering, the glide step's `GLIDE_BOOST` is not the plane path: after the game's step it only raises the speed along
F (the nose) while sprint is held, limits the slow-down above the game's speed by `glide_coast`, and caps the climb rate
while boosting; `glide_sink` 0 no longer holds the altitude. The rules reach both worlds only together: Kiln.Rules
strips `GLIDE_STEER` for a player whose game has not confirmed the hook (kiln:rules message 2).

### 7.2 May the glider open: `player_can_trigger_glider` **[dis] [cap]**
Since 0.2.0-dev.32.12 (`native/services/rules/falls.cpp`, `rules/GliderAllowed`). An each-program over the player's
`PlayerState` with no host-only bit (the server world and a client's prediction run it), one function per build
(server 27054986 around `0xc9290`, client 27063612 around `0x2de730`): `rbx` = the ProgramContext (it goes to the
iterator's `next` at the loop's foot, `mov rcx,rbx`). Per player it asks whether the player has a glider at hand (a call
on the iterator's slots, then the equipment slot query with selector 0x16; any non-zero answer is "yes") and puts the
answer in `cl` (`mov cl,1` / `xor cl,cl`, both reaching `mov rdx,[rsp+0x78]`). It then compares `cl` with
`PlayerState`'s CanTriggerGlider bit (bit 6 of the dword at +0x34); when they differ it marks the component written
(the program's written-mark call) and flips the bit (`xor dword ptr [rdx+0x34],0x40`). The bit replicates, and the
glide's own start reads it. Kiln's mid hook at the `mov rdx` (offset 2 into the pattern, which reaches past the bit test
to the loop's `mov rcx,rbx; call next` to pin `rbx`) clears `cl` for an entity whose rules carry `NO_GLIDER`: the game's
own code then clears the bit and marks it written. Sites: client 26430625 `0x2db935`, 27054636 / 27063612 `0x2de825`,
server 26430253 `0xc78d5`, 27054986 `0xc93a5`. Greeneye's Embervale (MIT) redirects this function's calls at +0x2a and
+0x160 for the same end; Kiln's site is not one of them. **[dis]** Not seen at runtime: a client prediction keeping the
glider closed (no client run in this lane).

### 7.3 The fall: `gravity_apply_velocity_actor`'s falling gravity and top speed **[dis] [cap]**
Since 0.2.0-dev.32.12 (`rules/FallLimit`, and `rules/GlideGravity`'s site for the gravity). The same function as 7's
gravity (rdi = the ProgramContext, the Actor at `[rbp + (int8)grav.actor]`, the Velocity at `[rbp + (int8)grav.velocity]`,
`-0x31` on every pinned build, its y at +4). It picks the gravity: `Gravity`+0xc, or for a player `PlayerLocomotion`
+0x3c while the velocity's y is above the threshold in xmm8 (rising), else +0x40 (falling); `rules/GlideGravity` is right
after that choice (xmm6). After adding gravity x dt it calls a reader for the top falling speed (xmm0 -> xmm6, positive),
marks Velocity written, negates xmm6 (`xorps xmm6,xmm9`) and holds `velocity.y = max(-top, velocity.y)`. Kiln's
`rules/FallLimit` mid hook sits at the `mov rax,[rbp+grav.velocity]` before the negation (offset 46): xmm6 is the
positive top speed. `FallSpeed` scales the falling gravity (velocity.y not above 0) at the first site and the top speed at
the second, for an actor that is not HangGliding. Sites: client 26430625 `0x2a3724`, 27054636 / 27063612 `0x2a5e04`,
server 26430253 `0xa0ff4`, 27054986 `0xa2384`. Embervale (MIT) patches this function's iterator calls at +0x31 and
+0x25e; Kiln's sites are elsewhere. **[dis]** The rising threshold (xmm8) was not read: Kiln treats "not above 0" as
falling. Not seen at runtime: a client prediction falling slowly.

### 7.4 Jumps in the air: `players/JumpStep` **[dis] [cap]**
Since 1.0 (`rules/AirJump*`, sigdb/symbols/server.d/rules-air.json). The game's one jump in the air is `players/JumpStep`
(rcx = its answer, byte 0 = 0 for a jump and 0x1e for none; rdx = the character's `DynamicLocomotion`): it wants
`jumpCount` (+0x155) at most 1, the skill, and 0.2 to 0.85 s since `airJumpFrom` (+0xb0, `takeOffTime`). It only reads the
component. The bookkeeping writes `lastJumpTime` (+0xb8) for every jump and `takeOffTime` only for jump types 10 to 13
(not the double jumps, 2 to 4), so the time Kiln offers is the later of the two, and at most 0.5 s ago.
Two callers: the jump-type chooser, and `player_can_trigger_glider`, which keeps the glider shut while it answers a jump.
The bookkeeping after a jump adds one to `jumpCount` (+0x155) and the jump's impulse to the velocity.

The glider's answer is kept apart from its press. Every step `player_can_trigger_glider` (client `0x427c60`) writes
whether it may open into bit 0x40 of the byte at +0x34 of the player's action state. The action step
(`world/PlayerSystem`) then takes a press of the glider button (37): ability test 10, that bit, the action's cost; an
opened glider uses up the press of the glider and of the jump button (32). So with one key for both, the bit alone decides
between a jump and the glider. Kiln's five mid hooks:

| Site | Where | What | client 27410447 | server 27410843 |
|---|---|---|---|---|
| `rules/AirJumpOffer` | the chooser's call to `players/JumpStep` | rdx swapped for a copy that says what the rule allows | `0x42abcf` | `0x1c81ef` |
| `rules/AirJumpGlideOffer` | the glider check's test of `jumpCount` | rdi swapped for a copy with no jump left, so the glider may open; after it rdi is only passed to `players/JumpStep`, then restored from the stack | `0x427dad` | `0x1c53cd` |
| `rules/AirJumpGlidePress` | the action step, after the glider press's ability test | al = 0 when the jump button went down in the same step and the rule has a jump to take: the press stays the jump's. r13 = the input, `[rbp + rules/action.motion]` = the motion | `0x2e32df` | `0xcdc7f` |
| `rules/AirJumpSkill` | after the skill test inside `players/JumpStep` | al = 1 when rsi is the copy | `0x42959a` | `0x1c6bba` |
| `rules/AirJumpCommit` | the bookkeeping, before it counts | `jumpCount` made 1 for a jump out of a fall with none before it; velocity y held to `AirJumpSpeed` | `0x428349` | `0x1c5969` |

The method is Air Time's (Greeneye0, MIT), which leaves the glider's check to the game and tells a short press from a long
one itself; Air Time changes the code at its places, Kiln only swaps registers there and writes the two values. Not seen
at runtime.

### 7.5 The updraft: `rules/UpdraftSpent` and `rules/UpdraftStart` **[refl] [dis]**
Since 1.0 (sigdb/symbols/server.d/rules-updraft.json). The player's action step starts an updraft when jump is pressed
while hang gliding, the ability allows it and `DynamicLocomotion.flags` bit 0x40 (`IsUpdraftDepleted`, +0xf8) is clear.
It calls `abilities/StartSequence` with sequence 0 (the game's selector picks by trigger 10 and input 32) and, on the
same path, sets the bit (`or word [rax+0xf8], 0x40`). The bit is state, not recomputed each step: the only clear found on
the server is one system's `and word [rax+0xf8], 0xffbf` next to its write of the character's position. Kiln's two mid
hooks:

| Site | Where | What | client 27410447 | server 27410843 |
|---|---|---|---|---|
| `rules/UpdraftSpent` | the test of the bit | rax swapped for a byte of this thread's own that says what the rule allows | `0x2e2c20` | `0xcd5c0` |
| `rules/UpdraftStart` | the start call's last instructions | for a further updraft: r9d = the updraft's sequence, the trigger 24 (ExternalAbortAndOverride) | `0x2e2f06` | `0xcd8a6` |

A further updraft has to be named: after the first, the selector picks no sequence for the jump press. The number comes
from kiln.gamedata (`Movement_Tool_HangGlider_Updraft_Skill`). Ending one (`KilnPlayerStateApi.updraft`) resets the
actor's action and empties the pushes of `keen::ecs::Impulse.impulses` whose `keepAliveMask` is exactly HangGliding
(1<<37) and which go straight up, the ones Air Time drops to cut an updraft short. The method is Air Time's (Greeneye0,
MIT). Not seen at runtime.

### 7.6 The landing roll: `rules/LandingRoll` and `rules/LandingRollOther` **[dis]**
Since 1.0 (sigdb/symbols/server.d/rules-roll.json). The player's action step has two branches that start the same
sequence, `0xd977c78b`, with trigger 24 (ExternalAbortAndOverride) when a glide ends on the ground. Each is
`mov r9d, 0xd977c78b` / `mov word [rsp+0x20], 0x18` / `call abilities/TriggerSequence`, the answer 24 bytes at rcx.
Kiln's mid hook is on the 7-byte store: for a player with `NoLandingRoll` it zeroes the answer, sets rax = rcx and
continues 12 bytes on, past the call. ProgramContext is in r13.

| Site | client 27410447 | server 27410843 |
|---|---|---|
| `rules/LandingRoll` | `0x2e4da6` | `0xcf746` |
| `rules/LandingRollOther` | `0x2e5b09` | `0xd04a9` |

The two calls are Air Time's (Greeneye0, MIT), which replaces them; Kiln steps over them so that other chains on the
same call keep their place. Not seen at runtime.

### 7.7 The glider's turn and the held dive: `rules/GlideTurnStep` and `rules/GlideDiveArm` **[dis]**
Since 1.0 (sigdb/symbols/server.d/rules-glide-input.json; `native/services/rules/glide_input.cpp`). Both work with or
without `GlideSteer`.

**Turn.** `actor_rotation`'s glider branch builds the yaw target from the stick (`glider.yaw_speed` x deg2rad x x x dt),
and holds the step toward it to `yaw_speed` x deg2rad x dt. At `rules/GlideTurnStep`, the instruction after that clamp,
xmm7 is the step in radians and xmm15 the old yaw. Kiln's mid hook multiplies xmm7 for a player with `GlideTurn.Factor`
or `GlideTurn.FactorWhileBack`. It is the same frame as `rules/GlideSteer` (context at `rbp + rot.ctx`, PlayerInput at
`rbp + (int8)rot.player_input`). For `FactorWhileBack`, it reads the same replicated `PlayerInput`'s movement stick
forward axis (`PlayerInput + rules/input.stick + 4`, W = +1, S = -1) and stick input mode (`PlayerInput +
rules/input.stick_mode`, `0` = `YawSpeedPitchSpeed`, `1` = `YawSpeedPitchTargetAngle`). Both the server and client
prediction use Air Time's Back range `-1.01 <= stick.y < -0.24` in mode 0 (`glide_steer_math.h` `glide_back_held`).
Mode 1 carries a target pitch angle. Kiln skips both input reads when Back cannot change this player's rate.
The game reads yaw speed twice, for the target and for the clamp. Scaling the final step covers both.

**Dive.** `player_control_locomotion` asks `combat.actorStateTest` whether the actor is gliding
(`players.controlLocomotion#glidingCheck`). While it is, and until `DynamicLocomotion`'s byte at
`motion.glide_dive_ready` is 1, it caps the stick's forward axis at 0; the byte turns 1 once the axis is at most 0.5
(or in stick input mode 1), and 0 when not gliding. `rules/GlideDiveArm` is the instruction after the call (al = the
answer, r13 = the ProgramContext, DynamicLocomotion at `rbp + (int8)glide_dive.motion`): Kiln's mid hook writes the 1
for a gliding player with `GlideTurn.DiveOnHeldForward`.

A wrapper of that named call gets only the callee's two arguments (the actor and the state), so it has neither the
context nor the motion component: hence a hook of Kiln's own behind the call. The two work together, the hook seeing
what the wrappers answered. The turn needs no call at all, and so does not change the item lookup
(`world.actorRotation#gliderItem`).

| Site | client 27410447 | server 27410843 |
|---|---|---|
| `rules/GlideTurnStep` | `0x271c6e` | `0x827de` |
| `rules/GlideDiveArm` | `0x2e493d` | `0xcf2dd` |

**The same byte tells a Movement hold from the cap.** The hold (`playerHolds/Movement`) clears the move the program makes
of the stick (`ActorInput.desiredLocalMoveInput`), and so does the cap for a forward from before the glide. The program
takes a cleared move for a stick let go and writes the 1 in the same step; under the cap the byte is still 0. The plane
path of a boosted glider (`glide_math.h` `plane_stick`) reads the raw stick and centres it only for a move of 0 with the
byte at 1. The glide step has the component in its iterator (`glide.dynloco`, +0xf8).

Read in the disassembly, not seen at runtime.

## 8. The character's collision step (NoClip) **[refl] [dis] [cap]**

How a character moves in one step, as the program catalog and the disassembly of both exes show it (the per-entity
code is byte-identical on server and client apart from call targets):

| Order | Program | Server / client update | What it does |
|---|---|---|---|
| 1 | `locomotion_state`, `locomotion_execution`, `gravity_apply_velocity_actor` | section 7 | decide the state, steer and pull `Velocity` |
| 2 | `velocity` | `0x95600` / `0x283910` | reads `Velocity`, writes `CurrentTransform`: position += velocity x dt, in 32.32 fixed point. No test of the world |
| 3 | `resolve_actor_collider` | `0x8fd10` / `0x27e020` | reads `Actor`, `Collider`, `LastTransform`, `MovementVector` (+ ten optional components); writes `CurrentTransform`, `MovementCollider` (+ optional `DynamicLocomotion`, `PlayerLocomotion`); sys-read `CollisionTraceConnection`, `ecs::ColliderSystem`, `ecs::EntityGrid`, `ecs::PathGridSystem`, the water simulations. Sweeps the character's collider from the last position to the new one and corrects the position; writes what it hit into `MovementCollider.results` |
| 4 | `movement_collider` | `0xfe790` / `0x33ec90` | writes `MovementCollider.isWorldColliderReady` (the voxels around the entity are loaded) and applies ground-material buffs |
| 5 | `movement_collider_velocity_actor` | `0xfeae0` / `0x33efe0` | clips `Velocity` against the results (not for `PlayerBuildingSpark`) |
| 6 | `actor_grounded`, `fall_damage_detection`, `safe_player_position`, … | | read the results |

All of them have descriptor flags 0: they run in the server world and in a client's prediction.

**`MovementCollider`** (84 bytes) **[refl]**: `yOffset` f32 +0, `isWorldColliderReady` +4, **`isEnabled` +5**, `isDirty` +6,
`stuckTimer` f32 +8, `stuckHeight` f32 +0xc, `results` +0x10 (`OptionalMovementCollisionResults`: `spheroidNormal`,
`groundNormal`, `areaGroundNormal` float3 at +0, +0xc, +0x18; `groundDistance` +0x24; `attachmentEntityId` +0x28;
`groundMaterialId`, `groundVoxelTypeId`, `lastCollideAndSlideSide`; bools `preventFallDamage` +0x38,
`hasGroundCollision` +0x39, `isGroundWalkable` +0x3a, `hasSpheroidCollision` +0x3b, `hasPlayerSpheroidCollision` +0x3c,
`hasEmergencyGroundCollision` +0x3d; `m_isSet` +0x40, so `MovementCollider`+0x50).

**The per-entity step** `0x95890` / `0x283ba0` **[dis]**, called once per entity from the program's loop as
`step(ctx, iterator, InertialFrame* own, InertialFrame* platform, &iterator[1], &iterator[3], &iterator[0x2e], &iterator[0x27], 0)`.
Its sixth argument (kept in `rsi`) points at the iterator's `Actor` slot. From it: `LastTransform` +0x30, `LerpTransform`
+0x38 (optional), and the write records, 0x30 bytes each with the data pointer first: `CurrentTransform` +0x60,
`DynamicLocomotion` +0x90, `MovementCollider` +0xc0, `PlayerLocomotion` +0xf0. It starts:

```
958fd  cmp byte ptr [r15 + 5], 0        ; MovementCollider.isEnabled
9590b  je  0x97b19                      ; off: the exit below
95911  mov rax, [rsi + 0x38]            ; LerpTransform, if any
9591a  cmp byte ptr [rax + 0x108], 0    ; .overrideColliderPositionEnable
95921  jne 0x97b19                      ; the same exit
95927  cmp byte ptr [r15 + 4], 0        ; isWorldColliderReady
9593c  jne 0x959ab                      ; ready: the sweep
…                                       ; not ready: CurrentTransform.position = LastTransform.position, results unset
97b19  cmp byte ptr [r15 + 0x50], 0     ; results.m_isSet
97b1e  je  return
…      MarkWritten(MovementCollider); results.m_isSet = 0; return
```

So the game has the switch: with `isEnabled` 0 the step clears the collision results and returns, and the position
stays where `velocity` put it. A scan of every program that names `MovementCollider`, and of the functions they call
directly, finds no other read of the byte: it gates this step and nothing else. With the results unset there is no
ground and no wall for the programs of row 5 and 6. No program in the scan writes the byte; where the game turns it
off itself was not followed.

The step reads the write records through four small helpers (`0x6ed20`, `0x6ed60`, `0x6eda0`, `0x6ede0`:
`MarkWritten` when the record's tracker is not null, then the data pointer).

**Kiln's change** (`native/services/rules/noclip.cpp`) **[cap]**: one detour on the per-entity step, both sides. For
an entity whose `DynamicLocomotion.state` is BuildingFlying in a flight Kiln started (section 7's hooks) and whose
rules carry NoClip, `isEnabled` is set to 0 for the length of the call and put back afterwards, also when the call
unwinds with a fault. The program has write access to the entity's `MovementCollider`, so nothing else reads it
meanwhile. Nothing is left changed between steps.

Signatures, feature `rules.noclip`: `rules/ResolveActorCollider` (the step's start up to the branch; the frame bytes
are literal, because they are what makes `rsi` the sixth argument; captures `rules/resolve.collider` 0xc0,
`rules/collider.enabled` 5 and the branch's target as `rules/ResolveActorColliderOff`, `0x97b19` / `0x285e29`),
`@rules/ResolveActorCollider.off` (the 59 bytes at that target: test `m_isSet`, mark written, unset it, and both ways
out to the epilogue; its scope is exactly its length, so it must match at the target; captures
`rules/collider.results_set` 0x50 twice) and `@rules/ResolveActorCollider.dynloco` (`lea rcx,[rsi+0x90]` before the
null test of the optional record; captures `rules/resolve.dynloco`). So the feature is on only where a 0 in the switch
means "unset the results and return". `native/services/rules/rules_sigdb_test.py` checks on both exes that the captures
are these values, that the step loads `rsi` and tests `[r15+5]` as above, that the branch goes to the captured exit,
that the exit writes nothing but the results' flag and ends in the function's epilogue, and that each of these turns
off NoClip alone: a changed frame, a missing or a doubled pattern, a branch that falls through or goes straight to the
epilogue, an exit that sets the flag, writes another byte, inverts its test or does not return.

**In a lab** (`mods/tests/noclip-test`, server 26430253, a spawned `1_Player` on a fresh world, its held input written
by the test; no client) **[rt]**:
- With the rule the state hook turns Walking into BuildingFlying on the first step; from the next step the step is
  skipped (`results.m_isSet` 0, the actor no longer Grounded) and the position is exactly what `velocity` wrote: holding
  Sneak the character went from the surface to 7.3 m inside solid rock (voxel fill 255 at feet, waist and head) at the
  mover's 8 m/s, and hovered there with no input.
- **The game does not push a character out of solid ground.** With the rule ended 7.3 m deep, the step ran again, found
  nothing (`hasGroundCollision` 0, `groundDistance` FLT_MAX) and the character fell through the rock: 26 m in 80
  steps, still accelerating. The terrain collides at its surface only.
- **A shallow overlap is lifted out.** With the feet 1.07 m under the surface (the waist in the surface cell, the head
  in air) the step reported the ground above the feet (`groundDistance` -0.63, `hasSpheroidCollision` once) and raised
  the character about 4 cm a step until it stood on the surface, Grounded from the second step.
- Ended in the air above the ground, the character fell and landed as usual.
So Kiln.Rules moves a character that is inside something back to its last free position before it lets the step run
again (docs/kiln/services/rules.md, "NoClip"), and counts a place as free only when the cells at 0.5, 1.0 and 1.7 m
above the feet are empty: then the feet are less than a metre deep at most, inside the range the game lifts by itself.

**A teleport moves the character's records** **[rt]**. Every teleport adds the `Teleport` component through a command
buffer and the `teleport` program takes it away the step after (docs/re/world.md "Teleport"); each changes the
entity's archetype, and the game copies all of its dynamic components to the other archetype's chunk (as
docs/re/creatures.md 1.4 saw for a Vukah's dynamic state). `DynamicLocomotion` keeps its bytes, `state` 11 included, at
another address. Kiln's flight was known by that address (`flight.cpp`), so the state hook no longer took the moved
record for Kiln's flight, and `LocoNextState` keeps 11 first of all: the character stayed in BuildingFlying, with
collision back (the collision hook asks the same question) and gravity on. That is what the owner saw after a fast
travel with NoClip on (client check `rules.noclip-teleport`, 2026-11-13, hosted): collision back, no walking, no
animation. The lab (`mods/tests/noclip-test`, server 26430253) shows the move and why it hid:
- A character alone in its archetype goes to the Teleport archetype for a step and comes back to its old place:
  `character flight: entity 2542's locomotion record moved (0xcb775480 -> 0xcb8a5480 ...)`, at Kiln's own move back
  and at a teleport, each time from and to the same two addresses. Back at the old address the record was Kiln's
  again, so the earlier labs passed.
- With a second player character spawned after it, the archetype's slot is filled while it is away and it comes back
  elsewhere (`0xcb775480 -> 0xcb8b5480`). Before the fix: `FAIL after that teleport it is out of the flight ...: y
  +2.31 state 11 grounded False ... set 1` (collision results set, hovering 2.3 m up), `FAIL and it walks again: 8.5 m
  in 40 steps with the stick held, on its feet in 0 of them` (the BuildingFlying mover carries it across in the air),
  and the same character later died still in state 11. After: `PASS after that teleport it is out of the flight and on
  its feet as before NoClip ...: state 0 grounded True`, `PASS and it walks again: 8.3 m ..., on its feet in 40 of
  them (before NoClip 8.7 m, 40)`, `PASS and the body has collision again and is out of the flight: state 0`.
So Kiln's flight follows the record: a BuildingFlying record of a character whose Kiln flight has not been seen to end
is that flight moved (`flight.cpp`, `follow_move`).

Not followed: what a client shows (the camera inside terrain, other players' view), the prediction on a real
connection, where the game itself writes `isEnabled`, and what the stuck timer (`stuckTimer`, `stuckHeight`, the
"emergency ground collision") does for a real player over time. How a client's prediction world takes a teleport
(the `teleport` program is host-only, descriptor flag 0x10, docs/re/player-state.md) was not traced either.

### 8.1 The sneak key in Kiln's flight (GitHub issue #25) **[dis] [data]**
A player on 0.2.0-dev.27 (hosted, Proton): "sneak/downward movement was intermittent: sometimes it descended, sometimes
it did not". Two questions, both answered from the code of the two exes (26430253 / 26430625).

**What reaches PlayerInput's held bits.** The client builds `ClientPlayerInput.data.digitalInput` (`+0x3a8`; on the
server PlayerInput `+0x3b0`) in `0x2477d0` (client): for each of the 56 `PlayerInputType`s, the bit is set when its
input action is held (`0xea2990`) and the type is not "consumed" (`0x473a40`, a mask only `0x473a10` sets: for
MainhandAction, ContextualAction, SpecialAbility and their taps, CancelAction and Jump, never for Sneak). The sneak
toggle setting (`isSneakInputToggle` in the user settings, on in the owner's settings) does not change that
bit: it is evaluated next to it, in a per-input state machine (`0x479ce0` → `0xe84c50`: for a type configured as a
toggle, a press asks for the opposite of the actor's current `InSneakMode`, read from `Actor.currentState` `+0xbf8`
bit 21), and the toggle configuration travels to the server at login (`inputToggleConfig`, docs/re/characters.md 3;
`PlayerInput.fromClientToggleConfig`). So bit 55 is the key as held, and Kiln's flight already read it as a level.

**What the held bit did in the mover.** The BuildingFlying mover (`0x1d09d0` / C `0x431130`) reads the iterator's
`Locomotion` (`+0x10`) once and takes a spring-acceleration row from it: `Locomotion + 4 + 16 x (InSneakMode + 2 x
Strafing)` (`ActorStateTest` 0x15 and 0x35), i.e. `springAccelerationConfig.velocityDefault`, `velocityCrouched`,
`strafingDefault`, `strafingCrouched` (sigdb types). `0x1d0470` picks one of the row's four floats from the speed and
the input's length (walk, run or sprint acceleration, or braking when there is no input) against two speed
attributes; a negative value returns code 6, and the mover then leaves `Velocity` as it is (only
`velocitySpringAcceleration` is cleared). The player body (`1_Player`) has `velocityDefault` {20, 20, 25, 30} and
`velocityCrouched` {15, 15, **-1, -1**}; both strafing rows have -1 for sprint and braking too. So in the game's sneak
mode (which the same key switches when it is set to toggle) Kiln's flight did not steer at speed (holding sneak while
flying fast did nothing) and did not brake (letting go drifted on), and outside it everything worked: intermittent,
with no steady way to reproduce it unless one watches the sneak mode.

**The fix (dev.28, `flight.cpp`).** For a character Kiln flies, the mover hook gives the mover a copy of the rows with
`velocityDefault` in all four for the length of the call (the iterator's slot points at the copy, and is put back
however the call ends); the game's own `Locomotion` is never written. Signatures `@rules/FlightMover.locomotion`
(`rules/flight.locomotion` 0x10) and `@rules/FlightMover.rows` (`rules/flight.spring_rows` 4), part of
`rules.flight`; `rules_sigdb_test.py` checks on both exes that the mover reads the slot once, uses it for the row only
and hands the iterator to no callee. Whether the game's sneak mode actually turns on in Kiln's flight on a real client
is what the guided check `rules.noclip-descent` records (it logs the steps of NoClip's flight with `InSneakMode` on).

### 8.2 A build tool out: sink and fast (0.2.0-dev.33.4) **[dis] [hyp]**
Report (12-12): with the Construction Hammer or another build tool out, Kiln's flight cannot sink or fly faster, default or
rebound keys; Creative Mode (Nexus 146) can, on its own keys (C sinks, Left Shift is fast; section 3 of creative-mode-146.md).
Kiln's flight reads exactly two inputs for them: the held `Sneak` and `Sprint` bits of `PlayerInput`'s digital word
(`flight.cpp` `mover_pre`, section 8.1), which the client's writer fills in `0x2477d0` (client 26430625): one
`PlayerInputType` after the other (`cmp rdi, 0x38`), the bit set when the type's input action reads held (`0xea2990`: byte 0
of the action's 0x118-byte record in the receiver) and the type is not in the consumed set (`0x473a40`; `0x473a10` sets it,
its callers are `0x249199` (bit 13, CancelAction), `0x3afdc5` (bit 0) and the code at `0x47993a..0x479990`, none with Sneak or
Sprint as a constant). **[dis]** Which part of that, or which server program after it, leaves the two
bits clear with a build tool in the hand was **not traced**: the receiver gives each action four bindings (`+0`, `+0x34`,
`+0x88`, `+0xbc`) and an enable byte (`+0xf2`) that its dispatch tests (`0xeaaf96`, `0xec5da0`), so the game has per-action
enabling it could use for a build mode, but nothing here shows it does. **[hyp]**

The fix does not depend on the layer: Kiln's own sink and fast keys (`kiln.flight.sink` C, `kiln.flight.fast` Left Shift),
read by Kiln's key dispatch, press `Sneak` and `Sprint` through `kiln.client.game_input` at the input sample (after the
writer, at `0x3af55f`; the word the input message copies is the word written there, docs/re/game-input.md) while the rules
fly the character, a build tool is held (`ItemInfo.EquipSlot` is `keen::EquipmentSlotType.BuildTool` by name; 3 on 26430625) and the character is in `BuildingFlying`. The server and the prediction read the
replicated bits as before, so no hook and no native flight code changed. The first press logs the game's own sneak and
sprint at that sample, so one client run with a hammer out shows whether the game drops them (and a client run where the log
says they were held would mean the loss is after the writer and this fix would not help, which is why it is written down).

## 9. Signatures
`sigdb/symbols/server.d/rules.json`, unique on the server and the client; `client.d/rules.json` extends it with the
client's two guards (docs/re/client.md):

| Symbol | Server | Client | Feature |
|---|---|---|---|
| `rules/FlyGate` (offset 41 into the pattern) | `0xc96ee` | `0x2dd74e` | `rules.fly` |
| `rules/ActorStateTest` (captured) | `0x3b7a0` | `0x21e4f0` | `rules.fly` |
| `rules/CurrentEntityId` (captured) | `0x65b870` | `0x9bf9e0` | `rules.fly`, `rules.cursor` |
| `rules/fly.entity`, `rules/fly.actor` | `0x6dc`, `0xa8` | the same | `rules.fly` |
| `rules/ZoneFlag` (offset 12) | `0x9cfaf` | `0x297c1f` | `rules.zone` |
| `rules/CursorFlags` (`rules/cursor.actor` 0xf8 / client 0x108, a check; the scope of the next row, not hooked) | `0x9fb20` | `0x29bfb0` | `rules.cursor` |
| `rules/CursorFlagsStored` (the mid hook: after the flags' store, below the entry) | `0x9fc1a` | `0x29c0aa` | `rules.cursor` |
| `rules/ShroudDrain` (+ `@rules/ShroudDrain.delta`, which checks `StepDelta`; offset 101; `rules/fog.actor` 0x48, `rules/fog.attr` 0x78, `rules/fog.state` 0xbf8) | `0xc1f35` | `0x2d5f95` | `rules.shroud` |
| `rules/GlideStep` (+ `@rules/GlideStep.abort/.xform/.velocity`, `@rules/Loco.input`, `@rules/Input.mask`, `@rules/Input.trigger`; `QuatRotate`, `StepDelta` captured) | `0x1d2320` | `0x432a80` | `rules.glide` |
| `rules/GlideGravity` (offset 133; `rules/grav.actor` 0xaf) | `0xa0f13` | `0x2a3643` | `rules.glide` |
| `rules/InputStickRead` (both stick loads literal, x 0x2c0 and y 0x2c4, and the write to `ActorInput.desiredLocalMoveInput` 0x18c / 0x194; one strategy per build shape, PlayerInput in r15 since 27054986) and `@rules/Input.stick` (`rules/input.stick` 0x2c0, the second capture beside `@rules/Loco.input`, at that site's x load: shape-neutral since 0.2.0-dev.32.14, so the two captures are compared on every build where the site resolves) | `0xcd6c1` | `0x2e1721` | `rules.glide_stick` (optional: without it the plane takes the camera's pitch) |
| `@rules/Input.camera` (`rules/input.camera_rot` 0x40, `rules/input.attack_dir` 0x5ad fixed; `QuatRotate` captured again) | `0xd2cde` | `0x2e6d3e` | `rules.glide_view` (optional: without it the plane takes F's pitch) |
| `rules/GliderAllowed` (offset 2; 7.2) | `0xc93a5` | `0x2de825` | `rules.no_glider` (since 0.2.0-dev.32.12) |
| `rules/FallLimit` (offset 46; `rules/grav.velocity` 0xcf = -0x31, `rules/velocity.y` 4; 7.3) | `0xa2384` | `0x2a5e04` | `rules.fall_speed` (+ `rules/GlideGravity`, `rules/ActorStateTest`; since 0.2.0-dev.32.12) |
| `rules/GlideStamina` (offset 88) | `0xdcfda` | `0x2f103a` | `rules.glide` |
| `rules/GlideSteerInput` (`rules/rot.actor_input` 0xd8 = -0x28, `rules/rot.move_z` 0x194, `rules/rot.player_input` 0x10, `rules/input.stick_mode` 0x2c8, `rules/glider.yaw_speed` 0x4d0, `rules/glider.pitch_speed` 0x4d4) | `0x815a6` | `0x26f4a6` | `rules.glide_steer` (optional: without it no steering, GlideSteer is denied) |
| `rules/GlideSteer` (offset 83, scoped to `rules/GlideSteerInput`; `rules/glider.pitch_speed` again, 2 votes; `rules/glider.roll_speed` 0x4d8) | `0x818f1` | `0x26f7f1` | `rules.glide_steer` |
| `@rules/GlideSteer.ctx` (scoped to `rules/GlideSteer` + 2048; `rules/rot.ctx` 0x1670; the call's target captured as `rules/GlideSteerEntityId`, which must be `rules/CurrentEntityId`) | `0x82001` | `0x26ff01` | `rules.glide_steer` |
| `rules/ApplyMaterials` | `0x22d480` | `0x495f20` | `rules.costs` (+ `items/tx.operator`, `world/programs.*`) |
| `rules/TerrainDamage` | `0x22c970` | `0x495410` | `rules.dig` (+ `gameplay/TerraformImpact` and its argument constants); `rules.mine_any` (since 0.2.0-dev.32.16; needs `rules.dig`) |
| `gameplay/TerraformImpact` (`rules/terraform.arg_root` 0, `arg_transform` 1, `arg_type` 2, `arg_damage` 3, `arg_range` 5, `arg_range_flatten` 7, static; the reach check's `tools/area.access_zones`, `tools/area.bases`, `tools/area.count`, `tools/area.shape`, `build/zone.stride`; 4.1) | `0x18e0b0` | `0x3ecd30` | `rules.tool_radius` (since 0.2.0-dev.32.16) |
| `@rules/FlightMover.locomotion` (`rules/flight.locomotion` 0x10, scoped to `rules/FlightMover` + 512) and `@rules/FlightMover.rows` (`rules/flight.spring_rows` 4, scoped + 640; the row is Locomotion + 4 + 16 x (InSneakMode + 2 x Strafing)) | `0x1d0b54`, `0x1d0b8f` | `0x4312b4`, `0x4312ef` | `rules.flight` (8.1) |
| `rules/ResolveActorCollider` (`rules/resolve.collider` 0xc0, `rules/collider.enabled` 5; the frame bytes literal; the switch-off branch's target captured as `rules/ResolveActorColliderOff`) | `0x95890` | `0x283ba0` | `rules.noclip` (needs `rules.flight` at run time) |
| `@rules/ResolveActorCollider.off` (scoped to `rules/ResolveActorColliderOff`, exactly its 59 bytes; `rules/collider.results_set` 0x50, 2 votes) | `0x97b19` | `0x285e29` | `rules.noclip` |
| `@rules/ResolveActorCollider.dynloco` (scoped to the step + 640; `rules/resolve.dynloco` 0x90; `rules/loco.state` 0x59 from `rules.flight`) | `0x95ac3` | `0x283dd3` | `rules.noclip` |
| `rules/client.HealthbarRay` (offset 73, scoped to `rules/client.Healthbar` `0x30bd70`; `rules/client.LineOfSight` `0xe88ee0` checked; `rules/client.hb.player_z` 0x278 fixed) | - | `0x30c4af` | `rules.healthbar_guard` (client.d only) |
| `rules/client.CameraInput` (offset 185; `rules/client.CameraTransform` `0xe98ea0` checked; `cam.obj` 0x5c8, `cpi.camera` 0x20, `cam.distance` 0x14a4, `cam.quat0/1` 0x14b0/0x14c0, `cam.offset` 0x148c, `cam.pivot` 0x1468 fixed) | - | `0x3af55f` | `rules.camera_check` (client.d only) |

## 10. Character flight's look and its actions (0.2.0-dev.32.37) **[dis] [data]**
Client 27234833 RVAs unless marked; capstone over read-only copies of all nine pinned exes, the player graph and
sequences decoded with `tools/kfc` from the 27234833 archive. Use: docs/kiln/services/rules.md "How it looks, and what
works in the air"; code: `native/services/rules/flight_pose.cpp`.

**Why the character froze.** `locomotion_animation` (update `0x43d250`; S 27235125 `0x1da900`) reads
`DynamicLocomotion.state` (`movzx esi, byte [rax+0x59]` at `0x43d6cb`), adjusts it a little (Sliding, Falling and Flying
shown as Walking when the collider says so) and switches over it: `cmp sil, 0xa; ja default` at `0x43d7ba`, jump table
at `0x44261c`. Cases: Walking `0x43f23f`, Sliding `0x4407bd`, Falling `0x440a30`, Flying `0x43d7db`, HangGliding
`0x43df67`, HookPulling `0x43ed18`, HookSwinging `0x43efaf`, ClimbingWall `0x43ea11`, **ClimbingLadder `0x43dcfc` = the
default**, Swimming `0x43e42d`, Diving `0x43e509`. BuildingFlying (11) takes the default, which writes no animation state
(`ServerAnimationGraphInput.animationStateId` +0x22c; every branch that writes one goes through `0x43cbb0` or writes
+0x22c itself). The ladder's states come from its own sequences; the building spark has no graph. So a player in
BuildingFlying keeps whatever state the last writer left: the jump sequence `Ability_Movement_JumpSingle`
(`e93947d8-…`) sets Jump `0x1097de4c` then Fall `0xdd657be9`; a cast or swing sets its own state and, its clip not
looping and nothing writing a locomotion state after it, holds the last frame. The player graph (`21319e83-…`) selects
every full-body state from the state id (input `0x5d2bfb0a`): `SM_Main`'s global transitions list them.

**Which states animate a flight.** The graph's air and water vocabulary: `AirborneLocomotion` (Jump `0x1097de4c`,
Fall `0xdd657be9`, LongFall `0x8f0240ab`, AirRanged `0x6afd7104` / `0x1dfb9cb4`), `Swim_FullBody` (Swimming_Idle
`0x9c99088c`, _Move `0xa21bf1b3`, _Sprint `0xc694970f`, Jump_HeadDive_Start/Loop `0x795448e3`/`0x64612762`),
`Dive_FullBody` (Diving_Idle `0x196d4ca3`, _Move `0x837acc99`, _Sprint `0xd2627c39`; an `OffsetBone` lifts the root
0.5 m), `Gliding_FullBody` (`0x901682db`, its loop driven by a GameplayStateProgression pin). Clip poses from forward
kinematics on the player skeleton (`87b29df6-…`, +z forward): Diving_Idle `ec5b220a-…` floats with the body tilted
~70° forward and little motion; Diving_Move's level clip `f103a19a-…` is a horizontal breaststroke (body +z 0.99), and
its blend on `ClientLocomotion.currentLeanPitchAngle` (`0xa6a829b0`, −90..90) pitches it down and up with the flight;
Swimming_Idle `e9626328-…` is upright treading; the head dive loop `0fde83cb-…` is arms forward but head straight down.
The Swimming branch picks idle/move/sprint by |Velocity| and `PlayerState` IsSprinting (0x2000) from
`LocomotionWaterConfig` GUIDs; the Diving branch the same plus the pitch; both skip their write while
`Actor+0xd24` is set (an action's animation runs), as the Falling branch does with `Actor+0x1b1 & 1`. The Falling branch
writes the air aim (`0x1dfb9cb4` for RangedWeapon state Aim, else `0x6afd7104`) while `RangedWeapon.stateMachine` is
not Holster, and LongFall while sky diving; its plain fall comes from the jump sequence.

**The locomotion-mode input.** After the switch (`0x4422cb`) the state goes through `0x42af60` (`cmp cl, 0xb`, table
`0x42afd8`) into id input `0xd0094953`: default `0x17ce15b9` (0-2, 5-8, 11), Flying `0x0e6339e4`, HangGliding
`0xc325baa0`, Swimming `0xd5ade2c5`, Diving `0x4ca50d8f`. The graph turns `BipedFeetIKSolver` off for Flying, Swimming
and Diving and picks the evade and teleport variants by it.

**The ranged weapon's gate.** `server_player_ranged_weapon` (update `0x2eefc0`; S 27235125 `0xd9910`) passes `blocked` (5th argument) to the
state machine `0x47e840` = dead, or not `0x47ace0(iterator)`. `0x47ace0`: false when dead, sky diving
(`PlayerState.playerStateMask` & 0x100), `DynamicLocomotion.state` = Sliding or `0x49c6a0(PlayerState)`; then true
when the actor is Grounded (`0x21e240(actor, 0)`) or already InRangeCombat (`ActorStateTest(actor, 25)`), else false.
So in the air a staff, bow or wand could act only when it was already in use on the ground. Item sequences of weapons
and consumables carry `SequenceRequirementMask`s (`ItemInfo.sequences[].requirements`): staff, bow, food, potions,
bandages and torches none; swords and hammers a plain Primary chain with none beside IsAirborne_Not_Falling/IsEvading
variants, and Heavy split into IsGrounded / IsAirborne (where BuildingFlying falls there was not followed; the
evaluator was not found). Sub-sequence actor-state requirements are empty in 2,164 of 2,175 sub-sequences.

**Kiln's links** (flight_pose.cpp; unique on all nine pinned exes, site contracts in `sites-rules.json`):

| Symbol | Server 27235125 | Client 27234833 | Feature | What |
|---|---|---|---|---|
| `rules/FlightPoseState` (offset 12; `rules/anim.dynloco` 0x60, 2 votes) | `0x1dad7f` | `0x43d6cf` | `rules.flight_pose` | sil = the state the switch sees |
| `@rules/FlightPoseState.actor` (scoped + 4096; `rules/anim.actor` 0, the dead test's `rules/ActorStateTest`) | `0x1db4f5` | `0x43de45` | `rules.flight_pose` | the Actor slot |
| `rules/FlightPoseMode` (offset 8; anchored on `mov edx, 0xd0094953`) | `0x1df983` | `0x4422d3` | `rules.flight_pose` | cl = the state the mode is made from |
| `rules/FlightRangedGate` (offset 49; `rules/ranged.dynloco` 0x20; the InRangeCombat test's `rules/ActorStateTest`) | `0x210de1` | `0x47adb1` | `rules.flight_ranged` | al = the Grounded answer |

Older builds (client 26430625 / 27054636 / 27063612 / 27093864, server 26430253 / 27054986 / 27094742) match at the
addresses in their build records with the same constants.

### 10.1 Superman's body and the sideways lean (flight-anim-2, owner's playtest of 3d3bf85f) **[dis] [data]**
"In the air the character plays the swim animation." The ids were right: the Diving branch (`0x43e509`) writes
`LocomotionWaterConfig`'s dive animations, `r14 + 0x208..0x238` = its `diveIdleAnimation`, `diveIdleSuffocateAnimation`
(actor state 0x2d), `diveMoveAnimation`, `diveSprintAnimation` (+52..+100 in the type; `r14` = the config's holder
+0x1d4), hashed by `0x2259f0` (FNV-1a over the GUID's 16 bytes): Diving_Idle `0x196d4ca3`, Diving_Suffocating
`0x82d433af`, Diving_Move `0x837acc99`, Diving_Sprint `0xd2627c39`. Those clips are the game's underwater swimming:
forward kinematics on Diving_Move's level clip `f103a19a-…` puts the hands at the hips (z -0.86) and in front of the
head (z +0.45) in turn, a breaststroke; Diving_Sprint `44c2b39a-…` the same at a faster beat; Diving_Idle `ec5b220a-…`
floats with the arms back. No clip of the player's graph holds a level arms-forward body: the head dive
(`0fde83cb-…`) has the arms over the head but the body head-down, the hookshot pull is upright on a rope, the glider
hangs from its handles. The game's own body for flying through the air is the sky-dive: `SM_Fall_FullBody`'s
`Jump_Long_Fall` (state `0x8f0240ab`, the Falling branch's write while `PlayerState.playerStateMask & 0x100`; a lean
blend on `0x399d81a5` over -45 `d2b38533-…`, 0 `43a91ee4-…` (body 60 degrees forward, arms out), +45 `7029ce77-…`).

**Where Kiln changes it.** After the switch, `locomotion_animation` writes the float inputs (setter `0x91e790` →
`0x91e7d0`: the first empty `{hash, value}` of `AnimationGraphInputs.floatInputs[16]`, no search by hash; lean yaw at
`0x4420bf` = `ClientLocomotion.currentLeanYawAngle` (+0x44) x a scale), then reaches `rules/FlightPoseMode`. There
the pass's `ServerAnimationGraphInput` is `[rbp + 0xf8]` (the pass loads it into r14 and adds 0x10 for the inputs at
`0x441197`), `animationStateId` its +0x22c (`0x43cbb0` compares and writes it, marking the component written when it
changes; no retrigger count), `Velocity` `[rbp + 0x70]` (the Swimming branch's speed), the `CurrentTransform` local
`[rbp - 0x70]` (copied from the iterator at `0x43d4a5` before the state is read; the Diving branch reads its quaternion
x y z w at +0x18). For Superman (shown Diving) a dive locomotion id becomes `0x8f0240ab`; an action's own state (the
branch skips its write while `Actor+0xd24`) stays. For Superman and Hover the lean yaw float gets the velocity's part
along the body's +x axis: a negative lean leans the body toward +x (the -45 and -90 clips: body and lower arm on +x).

**Strafing.** The game's sideways clips are ground locomotion only: `Move_Ranged_FullBody` and
`Walk_Run_TargetLocked_FullBody` blend on `0x28bb2ff6` (move direction, -180..180), set at `0x441590` from a value
each branch leaves in xmm13 (the Diving branch leaves its speed there, so the input means nothing in a flight).
Diving_Move and Diving_Sprint (level) blend on lean yaw at -260/0/+260, Swimming_Move and _Sprint at -90/0/90, the
sky-dive at -45/0/45. The mover's "strafing rows" (8.1) are acceleration, not animation.

Probes (all nine pinned exes, one match each): `@rules/FlightPoseState.graph` (`anim.graph_input` 0xf8, `anim.inputs`
0x10, `anim.state_id` 0x22c) and `@rules/FlightPoseState.motion` (`anim.velocity` 0x70, `anim.xform` 0x90 = -0x70,
`xform.rotation` 0x18, the glider's capture agreeing), part of `rules.flight_pose`.

**Not proven statically:** that the local player's drawn pose on a joined client follows its prediction's
`ServerAnimationGraphInput` (the prediction runs `locomotion_animation`, docs/re/world.md; the server's state reaches
everyone else either way), and which heavy-attack variant a flying character gets.

### 10.2 Levitate (0.2.0-dev.32.38) **[dis] [refl] [data] [cap]**

**The upright loop.** In the player graph, `SM_Main` enters `AirborneLocomotion_FullBody` on state
`0x6afd7104` (0.1 s blend), then `SM_AirborneLocomotion` enters `Idle_AirRanged_FullBody` (0.3 s).
Both conditions read just the state id. The Falling branch loads this id at `0x440c54` for ranged states
other than Holster and Aim. Aim uses `0x1dfb9cb4`. The idle selects a clip by input `0x6287fe46` with a
0.05 s blend. The Wand variant (`0x2ab91c30`) gives the relaxed arm spread. Across the 120 frames of
`92e2a6b7-…` and the 120 of its alternate `f7f46981-…`, the pelvis-to-head unit vector's up component
stays at 0.960–0.975. Fingertips are 0.64–0.73 m apart laterally (Staff `dbada882-…` gives 0.33–0.39 m).
One leg bends and the other trails 0.13–0.16 m behind the hips. Both variants loop at 1× for two seconds
with constant root transforms, no root motion tracks, no sequences and no progression pin.

**Keeping the arms relaxed.** The state also enables `UpperBodyRangedAiming`. Wand has an empty yaw
additive at every knot. Its pitch blend at −57°, 0°, +80° uses `EmptyAdditivePose` at zero. The pass
copies `ClientLocomotion.currentLookPitchAngle` (+0x4c) through the scale into graph float `0x3c857884`
at `0x44163d` (FNV-1a of the GUID at `0x155f748`). A successful Levitate selection zeros only that
existing graph float. The camera and the source angle stay untouched. The graph's out-of-ammo additive
excludes this idle. Staff channels and casts require separate overlays.

**How the game refreshes the selector.** The `1_Player` template has `EquipmentAnimationSets` (initially None)
and `ServerAnimationGraphComponent2`. The checks at `0x44215f..0x442195` skip the helper at `0x4422c6`
if either is absent or the optional `AnimationGraphSystem` singleton is missing. Otherwise the helper
(`0x42cbc0`, server 27235125 `0x1ca210`) reads the primary set byte and writes the selector before
`FlightPoseMode`. Its table at `0x42ce3c` gives these graph ids in `PrimaryAnimationSet` order.

| Set | Id | Set | Id | Set | Id |
|---|---|---|---|---|---|
| None | `0x72b9b21e` | SingleAndShield | `0xf60ba591` | SingleNoShield | `0x2e3f7ee8` |
| DualWield | `0xb36ce9c0` | TwoHanded | `0xb9dc0386` | Bow | `0xeb419a54` |
| Staff | `0xe2f54165` | Wand | `0x2ab91c30` | GreatSword | `0x5d873232` |

The id setter (`0x93f7c0`, server `0x778570`) updates a matching key or fills the first empty slot in
`AnimationGraphInputs.idInputs` (+0x158, four 8-byte hash/value pairs). Its three direct calls write
primary (`0x42cca3`), secondary (`0x42ccee`, key `0xbc5f5b31`) and then mode (`0x4422e3`, key `0xd0094953`).
`server_clear_animation_graph_inputs` saves the previous inputs and clears the active floats and ids each
step (`0x34d289..0x34d333`, id stores at `0x34d32b` and `0x34d333`). The joined-client prediction census
in [world.md](world.md) includes the clear, equipment update, locomotion, replication and graph update.
The graph update requires `AnimationGraphSystem`.

**Scope and fallback.** Kiln checks the flying character's `Actor.currentServerAction.animationStateId`
(+0xc20 + 0x104, the dword tested at `0x43e8fb`). It leaves a real action alone. Ground and ranged aim
use the paths in §10. For an airborne idle only, the same record's mode hook replaces a known dive id
from §10.1, edits one existing recognized primary selector and passes Flying (3) to the mode function.
That produces `0x0e6339e4`, which disables feet IK. The actor retains its equipment, action state and
actual locomotion. A missing, duplicate or unknown selector falls back to Superman for that pass.

`rules.flight_levitate` requires `rules.flight_pose`. All five patterns of `@rules/FlightPoseState.levitate`
match once each on all nine pinned executables, capturing `anim.action` 0xd24, `anim.levitate` 0x6afd7104
and checking the selector writer. Both the setter and the per-step clear must capture the same
`rules/anim.ids` offset (0x158). A mismatch disables Levitate. If the layout or a pose hook fails at
runtime, Kiln withdraws the capability before negotiating the flight rules. All nine builds have the same
player graph (`21319e83-…`, SHA-256 prefix `784770c478fc6bac`). The seven archives from build 27054636 onward
also have identical skeleton and clip bytes. These measurements establish the selection and the base
pose. The final blends on a playing client and a watching client still need visual confirmation.

## 11. Open
- The undo-record step of a blueprint placement outside every base (2.2): with `IsNearBuildingZone` forced (2.0) the
  server also decides `CanUndoBuildingAction` from the player's undo record, as inside a base.
- The program order is taken to be the table order (the network copy #53 before the drain #349) **[hyp]**.
- What a client shows: the character moved under the spark, the prediction of costs, a stamina dip.
- The end loop reads the program's `HitEvent`s (its only events-in): a hit on the player without flag 0x4000 ends the
  flight **[dec]**; which hits carry 0x4000 was not followed.
- The knowledge id at `.rdata 0xbe3cfc` (which unlock gives the fly mode) was not decoded.

## 12. Passing lift in a glider step (0.2.0-dev.33.37) **[dis] [refl]**

Server 27410843 and client 27410447, respectively. The skill in §7.5 uses an Impulse kept alive
while hang gliding. `locomotion_impulse` (1e28d0 / 4451d0) has no Velocity slot. It scales a
displacement by StepDelta (server 1e2d09) and adds Y directly to CurrentTransform in signed 32.32
(1e2d90 / 445690). In contrast, the world's `locomotion_glider_upstream` (1e16d0 / 443fd0)
adds to Velocity (Y store 1e2256 / 444b56). The turbulence branch in actor_rotation changes yaw
and roll (§7.1). A switch for turbulence alone cannot provide temporary lift.

Air currents use the end of that same displacement interval, after velocity (96680 / 285f20)
and the skill, immediately before resolve_actor_collider (90de0 / 280680). Its descriptor includes
Actor and writable CurrentTransform on both sides. No live impulse
is required. The movement job provides ProgramTime (664a10 / 9cbaf0) and StepDelta (6649f0 / 9cbad0).
InputApply (604c10 / 96c090) copies the accepted record with mapped clock at [rsi+4] (604fef /
96c46f). The server uses that observation only on its own step and connection. Held inputs and
prediction use job time. The client world's Pre step can span several replays.

Both sides count the same clock [dis, server only]. Each player has up to 64 queued inputs, stride 0x28, with
the client's tick at +4. InputApply applies the entry whose clock equals the server's own (604f2d), else the
newest older one that wasn't applied yet (604f66). It also keeps a running average over 32 entries of how many
clocks early they come (604d60 to 604f06, player +0xa68). So an input in time is applied at its own clock, and a
late one at a later server clock than the client predicted it for. The client starts at the received tick + 10 and
was measured 1 to 6 ahead of the newest received one ([network.md](network.md)). That the average goes back to
the client to steer its clock is likely, not seen.

Verifying these clock pairings in motion and the collision sweep still needs a game.
