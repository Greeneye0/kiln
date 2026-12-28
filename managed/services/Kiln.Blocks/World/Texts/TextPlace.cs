// SPDX-License-Identifier: MIT
// Where players' text stands on a placed thing (PropBlock.Texts, since 1.0): the block's side. The server's side is
// PlacedTexts (PlacedTextRules), the drawing is Kiln.Ui's SurfaceTexts. docs/kiln/modding/placed-texts.md.
using System.Numerics;

namespace Kiln;

/// <summary>Who may write on a <see cref="TextPlace"/> through the text window, unless the mod's own code decides
/// (<see cref="TextWriteOptions.MayWrite"/>). Since 1.0.</summary>
public enum TextWriters
{
    /// <summary>Whoever may build where it stands (<c>Bases.MayBuild</c>). The default.</summary>
    Builders = 0,
    /// <summary>Every player.</summary>
    Everyone = 1,
}

/// <summary>
/// A rectangle on a placed thing's model where text stands flat, as if painted on it: a sign's board, a shelf's label. The text
/// is each placed thing's own (<see cref="PlacedTexts"/>), saved with the world and drawn by every Kiln client near it.
/// <code>
/// Blocks.Define("hanging-sign", new PropBlock
/// {
///     Name = "Hanging Sign", Visual = new VisualBlock { Model = "models/hanging-sign.glb" },
///     Texts = [new TextPlace { At = new(0, 1.6f, 0.04f), Width = 0.9f, Height = 0.4f, Lines = 2 }],
///     OnInteract = new InteractBlock { Prompt = "Write", Write = "text" },
/// });
/// </code>
/// Since 1.0.
/// </summary>
public sealed record TextPlace
{
    /// <summary>Its name in this block, for a thing with more than one: small letters, digits, <c>-</c> and <c>_</c>, at most
    /// 32. The world's save keeps the text under it. Default <c>"text"</c>.</summary>
    public string Name { get; init; } = PlacedTexts.DefaultPlace;
    /// <summary>The rectangle's centre in metres from the model's origin, as the model is drawn: x right, y up, z to its front.
    /// Put it on the surface, or a few millimetres in front.</summary>
    public required Vector3 At { get; init; }
    /// <summary>Metres across, above 0.</summary>
    public required float Width { get; init; }
    /// <summary>Metres from top to bottom, above 0.</summary>
    public required float Height { get; init; }
    /// <summary>The direction the text faces, to its reader. Default: the model's front, (0, 0, 1). From behind it does not show.</summary>
    public Vector3 Facing { get; init; } = Vector3.UnitZ;
    /// <summary>Where the top of a letter points. Default (0, 1, 0); for a text that lies flat on a table (0, 0, -1).</summary>
    public Vector3 Up { get; init; } = Vector3.UnitY;
    /// <summary>The letters: <see cref="UiFont.Default"/> is the one the player's Kiln windows use, the others are the
    /// game's. A letter the font lacks comes from another one. Default <see cref="UiFont.Game"/>.</summary>
    public UiFont Font { get; init; } = UiFont.Game;
    /// <summary>The paint, <c>"#rrggbb"</c> or <c>"#rrggbbaa"</c>. Null: one that can be read on <see cref="SurfaceBrightness"/>, a dark
    /// brown (<c>#2a1a10</c>) or on a dark surface, below 0.35, a light cream (<c>#e8dcc0</c>). <see cref="Paint"/> says which.</summary>
    public string? Color { get; init; }
    /// <summary>The paint its letters have when the text names none: <see cref="Color"/>, or the one Kiln chose.</summary>
    public string Paint => Color ?? (SurfaceBrightness < DarkSurface ? CreamPaint : BrownPaint);
    /// <summary>Players and mods can format the text with tags: <c>[b]</c>, <c>[i]</c> and <c>[color=#rrggbb]</c> around letters,
    /// <c>[left]</c>, <c>[center]</c> or <c>[right]</c> at the start of a line. The text window has buttons for them. False: tags are
    /// letters like any other, and the window has no such buttons. Default true.</summary>
    public bool Formatting { get; init; } = true;
    /// <summary>The largest letters, in metres (the font's size: a capital is about 0.7 of it). Null: as large as
    /// <see cref="Lines"/> lines fit in <see cref="Height"/>.</summary>
    public float? LetterSize { get; init; }
    /// <summary>The smallest letters, in metres. A long text shrinks to this before it is cut with "…". Default 0.02.</summary>
    public float SmallestLetters { get; init; } = 0.02f;
    /// <summary>How many lines there can be, wrapped ones included, 1 to 65,535. Default 3.</summary>
    public int Lines { get; init; } = 3;
    /// <summary>How many letters a text can have, 1 to 16,000; tags do not count. The server cuts what is longer. Default 80. Above 500 is not
    /// tried: Kiln says so in the log.</summary>
    public int MaxLetters { get; init; } = 80;
    /// <summary>A line too long for <see cref="Width"/> goes on in the next. False: each typed line stays one, and shrinks.</summary>
    public bool Wrap { get; init; } = true;
    /// <summary>Where the lines stand between left and right. Default <see cref="TextAlign.Center"/>.</summary>
    public TextAlign Align { get; init; } = TextAlign.Center;
    /// <summary>The text shines by itself, also at night. False (the default): it is as light or dark as what it stands on.</summary>
    public bool Glows { get; init; }
    /// <summary>How bright the letters stay when it is dark, 0 to 1, so that they can still be read from a few metres. They turn paler
    /// than their paint with a thin edge, and shine on nothing. By day nothing changes. 0: as dark as what they stand on. Default 0.35.
    /// Not used with <see cref="Glows"/>.</summary>
    public float NightBrightness { get; init; } = 0.35f;
    /// <summary>How bright its surface is in daylight, 0.0625 to 1: what Kiln divides by to tell the light from the wood's own
    /// colour. Default 0.45, brown wood; 0.8 for white plaster. Not used with <see cref="Glows"/>.</summary>
    public float SurfaceBrightness { get; init; } = 0.45f;
    /// <summary>Metres from which players see it, above 0. It fades over the last fifth. Default 24. Above 64 is not tried.</summary>
    public float SeenFrom { get; init; } = 24;
    /// <summary>Metres that rough wood may stick out in front of the rectangle and still not hide the text, 0 to 1000.
    /// Default 0.05.</summary>
    public float DepthBias { get; init; } = 0.05f;
    /// <summary>Who may write in the text window by default.</summary>
    public TextWriters Writers { get; init; } = TextWriters.Builders;

    internal const string BrownPaint = "#2a1a10", CreamPaint = "#e8dcc0";
    private const float DarkSurface = 0.35f;

    /// <summary>What is wrong with it (the field, and why), or null.</summary>
    internal (string Field, string Why)? Problem()
    {
        if (Name is not { Length: > 0 and <= 32 } || !Name.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '_'))
            return ("name", $"\"{Name}\": small letters, digits, - and _, at most 32");
        if (!Finite(At) || At.Length() > 1e9f) return ("at", "outside the scene surface coordinate range");
        if (!(Width is > 0 and <= 65536)) return ("width", $"{Width} is not above 0 and at most 65536 metres");
        if (!(Height is > 0 and <= 65536)) return ("height", $"{Height} is not above 0 and at most 65536 metres");
        if (!Finite(Facing) || !(Facing.Length() is > 0 and < float.PositiveInfinity)) return ("facing", "a direction must have a finite, nonzero length");
        if (!Finite(Up) || !(Up.Length() is > 0 and < float.PositiveInfinity) || Vector3.Cross(Vector3.Normalize(Facing), Vector3.Normalize(Up)).Length() < 1e-2f)
            return ("up", "the top of the letters cannot point where the text faces");
        if (!Enum.IsDefined(Font)) return ("font", $"{(int)Font} is no font");
        if (Color is not null && PlacedTextColor.Parse(Color) is null) return ("color", $"\"{Color}\" is not #rrggbb or #rrggbbaa");
        if (LetterSize is { } l && !(l is > 0 and <= 65536)) return ("letterSize", $"{l} is not above 0 and at most 65536 metres");
        if (!(SmallestLetters is > 0 and <= 65536)) return ("smallestLetters", $"{SmallestLetters} is not above 0 and at most 65536 metres");
        if (Lines is < 1 or > ushort.MaxValue) return ("lines", $"{Lines} is not 1 to 65535");
        if (MaxLetters is < 1 or > 16000) return ("maxLetters", $"{MaxLetters} is not 1 to 16000: a text goes to a player in one message");
        if (!Enum.IsDefined(Align)) return ("align", $"{(int)Align} is not left, center or right");
        if (!(SurfaceBrightness is >= 0.0625f and <= 1)) return ("surfaceBrightness", $"{SurfaceBrightness} is not 0.0625 to 1");
        if (!(NightBrightness is >= 0 and <= 1)) return ("nightBrightness", $"{NightBrightness} is not 0 to 1");
        if (!(SeenFrom > 0 && float.IsFinite(SeenFrom))) return ("seenFrom", $"{SeenFrom} is not a positive distance");
        if (!(DepthBias is >= 0 and <= 1000)) return ("depthBias", $"{DepthBias} is not 0 to 1000 metres");
        if (!Enum.IsDefined(Writers)) return ("writers", $"{(int)Writers} is not builders or everyone");
        return null;
    }

    private static bool Finite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
}

internal static class PlacedTextColor
{
    /// <summary>"#rrggbb" or "#rrggbbaa"; null: neither.</summary>
    internal static Color? Parse(string text)
    {
        if (text is not ['#', ..] || text.Length is not (7 or 9)) return null;
        if (!uint.TryParse(text.AsSpan(1), System.Globalization.NumberStyles.AllowHexSpecifier, System.Globalization.CultureInfo.InvariantCulture, out var v)) return null;
        if (text.Length == 7) v = v << 8 | 0xff;
        return new Color((byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v);
    }
}
