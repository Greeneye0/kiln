# Inventories: moving items, container names, transfer rules

What `Kiln.Items` (kiln.items v3) gives a mod on top of give, take and read ([services/items.md](../services/items.md)):

- **Move** a stack, a quick stack or a move all between two inventories, **keeping the item's state**.
- Read the **name** a player gave a chest.
- **Rules and events** for the game's quick stack and move all (the R key, a Quick Stack Station): keep a slot, keep an
  item, deny a container, and report what happened.

Ported from [shroudlink](https://github.com/bjck/shroudlink) (MIT, bjck, v0.8.0): `move_stack`, `move_items`,
`chest_name`, and the `keep` and `on_transfer` inventory events. The licence text ships in `licenses/shroudlink-LICENSE.txt`.
Kiln reaches the same game functions by its own signatures (`sigdb/symbols/server.d/items.json`) and runs the moves inside
the game's own transaction, which shroudlink's host does not. Call the inventory transactions on the server tick thread.

## Persistent player storage (since 0.2.0-dev.30.7)

For a quiver, spellbook, or extra bag, use `Items.RegisterPlayerStorage`. Kiln owns the inventory pages and persists
their game item records separately, paired with the character save; the player's normal backpack and crafting do not
include them. `PlayerStorage.Store` and `PlayerStorage.Retrieve` use the moves below. Start with
[player-storage.md](player-storage.md); save/trust/removal limits are in the
[service contract](../services/player-storage.md). For a single wearable item, see [Extra equipment slots](#extra-equipment-slots).

## Moving items

```csharp
var sword = Items.Read(player)!.Slots.First(s => s.IsGear && !s.IsEquipped);
MoveResult r = await Items.Move(player, sword.Slot, chest);     // a whole stack
if (r.Succeeded) Log.Info($"entity {r.Changes[0].ItemEntity} is now in {r.Changes[0].To}");   // the same item entity

await Items.Move(chest, slot, player, count: 3);                // 3 of a stack
await Items.Move(chest, slot, player, toSlot: SlotId.Of(page, 2));
MoveResult all = await Items.MoveAll(chest, other);             // the game's own move all
MoveResult qs = await Items.QuickStack(player, chest);          // the game's own quick stack
foreach (var c in qs.Changes) Log.Info($"{c.Amount} x {c.Item} {c.From} -> {c.To}");
```

**State is kept.** The game's slot transfer hands the item entity (its level, upgrades, gem slot, durability) from one slot
to the next inside its transaction. A take followed by a give destroys the gear and makes a new one. After a move, the
item entity is the same, `ItemState.containedInSlotId` and `OwnerRelationship` name the new slot and inventory, and
players and the save follow, as after a drag and drop.

- `Move(from, slot, to, count = 0, options, toSlot)`: `from` and `to` are inventory owners (a player, a chest, a villager);
  `slot` is a slot of `from` as `Items.Read` lists it. `count` 0 is the whole stack, and gear is always 1. Kiln picks
  the destination unless you give `toSlot`: partial stacks of the item first, then the first empty slot.
- **Where a move into a player lands** (issue #109). A player's inventory links its equipment pages first, and before this
  fix a move without `toSlot` could put a stack into an empty equipment slot, where the player never sees it. Now, for a
  player or an NPC (`InventorySetup` flags), the search only uses the **backpack**: the Generic pages of the player's own
  inventory and the pages of the worn backpack (behind its Virtual link), in the order `Items.Read` lists them. It never
  uses equipment, currency or customization pages, nor the action bar unless you pass `MoveOptions.ActionBar`. A backpack
  that is not worn adds no pages. When nothing fits, the result is `NoRoom` ("no room in entity N's backpack") and nothing
  moves.
- **`toSlot` into a player** must be a slot the item may enter: a backpack slot (an action-bar slot only with
  `MoveOptions.ActionBar`), a currency-page slot for a currency item, or a worn equipment slot (`SlotSelection`) whose
  equipment type is the item's, to top up the worn stack (arrows onto the worn arrows, bait onto the worn bait). Anything
  else is `Refused` with the reason in `Message`, and nothing moves: an **empty** equipment slot (a move is no equip: use
  `Items.Equip`, the game's own path, which also marks the slot worn and moves a replaced backpack's contents), the
  backpack slot, a material into a ring slot, an equipment-page slot no equipment slot shows, a slot that is not the
  player's. A `toSlot` the item may enter but that is full or holds another item gives way to the backpack search.
- **Checked after the move.** A stack move is rolled back and `Refused` when any of it arrived outside the slots above, or
  left the slot without arriving anywhere, so `Done` always means the items are where the player can take them.
- Chests and other containers keep the old rule: every page, and a `toSlot` that is not theirs or does not fit gives way to
  the search.
- `QuickStack(from, to)` moves the stacks of `from` that `to` already holds a stack of. `MoveAll(from, to)` moves every stack
  that fits. Both run the game's own function, so everything it does for a player, it does here.
- **The ledger.** `MoveResult.Changes` says who gave what to whom (`From`, `To`, `Item`, `Amount`, and the `ItemEntity` of
  gear), in the order things left the source. `Done` and `Stacks` count all of it, `Changes` lists the first 16. It is worked out
  from the inventories before and after, so it is right for the game's own functions too.
- **Options** (`MoveOptions`): `DryRun` runs and rolls back (the result says what would move), `Equipped` lets a stack
  move take a slot a player has equipped or holds (default: refused), `ActionBar` lets it take from and fill a player's
  action bar and lets a move all take the bar along (default: the bar stays), `Silent` hides a quick stack or move all from
  transfer rules and events (for a handler that runs its own).
- **Status** is `Done`, `Partial` (only `Done` of `Requested` fit), `NoRoom` (nothing moved), `NotEnough` (`count` is more
  than the stack), `NoInventory`, `SlotChanged` (not a slot of `from`, or empty), `Refused` (equipped; the game refused;
  `Canceled` says a rule or handler did), `Unavailable`, `Dropped`. Game-side outcomes never throw.
- **Part of a stack** can be any amount (before 0.2.0-dev.33.29 one call stopped at 128 items). On a game build where
  Kiln cannot find the game's function for a chosen amount, one call still moves at most 128 items of part of a stack:
  `Move`, and `MoveChecked` without a destination, is `Partial`; `MoveChecked` into a named slot and `MoveWithin` are
  `Refused` with nothing moved. `Message` says so.
- A `QuickStack` is one game transaction of at most 128 slot transfers, one for each pair of stacks it merges. Only two very
  large inventories need more; it is `Refused` with nothing moved then, and `Move` can take the stacks one by one.
- It runs in the next sim step, in kiln.items' program, like give and take; the task completes on the tick thread one step
  later. A mod that unloads drops its callbacks. `Items.MovesAvailable` says whether this game build has it.

### Moving like a pickup (since 0.2.0-dev.32.11)
A plain move hands the stack over without the game's pickup notice: no "+N" popup, no PickupEvent, no item-obtained
knowledge, so a mod that reacts to the game's pickups (a loot leveler reading `ItemPickupEvent`) does not see it. Add
`MoveOptions.AsPickup` (where `Items.PickupMovesAvailable`) to `Items.Move`, `QuickStack` or `MoveAll` and a move into a
player that commits does so the way the game's own loot-all does: PickupEvent with the player as receiver and the container as
source, the popup, the knowledge. Slots, rules, ledger and statuses are the plain move's; a move that does not commit sends
nothing. To see every item that enters a player's inventories, whoever moved it, subscribe to `ItemsReceivedEvent` instead
([services/items.md](../services/items.md#items-received-since-020-dev3211)).

### More, fewer or other items from gathering (since 1.0)
`Gathering.OnReward` hands your mod every fresh reward before it is delivered: a crop, a blow on a tree or a rock, dug ground, a
broken barrel. Change the amounts, the items, or add one. Don't do this afterwards with `Items.Give`: a reward that lies on the
ground can be picked up by anybody, dropped and picked up again. The table of who gets what and when, and the examples, are in
[services/items.md](../services/items.md#gathering-who-gets-what-and-when-since-10).

### Replacing an item so other mods can follow it (since 0.2.0-dev.32.11)
A mod that swaps an item for another (a leveller's copy at the player's level, the next tier, a re-rolled piece) used to take
the old one and give the new one: two transactions, and to every other mod the new piece is just something `Created` that
nothing ties to what it replaced. A mod that tracks items (Auto Loot's salvage rules apply to looted gear only) then loses it,
or has to guess the pair by time. Do it in one call instead, and the new item's `ItemsReceivedEvent` names the old one:

```csharp
// the replacing mod: when a piece of gear arrives, give a levelled copy in its place
Events.On<ItemsReceivedEvent>(e =>
{
    if (e.Ref.IsNone || e.Mod == "my-leveller" || !Items.ReplacesAvailable) return;   // gear only; not our own copies
    _ = Items.Replace(e.Player, e.Ref, e.Item, gear: new Gear(Level: 30));         // the next tier: another ItemId
});

// a mod that follows items: whatever replaced an item it knows takes its place
var looted = new HashSet<ItemInstanceRef>();
Events.On<ItemsReceivedEvent>(e =>
{
    if (e.Kind == ReceivedKind.World && !e.Ref.IsNone) looted.Add(e.Ref);
    if (!e.Replaces.IsNone && looted.Remove(e.Replaces) && !e.Ref.IsNone) looted.Add(e.Ref);
});
```

- `Items.Replace(owner, old, item, count, gear, options)`: `old` is the exact item (a ref with its stamp), `item` the new one
  (the same item or another; gear comes one piece for one). It runs in one transaction: the old item is taken out of its slot
  and the new one created there (else in an empty slot), or nothing happens (`SlotChanged` when the item moved, went, or the
  ref is stale, or its gem slot appeared or went since the call; `Refused` when it is worn or held, or a gem sits in its gem
  slot). An empty gem slot is fine: Kiln checks it is still empty right before the take, and the new item gets a gem slot
  only by the game's own roll or `Gear.GemSlot`.
- `e.Replaces` is set only for an `Items.Replace`, and only when that transaction itself took exactly that item out of the
  same player's inventories, after Kiln checked the ref against the item in the slot and its stamp. It is never set for a
  take then a give, Kiln's re-creation of gear (gem sockets), or a `GiveEquip` over worn gear; a mod can trust it as far as
  it trusts its own refs. Match it against refs you kept (`Ref` of earlier events, slots, results), never against item ids.
- Check `Items.ReplacesAvailable` (an older Kiln: false; keep your take-then-give path for it). Reference:
  [services/items.md](../services/items.md#replacing-an-item-since-020-dev3211).

### Replacing a whole stack (since 1.0)
A timer that turns one item into another (food that spoils, ore that rusts) used to `TakeSlot` the stack and then `Give` the
new one: two transactions, and the player may eat from the stack in between, or the give finds no room after the take. Do it
in one call: the slot as you read it, the new item and its count.

```csharp
if (Items.StackReplacesAvailable && Items.Read(player) is { } inventory)
    foreach (var s in inventory.Slots)
        if (s.Item == freshMeat)
            _ = Items.ReplaceStack(player, s, spoiledMeat, s.Count);   // all of it, if it is still all there
```

- It runs at the next step in one transaction: the whole stack goes and the new item comes, in that slot first and then in
  empty slots (never on top of other stacks), or nothing happens. `SlotChanged` when the slot holds another item or another
  count by then (read it again next time); `NoRoom` when the new count does not fit, with the old stack still there.
- Plain stacks only: a slot with gear in it is `Invalid`, use `Items.Replace` for one piece of gear. For part of a stack,
  `Take` and `Give` stay the way.
- The new item's `ItemsReceivedEvent` is a give's (`Created`, your mod), with no `Replaces`: a plain stack has no ref.
- Check `Items.StackReplacesAvailable` (an older Kiln: false; keep your take-then-give path for it, and give the old stack
  back if the give fails). Kiln.TestKit's fake inventory runs it too. Reference:
  [services/items.md](../services/items.md#replacing-a-stack-since-10).

### Checked moves

`Items.Move` names its source by slot number: when it runs, it moves whatever is in that slot then. A move a player asked
for on an old view (a drag and drop in a mod's own inventory screen, a request that arrives twice) can then move another
stack, or another piece of gear. `Items.MoveChecked` (since 0.2.0-dev.31.30, mod API 0.2.28) takes the slots as a read
listed them and moves only while they still hold that. Detect it through `Items.CheckedMovesAvailable`:

```csharp
if (!Items.Available || !Items.CheckedMovesAvailable) return;    // kiln.items, and checked moves on this Kiln
var seen = Items.Read(player)!.Slots.First(s => s.Item == flint);   // what the player dragged
var spot = Items.Read(chest)!.Slots.First(s => s.IsEmpty);          // where they dropped it
MoveResult r = await Items.MoveChecked(player, seen, chest, 3, spot);   // exactly 3, exactly into that slot
if (r.Status == ItemsStatus.SlotChanged) { /* the view was old: send the player a fresh one */ }
```

- The source must still hold the item and the count it held, and gear the same item entity with the same stamp
  (`seen.Ref`). The destination, when you give one, must still hold what it held (an empty slot: still empty), and the
  whole count must fit there: nothing goes to another slot and nothing moves in part. Without a destination Kiln chooses,
  as for `Items.Move`, and a part may move (`Partial`).
- kiln.items checks this inside the move's own transaction, in the step the move runs, so nothing can change between the
  check and the move.
- `SlotChanged`: a slot changed (read again). `NoRoom`: the destination cannot take the whole count. `Refused`: as for
  `Items.Move`. Nothing moved then, in either inventory.
- The same request twice moves once: the second finds its source changed. A plain stack has no identity, so a stack of the
  same item and count put in its place passes.
- No options: equipped and held items and the action bar are refused, as by `Items.Move` without options.
- `Items.CheckedMovesAvailable` is false while moves are off (then `MoveChecked` is `Unavailable` and says why) and on a
  runtime whose kiln.items has no checked moves (`Unavailable`, saying to update Kiln). Gear also needs capability
  `items.instances`; without it a checked move of gear is `Unavailable`.
- Both members are mod API 0.2.28: a mod built against MDK 0.2.0-dev.31.30 or later asks for it, and a Kiln older than
  0.2.0-dev.31.30 (where neither member exists) refuses that mod cleanly at load. A mod that must also load on an older
  Kiln builds against an older MDK, finds `CheckedMovesAvailable` and `MoveChecked` by reflection and takes a missing
  member as false, as Flamebound Ledger does.
- The test kit does not model moves: offline, `CheckedMovesAvailable` is false and `MoveChecked` is `Unavailable`.

### One item between a player and a chest

Since 1.0, on the server tick, use `Items.MayAccessChest(actor, chest, checkLocks)` for a chest in either direction.
Only `Allowed` means yes. Use `Answer` in code and `Reason` for the player. Pass `checkLocks: true` to count an
`InteractionLock`, including one your mod added. Pass false to handle locks yourself. The read never pays a lock.

Here `actor` is a `Player`, `chest` is an `EntityId`, and `coatSlot` and `bagSlot` are the two selected `SlotId`s.
Keep the **same** refs and slots from when you showed the choice if the player replies later.

```csharp
if (!Items.Available || !Capabilities.Is(Items.InventoryKindsCapability)) return;
if (!Capabilities.Is("items.move")) return;
var access = Items.MayAccessChest(actor, chest, checkLocks: true);
if (!access.Allowed || !access.Chest.HasSerial) return;  // show access.Reason, or wait for a serial
var owner = ((PlayerRef)actor).Entity;
var coat = Items.Read(chest)?.Slots.FirstOrDefault(s => s.Slot == coatSlot && s.IsGear);
var bag = Items.Read(actor.Entity)?.Slots.FirstOrDefault(s => s.Slot == bagSlot && s.IsEmpty);
if (coat is null || bag is null) return;
MoveResult result = await Items.MoveChestItem(actor, access.Chest, coat, owner, bag);
if (!result.Succeeded) { /* show result.Message and refresh both inventories on the next tick */ }
```

To hide this choice on older runtimes, check `Items.ChestMovesAvailable`. To put the coat back, take a fresh
read and reverse the two owner and slot pairs. The move checks the login, the
group's inventory right, the chest's life and storage type, and both slot contents in one transaction. It moves
exactly one item into the selected slot or leaves both inventories alone. It does **not** check the interaction
lock again. Your mod chooses which chests are in reach and which base or other restrictions to apply.
See [chest access and moves](../services/items.md#chest-access-and-moves) for refusals and older versions.

### Moves within one owner

`Items.Move` and `Items.MoveChecked` move between two owners and refuse `from == to`. To rearrange one owner's inventory, as
a player's drag inside an inventory does (a mod's own backpack grid, a sorted chest), use `Items.MoveWithin` (since
0.2.0-dev.32.11, asked for by Flamebound Ledger). It takes both slots as a read listed them, like `MoveChecked`, and detects
through `Items.MovesWithinAvailable`:

```csharp
if (!Items.Available || !Items.MovesWithinAvailable) return;    // kiln.items, and moves within one owner on this Kiln
var bag = Items.Read(player)!.Slots;
var dragged = bag.First(s => s.Item == flint);                    // what the player dragged in the mod's grid
var dropped = bag.First(s => s.IsEmpty);                          // where they dropped it
MoveResult r = await Items.MoveWithin(player, dragged, dropped, dragged.Count);
if (r.Status == ItemsStatus.SlotChanged) { /* the view was old: send the player a fresh one */ }
else if (r.Status == ItemsStatus.Partial) Log.Info($"{r.Done} of {r.Requested} fit on that stack; the rest stayed");
else if (r.Changes.Count == 2) Log.Info("the two stacks swapped");
```

- What happens is what the game's own drag does (the same game function): an empty destination takes `count`; a stack of the
  same plain item takes what fits up to its max stack and the rest stays where it was (`Partial`, `Done` says how many; a
  full one is `NoRoom`); another item, or gear on either side, swaps with the whole source stack (`Done`; `Changes[0]` is
  the source stack going to the destination, `Changes[1]` the destination's stack going to the source slot), and part of a
  stack onto it is `NoRoom`. Gear keeps its item entity either way.
- Both slots must still hold what the read saw (empty: still empty; gear: the same item entity and stamp), checked inside
  the move's own transaction: `SlotChanged` otherwise, nothing moves, and a request sent twice moves once. After the move
  and before it is kept, Kiln reads the inventory again: anything but the expected result rolls it back (`Refused`).
- A player's backpack (its own pages and the worn backpack's) gives and takes anything. The action bar does too, as in the
  game's inventory, with `MoveOptions.ActionBar`; without it, it is `Refused`. Equipped things are always `Refused`: the
  equipment pages, a bow, arrows, spells or bait selected where they lie, and the item in hand (use `Items.Equip` and
  `Items.Unequip`). A currency page takes only currency. A chest or a station: every slot.
- Options: `DryRun`, `ActionBar`, `Silent`; others are `Invalid`. No pickup notice, and nothing counts as received: the items
  stay with the same owner.
- `Items.MovesWithinAvailable` is false on a Kiln older than 0.2.0-dev.32.11 (then `MoveWithin` is `Unavailable` and says to
  update Kiln) and while moves are off. Gear also needs capability `items.instances`. Offline, in the test kit, it is false.
- Details, statuses and the C side: [kiln.items, Moves within one owner](../services/items.md#moves-container-names-transfer-rules-v3).

## Using a consumable for a player (0.2.0-dev.30.3)

To make a player eat, drink or use a potion from code, put the item in one of their own slots and call
`Abilities.UseItem(player, slot)` (Kiln.Abilities, server, tick thread). The game then does what it does for a hotbar
use: the item's own sequence plays, one item is taken from that slot at the sequence's consume event, and the buff is
applied with the item's own values and time, so the player sees the same effect lines and timer as when eating by hand.
A remote chest list moves the stack in first:

```csharp
var moved = await Items.Move(chest, chestSlot, player, count: 1);
if (moved.Succeeded && moved.Changes.Count > 0)
    Log.Info($"eat: {Abilities.UseItem(player, moved.Changes[0].To)}");
```

The answer is an `ItemUseResult`: `Started`, or why nothing happened (`NotConsumable`, `NotOwnSlot`, `EmptySlot`,
`SlotChanged`, `NotAPlayer`, `Dead`, `NotReady`, `Busy` while another action or use plays, `ServerOnly` on a
joined client). The item is not gone at the call: `PlayerConsumedEvent` says when it went, and a `PlayerConsumeEvent`
handler or a block's `CanEat` can still refuse it, as for a hand use. Use it rather than `ApplyBuff` for food: a food's
buff type holds no numbers (148 foods share 16 buff types). Details, the checks and what a real game still has to
confirm: [kiln.abilities, Using an item](../services/abilities.md#using-an-item-since-020-dev303-mod-api-0213).

## Container names

```csharp
if (Items.ContainerName(chest) == "Ores") await Items.QuickStack(player, chest);
```

`ContainerName(entity)` is the text a player typed into the Rename button, or null. Only a renamed object has the game's
name component, so a plain chest has none. shroudlink finds the names by scanning the heap for their record layout. Kiln reads
the game's string table, the `CustomPlayerStringsSystem` singleton, and checks each record the same way and by its hash (the
id a chest carries is the FNV-1a 64 of the name). `Items.ContainerNamesAvailable` says whether the build has it; the
call throws `NotSupportedException` if not. It reads game memory: tick thread.

A name replicates and saves the way the game's own rename does.

### Renaming (since 0.2.0-dev.30.3)

```csharp
foreach (var chest in Items.FindInventories(InventoryKinds.Containers))
    if (Items.ContainerName(chest) is null) await Items.SetContainerName(chest, "Unsorted");
```

`Items.SetContainerName(entity, name)` does what a player's Rename button does, on the server and through the game's own
rename: the name replicates to every player, is in the next save, and shows in the game's Rename screen and in
`ContainerName` (GitHub issue #112, thanks Fuzen777). Mod API 0.2.13; capability `items.rename`;
`Items.ContainerRenameAvailable` is true where the server world runs (a dedicated server, or the game client hosting).

- **The name** is checked like the game's Rename field: at most 48 characters and 64 bytes of UTF-8
  (`Items.ContainerNameMaxChars`, `Items.ContainerNameMaxBytes`), no control character but tab, any script and emoji,
  kept as given (no trimming), no profanity filter. `""` clears the name (the server's rename does; the game's own field
  never sends an empty name).
- **Only a container**: an entity with an inventory of its own that is neither a player's nor an NPC's. A Flame Altar or
  another renameable object without an inventory is refused.
- **Refusals throw at the call**: `ArgumentException` (no entity, it does not exist, not a container, a name the field
  would not take; the message says which), `InvalidOperationException` on a game client joined to another machine's
  world, `KilnUnavailableException("items.rename")` on an older Kiln or an unknown game build.
- **The task** completes on the tick thread in the next step: `true` when the game took the name (also when the chest
  already had it), `false` when the rename could not run there (the chest went away, the game's table of 1024 different
  names was full, the world closed); the reason is in kiln.log. A mod that unloads drops its callbacks; the rename still
  runs.
- Names are set where the world runs: on a joined game client, let the server side of your mod do the rename.

Details and the native side: [services/items.md](../services/items.md#renaming-a-container-v9-since-020-dev303).

## One container's own settings

Since 1.0. `Containers` sets what **one** placed container takes, whether it is its base's crafting stock, and whether area
deposits go into it: a container block's, one of the game's chests, or a piece of furniture that got storage.

```csharp
private void MakeFoodChest(EntityId chest)
{
    var change = Containers.SetAccepts(chest, ItemSelector.Where("category", "food"));
    if (!change.Done) Log.Warn(change.Message);          // no container, or this game version has no filters
    Containers.SetCraftingStock(chest, true);            // stations of its base use what is in it
    Containers.SetAreaDeposit(chest, true);              // and the quick stack station fills it
    Log.Info($"{Containers.Of(chest)}");                 // what counts now
}
```

- **Null takes a setting off**: the container is as its kind again. Its own setting counts before its block's
  (`ContainerBlock.Accepts`, `CraftingStock`, `AreaDeposit`) and before the [`storage` registry](registries/storage.md).
- **Kept with the world**, for the mod that set it: back after a restart, resting while the mod isn't loaded, gone when the
  container is picked up or destroyed. `ContainerChange.Kept` says whether the world keeps it. Two mods that set the same thing on one
  container: the newer one counts, and the other when that mod leaves.
- **The server checks player transfers.** A mod's own `Items.Give`, `Items.Move`, `Items.MoveAll` and the block's `DefaultLoot`
  bypass the filter. Call `Containers.Accepts(chest, item)` first to respect it. `ContainerRefusedEvent` says who was refused what.
- **What is inside stays inside.** A filter never moves or removes anything, and everything can be taken out.
- **Crafting stock and area deposits need a base** around the container; the answer's message says so when there is none.
- **Without the mod** its settings stop applying. With an older Kiln or without Kiln, the game's own chests still hold their
  items. The game can omit a mod's custom container and its contents when its template is missing. Keep a backup before switching.

A price for it, paid in the storage window: [`StockUpgrade`](world-blocks.md#a-container-that-takes-only-some-items-and-one-that-can-be-upgraded).

## Transfer rules and events

The game moves a whole inventory with two functions: quick stack, and move all. A player's R key and a Quick Stack Station
reach them (the station once per chest). So does `Items.QuickStack` and `Items.MoveAll`. kiln.items hooks both, but only once
you ask:

```csharp
using var lock1 = Items.Transfers.Keep(slot);               // this stack stays in the source (a locked slot)
using var lock2 = Items.Transfers.KeepItem(torch, player);  // stacks of this item stay in this player's inventory
using var closed = Items.Transfers.Deny(vault, TransferKinds.QuickStack);   // no quick stack into or out of the vault

[Subscribe]
void OnTransfer(InventoryTransferEvent e) =>
    Log.Info($"{e.Kind} {e.From} -> {e.To}: {e.Moved} item(s), {e.Kept} kept{(e.Canceled ? ", canceled" : "")}");
```

- **Rules are data.** The game runs a transfer on a worker thread inside the sim step, where managed code cannot run, so
  a rule is read there without calling you. `Keep` and `KeepItem` hide the stacks from the game's transfer while it runs (their
  count reads 0, then is put back); `Deny` skips the transfer, and the caller is told it moved nothing. A rule lives until you
  dispose it or your mod unloads. At most 256 are active.
- **The event** is posted on the tick thread in the Pre after the step the transfer ran in, while a handler subscribes. It is
  not cancelable: it already ran. `Moved` is counted from the inventories, `Kept` counts the stacks your rules hid, `ByMod`
  marks `Items.QuickStack` and `Items.MoveAll`, `Player` is whichever end is a player. Dry-run moves emit no event;
  their result still says what would move, with the transfer rules evaluated.
- **To decide per transfer on the tick thread**, cancel the client's action before the game runs it: the client's
  `inventoryTransferAction` arrives as `PlayerClientActionEvent` (Kiln.Players), which holds it one step and can `Cancel()`
  it. `Items.Transfers.ParseAction(e.Payload)` reads it: `RefillStacks` is a quick stack, `MoveAllStacks` a move all, neither
  is one stack from `SourceSlot` to `TargetSlot`. That works on a dedicated server, not for a Quick Stack Station.
- **Cost.** Nothing is hooked until the first rule or subscriber. After that, with nothing registered, a call reads one flag
  and passes through. The hooks are never removed (below). `Items.Transfers.Status()` counts the calls it saw.
- **The sort** (Sort Inventory, since 0.2.0-dev.32.1): a `Keep` or `KeepItem` stack stays in its slot when the game sorts that
  inventory, and the sort puts nothing over it; the other stacks are sorted around it. `TransferKinds.Any` (the default)
  covers the sort, `TransferKinds.Sort` is the sort alone. An empty kept slot keeps nothing (a sort may fill it). `Deny`
  does not stop a sort (it moves nothing in or out): cancel the sort with `ContainerActionEvent` (Kiln.Gameplay), and
  `Deny(container, TransferKinds.Sort)` is an `ArgumentException`. A sort posts no `InventoryTransferEvent`.
  `Items.Transfers.SortKeepsAvailable` is false on a Kiln before 0.2.0-dev.32.1 (its sort ignores keep rules) or on a game
  build without the sort's hook points.
- **A world a player hosts** (since 0.2.0-dev.32.1): the rules work there as on a dedicated server. The hosting player's game
  runs each transfer twice, as its server and as its own prediction; only the server's is the real one, and the prediction's
  copy is left alone. Before 0.2.0-dev.32.1 the first such copy turned the rules off for the session.
- **Quick Stack Stations, the R key and Move All** follow the same rules from the first transfer after loading a world.
  Through 0.2.0-dev.32.38, any of them could turn the rules off until restart. If `Items.Transfers.Status().Detail`
  says "its Fuel accessor word is null", update Kiln on the host.
- **`Items.Transfers.Available`** is false where the rules cannot work: a game build without the hooks, an older Kiln, or a
  server-world transfer whose layout kiln.items does not know (the hooks then pass through until a restart, and
  `Items.Transfers.Status().Detail` names the check that failed). Read it live; a rule added then throws
  `NotSupportedException` with that reason.

### Native handlers (shroudlink's `keep` and `on_transfer`)

A native plugin can decide per transfer, synchronously, as shroudlink's mods do: `transfer_listen` (kiln_items.h). The handler
runs inside the game's call, before its transfer, on the game's worker thread, and can read inventories, keep slots, move
stacks itself and cancel:

```c
static void on_transfer(const KilnItemsTransferEvent* ev, const KilnItemsTransferHost* host, void* user) {
    KilnItemsSlot slots[256];
    uint32_t n = host->read(ev->ctx, ev->from, slots, 256);
    for (uint32_t i = 0; i < n; ++i)
        if (slots[i].item == TORCH) host->keep(ev->ctx, slots[i].slot);        /* never quick stack torches away */
    host->move(ev->ctx, sorted_slot, ev->to, 0);                              /* a stack of its own first, state kept */
}
it->transfer_listen(owner, on_transfer, NULL, &handle);                     /* it = the kiln.items table, v3 */
```

Keep it short; it must not block, and must not call kiln.items' tick-thread functions. `host->move` never takes a player's
equipped or held items and never fills a player's action bar. `host->keep` ignores slots outside the source inventory,
including destination slots. A faulting handler is skipped and logged. A mod's dry-run move (`KILN_ITEMS_MOVE_DRY_RUN`) also runs
the handlers (not when it is also `KILN_ITEMS_MOVE_SILENT`), with `KILN_TRANSFER_DRY_RUN` set in `ev->flags`. Everything is rolled back afterwards: keep and cancel as
usual (so the dry run predicts the real move), but do not count it, log it or change anything outside the transfer.

`transfer_end` and `cancel_owner` invalidate callbacks even in a registry snapshot already being delivered. Outside a
transfer callback they wait for callbacks already running, so their code and userdata can then be released. Inside a
transfer callback cancellation does not wait: already-running callbacks may finish. Keep their code and userdata
alive until those callbacks return, or drain again from outside all transfer callbacks before freeing or unloading.

## Next to shroudlink

kiln-shroudlink hosts shroudlink's own server core, which hooks the same two functions (`quick_stack`, `move_all`). Both can be
installed, in either order. kiln.items hooks through [kiln.hooks](../services/hooks.md), whose one detour per function copies a
jump already at the function's entry into its trampoline; shroudlink's detour library does the same on top of ours (it matches its pattern against the exe file when the
code in memory is already hooked). Each runs once per call. Neither is ever removed: a hook taken down under another
one would take the other down with it, so kiln.items leaves its hooks in for the life of the process and ends rules, handlers
and reports with a flag. Removing shroudlink's mods never touches Kiln's hooks.

Lab switch: `KILN_ITEMS_HOOKS=early` installs Kiln's hooks at load, before kiln-shroudlink starts, to try the other order.

## Data on one item (`InstanceData`)

A mod can keep a value on one particular item (this sword, not "a sword", and not its slot), and the value stays with
that item when it moves, when the world saves, and after a restart. The API is in Kiln.Saves
([services/saves.md](../services/saves.md), "Instance data"); the items come from Kiln.Items' item instances
([services/items.md](../services/items.md), "Item instances (v4)"). Sample: `mods/samples/ItemData` (`/notch` on the
weapon in your hand).

```csharp
public sealed class Notches { public int Count { get; set; } }

private InstanceKey<Notches> _notches = null!;
public override void OnLoad() => _notches = InstanceData.Key<Notches>("notches");   // one typed key per kind of value

// an ItemInstanceRef: Items.Held(player), Items.Equipped(player, slot), Items.Read(holder).Slots[i].Ref, a give, take or move result
void Notch(ItemInstanceRef sword) => sword.Get(_notches).Count++;   // the live object; saved with the world
```
`Get`, `TryGet`, `Has`, `Set`, `Remove` on the item; `InstanceData.All(key)` lists the items that carry it in this
session, `InstanceData.Parked(key)` the records waiting for their item or set aside, with the reason. Three events
report what happens to stored data: `InstanceDataRestoredEvent` (back on its item after a load or a join: `Exact` or
`Moved`), `InstanceDataParkedEvent` (waiting: the holder is not loaded, or the player left) and `InstanceDataLostEvent`
(`Destroyed`, `Unmatched`, `Ambiguous`). Admins list everything with `/instances [player|entity]`. A record set aside
(or still waiting) can be put on an item by the mod that owns it, `InstanceData.Claim(parked, item)`, or dropped,
`InstanceData.Discard(parked)` (dev.27); an admin does it with `/instances claim <record> <player|holder> <flat slot>`
and `/instances discard <record>`.

A `Persist.Carried` value (since 1.0.0, below) can be set aside for another reason: the player brought it from another
world, and this world did not take it, because both worlds changed the value since they last agreed. `Parked` lists it
like any other record. Your decision counts in both worlds: `Claim` says the offered values win, `Discard` says this
world's win. Once every record of that offer is claimed or discarded (other mods' parts too), the player takes this
world's values along, and the other world replaces its own with them at the character's next visit. If the other world
was played on since, it keeps its own values and gets an offer to decide about. So do not discard these records just to
clean up: on a world that has no value of its own, a discard removes the player's for good. Look at `Value` first
([saves.md](../services/saves.md#carried-values-persistcarried)).

### Showing a value in the player's game (dev.27)
(dev.28: to draw such a value in the game's own item detail view, slot bar or held indicator, or to list it in Kiln's
Item details window, see `Ui.Values` in [../ui.md](../ui.md#values-in-the-games-own-ui-dev28). A synced value is keyed by
the server's entity. `UiItemView.ServerEntity` was `EntityId.None` in dev.28; a provider added with
`Ui.Tooltip.AddInstanceLines`, `Ui.Tooltip.AddInstanceValues` or `Ui.Values.InstanceItemBar` (GitHub issue 249;
`AddLines`, `AddValues`, `Ui.Values.TooltipLines`, `ItemBar` and the other bars are told the item's type only) now gets,
in a **detail view**, the server's entity of an item in the
local player's or the open container's inventory (`InstanceData.Synced(item.ServerEntity)` is that item's copy), and
`EntityId.None` for any other holder, an item the last frame did not draw, a plain stack and a synthetic detail, where a
provider that needs one item's instance passes; see [Identity](../ui.md#values-in-the-games-own-ui-dev28).)

A value stays on the server unless its key says who may see it. `Sync = InstanceSync.Holder` sends it to the player who
holds the item, `InstanceSync.Nearby` also to every player within `NearbyRadius` metres of the item's holder (another
player, a chest). The mod then runs on both sides (`"side": "both"`): the same `InstanceData.Key` line declares the key
on the server and in the game, and the game reads the server's copies.

```csharp
_notches = InstanceData.Key<Notches>("notches", new InstanceKeyOptions { Sync = InstanceSync.Holder });

[Subscribe]   // in the player's game: a copy arrived, changed, moved or went
private void OnSynced(InstanceDataSyncedEvent e)
{
    if (e.Mod == Context.Info.Id && e.Change == InstanceSyncChange.Set && e.Item.TryGet(_notches, out var n))
        Hud.Toast($"{n.Count} notch(es) on the item in slot {e.Item.FlatSlot}");
}
```
`InstanceData.Synced()` lists every item this game has copies for, `Synced(entity)` and `Synced(entity, key)` read one
(any thread, so a UI frame may call them). A copy says which item it is by the server's ids: the item entity, the holder,
the flat slot, the item type, and `Own` (this game's player holds it). Kiln keeps the copies current through `Set`,
edits of the live object, `Remove`, moves, gifts, chests, losses and claims, and sends a joining player the whole set.
A player without Kiln, with an older Kiln, or without a mod that reads synced values gets nothing and notices
nothing; a value never goes to a player its key does not name. An update lost on the network is made good (the game
acknowledges what it takes, and starts over with the whole set after a loss). Limits (64 KB per value, 96 KB per
update with the rest following a quarter of a second later, 4,096 items per game), the wire format and what is proven are in
[services/saves.md](../services/saves.md#on-players-games-dev27). The sample `mods/samples/ItemData` shows its notch
count this way.

**Showing it on the item's slot (0.2.0-dev.30):** `Ui.Inventory.Mark(item, mark)` draws a mark over the slot the
game draws for that item (backpack, chest, hotbar), and `Ui.Inventory.OnClick` gives your mod a click on a slot with the
item's entity id (the server's id of it), for example to mark it on the server: see [../ui.md](../ui.md#the-games-inventory-slots-020-dev30).
Lines in the game's own item tooltip come with `Ui.Tooltip` (the equipment work); until then a mod shows a synced value in
Kiln's Item details window, a screen of its own, a HUD line or a notice.

### Which API
| The thing | API |
|---|---|
| an item with an item entity of its own: gear, tools, a watering can, wherever it is (a chest, a backpack, the action bar, worn, a tombstone) | `InstanceData` |
| a plain stack (wood, arrows): it has no item entity, so there is nothing to keep data on | none |
| a placed object (a chest itself, a station, a prop) or a creature | `EntityData` |
| a player | `PlayerData`, or `CharacterData` per character |

`EntityData.IsPersistent(itemEntity)` stays false: an item entity has no position, and `EntityData`'s
template-and-position identity once bound a tag to the wrong sword after a restart (dev.20). Use `InstanceData` for
items.

`Sync` says which players get a value on their game (above); `Persist` says where a value is kept. `Persist.World` (the default) keeps the value on this world's save, the item in a
player's inventory included. `Persist.Session` keeps it until the server stops. **`Persist.Carried`** (since 1.0.0, for
a mod made for mod API 1.0.0 or later) travels with the character between worlds on the player's own Kiln; a mod made
before (`kilnBuild.api`, else its `apiVersion` floor) gets `KilnUnavailableException` and keeps `Persist.World`. The values on a
joining player's items wait (up to 15 s; "try again") until the visit's copy is decided; `InstanceData.CarriedStatus(player)`
says per player whether they travel now and why not ([saves.md](../services/saves.md#carried-values-persistcarried)).
The value is stored on the carrier's own machine, readable and editable there, even with `Sync = InstanceSync.None`
(`Sync` only decides who sees the live value). Never put secrets, ownership or currency in it. A paid change takes your own.

### How a value finds its item again
The game keeps no id for an item: every load and every join makes new item entities from compact save records. Kiln
writes, at each save, where each item with data is (its holder and slot), the fields of its save record (item id,
level, perks, gem, dye) and the holder's whole list of items. After a load or a join, per holder:
- the holder is exactly as it was saved and as the loader made it: each record goes to the item in its own slot, two
  identical items included;
- otherwise a record goes to an item only if that item is the one item of the holder with those fields, wanted by no
  other record (`Exact` in its slot, `Moved` elsewhere);
- when that is not certain (two identical items in a holder that changed, a holder found twice within its radius, a
  record without the holder's list), every record concerned is **set aside**: reported (`Ambiguous`), listed by
  `Parked` and `/instances`, kept, and never attached by itself, not in a later session either (a mod claims or
  discards it: `InstanceData.Claim` / `Discard`). Since 0.2.0-dev.32.18 a save that could not read a player's inventory
  sets aside only the records whose item it did not read there either, and the records an earlier Kiln set aside, or
  saved, after a single-player quit come back by themselves when certain ([saves.md](../services/saves.md#players-which-file-comes-back));
- a record whose item is not there waits until the item comes back or a mod or an admin claims or discards it;
  `SessionsMissed` ("missed" in `/instances`) counts the sessions that left it waiting: its holder or its item was not
  found, or the holder's items could not be read. Kiln never drops it for missed sessions (since 0.2.0-dev.33.16; before,
  after 3 sessions, `Unmatched`). Only the cap of 256 records per holder and mod pushes the oldest out (`Capped`). A
  player's records wait for the character's next join.

**The one case nobody can detect:** two items with equal save records swapped while no Kiln was watching (in another
world without Kiln, or edited offline), with nothing else in the holder changed; or an item taken away while no Kiln
was watching and a look-alike put in its place. Both look exactly as if nothing had happened.

**So two identical items trade their data when they were swapped where Kiln did not see.** Two items with equal item
id, level, perks, gem and dye, and the same durability and fuel, whose slots were swapped in another world, or anywhere
Kiln did not see, come back by slot on the newest exact load, and the two items trade their data. Nothing reports it.

Caps: 256 records per holder per mod (on an item, waiting and set aside together; the oldest waiting or set-aside go
first) and 64 KB per value as JSON (`Set` throws `ArgumentException` above it). A destroyed item (trash, crafting, taken
away) drops its data at once with `Destroyed`.

**When a player leaves** (the order in the game, server 26430253): from the menu, the game saves first (Kiln writes the
character's records in that save), kiln.players reports the leave, and only then are the player's item entities
destroyed, so the records wait with the character for the next join. After a crash or a lost connection there is no
leave save: the client keeps the character file of the last world save it received, and Kiln compares the inventory
that comes back with every state the client may have kept. A server shutdown takes everyone at once. A world hosted
offline (single player) quit from its pause menu runs its leave save and its shutdown save in one step after the player
entity went; since 0.2.0-dev.32.18 that shutdown save no longer counts as a state, so the data comes back at the next join
(before, it was set aside at every quit).

### An item's own id (`ItemUid`, since 0.2.0-dev.32.35)
A mod that keeps its own data about single items (upgrades, a name, XP, who it is bound to, a loadout) can key it by the
item's id instead of storing it on the item: `item.GetUid()` gives the item an id the first time it is asked, and the same id
from then on, wherever the item goes.

```csharp
public sealed class Upgrades { public Dictionary<ItemUid, int> Levels { get; set; } = []; }

void Upgrade(ItemInstanceRef sword)                              // on the server, tick thread
{
    if (!Capabilities.Is("saves.instance_data") || !Capabilities.Is("kiln.saves")) return;
    var id = sword.GetUid();                                     // drawn now if the sword has none
    var data = WorldData.Get<Upgrades>("upgrades");              // an ItemUid is its text in JSON, also as a key
    data.Levels[id] = data.Levels.GetValueOrDefault(id) + 1;
}

[Subscribe]
private void OnIdLost(ItemUidLostEvent e)
{
    if (e.Reason != InstanceLossReason.Ambiguous && Capabilities.Is("kiln.saves"))
        WorldData.Get<Upgrades>("upgrades").Levels.Remove(e.Uid);   // gone for good (Ambiguous: set aside, may come back)
}

// the mod's own data says which item an id belongs to: a set-aside id goes back on that item (this mod declares no InstanceKey)
void PutBack(ItemInstanceRef item, ItemUid uid)                  // on the server, tick thread
{
    if (!Capabilities.Is("saves.instance_data") || !Capabilities.Is("kiln.saves")) return;
    var parked = InstanceData.ParkedUids().FirstOrDefault(p => p.Uid == uid && p.State == ParkedState.SetAside);
    if (parked is not null && !InstanceData.ClaimUid(parked, item).Ok)
        Log.Info($"{uid} stays parked");                         // the item has an id already, or another item waits with it
}
```
- **The calls** (server side, tick thread): `item.GetUid()` (draws one when the item has none), `item.TryGetUid(out id)`
  (reads it, draws nothing), `InstanceData.FindUid(id)` (the item that carries the id now, or null: its item went, waits,
  was set aside or is not matched yet after a load), and for the ids that are on no item `InstanceData.ParkedUids()`,
  `InstanceData.ClaimUid(parked, item)` and `InstanceData.DiscardUid(parked)` (below). An id is a random 128-bit value (a
  version 4 GUID) Kiln draws on the server, never made from a slot, an entity id or the item's fields.
- **How it follows the item.** The id is a value of Kiln's own on the item's instance record, so everything above holds for
  it: moves Kiln sees (a chest to a player and back), saves, restarts, `kill -9`, a leave and a rejoin, and after a load it
  goes back only to the item that certainly is it. Three events say what happens to it, as InstanceData's do:
  `ItemUidRestoredEvent` (on its item again: `Exact`, `Moved`, or `Claimed`), `ItemUidParkedEvent` (waiting: its chest's
  area is unloaded, its player left, no item of its holder fits yet; `FindUid` says null meanwhile) and `ItemUidLostEvent`
  (`Destroyed`, `Unmatched`, `Capped` and `Discarded`: gone for good, never on another item; `Ambiguous`: set aside and
  kept). InstanceData's own events, `Parked` and `All` never name Kiln's ids.
- **Never shared.** Records are never copied: a crafted, copied, duplicated or replaced item (`Items.Replace`) is a new item
  with no id until asked, and then another one; two identical items have two ids. Should a load (an edited or damaged save),
  a claim or Build's undo ever put an id a live item carries on a second item, it stays on the first: the second copy is set
  aside (`Ambiguous`), stays in its record, or the undo's item data is refused.
- **Set aside, then claimed.** A set-aside id is kept and never put on an item by itself. A claim of its record
  (`InstanceData.Claim`, `/instances claim`) takes the record's id along when the item has no id of its own, no other item
  carries it and no other record (or item whose player is leaving, not decided yet) waits with it for its own item
  (`ItemUidRestoredEvent`, `Claimed`); otherwise the id stays in the record. `/instances` shows every id (`id=<guid>`), so an
  admin can find the record of a mod's id.
- **A mod that keys only by the id** declares no `InstanceKey`, so `InstanceData.Parked` has nothing to list for it and
  `InstanceData.Claim` has no key to act for. Three calls (server side, tick thread, since 0.2.0-dev.32.35) do for it what
  the admin's command does for a record that holds an id, in the same code: `InstanceData.ParkedUids()` lists every saved
  record that holds an id (`ParkedItemUid`: `Uid`, `State` (`Waiting` or `SetAside`), `Item`, `Holder`, `Character`,
  `FlatSlot`, `Reason`, `SessionsMissed` and `RecordId`; the shape of `ParkedInstance<T>` without a value;
  `SessionsMissed` counts the sessions that left it waiting: its holder or its item was not found, or the holder's items
  could not be read);
  `InstanceData.ClaimUid(parked, item)` puts one on the item you name (the example above does it for an item the mod knows
  is the right one) and answers an `ItemUidClaimResult` (`Ok`, `Reason`); `InstanceData.DiscardUid(parked)` drops it for
  good. After a damaged or edited save one id can have two records: the set-aside copy is listed too, while the other item
  carries the id (`FindUid` finds it) or its record waits; `ClaimUid` refuses that copy, and `DiscardUid` drops it with no
  `ItemUidLostEvent`, because the id is not lost. A claim raises `ItemUidRestoredEvent` (`Claimed`), a discard `ItemUidLostEvent` (`Discarded`). `ClaimUid` is
  refused (`Ok` false, nothing moves, the id stays parked, `Reason` says why) when the item has an id of its own already,
  when a live item carries the id (only a damaged or edited save gives one id two records: the first item keeps it), or when
  another record, or an item whose player is leaving and is not decided yet, waits with the id for its own item. Only the id
  moves or goes: other mods' values in the same record, and your own `InstanceData` values if you also have a key, stay
  parked. An id belongs to the item, not to a mod: every mod that asks for an item's id gets this one, so a claim or a
  discard acts for all of them, as `/instances` does. Which item an id belongs to is for the mod to know (its own data: an
  owner, a slot, a name); Kiln guesses nothing. An entry whose item is still being decided (its player is leaving: a few
  seconds) is listed as `Waiting` but cannot be claimed or discarded yet (`ArgumentException`); an entry that is not parked
  any more (claimed, discarded, matched or dropped since the list) makes `ClaimUid` throw `ArgumentException` and
  `DiscardUid` answer false.
- **On players' games:** nothing new is sent, and a game client in another's world has no ids (the calls throw
  `KilnUnavailableException`). A mod that needs the id in the player's game sends a value of its own keyed by the item
  (`InstanceKeyOptions.Sync`, above), for example the id's text. Players without Kiln notice nothing.
- **Limits, the same as for item data:** a plain stack (wood, arrows) has no item entity, so no id (`GetUid` on a none ref
  throws `ArgumentException`); two identical items swapped where no Kiln watched trade their ids (the one case nobody can
  detect, above); an id does not travel to another world (it is this world's, never `Persist.Carried`): the item is new there;
  an uncertain match after a load is set aside, never guessed. Where `InstanceData` keeps a value (the table in "Which API"
  above), an id is kept too.

### What is proven where
**Items in chests and other world holders are proven on a test server; items in a player's inventory wait for the
guided client pass.** On a lab server with a copy of a real world and no player (dev.26, `mods/tests/instances-test`):
two identical swords and their look-alikes, each with its own value, moved within a chest, between chests, swapped,
moved by the game's move all and by a move no hook sees, kept their own values after a stop, after `kill -9` between
saves and right after one, and after a restored backup; 1,000 tagged identical swords in 42 chests came back on their own
items after a restart; a mod that was not loaded for one boot found its values on its swords after they had moved;
whenever a holder had changed in a way Kiln could not follow, the records concerned were set aside. No item got another
item's value in any run. A lab cannot make a real player: a simulated player has no inventory, so the lab shows only that
a character's records wait across its leave, a rejoin in another slot and a restart, are listed, and attach to nothing.
Everything about items in a backpack, on the action bar or worn is in the checks below, which have not been run yet.

### Affixes
An item's perks are not stored on the item: an instance holds only how many perks it has and how many are unlocked,
and which perks those are comes from its item type, so two instances of one item can never have different perks. Rolled
affixes are therefore item data plus an engine that applies them, and since dev.27 Kiln has both:
[affixes.md](affixes.md) (`Affixes.Define`, pools, `pool.Roll(item)`; the rolls are item data of Kiln's own, they act
while the item is worn or in hand, and they go to the games of players near the item). A fixed set of perks can still
be its own item variant.

Enshwick (MIT) built the same idea first: at its
[alpha.13 commit](https://github.com/enshwick/enshwick/blob/945a1b8f0c9d1971679d9f3bc3dcecc127a5bcad/crates/internal/loader/src/item_data.rs)
item data is keyed by the item entity in a session and by its place (container and slot, or character and slot) on a
save, with ambiguous anchors kept aside; its affixes are rolled modifier bundles stored as that data and applied by its
own stat engine ([source](https://github.com/enshwick/enshwick/blob/945a1b8f0c9d1971679d9f3bc3dcecc127a5bcad/crates/internal/loader/src/stats/affixes.rs)).

### Client checklist for item data (guided checks, `mods/tests/instances-test/ClientChecks.cs`)
Join a server that runs `instances-test`, open the check list (Ctrl+Shift+F5) and run them (area "Item data"). The
`.before` / `.after` pairs span a leave, a crash or a restart. None of them has run yet.

| Check | You do | The server asserts |
|---|---|---|
| `instances.held-moves` | drag a new sword to the action bar, take it in hand, into a chest, back | `Items.Held` named it; every drag an `ItemMovedEvent` (`Observed`), one to the chest; the value stayed |
| `instances.twins-swap` | swap two identical swords by hand, both into a chest and back | each keeps its own value through every move |
| `instances.equip` | put on a piece of armour, take it off | `Items.Equipped` named it; equip and unequip as `Observed` moves; the value stayed |
| `instances.held-equipped` | hold a weapon, wear armour | lists `Items.Held` and every `Items.Equipped` slot: you compare |
| `instances.trash` | trash a marked sword | `Destroyed`, nothing parked |
| `instances.craft` | craft with a marked gear item as an ingredient (skip if no recipe takes one) | `Destroyed`, nothing parked |
| `instances.tombstone` | with the tombstone mode that drops everything, die and loot the sword back | moves to the tombstone and back as `Observed`; the value stayed |
| `instances.gift` (two players) | gift a marked sword to the other player | an `Observed` move to the other player; the value went with it |
| `instances.leave.before` / `.after` | leave through the menu, rejoin | each value in its slot; the leave save came before `Players.Left`, then each item parked (`PlayerLeft`) |
| `instances.move-leave.before` / `.after` | move a sword and leave within a second, rejoin | the value in the new slot |
| `instances.crash-swap.before` / `.after` | swap two identical marked swords by hand, close the game without the menu, rejoin | no leave save; each sword has its own value as the client's file has it, or both are set aside; never the other's |
| `instances.shutdown.before` / `.after` | stay in game while the server stops; rejoin after the start | each value in its slot |
| `instances.restart.before` / `.after` | leave, the server restarts, rejoin | each value in its slot |
| `instances.elsewhere.before` / `.after` | play the character in a world without Kiln, move one sword, swap the identical two, come back | the moved one found (`Moved`); the identical two set aside; never another's value |
| `instances.rejoin-ids` | run it right after a rejoin | nothing: logs each item entity id beside its flat slot (does a player's inventory load in slot order, as a chest's does?) |

**The sync (dev.27), `mods/tests/instance-sync-test`** (side `both`: the same mod in your game and on the server, or in
a world you host). Its client side shows every change of a copy as a notice and reports it back, so the check asserts
in code what your game holds. None of them has run yet.

| Check | You do | The check asserts |
|---|---|---|
| `instances.synced` | nothing: a sword is put into your backpack | your game has the channel; it reported `held = 7`, then `held = 8` after an edit without `Set`; the key without `Sync` never arrived; no start over in the next 12 seconds (the server hears your game's acknowledgements); hosted: `InstanceData.Synced` reads 8. You confirm the two notices |
| `instances.synced-moves` | drag the sword to another slot, into a chest, back out | your game reported the move with the slot the server reads, then the copy gone, then the value again |
| `instances.synced-rejoin` (joined) | leave through the menu, join again, run it | your game reported the value for the new item entity without anything being set |
| `instances.synced-nearby` (two players) | stand near the other player, then walk away | the other game reported `seen = 21` as another holder's item and never got `held`; gone once out of range |

## What was checked, and how

Lab `dev20-wp13` (a copy of the user's world, no player, game build 26430253, Wine):

| What | How |
|---|---|
| Whole-stack and part-stack moves, refusals, dry run | `items-test`: "move_stack: 9 wood logs moved", "move_items: 3 of 9 wood logs moved back", ledger lines |
| Gear keeps its state | `items-test`: the item entity is the same, `Level`, `PerkContainerNew`, `Durability`, `WeaponGemSlot` byte for byte, `ItemState.containedInSlotId` and `OwnerRelationship` updated |
| Quick stack and move all by the game's functions, with the ledger | `items-test`: the ledger puts both containers back slot for slot |
| Container names | The lab's self-test names a placed chest through the game's own rename path (`set_string` + `AddComponent`); `items-test` reads it back, checks the component against the FNV-1a 64 of the text, and after a save and restart reads it from the save |
| Container renames | `items-test` (since 0.2.0-dev.30.3, to run in the release's lab gate): renames a second container through `SetContainerName`, reads it back and checks the component against the text's id, shares the self-test chest's name and clears it again (the other keeps its name), and the refusals at the call. Offline: `native/services/items/tests/rename_test.cpp` (the text rules, the rename handler's steps against a fake string table), `managed/tests/Kiln.Items.Tests/ContainerRenameTests.cs` (the test kit) |
| A moved piece of gear survives a save | `items-test` phase 2 after a restart |
| Item attachment identity is safe | `items-test` tags two same-template swords before a restart: both are explicitly session-only, neither receives a positional tag afterwards; a saved chest restores its own attachment as a positive control. This is not persistent per-item data |
| Rules, reports | `items-test`: keep slot, keep item, deny, silent, the event's counts |
| Native handler in the game's own move all | the lab self-test: keep, a move of its own first, cancel; the ledger restores |
| Chaining with shroudlink, both orders | a shroudlink mod built from the vendored SDK, in `shroudlink_mods/`, keeps wood out of every quick stack: it runs once per call with Kiln's hook on top of it (default), and with Kiln's hook first (`KILN_ITEMS_HOOKS=early`) |
| Logic without the game | `native/services/items/tests/run.sh` (Wine): destination search, ledger, rules, name records, the hook against a fake inventory world, the hook chain in both orders, a faulting handler |

## Equipment sets: for this session only
`Items.CaptureSet`, `PlanSet` and `EquipSet` change a player's 20 equipment slots in one transaction (every slot or none;
[services/items.md](../services/items.md#equipment-sets-v6-since-020-dev29)). A set is scoped to this process, this
server world and this session of the player: keep it in memory, forget a player's sets when they leave, and do not save
it. After a restart, in another world or after a rejoin it comes back `StaleSnapshot` and nothing changes; Kiln never
re-resolves an old set onto items that look the same. The sample `mods/samples/equipment-sets` keeps a dictionary per
player:

```csharp
private readonly Dictionary<EntityId, Dictionary<string, EquipmentSet>> _sets = [];
public override void OnLoad() => Events.On<PlayerLeftEvent>(e => _sets.Remove(e.Player.Entity));
public override void OnUnload() => _sets.Clear();   // nothing for the next world or start
```

For a loadout that survives a restart, keep item types (as the Loadouts sample does with `Items.Equip`) or data on the
items themselves (`InstanceData`), and build a fresh set from what the player has when they ask.

## Extra equipment slots

Use `Items.RegisterEquipmentSlot` for one item the player wears, such as a charm or a second ring. Kiln draws
the slot on the Character tab: in a panel with the matching backpack items below it, or, for a player who uses the
full-screen Equipment Manager, as a box beside the game's own. The server mod declares the slot once
during `OnLoad`. Here `charm` is the `ItemId` supplied by your mod's item definition.

```csharp
private ExtraEquipmentSlot _charm = null!;

private void RegisterCharm(ItemId charm)
{
    if (!PlayerStorage.Available) return;
    _charm = Items.RegisterEquipmentSlot("charm", "Charm", charm,
        StorageFilter.Items(charm), group: "Accessories", order: 10);

    Events.On<ExtraEquipmentChangedEvent>(e =>
    {
        if (e.Slot != _charm) return;
        if (e.Current is { } worn)
            Log.Info($"{e.Player} is wearing {worn.DisplayName}");
        else
            Log.Info($"Charm slot empty or unavailable for {e.Player}");
    });
}
```

- Keep the mod id and slot id stable. The id follows [player storage naming rules](../services/player-storage.md#register-and-use).
  The third argument supplies the empty slot's item icon. Groups sort by name, then slots by ascending `order`
  and full id. Group and display name each take up to 255 UTF-8 bytes.
- The optional [filter](../services/player-storage.md#filters) accepts exact ids, categories and ammunition kinds,
  or `StorageFilter.Where` with a pure predicate compiled once over the server catalog. Omit it to allow any item.
  Use `_charm.Accepts(item)` to test the compiled rule.
- On the server tick, read `_charm.Equipped(player)` for the actual `InventorySlot`. A null result means empty or
  unavailable. Check `_charm.Status(player).Restored` for readiness. `ExtraEquipmentChangedEvent` compares slot
  reads on server ticks, including the first read of a restored item. A temporarily unreadable slot can also
  give a null `Current`. Use the move result to confirm an unequip before awarding anything. Clear per-session
  effects on leave and unload.
- To change it in server code, pass an unmodified backpack slot from `Items.Read(player)` to
  `await _charm.Equip(player, slot)` or call `await _charm.Unequip(player)`. Inspect the returned `MoveResult`.
  `await _charm.EquipWorn(player, EquipmentSlot.Ring0)` (since 1.0) takes what is worn in one of the game's slots, through
  the backpack, for a piece whose slot you changed. One item moves. Unequip before replacing it. A changed selection, unsuitable item or full destination leaves
  the original in place. Moves require checked moves, character persistence and, for gear, instance stamps.
- A restored slot can still refuse a move. Check `_charm.Status(player)`. An unpaired restore from a saved copy
  or any parked or quarantined records for this slot give `ItemsStatus.Refused`. A new empty storage
  (`PlayerStorageSource.New`) needs no previous pair. Keep the item where it is and surface the reason.
- On a Kiln client, `Items.LocalExtraEquipment` lists the local character's last server update. The panel follows
  the selected Character tab regardless of which menu key opened the in-game menu, releases focus and input and
  cancels unfinished drags when leaving Character, and requires the client's `map.tabs` capability (hiding when tab
  state is unavailable rather than guessing from the opening key). Drag between the
  matching backpack tiles and the extra slots, or right-click an item to equip or return it. Select an empty
  slot first when several fit. With a controller, press the right stick to focus, use the D-pad and A, then B
  to leave. Both ends of a drag are in Kiln's panel. The vanilla inventory grid has its own drag handler.
  The panel stands at the left edge of the screen, in the empty strip beside the game's Character page, as wide as
  that strip allows (on a game UI drawn too large for one: the lower left corner).
  A host uses the same checks locally. A joined game needs the server's optional `kiln:storage` channel.
- Players can choose the full-screen Equipment Manager instead of this panel ([the player's setting](../ui.md#the-players-setting),
  off by default). It shows the same slots in the same order and asks the server for the same moves, so your mod does
  nothing extra for it.
- With the Equipment Manager on, the Character page has a box for each slot, the size of the game's own, on the game's
  slot grid left of its tool and ring slots. Only the [cosmetic glider's](cosmetics.md#a-cosmetic-glider) box is on the other
  side, right beside the game's own glider slot, with the [cloak's](cosmetics.md#a-cloak) under it. A box shows what is worn, or your empty slot's icon. A click, or A on a
  controller (press the right stick first), opens the full-screen page at that slot, and closing it comes back to the box.
  A right-click takes the item off. Where the window has room for fewer boxes than there are slots, the last one says how
  many more there are and opens the page. On a game UI drawn too large for any box, or whose size Kiln cannot read, there
  is none, and the page's button and key still open it. A box makes way for the game's item tooltip.
- Slots exist only where player storage does: check `PlayerStorage.Available` first, as above, or
  `RegisterEquipmentSlot` throws `KilnUnavailableException`. Each slot is one of the mod's 32 player storages and
  takes one 8-slot page of the 1024 slots all mods' storages share (128 pages; the Character sheet displays up to 32
  extra equipment slots). Exceeding the per-mod limit throws
  `InvalidOperationException` immediately, including for pending slots. Exceeding the shared limit throws the
  same exception during immediate registration. If a `Where` filter must wait for the catalog, Kiln checks the
  shared limit on the server tick and logs a registration failure there.
- `Accepts`, `Equipped`, `Equip`, `EquipWorn` and `Unequip` run on the server tick thread. In Kiln.TestKit, the last three
  answer `ItemsStatus.Unavailable` (the kit has no checked moves or character saves); test the
  declaration, the filter with `Accepts` and your change handler there, and the moves on a real server.

**A cosmetic slot** (since 1.0; tests only, not yet seen in the game). One call shows the slot's item on the player in place of
what they wear, which keeps its stats:

```csharp
if (Capabilities.Is("items.storage"))
{
    var hat = Items.RegisterEquipmentSlot("hat", "Hat", hatItem, StorageFilter.Items(hatItem), group: "Appearance");
    Visuals.SetSlotLook(hat, VisualSlot.Head);
}
```

**A slot for a cosmetic glider** (since 1.0, in-game check pending). The cosmetic glider brings its own wing and streaks.
Flight, stamina and stats stay with the glider the player wears. Add this line to `OnLoad` of a server mod.

```csharp
Visuals.AddGliderSlot();
```

All mods share the one slot, so there is never a second. A mod with a [cosmetic glider](cosmetics.md#a-cosmetic-glider) gets it without
the call. When the last mod unloads, Kiln waits 1,800 server steps for a reload, then tries to return eligible items to
the backpack under the storage rules below. On a joined client the call does nothing and returns null. Both visual calls need
`<KilnServices>Visuals</KilnServices>` ([rules and what wins](../services/visuals.md#show-an-extra-slots-item-since-10)).

`PlayerEquipmentChangedEvent` reports changes to the worn glider. `ExtraEquipmentChangedEvent` reports changes to the cosmetic
slot, including a player joining with something in it. Adding another glider to the catalog leaves the current item in place
and sends no extra change event.

**A slot for a cloak** (since 1.0; tests only, not yet seen in the game). A mod with a [cloak](cosmetics.md#a-cloak) gives every
player the slot without a call, and all mods share the one. To show it even before a mod provides a cloak, ask in `OnLoad`.

```csharp
Visuals.AddCloakSlot();   // read Visuals.CloakSlot later if registration has to wait
```

Only the mods' cloaks fit. Kiln draws the worn one on the back and gives the wearer what it says, so your mod does neither.
The slot goes as the glider's does.

**Effects are up to your mod.** The game still has 20 built-in equipment slots. Apart from the cloak's, extra slots grant no automatic
stats, perks or set bonuses, show nothing without `Visuals.SetSlotLook`, and are outside `Items.CaptureSet`. They stay equipped through death.
Each uses one player storage registration and one page. The character's paired save holds the actual item
record. If the mod goes away or changes its filter, Kiln tries to return eligible items to the backpack,
logs the return and keeps overflow parked until space is available.
[Travel, trust and recovery rules](../services/player-storage.md#saving-travel-removal-and-trust) still apply.

## Client checklist (needs a player)

The following observations require a joined player.

1. Hold R with a chest in reach: stacks the chest already has go in. With a keep rule on a slot of your backpack, that slot stays.
2. With a deny rule on a chest, R next to it moves nothing (and the game shows what it shows for "nothing to deposit").
3. A Quick Stack Station with three chests in range: one `InventoryTransferEvent` per chest.
4. Tap R: move all; a keep rule holds its stack back. The action bar stays unless the game's own move all takes it.
4a. In a world you host (not a dedicated server), 1 and 4 again: the kept stack stays, and `InventoryTransferEvent` comes once per transfer.
4b. Sort Inventory with a keep rule on a backpack slot: that stack stays in its slot, the rest is sorted around it, and nothing lands on it.
5. `Items.Move` from a player's backpack to a chest, with the player's window open: the slot empties on the player's screen and the gear is in the chest with its level and upgrades.
6. A move of equipped or held gear is refused (`Refused`) by default. With `MoveOptions.Equipped`, check the game's
   unequip behaviour and the resulting equipment and inventory on the player.
7. `Items.Move` into a player's backpack never lands on the action bar. With no `toSlot` and empty equipment slots (no
   rings worn), the stack shows in the backpack, never in a ring or other equipment slot (issue #109); with the backpack's
   own pages full and a backpack worn, in the worn backpack's pages; with no backpack worn and the backpack full, the
   result is `NoRoom` and the chest keeps the stack. A ring moved with `toSlot` an empty ring slot is `Refused` ("use
   Items.Equip") and stays in the chest; arrows with `toSlot` the worn arrow slot top up the worn arrows.
8. Rename a chest "Ores" in the game; `Items.ContainerName` returns it within a step of the rename reaching the server.
9. A player and kiln-shroudlink's own addon (`dinput8.dll`, MODS tab, slot locks) together: R still honours the addon's locks and Kiln's rules.

Container renames (`Items.SetContainerName`, since 0.2.0-dev.30.3), on a dedicated server with two players joined:

10. A mod renames a chest both players can see: each player sees the new name where the game shows it (looking at the
    chest, its window title, the Rename screen's text), without reopening the game. A player who joins afterwards sees it too.
11. Save, stop the server, start it again: the chest still has the name, for the players and for `Items.ContainerName`.
12. Rename the same chest with the game's own Rename button: the player's name replaces Kiln's, and `Items.ContainerName`
    returns it; rename it again from the mod: the mod's name shows.
13. A 48-character name and one with accents, CJK and an emoji show whole in the game; a mod's `""` clears the name in
    the players' view (the Rename screen opens empty).
14. Two chests renamed to the same text both show it; clearing one keeps the other's name.
15. In a hosted game (single player or co-op host), the same as 10 and 11 from the host's own mod.
