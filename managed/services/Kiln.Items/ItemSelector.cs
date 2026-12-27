// SPDX-License-Identifier: MIT
// Which items a setting is about (since 1.0): the "select" of a registry edit (docs/kiln/modding/registries/README.md), or a list of
// them. One type for every place that takes "some items" (a container's filter, a look by content): the ids, globs, where, has and
// hasNot a data pack knows, so nobody learns a second way to name items.
// kiln.registry answers id, has and hasNot on its resolved values; where is compared here with the conditions its stage uses
// (native/services/content/registry/compose.cpp, cond_ok), because its select leaves where to the stage (stage.cpp, Runner::select).
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Kiln;

/// <summary>Which items a setting is about, named as a data pack names them: an id (<c>"game:material_t1_wood_logs"</c>), a glob
/// (<c>"game:weapon_*"</c>), or <c>{ "id", "where", "has", "hasNot" }</c> as a registry edit's <c>select</c>; a list takes what any
/// of its members takes. A name without a mod in front is one of the game's. In JSON it is written the same way.</summary>
/// <example><code>
/// ItemSelector wood = "game:material_*_wood_*";
/// ItemSelector food = ItemSelector.Where("category", "food");
/// ItemSelector both = wood.Or(food);
/// </code></example>
[JsonConverter(typeof(ItemSelectorConverter))]
public sealed class ItemSelector : IEquatable<ItemSelector>
{
    /// <summary>Every item.</summary>
    public static readonly ItemSelector All = Of("*");

    // each a JSON text of its own, written the same way every time: a string, or an object with id first
    private readonly string[] _parts;

    private ItemSelector(IEnumerable<string> parts) => _parts = [.. parts.Distinct(StringComparer.Ordinal)];

    internal IReadOnlyList<string> Parts => _parts;

    /// <summary>The items with these ids, or that these globs name (<c>*</c> any run of characters, <c>?</c> one).</summary>
    /// <param name="ids">Ids (<c>"my-mod:jam"</c>, <c>"game:material_t1_wood_logs"</c>) and globs (<c>"game:weapon_*"</c>).</param>
    public static ItemSelector Of(params string[] ids)
    {
        ArgumentNullException.ThrowIfNull(ids);
        return new(ids.Select(id => Part(JsonValue.Create(id))));
    }

    /// <summary>Exactly these items: for a list worked out in code, such as one from <see cref="Items.All"/>.</summary>
    /// <param name="items">The items' ids in the game.</param>
    public static ItemSelector OfItems(params IEnumerable<ItemId> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        return new(items.Where(i => i.Value != 0).Select(i => Part(JsonValue.Create($"game:item_{i.Value:x8}"))));
    }

    /// <summary>The items whose field has a value: <c>Where("category", "food")</c>, <c>Where("maxStack", "&gt;=100")</c>.</summary>
    /// <param name="field">A field of the <c>items</c> registry.</param>
    /// <param name="value">A plain value (a text, a number, true or false), or a condition: <c>"&gt;=5"</c>, <c>"&lt;5"</c>, <c>"!=ring"</c>.</param>
    /// <param name="id">An id or a glob the items also match.</param>
    public static ItemSelector Where(string field, object value, string id = "*") =>
        Where(new Dictionary<string, object> { [field] = value }, id);

    /// <summary>The items that meet every condition.</summary>
    /// <param name="where">Fields of the <c>items</c> registry and the value or condition of each. Null: none.</param>
    /// <param name="id">An id or a glob the items also match.</param>
    /// <param name="has">Traits the item must have (a registry edit's <c>has</c>). Null: none.</param>
    /// <param name="hasNot">Traits it must not have. Null: none.</param>
    public static ItemSelector Where(IReadOnlyDictionary<string, object>? where, string id = "*", IEnumerable<string>? has = null, IEnumerable<string>? hasNot = null)
    {
        var o = new JsonObject { ["id"] = id };
        if (where is { Count: > 0 })
        {
            var w = new JsonObject();
            foreach (var (k, v) in where) w[k] = v is JsonNode n ? n.DeepClone() : JsonSerializer.SerializeToNode(v);
            o["where"] = w;
        }
        if (has?.ToArray() is { Length: > 0 } h) o["has"] = new JsonArray([.. h.Select(x => (JsonNode)x)]);
        if (hasNot?.ToArray() is { Length: > 0 } n2) o["hasNot"] = new JsonArray([.. n2.Select(x => (JsonNode)x)]);
        return new([Part(o)]);
    }

    /// <summary>What this one or the other takes.</summary>
    /// <param name="other">The other selector.</param>
    public ItemSelector Or(ItemSelector other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return new(_parts.Concat(other._parts));
    }

    /// <summary>An id or a glob.</summary>
    /// <param name="id">The id or glob.</param>
    public static implicit operator ItemSelector(string id) => Of(id);

    /// <summary>Several ids or globs.</summary>
    /// <param name="ids">The ids and globs.</param>
    public static implicit operator ItemSelector(string[] ids) => Of(ids);

    /// <summary>One item.</summary>
    /// <param name="item">The item's id in the game.</param>
    public static implicit operator ItemSelector(ItemId item) => OfItems(item);

    /// <summary>Reads the JSON a mod's file writes: a text, an object or a list of them.</summary>
    /// <param name="json">The JSON.</param>
    /// <exception cref="FormatException">It is not a selector; the message says what is wrong.</exception>
    public static ItemSelector Parse(string json)
    {
        JsonNode? node;
        try { node = JsonNode.Parse(json); }
        catch (JsonException e) { throw new FormatException("an item selector is JSON: " + e.Message, e); }
        return From(node);
    }

    internal static ItemSelector From(JsonNode? node) => node is JsonArray list ? new(list.Select(Part)) : new([Part(node)]);

    /// <summary>The JSON <see cref="Parse"/> reads back.</summary>
    public string ToJson() => _parts.Length == 1 ? _parts[0] : "[" + string.Join(",", _parts) + "]";

    // One member, checked and written the same way every time.
    private static string Part(JsonNode? node)
    {
        if (node is JsonValue v && v.TryGetValue(out string? id)) return JsonValue.Create(Id(id)).ToJsonString(Plain);
        if (node is not JsonObject o)
            throw new FormatException("an item selector is an id or a glob (\"game:weapon_*\"), { \"id\", \"where\", \"has\", \"hasNot\" }, or a list of them");
        foreach (var (k, _) in o)
            if (k is not ("id" or "where" or "has" or "hasNot"))
                throw new FormatException($"\"{k}\" is not part of an item selector; it takes id, where, has and hasNot");
        var made = new JsonObject { ["id"] = Id(o["id"] switch { null => "*", JsonValue x when x.TryGetValue(out string? t) => t, _ => "" }) };
        if (o["where"] is { } where)
        {
            if (where is not JsonObject fields) throw new FormatException("\"where\" is { \"<field>\": <value or condition> }");
            var w = new JsonObject();
            foreach (var (k, c) in fields.OrderBy(x => x.Key, StringComparer.Ordinal))
            {
                if (k.Length == 0 || k.Contains('[')) throw new FormatException($"where: \"{k}\" is not a field of an item's own");
                if (c is not JsonValue || c.GetValueKind() is not (JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False))
                    throw new FormatException($"where \"{k}\": a condition is a plain value (\">=1\", 5, true, a name)");
                w[k] = c.DeepClone();
            }
            if (w.Count > 0) made["where"] = w;
        }
        foreach (var k in (string[])["has", "hasNot"])
        {
            if (o[k] is not { } traits) continue;
            if (traits is not JsonArray a || a.Any(t => t is not JsonValue s || !s.TryGetValue(out string? _)))
                throw new FormatException($"\"{k}\" is a list of trait names");
            if (a.Count > 0) made[k] = a.DeepClone();
        }
        return made.Count == 1 ? made["id"]!.ToJsonString(Plain) : made.ToJsonString(Plain);
    }

    // as the registry's stage reads a select: lower case, and a name without a mod in front is one of the game's (compose.cpp, select)
    private static string Id(string? id)
    {
        id = id?.Trim() ?? "";
        if (id.Length == 0) throw new FormatException("an item selector's id is empty");
        return id == "*" || id.Contains(':') ? id.ToLowerInvariant() : "game:" + id.ToLowerInvariant();
    }

    private static readonly JsonSerializerOptions Plain = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>True when the other names the same items in the same way.</summary>
    /// <param name="other">The other selector.</param>
    public bool Equals(ItemSelector? other) => other is not null && _parts.AsSpan().SequenceEqual(other._parts);
    /// <inheritdoc/>
    public override bool Equals(object? obj) => Equals(obj as ItemSelector);
    /// <inheritdoc/>
    public override int GetHashCode() => _parts.Aggregate(0, (h, p) => HashCode.Combine(h, p));
    /// <summary>True when both name the same items in the same way.</summary>
    /// <param name="a">One selector.</param>
    /// <param name="b">The other.</param>
    public static bool operator ==(ItemSelector? a, ItemSelector? b) => a is null ? b is null : a.Equals(b);
    /// <summary>True when they differ.</summary>
    /// <param name="a">One selector.</param>
    /// <param name="b">The other.</param>
    public static bool operator !=(ItemSelector? a, ItemSelector? b) => !(a == b);
    /// <summary>Its JSON (<see cref="ToJson"/>).</summary>
    public override string ToString() => ToJson();
}

internal sealed class ItemSelectorConverter : JsonConverter<ItemSelector>
{
    public override ItemSelector? Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o)
    {
        try { return ItemSelector.From(JsonNode.Parse(ref r)); }
        catch (FormatException e) { throw new JsonException(e.Message, e); }
    }

    public override void Write(Utf8JsonWriter w, ItemSelector v, JsonSerializerOptions o) => w.WriteRawValue(v.ToJson());
}

/// <summary>The items a selector names now.</summary>
/// <param name="Items">Their ids in the game, in order.</param>
/// <param name="Problems">What of it named nothing or could not be read, in words for a log.</param>
/// <param name="Ready">False: the registry could not answer yet; ask again.</param>
internal sealed record ItemSelectorItems(uint[] Items, IReadOnlyList<string> Problems, bool Ready);

internal static class ItemSelectors
{
    /// <summary>The items a selector names. Not on the tick thread: the registry's first read can take seconds.</summary>
    internal static ItemSelectorItems Resolve(ItemSelector selector)
    {
        var items = new SortedSet<uint>();
        var problems = new List<string>();
        var ready = true;
        Dictionary<string, uint>? mods = null;
        foreach (var part in selector.Parts)
        {
            var node = JsonNode.Parse(part);
            if (node is JsonValue v && v.GetValue<string>() is var plain && DisplayNames.HexId(plain, "item_") is { } hex)
            {
                items.Add(hex);
                continue;
            }
            var ids = Ids(node!, out var why, out var answered);
            if (ids is null)
            {
                ready &= answered;
                problems.Add($"{part}: {why}");
                continue;
            }
            var found = 0;
            foreach (var id in ids)
            {
                if ((ItemRegistryNames.IdOf(id) ?? OfMod(id, ref mods)) is not { } item) continue;
                items.Add(item);
                found++;
            }
            if (found == 0) problems.Add($"{part}: no item here has that");
        }
        return new([.. items], problems, ready);
    }

    // The registry's ids of one member. Null: not answered (answered false: not yet) or the member is wrong for this game.
    private static List<string>? Ids(JsonNode part, out string why, out bool answered)
    {
        var where = (part as JsonObject)?["where"] as JsonObject;
        var select = part;
        if (where is not null)
        {
            var rest = (JsonObject)part.DeepClone();
            rest.Remove("where");
            select = rest;
        }
        answered = false;
        if (RegistryReads.SelectResolved("items", select.ToJsonString(), out why) is not { } ids) return null;
        if (where is null || ids.Count == 0) return [.. ids];
        var fields = where.Select(x => x.Key).ToArray();
        var kept = new List<string>();
        for (var at = 0; at < ids.Count; at += RegistryReads.MaxManyIds)
        {
            if (RegistryReads.AdvancedMany("items", [.. ids.Skip(at).Take(RegistryReads.MaxManyIds)], fields, out why) is not { } batch) return null;
            answered = true;
            foreach (var (k, reason) in batch.Refused)
            {
                why = $"where \"{fields[k]}\": {reason}";
                return null;
            }
            foreach (var row in batch.Rows)
            {
                var ok = row.Missing is null;
                for (var k = 0; ok && k < fields.Length; k++) ok = row.TryGet(k, out var value) && Holds(value, where[fields[k]]!);
                if (ok) kept.Add(row.Id);
            }
        }
        return kept;
    }

    // An item a block or an older way of adding one made: its debug name is "<mod>.<name>", its registry id "<mod>:<name>".
    private static uint? OfMod(string id, ref Dictionary<string, uint>? mods)
    {
        if (id.StartsWith("game:", StringComparison.Ordinal) || id.IndexOf(':') is not (> 0 and var colon)) return null;
        if (mods is null)
        {
            mods = new(StringComparer.Ordinal);
            foreach (var i in (ItemRegistryNames.ListOverride?.Invoke() ?? Items.All))
                if (i.Name.Contains('.')) mods.TryAdd(i.Name.ToLowerInvariant(), i.Id.Value);
        }
        var name = id[(colon + 1)..];
        if (mods.TryGetValue($"{id[..colon]}.{name}", out var item)) return item;
        foreach (var (debug, i) in mods)
            if (debug.StartsWith(id[..colon] + ".", StringComparison.Ordinal) && ItemRegistryNames.ModRef(id[..colon], debug) == id) return i;
        return null;
    }

    /// <summary>A <c>where</c> condition on one value, as the registry's stage compares it (compose.cpp, cond_ok).</summary>
    internal static bool Holds(JsonElement value, JsonNode condition)
    {
        var number = value.ValueKind == JsonValueKind.Number ? value.GetDouble() : (double?)null;
        var text = value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        switch (condition.GetValueKind())
        {
            case JsonValueKind.True: return value.ValueKind == JsonValueKind.True;
            case JsonValueKind.False: return value.ValueKind == JsonValueKind.False;
            case JsonValueKind.Number: return number is { } n && n == RegistryReads.Number(condition);
            case not JsonValueKind.String: return false;
        }
        var s = condition.GetValue<string>();
        foreach (var op in (string[])[">=", "<=", "!=", "==", ">", "<"])
        {
            if (!s.StartsWith(op, StringComparison.Ordinal)) continue;
            var rest = s[op.Length..];
            var both = double.TryParse(rest, NumberStyles.Float, CultureInfo.InvariantCulture, out var x) && number is not null;
            var same = both ? number == x : text is not null && text.Equals(rest, StringComparison.OrdinalIgnoreCase);
            return op switch
            {
                ">=" => both && number >= x,
                "<=" => both && number <= x,
                ">" => both && number > x,
                "<" => both && number < x,
                "!=" => !same,
                _ => same,
            };
        }
        return text is not null && text.Equals(s, StringComparison.OrdinalIgnoreCase);
    }
}
