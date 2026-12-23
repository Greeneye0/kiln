// SPDX-License-Identifier: MIT
// Settings a mod marks for the server to read ([Personal(ServerReads = true)], docs/kiln/config.md "Settings the server
// reads for each player"): what each player's game sent (Kiln.Network's "kiln:personal" channel), the server mod's read
// of it with the declared default and the admin's locks, and the change event. The server's tick thread.
using System.Text.Json;

namespace Kiln;

/// <summary>Where the value <see cref="ConfigFile.PlayerValue"/> answers came from.</summary>
public enum PlayerSettingSource
{
    /// <summary>The entry's declared default: this player's game has sent nothing for it (no Kiln there or an older one,
    /// the mod is not installed there, the value did not fit this server's entry, or it has not arrived yet).</summary>
    Default = 0,

    /// <summary>The player's own game (on a host, the host's own character: the running value).</summary>
    Player = 1,

    /// <summary>The server locks the entry (<c>locked-settings.json</c>, or <c>[Synced]</c>): the server's running value,
    /// which the player's game runs too.</summary>
    Locked = 2,
}

/// <summary>
/// Server: what a player has for an entry marked <c>[Personal(ServerReads = true)]</c> changed
/// (<see cref="ConfigFile.PlayerValue"/> answers something new): their game's values arrived, they changed the setting,
/// or the admin locked or unlocked it. Not raised for a player whose value is the declared default when it first
/// arrives. Fires on the tick thread. Not cancelable.
/// </summary>
public sealed class PlayerSettingChangedEvent : KilnEvent
{
    internal PlayerSettingChangedEvent(EntityId player, ConfigFile config, string path, object? value, PlayerSettingSource source)
    {
        Player = player;
        Config = config;
        Path = path;
        Value = value;
        Source = source;
    }

    /// <summary>The player's entity in the server world.</summary>
    public EntityId Player { get; }

    /// <summary>The config that holds the entry.</summary>
    public ConfigFile Config { get; }

    /// <summary>The id of the mod that owns <see cref="Config"/>.</summary>
    public string ModId => Config.ModId;

    /// <summary>The entry's dotted key path ("flight.camera").</summary>
    public string Path { get; }

    /// <summary>The value now, of the entry's own type.</summary>
    public object? Value { get; }

    /// <summary>Where <see cref="Value"/> came from.</summary>
    public PlayerSettingSource Source { get; }

    /// <summary>The player, the config, the entry and the value, for logs.</summary>
    public override string ToString() => $"{Player} {Config.Id}.{Path} = {Value} ({Source})";
}

public abstract partial class ConfigFile
{
    /// <summary>The entries marked <c>[Personal(ServerReads = true)]</c>: the only ones a player's game sends.</summary>
    private string[]? _serverRead;

    internal IReadOnlyList<string> ServerReadPaths => _serverRead ??= [.. _values.Where(v => v.Node.ServerReads).Select(v => v.Node.Path)];

    /// <summary>
    /// Server side: what <paramref name="player"/> has for the entry at <paramref name="path"/>, which must be marked
    /// <c>[Personal(ServerReads = true)]</c>. That is what their own game runs; the declared default when their game sent
    /// nothing (no Kiln, the mod not installed there, not arrived yet); and the server's running value when the server
    /// locks the entry. On a host, the host's own character answers with the running value. Register the config on the
    /// server too (<see cref="ConfigKind.Common"/>): the server checks what arrives against its own entry. Tick thread.
    /// Since 0.2.0-dev.33.28.
    /// </summary>
    /// <param name="player">The player's entity in the server world.</param>
    /// <param name="path">The dotted key path.</param>
    /// <returns>A value of the entry's own type (a copy for lists).</returns>
    /// <exception cref="KeyNotFoundException">No entry at <paramref name="path"/>.</exception>
    /// <exception cref="InvalidOperationException">The entry is not marked for the server, or this is not the tick thread.</exception>
    [ServerOnly]
    [TickThreadOnly]
    public object? PlayerValue(EntityId player, string path) => ReadPlayer(player, path, ConfigLocks.Rules).Value;

    /// <summary><see cref="PlayerValue"/> as <typeparamref name="TValue"/>, the entry's own type. Since 0.2.0-dev.33.28.</summary>
    /// <exception cref="InvalidCastException">The entry is of another type.</exception>
    [ServerOnly]
    [TickThreadOnly]
    public TValue PlayerValue<TValue>(EntityId player, string path) =>
        PlayerValue(player, path) is TValue v ? v : throw new InvalidCastException($"{Id}: '{path}' is {Find(path).Node.TypeName}, not {typeof(TValue).Name}");

    /// <summary>Where <see cref="PlayerValue"/> takes its answer from for <paramref name="player"/>: their game, the
    /// declared default, or the server's locked value. Since 0.2.0-dev.33.28.</summary>
    [ServerOnly]
    [TickThreadOnly]
    public PlayerSettingSource PlayerValueSource(EntityId player, string path) => ReadPlayer(player, path, ConfigLocks.Rules).Source;

    internal (object? Value, PlayerSettingSource Source) ReadPlayer(EntityId player, string path, LockRules rules)
    {
        Game.AssertTickThread();
        var (node, chain) = Find(path);
        if (!node.ServerReads)
            throw new InvalidOperationException($"{Id}: '{path}' is not marked [Personal(ServerReads = true)]; a player's game sends only what is marked");
        if (Game.IsHostPlayer(player)) return (ConfigSchema.Copy(node, node.Get(Holder(chain))), PlayerSettingSource.Player);
        if (ConfigLocks.Decide(rules, ModId, Id, node.Path, Kind != ConfigKind.Client && node.Synced).Locked)
            return (ConfigSchema.Copy(node, node.Get(Holder(chain))), PlayerSettingSource.Locked);
        if (PlayerSettings.For(player, Id) is { } root && TryElement(root, chain, node.Key, out var el) &&
            ConfigSchema.FromObject(node, el, out var v, out _))
            return (v, PlayerSettingSource.Player);
        return (ConfigSchema.Copy(node, node.Default), PlayerSettingSource.Default);
    }

    internal string PlayerText(string path, object? value) => ConfigSchema.Format(Find(path).Node, value);

    internal string DefaultText(string path)
    {
        var node = Find(path).Node;
        return ConfigSchema.Format(node, node.Default);
    }
}

/// <summary>What each player's game sent of the marked settings, and what was last reported of it. Tick thread.</summary>
internal static class PlayerSettings
{
    private static readonly Dictionary<EntityId, Dictionary<string, JsonElement>> Sent = new();
    private static readonly Dictionary<(EntityId Player, string Config, string Path), string> Told = new();

    /// <summary>Takes everything <paramref name="player"/>'s game marks for the server (config id to a JSON object shaped
    /// like the config file): it replaces what was there.</summary>
    internal static void Receive(EntityId player, IReadOnlyDictionary<string, JsonElement> configs)
    {
        Game.AssertTickThread();
        var own = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        foreach (var (id, values) in configs)
            if (values.ValueKind == JsonValueKind.Object) own[id] = values.Clone();
        Sent[player] = own;
        Report(player, ConfigLocks.Rules);
    }

    internal static JsonElement? For(EntityId player, string configId) =>
        Sent.TryGetValue(player, out var all) && all.TryGetValue(configId, out var values) ? values : null;

    /// <summary>The player left.</summary>
    internal static void Forget(EntityId player)
    {
        Sent.Remove(player);
        foreach (var key in Told.Keys.Where(k => k.Player == player).ToList()) Told.Remove(key);
    }

    /// <summary>Looks again at what each player has: an admin's lock and the host's own setting change without a message.</summary>
    internal static void Refresh(EntityId host)
    {
        Game.AssertTickThread();
        // nothing marked anywhere: nothing to look at (and the lock file is not registered for it)
        if ((Sent.Count == 0 && host.IsNone) || !Config.All.Any(f => f.ServerReadPaths.Count > 0)) return;
        var rules = ConfigLocks.Rules;
        foreach (var player in Sent.Keys.ToList())
            if (player != host) Report(player, rules);
        if (!host.IsNone) Report(host, rules);
    }

    private static void Report(EntityId player, LockRules rules)
    {
        foreach (var file in Config.All)
            foreach (var path in file.ServerReadPaths)
            {
                var (value, source) = file.ReadPlayer(player, path, rules);
                var now = file.PlayerText(path, value);
                var key = (player, file.Id, path);
                if (!Told.TryGetValue(key, out var before)) before = file.DefaultText(path);
                Told[key] = now;
                if (now != before && Events.HasSubscribers<PlayerSettingChangedEvent>())
                    Events.Post(new PlayerSettingChangedEvent(player, file, path, value, source));
            }
    }
}
