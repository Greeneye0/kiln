// SPDX-License-Identifier: MIT
// What Kiln keeps about a placed thing outside the game's own data and a copy takes along (since 1.0): the texts written on it. The
// service that owns the values adds itself while a mod uses it; without one a schematic is as before.
using System.Text.Json.Nodes;

namespace Kiln;

internal static class PropValues
{
    private sealed record Kind(string Key, Func<EntityId, JsonNode?> Capture, Action<EntityId, JsonNode, EntityId, Guid?, WorldPosition?> Apply) : IDisposable
    {
        public void Dispose()
        {
            lock (Lock) _kinds = [.. _kinds.Where(k => k != this)];
        }
    }

    private static readonly object Lock = new();
    private static volatile Kind[] _kinds = [];

    /// <summary>Adds a kind of values.</summary>
    /// <param name="key">Its name in a schematic.</param>
    /// <param name="capture">What the thing has; null: nothing.</param>
    /// <param name="apply">Puts it on a new thing (thing, value, who pastes, template, position). The thing may not be in the world yet.</param>
    internal static IDisposable Add(string key, Func<EntityId, JsonNode?> capture, Action<EntityId, JsonNode, EntityId, Guid?, WorldPosition?> apply)
    {
        var kind = new Kind(key, capture, apply);
        lock (Lock) _kinds = [.. _kinds.Where(k => k.Key != key), kind];
        return kind;
    }

    /// <summary>All values of a thing as one JSON object; null: none.</summary>
    internal static string? Capture(EntityId entity)
    {
        JsonObject? all = null;
        foreach (var k in _kinds)
            if (k.Capture(entity) is { } value) (all ??= [])[k.Key] = value;
        return all?.ToJsonString();
    }

    /// <summary>Puts them on a thing. A kind nobody adds here (the mod is away) is left out; a value that cannot be read costs that
    /// value, never the paste.</summary>
    internal static void Apply(EntityId entity, string? values, EntityId actor, Guid? template = null, WorldPosition? position = null)
    {
        if (string.IsNullOrEmpty(values) || _kinds.Length == 0) return;
        try
        {
            if (JsonNode.Parse(values, documentOptions: new() { AllowDuplicateProperties = false }) is not JsonObject all) return;
            foreach (var k in _kinds)
                if (all[k.Key] is { } value) k.Apply(entity, value, actor, template, position);
        }
        catch (Exception e) when (e is System.Text.Json.JsonException or InvalidOperationException or FormatException) { }
    }
}
