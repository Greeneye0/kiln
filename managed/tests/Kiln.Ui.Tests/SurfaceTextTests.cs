// SPDX-License-Identifier: MIT
// Texts drawn on things in the world (1.0) with no game: how a text fits its rectangle, the letters' life, pictures in sheets, and
// which texts are drawn from where. The numbers for a market of 300 signs are counted here. What a text says and who may write it:
// managed/tests/Kiln.Blocks.Tests/PlacedTextTests.cs.
using System.Numerics;
using Xunit;

namespace Kiln;

internal static class SurfaceTextPlain
{
    internal static TextInk? For(this TextLetters letters, UiFont font, string text) => letters.For(font, TextMarks.Read(text));
}

public sealed class SurfaceTextTests(ITestOutputHelper output)
{
    private const float Line = 120;  // of 96 pixels to the em

    private static GlyphInk Ink(int letter) => letter == ' ' ? new(true, 30, 0, 0, 0, 0, [])
        : new(true, 60, 5, 20, 50, 70, Enumerable.Repeat((byte)255, 50 * 70).ToArray());
    private static MarkedText Read(string text) => TextMarks.Read(text);
    private static TextInk Letters(string text, UiFont font = UiFont.Game, Func<UiFont, int, GlyphInk>? ink = null)
    {
        var needs = TextLayout.Needs(Read(text), font).ToArray();
        return new(needs.ToDictionary(n => n, n => ink is null ? Ink(n.Rune) : ink(n.Font, n.Rune)), needs.Select(n => n.Font).Distinct().ToDictionary(f => f, _ => new TextFace(90, Line)), Line, 0);
    }
    private static SurfaceTextStyle Style(float width = 1, float height = 0.5f, int lines = 3, float size = 0, float smallest = 0.02f, bool wrap = true,
        TextAlign align = TextAlign.Center, bool glows = false, float seen = 24) =>
        new(UiFont.Game, new Color(42, 26, 16), width, height, size, smallest, lines, wrap, align, glows, 0.45f, seen, 0.05f);
    private static TextFitted Fit(string text, SurfaceTextStyle style) => TextLayout.Fit(Read(text), style, Letters(text))!;
    // the lines as the letters stand: their number in each row
    private static int[] Rows(TextFitted f) => [.. f.Glyphs.GroupBy(g => MathF.Round(g.Y)).OrderBy(g => g.Key).Select(g => g.Count())];

    // ---- how a text fits ----

    [Fact]
    public void A_short_text_is_as_large_as_its_lines_fit()
    {
        var f = Fit("Inn", Style(lines: 2));
        Assert.Equal(0.5f / (2 * 1.25f), f.Letters, 4);
        Assert.False(f.Cut);
        // in the middle: 170 pixels of ink from 5 to 175 of 180
        var m = f.MetresPerPixel;
        Assert.Equal(0.5f, f.X + f.Width * m / 2, 2);
        Assert.Equal(170, f.Width);
        Assert.InRange(f.Height, 70, 71);  // the line may stand between two pixels
    }

    [Fact]
    public void A_long_text_wraps_at_words_then_shrinks_then_ends_in_dots()
    {
        Assert.Equal([4, 4], Rows(Fit("aaaa bbbb", Style(width: 0.5f, height: 0.25f, lines: 2, size: 0.1f))));
        var small = Fit("aaaaaaaaaaaaaaa", Style(width: 0.5f, height: 0.25f, lines: 2, size: 0.1f));
        Assert.Equal([15], Rows(small));  // a word is not torn while smaller letters do
        Assert.True(small.Letters < 0.06f);
        var cut = Fit(new string('a', 400), Style(width: 0.5f, height: 0.05f, lines: 2, size: 0.1f, smallest: 0.02f));
        Assert.True(cut.Cut);
        Assert.Equal(2, Rows(cut).Length);
        Assert.Equal(0.02f, cut.Letters, 4);
        Assert.True((cut.X + cut.Width * cut.MetresPerPixel) <= 0.5f + 1e-3f);
    }

    [Fact]
    public void Typed_lines_stay_and_without_wrapping_they_only_shrink()
    {
        Assert.Equal([1, 2, 3], Rows(Fit("a\nbb\nccc", Style())));
        var one = Fit("aaaa bbbb cccc dddd eeee", Style(width: 0.5f, wrap: false));
        Assert.Equal([20], Rows(one));
    }

    [Fact]
    public void Scripts_without_spaces_break_between_letters_but_not_before_a_full_stop()
    {
        var f = Fit("你好世界你好世界。", Style(width: 0.25f, height: 0.4f, lines: 3, size: 0.1f));  // four letters in a line
        Assert.Equal([4, 3, 2], Rows(f));
    }

    [Fact]
    public void Left_and_right_stand_at_their_edge()
    {
        var left = Fit("ab", Style(align: TextAlign.Left));
        var right = Fit("ab", Style(align: TextAlign.Right));
        Assert.Equal(5 * left.MetresPerPixel, left.X, 4);
        Assert.Equal(1 - 5 * right.MetresPerPixel, right.X + right.Width * right.MetresPerPixel, 2);
    }

    [Fact]
    public void Spaces_only_have_no_picture_and_a_letter_no_font_has_is_a_box()
    {
        Assert.Null(TextLayout.Fit(Read("  "), Style(), Letters("  ")));
        var box = TextLayout.Missing(Line);
        Assert.False(box.Found);
        Assert.True(box.Coverage[0] == 255 && box.Coverage[box.Height / 2 * box.Width + box.Width / 2] == 0);
        var ink = Letters("a\u0ac5b", ink: (_, c) => c == 0x0ac5 ? box : Ink(c));
        Assert.Equal(3, TextLayout.Fit(Read("a\u0ac5b"), Style(), ink)!.Glyphs.Count);
    }

    [Fact]
    public void A_picture_is_averaged_down_and_stays_inside_its_size()
    {
        var f = Fit("ab", Style());
        var full = Coverage(TextLayout.Picture(f, 1, Color.Black));
        Assert.Equal(f.Width * f.Height, full.Length);
        Assert.Equal(2 * 50 * 70, full.Count(c => c == 255));
        var (w, h) = TextLayout.SizeAt(f, 8);
        var small = Coverage(TextLayout.Picture(f, 8, Color.Black));
        Assert.Equal(w * h, small.Length);
        Assert.Equal(full.Sum(c => (long)c) / 64.0, small.Sum(c => (long)c), 300.0);
    }

    private static byte[] Coverage(byte[] rgba) => [.. rgba.Where((_, i) => i % 4 == 3)];

    // ---- letters ----

    [Fact]
    public void Letters_are_asked_once_and_again_while_another_font_lends_them()
    {
        var letters = new TextLetters();
        Assert.False(letters.Waiting);
        Assert.Null(letters.For(UiFont.Game, "ab"));
        Assert.True(letters.Waiting);
        var next = letters.Next(64)!.Value;
        Assert.Equal(['a', 'b', ' ', '…'], next.Letters.Select(l => (char)l));
        letters.Take(UiFont.Game, Line, next.Letters.Select(l => new TextLetters.Read(l, Ink(l), Lent: l == 'b')), 0);
        Assert.False(letters.Waiting);
        var have = letters.For(UiFont.Game, "ba")!;
        Assert.Equal(0, have.Version);
        letters.Again(10_000);  // the game's font may have come in meanwhile
        Assert.Equal(['b'], letters.Next(64)!.Value.Letters.Select(l => (char)l));
        letters.Take(UiFont.Game, Line, [new('b', Ink('b'), Lent: false)], 10_000);
        Assert.Equal(1, letters.VersionOf(UiFont.Game));  // pictures are made again
        letters.Again(100_000);
        Assert.False(letters.Waiting);
    }

    [Fact]
    public void Letters_kept_have_an_end()
    {
        var letters = new TextLetters();
        for (var i = 0; i < 6; i++)
        {
            var text = string.Concat(Enumerable.Range(0x4e00 + i * 600, 600).Select(c => (char)c));
            letters.For(UiFont.Game, text);
            while (letters.Next(64) is { } n) letters.Take(n.Font, Line, n.Letters.Select(l => new TextLetters.Read(l, Ink(l), false)), 0);
        }
        Assert.NotNull(letters.For(UiFont.Game, "\u5b00"));
        letters.For(UiFont.Game, "\u4e00");
        Assert.True(letters.Waiting);  // the first went when there were too many
    }

    [Fact]
    public void One_full_font_does_not_make_another_reload_every_frame()
    {
        var letters = new TextLetters();
        var many = string.Concat(Enumerable.Range(0x4e00, TextLetters.Kept + 1).Select(c => (char)c));
        void Load(UiFont font, string text)
        {
            letters.For(font, text);
            while (letters.Next(64) is { } n)
                letters.Take(n.Font, Line, n.Letters.Select(l => new TextLetters.Read(l, Ink(l), false)), 0);
        }
        Load(UiFont.Game, many);
        Load(UiFont.Default, "first");
        Load(UiFont.Default, "second");
        Assert.NotNull(letters.For(UiFont.Default, "firstsecond"));
    }

    [Fact]
    public void A_language_that_arrives_after_a_missing_glyph_replaces_the_box_even_in_the_fallback_face()
    {
        var letters = new TextLetters();
        letters.For(UiFont.Game, "a");
        var next = letters.Next(64)!.Value;
        letters.Take(next.Font, Line, next.Letters.Select(l => new TextLetters.Read(l, Ink(l) with { Found = l != 'a' }, l == 'a')), 0);
        var version = letters.VersionOf(UiFont.Game);
        letters.Again(5000);
        letters.Take(UiFont.Game, Line, [new('a', Ink('a'), true)], 5000);
        Assert.NotEqual(version, letters.VersionOf(UiFont.Game));
        var loaded = letters.VersionOf(UiFont.Game);
        letters.Fonts(2);
        Assert.NotEqual(loaded, letters.VersionOf(UiFont.Game));
        Assert.Null(letters.For(UiFont.Game, "a"));
    }

    [Fact]
    public void Losing_the_camera_stops_reading_the_world_and_releases_sheets()
    {
        var board = Board();
        board.Set(Text(1, "Daylight"));
        Look(board, 6);
        Assert.True(_stage.LightOn);
        _stage.Sees = false;
        Look(board, 180);
        Assert.False(_stage.LightOn);
        Assert.Empty(_stage.Surfaces);
        Assert.Equal(0, _stage.Live);
        _stage.Sees = true;
        Look(board, 6);
        Assert.Single(_stage.Surfaces);
    }

    [Fact]
    public void Leaving_before_the_first_upload_does_not_pin_a_sheet()
    {
        var board = Board();
        board.Set(Text(1, "Just passing", z: 15));
        Look(board, 2);
        Assert.Empty(_stage.Surfaces);
        Assert.Single(_stage.Images);
        _stage.Yaw = MathF.PI;
        Look(board, 180);
        Assert.Equal(0, _stage.Live);
        Assert.Equal(0, board.Stats.Pictures);
    }

    [Fact]
    public void A_long_notice_still_fits_the_largest_sheet()
    {
        var board = Board();
        board.Set(Text(1, new string('a', 16000), style: Style(width: 100, height: 1, lines: 1, size: 0.005f, smallest: 0.005f)));
        Look(board, 6);
        Assert.True(Assert.Single(_stage.Images).Bytes <= new Image(TextSheet.Largest, 512).Bytes);
    }

    [Fact]
    public void A_single_notice_can_finish_even_if_it_needs_more_than_the_normal_glyph_cache()
    {
        var letters = new TextLetters();
        var text = string.Concat(Enumerable.Range(0x4e00, TextLetters.Kept + 256).Select(c => (char)c));
        Assert.Null(letters.For(UiFont.Game, text));
        while (letters.Next(64) is { } n)
            letters.Take(n.Font, Line, n.Letters.Select(l => new TextLetters.Read(l, Ink(l), false)), 0);
        Assert.NotNull(letters.For(UiFont.Game, text));
    }

    [Fact]
    public void A_scaled_up_rectangle_outside_scene_limits_does_not_block_other_signs()
    {
        var board = Board();
        board.Set(Text(1, "A", style: Style(width: 60000, height: 60000, lines: 1)) with { ScaleX = 20, ScaleY = 20 });
        board.Set(Text(2, "B"));
        Look(board, 8);
        Assert.True(Assert.Single(_stage.Surfaces).Quad.Width < 65536);
    }

    // ---- sheets ----

    [Fact]
    public void Pictures_in_a_sheet_never_overlap_and_their_room_comes_back()
    {
        var rows = new SheetRows(1024, 512);
        var random = new Random(5);
        var have = new List<SheetRect>();
        for (var i = 0; i < 4000; i++)
        {
            if (have.Count > 0 && random.Next(3) == 0)
            {
                var at = random.Next(have.Count);
                rows.Give(have[at]);
                have.RemoveAt(at);
            }
            else if (rows.Take(random.Next(1, 200), random.Next(1, 90)) is { } r)
            {
                Assert.True(r.X >= 4 && r.Y >= 4 && r.X + r.Width <= 1020 && r.Y + r.Height <= 508);
                foreach (var o in have)
                    Assert.False(r.X - 8 < o.X + o.Width && o.X - 8 < r.X + r.Width && r.Y - 8 < o.Y + o.Height && o.Y - 8 < r.Y + r.Height);
                have.Add(r);
            }
        }
        Assert.Equal(have.Count, rows.Count);
        foreach (var r in have) rows.Give(r);
        Assert.NotNull(rows.Take(1016, 504));  // all of it is one again
        Assert.Null(new SheetRows(1024, 512).Take(1020, 20));
    }

    // ---- what is drawn ----

    private sealed class Image(int width, int height) : ITextImage
    {
        public byte[]? Pixels, OnCard;
        public int Uploads;
        public bool Gone, Disposed;
        public bool Set(byte[] rgba) { Pixels = rgba; Uploads++; return true; }
        public void Frame() => OnCard = Pixels;
        public bool Shown => OnCard is not null && OnCard == Pixels;
        public bool Failed => Gone;
        public long Bytes => width * (long)height * 4 * 4 / 3;
        public void Dispose() => Disposed = true;
    }

    private sealed class Surface(Stage stage) : ITextSurface
    {
        public TextQuad Quad;
        public bool Update(TextQuad quad) { Quad = quad; stage.Updates++; return Live; }
        public bool Live { get; set; } = true;
        public TextLight Light => stage.Bright ? TextLight.Known : TextLight.Unknown;
        public float? Brightness => stage.Bright && !Quad.Glows ? stage.Brightness : null;
        public bool InView => true;
        public void Dispose() => stage.Surfaces.Remove(this);
    }

    private sealed class Stage : ITextStage
    {
        public long Now { get; set; } = 1000;
        public WorldPosition Eye = new(0, 1.7, 0);
        public float Yaw;
        public bool Sees = true, Bright = true, LightOn, FramesOn, Room = true;
        public float Brightness = 0.45f;
        public int Updates, Made;
        public readonly List<Image> Images = [];
        public readonly List<Surface> Surfaces = [];

        public bool Look(out RenderCamera camera, out float width, out float height)
        {
            camera = new(Eye, Quaternion.CreateFromAxisAngle(Vector3.UnitY, Yaw), 0.9f);
            (width, height) = (2560, 1440);
            return Sees;
        }
        ITextImage? ITextStage.Image(int width, int height)
        {
            if (!Room) return null;
            var i = new Image(width, height);
            Images.Add(i);
            return i;
        }
        ITextSurface ITextStage.Surface(TextQuad quad)
        {
            Assert.True(quad.Glows || LightOn);
            var s = new Surface(this) { Quad = quad };
            Surfaces.Add(s);
            Made++;
            return s;
        }
        public void Run(Action work) => work();
        public void Light(bool on) => LightOn = on;
        public void Frames(bool on) => FramesOn = on;
        public int Live => Images.Count(i => !i.Disposed);
    }

    private readonly Stage _stage = new();

    private TextBoard Board() => new(_stage);
    // one look, and the overlay frames until the next
    private void Look(TextBoard board, int times = 1)
    {
        for (var i = 0; i < times; i++)
        {
            board.Step();
            while (_stage.FramesOn && board.Letters.Next(64) is { } n)
                board.Letters.Take(n.Font, Line, n.Letters.Select(l => new TextLetters.Read(l, Ink(l), false)), _stage.Now);
            foreach (var image in _stage.Images) image.Frame();
            _stage.Now += 125;
        }
    }
    // it faces -z, toward somebody at the origin who looks along +z
    private static SurfaceText Text(ulong key, string text, double x = 0, double z = 4, SurfaceTextStyle? style = null) =>
        new(key, new(x, 1.7, z), Vector3.UnitX, Vector3.UnitY, -Vector3.UnitZ, 1, 1, style ?? Style(), text);

    // ---- at night ----

    [Fact]
    public void In_the_dark_pale_letters_that_take_no_light_come_under_the_painted_ones()
    {
        var board = Board();
        board.Set(Text(1, "Inn", style: Style() with { Night = 0.3f }));
        Look(board, 8);
        Assert.Single(_stage.Surfaces);  // by day there is nothing of it
        Assert.Equal(1, board.Stats.Pictures);
        _stage.Brightness = 0.04f;
        var brightest = 1f;
        for (var i = 0; i < 12; i++)
        {
            Look(board);
            // at no moment is there nothing to read
            brightest = MathF.Min(brightest, _stage.Surfaces.Max(s => s.Quad.Opacity));
        }
        Assert.True(brightest >= 0.5f);
        Assert.Equal(2, _stage.Surfaces.Count);
        var (day, night) = (_stage.Surfaces.Single(s => !s.Quad.Under).Quad, _stage.Surfaces.Single(s => s.Quad.Under).Quad);
        Assert.True(night.Glows && !day.Glows);
        Assert.Equal(1, night.Opacity);
        Assert.InRange(day.Opacity, 0.001f, 0.01f);  // it stays as the meter of the light
        Assert.True(night.Width > day.Width && Math.Abs(night.Center.X - day.Center.X) < 1e-3 && Math.Abs(night.Center.Y - day.Center.Y) < 1e-3);
        var updates = _stage.Updates;
        Look(board, 20);
        Assert.Equal(updates, _stage.Updates);
        _stage.Brightness = 0.44f;  // morning
        Look(board, 10);
        Assert.Equal(1, Assert.Single(_stage.Surfaces).Quad.Opacity);
    }

    [Fact]
    public void A_market_of_300_signs_at_night_can_be_read_to_the_last_one()
    {
        var board = Board();
        for (var i = 0; i < 300; i++)
            board.Set(Text((ulong)i + 1, $"Bread and cheese {i}", x: (i % 20 - 9.5) * 0.8, z: 5 + i / 20 * 1.2, style: Style(lines: 3) with { Night = 0.35f }));
        Look(board, 12);
        _stage.Brightness = 0.02f;
        Look(board, 40);
        output.WriteLine($"300 different signs at night: {board.Stats}");
        Assert.Equal((300, 600), (board.Stats.Drawn, board.Stats.Pictures));
        // by day and at night a text fades over the last fifth of SeenFrom
        Assert.Equal(300, _stage.Surfaces.Count(s => s.Live && s.Quad.Under && s.Quad.Opacity >= Math.Min(1, (1 - Math.Sqrt(s.Quad.Center.X * s.Quad.Center.X + s.Quad.Center.Z * s.Quad.Center.Z) / 24) / 0.2) - 0.05));
        Assert.True(board.Stats.Sheets < TextBoard.MostSheets);
    }

    [Fact]
    public void Turned_off_glowing_or_unread_a_text_has_no_pale_letters()
    {
        _stage.Brightness = 0.02f;
        var board = Board();
        board.Set(Text(1, "Off"));
        board.Set(Text(2, "Glow", x: 1, style: Style(glows: true) with { Night = 0.3f }));
        Look(board, 12);
        Assert.DoesNotContain(_stage.Surfaces, s => s.Quad.Under);
        board.Clear();
        _stage.Bright = false;  // no reading: nobody knows that it is dark
        board.Set(Text(3, "Unread", style: Style() with { Night = 0.3f }));
        Look(board, 12);
        Assert.Single(_stage.Surfaces);
    }

    [Theory]
    [InlineData(0x2a1a10, 0.45f)]  // dark on light
    [InlineData(0xe8dcc0, 0.12f)]  // light on dark
    [InlineData(0x2a1a10, 0.12f)]  // the author's mistake: dark on dark
    [InlineData(0xaa3311, 0.45f)]
    public void Between_noon_and_night_letters_never_look_like_their_board(int rgb, float board)
    {
        var paint = Color.FromRgba((uint)rgb << 8 | 0xff);
        var style = Style() with { Paint = paint, SurfaceBrightness = board, Night = 0.3f };
        Assert.Equal(TextNight.Mix.ByDay, TextNight.At(board, style, [paint]));
        var pale = TextNight.Bright(TextNight.Pale(paint, 0.3f));
        Assert.Equal(0.3f, pale, 2);
        for (var light = 1f; light >= 0; light -= 0.01f)
        {
            var mix = TextNight.At(board * light, style, [paint]);
            var painted = MathF.Abs(TextNight.Bright(paint) - board) * light * mix.Day;
            var resting = (pale - board * light) * mix.Rest;
            var noon = MathF.Abs(TextNight.Bright(paint) - board);
            output.WriteLine($"{light:0.00} painted {painted:0.00} pale {resting:0.00}");
            Assert.True(MathF.Max(painted, resting) >= MathF.Min(0.08f, noon * 0.44f), $"at {light}");
        }
        Assert.True(TextNight.At(0, style, [paint]).Rest == 1);
    }

    [Theory]
    [InlineData(0.14f, 0xe8dcc0)]            // light on dark
    [InlineData(0.14f, 0xc98b1e)]
    [InlineData(0.14f, 0xe8dcc0, 0xc98b1e)]  // the weaker paint decides, and the other one stays at least as good as at night
    [InlineData(0.14f, 0xe8dcc0, 0xaa3311)]
    [InlineData(0.14f, 0x2a1a10)]            // the author's mistake: dark on dark
    [InlineData(0.45f, 0x2a1a10)]            // dark on light
    [InlineData(0.45f, 0x2a1a10, 0xaa3311)]
    [InlineData(0.45f, 0xe8dcc0)]            // light on light
    [InlineData(0.45f, 0x2a1a10, 0xe8dcc0)]
    [InlineData(0.8f, 0x2a1a10)]
    public void At_no_light_do_letters_stand_out_less_than_the_pale_ones_of_the_night(float board, params int[] rgb)
    {
        var paints = rgb.Select(c => Color.FromRgba((uint)c << 8 | 0xff)).ToArray();
        foreach (var night in new[] { 0.25f, 0.35f, 0.45f })
        {
            var style = Style() with { Paint = paints[0], SurfaceBrightness = board, Night = night };
            var before = TextNight.Mix.ByDay;
            for (var step = 200; step >= 0; step--)
            {
                var light = step / 200f;
                var mix = TextNight.At(board * light, style, paints);
                // daylight and light shade: as painted
                if (light >= 0.7f) Assert.Equal(TextNight.Mix.ByDay, mix);
                Assert.True(MathF.Abs(mix.Day - before.Day) < 0.25f && MathF.Abs(mix.Rest - before.Rest) < 0.25f, $"a jump at {light}: {before} {mix}");
                before = mix;
                var wood = board * light;
                var edge = wood + (night - wood) * mix.Rest;
                foreach (var paint in paints)
                {
                    var painted = TextNight.Bright(paint) * light;
                    var letter = edge + (painted - edge) * mix.Day;
                    var seen = MathF.Abs(letter - wood);
                    // dark letters are read by the edge around them too
                    if (painted < wood) seen = MathF.Max(seen, MathF.Max(edge - letter, edge - wood));
                    var asPainted = MathF.Abs(painted - wood);
                    var atNight = night - wood;  // the pale letters alone, on this board in this light
                    output.WriteLine($"{night} {light:0.000} {paint}: {seen:0.000}, painted {asPainted:0.000}, pale {atNight:0.000} ({mix})");
                    // between 0.7 and 0.6 the pale ones come; nothing gets worse meanwhile
                    var least = light > 0.6f ? MathF.Min(asPainted, atNight) : atNight;
                    Assert.True(seen >= least * 0.9f - 0.002f, $"night {night}, light {light}, {paint}: {seen} of {least}");
                }
            }
            Assert.Equal(new TextNight.Mix(0, 1), before);
        }
    }

    [Fact]
    public void Dark_letters_get_their_edge_first_and_keep_their_paint_inside_it()
    {
        Color ink = new(0x2a, 0x1a, 0x10), red = new(0xaa, 0x33, 0x11);
        var style = Style() with { Paint = ink, SurfaceBrightness = 0.45f, Night = 0.35f };
        foreach (var light in new[] { 0.6f, 0.55f })
            Assert.Equal(new TextNight.Mix(1, 1), TextNight.At(0.45f * light, style, [ink, red]));
        Assert.Equal(new TextNight.Mix(1, 1), TextNight.At(0.45f * 0.35f, style, [ink]));
    }

    [Fact]
    public void The_pale_picture_is_the_letters_with_an_edge()
    {
        var f = Fit("[color=#aa3311]a[/color]b", Style());
        foreach (var factor in new[] { 1, 2, 4, 8 })
        {
            var pad = TextNight.Pad(factor);
            var (w, h) = TextLayout.SizeAt(f, factor);
            var day = Coverage(TextLayout.Picture(f, factor, Color.Black));
            var night = TextNight.Picture(f, factor, new Color(42, 26, 16), 0.3f);
            var alpha = Coverage(night);
            Assert.Equal((w + 2 * pad) * (h + 2 * pad), alpha.Length);
            for (var y = 0; y < h; y++)
                for (var x = 0; x < w; x++) Assert.True(alpha[(y + pad) * (w + 2 * pad) + x + pad] >= day[y * w + x]);
            Assert.All(alpha.Take(w), a => Assert.Equal(0, a));  // the border is clear
            Assert.True(alpha.Sum(a => (long)a) > day.Sum(a => (long)a));
            for (var i = 0; i < alpha.Length; i++)
                Assert.InRange(TextNight.Bright(new Color(night[i * 4], night[i * 4 + 1], night[i * 4 + 2])), 0.29f, 0.31f);
        }
    }

    [Fact]
    public void With_no_text_nothing_is_asked_of_the_game()
    {
        var board = Board();
        Look(board, 50);
        Assert.True(board.Idle);
        Assert.Equal((0, 0, false, false), (_stage.Images.Count, _stage.Made, _stage.LightOn, _stage.FramesOn));
    }

    [Fact]
    public void A_text_in_view_gets_a_surface_where_its_ink_is()
    {
        var board = Board();
        board.Set(Text(1, "Inn"));
        Look(board, 5);
        var s = Assert.Single(_stage.Surfaces).Quad;
        Assert.Equal(1, s.Opacity);
        Assert.Equal((0.0, 4.0), (Math.Round(s.Center.X, 2), Math.Round(s.Center.Z, 2)));
        Assert.True(s.Width is > 0.2f and < 1 && s.Height < 0.5f);
        // the part of the sheet it shows holds the paint, and the paint's colour also where there is no letter
        var image = (Image)s.Image;
        int x = (int)MathF.Round(s.Uv.Z * 1024), y = (int)MathF.Round(s.Uv.W * 512), w = (int)MathF.Round(s.Uv.X * 1024), h = (int)MathF.Round(s.Uv.Y * 512);
        var ink = 0;
        for (var j = -1; j <= h; j++)
            for (var i = -1; i <= w; i++)
            {
                var p = ((y + j) * 1024 + x + i) * 4;
                Assert.Equal((42, 26, 16), (image.OnCard![p], image.OnCard[p + 1], image.OnCard[p + 2]));
                if (image.OnCard[p + 3] == 255) ink++;
                if (j < 0 || i < 0 || j == h || i == w) Assert.Equal(0, image.OnCard[p + 3]);
            }
        Assert.True(ink > 0);
        Assert.True(_stage.LightOn);
        Assert.False(_stage.FramesOn);
        var before = (_stage.Updates, image.Uploads);
        Look(board, 20);
        Assert.Equal(before, (_stage.Updates, image.Uploads));  // it stands still: nothing more to do
    }

    [Theory]
    [InlineData(4, 0f, true)]
    [InlineData(30, 0f, false)]        // beyond SeenFrom
    [InlineData(-4, 0f, false)]        // seen from behind
    [InlineData(4, 1.5707f, true)]     // so near that the direction does not count
    [InlineData(15, 3.1415f, false)]   // at the player's back
    public void Only_what_is_near_in_front_and_in_view_is_drawn(double z, float yaw, bool drawn)
    {
        var board = Board();
        board.Set(Text(1, "Inn", z: z));
        _stage.Yaw = yaw;
        Look(board, 6);
        Assert.Equal(drawn ? 1 : 0, _stage.Surfaces.Count);
    }

    [Fact]
    public void In_the_dark_a_text_waits_for_the_light_and_a_glowing_one_does_not()
    {
        _stage.Bright = false;
        var board = Board();
        board.Set(Text(1, "Inn"));
        Look(board, 4);
        Assert.True(Assert.Single(_stage.Surfaces).Quad.Opacity < 0.01f);
        _stage.Bright = true;
        Look(board);
        Assert.Equal(1, _stage.Surfaces[0].Quad.Opacity);
        board.Clear();
        _stage.Bright = false;
        board.Set(Text(2, "Neon", style: Style(glows: true)));
        Look(board, 4);
        Assert.Equal(1, Assert.Single(_stage.Surfaces).Quad.Opacity);
        Assert.False(_stage.LightOn);
    }

    [Fact]
    public void A_new_text_replaces_the_old_without_a_gap_and_the_old_picture_goes()
    {
        var board = Board();
        board.Set(Text(1, "old"));
        Look(board, 5);
        var old = Assert.Single(_stage.Surfaces).Quad.Uv;
        board.Set(Text(1, "newer"));
        for (var i = 0; i < 5; i++)
        {
            Look(board);
            Assert.Single(_stage.Surfaces);
        }
        Assert.NotEqual(old, _stage.Surfaces[0].Quad.Uv);
        Assert.Equal(2, board.Stats.Pictures);
        Look(board, 90);
        Assert.Equal(1, board.Stats.Pictures);
        board.Set(Text(1, ""));
        Assert.Empty(_stage.Surfaces);
    }

    [Fact]
    public void Coming_closer_brings_a_finer_picture()
    {
        var board = Board();
        board.Set(Text(1, "Inn", z: 20));
        Look(board, 5);
        var far = _stage.Surfaces[0].Quad.Uv.X;
        _stage.Eye = new(0, 1.7, 18.5);
        Look(board, 5);
        Assert.True(_stage.Surfaces[0].Quad.Uv.X > far * 2);
    }

    /// <summary>The coordinator's question: what does a market of 300 signs cost?</summary>
    [Fact]
    public void A_market_of_300_signs()
    {
        var board = Board();
        var words = new[] { "Fresh fish", "Bread and cheese", "Smithy\nopen all night", "Potions", "Wool, cloth and rope", "Do not feed the wolves" };
        for (var i = 0; i < 300; i++)
            board.Set(Text((ulong)i + 1, $"{words[i % words.Length]} {i}", x: (i % 20 - 9.5) * 0.8, z: 5 + i / 20 * 1.2, style: Style(lines: 3)));
        Look(board, 12);
        var all = board.Stats;
        output.WriteLine($"300 different signs in view: {all}, uploads {_stage.Images.Sum(i => i.Uploads)}");
        Assert.Equal((300, 300, 300), (all.Known, all.Drawn, all.Pictures));
        Assert.InRange(all.Sheets, 1, 16);
        Assert.True(all.Bytes <= 45_000_000);
        var (updates, uploads) = (_stage.Updates, _stage.Images.Sum(i => i.Uploads));
        Look(board, 40);
        Assert.Equal((updates, uploads), (_stage.Updates, _stage.Images.Sum(i => i.Uploads)));  // standing still costs a look

        _stage.Yaw = MathF.PI;  // turned away: only what is within arm's reach stays
        Look(board, 2);
        Assert.True(board.Stats.Drawn < 40);
        Look(board, 200);
        output.WriteLine($"turned away for a while: {board.Stats}");
        Assert.True(_stage.Live <= 2);

        board.Clear();
        for (var i = 0; i < 300; i++) board.Set(Text((ulong)i + 1, "For sale", x: (i % 20 - 9.5) * 0.8, z: 5 + i / 20 * 1.2));
        _stage.Yaw = 0;
        Look(board, 12);
        output.WriteLine($"300 equal signs: {board.Stats}");
        Assert.Equal(300, board.Stats.Drawn);
        Assert.True(board.Stats.Pictures <= 4 && board.Stats.Sheets == 1);
    }

    [Fact]
    public void More_texts_than_there_is_room_for_never_take_more_than_their_share()
    {
        var board = Board();
        for (var i = 0; i < 2000; i++) board.Set(Text((ulong)i + 1, $"Number {i} of a very long row of signs", x: i % 40 / 4.0 - 5, z: 1.5 + i / 40 * 0.05, style: Style(width: 2, height: 1)));
        Look(board, 40);
        Assert.True(_stage.Live <= TextBoard.MostSheets);
        Assert.True(board.Stats.Drawn <= TextBoard.Most);
    }

    [Fact]
    public void A_very_wide_text_gets_a_sheet_of_its_own()
    {
        var board = Board();
        board.Set(Text(1, new string('a', 200), style: Style(width: 12, height: 0.1f, lines: 1, size: 0.08f)));
        Look(board, 5);
        Assert.Single(_stage.Surfaces);
        Assert.Contains(_stage.Images, i => i.Bytes > new Image(1024, 512).Bytes);
    }

    [Fact]
    public void An_image_that_ends_is_made_again_and_none_at_all_is_no_error()
    {
        var board = Board();
        board.Set(Text(1, "Inn"));
        Look(board, 5);
        _stage.Images[0].Gone = true;  // another world, the overlay off for a moment
        Look(board);
        Assert.Empty(_stage.Surfaces);
        Look(board, 25);
        Assert.Single(_stage.Surfaces);
        _stage.Surfaces[0].Live = false;
        Look(board, 5);
        Assert.True(Assert.Single(_stage.Surfaces).Live);
        board.Clear();
        _stage.Room = false;
        board.Set(Text(1, "Inn"));
        Look(board, 60);
        Assert.Empty(_stage.Surfaces);
    }

    [Fact]
    public void After_the_last_text_everything_is_given_back()
    {
        var board = Board();
        board.Set(Text(1, "Inn"));
        board.Set(Text(2, "Out", x: 1));
        Look(board, 5);
        board.Remove(1);
        board.Remove(2);
        Look(board);
        Assert.True(board.Idle);
        Assert.Equal((0, 0, false, false), (_stage.Surfaces.Count, _stage.Live, _stage.LightOn, _stage.FramesOn));
    }
}
