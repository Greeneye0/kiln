# Player/world interaction on the dedicated server (svn 1285601): evidence for kiln.gameplay

Build: dedicated server Steam 26404334 / svn 1285601, exe sha256 `c5c9fe50…`, image base `0x140000000`; addresses are
RVAs. Cross-checked against build 1273043. Sources: EMF 0.3.3 docs (MIT;
`engine_parts/inventory_crafting.md`, `world_building_daytime.md`, `re_events.md`, `re_villager_jobs.md`,
`re_villages.md`, `re_teleport.md`, generated event layouts in `sdk/include/emf/generated/components.hpp`), program
descriptors read from the exe (`.rdata`, 0x188-byte `ProgramDesc`s: name, update, access lists), capstone
disassembly, Ghidra 12.1.2 headless decompiles (no auto-analysis), the offline resolver (`tools/sigport/sigdb_check.py`
on both builds), and the lab `gameplay` (a copied save, no player). Tags: **[desc]** program
descriptor, **[dis]** disassembly, **[dec]** decompile, **[cap]** typed-hole capture in
`sigdb/symbols/server.d/gameplay.json`, **[rt]** runtime in the lab (kiln.log quoted).

## 1. The key finding: pending ECS events are changeable in Pre

- `EmitEvent` `0x5fcfc0` (old `0x5f6bb0`; EMF sig `48 83 EC 28 4C 8B D9 41 81 F8 00 01`) `void* (Buffer* b, u32 hash, u32
  size, u16 programId)`: `Buffer = {u8* base; u64 cap; u32 used}`; appends `{u32 hash; u16 program; u8 size; u8 0;
  data[align8(size)]}` and returns `data` (zeroed); refuses `size >= 0x100`. **[dis]** Programs call it with
  `JobEventBuffer(J)` `0x661310` (`mov rax,[rcx+0x1b8]`) and `JobProgramId(J)` `0x65f5f0` (`movzx eax, word [rcx+0xb8]`),
  `J` = the events-out iterator slot. **[dis] [cap]**
- `DeliverEvents` `0x6c2300` (old `0x6ba490`) is called by **SimStep** (`0x6c8f10`, call at `0x6c8f6c`, before any
  program runs) with the step's storage: for every job buffer in `storage+0x7b9ef0` (array, stride 0x18, count
  `storage+0x7b9ef8`) it walks the records, looks the hash up in the registry's event map (`registry+0xe16dc0` bits,
  `+0xe16dc8` cap, `+0xe16de0` keys, `+0xe16df8` u16 values, `+0xe16e0c` count; registry = `*storage`), appends the data
  to that type's queues (`storage+0x7b9e58` and `+0x7b9e80`, 0x48 bytes per type) with `0x5feb60`, then sets the buffer's
  `used` (+0x10) to 0. **[dis] [cap]**
- `0x5feb60` copies **the queue's element size** (`[queue+0x14]`) from the record's data, not the record's size byte:
  a record can be retyped to a smaller event type in place. **[dis]**
- So everything programs sent in step N sits in the job buffers between SimStep N and SimStep N+1, i.e. during Kiln's
  Pre of N+1, on the tick thread with no job running, and the game's readers only get it after Kiln looked.
  kiln.gameplay reads them there (observe), and neutralizes canceled ones (cancel):
  `pending events readable in Pre: 2 record(s) in step 275` **[rt]**.
- Queue layout (for the delivery check): `+0x14` element size, `+0x18` count, `+0x30` page base, `+0x40` first page
  (1-based, 0x800-byte pages, `+2` next page, events from `+8`, 0x7F8 usable). The queues still hold step N+1's events
  in Post N+1: `delivery check (Post): DeclinedInteraction queue holds 1 event(s) of 12 bytes, 1 of them the 1 Kiln
  declined` **[rt]**.
- Without players the world sends almost nothing: `pending events over 1500 walks: 7 type(s): 7c31fc55 x9, 82e404b2 x4,
  a4766fb7 x3, 730ab56d x3, d079d101 x2, 13f49577 x2, 7fe02e20 x1` (all but two from the test's injections). **[rt]**

## 2. Programs involved (descriptors, svn 1285601) **[desc]**

| Program | Update | Flags | What matters |
|---|---|---|---|
| `player_crafting` | `0xd2250` | 0x210 | `PlayerInput.playerCraftingAction` (+0xbc; version +0xf8, type +0xfc) vs `ServerConsumedPlayerInput+0x44`; type 0 sends `CraftRecipeEvent` {operator = player, station +0xbc, recipe +0xc0, amount u16 +0xc8, selections +0xd4..} |
| `handle_crafting_events` | `0x8ad90` | 0x200 | events-in `CraftRecipeEvent`; per entity with `Crafting`: events whose station == current entity → `RecipeFind` `0x940a30`; the two altar workshops (`b326e042`, `6f7d5d2f`) need `BasicPlayerInfos+0x9D & 0x10` (CanExtendBase); `CraftRecipe` `0x210f00` `amount` times |
| `factory_station` | (via `0xe43c2`, `0xe4545`, `0xedcc0`) | | automated stations: `CraftRecipe` with operator == station every step (MissingMaterials when empty) **[rt]** |
| `interaction_attempt` | `0xa4e80` | 0x4 | events-in `AcceptOfferedInteractionEvent`; host's `InteractionOfferRuntime` must be active (+0x2d), offer == +0x28 and free (+0x24/+0x18) → `InteractionAcceptedEvent`, else `DeclinedInteraction` {guest, host, offer} **[dec]** |
| `player_control_not_predicted` | `0xcfa60` | 0x200 | events-in `DeclinedInteraction`: guest == current entity and `Actor+0x88 == offer`, `Actor+0x78 == host` → ends the interaction sequence (`0x36990`) **[dec]** |
| senders of AcceptOffered | `player_control_action_sequence` `0xc8c40`, `path_walking` `0x1ff610` (villagers) | | |
| `loot_pickup_item` / `immediate_loot_action` | `0x1a9200` / `0x1a51f0` | 0x200 / 0x4 | events-in `LootInteractionEvent` (sent by `actor_game_events`, `player_control_action_sequence`) |
| `player_building_blueprints` / `_place_prop` / `_dismantle` / `_undo` | `0xc4410` / `0xc6280` / `0xc4e20` / `0xc6dd0` | 0x200/0x210 | no events-in: they read the actor's action-sequence events (`0x34520`, PlaceVoxelObjectEvent `0xde627227` …) of the current animation window, i.e. created and consumed inside one step; the building core below |
| `server_cursor_no_prediction` | `0x9cbd0` | 0x10 | reads BuildZoneSystem, BasicPlayerInfos (permissions): writes `ServerCursor` whose `+0xc`/`+0x10` error code the building programs require to be 0 (`0x393f0`) |
| `impact_simulation` | `0x197cb0` | 0x1200 | runs impact functions incl. `terraforming` |
| `random_spawner` | `0x103bb0` | 0x10 | `with PlayerInRange`: only near players; spawns through `QueueSpawn` (call `0x106282`) |
| `teleport` | `0x916a0` | 0x10 | applies `Teleport` (docs/re/world.md) |

## 3. Crafting

- `CraftRecipeEvent` (0x38): `+8` operator, `+0xc` station, `+0x10` recipe, `+0x14` u16 amount, `+0x18` category
  selections (player_crafting fill **[dec]**, EMF layout).
- Cancel in Pre: station := 0. handle_crafting_events compares the station with its current entity (`if (*piVar17 ==
  *piVar7)`) and skips the event silently: nothing consumed, no log line. **[dec] [rt]** `PASS chest unchanged by the
  canceled craft: input 4 -> 4, output 1 -> 1`.
- `CraftRecipe` `0x210f00` `int (CraftContext*, RecipeInfo*)`: ctx `+0` operator, `+4` station, `+8` station workshop;
  returns 0 crafted, 2 no room, 4 missing materials/requirements, 5 missing props (EMF; 4 seen for empty factories
  **[rt]**). Hooked for observation only.
- `RecipeFind` `0x940a30` `RecipeInfo* (u32 id, RecipeRegistry*)`, map at registry `+0x48` (count `+0x9c`, cap `+0x58`,
  bits `+0x50`, keys `+0x70`, values `+0x88`) **[dis] [cap]**; workshop map `+0xF8` (keen map, values 0x1008 B, u16
  count at +0x1000). RecipeInfo `+0x10` id, `+0x24` workshop, `+0x28`/`+0x30` inputs/outputs BlobArrays (48 / 24 B
  items, item `+0x10`, count `+0x14`), `+0x38` duration, `+0x48` props mask: consistent at runtime (`station 1318
  workshop 4da88f73: 166 recipe(s)`, the 166 workbench recipes EMF counted).
- Lab run (Kiln's program sends the event, operator = chest 1126, station = workbench 1318):
  ```
  event CraftEvent operator 1126 station 1318 recipe 2cd4c47e x1 injected True canceled False
  event ItemCraftedEvent operator 1126 station 1318 recipe 2cd4c47e workshop 4da88f73 result Crafted (0) outputs [55bf8eb8 x1]
  event ItemPickupEvent receiver 1126 source 0 item 55bf8eb8 x1 slot 1448:0 hidden False
  PASS chest after the craft: output 0x55bf8eb8 0 -> 1, input 0x07e67b5b back to 0
  ```

## 4. Interaction and loot

- `AcceptOfferedInteractionEvent` (0x18): `+8` guest, `+0xc` host, `+0x10` offer; `InteractionAcceptedEvent` same
  layout; `DeclinedInteraction` (0xc, derives from the old `Event`, no timestamp): guest, host, offer. **[dec]**
- Cancel in Pre: the record is retyped to `DeclinedInteraction` {guest, host, offer} (hash `0x13f49577`, data rewritten).
  That is what interaction_attempt sends when it refuses, and the readers (`player_control_not_predicted`) end the
  guest's interaction sequence on it. Verified delivered: `delivery check (Post): DeclinedInteraction queue holds 1
  event(s) of 12 bytes, 1 of them the 1 Kiln declined` **[rt]**.
- `LootInteractionEvent` (0x80): `+8` guest, `+0xc` host, `+0x10` offer, `+0x14` lootAll, `+0x78` bypassInteraction
  (EMF layout; the size byte checked per record). Cancel: same retype. Loot-all with bypass from container 1127 into 1126
  moved all 8 stacks and sent 8 `PickupEvent`s (receiver 1126, source 1127) **[rt]**; the canceled one moved nothing.
- `PickupEvent` (0x30): `+8` float3 position, `+0x14` item, `+0x18` count, `+0x1c` pickedUpBy, `+0x20` pickedUpFrom,
  `+0x24` slot {u32 inventory entity, u8 index}, `+0x2c` hideInUi. **[rt]** (`slot 1448:0`, item ids match the recipe).
- Offers: without players `interaction_offer` (`with PlayerInRange`) keeps offers inactive, so the game declined the
  test's villager → chest attempt (offer 0): `InteractionResultEvent guest 1318 host 1126 offer 0 accepted False`.
  An accepted attempt needs a client.

### Who sets PlayerInRange **[static]**

Server 27410843 (S) and client 27410447 (C, a host's own world), read as bytes, nothing run. The rule below (both
thresholds, by pattern) is in all 5 server and 6 client builds kept, from 26430253 / 26430625 on.

- No ECS program does it: none lists `PlayerInRange` under `add`. The world update S `0x6cccd0` starts one job a step (S
  `0x676d00`, work S `0x64c1f0`, C `0x9b33f0`) over **every** archetype. The component registry keeps the indices it uses (S
  `0x6219d0`: CheckPlayerInRange at `+0x132`, PlayerInRange at `+0x134`).
- **What it looks at, every step:** each entity with `CurrentTransform` and `CheckPlayerInRange` and without `PlayerState`.
  No changed cell, moved flag or interval starts a look, so a component just added is seen in the next step. The entity grid
  cell is updated in the same loop (S `0x64c5cf`) and does not gate the check.
- **What it compares:** squared distance in three axes between **whole metres**: `CurrentTransform` and each player's
  `PlayerFocus` (his own position, or the camera's while an input flag says so: `player_focus` S `0x104550`), both 32.32
  shifted right by 32. With `d` = `CheckPlayerInRange.distanceInMeter`:
  - without `PlayerInRange`: on when a player is at most `d - 2` away (0 when `d` is 0 or 1) (S `0x64ca54`, C `0x9b3c54`);
  - with it: off when every player is farther than `d + 2` (S `0x64c8e1`, C `0x9b3ae1`).
- **More than three players in a server world** (`[world+0x380]` > 3) with AVX on the machine: another loop in the same job,
  eight players at a time, that leaves out the limits themselves: on when a player is *nearer* than `d - 2`, off when every
  player is at `d + 2` or farther. `d` = 0, 1 or 2 then never lights.
- **Then:** at most 32 changes a job and step (the rest in the next). S `0x605b00` puts the component on or takes it off at the
  next world update, before that step's job. An entity that loses `CheckPlayerInRange` keeps the `PlayerInRange` it has.
- `interaction_offer` (S `0xa8c90`, `with PlayerInRange`) then sets `isOffered`. It does not run without the component, so the
  byte keeps its last value once the players have left; the prompt then ends by `interaction_query_new`'s own geometry.
- **So `d` = 4 lights at 2 m,** not at 4: a player 2.4 to 4 m away stays dark until he or the entity enters another whole
  metre that brings the two within 2. Cutting to whole metres can add up to 1.73 m, so `d` = range + 4 is the
  smallest margin that lights at every point within any range, for any number of players. `Offers` and EMF's offers write
  that (255 at most).
- **What a player sees is narrower.** `interaction_query_new` (S `0xa9170`, C `0x2ad240`) takes a lit offer as a candidate only
  within 1.25 m of the entity's collision shape (2.5 m round the building spark in build mode): S `0xa4720`, `0xa50f0`,
  distance S `0xa44a0`; C `0x2a8410`, `0x2a8de0`, distance C `0x2a8190`. So the margin shows no prompt 2 to 6 m outside the
  range.
- **Who picks what a press is for [static]** (server 27410843). Not the client. The server runs `interaction_query_new` itself (flags
  0): from the player's own `CurrentTransform` (S `0xa931c`; the spark's in build mode, S `0xa936f`) it tests what is near and
  writes the best into `SelectedTargets`, slot 2 (S `0xa9c0d`; the other callers of the slots' writer S `0x16c010` and of
  S `0x163de0` name slots 3 to 7, 12 and 14; code that writes the component without them was not looked for). From
  `PlayerInput` the test takes the camera, for the 35 degrees of view.
  The press (`player_control_action_sequence` S `0xca800`, S `0xb54b0`) reads the host from that slot (S `0xb5572`) and sends
  `AcceptOfferedInteractionEvent` with it (S `0xb55be`). The two other senders are the special interactions (S `0xb8d99`, slot 12)
  and an NPC's (S `0x202ba7`). So a player's press reaches Kiln only from 1.25 m off the entity's body, and what lies side by
  side or behind a wall is decided before.
- **The offered mark stays [static]** (server 27410843, S `0xa8c90` read whole; the program lists of sigdb). `interaction_offer`
  is the only program that writes `ClientInteractionOffer` (`isOffered` at +8, which the HUD's `player_ui` reads) and it runs
  only on entities with `PlayerInRange`. So the component going off puts nothing out: a prompt, once lit, ends by the
  candidate's own geometry above. The mark is the entity's, not a player's: it can't be taken back for one of them. Only the
  pick is the player's own, and the query writes it anew every step.
- **`Offers` takes a press up to range + 2 m** (since 0.2.0-dev.33.33; before, up to the range), in true metres between the
  two positions: 1.25 m for the above, the rest for what moves between the pick and the press. A body that reaches `e` m
  from its position is pressed from at most `e` + 1.25 m, so with a range of `e` no prompt is shown and then declined.
- **The game's own data** (server 27410843, 12454 templates): every template with an offer has `CheckPlayerInRange`, at 100
  (1983), 32 (604), 5 (40), 4 (22) or 255 (21), never 0. 362 of the 1724 looks a prop can start from have neither. A component
  Kiln adds to a template starts zeroed, so a placed block's offer gets 32 there.

### OfferDistance in interaction_query_new (0.2.0-dev.33.37, static)

On server 27410843 and client 27410447 the range and angle routine at S `0xa50f0`,
C `0x2a8de0` saves the candidate root from r9d. It passes that id in r8d and a pointer to
three floats in metres in r9 to S `0xa44a0`, C `0x2a8190` (`gameplay/OfferDistance`).
The return addresses S `0xa5258`, C `0x2a8f48` are `gameplay/OfferDistanceRet`. At that
point the caller copies xmm0 to xmm13 and compares it with the square of the ordinary or
build reach. The distance is used again to score the candidate. On client 26430625 an earlier
rejection clears eax but jumps to the epilogue before reaching the distance call.

The first custom reach installs an after hook on that distance routine. For this caller and
a matching root only, it maps the distance to the server's oriented box or joint onto the
ordinary 1.25 m interval and returns its square. Outside the requested reach or range plus
2 m it returns a miss even in build mode. The surrounding search (about 10 m), angle,
occlusion, ranking and offer id checks still belong to the game. Prediction gets the server's
geometry on an optional channel. A moving target can advance between messages.

`Offers.PickOf` reads `SelectedTargets.targets[Interaction].targetRootEntityId` on the
server. On this pair that is target 2 of 16, stride 136, root at byte 96 within the target.
The lab bot checks this result before queuing a request. No target slots are overwritten.
See `native/services/gameplay/tests/offer_reach_sigdb_test.py` for the call site checks.
Player-visible timing remains to be checked in game.

## 5. Building and terraforming (hooks; no player in the lab, so installed-and-silent only)

| Function | 1285601 | 1273043 | Signature / refusal |
|---|---|---|---|
| `PlaceBlueprint` | `0x225c10` | `0x220030` | `bool (BuildingOp*, const PlacementRecord*, u32 item)`; current payload includes pos +0, rot +0xc, **material u32 +0x1c, flag byte +0x20** (corrected dev.28 [static]); return → `BuildFinish` r9b |
| `PlaceProp` | `0x2253d0` | `0x21f7f0` | `bool (op, PropDesc* /*+0 template GUID, +0x10 float3 pos*/, u32 item)` **[dec] [dis]** |
| `DismantleBlock` / `DismantleBlock2` | `0x226440` / `0x226fd0` | (call-site patterns do not match) | `bool (op, payload*, u32 item)`; first reads transform, **second only opaque u64 lookup key at +0x18, not transform** (corrected dev.28 [static]) |
| `PickUpProp` | `0x227f50` | | `bool (op, {u32 entity; u8 flag}*, u32 item)` **[dis]** |
| `BuildFinish` | `0x22a5f0` | `0x224d7c`-area | `(op, InventoryTx*, u32 material, bool success)`: success → commit; failure → inventory rollback **and pending undo-record discard, never voxel rollback**; always UiBuildingEvent {player, material, secondary, **isUndoAction**, success}; op+0x151 is undo, not replay (corrected dev.28 [static] [refl]) |
| `TerraformImpact` | `0x18e0b0` | `0x1888f0` | impact function `Result* (Result* out, args**, ImpactContext* ctx)`; arg i = `ctx[2] + *(u16*)(ctx[0] + 0xe + (handle_i & 0xffff)*0x18)`; arg0 player u32, arg1 WorldTransform (i64 32.32), arg2 u8 TerraformingType; its own early exit for a missing argument writes `{u8 0x18 @0, u32 0 @4, u8 0 @8}` **[dec] [cap]** |

- **Which cells a building action changed (1.0, `KilnGameplayEvent.box_min`/`box_max`) [static, not run in a game].** None of
  these calls returns the cells it wrote. A keyed `DismantleBlock2` looks its block up first: the two half-metre grid
  endpoints of that block are the box. A terraforming call carries its position and a reach (abilities.md, the work box):
  position +- reach, one metre more for the cell the edge falls in and the next. `PlaceBlueprint` (server 27410843 `0x2294d0`)
  names the shape item only: its third argument is the item the shape is built from (`0x2308d0`, `0x22f230`), the record's
  +0x1c the material's (it reads its voxel material, `+0x448`). Kiln.Gameplay reads its `equipment.placementAABBmin/max` when a mod asks. `DismantleBlock` (by transform) names no block
  and gets no box. That a dig changes nothing outside its reach and a metre (the game's cleanup of cut-off terrain), and that
  a shape's cells lie within its box as far as it reaches from the placement point, are open: see the lab steps of the lane.

- **Terraforming: whose call it is (since 0.2.0-dev.32.37; server 27235125 S `0x1918e0`, client 27234833 C `0x3f2840`,
  the same bytes) [dis].** `mov r13, [r8 + 0x30]` (S `0x191908`): the impact's iterator context (NativeCtx+0x30). With
  argument 0 (root) bound the call takes the player-tool path (permission flags, BuildAreaIntersects, cursor and undo).
  Unbound (every explosion program, a meteor, creatures' terrain damage, Base_Terraform_Explosion `ea4abbf1`), S
  `0x192331`: `r = ImpactRootId(iter)` (S `0x9a5030` / C `0x126ba90`: `[iter+0x20]` = the current entity's
  ImpactHierarchy, `.rootImpactId` +4, else `CurrentEntityId(*iter)`: the impact itself), `p = ImpactPermissionId(iter)`
  (S `0x9a4fc0` / C `0x126ba20`: `.permissionCheckId` +0xc, else the invalid id); `who = r if 1 <= r <= 1023, else p if a
  player, else none` (`lea ecx,[rbx-1]; cmp ecx,0x3fe; ja`); none = no check at all; else
  `EntityCheckPermissionsCall(who)` (`0x166270`): `!(flags & 8)` → error 6, `!(flags & 4) && BuildAreaIntersects(box)`
  (`0x95c770`) → error 6. `SpawnFromImpact` with breakImpactHierarchy clears parent, root and weaponPide only:
  `permissionCheckId` survives, so a thrown TNT's crater child is checked against the thrower. sigdb feature
  `gameplay.terraform_owner` captures the getters and `ctx_iter` (0x30), `iter_hier` (0x20, both getters agree),
  `hier_root` (4), `hier_perm` (0xc); `terra_owner.h` reads them as the game does. Before 32.37 kiln.gameplay's hook
  returned on an unbound root (`if (!a0 || !a1) return;`), so explosions and creatures passed every Kiln zone, and it
  judged a call by its point; it now asks the zones about position ± the range the call's kind works with (arg 5; also
  6 for Add, 7 for Flatten / FlattenHorizontal, the kinds by name through kiln.types; all bound ones where they do not
  resolve).
- A zone refusal returns `false` without running the core: the caller passes it to BuildFinish (rollback, nothing
  consumed, `UiBuildingEvent.isSuccessful = 0`). Terraforming returns the 0x18 result before any voxel/inventory work.
- PlaceProp's inside (since 0.2.0-dev.32.12, Kiln hooks it there, not at its entry; **[dis]** on client 26430625 /
  27054636 / 27063612 and server 26430253 / 27054986): prologue `push rbp, rsi, rdi, r13, r15; lea rbp,[rsp-0x10];
  sub rsp,0x110` (26430625 / 26430253 spill rsi and rdi to the home slots instead of pushing them), then
  `mov rax,[rdx+8]; mov edi,r8d; or rax,[rdx]; ...; je` to `xor al,al` and the epilogue when the descriptor's template
  is empty: that exit runs with the frame exactly as the prologue left it, before r12, rbx, r14 and xmm6..8 are saved
  (only after the function's second branch). The success path sets `mov al,1` and restores those; 27054636 and later have an epilogue per path,
  the older builds one shared epilogue (`lea r11,[rsp+0x110]`) both paths jump to. Sites: `gameplay/PlacePropBody`
  (the first instruction after `sub rsp`), `gameplay/PlacePropFalse` (that `xor al,al`), `gameplay/PlacePropDone`
  (after `mov al,1`), `gameplay/PlacePropDoneFalse` (after `xor al,al`); `native/services/gameplay/tests/
  place_prop_sigdb_test.py` checks them on each exe.
- Where the server's own permission lives: `BasicPlayerInfos[e-1]+0x9D` holds the user group's permission bits (bit 0
  KickBan = the "admin" bit `IsAdmin` `0x165720` reads, `0x10` ExtendBase checked by handle_crafting_events). The
  build-zone / permission test for building is inside `server_cursor_no_prediction` (writes the ServerCursor error
  code); not isolated further (it computes a code per cursor position, so per-zone refusals belong at the core calls).

## 6. Natural spawns

- `QueueSpawn` `0x5fb1c0` (old `0x5f4da0`) `u32* (cmd?, u32* out_id, ?, u32 parent?, const Guid* tpl, const
  WorldTransform* xf)`: builds a SpawnRequest with a CurrentTransform component (`0x27ac564`, 0x38 B) and calls the
  queued create `0x5fb3d0` (which writes `*out_id`, 0 on failure: "[ecs] Can not create entity with template guid 0").
  Callers: random_spawner (`0x106282`, return address `0x106287` captured as `gameplay/RandomSpawnerSpawnRet`),
  admin_player, animal_reproduction, animal_upgrade_interaction, spawn_random_loot_on_destroy,
  find_npc_to_npc_interactions. **[dis] [cap]**
- random_spawner stores `*out` and branches on 0 (`cmp dword [rax+8],0; jne`), so a refused spawn (`*out = 0`) takes the
  game's own "no entity" path. **[dis]**
- Spawn-rate knob: `GameSettings.randomSpawnerAmount` (+0x54, live) is already in kiln.settings (docs/re/settings.md).
- No player → random_spawner (`with PlayerInRange`) never ran in the lab: `natural spawn events seen: 0`.

## 7. Teleports

- Every game teleport (fast travel, portal, respawn, admin, kiln.world) adds a `Teleport` component through a command
  buffer at the end of a step and program `teleport` applies it the next step (docs/re/world.md). In Pre of that next
  step the component exists with `applied` (+0x48) = 0; target WorldTransform at +0, target entity +0x38, ground search
  +0x49.
- Cancel: `applied := 1`; the game's teleport program then removes the component without moving (`cmp byte
  [rbx+0x48],0` → kind-4 removal). Retarget: overwrite the target position. **[rt]**
  ```
  event TeleportEvent 1160 from (3801.9, 834.0, 1424.6) to (3798.9, 834.0, 1424.6) ... canceled True
  PASS the canceled teleport did not move it ((3801.9, 834.0, 1424.6))
  teleport of 1160 redirected to (3798.9, 834.0, 1426.6)
  PASS redirected teleport landed at (3798.9, 834.0, 1426.6) (asked (3798.9, 834.0, 1424.6) ...)
  ```
  (kiln.world reports its own canceled request as "not moved ... the Teleport component was removed" after 10 s.)
- TeleportCount (u8 at +0) changes after the move: `event TeleportedEvent 1160 from (3798.9, 834.0, 1424.6) to
  (3801.9, 834.0, 1424.6) count 1`.

## 8. Not done / open

- Item drop: see section 10 (Enshrouded has no world drop; discards are inventory actions).
- Pickups by walking over items (`loot_pickup_in_range`, no event) can only be observed (PickupEvent), not canceled.
- Undo (`player_building_undo` → `0x228920`) is not hooked: an undo inside a zone is not refused.
- Whether clients predict building and correct themselves when the server refuses (client checklist).
- The DeclinedInteraction a player gets from a Kiln cancel ends the sequence when Actor+0x88/+0x78 match the offer;
  confirmed only by code reading.
- `d079d101`: an unidentified event type seen twice in the idle world.

## 9. Every entity created / destroyed (kiln.gameplay ENTITY_JOINED / ENTITY_LEFT)

- Two immediate engine functions do all creation and destruction (docs/re/spawn.md for their signatures):
  `createEntity` `0x623ce0` (1273043 `0x61d350`; callers: SpawnWrapper `0x620cf3/0x620d39`, the save loader
  `0x628e66`, `0x635f37/0x635f89`, `0x66e94e`, `0x677ba8`, and the command executor `0x6bf473` that runs the queued
  creates of game programs, e.g. `0x5fb340` used by 40 programs) and `destroyEntity` `0x63e8a0` (1273043 `0x637730`;
  12 callers incl. the game's removal loops `0x60af80`/`0x60b2c0`, the command executor `0x6bf546`, `0x6c8622`,
  `0x6c917f`). **[dis]** Resolved by kiln.spawn's own sigdb entries (`spawn/CreateEntity`, `spawn/DestroyEntity`);
  feature `gameplay.entities` in gameplay.json lists them with the entity-map constants.
- A creature's child entities (weakspot head, hookshot pull, VFX link) are created **inside** createEntity of the
  parent (same thread, same call: the hook sees them with the parent as record `+0x14`), and destroyEntity of the
  parent removes them inside the same call. **[rt]** `join of the spawned Vukah 2542 ... kiln True`, `its child
  entities joined too (3): 2544 VFX_SubEntity_Toggle_Signal_Link_Enemy_Vukah_Slinger Other kiln True, 2545
  Enemy_Weakspot_Vukah_Melee_Head Creature kiln True, 2543 Hookshot_Pull_Entity_To_Player Other kiln True`,
  `its children left (3/3 ...)`.
- Three more callers of the destroy core `0x657090(storage, record*, mode)` bypass destroyEntity: `0x613c90`
  (from `0x69de50`), `0x63f710` (from `0x63de10`), `0x6c4790` (from `0x6c4c70`, from the world shutdown path
  `0x69e229`). Not hooked; assumed world teardown / bulk removal (not verified).
- Kiln reads, in the hooks: the entity record (map `storage+0x148`, hash `0x650c50`, record `+0x10` id, `+0x14` parent,
  `+0x28` TemplateInfo* → GUID), the position (GetEntityTransform) and the template kind from kiln.spawn
  (thread-safe). Only `storage == server world + world.storage` is reported.
- Idle copied world (no player): 0 creations/destructions in 250 steps after the Run state. Game-made queued paths
  seen in the lab through the inventory code: see the events-test lines in docs/kiln/services/gameplay.md.

## 10. Discards: Enshrouded's "toss" (kiln.gameplay DISCARD → ItemTossEvent)

- There is no world drop for players: the reflection enums are `InventoryActionType {One, Half, All, CustomAmount,
  Destroy}` and `ItemActionType {Inspect, Consume, Trash, UnlockPerk, Tint, TintRemove}` (exe strings); `DropItem` is
  only a `PathGridInteractionObjectType`. Getting rid of a stack = the transfer's Destroy or the item menu's Trash.
- `inventory_actions` (`0x1a5af0`, 1273043 `0x1a03f0`; reads PlayerInput, writes ServerConsumedPlayerInput) runs each
  versioned action whose version differs from the stored one **[dis] [cap]**:
  - InventoryTransferAction: PlayerInput `+0x08` version vs ServerConsumedPlayerInput `+0x20`
    (`mov ecx,[rbx+8]; cmp [rax+0x20],ecx; je` at `0x1a6264`), handler `0x19e860` (stores the version first);
    fields `+0x0C` sourceEntityId, `+0x10` targetEntityId, `+0x14` sourceSlotId {u32 inventory entity; u8 index at
    `+0x18`}, `+0x1C` targetSlotId, `+0x24` u8 InventoryActionType, `+0x25` flags. Destroy (4) destroys the source
    slot (`mov r8,[rsi+0x14]` → `0x1b27a0`) when it is set.
  - ItemAction: slotId `+0x1E4` {u32 entity; u8 index `+0x1E8`}, secondarySlotId `+0x1EC`, version `+0x1F4`, u8 type
    `+0x1F8`, consumed `+0x80` (`0x1a610a`); dispatch 0 Inspect `0x1a0950`, 2 Trash `0x1a14a0`, 3 UnlockPerk
    `0x1a0b80`, 4 Tint `0x1a1230`, 5 TintRemove inline; 1 Consume is handled elsewhere.
  Same offsets on 1273043 (sigdb captures).
- No program writes PlayerInput (it is the client's replicated input, applied outside the program schedule), so the new
  version is visible in Pre before inventory_actions runs; writing the version into ServerConsumedPlayerInput makes
  the game skip the action. Not run with a client yet: whether the input reaches the server world before Kiln's Pre in
  the same frame, and what the client shows when the server never acts on its action (client checklist).
- Stack contents for the event: the slot's inventory entity has an 8-slot `Inventory` {u32 item; u32 count; u32 item
  entity} (docs/re/items.md section 7).

## 11. Pre-mutation refusal sites (dev.28; server 26430253 / client 26430625)

S `f0d824be…`, C `5d9ef2f1…`. Dossier chapter 07; events VERIFY 22 confirmed/four corrected. Payload/undo/result
corrections are incorporated above and in [items.md](items.md). These are engine seams, not new managed decisions.

### Walk-over versus interaction acquisition [static] [lab] [refl]

`loot_pickup_in_range` S `0x1a9050` / C `0x407d50` has **no LootInteractionEvent input**. It checks the receiver
from DynamicIsPlayerInRange `+4` is 1..1023, calls range helper S `0x19cbe0` / C `0x3fb900`, then updates
PickupItemZone.lastAttempt even after refusal. Interaction `loot_pickup_item` S `0x1a9200` / C `0x407f00` calls
**different** helper S `0x19d050` / C `0x3fbd70`; existing LootEvent cancellation already covers that queued path.

Both reconstruct as `Result8*(out,ProgramContext*,const SourceSlice*,const Accessors*,const Singletons*,
const EventSenders*,u32 receiver,u8 feedback)`, returning out. First four arguments use Win64 registers;
receiver/feedback are entry RSP `+0x38/+0x40`. Packs differ: never swap range/interaction iterator slices.
Range other-accessors are InventorySetup, PlayerInput, Inventory, InventoryEmptyState, ItemState, OwnerRelationship,
SlotSelection; singletons BalancingRegistry, ItemRegistry, optional KnowledgeTriggerQueue; events InventoryFull,
PickupEvent. Calls require the originating declared program access, not a fabricated tick context.

Result is **8 B** `{u8 error,pad[3],u32 zero}`; writes only `+0/+4`. Zeroing 12 B corrupted the next game local and
broke tick delivery in the first probe. Native errors include 0x12 already destroying, 0x1f missing definition,
0x15 nothing added. Helper applies scaling, stages add, commits, then sets shouldDestroy—even a **partial add** can
consume the source. Editing only PickupItem.amount is not a safe partial-acquisition cancellation mechanism.

PickupItem 28 B: itemId `+0`, item GUID `+4`, level `+0x14`, rarity `+0x18`, amount u16 `+0x1a`.
DestroyOnLoot 104 B: active `+0x40`, shouldDestroy `+0x41`. PickupItemZone 8 B (lastAttempt Time).
DynamicIsPlayerInRange size 16 B is [lab] readback, receiver `+4` [static], not a reflected 8-byte contract.

**Server 27054986 [static] [refl].** `loot_pickup_in_range` `0x1ac3a0` declares tpl RuntimePickupItem, read
DynamicIsPlayerInRange + DynamicRuntimePickupItem, write DestroyOnLoot + PickupItemZone (its iterator is 0xe0 B, was
0xd8). PickupItem is 20 B there (item GUID `+0`, level u8 `+0x10`, rarity `+0x11`, amount u16 `+0x12`, no itemId);
the runtime item is PickupItemData 8 B (itemId `+0`, level u8 `+4`, rarity `+5`, amount u16 `+6`), held by the
template's RuntimePickupItem and the drop's DynamicRuntimePickupItem (`{ data }` both). The range helper `0x19ff40` (and
the interaction helper `0x1a0350`) take one argument more, the template slot, 4th:
`Result8*(out,ctx,source,tplSlot,other,singletons,senders,u32 receiver,u8 feedback)`, receiver/feedback at entry RSP
`+0x40/+0x48`. The helper reads `*(source+8)` (DynamicRuntimePickupItem) and, when its itemId is 0, `*tplSlot` (the
template's RuntimePickupItem) instead: `mov r15,[r8+8]; cmp dword [r15],0; jne; mov r15,[r9]`; item id `[r15]`, raw
amount `word [r15+6]`. Result codes as before (0x12, 0x1f, 0x15). kiln.decisions takes all of this per build from
sigdb captures (`events/pickup.*`) and the reflection (`pickup_core.h` `drop_layout`).

[lab] Refusal preserved receiver slots and source; allowed controls granted items. The final **tagged** range-only
run saw range calls 0→10 while interaction calls stayed 2→2, settling VERIFY's earlier attribution concern.
Fixture injected proximity and bypassed reserved-id guard for a synthetic player; no physical walk-in, client rollback
or multiplayer arbitration was tested.

### Player building [static only]

Current S/C pairs: PlaceBlueprint `0x225c10/0x48e6f0`, PlaceProp `0x2253d0/0x48deb0`, DismantleBlock
`0x226440/0x48ef20`, DismantleBlock2 `0x226fd0/0x48fab0`, PickUpProp `0x227f50/0x490a30`, BuildFinish
`0x22a5f0/0x4930d0`, TerraformImpact `0x18e0b0/0x3ece10`. Primitive return is bool in AL. Prop descriptor also has
fields beyond GUID/pose; it is not fully typed here. DismantleBlock2's key resolves through S `0x654da0` on that build. See the block lookup below. BuildFinish's UiBuildingEvent is 24 B, player/material `+8/+0xc`, secondary/undo/success
`+0x10/+0x11/+0x12`; failure always discards pending undo storage. Never force failure **after voxel mutation**.

**Keyed dismantling and placement worlds (static, Hotfix 9).** Before mutation the second dismantle
path calls `gameplay/LookupBuildingBlock` (server 27410843 at `0x658b10`, client 27410447 at `0x9bfd10`).
The call site identifies the operation's buildings pointer and layer byte and the payload's 64-bit key.
The lookup returns success in AL, echoes the key in the first eight output bytes and writes unsigned
XYZ endpoints at `+0x10` and `+0x1c`. Its last store is a byte at `+0x40`. The caller orders each
pair of coordinates and multiplies by half a metre (client `0x495ccd…0x495d65`). Kiln repeats the
read before the game can remove the block, checks the full box for protection and reports its midpoint.

On client 27410447, the building program stores its ProgramContext at the start of the operation
(`0x2db8ec`) and passes the operation to PlaceBlueprint (`0x2dbe5a`). The context starts with its job.
Kiln compares `world/job.storage` with the server world's storage published in Pre. This distinguishes
worlds without guessing from time or coordinates. The reported pair of placement calls still needs
an in-game trace to confirm that each originates in a different world.

Player programs consume action-sequence windows **within the simulation step**, not pending ECS events available
in the next Pre. Therefore the event-buffer cancellation mechanism in §1 does not by itself supply player-build
hold/replay. No genuine player build attempt was generated; capture/reconstruction of valid request context remains
unproved. Kiln BuildEditingEvent covers Kiln edits, not this player route. TerraformImpact's early failure shape is
`u8 0x18 @0,u32 0 @4,u8 0 @8`, before kernels; no managed terraforming replay was established.

### Player building history and exact tool refunds [static only, since 0.2.0-dev.30.5]

Independently traced on the read-only server 26430253 (`f0d824be…`) with bounded Ghidra decompiles and instruction
checks; history creation/discard signatures and the material-list offset also resolve on client 26430625
(`5d9ef2f1…`). No player action or game process was run for this qualification.

- History lookup S `0x230fb0` selects the actor's storage. HistoryBegin S/C `0x230260/0x498a40` appends to its five-entry
  ring (entry stride `0x200`, head/tail at storage `+0xa00/+0xa08`). Each entry holds a 32-handle operation ring
  (`+0x100/+0x108` counters), and an owned material list at `+0x110` (24-byte records, item/count `+0x10/+0x14`).
  Native discard S/C `0x230c00/0x4993e0` releases the newest entry, including terrain-snapshot allocations.
- Paid add S `0x17b8d0` builds its final material list through S `0x229500` (cost builder S/C
  `0x228e80/0x491960`, including affordability recomputation), pays that list through ApplyMaterials(take=1), then
  hands the **same list** and flag 1 to S/C `0x17b610/0x3da450`. That helper creates the player's pending entry,
  writes entry `+0x1f8 = 1`, and clones the supplied list into entry `+0x110`. Therefore a policy cost-builder change
  reaches both payment and history; replacing the history with mining drops is neither necessary nor correct.
- Removal's TerraformImpact path creates an entry with `+0x1f8 = 0`, builds its actual mining-yield list, gives it
  through ApplyMaterials(take=0), and only on success copies that same list into the entry. Undo consequently takes
  back the yields actually recorded, not an independently recomputed material/drop mapping.
- `player_building_undo` S `0xc6dd0` looks up that player's newest entry, calls ApplyMaterials on entry `+0x110`
  with **take = !entry[0x1f8]**, then replays the recorded operations through S `0x228920`, and calls BuildFinish.
  This is the ordinary building-undo action, so native ordering with vanilla actions and remapped input is retained.
  Kiln's separate managed `Build.Undo` journal is not involved, and no second key binding is installed.
- Rules' ordinary BuildCost/BuildRefund multipliers must not scale this exact list again during tool undo. The tools
  DLL tags the descriptor identity returned by HistoryBegin only under an active tool policy, invalidates old tags
  on **every** new entry (including vanilla reuse), and clears tags at server-world start/stop. Rules consults this
  private predicate before scaling; vanilla entries keep their ordinary rule behaviour. Capacity is reserved before
  native HistoryBegin: a full sidecar refuses without letting the allocator evict an older vanilla undo entry.
  Native begin failure releases the reservation without discarding anything; an untaggable nonzero result discards
  only its new pending entry. Missing mappings, a layout mismatch, an unavailable rules bridge or unobservable world
  teardown refuse this integration. Installation runs after all resident service DLLs load (on_ready); hot service
  unload/reload is unsupported. Global quiesced shutdown removes the rules predicate before clearing the tags.

Vanilla limitations remain vanilla. ApplyMaterials returns false when an inventory add reports a shortfall; undo then
skips terrain replay and BuildFinish rolls the inventory transaction back **and discards the pending history entry**.
Terrain replay kind 9 writes its stored snapshot through S `0xa47fa0 -> 0xa35b30`; that helper unconditionally returns
success and does not compare current cells with the recorded after-state. It can overwrite cells changed since the
original action, and its voxel-writer failure is not propagated. BuildFinish cannot compensate partially written
voxels. The policy hooks add no separate replay, refund, compensation or retry path; native Windows fakes verify
identity/refusal logic, not actual in-game streaming faults, inventory overflow, or multiplayer replay.

### Threads and dirty marks [static], bounded thread result [lab]

See [world.md](world.md), Scheduler and threads. A spawned player id>1023 did not select live-player scheduling.
Forced-mask repeat: world thread 432, custom equip refusal thread 340; death/pickup stayed on 432 in that fixture.
CHUNKED pickup/build programs stay on world thread with pin-main=1, but are still **inside program access**, not
Pre/Post. Do not dispatch managed buses or call tick-only APIs from arbitrary detours.

Record mark S `0x66f170` / C `0x9d3280`:
`void(Storage*,Tracker*,EntityRecord*,u16 component,u8 flag)`.
Iterator mark S `0x66f040` / C `0x9d3150`:
`void(Tracker*,u32* networkEpoch,u32* saveEpoch,EntityTrackingRecord*,u16 component,u8 flag)`.
They mark access **before mutation**, carry no old/new bytes and coalesce epochs. Save/replication queues omit
ineligible/server-only components and can be empty without peers; WriteOther alone misses iterator writes.
They are not a universal every-store change feed. Safe net-change sampling uses borrowed GetComponent values after
existing WaitWorldJobs S `0x6ca080` / C `0xa2d7d0` (`void(World*)`), already before core Post callbacks.

### The offer id an accept carries **[static]** (server 27410843)

`InteractionOfferRuntime.offerId` (+0x28) is the number of the offer a player accepts. `interaction_offer` (S `0xa8c90`) never
writes it. The attempt program (S `0xa6840`) takes `AcceptOfferedInteractionEvent` only when the runtime is offered (+0x2d)
and `offerId` (+0x10 of the event) equals +0x28; on success it stores it in `lastAcceptData.offerId` (+0x24, S `0xa6f59`),
counts +0x28 up (S `0xa6fb3`, never back to 0) and sends `InteractionAcceptedEvent` with the accepted number (+0x10, S
`0xa70bf`); else `DeclinedInteraction`. So a runtime that is removed and added again with 0 takes a press that was meant for
the one before it. `Offers.Replace` starts the new one above the old one's number: the game declines the old press, and Kiln
ignores an accept of a lower number.
