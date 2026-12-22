# Player storage: engine and persistence contracts

Since 0.2.0-dev.30.7 (mod API 0.2.16). This is static reverse-engineering evidence, not a game-test report. No game, dedicated server or lab was started for this work.

## Hosted profile in dev.33

The shared player-storage definition is composed into the client. The exact-image test also covers Steam
27235125 (server) and 27234833 (client). The character reader and writer still agree on the layout below.
The two builds place Fuel, Level, PerkContainer, PerkContainerNew and WeaponGemSlot bindings at
`0x2a`, `0x32`, `0x3c`, `0x3e` and `0x5e` respectively. Use the captures for the current image.
The captures-done hook is at server RVA `0x7215e0` and client RVA `0xe244a0`. A successful native bind
publishes the save capability even if the mod host started before the storage service was ready.
Staging failures still prevent equipment moves. The executable checks cannot establish successful storage
restoration or a visible equipment slot in a running world.

## Original targets and evidence

Both executables are svn 1287369, image base `0x140000000`. Every address below is an RVA.

| Target | Steam build | SHA-256 |
|---|---|---|
| Dedicated server | 26430253 | `f0d824be7fcd48ebfe2458ff5c28da26060c2074e3ec1fcac587e5a1d508aeb2` |
| Client, including hosted authority | 26430625 | `5d9ef2f140b8ed49e30dbee655841b89d08baec20f799a1817e171a18a850c77` |

Evidence corpus: `/mnt/Dongus/kiln-wave/dev30/out/player-storage/`. `decomp/` contains Ghidra decompiles over read-only executable copies, without whole-image auto-analysis. Supplemental byte scans, full instruction listings, decoded template metadata and test logs are under `/mnt/Dongus/kiln-wave/dev30/out/ps-re/`. A decompiler's guessed return type or omitted forwarded arguments is not a callable prototype; the contracts below also follow callers and instructions. The separate REA import attempt timed out during whole-image analysis and contributed no successful decompile evidence.

## Qualified save and record rows

`sigdb/symbols/server.d/player-storage.json` and its composed client part provide these rows. The build-record generator preserves pre-existing verification levels; these additions enter at **static**, never lab or seen.

| Symbol | Server | Client |
|---|---:|---:|
| `characters/Capture` | `0x72b440` | `0xe19e60` |
| `characters/Read` | `0x723a30` | `0xe0f4f0` |
| `characters/JoinApply` | `0x7a93a0` | `0xe4d850` |
| `characters/Write` | `0x743d00` | `0xe37300` |
| `items/RecordFromStack` | `0x72a9b0` | `0xe193d0` |
| `items/RecordWrite` | `0x741dc0` | `0xe353c0` |
| `items/RecordRead` | `0x71bd50` | `0xe071b0` |
| `items/PideFromRecord` | `0x7abd60` | `0xe50160` |
| `items/CreateEntity` | `0x620ce0` | `0x984e50` |
| `items/TombstoneCheck` | `0x9471c0` | `0xe9ff80` |
| `saves/EcsSnapshot` | `0x62df70` | `0x9920e0` |
| `saves/CapturesDone` | `0x71afd0` | `0xe06430` |
| `saves/PublishCharacters` | `0x73b750` | `0xe2d920` |

All entry patterns match uniquely on **each** image, not merely by assuming that same-svn code was unchanged. `items.storage` requires every declared storage entry, field probe and constant. A missing probe, insufficient votes or disagreeing captures disables the feature.

`native/services/items/tests/storage_sigdb_test.py` checks all of this on read-only copies of the two qualified exes, which are never part of the repository. Like the other exe-dependent sigdb tests (`rules_sigdb_test.py`, `chat_sigdb_test.py`), it reads the copies as files and never runs them:

```
python3 -I native/services/items/tests/storage_sigdb_test.py --server <enshrouded_server.exe> --client <enshrouded.exe>
```

`KILN_SERVER_EXE` / `KILN_CLIENT_EXE` stand in for a missing argument, and `native/services/items/tests/run.sh` runs the test that way after its Wine tests. A side without a copy, or with an environment copy of another build, is skipped with a message and exit code 0; a copy named on the command line must be the qualified build.

### Character layout

Each of these constants is captured independently from the character reader and writer, with at least two agreeing votes.

| Constant | Both builds | Meaning |
|---|---:|---|
| `characters/struct.main_pages` | `0x1e38` | main page range |
| `characters/struct.extra_pages` | `0x1e44` | backpack page range |
| `characters/struct.list` | `0x1e50` | item-record vector |
| `characters/struct.equip0` | `0x1a68` | first owned equipment optional |
| `characters/struct.equip1` | `0x1aa4` | second owned equipment optional |
| `characters/struct.equip_last` | `0x1dec` | sixteenth owned equipment optional |
| `characters/struct.refs` | `0x1e28` | four reference optionals |
| `items/record.stride` | `0x38` | unwrapped item record |

The equipment reader/writer are **unrolled**. There is no equipment-stride immediate to capture honestly. Derive `stride = equip1 - equip0`, require it to be positive, and require `equip_last == equip0 + 15*stride`; otherwise disable storage with a capability reason naming the inconsistent row. The derived stride is `0x3c` on both targets. Do not ship a fixed `equip_stride` row.

The vector contains a data pointer at +0, length at +8 and capacity at +0x10. A page range contains u8 pages at +0, u32 first-record index at +4 and u32 record count at +8.

**An empty range's first index is not the main count (saves-io, the patch after 0.2.0-dev.32.11).** The game's Read sets the backpack range's first index to the main count. Capture does not: it resets the character from the default one (client 27063612 Capture `0xe37c30` calls `0x141295dd0`, which copies the default's ranges into +0x1e38 and +0x1e44) and fills the backpack range (`0x140e38d90`) only inside its backpack-link loop. A character without a backpack is captured with the backpack range `{pages 0, first 0, count 0}`, so a check that required `first == main count` refused every such capture (kiln.log: "refused freeze for slot mask", at the saves of every such character). The rule now (`storage_logic.h` `page_ranges_ok`): the counts add up to the vector's length, and the first index is checked only for a range that has records (main at 0, backpack at the main count); an empty range's first index is ignored, and the witness encodes only pages and counts (above), so a captured and a read character of the same contents have the same witness. References are four 4-byte optionals `{u16 value, u8 present, padding}`. Each owned equipment optional has a Record56 payload and presence byte at payload +0x38.

Record56 is `{count:u16 +0, level:u8 +2/present +3, slot:u8 +4, upgrades:max:u8 +5/applied:u8 +6/present +7, item:u32 +8, durability:u32 current +0xc/max +0x10/present +0x14, liquid:u32 current +0x18/max +0x1c/present +0x20, appearance:u32 +0x24/present +0x28, socket:u32 item +0x2c/u8 level +0x30/present +0x34}`. Padding is not persistent data.

Evidence: `decomp/s-char-reader-writer-723a30-743d00.c:252-340`; complete record writer/reader in `decomp/s-record-context.c:1690-1944`. The reader accepts at most 16 pages per range and 248 records across both ranges. The 16 equipment slots are owned records; ranged weapon, arrow, spell and fishing bait are references into saved Generic pages, not additional records.

### Character record revisions

The `player_character` block's revision is the u32 at S2BH header +10; `characters/Read` gets it at ReadContext +8 and branches on it: below 3 the equipment mask has the four legacy reference bits 20..23, below 5 the appearance head is 37 bytes instead of 38. After the inventory records comes the tail: u16 + u16 actionbar page indices, u8 selection, u8 flag (read `& 1`), four u32 material ids, 22 bytes.

**Revision 6** (Enshrouded Patch #2; kiln#173) inserts one i64 after the selection byte, so the tail is 30 bytes. Read takes 8 raw bytes into Character +0x54c0 only when the revision is at least 6; Write writes them unconditionally (the game now saves revision 6, as kiln#173's files show). Capture fills +0x54c0 with `BuffContainer.hungerStartTime` (reflection: `keen::Time` at component +0x1c8, the same on 26430253) minus the value Capture gets as its sixth argument, with `keen::Time`'s saturating subtraction (`INT64_MAX`/`INT64_MIN` stay infinite): the hunger timer saved relative to the save's clock. It is not armour visibility. Static reads of the revision-6 builds:

| Build | `characters/Read` | the revision-6 branch | `characters/Write` | Capture's store |
|---|---:|---:|---:|---:|
| server 27054986 | `0x729e70` | `0x72a74b` | `0x74a3b0` (u64 at `0x74b1b0`) | `0x7323bb` |
| client 27054636 | `0xe2cd60` | `0xe2d63b` | | |
| client 27063612 | `0xe2cc50` | `0xe2d52b` | | |

Server Read and Write against 26430253 differ only by this field and register allocation, and every function they call (record read, buff read, the byte/u32 readers) is instruction-identical, so nothing else in the record moved. The launcher's exact codec (`launcher/src/editor/shared/character-exact.mjs`, `CHARACTER_VERSION_MAX`) reads and writes revisions 0..6 and refuses a newer one; the editor's heuristic `character.mjs` keeps everything after the inventory as opaque bytes and needed no change.

## R3: the capture reads live ECS

The save machine retains its original context (`decomp/s-save-context.c:197`), calls the snapshot with the live storage and stores its result separately at :324, then passes the **original** storage to the per-player step at :677. That step constructs an entity reference containing its `param_2`, the live storage, and calls Capture (:100-113). It does not read the returned snapshot object. The independently decompiled hosted path is identical (`decomp/c-save-context.c:197,324,677`, capture at :99).

Freeze storage in the successful `characters/Capture` post-hook, on the authority thread with jobs quiescent, and compute the witness from that same captured character. The save path iterates reserved player entity IDs 1..16; capture entity id minus one is the zero-based save slot. Do not derive the freeze instant from the world snapshot's object lifetime.

### Durability ordering

On both targets the order for one save is:

1. ECS snapshot (`saves/EcsSnapshot`).
2. All per-player captures, inside `saves/CapturesDone`.
3. Worker launch: server `0x6fedf0` signals its Save2 worker.
4. World write and completion.
5. `saves/PublishCharacters` transfers the completed character blob to the replication object; a remote client's eventual character-file write follows its receipt.

Evidence: `decomp/s-save-context.c:324,677,1152-1153,221`; `decomp/s-save-order.c:119-144,336-350`. The publisher requires worker state +0xd8 to indicate completion and the saved result +0xe4 to indicate success before publishing. Client machine and publisher are independently decompiled in `decomp/c-save-context.c`.

A **post-hook of CapturesDone** is after every capture but before the worker launch and either persistence publication path. Use it for a synchronous durability barrier over all frozen storage/witness pairs. A failed durable write must not be treated as successful staging. There is no pre-existing managed callback at this post-capture point: the existing synchronous EvSnapshot is pumped in `native/services/saves/saves.cpp:783-805`, in final Post **before** the game's snapshot and captures. `managed/services/Kiln.Saves/Runtime.cs:422-429` stages the store there, before this save's witness exists.

A leave requests the same save pipeline. The publisher carries the final-request flag from replication object +0x140 bit 1 to outgoing +0x14 (`decomp/s-save-order.c:400-412`). It is not a separate earlier character capture. This establishes publication ordering, not a real crash/power-loss experiment or the client's filesystem flush semantics.

## R1: world-save inclusion is not determined by OwnerRelationship alone

The game's page builder uses template `cddf716d-de7c-4a73-8f5a-3deff2de6782`, whose raw GUID bytes are `6d71dfcd7cde734a8f5a3deff2de6782`. It is **not a zero/blank GUID**. Kiln's resource decoder identifies it as `DefaultInventory`, `family: None`, `components: []` (`out/ps-re/page-template.json:2-10`). Reflection identifies `TemplateFamily.None` as 0.

The saved-entity type is read from the entity's template descriptor +0x20 by server `0x65bb80` (`decomp/s-storage-save-class.c:4-13`). The saved-entity dispatcher `0x72a1c0` has cases 1..13, not family 0 (`decomp/s-tombstone-link.c:94-139`). Normal persistent container/tombstone roots serialize only their explicitly linked Generic pages through `0x72a830`/`0x72a520` (`decomp/s-storage-save-class.c:354-428`; `decomp/s-page-world-filter.c:46-147`). The character capture separately walks the player's Generic/Virtual links.

**Static conclusion:** a holder and pages created with this same family-None template are not standalone persistent world roots. Adding InventorySetup and OwnerRelationship does not change the authored TemplateFamily. Unlinked storage is not reached by a persistent container's page walk either. This is the relevant filter for the player's own extra pages and it covers storage **only if the same DefaultInventory template is used**. A Container or Tombstone template is not equivalent.

This is not a world-save/restart observation; the full snapshot/persistence lifecycle still needs the isolated restart experiment. Do not implement an orphan sweep that deletes arbitrary disconnected inventory owners: ownership does not identify a Kiln holder. Keep an exact tracked set of created holder, page and PIDE IDs for cleanup; any restart cleanup would require an explicit, unambiguous persistent tag.

## R4: direct selected-slot debit has no link-membership requirement

The spawn/consume path passes the selected `InventorySlotId` to `takeItems` (`decomp/s-ammo-consumption.c:2509-2515`, server `0x43dab`). The usage-cost path passes its selected item slot as the preferred slot to `InventoryRemoveItems` (:289-306, server `0x41250`). Preferred-slot removal first reads that exact inventory through `0x1b5fa0`, then debits it through `0x1b1070`; only an unsatisfied remainder falls back to traversing the player's links (:2698-2709,2771-2780).

The direct inventory lookup is by entity/type, without checking that the entity is one of the player's InventorySetup links (`decomp/s-storage-save-class.c:435-500`). The touch path `0x1b6b80` follows OwnerRelationship to mark parent empty-state information, rather than rejecting an external page (:504-590).

**Static conclusion:** consumption can debit an external page when the action's selected slot actually names that page. This does not prove that every client/authority selection-validation path keeps an external SlotSelection reference, that the page is replicated, or that the HUD fires successfully. Keep the bag-cell activation fallback until a real selection/fire test establishes the whole path.

## R5: rebuilding records and structural mutation safety

`PideFromRecord` reads only context +0 (the World, which it hands to `items/CreateEntity`: client `0xe507e4`, server `0x7ac3e4`, `mov rcx, [r15]` with r15 = the context), +0x40 (ItemRegistry) and +0x48 (attribute registry). It does not read a join message, connection or character slot (`decomp/s-record-context.c:6-400`, context reads :177-186,268,316-327,360,396). Its other arguments are the record, inventory owner and ItemInfo. ItemInfo supplies the PIDE template GUID at +0x54c/+0x554. It handles all six optional record fields, including a separately created gem entity.

Thus the call is reusable **outside join**, but it directly calls CreateEntity. It must run with structural mutation safe: at authority Post with no world jobs, not merely inside a program that declares writes to Inventory. `native/core/abi/services/kiln_world.h:25` and the existing spawn service's structural gate explicitly distinguish these cases. For a worker-only restoration, use the queued creation path and preserve every record field; simply giving an item ID/count is not equivalent. PIDE stacks have count 1; stackables preserve their count. Set the final contained slot/owner when inserting; creation alone is not a completed inventory attachment.

### Creation, cleanup and converter call contracts

Additional qualified rows close the structural and death-program dependencies:

| Symbol | Server | Client |
|---|---:|---:|
| `items/PageBuilder` | `0x7b1ea0` | `0xe560f0` |
| `items/PageTemplateGuid` (data, RIP-captured from PageBuilder) | `0x131f280` | `0x1dae268` |
| `items/CommandCreateEntity` | `0x5fb3d0` | `0x95f880` |
| `items/StorageDestroyEntity` | `0x63e8a0` | `0x9a2a10` |
| `items/CmdDestroyEntity` | `0x5fbe20` | `0x9602d0` |
| `items/PlayerItemsLoot` | `0x1aa7a0` | `0x4094a0` |
| `items/SourceEntityId` | `0x65eec0` | `0x9c3030` |
| `items/ClientInventoryTransfer` | `0x19e860` | `0x3fd580` |

CreateEntity is `u32(World*, const CreateDesc48*)`, not a command-buffer call. **It takes the World, not the entity storage** (#135): the entry is a wrapper, `mov r8, rdx; add rcx, 0xe179c0; mov edx, [.rdata 0]; xor r9d, r9d; jmp spawn/CreateEntity` with 0xe179c0 = world.storage (client `0x984e50` to `0x987e50`, server `0x620ce0` to `0x623ce0`), and the page builder passes it the same context +0 it passes `WriteComponentTick` as its World (client `0xe562dc`, `0xe56153`). Handed Kiln's `Access::storage` (world + world.storage), the game reads its registry at world + 2 * world.storage, past the end of the 0x15fd3c0-byte World (allocation size at server `0x61f000`, client `0x983170`): an access violation at the first storage read (client `0x987e78`, `mov rsi, [rcx]`) before anything is created. The 48-byte descriptor has field0 u32 (set to 0 as the page builder does), template GUID at +4, component-descriptor pointer at +0x18, u64 count at +0x20, reserved u16 at +0x28, u16 at +0x2a and u8 flags at +0x2c. Component descriptors are 24 bytes `{u32 typeHash, padding, const void* bytes, u64 size}`. The page builder uses flags 4 and Inventory/OwnerRelationship overrides (`decomp/s-page-builder-7b1ea0.c:194-224`).

The worker-safe queue entry is `u32* CommandCreateEntity(CommandBuffer*, u32* out, u32 source, u32 requestedId, const CreateDesc48*)`. It reserves an ID and copies all override bytes into its command; execution is deferred (`decomp/s-storage-client-guards.c:441-526`). Use the job command buffer here, a nonzero DefaultInventory GUID and requested ID 0. Do not read the new entity until commands have applied. This is distinct from the 8-argument convenience wrapper at server 0x5fb340.

Direct destruction is `u8(EntityStorage*, u32 id, u8 mode, u8 skipCulled)` and does take the storage (`lea rdi, [rcx + 0x148]`, storage.entities), with mode 1 and skipCulled 0 on the existing spawn path; it is safe only at a quiescent structural boundary (`native/services/spawn/game.cpp:62,123-127`; `decomp/s-storage-call-contracts.c:1398-1455`). Queued destruction is `u8(CommandBuffer*, u32 source, u32 target)` (`decomp/s-tombstone-link.c:34-49`). Cleanup must use the exact tracked entity set, not an ownership heuristic.

Capture has seven Win64 arguments, with the hidden result explicit: `Result8*(out, Character*, opaqueSaveState, attributeRegistry, componentBindings, opaqueWorldContext, EntityRef*)`. **The fourth argument is the attribute registry**, proven by its direct attribute lookup calls and its forwarding through the page walker to RecordFromStack. The sixth is not a substitute. EntityRef is `{u32 id, u8 kind, u8 padding, u16 family, World*, void* row}`: CapturesDone fills +8 with the World it also looks player rows up in (client `0xe06632`, with `0x9b2780`: `lea rbx, [rcx + 0xe17b08]` = world.storage + storage.entities), and RecordFromStack resolves a PIDE stack's row through it (server `0x72aa0b`, `mov rcx, [r12 + 8]; call 0x64e610`). RecordFromStack has seven arguments too: `Result8*(out, Record56*, ItemStack12*, u8 slot, attributeRegistry, componentBindings, EntityRef*)`; it has no ItemRegistry argument.

Converter bindings are a compact u16 type-index array, not a map or an owned object. The capture passes Save2 +0x54. Reconstruct a local buffer of at least 0x5a bytes from the current world's component map when freezing outside a capture, rather than retaining the hook pointer. The seven `items/record.binding.*` constants are holes from the converter's actual accesses:

| Suffix | Offset on both targets | Component |
|---|---:|---|
| `dye` | `0x0e` | ColorPaletteItem |
| `durability` | `0x16` | Durability |
| `fuel` | `0x28` | Fuel |
| `level` | `0x30` | Level, also on a socket's PIDE |
| `perks_legacy` | `0x3a` | PerkContainer |
| `perks` | `0x3c` | PerkContainerNew |
| `gem` | `0x58` | WeaponGemSlot |

Evidence: `decomp/s-record-context.c:1951-1952,2015,2074,2133,2205-2214,2245-2263`. Validate the type indices for the current world; unused binding entries are zero.

Read is `Result8*(out, Character*, Reader**, ReadContext*)`; the version is u32 at ReadContext +8, not a scalar fourth argument. RecordRead is `void(Record56*, Reader**)`, and RecordWrite is `void(Writer**, Record56*)`. A memory reader has data +0, length +8, base offset +0x10, cursor +0x18, error byte +0x20, refill callback +0x28 and extra field +0x30 (`decomp/s-storage-call-contracts.c:1088-1099`). Its EOF callback flags error 0xb and supplies a zero buffer (`decomp/s-command-create.c:17-27`). Prevalidate exact record length, flags, counts and slots before invoking the game reader; decoding untrusted/truncated bytes is not a bounds check.

JoinApply is `Result8*(out, PtrSize* uploadedBlob, ServerInstance*, u32 zeroBasedSlot, const WorldTransform56* spawnTransform)`. On success the reserved player entity is **slot +1**, not slot: the dispatcher passes connection ID &0x3f and the spawn wrapper requests entity slot +1 (`decomp/s-storage-call-contracts.c:624,874-903`). Scope Read hooks to an active JoinApply; unrelated character reads are not join offers.

### A character that was never saved joins without JoinApply

The join caller (server 27235125 `0x7c95f0`, client 27410447 `0xe83760`) asks the Save2 slot whether the upload carried a
saved entity: record +0x144 (the upload's result) is 0 and +0x14c is 1 (server `0x709990`, client `0xe05a50`). A character
with no save uploads `isNewCharacter` = 1 with only the creator's choices (`characters.md` section 4; client builder
`0xe161a0`, byte 2 from the character slot's +0x150 bit 0), so the caller spawns the default player instead and calls no
JoinApply: **characters/Read never runs for it**. Both branches then release the upload (server `0x6fce00`, client
`0xdf44b0`: +0x144 = 0x3a), and the world save's capture loop takes every slot with a handle and that value (client
`0xe24570`, its only call of characters/Capture). So the first native view of a new character is the first world save's
Capture, and kiln.items joins its storage there (`join_unsaved`).

With carried pairs on, that join also publishes the character's carried JOIN map, complete and without pairs (it
brought no items), and the joining Capture goes on as a capture of its own, flagged unrestored (storage stages nothing
from it), so that its CAPTURE map names what the character picked up before this first save.

A missing Read alone does not prove a new character: JoinApply may have failed, Kiln may have missed the hook, or it may
have started after the login. kiln.items joins from a capture only when it watched the login from its start (the player
record's handle first seen while `JOINING`; every login has its own) and JoinApply never ran for that handle. Any other
character without a join stays `Waiting`, and its stored copy stays as it is. JoinApply failing, or a failed upload
(server `0x705aa0`), sets record state 6, a kick, so such a login does not normally reach play.

## Tombstone to player association

`player_items_loot` runs on the **already created tombstone**. Its 16-byte job row names the current tombstone at +0 and the source player at +4. `CurrentEntityId` reads +0; the source getter server `0x65eec0` reads +4 (`decomp/s-tombstone-link.c:4-13`; `decomp/s-owner-and-ammo.c:4-13`). The program reads Actor, SlotSelection and InventorySetup for that source ID, not for the tombstone (`decomp/s-player_items_loot-1aa7a0.c:100-131`). State 1 calls the transfer helper with `(tx, sourcePlayer, currentTombstone, mode)` (:243-252), commits (:254), then changes state to 2 or 3 (:269-291).

Reflection: CreateItemLoot is one byte, states Start=0, WaitForInventorySetup=1, WaitForPlayerRevive=2, LootCreated=3. The authored tombstone template is `3a0df3ef-817c-46c0-975f-bd6b86be1f5f`, family Tombstone, with CreateItemLoot, InventorySetup, InventorySetupInit and ForceSave (`out/ps-re/grave-template.json`). Do not assume a persistent OwnerRelationship component on the grave; the program's source row is the concrete association.

At Start the game checks whether eligible vanilla contents exist. If not, it queues removal rather than creating a storage-only grave. At WaitForInventorySetup it waits for the destination inventory before transferring. Storage death moves belong **after** that successful transfer/commit and state transition, once, not before the eligibility check. If no usable tombstone exists, keep storage; do not create or retain an extra grave just for storage.

## Internal protection from client inventory actions

The existing public transfer Deny implementation installs hooks only on **QuickStack and MoveAll** (`native/services/items/xfer.cpp:445-448`). That is not protection against ordinary slot moves, Destroy, equipment selection, sorting or ItemAction. Keep the public API's existing meaning separate from storage's internal protection.

The common authority-side guard point is a **post raw hook of `gameplay/DeliverEvents`**, server `0x6c2300` / client `0xa25a50`, preserving the existing four-register passthrough and raw return (`native/services/players/playerstate.cpp:1217-1225`). Both independently decompiled SimStep implementations call InputApply, then DeliverEvents, then set up/schedule programs: `decomp/s-action-order.c:75-82,150` and `decomp/c-action-order.c:75-82,150`. Thus its post-hook is before every inventory/equipment program on dedicated and hosted authority. Require the existing `players.client_action_hold` feature, which includes both ordering probes.

An internal guard can scan typed PlayerInput and ServerConsumedPlayerInput and consume a pending action's version when it references a tracked holder/page/PIDE. It must not consume the public held-action listing, which is shared and offered once. Held actions are neutralized before programs; if subsequently released, they pass the common barrier again. Reflection, not copied offsets, defines the action and consumed-version layouts.
Only struct members of `ClientPlayerInputData` are actions. Both builds also have non-struct members there: `movementStickInputMode` is the enum `DirectionalInputMode` (its descriptor count is its 2 values, not fields), `mask` and `digitalInput` are bitmask typedefs, `isRespawnChargedFully` is a bool. In 0.2.0-dev.30.7 the walk asked the enum for field 0 and turned storage off on both sides (kiln#135); `tests/fixtures/player-storage/client-input-types.json` keeps both builds' reflection of these types for the host test.

The inventory-addressed references in `ClientPlayerInputData` are:

| Action type in `keen::ecs` | Fields to inspect |
|---|---|
| InventoryTransferAction | sourceEntityId, targetEntityId, sourceSlotId, targetSlotId |
| SortInventoryAction | targetInventoryId |
| AreaDepositPermissionAction | targetInventoryId |
| UpgradeStorageAction | existingStorageEntityId |
| ChangeEquipmentAction | inventorySlotId |
| SwapEquipmentSetAction | targetInventoryId |
| ItemAction | inventorySlotId, secondarySlotId |
| ChangeWeaponGemAction | weaponPide, weaponGem, forgeEntityId |
| PlayerCraftingAction | craftingStationId, waterSourceId |

References the walk does not see (it reads each action's own fields only; client reflection, svn 1287369): `parryAction.targetEntityIds` (`StaticArray<EntityId,4>`, combat targets), `cursorInput.selectObjectAction.selectedObjectId` (a `GameObjectId` inside `ClientCursorInput`, which has its own `consumedCursorSelectObjectAction`), and the whole `fromAdminClient` group (`adminDestroyItemAction.inventorySlotId` and `adminPerkAction.inventorySlotId` address an inventory cell).

Inspect the low u32 entity in each InventorySlotId too: the separate source/target entity fields may be zero while a slot directly names a storage page. For a literal all-entity-reference guard, the same reflection also identifies LoreVoiceoverAction.playerEntityId, TeleportAction.target, SelectDialogOptionAction.targetNpc, StopDialogOptionAction.targetNpc, FlameAltarAction.baseEntityId, ChangeLogicEntityConfigAction.logicEntityId and RedeemItemAction.targetEntityId. Only reject references to the exact tracked storage set; ordinary game targets remain unaffected.

### InventoryTransfer entry, for reference

Existing `gameplay/InventoryTransfer` is server `0x19e860` / client `0x3fd580`; `items/ClientInventoryTransfer` independently qualifies the same function for storage. Its prototype is `void(ProgramContext*, InventoryActionsIterator*)`. The iterator's pointer to PlayerInput is at +0x10. PlayerInput.fromClient.inventoryTransferAction begins at +8, so the actual instruction-captured offsets are:

| Constant | Both targets | Value |
|---|---:|---|
| `items/guard.iter.player_input` | `0x10` | PlayerInput pointer in iterator |
| `items/guard.pi.source_entity` | `0x0c` | u32 source owner |
| `items/guard.pi.target_entity` | `0x10` | u32 target owner |
| `items/guard.pi.source_slot` | `0x14` | u64 source slot |
| `items/guard.pi.target_slot` | `0x1c` | u64 target slot |
| `items/guard.pi.type` | `0x24` | u8 InventoryActionType |
| `items/guard.pi.flags` | `0x25` | u8 transfer flags |
| `items/guard.pi.amount` | `0x26` | u16 custom amount |

The complete entry covers One/Half/All/CustomAmount/Destroy and the RefillStacks/MoveAll/ToActionbar/ToBackpack branches (`decomp/s-storage-client-guards.c:64-85,146-179,233-390`). It is not just the slot-transfer branch. Returning before the original prevents mutation but does not consume the action version: the original marks its consumed-input write and stores version at +0x20 near entry (:70-85). A common-barrier guard avoids this entry-specific write protocol and also covers the other action types above.

## Witness encoding

This is the shared byte contract for the native implementation and the launcher. Hash with **XXH3-64, default seed 0**, and format the numeric unsigned result as `xxh3:` followed by **16 lowercase hexadecimal digits**. This is numeric hash text, not a little-endian digest-byte string.

Encode, in order:

1. Four ASCII bytes `KPS1` (`4b505331`).
2. u32 little-endian equipment mask, restricted to bits 0..19. Bits 0..15 are the owned records; bits 16..19 are ranged weapon, arrow, spell and fishing bait references. Exclude pre-version-3 legacy bits 20..23.
3. For each of the 16 owned equipment slots in bit order: u8 presence 0/1, followed by a canonical record only when present.
4. For the four references, in ranged/arrow/spell/bait order: u8 presence 0/1, followed by u16 little-endian saved-list index only when present.
5. u8 main pages, u8 main count, u8 backpack pages, u8 backpack count.
6. Canonical records in captured list order: main first, backpack second. Do not sort.

A canonical record is u8 slot, u32 little-endian item ID, u16 little-endian count, then these six options in the game's flag order. **Each option has its own u8 presence 0/1**, followed by its values only when present; there is no packed flags byte in the witness record.

| Option | Present values |
|---|---|
| level | u8 |
| durability | u32 little-endian current, u32 little-endian maximum |
| liquid/fuel | u32 little-endian current, u32 little-endian maximum |
| appearance | u32 little-endian |
| upgrades | u8 maximum, u8 applied |
| socket | u32 little-endian item, u8 level |

Presence is optional **has-value**, not nonzero. A present zero level or zero durability is different from absence. Ignore stale bytes in absent optionals. Exclude all padding, pointers, actionbar/material selection, buffs, character appearance, skills, character level/XP, save version, metadata, revisions and storage contents.

Shared synthetic vectors: `tests/fixtures/player-storage/witness-vectors.json`. The fixture's appearance hex is four **raw little-endian bytes**; socket hex is four raw little-endian item bytes followed by one level byte. They are not integer text requiring a second endian conversion. The vectors cover each option, present zero, a durability-only change, record order, empty inventory and the 16+16-page/248-record limit. Real character files are never committed as fixtures.

## Carried pairs

Since 1.0.0 (`items.storage.carried`, `KilnItemsStorageApi.carried_map`). Kiln.Saves' `Persist.Carried` needs to know
which saved record of a character came from which live item entity at a capture, and which item entity the game built
from which saved record at a join. Kiln learns both only from the game's own converters, observed while the character is
in scope, and records a pair by the record's **place**: an owned-equipment ordinal, or a position in the main or backpack
range. A name, an item id or a matching record alone never makes a pair. Static evidence on every archived build with
the converters and the qualified layout (`native/services/items/tests/carried_sigdb_test.py`, 5 clients and 5 servers);
the addresses below are the current pair.

| Site | Server 27410843 | Client 27410447 |
|---|---:|---:|
| `characters/Capture` | `0x731cd0` | `0xe38680` |
| worn helper, called 16 times (first, last) | `0x730bb0` (`0x73268d`, `0x73296f`) | `0xe37130` (`0xe3903d`, `0xe3931f`) |
| its `items/RecordFromStack` call | `0x730c7f` | `0xe371ff` |
| page walker, main then backpack | `0x732e30` (`0x7329f0`, `0x732a80`) | `0xe397e0` (`0xe393a0`, `0xe39430`) |
| its `items/RecordFromStack` call | `0x7330fb` | `0xe39aab` |
| `characters/JoinApply` | `0x7b36c0` | `0xe6e230` |
| its `items/PageBuilder` calls: worn list, main, backpack | `0x7b464a`, `0x7b4984`, `0x7b4a38` | `0xe6f1ba`, `0xe6f4f4`, `0xe6f5a8` |
| `items/PageBuilder`'s `items/PideFromRecord` call | `0x7bc440` | `0xe76d50` |

**Capture.** The k-th worn call passes `r9 = character + equip0 + k * 0x3c` (`lea rbx, [rsi + 0x1a68]`, then `rbx`,
`rbx + 0x3c`, ... `rbx + 0x384`). The helper keeps it (`mov rbx, r9`), sets the optional's present byte
(`mov byte ptr [rbx + 0x38], 1`) and passes the same pointer as RecordFromStack's record (`mov rdx, rbx`). The slot byte
it passes in `r9b` is a running counter, not the ordinal. The page walker is called with `rdx = character`,
`r8 = character + main_pages` / `+ extra_pages` and `r9 = character + list`. For each stack it first grows the list by one
(`inc qword ptr [rdi + 8]`), then passes the new last element (`imul rdx, len, 0x38; add rdx, [rdi]`) as the record; when
growing fails it passes no record (`xor edx, edx`). So a record's address alone names its place: inside the 16 optionals
(at an exact stride) or an element of the list as it is at that call. The stack's third u32 is the item entity (0 for a
stack without one). Kiln checks the stack's item type against the converted record. For both directions it captures
each nonzero entity's instance stamp and the tracker epoch at conversion. A repeat of an entity, a changed stamp or
a different epoch invalidates the map before copy-out. The stamps stay inside kiln.items. The appended row and its
callers keep the same layout.

**Join.** JoinApply reads the uploaded character into its frame at `rbp + 0x680` on every checked build. The main and
backpack page builds get a view `{ptr, len}` copied from that character's own list (`[rbp + 0x24d0]`, `[rbp + 0x24d8]`)
and its ranges (`rbp + 0x24b8`, `rbp + 0x24c4`). PageBuilder hands PideFromRecord the element
`list.ptr + (range.first + j) * 0x38` and stores the item entity it returns in the stack it builds. It calls PideFromRecord
only for an item whose ItemInfo has flag 2 at +0x5dc, with components and a nonzero count, so a plain stack gets no pair.
Worn records are first appended, present ones only, in ordinal order, to a temporary list at `rbp + 0x2c0` (helper
server `0x7b1880`: ordinals 0 to 5 inlined, 6 to 15 through the helper). Their records are not in the character, so Kiln matches each built
record **by content** against the read character's worn records; two equal worn records make that pair ambiguous
(`KIS_PAIR_AMBIGUOUS`), and it is never used to attach.

**Scope and refusals.** `characters/Capture` (before) and `characters/JoinApply` (before/after) open and close the scope
on the server thread; Kiln's own freeze conversions run after the capture's scope closed. Every observed conversion must
have exactly one place and every saved record exactly one conversion (capture), with the converted bytes equal to the
final record there; anything else refuses the whole map with a reason (`KIS_MAP_REASON_*`) and keeps no pairs: a nested
scope, more than 264 conversions, a conversion outside the character, a failed conversion, a second read, an undecodable
character, a failed or cancelled join. No game pointer outlives the hook that saw it. A capture's map and a later join's
map describe the same records only when the join's read witness (W_g) equals the capture's witness (W) and every place
has the same canonical record hash: whatever attaches carried data checks both.

What this cannot show statically: that nothing else converts inside the two scopes at run time, and the order of calls
in a real save and join. Kiln refuses a map it cannot reconcile, so a surprise costs the carried data's delivery, not a
wrong attachment.

## Remaining runtime evidence

- Save/restart an isolated world with only tracked family-None holders/pages and PIDE contents; compare world entities and encoded world contents before and after restart, before storage restoration. This settles world-copy duplication, rather than trusting the static classification alone.
- At the capture barrier, move storage to bag and bag to storage immediately before a save, interrupt after character publication and after world completion separately, and inspect pairing on restart. This settles crash ordering in execution.
- Establish an arrow/spell reference to a page outside the player's links, trigger one real use, and inspect both inventories and selection validity. This settles the full external-ammo path, including client replication.
- Rebuild every optional record field, including a gem PIDE, in a quiescent Post; compare a subsequent game-written record with the input. This settles actual callable ABI and initialization effects.
- Observe one eligible grave and one death with no eligible vanilla contents; confirm the source row, initialized-state transition and exactly-once storage move. No extra tombstone is expected.
- Carried pairs: on a server lab, save a character wearing two equal items and carrying twins, a plain stack and backpack records; read `carried_map` for that capture (complete, every record paired, entities equal to the live ones), rejoin the same world and another, and read the join maps (complete, record hashes equal place by place, the equal worn pair marked ambiguous). Repeat on a hosted world (client build).
