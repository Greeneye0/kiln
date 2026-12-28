// SPDX-License-Identifier: MIT
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln.FakeUi;
using Xunit;


namespace Kiln.EquipmentOverlayTests;

public sealed unsafe partial class EquipmentOverlayIntegrationTests
{
    // Use the same delivery path as OnNativeKey, separate from managed binding
    // dispatch and the UI frame. Real key edges may arrive between either.
    private long _observerId;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int RememberObserver(ulong owner, delegate* unmanaged[Cdecl]<UiNative.Key*, void*, byte> fn,
        void* user, ulong* handle)
    {
        _fake._observerId = (long)(nint)user;
        *handle = 72;
        return UiNative.Ok;
    }

    private void ObserveKey(uint vk, bool down)
    {
        Assert.True(_observerId > 0);
        Assert.False(KeyInput.Deliver(_observerId, new UiNative.Key
        {
            Vk = vk, Down = down ? (byte)1 : (byte)0, Captured = 1
        }));
    }

    [Fact]
    public void SecondFocusLossBeforeNeutralRetiresKeysReleasedInAnotherWindow()
    {
        Functional();
        FakeUiTable.Table->Base.Base.Base.SubscribeKey = &RememberObserver;
        OpenFunctional(HudScreen.Character);
        var layout = ProbeLayout();
        PointAt(layout.Cell(true, 0));
        Frame(1);
        _manager.FocusLost();
        PointAt(layout.Cell(false, 0));
        Frame(1); // still suspended
        ObserveKey('Z', true);
        Frame();
        Frame();
        Assert.False(EquipmentOverlayVisit.Armed);
        // Focus leaves again and the other window gets Z-up. A return must
        // forget the orphaned press, but must still wait for a neutral frame.
        _manager.FocusLost();
        Frame(1);
        Assert.False(EquipmentOverlayVisit.Armed);
        Ready();
        NoTransaction();
        BackToMenu();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void KeyOrWheelAfterNeutralCancelsPostedSwitchAndDrainsBeforeClose(bool wheel)
    {
        Functional();
        FakeUiTable.Table->Base.Base.Base.SubscribeKey = &RememberObserver;
        var switched = EnableSwitching();
        OpenFunctional(HudScreen.Backpack);
        Frame(key: UiKey.M);
        var commit = Assert.Single(_posted);
        _posted.Clear();
        ObserveKey(wheel ? MouseKeys.WheelDown : 'Z', true);
        commit();
        commit();
        Assert.Empty(switched);
        Frame();
        Assert.True(EquipmentOverlayVisit.Active && !EquipmentOverlayVisit.Armed);
        Assert.Equal(1u, _currentCapture);
        if (!wheel)
        {
            Frame();
            Assert.True(EquipmentOverlayVisit.Active);
            ObserveKey('Z', false);
            Frame();
        }
        Frame();
        Collapsed();
        Assert.Empty(switched);
        NoTransaction();
    }

    [Fact]
    public void CapturedEscapeWaitsForReleaseAndAQuietFrame()
    {
        Functional();
        FakeUiTable.Table->Base.Base.Base.SubscribeKey = &RememberObserver;
        OpenFunctional(HudScreen.Journal);
        Frame(key: UiKey.Tab);
        ObserveKey(0x1b, true);
        Assert.True(UiEngine.Key(new UiNative.Key { Vk = 0x1b, Down = 1, Captured = 1 }));
        Frame(key: UiKey.Escape);
        for (int i = 0; i < 16; ++i)
        {
            Frame(key: UiKey.Enter);
            Assert.True(EquipmentOverlayVisit.Active && !EquipmentOverlayVisit.Armed);
            Assert.Equal(1u, _currentCapture);
        }
        ObserveKey(0x1b, false);
        Frame();
        Assert.True(EquipmentOverlayVisit.Active);
        Frame();
        Collapsed();
        NoTransaction();
    }

    [Theory]
    [InlineData(HudScreen.Character)]
    [InlineData(HudScreen.Backpack)]
    [InlineData(HudScreen.PlayerCrafting)]
    [InlineData(HudScreen.SkillTree)]
    [InlineData(HudScreen.Journal)]
    [InlineData(HudScreen.Map)]
    [InlineData(HudScreen.Social)]
    public void ControllerBackLeavesTheSameMenuAfterReleaseAcrossAllOrigins(HudScreen origin)
    {
        Functional();
        var switched = EnableSwitching();
        OpenFunctional(origin);
        var generation = _menu.Generation;
        _pad = true;
        Ready();
        Frame(key: UiKey.GamepadBack, buttons: WidgetsNative.PadBack);
        for (int i = 0; i < 12; ++i)
        {
            Frame(buttons: WidgetsNative.PadBack | WidgetsNative.PadA);
            Assert.True(EquipmentOverlayVisit.Active && !EquipmentOverlayVisit.Armed);
            Assert.Equal(1u, _currentCapture);
        }
        Frame();
        Collapsed();
        Tick();
        Assert.True(EquipmentOverlayHost.TryRead(out var live));
        Assert.Equal(origin, live.Tab);
        Assert.Equal(generation, live.Generation);
        Assert.Empty(switched);
        NoTransaction();
    }

    [Fact]
    public void ReturnedTabCannotInheritAPostedSwitchFromAnOlderVisit()
    {
        Functional();
        var switched = EnableSwitching();
        for (int i = 0; i < 16; ++i)
        {
            OpenFunctional(HudScreen.Backpack);
            Frame(key: UiKey.J);
            var commit = Assert.Single(_posted);
            _posted.Clear();
            _menu = _menu with { Tab = HudScreen.Journal };
            Tick();
            Collapsed();
            OpenFunctional(HudScreen.Backpack);
            commit();
            Assert.True(EquipmentOverlayVisit.Armed);
            BackToMenu();
        }
        Assert.Empty(switched);
        NoTransaction();
    }
}
