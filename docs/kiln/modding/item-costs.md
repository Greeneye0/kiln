# Item costs: take an exact price, with a receipt

A mod that charges a player something (bait for a taming step, twigs for a revive, a tool's durability for an ability) needs more
than `Items.Take`: it must take **exactly** what it says, from **the slot it showed the player**, **once** even if the request is
sent again, and be able to give it back **once**. `ItemCosts` (Kiln.Items, since 0.2.0-dev.32) does that and answers with a
**receipt**. Taming steps and pet revives pay through it. The contract and the native table:
[services/item-costs.md](../services/item-costs.md).

## Make it: a blessing that costs 3 twigs

A server mod of one command. The player pays three twigs from one stack; if the blessing then fails, the twigs go back.

1. Make the project ([mdk.md](mdk.md)): `dotnet new kiln-mod -n Blessing`, with `<KilnServices>Items;Players;Chat</KilnServices>`.
2. The command:

   ```csharp
   public sealed class BlessingMod : Mod
   {
       [Command("bless", Description = "pay 3 twigs for a blessing")]
       private async Task Bless(CommandContext c)
       {
           if (!ItemCosts.StacksAvailable) throw new CommandException($"exact costs are off: {Capabilities.Why(ItemCosts.StacksCapability)}");
           var owner = EntityRef.Of(c.Source.Player);
           var twigs = Items.Lookup("Material_T1_Twigs")!.Id;

           var slot = ItemCosts.Choose(owner, twigs, 3)                              // one slot, as it is now: the first plain stack holding 3
                      ?? throw new CommandException("you need 3 twigs in one stack");
           var receipt = await ItemCosts.Take(slot, 3, Guid.NewGuid());              // exactly 3 from that slot, all or nothing
           if (!receipt.Committed) throw new CommandException($"not paid: {receipt.Refusal}: {receipt.Reason}");

           try { GiveTheBlessing(c.Source.Player); }                                  // your own effect
           catch
           {
               await ItemCosts.Refund(receipt, Guid.NewGuid());                       // one refund per paid receipt
               throw;
           }
           c.Reply("You are blessed.");
       }
   }
   ```

3. Build and deploy, join, hold three twigs in one stack and run `/bless`. The stack drops by three. With the twigs split over
   several stacks of one or two, `Choose` finds none and nothing is taken.

## The pieces

| You want | Call | Notes |
|---|---|---|
| a slot to pay from | `ItemCosts.Choose(owner, item, count)`, or `ItemSelection.Of(owner, slot)` from an `Items.Read` slot | a **snapshot** of one slot: owner, slot, item, count (and, for gear, the item's stamp) |
| to know before asking | `ItemCosts.Check(selection, amount, allowBreak)` | `null` when it could pay now; the cost is checked again when it runs |
| items off a plain stack | `ItemCosts.Take(selection, count, requestId)` | from that slot only; a changed slot refuses (`StaleSelection`, `NotAStack`) and **nothing** is taken |
| wear off a gear item | `ItemCosts.Wear(selection, units, requestId, allowBreak)` | through the game's own durability debit; refuses a broken item (`Broken`) or one that would break without `allowBreak` (`WouldBreak`) |
| to give it back | `ItemCosts.Refund(receipt, requestId)` | a take: the items to the same owner, the slot first (`NoRoom`, `Partial`); a wear: the durability to the same stamped item, never above its max |
| to know what happened | the `CostReceipt` | `State` (`Committed`, `Refused`, `Uncertain`), `Taken`, `Disposition`, `Refusal`, `Reason`; `ItemCostSettledEvent` for each |

- **A client never names a slot.** The server builds the selection from its own read: a picker shows the server's rows
  (`Taming.Choices` does that) and sends back which one.
- **One request id, one debit.** Every call carries a `Guid`: the same id for a network retry (it returns the same task or receipt
  and never pays twice), a new id for each new intended payment. The same id with another cost is `RequestConflict`.
- **An `Uncertain` receipt** (a fault inside the game's change, or a receipt that was gone before Kiln read it) is never submitted again or refunded: whether it was paid is not known.
  Decide in your mod what the player is owed.
- **A refund reaches only an owner in the game, in the world the cost was paid in** (`StaleSession`, `WrongWorld` otherwise). Kiln
  keeps no refund for a later session.
- **Across a restart** (since 0.2.0-dev.32.35, kiln#248): receipts and request ids are part of the world's save. The same id with
  the same cost after a restart gets the receipt of before it and never pays again; another cost under it is `RequestConflict`. A
  receipt from before a restart refunds once when it was paid from a chest or another world holder and the world's data came back
  as saved; one paid from a player's inventory is never refunded by Kiln (`NothingToRefund`: the character that comes back may be
  older than the world). A cost that waited when the world was saved comes back `Refused` (`WorldEnded`, it never ran in that world)
  or `Uncertain`. [Across a restart](#across-a-restart) has the rules.
- **Not atomic with anything else** (a pet record, your own save): a committed receipt says the inventory changed in the running
  world. To pay for a change to one item's instance data, use `PaidChanges` ([below](#pay-for-a-change-to-one-item)): the cost
  and the change never come apart without Kiln saying so.

## Pay for a change to one item

`PaidChanges.Apply` (Kiln.Saves, since 0.2.0-dev.32.35, kiln#248) takes one exact cost and, in the tick it is committed, makes
instance data changes on one item ([instance data](../services/saves.md#instance-data-values-that-stay-with-one-item)): all of
them, or, when the cost is refused or uncertain, none. A restart in between never leaves the cost paid and the item unchanged, or
the item changed and the cost unpaid, without Kiln saying so.

```csharp
public sealed class Runes { public string Name { get; set; } = ""; }
static readonly InstanceKey<Runes> Rune = InstanceData.Key<Runes>("rune");

// the player pays 5 shards from a chest's stack to engrave a rune on the item they hold
[Command("engrave", Description = "pay 5 shards from the chest for a rune")]
private async Task Engrave(CommandContext c)
{
    if (!ItemCosts.StacksAvailable) throw new CommandException($"exact costs are off: {Capabilities.Why(ItemCosts.StacksCapability)}");
    if (!Capabilities.Is("saves.instance_data")) throw new CommandException($"instance data is off: {Capabilities.Why("saves.instance_data")}");
    if (!Capabilities.Is("items.instances")) throw new CommandException($"item instances are off: {Capabilities.Why("items.instances")}");
    var cost = ItemCosts.Choose(EntityRef.Of(ShardChest), Shards, 5)          // ShardChest, Shards: your chest and item
               ?? throw new CommandException("the chest needs 5 shards in one stack");
    var held = Items.Held(c.Source.Player);                                   // a stamped ItemInstanceRef
    var r = await PaidChanges.Apply(cost, 5, Guid.NewGuid(), held,           // a retry of this engraving sends the same id
        new InstanceChanges().Set(Rune, new Runes { Name = "Ember" }));
    c.Reply(r.State switch
    {
        PaidChangeState.Applied => $"{r.DisplayName}: engraved.",
        PaidChangeState.Refused => $"not paid: {r.Reason}",                     // nothing taken, nothing changed
        _ => $"{r.State}: {r.Reason}",                                          // Uncertain or PaidNotApplied: say so
    });
}
```

| You want | Call | Notes |
|---|---|---|
| the changes | `new InstanceChanges().Set(key, value).Remove(otherKey)` | each key once, at most 16 changes, 64 KB of JSON together; `Persist.Session` keys refuse (a paid change must outlive a restart); your own `Persist.Carried` keys stay Carried (since 1.0.0; the journal keeps the scope, nothing of the payment travels), another mod's refuse; the values are read when `Apply` is called |
| to pay and change | `PaidChanges.Apply(cost, amount, requestId, target, changes, allowBreak)` | a stack selection is taken, a gear one worn (as `ItemCosts.Take` / `Wear`); the target is a stamped item in a chest, station, tombstone or a player's inventory |
| what became of it | `PaidChanges.Find(requestId)` | also after a restart (the newest 4,096 of the world are kept with its save) |
| what a load decided | `PaidChanges.Recovered()`, `PaidChangeRecoveredEvent` | the paid changes that were running when the world was saved |

`PaidChangeResult`: `State`, `Target`, `Item` (with `DisplayName`, `DisplayNameSource`), `Mod`, `Keys`, `Cost` (the receipt),
`Refusal`, `Ok`, `Reason`.

| State | Means |
|---|---|
| `Applied` | the cost was taken and every change is on the item |
| `Refused` | nothing taken, nothing changed: `Refusal` is `Cost` (the receipt's `Refusal` says why), `RequestConflict` (the id is another paid change's, or a plain cost's), or `NotKept` (the item is in no holder a save keeps: refused before anything is paid) |
| `Uncertain` | whether the cost was taken is not known; nothing changed. Kiln never refunds it: decide in your mod what the player is owed ([how](#an-uncertain-paid-change-your-mod-decides)) |
| `Recovered` | taken before a restart, proven by the save that came back, and the changes made after the load (on the item's record: they are on the item when it is back) |
| `PaidNotApplied` | taken, but the item's data was gone first (the item was destroyed, or its record lost or set aside): `Cost` is the receipt, refund it with `ItemCosts.Refund` if you want (after a restart, to the holder of now: `Refund(receipt, requestId, holder)`) |
| `Pending` | (`Find` only) the cost has not settled yet |

- **One request id, one paid change.** The same call again (same cost, same amount, same changes) gets the same task or result,
  after a restart too; anything else under the id is `RequestConflict`. An id a plain `ItemCosts` call used is never a paid change's.
- **How it holds together.** The change's intent goes on the item's record (Kiln's own owner `kiln:paid`, never shown to mods)
  before the cost is submitted, so a save that has the cost has the intent. Every save first takes in the costs that settled and
  makes their changes, then writes the receipts, the outcomes and the items' data in the same generation.
- **A mod that unloads** leaves its task incomplete (its continuations must not run); the change still settles, and `Find` tells.

### Across a restart

What a load decides about a paid change that was still running when the world was saved, from the receipt in the same save:

| The save shows | Paid from | The world's data | Then |
|---|---|---|---|
| the cost committed | a chest or another world holder | as saved (the world file's own generation) | `Recovered`: the changes are made after the load |
| the cost committed | a player's inventory | any | `Uncertain`: the character file that comes back may be older than the world and not carry the debit; nothing changed, no refund: [your mod decides](#an-uncertain-paid-change-your-mod-decides) |
| the cost committed | any | older than the world file | `Uncertain`: whether the debit is in the world that came back is not known |
| the cost committed after the save, in this process | any | a world loaded again without a restart (a hosted game's reload) | `Uncertain`: the debit was in the world that ran on, not in the save that came back; a change still running then settles `PaidNotApplied` and never touches the loaded item |
| an intent this Kiln cannot read | any | any | `Uncertain`, logged; the load goes on |
| the cost waiting, at the game's snapshot | any | as saved | `Refused` (`WorldEnded`): it never ran in that world |
| the cost waiting, one step before the snapshot (no snapshot staging) | any | any | `Uncertain` |
| the cost refused or uncertain | any | any | `Refused` or `Uncertain` |

Each one raises `PaidChangeRecoveredEvent` after the load and is listed by `PaidChanges.Recovered()`; a `Recovered` one whose
item's data is then lost (the item is gone, or its record set aside) raises it again as `PaidNotApplied`. A plain `ItemCosts` cost
follows the same rules for its receipt: the same id gets it back, and only a world holder's committed receipt on an exact load can
be refunded.

### An uncertain paid change: your mod decides

`Uncertain` means Kiln cannot tell whether the price was taken. The usual case: a player paid from their own inventory and the
game stopped between the cost and the change, so the character file that comes back may or may not carry the debit. Nothing on
the item changed, and Kiln does nothing more about it: it never makes the change and never gives the price back. What the player
is owed is your mod's call. You can:

- **ask the player** (or leave it to an admin) whether the price is gone, and act on the answer;
- **give the price back** yourself, with `Items.Give` to the player while they are in game. `ItemCosts.Refund` answers
  `NothingToRefund` for it: Kiln only refunds what it can prove was taken;
- **make the change** yourself, with `item.Set(key, value)` once you have the item again. The result's `Target` is
  `ItemInstanceRef.None` after a load: it does not point at the item.

**The list after a load.** Each paid change the load decided raises `PaidChangeRecoveredEvent` (on the tick thread, after the
load), and `PaidChanges.Recovered()` returns them all until the world closes. Both carry every mod's, so check `Mod`.
`RequestId` is the id you passed to `Apply`; `Item`, `Keys`, `Cost` and `Reason` say what it was. Who asked is not in it: if
you need to know, keep your own note of request id and player.

```csharp
readonly List<PaidChangeResult> _undecided = [];

[Subscribe]
private void OnPaidChangeRecovered(PaidChangeRecoveredEvent e)
{
    var r = e.Result;
    if (r.Mod != Context.Info.Id || r.State != PaidChangeState.Uncertain) return;  // another mod's, or one Kiln settled
    Log.Warn(r.ToString());   // the request id, the item, the keys and why
    _undecided.Add(r);        // decide when the player who paid is back
}

// the player is back and the 5 shards are gone: give them back
private async Task GiveBack(EntityId player, PaidChangeResult r)
{
    if (!Items.Available) return;   // kiln.items is off: nothing can be given now
    var given = await Items.Give(player, Shards, 5, options: GiveOptions.Notify);
    if (given.Status == ItemsStatus.Done) _undecided.Remove(r);
}
```

## Give an item under a number

Since 0.2.0-dev.33.28. `Items.Give` gives, and after a crash you can't tell whether it got to the bag. `ItemCosts.Give` keeps a
number of yours with the world's save **and** with the player's character (a bag can come back older than the world, so the
world alone can't know). The same number never gives twice, and `ItemCosts.Arrival` says whether it arrived.

```csharp
// you saved (player's character, owed) before this; Forget removes it
private async Task HandOver(Player player, ItemId barding, Guid owed)
{
    if (!ItemCosts.StacksAvailable) return;
    var who = EntityRef.Of(player.Entity);
    if (ItemCosts.Arrival(who, owed) != ItemArrival.Arrived)
    {
        var got = await ItemCosts.Give(who, barding, 1, owed);
        if (!got.Committed) return;   // no room, or not now: ask again later with the same number
    }
    Forget(owed);                     // it is in their bag
}
```

| The answer | What happened | What to do |
|---|---|---|
| `Committed` | it was given, now or before under this number | forget the debt |
| `Committed`, `Disposition` `Partial` | only `Taken` of them fit | the number gives no more: give the rest under a new one |
| `NoRoom` | the bag has room for none: **nothing was given** | ask again later, same number |
| `Busy`, `StaleSession` | not now: the player's own copy of their character is not here yet, or they are not in game | ask again later, same number |
| `NotAStack` | an item with durability: this call gives plain stacks only | use `Items.Give` |
| `State` `Uncertain` | a fault inside the game's change | ask again with the number: it gives (rather twice than lost) |

`Arrival` is `Arrived`, `NotArrived` or `CannotTell`. It is `CannotTell` where the world and the character disagree (the bag
that came back is older), where how a give ended is not known, while it runs, while the player's copy is on its way and
while they are away. Asking `Give` with the number then gives in the first two cases: a player rather has an item twice
than loses it. A mod that would rather have it the other way looks at `Arrival` first and does not ask.

What can still go wrong:

- A server that dies in the moment it sends a character back (at a world save) can leave the character's Kiln file and the
  game's own copy of the character apart: that one item can then be **doubled or lost**.
- Of a player **without Kiln** (or on a server that takes nothing from their character's file) only the world's copy of the
  number exists: a bag that comes back older than the world is not seen, and the item is not given again.
- **Plain stacks only.** A weapon or a tool (anything with durability) is refused.

The game shows no pickup notice for it, and a give is not refunded (take it back with `Take`). It raises `ItemsGivenEvent`,
with no slots in its result (the game picks them). A character keeps its newest 256 numbers, the world its newest 4096 costs
and gives. Nobody has seen this in a real game yet.

## Errors

Bad arguments throw `ArgumentException` (no owner or slot, an empty request id, a count outside the selection's, wear outside 0 to
32,767); a capability that is off throws `KilnUnavailableException` naming `items.costs.exact` or `items.costs.wear`; everything the
game or the world refuses is a receipt with `Committed` false. Not on the tick thread: `InvalidOperationException`.

## In multiplayer

Costs are the server's: a dedicated server, or the server half of a hosted game. Players' games see the inventory change as they see
any other.

## Known limits

- The game's break notice is not sent for a wear that breaks a tool with `allowBreak`; the tool still breaks.
- A wear is the game's helper called from Kiln's own program, not the game's tool action: the game's per-action rules (the hit cap,
  the projectile spawn) do not apply, and `kiln.toolwear`'s rules never change it.
- A refund is a give: the "+N item" popup is not shown and no `PickupEvent` is sent.
- Lab-proven against the real game on a dedicated server (`mods/tests/item-costs-test`); nothing has run on a game client.
- Receipts across a restart and `PaidChanges` (0.2.0-dev.32.35) are tested against Kiln.Saves' real store and a fake
  kiln.item_costs table, not yet in the lab against the real game.
- A cost paid from a player's inventory that **settled** before a save is answered from the save, but Kiln cannot tell whether the
  character that comes back carries the debit (the client's file may be older than the world): a player who returns with an older
  file can keep both the items and the change. Kiln's item records do not list plain stacks, so this is not detected.
- One cost per paid change; several costs (bait and a tool's wear) as one operation are not done yet.
- While the world's data is not read yet (Kiln.Saves' writer still busy with the folder), costs are refused `Busy` rather than
  checked without the save's request ids.
