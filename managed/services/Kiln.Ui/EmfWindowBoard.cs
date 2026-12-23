// SPDX-License-Identifier: MIT
// The letter board of a Lua mod's window (kiln#417): a controller player who chooses a text box of the card types on
// UiLetterBoard, over the whole window. Its main action sends the text as the box's `input` event; B leaves it and
// sends nothing.
#pragma warning disable KILNX033 // the letter board is experimental surface of this project

namespace Kiln;

/// <summary>The letter board over a Lua mod's window: which text box it types for, and when it goes away. Render thread
/// only.</summary>
internal sealed class EmfWindowBoard
{
    private UiLetterBoard? _board;
    private int _max;
    private bool _heldA;

    /// <summary>The key of the text box the player types for; null while no board is up.</summary>
    public string? Key { get; private set; }

    /// <summary>What the box asks for: its hint, shown above the letters.</summary>
    public string Hint { get; private set; } = "";

    /// <summary>The text typed so far.</summary>
    public string Text => _board?.Text ?? "";

    /// <summary>The controller's A went down this frame. Called once a frame, so that a held A counts once.</summary>
    public bool PressedA(in UiWidgetInput input)
    {
        var held = input.Live && (input.PadHeld & PadButtons.A) != 0;
        var pressed = held && !_heldA;
        _heldA = held;
        return pressed;
    }

    /// <summary>Whether choosing the box opens the board: the controller is the device in use, and the box took the press
    /// itself (<see cref="UiWidgetState.GestureBegin"/>) or has the focus while A goes down.</summary>
    public static bool Chosen(in UiWidgetState box, UiInputDevice device, bool pressedA) =>
        device == UiInputDevice.Gamepad && (box.GestureBegin || (box.Focused && pressedA));

    /// <summary>Opens the board for text box <paramref name="row"/> with the text the box shows.</summary>
    public void Open(EmfWindowRow row, string text)
    {
        Close();
        _max = row.Max > 0 ? row.Max : 64;
        _board = new UiLetterBoard(EmfWindowView.BoxMaxBytes(text, _max));
        _board.Open(text);
        Key = row.Key;
        Hint = row.Hint;
    }

    /// <summary>Takes the board away unanswered.</summary>
    public void Close()
    {
        _board?.Close();
        _board = null;
        Key = null;
        Hint = "";
    }

    /// <summary>Closes the board when an update of the window took its box away or switched it off.</summary>
    public void Follow(EmfWindowModel window)
    {
        if (Key is null) return;
        foreach (var r in window.Detail)
            if (r.Type == EmfWindowRow.Text_ && r.Input && r.Key == Key && !r.Disabled) return;
        Close();
    }

    /// <summary>Draws the board at the cursor. The text to send when the player confirmed it (the board is closed then),
    /// else null.</summary>
    public string? Draw(UiDraw ui)
    {
        if (_board is not { } board) return null;
        var result = board.Draw(ui, KilnText.T("letterboard.done"));
        var text = EmfWindowView.Sanitize(board.Text, _max);  // never more than `max` characters on the board either
        if (text != board.Text) board.Text = text;
        if (result is not (UiLetterBoardResult.Submitted or UiLetterBoardResult.Cancelled)) return null;
        Close();
        return result == UiLetterBoardResult.Submitted ? text : null;
    }
}
