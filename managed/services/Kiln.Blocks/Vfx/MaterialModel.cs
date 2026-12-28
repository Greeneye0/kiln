// SPDX-License-Identifier: MIT
// MaterialBlock: a surface for models, written from nothing, in C# and (the same shape) in the "materials" section of blocks/*.json. kiln.vfx builds it into the game's
// RenderMaterialResource and its textures. Every field stays null until it is said, so that what reaches the builder is what was written and the defaults are the builder's alone.
// The shape: schema/kiln-vfx.schema.json, docs/kiln/modding/materials.md.
using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Kiln;

/// <summary>
/// A surface on the game's own shaders. Name it in a model step of <c>assets/cook.json</c>, or in <see cref="ParticleBlock.Material"/>:
/// <code>
/// Blocks.Define("frost_steel", new MaterialBlock
/// {
///     Kind = MaterialKind.Metal,
///     Albedo = "textures/steel.png",
///     Normal = "textures/steel_n.png",
///     Roughness = 0.3f,
///     Tint = "#bfe0ff",
///     Emissive = new EmissiveBlock { Map = "textures/runes.png", Color = "#7fd4ff", Strength = 8 },
/// });
/// </code>
/// Everything has a default: a material with no maps is a flat colour. A mod with a new material needs <c>clients: "mod"</c>: the textures have to be on every player's game.
/// The game lists every material's textures once at start, so one defined from code that it hasn't seen is there from the next start. One in a data file is there at once.
/// <para><see cref="MaterialKind.Transparent"/> is the exception to "the game's own shaders": a surface drawn by the mod's own <see cref="Shader"/> in the game's transparent pass
/// (docs/kiln/modding/materials.md).</para>
/// </summary>
[BlockClients(ClientsLevel.Mod)]
public sealed record MaterialBlock : IBlock
{
    /// <summary>What it is, and where every other field starts from. Default <see cref="MaterialKind.Opaque"/>.</summary>
    public MaterialKind? Kind { get; init; }
    /// <summary>Colour: a PNG in your mod's folder, sRGB, a power of two on both sides, 4 to 16384 (tested up to 4096; larger warns). Its alpha is what a cutout cuts by.</summary>
    public string? Albedo { get; init; }
    /// <summary><c>#rrggbb</c>, sRGB: multiplies the albedo. Without one it is the colour.</summary>
    public string? Tint { get; init; }
    /// <summary>Where the material takes the colours of who wears it: a PNG, linear, whose R, G and B are the masks of colours 0, 1 and 2.
    /// On a body those are the skin, eyebrow and eye colour (or a part's own <c>PartColors</c>), on armour the dye's or the item's three colours.
    /// A colour multiplies the albedo where its mask is white and leaves it where the mask is black. A PNG that is grey everywhere is one mask,
    /// for colour 0. A channel with nothing in it costs no texture. Any size a map may have, also smaller than the albedo. Not the same as
    /// <see cref="Tint"/>, one fixed colour built into the albedo. Since 0.2.0-dev.33.42.</summary>
    public string? TintMask { get; init; }
    /// <summary>The surface takes the hair or beard colour of who wears it: true on a mod's own hair or beard, and on a part in a place whose
    /// <see cref="BodyPartBlock.Gradient"/> says which of the two. The albedo's red, in linear light, is then the place on that colour's gradient
    /// (black its start, white its end), and its green and blue do nothing, so paint the strands grey. Anywhere else (a sword, armour, a prop)
    /// the albedo stays as it is painted. Null: false. Since 0.2.0-dev.33.42.</summary>
    public bool? Gradient { get; init; }
    /// <summary>The shine along the strands, as on the game's hair and fur: a strength from 0 to 1 (strands along the texture's V), a PNG,
    /// or an <see cref="AnisotropyBlock"/>. A surface that has it can't glow. Null: none. Since 0.2.0-dev.33.42.</summary>
    public AnisotropyBlock? Anisotropy { get; init; }
    /// <summary>Where rain collects: a PNG, linear, in R. Black gets wet first, white never. Null: no place more than another. Since 0.2.0-dev.33.42.</summary>
    public string? Height { get; init; }
    /// <summary>A tangent-space normal map, green up as in glTF and Blender.</summary>
    public NormalMap? Normal { get; init; }
    /// <summary>A PNG in the game's own layout, linear: R metallic, G roughness, B occlusion, and A reflectance if <see cref="Reflectance"/> says so.</summary>
    public string? Params { get; init; }
    /// <summary>A PNG in glTF's layout, linear: G roughness, B metallic.</summary>
    public string? MetallicRoughness { get; init; }
    /// <summary>A PNG, linear, in R.</summary>
    public string? Occlusion { get; init; }
    /// <summary>0 to 1: the value without a map, a factor with one. Default by kind.</summary>
    public float? Roughness { get; init; }
    /// <summary>0 to 1: the value without a map, a factor with one. Default by kind.</summary>
    public float? Metallic { get; init; }
    /// <summary>Non-metal specular, 0 to 1, or <see cref="MaterialReflectance.FromParams"/>. Default 0.503, what nearly all of the game's materials use.</summary>
    public MaterialReflectance? Reflectance { get; init; }
    /// <summary>What glows: a PNG, <c>#rrggbb</c>, or an <see cref="EmissiveBlock"/>.</summary>
    public EmissiveBlock? Emissive { get; init; }
    /// <summary>Cut where the albedo's alpha is under this: true is 0.5.</summary>
    public MaterialAlphaTest? AlphaTest { get; init; }
    /// <summary>Draw both faces, with the normal turned on the back.</summary>
    public bool? DoubleSided { get; init; }
    /// <summary>With <see cref="DoubleSided"/>: false leaves the normal on the back as it is, so that both faces are lit alike, as most of the
    /// game's hair does. Null: true. Since 0.2.0-dev.33.42.</summary>
    public bool? FlipBackNormals { get; init; }
    /// <summary>Casts a shadow. Default true.</summary>
    public bool? Shadows { get; init; }
    /// <summary>Default true.</summary>
    public bool? ContactShadows { get; init; }
    /// <summary>Takes frost in the cold. Default true.</summary>
    public bool? Frost { get; init; }
    /// <summary>Takes snow. Default true.</summary>
    public bool? Snow { get; init; }
    /// <summary>Darkens in the rain. Default true.</summary>
    public bool? Wetness { get; init; }
    /// <summary>Multiply the albedo by the model's vertex colour.</summary>
    public bool? VertexColor { get; init; }
    /// <summary>Multiply the albedo's alpha by the model's vertex alpha, so that strands thin out where the model says. For a material that cuts by
    /// alpha (<see cref="AlphaTest"/>, or the kinds cutout, foliage and dithered). Null: false. Since 0.2.0-dev.33.42.</summary>
    public bool? VertexAlpha { get; init; }
    /// <summary>0 to 1: how much light comes through from behind.</summary>
    public float? Translucent { get; init; }
    /// <summary>The game can fade it in and out with an edge glow, as it does to creatures and placed objects: true, or a <see cref="DissolveBlock"/>.</summary>
    public DissolveBlock? Dissolve { get; init; }
    /// <summary>Repeats of every map: a number, or <c>(u, v)</c>. Default 1.</summary>
    public MaterialUvScale? UvScale { get; init; }
    /// <summary>For <see cref="MaterialKind.Transparent"/>, and required there: its compiled surface hook, a <c>.spv</c> in your mod's folder by a relative path.
    /// Any other kind draws with the game's own shaders, so naming one there is an error: a material must not silently draw without the shader it asks for.</summary>
    public string? Shader { get; init; }
    /// <summary>For <see cref="MaterialKind.Transparent"/>: up to 16 finite numbers its <see cref="Shader"/> reads, in order. Null: none. Since 1.0.</summary>
    public IReadOnlyList<float>? ShaderConstants { get; init; }
    /// <summary>The name this block had before a rename. Ids come from the oldest name.</summary>
    public string? Was { get; init; }
    /// <summary>The GUID of one of the game's materials: this block draws in its place on every model that uses it, items, props and creatures alike.
    /// Keep the original's <see cref="Kind"/>: the models carry its cutout and double-sided flags, and a mismatch draws wrong (never fatally). The block's id is that GUID.
    /// The replacement belongs to this mod: unloading the mod takes it off (the game draws its own again from the next start), and if two mods replace the same
    /// material the first in the load order draws (docs/kiln/modding/materials.md).</summary>
    public string? Replaces { get; init; }
    /// <summary>Light under the skin on a model. Default off. True uses <see cref="SubsurfaceBlock"/>'s skin settings.</summary>
    public SubsurfaceBlock? Subsurface { get; init; }
    /// <summary>The GUID of a game material to keep, adding only <see cref="Subsurface"/>. Leave every other setting out.
    /// Like <see cref="Replaces"/>, it applies to every use of that material. The first mod in load order wins.</summary>
    public string? Edits { get; init; }

    /// <inheritdoc cref="VfxBlock.Comment"/>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public JsonElement Comment { init { } }
}

/// <summary>What a material is. Each maps to the game's own shader variants, by the flags it sets.</summary>
public enum MaterialKind
{
    /// <summary>Solid. Roughness 0.7, not metal.</summary>
    Opaque,
    /// <summary>Solid metal. Metallic 1, roughness 0.35.</summary>
    Metal,
    /// <summary>Holes where the albedo's alpha is under 0.5.</summary>
    Cutout,
    /// <summary>Leaves: a cutout, double sided, and light comes through.</summary>
    Foliage,
    /// <summary>Thin and rough: double sided.</summary>
    Cloth,
    /// <summary>Glows, strength 4: with its own <see cref="MaterialBlock.Emissive"/>, or else with its surface.</summary>
    Emissive,
    /// <summary>Soft edges from a dither pattern. The nearest thing to transparency on the game's shaders.</summary>
    Dithered,
    /// <summary>See-through, drawn by the mod's own <see cref="MaterialBlock.Shader"/> in the game's transparent pass: unlit, on rigid (unskinned) models only.
    /// It takes <see cref="MaterialBlock.Tint"/>, <see cref="MaterialBlock.Shader"/> and <see cref="MaterialBlock.ShaderConstants"/>; every other field is an error.
    /// Until the game's pass can run the shader (capability <c>vfx.surface_transparent</c>), it draws a faint grid in its tint instead (docs/kiln/modding/materials.md). Since 1.0.</summary>
    Transparent,
}

/// <summary>A normal map: a PNG (<c>"n.png"</c>), or with a <see cref="Strength"/>.</summary>
/// <param name="Map">The PNG, tangent space, in the mod's folder.</param>
/// <param name="Strength">How strongly the map bends the surface (glTF's normal <c>scale</c>). Null: the builder's default.</param>
/// <param name="YDown">True for a map whose green points down (a DirectX map). Null: green up, as in glTF and Blender.</param>
[JsonConverter(typeof(NormalMapConverter))]
public sealed record NormalMap(string Map, float? Strength = null, bool? YDown = null)
{
    /// <summary>A normal map from a PNG: the same as <c>new NormalMap(map)</c>.</summary>
    public static implicit operator NormalMap(string map) => new(map);
}

/// <summary>What glows. <c>"runes.png"</c> and <c>"#7fd4ff"</c> are the short forms.</summary>
[JsonConverter(typeof(EmissiveConverter))]
public sealed record EmissiveBlock
{
    /// <summary>A PNG, sRGB.</summary>
    public string? Map { get; init; }
    /// <summary><c>#rrggbb</c>, sRGB: multiplies the map. Without one it is the colour.</summary>
    public string? Color { get; init; }
    /// <summary>Default 1, 4 for <see cref="MaterialKind.Emissive"/>.</summary>
    public float? Strength { get; init; }
    /// <summary>0 to 1: how much it follows the camera's exposure correction. Default 0.75.</summary>
    public float? Exposure { get; init; }

    /// <summary>A map or a colour: a string that starts with <c>#</c> is the colour, any other is the map's path.</summary>
    public static implicit operator EmissiveBlock(string mapOrColour) => mapOrColour.StartsWith('#') ? new() { Color = mapOrColour } : new() { Map = mapOrColour };
}

/// <summary>The shine along the strands of hair, fur or brushed metal. A strength and a map's path are the short forms.</summary>
[JsonConverter(typeof(AnisotropyConverter))]
public sealed record AnisotropyBlock
{
    /// <summary>A PNG, linear, as glTF's KHR_materials_anisotropy has it: R and G are the direction in tangent space the shine stretches in,
    /// across the strands, and B is the strength. (255, 128, 255) is a strand along the texture's V. Null: that everywhere.</summary>
    public string? Map { get; init; }
    /// <summary>0 to 1; with a map, a factor on its B. The game's hair has 0.29 to 1. Null: 1.</summary>
    public float? Strength { get; init; }
    /// <summary>Degrees, counter-clockwise: turns the direction. 90 for a map that holds the direction along the strands. Null: 0.</summary>
    public float? Rotation { get; init; }

    /// <summary>A direction map from a PNG, at full strength.</summary>
    public static implicit operator AnisotropyBlock(string map) => new() { Map = map };
    /// <summary>This strength, with strands along the texture's V.</summary>
    public static implicit operator AnisotropyBlock(float strength) => new() { Strength = strength };
}

/// <summary>How a material dissolves. <c>true</c> is the short form.</summary>
[JsonConverter(typeof(DissolveConverter))]
public sealed record DissolveBlock
{
    /// <summary>The edge's glow, <c>#rrggbb</c>. Default white.</summary>
    public string? Color { get; init; }
    /// <summary>The edge's width. Default 0.05.</summary>
    public float? Width { get; init; }
    /// <summary>Default 0.5.</summary>
    public float? NoiseTiling { get; init; }
    /// <summary>0 to 1: noise against distance from the centre. Default 0.3.</summary>
    public float? NoiseBlend { get; init; }

    internal bool? Plain { get; init; }

    /// <summary>The short form: <c>true</c> is a dissolve with the default settings, <c>false</c> says there is none.</summary>
    public static implicit operator DissolveBlock(bool on) => new() { Plain = on };
}

/// <summary>A number, or <see cref="FromParams"/>.</summary>
[JsonConverter(typeof(ReflectanceConverter))]
public readonly record struct MaterialReflectance
{
    internal float? Value { get; private init; }

    /// <summary>Read it from the alpha of <see cref="MaterialBlock.Params"/>.</summary>
    public static readonly MaterialReflectance FromParams = default;
    /// <summary>A reflectance of this value, 0 to 1.</summary>
    public static implicit operator MaterialReflectance(float value) => new() { Value = value };
}

/// <summary><c>true</c>, <c>false</c>, or the alpha to cut at.</summary>
[JsonConverter(typeof(AlphaTestConverter))]
public readonly record struct MaterialAlphaTest
{
    internal float? Cutoff { get; private init; }
    internal bool On { get; private init; }

    /// <summary><c>true</c> cuts where the albedo's alpha is under 0.5, <c>false</c> does not cut.</summary>
    public static implicit operator MaterialAlphaTest(bool on) => new() { On = on };
    /// <summary>Cuts where the albedo's alpha is under this value.</summary>
    public static implicit operator MaterialAlphaTest(float cutoff) => new() { Cutoff = cutoff, On = true };
}

/// <summary>A number, or <c>(u, v)</c>.</summary>
/// <param name="U">Repeats of every map along u.</param>
/// <param name="V">Repeats of every map along v.</param>
[JsonConverter(typeof(UvScaleConverter))]
public readonly record struct MaterialUvScale(float U, float V)
{
    /// <summary>The same number of repeats along both axes.</summary>
    public static implicit operator MaterialUvScale(float value) => new(value, value);
    /// <summary>Repeats along u and v, as a tuple.</summary>
    public static implicit operator MaterialUvScale((float U, float V) scale) => new(scale.U, scale.V);
}

/// <summary>A material of this mod: its name, or the handle from <see cref="Blocks.Define(string, MaterialBlock)"/>.</summary>
/// <param name="Name">The material's block name in this mod.</param>
[JsonConverter(typeof(MaterialRefConverter))]
public readonly record struct MaterialRef(string Name)
{
    /// <summary>A material of this mod by its name.</summary>
    public static implicit operator MaterialRef(string name) => new(name);
    /// <summary>A material by the handle <see cref="Blocks.Define(string, MaterialBlock)"/> gave back.</summary>
    public static implicit operator MaterialRef(BlockHandle<MaterialBlock> handle) => new(handle.Name);
}

/// <summary>What <see cref="Blocks.Define(string, MaterialBlock)"/> gives back. Its <see cref="BlockHandle.Name"/> goes in a recipe's <c>material</c>; the GUID is what a model holds.</summary>
public sealed class MaterialBlockHandle : BlockHandle<MaterialBlock>
{
    internal MaterialBlockHandle(string mod, string name, Guid guid, MaterialBlock block, VfxBlockStatus status) : base(mod, name, guid, $"{mod}.{name}", block) => Status = status;

    /// <summary>Whether this game has it now. The game lists every material's textures once at start.</summary>
    public VfxBlockStatus Status { get; internal set; }
}

// ------------------------------------------------------------------------------------------------- the JSON shapes -----

internal sealed class NormalMapConverter : JsonConverter<NormalMap>
{
    public override NormalMap? Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o)
    {
        if (r.TokenType == JsonTokenType.String) return r.GetString()!;
        string? map = null;
        float? strength = null;
        bool? yDown = null;
        foreach (var p in JsonDocument.ParseValue(ref r).RootElement.EnumerateObject())
            switch (p.Name)
            {
                case "map": map = p.Value.GetString(); break;
                case "strength": strength = p.Value.GetSingle(); break;
                case "yDown": yDown = p.Value.GetBoolean(); break;
                case "comment": break;
                default: throw new JsonException($"\"{p.Name}\" is not a field of a normal map; there are map, strength, yDown");
            }
        return new NormalMap(map ?? throw new JsonException("a normal map needs \"map\""), strength, yDown);
    }

    public override void Write(Utf8JsonWriter w, NormalMap v, JsonSerializerOptions o)
    {
        if (v.Strength == null && v.YDown == null)
        {
            w.WriteStringValue(v.Map);
            return;
        }
        w.WriteStartObject();
        w.WriteString("map", v.Map);
        if (v.Strength is { } s) w.WriteNumber("strength", s);
        if (v.YDown is { } y) w.WriteBoolean("yDown", y);
        w.WriteEndObject();
    }
}

internal sealed class EmissiveConverter : JsonConverter<EmissiveBlock>
{
    public override EmissiveBlock? Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o)
    {
        if (r.TokenType == JsonTokenType.String) return r.GetString()!;
        var e = new EmissiveBlock();
        foreach (var p in JsonDocument.ParseValue(ref r).RootElement.EnumerateObject())
            e = p.Name switch
            {
                "map" => e with { Map = p.Value.GetString() },
                "color" => e with { Color = p.Value.GetString() },
                "strength" => e with { Strength = p.Value.GetSingle() },
                "exposure" => e with { Exposure = p.Value.GetSingle() },
                "comment" => e,
                _ => throw new JsonException($"\"{p.Name}\" is not a field of emissive; there are map, color, strength, exposure"),
            };
        return e;
    }

    public override void Write(Utf8JsonWriter w, EmissiveBlock v, JsonSerializerOptions o)
    {
        if (v is { Strength: null, Exposure: null } && (v.Map == null) != (v.Color == null))
        {
            w.WriteStringValue(v.Map ?? v.Color);
            return;
        }
        w.WriteStartObject();
        if (v.Map != null) w.WriteString("map", v.Map);
        if (v.Color != null) w.WriteString("color", v.Color);
        if (v.Strength is { } s) w.WriteNumber("strength", s);
        if (v.Exposure is { } x) w.WriteNumber("exposure", x);
        w.WriteEndObject();
    }
}

internal sealed class AnisotropyConverter : JsonConverter<AnisotropyBlock>
{
    public override AnisotropyBlock? Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o)
    {
        if (r.TokenType == JsonTokenType.String) return r.GetString()!;
        if (r.TokenType == JsonTokenType.Number) return r.GetSingle();
        if (r.TokenType != JsonTokenType.StartObject) throw new JsonException("takes a strength from 0 to 1, a PNG or an object with map, strength, rotation");
        var a = new AnisotropyBlock();
        foreach (var p in JsonDocument.ParseValue(ref r).RootElement.EnumerateObject())
            a = p.Name switch
            {
                "map" when p.Value.ValueKind == JsonValueKind.String => a with { Map = p.Value.GetString() },
                "map" => throw new JsonException("anisotropy.map takes a path to a PNG in your mod"),
                "strength" => a with { Strength = p.Value.GetSingle() },
                "rotation" => a with { Rotation = p.Value.GetSingle() },
                "comment" => a,
                _ => throw new JsonException($"\"{p.Name}\" is not a field of anisotropy; there are map, strength, rotation"),
            };
        return a;
    }

    public override void Write(Utf8JsonWriter w, AnisotropyBlock v, JsonSerializerOptions o)
    {
        if (v is { Map: { } map, Strength: null, Rotation: null })
        {
            w.WriteStringValue(map);
            return;
        }
        if (v is { Map: null, Strength: { } alone, Rotation: null })
        {
            w.WriteNumberValue(alone);
            return;
        }
        w.WriteStartObject();
        if (v.Map != null) w.WriteString("map", v.Map);
        if (v.Strength is { } s) w.WriteNumber("strength", s);
        if (v.Rotation is { } d) w.WriteNumber("rotation", d);
        w.WriteEndObject();
    }
}

internal sealed class DissolveConverter : JsonConverter<DissolveBlock>
{
    public override DissolveBlock? Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o)
    {
        if (r.TokenType is JsonTokenType.True or JsonTokenType.False) return r.GetBoolean();
        var d = new DissolveBlock();
        foreach (var p in JsonDocument.ParseValue(ref r).RootElement.EnumerateObject())
            d = p.Name switch
            {
                "color" => d with { Color = p.Value.GetString() },
                "width" => d with { Width = p.Value.GetSingle() },
                "noiseTiling" => d with { NoiseTiling = p.Value.GetSingle() },
                "noiseBlend" => d with { NoiseBlend = p.Value.GetSingle() },
                "comment" => d,
                _ => throw new JsonException($"\"{p.Name}\" is not a field of dissolve; there are color, width, noiseTiling, noiseBlend"),
            };
        return d;
    }

    public override void Write(Utf8JsonWriter w, DissolveBlock v, JsonSerializerOptions o)
    {
        if (v.Plain is { } on)
        {
            w.WriteBooleanValue(on);
            return;
        }
        w.WriteStartObject();
        if (v.Color != null) w.WriteString("color", v.Color);
        if (v.Width is { } x) w.WriteNumber("width", x);
        if (v.NoiseTiling is { } tiling) w.WriteNumber("noiseTiling", tiling);
        if (v.NoiseBlend is { } blend) w.WriteNumber("noiseBlend", blend);
        w.WriteEndObject();
    }
}

internal sealed class ReflectanceConverter : JsonConverter<MaterialReflectance>
{
    public override MaterialReflectance Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o)
    {
        if (r.TokenType == JsonTokenType.Number) return r.GetSingle();
        return r.TokenType == JsonTokenType.String && r.GetString() == "params" ? MaterialReflectance.FromParams : throw new JsonException("takes a number or \"params\"");
    }

    public override void Write(Utf8JsonWriter w, MaterialReflectance v, JsonSerializerOptions o)
    {
        if (v.Value is { } x) w.WriteNumberValue(x);
        else w.WriteStringValue("params");
    }
}

internal sealed class AlphaTestConverter : JsonConverter<MaterialAlphaTest>
{
    public override MaterialAlphaTest Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o)
    {
        if (r.TokenType is JsonTokenType.True or JsonTokenType.False) return r.GetBoolean();
        return r.TokenType == JsonTokenType.Number ? r.GetSingle() : throw new JsonException("takes true, false or a number");
    }

    public override void Write(Utf8JsonWriter w, MaterialAlphaTest v, JsonSerializerOptions o)
    {
        if (v.Cutoff is { } c) w.WriteNumberValue(c);
        else w.WriteBooleanValue(v.On);
    }
}

internal sealed class UvScaleConverter : JsonConverter<MaterialUvScale>
{
    public override MaterialUvScale Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o)
    {
        if (r.TokenType == JsonTokenType.Number) return r.GetSingle();
        var a = JsonSerializer.Deserialize<float[]>(ref r, o);
        return a is { Length: 2 } ? new MaterialUvScale(a[0], a[1]) : throw new JsonException("takes a number or [u, v]");
    }

    public override void Write(Utf8JsonWriter w, MaterialUvScale v, JsonSerializerOptions o)
    {
        if (v.U == v.V)
        {
            w.WriteNumberValue(v.U);
            return;
        }
        w.WriteStartArray();
        w.WriteNumberValue(v.U); w.WriteNumberValue(v.V);
        w.WriteEndArray();
    }
}

internal sealed class MaterialRefConverter : JsonConverter<MaterialRef>
{
    public override MaterialRef Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o) => new(r.GetString() ?? throw new JsonException("a material's name"));
    public override void Write(Utf8JsonWriter w, MaterialRef v, JsonSerializerOptions o) => w.WriteStringValue(v.Name);
}
