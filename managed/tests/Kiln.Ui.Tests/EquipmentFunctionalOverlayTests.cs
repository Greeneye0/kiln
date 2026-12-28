// SPDX-License-Identifier: MIT
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln.FakeUi;
using Xunit;


namespace Kiln.EquipmentOverlayTests;

// Exercise the rendered functional screen, including admission, hit testing,
// visit ownership, remote eligibility, mirror publication and return to menu.
// Only the native publications, route endpoint and remote peer are simulated.
public sealed unsafe partial class EquipmentOverlayIntegrationTests
{
    private EquipmentMoves.Gate _gate = null!;
    private readonly List<string> _moves = [];
    private bool _statusLost;
    private int _listeners;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FunctionalStatus(UiNative.Status* status)
    {
        if (status->Size < (uint)sizeof(UiNative.Status)) return 1;
        *status = default;
        status->Size = (uint)sizeof(UiNative.Status);
        status->Capturing = _fake._statusLost ? (byte)0 : (byte)_fake._currentCapture;
        return UiNative.Ok;
    }

    private void Functional()
    {
        _listeners = KeyInput.Count;
        ref var table = ref FakeUiTable.Table->Base.Base.Base;
        table.Status = &FunctionalStatus;
        table.SubscribeKey = &SubscribeProbeKey;
        _manager.OverlaySession = () => new(ClientState.Remote, _menu.World, 0, new(1));
        _gate = new(() => _manager.OverlaySession(), static () => Environment.TickCount64,
            static (_, _, _, _) => throw new InvalidOperationException("Unexpected local transaction"),
            (_, message) => _moves.Add(message));
        PlayerStorageMirror.SheetChanged += _gate.Refresh;
        _manager.Render = (body, ui, sheet, pad, active, canAct) =>
        {
            body.MoveStatus = _gate.Status;
            body.SubmitMove = _gate.Submit;
            body.Draw(ui, sheet, pad, active, canAct);
        };
    }

    private void Frame(uint mouse = 0, uint buttons = 0, UiKey? key = null, bool capture = true, int width = 1920)
    {
        _padHeld = buttons;
        if (key is { } k) FakeUiTable.Pressed.Add(k);
        try { PaintScreen(mouse, capture, width, 1080); }
        finally { FakeUiTable.Pressed.Clear(); }
    }

    private void Ready()
    {
        Frame();
        Frame();
        Assert.True(EquipmentOverlayVisit.Active && EquipmentOverlayVisit.Armed);
        Assert.True(_opaqueBackground && _opaqueWindow);
        Assert.Equal(1u, UiEngine.CaptureWanted());
        Assert.Equal(1u, _currentCapture);
        Assert.Equal(_listeners + 1, KeyInput.Count);
        Assert.DoesNotContain(FakeUiTable.Texts, value => value.Contains("Test input", StringComparison.OrdinalIgnoreCase));
    }

    private void BeginFunctional(HudScreen tab)
    {
        int count = _picks.Count;
        _menu = _menu with { Tab = tab, Generation = _menu.Generation + 1 };
        // A shared Backpack HUD can still host the selected Character tab.
        _screen = _screen with { Hud = HudScreen.Backpack, Kind = ScreenKind.Inventory };
        (_x, _y) = (1700, 55);
        _hovered = true;
        _pad = false;
        _padHeld = 0;
        Tick();
        Draw();
        Draw(1);
        Draw(visible: false);
        Assert.True(EquipmentOverlayVisit.Owns(Assert.Single(UiEngine.OpenScreens())));
        Assert.False(EquipmentOverlayVisit.Armed);
        Assert.False(EquipmentOverlay.Signal(false));
        Assert.False(EquipmentOverlay.Signal(true));
        Frame(capture: false);
        Assert.False(EquipmentOverlayVisit.Armed);
        Assert.Equal(count, _picks.Count);
        Assert.Contains(_backend.Logs, line => line.Contains($"opened from {tab} via pointer"));
    }

    private void OpenFunctional(HudScreen tab)
    {
        int count = _picks.Count;
        BeginFunctional(tab);
        Ready();
        Assert.Equal(count, _picks.Count);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int RejectObserver(ulong owner, delegate* unmanaged[Cdecl]<UiNative.Key*, void*, byte> fn,
        void* user, ulong* handle) => 1;

    [Fact]
    public void RefusedKeyboardObservationCannotArmOrRetainCapture()
    {
        Functional();
        var switched = EnableSwitching();
        FakeUiTable.Table->Base.Base.Base.SubscribeKey = &RejectObserver;
        BeginFunctional(HudScreen.Character);
        Frame(key: UiKey.Enter);
        Collapsed();
        Assert.Empty(switched);
        NoTransaction();
        FakeUiTable.Table->Base.Base.Base.SubscribeKey = &SubscribeProbeKey;
        OpenFunctional(HudScreen.Character);
        BackToMenu();
        NoTransaction();
    }

    private void Collapsed()
    {
        Assert.False(EquipmentManager.Capturing);
        Assert.False(EquipmentOverlayVisit.Active || EquipmentOverlayVisit.Armed);
        Assert.Equal(0u, UiEngine.CaptureWanted());
        Assert.Equal(0u, _currentCapture);
        Assert.Equal(_listeners, KeyInput.Count);
        Assert.Empty(UiEngine.OpenScreens());
        Assert.False(EquipmentOverlay.Signal(false));
    }

    [Fact]
    public void CaptureStatusLostInTheMiddleOfADragCannotReplayTheRelease()
    {
        Functional();
        OpenFunctional(HudScreen.Backpack);
        var layout = ProbeLayout();
        PointAt(layout.Cell(true, 0));
        Frame(1);
        _statusLost = true;
        Frame(1);
        Assert.False(EquipmentOverlayVisit.Armed);
        _statusLost = false;
        PointAt(layout.Cell(false, 0));
        Frame(1);
        Frame();
        Ready();
        Assert.Empty(_picks);
        Drag(layout.Cell(true, 0), layout.Cell(false, 0));
        Pending(1, 0);
    }

    [Fact]
    public void LongMinimizeRetainsTheVisitAndResumesOnlyOnNeutral()
    {
        Functional();
        OpenFunctional(HudScreen.Character);
        _manager.FocusLost();
        var flags = System.Reflection.BindingFlags.NonPublic;
        var type = typeof(EquipmentOverlayVisit);
        var visit = type.GetField("_current", flags | System.Reflection.BindingFlags.Static)!.GetValue(null);
        type.GetField("_drawn", flags | System.Reflection.BindingFlags.Instance)!.SetValue(
            visit, Environment.TickCount64 - 10000);
        Tick();
        Assert.True(EquipmentOverlayVisit.Active);
        Frame(1);
        Assert.False(EquipmentOverlayVisit.Armed);
        Ready();
        Assert.Empty(_picks);
        BackToMenu();
    }

    [Fact]
    public void AButtonThatNeverComesUpCannotKeepTheInputFromTheGame()
    {
        Functional();
        OpenFunctional(HudScreen.Character);
        _pad = true;
        Ready();
        EquipmentOverlayVisit.Back("test");
        Frame(buttons: WidgetsNative.PadA);
        Assert.True(EquipmentOverlayVisit.Active);
        var type = typeof(EquipmentOverlayVisit);
        var visit = type.GetField("_current", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetValue(null);
        type.GetField("_closing", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .SetValue(visit, Environment.TickCount64 - 2000);
        Frame(buttons: WidgetsNative.PadA);
        Collapsed();
        NoTransaction();
    }

    private void BackToMenu()
    {
        var origin = _menu;
        Assert.True(UiEngine.Key(new UiNative.Key { Vk = _pad ? PadKeys.B : 0x1bu, Down = 1, Captured = 1 }, 1));
        Assert.False(EquipmentOverlayVisit.Armed);
        Frame(buttons: _pad ? WidgetsNative.PadB : 0, key: _pad ? UiKey.GamepadB : UiKey.Escape);
        Assert.True(EquipmentOverlayVisit.Active);
        Assert.Equal(1u, _currentCapture);
        Frame();
        Collapsed();
        UiKeyDispatch.Drain();
        Tick();
        Assert.True(EquipmentOverlayHost.TryRead(out var live));
        Assert.Equal(origin.Tab, live.Tab);
        Assert.Equal(origin.Generation, live.Generation);
        Assert.Empty(_posted);
        Assert.Empty(_routes);
    }

    private void Publish(EquipmentSheet next)
    {
        _sheet = next;
        PlayerStorageMirror.ReceiveSheet(next);
        Assert.Same(next, PlayerStorageMirror.Sheet);
    }

    private void Click(UiRect target, uint mouse)
    {
        PointAt(target);
        Frame(mouse);
        Frame();
    }

    private void Drag(UiRect source, UiRect target)
    {
        PointAt(source);
        Frame(1);
        PointAt(target);
        Frame(1);
        Frame();
    }

    private void Pending(int count, int choice, int slot = 0)
    {
        Assert.Equal(count, _picks.Count);
        Assert.Equal(new EquipmentPick(_sheet.View, _sheet.Seq, slot, choice), _picks[^1]);
        Assert.Same(_sheet, PlayerStorageMirror.Sheet);
        Assert.True(_gate.Pending(_sheet));
        Assert.False(_gate.Status(_sheet).Enabled);
        Assert.Contains(FakeUiTable.Texts, text => text.Contains("Waiting for the server"));
    }

    [Fact]
    public void EveryLanternVariantUsesItsOwnChoiceAndOccupiedSlotsNeverAutoSwap()
    {
        Functional();
        // Eight synthetic choices with distinct labels and identities.
        string[] labels = ["Tin Lantern", "Wrought Iron Lantern", "Painted Glass Lantern",
            "Oak Lantern", "Maple Lantern", "Cobalt Lantern", "Ranger's Lantern", "Miner's Lantern"];
        var render = _manager.Render;
        _manager.Render = (body, ui, sheet, pad, active, canAct) =>
        {
            body.Name = id => labels[id.Value - 1];
            render(body, ui, sheet, pad, active, canAct);
        };
        var choices = labels.Select((_, i) => new EquipmentChoice(new((uint)i + 1), 1, 0, 1)).ToArray();
        for (int i = 0; i < choices.Length; ++i)
        {
            Publish(_sheet with
            {
                Seq = _sheet.Seq + 1, Pack = choices, Result = ItemsStatus.Done,
                Slots = [new("fixture-light:lantern", "Lantern", "Accessories", new(9), default, 0, 0)]
            });
            OpenFunctional(i % 2 == 0 ? HudScreen.Character : HudScreen.Backpack);
            Click(ProbeLayout().Cell(true, i), 1);
            Assert.Contains(labels[i], FakeUiTable.Texts);
            Frame(key: UiKey.Enter);
            Pending(2 * i + 1, i);
            Publish(_sheet with
            {
                Seq = _sheet.Seq + 1, Pack = choices.Where((_, j) => j != i).ToArray(),
                Slots = [new("fixture-light:lantern", "Lantern", "Accessories", new(9), choices[i].Item, 1, 0)]
            });
            Ready();
            Assert.Contains("EQUIPPED", FakeUiTable.Texts);
            Assert.Contains(labels[i], FakeUiTable.Texts);
            Click(ProbeLayout().Cell(true, 0), 2);
            Assert.Contains("SLOT OCCUPIED", FakeUiTable.Texts);
            Assert.Equal(2 * i + 1, _picks.Count);
            _pad = true;
            Ready();
            Frame(buttons: WidgetsNative.PadY, key: UiKey.GamepadY);
            Frame();
            Frame(buttons: WidgetsNative.PadA);
            Pending(2 * i + 2, -1);
            Publish(_sheet with { Seq = _sheet.Seq + 1, Result = ItemsStatus.NoRoom });
            Ready();
            Assert.Contains(FakeUiTable.Texts, s => s.Contains("No room"));
            Assert.Contains(labels[i], FakeUiTable.Texts);
            Assert.Equal(choices[i].Item, _sheet.Slots[0].Item);
            BackToMenu();
        }
        Assert.Equal(16, _picks.Count);
    }

    [Fact]
    public void AlternatingNativeVisitsSubmitOnePickAndReconcileAfterClose()
    {
        Functional();
        var empty = _sheet;
        var occupied = _sheet with
        {
            Slots = [new("test:ring", "Ring", "Accessories", new(11), new(42), 1, 1)],
            Pack = []
        };
        const int visits = 128;
        for (int i = 0; i < visits; ++i)
        {
            bool equip = i % 2 == 0;
            OpenFunctional(equip ? HudScreen.Character : HudScreen.Backpack);
            var layout = ProbeLayout();
            var pack = layout.Cell(true, 0);
            var slot = layout.Cell(false, 0);
            switch (i / 2 % 4)
            {
                case 0: Click(equip ? pack : slot, 2); break;
                case 1: Drag(equip ? pack : slot, equip ? slot : pack); break;
                case 2:
                    if (equip) Click(pack, 1);
                    Click(layout.Action, 1);
                    break;
                case 3:
                    if (equip) Frame(key: UiKey.Tab);
                    Frame(key: UiKey.Enter);
                    break;
            }
            Pending(i + 1, equip ? 0 : -1);
            Frame();
            Frame(key: UiKey.Enter);
            Click(equip ? pack : slot, 2);
            Pending(i + 1, equip ? 0 : -1);
            BackToMenu();
            var old = _sheet;
            PlayerStorageMirror.ReceiveSheet(old with { Result = ItemsStatus.Refused });
            Assert.Same(old, PlayerStorageMirror.Sheet);
            Assert.True(_gate.Pending(old));
            Publish((equip ? occupied : empty) with { Seq = old.Seq + 1 });
            Assert.Equal((i + 1) * 2, _moves.Count); // closed mirror notification already reconciled
            Assert.False(_gate.Pending(_sheet));
            Assert.True(_gate.Status(_sheet).Enabled);
            PlayerStorageMirror.ReceiveSheet(old);
            Assert.Same(_sheet, PlayerStorageMirror.Sheet);
            Assert.Equal(i + 1, _picks.Count);
            Assert.Equal(_before + i + 1, EquipmentOverlay.RecognitionCount);
        }
    }

    [Theory]
    [InlineData("Shift+F8")]
    [InlineData("Pad:LS+Y")]
    public void HeldLauncherAndConfirmNeverRepeatAcrossReopenAndRefusal(string chord)
    {
        Functional();
        var binding = Assert.IsType<KeyBinding>(KeyBindings.Find(EquipmentLauncher.Id));
        var key = KeyChord.Parse(chord);
        _pad = key.IsPad;
        if (_pad) FakeUiTable.Table->Base.Base.Base.SubscribeUiTick = &Subscribe;
        binding.Keys = KeySlots.Of(key) with { Items = Array.AsReadOnly(KeyBindings.DefineSlots(key, null)) };
        var input = new UiNative.Key { Vk = key.VirtualKey, Mods = (uint)key.Mods, Down = 1 };
        Tick();
        Draw();
        Assert.True(UiEngine.Key(input, 1));
        Draw(visible: false);
        Assert.True(binding.IsDown);
        for (int i = 0; i < 16; i++)
            Frame(buttons: _pad ? WidgetsNative.PadLStick | WidgetsNative.PadY : 0, key: UiKey.Enter);
        Assert.True(EquipmentOverlayVisit.Active);
        Assert.False(EquipmentOverlayVisit.Armed);
        Assert.Empty(_picks);
        UiEngine.Key(input with { Down = 0, Captured = 1 }, 1);
        Assert.False(binding.IsDown);
        Ready();
        Frame(buttons: _pad ? WidgetsNative.PadY : 0, key: _pad ? UiKey.GamepadY : UiKey.Tab);
        Frame();
        if (_pad)
            for (int i = 0; i < 32; ++i) Frame(buttons: WidgetsNative.PadA);
        else Frame(key: UiKey.Enter);
        Pending(1, 0);
        BackToMenu();
        Assert.True(_gate.Pending(_sheet));
        OpenFunctional(HudScreen.Backpack);
        Frame(key: UiKey.Tab);
        Frame(key: UiKey.Enter);
        Pending(1, 0);
        Publish(_sheet with { Seq = _sheet.Seq + 1, Result = ItemsStatus.Refused });
        Ready();
        Assert.Contains(FakeUiTable.Texts, text => text.Contains("refused"));
        Assert.Single(_picks);
        Assert.False(_gate.Pending(_sheet));
        Assert.True(_sheet.Slots[0].Item.IsNone);
        Assert.Single(_sheet.Pack);
        BackToMenu();
        Assert.Single(_picks);
    }

    [Fact]
    public void DeviceChangesDiscardConfirmAndKeepDuplicateChoiceBoundToItsOriginalIndex()
    {
        Functional();
        Publish(_sheet with
        {
            Seq = _sheet.Seq + 1,
            Slots = [_sheet.Slots[0], new("other:light", "Light", "Lights", new(12), default, 0, 0)],
            Pack = [_sheet.Pack[0], new(new(77), 1, 4, 2), new(new(77), 1, 4, 2)]
        });
        OpenFunctional(HudScreen.Backpack);
        Frame(key: UiKey.Tab); // a carried A would now equip into the first slot
        for (int i = 0; i < 32; ++i)
        {
            _pad = true;
            Frame(buttons: WidgetsNative.PadA);
            Frame(buttons: WidgetsNative.PadA);
            _pad = false;
            Frame(key: UiKey.Enter);
            Frame();
        }
        Assert.Empty(_picks);
        _pad = true;
        Ready();
        Frame(buttons: WidgetsNative.PadRT, key: UiKey.GamepadRT);
        Frame();
        Frame(buttons: WidgetsNative.PadY, key: UiKey.GamepadY);
        Frame();
        Frame(buttons: WidgetsNative.PadRight, key: UiKey.GamepadDpadRight);
        Frame();
        Frame(buttons: WidgetsNative.PadA);
        Pending(1, 2, 1);
        Publish(_sheet with { Seq = _sheet.Seq + 1, Result = ItemsStatus.SlotChanged });
        for (int i = 0; i < 32; ++i) Frame(buttons: WidgetsNative.PadA);
        Assert.False(EquipmentOverlayVisit.Armed);
        Ready();
        Assert.Contains(FakeUiTable.Texts, s => s.Contains("backpack changed"));
        Assert.Single(_picks);
        BackToMenu();
    }

    [Theory]
    [InlineData("focus")]
    [InlineData("between frames")]
    [InlineData("resize")]
    [InlineData("refresh")]
    [InlineData("device")]
    [InlineData("outside")]
    [InlineData("status")]
    public void InterruptedDragRequiresANewPressAndCannotReuseAnOldChoice(string reason)
    {
        Functional();
        OpenFunctional(HudScreen.Character);
        var layout = ProbeLayout();
        PointAt(layout.Cell(true, 0));
        Frame(1);
        PointAt(layout.Cell(false, 0));
        switch (reason)
        {
            case "focus":
                _focused = false;
                _manager.FocusLost();
                Frame(1);
                _focused = true;
                Frame(1);
                Assert.False(EquipmentOverlayVisit.Armed);
                break;
            case "between frames": _manager.FocusLost(); break;
            case "resize": Frame(1, width: 1600); break;
            case "refresh": Publish(_sheet with { Seq = _sheet.Seq + 1 }); break;
            case "device":
                _pad = true;
                Frame(1, WidgetsNative.PadA);
                _pad = false;
                break;
            case "outside": (_x, _y) = (0, 0); break;
            case "status": _statusLost = true; break; // native capture revoked before the render flag caught up
        }
        Frame();
        _statusLost = false;
        Ready();
        Assert.Empty(_picks);
        Drag(layout.Cell(true, 0), layout.Cell(false, 0));
        Pending(1, 0);
    }

    [Theory]
    [InlineData("capture")]
    [InlineData("back")]
    [InlineData("world")]
    [InlineData("player")]
    [InlineData("disconnect")]
    [InlineData("generation")]
    [InlineData("selected tab")]
    [InlineData("registration lost")]
    [InlineData("popup")]
    [InlineData("typing")]
    [InlineData("shutdown")]
    public void RevocationDuringHeldDragReleasesCaptureWithoutARequest(string reason)
    {
        Functional();
        OpenFunctional(HudScreen.Backpack);
        var layout = ProbeLayout();
        PointAt(layout.Cell(true, 0));
        Frame(1);
        PointAt(layout.Cell(false, 0));
        switch (reason)
        {
            case "capture": Frame(1, capture: false); break;
            case "back":
                Frame(1, key: UiKey.Escape);
                Frame(1);
                Assert.True(EquipmentOverlayVisit.Active && !EquipmentOverlayVisit.Armed);
                Assert.Equal(1u, _currentCapture);
                break;
            case "world": _menu = _menu with { World = _menu.World + 1 }; break;
            case "player": _manager.OverlaySession = () => new(ClientState.Remote, _menu.World, 0, new(2)); break;
            case "disconnect": _manager.OverlaySession = static () => default; break;
            case "generation": _menu = _menu with { Generation = _menu.Generation + 1 }; break;
            case "selected tab": _menu = _menu with { Tab = HudScreen.Character }; break;
            case "registration lost": Publish(_sheet with { Seq = _sheet.Seq + 1, Slots = [], Pack = [] }); break;
            case "popup": _popup = UiNative.PopupPanel; break;
            case "typing": _typing = true; break;
            case "shutdown": EquipmentOverlayHost.Shutdown(); break;
        }
        Frame();
        Frame();
        UiKeyDispatch.Drain();
        Collapsed();
        NoTransaction();
        Assert.False(_gate.Pending(_sheet));
    }

    [Fact]
    public void MissingPointerOrPeerCannotLeaveAUsableLauncherBehind()
    {
        Functional();
        var peer = _manager.OverlaySession;
        for (int i = 0; i < 32; ++i)
        {
            Tick();
            Draw();
            Assert.True(EquipmentOverlay.Signal(false));
            if (i % 2 == 0) _drag->PointerFn = null;
            else _manager.OverlaySession = static () => default;
            Draw(visible: false);
            Collapsed();
            _drag->PointerFn = &Pointer;
            _manager.OverlaySession = peer;
            Tick();
            Draw();
            Assert.False(EquipmentOverlayVisit.Active);
        }
        Assert.Equal(_before, EquipmentOverlay.RecognitionCount);
        NoTransaction();
    }

    private List<NavigationPage> EnableSwitching(bool accept = true)
    {
        var switched = new List<NavigationPage>();
        EquipmentOverlayHost.Shutdown();
        EquipmentOverlayHost.Install(() => _menu, route: (page, expected, dispatch) =>
        {
            if (expected != _menu) return false;
            if (!dispatch) return true;
            switched.Add(page);
            return accept;
        });
        return switched;
    }

    [Fact]
    public void OriginalTabCollapsesAndSixOtherRoutesDispatchOnlyOneSessionBoundSwitch()
    {
        Functional();
        var switched = EnableSwitching();
        foreach (var page in new[] { NavigationPage.Character, NavigationPage.Backpack, NavigationPage.World,
                     NavigationPage.Journal, NavigationPage.Crafting, NavigationPage.Skills })
        {
            var shortcut = NavigationHeader.Shortcuts[(int)page - 1];
            OpenFunctional(page == NavigationPage.Character ? HudScreen.Backpack : HudScreen.Character);
            Frame(key: shortcut);
            var commit = Assert.Single(_posted);
            _posted.Clear();
            Assert.Empty(switched);
            Assert.True(EquipmentOverlayVisit.Active);
            commit();
            commit();
            Assert.Equal(page, Assert.Single(switched));
            switched.Clear();
            Collapsed();
            NoTransaction();
        }
        OpenFunctional(HudScreen.Character);
        Frame(key: NavigationHeader.Shortcuts[(int)NavigationPage.Character - 1]);
        Collapsed();
        Assert.Empty(switched);
        NoTransaction();
    }

    [Theory]
    [InlineData("refused")]
    [InlineData("focus")]
    [InlineData("sheet")]
    [InlineData("back")]
    public void HeldBumperWaitsForReleaseAndCancelledOrRefusedHandoffNeverFallsBackToOpen(string reason)
    {
        Functional();
        var switched = EnableSwitching(accept: false);
        OpenFunctional(HudScreen.Backpack);
        _pad = true;
        Ready();
        Frame(buttons: WidgetsNative.PadRB, key: UiKey.GamepadRB);
        Frame(buttons: WidgetsNative.PadRB);
        Assert.Empty(_posted);
        Frame();
        var commit = Assert.Single(_posted);
        _posted.Clear();
        switch (reason)
        {
            case "focus": _manager.FocusLost(); break;
            case "sheet": Publish(_sheet with { Seq = _sheet.Seq + 1 }); break;
            case "back": Frame(buttons: WidgetsNative.PadB, key: UiKey.GamepadB); break;
        }
        commit();
        commit();
        Frame();
        if (reason == "refused") Assert.Equal(NavigationPage.Skills, Assert.Single(switched));
        else Assert.Empty(switched);
        if (EquipmentOverlayVisit.Active) BackToMenu();
        Collapsed();
        NoTransaction();
    }
}
