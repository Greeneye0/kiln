// SPDX-License-Identifier: MIT
// Ui.NativePanel (kiln.ui.native, native/core/abi/services/kiln_ui_native.h, since Kiln 1.0): drawing inside the
// game's own immediate-mode UI passes on the game client's main (UI) thread ([ClientMainThread]), with automatic
// widget/layer/scroll/draw-order clean-up, UI owner key-hint count restoration (16-entry SmallDynamicArray guard),
// text-field keyboard clean-up, and retained recorded draw lists that replay in native C++ with zero C# calls per
// frame. After Greeneye's MIT mods (Copyright (c) 2026 Greeneye0: Air Time, Radiance, Deshrouded, Find, Auto Loot,
// Worst Map). Guide: docs/kiln/services/ui-native.md.
using System.Buffers;
using System.Collections.Concurrent;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace Kiln;

/// <summary>A part of the game's own UI where a <see cref="Ui.NativePanel"/> pass or recorded list runs.
/// Since Kiln 1.0.</summary>
public enum NativeUiPart : uint
{
    /// <summary>The in-game play UI (<c>ui.playStateUi</c>).</summary>
    Play = 1,

    /// <summary>World-space HUD markers (<c>ui.spatialHud</c>).</summary>
    SpatialHud = 2,

    /// <summary>The world map canvas (<c>ui.mapCanvasDraw</c>).</summary>
    Map = 3,

    /// <summary>The world map's marker filter panel (<c>ui.mapFilterMenu</c>).</summary>
    MapFilter = 4,

    /// <summary>The skill-tree page (<c>skills.treePage</c>).</summary>
    Skills = 5,

    /// <summary>The game's text input dialog (<c>ui.textInputDialog</c>; <see cref="NativeUiPhase.After"/> runs right
    /// below the dialog's button row).</summary>
    TextDialog = 6,

    /// <summary>The main menu frame (<c>ui.gameUiFrame</c> while in pregame).</summary>
    MainMenu = 7,

    /// <summary>The loading screen frame (<c>ui.gameUiFrame</c> while loading).</summary>
    Loading = 8,

    /// <summary>The airborne / glider hints tooltip (<c>ui.airborneHints#cancelHint</c>).</summary>
    AirborneHints = 9,
}

/// <summary>When a pass or recorded list runs relative to the game's own content in a <see cref="NativeUiPart"/>.
/// Since Kiln 1.0.</summary>
public enum NativeUiPhase : uint
{
    /// <summary>Before the game draws that part's content.</summary>
    Before = 0,

    /// <summary>After the game draws that part's content.</summary>
    After = 1,
}

/// <summary>Horizontal text alignment for <see cref="NativeUiDraw.Text"/> and <see cref="NativeUiListBuilder.Text"/>.
/// Since Kiln 1.0.</summary>
public enum NativeUiTextAlign : uint
{
    /// <summary>Left-aligned inside the box.</summary>
    Left = 0,

    /// <summary>Centred inside the box.</summary>
    Center = 1,

    /// <summary>Right-aligned inside the box.</summary>
    Right = 2,
}

/// <summary>State flags for native buttons, sliders and toggles. Since Kiln 1.0.</summary>
[Flags]
public enum NativeUiWidgetFlags : uint
{
    /// <summary>Default interactive state.</summary>
    None = 0,

    /// <summary>Show the game's highlighted/hovered appearance.</summary>
    Highlighted = 1,

    /// <summary>Show dimmed and non-interactive.</summary>
    Disabled = 2,
}

/// <summary>Options flags for <see cref="NativeUiDraw.TextField"/>. Since Kiln 1.0.</summary>
[Flags]
public enum NativeUiTextFieldFlags : uint
{
    /// <summary>Modal text input dialog with normal characters.</summary>
    None = 0,

    /// <summary>Mask typed characters as a password field (modal dialog mode).</summary>
    Password = 1,

    /// <summary>Draw an inline text field inside the given rectangle instead of a modal dialog.</summary>
    Inline = 2,

    /// <summary>Release the game's keyboard focus after drawing this frame.</summary>
    ReleaseFocus = 4,
}

/// <summary>Outcome reported by <see cref="NativeUiDraw.TextField"/> for the current frame. Since Kiln 1.0.</summary>
public enum NativeUiTextEvent : uint
{
    /// <summary>Still open or unchanged this frame.</summary>
    None = 0,

    /// <summary>The player cancelled (Escape or Cancel button); keyboard focus is released automatically.</summary>
    Cancelled = 1,

    /// <summary>The player confirmed (Enter or Confirm button); keyboard focus is released automatically.</summary>
    Confirmed = 2,

    /// <summary>The field text changed this frame.</summary>
    Changed = 3,
}

/// <summary>An existing 16-byte game UI image asset reference (<c>UiImageReference</c>). Since Kiln 1.0.</summary>
public readonly struct NativeUiImageRef : IEquatable<NativeUiImageRef>
{
    private readonly ulong _lo;
    private readonly ulong _hi;

    /// <summary>Creates an image reference from 16 raw asset-id bytes.</summary>
    /// <exception cref="ArgumentException"><paramref name="bytes"/> does not have length 16.</exception>
    public NativeUiImageRef(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length != 16)
            throw new ArgumentException("A game UI image reference must be exactly 16 bytes.", nameof(bytes));
        _lo = BitConverter.ToUInt64(bytes[..8]);
        _hi = BitConverter.ToUInt64(bytes[8..]);
    }

    /// <summary>Creates an image reference from a <see cref="Guid"/>'s 16 raw bytes.</summary>
    public static NativeUiImageRef FromGuid(Guid id)
    {
        Span<byte> raw = stackalloc byte[16];
        id.TryWriteBytes(raw);
        return new NativeUiImageRef(raw);
    }

    /// <summary>True when all 16 bytes are zero.</summary>
    public bool IsEmpty => _lo == 0 && _hi == 0;

    /// <summary>Copies the 16 raw bytes into <paramref name="destination"/>.</summary>
    /// <exception cref="ArgumentException"><paramref name="destination"/> is shorter than 16 bytes.</exception>
    public void CopyTo(Span<byte> destination)
    {
        if (destination.Length < 16)
            throw new ArgumentException("Destination must be at least 16 bytes.", nameof(destination));
        BitConverter.TryWriteBytes(destination[..8], _lo);
        BitConverter.TryWriteBytes(destination[8..16], _hi);
    }

    internal NativeUiNative.ImageRef ToNative()
    {
        NativeUiNative.ImageRef r = default;
        Span<byte> dst = MemoryMarshal.CreateSpan(ref r.B0, 16);
        CopyTo(dst);
        return r;
    }

    /// <inheritdoc />
    public bool Equals(NativeUiImageRef other) => _lo == other._lo && _hi == other._hi;

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is NativeUiImageRef o && Equals(o);

    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine(_lo, _hi);

    /// <summary>Equality operator.</summary>
    public static bool operator ==(NativeUiImageRef left, NativeUiImageRef right) => left.Equals(right);

    /// <summary>Inequality operator.</summary>
    public static bool operator !=(NativeUiImageRef left, NativeUiImageRef right) => !left.Equals(right);
}

/// <summary>Styling for text drawn in the game's own UI (<see cref="NativeUiDraw.Text"/>). Since Kiln 1.0.</summary>
public readonly record struct NativeUiTextStyle
{
    /// <summary>Text colour (defaults to opaque white).</summary>
    public Color Color { get; init; } = Color.White;

    /// <summary>Opacity multiplier in 0..1 (defaults to 1).</summary>
    public float Alpha { get; init; } = 1f;

    /// <summary>Horizontal alignment inside the text box.</summary>
    public NativeUiTextAlign Align { get; init; } = NativeUiTextAlign.Left;

    /// <summary>Game label variant (0 = normal, 3 = bold value text).</summary>
    public int Variant { get; init; }

    internal uint BundleStyle { get; init; }

    /// <summary>Creates a default left-aligned white text style.</summary>
    public NativeUiTextStyle() { }
}

/// <summary>Configuration for <see cref="NativeUiDraw.TextField"/>. Since Kiln 1.0.</summary>
public sealed class NativeUiTextFieldOptions
{
    /// <summary>Dialog title or inline field label.</summary>
    public string Title { get; init; } = "";

    /// <summary>X coordinate in UI units (inline mode).</summary>
    public float X { get; init; }

    /// <summary>Y coordinate in UI units (inline mode).</summary>
    public float Y { get; init; }

    /// <summary>Width in UI units (dialog width when positive; box width in inline mode).</summary>
    public float Width { get; init; } = 420f;

    /// <summary>Height in UI units (inline mode).</summary>
    public float Height { get; init; } = 40f;

    /// <summary>Maximum UTF-8 byte length accepted (1..1023, default 255).</summary>
    public int MaxChars { get; init; } = 255;

    /// <summary>Text field mode and keyboard release flags.</summary>
    public NativeUiTextFieldFlags Flags { get; init; }

    /// <summary>Optional label for the confirm button in dialog mode.</summary>
    public string? ConfirmLabel { get; init; }

    /// <summary>Optional label for the cancel button in dialog mode.</summary>
    public string? CancelLabel { get; init; }
}

/// <summary>One registered native UI pass or recorded list returned by <see cref="Ui.NativePanel.Passes"/>.
/// Since Kiln 1.0.</summary>
/// <param name="Part">The panel or screen of the game it draws in.</param>
/// <param name="Phase">Before or after the game draws that part.</param>
/// <param name="Order">Its place among the passes of the same part and phase, lower first.</param>
/// <param name="Handle">The registration's number while the game runs.</param>
/// <param name="Owner">The number of the mod that registered it.</param>
/// <param name="IsRecordedList">True for a recorded list, false for a callback.</param>
/// <param name="CommandCount">Commands in the recorded list, 0 for a callback.</param>
/// <param name="Disabled">True once Kiln stopped it because its callback failed.</param>
public sealed record NativeUiPassInfo(
    NativeUiPart Part,
    NativeUiPhase Phase,
    int Order,
    ulong Handle,
    ulong Owner,
    bool IsRecordedList,
    int CommandCount,
    bool Disabled)
{
    /// <summary>Short readable description for diagnostics and tools; never null.</summary>
    public string DisplayName => IsRecordedList
        ? $"{Part} {Phase} recorded list ({CommandCount} cmds, order {Order})"
        : $"{Part} {Phase} pass (order {Order})";
}

/// <summary>Live status and timing counters for <see cref="Ui.NativePanel"/> (<c>kiln.ui.native</c>).
/// Since Kiln 1.0.</summary>
/// <param name="Available">Native passes work on this game build.</param>
/// <param name="Hooked">At least one part of the game's UI is hooked now, which happens with the first pass in it.</param>
/// <param name="HintGuard">Key hints a pass adds are taken out again after it.</param>
/// <param name="DrawOrder">A pass can choose what it is drawn over or under.</param>
/// <param name="TextField">A pass can show the game's text field.</param>
/// <param name="ToggleOption">A pass can show the game's on/off option.</param>
/// <param name="ActivePasses">Callbacks registered now, by all mods.</param>
/// <param name="ActiveLists">Recorded lists registered now, by all mods.</param>
/// <param name="CallbackRuns">How often callbacks have run since the game started.</param>
/// <param name="ListReplays">How often recorded lists have been drawn since the game started.</param>
/// <param name="CallbackNanoseconds">Time spent in callbacks since the game started.</param>
/// <param name="ListNanoseconds">Time spent drawing recorded lists since the game started.</param>
/// <param name="Faults">Callbacks that failed and were stopped.</param>
/// <param name="AutoClosed">Boxes, layers, scroll areas and draw orders a callback left open and Kiln closed.</param>
/// <param name="HintsRestored">Passes after which Kiln took added key hints out again.</param>
/// <param name="Reason">Why it is unavailable or limited, in plain words. Empty when everything works.</param>
public readonly record struct NativeUiStatus(
    bool Available,
    bool Hooked,
    bool HintGuard,
    bool DrawOrder,
    bool TextField,
    bool ToggleOption,
    int ActivePasses,
    int ActiveLists,
    ulong CallbackRuns,
    ulong ListReplays,
    ulong CallbackNanoseconds,
    ulong ListNanoseconds,
    ulong Faults,
    ulong AutoClosed,
    ulong HintsRestored,
    string Reason);

/// <summary>Live drawing context handed to a <see cref="Ui.NativePanel.AddPass"/> callback on the game client's main
/// (UI) thread (<see cref="ClientMainThreadAttribute"/>). Valid ONLY during that callback on that thread: storing this
/// object and calling it from another thread or after the callback returns throws
/// <see cref="InvalidOperationException"/>. Since Kiln 1.0.</summary>
[ClientOnly, ClientMainThread]
public sealed unsafe partial class NativeUiDraw
{
    private readonly NativeUiNative.Table* _table;
    private readonly Func<string, float, NativeUiTextStyle, Vector2>? _estimate;
    private readonly int _threadId;
    private volatile bool _active = true;

    internal NativeUiDraw(NativeUiNative.Table* table, in NativeUiNative.PassInfo pass)
    {
        _table = table;
        _threadId = Environment.CurrentManagedThreadId;
        Part = (NativeUiPart)pass.Part;
        Phase = (NativeUiPhase)pass.Phase;
        IsDrawingPass = (pass.Flags & NativeUiNative.PassDrawing) != 0;
        IsTextDialog = (pass.Flags & NativeUiNative.PassTextDialog) != 0;
        Frame = pass.Frame;
        CanvasWidth = pass.CanvasWidth;
        CanvasHeight = pass.CanvasHeight;
        PixelsPerUnit = pass.PixelsPerUnit;
    }

    internal void Deactivate() => _active = false;

    // TestKit's text-only pass has no native provider. Keep the same thread and lifetime checks.
    internal NativeUiDraw(Func<string, float, NativeUiTextStyle, Vector2> estimate)
    {
        _estimate = estimate;
        _threadId = Environment.CurrentManagedThreadId;
        Part = NativeUiPart.Play;
        Phase = NativeUiPhase.After;
        IsDrawingPass = true;
    }

    /// <summary>The game UI part currently running.</summary>
    public NativeUiPart Part { get; }

    /// <summary>Whether this callback runs before or after the game's content in <see cref="Part"/>.</summary>
    public NativeUiPhase Phase { get; }

    /// <summary>True when the game UI context is currently in its drawing pass (as opposed to a layout/input pass).</summary>
    public bool IsDrawingPass { get; }

    /// <summary>True when executing inside the game's text input dialog.</summary>
    public bool IsTextDialog { get; }

    /// <summary>The current UI frame counter.</summary>
    public ulong Frame { get; }

    /// <summary>UI canvas width in game UI units (typically 1920).</summary>
    public float CanvasWidth { get; }

    /// <summary>UI canvas height in game UI units (typically 1080).</summary>
    public float CanvasHeight { get; }

    /// <summary>Display pixels per game UI unit this frame (0 if unknown).</summary>
    public float PixelsPerUnit { get; }

    private void Guard(bool textOnly = false)
    {
        if (Environment.CurrentManagedThreadId != _threadId)
            throw new InvalidOperationException(
                "Ui.NativePanel drawing calls must run on the game client's main (UI) thread ([ClientMainThread]); " +
                "calling from another thread is not allowed.");
        if (!_active)
            throw new InvalidOperationException(
                "NativeUiDraw is only valid inside the active Ui.NativePanel draw callback; do not store and call it later.");
        if (!textOnly && _table == null)
            throw new InvalidOperationException("This text-only pass supports MeasureText and Text.");
    }

    private static void CheckNative(int rc, string op)
    {
        if (rc == NativeUiNative.Ok) return;
        if (rc == NativeUiNative.ErrWrongThread)
            throw new InvalidOperationException(
                $"Ui.NativePanel.{op}: must run on the game client's main (UI) thread ([ClientMainThread]).");
        if (rc == NativeUiNative.ErrOutsidePass)
            throw new InvalidOperationException(
                $"Ui.NativePanel.{op}: may only be called inside an active Ui.NativePanel pass callback.");
        if (rc == NativeUiNative.ErrInvalidArgument)
            throw new ArgumentException($"Invalid argument passed to Ui.NativePanel.{op}.");
        if (rc == NativeUiNative.ErrNesting)
            throw new InvalidOperationException(
                $"Ui.NativePanel.{op}: mismatched or overly deep native widget/layer/scroll/order nesting.");
        if (rc != NativeUiNative.ErrUnavailable)
            throw new InvalidOperationException($"Ui.NativePanel.{op} failed (code {rc}).");
    }

    /// <summary>Opens a game UI layer and its named root widget. Kiln automatically closes any layer left open when
    /// the callback returns or throws.</summary>
    [ClientMainThread]
    public bool BeginLayer(string name, bool fullScreen = true, int layerOrder = 0x16)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        Guard();
        var bytes = Encoding.UTF8.GetBytes(name);
        fixed (byte* p = bytes)
        {
            var rc = _table->BeginLayer(new NativeStr { Ptr = p, Len = (nuint)bytes.Length }, fullScreen ? (byte)1 : (byte)0,
                (uint)layerOrder);
            if (rc == NativeUiNative.ErrUnavailable) return false;
            CheckNative(rc, nameof(BeginLayer));
            return true;
        }
    }

    /// <summary>Closes the innermost open layer opened by <see cref="BeginLayer"/>.</summary>
    [ClientMainThread]
    public void EndLayer()
    {
        Guard();
        CheckNative(_table->EndLayer(), nameof(EndLayer));
    }

    /// <summary>Opens a positioned child widget box and returns its laid-out rectangle in UI units. Kiln automatically
    /// closes any box left open when the callback returns or throws.</summary>
    [ClientMainThread]
    public UiRect BeginBox(float x, float y, float width, float height, ulong key = 0)
    {
        Guard();
        var rect = stackalloc float[4];
        var rc = _table->BeginBox(x, y, width, height, key, rect);
        if (rc == NativeUiNative.ErrUnavailable) throw new InvalidOperationException("The game could not open a box.");
        CheckNative(rc, nameof(BeginBox));
        return new UiRect(rect[0], rect[1], rect[2], rect[3]);
    }

    /// <summary>Closes the innermost box opened by <see cref="BeginBox"/>.</summary>
    [ClientMainThread]
    public void EndBox()
    {
        Guard();
        CheckNative(_table->EndBox(), nameof(EndBox));
    }

    /// <summary>Draws a solid coloured rectangle in the game's UI draw list.</summary>
    [ClientMainThread]
    public void Rect(float x, float y, float width, float height, Color color, float brightness = 1f)
    {
        Guard();
        var rc = _table->DrawRect(x, y, width, height, NativeUiNative.PackColor(color), brightness);
        if (rc != NativeUiNative.ErrUnavailable) CheckNative(rc, nameof(Rect));
    }

    /// <summary>Draws the game's dialog frame box (<c>ui.fancyBox</c>; style 8 is the full framed box).</summary>
    [ClientMainThread]
    public void FancyBox(float x, float y, float width, float height, int style = 8, float alpha = 1f)
    {
        Guard();
        var rc = _table->DrawFancyBox(x, y, width, height, (uint)style, alpha);
        if (rc != NativeUiNative.ErrUnavailable) CheckNative(rc, nameof(FancyBox));
    }

    /// <summary>Draws an existing game nine-slice picture with unstretched borders (<c>ui.nineSlice</c>).</summary>
    [ClientMainThread]
    public void NineSlice(float x, float y, float width, float height, NativeUiImageRef image,
        float left, float top, float right, float bottom, Color color, float brightness = 1f)
    {
        Guard();
        var nr = image.ToNative();
        var borders = stackalloc float[4] { left, top, right, bottom };
        var rc = _table->DrawNineSlice(x, y, width, height, &nr, borders, NativeUiNative.PackColor(color), brightness);
        if (rc != NativeUiNative.ErrUnavailable) CheckNative(rc, nameof(NineSlice));
    }

    private static NativeUiNative.TextStyle NativeStyle(NativeUiTextStyle s) =>
        new()
        {
            Size = (uint)sizeof(NativeUiNative.TextStyle),
            Rgba = NativeUiNative.PackColor(s.Color),
            Alpha = s.Alpha,
            Align = (uint)s.Align,
            Variant = (uint)s.Variant,
            Flags = s.BundleStyle,
        };

    /// <summary>Measures wrapped text without drawing it. X is width and Y is height in game UI units.
    /// Use the same positive finite width and style as <see cref="Text"/>. Empty text or an unavailable
    /// layout returns zero. Only valid during this pass. Since 1.0.</summary>
    [ClientMainThread]
    public Vector2 MeasureText(string text, float width, NativeUiTextStyle? style = null)
    {
        ArgumentNullException.ThrowIfNull(text);
        Guard(textOnly: true);
        if (!float.IsFinite(width) || width <= 0) throw new ArgumentOutOfRangeException(nameof(width));
        if (text.Length == 0) return default;
        var s = style ?? new NativeUiTextStyle();
        if (_estimate != null) return _estimate(text, width, s);
        if (_table->Header.Size < 304 || _table->MeasureText == null) return default;

        var ns = NativeStyle(s);
        int count = Encoding.UTF8.GetByteCount(text);
        byte[]? rented = null;
        Span<byte> bytes = count <= 1024 ? stackalloc byte[count] :
            (rented = ArrayPool<byte>.Shared.Rent(count)).AsSpan(0, count);
        try
        {
            Encoding.UTF8.GetBytes(text, bytes);
            float* size = stackalloc float[2];
            fixed (byte* p = bytes)
            {
                var rc = _table->MeasureText(new NativeStr { Ptr = p, Len = (nuint)count }, width, &ns, size);
                if (rc == NativeUiNative.ErrUnavailable) return default;
                CheckNative(rc, nameof(MeasureText));
                return new Vector2(size[0], size[1]);
            }
        }
        finally
        {
            if (rented != null) ArrayPool<byte>.Shared.Return(rented);
        }
    }

    /// <summary>Draws styled text inside the given rectangle using the game's label renderer.</summary>
    [ClientMainThread]
    public void Text(float x, float y, float width, float height, string text, NativeUiTextStyle? style = null)
    {
        ArgumentNullException.ThrowIfNull(text);
        Guard(textOnly: true);
        if (_estimate != null) return;
        var ns = NativeStyle(style ?? new NativeUiTextStyle());
        var bytes = Encoding.UTF8.GetBytes(text);
        fixed (byte* p = bytes)
        {
            var rc = _table->DrawText(x, y, width, height, new NativeStr { Ptr = p, Len = (nuint)bytes.Length }, &ns);
            if (rc != NativeUiNative.ErrUnavailable) CheckNative(rc, nameof(Text));
        }
    }

    /// <summary>Draws an existing game UI picture by its resolved UI image id.</summary>
    [ClientMainThread]
    public void Image(float x, float y, float width, float height, uint imageId, Color? tint = null, float brightness = 1f)
    {
        Guard();
        var rc = _table->DrawImage(x, y, width, height, imageId, NativeUiNative.PackColor(tint ?? Color.White), brightness);
        if (rc != NativeUiNative.ErrUnavailable) CheckNative(rc, nameof(Image));
    }

    /// <summary>Draws an existing game UI picture by its 16-byte asset reference.</summary>
    [ClientMainThread]
    public void Image(float x, float y, float width, float height, NativeUiImageRef image, Color? tint = null,
        float brightness = 1f)
    {
        Guard();
        var nr = image.ToNative();
        var rc = _table->DrawImageRef(x, y, width, height, &nr, null, NativeUiNative.PackColor(tint ?? Color.White), brightness);
        if (rc != NativeUiNative.ErrUnavailable) CheckNative(rc, nameof(Image));
    }

    /// <summary>Draws a cropped sub-UV region of an existing game UI picture.</summary>
    [ClientMainThread]
    public void Image(float x, float y, float width, float height, NativeUiImageRef image,
        float u0, float v0, float u1, float v1, Color? tint = null, float brightness = 1f)
    {
        Guard();
        var nr = image.ToNative();
        var uv = stackalloc float[4] { u0, v0, u1, v1 };
        var rc = _table->DrawImageRef(x, y, width, height, &nr, uv, NativeUiNative.PackColor(tint ?? Color.White), brightness);
        if (rc != NativeUiNative.ErrUnavailable) CheckNative(rc, nameof(Image));
    }

    /// <summary>Resolves an existing 16-byte game UI image reference to its numeric UI image id.</summary>
    [ClientMainThread]
    public bool TryResolveImage(NativeUiImageRef image, out uint imageId)
    {
        Guard();
        var nr = image.ToNative();
        uint id = 0;
        var rc = _table->ResolveImage(&nr, &id);
        if (rc == NativeUiNative.Ok)
        {
            imageId = id;
            return true;
        }
        if (rc != NativeUiNative.ErrUnavailable) CheckNative(rc, nameof(TryResolveImage));
        imageId = 0;
        return false;
    }

    /// <summary>Draws the game's stone dialog button and returns true in the frame it was clicked.</summary>
    [ClientMainThread]
    public bool Button(float x, float y, float width, float height, string label,
        NativeUiWidgetFlags flags = NativeUiWidgetFlags.None)
    {
        ArgumentNullException.ThrowIfNull(label);
        Guard();
        var bytes = Encoding.UTF8.GetBytes(label);
        byte clicked = 0;
        fixed (byte* p = bytes)
        {
            var rc = _table->DrawButton(x, y, width, height, new NativeStr { Ptr = p, Len = (nuint)bytes.Length },
                (uint)flags, &clicked);
            if (rc == NativeUiNative.ErrUnavailable) return false;
            CheckNative(rc, nameof(Button));
            return clicked != 0;
        }
    }

    /// <summary>Draws a Settings-style slider row; returns true when <paramref name="value"/> changed. Key hints added
    /// by the game's settings widget are automatically cleaned up when the pass ends.</summary>
    [ClientMainThread]
    public bool Slider(float x, float y, float width, float height, string label, float min, float max,
        ref float value, ref int state, NativeUiWidgetFlags flags = NativeUiWidgetFlags.None)
    {
        ArgumentNullException.ThrowIfNull(label);
        Guard();
        var bytes = Encoding.UTF8.GetBytes(label);
        var v = value;
        var st = state;
        byte changed = 0;
        fixed (byte* p = bytes)
        {
            var rc = _table->DrawSlider(x, y, width, height, new NativeStr { Ptr = p, Len = (nuint)bytes.Length },
                min, max, &v, &st, (uint)flags, &changed);
            if (rc is NativeUiNative.ErrUnavailable or NativeUiNative.ErrHintsFull) return false;
            CheckNative(rc, nameof(Slider));
            value = v;
            state = st;
            return changed != 0;
        }
    }

    /// <summary>Draws a Settings-style two-choice toggle row; returns true when <paramref name="value"/> changed. Key
    /// hints added by the game's settings widget are automatically cleaned up when the pass ends.</summary>
    [ClientMainThread]
    public bool Toggle(float x, float y, float width, float height, string label, ref bool value,
        string offLabel = "Off", string onLabel = "On", NativeUiWidgetFlags flags = NativeUiWidgetFlags.None)
    {
        ArgumentNullException.ThrowIfNull(label);
        ArgumentNullException.ThrowIfNull(offLabel);
        ArgumentNullException.ThrowIfNull(onLabel);
        Guard();
        var lb = Encoding.UTF8.GetBytes(label);
        var offB = Encoding.UTF8.GetBytes(offLabel);
        var onB = Encoding.UTF8.GetBytes(onLabel);
        var v = value ? (byte)1 : (byte)0;
        byte changed = 0;
        fixed (byte* lp = lb)
        fixed (byte* op = offB)
        fixed (byte* np = onB)
        {
            var rc = _table->DrawToggle(x, y, width, height,
                new NativeStr { Ptr = lp, Len = (nuint)lb.Length },
                new NativeStr { Ptr = op, Len = (nuint)offB.Length },
                new NativeStr { Ptr = np, Len = (nuint)onB.Length },
                &v, (uint)flags, &changed);
            if (rc is NativeUiNative.ErrUnavailable or NativeUiNative.ErrHintsFull) return false;
            CheckNative(rc, nameof(Toggle));
            value = v != 0;
            return changed != 0;
        }
    }

    /// <summary>Draws a native text field with the game's keyboard and gamepad virtual-keyboard handling, updating
    /// <paramref name="text"/> and returning the frame's <see cref="NativeUiTextEvent"/>. When confirmed, cancelled,
    /// faulted, or when the owning mod unloads, Kiln automatically releases the game's text-input keyboard flags.</summary>
    [ClientMainThread]
    public NativeUiTextEvent TextField(NativeUiTextFieldOptions options, ref string text)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(text);
        Guard();
        var cap = Math.Clamp(options.MaxChars, 1, 1023) + 1;
        var buf = new byte[cap];
        // Leave the terminator and any incomplete UTF-8 sequence out of the input.
        Encoding.UTF8.GetEncoder().Convert(text.AsSpan(), buf.AsSpan(0, cap - 1), true,
            out _, out var initLen, out _);
        var titleB = Encoding.UTF8.GetBytes(options.Title ?? "");
        var okB = string.IsNullOrEmpty(options.ConfirmLabel) ? [] : Encoding.UTF8.GetBytes(options.ConfirmLabel);
        var cancelB = string.IsNullOrEmpty(options.CancelLabel) ? [] : Encoding.UTF8.GetBytes(options.CancelLabel);
        nuint len = (nuint)initLen;
        uint ev = 0;
        fixed (byte* bp = buf)
        fixed (byte* tp = titleB)
        fixed (byte* op = okB)
        fixed (byte* cp = cancelB)
        {
            var tf = new NativeUiNative.TextFieldDesc
            {
                Size = (uint)sizeof(NativeUiNative.TextFieldDesc),
                Flags = (uint)options.Flags,
                X = options.X,
                Y = options.Y,
                Width = options.Width,
                Height = options.Height,
                MaxChars = (uint)(cap - 1),
                Title = new NativeStr { Ptr = tp, Len = (nuint)titleB.Length },
                ConfirmLabel = new NativeStr { Ptr = op, Len = (nuint)okB.Length },
                CancelLabel = new NativeStr { Ptr = cp, Len = (nuint)cancelB.Length },
            };
            var rc = _table->DrawTextField(&tf, bp, (nuint)cap, &len, &ev);
            if (rc == NativeUiNative.ErrUnavailable) return NativeUiTextEvent.None;
            CheckNative(rc, nameof(TextField));
            var outLen = Math.Min((int)len, cap - 1);
            text = Encoding.UTF8.GetString(buf, 0, outLen);
            return (NativeUiTextEvent)ev;
        }
    }

    /// <summary>Replaces the live text inside the active native text field and moves the cursor to the end (for example
    /// on Tab autocomplete).</summary>
    [ClientMainThread]
    public bool SetTextFieldValue(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        Guard();
        var bytes = Encoding.UTF8.GetBytes(text);
        fixed (byte* p = bytes)
        {
            var rc = _table->SetTextFieldValue(new NativeStr { Ptr = p, Len = (nuint)bytes.Length });
            if (rc is NativeUiNative.ErrUnavailable or NativeUiNative.ErrNotFound) return false;
            CheckNative(rc, nameof(SetTextFieldValue));
            return true;
        }
    }

    /// <summary>Explicitly releases the game's text-input keyboard flags and closes any open virtual keyboard.</summary>
    [ClientMainThread]
    public void ReleaseTextInput()
    {
        Guard();
        var rc = _table->ReleaseTextInput();
        if (rc != NativeUiNative.ErrUnavailable) CheckNative(rc, nameof(ReleaseTextInput));
    }

    /// <summary>Opens a native scroll area inside the given rectangle. Kiln automatically closes any scroll area left
    /// open when the callback returns or throws.</summary>
    [ClientMainThread]
    public bool BeginScroll(ulong stateKey, float x, float y, float width, float height, float scrollSpeed,
        ref float offset)
    {
        Guard();
        var off = offset;
        var rc = _table->BeginScroll(stateKey, x, y, width, height, scrollSpeed, &off);
        if (rc == NativeUiNative.ErrUnavailable) return false;
        CheckNative(rc, nameof(BeginScroll));
        offset = off;
        return true;
    }

    /// <summary>Closes the innermost scroll area opened by <see cref="BeginScroll"/>.</summary>
    [ClientMainThread]
    public void EndScroll()
    {
        Guard();
        CheckNative(_table->EndScroll(), nameof(EndScroll));
    }

    /// <summary>Pushes a game UI sub-layer byte for subsequent drawing calls. Kiln pops any unpopped override at the
    /// end of the callback.</summary>
    [ClientMainThread]
    public bool PushSubLayer(byte subLayer)
    {
        Guard();
        var ord = new NativeUiNative.DrawOrderDesc
        {
            Size = (uint)sizeof(NativeUiNative.DrawOrderDesc),
            Mode = NativeUiNative.OrderSubLayer,
            SubLayer = subLayer,
        };
        var rc = _table->PushDrawOrder(&ord);
        if (rc == NativeUiNative.ErrUnavailable) return false;
        CheckNative(rc, nameof(PushSubLayer));
        return true;
    }

    /// <summary>Pushes an explicit 16-bit UI draw sort key (<c>(layerOrder &lt;&lt; 8) | subLayer</c>) with a fresh draw
    /// batch. Automatically restored when the callback ends.</summary>
    [ClientMainThread]
    public bool PushDrawKey(ushort drawKey)
    {
        Guard();
        var ord = new NativeUiNative.DrawOrderDesc
        {
            Size = (uint)sizeof(NativeUiNative.DrawOrderDesc),
            Mode = NativeUiNative.OrderKey,
            DrawKey = drawKey,
        };
        var rc = _table->PushDrawOrder(&ord);
        if (rc == NativeUiNative.ErrUnavailable) return false;
        CheckNative(rc, nameof(PushDrawKey));
        return true;
    }

    /// <summary>Shifts subsequent draws just under a live named game UI layer (for example <c>"minimapHudLayer"</c>).
    /// Automatically restored when the callback ends.</summary>
    [ClientMainThread]
    public bool PushUnderLayer(string targetLayer, uint windowId = 0)
    {
        ArgumentException.ThrowIfNullOrEmpty(targetLayer);
        Guard();
        var bytes = Encoding.UTF8.GetBytes(targetLayer);
        fixed (byte* p = bytes)
        {
            var ord = new NativeUiNative.DrawOrderDesc
            {
                Size = (uint)sizeof(NativeUiNative.DrawOrderDesc),
                Mode = NativeUiNative.OrderUnderLayer,
                WindowId = windowId,
                TargetLayer = new NativeStr { Ptr = p, Len = (nuint)bytes.Length },
            };
            var rc = _table->PushDrawOrder(&ord);
            if (rc == NativeUiNative.ErrUnavailable) return false;
            CheckNative(rc, nameof(PushUnderLayer));
            return true;
        }
    }

    /// <summary>Restores the innermost draw-order override pushed by <see cref="PushSubLayer"/>,
    /// <see cref="PushDrawKey"/>, or <see cref="PushUnderLayer"/>.</summary>
    [ClientMainThread]
    public void PopDrawOrder()
    {
        Guard();
        CheckNative(_table->PopDrawOrder(), nameof(PopDrawOrder));
    }

    /// <summary>Draws a key-hint row (and optional vertical divider) inside the pass. Returns false if the game's
    /// 16-entry key-hint array is already full. Any entries added to the UI owner's list during this pass are cleaned
    /// up when the pass ends.</summary>
    [ClientMainThread]
    public bool KeyHint(KeyChord key, string label, bool dividerBefore = false)
    {
        ArgumentNullException.ThrowIfNull(label);
        Guard();
        var bytes = Encoding.UTF8.GetBytes(label);
        fixed (byte* p = bytes)
        {
            var rc = _table->DrawKeyHint(key.VirtualKey, (uint)key.Mods,
                new NativeStr { Ptr = p, Len = (nuint)bytes.Length }, dividerBefore ? (byte)1 : (byte)0);
            if (rc is NativeUiNative.ErrUnavailable or NativeUiNative.ErrHintsFull) return false;
            CheckNative(rc, nameof(KeyHint));
            return true;
        }
    }
}

/// <summary>Builds a retained native UI command list (<see cref="Ui.NativePanel.AddList"/> and
/// <see cref="NativeUiList.Update"/>). Safe on any thread; once uploaded, the list replays directly in native C++
/// with zero C# callbacks per frame. Since Kiln 1.0.</summary>
[ClientOnly, AnyThread]
public sealed partial class NativeUiListBuilder
{
    internal NativeUiListBuilder() { }
    internal readonly List<(NativeUiNative.Cmd Cmd, byte[]? Text)> Commands = [];

    /// <summary>Records opening a game UI layer and named root widget.</summary>
    public NativeUiListBuilder BeginLayer(string name, bool fullScreen = true, int layerOrder = 0x16)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        Commands.Add((new NativeUiNative.Cmd
        {
            Size = NativeUiNative.CmdSize,
            Kind = NativeUiNative.CmdBeginLayer,
            SubLayer = fullScreen ? (byte)1 : (byte)0,
            Flags = (uint)layerOrder,
        }, Encoding.UTF8.GetBytes(name)));
        return this;
    }

    /// <summary>Records closing the innermost layer.</summary>
    public NativeUiListBuilder EndLayer()
    {
        Commands.Add((new NativeUiNative.Cmd { Size = NativeUiNative.CmdSize, Kind = NativeUiNative.CmdEndLayer }, null));
        return this;
    }

    /// <summary>Records opening a positioned child box.</summary>
    public NativeUiListBuilder BeginBox(float x, float y, float width, float height, ulong key = 0)
    {
        Commands.Add((new NativeUiNative.Cmd
        {
            Size = NativeUiNative.CmdSize,
            Kind = NativeUiNative.CmdBeginBox,
            X = x, Y = y, Width = width, Height = height,
            Key = key,
        }, null));
        return this;
    }

    /// <summary>Records closing the innermost box.</summary>
    public NativeUiListBuilder EndBox()
    {
        Commands.Add((new NativeUiNative.Cmd { Size = NativeUiNative.CmdSize, Kind = NativeUiNative.CmdEndBox }, null));
        return this;
    }

    /// <summary>Records a solid coloured rectangle.</summary>
    public NativeUiListBuilder Rect(float x, float y, float width, float height, Color color, float brightness = 1f)
    {
        Commands.Add((new NativeUiNative.Cmd
        {
            Size = NativeUiNative.CmdSize,
            Kind = NativeUiNative.CmdRect,
            X = x, Y = y, Width = width, Height = height,
            Rgba = NativeUiNative.PackColor(color),
            Brightness = brightness,
        }, null));
        return this;
    }

    /// <summary>Records a game dialog frame box (<c>ui.fancyBox</c>).</summary>
    public NativeUiListBuilder FancyBox(float x, float y, float width, float height, int style = 8, float alpha = 1f)
    {
        Commands.Add((new NativeUiNative.Cmd
        {
            Size = NativeUiNative.CmdSize,
            Kind = NativeUiNative.CmdFancyBox,
            X = x, Y = y, Width = width, Height = height,
            Style = (uint)style,
            Brightness = alpha,
        }, null));
        return this;
    }

    /// <summary>Records a nine-slice game picture.</summary>
    public NativeUiListBuilder NineSlice(float x, float y, float width, float height, NativeUiImageRef image,
        float left, float top, float right, float bottom, Color color, float brightness = 1f)
    {
        var c = new NativeUiNative.Cmd
        {
            Size = NativeUiNative.CmdSize,
            Kind = NativeUiNative.CmdNineSlice,
            X = x, Y = y, Width = width, Height = height,
            Rgba = NativeUiNative.PackColor(color),
            Brightness = brightness,
            ImageRef = image.ToNative(),
            Border0 = left, Border1 = top, Border2 = right, Border3 = bottom,
        };
        Commands.Add((c, null));
        return this;
    }

    /// <summary>Records styled text.</summary>
    public NativeUiListBuilder Text(float x, float y, float width, float height, string text,
        NativeUiTextStyle? style = null)
    {
        ArgumentNullException.ThrowIfNull(text);
        var s = style ?? new NativeUiTextStyle();
        Commands.Add((new NativeUiNative.Cmd
        {
            Size = NativeUiNative.CmdSize,
            Kind = NativeUiNative.CmdText,
            X = x, Y = y, Width = width, Height = height,
            Rgba = NativeUiNative.PackColor(s.Color),
            Brightness = s.Alpha,
            Style = (uint)s.Align,
            Flags = (uint)s.Variant,
            ImageId = s.BundleStyle,
        }, Encoding.UTF8.GetBytes(text)));
        return this;
    }

    /// <summary>Records drawing an existing game UI image by its numeric id.</summary>
    public NativeUiListBuilder Image(float x, float y, float width, float height, uint imageId, Color? tint = null,
        float brightness = 1f)
    {
        Commands.Add((new NativeUiNative.Cmd
        {
            Size = NativeUiNative.CmdSize,
            Kind = NativeUiNative.CmdImage,
            X = x, Y = y, Width = width, Height = height,
            ImageId = imageId,
            Rgba = NativeUiNative.PackColor(tint ?? Color.White),
            Brightness = brightness,
        }, null));
        return this;
    }

    /// <summary>Records drawing an existing game UI image by its 16-byte reference (with optional sub-UVs).</summary>
    public NativeUiListBuilder Image(float x, float y, float width, float height, NativeUiImageRef image,
        Color? tint = null, float brightness = 1f, float u0 = 0f, float v0 = 0f, float u1 = 0f, float v1 = 0f)
    {
        Commands.Add((new NativeUiNative.Cmd
        {
            Size = NativeUiNative.CmdSize,
            Kind = NativeUiNative.CmdImageRef,
            X = x, Y = y, Width = width, Height = height,
            ImageRef = image.ToNative(),
            Border0 = u0, Border1 = v0, Border2 = u1, Border3 = v1,
            Rgba = NativeUiNative.PackColor(tint ?? Color.White),
            Brightness = brightness,
        }, null));
        return this;
    }

    /// <summary>Records pushing a sub-layer byte.</summary>
    public NativeUiListBuilder PushSubLayer(byte subLayer)
    {
        Commands.Add((new NativeUiNative.Cmd
        {
            Size = NativeUiNative.CmdSize,
            Kind = NativeUiNative.CmdPushDrawOrder,
            Style = NativeUiNative.OrderSubLayer,
            SubLayer = subLayer,
        }, null));
        return this;
    }

    /// <summary>Records pushing an explicit 16-bit draw key.</summary>
    public NativeUiListBuilder PushDrawKey(ushort drawKey)
    {
        Commands.Add((new NativeUiNative.Cmd
        {
            Size = NativeUiNative.CmdSize,
            Kind = NativeUiNative.CmdPushDrawOrder,
            Style = NativeUiNative.OrderKey,
            DrawKey = drawKey,
        }, null));
        return this;
    }

    /// <summary>Records shifting draws under a live named layer.</summary>
    public NativeUiListBuilder PushUnderLayer(string targetLayer, uint windowId = 0)
    {
        ArgumentException.ThrowIfNullOrEmpty(targetLayer);
        Commands.Add((new NativeUiNative.Cmd
        {
            Size = NativeUiNative.CmdSize,
            Kind = NativeUiNative.CmdPushDrawOrder,
            Style = NativeUiNative.OrderUnderLayer,
            Key = windowId,
        }, Encoding.UTF8.GetBytes(targetLayer)));
        return this;
    }

    /// <summary>Records popping the innermost draw-order override.</summary>
    public NativeUiListBuilder PopDrawOrder()
    {
        Commands.Add((new NativeUiNative.Cmd
        {
            Size = NativeUiNative.CmdSize,
            Kind = NativeUiNative.CmdPopDrawOrder,
        }, null));
        return this;
    }

    /// <summary>Records a key-hint row.</summary>
    public NativeUiListBuilder KeyHint(KeyChord key, string label, bool dividerBefore = false)
    {
        ArgumentNullException.ThrowIfNull(label);
        Commands.Add((new NativeUiNative.Cmd
        {
            Size = NativeUiNative.CmdSize,
            Kind = NativeUiNative.CmdKeyHint,
            Style = key.VirtualKey,
            Flags = (uint)key.Mods,
            SubLayer = dividerBefore ? (byte)1 : (byte)0,
        }, Encoding.UTF8.GetBytes(label)));
        return this;
    }
}

/// <summary>A live native UI pass registered by <see cref="Ui.NativePanel.AddPass"/>. Dispose on any thread to
/// unregister it. Since Kiln 1.0.</summary>
[ClientOnly, AnyThread]
public sealed class NativeUiPass : IDisposable
{
    private readonly Action _remove;
    private readonly Func<bool>? _alive;
    private int _disposed;

    internal NativeUiPass(NativeUiPart part, NativeUiPhase phase, int order, ulong handle, Action remove, Func<bool>? alive = null)
    {
        _alive = alive;
        Part = part;
        Phase = phase;
        Order = order;
        Handle = handle;
        _remove = remove;
    }

    /// <summary>The UI part this pass runs in.</summary>
    public NativeUiPart Part { get; }

    /// <summary>Before or after the game's content.</summary>
    public NativeUiPhase Phase { get; }

    /// <summary>Sort order among passes in the same part and phase (lower runs first).</summary>
    public int Order { get; }

    /// <summary>Native handle (0 if registration was refused as a late call).</summary>
    public ulong Handle { get; }

    /// <summary>True while this pass is registered and its owner is active.</summary>
    public bool Active => Handle != 0 && Volatile.Read(ref _disposed) == 0 && (_alive?.Invoke() ?? true);

    /// <summary>Unregisters this pass. Safe to call multiple times or from inside the pass callback itself.</summary>
    [AnyThread]
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _remove();
    }
}

/// <summary>A live retained native UI draw list registered by <see cref="Ui.NativePanel.AddList"/>. Replays purely in
/// native C++ every frame with zero C# callbacks. Safe to update or dispose from any thread. Since Kiln 1.0.</summary>
[ClientOnly, AnyThread]
public sealed class NativeUiList : IDisposable
{
    private readonly Func<Action<NativeUiListBuilder>, bool> _update;
    private readonly Func<int> _count;
    private readonly Action _remove;
    private int _disposed;

    internal NativeUiList(NativeUiPart part, NativeUiPhase phase, int order, ulong handle,
        Func<Action<NativeUiListBuilder>, bool> update, Func<int> count, Action remove)
    {
        Part = part;
        Phase = phase;
        Order = order;
        Handle = handle;
        _update = update;
        _count = count;
        _remove = remove;
    }

    /// <summary>The UI part this recorded list replays in.</summary>
    public NativeUiPart Part { get; }

    /// <summary>Before or after the game's content.</summary>
    public NativeUiPhase Phase { get; }

    /// <summary>Sort order among passes and lists in the same part and phase (lower runs first).</summary>
    public int Order { get; }

    /// <summary>Native handle (0 if registration was refused as a late call).</summary>
    public ulong Handle { get; }

    /// <summary>True while this recorded list has not been disposed.</summary>
    public bool Active => Handle != 0 && Volatile.Read(ref _disposed) == 0;

    /// <summary>Number of recorded commands currently stored natively.</summary>
    [AnyThread]
    public int CommandCount => Active ? _count() : 0;

    /// <summary>Atomically replaces the recorded commands. Safe from any thread.</summary>
    [AnyThread]
    public bool Update(Action<NativeUiListBuilder> build)
    {
        ArgumentNullException.ThrowIfNull(build);
        return Active && _update(build);
    }

    /// <summary>Removes this recorded list. Safe to call multiple times from any thread.</summary>
    [AnyThread]
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _remove();
    }
}

public static partial class Ui
{
    /// <summary>Drawing inside the game's own immediate-mode UI (<c>kiln.ui.native</c>): callbacks inside chosen game UI
    /// parts (before or after the game's content, ordered across mods), game widgets (boxes, styled text, existing
    /// pictures, buttons, sliders, toggles, text fields with keyboard handling, scroll areas, draw order), automatic
    /// clean-up of open widgets and key hints, and retained recorded draw lists with zero C# calls per frame.
    /// Callbacks run on the game client's main (UI) thread (<see cref="ClientMainThreadAttribute"/>). Zero cost when
    /// unused: nothing is hooked until a mod registers a pass or recorded list. Client only; capability
    /// <c>ui.native_pass</c>. Since Kiln 1.0.</summary>
    [ClientOnly]
    public static partial class NativePanel
    {
        /// <summary>The capability row for native game-UI drawing: <c>ui.native_pass</c>.</summary>
        public const string Capability = "ui.native_pass";

        /// <summary>True when <c>kiln.ui.native</c> is available on this game client. A check only: does not install
        /// any hooks. Any thread.</summary>
        [AnyThread, CapabilityGuard(Capability)]
        public static bool Available => NativeUiRuntime.Status().Available;

        /// <summary>Why <see cref="Available"/> is false in plain words; empty when available. Any thread.</summary>
        [AnyThread]
        public static string UnavailableReason
        {
            get
            {
                var s = NativeUiRuntime.Status();
                return s.Available ? "" : s.Reason;
            }
        }

        /// <summary>Current status, active counts, fault/clean-up counters and measured timings. Any thread.</summary>
        [AnyThread]
        public static NativeUiStatus Status => NativeUiRuntime.Status();

        /// <summary>Registers a per-frame callback inside <paramref name="part"/>, before or after the game's content,
        /// ordered by <paramref name="order"/> (lower runs first). <paramref name="draw"/> runs on the game client's
        /// main (UI) thread (<see cref="ClientMainThreadAttribute"/>). Safe to register from any thread.</summary>
        /// <exception cref="KilnUnavailableException"><see cref="Available"/> is false.</exception>
        /// <exception cref="InvalidOperationException">The calling mod is unloading.</exception>
        [AnyThread, RequiresCapability(Capability)]
        public static NativeUiPass AddPass(NativeUiPart part, Action<NativeUiDraw> draw,
            NativeUiPhase phase = NativeUiPhase.After, int order = 0)
        {
            ArgumentNullException.ThrowIfNull(draw);
            return NativeUiRuntime.AddPass(part, draw, phase, order);
        }

        /// <summary>Registers a retained command list that replays directly in native C++ inside <paramref name="part"/>
        /// with zero C# callbacks per frame. Safe to register and update from any thread.</summary>
        /// <exception cref="KilnUnavailableException"><see cref="Available"/> is false.</exception>
        /// <exception cref="InvalidOperationException">The calling mod is unloading.</exception>
        [AnyThread, RequiresCapability(Capability)]
        public static NativeUiList AddList(NativeUiPart part, Action<NativeUiListBuilder> build,
            NativeUiPhase phase = NativeUiPhase.After, int order = 0)
        {
            ArgumentNullException.ThrowIfNull(build);
            return NativeUiRuntime.AddList(part, build, phase, order);
        }

        /// <summary>Reads back registered passes and recorded lists, ordered by part, phase and sort order. Set
        /// <paramref name="ownOnly"/> to true to list only the calling mod's registrations. Any thread.</summary>
        [AnyThread]
        public static IReadOnlyList<NativeUiPassInfo> Passes(bool ownOnly = false) => NativeUiRuntime.ListPasses(ownOnly);
    }
}

internal static unsafe class NativeUiNative
{
    public const string Service = "kiln.ui.native";
    public const int Ok = 0, ErrInvalidArgument = 1, ErrNotFound = 2, ErrUnavailable = 3,
        ErrWrongThread = 4, ErrBufferTooSmall = 5, ErrRevoked = 6, ErrInternal = 7,
        ErrOutsidePass = 100, ErrNesting = 101, ErrHintsFull = 102;

    public const uint PassDrawing = 1, PassTextDialog = 2;
    public const uint OrderSubLayer = 0, OrderKey = 1, OrderUnderLayer = 2;
    public const uint StatusAvailable = 1, StatusHooked = 2, StatusHintGuard = 4,
        StatusDrawOrder = 8, StatusTextField = 16, StatusOption = 32;

    public const uint CmdBeginLayer = 1, CmdEndLayer = 2, CmdBeginBox = 3, CmdEndBox = 4,
        CmdRect = 5, CmdFancyBox = 6, CmdNineSlice = 7, CmdText = 8, CmdImage = 9,
        CmdImageRef = 10, CmdPushDrawOrder = 11, CmdPopDrawOrder = 12, CmdKeyHint = 13;

    public static uint CmdSize => (uint)sizeof(Cmd);

    public static uint PackColor(Color c) =>
        (uint)c.R | ((uint)c.G << 8) | ((uint)c.B << 16) | ((uint)c.A << 24);

    [StructLayout(LayoutKind.Sequential)]
    public struct BundleValue
    {
        public uint Style, Rgba;
        public float X, Y;
        public ImageRef Image;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ImageRef
    {
        public byte B0, B1, B2, B3, B4, B5, B6, B7, B8, B9, B10, B11, B12, B13, B14, B15;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct PassInfo
    {
        public uint Size, Part, Phase, Flags;
        public ulong Frame, Handle;
        public float CanvasWidth, CanvasHeight, PixelsPerUnit;
        public uint Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct TextStyle
    {
        public uint Size, Rgba;
        public float Alpha;
        public uint Align, Variant, Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct TextFieldDesc
    {
        public uint Size, Flags;
        public float X, Y, Width, Height;
        public uint MaxChars, Reserved;
        public NativeStr Title, ConfirmLabel, CancelLabel;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct DrawOrderDesc
    {
        public uint Size, Mode;
        public ushort DrawKey;
        public byte SubLayer, Reserved0;
        public uint WindowId;
        public NativeStr TargetLayer;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Cmd
    {
        public uint Size, Kind;
        public float X, Y, Width, Height;
        public uint Rgba;
        public float Brightness;
        public uint Style, Flags, ImageId;
        public ushort DrawKey;
        public byte SubLayer, Reserved0;
        public ulong Key;
        public ImageRef ImageRef;
        public float Border0, Border1, Border2, Border3;
        public NativeStr Text;
        public ulong Reserved1;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct PassRecord
    {
        public uint Size, Part, Phase;
        public int Order;
        public ulong Handle, Owner;
        public uint IsList, CmdCount, Disabled, Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct StatusStruct
    {
        public uint Size, Flags, ActivePasses, ActiveLists, HookedParts, Reserved;
        public ulong CallbackRuns, ListReplays, CallbackNsTotal, ListNsTotal, Faults, AutoClosed, HintsRestored;
        public fixed byte Reason[160];
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Table
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<StatusStruct*, int> Status;
        public delegate* unmanaged[Cdecl]<ulong, uint, uint, int,
            delegate* unmanaged[Cdecl]<PassInfo*, void*, void>, void*,
            delegate* unmanaged[Cdecl]<void*, void>, ulong*, int> Subscribe;
        public delegate* unmanaged[Cdecl]<ulong, int> Unsubscribe;
        public delegate* unmanaged[Cdecl]<ulong, PassRecord*, uint, uint*, int> ListPasses;
        public delegate* unmanaged[Cdecl]<ulong, uint, uint, int, Cmd*, uint, ulong*, int> ListSet;
        public delegate* unmanaged[Cdecl]<ulong, Cmd*, uint, int> ListUpdate;
        public delegate* unmanaged[Cdecl]<ulong, int> ListRemove;
        public delegate* unmanaged[Cdecl]<ulong, uint*, int> ListCount;
        public delegate* unmanaged[Cdecl]<NativeStr, byte, uint, int> BeginLayer;
        public delegate* unmanaged[Cdecl]<int> EndLayer;
        public delegate* unmanaged[Cdecl]<float, float, float, float, ulong, float*, int> BeginBox;
        public delegate* unmanaged[Cdecl]<int> EndBox;
        public delegate* unmanaged[Cdecl]<float, float, float, float, uint, float, int> DrawRect;
        public delegate* unmanaged[Cdecl]<float, float, float, float, uint, float, int> DrawFancyBox;
        public delegate* unmanaged[Cdecl]<float, float, float, float, ImageRef*, float*, uint, float, int> DrawNineSlice;
        public delegate* unmanaged[Cdecl]<float, float, float, float, NativeStr, TextStyle*, int> DrawText;
        public delegate* unmanaged[Cdecl]<float, float, float, float, uint, uint, float, int> DrawImage;
        public delegate* unmanaged[Cdecl]<float, float, float, float, ImageRef*, float*, uint, float, int> DrawImageRef;
        public delegate* unmanaged[Cdecl]<ImageRef*, uint*, int> ResolveImage;
        public delegate* unmanaged[Cdecl]<float, float, float, float, NativeStr, uint, byte*, int> DrawButton;
        public delegate* unmanaged[Cdecl]<float, float, float, float, NativeStr, float, float, float*, int*, uint, byte*, int> DrawSlider;
        public delegate* unmanaged[Cdecl]<float, float, float, float, NativeStr, NativeStr, NativeStr, byte*, uint, byte*, int> DrawToggle;
        public delegate* unmanaged[Cdecl]<TextFieldDesc*, byte*, nuint, nuint*, uint*, int> DrawTextField;
        public delegate* unmanaged[Cdecl]<NativeStr, int> SetTextFieldValue;
        public delegate* unmanaged[Cdecl]<int> ReleaseTextInput;
        public delegate* unmanaged[Cdecl]<ulong, float, float, float, float, float, float*, int> BeginScroll;
        public delegate* unmanaged[Cdecl]<int> EndScroll;
        public delegate* unmanaged[Cdecl]<DrawOrderDesc*, int> PushDrawOrder;
        public delegate* unmanaged[Cdecl]<int> PopDrawOrder;
        public delegate* unmanaged[Cdecl]<uint, uint, NativeStr, byte, int> DrawKeyHint;
        public delegate* unmanaged[Cdecl]<ulong, uint, uint, byte*, nuint, ulong*, int> PictureCreate;
        public delegate* unmanaged[Cdecl]<ulong, ulong, byte*, nuint, int> PictureUpdate;
        public delegate* unmanaged[Cdecl]<ulong, ulong, int> PictureRelease;
        public delegate* unmanaged[Cdecl]<ulong, ulong, ulong> PictureOverlay;
        public delegate* unmanaged[Cdecl]<float, float, float, float, ulong, uint, float, int> DrawPicture;
        public delegate* unmanaged[Cdecl]<uint, NativeStr, BundleValue*, int> ReadBundle;
        public delegate* unmanaged[Cdecl]<NativeStr, float, TextStyle*, float*, int> MeasureText;
    }

    private static Table* _override;
    private static Table* _cached;
    private static int _tried;

    internal static Table* T
    {
        get
        {
            if (_override != null) return _override;
            if (_cached == null && Interlocked.Exchange(ref _tried, 1) == 0)
            {
                Table* t = null;
                try { t = (Table*)Services.Get<ServiceHeader>(Service, 1); }
                catch (Exception e) when (e is InvalidOperationException or TypeLoadException or DllNotFoundException) { }
                if (t != null && t->Header.Size >= 248 && t->Status != null && t->Subscribe != null)
                    _cached = t;
            }
            return _cached;
        }
    }

    internal static Table* SetForTests(Table* table)
    {
        var prev = _override;
        _override = table;
        return prev;
    }

    internal static string ReadReason(in StatusStruct st)
    {
        fixed (byte* p = st.Reason)
        {
            var len = 0;
            while (len < 160 && p[len] != 0) len++;
            return len == 0 ? "" : Encoding.UTF8.GetString(p, len);
        }
    }

    internal static void ReportRows()
    {
        var t = T;
        if (t == null)
        {
            var (reason, why) = ServiceCaps.MissingService(Service,
                "kiln.ui.native is not available here (dedicated server or older kiln-ui.dll)");
            Capabilities.Report(Ui.NativePanel.Capability, CapabilityState.Unavailable, reason, why);
            return;
        }
        StatusStruct st = default;
        st.Size = (uint)sizeof(StatusStruct);
        if (t->Status(&st) == Ok && (st.Flags & StatusAvailable) != 0)
        {
            Capabilities.Report(Ui.NativePanel.Capability, CapabilityState.Available);
            return;
        }
        var whyText = ReadReason(in st);
        if (string.IsNullOrEmpty(whyText)) whyText = "kiln.ui.native is unavailable on this game build";
        Capabilities.Report(Ui.NativePanel.Capability, CapabilityState.Unavailable, CapabilityReason.SymbolMissing, whyText);
    }
}

internal static unsafe class NativeUiRuntime
{
    private sealed class LivePass(ModContext? mod, Action<NativeUiDraw> draw, NativeUiNative.Table* table, nint token)
    {
        public readonly ModContext? Mod = mod;
        public readonly Action<NativeUiDraw> Draw = draw;
        public readonly NativeUiNative.Table* Table = table;
        public readonly nint Token = token;
        public ulong Handle;
        public volatile bool Removed;
    }

    private sealed class LiveList(ModContext? mod, NativeUiNative.Table* table, ulong handle)
    {
        public readonly ModContext? Mod = mod;
        public readonly NativeUiNative.Table* Table = table;
        public readonly ulong Handle = handle;
        public volatile bool Removed;
    }

    private static readonly ConcurrentDictionary<nint, LivePass> LivePasses = new();
    private static readonly ConcurrentDictionary<ulong, LiveList> LiveLists = new();
    private static long _nextToken;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void NativeCallback(NativeUiNative.PassInfo* info, void* user)
    {
        if (info == null || user == null) return;
        if (!LivePasses.TryGetValue((nint)user, out var entry) || entry.Removed) return;
        var draw = new NativeUiDraw(entry.Table, in *info);
        try
        {
            if (UiModCalls.Invoke(entry.Mod, entry.Draw, draw, "Ui.NativePanel.Pass")) return;
        }
        catch (Exception)
        {
            // Even a fault in the mod's logger or attribution must stop at this boundary.
        }
        finally
        {
            draw.Deactivate();
        }
        // Invoke reports a managed exception as false. Native SEH cannot see it.
        entry.Removed = true;
        entry.Table->ReleaseTextInput();
        entry.Table->Unsubscribe(info->Handle);
        LivePasses.TryRemove(entry.Token, out _);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void NativeRelease(void* user)
    {
        if (user != null && LivePasses.TryRemove((nint)user, out var entry)) entry.Removed = true;
    }

    internal static NativeUiStatus Status()
    {
        var t = NativeUiNative.T;
        if (t == null)
        {
            var (_, why) = ServiceCaps.MissingService(NativeUiNative.Service,
                "kiln.ui.native is not available here (dedicated server or older kiln-ui.dll)");
            return new NativeUiStatus(false, false, false, false, false, false, 0, 0, 0, 0, 0, 0, 0, 0, 0, why);
        }
        NativeUiNative.StatusStruct st = default;
        st.Size = (uint)sizeof(NativeUiNative.StatusStruct);
        var rc = t->Status(&st);
        if (rc != NativeUiNative.Ok)
            return new NativeUiStatus(false, false, false, false, false, false, 0, 0, 0, 0, 0, 0, 0, 0, 0,
                $"kiln.ui.native status failed (code {rc})");
        var reason = NativeUiNative.ReadReason(in st);
        var avail = (st.Flags & NativeUiNative.StatusAvailable) != 0;
        if (!avail && string.IsNullOrEmpty(reason)) reason = "kiln.ui.native is unavailable on this game build";
        return new NativeUiStatus(
            Available: avail,
            Hooked: (st.Flags & NativeUiNative.StatusHooked) != 0,
            HintGuard: (st.Flags & NativeUiNative.StatusHintGuard) != 0,
            DrawOrder: (st.Flags & NativeUiNative.StatusDrawOrder) != 0,
            TextField: (st.Flags & NativeUiNative.StatusTextField) != 0,
            ToggleOption: (st.Flags & NativeUiNative.StatusOption) != 0,
            ActivePasses: (int)st.ActivePasses,
            ActiveLists: (int)st.ActiveLists,
            CallbackRuns: st.CallbackRuns,
            ListReplays: st.ListReplays,
            CallbackNanoseconds: st.CallbackNsTotal,
            ListNanoseconds: st.ListNsTotal,
            Faults: st.Faults,
            AutoClosed: st.AutoClosed,
            HintsRestored: st.HintsRestored,
            Reason: reason);
    }

    internal static NativeUiPass AddPass(NativeUiPart part, Action<NativeUiDraw> draw, NativeUiPhase phase, int order, Delegate? source = null)
    {
        if (!UiModCalls.TryCaller("Ui.NativePanel.AddPass", source ?? draw, out var mod))
            return new NativeUiPass(part, phase, order, 0, static () => { });
        UiModCalls.RequireAlive(mod);
        var t = NativeUiNative.T;
        if (t == null)
            throw new KilnUnavailableException(Ui.NativePanel.Capability, Status().Reason);
        UiModCalls.Watch(mod);

        var token = (nint)Interlocked.Increment(ref _nextToken);
        var entry = new LivePass(mod, draw, t, token);
        LivePasses[token] = entry;

        ulong handle = 0;
        var rc = t->Subscribe(UiModCalls.OwnerId(mod), (uint)part, (uint)phase, order,
            &NativeCallback, (void*)token, &NativeRelease, &handle);
        if (rc != NativeUiNative.Ok)
        {
            LivePasses.TryRemove(token, out _);
            if (rc == NativeUiNative.ErrInvalidArgument)
                throw new ArgumentException($"Invalid part ({part}) or phase ({phase}).");
            if (rc == NativeUiNative.ErrUnavailable)
                throw new KilnUnavailableException(Ui.NativePanel.Capability, Status().Reason);
            throw new InvalidOperationException($"Ui.NativePanel.AddPass failed (code {rc}): {Status().Reason}");
        }
        var liveHandle = handle;
        entry.Handle = liveHandle;
        if (entry.Removed || mod is { Alive: false })
        {
            entry.Removed = true;
            t->Unsubscribe(liveHandle);
            LivePasses.TryRemove(token, out _);
            return new NativeUiPass(part, phase, order, 0, static () => { });
        }
        return new NativeUiPass(part, phase, order, liveHandle, () =>
        {
            entry.Removed = true;
            t->Unsubscribe(liveHandle);
            LivePasses.TryRemove(token, out _);
        }, () => !entry.Removed);
    }

    internal static NativeUiList AddList(NativeUiPart part, Action<NativeUiListBuilder> build, NativeUiPhase phase, int order)
    {
        if (!UiModCalls.TryCaller("Ui.NativePanel.AddList", build, out var mod))
            return new NativeUiList(part, phase, order, 0, static _ => false, static () => 0, static () => { });
        UiModCalls.RequireAlive(mod);
        var t = NativeUiNative.T;
        if (t == null)
            throw new KilnUnavailableException(Ui.NativePanel.Capability, Status().Reason);
        UiModCalls.Watch(mod);

        var builder = new NativeUiListBuilder();
        build(builder);
        if (mod is { Alive: false })
            return new NativeUiList(part, phase, order, 0, static _ => false, static () => 0, static () => { });

        ulong handle = 0;
        var rc = WithPinnedCommands(builder.Commands, (ptr, count) =>
        {
            ulong h = 0;
            var r = t->ListSet(UiModCalls.OwnerId(mod), (uint)part, (uint)phase, order, ptr, count, &h);
            handle = h;
            return r;
        });
        if (rc != NativeUiNative.Ok)
        {
            if (rc == NativeUiNative.ErrInvalidArgument)
                throw new ArgumentException($"Invalid part ({part}), phase ({phase}), or recorded command.");
            if (rc == NativeUiNative.ErrUnavailable)
                throw new KilnUnavailableException(Ui.NativePanel.Capability, Status().Reason);
            throw new InvalidOperationException($"Ui.NativePanel.AddList failed (code {rc}): {Status().Reason}");
        }

        var liveHandle = handle;
        var entry = new LiveList(mod, t, liveHandle);
        LiveLists[liveHandle] = entry;
        if (mod is { Alive: false })
        {
            entry.Removed = true;
            t->ListRemove(liveHandle);
            LiveLists.TryRemove(liveHandle, out _);
            return new NativeUiList(part, phase, order, 0, static _ => false, static () => 0, static () => { });
        }

        return new NativeUiList(
            part, phase, order, liveHandle,
            update: nextBuild =>
            {
                if (entry.Removed) return false;
                var b = new NativeUiListBuilder();
                nextBuild(b);
                if (entry.Removed || entry.Mod is { Alive: false }) return false;
                return WithPinnedCommands(b.Commands, (ptr, count) => t->ListUpdate(liveHandle, ptr, count)) == NativeUiNative.Ok;
            },
            count: () =>
            {
                if (entry.Removed) return 0;
                uint n = 0;
                return t->ListCount(liveHandle, &n) == NativeUiNative.Ok ? (int)n : 0;
            },
            remove: () =>
            {
                entry.Removed = true;
                t->ListRemove(liveHandle);
                LiveLists.TryRemove(liveHandle, out _);
            });
    }

    internal static IReadOnlyList<NativeUiPassInfo> ListPasses(bool ownOnly)
    {
        var t = NativeUiNative.T;
        if (t == null) return [];
        ulong owner = 0;
        if (ownOnly)
        {
            if (!UiModCalls.TryOwner("Ui.NativePanel.Passes", out var mod)) return [];
            owner = UiModCalls.OwnerId(mod);
        }
        uint cap = 32;
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var buf = new NativeUiNative.PassRecord[cap];
            uint count = 0;
            fixed (NativeUiNative.PassRecord* p = buf)
            {
                var rc = t->ListPasses(owner, p, cap, &count);
                if (rc == NativeUiNative.ErrBufferTooSmall && count > cap)
                {
                    cap = count;
                    continue;
                }
                if (rc != NativeUiNative.Ok && rc != NativeUiNative.ErrBufferTooSmall) return [];
                var n = (int)Math.Min(count, cap);
                var result = new NativeUiPassInfo[n];
                for (var i = 0; i < n; i++)
                {
                    ref readonly var r = ref buf[i];
                    result[i] = new NativeUiPassInfo(
                        (NativeUiPart)r.Part,
                        (NativeUiPhase)r.Phase,
                        r.Order,
                        r.Handle,
                        r.Owner,
                        r.IsList != 0,
                        (int)r.CmdCount,
                        r.Disabled != 0);
                }
                return result;
            }
        }
        return [];
    }

    internal static void RemoveOwnedBy(ModContext? mod)
    {
        if (mod is null) return;
        NativeUiPicture.Retire(mod);
        foreach (var (token, pass) in LivePasses)
        {
            if (!ReferenceEquals(pass.Mod, mod)) continue;
            pass.Removed = true;
            if (pass.Handle != 0) pass.Table->Unsubscribe(pass.Handle);
            LivePasses.TryRemove(token, out _);
        }
        foreach (var (handle, list) in LiveLists)
        {
            if (!ReferenceEquals(list.Mod, mod)) continue;
            list.Removed = true;
            list.Table->ListRemove(handle);
            LiveLists.TryRemove(handle, out _);
        }
    }

    internal static void ClearForTests()
    {
        LivePasses.Clear();
        LiveLists.Clear();
    }

    private delegate int PinnedCmdAction(NativeUiNative.Cmd* cmds, uint count);

    private static int WithPinnedCommands(List<(NativeUiNative.Cmd Cmd, byte[]? Text)> items, PinnedCmdAction action)
    {
        var count = items.Count;
        if (count == 0) return action(null, 0);
        var arr = new NativeUiNative.Cmd[count];
        var pins = new GCHandle[count];
        var pinCount = 0;
        try
        {
            for (var i = 0; i < count; i++)
            {
                arr[i] = items[i].Cmd;
                if (items[i].Text is { Length: > 0 } bytes)
                {
                    var gh = GCHandle.Alloc(bytes, GCHandleType.Pinned);
                    pins[pinCount++] = gh;
                    arr[i].Text = new NativeStr { Ptr = (byte*)gh.AddrOfPinnedObject(), Len = (nuint)bytes.Length };
                }
            }
            fixed (NativeUiNative.Cmd* p = arr) return action(p, (uint)count);
        }
        finally
        {
            for (var i = 0; i < pinCount; i++) pins[i].Free();
        }
    }
}
