// SPDX-License-Identifier: MIT
// PlayerSelectingAmmoEvent (since 0.2.0-dev.33.23, mod API 0.2.71): a player's game chose ammunition, the server's half of
// GameInputPlayer.SelectAmmo and of the player's own keys, spell wheel and HUD list. A game sends its choice as the client
// action inventoryStockCycleAction (keen::ecs::InventoryStockCycleAction: versionData, selectedItemId); the server's
// consumer (docs/re/game-input.md "The server's side of a choice") finds the item, maps its equipment slot type to the stock
// list and equips it into that SlotSelection.equipment slot. Kiln.Players holds that one action while a handler listens (a
// named filter, ClientActionFilters, as StationGuard does for the station buttons) and this posts it in the next Pre, before
// the game runs it, so a handler can cancel it (Kiln.Players marks its version consumed and the game skips it). Where
// Kiln.Players cannot hold one action alone, the generic PlayerClientActionEvent is followed instead (CanCancel says
// which). The server never sees the client's list, so the event carries the item, never a place in a list. The game's
// client sends building materials in another action (buildingStockCycleAction, four materials at once), not covered here.
// The item is the client's: Kiln posts it as the game's client sent it, and the game's consumer checks it afterwards (it
// equips only a stack of that item the player carries, docs/re/game-input.md). Carried is the server's own count of it
// (Items.Read of the player, the inventories the consumer searches), so a handler never has to trust the client's item.
using System.Buffers.Binary;

namespace Kiln;

/// <summary>A player's game chose ammunition: an arrow, a spell or fishing bait for the item in hand (the player's keys,
/// the spell wheel, the HUD list, or a mod's <c>GameInputPlayer.SelectAmmo</c> on that game). Posted on the server in Pre,
/// before the game equips it, while <see cref="CanCancel"/>. Server only. Since 0.2.0-dev.33.23 (mod API 0.2.71).</summary>
/// <remarks>
/// <para>A handler can <see cref="CancelableEvent.Cancel"/> it: the game skips the choice (Kiln marks its input consumed, as
/// for every held client action) and the slot keeps <see cref="Previous"/>. The player's game is not told; its HUD shows
/// the pick until the game builds the list again from the equipped item. Mechanism, not policy: Kiln itself refuses
/// nothing here.</para>
/// <para><b>The item is the client's.</b> <see cref="Item"/> is what the player's game sent, as it sent it: Kiln does not
/// check that the player has it. The game checks it after the handlers: it equips only a stack of <see cref="Item"/> that
/// the player carries (in the player's own inventories, a count above 0), and with none it equips nothing (its code clears
/// that kind's slot instead). <see cref="Carried"/> is the server's own count of the item: read it before you give, take
/// or decide anything on the strength of a choice.</para>
/// <para>The server does not know the client's list or its order: read the place on the client (<c>GameInput.Ammo</c>).
/// What a player has equipped afterwards: <c>PlayerStates.EquipmentOf(player)</c> and
/// <c>PlayerEquipmentChangedEvent</c> (<see cref="PlayerEquipSlot.Arrow"/>, <see cref="PlayerEquipSlot.Spell"/>,
/// <see cref="PlayerEquipSlot.FishingBait"/>), or <see cref="Items.SelectedCell"/>.</para>
/// <para>While a handler listens, Kiln holds this one action of every player for one step, right before the game's
/// programs (about 17 ms later with a client joined). Where it cannot hold one action alone (an older kiln-players), the
/// event follows the generic <see cref="PlayerClientActionEvent"/>, after the game ran the choice:
/// <see cref="CanCancel"/> is false, a cancel does nothing and <see cref="Previous"/> is null.</para>
/// <para>Not a building tool's materials: the game's client sends those in another action
/// (<c>buildingStockCycleAction</c>), which this event does not follow. The client's read covers them
/// (<c>GameInput.Ammo</c>).</para>
/// <para>Capability row <c>players.reflection</c>; subscribing throws <see cref="KilnUnavailableException"/> when it is off
/// or the game's type reflection does not name the action's item field on this build.</para>
/// </remarks>
/// <example><code>
/// Events.On&lt;PlayerSelectingAmmoEvent&gt;(e =&gt;
/// {
///     if (e.Kind == AmmoKinds.Spell &amp;&amp; e.Item == ForbiddenSpell) e.Cancel();
///     else if (e.Carried &gt; 0) Log.Info($"{e.Player} chose {e.ItemName} instead of {e.Previous}");
/// });
/// </code></example>
[ServerOnly]
public sealed class PlayerSelectingAmmoEvent : CancelableEvent, IEntityEvent
{
    static PlayerSelectingAmmoEvent() => AmmoSelectGuard.Start();

    internal PlayerSelectingAmmoEvent(EntityId player, AmmoKinds kind, ItemId item, ItemId? previous, bool canCancel,
        int? carried)
    {
        Player = player;
        Kind = kind;
        Item = item;
        Previous = previous;
        CanCancel = canCancel;
        Carried = carried;
    }

    /// <summary>The player whose game chose.</summary>
    public EntityId Player { get; }

    /// <summary>Which list: from the item's equipment slot type (one of <see cref="AmmoKinds"/>, as the game's consumer
    /// maps it). <see cref="AmmoKinds.Arrow"/>, <see cref="AmmoKinds.Spell"/> or <see cref="AmmoKinds.FishingBait"/> from
    /// the game's client; a material kind only from a client that sends one in this action (the game equips it too);
    /// <see cref="AmmoKinds.None"/> when the item takes none (the game ignores the choice then) or the server's item reads
    /// cannot tell.</summary>
    public AmmoKinds Kind { get; }

    /// <summary>The item chosen, as the player's game sent it: not checked against what the player has (read
    /// <see cref="Carried"/>).</summary>
    public ItemId Item { get; }

    /// <summary>How many of <see cref="Item"/> the player carries, by the server's own read of the player's inventories
    /// (<see cref="Items.Read(EntityId)"/>, the inventories the game searches) when the event was posted. 0: the player has
    /// none, and the game will not equip it (a stale choice, or a game that sent an item its player does not have). Null:
    /// not known (row <c>kiln.items</c> off, or the read failed). Since 0.2.0-dev.33.23 (mod API 0.2.71).</summary>
    public int? Carried { get; }

    /// <summary>The item's name for players (<see cref="Items.DisplayName(ItemId)"/>'s chain; never null or empty).</summary>
    public string ItemName => ItemNames.Of(Item).Name;

    /// <summary>What the player's slot of that kind holds before the choice (<see cref="ItemId"/> 0: empty). Null when not
    /// known: <see cref="CanCancel"/> is false (it ran already), the kind is a building material (the player's state
    /// reads name no such slot), or the player's equipment cannot be read.</summary>
    public ItemId? Previous { get; }

    /// <summary>True: the game has not run it and a cancel stops it.</summary>
    public bool CanCancel { get; }

    /// <summary>True when <paramref name="entity"/> is the player.</summary>
    public bool Involves(EntityId entity) => entity == Player;

    /// <summary>The event in one line, for a log.</summary>
    public override string ToString() =>
        $"player {Player} chooses {Kind} {ItemName} (0x{Item.Value:x8}), carries {(Carried is { } n ? n.ToString() : "?")}";
}

/// <summary>Kiln.Players' named filter of <c>inventoryStockCycleAction</c> and the event's producer (started by the
/// event's static constructor, the first time a mod names it).</summary>
internal static class AmmoSelectGuard
{
    internal const string ActionName = "inventoryStockCycleAction";
    internal const string Row = "players.reflection";
    internal const string ActionType = "keen::ecs::InventoryStockCycleAction", ItemField = "selectedItemId";

    private static readonly object Gate = new();
    private static int _started;
    private static IDisposable? _tick;
    private static EventSubscription? _generic;
    private static volatile bool _on;
    private static int _itemOffset = -2;  // -2 not read yet, -1 not named on this build

    /// <summary>The filter Kiln.Players asks for each held <c>inventoryStockCycleAction</c>.</summary>
    internal static readonly Filter Instance = new();

    internal sealed class Filter : ClientActionFilters.IFilter
    {
        public string Action => ActionName;

        public bool On
        {
            get
            {
                // The intake's pump may come before this guard's service tick: the very first listened step must hold.
                Update(Events.HasSubscribers<PlayerSelectingAmmoEvent>(), Selective());
                return _on;
            }
        }

        public bool Decide(uint entity, uint version, byte[] payload, bool canceled) =>
            AmmoSelectGuard.Decide(new EntityId(entity), payload, canceled);
    }

    /// <summary>True while the named filter wants the action held (tests, status).</summary>
    internal static bool On => _on;

    /// <summary>True while the generic event is followed instead (Kiln.Players cannot hold the action alone here).</summary>
    internal static bool FollowsGeneric => _generic is not null;

    public static void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0) return;
        EventProducers.Register(typeof(PlayerSelectingAmmoEvent), Row, WhyOff);
        lock (Gate)
        {
            ClientActionFilters.Add(Instance);
            _tick ??= ServiceTick.Add("kiln.items.ammo_select", static (in TickInfo _) =>
                Update(Events.HasSubscribers<PlayerSelectingAmmoEvent>(), Selective()));
        }
    }

    /// <summary>Why the event cannot be produced although its row reads on; null: it can.</summary>
    internal static string? WhyOff() => ItemOffset() < 0
        ? $"the game's type reflection (kiln.types) does not name {ActionType}.{ItemField} on this build" : null;

    /// <summary>One Pre's choice: hold the action alone (the filter), follow the generic event, or nothing.</summary>
    internal static void Update(bool listened, bool selective)
    {
        _on = listened && selective;
        lock (Gate)
        {
            var want = listened && !selective;
            if (want && _generic is null)
            {
                try { _generic = Events.On<PlayerClientActionEvent>(OnClientAction); }
                catch (KilnUnavailableException) { }  // no client actions here: nothing to follow
            }
            else if (!want && _generic is not null)
            {
                _generic.Dispose();
                _generic = null;
            }
        }
    }

    // Kiln.Players is up and can hold one client action alone on this build (client_action_interest).
    private static bool Selective() => ClientActionDecisions.Intake is { } intake && intake.WhyNotHeld(ActionName) is null;

    /// <summary>A held <c>inventoryStockCycleAction</c>, in Pre: returns the verdict, true for cancel.</summary>
    internal static bool Decide(EntityId player, ReadOnlySpan<byte> payload, bool canceled)
    {
        if (canceled) return true;  // the generic event canceled it: the game never runs it, nothing to ask
        var ev = Decode(player, payload, true);
        if (ev is null) return false;
        Events.Post(ev);
        return ev.Canceled;
    }

    // Where Kiln.Players cannot hold this action alone: from the generic event.
    internal static void OnClientAction(PlayerClientActionEvent e)
    {
        if (!string.Equals(e.Name, ActionName, StringComparison.Ordinal)) return;
        var ev = Decode(e.Player.Entity, e.Payload, e.CanCancel);
        if (ev is null) return;
        Events.Post(ev);
        if (ev.Canceled && e.CanCancel) e.Cancel();
    }

    /// <summary>The event of one action's bytes; null when the bytes do not hold an item (or the field is not named).</summary>
    internal static PlayerSelectingAmmoEvent? Decode(EntityId player, ReadOnlySpan<byte> payload, bool canCancel)
    {
        var at = ItemOffset();
        if (at < 0 || payload.Length < at + sizeof(uint)) return null;
        var item = new ItemId(BinaryPrimitives.ReadUInt32LittleEndian(payload[at..]));
        if (item.IsNone) return null;  // the game finds no item 0 and ignores it
        var kind = KindOfItem(item);
        return new PlayerSelectingAmmoEvent(player, kind, item, canCancel ? PreviousOf(player, kind) : null, canCancel,
            CarriedOf(player, item));
    }

    /// <summary>How many of <paramref name="item"/> the player carries (the server's read of every inventory the player's
    /// InventorySetup links, as the game's consumer searches them); null when not known. Tick thread (Pre); never throws.</summary>
    internal static int? CarriedOf(EntityId player, ItemId item)
    {
        if (CarriedOverride is { } f) return f(player, item);
        try
        {
            if (!Items.Available || Items.Read(player) is not { } bag) return null;
            long n = 0;
            foreach (var s in bag.Slots)
                if (s.Item == item && s.Count > 0) n += s.Count;
            return (int)Math.Min(n, int.MaxValue);
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>The item field's offset in the action (kiln.types), read once; -1 when not named.</summary>
    internal static int ItemOffset()
    {
        if (ItemOffsetOverride is { } o) return o;
        var at = Volatile.Read(ref _itemOffset);
        if (at != -2) return at;
        try
        {
            if (!GameTypes.Available) return -1;  // not kept: the reflection may come up later
            at = GameTypes.Find(ActionType)?.Field(ItemField) is { } f && f.Type.Size == sizeof(uint) ? f.Offset : -1;
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException)
        {
            return -1;
        }
        Volatile.Write(ref _itemOffset, at);
        return at;
    }

    /// <summary>The list an item goes in, by its equipment slot type's name (the game's EquipmentSlotType).</summary>
    internal static AmmoKinds KindOfItem(ItemId item)
    {
        if (KindOverride is { } f) return f(item);
        try
        {
            return KindOfSlotType(new PlayerItem(item.Value).SlotType);
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException)
        {
            return AmmoKinds.None;
        }
    }

    /// <summary>keen::EquipmentSlotType's names of the stock lists (the server's consumer maps the same slots).</summary>
    internal static AmmoKinds KindOfSlotType(string slotType) => slotType switch
    {
        "Arrow" => AmmoKinds.Arrow,
        "Spell" => AmmoKinds.Spell,
        "FishingBait" => AmmoKinds.FishingBait,
        "TerrainMaterial" => AmmoKinds.TerrainMaterial,
        "BlueprintMaterial_Default" => AmmoKinds.BuildingMaterial,
        "BlueprintMaterial_Roof" => AmmoKinds.RoofMaterial,
        "OvergrowthMaterial" => AmmoKinds.OvergrowthMaterial,
        _ => AmmoKinds.None,
    };

    /// <summary>What the player's slot of <paramref name="kind"/> holds now; null when not known.</summary>
    internal static ItemId? PreviousOf(EntityId player, AmmoKinds kind)
    {
        if (PreviousOverride is { } f) return f(player, kind);
        PlayerEquipSlot? slot = kind switch
        {
            AmmoKinds.Arrow => PlayerEquipSlot.Arrow,
            AmmoKinds.Spell => PlayerEquipSlot.Spell,
            AmmoKinds.FishingBait => PlayerEquipSlot.FishingBait,
            _ => null,
        };
        if (slot is not { } s) return null;
        try
        {
            return PlayerStates.EquipmentOf(player) is { } equipment ? new ItemId(equipment[s].Id) : null;
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>Test seams: the item field's offset, an item's kind, a player's slot, how many the player carries.</summary>
    internal static int? ItemOffsetOverride;
    internal static Func<ItemId, AmmoKinds>? KindOverride;
    internal static Func<EntityId, AmmoKinds, ItemId?>? PreviousOverride;
    internal static Func<EntityId, ItemId, int?>? CarriedOverride;

    /// <summary>Test hook.</summary>
    internal static void ResetForTests()
    {
        _on = false;
        lock (Gate)
        {
            _generic?.Dispose();
            _generic = null;
            _tick?.Dispose();
            _tick = null;
        }
        Volatile.Write(ref _started, 0);
        Volatile.Write(ref _itemOffset, -2);
        ItemOffsetOverride = null;
        KindOverride = null;
        PreviousOverride = null;
        CarriedOverride = null;
    }
}
