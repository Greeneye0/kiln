// SPDX-License-Identifier: MIT
// A take that never destroys a socketed gem (0.2.0-dev.32.11, checked-take; owner pick 12-02 for Auto Loot): a plain take
// checks the slot, item and item entity when it runs, not the gem slot, so a gem socketed between the request and the step
// it ran in was destroyed with its carrier. Items.TakeChecked sends KILN_ITEMS_TAKE_CHECKED with a
// KilnItemsCheckedTakeRequest (native/core/abi/services/kiln_items.h); kiln.items reads the item entity's gem slot in the
// take's own transaction, right before the removal (native/services/items/engine.cpp take_check_ok, the same verified
// WeaponGemSlot accessor as Items.Replace's gem slot read).
// Since 0.2.0-dev.32.12 (take-unchanged): an item moved A -> B -> A keeps its item entity, its stamp and its slot, so the
// checks above could not tell it moved. A slot read with a move mark (InventorySlot.MoveMark, kiln.items' move history:
// native/services/items/history.h) is taken with KILN_ITEMS_TAKE_UNMOVED and a KilnItemsUnmovedTakeRequest: moved since the
// read, even back into the same slot, is SlotChanged.
namespace Kiln;

public static unsafe partial class Items
{
    // `Can(row) && ...`: the shape KILN121's guard table recognises (tools/ApiScan/CapabilityGuards.cs)
    /// <summary>True when <see cref="TakeChecked"/> works here: kiln.items (capability <c>kiln.items</c>), and this runtime's
    /// kiln.items takes a checked take (since 0.2.0-dev.32.11; an older one answers false, and <see cref="TakeChecked"/> is
    /// then <see cref="ItemsStatus.Unavailable"/> without sending anything). Gear is taken only while kiln.items can read
    /// gem slots on this server; otherwise a checked take of gear is <see cref="ItemsStatus.Refused"/> (plain stacks are
    /// taken). Read live.</summary>
    public static bool CheckedTakesAvailable => Can(Caps.Service) && CheckedTakesReported();

    // kiln.items' own answer (status2): it sets KILN_ITEMS_HAS_CHECKED_TAKE (an older runtime leaves the bit clear and refuses
    // the flag)
    private static bool CheckedTakesReported()
    {
        var t = V3;
        if (t == null) return false;
        ItemsNative.Status2 status = default;
        status.Size = (uint)sizeof(ItemsNative.Status2);
        return t->GetStatus2(&status) == ItemsNative.Ok && (status.Reserved & ItemsNative.HasCheckedTake) != 0;
    }

    /// <summary>True when reads carry move marks here (<see cref="InventorySlot.MoveMark"/>) and <see cref="TakeChecked"/>
    /// refuses an item that moved since its read, even one put back into the same slot (since 0.2.0-dev.32.12): kiln.items
    /// (capability <c>kiln.items</c>) keeps its move history on this server. False on an older Kiln, a game build whose
    /// inventory commit Kiln does not know, or after the history turned itself off (kiln.log says why): reads then give
    /// mark 0 and <see cref="TakeChecked"/> checks what it checked in 0.2.0-dev.32.11 (slot, item, item entity, stamp, gem
    /// slot). Read live.</summary>
    public static bool MoveMarksAvailable => Can(Caps.Service) && MoveMarksReported();

    // kiln.items' own answer (status2): it sets KILN_ITEMS_HAS_MOVE_MARKS while its move history runs or can start (an
    // older runtime leaves the bit clear and has no read_marked)
    private static bool MoveMarksReported()
    {
        var t = V3;
        if (t == null) return false;
        ItemsNative.Status2 status = default;
        status.Size = (uint)sizeof(ItemsNative.Status2);
        return t->GetStatus2(&status) == ItemsNative.Ok && (status.Reserved & ItemsNative.HasMoveMarks) != 0;
    }

    /// <summary>
    /// Takes everything in one slot as read, as <see cref="TakeSlot"/> does, but never destroys a socketed gem: kiln.items
    /// reads the slot's item (gear) again in the take's own transaction, right before the removal. A gem in its gem slot by
    /// then (socketed after <paramref name="slot"/> was read) is <see cref="ItemsStatus.GemSocketed"/>; another item, or
    /// another item entity than <paramref name="slot"/>'s (its <see cref="InventorySlot.Ref"/> stamp, when the read had one)
    /// is <see cref="ItemsStatus.SlotChanged"/>; a gem slot kiln.items cannot read is <see cref="ItemsStatus.Refused"/>. In
    /// all of those nothing is taken. An empty gem slot, or none, is taken with its item. A plain stack has no gem slot and
    /// is taken as <see cref="TakeSlot"/> takes it. <see cref="Take"/> and <see cref="TakeSlot"/> are unchanged.
    /// Since 0.2.0-dev.32.12, gear read with a <see cref="InventorySlot.MoveMark"/> (<see cref="MoveMarksAvailable"/>) must
    /// also not have moved since the read: an item taken out and put back into the same slot (by a player, the game or a
    /// mod) is <see cref="ItemsStatus.SlotChanged"/> too, though it is the same item in the same slot; read again to take
    /// it. A slot without a mark is checked as before.
    /// </summary>
    /// <param name="target">Whose inventory the slot belongs to.</param>
    /// <param name="slot">The slot as read (<see cref="Read"/>); an empty one is a result with <see cref="ItemsStatus.Invalid"/>.</param>
    /// <param name="dryRun">True: run every check and the transaction and roll it back; the result says what would happen.</param>
    /// <returns>A task that completes on the tick thread with a take's result. <see cref="ItemsStatus.GemSocketed"/>: a gem is
    /// in the item's gem slot; <see cref="ItemsStatus.SlotChanged"/>: the slot holds something else now, or the item moved
    /// since the read (it may be back);
    /// <see cref="ItemsStatus.Refused"/>: kiln.items cannot read the item's gem slot here (gear is never taken blindly);
    /// <see cref="ItemsStatus.Unavailable"/> when <see cref="CheckedTakesAvailable"/> is false. Only
    /// <see cref="ItemsStatus.Done"/> took anything.</returns>
    /// <exception cref="KilnUnavailableException">The capability <c>kiln.items</c> is off.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    /// <example><code>
    /// // salvage a looted piece only while its gem slot is empty, even if the player socketed a gem meanwhile
    /// ItemsResult r = await Items.TakeChecked(player, slot);
    /// if (r.Status == ItemsStatus.GemSocketed) { /* keep it: mark only */ }
    /// </code></example>
    /// <seealso cref="TakeSlot"/>
    /// <seealso cref="CheckedTakesAvailable"/>
    [RequiresCapability(Caps.Service)]
    [TickThreadOnly]
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static Task<ItemsResult> TakeChecked(EntityId target, InventorySlot slot, bool dryRun = false)
    {
        const string api = "Items.TakeChecked";
        var count = slot.ItemEntity.IsNone ? slot.Count : 1;
        if (!ModContext.TryCallerOrRetired(api, System.Reflection.Assembly.GetCallingAssembly(), out var mod))
            return LateResult(target, slot.Item, count);
        Require(api);
        if (!CheckedTakesReported())
            return Task.FromResult(ItemsResult.Fail(ItemsStatus.Unavailable, target, slot.Item, count,
                api + ": this Kiln runtime's kiln.items has no checked takes (update Kiln)"));
        if (slot.IsEmpty) return Invalid(target, slot.Item, 0, "the slot is empty");
        if (!slot.ItemEntity.IsNone && slot.MoveMark != 0)
        {
            // the read gave a move mark: it must still be the item's (an older runtime or a history off has none to check)
            if (!MoveMarksReported())
                return Task.FromResult(ItemsResult.Fail(ItemsStatus.Unavailable, target, slot.Item, count,
                    api + ": the slot's move mark cannot be checked: kiln.items keeps no move history now (see kiln.log); read the slot again"));
            var unmoved = UnmovedTakeRequestOf(target, slot, dryRun);
            return SubmitAt(mod, true, &unmoved.Checked.Base, api);
        }
        var rq = CheckedTakeRequestOf(target, slot, dryRun);
        return SubmitAt(mod, true, &rq.Base, api);
    }

    /// <summary>The whole native request of a checked take of gear read with a move mark (0.2.0-dev.32.12): the checked
    /// take of <see cref="CheckedTakeRequestOf"/>, sized as a KilnItemsUnmovedTakeRequest, with KILN_ITEMS_TAKE_UNMOVED and
    /// the slot's <see cref="InventorySlot.MoveMark"/> (kiln.items checks the item entity still has it). Pure (tests).</summary>
    internal static ItemsNative.UnmovedTakeRequest UnmovedTakeRequestOf(EntityId target, InventorySlot slot, bool dryRun)
    {
        var rq = new ItemsNative.UnmovedTakeRequest { Checked = CheckedTakeRequestOf(target, slot, dryRun), Mark = slot.MoveMark };
        rq.Checked.Base.Flags |= ItemsNative.TakeUnmoved;
        rq.Checked.Base.Size = (uint)sizeof(ItemsNative.UnmovedTakeRequest);
        return rq;
    }

    /// <summary>The whole native request of a checked take of <paramref name="slot"/> as read: an exact-slot take of
    /// everything in it (gear: its item entity), sized as a KilnItemsCheckedTakeRequest, with the stamp of its
    /// <see cref="InventorySlot.Ref"/> when the read had one (kiln.items checks the item entity still has it). Pure (tests).</summary>
    internal static ItemsNative.CheckedTakeRequest CheckedTakeRequestOf(EntityId target, InventorySlot slot, bool dryRun)
    {
        var gear = !slot.ItemEntity.IsNone;
        var r = NewRequest(target, slot.Item, gear ? 1 : slot.Count);
        r.Flags = ItemsNative.ExactSlot | ItemsNative.TakeChecked | (dryRun ? ItemsNative.DryRun : 0);
        r.Slot = slot.Slot.Value;
        if (gear) r.Pide = slot.ItemEntity.Value;
        uint stamp = 0;
        var serial = slot.Ref.Entity.Serial;
        if (gear && !slot.Ref.IsNone && slot.Ref.Entity.Id == slot.ItemEntity &&
            IdentitySources.PlaceOf(serial) == EntitySourceOrder.Items &&
            (serial & IdentitySources.MaxStampValue) is > 0 and <= uint.MaxValue)
            stamp = (uint)(serial & IdentitySources.MaxStampValue);
        var rq = new ItemsNative.CheckedTakeRequest { Base = r, Stamp = stamp };
        rq.Base.Size = (uint)sizeof(ItemsNative.CheckedTakeRequest);
        return rq;
    }
}
