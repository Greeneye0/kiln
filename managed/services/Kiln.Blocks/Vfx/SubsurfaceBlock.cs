// SPDX-License-Identifier: MIT
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Kiln;

/// <summary>Light that spreads inside a model's surface. The defaults are for skin. The two optional PNGs share one texture.</summary>
[JsonConverter(typeof(SubsurfaceConverter))]
public sealed record SubsurfaceBlock
{
    /// <summary>How far red, green and blue travel as fractions of <see cref="Radius"/>. Straight <c>#rrggbb</c>, no gamma conversion. Default <c>#ff6e40</c>.</summary>
    public string? Color { get; init; }
    /// <summary>Distance in millimetres, 0.5 to 64. Default 6. Zero turns the effect off.</summary>
    public double? Radius { get; init; }
    /// <summary>How much of the light spreads, 0 to 1. Default 1. Zero turns the effect off.</summary>
    public double? Strength { get; init; }
    /// <summary>PNG in your mod, red channel. White is thick and black lets light through. Without it <see cref="MaterialBlock.Translucent"/> sets the thinness of the whole surface, normally zero.</summary>
    public string? Thickness { get; init; }
    /// <summary>PNG in your mod, red channel. White gives the full effect, black keeps the game's light. Only full white lets light through. Default white everywhere.</summary>
    public string? Mask { get; init; }

    internal bool? Plain { get; init; }

    /// <summary>True uses the default skin settings. False keeps the game's light.</summary>
    public static implicit operator SubsurfaceBlock(bool on) => new() { Plain = on };
}

internal sealed class SubsurfaceConverter : JsonConverter<SubsurfaceBlock>
{
    public override SubsurfaceBlock Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o)
    {
        if (r.TokenType is JsonTokenType.True or JsonTokenType.False) return r.GetBoolean();
        if (r.TokenType != JsonTokenType.StartObject) throw new JsonException("subsurface takes true, false or an object");
        using var doc = JsonDocument.ParseValue(ref r);
        var s = new SubsurfaceBlock();
        foreach (var p in doc.RootElement.EnumerateObject())
        {
            string Text() => p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString()! : throw new JsonException($"subsurface.{p.Name} takes a string");
            double Number() => p.Value.ValueKind == JsonValueKind.Number ? p.Value.GetDouble() : throw new JsonException($"subsurface.{p.Name} takes a number");
            s = p.Name switch
            {
                "color" => s with { Color = Text() },
                "radius" => s with { Radius = Number() },
                "strength" => s with { Strength = Number() },
                "thickness" => s with { Thickness = Text() },
                "mask" => s with { Mask = Text() },
                "comment" => s,
                _ => throw new JsonException($"'{p.Name}' is not a field of subsurface. There are color, radius, strength, thickness and mask."),
            };
        }
        return s;
    }

    public override void Write(Utf8JsonWriter w, SubsurfaceBlock v, JsonSerializerOptions o)
    {
        if (v.Plain is { } on && v is { Color: null, Radius: null, Strength: null, Thickness: null, Mask: null })
        {
            w.WriteBooleanValue(on);
            return;
        }
        w.WriteStartObject();
        if (v.Color != null) w.WriteString("color", v.Color);
        if (v.Radius is { } radius) w.WriteNumber("radius", radius);
        if (v.Strength is { } strength) w.WriteNumber("strength", strength);
        if (v.Thickness != null) w.WriteString("thickness", v.Thickness);
        if (v.Mask != null) w.WriteString("mask", v.Mask);
        w.WriteEndObject();
    }
}
