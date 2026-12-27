// SPDX-License-Identifier: MIT
// Per-character mod data, mirroring what the game does (docs/re/characters.md): a world files what it knows about a
// character under (account, CharacterId) in its known_users, and the character's own progress travels in the character's
// save. So CharacterData is the world's record of a character, and CharacterData.Carried is what goes with the character.
// Transport: CharacterSync.cs. Usage: docs/kiln/services/character-data.md.
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;

namespace Kiln;

/// <summary>Who a character is: the game's CharacterId under the account that plays it. The world's <c>known_users</c>
/// block uses the same pair, up to 10 characters per account.</summary>
/// <param name="Account">The game's account key (<see cref="Player.AccountId"/>).</param>
/// <param name="Id">The game's CharacterId. <see cref="Guid.Empty"/>: the build gave none, so <see cref="IsAccountOnly"/>.</param>
public readonly record struct CharacterKey(ulong Account, Guid Id)
{
    /// <summary>The key of no character (the default value).</summary>
    public static CharacterKey None => default;

    /// <summary>True for <see cref="None"/>: no account and no character id.</summary>
    public bool IsNone => Id == Guid.Empty && Account == 0;

    /// <summary>The game's character id is unknown on this build: this key stands for the account, so every character of
    /// the account shares it (what Kiln did before it knew characters) and nothing travels.</summary>
    public bool IsAccountOnly => Id == Guid.Empty && Account != 0;

    /// <summary>The text used in storage scopes: "&lt;account hex&gt;.&lt;id&gt;".</summary>
    public string Text => Id == Guid.Empty ? $"{Account:x16}.account" : $"{Account:x16}.{Id:N}";

    /// <summary>The character id as text; <c>(no character)</c> for <see cref="None"/> and <c>account &lt;hex&gt;</c> for an account-only key.</summary>
    public override string ToString() => IsNone ? "(no character)" : Id == Guid.Empty ? $"account {Account:x16}" : Id.ToString();

    /// <summary>The person behind a character, as a <see cref="PlayerRef"/> with the character id only: no Steam id (the
    /// key's <see cref="Account"/> is the game's account key, not a Steam id) and no session entity. Call
    /// <see cref="PlayerRef.Resolve"/> for the player in game.</summary>
    public static explicit operator PlayerRef(CharacterKey k) => new(0, k.Id, EntityRef.None);

    /// <summary>Reads <see cref="Text"/> back.</summary>
    public static bool TryParse(string? text, out CharacterKey key)
    {
        key = default;
        if (text is null) return false;
        var dot = text.IndexOf('.');
        if (dot <= 0 || !ulong.TryParse(text.AsSpan(0, dot), System.Globalization.NumberStyles.HexNumber, null, out var account)) return false;
        var rest = text.AsSpan(dot + 1);
        if (rest.SequenceEqual("account")) key = new CharacterKey(account, Guid.Empty);
        else if (Guid.TryParse(rest, out var id)) key = new CharacterKey(account, id);
        else return false;
        return true;
    }
}

/// <summary>Per-character mod data of the calling mod: one world's record of one character (like <see cref="PlayerData"/>,
/// but two characters of one account have separate data). It stays on this world, in the world's sidecar, with every world
/// save. What a character takes along to other worlds goes in <see cref="Carried"/>.</summary>
/// <remarks>
/// <para>Tick thread, from mod code, on the side that runs the world (a dedicated server, a hosting client). Values are live
/// objects, serialized at every world save, as with <see cref="WorldData"/>. Keys belong to the calling mod. The character
/// need not be online when you pass a <see cref="CharacterKey"/>.</para>
/// <para>The native analogue is the world's quest and base state: world knowledge and <c>known_users</c>.</para>
/// <para>A late call (the calling mod has unloaded: its thread, timer or an await that resumed after the unload) reads,
/// writes, moves and deletes nothing and does not throw, here and in <see cref="Carried"/>: each member says what it
/// answers. Code Kiln still runs for the mod while it unloads saves, removes and reads, here and in <see cref="Carried"/>, as
/// with <see cref="WorldData"/>; it moves nothing (<see cref="MigrateFromPlayerData"/>: the value stays where the mod's next
/// load can move it). Since 1.0.</para>
/// </remarks>
public static class CharacterData
{
    internal static string WorldPrefix => ServerCharacters.Enabled ? "server-character/" : "character/";
    internal static string CarriedPrefix => ServerCharacters.Enabled ? "server-carried/" : "carried/";

    /// <summary>The character of a connected player (<see cref="CharacterKey.None"/> when the player is unknown). On a build
    /// without the game's character id it is an account-only key: see <see cref="CharacterKey.IsAccountOnly"/>. Any thread.</summary>
    public static CharacterKey KeyOf(EntityId player) => CharacterStore.KeyOf(player);

    /// <summary>The object stored under <paramref name="key"/> for the character, created with <c>new T()</c> if there is none.
    /// A late call (the calling mod has unloaded: its thread, timer or await; since 1.0) returns a new <c>new T()</c> that is not stored.</summary>
    /// <exception cref="InvalidDataException">The stored JSON does not read as <typeparamref name="T"/> (it is kept).</exception>
    [RequiresCapability("kiln.saves")]
    [TickThreadOnly]
    public static T Get<T>(CharacterKey character, string key) where T : class, new() =>
        CharacterStore.Get<T>(WorldPrefix, character, key, "CharacterData.Get");

    /// <summary><see cref="Get{T}(CharacterKey, string)"/> for a player in game. Throws <see cref="ArgumentException"/> when
    /// the player has no character (no account either).</summary>
    [RequiresCapability("kiln.saves")]
    [TickThreadOnly]
    public static T Get<T>(EntityId player, string key) where T : class, new() => Get<T>(CharacterStore.Need(player), key);

    /// <summary>Reads the object stored under <paramref name="key"/> for the character without creating one.</summary>
    /// <returns>True when the key holds a value; <paramref name="value"/> is then the live object. False when there is none,
    /// and for a late call (the calling mod has unloaded: its thread, timer or await; since 1.0).</returns>
    /// <exception cref="ArgumentException">The character is <see cref="CharacterKey.None"/>, or the key is empty or longer than 200 characters.</exception>
    [RequiresCapability("kiln.saves")]
    [TickThreadOnly]
    public static bool TryGet<T>(CharacterKey character, string key, [NotNullWhen(true)] out T? value) where T : class =>
        CharacterStore.TryGet(WorldPrefix, character, key, "CharacterData.TryGet", out value);

    /// <summary>Stores <paramref name="value"/> for the character under <paramref name="key"/> (replacing what was there). A
    /// late call (the calling mod has unloaded: its thread, timer or await; since 1.0) stores nothing.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="value"/> is null.</exception>
    /// <exception cref="ArgumentException">The character is <see cref="CharacterKey.None"/>, or the key is empty or longer than 200 characters.</exception>
    [RequiresCapability("kiln.saves")]
    [TickThreadOnly]
    public static void Set<T>(CharacterKey character, string key, T value) where T : class =>
        CharacterStore.Set(WorldPrefix, character, key, value, "CharacterData.Set");

    /// <summary>Removes the character's key (from the next save on).</summary>
    /// <returns>True when the key existed. False for a late call (the calling mod has unloaded: its thread, timer or await; since 1.0), which removes nothing.</returns>
    [RequiresCapability("kiln.saves")]
    [TickThreadOnly]
    public static bool Remove(CharacterKey character, string key) => CharacterStore.Remove(WorldPrefix, character, key, "CharacterData.Remove");

    /// <summary>Whether the character has a value under <paramref name="key"/>. False for a late call (the calling mod has unloaded: its thread, timer or await; since 1.0).</summary>
    [RequiresCapability("kiln.saves")]
    [TickThreadOnly]
    public static bool Contains(CharacterKey character, string key) => CharacterStore.Contains(WorldPrefix, character, key, "CharacterData.Contains");

    /// <summary>The calling mod's keys for the character, a snapshot. Empty for a late call (the calling mod has unloaded: its thread, timer or await; since 1.0).</summary>
    [RequiresCapability("kiln.saves")]
    [TickThreadOnly]
    public static IReadOnlyList<string> Keys(CharacterKey character) => CharacterStore.KeysOf(WorldPrefix, character, "CharacterData.Keys");

    /// <summary>Characters the calling mod has data for in this world. Empty for a late call (the calling mod has unloaded: its thread, timer or await; since 1.0).</summary>
    [RequiresCapability("kiln.saves")]
    [TickThreadOnly]
    public static IReadOnlyList<CharacterKey> Characters => CharacterStore.Characters(WorldPrefix, "CharacterData.Characters");

    /// <summary>Moves the calling mod's <see cref="PlayerData"/> entry to this character, once: only when the character has
    /// no such key yet. The first character that asks gets the old account-wide data; nothing is copied, so the data can't
    /// end up on two characters. <paramref name="playerIds"/>: the ids it may be filed under (a Steam id, an account id).
    /// Returns true when something moved. A late call (the calling mod has unloaded: its thread, timer or await; since 1.0) moves nothing and returns
    /// false.</summary>
    [RequiresCapability("kiln.saves")]
    [TickThreadOnly]
    public static bool MigrateFromPlayerData(CharacterKey character, string key, params ulong[] playerIds) =>
        CharacterStore.Migrate(WorldPrefix, character, key, playerIds, "CharacterData.MigrateFromPlayerData");

    /// <summary>The character last played by this Steam or account id in this world, none if unknown. For tools that
    /// only know the player (an admin command on someone offline).</summary>
    public static CharacterKey LastOf(ulong playerId) => CharacterStore.LastOf(playerId);

    /// <summary>What travels with the character: the same API, but a Kiln client keeps a copy next to its character and offers it to
    /// the next server, and the server sends changes back at each world save (the points where the game sends the character
    /// back). Vanilla clients have no copy: for them this data stays on the server, per character, like the rest.</summary>
    /// <remarks>Treat it like the game treats a character save: client-side and editable. Whatever you keep here a player can
    /// change on disk, and a server can refuse imports (<c>kiln/config/characters.json</c>). Validate at
    /// <see cref="CharacterImportedEvent"/>. World progress and anything a server must trust belongs in
    /// <see cref="CharacterData"/>.</remarks>
    public static class Carried
    {
        /// <summary>The object carried by the character under <paramref name="key"/>, created with <c>new T()</c> if there is
        /// none. A late call (the calling mod has unloaded: its thread, timer or await; since 1.0) returns a new <c>new T()</c> that is not stored.</summary>
        /// <exception cref="InvalidDataException">The stored JSON does not read as <typeparamref name="T"/> (it is kept).</exception>
        [TickThreadOnly]
        [RequiresCapability("kiln.saves")]
        public static T Get<T>(CharacterKey character, string key) where T : class, new() =>
            CharacterStore.Get<T>(CarriedPrefix, character, key, "CharacterData.Carried.Get");

        /// <summary><see cref="Get{T}(CharacterKey, string)"/> for a player in game. Throws <see cref="ArgumentException"/> when the
        /// player has no character (no account either).</summary>
        [TickThreadOnly]
        [RequiresCapability("kiln.saves")]
        public static T Get<T>(EntityId player, string key) where T : class, new() => Get<T>(CharacterStore.Need(player), key);

        /// <summary>Reads the object carried by the character under <paramref name="key"/> without creating one.</summary>
        /// <returns>True when the key holds a value; <paramref name="value"/> is then the live object. False when there is none,
        /// and for a late call (the calling mod has unloaded: its thread, timer or await; since 1.0).</returns>
        [TickThreadOnly]
        [RequiresCapability("kiln.saves")]
        public static bool TryGet<T>(CharacterKey character, string key, [NotNullWhen(true)] out T? value) where T : class =>
            CharacterStore.TryGet(CarriedPrefix, character, key, "CharacterData.Carried.TryGet", out value);

        /// <summary>Stores <paramref name="value"/> for the character to carry under <paramref name="key"/> (replacing what was
        /// there). A late call (the calling mod has unloaded: its thread, timer or await; since 1.0) stores nothing.</summary>
        /// <exception cref="ArgumentNullException"><paramref name="value"/> is null.</exception>
        [TickThreadOnly]
        [RequiresCapability("kiln.saves")]
        public static void Set<T>(CharacterKey character, string key, T value) where T : class =>
            CharacterStore.Set(CarriedPrefix, character, key, value, "CharacterData.Carried.Set");

        /// <summary>Removes the carried key (from the next save on).</summary>
        /// <returns>True when the key existed. False for a late call (the calling mod has unloaded: its thread, timer or await; since 1.0), which removes nothing.</returns>
        [TickThreadOnly]
        [RequiresCapability("kiln.saves")]
        public static bool Remove(CharacterKey character, string key) => CharacterStore.Remove(CarriedPrefix, character, key, "CharacterData.Carried.Remove");

        /// <summary>Whether the character carries a value under <paramref name="key"/>. False for a late call (the calling mod has unloaded: its thread, timer or await; since 1.0).</summary>
        [TickThreadOnly]
        [RequiresCapability("kiln.saves")]
        public static bool Contains(CharacterKey character, string key) => CharacterStore.Contains(CarriedPrefix, character, key, "CharacterData.Carried.Contains");

        /// <summary>The calling mod's carried keys for the character, a snapshot. Empty for a late call (the calling mod has unloaded: its thread, timer or await; since 1.0).</summary>
        [TickThreadOnly]
        [RequiresCapability("kiln.saves")]
        public static IReadOnlyList<string> Keys(CharacterKey character) => CharacterStore.KeysOf(CarriedPrefix, character, "CharacterData.Carried.Keys");

        /// <summary>Characters the calling mod has carried data for in this world. Empty for a late call (the calling mod has unloaded: its thread, timer or await; since 1.0).</summary>
        [TickThreadOnly]
        [RequiresCapability("kiln.saves")]
        public static IReadOnlyList<CharacterKey> Characters => CharacterStore.Characters(CarriedPrefix, "CharacterData.Carried.Characters");

        /// <summary>See <see cref="CharacterData.MigrateFromPlayerData"/>.</summary>
        [TickThreadOnly]
        [RequiresCapability("kiln.saves")]
        public static bool MigrateFromPlayerData(CharacterKey character, string key, params ulong[] playerIds) =>
            CharacterStore.Migrate(CarriedPrefix, character, key, playerIds, "CharacterData.Carried.MigrateFromPlayerData");

        /// <summary>The revision of this character's carried data on this server (+1 each time a save finds a change,
        /// and one back when a returning player's copy does not have the last update).</summary>
        public static long Revision(CharacterKey character) => CharacterStore.RevisionOf(character);
    }

    /// <summary>Starts the channel and the session tracking (Kiln.Skills does this at Kiln's first service tick). Idempotent.</summary>
    public static void EnsureStarted() => CharacterSync.EnsureStarted();

    /// <summary>Counters of the transport.</summary>
    public static CharacterSyncStatus Status => CharacterSync.Status;
}

/// <summary>The transport's counters.</summary>
/// <param name="Started">The transport started (<see cref="CharacterData.EnsureStarted"/> ran).</param>
/// <param name="ChannelOpen">The <c>kiln:character</c> channel is open (Kiln.Network is available).</param>
/// <param name="ImportsAllowed">This server takes carried data from clients (<c>importProgress</c> in <c>characters.json</c>).</param>
/// <param name="Sessions">Characters in game that the transport tracks now.</param>
/// <param name="Imports">Offers the server took.</param>
/// <param name="Refused">Offers the server refused: the setting is off, a cap was passed, or a handler canceled the import.</param>
/// <param name="Kept">Mods whose offered data was stored unread because the mod is not loaded here.</param>
/// <param name="Dropped">Offered values left out because they were broken or over a limit.</param>
/// <param name="Updates">Updates made to send a character's changes back to its client.</param>
/// <param name="UpdateBytes">Bytes of JSON values in those updates.</param>
/// <param name="SidecarWrites">Times a client-side sidecar file was written (a hosted game's own player, or an update received).</param>
public sealed record CharacterSyncStatus(bool Started, bool ChannelOpen, bool ImportsAllowed, int Sessions, long Imports, long Refused, long Kept,
    long Dropped, long Updates, long UpdateBytes, long SidecarWrites);

/// <summary>A client offered newer carried data for a character. Tick thread, before anything is applied. Cancel refuses the
/// whole offer (the server keeps its copy and leaves the client's alone). Not raised when the server setting refuses imports.</summary>
public sealed class CharacterImportingEvent(CharacterKey character, EntityId player, long revision, long serverRevision,
    IReadOnlyDictionary<string, IReadOnlyList<string>> mods) : CancelableEvent
{
    /// <summary>The character whose data the client offered.</summary>
    public CharacterKey Character { get; } = character;

    /// <summary>The player, none for a lab peer.</summary>
    public EntityId Player { get; } = player;

    /// <summary>The client's revision and the server's.</summary>
    public long Revision { get; } = revision;

    /// <summary>The revision the server holds for this character.</summary>
    public long ServerRevision { get; } = serverRevision;

    /// <summary>Mod id -> its keys in the offer.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> Mods { get; } = mods;

    /// <summary>Shown in the log and sent to the client.</summary>
    public string Reason { get; set; } = "canceled by a handler";
}

/// <summary>A character's carried data was replaced by what its client offered. Tick thread, the values are in place.
/// Check them here, as the game checks a character at login (the data is client-side and editable). Not cancelable.</summary>
public sealed class CharacterImportedEvent(CharacterKey character, EntityId player, long revision, IReadOnlyList<string> applied, IReadOnlyList<string> kept) : KilnEvent
{
    /// <summary>The character whose carried data was replaced.</summary>
    public CharacterKey Character { get; } = character;

    /// <summary>The player, none for a lab peer.</summary>
    public EntityId Player { get; } = player;

    /// <summary>The revision the server now holds, taken from the client's offer.</summary>
    public long Revision { get; } = revision;

    /// <summary>Mods loaded here whose data came in.</summary>
    public IReadOnlyList<string> Applied { get; } = applied;

    /// <summary>Mods not loaded here: their data is stored and passed on, nothing reads it.</summary>
    public IReadOnlyList<string> Kept { get; } = kept;
}

/// <summary><c>kiln/config/characters.json</c> (server): what a server takes from clients. Unknown keys are ignored; a missing
/// file gives the defaults. Read again whenever a character joins.</summary>
public sealed record CharacterSettings
{
    /// <summary>Take carried progress from clients, and send it back. False keeps this server's progress per character
    /// without changing client progress. Player storage uses the independent <see cref="Storage"/> setting.</summary>
    public bool ImportProgress { get; init; } = true;

    /// <summary>Player storage trust, independent of imported progress.</summary>
    public PlayerStorageSettings Storage { get; init; } = new();

    /// <summary>The largest offer, in bytes of JSON values.</summary>
    public int MaxImportBytes { get; init; } = 200 * 1024;

    /// <summary>The largest single value.</summary>
    public int MaxValueBytes { get; init; } = 64 * 1024;

    /// <summary>Most keys in an offer.</summary>
    public int MaxKeys { get; init; } = 256;

    /// <summary>Characters one account may bring to this world. The game's own <c>known_users</c> keeps 10.</summary>
    public int MaxCharactersPerAccount { get; init; } = 32;

    internal static CharacterSettings Load()
    {
        var path = Path.Combine(KilnPaths.Config, "characters.json");
        try
        {
            if (!File.Exists(path)) return new CharacterSettings();
            return JsonSerializer.Deserialize<CharacterSettings>(File.ReadAllBytes(path), new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                ReadCommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
            }) ?? new CharacterSettings();
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            SavesRuntime.Log(LogLevel.Warn, $"Kiln.Saves: {path}: {e.Message}; imports stay refused until it is fixed");
            return new CharacterSettings { ImportProgress = false, Storage = new PlayerStorageSettings { TrustClient = false } };
        }
    }
}

/// <summary>Per-server player storage settings in <c>characters.json</c>.</summary>
public sealed class PlayerStorageSettings
{
    /// <summary>Creates the default settings: storage travels with the character.</summary>
    public PlayerStorageSettings() { }

    /// <summary>Accept the character's carried storage copy and send committed storage back. Defaults to true:
    /// storage is editable like the character file. False keeps this server's own copy and leaves the client's alone.</summary>
    public bool TrustClient { get; init; } = true;
}

/// <summary>The store's side of <see cref="CharacterData"/>: scopes "character/&lt;key&gt;/&lt;mod&gt;" and
/// "carried/&lt;key&gt;/&lt;mod&gt;" in the world's sidecar, the migration, and the raw access the transport uses.</summary>
internal static class CharacterStore
{
    private const string OwnMod = "kiln-saves";
    private static string MetaPrefix => ServerCharacters.Enabled ? "server-carried-meta/" : "carried-meta/";
    private static string LastKey => ServerCharacters.Enabled ? "lastServerCharacter" : "lastCharacter";
    private static bool _accountOnlyWarned;

    internal static CharacterKey KeyOf(EntityId player)
    {
        if (player.IsNone || !Players.Available) return default;
        return Players.Find(player) is { } p ? KeyOf(p) : default;
    }

    internal static CharacterKey KeyOf(Player p)
    {
        var id = PlayerCharacters.IdOf(p);
        if (id != Guid.Empty) return new CharacterKey(PlayerCharacters.AccountOf(p), id);
        var fallback = LegacyIds(p).FirstOrDefault();
        if (fallback == 0) return default;
        if (!_accountOnlyWarned)
        {
            _accountOnlyWarned = true;
            SavesRuntime.Log(LogLevel.Warn, $"Kiln.Saves: {p.Name} has no character id on this build: characters of one account share their data here, and nothing travels");
        }
        return new CharacterKey(fallback, Guid.Empty);
    }

    internal static CharacterKey Need(EntityId player)
    {
        var k = KeyOf(player);
        return k.IsNone ? throw new ArgumentException($"entity {player} is not a player with a known character", nameof(player)) : k;
    }

    /// <summary>The save keys a player's account-wide data may be under, as Kiln's services chose them before characters:
    /// the Steam id, the game's account id, the host key.</summary>
    internal static IReadOnlyList<ulong> LegacyIds(Player p)
    {
        var list = new List<ulong>(3);
        if (p.SteamId != 0) list.Add(p.SteamId);
        if (p.AccountId != 0) list.Add(p.AccountId);
        if (Client.Available && Client.IsHosting && p.Slot == 0) list.Add(HostKey);
        return list;
    }

    /// <summary>What Kiln.Skills and Kiln.Quests filed a local game's host under when the game gave no id.</summary>
    internal const ulong HostKey = 1;

    private static WorldStore Store(string api)
    {
        if (!SavesRuntime.Ensure()) throw SavesCaps.Off(SavesCaps.Service, "kiln.saves is unavailable");
        return SavesRuntime.Store;
    }

    private static string Scope(string prefix, CharacterKey c, string mod) => $"{prefix}{ServerCharacters.DataKey(c).Text}/{mod}";

    private static void CheckCharacter(CharacterKey c)
    {
        if (c.IsNone) throw new ArgumentException("no character", nameof(c));
    }

    /// <summary>The calling mod's bundle for the character; null for a late call (<see cref="WorldStore.IsLate"/>, checked
    /// first: nothing starts, nothing is made) or a mod gone meanwhile.</summary>
    private static (WorldStore store, ModContext mod, WorldStore.Bundle b)? Bundle(string prefix, CharacterKey c, string api, bool writes = false)
    {
        if (WorldStore.IsLate(api, out var caller)) return null;
        var store = Store(api);
        var mod = WorldStore.CallerMod(api, caller);
        CheckCharacter(c);
        if (prefix == CharacterData.CarriedPrefix) CharacterSync.EnsureStarted();  // a mod's carried data travels, whichever service started first
        return store.DataBundle(Scope(prefix, c, mod.Info.Id), mod, writes) is { } b ? (store, mod, b) : null;
    }

    internal static T Get<T>(string prefix, CharacterKey c, string key, string api) where T : class, new()
    {
        if (Bundle(prefix, c, api) is not (var store, var mod, var b)) return new T();
        return store.GetValue<T>(b.Keys, mod, b.Scope, CheckModKey(key));
    }

    internal static bool TryGet<T>(string prefix, CharacterKey c, string key, string api, [NotNullWhen(true)] out T? value) where T : class
    {
        value = null;
        if (Bundle(prefix, c, api) is not (var store, var mod, var b)) return false;
        if (!b.Keys.TryGetValue(CheckModKey(key), out var s) || (s.Value == null && s.Json is null or "null")) return false;
        value = store.GetOrCreate<T>(s, mod, b.Scope, key, create: false);
        return true;
    }

    internal static void Set<T>(string prefix, CharacterKey c, string key, T value, string api) where T : class
    {
        ArgumentNullException.ThrowIfNull(value);
        if (Bundle(prefix, c, api, writes: true) is not (var store, var mod, var b)) return;
        store.Put(b.Keys, mod, b.Scope, CheckModKey(key), value, typeof(T), api);
    }

    internal static bool Remove(string prefix, CharacterKey c, string key, string api)
    {
        if (Bundle(prefix, c, api) is not (var store, var mod, var b)) return false;
        CheckModKey(key);
        return store.Drop(b.Keys, mod, key, api);
    }

    internal static bool Contains(string prefix, CharacterKey c, string key, string api) =>
        Bundle(prefix, c, api) is (_, _, var b) && b.Keys.ContainsKey(CheckModKey(key));

    internal static IReadOnlyList<string> KeysOf(string prefix, CharacterKey c, string api) =>
        Bundle(prefix, c, api) is (_, _, var b) ? b.Keys.Keys.Where(k => Array.IndexOf(ReservedKeys, k) < 0).ToList() : [];

    internal static IReadOnlyList<CharacterKey> Characters(string prefix, string api)
    {
        if (WorldStore.IsLate(api, out var caller)) return [];
        var store = Store(api);
        var mod = WorldStore.CallerMod(api, caller);
        store.EnsureOpen();
        var suffix = "/" + mod.Info.Id;
        var list = new List<CharacterKey>();
        foreach (var b in store.BundlesWithPrefix(prefix))
            if (b.Scope.EndsWith(suffix, StringComparison.Ordinal) && b.Keys.Keys.Any(k => Array.IndexOf(ReservedKeys, k) < 0) && CharacterKey.TryParse(b.Scope.Split('/')[1], out var k)) list.Add(k);
        return list;
    }

    internal static bool Migrate(string prefix, CharacterKey c, string key, IReadOnlyList<ulong> ids, string api)
    {
        if (Bundle(prefix, c, api) is not (var store, var mod, var b)) return false;
        CheckModKey(key);
        // the retired instance gets the checks, then nothing: the legacy value stays where the next load can move it
        if (ModContext.LateCall(api, mod)) return false;
        // A first visit with a server character must not claim a personal character's legacy values.
        if (ServerCharacters.Enabled) return false;
        if (b.Keys.TryGetValue(key, out var have) && (have.Value != null || have.Json != null)) return false;
        foreach (var id in ids)
        {
            if (id == 0) continue;
            var old = store.FindBundle($"player/{id}/{mod.Info.Id}");
            if (old is null || !old.Keys.Remove(key, out var slot)) continue;
            b.Keys[key] = slot;
            SavesRuntime.Log(LogLevel.Info, $"Kiln.Saves: {mod.Info.Id} key '{key}': the account-wide data of {id} now belongs to character {c} (migrated once; other characters of the account start without it)");
            return true;
        }
        return false;
    }

    // ---- the transport's raw access (tick thread, no mod context needed) ----

    internal static long RevisionOf(CharacterKey c) => Meta(c, "revision");

    internal static void SetRevision(CharacterKey c, long revision) => SetMeta(c, "revision", revision);

    /// <summary>The revision of the last update this world sent to the character's copy (0: none): a later join's offer is
    /// compared with it, for kiln.log.</summary>
    internal static long SentOf(CharacterKey c) => Meta(c, "sent");

    internal static void SetSent(CharacterKey c, long revision) => SetMeta(c, "sent", revision);

    /// <summary>The revision of the last update sent to a player's game, when it carried storage (0: none, or that update did
    /// not): the next join looks for it in their copy, and it goes on counting only if it is there.</summary>
    internal static long LeftOf(CharacterKey c) => Meta(c, "left");

    internal static void SetLeft(CharacterKey c, long revision)
    {
        if (LeftOf(c) != revision) SetMeta(c, "left", revision);
    }

    /// <summary>The last storage pair this world sent to the character's copy (<see cref="PlayerStorageDocument.PairId(long, long, string)"/>, 0: none).</summary>
    internal static long StorageSentOf(CharacterKey c) => Meta(c, "storageSent");

    internal static void SetStorageSent(CharacterKey c, long pair) => SetMeta(c, "storageSent", pair);

    /// <summary>The storage revision of a player's own copy that is left as it is, since it holds what this server has not
    /// had (0: none). Kept over visits and restarts: this server's numbers can pass it.</summary>
    internal static long KeptOf(CharacterKey c) => Meta(c, "kept");

    internal static void SetKept(CharacterKey c, long revision)
    {
        if (KeptOf(c) != revision) SetMeta(c, "kept", revision);
    }

    private static long Meta(CharacterKey c, string name)
    {
        var store = Store("CharacterData.Carried.Revision");
        store.EnsureOpen();
        return store.FindBundle(Scope(MetaPrefix, c, OwnMod))?.Keys.GetValueOrDefault(name)?.Json is { } j && long.TryParse(j, out var v) ? v : 0;
    }

    private static void SetMeta(CharacterKey c, string name, long value)
    {
        var store = SavesRuntime.Store;
        store.EnsureOpen();
        var b = store.GetBundleRaw(Scope(MetaPrefix, c, OwnMod), OwnMod);
        if (!b.Keys.TryGetValue(name, out var s)) b.Keys[name] = s = new WorldStore.Slot();
        s.Json = value.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>mod -> key -> JSON of everything the character carries, as of now (live objects are serialized).</summary>
    internal static Dictionary<string, Dictionary<string, string>> Snapshot(CharacterKey c)
    {
        var store = SavesRuntime.Store;
        store.EnsureOpen();
        var prefix = Scope(CharacterData.CarriedPrefix, c, "");
        var all = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        foreach (var b in store.BundlesWithPrefix(prefix))
        {
            Dictionary<string, string>? map = null;
            foreach (var (k, s) in b.Keys)
            {
                var json = store.JsonOf(b, s, k);
                if (json is null) continue;
                (map ??= all[b.Mod] = new Dictionary<string, string>(StringComparer.Ordinal))[k] = json;
            }
        }
        return all;
    }

    /// <summary>One carried value of Kiln's own, as stored; null: none.</summary>
    internal static string? CarriedJson(CharacterKey c, string mod, string key)
    {
        var store = SavesRuntime.Store;
        store.EnsureOpen();
        return store.FindBundle(Scope(CharacterData.CarriedPrefix, c, mod))?.Keys.GetValueOrDefault(key)?.Json;
    }

    /// <summary>Replaces what the character carries (live objects a service holds are detached: it asks again).</summary>
    internal static void Replace(CharacterKey c, IReadOnlyDictionary<string, Dictionary<string, string>> mods)
    {
        var store = SavesRuntime.Store;
        store.EnsureOpen();
        var prefix = Scope(CharacterData.CarriedPrefix, c, "");
        foreach (var b in store.BundlesWithPrefix(prefix).ToArray()) b.Keys.Clear();
        Merge(c, mods);
    }

    internal static void Merge(CharacterKey c, IReadOnlyDictionary<string, Dictionary<string, string>> mods)
    {
        var store = SavesRuntime.Store;
        var prefix = Scope(CharacterData.CarriedPrefix, c, "");
        foreach (var (mod, keys) in mods)
        {
            var b = store.GetBundleRaw(prefix + mod, mod);
            foreach (var (k, json) in keys) b.Keys[k] = new WorldStore.Slot { Json = json };
        }
    }

    // A carried ModValue has two copies. The character scope holds its authoritative ledger.
    // Its carried projection can contain unverified client values or be one world save behind.
    internal const string ValueAuthority = "mod-values.carried-authority.v1";
    internal const string ValueProjection = "mod-values.carried.v1";

    internal static Dictionary<string, Dictionary<string, string>> CaptureServerCarried(CharacterKey key)
    {
        var carried = Snapshot(key);
        foreach (var (owner, keys) in carried.ToArray())
        {
            keys.Remove(ValueProjection);
            if (keys.Count == 0) carried.Remove(owner);
        }
        var store = SavesRuntime.Store;
        foreach (var b in store.BundlesWithPrefix(Scope(CharacterData.WorldPrefix, key, "")))
        {
            if (!b.Keys.TryGetValue(ValueAuthority, out var slot) || store.JsonOf(b, slot, ValueAuthority) is not { } json) continue;
            if (!carried.TryGetValue(b.Mod, out var keys)) carried[b.Mod] = keys = new(StringComparer.Ordinal);
            keys[ValueProjection] = json;
        }
        return carried;
    }

    internal static void ReplaceServerCarried(CharacterKey key, IReadOnlyDictionary<string, Dictionary<string, string>> mods)
    {
        Replace(key, mods);
        var store = SavesRuntime.Store;
        var prefix = Scope(CharacterData.WorldPrefix, key, "");
        foreach (var b in store.BundlesWithPrefix(prefix)) b.Keys.Remove(ValueAuthority);
        // This method accepts only server-defined profile values, never an incoming sidecar.
        foreach (var (mod, keys) in mods)
            if (keys.TryGetValue(ValueProjection, out var json))
                store.GetBundleRaw(prefix + mod, mod).Keys[ValueAuthority] = new WorldStore.Slot { Json = json };
        SetRevision(key, 0);
    }

    internal static void ClearServerData(CharacterKey key)
    {
        if (!ServerCharacters.Enabled) return;
        var store = SavesRuntime.Store;
        foreach (var prefix in new[] { CharacterData.WorldPrefix, CharacterData.CarriedPrefix, MetaPrefix })
            foreach (var bundle in store.BundlesWithPrefix(Scope(prefix, key, "")).ToArray()) bundle.Keys.Clear();
        store.Storage.ResetServerCharacter(key);
        store.Instances.EnterServerCharacter(key, null);
    }

    /// <summary>How many characters of this account carry data in this world (the import cap).</summary>
    internal static int CharactersOfAccount(ulong account)
    {
        var store = SavesRuntime.Store;
        store.EnsureOpen();
        var prefix = $"{CharacterData.CarriedPrefix}{account:x16}.";
        return store.BundlesWithPrefix(prefix).Select(b => b.Scope.Split('/')[1]).Distinct(StringComparer.Ordinal).Count();
    }

    internal static void RememberLast(CharacterKey c, IEnumerable<ulong> playerIds)
    {
        var store = SavesRuntime.Store;
        store.EnsureOpen();
        foreach (var id in playerIds)
        {
            if (id == 0) continue;
            var b = store.GetBundleRaw($"player/{id}/{OwnMod}", OwnMod);
            if (!b.Keys.TryGetValue(LastKey, out var s)) b.Keys[LastKey] = s = new WorldStore.Slot();
            s.Json = JsonSerializer.Serialize(c.Text);
        }
    }

    // ---- explicit-owner records (Kiln.ModValues, chapter 05b section 2) ----
    // Kiln.ModValues keeps its ledger in the owning mod's namespace although Kiln's own code writes it (a central
    // receiver must never put every ledger under one mod, nor take a mod id from a client). These take the validated
    // owner namespace instead of the calling ModContext, and keep values as JSON (no live object a Replace detaches).

    /// <summary>The open world's id for owned records; empty while no world's mod data is read. A new world that has not
    /// been saved yet has a provisional id for the session (its records are in memory and go to disk with the first save,
    /// which gives the real id: revisions then name the real world, and a compare-and-set made against the provisional
    /// one is refused once as stale).</summary>
    internal static Guid OwnedWorld
    {
        get
        {
            if (!SavesRuntime.Ensure() || SavesRuntime.Store.LoadDeferred) return Guid.Empty;
            return Guid.TryParse(SavesRuntime.Store.WorldId, out var g) ? g : SavesRuntime.Store.ProvisionalWorld;
        }
    }

    /// <summary>Keys of CharacterData that belong to Kiln.ModValues' records: mods' own CharacterData calls neither see
    /// nor touch them.</summary>
    internal static readonly string[] ReservedKeys = ["mod-values.world.v1", ValueAuthority, ValueProjection];

    /// <summary>A key a mod passes to CharacterData: <see cref="WorldStore.CheckKey"/>, and not one of the reserved keys.</summary>
    internal static string CheckModKey(string key)
    {
        WorldStore.CheckKey(key);
        if (Array.IndexOf(ReservedKeys, key) >= 0) throw new ArgumentException($"\"{key}\" is reserved for Kiln.ModValues (use ModValues)", nameof(key));
        return key;
    }

    internal static string? ReadOwned(string prefix, CharacterKey c, string owner, string key)
    {
        CheckCharacter(c);
        var store = Store("ModValues");
        store.EnsureOpen();
        var b = store.FindBundle(Scope(prefix, c, owner));
        return b is not null && b.Keys.TryGetValue(key, out var s) ? store.JsonOf(b, s, key) : null;
    }

    internal static void WriteOwned(string prefix, CharacterKey c, string owner, string key, string json)
    {
        CheckCharacter(c);
        ArgumentNullException.ThrowIfNull(json);
        var store = Store("ModValues");
        if (prefix == CharacterData.CarriedPrefix) CharacterSync.EnsureStarted();
        store.GetBundleRaw(Scope(prefix, c, owner), owner).Keys[WorldStore.CheckKey(key)] = new WorldStore.Slot { Json = json };
    }

    /// <summary>Every (character, owner) whose bundle under <paramref name="prefix"/> holds <paramref name="key"/>.</summary>
    internal static IReadOnlyList<(CharacterKey Character, string Owner)> FindOwned(string prefix, string key)
    {
        var store = Store("ModValues");
        store.EnsureOpen();
        var list = new List<(CharacterKey, string)>();
        foreach (var b in store.BundlesWithPrefix(prefix))
        {
            if (!b.Keys.ContainsKey(key)) continue;
            var parts = b.Scope.Split('/');
            if (parts.Length == 3 && CharacterKey.TryParse(parts[1], out var k)) list.Add((k, parts[2]));
        }
        return list;
    }

    internal static CharacterKey LastOf(ulong playerId)
    {
        if (playerId == 0 || !SavesRuntime.Ensure()) return default;
        var store = SavesRuntime.Store;
        store.EnsureOpen();
        var json = store.FindBundle($"player/{playerId}/{OwnMod}")?.Keys.GetValueOrDefault(LastKey)?.Json;
        if (json is null) return default;
        try
        {
            return CharacterKey.TryParse(JsonSerializer.Deserialize<string>(json), out var k) ? k : default;
        }
        catch (JsonException)
        {
            return default;
        }
    }
}
