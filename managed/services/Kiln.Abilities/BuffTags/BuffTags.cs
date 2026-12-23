// SPDX-License-Identifier: MIT
// Buff tags (since 0.2.0-dev.32.37): what kind of buff a buff is (poison, fire, frost, slow, bleed, shroud, stun, wet), from
// the game's data. A buff record carries no damage type (the item or attack that applies it carries the DamageSetup), so the
// table is made offline from what the records say (tools/bufftags: the attributes a buff's program lowers or writes, and the
// game's name every record of one family shares; its input is committed, tools/bufftags/data/buffs.json) and embedded here;
// the same name rules apply at run time to buffs the table does not list. The table is keyed by buff id (the hash of the
// buff's GUID, the same on every game build), so after a game update a new buff is untagged unless its name matches a rule,
// and nothing is tagged wrongly. Mods add tags in C# (BuffTags.Add), in blocks/*.json ("buffTags") and on their statuses
// (StatusBlock.Tags).
using System.Runtime.CompilerServices;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Kiln;

/// <summary>What kind of buff a buff is: poison, fire, frost, slow, bleed, shroud, stun, wet, or a mod's own tag. One buff
/// can have several (the game's Frost Slow is <see cref="Frost"/> and <see cref="Slow"/>; Shroud Fire is <see cref="Shroud"/>
/// and <see cref="Fire"/>). <see cref="BuffTags.Of"/> reads a buff's, <c>Abilities.RemoveBuffsTagged</c> cleanses by one. A
/// tag is a lower-case word (letters, digits, <c>-</c>); JSON writes it as that string (<c>"poison"</c>). <c>default</c> is no
/// tag. Since 0.2.0-dev.32.37.</summary>
[JsonConverter(typeof(BuffTagJsonConverter))]
public readonly record struct BuffTag
{
    private readonly string? _name;

    /// <summary>A tag by its name: a premade's (<c>"poison"</c>) or a mod's own (<c>"arcane-burn"</c>); case and the
    /// spaces around it do not matter.</summary>
    /// <exception cref="ArgumentException"><paramref name="name"/> is empty or has other than letters, digits and
    /// <c>-</c>.</exception>
    public BuffTag(string name)
    {
        var n = (name ?? "").Trim().ToLowerInvariant();
        if (!IsName(n)) throw new ArgumentException($"\"{name}\" is no buff tag: a word of letters, digits and -", nameof(name));
        _name = n;
    }

    /// <summary>The tag's name, lower case (<c>"poison"</c>); "" for <c>default</c>.</summary>
    public string Name => _name ?? "";

    /// <summary>True for <c>default</c>: no tag.</summary>
    public bool IsNone => _name is null;

    /// <summary>The tag as players read it, never null or empty: Kiln's name for a premade ("Poison"), else the name in words
    /// ("arcane-burn" is "Arcane Burn"); "No tag" for <c>default</c>.</summary>
    public string DisplayName => IsNone ? "No tag" : BuffTags.DisplayNameOf(Name);

    /// <summary>Poison: the game's Poisoned debuffs and Hemotoxin.</summary>
    public static readonly BuffTag Poison = new("poison");
    /// <summary>Fire: Burning, Ablaze, Burning Bright, Shroud Fire, Shroud Burn.</summary>
    public static readonly BuffTag Fire = new("fire");
    /// <summary>Frost: the Frost Slow debuffs.</summary>
    public static readonly BuffTag Frost = new("frost");
    /// <summary>Slow: a debuff that lowers movement speed (frost, mud, tar, bile).</summary>
    public static readonly BuffTag Slow = new("slow");
    /// <summary>Bleed: Bleeding.</summary>
    public static readonly BuffTag Bleed = new("bleed");
    /// <summary>Shroud: a debuff of the Shroud (Shroud Fatigue, In Deadly Shroud, Shroud Fire, the Fell Curse).</summary>
    public static readonly BuffTag Shroud = new("shroud");
    /// <summary>Stun: the game's Stunned marker (the stun itself is the hit's reaction).</summary>
    public static readonly BuffTag Stun = new("stun");
    /// <summary>Wet: Wet and Soaked.</summary>
    public static readonly BuffTag Wet = new("wet");

    /// <summary>A tag by name, as <see cref="BuffTag(string)"/>.</summary>
    public static implicit operator BuffTag(string name) => new(name);

    /// <summary>The name, or "" for <c>default</c>.</summary>
    public override string ToString() => Name;

    /// <summary><see cref="BuffTag(string)"/> that answers false instead of throwing.</summary>
    public static bool TryParse(string? name, out BuffTag tag)
    {
        tag = default;
        var n = (name ?? "").Trim().ToLowerInvariant();
        if (!IsName(n)) return false;
        tag = new BuffTag(n);
        return true;
    }

    private static bool IsName(string n) =>
        n.Length is > 0 and <= 64 && n.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-') && n.Any(char.IsAsciiLetter);
}

/// <summary>JSON: a tag is its name.</summary>
internal sealed class BuffTagJsonConverter : JsonConverter<BuffTag>
{
    public override BuffTag Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.String) throw new JsonException("a buff tag is a string: \"poison\"");
        var s = reader.GetString();
        return BuffTag.TryParse(s, out var t) ? t : throw new JsonException($"\"{s}\" is no buff tag: a word of letters, digits and -");
    }

    public override void Write(Utf8JsonWriter writer, BuffTag value, JsonSerializerOptions options) => writer.WriteStringValue(value.Name);
}

/// <summary>The tags of buffs: which buffs are poison, fire, frost, slow, bleed, shroud, stun or wet. Kiln's table is made from
/// the game's data (the attributes a buff's program lowers, such as movement speed for a slow, and the game's name each buff of a
/// family shares, such as the 16 Burning records), so every game buff of a kind has its tag; a buff the table does not list gets
/// the tags of its game name (a mod's clone of Poisoned is poison). The table names buffs by id, which a game update keeps: a
/// buff the update adds has no tag until Kiln's table has it (unless its name matches), and none is tagged wrongly. Mods add
/// their own: <see cref="Add"/>, <c>"buffTags"</c> in <c>blocks/*.json</c>, a status block's <c>tags</c>. Any thread. Since
/// 0.2.0-dev.32.37.</summary>
/// <example><code>
/// if (BuffTags.Has(GameBuffs.Ids.Poisoned_5f425faf, BuffTag.Poison)) ...
/// foreach (var b in Abilities.BuffsOf(player.Entity)) Log.Info($"{b.DisplayName}: {string.Join(", ", b.Tags)}");
/// await Abilities.RemoveBuffsTagged(player.Entity, BuffTag.Poison);   // an antidote of your own
/// </code></example>
public static class BuffTags
{
    private sealed class Added(BuffId buff, BuffTag tag, ModContext? owner) : IDisposable
    {
        public readonly BuffId Buff = buff;
        public readonly BuffTag Tag = tag;
        public readonly ModContext? Owner = owner;
        public Action? OnRetire;
        public void Dispose() => Remove(this);
    }

    private static readonly object Gate = new();
    private static readonly List<Added> Adds = new();
    private static readonly Lazy<Table> _table = new(Load);

    /// <param name="DataBuild">The game data build the table was made from (tools/bufftags/data/buffs.json's); null when it
    /// does not say.</param>
    internal sealed record Table(IReadOnlyDictionary<string, string> Names, IReadOnlyDictionary<string, BuffTag[]> ByName,
        IReadOnlyDictionary<uint, BuffTag[]> ByBuff, int? DataBuild = null);

    /// <summary>Kiln's table (the embedded buff-tags.json), read once.</summary>
    internal static Table Kiln => _table.Value;

    /// <summary>Tests: a buff's game name in English (null: <see cref="BuffId.DisplayNameIn"/> "en-us").</summary>
    internal static Func<uint, string?>? NameOverride;

    /// <summary>Every tag of <paramref name="buff"/>: Kiln's (from the game's data, or its game name's), then those mods
    /// added, each once. Empty for a buff with none and for <see cref="BuffId.None"/>.</summary>
    public static IReadOnlyList<BuffTag> Of(BuffId buff)
    {
        if (buff.IsNone) return [];
        var list = new List<BuffTag>(Base(buff.Value));
        lock (Gate)
            foreach (var a in Adds)
                if (a.Buff == buff && !list.Contains(a.Tag)) list.Add(a.Tag);
        return list;
    }

    /// <summary>True when <paramref name="buff"/> has <paramref name="tag"/>.</summary>
    public static bool Has(BuffId buff, BuffTag tag) => !tag.IsNone && Of(buff).Contains(tag);

    /// <summary>The tags Kiln names (<see cref="BuffTag.Poison"/> ... <see cref="BuffTag.Wet"/>), then every other tag a mod
    /// added, each once.</summary>
    public static IReadOnlyList<BuffTag> Known
    {
        get
        {
            var list = Kiln.Names.Keys.Select(k => new BuffTag(k)).ToList();
            lock (Gate)
                foreach (var a in Adds)
                    if (!list.Contains(a.Tag)) list.Add(a.Tag);
            return list;
        }
    }

    /// <summary>Every buff Kiln's table and the mods tag with <paramref name="tag"/> (a buff tagged only through its game name
    /// at run time, such as a mod's clone, is not listed: <see cref="Has"/> tells it).</summary>
    public static IReadOnlyList<BuffId> Tagged(BuffTag tag)
    {
        var list = new List<BuffId>();
        if (tag.IsNone) return list;
        foreach (var (id, tags) in Kiln.ByBuff)
            if (tags.Contains(tag)) list.Add(new BuffId(id));
        lock (Gate)
            foreach (var a in Adds)
                if (a.Tag == tag && !list.Contains(a.Buff)) list.Add(a.Buff);
        list.Sort((a, b) => a.Value.CompareTo(b.Value));
        return list;
    }

    /// <summary>Gives <paramref name="buff"/> the tag <paramref name="tag"/> (a game buff Kiln's table misses, a mod's own
    /// buff, a tag of the mod's own such as <c>"arcane"</c>). It holds until disposed or its mod unloads; Kiln's own tags
    /// stay. Any thread. Since 1.0, a call from a mod that has unloaded adds nothing: the handle it answers does
    /// nothing.</summary>
    /// <exception cref="ArgumentException"><paramref name="buff"/> is <see cref="BuffId.None"/> or <paramref name="tag"/> is
    /// <c>default</c>.</exception>
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static IDisposable Add(BuffId buff, BuffTag tag)
    {
        if (!ModContext.TryCallerOrRetired("BuffTags.Add", Assembly.GetCallingAssembly(), out var mod)) return NothingHandle.Instance;
        return Add(buff, tag, mod);
    }

    internal static IDisposable Add(BuffId buff, BuffTag tag, ModContext? owner)
    {
        if (buff.IsNone) throw new ArgumentException("buff id 0 names no buff", nameof(buff));
        if (tag.IsNone) throw new ArgumentException("no tag", nameof(tag));
        var a = new Added(buff, tag, owner);
        if (owner is null)
        {
            lock (Gate) Adds.Add(a);
            return a;
        }
        a.OnRetire = () => Remove(a);
        if (owner.TryRegister(() => { lock (Gate) Adds.Add(a); }, () => Remove(a), a.OnRetire)) return a;
        ModContext.LateCall("BuffTags.Add", owner);
        return NothingHandle.Instance;
    }

    private static void Remove(Added a)
    {
        lock (Gate)
            if (!Adds.Remove(a)) return;
        if (a.Owner is { } owner && a.OnRetire is { } retire) owner.Retiring -= retire;
    }

    /// <summary>Kiln's tags of a buff: the table's, else those of its game name.</summary>
    internal static BuffTag[] Base(uint id)
    {
        var t = Kiln;
        if (t.ByBuff.TryGetValue(id, out var tags)) return tags;
        string? name;
        try { name = NameOverride is { } f ? f(id) : new BuffId(id).DisplayNameIn("en-us"); }
        catch (Exception x) when (x is InvalidOperationException or ArgumentException or KilnUnavailableException) { name = null; }
        return name is not null && t.ByName.TryGetValue(name.Trim(), out var byName) ? byName : [];
    }

    internal static string DisplayNameOf(string name) =>
        Kiln.Names.TryGetValue(name, out var shown) ? shown
            : string.Join(' ', name.Split('-', StringSplitOptions.RemoveEmptyEntries).Select(w => char.ToUpperInvariant(w[0]) + w[1..]));

    internal static Table Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;
        var names = new Dictionary<string, string>();
        foreach (var p in r.GetProperty("tags").EnumerateObject()) names[p.Name] = p.Value.GetString() ?? p.Name;
        var byName = new Dictionary<string, BuffTag[]>(StringComparer.Ordinal);
        foreach (var p in r.GetProperty("names").EnumerateObject()) byName[p.Name] = Tags(p.Value);
        var byBuff = new Dictionary<uint, BuffTag[]>();
        foreach (var p in r.GetProperty("buffs").EnumerateObject())
            if (BuffId.TryParse(p.Name, out var id)) byBuff[id.Value] = Tags(p.Value);
        int? build = r.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object &&
                     data.TryGetProperty("build", out var b) && b.ValueKind == JsonValueKind.Number && b.TryGetInt32(out var n) ? n : null;
        return new Table(names, byName, byBuff, build);

        static BuffTag[] Tags(JsonElement e) => e.EnumerateArray().Select(x => new BuffTag(x.GetString()!)).ToArray();
    }

    private static Table Load()
    {
        using var s = typeof(BuffTags).Assembly.GetManifestResourceStream("Kiln.Abilities.buff-tags.json")
            ?? throw new InvalidOperationException("Kiln.Abilities has no buff-tags.json");
        using var reader = new StreamReader(s);
        return Parse(reader.ReadToEnd());
    }
}
