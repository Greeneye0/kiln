// SPDX-License-Identifier: MIT
// UiDraw.ColorPicker's colour maths (UiColorMath): RGB to HSV and back for every channel step, hue wrapping and clamping,
// the pointer-to-colour mapping of the saturation/value square and the hue bar (clamped at and beyond their edges), and the
// remembered hue and saturation of a grey or black pick; and the widget's keyboard and gamepad navigation (arrow keys and the
// D-pad on the focused square and bar, claimed only while the pick can move, a focus ring, nothing allocated per frame).
#pragma warning disable KILNX033 // the experimental D-pad keys under test
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.UiColorPickerTests;

public sealed class UiColorPickerTests
{
    [Fact]
    public void Every_rgb_colour_survives_a_round_trip_through_hsv()
    {
        for (var r = 0; r <= 255; r += 5)
        for (var g = 0; g <= 255; g += 5)
        for (var b = 0; b <= 255; b += 5)
        {
            var c = new Color((byte)r, (byte)g, (byte)b, 77);
            var (h, s, v) = UiColorMath.ToHsv(c);
            Assert.InRange(h, 0f, 1f);
            Assert.True(h < 1f);
            Assert.InRange(s, 0f, 1f);
            Assert.InRange(v, 0f, 1f);
            Assert.Equal(c, UiColorMath.FromHsv(h, s, v, 77));
        }
        // the channel extremes in between the steps
        foreach (var x in new byte[] { 1, 2, 127, 128, 253, 254 })
        {
            var c = new Color(x, (byte)(255 - x), (byte)(x / 2), 255);
            var (h, s, v) = UiColorMath.ToHsv(c);
            Assert.Equal(c, UiColorMath.FromHsv(h, s, v, 255));
        }
    }

    [Fact]
    public void Known_colours_have_their_hues()
    {
        Assert.Equal((0f, 1f, 1f), UiColorMath.ToHsv(new Color(255, 0, 0)));
        Assert.Equal(1f / 3, UiColorMath.ToHsv(new Color(0, 255, 0)).H, 5);
        Assert.Equal(2f / 3, UiColorMath.ToHsv(new Color(0, 0, 255)).H, 5);
        Assert.Equal(1f / 6, UiColorMath.ToHsv(new Color(255, 255, 0)).H, 5);
        Assert.Equal((0f, 0f, 0f), UiColorMath.ToHsv(new Color(0, 0, 0)));
        var grey = UiColorMath.ToHsv(new Color(128, 128, 128));
        Assert.Equal(0f, grey.S);
        Assert.Equal(128f / 255, grey.V, 5);

        Assert.Equal(new Color(255, 0, 0), UiColorMath.FromHsv(0, 1, 1));
        Assert.Equal(new Color(0, 255, 255), UiColorMath.FromHsv(0.5f, 1, 1));
        Assert.Equal(new Color(255, 255, 255), UiColorMath.FromHsv(0.7f, 0, 1));
        Assert.Equal(new Color(0, 0, 0), UiColorMath.FromHsv(0.7f, 1, 0));
    }

    [Fact]
    public void Out_of_range_inputs_are_clamped_and_hue_wraps()
    {
        Assert.Equal(UiColorMath.FromHsv(0.25f, 1, 1), UiColorMath.FromHsv(1.25f, 1, 1));
        Assert.Equal(UiColorMath.FromHsv(0.75f, 1, 1), UiColorMath.FromHsv(-0.25f, 1, 1));
        Assert.Equal(UiColorMath.FromHsv(0, 1, 1), UiColorMath.FromHsv(1f, 1, 1));
        Assert.Equal(UiColorMath.FromHsv(0.3f, 1, 1), UiColorMath.FromHsv(0.3f, 7, 1));
        Assert.Equal(UiColorMath.FromHsv(0.3f, 0, 0.5f), UiColorMath.FromHsv(0.3f, -2, 0.5f));
        Assert.Equal(new Color(0, 0, 0), UiColorMath.FromHsv(0.3f, 1, -1));
        Assert.Equal(UiColorMath.FromHsv(0.3f, 0.5f, 1), UiColorMath.FromHsv(0.3f, 0.5f, 9));
        Assert.Equal(new Color(0, 0, 0, 9), UiColorMath.FromHsv(float.NaN, float.NaN, float.NaN, 9));
        Assert.Equal(UiColorMath.FromHsv(0, 1, 1), UiColorMath.FromHsv(float.PositiveInfinity, 1, 1));
        Assert.Equal(0f, UiColorMath.Clamp01(float.NaN));
        Assert.Equal(1f, UiColorMath.Clamp01(float.PositiveInfinity));
        Assert.Equal(0f, UiColorMath.Clamp01(-3));
        Assert.Equal(0.5f, UiColorMath.Clamp01(0.5f));
    }

    [Fact]
    public void The_pointer_maps_to_saturation_value_and_hue_clamped_to_the_widget()
    {
        // the square: saturation left to right, value top (1) to bottom (0)
        Assert.Equal((0f, 1f), UiColorMath.PickSv(100, 50, 100, 50, 200, 150));
        Assert.Equal((1f, 0f), UiColorMath.PickSv(200, 150, 100, 50, 200, 150));
        Assert.Equal((0.25f, 0.75f), UiColorMath.PickSv(125, 75, 100, 50, 200, 150));
        Assert.Equal((0f, 1f), UiColorMath.PickSv(-500, -500, 100, 50, 200, 150));
        Assert.Equal((1f, 0f), UiColorMath.PickSv(900, 900, 100, 50, 200, 150));
        Assert.Equal((0f, 1f), UiColorMath.PickSv(150, 100, 100, 50, 100, 50));     // a zero-size widget picks nothing new
        // the bar: hue top (0) to bottom, the bottom edge is the top's red again
        Assert.Equal(0f, UiColorMath.PickHue(50, 50, 150));
        Assert.Equal(0.5f, UiColorMath.PickHue(100, 50, 150));
        Assert.Equal(0f, UiColorMath.PickHue(-5, 50, 150));
        Assert.True(UiColorMath.PickHue(150, 50, 150) < 1f);
        Assert.True(UiColorMath.PickHue(999, 50, 150) < 1f);
        Assert.Equal(0f, UiColorMath.PickHue(70, 50, 50));
    }

    [Fact]
    public void A_grey_or_black_pick_keeps_the_hue_and_saturation_it_had()
    {
        var state = new UiColorMath.PickerState();
        var red = new Color(200, 30, 30);
        state.Sync(red);
        var hueBefore = state.H;
        var satBefore = state.S;

        // drag the value to the bottom: black, but the hue and saturation stay where the player left them
        state.V = 0;
        var black = state.Current(255);
        Assert.Equal(new Color(0, 0, 0), black);
        state.Sync(black);
        Assert.Equal(hueBefore, state.H);
        Assert.Equal(satBefore, state.S);

        // to grey: saturation 0 keeps the hue
        state.V = 0.5f;
        state.S = 0;
        var grey = state.Current(255);
        state.Sync(grey);
        Assert.Equal(hueBefore, state.H);

        // a colour set from outside (another value than the picker made) is read again
        state.Sync(new Color(0, 0, 255));
        Assert.Equal(2f / 3, state.H, 5);
        Assert.Equal(1f, state.S);
        Assert.Equal(1f, state.V);
    }
}

/// <summary>The widget on the test kiln.ui table: a press and drag in the square or the bar picks, a swatch picks with one
/// click and keeps the alpha, nothing pressed changes nothing, and an older kiln.ui without the layout calls draws a note.</summary>
public sealed unsafe class UiColorPickerWidgetTests : IDisposable
{
    private readonly IKilnBackend _previous;
    private readonly UiDraw _ui = new();
    private UiNative.TableDrag* _drag;

    private static string _label = "";
    private static string _active = "";
    private static string _click = "";
    private static float _px, _py;
    private static int _rects;
    private static bool _quiet;   // the fake records no labels (its own allocations would hide the widget's)
    private static readonly List<string> Labels = [];
    private static string _focus = "";                               // the item with the navigation focus
    private static readonly HashSet<UiKey> Down = [];                // keys that went down this frame
    private static readonly List<(UiKey Key, uint Flags)> KeyCalls = [];   // every key read: flags 1 repeat, 2 claim
    private static bool _navActive;   // the active item was activated by the gamepad's A or Enter/Space: no mouse button is down

    public UiColorPickerWidgetTests()
    {
        _previous = Backend.Current;
        FakeUi.FakeUiTable.Install();
        Backend.Current = new FakeUi.FakeUiTable.Backend();
        UiNative.ResetForTests();
        ref var t = ref FakeUi.FakeUiTable.Table->Base.Base.Base;
        t.SameLine = &SameLine;
        t.InputText = &InputTextFn;
        ref var t3 = ref FakeUi.FakeUiTable.Table->Base;
        t3.SelectableEx = &SelectableEx;
        t3.GetItem = &GetItem;
        t3.DrawRectIn = &DrawRectIn;
        t3.KeyPressed = &KeyPressedFn;
        _drag = (UiNative.TableDrag*)NativeMemory.AllocZeroed((nuint)sizeof(UiNative.TableDrag));
        _drag->PointerFn = &PointerFn;
        UiNative.DragOverride = _drag;
        _label = _active = _click = _focus = "";
        _rects = 0;
        _quiet = false;
        _navActive = false;
        Labels.Clear();
        Down.Clear();
        KeyCalls.Clear();
    }

    public void Dispose()
    {
        UiNative.DragOverride = null;
        NativeMemory.Free(_drag);
        UiNative.ResetForTests();
        Backend.Current = _previous;
        FakeUi.FakeUiTable.Free();
    }

    // the square is (100, 50) to (260, 210), the bar (270, 50) to (290, 210), a swatch 20 px
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte InputTextFn(NativeStr label, byte* buf, nuint cap, uint flags)
    {
        if (!_quiet) _label = label.ToString();
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void SameLine(float offset, float spacing) { }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte SelectableEx(NativeStr label, byte selected, uint flags, float w, float h)
    {
        if (_quiet) return 0;
        _label = label.ToString();
        Labels.Add(_label);
        return _label == _click ? (byte)1 : (byte)0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void GetItem(UiNative.Item* it)
    {
        var size = it->Size;
        *it = default;
        it->Size = size;
        (it->MinX, it->MinY, it->MaxX, it->MaxY) = _label switch
        {
            "##sv" => (100f, 50f, 260f, 210f),
            "##hue" => (270f, 50f, 290f, 210f),
            _ => (100f, 220f, 120f, 240f),
        };
        it->Active = _label == _active ? (byte)1 : (byte)0;
        it->Focused = _label == _focus ? (byte)1 : (byte)0;
        it->Visible = 1;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte KeyPressedFn(uint key, uint flags)
    {
        if (!_quiet) KeyCalls.Add(((UiKey)key, flags));
        return Down.Contains((UiKey)key) ? (byte)1 : (byte)0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void PushIdQuiet(NativeStr id) { }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void DrawRectIn(uint layer, float x0, float y0, float x1, float y1, uint c, float r, float t) => _rects++;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte PointerFn(UiNative.Pointer* p)
    {
        p->Flags = UiNative.PointerValid;
        p->X = _px;
        p->Y = _py;
        p->Held = _active.Length > 0 && !_navActive ? 1u : 0u;
        return 1;
    }

    [Fact]
    public void A_drag_in_the_square_and_the_bar_picks_the_colour_under_the_pointer()
    {
        var c = new Color(255, 0, 0, 200);   // hue 0
        Assert.False(_ui.ColorPicker("drag", ref c, size: 160));
        Assert.Equal(new Color(255, 0, 0, 200), c);
        Assert.Equal(["##sv", "##hue"], Labels);
        Assert.True(_rects > 64);             // the square's cells, the bar's stripes and the marks

        _active = "##sv";
        (_px, _py) = (180, 130);              // the middle: saturation and value one half
        Assert.True(_ui.ColorPicker("drag", ref c, size: 160));
        Assert.Equal(UiColorMath.FromHsv(0, 0.5f, 0.5f, 200), c);
        Assert.False(_ui.ColorPicker("drag", ref c, size: 160));   // held still: no change

        (_px, _py) = (-400, 9000);            // past the bottom left: no saturation, no value
        Assert.True(_ui.ColorPicker("drag", ref c, size: 160));
        Assert.Equal(new Color(0, 0, 0, 200), c);

        _active = "##hue";
        (_px, _py) = (280, 90);               // a quarter down the bar: hue 0.25 (on black the colour stays black ...)
        Assert.False(_ui.ColorPicker("drag", ref c, size: 160));
        _active = "##sv";
        (_px, _py) = (260, 50);               // ... until the square brings saturation and value back: the hue is kept
        Assert.True(_ui.ColorPicker("drag", ref c, size: 160));
        Assert.Equal(UiColorMath.FromHsv(0.25f, 1, 1, 200), c);
    }

    [Fact]
    public void A_swatch_picks_its_colour_with_one_click_and_keeps_the_alpha()
    {
        var c = new Color(10, 20, 30, 77);
        Color[] swatches = [new(176, 32, 32), new(32, 96, 176, 5)];
        Assert.False(_ui.ColorPicker("sw", ref c, swatches, 160));
        Assert.Equal(["##sv", "##hue", "##swatch0", "##swatch1"], Labels);

        _click = "##swatch1";
        Assert.True(_ui.ColorPicker("sw", ref c, swatches, 160));
        Assert.Equal(new Color(32, 96, 176, 77), c);
        Assert.False(_ui.ColorPicker("sw", ref c, swatches, 160));  // already that colour
    }

    [Fact]
    public void Drawing_a_picker_every_frame_allocates_nothing()
    {
        var c = new Color(30, 60, 90);
        Color[] swatches = [new(176, 32, 32), new(32, 96, 176), new(212, 175, 55)];
        for (var i = 0; i < 3; i++) _ui.ColorPicker("frames", ref c, swatches, 160);   // the first frames make the picker's state
        _quiet = true;
        FakeUi.FakeUiTable.Table->Base.Base.Base.PushId = &PushIdQuiet;   // the fake table records pushed ids as strings
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 20; i++) _ui.ColorPicker("frames", ref c, swatches, 160);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        _quiet = false;
        Assert.Equal(0, allocated);
    }


    // A picker on this colour, drawn once with no focus and no key down, so its remembered state starts at the colour's own
    // hue, saturation and value (as the 8-bit colour holds them: expected colours are made from those, not from the inputs).
    private Color Picker(string id, Color start)
    {
        _focus = "";
        Down.Clear();
        KeyCalls.Clear();
        var c = start;
        _ui.ColorPicker(id, ref c, size: 160);
        return c;
    }

    private static Color At(float h, float s, float v) => UiColorMath.FromHsv(h, s, v, 200);

    private static bool Claimed(UiKey key) => KeyCalls.Any(k => k.Key == key && (k.Flags & 2) != 0);
    private static bool Read(UiKey key) => KeyCalls.Any(k => k.Key == key);

    [Fact]
    public void The_arrow_keys_move_the_pick_in_the_focused_square_one_step_each_and_claim_the_keys()
    {
        var c = Picker("keys", At(0.25f, 0.5f, 0.5f));
        var (h, s, v) = UiColorMath.ToHsv(c);
        _focus = "##sv";
        Down.Add(UiKey.Right);
        Assert.True(_ui.ColorPicker("keys", ref c, size: 160));
        s = UiColorMath.Step(s, 1);
        Assert.Equal(At(h, s, v), c);
        Assert.True(Claimed(UiKey.Right) && Claimed(UiKey.Left) && Claimed(UiKey.Up) && Claimed(UiKey.Down));   // all four can move
        Assert.True(KeyCalls.All(k => (k.Flags & 1) != 0));                                                     // repeating while held

        Down.Clear();
        Down.Add(UiKey.Down);
        Assert.True(_ui.ColorPicker("keys", ref c, size: 160));
        v = UiColorMath.Step(v, -1);
        Assert.Equal(At(h, s, v), c);

        Down.Clear();
        Down.Add(UiKey.Left);
        Down.Add(UiKey.Up);        // two at once: one step each way
        Assert.True(_ui.ColorPicker("keys", ref c, size: 160));
        s = UiColorMath.Step(s, -1);
        v = UiColorMath.Step(v, 1);
        Assert.Equal(At(h, s, v), c);

        Down.Clear();
        Assert.False(_ui.ColorPicker("keys", ref c, size: 160));   // nothing pressed: nothing changes
        Down.Add(UiKey.Left);
        Down.Add(UiKey.Right);
        Assert.False(_ui.ColorPicker("keys", ref c, size: 160));   // opposite keys cancel
        Assert.Equal(At(h, s, v), c);
    }

    [Fact]
    public void The_dpad_does_the_same_in_the_square_and_the_hue_bar()
    {
        var c = Picker("pad", At(0.25f, 0.5f, 0.5f));
        var (h, s, v) = UiColorMath.ToHsv(c);
        _focus = "##sv";
        Down.Add(UiKey.GamepadDpadLeft);
        Assert.True(_ui.ColorPicker("pad", ref c, size: 160));
        s = UiColorMath.Step(s, -1);
        Assert.Equal(At(h, s, v), c);
        Assert.True(Claimed(UiKey.GamepadDpadLeft) && Claimed(UiKey.GamepadDpadUp) && Claimed(UiKey.GamepadDpadRight));
        Down.Clear();
        Down.Add(UiKey.GamepadDpadUp);
        Assert.True(_ui.ColorPicker("pad", ref c, size: 160));
        v = UiColorMath.Step(v, 1);
        Assert.Equal(At(h, s, v), c);

        // the hue bar: up and down move the hue; left and right are not read at all (they keep moving the focus)
        _focus = "##hue";
        KeyCalls.Clear();
        Down.Clear();
        Down.Add(UiKey.GamepadDpadDown);
        Assert.True(_ui.ColorPicker("pad", ref c, size: 160));
        h = UiColorMath.StepHue(h, 1);
        Assert.Equal(At(h, s, v), c);
        Assert.False(Read(UiKey.Left) || Read(UiKey.Right) || Read(UiKey.GamepadDpadLeft) || Read(UiKey.GamepadDpadRight));
        Down.Clear();
        Down.Add(UiKey.Up);
        Assert.True(_ui.ColorPicker("pad", ref c, size: 160));
        h = UiColorMath.StepHue(h, -1);
        Assert.Equal(At(h, s, v), c);
    }

    [Fact]
    public void A_press_that_cannot_move_the_pick_is_not_claimed_so_the_focus_moves_on()
    {
        // the square's right edge (saturation 1): Right is read but not claimed (the game's navigation takes it), the other
        // three are claimed
        var c = Picker("edge", At(0.25f, 1f, 0.5f));
        var before = c;
        _focus = "##sv";
        Down.Add(UiKey.Right);
        Down.Add(UiKey.GamepadDpadRight);
        Assert.False(_ui.ColorPicker("edge", ref c, size: 160));
        Assert.Equal(before, c);
        Assert.True(Read(UiKey.Right) && !Claimed(UiKey.Right));
        Assert.True(Read(UiKey.GamepadDpadRight) && !Claimed(UiKey.GamepadDpadRight));
        Assert.True(Claimed(UiKey.Left) && Claimed(UiKey.Up) && Claimed(UiKey.Down));

        // a white pick sits in the top left corner (saturation 0, value 1): Up and Left leave, Right and Down are claimed
        c = Picker("corner", new Color(255, 255, 255, 200));
        _focus = "##sv";
        Down.Add(UiKey.Up);
        Assert.False(_ui.ColorPicker("corner", ref c, size: 160));
        Assert.True(Read(UiKey.Up) && !Claimed(UiKey.Up) && !Claimed(UiKey.Left) && Claimed(UiKey.Right) && Claimed(UiKey.Down));

        // the bar's top end (hue 0): Up leaves, Down is claimed; stepped to the bottom end the other way round
        c = Picker("ends", At(0f, 1f, 1f));
        _focus = "##hue";
        Assert.False(_ui.ColorPicker("ends", ref c, size: 160));
        Assert.True(!Claimed(UiKey.Up) && Claimed(UiKey.Down));
        Down.Add(UiKey.Down);
        for (var i = 0; i < 40; i++) _ui.ColorPicker("ends", ref c, size: 160);
        KeyCalls.Clear();
        _ui.ColorPicker("ends", ref c, size: 160);
        Assert.True(Claimed(UiKey.Up) && Read(UiKey.Down) && !Claimed(UiKey.Down));
    }

    [Fact]
    public void Nothing_is_read_or_claimed_without_the_focus_and_a_drag_wins_over_the_keys()
    {
        var c = Picker("nofocus", At(0.25f, 0.5f, 0.5f));
        var (h, _, _) = UiColorMath.ToHsv(c);
        var before = c;
        Down.Add(UiKey.Right);
        Down.Add(UiKey.GamepadDpadDown);
        Assert.False(_ui.ColorPicker("nofocus", ref c, size: 160));      // the arrows and the D-pad stay the game's
        Assert.Empty(KeyCalls);
        Assert.Equal(before, c);

        _focus = "##sv";
        _active = "##sv";
        (_px, _py) = (260, 50);                                          // dragging: the pointer's pick, not a key's step
        Assert.True(_ui.ColorPicker("nofocus", ref c, size: 160));
        Assert.Equal(At(h, 1, 1), c);
        Assert.Empty(KeyCalls);
    }

    [Fact]
    public void Keys_on_a_black_pick_keep_the_hue_and_the_alpha_and_the_focus_is_drawn()
    {
        // value 0 is black: a hue step moves the remembered hue, not the (still black) colour; the square then brings it back
        var c = Picker("black", At(0.25f, 1f, 1f));
        var (h, s, _) = UiColorMath.ToHsv(c);
        c = new Color(0, 0, 0, 200);
        _focus = "##hue";
        Down.Add(UiKey.Down);
        Assert.False(_ui.ColorPicker("black", ref c, size: 160));
        Assert.Equal(new Color(0, 0, 0, 200), c);
        h = UiColorMath.StepHue(h, 1);
        _focus = "##sv";
        Down.Clear();
        Down.Add(UiKey.Up);
        Assert.True(_ui.ColorPicker("black", ref c, size: 160));
        Assert.Equal(At(h, s, UiColorMath.Step(0, 1)), c);

        // the focused square and the focused bar each get a ring around them
        Down.Clear();
        _focus = "";
        _rects = 0;
        _ui.ColorPicker("black", ref c, size: 160);
        var plain = _rects;
        _focus = "##sv";
        _rects = 0;
        _ui.ColorPicker("black", ref c, size: 160);
        Assert.Equal(plain + 1, _rects);
        _focus = "##hue";
        _rects = 0;
        _ui.ColorPicker("black", ref c, size: 160);
        Assert.Equal(plain + 1, _rects);
    }

    [Fact]
    public void Navigating_with_the_keys_every_frame_allocates_nothing()
    {
        var c = new Color(30, 60, 90);
        Color[] swatches = [new(176, 32, 32), new(32, 96, 176)];
        for (var i = 0; i < 3; i++) _ui.ColorPicker("navframes", ref c, swatches, 160);
        _focus = "##sv";
        _quiet = true;
        FakeUi.FakeUiTable.Table->Base.Base.Base.PushId = &PushIdQuiet;
        Down.Add(UiKey.Right);
        Down.Add(UiKey.GamepadDpadDown);
        for (var i = 0; i < 3; i++) _ui.ColorPicker("navframes", ref c, swatches, 160);   // warm-up of anything lazily made
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 20; i++) _ui.ColorPicker("navframes", ref c, swatches, 160);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        _quiet = false;
        Assert.Equal(0, allocated);
    }

    [Fact]
    public void Activating_the_square_or_the_bar_with_the_gamepad_or_the_keyboard_does_not_jump_to_the_pointer()
    {
        // A (or Enter / Space) on the focused square or bar makes it ImGui's active item while held, with no mouse button
        // down; the pointer is wherever the mouse was left, so a pick from it would throw the colour to an edge
        var c = Picker("activate", At(0.25f, 0.5f, 0.5f));
        var (h, s, v) = UiColorMath.ToHsv(c);
        var before = c;
        _navActive = true;
        (_px, _py) = (-400, 9000);
        _focus = _active = "##sv";
        Assert.False(_ui.ColorPicker("activate", ref c, size: 160));
        Assert.Equal(before, c);
        _focus = _active = "##hue";
        Assert.False(_ui.ColorPicker("activate", ref c, size: 160));
        Assert.Equal(before, c);

        // the keys still move the pick while it is held
        Down.Add(UiKey.GamepadDpadDown);
        Assert.True(_ui.ColorPicker("activate", ref c, size: 160));
        Assert.Equal(At(UiColorMath.StepHue(h, 1), s, v), c);

        // a mouse press (the left button down) still picks under the pointer
        Down.Clear();
        _navActive = false;
        _focus = _active = "##sv";
        (_px, _py) = (260, 50);
        Assert.True(_ui.ColorPicker("activate", ref c, size: 160));
        Assert.Equal(At(UiColorMath.StepHue(h, 1), 1, 1), c);
    }

    [Fact]
    public void The_nav_step_moves_each_value_to_its_ends_and_holds_there()
    {
        Assert.Equal(0.5f + 1f / 32, UiColorMath.Step(0.5f, 1));
        Assert.Equal(1f, UiColorMath.Step(0.99f, 1));
        Assert.Equal(0f, UiColorMath.Step(0.01f, -1));
        Assert.Equal(UiColorMath.HueMax, UiColorMath.StepHue(0.99f, 1));
        Assert.True(UiColorMath.HueMax < 1f);
        Assert.Equal(0f, UiColorMath.StepHue(0.01f, -1));
        Assert.Equal(0f, UiColorMath.StepHue(float.NaN, 1));   // never NaN out of a step
        var h = 0f;
        for (var i = 0; i < 40; i++) h = UiColorMath.StepHue(h, 1);
        Assert.Equal(UiColorMath.HueMax, h);
        for (var i = 0; i < 40; i++) h = UiColorMath.StepHue(h, -1);
        Assert.Equal(0f, h);
    }

    [Fact]
    public void No_id_throws_and_an_older_kiln_ui_draws_a_note()
    {
        var c = new Color(1, 2, 3);
        Assert.Throws<ArgumentException>(() => _ui.ColorPicker("", ref c));
        ref var header = ref FakeUi.FakeUiTable.Table->Base.Base.Base.Header;   // a v2 table: no layout calls
        header.Size = (uint)sizeof(UiNative.Table2);
        header.Version = 2;
        UiNative.ResetForTests();
        FakeUi.FakeUiTable.Texts.Clear();
        Assert.False(_ui.HasLayout);
        Assert.False(_ui.ColorPicker("old", ref c));
        Assert.Equal(new Color(1, 2, 3), c);
        Assert.Empty(Labels);
    }
}
