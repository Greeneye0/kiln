# The Shroud Forge's gem actions (server 26430253, exe `f0d824be…`; client 26430625, exe `5d9ef2f1…`; server 27054986, exe `d6037fd6…`, and client 27054636, exe `9dc2f50d…`: their own sections) **[dis] [refl] [rt]**

Also: two inventories in one action, payers and the return, and the client's GEMS grid for offered chest gems (GitHub
issue 61, sections below).

Evidence for kiln.gemcraft (gem wave G3: `Gems.Socket`, `Unsocket`, `Upgrade`, `Recycle`, `GemCraftingEvent`,
`GemCraftedEvent`). Starting points: the gem dossier (`/mnt/Dongus/kiln-wave/dev29/out/gem-system/DOSSIER.md` §1, §5) and
the Gem Forge report §6 (the hosted copy's Slot branch). Method: capstone, recursive descent from the handler, both exes;
reflection from `sigdb/types`; program lists from `sigdb/programs`. Signatures: `sigdb/symbols/server.d/gems-forge.json`
(the client composes it unchanged: `client.d/gems-forge.json` is an empty overlay that records the client's addresses).
Lab: `mods/tests/gems-forge-test` (below).

## The handler
`equipment_actions` (server update `0x1472c0`, client `0x388280`; flags `0x210`) calls, per player, the equip handler and
then the weapon-gem handler **`0x144bb0`** (client **`0x385880`**) with one argument: the program's unpacked iterator
(`rsp+0x20` in the update, which then calls iter_next with the size **0xf0**). The iterator follows the program's
declaration (`sigdb/programs/server/f0d824be….json`, 30 qwords):

| qword | offset | what | the handler uses it for |
|---|---|---|---|
| 0 | +0x00 | ProgramContext | the job (`[ctx]`), the current entity (= the player, `world/CurrentEntityId` `0x65b870`) |
| 1 | +0x08 | PlayerInput (read) | the request: `weaponGemAction` at `+0x260` |
| 2-7 | +0x10 | Equipment write record | Upgrade: the gem impact is despawned so it respawns at the new level (`0x1428b0`, `0x5fbe20`) |
| 8-13 | +0x40 | ServerConsumedPlayerInput write record | `+0x98` consumedWeaponGemAction; record `+0x28` = tracker (0: not marked) |
| 14-17 | +0x70..+0x88 | BalancingRegistry, ItemRegistry, RecipeRegistry, AttributeRegistry | costs; item lookups; the material multiplier; Level attributes |
| 18 | +0x90 | KnowledgeTriggerQueue | Slot: a knowledge trigger (`0x9a3cd0(queue, player, 7)`) |
| 19 | +0x98 | ShroudForge template accessor | `0x64f9f0(storage, accessor, forge)` (client `0x9b3b60`) |
| 20-27 | +0xa0..+0xd8 | Inventory, InventoryEmptyState, InventorySetup, ItemState, Level, OwnerRelationship, SlotSelection, WeaponGemSlot | the transaction's setup block (as `equipment_actions`' equip handler builds it) and the gem / socket reads |
| 28-29 | +0xe0, +0xe8 | GemCraftingEvent, InventoryFull senders | the success event; InventoryFull |

The request, `ChangeWeaponGemAction` (28 bytes) **[refl]**: `+0` weaponPide, `+4` weaponGem (InventorySlotId, 8 bytes),
`+0xc` forgeEntityId, `+0x10` materialItemId, `+0x14` versionData, `+0x18` action (`WeaponGemActionType`: Invalid 0, Slot 1,
Unslot 2, Upgrade 3, Recycle 4). `ShroudForge` (68 bytes): `+0x10` upgradeMaterial (an item GUID), `+0x20`
allowAllMaterialTiersForUpgraderInsert, `+0x24` maxGemLevel, `+0x28` craftingCostModifier.

Order **[dis]**: return at once when `input.version == consumed.version`; forge 0 → store the consumed version, return
(this is the cancel path kiln.gemcraft uses); the forge's template must read and have `maxGemLevel != 0`; the gem: the
request's slot when it is set (getItemStack `0x93fce0`; an entity without an Inventory resolves index 0 through its
WeaponGemSlot, so `{weaponPide, 0}` names the socket), else the weapon's WeaponGemSlot; its Level (`0x724bf568`) and cap
(`0x638a979a`) through AttrFind; then the action. Every branch stores the consumed version, whatever happened, **except**
when the gem's Level cannot be read: no Level component (server `0x144e93`, client `0x385b62`) or an attribute lookup
error (`0x144f59`/`0x144f62`, `0x385c28`/`0x385c31`) jumps past the store (`0x145019` / `0x385d13`), so the game offers
that version again every step until the client sends another (kiln.gemcraft's hold book runs such a version once and
never holds or reports it again).

The setup block the handler gives InventoryTxInit (server `0x144c1c..0x144d03`, client `0x3858ec..0x3859d3`, `rsp+0x70`)
**[dis]**: `+0` flags 4 (InventoryFull to the operator), `+8` the iterator's ctx, `+0x10` ItemRegistry, `+0x18`
BalancingRegistry, `+0x20` 0 (no AttributeRegistry), `+0x28` InventorySetup, `+0x30` Inventory, `+0x38` SlotSelection,
`+0x40` ItemState, `+0x48` OwnerRelationship, `+0x50` InventorySetup, `+0x58` InventoryEmptyState, **`+0x60`
WeaponGemSlot** (what makes `{weaponPide, 0}` a slot of the transaction), `+0xA8` the InventoryFull sender, `+0xC8` the
player (operator), everything else 0.

| action | branch (S / C) | cost or yield | what moves |
|---|---|---|---|
| Slot 1 | `0x1453c2` / `0x3860b9` | `0x938fa0` / `0xe91e60` (maxGemLevel, multiplier, modifier, Balancing), paid in `materialItemId` (removeItems on the same tx, must leave 0 missing) | `0x1b4950` / `0x414db0`: the exact source slot → `{weaponPide, 0}`, one item, the gem's entity kept |
| Unslot 2 | `0x1452a9` / `0x385fa0` | `0x938f30` / `0xe91df0` = `xor eax,eax; ret`: **free** on this build | `0x1b4bb0` / `0x415010` (sigdb `gems/UnslotMove`): `Result12* (out, tx, u64 src, u32 owner, u16 amount, u32 1, u8 1, u8 1)` called with `({weaponPide, 0}, the player, 1, 1, 1, 1)`: takeItems `0x1b9460` from `src`, then `0x1b4d10` puts the stack into `owner`'s inventory; the handler commits only when `out.error == 0 && out.value == 0` (value: what did not fit) |
| Upgrade 3 | `0x145118` / `0x385e0f` | refused when level ≥ cap or ≥ maxGemLevel; `0x939020` / `0xe91ee0` (level, maxGemLevel, multiplier, modifier, Balancing) | the payment is **committed first**, then Level +1 and its formulas (`0xab970`), then the gem impact is reset |
| Recycle 4 | `0x144f9a` / `0x385c69` | essence = the forge's upgradeMaterial; `0x939060` / `0xe91f20` (level, maxGemLevel, Balancing) | destroyItemStack (`0x1b27a0`) of the request's slot, addItems of the yield |

The multiplier: `0x940b80` / `0xe99940` (material, `0xff88b470`, RecipeRegistry) when the forge allows all material tiers,
else the constant 1.0 (`0xbd6b90` / `0x13d0c90`). The costs read the BalancingRegistry's table at `+0x20` (`+0x200`, `+0x204`,
`+0x20c`). Success sends `GemCraftingEvent {+8 forge, +0xc action}` (hash `0xe4bc5e18`, 16 bytes), which
`gem_crafting_sequence` plays as the forge's action sequence.

**No ownership check** in the handler: it reads neither the carrier's category nor its slot type, nor checks that the
source is a gem item, nor that the items are the player's (the Gem Forge report §6.3). Its "gem" is any stack with an item
entity: Recycle would destroy a sword in the request's slot for essence, Upgrade would raise a sword's Level. kiln.gemcraft
checks those itself before it calls the handler for code (a WeaponGem for Slot, Upgrade and Recycle; an unreadable
category is refused).

## What Kiln does (kiln-items.dll, `native/services/items/gems.cpp`)
- **Code actions**: the program `kiln_items_gems` (kiln.world; an entity program over the player characters: read
  PlayerInput) declares `equipment_actions`' access without the consumed input, plus Fuel and PickupEvent for kiln.items'
  own give/take. For a request it maps its iterator onto the handler's layout by name, points qword 1 at a request buffer
  of its own and qwords 8-13 at a consumed record of its own (tracker 0), and calls the handler. The layout is checked in
  the first Pre of each server world against `equipment_actions`' declaration in the game's program directory
  (`game_program_list`), and the handler iterator's eight accessors against the world's component map. A free or replaced
  cost gives the player the game's price right before the call (the game takes it back) and takes the replacement; a
  refusal undoes both. Recycle's yield is replaced after the call.
- **Players' actions**: a kiln.hooks link on the handler. While a hold lease runs (a `GemCraftingEvent` handler listens), a
  new version is not passed on: it stays unconsumed and the game offers it again next step. Pre reports it; the answer
  runs it (allow) or calls the handler once on a copy of the iterator whose request copy has forge 0 (cancel: the game
  only stores the consumed version; the forge-0 test is the handler's first decision, before any action branch, on both
  exes: server `0x144d06..0x144d2d`, client `0x3859d6..0x3859fd`; before it only the setup block on the stack and the
  current-entity read). 8 steps without an answer: it runs. A verdict stands after holding stops (the hook asks the
  book whenever it holds an entry); an action released before Pre saw it is not reported; a version that ran is
  remembered per player, so one the game leaves unconsumed runs again without a second event. While watched, the state
  before and after (socket, gem, Level, the material and essence counts of the player) gives `GemCraftedEvent`.
- **Free and replaced costs**: the take-back of Kiln's gift is measured (`gift_left`: the material count before and after
  the handler), not assumed, because Upgrade commits its payment before the Level write and a commit can roll back by
  itself. A replaced cost must be a plain stack (no HasPIDE): the take is by item id from anywhere.
- **The forgeless return** (`KILN_GEM_RETURN`, for `Gems.ReturnSocketedGems`): inside the player's update of
  `kiln_items_gems`, a transaction on Kiln's buffer with the handler's own setup block (above, from the mapped iterator),
  `gems/UnslotMove(out, tx, {carrier, 0}, player, 1, 1, 1, 1)`, commit on the handler's condition, else rollback; then the
  socket and the backpack are read again (Unslot's judge). No forge, no cost, no `GemCraftingEvent`.

## Two inventories, payers and the return (GitHub issue 61, 0.2.0-dev.29.15) **[dis]**
How the handler resolves items in a second inventory: through the transaction's own accessors, never through the player.
`getItemStack` of the request's `weaponGem` (an `InventorySlotId` = `{EntityId entityId, u8 slotIndex}` **[refl]**) reads
the named entity's `Inventory` (a chest's page is an entity like the backpack's), and `{weaponPide, 0}` reads the carrier's
`WeaponGemSlot`, wherever the carrier is. The Slot branch's move (`0x1b4950` / `0x414db0`) takes from the exact source slot
and puts into the socket on the one transaction; a request naming a chest's slot runs the same code. Only three calls name
the player (the current entity, `0x65b870` / `0x9bf9e0`):

| call | server | client (hosted copy) | arguments at the call |
|---|---|---|---|
| Slot's payment | `0x14544b` | `0x386142` | `PayMaterial` (`0x1b0d60` / `0x411330`, removeItems with no preferred slot): rcx out, rdx tx, r8d owner = the player, r9d item, `[rsp+0x20]` count |
| Unslot's payment | `0x145332` | `0x386029` | the same (the game skips it while the cost is 0) |
| Upgrade's payment | `0x1451bf` | `0x385eb6` | the same; the handler commits right after it |
| Unslot's move | `0x145392` | `0x386089` | `gems/UnslotMove`: rcx out, rdx tx, r8 src `{weaponPide, 0}`, r9d owner = the player |
| Recycle's give | `0x1450cb` | `0x385dc2` | `items/InventoryAddItems`: rcx out, rdx tx, r8d owner = the player, r9 slot none, `[rsp+0x20]` item, `[rsp+0x28]` count (the server and the client order the stack stores differently: two patterns) |

Each payment call is followed by `cmp byte [out], 0; jne rollback; cmp dword [out+8], 0; jne rollback`: anything
missing rolls the whole transaction back. Kiln (sigdb feature `gems.payers`) puts a mid hook on each call instruction
(after `mov r8d/r9d, [rax]`); while a code action with a route runs on that thread it takes from the first payers itself
(removeItems on the same tx) and points r8 at the last payer with the rest as the count, and r9 / r8 of the move and the
give at `return_to`. removeItems with a container as the owner is what the game's own crafting fill does (it takes from
the base's stock containers on a transaction whose operator is the player, docs/re/stations.md 3.1).

The payment is in the request's `materialItemId`, which the handler takes as the client sent it (no check against the
forge). For a route with payers other than the player Kiln writes the forge's `upgradeMaterial` there (read through the
handler's own `ShroudForge` template accessor, which also serves `kiln.gemcraft.forge_material`), so a client never
picks what a chest pays in; the client's material counts only when the player pays, as in the game. The route (mid hooks)
acts only while `t_in_code` and the route are set on that thread; both are cleared after the handler call, also when it
faulted.

**Does the forge pay from base storage?** Not on server 26430253 / client 26430625: the three payments call removeItems
with the player as the owner (it walks the owner's InventorySetup links, docs/re/items.md 4), not `InventoryPay` /
`BaseStockForPlayer` as crafting does. The client's price test (below) counts only the player's Generic views. Server
27054986 does (section "Server 27054986" below).

## The client's GEMS grid, selection and request (client 26430625) **[dis]**
Evidence for `ui.gemforge.sources` (0.2.0-dev.29.15), continuing the snapshot's (`docs/kiln/ui-gemforge.md`; the #42
research report `/mnt/Dongus/kiln-wave/dev29/out/gemforge/REPORT.md`):
- **The grid** `ui/GemForgeGrid` (`0xcaefc0`, `void(state, header, rect, actions, float lower, u8 isWeapons)`) reads only
  the header's data (`+0`) and count (`+8`) (`0xcaf08a`, `0xcaf15a`, the loop `0xcaf200..0xcaf62f` steps 0x48). A loose gem
  row (ItemInfo category 15) is its own displayed view; the cell is `ui/ItemSlot` (`0xcaf595`). A click stores the row's
  first 8 bytes (its `InventorySlotId`) at state+0x10 (`0xcaf5b2`) and, but in mode 3, the row's weapon view at
  state+0x18 (empty for a loose gem).
- **The selected view** is resolved each frame in `ui/GemForgeMenu` from state+0x10 in the local model's main views only
  (`+0x2d8` / `+0x2e0`, the loop `0xcacf36..0xcacf74`); found, the 0x48 bytes go to rbp-0x20 and ecx = the item
  (`0xcacf83`); not found, the frame keeps an empty view (item 0 at rbp-0x18). Both meet at **`0xcacfa4`** (`mov rax,
  [UiApp]`), where the item is looked up (`0xe94470`, rcx = item) to tell a weapon (its socket view) from a gem. The
  selected view is the fourth argument of the action panel `0xd23f90` (`lea r9, [rbp-0x20]`, `0xcad0eb`).
- **The price test** in `0xd23f90` (r13 = state): the material is resolved from the forge's material selection (state
  +0xcc / +0xd0, `0xe99d40`), its count summed over the model's Generic index views (`+8` / `+0x10` into `+0x2d8`) into
  esi, the cost into r15d (`0xe91e60` Slot, `0xe91ee0` Upgrade). Insert: **`0xd243dc`** `cmp esi, r15d; setae [rsp+0x51]`;
  Upgrade: **`0xd246cc`** `cmp r12d, [r14+8]; jae; cmp esi, r15d; jb`. `[rsp+0x51]` is the confirm entry's enabled
  byte; the menu calls the dispatcher `0xd50cf0` only for a triggered entry (`0xcae827..0xcae84d`).
- **The request**: `0xd50cf0` builds UI command 0x5a (Upgrade, `0xda5b00`) or 0x5b (Insert, `0xd61e90`) with the
  selected view's key at +4, the weapon pide (state+0x2c) at +0xc, the material at +0x10 and the forge (play+0x2c50) at
  +0x14; Recycle is 0x5d (`0xd71650`). The command processor `0x85c7f0` (switch at `0x85c834`: 0x5a → `0x85dda9` action
  3, 0x5b → `0x85de13` action 1, 0x5c → `0x85de7d` Unslot, 0x5d → `0x85dec1` action 4) copies them into
  `ClientPlayerInput.weaponGemAction` (+0x258) with a new version (`0x9bd990`). Entity ids of replicated entities equal
  the server's (docs/re/network.md), so a row keyed by a chest's real `{page, slot}` arrives as that slot on the server.
- Kiln's hooks: a raw link on the grid (after the snapshot's) that draws a copy with the offered rows appended; a mid hook
  at `0xcacfa4` that writes the offered view to rbp-0x20 and rcx = its item when state+0x10 names an offered key and the
  model found nothing; mid hooks at `0xd243dc` / `0xd246cc` that set esi to what the offer's payer group holds (plus the
  player's own count for "player first"). Patterns in `sigdb/symbols/client.d/gemforge.json`; at install each site's
  bytes are compared with the instructions above. Static only: never run in a real client before release. Since client
  27054636 the price tests and the view slot differ (next section).

## Client 27054636 (exe `9dc2f50d…`, 2026-12-01; the same in 27063612 `20f1d447…` and 27093864 `12360f80…`) **[dis]**
Static only (capstone on the read-only copies, lane gcx-gemforge, 0.2.0-dev.32.14). The grid, the selection key, the
request and the command processor are as above; two things changed that `ui.gemforge.sources` follows (sigdb
`client.d/gemforge.json`: one strategy per shape):
- **The selected view** is at **rbp-0x10** (was rbp-0x20). The resolve loop copies the found 0x48 bytes there (27054636
  `0xcc5184` is the meeting point, 27093864 `0xcc5654`: the copy's last `movsd [rbp+0x30], xmm0` right before it; the item
  is `[rbp-8]`), and the action panel's call passes `lea r9, [rbp-0x10]`. sigdb captures the slot from both places as
  `ui/gemforge.selectedView` (a disp8, two votes that must agree); the hook writes the offered view there.
- **The price tests count through `stations/client.UiAvailableCount`.** In the action panel (`ui/GemForgeActions`:
  27054636 `0xd3c100`, 27063612 `0xd3bfb0`, 27093864 `0xd3c600`) the inline sum over the Generic views is gone. Each test
  resolves the material as before (state+0xcc, `0xeb9820` on 27054636; or the fixed `[r14+4]`), then calls
  `UiAvailableCount(ecx = material, rdx = the local model, r8 = play data + 0x2000)` (27054636 `0xd51cc0`, 27063612
  `0xd51b70`, 27093864 `0xd52200`): the bag's stacks plus, while the play data says the player stands in a base, the
  base's Magic-chest stock (the crafting screens' count, docs/re/stations.md; `stations.stock_ui` hooks the same
  function). The test reads its return: Insert **`cmp eax, r15d; setae [rbp-0x4f]`** right after the call (27054636
  `0xd3c5f9`, 27063612 `0xd3c4a9`, 27093864 `0xd3caf9`), Upgrade **`cmp r12d, [r14+8]; jae; cmp eax, r15d; jb`**
  (`0xd3c919`, `0xd3c7c9`, `0xd3ce19`). So the game's own button now counts base storage, matching server 27054986's
  payment (below), and a hook on the old esi would steer nothing.
- **What Kiln does there**: sigdb's second strategy of `ui/GemForgeAffordSlot` / `ui/GemForgeAffordUpgrade` names the
  instruction after the call, with the call's target a `{stations/client.UiAvailableCount:rel32}` hole (a call of
  anything else disagrees with that symbol, which then fails with the features that need it). At install the core reads
  the five bytes before each site from the exe file (`sigdb::file_bytes`): an `E8` whose target is UiAvailableCount, and
  the live call and test equal the file's (another tool's detour or a redirected call leaves the feature off). It then
  puts a mid hook on the call (keeps ecx, the material, for that frame's test) and one on the test (sets eax for an
  offered row). The resolve hook uses the captured slot, and its check of the copy's last store (`+0x40` past the slot)
  follows it. A payer group that is not the player sets eax to what it holds; a "player first" group sets eax to the
  larger of the game's count (bag and base) and the payers', since a base chest can be in both. Picture only; the server
  pays or refuses.

## Server 27054986 (exe `d6037fd6…`, 2026-12-01) **[dis] [refl]**
The game update changed the handler (`0x1474a0`) in two ways Kiln follows; the request, the template, the costs, the
action switch and the Unslot move are as above (sigdb `gems-forge.json`: one strategy per build shape where the code
differs, kiln-items' layout per build).

- **The iterator** is `0x100` bytes (`equipment_actions`' update steps it by `0x100`; `gems/iter.size`). Its declaration
  (program catalog, `tools/typegen/catalog.py dump` of the exe) adds `CurrentTransform` to `read` and
  `PlayerBasesSystemServer` to `sys_read` (after `BalancingRegistry`), so every slot after the context moved: `[1]`
  CurrentTransform, `[2]` PlayerInput (`+0x10`), `[3..8]` Equipment, `[9..14]` ServerConsumedPlayerInput (`+0x48`),
  `[15]` BalancingRegistry, `[16]` PlayerBasesSystemServer, `[17..19]` ItemRegistry, RecipeRegistry, AttributeRegistry,
  `[20]` KnowledgeTriggerQueue, `[21]` ShroudForge (`+0xa8`, `gems/iter.forge_tpl`), `[22..29]` the eight other writes,
  `[30]`/`[31]` GemCraftingEvent, InventoryFull. kiln-items finds each by name in the declaration (kiln.world's view of the
  program: the engine's own layout of its live descriptor) and checks the size and the ShroudForge offset against the
  bytes; the 26430253 declaration keeps the measured table above.
- **The setup block** now carries flags `0x204` (stock mode 2 at `+1`), `PlayerBasesSystemServer` at `+0xd8` and the
  player's position at `+0xe0` (CurrentTransform's three fixed-point coordinates times a scale, `+0xec` set), as
  `player_crafting`'s does (docs/re/stations.md 10.1): the forge's price can now come from base storage.
- **The payments**: each branch (Slot `0x147d3c`, Unslot `0x147c43`, Upgrade `0x147af1`) calls one helper,
  `gems/PayLines` (`0x149360`: out, iterator, tx, item, count), instead of `gems/PayMaterial`. The helper returns at once for
  a count of 0 (Unslot's cost is still `xor eax,eax; ret`); otherwise it builds one 24-byte cost line at `rsp+0x40`
  (item `+0x10` = `rsp+0x50`, count `+0x14` = `rsp+0x54`) and calls **`rules/InventoryPay(tx, {line, 1}, owner = the
  player (world/CurrentEntityId), 1, no item override)` at `0x1493ec`**, answering error `0x16` unless it returned 0; the
  handler rolls back on that byte (Upgrade commits right after, as before). InventoryPay in stock mode 2 pays the owner,
  then the Magic chests `stations/BaseStockForPlayer` lists for the owner and the transaction's position, behind the
  owner's CanAccessInventories right (`0x20bd30`'s permission test passes players 1..1023 only). So **the game's own forge
  payment now takes from base storage too** (a player in a base, with the right), and a container owner pays alone.
  Recycle reads the essence item through a new `0x146ff0(out, iterator, forge)` (the template's `upgradeMaterial` GUID
  hashed), then pays nothing, as before.
- **What Kiln does there**: gems.payers' mid hook sits on that one InventoryPay call (`gems/PaySlot`, `PayUnslot` and
  `PayUpgrade` all name it on this build; the call's target tells the two shapes apart). For a routed code action it takes
  from the first payers itself (removeItems on the same transaction) and points `r8` at the last payer, writing the rest
  into the line's count. For the game's own payment of a code action Kiln no longer refuses on the bag's count (the game
  decides; a refusal of a player short in the bag is `NotEnough`), and a done action reports the price (the bag and the
  base, one transaction). Recycle's give (`0x147a12`) and the Unslot move (`0x147c96`) are the same calls as before.

### Shroud Forge linked essence (GitHub #210, server 27094742 / client 27093864) **[dis] [sig]**
Static analysis on server 27094742 (`3eda8e4e…`, identical RVAs to 27054986 `d6037fd6…`) and client 27093864
(`12360f80…`); no live game run yet:
- **RVAs**: `gems/PayLines` = S `0x149360` / C `0x38c020`, `gems/PaySlot` (`call rules/InventoryPay`) = S `0x1493ec` /
  C `0x38c0ac` (`PayLines + 0x8c`), `rules/InventoryPay` = S `0x19d000` / C `0x3fddf0`, `gems/GemAction` = S `0x1474a0` /
  C `0x38a140`. On client 27093864: `ui/GemForgeActions` = `0xd3c600`, `ui/GemForgeAffordSlot` = `0xd3caf9`,
  `ui/GemForgeAffordUpgrade` = `0xd3ce19`, `stations/client.UiAvailableCount` = `0xd52200`.
- **Wilds forges (outside any base)**: in `gems/GemAction` (S `0x1475a9..0x14763b`), the setup block always populates
  flags `0x204` (`stockMode = 2`), `PlayerBasesSystemServer` (`+0xd8`), and the player's position (`+0xe0..0xec`), and
  zeros the Fuel accessor (`+0x70`). Outside a base, `BaseStockForPlayer` returns error `0x1f` (no base); `craft_pay_impl`
  checks `access_from_tx_reads` (InventorySetup + Inventory only, no Fuel required) and completes the shortfall from
  `Gems`-opted links after the bag.
- **Trampoline-safe scoping and coexistence**: because `gems.payers` places a SafetyHook mid hook at `gems/PaySlot`
  (changing `InventoryPay`'s return address to a trampoline when active), `crafting.gem_sources` places a `RawHook` on
  `gems/PayLines` (`hk_gems_pay_lines`) to record `t_gems_pay_tx = tx` across the call and checks `gems_in_routed_pay()`
  so explicit `GemPayer` groups (`t_in_code && t_route.active && t_route.n > 0`) are never intercepted.
- **Client price-test sharing**: `kiln.ui.values`'s additive `gemforge_linked_stock` slot (`KilnUiValuesApi` offset 152,
  total size 160) shares `src_install_price_locked` with `gemforge_sources` so either feature can install the
  `GemForgeAffordSlot` / `GemForgeAffordUpgrade` mid hooks in any order; explicit `GemPayer` rows (`row.group != 0`) keep
  their payer-group count while player gems and default-payer offered gems (`row.group == 0`) add linked essence.
- **sigdb**: `server.d/gem-sources.json` and `client.d/gem-sources.json` (`@gems/PayLines.body` qualifies the full body
  so any patched byte disables `crafting.gem_sources`; `server.d/gems-forge.json` and `client.d/gems-forge.json` capture
  `gems/PayLines` from `SlotCostCall` / `UnslotCostCall` / `UpgradeCostCall`). Verified by
  `native/services/items/tests/gem_sources_sigdb_test.py` (36 passed on 27094742, 27054986, 26430253, and 27093864;
  correctly off on 26430253).

## The forge as a crafting station
Server 27410843, client 27410447 **[dis] [refl]**, for recipes at the station `"gem-forge"` (Kiln 1.0).

- **The templates.** 15 have `keen::ecs::ShroudForge`: `Base_Shroud_Gem_Forge`, `Shroud_Gem_Forge_01_Grassland` to
  `_07_AncientLands`, their `_Premium` twins, and `Shroud_Gem_Forge_07_AncientLands_Premium_PLAYER_CRAFTED`. The component is
  template-only, so a search of the world for it finds nothing: Kiln finds `CraftingInteraction` and asks the template.
  All 15 carry `Crafting` and `CraftingInteraction`, both naming the Workbench's workshop `0x4da88f73`.
- **The craft check** (server `handle_crafting_events` `0x8bcd0`, CraftRecipe `0x214ab0`, the test `0x92f770`): first the
  recipe's workshop (`+0x24`) against `Crafting.workshopId` (`+0x10`). A miss returns 4 and nothing is paid. Then comfort,
  shelter, level and props. It pays from the player's bags and, inside a base, the base's stock.
- **What the player's game gets.** The server program `crafting_data` (interval 1, update `0xa5d80`) compares every step and
  writes `ClientCraftingInteraction.workshopId` (`+0xc`) from `CraftingInteraction.workshopId` (`+0x1c`) with the engine's own
  change note (`0x672d10`). `crafting_props_in_range` writes `CraftingInteraction` each step. So a plain store into the two
  server components is enough, and Kiln needs no message of its own.
- **The client.** The update of the player's UI copies the target's `ClientCraftingInteraction` `+0xc` to play data `+0x2e48`
  (`0x2bc945`) for whatever entity the open screen is about. GemForgeMenu (`0xcc5520`) never reads `+0x2e48`: the forge's
  four actions don't depend on the workshop. A server without such recipes leaves `0x4da88f73` there.
- **Kiln's workshop** is `workshop:b4846321-52b5-5aa7-b92c-f8874d9f0f55`, id `0x4e3f0ba3`, the same for every mod.
- **Not known:** whether the game saves `Crafting` and `CraftingInteraction` of a forge. Either way nothing breaks: without a
  recipe Kiln draws nothing, and the forge's screen doesn't read the workshop.

## Lab
`mods/tests/gems-forge-test` (lab `gems-g3`, a copy of the gems-g1 world, server 26430253, no client): a spawned
`1_Player` and a spawned `Shroud_Gem_Forge_01_Grassland`. Results: see the G3 report
(`/mnt/Dongus/kiln-wave/gems/out/g3-forge/REPORT.md`).

## Not known
- What a joined client's forge screen shows after a canceled action (the client predicts nothing for this host-only
  program; the inventory replicates as it is).
- Whether a socket on a non-weapon carrier (gem wave G4) behaves the same in the handler (no category read was found).
- The client's own UI command path (`0xda5b00` / `0xd61e90`) is not called by Kiln; `ui.gemforge.sources` relies on it
  sending the selected row's key as it is (above).
- Whether the detail panel draws everything of an offered chest gem when the gem's item entity is not replicated to the
  client (a chest far from the player); the cell needs only the item id, level and rarity.
