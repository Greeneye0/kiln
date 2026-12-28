// SPDX-License-Identifier: MIT
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln;
using Kiln.FakeUi;
using Xunit;


namespace NavigationTests;

[Collection(UiSerial.Name)]
public sealed unsafe class EquipmentManagerTests
{
    private static readonly GameScreen Hud = GameScreen.None with { State = GameUiState.Play, Hud = HudScreen.InGame, Frame = 41, Kind = ScreenKind.InGame };
    private static uint _capture;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ReadHud(UiNative.Screen* p)
    {
        p->Available = 1;
        p->Frame = Hud.Frame;
        p->HudScreen = (byte)Hud.Hud;
        p->UiState = (byte)Hud.State;
        return 0;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Subscribe(ulong owner, delegate* unmanaged[Cdecl]<UiNative.Screen*, void*, void> tick,
        void* user, ulong* handle)
    {
        *handle = 1;
        return UiNative.Ok;
    }
    private static bool _popup, _wheel, _typing;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte ModKeys() => _typing ? (byte)1 : (byte)0;
    private static uint _held;
    private static delegate* unmanaged[Cdecl]<uint*, void*, void> _windowInput;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Watch(ulong owner, delegate* unmanaged[Cdecl]<uint*, void*, void> call, void* user, ulong* handle)
    {
        _windowInput = call;
        *handle = 117;
        return UiNative.Ok;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Unwatch(ulong handle)
    {
        if (handle == 117) _windowInput = null;
        return UiNative.Ok;
    }
    private static void LoseWindowFocus()
    {
        Assert.True(_windowInput != null);
        uint* record = stackalloc uint[12];
        record[0] = 48;
        record[1] = 4;
        _windowInput(record, null);
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte Wheel() => _wheel ? (byte)1 : (byte)0;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Popups(UiNative.Popups* p) { p->Available = 1; p->Frame = 41; p->Flags = _popup ? 1u : 0; return 0; }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Input(WidgetsNative.Input* p) { p->Flags = WidgetsNative.InputLive; p->PadHeld = _held; return 0; }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Capture(uint count) => _capture = count;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int CaptureStatus(UiNative.Status* status)
    {
        status->MenuOpen = FakeUiTable.MenuOpen ? (byte)1 : (byte)0;
        status->Capturing = (byte)_capture;
        return UiNative.Ok;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte Begin(NativeStr name, byte* open, uint flags) => 1;

    [Fact]
    public void FullScreenHandsOffOnceAndRetiresOnInterruption()
    {
        var previous = Backend.Current;
        var ready = UiEngine.HudReady;
        var oldPopups = UiNative.PopupsOverride;
        WidgetsNative.Table3 widgets = default;
        UiNative.TableModKeys full = default;
        UiNative.Table6 focus = default;
        try
        {
            FakeUiTable.Install();
            Backend.Current = new HudReflectionBackend(new FakeUiTable.Backend(), FakeHudTypes.Default);
            UiNative.ResetForTests();
            WidgetsNative.ResetForTests();
            UiNative.PopupsOverride = &Popups;
            FakeUiTable.Table->Base.Base.Base.GetScreen = &ReadHud;
            FakeUiTable.Table->Base.Base.WheelActive = &Wheel;
            FakeUiTable.Table->Base.Base.Base.Begin = &Begin;
            FakeUiTable.Table->Base.Base.Base.SetCapture = &Capture;
            FakeUiTable.Table->Base.Base.Base.Status = &CaptureStatus;
            FakeUiTable.Table->Base.Base.Base.Unsubscribe = &Unwatch;
            focus.Base = *FakeUiTable.Table;
            focus.Base.Base.Base.Base.Header = new ServiceHeader { Version = 6, Size = (uint)sizeof(UiNative.Table6) };
            focus.SubscribeWindowInput = (delegate* unmanaged[Cdecl]<ulong, delegate* unmanaged[Cdecl]<uint*, void*, void>, void*, ulong*, int>)&Watch;
            Assert.Equal(1144, sizeof(UiNative.TableModKeys));
            focus.Base.Base.Base.Base.Header.Size = (uint)sizeof(UiNative.TableModKeys);
            *(UiNative.Table6*)&full = focus;
            full.ModKeysBlocked = &ModKeys;
            FakeUiTable.Other["kiln.ui"] = (nint)(&full);
            widgets.V2.V1.Header = new ServiceHeader { Version = 1, Size = (uint)sizeof(WidgetsNative.Table3) };
            widgets.V2.V1.GetInput = &Input;
            FakeUiTable.Other[WidgetsNative.Service] = (nint)(&widgets);
            UiEngine.HudReady = true;
            var ui = new UiDraw { Frame = new UiNative.Frame { Width = 3840, Height = 2160, Capturing = 1, DpiScale = 1.6f } };
            var queue = new Queue<Action>();
            var sent = new List<NavigationPage>();
            var screen = Hud;
            uint world = 2;
            ulong observation = 41;
            var subscriptions = typeof(Ui.Screens).GetField("TickHandlers",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
            var handlers = (OwnedList<Action<GameScreen>>)subscriptions.GetValue(null)!;
            int initial = handlers.Count;
            var focused = true;
            EquipmentSheet? sheet = Sample();
            EquipmentView? body = null;
            bool active = false;
            Func<bool>? canAct = null;
            using var manager = new EquipmentManager(() => observation, sent.Add)
            {
                World = () => world, Current = () => screen, Dispatch = queue.Enqueue,
                Focused = () => focused, Sheet = () => sheet,
                Render = (shown, _, _, _, enabled, guard) => { body = shown; active = enabled; canAct = guard; }
            };
            void Idle()
            {
                Assert.Equal(0u, UiEngine.CaptureWanted());
                Assert.Equal(0u, _capture);
                Assert.Empty(Ui.OpenScreens);
                Assert.False(EquipmentManager.Capturing);
                Assert.Equal(initial + 1, handlers.Count);
            }
            void Start()
            {
                manager.Tick(screen);
                manager.Request();
                manager.Request();
                Assert.Single(queue);
                queue.Dequeue()();
                Assert.True(Assert.Single(Ui.OpenScreens).Options.FullScreen);
                Assert.Equal(1u, _capture);
                var previousBody = body;
                UiEngine.DrawScreens(ui);
                Assert.NotSame(previousBody, body);
                Assert.False(active);
                UiEngine.DrawScreens(ui);
                Assert.True(active);
                Assert.True(canAct!());
            }
            void Press(UiKey key)
            {
                FakeUiTable.Pressed.Add(key);
                UiEngine.DrawScreens(ui);
                FakeUiTable.Pressed.Clear();
            }

            manager.Install();
            manager.Install();
            Assert.True(_windowInput != null);
            manager.Request(); // no successful UI tick
            Assert.Empty(queue);
            foreach (var hud in new[] { HudScreen.Character, HudScreen.Map, HudScreen.Journal, HudScreen.Backpack,
                HudScreen.SkillTree, HudScreen.Social, HudScreen.PlayerCrafting, HudScreen.TextChat,
                HudScreen.StorageChest, HudScreen.CharacterCustomization, HudScreen.InGameMenu })
            {
                screen = Hud with { Hud = hud };
                manager.Tick(screen);
                manager.Request();
                Assert.Empty(queue);
                Idle();
            }
            screen = Hud;
            _typing = true; // even if the completion API did not return any text
            manager.Tick(screen);
            manager.Request();
            Assert.Empty(queue);
            _typing = false;
            int playCalls = 0, alwaysCalls = 0;
            HudLine[] lines = [
                new("play", HudAnchor.TopLeft, null) { PlayHudOnly = true, Provider = () => { playCalls++; return ""; } },
                new("always", HudAnchor.TopLeft, null) { Provider = () => { alwaysCalls++; return ""; } }
            ];
            Start();
            UiEngine.DrawHud(ui, lines, Hud);
            Assert.Equal((0, 1), (playCalls, alwaysCalls));
            _typing = true;
            Assert.False(canAct!());
            manager.Tick(screen);
            Idle();
            _typing = false;
            UiEngine.DrawHud(ui, lines, Hud);
            Assert.Equal((1, 2), (playCalls, alwaysCalls));
            Start();
            _capture = 0; // A previously captured frame can still be in flight.
            Assert.False(canAct!());
            UiEngine.DrawScreens(ui);
            Idle();
            manager.Tick(screen);
            manager.Request();
            Assert.Single(queue);
            queue.Dequeue()();
            _capture = 0; // No ownership even on the first rendered frame.
            UiEngine.DrawScreens(ui);
            Idle();
            _wheel = true;
            manager.Tick(screen);
            manager.Request();
            Assert.Empty(queue);
            _wheel = false;
            Start();
            _wheel = true;
            Assert.False(canAct!());
            manager.Tick(screen);
            Idle();
            _wheel = false;
            sheet = Sample() with { Slots = [] };
            manager.Tick(screen);
            manager.Request();
            Assert.Empty(queue);
            Idle();
            sheet = Sample();
            manager.Tick(screen);
            FakeUiTable.MenuOpen = true;
            Assert.Same(sheet,EquipmentManager.ShellSheet());
            Assert.False(EquipmentManager.FromShell(Sample(), () => throw new Exception("Stale press")));
            _popup = true;
            Assert.Null(EquipmentManager.ShellSheet());
            _popup = false;
            Assert.True(EquipmentManager.FromShell(sheet, () => FakeUiTable.MenuOpen = false));
            Assert.True(EquipmentManager.Capturing);
            EquipmentManager.CancelPending();
            Idle();
            manager.Tick(screen);
            int leaked = 0;
            var wrongWorld = EquipmentManager.GuardPad(() => leaked++);
            world++;
            wrongWorld();
            world--;
            var wrongView = EquipmentManager.GuardPad(() => leaked++);
            sheet = sheet with { View = sheet.View + 1 };
            wrongView();
            sheet = Sample();
            Assert.Equal(0, leaked);
            var pad = EquipmentManager.GuardPad(manager.Request);
            manager.Request();
            UiEngine.Key(new UiNative.Key { Vk = 0x1b, Down = 1 });
            pad();
            Assert.Single(queue);
            queue.Dequeue()();
            Idle();

            for (int i = 0; i < 100; ++i)
            {
                Start();
                Press(UiKey.GamepadB);
                Assert.False(canAct!());
                Idle();
            }
            manager.Tick(screen);
            var f8 = new UiNative.Key { Vk = 0x77, Down = 1 };
            Assert.True(UiEngine.Key(f8));
            queue.Dequeue()();
            LoseWindowFocus(); // F8 released outside the game
            UiEngine.DrawScreens(ui);
            Assert.False(active);
            UiEngine.DrawScreens(ui);
            Assert.True(active);
            Press(UiKey.Escape);
            Idle();
            manager.Tick(screen);
            Assert.True(UiEngine.Key(f8));
            Assert.True(UiEngine.Key(f8 with { Repeat = 1 }));
            UiEngine.Key(f8 with { Down = 0 });
            Assert.Single(queue);
            queue.Dequeue()();
            Assert.True(EquipmentManager.Capturing);
            var fired = 0;
            using (var conflict = KeyBindings.Register("equipment.behind", "Q", () => fired++))
            {
                UiEngine.Key(new UiNative.Key { Vk = 'Q', Captured = 1, Down = 1 });
                Assert.Equal(0, fired);
                Assert.True(UiEngine.Key(new UiNative.Key { Vk = 0x1b, Captured = 1, Down = 1 }));
                Idle();
            }

            // Simulate a configured chord on controller 1. Dispatch two phase
            // changes independently. The earlier Back must beat a queued launch.
            var binding = Assert.IsType<KeyBinding>(KeyBindings.Find(EquipmentLauncher.Id));
            // A menu bound to unmodified F8 can opt into captured input. The
            // shifted Equipment shortcut must not toggle it or leave a press.
            var shortcut = KeyChord.Parse("Shift+F8");
            binding.Keys = KeySlots.Of(shortcut) with { Items = Array.AsReadOnly(KeyBindings.DefineSlots(shortcut, null)) };
            var otherPresses = 0;
            using (var other = KeyBindings.Register("fixture.menu", "F8", () => otherPresses++))
            {
                other.WhileCapturing = true;
                manager.Tick(screen);
                var open = f8 with { Mods = (uint)shortcut.Mods };
                Assert.True(UiEngine.Key(open));
                UiEngine.Key(open with { Down = 0 });
                Assert.Equal(0, otherPresses);
                Assert.False(ui.KeyPressed(other));
                Assert.Single(queue);
                queue.Dequeue()();
                Assert.True(EquipmentManager.Capturing);
                UiEngine.Key(f8 with { Captured = 1 });
                UiEngine.Key(f8 with { Captured = 1, Down = 0 });
                Assert.Equal(0, otherPresses);
                Assert.False(ui.KeyPressed(other));
                Press(UiKey.Escape);
                Idle();
                Assert.True(UiEngine.Key(f8));
                UiEngine.Key(f8 with { Down = 0 });
                Assert.Equal(1, otherPresses);
                Assert.True(ui.KeyPressed(other));
                Assert.Empty(queue);
            }
            var chord = KeyChord.Parse("Pad:LS+Y");
            binding.Keys = KeySlots.Of(chord) with { Items = Array.AsReadOnly(KeyBindings.DefineSlots(chord, null)) };
            var btn = new UiNative.Key { Vk = chord.VirtualKey, Down = 1, Mods = (uint)chord.Mods };
            UiKeyDispatch.ResetForTests();
            FakeUiTable.Table->Base.Base.Base.SubscribeUiTick = &Subscribe;
            manager.Tick(screen);
            Assert.True(UiEngine.Key(btn, 1));
            UiEngine.Key(btn with { Down = 0 }, 1);
            UiEngine.Key(new UiNative.Key { Vk = PadKeys.B, Down = 1 }, 1);
            UiKeyDispatch.Drain();
            Assert.Empty(queue);
            Assert.True(UiEngine.Key(btn, 1));
            UiKeyDispatch.Drain();
            Assert.Single(queue);
            queue.Dequeue()();
            Assert.True(EquipmentManager.Capturing);
            UiEngine.DrawScreens(ui);
            UiEngine.DrawScreens(ui);
            Assert.False(active);
            UiEngine.Key(btn with { Down = 0 }, 1);
            Assert.False(binding.IsDown);
            UiEngine.DrawScreens(ui);
            Assert.False(active);
            UiEngine.DrawScreens(ui);
            Assert.True(active);
            Assert.True(UiEngine.Key(new UiNative.Key { Vk = PadKeys.B, Down = 1, Captured = 1 }, 1));
            Idle();

            foreach (var (key, page) in new[] { (UiKey.N, NavigationPage.Character), (UiKey.H, NavigationPage.Skills),
                (UiKey.B, NavigationPage.Backpack), (UiKey.M, NavigationPage.World), (UiKey.J, NavigationPage.Journal),
                (UiKey.V, NavigationPage.Crafting), (UiKey.Q, NavigationPage.Character), (UiKey.E, NavigationPage.Skills),
                (UiKey.GamepadLB, NavigationPage.Character), (UiKey.GamepadRB, NavigationPage.Skills) })
            {
                Start();
                Press(key);
                Press(key);
                Assert.False(canAct!());
                Assert.Single(queue);
                queue.Dequeue()();
                Assert.Equal(page, Assert.Single(sent));
                sent.Clear();
                Idle();
            }
            Start();
            Press(UiKey.H);
            Press(UiKey.Escape);
            queue.Dequeue()();
            Idle();
            Start();
            Press(UiKey.N);
            ++world;
            queue.Dequeue()();
            Idle();
            Start();
            _popup = true;
            manager.Tick(screen);
            _popup = false;
            Idle();
            manager.Tick(screen);
            var stalePad = EquipmentManager.GuardPad(() => leaked++);
            manager.Request();
            LoseWindowFocus();
            stalePad();
            Assert.Equal(0, leaked);
            queue.Dequeue()();
            Idle();
            Start();
            var retained = body;
            var staleMove = canAct!;
            focused = false;
            manager.Tick(screen);
            Assert.True(EquipmentManager.BlockBack());
            Assert.True(UiEngine.Key(new UiNative.Key { Vk = PadKeys.B, Down = 1, Captured = 1 }, 1));
            Press(UiKey.GamepadBack);
            Assert.Same(retained, body);
            Assert.False(active);
            Assert.False(staleMove());
            Assert.Equal(1u, _capture);
            focused = true;
            _held = WidgetsNative.PadA;
            Press(UiKey.N);
            UiEngine.DrawScreens(ui);
            Assert.Empty(queue);
            Assert.False(active);
            _held = 0;
            Press(UiKey.Escape); // stale first frame back
            Assert.True(EquipmentManager.Capturing);
            UiEngine.DrawScreens(ui);
            Assert.False(active);
            UiEngine.DrawScreens(ui);
            Assert.True(active);
            Assert.True(canAct!());
            Assert.False(staleMove());
            Assert.Same(retained, body);
            Assert.False(EquipmentManager.BlockBack());
            Press(UiKey.GamepadRB);
            Assert.Single(queue);
            LoseWindowFocus(); // both events between draws
            UiEngine.DrawScreens(ui);
            UiEngine.DrawScreens(ui);
            queue.Dequeue()();
            Assert.True(EquipmentManager.Capturing);
            Assert.Empty(sent);
            Assert.True(active);
            LoseWindowFocus();
            sheet = null;
            UiEngine.DrawScreens(ui);
            Assert.False(active);
            sheet = Sample() with { Seq = 2 };
            UiEngine.DrawScreens(ui);
            Assert.False(active);
            UiEngine.DrawScreens(ui);
            Assert.True(active);
            Assert.True(canAct!());
            Press(UiKey.Escape);
            Idle();
            Start();
            focused = false;
            manager.Tick(screen);
            EquipmentManager.CancelPending();
            focused = true;
            manager.Tick(screen);
            UiEngine.DrawScreens(ui);
            Idle();
            Start();
            focused = false;
            manager.Tick(screen);
            sheet = Sample() with { View = 99 };
            manager.Tick(screen);
            focused = true;
            sheet = Sample();
            Idle();
            Start();
            focused = false;
            manager.Tick(screen);
            world++;
            manager.Tick(screen);
            focused = true;
            Idle();
            Start();
            focused = false;
            world = 0;
            manager.Tick(screen);
            focused = true;
            world = 3;
            Idle();
            Start();
            observation = 40;
            UiEngine.DrawScreens(ui);
            Assert.False(active);
            Assert.False(canAct!());
            observation = 41;
            sheet = null;
            UiEngine.DrawScreens(ui);
            Assert.True(EquipmentManager.Capturing);
            Assert.False(active);
            Assert.False(canAct!());
            sheet = Sample();
            UiEngine.DrawScreens(ui);
            Assert.False(active);
            UiEngine.DrawScreens(ui);
            Assert.True(active);
            sheet = Sample() with { View = 10 };
            manager.Tick(screen);
            Idle();
            Start();
            observation = 0;
            manager.Tick(screen);
            observation = 41;
            Idle();
            Start();
            using (var competing = Ui.Screen("Fixture", _ => { }, new UiScreenOptions { FullScreen = true }))
            {
                competing.Open();
                Assert.False(canAct!());
                manager.Tick(screen);
                Assert.False(EquipmentManager.Capturing);
                Assert.True(competing.IsOpen);
            }
            Idle();
            Start();
            Press(UiKey.GamepadBack);
            Idle();
            manager.Tick(screen);
            manager.Request();
            manager.Dispose();
            manager.Install();
            queue.Dequeue()();
            Idle();
            Assert.Empty(sent);
            Start();
            LoseWindowFocus();
            manager.Dispose();
            Assert.True(_windowInput == null);
            Assert.Equal(0u, _capture);
            Assert.Equal(initial, handlers.Count);
            Assert.Null(KeyBindings.Find(EquipmentLauncher.Id));
        }
        finally
        {
            _popup = _wheel = _typing = false;
            _held = 0;
            _windowInput = null;
            FakeUiTable.Other.Remove("kiln.ui");
            UiNative.PopupsOverride = oldPopups;
            UiEngine.HudReady = ready;
            UiKeyDispatch.ResetForTests();
            Backend.Current = previous;
            UiNative.ResetForTests();
            WidgetsNative.ResetForTests();
            FakeUiTable.Free();
        }
    }

    private static EquipmentSheet Sample() => new(2, 1,
        [new("test:light", "Lantern", "Accessories", new(11), default, 0, 0)], [], ItemsStatus.Done);

    [Fact]
    public void FocusCancellationKeepsBothGridPositionsButNeverReusesADragOrAPickAcrossRevisions()
    {
        var sheet = Sample() with
        {
            Slots = [.. Enumerable.Range(0, 32).Select(i =>
                new ExtraEquipmentSlotView($"test:slot{i}", "Ring", "Rings", new(11), default, 0, 0))],
            Pack = [.. Enumerable.Range(0, 256).Select(_ => new EquipmentChoice(new(11), 1, 1, uint.MaxValue))]
        };
        var visit = new NavigationVisit(7, sheet);
        var body = visit.Body;
        body.Bind(sheet);
        var layout = EquipmentPageLayout.Create(1280, 720, 120, 1, 20, body.GroupSize);
        body.Move(0, 100, layout);
        body.FocusPack(true);
        body.Move(0, 100, layout);
        body.Reveal(layout);
        int First(bool pack)
        {
            var cell = layout.Cell(pack, 0);
            return body.Target(layout, new System.Numerics.Vector2(cell.X + 1, cell.Y + 1)).Index;
        }
        var before = (body.Slot, body.Choice, First(false), First(true));
        Assert.True(First(false) > 0 && First(true) > 0);
        body.Gesture(default, false, false, true);
        body.Gesture(new(EquipmentView.Zone.Pack, 0), true, false, true);
        Assert.True(visit.TryQueue());
        visit.Suspend();
        var firstLoss = visit.Interruption!;
        visit.InterruptGestures();
        Assert.False(visit.Queued);
        Assert.False(visit.ReturnExpired(100));
        Assert.True(visit.ReturnExpired(2100));
        visit.Suspend();
        Assert.False(visit.Resume(firstLoss));
        Assert.False(visit.ReturnExpired(2200));
        Assert.True(visit.Resume(visit.Interruption!));
        Assert.False(body.Bind(sheet));
        Assert.Equal(before, (body.Slot, body.Choice, First(false), First(true)));
        var release = body.Gesture(new(EquipmentView.Zone.Slot, body.Slot), false, false, true);
        Assert.Equal(EquipmentView.Zone.None, release.Start.Area);
        Assert.True(body.Bind(sheet with { Seq = 2 }));
        Assert.Equal(before.Slot, body.Slot);
        Assert.Equal(-1, body.Choice); // no stable instance key in a new published sheet
    }

    [Fact]
    public void StablePressCannotCrossViewsDevicesOrBounds()
    {
        var visit = new NavigationVisit(7, Sample());
        NavigationPage SampleInput(bool down, NavigationPage target = NavigationPage.Character, float width = 1920, bool confirmed = true,
            UiInputDevice device = UiInputDevice.KeyboardMouse) =>
            visit.Input(target, down, false, PadButtons.None, device, width, 1080, 1, NavigationPage.None, confirmed, false);
        Assert.Equal(NavigationPage.None, SampleInput(true));
        Assert.Equal(NavigationPage.None, SampleInput(false));
        SampleInput(true);
        Assert.Equal(NavigationPage.None, SampleInput(false, NavigationPage.Skills));
        SampleInput(true);
        Assert.Equal(NavigationPage.None, SampleInput(false, width: 1280));
        SampleInput(false);
        SampleInput(true);
        Assert.Equal(NavigationPage.None, SampleInput(false, device: UiInputDevice.Gamepad));
        SampleInput(false);
        SampleInput(true);
        Assert.Equal(NavigationPage.None, SampleInput(false, confirmed: false));
        SampleInput(false);
        SampleInput(true);
        Assert.Equal(NavigationPage.Character, SampleInput(false));
        Assert.Equal(NavigationPage.Skills, visit.Input(NavigationPage.None, false, false, PadButtons.RB, UiInputDevice.Gamepad,
            1920, 1080, 1, NavigationPage.Skills, true, false));
        Assert.True(visit.WaitingForSheet(120, true));
        Assert.True(visit.WaitingForSheet(2119, true));
        Assert.False(visit.WaitingForSheet(2120, true));
        Assert.False(visit.WaitingForSheet(2121, false));
        Assert.True(visit.WaitingForSheet(2122, true));
        Assert.True(visit.TryQueue());
        Assert.False(visit.TryQueue());
    }
}
