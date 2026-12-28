// SPDX-License-Identifier: MIT
// The box for a colour's code under the colour picker (UiColorCode, since 0.2.0-dev.33.42): what counts as a colour, that a wrong text
// changes nothing and is marked, that a pasted code counts at once, and that a controller gets the letter board.
using Kiln.FakeUi;
using Xunit;

#pragma warning disable KILNX033 // the letter board

namespace Kiln.UiColorCodeT;

[Collection(UiSerial.Name)]
public sealed class UiColorCodeTests
{
    private static readonly Color Now = new(1, 2, 3, 77);

    [Theory]
    [InlineData("#1E90FF", 0x1E, 0x90, 0xFF)]
    [InlineData("1e90ff", 0x1E, 0x90, 0xFF)]
    [InlineData("  #1e90FF\t", 0x1E, 0x90, 0xFF)]
    [InlineData("#19f", 0x11, 0x99, 0xFF)]
    [InlineData("19F", 0x11, 0x99, 0xFF)]
    [InlineData("30, 144, 255", 30, 144, 255)]
    [InlineData("30,144,255", 30, 144, 255)]
    [InlineData(" 0 ,0 , 007 ", 0, 0, 7)]
    public void A_code_is_read_and_keeps_the_alpha(string text, int r, int g, int b)
    {
        foreach (var alpha in new[] { false, true })
        {
            Assert.True(UiColorCode.TryParse(text, Now, alpha, out var c));
            Assert.Equal(new Color((byte)r, (byte)g, (byte)b, 77), c);
        }
    }

    [Theory]
    [InlineData("#1E90FF80", 0x80)]
    [InlineData("1e90ff00", 0)]
    [InlineData("30, 144, 255, 128", 128)]
    public void An_alpha_is_read_only_where_the_colour_has_one(string text, int a)
    {
        Assert.True(UiColorCode.TryParse(text, Now, true, out var c));
        Assert.Equal(new Color(0x1E, 0x90, 0xFF, (byte)a), c);
        Assert.False(UiColorCode.TryParse(text, Now, false, out c));
        Assert.Equal(Now, c);
    }

    [Theory]
    [InlineData("")]
    [InlineData("#")]
    [InlineData("#12")]
    [InlineData("#12345")]
    [InlineData("#1234567")]
    [InlineData("#GG0000")]
    [InlineData("##123456")]
    [InlineData("1E 90 FF")]
    [InlineData("256, 0, 0")]
    [InlineData("-1, 0, 0")]
    [InlineData("1.5, 0, 0")]
    [InlineData("1, 2")]
    [InlineData("1, 2, ")]
    [InlineData("1, 2, 3, 4, 5")]
    [InlineData("blue")]
    [InlineData("１２３")]
    public void Anything_else_is_no_colour(string text)
    {
        foreach (var alpha in new[] { false, true })
        {
            Assert.False(UiColorCode.TryParse(text, Now, alpha, out var c));
            Assert.Equal(Now, c);
        }
    }

    [Fact]
    public void Four_digits_are_the_short_form_with_an_alpha()
    {
        Assert.True(UiColorCode.TryParse("#19F8", Now, true, out var c));
        Assert.Equal(new Color(0x11, 0x99, 0xFF, 0x88), c);
        Assert.False(UiColorCode.TryParse("#19F8", Now, false, out _));
    }

    [Fact]
    public void What_the_box_shows_reads_back_as_the_same_colour()
    {
        Assert.Equal("#01020A", UiColorCode.Format(new Color(1, 2, 10, 77), false));
        Assert.Equal("#01020A4D", UiColorCode.Format(new Color(1, 2, 10, 77), true));
        Assert.Equal("#01020A", UiColorCode.Format(new Color(1, 2, 10), true));
        for (var i = 0; i < 256; i++)
        {
            var c = new Color((byte)i, (byte)(255 - i), (byte)(i * 7), (byte)i);
            Assert.True(UiColorCode.TryParse(UiColorCode.Format(c, true), c, true, out var back));
            Assert.Equal(c, back);
        }
    }

    [Fact]
    public void A_bar_keeps_the_alpha_it_had_until_a_code_names_another()
    {
        var shown = BarColors.Shown(0x102030_00);  // none: the game's
        Assert.Equal(255, shown.A);
        Assert.Equal(0x405060_00u, BarColors.Picked(new Color(0x40, 0x50, 0x60, 255), shown, 0x102030_00));
        Assert.Equal(0x405060_80u, BarColors.Picked(new Color(0x40, 0x50, 0x60, 0x80), shown, null));
        shown = BarColors.Shown(0x102030_80);
        Assert.Equal(0x405060_80u, BarColors.Picked(new Color(0x40, 0x50, 0x60, 0x80), shown, 0x102030_80));
        Assert.Equal(0x405060_FFu, BarColors.Picked(new Color(0x40, 0x50, 0x60, 255), shown, 0x102030_80));
    }
}

/// <summary>The box on the test kiln.ui table.</summary>
[Collection(UiSerial.Name)]
public sealed unsafe class UiColorCodeBoxTests : IDisposable
{
    private readonly IKilnBackend _previous = Backend.Current;
    private readonly UiDraw _ui = new();
    private static int _made;
    private readonly string _id = "code" + ++_made;  // a picker of its own for each test: its state is kept by id
    private Color _color = new(200, 10, 10, 90);

    public UiColorCodeBoxTests()
    {
        FakeUiTable.Install();
        Backend.Current = new FakeUiTable.Backend();
        UiNative.ResetForTests();
        UiLetterBoard.ResetForTests();
        FakeUiTable.FieldLabel = "##code";
    }

    public void Dispose()
    {
        UiLetterBoard.ResetForTests();
        UiNative.ResetForTests();
        Backend.Current = _previous;
        FakeUiTable.Free();
    }

    // one frame: the player is in the box or not, and the text they leave in it (null: untouched)
    private bool Frame(bool inside, string? types = null, bool alpha = false)
    {
        FakeUiTable.Item.Active = inside ? (byte)1 : (byte)0;
        FakeUiTable.Type = _ => types;
        return alpha ? _ui.ColorPickerWithAlpha(_id, ref _color, size: 160) : _ui.ColorPicker(_id, ref _color, size: 160);
    }

    private static string Shown => FakeUiTable.Fields[^1].Text;

    [Fact]
    public void It_shows_the_colour_and_follows_it()
    {
        Assert.False(Frame(false));
        Assert.Equal("#C80A0A", Shown);
        _color = new Color(0, 0, 255, 90);
        Assert.False(Frame(false));
        Assert.Equal("#0000FF", Shown);
        Assert.False(Frame(false, alpha: true));
        Assert.Equal("#0000FF5A", Shown);
        Assert.False(Frame(false));
        Assert.Equal("#0000FF", Shown);
    }

    [Fact]
    public void A_pasted_code_counts_at_once_and_a_short_one_when_the_player_is_done()
    {
        Frame(true);
        Assert.True(Frame(true, "#1E90FF"));
        Assert.Equal(new Color(0x1E, 0x90, 0xFF, 90), _color);
        Assert.False(Frame(false));
        Assert.Equal("#1E90FF", Shown);

        Frame(true);
        Assert.False(Frame(true, "#0f0"));  // may still become #0f0000
        Assert.True(Frame(false));
        Assert.Equal(new Color(0, 255, 0, 90), _color);
        Assert.False(Frame(false));
        Assert.Equal("#00FF00", Shown);

        Frame(true);
        Assert.False(Frame(true, "30, 144, 255"));
        Assert.True(Frame(false));
        Assert.Equal(new Color(30, 144, 255, 90), _color);
    }

    [Fact]
    public void A_wrong_text_changes_nothing_stays_and_is_explained_until_it_is_put_right()
    {
        Frame(true);
        FakeUiTable.Texts.Clear();
        Assert.False(Frame(true, "#12zz"));
        Assert.DoesNotContain(KilnText.T("colorcode.wrong"), FakeUiTable.Texts);  // not while the player still types
        Assert.False(Frame(false));
        Assert.Contains(KilnText.T("colorcode.wrong"), FakeUiTable.Texts);
        Assert.False(Frame(false));
        Assert.Equal("#12zz", Shown);
        Assert.Equal(new Color(200, 10, 10, 90), _color);

        // another colour, picked or set by the mod: the box shows that one, and nothing is wrong any more
        _color = new Color(1, 2, 3, 90);
        FakeUiTable.Texts.Clear();
        Assert.False(Frame(false));
        Assert.Equal("#010203", Shown);
        Assert.DoesNotContain(KilnText.T("colorcode.wrong"), FakeUiTable.Texts);

        // an emptied box goes back to the colour
        Frame(true);
        Frame(true, "  ");
        Assert.False(Frame(false));
        Frame(false);
        Assert.Equal("#010203", Shown);
    }

    [Fact]
    public void An_alpha_is_taken_only_by_the_picker_that_has_one()
    {
        Frame(true, alpha: true);
        Assert.Equal("#C80A0A5A", Shown);
        Assert.True(Frame(true, "#1E90FF80", alpha: true));
        Assert.Equal(new Color(0x1E, 0x90, 0xFF, 0x80), _color);
        Frame(false, alpha: true);

        Frame(true);
        Assert.False(Frame(true, "#00000000"));
        Assert.False(Frame(false));
        Assert.Equal(new Color(0x1E, 0x90, 0xFF, 0x80), _color);
    }

    [Fact]
    public void Leaving_an_untouched_box_changes_nothing()
    {
        Frame(true);
        Assert.False(Frame(false));
        Assert.Equal(new Color(200, 10, 10, 90), _color);
    }

    [Fact]
    public void On_a_controller_the_board_types_the_code_and_the_focus_comes_back()
    {
        Frame(false);
        var box = UiColorMath.StateOf("", _id).Code;
        box.Enter(true, pad: false, ref _color, false);  // a keyboard types straight into the box
        Assert.Null(box.Board);
        box.Enter(false, pad: false, ref _color, false);
        box.Enter(true, pad: true, ref _color, false);
        var board = box.Board!;
        Assert.Equal("#C80A0A", board.Text);

        FakeUiTable.Fields.Clear();
        Assert.False(Frame(false));
        Assert.True(UiLetterBoard.HoldsBack(_ui.FrameNumber));  // B is the board's
        Assert.DoesNotContain(FakeUiTable.Fields, f => f.Capacity == UiColorCode.MaxBytes + 1 && f.Flags != 0);  // it stands in the box's place

        board.Clear();
        foreach (var key in "1E90FF") Assert.True(board.Press(key));  // the board has no #, and needs none
        FakeUiTable.Click = KilnText.T("letterboard.done") + "##kiln.letterboard.submit";
        Assert.True(Frame(false));
        FakeUiTable.Click = null;
        Assert.Equal(new Color(0x1E, 0x90, 0xFF, 90), _color);
        Assert.Null(box.Board);

        var focused = 0;
        FakeUiTable.OnFocusKeyboardHere = _ => focused++;
        Assert.False(Frame(false));
        Assert.False(Frame(false));
        FakeUiTable.OnFocusKeyboardHere = null;
        Assert.Equal(1, focused);
        Assert.Equal("#1E90FF", Shown);

        // B leaves it and changes nothing
        box.Enter(true, pad: true, ref _color, false);
        box.Board!.Clear();
        FakeUiTable.Pressed.Add(UiKey.GamepadB);
        Assert.False(Frame(false));
        FakeUiTable.Pressed.Clear();
        Assert.Null(box.Board);
        Assert.False(Frame(false));
        Assert.Equal(new Color(0x1E, 0x90, 0xFF, 90), _color);
        Assert.Equal("#1E90FF", Shown);
    }

    [Fact]
    public void The_board_types_commas_too()
    {
        var board = new UiLetterBoard(UiColorCode.MaxBytes);
        foreach (var key in "30,144,0") Assert.True(board.Press(key));
        Assert.True(UiColorCode.TryParse(board.Text, _color, false, out var c));
        Assert.Equal(new Color(30, 144, 0, 90), c);
    }
}
