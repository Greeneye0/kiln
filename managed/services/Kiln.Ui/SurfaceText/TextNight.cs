// SPDX-License-Identifier: MIT
// Texts at night (since 1.0). Paint is as dark as its board where no light falls, and brown on brown cannot be read. So under the
// letters lies a second picture that takes no light: the same letters with a thin edge, in a pale kind of their own paint, no
// brighter than the place says. It comes only as the letters and their board get too much alike, first as an edge around them and
// then alone. It shines on nothing. By day it does not exist.
namespace Kiln;

internal static class TextNight
{
    /// <summary>The edge, in parts of the letters' size.</summary>
    private const float Edge = 0.05f;

    /// <summary>How much of each picture is seen, 0..1.</summary>
    /// <param name="Day">The letters in the light around them.</param>
    /// <param name="Rest">The pale ones under them.</param>
    internal readonly record struct Mix(float Day, float Rest)
    {
        internal static readonly Mix ByDay = new(1, 0);
    }

    /// <summary>How bright a colour looks, 0..1.</summary>
    internal static float Bright(Color c) => (0.299f * c.R + 0.587f * c.G + 0.114f * c.B) / 255;

    /// <summary>What the light on a text asks for.</summary>
    /// <param name="brightness">How bright its place is now.</param>
    /// <param name="paints">The paints in it.</param>
    internal static Mix At(float brightness, SurfaceTextStyle style, IReadOnlyList<Color> paints)
    {
        if (!(style.Night > 0) || style.Glows) return Mix.ByDay;
        var board = style.SurfaceBrightness;
        var light = Math.Clamp(brightness / board, 0, 1);
        var apart = float.MaxValue;
        foreach (var p in paints) apart = MathF.Min(apart, MathF.Abs(Bright(p) - board) * light);
        // a quiet colour the author chose is no night
        var dark = 1 - Smooth(0.45f, 0.7f, light);
        var rest = dark * (1 - Smooth(0.13f, 0.18f, apart));
        // the letters themselves only go as far as the pale ones are easier to read
        var better = rest * (style.Night - board * light) - apart;
        var day = 1 - dark * (1 - Smooth(0.05f, 0.08f, apart)) * Smooth(0, 0.05f, better);
        return new(day, rest);
    }

    /// <summary>One look further toward <paramref name="to"/>: no jump, and no change for a flicker.</summary>
    internal static Mix Toward(Mix from, Mix to) => new(Step(from.Day, to.Day), Step(from.Rest, to.Rest));

    private static float Step(float from, float to)
    {
        const float most = 0.25f, least = 0.07f;
        if (to is 0 or 1 ? from == to : MathF.Abs(to - from) < least) return from;
        return from + Math.Clamp(to - from, -most, most);
    }

    private static float Smooth(float from, float to, float x)
    {
        var t = Math.Clamp((x - from) / (to - from), 0, 1);
        return t * t * (3 - 2 * t);
    }

    /// <summary>The pale kind of a paint: half white, half itself, as bright as <paramref name="level"/>.</summary>
    internal static Color Pale(Color paint, float level)
    {
        var most = MathF.Max(1, MathF.Max(paint.R, MathF.Max(paint.G, paint.B)));
        float r = 0.5f + paint.R / most / 2, g = 0.5f + paint.G / most / 2, b = 0.5f + paint.B / most / 2;
        var k = level / (0.299f * r + 0.587f * g + 0.114f * b) * 255;
        return new(To(r * k), To(g * k), To(b * k), paint.A);
        static byte To(float v) => (byte)Math.Clamp(MathF.Round(v), 0, 255);
    }

    private static float Radius(int factor) => Edge * TextLayout.EmPixels / factor;

    /// <summary>Pixels the pale picture is larger on each side.</summary>
    internal static int Pad(int factor) => (int)MathF.Ceiling(Radius(factor)) + 1;

    /// <summary>The pale letters with their edge: RGBA, <see cref="Pad"/> larger on each side. Any thread.</summary>
    internal static byte[] Picture(TextFitted text, int factor, Color paint, float level)
    {
        var pale = text with { Glyphs = [.. text.Glyphs.Select(g => g with { Paint = g.Paint is { } p ? Pale(p, level) : null })] };
        var inner = TextLayout.Picture(pale, factor, Pale(paint, level) with { A = 255 });
        var (iw, ih) = TextLayout.SizeAt(text, factor);
        var pad = Pad(factor);
        int w = iw + 2 * pad, h = ih + 2 * pad;
        var picture = new byte[w * h * 4];
        // how far each pixel is from the ink, in two passes
        var far = new float[w * h];
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                int ix = Math.Clamp(x - pad, 0, iw - 1), iy = Math.Clamp(y - pad, 0, ih - 1);
                var from = (iy * iw + ix) * 4;
                inner.AsSpan(from, 3).CopyTo(picture.AsSpan((y * w + x) * 4));
                far[y * w + x] = ix == x - pad && iy == y - pad && inner[from + 3] > 0 ? 1 - inner[from + 3] / 255f : 1e6f;
            }
        const float slant = 1.41421356f;
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                var i = y * w + x;
                if (x > 0) far[i] = MathF.Min(far[i], far[i - 1] + 1);
                if (y == 0) continue;
                far[i] = MathF.Min(far[i], far[i - w] + 1);
                if (x > 0) far[i] = MathF.Min(far[i], far[i - w - 1] + slant);
                if (x < w - 1) far[i] = MathF.Min(far[i], far[i - w + 1] + slant);
            }
        var most = Radius(factor) + 1;
        for (var y = h - 1; y >= 0; y--)
            for (var x = w - 1; x >= 0; x--)
            {
                var i = y * w + x;
                if (x < w - 1) far[i] = MathF.Min(far[i], far[i + 1] + 1);
                if (y < h - 1)
                {
                    far[i] = MathF.Min(far[i], far[i + w] + 1);
                    if (x > 0) far[i] = MathF.Min(far[i], far[i + w - 1] + slant);
                    if (x < w - 1) far[i] = MathF.Min(far[i], far[i + w + 1] + slant);
                }
                picture[i * 4 + 3] = (byte)(Math.Clamp(most - far[i], 0, 1) * paint.A);
            }
        return picture;
    }
}
