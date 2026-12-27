// SPDX-License-Identifier: MIT
// Optional messages 5..7 on kiln:storage. Only the owner sees their sheet. No page,
// entity, stamp, filter, item or target player is accepted from a client.
using System.Collections.Concurrent;

namespace Kiln;

internal readonly record struct EquipmentChoice(ItemId Item, int Count, int Level, uint Fits);
internal sealed record EquipmentSheet(uint View, uint Seq, ExtraEquipmentSlotView[] Slots, EquipmentChoice[] Pack, ItemsStatus Result)
{
    internal const ushort Id = 5;
    internal const int MaxSlots = 32, MaxPack = 32 * 8; // 32 fits in EquipmentChoice.Fits (uint bitmask); Items.Read
    internal const int MaxBytes = 16 + MaxSlots * (StorageNative.KeyMax + 2 * EquipmentText.MaxBytes + 32) + MaxPack * 16;

    internal static void Encode(EquipmentSheet m, NetWriter w)
    {
        w.UInt32(m.View).UInt32(m.Seq).Byte((byte)m.Result).Byte((byte)m.Slots.Length);
        foreach (var s in m.Slots)
            w.String(s.FullId).String(s.SentName).String(s.SentGroup).UInt32(s.Icon.Value).UInt32(s.Item.Value).Int32(s.Count).Int32(s.Level);
        w.UInt16((ushort)m.Pack.Length);
        foreach (var p in m.Pack) w.UInt32(p.Item.Value).Int32(p.Count).Int32(p.Level).UInt32(p.Fits);
    }

    internal static EquipmentSheet Decode(ref NetReader r)
    {
        var view = r.UInt32();
        var seq = r.UInt32();
        var result = (ItemsStatus)r.Byte();
        var n = r.Byte();
        if (view == 0 || seq == 0 || n > MaxSlots || !Enum.IsDefined(result)) throw new NetFormatException("Invalid equipment sheet");
        var slots = new ExtraEquipmentSlotView[n];
        var ids = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < n; i++)
        {
            var s = new ExtraEquipmentSlotView(r.String(StorageNative.KeyMax), r.String(EquipmentText.MaxBytes), r.String(EquipmentText.MaxBytes),
                new(r.UInt32()), new(r.UInt32()), r.Int32(), r.Int32());
            if (!PlayerStorage.FullKeyRule.IsMatch(s.FullId) || s.FullId.Contains('\n') || !ids.Add(s.FullId) ||
                !EquipmentText.Valid(s.SentName) || !EquipmentText.Valid(s.SentGroup) || s.Icon.IsNone ||
                s.Count < 0 || s.Item.IsNone != (s.Count == 0) || s.Level < 0)
                throw new NetFormatException("Invalid equipment slot");
            slots[i] = s;
        }
        var count = r.UInt16();
        if (count > MaxPack) throw new NetFormatException("Too many backpack choices");
        var pack = new EquipmentChoice[count];
        for (var i = 0; i < count; i++)
        {
            var p = new EquipmentChoice(new(r.UInt32()), r.Int32(), r.Int32(), r.UInt32());
            if (p.Item.IsNone || p.Count <= 0 || p.Level < 0 || p.Fits == 0 || (n < 32 && (p.Fits >> n) != 0))
                throw new NetFormatException("Invalid backpack choice");
            pack[i] = p;
        }
        StorageMirrorUpdate.Padding(ref r);
        return new(view, seq, CosmeticGliderSlot.GroupSlots(slots), pack, result);
    }

    internal bool Allows(int slot, int choice) =>
        (uint)slot < Slots.Length && (choice == -1 ? !Slots[slot].Item.IsNone :
            (uint)choice < Pack.Length && Slots[slot].Item.IsNone && (Pack[choice].Fits & (1u << slot)) != 0);
}

internal readonly record struct EquipmentPick(uint View, uint Seq, int Slot, int Choice)
{
    internal const ushort Id = 6;

    internal static void Encode(EquipmentPick m, NetWriter w) =>
        w.UInt32(m.View).UInt32(m.Seq).Byte((byte)m.Slot).Int32(m.Choice);

    internal static EquipmentPick Decode(ref NetReader r)
    {
        var p = new EquipmentPick(r.UInt32(), r.UInt32(), r.Byte(), r.Int32());
        if (p.View == 0 || p.Seq == 0 || p.Slot >= EquipmentSheet.MaxSlots || p.Choice is < -1 or >= EquipmentSheet.MaxPack)
            throw new NetFormatException("Invalid equipment pick");
        StorageMirrorUpdate.Padding(ref r);
        return p;
    }
}

internal readonly record struct EquipmentAck(uint View, uint Seq)
{
    internal const ushort Id = 7;
    internal static EquipmentAck Decode(ref NetReader r)
    {
        var a = new EquipmentAck(r.UInt32(), r.UInt32());
        StorageMirrorUpdate.Padding(ref r);
        return a;
    }
}

// The server retains the snapshots including instance stamps. A replacement with an
// identical-looking item invalidates an old pick even if the rendered icon did not change.
internal sealed record EquipmentSnapshot((ExtraEquipmentSlot Slot, InventorySlot Cell)[] Slots,
    InventorySlot[] Sources, EquipmentChoice[] Choices)
{
    internal static readonly EquipmentSnapshot Empty = new([], [], []);

    internal static EquipmentSnapshot Read(EntityId player, ExtraEquipmentSlot[] slots)
    {
        if (slots.Length == 0) return Empty;
        List<(ExtraEquipmentSlot Slot, InventorySlot Cell)> ready = [];
        foreach (var slot in slots)
        {
            if (ready.Count == EquipmentSheet.MaxSlots) break;
            if (slot.Cell(player) is { } cell) ready.Add((slot, cell));
        }
        if (ready.Count == 0) return Empty;
        List<InventorySlot> sources = [];
        List<EquipmentChoice> choices = [];
        if (Items.Read(player) is { Initialized: true, IsPlayer: true } pack)
        {
            var bars = PlayerSlots.ActionBars(player);
            Dictionary<ItemId, uint> fitByItem = [];
            foreach (var s in pack.Slots)
            {
                if (s.Category != InventoryCategory.Generic || s.IsEmpty || s.IsEquipped ||
                    s.Slot.Inventory == bars.First || s.Slot.Inventory == bars.Second) continue;
                if (!fitByItem.TryGetValue(s.Item, out var fits))
                {
                    for (var i = 0; i < ready.Count; i++)
                        if (ready[i].Slot.Accepts(s.Item)) fits |= 1u << i;
                    fitByItem.Add(s.Item, fits);
                }
                if (fits == 0) continue;
                sources.Add(s);
                choices.Add(new(s.Item, s.Count, s.Level, fits));
            }
        }
        return new([.. ready], [.. sources], [.. choices]);
    }

    internal bool Same(EquipmentSnapshot other) => Slots.AsSpan().SequenceEqual(other.Slots) &&
        Sources.AsSpan().SequenceEqual(other.Sources) && Choices.AsSpan().SequenceEqual(other.Choices);

    internal EquipmentSheet Sheet(uint view, uint seq, ItemsStatus result) => new(view, seq,
        CosmeticGliderSlot.GroupSlots([.. Slots.Select(s => new ExtraEquipmentSlotView(s.Slot.FullId, s.Slot.DisplayName, s.Slot.Group, s.Slot.Icon,
            s.Cell.Item, s.Cell.Count, s.Cell.Level))]), Choices, result);
}

internal static partial class PlayerStorageMirror
{
    // A solo game can still use its local sheet without opening a network channel.
    private static readonly NetStorageMirrorLink LocalSheet = new(null);
    private static EquipmentSheet? _sheet;
    private static readonly ConcurrentQueue<(EntityId Player, EquipmentPick Pick)> SheetPicks = new();
    internal static EquipmentSheet? Sheet => Volatile.Read(ref _sheet);
    internal static IReadOnlyList<ExtraEquipmentSlotView> LocalExtraEquipment => Sheet is { } s ? Array.AsReadOnly(s.Slots) : [];
    internal static Action? SheetChanged;

    private static void ApplySheet(EquipmentSheet? next)
    {
        var previous = Sheet;
        if (next != null && previous?.View == next.View && previous.Seq >= next.Seq) return;
        Interlocked.Exchange(ref _sheet, next);
        // An empty, cleared or cross-view sheet also retires the panel's active visit.
        if (previous?.Slots.Length > 0 || next?.Slots.Length > 0) SheetChanged?.Invoke();
    }

    internal static void ReceiveSheet(EquipmentSheet m)
    {
        if (_link is { Hosting: true }) return;
        ApplySheet(m);
        _channel?.SendToServer(new EquipmentAck(m.View, m.Seq));
    }

    internal static bool PickEquipment(EquipmentSheet shown, int slot, int choice, bool remoteOnly = false)
    {
        if (!ReferenceEquals(Sheet, shown) || !shown.Allows(slot, choice)) return false;
        var link = _link ?? LocalSheet;
        var pick = new EquipmentPick(shown.View, shown.Seq, slot, choice);
        if (!link.Hosting) return link.SendEquipmentPick(pick);
        if (remoteOnly) return false; // A world transition must never redirect a remote submit into the host queue.
        var player = link.LocalPlayer;
        if (player.IsNone || SheetPicks.Count >= MaxLocalPicks) return false;
        SheetPicks.Enqueue((player, pick));
        return true;
    }

    private sealed class SheetState
    {
        internal EquipmentSnapshot Snapshot = EquipmentSnapshot.Empty;
        internal EquipmentSheet? Sent;
        internal Task<MoveResult>? Pending;
        internal ModContext? Owner;
        internal long SentMs, WaitMs = FirstWaitMs;
        internal bool Acked, NeedsRefresh;
    }

    private static void SendSheet(IStorageMirrorLink link, StorageMirrorViewer viewer, View view, long now, ExtraEquipmentSlot[] slots)
    {
        var state = view.Equipment;
        // Retiring an owner drops its callbacks, so its task may never complete.
        if (state.Pending is { IsCompleted: false } && state.Owner is { Alive: true }) return;
        var snapshot = EquipmentSnapshot.Read(viewer.Player, slots);
        var completed = state.Pending;
        var same = !state.NeedsRefresh && snapshot.Same(state.Snapshot);
        if (same && completed == null && (state.Sent == null || state.Acked || now - state.SentMs < state.WaitMs)) return;
        var result = completed == null ? ItemsStatus.Done :
            completed.IsCompletedSuccessfully ? completed.Result.Status : ItemsStatus.Dropped;
        var update = same && completed == null && state.Sent != null ? state.Sent :
            snapshot.Sheet(view.Id, (state.Sent?.Seq ?? 0) + 1, result);
        if (viewer.Local) ApplySheet(update);
        else if (!link.SendSheet(viewer.Player, update)) return;
        else if (update.Slots.Length != 0) RemoteSheets[viewer.Player.Value] = viewer.Account;
        state.Pending = null;
        state.Owner = null;
        state.Snapshot = snapshot;
        state.NeedsRefresh = false;
        state.WaitMs = ReferenceEquals(update, state.Sent) ? Math.Min(state.WaitMs * 2, MaxWaitMs) : FirstWaitMs;
        state.Sent = update;
        state.SentMs = now;
        state.Acked = viewer.Local;
    }

    internal static void AckSheet(EntityId player, EquipmentAck ack)
    {
        if (Views.TryGetValue(player.Value, out var view) && view.Id == ack.View && view.Equipment.Sent?.Seq == ack.Seq)
        {
            view.Equipment.Acked = true;
            if (view.Equipment.Sent.Slots.Length == 0) RemoteSheets.Remove(player.Value);
        }
    }

    // The Equipment Manager's pick in a hosted world: checked as every other pick, on the tick thread in this step.
    // Through SheetPicks it could wait for the end of a pause and run then.
    internal static bool PickHostedEquipment(EntityId player, EquipmentSheet shown, int slot, int choice) =>
        Game.IsTickThread && ReferenceEquals(Sheet, shown) &&
        Views.TryGetValue(player.Value, out var view) && view.Local && ReferenceEquals(view.Equipment.Sent, shown) &&
        TryHandleEquipment(player, new(shown.View, shown.Seq, slot, choice));

    internal static void HandleEquipment(EntityId player, EquipmentPick pick) => TryHandleEquipment(player, pick);

    private static bool TryHandleEquipment(EntityId player, EquipmentPick pick)
    {
        if (player.IsNone || !Views.TryGetValue(player.Value, out var view) || pick.View != view.Id ||
            view.Equipment is not { Pending: null, Sent: { } sheet } state || pick.Seq != sheet.Seq ||
            !sheet.Allows(pick.Slot, pick.Choice) || Players.Find(player) is not { InGame: true } live ||
            live.Handle != view.Handle || live.JoinedStep != view.Joined || live.AccountId != view.Account) return false;
        var (slot, cell) = state.Snapshot.Slots[pick.Slot];
        var from = pick.Choice == -1 ? null : state.Snapshot.Sources[pick.Choice];
        var outer = ModAttribution.Capture();
        try
        {
            state.Owner = slot.Storage.Mod;
            outer.SwitchTo(state.Owner);
            state.Pending = slot.Change(player, from, cell);
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or ArgumentException)
        {
            state.Pending = Task.FromResult(MoveResult.Fail(ItemsStatus.Unavailable, MoveKind.Stack, player, default, e.Message));
        }
        finally { outer.Restore(); }
        return true;
    }
}
