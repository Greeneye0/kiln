// SPDX-License-Identifier: MIT
// The letter board of a Lua mod's window (EmfWindowBoard): what opens it, what it answers, and when an update of the
// window takes it away. Its frames are drawn against the fake kiln.ui table.
using Kiln.FakeUi;
using Xunit;

#pragma warning disable KILNX033 // the experimental board under test

namespace Kiln.EmfWindowsTests;

[Collection(UiSerial.Name)]
public sealed class EmfWindowBoardTests : IDisposable
{
    private readonly IKilnBackend _previous;
    private readonly UiDraw _ui = new();
    private readonly EmfWindowBoard _board = new();

    public EmfWindowBoardTests()
    {
        _previous = Backend.Current;
        FakeUiTable.Install();
        Backend.Current = new FakeUiTable.Backend();
        UiNative.ResetForTests();
        UiLetterBoard.ResetForTests();
    }

    public void Dispose()
    {
        Backend.Current = _previous;
        UiNative.ResetForTests();
        UiLetterBoard.ResetForTests();
        FakeUiTable.Free();
    }

    private static EmfWindowRow Box(string key = "name", string text = "Rex", int max = 20, uint flags = 0) =>
        new(EmfWindowRow.Text_, flags | EmfWindowRow.InputFlag, key, text, "", "", "", "", "A new name", 0, 0, 0, 0, 0, max, 0);

    private static EmfWindowModel Window(params EmfWindowRow[] detail) => new(1, "bm.stable", "Beasts", "", [], detail, [], 0);

    private static UiWidgetState State(UiWidgetResult result) => new(result, 0, 0, 10, 10, 1);

    [Fact]
    public void Only_a_controller_opens_it_by_choosing_the_box()
    {
        var pad = UiInputDevice.Gamepad;
        Assert.True(EmfWindowBoard.Chosen(State(UiWidgetResult.GestureBegin), pad, false));
        Assert.True(EmfWindowBoard.Chosen(State(UiWidgetResult.Focused), pad, true));
        Assert.False(EmfWindowBoard.Chosen(State(UiWidgetResult.Focused), pad, false));
        Assert.False(EmfWindowBoard.Chosen(State(UiWidgetResult.None), pad, true));
        Assert.False(EmfWindowBoard.Chosen(State(UiWidgetResult.GestureBegin | UiWidgetResult.Focused), UiInputDevice.KeyboardMouse, true));
    }

    [Fact]
    public void The_main_action_answers_the_text_and_closes_it()
    {
        _board.Open(Box(), "Rex");
        Assert.Equal(("name", "A new name", "Rex"), (_board.Key, _board.Hint, _board.Text));
        FakeUiTable.Click = "O" + UiLetterBoard.KeyId;
        Assert.Null(_board.Draw(_ui));
        Assert.Equal("RexO", _board.Text);
        FakeUiTable.Click = KilnText.T("letterboard.done") + "##kiln.letterboard.submit";
        Assert.Equal("RexO", _board.Draw(_ui));
        Assert.Null(_board.Key);
        Assert.False(UiLetterBoard.IsLive);  // Escape and close_key are the window's again
    }

    [Fact]
    public void B_leaves_it_and_answers_nothing()
    {
        _board.Open(Box(), "Rex");
        FakeUiTable.Pressed.Add(UiKey.GamepadB);
        Assert.Null(_board.Draw(_ui));
        FakeUiTable.Pressed.Clear();
        Assert.Null(_board.Key);
    }

    [Fact]
    public void An_empty_text_is_an_answer_too_and_a_text_keeps_to_max_characters()
    {
        _board.Open(Box(text: "", max: 3), "");
        FakeUiTable.Pressed.Add(UiKey.GamepadStart);
        Assert.Equal("", _board.Draw(_ui));
        FakeUiTable.Pressed.Clear();
        _board.Open(Box(max: 3), "Rex");
        FakeUiTable.Click = "A" + UiLetterBoard.KeyId;
        Assert.Null(_board.Draw(_ui));
        Assert.Equal("Rex", _board.Text);
    }

    [Theory]
    [InlineData(false, false, false, true)]   // on the card's buttons: the stick moves the card
    [InlineData(false, true, true, true)]     // in a list that all fits: the card too
    [InlineData(false, true, false, false)]   // in a longer list: the list scrolls
    [InlineData(true, false, true, false)]    // on the card itself: Dear ImGui scrolls it
    public void The_right_stick_scrolls_the_card_unless_something_else_scrolls(bool card, bool list, bool fits, bool moves) =>
        Assert.Equal(moves, EmfWindowView.StickMoves(card, list, fits));

    [Fact]
    public void The_stick_scrolls_down_when_pulled_down_finely_near_the_centre_and_a_long_frame_does_not_jump()
    {
        Assert.Equal(0f, EmfWindowView.StickScroll(0f, 0.01f, 1f));
        Assert.Equal(22f, EmfWindowView.StickScroll(-1f, 0.01f, 2f), 3);
        Assert.Equal(-2.75f, EmfWindowView.StickScroll(0.5f, 0.01f, 1f), 3);
        Assert.Equal(110f, EmfWindowView.StickScroll(-1f, 5f, 1f), 3);
        Assert.Equal(0f, EmfWindowView.StickScroll(float.NaN, 0.01f, 1f));
    }

    [Fact]
    public void An_update_keeps_it_until_its_box_goes_or_is_switched_off()
    {
        _board.Open(Box(), "Rex");
        _board.Follow(Window(Box(text: "Other")));
        Assert.Equal(("name", "Rex"), (_board.Key, _board.Text));
        _board.Follow(Window(Box("other")));
        Assert.Null(_board.Key);
        _board.Open(Box(), "Rex");
        _board.Follow(Window(Box(flags: EmfWindowRow.DisabledFlag)));
        Assert.Null(_board.Key);
    }
}
