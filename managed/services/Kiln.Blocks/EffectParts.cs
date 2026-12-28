// SPDX-License-Identifier: MIT
// The parts of an effect and of a status beyond damage and areas: what is restored, what is spawned, which sound, which stats change.
using System.Collections.Frozen;
using System.Globalization;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Kiln;

/// <summary>What a block of this type asks of players' games, unless one of its fields asks for more. The build works out a mod's
/// <c>clients</c> from these, and lint and analyzers check what a project says. A type without it: <see cref="ClientsLevel.Kiln"/>.</summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class BlockClientsAttribute(ClientsLevel level) : Attribute
{
    /// <summary>The level the block type asks of players' games.</summary>
    public ClientsLevel Level { get; } = level;
}

/// <summary>A field whose value can name the mod's own file or cue, which has to be on every player's game: a value that matches this regular
/// expression asks for <see cref="ClientsLevel.Mod"/>.</summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class ClientsModWhenAttribute(string pattern) : Attribute
{
    /// <summary>The regular expression a field's value is tested against: a value that matches asks for <see cref="ClientsLevel.Mod"/>.</summary>
    public string Pattern { get; } = pattern;
}

/// <summary>A block that lets its author go below it: game fields it does not cover, set on what it made. Written
/// <c>Tweak = { { GameFields.Items.MaxStackSize, 5 } }</c>; in JSON <c>"tweak": { "maxStackSize": 5 }</c>. Applied after what the block sets, so
/// it wins. A field of another section than what the block makes is an error.</summary>
public interface ITweakable
{
    /// <summary>The game fields to set on what the block made.</summary>
    FieldValues Tweak { get; }
}

/// <summary>Mana, stamina and health given back. <c>Restore.Mana(20)</c>, <c>Restore.Mana(20) + Restore.Stamina(10)</c>.
/// More than the target's maximum is lost; a target without that attribute (most creatures have no mana) gets nothing.</summary>
public sealed record RestoreBlock
{
    /// <summary>Health given back.</summary>
    public int Health { get; init; }
    /// <summary>Mana given back.</summary>
    public int Mana { get; init; }
    /// <summary>Stamina given back.</summary>
    public int Stamina { get; init; }

    /// <summary>Adds two restores kind by kind.</summary>
    public static RestoreBlock operator +(RestoreBlock a, RestoreBlock b) => new()
    {
        Health = a.Health + b.Health, Mana = a.Mana + b.Mana, Stamina = a.Stamina + b.Stamina,
    };
}

/// <summary>A revive of a downed player (<see cref="EffectBlock.Revives"/>, since 0.2.0-dev.33.23). Not a pet's revive
/// (<see cref="ReviveBlock"/>).</summary>
public sealed record PlayerReviveBlock
{
    /// <summary>The share of the player's maximum health they get back: above 0, at most 1 (0.5 = half; to a thousandth).
    /// The game's own revive gives the reviver's Revive Healing share.</summary>
    public double Health { get; init; }

    /// <summary>In words, never null or empty: "Revive at 50% health".</summary>
    public string DisplayName => $"Revive at {Math.Round(Health * 100, 1)}% health";
}

/// <summary>Shorthands for <see cref="RestoreBlock"/>.</summary>
public static class Restore
{
    /// <summary>A <see cref="RestoreBlock"/> of <paramref name="n"/> health.</summary>
    public static RestoreBlock Health(int n) => new() { Health = n };
    /// <summary>A <see cref="RestoreBlock"/> of <paramref name="n"/> mana.</summary>
    public static RestoreBlock Mana(int n) => new() { Mana = n };
    /// <summary>A <see cref="RestoreBlock"/> of <paramref name="n"/> stamina.</summary>
    public static RestoreBlock Stamina(int n) => new() { Stamina = n };
}

/// <summary>Something to spawn: a <c>GameTemplates</c> constant, or a template's GUID. It starts as a child of what spawned it, at the
/// same level and of the same faction, and lives on after it.</summary>
/// <param name="Value">A <c>GameTemplates</c> constant, or a template's GUID as text.</param>
[JsonConverter(typeof(TemplateRefConverter))]
public readonly record struct TemplateRef(string Value)
{
    /// <summary>A template by name: a <c>GameTemplates</c> constant, or a template's GUID as text.</summary>
    public static implicit operator TemplateRef(string value) => new(value);
    /// <summary>A template by its GUID.</summary>
    public static implicit operator TemplateRef(Guid guid) => new(guid.ToString());
    /// <summary>The template as written, the same as <see cref="Value"/>.</summary>
    public override string ToString() => Value;
}

/// <summary>A sound: a <see cref="SoundBlock"/> or a cue of this mod's cook recipe by name, <c>"other-mod:name"</c>, or a cue's GUID (<c>GameSounds.Guids</c>).
/// A cue of the mod's own needs the mod on every client (<c>clients: "mod"</c>).</summary>
/// <param name="Value">A cue's name or <c>"other-mod:name"</c>, or a cue's GUID as text.</param>
[JsonConverter(typeof(SoundRefConverter))]
public readonly record struct SoundRef(string Value)
{
    /// <summary>A sound by name: a cue of this mod's cook recipe, <c>"other-mod:name"</c>, or a cue's GUID as text.</summary>
    public static implicit operator SoundRef(string value) => new(value);
    /// <summary>A sound by a cue's GUID.</summary>
    public static implicit operator SoundRef(Guid guid) => new(guid.ToString());
    /// <summary>A <see cref="SoundBlock"/> of this mod, by its handle.</summary>
    public static implicit operator SoundRef(BlockHandle<SoundBlock> sound) => new(sound.Guid.ToString());
    /// <summary>The sound as written, the same as <see cref="Value"/>.</summary>
    public override string ToString() => Value;
}

/// <summary>A place on a body: the game's attachment slots.</summary>
public enum VfxSlot
{
    /// <summary>The root of the body.</summary>
    Root,
    /// <summary>The head.</summary>
    Head,
    /// <summary>The chest.</summary>
    Chest,
    /// <summary>The left hand.</summary>
    LeftHand,
    /// <summary>The right hand.</summary>
    RightHand,
    /// <summary>The feet.</summary>
    Feet,
    /// <summary>The weapon in hand.</summary>
    Weapon,
}

/// <summary>A VFX and where it shows: the slot on every field that shows one (<see cref="EffectBlock.Vfx"/>, <see cref="CastBlock.Vfx"/>,
/// <see cref="ProjectileBlock.Vfx"/>, <see cref="StatusBlock.Vfx"/>, <see cref="AreaBlock.Vfx"/>, an item's on-hit). A name in JSON or C# is a <c>VfxBlock</c> of this mod,
/// <c>"other-mod:name"</c> for another mod's; <see cref="Game"/> names one of the game's. A new VFX needs <c>clients: "mod"</c>; one of the game's needs no more than the block does.</summary>
[JsonConverter(typeof(VfxRefConverter))]
public sealed record VfxRef
{
    /// <summary>A name that is a new VFX, not one of the game's: the build reads it for what a mod asks of players' games.</summary>
    internal const string OwnName = "^(?!game:)(?![0-9a-fA-F]{8}-)[^ ]+$";

    /// <summary>A VFX by name: a <c>VfxBlock</c> of this mod, <c>"other-mod:name"</c> for another mod's, or <c>"game:name"</c> for one of the game's (see <see cref="Game"/>).</summary>
    public VfxRef(string name) => Name = name;

    /// <summary>The block's name, <c>"mod:name"</c>, or <c>"game:name"</c>.</summary>
    public string Name { get; init; }
    /// <summary>Where on the body it shows. Omit for the field's default: the casting hand, a held model's own attachment, a worn
    /// piece's own place (<see cref="WornLook.Vfx"/>, since 0.2.0-dev.33.42), or the root elsewhere. On daggers,
    /// <see cref="VfxSlot.LeftHand"/> or <see cref="VfxSlot.RightHand"/> selects just that blade.</summary>
    public VfxSlot? Slot { get; init; }
    /// <summary>Metres from the slot, in the slot's own axes. Since 0.2.0-dev.33.42 a held effect uses all three coordinates, including zero.
    /// Leave this unset to keep the template's offset (0.8 m along local Y on a rigid item).</summary>
    public Vector3 Offset { get => WrittenOffset.GetValueOrDefault(); init => WrittenOffset = value; }
    // The public getter has always returned zero when omitted. A clone must distinguish that from an explicit zero.
    internal Vector3? WrittenOffset { get; init; }
    /// <summary>Follows the slot while it plays (true), or stays where it started (false). What an effect spawns stays where the effect happened.</summary>
    public bool Attach { get; init; } = true;
    /// <summary>On an effect, how long it plays. Null: the VFX's own length; the template's for a game VFX named after one, else 5 s.
    /// Since 0.2.0-dev.32.37 it also sets how long a game VFX itself runs, where the VFX has a number parameter <c>duration</c>
    /// (<see cref="Vfx.Layout"/> lists it) and its block is written (by GUID; by name when the reference sets something else too),
    /// on every route: a cast, a status, an effect, a zone. A VFX that ends before its carrier does (a one-shot) ends there all the
    /// same: on a zone, <see cref="Loop"/> plays it again.</summary>
    public double? Seconds { get; init; }
    /// <summary>On a zone (<c>ZoneBlock.Vfx</c>): it plays again each time it ends, until the zone does: a ring that fades after
    /// 1 s, a shield whose VFX runs 10 s of a 20 s zone. Each play lasts <see cref="Seconds"/>, and the zone plays it again at its first hit
    /// after that; a game VFX needs Seconds (its own length is only known in the players' games), a Kiln VFX defaults to its own length. The
    /// last play may run on past the zone's end by up to one play. A zone that moves or follows its caster plays its VFX at each hit
    /// anyway. Elsewhere the game plays a VFX once (a status's for as long as it runs): a loop there is an error. Since
    /// 0.2.0-dev.32.37.</summary>
    public bool Loop { get; init; }
    /// <summary>Named parameters. A game VFX's are its own, as <see cref="Vfx.Layout"/> lists them (<c>["radius"] = 3f</c>, <c>["light_color"] = "#ff0000"</c>, <c>["#1a2b3c4d"]</c> for
    /// one whose name is not known): a name or type it does not have is an error that lists what it takes. A Kiln VFX (a <c>VfxBlock</c>) takes five play settings: <c>color</c>,
    /// <c>size</c>, <c>speed</c>, <c>brightness</c>, <c>count</c> (<see cref="VfxParameterBlock.Names"/>). Since 0.2.0-dev.32.37 these work on a cast, a status, an
    /// effect, an area, a delivery (zone, beam, cone...), a projectile and a prop, written into the game's own data (the sequence, the buff, the template), so joiners see them
    /// too. Since 0.2.0-dev.32.38 a looping custom status VFX gets them on its attachment from the viewer's installed mod.
    /// Since 0.2.0-dev.33.42 a held model takes them too, on each lit hand. A game VFX that takes a model, a mesh or a joint collection refuses them. On a game whose data build Kiln's catalog is not
    /// for (after a game update), a game VFX's parameters, tint and size are left out with a warning.</summary>
    public Dictionary<string, VfxValue>? Parameters { get; init; }
    /// <summary>A colour (<c>"#rrggbb"</c> or <c>"#rrggbbaa"</c>) for the VFX: a Kiln VFX's <c>color</c>, a game VFX's colour parameter (<see cref="VfxLayout.TintParameter"/>: the one
    /// named <c>color</c>, else its first colour). A VFX with no colour is an error. Since 0.2.0-dev.32.37.</summary>
    public string? Tint { get; init; }
    /// <summary>How big it draws: a Kiln VFX's <c>size</c> factor, a game VFX's size parameter (<see cref="VfxLayout.SizeParameter"/>: <c>scaleMultiplier</c>, <c>scale</c> or
    /// <c>size</c>, the first it has). A game VFX with only a <c>radius</c> takes that in <see cref="Parameters"/>; on a zone or an area it follows the zone's radius by itself
    /// (a VFX by GUID always; by name when the reference sets something else too). Since 0.2.0-dev.32.37.</summary>
    public float? Size { get; init; }

    /// <summary>One of the game's VFX, by its catalog name (<c>GameVfx</c>).</summary>
    public static VfxRef Game(string name) => new($"game:{name}");
    /// <summary>A VFX by name, as <see cref="VfxRef(string)"/> takes it.</summary>
    public static implicit operator VfxRef(string name) => new(name);
    /// <summary>The VFX block that <see cref="Blocks.Define{T}"/> returned, by its <c>mod:name</c>.</summary>
    public static implicit operator VfxRef(BlockHandle handle) => new(handle.ToString());
}

/// <summary>How a modifier of a <see cref="Stat"/> is applied (<see cref="Stat.Of(AttributeId, StatKind)"/>). Since 0.2.0-dev.32.37.</summary>
public enum StatKind
{
    /// <summary>Whole points, added (strength, maximum health, armour, a regeneration delay in milliseconds): a modifier takes
    /// whole numbers. The kind of the game's integer attributes.</summary>
    Points = 0,
    /// <summary>A number, added: for a multiplier or a share 0.1 is 10% more, for a speed in metres per second 0.1 m/s more.
    /// The kind of the game's float attributes.</summary>
    Share = 1,
    /// <summary>A number the game subtracts, as its resistances do (the DamageSusceptibility attributes): 0.25 takes a quarter of
    /// that damage away, -0.25 adds a quarter.</summary>
    Resist = 2,
}

/// <summary>A stat of a character: one of the game's attributes, and how a modifier of it applies. The premade instances name the
/// useful ones; <see cref="Of(AttributeId)"/> names any of the game's 307 (<c>Stat.Of(GameAttributes.Movement_SwimRun)</c>), and
/// <c>new Stat("my-key", guid, Whole: true)</c> any GUID. JSON names a stat by a premade's key (<c>"max-health"</c>), an attribute's
/// debug name (<c>"CritChance_Adder_Melee"</c>, with <c>":points"</c>, <c>":share"</c> or <c>":resist"</c> to pick the kind), its id
/// (<c>"0xaca624c1"</c>) or a GUID (a share).</summary>
/// <param name="Key">The name JSON gives this stat (<c>"max-health"</c>).</param>
/// <param name="Attribute">The GUID of the game's attribute it changes (for an attribute no game data names, a stand-in with the same
/// FNV-1a, which the game reads the same: <see cref="AttributeId.Guid"/>).</param>
/// <param name="Whole">True: whole points (strength, maximum health, armour), so a modifier takes whole numbers. False: a share, 0.1 being 10%.</param>
/// <param name="Subtract">True: the game applies a modifier as a subtraction, as the resistances do (0.25 takes a quarter of that damage away). False: it adds.</param>
[JsonConverter(typeof(StatConverter))]
public sealed record Stat(string Key, Guid Attribute, bool Whole = false, bool Subtract = false) : IPremade
{
    private static Stat Points(string key, string guid) => new(key, new Guid(guid), Whole: true);
    private static Stat Share(string key, string guid) => new(key, new Guid(guid));
    private static Stat Resist(string key, string guid) => new(key, new Guid(guid), Subtract: true);
    private static Stat Make(string key, AttributeId attribute, StatKind kind) =>
        new(key, attribute.Guid, Whole: kind == StatKind.Points, Subtract: kind == StatKind.Resist);

    /// <summary>The game's attribute this stat changes (FNV-1a of <see cref="Attribute"/>): its catalog record, display name and
    /// format are <c>Id.Info</c>, <c>Id.DisplayName</c>. Since 0.2.0-dev.32.37.</summary>
    public AttributeId Id => AttributeId.Of(Attribute);

    /// <summary>How a modifier applies: <see cref="StatKind.Points"/> when <see cref="Whole"/>, <see cref="StatKind.Resist"/> when
    /// <see cref="Subtract"/>, else <see cref="StatKind.Share"/>. Since 0.2.0-dev.32.37.</summary>
    public StatKind Kind => Whole ? StatKind.Points : Subtract ? StatKind.Resist : StatKind.Share;

    /// <summary>The stat's name in a tooltip, never null or empty: its attribute's <see cref="AttributeId.DisplayName"/> ("Melee Critical
    /// Strike Chance") for the premades added in 0.2.0-dev.32.37, <see cref="Of(AttributeId)"/>'s stats and a stat named by GUID; the
    /// key as words for the premades before them (their tooltips always said "Move Speed", "Resist Fire") and for a mod's own
    /// lower-case key (<c>new Stat("frost-ward", guid)</c> is "Frost Ward"). Since 0.2.0-dev.32.37.</summary>
    public string DisplayName => IsWords(Key) && !AttributeNamed.Contains(Key) && !Guid.TryParse(Key, out _) ? Words(Key) : Id.DisplayName;

    // a lower-case key of words ("frost-ward"), not an id ("0x12345678", Of's key for an id the catalog does not know)
    private static bool IsWords(string key) =>
        key.Length > 0 && !key.StartsWith("0x", StringComparison.Ordinal) &&
        key.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-') && key.Any(char.IsAsciiLetter);

    /// <summary>"damage-vs-hollow" as "Damage against Hollow".</summary>
    internal static string Words(string key) => string.Join(' ', key.Split('-', StringSplitOptions.RemoveEmptyEntries)
        .Select(w => w == "vs" ? "against" : char.ToUpperInvariant(w[0]) + w[1..]));

    /// <summary>A change of this stat as a tooltip writes it, by its attribute's <see cref="AttributeFormat"/> and the stat's kind:
    /// "+5" (points), "-0.2 s" (a delay in milliseconds), "+60 s" (seconds), "+0.8 m/s" (a speed), "+0.1" (a flat number such as
    /// the parry base), "+10%" (a share, a multiplier or a resistance). Invariant culture; never null. Since 0.2.0-dev.32.37.</summary>
    /// <param name="value">The modifier's value, as <c>Modifies</c> takes it.</param>
    public string DisplayChange(double value)
    {
        var c = CultureInfo.InvariantCulture;
        var sign = value < 0 ? "-" : "+";
        var a = Math.Abs(value);
        if (double.IsNaN(value)) return "?";
        if (Subtract) return sign + (a * 100).ToString("0.##", c) + "%";
        var format = Id.Info?.Format ?? (Attributes.FindMod(Id) is { } mod  // a mod's own attribute (Attributes.Define)
            ? mod.GuidOf(ModAttributeSlot.Multiplier) == Attribute ? AttributeFormat.Share : mod.Format
            : (AttributeFormat?)null);
        return format switch
        {
            AttributeFormat.Points => sign + a.ToString(Whole ? "0" : "0.##", c),
            AttributeFormat.Milliseconds => sign + (a / 1000).ToString("0.###", c) + " s",
            AttributeFormat.Seconds => sign + a.ToString(Whole ? "0" : "0.##", c) + " s",
            AttributeFormat.MetersPerSecond => sign + a.ToString("0.##", c) + " m/s",
            AttributeFormat.Number => sign + a.ToString("0.##", c),
            null when Whole => sign + a.ToString("0", c),
            _ => sign + (a * 100).ToString("0.##", c) + "%",
        };
    }

    /// <summary>Any of the game's attributes as a stat, with the kind its value type asks for: <see cref="StatKind.Resist"/> for a
    /// DamageSusceptibility attribute, <see cref="StatKind.Points"/> for an integer one, else <see cref="StatKind.Share"/>. The
    /// premade of the same attribute and kind when there is one (<c>Stat.Of(GameAttributes.Strength_Base)</c> is
    /// <see cref="Strength"/>). Works for the attributes no game data names by GUID too. Since 0.2.0-dev.32.37.</summary>
    /// <param name="attribute">A <c>GameAttributes</c> member, an id or a GUID.</param>
    /// <exception cref="ArgumentException"><paramref name="attribute"/> is <see cref="AttributeId.None"/>.</exception>
    public static Stat Of(AttributeId attribute) => Of(attribute, DefaultKind(attribute));

    /// <summary>Any of the game's attributes as a stat of the given kind (a premade of the same attribute and kind when there is
    /// one). Its key is the attribute's debug name, with <c>":points"</c>, <c>":share"</c> or <c>":resist"</c> when the kind is not
    /// the attribute's own (<c>"Movement_Sprint"</c>, <c>"0x1a2b3c4d"</c> for an id the catalog does not know). Since 0.2.0-dev.32.37.</summary>
    /// <exception cref="ArgumentException"><paramref name="attribute"/> is <see cref="AttributeId.None"/>, or
    /// <paramref name="kind"/> is not a <see cref="StatKind"/>.</exception>
    public static Stat Of(AttributeId attribute, StatKind kind)
    {
        if (attribute.IsNone) throw new ArgumentException("no attribute (0)", nameof(attribute));
        if (!Enum.IsDefined(kind)) throw new ArgumentException($"{kind} is not a StatKind", nameof(kind));
        var guid = attribute.Guid;
        foreach (var p in Current)
            if (p.Attribute == guid && p.Kind == kind) return p;
        var key = attribute.Name;
        if (kind != DefaultKind(attribute)) key += ":" + kind.ToString().ToLowerInvariant();
        return Make(key, attribute, kind);
    }

    private static StatKind DefaultKind(AttributeId attribute) => attribute.Info switch
    {
        { Format: AttributeFormat.Susceptibility } => StatKind.Resist,
        { IsWhole: true } => StatKind.Points,
        _ => StatKind.Share,
    };

    /// <summary>The stat a JSON key names (<see cref="Stat"/>): a premade's key, an attribute's debug name with an optional
    /// <c>":points"</c>/<c>":share"</c>/<c>":resist"</c>, <c>"0x..."</c> or a GUID (a share). Null when it names none.</summary>
    internal static Stat? FromKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return null;
        if (Premade(key) is { } known)
        {
            if (ReferenceEquals(known, HealingReceivedStat)) HealingReceivedRuntime.Define();
            return known;
        }
        if (Guid.TryParse(key, out var g)) return new Stat(key, g);
        var name = key;
        StatKind? kind = null;
        var colon = key.LastIndexOf(':');
        if (colon > 0 && Enum.TryParse<StatKind>(key[(colon + 1)..], ignoreCase: true, out var k) && Enum.IsDefined(k))
        {
            name = key[..colon];
            kind = k;
        }
        if (GameAttributes.Find(name) is { } info) return kind is { } kk ? Of(info.Id, kk) : Of(info.Id);
        if (name.StartsWith("0x", StringComparison.OrdinalIgnoreCase) && AttributeId.TryParse(name, out var id))
            return kind is { } kk2 ? Of(id, kk2) : Of(id);
        return null;
    }

    private static Stat? Premade(string key)
    {
        foreach (var p in All)
            if (p.Key == key) return p;
        return null;
    }


    // ---- the six attributes, whole points
    /// <summary>The strength attribute, in whole points.</summary>
    public static readonly Stat Strength = Points("strength", "64810163-59a0-4b55-82b9-5bb6290b22d7");
    /// <summary>The constitution attribute, in whole points.</summary>
    public static readonly Stat Constitution = Points("constitution", "0b1ceec5-402d-43ff-9a12-43392d53cf26");
    /// <summary>The dexterity attribute, in whole points.</summary>
    public static readonly Stat Dexterity = Points("dexterity", "4be83310-d59c-4f6d-89dd-1e61e033db86");
    /// <summary>The endurance attribute, in whole points.</summary>
    public static readonly Stat Endurance = Points("endurance", "6bd1a147-1ea7-441e-8c6e-6f8b68dbcbfe");
    /// <summary>The intelligence attribute, in whole points.</summary>
    public static readonly Stat Intelligence = Points("intelligence", "2609852d-a281-4176-804e-b2dc4b8eb8e8");
    /// <summary>The spirit attribute, in whole points.</summary>
    public static readonly Stat Spirit = Points("spirit", "0e31beac-22c5-4572-a98a-e39dca2bd1f7");

    // ---- pools and how they refill, whole points
    /// <summary>Maximum health, in whole points.</summary>
    public static readonly Stat MaxHealth = Points("max-health", "e57246cd-ed4f-40ee-81db-0ddf7710be1d");
    /// <summary>Maximum mana, in whole points.</summary>
    public static readonly Stat MaxMana = Points("max-mana", "8f8780ca-ff9f-4c5a-aadb-3aa0ee0ea3de");
    /// <summary>Maximum stamina, in whole points.</summary>
    public static readonly Stat MaxStamina = Points("max-stamina", "904174b4-ef56-476f-b0e2-d5e00add14ca");
    /// <summary>Health regeneration, in whole points.</summary>
    public static readonly Stat HealthRegen = Points("health-regen", "5355a563-fb99-4165-bf0b-7588cc20502c");
    /// <summary>Mana regeneration, in whole points.</summary>
    public static readonly Stat ManaRegen = Points("mana-regen", "20696ee7-ca28-403f-bb4f-5f08914dd977");
    /// <summary>Stamina regeneration, in whole points.</summary>
    public static readonly Stat StaminaRegen = Points("stamina-regen", "9f2613ca-57f1-47eb-bc56-a86133665d56");
    /// <summary>Maximum oxygen (Oxygen_MaxAdder), in whole seconds.</summary>
    public static readonly Stat MaxOxygen = Points("max-oxygen", "e11444db-848e-4e34-9140-4c1b7b4015b6");
    /// <summary>Time in the Shroud (FogResistance_MaxAdder), in whole seconds.</summary>
    public static readonly Stat ShroudTime = Points("shroud-time", "1b2d53e6-38ab-4236-9c45-100d4ea31cdb");

    // ---- shares: 0.1 is 10% more, -0.5 is half
    /// <summary>Movement speed, as a share: 0.1 is 10% more, -0.5 is half.</summary>
    public static readonly Stat MoveSpeed = Share("move-speed", "75f222d4-8cb9-4e4b-bb99-73f692d78f07");
    /// <summary>Sprint speed (Movement_Sprint), in metres per second, added: 0.1 is 0.1 m/s, about 1% of the player's 8 m/s. Not a
    /// share, as this premade once said: use <see cref="SprintSpeedMetersPerSecond"/> (the same) or <see cref="MoveSpeed"/> (a share).</summary>
    [Obsolete("Stat.SprintSpeed adds metres per second, not a share: 0.1 is 0.1 m/s, about 1% of the player's 8 m/s. Use Stat.SprintSpeedMetersPerSecond (the same, named for what it does) or Stat.MoveSpeed for a share of all movement.")]
    public static readonly Stat SprintSpeed = Share("sprint-speed", "fb6d1030-dbd4-4c07-89e7-534d28b1a9c0");
    /// <summary>Melee damage, as a share: 0.1 is 10% more.</summary>
    public static readonly Stat MeleeDamage = Share("melee-damage", "a673b002-e7f7-49ea-95db-334c72b418bc");
    /// <summary>Ranged damage, as a share: 0.1 is 10% more.</summary>
    public static readonly Stat RangedDamage = Share("ranged-damage", "63262131-9a59-4766-a1be-19bd5c0e81f7");
    /// <summary>Magic damage, as a share: 0.1 is 10% more.</summary>
    public static readonly Stat MagicDamage = Share("magic-damage", "92f40832-6ae3-4bc2-b514-6dcc904eb25c");
    /// <summary>Critical hit chance, as a share: 0.1 is 10% more.</summary>
    public static readonly Stat CritChance = Share("crit-chance", "df9b8dd0-f4e9-4751-ba27-52eb82e73db9");
    /// <summary>Critical hit damage, as a share: 0.1 is 10% more.</summary>
    public static readonly Stat CritDamage = Share("crit-damage", "1a6ad674-9023-4647-b6f4-f50534bbfe5b");
    /// <summary>Healing, as a share: 0.1 is 10% more. The game's HealingMod, the healer's: it scales the heals its holder
    /// casts. For the heals its holder receives see <see cref="HealingReceived"/>.</summary>
    public static readonly Stat Healing = Share("healing", "a45270b3-b791-4dd7-906c-d75ca03f3689");
    /// <summary>Healing received, as a share: 0.25 is a quarter more, -0.5 half, -1 none, on the heals its holder receives
    /// (healing spells, potions, food, skills, <c>Combat.Heal</c>; not natural regeneration, which <see cref="HealthRegen"/>
    /// is). The game has no such attribute, so it is Kiln's mod attribute <c>"kiln:healing-received"</c>
    /// (<c>Attributes.HealingReceived</c>, defined when this is first read): a status, perk, talent or affix grants it through
    /// the game's own apply and revert, like any stat, and Kiln scales heals by it in the heal event path, added up with every
    /// other source (other statuses, perks, <c>Combat.AddHealingReceived</c>). Since 0.2.0-dev.32.37.</summary>
    public static Stat HealingReceived
    {
        get
        {
            HealingReceivedRuntime.Define();
            return HealingReceivedStat;
        }
    }

    // The premade itself (its GUID is the attribute's, from its key alone: no definition needed to name it); reading it through
    // HealingReceived or its key defines the attribute, so the grants reach Kiln's store.
    private static readonly Stat HealingReceivedStat = new(HealingReceivedRuntime.Name, ModAttribute.MakeGuid(HealingReceivedRuntime.Key, 0));
    /// <summary>Parry power's base (ParryProficiency_Base), added as a flat amount: 0.1 is 0.1 more power on top of a weapon's 0.7 to
    /// 1.2. Not a share, as this premade once said: use <see cref="ParryBase"/> (the same) or <see cref="ParryPower"/> (a share).</summary>
    [Obsolete("Stat.Parry adds a flat amount to the parry base (weapons give 0.7 to 1.2), not a share. Use Stat.ParryBase for the same, or Stat.ParryPower for a share (0.1 = 10% more parry power).")]
    public static readonly Stat Parry = Share("parry", "1d05303a-24d0-4bc1-b7f2-d81e599de00a");
    /// <summary>Stamina used for climbing, as a share: -0.1 is 10% less.</summary>
    public static readonly Stat StaminaUseClimb = Share("stamina-use-climb", "533f9fc9-316e-466e-95e7-b2a7be0658af");
    /// <summary>Stamina used for gliding, as a share: -0.1 is 10% less.</summary>
    public static readonly Stat StaminaUseGlide = Share("stamina-use-glide", "7d8a4cf2-9439-4bb7-b04d-4553f481fd61");
    /// <summary>Stamina used for sprinting, as a share: -0.1 is 10% less.</summary>
    public static readonly Stat StaminaUseSprint = Share("stamina-use-sprint", "36541843-3894-4203-86d6-a35936f09cb2");

    // ---- armour, points
    /// <summary>Physical armour, in whole points.</summary>
    public static readonly Stat PhysicalArmor = Points("physical-armor", "68a64242-abf2-4839-bf4c-6c9aaa04dac4");
    /// <summary>Magical armour, in whole points.</summary>
    public static readonly Stat MagicalArmor = Points("magical-armor", "48d6f3cd-212d-44a2-a26d-ce5e6885b377");
    /// <summary>Block, in whole points.</summary>
    public static readonly Stat Block = Points("block", "05ce03e9-0006-4668-82d4-58dd92988dbf");

    // ---- resistances: a share of that damage taken away (0.25 takes a quarter less, -0.25 a quarter more)
    /// <summary>Resistance to physical damage: the share of it taken away (0.25 takes a quarter less, -0.25 a quarter more).</summary>
    public static readonly Stat ResistPhysical = Resist("resist-physical", "9e147516-5765-4c3a-9e75-7405ffee7e9e");
    /// <summary>Resistance to magical damage: the share of it taken away (0.25 takes a quarter less, -0.25 a quarter more).</summary>
    public static readonly Stat ResistMagical = Resist("resist-magical", "7db690ee-6a37-4221-9516-bc8994f1db03");
    /// <summary>Resistance to cut damage: the share of it taken away (0.25 takes a quarter less, -0.25 a quarter more).</summary>
    public static readonly Stat ResistCut = Resist("resist-cut", "3c40b8a1-6146-45e1-a5b4-96e26aa8f970");
    /// <summary>Resistance to pierce damage: the share of it taken away (0.25 takes a quarter less, -0.25 a quarter more).</summary>
    public static readonly Stat ResistPierce = Resist("resist-pierce", "763b78f6-21cc-4a16-8a7b-eee0ff735e3e");
    /// <summary>Resistance to blunt damage: the share of it taken away (0.25 takes a quarter less, -0.25 a quarter more).</summary>
    public static readonly Stat ResistBlunt = Resist("resist-blunt", "75bd2050-a925-498c-98fe-9f8ac8a64f07");
    /// <summary>Resistance to fire damage: the share of it taken away (0.25 takes a quarter less, -0.25 a quarter more).</summary>
    public static readonly Stat ResistFire = Resist("resist-fire", "142aa1a6-a25c-47c6-b6c7-241f525f197f");
    /// <summary>Resistance to ice damage: the share of it taken away (0.25 takes a quarter less, -0.25 a quarter more).</summary>
    public static readonly Stat ResistIce = Resist("resist-ice", "b4fce925-8793-47af-aa41-b14d72a7831c");
    /// <summary>Resistance to lightning damage: the share of it taken away (0.25 takes a quarter less, -0.25 a quarter more).</summary>
    public static readonly Stat ResistLightning = Resist("resist-lightning", "9335eca1-bd14-476d-b11c-d68ab9866e51");
    /// <summary>Resistance to shroud damage: the share of it taken away (0.25 takes a quarter less, -0.25 a quarter more).</summary>
    public static readonly Stat ResistShroud = Resist("resist-shroud", "12058b0b-fc5f-4c5d-ad6d-db83091c79c1");
    /// <summary>Resistance to poison damage: the share of it taken away (0.25 takes a quarter less, -0.25 a quarter more).</summary>
    public static readonly Stat ResistPoison = Resist("resist-poison", "96f041eb-8611-4664-a826-0262abc52e58");

    // ---- since 0.2.0-dev.32.37: the attributes the attribute research found useful (docs/kiln/services/attributes.md)
    // magic
    /// <summary>Mana cost (ManaCostMod), as a share: -0.1 makes spells 10% cheaper. The game charges <c>int(cost × ManaCostMod)</c>.</summary>
    public static readonly Stat ManaCost = Make("mana-cost", GameAttributes.ManaCostMod, StatKind.Share);
    /// <summary>The delay before mana regenerates (Mana_RechargeTimeout), in whole milliseconds: -200 starts it 0.2 s sooner (the
    /// player's is 500).</summary>
    public static readonly Stat ManaRegenDelay = Make("mana-regen-delay", GameAttributes.Mana_RechargeTimeout, StatKind.Points);
    /// <summary>The delay before health regenerates (Health_RechargeTimeout), in whole milliseconds (the player's is 500).</summary>
    public static readonly Stat HealthRegenDelay = Make("health-regen-delay", GameAttributes.Health_RechargeTimeout, StatKind.Points);
    /// <summary>The delay before stamina regenerates (Stamina_RechargeTimeout), in whole milliseconds (the player's is 500).</summary>
    public static readonly Stat StaminaRegenDelay = Make("stamina-regen-delay", GameAttributes.Stamina_RechargeTimeout, StatKind.Points);
    /// <summary>Spell charge time (RangedCombat_Spell_ChargeDurationMod), as a share: -0.2 charges 20% faster. The game charges for
    /// <c>max(weapon, spell) × this</c>.</summary>
    public static readonly Stat SpellChargeTime = Make("spell-charge-time", GameAttributes.RangedCombat_Spell_ChargeDurationMod, StatKind.Share);

    // ranged
    /// <summary>Bow draw time (RangedCombat_Arrow_ChargeDurationMod), as a share: -0.2 draws 20% faster. No game source changes it.</summary>
    public static readonly Stat DrawTime = Make("draw-time", GameAttributes.RangedCombat_Arrow_ChargeDurationMod, StatKind.Share);

    // critical strikes: the chance bonuses add after the 75% cap, for hits of that kind
    /// <summary>Melee critical strike chance (CritChance_Adder_Melee), as a share: 0.05 is 5 points more on melee hits.</summary>
    public static readonly Stat CritChanceMelee = Make("crit-chance-melee", GameAttributes.CritChance_Adder_Melee, StatKind.Share);
    /// <summary>Ranged critical strike chance (CritChance_Adder_Ranged), as a share: 0.05 is 5 points more on bow hits.</summary>
    public static readonly Stat CritChanceRanged = Make("crit-chance-ranged", GameAttributes.CritChance_Adder_Ranged, StatKind.Share);
    /// <summary>Magical critical strike chance (CritChance_Adder_Magic), as a share: 0.05 is 5 points more on wand and staff hits.</summary>
    public static readonly Stat CritChanceMagic = Make("crit-chance-magic", GameAttributes.CritChance_Adder_Magic, StatKind.Share);
    /// <summary>Critical strike damage bonus (CritDamageMod_Adder, where the game's crit damage perks add), as a share: 0.1 is 10
    /// points on top of the base 150%. <see cref="CritDamage"/> is the base itself.</summary>
    public static readonly Stat CritDamageBonus = Make("crit-damage-bonus", GameAttributes.CritDamageMod_Adder, StatKind.Share);

    // stagger: damage to the enemy's stamina (its poise), which overpowers it at 0
    /// <summary>Stagger with every attack (StaminaDamageMod), as a share: 0.1 is 10% more damage to the enemy's stamina.</summary>
    public static readonly Stat Stagger = Make("stagger", GameAttributes.StaminaDamageMod, StatKind.Share);
    /// <summary>Stagger with melee attacks (StaminaDamageMod_Melee, the Heavy Handed skill's), as a share: 0.1 is 10% more.</summary>
    public static readonly Stat StaggerMelee = Make("stagger-melee", GameAttributes.StaminaDamageMod_Melee, StatKind.Share);
    /// <summary>Stagger with ranged attacks (StaminaDamageMod_Range), as a share: 0.1 is 10% more.</summary>
    public static readonly Stat StaggerRanged = Make("stagger-ranged", GameAttributes.StaminaDamageMod_Range, StatKind.Share);
    /// <summary>Stagger with magic attacks (StaminaDamageMod_Magic), as a share: 0.1 is 10% more.</summary>
    public static readonly Stat StaggerMagic = Make("stagger-magic", GameAttributes.StaminaDamageMod_Magic, StatKind.Share);

    // damage by weapon class, as shares: 0.1 is 10% more
    /// <summary>Staff damage (WeaponCategoryDamageMod_Staff), as a share: 0.1 is 10% more.</summary>
    public static readonly Stat StaffDamage = Make("staff-damage", GameAttributes.WeaponCategoryDamageMod_Staff, StatKind.Share);
    /// <summary>Wand damage (WeaponCategoryDamageMod_Wand), as a share: 0.1 is 10% more.</summary>
    public static readonly Stat WandDamage = Make("wand-damage", GameAttributes.WeaponCategoryDamageMod_Wand, StatKind.Share);
    /// <summary>Bow damage (WeaponCategoryDamageMod_Bow), as a share: 0.1 is 10% more.</summary>
    public static readonly Stat BowDamage = Make("bow-damage", GameAttributes.WeaponCategoryDamageMod_Bow, StatKind.Share);
    /// <summary>Dagger damage (WeaponCategoryDamageMod_Dagger), as a share: 0.1 is 10% more.</summary>
    public static readonly Stat DaggerDamage = Make("dagger-damage", GameAttributes.WeaponCategoryDamageMod_Dagger, StatKind.Share);
    /// <summary>One-handed melee damage: axes, clubs and swords (WeaponCategoryDamageMod_Single), as a share: 0.1 is 10% more.</summary>
    public static readonly Stat OneHandedDamage = Make("one-handed-damage", GameAttributes.WeaponCategoryDamageMod_Single, StatKind.Share);
    /// <summary>Two-handed melee damage: axes, clubs and hammers (WeaponCategoryDamageMod_TwoHand), as a share: 0.1 is 10% more.</summary>
    public static readonly Stat TwoHandedDamage = Make("two-handed-damage", GameAttributes.WeaponCategoryDamageMod_TwoHand, StatKind.Share);
    /// <summary>Greatsword damage (WeaponCategoryDamageMod_GreatSword), as a share: 0.1 is 10% more.</summary>
    public static readonly Stat GreatswordDamage = Make("greatsword-damage", GameAttributes.WeaponCategoryDamageMod_GreatSword, StatKind.Share);
    /// <summary>Unarmed damage (WeaponCategoryDamageMod_Unarmed), as a share: 0.1 is 10% more.</summary>
    public static readonly Stat UnarmedDamage = Make("unarmed-damage", GameAttributes.WeaponCategoryDamageMod_Unarmed, StatKind.Share);
    /// <summary>Damage with thrown explosives (WeaponCategoryDamageMod_Throwable), as a share: 0.1 is 10% more.</summary>
    public static readonly Stat ThrowingDamage = Make("throwing-damage", GameAttributes.WeaponCategoryDamageMod_Throwable, StatKind.Share);

    // special hits, as shares on top of the game's base
    /// <summary>Skillshot damage, hits on weak points (DamageModSkillShot_Adder), as a share: 0.1 is 10 points more.</summary>
    public static readonly Stat SkillshotDamage = Make("skillshot-damage", GameAttributes.DamageModSkillShot_Adder, StatKind.Share);
    /// <summary>Backstab damage (DamageModBackstab_Adder), as a share: 0.1 is 10 points more.</summary>
    public static readonly Stat BackstabDamage = Make("backstab-damage", GameAttributes.DamageModBackstab_Adder, StatKind.Share);
    /// <summary>Sneak attack damage (DamageModSneak_Adder), as a share: 1 is 100 points more on top of the base 1000%.</summary>
    public static readonly Stat SneakDamage = Make("sneak-damage", GameAttributes.DamageModSneak_Adder, StatKind.Share);
    /// <summary>Merciless attack damage (DamageModMerciless_Adder), as a share: 1 is 100 points more on top of the base 600%.</summary>
    public static readonly Stat MercilessDamage = Make("merciless-damage", GameAttributes.DamageModMerciless_Adder, StatKind.Share);

    // damage against an enemy family, as shares: 0.1 is 10% more
    /// <summary>Damage against magical enemies (DamageModAgainst_Mage), as a share: 0.1 is 10% more.</summary>
    public static readonly Stat DamageVsMagical = Make("damage-vs-magical", GameAttributes.DamageModAgainst_Mage, StatKind.Share);
    /// <summary>Damage against melee enemies (DamageModAgainst_Melee), as a share: 0.1 is 10% more.</summary>
    public static readonly Stat DamageVsMelee = Make("damage-vs-melee", GameAttributes.DamageModAgainst_Melee, StatKind.Share);
    /// <summary>Damage against ranged enemies (DamageModAgainst_Ranged), as a share: 0.1 is 10% more.</summary>
    public static readonly Stat DamageVsRanged = Make("damage-vs-ranged", GameAttributes.DamageModAgainst_Ranged, StatKind.Share);
    /// <summary>Damage against flying enemies (DamageModAgainst_Flying), as a share: 0.1 is 10% more.</summary>
    public static readonly Stat DamageVsFlying = Make("damage-vs-flying", GameAttributes.DamageModAgainst_Flying, StatKind.Share);
    /// <summary>Damage against the Hollow (DamageModAgainst_Faction_Skeleton), as a share: 0.1 is 10% more.</summary>
    public static readonly Stat DamageVsHollow = Make("damage-vs-hollow", GameAttributes.DamageModAgainst_Faction_Skeleton, StatKind.Share);
    /// <summary>Damage against the Drak (DamageModAgainst_Faction_Drak), as a share: 0.1 is 10% more.</summary>
    public static readonly Stat DamageVsDrak = Make("damage-vs-drak", GameAttributes.DamageModAgainst_Faction_Drak, StatKind.Share);
    /// <summary>Damage against the Fell (DamageModAgainst_Faction_Fogger), as a share: 0.1 is 10% more.</summary>
    public static readonly Stat DamageVsFell = Make("damage-vs-fell", GameAttributes.DamageModAgainst_Faction_Fogger, StatKind.Share);
    /// <summary>Damage against the Vukah (DamageModAgainst_Faction_Vukah), as a share: 0.1 is 10% more.</summary>
    public static readonly Stat DamageVsVukah = Make("damage-vs-vukah", GameAttributes.DamageModAgainst_Faction_Vukah, StatKind.Share);
    /// <summary>Damage against Scavengers (DamageModAgainst_Faction_Scavenger), as a share: 0.1 is 10% more.</summary>
    public static readonly Stat DamageVsScavenger = Make("damage-vs-scavenger", GameAttributes.DamageModAgainst_Faction_Scavenger, StatKind.Share);
    /// <summary>Damage against wildlife (DamageModAgainst_Faction_Wildlife_Wildbeast), as a share: 0.1 is 10% more.</summary>
    public static readonly Stat DamageVsWildlife = Make("damage-vs-wildlife", GameAttributes.DamageModAgainst_Faction_Wildlife_Wildbeast, StatKind.Share);
    /// <summary>Damage against the Ancients (DamageModAgainst_Faction_Ancients; the Attributes screen has no row for it), as a
    /// share: 0.1 is 10% more.</summary>
    public static readonly Stat DamageVsAncients = Make("damage-vs-ancients", GameAttributes.DamageModAgainst_Faction_Ancients, StatKind.Share);

    // the two fixed premades' correct forms
    /// <summary>Sprint speed in metres per second (Movement_Sprint), added: 0.8 is 0.8 m/s faster, about 10% of the player's 8 m/s.
    /// What <see cref="SprintSpeed"/> always did, under a name that says so.</summary>
    public static readonly Stat SprintSpeedMetersPerSecond = Make("sprint-speed-mps", GameAttributes.Movement_Sprint, StatKind.Share);
    /// <summary>Parry power as a share (ParryProficiency_Multiplier, the Power Parry skill's): 0.1 is 10% more of the weapon's or
    /// shield's own parry power.</summary>
    public static readonly Stat ParryPower = Make("parry-power", GameAttributes.ParryProficiency_Multiplier, StatKind.Share);
    /// <summary>Parry power's base (ParryProficiency_Base, where a weapon's or shield's own parry power goes: 0.7 on two-handed
    /// weapons and daggers, 1.0 on shields), added as a flat amount: 0.1 is 0.1 more power. What <see cref="Parry"/> always did.</summary>
    public static readonly Stat ParryBase = Make("parry-base", GameAttributes.ParryProficiency_Base, StatKind.Share);

#pragma warning disable CS0618  // the obsolete premades stay readable by their keys
    internal static readonly Stat[] All =
    [
        Strength, Constitution, Dexterity, Endurance, Intelligence, Spirit,
        MaxHealth, MaxMana, MaxStamina, HealthRegen, ManaRegen, StaminaRegen, MaxOxygen, ShroudTime,
        MoveSpeed, SprintSpeed, MeleeDamage, RangedDamage, MagicDamage, CritChance, CritDamage, Healing, HealingReceivedStat, Parry,
        StaminaUseClimb, StaminaUseGlide, StaminaUseSprint,
        PhysicalArmor, MagicalArmor, Block,
        ResistPhysical, ResistMagical, ResistCut, ResistPierce, ResistBlunt, ResistFire, ResistIce, ResistLightning, ResistShroud, ResistPoison,
        ManaCost, ManaRegenDelay, HealthRegenDelay, StaminaRegenDelay, SpellChargeTime, DrawTime,
        CritChanceMelee, CritChanceRanged, CritChanceMagic, CritDamageBonus,
        Stagger, StaggerMelee, StaggerRanged, StaggerMagic,
        StaffDamage, WandDamage, BowDamage, DaggerDamage, OneHandedDamage, TwoHandedDamage, GreatswordDamage, UnarmedDamage, ThrowingDamage,
        SkillshotDamage, BackstabDamage, SneakDamage, MercilessDamage,
        DamageVsMagical, DamageVsMelee, DamageVsRanged, DamageVsFlying, DamageVsHollow, DamageVsDrak, DamageVsFell, DamageVsVukah,
        DamageVsScavenger, DamageVsWildlife, DamageVsAncients,
        SprintSpeedMetersPerSecond, ParryPower, ParryBase,
    ];

    /// <summary>The premades that are not obsolete: what <see cref="Of(AttributeId, StatKind)"/> answers with.</summary>
    private static readonly Stat[] Current = [.. All.Where(s => !ReferenceEquals(s, SprintSpeed) && !ReferenceEquals(s, Parry))];
#pragma warning restore CS0618

    /// <summary>The keys of the premades added in 0.2.0-dev.32.37 (from <see cref="ManaCost"/> on): their <see cref="DisplayName"/> is
    /// their attribute's, where the older premades keep their keys' words.</summary>
    private static readonly FrozenSet<string> AttributeNamed = All[Array.IndexOf(All, ManaCost)..].Select(x => x.Key).ToFrozenSet(StringComparer.Ordinal);

    /// <summary>A mod's own attribute as a stat (<see cref="Attributes.Define"/>): a perk, a status, a talent, an affix or a
    /// skill node that names it grants it through the game's own modifier, as it grants the game's attributes
    /// (<c>Modifies = { [Stat.Of(echo)] = 0.15 }</c>). By default a modifier changes the attribute's Adder (a plain add to
    /// its value: the stat names the attribute itself, <see cref="ModAttribute.Guid"/>); <paramref name="slot"/> picks its
    /// Base or its Multiplier instead. Its key is the attribute's (<c>"mymod:spell-echo"</c>, with <c>":base"</c> or
    /// <c>":multiplier"</c> for those slots), which JSON takes too. Since 0.2.0-dev.32.37.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="attribute"/> is null.</exception>
    public static Stat Of(ModAttribute attribute, ModAttributeSlot slot = ModAttributeSlot.Value)
    {
        ArgumentNullException.ThrowIfNull(attribute);
        var adder = slot is ModAttributeSlot.Value or ModAttributeSlot.Adder;
        return new Stat(adder ? attribute.Key : attribute.Key + ":" + slot.ToString().ToLowerInvariant(),
            attribute.GuidOf(adder ? ModAttributeSlot.Value : slot), Whole: attribute.Whole && slot != ModAttributeSlot.Multiplier);
    }

    /// <summary>A mod attribute's stat named by its key (<c>"mymod:spell-echo"</c>, <c>"mymod:spell-echo:base"</c>); null
    /// when the text is no such key. A data file is read before mod code runs, so a key no mod has defined yet still names
    /// its attribute (the ids come from the key alone); a key that no loaded mod defines once the mods are in is logged
    /// (<see cref="ModAttributeKeys"/>).</summary>
    internal static Stat? OfModKey(string? key)
    {
        if (string.IsNullOrEmpty(key) || !key.Contains(':')) return null;
        if (key.StartsWith(HealingReceivedRuntime.Key, StringComparison.OrdinalIgnoreCase)) HealingReceivedRuntime.Define();  // Kiln's own, on first use
        if (Attributes.FindMod(key) is { } whole) return Of(whole);
        var at = key.LastIndexOf(':');
        if (at > 0 && Attributes.FindMod(key[..at]) is { } a &&
            Enum.TryParse<ModAttributeSlot>(key[(at + 1)..], ignoreCase: true, out var slot) && slot != ModAttributeSlot.Value)
            return Of(a, slot);
        if (!ModAttribute.TryParseKey(key, out var name, out var s)) return null;
        ModAttributeKeys.Watch(name);
        var g = ModAttribute.MakeGuid(name, (int)(s == ModAttributeSlot.Adder ? ModAttributeSlot.Value : s));
        return new Stat(s is ModAttributeSlot.Value or ModAttributeSlot.Adder ? name : name + ":" + s.ToString().ToLowerInvariant(), g);
    }
}

/// <summary>Mod attribute keys data files named before any mod defined them: once the mods are in (20 s of steps after
/// the first), each one no loaded mod defines is logged once, since it grants nothing (a typo, or the mod that
/// defines it is missing).</summary>
internal static class ModAttributeKeys
{
    private static readonly object Gate = new();
    private static readonly HashSet<string> Keys = new(StringComparer.Ordinal);
    private static IDisposable? _tick;
    private static double _seconds;
    internal const double CheckAfterSeconds = 20;

    internal static void Watch(string key)
    {
        lock (Gate)
        {
            if (!Keys.Add(key) || _tick is not null) return;
            _seconds = 0;
            try { _tick = ServiceTick.Add("kiln mod attribute keys", static (in TickInfo t) => Step(t.LimitSeconds)); }
            catch (Exception) { /* no tick (a tool or a test): nothing is checked */ }
        }
    }

    internal static void Step(double seconds)
    {
        if ((_seconds += seconds) < CheckAfterSeconds) return;
        Check();
    }

    /// <summary>Logs the keys no mod defines and stops watching (tests call it directly). Returns them.</summary>
    internal static List<string> Check()
    {
        List<string> missing;
        lock (Gate)
        {
            missing = Keys.Where(k => Attributes.FindMod(k) is null).ToList();
            Keys.Clear();
            _tick?.Dispose();
            _tick = null;
        }
        foreach (var k in missing)
            BlocksBridge.Log(LogLevel.Warn, $"blocks: a data file names the mod attribute \"{k}\", which no loaded mod defines (Attributes.Define): it grants nothing");
        return missing;
    }
}

internal sealed class TemplateRefConverter : JsonConverter<TemplateRef>
{
    public override TemplateRef Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o) => new(r.GetString() ?? "");
    public override void Write(Utf8JsonWriter w, TemplateRef v, JsonSerializerOptions o) => w.WriteStringValue(v.Value);
}

internal sealed class SoundRefConverter : JsonConverter<SoundRef>
{
    public override SoundRef Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o) => new(r.GetString() ?? "");
    public override void Write(Utf8JsonWriter w, SoundRef v, JsonSerializerOptions o) => w.WriteStringValue(v.Value);
}

// "vfx": "burst", or { "name": "burst", "slot": "chest", "offset": [0, 1, 0], "attach": false }
internal sealed class VfxRefConverter : JsonConverter<VfxRef>
{
    public override VfxRef? Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o)
    {
        if (r.TokenType == JsonTokenType.String) return new VfxRef(r.GetString()!);
        using var doc = JsonDocument.ParseValue(ref r);
        string? name = null;
        VfxSlot? slot = null;
        Vector3? offset = null;
        var attach = true;
        double? seconds = null;
        Dictionary<string, VfxValue>? parameters = null;
        string? tint = null;
        float? size = null;
        var loop = false;
        foreach (var p in doc.RootElement.EnumerateObject())
        {
            switch (p.Name)
            {
                case "name": name = p.Value.GetString(); break;
                case "slot": slot = p.Value.Deserialize<VfxSlot>(o); break;
                case "attach": attach = p.Value.GetBoolean(); break;
                case "seconds": seconds = p.Value.GetDouble(); break;
                case "parameters": parameters = p.Value.Deserialize<Dictionary<string, VfxValue>>(o); break;
                case "tint": tint = p.Value.GetString(); break;
                case "size": size = p.Value.GetSingle(); break;
                case "loop": loop = p.Value.GetBoolean(); break;
                case "offset":
                    var a = p.Value.EnumerateArray().Select(x => x.GetSingle()).ToArray();
                    if (a.Length != 3) throw new JsonException("offset takes [x, y, z]");
                    offset = new Vector3(a[0], a[1], a[2]);
                    break;
                default: throw new JsonException($"\"{p.Name}\" is not part of a vfx; it takes name, slot, offset, attach, seconds, loop, parameters, tint and size");
            }
        }
        return new VfxRef(name ?? throw new JsonException("a vfx needs a name")) { Slot = slot, WrittenOffset = offset, Attach = attach, Seconds = seconds, Parameters = parameters, Tint = tint, Size = size, Loop = loop };
    }

    public override void Write(Utf8JsonWriter w, VfxRef v, JsonSerializerOptions o)
    {
        w.WriteStartObject();
        w.WriteString("name", v.Name);
        if (v.Slot is { } slot)
        {
            w.WritePropertyName("slot");
            JsonSerializer.Serialize(w, slot, o);
        }
        if (v.WrittenOffset is { } offset)
        {
            w.WriteStartArray("offset");
            w.WriteNumberValue(offset.X); w.WriteNumberValue(offset.Y); w.WriteNumberValue(offset.Z);
            w.WriteEndArray();
        }
        w.WriteBoolean("attach", v.Attach);
        if (v.Seconds is { } seconds) w.WriteNumber("seconds", seconds);
        if (v.Loop) w.WriteBoolean("loop", true);
        if (v.Parameters is { Count: > 0 } parameters)
        {
            w.WritePropertyName("parameters");
            JsonSerializer.Serialize(w, parameters, o);
        }
        if (v.Tint is { } tint) w.WriteString("tint", tint);
        if (v.Size is { } size) w.WriteNumber("size", size);
        w.WriteEndObject();
    }
}

// a premade's key ("move-speed"), an attribute's debug name ("CritChance_Adder_Melee", ":points"/":share"/":resist" to pick the kind),
// its id ("0xaca624c1"), or a GUID for an attribute with no premade (taken as a share; in C#, new Stat(...) says which)
internal sealed class StatConverter : JsonConverter<Stat>
{
    private static Stat Parse(string? s) => Stat.FromKey(s) ?? Stat.OfModKey(s) ?? throw new JsonException(
        $"\"{s}\" is not a stat: a premade's key ({string.Join(", ", Stat.All.Select(x => x.Key))}), a GameAttributes name (\"CritChance_Adder_Melee\"), \"0x\" and 8 hex digits, a GUID, or a mod attribute's key (\"mymod:spell-echo\")");

    public override Stat Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o) => Parse(r.GetString());
    public override void Write(Utf8JsonWriter w, Stat v, JsonSerializerOptions o) => w.WriteStringValue(v.Key);
    public override Stat ReadAsPropertyName(ref Utf8JsonReader r, Type t, JsonSerializerOptions o) => Parse(r.GetString());
    public override void WriteAsPropertyName(Utf8JsonWriter w, Stat v, JsonSerializerOptions o) => w.WritePropertyName(v.Key);
}

// "tweak": { "maxStackSize": 5 }: paths as a data pack writes them, of the section the block makes
internal abstract class TweakConverter(string section) : JsonConverter<FieldValues>
{
    public override FieldValues Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o)
    {
        var values = new FieldValues();
        using var doc = JsonDocument.ParseValue(ref r);
        if (doc.RootElement.ValueKind != JsonValueKind.Object) throw new JsonException("tweak takes an object of game field paths and values");
        foreach (var p in doc.RootElement.EnumerateObject())
            values.Add(new Field<System.Text.Json.Nodes.JsonNode>(section, p.Name), System.Text.Json.Nodes.JsonNode.Parse(p.Value.GetRawText())!);
        return values;
    }

    public override void Write(Utf8JsonWriter w, FieldValues v, JsonSerializerOptions o)
    {
        w.WriteStartObject();
        foreach (var (k, x) in v)
        {
            w.WritePropertyName(k);
            JsonSerializer.Serialize(w, x, o);
        }
        w.WriteEndObject();
    }
}

internal sealed class ItemTweakConverter() : TweakConverter("items");
internal sealed class BuffTweakConverter() : TweakConverter("buffs");
internal sealed class TemplateTweakConverter() : TweakConverter("templates");
