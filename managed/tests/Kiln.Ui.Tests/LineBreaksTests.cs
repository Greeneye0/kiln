// SPDX-License-Identifier: MIT
// Japanese and Chinese text has no spaces: it wraps between its characters, by the rules for what may start and end a line.
// Before, such a paragraph went to a new line only at the few spaces around Latin words, and its end was cut with "…".
using Xunit;

namespace Kiln.UiTests;

public sealed class LineBreaksTests
{
    // a wide character is two columns, everything else one
    private static float Width(string s) => s.EnumerateRunes().Sum(r => r.Value >= 0x2E80 && r.Value is < 0xAC00 or > 0xD7A3 && r.Value != '…' ? 2 : 1);

    private const string Japanese = "Embervale が用意しているウィンドウです。開くと、サーバーの設定（プレイヤー用）が表示されます。";
    private const string Chinese = "服务器提供的窗口。打开后，你会看到“玩家设置”——以及 Kiln 的说明。";

    [Theory]
    [InlineData(Japanese)]
    [InlineData(Chinese)]
    public void EveryWrapFillsItsLinesAndLosesNothing(string text)
    {
        foreach (var width in new[] { 12f, 20f, 31f, 44f })
        {
            IReadOnlyList<string>[] wraps =
            [
                TextFit.Wrap(text, width, Width), [.. SettingsText.Wrap(text, width, Width)], UiTooltipWrap.Wrap([text], width, Width),
            ];
            foreach (var lines in wraps)
            {
                Assert.All(lines, l => Assert.True(Width(l) <= width, $"'{l}' is {Width(l)} wide for {width}"));
                Assert.Equal(text.Replace(" ", ""), string.Concat(lines).Replace(" ", ""));
                Assert.All(lines, l => Assert.DoesNotContain(l[0], "、。，）”—ょっーィ"));
                Assert.All(lines, l => Assert.DoesNotContain(l[^1], "（“"));
                // no line but the last is half empty: a mark or a Latin word moves down with a few characters at the most
                Assert.All(lines.SkipLast(1), l => Assert.True(Width(l) >= width - 10, $"'{l}' leaves too much of {width}"));
            }
        }
    }

    [Fact]
    public void ALatinWordInsideTheTextStaysWhole()
    {
        var lines = TextFit.Wrap("設定はKiln.Uiで変更できます", 10, Width);
        Assert.Contains(lines, l => l.Contains("Kiln.Ui"));
    }

    /// <summary>A Latin name wider than the line is cut or split as any long word; the text after it goes on on the next line (it
    /// was cut away with the name).</summary>
    [Fact]
    public void WhatFollowsANameTooLongForTheLineIsStillShown()
    {
        const string text = "設定はKilnConfigurationで変更できます。";
        Assert.Equal(["設定は", "KilnConfi…", "で変更でき", "ます。"], TextFit.Wrap(text, 10, Width));
        Assert.Equal(["設定は", "KilnConfiguration", "で変更でき", "ます。"], SettingsText.Wrap(text, 10, Width));
        Assert.Equal(["設定は", "KilnConfig", "uration", "で変更でき", "ます。"], UiTooltipWrap.Wrap([text], 10, Width));
        // at the text's end nothing follows: no empty line
        Assert.Equal(["設定は", "KilnConfi…"], TextFit.Wrap("設定はKilnConfiguration", 10, Width));
    }

    [Theory]
    [InlineData("Kiln\u00a0の")]    // a no-break space
    [InlineData("設\u2060定")]       // a word joiner
    [InlineData("ｶﾞ")]              // half-width kana with its voicing mark
    [InlineData("ｼｬ")]              // ... and a small one
    public void NoLineEndsWhereTheTextIsHeldTogether(string word) => Assert.Empty(LineBreaks.Places(word));

    [Fact]
    public void AFullWidthSpaceStaysAtTheLinesEnd() => Assert.Equal([1, 3], LineBreaks.Places("設定\u3000名"));

    [Fact]
    public void NewLinesAndEmptyTextStay()
    {
        Assert.Equal(["設定", "", "名前"], TextFit.Wrap("設定\n\n名前", 10, Width));
        Assert.Equal(["設定", "", "名前"], SettingsText.Wrap("設定\r\n\r\n名前", 10, Width));
        Assert.Equal([""], TextFit.Wrap("", 10, Width));
        Assert.Empty(SettingsText.Wrap("", 10, Width));
    }

    [Theory]
    [InlineData("supercalifragilistic")]
    [InlineData("don’t")]
    [InlineData("настройки")]
    [InlineData("설정을")]  // Korean breaks at its spaces
    [InlineData("「あ」")]
    [InlineData("か\u3099")]  // a mark drawn on the letter before it
    [InlineData("")]
    public void AWordWithoutAPlaceToBreakHasNone(string word) => Assert.Empty(LineBreaks.Places(word));

    [Fact]
    public void ABreakNeverSplitsACharacter() =>
        Assert.Equal([2, 4], LineBreaks.Places("\U00020BB7\U00020BB7\U00020BB7"));

    [Fact]
    public void KoreanAndLatinWrapAsBefore()
    {
        Assert.Equal(["서버 설정을", "여기에서", "바꿉니다"], TextFit.Wrap("서버 설정을 여기에서 바꿉니다", 7, Width));
        Assert.Equal(["one two", "three"], TextFit.Wrap("one two three", 7, Width));
    }

    [Fact]
    public void ALineTooNarrowForOneCharacterEnds()
    {
        Assert.NotEmpty(TextFit.Wrap("設定", 1, Width));
        Assert.Equal("設定", string.Concat(UiTooltipWrap.Wrap(["設定"], 1, Width)));
        Assert.Equal("設定", string.Concat(SettingsText.Wrap("設定", 0, Width)));
    }
}

public sealed class HudFitTests
{
    [Fact]
    public void WordsThatFitKeepTheirSize()
    {
        Assert.Equal(24, TextFit.SizeFor(200, 274, 24, 20));
        Assert.Equal((21f, false), HudFit.Switches(140, 40, 344, 1, 21));
    }

    [Fact]
    public void LongerWordsGetSmallerAndThenALineEach()
    {
        Assert.Equal(22, TextFit.SizeFor(290, 274, 24, 20));
        Assert.Equal(20, TextFit.SizeFor(900, 274, 24, 20));  // the caller cuts the rest
        // Russian: 148 + 101 at 21 units, 228 pixels for both
        Assert.Equal((19f, false), HudFit.Switches(148, 101, 344, 1, 21));
        Assert.Equal((21f, true), HudFit.Switches(230, 120, 344, 1, 21));
        // a line each, and the longer one is still wider than its line
        Assert.Equal((18f, true), HudFit.Switches(340, 120, 344, 1, 21));
        // a word of one character: the switch is 80 units wide all the same (native kToggleMinW)
        Assert.Equal((19f, false), HudFit.Switches(212, 10, 344, 1, 21));
        // at twice the size everything is twice as wide
        Assert.Equal((19f, false), HudFit.Switches(296, 202, 688, 2, 21));
    }

    [Fact]
    public void NoSizeYetIsNotDividedBy() => Assert.Equal((0f, true), HudFit.Switches(300, 300, 344, 1, 0));
}
