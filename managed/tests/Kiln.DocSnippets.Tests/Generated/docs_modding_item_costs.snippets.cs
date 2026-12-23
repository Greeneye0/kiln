// Made by tools/docs-site/snippets.py from docs/kiln/modding/item-costs.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_modding_item_costs_1
{
    using static DocSnippets.docs_modding_item_costs_1.Stubs;
    internal static class Stubs
    {
        public static void GiveTheBlessing(EntityId player) { }
    }
#line 17 "docs/kiln/modding/item-costs.md"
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
#line default
}

namespace DocSnippets.docs_modding_item_costs_2
{
    using static DocSnippets.docs_modding_item_costs_2.Stubs;
    internal static class Stubs
    {
        public static EntityId ShardChest => default!;
        public static ItemId Shards => default!;
    }
    public sealed partial class Snippet : Mod
    {
#line 82 "docs/kiln/modding/item-costs.md"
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
#line default
    }
}

namespace DocSnippets.docs_modding_item_costs_3
{
    using static DocSnippets.docs_modding_item_costs_3.Stubs;
    internal static class Stubs
    {
        public static ItemId Shards => default!;
    }
    public sealed partial class Snippet : Mod
    {
#line 171 "docs/kiln/modding/item-costs.md"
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
#line default
    }
}

namespace DocSnippets.docs_modding_item_costs_4
{
    using static DocSnippets.docs_modding_item_costs_4.Stubs;
    internal static class Stubs
    {
        public static void Forget(Guid owed) { }
    }
    public sealed partial class Snippet : Mod
    {
#line 198 "docs/kiln/modding/item-costs.md"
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
#line default
    }
}
