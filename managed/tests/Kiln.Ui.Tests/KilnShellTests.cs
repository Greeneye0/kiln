// SPDX-License-Identifier: MIT
// The Kiln shell without a game (KilnShell.cs, ShellLegacyPages.cs): where its header, rail, work area and hint bar go at
// 1920x1080, 3440x1440 and 3840x2160 (DESIGN.md "Canvas and backdrop": 72-unit insets, a 254-unit rail, a 1992-unit bounded
// work area with the world showing at the sides of an ultrawide display); the scale giving way on a small canvas; the
// window thread's keys (Q / E, Escape as Back only with the native Back claim, letters for the pages, nothing while closed,
// typing or with a modifier); every section has a page today (today's pages until the page lanes land).
using Xunit;

#pragma warning disable KILNX033 // the redesign's experimental surface

namespace Kiln.KilnShellTests;

public sealed class LayoutTests
{
    private static readonly UiTokens T = UiGameLook.Tokens;  // Kiln's defaults (no kiln.ui.theme in tests)

    private static void Near(float expected, float actual) => Assert.Equal(expected, actual, 2);

    [Fact]
    public void At1080pTheShellIsThePlatesPixelForPixel()
    {
        var l = ShellLayout.Compute(1920, 1080, 1, T);
        Near(1, l.Scale);
        Near(72, l.Inset);
        Assert.Equal(new PageRect(0, 0, 1920, 112), l.Header);
        Assert.Equal(new PageRect(0, 996, 1920, 84), l.Footer);
        // plate 01: the rail from 72 to 326, 154 to 958; the work area from 356 to 1848
        Assert.Equal(new PageRect(72, 154, 254, 804), l.Rail);
        Assert.Equal(new PageRect(356, 154, 1492, 804), l.Content);
    }

    [Fact]
    public void AnUltrawideDisplayCentresTheBoundedWorkArea()
    {
        // 3440x1440 at 4/3 pixels per unit: a 2580-unit canvas, 294 units of world at each side (plate 07)
        var l = ShellLayout.Compute(3440, 1440, 4f / 3, T);
        Near(294 * 4f / 3, l.Inset);
        Near(294 * 4f / 3, l.Rail.X);
        Near(3440 - 294 * 4f / 3, l.Content.Right);
        Near(1992 * 4f / 3, l.Content.Right - l.Rail.X);
        Near(3440, l.Header.Width);  // the bars stay full width
        Near(84 * 4f / 3, l.Footer.Height);
    }

    [Fact]
    public void FourKIsTheSameLayoutAtTwiceThePixels()
    {
        var a = ShellLayout.Compute(1920, 1080, 1, T);
        var b = ShellLayout.Compute(3840, 2160, 2, T);
        Assert.Equal(new PageRect(a.Rail.X * 2, a.Rail.Y * 2, a.Rail.Width * 2, a.Rail.Height * 2), b.Rail);
        Assert.Equal(new PageRect(a.Content.X * 2, a.Content.Y * 2, a.Content.Width * 2, a.Content.Height * 2), b.Content);
    }

    [Theory]
    // odd displays at the game's pixels per unit (and a large Kiln size): nothing negative, nothing overlapping
    [InlineData(1280, 720, 1280f / 1920)]
    [InlineData(1366, 768, 1366f / 1920)]
    [InlineData(2560, 1080, 1)]
    [InlineData(5120, 1440, 4f / 3)]
    [InlineData(1920, 1080, 1.4f)]
    [InlineData(3840, 2160, 2.5f)]
    [InlineData(800, 600, 800f / 1920)]
    [InlineData(320, 200, 1)]
    [InlineData(1, 1, 1)]
    public void OddDisplaysGiveNoNegativeOrOverlappingRectangles(float w, float h, float scale)
    {
        var l = ShellLayout.Compute(w, h, scale, T);
        foreach (var r in new[] { l.Header, l.Footer, l.Rail, l.Content })
            Assert.True(r.Width >= 0 && r.Height >= 0, $"{r} at {w}x{h}");
        Assert.True(l.Rail.Y >= l.Header.Bottom - 0.01f && l.Rail.Bottom <= l.Footer.Y + 0.01f);
        Assert.True(l.Content.Y >= l.Header.Bottom - 0.01f && l.Content.Bottom <= l.Footer.Y + 0.01f);
        Assert.True(l.Content.X >= l.Rail.Right - 0.01f);
        // the rail's rows (and its profile, when shown) stay inside the rail
        var (k, profile) = ShellLayout.RailFit(l.Rail.Height / l.Scale, ShellNav.Count, developer: true);
        Assert.InRange(k, 0, 1);
        var used = (ShellLayout.RailTop + ShellNav.Count * ShellLayout.RailRow + ShellLayout.RailDeveloper) * k +
                   (profile ? ShellLayout.RailProfile : 0);
        Assert.True(used <= l.Rail.Height / l.Scale + 0.01f, $"{used} units in a {l.Rail.Height / l.Scale}-unit rail");
    }

    [Fact]
    public void TheRailKeepsItsRowsAndProfileAt1080pAndGivesWayOnAShortCanvas()
    {
        const int six = 6;  // Kiln's own rows in the main menu (plate 01); Commands joins them in a world
        Assert.Equal((1f, true), ShellLayout.RailFit(804, six, true));  // plate 01
        Assert.Equal((1f, true), ShellLayout.RailFit(804, six + 1, true));  // in a world, with Commands
        // a Kiln size of 1.2 at 1080p (a 900-unit canvas): the rows fit, the profile has no room
        var (k, profile) = ShellLayout.RailFit(900 - 154 - 122, six, true);
        Assert.Equal(1f, k);
        Assert.False(profile);
        // the smallest canvas (720 units): the rows get shorter so the last one ends at the rail's foot
        (k, profile) = ShellLayout.RailFit(444, six, true);
        Assert.False(profile);
        Assert.Equal(444, (ShellLayout.RailTop + six * ShellLayout.RailRow + ShellLayout.RailDeveloper) * k, 2);
        Assert.Equal((0f, false), ShellLayout.RailFit(0, six, true));
    }

    [Theory]
    // a large Kiln size on a small display: the canvas keeps the shell's minimum
    [InlineData(1920, 1080, 1.5f, 1.5f)]
    [InlineData(1280, 720, 1.5f, 1f)]
    [InlineData(1920, 1200, 1f, 1f)]
    [InlineData(1920, 1080, 0f, 1f)]  // no scale known: the display rule
    public void TheScaleGivesWayToTheMinimumCanvas(float w, float h, float asked, float expected)
    {
        Near(expected, ShellLayout.Fit(w, h, asked));
        var l = ShellLayout.Compute(w, h, asked, T);
        Assert.True(w / l.Scale >= ShellLayout.MinCanvasWidth - 0.01f);
        Assert.True(h / l.Scale >= ShellLayout.MinCanvasHeight - 0.01f);
        Assert.True(l.Content.Width > 0);
    }

    [Theory]
    [InlineData(120, 163, 26)]   // every name fits: the size it always was
    [InlineData(163, 163, 26)]
    [InlineData(175, 163, 24)]   // a language with a longer name ("Configuración"): every row a little smaller, a whole unit
    [InlineData(400, 163, 20)]   // never tiny: a name longer than that is cut with "…"
    public void TheRailsTextGivesWayToItsLongestName(float widest, float room, float expected) =>
        Assert.Equal(expected, KilnShell.RailTextFor(widest, room));
}

public sealed class KeyTests : IDisposable
{
    public void Dispose() => KilnShell.SetForTests(false);

    private const uint Q = 0x51, E = 0x45, S = 0x53, Esc = 0x1B;

    [Fact]
    public void QAndEStepTheSectionsAndAreTheShells()
    {
        KilnShell.SetForTests(open: true);
        Assert.True(KilnShell.Key(E, KeyMods.None, down: true, repeat: false, pad: false));
        Assert.True(KilnShell.Key(E, KeyMods.None, true, false, false));
        Assert.True(KilnShell.Key(Q, KeyMods.None, true, false, false));
        Assert.False(KilnShell.Key(E, KeyMods.None, down: false, repeat: false, pad: false));  // a release
        Assert.False(KilnShell.Key(E, KeyMods.None, true, repeat: true, pad: false));           // a held key's repeat
        Assert.False(KilnShell.Key(E, KeyMods.Ctrl, true, false, false));                       // Ctrl+E is not E
        var (steps, letters) = KilnShell.TakeQueuedForTests();
        Assert.Equal(1, steps);
        Assert.NotEqual(0, letters & (1 << ('E' - 'A')));
        Assert.NotEqual(0, letters & (1 << ('Q' - 'A')));
    }

    [Fact]
    public void NothingIsTakenWhileClosedOrWhileThePageHoldsTheKeys()
    {
        KilnShell.SetForTests(open: false);
        Assert.False(KilnShell.Key(E, KeyMods.None, true, false, false));
        KilnShell.SetForTests(open: true, holdKeys: true);
        Assert.False(KilnShell.Key(Q, KeyMods.None, true, false, false));
        Assert.Equal((0, 0), KilnShell.TakeQueuedForTests());
    }

    [Fact]
    public void EscapeAndThePadAreReadFromImGuiNotTakenHere()
    {
        // kiln.ui leaves Escape and B to the shell while it claims Back; the hook must not take them (UiEngine closes the top
        // screen on Escape only while the menu is closed), so nothing acts twice
        KilnShell.SetForTests(open: true);
        Assert.False(KilnShell.Key(Esc, KeyMods.None, true, false, false));
        Assert.False(KilnShell.Key(E, KeyMods.None, true, false, pad: true));
        Assert.Equal((0, 0), KilnShell.TakeQueuedForTests());
    }

    [Fact]
    public void OtherLettersReachThePagesWithoutBeingTaken()
    {
        KilnShell.SetForTests(open: true);
        Assert.False(KilnShell.Key(S, KeyMods.None, true, false, false));
        Assert.False(KilnShell.Key(0x70 /* F1 */, KeyMods.None, true, false, false));
        var letters = KilnShell.TakeQueuedForTests().Letters;
        Assert.Equal(1 << ('S' - 'A'), letters);
        var ctx = new ShellPageContext(new ShellNav());
        ctx.SetLetters(letters);
        Assert.True(ctx.Letter('s'));
        Assert.False(ctx.Letter('Q'));
        Assert.False(ctx.Letter('1'));
    }

    [Fact]
    public void APageThatHoldsTheKeysReadsNoLettersThatFrame()
    {
        var ctx = new ShellPageContext(new ShellNav());
        ctx.BeginFrame(ShellEntry.None);
        ctx.SetLetters(1 << ('S' - 'A'));
        Assert.True(ctx.Letter('S'));
        ctx.HoldKeys();  // a text field or a capture has the keyboard: S is typing, not the page's shortcut
        Assert.False(ctx.Letter('S'));
    }

    [Theory]
    [InlineData(0, "xbox")]
    [InlineData(1, "xbox")]
    [InlineData(2, "playstation")]
    [InlineData(3, "nintendoSwitch")]
    public void TheGlyphFamilyNamesTheGamesInputArt(int family, string field) =>
        Assert.Equal(field, KilnShell.GlyphField((UiGlyphFamily)family));
}

public sealed class PageTests
{
    [Fact]
    public void EverySectionHasAPageTodayAndItIsThatSections()
    {
        for (var i = 0; i < ShellNav.Count; i++)
        {
            var s = (ShellSection)i;
            var page = KilnShell.PageFor(s);
            Assert.Equal(s, page.Section);
            // a page lane's page when it landed (its partial method), else today's page hosts the section
            if (KilnShell.Provided(s) is { } provided) Assert.Same(provided, page);
            else Assert.IsType<ShellLegacyPage>(page);
        }
    }

    [Fact]
    public void ThePagesAreMadeOnceWhateverThreadAsksFirst()
    {
        // ShroudForge's key asks PageMods.Shows (so Provided) from its own thread while the render thread draws
        const int threads = 8;
        var seen = new IKilnPage?[threads][];
        using var start = new Barrier(threads);
        var workers = Enumerable.Range(0, threads).Select(t => new Thread(() =>
        {
            start.SignalAndWait();
            seen[t] = Enumerable.Range(0, ShellNav.Count).Select(i => KilnShell.Provided((ShellSection)i)).ToArray();
        })).ToArray();
        foreach (var w in workers) w.Start();
        foreach (var w in workers) w.Join();
        for (var i = 0; i < ShellNav.Count; i++)
            foreach (var row in seen)
                Assert.Same(KilnShell.Provided((ShellSection)i), row[i]);
        Assert.IsType<PageMods>(KilnShell.Provided(ShellSection.Mods));
    }

    [Fact]
    public void TodaysPagesLeaveBackToTheShellAndKnowNoTargets()
    {
        var ctx = new ShellPageContext(new ShellNav());
        var page = ShellLegacyPages.For(ShellSection.Settings);
        Assert.False(page.Back(ctx));
        Assert.False(page.Open("owner:kiln", ctx));
        Assert.Equal(0, page.Badge);
    }

    [Fact]
    public void ThePageContextsRequestsLastOneFrame()
    {
        var nav = new ShellNav();
        nav.Open();
        var ctx = new ShellPageContext(nav);
        ctx.BeginFrame(nav.TakeEntry());
        Assert.Equal(ShellEntry.Opened, ctx.Entry);
        ctx.HoldKeys();
        ctx.Go(ShellSection.Settings, "owner:flame-altars");
        ctx.Close();
        Assert.True(ctx.HoldsKeys);
        Assert.Equal((ShellSection.Settings, "owner:flame-altars"), ctx.Requested);
        Assert.True(ctx.CloseRequested);
        ctx.BeginFrame(nav.TakeEntry());
        Assert.Equal(ShellEntry.None, ctx.Entry);
        Assert.False(ctx.HoldsKeys);
        Assert.Null(ctx.Requested);
        Assert.False(ctx.CloseRequested);
    }

    [Fact]
    public void ThePageContextRoutesPushAndFocusThroughTheModel()
    {
        var nav = new ShellNav();
        nav.Open(ShellSection.Settings);
        var ctx = new ShellPageContext(nav);
        ctx.Focused("owner:kiln");
        ctx.Push("owner/kiln");
        Assert.Equal("owner/kiln", ctx.Route);
        Assert.True(ctx.WantsDefaultFocus());
        Assert.Equal(ShellBackStep.Popped, nav.Back(false, false));
        Assert.True(ctx.WantsFocus("owner:kiln"));
        Assert.Equal(12.5f, new ShellPageContext(nav) { Scale = 1.25f }.U(10), 3);
    }

    [Fact]
    public void AShellThatThrowsIsOffAndAsksForNoMoreFrames()
    {
        try
        {
            KilnShell.SetForTests(open: true);
            Assert.Equal(1u, KilnShell.Demand);
            KilnShell.TurnOff(new InvalidOperationException("test"));
            Assert.Equal(0u, KilnShell.Demand);  // kiln.ui would otherwise draw every frame for the rest of the session
            Assert.False(KilnShell.Visible);
            Assert.False(KilnShell.Nav.IsOpen);
            Assert.False(KilnShell.Key(0x45, KeyMods.None, true, false, false));  // E reaches the game's keys again
        }
        finally
        {
            KilnShell.ResetForTests();
        }
    }

    [Theory]
    [InlineData(1 /* Modal */, true)]
    [InlineData(2 /* Page */, true)]
    [InlineData(3 /* Popped */, true)]
    [InlineData(4 /* Close */, false)]
    [InlineData(0 /* None */, false)]
    public void OnlyAnUnwindingStepKeepsTheShellOpen(int step, bool unwound) => Assert.Equal(unwound, ShellNav.Unwound((ShellBackStep)step));
}

// Today's Mods page inside the shell holds the keys only while its search box has them: a search box no longer drawn (the
// player chose Kiln's settings or the menu entries in the engines column while typing) does not keep Escape, B, Q / E and
// LB / RB from the shell. Drawn through the real code against a fake kiln.ui table.
[Collection(Kiln.FakeUi.UiSerial.Name)]
public sealed class LegacyModsTypingTests : IDisposable
{
    private readonly IKilnBackend _previous;
    private readonly UiDraw _ui = new();

    public LegacyModsTypingTests()
    {
        _previous = Backend.Current;
        Kiln.FakeUi.FakeUiTable.Install();
        Backend.Current = new Kiln.FakeUi.FakeUiTable.Backend();
        UiNative.ResetForTests();
        // Typing also reads ShroudForge's text fields (and its shortcut capture) and the Server page: a field an earlier test of the
        // collection left active at a low frame number (this test's frames are 1 and 2), or a capture it ended a moment ago, would
        // read as typing here
        ShroudForgeUi.ResetForTests();
        UiEngine.ResetCaptureForTests();  // a ShroudForge shortcut capture an earlier test ended < 300 ms ago reads as typing
        _serverTyping = ServerSection.Typing;
        ServerSection.Typing = null;
        _ui.Frame.DpiScale = 1;
        _ui.Frame.Width = 1920;
        _ui.Frame.Height = 1080;
    }

    private readonly Func<ulong, bool>? _serverTyping;

    public void Dispose()
    {
        ServerSection.Typing = _serverTyping;
        ShroudForgeUi.ResetForTests();
        UiEngine.ResetCaptureForTests();
        Backend.Current = _previous;
        UiNative.ResetForTests();
        Kiln.FakeUi.FakeUiTable.Free();
    }

    [Fact]
    public void TheSearchBoxHoldsTheKeysOnlyWhileItIsDrawn()
    {
        var page = new ModManagerPage
        {
            Source = () => new CatalogSnapshot { Version = 1 },
            MenuSource = () => [new GameMenuRow(41, MenuLocation.PauseMenu, "Talents", "Some mod", false, false)],
        };
        Kiln.FakeUi.FakeUiTable.FieldLabel = "##kiln.search";
        Kiln.FakeUi.FakeUiTable.Item = new UiNative.Item { Active = 1 };  // the player types in the search box
        _ui.Frame.Number++;
        page.DrawSection(_ui, new PageRect(0, 0, 1800, 900), 1, ModManagerSection.Mods);
        Assert.True(page.Typing(_ui.Frame.Number));
        page.Filter = EngineFilter.Menus;  // and clicks the menu entries row: the search box goes
        _ui.Frame.Number++;
        page.DrawSection(_ui, new PageRect(0, 0, 1800, 900), 1, ModManagerSection.Mods);
        Assert.Equal(EngineFilter.Menus, page.Filter);
        Assert.False(page.Typing(_ui.Frame.Number));
    }

    [Fact]
    public void APressAKeyHoldsTheKeysOnEveryOfTodaysPages()
    {
        // the Keys tab's rebind or a mod's shortcut box waits: the Escape that cancels it (taken on the window thread, but in
        // ImGui's keys too) or the B it binds must not also be the shell's Back
        try
        {
            UiEngine.ArmCapture(new UiEngine.CaptureBox("test", (_, _, _) => UiEngine.CaptureResult.Done));
            foreach (var section in new[] { ShellSection.Keys, ShellSection.Conflicts })
            {
                var ctx = new ShellPageContext(new ShellNav()) { Content = new PageRect(356, 154, 1492, 804) };
                ctx.BeginFrame(ShellEntry.None);
                _ui.Frame.Number++;
                ShellLegacyPages.For(section).Draw(_ui, ctx);
                Assert.True(ctx.HoldsKeys, section.ToString());
            }
            UiEngine.ArmCapture(null);
            var free = new ShellPageContext(new ShellNav()) { Content = new PageRect(356, 154, 1492, 804) };
            free.BeginFrame(ShellEntry.None);
            ShellLegacyPages.For(ShellSection.Conflicts).Draw(_ui, free);
            Assert.False(free.HoldsKeys);
        }
        finally
        {
            UiEngine.ArmCapture(null);
        }
    }
}

// Who gets this frame's keys (KilnShell's Body and Input): a modal traps them, a page that holds the keys keeps Escape, B,
// Q / E and LB / RB, and the press that closed the game's error popup on the main-menu page is not Back too.
public sealed class ShellKeyTests
{
    private const int S = 1 << ('S' - 'A');

    [Fact]
    public void AModalKeepsLettersAndSectionKeysFromThePageAndStillAnswersBack()
    {
        Assert.Equal(0, ShellKeys.ForPage(S, modal: true));
        Assert.Equal(S, ShellKeys.ForPage(S, modal: false));
        var ctx = new ShellPageContext(new ShellNav());
        ctx.BeginFrame(ShellEntry.None);
        ctx.SetLetters(ShellKeys.ForPage(S, modal: true));
        Assert.False(ctx.Letter('S'));  // the page behind the confirmation does not open a mod's settings
        Assert.Equal(0, ShellKeys.Steps(queued: 2, lb: false, rb: true, hintClicked: false, modal: true, pageHolds: false));
        // Escape / B still reach the shell, and the modal takes them first (its safe choice)
        Assert.True(ShellKeys.Back(hintClicked: false, claimed: true, pageHeld: false, pageHolds: false, gameDialogWas: false,
            escape: true, padB: false));
        var nav = new ShellNav();
        nav.Open();
        Assert.Equal(ShellBackStep.Modal, nav.Back(modalTookIt: true, pageTookIt: false));
        Assert.True(nav.IsOpen);
    }

    [Theory]
    [InlineData(true, false)]  // held last frame: the field Escape left, the capture Escape or B cancelled
    [InlineData(false, true)]  // holds this frame: the letter board still shown
    public void APageThatHoldsTheKeysKeepsBackAndTheSectionKeys(bool held, bool holds)
    {
        Assert.False(ShellKeys.Back(false, true, held, holds, false, escape: true, padB: false));
        Assert.False(ShellKeys.Back(false, true, held, holds, false, escape: false, padB: true));
        // Q / E were not queued while the page held the keys last frame (KilnShell.Key); LB / RB and queued steps wait while it
        // holds them this frame
        if (holds) Assert.Equal(0, ShellKeys.Steps(1, lb: false, rb: true, hintClicked: false, modal: false, pageHolds: true));
        // the Back hint is a click: it still works
        Assert.True(ShellKeys.Back(hintClicked: true, true, held, holds, false, false, false));
    }

    [Fact]
    public void ThePressThatClosedTheGamesErrorPopupIsNotBack()
    {
        Assert.False(ShellKeys.Back(false, true, false, false, gameDialogWas: true, escape: true, padB: false));
        Assert.False(ShellKeys.Back(false, true, false, false, gameDialogWas: true, escape: false, padB: true));
        Assert.True(ShellKeys.Back(false, true, false, false, gameDialogWas: false, escape: false, padB: true));
    }

    [Fact]
    public void WithoutTheClaimKilnUiHasEscapeAndOnlyTheHintIsTheShells()
    {
        Assert.False(ShellKeys.Back(false, claimed: false, false, false, false, escape: true, padB: true));
        Assert.True(ShellKeys.Back(true, claimed: false, false, false, false, false, false));
    }

    [Fact]
    public void SectionStepsAddUp()
    {
        Assert.Equal(1, ShellKeys.Steps(queued: 1, lb: true, rb: false, hintClicked: true, modal: false, pageHolds: false));
        Assert.Equal(-2, ShellKeys.Steps(queued: -1, lb: true, rb: false, hintClicked: false, modal: false, pageHolds: false));
    }
}

// A game-look widget that had Esc / B (UiWidgets.HeldBack, noted by UiDraw's wrappers): a drop-down open, a field or a
// slider's number being typed in, a press held. Dear ImGui hands it the press at the frame's start (the list closes, the
// edit is cancelled); the shell then leaves Back and its section keys alone for that press, and the next press is its own.
// The real wrappers over a fake kiln.ui.widgets table that answers the result bits a test scripts; ShellKeys.Press is
// what KilnShell.Input runs.
[Collection(Kiln.FakeUi.UiSerial.Name)]
public sealed unsafe class WidgetBackTests : IDisposable
{
    private static uint _answer;

    [System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static uint Button(NativeStr id, NativeStr label, uint kind, float width, uint flags, NativeStr error) => _answer;

    [System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static uint Slider(NativeStr id, NativeStr label, float* v, float min, float max, float step, NativeStr format, uint flags,
        NativeStr error) => _answer;

    [System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static uint Dropdown(NativeStr id, NativeStr label, int* index, NativeStr* choices, uint count, uint flags, NativeStr error) =>
        _answer;

    [System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static uint TextField(NativeStr id, NativeStr label, byte* buf, nuint cap, NativeStr placeholder, uint flags, NativeStr error) =>
        _answer;

    private readonly IKilnBackend _previous;
    private readonly WidgetsNative.Table* _table;
    private readonly UiDraw _ui = new();
    private static readonly string[] Choices = ["Auto", "Xbox", "PlayStation"];

    public WidgetBackTests()
    {
        _previous = Backend.Current;
        Kiln.FakeUi.FakeUiTable.Install();
        _table = (WidgetsNative.Table*)System.Runtime.InteropServices.NativeMemory.AllocZeroed((nuint)sizeof(WidgetsNative.Table));
        _table->Header = new ServiceHeader { Size = (uint)sizeof(WidgetsNative.Table), Version = 1 };
        _table->Button = &Button;
        _table->Slider = &Slider;
        _table->Dropdown = &Dropdown;
        _table->TextField = &TextField;
        Kiln.FakeUi.FakeUiTable.Other[WidgetsNative.Service] = (nint)_table;
        Backend.Current = new Kiln.FakeUi.FakeUiTable.Backend();
        UiNative.ResetForTests();
        ThemeNative.ResetForTests();
        WidgetsNative.ResetForTests();
        _answer = 0;
        _ui.Frame.Number = 1000;  // past any frame another test noted widgets in
    }

    public void Dispose()
    {
        Backend.Current = _previous;
        UiNative.ResetForTests();
        ThemeNative.ResetForTests();
        WidgetsNative.ResetForTests();
        Kiln.FakeUi.FakeUiTable.Free();
        System.Runtime.InteropServices.NativeMemory.Free(_table);
    }

    // One frame: the page's widget answers `answer`, then the shell's keys run as KilnShell.Input runs them (claim held),
    // on `nav`. Returns the Back step taken (None: no Back).
    private ShellBackStep Frame(ShellNav nav, Action<UiDraw> widget, uint answer, bool escape = false, bool padB = false, bool rb = false,
        bool modal = false)
    {
        _ui.Frame.Number++;
        _answer = answer;
        widget(_ui);
        var (back, steps) = ShellKeys.Press(_ui.FrameNumber, pageHolds: false, pageHeld: false, modal, claimed: true, gameDialogWas: false,
            escape, padB, backClicked: false, queued: 0, lb: false, rb, stepClicked: false);
        if (steps != 0) nav.Step(steps);
        return back ? nav.Back(modalTookIt: modal, pageTookIt: false) : ShellBackStep.None;
    }

    private static ShellNav InAForm()
    {
        var nav = new ShellNav();
        nav.Open(ShellSection.Settings);
        nav.Push("owner/kiln");
        return nav;
    }

    private static void DropdownOf(UiDraw ui)
    {
        var i = 0;
        ui.Dropdown("Controller glyphs", ref i, Choices);
    }

    private static void FieldOf(UiDraw ui)
    {
        var text = "Springlands";
        ui.TextBox("Greeting", ref text);
    }

    [Fact]
    public void AnOpenDropDownTakesEscThenTheNextEscGoesBack()
    {
        var nav = InAForm();
        Assert.Equal(ShellBackStep.None, Frame(nav, DropdownOf, WidgetsNative.Active | WidgetsNative.Focused));  // the list is open
        // Esc: ImGui closed the list at the frame's start (the drop-down answers CANCELLED); RB in the same frame waits too
        Assert.Equal(ShellBackStep.None, Frame(nav, DropdownOf, WidgetsNative.Cancelled | WidgetsNative.Focused, escape: true, rb: true));
        Assert.Equal(ShellSection.Settings, nav.Section);
        Assert.Equal("owner/kiln", nav.Route);
        // the list is closed: the next Esc is the shell's
        Assert.Equal(ShellBackStep.Popped, Frame(nav, DropdownOf, WidgetsNative.Focused, escape: true));
        Assert.Equal("", nav.Route);
    }

    [Fact]
    public void PadBOnAnOpenDropDownClosesOnlyIt()
    {
        var nav = InAForm();
        Frame(nav, DropdownOf, WidgetsNative.Active);
        // the frame's widgets may not say CANCELLED (a click elsewhere closed it, the list drew no more): held last frame is enough
        Assert.Equal(ShellBackStep.None, Frame(nav, DropdownOf, 0, padB: true));
        Assert.Equal("owner/kiln", nav.Route);
        Assert.Equal(ShellBackStep.Popped, Frame(nav, DropdownOf, 0, padB: true));
    }

    [Fact]
    public void EscWhileTypingCancelsOnlyTheEdit()
    {
        var nav = InAForm();
        Frame(nav, FieldOf, WidgetsNative.Active | WidgetsNative.Focused);  // typing
        Frame(nav, FieldOf, WidgetsNative.Active | WidgetsNative.Focused | WidgetsNative.Changed);
        Assert.Equal(ShellBackStep.None, Frame(nav, FieldOf, WidgetsNative.Cancelled | WidgetsNative.Focused, escape: true));
        Assert.Equal("owner/kiln", nav.Route);
        Assert.Equal(ShellBackStep.Popped, Frame(nav, FieldOf, WidgetsNative.Focused, escape: true));
    }

    [Fact]
    public void ASlidersNumberFieldCancelledByBStaysInTheForm()
    {
        var nav = InAForm();
        static void SliderOf(UiDraw ui)
        {
            var v = 12f;
            ui.ValueSlider("Altar radius", ref v, 0, 64, 1);
        }
        Frame(nav, SliderOf, WidgetsNative.Active);  // the value is being typed
        Assert.Equal(ShellBackStep.None, Frame(nav, SliderOf, WidgetsNative.Cancelled, padB: true));
        Assert.Equal("owner/kiln", nav.Route);
    }

    [Fact]
    public void NothingIsHeldWithoutAWidgetThatHasTheKeys()
    {
        // a focused, hovered field that is not being typed in, a focused button: Back at once (the form, then the menu)
        var nav = InAForm();
        Assert.Equal(ShellBackStep.Popped, Frame(nav, FieldOf, WidgetsNative.Focused | WidgetsNative.Hovered, escape: true));
        Assert.Equal(ShellBackStep.Close, Frame(nav, ui => ui.ActionButton("Undo", UiButtonKind.Secondary), WidgetsNative.Focused, escape: true));
        // no widget at all this frame
        Assert.Equal(ShellBackStep.Close, Frame(nav, _ => { }, 0, escape: true));
    }

    [Fact]
    public void AHoldEndsWithTheFrameAfterIt()
    {
        var nav = InAForm();
        Frame(nav, DropdownOf, WidgetsNative.Active);
        _ui.Frame.Number++;  // a frame in which nothing drew a widget (the page showed something else)
        Assert.Equal(ShellBackStep.Popped, Frame(nav, _ => { }, 0, escape: true));
    }

    [Fact]
    public void AConfirmationsOwnWidgetsHoldTheirPressToo()
    {
        // the confirmation's button pressed and held: Esc cancels that press in ImGui, then the next Esc is the modal's Back
        var nav = InAForm();
        Frame(nav, ui => ui.ActionButton("Reset", UiButtonKind.Destructive), WidgetsNative.Active, modal: true);
        Assert.Equal(ShellBackStep.None, Frame(nav, ui => ui.ActionButton("Reset", UiButtonKind.Destructive), 0, escape: true, modal: true));
        Assert.Equal(ShellBackStep.Modal, Frame(nav, ui => ui.ActionButton("Reset", UiButtonKind.Destructive), 0, escape: true, modal: true));
        Assert.Equal("owner/kiln", nav.Route);
    }
}

/// <summary>GitHub kiln#182: Esc / B closes the Kiln menu on the first press wherever the controller's focus is; only something
/// open (a confirmation, a drop-down, a field being typed in, a dialog, a sub-page) takes a press first. Where the focus is
/// (the search box, the detail pane beside a list) is never a level of its own: the pages let Back through to the shell,
/// which then closes (or pops a sub-page). The pages' Back with kiln.ui.widgets here (a fake table), as KilnShell.DoBack
/// asks it.</summary>
[Collection(Kiln.FakeUi.UiSerial.Name)]
public sealed unsafe class FocusIsNoLevelTests : IDisposable
{
    private readonly IKilnBackend _previous;
    private readonly WidgetsNative.Table* _table;

    public FocusIsNoLevelTests()
    {
        _previous = Backend.Current;
        Kiln.FakeUi.FakeUiTable.Install();
        _table = (WidgetsNative.Table*)System.Runtime.InteropServices.NativeMemory.AllocZeroed((nuint)sizeof(WidgetsNative.Table));
        _table->Header = new ServiceHeader { Size = (uint)sizeof(WidgetsNative.Table), Version = 1 };
        Kiln.FakeUi.FakeUiTable.Other[WidgetsNative.Service] = (nint)_table;
        Backend.Current = new Kiln.FakeUi.FakeUiTable.Backend();
        UiNative.ResetForTests();
        ThemeNative.ResetForTests();
        WidgetsNative.ResetForTests();
    }

    public void Dispose()
    {
        CommandBrowser.Search = "";
        Backend.Current = _previous;
        UiNative.ResetForTests();
        ThemeNative.ResetForTests();
        WidgetsNative.ResetForTests();
        Kiln.FakeUi.FakeUiTable.Free();
        System.Runtime.InteropServices.NativeMemory.Free(_table);
    }

    // The page's context as the shell gives it after controller navigation (the focus cue shows).
    private static ShellPageContext Ctx(ShellSection section)
    {
        var nav = new ShellNav();
        nav.SetListed(section, true);  // Commands: on the rail in a world
        nav.Open(section);
        return new ShellPageContext(nav) { NavVisible = true };
    }

    [Fact]
    public void TheModsPageLetsBackThroughFromTheSearchBoxAndTheDetail()
    {
        Assert.True(UiWidgets.Available);
        var page = new PageMods();
        var ctx = Ctx(ShellSection.Mods);
        page.Library.Update(Kiln.PageModsTests.Fixture.Snap(Kiln.PageModsTests.Fixture.Mod("kiln", "flame-altars", "Flame Altars")),
            new Kiln.PageModsTests.FakeFacts());
        page.Library.SelectIndex(0);                         // a mod selected: its detail beside the list
        Assert.False(page.Back(ctx));
        page.Library.SetFilters("altar", page.Library.Engine, page.Library.Tab);
        page.SearchFocusedForTests();                        // the search box has the focus (not typed in) and a term
        Assert.False(page.Back(ctx));
        Assert.Equal("altar", page.Library.Search);          // the term stays (X / Square clears it, and Esc while typing)
        Assert.Equal(ShellBackStep.Close, ctx.Nav.Back(false, page.Back(ctx)));
    }

    [Fact]
    public void TheCommandsPageLetsBackThroughFromTheDetailAndTheSearchBox()
    {
        Assert.True(UiWidgets.Available);
        var page = new PageCommands();
        var ctx = Ctx(ShellSection.Commands);
        Assert.False(page.Back(ctx));
        CommandBrowser.Search = "tp";                        // a term in the search box
        Assert.False(page.Back(ctx));
        Assert.Equal("tp", CommandBrowser.Search);
        Assert.Equal(ShellBackStep.Close, ctx.Nav.Back(false, page.Back(ctx)));
    }
}

/// <summary>The shell tells a page it stopped being shown (IKilnPage.Hidden): another page in its place, the shell closed.</summary>
[Collection(Kiln.FakeUi.UiSerial.Name)]
public sealed class PageHiddenTests : IDisposable
{
    private sealed class Counting(ShellSection section) : IKilnPage
    {
        public int Hidden;
        public ShellSection Section => section;
        public int Badge => 0;
        public void Draw(UiDraw ui, ShellPageContext ctx) { }
        public bool Back(ShellPageContext ctx) => false;
        public void Hints(ShellHintList hints, ShellPageContext ctx) { }
        public bool Open(string target, ShellPageContext ctx) => false;
        void IKilnPage.Hidden() => Hidden++;
    }

    public PageHiddenTests() => KilnShell.ResetForTests();

    public void Dispose() => KilnShell.ResetForTests();

    [Fact]
    public void APageIsToldOnceWhenAnotherTakesItsPlaceOrTheShellCloses()
    {
        var mods = new Counting(ShellSection.Mods);
        var settings = new Counting(ShellSection.Settings);
        KilnShell.Showing(settings);
        KilnShell.Showing(settings);  // drawn again: still shown
        Assert.Equal(0, settings.Hidden);
        KilnShell.Showing(mods);      // a section switch
        Assert.Equal(1, settings.Hidden);
        KilnShell.Showing(null);      // the shell closed
        Assert.Equal((1, 1), (settings.Hidden, mods.Hidden));
        KilnShell.Showing(null);
        Assert.Equal((1, 1), (settings.Hidden, mods.Hidden));
    }

    [Fact]
    public void TheClosingMotionDoesNotShowThePageAgain()
    {
        var settings = new Counting(ShellSection.Settings);
        var mods = new Counting(ShellSection.Mods);
        KilnShell.Drawing(settings, interactive: true);   // open on Settings
        KilnShell.Showing(null);                          // closed (CloseNow): told once
        Assert.Equal(1, settings.Hidden);
        KilnShell.Drawing(settings, interactive: false);  // the closing motion draws it a few frames more
        KilnShell.Drawing(settings, interactive: false);
        KilnShell.Drawing(mods, interactive: true);       // opened again, on Mods: Settings was not shown since
        Assert.Equal(1, settings.Hidden);
        KilnShell.Showing(null);                          // closed, or turned off
        Assert.Equal((1, 1), (settings.Hidden, mods.Hidden));
    }
}

// The production open, close and page-draw paths over fake kiln.ui: a section's fallback lasts only until the next open.
[Collection(Kiln.FakeUi.UiSerial.Name)]
public sealed class PageFaultTests : IDisposable
{
    private const System.Reflection.BindingFlags PrivateStatic = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
    private readonly IKilnBackend _previous = Backend.Current;
    private readonly Kiln.FakeUi.FakeUiTable.Backend _backend = new();
    private readonly UiDraw _ui = new();
    private readonly IKilnPage?[] _pages;
    private readonly IKilnPage? _previousPage;
    private readonly bool[] _faulted, _previousFaults;

    public PageFaultTests()
    {
        Kiln.FakeUi.FakeUiTable.Install();
        Backend.Current = _backend;
        UiNative.ResetForTests();
        KilnShell.ResetForTests();
        _ = KilnShell.Provided(ShellSection.Settings);  // make the pages before substituting this test's section page
        _pages = (IKilnPage?[])typeof(KilnShell).GetField("_pages", PrivateStatic)!.GetValue(null)!;
        _previousPage = _pages[(int)ShellSection.Settings];
        _faulted = (bool[])typeof(KilnShell).GetField("Faulted", PrivateStatic)!.GetValue(null)!;
        _previousFaults = (bool[])_faulted.Clone();
        Array.Clear(_faulted);
    }

    public void Dispose()
    {
        _pages[(int)ShellSection.Settings] = _previousPage;
        _previousFaults.CopyTo(_faulted, 0);
        KilnShell.ResetForTests();
        Backend.Current = _previous;
        UiNative.ResetForTests();
        Kiln.FakeUi.FakeUiTable.Free();
    }

    // Exercise the actual lifecycle methods without drawing the shell's unrelated header, rail and footer.
    private static void Call(string name, params object?[] args)
    {
        try { typeof(KilnShell).GetMethod(name, PrivateStatic)!.Invoke(null, args); }
        catch (System.Reflection.TargetInvocationException e) when (e.InnerException is { } inner)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(inner);
            throw;
        }
    }

    private int Logged()
    {
        lock (_backend.Logs) return _backend.Logs.Count(l => l.Contains("Settings page threw", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(1)]  // a one-off failure: the page draws again after closing and reopening
    [InlineData(2)]  // it throws again: fall back and log once again, not every frame of that open
    public void A_faulted_section_is_retried_on_menu_reopen_and_logs_once_per_open(int failures)
    {
        var page = new ThrowingPage(failures);
        _pages[(int)ShellSection.Settings] = page;
        var other = KilnShell.PageFor(ShellSection.Mods);
        for (var opening = 0; opening <= failures; opening++)
        {
            Call("OpenNow", opening * 1000.0, MenuHost.Standalone);
            KilnShell.Nav.Go(ShellSection.Settings);
            Assert.Same(page, KilnShell.PageFor(ShellSection.Settings));
            KilnShell.Nav.Push("owner:lantern-keeper");
            Call("DrawPage", _ui, KilnShell.PageFor(ShellSection.Settings), ShellSection.Settings);
            Assert.Equal(opening + 1, page.Draws);
            if (opening < failures)
            {
                var fallback = Assert.IsType<ShellLegacyPage>(KilnShell.PageFor(ShellSection.Settings));
                Assert.Equal("", KilnShell.Nav.Route);  // the existing in-frame fallback forgets the failed page's routes
                for (var frame = 0; frame < 180; frame++)
                    Assert.Same(fallback, KilnShell.PageFor(ShellSection.Settings));
                // A second fault reported later in this same frame still must not log again.
                Call("PageFault", ShellSection.Settings, page, "Hints", new InvalidOperationException("still broken"));
                Assert.Equal(opening + 1, Logged());
            }
            else
            {
                Assert.Same(page, KilnShell.PageFor(ShellSection.Settings));
                Assert.Equal("owner:lantern-keeper", KilnShell.Nav.Route);
                Assert.Equal(failures, Logged());
            }
            Assert.Same(other, KilnShell.PageFor(ShellSection.Mods));
            Call("CloseNow", opening * 1000.0 + 500, false);
            Assert.False(KilnShell.Nav.IsOpen);
        }
    }

    private sealed class ThrowingPage(int failures) : IKilnPage
    {
        public int Draws;
        public ShellSection Section => ShellSection.Settings;
        public int Badge => 0;
        public void Draw(UiDraw ui, ShellPageContext ctx)
        {
            Draws++;
            if (Draws <= failures) throw new InvalidOperationException("the section failed while drawing");
        }
        public bool Back(ShellPageContext ctx) => false;
        public void Hints(ShellHintList hints, ShellPageContext ctx) { }
        public bool Open(string target, ShellPageContext ctx) => false;
    }
}
