// SPDX-License-Identifier: MIT
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln.FakeUi;
using Xunit;
using Hit = Kiln.EquipmentView.Hit;
using Zone = Kiln.EquipmentView.Zone;


namespace Kiln.EquipmentOverlayTests;

// Drive the shared body through its production input method. The move boundary
// records attempts and deliberately allows duplicates so they cannot hide here.
[Collection(UiSerial.Name)]
public sealed unsafe class EquipmentFunctionalInputTests : IDisposable
{
    private readonly IKilnBackend _previous = Backend.Current;
    private readonly FakeUiTable.Backend _backend = new();
    private readonly UiNative.TableDrag* _previousDrag = UiNative.DragOverride;
    private readonly delegate* unmanaged[Cdecl]<byte> _previousHover = UiNative.WindowHoveredOverride;
    private readonly WidgetsNative.Table* _widgets = (WidgetsNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(WidgetsNative.Table));
    private readonly UiNative.TableDrag* _drag = (UiNative.TableDrag*)NativeMemory.AllocZeroed((nuint)sizeof(UiNative.TableDrag));
    private readonly EquipmentInputMonitor _monitor = new();
    private readonly EquipmentView _body = new();
    private readonly UiDraw _ui = new() { Frame = new UiNative.Frame { Width = 1280, Height = 720, Capturing = 1, DpiScale = 1 } };
    private readonly EquipmentPageLayout _layout = EquipmentPageLayout.Create(1280, 720, 120, 1, 20, 2);
    private readonly Action<UiDraw, EquipmentPageLayout, Hit, bool, bool, bool, Func<bool>> _input;
    private EquipmentSheet _sheet = new(4, 1,
        [new("one:ring", "Ring", "Rings", new(11), default, 0, 0), new("two:ring", "Ring", "Rings", new(11), default, 0, 0)],
        [new(new(42), 1, 0, 3), new(new(42), 1, 0, 3)], ItemsStatus.Done);
    private static readonly Hit Pack = new(Zone.Pack, 0), Slot = new(Zone.Slot, 1), ActionButton = new(Zone.Action);
    private static uint _mouse, _buttons;
    private static bool _pad, _connected;
    private int _requests;

    public EquipmentFunctionalInputTests()
    {
        FakeUiTable.Install();
        Backend.Current = _backend;
        UiNative.ResetForTests();
        WidgetsNative.ResetForTests();
        _widgets->Header = new ServiceHeader { Version = 1, Size = (uint)sizeof(WidgetsNative.Table) };
        _widgets->GetInput = &ReadWidgets;
        FakeUiTable.Other[WidgetsNative.Service] = (nint)_widgets;
        _drag->PointerFn = &ReadPointer;
        UiNative.DragOverride = _drag;
        UiNative.WindowHoveredOverride = &Hovered;
        _body.Observer = _monitor;
        _body.SubmitMove = (_, _, _, _) => { _requests++; return true; };
        _body.Bind(_sheet);
        _input = typeof(EquipmentView).GetMethod("Input", BindingFlags.NonPublic | BindingFlags.Instance)!
            .CreateDelegate<Action<UiDraw, EquipmentPageLayout, Hit, bool, bool, bool, Func<bool>>>(_body);
    }

    public void Dispose()
    {
        _monitor.Dispose();
        UiNative.ResetForTests();
        WidgetsNative.ResetForTests();
        UiNative.DragOverride = _previousDrag;
        UiNative.WindowHoveredOverride = _previousHover;
        Backend.Current = _previous;
        FakeUiTable.Free();
        NativeMemory.Free(_drag);
        NativeMemory.Free(_widgets);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte Hovered() => 1;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte ReadPointer(UiNative.Pointer* p)
    {
        p->Flags = UiNative.PointerValid;
        p->Held = _mouse;
        p->X = p->Y = 100;
        return 1;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ReadWidgets(WidgetsNative.Input* input)
    {
        input->Flags = WidgetsNative.InputLive | (_connected ? WidgetsNative.InputPadConnected : 0u);
        input->Device = _pad ? WidgetsNative.DeviceGamepad : WidgetsNative.DeviceKeyboard;
        input->PadHeld = _buttons;
        return UiNative.Ok;
    }

    private void Frame(Hit hit = default, uint mouse = 0, bool pad = false, uint buttons = 0,
        bool connected = true, bool enter = false, Vector2 tilt = default, bool active = true)
    {
        (_mouse, _pad, _buttons, _connected) = (mouse, pad, buttons, connected);
        if (enter) FakeUiTable.Pressed.Add(UiKey.Enter);
        var input = UiWidgets.Input;
        _monitor.Sample(new(++_ui.Frame.Number, true, input, _ui.Pointer, mouse == 1, mouse == 2, FakeUiTable.Mods),
            [new PadState(0, connected, input.PadHeld, tilt, default, 0, 0)]);
        _input(_ui, _layout, hit, pad, active, true, static () => true);
        FakeUiTable.Pressed.Clear();
    }

    private void Refresh()
    {
        _sheet = _sheet with { Seq = _sheet.Seq + 1 };
        _body.Bind(_sheet);
    }

    [Fact]
    public void TheHostAndBodyMayShareANeutralFrameButNeitherCanReplayConfirm()
    {
        _body.FocusPack(true);
        Frame(pad: true, active: false);
        Frame(pad: true, buttons: WidgetsNative.PadA);
        Assert.Equal(1, _requests);
        Frame(pad: true, active: false, buttons: WidgetsNative.PadA);
        Frame(pad: true, buttons: WidgetsNative.PadA);
        Assert.Equal(1, _requests);
        Frame(pad: true, active: false);
        Frame(pad: true, buttons: WidgetsNative.PadA);
        Assert.Equal(2, _requests);
    }

    [Fact]
    public void ConfirmCannotSurviveDeviceSwitchReconnectOrRefresh()
    {
        Frame();
        _body.FocusPack(true);
        void Hold() => Frame(pad: true, buttons: WidgetsNative.PadA);
        Hold();
        Hold();
        Frame(pad: true);
        Frame(pad: true, connected: false, buttons: WidgetsNative.PadA);
        Hold();
        Hold();
        Assert.Equal(0, _requests);
        Frame(pad: true);
        Hold();
        Refresh();
        _body.FocusPack(true);
        for (int i = 0; i < 200; i++) Hold();
        Assert.Equal(1, _requests);
        Frame(pad: true);
        Hold();
        Assert.Equal(2, _requests);
        Frame(enter: true);
        Frame();
        Refresh();
        _body.FocusPack(true);
        Frame(enter: true);
        Assert.Equal(2, _requests);
        Frame();
        Frame(enter: true);
        Assert.Equal(3, _requests);
    }

    [Theory]
    [InlineData("opposite")]
    [InlineData("wheel")]
    [InlineData("lost")]
    [InlineData("modifier")]
    [InlineData("reconnect")]
    [InlineData("enter")]
    [InlineData("outside")]
    public void CancelledDragNeverConvertsIntoAPick(string reason)
    {
        Frame();
        Frame(Pack, 1);
        switch (reason)
        {
            case "opposite": Frame(Pack, 2); break;
            case "wheel":
                _monitor.Observe(new(MouseKeys.WheelDown, 0, 0, true, false, false, true));
                Frame(Slot, 1);
                break;
            case "lost": Frame(Slot, 1, active: false); break;
            case "modifier":
                FakeUiTable.Mods = KeyMods.Shift;
                Frame(Slot, 1);
                FakeUiTable.Mods = 0;
                break;
            case "reconnect": Frame(Slot, 1, connected: false); break;
            case "enter": Frame(Slot, 1, enter: true); break;
            case "outside": Frame(); break;
        }
        Frame(Slot);
        Frame();
        Assert.Equal(0, _requests);
        Frame(Pack, 1);
        Frame(Slot);
        Assert.Equal(1, _requests);
    }

    [Fact]
    public void RightDragCannotReturnAndDoubleClickCannotPickTheNextSheet()
    {
        Frame();
        Frame(Pack, 2);
        Frame(Slot, 2);
        Frame(Pack, 2);
        Frame(Pack);
        Assert.Equal(0, _requests);
        Frame(Pack, 2);
        Frame(Pack);
        Refresh();
        Frame();
        Frame(Pack, 2);
        Frame(Pack);
        Assert.Equal(1, _requests);
        Frame(ActionButton, 1);
        Frame(ActionButton);
        Frame(ActionButton, 1);
        Frame(ActionButton);
        Assert.Equal(0, _body.Choice);
        Assert.Equal(1, _requests);
    }

    [Fact]
    public void RefreshMustNotRetargetASecondRightClickAtTheSamePhysicalPoint()
    {
        Frame();
        var second = new Hit(Zone.Pack, 1);
        Frame(second, 2);
        Frame(second);
        Assert.Equal(1, _requests);
        Refresh();
        Frame();
        Frame(Pack, 2);
        Frame(Pack);
        Assert.Equal(1, _requests);
    }

    [Fact]
    public void StickMovesOncePerTiltAndNeverConfirms()
    {
        Frame();
        Frame(pad: true, tilt: Vector2.UnitX);
        Frame(pad: true, tilt: Vector2.UnitX);
        Assert.Equal(0, _body.Slot);
        Frame(pad: true);
        // At 0.51 the native feed emits the sole movement. Once the stick
        // passes 0.55 on the next frame the managed monitor must not step again.
        Frame(pad: true, tilt: new(.6f,0));
        Assert.Equal(0, _body.Slot);
        Frame(pad: true);
        FakeUiTable.Pressed.Add(UiKey.GamepadDpadRight);
        Frame(pad: true, tilt: new(.51f,0));
        Assert.Equal(1, _body.Slot);
        Frame(pad: true, tilt: new(.6f,0));
        Assert.Equal(1, _body.Slot);
        Frame(pad: true);
        FakeUiTable.Pressed.Add(UiKey.GamepadDpadLeft);
        Frame(pad: true, tilt: -Vector2.UnitX);
        Assert.Equal(0, _body.Slot);
        Assert.Equal(0, _requests);
    }

    [Fact]
    public void ADriftingStickOrASecondCopyOfThePadDoesNotLockTheScreen()
    {
        // A worn stick rests past its dead zone. A pad helper program shows the same pad twice.
        PadState Copy(int i, PadButtons held) => new(i, true, held, new(.3f, 0), new(0, -.3f), 0, 0);
        void Sample(PadButtons held)
        {
            _pad = _connected = true;
            _buttons = held == PadButtons.None ? 0 : WidgetsNative.PadA;
            _monitor.Sample(new(++_ui.Frame.Number, true, UiWidgets.Input), [Copy(0, held), Copy(1, held)]);
        }
        Sample(PadButtons.None);
        Assert.True(_monitor.Neutral);
        Sample(PadButtons.A);
        Assert.False(_monitor.Neutral);
        Assert.False(_monitor.Interrupted);
        Sample(PadButtons.None);
        Assert.True(_monitor.Neutral);
    }

    [Fact]
    public void CapturedRemapsAndBoundedOverflowBlockNeutralWithoutKeystrokeLogging()
    {
        Frame();
        var key = new KeyPress('Z', 0, 0, true, false, false, true);
        Assert.False(_monitor.Observe(key));
        Frame();
        Assert.False(_monitor.Neutral);
        _monitor.ForgetHeldKeys();
        Frame();
        Assert.True(_monitor.Neutral);
        for (int i = 0; i < 60; ++i)
        {
            _monitor.Observe(key);
            _monitor.Observe(key with { Down = false });
        }
        Frame();
        Assert.True(_monitor.Interrupted);
        Assert.False(_monitor.Neutral);
        _monitor.Observe(key with { VirtualKey = MouseKeys.WheelUp });
        Frame();
        Assert.Equal(-1, _monitor.Wheel);
        Frame();
        Assert.True(_monitor.Neutral);
        Assert.Equal(0, _monitor.Wheel);
        Assert.DoesNotContain(_backend.Logs, s => s.Contains("Equipment probe"));
    }
}
