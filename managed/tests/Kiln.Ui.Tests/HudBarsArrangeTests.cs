// SPDX-License-Identifier: MIT
// The player's bars in the arrange mode, without a game: the bars as entries of the game's anchors (HudBarItems), the lease that
// keeps the bars draft beside the panels' (HudBarsArrange) driven through the arrange mode's own controller, the pixel to UI unit
// conversion, the home of a bar while the game catches up with a move, and Apply, Cancel and Reset.
using System.Numerics;
using Kiln.HudArrangeTests;
using Xunit;

#pragma warning disable KILNX033 // the redesign's experimental surface

namespace Kiln.HudBarsArrangeTests;

internal sealed class FakeBackend : IBarsBackend
{
    public BarsLayout Saved = BarsLayout.None;
    public readonly List<BarsLayout?> Previews = [];
    public readonly List<BarsLayout> Writes = [];
    public readonly List<string> Order = [];
    public BarEditsSupport Support_ = new(true, true, "", "");

    public BarsLayout ReadSaved() => Saved;

    public void WriteSaved(BarsLayout layout)
    {
        Order.Add("write");
        Writes.Add(layout);
        Saved = layout;
    }

    public void Preview(BarsLayout? layout)
    {
        Order.Add(layout is null ? "preview-off" : "preview");
        Previews.Add(layout);
    }

    public BarEditsSupport Support() => Support_;
}

public sealed class BarsArrangeTests
{
    private static readonly UiRect Screen = new(0, 0, 1920, 1080);

    private readonly FakeBackend _backend = new();
    private readonly FakeLease _panels = new();

    // the bars as the game drew them: top left x, y; 200 x 20 on screen for 200 x 20 canvas units unless said otherwise
    private static PlayerBarAnchor Bar(HudBar bar, float x, float y, ulong frame = 100, bool visible = true, float screenScale = 1f) => new()
    {
        Bar = (PlayerBar)(int)bar, IsVisible = visible, WasSeen = true, HasScreenRect = true,
        ScreenPosition = new Vector2(x, y), ScreenSize = new Vector2(200 * screenScale, 20 * screenScale), CanvasPosition = new Vector2(x, y) / screenScale,
        CanvasSize = new Vector2(200, 20), Frame = frame,
    };

    private static PlayerBarAnchor[] Anchors(ulong frame = 100, float scale = 1f, bool mana = true) =>
    [
        Bar(HudBar.Health, 100, 900, frame, true, scale),
        Bar(HudBar.Mana, 100, 930, frame, mana, scale),
        Bar(HudBar.Stamina, 100, 960, frame, true, scale),
        new PlayerBarAnchor { Bar = PlayerBar.Focus },
    ];

    private (HudBarsArrange Lease, HudArrangeController C) Start(PlayerBarAnchor[]? anchors = null, params HudEntry[] panels)
    {
        foreach (var p in panels) _panels.Table[p.Key] = p;
        var lease = new HudBarsArrange(_panels, _backend);
        var c = new HudArrangeController(lease);
        Frame(lease, c, anchors ?? Anchors());
        return (lease, c);
    }

    private void Frame(HudBarsArrange lease, HudArrangeController c, PlayerBarAnchor[]? anchors, ulong frame = 100, float height = 1080) =>
        c.Refresh([.. _panels.Entries, .. lease.Entries(anchors, frame, height)], Screen);

    private static string Key(HudBar bar) => HudBarItems.ModId + "/" + HudBarItems.Id(bar);

    // ---- the entries ----

    [Fact]
    public void TheDrawnBarsAreEntriesOfAGroupOfTheirOwnWithTheGamesRectangle()
    {
        var (lease, c) = Start();
        var bars = c.Entries.Where(HudBarItems.IsBar).ToList();
        Assert.Equal(3, bars.Count);
        var health = Assert.Single(bars, e => HudBarItems.BarOf(e) == HudBar.Health);
        Assert.Equal(new UiRect(100, 900, 200, 20), health.Rect);
        Assert.Equal(HudGroupKind.Bars, health.Kind);
        Assert.False(health.Resizable);
        Assert.True(health.HasRect);
        Assert.Equal("Health bar", HudNames.Of(health));
        var group = Assert.Single(HudList.Groups(c.Entries), g => g.Kind == HudGroupKind.Bars);
        Assert.Equal("Player bars", HudNames.Of(group));
        Assert.Equal(["bar-health", "bar-mana", "bar-stamina"], group.Entries.Select(e => e.Id));
        Assert.False(lease.Dirty);
    }

    [Fact]
    public void ABarTheGameDoesNotDrawHasNoEntry()
    {
        var (_, c) = Start(Anchors(mana: false));
        Assert.DoesNotContain(c.Entries, e => HudBarItems.BarOf(e) == HudBar.Mana);
        Assert.Equal(2, c.Entries.Count(HudBarItems.IsBar));
    }

    [Fact]
    public void WithoutBarEditsOrAnchorsThereAreNoBarEntriesAndThePanelsAreUntouched()
    {
        var panel = HudEditorModelTests.Make.Entry("a", new UiRect(10, 10, 50, 50));
        _backend.Support_ = new BarEditsSupport(false, false, "no", "no");
        var (lease, c) = Start(null, panel);
        Assert.Equal([panel.Key], c.Entries.Select(e => e.Key));
        _backend.Support_ = new BarEditsSupport(true, true, "", "");
        Assert.Empty(lease.Entries(null, 100, 1080));
        Assert.Empty(lease.Entries([], 100, 1080));
    }

    [Fact]
    public void AScreenRectangleTheGameDidNotGiveIsNoEntry()
    {
        var a = Anchors();
        a[0] = a[0] with { };  // (a struct copy: the next is a bar without a screen rectangle)
        var none = new PlayerBarAnchor { Bar = PlayerBar.Health, IsVisible = true, WasSeen = true, HasScreenRect = false, Frame = 100 };
        var (_, c) = Start([none, a[1], a[2], a[3]]);
        Assert.DoesNotContain(c.Entries, e => HudBarItems.BarOf(e) == HudBar.Health);
    }

    [Fact]
    public void AnEntryShowsTheSavedOffsetAndIsNotMovedBeforeAnythingChanges()
    {
        _backend.Saved = BarsOps.Move(BarsLayout.None, HudBar.Mana, 12, -8);
        var (lease, c) = Start();
        var mana = c.Entries.Single(e => HudBarItems.BarOf(e) == HudBar.Mana);
        Assert.Equal(12, mana.Layout.OffsetX);
        Assert.Equal(-8, mana.Layout.OffsetY);
        // the game's rectangle already has the offset: the entry is where the game drew it
        Assert.Equal(new UiRect(100, 930, 200, 20), mana.Rect);
        Assert.False(c.Dirty);
        Assert.Equal(0, c.ChangedCount);
        Assert.False(lease.Dirty);
    }

    // ---- units ----

    [Fact]
    public void ThePixelsOfAUnitComeFromTheBarsOwnCanvasAndScreenSizesElseFromTheDisplayHeight()
    {
        Assert.Equal(2f, HudBarItems.UnitPixels(Bar(HudBar.Health, 0, 0, screenScale: 2f), 1080));
        Assert.Equal(1.5f, HudBarItems.UnitPixels(default, 1620));
        Assert.Equal(1f, HudBarItems.UnitPixels(default, float.NaN));
    }

    [Fact]
    public void ADifferenceOfAHalfUnitMovesOneUnitAwayFromWhereItIs()
    {
        Assert.Equal(11f, HudBarItems.OffsetFor(target: 121, home: 100, unitPixels: 2, current: 10));
        Assert.Equal(9f, HudBarItems.OffsetFor(target: 119, home: 100, unitPixels: 2, current: 10));
        Assert.Equal(10f, HudBarItems.OffsetFor(target: 120.4f, home: 100, unitPixels: 2, current: 10));
        Assert.Equal(-7f, HudBarItems.OffsetFor(target: 86, home: 100, unitPixels: 2, current: -7));
    }

    // ---- dragging ----

    [Fact]
    public void ADragChangesTheBarsOffsetInUnitsAndShowsItAtOnce()
    {
        var (lease, c) = Start();
        Assert.True(c.PointerDown(150, 910));  // inside health (100,900 200x20): grab 50, 10
        Assert.Equal(Key(HudBar.Health), c.Selected);
        c.PointerMove(180, 900, bypassSnap: true);  // the top left to 130, 890
        Assert.Equal(30, lease.Layout.Health.X);
        Assert.Equal(-10, lease.Layout.Health.Y);
        Assert.Equal(lease.Layout, _backend.Previews[^1]);
        Assert.True(lease.Dirty);
        Frame(lease, c, Anchors());  // the next frame: the controller sees the entry's new layout
        Assert.True(c.Dirty);
        Assert.Empty(_backend.Writes);  // nothing is saved before Apply
        Assert.Empty(_panels.Calls);  // and the panels' lease was not asked
    }

    [Fact]
    public void OnADisplayWithTwoPixelsAUnitADragAskedInPixelsChangesTheOffsetInUnits()
    {
        var (lease, c) = Start(Anchors(scale: 2f));
        Assert.True(c.PointerDown(150, 905));
        c.PointerMove(150 + 60, 905 + 20, bypassSnap: true);  // 60 and 20 pixels: 30 and 10 units
        Assert.Equal(30, lease.Layout.Health.X);
        Assert.Equal(10, lease.Layout.Health.Y);
    }

    [Fact]
    public void WhileTheGameCatchesUpTheBarsRectangleFollowsTheDraftAndTheHomeDoesNotMove()
    {
        var (lease, c) = Start();
        c.PointerDown(150, 910);
        c.PointerMove(180, 910, true);  // +30 units at frame 100
        // frames go by and the game still draws the bar where it was: the entry is at home + offset, not counted twice
        Frame(lease, c, Anchors(frame: 101), frame: 101);
        var e = c.Entries.Single(x => HudBarItems.BarOf(x) == HudBar.Health);
        Assert.Equal(130, e.Rect.X);
        c.PointerMove(200, 910, true);  // +50 from the home, not from the stale rectangle
        Assert.Equal(50, lease.Layout.Health.X);
        Frame(lease, c, Anchors(frame: 101), frame: 101);
        c.PointerMove(200, 910, true);  // the same pointer, the same offset: no drift with the stale rectangle
        Assert.Equal(50, lease.Layout.Health.X);
        // the game shows the move two frames later: its rectangle and the entry agree
        var moved = Anchors(frame: 103);
        moved[0] = Bar(HudBar.Health, 150, 900, 103);
        Frame(lease, c, moved, frame: 103);
        var now = c.Entries.Single(x => HudBarItems.BarOf(x) == HudBar.Health);
        Assert.Equal(150, now.Rect.X);
        c.PointerMove(200, 910, true);
        Assert.Equal(50, lease.Layout.Health.X);
        c.PointerUp();
    }

    [Fact]
    public void ABarCarriedByAnotherPartIsFollowedOnceItIsSettled()
    {
        var (lease, c) = Start();
        var carried = Anchors(frame: 150);
        carried[0] = Bar(HudBar.Health, 300, 800, 150);  // the vitals were moved: the bar stands elsewhere, its offset is unchanged
        Frame(lease, c, carried, frame: 150);
        Assert.Equal(new UiRect(300, 800, 200, 20), c.Entries.Single(x => HudBarItems.BarOf(x) == HudBar.Health).Rect);
    }

    [Fact]
    public void ADragIsClampedToTheDisplay()
    {
        var (lease, c) = Start();
        c.PointerDown(150, 910);
        c.PointerMove(5000, 5000, true);
        Assert.Equal(1920 - 200 - 100, lease.Layout.Health.X);
        Assert.Equal(1080 - 20 - 900, lease.Layout.Health.Y);
    }

    [Fact]
    public void TheSmallestRectangleWinsSoABarInsideTheVitalsIsPicked()
    {
        var vitals = HudEditorModelTests.Make.Part(GameHudPart.Vitals, new UiRect(80, 880, 400, 130));
        var (_, c) = Start(null, vitals);
        c.PointerDown(150, 910);
        Assert.Equal(Key(HudBar.Health), c.Selected);
        c.PointerUp();
        c.PointerDown(90, 885);  // the vitals' own corner
        Assert.Equal(vitals.Key, c.Selected);
    }

    [Fact]
    public void ABarSnapsToOtherEntriesLikeAPanel()
    {
        var panel = HudEditorModelTests.Make.Entry("a", new UiRect(500, 100, 100, 100));
        var (lease, c) = Start(null, panel);
        c.PointerDown(150, 910);
        c.PointerMove(150 + 396, 910 + (-800) + 0, bypassSnap: false);  // the bar's left edge 496, four off the panel's left edge
        Assert.Equal(400, lease.Layout.Health.X);  // 500 - 100 home x
    }

    // ---- nudging, steppers, the stick ----

    [Fact]
    public void ANudgeMovesOneUnitAtOnePixelAUnitAndAlsoWhenAUnitIsTwoPixels()
    {
        var (lease, c) = Start();
        c.Select(Key(HudBar.Mana));
        Assert.True(c.Nudge(1, 0, shift: false));
        Assert.Equal(1, lease.Layout.Mana.X);
        Assert.True(c.Nudge(0, 1, shift: true));
        Assert.Equal(10, lease.Layout.Mana.Y);
        // two pixels a unit: the entry follows the draft, so a one pixel step is half a unit that still counts as one
        var (lease2, c2) = Start(Anchors(scale: 2f));
        c2.Select(Key(HudBar.Stamina));
        for (var i = 1; i <= 4; i++)
        {
            Frame(lease2, c2, Anchors(scale: 2f));
            Assert.True(c2.Nudge(1, 0, false));
            Assert.Equal(i, lease2.Layout.Stamina.X);
        }
    }

    [Fact]
    public void ThePanelsSteppersMoveABarThroughItsTopLeft()
    {
        var (lease, c) = Start();
        c.Select(Key(HudBar.Health));
        Assert.True(c.MoveSelectionTo(160, 880));
        Assert.Equal(60, lease.Layout.Health.X);
        Assert.Equal(-20, lease.Layout.Health.Y);
    }

    [Fact]
    public void ABarCannotBeScaledOrHiddenHere()
    {
        var (lease, c) = Start();
        c.Select(Key(HudBar.Health));
        Assert.False(c.ScaleSteps(1));
        Assert.False(c.SetScale(1.5f));
        Assert.False(c.ToggleHidden());
        Assert.Equal(BarsLayout.None, lease.Layout);
        Assert.DoesNotContain(_panels.Calls, call => call.Contains("bar"));
        Assert.Empty(_backend.Previews);
    }

    // ---- reset ----

    [Fact]
    public void ResetOfABarClearsItsOffsetAndKeepsItsColoursAndTheOrder()
    {
        var order = new BarOrder(HudBar.Mana, HudBar.Health, HudBar.Stamina);
        _backend.Saved = BarsOps.MoveInOrder(BarsOps.SetColor(BarsOps.Move(BarsLayout.None, HudBar.Health, 20, 5), HudBar.Health, BarColorSlot.Fill, 0xC0303000), HudBar.Health, 1) with { Order = order };
        var (lease, c) = Start();
        c.Select(Key(HudBar.Health));
        Assert.True(c.ResetSelected());
        var h = lease.Layout.Health;
        Assert.Null(h.Dx);
        Assert.Null(h.Dy);
        Assert.Equal(0xC0303000u, h.Fill);
        Assert.Equal(order, lease.Layout.Order);
        Assert.Equal(lease.Layout, _backend.Previews[^1]);
        Assert.Empty(_panels.Calls);
    }

    [Fact]
    public void ResetAllClearsEveryBarsOffsetAndResetsThePanelsToo()
    {
        _backend.Saved = BarsOps.Move(BarsOps.Move(BarsLayout.None, HudBar.Health, 3, 4), HudBar.Stamina, -9, 0);
        var panel = HudEditorModelTests.Make.Entry("a", new UiRect(10, 10, 50, 50));
        var (lease, c) = Start(null, panel);
        Assert.True(c.ResetAll());
        Assert.Contains("reset-all", _panels.Calls);
        Assert.True(lease.Layout.Health.IsEmpty);
        Assert.True(lease.Layout.Stamina.IsEmpty);
    }

    [Fact]
    public void MovingABarBackToItsSavedPlaceDropsThePreviewAndTheChange()
    {
        var (lease, c) = Start();
        c.Select(Key(HudBar.Health));
        c.Nudge(1, 0, false);
        Assert.True(lease.Dirty);
        Frame(lease, c, Anchors());
        c.Nudge(-1, 0, false);
        Assert.False(lease.Dirty);
        Frame(lease, c, Anchors());
        Assert.False(c.Dirty);
        Assert.Null(_backend.Previews[^1]);
    }

    // ---- panels beside bars ----

    [Fact]
    public void APanelEditGoesToThePanelsLeaseAndCountsWithTheBars()
    {
        var panel = HudEditorModelTests.Make.Entry("a", new UiRect(10, 10, 50, 50));
        var (lease, c) = Start(null, panel);
        c.Select(panel.Key);
        Assert.True(c.Nudge(1, 0, false));
        Assert.Contains(_panels.Calls, call => call.StartsWith("move a"));
        Assert.Empty(_backend.Previews);
        Assert.False(lease.Dirty);
        Frame(lease, c, Anchors());
        c.Select(Key(HudBar.Health));
        c.Nudge(0, 1, false);
        Frame(lease, c, Anchors());
        Assert.Equal(2, c.ChangedCount);
        Assert.Equal(HudExit.Ask, c.Back());
    }

    [Fact]
    public void OnlyABarMovedStillAsksBeforeLeaving()
    {
        var (_lease_, c) = Start();
        c.Select(Key(HudBar.Health));
        Assert.Equal(HudExit.Close, c.Back());
        c.Nudge(1, 0, false);
        Frame(_lease_, c, Anchors());
        Assert.Equal(HudExit.Ask, c.Back());
    }

    // ---- apply and cancel ----

    [Fact]
    public void ApplySavesThePanelsThenTheBarsAndShowsTheSavedBarsAgain()
    {
        var (lease, c) = Start();
        c.Select(Key(HudBar.Health));
        c.Nudge(1, 0, false);
        var draft = lease.Layout;
        Assert.True(c.Apply());
        Assert.True(_panels.Applied);
        Assert.Equal([draft], _backend.Writes);
        Assert.Equal(draft, _backend.Saved);
        Assert.Equal(["preview", "write", "preview-off"], _backend.Order);
    }

    [Fact]
    public void ApplyWithoutABarChangeWritesNoBarsAndPreviewsNothing()
    {
        var panel = HudEditorModelTests.Make.Entry("a", new UiRect(10, 10, 50, 50));
        var (_, c) = Start(null, panel);
        Assert.True(c.Apply());
        Assert.Empty(_backend.Writes);
        Assert.Empty(_backend.Order);
    }

    [Fact]
    public void AnApplyTheLeaseRefusedSavesNoBarsEither()
    {
        var (lease, c) = Start();
        c.Select(Key(HudBar.Health));
        c.Nudge(1, 0, false);
        _panels.ApplyWorks = false;
        Assert.False(c.Apply());
        Assert.Empty(_backend.Writes);
        Assert.Null(_backend.Previews[^1]);
        Assert.False(lease.IsActive);
    }

    [Fact]
    public void CancelShowsTheSavedBarsAgainAndSavesNothing()
    {
        _backend.Saved = BarsOps.Move(BarsLayout.None, HudBar.Mana, 7, 0);
        var (lease, c) = Start();
        c.Select(Key(HudBar.Health));
        c.Nudge(1, 0, false);
        c.Cancel();
        Assert.True(_panels.Cancelled);
        Assert.Empty(_backend.Writes);
        Assert.Null(_backend.Previews[^1]);
        Assert.Equal(7, _backend.Saved.Mana.X);
        lease.Release();  // the arrange mode's end asks again: nothing more happens
        Assert.Equal(2, _backend.Previews.Count);
    }

    [Fact]
    public void ALeaseTakenAwayStillLetsGoOfTheBarsPreviewAtTheEnd()
    {
        var (lease, c) = Start();
        c.Select(Key(HudBar.Health));
        c.Nudge(1, 0, false);
        _panels.Held = false;
        Assert.False(c.Active);
        Assert.False(c.Nudge(1, 0, false) && lease.IsActive);
        lease.Release();
        Assert.Null(_backend.Previews[^1]);
    }

    [Fact]
    public void AnEntryOfABarWhoseHomeIsUnknownCannotBeMoved()
    {
        var lease = new HudBarsArrange(_panels, _backend);
        var entry = HudBarItems.Entry(HudBar.Health, BarEdit.None, new UiRect(100, 900, 200, 20));
        Assert.False(lease.MoveTo(entry, 120, 900));
        Assert.Empty(_backend.Previews);
    }
}
