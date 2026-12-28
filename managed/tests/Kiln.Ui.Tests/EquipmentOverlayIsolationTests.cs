// SPDX-License-Identifier: MIT
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln;
using Kiln.FakeUi;
using Xunit;


namespace NavigationTests;

// Exercise the real manager and screen stack against fake Kiln services. The
// native menu wins even between the last good HUD tick and a delayed callback.
[Collection(UiSerial.Name)]
public sealed unsafe class EquipmentOverlayIsolationTests
{
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Popups(UiNative.Popups* p) { p->Available = 1; p->Frame = 41; return 0; }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Input(WidgetsNative.Input* p) { p->Flags = WidgetsNative.InputLive; return 0; }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte Begin(NativeStr name, byte* open, uint flags) => 1;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte WheelIdle() => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int CaptureStatus(UiNative.Status* status)
    {
        status->MenuOpen = FakeUiTable.MenuOpen ? (byte)1 : (byte)0;
        status->Capturing = UiEngine.CaptureWanted() == 0 ? (byte)0 : (byte)1;
        return UiNative.Ok;
    }

    [Theory]
    [InlineData(HudScreen.Character)]
    [InlineData(HudScreen.Backpack)]
    [InlineData(HudScreen.InGameMenu)]
    public void NativeMenuVetoesDelayedLaunchMoveAndBumperWithoutAnExtraTick(HudScreen menu)
    {
        var previous = Backend.Current;
        var ready = UiEngine.HudReady;
        var oldPopups = UiNative.PopupsOverride;
        var bottom = NavigationHeader.Bottom;
        WidgetsNative.Table widgets = default;
        try
        {
            FakeUiTable.Install();
            Backend.Current = new HudReflectionBackend(new FakeUiTable.Backend(), FakeHudTypes.Default);
            UiNative.ResetForTests();
            WidgetsNative.ResetForTests();
            UiNative.PopupsOverride = &Popups;
            FakeUiTable.Table->Base.Base.Base.Begin = &Begin;
            FakeUiTable.Table->Base.Base.Base.Status = &CaptureStatus;
            FakeUiTable.Table->Base.Base.WheelActive = &WheelIdle;
            widgets.Header = new ServiceHeader { Version = 1, Size = (uint)sizeof(WidgetsNative.Table) };
            widgets.GetInput = &Input;
            FakeUiTable.Other[WidgetsNative.Service] = (nint)(&widgets);
            UiEngine.HudReady = true;
            var hud = GameScreen.None with
            {
                State = GameUiState.Play, Hud = HudScreen.InGame, Kind = ScreenKind.InGame, Frame = 41
            };
            var native = hud with { Hud = menu };
            var current = hud;
            var sheet = new EquipmentSheet(2, 1,
                [new("test:light", "Lantern", "Accessories", new(11), default, 0, 0)],
                [new(new(42), 1, 1, 1)], ItemsStatus.Done);
            var queue = new Queue<Action>();
            var sent = new List<NavigationPage>();
            Func<bool>? guard = null;
            using var manager = new EquipmentManager(() => hud.Frame, sent.Add)
            {
                World = () => 1, Current = () => current, Focused = () => true, Sheet = () => sheet,
                Dispatch = queue.Enqueue, Render = (_, _, _, _, _, mayMove) => guard = mayMove
            };
            manager.Install();
            void Idle()
            {
                Assert.Empty(sent);
                Assert.Empty(queue);
                Assert.Empty(Ui.OpenScreens);
                Assert.False(EquipmentManager.Capturing);
                Assert.Equal(0u, UiEngine.CaptureWanted());
            }

            // The map and popup copies still look healthy. Recheck the actual
            // HUD when the queued callback runs, before publishing capture.
            manager.Tick(hud);
            manager.Request();
            Assert.Single(queue);
            current = native;
            queue.Dequeue()();
            Idle();
            FakeUiTable.MenuOpen = true;
            Assert.Null(EquipmentManager.ShellSheet());
            Assert.False(EquipmentManager.FromShell(sheet, () => FakeUiTable.MenuOpen = false));
            Assert.True(FakeUiTable.MenuOpen);
            FakeUiTable.MenuOpen = false;
            manager.Tick(native);
            manager.Request();
            current = hud;
            manager.Tick(hud);
            Idle(); // returning to play never replays the refused request

            var ui = new UiDraw { Frame = new UiNative.Frame { Width = 1920, Height = 1080, DpiScale = 1, Capturing = 1 } };
            void Start()
            {
                manager.Request();
                Assert.Single(queue);
                queue.Dequeue()();
                Assert.True(EquipmentManager.Capturing);
                UiEngine.DrawScreens(ui);
                UiEngine.DrawScreens(ui);
                Assert.True(guard!());
            }
            Start();
            var priorGuard = guard!;
            current = native;
            Assert.False(priorGuard());
            UiEngine.DrawScreens(ui);
            Idle();
            current = hud;
            manager.Tick(hud);
            Start();
            Assert.False(priorGuard());
            FakeUiTable.Pressed.Add(UiKey.GamepadRB);
            UiEngine.DrawScreens(ui);
            FakeUiTable.Pressed.Clear();
            Assert.Single(queue);
            current = native;
            queue.Dequeue()();
            Idle();
            current = hud;
            manager.Tick(hud);
            Idle();
        }
        finally
        {
            FakeUiTable.Pressed.Clear();
            FakeUiTable.MenuOpen = false;
            NavigationHeader.Bottom = bottom;
            UiNative.PopupsOverride = oldPopups;
            UiEngine.HudReady = ready;
            Backend.Current = previous;
            UiNative.ResetForTests();
            WidgetsNative.ResetForTests();
            FakeUiTable.Free();
        }
    }
}
