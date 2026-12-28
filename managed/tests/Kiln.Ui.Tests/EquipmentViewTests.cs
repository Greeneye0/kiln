// SPDX-License-Identifier: MIT
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln;
using Kiln.FakeUi;
using Xunit;
using Hit = Kiln.EquipmentView.Hit;
using Zone = Kiln.EquipmentView.Zone;


namespace UiInventoryTestSuite;

[Collection(UiSerial.Name)]
public sealed class EquipmentViewTests
{
    // Same local slot names and visually identical choices, with different owners
    // and different eligibility masks. Only full slot IDs and sheet indices work.
    private static ExtraEquipmentSlotView Ring(string owner, string group = "Rings", bool equipped = false) =>
        new(owner + ":ring", "Ring", group, new(11), equipped ? new(22) : default, equipped ? 1 : 0, 0);

    private static EquipmentSheet Sample() => new(8, 17,
        [Ring("a"), Ring("b"), Ring("c", equipped: true), Ring("d"), Ring("e", "Tools"), Ring("f", "Tools")],
        [new(new(41), 1, 0, 34), new(new(42), 1, 3, 7), new(new(43), 1, 0, 16),
         new(new(42), 1, 3, 3), new(new(44), 1, 0, 1), new(new(45), 1, 0, 32)], ItemsStatus.Done);

    private readonly EquipmentView _view = new()
    {
        Name = id => $"Fixture {id.Value}", Description = _ => "Fixture description", Bonuses = _ => ""
    };
    private EquipmentSheet _sheet = Sample();
    private readonly List<EquipmentPick> _picks = [];
    private bool _live = true;
    private int _attempts;
    private EquipmentPageLayout Layout => EquipmentPageLayout.Create(1280, 720, 120, 1, 20, _view.GroupSize);

    public EquipmentViewTests()
    {
        // Observe the request at the boundary to EquipmentMoves. The actual
        // transaction gate, transport and host tick have their own tests.
        _view.SubmitMove = (shown, slot, choice, guard) =>
        {
            _attempts++;
            Assert.Same(_sheet, shown);
            Assert.True(shown.Allows(slot, choice));
            if (!guard()) return false;
            _picks.Add(new(shown.View, shown.Seq, slot, choice));
            return true;
        };
        _view.Bind(_sheet);
    }

    private void Refresh(EquipmentSheet sheet)
    {
        _sheet = sheet;
        Assert.True(_view.Bind(sheet));
    }

    private void Act(Hit from, Hit to, bool right = false, bool writable = true) =>
        _view.Act(from, to, right, Layout, writable, () => _live);
    private void Click(Hit target, bool right = false, bool writable = true) => Act(target, target, right, writable);
    private static Vector2 Center(UiRect r) => new(r.X + r.Width / 2, r.Y + r.Height / 2);
    private Hit Cell(bool pack, int index) => _view.Target(Layout, Center(Layout.Cell(pack, index)));
    private Hit Arrow(UiRect title, int fromRight) =>
        _view.Target(Layout, new Vector2(title.X + title.Width - (fromRight - .5f) * title.Height, title.Y + title.Height / 2));

    [Theory]
    [InlineData("e:ring", 4, 4)]
    [InlineData("c:ring", 2, 0)]
    [InlineData("gone:ring", 0, 0)]
    [InlineData(null, 0, 0)]
    public void ItOpensAtTheAskedSlotAndAtTheFirstOneWhenItIsGone(string? slot, int index, int start)
    {
        var view = new EquipmentView();
        view.OpenAt(slot);
        Assert.True(view.Bind(_sheet));
        Assert.Equal((index, _sheet.Slots[start].Group), (view.Slot, _sheet.Slots[view.Slot].Group));
        // Only the opening: a newer sheet keeps what the player selected since.
        view.ChangeGroup(1);
        var chosen = _sheet.Slots[view.Slot].FullId;
        Assert.True(view.Bind(_sheet with { Seq = 18 }));
        Assert.Equal(chosen, _sheet.Slots[view.Slot].FullId);
    }

    [Fact]
    public void FilterKeepsOriginalIndicesAndAChangedGroupNeverKeepsTheOldChoice()
    {
        Assert.Equal((2, 4, 0, 3, -1), (_view.Groups, _view.GroupSize, _view.Slot, _view.Matching, _view.Choice));
        Click(new(Zone.Action)); // choose first, no implicit equip
        Assert.Equal(1, _view.Choice);
        _view.Move(1, 0, Layout);
        Assert.Equal(3, _view.Choice);
        Assert.False(_view.Bind(_sheet));
        Assert.Equal(3, _view.Choice);
        Assert.Empty(_picks);
        Click(new(Zone.Action));
        Assert.Equal(new EquipmentPick(8, 17, 0, 3), Assert.Single(_picks));
        Assert.True(_sheet.Slots[0].Item.IsNone);
        Assert.Equal(6, _sheet.Pack.Length);

        Click(Arrow(Layout.SlotTitle, 1));
        Assert.Equal((2, 4, 1, -1), (_view.GroupSize, _view.Slot, _view.Matching, _view.Choice));
        Assert.Equal(new Hit(Zone.Slot, 4), Cell(false, 0));
        _view.FocusPack(true);
        Assert.Equal(2, _view.Choice);
        _view.ChangeGroup(1);
        Assert.Equal((0, -1), (_view.Slot, _view.Choice));
        _view.ChangeGroup(-1);
        _view.Move(1, 0, Layout);
        Assert.Equal(5, _view.Slot);
        _view.Move(1, 0, Layout);
        Assert.Equal(5, _view.Slot);
        Click(Arrow(Layout.SlotTitle, 2));
        Assert.Equal(0, _view.Slot);
    }

    [Fact]
    public void RefreshFollowsOnlyTheFullIdAndAlwaysDiscardsTheBackpackSelection()
    {
        Click(Cell(false, 1));
        Click(Cell(true, 2));
        Assert.Equal((1, 3), (_view.Slot, _view.Choice));
        var old = _sheet.Slots;
        Refresh(_sheet with
        {
            Seq = 18, Slots = [old[4], old[5], old[1], old[3], old[0], old[2]],
            Pack = [new(new(42), 1, 3, 16), new(new(42), 1, 3, 4)]
        });
        Assert.Equal((2, -1, 1), (_view.Slot, _view.Choice, _view.Matching));
        Assert.Equal("b:ring", _sheet.Slots[_view.Slot].FullId);
        Assert.Equal(new Hit(Zone.Slot, 2), Cell(false, 0));
        _view.FocusPack(true);
        Click(new(Zone.Action));
        Assert.Equal(new EquipmentPick(8, 18, 2, 1), Assert.Single(_picks));
        Refresh(_sheet with { Seq = 19, Slots = [old[0]], Pack = [] });
        Assert.Equal((0, -1, 0), (_view.Slot, _view.Choice, _view.Matching));
        _view.FocusPack(true);
        Click(new(Zone.Action));
        Assert.Equal(-1, _view.Choice);
        Refresh(_sheet with { Seq = 20, Slots = [] });
        Assert.Equal((0, 0, 0, -1), (_view.Groups, _view.GroupSize, _view.Matching, _view.Choice));
        Refresh(Sample());
        Assert.Equal((0, -1, 3), (_view.Slot, _view.Choice, _view.Matching));
        Assert.Single(_picks);
    }

    [Fact]
    public void ADragUsesTheExplicitDestinationAndRightClickUsesTheSelectedSlot()
    {
        var second = Cell(false, 1);
        Act(Cell(true, 1), second); // index 3 fits both free slots
        Assert.Equal(0, _view.Slot);
        Click(second);
        Click(Cell(true, 1), right: true); // now index 1
        Click(Cell(false, 2), right: true);
        Act(Cell(false, 2), new(Zone.ReturnArea));
        Act(Cell(false, 2), Cell(true, 0));
        Assert.Equal(new EquipmentPick[] {
            new(8, 17, 1, 3), new(8, 17, 1, 1),
            new(8, 17, 2, -1), new(8, 17, 2, -1), new(8, 17, 2, -1)
        }, _picks);
        Assert.False(_sheet.Slots[2].Item.IsNone); // the view never applies a move locally
    }

    [Fact]
    public void NoAutomaticSwapOrSubstitutionOnOccupiedIncompatibleOrEmptyDestinations()
    {
        Act(Cell(true, 0), Cell(false, 2)); // compatible but occupied
        Act(Cell(true, 2), Cell(false, 1)); // only fits the original slot
        Act(Cell(false, 0), new(Zone.ReturnArea));
        Click(Cell(false, 0), right: true);
        Click(Cell(false, 2));
        Click(Cell(true, 0), right: true);
        Click(new(Zone.Action));
        Assert.Equal((2, 1), (_view.Slot, _view.Choice));
        Click(Cell(false, 3));
        Assert.Equal(0, _view.Matching);
        _view.FocusPack(true);
        Assert.Equal(-1, _view.Choice);
        Assert.Equal(Zone.ReturnArea, Cell(true, 0).Area);
        Click(new(Zone.Action));
        Assert.Equal(0, _attempts);
    }

    [Fact]
    public void ReadOnlyStillAllowsInspectionAndNeverSubmitsOrReplays()
    {
        Click(Cell(true, 1), right: true, writable: false);
        Assert.Equal(3, _view.Choice);
        Click(new(Zone.Action), writable: false);
        Act(Cell(true, 1), Cell(false, 1), writable: false);
        Act(Cell(false, 2), new(Zone.ReturnArea), writable: false);
        Click(Cell(false, 2), right: true, writable: false);
        Assert.Equal(2, _view.Slot);
        Assert.Equal(0, _attempts);
        _live = false;
        Click(new(Zone.Action));
        Assert.Equal(1, _attempts);
        _live = true;
        Assert.False(_view.Bind(_sheet));
        Assert.Empty(_picks);
        Click(new(Zone.Action));
        Assert.Equal(new EquipmentPick(8, 17, 2, -1), Assert.Single(_picks));
    }

    private void Pointer(Hit hit, bool left = false, bool right = false, bool active = true)
    {
        var release = _view.Gesture(hit, left, right, active);
        if (release.Start.Area != Zone.None) Act(release.Start, release.End, release.Right);
    }

    [Theory]
    [InlineData("inactive")]
    [InlineData("refresh")]
    [InlineData("both")]
    [InlineData("switch")]
    [InlineData("outside")]
    [InlineData("right-drag")]
    [InlineData("no-origin")]
    public void InterruptedPointerGestureCannotBecomeAnActionOnRelease(string interruption)
    {
        var from = Cell(true, 1);
        var to = Cell(false, 1);
        Pointer(from, left: true); // already held on entry
        Pointer(to);
        Pointer(interruption == "no-origin" ? default : from,
            left: interruption != "right-drag", right: interruption == "right-drag");
        switch (interruption)
        {
            case "inactive": Pointer(from, left: true, active: false); break;
            case "refresh": Refresh(_sheet with { Seq = 18, Pack = [] }); break;
            case "both": Pointer(from, left: true, right: true); break;
            case "switch": Pointer(from, right: true); break;
            case "outside": to = default; break;
        }
        Pointer(to);
        Pointer(to);
        Assert.Equal(0, _attempts);
        Assert.Equal((0, -1), (_view.Slot, _view.Choice));
    }

    [Fact]
    public void OwnedPressRetainsItsOriginAndDeliversExactlyOneRequestOnRelease()
    {
        Pointer(default);
        Pointer(Cell(true, 1), left: true);
        for (int i = 0; i < 200; ++i) Pointer(Cell(true, i % 3), left: true);
        Assert.Empty(_picks);
        Pointer(Cell(false, 1));
        Pointer(Cell(false, 1));
        Assert.Equal(new EquipmentPick(8, 17, 1, 3), Assert.Single(_picks));
        Pointer(Cell(true, 0), right: true);
        Pointer(Cell(true, 0));
        Pointer(Cell(true, 0));
        Assert.Equal(2, _attempts);
        Assert.Equal(new EquipmentPick(8, 17, 0, 1), _picks[1]);
    }

    [Fact]
    public void OnlyDrawnEntriesAndTheVisibleArrowsCanBeSelected()
    {
        var l = Layout;
        var r = l.Cell(false, 1);
        Assert.Equal(new Hit(Zone.Slot, 1), _view.Target(l, new Vector2(r.X, r.Y)));
        Assert.Equal(Zone.None, _view.Target(l, new Vector2(r.X + r.Width, r.Y)).Area);
        Assert.Equal(Zone.None, _view.Target(l, new Vector2(r.X, r.Y + r.Height)).Area);
        Assert.Equal(Zone.None, _view.Target(l, null).Area);
        Assert.Equal(Zone.None, Cell(false, 4).Area);
        Assert.Equal(Zone.ReturnArea, Cell(true, 3).Area);
        Assert.Equal(Zone.GroupNext, Arrow(l.SlotTitle, 1).Area);
        Assert.Equal(Zone.None, Arrow(l.SlotTitle, 3).Area);
        Assert.Equal(Zone.None, Arrow(l.PackTitle, 1).Area);
        Assert.Equal(Zone.Action, _view.Target(l, Center(l.Action)).Area);
        Assert.Equal(Zone.None, _view.Target(l, Center(l.Icon)).Area);
        Assert.Equal(Zone.None, _view.Target(l, Center(l.Detail)).Area);
        Assert.Equal(Zone.None, _view.Target(l, Center(l.Footer)).Area);
    }

    [Fact]
    public void FullSheetsPreserveSparseIndicesAcrossRepeatedChangesIncludingBit31()
    {
        var slots = Enumerable.Range(0, EquipmentSheet.MaxSlots).Select(i => Ring($"mod{i}", $"Group {i / 8}")).ToArray();
        var l = EquipmentPageLayout.Create(1920, 1080, 80, 1, 19, 8);
        for (uint revision = 1; revision <= 64; revision++)
        {
            var pack = new EquipmentChoice[EquipmentSheet.MaxPack];
            for (int n = 0; n < pack.Length; n++)
                pack[n] = new(new(42), 1, 3, (1u << (n % 32)) | (1u << ((5 * n + (int)revision) % 32)));
            Refresh(new(9, revision, slots, pack, ItemsStatus.Done));
            for (int slot = 0; slot < slots.Length; slot++)
            {
                Assert.Equal(slot, _view.Slot);
                Assert.Equal(-1, _view.Choice);
                int visible = 0;
                for (int n = 0; n < pack.Length; n++)
                {
                    if (!_sheet.Allows(slot, n)) continue;
                    var hit = new Hit(Zone.Pack, visible++);
                    _view.Act(hit, hit, true, l, true, static () => true);
                    Assert.Equal(n, _view.Choice);
                    Assert.Equal(new EquipmentPick(9, revision, slot, n), Assert.Single(_picks));
                    _picks.Clear();
                }
                Assert.Equal(visible, _view.Matching);
                _view.FocusPack(false);
                if (slot % 8 == 7) _view.ChangeGroup(1);
                else _view.Move(1, 0, l);
            }
        }
    }

    private static uint _padHeld;
    private static UiNative.Pointer _pointer;
    private static byte _hover;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe byte ReadPointer(UiNative.Pointer* input)
    {
        input->X = _pointer.X;
        input->Y = _pointer.Y;
        input->Flags = _pointer.Flags;
        input->Held = _pointer.Held;
        return 1;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte Hovered() => _hover;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int Input(WidgetsNative.Input* input)
    {
        input->Flags = WidgetsNative.InputLive | WidgetsNative.InputPadConnected;
        input->PadHeld = _padHeld;
        return 0;
    }

    private static unsafe void WithUi(Action<UiDraw> check)
    {
        var backend = Backend.Current;
        var icon = EquipmentArt.PreviewIcon;
        var bottom = NavigationHeader.Bottom;
        WidgetsNative.Table widgets = default;
        UiNative.TableDrag drag = default;
        var priorDrag = UiNative.DragOverride;
        var priorHover = UiNative.WindowHoveredOverride;
        try
        {
            FakeUiTable.Install();
            Backend.Current = new FakeUiTable.Backend();
            UiNative.ResetForTests();
            ThemeNative.ResetForTests();
            WidgetsNative.ResetForTests();
            widgets.Header = new ServiceHeader { Version = 1, Size = (uint)sizeof(WidgetsNative.Table) };
            widgets.GetInput = &Input;
            FakeUiTable.Other[WidgetsNative.Service] = (nint)(&widgets);
            drag.PointerFn = &ReadPointer;
            UiNative.DragOverride = &drag;
            EquipmentArt.PreviewIcon = static (_, _, _) => { };
            NavigationHeader.Bottom = 120;
            check(new UiDraw { Frame = new UiNative.Frame { Width = 1280, Height = 720, DpiScale = 1, Capturing = 1 } });
        }
        finally
        {
            _padHeld = 0;
            _pointer = default;
            _hover = 0;
            NavigationHeader.Bottom = bottom;
            EquipmentArt.PreviewIcon = icon;
            Backend.Current = backend;
            WidgetsNative.ResetForTests();
            ThemeNative.ResetForTests();
            UiNative.ResetForTests();
            UiNative.DragOverride = priorDrag;
            UiNative.WindowHoveredOverride = priorHover;
            FakeUiTable.Free();
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public unsafe void AWindowOverTheGridOrMissingHoverSupportCancelsTheEntireClick(bool unavailable, bool right) =>
        WithUi(ui =>
        {
            var plan = EquipmentPageLayout.Create(ui.Width, ui.Height, NavigationHeader.Bottom, ui.Scale,
                NavigationHeader.BodyFont(ui), _view.GroupSize);
            var location = Center(plan.Cell(false, 1));
            void Frame(bool held, bool owned)
            {
                _pointer = new UiNative.Pointer { Flags = UiNative.PointerValid, X = location.X,
                    Y = location.Y, Held = held ? (right ? 2u : 1u) : 0u };
                _hover = owned ? (byte)1 : (byte)0;
                UiNative.WindowHoveredOverride = &Hovered;
                if (!owned && unavailable) UiNative.WindowHoveredOverride = null;
                _view.Draw(ui, _sheet, false, true, static () => false);
            }
            Frame(false, true);
            Frame(true, false); // press was not ours
            Frame(true, true);
            Frame(false, true);
            Assert.Equal(0, _view.Slot);
            Frame(true, true);
            Frame(true, false); // interrupted between press and release
            Frame(false, true);
            Assert.Equal(0, _view.Slot);
            Frame(true, true);
            Frame(false, false); // lost ownership on release
            Frame(false, true);
            Assert.Equal(0, _view.Slot);
            Frame(true, true);
            Frame(false, true);
            Assert.Equal(1, _view.Slot);
            Assert.Equal(0, _attempts);
        });

    [Fact]
    public void ScrollingBothGridsKeepsPickTargetsAlignedWithTheDisplayedRows() => WithUi(ui =>
    {
        Refresh(new(11, 2,
            [.. Enumerable.Range(0, 32).Select(i => Ring($"owner{i}", i < 30 ? "A" : "B"))],
            [.. Enumerable.Range(0, 256).Select(i => new EquipmentChoice(new(13), 1, 2,
                i % 2 == 0 ? 1u << 31 : uint.MaxValue))], ItemsStatus.Done));
        var l = Layout;
        void Paint() => _view.Paint(ui, Layout, 20, false, true, "");
        Paint();
        int slots = l.SlotColumns * l.SlotRows;
        int pack = l.PackColumns * l.PackRows;
        Assert.True(slots < 30 && pack < 128);
        Assert.Equal(Zone.GroupNext, Arrow(l.SlotTitle, 1).Area);
        Assert.Equal(Zone.GroupPrev, Arrow(l.SlotTitle, 2).Area);
        Assert.Equal(Zone.SlotNext, Arrow(l.SlotTitle, 3).Area);
        Assert.Equal(Zone.SlotPrev, Arrow(l.SlotTitle, 4).Area);
        Click(Arrow(l.SlotTitle, 3));
        Paint();
        Assert.Equal(slots, _view.Slot);
        Assert.Equal(new Hit(Zone.Slot, slots), Cell(false, slots - l.SlotColumns));
        Click(Arrow(l.PackTitle, 1));
        Paint();
        Assert.Equal(2 * pack + 1, _view.Choice);
        var focused = Cell(true, pack - l.PackColumns);
        Assert.Equal(new Hit(Zone.Pack, pack), focused);
        Click(focused, right: true);
        Assert.Equal(new EquipmentPick(11, 2, slots, 2 * pack + 1), Assert.Single(_picks));
        Click(Arrow(l.PackTitle, 2));
        Paint();
        Assert.Equal(1, _view.Choice);
        Assert.Equal(new Hit(Zone.Pack, 0), Cell(true, 0));
        Click(Arrow(l.SlotTitle, 4));
        Paint();
        Assert.Equal((0, -1), (_view.Slot, _view.Choice));
        Assert.Equal(new Hit(Zone.Slot, 0), Cell(false, 0));
        for (int i = 0; i < 8; i++) Click(Arrow(l.SlotTitle, 3));
        Paint();
        Assert.Equal(29, _view.Slot);
        Click(Arrow(l.SlotTitle, 1));
        Paint();
        Assert.Equal(new Hit(Zone.Slot, 30), Cell(false, 0));
        Assert.Equal(Zone.None, Arrow(Layout.SlotTitle, 3).Area);
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public unsafe void EnablingMovesWhileTheMouseIsHeldRequiresANewPress(bool drag) => WithUi(ui =>
    {
        // Vary just the availability normally supplied by EquipmentMoves.Status.
        // Keep the game's storage, network and the production gate out of the test.
        var input = typeof(EquipmentView).GetMethod("Input", BindingFlags.NonPublic | BindingFlags.Instance)!
            .CreateDelegate<Action<UiDraw, EquipmentPageLayout, Hit, bool, bool, bool, Func<bool>>>(_view);
        _hover = 1;
        UiNative.WindowHoveredOverride = &Hovered;
        var start = Cell(true, 1);
        var end = drag ? Cell(false, 1) : start;
        void Frame(bool held, bool writable)
        {
            _pointer.Held = held ? (drag ? 1u : 2u) : 0u;
            input(ui, Layout, held ? start : end, false, true, writable, static () => true);
        }
        Frame(false, false);
        Frame(true, false);
        Frame(true, true);
        Frame(false, true);
        Assert.Equal(0, _attempts);
        Frame(false, false);
        Frame(true, false);
        Frame(false, true); // became writable on the release frame
        Assert.Equal(0, _attempts);
        Frame(true, true);
        Frame(true, false);
        Frame(true, true);
        Frame(false, true);
        Assert.Equal(0, _attempts);
        Frame(true, true);
        Frame(false, true);
        Assert.Equal(new EquipmentPick(8, 17, drag ? 1 : 0, 3), Assert.Single(_picks));
    });

    [Fact]
    public void EnablingMovesWhileConfirmIsHeldRequiresANewPress() => WithUi(ui =>
    {
        var input = typeof(EquipmentView).GetMethod("Input", BindingFlags.NonPublic | BindingFlags.Instance)!
            .CreateDelegate<Action<UiDraw, EquipmentPageLayout, Hit, bool, bool, bool, Func<bool>>>(_view);
        _view.FocusPack(true);
        void Frame(bool held, bool writable)
        {
            _padHeld = held ? WidgetsNative.PadA : 0;
            input(ui, Layout, default, true, true, writable, static () => true);
        }
        Frame(false, false);
        Frame(true, false);
        Frame(true, true);
        Frame(true, true);
        Assert.Equal(0, _attempts);
        Frame(false, true);
        Frame(true, true);
        Frame(true, true);
        Assert.Equal(new EquipmentPick(8, 17, 0, 1), Assert.Single(_picks));
    });

    [Fact]
    public void DeviceSwitchAndResizeRequireFreshConfirmAndDirectionalInputMovesFocus() => WithUi(ui =>
    {
        // No live storage mirror. The draw path permits browsing only.
        void Frame(bool pad, UiKey? key = null, bool active = true)
        {
            if (key is { } k) FakeUiTable.Pressed.Add(k);
            _view.Draw(ui, _sheet, pad, active, static () => false);
            FakeUiTable.Pressed.Clear();
        }
        Frame(false);
        Frame(false, UiKey.Right);
        Assert.Equal(1, _view.Slot);
        Frame(false, UiKey.Tab);
        Assert.Equal(0, _view.Choice);
        Frame(false, UiKey.Tab);
        Assert.Equal(-1, _view.Choice);
        _padHeld = WidgetsNative.PadA;
        Frame(true);
        Frame(true);
        Assert.Equal(-1, _view.Choice);
        _padHeld = 0;
        Frame(true);
        _padHeld = WidgetsNative.PadA;
        Frame(true);
        Assert.Equal(0, _view.Choice);
        _padHeld = 0;
        Frame(true, UiKey.GamepadDpadRight);
        Assert.Equal(1, _view.Choice);
        Frame(true, UiKey.GamepadY);
        Assert.Equal(-1, _view.Choice);
        Frame(true, UiKey.GamepadRT);
        Assert.Equal(4, _view.Slot);
        Frame(true, UiKey.GamepadLT);
        Assert.Equal(0, _view.Slot);
        _padHeld = WidgetsNative.PadA;
        ui.Frame.Width = 1920;
        ui.Frame.Height = 1080;
        Frame(true);
        Frame(true, active: false);
        Frame(true);
        Assert.Equal(-1, _view.Choice);
        _padHeld = 0;
        Frame(false);
        Frame(false, UiKey.Enter);
        Assert.Equal(1, _view.Choice);
        Assert.Equal(0, _attempts);
    });

    [Fact]
    public void InspectorReportsRejectedMovesAndClearsStaleMessagesOnRefresh() => WithUi(ui =>
    {
        void Paint(bool writable, string reason)
        {
            FakeUiTable.Texts.Clear();
            _view.Paint(ui, Layout, 20, false, writable, reason);
        }
        Act(Cell(true, 0), Cell(false, 2));
        Paint(true, "");
        Assert.Contains("Unequip the item in this slot first.", FakeUiTable.Texts);
        Refresh(_sheet with { Seq = 18, Result = ItemsStatus.NoRoom });
        string full = EquipmentMoves.Explanation(_sheet.Result);
        Paint(true, full);
        Assert.Contains(full, FakeUiTable.Texts);
        Assert.DoesNotContain("Unequip the item in this slot first.", FakeUiTable.Texts);
        Paint(false, "Loading your equipment…");
        Assert.Contains("Loading your equipment…", FakeUiTable.Texts);
        Assert.Equal(0, _attempts);
    });
}
