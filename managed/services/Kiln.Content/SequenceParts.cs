// SPDX-License-Identifier: MIT
using System.Text.Json.Nodes;
namespace Kiln;

internal static class SequenceParts
{
    // Before 0.2.0-dev.33.42 the game reads a plain sequence GUID as every part, but also needs that key
    // and all its paths for AddResets. Keep it for comparison, with an empty list of allowed lengths
    // (@where matches no part). Write the values once through the existing explicit part-zero selector.
    // A failed answer can then stay a failure, even when its first four messages hide another error.
    internal static string ForOlderGames(string json)
    {
        if (!json.Contains("\"@parts\"", StringComparison.Ordinal) || JsonNode.Parse(json) is not JsonObject doc) return json;
        Prepare(doc);
        // UncheckedReferences.Apart copies the entry's metadata along with any paths that travel separately.
        if (doc[UncheckedReferences.Key] is JsonObject apart) Prepare(apart);
        return doc.ToJsonString();
    }

    private static void Prepare(JsonObject doc)
    {
        if (doc["sequences"] is not JsonObject entries) return;
        foreach (var (id, node) in entries.ToArray())
        {
            if (node is not JsonObject rule || !rule.Remove("@parts")) continue;
            entries.Add(id + "#0", rule.DeepClone());
            rule["@where"] = new JsonObject { ["length"] = new JsonArray() };
        }
    }
}
