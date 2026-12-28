// SPDX-License-Identifier: MIT
// How a text fits its rectangle, and its picture (since 1.0). Pure: letters come in as pictures (GlyphInk), the layout is in the
// letters' own pixels (EmPixels to the em), and what comes out is coverage, 0..255 a pixel.
using System.Globalization;
using System.Text;

namespace Kiln;

/// <summary>One letter as the overlay's font draws it, at <see cref="TextLayout.EmPixels"/>.</summary>
/// <param name="Found">Some font has it; else a box stands for it.</param>
/// <param name="Advance">Pixels to the next letter.</param>
/// <param name="Left">From the pen to its picture.</param>
/// <param name="Top">From the line's top to its picture.</param>
/// <param name="Coverage">Its picture, rows top down; empty for a space.</param>
internal sealed record GlyphInk(bool Found, float Advance, float Left, float Top, int Width, int Height, byte[] Coverage);

/// <summary>How a text looks and where it fits, in metres on its thing.</summary>
internal sealed record SurfaceTextStyle(UiFont Font, Color Paint, float Width, float Height, float LetterSize, float Smallest, int Lines,
    bool Wrap, TextAlign Align, bool Glows, float SurfaceBrightness, float SeenFrom, float DepthBias);

/// <summary>A letter's place in the picture: pixels at <see cref="TextLayout.EmPixels"/>, from the picture's corner.</summary>
internal readonly record struct PlacedGlyph(GlyphInk Ink, float X, float Y);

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

    /// <summary>The letters a text needs, with the one a cut text ends in.</summary>
    internal static IEnumerable<int> Needs(string text) =>
        text.EnumerateRunes().Select(r => r.Value).Where(r => r != '\n').Append(' ').Append(Ellipsis).Distinct();

    private readonly record struct Line(int From, int To, float Width);

    /// <summary>Lays <paramref name="text"/> out: as large as the place allows, smaller while it does not fit, cut at the smallest.
    /// Null: nothing to see (spaces only).</summary>
    /// <param name="text">Plain text, lines split with a line break.</param>
    /// <param name="style">The rectangle and the letters.</param>
    /// <param name="ink">Every letter of <see cref="Needs"/>.</param>
    /// <param name="line">The font's height of a line, in pixels.</param>
    internal static TextFitted? Fit(string text, SurfaceTextStyle style, IReadOnlyDictionary<int, GlyphInk> ink, float line)
    {
        var runes = text.EnumerateRunes().Select(r => r.Value).ToArray();
        if (runes.Length == 0 || !(line > 0)) return null;
        var wide = new float[runes.Length];
        for (var i = 0; i < runes.Length; i++) wide[i] = runes[i] == '\n' ? 0 : ink[runes[i]].Advance;
        var lineEm = line / EmPixels;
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
            if (!last && (lines.Count > most || lines.Any(l => l.Width > room + 0.01f))) continue;
            return Place(runes, wide, lines, most, room, size, lineEm, style, ink);
        }
    }

    // Words move to the next line whole; one that is wider than a line is broken only at the smallest size (letters).
    private static List<Line> Break(int[] runes, float[] wide, float room, bool wrap, bool letters, int stop)
    {
        var lines = new List<Line>();
        var at = 0;
        while (at <= runes.Length && lines.Count < stop)
        {
            var end = Array.IndexOf(runes, '\n', at);
            if (end < 0) end = runes.Length;
            if (!wrap) lines.Add(Trimmed(runes, wide, at, end));
            else
            {
                var from = at;
                while (lines.Count < stop)
                {
                    float x = 0;
                    int i = from, good = -1;
                    for (; i < end; i++)
                    {
                        if (i > from && MayBreak(runes, i)) good = i;
                        if (x + wide[i] > room + 0.01f && runes[i] != ' ' && i > from)
                        {
                            if (good > from) break;
                            if (letters && !Mark(runes[i])) { good = i; break; }
                        }
                        x += wide[i];
                    }
                    if (i >= end)
                    {
                        lines.Add(Trimmed(runes, wide, from, end));
                        break;
                    }
                    lines.Add(Trimmed(runes, wide, from, good));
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

    private static TextFitted? Place(int[] runes, float[] wide, List<Line> lines, int most, float room, float size, float lineEm,
        SurfaceTextStyle style, IReadOnlyDictionary<int, GlyphInk> ink)
    {
        var cut = lines.Count > most;
        if (cut) lines.RemoveRange(most, lines.Count - most);
        var line = lineEm * EmPixels;
        var dots = ink[Ellipsis];
        var pixels = size / EmPixels;
        // the lines stand in the middle of the height
        var y0 = (style.Height / pixels - lines.Count * line) / 2;
        var glyphs = new List<PlacedGlyph>(runes.Length);
        var shortened = cut;
        for (var n = 0; n < lines.Count; n++)
        {
            var (from, to, width) = lines[n];
            var ends = cut && n == lines.Count - 1 || width > room + 0.01f;
            if (ends)
            {
                shortened = true;
                while (to > from && (width + dots.Advance > room || Mark(runes[to - 1]) || runes[to - 1] == ' ')) width -= wide[--to];
                width += dots.Advance;
            }
            var x = style.Align switch { TextAlign.Left => 0, TextAlign.Right => room - width, _ => (room - width) / 2 };
            var y = y0 + n * line;
            for (var i = from; i < to; i++)
            {
                Add(ink[runes[i]], x, y);
                x += wide[i];
            }
            if (ends) Add(dots, x, y);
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

        void Add(GlyphInk g, float x, float y)
        {
            if (g.Width > 0 && g.Height > 0) glyphs.Add(new(g, x + g.Left, y + g.Top));
        }
    }

    /// <summary>The size of the picture averaged down by <paramref name="factor"/> each way.</summary>
    internal static (int Width, int Height) SizeAt(TextFitted text, int factor) => ((text.Width + factor - 1) / factor, (text.Height + factor - 1) / factor);

    /// <summary>The picture: coverage, rows top down, averaged down by <paramref name="factor"/>. Any thread.</summary>
    internal static byte[] Picture(TextFitted text, int factor)
    {
        var (w, h) = SizeAt(text, factor);
        var sum = new int[w * h];
        foreach (var g in text.Glyphs)
        {
            int gx = (int)MathF.Round(g.X), gy = (int)MathF.Round(g.Y);
            for (var y = 0; y < g.Ink.Height; y++)
            {
                var row = gy + y;
                if (row < 0 || row >= text.Height) continue;
                for (var x = 0; x < g.Ink.Width; x++)
                {
                    var c = g.Ink.Coverage[y * g.Ink.Width + x];
                    var column = gx + x;
                    if (c != 0 && column >= 0 && column < text.Width) sum[row / factor * w + column / factor] += c;
                }
            }
        }
        var picture = new byte[sum.Length];
        var area = (long)factor * factor;
        for (var i = 0; i < sum.Length; i++) picture[i] = (byte)Math.Min(255, (sum[i] + area / 2) / area);  // two letters that touch add up
        return picture;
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
