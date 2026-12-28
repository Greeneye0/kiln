// SPDX-License-Identifier: MIT
// The box for a colour's code under UiDraw.ColorPicker (since 0.2.0-dev.33.42): the player types or pastes #RRGGBB, RRGGBB, #RGB or
// "r, g, b". What is typed counts at once when it is a whole #RRGGBB, else when the player leaves the box or presses Enter; a
// text that is no colour changes nothing and says so. A controller types on the letter board (UiLetterBoard), which needs
// no "#". Docs: docs/kiln/ui.md "A colour picker". Tests: Kiln.Ui.Tests UiColorCodeTests.
using System.Globalization;

#pragma warning disable KILNX033 // Kiln's own use of its letter board

namespace Kiln;

/// <summary>A colour as text: what the box shows and what it takes.</summary>
internal static class UiColorCode
{
    /// <summary>The longest text the box edits, in bytes.</summary>
    public const int MaxBytes = 64;

    /// <summary><c>#1E90FF</c>; with <paramref name="alpha"/> and a see-through colour <c>#1E90FF80</c>.</summary>
    public static string Format(Color c, bool alpha) => alpha && c.A != 255
        ? string.Create(CultureInfo.InvariantCulture, $"#{c.R:X2}{c.G:X2}{c.B:X2}{c.A:X2}")
        : string.Create(CultureInfo.InvariantCulture, $"#{c.R:X2}{c.G:X2}{c.B:X2}");

    /// <summary>Reads a colour: 3 or 6 hex digits with or without <c>#</c>, or three numbers 0 to 255 with commas; with
    /// <paramref name="alpha"/> also 4 or 8 digits, or a fourth number. The alpha of <paramref name="now"/> stays when the
    /// text names none. Spaces around the parts do not matter. False, and <paramref name="color"/> is
    /// <paramref name="now"/>, for anything else.</summary>
    public static bool TryParse(ReadOnlySpan<char> text, Color now, bool alpha, out Color color)
    {
        color = now;
        var t = text.Trim();
        if (t.Contains(',')) return TryNumbers(t, now, alpha, out color);
        if (t.StartsWith("#")) t = t[1..];
        if (!(t.Length is 3 or 6 || (alpha && t.Length is 4 or 8))) return false;
        Span<byte> v = stackalloc byte[4];
        v[3] = now.A;
        var wide = t.Length >= 6;
        for (var i = 0; i < t.Length / (wide ? 2 : 1); i++)
        {
            var hi = Hex(t[wide ? 2 * i : i]);
            var lo = Hex(t[wide ? 2 * i + 1 : i]);
            if (hi < 0 || lo < 0) return false;
            v[i] = (byte)(hi << 4 | lo);
        }
        color = new Color(v[0], v[1], v[2], v[3]);
        return true;
    }

    /// <summary>Whether <paramref name="text"/> is a whole code that is not the start of a longer way to write a colour the
    /// player may still be typing: all six digits, or all eight.</summary>
    public static bool IsWhole(ReadOnlySpan<char> text)
    {
        var t = text.Trim();
        if (t.StartsWith("#")) t = t[1..];
        return t.Length is 6 or 8 && !t.Contains(',');
    }

    private static bool TryNumbers(ReadOnlySpan<char> t, Color now, bool alpha, out Color color)
    {
        color = now;
        Span<byte> v = stackalloc byte[4];
        v[3] = now.A;
        var n = 0;
        foreach (var part in t.Split(','))
        {
            if (n == (alpha ? 4 : 3) || !byte.TryParse(t[part].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out v[n])) return false;
            n++;
        }
        if (n < 3) return false;
        color = new Color(v[0], v[1], v[2], v[3]);
        return true;
    }

    private static int Hex(char c) => c switch
    {
        >= '0' and <= '9' => c - '0',
        >= 'a' and <= 'f' => c - 'a' + 10,
        >= 'A' and <= 'F' => c - 'A' + 10,
        _ => -1,
    };

    /// <summary>One picker's box between frames.</summary>
    internal sealed class BoxState
    {
        /// <summary>What the box shows.</summary>
        public string Text = "";
        /// <summary>The player changed the text since they went into the box, and it did not count yet.</summary>
        public bool Edited;
        /// <summary>The text the player left is no colour: it stays, marked, until it is corrected or another colour is picked.</summary>
        public bool Wrong;
        /// <summary>The player is in the box.</summary>
        public bool Active;
        /// <summary>The letter board a controller player types on; null while none is up.</summary>
        public UiLetterBoard? Board;
        /// <summary>The overlay frame the box was drawn in last.</summary>
        public ulong Frame;
        private Color? _shown;
        private bool _alpha;
        private bool _return;

        /// <summary>The box is <paramref name="active"/> this frame: a controller has no keys to type with, so on
        /// <paramref name="pad"/> the letter board opens (it is drawn from the next frame on); a player who left is done.</summary>
        public void Enter(bool active, bool pad, ref Color color, bool alpha)
        {
            if (active && !Active && pad)
            {
                Board = new UiLetterBoard(MaxBytes);
                Board.Open(Text);
            }
            if (Active && !active) Finish(ref color, alpha);
            Active = active;
        }

        /// <summary>The letter board is done; the focus goes back to the picker (<see cref="TakeReturn"/>).</summary>
        public void CloseBoard()
        {
            Board = null;
            Active = false;
            _return = true;
        }

        /// <summary>Whether the board closed since the last call.</summary>
        public bool TakeReturn()
        {
            var r = _return;
            _return = false;
            return r;
        }

        /// <summary>The colour is <paramref name="c"/> now: the text follows, unless the player is typing.</summary>
        public void Sync(Color c, bool alpha)
        {
            if (_alpha == alpha && (_shown == c || (Active && Edited))) return;
            Show(c, alpha);
        }

        /// <summary>Whatever was typed is over: the next <see cref="Sync"/> shows the colour.</summary>
        public void Forget()
        {
            Active = Edited = Wrong = false;
            _shown = null;
        }

        /// <summary>Shows <paramref name="c"/>, and nothing is wrong or unfinished any more.</summary>
        public void Show(Color c, bool alpha)
        {
            _shown = c;
            _alpha = alpha;
            Text = Format(c, alpha);
            Edited = Wrong = false;
        }

        /// <summary>The player typed <paramref name="text"/>. True when it counts at once (<see cref="IsWhole"/>).</summary>
        public bool Type(string text, ref Color color, bool alpha)
        {
            Text = text;
            Edited = true;
            Wrong = false;
            if (!IsWhole(text) || !TryParse(text, color, alpha, out var c)) return false;
            _shown = color = c;  // the text stays as typed: a longer code may follow
            return true;
        }

        /// <summary>The player is done with the text: it counts, or it is marked as wrong. An empty box goes back to the colour.</summary>
        public void Finish(ref Color color, bool alpha)
        {
            if (!Edited) return;
            if (string.IsNullOrWhiteSpace(Text)) Show(color, alpha);
            else if (TryParse(Text, color, alpha, out var c)) Show(color = c, alpha);
            else (Edited, Wrong) = (false, true);
        }
    }
}

public sealed partial class UiDraw
{
    private static readonly Color CodeWrong = new(255, 110, 96, 255);

    /// <summary>
    /// As <see cref="ColorPicker"/>, for a colour that may be see-through: the box under the picker also shows and takes the
    /// alpha (<c>#1E90FF80</c>, or a fourth number: <c>30, 144, 255, 128</c>). The square, the bar, the swatches and a code
    /// without an alpha keep the one the colour has. Since mod API 0.2.82.
    /// </summary>
    /// <param name="id">The picker's id, unique in its window. Nothing of it is shown.</param>
    /// <param name="color">The colour, changed by the player's pick.</param>
    /// <param name="swatches">Colours to offer as one-click swatches under the picker; empty: none.</param>
    /// <param name="size">The square's side in pixels; 0: about ten text lines, fit to the space left.</param>
    /// <returns>True when <paramref name="color"/> changed this frame.</returns>
    /// <exception cref="ArgumentException"><paramref name="id"/> is null or empty.</exception>
    public bool ColorPickerWithAlpha(string id, ref Color color, ReadOnlySpan<Color> swatches = default, float size = 0) =>
        PickColor("UiDraw.ColorPickerWithAlpha", id, ref color, swatches, size, alpha: true);

    /// <summary>The letter board of the box, when a controller player opened it: it stands in the picker's place. True while
    /// it is up.</summary>
    private bool CodeBoard(UiColorCode.BoxState box, ref Color color, bool alpha)
    {
        if (box.Board is not { } board) return false;
        if (FrameNumber > box.Frame + 1)  // the picker was not drawn for a while: what was open then is over
        {
            board.Close();
            box.Board = null;
            return false;
        }
        box.Frame = FrameNumber;
        var answer = board.Draw(this, KilnText.T("letterboard.done"));
        if (answer is not (UiLetterBoardResult.Submitted or UiLetterBoardResult.Cancelled)) return true;
        box.CloseBoard();
        if (answer == UiLetterBoardResult.Cancelled) return true;
        box.Text = board.Text;
        box.Edited = true;
        box.Finish(ref color, alpha);
        return true;
    }

    /// <summary>The box itself, <paramref name="width"/> pixels wide. <paramref name="picked"/>: the square or the bar changed
    /// the colour this frame, which wins over a text the player leaves with that very press.</summary>
    private void CodeBox(UiColorCode.BoxState box, ref Color color, bool alpha, float width, bool picked)
    {
        if (FrameNumber > box.Frame + 1) box.Forget();  // not drawn for a while: a text left half typed then is over
        if (picked) box.Edited = false;
        box.Frame = FrameNumber;
        box.Sync(color, alpha);
        var text = box.Text;
        NextItemWidth(width);
        // a click into the box marks all of it, so a pasted code takes the old one's place
        if (InputTextWith("##code", ref text, UiColorCode.MaxBytes, ImGuiFlags.InputAutoSelectAll)) box.Type(text, ref color, alpha);
        var it = LastItem;
        if (it.Hovered) Tooltip(KilnText.T(alpha ? "colorcode.tip_alpha" : "colorcode.tip"));
        box.Enter(it.Active, UiWidgets.Input.Device == UiInputDevice.Gamepad, ref color, alpha);
        if (!box.Wrong) return;
        DrawRect(UiLayer.Window, it.MinX, it.MinY, it.MaxX, it.MaxY, CodeWrong, 3, 2);
        using var ink = PushColor(UiColorSlot.Text, CodeWrong);
        TextWrapped(KilnText.T(alpha ? "colorcode.wrong_alpha" : "colorcode.wrong"));
    }
}
