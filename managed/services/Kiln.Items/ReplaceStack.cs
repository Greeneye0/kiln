// SPDX-License-Identifier: MIT
// Replacing a whole plain stack (1.0, GitHub #416, asked for by Living Larder: food that spoils on a timer):
// Items.ReplaceStack takes the whole stack out of its slot and gives the new item, in one transaction, checked against the
// slot as read when it runs. kiln.items' KILN_ITEMS_REPLACE_STACK with a KilnItemsStackReplaceRequest
// (native/core/abi/services/kiln_items.h); the checks in native/services/items/engine.cpp (run_give).
namespace Kiln;

public static unsafe partial class Items
{
    // `Can(row) && ...`: the shape KILN121's guard table recognises (tools/ApiScan/CapabilityGuards.cs), so a mod that
    // asks this before Items.ReplaceStack has asked for kiln.items
    /// <summary>True when <see cref="ReplaceStack"/> works here: kiln.items (capability <c>kiln.items</c>) takes a stack
    /// replacement (since 1.0; an older one answers false, and <see cref="ReplaceStack"/> is then
    /// <see cref="ItemsStatus.Unavailable"/> without sending anything). Needs no item instances. Read live.</summary>
    public static bool StackReplacesAvailable => Can(Caps.Service) && StackReplacesReported();

    // kiln.items' own answer (status2): it sets KILN_ITEMS_HAS_REPLACE_STACK (an older runtime leaves the bit clear and
    // refuses the flag). Read through the v3 table's status2 even when the table has no move function: kiln.items always
    // fills both, and the test kit's table has status2 alone (it gives stack replacements, but has no moves).
    private static bool StackReplacesReported()
    {
        var t = T;
        if (t == null || t->Header.Size < (uint)sizeof(ItemsNative.TableV3)) return false;
        var status2 = ((ItemsNative.TableV3*)t)->GetStatus2;
        if (status2 == null) return false;
        ItemsNative.Status2 status = default;
        status.Size = (uint)sizeof(ItemsNative.Status2);
        return status2(&status) == ItemsNative.Ok && (status.Reserved & ItemsNative.HasReplaceStack) != 0;
    }

    /// <summary>
    /// Gives <paramref name="item"/> in place of a whole plain stack, in one transaction: the stack in
    /// <paramref name="slot"/> is taken out and the new item is created, in that slot first and then in empty slots (never
    /// on top of other stacks); or neither happens. For a timer that turns one item into another, such as food that spoils:
    /// the player may be eating from the stack meanwhile, so kiln.items checks the slot again when the replacement runs.
    /// </summary>
    /// <param name="owner">Whose inventories hold the slot and get the new item: a player, a chest, a villager.</param>
    /// <param name="slot">The slot as read (<see cref="Read"/>), as <see cref="TakeSlot"/> takes it. When the replacement
    /// runs, the slot must be one of <paramref name="owner"/>'s and still hold exactly <see cref="InventorySlot.Item"/> and
    /// <see cref="InventorySlot.Count"/>; otherwise <see cref="ItemsStatus.SlotChanged"/> and nothing changes. The whole
    /// stack is taken: for part of it, <see cref="Take"/> and then
    /// <see cref="Give(EntityId, ItemId, int, Gear?, GiveOptions, SlotId?)"/>. A plain stack only: a slot with gear in it
    /// (an item entity) is <see cref="ItemsStatus.Invalid"/>, replace one piece of gear with <see cref="Replace"/>. An empty
    /// slot is Invalid too.</param>
    /// <param name="item">The new item: another item, or the same item in another count.</param>
    /// <param name="count">How many of the new item (default 1): any count, not only the old one. What does not fit in the
    /// slot (a smaller stack size) goes into empty slots.</param>
    /// <param name="gear">The new item's level, rarity, unlocked upgrades and gem slot when it is gear, as
    /// <see cref="Give(EntityId, ItemId, int, Gear?, GiveOptions, SlotId?)"/> takes them; null for the game's defaults.</param>
    /// <param name="options"><see cref="GiveOptions.Notify"/> (the game's "+N" popup and PickupEvent for the new item) and
    /// <see cref="GiveOptions.DryRun"/>. All or nothing and no merging always hold: <see cref="GiveOptions.AllOrNothing"/>
    /// and <see cref="GiveOptions.NoMerge"/> change nothing.</param>
    /// <returns>A task that completes on the tick thread with a give's result: <see cref="ItemsResult.Changes"/> are the new
    /// item's slots. <see cref="ItemsStatus.SlotChanged"/>: the slot is not <paramref name="owner"/>'s, or holds another item
    /// or another count now; <see cref="ItemsStatus.NoRoom"/>: the new count does not fit, the old stack stays;
    /// <see cref="ItemsStatus.Refused"/>: the game refused it; <see cref="ItemsStatus.Unavailable"/> when
    /// <see cref="StackReplacesAvailable"/> is false; <see cref="ItemsStatus.Invalid"/> for a bad argument. Only
    /// <see cref="ItemsStatus.Done"/> changed anything. A player's <see cref="ItemsReceivedEvent"/> for the new item is a
    /// give's (<see cref="ReceivedKind.Created"/>, <see cref="ItemsReceivedEvent.Mod"/> the replacing mod);
    /// <see cref="ItemsReceivedEvent.Replaces"/> stays none, as a plain stack has no ref. As for any take and give in one
    /// transaction, it counts what the player has more of: the same item in another count is received only as far as the
    /// new count is above the old one.</returns>
    /// <exception cref="KilnUnavailableException">The capability <c>kiln.items</c> is off.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    /// <example><code>
    /// // fresh meat spoils: the whole stack, if the player has not eaten from it since the read
    /// if (Items.StackReplacesAvailable &amp;&amp; Items.Read(player) is { } inventory)
    ///     foreach (var s in inventory.Slots)
    ///         if (s.Item == freshMeat) _ = Items.ReplaceStack(player, s, spoiledMeat, s.Count);
    /// </code></example>
    /// <seealso cref="Replace"/>
    [RequiresCapability(Caps.Service)]
    [ServerOnly]
    [TickThreadOnly]
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static Task<ItemsResult> ReplaceStack(EntityId owner, InventorySlot slot, ItemId item, int count = 1, Gear? gear = null,
        GiveOptions options = GiveOptions.None)
    {
        const string api = "Items.ReplaceStack";
        if (!ModContext.TryCallerOrRetired(api, System.Reflection.Assembly.GetCallingAssembly(), out var mod))
            return LateResult(owner, item, count);
        Require(api);
        if (!StackReplacesAvailable)
            return Task.FromResult(ItemsResult.Fail(ItemsStatus.Unavailable, owner, item, count,
                api + ": this Kiln runtime's kiln.items has no stack replacements (update Kiln)"));
        if (owner.IsNone) return Invalid(owner, item, count, "no owner");
        if (slot is null) return Invalid(owner, item, count, "no slot");
        if (slot.IsEmpty) return Invalid(owner, item, count, "the slot is empty");
        if (!slot.ItemEntity.IsNone || slot.IsGear)
            return Invalid(owner, item, count, $"the slot holds gear ({slot.Item}, an item entity): replace one piece of gear " +
                                               "with Items.Replace");
        var r = NewRequest(owner, item, count);
        if (GearFlags(ref r, gear, item) is { } bad) return Invalid(owner, item, count, bad);
        r.Flags |= ItemsNative.ReplaceStack;
        if (options.HasFlag(GiveOptions.Notify)) r.Flags |= ItemsNative.Notify;
        if (options.HasFlag(GiveOptions.DryRun)) r.Flags |= ItemsNative.DryRun;
        r.Slot = slot.Slot.Value;
        var rq = StackReplaceRequestOf(r, slot.Item, slot.Count);
        return SubmitAt(mod, false, &rq.Ex.Base, api);
    }

    /// <summary>The whole native request of a stack replacement: the give, sized as a KilnItemsStackReplaceRequest, then the
    /// item and the whole count of the stack replaced. Pure (tests).</summary>
    internal static ItemsNative.StackReplaceRequest StackReplaceRequestOf(ItemsNative.Request give, ItemId oldItem, int oldCount)
    {
        var rq = new ItemsNative.StackReplaceRequest
        {
            Ex = new ItemsNative.RequestEx { Base = give }, OldItem = oldItem.Value, OldCount = oldCount > 0 ? (uint)oldCount : 0,
        };
        rq.Ex.Base.Size = (uint)sizeof(ItemsNative.StackReplaceRequest);
        return rq;
    }
}
