// SPDX-License-Identifier: MIT
using System.Text.Json;

namespace Kiln;

/// <summary>Whether this dedicated server requested and activated server characters.</summary>
/// <param name="Requested">The setting requested server characters, or the settings file could not be read safely.</param>
/// <param name="Enabled">The complete transport and profile service are active.</param>
/// <param name="Reason">When unavailable, the setting, missing gate or other reason.</param>
public sealed record ServerCharactersStatus(bool Requested, bool Enabled, string? Reason);

/// <summary>A server character's most recent durable save.</summary>
/// <param name="Key">Account and character that last played this save.</param>
/// <param name="Name">Player name from login.</param>
/// <param name="Profile">Profile used at creation.</param>
/// <param name="Revision">Revision used at creation.</param>
/// <param name="Created">Creation time in UTC.</param>
/// <param name="LastSaved">Last successful server save in UTC.</param>
/// <param name="PlaySeconds">Whole seconds played here.</param>
/// <param name="Level">Level when known.</param>
/// <param name="Pending">A reset or recreation is scheduled for next join.</param>
public sealed record ServerCharacterInfo(CharacterKey Key, string Name, string Profile, int Revision,
    DateTimeOffset Created, DateTimeOffset LastSaved, long PlaySeconds, int? Level, bool Pending)
{
    /// <summary>Player label, falling back to the character key.</summary>
    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? Key.Text : Name;
}

/// <summary>The server's saved character for a connected player.</summary>
/// <param name="Player">This connection.</param>
/// <param name="Info">Saved information. Does not include the player's local file.</param>
public sealed record ServerCharacter(Player Player, ServerCharacterInfo Info)
{
    /// <summary>Player label for an admin display.</summary>
    public string DisplayName => Info.DisplayName;
}

/// <summary>An immediate result or durable request for the next join. Pending requests have no applied parts yet.</summary>
/// <param name="Ok">The change succeeded or was scheduled successfully.</param>
/// <param name="Pending">True until the next join can build a new character before the game reads it.</param>
/// <param name="Parts">Results of rules evaluated now.</param>
/// <param name="Reason">Why the request failed. Null on success, including a scheduled request.</param>
public sealed record ServerCharacterResult(bool Ok, bool Pending, IReadOnlyList<CharacterPartResult> Parts, string? Reason = null) : IKilnResult;

/// <summary>Choose a profile or change its rules during login. This can run before the client uploads its save.
/// A canceled login can end without a matching <see cref="ServerCharacterCreatedEvent"/>.</summary>
[ServerOnly]
public sealed class ServerCharacterCreatingEvent : KilnEvent
{
    internal ServerCharacterCreatingEvent(CharacterKey key, string name, Player? player, CharacterProfile profile) =>
        (Key, Name, Player, Profile) = (key, name, player, profile);

    /// <summary>Identity supplied by the dedicated server.</summary>
    public CharacterKey Key { get; }
    /// <summary>The player's login name.</summary>
    public string Name { get; }
    /// <summary>The joining connection if already in the roster. Use Key for early logins.</summary>
    public Player? Player { get; }
    /// <summary>The proposed profile. Changes are validated before creation.</summary>
    public CharacterProfile Profile { get; set; }
}

/// <summary>A profile has been applied and the new server character was stored.</summary>
[ServerOnly]
public sealed class ServerCharacterCreatedEvent : KilnEvent
{
    internal ServerCharacterCreatedEvent(ServerCharacterInfo info, IReadOnlyList<CharacterPartResult> parts) => (Info, Parts) = (info, parts);
    /// <summary>The new record.</summary>
    public ServerCharacterInfo Info { get; }
    /// <summary>The rules that were applied.</summary>
    public IReadOnlyList<CharacterPartResult> Parts { get; }
}

/// <summary>The dedicated server has stored a character snapshot from a world or leave save.</summary>
[ServerOnly]
public sealed class ServerCharacterSavedEvent : KilnEvent
{
    internal ServerCharacterSavedEvent(ServerCharacterInfo info, bool final) => (Info, Final) = (info, final);
    /// <summary>The updated record.</summary>
    public ServerCharacterInfo Info { get; }
    /// <summary>True for the final save requested on leave.</summary>
    public bool Final { get; }
}

internal static class ServerCharacterStartup
{
    static ServerCharacterStartup() => ServerCharacters.Start();
}

/// <summary>Dedicated-server characters. Disabled by default. The game receives the server save when the player joins
/// and the client receives its own original upload on each return, including leave.</summary>
public static class ServerCharacters
{
    private static string OptionsPath => Path.Combine(KilnPaths.Config, "server-characters.json");
    private static ServerCharacterOptions _options = new();
    private static volatile ServerCharactersStatus _status = new(false, false, "Server characters are disabled.");
    private static ServerCharacterManager? _manager;

    /// <summary>True when this dedicated server has enabled all required hooks.</summary>
    public static bool Enabled => _status.Enabled;
    /// <summary>The current configuration and transport verdict.</summary>
    public static ServerCharactersStatus Status => _status;

    internal static string ReadOptionsJson()
    {
        try { return File.ReadAllText(OptionsPath); }
        catch (FileNotFoundException) { return JsonSerializer.Serialize(new ServerCharacterOptions(), CharacterProfiles.Json); }
        catch (DirectoryNotFoundException) { return JsonSerializer.Serialize(new ServerCharacterOptions(), CharacterProfiles.Json); }
    }

    internal static void SaveOptionsJson(string json)
    {
        var parsed = ServerCharacterOptions.Parse(json);
        Directory.CreateDirectory(KilnPaths.Config);
        WorldStore.WriteAtomic(OptionsPath, JsonSerializer.SerializeToUtf8Bytes(parsed, CharacterProfiles.Json));
    }

    internal static void Start()
    {
        if (Mods.Side != ModSide.Server) return;
        try
        {
            var options = ServerCharacterOptions.AtStartup(ReadOptionsJson());
            if (!options.Enabled) return;
            _options = options;
            if (!SavesRuntime.Ensure()) throw new NotSupportedException("kiln.saves is unavailable.");
            if (ServerCharacterParts.Codec is null) throw new NotSupportedException("The server character codec is unavailable.");
            ServerCharacterCodec.PrepareJournal();
            if (ServerCharacterNative.Enable(Swap, Save) is { } reason) throw new NotSupportedException(reason);
            _status = new(true, true, null);
            CharacterSync.EnsureStarted();
            Events.On<WorldLoadedEvent>(e =>
            {
                if (e.NewWorld && SavesRuntime.Store.Root is null) _ = Saves.Request();
            });
            SavesRuntime.Log(LogLevel.Info, $"server-characters: enabled, profile {options.Profile.Default}, mode {options.Mode}, key {options.Key}");
        }
        catch (Exception e)
        {
            _status = new(true, false, e.Message);
            SavesRuntime.Log(LogLevel.Error, $"server-characters: refused ({OptionsPath}): {e.Message}");
            // Refuse both kinds of connection. Kiln clients can reach the handshake before the
            // ordinary player-login event. A verified transport can also stop malformed settings
            // at upload, before the game has parsed any local state.
            const string refusal = "Server characters are unavailable. Ask the admin to check kiln.log.";
            Events.On<NetClientHandshakeEvent>(login =>
            {
                login.Reason = refusal;
                login.Refuse = true;
                login.Cancel();
            }, EventPriority.Highest);
            Events.On<PlayerLoginEvent>(login =>
            {
                login.Reason = refusal;
                login.Cancel();
            }, EventPriority.Highest);
            Events.On<NetVanillaClientEvent>(login => login.Kick = true, EventPriority.Lowest);
            if (ServerCharacterNative.UnavailableReason == null && !ServerCharacterNative.Enabled)
                _ = ServerCharacterNative.Enable(Swap, Save); // Manager() rejects while disabled.
        }
    }

    internal static bool ByAccount => Enabled && _options.Key == "account";

    internal static CharacterKey DataKey(CharacterKey key) =>
        ByAccount ? new CharacterKey(key.Account, Guid.Empty) : key;

    private static ServerCharacterManager Manager()
    {
        Game.AssertTickThread();
        if (!Enabled) throw new NotSupportedException(Status.Reason);
        var world = SavesRuntime.Store;
        world.EnsureOpen();
        if (world.LoadDeferred || world.Root is not { } root)
            throw new InvalidOperationException("World save not ready. Wait for the first world save before joining.");
        if (_manager?.Root != root) _manager = new(root, _options);
        return _manager;
    }

    // Players.Connected is the previous scan. An upload can precede that scan or arrive during
    // the removal step. Consult the live records before treating a session as gone.
    private static Player? Connection(uint handle, ulong account, string name)
    {
        if (!Players.Available) return null;
        var known = Players.Connected.FirstOrDefault(p => p.Handle == handle && p.AccountId == account);
        if (known != null || Players.Diagnostics.Status is not { Records: true } status) return known;
        for (int slot = 0; slot < status.Slots; ++slot)
        {
            if (Players.Diagnostics.RawSlot(slot) is not { } r || r.Handle != handle || r.AccountId != account) continue;
            return new Player
            {
                Handle = handle, AccountId = account, Name = name, Slot = slot, Entity = new EntityId(r.Entity),
                State = PlayerState.Joining, UserGroupId = r.UserGroup, Permissions = (PlayerPermissions)r.Permissions,
                PermissionsKnown = true,
            };
        }
        return null;
    }

    internal static bool Connected(uint handle)
    {
        if (!Players.Available) throw new InvalidOperationException("Player records are unavailable.");
        if (Players.Connected.Any(p => p.Handle == handle)) return true;
        if (Players.Diagnostics.Status is not { Records: true } status)
            throw new InvalidOperationException("Cannot verify whether this character has disconnected.");
        for (int slot = 0; slot < status.Slots; ++slot)
            if (Players.Diagnostics.RawSlot(slot) is { } r && r.Handle == handle) return true;
        return false;
    }

    // The game can require a spawn decision to finish login before the client sends its body.
    // The interop boundary rejects this login if either the selection or the world lookup fails.
    internal static uint? PlanSpawn(uint handle, CharacterKey key, string name) =>
        Manager().PlanSpawn(handle, key, name, Connection(handle, key.Account, name));

    private static byte[]? Swap(uint handle, CharacterKey key, string name, byte[] original)
    {
        try
        {
            var manager = Manager();
            var player = Connection(handle, key.Account, name);
            return manager.Join(handle, key, name, player, original);
        }
        catch (Exception e)
        {
            SavesRuntime.Log(LogLevel.Error, $"server-characters: join refused for {key.Text}: {e.Message}");
            return null;
        }
    }

    private static void Save(uint handle, CharacterKey key, byte[] upload, bool final)
    {
        var player = Connection(handle, key.Account, "");
        Manager().Save(handle, key, upload, final, player is null ? null : PlayerCharacters.RespawnSceneOf(player));
    }

    internal static void OnWorldClosing() => _manager = null;

    internal static PartRule? TakeImportRule(uint handle, CharacterKey key) => _manager?.TakeImportRule(handle, key);

    internal static CharacterKey NeedKey(Player player)
    {
        Game.AssertTickThread();
        ArgumentNullException.ThrowIfNull(player);
        if (!Enabled || player.Handle == 0 || Manager().SessionKey(player.Handle, player.AccountId) is not { } key)
            throw new InvalidOperationException("Player has no active server character.");
        return key;
    }

    internal static CharacterFile NeedFile(CharacterKey key) =>
        Manager().Store.Read(key) ?? throw new InvalidOperationException("No server character with that key.");

    /// <summary>The connected player's server character, or null if there is no saved record for this session.</summary>
    [TickThreadOnly]
    public static ServerCharacter? Get(Player player)
    {
        Game.AssertTickThread();
        ArgumentNullException.ThrowIfNull(player);
        if (!Enabled || Manager().SessionKey(player.Handle, player.AccountId) is not { } key) return null;
        return Manager().Store.Read(key) is { } f ? new(player, ServerCharacterManager.Info(f)) : null;
    }

    /// <summary>Lists saved characters on this world for the configured key type.</summary>
    [TickThreadOnly]
    public static IReadOnlyList<ServerCharacterInfo> List() =>
        Enabled ? Manager().Store.List().Select(ServerCharacterManager.Info).ToArray() : [];

    /// <summary>Reapply the specified profile rules at the next join. An empty list means all parts.
    /// Pending means no live values have changed. Later saves keep the request.</summary>
    [TickThreadOnly]
    public static Task<ServerCharacterResult> Reset(Player player, params CharacterPart[] parts) => Reset(NeedKey(player), parts);

    internal static Task<ServerCharacterResult> Reset(CharacterKey key, params CharacterPart[] parts) =>
        Schedule(key, null, parts);

    /// <summary>Schedule a complete rebuild from a specific profile on the next join.</summary>
    [TickThreadOnly]
    public static Task<ServerCharacterResult> Recreate(Player player, CharacterProfile profile) =>
        Schedule(NeedKey(player), profile ?? throw new ArgumentNullException(nameof(profile)), []);

    private static Task<ServerCharacterResult> Schedule(CharacterKey key, CharacterProfile? profile, CharacterPart[] parts)
    {
        try { return Task.FromResult(Manager().Schedule(key, profile, parts)); }
        catch (Exception e) { return Task.FromResult(new ServerCharacterResult(false, false, [], e.Message)); }
    }

    /// <summary>Delete an offline server character and its rolling copies. Returns false if missing or still connected.</summary>
    [TickThreadOnly]
    public static bool Delete(CharacterKey key) => Manager().Delete(key);

    /// <summary>Reset shared quest progress on the entire world. This affects everyone, independently of profiles.</summary>
    [TickThreadOnly]
    public static Task<WorldQuestResetResult> ResetWorldQuests()
    {
        Game.AssertTickThread();
        if (Mods.Side != ModSide.Server) return Task.FromResult(new WorldQuestResetResult(false, 0, "Dedicated server only."));
        return ServerCharacterParts.ResetWorld?.Invoke()
            ?? Task.FromResult(new WorldQuestResetResult(false, 0, "World quest reset is unavailable."));
    }
}
