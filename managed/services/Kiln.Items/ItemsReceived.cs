// SPDX-License-Identifier: MIT
// Items received (0.2.0-dev.32.11): every item that enters a player's inventories, whoever put it there, with where it
// came from. kiln.items.received (native/core/abi/services/kiln_items_received.h) reads the game's inventory commit; this
// file is its managed face: ItemsReceivedEvent on Kiln's bus, posted while someone subscribes. 0.2.0-dev.32.11: the item a
// replacement (Items.Replace) took the place of, from the table's v2 rows. 0.2.0-dev.32.12: who made a World row's source
// (SourceOrigin, SourceMod), from the table's v3 rows. 1.0.0: the fresh reward an item is (RewardId, RewardSource), from the
// table's v5 rows.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>Where received items came from (<see cref="ItemsReceivedEvent.Kind"/>). Stable codes, only ever added to; a
/// code a mod does not know reads as <see cref="Unknown"/>.</summary>
public enum ReceivedKind
{
    /// <summary>They were moved in, but nothing in the transaction says from where.</summary>
    Unknown = 0,
    /// <summary>Taken out of another inventory: a chest, a corpse, a villager, another player, a player storage holder
    /// (<see cref="ItemsReceivedEvent.Source"/> is that holder). A player's own drag, the game's loot-all and move all, and
    /// <see cref="Items.Move"/>.</summary>
    Inventory = 1,
    /// <summary>Picked up or gathered: the game made the items and named the entity they came from, a loose item or a plant
    /// (<see cref="ItemsReceivedEvent.Source"/>; a picked-up item is usually gone by the time the event is posted).
    /// <see cref="ItemsReceivedEvent.Fresh"/> tells the two apart.</summary>
    World = 2,
    /// <summary>Made new with no source: crafting output, a reward, a refund, <see cref="Items.Give(EntityId, ItemId, int, Gear?, GiveOptions, SlotId?)"/>.</summary>
    Created = 3,
}

/// <summary>Who made the loose entity a <see cref="ReceivedKind.World"/> pickup came from
/// (<see cref="ItemsReceivedEvent.SourceOrigin"/>, since 0.2.0-dev.32.12). Stable codes, only ever added to; a code a mod does
/// not know reads as <see cref="Unknown"/>.</summary>
public enum SourceOrigin
{
    /// <summary>Not known: Kiln did not make it, or could not check that the entity was still the one it made. The game's own
    /// drops, another loader's mod's spawns, entities loaded from the save, and every event that is not
    /// <see cref="ReceivedKind.World"/>.</summary>
    Unknown = 0,
    /// <summary>Reserved: the game itself made it. Kiln does not report it yet (nothing proves it); an untagged entity is
    /// <see cref="Unknown"/>, never this.</summary>
    Game = 1,
    /// <summary>A Kiln spawn made it: Spawn.Item and the other Kiln.Spawn calls, a native mod's kiln.spawn, EMF's give_item
    /// and spawns, the Gate's spawn action (<see cref="ItemsReceivedEvent.SourceMod"/> names the mod).</summary>
    Mod = 2,
}

/// <summary>
/// Items entered a player's inventories: a pickup, a container take, crafting output, a trade or a reward, a mod's
/// <see cref="Items.Give(EntityId, ItemId, int, Gear?, GiveOptions, SlotId?)"/> or <see cref="Items.Move"/>, whatever put them there. One event per player and item for each
/// of the game's inventory transactions (one per piece of gear), posted on the tick thread in the Pre after the step the
/// transaction committed in, after the results of Kiln's own requests of that step. Not cancelable (it already happened).
/// </summary>
/// <remarks>
/// <para>What counts: per player and item, what arrived in that player's inventories (the worn backpack's included) minus
/// what left them in the same transaction; a piece of gear that arrives with its own item entity is an event whatever else
/// left (a swap of two swords with a chest). So a split, merge or sort inside one player's inventories, an equip or unequip,
/// and Kiln re-creating a piece of gear in place are no event. A chest, a villager, a tamed animal or a player storage
/// holder is no player. A character's inventory loaded when it joins is no event either (no transaction).</para>
/// <para>Where the server world runs: a dedicated server, or the game of the player who hosts (every player of its world).
/// A joined player's game posts none. Kiln reads the game's inventory commit only while someone subscribes (capability
/// <c>items.received</c>; <see cref="Items.ReceivedEventsAvailable"/>).</para>
/// <para>Kiln reads; nothing runs inside the game's transaction. A handler that gives or moves items queues them for the
/// next step, and their own event comes in the Pre after that.</para>
/// <para>An item a mod gave in place of another with <see cref="Items.Replace"/> names the item it replaced
/// (<see cref="Replaces"/>, since 0.2.0-dev.32.11): Kiln sets it only when that same transaction took exactly that item out
/// of the same player's inventories, so another mod can follow a looted piece to its levelled copy.</para>
/// <para>A pickup of a loose item a mod spawned says so (<see cref="SourceOrigin"/> and <see cref="SourceMod"/>, since
/// 0.2.0-dev.32.12): Kiln records the mod behind every Kiln spawn and checks, inside the pickup, that the entity picked up
/// is still the one it made. Anything else, the game's own drops included, is <see cref="Kiln.SourceOrigin.Unknown"/>.</para>
/// <para>A fresh reward from gathering says so (<see cref="Fresh"/>, <see cref="RewardId"/>, <see cref="RewardSource"/>, since
/// 1.0.0): a crop, a log out of a felled tree, dug earth, a catch. To change one, use <see cref="Gathering.OnReward"/>: here it
/// has happened already.</para>
/// </remarks>
/// <example><code>
/// Events.On&lt;ItemsReceivedEvent&gt;(e =>
/// {
///     if (e.Kind == ReceivedKind.Inventory &amp;&amp; !e.ItemEntity.IsNone)
///         Log.Info($"{e.Player} took {e.DisplayName} (level {e.Level}) from {e.Source}{(e.Mod is { } m ? $" through {m}" : "")}");
/// });
/// </code></example>
[ServerOnly]
public sealed class ItemsReceivedEvent : KilnEvent
{
    // Kiln runs this when a handler subscribes (Events.StartProducers): from then on a service tick registers or ends the
    // native listener as subscribers come and go.
    static ItemsReceivedEvent() => ItemsReceived.Start();

    internal ItemsReceivedEvent(EntityId player, ItemId item, int count, SlotId slot, EntityId itemEntity, ItemInstanceRef itemRef,
        int? level, ItemRarity? rarity, ReceivedKind kind, EntityId source, bool pickup, string? mod, ulong step,
        ItemInstanceRef replaces = default, SourceOrigin sourceOrigin = SourceOrigin.Unknown, string? sourceMod = null,
        ulong rewardId = 0, GatherSource rewardSource = GatherSource.None, bool rewardFromGround = false)
    {
        RewardId = rewardId;
        RewardSource = rewardSource;
        RewardFromGround = rewardFromGround;
        Replaces = replaces;
        SourceOrigin = sourceOrigin;
        SourceMod = sourceMod;
        Player = player;
        Item = item;
        Count = count;
        Slot = slot;
        ItemEntity = itemEntity;
        Ref = itemRef;
        Level = level;
        Rarity = rarity;
        Kind = kind;
        Source = source;
        Pickup = pickup;
        Mod = mod;
        Step = step;
    }

    /// <summary>The player who received the items.</summary>
    public EntityId Player { get; }

    /// <summary>The item.</summary>
    public ItemId Item { get; }

    /// <summary>The item's name for players, as <see cref="ItemInfo.DisplayName"/> gives it (the game's text, Kiln's shipped
    /// name, a mod's name, else one made from its debug name or id). Never null or empty.</summary>
    public string DisplayName => ItemNames.Of(Item).Name;

    /// <summary>Where <see cref="DisplayName"/> comes from.</summary>
    public DisplayNameSource DisplayNameSource => ItemNames.Of(Item).Source;

    /// <summary>How many arrived (for that player in that transaction; a piece of gear: 1).</summary>
    public int Count { get; }

    /// <summary>The slot they arrived in (for items spread over several slots, the first).</summary>
    public SlotId Slot { get; }

    /// <summary>The item entity of a piece of gear (the one the commit created, for new gear); none for a plain stack. Its id
    /// is reassigned when the save loads: keep <see cref="Ref"/>, not the id, across steps.</summary>
    public EntityId ItemEntity { get; }

    /// <summary>The piece of gear as one particular item (its entity and stamp); <see cref="ItemInstanceRef.None"/> for a
    /// plain stack or while <c>items.instances</c> is off.</summary>
    public ItemInstanceRef Ref { get; }

    /// <summary>The gear's level as Kiln read it when posting; null for a plain stack or when it could not be read
    /// (<c>items.gear.read</c> off).</summary>
    public int? Level { get; }

    /// <summary>The gear's rarity as Kiln read it when posting; null for a plain stack or when it could not be read.</summary>
    public ItemRarity? Rarity { get; }

    /// <summary>Where they came from.</summary>
    public ReceivedKind Kind { get; }

    /// <summary>The holder they were taken from (<see cref="ReceivedKind.Inventory"/>), the entity the game named
    /// (<see cref="ReceivedKind.World"/>, sometimes <see cref="ReceivedKind.Unknown"/>); none otherwise.</summary>
    public EntityId Source { get; }

    /// <summary>True when the game sent its own pickup notice for them, as for any pickup: its PickupEvent (Kiln.Gameplay's
    /// <c>ItemPickupEvent</c>), the "+N" popup on the player's game, item-obtained knowledge. The game's pickups and
    /// loot-all, crafting output, <see cref="GiveOptions.Notify"/>, and <see cref="MoveOptions.AsPickup"/>.</summary>
    public bool Pickup { get; }

    /// <summary>The id of the mod whose Kiln call put them there (<see cref="Items.Give(EntityId, ItemId, int, Gear?, GiveOptions, SlotId?)"/>, <see cref="Items.Move"/>, ...),
    /// "kiln" for Kiln's own work; null when the game did it (a player, a villager, a station).</summary>
    public string? Mod { get; }

    /// <summary>The sim step the transaction committed in.</summary>
    public ulong Step { get; }

    /// <summary>The item from the catalog (null when unknown).</summary>
    public ItemInfo? Info => Items.Get(Item);

    /// <summary>The one particular item these took the place of (its entity, stamp and item), when a mod gave them with
    /// <see cref="Items.Replace"/>; <see cref="ItemInstanceRef.None"/> otherwise. Since 0.2.0-dev.32.11. Kiln sets it only
    /// from what the transaction itself did: it took exactly that item (not moved it: removed it) out of the slot the mod
    /// named in this same player's inventories, after checking the mod's ref against the item there and its stamp. Never a
    /// ref a mod made up, an item of another player, or an earlier take: a <c>Take</c> then a <c>Give</c> in two calls, Kiln's
    /// own re-creation of gear (gem sockets) and <see cref="Items.GiveEquip"/>'s taken piece name nothing. The old item is
    /// gone by now (<see cref="ItemInstanceRef.IsAlive"/> false); keep the ref to match it against refs you kept, e.g. the
    /// items your mod saw looted. <see cref="Kind"/> is <see cref="ReceivedKind.Created"/> and <see cref="Mod"/> the mod
    /// that replaced it.</summary>
    public ItemInstanceRef Replaces { get; }

    /// <summary>Who made the loose entity the items were picked up from (<see cref="ReceivedKind.World"/>): <see cref="Kiln.SourceOrigin.Mod"/>
    /// when a Kiln spawn made it and, at the pickup, the entity was still the one it made (its recorded generation and
    /// SpawnTime checked; an unmarked NoTrack spawn requires a generation captured at creation); <see cref="Kiln.SourceOrigin.Unknown"/> otherwise: the game's own drops, another loader's mod's
    /// spawns, entities loaded from the save, and every event that is not World. Never a guess: Kiln does not report
    /// <see cref="Kiln.SourceOrigin.Game"/> yet. Since 0.2.0-dev.32.12 (an older kiln-items.dll: always Unknown;
    /// <see cref="Items.SourceOriginsAvailable"/>).</summary>
    public SourceOrigin SourceOrigin { get; }

    /// <summary>The mod whose spawn made the source when <see cref="SourceOrigin"/> is <see cref="Kiln.SourceOrigin.Mod"/>: the
    /// id the spawn named (a managed mod's id for Spawn.Item and the other Kiln.Spawn calls, "emf:&lt;package&gt;" for EMF,
    /// "kiln.survivors" for Kiln's survivors), else its owner's mod, else "kiln"; null otherwise. Since 0.2.0-dev.32.12.</summary>
    public string? SourceMod { get; }

    /// <summary>True when these items are a fresh reward (<see cref="RewardId"/> is not 0): somebody gathered them, and this is
    /// the first time they are in a bag. Each item is fresh once: one that a player dropped, took out of a chest or got from
    /// another player never is. False can also mean that Kiln does not know: an item that lay on the ground before the first
    /// handler for this event was there, or from before the server last started (<see cref="Items.FreshRewardsAvailable"/> says
    /// whether Kiln can tell here at all). Since 1.0.0.</summary>
    public bool Fresh => RewardId != 0;

    /// <summary>The number of the fresh reward they came from, the one <see cref="GatherReward.Id"/> had; 0 when there is none.
    /// A tree's reward often comes in several pieces and events: they all carry its number. Since 1.0.0.</summary>
    public ulong RewardId { get; }

    /// <summary>What gave the fresh reward; <see cref="GatherSource.None"/> when there is none. Since 1.0.0.</summary>
    public GatherSource RewardSource { get; }

    /// <summary>True when the reward lay on the ground first and was picked up (a tree's logs, a broken barrel's things):
    /// <see cref="Player"/> is who picked it up, not always who felled the tree. Since 1.0.0.</summary>
    public bool RewardFromGround { get; }

    /// <summary>The name of the item <see cref="Replaces"/> names, as <see cref="ItemInfo.DisplayName"/> gives it; "Nothing"
    /// when it names none. Never null or empty. Since 0.2.0-dev.32.11.</summary>
    public string ReplacesDisplayName => Replaces.IsNone ? DisplayNames.NoItem : ItemNames.Of(Replaces.Item).Name;

    /// <summary>The player, the count, the item and where from, for logs.</summary>
    public override string ToString() =>
        $"{Player} received {Count} x {DisplayName} ({Item}){(ItemEntity.IsNone ? "" : $" item entity {ItemEntity}")} " +
        $"{Kind}{(Source.IsNone ? "" : $" from {Source}")}{(Pickup ? ", pickup" : "")}{(Mod is { } m ? $", by {m}" : "")}" +
        (Replaces.IsNone ? "" : $", replacing {ReplacesDisplayName} ({Replaces})") +
        (SourceOrigin == SourceOrigin.Mod ? $", source spawned by {SourceMod}" : SourceOrigin == SourceOrigin.Game ? ", source made by the game" : "") +
        (Fresh ? $", fresh from {RewardSource} (reward {RewardId}{(RewardFromGround ? ", off the ground" : "")})" : "");
}

public static partial class Items
{
    /// <summary>True when <see cref="ItemsReceivedEvent"/> can be posted here: kiln.items reads the game's inventory commit on
    /// this build (capability <c>items.received</c>, the sigdb feature of the same name; since 0.2.0-dev.32.11, an older
    /// Kiln answers false) and has not turned it off. Read live.</summary>
    public static bool ReceivedEventsAvailable => Can(Caps.Received) && ReceivedNative.StatusOf() is { Available: true };

    /// <summary>True when <see cref="ItemsReceivedEvent.SourceOrigin"/> can say <see cref="SourceOrigin.Mod"/> here: received
    /// events are available, kiln-items.dll serves the v3 rows and says kiln.spawn can check the entities it made (an older
    /// one, or kiln.world's entity reads off on this build: false, and every SourceOrigin is Unknown). Since 0.2.0-dev.32.12.
    /// Read live.</summary>
    public static bool SourceOriginsAvailable => ReceivedEventsAvailable && SourceOriginsReported();

    /// <summary>True when <see cref="ItemsReceivedEvent.RewardId"/> can name a fresh reward here: received events are available
    /// and kiln-items.dll found the game's reward places on this build (capability <c>items.gathering</c>). Since 1.0.0. Read
    /// live.</summary>
    public static bool FreshRewardsAvailable => ReceivedEventsAvailable && ReceivedNative.StatusOf() is { Rewards: true };

    // the v3 table, and its status's KILN_RECEIVED_HAS_SOURCE_ORIGIN bit (kiln.spawn's origin can check entities)
    private static bool SourceOriginsReported() => ReceivedNative.HasV3 && ReceivedNative.StatusOf() is { SourceOrigins: true };
}

/// <summary>The producer of <see cref="ItemsReceivedEvent"/>: a native listener exists exactly while someone subscribes.</summary>
internal static unsafe class ItemsReceived
{
    private static ulong _listener;
    private static IDisposable? _watch;
    private static bool _failed;

    internal static void Start()
    {
        _watch ??= ServiceTickAccess.Add("kiln.items received", Sync);
    }

    private static void Sync(ulong step)
    {
        var want = Events.HasSubscribers<ItemsReceivedEvent>();
        if (want == (_listener != 0) || (want && _failed)) return;
        var t = ReceivedNative.T;
        if (t == null) return;
        if (want)
        {
            ulong handle = 0;
            // v5 (1.0.0): rows with the fresh reward; v3 (0.2.0-dev.32.12): rows with who made a World row's source; v2 (0.2.0-dev.32.11): with the item a replacement
            // took the place of; v1 on an older kiln-items.dll
            var v5 = ReceivedNative.V5;
            var v3 = ReceivedNative.V3;
            var v2 = ReceivedNative.V2;
            var rc = v5 != null
                ? v5->ListenV5(0UL, (uint)sizeof(ReceivedNative.RowV5), &OnRowsV5, null, &handle)
                : v3 != null
                ? v3->ListenV3(0UL, (uint)sizeof(ReceivedNative.RowV3), &OnRowsV3, null, &handle)
                : v2 != null
                    ? v2->ListenV2(0UL, (uint)sizeof(ReceivedNative.RowV2), &OnRowsV2, null, &handle)
                    : t->Listen(0UL, &OnRows, null, &handle);
            if (rc == ItemsNative.Ok) _listener = handle;
            else
            {
                _failed = true;  // not retried until a restart: the build has no hook, or it was turned off
                Backend.Current.Log(0, LogLevel.Warn, $"kiln.items: ItemsReceivedEvent is off: {ReceivedNative.StatusOf()?.Detail}");
            }
        }
        else
        {
            t->End(_listener);
            _listener = 0;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnRows(ReceivedNative.Row* rows, uint count, void* user)
    {
        try
        {
            if (!Events.HasSubscribers<ItemsReceivedEvent>()) return;
            var mods = new ModNames();
            for (var i = 0u; i < count; i++) Events.Post(Of(rows[i], mods));
        }
        catch
        {
            // never let an exception cross into native code
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnRowsV2(ReceivedNative.RowV2* rows, uint count, void* user)
    {
        try
        {
            if (!Events.HasSubscribers<ItemsReceivedEvent>()) return;
            var mods = new ModNames();
            for (var i = 0u; i < count; i++) Events.Post(Of(rows[i], mods));
        }
        catch
        {
            // never let an exception cross into native code
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnRowsV3(ReceivedNative.RowV3* rows, uint count, void* user)
    {
        try
        {
            if (!Events.HasSubscribers<ItemsReceivedEvent>()) return;
            var mods = new ModNames();
            for (var i = 0u; i < count; i++) Events.Post(Of(rows[i], mods));
        }
        catch
        {
            // never let an exception cross into native code
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnRowsV5(ReceivedNative.RowV5* rows, uint count, void* user)
    {
        try
        {
            if (!Events.HasSubscribers<ItemsReceivedEvent>()) return;
            var mods = new ModNames();
            for (var i = 0u; i < count; i++) Events.Post(Of(rows[i], mods));
        }
        catch
        {
            // never let an exception cross into native code
        }
    }

    /// <summary>The event for one v5 row: the v3 row's event, with the fresh reward (an unknown source reads None; the number
    /// stands).</summary>
    internal static ItemsReceivedEvent Of(in ReceivedNative.RowV5 r, ModNames mods) => Of(r.V3, mods, r.Reward,
        r.Reward != 0 && r.RewardSource <= (uint)GatherSource.Fishing ? (GatherSource)r.RewardSource : GatherSource.None,
        r.Reward != 0 && (r.RewardFlags & ReceivedNative.RewardGround) != 0);

    /// <summary>The event for one v3 row: the v2 row's event, with who made a World row's source (only a World row carries
    /// one; an unknown code reads Unknown). SourceMod: the mod id the spawn named, else its owner's mod, else "kiln".</summary>
    internal static ItemsReceivedEvent Of(in ReceivedNative.RowV3 r, ModNames mods, ulong reward = 0,
        GatherSource rewardSource = GatherSource.None, bool rewardFromGround = false)
    {
        var origin = r.V2.Row.Kind != ReceivedNative.KindWorld ? SourceOrigin.Unknown
            : r.SourceOrigin == ReceivedNative.OriginMod ? SourceOrigin.Mod
            : r.SourceOrigin == ReceivedNative.OriginGame ? SourceOrigin.Game
            : SourceOrigin.Unknown;
        string? sourceMod = null;
        if (origin == SourceOrigin.Mod)
        {
            var row = r;  // a local: its fixed buffer is fixed already
            sourceMod = ItemsNative.Text(row.SourceMod, 64);
            if (sourceMod.Length == 0) sourceMod = mods.Of(r.SourceOwner);
        }
        return Of(r.V2.Row, mods, ReplacesOf(r.V2), origin, sourceMod, reward, rewardSource, rewardFromGround);
    }

    /// <summary>The event for one v2 row: the v1 row's event, with the item it replaced when the row says so (the REPLACES
    /// flag and an item entity with a stamp; anything less names none).</summary>
    internal static ItemsReceivedEvent Of(in ReceivedNative.RowV2 r, ModNames mods) => Of(r.Row, mods, ReplacesOf(r), SourceOrigin.Unknown, null);

    private static ItemInstanceRef ReplacesOf(in ReceivedNative.RowV2 r) =>
        (r.Row.Flags & ReceivedNative.FlagReplaces) != 0 && r.Replaces != 0
            ? ItemRefs.Of(r.Replaces, r.ReplacesItem, r.ReplacesStamp)
            : ItemInstanceRef.None;

    /// <summary>The event for one native row; <paramref name="mods"/> names the owners of Kiln's requests.</summary>
    internal static ItemsReceivedEvent Of(in ReceivedNative.Row r, ModNames mods) => Of(r, mods, ItemInstanceRef.None, SourceOrigin.Unknown, null);

    private static ItemsReceivedEvent Of(in ReceivedNative.Row r, ModNames mods, ItemInstanceRef replaces, SourceOrigin origin, string? sourceMod,
        ulong reward = 0, GatherSource rewardSource = GatherSource.None, bool rewardFromGround = false)
    {
        var gear = (r.Flags & ReceivedNative.FlagGear) != 0 && r.Pide != 0;
        var level = gear && (r.Flags & ReceivedNative.FlagLevel) != 0;
        var kind = r.Kind <= ReceivedNative.KindCreated ? (ReceivedKind)r.Kind : ReceivedKind.Unknown;
        var mod = (r.Flags & ReceivedNative.FlagByKiln) != 0 ? mods.Of(r.Owner) : null;
        return new ItemsReceivedEvent(new EntityId(r.Player), new ItemId(r.Item), (int)r.Count, new SlotId(r.Slot),
            gear ? new EntityId(r.Pide) : default, gear ? ItemRefs.Of(r.Pide, r.Item, r.Stamp) : ItemInstanceRef.None,
            level ? r.Level : null, level && r.Rarity <= (byte)ItemRarity.Legendary ? (ItemRarity)r.Rarity : null, kind,
            new EntityId(r.Source), (r.Flags & ReceivedNative.FlagPickup) != 0, mod, r.Step, replaces, origin, sourceMod,
            reward, rewardSource, rewardFromGround);
    }

    /// <summary>A mod's id by its native owner, looked up once per batch: the loaded mods whose live context has that owner;
    /// "kiln" for owner 0 and for an owner no loaded mod has (Kiln's own services, a native plugin).</summary>
    internal sealed class ModNames
    {
        private Dictionary<ulong, string>? _byOwner;

        internal string Of(ulong owner)
        {
            if (owner == 0) return "kiln";
            _byOwner ??= Build();
            return _byOwner.TryGetValue(owner, out var id) ? id : "kiln";
        }

        private static Dictionary<ulong, string> Build()
        {
            var map = new Dictionary<ulong, string>();
            foreach (var m in Mods.All)
                if (m.Info is { } info && ModContext.FindLive(info) is { Owner: not 0 } live)
                    map.TryAdd(live.Owner, info.Id);
            return map;
        }
    }
}
