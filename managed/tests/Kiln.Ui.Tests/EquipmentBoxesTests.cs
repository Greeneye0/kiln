// SPDX-License-Identifier: MIT
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using ConfirmTestSuite;
using Kiln.FakeUi;
using Xunit;

#pragma warning disable KILNX033 // Kiln's experimental gamepad and navigation keys.

namespace Kiln.EquipmentOverlayTests;

// kiln#408: where the boxes for modded slots stand on the game's Character page.
[Collection(UiSerial.Name)]
public sealed class EquipmentBoxLayoutTests
{
    // the game's canvas not read yet: the window's shape at the default UI scale
    private static readonly UiScaleInfo Unread = new(1, 1, 1, 1, 1, 1920, 1080, false);

    // The page's controls, numbers and own slots from the canvas middle, as EquipmentPanelTests measured them.
    private static readonly (float L, float T, float R, float B)[] Page =
    [
        (-616, -402, -445, 70), (-567, -402, -302, 416), (302, -402, 590, 416), (434, -242, 889, 418), (-130, 410, 130, 440),
    ];

    [Fact]
    public void TheBoxesStandOnThePagesOwnGridBesideTheToolAndRingSlots()
    {
        var only = Assert.Single(EquipmentBoxes.Place(1920, 1080, Unread, 1));
        Assert.Equal(new EquipmentPanel.Box(256, 655, 127, 127), only.Box);
        Assert.Equal(0, only.Slot);

        var three = EquipmentBoxes.Place(1920, 1080, Unread, 3);
        Assert.Equal(new EquipmentPanel.Box[] { new(118, 655, 127, 127), new(256, 655, 127, 127), new(256, 827, 127, 127) },
            three.Select(s => s.Box).ToArray());
        Assert.Equal(new[] { 0, 1, 2 }, three.Select(s => s.Slot).ToArray());

        // all that fit, none of them the "more" box
        var seven = EquipmentBoxes.Place(1920, 1080, Unread, 7);
        Assert.Equal(new[] { 0, 1, 2, 3, 4, 5, 6 }, seven.Select(s => s.Slot).ToArray());

        // more slots than room: in reading order, the last one opens the page for the rest
        var many = EquipmentBoxes.Place(1920, 1080, Unread, 10);
        Assert.Equal(new[] { 0, 1, 2, 3, 4, 5, EquipmentBoxes.More }, many.Select(s => s.Slot).ToArray());
        Assert.Equal(new[] { 118f, 118, 118, 118, 256, 118, 256 }, many.Select(s => s.Box.X).ToArray());
        Assert.Equal(new[] { 139f, 311, 483, 655, 655, 827, 827 }, many.Select(s => s.Box.Y).ToArray());

        // beside a panel on that side: only the two rows of the tool and ring slots
        var beside = EquipmentBoxes.Place(1920, 1080, Unread, 10, besidePanel: true);
        Assert.Equal(new[] { 3, 3, 4, 4 }, beside.Select(s => s.Row).ToArray());
        Assert.Equal(EquipmentBoxes.More, beside[^1].Slot);

        // a 21:9 window has room further out
        Assert.Equal(22, EquipmentBoxes.Place(3440, 1440, Unread, 32).Length);
        Assert.Empty(EquipmentBoxes.Place(1920, 1080, Unread, 0));
    }

    // The game's own glider is the inner tool slot (532 to 659 at 1920x1080), the grappling hook the outer one.
    [Fact]
    public void TheCosmeticGliderStandsBesideTheGamesOwnGliderAndTheOthersAsIfItWereNotThere()
    {
        var beside = new EquipmentPanel.Box(670, 655, 127, 127);
        var only = Assert.Single(EquipmentBoxes.Place(1920, 1080, Unread, 1, glider: 0));
        Assert.Equal((beside, 0), (only.Box, only.Slot));

        foreach (var glider in new[] { 0, 1, 2, 3 })
        {
            var four = EquipmentBoxes.Place(1920, 1080, Unread, 4, glider: glider);
            Assert.Equal(beside, Assert.Single(four, s => s.Slot == glider).Box);
            Assert.Equal(EquipmentBoxes.Place(1920, 1080, Unread, 3).Select(s => s.Box),
                four.Where(s => s.Slot != glider).Select(s => s.Box));
            Assert.Equal(Enumerable.Range(0, 4).Where(i => i != glider), four.Where(s => s.Slot != glider).Select(s => s.Slot));
        }

        // more slots than room: the "more" box is still the last one left of the page, and opens it at the first slot without a box
        foreach (var (glider, hidden) in new[] { (0, 7), (3, 7), (6, 7), (7, 6), (9, 6) })
        {
            var many = EquipmentBoxes.Place(1920, 1080, Unread, 10, glider: glider);
            Assert.Equal(8, many.Length);
            Assert.Equal(beside, Assert.Single(many, s => s.Slot == glider).Box);
            Assert.Equal(EquipmentBoxes.More, many[^1].Slot);
            Assert.Equal(hidden, EquipmentBoxes.FirstHidden(many));
        }
        Assert.Equal(6, EquipmentBoxes.FirstHidden(EquipmentBoxes.Place(1920, 1080, Unread, 10)));

        // a game UI too large for a box left of the page still has the one beside the glider
        Assert.Empty(EquipmentBoxes.Place(1920, 1080, new(1, 1, 1, 1, 1, 1300, 731, true), 3));
        Assert.Equal(1, Assert.Single(EquipmentBoxes.Place(1920, 1080, new(1, 1, 1, 1, 1, 1300, 731, true), 3, glider: 1)).Slot);
    }

    [Fact]
    public void TheCloakStandsUnderTheCosmeticGliderAndTheOthersAsIfItWereNotThere()
    {
        var under = new EquipmentPanel.Box(670, 827, 127, 127);
        var only = Assert.Single(EquipmentBoxes.Place(1920, 1080, Unread, 1, cloak: 0));
        Assert.Equal((under, 0), (only.Box, only.Slot));

        foreach (var (glider, cloak) in new[] { (0, 1), (1, 0), (0, 4), (4, 0), (2, 3), (-1, 2) })
        {
            var five = EquipmentBoxes.Place(1920, 1080, Unread, 5, glider: glider, cloak: cloak);
            Assert.Equal(under, Assert.Single(five, s => s.Slot == cloak).Box);
            if (glider >= 0) Assert.Equal(new EquipmentPanel.Box(670, 655, 127, 127), Assert.Single(five, s => s.Slot == glider).Box);
            var others = five.Where(s => s.Slot != cloak && s.Slot != glider).ToArray();
            Assert.Equal(EquipmentBoxes.Place(1920, 1080, Unread, others.Length).Select(s => s.Box), others.Select(s => s.Box));
            Assert.Equal(Enumerable.Range(0, 5).Where(i => i != cloak && i != glider), others.Select(s => s.Slot));
        }

        // more slots than room: the "more" box counts and opens what has no box
        var many = EquipmentBoxes.Place(1920, 1080, Unread, 11, glider: 0, cloak: 1);
        Assert.Equal(9, many.Length);
        Assert.Equal(EquipmentBoxes.More, Assert.Single(many, s => s.Slot == EquipmentBoxes.More).Slot);
        Assert.Equal(8, EquipmentBoxes.FirstHidden(many));
    }

    [Theory]
    [InlineData(1280, 720)]    // 16:9
    [InlineData(1920, 1080)]
    [InlineData(2560, 1440)]
    [InlineData(3838, 2158)]   // the report's
    [InlineData(1280, 800)]    // 16:10
    [InlineData(1920, 1200)]
    [InlineData(2560, 1080)]   // 21:9
    [InlineData(3440, 1440)]
    [InlineData(5120, 1440)]   // 32:9
    [InlineData(1024, 768)]    // 4:3
    [InlineData(1280, 1024)]   // 5:4
    public void NoBoxCoversTheCharacterPageOrLeavesTheScreenAtAnyUiSize(float w, float h)
    {
        var aspect = w / h / (16f / 9);
        // the game's UI scale as a canvas factor: above 1 the game draws smaller, under 1 larger
        foreach (var gameScale in new[] { 1.25f, 1f, .9f, .85f, .8f, .7f })
        {
            float canvasW = 1920 * gameScale * Math.Max(1, aspect), canvasH = 1080 * gameScale * Math.Max(1, 1 / aspect);
            var ppu = w / canvasW;
            var game = new UiScaleInfo(ppu, ppu, 1 / gameScale, 1, 1, canvasW, canvasH, true);
            foreach (var spot in EquipmentBoxes.Place(w, h, game, 32, glider: 5))
            {
                var b = spot.Box;
                var at = $"{w}x{h}, game UI {gameScale}: {spot}";
                Assert.True(b.X >= 0 && b.Y >= 80 * ppu - .01f && b.X + b.W <= w && b.Y + b.H <= h, at);
                Assert.Equal(127 * ppu, b.W, 2);
                Assert.Equal(b.W, b.H, 2);
                foreach (var (l, t, r, bottom) in Page)
                    Assert.True(b.X + b.W <= w / 2 + l * ppu || b.X >= w / 2 + r * ppu ||
                        b.Y + b.H <= h / 2 + t * ppu || b.Y >= h / 2 + bottom * ppu, $"{at} covers ({l}, {t}, {r}, {bottom})");
            }
        }
        // at the game's default UI scale every window shape has room for a few
        Assert.Equal(4, EquipmentBoxes.Place(w, h, Unread, 4).Length);
    }

    [Fact]
    public void APanelOnThatSideIsCappedAboveTheBoxesOrPutUnderThem()
    {
        var boxes = new EquipmentPanel.Box(118, 658, 265, 300);
        var used = 110f;
        Assert.Equal((139f, 0f), EquipmentBoxes.KeepOff(400, 139, 260, 1080, 1, boxes, ref used));    // beside, not over: as it likes
        Assert.Equal((139f, 511f), EquipmentBoxes.KeepOff(68, 139, 260, 1080, 1, boxes, ref used));   // above them
        Assert.Equal(110f, used);
        Assert.Equal((966f, 106f), EquipmentBoxes.KeepOff(68, 700, 260, 1080, 1, boxes, ref used));   // nothing left above
        Assert.Equal(110f + 266, used);  // the next panel goes under this one
        Assert.Equal((1000f, 96f), EquipmentBoxes.KeepOff(68, 1000, 260, 1080, 1, boxes, ref used));  // under that one, not back up
        Assert.Equal(110f + 266, used);
    }

    [Theory]
    [InlineData(1920, 1080, 1920, 1080, true, true)]
    [InlineData(1366, 768, 1920, 1080, true, true)]    // not quite 16:9
    [InlineData(3440, 1440, 2580, 1080, true, true)]
    [InlineData(1920, 1080, 1920, 1080, false, false)] // never read, or not in the last second
    [InlineData(3440, 1440, 1920, 1080, true, false)]  // still the one from before the window changed
    [InlineData(1280, 800, 1920, 1080, true, false)]
    [InlineData(1920, 1080, 0, 0, true, false)]
    public void ThePlaceIsKnownOnlyOnTheGamesOwnCanvasInTheWindowsShape(float w, float h, float canvasW, float canvasH, bool read, bool known) =>
        Assert.Equal(known, EquipmentBoxes.Known(w, h, new(1, 1, 1, 1, 1, canvasW, canvasH, read)));
}

// The boxes' behaviour, on the real page-opening path of the overlay's harness.
public sealed unsafe partial class EquipmentOverlayIntegrationTests
{
    private readonly List<string> _boxes = [];  // the boxes of the last paint, by slot id ("more" for the last one)
    private string? _boxClick, _boxHover, _boxFocus, _boxRight, _boxLast, _pageSlot;
    private long _clock = 1000;

    private static EquipmentSheet BoxSheet(uint seq, string? worn, string[] ids) => new(9, seq,
        [.. ids.Select(id => new ExtraEquipmentSlotView("test:" + id, id, "Accessories", new(11),
            id == worn ? new(12) : default, id == worn ? 1 : 0, 0))],
        [new(new(42), 1, 1, uint.MaxValue)], ItemsStatus.Done);

    private static string[] Numbered(int n) => [.. Enumerable.Range(0, n).Select(i => "s" + i)];

    private void WithBoxes(params string[] ids)
    {
        EquipmentBoxes.ResetForTests();
        UiWidgets.ResetBackForTests();
        EquipmentBoxes.GameScale = static () => new(1, 1, 1, 1, 1, 1920, 1080, true);
        ref var t = ref FakeUiTable.Table->Base;
        t.SelectableEx = &BoxSelectable;
        t.GetItem = &BoxItem;
        t.Base.IsItemClicked = &BoxClicked;
        PlayerStorageMirror.ReceiveSheet(_sheet = BoxSheet(2, null, ids));
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte BoxSelectable(NativeStr label, byte selected, uint flags, float w, float h)
    {
        const string prefix = "###equipment.box.";
        var text = label.ToString();
        if (!text.StartsWith(prefix, StringComparison.Ordinal)) return 0;
        var id = text[prefix.Length..];
        _fake._boxLast = id;
        _fake._boxes.Add(id);
        if (_fake._boxClick != id) return 0;
        _fake._boxClick = null;
        return 1;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void BoxItem(UiNative.Item* item)
    {
        var size = item->Size;
        *item = default;
        item->Size = size;
        if (_fake._boxHover != null && _fake._boxHover == _fake._boxLast) item->Hovered = 1;
        if (_fake._boxFocus != null && _fake._boxFocus == _fake._boxLast) item->Focused = 1;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte BoxClicked(uint button)
    {
        if (button != (uint)UiMouseButton.Right || _fake._boxRight is not { } on || on != _fake._boxLast) return 0;
        _fake._boxRight = null;
        return 1;
    }

    private void Step()
    {
        Tick();
        EquipmentBoxes.Tick(_screen, true);
    }

    private void Paint()
    {
        _boxes.Clear();
        _front = null;
        FakeUiTable.Texts.Clear();
        _ui.Frame = new UiNative.Frame { Width = 1920, Height = 1080, DpiScale = 1, Number = _ui.FrameNumber + 1 };
        EquipmentBoxes.Draw(_ui);
        Assert.Equal(0, _windows);
        Assert.Equal(0, _ui.LookDepth);
    }

    // a neutral frame, then one that arms the visit
    private void Arm()
    {
        Step();
        Paint();
        Paint();
    }

    private void PressPad(uint button)
    {
        _padHeld = button;
        Paint();
        _padHeld = 0;
        Paint();
    }

    // into the boxes with the right stick, to box "id", A on it, and the page is open
    private void OpenWithThePad(string id)
    {
        PressPad(WidgetsNative.PadRStick);
        Paint();
        _boxFocus = id;  // the pad moves there
        Paint();
        Assert.Equal(id, EquipmentBoxes.Current!.Selected);
        _boxClick = id;
        _padHeld = WidgetsNative.PadA;
        Paint();
        Assert.False(EquipmentOverlayVisit.Active);
        _padHeld = 0;
        Paint();  // let go: first the focus
        Assert.False(EquipmentBoxes.Current!.Focused);
        Step();
        Paint();
        Assert.True(EquipmentOverlayVisit.Active);
        _boxFocus = null;
    }

    // The gate the boxes send to, on the test's clock.
    private void WithGate(string? worn, params string[] ids)
    {
        WithBoxes(ids);
        PlayerStorageMirror.ReceiveSheet(_sheet = BoxSheet(3, worn, ids));
        EquipmentBoxes.Clock = () => _clock;
        EquipmentBoxes.Moves = new(() => new(ClientState.Remote, _menu.World, 0, new(1)), () => _clock, static (_, _, _, _) => false);
        Arm();
    }

    // Notes the slot the open page is at. The page draws only with its keyboard monitor and the capture's status.
    private void SeeThePage()
    {
        Functional();
        _manager.Render = (body, _, sheet, _, _, _) =>
        {
            body.Bind(sheet);
            _pageSlot = sheet.Slots[body.Slot].FullId;
        };
    }

    [Fact]
    public void NothingOfTheBoxesRunsUntilAModHasASlotOrWhileTheManagerIsOff()
    {
        WithBoxes("ring");
        var reads = 0;
        EquipmentPanel.CharacterTab = () => { ++reads; return (_menu.Generation, _menu.Frame); };
        PlayerStorageMirror.ReceiveSheet(_sheet = BoxSheet(3, null, []));
        Arm();
        Assert.Null(EquipmentBoxes.Current);
        Assert.Equal(0u, EquipmentBoxes.Demand + EquipmentBoxes.Capture);
        Assert.Empty(_boxes);
        Assert.Equal(0, reads);  // the menu is not even asked about

        EquipmentOverlayHost.Shutdown();  // the player switched the Equipment Manager off
        PlayerStorageMirror.ReceiveSheet(_sheet = BoxSheet(4, null, ["ring"]));
        EquipmentPanel.Tick(_screen);
        Paint();
        Assert.NotNull(EquipmentPanel.Current);  // the panel, as before
        Assert.Null(EquipmentBoxes.Current);
        Assert.Null(EquipmentBoxes.Drawn);
        Assert.Empty(_boxes);
        Assert.Equal(0u, EquipmentBoxes.Demand + EquipmentBoxes.Capture);
        var allocated = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 100; ++i) EquipmentBoxes.Draw(_ui);  // in every overlay frame
        Assert.Equal(allocated, GC.GetAllocatedBytesForCurrentThread());
    }

    [Fact]
    public void SwitchingTheManagerOnAndOffMovesTheSlotsBetweenThePanelAndTheBoxes()
    {
        WithBoxes("a");
        EquipmentOverlayHost.Shutdown();
        EquipmentPanel.Tick(_screen);
        Assert.NotNull(EquipmentPanel.Current);
        EquipmentOverlayHost.Install(() => _menu);
        EquipmentPanel.Tick(_screen);
        Assert.Null(EquipmentPanel.Current);
        Assert.NotNull(EquipmentBoxes.Current);
        Assert.Equal(1u, EquipmentBoxes.Demand);
        EquipmentOverlayHost.Shutdown();
        Assert.Null(EquipmentBoxes.Current);
    }

    [Fact]
    public void EachSlotHasABoxAndSlotsThatComeAndGoChangeThem()
    {
        WithBoxes(Numbered(10));
        Arm();
        Assert.Equal(new[] { "test:s0", "test:s1", "test:s2", "test:s3", "test:s4", "test:s5", "more" }, _boxes.ToArray());
        Assert.Contains("+4", FakeUiTable.Texts);
        Assert.NotNull(EquipmentBoxes.Drawn);

        PlayerStorageMirror.ReceiveSheet(_sheet = BoxSheet(3, null, ["s0"]));
        Paint();
        Assert.Equal(new[] { "test:s0" }, _boxes.ToArray());
        PlayerStorageMirror.ReceiveSheet(_sheet = BoxSheet(4, null, ["s0", "s1", "s2"]));
        Paint();
        Assert.Equal(new[] { "test:s0", "test:s1", "test:s2" }, _boxes.ToArray());
    }

    [Fact]
    public void TheCosmeticGlidersBoxOpensItsOwnSlotAndTheMoreBoxTheFirstSlotWithoutOne()
    {
        const string glider = "kiln:glider";
        EquipmentSheet Sheet(uint seq, params string[] ids)
        {
            var plain = BoxSheet(seq, null, ids);
            return plain with { Slots = [.. plain.Slots, new ExtraEquipmentSlotView(glider, "Cosmetic glider", "Appearance", new(11), default, 0, 0)] };
        }
        WithBoxes("s0");
        SeeThePage();
        PlayerStorageMirror.ReceiveSheet(_sheet = Sheet(3, Numbered(10)));
        Arm();
        Assert.Equal(new[] { "test:s0", "test:s1", "test:s2", "test:s3", "test:s4", glider, "test:s5", "more" }, _boxes.ToArray());
        Assert.Contains("+4", FakeUiTable.Texts);
        foreach (var (click, slot) in new[] { ("more", "test:s6"), (glider, glider) })
        {
            _boxClick = click;
            Paint();
            Step();
            Paint();
            Assert.True(EquipmentOverlayVisit.Active);
            PaintScreen(0, capture: true, 1920, 1080);
            Assert.Equal(slot, _pageSlot);
            EquipmentOverlayVisit.Cancel("test");
            Arm();
        }
        // nothing but the cosmetic glider
        PlayerStorageMirror.ReceiveSheet(_sheet = Sheet(4));
        Paint();
        Assert.Equal(new[] { glider }, _boxes.ToArray());
        Assert.Equal(new EquipmentPanel.Box(670, 655, 127, 127), EquipmentBoxes.Drawn);
    }

    [Fact]
    public void AClickOpensThePageAtTheBoxsSlotAndBackSelectsThatBoxAgain()
    {
        WithBoxes("a", "b", "c");
        SeeThePage();
        Arm();
        _boxClick = "test:b";
        Paint();
        Assert.False(EquipmentOverlayVisit.Active);
        Step();
        Paint();  // nothing held: the page opens
        Assert.True(EquipmentOverlayVisit.Active);
        PaintScreen(0, capture: true, 1920, 1080);
        Assert.Equal("test:b", _pageSlot);
        Paint();
        Assert.Empty(_boxes);  // under the page

        EquipmentOverlayVisit.Cancel("test");
        Step();
        Paint();
        Assert.Equal("test:b", EquipmentBoxes.Current!.Selected);
        Assert.Equal(0u, EquipmentBoxes.Capture);  // opened with the mouse: no focus to give back
        NoTransaction();
    }

    [Fact]
    public void TheMoreBoxOpensThePageAtTheFirstSlotWithoutABox()
    {
        WithBoxes(Numbered(10));
        SeeThePage();
        Arm();
        _boxClick = "more";
        Paint();
        Step();
        Paint();
        Assert.True(EquipmentOverlayVisit.Active);
        PaintScreen(0, capture: true, 1920, 1080);
        Assert.Equal("test:s6", _pageSlot);
        EquipmentOverlayVisit.Cancel("test");
    }

    [Fact]
    public void ASlotThatWentWhileThePageWasOpenLeavesNoBoxSelected()
    {
        WithBoxes("a", "b", "c");
        SeeThePage();
        Arm();
        _boxClick = "test:c";
        Paint();
        Step();
        Paint();
        Assert.True(EquipmentOverlayVisit.Active);
        PlayerStorageMirror.ReceiveSheet(_sheet = BoxSheet(3, null, ["a", "b"]));
        EquipmentOverlayVisit.Cancel("test");
        Step();
        Paint();
        Assert.Equal(new[] { "test:a", "test:b" }, _boxes.ToArray());
        Assert.Null(EquipmentBoxes.Current!.Selected);
    }

    [Fact]
    public void TheControllerGoesInAndOutOfTheBoxesAndIsBackOnTheSameOneAfterThePage()
    {
        WithBoxes("a", "b", "c");
        SeeThePage();
        _pad = true;
        Arm();
        PressPad(WidgetsNative.PadRStick);
        var visit = Assert.IsType<EquipmentPanel.Visit>(EquipmentBoxes.Current);
        Assert.True(visit.Focused);
        Assert.Equal(1u, EquipmentBoxes.Capture);
        Assert.Equal(1u, UiEngine.CaptureWanted());
        FakeUiTable.Pressed.Add(UiKey.GamepadB);  // out again: no trap
        Paint();
        FakeUiTable.Pressed.Clear();
        Assert.False(visit.Focused);
        Assert.Equal(0u, UiEngine.CaptureWanted());

        OpenWithThePad("test:b");
        PaintScreen(0, capture: true, 1920, 1080);
        Assert.Equal("test:b", _pageSlot);

        EquipmentOverlayVisit.Cancel("test");
        Step();
        Paint();
        Assert.True(EquipmentBoxes.Current!.Focused);
        Assert.Equal("test:b", EquipmentBoxes.Current!.Selected);
    }

    [Fact]
    public void APlayerWhoTookTheMouseOnThePageGetsNoControllerFocusBack()
    {
        WithBoxes("a", "b");
        SeeThePage();
        _pad = true;
        Arm();
        OpenWithThePad("test:b");
        _pad = false;
        EquipmentOverlayVisit.Cancel("test");
        Step();
        Paint();
        Assert.Equal("test:b", EquipmentBoxes.Current!.Selected);
        Assert.False(EquipmentBoxes.Current!.Focused);
        Assert.Equal(0u, UiEngine.CaptureWanted());
    }

    [Fact]
    public void TheRightStickWithAnotherButtonIsLeftToThePlayersShortcut()
    {
        WithBoxes("a");
        _pad = true;
        Arm();
        var visit = EquipmentBoxes.Current!;
        foreach (var last in new[] { WidgetsNative.PadRStick, WidgetsNative.PadX })  // either may come up first
        {
            _padHeld = WidgetsNative.PadRStick;
            Paint();
            _padHeld = WidgetsNative.PadRStick | WidgetsNative.PadX;
            Paint();
            PressPad(last);
            Assert.False(visit.Focused);
        }
        PressPad(WidgetsNative.PadRStick);  // alone it is the boxes' again
        Assert.True(visit.Focused);
    }

    [Fact]
    public void ASlotThatGoesWhileThePadIsOnItLeavesThePadOnTheFirstBox()
    {
        WithBoxes("a", "b", "c");
        _pad = true;
        Arm();
        PressPad(WidgetsNative.PadRStick);
        Paint();
        _boxFocus = "test:c";
        Paint();
        Assert.Equal("test:c", EquipmentBoxes.Current!.Selected);
        _boxFocus = null;
        var placed = new List<int>();
        FakeUiTable.OnFocusKeyboardHere = _ => placed.Add(_boxes.Count);  // before the box with this index
        PlayerStorageMirror.ReceiveSheet(_sheet = BoxSheet(3, null, ["a", "b"]));
        Paint();
        Assert.True(EquipmentBoxes.Current!.Focused);
        Assert.Equal(new[] { 0 }, placed.ToArray());
    }

    [Fact]
    public void HoldingAForLongStillOpensThePageWhenItIsLetGo()
    {
        WithBoxes("a");
        SeeThePage();
        EquipmentBoxes.Clock = () => _clock;
        _pad = true;
        Arm();
        _padHeld = WidgetsNative.PadA;
        _boxClick = "test:a";
        Paint();
        _clock += 3000;
        Paint();
        Assert.False(EquipmentOverlayVisit.Active);
        _padHeld = 0;
        Step();
        Paint();
        Assert.True(EquipmentOverlayVisit.Active);
        EquipmentOverlayVisit.Cancel("test");
    }

    [Fact]
    public void TheMouseBelongsToTheGameBesideTheBoxesAndNoBoxIsOnTheGamesItemTooltip()
    {
        WithBoxes("a", "b", "c");  // a and b side by side, c under b
        Arm();
        (_x, _y) = (180, 890);     // left of c, inside the rectangle around the three
        Paint();
        Assert.Equal(3, _boxes.Count);
        Assert.NotEqual(0u, _windowFlags & ImGuiFlags.NoMouseInputs);
        (_x, _y) = (300, 700);     // on b
        Paint();
        Assert.Equal(0u, _windowFlags & ImGuiFlags.NoMouseInputs);

        _popup = UiNative.PopupTooltip;
        _popupRects = 1;
        _popupAt = new() { X = 250, Y = 600, Width = 400, Height = 200 };
        Paint();
        Assert.Equal(new[] { "test:a", "test:c" }, _boxes.ToArray());
        Assert.NotEqual(0u, _windowFlags & ImGuiFlags.NoMouseInputs);  // the pointer is on the tooltip, not on b
        EquipmentBoxes.Current!.Focus(true);  // the player is in the boxes: all of them
        Paint();
        Assert.Equal(3, _boxes.Count);
    }

    [Fact]
    public void WithoutTheGamesCanvasThereIsNoBoxAndNothingHoldsTheInput()
    {
        WithBoxes("a");
        _pad = true;
        Arm();
        PressPad(WidgetsNative.PadRStick);
        Assert.Equal(1u, UiEngine.CaptureWanted());
        EquipmentBoxes.GameScale = static () => new(1, 1, 1, 1, 1, 1920, 1080, false);
        Paint();
        Assert.Empty(_boxes);
        Assert.Null(EquipmentBoxes.Drawn);
        Assert.Equal(0u, UiEngine.CaptureWanted());
        EquipmentBoxes.GameScale = static () => new(1, 1, 1, 1, 1, 1920, 1080, true);
        Paint();
        Assert.Single(_boxes);
    }

    [Fact]
    public void AQuestionOfTheGamesClosesTheBoxesAndNothingMovesUnderIt()
    {
        WithGate("a", "a");
        FakeConfirm.Install();
        UiConfirm.ResetForTests();
        UiKeyDispatch.ResetForTests();
        ConfirmPanel.ResetForTests();
        try
        {
            Assert.Single(_boxes);
            FakeConfirm.Ask(TestContext.Current.CancellationToken);
            Assert.True(UiConfirm.GameDialogUp);
            _boxRight = "test:a";
            Paint();
            Assert.Empty(_boxes);
            Assert.Empty(_picks);
            Step();
            Assert.Null(EquipmentBoxes.Current);
            FakeConfirm.Deliver(UiConfirm.No);
            UiKeyDispatch.Drain();
            Step();
            Assert.NotNull(EquipmentBoxes.Current);
        }
        finally
        {
            ConfirmPanel.ResetForTests();
            UiConfirm.ResetForTests();
            UiKeyDispatch.ResetForTests();
            FakeConfirm.Free();
        }
    }

    [Fact]
    public void TwoQuickRightClicksSendOneMoveAndThePlayerReadsThatNoAnswerCame()
    {
        const string waiting = "Waiting for the server…", none = "The server didn't answer. Try again.";
        WithGate("a", "a", "b");
        _boxRight = "test:a";
        Paint();
        _boxRight = "test:a";
        Paint();
        Assert.Equal(new EquipmentPick(9, 3, 0, -1), Assert.Single(_picks));
        for (var i = 0; i < 9; ++i, _clock += 500)
        {
            Paint();
            Assert.Contains(waiting, FakeUiTable.Texts);
        }
        _clock += 500;  // five seconds
        Paint();
        Assert.Contains(none, FakeUiTable.Texts);
        _clock += 2500;
        Paint();
        Assert.Contains(none, FakeUiTable.Texts);  // long enough to read it
        _clock += 2000;
        Paint();
        Assert.DoesNotContain(none, FakeUiTable.Texts);
        Assert.Single(_picks);
    }

    [Theory]
    [InlineData(ItemsStatus.NoRoom, "No room in your backpack. Free a slot first.")]
    [InlineData(ItemsStatus.Refused, "The server refused this move.")]
    public void ThePlayerReadsWhyAnItemStaysOn(ItemsStatus answer, string text)
    {
        WithGate("a", "a", "b");
        _boxRight = "test:a";
        Paint();
        Assert.Single(_picks);
        PlayerStorageMirror.ReceiveSheet(_sheet = BoxSheet(4, "a", ["a", "b"]) with { Result = answer });
        Paint();
        Assert.Contains(text, FakeUiTable.Texts);
    }

    [Fact]
    public void TheLineStaysOffTheGamesSlotsBesideItAndOffTheMiddleBelowThem()
    {
        const string hint = "Press the right stick to reach these slots.";
        WithBoxes("a");  // one box, in the row of the game's tool slots, which begin at 394
        _pad = true;
        Arm();
        Assert.Contains(hint, FakeUiTable.Texts);
        var line = Assert.IsType<UiRect>(_front);
        Assert.True(line.Y >= 655 + 127 && line.X + line.Width < 394, line.ToString());

        PlayerStorageMirror.ReceiveSheet(_sheet = BoxSheet(3, null, ["a", "b", "c"]));  // c is in the last row
        Paint();
        Assert.Contains(hint, FakeUiTable.Texts);
        line = Assert.IsType<UiRect>(_front);
        Assert.True(line.Y >= 827 + 127 && line.Y + line.Height <= 1080 && line.X + line.Width <= 960 - 160 + .01f, line.ToString());
    }

    [Fact]
    public void ARightClickTakesAnItemOffThroughThePagesMoveGate()
    {
        WithBoxes("a", "b");
        PlayerStorageMirror.ReceiveSheet(_sheet = BoxSheet(3, "a", ["a", "b"]));
        var said = new List<string>();
        EquipmentBoxes.Moves = new(() => new(ClientState.Remote, _menu.World, 0, new(1)),
            static () => Environment.TickCount64, static (_, _, _, _) => false, (_, message) => said.Add(message));
        Arm();
        _boxRight = "test:b";  // empty: nothing to take off
        Paint();
        Assert.Empty(_picks);
        _boxRight = "test:a";
        Paint();
        Assert.Equal(new EquipmentPick(9, 3, 0, -1), Assert.Single(_picks));

        PlayerStorageMirror.ReceiveSheet(_sheet = BoxSheet(4, null, ["a", "b"]));  // the server's answer
        _boxRight = "test:a";
        Paint();
        Assert.Single(_picks);  // off already

        // the menu went: no box, so no move
        PlayerStorageMirror.ReceiveSheet(_sheet = BoxSheet(5, "a", ["a", "b"]));
        _menu = _menu with { Generation = 0 };
        _boxRight = "test:a";
        Paint();
        Assert.Null(EquipmentBoxes.Current);
        Assert.Single(_picks);
    }

    [Fact]
    public void APanelBesideThePageLeavesTheBoxesTheTwoRowsBelowForThatFrame()
    {
        WithBoxes(Numbered(10));
        Arm();
        Assert.Equal(7, _boxes.Count);
        EquipmentBoxes.PanelBeside(_ui.FrameNumber);
        Paint();
        Assert.Equal(4, _boxes.Count);
        Paint();  // the panel is gone
        Assert.Equal(7, _boxes.Count);
    }
}
