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

A handler sees the whole blow at once. Kiln previews the picks on a copy of the random state at [rsp+0x68]. World drops
also draw twice for the disk (0x166ba0), once for yaw, and once each for height and speed if their ranges vary. These
draws happen between picks. The bag path skips them. With no change the original loop runs untouched. A changed loop
consumes a weighted draw for each actual drop before the game places it. Clearing the list advances the state through the
original sequence. See `native/services/items/tests/gather_core_test.cpp` and `gather_runtime_test.cpp`.

An entry names an item, or a pickup template: then the item is the template's `keen::ecs::RuntimePickupItem` { itemId u32, level
u8, rarity u8, pickupAmount u16 }. An amount edit supplies all four fields in a DynamicRuntimePickupItem override.
A template without that component is no item (the flame a node gives back) and only the game delivers it.

## 3. Which items are a fresh reward afterwards

- A bag reward leaves a note on the job thread for that transaction's commit. An explicit rollback clears it. Another
  step, world or listening period invalidates it even if the same address is reused.
- A loose item gets its mark by entity id just after spawn. Its first committed world pickup consumes the mark. A failed
  pickup leaves it in place. Kiln retains up to 16,384 unconsumed marks, oldest first for eviction. A despawn without
  pickup leaves a mark until eviction, world reset, id counter reset or the last v5 subscriber leaving. This relies on
  entity ids remaining distinct within that interval. A new marked spawn replaces an older mark for the same id.
- A grown plant's own inventory is not a player's: its reward is seen before delivery, and picking the fruit later is an ordinary
  take out of the plant.

## 4. Ownership, rollback and undo **[dis]**

The plant loop reads rdi through r14. The allocation freed later is the original list. The replacement lives on the
job thread through the loop. Failure or a remainder branches to rollback at 0x1a8aa3. An empty list goes straight to
the ordinary successful harvest. Pickup is different. At 0x1a024a and 0x1a065b only a remainder equal to the entire
request prevents success. A partial grant can still set the destroy flag at 0x1a028b or 0x1a069c.

A dig passes the same 24-byte material rows to ApplyMaterials (0x18de13) and to the history copy (0x18de29 onward).
Each material count is a u32. Inline storage can be redirected for those reads. Above eight slots the game frees
the pointer at 0x18df43, so Kiln keeps it and writes within its capacity. The history owns a copy. Undo at 0xc8dee
uses that copy in take mode before replay. If payment fails, replay stops. Game payment exemptions and other hooks
can change that result. An empty payout adds no materials to history.

A plant's fruit grows back in one transaction for all its kinds. After each AddItem the game looks at the error byte only
(0xa8852). An error rolls the whole transaction back (0xa88de), a remainder does not. So Kiln gives the pieces in their order
and leaves the last one to the game's own call.

## 5. The bytes under the hooks **[dis]**

kiln.hooks writes a jump of 5 bytes when memory is free within 2 GB of the code and one of 14 bytes otherwise, both over whole
instructions. On both executables nothing jumps or returns to a byte inside the short one at any of the thirteen places. The
long one would cover such a byte at three of them: the return address and seven jump targets behind the call at 0xf5c14, two
jumps to 0xee102 and the loop head's own `jne` at 0x1acdf0. The hook library refuses the long one wherever its first 14 bytes
hold a call or a jump, which these do, and writes nothing. `gather/PlantGive`, hooked first, is refused the same way, so
without near memory `items.gathering` is off with that name in its reason. `gather_sigdb_test.py` and `gather_hook_test.cpp`
check both halves.

Of the 516 kinds of node that drop loose items, 476 name a drop by its pickup template and all have a default template for
drops that name an item (server data of build 27410843).
