// SPDX-License-Identifier: MIT
using System.Text;

namespace Kiln;

public static unsafe partial class Items
{
    /// <summary>Declares a character-sheet slot owned by the calling mod. Its contents travel with the character like
    /// player storage and stay on death. The slot grants no automatic stats or perks. Register once in OnLoad.</summary>
    /// <param name="id">Stable local id using the same rules as a player storage name.</param>
    /// <param name="displayName">Name on the character sheet.</param>
    /// <param name="icon">Item whose icon marks the empty slot.</param>
    /// <param name="accepts">Accepted items. A predicate compiles once against the server's catalog.</param>
    /// <param name="group">Section of the character sheet.</param>
    /// <param name="order">Lower first within a group, then by full id.</param>
    [AnyThread, RequiresCapability(PlayerStorage.Capability)]
    public static ExtraEquipmentSlot RegisterEquipmentSlot(string id, string displayName, ItemId icon,
        StorageFilter accepts = default, string group = "Equipment", int order = 0)
    {
        EquipmentText.Validate(displayName, nameof(displayName));
        EquipmentText.Validate(group, nameof(group));
        if (icon.IsNone) throw new ArgumentException("Choose an item icon", nameof(icon));
        var storage = PlayerStorageRuntime.Register(id, 1, accepts, StorageDeath.Keep, equipment: true);
        return storage.Equipment = new ExtraEquipmentSlot(storage, id, displayName, icon, group, order);
    }
}

internal static class EquipmentText
{
    // Bound the encoded sheet even with two labels on every registered slot.
    internal const int MaxBytes = byte.MaxValue;
    internal static bool Valid(string s) => !string.IsNullOrWhiteSpace(s) && !s.Any(char.IsControl) &&
        Encoding.UTF8.GetByteCount(s) <= MaxBytes;

    internal static void Validate(string s, string param)
    {
        if (!Valid(s)) throw new ArgumentException("Expected a visible label of at most 255 UTF-8 bytes", param);
    }
}

/// <summary>Kiln's own extra equipment slot, for a glider that is only looked at (Kiln.Visuals' GliderSlots registers it). Its
/// name and section go to the players in English; each player's own game shows them in its language.</summary>
internal static class CosmeticGliderSlot
{
    internal const string Owner = "kiln";
    internal const string Id = "glider";
    internal const string FullId = Owner + ":" + Id;
    internal const string StorageKey = Owner + ":_e1." + Id;
    internal const string Name = "Cosmetic glider";
    internal const string Group = "Appearance";

    internal static string ShownName(string fullId, string sent) => fullId switch
    {
        FullId => KilnText.T("equipment_manager.cosmetic_glider"),
        CloakSlot.FullId => KilnText.T("equipment_manager.cloak"),
        _ => sent,
    };

    // Before publishing a fresh sheet, keep a shared section together in every language.
    // An unrelated mod's own "Appearance" section keeps its name when Kiln has no glider slot.
    internal static ExtraEquipmentSlotView[] GroupSlots(ExtraEquipmentSlotView[] slots)
    {
        if (Array.Exists(slots, static s => s.FullId == FullId && s.SentGroup == Group))
            foreach (var s in slots)
                if (s.SentGroup == Group) s.InGliderGroup = true;
        return slots;
    }
}

/// <summary>Kiln's own extra equipment slot for a cloak, one for all mods (Kiln.Visuals' CloakSlots registers it). Named like
/// the glider's: English on the wire, each player's own language on the sheet.</summary>
internal static class CloakSlot
{
    internal const string Owner = CosmeticGliderSlot.Owner;
    internal const string Id = "cloak";
    internal const string FullId = Owner + ":" + Id;
    internal const string StorageKey = Owner + ":_e1." + Id;
    internal const string Name = "Cloak";
    // the section every extra slot has that names none
    internal const string Group = "Equipment";
}

/// <summary>One mod-defined equipment slot. The server owns the actual items. Re-read after changes and joins.</summary>
public sealed class ExtraEquipmentSlot
{
    // A later request after the last mod's grace period reuses the handle mods hold.
    private volatile PlayerStorage _storage;
    // A retiring mod's queued requests may finish without resuming its tasks. Keep neither the mod nor a
    // reservation for the next connection in that case. One entry at most per player slot.
    private sealed record Pending(uint Handle, ulong Joined, WeakReference<ModContext>? Caller)
    {
        internal bool Current(Player p) => p.Handle == Handle && p.JoinedStep == Joined &&
            (Caller is null || Caller.TryGetTarget(out var mod) && mod.Alive);
    }
    private readonly Dictionary<EntityId, Pending> _takingOff = [];
    internal PlayerStorage Storage => _storage;
    internal void Renew(PlayerStorage storage) => _storage = storage;

    internal ExtraEquipmentSlot(PlayerStorage storage, string id, string displayName, ItemId icon, string group, int order)
    {
        _storage = storage;
        Id = id;
        FullId = storage.Mod!.Info.Id + ":" + id;
        DisplayName = displayName;
        Icon = icon;
        Group = group;
        Order = order;
    }

    /// <summary>The stable id within the declaring mod.</summary>
    public string Id { get; }
    /// <summary>The mod id and slot id separated by a colon.</summary>
    public string FullId { get; }
    /// <summary>The name on the character sheet, never null.</summary>
    public string DisplayName { get; }
    /// <summary>The item icon shown when empty.</summary>
    public ItemId Icon { get; }
    /// <summary>The section on the character sheet.</summary>
    public string Group { get; }
    /// <summary>Placement within the group, lower first.</summary>
    public int Order { get; }

    /// <summary>Whether this item fits, using the same compiled rules as the storage transaction.
    /// False while the catalog or registration is unavailable.</summary>
    [ServerOnly, TickThreadOnly]
    public bool Accepts(ItemId item)
    {
        Services.RequireTickThread("ExtraEquipmentSlot.Accepts");
        if (Storage.Mod is not { Alive: true } || Storage.CompiledItems is not { } ids ||
            item.IsNone || Items.Get(item) is not { } info) return false;
        var filter = Storage.Filter;
        return (ids.Length == 0 || Array.BinarySearch(ids, item.Value) >= 0) &&
            (filter.CategoryBits == 0 || ((int)info.Category < 32 && (filter.CategoryBits & (1u << (int)info.Category)) != 0)) &&
            (!filter.NoPide || !info.IsGear) &&
            (filter.Ammo == 0 || (filter.Ammo & PlayerStorageMirror.KindOf(item)) != 0);
    }

    /// <summary>Readiness, save pairing and preserved records for this character.</summary>
    [ServerOnly, AnyThread]
    public PlayerStorageStatus Status(EntityId player) => Storage.Status(player);

    internal InventorySlot? Cell(EntityId player)
    {
        if (Storage.Mod is not { Alive: true } || Storage.Read(player) is not { Initialized: true } bag ||
            bag.Inventories.Count == 0) return null;
        var cell = SlotId.Of(bag.Inventories[0].Inventory, 0);
        return bag.Slots.FirstOrDefault(s => s.Slot == cell);
    }

    /// <summary>The actual item in this character's slot, or null for empty or unavailable.</summary>
    [ServerOnly, TickThreadOnly]
    public InventorySlot? Equipped(EntityId player) => Cell(player) is { IsEmpty: false } s ? s : null;

    /// <summary>Moves one item from the character's backpack into this empty slot. Pass the snapshot from Items.Read.
    /// Held, equipped, changed or unsuitable items are refused. The game checks both cells in the transaction.</summary>
    [ServerOnly, TickThreadOnly, RequiresCapability(Items.Caps.Move)]
    public Task<MoveResult> Equip(EntityId player, InventorySlot from)
    {
        ArgumentNullException.ThrowIfNull(from);
        return Change(player, from, Cell(player));
    }

    /// <summary>Takes what the character wears in one of the game's own slots into this empty slot: for a mod whose piece used to
    /// go in another slot (a cloak that was a ring), so players need not move it themselves. The game's own unequip puts it in
    /// the backpack first, and from there it goes into this slot. When the second step is refused the piece stays in the
    /// backpack; without a free backpack slot nothing moves. Since 1.0.</summary>
    /// <param name="player">The player character.</param>
    /// <param name="worn">The game's slot it is in now, for example <see cref="EquipmentSlot.Ring0"/>.</param>
    /// <returns>The move into this slot. <see cref="ItemsStatus.SlotChanged"/> when nothing is worn there,
    /// <see cref="ItemsStatus.Filtered"/> when it does not fit here, <see cref="ItemsStatus.NoRoom"/> when this slot is taken or
    /// the backpack has no free slot.</returns>
    [ServerOnly, TickThreadOnly, RequiresCapability(Items.Caps.Equip), RequiresCapability(Items.Caps.Move)]
    public async Task<MoveResult> EquipWorn(EntityId player, EquipmentSlot worn)
    {
        if (!ModContext.TryCaller("ExtraEquipmentSlot.EquipWorn", out var caller))
            return MoveResult.Fail(ItemsStatus.Dropped, MoveKind.Stack, player, default, "The mod is unloading");
        Services.RequireTickThread("ExtraEquipmentSlot.EquipWorn");
        var storage = Storage;
        var holder = storage.EntityOf(player);
        MoveResult Fail(ItemsStatus status, string why) => MoveResult.Fail(status, MoveKind.Stack, player, holder, why);
        // everything that can be known before the piece comes off
        var cell = Cell(player);
        if (Blocked(player, cell) is { } blocked) return Fail(blocked.Status, blocked.Why);
        if ((EquipmentWatch.Worn ?? Worn)(player, worn) is not { IsEmpty: false } piece) return Fail(ItemsStatus.SlotChanged, "Nothing is worn there");
        if (!cell!.IsEmpty) return Fail(ItemsStatus.NoRoom, "Unequip the current item first");
        if (!Accepts(piece.Item)) return Fail(ItemsStatus.Filtered, "This item does not fit");
        if (Players.Find(player) is not { InGame: true, IsDead: false } session)
            return Fail(ItemsStatus.NoInventory, "The player is gone or dead");
        var taking = new Pending(session.Handle, session.JoinedStep, caller == null ? null : new(caller));
        lock (_takingOff)
        {
            if (_takingOff.TryGetValue(player, out var other) && other.Current(session))
                return Fail(ItemsStatus.NoRoom, "Another piece is on its way into this slot");
            _takingOff[player] = taking;
        }
        try
        {
            var off = await (EquipmentWatch.TakeOff?.Invoke(player, worn) ?? Items.UnequipWorn(player, worn, piece));
            if (!off.Ok) return Fail(off.Status, off.Reason!);
            if (!Game.IsTickThread || Players.Find(player) is not { InGame: true, IsDead: false } current ||
                !taking.Current(current) || Storage != storage || storage.EntityOf(player) != holder)
                return Fail(ItemsStatus.Dropped, "The player or equipment slot changed during unequip");
            // A selection in the backpack can be cleared in place. For a ring, require the actual landing cell.
            var at = off.To.IsNone && piece.Category == InventoryCategory.Generic ? piece.Slot : off.To;
            if (off.From != piece.Slot || off.Item != piece.Item || off.ItemEntity != piece.ItemEntity || off.Ref != piece.Ref ||
                Items.Read(player)?.Slots.FirstOrDefault(s => s.Slot == at) is not { } from ||
                from.Item != piece.Item || from.ItemEntity != piece.ItemEntity || from.Ref != piece.Ref)
                return Fail(ItemsStatus.SlotChanged, "The piece was taken off and has moved on since");
            return await Change(player, from, cell);
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or ArgumentException)
        {
            return Fail(ItemsStatus.Unavailable, e.Message);
        }
        finally
        {
            lock (_takingOff)
                if (ReferenceEquals(_takingOff.GetValueOrDefault(player), taking)) _takingOff.Remove(player);
        }

        static InventorySlot? Worn(EntityId player, EquipmentSlot slot) =>
            PlayerSlots.Selection(player) is { } sel && PlayerSlots.Equipment(sel, slot) is { IsNone: false } at
                ? Items.Read(player)?.Slots.FirstOrDefault(s => s.Slot == at) : null;
    }

    /// <summary>Returns the equipped item to the character's backpack. Without room it stays equipped.</summary>
    [ServerOnly, TickThreadOnly, RequiresCapability(Items.Caps.Move)]
    public Task<MoveResult> Unequip(EntityId player) => Change(player, null, Cell(player));

    // why nothing may move in or out of this character's slot now, or null
    private (ItemsStatus Status, string Why)? Blocked(EntityId player, InventorySlot? cell)
    {
        var status = Status(player);
        if (Storage.EntityOf(player).IsNone || !status.Restored || cell == null || Storage.Mod is not { Alive: true })
            return (ItemsStatus.NoInventory, "Equipment slot unavailable");
        if ((!status.Paired && status.Source != PlayerStorageSource.New) || status.Parked != 0 || status.Quarantined != 0)
            return (ItemsStatus.Refused, "Equipment storage is unpaired or has preserved records");
        if (!Capabilities.Is("saves.player_storage") || !Capabilities.Is("items.storage.persist"))
            return (ItemsStatus.Unavailable, "Character storage cannot be saved");
        return null;
    }

    internal Task<MoveResult> Change(EntityId player, InventorySlot? from, InventorySlot? expected)
    {
        Services.RequireTickThread("ExtraEquipmentSlot");
        var holder = Storage.EntityOf(player);
        Task<MoveResult> Fail(ItemsStatus status, string why) => Task.FromResult(MoveResult.Fail(status, MoveKind.Stack,
            from == null ? holder : player, from == null ? player : holder, why));
        if (Blocked(player, expected) is { } blocked) return Fail(blocked.Status, blocked.Why);
        if (Cell(player) != expected) return Fail(ItemsStatus.SlotChanged, "Equipment changed");
        if (from == null)
        {
            if (expected!.IsEmpty) return Fail(ItemsStatus.SlotChanged, "Nothing equipped");
        }
        else
        {
            if (!expected!.IsEmpty) return Fail(ItemsStatus.NoRoom, "Unequip the current item first");
            if (from.IsEmpty || from.Category != InventoryCategory.Generic || from.IsEquipped ||
                Items.Read(player) is not { IsPlayer: true, Initialized: true } bag || !bag.Slots.Contains(from))
                return Fail(ItemsStatus.SlotChanged, "Select an item in your backpack");
            if (!Accepts(from.Item)) return Fail(ItemsStatus.Filtered, "This item does not fit");
        }
        var move = EquipmentWatch.Move ?? Items.MoveChecked;
        return from == null ? move(holder, expected, player, expected.Count, null) : move(player, from, holder, 1, expected);
    }
}

/// <summary>A character's extra equipment changed on the server. Current is null after unequip and Previous is null
/// after equipping an empty slot, including when a saved item is first restored.</summary>
[ServerOnly]
public sealed class ExtraEquipmentChangedEvent : KilnEvent
{
    internal ExtraEquipmentChangedEvent(ExtraEquipmentSlot slot, EntityId player, InventorySlot? before, InventorySlot? after)
    {
        Slot = slot;
        Player = player;
        Previous = before;
        Current = after;
    }

    /// <summary>The slot's display name.</summary>
    public string DisplayName => Slot.DisplayName;
    /// <summary>The declaration that changed.</summary>
    public ExtraEquipmentSlot Slot { get; }
    /// <summary>The character's player entity in this session.</summary>
    public EntityId Player { get; }
    /// <summary>The old item, or null if empty.</summary>
    public InventorySlot? Previous { get; }
    /// <summary>The new item, or null if empty.</summary>
    public InventorySlot? Current { get; }
}

internal static class EquipmentWatch
{
    // Observe the committed holder, including restores and changes made by other inventory services.
    private static Dictionary<(string Key, uint Registration, EntityId Player, uint Handle, ulong Joined), InventorySlot> _seen = [];
    internal static Func<EntityId, InventorySlot, EntityId, int, InventorySlot?, Task<MoveResult>>? Move;
    // EquipWorn's two halves in the game: what is worn in a slot, and the game's unequip
    internal static Func<EntityId, EquipmentSlot, InventorySlot?>? Worn;
    internal static Func<EntityId, EquipmentSlot, Task<EquipResult>>? TakeOff;

    internal static void Tick()
    {
        if (!Game.IsTickThread || !Events.HasSubscribers<ExtraEquipmentChangedEvent>()) { _seen.Clear(); return; }
        var slots = PlayerStorageRuntime.EquipmentSlots();
        if (slots.Length == 0 || !Players.Available) { _seen.Clear(); return; }
        Dictionary<(string, uint, EntityId, uint, ulong), InventorySlot> next = [];
        foreach (var p in Players.All)
        {
            if (!p.InGame) continue;
            foreach (var slot in slots)
            {
                var key = (slot.FullId, slot.Storage.Handle, p.Entity, p.Handle, p.JoinedStep);
                var before = _seen.GetValueOrDefault(key);
                var after = slot.Equipped(p.Entity);
                if (after != null) next[key] = after;
                if (before?.Item != after?.Item || before?.Count != after?.Count || before?.Ref != after?.Ref ||
                    before?.ItemEntity != after?.ItemEntity)
                    Events.Post(new ExtraEquipmentChangedEvent(slot, p.Entity, before, after));
            }
        }
        _seen = next;
    }

    internal static void Clear()
    {
        _seen.Clear();
        Move = null;
        Worn = null;
        TakeOff = null;
    }
}

/// <summary>A read-only character-sheet slot from the server, on this player's game.</summary>
public sealed class ExtraEquipmentSlotView
{
    internal ExtraEquipmentSlotView(string fullId, string displayName, string group, ItemId icon, ItemId item, int count, int level)
    {
        FullId = fullId;
        SentName = displayName;
        SentGroup = group;
        InGliderGroup = fullId == CosmeticGliderSlot.FullId && group == CosmeticGliderSlot.Group;
        Icon = icon;
        Item = item;
        Count = count;
        Level = level;
    }

    /// <summary>Mod id and local id, matching ExtraEquipmentSlot.FullId.</summary>
    public string FullId { get; }
    // as the server sent them (EquipmentSheet writes these)
    internal string SentName { get; }
    internal string SentGroup { get; }
    internal bool InGliderGroup { get; set; }

    /// <summary>The name of the slot, never null. Kiln's own glider and cloak slots are named in this player's language.</summary>
    public string DisplayName => CosmeticGliderSlot.ShownName(FullId, SentName);
    /// <summary>The section where the slot appears.</summary>
    public string Group => InGliderGroup ? KilnText.T("equipment_manager.appearance") : SentGroup;
    /// <summary>The item icon shown when empty.</summary>
    public ItemId Icon { get; }
    /// <summary>The equipped item, or ItemId.None.</summary>
    public ItemId Item { get; }
    /// <summary>The equipped count, zero when empty.</summary>
    public int Count { get; }
    /// <summary>The equipped item's level, zero when unknown.</summary>
    public int Level { get; }
}

public static unsafe partial class Items
{
    /// <summary>This game's own extra equipment slots in sheet order, including empty ones. Empty before sync or after leaving.</summary>
    [ClientOnly, AnyThread]
    public static IReadOnlyList<ExtraEquipmentSlotView> LocalExtraEquipment => PlayerStorageMirror.LocalExtraEquipment;
}
