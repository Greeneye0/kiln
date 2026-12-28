# Player storage

Since 0.2.0-dev.30.7 (mod API 0.2.16), `Kiln.Items` lets a mod register a persistent storage for every player: a
quiver, a spellbook, or an extra bag. Thanks to **Fuzen777** for
[#128](https://github.com/Kiln-Team/kiln/issues/128).

A storage has real inventory pages, but is **not part of the player's backpack**. The game does not draw it, include it
in crafting costs, or write it into the character save. Kiln saves its game-format item records separately, paired with
the character inventory captured in the same save. Removing the mod parks its records; removing Kiln leaves the Kiln
copies on disk. Neither makes those items available in vanilla inventories automatically.

Start with the [modding guide](../modding/player-storage.md). Ordinary inventory operations are documented in
[items.md](items.md) and [inventory.md](../modding/inventory.md).

| Layer | Contract |
|---|---|
| Managed | `managed/services/Kiln.Items/PlayerStorage.cs`, namespace `Kiln` |
| Native | `native/core/abi/services/kiln_items_storage.h`, service `kiln.items.storage` v1, served by kiln-items.dll |
| Persistence | Kiln.Saves; world generation store and the existing character sidecar/channel |
| Client copy | channel `kiln:storage` v1 (`managed/services/Kiln.Items/PlayerStorageMirror.cs`); HUD rows through Kiln.Ui's `Ui.AmmoList` (`PlayerStorageAmmoUi.cs`) |
| Offline tests | `managed/tests/Kiln.Items.Tests`, TestKit's scripted player storage fake |

## Register and use

Call `Items.RegisterPlayerStorage(key, slots, filter, death)` once per key per mod load, preferably in `OnLoad`.
The returned `PlayerStorage` belongs to that mod. `Key` is the local name; `FullKey` is `<mod id>:<key>`. Keep both the
mod id and key stable: saved records belong to that full key, not to the current load's handle or entity ids.

- A key is 1–32 lowercase letters, digits, `.`, `_`, or `-`, starting with a letter or digit.
- A storage has 1–64 slots, backed by 8-slot pages. The final page's padding is not extra public storage capacity.
- Each mod may register at most 32 storages; all registrations together have a 1024-slot page-rounded budget per player
  (at most 128 storages): each counts its slots rounded up to 8, so at most 128 physical pages. Sixty-four 9-slot
  storages fill that budget even though they expose only 576 logical slots; a sixty-fifth is refused. Logical storage
  capacity does not change. When a registration is refused for hitting the quota, the error message includes a
  deterministic per-mod breakdown of allocated page-rounded slots and the requested slots (for example
  `in use: alicerce 1024, grimoire 0; requested 16`).
- A character document has at most 128 distinct storage keys, including keys parked from absent mods.
- A filter's explicit or compiled allow list has at most 1024 distinct item ids.
- Registration is allowed on any thread. A `StorageFilter.Where` needing an unloaded catalog waits for it, then compiles
  on the tick thread. A late registration restores eligible parked records for players already present.
- Unloading a mod ends its registrations and parks the online players' records. Reloading the same full key can restore
  them. Reducing slots or narrowing the filter preserves overflow and rejected records as parked records.

Read `PlayerStorage.IsReady` or `PlayerStorage.Status` before use. `PlayerStorage.EntityOf` gives the inventory owner,
not a page; use it with `Items.Read`, `Items.Give`, `Items.Take`, `Items.Move`, and `Items.MoveAll`. `PlayerStorage.Read`
is the same read, or null when not ready. `PlayerStorage.Slot(player, index)` resolves a logical storage slot to the
current page and cell. Never persist these entities or slot ids across a leave or rebuild.

`PlayerStorage.Store(player, from, count)` moves from the player's inventory into storage. `PlayerStorage.Retrieve`
moves from a logical storage index into the backpack, or another inventory owner supplied as `to`. Count 0 means the
whole stack. These use the existing move service, preserving the item entity during a move, and require `items.move` as
well as ready storage. A not-ready storage returns `ItemsStatus.NoInventory`; a filter refusal returns
`ItemsStatus.Filtered`. Other move outcomes and the delayed task completion follow the ordinary inventory contract.

Reads, slot resolution, moves, enumeration, and returning parked items require the tick thread. Status/readiness and
capability queries are any-thread snapshots. Native server authority performs mutations; a joined client cannot mutate
storage by forging a drag/drop or another explicit storage-entity inventory action. A mod must still validate the
player, requested item, and access policy on every client-originated command.

`Items.Read(player)` does not include storage. `Items.FindInventories()` and `InventoryKinds.All` omit it; explicitly
include `InventoryKinds.PlayerStorage` to discover storage holders. Storage does not pay crafting costs.

## Filters

`StorageFilter.Any` accepts any item. `StorageFilter.Categories`, `StorageFilter.Items`, and `StorageFilter.Ammunition`
restrict categories, exact item ids, or items the game equips into arrow/spell slots. `AmmoKinds.Arrow | AmmoKinds.Spell`
accepts either ammunition kind. `StorageFilter.And` intersects restrictions; `StorageFilter.NoItemEntities` excludes
gear/item entities, leaving plain stackables.

`StorageFilter.Where` runs **once** over the loaded item catalog to compile a sorted allow list. It is not a callback
on every transfer: the native inventory transaction never calls mod code. Use a pure predicate of the catalog item,
not player state, time, or inventory contents. Items added later are not added to that list automatically. An empty
compiled result, contradictory restrictions, or a list larger than 1024 is rejected. A deferred compilation failure is
logged and the registration stays unusable; it does not create an unfiltered storage.

The native check applies to every add into storage, including other mods' gives and moves. At restore, items that
no longer pass the filter or lack a definition wait parked. Invalid records go to quarantine.

## Status, events, and parked items

`PlayerStorageStatus.State` is `None`, `Waiting`, `Ready`, `Parked`, or `Locked`. `Restored` is true only for `Ready`.
`Paired`, `Source`, and `Revision` describe the copy selected at join. `Stacks` counts current stacks; `Parked` and
`Quarantined` count records that remain preserved outside the live holder. `PlayerStorageSource` distinguishes a new
empty storage, the server copy, and the carried client copy.

A character that has never been saved (just made in the creator) becomes `Ready` at the first world save after it
joins, usually within half a minute; until then it is `Waiting`. Treat `Waiting` as "try again shortly", not as an
empty storage. When a registered storage is still not ready 30 seconds after its player is in game (two minutes for a
new character that no world save has captured yet), `kiln.log` gets one `player-storage: slot N is in game and its
storage is not ready` line naming the keys and the cause, and another only when a different cause has held for ten
seconds.

`Items.PlayerStorages.Of(player)` returns each ordinary storage key once, sorted by full key: registrations in any
state and preserved keys from absent mods. `PlayerStorageInfo` includes whether it is registered, its registered slot
count (0 if unregistered), its holder when ready, and its status. Unknown players return an empty list. Internal
parked-return holders are not public storages and do not appear as extra keys or holders in this view.

Tick-thread events are:

- `PlayerStorageRestoredEvent`: a key became ready at join or after a live registration; includes source, pairing,
  revision, and whether the restoration was live.
- `PlayerStorageParkedEvent`: records were parked, with `PlayerStorageParkReason`.
- `PlayerStorageDeathEvent`: the death rule's outcome, including stacks/items moved and the tombstone, or zero/none when
  kept.

Unregistered, overflow, and filter parking may restore automatically when the key becomes usable. Requested, stale,
and locked parking is held back; registration alone does not release it. Records that only waited for their mod or for
room lie in one list with held ones, since a storage has one; since 0.2.0-dev.33.33 they return by themselves and the
held ones stay. `PlayerStorageParkReason.ReturnedOutsideKiln`
means the server held its copy because character items were likely returned outside Kiln; an admin should release it
only if that is wrong, through `Items.PlayerStorages.ReturnOrphans`. Records from a newer document version remain
read-only. A missing item definition parks the record as `Unregistered`. The server retries once after 25
simulation steps, then checks the registry size every 25 steps. A size change or room for overflow in the same
bag triggers another attempt. A new holder or an explicit unpark can retry immediately. Invalid
counts or slots and failed decodes or rebuilds remain quarantined with their bytes.

`Items.PlayerStorages.ReturnOrphans(player, fullKey, OrphanTarget.Backpack)` returns parked records into the backpack;
`OrphanTarget.Into(container)` targets another inventory owner. It never silently consumes the live storage's contents.
It rebuilds the records and moves what fits, leaving the remainder parked. The result is a `MoveResult`: `Done`,
`Partial`, `NoRoom`, or an explained failure such as `NotEnough` when nothing is parked. Return is an explicit server
operation, not a permission check: an admin command or mod UI must authorize it before calling.

## Saving, travel, removal, and trust

Kiln.Saves stores records in the world's `player-storage/<character key>` generation scope. The carried copy is
`mods["kiln-items"]["storage"]` of the existing character sidecar, sent through `kiln:character`; mods do not write either
copy directly. The item record codec preserves the same item fields as the game's backpack codec, including present
level, durability, liquid, appearance, upgrades, and gem options. Arbitrary mod `InstanceData` is **world-only**: do not
promise that metadata travels to a different world with the item record.

Each copy contains a witness of the character's captured inventory. When reading or restoring a personal pair
rejects every record into quarantine and leaves no live or parked items, Kiln marks the empty pair as `emptyFallback`.
Such a carried pair cannot replace the destination's storage or force a rollback to its equipped history.
The server does not search older carried history for a substitute. A failed server winner can yield to an exact
match on the current carried payload, including its aliases. Older hosts ignore this marker.
An ordinary empty save, including an unequip, still travels. Among eligible copies, a matching witness wins over any
nonmatching copy; among matches the highest revision wins. If nothing matches, the newest revision wins and
`PlayerStorageStatus.Paired` is false. This fallback cannot guarantee no duplication or loss after an old character
backup outside retained history, or an offline edit combined with later storage moves. Surface the unpaired state
rather than treating it as proof of an exact save match.

If the join witness signals more main Generic pages than the game itself creates for a character (native defines that
baseline), an unpaired arrival without a client copy resolving the uncertainty parks the server copy: a likely return
outside Kiln is a conservative hold, never a delete.

History retains at most 8 carried pairs and 32 server pairs, also bounded by encoded UTF-8 size: 128 KiB carried and
1 MiB server. Equal contents can share witness aliases within those bounds. Byte trimming protects current contents,
parked records, quarantine, and the newest history entry. Irreducible excess preserves the previous durable copy and
reports degraded persistence rather than deleting items to fit.

Since 0.2.0-dev.33.33, when a player's own copy is loaded and replaces a server's storage for them, items only that
server had are held beside it (reason "changed elsewhere since this server's copy") for an admin to release, not
dropped. [Character data](character-data.md#player-storage-copies-since-020-dev307) says what counts as the same item,
what stays on the server when it does not fit into the player's copy, and when the server cannot tell and holds nothing.
One storage's held and waiting list takes at most 64 stacks. Held ones without room there go to a further list
(below).

There is one parked bag per key, holding at most 64 records in this document version. If a key has both live storage
and a held bag when it is unregistered or shrunk, the held records and stricter reason win. Live records are renumbered
into free parked slots; records beyond 64 are preserved byte-for-byte in quarantine with reason `parked storage full`,
counted as quarantined and logged with the player and key. The native reason is `KIS_QUARANTINE_PARKED_FULL = 6`.
Since 0.2.0-dev.33.33 a join no longer does that for held records: those without room move to a further key, such as
`mod:bag.held2`, and the live ones keep theirs. No mod registers that key, so it is listed as an unregistered storage and
released by its own name. When a mod stops on a running server, records beyond 64 still go to quarantine.
These bytes are kept, not deleted, but `/playerstorage release` cannot release quarantine in 30.7. A future multi-bag
format is needed to make that excess directly releasable.

Server configuration is `kiln/config/characters.json`:

```json
{ "storage": { "trustClient": true } }
```

`storage.trustClient` defaults to true, trusting the carried copy as the game trusts the character save. Setting it to
false ignores client storage candidates on that server; storage does not travel there from the client copy. This is
independent of `importProgress`. Unreadable configuration disables both imports. A paired server copy still wins over a
newer unpaired carried copy when client copies are allowed.

A missing persistence owner or required native hook means holders are not built. A failed durable stage or bounded save
barrier timeout does **not** stop the game's own save indefinitely: persistence reports a fault and retries. A crash
before recovery may leave only an older/unpaired fallback. Keep backups; readiness alone is not proof the latest pair
is on disk. Future document versions are locked and preserved. Malformed sidecar files are preserved as
`.corrupt-<stamp>` before replacement; bad individual records are isolated.

With an ordinary storage mod off, its records remain parked under their original full key.
[Extra equipment slots](../modding/inventory.md#extra-equipment-slots) use a reserved versioned key
`<mod>:_e1.<id>` and a single logical cell with `StorageDeath.Keep`. After restoration Kiln automatically
queues a slot's parked records for return to that player's backpack when no mod registers the slot any more,
when its filter refuses the item, or when they overflowed. A slot that is still registered keeps a record whose
item definition is missing; the slot itself restores it once the item registry changes. One key is returned at a
time. It uses the same record and transaction as a parked return and logs the attempt once per removal and any
items returned. A refused attempt (a full backpack, say) is tried again after 250 simulation steps. An attempt that
rebuilt nothing (a missing item definition) logs a warning once, leaves the record parked and waits for the item
registry to change, or for the character's next join. A held record blocks automatic return of its whole key.
Unpaired fallback copies, locked documents and quarantine stay protected. Never give replacements for preserved
records.

Since 1.0 Kiln's shared [cosmetic glider slot](../modding/cosmetics.md#a-cosmetic-glider) uses
`kiln:_e1.glider`, and its [cloak slot](../modding/cosmetics.md#a-cloak) `kiln:_e1.cloak`. The same return rules apply.
Kiln keeps each registration through catalog changes and for 1,800 server steps after the last request goes away.
Updating the list of allowed items leaves live ones in place. If no mod requests a slot on restart, its key is
unregistered immediately. A 33.x server has neither slot. With automatic extra-slot returns it can return an eligible game
glider, and a cloak if a mod there knows the item (else the record waits, parked). Older builds
without that support cannot be relied on to do so.

With Kiln removed, the copies remain in
`kiln/data/characters` and `kiln/data/worlds`, but vanilla cannot use them. The launcher's offline return tool is a
separate, explicit operation with the game closed and a backup: eligible base-game records go into new main pages after
the character's existing ones (never into empty cells, so the page count always rises), within the game's page/record
limits. Unsupported/custom records and quarantine remain stored. It refuses a character that pairs with no storage copy
("this character changed since Kiln last saw its storage") and changes nothing. Its sidecar is published first with the
reduced new pair, the actual old character's full historical pair and a `returns` marker (`revision`, `fromWitness`,
`toWitness`; newest first, at most 8, never trimmed), then the character is written atomically, so interruption before
that write can still select the old pair. Servers read the marker to hold their own copy instead of handing returned
items back. Only the storage value and the sidecar's revision change: other mods' data keeps its exact bytes. Returning
is not an automatic migration of another mod's data; no Quiver & Spellbook import is included.

## Death and references

`StorageDeath.Keep` is the default. `StorageDeath.Grave` moves all stacks to the game's usable tombstone when one exists.
`StorageDeath.FollowGame` follows the game's rule: everything, only materials/collectibles, or nothing. Kiln does not
spawn an extra tombstone for storage; without a usable grave it keeps the items. Reviving without death moves nothing.

Native reference selections cover ranged weapon, arrow, spell, and bait cells. The public storage object does not
expose a `SetRef` method in this API. Parked records are preserved, but restoring a registration must not silently
retarget a saved selection to a different cell: selection needs explicit re-establishment through `Items.Equip` with a
storage slot, `PlayerStorage.Activate`, or `PlayerStorage.Client.ProvideAmmo` (below). Automatic external-cell firing,
debit, and cycling behavior still need real-game verification.

By default, `Items.Equip(player, storage.Slot(player, i), EquipmentSlot.Arrow)` does not equip in place. The game's
`EquipItem` selects an arrow, spell, or bait where it lies only in a cell of the player's own `InventorySetup`
(`EquipInPlaceOwned`, see [items RE](../../re/items.md)), and a storage page is intentionally unlinked. Without
`EquipOptions.InPlace`, the game moves the stack out of the storage cell into the cell that slot's selection names, or
the first free backpack cell, and selects it there (checking the storage filter against anything swapped back).

Since kiln#186, pass `EquipOptions.InPlace` (check `Items.InPlaceEquipsAvailable`) to select a `Generic`-kind item
(`Arrow`, `Spell`, `FishingBait`, `RangedWeapon`) directly in an owned player-storage cell or Generic player cell without
moving any stack or consuming backpack slots; `Items.Unequip` also clears storage-selected slots in place.
Since 0.2.0-dev.32.37 a spell or arrow selected that way charges and draws on the player's game as from the backpack
(before, it cast and fired with no charge time; the client copy's Cells, below), and `Items.SelectedCell(player, slot)`
names the selected storage slot (plain stacks too); `Items.CaptureSet` names it as well. Sets do not select or deselect
storage slots: `Items.PlanSet` refuses while one of the player's equipment slots is selected in a storage.
`PlayerStorage.Activate(player, index)` does the backpack-swap move on purpose and cleans up after it: it moves the arrow or spell
stack into the backpack (`Items.Move`), equips it there, and moves the
stack it activated before for that slot back into the storage (one step each; tick thread; `items.move` and
`items.equip`). One runs at a time per player and slot (another is `Refused` while it does). When the equip fails after
the move, what the move put into the backpack goes back into the storage, no more than moved (a stack it topped up keeps
the player's own items). A stack that cannot go back (storage full, filter) stays in the backpack, logged. The result is
the equip's; `NoInventory` (not ready), `SlotChanged` (empty slot), `Refused` (not an arrow or spell, or one under way) or
a failed move's status otherwise. Kiln remembers the activated cell per player and slot for the player's session only (it
forgets it when the player leaves or the world stops), and checks it still holds that item before moving it back. Each step runs on the tick thread as the storage's mod, also when the
call came from Kiln itself (a HUD pick): a mod that unloads meanwhile drops the rest.

## Equipment layouts: gear in and out of a storage in one transaction

Since 0.2.0-dev.32.1 `Items.EquipLayout` changes a player's worn gear together with cells of the player's own storages (and
backpack) in one inventory transaction, with declared return cells, explicit empties and an all-or-nothing result, also
with a full backpack (GitHub issue 168): [items.md "Equipment layouts"](items.md#equipment-layouts-kilnitemslayout-since-020-dev321).
The saving rule there: both halves are captured by the next save; `Status.Paired` after a rejoin says the copies matched.

## Capability and client boundaries

Check `PlayerStorage.Available` or `Capabilities.Why(PlayerStorage.Capability)`. Required missing hooks/layout facts,
wrong side, missing service, or a fault refuse storage instead of guessing engine state. See [caps.md](caps.md).
The native `items.storage.persist` rows are exclusively for Kiln.Saves, not mod persistence APIs.

Storage needs its client inventory guard: a link in Kiln's hook registry after `gameplay/DeliverEvents` that refuses
every client action of `PlayerInput.fromClient` naming a storage holder, page or item (found through the game's
reflection; the nine inventory-addressed actions must all be there). Without it `items.storage` is unavailable
(`symbol-missing`) and the text says which check failed: the sigdb feature `players.client_action_hold`, the symbol, the
live code, the reflected action or field that did not resolve, or the hook registry's result. A `DeliverEvents` that
another Kiln component already linked is fine: the guard joins that chain. One that another module hooked or patched
outside Kiln's registry (before Kiln started, or under Kiln's own detour) is refused: the text names the module its jump
leads to (through a hook's relay), says to remove that mod or loader and restart, and ends with the bytes Kiln saw.
shroudlink's own core (`steam_api64.dll` on a server, `shroudlink_core.dll` next to a client) hooks `DeliverEvents`
itself; Kiln runs shroudlink mods without it ([shroudlink](../engines/shroudlink.md)).

Server storage availability does not imply a joined client can read it: the client copy below is a separate row.

## The client copy and the HUD's ammunition lists

The owner's game holds a read-only copy of that player's storages: `PlayerStorage.Client.Rows(fullKey)` (one
`PlayerStorageRow` per slot that holds something: key, index, item, count, level, and flags: the item's `AmmoKinds` by
the server's item catalog, 1 arrows, 2 a spell, 0 anything else; a game that joined another's world has no catalog of its
own, `Items.Get` answers null there) and `PlayerStorageClientChangedEvent` (one per storage whose rows changed, also when
it went or the game left the world; tick thread: the main thread of a joined game, the server thread of a hosting one). Capability `items.storage.client`:
available where Kiln's channel is open (both sides), unavailable (`service-missing`) without kiln.net. It does not
depend on `items.storage`: a game that joined another's world has no storage of its own but gets its copy.

Channel `kiln:storage` v1, opened by Kiln on both sides, not required (a game without it, or without Kiln, joins as
before and is sent nothing):

| Message | Direction | Fields |
|---|---|---|
| 1 Update | server → client | view (random per player session, nonzero), seq, then per storage: full key, slots, rows (slot, item, count, level, flags: the item's `AmmoKinds` by the server's catalog) |
| 2 Ack | client → server | view, seq of the update the game applied |
| 3 Pick | client → server | full key, kind (1 arrow, 2 spell), item |
| 4 Cells | server → client | view, seq, then up to 4 cells: equipment slot (12 ranged weapon, 14 arrow, 15 spell, 16 bait), the storage slot it selects (page entity and index), the item there. Since 0.2.0-dev.32.37 (GitHub #186); a game without it ignores it |
| 5 Sheet | server → client | view, seq, the outcome of the player's last pick, then up to 32 [extra equipment slots](../modding/inventory.md#extra-equipment-slots) (`ExtraEquipmentSlot.FullId` = `mod:slot`, display name, group, icon item, the item there with count and level), then up to 256 backpack choices (item, count, level, a mask of the slots it fits). Since 0.2.0-dev.33; a game without it ignores it |
| 6 Pick | client → server | view and seq of the sheet shown, slot index, choice index (-1 takes the slot's item back to the backpack). Since 0.2.0-dev.33 |
| 7 Ack | client → server | view, seq of the sheet the game applied. Since 0.2.0-dev.33 |
| 8 Chunk | server → client | view, seq, part index, part count, length and slice of an Update whose encoded bytes exceed the channel's message limit (for example when `network.json` lowers `maxMessageBytes`). Reassembled whole and validated with message 1's rules; a game without it ignores it |

- **Owner only, whole set, on change.** About four times a second the server builds each player's rows from their
  ready storages (any mod's, `Items.PlayerStorages.Of` + `Items.Read`) and sends that player the whole set when it
  differs from the last one sent. A game without the channel is skipped before anything is read. A hosting game's own
  player gets the rows straight into its copy; when its world stops (`ServerStoppingEvent`) that copy empties, and the
  views, the picks its HUD queued and the pick rates go with the world.
- **Delivery.** An update not acknowledged after 5 s is sent again, each wait doubling up to 60 s. The game drops an
  update of its view whose seq is not newer than the one it applied, and starts over when the view changes.
- **Cells (charge and draw time in place, GitHub #186).** In the same pass the server reads which of the player's
  equipment slots 12, 14, 15 and 16 select a non-empty slot of the player's own storages (`Items.Equip` with
  `EquipOptions.InPlace`) and sends that set on a change, again every 5 s while it is not empty, and once more 5 s
  after it emptied (no ack; the newest of a view wins, an older one is dropped). The cells come from the same reads of
  the storages as the rows. A storage page is a server entity the player's game does not hold,
  so the game's own lookup of the selected arrow or spell finds nothing there and its cast builder takes no charge or
  draw time (the server fires and debits normally). kiln.items on the player's game fills that lookup's empty answer from
  these cells: only for that equipment slot, only while the game's own selection names exactly that cell, and only
  where the game found no page at all (a world that holds the page, such as a hosting game's server world, answers
  itself, an emptied cell included) (docs/re/items.md section 27; sigdb feature `items.storage.ammo_lookup`,
  kiln.items.client v3 `storage_cells`). A hosting game's own player's cells go straight into its own lookup. Both the
  server and the player need Kiln 0.2.0-dev.32.37 or later; with an older game the server's cells are ignored, and
  with an older server a newer game gets none.
- **Limits, checked on the game before anything is applied** (a broken update is dropped whole): at most 128 storages,
  1-64 slots each, 1024 rows in all, keys of the `<mod id>:<name>` form (128 bytes at most), rows in slot order inside
  the slots, no item 0, no count 0, nothing after the message but kiln.net's padding. An update is at most 32,665 bytes
  (sent as message 1 when it fits the channel limit, or split into message 8 chunks when `network.json` lowers
  `maxMessageBytes` below it).
  A sheet is refused whole when it has view or seq 0, an unknown outcome, more than 32 slots or 256 choices, a bad
  or repeated key, a label that is blank, holds a control character or is over 255 UTF-8 bytes, no icon, an item
  without a count (or a count without an item), a choice with no item, no count or a slot mask naming a slot the sheet
  lacks, or anything after it but kiln.net's padding. A sheet is at most 25,552 bytes; the channel's message limit is
  the larger of the two, so a game with an older Kiln may log the drop of a large update or sheet.
- **Equipment sheets.** In the same pass the server reads each player's extra equipment slots and the backpack items
  that fit them and sends that player the whole sheet when it differs from the last one sent, or after a pick finished.
  It is resent like an update until acknowledged (5 s, doubling to 60 s), so a game that ignores message 5 gets the
  same sheet again, in the end once a minute. A hosting game's own player gets the sheet straight into its copy, and its picks go into a queue for
  its own server tick (a game without kiln.net uses the same local copy); `ServerStoppingEvent` empties both. A sheet
  that names no slot is never sent to a player who had none.
- **Server-authoritative.** An Ack only stops resends. An equipment Pick (message 6) is a wish that names only a slot
  and a choice of the sheet the server last sent that player: view and seq must match, and the sender must be the
  same live session the sheet was made for. The server takes both cells from its own copy of that sheet, never from
  the game, runs one pick per player at a time, and moves the item with `Items.MoveChecked` only after the slot's own
  checks (restored, paired or `PlayerStorageSource.New`, nothing parked or quarantined, the filter, both cells
  unchanged since the sheet). Any
  other pick is dropped without a reply; an accepted pick's outcome comes back in the next sheet. An ammo Pick
  (message 3) is a wish too: it is read only for a storage whose own mod called `ProvideAmmo` on the server, at most
  4 a second per player (8 at once), and only when the item is in the sender's own storage and is ammunition of the picked kind; anything else is
  dropped and logged (at most once a minute per reason, whatever item or key the game sent). A repeat of a pick that is
  under way is ignored; a pick's outcome is logged on the tick thread.

`PlayerStorage.Client.ProvideAmmo(fullKey, kinds, options)` returns a `PlayerStorageAmmoProvider` and does both halves
of a quiver or spellbook, made in `OnLoad` on both sides:

- **Game client:** the storage's items the server marked as arrows or spells (its catalog's equipment slot type 6 or 7)
  become rows of `Ui.AmmoList` (`ui.ammo.list`), one per item with the counts of its slots added up, in slot order,
  Append unless `PlayerStorageAmmoOptions.Replace`. In Append the HUD shows the game's own row for an item the backpack
  holds too; since 0.2.0-dev.31.12 the storage's row of it is kept behind that row, so a pick of it once the backpack's
  stack has left goes to the server rather than to the game, which would find no stack and empty the slot (GitHub
  issue 145). With `PlayerStorageAmmoOptions.Activate` a picked stack moves out of the storage into the backpack, so the
  storage has a row of it again only once the client copy shows it back in the storage; a pick of it before that still
  goes to the game. They are asked for again when the copy changes. A pick (`ui.ammo.pick`) of an
  item of that storage goes to the server; a hosting game queues it for its own server tick. Without the HUD lists only
  the server half runs; `Shown` and `WhyNotShown` say so.
- **Server:** after the checks above, the first slot holding the item is equipped with `Items.Equip` as the storage's
  mod (with `EquipOptions.InPlace` when `PlayerStorageAmmoOptions.InPlace` is set), or swapped in with
  `PlayerStorage.Activate` when `PlayerStorageAmmoOptions.Activate` is set (`Activate` and `InPlace` are mutually
  exclusive). The outcome is logged (`player-storage: <key> pick by <player>: ...`).
- A mod provides only its own storages (`<its id>:...`), one provider per storage at a time. Disposing ends both
  halves; unloading the mod does too.

## Internal list contract and offline evidence

The raw ABI list can contain an **extra row with the original key** while returning parked records: `status=PARKED`,
`handle=0`, a nonzero temporary holder, 64 slots/8 pages. It can coexist with the normal `READY` or permanent `PARKED`
row; permanent parked rows have holder 0. Only one temporary holder exists per player. It remains discoverable through
the transaction and tracker notices until the next safe cleanup stage. Kiln.Saves uses the duplicate raw rows for
world-only InstanceData tracking, with separate live and temporary slot bands. The managed public enumeration filters
only the temporary row; it does not change the ABI layout or hide it from internal persistence code.

The TestKit fake covers registration, filters, ordinary holders, scripted restores/captures, parking, returns, and
death outcomes. It delivers returns directly and does not model temporary native return holders, tracker notices,
real item entities, the full record codec, actual character hooks, or the client mirror. Raw-table regression tests
cover the public enumeration boundary; Saves' separate fake tests cover live/temporary metadata bands. These are not
proof of the engine's transaction or restart behavior.

The client copy's tests (`PlayerStorageMirrorTests`) put a loopback in place of kiln.net: the real encoder, decoder,
copy, server passes and pick checks, the Cells message (wire limits, which storage slots are named, resends, the game's
view order, a hosting game's own cells), and the HUD half on the kit's fake `kiln.ui.ammo`. The kit itself has no
network. The native fill (which game answers are filled, the bytes written, the check of its layouts against the
build's reflection, the lock-free table) is `native/services/items/tests/storage_ammo_test.sh` (host, ASan/UBSan;
`KILN_TSAN=1` adds ThreadSanitizer).

Real-game unverified: holder exclusion from world snapshots/restarts; exact capture/rebuild and travel pairing; live
parked-return metadata tracking/cleanup; death transfers; external-cell ammunition debit, cycling, and client HUD slot
mapping (`EquipOptions.InPlace`); the client copy over a real connection; HUD rows from storage and their picks;
`Activate` and `InPlace` picks in a running game; the charge and draw time of a storage-selected spell or arrow in a real
client (the fill is checked on the host and against the static reads of all nine pinned builds only).

## Changelog

- **0.2.0-dev.33.33:** items only a server had are held for an admin (`/playerstorage list` and `release`) when the
  player's own copy replaces its storage for them; before, they were dropped. Items waiting for their mod come back
  with it even while held ones lie in the same list. More than 64 held stacks of one storage go to a further list
  (`mod:bag.held2`) that can be released too; before, they went to quarantine.
- **0.2.0-dev.30.8:** storage no longer switches itself off at start ("client inventory guard is unavailable"): the
  guard's reading of `PlayerInput.fromClient` stopped at its first member that is not an action (an enum), on dedicated
  servers and hosted worlds alike. The capability text now names the check that failed, and for a game function another
  mod hooked first, which module and what to do. Thanks Fuzen777 (kiln#135).
- **0.2.0-dev.32.37:** a spell or arrow selected in place in a storage (`EquipOptions.InPlace`) charges and draws on the
  player's game as from the backpack; it cast and fired with no charge time before (the client copy's Cells message,
  kiln.items.client v3). `Items.SelectedCell` (new) and `Items.CaptureSet` name a storage slot an equipment slot
  selects, plain stacks included. Thanks Fuzen777 (kiln#186).

## Read it back

What a mod sets here, it can read back by the same key (API contract, section 5; since 0.2.0-dev.33.23):

- `storage.Activate(player, index)` → `Items.SelectedCell(player, slot) == storage.Slot(player, index)`.
