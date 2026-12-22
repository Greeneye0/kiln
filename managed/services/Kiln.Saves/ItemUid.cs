// SPDX-License-Identifier: MIT
// Kiln's item ids (kiln#247): the mod's face. The store is InstanceStore.Uid.cs; how an id finds its item again is
// InstanceData's (docs/kiln/modding/inventory.md "An item's own id", docs/kiln/services/saves.md "Kiln's item ids").
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Kiln;

/// <summary>Kiln's id of one particular item: a random 128-bit value (a version 4 <see cref="Guid"/>) Kiln draws on the
/// server the first time a mod asks for the item's id (<see cref="ItemInstanceDataExtensions.GetUid"/>), and keeps with the
/// item through moves, saves, restarts, rejoins and <c>kill -9</c>, by the same rules as <see cref="InstanceData"/>. Two
/// items never carry the same id. Key your own data by it (a <see cref="WorldData"/> dictionary: it is written as its text,
/// also as a dictionary key) and go back to the item with <see cref="InstanceData.FindUid"/>. Like
/// <see cref="ItemId"/>, it names an item rather than being one: the item's name is the item's
/// (<c>Items.Get(item.Item).DisplayName</c>). <c>default</c> is <see cref="None"/>. Since 0.2.0-dev.32.35.</summary>
/// <param name="Value">The id; <see cref="Guid.Empty"/> is <see cref="None"/>.</param>
[JsonConverter(typeof(ItemUidJsonConverter))]
public readonly record struct ItemUid(Guid Value)
{
    /// <summary>No id (the default value).</summary>
    public static ItemUid None => default;

    /// <summary>True for <see cref="None"/>.</summary>
    public bool IsNone => Value == Guid.Empty;

    /// <summary>The id as 36 characters (<c>"0f8fad5b-d9cb-469f-a165-70867728950e"</c>), <c>"none"</c> for <see cref="None"/>.</summary>
    public override string ToString() => IsNone ? "none" : Value.ToString("D");

    /// <summary>Reads <see cref="ToString"/> back: a GUID in any of the forms <see cref="Guid.TryParse(string?, out Guid)"/>
    /// reads (<see cref="None"/> for <c>"none"</c> or the empty GUID). False, and <see cref="None"/>, for anything else.</summary>
    /// <param name="text">The text.</param>
    /// <param name="uid">The id read.</param>
    public static bool TryParse([NotNullWhen(true)] string? text, out ItemUid uid)
    {
        uid = None;
        if (text is null) return false;
        if (string.Equals(text.Trim(), "none", StringComparison.OrdinalIgnoreCase)) return true;
        if (!Guid.TryParse(text, out var g)) return false;
        uid = new ItemUid(g);
        return true;
    }
}

/// <summary>An <see cref="ItemUid"/> in JSON: its text (a JSON string), also as a dictionary key.</summary>
internal sealed class ItemUidJsonConverter : JsonConverter<ItemUid>
{
    public override ItemUid Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.TokenType == JsonTokenType.String ? Parse(reader.GetString()) : throw new JsonException("an item id is a JSON string");

    public override void Write(Utf8JsonWriter writer, ItemUid value, JsonSerializerOptions options) => writer.WriteStringValue(value.Value.ToString("D"));

    public override ItemUid ReadAsPropertyName(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => Parse(reader.GetString());

    public override void WriteAsPropertyName(Utf8JsonWriter writer, ItemUid value, JsonSerializerOptions options) =>
        writer.WritePropertyName(value.Value.ToString("D"));

    private static ItemUid Parse(string? text) =>
        ItemUid.TryParse(text, out var uid) ? uid : throw new JsonException($"'{text}' is not an item id");
}

public static partial class InstanceData
{
    /// <summary>What the item id calls throw on a game client that runs no world of its own (a joined game, the menu).</summary>
    internal const string UidClientReason = "item ids are the server's: a game client in another's world has none " +
                                            "(the mod's server side can send it a value of its own keyed by the item, InstanceSync)";

    /// <summary>Tests: this process counts as a game client that runs no world of its own. Null: asked of
    /// <see cref="Mods.Side"/> and <see cref="Lifecycle.Phase"/>.</summary>
    internal static Func<bool>? JoinedClientOverride;

    private static bool JoinedClient => JoinedClientOverride?.Invoke() ?? (Mods.Side == ModSide.Client && Lifecycle.Phase == ServerPhase.Idle);

    /// <summary>The item that carries <paramref name="uid"/> now, in this session; null when no item does: its item was
    /// destroyed, waits for its holder or its player (<see cref="ItemUidParkedEvent"/>), was set aside
    /// (<see cref="ItemUidLostEvent"/>, <see cref="InstanceLossReason.Ambiguous"/>), was not matched yet after this load
    /// (<see cref="ItemUidRestoredEvent"/> says when it is), or the id was never Kiln's. A plain lookup: it never assigns,
    /// moves or reads the game. Since 0.2.0-dev.32.35.</summary>
    /// <param name="uid">The id.</param>
    /// <exception cref="ArgumentException"><paramref name="uid"/> is <see cref="ItemUid.None"/>.</exception>
    /// <exception cref="KilnUnavailableException"><c>saves.instance_data</c> is off, or a game client that runs no world of its
    /// own (item ids are the server's).</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    [ServerOnly]
    [TickThreadOnly]
    [RequiresCapability(InstanceStore.Capability)]
    public static ItemInstanceRef? FindUid(ItemUid uid)
    {
        var store = UseUids("InstanceData.FindUid");
        if (uid.IsNone) throw new ArgumentException("no item id (ItemUid.None)", nameof(uid));
        return store.FindUid(uid.Value);
    }

    /// <summary>The item ids that are on no item now: records that wait for their holder or their item
    /// (<see cref="ParkedState.Waiting"/>) and records set aside because it was not certain which item they belong to
    /// (<see cref="ParkedState.SetAside"/>), each with the reason, the way <see cref="Parked{T}"/> lists a key's values. A mod
    /// that keys its own data only by <see cref="ItemUid"/> declares no <see cref="InstanceKey{T}"/>, so <c>Parked</c> has
    /// nothing to list for it: this is its list, and <see cref="ClaimUid"/> and <see cref="DiscardUid"/> act on its entries.
    /// Every record that holds an id is listed, whichever other mods' values it holds too (those are not touched by the calls
    /// below). An id listed here is on no item (<see cref="FindUid"/> answers null for it), except after a damaged or edited
    /// save that gave one id two records: the copy set aside then is listed while the other item carries the id, and the
    /// id can be listed twice. A snapshot: claim it before the next tick or ask again. Since 0.2.0-dev.32.35.</summary>
    /// <exception cref="KilnUnavailableException"><c>saves.instance_data</c> is off, or a game client that runs no world of its
    /// own (item ids are the server's).</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    [ServerOnly]
    [TickThreadOnly]
    [RequiresCapability(InstanceStore.Capability)]
    public static IReadOnlyList<ParkedItemUid> ParkedUids()
    {
        var store = UseUids("InstanceData.ParkedUids");
        var list = new List<ParkedItemUid>();
        foreach (var (h, r, pending, id) in store.ParkedUidsOf())
        {
            if (h is not null && r is not null)
                list.Add(new ParkedItemUid(new ItemUid(id), h.Describe, h.Key.Kind == HolderKind.Player ? h.Key.Character : default, r.Slot, r.Fields.Item,
                    r.Aside ? ParkedState.SetAside : ParkedState.Waiting, r.Reason.Length > 0 ? r.Reason : "not matched yet", Math.Max(r.Missed, h.Missed))
                    { Entry = h, Record = r, RecordId = r.Id });
            else if (pending is not null)
                list.Add(new ParkedItemUid(new ItemUid(id), $"character {pending.Holder.Character}", pending.Holder.Character, pending.Place.FlatSlot, pending.Fields.Item,
                    ParkedState.Waiting, "gone from the player's inventory: destroyed, or the player is leaving (decided within a few seconds)", 0)
                    { RecordId = pending.RecordId });
        }
        return list;
    }

    /// <summary>Puts a parked item id (<see cref="ParkedUids"/>) on <paramref name="item"/>, as if its record had been matched
    /// to it: the item carries the id from now on, <see cref="FindUid"/> finds it there and the record no longer waits. The
    /// same rules as the admin's <c>/instances claim</c> of a record that holds only an id: the id moves only when the item has
    /// no id of its own, no other live item carries it, and no other record (or an item still being decided, a player
    /// leaving) waits with it for its own item; otherwise <see cref="ItemUidClaimResult.Ok"/> is false, nothing moves and the
    /// id stays parked. Meant for ids set aside because Kiln could not tell which of two identical items they belong to
    /// (<see cref="ParkedState.SetAside"/>); a waiting one can be claimed too. Other mods' values in the same record stay parked.
    /// Ids are shared by every mod that asks for them: a claim moves the id for all of them. Posts
    /// <see cref="ItemUidRestoredEvent"/> (<see cref="InstanceMatch.Claimed"/>). Like <see cref="Claim{T}"/>, it may be called
    /// from a handler of the store's own events: those are delivered when the matching or the save that raised them is finished,
    /// so a claim made from a handler of a save's event is in the next save, not in that one. Since 0.2.0-dev.32.35.</summary>
    /// <param name="parked">An entry of <see cref="ParkedUids"/>.</param>
    /// <param name="item">The item that is to carry the id.</param>
    /// <returns><see cref="ItemUidClaimResult.Ok"/> false, nothing moved, with the reason, when the item cannot take the id.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="parked"/> is null.</exception>
    /// <exception cref="ArgumentException">The record no longer holds the id (claimed, discarded, matched or dropped since
    /// <see cref="ParkedUids"/>), it is an item still being decided (a player leaving: no saved record yet), or the item is a
    /// none, stamp-less or stale ref.</exception>
    /// <exception cref="KilnUnavailableException"><c>saves.instance_data</c> is off, or a game client that runs no world of its
    /// own (item ids are the server's).</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    /// <remarks>A late call (code of the mod after it unloaded: its own thread, a timer, an await) moves nothing and throws
    /// nothing: <see cref="ItemUidClaimResult.Ok"/> false, the id stays parked. Code Kiln runs for the mod as it unloads gets
    /// the throws above, then moves nothing the same way (since 1.0).</remarks>
    [ServerOnly]
    [TickThreadOnly]
    [RequiresCapability(InstanceStore.Capability)]
    public static ItemUidClaimResult ClaimUid(ParkedItemUid parked, ItemInstanceRef item)
    {
        ArgumentNullException.ThrowIfNull(parked);
        // a late call (code of a mod that already unloaded: its thread, a timer, an await) moves nothing, before the tick
        // check: Ok false, the id stays parked. The retired instance's own call (Kiln running its code as it unloads) makes
        // 0.2.0-dev.33.23's checks (the tick, the capability, the record, the item), each throwing as there, then moves nothing, logged
        // once (R6, rule (b); the id stays parked for a later claim: nothing of the player's is lost)
        if (!ModContext.TryCallerOrRetired("InstanceData.ClaimUid", out var mod)) return LateClaim(parked, mod);
        var (store, h, r) = ResolveUid(parked, "InstanceData.ClaimUid");
        if (mod is { Alive: false }) store.CheckClaim(h, r, InstanceStore.UidOwner, item, null);  // the item's checks (a none, stale or stamp-less item)
        if (ModContext.LateCall("InstanceData.ClaimUid", mod)) return LateClaim(parked, mod);
        var result = store.ClaimRecord(h, r, InstanceStore.UidOwner, item, null, CallerName(mod));
        return new ItemUidClaimResult(parked.Uid, result.Item, result.RecordId, result.Ok, result.Reason);
    }

    private static ItemUidClaimResult LateClaim(ParkedItemUid parked, ModContext? gone) =>
        new(parked.Uid, ItemInstanceRef.None, parked.RecordId, false,
            $"{(gone is null ? "the mod" : $"mod '{gone.Info.Id}'")} has unloaded (a late call): nothing moved, the id stays parked");

    /// <summary>Drops a parked item id (<see cref="ParkedUids"/>) for good: it never goes on an item. Posts
    /// <see cref="ItemUidLostEvent"/> (<see cref="InstanceLossReason.Discarded"/>). Other mods' values in the same record stay
    /// parked. Ids are shared by every mod that asks for them: a discard drops the id for all of them. A damaged save's copy
    /// of an id that an item still carries, or another record still holds, goes without an event: the id is not lost. Since
    /// 0.2.0-dev.32.35.</summary>
    /// <param name="parked">An entry of <see cref="ParkedUids"/>.</param>
    /// <returns>False when the record no longer holds the id (claimed, discarded, matched or dropped since
    /// <see cref="ParkedUids"/>).</returns>
    /// <exception cref="ArgumentNullException"><paramref name="parked"/> is null.</exception>
    /// <exception cref="ArgumentException">An item still being decided (a player leaving): it is no saved record yet.</exception>
    /// <exception cref="KilnUnavailableException"><c>saves.instance_data</c> is off, or a game client that runs no world of its
    /// own (item ids are the server's).</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    /// <remarks>A late call (code of the mod after it unloaded: its own thread, a timer, an await) drops nothing and throws
    /// nothing: false, the id stays parked (since 1.0). Code Kiln runs for the mod as it unloads drops it, as before, until a
    /// reload of the mod runs.</remarks>
    [ServerOnly]
    [TickThreadOnly]
    [RequiresCapability(InstanceStore.Capability)]
    public static bool DiscardUid(ParkedItemUid parked)
    {
        ArgumentNullException.ThrowIfNull(parked);
        // a late call drops nothing, before the tick check: false. The retired instance's own call makes 33.23's checks and
        // then drops it, as there (what a mod drops in its clean-up stays dropped), unless a reload of it already runs
        if (!ModContext.TryCallerOrRetired("InstanceData.DiscardUid", out var mod)) return false;
        var store = UseUids("InstanceData.DiscardUid");
        if (parked.Record is null || parked.Entry is null)
            throw new ArgumentException("this item id is still being decided (its item was destroyed, or its player is leaving): it is no saved record yet", nameof(parked));
        if (!store.IsUidParked(parked.Entry, parked.Record, parked.Uid.Value)) return false;
        if (mod is { Alive: false } && !WorldStore.RetiredMayWrite("InstanceData.DiscardUid", mod)) return false;
        return store.DiscardRecord(parked.Entry, parked.Record, InstanceStore.UidOwner, CallerName(mod)).Count > 0;
    }

    // who claimed or discarded, for the store's log line (the caller as TryCallerOrRetired read it)
    private static string CallerName(ModContext? mod) => mod?.Info.Id ?? "a mod";

    private static (InstanceStore, HolderEntry, SavedRecord) ResolveUid(ParkedItemUid parked, string api)
    {
        var store = UseUids(api);
        if (parked.Record is null || parked.Entry is null)
            throw new ArgumentException("this item id is still being decided (its item was destroyed, or its player is leaving): it is no saved record yet", nameof(parked));
        if (!store.IsUidParked(parked.Entry, parked.Record, parked.Uid.Value))
            throw new ArgumentException($"record {parked.RecordId} no longer holds the item id {parked.Uid}: it was claimed, discarded, matched or dropped", nameof(parked));
        return (store, parked.Entry, parked.Record);
    }

    internal static InstanceStore UseUids(string api)
    {
        Services.RequireTickThread(api);
        if (JoinedClient) throw new KilnUnavailableException(Capability, UidClientReason);
        if (!SavesRuntime.Ensure()) throw new KilnUnavailableException(Capability, "kiln.saves is not loaded");
        var store = SavesRuntime.Store.Instances;
        store.RequireWorld();
        if (!SavesRuntime.WorldDataReady)
            throw new KilnUnavailableException(Capability, InstanceCapabilities.WaitingText);
        SavesRuntime.Store.EnsureOpen();
        InstanceCommand.Ensure();  // /instances lists, claims and discards the ids' records, also for a mod that declares no key
        return store;
    }
}

public static partial class ItemInstanceDataExtensions
{
    /// <summary>The item's own id (<see cref="ItemUid"/>), drawn by Kiln now when it has none: a random one, never another
    /// item's, never made from its slot or entity. From then on it stays with the item as an <see cref="InstanceData"/>
    /// value does (moves Kiln sees, saves, restarts, rejoins); the next save writes it with the world. Since
    /// 0.2.0-dev.32.35.</summary>
    /// <remarks>An item without an item entity of its own (a plain stack: wood, arrows) has no <see cref="ItemInstanceRef"/>
    /// (its slot's <c>Ref</c> is <see cref="ItemInstanceRef.None"/>), so it has no id. An item Kiln does not have under
    /// watch when it is crafted, copied or replaced (<c>Items.Replace</c>) is a new item: it has no id until asked, and then
    /// another one.</remarks>
    /// <exception cref="ArgumentException">A none ref (a plain stack, an empty slot), a stamp-less ref, or a stale one (the
    /// item is gone, or its entity id belongs to another item now).</exception>
    /// <exception cref="KilnUnavailableException"><c>saves.instance_data</c> is off, or a game client that runs no world of
    /// its own (item ids are the server's).</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    [ServerOnly]
    [TickThreadOnly]
    [RequiresCapability(InstanceStore.Capability)]
    public static ItemUid GetUid(this ItemInstanceRef item) =>
        new(InstanceData.UseUids("ItemInstanceRef.GetUid").UidOf(item, assign: true)!.Value);

    /// <summary>The item's own id when it has one; nothing is drawn. False when it has none (never asked for, or its record
    /// was set aside), and for a stale ref. Since 0.2.0-dev.32.35.</summary>
    /// <param name="item">The item.</param>
    /// <param name="uid">Its id; <see cref="ItemUid.None"/> when false.</param>
    /// <exception cref="ArgumentException">A none ref (a plain stack, an empty slot) or a stamp-less one.</exception>
    /// <exception cref="KilnUnavailableException"><c>saves.instance_data</c> is off, or a game client that runs no world of
    /// its own (item ids are the server's).</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    [ServerOnly]
    [TickThreadOnly]
    [RequiresCapability(InstanceStore.Capability)]
    public static bool TryGetUid(this ItemInstanceRef item, out ItemUid uid)
    {
        uid = ItemUid.None;
        if (InstanceData.UseUids("ItemInstanceRef.TryGetUid").UidOf(item, assign: false) is not { } id) return false;
        uid = new ItemUid(id);
        return true;
    }
}

/// <summary>An item id is on an item again: its record found its item after a load or a player's join
/// (<see cref="InstanceMatch.Exact"/>, <see cref="InstanceMatch.Moved"/>), or a claim or Build's undo put it on an item
/// (<see cref="InstanceMatch.Claimed"/>). Tick thread. Since 0.2.0-dev.32.35.</summary>
[ServerOnly]
public sealed class ItemUidRestoredEvent : KilnEvent
{
    internal ItemUidRestoredEvent(ItemUid uid, ItemInstanceRef item, InstanceMatch match, string detail)
    {
        Uid = uid;
        Item = item;
        Match = match;
        Detail = detail;
    }

    /// <summary>The id.</summary>
    public ItemUid Uid { get; }

    /// <summary>The item that carries it now.</summary>
    public ItemInstanceRef Item { get; }

    /// <summary>How its record found this item.</summary>
    public InstanceMatch Match { get; }

    /// <summary>Why this item, in words.</summary>
    public string Detail { get; }

    /// <summary>The event in one line, for a log: id, item and match.</summary>
    public override string ToString() => $"item id {Uid} on {Item} ({Match})";
}

/// <summary>An item id waits for its item, not on any item now: its holder was not found or left the game with it, its
/// player left with it, or no item of its holder fits its record. It comes back with <see cref="ItemUidRestoredEvent"/>.
/// Tick thread. Since 0.2.0-dev.32.35.</summary>
[ServerOnly]
public sealed class ItemUidParkedEvent : KilnEvent
{
    internal ItemUidParkedEvent(ItemUid uid, string holder, CharacterKey character, int flatSlot, ItemId item, InstanceParkReason reason, string detail)
    {
        Uid = uid;
        Holder = holder;
        Character = character;
        FlatSlot = flatSlot;
        Item = item;
        Reason = reason;
        Detail = detail;
    }

    /// <summary>The id.</summary>
    public ItemUid Uid { get; }

    /// <summary>The holder, in words (a template and position, or a character).</summary>
    public string Holder { get; }

    /// <summary>The character for a player's record; <see cref="CharacterKey.None"/> otherwise.</summary>
    public CharacterKey Character { get; }

    /// <summary>The flat slot it was saved at (link x 8 + index).</summary>
    public int FlatSlot { get; }

    /// <summary>The item type.</summary>
    public ItemId Item { get; }

    /// <summary>Why it waits.</summary>
    public InstanceParkReason Reason { get; }

    /// <summary>Why, in words.</summary>
    public string Detail { get; }

    /// <summary>The event in one line, for a log: id, item type, holder, slot and reason.</summary>
    public override string ToString() => $"item id {Uid} of {Item} waits in {Holder} slot {FlatSlot} ({Reason})";
}

/// <summary>An item id no longer goes with an item: the item was destroyed (<see cref="InstanceLossReason.Destroyed"/>),
/// its record could not wait for its item (<see cref="InstanceLossReason.Unmatched"/>), dropped over the cap
/// (<see cref="InstanceLossReason.Capped"/>) or by an admin or a mod (<see cref="InstanceLossReason.Discarded"/>:
/// <c>/instances discard</c>, <see cref="InstanceData.DiscardUid"/>): gone for good, never on another item. Or it was set
/// aside because it was not certain which item it belongs to (<see cref="InstanceLossReason.Ambiguous"/>): kept, never put on
/// an item by itself; a claim (<see cref="InstanceData.Claim{T}"/>, <see cref="InstanceData.ClaimUid"/>,
/// <c>/instances claim</c>) can put it back (<see cref="ItemUidRestoredEvent"/>, <see cref="InstanceMatch.Claimed"/>). Tick
/// thread. Since 0.2.0-dev.32.35.</summary>
[ServerOnly]
public sealed class ItemUidLostEvent : KilnEvent
{
    internal ItemUidLostEvent(ItemUid uid, ItemId item, ItemInstanceRef lastRef, InstanceLossReason reason, string detail)
    {
        Uid = uid;
        Item = item;
        LastRef = lastRef;
        Reason = reason;
        Detail = detail;
    }

    /// <summary>The id.</summary>
    public ItemUid Uid { get; }

    /// <summary>The item type.</summary>
    public ItemId Item { get; }

    /// <summary>The item as it was in this session (a destroyed item), <see cref="ItemInstanceRef.None"/> for a saved record.</summary>
    public ItemInstanceRef LastRef { get; }

    /// <summary>Why it no longer goes with an item.</summary>
    public InstanceLossReason Reason { get; }

    /// <summary>What happened, in words.</summary>
    public string Detail { get; }

    /// <summary>The event in one line, for a log: id, item type, reason and detail.</summary>
    public override string ToString() => $"item id {Uid} of {Item} lost ({Reason}): {Detail}";
}

/// <summary>An item id that is on no item now (<see cref="InstanceData.ParkedUids"/>): its record waits for its holder or its
/// item, or was set aside (after a damaged save, maybe a copy of an id another item carries). Like <see cref="ParkedInstance{T}"/> it names an item by its type (<see cref="Item"/>), not by a
/// name of its own: the item's name is the item's (<c>Items.Get(item.Item).DisplayName</c>). Since 0.2.0-dev.32.35.</summary>
[ServerOnly]
public sealed class ParkedItemUid
{
    // what ClaimUid and DiscardUid act on: the saved record and its holder (null for an item still being decided)
    internal HolderEntry? Entry;
    internal SavedRecord? Record;

    internal ParkedItemUid(ItemUid uid, string holder, CharacterKey character, int flatSlot, ItemId item, ParkedState state, string reason, int sessionsMissed)
    {
        Uid = uid;
        Holder = holder;
        Character = character;
        FlatSlot = flatSlot;
        Item = item;
        State = state;
        Reason = reason;
        SessionsMissed = sessionsMissed;
    }

    /// <summary>The id.</summary>
    public ItemUid Uid { get; }

    /// <summary>The holder it was saved in, in words (a template and position, or a character).</summary>
    public string Holder { get; }

    /// <summary>The character, for a record of a player's inventory; <see cref="CharacterKey.None"/> otherwise.</summary>
    public CharacterKey Character { get; }

    /// <summary>The flat slot it was saved at (link x 8 + index).</summary>
    public int FlatSlot { get; }

    /// <summary>The item type it was saved on.</summary>
    public ItemId Item { get; }

    /// <summary>Whether it waits for its item or was set aside (<see cref="ParkedState"/>).</summary>
    public ParkedState State { get; }

    /// <summary>Why it is not on an item, in words.</summary>
    public string Reason { get; }

    /// <summary>Sessions that left it waiting: its holder or its item was not found, or the holder's items could not be read.</summary>
    public int SessionsMissed { get; }

    /// <summary>The saved record's id (what <c>/instances</c> lists and <c>/instances claim</c> takes).</summary>
    public string RecordId { get; internal init; } = "";

    /// <summary>The id in one line, for a log: state, id, item type, holder, slot and reason.</summary>
    public override string ToString() => $"{State} item id {Uid} of {Item} in {Holder} slot {FlatSlot}: {Reason}";
}

/// <summary>The answer to <see cref="InstanceData.ClaimUid"/>: whether the item id is on the item now. Since
/// 0.2.0-dev.32.35.</summary>
[ServerOnly]
public sealed record ItemUidClaimResult : IKilnResult
{
    internal ItemUidClaimResult(ItemUid uid, ItemInstanceRef item, string record, bool ok, string? reason)
    {
        Uid = uid;
        Item = item;
        RecordId = record;
        Ok = ok;
        Reason = ok ? null : reason;
    }

    /// <summary>The id that was to go on the item.</summary>
    public ItemUid Uid { get; }

    /// <summary>The item the id was to go on.</summary>
    public ItemInstanceRef Item { get; }

    /// <summary>The record's id.</summary>
    public string RecordId { get; }

    /// <summary>True when the id is on the item and the record no longer holds it.</summary>
    public bool Ok { get; }

    /// <summary>Why not; null when <see cref="Ok"/>.</summary>
    public string? Reason { get; }

    /// <summary>The result in one line, for a log.</summary>
    public override string ToString() => Ok
        ? $"claimed item id {Uid} (record {RecordId}) onto {Item}"
        : $"item id {Uid} (record {RecordId}) not claimed onto {Item}: {Reason}";
}
