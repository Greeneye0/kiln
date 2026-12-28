// SPDX-License-Identifier: MIT
// The text code of a UI layout: what goes in comes out, how long it is, and that no text from a stranger does more than get a
// "no" (cut, changed, blown up, from a newer Kiln, wrong kinds, 100,000 entries, noise).
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Xunit;
using Xunit.Abstractions;

namespace Kiln.UiLayoutTests;

public sealed class UiLayoutCodeTests(ITestOutputHelper output)
{
    internal static UiLayoutData Sample(int windows = 3, int panels = 3, string name = "Raid évening \U0001f525")
    {
        var random = new Random(7);
        float Part() => (float)Math.Round(random.NextDouble(), 6);
        string[] mods = ["storage-terminal", "damage-meter", "shared-markers", "auto-loot", "holster"];
        string[] things = ["search", "main", "settings", "list", "details", "graph", "history", "preview"];
        var w = new Dictionary<(string Mod, bool Window, string Id), UiPlacements.Entry?>();
        for (var i = 0; i < windows; i++)
            w[(mods[i % mods.Length], i % 3 != 0, $"{things[i % things.Length]}-{i / things.Length}")] =
                new UiPlacements.Entry(Part(), Part(), 200 + random.Next(900), 150 + random.Next(600))
                {
                    Anchor = i % 2 == 0 ? (Part(), Part(), 0, 0) : null,
                };
        var p = new Dictionary<HudPanelKey, LayoutPiece?>();
        foreach (var k in UiLayoutCode.Known) p[k] = null;
        p[new("@kiln", "game-vitals")] = new LayoutPiece(new(HudAnchor.TopLeft, 1204.25f, -310, 1.25f), 0.5f);
        p[new("@kiln", "game-compass")] = new LayoutPiece(new(HudAnchor.TopLeft, 0, 0, 1, true));
        p[new("@kiln", "hud-lines-TopRight")] = new LayoutPiece(new(HudAnchor.TopRight, -24, 110));
        for (var i = 0; i < panels; i++)
            p[new(mods[i % mods.Length], $"{things[i % things.Length]}-hud{i / things.Length}")] = i % 5 == 4 ? null
                : new LayoutPiece(new((HudAnchor)(i % 9), random.Next(-900, 900) + 0.5f, random.Next(-500, 500), i % 3 == 0 ? 1.4f : 1, i % 4 == 1));
        return new UiLayoutData
        {
            Name = name, Width = 1920, Windows = w, Pieces = p,
            Bars = new BarsPlace(new(120, -40, false, 0.5f), new(0, 0, true), default, new(HudBar.Mana, HudBar.Stamina, HudBar.Health), true),
        };
    }

    private static void Same(UiLayoutData a, UiLayoutData b)
    {
        Assert.Equal(a.Name, b.Name);
        Assert.Equal(a.Width, b.Width);
        Assert.Equal(a.Bars, b.Bars);
        Assert.Equal(a.Pieces.Count, b.Pieces.Count);
        foreach (var (k, p) in a.Pieces) Assert.Equal(p, b.Pieces[k]);
        Assert.Equal(a.Windows.Count, b.Windows.Count);
        foreach (var (k, e) in a.Windows)
        {
            var (x, y) = (e!.Value, b.Windows[k]!.Value);
            // finer than half a pixel on a 3840 wide display
            Assert.InRange(Math.Abs(x.X - y.X) * 3840, 0, 0.5);
            Assert.InRange(Math.Abs(x.Y - y.Y) * 2160, 0, 0.5);
            Assert.Equal((x.Width, x.Height, x.Anchor is null), (y.Width, y.Height, y.Anchor is null));
            if (x.Anchor is { } p && y.Anchor is { } q)
            {
                Assert.Equal((p.PivotX, p.PivotY), (q.PivotX, q.PivotY));
                Assert.InRange(Math.Abs(p.X - q.X) * 3840, 0, 0.5);
                Assert.InRange(Math.Abs(p.Y - q.Y) * 2160, 0, 0.5);
            }
        }
    }

    private static string Code(UiLayoutData l) => Assert.IsType<string>(UiLayoutCode.Write(l));

    private static UiLayoutCodeProblem Problem(string? text)
    {
        Assert.Null(UiLayoutCode.Read(text, out var problem));
        return problem;
    }

    // A code around any content, with the sum that content needs: what somebody who knows the format could make.
    private static string Forge(byte[] content, string prefix = UiLayoutCode.Prefix)
    {
        using var packed = new MemoryStream();
        packed.Write(SHA256.HashData(content).AsSpan(0, 3));
        using (var b = new BrotliStream(packed, CompressionLevel.SmallestSize, leaveOpen: true)) b.Write(content);
        return prefix + Convert.ToBase64String(packed.ToArray()).TrimEnd('=');
    }

    [Fact]
    public void A_layout_comes_back_from_its_code_as_it_was()
    {
        var l = Sample(12, 14);
        var code = Code(l);
        Same(l, UiLayoutCode.Read(code, out var problem)!);
        Assert.Equal(UiLayoutCodeProblem.None, problem);
        Assert.StartsWith("KILNUI1:", code);
        Assert.Equal(code, Code(l));  // the same layout is the same code
        Assert.Equal(code, Code(UiLayoutCode.Read(code, out _)!));
        // nothing a chat would turn into something else: no underscore, star, tilde, bar, backtick, bracket or space
        Assert.Matches("^KILNUI1:[A-Za-z0-9+/]+$", code);
    }

    [Fact]
    public void Forty_entries_fit_into_one_chat_message()
    {
        // 20 windows and 20 pieces that are not where they belong: 17 of mods and 3 of the game's own
        var l = Sample(20, 21);
        Assert.Equal(20, l.Windows.Count);
        Assert.Equal(20, l.Pieces.Count(p => p.Value is not null));
        var code = Code(l);
        output.WriteLine($"a code with 40 entries: {code.Length} characters");
        Assert.InRange(code.Length, 1, 1000);
        output.WriteLine($"a code with 5 entries: {Code(Sample(1, 1)).Length}, with 100: {Code(Sample(60, 47)).Length}, " +
                         $"an empty one: {Code(new UiLayoutData { Name = "Layout 1" }).Length}");
    }

    [Fact]
    public void An_empty_layout_and_the_edges_of_every_number_come_back()
    {
        var empty = new UiLayoutData { Name = "Layout 1" };
        Same(empty, UiLayoutCode.Read(Code(empty), out _)!);
        var wide = new UiLayoutData
        {
            Name = new string('m', 40), Width = UiLayoutData.MaxWidth,
            Windows = new Dictionary<(string Mod, bool Window, string Id), UiPlacements.Entry?>
            {
                [("a", true, new string('i', 256))] = new UiPlacements.Entry(0, 1, 1, 100000) { Anchor = (1, 0, 1, 0.5f) },
                [("a", false, "same id")] = new UiPlacements.Entry(0.5f, 0.5f, 3, 4),
                [("a", true, "same id")] = new UiPlacements.Entry(0.25f, 0.75f, 5, 6),
            },
            Pieces = new Dictionary<HudPanelKey, LayoutPiece?>
            {
                [UiLayoutCode.Known[^1]] = new LayoutPiece(new(HudAnchor.BottomRight, -4000, 4000, 0.5f, true), -1),
                [new("Ünïcode", "\u00fc\U0001f525")] = new LayoutPiece(new(HudAnchor.Center, 0.25f, -0.25f, 100)),
            },
            Bars = new BarsPlace(new(-4000, 4000, true, -1), new(4000, -4000, false, 1), default, BarOrder.Default, false),
        };
        Same(wide, UiLayoutCode.Read(Code(wide), out _)!);
    }

    [Fact]
    public void Numbers_no_screen_has_still_make_a_code_that_can_be_read()
    {
        var odd = new UiLayoutData
        {
            Name = "\u202e\t \n", Width = float.PositiveInfinity,
            Windows = new Dictionary<(string Mod, bool Window, string Id), UiPlacements.Entry?>
            {
                [("m", true, "far")] = new UiPlacements.Entry(1e30f, -1e30f, 1e30f, 0.001f),
                [("m", true, "nan")] = new UiPlacements.Entry(float.NaN, 0, 1, 1),
                [("m", true, "bad\nid")] = new UiPlacements.Entry(0, 0, 1, 1),
                [("m", true, "none")] = null,
            },
            Pieces = new Dictionary<HudPanelKey, LayoutPiece?>
            {
                [new("m", "far")] = new LayoutPiece(new(HudAnchor.Center, 1e30f, -1e30f, 1e-30f), 5),
                [new("m", "\ud800")] = null,
            },
        };
        var back = UiLayoutCode.Read(Code(odd), out var problem)!;
        Assert.Equal(UiLayoutCodeProblem.None, problem);
        Assert.Equal("Layout", back.Name);
        Assert.Equal(["far"], back.Windows.Keys.Select(k => k.Id));
        Assert.Equal(["far"], back.Pieces.Keys.Select(k => k.Id));
        Assert.True(back.Windows.Values.All(e => e is { Width: >= 1, Height: >= 1 } v && float.IsFinite(v.X) && float.IsFinite(v.Y)));
    }

    [Fact]
    public void The_known_pieces_are_the_ones_the_game_has_in_an_order_that_never_changes()
    {
        // the place in the list is what a code holds: a new piece goes to the end, none ever moves
        Assert.Equal("game-vitals game-buffs game-hotbar game-compass game-shroud game-quests game-oxygen game-loot game-boss game-chat " +
                     "game-notifications game-multitool game-stamina_ring hud-lines-TopLeft hud-lines-TopCenter hud-lines-TopRight " +
                     "hud-lines-MiddleLeft hud-lines-Center hud-lines-MiddleRight hud-lines-BottomLeft hud-lines-BottomCenter " +
                     "hud-lines-BottomRight", string.Join(' ', UiLayoutCode.Known.Select(k => k.Id)));
        Assert.All(UiLayoutCode.Known, k => Assert.Equal("@kiln", k.Mod));
        Assert.Equal(HudPanels.LayoutPartKeys.Concat(HudPanels.LineBoxKeys).ToHashSet(), UiLayoutCode.Known.ToHashSet());
        Assert.InRange(UiLayoutCode.Known.Length, 1, 24);
    }

    [Theory]
    [InlineData("my HUD, try it: {0} have fun")]
    [InlineData("```\n{0}\n```")]
    [InlineData("KILNUI is great. `{0}`")]
    [InlineData("  \r\n{0}\r\n")]
    [InlineData("KILNUI0:abcd {0}")]
    public void The_code_is_found_between_other_words(string around)
    {
        var l = Sample();
        Same(l, UiLayoutCode.Read(string.Format(around, Code(l)), out _)!);
    }

    [Fact]
    public void A_code_a_chat_broke_into_lines_is_read()
    {
        var l = Sample(20, 20);
        var code = Code(l);
        Same(l, UiLayoutCode.Read(string.Join("\r\n", code.Chunk(60).Select(c => new string(c))), out _)!);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("hello")]
    [InlineData("KILNUI")]
    [InlineData("KILNUI:abc")]
    [InlineData("kilnui1:abcd")]
    [InlineData("https://example.com/?a=1")]
    public void A_text_without_a_code_is_no_code(string? text) => Assert.Equal(UiLayoutCodeProblem.NoCode, Problem(text));

    [Theory]
    [InlineData("KILNUI2:abcd")]
    [InlineData("KILNUI99999999999999999999:abcd")]
    public void A_newer_kilns_code_says_so(string text) => Assert.Equal(UiLayoutCodeProblem.Newer, Problem(text));

    [Fact]
    public void Every_cut_and_every_changed_letter_is_found()
    {
        var code = Code(Sample());
        for (var i = UiLayoutCode.Prefix.Length; i < code.Length; i++) Assert.Equal(UiLayoutCodeProblem.Damaged, Problem(code[..i]));
        var random = new Random(3);
        const string letters = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
        for (var i = UiLayoutCode.Prefix.Length; i < code.Length; i++)
        {
            char c;
            do c = letters[random.Next(64)]; while (c == code[i]);
            var changed = code[..i] + c + code[(i + 1)..];
            // the last letter has bits that say nothing, so a change there may be none
            if (UiLayoutCode.Read(changed, out var problem) is { } same) Same(Sample(), same);
            else Assert.True(problem is UiLayoutCodeProblem.Damaged or UiLayoutCodeProblem.TooLarge, $"{i}: {problem}");
        }
        Assert.Equal(UiLayoutCodeProblem.Damaged, Problem(code + "AAAA"));
    }

    [Fact]
    public void Contents_that_are_not_right_are_refused_whatever_their_sum_says()
    {
        var good = UiLayoutCode.Content(Sample())!;
        Assert.NotNull(UiLayoutCode.Read(Forge(good), out _));  // the forger's codes are read as ours are
        for (var i = 0; i < good.Length; i++) Assert.Equal(UiLayoutCodeProblem.Damaged, Problem(Forge(good[..i])));
        Assert.Equal(UiLayoutCodeProblem.Damaged, Problem(Forge([.. good, 0])));
        // any byte changed: refused, or a layout whose every value is one a layout can hold
        var random = new Random(11);
        var read = 0;
        for (var i = 0; i < 20_000; i++)
        {
            var bad = (byte[])good.Clone();
            for (var n = random.Next(1, 4); n > 0; n--) bad[random.Next(bad.Length)] = (byte)random.Next(256);
            if (UiLayoutCode.Parse(bad) is not { } l) continue;
            read++;
            Sound(l);
        }
        Assert.InRange(read, 1, 19_999);
    }

    [Fact]
    public void Noise_is_refused_and_throws_nothing()
    {
        var random = new Random(5);
        for (var i = 0; i < 20_000; i++)
        {
            var noise = new byte[random.Next(0, 200)];
            random.NextBytes(noise);
            if (UiLayoutCode.Parse(noise) is { } l) Sound(l);
            if (i % 10 == 0) Assert.NotEqual(UiLayoutCodeProblem.None, Problem(UiLayoutCode.Prefix + Convert.ToBase64String(noise)));
        }
        var chars = new char[5000];
        for (var i = 0; i < chars.Length; i++) chars[i] = (char)random.Next(0x10000);
        Problem(new string(chars));
        Problem(UiLayoutCode.Prefix + new string(chars));
    }

    private static void Sound(UiLayoutData l)
    {
        Assert.InRange(l.Name.Length, 1, UiLayoutData.MaxName);
        Assert.InRange(l.Windows.Count + l.Pieces.Count, 0, UiLayoutCode.MaxEntries + UiLayoutCode.Known.Length);
        foreach (var (k, e) in l.Windows)
        {
            Assert.True(HudLayouts.ValidId(k.Mod) && HudLayouts.ValidId(k.Id));
            Assert.True(e is { Width: > 0, Height: > 0 } v && float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Width) && float.IsFinite(v.Height));
        }
        foreach (var (k, p) in l.Pieces)
        {
            Assert.True(HudLayouts.ValidId(k.Mod) && HudLayouts.ValidId(k.Id));
            if (p is { } v) Assert.True(HudLayout.Valid(v.Layout) && UiLayoutData.IsFollow(v.Follow));
        }
        if (l.Bars is { } b) Assert.True(b.IsValid);
    }

    [Fact]
    public void A_text_that_would_blow_up_is_too_large_and_costs_no_memory()
    {
        // 64 MB of zeros pack into less than a hundred bytes
        var bomb = Forge(new byte[64 * 1024 * 1024]);
        Assert.InRange(bomb.Length, 1, 2000);
        var before = GC.GetAllocatedBytesForCurrentThread();
        Assert.Equal(UiLayoutCodeProblem.TooLarge, Problem(bomb));
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 2_000_000);
        Assert.Equal(UiLayoutCodeProblem.TooLarge, Problem(UiLayoutCode.Prefix + new string('A', UiLayoutCode.MaxCode + 1)));
        // far past what is looked at: no code in the part that is
        Assert.Equal(UiLayoutCodeProblem.NoCode, Problem(new string(' ', 50_000_000) + UiLayoutCode.Prefix + "AAAA"));
    }

    [Fact]
    public void A_hundred_thousand_entries_are_neither_written_nor_read()
    {
        var many = new UiLayoutData
        {
            Name = "many",
            Windows = Enumerable.Range(0, 100_000).ToDictionary(i => ("m", true, i.ToString()), _ => (UiPlacements.Entry?)new UiPlacements.Entry(0, 0, 1, 1)),
        };
        Assert.Null(UiLayoutCode.Write(many));
        // name, no width, no known piece, one mod "m", no screens, 100,000 windows with ids of one letter
        byte[] head = [1, (byte)'x', 0, 0, 0, 0, 0, 0, 0, 1, 1, (byte)'m', 0, 0xa0, 0x8d, 0x06];
        Assert.Equal(UiLayoutCodeProblem.Damaged, Problem(Forge([.. head, .. Enumerable.Repeat(new byte[] { 1, (byte)'a' }, 100_000).SelectMany(b => b)])));
        // as many as a code takes do go through
        var most = many with { Windows = many.Windows.Take(UiLayoutCode.MaxEntries).ToDictionary() };
        Same(most, UiLayoutCode.Read(Code(most), out _)!);
    }

    [Fact]
    public void The_same_window_or_panel_twice_is_refused()
    {
        // name x; mod m with no screens, two windows "a", no panels; two windows' numbers; no bars
        byte[] window = [0, 0, 0, 1, 1];
        byte[] twice = [1, (byte)'x', 0, 0, 0, 0, 0, 0, 0, 1, 1, (byte)'m', 0, 2, 1, (byte)'a', 1, (byte)'a', 0, .. window, .. window, 0];
        Assert.Null(UiLayoutCode.Parse(twice));
        twice[17] = (byte)'b';
        Assert.NotNull(UiLayoutCode.Parse(twice));
        // a known piece spelled out by name beside its own bit
        byte[] text = Encoding.UTF8.GetBytes("game-vitals");
        byte[] spelled = [1, (byte)'x', 0, 0, 0, 0, 0, 0, 0, 1, 5, .. Encoding.UTF8.GetBytes("@kiln"), 0, 0, 1, (byte)text.Length, .. text, 0x80, 0];
        Assert.Null(UiLayoutCode.Parse(spelled));
    }

    [Theory]
    [InlineData("  Raid \t night ", "Raid night")]
    [InlineData("a\u0000b\u202ec\u200bd", "a bcd")]
    [InlineData("\ud800x", "x")]
    [InlineData("  \r\n ", null)]
    [InlineData(null, null)]
    public void A_name_is_one_clean_line(string? name, string? clean) => Assert.Equal(clean, UiLayoutData.CleanName(name));

    [Fact]
    public void A_long_name_is_cut_between_letters()
    {
        Assert.Equal(new string('x', 40), UiLayoutData.CleanName(new string('x', 5_000_000)));
        Assert.Equal(new string('x', 39), UiLayoutData.CleanName(new string('x', 39) + "\U0001f525"));
    }
}
