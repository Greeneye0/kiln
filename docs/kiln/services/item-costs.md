<!-- SPDX-License-Identifier: MIT -->
# kiln.item_costs: exact costs from a selected slot (since 0.2.0-dev.32)

A cost that names **one slot** and what it holds now, paid exactly once, with a **receipt**. Taming steps and pet revives
pay through it (dossier chapter 19e, section 5.2); any server mod may. Native table: `kiln.item_costs` v1
(`native/core/abi/services/kiln_item_costs.h`), published by kiln-items.dll. Managed: `ItemCosts`, `ItemSelection`,
`CostReceipt` in Kiln.Items.

| | |
|---|---|
| Side | server (the authoritative world: a dedicated server, the server half of a hosted game) |
| Threads | `ItemCosts.*` on the tick thread; the native `submit`, `peek`, `acknowledge` on the tick thread, `status` on any |
| Capabilities | `items.costs.exact` (stack takes and refunds), `items.costs.wear` (gear wear and restores) |
| Runs in | kiln.items' serial program `kiln_items_gear` (the game's inventory transaction and the tracked Durability write), the sim step after the call; the receipt arrives in the step after that |
| Events | `ItemCostSettledEvent` for every committed or uncertain receipt; `ItemsTakenEvent` (takes) and `ItemsGivenEvent` (stack refunds) as Kiln.Items' other transactions |

## What a cost is

| Kind | Call | What happens | Refuses when |
|---|---|---|---|
| Stack take | `ItemCosts.Take(selection, count, requestId)` | `count` items leave the selected plain stack, from that slot only, all or nothing (the game's exact-slot take; a take that would touch another slot is rolled back) | the slot is not the owner's now, or holds another item, another count, or gear (`StaleSelection`, `NotAStack`) |
| Gear wear | `ItemCosts.Wear(selection, units, requestId, allowBreak)` | `units` durability off the stamped item in the slot, through the game's own durability debit (`WearDelta`, with no skills: no skill-saving roll, the authored number is exact). Other loaders' hooks on it stay in the chain: what they change is reported (`ModifiedByOtherMod`), never undone or debited again | the item moved, is another instance (stamp), has no durability, is broken (`Broken`), or would go below 1 without `allowBreak` (`WouldBreak`) |
| Stack refund | `ItemCosts.Refund(receipt, requestId)` of a take | the receipt's items given back to the same owner, its slot first; stacks are fungible values, so this is a true refund | nothing fits (`NoRoom`); part fits: `Partial` |
| Gear restore | `ItemCosts.Refund(receipt, requestId)` of a wear | the durability the game applied given back to the same stamped item, never above its max | the item is gone or not the owner's any more, or at its max (`Full`) |

A selection is a snapshot of one slot: `ItemSelection.Of(owner, slot)` from `Items.Read`, or `ItemCosts.Choose(owner,
item, count)` (the first plain stack in link order that can pay). Nothing searches when the cost runs: a changed slot
refuses and **nothing** is taken. A client never names a slot id of its own: the server builds the selection from its own
read (a picker shows the server's rows and sends back which one).

`ItemCosts.Check(selection, amount, allowBreak)` answers whether the selection could pay now, without moving anything
(the cost is checked again when it runs).

## One request id, one debit

Every call carries the caller's request id (a `Guid`, never empty):

- the same id with the same cost while it runs: the same task (nothing is queued again);
- after it settled: the same receipt (Kiln.Items keeps the last 4,096; the native table keeps every request id it let go,
  the last 65,536, and refuses them `RequestClosed`, or `RequestConflict` when the cost is not the one it closed with:
  since 0.2.0-dev.32.35 it keeps each closed id's fingerprint, below);
- another cost under the same id: `RequestConflict`, nothing submitted.

So a network retry sends the **same** id and can never pay twice; a new intended payment takes a new id.

**Across a restart** (since 0.2.0-dev.32.35, kiln#248). Receipts and request ids are part of the world's save generation:
Kiln.Saves stages them at every staging of a save, in the Kiln-owned bundle `service/kiln.item_costs/world`
([saves.md "Kiln's own bundles"](saves.md#kilns-own-bundles)), beside every mod's data, and gives them back when it loads
a generation. Each staging first takes in the receipts that settled in the last simulation step (their events wait for the
tick: no mod handler runs inside a staging), so the snapshot staging's receipts match the inventories of the same world
file. After a restart:

- the same request id with the same cost gets the receipt of before the restart and is never submitted. "The same cost"
  is compared in words that mean the same in any session: kind, item, amount and `allowBreak` (the holder, slot, item
  entity and stamp are the new session's); anything else is `RequestConflict`;
- the native table gets the world's request ids back too (`import_settled`), so a submit that skips Kiln.Items' memory
  (an id older than its 4,096) is refused natively, `RequestClosed` or `RequestConflict` by the fingerprint;
- a cost that waited at the save: `Refused`, `WorldEnded` ("the world was saved before the cost ran") when the save was the
  game's snapshot staging or a shutdown save and its generation is the world file's own; `Uncertain` when the save was read
  one simulation step before the snapshot (a build without snapshot staging), or the world's data is older than its file;
- a paid take or wear refunds once, by the rules above, when it was paid from a holder that is no player (a chest, a
  station: the world's own generation proves the debit) and the load is the world file's own (`Exact` or `Staged`). One paid
  from a player's inventory, or restored from older data, is `NothingToRefund` with the reason: whether the character or the
  world that came back carries the debit is not known; it stays so in every later save of the world (what an older load
  restored is never proven by a later one). Refund it to the holder of now (`Refund(receipt, requestId, holder)`): the
  receipt's selection names the entity of before the restart. A refund's own receipt and what it gave back are kept too;
- a world's receipts never go into another world's save, and a world that closes lets its restored ones go (here and
  natively).

The bundle holds the newest 4,096 whole receipts of the world (restored ones go first) and every request id the native
table keeps for it. While the world's data is not read yet (Kiln.Saves' writer still busy with the folder), a cost is
refused `Busy` rather than looked up without the save's ids.

**A cost and instance data changes as one** (since 0.2.0-dev.32.35): `PaidChanges.Apply` in Kiln.Saves pays one cost and
makes instance data changes on one item in the tick the cost is committed, and recovers the pair after a restart:
[modding/item-costs.md "Pay for a change to one item"](../modding/item-costs.md#pay-for-a-change-to-one-item). One a load
cannot prove (a cost from a player's inventory, data older than its world file) is `Uncertain`: Kiln neither makes its
change nor refunds its cost, and the mod that asked decides what the player is owed, from `PaidChangeRecoveredEvent` or
`PaidChanges.Recovered()` ([An uncertain paid change](../modding/item-costs.md#an-uncertain-paid-change-your-mod-decides)).

**One refund per paid receipt.** `Refund` gives back what kiln.item_costs itself took under the receipt's request id (it
keeps the last 65,536 paid takes and wears of the process), never what a receipt handed in says: a changed copy, one made
by hand, or one too old to remember is `NothingToRefund`. One paid receipt is given back at most once, whatever request
id asks: while its refund runs, after it gave everything back, or after a refund of it ended uncertain, another request
is `AlreadyRefunded`. A refund that gave nothing (`NoRoom`, `StaleSession`) may be asked again, and one that gave part
(`Partial`) leaves only the rest to give. A refund runs only in the server world the cost was paid in
(`CostReceipt.WorldEpoch`); in another one it is `WrongWorld`, nothing submitted.

**A refund into a later session** (since 0.2.0-dev.32, TAME-2): `ItemCosts.Refund(receipt, requestId, holder)` gives a
paid take back into `holder`'s inventories: the same person after they left and came back, with their entity of now (who
that is is the caller's to know; Kiln.Taming's held refunds check the Steam id and the character). The rules above hold
whichever holder asks: once per paid receipt, in the world it was paid in. **The slot of a stack refund:** the cost's slot
while it is one of the holder's slots now (its inventory tree, Virtual links expanded), otherwise the game's own choice,
as for any give (a later session's inventories, a bag that went away). Before, such a refund was refused
(`GameRefused`: the game's give refuses a slot that is not the holder's) although the holder had room. The cost's slot
is only the game's first choice (lab, review of TAME-2, [docs/re/taming.md](../../re/taming.md) 9.5): when it holds
another item now, or is full, the game puts the items into other slots, a stack split included, and the receipt is
committed for all that fit (a partial fit is `Partial`, and the rest is not given again: once per paid receipt). A gear restore
names the same stamped item, which a later session does not have: `StaleSelection`.

**Kiln's services** (Kiln.Taming's attempts, Kiln.Pets' revives) submit their costs as their own: the receipt reaches them
even when the mod whose request they pay unloads meanwhile (its events still name that mod). A mod's own call's task is
left incomplete when the mod unloads (its continuations must not run); the cost still settles and is reported.

## Receipts

`CostReceipt(Item, Requested, Taken, Committed)` plus `RequestId`, `NativeTicket`, `Kind`, `Selection`, `State`,
`Disposition`, `Refusal`, `Reason`, `DurabilityBefore`/`After`, `RefundOf`, `Step` and `WorldEpoch`. `DisplayName` (with
`DisplayNameSource`) names the item for players, as `ItemInfo.DisplayName` does ("Nothing" for no item); it is worked
out when read and is no part of the receipt's identity.

| State | Means |
|---|---|
| `Committed` | it happened: `Taken` is what moved (items, or the durability the game applied) |
| `Refused` | nothing changed: `Refusal` and `Reason` say why |
| `Uncertain` | a fault inside the game's change (`Taken` is what was read afterwards), or a receipt let go before Kiln.Items read it (`Taken` is 0; only when Kiln's own tick did not run for 10 minutes while the game's did): whether the cost was paid is not known. Never submit it again as if nothing happened, and `Refund` never refunds it |

`Disposition`: `Exact`; `WearWaivedByWorld` (a world with durability off: the use costs 0, as the game's own debits
there); `ModifiedByOtherMod` (another hook changed the wear, negative for a repair; the use happened once);
`Partial` (less moved than asked).

Not promised: atomicity with anything but instance data changes made through `PaidChanges` (above). A committed receipt
says the inventory changed in the running world, and the world's save keeps the receipt with that world (since
0.2.0-dev.32.35); a pet record, a sidecar and the character's own save are other stores, saved on their own, and a crash
between them can lose either side. Kiln exposes the receipt, never an unverified success.

## Errors

Bad arguments throw `ArgumentException` (no owner or slot, an empty request id, a count outside 1..the selection's count,
a stack selection for a wear or a gear one for a take, wear outside 0..32767); a capability that is off throws
`KilnUnavailableException` naming `items.costs.exact` or `items.costs.wear`; everything the game or the world refuses is a
receipt with `Committed` false. Not on the tick thread: `InvalidOperationException`.

## What is not done

- The game's break notice is not sent for a Kiln wear that breaks a tool (`allowBreak`): `kiln_items_gear` has no
  NotifyEvent output. The tool still breaks (durability 0, the game marks it broken as for its own debits).
- A wear past 0 with `allowBreak` applies what was left (the game clamps at 0): the receipt's `Taken` is that amount and
  its disposition `Exact`, since that is what the game does with such a debit (lab: 250 asked of a sword at 245, 245 applied).
- A wear is the game's helper called from Kiln's own program, not from the game's tool action: the game's per-action
  rules (the hit cap, the projectile spawn) do not apply to it, and kiln.toolwear's rules never change it.
- A refund is a give: the game's "+N item" popup is not shown and no PickupEvent is sent (a refund must not count as a
  pickup for quests).

## Native table

```c
KilnResult submit(KilnOwner, const KilnSelectedCost*, uint64_t* ticket);   /* tick thread */
KilnResult peek(KilnOwner, uint64_t ticket, KilnCostResult* out);          /* QUEUED until it ran */
KilnResult acknowledge(KilnOwner, uint64_t ticket);                        /* a QUEUED ticket refuses */
KilnResult status(KilnItemCostsStatus* out);                               /* any thread */
/* since 0.2.0-dev.32.35 (the table's tail: check header.size); tick thread */
KilnResult export_settled(KilnOwner, uint64_t world_epoch, KilnCostSettled* out, uint32_t capacity, uint32_t* count);
KilnResult import_settled(KilnOwner, const KilnCostSettled* entries, uint32_t count);
```

`KilnCostSettled` (48 bytes): `state`, `kind`, `flags` (`HELD`: a receipt still held, `RESTORED`: imported), the request id,
the cost's fingerprint (FNV-1a 64 over kind, item, amount and allow_break, 4 bytes each, little-endian) and the world.
`export_settled` lists the owner's closed ids of that world and its restored ones (oldest first), then its held receipts of
that world by ticket (a cost not run yet is `QUEUED`); `*count` is all of them, the first `capacity` are written. `import_settled`
replaces the owner's restored ids with the list (0: none), checked whole first (no `QUEUED`, no empty id, `size` at least 48:
`INVALID_ARGUMENT`, nothing changes); an id this process holds or closed itself keeps its own entry, and the 65,536 bound counts
restored ids first in line to go. A table of 0.2.0-dev.32.34 or before has no tail: Kiln.Items then keeps the ids it knows itself.

`KilnSelectedCost` (80 bytes) names the world (`world_epoch`, `KilnItemCostsStatus.world_epoch`), the holder and, for a
player holder, its session (`(handle << 32) ^ joined_step` from kiln.players; a chest passes 0), the slot, the item, the
expected count, the item entity and stamp (gear), the amount, `allow_break` and the request id. `KilnCostResult` (264
bytes) is the receipt. A receipt is kept until its owner acknowledges it, or for 10 minutes from the first tick its owner could
read it (a pause right after the step that settled it does not count); 1,024 held at most (`KILN_ITEM_COSTS_BUSY`). A world that closes refuses what did not run (`WORLD_ENDED`); a program that did not run
for 10 s refuses it (`NOT_RUN`).

Host test: `native/services/items/tests/costs_test.cpp` (the shape checks, the wear arithmetic, the receipt table, the
fingerprints, export and import). Managed: `managed/tests/Kiln.Items.Tests/ItemCostsTests.cs`, `ItemCostsDurableTests.cs`
(receipts across a restart), `managed/tests/Kiln.Saves.Tests/PaidChangesTests.cs` (the bundle in real generations, paid
changes). Lab: `mods/tests/item-costs-test` (receipts across a restart are not in the lab yet).
