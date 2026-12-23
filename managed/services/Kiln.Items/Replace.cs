// SPDX-License-Identifier: MIT
// Replacing one particular item (0.2.0-dev.32.11, owner pick 12-02 for Loot Leveler and Auto Loot): Items.Replace gives a
// new item in place of an old one in one transaction, and the new item's ItemsReceivedEvent names the old one
// (ItemsReceivedEvent.Replaces) so other mods can follow it. kiln.items' KILN_ITEMS_REPLACE_LINKED with a
// KilnItemsReplaceRequest (native/core/abi/services/kiln_items.h); the checks in native/services/items/engine.cpp
// (run_give), the link only from the committed op list in native/services/items/received_logic.h.
namespace Kiln;

public static unsafe partial class Items
{
    // `Can(row) && ...`: the shape KILN121's guard table recognises (tools/ApiScan/CapabilityGuards.cs), so a mod that
    // asks this before Items.Replace has asked for kiln.items and items.instances
    /// <summary>True when <see cref="Replace"/> works here: kiln.items (capability <c>kiln.items</c>) with item instances
    /// (capability <c>items.instances</c>: the old item is checked against its stamp), and this runtime's kiln.items takes a
    /// declared replacement (since 0.2.0-dev.32.11; an older one answers false, and <see cref="Replace"/> is then
    /// <see cref="ItemsStatus.Unavailable"/> without sending anything). Read live.</summary>
    public static bool ReplacesAvailable => Can(Caps.Service) && Can(Caps.Instances) && ReplacesReported();

    // kiln.items' own answer (status2): it sets KILN_ITEMS_HAS_REPLACE_LINKED (an older runtime leaves the bit clear and
    // refuses the flag)
    private static bool ReplacesReported()
    {
        var t = V3;
        if (t == null) return false;
        ItemsNative.Status2 status = default;
        status.Size = (uint)sizeof(ItemsNative.Status2);
        return t->GetStatus2(&status) == ItemsNative.Ok && (status.Reserved & ItemsNative.HasReplaceLinked) != 0;
    }

    // Why Replace cannot run here, in words (its status is Unavailable).
    private static string ReplacesMissing()
    {
        const string api = "Items.Replace: ";
        if (T == null) return api + "kiln.items is unavailable";
        if (!Can(Caps.Instances))
            return api + "item instances are off (capability items.instances: " + Capabilities.Why(Caps.Instances) + ")";
        return api + "this Kiln runtime's kiln.items has no replacements (update Kiln)";
    }

    /// <summary>
    /// Gives <paramref name="item"/> in place of one particular item, in one transaction: <paramref name="old"/> is taken out
    /// of its slot in <paramref name="owner"/>'s inventories and the new item is created, in that slot when it fits there,
    /// otherwise in an empty one; or neither happens. The new item's <see cref="ItemsReceivedEvent"/> names the old one
    /// (<see cref="ItemsReceivedEvent.Replaces"/>), so other mods can follow it: a looted piece to its levelled copy, its
    /// next tier or a re-rolled one. Kiln names it only when this very transaction removed exactly that item from that
    /// player.
    /// </summary>
    /// <param name="owner">Whose inventories hold <paramref name="old"/> and get the new item: a player (only a player's
    /// <see cref="ItemsReceivedEvent"/> carries the link), a chest, a villager.</param>
    /// <param name="old">The item to replace, as one particular item: <see cref="ItemsReceivedEvent.Ref"/>,
    /// <see cref="InventorySlot.Ref"/>, a give result's <see cref="ItemChange.Ref"/>, <see cref="Held"/>. Gear only (an item
    /// entity): a plain stack has no ref. Not worn or held, and no gem in its gem slot (the old item entity is destroyed,
    /// a gem in it with it: <see cref="ItemsStatus.Refused"/>). An empty gem slot is fine: it goes with the old item, and
    /// the new item has one only by the game's own roll or <see cref="Gear.GemSlot"/>. Kiln reads the gem slot again in
    /// the transaction, right before the take: a gem put in since, or a gem slot it cannot read, is
    /// <see cref="ItemsStatus.Refused"/>; a gem slot that appeared or went since is <see cref="ItemsStatus.SlotChanged"/>.</param>
    /// <param name="item">The new item: the same item (a copy with other gear values) or another one.</param>
    /// <param name="count">How many of the new item (default 1); gear: 1.</param>
    /// <param name="gear">The new item's level, rarity, unlocked upgrades and gem slot, as
    /// <see cref="Give(EntityId, ItemId, int, Gear?, GiveOptions, SlotId?)"/> takes them; null for the game's defaults.</param>
    /// <param name="options"><see cref="GiveOptions.Notify"/> (the game's "+N" popup and PickupEvent for the new item) and
    /// <see cref="GiveOptions.DryRun"/>. All or nothing and no merging always hold: <see cref="GiveOptions.AllOrNothing"/>
    /// and <see cref="GiveOptions.NoMerge"/> change nothing.</param>
    /// <returns>A task that completes on the tick thread with a give's result: <see cref="ItemsResult.Changes"/> are the new
    /// item's slots and refs. <see cref="ItemsStatus.SlotChanged"/>: <paramref name="old"/> is gone, its ref is stale (its
    /// id names another item, or its stamp is not the item's), it is in no slot or not in <paramref name="owner"/>'s
    /// inventories, or its slot or gem slot changed before the step the replacement ran in; <see cref="ItemsStatus.Refused"/>:
    /// worn or held, a gem in its gem slot (or a gem slot Kiln cannot read), more than one piece of gear, or the game refused it; <see cref="ItemsStatus.NoRoom"/>;
    /// <see cref="ItemsStatus.Unavailable"/> when <see cref="ReplacesAvailable"/> is false; <see cref="ItemsStatus.Invalid"/>
    /// for a bad argument. Only <see cref="ItemsStatus.Done"/> changed anything.</returns>
    /// <exception cref="KilnUnavailableException">The capability <c>kiln.items</c> is off.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    /// <example><code>
    /// Events.On&lt;ItemsReceivedEvent&gt;(e =>
    /// {
    ///     if (e.Ref.IsNone || e.Mod == "my-leveller" || !Items.ReplacesAvailable) return;   // gear only; not our own copies
    ///     _ = Items.Replace(e.Player, e.Ref, e.Item, gear: new Gear(Level: 30));         // its event names e.Ref
    /// });
    /// </code></example>
    /// <seealso cref="ItemsReceivedEvent.Replaces"/>
    [RequiresCapability(Caps.Service)]
    [RequiresCapability(Caps.Instances)]
    [ServerOnly]
    [TickThreadOnly]
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static Task<ItemsResult> Replace(EntityId owner, ItemInstanceRef old, ItemId item, int count = 1, Gear? gear = null,
        GiveOptions options = GiveOptions.None)
    {
        const string api = "Items.Replace";
        if (!ModContext.TryCallerOrRetired(api, System.Reflection.Assembly.GetCallingAssembly(), out var mod))
            return LateResult(owner, item, count);
        Require(api);
        if (!ReplacesAvailable)
            return Task.FromResult(ItemsResult.Fail(ItemsStatus.Unavailable, owner, item, count, ReplacesMissing()));
        if (owner.IsNone) return Invalid(owner, item, count, "no owner");
        if (old.IsNone) return Invalid(owner, item, count, "no item to replace");
        if (IdentitySources.PlaceOf(old.Entity.Serial) != EntitySourceOrder.Items ||
            (old.Entity.Serial & IdentitySources.MaxStampValue) is 0 or > uint.MaxValue)
            return Invalid(owner, item, count, $"{old} is not a ref of an item entity (no kiln.items stamp): take it from an " +
                                               "ItemsReceivedEvent, a slot's Ref, a give result or Items.Held");
        var stamp = (uint)(old.Entity.Serial & IdentitySources.MaxStampValue);
        // where it is now (its holder may be a worn backpack: kiln.items checks the slot is one of owner's when it runs)
        if (ItemInstances.Read(old, out var seen) is not { } now)
            return Task.FromResult(ItemsResult.Fail(ItemsStatus.SlotChanged, owner, item, count,
                $"{old} is gone, or the ref is stale (its id names another item now)"));
        if (!now.Location.IsPlaced)
            return Task.FromResult(ItemsResult.Fail(ItemsStatus.SlotChanged, owner, item, count, $"{old} is in no inventory slot now"));
        // its gem slot as seen now (kiln.items replaces it only while the gem slot is still this, read in the transaction)
        var socket = ItemsNative.ReplaceSocketNone;
        if ((seen.Flags & ItemsNative.InstGem) != 0)
        {
            if (seen.Gem != 0)
                return Task.FromResult(ItemsResult.Fail(ItemsStatus.Refused, owner, item, count,
                    $"{old} has a gem in its gem slot: replacing it would destroy the gem (take the gem out first)"));
            socket = ItemsNative.ReplaceSocketEmpty;
        }
        var r = NewRequest(owner, item, count);
        if (GearFlags(ref r, gear, item) is { } bad) return Invalid(owner, item, count, bad);
        r.Flags |= ItemsNative.ReplaceLinked;
        if (options.HasFlag(GiveOptions.Notify)) r.Flags |= ItemsNative.Notify;
        if (options.HasFlag(GiveOptions.DryRun)) r.Flags |= ItemsNative.DryRun;
        r.Slot = now.Location.Slot.Value;
        r.Pide = old.Entity.Id.Value;
        return SubmitReplace(mod, ReplaceRequestOf(r, old.Item, stamp, socket), api);
    }

    /// <summary>The whole native request of a replacement: the give, sized as a KilnItemsReplaceRequest, then the old item,
    /// its stamp and the gem slot seen on it (<see cref="ItemsNative.ReplaceSocketNone"/> / <see cref="ItemsNative.ReplaceSocketEmpty"/>).
    /// Pure (tests).</summary>
    internal static ItemsNative.ReplaceRequest ReplaceRequestOf(ItemsNative.Request give, ItemId oldItem, uint oldStamp,
        uint oldSocket = ItemsNative.ReplaceSocketNone)
    {
        var rq = new ItemsNative.ReplaceRequest
        {
            Ex = new ItemsNative.RequestEx { Base = give }, OldItem = oldItem.Value, OldStamp = oldStamp, OldSocket = oldSocket,
        };
        rq.Ex.Base.Size = (uint)sizeof(ItemsNative.ReplaceRequest);
        return rq;
    }
}
