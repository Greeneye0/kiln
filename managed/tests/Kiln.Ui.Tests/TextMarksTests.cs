// SPDX-License-Identifier: MIT
// The tags in a placed text (1.0): what they do to its letters, that a broken one stays readable, how the layout and the picture
// follow them, and the text window's buttons as plain edits of a text.
using System.Diagnostics;
using System.Text;
using Xunit;

namespace Kiln;

public sealed class TextMarksTests(ITestOutputHelper output)
{
    private static readonly Color Rust = new(0xaa, 0x33, 0x11);

    // each letter with its look: b, i, c in front of it
    private static string Shown(string text)
    {
        var s = new StringBuilder();
        foreach (var l in TextMarks.Read(text).Letters)
            s.Append(l.Bold ? "b" : "").Append(l.Italic ? "i" : "").Append(l.Paint is not null ? "c" : "").Append('\'').Append(new Rune(l.Rune));
        return s.ToString();
    }

    [Theory]
    [InlineData("a[b]b[/b]c", "'ab'b'c")]
    [InlineData("[b]a[i]b[/i][/b]c", "b'abi'b'c")]
    [InlineData("[B]a[/b]", "b'a")]
    [InlineData("[b]a[i]b[/b]c[/i]", "b'abi'bi'c")]                         // crossed: each pair counts on its own
    [InlineData("[color=#AA3311]a[/color]b", "c'a'b")]
    [InlineData("[b]a\nb[/b]", "b'ab'\nb'b")]                              // over a line break
    [InlineData("[b]a", "'['b']'a")]                                        // not closed
    [InlineData("a[/b]", "'a'['/'b']")]                                     // not opened
    [InlineData("[x]a[/x]", "'['x']'a'['/'x']")]                            // no such tag
    [InlineData("[ b]a[/b]", "'[' 'b']'a'['/'b']")]
    [InlineData("[color=red]a[/color]", "'['c'o'l'o'r'='r'e'd']'a'['/'c'o'l'o'r']")]
    [InlineData("[color=#aa331]a", "'['c'o'l'o'r'='#'a'a'3'3'1']'a")]
    [InlineData("[b][b]a[/b]", "'['b']b'a")]
    [InlineData("[b", "'['b")]
    [InlineData("", "")]
    public void Tags_change_letters_and_broken_ones_are_letters(string text, string shown) => Assert.Equal(shown, Shown(text));

    [Fact]
    public void Colours_nest_and_the_inner_one_wins()
    {
        var l = TextMarks.Read("[color=#aa3311]a[color=#0000ff]b[/color]c[/color]d").Letters;
        Assert.Equal([Rust, new Color(0, 0, 255), Rust, null], l.Select(x => x.Paint));
    }

    [Theory]
    [InlineData("[left]a", new[] { 0 }, "a")]
    [InlineData("[CENTER]a\nb\n[right]c", new[] { 1, -1, 2 }, "a\nb\nc")]
    [InlineData("a[center]b", new[] { -1 }, "a[center]b")]                  // not at the start: letters
    [InlineData("[center][right]a", new[] { 1 }, "[right]a")]
    [InlineData("a\n[right]", new[] { -1, 2 }, "a\n")]
    [InlineData("[b][center]a[/b]", new[] { -1 }, "[center]a")]
    public void A_line_says_at_its_start_where_it_stands(string text, int[] aligns, string plain)
    {
        var t = TextMarks.Read(text);
        Assert.Equal(aligns, t.Aligns.Select(a => a is null ? -1 : (int)a));
        Assert.Equal(plain, t.Plain);
    }

    [Fact]
    public void A_place_without_tags_takes_every_character_as_it_is()
    {
        Assert.Equal("[center][b]a[/b]", TextMarks.Read("[center][b]a[/b]", marks: false).Plain);
        Assert.Equal("[b]a[/b]", TextMarks.Plain("[b]a[/b]", marks: false));
        Assert.Equal("a", TextMarks.Plain("[b]a[/b]", marks: true));
    }

    [Fact]
    public void What_is_written_reads_back_the_same()
    {
        var random = new Random(7);
        string[] parts = ["[b]", "[/b]", "[i]", "[/i]", "[color=#aa3311]", "[color=#00ff00]", "[/color]", "[center]", "[left]", "[b", "a", "bc ", "\n", "\u2022 ", "[", "]", "\U0001f600", "[/]"];
        for (var n = 0; n < 4000; n++)
        {
            var text = string.Concat(Enumerable.Range(0, random.Next(1, 24)).Select(_ => parts[random.Next(parts.Length)]));
            var read = TextMarks.Read(text);
            var at = new int[read.Letters.Length];
            var written = TextMarks.Write(read.Letters, read.Aligns, at);
            // letters that stood apart may only come together as a tag when a tag stood between them
            if (read.Plain.Contains('[')) continue;
            var again = TextMarks.Read(written);
            Assert.Equal(read.Plain, again.Plain);
            Assert.Equal(read.Aligns, again.Aligns);
            for (var i = 0; i < at.Length; i++)
            {
                Assert.True(read.Letters[i].Rune == '\n' || read.Letters[i].SameLook(again.Letters[i]), text);
                Assert.Equal(again.Letters[i].At, at[i]);
            }
            Assert.Equal(written, TextMarks.Write(again.Letters, again.Aligns));
        }
    }

    [Fact]
    public void A_hostile_text_of_tags_costs_no_more_than_its_length()
    {
        var watch = Stopwatch.StartNew();
        foreach (var piece in new[] { "[b]", "[/b]", "[", "[color=#aa3311]", "[b][/i]", "[center]", "[b][i][color=#aa3311]x" })
        {
            var text = string.Concat(Enumerable.Repeat(piece, 400_000 / piece.Length));
            Assert.NotNull(TextMarks.Read(text).Plain);
        }
        output.WriteLine($"{watch.ElapsedMilliseconds} ms");
        Assert.True(watch.ElapsedMilliseconds < 5000);
    }

    // ---- the layout ----

    private const float Line = 120;
    // regular letters are 60 wide, bold 70; bold stands on a line 4 pixels lower in its own box
    private static GlyphInk Ink(UiFont font, int letter) => letter == ' ' ? new(true, 30, 0, 0, 0, 0, [])
        : new(true, font == UiFont.GameBold ? 70 : 60, 5, font == UiFont.GameBold ? 24 : 20, 50, 70, Enumerable.Repeat((byte)255, 50 * 70).ToArray());
    private static SurfaceTextStyle Style(float width, int lines, TextAlign align = TextAlign.Center, UiFont font = UiFont.Game) =>
        new(font, new Color(42, 26, 16), width, lines * 0.125f, 0.1f, 0.02f, lines, true, align, false, 0.45f, 24, 0.05f);
    private static TextFitted Fit(string text, SurfaceTextStyle style)
    {
        var read = TextMarks.Read(text, style.Marks);
        var needs = TextLayout.Needs(read, style.Font).ToArray();
        return TextLayout.Fit(read, style, new(needs.ToDictionary(n => n, n => Ink(n.Font, n.Rune)),
            needs.Select(n => n.Font).Distinct().ToDictionary(f => f, f => new TextFace(f == UiFont.GameBold ? 94 : 90, Line)), Line, 0))!;
    }
    // each row: its text and where its first letter's box starts, in letters' pixels from the rectangle's edge
    private static (string Text, int Left, int Right)[] Rows(TextFitted f) => [.. f.Glyphs.GroupBy(g => (int)MathF.Round(g.Y)).OrderBy(g => g.Key)
        .Select(g => (string.Concat(g.Select(x => new Rune(x.Rune).ToString())), (int)MathF.Round(g.Min(x => x.X) + f.X / f.MetresPerPixel) - 5,
            (int)MathF.Round(g.Max(x => x.X + 50) + f.X / f.MetresPerPixel) + 5))];

    [Fact]
    public void Each_line_stands_where_its_tag_says_also_when_it_wraps()
    {
        // 480 pixels: eight letters in a line
        var rows = Rows(Fit("ab\n[left]aaaa bbbb\n[right]cc", Style(0.5f, 4)));
        Assert.Equal([("ab", 180, 300), ("aaaa", 0, 240), ("bbbb", 0, 240), ("cc", 360, 480)], rows);
        Assert.Equal(("ab", 360, 480), Rows(Fit("ab", Style(0.5f, 1, TextAlign.Right)))[0]);
    }

    [Fact]
    public void A_bold_word_is_as_wide_as_its_own_letters_and_stands_on_the_same_line()
    {
        var f = Fit("aa[b]bb[/b]", Style(0.5f, 1, TextAlign.Left));
        Assert.Equal(("aabb", 0, 250), Assert.Single(Rows(f)));
        Assert.Equal([UiFont.Game, UiFont.Game, UiFont.GameBold, UiFont.GameBold], f.Glyphs.Select(g => g.Font));
        // seven bold letters are 490 wide: the last word moves down, still bold
        Assert.Equal(["[bbb", "bbb"], Rows(Fit("[[b]bbb bbb[/b]", Style(0.5f, 2))).Select(r => r.Text));
    }

    [Theory]
    [InlineData(UiFont.Game, true, false, UiFont.GameBold)]
    [InlineData(UiFont.Game, true, true, UiFont.GameBoldItalic)]
    [InlineData(UiFont.GameBold, false, true, UiFont.GameBoldItalic)]
    [InlineData(UiFont.GameItalic, false, false, UiFont.GameItalic)]
    [InlineData(UiFont.Default, true, true, UiFont.Default)]   // Kiln's own font has one cut
    public void A_tag_adds_to_the_places_own_cut(UiFont font, bool bold, bool italic, UiFont cut) =>
        Assert.Equal(cut, new TextLetter('a', bold, italic).Font(font));

    [Fact]
    public void A_list_goes_on_under_its_text_and_stays_one_block()
    {
        // the dot and its space are 90 wide; 390 are left: six letters
        var left = Rows(Fit("[left]\u2022 aaaa bbbb", Style(0.5f, 2)));
        Assert.Equal([("\u2022aaaa", 0, 330), ("bbbb", 90, 330)], left);
        var middle = Rows(Fit("\u2022 aaaa bb", Style(0.4f, 2)));  // 384 pixels
        Assert.Equal(("bb", middle[0].Left + 90), (middle[1].Text, middle[1].Left));
        Assert.Equal(384, middle[0].Left + middle[0].Right);
    }

    [Fact]
    public void A_picture_holds_each_paint_and_no_edge_takes_in_another()
    {
        var f = Fit("a[color=#aa3311]b[/color]", Style(0.5f, 1));
        var picture = TextLayout.Picture(f, 1, new Color(42, 26, 16, 128));
        Assert.Equal(f.Width * f.Height * 4, picture.Length);
        for (var i = 0; i < picture.Length; i += 4)
        {
            var x = i / 4 % f.Width;
            if (x < 52) Assert.Equal((42, 26, 16), (picture[i], picture[i + 1], picture[i + 2]));
            else if (x > 58) Assert.Equal((0xaa, 0x33, 0x11), (picture[i], picture[i + 1], picture[i + 2]));
            Assert.True(picture[i + 3] <= 128);
        }
        Assert.Equal((byte)128, picture.Where((_, i) => i % 4 == 3).Max());
    }

    [Fact]
    public void A_place_that_takes_no_tags_shows_them()
    {
        var f = Fit("[b]a[/b]", Style(1, 1) with { Marks = false });
        Assert.Equal("[b]a[/b]", Rows(f)[0].Text);
        Assert.All(f.Glyphs, g => Assert.Equal(UiFont.Game, g.Font));
    }

    // ---- the window's buttons: | marks the caret, or the two ends of what is marked ----

    private static string Do(string marked, Func<string, int, int, TextMarks.Edit> edit)
    {
        var from = marked.IndexOf('|');
        var text = marked.Remove(from, 1);
        var to = text.IndexOf('|');
        if (to >= 0) text = text.Remove(to, 1);
        var e = edit(text, from, to >= 0 ? to : from);
        Assert.InRange(e.From, 0, e.To);
        var s = e.Text.Insert(e.To, "|");
        return e.From == e.To ? s : s.Insert(e.From, "|");
    }

    [Theory]
    [InlineData("a |bc| d", "a [b]|bc|[/b] d")]
    [InlineData("a [b]|bc|[/b] d", "a |bc| d")]
    [InlineData("a |[b]bc[/b]| d", "a |bc| d")]
    [InlineData("a |b[b]c[/b]| d", "a [b]|bc|[/b] d")]       // some of it: all of it
    [InlineData("[b]a|b|c[/b]", "[b]a[/b]|b|[b]c[/b]")]
    [InlineData("a|", "a[b]|[/b]")]
    [InlineData("|", "[b]|[/b]")]
    [InlineData("|[center]a", "[center][b]|[/b]a")]          // the line keeps its place
    [InlineData("[i]a[/|i]", "[i]a[/i][b]|[/b]")]            // never inside a tag
    [InlineData("[b]|[/b]", "[b][b]|[/b][/b]")]
    public void Bold(string before, string after) => Assert.Equal(after, Do(before, (t, a, b) => TextMarks.Toggle(t, a, b, italic: false)));

    [Fact]
    public void Italic() => Assert.Equal("[b]a[i]|b|[/i][/b]", Do("[b]a|b|[/b]", (t, a, b) => TextMarks.Toggle(t, a, b, italic: true)));

    [Theory]
    [InlineData("ab|c\nd", "[right]ab|c\nd")]
    [InlineData("[left]ab|c\nd", "[right]ab|c\nd")]
    [InlineData("a|b\nc|d\ne", "[right]a|b\n[right]c|d\ne")]
    [InlineData("|ab\n|cd", "[right]|ab\n|cd")]             // marked to the start of the next line: not that one
    [InlineData("|", "[right]|")]
    [InlineData("a\n|", "a\n[right]|")]
    public void Align(string before, string after) => Assert.Equal(after, Do(before, (t, a, b) => TextMarks.Align(t, a, b, TextAlign.Right, own: TextAlign.Center)));

    [Fact]
    public void The_places_own_way_needs_no_tag_and_the_buttons_know_how_a_line_stands()
    {
        Assert.Equal("ab|c", Do("[right]ab|c", (t, a, b) => TextMarks.Align(t, a, b, TextAlign.Center, own: TextAlign.Center)));
        Assert.Equal(TextAlign.Center, TextMarks.AlignOf("a\n[right]b", 0, 0, TextAlign.Center));
        Assert.Equal(TextAlign.Right, TextMarks.AlignOf("a\n[right]b", 9, 9, TextAlign.Center));
        Assert.Null(TextMarks.AlignOf("a\n[right]b", 0, 10, TextAlign.Center));
    }

    [Theory]
    [InlineData("a|b", "\u2022 a|b")]
    [InlineData("\u2022 a|b", "a|b")]
    [InlineData("|", "\u2022 |")]
    [InlineData("|a\n\nb|", "|\u2022 a\n\n\u2022 b|")]        // an empty line between gets none
    [InlineData("|\u2022 a\n\u2022 b|", "|a\nb|")]
    [InlineData("|\u2022 a\nb|", "|\u2022 a\n\u2022 b|")]
    [InlineData("[right]a|b", "[right]\u2022 a|b")]
    public void List(string before, string after) => Assert.Equal(after, Do(before, TextMarks.List));

    [Theory]
    [InlineData("a |bc| d", "a [color=#aa3311]|bc|[/color] d")]
    [InlineData("a\nb|c\nd", "a\n[color=#aa3311]b|c[/color]\nd")]    // nothing marked: the caret's line
    [InlineData("[color=#00ff00]a|b|c[/color]", "[color=#00ff00]a[/color][color=#aa3311]|b|[/color][color=#00ff00]c[/color]")]
    public void Paint(string before, string after)
    {
        Assert.Equal(after, Do(before, (t, a, b) => TextMarks.Paint(t, a, b, Rust)));
        var text = after.Replace("|", "");
        var at = after.IndexOf('|');
        Assert.Equal(Rust, TextMarks.PaintOf(text, at, at + (after.LastIndexOf('|') > at ? 1 : 0)));
    }

    [Fact]
    public void As_the_sign_takes_the_paint_away() =>
        Assert.Equal("a|b\nc", Do("[color=#aa3311]a|b[/color]\nc", (t, a, b) => TextMarks.Paint(t, a, b, null)));

    [Fact]
    public void No_button_ever_loses_a_letter()
    {
        var random = new Random(11);
        string[] parts = ["[b]", "[/b]", "[i]", "[/i]", "[color=#aa3311]", "[/color]", "[center]", "a", "bc ", "\n", "\u2022 ", "\U0001f600"];
        for (var n = 0; n < 6000; n++)
        {
            var text = string.Concat(Enumerable.Range(0, random.Next(0, 16)).Select(_ => parts[random.Next(parts.Length)]));
            int a = random.Next(text.Length + 1), b = random.Next(a, text.Length + 1);
            var before = TextMarks.Read(text).Plain;
            if (before.Contains('[')) continue;
            foreach (var e in new[] { TextMarks.Toggle(text, a, b, n % 2 == 0), TextMarks.Align(text, a, b, (TextAlign)(n % 3), TextAlign.Center),
                TextMarks.Paint(text, a, b, n % 2 == 0 ? Rust : null) })
            {
                Assert.Equal(before, TextMarks.Read(e.Text).Plain);
                Assert.True(0 <= e.From && e.From <= e.To && e.To <= e.Text.Length);
            }
            var listed = TextMarks.List(text, a, b);
            Assert.Equal(before.Replace("\u2022 ", ""), TextMarks.Read(listed.Text).Plain.Replace("\u2022 ", ""));
            Assert.True(0 <= listed.From && listed.From <= listed.To && listed.To <= listed.Text.Length);
        }
    }
}
