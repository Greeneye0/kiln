// SPDX-License-Identifier: MIT
// GameTreeBlock (1.0, kiln#389): stages game-tree content (nodes, edits, labels) in Mod.OnBoot in the exact format of
// skills/*.json's "gameTree" object, lowered directly into the "skills" collector and read alongside skills/*.json files
// before the first world loads.
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Kiln;

/// <summary>Game-tree definitions (<c>nodes</c>, <c>edits</c>, <c>labels</c>) staged in <see cref="Mod.OnBoot"/> in the
/// same format as <c>skills/*.json</c>'s <c>"gameTree"</c> section. Stage with
/// <c>BootDefinitions.For(boot).Define("layout", GameTreeBlock.From(...))</c> or
/// <c>BootDefinitions.For(boot).DefineJson("gameTree", "layout", json)</c>. Needs <c>"boot": true</c> in
/// <c>kiln.mod.json</c>. Since 1.0.</summary>
public sealed record GameTreeBlock : IBlock
{
    /// <summary>Optional human note ignored by Kiln.</summary>
    public string? Comment { get; init; }

    /// <summary>Game-tree node definitions (same shape as <c>skills/*.json</c> <c>gameTree.nodes</c>).</summary>
    public IReadOnlyList<JsonObject>? Nodes { get; init; }

    /// <summary>In-place edits of existing game nodes (same shape as <c>skills/*.json</c> <c>gameTree.edits</c>).</summary>
    public IReadOnlyList<JsonObject>? Edits { get; init; }

    /// <summary>SKILLS page spec label edits and additions (same shape as <c>skills/*.json</c> <c>gameTree.labels</c>).</summary>
    public IReadOnlyList<JsonObject>? Labels { get; init; }

    /// <summary>Builds a <see cref="GameTreeBlock"/> from typed <see cref="GameNodeDefinition"/>,
    /// <see cref="GameNodeEdit"/> and <see cref="GameTreeLabelEdit"/> values.</summary>
    public static GameTreeBlock From(
        IEnumerable<GameNodeDefinition>? nodes = null,
        IEnumerable<GameNodeEdit>? edits = null,
        IEnumerable<GameTreeLabelEdit>? labels = null) =>
        new()
        {
            Nodes = nodes?.Select(static n =>
            {
                ArgumentNullException.ThrowIfNull(n);
                return n.ToJson();
            }).ToArray(),
            Edits = edits?.Select(static e =>
            {
                ArgumentNullException.ThrowIfNull(e);
                return e.ToJson();
            }).ToArray(),
            Labels = labels?.Select(static l =>
            {
                ArgumentNullException.ThrowIfNull(l);
                return l.ToJson();
            }).ToArray(),
        };

    /// <summary>Parses a <c>skills/*.json</c> <c>"gameTree"</c> JSON object (or a full <c>skills/*.json</c> document
    /// containing <c>"gameTree"</c>) into a <see cref="GameTreeBlock"/>.</summary>
    public static GameTreeBlock FromJson(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        var root = JsonNode.Parse(json, documentOptions: new JsonDocumentOptions
        {
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
        }) as JsonObject ?? throw new ArgumentException("gameTree JSON must be a JSON object", nameof(json));
        if (root.TryGetPropertyValue("gameTree", out var inner))
        {
            if (inner is JsonObject gt) root = gt;
            else if (inner is JsonArray arr)
                return new GameTreeBlock { Nodes = ToObjectList(arr, "gameTree") };
            else
                throw new ArgumentException("\"gameTree\" must be a JSON object or array", nameof(json));
        }
        return new GameTreeBlock
        {
            Comment = root["comment"]?.GetValue<string>(),
            Nodes = ReadSection(root, "nodes"),
            Edits = ReadSection(root, "edits"),
            Labels = ReadSection(root, "labels"),
        };
    }

    private static IReadOnlyList<JsonObject>? ReadSection(JsonObject obj, string key)
    {
        if (!obj.TryGetPropertyValue(key, out var val) || val is null) return null;
        if (val is not JsonArray arr) throw new ArgumentException($"\"{key}\" must be a JSON array");
        return ToObjectList(arr, key);
    }

    private static IReadOnlyList<JsonObject> ToObjectList(JsonArray arr, string key)
    {
        var list = new List<JsonObject>(arr.Count);
        for (var i = 0; i < arr.Count; i++)
        {
            if (arr[i] is not JsonObject item) throw new ArgumentException($"{key}[{i}] must be a JSON object");
            list.Add((JsonObject)item.DeepClone());
        }
        return list;
    }

    internal string? Problem()
    {
        var hasNodes = Nodes is { Count: > 0 };
        var hasEdits = Edits is { Count: > 0 };
        var hasLabels = Labels is { Count: > 0 };
        if (!hasNodes && !hasEdits && !hasLabels)
            return "gameTree must contain at least one entry in nodes, edits, or labels";
        if (Nodes is not null)
            for (var i = 0; i < Nodes.Count; i++)
                if (Nodes[i] is null) return $"nodes[{i}] must be a JSON object";
        if (Edits is not null)
            for (var i = 0; i < Edits.Count; i++)
                if (Edits[i] is null) return $"edits[{i}] must be a JSON object";
        if (Labels is not null)
            for (var i = 0; i < Labels.Count; i++)
                if (Labels[i] is null) return $"labels[{i}] must be a JSON object";
        return null;
    }

    internal JsonObject ToSkillsDocument(string? modDirectory)
    {
        var doc = new JsonObject();
        if (Nodes is { Count: > 0 }) doc["nodes"] = CloneWithResolvedIcons(Nodes, modDirectory);
        if (Edits is { Count: > 0 }) doc["edits"] = CloneWithResolvedIcons(Edits, modDirectory);
        if (Labels is { Count: > 0 })
        {
            var arr = new JsonArray();
            foreach (var l in Labels) arr.Add(l.DeepClone());
            doc["labels"] = arr;
        }
        return doc;
    }

    private static JsonArray CloneWithResolvedIcons(IReadOnlyList<JsonObject> items, string? modDirectory)
    {
        var arr = new JsonArray();
        foreach (var item in items)
        {
            var copy = (JsonObject)item.DeepClone();
            if (!string.IsNullOrEmpty(modDirectory))
            {
                foreach (var key in new[] { "iconFile", "iconInactiveFile" })
                    if (copy[key] is JsonValue v && v.TryGetValue<string>(out var icon) &&
                        !string.IsNullOrWhiteSpace(icon) && !Path.IsPathRooted(icon))
                        copy[key] = Path.GetFullPath(Path.Combine(modDirectory, icon));
            }
            arr.Add(copy);
        }
        return arr;
    }
}
