# Items and inventories on the dedicated server (svn 1285601): evidence for kiln.items

Build: dedicated server Steam 26404334 / svn 1285601, exe sha256 `c5c9fe50…`, image base
`0x140000000`; RVAs below. Cross-checked against build 1273043 and EMF 0.3.3's notes
(MIT: `docs/engine_parts/re_inventory_api.md`, `re_take_items.md`, `inventory_crafting.md`, `re_custom_programs.md`;
client addresses there are 1269579 / 1273043). Method: capstone disassembly and Ghidra 12.1.2 headless decompiles of
the functions below, the sigdb resolver (typed holes) on both builds, and runtime checks in lab `items` (a copy of the
user's world, no player connected). Evidence tags: **[dis]** disassembly, **[dec]** decompile, **[cap]** typed-hole
capture in `sigdb/symbols/server.d/items.json`, **[rt]** runtime in the lab (kiln.log lines quoted).

## Short answers
- EMF signatures 26-33 (InventoryTxCtor/Init/AddItems/Commit/Rollback/FreeArrays, ReadOther, RemoveItems) resolve
  uniquely on 1285601 with EMF's own patterns; RVAs in the table. **[cap]**
- **The transaction did not change in this build.** InventoryTx is still `0x71B0` bytes (result flags at `+0x71A8`,
  captured 3 times), the setup block is still `0xF0` bytes with the same 30 fields, op records are still `0x34` bytes.
  The only shifted engine layout the service touches is the world's program table (count `+0xE15350 → +0xE16F50`,
  stride `0x1F20 → 0x1F28`), which the service captures. **[dis] [cap]**
- The transaction must run inside an ECS program: the tx holds the ProgramContext (`tx[0]`), reads other entities
  through program accessors (`readOther(storage = [*ctx + 0x30], accessor, entity)`), spawns gear item entities and
  destroys them through the job's command queue, and sends events through the program's events-out slots. So
  kiln.items registers a system program `kiln_items` (through kiln.world, or itself when kiln.world is absent) and runs
  every give/take in its update. Reads use `GetComponent` on the tick thread. **[dec] [rt]**
- Item id = FNV-1a-32 over the 16 GUID bytes (`GuidToItemId` `0x40720`): true for 4213 / 4213 items of the server
  registry. **[dec] [rt]**
- Gear: `addItems(…, OptU32* level, OptU8* rarity, OptF32* fuel)` → at commit `createPide` spawns the item's pide
  template with `Level` (requested level clamped to the item's `ItemInfo+0x674/+0x678` range), `PerkContainerNew`
  (`availablePerks = rarity + 1`), `ItemState`, `OwnerRelationship`, `UsedItem` and, for weapons, a gem slot by
  `BalancingRegistry` chance. What happens without a requested level or rarity (crafting): section 10. A level-2 Rare and a level-3 Epic Bronze Sword were created, read back and removed; the
  level-3 Epic survived a save + restart. **[dec] [rt]**

## 1. Functions (MS x64)

| name (sigdb) | 1285601 | 1273043 | signature / notes |
|---|---|---|---|
| `items/InventoryTxCtor` | `0x3ed10` | `0x3ba50` | `InventoryTx* (tx)`: zeroes, sets the three inline arrays (EMF pattern 26) |
| `items/InventoryTxInit` | `0x1b9300` | `0x1b3aa0` | `void (tx, const Setup*)`: copies the setup block (section 3) |
| `items/InventoryAddItems` | `0x1b1f60` | `0x1ac790` | `Result12* (out, tx, u32 owner, u64 slot, u32 item, u32 count, OptU32* level, OptU8* rarity, OptF32* fuel)` |
| `items/InventoryRemoveItems` | `0x1b0d90` | `0x1ab5d0` | `Result12* (out, tx, u32 owner, u32 item, u64 preferredSlot, u32 count)` |
| `items/InventoryCommit` | `0x1af860` | `0x1aa0a0` | `void (tx)`: rolls back if flags & 0x40, or if `tx[0x14]` (InventoryEmptyState accessor) is NULL and inventories were touched |
| `items/InventoryRollback` | `0x1b8310` | `0x1b2b10` | `void (tx)` |
| `items/InventoryFreeArrays` | `0x3ee60` | `0x3bba0` | `void (tx)`: frees arrays that grew past inline storage |
| `items/ReadOther` | `0x64e9e0` | `0x647a80` | `PtrSize* (out, storage, u16* accessor, u32 entity)` → `{ptr, size}`; wraps `items/ReadOtherImpl` `0x64ea80` |
| `items/JobStorage` | `0x65ba10` | | `mov rax,[rcx+0x30]`: job → entity storage (captured from addItems and removeItems) |
| `items/ItemRegistryFind` | `0x93b5c0` | `0x9315d0` | `ItemInfo* (u32 id, ItemRegistry*)`, map at `+0x38` (captured) |
| `items/GuidToItemId` | `0x40720` | `0x3d440` | `u32 (const u8 guid[16])`: 0 for a zero GUID, else FNV-1a-32 (`0x811c9dc5`, `*0x01000193`) in memory order |
| `items/ComponentMapFind` | `0x64dc40` | | `u16* (map, const u32* qualifiedHash)`: component type index (captured inside `GetComponent`) |
| `items/RegisterProgram` | `0x67ede0` | `0x6778e0` | `u8 (world, ProgramDesc*, u8 disabled)`; count u16 at `world+0xE16F50` (1273043: `+0xE15350`), max `0x380`, stride `0x1F28` (`0x1F20`) **[cap]** |
| `items/RegisterAllPrograms` | `0x245960` | `0x23ffc0` | `void (world)`; one caller (`0x2381f6`, inside ServerWorldSetup) |
| `items/IterBegin` | `0x663b30` | `0x65cb40` | `void (ctx, u64* iter, u32 size)`; size ignored |
| `GetComponent` (core) | `0x64ed50` | | `PtrSize* (out, world, u32 qualifiedHash, u32 entity)`: `storage = world+0xE179C0`, `registry = *storage`, map `registry+0x88` |

Not used by the service but located (unique, EMF's 1273043 patterns from `re_take_items.md`): takeFromSlotById
`0x1b1070`, getInventoryRef `0x1b5fa0`, takeItems `0x1b9460`, takeFromSlot `0x1b9620`, putItems `0x1b7100`, moveStack
`0x1b4550`, destroyItemStack `0x1b27a0`, getItemStack `0x1b61c0`, equipItem `0x1b4e70`, touchInventory `0x1b6b80`,
putStack `0x1b2540`, createPide `0x1b1920`, postCommitEvents `0x1b8820`, collectTargetInventories `0x1b5710`, admin
create handler `0x19df10`, itemLevelOf `0x1bb190`, itemRarityOf `0x1bb220`.

`Result12 = {u8 error; u8 pad[3]; u32 zero; u32 value}`; `OptU32 = {u32 value; u8 has; pad}`, `OptU8 = {u8 value; u8
has}`, `OptF32 = {f32 value; u8 has; pad}` **[dec]** (addItems copies `*level` (8 B), `*rarity` (2 B), `*fuel` (8 B)
into each op record).

## 2. InventoryTx (0x71B0 bytes) **[dis 0x3ed10, 0x1b9300] [cap]**
- `[0x00..0x1D]` copied setup (section 3). `+0xB0` flags, `+0xB1` stock mode, `+0xE0` operator, `+0xE4` source.
- `+0xF0` op array pointer, `+0xF8` count, inline storage `+0x118`, capacity `0x200` (`mov qword [rcx+0x100],0x200`),
  grow fn at `+0x108`.
- `+0x6918` remap array (inline `+0x6940`, capacity `0x80`); `+0x7140` touched inventories (inline `+0x7168`,
  capacity `0x10`); `+0x71A8` u8 result flags (`0x10` = did not fit: `or byte [r13+0x71a8],0x10` in addItems).
- Captured: `items/tx.result` 0x71A8 (ctor, init, addItems agree), `tx.ops` 0xF0, `tx.remap(_inline)`
  0x6918/0x6940, `tx.touched(_inline)` 0x7140/0x7168, `tx.touched_capacity` 0x10, `tx.operator` 0xE0. Same values on
  1273043. The service allocates `(0x71A8 + 8 + 15) & ~15` = 29104 bytes once (VirtualAlloc); the program is serial, so
  one buffer serves every transaction.

Op record (`0x34` B) **[dec putStack 0x1b2540, takeFromSlotById 0x1b1070, commit 0x1af860]**: `+0x00 u64 slot`,
`+0x08 item`, `+0x0C OptU32 level`, `+0x14 OptU8 rarity`, `+0x18 OptF32 fuel`, `+0x20 u32 pide`, `+0x24 u16 amount`,
`+0x26 u8 type` (0 put by addItems, 1 take by removeItems), `+0x30 u8 destroy` (take emptied the stack: the pide is
destroyed at commit). kiln.items reads the queued ops before committing to report which slots changed.

## 3. Setup block (0xF0 bytes) → tx, as InventoryTx_init copies it on 1285601 **[dis 0x1b9300]**

| setup | tx | kiln.items fills |
|---|---|---|
| `+0x00` u8 flags / `+0x01` stock mode | `+0xB0` / `+0xB1` | `0x01` with KILN_ITEMS_NOTIFY for a player, `0x80` with NO_MERGE; stock mode 0 |
| `+0x08` ProgramContext* | `[0]` | the update's ctx |
| `+0x10` ItemRegistry / `+0x18` BalancingRegistry / `+0x20` AttributeRegistry | `[1]` / `[2]` / `[0xF]` | singleton slots |
| `+0x28` InventorySetup (read) | `[3]` | accessor |
| `+0x30` Inventory | `[4]` | accessor |
| `+0x38` SlotSelection | `[0x1D]` | accessor |
| `+0x40` ItemState | `[5]` | accessor |
| `+0x48` OwnerRelationship | `[0x12]` | accessor |
| `+0x50` InventorySetup (write) | `[0x13]` | accessor |
| `+0x58` InventoryEmptyState (required) | `[0x14]` | accessor |
| `+0x60` WeaponGemSlot / `+0x68` NetworkFuel | `[0x15]` / `[6]` | 0 |
| `+0x70` Fuel | `[7]` | accessor |
| `+0x78..+0x98` | `[8..0xC]` | 0 (unused by add/remove) |
| `+0xA0` PickupEvent / `+0xA8` InventoryFull / `+0xB0` equip-event / `+0xB8` ? | `[0x17..0x1A]` | the two events-out slots (= the job) / 0 / 0 |
| `+0xC0` KnowledgeTriggerQueue | `[0x1B]` | players only (blueprint / "obtained" knowledge); NULL for containers |
| `+0xC8` operator / `+0xCC` source | `+0xE0` / `+0xE4` | the player (PickupEvent receiver), 0 for containers / 0 |
| `+0xD0` / `+0xD8` PlayerBases / `+0xE0` float3 | `[0xD]` / `[0xE]` / `[0x10..0x11]` | 0 (stock mode only) |

Identical to EMF's table for 1269579. The current `inventory_actions` descriptor (`0x1361390`) additionally sends
`ItemPerkChanged` (new event); add/remove do not use it.

## 4. addItems / removeItems on 1285601 **[dec]**
- addItems (`0x1b1f60`): `ItemRegistryFind` → 0x15; owner's InventorySetup via `tx[3]` must exist with
  `isInitialized` (+0x53) → 0x15; `collectTargetInventories` (empty → 0x1F); preferred slot if `slot == 0`; tops up
  stacks of the same id below `ItemInfo+0x14` unless HasPIDE (`ItemInfo+0x5D8 & 2`) or flag 0x80; then the default
  slot finder (skipped with 0x20) and every empty slot; leftover → `+0x71A8 |= 0x10`, `out.value = remaining`.
  putStack writes `{id, count}` into the Inventory component at once (write-tracked) and queues op 0.
- removeItems (`0x1b0d90`): owner's InventorySetup → 0x16 if missing; with `preferredSlot == 0` and a SlotSelection
  (players) the held action-bar slot first; then every link (Virtual links expanded) slot by slot; op 1 per slot,
  `out.value` = still missing. Not all-or-nothing by itself: kiln.items commits only when `value == 0`.
- createPide (`0x1b1920`, commit of op 0 for HasPIDE): level and rarity as in section 10; WeaponGemSlot for category 2 (Weapons) by
  BalancingRegistry chance; spawn through the job's queue (`0x5fb340`) with spawner = current entity / tx source /
  operator. The new id is written to `stack.pide` at commit.

## 5. The program `kiln_items`
Descriptor (engine ProgramDesc, `0x188` bytes, layout unchanged on 1285601: `+0x98` sys-read, `+0xB0` sys-write,
`+0xC0` sys-write optional mask, `+0xF0` other-write, `+0x170` events-out, `+0x180` flags, `+0x184` interval;
`RegisterProgram` copies `+0x180`/`+0x184`) **[dec 0x67ede0]**:
- flags `0x14` (system: no entity query; not in prediction) as EMF uses for its server programs (`emf_core.dll`
  `0x45895`: `world_kind == client ? 5 : 0x14`), interval 1;
- sys-read `BalancingRegistry, g38_items::ItemRegistry, impact::AttributeRegistry`; sys-write
  `KnowledgeTriggerQueue` (optional, as in `inventory_actions`);
- other-write `Fuel, Inventory, InventoryEmptyState, InventorySetup, ItemState, OwnerRelationship, SlotSelection`;
- events-out `InventoryFull, PickupEvent`. (The same access EMF's `emf_inventory` declares.)

Iterator (IterBegin `0x663b30` **[dec]**: `[ctx][T][R][6W][S][OT][O][EI][EO = job][add/remove u16]`): for this
program `[ctx][4 singletons][7 accessors][2 × job]` = 112 bytes; kiln.world reported "S4 OT0 O7 EI0 EO2, iterator 112
bytes" **[rt]**. Each accessor is a pointer to the component's u16 type index (ReadOtherImpl reads `*(u16*)acc`), so the
service checks every accessor against `ComponentMapFind(registry+0x88, FNV-1a("keen::ecs::"+name))` and maps them by
type index (iterator order does not matter), checks the item-registry slot holds a sane HashMap, and that both
events-out slots equal the job. Any mismatch switches give/take off. Observed type indices **[rt]**:
"accessors verified against the world's component map (Fuel 232, Inventory 283, InventoryEmptyState 285, InventorySetup
286, ItemState 296, OwnerRelationship 416, SlotSelection 530)".

Registration: through kiln.world (`register_program`, raw update) when that service is loaded; otherwise a hook on
RegisterAllPrograms registers the descriptor right after the game's 757 programs (checks: world not finalized
(`world[0] == 0`), server storage, table not full, every component name in the world's map). Both paths ran the full
test in the lab: "program kiln_items registered as #819 (T0 R0 W0 S4 OT0 O7 EI0 EO2, iterator 112 bytes, flags 0x14)"
(kiln.world) and "program kiln_items registered into the server world (own registration)".

## 6. Item registry and ItemInfo **[rt]**
`g38_items::ItemRegistry` (the program's sys-read slot): HashMap at `+0x38` (bits `+0x08`, capacity `+0x10`, keys
`+0x28`, values `+0x40`, count `+0x54`, relative to the map). ItemInfo: `+0` id, `+4` GUID, `+0x14` u16 maxStack,
`+0x17` rarity, `+0xCC` u8 ItemCategory, `+0x104` EquipmentSlotType, `+0x5D8` ItemFlag (bit 1 HasPIDE),
`+0x674/+0x678` level range, `+0x820` debugName BlobString `{u32 offset from the field, u32 length}`.
- "catalog: 4213 items from the item registry (4213 with a debug name; GUID hash = item id for 4213)".
- Against the Save Editor's item list (4262 entries): "4206 known (56 not in this build), debug
  name equal 4206, max stack equal 4206, category name equal 4206".
- ItemCategory values (list's name → game value): Customization 0, Equipment 1, Weapons 2, Tools 3, Instrument 4,
  FishingRod 5, BuildTools 6, Consumables 7, Ammunition 8, Materials 9, Blueprints 10, Currency 11, Collectibles 12,
  AnimalFood 13, WeaponGem 15, ColorPalette 16 (14 not seen).

## 7. Inventories **[rt]**
- An inventory owner has `InventorySetup` (84 B: `+0x00 linksEntities[16]`, `+0x40 linksCategories[16]`, `+0x50`
  flags, `+0x51` genericSlotCount, `+0x52` availableSlotCount, `+0x53` isInitialized); each link is an entity with an
  8-slot `Inventory` (96 B of `{u32 id; u32 count; u32 pide}`). A chest's first link is the chest itself: container
  1127 = "3 inventories, 24 slots … flags 0xc" with slots `1127:0..7` and two more inventory entities.
- The copied world has 26 entities with an initialized InventorySetup (21 non-empty containers; none with the
  IsPlayer or IsNpc flag, no player connected). kiln.world `find` and the service's own entity-map scan (`storage+0x148`) agree.
- Gear stack: `count 1, pide` → ItemState (20 B: `+0x00 containedInSlotId`, `+0x0E` state bits, `+0x10` rarity, `+0x11`
  level), Level (16 B, value at `+storageOffset`), PerkContainerNew (2 B), Durability (16 B), OwnerRelationship (the
  inventory entity). Read back through kiln.world: "gear item entity 2542 (kiln.world): Level 2,
  PerkContainerNew.availablePerks-1 = 2, OwnerRelationship 1127, ItemState.containedInSlotId 1127:7".
- **Entity ids of run-time entities change across a save + restart:** a sword given as entity 2543 in slot
  `<inv>:0` was entity 1128 in slot `1129:0` after the restart (level 3 Epic kept). The chest (1127) kept its id. Keep
  item ids and slot positions, not pide ids, across restarts.

## 8. Lab results (lab `items`, a copied world) **[rt]**
```
PASS give 7 x Wood Logs: Done 7/7 x 0x2b0cf1d5 @ 1127 slots [1127:7+7] after 0 step(s)
PASS read back: wood logs 0 -> 7
PASS take 7 back from 1127:7: Done 7/7 x 0x2b0cf1d5 @ 1127
PASS net zero after the stack round trip (wood logs 0)
PASS burst of 20 gives: 20 done, steps 0,1
PASS give gear Bronze Sword level 2 Rare: Done 1/1 x 0x43108313 @ 1127 -> 1127:7 item entity 2542
PASS gear level / rarity: level 2 (asked 2), rarity Rare (asked Rare)
PASS take the gear out of 1127:7: Done 1/1 x 0x43108313 @ 1127 (item entity 2542 destroyed)
PASS the taken gear's item entity 2542 is gone (no ItemState / OwnerRelationship)
PASS all-or-nothing give that cannot fit: NoRoom 4250/100000 x 0x2b0cf1d5 @ 1127 (dry run): only 4250 of 100000 fit
PASS container 1127 ends as it started: 1127:0=Midnight Lily x243, 1127:1=Raw Game x4, … 1127:6=Penny Bun x1
items-test done: 32 PASS, 0 FAIL
PASS persistence: the 3 wood logs survived the save (1127:7 x3)
PASS persistence: the gear survived: 1129:0 item 0x43108313 entity 1128 (was 2543 before the restart) level 3 rarity Epic
reload-test items-test 10: "10 reloads, 0 failures, avg 35.08 ms, max 39.91 ms, 0 leaked context(s)"
```
Latency: a request made in Pre runs in the same step's program update and its callback comes in the next Pre (one
step, ~41 ms). Step time p50 0.93 ms with the program registered (idle updates take one lock).

## 10. Rarity, level and perks of a created item **[dec] [rt]**
Why a crafted item can differ from its recipe tooltip. Server 26430253 / client 26430625 (svn 1287369); RVAs server
`0x…`, client in brackets. Fields from the game's reflection of `keen::ItemInfo`: `+0x16 generateRarity` (bool), `+0x17
rarity`, `+0x18 disableRarityGeneration` (Bitmask8), `+0x608 perkReferences[5]`, `+0x658 perkIds[5]`, `+0x674
itemLevelRange{minLevel, maxLevel}`, `+0x67c damageSetup`. On the instance: `Level` (`dataStorage`: current, max),
`PerkContainerNew{availablePerks, unlockedPerks}`, `ItemState{+0x0c baseDamageUi, +0x10 itemRarityUi, +0x11 itemLevelUi}`.

**What the item entity gets**, createPide `0x1b1920` [`0x411e20`], from the op's `OptU32 level` and `OptU8 rarity`:
| | requested | not requested |
|---|---|---|
| level | clamped to `[min, max]` | `min == 0` or `max < min`: no `Level` component; else a **uniform random roll in `[min, max]`** (the transaction's MWC generator, no player, world or area input) |
| rarity | as given (not clamped by anything) | `generateRarity` set: **the lowest rarity `disableRarityGeneration` allows, not a roll** (Common with an empty mask, value 8 when all are disabled); else `rarity` |
| perks | `PerkContainerNew{available = min(rarity + 1, 5), unlocked = 0}` only when `perkReferences[rarity]` is set (index = rarity, the earlier note `rarity-1` in docs/re/content.md was wrong) | same |

An instance's rarity **is** its perk count: itemRarityOf `0x1bb220` returns `availablePerks - 1`, and `ItemInfo.rarity` only without a
`PerkContainerNew`. With slot [rarity] empty, createPide gives no container and `rebalance_perks_and_level` adds one for the
slots up to the last filled `perkIds`: lab, Epic with slot 3 cleared: "rarity Rare, level 1, perks 3 available".

Only createPide and `rebalance_perks_and_level` read `generateRarity` (byte scan of both exes for a `+0x16` test next to
`+0x17`/`+0x18`), so changing it has no other effect.

**Who requests what.** All 26 callers of addItems pass the three optionals by pointer:
- Crafting: `handle_crafting_events` `0x8ad90` [`0x2790a0`] → applyRecipe `0x210f00` → the recipe function `0x19a1d0`
  [`0x3f8f30`, sigdb `items/RecipeApply`], whose output loop clears all three `has` flags (`uStack_4c = 0; uStack_57 = 0;
  uStack_3c = 0` right before the call at `0x19a3f3`). **A crafted item never has a requested level or rarity.**
- Random loot (`0x16ae30`, two sites) and random drop-table stacks (`0x1a1d70`): `has` = 1 for both, values from the
  roll (`0x16b5f0`). That is how a loot weapon with `generateRarity` and levels 1..55 gets a real rarity and level.
- kiln.items `Give`: as `Gear` says. Without `Gear` it is the same call as crafting.

**What the tooltips show.** The recipe tooltip builds its view in `0xb1fa70` (client) from `ItemInfo` of the recipe's first
output and never sees `generateRarity`: `view+0x2c` rarity = `rarity`; `view+0x24` level = `minLevel` (getter `0xe8f480`);
`view+0x28` damage = a function of `dmgMod`, `speedMod`, `minLevel` (`0xe779a0`); `view+0x2d` perks = `min(rarity + 1, 5)`
when the item has perks (`0xd64300`). `0xb20100` then prints `level` and `max = level + available - unlocked`:
`LEVEL 1/5` is level 1, 4 perks, none unlocked. An enhancement sits at `level - unlocked + i + 1`.
An unlocked perk raises the level. Two versioned player actions of `inventory_actions` (`0x1a5af0`, from PlayerInput) do it: ItemAction
type 3 UnlockPerk (`0x1a0b80`) pays a cost through a transaction (a balancing item, scaled by level, `0x93fb40`), then `unlockedPerks + 1`,
`Level + 1`; a second action (version at PlayerInput `+0x4b0`, handler `0x19fe00`) moves `unlockedPerks` and `Level` by +1 or -1 with no cost.
What in the client's UI sends the second one was not traced. No program does either without a player: lab, an Epic left in a chest for 30 s
stayed at perks `0400`, level 1. So an instance's `LEVEL 3/3` with one enhancement at level 3 is base level 2, the perk unlocked, and
`LEVEL 54/54` on an instance given at level 50 with 4 perks is four unlocks (the `inventory` op read 50, then 54).

**So a recipe's promise holds exactly when `generateRarity` is off and `minLevel == maxLevel`.** The game data:
| vanilla items | count | generateRarity | level range |
|---|---|---|---|
| crafted gear with perks | 515 | off | one level, every one (rarity: Rare 431, Legendary 31, Epic 24, Uncommon 19, Common 10) |
| exceptions: `Craft_Weapon_T3_2H_StaffEpic_chineseNewYear_01`, `Craft_Weapon_T4_1H_Lore_AxeEpic_Ministory_02`, `Craft_Weapon_T4_1H_Lore_Axe_Ministory_10` | 3 | on | one level; shown Rare, made Common: the game's own data has the same bug |
| loot weapons (`Weapon_T1_1H_SwordEpic_01`, ...), no recipe | 321 | on | 1..55 |
| **Kiln's clones of those, with a recipe**, before the fix | 3 in the old dump | on (inherited) | 1..55 (inherited): the bug |

kiln.content now gives a new item the crafted form unless its definition opts in (`settle_gear`, newcontent.cpp;
docs/kiln/services/content.md "Rarity, level and perks of new gear").

`rebalance_perks_and_level` `0x1acba0` [`0x40b8a0`] runs once per item entity without `PideRebalanced`: it builds
`PerkContainerNew` from an old `PerkContainer` (or `rarity + 1`), re-clamps `Level - unlocked` into the range, adds
`PideRebalanced`. It also treats a `generateRarity` item with no perk data as Common.

**A save load re-clamps the level [rt]:** instances saved at levels 49 and 3 (range 1..55) read level 1, rarity and
`PerkContainerNew` unchanged, after a restart under a one-level definition. The clamp above fits, but its other write (attribute
`0x638a979a`) did not show in `Level`'s second slot (still 55), so which function did it was not confirmed.

### Levels the game keeps (the Save Editor's rule; report KR-G6JR, 2026-11-30) **[dis] [data] [rt]**
A player set custom levels on crafted armour and eternal spells in the Save Editor (Kiln 31.29); the editor saved them and
the game reset them at once. Server 26430253 `f0d824be…` and client 26430625 `5d9ef2f1…` (the player's build), static reads
of the exes only; listings in `dev32/out/fix-save-levels/re/` (`srv_rebalance.asm`, `cli_rebalance.asm`).
- **The rule** is `rebalance_perks_and_level` (`0x1acba0` [`0x40b8a0`]), the same code in both exes: current = Level's
  `0x724bf568` value (`r12d`), unlocked = `PerkContainerNew.unlockedPerks`; `base = current - unlocked` (unsigned `sub`),
  `cmp base, ItemInfo+0x674; jb` → minLevel, else `cmova` maxLevel (`+0x678`); **level = unlocked + clamp(base, minLevel,
  maxLevel)** (`0x1ace43`..`0x1ace65` [`0x40bb43`..]). Only when that differs from the current value it writes current
  (`0x1acee8`) and Level's second slot (`0x638a979a`) = availablePerks + the unclamped base (`0x1acf6b`): that is why the lab
  above saw the second slot stay. Then it adds `PideRebalanced` (`0xD0E95C4A`, a 1-byte tag, `0x1acfb4`). A level below
  the upgrades wraps (unsigned) and ends at maxLevel + upgrades.
- **First every new item is set to at most `itemLevelCap`** (server 27410843; 2026-12-27) **[dis] [data] [rt]**: the system
  `item_level_check` (`0x14a5f0`, over `Level` and `ItemState`) reads `BalancingTable.itemLevelCap` (+0x14, 55; through
  `0x94cf60`, which nothing else calls), writes it to `Level_Max` of the item entity and runs the attribute's formulas (`0xad380`), and Level's cuts the
  level to `Level_Max` (docs/re/creatures.md section 11, progression.md 2a). What a loader or a give wrote there does not
  last: an item of an 11..11 type reads "at most 55" too. It runs for a new entity only (60 of at most 60, written in play,
  stays; how its query says so was not read), and nothing in it asks for the holder. So a weapon found at 55 and upgraded
  twice at the workbench is 57 of at most 57 in play and **55 after a load**: the game itself drops the two levels.
- **Then the rule, whose level goes up by at most the perks still locked** (`0x1afe5c`) **[dis] [rt]**: both its writes run the
  same formulas, so the new level is cut to 55 and then to the second write, availablePerks + the unclamped base. With
  l = min(saved level, 55) and to = unlocked + clamp(l - unlocked), a load gives **l if to = l, else min(to, 55, l + available
  - unlocked)**: a level above the range comes all the way down, one below it can stay short. Read on a server after a load:
  40 on a 10..10 piece 10 (of at most 43); 5 on a 10..10 piece with three perks locked 8, saved so and loaded again 10; 11
  with three of three unlocked on an 11..11 type 11 every time, where the rule alone says 14; 28 with two unlocked on 26..26
  28; 57 and 60 with two unlocked on 1..55 55. The saved level and whatever loads make of it have the same
  `min(unlocked + clamp(base), 55)`, which is why Kiln.Saves compares that (`InstanceGame.LevelAsLoaded`, `HighestLevel`).
- **The upgrades count only for a type with perks** (review of this section, 2026-11-30): `unlocked` (`sil`) is zeroed at
  `0x1accbf` [`0x40b9bf`] and only set from the perk containers after `cmp dword [ItemInfo+0x658], 0; je 0x1acdfc`
  (`perkIds[0]`, `0x1acccb`..`0x1accdb` [`0x40b9cb`..`0x40b9db`]); with `perkIds[0]` empty it stays 0, so **level =
  clamp(current, minLevel, maxLevel)** whatever `PerkContainerNew` holds. 70 HasPIDE types with a level have no perks
  (Equipment 29: starter armour, the Wooden Shield; WeaponGem 29; Weapons 7: the torches, the `_Craft` T0 weapons;
  BuildTools 4, Tools 1: the stone tools, rakes, the water pump). The game's own saves hold no upgrades for them as far as
  seen (the editor's `data/item-extras.json`, read from real saves: torches and the wooden rake without them; createPide
  adds `PerkContainerNew` only for a set `perkReferences[rarity]`, section 10); the Save Editor's new items do (`newEntry`
  gives shields, armour, weapons and tools an upgrade slot). The editor reads a type's perks from its `data/item-stats.json`
  (`p`): of the catalog's HasPIDE types with a level, the 1,231 with `perkIds[0]` all have `p[0]`, the 69 without have
  no `p` and the water pump has no entry (counted as without perks: no `p`).
- **When:** for every item entity with `ItemState` and without `PideRebalanced`. A character's gear is a new entity at every
  join: the character file's item record (Record56, docs/re/player-storage.md: count, level, slot, upgrades max/applied,
  item, durability, liquid, appearance, socket) has no `PideRebalanced`, so the saved level is re-levelled as the character
  joins; a world's chest items after a load as section 20's control boot showed (**[rt]**: a 10..10 armour piece saved at 40
  read 10). The join's page builder (`0x7b1ea0`) reads no level range: of the exe's instructions that read `+0x674`/`+0x678`
  of an `ItemInfo`, only createPide (`0x1b1983`, `0x1b1a64`) and this function clamp; `0x936580`/`0x9365c0` are getters
  of the type's level (an Opt of minLevel), `0x7ac350` fills a new Level's second slot with maxLevel, the rest are other
  structs' fields.
- **The data** (Kiln's KFC reader, tools/kfc, every `keen::ItemInfo` of the client's `enshrouded.kfc`, part 0: 4,268 items;
  script `dev32/out/fix-save-levels/scripts/item_levels.py`): every one of the 52 eternal spells and arrows
  (`Ammo_*_Eternal*`, HasPIDE, stack 1) has ONE level (`Ammo_T7_Spell_Fire_Ball_lvl45_Eternal` 45..45); of 600 HasPIDE
  `Armor_*` pieces 585 have one level (the Brazen Bull set 30..30) and 15 loot pieces 30..55. By category (HasPIDE): Equipment
  686 one level, 23 ranges, 154 no level (min 0: no `Level` component); Weapons 165 one level, 332 ranges; Ammunition 52 one
  level; Tools 8 and BuildTools 12 one level; WeaponGem 29 ranges (1..105). The ranges: 1..55 (340), 1..105 (29), 30..55 (15).
- **The Save Editor's catalog** (`launcher/src/editor/data/items.json`, upstream 1.0.2) has the same `minLevel`/`maxLevel` as
  the game for all 4,261 items both have (0 differences); the game has 7 the catalog lacks (six `Craft_Weapon_T*_Lore_*_ministory_33`
  and a hair colour icon). So the editor applies this rule from its catalog (`launcher/src/editor/kiln/levels.js`).
- **Not known / guessed:** a mod can change an item's range (data packs, `GearStats`); the editor cannot see that and uses
  the game's own range. Whether a socketed gem's PIDE (the 5 socket bytes' level) goes through the same function was not
  traced (it needs `ItemState`), so the editor leaves socket levels at the byte bound. Not watched in a real game: the reset
  of an edited character's gear at its join (inferred from the code and the record format, and the player's report).

### Rarity rolls at creation (kiln.items v8, package P5) **[dis]**
Server 26430253 `f0d824be…`, client 26430625 `5d9ef2f1…` in brackets; listing `dev29/out/eq-p5/scratch/srv_createpide.asm`.
- createPide's sixth argument (`[rbp+0x108]`, the stack slot at entry `rsp+0x30`) points at the op's optionals: `+0` OptU32 level
  (`+4` has), `+8` OptU8 rarity (`+9` has), `+0xc` OptF32 fuel (`+0x10` has). At `0x1b1c23` [`0x412123`] it loads the rarity word
  (`movzx ebx, word [rbx+8]`), tests the high byte (has) and only without it reads the type's rule (`generateRarity` `+0x16`, the
  `disableRarityGeneration` mask `+0x18`, else `rarity` `+0x17`). From there `bl` is the rarity for everything after it:
  `PerkContainerNew {min(bl + 1, 5), 0}` when `perkReferences[bl]` (`ItemInfo + 0x608 + 16 * bl`, 16 bytes, tested as two qwords
  at `0x1b1c7c`) is set, and the weapon gem slot's chance per rarity (`0x939130`, switch on `bl` at `0x1b1d1c`).
- `items/PideRarity` is the instruction after the load (`0x1b1c27` [`0x412127`], `movzx eax, bx`, 7 relocatable bytes before the
  branch). A mid hook there that sets `bx` to `{rarity, 1}` makes the game create the item at that rarity by its own code; the
  op itself is not written. `rdi` is the ItemInfo (`+0` itemId).
- Who asks for a rarity (the 26 addItems callers, section 10): the recipe function clears it (crafting, Items.GiveRecipeResult);
  random loot (`0x16ae30`, `0x16b190`) and random drop-table stacks (`0x1a1d70` through `0x16d020`) pass `has = 1` with the
  rarity of the roll output of `0x16b5f0`: `LootableItemInfo +5` (useUiRarity) set takes `+6` (uiRarity), else the caller's
  rolled OptU8 (`globalRarityDropRates`), else 0. So a creation with `has = 1` that no kiln.items give made is loot, one
  without is a craft (or another game creation without a rarity); a kiln.items give is known by its own scope (pide.cpp).
  Not followed here: the fixed-item drop-table stack's call (`0x1a210a`) passes a rarity word from `bx` whose `has` byte was not
  traced, so such a stack is a craft or a loot creation by that byte.

### Lab results (lab `craft-match`, `mods/tests/craftmatch-test`, server 26430253, no player) **[rt]**
`MADE` = an item entity read back after `Items.GiveRecipeResult`, which runs the game's recipe function `0x19a1d0`; `TOOLTIP` = computed as `0xb1fa70` does.
```
(vanilla, control)
TOOLTIP Weapon_T1_1H_Sword_Craft: Common, level 5, 1 perk(s) (rarity Common, generateRarity False, levels 5..5)
MADE Weapon_T1_1H_Sword_Craft via recipe: rarity Common, level 5, perks 1 available, 0 unlocked, baseDamageUi 17, perk list [Perk_Damage_Cut]
PASS control: without a level the game rolls one in the range: Bronze Sword levels 7,1,32,36,5,36,18,50,12,51,20,6
NOTE vanilla oddity Craft_Weapon_T3_2H_StaffEpic_chineseNewYear_01: tooltip Rare, level 16, 3 perk(s) (generateRarity True, levels 16..16), made: rarity Common, level 16, perks 1 available
(before the fix)
TOOLTIP Kiln_Sample_Glacier: Epic, level 1, 4 perk(s) (rarity Epic, generateRarity True, levels 1..55)
MADE Kiln_Sample_Glacier via recipe: rarity Common, level 18, perks 1 available, 0 unlocked, baseDamageUi 59, perk list [Perk_Damage_Lightning]
MADE Kiln_Sample_Glacier via recipe: rarity Common, level 13, perks 1 available, 0 unlocked, baseDamageUi 46, perk list [Perk_Damage_Lightning]
MADE Kiln_Sample_TowerSword via recipe: rarity Common, level 51, perks 1 available, 0 unlocked, baseDamageUi 86
(after the fix)
new content: item Kiln_Sample_Glacier (Epic, level 1): generateRarity off, levels 1..55 -> 1, so it is made as its tooltip shows (...)
TOOLTIP Kiln_Sample_Glacier: Epic, level 1, 4 perk(s) (rarity Epic, generateRarity False, levels 1..1)
MADE Kiln_Sample_Glacier via recipe: rarity Epic, level 1, perks 4 available, 0 unlocked, baseDamageUi 17, perk list [Perk_Damage_Lightning, Perk_Leech_OnDamage_Dealt_Percentage_Health_Wpn_3, Kiln_Sample_FrostbiteEdge, Perk_Damage_Cut]
```
Damage does not depend on rarity (dmgMod 1.6, as Glacier): level 1 Epic 17, level 1 Common 17, level 2 20, level 3 22, level 49 132, level 50 136. The client's menu said
Damage 17 at level 1 and an instance's tooltip Cutting 22 at level 3, so server and client data agree on the damage curve.

## 11. Water containers: capacity, units, fill and pour (server 26430253, exe `f0d824be…`) **[data] [dis] [rt]**
Where the water is, what the numbers mean, and what limits a bigger can. Data decoded with `tools/kfc/kfc.py` from a lab's
game files; disassembly of the server exe (VAs, image base `0x140000000`); runtime in labs `wcan-a`..`wcan-d` (2026-11-06,
no player). Used by the item blocks' `Holds` and `Flow` (docs/kiln/modding/item-blocks.md, "Water containers").

**Where the capacity is.** Not on the item. A water container's ItemInfo has `pidEntity` (flags `HasPIDE`, `UsesFuel`), and
the item's own entity is made from that template: `Fuel` (attribute), `FuelSetup`, `NetworkFuel`. **[data]**

| Item | `pidEntity` template | `FuelSetup.maxFuelCharges` | `Volume` config | Server `Fuel` max |
|---|---|---|---|---|
| `Tool_T1_WateringCan` (Watering Can) | `Pide_Fuel_Watering_Can` | 100 | 32 | 6,400 |
| `Tool_Water_Pouch_Refillable` (Water Pouch) | `Pide_Fuel_Water_Pouch` | 20 | 16 | 1,280 |
| `Tool_T3_Channelled_Water_Hose_Tool` (Portable Water Pump) | `Pide_Fuel_Water_Channeling_Tool` | 500 | 128 | 32,000 |
| (template only) | `Base_Pide_Fuel` | 50 | | |

Placed ones carry the same three components: the Water Barrel (`Prop_Destructible_Furniture_Barrel02_A_Wood_Water`) 150 with
rain refill, wells 75 to 500 (`Prop_NPC_Water_Well_a` 250, starts half full), factories (oven, seedling factory) 50 to 150.
Item rarity does not change the capacity (Common and Legendary cans: 6,400). No vanilla container holds 80. **[data] [rt]**

**Units.** `FuelSetup.maxFuelCharges` (sint32) is in charges. At spawn the game sets the `Fuel` attribute (Sint32 attribute,
hash `0x05b0bf75`; its max is the attribute `Fuel_Max` `0xa00e2601`; `dataStorage[0]` current, `[1]` max) to charges × 64.
Lab, items given into a chest and read with `World.ReadBytes`: can 100 → 6,400, pouch 20 → 1,280, pump 500 → 32,000, well 250
→ 16,000 (8,000 at its 50 % start), barrel 150 → 9,600. The attribute formula clamps `Fuel` to 0..`Fuel_Max` after every
change (`[0x20000, 0x1ffff, 0x20001, 0xcffff]`, interpreter `0x14003d730`). **[rt] [dis]**

**What players are sent: 16 bits.** `NetworkFuel {u16 fuel, u16 fuelMax}`, written by `fuel_network` (`0x140056dc0`) as
min(value, 0xFFFF) (`cmovg` at `0x140056ed9`, `0x140056f28`): it saturates, it does not wrap. Lab, the can's template set to:

| `maxFuelCharges` | server `Fuel` max | `NetworkFuel.fuelMax` | full can: `Fuel` / `NetworkFuel.fuel` |
|---|---|---|---|
| 100 | 6,400 | 6,400 | 6,400 / 6,400 |
| 1,023 | 65,472 | 65,472 | 65,472 / 65,472 |
| 1,024 | 65,536 | 65,535 | 65,536 / 65,535 |
| 1,025 | 65,600 | 65,535 | 65,600 / 65,535 |
| 1,000,000 | 64,000,000 | 65,535 | 64,000,000 / 65,535 |

So 1,023 charges is the largest capacity players see exactly; above it a container shows full until it is down to 65,535
units. The server's own math is i32 and stays right (`Fuel` holds 64,000,000). `ClientFuelChangeFx.previousFuel` is u16 too. **[rt] [dis]**

**Filling and pouring: one rate, the item's `Volume`.** The can's sequences (`Tool_RemoveWater` 81314069-…, fill, Secondary;
`Tool_AddWater_WateringCan` afc98d1b-…, pour, Primary; the pouch and the pump fill with `Tool_RemoveWater` too) are 0.5 s with a
`LoopEvent` at 0.2 s of 0.05 s, held while the button is (the pour also needs `CanPayUsageCosts`). At 0.2 s each pass:
- at open water, a `SpawnImpact`: fill program `ac68f1d4` does `addWater(cursor, -Volume, Range)` and adds what it took to the
  pide's `Fuel`; pour program `408ae9a0` clamps `Volume` to the `Fuel` left, `addWater(+)`, and takes off what it placed;
- at a prop (a well, a barrel, a crop, a seedling factory), a `TransferFuelEvent` (type hash `0x54bf4b90`), handled in program
  `actor_interaction` (update `0x14007bd70`, branch `0x14007cb92`): the used item's `Volume` (`0x1bb380` reads ItemInfo
  `+0x5F8` impactValues, config `0xd8f493f3`, as a raw i32) moves between the pide and `triggerContext.interactionHostId`:
  `PideToProp` (0) `n = min(prop room, pide water, Volume)`, `PropToPide` (1) `n = min(pide room, prop water, Volume)`
  (`0x14007cfa2`, `0x14007cda2`). It never reads `FuelAmount` or `FuelCharges`. **[data] [dis]**

Which of the two runs follows the target, by entity tag (the interaction target or the cursor). Both use `Volume`, so the
game has no fill-only rate: a bigger `Volume` fills faster everywhere and pours faster everywhere. A fill-only change would
need extra `TransferFuelEvent`s in a copy of `Tool_RemoveWater` (props) and a copy of program `ac68f1d4` (open water), or a
hook at `0x14007cd8c`; not built. A step can't overfill (the min above, then the clamp). `Volume` must stay a Sint32: a float
config would be read as its bits. **[dis] [inf]**

**Rate.** The loop wraps once per 0.05 s of sequence time, and the step adds the world's dt (`0x1400377a0`; at most one pass a
step): about 20 passes a second on a dedicated server (24.5 steps a second, ~0.82 a step). The can moves 32 a pass: 640 units,
10 charges a second, so empty to full in about 10 s at a lake or a well that has enough. Derived from the code and the
sequence data; not timed with a player (a lab has no player to hold the button, and `Abilities.PlaySequence` has no used item). **[dis] [inf]**

**Save.** A can of 1,000 charges (64,000 units, a template clone) left full in a chest was full after a save and a restart:
64,000 / 64,000 on the server and in `NetworkFuel` (`mods/tests/blocks-water-test`, restart phase). **[rt]**

## 12. Tracked writes to another entity's component (server 26430253, exe `f0d824be…`; client 26430625) **[dis] [dec] [rt]**
How a program changes another entity's component so that players and the save get it, as `actor_interaction` does when
it moves water between a can and a well. Used by kiln.items' water functions (docs/kiln/services/items.md, "Water").

| What | Server | Client | Notes |
|---|---|---|---|
| `WriteOther` | `0x64e790` (wrapper of `0x64e7c0`) | `0x9b2900` | `PtrSize* (out, storage, tracker, const u16* accessor, u32 entity, u8 flag)`: the component like `ReadOther`, and when `storage+8 == 0` (the server world) `0x66f170(storage, tracker, record, type, flag)` marks it |
| job's tracker | `0x65b6b0` = `mov rax,[rcx+0x1c0]; ret` | `0x9bf820` | takes the job (`*ctx`) |
| job's write flag | `0x661300` = `mov rax,[rcx]; movzx eax, byte [rax+0xbb]; ret` | `0x9c5350` | takes the program context |
| `JobStorage` | `0x65ba10` (`mov rax,[rcx+0x30]`) | `0x9bfb80` | already `items/JobStorage` |
| `AttrFind` | `0x991810` | `0x123a930` | `{u8 error; u32 0; desc*} (out, attribute id, AttributeRegistry*)`; desc `+0` the component's attribute group, `+0xC` u16 index into its values |
| `AttrChanged` | `0x52700` | `0x2358c0` | `(component, AttributeRegistry*)`: re-runs the attribute's formulas (Fuel: the 0..max clamp) |
| tick-thread variant | `0x64edb0` | | `(out, world, hash, entity)`: `WriteOther` with the world's own tracker at `world+0x15d39f0`, flag 0 (not used by Kiln) |

- **The marking** (`0x66f170`): replication (`0x66f2c0`, gated on a per-component bit at `registry+0x190` and a peer
  count at `storage+0x7bc2d0`) and the save (`0x66f360`, gated on a per-component bit at `registry+0x230`; for entity ids
  1..1023, players, only with the entity flag `8`). **[dis]**
- **The call site** sigdb captures all four from: `actor_interaction`'s `TransferFuelEvent` handler (`0x7cb28`): write
  flag, tracker, storage, then `WriteOther` of Fuel; `AttrFind` from its `Fuel_Max` lookup (`0x7ce22`), `AttrChanged`
  from the line after it takes the water off the source (`0x7cf34`). Unique on both builds' sides
  (`sigdb/symbols/server.d/items.json`, feature `items.fuel`). **[dis]**
- **Fuel's block** `{u32 group 0x05b0bf75; u16 values offset; u8 flags (bit 0: has values); u8 count; s32 values[]}`;
  `actor_interaction` checks `flags & 1` and that the desc's group equals the block's first u32 before it reads a value.
  **[dis]**
- **Lab** (`mods/tests/fuel-test`, three boots): a write through `WriteOther` + `AttrChanged` inside kiln.items' program
  reached `NetworkFuel` within 3 steps and was kept by a save and a restart (`4321/6400`, `777/1280`); a raw write on a
  container a save had already written was not (`1000/6400` back, raw `3000`). A container created in the same session
  is saved whole at its first save, raw writes included. **[rt]**

## 13. Moving items: the slot transfer, quick stack and move all (server 26430253, exe `f0d824be…`; also 26404334) **[dis] [rt]**
How a stack moves between inventories with its item entity, and where the game does quick stack and move all. Starting
point: shroudlink's hook table (MIT, `native/plugins/shroudlink/upstream/server/src/hooks.rs`, game_api.rs, events.rs) and EMF's
`moveStack` (section 1). Sigdb: `items/SlotTransfer`, `items/QuickStack`, `items/AreaDeposit`, `items/MoveAll` (features
`items.move`, `items.transfer`). All four resolve uniquely on both builds, with the same RVAs on both.

| What | RVA | Signature (MS x64) |
|---|---|---|
| `items/SlotTransfer` (EMF moveStack, shroudlink `transfer`) | `0x1b4550` | `Result12* (out, tx, u64 dst, u64 src, i32 mode)`: slot ids are `entity | index << 32`; mode 0 whole stack, 1 half, 2 one item; `out.value` = items moved. Same slot: ok, 0. Calls takeFromSlot `0x1b9620` / takeItems `0x1b9460` / putItems `0x1b7100`, queues ops in the tx's remap array (`tx+0x6918`) |
| `items/QuickStack` (shroudlink `quick_stack`) | `0x1b3830` | `Result12* (out, tx, u32 to, u32 from, feedback*)`: calls the slot transfer once per stack. `feedback` is optional: when not null, `0x1b7d80(feedback, ItemInfo)` records each item (the "stored" list); kiln.items passes null |
| `items/AreaDeposit` (shroudlink `area_deposit`) | `0x1b2a70` | the Quick Stack Station's deposit; calls quick stack from `0x1b305f`, once per chest, with the transaction its caller hands it (kept in r15). Called from `0x88ea1` only, in the station's program (`0x88a50`), which builds that transaction itself (below: no Fuel accessor). Checked, not hooked |
| `items/MoveAll` (shroudlink `move_all`) | `0x1b3fb0` | `Result12* (out, tx, u32 from, u32 to, u32 mode, u8 flag)`. `flag` 0 leaves the source player's two action-bar pages (`SlotSelection+0xa0/+0xa4`) alone, 1 moves them too. Its `out.value` is **not** an item count (a move of 275 items returned 0), so kiln.items counts from the inventories |

Callers. A client's `inventoryTransferAction` (32 bytes: version, source and target entity, source and target slot, `type`
u8 `InventoryActionType` One/Half/All/CustomAmount/Destroy, `flags` u8 `TransferItemToInventoryFlag`, `amount` u16) is handled in
the chunk `0x19ea0f..0x19f35e` of `inventory_actions`. The handler builds a fresh tx itself (`0x3ed10` ctor, `0x1b9300` init
with a 0xF0 setup block, as section 3) and branches on the flags byte: **bit 1 (`RefillStacks`, 0x02) = quick stack** (call at
`0x19ec04`, `to` = the action's target entity, `from` = its source), **bit 2 (`MoveAllStacks`, 0x04) = move all** (call at
`0x19ef76` with mode 1 and flag `!(flags >> 2 & 1)`), bits 3-4 (`ToActionbar`, `ToBackpack`) another branch (`0x19f15c`), none =
one stack by the slot transfer (`0x19f077`). So both whole-inventory transfers are the same client action. `MoveAll` has more
callers: `0x1b5457`, `0x1b548a` (in `0x1b4e70`, EMF's equipItem) and `0x1b9e21`; the slot transfer is also called from `0x7ca86`.

**The transaction words** the hooks read (the game's own tx, as section 3 lists): `tx[0]` ProgramContext (`*tx[0]` the job,
`JobStorage(job)` the entity storage), `tx[1]` item registry, `tx[3]` InventorySetup accessor, `tx[4]` Inventory, `tx[5]`
ItemState, `tx[7]` Fuel, `tx[0x12]` OwnerRelationship, `tx[0x14]` InventoryEmptyState, `tx[0x1D]` SlotSelection. On each
active server transfer, kiln.items checks the type indices against that world's component map. Only Fuel may be missing.
A mismatch disables the transfer hooks until restart. Prediction and client copies pass through before these checks.

**Transfers without Fuel (KR-3B7E) [dis].** The following addresses are for server 27235125 and client 27234833.
`InventoryTxInit` copies setup `+0x70` into `tx[7]` at S `0x1bc59f`, C `0x41e5ef`.

- The Quick Stack Station zeroes r13, then stores it at `rbp+0x60` (S `0x89c10`, C `0x279340`). Its setup starts at
  `rbp-0x10`. It calls `InventoryTxInit` at S `0x89d5f`, then `AreaDeposit` at S `0x89d90`. That function keeps the
  transaction in r15 and passes it to Quick Stack at S `0x1b628f` for each eligible chest.
- The player's transfer handler (`inventory_actions`, S `0x1a1a70`, C `0x402990`) stores a zeroed r14 at `rbp-0x40` for
  both Quick Stack (S `0x1a1d53`, C `0x402c73`) and Move All (S `0x1a2149`, C `0x403069`). This is setup `+0x70`
  because `rbp = rsp+0x100` and the setup starts at `rsp+0x50`.
- Equip and unequip pass their caller's transaction to Move All at S `0x1b8687`, `0x1b86ba` and `0x1bd041`. The
  equipment action leaves Fuel zero too (section 16).

`native/services/items/tests/transfer_fuel_sigdb_test.py` checks the station and both player branches on nine archived
executables. On the oldest pair (26430253 / 26430625), Move All calls a constructor (S `0x6ec70`, C `0x25c030`) that
clears the setup and leaves `+0x70` zero.

**Why transfer rules sometimes worked through 0.2.0-dev.32.38.** A successful `access_from_tx` cached the registry
pointer and skipped later accessor checks for it. A non-silent kiln.items Quick Stack or Move All could do this when
rules, handlers or reporters were active. An ordinary craft could also do it when kiln.items checked the server payment.
`handle_crafting_events` stores Fuel at S `0x8c26a`, C `0x27bb5a`, in the setup at context `+0x10` passed to
`CraftRecipe`. Without an earlier success, the first active server transfer without Fuel disabled the hooks until restart.

**A piece of gear moves with its item entity.** The slot transfer moves the stack record `{item, count, pide}` to the other
slot and the commit rewrites the pide's `ItemState.containedInSlotId` and `OwnerRelationship`; the pide is not destroyed.
Lab: a level 4 Epic Bronze Sword with an unlocked upgrade and a gem slot, moved between two chests and back: "item entity 2543 ->
2543", `Level`, `PerkContainerNew`, `Durability` and `WeaponGemSlot` byte for byte the same, `ItemState.containedInSlotId`
1142:0 and `OwnerRelationship` 1142 after the move; after a save and a restart the sword is in the second chest at level 3
Epic (the item entity is renumbered, as section 7 says). A move inside kiln.items' program runs the slot transfer on a tx made
as `run_give` makes it, then commits.

**Hooking.** safetyhook inline hooks on `0x1b3830` and `0x1b3fb0` (first bytes `48 89 5C 24 18 ...` and `48 89 4C 24 08 ...`, both 5-byte
relocatable). shroudlink's retour hooks the same two. Both orders ran in a lab with a shroudlink mod from the vendored SDK
keeping wood out of every quick stack and move all: shroudlink installed first (Kiln's hook on top, installed at the first
registration), and Kiln first (`KILN_ITEMS_HOOKS=early`; shroudlink then logs `kiln: found in the exe file (already hooked in
memory): +0x1b3830`): in both, shroudlink's keep ran once per call and Kiln's report arrived once.

Lab (`items-test`, `dev20-wp13`):
```
PASS move_stack: 9 wood logs moved, 1127 9 -> 0, 1142 0 -> 9 (Stack Done 9 item(s) in 1 stack(s) 1127 -> 1142; ledger 1127:7->1142:0 x9)
PASS move_items: 3 of 9 wood logs moved back, 1142 9 -> 6, 1127 -> 3
PASS move gear: Stack Done 1 item(s) in 1 stack(s) 1127 -> 1142; item entity 2543 -> 2543 in 1142:0 (a take and a give would have made a new entity)
PASS quick stack by the game's function: QuickStack Done 5 item(s) in 1 stack(s) 1127 -> 1142; A lost 5, B gained 5, ledger 2b0cf1d5 1127:7->1142:0 x5
PASS move all by the game's function: All Done 280 item(s) in 8 stack(s) 1127 -> 1142; A now holds 0 stack(s), B gained 280
PASS native handler: it moved a stack itself first (4 of 0x95c119cb), the game moved the rest: 32 items in all, B 60 -> 92
PASS native handler: cancel: the game's move all did not run; only the handler's own move happened (4 items, canceled 1, A 275 -> 271)
```
**A hosting client runs the transfer twice (EMBER #1, 0.2.0-dev.32.1) [dis].** `inventory_actions` is a predicted program
(descriptor flags `0x200`, docs/re/player-state.md), and the client exe's copy of the transfer handler calls quick stack
and move all as the server's does (C `0x3fd924` quick stack `0x413c90`, C `0x3fdc96` move all `0x414410`; S `0x19ec04` /
`0x19ef76`). So in a world a player hosts the hooks see the player's transfer in the server world and again as the
prediction, in one process; the prediction's storage kind byte (`storage + 8`) is not 0 (0 server, 1 prediction, 2
client: docs/re/network.md). Up to 0.2.0-dev.32 `access_from_tx` refused it like a broken layout and the hooks latched
off. Since then another world's transaction passes through and only a server-world one that does not check out turns
them off (xfer_logic.h `world_check`, `tx_action`).

**The sort (`gameplay/InventorySort`, S `0x19f360` / C `0x3fe080`, the SortInventoryAction handler; EMBER #1) [dis].**
Structurally the same function on both exes (591 instructions, only displacements differ). `(rcx ProgramContext, rdx the
program's accessor block: [rdx+0x10] PlayerInput, target at +0x74)`, r14 = rdx through the take loop. It builds its own
transaction in its frame (`rbp+0xeb0`: ctor `0x3ed10`, init `0x1b9300` from a setup block at `rbp+0x60` that has **no Fuel
and no AttributeRegistry**, so kiln.items reads it with `access_from_tx_reads`), then:
1. the target's page list (`0x19c340` → records `{u32 entity, u8 kind}`); for each page of kind 4 that is not one of a
   player's two action-bar pages (`SlotSelection +0xa0/+0xa4`) and has an Inventory, the record pointer goes into an
   array at `rbp-0x48` (`{data, count @-0x40, capacity @-0x38, grow @-0x30}`), and each of its 8 slots is taken in the
   transaction (`0x19f760`: `edx = dil` the index, `ecx = ebx` the page entity, slot id `0x926ad0` = entity | index << 32,
   takeFromSlot `0x1b9620`; a failed or empty take branches to `0x19f88a`, the next slot). Selection tracking remembers
   the item and pide of the selected and equipped slots it takes;
2. the taken stacks (24-byte records `{item, count, pide, ItemInfo*}` at `rbp+0x280`) are ordered (`0x19d4c0`) and
   adjacent stacks of one item merged up to the max stack;
3. stack i is put (`0x1b79f0`) into page `i >> 3`, slot `i & 7` of the array (`0x19faf4..0x19fb32`: r15 = i, the slot id
   in rax after `0x926ad0` at `0x19fb0c`, then copied to r8 and rsi), the selection follows its stack (`0x95ac20` after the
   commit), and the transaction commits (`0x1af860`) or, on any put error, rolls back (`0x1b7310`).
kiln.items' three mid hooks: `items/SortTxReady` (`0x19f632`, after the init: reads the target and the rules' kept slots),
`items/SortTake` (`0x19f760`: a kept slot's take is skipped, rip = `items/SortTakeNext` `0x19f88a`), `items/SortPut`
(`0x19fb11`: rax = the r15-th slot that is not kept). Puts never exceed the free slots (only the slots taken come back,
merged), a kept stack is never in the array, and the selection of a kept slot is never retracked, so it stays on that slot.
`native/services/items/tests/sort_keep_sigdb_test.py` checks the sites against the build records. The client overlay
no longer resolves `SortTxReady` on 26430625, so that client's layout above is historical. The hook resolves at
`0x4037b9` on client 27234833 and `0x1a2899` on server 27235125. These are static checks.

**Expanded backpack sort workspaces (kiln#258; server 27235125 `0x1a25d0`, client 27234833 `0x4034f0`; also 27094742 and
27093864) [dis].** Reported, traced and prototyped by sdfox945 (a backpack past 128 slots: G played its sound and sorted
nothing; the dedicated server's trace showed the 17th page link's grow taking the OOM branch with a null allocator, with
nine stacks taken). The handler builds three small vectors in its frame, each the game's `{data +0, count +8, capacity
+0x10, grow +0x18 (the vector's grow function), allocator +0x20}` header followed by inline room:
- the input links (`rbp+0x150`, inline room 32 at `+0x178`, allocator 0, filled by `0x940b80`): every link of the target,
  the page list of step 1; its count `[rbp+0x158]` is the first read at `items/SortTxReady`;
- the page links (`rbp-0x48`, the "array" of step 1; inline room 16 at `rbp-0x20`, allocator `[rbp-0x28]` = 0);
- the taken stacks (`rbp+0x280`, 24-byte records, inline room 128 at `+0x2a8`, allocator `[rbp+0x2a0]` = 0).
A push past the capacity calls the grow word with `rcx` = the vector and `r8b` = 1 (fallible); a null grow word or a
failed grow jumps to the sort's OOM report (`0x1a2b83` on the server; the "validTargetLinks OOM branch"). The grow word is
a thunk (doubling from the capacity) into the vector's resize (`0x1a6190` links, `0x1a68d0` stacks): past the inline room
it masks the allocator word's tag bit 0, and with the tag set allocates through `0x54a000` (`[table+8](allocator, bytes,
16, 4, flag)`); with no allocator a fallible grow returns 0. A buffer past the inline room is freed through `0x55fda0`
(`[table+0x10](allocator, pointer)`). Every way out of the handler after the vectors are built resizes both work vectors
to 0 (`0x1a2f7b`: links, then stacks; a grown buffer goes back through its allocator) and clears their allocator and grow
words. So a 17-page inventory (136 slots: 16 pages of 8 are all the links' inline room holds) fails, and so would a 129th
stack. kiln.items puts its bounded allocator (`native/services/items/sort_workspace.{h,cpp}`, the core of kiln#206's backpack
vectors in `native/services/ui/bounded_allocator.h`) into both allocator words at `items/SortTxReady` when the input holds
more links than the page links' inline room and every vector is as the handler builds it; the game's own grow and cleanup
do the rest (16 → 32 links, 128 → 256 stacks for 152 slots). Every offset, inline room, tag, alignment and slot above is a
sigdb capture of feature `items.sort_workspace_growth` (`sigdb/symbols/server.d/items.json`, shared with the client).
Pinned by `native/services/items/tests/sort_workspace_sigdb_test.py` (all four exes) and `sort_workspace_test.cpp` (a model
of the resize with Kiln's allocator: 136, 152 and 256 slots grow and free, the 17th page fails without it). The joined
152-slot run of sdfox945's prototype (same allocator words, same site) sorted all 19 rows and freed its buffer; Kiln's
own build not run in a game yet. A dense sort of more than 128 occupied stacks is untested in a game.

Not known: what the client shows after a server-side move while the player's window is open (the game's own drag is predicted by the
client, a server move is not); the meaning of move all's `mode` (kiln.items passes 1 as the game's own caller does for a client
action); how quick stack's `feedback` reaches the client; whether anything in a real player's tx (operator, events) changes
what these functions do. Client checklist: docs/kiln/modding/inventory.md.

## 14. Container names: the string table (server 26430253) **[dis] [rt]**
A renamed chest carries `keen::ecs::CustomPlayerString` (hash `0x0e699564`, 8 bytes: the id), which only a renamed object has: in
the lab world none of the 26 inventories has it, and the one entity that does (entity 1025, not an inventory) holds 0. The id is
the FNV-1a 64 of the UTF-8 text. The text is in the world's `CustomPlayerStringsSystem` singleton (a sys-write of the program
`update_logic_graph_system`, which calls `set_string`; `api->singleton(world, "CustomPlayerStringsSystem")` finds it).

| What | RVA | Notes |
|---|---|---|
| `items/SetString` (shroudlink `set_string`) | `0x915b80` (26404334: `0x915b90`) | `(out, strings, u64 oldId, {char*, u64 len}* text)`: hashes the text, looks the id up, inserts the record when new; the id at `out+8`. Callers: `0x1e97fc` (the logic-graph program) and `0x7bde90` (the message dispatcher's rename handler) |
| rename handler | `0x7bdb20` (dispatcher), call at `0x7bde90` | after `set_string`: if the entity has the component (`0x64edb0`, the tick-thread WriteOther of section 12), writes the id; else `0x5fc570` AddComponent `(world, entity, hash, {ptr, 8}*)` adds it |
| `items/AddComponent` | `0x5fc570` | wrapper of `0x5fc340` on `world+0xE179C0`; the lab's self-test and, since 0.2.0-dev.30.3, `container_rename` |
| `items/WriteComponentTick` | `0x64edb0` (client 26430625: `0x9b2f20`) | `(PtrSize* out, world, hash, entity)`: WriteOther with the world's own tracker (`world+0x15d39f0`, flag 0); captured at the handler's own call (`@items/RenameHandler.site`, both sides) |
| `items/StringsInsert` | `0x915700` (client `0xe6e6d0`) | set_string's insert of a new text `(out, strings, id, text, refs 1)`; captured at set_string's call `0x916031` |

The table is a `HashMap<u64, record*>` of the same type as the item registry's (section 6): bitmap pointer at `strings+0x198`,
capacity `+0x1a0`, keys `+0x1b8`, values `+0x1d0`, count `+0x1e4` (sigdb captures all five from `set_string` and kiln.items checks them
against the registry map's offsets). Open addressing, linear probing from the low bits of the id. The record is the layout shroudlink's heap scan
recognises, found at `+0x10` of the pointer the values array holds: `{u64 id; char* text = &record + 0x28; u32 len; u32 pad; u64
capacity = 0x100; ...; char text[256]}`. kiln.items checks pointer, capacity, length, the NUL and the text's hash.

Lab: the self-test (`kiln/data/kiln.items/selftest`) names the lowest-id non-empty container through `set_string` and `AddComponent`, as the
handler would for a client:
```
items selftest: named entity 1026 "Kiln Lab Ores" (id 6b14f1f1dc987e89)
container names: string table at 00000000BBA03898, 1 of 2048 slots used; the record for id 6b14f1f1dc987e89 is at +0x10 of what the table points at (text 13 bytes)
PASS chest_name: the placed chest 1026 is "Kiln Lab Ores" (a name the game's rename path stored; shroudlink's "world chest_name")
PASS chest_name: the component holds 6b14f1f1dc987e89, the FNV-1a 64 of the text (6b14f1f1dc987e89)
PASS persistence: the chest named "Kiln Lab Ores" before the restart is read back from the save: entity 1026 is "Kiln Lab Ores"
items selftest: PASS a container from the save is already named: entity 1026 is "Kiln Lab Ores"
```
The save (`world0.ksd`) carries both the component and the table: a restarted lab reads the name without anything naming it again.

**The rename, step by step (0.2.0-dev.30.3, GitHub issue #112) [dis]** (server 26430253 `f0d824be…`, client 26430625 `5d9ef2f1…`,
whose own dispatcher at `0xe6190c` has the same case for a hosted world):
- **The message.** `CustomPlayerStringClientMessage` (reflection at `0x1414ad7e8`: 0x108 bytes, fields `entityId` and
  `customString` with a capacity of 0x100 bytes); deserialized into `{u32 entity; u32 len; char text[256]}` at `rbp+0x100`.
  The handler checks nothing else: no player, distance or ownership test, no entity check before the write.
- **The steps** (`0x7bde3e`..`0x7bdefe`): `0x64edb0(out, world, CustomPlayerString, entity)`: the component, marked
  written; its id (or 0) is the old id; `set_string(out, strings = server+0x58, old id, {text, len})`; on error nothing more;
  else the id into the component, or `AddComponent` with `{&id, 8}` when the entity had none.
- **set_string** (`0x915b80`): the id is the FNV-1a 64 of the text; an id equal to the old id returns at once (no
  change); otherwise the old record's reference count (`record+0x138`) drops and the record is freed at 0, with
  per-client byte counters (`record+0x13c` a per-client bitmask); an empty text then returns id 0 (**an empty rename
  clears the name**); a text already in the table gets one more reference (`0x947670`); a new one goes through the insert
  (`0x915700`) with one reference, and the record joins the list of records to send (`strings+0x228`..`+0x238`), the
  `CustomPlayerStringServerMessage` path to the clients.
- **The insert's limits** (`0x915700`): `cmp dword [strings+0x200], 0x400` (at most 1024 records), then the record
  pool's count against its capacity (`[map+0x70]` vs `[map+0x80]`, map = `strings+0x190`); either refuses with error
  0x27 after the old name was already released. A record holds 0x100 bytes of text: a longer text calls the record's
  growth function, which is null, and the server stops (`0x915b57`: error 0x2a, abort). The client never sends more
  than 0x100 bytes (`0x863efb`: `min(len, 0x100)`).
- **The Rename field** (client 26430625): the chest window's Rename (`0xb9ed12` -> dialog `0xba9670`, title
  `hudStrings.renameHeader`) opens the generic text input (`0xcdda10`) with `maxLength` =
  `FbUiBundle.maxInputLengthForLabelledEntities` (`0xba975f`; 48 in the game data, decoded with `tools/kfc`), counted in
  code points per insert (`0x11baa80`), into a 64-byte UTF-8 buffer (`0xba96bc`, no growth: the rest is dropped, so a
  three-byte character can be cut). Typing and pasting drop every code point below 0x20 but TAB, and 0x7F
  (`0x11b6cb0`, `0x119b820`); a paste that is not UTF-8 is refused whole; nothing else is filtered or trimmed. Confirm
  is never disabled, but an empty text is not sent (`0xba9788`): a player cannot clear a name. No profanity filter on
  the way out; the display side runs names through Steam's filter (`0xd28af0` -> `SteamProfanityFilter::filterText`).
  The Steam Deck keyboard gets the same 48 (`0xa4ee00` -> `ShowGamepadTextInput` `unCharMax`).
- **What Kiln does with it**: `container_rename` (kiln.items v9) makes the handler's three calls in Pre, checks the field's
  rules (48 code points, 64 bytes, no control character but TAB, well-formed UTF-8) before queueing, checks the entity is a
  container, and refuses a full table before `set_string` (`items/strings.used`, `.limit`, `.pool_cap`), so the old name
  is never lost. Not known: how a client that has the window open shows a name changed under it.
The user's world copy in `~/Work/ew-lab` has no named chest, which is why the lab names one. Not known: how clients get the text (the
`CustomPlayerStringServerMessage` path: `next_pending` `0x92fad0`, `mark_sent` `0x94ec70`), and what the string table's limit of 256 bytes does
to a longer name (the game's own text field refuses it).

## 15. Per-item attachment identity (stretch finding)

Gear's item entity is stable during a session, including `Items.Move`, but is renumbered on load. It has no
`CurrentTransform`; its default position is not an identity. The first restart probe attached `level3` and `level5`
to two swords of the same template. Kiln.Saves merged their template/position records on load and assigned `level5`
to the level-3 sword. That exposed a real bug in `EntityTable.Absorb`'s positional identity assumptions.

Kiln.Saves now permits positional persistence only when kiln.spawn reports a known template with `CurrentTransform`
and without `DoNotSave` (template flag bits 0 and 3 set, bit 1 clear). Item attachments remain session-only;
`EntityData.IsPersistent` returns false, staging omits them, and both direct and periodic matching refuse legacy
positional item records. Known saved world props, creatures and NPCs retain their existing matching. Unknown
template metadata is retried rather than cached permanently. Regression: two same-template swords after a save and
restart read neither tag; a placed chest restores `chest-persistence-control`. Lab: `items-test` 95 PASS before the
save and 15 PASS after the restart, no failures.

The MIT Enshwick source at alpha.13 (`945a1b8f0c9d1971679d9f3bc3dcecc127a5bcad`),
`crates/internal/loader/src/item_data.rs` and `item_data/{attach,world_file,carried}.rs`, uses per-session item entity ids
and saved inventory/character anchors with item checks. Ambiguous or missing anchors are set aside and cannot later
attach to another item. `stats/affixes.rs` serializes rolled `ItemStats` into that store and its own stat engine
applies the modifier bundles. Ordinary `EntityData` is not a substitute for the inventory anchors.

**dev.26: per-item data exists.** `InstanceData` (Kiln.Saves, `managed/services/Kiln.Saves/InstanceData.cs`) keeps a
typed value on one item with an item entity of its own (gear, tools, cans): in a session the item is its entity plus
the stamp kiln.items v4 gives it (`ItemInstanceRef`, capability `items.instances`); at each save Kiln writes the
item's holder, flat slot, item id, the fingerprint of its save record (level, perks, gem, dye; durability and fuel as
ratios) and the holder's whole item list, and after a load or a join it gives a record back only to the one item that
certainly is it. When that is not certain the record is set aside and reported, never attached by itself. `EntityData`
on an item entity stays session-only. Limits:
- Since 1.0.0, mods built for that API can opt into [carried values](../kiln/services/saves.md#carried-values-persistcarried).
  Check `InstanceData.CarriedStatus(player)` for the visit. A declaration from a 0.x or unknown build still throws
  `KilnUnavailableException("saves.instance_data.carried")`, so its existing World fallback keeps working.
- Two identical items (equal item id, level, perks, gem, dye, durability and fuel) whose slots were swapped where Kiln
  did not see (in another world, edited offline) come back by slot on the newest exact load and trade their data;
  nothing reports it.
- World holders (chests, stations, tombstones, NPCs) work on a test server (`mods/tests/instances-test`, lab copy of a
  real world: stop, `kill -9`, a restored backup, 1,000 tagged identical swords). Nothing about items in a player's
  inventory has run with a real player; that half waits for the guided client pass.
- Affixes (rolled modifiers and an engine that applies them) are still not built.
Guide: `docs/kiln/modding/inventory.md`, "Data on one item"; service: `docs/kiln/services/saves.md`.

## 16. Equip and unequip (server 26430253, exe `f0d824be…`; client 26430625) **[dis] [cap] [rt]**
What a player's equip runs, read from the exe (capstone, recursive descent: `.pdata` splits these functions into
chained pieces, so a linear `.pdata` dump stops early):
- `equipment_actions` (descriptor `0x1356ac0`, update `0x1472c0`, flags `0x210`: host only, not predicted): read
  `PlayerInput`; write `Equipment`, `ServerConsumedPlayerInput`; sys-read `BalancingRegistry`, `ItemRegistry`,
  `RecipeRegistry`, `AttributeRegistry`; sys-write `KnowledgeTriggerQueue`; other-template `ShroudForge`; other-write
  `Inventory`, `InventoryEmptyState`, `InventorySetup`, `ItemState`, `Level`, `OwnerRelationship`, `SlotSelection`,
  `WeaponGemSlot`; events-out `GemCraftingEvent`, `InventoryFull`. Per player it calls `0x144950` (the equip action) and
  `0x144bb0` (the weapon-gem action).
- `0x144950`, the whole change-equipment handler: `if (PlayerInput+0x1d0 == consumed+0x78) return` (the action's version
  against `consumedChangeEquipmentAction`); a setup block (section 3) with flags `0x04`, the context, `ItemRegistry`
  (`+0x10`), `BalancingRegistry` (`+0x18`), no `AttributeRegistry` (`+0x20` = 0), six accessors (InventorySetup twice), no `Fuel`, no
  PickupEvent, `InventoryFull`'s sender (`+0xA8`), no knowledge queue, operator = the current entity; `InventoryTxCtor`,
  `InventoryTxInit`; `type = PlayerInput+0x1d5` (`ChangeEquipmentAction.type`): 0 calls equip `0x1b4e70`, 1 calls
  unequip `0x1b9b80`, both `(EquipResult8* out, tx, u64 PlayerInput+0x1c8 (inventorySlotId), u8 PlayerInput+0x1d4
  (equipmentSlot))`; `out.error == 0` commits, anything else rolls back; then the consumed version is stored whatever
  happened. Nothing else: the `Equipment` component (visuals, impact masks) is not written here.
- equip `0x1b4e70` (client `0x4152d0`): the player is **the program's current entity** (`0x65b870(ctx)` = `ctx+8` index
  into `job+0x830`, sigdb `world/CurrentEntityId`), not an argument and not the transaction's operator. getItemStack
  `0x1b61c0` (its error: 0x11 / 0x15); ItemRegistryFind (none: 0x15); the player's `SlotSelection` (`0x179ef0`) and
  `InventorySetup` (`0x179d70`), either missing: 0x1f; a slot of 24 or more takes the item's own slot (`0x937910`);
  `0x936c30(slot)` must equal `ItemInfo+0x104` (EquipmentSlotType), else 0x11; then moveStack `0x1b4550` into the slot
  `0x936d80(slot, SlotSelection)` names, `0x1b28f0` for the selection, and for a backpack the move all `0x1b3fb0` of the
  old backpack's contents (the two calls `0x1b5457`, `0x1b548a`). Errors: 0 ok, 0x11 refused, 0x15 no item, 0x1f no
  equipment / no inventory / no free slot; also 0x27 and pass-through getItemStack errors (dev.28 verification).
- unequip `0x1b9b80` (client `0x419740`): the same current entity; a slot of 24 or more is looked up by the slot id it
  holds; the stack in the equipment slot (getItemStack); a free slot in a Generic (4) link of the player's inventory
  (`0x1b5a50`: the first slot with count 0, none: 0x11, and with tx flag `0x04` an `InventoryFull` event to the player);
  moveStack there. Same error codes.
- `0x936c30` (EquipmentSlot -> EquipmentSlotType): Vanity_* and Armour_* -> Armour_Head .. Armour_Feet (13-17), Ring0/1
  -> Armour_Ring (37), RangedWeapon -> RangeWeapon (5), Shield 18, Arrow 6, Spell 7, FishingBait 8, the four materials
  9-12, HookShot 34, Glider 35, Backpack 38; 24 and up: 0.
- `0x936d80` (EquipmentSlot -> its `SlotSelection.equipment` slot id): 0-16 in order, 17-20 (the materials) a static
  "none", 21-23 at +0x88/+0x90/+0x98. So `SlotSelection.equipment` holds 20 slots: 0-16, HookShot, Glider, Backpack.

Callers of equip: `0x144aea` (the handler above), `0x41338`, `0x427fb`, `0xaeb4d`, `0xb6885`, `0xbedeb`, `0x1482bd`
(`swap_equipment_set_actions`); of unequip: `0x144ac9`, `0xb68a5`. Not traced.

**Cosmetic gliders, server 27410843 and host client 27410447 [dis].** The new item's
`equipment.slot` is `EquipmentSlotType.Invalid` (0). Its `equipment.placedEntity` is still a wing.
The server reads the source cell and requested slot from the player's equipment action and calls
`EquipItem` at `0x147418` in `0x147280`. A client without Kiln goes through the same check.
The item type comes from the server's item row at +0x104. Explicit slot 22 requires type 35 at
`0x1b821c` (host `0x41a83c`). Quick equip and automatic equip use slot 24 or higher to ask the game
to choose. They first call `0x949210` (host `0xeb1720`) and then run the same comparison.
Even if both sides resolve to 0, `EquipLocationKind` at `0x1b99e0` (host `0x41bff0`) gives type 0
no location. The check at `0x1b8247` (host `0x41a867`) refuses it with 0x11 before any move or selection.

The server's automatic calls at `0xb0548` and `0xc07cb` pass 24. Calls at `0x421b0`, `0x43673`,
`0xb826e` and `0x14ac9d` also enter `EquipItem` (`0x1b80f0`, host `0x41a710`). All direct calls
to `SelectEquipment` (`0x1b5b70`) are inside that function or unequip (`0x1bcdf0`). Thus picking
up the item gives no separate route to select it as a glider. This is a code reading. A live pickup,
quick equip and a joined player's request are still to be checked.

**Cloaks, server 27410843 [dis].** A cloak has type 0 too, and no vanity slot takes it: `0x949210` gives slot 0x18 for type 0
whether the item is a vanity one or not, and the same check at `0x1b99e0` refuses it. The other way is open: unequip (`0x1bcdf0`)
looks up the stack by the slot and asks the type only whether it is selected in place (`0x1bcf42`, kind 4), and
`SelectEquipment` (`0x1b5b70`) with remove 1 compares no type. So an item worn as a ring whose type became 0 (its mod moved it to
the cloak slot) still comes off, by the player or by `Items.Unequip`.

**A saved ring whose type changed, server 27410843 [dis].** Join (`0x7b36c0`, call at `0x7b38cc`) goes through
`0x72a090` and `0x729d70` to the character reader `0x72a110`. The two ring fields are optional 56-byte records at
`+0x1cc0` and `+0x1cfc`, read at `0x72a672` and `0x72a6ac`. They own the stacks. Join copies the present records
at `0x7b4445` and `0x7b4492`, then builds the two equipment pages (category 2, call at `0x7b464a` to `0x7bc2a0`).
It looks up the saved item id at `0x7bc3e1`, writes item and count at `0x7bc401` and `0x7bc409` and, for an item
that still supports an instance, calls `0x7b60b0` at `0x7bc440`. Join restores the selections at `0x7b4865`
and `0x7b4880` (SlotSelection +0x50 and +0x58). Capture reads those selections back at `0x732851` and
`0x732882`. Neither path makes the new-equip type comparison (`0x1b821c`, ItemInfo +0x104).

So a registered item that keeps its identity can stay on the finger until taken off. A missing registry entry is
different. The branch at `0x7bc3ec` skips building the stack, with no backpack fallback in this path. Keep the item
registered and its instance support intact. Verify the round trip with two distinct copies on a throwaway character.

**What Kiln does (kiln.items v5, `native/services/items/equip.cpp`).** Because equip and unequip read the player from the
running program's current entity, they cannot run inside the system program `kiln_items` (no current entity there).
kiln.items registers a second program through kiln.world, `kiln_items_equip`: an entity program (read `PlayerInput`,
so it iterates the player characters) with kiln_items' singletons, other-write accessors and event senders. For a player
with a waiting request it builds the setup block as `0x144950` does and calls the same function, commits on 0 and rolls
back otherwise. The client's `changeEquipmentAction` and `ServerConsumedPlayerInput` are never touched. Program order: the
game's `equipment_actions` runs first in a step, kiln_items_equip after it (kiln.world registers after the game's
programs), so a player's own equip and a mod's in the same step both happen, the player's first.

The other route, writing `PlayerInput.fromClient.changeEquipmentAction` right after `players/InputApply` (proven with a
spawned character, docs/re/player-state.md), was not taken: with a joined client the next input copy brings back the
client's last action with its own version, which then differs from the consumed version Kiln's write left, so the game
would run the client's old equip again, or skip a later client action whose version equals Kiln's; avoiding that needs
both the input bytes and the consumed version restored after `equipment_actions` and before the next copy, and
`NetworkConsumedPlayerInput` would still show the client Kiln's version for a step. The refusal would also be invisible
(the handler drops `out.error`).

Signatures: `items/EquipItem`, `items/UnequipItem` (prologue patterns) and `@items/EquipAction.calls` (the handler's two
calls as rel32 captures: a second vote for both, and the proof they are what a player's equip runs); feature
`items.equip`. Both resolve on server 26430253 and client 26430625 (offline, `tools/sigport/sigdb_check.py`).

Lab (`dev27-reach2`, a copy of a real world, server 26430253, no client; a spawned `1_Player` character, which has
`PlayerInput`, so kiln.world iterates it; `mods/tests/items-test` `EquipTest.cs`, 30 PASS, 0 FAIL; the whole items-test
119 PASS, 0 FAIL) **[rt]**:
```
program kiln_items_equip registered as #824 (T0 R1 W0 S4 OT0 O7 EI0 EO2, iterator 120 bytes, flags 0x10)
program kiln_items_equip runs: accessors verified against the world's component map (player 2542)
equip ticket 6: unequip player 2542 slot 10 -> status 0 (game error 0x00), item 0x79442800 pide 2552, from 2550:0 to 2544:0
PASS unequip: PlayerEquipmentChangedEvent Ring0 -> none [Ring0:Ring_T3_Ring_of_Light->(none)]
equip ticket 8: equip player 2542 slot 10 -> status 0 (game error 0x00), item 0x4623bcb0 pide 2553, from 2544:1 to 2550:0, replaced 0x79442800
PASS equip into the item's own slot: equip Done player 2542 slot Ring1 item 0x79442800 2544:1 -> 2550:1 (slot Ring1)
equip ticket 11: equip player 2542 slot 11 -> status 7 (game error 0x11), item 0x4c0d3e02 pide 2554, from 2546:1: the item does not fit that equipment slot: the game refused it
equip ticket 18: unequip player 2542 slot 10 -> status 2 (game error 0x11), item 0x4623bcb0 pide 2553, from 2550:0: no free slot in the player's backpack (error 0x11)
```
Seen there: the equipment slots are fixed slots of an Equipment link (`2550:0` is Ring0, `2550:1` Ring1); the moves are in
the inventory before the commit, but `SlotSelection.equipment` of a slot that was empty is written only at the commit
(between the call and the commit it still reads 0), so kiln.items reads the target slot from the inventory and the chosen
equipment slot from the committed selection. A dry run therefore cannot say which slot an item would pick for itself.


## 19. Writing an instance's rarity, enhancements and level (server 26430253 `f0d824be…`; client 26430625 `5d9ef2f1…`) **[dis] [refl] [rt]**
What kiln.items' v8 gear writes (`gear_write`, feature `items.gear`, `native/services/items/gear.cpp`) rest on. Server RVAs,
client in brackets. Scratch listings: `/mnt/Dongus/kiln-wave/dev29/out/equip-research/scratch/` (`srv_unlockperk.asm`,
`srv_item_state_init.asm`, `srv_item_durability_init.asm`).

- **An instance's rarity is `PerkContainerNew.availablePerks - 1`** (section 10). UnlockPerk (`0x1a0b80` [`0x3ff8a0`]) and the
  free +1 / -1 action (`0x19fe00`) take both components through typed tracked-write wrappers (`0x19c3d0` PerkContainerNew,
  `0xac0f0` Level): each is `WriteOther(storage, tracker, accessor, entity, flag)` (section 12) with the job's tracker and write
  flag, so the components are marked for replication and the save before they change.
- **UnlockPerk's writes:** `inc byte [perks+1]` (unlockedPerks + 1); then it reads Level's current (`0x724bf568`) and max
  (`0x638a979a`) through `AttrFind`, raises max by 1 first when current == max, then current by 1, each with `0x19b7b0`
  [`0x3fa500`] `(block, AttributeRegistry, delta, attribute)`: `values[index] += delta`, then `0xab970` [`0x2c0660`]
  `(block, AttributeRegistry)`, the UInt32 attribute's formulas (the twin of `items/AttrChanged` `0x52700`, which serves the
  SInt32 blocks Fuel and Durability). The free action sets the value with `0x19d7b0` (`values[index] = v`, then `0xab970`)
  and leaves max alone. sigdb: `@items/LevelAdd.site` captures `items/AttrChangedU32` from `0x19b7b0`'s body,
  `@items/UnlockPerk.level` the two attribute ids (both unique on both exes).
- **Nothing else needs a write:** `item_state_init` (`0x1a8da0`) derives `ItemState.itemRarityUi`, `itemLevelUi`, `baseDamageUi`
  and the HasLevel bit from `PerkContainerNew` and `Level` every step, writing only what differs (section 2.3 of the
  equipment dossier).
- **Max durability:** `item_durability_init` (`0x57930`) computes it only while `ItemState.itemState` lacks
  `DurabilityInitialized` (`test byte [state+0xe], 2`; the bit is the reflected `ItemStateFlag` value 1): ratio =
  `DurabilityPercentageInit` when the item still has that component, else current / max (1.0 when max is 0); max from
  balancing, level (`0x1bb190`), rarity (`0x1bb220`) and the item's factor; current = ratio x max; then the bit is set.
  Clearing the bit through a tracked ItemState write makes it run again in the next step (`DurabilityPercentageInit` is
  removed by the program once the bit is set, so an older item keeps its own ratio).
- **The marking's gates** (`0x66f170`): replication needs the component's bit in the ECS registry's array at
  `registry + 0x190` (`world/registry.replicated`), the save the bit at `registry + 0x230` (`world/registry.saved`), both
  indexed by the component's type index. Measured in the lab world: ItemState replicated, not saved; Durability and Level
  saved, not replicated (players get NetworkDurability and ItemState's derived bytes); PerkContainerNew both. kiln_items_gear
  checks before its first write that ItemState is replicated and PerkContainerNew and Level are saved, and stays off
  otherwise; every write also marks ItemState (bytes unchanged), so the entity is re-sent in the same step.
- **Layouts by reflection:** `PerkContainerNew {u8 availablePerks, u8 unlockedPerks}` (2 bytes), `Level` and `Durability`
  (attribute blocks with `dataStorage[2]`), `ItemState` (20 bytes: `itemId` +8, `itemState` +0xe, `itemRarityUi` +0x10,
  `itemLevelUi` +0x11), `ItemStateFlag` (`DurabilityInitialized` 1, `IsEquipped` 3), `ItemInfo.perkIds[5]` (the type's perk
  slots; the last non-zero one bounds the rarity a write accepts without `FORCE_SLOT`), `ItemInfo.itemLevelRange` +0x674.
- **Lab** (2026-11-19, server 26430253, lab `dev29-eq-p1` on a copy of a real world, no player; the native self-test
  `<data>/kiln.items/gear-selftest`, 14 PASS, 0 FAIL over two boots): a Rare item (perks 0/3, level 3, durability
  273/273) to Epic with a refresh: `PerkContainerNew 0/3 -> 0/4`, DurabilityInitialized cleared, `itemRarityUi 3` within 10
  steps, the bit set again and max durability `273 -> 287` (ratio kept); two unlocks: Level `3 -> 5`, `itemLevelUi 5`; to
  Common: perks `1/1`, Level 4, `itemRarityUi 0`, durability max `249`; a wrong stamp STALE; a type without the next slot
  NO_SLOT; the item entity id and stamp the same throughout; the final state (perks 1/4, level 4) read back after the
  save and a restart, with `itemRarityUi 3` derived by the game after the load. Logs: dev29/out/eq-p1/lab-boot*-kiln.log.
- **Not verified here:** that a client shows the change without re-joining (vanilla and Kiln clients), the workbench's
  unlock offer and cost after an upgrade, an equipped item's perk programs after a change.

## 20. Per-instance power, armour, max durability and levels outside the type's range (server 26430253 `f0d824be…`; client 26430625 `5d9ef2f1…`) **[dis] [rt]**
What kiln.items v8's package P7 rests on (`native/services/items/scale.cpp`, `gear_logic.h` `ANY_LEVEL` / `DURABILITY_MAX`).
Server RVAs, client in brackets. Listings: `/mnt/Dongus/kiln-wave/dev29/out/eq-p7/scratch/` (`srv_1933b0.asm`, `srv_191c10.asm`,
`srv_192250.asm`, `srv_197900.asm`, `srv_1428f0.asm`, `srv_146cce.asm`, `cli_e6e1a0.asm`, `cli_e6dfe0.asm`; `twin.py` finds a
function's twin in the other exe and checks a pattern's uniqueness).

- **Where an item's damage comes from.** `impact_initialize`'s `0x197599` fills two used-item entries (weapon, ammunition) on the
  stack, each with `0x1933b0` [`0x3f2110`] `(entry*, const ItemInstanceInfo*, ctx, job*)`: it copies the 20-byte
  `ItemInstanceInfo` (`slotId`, `itemId` +8, `pide` +0x0c, `stateMask`: reflection), looks the item up (+0x18), reads the
  item entity's level through `0x162be0` (+0x20) and computes `power(dmgMod, speedMod, level)` (`0x162b80` → `0x91e9d0`) into
  +0x24. `0x191c10` then writes the block and stamina configs and calls `0x192250`, which writes the config `Damage` as
  (entry0.power + entry1.power) × the summed distributions (docs/re/abilities.md). The fourth argument points at the job:
  `JobStorage(job)` (`0x65ba10`) is the storage the program runs on. A path without an item entity (`0x197a3d`) sets the power
  to 0, so `0x192250` writes nothing. **So one entry's +0x24 after `0x1933b0` is exactly one item instance's power in that
  impact**: multiplying it scales that item's damage and nothing else (attributes, armour, crit and block act later in
  ApplyDamage). `items/ItemPower` is the function; `items/ItemPower.power` the captured +0x24.
- **A weapon's perk damage shares scale with its power (answered 2026-12-14, Pawz's report in #mod-dev).** `0x192250` adds
  each unlocked perk's `damageModifier` shares (cut, pierce, blunt, fire, ice, fog, lightning, poison) to the used weapon's
  distribution before it multiplies (docs/re/creatures.md, `perks.damage.*`: the server's only reader of those shares), and
  the product is `(entry0.power + entry1.power) × (summed distributions)` (docs/re/abilities.md). Kiln's scale writes
  entry0's +0x24, so a "+N % of base damage" perk row deals the scaled power times its share, exactly like the weapon's own
  types: **yes, the server scales the perk shares**. Not scaled: the ammunition's power (entry1, another item) and its
  distribution (it takes no perks), wood/stone/metal/explosion (whole numbers outside the product), critical chance and
  any flat stat of a perk (not part of the distribution). An armour piece's perks fall between `ArmorSlotBase` and
  `ArmorSlotEnd` (below), so `SetArmor` scales them too. Rounding: the server rounds the scaled power once
  (`floor(p × s + 0.5)`, `scale.cpp`); a piece's armour scale applies to its whole part (after − before).
- **`baseDamageUi`.** `item_state_init` (`0x1a8fcb`) is the other caller of `0x91e9d0`; it writes `ItemState.baseDamageUi`,
  which a game client's item detail does not read (it computes damage from its own registry, docs/re/game-ui.md and the
  equipment wave's TOOLTIPS.md). P7 does not hook it.
- **Armour.** `apply_armor`'s `0x146cce` zeroes nine int32 on its stack and calls `0x1428f0` [`0x383350`] once per equipment
  slot (nine calls, `rcx` = the nine values). Per piece: its `ItemInstanceInfo` (`[rsp+0x60]`, pide `[rsp+0x6c]`), its level
  (`0x162be0`), its `ItemInfo`, then the base armour `0x9151d0` [`0xe6e1a0`] (`armorSetup` +0x6bc, `isSet` +0x24: nine values),
  then for each unlocked perk `0x915010` [`0xe6dfe0`] with the perk's `perkArmorSetup` at `base + i + 1`; each adds
  `int(round(level × creep + seed) × value)` to the nine values. Kiln's `items/ArmorSlotBase` (`0x1429de` [`0x38343e`], before the
  base part; `r15` the values, `r14` the job pointer) and `items/ArmorSlotEnd` (`0x142a84` [`0x3834e4`], where the perk loop and
  the no-perk branch join) bracket one piece's part; both paths that skip it (`jb`/`jne 0x142a94`) skip both.
- **Server world only.** Both hooks compare `JobStorage(job)` with the server world's storage (as kiln.toolwear does), so a
  hosting player's own client world is never scaled.
- **Max durability after a load.** `ItemState` is not saved (section 19), so `DurabilityInitialized` is clear after a load and
  `item_durability_init` computes max again from balancing, level and rarity, keeping the ratio: a max written by Kiln lasts
  until the next load (or a refresh). Durability current and max are saved (the item's save record keeps them as values).
- **Levels outside the type's range.** A load re-clamps `Level - unlocked` into `itemLevelRange` (section 10 **[rt]**); within a
  session nothing sets it back (`rebalance_perks_and_level` runs once per item entity). So such a level must be written again
  after every load; item data's fingerprint uses `min(unlocked + clamp(base), 55)` (Kiln.Saves, `StableFingerprint`), which the
  saved level and the loaded one share, so the record still finds its item.
- **Lab** (2026-11-19, server 26430253, lab `dev29-eq-p7` on a read-only copy of a real world, no player;
  `mods/tests/gear-values-test`, logs `dev29/out/eq-p7/lab-boot*-kiln.log`): boot 1, 11 PASS 0 FAIL: an armour piece
  (`Armor_T2_Warrior_Tank_Chest`, levels 10..10) to level 40 with `ANY_LEVEL` (`itemLevelUi` 40 a step later; refused
  `OUT_OF_RANGE` without it); armour pieces have no `Durability` (`NOT_GEAR`); a sword's max durability 252 → 900 with
  current 252 → 900 (the share), still 900 five steps later; the first power scale installed `items/ItemPower`'s detour, the
  first armour scale both mid hooks, and the server ran on; then a save. Boot 2 (the keeper on), 5 PASS 0 FAIL: the level
  40, the max durability 900 and both multipliers were back within about three seconds of the load. Boot 3, the control
  (the keeper's marker removed, so its pass did not run): the first read after the load showed **level 10 and durability
  252/252**, the game's load clamp and its new max computation, and the multipliers at 1; the item data was still on both
  items (`base level 40`, `max durability 900` read back), so the fingerprint by the level as loaded found them. Not
  exercised: a hit or an armour pass with a scale (no player: no impact with a used item starts, `apply_armor` runs for
  players).
- **What a client shows.** A vanilla client's item detail computes damage and armour from the item type, so it shows the
  type's numbers. A Kiln client with `ui.tooltip.values` scales the power and armour where its detail view computes them
  (docs/re/game-ui.md, "Tooltip values"): the main number, its breakdown and the perk rows' shares, in the full view and in
  a container's small popup, by the multiplier the server synced for that item. The level and durability bar come from
  replicated components.
- **Not verified in a real game:** the damage of a player's swing, shot or cast with a scaled item, the armour of a scaled
  piece in the wearer's damage taken, and both clients' tooltips (Kiln's tooltip scaling has native unit tests only).

## 9. Open questions
- Players (no client in the lab): popup and PickupEvent with `0x01`, knowledge unlocks through the queue, the
  backpack-priority setting (the game's own handlers add `0x20` when `PlayerInput+0x5b0` bit 11 is set; kiln.items does
  not), which slot new weapons land in, and take from a player's held / equipped slots (removeItems unequips and
  destroys equipped gear). See the client checklist in docs/kiln/services/items.md.
- Fuel at creation (`OptF32`, FuelPercentageInit): not exposed; its unit (0..1 or 0..100) was not checked. What fuel is:
  section 11; writing it afterwards: section 12.
- Water containers: the fill and pour rate with a player (section 11 derives it), and whether a can made before a capacity
  change takes the new capacity when the world next loads.
- Moving gear without destroying it: done in section 13 (`Items.Move`, kiln.items v3).
- No inventory in this world carries the IsNpc flag; whether villagers / companions have one was not checked.
- `tools/sigport/sigdb_check.py` counts non-overlapping matches (Python `finditer`), the core counts overlapping ones:
  a pattern can pass offline and fail at boot (it happened with the first InventoryTxCtor probe).

## 17. Equipment transaction recheck (dev.28; server 26430253 / client 26430625)

S `f0d824be…`, C `5d9ef2f1…`. Dossier chapters 07/10, events VERIFY (equip output corrected).
[static] **EquipResult8**, not Result12, is `{u8 error,pad[3],u32 zero}`; EquipItem/UnequipItem write only +0/+4,
return out, and have no payload at +8. Existing service's Result12 allocation is oversized backing storage, not a
native ABI. Refusal hooks must write exactly 8 B; +8 can be another caller's temporary. Errors include 0x27 and
pass-through lookup statuses as well as 0/0x11/0x15/0x1f. Add/remove Result12 contracts in §1 are separate.

[static] Current S/C transaction entries: ctor `0x3ed10/0x2219f0`, init `0x1b9300/0x419140`, commit
`0x1af860/0x40fe30`, rollback `0x1b8310/0x418150`, array cleanup `0x3ee60/0x221b40`.
Storage 0x71b0, setup 0xf0, flags `+0x71a8`; 512 inline 0x34-byte ops, a hard cap (corrected in section 31: the
constructor gives the array no allocator, so it cannot grow).
Commit itself rolls back if tx `+0xb0 & 0x40`, or InventoryEmptyState accessor `+0xa0` is null with touched inventories.
Calling commit alone does not prove success; verify final state. Always finalize once and free grown arrays once.
Current entity still supplies player identity, not tx.operator; a valid declared entity-program context is required.

[static] Vanilla `swap_equipment_set_actions` S `0x147ee0` / C `0x3895b0` transfers from a collection inventory,
not named saved loadouts. Constructor/init/op/commit-or-rollback is **inside its slot loop**: a later failure does
not roll back earlier committed slots. It is not atomic. ChangeEquipmentAction at PlayerInput `+0x1c8` contains slot
u64, version `+8`, equipment slot/type `+0xc/+0xd`; consumed version `+0x78`. SwapEquipmentSetAction `+0x1d8` is
12 B `{u32 targetInventory,u32 ActiveEquipmentOrVanity,u32 version}`, consumed `+0x7c`. Both versioned inputs can
already be refused through the existing PlayerClientActionEvent path; autonomous equip coverage is not established.

[refl] SlotSelection 216 B holds **20 physical equipment IDs**, not 24: enums 0..16 and 21..23. Material selectors
17..20 are not physical slots; MainHand=25 is not one. Actionbars `+0xa0`, actionItem `+0xa8`, disabled equipment
`+0xbc`, actionbar selection `+0xc0`, material selection `+0xc8`. Inventory is 96 B (8×{item,count,pide} u32);
InventorySetup 84 B, initialized `+0x53`; ItemState 20 B, contained slot u64 `+0`, item `+8`, rarity/level `+0x10/+0x11`.

[lab] One real Items.Equip invocation was extended to **two operations on the same tx**: invalid sword in Ring1
rolled back the first ring move, while two valid rings committed together. Every inventory slot's item/count/pide/
equipped state was compared. This does not prove arbitrary backpack/cyclic atomicity, durability/perk/fuel-byte
identity, persistence or client visual atomicity. Forced live-player-mask repeat ran custom equip refusal on a worker;
ordinary CHUNKED equipment_actions/set-swap are world-thread under pin-main=1, not universally safe tick calls.
Full snapshot-token/loadout designs and broader acceptance cases remain in dossier chapter 10.

## 18. Durability debit producers (dev.28; server 26430253 / client 26430625)

S `f0d824be…`, C `5d9ef2f1…`. Dossier chapter 16b, blocks-a REPORT deltas/VERIFY. VERIFY corrected thread role,
weapon-only hit cap, reflected action identity and armor actor; later producer labs supersede original static-only status.

### Functions and call rules [static], bounded server calls [lab]

| Role | S / C RVA | Win64 contract |
|---|---|---|
| durability_loss | `0x56610` / `0x239740` | `void(ProgramContext*)`; 0x50-byte unpacked iterator, HitEvent reader |
| WearItem | `0x1608d0` / `0x3b5ca0` | `void(u64 durWrite,u64 skillsRead,u32 actor,u32 itemPide,i32 delta,WearEnv*)` |
| WearDelta | `0x1609a0` / `0x3b5d70` | `void(Durability*,const PlayerSkillsUi*,i32 delta,u32 notifyActor,WearEnv*)` |
| EnableDurability | `0x94a050` / `0xea2e00` | `bool(const BalancingRegistry*)`, settings pointer `+0x90`, byte `+0x14` |
| HitCounterLimit | `0x936aa0` / `0xe8f960` | `u32(const BalancingRegistry*)`, table `+0x20`, u32 table `+0x23c`, null→1 |
| actor_spawn_entity | `0x454f0` / `0x228130` | scheduled program; direct WearDelta call **`0x465dc` / `0x22921c`** |

**WearItem actor is third, item PIDE fourth; WearDelta fourth is notification actor, never PIDE.** WearItem resolves
tracked Durability on the item, PlayerSkillsUi on actor, then calls the helper. WearEnv 0x28 B: notification accessor
`+0`, durability index u16 `+8`, ProgramContext* `+0x10`, AttributeRegistry* `+0x18`, SkillTree* `+0x20`.
Borrow context/accessors only during the originating update. Hit wrapper has no ItemState accessor argument;
re-unpack env+0x10 with existing items/IterBegin S `0x663b30` / C `0x9c7b80` (0x50 bytes) to obtain q5 ItemState,
q6 skills, q7 Durability, q8 HitEvents, q9 notifications. Resolve attr `0xed71dc01` via items/AttrFind
S `0x991810` / C `0x123a930`; result ptr `+8`, record index u16 `+0xc` (lab index 0).

WearDelta ignores null/uninitialized Durability, adds signed delta at resolved attribute index and recomputes
formulas. Negative delta with skill `0x50a97a32` retains RNG saving branch (Random(0,100)>=80 returns; random
upper-bound inclusivity unproved). Crossing zero can notify actor. Preserve original skill/formula/notification path.
[lab] Real pickaxe PIDE 2032 current 180→179→172→172 for costs 1/7/0, max 180 unchanged, independent managed read.
Observed thread 432 was **tick thread, not a worker**; this does not make arbitrary helper calls safe in Pre.

### Gates and layouts [static] [refl]

GameSettings 144 B exposes **enableDurability bool**, not a wear multiplier. Hit cap does not cap delta or mutate
hitCounter: it gates **weapon debit iff hitCounter<=cap**, inclusive. Armor is not gated. HitEvent 248 B: rootSource
`+0x90`, **targetId `+0x94`**, rootTarget `+0xa0`, weaponPide `+0xac`, armorPide `+0xb0`, counter u16 `+0xd0`.
Armor uses **targetId/armorPide**, not rootTarget; weapon uses rootSource/weaponPide. Missing ItemState skips the
category/slot filter and debits anyway; ItemRegistry miss skips. WeaponGem category 15 excluded; Weapons category 2 require
slot 1; other categories pass. Torch durability_burndown S `0x55ed0` calls WearDelta at `0x564ec` **without** the
world-enable getter. A global negative-delta multiplier would also change this unrelated producer.

Durability 16 B: rootId u32 `+0`, data offset u16 `+4`, flags/count bytes `+6/+7`, two signed i32 values `+8`.
ItemState 20 B uses itemId `+8` (not UsedItem); PlayerSkillsUi 136 B; NetworkDurability only 4 B u16 current/max,
separate from the UI's widened u32 presentation fields ([game-ui.md](game-ui.md)).

Spawn debit occurs after successful isProjectile event (`SpawnEntityCommomEvent+0x148`) with durability enabled.
At S call `0x465dc`: RCX=Durability*, RDX=skills*, R8D=-1, R9D=actor, env stack argument 5.
`[RBP+0x390]` is current **ActionSequence***, `[RBP+0x458]` durability accessor; slots +0x110/+0x1d8 in 0x218-byte
unpacked iterator. Reflected triggerContext: sequenceRuntimeId (sequenceId `+0`, triggerTime `+8`, actor `+0x10`,
callIndex `+0x14`), triggerType u16 `+0x18`, usedItem `+0x30` with itemId/PIDE **`+0x38/+0x3c`**. These are
reflected identity fields; only the stack slots are compiler-specific. They do not by themselves deduplicate hits.

### Later producer proof and remaining scope [lab]

Final 21-assertion producer run recovered matching live usedItem/ItemState/PIDE/Durability, iterator/context and
authoritative storage (kind 0, equal to core server world+0xe179c0). Actual cloned projectile event debited 173→166
at cost 7, then cost 0 stayed166. Actual HitEvents through durability_loss spent 7 for one eligible event, **14 for two
in the same tick**, zero for over-cap event. Fixture explicitly supplied projectile template/isProjectile and
ActorInput usedItem PIDE `+0x44` because LabUseItem omitted it; this is controlled producer proof, not natural
swing/harvest/build acceptance. Supported primitive is **per debit**, not once per physical action. Client prediction,
bars, break/repair/save regressions remain untested. Scratch signature `items.tool_wear_debit` is not a shipped API;
full service/status/dedup designs remain in chapter 16b.


## 21. Atomic give-and-equip (since 0.2.0-dev.30.6) **[dis] [fixture]**

Target: server 26430253 (`f0d824be…`), client 26430625. No game process was run for this addition.

**Why not Give then Equip:** `InventoryCommit` op 0 (`0x1afebc..0x1b0078`) calls `createPide` on the
op's slot. Before commit only item/count exist. `SlotTransfer` appends transfer/remap ops; moving that pending creation
can leave creation targeting its old cell. Kiln never patches these private queue records.

**The game's selection helper:** server `0x1b28f0` (`items/SelectEquipment`), called by `EquipItem` at `0x1b5422`:
`EquipResult8*(out, tx, u8 remove, u32 player, SlotSelection*, u8 equipmentSlot, u64 cell, ItemInfo*, u32 pide)`.
It checks the special item flag 4/accessor, appends a zeroed 0x34-byte **op 7**, and records the destination (+0),
item (+8), pide (+0x20), logical slot (+0x27) and old selection (+0x28). Selection is not changed here. The normal
non-backpack Equip path is slot-type validation, moveStack, then this helper; it writes no Equipment visual/impact
component and sends no additional equipment event in this branch. The special flag's own helper behaviour is retained.

- Commit's op7 branch `0x1b030b..0x1b038d` gets the current player's tracked SlotSelection and sets that logical
  slot to op.slot. A nonzero op.pide also sets ItemState.IsEquipped. Rollback's op7 branch `0x1b87b3..0x1b87ee`
  restores op.previous_slot; it creates no entity. Op0's rollback removes the pending stack; createPide only runs on commit.
- A new pide is not known when op7 is queued. `createPide` supplies a **local** 20-byte ItemState override whose
  initial flags include 0x40, not IsEquipped. Kiln's existing thread-local/scoped spawn-options hook ORs 0x08 into
  that local override for GiveEquip only. Other bytes and other creations are unchanged; the scope is restored even
  when commit faults. `createPide` itself supplies contained slot, inventory OwnerRelationship, level, perks,
  durability and other default components, exactly as for a normal Give.
- Empty logical gear/vanity target: choose an empty unselected cell in the proper Equipment/Customization page, Add there,
  then call the game's helper to select **that same cell**. Calling Equip here would choose another empty cell
  after Add (`0x1b5041..0x1b51d9`), reintroducing the pending-create move.
- Occupied logical target: evacuate the previous stack with the game's transfer to a preflighted empty Generic
  cell, or its removeItems for Take; Add directly at the selected final cell; run Equip with source=target.
  Reject any spill or movement of the newly added stack. Check the commit's rollback guards, finalize once, free once.
  Bag slot 23 is refused before mutation because its nested inventory only exists after creation.
- Arrow/Spell/FishingBait (physical slots 14-16) with a matching type must be plain Ammunition-category stacks.
  A zero selection chooses an empty, unselected Generic (4) backpack cell, not Equipment. An already-selected Generic
  cell is reused in place; occupied cells use the same Backpack/Take transaction above only after their existing
  item resolves to the same physical slot type, Ammunition category and no gear flag. Unknown, stale or mismatched
  contents return SlotChanged before transaction construction, even for Take/DryRun; a different valid spell of the
  matching type remains replaceable. The final cell and any ammo
  evacuation cell must have a sized Inventory component, lie on a sized/initialized setup route (Virtual links expanded
  by the existing walk), not be an action-bar page, and not be referenced by another equipment selection. Generic
  eligibility follows the repository's link/category and eight-cell Inventory reads, not the setup's aggregate counts.
  A selected non-Generic, foreign, action-bar, unreadable or shared cell refuses before transaction construction,
  including Take/DryRun: relocating it would silently repair state this narrow operation has not qualified.
  Missing/short pages are not empty space (the ordinary page snapshot otherwise represents them as zeros).
  `items.cpp` still requires `SelectEquipment` symbol resolution and `qualified_code`: matching original entry bytes
  and ORIGINAL/MANAGED live-code ownership. The fake helper does not prove that gate or the game's persistence.

**Fixture proof, not live-game proof:** `move_test.cpp give-equip` runs the production engine path with delayed
pide creation. It compares the resulting selection, all ItemState bytes (slot/item/flags/rarity/level) and inventory owner
against the fixture's vanilla transfer+selection of identical existing gear. It checks full-backpack empty/Take success,
Backpack preflight refusal, replacement identity/count, no free equipment cell, type mismatch, add/equip/commit-guard
failure and dry-run rollback with identical original component bytes and no orphan. The #139 matrix covers zero,
empty-selected and occupied-selected Arrow/Spell/Bait Generic cells, root/Virtual routes, real Inventory size,
category/slot checks, stale occupied contents versus different valid ammo, other equipment references, action bars,
foreign pages, Take/Backpack and both dry-run policies;
ammo failures roll back once, and post-commit cleanup faults never roll back. `pide_test.cpp` tests the real
scoped hook's initial equipped bit, isolation to the requested item, ordinary later creation and fault cleanup.
Derived stats, impact recalculation, visual replication, persistence, real backpack topology and live-player effects
remain **unverified**; fixture equality is not evidence of execution in the game or a save/reload fix. The reported
reload-loss mechanism has not been established. No game, live server or real save was used for the #139 fix.

## 22. Instance-backed ammo in GiveEquip: eternal spells and arrows (since 0.2.0-dev.31.12, GitHub issue 139) **[dis] [fixture]**

Target: server 26430253 (`f0d824be…`), client 26430625 (`5d9ef2f1…`), static copies only (objdump and the sigdb
resolver; no game, server or save was run). An eternal spell (`Ammo_T7_Spell_Fire_Pillar_lvl45_Eternal` and the rest
of the `*_Eternal` rows of `Kiln.Items/Data/items.tsv`) is Ammunition (category 8) with HasPIDE (`ItemInfo+0x5D8 & 2`):
dev.31.2's guard refused exactly that flag (Fuzen777's log, "ammo equipment requires a plain Ammunition stack").

**How the game equips one from the backpack.** EquipItem (`0x1b4e70` / client `0x4152d0`) has no HasPIDE test before
its first decision:
- `EquipLocationKind(ItemInfo)` (`0x1b6760` / `0x416bb0`, sigdb `items/EquipLocationKind`): `movzx eax, [rcx+0x104];
  cmp eax, 0x26; ja none`, then a byte index table and a three-target jump table. Same map on both builds:
  EquipmentSlotType 1-12 and 36 -> **4** (Generic: selected where it lies), 13-18, 34, 35, 37, 38 -> 2 (moved to an
  Equipment page), others 0. Arrow 6, Spell 7 and FishingBait 8 are 4.
- Kind 4 and `EquipInPlaceOwned(cell, player, tx)` (`0x1b6ef0` / `0x416f60`: cell index < 8 and its page among the
  player's inventories) -> `SelectEquipment(out, tx, remove 0, player, SlotSelection, slot, cell, ItemInfo, r15d)`
  (`0x1b4fba..0x1b5016` / `0x41541a..0x415476`). `r15d` is the stack's own pide field (`mov r15d, [rbx+8]` at
  `0x1b4f1b` / `0x41537b`, the getItemStack result); nothing writes r15 between that load and the call (capstone).
  No move: an eternal spell stays in its backpack cell exactly like a plain spell.
- SelectEquipment (`0x1b28f0` / `0x412d50`) tests only ItemInfo flag 4 (an item with its own inventory: needs the setup
  write accessor and runs the move-all); it never tests HasPIDE. It queues op7 with the pide at `+0x20`.
- UnequipItem's kind-4 branch (`0x1b9ccf..0x1b9d10` / `0x41988f..0x4198d0`) is the same helper with remove 1, the
  "none" cell and the stack's pide: the stack is deselected in place, not moved.
- The commit's op7 (`0x1b0337..0x1b038d` / `0x410907..0x41095d`) sets the selection, then for a nonzero op.pide reads
  that entity's ItemState through `tx+0x28` (tx[5]) and ORs `+0x0e` with 0x08 (IsEquipped), or ANDs it with
  `di = 0xfff7` when op.slot is none (remove). That bit and the selection are the whole equipped state: this branch
  writes no Equipment component (section 16).

So the game's in-place equip of an eternal spell differs from a plain spell's only in op7's nonzero pide, i.e. the
IsEquipped bit of its ItemState.

**What GiveEquip does (engine.cpp `give_equip_run`).** The plain-ammo transaction of section 21 with three additions:
- The new instance is created by the game's own path (addItems at the final Generic cell, `createPide` at commit, as
  `Items.Give` and crafting create one), never moved after. It gets IsEquipped through the existing scoped creation
  hook (section 21), keyed on that exact cell: the same 0x48 initial flags the vanilla op7 would leave on an instance
  given into the backpack and then equipped. The fixture compares those bytes (state, owner, selection) with its
  vanilla Give + in-place Equip.
- It is selected with `SelectEquipment(..., cell, ItemInfo, pide 0)` directly, also when the cell was already
  selected, instead of EquipItem. putStack (`0x1b2540`) writes the stack's id and count but not its pide field, so
  EquipItem would pass op7 whatever pide the cell held (after a Backpack evacuation possibly the moved instance's id,
  whose IsEquipped the commit would set again). The same direct call is used when plain ammo replaces an instance.
  Plain over plain still runs EquipItem, unchanged.
- A replaced instance keeps its behaviour as the game's unequip leaves it: Backpack queues op7 remove with its pide
  (IsEquipped cleared at commit) and moves it with the game's transfer to a free Generic cell, keeping its pide (checked
  before commit); Take removes it (removeItems' destroy at commit). A selected instance-backed stack with no pide
  (0 or 0xFFFFFFFF) is stale: SlotChanged before the transaction. So is one whose pide has no 20-byte ItemState, or
  whose ItemState's contained slot (`+0`, the 40-bit cell) or item (`+8`) is not that cell and item (review, the
  layout of section 13): the commit keeps `+0` current on every transfer (`0x1b0148..0x1b0163`, op.slot into
  ItemState+0, then OwnerRelationship), so a mismatch means the pide field does not name this stack's entity.
- Static note (review): the game's whole-stack removal (`0x1b9460`, used by moveStack and removeItems) zeroes the
  vacated cell's pide field (`mov [rsi+4], 0` over count and pide, or item and pide), so after a Backpack
  evacuation the cell's pide field is 0 in the game, not the moved instance's id. EquipItem would therefore pass 0
  as well; the direct select with pide 0 is the same op7 the game would queue, not a different one. The fixture's
  `ge_transfer_keeps_pide` case is a stricter assumption than the game.

Gates: `items.give_equip.instance_ammo` (`server.d/give-equip-instance-ammo.json`, composed unchanged for the client)
requires `items.give_equip` and matches the four sites above as probes (`@items/EquipItem.inPlace`,
`@items/EquipItem.stackPide`, `@items/UnequipItem.inPlace`, `@items/InventoryCommit.equippedBit`) plus the whole kind leaf
(`@items/EquipLocationKind.body`). kiln.items also requires EquipLocationKind's first 12 bytes to be original and
unpatched (`kEquipLocationKindCode`, `qualified_code.h`) and, per request, calls it: an instance-backed ammo item whose
kind is not 4 is refused. Without the feature an eternal is refused before any change ("... needs feature
items.give_equip.instance_ammo ..."), and an eternal already in the selected cell returns SlotChanged (never moved or
destroyed). Plain ammo needs none of this. Item flag 4 is refused for any ammo.

Tests: `native/services/items/tests/give_equip_instance_ammo_sigdb_test.py` (both exes: RVAs, the kind table, the
in-place argument bytes, no HasPIDE test, the op7 bit and mask, six single-byte mutations that switch the feature off);
`move_test.cpp give-equip` (`eternal_ammo_tests`: zero and selected cells for Arrow/Spell/Bait under Backpack, Take and
DryRun, vanilla-byte equality, eternal over eternal, plain over eternal and back, a stale pide field left by the
transfer, feature off, kind not 4, missing entity, count 2, every pre-commit failure rolled back once and a post-commit
invariant failure never rolled back).

**Not shown statically:** that the save keeps the selection and the bit (the state equals what the game's own Give +
Equip leaves, which players save every day, but no save/load was run); the HUD/ability side reading an equipped spell
instance; replication to a joined client. The createPide output for an eternal spell (its components) was not compared
with a crafted one: it is the same call, not a copy of it.

## 23. Item impact configs as items fields (dev.32 J1c; server 26430253 `f0d824be…`, client 26430625 `5d9ef2f1…`) **[dis] [data]**
Evidence for `regmap/common/items.json` `gem.*`, `buff.duration`, `bonus.*`, `restore.*`. The census: `out/j1b/re` of the dev.32 wave
(184 config ids over 3,347 items, decoded offline with tools/kfc from the server's archive) and the config vocabulary
(tools/impact/data/configs.json: the impact programs' own variable names).

**Where the values are.** An item's `impactValues` (`keen::impact::Configurations`) holds two lists of variants, `simple` and
`scaled`. A simple config's value is its `value` member (Sint32, Uint32, float, Time, an enum, a reference); a scaled one
(`ScaledSint32ImpactConfig`, `ScaledFloatImpactConfig`, `ScaledTimeImpactConfig`, `ScaledUint32ImpactConfig`) has
`scaleFactor` (float), `function` (`WeaponPowerCreep`, `Linear`, `Percentage`, `None`), `source` (the attribute it scales over,
`Self` and the item's level for a gem) and then `value`, so its value lies elsewhere in the variant than a plain config's of the
same storage (a `Sint32ImpactConfig`'s at +0x4c, a `ScaledSint32ImpactConfig`'s at +0x68 after `scaleFactor` +0x4c, `function` +0x50
and `source` +0x54; the scaled types derive from `ScaledImpactConfig`): the proof producer and kilnctl count and prove it as a kind of its
own (`scaledSint32`, `scaledFloat`, `scaledTime`, `scaledUint32`; regmap/README.md). kiln.gamedata and kiln.content's model find a
config by its id in either list (`gamedata_walk.cpp` resolve, `simple` then `scaled`), so the registry's paths do not change with
the kind. **An id held twice [dis] (attr-gear review, server 27235125):** impact_initialize's Configurations apply (`0x99e380`) walks
`simple` (each element through `0x99e860`) and then `scaled` (`0x99dcc0`), ignoring each result; each binder finds the program
variable with the config's id (a linear scan, stride 0x18: id +4, type +8), logs `[impact] Config Variable '%k' type did not match`
and skips the config when its type (+0x28) is not the variable's, and otherwise writes the value into the instance unconditionally
(`0x99ea78`..: `mov [rcx+rdx], value`). So the **last** copy of the variable's type wins, and Kiln's path, the values export and
the registry's raw map take the last copy (client 27234833's data: 80 wands hold `0x63d242a0` twice, four gliders `0x9c371827`, an epic bow `0xef8da388`:
the same type twice). Each config with a `locaTag` has one `uiValues` row (FNV-1a of the tag) the tooltip shows, scaled by its
`valueFormat` (Normal, Percentage ×100, Duration in ms): the live back-end writes it with the value (`value_slot`, as for costs).

| Kiln field | Config | Kind on this build | Holders |
|---|---|---|---|
| `gem.damage` | `0x5e34f09b` (Scaled_Damage_Cut, _Fire, _Fog, _Poison, ...) | ScaledSint32 | 16 gems |
| `gem.debuffDuration` | `0x3ff81f2b` | ScaledTime | 6 gems (Bleeding, Burning, Puncturing, Toxic Betrayal, Currents, Cleansing) |
| `buff.duration` | `0xbee6d4a9` (BuffDuration, PrimerBuffDuration) | Time | 146 items: 133 food, gems' primer buffs |
| `bonus.health` / `stamina` / `mana` | `0x9d74c0c0` / `0x6fcbc14e` / `0xcdfaf8a5` (Health_Max_Adder, Stamina_Max_Adder, Mana_Max_Adder) | Sint32 | 176 / 154 / 107: food, rings, armour |
| `bonus.healthRegen` / `staminaRegen` / `manaRegen` | `0xc24ecbbb` / `0xa22ca171` / `0x4e133b42` | Sint32 (staminaRegen: one float, a boot armour) | 102 / 141 / 174 |
| `bonus.meleeDamage` / `rangedDamage` / `magicDamage` | `0x0f614860` / `0xc0d6755c` / `0x4bf0438d` | float (a share) | 29 / 34 / 19 |
| `restore.health` | `0xbbe4bf53` (HealthChange) | Sint32 on the health potions; the six heal-over-time ones (`_..._HoT`: no program and no buff of their own on this build) hold it twice, a Sint32 and a float, and Kiln's field is the last (attr-gear review): the Sint32 on T2_T3, T5, T6 and T7, the float on T1 and T4. The binder (below) skips the copy whose type is not the program variable's, so the variable's type decides there | 14 items (20 configs) |
| `restore.mana` | `0x6c5a64fb` (ManaChange) | Sint32 | 10 mana potions |
| `restore.healthShare` | `0x703d61ca` (HealPercentage) | float (a share) | 4 bandages |
| `restore.manaGain` | `0xec54a581` (ManaGain) | float on the 5 mana-over-time potions, Sint32 on the 8 mana leech beam spells | 13 |
| `bonus.movement` | `0x65d4559d` (MovementMod) | float (a share) | the bad butter, a gem, two test items |
| `bonus.attribute` | `0x0a0c87e7` (Value, beside an AttributeReferenceConfig naming the attribute) | Sint32 on the attribute flasks, float on armour | 20 (the record: 17 float, 3 Sint32) |
| `gem.debuffDamageMod` | `0x854ea8fa` (AttackMod) | float | the Gems of Bleeding and Burning |
| `bonus.fellDamage` (TM2, items 0.1.5) | `0xc106d384` (DamageMod_Against_Fogger_Value in the elixir's buff program) | float (a share) | the Fog Elixir (0.1); Food_WheatProduct_Bread holds 0.25 that its food program never reads |
| `staminaCost` (dev.31) | `0x727d7f78` | Sint32 on 46 items, **ScaledSint32 on 2** (`Ability_Jump_*_Submerged`: value 0, scale 0.1 / 0.25, function Percentage) | 48 |

The last row is why a scaled kind is no change of the shipped rows' mapping: `items.staminaCost` already held two scaled configs on
this build, counted as Sint32 by the dev.31 producer (it classified by the value's storage); from dev.32 J1c the producer counts
them as `scaledSint32` and the lab must round-trip one of them.

Items 0.1.4 (after the review of R2c's scan: 7 of the 56 buffs with one amount are applied only by items that carry their own, docs/re/abilities.md
section 11) maps those items' amounts: the bandages', the mana-over-time potions', the bad butter's slow, the attribute flasks', the
bleed and burn gems'; the health potions' is `restore.health`.

**The Fog Elixir (TM2, items 0.1.5: `bonus.fellDamage`) [data].** `Consumable_Potion_Flask_Fog_Elixir` holds two configs:
`0xc106d384` = 0.1 (FloatImpactConfig, valueFormat Percentage) and `0xbc3567e0` = -120 (Sint32, Duration: the config the fog armour
(+30) and rings (+60) hold, time in the Shroud, not mapped). It applies buff `0xff24634f` (its `equipment.appliedBuff`
a7b37acd-..., FNV-1a of that GUID; 30 minutes), whose program `afcd83e6` has one config-bound variable, DamageMod_Against_Fogger_Value
(`0xc106d384`), and calls getRoot then applyAttributeValue with attribute `e7c1f1fe-4f65-4461-a42c-df0c14213816`, operation 0 (add).
The food buff program `3c0f204c` applies the same attribute as its Damage_Vs_Fogger from config `0x71c6311b` (the night herb tea's
0.15, a ring's 0.05). So the elixir adds to the player's damage against the Fell (damage dealt), as the herb tea does: a positive
share, +10% on this build (guides of other versions say +30%). Other programs bind `0xc106d384` to other things: SusceptabilityValue
(`cbb5ff34`, `f447bac3`: attribute `9e147516-...`, damage taken) and DamageMod (`922ec26a`, six 15 s buffs); no item holds the config
for those. Food_WheatProduct_Bread holds `0xc106d384` = 0.25 (Normal), but its food program `3c0f204c` binds no variable to it: an
edit of bread's value is applied and changes nothing. A food's or ring's damage against the Fell (`0x71c6311b`) is not mapped.

**When the game reads them [dis].** impact_initialize (`0x197250`, client `0x3f5ed0`; docs/re/abilities.md section 1) copies
configs into an impact instance once, as it starts: the template's `ImpactConfiguration`, the BuffType's, the used item's
(`UsedItem`, `0x191c10`) and `ImpactItemConfig` (`0x1933b0`, the used item and its ammunition) `ItemInfo.impactValues`, a later one
overriding an id an earlier one set. So:
- **gems**: `equipment_impacts` (`0x147330`) spawns a gem impact for the gem in a worn item's socket (the held item when the hotbar
  selects it, the shield, armour, rings, ammo, the spell; docs/kiln/services/gems.md) with the gem's configs and level: read when
  the gem impact starts (equip, hotbar switch, a socket change); one already running keeps them (the gem docs' lab: Puncturing's
  base doubled ran with the new value after the switch);
- **food and potions**: the use sequence (`UseItem_Food_Buff`, `UseItem_Potion_Health`) applies the item's buff with the used item,
  and the buff's impact instance takes the BuffType's configs and then the item's: the food buffs carry their 20 to 22 attribute
  configs at 0 and the potions their amount at 0 (section 11 of abilities.md), so the item's own values are what a use applies,
  read at each use; a buff already running keeps what it started with. `buff.duration` is the buff's time for that use (Kiln.Blocks'
  food items set it, ItemCompiler `ConfigFoodDuration`), times the world's food duration factor (abilities.md section 10);
- **gear** (`bonus.*` on rings and armour): the worn item's own impact in `equipment_impacts`, started when it is put on; it keeps
  its configs while worn.

All of them are read when an impact starts, so their `applies` is `now` ("the next use, equip or switch"), as items' costs and
`buffs.magnitude` are. No save holds them (a running buff's remaining time is saved, not its item's duration; a lower bonus
clamps health the way taking gear off does), so no saves check.

**Multiplayer.** The effects run on the server (gem programs, buffs, attributes); the tooltip rows are the client's own copy:
a Kiln client gets the registry's values through kiln.gamedata's content sync, a vanilla client shows the game's numbers
(`joinedClient` now, as the costs).

## 24. Removing gear into a named cell, and why a swap breaks a later step (dev.32, GitHub issue 168; server 26430253 `f0d824be…`) **[dis]**

Static reading with capstone of a read-only copy of the server exe (no game, server or save was run). What
`kiln.items.layout` (native/services/items/layout.h) rests on.

**The game's unequip of gear** (UnequipItem `0x1b9b80`, the branch for an item whose EquipLocationKind is not 4, i.e. not
selected in place): `0x1b5a50(out, ..., category 4)` finds the first free cell of a Generic link (a pure search: it queues
nothing; none: 0x11 and, with tx flag 0x04, an InventoryFull event), then at `0x1b9dc0` SelectEquipment
`0x1b28f0(out, tx, remove 1, player, SlotSelection*, slot, cell, ItemInfo*, pide)` with the cell the qword at
`.rdata 0xbe6218` holds, which is 0 (the "none" slot id; the in-place branch at `0x1b9d0b` passes the same constant), then
at `0x1b9de3` the slot transfer `0x1b4550(out, tx, dst = the free cell, src = the equipment cell, mode 0)`; for an item with
its own inventory (flag 4: the backpack) a move all follows. So "unequip into cell X" is the same two calls in the same
order with X as the destination; kiln.items' layouts make exactly those (`setexec.cpp` `g_remove`).

**The game's equip of gear** (EquipItem `0x1b4e70`, kind 2): the destination is the cell the slot's selection names now
(`0x936d80(slot, SlotSelection)`), or, when it names none, the first free cell of an Equipment link (`0x1b5a50` with the
link category); then the slot transfer (`0x1b53de`, dst = that cell, src = the source) and SelectEquipment with remove 0,
that cell and the stack's pide (`0x1b5422`). A slot whose selection still names its cell (an unequip queued in the same
transaction is written only at the commit) is filled into that cell; an occupied cell makes the transfer a swap.

**The commit's "selection follows the stack" pass** (InventoryCommit `0x1af860`, first loop over the ops, jump table at
`0x1b09c0`: op 0 create, 1 and 6 `0x1af9c4`, 2 and 3 `0x1afdf3`, 4 `0x1b022e`, 5 `0x1b0110`, 7 `0x1b030b`):
- op 4 (a stack leaves a cell): when the cell is the one the player's SlotSelection names **now** for the item type's own
  slot (`0x936290(ItemInfo+0x104)`, then `0x936d80`), it records {slot, cell} in a local list (`rbp+0x70`, count `rbp+0x78`);
- op 5 (a stack arrives: ItemState.containedInSlotId and OwnerRelationship written) then walks **every** remap pair of
  the transaction (`tx+0x6918`, 16-byte entries, count `tx+0x6920`) against every recorded {slot, cell} and re-points that
  slot along the pair (`0x95ac20`), at every op 5;
- op 7 sets the selection to op.cell (`0x95ac20(op+0x27, SlotSelection, op+0)`) and the pide's IsEquipped bit (cleared when
  op.cell is 0).
So a swap (equip into an occupied slot: the worn item leaves the selected cell, recorded) is right only while no later op 5
runs: any later transfer re-points the swapped slot to the cell the old item went to. That is the rollback matrix of
equipment sets (section above: "a swap followed by another equip, by a second swap or by a removal left the swapped slot's
selection pointing at the backpack slot the old item went to"), and why sets refuse `UnsupportedSwaps`. The game's own
unequip queues its op 7 (remove) **before** its transfer, so when the item's op 4 runs the selection is already 0 and
nothing is recorded: removals never re-point anything, before or after other steps.

**What a layout therefore does:** removals in the game's own order into named cells; fills only into slots that are empty at
that moment (never a swap); slots empty at the start filled first (so the free equipment cell EquipItem picks is never one
a later fill still needs); an item that must return into the cell its replacement leaves passes through a free named cell
by the slot transfer, after its own op 7. No op 4 of a layout leaves a cell that a selection names at that point, so the
pass records nothing. The executor still compares the terminal state (a slot pointing at the wrong cell is
`Indeterminate` / InvariantFailure), so a game update that changed this pass is caught, never silently kept.

**Slots and cells a layout leaves out (review).** EquipItem asks `EquipLocationKind` first (`0x1b4fbd`): for kind 4 (the
EquipmentSlotTypes 1-12 and 36, section 22: the ranged weapon's RangeWeapon 5, arrows 6, spells 7, bait 8) with
`EquipInPlaceOwned(cell)` true (`0x1b4fdb`: a cell of the player's own inventories) it only queues SelectEquipment with that
cell (`0x1b5011`) and moves nothing; otherwise (`0x1b501b`) it moves the stack into the cell the slot's selection names, or
the first free cell of a link of category 4 (Generic, `0x1b5059` with `bl` = the kind). Neither is a fill into the slot's
own cell, so the ranged weapon slot (12) is left out of layouts with 14-16. And a cell a selection names (an item selected
where it lies, also an empty one a spent stack left) is never a layout cell: an item moved there would be what that slot
holds after the commit (the terminal check failed on it: `Indeterminate`). Read from the lane's listing of `0x1b4e70`
(out/next-enhok/scratch/equip_1b4e70.asm of the dev.32 wave); not run.

**Not shown:** a run in the game (no lab); the second commit loop (`0x1afd1c..`) was not read in full; the client's view.

## 25. Items arriving, the pickup notice, and moves like a pickup (0.2.0-dev.32.11, lane items-received) **[dis] [cap]**

Static reading with capstone of read-only copies (server 26430253 `f0d824be…` RVAs below; every pattern was checked to match
once on servers 26430253 and 27054986 and clients 26430625, 27054636 and 27063612; no game ran). What
`kiln.items.received` (native/services/items/received.cpp) and `KILN_ITEMS_MOVE_AS_PICKUP` rest on. Pinned by
`native/services/items/tests/received_sigdb_test.py` (15 checks per exe, mutations included).

**The commit's event step** (`items/CommitEvents`, postCommitEvents `0x1b8820`). InventoryCommit calls it once at its end
(`0x1b094a`, +0x10e7 on every approved build); its only other caller is InventoryRollback (`0x1b870b`), right after
`and byte [tx+0xb0], 0xfe` (the pickup bit cleared). It walks the op list (`tx+0xF0`, count `+0xF8`, stride 0x34) twice:
- loop 1 (`0x1b8860`), only with the knowledge queue (`tx+0xD8`): an op of kind 0 or 5 (`movzx eax,[op+0x26]; cmp al,5;
  je; test al,al; jne skip`) whose slot's owner (`0x941a60`: `OwnerRelationship` walked up from the slot's inventory, with
  the tx's accessor `tx+0x90`) is a player 1..1023 sends item-obtained knowledge (`0x9a3b90`). **Rollback runs it too**,
  with the knowledge queue still set, so a transaction set up with a knowledge queue and rolled back can still report
  "obtained" for items that did not stay;
- the InventoryFull event when flag 0x04 and the result flags are set (`tx+0xC0` the sender);
- loop 2 (`0x1b8a90`): op 7 sends the equipment event (`tx+0xC8`); then, when the PickupEvent sender (`tx+0xB8`) is set and
  `tx.flags & 0x01` (`0x1b8b24`), an op of kind 0 or 5 whose slot (`0x944c40`: the slot id's inventory) is the operator
  (`tx+0xE0`) or one of the operator's inventories (`0x92f470` over its InventorySetup, `tx+0x18`) sends **PickupEvent**
  (0x30 bytes, `0x1b8c89`): time, a fixed position, item `op+8`, count `u16 op+0x24`, receiver `tx+0xE0`, source `tx+0xE4`,
  slot `op+0` (8 bytes), hideInUi = flags bit 1. Nothing else reads the pickup bit, the operator, the source or the
  knowledge queue in the inventory code (`0x1ae000..0x1bc000`; createPide reads source / operator as the spawner of new gear).

**Op kinds** (the commit's jump table `0x1b09c0`; the writers): 0 putStack (`0x1b2688`, addItems: a created stack), 1
takeFromSlotById (`0x1b1142`, removeItems), 4 takeItems (`0x1b9541`: the first half of the slot transfer, quick stack, move
all, the sort; the item entity at `op+0x20` for gear), 5 putItems (`0x1b71f7` / `0x1b72ac`: the second half, item entity
kept), 6 destroyItemStack (`0x1b2891`), 7 SelectEquipment, 2 and 3 water (`0x1b97e0` / `0x1b97fb`). The slot transfer
(`0x1b4550`) calls takeFromSlot `0x1b9620` → takeItems and putItems: a move is a kind-4 take and a kind-5 put.

**The game's own pickups.** PickupToInventory (`0x19d050`, the loose-item pickup both loot programs use) builds its setup
with flags 0x01 (`mov word [rbp-0x80], 1`; 0x20 and 0x04 by a player setting and feedback), operator = the receiver
(`[rbp+0x48]`), source = the picked-up entity (the program's current entity, `[rbp+0x4c]`), then addItems + commit. The
loot-all of a container (LootInteractionEvent) moves stacks with operator = guest, source = host (lab of 0.2.0-dev.28,
docs/re/gameplay.md section 4: 8 PickupEvents, receiver 1126, source 1127). Kiln's moves set operator 0 and flags 0: no
PickupEvent, no "+N", no knowledge.

**Holders.** `0x941a60` walks `OwnerRelationship` from the slot's inventory until an entity has none; the page builder
gives pages an OwnerRelationship (docs/re/player-storage.md). OwnerRelationship is also a session owner of a placed
container or a tamed animal (docs/re/admin-protect.md), so kiln.items stops its own walk at the first entity with an
InventorySetup that is not an item entity (an item entity such as a worn backpack continues up).

**Captures** (`sigdb/symbols/server.d/items.json`, features `items.received` and `items.move.pickup`): `items/CommitEvents`
(from its call in the commit), the arrival test (op kind offset 0x26, put-moved 5, stride 0x34), the pickup test (bit 0x01),
the PickupEvent fill (op item 0x08, amount 0x24, tx operator 0xE0, source 0xE4), takeItems (take-for-move 4, item entity
0x20), removeItems' take (1), InventoryTxInit's last copies (setup knowledge 0xC0 → tx 0xD8, setup source 0xCC → tx 0xE4).

**Run [rt]:** lab `dev32-itemsreceived-s1` (server 27054986, one lab bot; docs/kiln/services/items.md "Lab results: items
received"): the game's loot-all of a chest into the bot, a plain `Items.Move`, a move armed as a pickup (plain and gear) and
gives, 34 PASS: an armed move's commit sent "ItemPickupEvent receiver 16 source 2372141516 item 2b0cf1d5 x5 slot 2026:0", a
plain one none. **Not shown:** the client side of the popup (a joined player's game shows "+N" for a PickupEvent its server
sent, as for any pickup: not seen without a client); a walk-over pickup by a bot (it does not move).

**A stack thrown away (1.0.0, op kind 6) [dis].** `destroyItemStack(Result* out, tx, slot)` (server 27410843 `0x1b5a20`, client
27410447 `0x418040`; server 26430253 `0x1b27a0`) empties the cell at once (count and item entity 0) and queues op kind 6 with
**amount 0**. Its callers: a player's transfer with the Destroy amount, the gem forge's recycling, a few item uses, and the
migration of old water pouches. Every other op carries its amount, so the commit alone tells what came and went, except here:
who wants the count reads the cell before this call. Kiln's `items.contents` hooks it (before, observe only) at the first
listener and matches the count by transaction, op number, slot and item. The append at client `0x418120` / server
`0x1b5b00` writes kind 6 into the next op before clearing the slot. The other kinds: 0 put new, 1 take, 2 and 3 water, 4 take for a
move, 5 put moved, 7 select equipment. Captures: `items/InventoryDestroyStack` and the kind it queues (feature `items.contents`).

## 26. The slot transfer between two slots of one owner: move, merge, swap (dev.32 lane items-slot-move; server 26430253 `f0d824be…`) **[dis]**

Static reading with capstone of read-only copies of the exes (no game, server or save was run); what `Items.MoveWithin` /
`KILN_ITEMS_MOVE_WITHIN` (native/services/items/slotmove_logic.h) rest on. The slot transfer was compared instruction by
instruction, addresses masked, on server 27054986 (`0x1b7790`) and client 27063612 (`0x419b60`): the same 289 instructions.
Scratch listings: out/items-slot-move/re/ of the dev.32 wave.

**A player's drag inside an inventory is the slot transfer and nothing else.** The `inventoryTransferAction` handler
(`0x19ea0f..0x19f35e`, section 13) with a target slot (`+0x1c` / `+0x20` set) and no transfer flags builds a transaction
(setup flags 4, or 5 for a player target, `| 2`), then calls `items/SlotTransfer` (`0x19f077`) with `dst` the target slot,
`src` the source slot and the mode from the action's type (One → 2, Half → 1, otherwise 0), or for CustomAmount
`0x1b4950(out, tx, dst, src, u16 amount)` (`0x19f066`); commit on error 0 (`0x1af860`), rollback otherwise (`0x1b8310`).
Nothing in that branch looks at pages, equipment or the action bar: the client UI is the only filter. One owner or two
owners: the same call.

**`items/SlotTransfer (out, tx, dst, src, mode)` (`0x1b4550`), all paths:**
- `dst == src` (entity and index byte): ok, value 0, nothing queued.
- Both cells looked up (`0x1b55b0`, error 0x1f); one remap pair `{src, dst}` pushed on `tx+0x6918` (`0x1b9ac0`, 128
  pairs, no allocator to grow with: error 0x27 when full, section 31).
- **Same item id and same item entity** (`[src] == [dst]`, `[src+8] == [dst+8]`: two plain stacks of one item) → merge:
  the source's count (`0x93a570`: 1 for a stack with an item entity), the destination's room (`0x1b6860`: `maxStack(+0x14) -
  count`, 0 for an item with HasPIDE, the max stack for an empty cell); n = min(count, room), mode 1 → also at most count / 2,
  mode 2 → at most 1. n = 0: the remap pair is popped and the call returns ok, value 0 (a full destination: nothing). Else
  takeItems (`0x1b9460`, op 4) n from the source and putItems (`0x1b7100`, op 5) n into the destination: value n. **A
  partial merge is the game's own behaviour.**
- Otherwise (another item, or gear: two item entities never compare equal): mode 1 or 2 with both cells holding something
  → error 0x15 before anything is taken (the custom amount `0x1b4950` likewise, error 0x1d). Mode 0, or an empty cell:
  takeFromSlot (`0x1b9620`) the source by the mode → S; an empty destination → putItems(dst, S), value S.count; an occupied
  one → S must have emptied its cell (takeItems' result byte `+0x14`, set when the whole stack was taken), takeFromSlot the
  destination whole → D, putItems(src, D), putItems(dst, S): **a swap**, value S.count + D.count.
- takeItems queues op 4 with the item entity (`op+0x20`, for an item with HasPIDE) and clears the cell; putItems writes the
  stack and queues op 5; the commit rewrites the item entity's `containedInSlotId` / `OwnerRelationship` (section 13). No
  path destroys an item entity or makes one. A failed call after a take leaves its ops and remap pair queued: the caller
  rolls back (the game's handler does; so does kiln.items).

**What kiln.items does with it** (`run_move_within_impl`, engine.cpp): one mode-0 call for a whole stack (move into an empty
cell, merge, swap); part of a stack (into an empty cell or onto the same item) is one call of the custom-amount sibling,
or mode 2 once per item on a build without it (section 31); part of a stack onto another item is refused before the
transfer, as the game errors. It never names a cell a SlotSelection names (the
commit's selection pass, section 24, re-points a selection only along the transfer, and a swap with such a cell is the
case that goes wrong there), nor an equipment, customization or unknown page of a person; the action bar only when the
caller allows it. Before the commit it reads the owner's pages again and rolls back anything but the planned result.

**Not shown:** a run in the game (no lab); the client's view of a server-side swap while the player's inventory window is
open (the game's drag is predicted on the client, a server move is replicated).

## 27. A storage-selected arrow or spell has no charge time on the player's game (GitHub #186, 0.2.0-dev.32.37; client 27234833 `598f0973…`, server 27235125 `41bef056…`) **[dis] [lab]**

Static reads with capstone of the read-only copies in sfi/out/binaries; scripts and notes in
`/mnt/Dongus/kiln-wave/dev32/out/fix-inplace-186/`. RVAs are client 27234833 unless named.

**Where the charge comes from.** `server_player_ranged_weapon` (update `0x2eefc0`, server world and prediction) calls the
cast builder `speed/BowParams` (`0x47cab0`, call at `0x2ef160`) with its row. The builder takes both items from the
player's `RangedWeapon` component (row +0x138): `triggerWeaponInstance.itemId` (+0x5c) and
`triggerAmmunitionInstance.itemId` (+0x70), each through `ItemRegistryFind` (`0xeb52f0`). It zeroes its 32-byte
`WeaponParameters` first and, when the **ammunition's** lookup returns null (`0x47cd01 je 0x47cf7f`), returns them with
only the weapon type set: charge 0 and fire 0, also for a bow whose own draw is 0.6 or 1.0 s. With both items it reads
their `0x579b2657` / `0x41a7d373` configs (`ItemTime` `0x47bb30`) and returns `max(weapon, ammo) × mod`
(ranged.md, magic-melee.md of attr-research).

**Where the ammunition comes from.** The trigger start (`0x47d120`) writes `RangedWeapon.triggerAmmunitionInstance`
(`movups [rsi+0x68]`, `[rsi+0x78]`, at `0x47d88d`, `0x47d98f`, `0x47db2c`, …) from `0x47b610(out, row, weapon item)`:
the weapon's `ammunitionType` (+0xcd) picks slot 14 (Arrow) or 15 (Spell), then `items/EquippedInstance`
(`0x389d60(out, u8 slot, SlotSelection*, Inventory accessor, ItemState accessor, row context)`) answers. It reads the
selected cell (`0xeb0ac0`: `[SlotSelection + 8 × slot]`), splits it into page entity and index (`0xebe990`), reads that
page's `Inventory` **by entity** through the accessor (`0x9b9880` → `0x9b9920`: the storage's entity map, then the
archetype's component bit) and fills `ItemInstanceInfo` {slotId +0, itemId +8, pide +0xc, stateMask +0x10}. No
`InventorySetup` walk anywhere on this path (`0xea9140` / `EquipInPlaceOwned` `0x41c3a0` are not reached from
`0x47d120` or `0x47cab0` within three calls). A page the calling world does not hold leaves the answer all zero.

**Why only the player's game.** In the server world a Kiln storage page is a live entity with an `Inventory`, so the
server resolves a storage cell like a backpack cell: it fires, and it debits the selected cell (docs/re/player-storage.md
R4). The player's own game (its client and prediction worlds, a hosting game's too) holds only the entities the server
replicates to it. A storage page is linked from no `InventorySetup` of the player (on purpose: the game neither draws it
nor saves it with the character). Kiln's own client copy (`kiln:storage`) exists because a joined game cannot read the
pages. There, `EquippedInstance` answers item 0 for a storage-selected arrow or spell, and the prediction casts with no
charge or draw time, as reported. **[lab]** (lab `dev32-inplace186`, server 26430253, one lab bot, kiln.repl.net
`peer_entities`): every page linked from the bot's `InventorySetup` (2023-2030) and the player entity are in the bot's
client-channel state map, 2779 entities in all. The storage half of that lab did not run: a lab bot's player storage
stays `Waiting` (no join witness for a bot's uploaded character), so whether an unlinked page is relevant to its owner
was not observed. The fix below does not depend on it: it acts only when the world's own lookup found nothing.

**The fix.** The server sends the owner's game the cells its equipment slots 12, 14, 15 and 16 select in its own
storages, with the item there (`kiln:storage` message 4; a hosting game's own player in-process). kiln.items.client
(`storage_ammo.cpp`) places an after-hook on `items/EquippedInstance` (feature `items.storage.ammo_lookup`, sigdb
`server.d/storage-ammo-lookup.json`, the prologue and the +0x74 lookup call on all nine pinned builds, each matching
once) and fills an answer only when: the game's own answer has cell, item and pide 0 (the calling world holds no such
page), the slot is 12, 14, 15 or 16, and the calling world's `SlotSelection` names exactly the announced cell of that
slot (page and index). It writes the cell (the selection's 8 bytes, as the game copies them) and the item; pide stays 0
and the state stays the game's. A world that holds the page answers itself and is never touched: the lookup
(`0x389e90`) writes the cell whenever it finds the page's `Inventory`, also for an empty cell (item 0 from the
default at `0x155c408`), so a hosting game's server world whose stack was just used up is not given the announced
item back (same shape of `0x389e90` on all nine builds).

**What the filled answer feeds (review, static).** The cast builder `0x47cab0` reads only the two item ids (+0x5c,
+0x70) and the player's own attribute components (`0x47a340`), never the ammunition's pide: an eternal spell's perks
reach the charge only as the player's attributes, which the server replicates. The trigger start passes the 20 bytes to
`0x47a380` (it reads the weapon's pide, not the ammunition's) and copies them into `RangedWeapon`; every read of an
item entity seen on these paths goes through the world's entity map (`0x9b9880` → `0x9b9920`), which answers null for an
entity it does not hold, 0 included, and its callers test that (the lookup itself does at `0x389f5d`). pide 0 is also
what every plain stack of these slots has. State: after the lookup, `EquippedInstance` sets or clears bit 0 of the state
for slots 12 and 13 from `SlotSelection.cspItemIsBrokenHelper` (+0xc4, bits 0x20000 / 0x10000) when `[context]+0xa1 == 1`;
the fill keeps it. `ImpactItemConfig` and `ItemImpact` carry the ammunition's `ItemInstanceInfo` and perk entities: a
projectile the player's game predicts from a filled answer has no perk entities, the server's own impact does.

**Not shown:** a run in a real client (no lab client); the HUD's own use of the same lookup for a storage-selected
item (it now sees the item too: 64 call sites read `EquippedInstance`, of which only the ranged trigger path above was
read); an eternal spell's instance on the player's game (pide 0 there: the game reads it as a plain stack of the same
item; the server holds the instance and its perks).

## 28. Per-instance perk effects (0.2.0-dev.32.38, dedicated servers; hosted worlds on all six clients since 0.2.0-dev.33.4) **[dis] [fixture]**

The item entity's `PerkContainerNew` only counts available and unlocked slots. The five IDs come
from shared `ItemInfo.perkIds` at +0x658 on 26404334 / 26430253 and +0x65c on the later builds.
Editing that array would affect every item of that type. Instead, the server can select one ID for
just one item and slot at each consumer. Each lookup still uses the game's own world `PerkRegistry`,
including entries from Kiln's PerkBlock clones.

| Dedicated build | Armour lookup call | Damage lookup call | Equipped cache comparison | PerkRegistryFind |
|---|---|---|---|---|
| 26404334 | 0x142a46 | 0x192359 | 0x1455ce | 0x93f8f0 |
| 26430253 | 0x142a46 | 0x192359 | 0x1455ce | 0x93f8e0 |
| 27054986 | 0x145336 | 0x195569 | 0x147eae | 0x950c00 |
| 27094742 | 0x145336 | 0x195569 | 0x147eae | 0x951190 |
| 27235125 | 0x145326 | 0x195559 | 0x147e9e | 0x951020 |

A hosted world runs the same server-world code inside the game client (`enshrouded.exe`), so the client builds carry the same
three consumers and the registry call. `server.d/perk-slots.json` is shared with the client unchanged and matches each build
once; the build records qualify `items.gear.perks` on each (static):

| Client build | Armour lookup call | Damage lookup call | Equipped cache comparison | PerkRegistryFind | `PerkSlots.ids` |
|---|---|---|---|---|---|
| 26404966 | 0x3833c6 | 0x3f0fd9 | 0x3861de | 0xe985c0 | 0x658 |
| 26430625 | 0x3834a6 | 0x3f10b9 | 0x3862be | 0xe986a0 | 0x658 |
| 27054636 | 0x387c26 | 0x3f6229 | 0x38aa3e | 0xeb80a0 | 0x65c |
| 27063612 | 0x387c26 | 0x3f6229 | 0x38aa3e | 0xeb8b80 | 0x65c |
| 27093864 | 0x387d56 | 0x3f6359 | 0x38ab6e | 0xeb9210 | 0x65c |
| 27234833 | 0x387e46 | 0x3f64b9 | 0x38ac5e | 0xeb9540 | 0x65c |

Before 0.2.0-dev.33.4 only 27234833's record qualified the feature. The core answers `qualified/items.gear.perks` from the
running exe's own record or from the definition's `qualification.builds` (the five dedicated servers above); an exe in neither
is "measured on game builds ... only", `perks_resolve` leaves the feature off, and every `perk_slots_write` answers
`KILN_ERR_UNAVAILABLE` (native/core/src/sigdb.cpp `qualified`, native/services/items/perks.cpp `perks_resolve`). So the
other five clients refused `Items.SetPerk` in a hosted world while the dedicated servers took it. The client and server
exes differ, so the sites' call targets and the registry call are each resolved on their own exe; the checks (three call
targets agree, the loop shapes, the item and cache offsets) are the same ones.

In a hosted world the game also runs a client world with its own PerkRegistry in the same process. The three links steer
only a call whose registry is the server world's, so the host's client world keeps the type's perks; the host's tooltip
shows the copy through `ui.tooltip.perks` from the synced overrides, as a joined player's does.

The following RVAs refer to server 26430253.

* Inside `items/ArmorSlot`, the type and entity are at rsp+0x68 and rsp+0x6c. At 0x142a46
  RBX indexes the slot. The loop ends at the unlocked count in RBP. At 0x192359 the used
  item's type and entity are at R15+8 and R15+12. RBX again indexes the slot and the loop
  at 0x1923e8 reads the unlocked count each iteration. Both sites set ECX immediately before
  the call. The server replaces only ECX for a selected slot. The lookup returns null for ID zero.
* At 0x145f3d the equipment job reads the container for the entity at R15+12. It passes that
  same item record in R8 to 0x145570, where R13 retains it. The loop starts with R14 = 0,
  loads ESI from the container's unlocked count at +1 and the type's perk ID into EBX,
  then compares R14 with RSI at 0x1455ce. Steering EBX here also changes the comparison
  with the cached ID at RDI+0x14. The game removes a previous impact via 0x142b50, remembers
  the new ID, and looks it up at 0x14561c. The impact receives the selected ID at 0x14578d.
  The later lookup at 0x1921ce already consumes that recorded ID.
* A zero EBX alone would jump past removal at 0x1455d5. For an explicit empty slot the
  server also sets RSI to R14 for that iteration, taking the ordinary locked-slot cleanup
  branch. Clearing to an empty type default retains this cleanup until the instance expires.
  The loop at 0x14591e advances the index and reloads ESI before the next comparison.
  No path changes the actual container, gear state flags, level, rarity or shared defaults.
* The dedicated world, stamp, entity and type must match. World closure or a stamp epoch
  change discards the table. Mask bits select overrides independently. Clearing a bit lets
  the game's current default through. Dormant slots stay dormant. The feature requires
  verified `items.gear.perks` qualification and successful installation of all three links.
  The server checks each nonzero selected ID in the live registry before publishing a row.

### Native contract

`KilnItemsApi` stays at v9. The 408-byte prefix through `read_marked` is unchanged.
Check that `header.size` is at least 424 and both pointers are present before calling
`perk_slots_read` at byte 408 or `perk_slots_write` at byte 416. Both use the server tick
thread. Set `KilnItemsPerkSlots.size` to the buffer size on entry. Its 40-byte prefix
contains five 32-bit fields (`size`, `entity`, `stamp`, `item`, `mask`) followed by five
32-bit perk IDs at byte 20.

Read returns the effective IDs for all five slots, including locked ones. Write replaces
the complete selection for that stamped item. To change one slot, read first and keep
the other bits and IDs. Set bit `i` with ID zero to suppress slot `i`, or clear that bit
to inherit its current type default. A zero mask clears every override. Item data keeps
the names across saves and reapplies them to newly stamped instances.

`perk_slots_write(0, nullptr)` checks the verified server build, the reflected gear layout,
stamp tracking, the world's perk, item and attribute registries, and checked hook support.
It installs nothing. The first write with a nonzero mask must also install all three links.
If that fails, Kiln revokes partial links and refuses further writes for that world. Reads
can still return the defaults. After validation the writer checks the world, registry and
stamp again before publishing. Each consumer checks the row's type, registry, stamp and
stamp epoch before using its ID.

| Result | Meaning |
|---|---|
| `KILN_ERR_INVALID_ARGUMENT` | Short buffer, missing identity field, mask outside bits 0–4 or unknown selected nonzero ID |
| `KILN_ERR_NOT_FOUND` | Stale stamp, different item type or missing gear or perk container |
| `KILN_ERR_UNAVAILABLE` | Missing build qualification, world, registry, reader or required hook support, or inconsistent counts |
| `KILN_ERR_WRONG_THREAD` | Call outside the tick thread |

`native/services/items/tests/perk_slots_sigdb_test.py` checks the five dedicated server executables and the six client
executables (`--require-all` fails when one is not archived) and accepts `KILN_FPTOOL` for the hook contracts;
`tools/sigport/tests/test_hosted_perks.py` checks that every client record lists, qualifies and addresses the same sites. `perk_slots_test.cpp` exercises the production
handlers with synthetic frames, stamps and a registry. Those checks do not measure a live
character's stats. A vanilla client continues to render its local item descriptions.

### The client's rows (0.2.0-dev.33.3)

The client has no per-copy ids either: its item detail reads the type's `ItemInfo.perkIds` in two walks (the
enhancement rows and the damage shares). On a Kiln client, `ui.tooltip.perks` points both walks at the copy's own ids for
the one detail view of a copy the UI has proven, from the overrides Kiln.Blocks syncs (`kiln-gear:perk-overrides`); a
register, no game memory. Sites, registers and the six clients' addresses: docs/re/game-ui.md "Tooltip perk rows".

## 29. Values on one copy's existing enhancement rows **[dis] [fixture]**

Pinned server 27235125 and client 27234833 use a perk ID as both a selection and an equipment cache key.
The enhancement component has counts, with no per-copy array of amounts. Section 28 covers finding the exact copy.
Rechecking the instructions on this pair gave the following decision points.

| Site | Read that matters |
| --- | --- |
| Server `0x147e9e`, hosted client `0x38ac5e` | After loading the ID into EBX, compare the slot with the unlocked count. The server compares the ID with the cached `[rdi+0x14]` at `0x147ea7`, stops the old follower through `0x145430`, stores the new ID at `0x147ed2` and looks it up at `0x147eec`. Rewriting the same ID's configs would leave the running follower alone. |
| Server `0x145326` and `0x195559` | The armour and damage walks both call `0x951020` with the selected ID before reading the distribution. The existing slot hooks supply that ID for a proven copy. |
| Client `0xb25128` | The enhancement walk saves the array pointer in `[rbp-0x80]`. Its row keeps the ID at +0x10 and the resolved perk at +0x18, which supplies the game's own label, icon and UI values. |
| Client `0xdbc9e2` | Load ECX and call `0xeb9540` to read damage shares. The compare path at `0xd72d05` calls `0xb219a0`, which reaches that walk through `0xb22030`. Only the occurrence matched to the displayed copy takes the override. See [the two detail walks](game-ui.md#tooltip-perk-rows) for the other record. |

### Roll identity, application and lifetime

A distinct ID per **unique** game perk, target and float value lets the existing server readers and both client walks
agree. In the pinned archives each side has 372 perks. Of those, 224 have a whole-number row, 132 a percentage,
one a millisecond duration and 15 a damage or armour distribution with no UI config. For
`Perk_Recharge_Mana_T6` the one numeric config is `impactValues.0x0a0c87e7`. Its loca tag
`69a2d5c8-263c-4dbc-9183-e75c034ff2f4` hashes to 3808378345 in game byte order, the matching signed row.
The attribute reference stays untouched. For `Perk_Damage_Ice` the active path is
`damageModifier.distribution.magicalIceDamage`, initially 0.1. A value of 0.2 replaces that share.

The source GUID, a fingerprint of path, units and label, and the exact single-precision bits form a canonical
`kiln-gear:pv1-…` name. The ordinary block GUID derivation makes a deterministic variant. The content service
copies the original perk resource and applies one field, including its existing paired UI row where applicable.
The stamp, slot, effective config and UI readback must succeed. The slot keeper owns saving, nearby sync and
rollback. A refused item write can leave an unused registered variant, reusable by the next equal roll.
Variants use the normal perk registry and its room and join checks. A loaded world's inert placeholder can
be reclaimed by the same GUID, base and name. The restore pass checks the source shape again before using
a saved choice. A client waiting for clone sync retries the definition while retaining the fallback line.

## 30. Numeric configs, equipment bonuses and base buffs on one copy **[dis] [data] [fixture]**

These addresses are RVAs for Hotfix 9, dedicated server 27410843 and hosted client 27410447. The two
`item-configs.json` definitions and `native/services/items/tests/item_configs_sigdb_test.py` cover the earlier
builds too. The test checks the executable hashes, resolved fields, hook sites, lookup prologue and register
contracts. That covers six server and seven client images. It does not establish live effect timing.

### Where a copy survives

- On the server, the producer at `0x19aef9` fills the used item and ammunition `ItemInstanceInfo` records.
  The item ID and persistent item entity (PIDE) are at +8 and +12. The second entry is 40 bytes later.
  The buff path near `0x19add4` can retain the item ID but drop the PIDE.
- The initializer at `0x194e60` applies the item's impact values at `0x194f18`, then block and scaled cost
  setup, then ammunition at `0x195110`. At `0x19511e` (`0x3f602e` hosted), R13 still identifies those sources,
  RBX is the initialization context and RSI is the program variable array. This is before entity variables
  and later perk work. Require the captured server ImpactSystem, the same world epoch and the live stamp
  and type for each source. Use the game's lookup at `0x9a5240` (`0x126bd10` hosted) with the impact ID.
  An override changes the initialized instance only. A matching ammunition override runs last.
- The simple config worker at `0x99ea40` walks 24-byte descriptors. ID, type hash and data offset are at
  +4, +8 and +14. The instance owns a pointer and byte count at +24 and +32. The numeric kinds here are
  Sint32, Uint32, Float, Bool and signed 64-bit nanosecond Time. The managed API sends seconds for Time.
  The worker checks the shared ImpactVariable descriptor's size at +12 against the bound type and
  verifies the extent in the data buffer before writing. A flat value unlinks only matching scaled
  entries from the four 32-byte records at +0x168 (ID +12, count at +0x1e8, see `0x99e0b3`).
  Overriding an absent ID does not add a variable to a program or start another program.
- The equipped slot check at `0x1483bf` (`0x38b12f` hosted) compares the current and desired PIDE after
  the preceding identity checks. A changed revision steers that comparison into the normal mismatch
  branch at `0x1483ea`. The game retires the slot's active impact (+20) and owns the replacement.
  Initialization records the revision by impact entity and stamped source. A replacement pending its
  first initialization must not keep restarting. A confirmed slot keeps its revision on the copy even
  when transient uses fill the impact cache. Clearing the last choice also changes the revision.
  A replaced server ImpactSystem, PerkRegistry or ItemRegistry invalidates the cached map before a
  restore read can mistake old choices for live effects.
  Perk IDs and their independent consumers in sections 28 and 29 remain intact.

### What identifies a buff

The call path at `0x76d9f..0x76db1` copies the full source record to +8 in the application context before the
buff calls at `0x7713c` and `0x77284`. Check R12+0xc8 against the server ItemRegistry and use the source at
R12+16/+20. After the game chooses its base duration from template, explicit input and config, the value at
`0x16106f` is RDI. The hosted counterpart at `0x3b856d` uses [RSP+0x58]. Config `0xbee6d4a9` can replace
that value for this application only. At `0x162441` (`0x3b98f1` hosted), EBX identifies the new buff
entity. Save a snapshot for that entity. The first initializer for the owner consumes the snapshot.
Applying it requires the same item ID and a still-live source stamp. If the initializer retained a PIDE,
it must identify the same copy. A reroll between spawn and initialization leaves that snapshot intact.
Even a spawn without overrides discards a previous association for the same entity. This cannot edit
an already running timer or infer which unit of a stack was used.

The server data includes 2,044 Float, 1,535 Sint32, 855 Uint32, 91 Bool and 55 Time configs on HasPIDE
items. Three HasPIDE records also have an applied buff. The refillable water pouch supplies stamina
(`0x6fcbc14e`, 5), regeneration (`0xa22ca171`, 10) and duration (900 s). Its labels differ from the
equipment labels for the same attributes. Replaying the pouch on both Hotfix 9 archives paired the
three configs with labels 1120266539, 3333943387 and 2259115527 respectively. The same replay found
matching numeric targets on all 372 perk definitions on both sides. Most food has no independently stamped item.

### What reaches a client row

The call at `0xc1d34c` builds the StatsModel at [RBP+0x810]. At `0xc1d351` RAX holds the result and
R15 the ItemInfo. The first qword of the model must point at this ItemDetail's record. The same stack
model is the input of the compact and full stats draws at `0xc1d8f1` and `0xc1dc2e`, and is passed in
RDX to `0xc5cb30` at `0xc1e884`. That last call alone cannot identify a second comparison item.
A separately entered ItemDetail must prove its own copy through the current slot capture. The client
also checks the synced entity's current immutable snapshot and item type before returning rows.

The item and buff builders (`0xd72d40`, `0xd42510`) and push/evaluate pair (`0xd85fe0`, `0xd5cd50`)
use 40-byte ImpactUiValue rows. The two arrays at +40/+720 have inline storage at +80/+760 and capacity
16 each. The game deduplicates by label. Reject ambiguous source tags even if only one config changed.
The buff builder calls the evaluator at `0xd425df` before storing the value. The two world-adjusted
labels at `0xd5cdcd` and `0xd5ce2d` keep those evaluated values. Ordinary rows evaluate later at draw.
Update only a unique unscaled row of the expected format or add
a known equipment row to free inline space. Both draw paths test the has-stats byte at +8
(`0xc1d8d4`, `0xc1dc10`). Adding the first row sets it only after the count is committed.
Never follow a relocated array. Duration is special, as at
`0xd730e5` the game converts milliseconds to nanoseconds at +0x7e0. A shield's block and parry use
level-dependent calculations at `0xd72f02` and `0xd72fa2`. The comparison operands are computed totals.
Leave primary and secondary comparison labels alone even if a flat row shares the label. An ordinary
block or parry row outside that calculation can still be updated in place. The fallback is suppressed
only for the exact label and value written in this occurrence. It groups any remaining values within
the line writer's remaining capacity.

The fixtures exercise registration, identity, stale copies, restoration, generic values, buff reuse and
row selection. Live effect changes while worn, the actual buff spawn-to-initializer sequence, visible
compare totals, reconnects and late join remain unobserved.

## 31. Part of a stack: the custom-amount transfer, and a transaction's 128 transfers (kiln#415; server 26430253 `f0d824be…`) **[dis] [fixture]**

Static reading with capstone of read-only copies of the exes (no game, server or save was run).

**Why a part move stopped at 128.** Each slot transfer call pushes one remap pair `{src, dst}` on `tx+0x6918` (section
26). The transaction's constructor gives that array inline room for 128 pairs (data `+0x6918`, count `+0x6920`, capacity
`+0x6928` = 0x80, grow `+0x6930`, allocator `+0x6938` = 0), and without an allocator it cannot grow: the push (`0x1b9ac0`)
fails and the transfer returns error 0x27 before anything is taken. The capacity is the same on the eleven archived builds
(servers 26430253 to 27410843, clients 26430625 to 27410447). kiln.items moved part of a stack with one mode-2 call per
item, so the 129th failed: `Move` said "only 128 of 610 fit", a checked move into a named slot "the named slot has room
for 128 of the 610", a move within one owner "error 0x27". The operation array (`+0xF0`, 512 entries, two per call) would
have been the next limit.

**`items/SlotTransferAmount (out, tx, dst, src, u16 amount)`** (server `0x1b4950`, client 26430625 `0x414db0`; other
builds in sigdb/builds) is what the game's drag with a chosen amount calls (section 26). All paths:
- `dst == src`: ok, value 0, nothing queued.
- Either cell not found (`0x1b55b0`): error 0x1f.
- The remap pair is pushed (error 0x27 as above) before every later check.
- Another item id or item entity, and the destination not empty (`0x94a060`: item 0, count 0 or an unknown item is
  empty): error 0x1d. The pair stays queued (the caller rolls back).
- n = min(amount, room, the source's count): the room is the ItemInfo's maxStack(+0x14) for an empty destination, else
  `0x1b5ba0` → `0x1b6860` (maxStack - count, unsigned and unclamped; 0 for HasPIDE); the count is `0x93a570`'s.
- takeItems(n) from the source, then putItems(n) into the destination. A put that fails or leaves a remainder: error 0x15,
  after the take. putItems refuses for: no ItemInfo or slot 0; an item with its own inventory put into itself (ItemInfo flag
  4, `0x1b6ef0`: a bag); the write lookup of the cell failing (`0x1b61c0`, the lookup that just found it to read); another
  item, HasPIDE or no room in the destination (checked before the take); a full operation array (512). It looks at no
  equipment rule, allow list or action bar. With a plain item, a cell with room and an amount that fits, only the full
  array is left.
- **An item with HasPIDE (ItemInfo flag 2) is written with count 1, whatever n was, and the call reports success:** the
  rest is gone. Never call it for such an item with more than one.
- Success: error 0 and **value 0**, unlike SlotTransfer: the caller counts from the inventory.
- It does not stop at n = 0 (no pair popped, no early return): it queues operations of 0, and into an empty cell writes the
  item id with count 0. Never call it with 0, or for a cell with no room. The amount is a u16 (65536 reads as 0).

Against mode 2 once per item: the same takeItems and putItems underneath (into an empty cell too: takeFromSlot
`0x1b9620` → takeItems); the commit's selection pass (`0x1af860`) walks all remap pairs and a repeated pair changes
nothing, and items-received sums the operations' amounts. So n mode-2 calls do nothing that one amount call does not,
apart from 2n operations and n pairs. A native hook on items/SlotTransfer does not see a part move made through the amount
function (both registry rows are call-only, so no mod hooks either through the registry).

**What kiln.items does** (engine.cpp): part of a stack is one amount call per destination slot (`move_stack_impl` asks for
min(what is left, the slot's room) and counts from the source slot; `run_move_within_impl` makes one call and
`within::verify` counts from the pages). A whole stack stays one mode-0 call. Gear (HasPIDE or an item entity) and an item
with a max stack of 0 keep the mode-2 loop (`part_by_amount`). On a build where the symbol is not found that loop stays for
every item, and at its limit the result says that one call can move at most 128 items of part of a stack: `PARTIAL` for a
move and for a checked move that names no slot (what moved is kept), `REFUSED` for a checked move into a named slot and a
move within one owner (rolled back). One transaction still takes 128 transfers, that is 128 destination slots by the
amount call. A transfer handler's `move` runs in the game's own transaction, which kiln.items does not roll back; it takes
one of that transaction's pairs per destination slot, where the loop took one per item.

**The game's own bulk moves** **[dis]** (one transaction each; kiln.items does not change them):
- QuickStack (`0x1b3830`) calls the slot transfer once per source and destination stack it pairs. At the 129th it ends with
  that error (`0x1b3bbe` → `0x1b3f38`) and the whole transaction is rolled back: kiln.items says `REFUSED`, nothing moved.
- MoveAll (`0x1b3fb0`) goes over the source twice. The first pass tops up started stacks with the slot transfer and ignores
  its errors, 0x27 included. The second (`0x1b434e`) takes each stack that is left with takeItems and places it with
  `0x1b4d10` → `0x1b72e0` / putItems, which uses no remap pair; what does not fit goes back into its slot. So stacks past
  the 128th transfer are not left behind. Its limit is the operation array, two operations per stack at least (error 0x27,
  the whole move rolls back, `REFUSED`): out of reach for one InventorySetup, whose 16 pages hold 128 stacks.

**Not shown:** a run in the game (no lab).

## 32. When a looted thing is done, and the Trash of a piece (client 27410447, server 27410843 `8fbc801b…`) **[dis]**

The four programs below have the same code on both sides; addresses are the server's.

- **`immediate_loot_action`** (`0x1a84b0`, `items/LootAction`) has two ways. The request must name the offer and the guest the
  host let in last, unless it bypasses the check.
  - The host has an `Inventory`: for each of its 8 stacks with an item id, one transaction moves the stack by its slot
    (entity and index). It writes nothing that says the host is done. The pointer from `items/LootSourceInventory` is used
    for the item ids only.
  - It has none (plants): the stacks of `DefaultInventory` go into the bags in **one** transaction, all or nothing. If
    `DestroyOnLoot.isActive`, it sets `shouldDestroy` and adds `DestroyOnLootActivated`. It does **not** look whether
    `shouldDestroy` is set already: two requests for one plant give the yield twice.
- **`items/InventoryCommit`** (`0x1b2ae0`) sets `InventoryEmptyState.isEmpty` of every inventory the transaction touched
  from the count of its filled stacks.
- **`destroy_inventory_on_loot`** (`0x1a7de0`), for hosts with an initialized `InventorySetup` and an active `DestroyOnLoot`:
  `shouldDestroy = isEmpty`, and if set `DestroyOnLootActivated`.
- **`destroy_loot_container`** (`0x1a7f50`) gives a host that is done its despawn time. It checks neither flag itself, so its
  query must ask for `DestroyOnLootActivated` (inferred, the query was not read).
  **`remove_interaction_on_empty_inventory`** (`0xaa990`) takes the offer away while `isEmpty`.

So a stack that stays in the host's own `Inventory`, whatever a loot action was shown, keeps the host as full bags do.

**Trash** (`inventory_actions` `0x1a8db0`, item action type 2, call at `0x1a95e3` to `0x1a47d0`): one transaction takes the
piece out, adds what comes out and commits, or rolls back; all before `inventory_actions` returns.

## 33. What a refused slot transfer does, and the game's storage upgrade (client 27410447, server 27410843 `8fbc801b…`) **[dis] [fixture]**

Addresses are the server's unless they say client.

**The slot transfer** (`0x1b77d0`) and its amount form (`0x1b7bd0`) answer 12 bytes: an error byte and how many moved.
- Mode 0 (whole) onto **another** item changes the two stacks over: the destination's stack lands in the source slot. So a swap puts
  an item into each of the two inventories, and both have to be asked. The stack key compares both the item id and its
  item entity (`0x1b78aa` and `0x1b78b7`), so two swords of the same kind can swap. Mode 1 (half) and 2 (one) onto another item are an error.
- Its amount form has three calls, at `0x147db6`, `0x14aba1` and `0x1a2328`. A nonzero error sends them to rollback at
  `0x147dfc`, `0x14abb9` and `0x1a2352`. The first skips its follow-up event too.
- The other form's callers: the transfer request's handler (`0x1a1ac0`), equip (`0x1b80f0`), unequip (`0x1bcdf0`), to the action bar or backpack
  (`0x1b6670`), a program not identified (`0x7cce0`), quick stack (`0x1b6ab0`) and move all (`0x1b7230`). The first five look at the
  error byte and take the **whole transaction** back on any error; equip and unequip answer `0x11` themselves. So a refusal there has to
  be an error. "No error, nothing moved" would let equip point its slot at an item that never left the chest.
- Kiln hides refused stacks before quick stack and move all. If a refusal still reaches the transfer, **quick stack must
  see an error**. On success it looks for another matching stack and a slot with room and can choose the unchanged pair
  again (`0x1b6e32`, back edges `0x1b6ef2`, `0x1b6fd0`, `0x1b704e`). An error exits at `0x1b71b8`. The direct request
  rolls back at `0x1a2597` and area deposit propagates the error at `0x1b6335` to rollback at `0x89dfa`. Only move all gets "nothing moved".
  It advances the slot and page at `0x1b7557` and `0x1b7571` regardless of the count.
- `InventoryAddItems` (`0x1b51e0`) has 23 callers; not all were followed. A cancelled recipe's refund goes into the station's own
  inventory. No player's request was found that adds into a plain container that way.

**The area deposit** (`0x1b5cf0`, client `0x418310`) reads two things of each listed container: its kind's `InventoryCraftingStock`
byte (call `0x1b617f`, client `0x41879f`) and the entity's `DynamicInventoryCraftingStock` (call `0x1b619b`, client `0x4187bb`).
Neither is checked for null. Kiln answers both for a placed container with a setting of its own, or neither.

**The storage upgrade** is part of `inventory_actions` (`0x1a8db0`, client `0x409c70`). Its places:
- **The request** names the container (`PlayerInput+0x10c`), the target template (+4 from there) and the recipe (+0x14). The server
  compares neither with the container's template. The check for the edit right, `test bl,bl` at `0x1aa56e` (client `0x40b42e`), is before the
  recipe is looked up; its way out (`0x1ab2ee`) marks the request as done, and nothing is paid. Kiln's check sets `bl` to 0 there.
  The two buttons share a reservation by container on the server. It starts here, before the price is taken, and expires
  on a failed payment or the next step. Otherwise a replacement could take away the entity whose stock setting was just paid for.
- **The payment** goes into the transaction in the frame (`+0xe790`); `test dil,dil` at `0x1aa86c` (client `0x40b72c`) asks whether it did,
  and its way out (`0x1aad4a`) rolls the transaction back. For crafting stock Kiln takes that path and substitutes a commit for
  that rollback only. Both exits share the array cleanup at `0x1aad56` and acknowledge the input version at `0x1ab37e`.
- **Never roll back a committed transaction.** Commit clears the context at `0x1b3bd8` and the operation count at `0x1b3bf8`.
  Even with zero operations rollback calls CommitEvents at `0x1bb98b`. It reads the context at `0x1bbc26` and dereferences it
  at `0x1bbc3b`. The commit returns void. Its two rollback guards are at `0x1b2af4` and `0x1b2b00` (section 3).
- **The price** uses payment mode 2 (`0x1aa72a`). For each ingredient it takes from the bag at `0x19d1c3`, then from each
  base inventory as needed at `0x19d21c`, in the same transaction. The removal records touched inventories (`0x1b9e33`).
  Commit walks the whole touched list at `0x1b2ead` and calls CommitEvents at `0x1b3bca`. The player's window still needs a client check.
- **Whose items move**. The new container gets the old one's page links. When page zero is the container itself,
  `0x1aa9e8` through `0x1aaac4` clears that link and copies all 96 bytes of Inventory to the replacement.
  A separate server lab on 27410843 saw both end stacks of an eight-slot chest survive the game's upgrade and a restart.
  No later page gets a copy, so a self-link there still rules an upgrade out.
- **The window** (client, `ui/PlayerUiUpdate` `0x2bb410`, call `0x2bdc1f`) reads `UpgradeStorage` of the opened container's template: two
  offers of 32 bytes, a recipe GUID and a target template GUID each; a zero GUID is no offer, and no part is no button. It shows an offer when the
  player may edit the base and knows the recipe (one of its ingredients). Kiln answers this read for the containers it has offers for.

## 34. An item's class (client 27410447, server 27410843 `8fbc801b…`) **[data] [dis]**

`keen::ItemInfo.itemClassAlignment` (`keen::ItemClassAlignmentType`, one byte): None 0, Warrior 1, Mage 2, Ranger 3. Kiln finds the
field and the words through the game's reflection. A skill node's `keen::ClassType` is another type with other numbers: Warrior 0,
Mage 1, Ranger 2, Neutral 3.

- **In the data:** set on most armour sets and rings, on most shields, on arrows (Ranger) and on most spells (Mage). None on every
  vanity piece, glider and weapon, on some shields and on some armour sets.
- **Readers, client:** three functions, each through a pointer to the ItemInfo at every use; no copy at load was seen. One is the
  filter of item lists (a class mask; an item with None always passes). Two pick an entry for the screen by category and class;
  whether that is an icon, a label or a colour was not read. All three look at the class of equipment and ammunition only.
- **Readers, server:** none found. That is a search for one-byte reads beside other ItemInfo fields, not a proof.
  `keen::LootModifierClassAlignment` is another type.
- **The registry** writes `items.itemClass` into the loaded ItemInfo, as it does `items.rarity`. Not seen in a game: that a list on
  the screen shows a changed class at once.
