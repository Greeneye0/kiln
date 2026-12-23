// SPDX-License-Identifier: MIT
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Kiln;
using Kiln.FakeUi;
using Xunit;

#pragma warning disable KILNX033

namespace UiInventoryTestSuite;

[Collection(UiSerial.Name)]
public sealed unsafe class EquipmentPanelTests
{
    private static EquipmentSheet Accessories(uint view = 8, uint seq = 12, bool worn = false) => new(view, seq,
        [new("test:light", "Lantern", "Accessories", new(11), worn ? new(12) : default, worn ? 1 : 0, 0)],
        worn ? [] : [new(new(12), 1, 0, 1)], ItemsStatus.Done);

    private sealed class Panel : IStorageMirrorLink, IDisposable
    {
        private readonly Func<(ulong Generation, ulong Frame)>? _reader = EquipmentPanel.CharacterTab;
        private readonly Func<GameScreen> _screenReader = EquipmentPanel.CurrentScreen;
        private readonly Action? _changed = PlayerStorageMirror.SheetChanged;
        internal ulong Tab = 7;
        internal ulong? MenuFrame;
        internal GameScreen Screen = GameScreen.None with { State = GameUiState.Play, Hud = HudScreen.Character, Frame = 41 };
        internal readonly List<EquipmentPick> Picks = [];

        public Panel()
        {
            PlayerStorageMirror.ResetForTests();
            PlayerStorageMirror.UseLinkForTests(this);
            PlayerStorageMirror.SheetChanged = EquipmentPanel.SheetChanged;
            EquipmentPanel.CurrentScreen = () => Screen;
            EquipmentPanel.CharacterTab = () => Tab == 0 ? default : (Tab, MenuFrame ?? Screen.Frame);
            PlayerStorageMirror.ReceiveSheet(Accessories());
        }

        internal EquipmentPanel.Visit Focus()
        {
            EquipmentPanel.Tick(Screen);
            var visit = Assert.IsType<EquipmentPanel.Visit>(EquipmentPanel.Current);
            Assert.Equal(EquipmentPanel.MenuCheck.Confirmed, EquipmentPanel.Check(visit, Screen, true, out _));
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
            EquipmentPanel.Draw(new UiDraw());  // the overlay's next frame: no visit, so no place (EquipmentPanel.Drawn)
            EquipmentPanel.CharacterTab = _reader;
            EquipmentPanel.CurrentScreen = _screenReader;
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
        var sheet = Assert.IsType<EquipmentSheet>(PlayerStorageMirror.Sheet);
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
        Assert.False(EquipmentPanel.TryPick(first, sheet, 0, 0, p.Screen, true));
        p.Tab = 7;
        EquipmentPanel.Tick(p.Screen);
        var again = Assert.IsType<EquipmentPanel.Visit>(EquipmentPanel.Current);
        Assert.NotSame(first, again);
        Assert.Equal(0, again.FocusFrames);
        Assert.Equal(0u, EquipmentPanel.Capture);
        Assert.Equal(1u, EquipmentPanel.Demand);
        Assert.Empty(p.Picks);
    }

    [Theory]
    [InlineData(HudScreen.PlayerCrafting)]
    [InlineData(HudScreen.Backpack)]
    [InlineData(HudScreen.Character)]
    public void ReturningFromCraftingWaitsForTheLastCraftingFrameThenReopensOnCharacter(HudScreen opener)
    {
        using var p = new Panel();
        var sheet = Assert.IsType<EquipmentSheet>(PlayerStorageMirror.Sheet);
        p.Screen = p.Screen with { Hud = opener };
        var old = p.Focus();
        p.Tab = 0;
        p.Screen = p.Screen with { Frame = 42, Crafting = new CraftingScreen(false, 0, 0, false) };
        EquipmentPanel.Tick(p.Screen);
        Closed();

        // game.cpp retains the last crafting draw for the next two UI frames.
        p.Tab = 7;
        for (ulong frame = 43; frame <= 44; ++frame)
        {
            p.Screen = p.Screen with { Frame = frame };
            EquipmentPanel.Tick(p.Screen);
            Closed();
            Assert.False(EquipmentPanel.TryPick(old, sheet, 0, 0, p.Screen, true));
        }
        p.Screen = p.Screen with { Frame = 45, Crafting = null };
        EquipmentPanel.Tick(p.Screen);
        var reopened = Assert.IsType<EquipmentPanel.Visit>(EquipmentPanel.Current);
        Assert.NotSame(old, reopened);
        Assert.Equal(0u, EquipmentPanel.Capture);
        Assert.False(EquipmentPanel.TryPick(old, sheet, 0, 0, p.Screen, true));
        Assert.Empty(p.Picks);
        Assert.True(EquipmentPanel.TryPick(p.Focus(), sheet, 0, 0, p.Screen, true));
        Assert.Single(p.Picks);
    }

    // The Character page's controls and numbers, in the game's canvas units from the canvas' centre, measured on the
    // picture of kiln#408 (3838x2158, the game's default UI scale); the page is three centred columns of fixed width
    // (docs/re/game-ui.md "The Character page's layout"). (left, top, right, bottom)
    private static readonly (float L, float T, float R, float B)[] CharacterPage =
    [
        (-616, -402, -445, 70),   // left stat labels and numbers
        (-567, -402, -302, 416),  // left slots
        (302, -402, 590, 416),    // right slots and armour numbers
        (434, -242, 889, 418),    // level bar, All Attributes, buffs, Status details
        (-130, 410, 130, 440),    // Customize Appearance
    ];

    private static void MissesThePage(float w, float h, float gameScale, float kilnSize, bool fromGame)
    {
        var aspect = w / h / (16f / 9);
        float canvasW = 1920 * gameScale * Math.Max(1, aspect), canvasH = 1080 * gameScale * Math.Max(1, 1 / aspect);
        var ppu = Math.Min(w / (1920 * gameScale), h / (1080 * gameScale));
        var game = fromGame
            ? new UiScaleInfo(ppu * kilnSize, ppu, 1 / gameScale, kilnSize, 1, canvasW, canvasH, true)
            : new UiScaleInfo(1, 1, 1, 1, 1, 1920, 1080, false); // what UiGameLook.Scale says without the theme
        var box = EquipmentPanel.Place(w, h, ppu * kilnSize, game, slots: 1);
        var at = $"{w}x{h}, game UI {gameScale}, Kiln size {kilnSize}: {box}";
        Assert.True(box.X >= 0 && box.Y >= 80 * ppu && box.X + box.W <= w && box.Y + box.H <= h, at);
        Assert.True(box.W >= Math.Min(316 * kilnSize, 160) * ppu - .01f && box.H >= 300 * ppu * Math.Min(1, kilnSize), at);
        // "Close", bottom right
        Assert.True(box.X + box.W < w - 120 * ppu || box.Y + box.H < h - 60 * ppu, at);
        foreach (var (l, t, r, b) in CharacterPage)
        {
            float left = w / 2 + l * ppu, top = h / 2 + t * ppu, right = w / 2 + r * ppu, bottom = h / 2 + b * ppu;
            Assert.True(box.X + box.W <= left || box.X >= right || box.Y + box.H <= top || box.Y >= bottom,
                $"{at} covers ({l}, {t}, {r}, {b})");
        }
    }

    [Theory]
    [InlineData(1280, 720)]    // 16:9
    [InlineData(1920, 1080)]
    [InlineData(2560, 1440)]
    [InlineData(3838, 2158)]   // the report's
    [InlineData(1280, 800)]    // 16:10
    [InlineData(1920, 1200)]
    [InlineData(2560, 1600)]
    [InlineData(2560, 1080)]   // 21:9
    [InlineData(3440, 1440)]
    [InlineData(3840, 1080)]   // 32:9
    [InlineData(5120, 1440)]
    [InlineData(1024, 768)]    // 4:3
    [InlineData(1600, 1200)]
    [InlineData(1280, 1024)]   // 5:4
    public void ThePanelCoversNoneOfTheCharacterPage(float w, float h)
    {
        // the game's UI scale as a canvas factor: above 1 the game draws smaller, under 1 larger
        foreach (var gameScale in new[] { 1.25f, 1f, .9f, .85f })
            foreach (var kilnSize in new[] { .5f, .8f, 1f, 1.5f, 2f })
                MissesThePage(w, h, gameScale, kilnSize, fromGame: true);
        MissesThePage(w, h, 1, 1, fromGame: false);
    }

    [Fact]
    public void ThePanelStandsAtTheLeftEdgeAndGoesUnderTheStatLabelsOnlyWhenTheStripIsGone()
    {
        static EquipmentPanel.Box At(float canvasW, float canvasH, float w, float h) =>
            EquipmentPanel.Place(w, h, w / canvasW, new(w / canvasW, w / canvasW, 1, 1, 1, canvasW, canvasH, true), 1);

        // 1080p: 8 units in from the left, centred, 640 units short of the middle
        Assert.Equal(new EquipmentPanel.Box(8, 330, 312, 420), At(1920, 1080, 1920, 1080));
        // room to spare: its usual width
        Assert.Equal(316, At(2580, 1080, 3440, 1440).W / (3440f / 2580), 3);
        // the game's UI 20% larger: no strip; the lower left, under the labels and left of the slots at 768 - 567
        var low = At(1536, 864, 1920, 1080);
        Assert.Equal(10, low.X, 3);
        Assert.Equal((432 + 80) * 1.25f, low.Y, 3);
        Assert.Equal(1080 - 10, low.Y + low.H, 3);
        Assert.Equal(185 * 1.25f, low.W, 3);
        Assert.True(low.X + low.W < (768 - 567) * 1.25f);
    }

    [Fact]
    public void AnOddCanvasOrShapeNeverMovesThePanelOffTheScreenOrTurnsItsSizeOver()
    {
        static UiScaleInfo Game(float w, float h, bool from = true) => new(1, 1, 1, 1, 1, w, h, from);
        // no game canvas yet, or a broken one: the place the default canvas gives, so nothing jumps when it arrives
        var normal = EquipmentPanel.Place(1920, 1080, 1, Game(1920, 1080), 1);
        foreach (var odd in new[] { Game(1920, 1080, false), Game(0, 0), Game(float.NaN, 1080), Game(1920, float.NaN), Game(-1, 1080) })
            Assert.Equal(normal, EquipmentPanel.Place(1920, 1080, 1, odd, 1));
        // the canvas of another window shape (a resize: the game's last frame is of the old one), and absurd ones
        foreach (var (w, h) in new[] { (1920f, 1080f), (800f, 1200f), (3840f, 1080f), (320f, 200f), (1f, 1f) })
            foreach (var (cw, ch) in new[] { (1920f, 1080f), (3840f, 1080f), (1920f, 2880f), (1300f, 731f), (100f, 100f) })
            {
                var b = EquipmentPanel.Place(w, h, Math.Min(w / 1920, h / 1080), Game(cw, ch), 40);
                Assert.True(b.W > 0 && b.H > 0 && b.X >= 0 && b.Y >= 0 && b.X + b.W <= w && b.Y + b.H <= h, $"{w}x{h} on {cw}x{ch}: {b}");
            }
    }

    [Fact]
    public void TheReturnButtonTakesItsShortLabelWhenTheWholeOneWouldBeCut()
    {
        Assert.Equal("Return to backpack", EquipmentPanel.ReturnLabel(181, 248, 1));    // Kiln size 1 at 16:9
        Assert.Equal("Return", EquipmentPanel.ReturnLabel(272, 216, 1.5f));             // size 1.5: the strip is as wide
        Assert.Equal("Return to backpack", EquipmentPanel.ReturnLabel(272, 311, 1.5f)); // with the padding, just
        Assert.Equal("Return", EquipmentPanel.ReturnLabel(272, 310, 1.5f));
    }

    private static uint _hover, _capture, _demand;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Hover(uint n) => _hover = n;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Capture(uint n) => _capture = n;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Demand(uint n) => _demand = n;

    [Fact]
    public unsafe void LeavingCharacterOrEmptyingSheetReleasesNativeHoverAndCaptureCountsWithoutADraw()
    {
        var previous = Backend.Current;
        _hover = _capture = _demand = 0;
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

            p.Tab = 7;
            p.Focus();
            active = (_hover, _capture, _demand);
            PlayerStorageMirror.ReceiveSheet(Accessories(view: 9, seq: 1)); // cross-view replacement
            Assert.Equal(active, (_hover + 1, _capture + 1, _demand + 1));

            p.Focus();
            active = (_hover, _capture, _demand);
            PlayerStorageMirror.ReceiveSheet(Accessories(view: 9, seq: 2) with { Slots = [] }); // empty sheet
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
        foreach (var off in new[] { GameScreen.None, p.Screen with { Frame = 0 },
            p.Screen with { Hud = HudScreen.InGame },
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
        EquipmentPanel.CharacterTab = () => throw new InvalidOperationException();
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
        var sheet = Assert.IsType<EquipmentSheet>(PlayerStorageMirror.Sheet);
        var first = p.Focus();
        p.Tab = 0; // after Tick, before Draw
        Assert.Equal(EquipmentPanel.MenuCheck.Closed, EquipmentPanel.Check(first, p.Screen, true, out _));
        Closed();
        p.Tab = 7;
        var second = p.Focus();
        var drag = second.DragKind(sheet, true);
        p.Tab = 0; // after Draw admission, just before a click or a drop
        Assert.False(EquipmentPanel.TryPick(second, sheet, 0, 0, p.Screen, true));
        Closed();
        p.Tab = 7;
        EquipmentPanel.Tick(p.Screen);
        var current = Assert.IsType<EquipmentPanel.Visit>(EquipmentPanel.Current);
        // The kind delivered to the native drop target must also be different.
        Assert.NotEqual(UiDragKinds.Of("", drag), UiDragKinds.Of("", current.DragKind(sheet, true)));
        Assert.NotEqual(UiDragKinds.Of("", second.DragKind(sheet, false)), UiDragKinds.Of("", current.DragKind(sheet, false)));
        Assert.False(EquipmentPanel.TryPick(second, sheet, 0, 0, p.Screen, true));
        foreach (var (pad, mouse) in new[] { (PadButtons.RightStick, true), (PadButtons.A, false),
            (PadButtons.None, true), (PadButtons.None, false) })
        {
            current.Input(pad, mouse);
            Assert.False(EquipmentPanel.TryPick(current, sheet, 0, 0, p.Screen, true));
            Assert.Equal(0u, EquipmentPanel.Capture);
        }
        Assert.Empty(p.Picks);
        current.Input(PadButtons.A, false);
        Assert.True(EquipmentPanel.TryPick(current, sheet, 0, 0, p.Screen, true));
        p.Tab = 0;
        EquipmentPanel.Tick(p.Screen);
        Closed();
        Assert.Equal(new EquipmentPick(8, 12, 0, 0), Assert.Single(p.Picks));
    }

    [Fact]
    public void PriorityZeroToNinetyFrameSkewKeepsVisitAliveWhileBlockingUnconfirmedPicks()
    {
        using var p = new Panel();
        var sheet = Assert.IsType<EquipmentSheet>(PlayerStorageMirror.Sheet);
        // Priority 0 runs UiTick on frame 42 while kiln.map's priority 90 still holds frame 41.
        p.Screen = p.Screen with { Frame = 42 };
        p.MenuFrame = 41;
        EquipmentPanel.Tick(p.Screen);
        var visit = Assert.IsType<EquipmentPanel.Visit>(EquipmentPanel.Current);
        Assert.Equal(1u, EquipmentPanel.Demand);

        // Render thread lands before priority 90 finishes: InFlight keeps the visit alive but blocks arming/picks.
        Assert.Equal(EquipmentPanel.MenuCheck.InFlight, EquipmentPanel.Check(visit, p.Screen, true, out var inflightSheet));
        Assert.Same(sheet, inflightSheet);
        Assert.Same(visit, EquipmentPanel.Current);
        visit.Input(PadButtons.RightStick, false, confirmed: false);
        Assert.False(visit.Armed);
        Assert.False(visit.Focused);
        Assert.False(EquipmentPanel.TryPick(visit, sheet, 0, 0, p.Screen, true));
        Assert.Same(visit, EquipmentPanel.Current);
        Assert.Empty(p.Picks);

        // Priority 90 publishes frame 42: visit arms, focuses, and keeps focus across a later frame 43 priority-0 overlap.
        p.MenuFrame = 42;
        visit.Input(PadButtons.None, false);
        visit.Input(PadButtons.RightStick, false);
        visit.Selected = "test:light";
        Assert.True(visit.Focused);
        p.Screen = p.Screen with { Frame = 43 };
        Assert.Equal(EquipmentPanel.MenuCheck.InFlight, EquipmentPanel.Check(visit, p.Screen, true, out _));
        Assert.Same(visit, EquipmentPanel.Current);
        Assert.True(visit.Focused);
        Assert.Equal("test:light", visit.Selected);
        Assert.Equal(1u, EquipmentPanel.Capture);
        Assert.False(EquipmentPanel.TryPick(visit, sheet, 0, 0, p.Screen, true));
        Assert.Same(visit, EquipmentPanel.Current);

        // CheckLive retries CharacterTab once on frame-1 lag: if priority 90 just caught up to 43, it confirms immediately.
        var menuReads = 0;
        EquipmentPanel.CharacterTab = () => ++menuReads == 1 ? (7ul, 42ul) : (7ul, 43ul);
        Assert.Equal(EquipmentPanel.MenuCheck.Confirmed, EquipmentPanel.CheckLive(visit, true, out _));
        Assert.Equal(2, menuReads);

        // If priority 90 caught up with a tab switch (Journal -> default), CheckLive closes immediately.
        menuReads = 0;
        EquipmentPanel.CharacterTab = () => ++menuReads == 1 ? (7ul, 42ul) : default;
        Assert.Equal(EquipmentPanel.MenuCheck.Closed, EquipmentPanel.CheckLive(visit, true, out _));
        Closed();

        // Reverse skew: UI thread advances from frame 43 to 44 between reading screen and reading menu.
        p.Screen = p.Screen with { Frame = 43 };
        p.MenuFrame = 43;
        EquipmentPanel.CharacterTab = () => (7ul, p.MenuFrame!.Value);
        var second = p.Focus();
        var screenReads = 0;
        EquipmentPanel.CurrentScreen = () => p.Screen with { Frame = ++screenReads == 1 ? 43ul : 44ul };
        EquipmentPanel.CharacterTab = () => (7ul, 44ul);
        Assert.Equal(EquipmentPanel.MenuCheck.Confirmed, EquipmentPanel.CheckLive(second, true, out _));
        Assert.Same(second, EquipmentPanel.Current);
        Assert.True(second.Focused);
        Assert.Equal(2, screenReads);

        // Reverse skew where the newly finished frame 44 opened a popup MUST close immediately.
        screenReads = 0;
        EquipmentPanel.CurrentScreen = () => p.Screen with { Frame = ++screenReads == 1 ? 43ul : 44ul, PopupOpen = screenReads > 1 };
        Assert.Equal(EquipmentPanel.MenuCheck.Closed, EquipmentPanel.CheckLive(second, true, out _));
        Closed();

        // Stale map state (2 frames behind) or stale direct screen (menu ahead of screen) closes immediately.
        EquipmentPanel.CurrentScreen = () => p.Screen;
        EquipmentPanel.CharacterTab = () => (7ul, p.MenuFrame!.Value);
        var third = p.Focus();
        p.MenuFrame = 41; // screen is 43 -> 2 frames behind
        Assert.Equal(EquipmentPanel.MenuCheck.Closed, EquipmentPanel.Check(third, p.Screen, true, out _));
        Closed();
        p.MenuFrame = 43;
        var fourth = p.Focus();
        p.MenuFrame = 44; // ahead of direct screen 43
        Assert.Equal(EquipmentPanel.MenuCheck.Closed, EquipmentPanel.Check(fourth, p.Screen, true, out _));
        Closed();
        p.MenuFrame = 41; // 2 frames behind on Tick too
        EquipmentPanel.Tick(p.Screen);
        Closed();
    }

    [Fact]
    public void SameViewRevisionPreservesFocusWhileRejectingStalePicksAndCrossViewOrEmptyClosesImmediately()
    {
        using var p = new Panel();
        var seq12 = Assert.IsType<EquipmentSheet>(PlayerStorageMirror.Sheet);
        var visit = p.Focus();
        visit.Selected = "test:light";

        PlayerStorageMirror.ReceiveSheet(Accessories(seq: 11)); // older packet ignored
        Assert.Same(visit, EquipmentPanel.Current);
        Assert.Same(seq12, PlayerStorageMirror.Sheet);

        // Same-View seq update (e.g. after equip/unequip or backpack update) keeps visit/focus/selection alive,
        // while rejecting picks and drags from the superseded revision.
        var seq13 = Accessories(seq: 13);
        PlayerStorageMirror.ReceiveSheet(seq13);
        Assert.Same(visit, EquipmentPanel.Current);
        Assert.True(visit.Focused);
        Assert.Equal(1u, EquipmentPanel.Demand);
        Assert.Equal(1u, EquipmentPanel.Capture);
        Assert.Equal("test:light", visit.Selected);
        Assert.NotEqual(UiDragKinds.Of("", visit.DragKind(seq12, true)), UiDragKinds.Of("", visit.DragKind(seq13, true)));
        Assert.False(EquipmentPanel.TryPick(visit, seq12, 0, 0, p.Screen, true));
        Assert.True(EquipmentPanel.TryPick(visit, seq13, 0, 0, p.Screen, true));
        Assert.Equal(new EquipmentPick(8, 13, 0, 0), Assert.Single(p.Picks));

        // Cross-View replacement (new server session/world) retires visit immediately without Tick or Draw.
        var view9 = Accessories(view: 9, seq: 1);
        PlayerStorageMirror.ReceiveSheet(view9);
        Closed();
        Assert.False(EquipmentPanel.TryPick(visit, seq13, 0, 0, p.Screen, true));
        Assert.False(EquipmentPanel.TryPick(visit, view9, 0, 0, p.Screen, true));

        // Menu reopen (new generation) retires the predecessor on Check/TryPick and opens fresh unfocused visit on Tick.
        var second = p.Focus();
        p.Tab++;
        Assert.False(EquipmentPanel.TryPick(second, view9, 0, 0, p.Screen, true));
        Closed();
        Assert.False(EquipmentPanel.TryPick(p.Focus(), view9, 0, 0, p.Screen with { PopupOpen = true }, true));
        Closed();
        Assert.False(EquipmentPanel.TryPick(p.Focus(), view9, 0, 0, p.Screen, false));
        Closed();

        // Empty sheet retires immediately without Draw and stays closed on Tick.
        p.Focus();
        PlayerStorageMirror.ReceiveSheet(Accessories(view: 9, seq: 2) with { Slots = [] });
        Closed();
        EquipmentPanel.Tick(p.Screen);
        Closed();

        // Null sheet (WorldStopping / disconnect) retires immediately.
        PlayerStorageMirror.ReceiveSheet(Accessories(view: 10, seq: 1));
        p.Focus();
        PlayerStorageMirror.WorldStopping();
        Closed();
        Assert.Single(p.Picks);
    }

    private static readonly List<uint> BegunFlags = [];
    private static int _focusNextCalls, _showFocusCalls, _dragSourceCalls, _dropTargetCalls;
    private static UiNative.Pointer _fakePointer;
    private static WidgetsNative.Input _fakeWidgetsInput;
    private static (float X, float Y, float W, float H) _fakeWindowRect;
    private static string? _fakeDropPayload;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte DrawBegin(NativeStr title, byte* open, uint flags) { BegunFlags.Add(flags); return 1; }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void DrawFocusNext() => _focusNextCalls++;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void DrawShowFocus() => _showFocusCalls++;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void DrawWindowRect(float* x, float* y, float* w, float* h)
    {
        *x = _fakeWindowRect.X; *y = _fakeWindowRect.Y; *w = _fakeWindowRect.W; *h = _fakeWindowRect.H;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte DrawPointer(UiNative.Pointer* p)
    {
        if (p->Size < (uint)sizeof(UiNative.Pointer)) return 0;
        var sz = p->Size;
        *p = _fakePointer;
        p->Size = sz;
        return 1;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte DrawDragSource(NativeStr kind, byte* payload, nuint len, NativeStr preview)
    {
        _dragSourceCalls++;
        return 0;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte DrawDropTarget(NativeStr kind, byte* buf, nuint cap, nuint* len)
    {
        _dropTargetCalls++;
        if (_fakeDropPayload == null) return 0;
        var bytes = Encoding.UTF8.GetBytes(_fakeDropPayload);
        bytes.AsSpan(0, Math.Min(bytes.Length, (int)cap)).CopyTo(new Span<byte>(buf, (int)cap));
        *len = (nuint)bytes.Length;
        return 1;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int DrawWidgetsGetInput(WidgetsNative.Input* i)
    {
        if (i->Size < (uint)sizeof(WidgetsNative.Input)) return 1;
        var sz = i->Size;
        *i = _fakeWidgetsInput;
        i->Size = sz;
        return 0;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint DrawItemSlot(NativeStr id, ulong image, uint rarity, uint flags, NativeStr error) => 0;

    [Fact]
    public unsafe void DrawGuardsWindowNavUnarmedDragTargetsAndEdgeTriggeredOutsideClick()
    {
        var previous = Backend.Current;
        var dragTable = (UiNative.TableDrag*)NativeMemory.AllocZeroed((nuint)sizeof(UiNative.TableDrag));
        var widgetsTable = (WidgetsNative.Table3*)NativeMemory.AllocZeroed((nuint)sizeof(WidgetsNative.Table3));
        try
        {
            FakeUiTable.Install();
            ref var t = ref FakeUiTable.Table->Base.Base.Base;
            t.Begin = &DrawBegin;
            t.SetNextWindowFocus = &DrawFocusNext;
            t.WindowRect = &DrawWindowRect;
            dragTable->PointerFn = &DrawPointer;
            dragTable->DragSource = &DrawDragSource;
            dragTable->DropTarget = &DrawDropTarget;
            UiNative.DragOverride = dragTable;

            widgetsTable->V2.V1.Header = new ServiceHeader { Size = (uint)sizeof(WidgetsNative.Table3), Version = 1 };
            widgetsTable->V2.V1.GetInput = &DrawWidgetsGetInput;
            widgetsTable->V2.V1.ItemSlot = &DrawItemSlot;
            widgetsTable->ShowFocus = &DrawShowFocus;
            FakeUiTable.Other[WidgetsNative.Service] = (nint)widgetsTable;

            Backend.Current = new FakeUiTable.Backend();
            UiNative.ResetForTests();
            WidgetsNative.ResetForTests();
            UiWidgets.ResetBackForTests();

            BegunFlags.Clear();
            _focusNextCalls = _showFocusCalls = _dragSourceCalls = _dropTargetCalls = 0;
            _fakeWindowRect = (1000, 200, 300, 400);
            _fakePointer = new UiNative.Pointer { Flags = UiNative.PointerValid, X = 1100, Y = 300, Held = 0 };
            _fakeWidgetsInput = new WidgetsNative.Input { Flags = WidgetsNative.InputLive | WidgetsNative.InputPadConnected };
            _fakeDropPayload = "0"; // would pick immediately if DropTarget ran!

            var ui = new UiDraw { Frame = new UiNative.Frame { Width = 1920, Height = 1080, DpiScale = 1f, Number = 1 } };
            using var p = new Panel();
            EquipmentPanel.Tick(p.Screen);
            var visit = Assert.IsType<EquipmentPanel.Visit>(EquipmentPanel.Current);

            // Frame 1 (unarmed neutral frame): NoFocusOnAppearing | NoNav, and ZERO DragSource/DropTarget calls.
            EquipmentPanel.Draw(ui);
            Assert.True((BegunFlags[^1] & (ImGuiFlags.NoFocusOnAppearing | ImGuiFlags.NoNav)) ==
                        (ImGuiFlags.NoFocusOnAppearing | ImGuiFlags.NoNav));
            Assert.Equal(0, _dragSourceCalls);
            Assert.Equal(0, _dropTargetCalls);
            Assert.Empty(p.Picks);

            // A minimised window: nothing is drawn, and the visit goes on.
            var begun = BegunFlags.Count;
            foreach (var (w, h) in new[] { (0f, 0f), (1920f, 0f), (float.NaN, 1080f) })
            {
                var small = new UiDraw { Frame = ui.Frame with { Width = w, Height = h } };
                EquipmentPanel.Draw(small);
            }
            Assert.Equal(begun, BegunFlags.Count);
            Assert.Same(visit, EquipmentPanel.Current);

            // Frame 2 (in-flight priority-0..90 skew): still renders cleanly without closing, ZERO DragSource/DropTarget/picks.
            p.Screen = p.Screen with { Frame = 42 };
            p.MenuFrame = 41;
            ui.Frame = ui.Frame with { Number = 2 };
            EquipmentPanel.Draw(ui);
            Assert.Same(visit, EquipmentPanel.Current);
            Assert.Equal(0, _dragSourceCalls);
            Assert.Equal(0, _dropTargetCalls);
            Assert.Empty(p.Picks);

            // Frame 3 (confirmed, RightStick pressed): arms, focuses, clears NoNav/NoFocusOnAppearing, calls FocusNextWindow.
            p.MenuFrame = 42;
            _fakeDropPayload = null;
            _fakeWidgetsInput.PadHeld = WidgetsNative.PadRStick;
            ui.Frame = ui.Frame with { Number = 3 };
            EquipmentPanel.Draw(ui);
            Assert.True(visit.Focused);
            Assert.Equal(0u, BegunFlags[^1] & (ImGuiFlags.NoFocusOnAppearing | ImGuiFlags.NoNav));
            Assert.Equal(1, _focusNextCalls);
            Assert.Equal(0, _showFocusCalls);
            Assert.True(_dragSourceCalls > 0);
            Assert.True(_dropTargetCalls > 0);

            // Frame 4 (still focused, Left held inside window): ShowFocus runs.
            _fakeWidgetsInput.PadHeld = 0;
            _fakePointer = new UiNative.Pointer { Flags = UiNative.PointerValid, X = 1100, Y = 300, Held = 1u };
            ui.Frame = ui.Frame with { Number = 4 };
            EquipmentPanel.Draw(ui);
            Assert.Equal(1, _showFocusCalls);
            Assert.True(visit.Focused);

            // Frame 5 (continuing drag outside window rect): edge-triggered outside click MUST NOT drop focus mid-drag.
            _fakePointer = new UiNative.Pointer { Flags = UiNative.PointerValid, X = 50, Y = 50, Held = 1u };
            ui.Frame = ui.Frame with { Number = 5 };
            EquipmentPanel.Draw(ui);
            Assert.True(visit.Focused);

            // Release outside, then fresh Right-click outside: MUST drop focus.
            _fakePointer = new UiNative.Pointer { Flags = UiNative.PointerValid, X = 50, Y = 50, Held = 0u };
            ui.Frame = ui.Frame with { Number = 6 };
            EquipmentPanel.Draw(ui);
            Assert.True(visit.Focused);
            _fakePointer = new UiNative.Pointer { Flags = UiNative.PointerValid, X = 50, Y = 50, Held = 2u }; // Right
            ui.Frame = ui.Frame with { Number = 7 };
            EquipmentPanel.Draw(ui);
            Assert.False(visit.Focused);
            Assert.Equal(0u, EquipmentPanel.Capture);

            // Re-focus, then MouseBack drops focus; retired visit cannot re-focus.
            _fakePointer = new UiNative.Pointer { Flags = UiNative.PointerValid, X = 1100, Y = 300, Held = 0u };
            _fakeWidgetsInput.PadHeld = WidgetsNative.PadRStick;
            ui.Frame = ui.Frame with { Number = 8 };
            EquipmentPanel.Draw(ui);
            Assert.True(visit.Focused);
            _fakeWidgetsInput.PadHeld = 0;
            FakeUiTable.Pressed.Add((UiKey)UiDraw.KeyMouseBack);
            ui.Frame = ui.Frame with { Number = 9 };
            EquipmentPanel.Draw(ui);
            FakeUiTable.Pressed.Clear();
            Assert.False(visit.Focused);

            // Retired visit cannot take focus.
            p.Tab = 0;
            EquipmentPanel.Tick(p.Screen);
            Closed();
            visit.Focus(true);
            Assert.False(visit.Focused);
            Assert.Equal(0u, EquipmentPanel.Capture);
        }
        finally
        {
            FakeUiTable.Pressed.Clear();
            UiNative.DragOverride = null;
            Backend.Current = previous;
            UiNative.ResetForTests();
            WidgetsNative.ResetForTests();
            UiWidgets.ResetBackForTests();
            FakeUiTable.Free();
            NativeMemory.Free(dragTable);
            NativeMemory.Free(widgetsTable);
        }
        Assert.Null(EquipmentPanel.Drawn);  // its place went with it: the tests of the panels beside the game's slots read it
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
        var visit = new EquipmentPanel.Visit(sheet.View, 1);
        var kind = visit.DragKind(sheet, true);
        Assert.NotEqual(kind, visit.DragKind(sheet, false));
        Assert.NotEqual(kind, visit.DragKind(sheet with { Seq = 13 }, true));
        Assert.NotEqual(kind, visit.DragKind(sheet with { View = 2 }, true));
        Assert.Contains($".{sheet.View}.{sheet.Seq}.", kind);
    }
}
