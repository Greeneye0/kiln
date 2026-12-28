# Gathering: where a fresh reward comes into being (server 27410843 / client 27410447)

Evidence for `kiln.gather` (`Gathering.OnReward`, kiln#496). Read in the code of both executables: the server's addresses are
below, the client's twins (its own server world, when a player hosts) are in `sigdb/symbols/server.d/gather.json`, and every
pattern there matches once on each. Layouts by reflection unless said otherwise. Tags: **[dis]** disassembly, **[refl]** the
executables' reflection.

## 1. The places **[dis]**

| Source | Program | The place | Bonuses | Goes to |
|---|---|---|---|---|
| A plant taken by hand | `immediate_loot_action` 0x1a84b0 | the give loop 0x1a8908: stacks of 0x28 bytes, item +0x10, count +0x18 | the loot table is rolled before it | the bag, in one inventory transaction: an error leaves the plant standing |
| A blow or a blast on a node | `mining_node_events` 0x1ac8f0 | the loop over one blow's drops 0x1acdf0 | the skill bonus is in the number of drops, [rbp + node.count] | one loose item for each drop; nodes with `dropInWorld` 0 (18 kinds) give into the bag |
| The ground dug away | the dig 0x18d9f0 | before the payout 0x18ddcb: a list of 0x18 bytes each, item +0x10, count +0x14 | tool, perks, `blocksPerLoot` | the bag; the same list goes into the undo record |
| A broken barrel, crate, pot | `spawn_random_loot_on_destroy` 0x10d100, its roll 0xedf50 | the roll is done, 0xee078: item u32, amount u16, level u16 | in the roll | the ground |
| A broken piece that gives its material | `destructible` 0xf5870 | its call of `SpawnRandomLoot` 0xf5c14 | by the piece's size | the ground |
| Fruit that grows back | `interaction_loot_refill` 0xa8190 | its AddItem call 0xa884d | none | the plant's own inventory |

`SpawnRandomLoot` 0x1699e0 puts one loose item on the ground. It reads the amount as one byte, so one loose item from a broken
object carries at most 255; a node's loose item has a u16. More goes out as more loose items.

A blow (or blast) is one event row with a source, a root source (who threw the bomb) and a target; the node's runtime state
holds the drops left, 0 after the last blow. A felled tree's trunk is another node with its own blows.

Not here: a catch (docs/re/fishing.md 4), a container's random loot (`Content.OnRoll`), what a creature leaves, crafting output,
the loose items the world lays out, and every pick-up (`area_loot`, `loot_pickup_in_range`, `loot_pickup_item`): these take an
item that exists already.

## 2. The pick of one drop **[dis]**

A node's drops are weighted: { i32 offset, u32 count } to entries of 0x28 bytes, template GUID +0, item GUID +0x10, amount u8
+0x20, weight f32 +0x24. For each drop of a blow the program draws a number between 0 and the sum of the weights with its
random state (two words, multiply with carry, 36969 and 18000) and walks the entries: the first whose weight is not less than
what is left of the number is it, else its weight is taken off.

A handler has to see the whole blow at once, so Kiln draws a blow's picks before its first drop, with the program's own state and
the same sums, and then hands the loop one entry for each turn. Without a change the entries are the ones the game would have
picked and the state is what it would have been (`native/services/items/tests/gather_core_test.cpp`, `gather_runtime_test.cpp`).

An entry names an item, or a pickup template: then the item is the template's `keen::ecs::RuntimePickupItem` { itemId u32, level
u8, rarity, amount u16 }. A template without that component is no item (the flame a node gives back) and only the game delivers it.

## 3. Which items are a fresh reward afterwards

- Into the bag: the reward's number is tied to the inventory transaction at the place above and read at that transaction's
  commit (`items/InventoryCommit`).
- Onto the ground: to the loose item's entity id, at the instruction after its spawn. Entity ids only grow while a server runs, so
  an id is never another item later. Dropping an item makes a new entity, without a number.
- A grown plant's own inventory is not a player's: its reward is seen before delivery, and picking the fruit later is an ordinary
  take out of the plant.
