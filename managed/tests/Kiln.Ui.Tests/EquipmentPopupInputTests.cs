// SPDX-License-Identifier: MIT
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln.FakeUi;
using Xunit;


namespace Kiln.EquipmentOverlayTests;

public sealed unsafe partial class EquipmentOverlayIntegrationTests
{
    // Use the real Keys slots, key dispatcher, observer and overlay. The sibling
    // binding represents a separate action on the unmodified function key.
    private KeyBinding ConfigureBothDevices()
    {
        FakeUiTable.Table->Base.Base.Base.SubscribeUiTick = &Subscribe;
        var binding = Assert.IsType<KeyBinding>(KeyBindings.Find(EquipmentLauncher.Id));
        var keyboard = KeyChord.Parse("Shift+F8");
        var slots = KeyBindings.DefineSlots(keyboard, new Dictionary<string, string> { ["controller"] = "Pad:LS+Y" });
        binding.Keys = new(keyboard, KeyChord.Parse("Pad:LS+Y")) { Items = Array.AsReadOnly(slots) };
        return binding;
    }

    private static UiNative.Key Down(KeyChord key) =>
        new() { Vk = key.VirtualKey, Mods = (uint)key.Mods, Down = 1 };

    [Theory]
    [InlineData(false, HudScreen.Character)]
    [InlineData(true, HudScreen.Backpack)]
    [InlineData(false, HudScreen.PlayerCrafting)]
    [InlineData(true, HudScreen.SkillTree)]
    [InlineData(false, HudScreen.Journal)]
    [InlineData(true, HudScreen.Map)]
    [InlineData(false, HudScreen.Social)]
    public void TooltipAllowsOnlyTheAssignedChordAndNeverRepeats(bool pad, HudScreen origin)
    {
        Functional();
        var binding = ConfigureBothDevices();
        int siblingPresses = 0;
        using var sibling = KeyBindings.Register("fixture.take", "F8", () => siblingPresses++);
        sibling.WhileCapturing = true; // A menu binding may also opt into captured input.
        var groups = KeysModel.Build(new[] { binding, sibling }, KeyBindings.MenuKey, "Kiln", "Menu");
        Assert.Empty(KeysModel.Clashes(groups));
        _menu = _menu with { Tab = origin };
        _screen = _screen with { Hud = HudScreen.Backpack, Kind = ScreenKind.Inventory };
        _popup = UiNative.PopupTooltip;
        _pad = pad;
        Tick();
        Draw();
        Assert.Contains(pad ? "LS+Y" : "Shift+F8", FakeUiTable.Texts);

        var input = Down(binding.Keys.On(pad));
        Assert.True(UiEngine.Key(input, 1));
        Assert.True(UiEngine.Key(input with { Repeat = 1 }, 1));
        _popupRects = 1; // First measured rectangle arrived between the key and the paint.
        Draw(visible: false);
        Assert.True(EquipmentOverlayVisit.Active && binding.IsDown);
        Frame(buttons: pad ? WidgetsNative.PadLStick | WidgetsNative.PadY : 0);
        Assert.False(EquipmentOverlayVisit.Armed);
        UiEngine.Key(input with { Down = 0, Captured = 1 }, 1);
        Assert.False(binding.IsDown);
        Ready();
        Assert.Equal(0, siblingPresses);
        Assert.False(_ui.KeyPressed(sibling));
        var bare = Down(sibling.KeyboardKey);
        UiEngine.Key(bare with { Captured = 1 });
        UiEngine.Key(bare with { Captured = 1, Down = 0 });
        Assert.Equal(0, siblingPresses);
        Assert.False(_ui.KeyPressed(sibling));
        BackToMenu();
        Assert.True(UiEngine.Key(bare));
        UiEngine.Key(bare with { Down = 0 });
        Assert.Equal(1, siblingPresses); // Positive controls after releasing capture.
        Assert.True(_ui.KeyPressed(sibling));
        Assert.False(_ui.KeyPressed(sibling));
        Assert.Equal(_before + 1, EquipmentOverlay.RecognitionCount);
        NoTransaction();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InspectorAndUseTimeChecksAgreeOnOverlappingAssignments(bool pad)
    {
        Functional();
        var binding = ConfigureBothDevices();
        using var conflict = KeyBindings.Register("fixture.other", pad ? "Pad:LS+Y" : "F8", null);
        conflict.AnyModifiers = !pad;
        var groups = KeysModel.Build(new[] { binding, conflict }, KeyBindings.MenuKey, "Kiln", "Menu");
        var clashes = KeysModel.Clashes(groups);
        var key = binding.Keys.On(pad);
        Assert.Contains(clashes[key], a => a.Id == conflict.Id);
        Assert.Contains(clashes[key], a => a.Id == binding.Id);
        Assert.False(EquipmentLauncher.CanSignal(binding, key, 0));
        Assert.True(EquipmentLauncher.CanSignal(binding, binding.Keys.On(!pad), 0));
        conflict.Enabled = false;
        Assert.True(EquipmentLauncher.CanSignal(binding, key, 0));
        NoTransaction();
    }

    private int _popupSkew;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OffsetPopup(UiNative.Popups* p)
    {
        p->Available = 1;
        p->Flags = UiNative.PopupTooltip;
        p->Count = 1;
        p->Frame = (ulong)((long)_fake._screen.Frame + _fake._popupSkew);
        return UiNative.Ok;
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("old")]
    [InlineData("future")]
    [InlineData("panel")]
    [InlineData("mixed")]
    [InlineData("unknown")]
    [InlineData("error")]
    [InlineData("unrecognized")]
    [InlineData("unflagged rectangle")]
    [InlineData("overflow")]
    [InlineData("dialog")]
    [InlineData("typing")]
    public void NonPassiveOrInconsistentPopupBlocksPointerAndBothShortcuts(string reason)
    {
        Functional();
        var binding = ConfigureBothDevices();
        _hovered = true;
        _popup = UiNative.PopupTooltip;
        Tick();
        Draw();
        Draw(1);
        switch (reason)
        {
            case "missing": UiNative.PopupsOverride = &UnavailablePopup; break;
            case "old":
            case "future":
                _popupSkew = reason == "old" ? -1 : 1;
                UiNative.PopupsOverride = &OffsetPopup;
                break;
            case "panel": _popup = UiNative.PopupPanel; break;
            case "mixed": _popup |= UiNative.PopupPanel; break;
            case "unknown": _popup |= UiNative.PopupUnknown; break;
            case "error": _popup |= UiNative.PopupError; break;
            case "unrecognized": _popup |= 1u << 30; break;
            case "unflagged rectangle": _popup = 0; _popupRects = 1; break;
            case "overflow": _popupRects = UiNative.PopupsMax + 1; break;
            case "dialog": _screen = _screen with { PopupOpen = true }; break;
            case "typing": _typing = true; break;
        }
        foreach (bool pad in new[] { false, true })
        {
            var key = Down(binding.Keys.On(pad));
            Assert.False(UiEngine.Key(key, 1));
            Assert.False(binding.IsDown);
            UiEngine.Key(key with { Down = 0 }, 1);
        }
        Draw(visible: false);
        UiNative.PopupsOverride = &Popups;
        _popup = _popupRects = 0;
        _screen = _screen with { PopupOpen = false };
        _typing = false;
        Tick();
        Draw();
        Assert.Equal(_before, EquipmentOverlay.RecognitionCount);
        NoTransaction();
        CollapsedAfterDecline();
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int UnavailablePopup(UiNative.Popups* p) => UiNative.Ok; // Available = 0

    private void CollapsedAfterDecline()
    {
        Assert.False(EquipmentManager.Capturing || EquipmentOverlayVisit.Active);
        Assert.Empty(UiEngine.OpenScreens());
        Assert.Equal(_listeners, KeyInput.Count);
        Assert.Equal(0u, UiEngine.CaptureWanted());
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(1)]
    public void AdjacentTooltipFrameDisarmsAnInFlightDrag(int delta)
    {
        Functional();
        OpenFunctional(HudScreen.Backpack);
        var layout = ProbeLayout();
        PointAt(layout.Cell(true, 0));
        Frame(1);
        PointAt(layout.Cell(false, 0));
        _popupSkew = delta;
        UiNative.PopupsOverride = &OffsetPopup;
        Frame();
        Assert.True(EquipmentOverlayVisit.Active);
        Assert.False(EquipmentOverlayVisit.Armed);
        Assert.True(_opaqueBackground && _opaqueWindow);
        _popupSkew = 0;
        Ready();
        NoTransaction();
        BackToMenu();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TooltipChangeDuringSubmissionNeverRetargetsOrReplaysThePick(bool pad)
    {
        Functional();
        Publish(_sheet with { Seq = _sheet.Seq + 1, Pack = [_sheet.Pack[0], _sheet.Pack[0]] });
        OpenFunctional(HudScreen.Backpack);
        var layout = ProbeLayout();
        Click(layout.Cell(true, 1), 2);
        Pending(1, 1);
        _pad = pad;
        for (int i = 0; i < 12; ++i)
        {
            _popup = i % 3 == 0 ? 0 : UiNative.PopupTooltip;
            _popupRects = i % 3 == 2 ? 1u : 0u;
            if (pad) Frame(buttons: WidgetsNative.PadA);
            else Frame(key: UiKey.Enter);
            Frame();
            Assert.True(_opaqueBackground && _opaqueWindow);
            Assert.True(_gate.Pending(_sheet));
            Assert.Equal(new EquipmentPick(_sheet.View, _sheet.Seq, 0, 1), Assert.Single(_picks));
        }
        Publish(_sheet with { Seq = _sheet.Seq + 1, Result = ItemsStatus.Refused });
        Ready();
        Assert.False(_gate.Pending(_sheet));
        Assert.True(_sheet.Slots[0].Item.IsNone);
        Assert.Equal(2, _sheet.Pack.Length);
        Assert.Single(_picks);
        BackToMenu();
    }

    [Fact]
    public void ControllerReconnectWithConfirmHeldRequiresANewPress()
    {
        Functional();
        OpenFunctional(HudScreen.Character);
        Frame(key: UiKey.Tab);
        _popup = UiNative.PopupTooltip;
        _pad = true;
        Ready();
        for (int i = 0; i < 8; ++i)
        {
            _pad = false; // The device and connection bits both fall.
            Frame();
            _pad = true;
            Frame(buttons: WidgetsNative.PadA);
            Frame(buttons: WidgetsNative.PadA);
            Assert.False(EquipmentOverlayVisit.Armed);
            Assert.True(_opaqueBackground && _opaqueWindow);
        }
        Ready();
        NoTransaction();
        Frame(buttons: WidgetsNative.PadA);
        Pending(1, 0);
    }
}
