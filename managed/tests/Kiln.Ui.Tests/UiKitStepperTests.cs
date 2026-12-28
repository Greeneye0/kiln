// SPDX-License-Identifier: MIT
// The kit's amount stepper (UiKitStepper.cs): its arithmetic (round and fixed steps, Shift / Ctrl and the triggers, the
// ends, no overflow), and its drawing over the fake kiln.ui.widgets table (WidgetsTests): two game buttons with the bars for
// signs, the one at its end dimmed, a press stepping by the held keys, the tip with the big-step keys, its rectangle.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln.FakeUi;
using Xunit;


namespace Kiln.WidgetsTests;

public sealed class UiStepperMathTests
{
    [Theory]
    [InlineData(0, 1)]
    [InlineData(9, 1)]
    [InlineData(10, 5)]
    [InlineData(99, 5)]
    [InlineData(100, 50)]
    [InlineData(999, 50)]
    [InlineData(1000, 500)]
    [InlineData(10_000, 5000)]
    [InlineData(-150, 50)]
    [InlineData(long.MinValue, 5000)]
    public void RoundStepsGrowWithTheAmount(long value, long step) => Assert.Equal(step, UiStepper.RoundStep(value));

    [Theory]
    // round steps: up lands on the next multiple, down from between two on the one below (Busy Hands' Steps)
    [InlineData(0, true, 1)]
    [InlineData(9, true, 10)]
    [InlineData(10, true, 15)]
    [InlineData(12, true, 15)]
    [InlineData(100, false, 95)]
    [InlineData(195, false, 150)]
    [InlineData(200, false, 150)]
    [InlineData(1000, false, 950)]
    [InlineData(1000, true, 1500)]
    public void RoundStepsLandOnRoundAmounts(long value, bool up, long next) =>
        Assert.Equal(next, UiStepper.Next(value, up, 0, 1_000_000));

    [Fact]
    public void BigAndHugeStepsAreTenAndAHundredSteps()
    {
        Assert.Equal(500, UiStepper.Next(100, true, 0, 1_000_000, 0, UiStepSize.Big));     // 50 x 10: the next multiple of 500
        Assert.Equal(100, UiStepper.Next(5, true, 0, 1_000_000, 0, UiStepSize.Huge));      // 1 x 100
        Assert.Equal(500, UiStepper.Next(1000, false, 0, 1_000_000, 0, UiStepSize.Big));   // 999's step (50) x 10 down
        Assert.Equal(110, UiStepper.Next(10, true, 0, 100_000, 10, UiStepSize.Big));
        Assert.Equal(1010, UiStepper.Next(10, true, 0, 100_000, 10, UiStepSize.Huge));
    }

    [Fact]
    public void FixedStepsAddAndTakeTheStep()
    {
        Assert.Equal(13, UiStepper.Next(10, true, 0, 100, 3));
        Assert.Equal(40, UiStepper.Next(10, true, 0, 100, 3, UiStepSize.Big));
        Assert.Equal(0, UiStepper.Next(10, false, 0, 100, 3, UiStepSize.Big));       // clamped at the low end
        Assert.Equal(100, UiStepper.Next(10, true, 0, 100, 3, UiStepSize.Huge));     // and at the high end
    }

    [Fact]
    public void TheEndsHoldAndNothingOverflows()
    {
        Assert.False(UiStepper.CanStep(5, false, 5, 10));
        Assert.True(UiStepper.CanStep(5, true, 5, 10));
        Assert.False(UiStepper.CanStep(10, true, 5, 10));
        Assert.True(UiStepper.CanStep(20, false, 5, 10));    // outside the range: back into it
        Assert.Equal(10, UiStepper.Next(20, false, 5, 10, 1));
        Assert.Equal(5, UiStepper.Next(-50, true, 5, 10, 1));
        Assert.True(UiStepper.CanStep(7, true, 10, 5));       // the ends given the other way round
        Assert.Equal(long.MaxValue, UiStepper.Next(long.MaxValue - 3, true, 0, long.MaxValue, long.MaxValue / 2, UiStepSize.Huge));
        Assert.Equal(long.MinValue, UiStepper.Next(long.MinValue + 3, false, long.MinValue, 0, long.MaxValue, UiStepSize.Huge));
        Assert.Equal(long.MaxValue, UiStepper.Next(long.MaxValue - 1, true, long.MinValue, long.MaxValue, 0, UiStepSize.Huge));
        Assert.Equal(long.MinValue, UiStepper.Next(long.MinValue, false, long.MinValue, long.MaxValue));
    }

    [Theory]
    [InlineData(KeyMods.None, 0f, 0f, UiStepSize.Normal)]
    [InlineData(KeyMods.Shift, 0f, 0f, UiStepSize.Big)]
    [InlineData(KeyMods.None, 0.8f, 0f, UiStepSize.Big)]
    [InlineData(KeyMods.None, 0f, 0.6f, UiStepSize.Big)]
    [InlineData(KeyMods.None, 0.4f, 0f, UiStepSize.Normal)]
    [InlineData(KeyMods.Ctrl, 0f, 0f, UiStepSize.Huge)]
    [InlineData(KeyMods.Ctrl | KeyMods.Shift, 0f, 0f, UiStepSize.Huge)]
    [InlineData(KeyMods.None, 1f, 1f, UiStepSize.Huge)]
    [InlineData(KeyMods.Alt, 0f, 0f, UiStepSize.Normal)]
    public void TheHeldKeysAndTriggersPickTheStepSize(KeyMods mods, float lt, float rt, UiStepSize size) =>
        Assert.Equal(size, UiStepper.SizeOf(mods, lt, rt));
}

public sealed unsafe partial class WidgetsTests
{
    private static string? _clickOnly;
    private static uint _mods;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint KitButton(NativeStr id, NativeStr label, uint kind, float width, uint flags, NativeStr error)
    {
        Log($"button {id}|{label}|{kind}|{width}|{flags}|{error}");
        return _clickOnly is { } c && id.ToString().Contains(c, StringComparison.Ordinal) ? WidgetsNative.Clicked : 0u;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint HeldMods() => _mods;

    private UiKit KitWithButtons(string? clickOnly, KeyMods mods = KeyMods.None)
    {
        _table->Button = &KitButton;
        FakeUiTable.Table->Base.KeyMods = &HeldMods;
        _clickOnly = clickOnly;
        _mods = (uint)mods;
        return new UiKit().Begin(_ui);
    }

    // a logged button's flags ("button id|label|kind|width|flags|error")
    private static uint Flags(string button) => uint.Parse(button.Split('|')[4], System.Globalization.CultureInfo.InvariantCulture);

    private static string[] Buttons()
    {
        lock (Calls) return Calls.Where(c => c.StartsWith("button ", StringComparison.Ordinal)).ToArray();
    }

    [Fact]
    public void AStepperIsTwoGameButtonsAroundThePlate()
    {
        var k = KitWithButtons(null);
        long v = 40;
        Assert.False(k.Stepper("bh.run", 100, 200, ref v, 1, 100, new UiStepperOptions { Tip = "How many to make" }));
        var b = Buttons();
        Assert.Equal(2, b.Length);
        Assert.StartsWith("button ##bh.run.down||1|58|0|", b[0], StringComparison.Ordinal);  // secondary, 58 units, enabled
        Assert.StartsWith("button ##bh.run.up||1|58|0|", b[1], StringComparison.Ordinal);
        string[] tips;
        lock (Calls) tips = Calls.Where(c => c.StartsWith("tip ", StringComparison.Ordinal)).ToArray();
        Assert.Equal(2, tips.Length);
        Assert.StartsWith("tip How many to make (Shift", tips[0], StringComparison.Ordinal);
        // its rectangle: two 58-unit buttons, two 6-unit gaps and the 128-unit plate (no theme here: the text measures 0),
        // the game's button height
        Assert.Equal(new UiRect(100, 200, 2 * 58 + 2 * 6 + 128, k.U(k.Tokens.Metric(UiMetric.ButtonHeight))), k.LastStepper);
        Assert.Equal(k.LastStepper.Width, k.StepperWidth("40"));
        k.Stepper("bh.run", 100, 200, ref v, 1, 100, new UiStepperOptions { Compact = true });
        Assert.Equal(40, k.LastStepper.Height);
    }

    [Fact]
    public void AButtonAtItsEndIsDimmedAndTakesNoPress()
    {
        var k = KitWithButtons(".down");
        long v = 1;
        Assert.False(k.Stepper("s", 0, 0, ref v, 1, 10));
        Assert.Equal(1, v);
        var b = Buttons();
        Assert.Equal(WidgetsNative.FDisabled, Flags(b[0]));
        Assert.Equal(0u, Flags(b[1]));
        // disabled as a whole: both dimmed
        lock (Calls) Calls.Clear();
        k.Stepper("s", 0, 0, ref v, 1, 10, new UiStepperOptions { Disabled = true, Compact = true });
        b = Buttons();
        Assert.All(b, x => Assert.Equal(WidgetsNative.FDisabled | WidgetsNative.FCompact, Flags(x)));
    }

    [Fact]
    public void APressStepsByTheHeldKeysAndTriggers()
    {
        long v = 10;
        Assert.True(KitWithButtons(".up").Stepper("s", 0, 0, ref v, 0, 100_000, new UiStepperOptions { Step = 2 }));
        Assert.Equal(12, v);
        Assert.True(KitWithButtons(".up", KeyMods.Shift).Stepper("s", 0, 0, ref v, 0, 100_000, new UiStepperOptions { Step = 2 }));
        Assert.Equal(32, v);
        Assert.True(KitWithButtons(".down", KeyMods.Ctrl).Stepper("s", 0, 0, ref v, 0, 100_000, new UiStepperOptions { Step = 2 }));
        Assert.Equal(0, v);  // 200 down from 32: the low end
        // both triggers on a controller: a hundred steps
        _input = new WidgetsNative.Input { Size = (uint)sizeof(WidgetsNative.Input), Flags = WidgetsNative.InputLive, LeftTrigger = 1, RightTrigger = 1 };
        Assert.True(KitWithButtons(".up").Stepper("s", 0, 0, ref v, 0, 100_000, new UiStepperOptions { Step = 2 }));
        Assert.Equal(200, v);
        _input = default;
    }

    private static (float X0, float Y0, float X1, float Y1)? _placed;
    private static bool _skipMode;
    private static readonly List<(float X0, float Y0, float X1, float Y1, float Thick)> StepperRects = [];

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void StepperPlace(float x0, float y0, float x1, float y1) => _placed = (x0, y0, x1, y1);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint StepperButtonState(NativeStr id, NativeStr label, uint kind, float width, uint flags, NativeStr error)
    {
        var p = _placed;
        _placed = null;
        if (_skipMode)
        {
            _state = new WidgetsNative.State { Size = (uint)sizeof(WidgetsNative.State) };
        }
        else if (p is { } r)
        {
            _state = new WidgetsNative.State
            {
                Size = (uint)sizeof(WidgetsNative.State), Result = 0, X0 = r.X0, Y0 = r.Y0, X1 = r.X1, Y1 = r.Y1,
                Id = (uint)id.ToString().GetHashCode(StringComparison.Ordinal), Flags = flags,
            };
        }
        return 0u;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void RecordRect(uint layer, float x0, float y0, float x1, float y1, uint c, float r, float t) =>
        StepperRects.Add((x0, y0, x1, y1, t));

    [Theory]
    [InlineData(false)]  // clipped / scrolled-away: LastWidget holds the button's off-screen rect with Result = 0
    [InlineData(true)]   // SkipItems: LastWidget is cleared and StepButton falls back to the placed rect
    public void ScrolledAndSkippedStepperButtonsPlaceSignsAtTheirOwnRects(bool skipItems)
    {
        _placed = null;
        _skipMode = skipItems;
        StepperRects.Clear();
        _table->Place = &StepperPlace;
        _table->Button = &StepperButtonState;
        FakeUiTable.Table->Base.DrawRectIn = &RecordRect;
        FakeUiTable.Table->Base.KeyMods = &HeldMods;
        _mods = 0;

        // earlier visible widget on screen: must never pull the scrolled-away stepper's -/+ bars onto itself
        _state = new WidgetsNative.State
        {
            Size = (uint)sizeof(WidgetsNative.State), Result = WidgetsNative.Hovered, X0 = 400, Y0 = 500, X1 = 600, Y1 = 540, Id = 999,
        };

        var k = new UiKit().Begin(_ui);
        long v = 40;
        Assert.False(k.Stepper("bh.scrolled", 100, -80, ref v, 1, 100, new UiStepperOptions { Compact = true }));

        // 5 rects in order: minus bar, plate fill, plate border, plus horizontal bar, plus vertical bar
        Assert.Equal(5, StepperRects.Count);
        var minus = StepperRects[0];
        var plusH = StepperRects[3];
        var plusV = StepperRects[4];
        Assert.Equal(100 + 58 / 2f, (minus.X0 + minus.X1) / 2f, 2);
        Assert.Equal(-80 + 40 / 2f, (minus.Y0 + minus.Y1) / 2f, 2);
        var plusX = 100 + 58 + 6 + 128 + 6;
        Assert.Equal(plusX + 58 / 2f, (plusH.X0 + plusH.X1) / 2f, 2);
        Assert.Equal(-80 + 40 / 2f, (plusH.Y0 + plusH.Y1) / 2f, 2);
        Assert.Equal(plusX + 58 / 2f, (plusV.X0 + plusV.X1) / 2f, 2);
        Assert.Equal(-80 + 40 / 2f, (plusV.Y0 + plusV.Y1) / 2f, 2);
        StepperRects.Clear();
        _placed = null;
        _skipMode = false;
    }
}
