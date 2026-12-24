// SPDX-License-Identifier: MIT
using System.Text;
using System.Text.Json.Nodes;

namespace Kiln;

// Optional records in the normal, acknowledged content state. A new state replaces the previous
// state completely. Older peers skip unrecognized records that have no "definition" member.
// "gameItemTexts" stays 3-element item rows for backward compatibility; "gameEntryTexts" carries
// 4-element [registry, id, slot, texts] rows for perks and buffs; "gameLoreTexts" (0.2.0-dev.33.30) carries 3-element
// [id, slot, texts] rows of lore notes, a record of its own so that a client without it skips it and keeps the others.
internal static unsafe class GameItemTextSync
{
    private const string Key = "gameItemTexts";
    private const string EntriesKey = "gameEntryTexts";
    private const string LoreKey = "gameLoreTexts";
    private const int MaxRows = 2048, MaxLoreRows = 4096;  // the game has some 650 notes of two texts each

    // Content initializes these readers even in single player, before attempting to open a network channel.
    internal static void RegisterReaders()
    {
        if (!ContentNative.HasGameItemText(Content.T)) return;
        DisplayNames.InstallStockTextReaders(PerkLabel, BuffLabel, OriginalTag);
        GameItemTexts.RebaseCachedTags(OriginalTag);
    }

    // A resource first read after client Pre may already contain a private tag. Cache the shipped
    // reference so another language, a clone or a later withdrawal can still find the original.
    internal static uint OriginalTag(uint tag) =>
        tag != 0 && uint.TryParse(ReadSlot(tag, 6, ""), out var source) ? source : tag;

    internal static string? Label(uint item, bool description, string language) =>
        ReadSlot(item, description ? 1u : 0u, language);

    internal static string? PerkLabel(uint perk, bool description, string language) =>
        ReadSlot(perk, description ? 3u : 2u, language);

    internal static string? BuffLabel(uint buff, bool description, string language) =>
        ReadSlot(buff, description ? 5u : 4u, language);

    private static string? ReadSlot(uint id, uint slot, string language)
    {
        var t = Content.T;
        if (!ContentNative.HasGameItemText(t) || language.Length > 32 || Encoding.UTF8.GetByteCount(language) > 32) return null;
        var key = stackalloc byte[32];
        var size = Encoding.UTF8.GetBytes(language, new Span<byte>(key, 32));
        var lang = new NativeStr { Ptr = key, Len = (nuint)size };
        var buf = stackalloc byte[512];
        nuint len = 0;
        var rc = t->GameItemText(id, slot, lang, buf, 512, &len);
        if (rc == ContentNative.Ok && len < 512) return Encoding.UTF8.GetString(buf, (int)len);
        if (rc != ContentNative.BufferTooSmall || len > 4096) return null;
        var large = new byte[(int)len + 1];
        fixed (byte* b = large)
            rc = t->GameItemText(id, slot, lang, b, (nuint)large.Length, &len);
        return rc == ContentNative.Ok && len < (nuint)large.Length ? Encoding.UTF8.GetString(large, 0, (int)len) : null;
    }

    internal static string WithDefinitions(string json, IReadOnlySet<string> eligible, long maxBytes, out long loreTooBig)
    {
        loreTooBig = 0;
        var table = Content.T;
        if (eligible.Count == 0 || !ContentNative.HasGameExport(table)) return json;
        var raw = ContentNative.ReadText(table->ExportGameTexts);
        if (raw.Length <= 2 || JsonNode.Parse(raw) is not JsonArray layers) return json;
        return MergeInRoom(json, layers, eligible, maxBytes, out loreTooBig);
    }

    // A state over maxContentKiB is not sent at all (ContentSync.BuildExport). Rewritten lore notes can be long, in many languages:
    // where they alone take the state over the limit they stay behind, and everything else still reaches the players.
    // loreTooBig: the bytes the state has with them, 0 when nothing was left out.
    internal static string MergeInRoom(string json, JsonArray layers, IReadOnlySet<string> eligible, long maxBytes, out long loreTooBig)
    {
        loreTooBig = 0;
        var all = Merge(json, layers, eligible);
        var bytes = Encoding.UTF8.GetByteCount(all);
        if (bytes <= maxBytes) return all;
        var others = new JsonArray([.. layers.Where(r => r is not JsonArray { Count: 5 } row || row[1]!.GetValue<string>() != "lore")
            .Select(r => r?.DeepClone())]);
        if (others.Count == layers.Count) return all;
        var without = Merge(json, others, eligible);
        if (Encoding.UTF8.GetByteCount(without) > maxBytes) return all;
        loreTooBig = bytes;
        return without;
    }

    // The native stage supplies only server-side declarations, in compose order. Apply the same
    // clients:"kiln" eligibility as item definitions before merging, without sending mod IDs or private tags.
    internal static string Merge(string json, JsonArray layers, IReadOnlySet<string> eligible)
    {
        Dictionary<(string Registry, string Id, string Slot), JsonObject> cells = new();
        foreach (var row in layers.OfType<JsonArray>())
        {
            if (row.Count is not (4 or 5) || row[0] is not JsonValue mod || !eligible.Contains(mod.GetValue<string>())) continue;
            var registry = row.Count == 4 ? "items" : row[1]!.GetValue<string>();
            if (registry is not ("items" or "perks" or "buffs" or "lore")) continue;
            var key = (registry, row[^3]!.GetValue<string>(), row[^2]!.GetValue<string>());
            if (!cells.TryGetValue(key, out var languages)) cells[key] = languages = new();
            // a lore text for every language replaces the ones an earlier mod gave (newcontent.cpp rebuild_lore_texts)
            if (registry == "lore" && row[^1]!.AsObject().ContainsKey("*")) languages.Clear();
            foreach (var (lang, text) in row[^1]!.AsObject()) languages[lang] = text?.DeepClone();
        }
        if (cells.Count == 0 || JsonNode.Parse(json) is not JsonObject doc) return json;
        if (doc["@definitions"] is not JsonArray definitions) doc["@definitions"] = definitions = new JsonArray();
        var items = new JsonArray();
        var entries = new JsonArray();
        var lore = new JsonArray();
        foreach (var (key, languages) in cells)
        {
            if (key.Registry == "items") items.Add(new JsonArray(key.Id, key.Slot, languages));
            else if (key.Registry == "lore") lore.Add(new JsonArray(key.Id, key.Slot, languages));
            else entries.Add(new JsonArray(key.Registry, key.Id, key.Slot, languages));
        }
        if (items.Count > 0) definitions.Add(new JsonObject { [Key] = items });
        if (entries.Count > 0) definitions.Add(new JsonObject { [EntriesKey] = entries });
        if (lore.Count > 0) definitions.Add(new JsonObject { [LoreKey] = lore });
        return doc.ToJsonString();
    }

    internal static string? Receive(JsonObject doc, uint receiptSession, uint currentSession)
    {
        JsonArray? itemRows = null;
        JsonArray? entryRows = null;
        JsonArray? loreRows = null;
        if (doc["@definitions"] is JsonArray definitions)
            foreach (var entry in definitions.OfType<JsonObject>())
            {
                if (entry.ContainsKey(Key))
                {
                    if (itemRows != null || entry[Key] is not JsonArray a || a.Count > MaxRows ||
                        a.Any(row => row is not JsonArray { Count: 3 }))
                        return "Invalid stock entry text snapshot.";
                    itemRows = a;
                }
                if (entry.ContainsKey(EntriesKey))
                {
                    if (entryRows != null || entry[EntriesKey] is not JsonArray a || a.Count > MaxRows ||
                        a.Any(row => row is not JsonArray { Count: 4 } r || r[0] is not JsonValue reg ||
                            !reg.TryGetValue<string>(out var name) || name is not ("perks" or "buffs")))
                        return "Invalid stock entry text snapshot.";
                    entryRows = a;
                }
                if (entry.ContainsKey(LoreKey))
                {
                    if (loreRows != null || entry[LoreKey] is not JsonArray a || a.Count > MaxLoreRows ||
                        a.Any(row => row is not JsonArray { Count: 3 }))
                        return "Invalid stock entry text snapshot.";
                    loreRows = a;
                }
            }
        var listed = (itemRows?.Count ?? 0) + (entryRows?.Count ?? 0);
        if (listed > MaxRows) return "Invalid stock entry text snapshot.";
        var total = listed + (loreRows?.Count ?? 0);
        if (receiptSession != 0 && currentSession != 0 && receiptSession != currentSession)
            return total == 0 ? null : "Stock entry texts belong to a different client world.";
        if (total == 0)
        {
            Leave();
            return null;
        }
        if (currentSession == 0)
            return "Stock entry texts belong to a different client world.";
        var t = Content.T;
        if (!ContentNative.HasGameImport(t)) return "This client cannot install stock entry texts.";
        // one list, as kiln.content takes it: an item's row has no registry name before its id
        var rows = new JsonArray();
        foreach (var r in itemRows ?? []) rows.Add(r?.DeepClone());
        foreach (var r in entryRows ?? []) rows.Add(r?.DeepClone());
        foreach (var r in loreRows?.OfType<JsonArray>() ?? []) rows.Add(new JsonArray("lore", r[0]?.DeepClone(), r[1]?.DeepClone(), r[2]?.DeepClone()));
        var jsonPayload = rows.ToJsonString();
        using var payload = new ContentNative.Utf8(jsonPayload);
        var rc = t->ReplaceGameTexts(currentSession, payload.Str);
        if (rc != ContentNative.Ok) return $"Stock entry texts were refused ({ContentNative.Message(rc)}).";
        return null;
    }

    internal static void Leave()
    {
        var t = Content.T;
        if (!ContentNative.HasGameImport(t)) return;
        using var payload = new ContentNative.Utf8("[]");
        t->ReplaceGameTexts(0, payload.Str);
    }
}
