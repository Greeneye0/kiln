// SPDX-License-Identifier: MIT
// The controller's additions to kiln.ui (0.2.0-dev.32.2): the trigger and B keys of UiDraw.KeyPressed, and the Kiln
// shell's claim on Back (kiln.ui claim_back). No game: a fake kiln.ui table.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln.FakeUi;
using Xunit;


namespace Kiln.ControllerInputTests;

[Collection(UiSerial.Name)]
public sealed unsafe class ControllerInputTests : IDisposable
{
    private readonly IKilnBackend _previous;
    private readonly UiDraw _ui = new();
    private static int _claims;
    private static int _answer;

    public ControllerInputTests()
    {
        _previous = Backend.Current;
        FakeUiTable.Install();
        Backend.Current = new FakeUiTable.Backend();
        UiNative.ResetForTests();
        _claims = 0;
        _answer = 0;
    }

    public void Dispose()
    {
        Backend.Current = _previous;
        UiNative.ResetForTests();
        FakeUiTable.Free();
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Claim()
    {
        _claims++;
        return _answer;
    }

    [Fact]
    public void The_new_keys_are_kiln_ui_hs_numbers()
    {
        // KILN_UI_KEY_GAMEPAD_LT / RT / B (kiln_ui.h); the shipped ones keep theirs
        Assert.Equal(19u, (uint)UiKey.GamepadBack);
        Assert.Equal(20u, (uint)UiKey.GamepadLT);
        Assert.Equal(21u, (uint)UiKey.GamepadRT);
        Assert.Equal(22u, (uint)UiKey.GamepadB);
    }

    [Fact]
    public void The_triggers_and_B_reach_KeyPressed()
    {
        Assert.False(_ui.KeyPressed(UiKey.GamepadLT));
        FakeUiTable.Pressed.Add(UiKey.GamepadLT);
        FakeUiTable.Pressed.Add(UiKey.GamepadB);
        Assert.True(_ui.KeyPressed(UiKey.GamepadLT));
        Assert.True(_ui.KeyPressed(UiKey.GamepadB, claim: true));
        Assert.False(_ui.KeyPressed(UiKey.GamepadRT));
    }

    [Fact]
    public void The_claim_back_slot_follows_window_state()
    {
        Assert.Equal(1104, sizeof(UiNative.TableBack));  // claim_back at 1096, after window_state
        Assert.Equal(1096, (int)Marshal.OffsetOf<UiNative.TableBack>(nameof(UiNative.TableBack.ClaimBackFn)));
    }

    [Fact]
    public void ClaimBack_calls_kiln_ui_each_time_and_says_whether_it_held()
    {
        UiNative.ClaimBackOverride = &Claim;
        Assert.True(UiNative.ClaimBack());
        Assert.True(UiNative.ClaimBack());
        Assert.Equal(2, _claims);
        _answer = -1;  // refused (a native plugin's call would be): kiln.ui keeps Escape
        Assert.False(UiNative.ClaimBack());
    }

    [Fact]
    public void An_older_kiln_ui_has_no_claim_and_keeps_escape()
    {
        // the fake table is kiln.ui v4's size: no claim_back slot
        Assert.False(UiNative.ClaimBack());
        Assert.Equal(0, _claims);
    }
}
