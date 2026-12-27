// SPDX-License-Identifier: MIT
// Equipment layouts (GitHub issue 168, on player storage, issue 128): a player's worn gear and the player's own backpack
// and PlayerStorage cells changed together in one inventory transaction (kiln.items.layout v1,
// native/core/abi/services/kiln_items_layout.h). A layout rides the equipment sets' queue, decision and checks
// (EquipSets.cs); this file has its model, its argument rules, its native mirror and Items.EquipLayout.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>
/// One gear slot of an <see cref="GearLayout"/>: what it holds now and what it holds afterwards. <see cref="Worn"/>
/// is the item the slot must hold when the layout runs (<see cref="ItemInstanceRef.None"/>: the slot must be empty); it
/// goes to <see cref="ReturnTo"/>. <see cref="Incoming"/> is the item the slot gets, taken from <see cref="Source"/>
/// (<see cref="ItemInstanceRef.None"/>: the slot is left empty, an explicit clear). Build one with
/// <see cref="Replace"/>, <see cref="Fill"/>, <see cref="Clear"/> or <see cref="Empty"/>. Every cell is one of the player's
/// own: a backpack cell (not an equipment page, not the action bar) or a cell of one of the player's own
/// <see cref="PlayerStorage"/> storages (<see cref="PlayerStorage.Slot"/>). Since 0.2.0-dev.32.1.
/// </summary>
/// <param name="Slot">A gear slot: vanity, armour, the rings, the shield, the hook or the glider (not the ranged weapon,
/// arrow, spell and bait slots, whose items the game selects where they lie: its equip moves nothing; nor the
/// backpack).</param>
/// <param name="Worn">The item the slot holds now (with its kiln.items stamp), or none.</param>
/// <param name="ReturnTo">Where <paramref name="Worn"/> goes: empty now, or the <paramref name="Source"/> of an item
/// this layout equips (its replacement's own cell, say). None when nothing is worn.</param>
/// <param name="Incoming">The item the slot holds afterwards (with its kiln.items stamp), or none.</param>
/// <param name="Source">Where <paramref name="Incoming"/> is now. None when nothing comes in.</param>
public sealed record GearLayoutSlot(EquipmentSlot Slot, ItemInstanceRef Worn, SlotId ReturnTo, ItemInstanceRef Incoming, SlotId Source)
{
    /// <summary>The slot holds <paramref name="worn"/>, which goes to <paramref name="returnTo"/>; it gets
    /// <paramref name="incoming"/> from <paramref name="source"/>.</summary>
    public static GearLayoutSlot Replace(EquipmentSlot slot, ItemInstanceRef worn, SlotId returnTo, ItemInstanceRef incoming, SlotId source) =>
        new(slot, worn, returnTo, incoming, source);

    /// <summary>The slot is empty now and gets <paramref name="incoming"/> from <paramref name="source"/>.</summary>
    public static GearLayoutSlot Fill(EquipmentSlot slot, ItemInstanceRef incoming, SlotId source) => new(slot, ItemInstanceRef.None, default, incoming, source);

    /// <summary>The slot holds <paramref name="worn"/>, which goes to <paramref name="returnTo"/>; the slot is left empty.</summary>
    public static GearLayoutSlot Clear(EquipmentSlot slot, ItemInstanceRef worn, SlotId returnTo) => new(slot, worn, returnTo, ItemInstanceRef.None, default);

    /// <summary>The slot must be empty now and stays empty (an expectation only).</summary>
    public static GearLayoutSlot Empty(EquipmentSlot slot) => new(slot, ItemInstanceRef.None, default, ItemInstanceRef.None, default);
}

/// <summary>
/// A staff/bow selection (slot 12) inside a layout, not a worn-gear slot. Wands use main hand (25) and are not covered.
/// Deselects first, moves explicitly named cells, then selects in place in a linked backpack cell, all in one transaction.
/// Since 0.2.0-dev.32.2.
/// </summary>
/// <param name="Selected">The currently selected stamped item, or none.</param>
/// <param name="SelectedCell">Its raw selection cell, or none when nothing is selected.</param>
/// <param name="Incoming">The desired stamped item, or none to clear.</param>
/// <param name="Source">The incoming item's cell (or its final cell when already there).</param>
/// <param name="FinalCell">A linked backpack cell, never PlayerStorage; none clears the selection.</param>
/// <param name="ReturnTo">Optional return cell for the old weapon; none leaves it in place.</param>
public sealed record RangedLayout(ItemInstanceRef Selected, SlotId SelectedCell, ItemInstanceRef Incoming, SlotId Source, SlotId FinalCell, SlotId ReturnTo)
{
    /// <summary>Selects the incoming item at finalCell, returning the old item when returnTo is given. Since 0.2.0-dev.32.2.</summary>
    public static RangedLayout Select(ItemInstanceRef selected, SlotId selectedCell, ItemInstanceRef incoming, SlotId source, SlotId finalCell, SlotId returnTo = default) =>
        new(selected, selectedCell, incoming, source, finalCell, returnTo);

    /// <summary>Clears the selection, optionally returning the old weapon to returnTo. Since 0.2.0-dev.32.2.</summary>
    public static RangedLayout Clear(ItemInstanceRef selected, SlotId selectedCell, SlotId returnTo = default) =>
        new(selected, selectedCell, ItemInstanceRef.None, default, default, returnTo);
}

/// <summary>
/// A player's gear and the player's own backpack and storage cells, changed together: up to 20 gear slots
/// (<see cref="GearLayoutSlot"/>) and up to 32 cells that must be empty now (<see cref="ExpectEmpty"/>). Applied
/// with <see cref="Items.EquipLayout"/> in one inventory transaction: either every slot and cell is as the layout says,
/// or nothing changed (see <see cref="GearLayoutStatus.Indeterminate"/> for the one exception). Scoped to one
/// session of the player (<see cref="Scope"/>: <see cref="Items.ScopeOf"/>, or a captured set's). An item that returns
/// into the cell its replacement comes from passes through a free cell the layout names (one of
/// <see cref="ExpectEmpty"/>, or a return cell that is empty until its own item arrives). Since 0.2.0-dev.32.1.
/// </summary>
/// <param name="Scope">This process, this server world and this session of the player.</param>
/// <param name="Slots">The gear slots (a copy is kept).</param>
/// <param name="ExpectEmpty">Cells that must be empty now (a copy is kept; null: none).</param>
public sealed record GearLayout(EquipmentSetScope Scope, IReadOnlyList<GearLayoutSlot> Slots, IReadOnlyList<SlotId>? ExpectEmpty = null)
{
    /// <summary>Optional staff/bow selection in the same transaction. Since 0.2.0-dev.32.2.</summary>
    public RangedLayout? Ranged { get; init; }

    /// <summary>The gear slots (a copy of the list it was made with).</summary>
    public IReadOnlyList<GearLayoutSlot> Slots { get; init; } = EquipmentLists.Freeze(Slots);

    /// <summary>The cells that must be empty now (a copy; empty when none were given).</summary>
    public IReadOnlyList<SlotId> ExpectEmpty { get; init; } = EquipmentLists.Freeze(ExpectEmpty ?? []);
}

/// <summary>How an <see cref="Items.EquipLayout"/> ended. Since 0.2.0-dev.32.1.</summary>
public enum GearLayoutStatus
{
    /// <summary>Every slot and cell is as the layout says, in one committed transaction.</summary>
    Done = 0,
    /// <summary>Every entry is an expectation only, and holds: nothing ran.</summary>
    NoChange = 1,
    /// <summary>A dry run: the transaction ran, was rolled back, and the gear and the storages were checked to be as before.</summary>
    Simulated = 2,
    /// <summary>A <c>PlayerEquippingEvent</c> handler canceled it: nothing ran.</summary>
    Canceled = 3,
    /// <summary>A slot or cell does not hold what the layout expects (a stale cell), or the player's inventory or
    /// storages changed between the check and the transaction, or the scope is another session's: nothing changed.</summary>
    Stale = 4,
    /// <summary>Refused before or during the transaction (a cell that is not the player's own, an item that does not fit,
    /// a storage filter, no free cell for an exchange, the game refused a step); rolled back and checked: nothing changed.</summary>
    Refused = 5,
    /// <summary>The game's commit rolled the transaction back by itself, checked: nothing changed.</summary>
    CommitRolledBack = 6,
    /// <summary>Never ran: the world stopped, the asking mod unloaded first, or it waited 10 s.</summary>
    Dropped = 7,
    /// <summary>The indeterminate result: the transaction left the gear and the storages neither as asked nor as before,
    /// or the game faulted inside it. Read the state back before you retry. Equipment sets, layouts and single equips are
    /// off until the server, or the hosting player's game, restarts.</summary>
    Indeterminate = 8,
    /// <summary>Nothing changed: layouts are off (they went off after the call was accepted, or the game faulted in a read
    /// before the transaction: sets and layouts are then off until a restart), or a storage the layout names cannot be
    /// changed now (player storage persistence is unavailable, or the storage is going away; checked at the call and again
    /// inside the transaction's program).</summary>
    Unavailable = 9,
    /// <summary>The native service or capability does not support ranged layouts; nothing ran. Since 0.2.0-dev.32.2.</summary>
    Unsupported = 10,
}

/// <summary>One backpack or storage cell a committed layout changed. Since 0.2.0-dev.32.1.</summary>
/// <param name="Cell">The cell.</param>
/// <param name="Before">What it held before (none: empty).</param>
/// <param name="After">What it holds after the commit.</param>
public sealed record GearLayoutCellChange(SlotId Cell, EquipmentSlotValue Before, EquipmentSlotValue After);

/// <summary>
/// What <see cref="Items.EquipLayout"/> did. <see cref="Ok"/> for Done, NoChange and Simulated; every other status
/// changed nothing, except <see cref="GearLayoutStatus.Indeterminate"/> (<see cref="Indeterminate"/>). The changes
/// are the slots and cells a commit really changed (empty otherwise). Since 0.2.0-dev.32.1.
/// </summary>
/// <param name="Status">The outcome.</param>
/// <param name="Reason">Why, for anything but Done, NoChange and Simulated; it starts with its code (<c>Stale: ...</c>,
/// <c>NoRoom: ...</c>, <c>Filtered: ...</c>, <c>NotHere: ...</c>).</param>
/// <param name="Player">The player.</param>
/// <param name="Ticket">kiln.items' ticket (0 when refused before it was queued).</param>
/// <param name="Decision">The <c>PlayerEquippingEvent</c> decision; null when none was filed.</param>
/// <param name="DryRun">Asked with <see cref="EquipOptions.DryRun"/>.</param>
/// <param name="Committed">The game's commit ran.</param>
/// <param name="FailedStep">The step the game refused, or that found an item not where the plan put it; null for none.</param>
/// <param name="GameError">The game's error code of that step; 0 none.</param>
/// <param name="Slots">The equipment slots a commit changed (a copy).</param>
/// <param name="Cells">The backpack and storage cells a commit changed (a copy).</param>
public sealed record GearLayoutResult(GearLayoutStatus Status, string? Reason, EntityId Player, ulong Ticket, DecisionId? Decision, bool DryRun,
    bool Committed, int? FailedStep, int GameError, IReadOnlyList<EquipmentSlotChange> Slots, IReadOnlyList<GearLayoutCellChange> Cells) : IKilnResult
{
    /// <summary>The equipment slots a commit changed (a copy).</summary>
    public IReadOnlyList<EquipmentSlotChange> Slots { get; init; } = EquipmentLists.Freeze(Slots);

    /// <summary>The backpack and storage cells a commit changed (a copy).</summary>
    public IReadOnlyList<GearLayoutCellChange> Cells { get; init; } = EquipmentLists.Freeze(Cells);

    /// <summary>The selected ranged cell after the layout; guaranteed by the executor's final check on Done.
    /// For Simulated this is the requested final cell (the dry run was rolled back); default for other outcomes or no
    /// ranged intent, and for a clear. Since 0.2.0-dev.32.2.</summary>
    public SlotId RangedCell { get; init; }

    /// <summary>True for Done, NoChange and Simulated.</summary>
    public bool Ok => Status is GearLayoutStatus.Done or GearLayoutStatus.NoChange or GearLayoutStatus.Simulated;

    /// <summary>True for <see cref="GearLayoutStatus.Indeterminate"/>: something may have changed; read the gear and
    /// the storages back before retrying.</summary>
    public bool Indeterminate => Status == GearLayoutStatus.Indeterminate;

    internal static GearLayoutResult NotRun(GearLayoutStatus status, string reason, EntityId player, bool dryRun) =>
        new(status, reason, player, 0, null, dryRun, false, null, 0, [], []);
}

/// <summary>The argument rules of a layout (kiln_items_layout.h): a bad argument throws, a state that differs is a result.</summary>
internal static class GearLayoutRules
{
    internal const int MaxSlots = 20, MaxEmpties = 32;

    /// <summary>Whether a layout may name <paramref name="slot"/>: every gear slot but the ranged weapon, arrow, spell, bait
    /// and backpack. The game selects a ranged weapon, an arrow, a spell or bait where it lies (its equip moves nothing into
    /// the slot), so a layout's moves do not apply to them; the backpack's contents move with it.</summary>
    internal static bool GearSlot(EquipmentSlot slot) => Enum.IsDefined(slot) &&
        slot is not (EquipmentSlot.RangedWeapon or EquipmentSlot.Arrow or EquipmentSlot.Spell or EquipmentSlot.FishingBait or EquipmentSlot.Backpack);

    /// <summary>Checks a layout and returns its wire form. Throws <see cref="ArgumentException"/> for a null layout or
    /// scope, a zero scope, no slot or more than 20, a null slot, a slot that is not a gear slot or is named twice, an item
    /// ref without a kiln.items stamp, a worn item without a return cell, an incoming item without a source cell, a cell on
    /// an empty side, two worn items with one return cell, an item that comes in twice or is both worn and incoming, more
    /// than 32 empty cells, an empty cell named twice or that is a source cell.</summary>
    internal static (LayoutNative.Slot[] Slots, ulong[] Empties) Check(GearLayout? layout, string param)
    {
        if (layout is null) throw new ArgumentNullException(param);
        EquipmentSetRules.CheckScope(layout.Scope, param);
        var slots = layout.Slots?.ToArray() ?? throw new ArgumentException("the layout has no slot list", param);
        var empties = layout.ExpectEmpty?.ToArray() ?? [];
        if ((slots.Length == 0 && layout.Ranged is null) || slots.Length > MaxSlots) throw new ArgumentException($"a layout names 1 to {MaxSlots} slots, not {slots.Length}", param);
        if (empties.Length > MaxEmpties) throw new ArgumentException($"a layout names at most {MaxEmpties} empty cells, not {empties.Length}", param);
        _ = CheckRanged(layout.Ranged, param);
        var wire = new LayoutNative.Slot[slots.Length];
        var seen = new HashSet<EquipmentSlot>();
        for (var i = 0; i < slots.Length; i++)
        {
            var s = slots[i] ?? throw new ArgumentException($"slot {i} is null", param);
            var what = $"slot {i} ({s.Slot})";
            if (!GearSlot(s.Slot))
                throw new ArgumentException($"{what}: not a gear slot a layout changes (the ranged weapon, arrow, spell and bait slots, whose items the game " +
                    "selects where they lie, and the backpack are not: use Items.Equip for them)", param);
            if (!seen.Add(s.Slot)) throw new ArgumentException($"{what}: the slot is named twice", param);
            ref var w = ref wire[i];
            w.Size = (uint)sizeof_slot;
            w.EquipmentSlot = Items.GameSlot(s.Slot);
            if (s.Worn.IsNone)
            {
                if (!s.ReturnTo.IsNone) throw new ArgumentException($"{what}: an empty slot has no return cell", param);
            }
            else
            {
                CheckRef(s.Worn, what, param);
                if (!Cell(s.ReturnTo)) throw new ArgumentException($"{what}: the worn item needs a return cell", param);
                w.WornKind = 1;
                w.WornEntity = s.Worn.Entity.Id.Value;
                w.WornItem = s.Worn.Item.Value;
                w.WornStamp = EquipmentSetRules.StampOf(s.Worn);
                w.ReturnCell = s.ReturnTo.Value;
            }
            if (s.Incoming.IsNone)
            {
                if (!s.Source.IsNone) throw new ArgumentException($"{what}: a clear has no source cell", param);
            }
            else
            {
                CheckRef(s.Incoming, what, param);
                if (!Cell(s.Source)) throw new ArgumentException($"{what}: the incoming item needs its source cell", param);
                w.IncomingKind = 1;
                w.IncomingEntity = s.Incoming.Entity.Id.Value;
                w.IncomingItem = s.Incoming.Item.Value;
                w.IncomingStamp = EquipmentSetRules.StampOf(s.Incoming);
                w.SourceCell = s.Source.Value;
            }
        }
        for (var i = 0; i < wire.Length; i++)
            for (var j = 0; j < wire.Length; j++)
            {
                if (j < i && wire[i].WornKind == 1 && wire[j].WornKind == 1 && wire[i].ReturnCell == wire[j].ReturnCell)
                    throw new ArgumentException($"slot {i} ({slots[i].Slot}): two worn items share a return cell", param);
                if (j < i && wire[i].IncomingKind == 1 && wire[j].IncomingKind == 1 && wire[i].IncomingEntity == wire[j].IncomingEntity)
                    throw new ArgumentException($"slot {i} ({slots[i].Slot}): item entity {wire[i].IncomingEntity} comes in twice", param);
                if (j < i && wire[i].IncomingKind == 1 && wire[j].IncomingKind == 1 && wire[i].SourceCell == wire[j].SourceCell)
                    throw new ArgumentException($"slot {i} ({slots[i].Slot}): two items come from one cell", param);
                if (wire[i].WornKind == 1 && wire[j].IncomingKind == 1 && wire[i].WornEntity == wire[j].IncomingEntity)
                    throw new ArgumentException($"slot {i} ({slots[i].Slot}): item entity {wire[i].WornEntity} is worn and comes in (a slot that keeps its item, "
                        + "or an item that moves between two worn slots, is left out of a layout)", param);
            }
        var cells = new ulong[empties.Length];
        for (var i = 0; i < empties.Length; i++)
        {
            if (!Cell(empties[i])) throw new ArgumentException($"empty cell {i} ({empties[i].Value:x}) is not a cell", param);
            if (Array.IndexOf(cells, empties[i].Value, 0, i) >= 0) throw new ArgumentException($"empty cell {i} ({empties[i]}) is named twice", param);
            if (wire.Any(w => w.IncomingKind == 1 && w.SourceCell == empties[i].Value))
                throw new ArgumentException($"empty cell {i} ({empties[i]}) is a source cell", param);
            cells[i] = empties[i].Value;
        }
        return (wire, cells);
    }

    internal static LayoutNative.Ranged CheckRanged(RangedLayout? r, string param)
    {
        if (r is null) return default;
        var wire = new LayoutNative.Ranged { Size = 72 };
        if (r.Selected.IsNone)
        {
            if (!r.SelectedCell.IsNone || !r.ReturnTo.IsNone) throw new ArgumentException("no selected item has no selected cell or return cell", param);
        }
        else
        {
            CheckRef(r.Selected, "selected ranged item", param);
            if (!Cell(r.SelectedCell)) throw new ArgumentException("the selected item needs its selected cell", param);
            if (!r.ReturnTo.IsNone && !Cell(r.ReturnTo)) throw new ArgumentException("the ranged return cell is not a cell", param);
            wire.ExpectEntity = r.Selected.Entity.Id.Value;
            wire.ExpectItem = r.Selected.Item.Value;
            wire.ExpectStamp = EquipmentSetRules.StampOf(r.Selected);
            wire.ExpectCell = r.SelectedCell.Value;
            wire.OldReturn = r.ReturnTo.Value;
        }
        if (r.Incoming.IsNone)
        {
            if (!r.Source.IsNone || !r.FinalCell.IsNone) throw new ArgumentException("a ranged clear has no incoming source or final cell", param);
        }
        else
        {
            CheckRef(r.Incoming, "incoming ranged item", param);
            if (!Cell(r.Source)) throw new ArgumentException("the incoming ranged item needs a source cell", param);
            if (!Cell(r.FinalCell)) throw new ArgumentException("the incoming ranged item needs a linked backpack final cell", param);
            wire.WantEntity = r.Incoming.Entity.Id.Value;
            wire.WantItem = r.Incoming.Item.Value;
            wire.WantStamp = EquipmentSetRules.StampOf(r.Incoming);
            wire.SourceCell = r.Source.Value;
            wire.FinalCell = r.FinalCell.Value;
        }
        return wire;
    }

    private static readonly int sizeof_slot = Unsafe.SizeOf<LayoutNative.Slot>();

    private static bool Cell(SlotId c) => !c.IsNone && (c.Value >> 40) == 0 && !c.Inventory.IsNone && c.Index <= 7;

    private static void CheckRef(ItemInstanceRef item, string what, string param)
    {
        if (item.Item.IsNone) throw new ArgumentException($"{what}: the item ref has no item type", param);
        if (!ItemRefs.Stampable(item.Entity.Id.Value))
            throw new ArgumentException($"{what}: {item.Entity.Id} is not an item entity id (kiln.items stamps 1024..2^31-1)", param);
        if (EquipmentSetRules.StampOf(item) == 0)
            throw new ArgumentException($"{what}: the item ref carries no kiln.items stamp (take it from Items.Read, Items.Equipped, a storage read or a capture)", param);
    }
}

/// <summary>kiln.items.layout v1's mirror (native/core/abi/services/kiln_items_layout.h).</summary>
internal static unsafe class LayoutNative
{
    public const string Service = "kiln.items.layout";
    public const uint Version = 1;
    public const uint RequestDryRun = 1, RequestRanged = 2, RequestV1Size = 112;
    public const int MaxCells = 64;

    /// <summary><c>KilnLayoutSlotV1</c>, 56 bytes.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Slot
    {
        public uint Size;
        public byte EquipmentSlot, WornKind, IncomingKind, Reserved;
        public uint WornEntity, WornItem;
        public ulong WornStamp, ReturnCell;
        public uint IncomingEntity, IncomingItem;
        public ulong IncomingStamp, SourceCell;
    }

    /// <summary><c>KilnLayoutRangedV1</c>, 72 bytes.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Ranged
    {
        public uint Size, Reserved, ExpectEntity, ExpectItem;
        public ulong ExpectStamp, ExpectCell;
        public uint WantEntity, WantItem;
        public ulong WantStamp, SourceCell, FinalCell, OldReturn;
    }

    /// <summary><c>KilnLayoutRequestV1</c>, 120 bytes; its original 112-byte prefix is unchanged.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Request
    {
        public uint Size, Player, Flags, SlotCount;
        public Slot* Slots;
        public ulong* EmptyCells;
        public uint EmptyCount, Reserved;
        public ulong OriginOwner, WorldEpoch;
        public fixed byte ProcessSession[16];
        public DecisionsNative.EntityKey Identity;
        public Ranged* Ranged;
    }

    /// <summary><c>KilnLayoutCellChangeV1</c>, 72 bytes.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct CellChange
    {
        public ulong Cell;
        public ItemsNative.SetSlotValue Before, After;
    }

    /// <summary><c>KilnLayoutResultV1</c>: a set's result, the cell count, the step count, 64 cell changes.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Result
    {
        public ItemsNative.SetResult Set;
        public uint CellCount, StepCount;
        public fixed byte Cells[MaxCells * 72];
    }

    /// <summary><c>KilnItemsLayoutApiV1</c>, 24 bytes.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Table
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<ItemsNative.SetStatus*, int> GetStatus;
        public delegate* unmanaged[Cdecl]<ulong, Request*, delegate* unmanaged[Cdecl]<Result*, void*, void>, void*, ulong*, int> Apply;
    }

    /// <summary>The dev.32.2 table extension; the original 24-byte table is still served by older runtimes.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct RangedTable
    {
        public Table Base;
        public uint RequestSize;
    }

    internal static bool SupportsRanged(Table* t) => t != null && t->Header.Size >= (uint)sizeof(RangedTable) &&
        ((RangedTable*)t)->RequestSize >= (uint)sizeof(Request);

    private static Table* _table;
    private static readonly object Lock = new();

    /// <summary>The table, or null when kiln-items.dll does not serve it (an older one, the test kit).</summary>
    public static Table* T
    {
        get
        {
            if (_table != null) return _table;
            lock (Lock)
            {
                if (_table != null) return _table;
                var t = Services.Get<Table>(Service, Version);
                return _table = t != null && t->Header.Size >= (uint)sizeof(Table) ? t : null;
            }
        }
    }
}

public static unsafe partial class Items
{
    /// <summary>
    /// The scope of <paramref name="player"/>'s session now (this process, this server world, this life of the player),
    /// for an <see cref="GearLayout"/> or an <see cref="EquipmentSet"/> built by hand. Null when the entity is not a
    /// player kiln.decisions can tell apart. Since 0.2.0-dev.32.1.
    /// </summary>
    /// <param name="player">The player character.</param>
    /// <exception cref="InvalidOperationException">Not on the tick thread, or inside the server world's step.</exception>
    /// <exception cref="KilnUnavailableException">The capability <c>items.equip_sets</c> is off.</exception>
    [ServerOnly]
    [TickThreadOnly]
    [RequiresCapability(Caps.EquipSets)]
    public static EquipmentSetScope? ScopeOf(EntityId player)
    {
        Services.RequireTickThread("Items.ScopeOf");
        if (player.IsNone) return null;
        RequireSets();
        var w = WindowNow("Items.ScopeOf");
        var rc = DecisionBroker.ResolveEntity(player, out var key, out _);
        if (rc == DecisionsNative.WrongThread) throw new InvalidOperationException("Items.ScopeOf: the server world is inside its step (call it in Pre or Post)");
        return rc == DecisionsNative.Ok ? new EquipmentSetScope(w.ProcessSession, w.WorldEpoch, key) : null;
    }

    /// <summary>
    /// Changes <paramref name="player"/>'s gear and the player's own backpack and storage cells to
    /// <paramref name="layout"/> in one inventory transaction, also with a full backpack: every slot's worn item goes to
    /// its return cell and its incoming item into the slot, the same item entities (gems, durability, level) moving, or
    /// nothing changes. Every expectation (what each slot holds, what each source cell holds, that each return and
    /// explicit empty cell is empty) is checked now and again inside the transaction's program; any difference is
    /// <see cref="GearLayoutStatus.Stale"/>. The transaction runs a step or two later in the server's equip program,
    /// FIFO with the player's equips and sets, after one <c>PlayerEquippingEvent</c> (<see cref="SetEquipmentChange"/>:
    /// what each slot gets) a handler can cancel. Slots the layout leaves out, and cells it does not name, stay as they are.
    /// </summary>
    /// <param name="player">The player character (the layout's own player).</param>
    /// <param name="layout">The layout.</param>
    /// <param name="options"><see cref="EquipOptions.DryRun"/>: run the transaction and roll it back.</param>
    /// <returns>Completes on the tick thread, once. Ok for Done, NoChange and Simulated; anything else changed nothing,
    /// except <see cref="GearLayoutStatus.Indeterminate"/>: the gear and the storages may differ from both the layout
    /// and the state before (read them back; sets, layouts and equips go off until the server restarts). A committed
    /// layout posts <see cref="EquipmentSetChangedEvent"/> with the slots it changed; an indeterminate one
    /// <see cref="EquipmentSetFaultedEvent"/>.</returns>
    /// <remarks>Saving: the worn gear is saved with the character, a storage's contents by Kiln.Saves paired with a witness
    /// of the character's inventory captured in the same save, so both halves of a layout are captured at the next save from
    /// the same state; after a rejoin <see cref="PlayerStorageStatus.Paired"/> says whether the storage copy matched the
    /// character (docs/kiln/services/items.md "Equipment layouts"). Layouts are for the current session: a layout of
    /// another session is <see cref="GearLayoutStatus.Stale"/>. Since 0.2.0-dev.32.2, <see cref="GearLayout.Ranged"/>
    /// adds staff/bow selection in the same transaction. It requires <c>items.equip_layouts.ranged</c>; an older native
    /// service or an off capability returns <see cref="GearLayoutStatus.Unsupported"/>, never a gear-only partial apply.</remarks>
    /// <exception cref="ArgumentException"><paramref name="player"/> is none or not the layout's player, unknown options, or
    /// the layout breaks its rules (<see cref="GearLayoutSlot"/>).</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread, inside the server world's step, or the calling
    /// mod is unloading.</exception>
    /// <exception cref="KilnUnavailableException">The capability <c>items.equip_layouts</c> is off.</exception>
    /// <example><code>
    /// var scope = Items.ScopeOf(player)!;
    /// var r = await Items.EquipLayout(player, new GearLayout(scope, [
    ///     GearLayoutSlot.Replace(EquipmentSlot.ArmourHead, helm, book.Slot(player, 0), crown, book.Slot(player, 0)),
    ///     GearLayoutSlot.Clear(EquipmentSlot.Shield, shield, book.Slot(player, 5)),
    /// ]));
    /// if (r.Indeterminate) Log.Warn("read the gear back before trying again");
    /// </code></example>
    [ServerOnly]
    [TickThreadOnly]
    [RequiresCapability(Caps.EquipLayouts)]
    public static Task<GearLayoutResult> EquipLayout(EntityId player, GearLayout layout, EquipOptions options = EquipOptions.None)
    {
        Services.RequireTickThread("Items.EquipLayout");
        if (player.IsNone) throw new ArgumentException("no player", nameof(player));
        var (wire, empties) = GearLayoutRules.Check(layout, nameof(layout));
        if (layout.Scope.Player.Entity != player.Value) throw new ArgumentException($"the layout is player {layout.Scope.Player.Entity}'s, not {player}'s", nameof(layout));
        CheckOptions(options);
        var dry = options.HasFlag(EquipOptions.DryRun);
        var ranged = GearLayoutRules.CheckRanged(layout.Ranged, nameof(layout));
        if (layout.Ranged != null && (!LayoutNative.SupportsRanged(LayoutNative.T) || !Can(Caps.EquipLayoutsRanged)))
            return Task.FromResult(GearLayoutResult.NotRun(GearLayoutStatus.Unsupported,
                "Unsupported: items.equip_layouts.ranged is off or the native service has no ranged request tail (update Kiln)", player, dry));
        var t = RequireLayouts();
        var w = WindowNow("Items.EquipLayout");
        var mod = ModContext.CurrentMod;
        if (mod is { Alive: false }) throw new InvalidOperationException("the mod is unloading");
        if (EquipmentSetRules.Stale(layout.Scope, w.ProcessSession, w.WorldEpoch, layout.Scope.Player) is { } stale)
            return Task.FromResult(GearLayoutResult.NotRun(GearLayoutStatus.Stale, "Stale: " + stale, player, dry));
        EnsureSetDecisions();
        var tcs = new TaskCompletionSource<GearLayoutResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        long key;
        lock (LayoutGate)
        {
            if (mod != null && !mod.TryWatchRetirement(LayoutsWatched, RetireLayouts)) throw new InvalidOperationException("the mod is unloading");
            key = ++_nextLayout;
            LayoutsInFlight[key] = new PendingLayout(tcs, mod, player, dry, w.Step, layout.Ranged?.FinalCell ?? default);
        }
        var req = new LayoutNative.Request
        {
            Size = layout.Ranged is null ? LayoutNative.RequestV1Size : (uint)sizeof(LayoutNative.Request),
            Player = player.Value,
            Flags = (dry ? LayoutNative.RequestDryRun : 0) | (layout.Ranged is null ? 0 : LayoutNative.RequestRanged),
            SlotCount = (uint)wire.Length,
            EmptyCount = (uint)empties.Length,
            OriginOwner = mod?.Owner ?? 0,
            WorldEpoch = layout.Scope.WorldEpoch,
            Identity = DecisionsNative.EntityKey.From(layout.Scope.Player),
        };
        layout.Scope.ProcessSession.TryWriteBytes(new Span<byte>(req.ProcessSession, 16));
        ulong ticket = 0;
        int rc;
        fixed (LayoutNative.Slot* s = wire)
        fixed (ulong* e = empties)
        {
            req.Ranged = layout.Ranged is null ? null : &ranged;
            req.Slots = s;
            req.EmptyCells = empties.Length > 0 ? e : null;
            rc = t->Apply(0, &req, &OnLayoutDone, (void*)key, &ticket);  // Kiln's own owner: the report survives the mod's unload
        }
        if (rc == ItemsNative.Ok)
        {
            lock (LayoutGate)
                if (LayoutsInFlight.TryGetValue(key, out var p)) p.Ticket = ticket;
            return tcs.Task;
        }
        lock (LayoutGate) LayoutsInFlight.Remove(key);
        return rc switch
        {
            ItemsNative.NotFound => Task.FromResult(GearLayoutResult.NotRun(GearLayoutStatus.Stale,
                "Stale: the layout is another session's (the player left or rejoined, another world or process), or no such player", player, dry)),
            ItemsNative.BufferTooSmall => Task.FromResult(GearLayoutResult.NotRun(GearLayoutStatus.Refused, "Refused: 256 sets and layouts are waiting: try again in a step", player, dry)),
            ItemsNative.WrongThread => throw new InvalidOperationException("Items.EquipLayout: the server world is inside its step (call it in Pre or Post)"),
            ItemsNative.InvalidArgument => throw new ArgumentException("Items.EquipLayout: kiln.items refused the layout's arguments", nameof(layout)),
            _ => throw new KilnUnavailableException(Caps.EquipLayouts, LayoutStatusOf(t)?.Detail is { Length: > 0 } d ? d : $"kiln.items refused the layout (error {rc})"),
        };
    }

    // ---- the bridge ----

    private sealed class PendingLayout(TaskCompletionSource<GearLayoutResult> tcs, ModContext? mod, EntityId player, bool dry, ulong step, SlotId rangedCell)
    {
        public readonly TaskCompletionSource<GearLayoutResult> Tcs = tcs;
        public readonly ModContext? Mod = mod;
        public readonly EntityId Player = player;
        public readonly bool DryRun = dry;
        public readonly ulong SubmittedStep = step;
        public double Waited;  // seconds of heartbeats since kiln.items took it
        public readonly SlotId RangedCell = rangedCell;
        public ulong Ticket;
        public bool Retired;
    }

    private static readonly object LayoutGate = new();
    private static readonly Dictionary<long, PendingLayout> LayoutsInFlight = new();
    private static readonly HashSet<ModContext> LayoutsWatched = new();
    private static long _nextLayout;

    // The mod unloads: its layouts that did not start end Dropped (the result is still reported); its tasks are left alone.
    private static void RetireLayouts(ModContext mod)
    {
        List<ulong> tickets = [];
        lock (LayoutGate)
        {
            LayoutsWatched.Remove(mod);
            foreach (var p in LayoutsInFlight.Values)
                if (p.Mod == mod)
                {
                    p.Retired = true;
                    if (p.Ticket != 0) tickets.Add(p.Ticket);
                }
        }
        var t = V6;
        if (t == null) return;
        foreach (var ticket in tickets) t->SetCancel(ticket);  // a layout is in the sets' queue: set_cancel ends it Dropped
    }

    internal static void CompleteLayout(long key, GearLayoutResult result)
    {
        PendingLayout? p;
        lock (LayoutGate) LayoutsInFlight.Remove(key, out p);
        if (result.Status is GearLayoutStatus.Indeterminate or GearLayoutStatus.Unavailable && NativeSetsBroken()) SetsFaulted(result.Reason);
        try
        {
            var tick = Game.IsTickThread;
            void Send(KilnEvent ev)
            {
                if (tick) Events.Post(ev);
                else Events.Enqueue(ev);
            }
            if (result.Slots.Count > 0 && Events.HasSubscribers<EquipmentSetChangedEvent>())
                Send(new EquipmentSetChangedEvent(result.Player, result.Ticket,
                    result.Status == GearLayoutStatus.Done ? EquipmentSetStatus.Done : EquipmentSetStatus.InvariantFailure, result.Slots));
            if (result.Indeterminate && Events.HasSubscribers<EquipmentSetFaultedEvent>())
                Send(new EquipmentSetFaultedEvent(new EquipmentSetResult(EquipmentSetStatus.InvariantFailure, result.Reason, result.Player, result.Ticket, result.Decision,
                    result.DryRun, result.Committed, true, result.FailedStep, result.GameError, result.Slots)));
        }
        catch (Exception e)
        {
            Backend.Current.Log(0, LogLevel.Error, $"kiln.items: posting an equipment layout's events failed: {e.Message}");
        }
        if (p is { Retired: false }) p.Tcs.TrySetResult(result);
    }

    /// <summary>The managed result of a native one (pure: the unit tests build native results by hand).</summary>
    internal static GearLayoutResult ToLayoutResult(in LayoutNative.Result n, SlotId rangedCell = default)
    {
        var set = ToSetResult(n.Set);
        var mayHaveMutated = (n.Set.Flags & ItemsNative.SetResultMayHaveMutated) != 0;
        var status = n.Set.Status switch
        {
            0 => GearLayoutStatus.Done,
            1 => GearLayoutStatus.NoChange,
            2 => GearLayoutStatus.Simulated,
            3 => GearLayoutStatus.Canceled,
            4 => GearLayoutStatus.Stale,
            5 => GearLayoutStatus.Refused,
            6 => GearLayoutStatus.CommitRolledBack,
            7 => GearLayoutStatus.Dropped,
            8 when mayHaveMutated => GearLayoutStatus.Indeterminate,
            9 or 8 => GearLayoutStatus.Unavailable,
            _ => GearLayoutStatus.Indeterminate,
        };
        string text;
        fixed (byte* r = n.Set.Reason) text = ItemsNative.Text(r, 256);
        string? reason = status switch
        {
            GearLayoutStatus.Done or GearLayoutStatus.NoChange or GearLayoutStatus.Simulated => null,
            GearLayoutStatus.Stale => text.Length > 0 ? $"Stale: {text}" : "Stale",
            GearLayoutStatus.Refused => LayoutReasonOf(n.Set.Refusal, text),
            _ => text.Length > 0 ? $"{status}: {text}" : status.ToString(),
        };
        var cells = new GearLayoutCellChange[Math.Min(n.CellCount, (uint)LayoutNative.MaxCells)];
        fixed (byte* c = n.Cells)
            for (var i = 0; i < cells.Length; i++)
            {
                var raw = ((LayoutNative.CellChange*)c)[i];
                cells[i] = new GearLayoutCellChange(new SlotId(raw.Cell), ValueOf(raw.Before), ValueOf(raw.After));
            }
        return new GearLayoutResult(status, reason, set.Player, set.Ticket, set.Decision, set.DryRun, set.Committed, set.FailedOperation, set.GameError,
            set.Changes, cells) { RangedCell = status is GearLayoutStatus.Done or GearLayoutStatus.Simulated ? rangedCell : default };
    }

    private static string LayoutReasonOf(uint refusal, string text) => refusal switch
    {
        15 => text.Length > 0 ? $"Filtered: {text}" : "Filtered",
        _ => ReasonOf(refusal, text),
    };

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void OnLayoutDone(LayoutNative.Result* r, void* user)
    {
        var outer = ModContext.CurrentMod;
        ModContext.CurrentMod = null;
        try
        {
            SlotId rangedCell;
            lock (LayoutGate) rangedCell = LayoutsInFlight.TryGetValue((long)user, out var pending) ? pending.RangedCell : default;
            CompleteLayout((long)user, ToLayoutResult(*r, rangedCell));
        }
        catch (Exception e)
        {
            try { Backend.Current.Log(0, LogLevel.Error, $"kiln.items: completing an equipment layout failed: {e}"); } catch { }
        }
        finally
        {
            ModContext.CurrentMod = outer;
        }
    }

    // Every 25 steps (the capability tick), with the seconds since the last one: a layout kiln.items never answered past
    // its own limit ends here, once.
    internal static void LayoutHeartbeat(double seconds)
    {
        List<(long Key, PendingLayout P)> lost = [];
        lock (LayoutGate)
            foreach (var (k, p) in LayoutsInFlight)
                if (p.Ticket != 0 && (p.Waited += seconds) > SetHeartbeatSeconds) lost.Add((k, p));
        if (lost.Count == 0) return;
        SetsFaulted($"kiln.items never reported {lost.Count} equipment layout(s) within {SetHeartbeatSeconds:0} s (the first asked at step {lost.Min(l => l.P.SubmittedStep)})");
        foreach (var (k, p) in lost)
            CompleteLayout(k, GearLayoutResult.NotRun(GearLayoutStatus.Dropped, $"Dropped: kiln.items never reported the layout within {SetHeartbeatSeconds:0} s",
                p.Player, p.DryRun) with { Ticket = p.Ticket });
    }

    // ---- the capability (items.equip_layouts: Kiln.Items' row, from kiln.items.layout's status) ----

    internal static (bool Available, string Detail)? LayoutStatusOf(LayoutNative.Table* t)
    {
        ItemsNative.SetStatus s = default;
        s.Size = (uint)sizeof(ItemsNative.SetStatus);
        if (t == null || t->GetStatus(&s) != ItemsNative.Ok) return null;
        return (s.Available != 0, ItemsNative.Text(s.Detail, 160));
    }

    /// <summary>The verdict of items.equip_layouts (pure): no table, off with kiln.items' reason, or on (it never says more
    /// than items.equip_sets, whose session it follows).</summary>
    internal static (CapabilityState, CapabilityReason, string) DecideEquipLayouts(bool table, bool available, string detail, Capability sets) =>
        !table ? (CapabilityState.Unavailable, CapabilityReason.ServiceOlder, "kiln.items has no equipment layouts (kiln.items.layout; update Kiln)")
        : sets.State == CapabilityState.Unavailable ? (CapabilityState.Unavailable, sets.Reason, $"needs {Caps.EquipSets}: {sets.ReasonText}")
        : !available ? (CapabilityState.Unavailable, CapabilityReason.SymbolMissing, detail.Length > 0 ? detail : "kiln.items turned equipment layouts off (see kiln.log)")
        : (CapabilityState.Available, CapabilityReason.None, "");

    private static (CapabilityState, CapabilityReason, string)? _layoutsRow, _rangedLayoutsRow;

    internal static void RefreshEquipLayouts()
    {
        var t = LayoutNative.T;
        var s = t == null ? null : LayoutStatusOf(t);
        var now = DecideEquipLayouts(t != null, s?.Available ?? false, s?.Detail ?? "", Capabilities.Get(Caps.EquipSets));
        if (now != _layoutsRow)
        {
            _layoutsRow = now;
            Capabilities.Report(Caps.EquipLayouts, now.Item1, now.Item2, now.Item3);
        }
        var ranged = LayoutNative.SupportsRanged(t) ? now : (CapabilityState.Unavailable, CapabilityReason.ServiceOlder,
            "the native layout table has no ranged request tail (update Kiln)");
        if (ranged != _rangedLayoutsRow)
        {
            _rangedLayoutsRow = ranged;
            Capabilities.Report(Caps.EquipLayoutsRanged, ranged.Item1, ranged.Item2, ranged.Item3);
        }
    }

    private static LayoutNative.Table* RequireLayouts()
    {
        var t = LayoutNative.T;
        if (t == null) throw new KilnUnavailableException(Caps.EquipLayouts, "kiln.items has no equipment layouts (kiln.items.layout; update Kiln)");
        if (!Can(Caps.EquipSets)) throw new KilnUnavailableException(Caps.EquipLayouts, $"needs {Caps.EquipSets}: {Capabilities.Get(Caps.EquipSets).ReasonText}");
        if (LayoutStatusOf(t) is { Available: false } s) throw new KilnUnavailableException(Caps.EquipLayouts, s.Detail);
        return t;
    }
}
