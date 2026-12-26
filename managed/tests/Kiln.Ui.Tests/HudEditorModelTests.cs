// SPDX-License-Identifier: MIT
// The HUD editor's model (HudEditorModel.cs) with plain numbers, no game: entries and their groups, state badges, hit testing with
// nested rectangles, the drag's grab offset and clamping, snapping (and Alt's bypass), nudges, scale steps and their limits, the
// draft's dirty tracking, the controller's continuous inputs and where the arrange panel stands.
using Xunit;

#pragma warning disable KILNX033 // the redesign's experimental surface

namespace Kiln.HudEditorModelTests;

internal static class Make
{
    public static readonly UiRect Screen = new(0, 0, 1920, 1080);
    public static readonly HudPanelLayout Home = new(HudAnchor.TopLeft, 0, 0);

    public static HudEntry Entry(string id, UiRect rect, string owner = "Lantern Keeper", HudGroupKind kind = HudGroupKind.Mods, bool resizable = true,
        HudPanelLayout? layout = null, GameHudPart? part = null, HudAnchor? line = null, HudNoRect why = HudNoRect.None, float min = 0.5f, float max = 2f) =>
        new(kind == HudGroupKind.Mods ? owner.ToLowerInvariant().Replace(' ', '-') : "@kiln", id, id, owner, kind, rect, resizable, min, max, layout ?? Home,
            Home, part, line, why);

    public static HudEntry Part(GameHudPart part, UiRect rect, HudPanelLayout? layout = null, bool resizable = true) =>
        Entry(GameHudPartsPlan.Id(part), rect, "Game", HudGroupKind.Game, resizable, layout, part);
}

public sealed class EntryTests
{
    [Fact]
    public void AnEntryWithoutARectangleIsNotPickableAndSaysWhy()
    {
        var unseen = HudEntries.Unseen(GameHudPart.Boss, seen: false);
        Assert.False(unseen.HasRect);
        Assert.False(unseen.Editable);
        Assert.Equal(HudNoRect.NotSeen, unseen.Why);
        Assert.Equal("@kiln/game-boss", unseen.Key);
        var shownButNoPlace = HudEntries.Unseen(GameHudPart.Boss, seen: true);
        Assert.Equal(HudNoRect.NoPlace, shownButNoPlace.Why);
        // a registered panel nothing measured yet can still be edited (hide, reset)
        var unmeasured = Make.Entry("fps", default, why: HudNoRect.NotMeasured);
        Assert.False(unmeasured.HasRect);
        Assert.True(unmeasured.Editable);
    }

    [Fact]
    public void MergeAddsAGreyedEntryForEveryPartWithoutOneButNeverTheCrosshair()
    {
        var vitals = Make.Part(GameHudPart.Vitals, new UiRect(10, 900, 300, 100));
        var all = HudEntries.Merge([vitals], Enum.GetValues<GameHudPart>().Select(p => (p, p == GameHudPart.Vitals)));
        Assert.Single(all, e => e.Part == GameHudPart.Vitals);  // not twice
        Assert.DoesNotContain(all, e => e.Part == GameHudPart.Crosshair);
        Assert.DoesNotContain(all, e => e.Part == GameHudPart.MapEdge);
        Assert.Contains(all, e => e.Part == GameHudPart.StaminaRing);
        Assert.Equal(13, all.Count);
        Assert.All(all.Where(e => e.Part != GameHudPart.Vitals), e => Assert.Equal(HudNoRect.NotSeen, e.Why));
        // a part the game shows that has no entry (outside the measured space) is not "not seen"
        var placed = HudEntries.Merge([], [(GameHudPart.Chat, true)]);
        Assert.Equal(HudNoRect.NoPlace, Assert.Single(placed).Why);
    }

    [Fact]
    public void BadgesNameWhatDiffersFromTheDefaults()
    {
        var plain = Make.Entry("a", new UiRect(0, 0, 10, 10));
        Assert.Empty(HudEntries.Badges(plain));
        Assert.False(HudEntries.Edited(plain));
        var moved = plain with { Layout = Make.Home with { OffsetX = 40 } };
        Assert.Equal([HudBadgeKind.Moved], HudEntries.Badges(moved));
        var scaled = plain with { Layout = Make.Home with { Scale = 1.25f } };
        Assert.Equal([HudBadgeKind.Scaled], HudEntries.Badges(scaled));
        var all = plain with { Layout = Make.Home with { OffsetY = -3, Scale = 0.5f, Hidden = true } };
        Assert.Equal([HudBadgeKind.Moved, HudBadgeKind.Scaled, HudBadgeKind.Hidden], HudEntries.Badges(all));
        // an entry that cannot be scaled never reads as scaled; a different anchor is a move
        var fixedSize = plain with { Resizable = false, Layout = Make.Home with { Scale = 1.5f } };
        Assert.Empty(HudEntries.Badges(fixedSize));
        var anchored = plain with { Layout = new HudPanelLayout(HudAnchor.BottomRight, 0, 0) };
        Assert.Equal([HudBadgeKind.Moved], HudEntries.Badges(anchored));
        Assert.Equal("1.25", HudEntries.ScaleText(1.25f));
        Assert.Equal("1.5", HudEntries.ScaleText(1.5f));
        Assert.Equal("2", HudEntries.ScaleText(2f));
    }

    [Fact]
    public void TheWordsOfABadgeAndOfAnEntry()
    {
        var e = Make.Part(GameHudPart.Vitals, new UiRect(0, 0, 1, 1), Make.Home with { Scale = 1.25f });
        Assert.Equal("Scaled x1.25", HudNames.Badge(HudBadgeKind.Scaled, e));
        Assert.Equal("Moved", HudNames.Badge(HudBadgeKind.Moved, e));
        Assert.Equal("Hidden", HudNames.Badge(HudBadgeKind.Hidden, e));
        Assert.Equal("Vitals", HudNames.Of(e));
        var line = Make.Entry("hud-lines-TopLeft", new UiRect(0, 0, 1, 1), "Kiln", HudGroupKind.Lines, line: HudAnchor.TopLeft);
        Assert.Equal("Lines, top left", HudNames.Of(line));
        Assert.Equal("Fps counter", HudNames.Of(Make.Entry("fps", new UiRect(0, 0, 1, 1)) with { Title = "Fps counter" }));
        Assert.Equal("fps", HudNames.Of(Make.Entry("fps", new UiRect(0, 0, 1, 1)) with { Title = " " }));
        Assert.Equal("The game has not shown it yet", HudNames.Why(HudNoRect.NotSeen));
    }
}

public sealed class RowTests
{
    private static HudEntry Hidden(string id) => Make.Entry(id, new UiRect(0, 0, 10, 10), layout: Make.Home with { OffsetX = 5, Hidden = true });

    [Fact]
    public void TheRowsHaveNoIconSlot()
    {
        Assert.True(PageHud.RowOf(Make.Entry("a", new UiRect(0, 0, 10, 10))).SmallIcon);
        var unseen = PageHud.RowOf(HudEntries.Unseen(GameHudPart.Boss, false));
        Assert.True(unseen.SmallIcon);
        Assert.Equal("The game has not shown it yet", unseen.Trailing);
    }

    [Fact]
    public void ThePageRowKeepsHiddenAsABadgeAndThePanelRowPutsItInTheSubtitle()
    {
        var e = Hidden("a");
        var page = PageHud.RowOf(e);
        Assert.Equal("Hidden", page.Badge);
        Assert.Equal("Moved", page.Trailing);
        var panel = PageHud.RowOf(e, badge: false);
        Assert.Null(panel.Badge);  // no badge takes the title's room
        Assert.EndsWith("Moved, Hidden", panel.Title);
        Assert.StartsWith("a · ", panel.Title);
    }
}

public sealed class ListTests
{
    [Fact]
    public void GroupsAreTheGameThenEachModByNameThenTheLineBoxes()
    {
        var entries = new List<HudEntry>
        {
            Make.Entry("hud-lines-BottomRight", new UiRect(0, 0, 9, 9), "Kiln", HudGroupKind.Lines, line: HudAnchor.BottomRight),
            Make.Entry("b2", new UiRect(0, 0, 9, 9), "Zephyr"),
            Make.Entry("a1", new UiRect(0, 0, 9, 9), "alchemy"),
            Make.Entry("b1", new UiRect(0, 0, 9, 9), "Zephyr") with { Title = "Aura" },
            Make.Part(GameHudPart.Hotbar, new UiRect(0, 0, 9, 9)),
            Make.Part(GameHudPart.Buffs, new UiRect(0, 0, 9, 9)),
            Make.Part(GameHudPart.Vitals, new UiRect(0, 0, 9, 9)),
            Make.Entry("hud-lines-TopLeft", new UiRect(0, 0, 9, 9), "Kiln", HudGroupKind.Lines, line: HudAnchor.TopLeft),
        };
        var groups = HudList.Groups(entries);
        Assert.Equal([HudGroupKind.Game, HudGroupKind.Mods, HudGroupKind.Mods, HudGroupKind.Lines], groups.Select(g => g.Kind));
        Assert.Equal(["", "alchemy", "Zephyr", ""], groups.Select(g => g.Caption));
        // a part sits right after the one it is inside; a mod's panels by title; the line boxes by anchor
        Assert.Equal(["game-vitals", "game-buffs", "game-hotbar"], groups[0].Entries.Select(e => e.Id));
        Assert.Equal(["b1", "b2"], groups[2].Entries.Select(e => e.Id));  // "Aura" before "b2"
        Assert.Equal(["hud-lines-TopLeft", "hud-lines-BottomRight"], groups[3].Entries.Select(e => e.Id));
        Assert.Equal(8, HudList.Flat(groups).Count);
        Assert.Equal("The game's HUD", HudNames.Of(groups[0]));
        Assert.Equal("alchemy", HudNames.Of(groups[1]));
        Assert.Equal("Line boxes", HudNames.Of(groups[3]));
    }

    [Fact]
    public void DistinctModsWithTheSameDisplayNameStaySeparateGroups()
    {
        var a = new HudEntry("mod-a", "p1", "Panel A", "HUD Helper", HudGroupKind.Mods, new UiRect(0, 0, 10, 10), true, 0.5f, 2f, Make.Home, Make.Home);
        var b = new HudEntry("mod-b", "p2", "Panel B", "HUD Helper", HudGroupKind.Mods, new UiRect(20, 0, 10, 10), true, 0.5f, 2f, Make.Home, Make.Home);
        var groups = HudList.Groups([b, a]);
        Assert.Equal(2, groups.Count);
        Assert.Equal(["mod-a/p1"], groups[0].Entries.Select(e => e.Key));
        Assert.Equal(["mod-b/p2"], groups[1].Entries.Select(e => e.Key));
    }

    [Fact]
    public void EmptyGroupsAreLeftOutAndNothingGivesNoGroups()
    {
        Assert.Empty(HudList.Groups([]));
        var only = HudList.Groups([Make.Entry("a", new UiRect(0, 0, 1, 1))]);
        Assert.Equal(HudGroupKind.Mods, Assert.Single(only).Kind);
    }

    [Fact]
    public void CyclingStepsThroughThePickableEntriesAndWraps()
    {
        var a = Make.Entry("a", new UiRect(0, 0, 10, 10));
        var gone = Make.Part(GameHudPart.Boss, default) with { Why = HudNoRect.NotSeen };
        var b = Make.Entry("b", new UiRect(20, 0, 10, 10));
        var c = Make.Entry("c", new UiRect(40, 0, 10, 10));
        IReadOnlyList<HudEntry> order = [a, gone, b, c];
        Assert.Equal(a.Key, HudList.Step(order, null, 1));
        Assert.Equal(c.Key, HudList.Step(order, null, -1));
        Assert.Equal(b.Key, HudList.Step(order, a.Key, 1));  // the one without a rectangle is skipped
        Assert.Equal(a.Key, HudList.Step(order, c.Key, 1));
        Assert.Equal(c.Key, HudList.Step(order, a.Key, -1));
        Assert.Equal(a.Key, HudList.Step(order, "nope/gone", 1));
        Assert.Null(HudList.Step([gone], null, 1));
        Assert.Null(HudList.Step([], "x", -1));
    }

    [Fact]
    public void AnInnerPartAndItsOuterPartAreOneFamily()
    {
        var vitals = Make.Part(GameHudPart.Vitals, new UiRect(0, 0, 10, 10));
        var buffs = Make.Part(GameHudPart.Buffs, new UiRect(0, 0, 5, 5));
        var hotbar = Make.Part(GameHudPart.Hotbar, new UiRect(0, 0, 5, 5));
        var oxygen = Make.Part(GameHudPart.Oxygen, new UiRect(0, 0, 2, 2));
        var all = new[] { vitals, buffs, hotbar, oxygen };
        Assert.Equal(new[] { vitals.Key, buffs.Key }.Order(), HudList.Family(vitals, all).Order());
        Assert.Equal(new[] { vitals.Key, buffs.Key }.Order(), HudList.Family(buffs, all).Order());
        Assert.Equal(new[] { hotbar.Key, oxygen.Key }.Order(), HudList.Family(hotbar, all).Order());  // the meter is in the hotbar
        Assert.Equal(new[] { hotbar.Key, oxygen.Key }.Order(), HudList.Family(oxygen, all).Order());
        Assert.True(HudList.IsInner(oxygen));
        Assert.False(HudList.IsInner(hotbar));
        Assert.True(HudList.IsInner(buffs));
        Assert.False(HudList.IsInner(vitals));
        Assert.False(HudList.IsInner(Make.Entry("x", new UiRect(0, 0, 1, 1))));
    }
}

public sealed class HitTests
{
    [Fact]
    public void TheSmallestRectangleUnderThePointerWinsSoAnInnerPartCanBePicked()
    {
        var vitals = Make.Part(GameHudPart.Vitals, new UiRect(100, 100, 400, 200));
        var buffs = Make.Part(GameHudPart.Buffs, new UiRect(120, 120, 100, 30));
        IReadOnlyList<HudEntry> entries = [vitals, buffs];
        Assert.Equal(buffs.Key, HudGeometry.Pick(entries, 150, 130)!.Key);
        Assert.Equal(vitals.Key, HudGeometry.Pick(entries, 300, 250)!.Key);
        // the order in the list does not matter
        Assert.Equal(buffs.Key, HudGeometry.Pick([buffs, vitals], 150, 130)!.Key);
        Assert.Null(HudGeometry.Pick(entries, 10, 10));
    }

    [Fact]
    public void EqualRectanglesGoToTheLaterOneWhichIsDrawnOnTop()
    {
        var a = Make.Entry("a", new UiRect(0, 0, 50, 50));
        var b = Make.Entry("b", new UiRect(0, 0, 50, 50));
        Assert.Equal("b", HudGeometry.Pick([a, b], 10, 10)!.Id);
        Assert.Equal("a", HudGeometry.Pick([b, a], 10, 10)!.Id);
    }

    [Fact]
    public void TheLeftAndTopEdgesAreInAndTheRightAndBottomEdgesAreOut()
    {
        var a = Make.Entry("a", new UiRect(10, 10, 20, 20));
        Assert.NotNull(HudGeometry.Pick([a], 10, 10));
        Assert.NotNull(HudGeometry.Pick([a], 29.9f, 29.9f));
        Assert.Null(HudGeometry.Pick([a], 30, 15));
        Assert.Null(HudGeometry.Pick([a], 15, 30));
        Assert.Null(HudGeometry.Pick([a], 9.9f, 15));
    }

    [Fact]
    public void HiddenEntriesCanBePickedAndEntriesWithoutARectangleCannot()
    {
        var hidden = Make.Entry("h", new UiRect(0, 0, 50, 50), layout: Make.Home with { Hidden = true });
        var none = Make.Part(GameHudPart.Boss, new UiRect(0, 0, 500, 500)) with { Why = HudNoRect.NotSeen };
        Assert.Equal("h", HudGeometry.Pick([none, hidden], 10, 10)!.Id);
        Assert.Null(HudGeometry.Pick([none], 10, 10));
    }
}

public sealed class DragTests
{
    [Fact]
    public void TheGrabOffsetIsKeptWhereverThePointerGoes()
    {
        var rect = new UiRect(400, 300, 200, 100);
        var grab = HudGeometry.GrabAt(rect, 430, 320);
        Assert.Equal((30f, 20f), (grab.DX, grab.DY));
        Assert.Equal((570f, 480f), HudGeometry.DragTo(grab, 600, 500, 200, 100, Make.Screen));
    }

    [Fact]
    public void ADragNeverLeavesTheScreen()
    {
        var grab = new HudGeometry.Grab(30, 20);
        Assert.Equal((0f, 0f), HudGeometry.DragTo(grab, 5, 5, 200, 100, Make.Screen));
        Assert.Equal((1720f, 980f), HudGeometry.DragTo(grab, 5000, 5000, 200, 100, Make.Screen));
        // a rectangle larger than the screen sits at its top left
        Assert.Equal((0f, 0f), HudGeometry.DragTo(grab, 500, 500, 2500, 1500, Make.Screen));
    }

    [Fact]
    public void ArrowKeysMoveOnePixelAndShiftTenKeptOnScreen()
    {
        var rect = new UiRect(100, 100, 50, 50);
        Assert.Equal((101f, 100f), HudGeometry.Nudge(rect, 1, 0, false, Make.Screen));
        Assert.Equal((100f, 99f), HudGeometry.Nudge(rect, 0, -1, false, Make.Screen));
        Assert.Equal((90f, 110f), HudGeometry.Nudge(rect, -1, 1, true, Make.Screen));
        Assert.Equal((0f, 0f), HudGeometry.Nudge(new UiRect(3, 0, 50, 50), -1, -1, true, Make.Screen));
        Assert.Equal((1870f, 1030f), HudGeometry.Nudge(new UiRect(1865, 1025, 50, 50), 1, 1, true, Make.Screen));
    }
}

public sealed class SnapTests
{
    private static readonly UiRect Other = new(500, 400, 200, 100);

    [Fact]
    public void ARectangleNearTheScreensEdgeSnapsToItWithAGuide()
    {
        var s = HudGeometry.Snap(4, 700, 200, 100, Make.Screen, [], 6, enabled: true, bypass: false);
        Assert.Equal(0, s.X);
        Assert.Equal(0f, s.GuideX);
        Assert.Equal(700, s.Y);
        Assert.Null(s.GuideY);
        var right = HudGeometry.Snap(1715, 700, 200, 100, Make.Screen, [], 6, true, false);
        Assert.Equal(1720, right.X);
        Assert.Equal(1920f, right.GuideX);
    }

    [Fact]
    public void ItsCentreSnapsToTheScreensCentreLines()
    {
        var s = HudGeometry.Snap(862, 492, 200, 100, Make.Screen, [], 6, true, false);
        Assert.Equal((860f, 490f), (s.X, s.Y));
        Assert.Equal((960f, 540f), (s.GuideX!.Value, s.GuideY!.Value));
    }

    [Fact]
    public void ItSnapsToAnotherEntrysEdgesAndCentreLines()
    {
        // its left edge to the other's right edge (700), its top to the other's top (400)
        var s = HudGeometry.Snap(703, 398, 150, 80, Make.Screen, [Other], 6, true, false);
        Assert.Equal((700f, 400f), (s.X, s.Y));
        Assert.Equal(700f, s.GuideX);
        Assert.Equal(400f, s.GuideY);
        // its centre to the other's centre
        var c = HudGeometry.Snap(1000, 700, 100, 100, Make.Screen, [new UiRect(980, 0, 140, 50)], 6, true, false);
        Assert.Equal(1000, c.X);
    }

    [Fact]
    public void TheNearestLineWinsAndNothingFartherThanTheThresholdSnaps()
    {
        // lines of the others at 600, 620, 640 and 610, 660, 710; the rectangle's own at 605, 606, 607: 610 is 3 away, 600 is 5
        var near = HudGeometry.Snap(605, 700, 2, 50, Make.Screen, [new UiRect(600, 0, 40, 10), new UiRect(610, 0, 100, 10)], 6, true, false);
        Assert.Equal(608f, near.X);
        Assert.Equal(610f, near.GuideX);
        var far = HudGeometry.Snap(530, 700, 100, 50, Make.Screen, [Other], 6, true, false);
        Assert.Equal((530f, 700f), (far.X, far.Y));
        Assert.Null(far.GuideX);
    }

    [Fact]
    public void SnapOffAndTheAltBypassLeaveThePositionAlone()
    {
        var off = HudGeometry.Snap(4, 3, 200, 100, Make.Screen, [], 6, enabled: false, bypass: false);
        Assert.Equal((4f, 3f), (off.X, off.Y));
        Assert.Null(off.GuideX);
        var alt = HudGeometry.Snap(4, 3, 200, 100, Make.Screen, [], 6, enabled: true, bypass: true);
        Assert.Equal((4f, 3f), (alt.X, alt.Y));
        Assert.Null(alt.GuideY);
    }

    [Fact]
    public void ASnapNeverLeavesTheScreen()
    {
        // snapping its right edge to a line left of the screen edge cannot push it out
        var s = HudGeometry.Snap(1830, 10, 100, 50, Make.Screen, [new UiRect(1800, 0, 140, 5)], 6, true, false);
        Assert.InRange(s.X, 0, 1820);
    }

    [Fact]
    public void TheThresholdGrowsWithTheDisplayButNotBelowFour()
    {
        Assert.Equal(6f, HudGeometry.SnapThreshold(1080));
        Assert.Equal(12f, HudGeometry.SnapThreshold(2160));
        Assert.Equal(4f, HudGeometry.SnapThreshold(480));
    }
}

public sealed class ScaleTests
{
    [Fact]
    public void AStepIsFiveHundredthsInTheDirection()
    {
        var e = Make.Entry("a", new UiRect(0, 0, 1, 1));
        Assert.Equal(1.05f, HudGeometry.ScaleBy(e, 1));
        Assert.Equal(0.95f, HudGeometry.ScaleBy(e, -1));
        Assert.Equal(1.15f, HudGeometry.ScaleBy(e, 3));
    }

    [Fact]
    public void AnOffGridScaleStepsToTheNextMultiple()
    {
        var e = Make.Entry("a", new UiRect(0, 0, 1, 1), layout: Make.Home with { Scale = 0.97f });
        Assert.Equal(1.0f, HudGeometry.ScaleBy(e, 1));
        Assert.Equal(0.95f, HudGeometry.ScaleBy(e, -1));
    }

    [Fact]
    public void StepsStayWithinTheEntrysLimitsAndSayNothingAtThem()
    {
        var top = Make.Entry("a", new UiRect(0, 0, 1, 1), layout: Make.Home with { Scale = 1.98f });
        Assert.Equal(2.0f, HudGeometry.ScaleBy(top, 1));
        var atTop = top with { Layout = Make.Home with { Scale = 2f } };
        Assert.Null(HudGeometry.ScaleBy(atTop, 1));
        var atBottom = top with { Layout = Make.Home with { Scale = 0.5f } };
        Assert.Null(HudGeometry.ScaleBy(atBottom, -1));
        Assert.Equal(0.55f, HudGeometry.ScaleBy(atBottom, 1));
        var narrow = Make.Entry("n", new UiRect(0, 0, 1, 1), min: 0.8f, max: 1.1f);
        Assert.Equal(1.1f, HudGeometry.ScaleBy(narrow, 5));
        Assert.Equal(0.8f, HudGeometry.ScaleBy(narrow, -9));
    }

    [Fact]
    public void AnEntryThatCannotBeScaledHasNoSteps()
    {
        var fixedSize = Make.Entry("a", new UiRect(0, 0, 1, 1), resizable: false);
        Assert.Null(HudGeometry.ScaleBy(fixedSize, 1));
        Assert.Null(HudGeometry.ScaleBy(Make.Entry("b", new UiRect(0, 0, 1, 1)), 0));
        Assert.Null(HudGeometry.ScaleBy(Make.Entry("c", new UiRect(0, 0, 1, 1), layout: Make.Home with { Scale = float.NaN }), 1));
    }
}

public sealed class DraftTests
{
    [Fact]
    public void NothingDiffersUntilALayoutChanges()
    {
        var a = Make.Entry("a", new UiRect(0, 0, 10, 10));
        var b = Make.Entry("b", new UiRect(0, 0, 10, 10));
        var draft = new HudDraft();
        draft.Begin([a, b]);
        Assert.False(draft.Dirty([a, b]));
        var moved = a with { Layout = a.Layout with { OffsetX = 12 } };
        Assert.True(draft.Dirty([moved, b]));
        Assert.True(draft.IsChanged(moved));
        Assert.False(draft.IsChanged(b));
        Assert.Equal(1, draft.Changed([moved, b]));
        // put back as it began: clean again
        Assert.False(draft.Dirty([a, b]));
    }

    [Fact]
    public void TinyNoiseIsNotAChangeButAHideIs()
    {
        var a = Make.Entry("a", new UiRect(0, 0, 10, 10), layout: Make.Home with { OffsetX = 10, Scale = 1.5f });
        var draft = new HudDraft();
        draft.Begin([a]);
        Assert.False(draft.Dirty([a with { Layout = a.Layout with { OffsetX = 10.004f, Scale = 1.5001f } }]));
        Assert.True(draft.Dirty([a with { Layout = a.Layout with { Hidden = true } }]));
        Assert.True(draft.Dirty([a with { Layout = a.Layout with { Scale = 1.55f } }]));
    }

    [Fact]
    public void AnEntryThatComesLaterCountsFromItsFirstLayout()
    {
        var a = Make.Entry("a", new UiRect(0, 0, 10, 10));
        var late = Make.Part(GameHudPart.Chat, new UiRect(0, 0, 5, 5), Make.Home with { OffsetX = 30 });
        var draft = new HudDraft();
        draft.Begin([a]);
        Assert.False(draft.Dirty([a, late]));  // not known yet: not a change
        draft.Note([a, late]);
        Assert.False(draft.Dirty([a, late]));
        Assert.True(draft.Dirty([a, late with { Layout = Make.Home }]));
    }

    [Fact]
    public void AnEntryWithNoPanelIsNeverPartOfIt()
    {
        var unseen = HudEntries.Unseen(GameHudPart.Boss, false);
        var draft = new HudDraft();
        draft.Begin([unseen]);
        Assert.False(draft.Dirty([unseen with { Layout = Make.Home with { OffsetX = 5 } }]));
    }
}

public sealed class PadMotionTests
{
    [Fact]
    public void TheStickMovesFasterTheFartherItIsPushedAndDownIsPositive()
    {
        var (fx, fy) = HudPadMotion.Stick(1, 0, 1, 1080);
        Assert.Equal(900f, fx, 1);
        Assert.Equal(0f, fy, 3);
        var (hx, _) = HudPadMotion.Stick(0.5f, 0, 1, 1080);
        Assert.Equal(225f, hx, 1);  // half a push is a quarter of the speed
        var (_, up) = HudPadMotion.Stick(0, 1, 1, 1080);
        Assert.True(up < 0);  // the stick's up is the screen's up
        var (_, down) = HudPadMotion.Stick(0, -1, 1, 1080);
        Assert.True(down > 0);
    }

    [Fact]
    public void TheSpeedFollowsTheFrameTimeAndTheDisplay()
    {
        Assert.Equal(15f, HudPadMotion.Stick(1, 0, 1 / 60f, 1080).X, 3);
        Assert.Equal(30f, HudPadMotion.Stick(1, 0, 1 / 60f, 2160).X, 3);
        Assert.Equal((0f, 0f), HudPadMotion.Stick(1, 1, 0, 1080));
        Assert.Equal((0f, 0f), HudPadMotion.Stick(0, 0, 1, 1080));
        Assert.Equal((0f, 0f), HudPadMotion.Stick(float.NaN, 0, 1, 1080));
    }

    [Fact]
    public void TheTriggersScaleUpAndDownAsNotchesPerSecond()
    {
        Assert.Equal(12f, HudPadMotion.Triggers(0, 1, 1), 3);  // 0.6 a second is twelve notches of 0.05
        Assert.Equal(-6f, HudPadMotion.Triggers(0.5f, 0, 1), 3);
        Assert.Equal(0f, HudPadMotion.Triggers(1, 1, 1), 3);
        Assert.Equal(0f, HudPadMotion.Triggers(0, 1, 0), 3);
    }

    [Fact]
    public void WholeStepsComeDueAndTheRestCarriesOn()
    {
        var a = new HudAccumulator();
        Assert.Equal(0, a.Add(0.4f));
        Assert.Equal(0, a.Add(0.4f));
        Assert.Equal(1, a.Add(0.4f));  // 1.2 so far: one step, 0.2 left
        Assert.Equal(2, a.Add(1.9f));  // 2.1
        Assert.Equal(-1, a.Add(-1.2f));  // 0.1 - 1.2
        a.Clear();
        Assert.Equal(0, a.Add(0.9f));
        Assert.Equal(0, a.Add(float.NaN));
    }
}

public sealed class DockTests
{
    [Fact]
    public void ThePanelStepsToTheOtherSideWhenItCoversTheSelection()
    {
        var panel = new UiRect(1400, 100, 470, 800);
        var selection = new UiRect(1500, 300, 100, 50);
        var to = HudDock.Avoid(panel, selection, Make.Screen);
        Assert.Equal((HudDock.Margin, 100f), to);
        // from the left half it goes right
        var left = new UiRect(50, 100, 470, 800);
        Assert.Equal((1920 - 470 - HudDock.Margin, 100f), HudDock.Avoid(left, new UiRect(100, 300, 100, 50), Make.Screen));
    }

    [Fact]
    public void ThePanelStaysWhenItDoesNotCoverTheSelectionOrNeitherSideIsClear()
    {
        var panel = new UiRect(1400, 100, 470, 800);
        Assert.Null(HudDock.Avoid(panel, new UiRect(100, 300, 100, 50), Make.Screen));
        Assert.Null(HudDock.Avoid(panel, null, Make.Screen));
        // a selection as wide as the display covers both sides
        Assert.Null(HudDock.Avoid(panel, new UiRect(0, 300, 1920, 50), Make.Screen));
        // a narrow display never docks to a negative coordinate
        var narrow = new UiRect(0, 0, 500, 800);
        var widePanel = new UiRect(0, 100, 480, 600);
        var dodged = HudDock.Avoid(widePanel, new UiRect(0, 300, 10, 50), narrow);
        Assert.NotNull(dodged);
        Assert.InRange(dodged!.Value.X, 0f, 20f);
    }

    [Fact]
    public void TheInspectorFooterDetectsWhenButtonsWouldCollide()
    {
        Assert.True(PageHud.ButtonsFit(260, 140, 14, 500));
        Assert.True(PageHud.ButtonsFit(260, 140, 14, 414));
        Assert.False(PageHud.ButtonsFit(370, 210, 14, 500));
    }
}
