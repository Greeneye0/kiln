// SPDX-License-Identifier: MIT
// UiDraw's calls over kiln.ui.blocks (kiln_ui_blocks.h, 0.2.0-dev.31): a tab selected from code (BeginControlledTab), a
// tree node's open state set from code, the edit state of the widget drawn last (LastItemState, ItemActive), a text field
// with Kiln's own flags (TextField) and a button that repeats while held (RepeatButton, 0.2.0-dev.33.18). New names, not overloads: BeginTab and InputText keep their dev.26 shapes (Kiln.Contract.Tests). The
// richer UI blocks (Kiln.Blocks) draw with them; mods may too. On a Kiln without the table they fall back to the plain calls.
using System.Text;

namespace Kiln;

/// <summary>What the widget drawn last is doing (<see cref="UiDraw.LastItemState"/>).</summary>
[Flags]
public enum UiItemState : uint
{
    /// <summary>Nothing: not active, nothing happened this frame.</summary>
    None = 0,
    /// <summary>It is being used: a text field has the keyboard, a button is held.</summary>
    Active = 1,
    /// <summary>It stopped being active this frame (a text field lost the keyboard: Enter, Escape, Tab, a click elsewhere).</summary>
    Deactivated = 2,
    /// <summary>It stopped being active this frame after its value was edited.</summary>
    DeactivatedAfterEdit = 4,
    /// <summary>Its value was edited this frame.</summary>
    Edited = 8,
}

/// <summary>How <see cref="UiDraw.TextField"/> behaves.</summary>
[Flags]
public enum UiTextFieldFlags : uint
{
    /// <summary>A one-line field that answers true on every change.</summary>
    None = 0,
    /// <summary>Answers true only when Enter is pressed (the text still changes as the player types).</summary>
    EnterReturns = 1,
    /// <summary>Shown and selectable, not editable.</summary>
    ReadOnly = 2,
    /// <summary>Several lines; Enter is a new line there (<see cref="EnterReturns"/> is ignored).</summary>
    Multiline = 4,
    /// <summary>A masked one-line field: a mask instead of each character, no copy or cut, and Kiln clears its text buffer
    /// when the field is not drawn for a frame. Not with <see cref="Multiline"/> (ArgumentException). Since mod API 0.2.30.</summary>
    Password = 8,
}

public sealed unsafe partial class UiDraw
{
    private const uint TabSelect = 1, ItemOpenAlways = 0;
    private const uint KInputEnter = 1, KInputReadOnly = 2, KInputMultiline = 4, KInputPassword = 8;
    private const uint KButtonRepeat = 1;

    /// <summary>This Kiln's kiln-ui.dll masks a text field (kiln.ui.blocks' input_flags has KUI_INPUT_PASSWORD). Without
    /// it a masked field is never drawn (an older table would show the text in clear).</summary>
    internal static bool PasswordFieldsSupported
    {
        get
        {
            var b = UiNative.Blocks;
            return b != null && UiNative.BlocksHasInputFlags && b->InputFlags != null && (b->InputFlags() & KInputPassword) != 0;
        }
    }

    /// <summary>Whether this Kiln has the calls below (kiln.ui.blocks); without it they fall back to the plain ones and a
    /// tab or tree node cannot be selected or opened from code.</summary>
    public bool HasBlockWidgets => UiNative.Blocks != null;

    /// <summary>A tab of a tab bar (<see cref="BeginTabBar"/>) that code can select: with <paramref name="select"/> it
    /// becomes the selected tab (from this frame or the next); without, the player's pick stays. True while it is the
    /// selected tab: draw its content, then call <see cref="EndTab"/>. On a Kiln without kiln.ui.blocks it is
    /// <see cref="BeginTab"/>.</summary>
    public bool BeginControlledTab(string label, bool select)
    {
        var b = UiNative.Blocks;
        if (b == null) return BeginTab(label);
        return b->BeginTabItemEx(Utf8.Of(label), select ? TabSelect : 0) != 0;
    }

    /// <summary>Opens or closes the next <see cref="TreeNode"/> this frame, whatever the player did before.</summary>
    public void SetNextItemOpen(bool open)
    {
        var b = UiNative.Blocks;
        if (b != null) b->SetNextItemOpen(open ? (byte)1 : (byte)0, ItemOpenAlways);
    }

    /// <summary>The edit state of the widget drawn last; <see cref="UiItemState.None"/> on a Kiln without kiln.ui.blocks.</summary>
    public UiItemState LastItemState
    {
        get
        {
            var b = UiNative.Blocks;
            return b == null ? UiItemState.None : (UiItemState)b->ItemState();
        }
    }

    /// <summary>The widget drawn last is in use right now: a button held down (by the mouse, or Space / A / Cross while it
    /// has the focus), a slider being dragged, a text field being typed in. Read it right after the widget, as
    /// <see cref="ItemHovered"/>: <c>ui.Button("+"); if (ui.ItemActive) ...</c>. <see cref="RepeatButton"/> repeats a held
    /// button for you. False on a Kiln without kiln.ui.blocks. Since 0.2.0-dev.33.18.</summary>
    public bool ItemActive => (LastItemState & UiItemState.Active) != 0;

    /// <summary>
    /// A button (as <see cref="Button"/>) that repeats while it is held: true on the frame it is pressed, then again as a
    /// held key repeats (after the key repeat's delay, then at its rate) while the mouse holds it down over it, or Space /
    /// A / Cross holds it while it has the focus (Enter presses it once). For - / + steppers: <c>if (ui.RepeatButton("+##count", 30, 0)) count++;</c>.
    /// Width and height in pixels; 0 fits the label. On a Kiln older than 0.2.0-dev.33.18 it is <see cref="Button"/>
    /// (true once per click). Since 0.2.0-dev.33.18.
    /// </summary>
    public bool RepeatButton(string label, float width = 0, float height = 0)
    {
        ArgumentNullException.ThrowIfNull(label);
        var b = UiNative.Blocks;
        if (b == null || !UiNative.BlocksHasButtonEx) return Button(label, width, height);
        return b->ButtonEx(Utf8.Of(label), width, height, KButtonRepeat) != 0;
    }

    /// <summary>
    /// A text field editing <paramref name="value"/> (at most <paramref name="maxBytes"/> UTF-8 bytes, 2..65536), with
    /// <paramref name="flags"/> and a size in pixels (0: the default). Returns true when the text changed (with
    /// <see cref="UiTextFieldFlags.EnterReturns"/>: when Enter was pressed). A value that does not fit or holds a NUL is
    /// shown cut and read-only, and <paramref name="value"/> stays as it is. Use <see cref="LastItemState"/> right after it to
    /// see whether the field lost the keyboard.
    /// </summary>
    public bool TextField(string label, ref string value, int maxBytes, UiTextFieldFlags flags = UiTextFieldFlags.None, float width = 0, float height = 0)
    {
        ArgumentNullException.ThrowIfNull(value);
        var masked = (flags & UiTextFieldFlags.Password) != 0;
        if (masked && (flags & UiTextFieldFlags.Multiline) != 0)
            throw new ArgumentException("a masked field is one line: UiTextFieldFlags.Password is not with Multiline", nameof(flags));
        if (masked && !PasswordFieldsSupported)
        {
            // never in clear: a Kiln that cannot mask draws a note instead of the field
            TextDisabled(VisibleLabel(label) + ": (this Kiln cannot mask this field)");
            return false;
        }
        var b = UiNative.Blocks;
        if (b == null)
            return (flags & UiTextFieldFlags.ReadOnly) == 0 && InputText(label, ref value, maxBytes);
        maxBytes = Math.Clamp(maxBytes, 2, 1 << 16);
        if (_textBuf == null || _textBuf.Length < maxBytes + 1) _textBuf = GC.AllocateArray<byte>(maxBytes + 1, pinned: true);
        var whole = Fill(value, _textBuf, maxBytes);
        uint f = 0;
        if ((flags & UiTextFieldFlags.EnterReturns) != 0) f |= KInputEnter;
        if ((flags & UiTextFieldFlags.ReadOnly) != 0 || !whole) f |= KInputReadOnly;
        if ((flags & UiTextFieldFlags.Multiline) != 0) f |= KInputMultiline;
        if (masked) f |= KInputPassword;
        bool changed;
        fixed (byte* p = _textBuf) changed = b->InputTextEx(Utf8.Of(label), p, (nuint)(maxBytes + 1), f, width, height) != 0;
        try
        {
            if (!whole || (f & KInputReadOnly) != 0) return false;
            var len = Array.IndexOf(_textBuf, (byte)0, 0, maxBytes + 1);
            var now = Encoding.UTF8.GetString(_textBuf, 0, len < 0 ? maxBytes : len);
            if (now != value) value = now;
            return changed;
        }
        finally
        {
            // the shared buffer keeps no masked text past this call
            if (masked) System.Security.Cryptography.CryptographicOperations.ZeroMemory(_textBuf);
        }
    }

    /// <summary>Kiln's server windows' masked field over the caller's own pinned, NUL-terminated buffer: the text never
    /// becomes a string. Nothing is drawn (false) where masked fields are not supported.</summary>
    internal bool SecretField(string label, byte[] buffer, float width, out UiItemState state)
    {
        state = UiItemState.None;
        var b = UiNative.Blocks;
        if (b == null || !PasswordFieldsSupported || buffer.Length < 2) return false;
        bool changed;
        fixed (byte* p = buffer) changed = b->InputTextEx(Utf8.Of(label), p, (nuint)buffer.Length, KInputPassword, width, 0) != 0;
        buffer[^1] = 0;
        state = LastItemState;
        return changed;
    }

    private static string VisibleLabel(string label)
    {
        var i = label.IndexOf("##", StringComparison.Ordinal);
        return i < 0 ? label : label[..i];
    }
}
