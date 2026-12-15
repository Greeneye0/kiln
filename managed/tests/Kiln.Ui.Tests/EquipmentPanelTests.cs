// SPDX-License-Identifier: MIT
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln;
using Kiln.FakeUi;
using Xunit;

namespace UiInventoryTestSuite;

public sealed class EquipmentPanelTests
{
    private static EquipmentSheet Accessories(uint view = 8, uint seq = 12) => new(view, seq,
        [new("test:light", "Lantern", "Accessories", new(11), default, 0, 0)],
        [new(new(12), 1, 0, 1)], ItemsStatus.Done);

    private sealed class Panel : IStorageMirrorLink, IDisposable
    {
        private readonly Func<ulong, bool, ulong>? _reader = EquipmentPanel.CharacterTab;
        private readonly Action? _changed = PlayerStorageMirror.SheetChanged;
        internal ulong Tab = 7;
        internal GameScreen Screen = GameScreen.None with { State = GameUiState.Play, Hud = HudScreen.Character, Frame = 41 };
        internal readonly List<EquipmentPick> Picks = [];

        public Panel()
        {
            PlayerStorageMirror.ResetForTests();
            PlayerStorageMirror.UseLinkForTests(this);
            PlayerStorageMirror.SheetChanged = EquipmentPanel.SheetChanged;
            EquipmentPanel.CharacterTab = (_, _) => Tab;
            PlayerStorageMirror.ReceiveSheet(Accessories());
        }

        internal EquipmentPanel.Visit Focus()
        {
            EquipmentPanel.Tick(Screen);
            var visit = Assert.IsType<EquipmentPanel.Visit>(EquipmentPanel.Current);
            Assert.True(EquipmentPanel.Ready(visit, Screen, true));
            visit.Input(PadButtons.None, false);
            visit.Input(PadButtons.RightStick, false);
            Assert.Equal(2, visit.FocusFrames);
            Assert.Equal(1u, EquipmentPanel.Capture);
            return visit;
        }

        public bool Hosting => false;
        public EntityId LocalPlayer => default;
        public IReadOnlyList<StorageMirrorViewer> Viewers() => [];
        public bool CanSend(EntityId player) => false;
        public bool Send(EntityId player, StorageMirrorUpdate update) => false;
        public bool SendPick(StorageAmmoPick pick) => false;
        public bool SendEquipmentPick(EquipmentPick pick) { Picks.Add(pick); return true; }

        public void Dispose()
        {
            EquipmentPanel.Tick(GameScreen.None);
            EquipmentPanel.CharacterTab = _reader;
            PlayerStorageMirror.SheetChanged = _changed;
            PlayerStorageMirror.ResetForTests();
        }
    }

    private static void Closed()
    {
        Assert.Null(EquipmentPanel.Current);
        Assert.Equal(0u, EquipmentPanel.Demand); // also the panel's contribution to hover
        Assert.Equal(0u, EquipmentPanel.Capture);
    }

    [Theory]
    [InlineData(HudScreen.Backpack, false)]
    [InlineData(HudScreen.Character, true)]
    [InlineData(HudScreen.InGameMenu, false)]
    [InlineData(HudScreen.Map, false)]
    [InlineData(HudScreen.Journal, false)]
    [InlineData(HudScreen.PlayerCrafting, false)]
    [InlineData(HudScreen.SkillTree, false)]
    [InlineData(HudScreen.Social, false)]
    public void ChangingTabWithTheSameOpeningHudUpdatesThePopulatedPanel(HudScreen openingHud, bool startsOnCharacter)
    {
        using var p = new Panel();
        p.Screen = p.Screen with { Hud = openingHud };
        if (!startsOnCharacter)
        {
            p.Tab = 0;
            EquipmentPanel.Tick(p.Screen);
            Closed();
        }
        p.Tab = 7;
        var first = p.Focus();
        p.Tab = 0;
        EquipmentPanel.Tick(p.Screen);
        Closed(); // no Draw needed
        Assert.False(EquipmentPanel.TryPick(first, 0, 0, p.Screen, true));
        p.Tab = 7;
        EquipmentPanel.Tick(p.Screen);
        var again = Assert.IsType<EquipmentPanel.Visit>(EquipmentPanel.Current);
        Assert.NotSame(first, again);
        Assert.Equal(0, again.FocusFrames);
        Assert.Equal(0u, EquipmentPanel.Capture);
        Assert.Equal(1u, EquipmentPanel.Demand);
        Assert.Empty(p.Picks);
    }

    private static uint _hover, _capture, _demand;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Hover(uint n) => _hover = n;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Capture(uint n) => _capture = n;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Demand(uint n) => _demand = n;

    [Fact]
    public unsafe void LeavingCharacterReleasesTheNativeHoverAndCaptureCountsWithoutADraw()
    {
        var previous = Backend.Current;
        try
        {
            FakeUiTable.Install();
            Backend.Current = new FakeUiTable.Backend();
            UiNative.ResetForTests();
            ref var t = ref FakeUiTable.Table->Base.Base.Base;
            t.SetHoverCapture = &Hover;
            t.SetCapture = &Capture;
            t.SetDemand = &Demand;
            using var p = new Panel();
            UiEngine.Recount();
            p.Focus();
            var active = (_hover, _capture, _demand);
            p.Tab = 0;
            EquipmentPanel.Tick(p.Screen);
            Assert.Equal(active, (_hover + 1, _capture + 1, _demand + 1));
        }
        finally
        {
            Backend.Current = previous;
            UiNative.ResetForTests();
            FakeUiTable.Free();
        }
    }

    [Fact]
    public void NoMenuPopupCraftUnavailableOrBrokenReaderRetiresFocusWithoutDrawing()
    {
        using var p = new Panel();
        foreach (var off in new[] { GameScreen.None, p.Screen with { Hud = HudScreen.InGame },
            p.Screen with { Hud = HudScreen.CharacterCustomization }, p.Screen with { Hud = HudScreen.SkillTreeRespec },
            p.Screen with { Hud = HudScreen.SystemMenu }, p.Screen with { Hud = HudScreen.StorageChest },
            p.Screen with { State = GameUiState.Load }, p.Screen with { PopupOpen = true },
            p.Screen with { Crafting = new CraftingScreen(false, 0, 0, false) } })
        {
            p.Focus();
            EquipmentPanel.Tick(off);
            Closed();
        }
        p.Focus();
        EquipmentPanel.Tick(p.Screen, available: false);
        Closed();
        p.Focus();
        EquipmentPanel.CharacterTab = (_, _) => throw new InvalidOperationException();
        EquipmentPanel.Tick(p.Screen);
        Closed();
        EquipmentPanel.CharacterTab = null;
        EquipmentPanel.Tick(p.Screen);
        Closed();
    }

    [Fact]
    public void RecheckAtDrawAndAtPickRejectsTabSwitchDragAndHeldButtonsEvenOnReturn()
    {
        using var p = new Panel();
        var first = p.Focus();
        p.Tab = 0; // after Tick, before Draw
        Assert.False(EquipmentPanel.Ready(first, p.Screen, true));
        Closed();
        p.Tab = 7;
        var second = p.Focus();
        var drag = second.DragKind(true);
        p.Tab = 0; // after Draw admission, just before a click or a drop
        Assert.False(EquipmentPanel.TryPick(second, 0, 0, p.Screen, true));
        Closed();
        p.Tab = 7;
        EquipmentPanel.Tick(p.Screen);
        var current = Assert.IsType<EquipmentPanel.Visit>(EquipmentPanel.Current);
        // The kind delivered to the native drop target must also be different.
        Assert.NotEqual(UiDragKinds.Of("", drag), UiDragKinds.Of("", current.DragKind(true)));
        Assert.NotEqual(UiDragKinds.Of("", second.DragKind(false)), UiDragKinds.Of("", current.DragKind(false)));
        Assert.False(EquipmentPanel.TryPick(second, 0, 0, p.Screen, true));
        foreach (var (pad, mouse) in new[] { (PadButtons.RightStick, true), (PadButtons.A, false),
            (PadButtons.None, true), (PadButtons.None, false) })
        {
            current.Input(pad, mouse);
            Assert.False(EquipmentPanel.TryPick(current, 0, 0, p.Screen, true));
            Assert.Equal(0u, EquipmentPanel.Capture);
        }
        Assert.Empty(p.Picks);
        current.Input(PadButtons.A, false);
        Assert.True(EquipmentPanel.TryPick(current, 0, 0, p.Screen, true));
        p.Tab = 0;
        EquipmentPanel.Tick(p.Screen);
        Closed();
        Assert.Equal(new EquipmentPick(8, 12, 0, 0), Assert.Single(p.Picks));
    }

    [Fact]
    public void ReplacedAndEmptySheetsCloseAndMenuReopenCannotReuseItsPredecessor()
    {
        using var p = new Panel();
        var first = p.Focus();
        PlayerStorageMirror.ReceiveSheet(Accessories(seq: 11)); // older packet ignored
        Assert.Same(first, EquipmentPanel.Current);
        PlayerStorageMirror.ReceiveSheet(Accessories(seq: 13));
        Closed();
        Assert.False(EquipmentPanel.TryPick(first, 0, 0, p.Screen, true));
        var second = p.Focus();
        p.Tab++; // menu reopened between observations
        Assert.False(EquipmentPanel.TryPick(second, 0, 0, p.Screen, true));
        Closed();
        Assert.False(EquipmentPanel.TryPick(p.Focus(), 0, 0, p.Screen with { PopupOpen = true }, true));
        Closed();
        Assert.False(EquipmentPanel.TryPick(p.Focus(), 0, 0, p.Screen, false));
        Closed();
        p.Focus();
        PlayerStorageMirror.ReceiveSheet(Accessories(seq: 14) with { Slots = [] });
        Closed();
        EquipmentPanel.Tick(p.Screen);
        Closed();
        Assert.Empty(p.Picks);
    }

    [Fact]
    public void ClickAndDragUseTheSameEmptySlotRulesAndARevisionBoundPayload()
    {
        static ExtraEquipmentSlotView Slot(string id, bool worn = false) =>
            new(id, id, "Group", new(11), worn ? new(12) : default, worn ? 1 : 0, 0);
        var sheet = new EquipmentSheet(8, 12, [Slot("test:a", true), Slot("test:b"), Slot("test:c")],
            [new(new(12), 1, 0, 7), new(new(13), 1, 0, 1)], ItemsStatus.Done);
        Assert.Equal(1, EquipmentPanel.Destination(sheet, 0, null));
        Assert.Equal(2, EquipmentPanel.Destination(sheet, 0, "test:c"));
        Assert.Equal(-1, EquipmentPanel.Destination(sheet, 1, "test:b"));
        Assert.True(sheet.Allows(0, -1));
        Assert.False(sheet.Allows(1, -1));
        Assert.False(sheet.Allows(-1, 0));
        Assert.False(sheet.Allows(1, int.MaxValue));
        var visit = new EquipmentPanel.Visit(sheet, 1);
        var kind = visit.DragKind(true);
        Assert.NotEqual(kind, visit.DragKind(false));
        Assert.Contains($".{sheet.View}.{sheet.Seq}.", kind);
    }
}
