// SPDX-License-Identifier: MIT
// What the game must hold before it reads a saved world, for the things of a mod this start does not have. At kiln.saves'
// LOADING (Loading.cs in Kiln.Saves: tick thread, before the game makes its first placed thing) that save's own records are
// read from its files, not from the world's store, and what nothing defines gets a stand-in. A dedicated server's items,
// perks and buffs have theirs from the registries' ready already (MissingContent, GameDataMissing.OnReady); a hosted world's
// record opens only after the game read its chests, so this is where it gets them in time. With nothing missing, nothing is
// defined.
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Kiln;

internal static class MissingStandIns
{
    private static readonly JsonSerializerOptions Options = new() { IncludeFields = true };  // as WorldData writes them
    private static bool _listening;

    /// <summary>Hears kiln.saves' LOADING from the registries' ready on, before any load.</summary>
    internal static void Listen()
    {
        if (_listening) return;
        _listening = true;
        SavesRuntime.Loading += OnLoading;
    }

    internal static void ResetForTests()
    {
        if (_listening) SavesRuntime.Loading -= OnLoading;
        _listening = false;
    }

    private static void OnLoading(LoadingSave save)
    {
        if (save.Peek(MissingContent.Scope, GameDataMissing.Scope) is not { } found) return;  // no record of it: nothing known
        var items = Read<MissingContent.Record>(found, MissingContent.Scope, MissingContent.Key);
        var game = Read<GameDataMissing.Record>(found, GameDataMissing.Scope, GameDataMissing.Key);
        if (items is not { Items.Count: > 0 } && game is null or { Clones.Count: 0, Placed.Count: 0 }) return;
        if (!Content.Ready)
        {
            Log(LogLevel.Warn, $"the registries are not ready as the game reads world {save.World}: no stand-ins for this load");
            return;
        }
        if (game is not null) GameDataMissing.BeforeLoad(game);  // templates, perks and buffs
        if (items is not null) MissingContent.BeforeLoad(items);
    }

    private static T? Read<T>(IReadOnlyDictionary<string, JsonObject> found, string scope, string key) where T : class
    {
        try
        {
            return found.TryGetValue(scope, out var doc) && doc["keys"]?[key] is { } value ? value.Deserialize<T>(Options) : null;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or ArgumentException)
        {
            Log(LogLevel.Warn, $"Kiln's record \"{key}\" of the save being loaded is unreadable ({e.Message}): no stand-ins from it");
            return null;
        }
    }

    private static void Log(LogLevel level, string text) => Backend.Current.Log(0, level, "missing content: " + text);
}
