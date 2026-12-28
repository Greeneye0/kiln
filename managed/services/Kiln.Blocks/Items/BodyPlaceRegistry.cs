// SPDX-License-Identifier: MIT
// kiln:bodyPlaces (schema/registry/kiln/bodyPlaces.json; since 0.2.0-dev.33.34): where a character can wear a part. The
// game's 15 slots are the declaration's own entries; Kiln gives one entry per place a mod makes (BodyPlaceBlock, by its
// full name) with how many parts go there. Read-only: a place is its mod's definition. Nothing is given while no mod has
// made a place.
using System.Text.Json.Nodes;
using Kiln.Registry;


namespace Kiln;

internal static class BodyPlaceRegistry
{
    internal const string Name = "kiln:bodyPlaces";

    /// <summary>Where the entries go: the declared registry, or a test's list.</summary>
    internal static Func<string, JsonObject, string?> Give = KilnDeclared.Provide;
    private static readonly object Gate = new();
    private static string _given = "{}";
    private static int _seen = -1;
    private static bool _giving;
    private static string? _lastWarning;

    /// <summary>Gives the registry the mods' places where they changed (again later where it could not take them). Called by
    /// the blocks data tick.</summary>
    internal static void Retry()
    {
        var version = BodyPlaceCatalog.Version;
        lock (Gate)
        {
            if (_giving || version == _seen) return;
            _giving = true;
        }
        try
        {
            var entries = new JsonObject();
            foreach (var p in BodyPlaceCatalog.Places())
                entries[p.Key.ToLowerInvariant()] = new JsonObject { ["game"] = false, ["parts"] = BodyPlaceCatalog.PartsOf(p.Key).Count };
            var text = entries.ToJsonString();
            if (text != _given)
            {
                if (Give(Name, entries) is { } why)
                {
                    if (!why.Contains("not here", StringComparison.Ordinal)) Warn(why);
                    return;
                }
                _given = text;
                _lastWarning = null;
            }
            _seen = version;
        }
        catch (Exception e) when (e is not OutOfMemoryException) { Warn(e.Message); }
        finally { lock (Gate) _giving = false; }
    }

    private static void Warn(string why)
    {
        if (_lastWarning == why) return;
        _lastWarning = why;
        BlocksBridge.Log(LogLevel.Warn, $"blocks: {Name} did not take the places: {why}");
    }

    internal static void ResetForTests()
    {
        lock (Gate) { _given = "{}"; _seen = -1; _giving = false; _lastWarning = null; }
    }
}
