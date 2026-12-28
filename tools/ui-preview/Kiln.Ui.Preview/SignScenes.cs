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
        new(font, paint ?? new Color(42, 26, 16), 0.8f, 0.35f, 0, 0.02f, lines, true, TextAlign.Center, glows, 0.45f, 24, 0.05f);

    public static void Boards(PlateRun r)
    {
        var letters = new TextLetters();
        Action<UiDraw> read = _ =>
        {
            if (letters.Next(64) is { } next && TextGlyphs.Read(next.Font, next.Letters, out var line) is { } got)
                letters.Take(next.Font, line, got, Environment.TickCount64);
        };
        UiEngine.EnsureStarted();
        UiEngine.FrameHandlers.Add(read);
        UiEngine.Recount();
        r.Settle();
        for (var i = 0; i < 400 && (i < 200 || letters.Waiting); i++)  // the game's faces and a language's fonts load meanwhile
        {
            foreach (var s in Signs) letters.For(s.Style.Font, s.Text);
            letters.Again(Environment.TickCount64);
            r.Frame();
            Thread.Sleep(20);
        }
        UiEngine.FrameHandlers.Remove(read);

        const int pixelsPerMetre = 640, columns = 3;
        for (var n = 0; n < Signs.Length; n++)
        {
            var (text, style, light) = Signs[n];
            int x = 40 + n % columns * 620, y = 60 + n / columns * 340, w = 576, h = 280;
            Board(r, x, y, w, h, light, n);
            if (letters.For(style.Font, text) is not { } ink)
            {
                r.Notes.Add($"no letters for \"{text}\"");
                continue;
            }
            if (TextLayout.Fit(text, style, ink.Ink, ink.Line) is not { } fit) continue;
            var picture = TextLayout.Picture(fit, 1);
            var perPixel = fit.MetresPerPixel * pixelsPerMetre;
            float left = x + (w - style.Width * pixelsPerMetre) / 2 + fit.X * pixelsPerMetre, top = y + (h - style.Height * pixelsPerMetre) / 2 + fit.Y * pixelsPerMetre;
            var lit = style.Glows ? 1 : light;
            for (var py = (int)top; py < top + fit.Height * perPixel; py++)
                for (var px = (int)left; px < left + fit.Width * perPixel; px++)
                    Mix(r, px, py, style.Paint, lit, Mean(picture, fit.Width, fit.Height, (px - left) / perPixel, (py - top) / perPixel, 1 / perPixel));
        }
    }

    // what of the picture falls on one pixel
    private static float Mean(byte[] picture, int w, int h, float x, float y, float size)
    {
        int x0 = Math.Max(0, (int)x), y0 = Math.Max(0, (int)y), x1 = Math.Min(w, Math.Max(x0 + 1, (int)(x + size))), y1 = Math.Min(h, Math.Max(y0 + 1, (int)(y + size)));
        long sum = 0;
        for (var v = y0; v < y1; v++)
            for (var u = x0; u < x1; u++) sum += picture[v * w + u];
        var count = (x1 - x0) * (y1 - y0);
        return count > 0 ? sum / (255f * count) : 0;
    }

    private static void Board(PlateRun r, int x, int y, int w, int h, float light, int seed)
    {
        var random = new Random(seed);
        var streaks = Enumerable.Range(0, h).Select(_ => (float)random.NextDouble()).ToArray();
        for (var v = 0; v < h; v++)
            for (var u = 0; u < w; u++)
            {
                var plank = v % 94 < 3 ? 0.55f : 1;
                var grain = 0.86f + 0.14f * streaks[(v + (int)(3 * MathF.Sin(u / 70f + seed))) is var s && s >= 0 && s < h ? s : v];
                var k = plank * grain;
                Mix(r, x + u, y + v, new Color((byte)(150 * k), (byte)(106 * k), (byte)(66 * k)), light, 1);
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
