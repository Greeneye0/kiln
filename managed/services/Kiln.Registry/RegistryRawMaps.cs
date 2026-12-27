// SPDX-License-Identifier: MIT
// A raw map field (dev.32 R2d, buffs.configs): every config of an entry by the game's config id, each valued by its own kind
// on that entry. The raw tier: Kiln proves per game build that an edit of a key is read, written and taken back, never what a
// key means (that is the entry's program's, and differs per program). A key that is a named field's place on the entry (a
// buff's magnitude, its tick interval) is that field: the two names are one value, composed in one chain.
using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace Kiln.Registry;

/// <summary>The kind of a raw map key's value: the config's own type on that entry (one config id can be another kind on
/// another entry).</summary>
[Experimental("KILNX031", UrlFormat = "https://github.com/Kiln-Team/kiln/blob/main/docs/kiln/modding/registries/README.md")]
public enum RegistryRawKind
{
    /// <summary>A signed 32-bit whole number: a fraction is refused where the edit is written, never rounded.</summary>
    Sint32,
    /// <summary>An unsigned 32-bit whole number: a fraction is refused, never rounded.</summary>
    Uint32,
    /// <summary>A number.</summary>
    Float,
    /// <summary>A duration (seconds in data files).</summary>
    Time,
    /// <summary>True or false.</summary>
    Bool,
    /// <summary>One of the config's own value names, as the game names them (<see cref="RegistryRawValue.Values"/>).</summary>
    Enum,
    /// <summary>A reference (a buff, a template, an attribute): read, never written through the raw map.</summary>
    Reference,
    /// <summary>A scaled config: read, never written through the raw map.</summary>
    Scaled,
    /// <summary>Another kind (a material id, ...): read, never written through the raw map.</summary>
    Other,
}

/// <summary>One key of a raw map: the config id, its kind on the entry and its value.</summary>
[Experimental("KILNX031", UrlFormat = "https://github.com/Kiln-Team/kiln/blob/main/docs/kiln/modding/registries/README.md")]
public readonly record struct RegistryRawValue
{
    internal RegistryRawValue(uint key, RegistryRawKind kind, object? value, IReadOnlyList<string> values, string? named = null)
    {
        Key = key;
        Kind = kind;
        Value = value;
        Values = values;
        Named = named;
    }

    // the named field whose place this key is on the entry (the read's "field": "magnitude"), or null (review of R2d): the callback's
    // view keeps the two names one value
    internal string? Named { get; }

    /// <summary>The game's config id.</summary>
    public uint Key { get; }

    /// <summary>The config's kind on this entry.</summary>
    public RegistryRawKind Kind { get; }

    /// <summary>The value: a <see cref="long"/> (sint32, uint32), a <see cref="double"/> (float), a <see cref="TimeSpan"/> (time), a
    /// <see cref="bool"/>, a <see cref="string"/> (an enum's value name, a reference as text); a read-only kind's value as Kiln
    /// reads it.</summary>
    public object? Value { get; }

    /// <summary>An enum config's value names (the game's); empty for other kinds.</summary>
    public IReadOnlyList<string> Values { get; }

    /// <summary>Whether an edit can set it (every kind but a reference, a scaled config and another kind).</summary>
    public bool Writable => Kind is not (RegistryRawKind.Reference or RegistryRawKind.Scaled or RegistryRawKind.Other);

    /// <summary>The value as a number (sint32, uint32, float, a time in seconds); <see cref="InvalidOperationException"/> otherwise.</summary>
    public double Number => Value switch
    {
        long l => l,
        double d => d,
        TimeSpan t => t.TotalSeconds,
        _ => throw new InvalidOperationException($"the config {RegistryRawMap.KeyText(Key)} is a {Kind} config, not a number"),
    };

    /// <inheritdoc/>
    public override string ToString() => $"{RegistryRawMap.KeyText(Key)} ({Kind}) = {Value}";
}

/// <summary>A raw map field (<c>buffs.configs</c>): every config of an entry by the game's config id. Raw: Kiln proves on each
/// game build that an edit is read, written and taken back, never what a key means (that differs per program); use it at your
/// own risk, and prefer a named field (<see cref="BuffEntry.Magnitude"/>, <see cref="BuffTick.Interval"/>) where one fits. A key
/// that is a named field's place on the entry is that field: one value, the later edit wins, Conflicts shows both. An edit names
/// a key the entry carries; it adds none, except on a map that adds keys (<see cref="RegistryFieldSpec.AddsKeys"/>,
/// <c>items.configs</c>), where <see cref="Set(uint, double)"/> of a key the entry lacks adds the config.</summary>
[Experimental("KILNX031", UrlFormat = "https://github.com/Kiln-Team/kiln/blob/main/docs/kiln/modding/registries/README.md"), RegistryThreadOnly]
public sealed class RegistryRawMap : IReadOnlyCollection<RegistryRawValue>
{
    private readonly IRegistryCells _c;
    private readonly int _field;
    internal RegistryRawMap(IRegistryCells cells, int field, int index)
    {
        _ = index;  // a raw map is a top-level field (never in a list's elements)
        _c = cells;
        _field = field;
    }

    /// <summary>A config id as an edit names it: <c>0x</c> and 8 lower-case hex digits.</summary>
    public static string KeyText(uint key) => "0x" + key.ToString("x8", CultureInfo.InvariantCulture);

    /// <summary>A config id from its text (<c>0x765574f2</c>, any case); false when the text is not one.</summary>
    public static bool TryParseKey(string? text, out uint key)
    {
        key = 0;
        return text is { Length: 10 } && text[0] == '0' && (text[1] == 'x' || text[1] == 'X') &&
               uint.TryParse(text.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out key);
    }

    private IReadOnlyList<RegistryRawValue> Cells => _c.MapCells(_field);

    /// <summary>The config with this id, or null when the entry carries none.</summary>
    public RegistryRawValue? this[uint key]
    {
        get
        {
            foreach (var v in Cells)
                if (v.Key == key) return v;
            return null;
        }
    }

    /// <summary>The config ids the entry carries, in order.</summary>
    public IReadOnlyList<uint> Keys => Cells.Select(v => v.Key).ToArray();

    /// <summary>Whether the entry carries a config with this id.</summary>
    public bool Contains(uint key) => this[key] is not null;

    /// <inheritdoc/>
    public int Count => Cells.Count;

    /// <summary>Whether a key the entry lacks takes a number, which adds the config (<see cref="RegistryFieldSpec.AddsKeys"/>).</summary>
    public bool AddsKeys => RegistrySchema.Fields.FirstOrDefault(f => f.Id == _field)?.AddsKeys == true;

    /// <summary>Sets a number config (sint32, uint32: a whole number; float). An absolute edit, in the callback's pass. On a map that
    /// adds keys (<see cref="AddsKeys"/>), a key the entry lacks adds the config with this value: its kind is the game's for that id,
    /// and a fraction on a whole-number config is refused where the edit is written, never rounded.</summary>
    public void Set(uint key, double value)
    {
        if (!double.IsFinite(value)) throw new ArgumentException("a registry number is finite", nameof(value));
        var v = Writable(key, RegistryRawKind.Sint32, RegistryRawKind.Uint32, RegistryRawKind.Float);
        if (v.Kind != RegistryRawKind.Float && Math.Abs(value - Math.Round(value)) != 0)
            throw new ArgumentException($"the config {KeyText(key)} is a whole number ({v.Kind}); {value.ToString(CultureInfo.InvariantCulture)} is not one", nameof(value));
        _c.SetKey(_field, KeyText(key), value);
    }

    /// <summary>Adds <paramref name="amount"/> to a number config: a relative edit, composed as a data pack's <c>{"add": amount}</c>, so
    /// two mods' adds stack. It needs a number to change: a config the entry lacks refuses it where the edit is written (an absolute
    /// <see cref="Set(uint, double)"/> adds one), except a mod attribute's bonus on an item (<c>items.configs</c>, the key a mod
    /// attribute's id: Kiln's own value, from 0). Since 0.2.0-dev.32.37.</summary>
    public void Add(uint key, double amount)
    {
        if (!double.IsFinite(amount)) throw new ArgumentException("a registry number is finite", nameof(amount));
        if (this[key] is { } v && !v.Writable) throw new ArgumentException($"the config {KeyText(key)} is a {v.Kind} config: read, never written through the raw map", nameof(key));
        _c.AddKey(_field, KeyText(key), amount);
    }

    /// <summary>A mod attribute's bonus (items.configs): the key of <paramref name="key"/> (the attribute's id) recorded by its
    /// attribute key <paramref name="modKey"/> (EquipBonusRegistry); <paramref name="add"/>: a relative edit.</summary>
    internal void SetModKey(uint key, string modKey, double value, bool add)
    {
        if (!double.IsFinite(value)) throw new ArgumentException("a registry number is finite", nameof(value));
        _c.SetModKey(_field, KeyText(key), modKey, value, add);
    }

    /// <summary>Sets a time config.</summary>
    public void Set(uint key, TimeSpan value)
    {
        Writable(key, RegistryRawKind.Time);
        _c.SetKey(_field, KeyText(key), value);
    }

    /// <summary>Sets a bool config.</summary>
    public void Set(uint key, bool value)
    {
        Writable(key, RegistryRawKind.Bool);
        _c.SetKey(_field, KeyText(key), value);
    }

    /// <summary>Sets an enum config to one of its value names (<see cref="RegistryRawValue.Values"/>, the game's names).</summary>
    public void Set(uint key, string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        var v = Writable(key, RegistryRawKind.Enum);
        if (!v.Values.Contains(name)) throw new ArgumentException($"\"{name}\" is not one of the config {KeyText(key)}'s values ({string.Join(", ", v.Values)})", nameof(name));
        _c.SetKey(_field, KeyText(key), name);
    }

    private RegistryRawValue Writable(uint key, params RegistryRawKind[] kinds)
    {
        if (this[key] is null && AddsKeys && kinds.Contains(RegistryRawKind.Float))
            return new RegistryRawValue(key, RegistryRawKind.Float, null, Array.Empty<string>());  // attr-gear R2: an add, typed where it is written
        var v = this[key] ?? throw new ArgumentException($"the entry carries no config {KeyText(key)} (a raw map edits the configs an entry has; it adds none)", nameof(key));
        if (!v.Writable) throw new ArgumentException($"the config {KeyText(key)} is a {v.Kind} config: read, never written through the raw map", nameof(key));
        if (!kinds.Contains(v.Kind)) throw new ArgumentException($"the config {KeyText(key)} is a {v.Kind} config on this entry", nameof(key));
        return v;
    }

    /// <inheritdoc/>
    public IEnumerator<RegistryRawValue> GetEnumerator() => Cells.GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
