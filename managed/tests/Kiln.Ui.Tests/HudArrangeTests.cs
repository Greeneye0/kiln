// SPDX-License-Identifier: MIT
// The arrange mode's brain (HudArrangeController.cs) and the HUD page's rules (PageHudModel.cs, HudLease.cs) with a fake lease:
// picking and dragging with the grab offset, clamping, snapping and Alt's bypass, wheel and key scaling and the limits, nudges,
// hidden entries, entries without a rectangle, the dirty and discard flow, and what the page says when something is not
// available. No game.
using Kiln.FakeUi;
using Xunit;

#pragma warning disable KILNX033 // the redesign's experimental surface

namespace Kiln.HudArrangeTests;

/// <summary>A lease that edits a table of entries the way the real one's draft would show them next frame.</summary>
internal sealed class FakeLease : IHudLease
{
    public readonly Dictionary<string, HudEntry> Table = new(StringComparer.Ordinal);
    public readonly List<string> Calls = [];
    public bool Held = true, ApplyWorks = true;
    public bool Applied, Cancelled;

    public FakeLease(params HudEntry[] entries)
    {
        foreach (var e in entries) Table[e.Key] = e;
    }

    public IReadOnlyList<HudEntry> Entries => [.. Table.Values];

    public bool IsActive => Held;

    private bool Edit(HudEntry e, Func<HudEntry, HudEntry> change)
    {
        if (!Held || !Table.TryGetValue(e.Key, out var cur)) return false;
        Table[e.Key] = change(cur);
        return true;
    }

    public bool MoveTo(HudEntry entry, float x, float y)
    {
        Calls.Add($"move {entry.Id} {x:0.##} {y:0.##}");
        return Edit(entry, c => c with { Rect = c.Rect with { X = x, Y = y }, Layout = c.Layout with { OffsetX = x, OffsetY = y } });
    }

    public bool Resize(HudEntry entry, float scale)
    {
        Calls.Add($"resize {entry.Id} {scale:0.##}");
        return entry.Resizable && Edit(entry, c => c with { Layout = c.Layout with { Scale = scale } });
    }

    public bool SetHidden(HudEntry entry, bool hidden)
    {
        Calls.Add($"hidden {entry.Id} {hidden}");
        return Edit(entry, c => c with { Layout = c.Layout with { Hidden = hidden } });
    }

    public bool Reset(HudEntry entry)
    {
        Calls.Add($"reset {entry.Id}");
        return Edit(entry, c => c with { Layout = c.Defaults });
    }

    public bool ResetAll()
    {
        Calls.Add("reset-all");
        foreach (var k in Table.Keys.ToArray()) Table[k] = Table[k] with { Layout = Table[k].Defaults };
        return Held;
    }

    public bool Apply()
    {
        Calls.Add("apply");
        Applied = ApplyWorks && Held;
        Held = false;
        return Applied;
    }

    public void Cancel()
    {
        Calls.Add("cancel");
        Cancelled = true;
        Held = false;
    }
}

public sealed class HintRowTests
{
    private static UiHint H(string label) => new(UiHintAction.Move, label);
    // ten pixels a letter
    private static UiHint[][] Fit(UiHint[][] rows, float width) =>
        HudHintRows.Split(rows, rows.Select((row, i) => row.Sum(h => h.Label.Length * 10f) > width ? 1 << i : 0).Sum());

    [Fact]
    public void ARowThatFitsStaysOneRow()
    {
        UiHint[][] rows = [[H("move"), H("pick")], [H("apply"), H("cancel")]];
        Assert.Equal(rows, Fit(rows, 110));
    }

    [Fact]
    public void ARowTooWideIsTwoRowsAndNoHintIsLost()
    {
        UiHint[][] rows = [[H("mover con las flechas"), H("elegir")], [H("apply"), H("cancel")]];
        var fit = Fit(rows, 220);
        Assert.Equal(3, fit.Length);
        Assert.Equal(rows.SelectMany(r => r), fit.SelectMany(r => r));
    }

    [Fact]
    public void APairOfCapsStaysTogether()
    {
        // LB and RB: only the second has words
        UiHint[][] rows = [[H("mover"), H(""), H("elegir elemento")], [H(""), H("one long hint alone")]];
        var fit = Fit(rows, 100);
        Assert.Equal([1, 2, 2], fit.Select(r => r.Length));
        Assert.Equal("", fit[1][0].Label);
    }
}

public sealed class ControllerTests
{
    private static readonly UiRect Screen = new(0, 0, 1920, 1080);

    private static HudEntry Panel(string id, float x, float y, float w, float h, bool resizable = true, HudPanelLayout? layout = null) =>
        Make(id, new UiRect(x, y, w, h), resizable, layout);

    private static HudEntry Make(string id, UiRect rect, bool resizable, HudPanelLayout? layout) =>
        HudEditorModelTests.Make.Entry(id, rect, resizable: resizable, layout: layout);

    private static (HudArrangeController C, FakeLease L) Start(params HudEntry[] entries)
    {
        var l = new FakeLease(entries);
        var c = new HudArrangeController(l);
        c.Refresh(l.Entries, Screen);
        return (c, l);
    }

    private static void Frame(HudArrangeController c, FakeLease l) => c.Refresh(l.Entries, Screen);

    [Fact]
    public void APressPicksTheSmallestEntryAndStartsADragWithTheGrabOffset()
    {
        var vitals = HudEditorModelTests.Make.Part(GameHudPart.Vitals, new UiRect(100, 100, 400, 200));
        var buffs = HudEditorModelTests.Make.Part(GameHudPart.Buffs, new UiRect(120, 120, 100, 30));
        var (c, l) = Start(vitals, buffs);
        Assert.True(c.PointerDown(150, 130));
        Assert.Equal(buffs.Key, c.Selected);
        Assert.True(c.Dragging);
        c.PointerMove(900, 500, bypassSnap: true);
        // the pointer was 30, 10 into the rectangle: the top left follows at that offset
        Assert.Equal("move game-buffs 870 490", l.Calls[^1]);
        Frame(c, l);
        c.PointerMove(910, 505, true);
        Assert.Equal("move game-buffs 880 495", l.Calls[^1]);
        c.PointerUp();
        Assert.False(c.Dragging);
        c.PointerMove(0, 0, true);
        Assert.Equal(2, l.Calls.Count);  // nothing after the release
    }

    [Fact]
    public void APlainClickSelectsWithoutSnappingOrDirtyingTheDraft()
    {
        // sits 3 pixels from the left edge (inside the snap threshold): clicking to select it must neither snap nor dirty it
        var (c, l) = Start(Panel("a", 3, 100, 200, 100));
        Assert.True(c.PointerDown(50, 130));
        Assert.Equal("lantern-keeper/a", c.Selected);
        c.PointerMove(50, 130, bypassSnap: false);
        c.PointerMove(51, 130.5f, bypassSnap: false);  // sub-threshold tremor
        Assert.Empty(l.Calls);
        Assert.Null(c.Guides);
        Assert.False(c.Dirty);
        c.PointerUp();
        Assert.False(c.Dirty);
        Assert.Equal(HudExit.Close, c.Back());

        // once the pointer moves past the threshold, it drags with the original grab offset (even back to the starting point)
        Assert.True(c.PointerDown(50, 130));
        c.PointerMove(70, 130, bypassSnap: true);
        Assert.Equal("move a 23 100", l.Calls[^1]);
        c.PointerMove(50, 130, bypassSnap: true);
        Assert.Equal("move a 3 100", l.Calls[^1]);
    }

    [Fact]
    public void ADragIsClampedToTheScreen()
    {
        var (c, l) = Start(Panel("a", 100, 100, 200, 100));
        c.PointerDown(150, 120);
        c.PointerMove(-500, -500, true);
        Assert.Equal("move a 0 0", l.Calls[^1]);
        c.PointerMove(9000, 9000, true);
        Assert.Equal("move a 1720 980", l.Calls[^1]);
    }

    [Fact]
    public void SnapIsOnByDefaultAndTheAltBypassTurnsItOffForADrag()
    {
        var (c, l) = Start(Panel("a", 100, 100, 200, 100));
        Assert.True(c.Snap);
        c.PointerDown(150, 120);  // the grab is 50, 20
        c.PointerMove(54, 123, bypassSnap: false);  // would put the top left at 4, 103: near the left edge
        Assert.Equal("move a 0 103", l.Calls[^1]);
        Assert.Equal(0f, c.Guides!.Value.GuideX);
        c.PointerMove(54, 123, bypassSnap: true);
        Assert.Equal("move a 4 103", l.Calls[^1]);
        Assert.Null(c.Guides!.Value.GuideX);
        c.Snap = false;
        c.PointerMove(54, 123, bypassSnap: false);
        Assert.Equal("move a 4 103", l.Calls[^1]);
        c.PointerUp();
        Assert.Null(c.Guides);
    }

    [Fact]
    public void ADragSnapsToAnotherEntryButNotToThePartItIsInsideOrCarries()
    {
        var vitals = HudEditorModelTests.Make.Part(GameHudPart.Vitals, new UiRect(100, 800, 400, 200));
        var buffs = HudEditorModelTests.Make.Part(GameHudPart.Buffs, new UiRect(103, 700, 100, 30));
        var other = Panel("o", 1000, 300, 200, 100);
        var (c, l) = Start(vitals, buffs, other);
        c.PointerDown(200, 850);  // the vitals, grab 100, 50
        c.PointerMove(1095, 455, false);  // top left 995, 405: 5 from the other's left (1000) and its bottom (400)
        Assert.Equal("move game-vitals 1000 400", l.Calls[^1]);
        c.PointerUp();
        Frame(c, l);
        // aiming at where the buffs' line is does not snap: they move with the vitals
        c.PointerDown(1100, 450);
        c.PointerMove(105 + 100, 800 + 50 + 3, false);  // top left 105, 803: the buffs' left edge is at 103 but it is ignored
        Assert.Equal("move game-vitals 105 803", l.Calls[^1]);
    }

    [Fact]
    public void APressOverNothingClearsTheSelection()
    {
        var (c, _) = Start(Panel("a", 100, 100, 50, 50));
        c.PointerDown(110, 110);
        Assert.Equal("lantern-keeper/a", c.Selected);
        Assert.False(c.PointerDown(900, 900));
        Assert.Null(c.Selected);
        Assert.False(c.Dragging);
    }

    [Fact]
    public void AHiddenEntryIsPickedAndMovedLikeAnyOtherAndShownAgain()
    {
        var hidden = Panel("h", 100, 100, 50, 50, layout: new HudPanelLayout(HudAnchor.TopLeft, 0, 0, 1, Hidden: true));
        var (c, l) = Start(hidden);
        Assert.True(c.PointerDown(110, 110));
        Assert.Equal(hidden.Key, c.Selected);
        c.PointerUp();
        Assert.True(c.ToggleHidden());
        Assert.Equal("hidden h False", l.Calls[^1]);
        Frame(c, l);
        Assert.True(c.ToggleHidden());
        Assert.Equal("hidden h True", l.Calls[^1]);
    }

    [Fact]
    public void AnEntryWithoutARectangleIsListedButCannotBeSelectedOrCycledTo()
    {
        var boss = HudEntries.Unseen(GameHudPart.Boss, false);
        var a = Panel("a", 0, 0, 10, 10);
        var (c, l) = Start(boss, a);
        Assert.False(c.Select(boss.Key));
        Assert.Null(c.Selected);
        Assert.True(c.Select(a.Key));
        Assert.Contains(c.Entries, e => e.Key == boss.Key);  // it stays in the list
        c.Cycle(1);
        Assert.Equal(a.Key, c.Selected);
        Assert.False(c.Select("nope/none"));
        c.Select(null);
        Assert.False(c.ResetSelected());
        Assert.False(c.ToggleHidden());
        Assert.Empty(l.Calls);
    }

    [Fact]
    public void TheWheelAndKeysScaleByAStepWithinTheLimitsAndNotAFixedEntry()
    {
        var (c, l) = Start(Panel("a", 0, 0, 100, 100, layout: new HudPanelLayout(HudAnchor.TopLeft, 0, 0, 1.95f)), Panel("f", 200, 0, 100, 100, resizable: false));
        c.Select("lantern-keeper/a");
        Assert.True(c.ScaleSteps(1));
        Assert.Equal("resize a 2", l.Calls[^1]);
        Frame(c, l);
        Assert.False(c.ScaleSteps(1));  // at the limit: nothing asked
        Assert.Equal(1, l.Calls.Count);
        Assert.True(c.ScaleSteps(-2));
        Assert.Equal("resize a 1.9", l.Calls[^1]);
        c.Select("lantern-keeper/f");
        Assert.False(c.ScaleSteps(1));
        Assert.False(c.SetScale(1.5f));
        Assert.Equal(2, l.Calls.Count);
    }

    [Fact]
    public void SeveralNotchesOfOneWheelEventScaleBySeveralStepsInOneEdit()
    {
        var (c, l) = Start(Panel("a", 0, 0, 100, 100));
        c.Select("lantern-keeper/a");
        Assert.True(c.ScaleSteps(3));  // three notches in one frame: x1.15, not x1.05 three times
        Assert.Equal(["resize a 1.15"], l.Calls);
        Frame(c, l);
        Assert.True(c.ScaleSteps(-2));
        Assert.Equal("resize a 1.05", l.Calls[^1]);
    }

    [Fact]
    public void TheSteppersNumbersAreKeptInsideTheLimitsAndTheScreen()
    {
        var (c, l) = Start(Panel("a", 100, 100, 200, 100));
        c.Select("lantern-keeper/a");
        Assert.True(c.SetScale(9));
        Assert.Equal("resize a 2", l.Calls[^1]);
        Assert.True(c.SetScale(0.1f));
        Assert.Equal("resize a 0.5", l.Calls[^1]);
        Assert.False(c.SetScale(float.NaN));
        Assert.True(c.MoveSelectionTo(5000, -20));
        Assert.Equal("move a 1720 0", l.Calls[^1]);
        Assert.False(c.MoveSelectionTo(float.PositiveInfinity, 0));
    }

    [Fact]
    public void ArrowsNudgeByOnePixelAndShiftByTen()
    {
        var (c, l) = Start(Panel("a", 100, 100, 50, 50));
        Assert.False(c.Nudge(1, 0, false));  // nothing selected
        c.Select("lantern-keeper/a");
        Assert.True(c.Nudge(1, 0, false));
        Assert.Equal("move a 101 100", l.Calls[^1]);
        Frame(c, l);
        Assert.True(c.Nudge(0, -1, true));
        Assert.Equal("move a 101 90", l.Calls[^1]);
        Assert.False(c.Nudge(0, 0, false));
    }

    [Fact]
    public void TabAndThePadCycleThroughTheListWrapping()
    {
        var (c, _) = Start(Panel("a", 0, 0, 10, 10), Panel("b", 20, 0, 10, 10), Panel("c", 40, 0, 10, 10));
        c.Cycle(1);
        Assert.Equal("lantern-keeper/a", c.Selected);
        c.Cycle(1);
        c.Cycle(1);
        Assert.Equal("lantern-keeper/c", c.Selected);
        c.Cycle(1);
        Assert.Equal("lantern-keeper/a", c.Selected);
        c.Cycle(-1);
        Assert.Equal("lantern-keeper/c", c.Selected);
    }

    [Fact]
    public void ASelectionThatWentIsDroppedAndAnInnerPartIsSaidToBeOne()
    {
        var vitals = HudEditorModelTests.Make.Part(GameHudPart.Vitals, new UiRect(0, 0, 100, 100));
        var buffs = HudEditorModelTests.Make.Part(GameHudPart.Buffs, new UiRect(0, 0, 50, 50));
        var (c, l) = Start(vitals, buffs);
        c.Select(buffs.Key);
        Assert.True(c.SelectedIsInner);
        c.Select(vitals.Key);
        Assert.False(c.SelectedIsInner);
        l.Table.Remove(vitals.Key);
        Frame(c, l);
        Assert.Null(c.Selected);
        Assert.Null(c.SelectedEntry);
    }

    [Fact]
    public void NothingIsDirtyUntilSomethingChangesAndAHomeComingMakesItCleanAgain()
    {
        var (c, l) = Start(Panel("a", 100, 100, 50, 50));
        Assert.False(c.Dirty);
        Assert.Equal(HudExit.Close, c.Back());  // nothing unsaved: Esc closes
        c.Select("lantern-keeper/a");
        c.Nudge(1, 0, false);
        Frame(c, l);
        Assert.True(c.Dirty);
        Assert.Equal(1, c.ChangedCount);
        Assert.Equal(HudExit.Ask, c.Back());  // unsaved: Esc asks
        Assert.True(c.ResetAll());
        Frame(c, l);
        Assert.False(c.Dirty);
        Assert.Equal(HudExit.Close, c.Back());
    }

    [Fact]
    public void ResetSelectedPutsOneEntryBackAndApplyAndCancelEndTheLease()
    {
        var a = Panel("a", 100, 100, 50, 50);
        var b = Panel("b", 300, 100, 50, 50);
        var (c, l) = Start(a, b);
        c.Select(a.Key);
        c.ToggleHidden();
        c.Select(b.Key);
        c.Nudge(1, 1, false);
        Frame(c, l);
        Assert.Equal(2, c.ChangedCount);
        c.Select(a.Key);
        Assert.True(c.ResetSelected());
        Frame(c, l);
        Assert.Equal(1, c.ChangedCount);
        Assert.True(c.Apply());
        Assert.True(l.Applied);
        Assert.False(c.Active);

        var (c2, l2) = Start(a);
        c2.Cancel();
        Assert.True(l2.Cancelled);
        Assert.False(c2.Active);
    }

    [Fact]
    public void ALeaseTakenAwayStopsEveryEditAndShowsInActive()
    {
        var (c, l) = Start(Panel("a", 100, 100, 50, 50));
        c.Select("lantern-keeper/a");
        l.Held = false;
        Assert.False(c.Active);
        Assert.False(c.Nudge(1, 0, false));
        Assert.False(c.ToggleHidden());
        Assert.False(c.Apply());
    }
}

public sealed class PageModelTests
{
    private static HudInputs InPlay(Func<HudInputs, HudInputs>? change = null)
    {
        var i = new HudInputs(true, false, "", true, ScreenKind.InGame, true, "", true, false, false);
        return change is null ? i : change(i);
    }

    [Fact]
    public void InPlayEverythingWorksAndNothingIsSaid()
    {
        var a = PageHudModel.Assess(InPlay());
        Assert.True(a.CanEdit);
        Assert.True(a.CanArrange);
        Assert.Empty(a.Notes);
        Assert.Equal(HudReason.None, a.ArrangeBlocked);
    }

    [Fact]
    public void WithoutTheOverlayOrOnAServerNothingWorksAndTheReasonIsGiven()
    {
        var off = PageHudModel.Assess(InPlay(i => i with { HudAvailable = false, OverlayWhy = "OptiScaler draws its own overlay" }));
        Assert.False(off.CanEdit || off.CanArrange);
        var note = Assert.Single(off.Notes);
        Assert.Equal(HudReason.OverlayOff, note.Reason);
        Assert.Equal("OptiScaler draws its own overlay", note.Detail);
        Assert.Contains("OptiScaler", PageHud.NoteText(note));
        var server = PageHudModel.Assess(InPlay(i => i with { HudAvailable = false, Server = true }));
        Assert.Equal(HudReason.Server, Assert.Single(server.Notes).Reason);
        Assert.Equal("A dedicated server has no HUD to arrange.", PageHud.NoteText(server.Notes[0]));
    }

    [Fact]
    public void WithoutAWorldThereIsNothingToArrange()
    {
        var a = PageHudModel.Assess(InPlay(i => i with { InWorld = false }));
        Assert.False(a.CanEdit || a.CanArrange);
        Assert.Equal(HudReason.NoWorld, a.ArrangeBlocked);
    }

    [Fact]
    public void ThePauseMenuAndOtherScreensBlockOnlyTheArrangeButtonAndSayHowToStartFromPlay()
    {
        var paused = PageHudModel.Assess(InPlay(i => i with { Screen = ScreenKind.PauseMenu }));
        Assert.True(paused.CanEdit);  // hide and reset need no screen
        Assert.False(paused.CanArrange);
        Assert.Equal(HudReason.PausedMenu, paused.ArrangeBlocked);
        Assert.Contains("pause menu", PageHud.NoteText(paused.Notes[0]));
        var inventory = PageHudModel.Assess(InPlay(i => i with { Screen = ScreenKind.Inventory }));
        Assert.True(inventory.CanEdit);
        Assert.Equal(HudReason.OtherScreen, inventory.ArrangeBlocked);
        var unknown = PageHudModel.Assess(InPlay(i => i with { Screen = ScreenKind.None }));
        Assert.False(unknown.CanArrange);
    }

    [Fact]
    public void AnotherEditorsLeaseBlocksTheEditsAndTheArrangeModeAndSaysSo()
    {
        var busy = PageHudModel.Assess(InPlay(i => i with { EditorOpen = true }));
        Assert.False(busy.CanEdit || busy.CanArrange);
        Assert.Equal(HudReason.EditorBusy, busy.Notes[0].Reason);
        Assert.Equal("Another HUD editor is open. Close it first.", PageHud.NoteText(busy.Notes[0]));
        // Kiln's own lease (the arrange mode) is no one else's: the page offers nothing but says nothing either
        var own = PageHudModel.Assess(InPlay(i => i with { EditorOpen = true, EditorIsKiln = true }));
        Assert.False(own.CanEdit || own.CanArrange);
        Assert.Empty(own.Notes);
    }

    [Fact]
    public void TheGameParts_ReasonAndMissingScalingAreSaidButTheRestWorks()
    {
        var noParts = PageHudModel.Assess(InPlay(i => i with { PartsAvailable = false, PartsWhy = "this game build is not known", ScaleAvailable = false }));
        Assert.True(noParts.CanEdit && noParts.CanArrange);
        var note = Assert.Single(noParts.Notes);
        Assert.Equal(HudReason.PartsUnavailable, note.Reason);
        Assert.Contains("this game build is not known", PageHud.NoteText(note));
        var plain = PageHud.NoteText(new HudNote(HudReason.PartsUnavailable, UiTone.Warn));
        Assert.Contains("cannot be arranged", plain);
        var noScale = PageHudModel.Assess(InPlay(i => i with { ScaleAvailable = false }));
        Assert.True(noScale.CanArrange);
        Assert.Equal(HudReason.ScaleUnavailable, Assert.Single(noScale.Notes).Reason);
        Assert.Equal(UiTone.Info, noScale.Notes[0].Tone);
    }

    [Fact]
    public void ThePageTellsTheKeyOrThatItHasNone()
    {
        Assert.Equal("bind Arrange the HUD on the Keys page and press its key", KilnText.T("hudpage.how.unbound"));
        Assert.Equal("press F7", KilnText.T("hudpage.how.key", ("key", "F7")));
    }

    [Fact]
    public void TheCountsAndWhichActionsAreOn()
    {
        var plain = HudEditorModelTests.Make.Entry("a", new UiRect(0, 0, 10, 10));
        var moved = HudEditorModelTests.Make.Entry("b", new UiRect(0, 0, 10, 10), layout: new HudPanelLayout(HudAnchor.TopLeft, 5, 0));
        var unseen = HudEntries.Unseen(GameHudPart.Boss, false);
        Assert.Equal((3, 1, 2), PageHudModel.Counts([plain, moved, unseen]));
        var ok = PageHudModel.Assess(InPlay());
        Assert.True(PageHudModel.CanToggle(plain, ok));
        Assert.False(PageHudModel.CanToggle(unseen, ok));
        Assert.False(PageHudModel.CanReset(plain, ok));
        Assert.True(PageHudModel.CanReset(moved, ok));
        Assert.True(PageHudModel.CanResetAll([plain, moved], ok));
        Assert.False(PageHudModel.CanResetAll([plain], ok));
        var busy = PageHudModel.Assess(InPlay(i => i with { EditorOpen = true }));
        Assert.False(PageHudModel.CanToggle(plain, busy));
        Assert.False(PageHudModel.CanResetAll([moved], busy));
    }
}

public sealed class QuickEditTests
{
    [Fact]
    public void AShortLeaseBeginsEditsAndApplies()
    {
        var e = HudEditorModelTests.Make.Entry("a", new UiRect(0, 0, 10, 10));
        var l = new FakeLease(e);
        Assert.Equal(HudEditResult.Done, PageHudModel.ToggleHidden(e, () => l));
        Assert.Equal(["hidden a True", "apply"], l.Calls);
        Assert.True(l.Applied);
        var shown = e with { Layout = e.Layout with { Hidden = true } };
        var l2 = new FakeLease(shown);
        Assert.Equal(HudEditResult.Done, PageHudModel.ToggleHidden(shown, () => l2));
        Assert.Equal("hidden a False", l2.Calls[0]);
    }

    [Fact]
    public void WhenAnotherEditorHoldsTheLeaseNothingIsChangedAndTheResultSaysBusy()
    {
        var e = HudEditorModelTests.Make.Entry("a", new UiRect(0, 0, 10, 10));
        Assert.Equal(HudEditResult.Busy, PageHudModel.Reset(e, () => null));
        Assert.Equal(HudEditResult.Busy, PageHudModel.ResetAll(() => null));
        Assert.Equal(HudEditResult.Busy, PageHudModel.ToggleHidden(e, () => null));
    }

    [Fact]
    public void AnEditThatFailsCancelsTheLeaseAndNeverLeavesItHeld()
    {
        var e = HudEditorModelTests.Make.Entry("gone", new UiRect(0, 0, 10, 10));
        var l = new FakeLease();  // the entry is not in it any more
        Assert.Equal(HudEditResult.Failed, PageHudModel.Reset(e, () => l));
        Assert.True(l.Cancelled);
        Assert.DoesNotContain("apply", l.Calls);
        var l2 = new FakeLease(e) { ApplyWorks = false };
        Assert.Equal(HudEditResult.Failed, PageHudModel.Reset(e, () => l2));
        Assert.True(l2.Cancelled);
    }

    [Fact]
    public void AnExceptionCancelsTheLeaseAndPropagates()
    {
        var l = new FakeLease();
        Assert.Throws<InvalidOperationException>(() => HudQuickEdit.Run(() => l, _ => throw new InvalidOperationException("x")));
        Assert.True(l.Cancelled);
    }

    [Fact]
    public void ResetAllThroughAShortLeaseResetsEveryEntry()
    {
        var moved = HudEditorModelTests.Make.Entry("b", new UiRect(0, 0, 10, 10), layout: new HudPanelLayout(HudAnchor.TopLeft, 5, 0));
        var l = new FakeLease(moved);
        Assert.Equal(HudEditResult.Done, PageHudModel.ResetAll(() => l));
        Assert.Equal(["reset-all", "apply"], l.Calls);
        Assert.False(HudEntries.Edited(l.Table[moved.Key]));
    }
}

[Collection(UiSerial.Name)]
public sealed class OpenTests : IDisposable
{
    private readonly Func<ScreenKind> _screen = HudArrange.ScreenNow;
    private readonly Func<bool> _world = HudArrange.InWorld, _hud = HudArrange.HudAvailable;
    private readonly Func<IHudLease?> _lease = HudArrange.BeginLease;

    public void Dispose()
    {
        (HudArrange.ScreenNow, HudArrange.InWorld, HudArrange.HudAvailable, HudArrange.BeginLease) = (_screen, _world, _hud, _lease);
    }

    [Fact]
    public void ItOpensOnlyOverThePlayViewInAWorldWithAnOverlayAndAFreeLease()
    {
        HudArrange.HudAvailable = () => false;
        Assert.Equal(HudOpenResult.Unavailable, HudArrange.Open());
        HudArrange.HudAvailable = () => true;
        HudArrange.InWorld = () => false;
        Assert.Equal(HudOpenResult.NoWorld, HudArrange.Open());
        HudArrange.InWorld = () => true;
        foreach (var kind in new[] { ScreenKind.PauseMenu, ScreenKind.Inventory, ScreenKind.Map, ScreenKind.MainMenu, ScreenKind.None })
        {
            HudArrange.ScreenNow = () => kind;
            Assert.Equal(HudOpenResult.NotInPlay, HudArrange.Open());
        }
        HudArrange.ScreenNow = () => ScreenKind.InGame;
        var asked = 0;
        HudArrange.BeginLease = () => { asked++; return null; };  // no lease and no editor open: the HUD cannot be arranged
        Assert.Equal(HudOpenResult.Unavailable, HudArrange.Open());
        Assert.Equal(1, asked);
        Assert.False(HudArrange.IsOpen);
    }

    [Fact]
    public void EachRefusalHasItsOwnWords()
    {
        var words = new[] { HudOpenResult.Busy, HudOpenResult.NotInPlay, HudOpenResult.NoWorld, HudOpenResult.AlreadyOpen, HudOpenResult.Unavailable }
            .Select(HudArrange.Words).ToArray();
        Assert.Equal(words.Length, words.Distinct().Count());
        Assert.Equal("Another HUD editor is open.", HudArrange.Words(HudOpenResult.Busy));
        Assert.Contains("play view", HudArrange.Words(HudOpenResult.NotInPlay));
    }
}

[Collection(UiSerial.Name)]
public sealed class KilnLeaseTests : IDisposable
{
    private readonly IKilnBackend _prior = Backend.Current;
    private readonly bool _ready = UiEngine.HudReady;
    private readonly string _config = KilnPaths.Config;
    private readonly string _dir = Directory.CreateTempSubdirectory("hud-kiln-lease-").FullName;
    private readonly List<ModContext> _owners = [];
    private static ulong _frame = 100000;

    public KilnLeaseTests()
    {
        FakeUiTable.Install();
        Backend.Current = new FakeUiTable.Backend();
        UiNative.ResetForTests();
        UiEngine.HudReady = true;
        KilnPaths.Config = _dir;
        HudLayouts.ResetForTests();
        HudLayouts.Debounce = TimeSpan.FromHours(1);
        HudLayouts.Load();
    }

    private ModContext Owner(string id)
    {
        var mod = HostAccess.CreateContext(new ModInfo(id, id, "1", _dir), (ulong)(40000 + _owners.Count), _dir);
        _owners.Add(mod);
        HostAccess.Current = mod;
        return mod;
    }

    public void Dispose()
    {
        HostAccess.Current = null;
        foreach (var owner in _owners) owner.Retire();
        HudPanels.SyncLines([]);
        HudLayouts.ResetForTests();
        KilnPaths.Config = _config == Path.Combine(KilnPaths.Root, "config") ? null! : _config;
        UiEngine.HudReady = _ready;
        Backend.Current = _prior;
        UiNative.ResetForTests();
        FakeUiTable.Free();
        Directory.Delete(_dir, true);
    }

    [Fact]
    public void KilnsLeaseExcludesAModsEditorSurvivesModUnloadsAndEditsPanels()
    {
        var panelMod = Owner("panel-mod");
        using var panel = Hud.Panel("hud-box", new HudPanelOptions { Width = 100, Height = 30 });
        HudPanels.Plan(new UiViewport(1920, 1080, 2), ++_frame, covered: false);
        var otherMod = Owner("other-mod");

        // Kiln takes the lease: a mod editor is excluded, and another mod unloading does not drop Kiln's lease
        HostAccess.Current = null;
        var kiln = Assert.IsType<KilnLease>(KilnLease.Begin());
        try
        {
            Assert.True(Hud.IsArranging);
            Assert.True(HudPanels.ArrangingByKiln);
            Assert.True(kiln.IsActive);
            Assert.Null(KilnLease.Begin());

            HostAccess.Current = otherMod;
            Assert.Null(Hud.BeginArrangement());
            Assert.Null(HudPanels.UnloadStarting(otherMod));
            otherMod.Retire();
            Assert.True(kiln.IsActive);
            Assert.True(HudPanels.ArrangingByKiln);

            // KilnLease edits a panel through HudPanels and saves on Apply
            var snapshots = Hud.Panels;
            kiln.Use(snapshots);
            var entry = HudEntries.From(Assert.Single(snapshots, s => s.ModId == "panel-mod" && s.Id == "hud-box"));
            Assert.True(kiln.MoveTo(entry, 80, 50));
            Assert.True(kiln.Resize(entry, 1.5f));
            Assert.True(kiln.SetHidden(entry, true));
            Assert.True(kiln.Apply());
            Assert.False(kiln.IsActive);
            Assert.False(Hud.IsArranging);
            Assert.False(HudPanels.ArrangingByKiln);
            var saved = HudLayouts.Read(new("panel-mod", "hud-box"));
            Assert.NotNull(saved);
            Assert.True(saved.Value.Hidden);
            Assert.Equal(1.5f, saved.Value.Scale);
        }
        finally
        {
            kiln.Cancel();
        }

        // While a mod editor holds the lease, Kiln cannot take one and ArrangingByKiln is false
        var modEditor = Owner("mod-editor");
        using var modLease = Assert.IsType<HudArrangement>(Hud.BeginArrangement());
        Assert.True(Hud.IsArranging);
        Assert.False(HudPanels.ArrangingByKiln);
        HostAccess.Current = null;
        Assert.Null(KilnLease.Begin());
        HostAccess.Current = modEditor;
        Assert.True(modLease.Cancel());
        Assert.False(Hud.IsArranging);
    }
}
