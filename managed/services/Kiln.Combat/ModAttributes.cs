// SPDX-License-Identifier: MIT
// Mods' own attributes (since 0.2.0-dev.32.37, owner goal 2 of the attribute wave): Attributes.Define, ModAttribute, the
// values per entity (kiln.combat.modattr on the server, the kiln:attributes channel on a joined client), formulas and the
// change event. Why a Kiln store and how the game's own perks, buffs and skills reach it: /dev32/out/attr-custom/SPIKE.md
// and kiln_combat_modattr.h. Docs: docs/kiln/services/attributes.md ("Mods' own attributes").
using System.Runtime.CompilerServices;
using System.Reflection;
using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Kiln;

/// <summary>How a mod attribute is shown and how its value is made (<see cref="Attributes.Define"/>). Since
/// 0.2.0-dev.32.37.</summary>
public sealed record ModAttributeOptions
{
    /// <summary>The name players see (the Kiln Attributes panel, tooltips). Null: made from the attribute's name
    /// (<c>"spell-echo"</c> is "Spell Echo").</summary>
    public string? DisplayName { get; init; }

    /// <summary>What it does, in a sentence, for the Kiln Attributes panel. Null: none.</summary>
    public string? Description { get; init; }

    /// <summary>What its number means and how it shows (<see cref="AttributeFormat.Points"/> also makes it whole:
    /// a modifier of it takes whole numbers). Default <see cref="AttributeFormat.Number"/>.</summary>
    public AttributeFormat Format { get; init; } = AttributeFormat.Number;

    /// <summary>The value every entity starts with: its Base slot before any modifier. Default 0.</summary>
    public double Default { get; init; }

    /// <summary>The lowest effective value (the clamp). Default: no limit.</summary>
    public double Min { get; init; } = double.NegativeInfinity;

    /// <summary>The highest effective value (the clamp). Default: no limit.</summary>
    public double Max { get; init; } = double.PositiveInfinity;

    /// <summary>Makes the effective value from other attributes (and this one's own slots): see
    /// <see cref="AttributeFormula"/>. Null: <c>clamp(Base × Multiplier + Adder, Min, Max)</c>, the game's own shape.</summary>
    public AttributeFormula? Formula { get; init; }

    /// <summary>Kiln clients get every player's value (the Kiln Attributes panel, your mod's client code). Default true.
    /// False keeps it on the server: a joined client then reads the default.</summary>
    public bool Replicated { get; init; } = true;

    /// <summary>Shown in the Kiln Attributes panel beside the game's Attributes screen. Default true.</summary>
    public bool Shown { get; init; } = true;
}

/// <summary>Makes a mod attribute's effective value: <c>i =&gt; i.Value + 0.01 * i.Get(GameAttributes.Strength)</c>. Runs on
/// the server's tick thread (about five times a second) for each player and each entity holding values of this attribute;
/// the result is clamped to <see cref="ModAttributeOptions.Min"/> and <see cref="ModAttributeOptions.Max"/>. Must not
/// throw (an exception is logged and the slots' value is used) and should not allocate. Since 0.2.0-dev.32.37.</summary>
public delegate double AttributeFormula(in AttributeFormulaInput input);

/// <summary>What an <see cref="AttributeFormula"/> works from. Valid inside the formula only. Since 0.2.0-dev.32.37.</summary>
public readonly ref struct AttributeFormulaInput
{
    internal AttributeFormulaInput(EntityId entity, ModAttribute attribute, double value)
    {
        Entity = entity;
        Attribute = attribute;
        Value = value;
    }

    /// <summary>The entity the value is for.</summary>
    public EntityId Entity { get; }

    /// <summary>The attribute whose value is made.</summary>
    public ModAttribute Attribute { get; }

    /// <summary>This attribute's own slots: <c>clamp(Base × Multiplier + Adder, Min, Max)</c>, what gear, buffs, perks and
    /// skills gave it.</summary>
    public double Value { get; }

    /// <summary>Another attribute of <see cref="Entity"/>: a mod attribute's effective value, or one of the game's (its
    /// current value on the server). 0 when the entity does not carry it.</summary>
    public double Get(AttributeId attribute) => ModAttributeRegistry.ReadAny(Entity, attribute.Value);
}

/// <summary>Which value of a <see cref="ModAttribute"/> a modifier changes or a read returns: the game's own "mod" shape,
/// <c>Value = clamp(Base × Multiplier + Adder)</c>. Since 0.2.0-dev.32.37.</summary>
public enum ModAttributeSlot
{
    /// <summary>The effective value (reads); a modifier of it changes <see cref="Adder"/>.</summary>
    Value = 0,
    /// <summary>The base: starts at the attribute's default; a modifier adds points to it.</summary>
    Base = 1,
    /// <summary>The multiplier of the base: starts at 1; a modifier of 0.1 makes the base count 10% more.</summary>
    Multiplier = 2,
    /// <summary>Added after the multiplier: starts at 0.</summary>
    Adder = 3,
}

/// <summary>One entity's values of a <see cref="ModAttribute"/> (<see cref="ModAttribute.GetValues"/>). Since
/// 0.2.0-dev.32.37.</summary>
/// <param name="Base">The Base slot.</param>
/// <param name="Multiplier">The Multiplier slot.</param>
/// <param name="Adder">The Adder slot.</param>
/// <param name="Slots"><c>clamp(Base × Multiplier + Adder, Min, Max)</c>.</param>
/// <param name="Value">The effective value: <paramref name="Slots"/>, or the formula's result.</param>
/// <param name="Own">True when the entity holds values of its own (else every field is the default).</param>
public readonly record struct ModAttributeValues(double Base, double Multiplier, double Adder, double Slots, double Value, bool Own);

/// <summary>
/// A mod's own attribute (<see cref="Attributes.Define"/>): a value every entity has, which the game's gear, buffs, food,
/// perks, talents and skill nodes grant exactly like its own attributes (<c>Stat.Of(attr)</c>,
/// <c>EquipBonus.Of(attr)</c>), and which mod code reads per player and turns into effects (Kiln.Combat's hooks:
/// <c>Combat.OnDamageCalculated</c>, <c>Combat.OnRelease</c>, costs, regeneration, <c>ActionSpeed</c>). Since
/// 0.2.0-dev.32.37.
/// </summary>
/// <remarks>
/// <para>Its ids are attribute ids like the game's (FNV-1a-32 of a GUID made from <see cref="Key"/>): one for the effective
/// value (<see cref="Id"/>, <see cref="Guid"/>) and one per slot. The server keeps the values; Kiln clients get every
/// player's value on Kiln's channel (<see cref="ModAttributeOptions.Replicated"/>); a vanilla client sees nothing, and every
/// effect still runs on the server. Nothing is saved: as with the game's own attributes, the values are rebuilt from the
/// gear, perks, buffs and skills that grant them when a world loads. A value code sets (<see cref="Add"/>,
/// <see cref="Set"/>) lasts while the entity is in the world: keep an accumulating value in your mod's data and set it again
/// when the player joins.</para>
/// <para>Not reached (the game reads these without its attribute natives): a <c>Scaled*ImpactConfig</c> whose source is a
/// mod attribute, and <c>applyDamage</c>'s <c>damageScaleAttribute</c>. The game's Attributes screen cannot show it: the
/// Kiln Attributes panel beside it does, on Kiln clients.</para>
/// </remarks>
/// <example><code>
/// var echo = Attributes.Define("spell-echo", new() { DisplayName = "Spell Echo", Format = AttributeFormat.Percent, Max = 1 });
/// var ring = Blocks.Define("echo-ring", new PerkBlock { Name = "Echoing", Modifies = { [Stat.Of(echo)] = 0.15 } });
/// Combat.OnDamageCalculated((ref DamageCalculation h) =&gt;
/// {
///     if (Random.Shared.NextDouble() &lt; echo.Get(h.Attacker)) h.Amount *= 2;
/// });
/// </code></example>
public sealed class ModAttribute
{
    private readonly uint[] _ids;
    private readonly Guid[] _guids;

    internal ModAttribute(string mod, string name, ModAttributeOptions o, ModContext? owner)
    {
        Mod = mod;
        Name = name;
        Key = mod + ":" + name;
        Options = o;
        Owner = owner;
        DisplayName = string.IsNullOrWhiteSpace(o.DisplayName) ? FromName(name) : o.DisplayName.Trim();
        _guids = new Guid[4];
        _ids = new uint[4];
        for (var s = 0; s < 4; s++)
        {
            _guids[s] = MakeGuid(Key, s);
            _ids[s] = AttributeId.Of(_guids[s]).Value;
        }
    }

    internal ModAttributeOptions Options { get; }
    internal ModContext? Owner { get; }
    internal int NativeIndex = -1;  // kiln.combat.modattr's index, -1 until defined there

    /// <summary>Its mod unloaded: no formula, no owner, not listed (<see cref="Attributes.Mods"/>, the panel). Its ids,
    /// name and values stay: gear and buffs that granted it take it back as they end, and a hot reload that defines it
    /// again takes it over.</summary>
    internal bool Retired { get; private init; }

    internal ModAttribute RetiredCopy() =>
        new(Mod, Name, Options with { Formula = null }, null) { Retired = true, NativeIndex = NativeIndex };

    /// <summary><c>&lt;mod&gt;:&lt;name&gt;</c>: the attribute's unique key (the mod that defined it, then its name).</summary>
    public string Key { get; }

    /// <summary>The id of the mod that defined it ("kiln" for Kiln's own).</summary>
    public string Mod { get; }

    /// <summary>The name it was defined under (<c>"spell-echo"</c>).</summary>
    public string Name { get; }

    /// <summary>The name players see; never null or empty.</summary>
    public string DisplayName { get; }

    /// <summary>What it does, for the Kiln Attributes panel; null when the mod gave none.</summary>
    public string? Description => Options.Description;

    /// <summary>What its number means and how it shows.</summary>
    public AttributeFormat Format => Options.Format;

    /// <summary>True when its modifiers take whole numbers (<see cref="AttributeFormat.Points"/>).</summary>
    public bool Whole => Options.Format == AttributeFormat.Points;

    /// <summary>The Base slot's start.</summary>
    public double Default => Options.Default;

    /// <summary>The lowest effective value.</summary>
    public double Min => Options.Min;

    /// <summary>The highest effective value.</summary>
    public double Max => Options.Max;

    /// <summary>True when a formula makes the effective value.</summary>
    public bool HasFormula => Options.Formula is not null;

    /// <summary>True when Kiln clients get every player's value (<see cref="ModAttributeOptions.Replicated"/>).</summary>
    public bool Replicated => Options.Replicated;

    /// <summary>True when the Kiln Attributes panel beside the character screen shows it
    /// (<see cref="ModAttributeOptions.Shown"/>).</summary>
    public bool Shown => Options.Shown;

    /// <summary>The effective value's id. Data and blocks that name this attribute (a <c>Stat</c>, a perk's
    /// AttributeReference) name it by <see cref="Guid"/>; a modifier of it changes the Adder slot.</summary>
    public AttributeId Id => new(_ids[0]);

    /// <summary>The GUID that names <see cref="Id"/> in game data and blocks (FNV-1a-32 of its bytes is <see cref="Id"/>).</summary>
    public Guid Guid => _guids[0];

    /// <summary>The id of one slot (<see cref="ModAttributeSlot.Value"/> is <see cref="Id"/>).</summary>
    public AttributeId IdOf(ModAttributeSlot slot) => new(_ids[SlotIndex(slot)]);

    /// <summary>The GUID of one slot, for a <c>Stat</c> or game data that changes that slot.</summary>
    public Guid GuidOf(ModAttributeSlot slot) => _guids[SlotIndex(slot)];

    /// <summary>The effective value for <paramref name="entity"/> (the default when it has none of its own). On the server
    /// or a host: the live value, also inside a game hook on a job thread. On a joined client: the last value the server
    /// sent (players' values only, when <see cref="ModAttributeOptions.Replicated"/>). Never waits.</summary>
    [AnyThread]
    public double Get(EntityId entity) => ModAttributeRegistry.Read(this, entity, ModAttributeSlot.Value);

    /// <summary>One slot's value for <paramref name="entity"/>, as <see cref="Get(EntityId)"/>.</summary>
    [AnyThread]
    public double Get(EntityId entity, ModAttributeSlot slot) => ModAttributeRegistry.Read(this, entity, slot);

    /// <summary>Every value of <paramref name="entity"/> (server or host; on a joined client the slots are the
    /// defaults and <c>Value</c> is the server's).</summary>
    [AnyThread]
    public ModAttributeValues GetValues(EntityId entity) => ModAttributeRegistry.Values(this, entity);

    /// <summary>Adds <paramref name="delta"/> to a slot of <paramref name="entity"/> (default the Adder): a change from
    /// code that lasts while the entity is in the world, on top of what gear, buffs and skills grant. Returns the slot's
    /// value after.</summary>
    /// <exception cref="InvalidOperationException">Not on the server, or kiln.combat.modattr is not there (the message says
    /// why), or 4096 entities already hold values.</exception>
    [ServerOnly, TickThreadOnly]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public double Add(EntityId entity, double delta, ModAttributeSlot slot = ModAttributeSlot.Adder) =>
        ModAttributeRegistry.Change(this, entity, slot, ModAttributeNative.OpAdd, delta, nameof(Add), Assembly.GetCallingAssembly());

    /// <summary>Sets a slot of <paramref name="entity"/> (default the Base) to <paramref name="value"/>, as
    /// <see cref="Add"/>. Returns the slot's value after. A mod that has unloaded changes nothing (both, since 1.0): the
    /// value is answered as it is.</summary>
    [ServerOnly, TickThreadOnly]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public double Set(EntityId entity, double value, ModAttributeSlot slot = ModAttributeSlot.Base) =>
        ModAttributeRegistry.Change(this, entity, slot, ModAttributeNative.OpSet, value, nameof(Set), Assembly.GetCallingAssembly());

    /// <summary><paramref name="value"/> as the game's Attributes screen would show it in <see cref="Format"/> ("+15%",
    /// "12").</summary>
    public string DisplayValue(double value) => AttributeFormats.Display(Format, value);

    /// <summary>The effective value's id.</summary>
    public static implicit operator AttributeId(ModAttribute attribute) => attribute.Id;

    /// <summary>"Spell Echo (mymod:spell-echo, 0x1a2b3c4d)".</summary>
    public override string ToString() => $"{DisplayName} ({Key}, {Id})";

    internal static int SlotIndex(ModAttributeSlot slot) =>
        slot is >= ModAttributeSlot.Value and <= ModAttributeSlot.Adder ? (int)slot : throw new ArgumentOutOfRangeException(nameof(slot));

    // A GUID made from the key and the slot (RFC 4122 version 5 in Kiln's namespace), so every side and every start gives
    // the same ids without any table.
    private static readonly Guid Namespace = new("6c1a7d2e-93b4-4f0a-8e55-2b9d4c7f1a30");

    internal static Guid MakeGuid(string key, int slot)
    {
        Span<byte> ns = stackalloc byte[16];
        Namespace.TryWriteBytes(ns, bigEndian: true, out _);
        var name = Encoding.UTF8.GetBytes("kiln-attribute/" + key + "#" + slot.ToString(CultureInfo.InvariantCulture));
        var buf = new byte[16 + name.Length];
        ns.CopyTo(buf);
        name.CopyTo(buf, 16);
        Span<byte> h = stackalloc byte[20];
        SHA1.HashData(buf, h);
        h[6] = (byte)((h[6] & 0x0f) | 0x50);
        h[8] = (byte)((h[8] & 0x3f) | 0x80);
        return new Guid(h[..16], bigEndian: true);
    }

    /// <summary>A key as data names a mod attribute, <c>&lt;mod&gt;:&lt;name&gt;</c> or <c>&lt;mod&gt;:&lt;name&gt;:&lt;slot&gt;</c>
    /// (base, multiplier, adder): its <paramref name="key"/> (lower case) and slot, whether or not it is defined yet (its ids
    /// come from the key alone: a data file is read before mod code runs).</summary>
    internal static bool TryParseKey(string? text, out string key, out ModAttributeSlot slot)
    {
        key = "";
        slot = ModAttributeSlot.Value;
        if (string.IsNullOrEmpty(text)) return false;
        var parts = text.Trim().ToLowerInvariant().Split(':');
        if (parts.Length is < 2 or > 3 || !ValidMod(parts[0]) || !ModAttributeRegistry.ValidName(parts[1])) return false;
        if (parts.Length == 3)
        {
            if (parts[2] is not ("base" or "multiplier" or "adder")) return false;
            slot = Enum.Parse<ModAttributeSlot>(parts[2], ignoreCase: true);
        }
        key = parts[0] + ":" + parts[1];
        return true;

        static bool ValidMod(string m)
        {
            if (m.Length is 0 or > 64) return false;
            foreach (var c in m)
                if (!(char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '-' or '_' or '.')) return false;
            return true;
        }
    }

    internal static string FromName(string name) =>
        string.Join(' ', name.Split(['-', '_', '.'], StringSplitOptions.RemoveEmptyEntries)
            .Select(w => char.ToUpperInvariant(w[0]) + w[1..]));
}

/// <summary>A mod attribute's effective value changed for an entity (<see cref="ModAttribute"/>): gear put on or taken
/// off, a buff that started or ended, a skill, a formula's inputs, code. On the server (and a host) every entity; on a
/// joined client the players' values the server sent. Posted on the tick thread at the start of the step after the
/// change, once per entity, attribute and step (the newest value). Built only while someone subscribes. Since
/// 0.2.0-dev.32.37.</summary>
public sealed class ModAttributeChangedEvent : KilnEvent, IEntityEvent
{
    internal ModAttributeChangedEvent(EntityId entity, ModAttribute attribute, double value)
    {
        Entity = entity;
        Attribute = attribute;
        Value = value;
    }

    /// <summary>The entity.</summary>
    public EntityId Entity { get; }

    /// <summary>The attribute.</summary>
    public ModAttribute Attribute { get; }

    /// <summary>The effective value now.</summary>
    public double Value { get; }

    /// <summary>Whether the event is about <paramref name="entity"/>.</summary>
    public bool Involves(EntityId entity) => !entity.IsNone && entity == Entity;

    /// <summary>"Spell Echo of 1: 15%".</summary>
    public override string ToString() => $"{Attribute.DisplayName} of {Entity}: {Attribute.DisplayValue(Value)}";
}

public static partial class Attributes
{
    /// <summary>
    /// Defines a mod attribute (or, for the same name, defines it again with new options: its ids and every value stay).
    /// Its key is <c>&lt;your mod's id&gt;:&lt;name&gt;</c>, so names never clash between mods. Call it when your mod
    /// loads, before blocks that grant it. Since 0.2.0-dev.32.37.
    /// </summary>
    /// <remarks>A define made with no mod on the thread (the mod's own thread or timer) keeps the key it had before 1.0,
    /// <c>kiln:&lt;name&gt;</c>, so saved values stay; since 1.0 it is the mod's (it goes at its unload) and
    /// <c>&lt;your mod's id&gt;:&lt;name&gt;</c> finds it too. A mod that has unloaded defines nothing: the attribute it gets
    /// is registered nowhere.</remarks>
    /// <param name="name">Lower-case letters, digits, <c>-</c>, <c>_</c> and <c>.</c>, starting with a letter
    /// (<c>"spell-echo"</c>).</param>
    /// <param name="options">How it is shown and made; null for the defaults (a number starting at 0, no limits).</param>
    /// <returns>The attribute: pass it to <c>Stat.Of</c> and <c>EquipBonus.Of</c>, read it with
    /// <see cref="ModAttribute.Get(EntityId)"/>.</returns>
    /// <exception cref="ArgumentException">A bad name, <c>Min &gt; Max</c>, a default that is not a finite number, or
    /// another mod attribute (or one of the game's) already has one of its ids.</exception>
    /// <exception cref="InvalidOperationException">256 mod attributes are defined already.</exception>
    [AnyThread]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static ModAttribute Define(string name, ModAttributeOptions? options = null) =>
        ModAttributeRegistry.Define(name, options ?? new ModAttributeOptions(), Assembly.GetCallingAssembly());

    /// <summary>Every mod attribute of the mods loaded now, in the order they were defined (a mod that unloads takes its
    /// own out). Since 0.2.0-dev.32.37.</summary>
    [AnyThread]
    public static IReadOnlyList<ModAttribute> Mods => ModAttributeRegistry.All;

    /// <summary>The mod attribute with this key (<c>"mymod:spell-echo"</c>); null when none. Since 0.2.0-dev.32.37.</summary>
    [AnyThread]
    public static ModAttribute? FindMod(string key) => ModAttributeRegistry.ByKey(key);

    /// <summary>The mod attribute with this id (its effective value's or one of its slots'); null when none. Since
    /// 0.2.0-dev.32.37.</summary>
    [AnyThread]
    public static ModAttribute? FindMod(AttributeId id) => ModAttributeRegistry.ById(id.Value)?.Attribute;

    /// <summary>The value of a mod attribute's id for <paramref name="entity"/>, as <see cref="ModAttribute.Get(EntityId, ModAttributeSlot)"/>
    /// reads it (the effective value for its <see cref="ModAttribute.Id"/>, a slot for a slot's id); null when the id is no
    /// mod attribute's (one of the game's). Any thread, never waits. Since 0.2.0-dev.32.37.</summary>
    [AnyThread]
    public static double? ModValue(EntityId entity, AttributeId id) =>
        ModAttributeRegistry.ById(id.Value) is { } m ? ModAttributeRegistry.Read(m.Attribute, entity, m.Slot) : null;
}

/// <summary>The registry of mod attributes, the tick pump (native definitions, formulas, changes) and the client
/// cache.</summary>
internal static unsafe class ModAttributeRegistry
{
    private static readonly object Lock = new();
    private static volatile ModAttribute[] _all = [];
    private static readonly ConcurrentDictionary<string, ModAttribute> Keys = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<uint, (ModAttribute Attribute, ModAttributeSlot Slot)> Ids = new();
    // "<mod>:<name>" of an attribute keyed "kiln:<name>" because its mod defined it with no mod on the thread (Define)
    private static readonly ConcurrentDictionary<string, string> Aliases = new(StringComparer.Ordinal);
    // Lock: "kiln:<name>" defined by several (mods with no mod on the thread, Kiln): the ones under the one in force, oldest first
    private static readonly Dictionary<string, List<ModAttribute>> Under = new(StringComparer.Ordinal);
    private static ModAttribute?[] _byIndex = new ModAttribute?[ModAttributeNative.Max];  // native index -> attribute
    private static readonly List<ModAttribute> Pending = new();  // Lock: waiting for the native definition (tick)
    private static IDisposable? _tick;
    private static readonly ModAttributeNative.Change[] ChangeBuf = new ModAttributeNative.Change[256];
    private static uint[] _entityBuf = new uint[256];
    private static long _steps;
    private static int _formulaFaults;
    private static readonly HashSet<ModContext> Watched = new();  // Lock: mods whose unload retires their attributes

    /// <summary>(entity, id) -> the value the server sent (joined client).</summary>
    internal static readonly ConcurrentDictionary<ulong, float> Remote = new();

    /// <summary>The game's attributes for formulas: (entity, id) -> value, null when the entity does not carry it: any of
    /// the game's attributes through kiln.attributes (<see cref="AttributeValues.Read"/>), the pools through kiln.combat
    /// where kiln.attributes is not ready.</summary>
    internal static Func<EntityId, uint, double?> GameReader = static (e, id) =>
    {
        try
        {
            if (AttributeValues.Available) return AttributeValues.Read(e, new AttributeId(id))?.Value;
            return Attributes.Get(e, id) is { } r ? r.Current : null;
        }
        catch (Exception)
        {
            return null;
        }
    };

    /// <summary>True on a joined client: values come from the server.</summary>
    internal static Func<bool> IsJoinedClient = static () => ActionSpeedState.IsJoinedClient();

    static ModAttributeRegistry()
    {
        // this side's definitions; on a joined client also the names its server sent with the item bonus table (ModAttributeItems:
        // a server-side mod's attribute, which this client never defines, named as the server names it)
        ModAttributeNames.Resolver = static (id, _) =>
            Ids.TryGetValue(id, out var x)
                ? (x.Slot == ModAttributeSlot.Value ? x.Attribute.DisplayName : $"{x.Attribute.DisplayName} ({x.Slot})", DisplayNameSource.Mod)
                : ModAttributeItems.RemoteNames.TryGetValue(id, out var r)
                    ? (r.Slot == ModAttributeSlot.Value ? r.DisplayName : $"{r.DisplayName} ({r.Slot})", DisplayNameSource.Mod)
                    : null;
        ModAttributeNames.Identity = static id =>
            Ids.TryGetValue(id, out var x)
                ? (x.Slot == ModAttributeSlot.Value ? x.Attribute.Key : x.Attribute.Key + ":" + x.Slot.ToString().ToLowerInvariant(),
                    x.Attribute.GuidOf(x.Slot), x.Attribute.Format)
                : ModAttributeItems.RemoteNames.TryGetValue(id, out var r)
                    ? (r.Slot == ModAttributeSlot.Value ? r.Key : r.Key + ":" + r.Slot.ToString().ToLowerInvariant(), r.Guid, r.Format)
                    : null;
    }

    public static IReadOnlyList<ModAttribute> All => _all;
    public static ModAttribute? ByKey(string? key) =>
        key is null ? null
        : Keys.TryGetValue(key, out var a) ? a
        : Aliases.TryGetValue(key, out var filed) && Keys.TryGetValue(filed, out a) ? a : null;
    public static (ModAttribute Attribute, ModAttributeSlot Slot)? ById(uint id) => Ids.TryGetValue(id, out var x) ? x : null;

    internal static bool ValidName(string name)
    {
        if (name.Length is 0 or > 64 || !char.IsAsciiLetterLower(name[0])) return false;
        foreach (var c in name)
            if (!(char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '-' or '_' or '.')) return false;
        return true;
    }

    public static ModAttribute Define(string name, ModAttributeOptions o, Assembly? calling = null)
    {
        const string api = "Attributes.Define";
        if (!ModContext.TryCallerOrRetired(api, calling, out var owner, o.Formula)) return Unregistered(owner, name, o);
        ArgumentNullException.ThrowIfNull(name);
        name = name.Trim();
        if (!ValidName(name))
            throw new ArgumentException($"'{name}' is not a mod attribute name: lower-case letters, digits, '-', '_' and '.', starting with a letter", nameof(name));
        if (double.IsNaN(o.Min) || double.IsNaN(o.Max) || o.Min > o.Max)
            throw new ArgumentException($"{name}: Min ({o.Min}) must not be above Max ({o.Max})", "options");
        if (!double.IsFinite(o.Default)) throw new ArgumentException($"{name}: Default must be a finite number", "options");
        if (!Enum.IsDefined(o.Format)) throw new ArgumentException($"{name}: {o.Format} is not an AttributeFormat", "options");
        var id = owner?.Info.Id is { Length: > 0 } own ? own.ToLowerInvariant() : null;
        // With no mod on the thread 0.2.0-dev.33.23 keyed it "kiln:<name>": its saved values, and the data that names it,
        // are under that key. It keeps it; the mod owns it (it goes at its unload) and "<mod>:<name>" finds it too.
        var asKilns = ModContext.FiledAsKilns(owner);
        var mod = !asKilns && id is not null ? id : "kiln";
        var a = new ModAttribute(mod, name, o, owner);
        lock (Lock)
        {
            Keys.TryGetValue(a.Key, out var old);
            for (var s = 0; s < 4; s++)
            {
                var sid = a.IdOf((ModAttributeSlot)s).Value;
                if (Ids.TryGetValue(sid, out var other) && other.Attribute.Key != a.Key)
                    throw new ArgumentException($"{a.Key}: its id 0x{sid:x8} is {other.Attribute.Key}'s already: choose another name", nameof(name));
                if (KnownGameId(sid))
                    throw new ArgumentException($"{a.Key}: its id 0x{sid:x8} is one of the game's attributes: choose another name", nameof(name));
            }
            if (old is null && Keys.Count >= ModAttributeNative.Max)
                throw new InvalidOperationException($"{a.Key}: {ModAttributeNative.Max} mod attributes are defined already");
            if (ModContext.LateCall(api, owner)) return old ?? a;  // the retired instance: the checks, then nothing
            if (a.Owner is not null && !Watch(a.Owner))
            {
                ModContext.LateCall(api, a.Owner);
                return old ?? a;
            }
            // another's of that key (another mod's, or Kiln's own) is kept under this one: this mod's unload gives it back
            Forget(a.Key, a.Owner);
            if (mod == "kiln" && old is { Retired: false } && !ReferenceEquals(old.Owner, a.Owner))
            {
                if (!Under.TryGetValue(a.Key, out var others)) Under[a.Key] = others = [];
                others.Add(old);
            }
            if (old is not null) a.NativeIndex = old.NativeIndex;
            Put(a);
            // a retired one (its mod unloaded) is no longer listed: defining it again (a hot reload) lists it again
            _all = Array.Exists(_all, x => x.Key == a.Key) ? _all.Select(x => x.Key == a.Key ? a : x).ToArray() : [.. _all, a];
            Pending.Add(a);
            if (asKilns && id is not null) Aliases[id + ":" + name] = a.Key;
            _tick ??= ServiceTick.Add("kiln mod attributes", static (in TickInfo t) => Pump(t.Step));
        }
        ModAttributeRelay.Start();
        if (OnTickThread()) DefinePending();
        return a;
    }

    // under Lock: the definition in force under its key; one of that key that waits for the native is dropped
    private static void Put(ModAttribute a)
    {
        Keys[a.Key] = a;
        for (var s = 0; s < 4; s++) Ids[a.IdOf((ModAttributeSlot)s).Value] = (a, (ModAttributeSlot)s);
        if (a.NativeIndex >= 0) _byIndex[a.NativeIndex] = a;
        Pending.RemoveAll(p => p.Key == a.Key);
    }

    // under Lock: the owner's definition kept under another's of that key
    private static void Forget(string key, ModContext? owner)
    {
        if (!Under.TryGetValue(key, out var others)) return;
        others.RemoveAll(x => ReferenceEquals(x.Owner, owner));
        if (others.Count == 0) Under.Remove(key);
    }

    // What a late call gets: the attribute defined under that key, else one registered nowhere.
    private static ModAttribute Unregistered(ModContext? owner, string? name, ModAttributeOptions o)
    {
        var mod = owner?.Info.Id is { Length: > 0 } id ? id.ToLowerInvariant() : "kiln";
        name = name?.Trim() ?? "";
        return ByKey(mod + ":" + name) ?? new ModAttribute(mod, name, o, null);
    }

    // under Lock. False for a mod that has unloaded: nothing is kept for it (its cleanup would never run)
    private static bool Watch(ModContext owner)
    {
        if (Watched.Contains(owner)) return !owner.Gone;
        if (!owner.TryOnRetiring(() => Retire(owner))) return false;
        Watched.Add(owner);
        return true;
    }

    /// <summary>The mod unloads (after its OnUnload): its attributes lose their formula (code of the unloading mod) and
    /// their owner, and leave <see cref="Attributes.Mods"/> and the panel. Their values stay with the entities: the gear and
    /// buffs that granted them take them back as they end, and a hot reload's Define takes them over again. Where another mod
    /// (or Kiln) defined the same key before, that definition is in force again.</summary>
    internal static void Retire(ModContext owner)
    {
        lock (Lock)
        {
            Watched.Remove(owner);
            foreach (var key in Under.Keys.ToArray()) Forget(key, owner);
            var listed = new List<ModAttribute>(_all.Length);
            foreach (var a in _all)
            {
                if (!ReferenceEquals(a.Owner, owner))
                {
                    listed.Add(a);
                }
                else if (Under.TryGetValue(a.Key, out var others))
                {
                    var back = others[^1];
                    Forget(a.Key, back.Owner);
                    back.NativeIndex = a.NativeIndex;
                    Put(back);
                    Pending.Add(back);  // the native has the unloading mod's default and limits
                    listed.Add(back);
                }
                else
                {
                    var r = a.RetiredCopy();
                    Put(r);
                    if (a.HasFormula) Pending.Add(r);  // the native definition without its formula: the slots' value again
                }
            }
            _all = [.. listed];
        }
        if (OnTickThread()) DefinePending();
    }

    /// <summary>One of the game's attribute ids (<see cref="GameAttributes"/>, the catalog): a mod attribute never takes one.</summary>
    internal static Func<uint, bool> KnownGameId = static id => GameAttributes.Find(new AttributeId(id)) is not null;

    private static bool OnTickThread()
    {
        try
        {
            return Game.IsTickThread;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>Tick: hands waiting definitions to kiln.combat.modattr.</summary>
    internal static void DefinePending()
    {
        ModAttribute[] todo;
        lock (Lock)
        {
            if (Pending.Count == 0) return;
            todo = Pending.ToArray();
        }
        var t = ModAttributeNative.T;
        if (t == null || t->Define == null) return;  // values stay the defaults; the capability row says why
        foreach (var a in todo)
        {
            var d = new ModAttributeNative.Def
            {
                Size = (uint)sizeof(ModAttributeNative.Def),
                Root = a.IdOf(ModAttributeSlot.Value).Value,
                Base = a.IdOf(ModAttributeSlot.Base).Value,
                Multiplier = a.IdOf(ModAttributeSlot.Multiplier).Value,
                Adder = a.IdOf(ModAttributeSlot.Adder).Value,
                Default = (float)a.Default,
                Min = (float)a.Min,
                MaxValue = (float)a.Max,
                Flags = (a.Whole ? ModAttributeNative.FlagWhole : 0) | (a.HasFormula ? ModAttributeNative.FlagFormula : 0) |
                        (a.Options.Replicated ? ModAttributeNative.FlagReplicated : 0),
            };
            uint index = 0;
            var first = a.NativeIndex < 0;
            var rc = t->Define(0, &d, &index);
            if (rc == ModAttributeNative.ErrWrongThread) return;  // the next tick
            // the ids a data pack names (an item bonus is items.configs.0x<id>, lane modattr-equip), once per attribute and process
            if (rc == ModAttributeNative.Ok && first)
                ModAttributeLog.Info($"{a.Key}: ids 0x{d.Root:x8} (value; an item bonus is the items registry's configs.0x{d.Root:x8}), " +
                                     $"0x{d.Base:x8} (base), 0x{d.Multiplier:x8} (multiplier), 0x{d.Adder:x8} (adder)");
            lock (Lock)
            {
                Pending.Remove(a);
                if (rc == ModAttributeNative.Ok && index < ModAttributeNative.Max)
                {
                    a.NativeIndex = (int)index;
                    _byIndex[index] = ByKey(a.Key) ?? a;
                }
            }
            if (rc != ModAttributeNative.Ok) ModAttributeLog.Warn($"{a.Key}: kiln.combat.modattr refused it ({rc}): its values stay the default");
        }
    }

    // ---- reads (any thread) ----

    public static double Read(ModAttribute a, EntityId entity, ModAttributeSlot slot)
    {
        var id = a.IdOf(slot).Value;
        if (IsJoinedClient())
        {
            if (slot == ModAttributeSlot.Value && Remote.TryGetValue(RemoteKey(entity.Value, id), out var v)) return v;
            return DefaultOf(a, slot);
        }
        var t = ModAttributeNative.T;
        float f;
        if (t != null && t->Get != null && t->Get(entity.Value, id, &f) == ModAttributeNative.Ok) return f;
        return DefaultOf(a, slot);
    }

    public static ModAttributeValues Values(ModAttribute a, EntityId entity)
    {
        var t = ModAttributeNative.T;
        if (!IsJoinedClient() && t != null && t->Slots != null && a.NativeIndex >= 0)
        {
            var v = new ModAttributeNative.Value { Size = (uint)sizeof(ModAttributeNative.Value) };
            if (t->Slots(entity.Value, (uint)a.NativeIndex, &v) == ModAttributeNative.Ok)
                return new(v.Base, v.Multiplier, v.Adder, v.Inner, v.Effective, v.Own != 0);
        }
        var d = DefaultOf(a, ModAttributeSlot.Value);
        var value = IsJoinedClient() ? Read(a, entity, ModAttributeSlot.Value) : d;
        return new(a.Default, 1, 0, d, value, false);
    }

    /// <summary>A mod attribute's value, or the game's (formulas).</summary>
    public static double ReadAny(EntityId entity, uint id)
    {
        if (ById(id) is { } m) return Read(m.Attribute, entity, m.Slot);
        return GameReader(entity, id) ?? 0;
    }

    internal static double DefaultOf(ModAttribute a, ModAttributeSlot slot) => slot switch
    {
        ModAttributeSlot.Base => a.Default,
        ModAttributeSlot.Multiplier => 1,
        ModAttributeSlot.Adder => 0,
        _ => Math.Clamp((double)(float)a.Default, a.Min, a.Max),
    };

    internal static ulong RemoteKey(uint entity, uint id) => (ulong)entity << 32 | id;

    // ---- writes (tick, server) ----

    public static double Change(ModAttribute a, EntityId entity, ModAttributeSlot slot, uint op, double operand, string api,
        Assembly calling)
    {
        ModAttribute.SlotIndex(slot);
        if (entity.IsNone) throw new ArgumentException("no entity", nameof(entity));
        if (!double.IsFinite(operand)) throw new ArgumentException($"{operand} is not a finite number", nameof(operand));
        if (IsJoinedClient()) throw new InvalidOperationException($"{a.Key}.{api}: values live on the server; a joined client reads what it sends");
        var t = ModAttributeNative.T;
        if (t == null || t->ChangeValue == null) throw new InvalidOperationException($"{a.Key}.{api}: {ModAttributeNative.Missing}");
        // the change stays as long as the entity does: a gone mod makes none
        if (ModContext.LateFromMod(api == nameof(ModAttribute.Add) ? "ModAttribute.Add" : "ModAttribute.Set", calling) is not null)
            return Read(a, entity, slot);
        DefinePending();
        float after;
        var rc = t->ChangeValue(Services.CallerOwner, entity.Value, a.IdOf(slot).Value, op, (float)operand, &after);
        return rc switch
        {
            ModAttributeNative.Ok => after,
            ModAttributeNative.ErrWrongThread => throw new InvalidOperationException($"{a.Key}.{api}: call it on the tick thread"),
            ModAttributeNative.ErrBufferTooSmall => throw new InvalidOperationException($"{a.Key}.{api}: {ModAttributeNative.MaxEntities} entities hold mod attribute values already"),
            ModAttributeNative.ErrNotFound => throw new InvalidOperationException($"{a.Key}.{api}: not defined in kiln.combat.modattr yet (it is at the next tick)"),
            _ => throw new ArgumentException($"{a.Key}.{api}: refused ({rc})"),
        };
    }

    // ---- the tick ----

    private static void Pump(ulong step)
    {
        DefinePending();
        if (IsJoinedClient())
        {
            PostRemoteChanges();
            return;
        }
        var t = ModAttributeNative.T;
        if (t == null) return;
        _steps++;
        if (_steps % 5 == 0) RunFormulas(t);
        if (t->Changes == null) return;
        var watched = Events.HasSubscribers<ModAttributeChangedEvent>();
        fixed (ModAttributeNative.Change* buf = ChangeBuf)
        {
            for (var round = 0; round < 64; round++)
            {
                var n = t->Changes(buf, (uint)ChangeBuf.Length);
                if (n == 0) break;
                for (var i = 0; i < n; i++)
                {
                    var c = buf[i];
                    if (c.Index >= _byIndex.Length || _byIndex[c.Index] is not { } a) continue;
                    if (a.Options.Replicated) ModAttributeRelay.Queue(c.Entity, a.Id.Value, c.Value);
                    if (watched) Events.Post(new ModAttributeChangedEvent(new EntityId(c.Entity), a, c.Value));
                }
                if (n < ChangeBuf.Length) break;
            }
        }
        ModAttributeRelay.Flush(step);
    }

    private static void RunFormulas(ModAttributeNative.Table* t)
    {
        if (t->SetEffective == null || t->Slots == null) return;
        ModAttribute[] all = _all;
        var any = false;
        foreach (var a in all) any |= a.HasFormula && a.NativeIndex >= 0;
        if (!any) return;
        // every player, and every entity holding values of its own
        var n = t->Entities != null ? t->Entities(null, 0) : 0;
        if (n > _entityBuf.Length) _entityBuf = new uint[Math.Max(n, _entityBuf.Length * 2)];
        fixed (uint* eb = _entityBuf) n = t->Entities != null ? t->Entities(eb, (uint)_entityBuf.Length) : 0;
        IReadOnlyList<Player> players;
        try
        {
            players = Players.All;
        }
        catch (Exception)
        {
            players = [];
        }
        foreach (var a in all)
        {
            if (a.Options.Formula is not { } f || a.NativeIndex < 0) continue;
            for (var i = 0; i < players.Count; i++) Evaluate(t, a, f, players[i].Entity.Value);
            for (var i = 0; i < n && i < _entityBuf.Length; i++)
                if (_entityBuf[i] > 1023) Evaluate(t, a, f, _entityBuf[i]);
        }
    }

    private static void Evaluate(ModAttributeNative.Table* t, ModAttribute a, AttributeFormula f, uint entity)
    {
        var v = new ModAttributeNative.Value { Size = (uint)sizeof(ModAttributeNative.Value) };
        if (t->Slots(entity, (uint)a.NativeIndex, &v) != ModAttributeNative.Ok) return;
        double result;
        if (ModContext.Skips("ModAttributeOptions.Formula", a.Owner)) return;  // a gone mod runs none of its code: the slot keeps its value
        using var admission = ModAttribution.Admit(a.Owner);
        if (admission.Refused) return;
        var outer = ModAttribution.Capture();
        outer.SwitchTo(a.Owner);
        try
        {
            result = f(new AttributeFormulaInput(new EntityId(entity), a, v.Inner));
        }
        catch (Exception e)
        {
            if (Interlocked.Increment(ref _formulaFaults) <= 5) ModAttributeLog.Warn($"{a.Key}: its formula threw for entity {entity}: {e.Message}");
            result = v.Inner;
        }
        finally
        {
            outer.Restore();
        }
        if (!double.IsFinite(result)) result = v.Inner;
        t->SetEffective(entity, (uint)a.NativeIndex, (float)result);
    }

    // ---- the client ----

    private static readonly ConcurrentQueue<(uint Entity, uint Id, float Value)> RemoteChanged = new();

    /// <summary>Joined client (the network's thread): values the server sent. The change events follow at the next
    /// tick. Only players' values (entities 1..1023) and at most <see cref="ModAttributeRelay.MaxRemote"/> pairs are kept.</summary>
    internal static void ApplyRemote(ReadOnlySpan<(uint Entity, uint Id, float Value)> values)
    {
        foreach (var (e, id, v) in values)
        {
            if (e is 0 or > 1023 || id == 0) continue;
            var k = RemoteKey(e, id);
            if (Remote.TryGetValue(k, out var was))
            {
                if (was.Equals(v)) continue;
            }
            else if (Remote.Count >= ModAttributeRelay.MaxRemote) continue;
            Remote[k] = v;
            if (RemoteChanged.Count < ModAttributeRelay.MaxValues) RemoteChanged.Enqueue((e, id, v));
        }
        lock (Lock) _tick ??= ServiceTick.Add("kiln mod attributes", static (in TickInfo t) => Pump(t.Step));
    }

    /// <summary>The client left its server: what it sent is forgotten (the next server's entities are others).</summary>
    internal static void ForgetRemote()
    {
        Remote.Clear();
        RemoteChanged.Clear();
    }

    private static void PostRemoteChanges()
    {
        var watched = Events.HasSubscribers<ModAttributeChangedEvent>();
        while (RemoteChanged.TryDequeue(out var c))
            if (watched && ById(c.Id) is { Slot: ModAttributeSlot.Value } m)
                Events.Post(new ModAttributeChangedEvent(new EntityId(c.Entity), m.Attribute, c.Value));
    }

    /// <summary>Tests only.</summary>
    internal static void ResetForTests()
    {
        lock (Lock)
        {
            _all = [];
            Keys.Clear();
            Aliases.Clear();
            Under.Clear();
            Ids.Clear();
            Pending.Clear();
            _byIndex = new ModAttribute?[ModAttributeNative.Max];
            Watched.Clear();
            Remote.Clear();
            RemoteChanged.Clear();
            _tick?.Dispose();
            _tick = null;
            _steps = 0;
            _formulaFaults = 0;
        }
    }

    /// <summary>Tests: runs one tick of the pump.</summary>
    internal static void PumpForTests(ulong step) => Pump(step);
}

internal static class ModAttributeLog
{
    public static void Info(string text) => Backend.Current.Log(0, LogLevel.Info, "mod attributes: " + text);
    public static void Warn(string text) => Backend.Current.Log(0, LogLevel.Warn, "mod attributes: " + text);
}
