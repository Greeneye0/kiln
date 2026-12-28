// SPDX-License-Identifier: MIT
// Signs players write on (docs/kiln/modding/placed-texts.md) as shell scenes (preview.sh --shell-scene sign-window, sign-boards;
// ShellScenes.cs lists them): the window a player types in, and Kiln's own letters, layout and pictures on boards painted here.
// The boards are a stand-in: in the game the wood is the mod's model, and its light comes from the game's picture.
namespace Kiln.UiPreview;

internal static unsafe class SignScenes
{
    public static void Pad(PlateRun r)
    {
        TextWindow.Show(new TextAsk(9, "Hanging Sign", "Smithy", 80, 3));
        r.Settle();
        if (!UiLetterBoard.IsLive) throw new InvalidOperationException("The sign needs a controller keyboard.");
    }

    public static void Window(PlateRun r, string text, string? told = null)
    {
        // Type the final letter through the overlay. Both types of field should append it on opening.
        var multi = text.Contains('\n');
        TextWindow.Show(new TextAsk(7, "Hanging Sign", text[..^1], 80, multi ? 3 : 1));
        if (told != null) TextWindow.Answered(new TextAnswer(7, false, told));
        r.Settle();
        var type = (delegate* unmanaged[Cdecl]<byte*, void>)System.Runtime.InteropServices.NativeLibrary.GetExport(Plates.Lib, "kiln_preview_chars");
        fixed (byte* last = System.Text.Encoding.UTF8.GetBytes(text[^1] + "\0")) type(last);
        r.Frame();
        r.Frame();
        if (TextWindow.State.Text != text)
            throw new InvalidOperationException($"Opening the sign and typing should give '{text}', got '{TextWindow.State.Text}'");
    }

    internal const string Menu = "[center][b]The Copper Kettle[/b]\n\u2022 Bread and cheese\n\u2022 Mushroom stew, [i]hot[/i]\n\u2022 [color=#a32b1c]Honey cake[/color]\n\n[right][i]open until dusk[/i]";

    /// <summary>The window on a board of eight lines, dark letters on light wood unless told.</summary>
    /// <param name="mark">Characters marked in the field, as a player would before a button.</param>
    public static void Board(PlateRun r, string text, (int From, int To)? mark = null, float surface = 0.45f, bool picker = false, bool formatting = true)
    {
        var place = new TextPlace { At = default, Width = 0.8f, Height = 0.6f, SurfaceBrightness = surface, Lines = 8, MaxLetters = 160, Align = TextAlign.Left, Formatting = formatting };
        TextWindow.Show(new TextAsk(8, "Tavern Board", text, 160, 8, TextStyleRow.Of(0, place)));
        r.Settle();
        for (var i = 0; i < 60; i++) { r.Frame(); Thread.Sleep(15); }  // the sign's letters are read meanwhile
        if (mark is { } m) TextWindow.MarkForTests(m.From, m.To);
        if (picker) TextWindow.PickForTests();
        for (var i = 0; i < 6; i++) r.Frame();
        if (TextWindow.State.Text != text) throw new InvalidOperationException($"The board should still say '{text}', got '{TextWindow.State.Text}'");
    }

    /// <summary>What a player does with the mouse: marks words, presses Bold, types on, takes it back with Ctrl+Z, then paints them.</summary>
    public static void Click(PlateRun r)
    {
        const string plain = "Bread and cheese\nHoney cake";
        Board(r, plain, (0, 5));
        Says(plain, "marked");
        Press(TextWindow.PlaceForTests("bold"));
        Says("[b]Bread[/b] and cheese\nHoney cake", "Bold pressed");
        Press(TextWindow.PlaceForTests("bold"));  // the words are still marked: off again
        Says(plain, "Bold pressed again");
        Press(TextWindow.PlaceForTests("italic"));
        Says("[i]Bread[/i] and cheese\nHoney cake", "Italic pressed");
        const int ctrl = 1 << 12, z = 571;  // ImGuiMod_Ctrl, ImGuiKey_Z
        Plates.Key(ctrl, 1);
        Plates.Key(z, 1);
        r.Frame();
        Plates.Key(z, 0);
        Plates.Key(ctrl, 0);
        for (var i = 0; i < 3; i++) r.Frame();
        Says(plain, "Ctrl+Z");
        TextWindow.MarkForTests(0, 5);
        for (var i = 0; i < 4; i++) r.Frame();
        Press(TextWindow.PlaceForTests("paint2"));
        Says("[color=#a32b1c]Bread[/color] and cheese\nHoney cake", "a paint pressed");
        Press(TextWindow.PlaceForTests("center"));
        Says("[center][color=#a32b1c]Bread[/color] and cheese\nHoney cake", "Center pressed");

        void Press((float X, float Y) at)
        {
            var mouse = (delegate* unmanaged[Cdecl]<float, float, int, void>)System.Runtime.InteropServices.NativeLibrary.GetExport(Plates.Lib, "kiln_preview_mouse");
            foreach (var down in (ReadOnlySpan<int>)[0, 0, 1, 1, 0, 0])
            {
                mouse(at.X, at.Y, down);
                r.Frame();
            }
            for (var i = 0; i < 4; i++) r.Frame();
        }
        static void Says(string text, string after)
        {
            if (TextWindow.State.Text != text) throw new InvalidOperationException($"After {after} the field should say '{text}', got '{TextWindow.State.Text}'");
        }
    }

    // each: the text, its style, how light it is there (1 noon, 0.12 a clear night)
    private static readonly (string Text, SurfaceTextStyle Style, float Light)[] Signs =
    [
        ("Smithy", Style(), 1),
        ("Bread and cheese, fresh every morning", Style(), 1),
        ("Zum Goldenen Bären\nöffnet um 6", Style(font: UiFont.GameBold), 1),
        ("Кузница\nУ Трёх Дубов", Style(), 0.55f),
        ("鍛冶屋へようこそ", Style(), 0.55f),
        ("Beware \U0001F7E9 wolves", Style(), 0.55f),
        ("Smithy", Style(), 0.12f),
        ("Open all night", Style(glows: true, paint: new Color(120, 220, 255)), 0.12f),
        ("A much longer notice that has to shrink a good deal before every one of its words fits the board, and it still does", Style(lines: 6), 1),
    ];

    private static SurfaceTextStyle Style(UiFont font = UiFont.Game, bool glows = false, Color? paint = null, int lines = 3) =>
        new(font, paint ?? new Color(42, 26, 16), 0.8f, 0.35f, 0, 0.02f, lines, true, TextAlign.Center, glows, 0.45f, 24, 0.05f, Night: 0.35f);

    public static void Boards(PlateRun r)
    {
        var letters = Read(r, Signs.Select(s => (s.Text, s.Style)));
        for (var n = 0; n < Signs.Length; n++)
        {
            var (text, style, light) = Signs[n];
            Sign(r, letters, text, style, 40 + n % 3 * 620, 60 + n / 3 * 340, 576, 280, light, 640, n);
        }
    }

    // noon, dusk and a night without a lamp near
    private static readonly float[] Lights = [1, 0.35f, 0.05f];

    /// <summary>Four boards with formatted texts, one in each row: by day, at dusk and at night.</summary>
    public static void Formatted(PlateRun r)
    {
        const float light = 0.45f, dark = 0.14f;
        Rows(r,
        [
            (Menu, Like(light, 0.68f, 0.34f, 8, TextAlign.Left)),
            ("The Copper Kettle\nopen until dusk", Like(light, 0.68f, 0.34f, 3, TextAlign.Center)),
            ("[b]Beware[/b] of the [i]wolves[/i]\n[b][i]Keep to the road[/i][/b]", Like(light, 0.68f, 0.34f, 4, TextAlign.Center)),
            ("[b]Smithy[/b]\nswords, [i]axes[/i], nails\n[color=#c98b1e]closed on rainy days[/color]", Like(dark, 0.68f, 0.34f, 4, TextAlign.Center)),
        ]);
    }

    /// <summary>Dark and light paint on a light and on a dark board: by day, at dusk and at night.</summary>
    public static void Paints(PlateRun r)
    {
        const float light = 0.45f, dark = 0.14f;
        Color ink = new(0x2a, 0x1a, 0x10), cream = new(0xe8, 0xdc, 0xc0);
        Rows(r,
        [
            ("Dark paint\non a light board", Like(light, 0.68f, 0.34f, 3, TextAlign.Center) with { Paint = ink }),
            ("Light paint\non a light board", Like(light, 0.68f, 0.34f, 3, TextAlign.Center) with { Paint = cream }),
            ("Dark paint\non a dark board", Like(dark, 0.68f, 0.34f, 3, TextAlign.Center) with { Paint = ink }),
            ("Light paint\non a dark board", Like(dark, 0.68f, 0.34f, 3, TextAlign.Center) with { Paint = cream }),
        ]);
    }

    private static SurfaceTextStyle Like(float surface, float width, float height, int lines, TextAlign align) =>
        TextStyleRow.Of(0, new TextPlace { At = default, Width = width, Height = height, SurfaceBrightness = surface, Lines = lines, Align = align }).Drawn;

    private static void Rows(PlateRun r, (string Text, SurfaceTextStyle Style)[] signs)
    {
        var letters = Read(r, signs);
        for (var n = 0; n < signs.Length; n++)
            for (var l = 0; l < Lights.Length; l++)
                Sign(r, letters, signs[n].Text, signs[n].Style, 15 + l * 635, 10 + n * 268, 620, 256, Lights[l], 640, n);
    }

    private static TextLetters Read(PlateRun r, IEnumerable<(string Text, SurfaceTextStyle Style)> signs)
    {
        var letters = new TextLetters();
        Action<UiDraw> read = _ =>
        {
            if (letters.Next(64) is { } next && TextGlyphs.Read(next.Font, next.Letters, out var line, out var ascent) is { } got)
                letters.Take(next.Font, line, got, Environment.TickCount64, ascent);
        };
        UiEngine.EnsureStarted();
        UiEngine.FrameHandlers.Add(read);
        UiEngine.Recount();
        r.Settle();
        for (var i = 0; i < 400 && (i < 200 || letters.Waiting); i++)  // the game's faces and a language's fonts load meanwhile
        {
            foreach (var s in signs) letters.For(s.Style.Font, TextMarks.Read(s.Text, s.Style.Marks));
            letters.Again(Environment.TickCount64);
            r.Frame();
            Thread.Sleep(20);
        }
        UiEngine.FrameHandlers.Remove(read);
        return letters;
    }

    // A board and its text as TextBoard shows them: the pale letters below, then the painted ones in the light there is.
    private static void Sign(PlateRun r, TextLetters letters, string text, SurfaceTextStyle style, int x, int y, int w, int h, float light, int pixelsPerMetre, int seed)
    {
        Board(r, x, y, w, h, light, seed, style.SurfaceBrightness);
        var read = TextMarks.Read(text, style.Marks);
        if (letters.For(style.Font, read) is not { } ink)
        {
            r.Notes.Add($"no letters for \"{text}\"");
            return;
        }
        if (TextLayout.Fit(read, style, ink) is not { } fit) return;
        var mix = TextNight.At(light * style.SurfaceBrightness, style, [.. read.Letters.Select(l => l.Paint ?? style.Paint).Distinct()]);
        r.Notes.Add($"\"{read.Plain}\" at light {light}: letters {mix.Day:0.00}, pale {mix.Rest:0.00}");
        var perPixel = fit.MetresPerPixel * pixelsPerMetre;
        float left = x + (w - style.Width * pixelsPerMetre) / 2 + fit.X * pixelsPerMetre, top = y + (h - style.Height * pixelsPerMetre) / 2 + fit.Y * pixelsPerMetre;
        if (mix.Rest > 0)
        {
            var pad = TextNight.Pad(1);
            Put(TextNight.Picture(fit, 1, style.Paint, style.Night), fit.Width + 2 * pad, fit.Height + 2 * pad, left - pad * perPixel, top - pad * perPixel, 1, mix.Rest);
        }
        Put(TextLayout.Picture(fit, 1, style.Paint), fit.Width, fit.Height, left, top, style.Glows ? 1 : light, mix.Day);

        void Put(byte[] picture, int width, int height, float left, float top, float lit, float seen)
        {
            for (var py = (int)top; py < top + height * perPixel; py++)
                for (var px = (int)left; px < left + width * perPixel; px++)
                {
                    var (paint, cover) = Mean(picture, width, height, (px - left) / perPixel, (py - top) / perPixel, 1 / perPixel);
                    Mix(r, px, py, paint, lit, cover * seen);
                }
        }
    }

    // what of the picture falls on one pixel
    private static (Color Paint, float Cover) Mean(byte[] picture, int w, int h, float x, float y, float size)
    {
        int x0 = Math.Max(0, (int)x), y0 = Math.Max(0, (int)y), x1 = Math.Min(w, Math.Max(x0 + 1, (int)(x + size))), y1 = Math.Min(h, Math.Max(y0 + 1, (int)(y + size)));
        long red = 0, green = 0, blue = 0, sum = 0;
        for (var v = y0; v < y1; v++)
            for (var u = x0; u < x1; u++)
            {
                var at = (v * w + u) * 4;
                int a = picture[at + 3];
                (red, green, blue, sum) = (red + picture[at] * a, green + picture[at + 1] * a, blue + picture[at + 2] * a, sum + a);
            }
        var count = (x1 - x0) * (y1 - y0);
        return count > 0 && sum > 0 ? (new Color((byte)(red / sum), (byte)(green / sum), (byte)(blue / sum)), sum / (255f * count)) : (default, 0);
    }

    private static void Board(PlateRun r, int x, int y, int w, int h, float light, int seed, float surface)
    {
        var wood = TextEditor.Plate(surface);
        var random = new Random(seed);
        var streaks = Enumerable.Range(0, h).Select(_ => (float)random.NextDouble()).ToArray();
        for (var v = 0; v < h; v++)
            for (var u = 0; u < w; u++)
            {
                var plank = v % 94 < 3 ? 0.55f : 1;
                var grain = 0.86f + 0.14f * streaks[(v + (int)(3 * MathF.Sin(u / 70f + seed))) is var s && s >= 0 && s < h ? s : v];
                var k = plank * grain;
                Mix(r, x + u, y + v, new Color((byte)(wood.R * k), (byte)(wood.G * k), (byte)(wood.B * k)), light, 1);
            }
    }

    private static void Mix(PlateRun r, int x, int y, Color c, float light, float cover)
    {
        if (x < 0 || y < 0 || x >= r.W || y >= r.H || cover <= 0) return;
        var p = r.Pixels + (y * r.W + x) * 4;
        p[0] = (byte)(p[0] + (c.R * light - p[0]) * cover);
        p[1] = (byte)(p[1] + (c.G * light - p[1]) * cover);
        p[2] = (byte)(p[2] + (c.B * light - p[2]) * cover);
        p[3] = 255;
    }
}
