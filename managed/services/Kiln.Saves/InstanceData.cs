// SPDX-License-Identifier: MIT
// The mod's face of instance data (PLAN D4, Kiln.Saves part). The store is InstanceStore.cs, the matching InstanceMatcher.cs.
using System.Diagnostics.CodeAnalysis;

namespace Kiln;

/// <summary>Where the values of an <see cref="InstanceKey{T}"/> are kept.</summary>
public enum Persist
{
    /// <summary>With this world: an item in a chest, a tombstone, a station or an NPC in the world's save generation; an
    /// item in a player's inventory in this world's record of the character.</summary>
    World = 0,

    /// <summary>With the character, to other worlds, on the item it was set on (since 1.0.0). A mod made for an earlier mod API
    /// (0.x, or one whose manifest says nothing) still gets <see cref="KilnUnavailableException"/> when it declares such a key
    /// (<c>saves.instance_data.carried</c>), as before, and keeps using <see cref="World"/>. Using a key needs the capability
    /// <c>saves.instance_data.carried</c> (kiln.items' carried pairs of the game's character captures);
    /// <see cref="InstanceData.CarriedStatus"/> tells, per player, whether the values can travel now. A value travels with
    /// the world's confirmed save of the character, to the player's own Kiln, and comes back with the character to a world
    /// that takes it; a player without Kiln, a world that refuses imports or a conflict keeps it where it is.
    /// Privacy: a carried value has to leave the server. It goes to the carrier's own machine, readable and editable there,
    /// whatever <see cref="InstanceKeyOptions.Sync"/> says (Sync only decides who sees the live value during a visit), and a
    /// world that takes it back takes it from that machine. Never use it for secrets, or for values a player must not
    /// change (ownership, currency, anti-cheat): those stay <see cref="World"/>.</summary>
    Carried = 1,

    /// <summary>For this server session only: never written.</summary>
    Session = 2,
}

/// <summary>Which players get the values of an <see cref="InstanceKey{T}"/> on their own game, where a mod's client side
/// reads them (<see cref="InstanceData.Synced()"/>). Kiln sends them over a channel of its own (<c>kiln:instance</c>) to
/// players who run Kiln with a mod that reads synced values; a player without Kiln, or with an older Kiln, gets nothing
/// and notices nothing. Since 0.2.0-dev.27. It is about the live view only: a <see cref="Persist.Carried"/> value is
/// stored on the carrier's machine whatever this says.</summary>
public enum InstanceSync
{
    /// <summary>Nobody: the values stay on the server (the default).</summary>
    None = 0,

    /// <summary>The player whose inventory holds the item (backpack, action bar, worn). An item in a chest is nobody's.</summary>
    Holder = 1,

    /// <summary>The holder, and every player within <see cref="InstanceKeyOptions.NearbyRadius"/> of the item's holder
    /// (another player, a chest, a station, an NPC).</summary>
    Nearby = 2,
}

/// <summary>Options of an <see cref="InstanceKey{T}"/>.</summary>
public sealed record InstanceKeyOptions
{
    internal const double DefaultNearbyRadius = 32, MinNearbyRadius = 1, MaxNearbyRadius = 256;

    /// <summary>Where the values are kept (default <see cref="Kiln.Persist.World"/>).</summary>
    public Persist Persist { get; init; } = Persist.World;

    /// <summary>The item types that may carry this key; null: any item with an item entity (gear, tools, cans). An item
    /// of another type throws <see cref="ArgumentException"/>.</summary>
    public IReadOnlyList<ItemId>? Items { get; init; }

    /// <summary>Which players get the values on their own game (default <see cref="InstanceSync.None"/>: nobody). A value
    /// is never sent to a player this does not name. Since 0.2.0-dev.27. A <see cref="Kiln.Persist.Carried"/> value is the
    /// exception by its nature: it is stored on the carrier's machine even with <see cref="InstanceSync.None"/>.</summary>
    public InstanceSync Sync { get; init; } = InstanceSync.None;

    /// <summary>For <see cref="InstanceSync.Nearby"/>: how far from the item's holder a player still gets the values, in
    /// metres (1 to 256, default 32). Since 0.2.0-dev.27.</summary>
    public double NearbyRadius { get; init; } = DefaultNearbyRadius;
}

/// <summary>A typed key of instance data: one kind of value a mod keeps on single items (this sword's kill count, this
/// ring's rolled bonus). Declared once with <see cref="InstanceData.Key{T}"/>; it belongs to the mod that declared it.</summary>
/// <typeparam name="T">The value: a class with a parameterless constructor, stored as JSON (System.Text.Json, public
/// properties and fields) like <see cref="WorldData"/>'s.</typeparam>
public sealed class InstanceKey<T> where T : class, new()
{
    internal InstanceKey(InstanceKeyInfo info) => Info = info;

    internal readonly InstanceKeyInfo Info;

    /// <summary>The key's name, unique within its mod.</summary>
    public string Name => Info.Name;

    /// <summary>The id of the mod that declared it (its <c>kiln.mod.json</c> id).</summary>
    public string Mod => Info.ModId;

    /// <summary>Where its values are kept.</summary>
    public Persist Persist => Info.Persist;

    /// <summary>Which players get its values on their own game. Since 0.2.0-dev.27.</summary>
    public InstanceSync Sync => Info.Sync;

    /// <summary><c>"mod:name"</c>.</summary>
    public override string ToString() => $"{Mod}:{Name}";
}

/// <summary>
/// Values that stay with one item: <c>sword.Get(Kills).Count++</c>, and the count follows that sword through moves
/// between chests and players, saves, restarts, <c>kill -9</c> and a restored backup. Declare a key once, then use the
/// calls on <see cref="ItemInstanceRef"/> (<see cref="ItemInstanceDataExtensions"/>).
/// </summary>
/// <remarks>
/// <para>How an item is found again. In a session an item is its item entity plus the stamp kiln.items gives it (a
/// <see cref="ItemInstanceRef"/> from an inventory read, a give, take or move result, <c>Items.Held</c> or
/// <c>Items.Equipped</c>). The game keeps no id of its own for an item, so at a save Kiln writes each item's holder, flat
/// slot, item id and the fingerprint of its save record (level, perks, gem, dye; durability and fuel as ratios), with the
/// holder's whole list of items, and after a load it gives a record back only to the one item that certainly is it. When
/// that is not certain (two identical swords in a holder that changed while Kiln was not watching) the record is set
/// aside and reported (<see cref="InstanceDataLostEvent"/>, <see cref="InstanceLossReason.Ambiguous"/>, <see cref="Parked{T}"/>):
/// an item never gets another item's data, except in the one case nobody can detect: two identical items (equal item id,
/// level, perks, gem and dye, and the same durability and fuel) whose slots were swapped in another world, or anywhere Kiln
/// did not see, come back by slot on the newest exact load and trade their data. Nothing reports it.</para>
/// <para>What is proven where. Items in chests and other world holders (tombstones, stations, NPCs) are matched by the
/// world's own generation and are proven on a test server (the lab results are in docs/kiln/services/saves.md). Items in
/// a player's inventory go with this world's record of the character and are matched when the player joins; that half
/// waits for the guided client pass, because only a real client brings a character's inventory back.</para>
/// <para>Tick thread, server side, from mod code (handlers, <c>OnLoad</c>, tasks). Keys belong to the mod that declared
/// them. A mod reload keeps the data: live objects are written out as JSON when the mod unloads and read into the new
/// instance's types. Values of a mod that is not loaded are kept unread and move with their item.</para>
/// <para>Capability <c>saves.instance_data</c>: kiln.saves, kiln.items' item instances (<c>items.instances</c>) and the
/// kiln.spawn's holder inspection/search/metadata, and the world's data open. When it is off the calls throw <see cref="KilnUnavailableException"/>; declaring a key needs
/// nothing.</para>
/// </remarks>
public static partial class InstanceData
{
    internal const string Capability = InstanceStore.Capability;
    internal const string CarriedCapability = "saves.instance_data.carried";

    internal const string CarriedReason = "Persist.Carried needs a mod made for mod API 1.0.0 or later; for this mod, Persist.World keeps the " +
                                          "value on this world's save, the item in a player's inventory included";

    /// <summary>The mod API from which a mod may declare a <see cref="Persist.Carried"/> key (earlier mods keep the refusal
    /// they were made with).</summary>
    internal static readonly Version CarriedSince = new(1, 0, 0);

    /// <summary>Kiln.Saves.Tests: true opens a <see cref="Persist.Carried"/> key's use, false closes it; null (always outside
    /// tests): saves.instance_data.carried decides.</summary>
    internal static bool? CarriedOpen;

    /// <summary>Why a <see cref="Persist.Carried"/> key cannot be used now (null: it can).</summary>
    internal static string? CarriedRefusal() => CarriedOpen switch
    {
        true => null,
        false => "saves.instance_data.carried is off",
        null => InstanceCapabilities.CarriedNow() is { } row ? row.State == CapabilityState.Unavailable ? row.Text : null : null,
    };

    /// <summary>A mod made for mod API <see cref="CarriedSince"/> or later may declare a Persist.Carried key.</summary>
    internal static bool CarriedDeclarable(ModContext? mod) => mod?.BuiltForApi is { } v && v >= CarriedSince;

    /// <summary>Whether <paramref name="player"/>'s carried values (<see cref="Persist.Carried"/>) can travel with their
    /// character now, and if not, why. Never throws for a player who left or an entity that is no player: it answers
    /// <see cref="CarriedItemStatus.CanTravel"/> false with the reason. Since 1.0.0.</summary>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    [ServerOnly]
    [TickThreadOnly]
    public static CarriedItemStatus CarriedStatus(EntityId player)
    {
        Services.RequireTickThread("InstanceData.CarriedStatus");
        var visit = CarriedSync.VisitOf(player);
        if (visit is not null && !CarriedSync.Current(visit)) visit = null;
        var character = CharacterStore.KeyOf(player);
        if (character.IsNone && visit is not null) character = visit.Key;
        var known = !player.IsNone && Players.Available && Players.Find(player) is { } p && !string.IsNullOrWhiteSpace(p.Name) ? p.Name
            : visit is { Name: { Length: > 0 } visitName } && visit.Key == character ? visitName : null;
        var name = known ?? (character.IsNone ? $"entity {player}" : $"character {character.Text}");
        var display = $"Carried item data of {name}";
        var source = known is null ? DisplayNameSource.Derived : DisplayNameSource.Game;
        ulong revision = 0;
        var parked = 0;
        if (!ServerCharacters.Enabled && !character.IsNone && character.Id != Guid.Empty && SavesRuntime.Ensure() && SavesRuntime.WorldDataReady)
        {
            var record = SavesRuntime.Store.Carried.RecordOf(character);
            revision = record.Ledger.LastRevision;
            parked = record.Parked.Count(p => SavesRuntime.Store.Carried.Unresolved(character, p));
        }
        var row = InstanceCapabilities.CarriedNow();
        string reason = character.IsNone ? "not a player with a known character"
            : character.Id == Guid.Empty ? "this game build gives no character id: nothing travels"
            : ServerCharacters.Enabled ? "server-held characters keep carried values on this server: nothing travels"
            : row is { State: CapabilityState.Unavailable } off ? $"{CarriedCapability} is off: {off.Text}"
            : row is { State: CapabilityState.Pending } wait ? wait.Text
            : visit is null || visit.Key != character ? "the player's visit has not begun here yet"
            : !visit.Decided ? "this visit's carried values are being decided (the player's copy is on its way)"
            : visit.Participates && !visit.Connected ? "the connection that offered the copy is no longer available"
            : visit.Participates ? visit.Blocked ?? ""
            : visit.Reason;
        var canTravel = reason.Length == 0;
        var pending = !canTravel && (row is { State: CapabilityState.Pending } || visit is { Decided: false } ||
                                     (visit is null && row is { State: CapabilityState.Available } && !ServerCharacters.Enabled && !character.IsNone && character.Id != Guid.Empty));
        return new CarriedItemStatus(display, character, canTravel, pending, reason, revision, parked) { DisplayNameSource = source };
    }

    /// <summary>Declares a key of the calling mod. Call it once, from a static field of your mod's class or from
    /// <c>OnLoad</c>; the same name again returns the same key. On a game client too (since 0.2.0-dev.27): the client
    /// side of a mod declares the key the same way, with the same <see cref="InstanceKeyOptions.Sync"/>, and reads the
    /// server's values with it (<see cref="Synced{T}(EntityId, InstanceKey{T})"/>).</summary>
    /// <remarks>A late call of the mod's unloaded instance (a delegate of it that still runs on the tick after its unload;
    /// logged once) declares nothing: the key it gets is declared nowhere, and its uses are refused as an unloaded mod's key
    /// are (since 1.0; before, the key was declared for the unloaded instance and kept for the process). It still gets the
    /// throws above first, a name declared before with another type or other options included. A boot author's code after
    /// its OnBoot returned declares nothing either (since 1.0).</remarks>
    /// <param name="name">Unique within the mod, at most 200 characters.</param>
    /// <param name="options">Where values are kept, which item types may carry them, and which players get them.</param>
    /// <exception cref="ArgumentException">An empty or too long name, an unknown <see cref="Kiln.Persist"/> or
    /// <see cref="InstanceSync"/>, a <see cref="InstanceKeyOptions.NearbyRadius"/> outside 1 to 256, an empty
    /// <see cref="InstanceKeyOptions.Items"/>, or a name the mod declared before with another type or other options.</exception>
    /// <exception cref="KilnUnavailableException"><see cref="Kiln.Persist.Carried"/> from a mod made for a mod API before
    /// 1.0.0 (<c>saves.instance_data.carried</c>, reason <c>policy</c>), as it was for those mods.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread, or not from a mod's code.</exception>
    [TickThreadOnly]
    public static InstanceKey<T> Key<T>(string name, InstanceKeyOptions? options = null) where T : class, new()
    {
        Services.RequireTickThread("InstanceData.Key");
        WorldStore.CheckKey(name);
        if (name.StartsWith(InstanceStore.CarriedMark, StringComparison.Ordinal))
            throw new ArgumentException($"a key's name cannot start with '{InstanceStore.CarriedMark}': Kiln uses that itself", nameof(name));
        options ??= new InstanceKeyOptions();
        if (!Enum.IsDefined(options.Persist)) throw new ArgumentException($"unknown Persist {(int)options.Persist}", nameof(options));
        if (!Enum.IsDefined(options.Sync)) throw new ArgumentException($"unknown InstanceSync {(int)options.Sync}", nameof(options));
        if (!(options.NearbyRadius >= InstanceKeyOptions.MinNearbyRadius && options.NearbyRadius <= InstanceKeyOptions.MaxNearbyRadius))
            throw new ArgumentException($"NearbyRadius {options.NearbyRadius} is outside {InstanceKeyOptions.MinNearbyRadius} to {InstanceKeyOptions.MaxNearbyRadius} metres", nameof(options));
        if (options.Items is { Count: 0 }) throw new ArgumentException("Items lists no item type; give at least one, or null for any item", nameof(options));
        var caller = ModContext.CurrentMod;
        if (options.Persist == Persist.Carried && !CarriedDeclarable(caller))
            throw new KilnUnavailableException(CarriedCapability, CarriedReason);
        // A late call of the mod's unloaded instance (a delegate of it run on the tick after its unload; logged once) declares
        // nothing: its key is declared nowhere, so its uses are refused as an unloaded mod's key, as they were before 1.0, when
        // it was declared for that instance and kept, with T (the gone mod's type), for the process. It makes 33.23's checks
        // first: a name its map still holds with another type or other options throws as there (R6, For R6 C5, rule (b)).
        // A boot author's code after its OnBoot returned (alive, boot over) is late too: it declares nothing, so no key keeps
        // its T, and so its load context, for the process (R6, the R3a review 2 note on InstanceData.cs:226).
        if (caller is { Gone: true })
        {
            if (!caller.Alive) SavesRuntime.Store.Instances.CheckRedeclare<T>(caller, name, options);
            if (ModContext.LateCall("InstanceData.Key", caller)) return InstanceStore.Undeclared<T>(caller, name, options);
        }
        var mod = caller ?? throw new InvalidOperationException(
            "InstanceData.Key must be called from a mod's code (OnLoad, its handlers, or a static field of the mod's class read there)");
        var key = SavesRuntime.Store.Instances.Declare<T>(mod, name, options);
        InstanceCommand.Ensure();
        if (options.Sync != InstanceSync.None) InstanceSyncRuntime.EnsureStarted();  // the channel opens with the first key that travels
        return key;
    }

    /// <summary>Every item in this session that carries a value of <paramref name="key"/>, with the value (the live object).</summary>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> is null.</exception>
    /// <exception cref="InvalidDataException">A stored value does not read as <typeparamref name="T"/> (it is kept).</exception>
    /// <exception cref="KilnUnavailableException"><c>saves.instance_data</c> is off.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread, or the key's mod has unloaded.</exception>
    [ServerOnly]
    [TickThreadOnly]
    [RequiresCapability(InstanceStore.Capability)]
    public static IReadOnlyList<(ItemInstanceRef Item, T Value)> All<T>(InstanceKey<T> key) where T : class, new()
    {
        var store = Use("InstanceData.All", key);
        return store.AllOf(key.Info).Select(x =>
        {
            CarriedDecided(store, key.Info, x.Item.Ref);
            if (x.Slot.Carried && key.Info.Items is { } allowed && !allowed.Contains(x.Item.Ref.Item))
                throw new ArgumentException($"stored carried key {key} does not allow this item type", nameof(key));
            return (x.Item.Ref, store.Materialize<T>(x.Slot, key.Info, x.Item.RecordId, create: true));
        }).ToList();
    }

    /// <summary>The saved values of <paramref name="key"/> that are not on an item now: records waiting for their holder or
    /// their item (<see cref="ParkedState.Waiting"/>), and records set aside because it was not certain which item they
    /// belong to (<see cref="ParkedState.SetAside"/>), each with the reason. The values are copies: changing them changes
    /// nothing.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> is null.</exception>
    /// <exception cref="KilnUnavailableException"><c>saves.instance_data</c> is off.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread, or the key's mod has unloaded.</exception>
    [ServerOnly]
    [TickThreadOnly]
    [RequiresCapability(InstanceStore.Capability)]
    public static IReadOnlyList<ParkedInstance<T>> Parked<T>(InstanceKey<T> key) where T : class, new()
    {
        var store = Use("InstanceData.Parked", key);
        var list = new List<ParkedInstance<T>>();
        foreach (var (h, r, pending, slot) in store.ParkedOf(key.Info))
        {
            var value = slot.ScopeOf(key.Info) && (key.Info.Items is null || key.Info.Items.Contains(r?.Fields.Item ?? pending!.Fields.Item))
                ? store.Copy<T>(slot, key.Info) : null;
            if (h is not null && r is not null)
                list.Add(new ParkedInstance<T>(h.Describe, h.Key.Kind == HolderKind.Player ? h.Key.Character : default, r.Slot, r.Fields.Item,
                    r.Aside ? ParkedState.SetAside : ParkedState.Waiting, r.Reason.Length > 0 ? r.Reason : "not matched yet",
                    Math.Max(r.Missed, h.Missed), value) { Entry = h, Record = r, Key = key.Info, RecordId = r.Id });
            else if (pending is not null)
                list.Add(new ParkedInstance<T>($"character {pending.Holder.Character}", pending.Holder.Character, pending.Place.FlatSlot, pending.Fields.Item,
                    ParkedState.Waiting, "gone from the player's inventory: destroyed, or the player is leaving (decided within a few seconds)", 0, value)
                    { Key = key.Info, RecordId = pending.RecordId });
        }
        return list;
    }

    /// <summary>Puts a parked record of the key's mod on <paramref name="item"/>: every value the mod has in that record (all
    /// its keys, not only this one) moves to the item, as if the record had been matched to it, and the record no longer
    /// waits. Meant for records set aside because Kiln could not tell which of two identical items they belong to
    /// (<see cref="ParkedState.SetAside"/>); a waiting record can be claimed too. Other mods' values in the same record stay
    /// parked. The item may be of another item type than the record's (the key's <see cref="InstanceKeyOptions.Items"/>
    /// still applies). Posts <see cref="InstanceDataRestoredEvent"/> (<see cref="InstanceMatch.Claimed"/>) for each key.
    /// It may be called from a handler of the store's own events: those are delivered when the matching or the save that
    /// raised them is finished, so a claim made from a handler of a save's event is in the next save, not in that one
    /// (until then the record is still parked on disk). A record can hold <see cref="Persist.Carried"/> values that a player
    /// brought from another world and this world did not take: once every record of that offer is claimed or discarded, this
    /// world's values go on from it, and the world it came from takes them at the character's next visit, unless it was
    /// played on since. Since 0.2.0-dev.27.</summary>
    /// <returns><see cref="InstanceClaimResult.Ok"/> false, nothing moved, when the item already has a value of one of those
    /// keys (remove it first).</returns>
    /// <exception cref="ArgumentNullException"><paramref name="parked"/> is null.</exception>
    /// <exception cref="ArgumentException">The record is no longer parked (claimed, discarded, matched or dropped since
    /// <see cref="Parked{T}"/>), it is an item still being decided (a player leaving), or the item is a none, stamp-less or
    /// stale ref or of a type the key does not allow.</exception>
    /// <exception cref="KilnUnavailableException"><c>saves.instance_data</c> is off.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread, or the key's mod has unloaded.</exception>
    [ServerOnly]
    [TickThreadOnly]
    [RequiresCapability(InstanceStore.Capability)]
    public static InstanceClaimResult Claim<T>(ParkedInstance<T> parked, ItemInstanceRef item) where T : class, new()
    {
        ArgumentNullException.ThrowIfNull(parked);
        var (store, h, r, info) = Resolve(parked, "InstanceData.Claim");
        return store.ClaimRecord(h, r, info.ModId, item, info, info.ModId);
    }

    /// <summary>Drops a parked record of the key's mod: every value the mod has in that record goes (other mods' values stay
    /// parked). Posts <see cref="InstanceDataLostEvent"/> (<see cref="InstanceLossReason.Discarded"/>). Of
    /// <see cref="Persist.Carried"/> values that a player brought from another world, this is the decision for this world's
    /// own, there too (see <see cref="Claim{T}"/>). Since 0.2.0-dev.27.</summary>
    /// <returns>False when the record is no longer parked (claimed, discarded, matched or dropped since
    /// <see cref="Parked{T}"/>).</returns>
    /// <exception cref="ArgumentNullException"><paramref name="parked"/> is null.</exception>
    /// <exception cref="ArgumentException">An item still being decided (a player leaving): it is no saved record yet.</exception>
    /// <exception cref="KilnUnavailableException"><c>saves.instance_data</c> is off.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread, or the key's mod has unloaded.</exception>
    [ServerOnly]
    [TickThreadOnly]
    [RequiresCapability(InstanceStore.Capability)]
    public static bool Discard<T>(ParkedInstance<T> parked) where T : class, new()
    {
        ArgumentNullException.ThrowIfNull(parked);
        var (store, h, r, info) = Resolve(parked, "InstanceData.Discard");
        return store.DiscardRecord(h, r, info.ModId, info.ModId).Count > 0;
    }

    private static (InstanceStore, HolderEntry, SavedRecord, InstanceKeyInfo) Resolve<T>(ParkedInstance<T> parked, string api) where T : class
    {
        if (parked.Key is null) throw new ArgumentException("not a record of InstanceData.Parked", nameof(parked));
        var store = Use(api, parked.Key);
        if (parked.Record is null || parked.Entry is null)
            throw new ArgumentException("this item is still being decided (destroyed, or its player is leaving): it is no saved record yet", nameof(parked));
        if (InstanceStore.IsKeptOffer(parked.Record) && ModContext.CurrentMod != parked.Key.Mod)
            throw new ArgumentException($"a mod can resolve only its own part of a carried offer ({parked.Key.ModId})", nameof(parked));
        return (store, parked.Entry, parked.Record, parked.Key);
    }

    internal static InstanceStore Use(string api, InstanceKeyInfo info)
    {
        Services.RequireTickThread(api);
        if (info.Persist == Persist.Carried && CarriedRefusal() is { } off) throw new KilnUnavailableException(CarriedCapability, off);
        if (!SavesRuntime.Ensure()) throw new KilnUnavailableException(Capability, "kiln.saves is not loaded");
        var store = SavesRuntime.Store.Instances;
        store.RequireWorld();
        if (!SavesRuntime.WorldDataReady)
            throw new KilnUnavailableException(Capability, InstanceCapabilities.WaitingText);
        if (!store.IsDeclared(info))
            throw new InvalidOperationException($"instance key {info.ModId}:{info.Name} belongs to a mod instance that has unloaded; declare it again");
        SavesRuntime.Store.EnsureOpen();
        return store;
    }

    /// <summary>A <see cref="Persist.Carried"/> value of an item held by a player whose visit is still being decided is
    /// neither read nor made yet: the visit's copy may replace it (a value made now would be a fabricated one). Throws
    /// <see cref="KilnUnavailableException"/> that says to try again; nothing for other keys, holders or a stale ref.</summary>
    internal static void CarriedDecided(InstanceStore store, InstanceKeyInfo info, ItemInstanceRef item)
    {
        if (info.Persist != Persist.Carried || store.World is not { } world || item.Entity.IsNone) return;
        if (world.Read(item) is not { } now) return;
        if (CarriedSync.PendingReason(now.Place.Holder, store) is { } pending) throw new KilnUnavailableException(CarriedCapability, pending);
    }

    internal static InstanceStore Use<T>(string api, InstanceKey<T> key) where T : class, new()
    {
        ArgumentNullException.ThrowIfNull(key);
        return Use(api, key.Info);
    }
}

/// <summary>The answer to <see cref="InstanceData.CarriedStatus"/>: whether a player's <see cref="Persist.Carried"/> values
/// can travel with their character now. A status of now, not a promise: a later save, a refusal by the next world or a
/// player who leaves before the save can still keep a value where it is. Since 1.0.0.</summary>
[ServerOnly]
public sealed record CarriedItemStatus
{
    internal CarriedItemStatus(string displayName, CharacterKey character, bool canTravel, bool pending, string reason, ulong revision, int parked)
    {
        DisplayName = string.IsNullOrWhiteSpace(displayName) ? "Carried item data" : displayName;
        Character = character;
        CanTravel = canTravel;
        Pending = pending;
        Reason = reason ?? "";
        Revision = revision;
        ParkedCount = parked;
    }

    /// <summary>A name to show: "Carried item data of" the player's or character's name. Never null or empty.</summary>
    public string DisplayName { get; }

    /// <summary><see cref="DisplayNameSource.Game"/> when the name is the player's, <see cref="DisplayNameSource.Derived"/>
    /// when Kiln made it from the character's or entity's id.</summary>
    public DisplayNameSource DisplayNameSource { get; internal init; }

    /// <summary>The player's character (none when the entity is no player with a known character).</summary>
    public CharacterKey Character { get; }

    /// <summary>True when the character's carried values go with it at the next confirmed save.</summary>
    public bool CanTravel { get; }

    /// <summary>True while this visit's carried values are still being decided (a snapshot on its way): carried values of
    /// the character's items are refused until then, with a reason that says to try again.</summary>
    public bool Pending { get; }

    /// <summary>Why not, or what is pending; "" when <see cref="CanTravel"/> and nothing is pending. Never null.</summary>
    public string Reason { get; }

    /// <summary>The revision of the last snapshot of the character's carried values this world took or made (0: none).</summary>
    public ulong Revision { get; }

    /// <summary>Unresolved offers of the character kept here, not attached (stale, refused, conflicting, or values that did not
    /// fit their items). Their values are set-aside records (<see cref="InstanceData.Parked{T}"/>, <c>/instances</c>):
    /// claimed or discarded there.</summary>
    public int ParkedCount { get; }

    /// <summary>The status in one line, for a log.</summary>
    public override string ToString() =>
        $"{DisplayName}: {(CanTravel ? "can travel" : "stays")}{(Pending ? " (pending)" : "")}{(Reason.Length > 0 ? $": {Reason}" : "")}";
}

/// <summary>The answer to <see cref="InstanceData.Claim{T}"/>: whether the mod's values of a parked record are on the item
/// now. Since 0.2.0-dev.27.</summary>
[ServerOnly]
public sealed record InstanceClaimResult : IKilnResult
{
    internal InstanceClaimResult(ItemInstanceRef item, string record, string mod, IReadOnlyList<string> keys, bool ok, string? reason)
    {
        Item = item;
        RecordId = record;
        Mod = mod;
        Keys = keys;
        Ok = ok;
        Reason = ok ? null : reason;
    }

    /// <summary>The item the values were to go on.</summary>
    public ItemInstanceRef Item { get; }

    /// <summary>The record's id.</summary>
    public string RecordId { get; }

    /// <summary>The mod whose values moved ("" for every mod: <c>/instances claim</c>).</summary>
    public string Mod { get; }

    /// <summary>The keys that moved (or, when not <see cref="Ok"/>, the keys the item already has).</summary>
    public IReadOnlyList<string> Keys { get; }

    /// <summary>True when the values are on the item and the record no longer holds them.</summary>
    public bool Ok { get; }

    /// <summary>Why not; null when <see cref="Ok"/>.</summary>
    public string? Reason { get; }

    /// <summary>The result in one line, for a log.</summary>
    public override string ToString() => Ok
        ? $"claimed record {RecordId} ({string.Join(", ", Keys)}) onto {Item}"
        : $"record {RecordId} not claimed onto {Item}: {Reason}";
}

/// <summary>Whether a <see cref="ParkedInstance{T}"/> still waits for its item or is set aside.</summary>
public enum ParkedState
{
    /// <summary>Its holder was not found yet, or no item there fits it (it may come back). It keeps waiting, its missed
    /// sessions counted (<see cref="ParkedInstance{T}.SessionsMissed"/>), until a mod or an admin claims or discards it
    /// (since 0.2.0-dev.33.16; before, it was dropped after 3 sessions).</summary>
    Waiting = 0,

    /// <summary>It was not certain which item it belongs to: it is never attached automatically, also not later.</summary>
    SetAside = 1,
}

/// <summary>A saved value that is not on an item now (<see cref="InstanceData.Parked{T}"/>).</summary>
/// <typeparam name="T">The key's type.</typeparam>
public sealed class ParkedInstance<T> where T : class
{
    // what Claim and Discard act on: the saved record and its holder (null for an item still being decided), and the key
    internal HolderEntry? Entry;
    internal SavedRecord? Record;
    internal InstanceKeyInfo? Key;

    internal ParkedInstance(string holder, CharacterKey character, int flatSlot, ItemId item, ParkedState state, string reason, int sessionsMissed, T? value)
    {
        Holder = holder;
        Character = character;
        FlatSlot = flatSlot;
        Item = item;
        State = state;
        Reason = reason;
        SessionsMissed = sessionsMissed;
        Value = value;
    }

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

    /// <summary>A copy of the value; null when it does not read as <typeparamref name="T"/>.</summary>
    public T? Value { get; }

    /// <summary>The saved record's id (what <c>/instances</c> lists and <c>/instances claim</c> takes). Since 0.2.0-dev.27.</summary>
    public string RecordId { get; internal init; } = "";

    /// <summary>The record in one line, for a log: state, item type, holder, slot and reason.</summary>
    public override string ToString() => $"{State} {Item} in {Holder} slot {FlatSlot}: {Reason}";
}

/// <summary>The calls on one item (<see cref="InstanceData"/>). Tick thread, server side.</summary>
/// <remarks>Errors follow <c>docs/kiln/modding/contract.md</c>: a none ref, a ref without a stamp, a stale ref (the item is
/// gone, or its id belongs to another item now), an item type the key does not allow and a value over 64 KB as JSON throw
/// <see cref="ArgumentException"/>, except that <see cref="TryGet{T}"/>, <see cref="Has{T}"/> and <see cref="Remove{T}"/>
/// answer false for a stale ref. Capability <c>saves.instance_data</c> off: <see cref="KilnUnavailableException"/>.</remarks>
public static partial class ItemInstanceDataExtensions
{
    /// <summary>The item's value of <paramref name="key"/>, created with <c>new T()</c> if it has none: a live object,
    /// change it in place and Kiln saves it with the world.</summary>
    /// <exception cref="ArgumentException">A none, stamp-less or stale ref, or an item type the key does not allow.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> is null.</exception>
    /// <exception cref="InvalidDataException">The stored value does not read as <typeparamref name="T"/> (it is kept).</exception>
    /// <exception cref="KilnUnavailableException"><c>saves.instance_data</c> is off.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread, or the key's mod has unloaded.</exception>
    [ServerOnly]
    [TickThreadOnly]
    [RequiresCapability(InstanceStore.Capability)]
    public static T Get<T>(this ItemInstanceRef item, InstanceKey<T> key) where T : class, new()
    {
        var store = InstanceData.Use("ItemInstanceRef.Get", key);
        InstanceData.CarriedDecided(store, key.Info, item);
        var live = store.Lookup(item, key.Info, create: true) ?? throw Stale(item);
        var existed = InstanceStore.SlotOf(live, key.Info, create: false) is not null;
        var slot = InstanceStore.SlotOf(live, key.Info, create: true)!;
        var value = store.Materialize<T>(slot, key.Info, live.RecordId, create: true);
        if (!existed && key.Mod == InstanceStore.VisualsOwner) store.BumpVisualsVersion();
        return value;
    }

    /// <summary>The item's value of <paramref name="key"/> if it has one. False for a stale ref.</summary>
    /// <exception cref="ArgumentException">A none or stamp-less ref, or an item type the key does not allow.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> is null.</exception>
    /// <exception cref="InvalidDataException">The stored value does not read as <typeparamref name="T"/> (it is kept).</exception>
    /// <exception cref="KilnUnavailableException"><c>saves.instance_data</c> is off.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread, or the key's mod has unloaded.</exception>
    [ServerOnly]
    [TickThreadOnly]
    [RequiresCapability(InstanceStore.Capability)]
    public static bool TryGet<T>(this ItemInstanceRef item, InstanceKey<T> key, [NotNullWhen(true)] out T? value) where T : class, new()
    {
        value = null;
        var store = InstanceData.Use("ItemInstanceRef.TryGet", key);
        InstanceData.CarriedDecided(store, key.Info, item);
        if (store.Lookup(item, key.Info, create: false) is not { } live || InstanceStore.SlotOf(live, key.Info, create: false) is not { } slot) return false;
        if (slot.Value is null && slot.Json is null or "null") return false;
        value = store.Materialize<T>(slot, key.Info, live.RecordId, create: false);
        return true;
    }

    /// <summary>Whether the item has a value of <paramref name="key"/>. False for a stale ref.</summary>
    /// <exception cref="ArgumentException">A none or stamp-less ref, or an item type the key does not allow.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> is null.</exception>
    /// <exception cref="KilnUnavailableException"><c>saves.instance_data</c> is off.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread, or the key's mod has unloaded.</exception>
    [ServerOnly]
    [TickThreadOnly]
    [RequiresCapability(InstanceStore.Capability)]
    public static bool Has<T>(this ItemInstanceRef item, InstanceKey<T> key) where T : class, new()
    {
        var store = InstanceData.Use("ItemInstanceRef.Has", key);
        InstanceData.CarriedDecided(store, key.Info, item);
        return store.Lookup(item, key.Info, create: false) is { } live && InstanceStore.SlotOf(live, key.Info, create: false) is not null;
    }

    /// <summary>Gives the item <paramref name="value"/> for <paramref name="key"/> (replacing what it had).</summary>
    /// <exception cref="ArgumentException">A none, stamp-less or stale ref, an item type the key does not allow, or a value
    /// over 64 KB as JSON.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> or <paramref name="value"/> is null.</exception>
    /// <exception cref="InvalidDataException">The item's value was stored under the other <see cref="Kiln.Persist"/>
    /// (World against Carried, since 1.0.0): it is kept, remove it first.</exception>
    /// <exception cref="KilnUnavailableException"><c>saves.instance_data</c> is off.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread, or the key's mod has unloaded.</exception>
    [ServerOnly]
    [TickThreadOnly]
    [RequiresCapability(InstanceStore.Capability)]
    public static void Set<T>(this ItemInstanceRef item, InstanceKey<T> key, T value) where T : class, new() =>
        SetCore(item, key, value, externallyExposed: true);

    /// <summary>Internal variant for Kiln-owned keys whose callers construct a fresh value and never mutate it in place
    /// after setting, avoiding periodic exposed-object safety re-serialization.</summary>
    internal static void SetOwned<T>(this ItemInstanceRef item, InstanceKey<T> key, T value) where T : class, new() =>
        SetCore(item, key, value, externallyExposed: false);

    /// <summary>Internal read-only variant for Kiln-owned keys whose callers copy fields out without mutating the live slot object.</summary>
    internal static bool TryGetReadOnly<T>(this ItemInstanceRef item, InstanceKey<T> key, [NotNullWhen(true)] out T? value) where T : class, new()
    {
        value = null;
        var store = InstanceData.Use("ItemInstanceRef.TryGet", key);
        InstanceData.CarriedDecided(store, key.Info, item);
        if (store.Lookup(item, key.Info, create: false) is not { } live || InstanceStore.SlotOf(live, key.Info, create: false) is not { } slot) return false;
        if (slot.Value is null && slot.Json is null or "null") return false;
        value = store.Materialize<T>(slot, key.Info, live.RecordId, create: false, markDirty: false);
        return true;
    }

    private static void SetCore<T>(ItemInstanceRef item, InstanceKey<T> key, T value, bool externallyExposed) where T : class, new()
    {
        ArgumentNullException.ThrowIfNull(value);
        var store = InstanceData.Use("ItemInstanceRef.Set", key);
        InstanceData.CarriedDecided(store, key.Info, item);
        var json = store.JsonForSet(key.Info, value);
        var live = store.Lookup(item, key.Info, create: true) ?? throw Stale(item);
        var slot = InstanceStore.SlotOf(live, key.Info, create: true)!;
        InstanceStore.CheckScope(slot, key.Info);
        slot.Value = value;
        slot.Type = typeof(T);
        slot.Json = json;
        slot.TooBig = 0;
        slot.ExternallyExposed = externallyExposed;
        slot.LastSyncPass = store.SyncPass;
        if (key.Mod == InstanceStore.VisualsOwner) store.BumpVisualsVersion();
        if (InstanceStore.Told(key.Mod) && Events.HasSubscribers<InstanceDataChangedEvent>())
            Events.Post(new InstanceDataChangedEvent(live.Ref, key.Mod, key.Name, removed: false));
    }

    /// <summary>Removes the item's value of <paramref name="key"/> (from the next save on). False when it had none, or for a
    /// stale ref.</summary>
    /// <exception cref="ArgumentException">A none or stamp-less ref, or an item type the key does not allow.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> is null.</exception>
    /// <exception cref="KilnUnavailableException"><c>saves.instance_data</c> is off.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread, or the key's mod has unloaded.</exception>
    [ServerOnly]
    [TickThreadOnly]
    [RequiresCapability(InstanceStore.Capability)]
    public static bool Remove<T>(this ItemInstanceRef item, InstanceKey<T> key) where T : class, new()
    {
        var store = InstanceData.Use("ItemInstanceRef.Remove", key);
        InstanceData.CarriedDecided(store, key.Info, item);
        if (store.Lookup(item, key.Info, create: false) is not { } live || !store.Remove(live, key.Info)) return false;
        if (InstanceStore.Told(key.Mod) && Events.HasSubscribers<InstanceDataChangedEvent>())
            Events.Post(new InstanceDataChangedEvent(live.Ref, key.Mod, key.Name, removed: true));
        return true;
    }

    private static ArgumentException Stale(ItemInstanceRef item) =>
        new($"{item} is stale: the item is gone, or its id belongs to another item now", nameof(item));
}

/// <summary>A value was set or removed through the instance-data API. Tick thread, one event per successful call.
/// In-place edits to the live object returned by Get are not intercepted; call Set to announce an edit.</summary>
[ServerOnly]
public sealed class InstanceDataChangedEvent : KilnEvent
{
    internal InstanceDataChangedEvent(ItemInstanceRef item, string mod, string key, bool removed)
    {
        Item = item;
        Mod = mod;
        Key = key;
        Removed = removed;
    }

    /// <summary>The item whose value changed.</summary>
    public ItemInstanceRef Item { get; }

    /// <summary>The mod id the value belongs to.</summary>
    public string Mod { get; }

    /// <summary>The key's name.</summary>
    public string Key { get; }

    /// <summary>True for Remove; false for Set.</summary>
    public bool Removed { get; }
}

/// <summary>How a saved record found its item again.</summary>
public enum InstanceMatch
{
    /// <summary>In its own slot.</summary>
    Exact = 0,

    /// <summary>In another slot of the same holder: the one item that fits.</summary>
    Moved = 1,

    /// <summary>A mod or an admin put a parked record on this item (<see cref="InstanceData.Claim{T}"/>, <c>/instances
    /// claim</c>). Since 0.2.0-dev.27.</summary>
    Claimed = 2,
}

/// <summary>Why a record waits.</summary>
public enum InstanceParkReason
{
    /// <summary>Its holder (a chest, an NPC) was not found in this session, or it left the game with the item (its area
    /// unloaded, or it was taken down with its items: since 0.2.0-dev.32 such an item waits instead of being destroyed); it
    /// is looked for again all session and in the next ones.</summary>
    HolderAway = 0,

    /// <summary>The player left with the item: the record waits with the character, at the item's last slot.</summary>
    PlayerLeft = 1,

    /// <summary>The holder was found, but no item there fits the record (it may come back with its character).</summary>
    NoCandidate = 2,
}

/// <summary>Why a record no longer goes with any item.</summary>
public enum InstanceLossReason
{
    /// <summary>The item was destroyed (trash, crafting, taken away): its data is dropped.</summary>
    Destroyed = 0,

    /// <summary>The record could not wait for its item: it was gone from a player whose character has no id on this build
    /// (account-only). Before 0.2.0-dev.33.16 also a record whose holder or item was not found in 3 sessions; such records
    /// now keep waiting until claimed or discarded.</summary>
    Unmatched = 1,

    /// <summary>It was not certain which item the record belongs to: set aside, kept, never attached automatically
    /// (<see cref="InstanceData.Parked{T}"/>).</summary>
    Ambiguous = 2,

    /// <summary>The holder had more than 256 records of the mod: the oldest waiting or set-aside ones were dropped.</summary>
    Capped = 3,

    /// <summary>A mod or an admin dropped a parked record (<see cref="InstanceData.Discard{T}"/>, <c>/instances discard</c>).
    /// Since 0.2.0-dev.27.</summary>
    Discarded = 4,
}

/// <summary>A saved record found its item again after a load or a join: the value is on the item now. One event per key.
/// Tick thread.</summary>
[ServerOnly]
public sealed class InstanceDataRestoredEvent : KilnEvent
{
    internal InstanceDataRestoredEvent(ItemInstanceRef item, string mod, string key, InstanceMatch match, string detail)
    {
        Item = item;
        Mod = mod;
        Key = key;
        Match = match;
        Detail = detail;
    }

    /// <summary>The item the value is on now.</summary>
    public ItemInstanceRef Item { get; }

    /// <summary>The mod id the value belongs to.</summary>
    public string Mod { get; }

    /// <summary>The key's name.</summary>
    public string Key { get; }

    /// <summary>How the record was matched to this item.</summary>
    public InstanceMatch Match { get; }

    /// <summary>Why this item, in words.</summary>
    public string Detail { get; }

    /// <summary>The event in one line, for a log: mod, key, item and match.</summary>
    public override string ToString() => $"restored {Mod}:{Key} on {Item} ({Match})";
}

/// <summary>A record waits for its item: its holder was not found, the player left with it, or no item of its holder fits
/// it. One event per mod. Tick thread.</summary>
[ServerOnly]
public sealed class InstanceDataParkedEvent : KilnEvent
{
    internal InstanceDataParkedEvent(string holder, CharacterKey character, int flatSlot, ItemId item, string mod, IReadOnlyList<string> keys,
        InstanceParkReason reason, string detail)
    {
        Holder = holder;
        Character = character;
        FlatSlot = flatSlot;
        Item = item;
        Mod = mod;
        Keys = keys;
        Reason = reason;
        Detail = detail;
    }

    /// <summary>The holder, in words (a template and position, or a character).</summary>
    public string Holder { get; }

    /// <summary>The character for a player's record; <see cref="CharacterKey.None"/> otherwise.</summary>
    public CharacterKey Character { get; }

    /// <summary>The flat slot it was saved at (link x 8 + index).</summary>
    public int FlatSlot { get; }

    /// <summary>The item type.</summary>
    public ItemId Item { get; }

    /// <summary>The mod id the values belong to.</summary>
    public string Mod { get; }

    /// <summary>The names of the mod's keys that wait.</summary>
    public IReadOnlyList<string> Keys { get; }

    /// <summary>Why they wait.</summary>
    public InstanceParkReason Reason { get; }

    /// <summary>Why, in words.</summary>
    public string Detail { get; }

    /// <summary>The event in one line, for a log: mod, keys, item type, holder, slot and reason.</summary>
    public override string ToString() => $"parked {Mod} [{string.Join(", ", Keys)}] of {Item} in {Holder} slot {FlatSlot} ({Reason})";
}

/// <summary>A record no longer goes with an item: the item was destroyed, the holder was over the cap, a mod or an admin
/// discarded it, or it was set aside because it was not certain which item it belongs to (<see cref="InstanceLossReason.Ambiguous"/>:
/// kept and listed, never attached). A record whose holder or item is not found is not lost: it waits
/// (<see cref="InstanceDataParkedEvent"/>). One event per mod. Tick thread.</summary>
[ServerOnly]
public sealed class InstanceDataLostEvent : KilnEvent
{
    internal InstanceDataLostEvent(ItemId item, ItemInstanceRef lastRef, string mod, IReadOnlyList<string> keys, InstanceLossReason reason, string detail)
    {
        Item = item;
        LastRef = lastRef;
        Mod = mod;
        Keys = keys;
        Reason = reason;
        Detail = detail;
    }

    /// <summary>The item type.</summary>
    public ItemId Item { get; }

    /// <summary>The item as it was in this session (a destroyed item), <see cref="ItemInstanceRef.None"/> for a saved record.</summary>
    public ItemInstanceRef LastRef { get; }

    /// <summary>The mod id the values belonged to.</summary>
    public string Mod { get; }

    /// <summary>The names of the mod's keys that were lost or set aside.</summary>
    public IReadOnlyList<string> Keys { get; }

    /// <summary>Why they no longer go with an item.</summary>
    public InstanceLossReason Reason { get; }

    /// <summary>What happened, in words.</summary>
    public string Detail { get; }

    /// <summary>The event in one line, for a log: mod, keys, item type, reason and detail.</summary>
    public override string ToString() => $"lost {Mod} [{string.Join(", ", Keys)}] of {Item} ({Reason}): {Detail}";
}
