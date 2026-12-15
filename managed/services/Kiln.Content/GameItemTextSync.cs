// SPDX-License-Identifier: MIT
using System.Text;
using System.Text.Json.Nodes;

namespace Kiln;

// One optional record in the normal, acknowledged content state. A new state replaces the previous
// state completely. Older peers skip unrecognized records that have no "definition" member.
internal static unsafe class GameItemTextSync
{
    private const string Key = "gameItemTexts";

    // Content registers this reader at service startup. Draw callbacks only read the native snapshot.
    internal static string? Label(uint item, bool description, string language)
    {
        var t = Content.T;
        if (!ContentNative.HasGameItemText(t) || language.Length > 32 || Encoding.UTF8.GetByteCount(language) > 32) return null;
        var key = stackalloc byte[32];
        var size = Encoding.UTF8.GetBytes(language, new Span<byte>(key, 32));
        var lang = new NativeStr { Ptr = key, Len = (nuint)size };
        var buf = stackalloc byte[512];
        nuint len = 0;
        var slot = description ? 1u : 0u;
        var rc = t->GameItemText(item, slot, lang, buf, 512, &len);
        if (rc == ContentNative.Ok && len < 512) return Encoding.UTF8.GetString(buf, (int)len);
        if (rc != ContentNative.BufferTooSmall || len > 4096) return null;
        var large = new byte[(int)len + 1];
        fixed (byte* b = large)
            rc = t->GameItemText(item, slot, lang, b, (nuint)large.Length, &len);
        return rc == ContentNative.Ok && len < (nuint)large.Length ? Encoding.UTF8.GetString(large, 0, (int)len) : null;
    }

    internal static string WithDefinitions(string json, IReadOnlySet<string> eligible)
    {
        var table = Content.T;
        if (eligible.Count == 0 || !ContentNative.HasGameExport(table)) return json;
        var raw = ContentNative.ReadText(table->ExportGameTexts);
        if (raw.Length <= 2 || JsonNode.Parse(raw) is not JsonArray layers) return json;
        return Merge(json, layers, eligible);
    }

    // The native stage supplies only server-side declarations, in compose order. Apply the same
    // clients:"kiln" eligibility as item definitions before merging, without sending mod IDs or private tags.
    internal static string Merge(string json, JsonArray layers, IReadOnlySet<string> eligible)
    {
        Dictionary<(string Id, string Slot), JsonObject> cells = new();
        foreach (var row in layers.OfType<JsonArray>())
        {
            if (row.Count != 4 || row[0] is not JsonValue mod || !eligible.Contains(mod.GetValue<string>())) continue;
            var key = (row[1]!.GetValue<string>(), row[2]!.GetValue<string>());
            if (!cells.TryGetValue(key, out var languages)) cells[key] = languages = new();
            foreach (var (lang, text) in row[3]!.AsObject()) languages[lang] = text?.DeepClone();
        }
        if (cells.Count == 0 || JsonNode.Parse(json) is not JsonObject doc) return json;
        if (doc["@definitions"] is not JsonArray definitions) doc["@definitions"] = definitions = new JsonArray();
        var entries = new JsonArray();
        foreach (var (key, languages) in cells) entries.Add(new JsonArray(key.Id, key.Slot, languages));
        definitions.Add(new JsonObject { [Key] = entries });
        return doc.ToJsonString();
    }

    internal static string? Receive(JsonObject doc, uint receiptSession, uint currentSession)
    {
        JsonArray? rows = null;
        if (doc["@definitions"] is JsonArray definitions)
            foreach (var entry in definitions.OfType<JsonObject>())
            {
                if (!entry.ContainsKey(Key)) continue;
                if (rows != null || entry[Key] is not JsonArray a || a.Count > 2048) return "Invalid stock item text snapshot.";
                rows = a;
            }
        if (receiptSession != 0 && currentSession != 0 && receiptSession != currentSession)
            return rows is null or { Count: 0 } ? null : "Stock item texts belong to a different client world.";
        if (rows is null or { Count: 0 })
        {
            Leave();
            return null;
        }
        if (currentSession == 0)
            return "Stock item texts belong to a different client world.";
        var t = Content.T;
        if (!ContentNative.HasGameImport(t)) return "This client cannot install stock item texts.";
        using var payload = new ContentNative.Utf8(rows.ToJsonString());
        var rc = t->ReplaceGameTexts(currentSession, payload.Str);
        return rc == ContentNative.Ok ? null : $"Stock item texts were refused ({ContentNative.Message(rc)}).";
    }

    internal static void Leave()
    {
        var t = Content.T;
        if (!ContentNative.HasGameImport(t)) return;
        using var payload = new ContentNative.Utf8("[]");
        t->ReplaceGameTexts(0, payload.Str);
    }
}
