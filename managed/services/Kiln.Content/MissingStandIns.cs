// SPDX-License-Identifier: MIT
// What the game must hold before it reads a saved world, for the things of a mod this start does not have. At kiln.saves'
// LOADING (Loading.cs in Kiln.Saves: tick thread, before the game makes its first placed thing) that save's own records are
// read from its files, not from the world's store, and what nothing defines gets a stand-in. A dedicated server's items,
// perks and buffs have theirs from the registries' ready already (MissingContent, GameDataMissing.OnReady); a hosted world's
// record opens only after the game read its chests, so this is where it gets them in time. With nothing missing, nothing is
// defined.
// A dedicated server's LOADING comes in its first steps, before the registries are ready (seen on a server: step 2, ready at step
// 12, the placed things read at step 259), so there the stand-ins are made in a step of their own (Tick), once the mods' OnReady
// handlers have run. For what a loaded mod had and has not defined by then, that waits a little longer: a stand-in would
// keep the mod's own out for the whole run.
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Kiln;

internal static class MissingStandIns
{
    private static readonly JsonSerializerOptions Options = new() { IncludeFields = true };  // as WorldData writes them
    // The steps from the registries' ready that a loaded mod gets to define what the world has of it.
    internal const int StepsForMods = 100;
    private static bool _listening;
    private static LoadingSave? _done;     // the save whose stand-ins are made, all but those that wait for their mod
    private static GameDataMissing.Record? _waiting;  // ... and its record while some do
    private static int _waited;
    private static LoadingSave? _unready;  // the save that waits for the registries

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
        _done = _unready = null;
        _waiting = null;
        _waited = 0;
    }

    /// <summary>A dedicated server's step: the stand-ins of a save that was announced before the registries were ready.</summary>
    internal static void Tick()
    {
        if (SavesRuntime.Reading is not { } save)  // read already, or none
        {
            if (_unready is { } missed) TooEarly(missed);
            _unready = null;
            _waiting = null;
            return;
        }
        if (!ReferenceEquals(save, _done))
        {
            _unready = save;
            if (!Content.Ready) return;
            _unready = null;
            Prepare(save, waitForMods: true);
        }
        else if (_waiting is { } record && ++_waited >= StepsForMods)
        {
            _waiting = null;
            GameDataMissing.StandInForLoadedMods(record);
        }
    }

    private static void OnLoading(LoadingSave save)
    {
        if (Content.Ready) Prepare(save, waitForMods: false);
        else if (Kiln.Client.IsClient) TooEarly(save);  // (a dedicated server's: Tick)
    }

    private static void TooEarly(LoadingSave save) =>
        Log(LogLevel.Warn, $"the registries are not ready as the game reads world {save.World}: no stand-ins for this load");

    private static void Prepare(LoadingSave save, bool waitForMods)
    {
        (_done, _waiting, _waited) = (save, null, 0);
        if (save.Peek(MissingContent.Scope, GameDataMissing.Scope) is not { } found) return;  // no record of it: nothing known
        var items = Read<MissingContent.Record>(found, MissingContent.Scope, MissingContent.Key);
        var game = Read<GameDataMissing.Record>(found, GameDataMissing.Scope, GameDataMissing.Key);
        if (items is not { Items.Count: > 0 } && game is null or { Clones.Count: 0, Placed.Count: 0 }) return;
        if (game is not null && GameDataMissing.BeforeLoad(game, waitForMods)) _waiting = game;  // templates, perks and buffs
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
