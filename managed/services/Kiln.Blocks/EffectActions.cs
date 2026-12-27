// SPDX-License-Identifier: MIT
// Effect parts of 0.2.0-dev.32.37 (More Spells K3, K4, K10, K17): a place at the caster's aim (kiln.AimPoint), a teleport, a leech
// of the triggering hit, a dig. Each is a generic building block, not a spell:
//  - At = Aim: the program asks kiln.AimPoint (Kiln.Abilities/AimNative.cs) for the caster's aim point and puts the effect's place there.
//  - Leech: compiled as the game's own Perk_Leech_OnDamage_Dealt_Percentage_* program does it: the hit event's healthChange times a share,
//    subtracted from the caster's attribute (healthChange of a damaging hit is below 0). Only where a hit event is read (a wielder's OnHit/OnKill).
//  - Teleport, Dig: the program says kiln.Signal(where or who, tag), and the server does it in the next Pre with Blink.To and Terrain
//    damage (Explosions.Damage), which a program cannot call. Their tags are 0xB111xxxx.
//  - OnFail (since the teleport-blink lane): what the server refuses (a teleport's checks, a dig's sight) and an aim the program finds
//    none of run the effect's OnFail effects as a program on the server (EffectEmitter.TargetProgram), and post EffectFailedEvent.
using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Kiln;

/// <summary>Where an effect's place, a zone or a summon is (<see cref="EffectBlock.At"/>, <see cref="ZoneBlock.At"/>,
/// <see cref="SummonBlock.At"/>). Since 0.2.0-dev.32.37.</summary>
public enum PlaceAt
{
    /// <summary>Where it happens: an effect's own place or target, a zone or a summon in front of the caster.</summary>
    Here = 0,
    /// <summary>The point the caster aims at: the camera's view ray to the first surface within the range, else the ground
    /// below the ray's end (<c>Players.AimPoint</c>). Where the caster is no player or has no aim on the ground within reach,
    /// <see cref="Here"/>.</summary>
    Aim = 1,
}

/// <summary>Where a <see cref="TeleportBlock"/> moves its target to. Since 0.2.0-dev.32.37.</summary>
public enum TeleportTo
{
    /// <summary>The point the caster aims at (<see cref="EffectBlock.AimRange"/>): a blink.</summary>
    Aim = 0,
    /// <summary>The effect's place: where a projectile landed, the centre of the area, or with <see cref="EffectBlock.At"/>
    /// = aim, the aim. With a target and no place of its own, the target's position (with <see cref="EffectBlock.On"/> =
    /// caster: the caster goes to what was hit).</summary>
    Place = 1,
    /// <summary>Where the target respawns, when it is a player (<c>Players.RespawnPointOf</c>: its Flame Altar or save point,
    /// else the start location), landing on the spawn point's pads as a respawn does: a recall. Since 0.2.0-dev.32.37.</summary>
    Respawn = 2,
    /// <summary>A fixed point of the world, <see cref="TeleportBlock.Point"/> (JSON <c>"to": {"x": .., "y": .., "z": ..}</c>):
    /// a portal's other end. The same checks as a blink (sight from the target's chest, footing, <see cref="EffectBlock.OnFail"/>);
    /// a far point is usually out of sight, so a portal says <c>sight: off</c>. Since 0.2.0-dev.32.37.</summary>
    Point = 3,
}

/// <summary>Items an effect gives (<see cref="EffectBlock.Gives"/>): to the target, or with <see cref="EffectBlock.On"/> =
/// caster to the caster. What does not fit a full inventory drops at their feet as the game's own loose pickup
/// (<c>Items.GiveOrDrop</c>). It runs on the server a step after the effect. Since 0.2.0-dev.32.37.</summary>
public sealed record GiveBlock
{
    /// <summary>The item: an item block of this mod by name, <c>"other-mod:name"</c>, or one of the game's items by its name
    /// (<c>GameItems</c>) or id. Required.</summary>
    public required string Item { get; init; }
    /// <summary>How many, 1 to 65535.</summary>
    public int Count { get; init; } = 1;
}

/// <summary>A teleport (<see cref="EffectBlock.Teleport"/>): the effect's target, or with <see cref="EffectBlock.On"/> =
/// caster the caster, is moved by the game's own teleport (as fast travel moves a player) with its ground search, the
/// nearest walkable spot within about 10 m. The move lands two or three server steps after the effect. Players, NPCs,
/// animals and creatures move; props do not. Since 0.2.0-dev.32.37.</summary>
public sealed record TeleportBlock
{
    /// <summary>Where to: the caster's aim (the default), the effect's place, where the target respawns, or a fixed
    /// <see cref="Point"/>.</summary>
    [JsonIgnore]
    public TeleportTo To { get; init; } = TeleportTo.Aim;

    /// <summary>With <see cref="To"/> = <see cref="TeleportTo.Point"/>: the world point, in metres (finite numbers). JSON:
    /// <c>"to": {"x": 120.5, "y": 42, "z": -310}</c>. Since 0.2.0-dev.32.37.</summary>
    [JsonIgnore]
    public WorldPosition? Point { get; init; }

    /// <summary>JSON <c>"to"</c>: <c>"aim"</c>, <c>"place"</c>, <c>"respawn"</c>, or a point <c>{"x", "y", "z"}</c>.</summary>
    [JsonInclude, JsonPropertyName("to"), JsonConverter(typeof(TeleportToJson))]
    internal TeleportToJson.Value ToJson
    {
        get => new(To, Point);
        init => (To, Point) = (value.To, value.Point);
    }

    /// <summary>JSON <c>"point"</c> is no field: the point is <c>"to"</c>. Refused with that said, never ignored (an ignored C#
    /// property's JSON name would otherwise pass unread).</summary>
    [JsonInclude, JsonPropertyName("point"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    internal JsonElement? PointJson
    {
        get => null;
        init => throw new JsonException("a teleport's point is its \"to\": \"to\": { \"x\": .., \"y\": .., \"z\": .. }");
    }

    /// <summary>What counts as in the way from the target's chest to the destination (<c>Queries.LineOfSightBetween</c>):
    /// <see cref="LineOfSight.Voxels"/> (the default; JSON <c>"voxels"</c> or <c>true</c>), walls, floors and the ground;
    /// <see cref="LineOfSight.Doors"/> (JSON <c>"doors"</c>, since the teleport-blink lane of 0.2.0-dev.32.37), closed doors,
    /// gates and hatches too, and nothing else (props, furniture, chests and creatures never stop it: Kiln has no ray against
    /// them); null (JSON <c>"off"</c> or <c>false</c>), no check: straight there, through what is between. A way that
    /// cannot be read now (not loaded, the step's ray budget spent) is refused, never taken unchecked.</summary>
    [JsonConverter(typeof(SightJson))]
    public LineOfSight? Sight { get; init; } = LineOfSight.Voxels;

    /// <summary>True (the default): with something in the way, the move stops 0.6 m short of it (refused only when that
    /// leaves less than 0.5 m to move). False: anything in the way refuses the teleport, and <see cref="EffectBlock.OnFail"/>
    /// runs. Since 0.2.0-dev.32.37 (teleport-blink).</summary>
    public bool StopShort { get; init; } = true;

    /// <summary>How it finds its footing (since 0.2.0-dev.32.37, teleport-blink): <see cref="GroundSearch.Below"/> (the default;
    /// JSON <c>"below"</c> or <c>true</c>), straight down from the (stopped) destination at most <see cref="MaxGroundOffset"/>
    /// through the sight check, refused when there is none, so it never lands in the air or off the checked way; for a teleport
    /// to the aim where the view met no surface, from the view's end in the air (aiming over a cliff or at the sky is refused,
    /// not a drop to the ground far below). <see cref="GroundSearch.Game"/> (<c>"game"</c>): the game's own search, the nearest
    /// walkable spot within about 10 m, never refused, in the air with none (before this option, the only one).
    /// <see cref="GroundSearch.Off"/> (<c>"off"</c> or <c>false</c>): exactly at the (stopped) destination.</summary>
    [JsonConverter(typeof(GroundJson))]
    public GroundSearch FindGround { get; init; } = GroundSearch.Below;

    /// <summary>Metres, 0 to 100 (default 10): how far below <see cref="GroundSearch.Below"/> looks. Since 0.2.0-dev.32.37
    /// (teleport-blink).</summary>
    public float MaxGroundOffset { get; init; } = (float)BlinkOptions.DefaultGroundOffset;

    /// <summary>The checks as <see cref="Blink"/> takes them.</summary>
    internal BlinkOptions Options => new() { Sight = Sight, StopShort = StopShort, FindGround = FindGround, MaxGroundOffset = MaxGroundOffset };
}

/// <summary>JSON of a teleport's <c>to</c>: <c>"aim"</c>, <c>"place"</c>, <c>"respawn"</c>, or a fixed point <c>{"x": .., "y": .., "z": ..}</c>.</summary>
internal sealed class TeleportToJson : JsonConverter<TeleportToJson.Value>
{
    internal readonly record struct Value(TeleportTo To, WorldPosition? Point);

    public override Value Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
            return reader.GetString() switch
            {
                "aim" => new(TeleportTo.Aim, null),
                "place" => new(TeleportTo.Place, null),
                "respawn" => new(TeleportTo.Respawn, null),
                var other => throw new JsonException($"\"{other}\" is no destination: \"aim\", \"place\", \"respawn\" or a point {{\"x\", \"y\", \"z\"}}"),
            };
        if (reader.TokenType != JsonTokenType.StartObject)
            throw new JsonException("a teleport's to is \"aim\", \"place\", \"respawn\" or a point {\"x\", \"y\", \"z\"}");
        double? x = null, y = null, z = null;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            var name = reader.GetString();
            reader.Read();
            if (reader.TokenType != JsonTokenType.Number) throw new JsonException($"a point's {name} is a number of metres");
            var v = reader.GetDouble();
            switch (name)
            {
                case "x": x = v; break;
                case "y": y = v; break;
                case "z": z = v; break;
                default: throw new JsonException($"a point has x, y and z, not {name}");
            }
        }
        if (x is not { } px || y is not { } py || z is not { } pz) throw new JsonException("a point needs x, y and z");
        return new(TeleportTo.Point, new WorldPosition(px, py, pz));
    }

    public override void Write(Utf8JsonWriter writer, Value value, JsonSerializerOptions options)
    {
        if (value.To == TeleportTo.Point && value.Point is { } p)
        {
            writer.WriteStartObject();
            writer.WriteNumber("x", p.X);
            writer.WriteNumber("y", p.Y);
            writer.WriteNumber("z", p.Z);
            writer.WriteEndObject();
            return;
        }
        writer.WriteStringValue(value.To switch { TeleportTo.Place => "place", TeleportTo.Respawn => "respawn", TeleportTo.Point => "point", _ => "aim" });
    }
}

/// <summary>JSON of a ground search: <c>"below"</c>, <c>"game"</c>, <c>"off"</c>, or <c>true</c> (below) and <c>false</c> (off).</summary>
internal sealed class GroundJson : JsonConverter<GroundSearch>
{
    public override GroundSearch Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => reader.TokenType switch
    {
        JsonTokenType.True => GroundSearch.Below,
        JsonTokenType.False => GroundSearch.Off,
        JsonTokenType.String => reader.GetString() switch
        {
            "below" => GroundSearch.Below,
            "game" => GroundSearch.Game,
            "off" => GroundSearch.Off,
            var other => throw new JsonException($"\"{other}\" is no ground search: \"below\", \"game\" or \"off\""),
        },
        _ => throw new JsonException("a ground search is \"below\", \"game\", \"off\", true or false"),
    };

    public override void Write(Utf8JsonWriter writer, GroundSearch value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value switch { GroundSearch.Game => "game", GroundSearch.Off => "off", _ => "below" });
}

/// <summary>JSON of a sight option: <c>"voxels"</c>, <c>"doors"</c> (voxels and closed doors), <c>"off"</c>, or <c>true</c> (voxels) and
/// <c>false</c> (off).</summary>
internal sealed class SightJson : JsonConverter<LineOfSight?>
{
    public override bool HandleNull => true;

    public override LineOfSight? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => reader.TokenType switch
    {
        JsonTokenType.True => LineOfSight.Voxels,
        JsonTokenType.False or JsonTokenType.Null => null,
        JsonTokenType.String => reader.GetString() switch
        {
            "voxels" => LineOfSight.Voxels,
            "doors" => LineOfSight.Doors,
            "off" => null,
            var other => throw new JsonException($"\"{other}\" is no sight: \"voxels\", \"doors\" or \"off\""),
        },
        _ => throw new JsonException("a sight is \"voxels\", \"doors\", \"off\", true or false"),
    };

    public override void Write(Utf8JsonWriter writer, LineOfSight? value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value switch { LineOfSight.Voxels => "voxels", LineOfSight.Doors => "doors", _ => "off" });
}

/// <summary>Shares of the damage a hit actually dealt (what the target lost, after armour) that the caster gets back
/// (<see cref="EffectBlock.Leech"/>): 0.25 is a quarter. The game's own leech perks, copied: the hit that triggered the
/// effect, in a weapon's, armour's, perk's or talent's <c>OnHit</c> or <c>OnKill</c>. A target without the attribute (mana
/// on most creatures) gets nothing more than its maximum allows. Since 0.2.0-dev.32.37.</summary>
public sealed record LeechBlock
{
    /// <summary>Share given back as health.</summary>
    public float Health { get; init; }
    /// <summary>Share given back as mana.</summary>
    public float Mana { get; init; }
    /// <summary>Share given back as stamina.</summary>
    public float Stamina { get; init; }
}

/// <summary>How hard a <see cref="DigBlock"/> digs: the game's own blasts (<c>TerrainStrength</c>'s presets).</summary>
public enum DigStrength
{
    /// <summary>A meteor's (3000, 2500, 2000, 1500, 100): earth and stone, and very hard material a little.</summary>
    Meteor = 0,
    /// <summary>Soft ground only (200, 100, 0, 0, 0): dirt, sand, snow.</summary>
    Soft,
    /// <summary>A first-tier bomb (3000, 2500, 2000, 1500, 25).</summary>
    Tnt,
    /// <summary>A third-tier bomb (very hard 50).</summary>
    TntT3,
    /// <summary>A fourth-tier bomb (very hard 75).</summary>
    TntT4,
    /// <summary>A scavenger mine (4000, 3500, 3000, 2500, 100).</summary>
    Mine,
    /// <summary>An explosive barrel (6000, 5500, 5000, 4500, 100).</summary>
    Barrel,
}

/// <summary>A dig (<see cref="EffectBlock.Dig"/>): the ground at the effect's place is blasted out once, the way a bomb's
/// crater is, by the game's own terraforming (its hardness rules, drops and replication). The caster owns it: Kiln's
/// protection zones are asked first, and when the caster is a player the game checks that player's right to terraform
/// and to build in a base the blast touches. It can't raise ground. It runs on the server a step after the effect.
/// Since 0.2.0-dev.32.37.</summary>
public sealed record DigBlock
{
    /// <summary>Metres, 0.25 to 8.</summary>
    public float Radius { get; init; } = 2.5f;
    /// <summary>How hard it digs.</summary>
    public DigStrength Strength { get; init; } = DigStrength.Meteor;
    /// <summary>True: a bore into the surface: from the place on, along the line from the caster's chest through it, blasts
    /// at most <see cref="Radius"/> metres apart down to <see cref="Depth"/> metres past the place, at most
    /// <see cref="MaxBlasts"/> of them (a mod starts 8 blasts a server step, more wait their turn), so a bore of a small radius
    /// ends short of a deep <see cref="Depth"/> (7 radii past the place). False (the default): one blast at
    /// the place. Since the teleport-blink lane of 0.2.0-dev.32.37 it digs from where a projectile stopped on into what it hit;
    /// before, it dug the flown path from the caster, which is air.</summary>
    public bool Along { get; init; }
    /// <summary>With <see cref="Along"/>: how far past the place the bore reaches, in metres (0 to 32, default 4; at most 7
    /// <see cref="Radius"/> past it, as far as <see cref="MaxBlasts"/> blasts reach). Since
    /// 0.2.0-dev.32.37 (teleport-blink).</summary>
    public float Depth { get; init; } = 4;
    /// <summary>True: natural ground only, as the shipped world has it. A blast whose sphere holds a voxel a player placed or one
    /// whose origin Kiln cannot tell (not loaded) is not dug at all, since the game's terraforming spares no single cells; a
    /// bore (<see cref="Along"/>) stops at the first such blast, and with none dug <see cref="EffectBlock.OnFail"/> runs.
    /// Whether a voxel is a player's is <c>Build.BlockAt</c>'s provenance, a comparison of each cell with the shipped world, not
    /// a record of who placed it: a building block of another material than the shipped cell's, or terrain where the shipped
    /// cell had none (a raised mound, a wall of earth), is a player's; the game's own ruins and buildings, and terrain a player
    /// dug, refilled or repainted where the shipped world had terrain (farm soil laid into the ground), count as natural and are
    /// dug as far as <see cref="Strength"/> breaks them. Every cell's origin is read: <see cref="Radius"/> at most
    /// <see cref="MaxNaturalRadius"/>. False (the default): everything the strength breaks, as before. Since 0.2.0-dev.32.37
    /// (teleport-blink).</summary>
    public bool Natural { get; init; }
    /// <summary>True (the default): the crater stays after a restart outside a base, as a player's digging does.</summary>
    public bool Keep { get; init; } = true;

    /// <summary>Null (the default, JSON <c>"off"</c>): no check. <see cref="LineOfSight.Voxels"/> or <see cref="LineOfSight.Doors"/>:
    /// the line from the caster's chest to the place (with <see cref="Along"/>, to the first blast) has to be clear of it, up
    /// to 0.5 m short of the place, so a modified client's camera can't dig behind a wall; otherwise nothing is dug and
    /// <see cref="EffectBlock.OnFail"/> runs. Since 0.2.0-dev.32.37 (teleport-blink).</summary>
    [JsonConverter(typeof(SightJson))]
    public LineOfSight? Sight { get; init; }

    /// <summary>The most blasts one <see cref="Along"/> dig makes (a mod starts 8 a server step).</summary>
    public const int MaxBlasts = 8;
    /// <summary>The largest <see cref="Radius"/> with <see cref="Natural"/> (its per-cell provenance read).</summary>
    public const float MaxNaturalRadius = 4;
}

/// <summary>Why an effect did not happen (<see cref="EffectFailedEvent"/>, <see cref="EffectBlock.OnFail"/>). Since 0.2.0-dev.32.37.</summary>
public enum EffectFailure
{
    /// <summary>The effect is at the caster's aim (<see cref="PlaceAt.Aim"/>, a teleport to the aim) and there was none: the caster
    /// is no player, looked at the sky, or nothing on the ground was within reach.</summary>
    NoAim = 0,
    /// <summary>Something is in the way (<see cref="TeleportBlock.Sight"/>, <see cref="DigBlock.Sight"/>).</summary>
    Blocked = 1,
    /// <summary>No ground within <see cref="TeleportBlock.MaxGroundOffset"/>.</summary>
    NoGround = 2,
    /// <summary>The way or the landing is outside the world's voxel grid.</summary>
    OutOfBounds = 3,
    /// <summary>The way, the ground or the respawn point could not be read now.</summary>
    NotKnown = 4,
    /// <summary>The checks passed and the game's teleport did not move the target.</summary>
    NotMoved = 5,
}

/// <summary>An effect of a mod's blocks did not happen (since 0.2.0-dev.32.37): a <see cref="TeleportBlock"/> or a sighted
/// <see cref="DigBlock"/> was refused, or an effect at the caster's aim that has <see cref="EffectBlock.OnFail"/> found no aim.
/// Posted on the server, on the tick thread, a step or a few after the effect (a teleport's when its checks or the game's teleport
/// end), as the effect's <see cref="EffectBlock.OnFail"/> starts. Observe only: give back what the cast cost, tell the player, count.</summary>
[ServerOnly]
public sealed class EffectFailedEvent : KilnEvent
{
    internal EffectFailedEvent(string mod, string block, EntityId caster, EntityId target, EffectFailure failure, string reason, BlinkResult? blink)
    {
        Mod = mod;
        Block = block;
        Caster = caster;
        Target = target;
        Failure = failure;
        Reason = reason;
        Blink = blink;
    }

    /// <summary>The mod whose block it is.</summary>
    public string Mod { get; }
    /// <summary>The block the effect is in, as "kind name" (<c>"spell blink"</c>).</summary>
    public string Block { get; }
    /// <summary>Who cast it (the effect's caster); <see cref="EntityId.None"/> when the server did not learn it.</summary>
    public EntityId Caster { get; }
    /// <summary>What it was for: the teleported target, or for a dig and an aim with no target, the caster.</summary>
    public EntityId Target { get; }
    /// <summary>Why it did not happen.</summary>
    public EffectFailure Failure { get; }
    /// <summary>Why, in words.</summary>
    public string Reason { get; }
    /// <summary>A teleport's checks and the game's teleport (<see cref="BlinkResult"/>); null for the rest.</summary>
    public BlinkResult? Blink { get; }

    /// <summary>One line for a log.</summary>
    public override string ToString() => $"{Mod} {Block}: {Failure} for {Target}: {Reason}";
}

/// <summary>What the server does when an effect's program signals a teleport or a dig.</summary>
internal static class EffectActions
{
    internal const uint TagBit = SignalTags.EffectAction;
    // By: the caster, signalled first in the same step (a signal carries no root); Fail: an aim the program found none of
    internal enum Kind : byte { By, TeleportPlace, TeleportWho, Dig, TeleportRespawn, Give, Fail, TeleportPoint }
    internal sealed record Spec(string Mod, Kind Kind, float AimRange, TeleportBlock? Teleport, DigBlock? Dig, string? Item = null, int Count = 0)
    {
        /// <summary>The block, for <see cref="EffectFailedEvent.Block"/>.</summary>
        public string Block { get; init; } = "";
        /// <summary>The program of the effect's OnFail (<see cref="EffectEmitter.TargetProgram"/>); empty: none.</summary>
        public Guid FailProgram { get; init; }
    }

    private static readonly object Gate = new();
    private static readonly Dictionary<uint, Spec> Specs = new();
    private static readonly Dictionary<uint, (ulong Step, WorldPosition At)> Places = new();  // by impact id: a TeleportPlace's place
    private static readonly Dictionary<uint, (ulong Step, EntityId Who)> Casters = new();      // by impact id: a By's caster
    private static IDisposable? _signals;
    private static readonly HashSet<string> Warned = new();

    /// <summary>The tag a program signals for <paramref name="spec"/>.</summary>
    internal static uint Tag(Spec spec)
    {
        var key = $"{spec.Mod}|{spec.Kind}|{spec.AimRange}|{spec.Teleport}|{spec.Dig}|{spec.Item}|{spec.Count}|{spec.Block}|{spec.FailProgram}";
        var low = BlockIds.Fnv(key) & 0xFFFF;
        lock (Gate)
            for (;; low = (low + 1) & 0xFFFF)
            {
                var tag = TagBit | low;
                if (Specs.TryGetValue(tag, out var have) && have != spec) continue;
                Specs[tag] = spec;
                return tag;
            }
    }

    internal static Spec? SpecOf(uint tag)
    {
        lock (Gate) return Specs.GetValueOrDefault(tag);
    }

    /// <summary>From Kiln.Blocks' service tick: the subscription is the service's, not a mod's.</summary>
    internal static void Subscribe()
    {
        lock (Gate)
            if (Specs.Count > 0) _signals ??= Events.On<ImpactSignalEvent>(OnSignal);
    }

    /// <summary>The value of a WorldTransform signal: its position (32.32 fixed point metres).</summary>
    internal static WorldPosition? PositionOf(byte[] value)
    {
        if (value.Length < 24) return null;
        const double Fixed = 4294967296.0;
        return new WorldPosition(BinaryPrimitives.ReadInt64LittleEndian(value) / Fixed, BinaryPrimitives.ReadInt64LittleEndian(value.AsSpan(8)) / Fixed,
            BinaryPrimitives.ReadInt64LittleEndian(value.AsSpan(16)) / Fixed);
    }

    internal static void OnSignal(ImpactSignalEvent e)  // internal: tests send signals
    {
        if ((e.Tag & 0xFFFF0000) != TagBit || SpecOf(e.Tag) is not { } spec) return;
        try
        {
            switch (spec.Kind)
            {
                case Kind.By:  // who casts: before a dig's place, a teleport's or a failure (a signal carries no root)
                    lock (Gate) Casters[e.Impact.ImpactId] = (e.Step, e.AsEntity);
                    return;
                case Kind.TeleportPlace:
                    if (PositionOf(e.Value) is { } at)
                        lock (Gate) Places[e.Impact.ImpactId] = (e.Step, at);
                    return;
                case Kind.TeleportWho:
                {
                    (ulong Step, WorldPosition At) place;
                    lock (Gate)
                        if (!Places.Remove(e.Impact.ImpactId, out place) || place.Step != e.Step) return;
                    if (e.AsEntity is { IsNone: false } who) Move(spec, CasterOf(e), who, place.At);
                    return;
                }
                case Kind.Dig:
                {
                    // the caster's signal comes first in the same step; without it (a signal the core dropped: its queue was
                    // full) the dig does not run, rather than run with no owner and so without the player's build rights
                    var by = CasterOf(e);
                    if (by.IsNone)
                    {
                        Note(spec, "dig: its caster's signal did not arrive in its step (the signal queue was full?): not dug");
                        return;
                    }
                    if (PositionOf(e.Value) is { } where) Dig(spec, by, where);
                    return;
                }
                case Kind.TeleportPoint:  // a fixed point (to: {x, y, z}): the target moves there with a blink's checks
                    if (e.AsEntity is { IsNone: false } mover && spec.Teleport?.Point is { } point) Move(spec, CasterOf(e), mover, point);
                    return;
                case Kind.TeleportRespawn:
                {
                    var who = e.AsEntity;
                    if (who.IsNone || !Players.IsPlayer(who)) return;
                    if (Players.RespawnPointOf(who) is not { } home)
                    {
                        Note(spec, $"teleport: the respawn point of {who} is not known now");
                        Fail(spec, CasterOf(e), who, EffectFailure.NotKnown, "the respawn point is not known now", null);
                        return;
                    }
                    Run(spec, "teleport", () => _ = Home(spec, CasterOf(e), who, Kiln.Teleport.ToSpawnPoint(who, home.SpawnPoint)));
                    return;
                }
                case Kind.Give:
                {
                    var who = e.AsEntity;
                    if (who.IsNone || spec.Item is null) return;
                    if (Items.Lookup(spec.Item) is not { } item)
                    {
                        Note(spec, $"gives: no item {spec.Item} in the game's items");
                        return;
                    }
                    // as the block's mod, on its scheduler: GiveOrDrop awaits the give and then drops the rest, which must come back to the
                    // tick thread (lab 12-11: from here, with no scheduler, the drop of a full bag threw "Spawn.Inspect must be called on the
                    // tick thread" in a pool continuation and nothing dropped)
                    Run(spec, "gives", () => _ = Items.GiveOrDrop(who, item.Id, spec.Count));
                    return;
                }
                case Kind.Fail:  // the program found no aim: its target (the caster where it has none)
                    if (e.AsEntity is { IsNone: false } failed)
                        Fail(spec, CasterOf(e), failed, EffectFailure.NoAim, "no aim point: the caster is no player, looked at the sky or had nothing on the ground within reach", null);
                    return;
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or KilnUnavailableException or NotSupportedException)
        {
            Note(spec, $"{spec.Kind} did not go through: {ex.Message}");
        }
        finally
        {
            lock (Gate)
            {
                if (Places.Count > 64)
                    foreach (var k in Places.Where(kv => kv.Value.Step + 4 < e.Step).Select(kv => kv.Key).ToList()) Places.Remove(k);
                if (Casters.Count > 64)
                    foreach (var k in Casters.Where(kv => kv.Value.Step + 4 < e.Step).Select(kv => kv.Key).ToList()) Casters.Remove(k);
            }
        }
    }

    /// <summary>The caster this impact signalled in this step (<see cref="Kind.By"/>), or none.</summary>
    private static EntityId CasterOf(ImpactSignalEvent e)
    {
        lock (Gate) return Casters.TryGetValue(e.Impact.ImpactId, out var by) && by.Step == e.Step ? by.Who : EntityId.None;
    }

    /// <summary>Tests: Blink.To's stand-in.</summary>
    internal static Func<EntityId, WorldPosition, BlinkOptions, Task<BlinkResult>>? BlinkOverride;

    /// <summary>Tests: AimCache.GroundAimEnd's stand-in (caster, range).</summary>
    internal static Func<EntityId, float, WorldPosition?>? AimEndOverride;

    private static void Move(Spec spec, EntityId caster, EntityId who, WorldPosition to)
    {
        var tp = spec.Teleport ?? new TeleportBlock();
        var options = tp.Options;
        // a teleport to the aim whose view met no surface: its footing is looked for from the view's end, in the air, not from the
        // ground far below it (aiming over a cliff or at the sky fails closed); the game's search keeps the ground point, as before
        if (tp.To == TeleportTo.Aim && tp.FindGround == GroundSearch.Below && !caster.IsNone &&
            (AimEndOverride is { } f0 ? f0(caster, spec.AimRange) : AimCache.GroundAimEnd(caster.Value, spec.AimRange)) is { } end)
            to = end;
        Run(spec, "teleport", () => _ = Moved(spec, caster, who, BlinkOverride is { } f ? f(who, to, options) : Blink.To(who, to, options)));
    }

    // as the block's mod, on its scheduler: the teleport's task completes on the tick thread and the awaits come back there
    private static void Run(Spec spec, string what, Action action)
    {
        var mod = Kiln.Mods.Get(spec.Mod)?.Info is { } info ? ModContext.FindLive(info) : null;
        if (mod is null)
        {
            if (BlinkOverride is not null) action();  // tests: no mod is loaded
            else Note(spec, $"{what}: the mod is not loaded now");
            return;
        }
        ModInvoke.Run(mod, action, $"blocks {what} of {spec.Mod}");
    }

    private static async Task Moved(Spec spec, EntityId caster, EntityId who, Task<BlinkResult> blink)
    {
        try
        {
            var r = await blink;
            if (r.Ok) return;
            var failure = r.Refusal switch
            {
                BlinkRefusal.Blocked => EffectFailure.Blocked,
                BlinkRefusal.NoGround => EffectFailure.NoGround,
                BlinkRefusal.OutOfBounds => EffectFailure.OutOfBounds,
                BlinkRefusal.NotMoved => EffectFailure.NotMoved,
                _ => EffectFailure.NotKnown,
            };
            Fail(spec, caster, who, failure, r.Reason ?? r.Refusal.ToString(), r);
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or KilnUnavailableException or OperationCanceledException)
        {
            Note(spec, $"teleport of {who}: {e.Message}");
        }
    }

    private static async Task Home(Spec spec, EntityId caster, EntityId who, Task<TeleportResult> home)
    {
        try
        {
            var r = await home;
            if (!r.Moved) Fail(spec, caster, who, EffectFailure.NotMoved, $"the game's teleport did not move it: {r.Reason}", null);
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or KilnUnavailableException or OperationCanceledException)
        {
            Note(spec, $"teleport home of {who}: {e.Message}");
        }
    }

    /// <summary>Tests: where EffectFailedEvent goes.</summary>
    internal static Action<EffectFailedEvent>? PostOverride;

    /// <summary>Tests: how OnFail programs are started (program, caster, target).</summary>
    internal static Action<Guid, EntityId, EntityId>? FailRunOverride;

    /// <summary>The effect did not happen: <see cref="EffectFailedEvent"/>, and its OnFail on <paramref name="target"/> with
    /// <paramref name="caster"/> as the caster (the target itself when the caster is not known).</summary>
    internal static void Fail(Spec spec, EntityId caster, EntityId target, EffectFailure failure, string reason, BlinkResult? blink)
    {
        var ev = new EffectFailedEvent(spec.Mod, spec.Block, caster, target, failure, reason, blink);
        if (PostOverride is { } post) post(ev);
        else Events.Post(ev);
        if (spec.FailProgram == Guid.Empty) return;
        var root = caster.IsNone ? target : caster;
        if (FailRunOverride is { } f)
        {
            f(spec.FailProgram, root, target);
            return;
        }
        if (!World.Exists(target) || World.Position(target) is not { } at) return;
        var started = Abilities.RunProgram(spec.FailProgram, at, new ImpactOptions
        {
            Root = root, Tag = "blocks-onfail",
            Configs = new ImpactConfigs { [$"0x{EffectEmitter.CfgTarget:x8}"] = target },
        });
        // RunProgram refuses at once (faulted) or a step later: either way kiln.log says why, once
        _ = started.ContinueWith(t => Note(spec, $"onFail did not start: {t.Exception?.GetBaseException().Message}"),
            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    /// <summary>Whether a dig's way is clear (<see cref="DigBlock.Sight"/>): null when it is, else why not. Pure but for
    /// <paramref name="sight"/>.</summary>
    internal static (EffectFailure Failure, string Reason)? DigWay(WorldPosition chest, WorldPosition place, LineOfSight kind,
        Func<WorldPosition, WorldPosition, LineOfSight, VoxelSightResult> sight)
    {
        var length = Blink.Distance(chest, place);
        if (length < 0.05) return null;
        if (length > Queries.MaxRayLength) return (EffectFailure.NotKnown, $"{length:0.#} m is further than the way can be checked");
        var way = sight(chest, place, kind);
        if (!way.Ok) return (way.Reason == "OutOfGrid" ? EffectFailure.OutOfBounds : EffectFailure.NotKnown, $"the way there is not known now: {way.Reason}");
        if (way.Visible) return null;
        var at = way.BlockedAt ?? way.Obstruction?.Distance ?? 0;
        if (way.Door is null && at >= length - DigReach) return null;  // the surface the place is on
        return (EffectFailure.Blocked, $"{(way.Door is { } d ? $"a closed door ({d.DisplayName})" : "a wall or the ground")} is in the way, {at:0.0} m out");
    }

    /// <summary>Metres short of a dig's place that what is in the way still counts as the place's own surface.</summary>
    internal const double DigReach = 0.5;

    internal static TerrainStrength StrengthOf(DigStrength s) => s switch
    {
        DigStrength.Soft => TerrainStrength.SoftOnly,
        DigStrength.Tnt => TerrainStrength.Tnt,
        DigStrength.TntT3 => TerrainStrength.TntT3,
        DigStrength.TntT4 => TerrainStrength.TntT4,
        DigStrength.Mine => TerrainStrength.Mine,
        DigStrength.Barrel => TerrainStrength.Barrel,
        _ => TerrainStrength.Meteor,
    };

    /// <summary>The centres of a dig: the place, or with <see cref="DigBlock.Along"/> a bore from the place on, along the line from
    /// the caster's chest through it: blasts at most a radius apart (so they make one tunnel), down to the depth or as far as
    /// <see cref="DigBlock.MaxBlasts"/> reach, the place first. Pure.</summary>
    internal static List<WorldPosition> Centres(DigBlock d, WorldPosition? chest, WorldPosition place)
    {
        if (!d.Along || chest is not { } start) return [place];
        double dx = place.X - start.X, dy = place.Y - start.Y, dz = place.Z - start.Z;
        var length = Math.Sqrt(dx * dx + dy * dy + dz * dz);
        if (length < 1e-6) return [place];
        (dx, dy, dz) = (dx / length, dy / length, dz / length);
        // from the place (the surface hit) on into it: at most a radius apart, the last at the depth; past MaxBlasts the bore is
        // shorter than the depth rather than a row of separate pockets (review 12-11: radius 0.25, depth 32 put them 4.6 m apart)
        var depth = Math.Max(0, d.Depth);
        var radius = Math.Max(0.25, d.Radius);
        var n = (int)Math.Clamp(Math.Ceiling(depth / radius) + 1, 1, DigBlock.MaxBlasts);
        var step = n > 1 ? Math.Min(depth / (n - 1), radius) : 0;
        var list = new List<WorldPosition>(n);
        for (var i = 0; i < n; i++) list.Add(new WorldPosition(place.X + dx * step * i, place.Y + dy * step * i, place.Z + dz * step * i));
        return list;
    }

    /// <summary>Whether a blast at <paramref name="at"/> of <paramref name="radius"/> reaches only natural ground
    /// (<see cref="DigBlock.Natural"/>): null when it does, else why not. Pure but for <paramref name="cells"/> (the occupied
    /// cells' centres within the sphere, or null when they cannot be read) and <paramref name="provenance"/>.</summary>
    internal static string? NaturalOnly(WorldPosition at, double radius, Func<WorldPosition, double, IReadOnlyList<WorldPosition>?> cells,
        Func<WorldPosition, BlockProvenance?> provenance)
    {
        if (cells(at, radius) is not { } list) return "the ground there is not loaded";
        foreach (var c in list)
            switch (provenance(c))
            {
                case BlockProvenance.Natural: continue;
                case BlockProvenance.PlayerPlaced: return $"a player-placed voxel at {c}";
                default: return $"a voxel whose origin is not known at {c}";
            }
        return null;
    }

    /// <summary>The blasts of a <see cref="DigBlock.Natural"/> dig: <paramref name="centres"/> up to the first that would reach a
    /// player-placed voxel or one of unknown origin (a bore stops there rather than tunnel on past a player's building), and
    /// in <paramref name="why"/> why it stopped (null: none did). A cell's origin is read once per dig, since a bore's blasts
    /// overlap. Pure but for <paramref name="cells"/> and <paramref name="provenance"/>.</summary>
    internal static List<WorldPosition> NaturalBlasts(IReadOnlyList<WorldPosition> centres, double radius,
        Func<WorldPosition, double, IReadOnlyList<WorldPosition>?> cells, Func<WorldPosition, BlockProvenance?> provenance, out string? why)
    {
        why = null;
        var known = new Dictionary<WorldPosition, BlockProvenance?>();
        BlockProvenance? Once(WorldPosition c) => known.TryGetValue(c, out var p) ? p : known[c] = provenance(c);
        var natural = new List<WorldPosition>(centres.Count);
        foreach (var c in centres)
        {
            try
            {
                why = NaturalOnly(c, radius, cells, Once);
            }
            catch (Exception e) when (e is InvalidOperationException or ArgumentException or KilnUnavailableException or BuildException)
            {
                why = e.Message;
            }
            if (why is not null) break;
            natural.Add(c);
        }
        return natural;
    }

    /// <summary>Tests: the occupied cells within a sphere, and a cell's provenance.</summary>
    internal static Func<WorldPosition, double, IReadOnlyList<WorldPosition>?>? CellsOverride;
    internal static Func<WorldPosition, BlockProvenance?>? ProvenanceOverride;

    private static IReadOnlyList<WorldPosition>? OccupiedCells(WorldPosition at, double radius)
    {
        var box = Build.BoxAround(at, radius, radius, radius);
        if (!Build.TryRead(box, out var cells)) return null;
        var list = new List<WorldPosition>();
        var i = 0;
        for (var z = 0; z < box.SizeZ; z++)
        for (var y = 0; y < box.SizeY; y++)
        for (var x = 0; x < box.SizeX; x++, i++)
        {
            var v = cells[i];
            if (v.Material == 0 || (v.Material < 128 && v.Fill == 0)) continue;  // air: no material, or terrain with no fill
            var c = Build.CenterOf(new CellPos(box.X + x, box.Y + y, box.Z + z));
            if (c.DistanceTo(at) <= radius) list.Add(c);
        }
        return list;
    }

    // A cell's origin (Build.BlockAt), null when it cannot be read (fail closed). An air cell (a terrain or building material the game
    // leaves on an empty cell beside a surface) holds nothing to spare: Natural, else a dig near a ruin would read "not known".
    private static BlockProvenance? ProvenanceAt(WorldPosition c)
    {
        var q = Build.BlockAt(c);
        return q.Info is { Kind: BuildBlockKind.Air } ? BlockProvenance.Natural : q.Info?.Provenance;
    }

    /// <summary>Tests: where a dig blasts (after the mod check).</summary>
    internal static Action<List<WorldPosition>>? DigOverride;

    /// <summary>Tests: the line of sight a dig checks with.</summary>
    internal static Func<WorldPosition, WorldPosition, LineOfSight, VoxelSightResult>? SightOverride;

    private static void Dig(Spec spec, EntityId caster, WorldPosition place)
    {
        var d = spec.Dig!;
        if (d.Sight is { } kind)
        {
            if (World.Position(caster) is not { } feet)
            {
                Fail(spec, caster, caster, EffectFailure.NotKnown, "the caster has no position", null);
                return;
            }
            var eye = feet with { Y = feet.Y + 1.5 };
            var first = Centres(d, eye, place)[0];
            if (DigWay(eye, first, kind, SightOverride ?? ((f, t, s) => Queries.LineOfSightBetween(f, t, s))) is { } no)
            {
                Fail(spec, caster, caster, no.Failure, no.Reason, null);
                return;
            }
        }
        WorldPosition? chest = null;  // the bore's direction (Along only)
        if (d.Along && !caster.IsNone && World.Position(caster) is { } stands) chest = stands with { Y = stands.Y + 1.5 };
        var options = new TerrainDamageOptions { Owner = caster, Keep = d.Keep };
        var strength = StrengthOf(d.Strength);
        var centres = Centres(d, chest, place);
        if (d.Natural)
        {
            centres = NaturalBlasts(centres, d.Radius, CellsOverride ?? OccupiedCells, ProvenanceOverride ?? ProvenanceAt, out var why);
            if (centres.Count == 0)
            {
                Fail(spec, caster, caster, why?.StartsWith("the ground", StringComparison.Ordinal) == true ? EffectFailure.NotKnown : EffectFailure.Blocked,
                    $"natural ground only: {why}", null);
                return;
            }
        }
        if (DigOverride is { } f)
        {
            f(centres);
            return;
        }
        var mod = Kiln.Mods.Get(spec.Mod)?.Info is { } info ? ModContext.FindLive(info) : null;
        if (mod is null)
        {
            Note(spec, "dig: the mod is not loaded now");
            return;
        }
        // as the block's mod (its budget of blasts) and on its scheduler: the blast's awaits come back to the tick thread
        ModInvoke.Run(mod, () =>
        {
            foreach (var at in centres) _ = Report(spec, at, Explosions.Damage(at, d.Radius, strength, options));
        }, $"blocks dig of {spec.Mod}");
    }

    // A dig that did not run says why once per mod and reason (kiln.log), as a mod's own Terrain.Damage result would.
    private static async Task Report(Spec spec, WorldPosition at, Task<TerrainDamageResult> blast)
    {
        try
        {
            var r = await blast;
            if (!r.Ran) Note(spec, $"dig at {at}: {r.Refusal} {r.Reason}");
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or KilnUnavailableException)
        {
            Note(spec, $"dig at {at}: {e.Message}");
        }
    }

    /// <summary>Tests: whether a note for <paramref name="mod"/> starting with <paramref name="start"/> was logged.</summary>
    internal static bool Noted(string mod, string start)
    {
        lock (Gate) return Warned.Any(w => w.StartsWith($"{mod}|{start}", StringComparison.Ordinal));
    }

    private static void Note(Spec spec, string text)
    {
        lock (Gate)
            if (!Warned.Add($"{spec.Mod}|{text}")) return;
        BlocksBridge.Log(LogLevel.Info, $"blocks: {spec.Mod}: {text}");
    }
}

internal sealed partial class EffectEmitter
{
    /// <summary>In a wielder's OnHit or OnKill: the hit event's healthChange (sint32), which <see cref="EffectBlock.Leech"/> reads.</summary>
    private int? _hitHealth;

    /// <summary>kiln.AimPoint's hash (FNV-1a-32 of the name).</summary>
    internal static readonly uint AimPointNative = RunNatives.Fnv("kiln.AimPoint");

    /// <summary>The caster's aim point, written into a place made of what is here first: a transform and its position. The native writes
    /// nothing when there is no aim (not a player, nothing on the ground within reach), so the place stays where it happens; with
    /// <see cref="EffectBlock.OnFail"/>, a <see cref="EffectBlock.Dig"/> or a <see cref="EffectBlock.Teleport"/> to the place, the effect fails instead
    /// (to <paramref name="end"/>, its OnFail on the server).</summary>
    private (int Transform, int Position) AimPlace(EffectBlock e, int? target, int? origin, int id, string path, ProgramBuilder.Label end, int? failOn)
    {
        if (!(e.AimReach > 0 && e.AimReach <= Players.MaxAimRange))
            throw new BlockError(_ctx.Block, $"{path}.aimRange", $"{e.AimReach} must be more than 0 and at most {Players.MaxAimRange}");
        _ctx.WantAim(e.AimReach);
        var t = _b.V($"aimAt{id}", ImpactType.Transform);
        var p = _b.V($"aimPos{id}", ImpactType.Float3);
        // what is here: the target, else the program's own entity (a place program's origin is where it stands)
        var here = target ?? Self();
        _b.Call("getTransform", null, t, p, here);
        _b.Pop();
        AimCall(_b, Caster, _b.VFloat($"aimRange{id}", e.AimReach), t, p, $"aim{id}");
        // no aim: where it happens, as before; but an effect with onFail, and a dig or a teleport to the place at the aim, fail instead
        // (More Spells review: a dig at the aim must never dig at the caster's feet). A teleport to the aim asks for its own aim (and
        // fails without one); one home needs no aim.
        if (e.OnFail is null && e.Dig is null && e.Teleport is not { To: TeleportTo.Place }) _b.Pop();
        else
        {
            var aimed = _b.NewLabel();
            _b.IfTrue(aimed);
            NoAim(e.OnFail, e.AimReach, failOn ?? Caster, $"{id}", path);
            _b.Goto(end);
            _b.Mark(aimed);
        }
        return (t, p);
    }

    private readonly Dictionary<string, Guid> _failPrograms = new();

    /// <summary>The program of an <c>onFail</c> list (compiled once per place it is used: its path), or empty.</summary>
    private Guid FailProgram(IReadOnlyList<EffectRef>? effects, string path)
    {
        if (effects is null) return Guid.Empty;
        if (_failPrograms.TryGetValue(path, out var known)) return known;
        if (effects.Count == 0) return _failPrograms[path] = Guid.Empty;
        var low = _ctx.Low ?? throw new BlockError(_ctx.Block, $"{path}.onFail", "onFail is made where a block is lowered (Blocks.Define, blocks/*.json)");
        var key = $"{_ctx.Block.Replace(' ', '.')}.{path}.onFail";
        var (g, blob, listing) = TargetProgram(_ctx, key, effects, $"{path}.onFail");
        low.Program(g, key, blob, listing);
        return _failPrograms[path] = g;
    }

    /// <summary>A spec of an action: its block and its onFail's program.</summary>
    private EffectActions.Spec ActionSpec(IReadOnlyList<EffectRef>? onFail, float aimReach, string path, EffectActions.Kind kind, TeleportBlock? tp = null, DigBlock? dig = null) =>
        new(_ctx.Mod.Id, kind, aimReach, tp, dig) { Block = _ctx.Block, FailProgram = FailProgram(onFail, path) };

    private EffectActions.Spec ActionSpec(EffectBlock e, string path, EffectActions.Kind kind, TeleportBlock? tp = null, DigBlock? dig = null) =>
        ActionSpec(e.OnFail, e.AimReach, path, kind, tp, dig);

    /// <summary>Who casts, for the server: signalled before an action that may fail.</summary>
    private void SignalBy(IReadOnlyList<EffectRef>? onFail, float aimReach, string path, string id, string site) =>
        Signal(EffectActions.Tag(ActionSpec(onFail, aimReach, path, EffectActions.Kind.By)), Caster, $"{site}By{id}");

    private void SignalBy(EffectBlock e, string path, int id, string site) => SignalBy(e.OnFail, e.AimReach, path, $"{id}", site);

    /// <summary>No aim: the server runs onFail on <paramref name="on"/> and posts EffectFailedEvent.</summary>
    internal void NoAim(IReadOnlyList<EffectRef>? onFail, float aimReach, int on, string id, string path)
    {
        SignalBy(onFail, aimReach, path, id, "noAim");
        Signal(EffectActions.Tag(ActionSpec(onFail, aimReach, path, EffectActions.Kind.Fail)), on, $"noAim{id}");
    }

    /// <summary>ECALL kiln.AimPoint(entity, range, out transform, out position).</summary>
    internal static void AimCall(ProgramBuilder b, int entity, int range, int transform, int? position, string site) =>
        b.CallNative("kiln.AimPoint", AimPointNative, site, [entity, range, transform, position]);

    private void Teleport(EffectBlock e, TeleportBlock tp, int? target, int place, int id, string path)
    {
        if (target is not { } who)
            throw new BlockError(_ctx.Block, $"{path}.teleport", "a teleport moves a target: this place has none; say On = EffectOn.Caster, or use it on a target");
        if (tp.To == TeleportTo.Aim)
        {
            if (!(e.AimReach > 0 && e.AimReach <= Players.MaxAimRange))
                throw new BlockError(_ctx.Block, $"{path}.aimRange", $"{e.AimReach} must be more than 0 and at most {Players.MaxAimRange}");
            // the caster's aim, in the program (kiln.AimPoint): no aim on the ground, no move
            _ctx.WantAim(e.AimReach);
            var aimed = _b.V($"teleportAim{id}", ImpactType.Transform);
            var none = _b.NewLabel();
            var done = _b.NewLabel();
            AimCall(_b, Caster, _b.VFloat($"teleportRange{id}", e.AimReach), aimed, null, $"teleportAim{id}");
            _b.IfFalse(none);
            TeleportSignals(e, tp, aimed, who, id, path);
            _b.Goto(done);
            _b.Mark(none);
            NoAim(e.OnFail, e.AimReach, who, $"{id}", path);
            _b.Mark(done);
            return;
        }
        if (tp.To == TeleportTo.Respawn)
        {
            SignalBy(e, path, id, "teleport");
            Signal(EffectActions.Tag(ActionSpec(e, path, EffectActions.Kind.TeleportRespawn, tp)), who, $"teleportHome{id}");
            return;
        }
        if (tp.To == TeleportTo.Point)
        {
            // a fixed point: the spec carries it, the program says only who moves (and who cast, for onFail)
            CheckTeleport(tp, path);
            SignalBy(e, path, id, "teleport");
            Signal(EffectActions.Tag(ActionSpec(e, path, EffectActions.Kind.TeleportPoint, tp)), who, $"teleportPoint{id}");
            return;
        }
        TeleportSignals(e, tp, place, who, id, path);
    }

    private void CheckTeleport(TeleportBlock tp, string path)
    {
        if (tp.Sight is { } sight && !Enum.IsDefined(sight)) throw new BlockError(_ctx.Block, $"{path}.teleport.sight", $"{(int)sight} is no sight: voxels, doors or off");
        if (!Enum.IsDefined(tp.FindGround)) throw new BlockError(_ctx.Block, $"{path}.teleport.findGround", $"{(int)tp.FindGround} is no ground search: below, game or off");
        if (!(tp.MaxGroundOffset >= 0 && tp.MaxGroundOffset <= Blink.MaxGroundOffsetLimit))
            throw new BlockError(_ctx.Block, $"{path}.teleport.maxGroundOffset", $"{tp.MaxGroundOffset} must be 0 to {Blink.MaxGroundOffsetLimit} metres");
    }

    private void TeleportSignals(EffectBlock e, TeleportBlock tp, int place, int who, int id, string path)
    {
        CheckTeleport(tp, path);
        SignalBy(e, path, id, "teleport");
        Signal(EffectActions.Tag(ActionSpec(e, path, EffectActions.Kind.TeleportPlace, tp)), place, $"teleportTo{id}");
        Signal(EffectActions.Tag(ActionSpec(e, path, EffectActions.Kind.TeleportWho, tp)), who, $"teleportWho{id}");
    }

    private void Give(GiveBlock g, int? target, int id, string path)
    {
        if (target is not { } who)
            throw new BlockError(_ctx.Block, $"{path}.gives", "gives needs someone to give to: this place has none; say On = EffectOn.Caster, or use it on a target");
        if (string.IsNullOrWhiteSpace(g.Item)) throw new BlockError(_ctx.Block, $"{path}.gives.item", "gives needs an item: an item block's name or a game item's");
        if (g.Count is < 1 or > 65535) throw new BlockError(_ctx.Block, $"{path}.gives.count", $"{g.Count} must be 1 to 65535");
        // an item block of a mod by its game name; anything else is the game's item, looked up when it is given
        var item = _ctx.Find(g.Item, $"{path}.gives.item") is { } handle ? handle.GameName : g.Item;
        Signal(EffectActions.Tag(new EffectActions.Spec(_ctx.Mod.Id, EffectActions.Kind.Give, 0, null, null, item, g.Count)), who, $"gives{id}");
    }

    private void Dig(EffectBlock e, DigBlock d, int place, int id, string path)
    {
        if (!(d.Radius >= 0.25f && d.Radius <= 8f)) throw new BlockError(_ctx.Block, $"{path}.dig.radius", $"{d.Radius} must be 0.25 to 8 metres");
        if (!Enum.IsDefined(d.Strength)) throw new BlockError(_ctx.Block, $"{path}.dig.strength", $"{(int)d.Strength} is not a strength");
        if (d.Sight is { } sight && !Enum.IsDefined(sight)) throw new BlockError(_ctx.Block, $"{path}.dig.sight", $"{(int)sight} is no sight: voxels, doors or off");
        if (!(d.Depth >= 0 && d.Depth <= 32)) throw new BlockError(_ctx.Block, $"{path}.dig.depth", $"{d.Depth} must be 0 to 32 metres");
        if (d.Natural && d.Radius > DigBlock.MaxNaturalRadius)
            throw new BlockError(_ctx.Block, $"{path}.dig.radius", $"{d.Radius} m: natural reads every cell's origin, so its radius is at most {DigBlock.MaxNaturalRadius} m");
        SignalBy(e, path, id, "dig");
        Signal(EffectActions.Tag(ActionSpec(e, path, EffectActions.Kind.Dig, dig: d)), place, $"dig{id}");
    }

    private void Leech(LeechBlock l, int id, string path)
    {
        if (_hitHealth is not { } health)
            throw new BlockError(_ctx.Block, $"{path}.leech", "leech gives back a share of the hit that triggered the effect: use it in a weapon's, armour's, " +
                "perk's or talent's onHit or onKill (kiln lint KL341); for a spell's own hits, give the caster a perk with the leech (a perk's leech runs on " +
                "every hit of a spell's delivery since 0.2.0-dev.32.37), or use the C# recipe " +
                "(EntityDamagedEvent, Abilities.CauseOf, Combat.Heal: docs/kiln/modding/blocks.md, \"Leech from code\")");
        if (l.Health == 0 && l.Mana == 0 && l.Stamina == 0) throw new BlockError(_ctx.Block, $"{path}.leech", "every share is 0: it gives nothing back");
        foreach (var (name, attr, share) in new[] { ("Health", Health, l.Health), ("Mana", Mana, l.Mana), ("Stamina", Stamina, l.Stamina) })
        {
            if (share == 0) continue;
            if (!float.IsFinite(share) || share < 0) throw new BlockError(_ctx.Block, $"{path}.leech.{name.ToLowerInvariant()}", $"{share} must be a share of 0 or more");
            // as Perk_Leech_OnDamage_Dealt_Percentage_*: ChangeAttribute(attr, sub, healthChange x share); a damaging hit's healthChange is below 0
            var amount = _b.V($"leech{name}{id}", ImpactType.Float);
            _b.Call("mul", null, amount, _b.VByte("opMul", ImpactType.MathOp, OpMul), health, _b.VFloat($"leechShare{name}{id}", share));
            _b.Pop();
            _b.Call("changeAttributeValue", null, _b.VGuid($"attr{name}", ImpactType.Attribute, attr), _b.VByte("opSub", ImpactType.MathOp, OpSub),
                _b.V($"leechScratch{name}{id}", ImpactType.Float), Caster, null, amount);
            _b.Pop();
        }
    }
}
