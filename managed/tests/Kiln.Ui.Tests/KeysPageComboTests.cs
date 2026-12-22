// SPDX-License-Identifier: MIT
// The Keys page's view of the controller while its Controller column listens (Steam Deck report on 0.2.0-dev.32.38: RT +
// RB took only RT). kiln.ui's widget input snapshot hides a press a subscriber kept, and the page's capture keeps the LB,
// RB, LT or RT it holds for a combination, so the page reads the game's poll (PadInput) too. KeyCapture's own rules are in
// SystemPagesTests. No game: fake kiln.ui tables.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln.FakeUi;
using Xunit;

#pragma warning disable KILNX033 // the redesign's experimental surface

namespace Kiln.KeysPageComboTests;

[Collection(UiSerial.Name)]
public sealed unsafe class KeysPageComboTests : IDisposable
{
    private readonly IKilnBackend _previous = Backend.Current;
    private readonly WidgetsNative.Table* _widgets;
    private readonly UiNative.InputTable* _input;
    private static uint _snapshot;    // KilnUiWidgetsInput.pad_held (KILN_UI_PAD_* bits): what Kiln's screens see
    private static uint _polled;      // KilnUiPadState.buttons of controller 0 (PadButtons bits): the game's poll
    private static bool _live;

    public KeysPageComboTests()
    {
        _snapshot = 0;
        _polled = 0;
        _live = true;
        FakeUiTable.Install();
        _widgets = (WidgetsNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(WidgetsNative.Table));
        _widgets->Header = new ServiceHeader { Size = (uint)sizeof(WidgetsNative.Table), Version = 1 };
        _widgets->GetInput = &GetInput;
        FakeUiTable.Other[WidgetsNative.Service] = (nint)_widgets;
        Backend.Current = new FakeUiTable.Backend();
        UiNative.ResetForTests();
        WidgetsNative.ResetForTests();
        _input = (UiNative.InputTable*)NativeMemory.AllocZeroed((nuint)sizeof(UiNative.InputTable));
        _input->Header = new ServiceHeader { Size = (uint)sizeof(UiNative.InputTable), Version = 1 };
        _input->PadStateFn = &PadStateOf;
        UiNative.SetInputForTests(_input);
    }

    public void Dispose()
    {
        UiNative.SetInputForTests(null);
        Backend.Current = _previous;
        UiNative.ResetForTests();
        WidgetsNative.ResetForTests();
        FakeUiTable.Free();
        NativeMemory.Free(_input);
        NativeMemory.Free(_widgets);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int GetInput(WidgetsNative.Input* i)
    {
        *i = new WidgetsNative.Input
        {
            Size = i->Size, Glyphs = WidgetsNative.PadGlyphsXbox, Flags = _live ? WidgetsNative.InputLive | WidgetsNative.InputPadConnected : 0,
            Device = WidgetsNative.DeviceGamepad, PadHeld = _snapshot,
        };
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int PadStateOf(uint controller, UiNative.PadState* out_)
    {
        if (out_->Size < (uint)sizeof(UiNative.PadState)) return 2;
        *out_ = default;
        out_->Size = (uint)sizeof(UiNative.PadState);
        out_->Controller = controller;
        if (controller == 0)
        {
            out_->Connected = 1;
            out_->Buttons = _polled;
        }
        return 0;
    }

    [Fact]
    public void A_shoulder_button_the_capture_keeps_still_counts_as_held()
    {
        // RT held for a combination: the capture box kept it, so kiln.ui's snapshot does not show it; the game's poll does
        _snapshot = 0;
        _polled = (uint)PadButtons.RT;
        Assert.Equal(PadButtons.RT, PageKeys.PadHeld() & PadButtons.RT);
        // and both of a combination
        _polled = (uint)(PadButtons.RT | PadButtons.RB);
        Assert.Equal(PadButtons.RT | PadButtons.RB, PageKeys.PadHeld() & (PadButtons.RT | PadButtons.RB));
        // what the snapshot shows counts as well (a button the poll has let go of since)
        _polled = 0;
        _snapshot = WidgetsNative.PadA;
        Assert.Equal(PadButtons.A, PageKeys.PadHeld());
        // without the snapshot (no overlay frame yet): the poll
        _live = false;
        _polled = (uint)PadButtons.LB;
        Assert.Equal(PadButtons.LB, PageKeys.PadHeld());
    }

    [Fact]
    public void Rt_held_then_RB_binds_RT_plus_RB_while_the_snapshot_hides_both()
    {
        // the Deck's sequence through the page's view of the pad: RT down (kept), RT held over the unseen-release wait, RB down
        // (kept, with RT's modifier), both let go
        var now = 1000L;
        var c = new KeyCapture { Clock = () => now };
        c.Arm("x", KeyDevice.Controller);
        Assert.Equal(CaptureStep.Wait, c.Take(PadKeys.RT, 0, KeyMods.None, out _));
        _polled = (uint)PadButtons.RT;
        now += 16;
        Assert.False(c.Released(PageKeys.PadHeld(), out _));
        now += KeyCapture.UnseenReleaseMs * 4;  // held a while: the snapshot alone would have let it go alone by now
        Assert.False(c.Released(PageKeys.PadHeld(), out _));
        Assert.True(c.Armed);
        Assert.Equal(CaptureStep.Wait, c.Take(PadKeys.RB, 0, KeyMods.PadRT, out _));
        _polled = (uint)(PadButtons.RT | PadButtons.RB);
        now += 16;
        Assert.False(c.Released(PageKeys.PadHeld(), out _));
        _polled = 0;
        now += 16;
        Assert.True(c.Released(PageKeys.PadHeld(), out var chord));
        Assert.Equal("Pad:RT+RB", chord.ToString());
    }

    // A second key (Kiln 1.0): a key or button the action already has on this device is refused while the capture listens,
    // on each way a press binds: at once, a shoulder button let go alone, and the page's look at one let go unseen.
    [Fact]
    public void A_key_the_action_already_has_is_refused_and_the_capture_keeps_listening()
    {
        var c = new KeyCapture();
        c.Arm("x", KeyDevice.Keyboard, others: [KeyChord.Parse("F9")]);
        Assert.Equal(CaptureStep.Refused, c.Take(0x78, 0, KeyMods.None, out _));  // F9
        Assert.Equal("keyspage.refused.same_key", c.Refusal);
        Assert.True(c.Armed);
        Assert.Equal(CaptureStep.Bind, c.Take(0x75, 0, KeyMods.None, out var chord));  // F6
        Assert.Equal("F6", chord.ToString());

        // a combination's last button; the held LT let go after the refusal binds nothing on its own
        c.Arm("x", KeyDevice.Controller, others: [KeyChord.Parse("Pad:LT+A"), KeyChord.Parse("Pad:LB")]);
        Assert.Equal(CaptureStep.Wait, c.Take(PadKeys.LT, 0, KeyMods.None, out _, controller: 0));
        Assert.Equal(CaptureStep.Refused, c.Take(PadKeys.A, 0, KeyMods.PadLT, out _, controller: 0));
        Assert.Equal("keyspage.refused.same_button", c.Refusal);
        Assert.Equal(CaptureStep.Pass, c.Take(PadKeys.LT, 0, KeyMods.None, out _, down: false, controller: 0));
        Assert.True(c.Armed);

        // a shoulder button let go alone
        Assert.Equal(CaptureStep.Wait, c.Take(PadKeys.LB, 0, KeyMods.None, out _, controller: 0));
        Assert.Equal(CaptureStep.Refused, c.Take(PadKeys.LB, 0, KeyMods.None, out _, down: false, controller: 0));
        Assert.True(c.Armed);
    }

    [Fact]
    public void A_shoulder_button_let_go_unseen_that_the_action_already_has_is_refused()
    {
        var now = 1000L;
        var c = new KeyCapture { Clock = () => now };
        c.Arm("x", KeyDevice.Controller, others: [KeyChord.Parse("Pad:LB")]);
        Assert.Equal(CaptureStep.Wait, c.Take(PadKeys.LB, 0, KeyMods.None, out _));
        now += KeyCapture.UnseenReleaseMs;
        Assert.False(c.Released(PadButtons.None, out _));
        Assert.Equal("keyspage.refused.same_button", c.Refusal);
        Assert.True(c.Armed);
        Assert.Equal(CaptureStep.Wait, c.Take(PadKeys.RB, 0, KeyMods.None, out _));
        now += KeyCapture.UnseenReleaseMs;
        Assert.True(c.Released(PadButtons.None, out var chord));
        Assert.Equal("Pad:RB", chord.ToString());
    }
}
