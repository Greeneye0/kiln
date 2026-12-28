// SPDX-License-Identifier: MIT
// How a text fits its rectangle, and its picture (since 1.0). Pure: letters come in as pictures (GlyphInk), the layout is in the
// letters' own pixels (EmPixels to the em), and what comes out is the letters in their paints.
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace Kiln;

/// <summary>One letter as the overlay's font draws it, at <see cref="TextLayout.EmPixels"/>.</summary>
/// <param name="Found">Some font has it; else a box stands for it.</param>
/// <param name="Advance">Pixels to the next letter.</param>
/// <param name="Left">From the pen to its picture.</param>
/// <param name="Top">From the line's top to its picture.</param>
/// <param name="Coverage">Its picture, rows top down; empty for a space.</param>
internal sealed record GlyphInk(bool Found, float Advance, float Left, float Top, int Width, int Height, byte[] Coverage);

/// <summary>A font's measures in pixels.</summary>
/// <param name="Ascent">From a line's top to the line the letters stand on.</param>
/// <param name="Line">The height of a line: the size the overlay draws this font at.</param>
internal readonly record struct TextFace(float Ascent, float Line);

/// <summary>The letters a text needs, in every cut it uses.</summary>
/// <param name="Glyphs">By font and code point.</param>
/// <param name="Faces">Each font's own measures.</param>
/// <param name="Line">The height of a line in the place's own font.</param>
/// <param name="Version">Another one: the same letters look different now.</param>
internal sealed record TextInk(IReadOnlyDictionary<(UiFont Font, int Rune), GlyphInk> Glyphs, IReadOnlyDictionary<UiFont, TextFace> Faces,
    float Line, int Version);

/// <summary>How a text looks and where it fits, in metres on its thing.</summary>
/// <param name="Marks">Tags in the text format it (<see cref="TextMarks"/>).</param>
/// <param name="Night">How bright the letters stay in the dark, 0..1; 0: as dark as their thing.</param>
internal sealed record SurfaceTextStyle(UiFont Font, Color Paint, float Width, float Height, float LetterSize, float Smallest, int Lines,
    bool Wrap, TextAlign Align, bool Glows, float SurfaceBrightness, float SeenFrom, float DepthBias, bool Marks = true, float Night = 0);

/// <summary>A letter's place in the picture: pixels at <see cref="TextLayout.EmPixels"/>, from the picture's corner.</summary>
/// <param name="Rune">The letter.</param>
/// <param name="Font">The cut it is drawn with.</param>
/// <param name="Paint">Its own paint; null: the place's.</param>
internal readonly record struct PlacedGlyph(GlyphInk Ink, float X, float Y, int Rune, UiFont Font, Color? Paint);

/// <summary>A text laid out: where its picture stands in the rectangle, and the letters in it.</summary>
/// <param name="Letters">The letters' size in metres (the em).</param>
/// <param name="X">The picture's left edge from the rectangle's, in metres.</param>
/// <param name="Y">Its top edge from the rectangle's top, in metres.</param>
/// <param name="Width">The picture's width in pixels at <see cref="TextLayout.EmPixels"/>.</param>
/// <param name="Height">Its height.</param>
/// <param name="Glyphs">The letters with ink.</param>
/// <param name="Cut">Not everything fitted: it ends with "…".</param>
internal sealed record TextFitted(float Letters, float X, float Y, int Width, int Height, IReadOnlyList<PlacedGlyph> Glyphs, bool Cut)
{
    internal float MetresPerPixel => Letters / TextLayout.EmPixels;
}

internal static class TextLayout
{
    /// <summary>Pixels to the em in which letters are read; a smaller picture is averaged down from it.</summary>
    internal const int EmPixels = 96;
    // kiln-game-value: not a game value: Unicode's "horizontal ellipsis"
    internal const int Ellipsis = 0x2026;
    private const float Shrink = 0.94f;

    /// <summary>The cuts a text is drawn with; the place's own font is always one.</summary>
    internal static UiFont[] Fonts(MarkedText text, UiFont font) => [.. text.Letters.Select(l => l.Font(font)).Prepend(font).Distinct()];

    /// <summary>The letters a text needs, with the one a cut text ends in.</summary>
    internal static IEnumerable<(UiFont Font, int Rune)> Needs(MarkedText text, UiFont font) =>
        text.Letters.Where(l => l.Rune != '\n').Select(l => (l.Font(font), l.Rune))
            .Concat(Fonts(text, font).SelectMany(f => new[] { (f, (int)' '), (f, Ellipsis) })).Distinct();

    /// <summary>A line as it stands.</summary>
    /// <param name="Typed">Which typed line it is of.</param>
    /// <param name="Indent">Pixels it starts further in: a list's line goes on under its text, not under the dot.</param>
    /// <param name="Listed">It is of a line with a dot: all its parts are placed together.</param>
    private readonly record struct Line(int From, int To, float Width, int Typed = 0, float Indent = 0, bool Listed = false);

    /// <summary>Lays <paramref name="text"/> out: as large as the place allows, smaller while it does not fit, cut at the smallest.
    /// Null: nothing to see (spaces only).</summary>
    /// <param name="text">The letters, lines split with a line break.</param>
    /// <param name="style">The rectangle and the letters.</param>
    /// <param name="ink">Every letter of <see cref="Needs"/>.</param>
    internal static TextFitted? Fit(MarkedText text, SurfaceTextStyle style, TextInk ink)
    {
        var runes = text.Letters.Select(l => l.Rune).ToArray();
        if (runes.Length == 0 || !(ink.Line > 0)) return null;
        var wide = new float[runes.Length];
        for (var i = 0; i < runes.Length; i++) wide[i] = runes[i] == '\n' ? 0 : ink.Glyphs[(text.Letters[i].Font(style.Font), runes[i])].Advance;
        var lineEm = ink.Line / EmPixels;
        // no size named: the lines it may have fill the height
        var largest = style.LetterSize > 0 ? style.LetterSize : style.Height / (style.Lines * lineEm);
        var smallest = Math.Min(style.Smallest, largest);
        if (!(smallest / EmPixels > 0)) return null;
        for (var size = largest; ; size = Math.Max(smallest, size * Shrink))
        {
            var room = style.Width / size * EmPixels;
            var last = size <= smallest;
            var most = Math.Min(style.Lines, Math.Max(1, (int)(style.Height / (size * lineEm) + 1e-3f)));
            var lines = Break(runes, wide, room, style.Wrap, letters: last, most + 1);
            if (!last && (lines.Count > most || lines.Any(l => l.Width > room - l.Indent + 0.01f))) continue;
            return Place(text, wide, lines, most, room, size, lineEm, style, ink);
        }
    }

    // Words move to the next line whole; one that is wider than a line is broken only at the smallest size (letters).
    private static List<Line> Break(int[] runes, float[] wide, float room, bool wrap, bool letters, int stop)
    {
        var lines = new List<Line>();
        var at = 0;
        for (var typed = 0; at <= runes.Length && lines.Count < stop; typed++)
        {
            var end = Array.IndexOf(runes, '\n', at);
            if (end < 0) end = runes.Length;
            var listed = at + 1 < end && runes[at] == TextMarks.Bullet && runes[at + 1] == ' ';
            var hang = listed ? wide[at] + wide[at + 1] : 0;
            if (hang > room / 2) hang = 0;
            if (!wrap) lines.Add(Trimmed(runes, wide, at, end) with { Typed = typed, Listed = listed });
            else
            {
                var from = at;
                while (lines.Count < stop)
                {
                    var indent = from > at ? hang : 0;
                    float x = 0;
                    int i = from, good = -1;
                    for (; i < end; i++)
                    {
                        // the dot of a list stays with its first word
                        if (i > from && MayBreak(runes, i) && !(listed && i == at + 2)) good = i;
                        if (x + wide[i] > room - indent + 0.01f && runes[i] != ' ' && i > from)
                        {
                            if (good > from) break;
                            if (letters && !Mark(runes[i])) { good = i; break; }
                        }
                        x += wide[i];
                    }
                    if (i >= end)
                    {
                        lines.Add(Trimmed(runes, wide, from, end) with { Typed = typed, Indent = indent, Listed = listed });
                        break;
                    }
                    lines.Add(Trimmed(runes, wide, from, good) with { Typed = typed, Indent = indent, Listed = listed });
                    from = good;
                    while (from < end && runes[from] == ' ') from++;
                }
            }
            at = end + 1;
        }
        return lines;
    }

    private static Line Trimmed(int[] runes, float[] wide, int from, int to)
    {
        while (from < to && runes[from] == ' ') from++;
        while (to > from && runes[to - 1] == ' ') to--;
        float w = 0;
        for (var i = from; i < to; i++) w += wide[i];
        return new(from, to, w);
    }

    /// <summary>A line may end before letter <paramref name="i"/>: after a space or a hyphen, and between the letters of scripts that
    /// write without spaces, but never before closing punctuation or a mark that sits on the letter before.</summary>
    private static bool MayBreak(int[] runes, int i)
    {
        int before = runes[i - 1], now = runes[i];
        if (before == ' ') return now != ' ';
        if (Mark(now)) return false;
        if (before == '-' && now != '-' && i > 1 && runes[i - 2] != ' ') return true;
        if (!Dense(before) && !Dense(now)) return false;
        return !Closing(now) && !Opening(before);
    }

    private static bool Dense(int c) => c is >= 0x2e80 and <= 0x9fff or >= 0xac00 and <= 0xd7a3 or >= 0xf900 and <= 0xfaff or >= 0xff00 and <= 0xff60 or >= 0x20000 and <= 0x3ffff;
    private static bool Closing(int c) => c is 0x3001 or 0x3002 or 0x3009 or 0x300b or 0x300d or 0x300f or 0x3011 or 0xff01 or 0xff09 or 0xff0c or 0xff0e or 0xff1a or 0xff1b or 0xff1f
        or 0x30fc or '.' or ',' or '!' or '?' or ':' or ';' or ')' or ']' or '"' or '\'';
    private static bool Opening(int c) => c is 0x3008 or 0x300a or 0x300c or 0x300e or 0x3010 or 0xff08 or '(' or '[';
    private static bool Mark(int c) => Rune.GetUnicodeCategory(new Rune(c)) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark;

    private static TextFitted? Place(MarkedText text, float[] wide, List<Line> lines, int most, float room, float size, float lineEm,
        SurfaceTextStyle style, TextInk ink)
    {
        var letters = text.Letters;
        var cut = lines.Count > most;
        if (cut) lines.RemoveRange(most, lines.Count - most);
        var line = lineEm * EmPixels;
        var ground = ink.Faces[style.Font].Ascent;
        var pixels = size / EmPixels;
        // the lines stand in the middle of the height
        var y0 = (style.Height / pixels - lines.Count * line) / 2;
        var glyphs = new List<PlacedGlyph>(letters.Length);
        var shortened = cut;
        for (var n = 0; n < lines.Count; n++)
        {
            var (from, to, width, typed, indent, listed) = lines[n];
            var align = text.Aligns[typed] ?? style.Align;
            var free = room - indent;
            var ends = cut && n == lines.Count - 1 || width > free + 0.01f;
            var last = to > from ? letters[to - 1] : default;
            if (ends)
            {
                shortened = true;
                var dots = ink.Glyphs[(last.Font(style.Font), Ellipsis)].Advance;
                while (to > from && (width + dots > free || Mark(letters[to - 1].Rune) || letters[to - 1].Rune == ' ')) width -= wide[--to];
                width += dots;
            }
            // the lines of one point of a list stand together, wherever the point stands
            var block = width + indent;
            if (listed)
                foreach (var l in lines)
                    if (l.Typed == typed) block = MathF.Max(block, MathF.Min(l.Width + l.Indent, room));
            var x = indent + align switch { TextAlign.Left => 0, TextAlign.Right => room - block, _ => (room - block) / 2 };
            var y = y0 + n * line;
            for (var i = from; i < to; i++)
            {
                Add(letters[i], x, y);
                x += wide[i];
            }
            if (ends) Add(last with { Rune = Ellipsis }, x, y);
        }
        if (glyphs.Count == 0) return null;
        // the picture is only as large as its ink
        float left = float.MaxValue, top = float.MaxValue, right = float.MinValue, bottom = float.MinValue;
        foreach (var g in glyphs)
        {
            left = Math.Min(left, g.X);
            top = Math.Min(top, g.Y);
            right = Math.Max(right, g.X + g.Ink.Width);
            bottom = Math.Max(bottom, g.Y + g.Ink.Height);
        }
        left = MathF.Floor(left);
        top = MathF.Floor(top);
        for (var i = 0; i < glyphs.Count; i++) glyphs[i] = glyphs[i] with { X = glyphs[i].X - left, Y = glyphs[i].Y - top };
        var w = MathF.Ceiling(right - left);
        var h = MathF.Ceiling(bottom - top);
        if (!(w is > 0 and < int.MaxValue && h is > 0 and < int.MaxValue)) return null;
        return new(size, left * pixels, top * pixels, (int)w, (int)h, glyphs, shortened);

        void Add(TextLetter l, float x, float y)
        {
            var font = l.Font(style.Font);
            var g = ink.Glyphs[(font, l.Rune)];
            // all cuts stand on the same line
            if (g.Width > 0 && g.Height > 0) glyphs.Add(new(g, x + g.Left, y + g.Top + ground - ink.Faces[font].Ascent, l.Rune, font, l.Paint));
        }
    }

    /// <summary>The size of the picture averaged down by <paramref name="factor"/> each way.</summary>
    internal static (int Width, int Height) SizeAt(TextFitted text, int factor) => ((text.Width + factor - 1) / factor, (text.Height + factor - 1) / factor);

    /// <summary>The picture: RGBA, rows top down, averaged down by <paramref name="factor"/>. The clear part has the paint of the letters
    /// beside it, so that no edge takes in another colour. Any thread.</summary>
    /// <param name="paint">For the letters without a paint of their own; its alpha is for all.</param>
    internal static byte[] Picture(TextFitted text, int factor, Color paint)
    {
        var (w, h) = SizeAt(text, factor);
        var sum = new int[w * h];
        var paints = new List<Color> { paint };
        var known = new Dictionary<Color, ushort> { [paint] = 0 };
        var who = new ushort[text.Glyphs.Any(g => g.Paint is not null) ? sum.Length : 0];
        foreach (var g in text.Glyphs)
        {
            ushort own = 0;
            if (g.Paint is { } c0 && !known.TryGetValue(c0 with { A = paint.A }, out own))
            {
                own = known[c0 with { A = paint.A }] = (ushort)paints.Count;
                paints.Add(c0 with { A = paint.A });
            }
            int gx = (int)MathF.Round(g.X), gy = (int)MathF.Round(g.Y);
            for (var y = 0; y < g.Ink.Height; y++)
            {
                var row = gy + y;
                if (row < 0 || row >= text.Height) continue;
                var line = row / factor * w;
                var ink = g.Ink.Coverage.AsSpan(y * g.Ink.Width, g.Ink.Width);
                for (var x = 0; x < ink.Length; x++)
                {
                    var c = ink[x];
                    var column = gx + x;
                    if (c == 0 || column < 0 || column >= text.Width) continue;
                    var at = line + column / factor;
                    if (who.Length > 0 && (sum[at] == 0 || c > 127)) who[at] = own;
                    sum[at] += c;
                }
            }
        }
        if (who.Length > 0) Spread(sum, who, w, h);
        var picture = new byte[sum.Length * 4];
        var pixels = MemoryMarshal.Cast<byte, uint>(picture.AsSpan());
        var clear = paints.ConvertAll(p => MemoryMarshal.Read<uint>([p.R, p.G, p.B, 0])).ToArray();
        int area = factor * factor, half = area / 2;
        for (var i = 0; i < pixels.Length; i++)
        {
            var c = clear[who.Length > 0 ? who[i] : 0];
            if (sum[i] == 0) pixels[i] = c;
            else
            {
                var covered = Math.Min(255, (sum[i] + half) / area);  // two letters that touch add up
                pixels[i] = c | MemoryMarshal.Read<uint>([0, 0, 0, (byte)(covered * paint.A / 255)]);
            }
        }
        return picture;
    }

    // Gives each clear pixel the paint of the nearest ink in its row, and a row without ink that of the nearest one with some.
    private static void Spread(int[] sum, ushort[] who, int w, int h)
    {
        var inked = new bool[h];
        for (var y = 0; y < h; y++)
        {
            var before = -1;
            for (var x = 0; x <= w; x++)
            {
                if (x < w && sum[y * w + x] == 0) continue;
                for (var i = before + 1; i < x; i++)
                    if (before >= 0 || x < w) who[y * w + i] = who[y * w + (before < 0 || x < w && x - i < i - before ? x : before)];
                if (x < w) (before, inked[y]) = (x, true);
            }
        }
        var last = -1;
        for (var y = 0; y <= h; y++)
        {
            if (y < h && !inked[y]) continue;
            for (var i = last + 1; i < y; i++)
                if (last >= 0 || y < h) Array.Copy(who, (last < 0 || y < h && y - i < i - last ? y : last) * w, who, i * w, w);
            last = y;
        }
    }

    /// <summary>What stands for a letter no font has: an open box.</summary>
    internal static GlyphInk Missing(float line)
    {
        const int w = EmPixels / 2, stroke = EmPixels / 16;
        var h = (int)(EmPixels * 0.66f);
        var c = new byte[w * h];
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
                if (x < stroke || y < stroke || x >= w - stroke || y >= h - stroke) c[y * w + x] = 255;
        return new(false, w + 2 * stroke, stroke, MathF.Max(0, line * 0.78f - h), w, h, c);
    }
}
