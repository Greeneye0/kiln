// SPDX-License-Identifier: MIT
using System.Diagnostics.CodeAnalysis;

namespace Kiln;

/// <summary>
/// Persistent per-world data of the calling mod (Forge's <c>SavedData</c>): typed objects under string keys, stored as
/// JSON (System.Text.Json, public properties and fields) in Kiln's sidecar of the world,
/// <c>kiln/data/worlds/&lt;world id&gt;/</c>, never in the game's save folder.
/// </summary>
/// <remarks>
/// <para>Loaded when first used (on a dedicated server a mod's <c>OnLoad</c> already sees the data of the world file the server is
/// about to load; a game client's hosted world has its data once the game has loaded it: <see cref="Saves.WorldDataReady"/>).
/// <see cref="Get{T}"/> returns a live object: change it in place; Kiln serializes it at every world save,
/// right after the <see cref="WorldSavingEvent"/> handlers, into the generation of that save (no "mark dirty"
/// needed; unchanged data is not rewritten). A restart, a crash or <c>kill -9</c> at any moment gives back the
/// generation that belongs to the world file on disk: the old one or the new one, never a mix.</para>
/// <para>Keys belong to the calling mod (its id from <c>kiln.mod.json</c>); other mods cannot see them. Tick thread,
/// from mod code. A mod reload keeps the data: objects are serialized when the mod unloads and read again into the
/// new instance's types.</para>
/// <para>A late call (the calling mod has unloaded: its thread, timer or an await that resumed after the unload) reads,
/// writes and deletes nothing and does not throw: each member says what it answers. The data under the mod's id belongs
/// to its next load. Since 1.0.</para>
/// <para>Code Kiln still runs for the mod while it unloads, after <c>OnUnload</c>, is not late here: it saves, removes and
/// reads as before 1.0, with the same throws, so no player's data is lost. A value it saves is stored as JSON at once,
/// what it reads is a copy (changing the copy saves nothing), and while a reload of the mod already runs, its saves and
/// removes change nothing: the new instance's data wins. Since 1.0.</para>
/// </remarks>
public static class WorldData
{
    /// <summary>The object stored under <paramref name="key"/>, created with <c>new T()</c> if there is none.</summary>
    /// <remarks>A late call (the calling mod has unloaded: its thread, timer or an await that resumed after the unload) returns a new
    /// <c>new T()</c> that is not stored. Since 1.0.</remarks>
    /// <exception cref="InvalidDataException">The stored JSON does not read as <typeparamref name="T"/> (it is kept).</exception>
    [RequiresCapability("kiln.saves")]
    [TickThreadOnly]
    public static T Get<T>(string key) where T : class, new()
    {
        if (Bundle("WorldData.Get") is not (var store, var mod, var b)) return new T();
        return store.GetValue<T>(b.Keys, mod, b.Scope, WorldStore.CheckKey(key));
    }

    /// <summary>Reads the object stored under <paramref name="key"/> without creating one.</summary>
    /// <returns>True when the key holds a value; <paramref name="value"/> is then the live object. False when there is none,
    /// and for a late call (the calling mod has unloaded: its thread, timer or await; since 1.0).</returns>
    /// <exception cref="ArgumentException">The key is empty or longer than 200 characters.</exception>
    /// <exception cref="InvalidDataException">The stored JSON does not read as <typeparamref name="T"/> (it is kept).</exception>
    [RequiresCapability("kiln.saves")]
    [TickThreadOnly]
    public static bool TryGet<T>(string key, [NotNullWhen(true)] out T? value) where T : class
    {
        value = null;
        if (Bundle("WorldData.TryGet") is not (var store, var mod, var b)) return false;
        if (!b.Keys.TryGetValue(WorldStore.CheckKey(key), out var s) || (s.Value == null && s.Json is null or "null")) return false;
        value = store.GetOrCreate<T>(s, mod, b.Scope, key, create: false);
        return true;
    }

    /// <summary>Stores <paramref name="value"/> under <paramref name="key"/> (replacing what was there). A late call (the
    /// calling mod has unloaded: its thread, timer or await) stores nothing (since 1.0).</summary>
    [RequiresCapability("kiln.saves")]
    [TickThreadOnly]
    public static void Set<T>(string key, T value) where T : class
    {
        ArgumentNullException.ThrowIfNull(value);
        if (Bundle("WorldData.Set", writes: true) is not (var store, var mod, var b)) return;
        store.Put(b.Keys, mod, b.Scope, WorldStore.CheckKey(key), value, typeof(T), "WorldData.Set");
    }

    /// <summary>Removes a key (from the next save on). A late call (the calling mod has unloaded: its thread, timer or
    /// await) removes nothing and answers false (since 1.0).</summary>
    [RequiresCapability("kiln.saves")]
    [TickThreadOnly]
    public static bool Remove(string key) =>
        Bundle("WorldData.Remove") is (var store, var mod, var b) && store.Drop(b.Keys, mod, WorldStore.CheckKey(key), "WorldData.Remove");

    /// <summary>Whether the calling mod has a value under <paramref name="key"/>. False for a late call (the calling mod has
    /// unloaded: its thread, timer or await; since 1.0).</summary>
    /// <exception cref="ArgumentException">The key is empty or longer than 200 characters.</exception>
    [RequiresCapability("kiln.saves")]
    [TickThreadOnly]
    public static bool Contains(string key) => Bundle("WorldData.Contains") is (_, _, var b) && b.Keys.ContainsKey(WorldStore.CheckKey(key));

    /// <summary>The calling mod's keys. Empty for a late call (the calling mod has unloaded: its thread, timer or await;
    /// since 1.0).</summary>
    [RequiresCapability("kiln.saves")]
    [TickThreadOnly]
    public static IReadOnlyList<string> Keys => Bundle("WorldData.Keys") is (_, _, var b) ? b.Keys.Keys.ToList() : [];

    /// <summary>The world these keys belong to (null before a new world's first save).</summary>
    public static string? WorldId => Saves.WorldId;

    /// <summary>Which stored generation was loaded for the world file on disk.</summary>
    public static DataMatch Loaded => SavesRuntime.Ensure() ? SavesRuntime.Store.Match : DataMatch.None;

    /// <summary>The calling mod's world bundle; null for a late call (<see cref="WorldStore.IsLate"/>, checked first).</summary>
    private static (WorldStore store, ModContext mod, WorldStore.Bundle b)? Bundle(string api, bool writes = false)
    {
        if (WorldStore.IsLate(api, out var caller)) return null;
        if (!SavesRuntime.Ensure()) throw SavesCaps.Off(SavesCaps.Service, "kiln.saves is unavailable");
        var mod = WorldStore.CallerMod(api, caller);
        var store = SavesRuntime.Store;
        return store.DataBundle("world/" + mod.Info.Id, mod, writes) is { } b ? (store, mod, b) : null;
    }
}

/// <summary>
/// Persistent per-player data of the calling mod, keyed by the player's SteamID64 (Forge's player persistent data /
/// player attachments). Same storage and save rules as <see cref="WorldData"/>: it belongs to the world (a player has
/// separate data in each world), lives in the world's sidecar and is written with every world save.
/// </summary>
/// <remarks>Tick thread, from mod code. The player does not need to be online. <see cref="EntityData"/> on a player
/// entity uses this store (by the player's Steam id). A late call (the calling mod has unloaded: its thread, timer or an
/// await that resumed after the unload) reads, writes and deletes nothing and does not throw: each member says what it
/// answers. Code Kiln still runs for the mod while it unloads saves, removes and reads, as with <see cref="WorldData"/>.
/// Since 1.0.</remarks>
/// <example><code>
/// public sealed class Stats { public int Visits { get; set; } }
///
/// // Tick thread. The object is saved with the world: change it, and the next save writes it.
/// var stats = PlayerData.Get&lt;Stats&gt;(player.SteamId, "stats");
/// stats.Visits++;
/// </code></example>
public static class PlayerData
{
    /// <summary>The object stored under <paramref name="key"/> for the player, created with <c>new T()</c> if there is none.</summary>
    /// <remarks>A late call (the calling mod has unloaded: its thread, timer or await) returns a new <c>new T()</c> that is
    /// not stored. Since 1.0.</remarks>
    /// <exception cref="ArgumentException">The Steam id is 0, or the key is empty or longer than 200 characters.</exception>
    /// <exception cref="InvalidDataException">The stored JSON does not read as <typeparamref name="T"/> (it is kept).</exception>
    [RequiresCapability("kiln.saves")]
    [TickThreadOnly]
    public static T Get<T>(ulong steamId, string key) where T : class, new()
    {
        if (Bundle(steamId, "PlayerData.Get") is not (var store, var mod, var b)) return new T();
        return store.GetValue<T>(b.Keys, mod, b.Scope, WorldStore.CheckKey(key));
    }

    /// <summary>Reads the object stored under <paramref name="key"/> for the player without creating one.</summary>
    /// <returns>True when the key holds a value; <paramref name="value"/> is then the live object. False when there is none,
    /// and for a late call (the calling mod has unloaded: its thread, timer or await; since 1.0).</returns>
    /// <exception cref="ArgumentException">The Steam id is 0, or the key is empty or longer than 200 characters.</exception>
    [RequiresCapability("kiln.saves")]
    [TickThreadOnly]
    public static bool TryGet<T>(ulong steamId, string key, [NotNullWhen(true)] out T? value) where T : class
    {
        value = null;
        if (Bundle(steamId, "PlayerData.TryGet") is not (var store, var mod, var b)) return false;
        if (!b.Keys.TryGetValue(WorldStore.CheckKey(key), out var s) || (s.Value == null && s.Json is null or "null")) return false;
        value = store.GetOrCreate<T>(s, mod, b.Scope, key, create: false);
        return true;
    }

    /// <summary>Stores <paramref name="value"/> for the player under <paramref name="key"/> (replacing what was there). A
    /// late call (the calling mod has unloaded: its thread, timer or await) stores nothing (since 1.0).</summary>
    /// <exception cref="ArgumentNullException"><paramref name="value"/> is null.</exception>
    /// <exception cref="ArgumentException">The Steam id is 0, or the key is empty or longer than 200 characters.</exception>
    [RequiresCapability("kiln.saves")]
    [TickThreadOnly]
    public static void Set<T>(ulong steamId, string key, T value) where T : class
    {
        ArgumentNullException.ThrowIfNull(value);
        if (Bundle(steamId, "PlayerData.Set", writes: true) is not (var store, var mod, var b)) return;
        store.Put(b.Keys, mod, b.Scope, WorldStore.CheckKey(key), value, typeof(T), "PlayerData.Set");
    }

    /// <summary>Removes the player's key (from the next save on).</summary>
    /// <returns>True when the key existed. False for a late call (the calling mod has unloaded: its thread, timer or await),
    /// which removes nothing (since 1.0).</returns>
    [RequiresCapability("kiln.saves")]
    [TickThreadOnly]
    public static bool Remove(ulong steamId, string key) =>
        Bundle(steamId, "PlayerData.Remove") is (var store, var mod, var b) && store.Drop(b.Keys, mod, WorldStore.CheckKey(key), "PlayerData.Remove");

    /// <summary>Whether the player has a value under <paramref name="key"/>. False for a late call (the calling mod has
    /// unloaded: its thread, timer or await; since 1.0).</summary>
    [RequiresCapability("kiln.saves")]
    [TickThreadOnly]
    public static bool Contains(ulong steamId, string key) =>
        Bundle(steamId, "PlayerData.Contains") is (_, _, var b) && b.Keys.ContainsKey(WorldStore.CheckKey(key));

    /// <summary>The calling mod's keys for the player, a snapshot. Empty for a late call (the calling mod has unloaded: its
    /// thread, timer or await; since 1.0).</summary>
    [RequiresCapability("kiln.saves")]
    [TickThreadOnly]
    public static IReadOnlyList<string> Keys(ulong steamId) =>
        Bundle(steamId, "PlayerData.Keys") is (_, _, var b) ? b.Keys.Keys.ToList() : [];

    /// <summary>Steam ids the calling mod has data for in this world. Empty for a late call (the calling mod has unloaded:
    /// its thread, timer or await; since 1.0).</summary>
    [RequiresCapability("kiln.saves")]
    [TickThreadOnly]
    public static IReadOnlyList<ulong> Players
    {
        get
        {
            if (WorldStore.IsLate("PlayerData.Players", out var caller)) return [];
            if (!SavesRuntime.Ensure()) throw SavesCaps.Off(SavesCaps.Service, "kiln.saves is unavailable");
            var mod = WorldStore.CallerMod("PlayerData.Players", caller);
            SavesRuntime.Store.EnsureOpen();
            var suffix = "/" + mod.Info.Id;
            return SavesRuntime.Store.BundlesWithPrefix("player/")
                .Where(b => b.Scope.EndsWith(suffix, StringComparison.Ordinal) && b.Keys.Count > 0)
                .Select(b => ulong.TryParse(b.Scope.Split('/')[1], out var id) ? id : 0).Where(id => id != 0).Distinct().ToList();
        }
    }

    /// <summary>The calling mod's bundle for the player; null for a late call (<see cref="WorldStore.IsLate"/>, checked
    /// first).</summary>
    internal static (WorldStore store, ModContext mod, WorldStore.Bundle b)? Bundle(ulong steamId, string api, bool writes = false)
    {
        if (WorldStore.IsLate(api, out var caller)) return null;
        if (!SavesRuntime.Ensure()) throw SavesCaps.Off(SavesCaps.Service, "kiln.saves is unavailable");
        if (steamId == 0) throw new ArgumentException("a Steam id is required", nameof(steamId));
        var mod = WorldStore.CallerMod(api, caller);
        var store = SavesRuntime.Store;
        return store.DataBundle($"player/{steamId}/{mod.Info.Id}", mod, writes) is { } b ? (store, mod, b) : null;
    }
}

/// <summary>
/// Data the calling mod attaches to an entity (Forge's capabilities / data attachments). It lives as long as the entity:
/// destroyed entities lose it (checked every second), entities the game saves get it back after a restart, and an object of
/// the world itself gets it back when its area loads again.
/// </summary>
/// <remarks>
/// <para>How it survives a restart: the game renumbers entities on load and keeps no id of its own, so Kiln stores each
/// attachment with the entity's template and position at the save and gives it to the loaded entity of that template
/// at that place (props: within 0.5 m, they come back exactly; creatures and NPCs: within 16 m, nearest unclaimed).
/// Only known, saved templates with CurrentTransform can use that positional identity. Inventory item entities have
/// no world position: their attachments are session-only and are never rebound to another item after a restart.
/// Templates the game never saves (most enemies, the generic loot pickup) are session-only too
/// (<see cref="IsPersistent"/>).</para>
/// <para>A saved attachment has no time limit: it goes when its entity is destroyed, when something new is made on its
/// exact place after three sessions without its entity, when an admin discards it, or, past 10,000 waiting attachments of
/// one mod, the ones that waited longest.</para>
/// <para>Player entities (ids 1..1023) map to <see cref="PlayerData"/> under the player's Steam id: the data follows the
/// player, not the slot.</para>
/// <para>Tick thread, from mod code. Needs kiln.spawn for entity lookups (<see cref="Available"/>), except for a player:
/// any other entity throws <see cref="KilnUnavailableException"/> naming <c>kiln.spawn</c> without it (a
/// <see cref="NotSupportedException"/>, as before), which is why the members are not marked with it.</para>
/// <para>A late call (the calling mod has unloaded: its thread, timer or an await that resumed after the unload) reads,
/// writes and deletes nothing and does not throw: each member says what it answers. Code Kiln still runs for the mod while
/// it unloads saves, removes (<see cref="Remove"/>, <see cref="Clear"/>) and reads, as with <see cref="WorldData"/>.
/// Since 1.0.</para>
/// </remarks>
public static class EntityData
{
    /// <summary>True when kiln.saves and kiln.spawn are both available: every entity's data works. A player's data needs
    /// only kiln.saves (<see cref="Saves.Available"/>).</summary>
    public static bool Available => Saves.Available && SpawnLink.Available;

    /// <summary>The object the calling mod attached to the entity under <paramref name="key"/>, created with <c>new T()</c> if
    /// there is none. For a player entity it is the player's <see cref="PlayerData"/>.</summary>
    /// <remarks>A late call (the calling mod has unloaded: its thread, timer or await) returns a new <c>new T()</c> that is
    /// not attached. Since 1.0.</remarks>
    /// <exception cref="InvalidDataException">The stored JSON does not read as <typeparamref name="T"/> (it is kept).</exception>
    /// <exception cref="KilnUnavailableException">The entity is not a player and kiln.spawn is unavailable.</exception>
    [RequiresCapability("kiln.saves")]
    [TickThreadOnly]
    public static T Get<T>(EntityId entity, string key) where T : class, new()
    {
        if (entity.IsPlayer) return PlayerLate("EntityData.Get") ? new T() : PlayerData.Get<T>(SteamOfEntity(entity), key);
        if (Keys(entity, "EntityData.Get", create: true) is not (var store, var mod, var keys)) return new T();
        return store.GetValue<T>(keys!, mod, "entity/" + mod.Info.Id, WorldStore.CheckKey(key));
    }

    /// <summary>Reads the object the calling mod attached to the entity under <paramref name="key"/> without creating one.</summary>
    /// <returns>True when the key holds a value; <paramref name="value"/> is then the live object. False when there is none,
    /// and for a late call (the calling mod has unloaded: its thread, timer or await; since 1.0).</returns>
    /// <exception cref="KilnUnavailableException">The entity is not a player and kiln.spawn is unavailable.</exception>
    [RequiresCapability("kiln.saves")]
    [TickThreadOnly]
    public static bool TryGet<T>(EntityId entity, string key, [NotNullWhen(true)] out T? value) where T : class
    {
        value = null;
        if (entity.IsPlayer) return !PlayerLate("EntityData.TryGet") && PlayerData.TryGet(SteamOfEntity(entity), key, out value);
        if (Keys(entity, "EntityData.TryGet", create: false) is not (var store, var mod, var keys) || keys == null || !keys.TryGetValue(WorldStore.CheckKey(key), out var s) || (s.Value == null && s.Json is null or "null")) return false;
        value = store.GetOrCreate<T>(s, mod, "entity/" + mod.Info.Id, key, create: false);
        return true;
    }

    /// <summary>Attaches <paramref name="value"/> to the entity under <paramref name="key"/> (replacing what was there). A
    /// late call (the calling mod has unloaded: its thread, timer or await) attaches nothing (since 1.0).</summary>
    /// <exception cref="ArgumentNullException"><paramref name="value"/> is null.</exception>
    /// <exception cref="KilnUnavailableException">The entity is not a player and kiln.spawn is unavailable.</exception>
    [RequiresCapability("kiln.saves")]
    [TickThreadOnly]
    public static void Set<T>(EntityId entity, string key, T value) where T : class
    {
        ArgumentNullException.ThrowIfNull(value);
        if (entity.IsPlayer)
        {
            if (!PlayerLate("EntityData.Set")) PlayerData.Set(SteamOfEntity(entity), key, value);
            return;
        }
        if (Keys(entity, "EntityData.Set", create: true) is not (var store, var mod, var keys)) return;
        store.Put(keys!, mod, "entity/" + mod.Info.Id, WorldStore.CheckKey(key), value, typeof(T), "EntityData.Set");
    }

    /// <summary>Removes the calling mod's key from the entity.</summary>
    /// <returns>True when the key existed. False for a late call (the calling mod has unloaded: its thread, timer or await),
    /// which removes nothing (since 1.0).</returns>
    /// <exception cref="KilnUnavailableException">The entity is not a player and kiln.spawn is unavailable.</exception>
    [RequiresCapability("kiln.saves")]
    [TickThreadOnly]
    public static bool Remove(EntityId entity, string key)
    {
        if (entity.IsPlayer) return !PlayerLate("EntityData.Remove") && PlayerData.Remove(SteamOfEntity(entity), key);
        return Keys(entity, "EntityData.Remove", create: false) is (var store, var mod, { } keys) &&
            store.Drop(keys, mod, WorldStore.CheckKey(key), "EntityData.Remove");
    }

    /// <summary>Whether the calling mod has a value attached to the entity under <paramref name="key"/>. False for a late
    /// call (the calling mod has unloaded: its thread, timer or await; since 1.0).</summary>
    /// <exception cref="KilnUnavailableException">The entity is not a player and kiln.spawn is unavailable.</exception>
    [RequiresCapability("kiln.saves")]
    [TickThreadOnly]
    public static bool Has(EntityId entity, string key)
    {
        if (entity.IsPlayer) return !PlayerLate("EntityData.Has") && PlayerData.Contains(SteamOfEntity(entity), key);
        return Keys(entity, "EntityData.Has", create: false) is (_, _, { } keys) && keys.ContainsKey(WorldStore.CheckKey(key));
    }

    /// <summary>Removes everything the calling mod attached to the entity. A late call (the calling mod has unloaded: its
    /// thread, timer or await) removes nothing and answers false (since 1.0).</summary>
    [RequiresCapability("kiln.saves")]
    [TickThreadOnly]
    public static bool Clear(EntityId entity)
    {
        if (Keys(entity, "EntityData.Clear", create: false) is not (_, var mod, _)) return false;
        // the retired instance deletes its data as Remove does, unless the mod's next load already runs
        if (!mod.Alive && !WorldStore.RetiredMayWrite("EntityData.Clear", mod)) return false;
        return SavesRuntime.Store.Entities.Find(entity)?.ByMod.Remove(mod.Info.Id) == true;
    }

    /// <summary>Whether the entity has a known, saved world template with a position for matching after a restart.
    /// False for inventory item entities: their data is session-only. Data that stays with one item across restarts is
    /// <see cref="InstanceData"/>.</summary>
    public static bool IsPersistent(EntityId entity)
    {
        if (entity.IsPlayer) return true;
        if (!Available) return false;
        var info = SpawnLink.Inspect(entity);
        return info?.Template is { } g && SpawnLink.Template(g).canPersist;
    }

    /// <summary>Live entities the calling mod has attachments on. Empty for a late call (the calling mod has unloaded: its
    /// thread, timer or await; since 1.0).</summary>
    [TickThreadOnly]
    public static IReadOnlyList<EntityId> Entities
    {
        get
        {
            if (Keys(EntityId.None, "EntityData.Entities", create: false) is not (_, var mod, _)) return [];
            return SavesRuntime.Store.Entities.LiveRecs.Where(r => r.ByMod.TryGetValue(mod.Info.Id, out var k) && k.Count > 0)
                .Select(r => new EntityId(r.Entity)).ToList();
        }
    }

    /// <summary>Loaded attachments of the calling mod still waiting for their entity: saved with the world, not matched to a
    /// loaded entity yet, or on a world object whose area has unloaded. This can stay above 0 for good, so don't wait for
    /// it to reach 0. They are kept, and Kiln looks for their entities all session; a world object loads only while a player
    /// is near. Before 0.2.0-dev.29.15 it counted every mod's. 0 for a late call (the calling mod has unloaded: its thread,
    /// timer or await; since 1.0).</summary>
    [TickThreadOnly]
    public static int Waiting
    {
        get
        {
            if (Keys(EntityId.None, "EntityData.Waiting", create: false) is not (var store, var mod, _)) return 0;
            return store.Entities.UnresolvedFor(mod.Info.Id);
        }
    }

    /// <summary>Saved attachments of the calling mod matched to a loaded entity since the world's data was loaded: with
    /// <see cref="Waiting"/>, whether a mod's saved per-entity settings are back (Waiting 0) or some still wait. Since
    /// 0.2.0-dev.29.15. 0 for a late call (the calling mod has unloaded: its thread, timer or await; since 1.0).</summary>
    [TickThreadOnly]
    public static int Matched
    {
        get
        {
            if (Keys(EntityId.None, "EntityData.Matched", create: false) is not (var store, var mod, _)) return 0;
            return store.Entities.MatchedFor(mod.Info.Id);
        }
    }

    // A player entity's late call (logged once): checked before the player's Steam id is looked up, which throws when it is not
    // known (kiln.players unavailable, the player gone), so a late call answers as the docs say and never throws.
    private static bool PlayerLate(string api) => WorldStore.IsLate(api, out _);

    private static ulong SteamOfEntity(EntityId e) => PlayersLink.SteamId(e) is var id and not 0
        ? id
        : throw new InvalidOperationException($"entity {e} is a player slot without a known Steam id (EntityData on players needs kiln.players)");

    /// <summary>The calling mod's keys on the entity (null: none, or <paramref name="e"/> is <see cref="EntityId.None"/>);
    /// null as a whole for a late call (<see cref="WorldStore.IsLate"/>, checked first) or a mod gone meanwhile.</summary>
    private static (WorldStore store, ModContext mod, SortedDictionary<string, WorldStore.Slot>? keys)? Keys(EntityId e, string api, bool create)
    {
        if (WorldStore.IsLate(api, out var caller)) return null;
        if (!SavesRuntime.Ensure()) throw SavesCaps.Off(SavesCaps.Service, "kiln.saves is unavailable");
        var mod = WorldStore.CallerMod(api, caller);
        var store = SavesRuntime.Store;
        store.EnsureOpen();
        if (mod.Alive)
        {
            if (!store.Watch(mod)) return null;  // its objects are frozen when it unloads; a gone mod keeps nothing
            store.JsonFor(mod);
        }
        InstanceCommand.Ensure();  // /instances entities
        if (e.IsNone) return (store, mod, null);
        var rec = create ? store.Entities.Attach(e) : store.Entities.FindOrMatch(e);
        if (rec == null) return (store, mod, null);
        if (!rec.ByMod.TryGetValue(mod.Info.Id, out var keys))
        {
            if (!create) return (store, mod, null);
            rec.ByMod[mod.Info.Id] = keys = new SortedDictionary<string, WorldStore.Slot>(StringComparer.Ordinal);
        }
        return (store, mod, keys);
    }
}
