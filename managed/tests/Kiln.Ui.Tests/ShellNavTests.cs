// SPDX-License-Identifier: MIT
// The Kiln shell's model without drawing (ShellNav.cs, ShellHints.cs; lane C1 of the in-game UI redesign): sections and
// LB / RB wrapping, each section's route stack and focus memory, the B / Esc back order, the open / close / section motion
// on the design's tokens (and immediate with reduced motion), the hint bar's order per device. No game.
using Xunit;

#pragma warning disable KILNX033 // the redesign's experimental surface

namespace Kiln.ShellNavTests;

public sealed class SectionTests
{
    private static ShellNav Opened(ShellSection? at = null)
    {
        var n = new ShellNav();
        n.Open(at);
        return n;
    }

    [Fact]
    public void StepsWrapThroughTheSixSectionsInRailOrder()
    {
        var n = Opened();
        Assert.Equal(ShellSection.Mods, n.Section);
        var seen = new List<ShellSection>();
        for (var i = 0; i < 6; i++)
        {
            Assert.True(n.Step(1));
            seen.Add(n.Section);
        }
        Assert.Equal([ShellSection.Settings, ShellSection.Keys, ShellSection.Server, ShellSection.Conflicts, ShellSection.Tools,
            ShellSection.Mods], seen);
        Assert.True(n.Step(-1));
        Assert.Equal(ShellSection.Tools, n.Section);
    }

    [Fact]
    public void CommandsWaitsOffTheRailUntilListedThenStepsAfterServer()
    {
        var n = Opened();
        Assert.False(n.IsListed(ShellSection.Commands));  // the main menu's rail: the six
        Assert.False(n.Go(ShellSection.Commands));
        n.SetListed(ShellSection.Commands, true);  // in a world (KilnShell lists it)
        Assert.True(n.Go(ShellSection.Server));
        Assert.True(n.Step(1));
        Assert.Equal(ShellSection.Commands, n.Section);
        Assert.True(n.Step(1));
        Assert.Equal(ShellSection.Conflicts, n.Section);
        // a mod's section goes after Conflicts; Commands keeps its place and its listing
        n.SetModSections([(ShellSection)ShellNav.Count], []);
        Assert.Equal([ShellSection.Mods, ShellSection.Settings, ShellSection.Keys, ShellSection.Hud, ShellSection.Server, ShellSection.Commands, ShellSection.Conflicts,
            (ShellSection)ShellNav.Count, ShellSection.Tools], n.Order);
        Assert.True(n.IsListed(ShellSection.Commands));
        n.SetModSections([], [(ShellSection)ShellNav.Count]);
        Assert.True(n.IsListed(ShellSection.Commands));
    }

    [Fact]
    public void AnUnlistedSectionIsSkippedAndModsCannotBeUnlisted()
    {
        var n = Opened();
        n.SetListed(ShellSection.Tools, false);
        n.SetListed(ShellSection.Mods, false);
        Assert.True(n.IsListed(ShellSection.Mods));
        Assert.True(n.Step(-1));
        Assert.Equal(ShellSection.Conflicts, n.Section);
        Assert.False(n.Go(ShellSection.Tools));
        Assert.Equal(ShellSection.Conflicts, n.Section);
        Assert.Equal(ShellSection.Mods, n.Next(ShellSection.Conflicts, 1));
    }

    [Fact]
    public void TakingTheShownSectionOffTheRailShowsMods()
    {
        var n = Opened(ShellSection.Tools);
        n.SetListed(ShellSection.Tools, false);
        Assert.Equal(ShellSection.Mods, n.Section);
    }

    [Fact]
    public void NothingStepsWhileClosed()
    {
        var n = new ShellNav();
        Assert.False(n.Step(1));
        Assert.Equal(ShellSection.Mods, n.Section);
    }

    [Fact]
    public void ChoosingTheShownSectionAgainIsAReselectNotASwitch()
    {
        var n = Opened(ShellSection.Settings);
        n.TakeEntry();
        Assert.False(n.Go(ShellSection.Settings));
        Assert.Equal(ShellEntry.Reselected, n.TakeEntry());
        Assert.Equal(ShellEntry.None, n.TakeEntry());
    }

    [Fact]
    public void OpenReportsOnceAndKeepsTheLastSection()
    {
        var n = Opened(ShellSection.Keys);
        Assert.Equal(ShellEntry.Opened, n.TakeEntry());
        Assert.Equal(ShellEntry.None, n.TakeEntry());
        n.Close();
        Assert.False(n.IsOpen);
        n.Open();
        Assert.Equal(ShellSection.Keys, n.Section);
        n.Open(ShellSection.Server);
        Assert.Equal(ShellSection.Server, n.Section);
    }
}

public sealed class RouteAndFocusTests
{
    private static ShellNav Opened(ShellSection? at = null)
    {
        var n = new ShellNav();
        n.Open(at);
        return n;
    }

    [Fact]
    public void EachSectionKeepsItsRouteAcrossSwitchesAndClosing()
    {
        var n = Opened(ShellSection.Settings);
        n.Push("owner/flame-altars");
        Assert.Equal(1, n.Depth);
        Assert.True(n.Go(ShellSection.Keys));
        Assert.Equal("", n.Route);
        Assert.True(n.Go(ShellSection.Settings));
        Assert.Equal("owner/flame-altars", n.Route);
        n.Close();
        n.Open();
        Assert.Equal("owner/flame-altars", n.Route);
    }

    [Fact]
    public void ReturningToASectionAsksForItsRememberedControl()
    {
        var n = Opened();
        n.TakeDefaultFocus();
        n.Focused("mod:hearth-home");
        Assert.True(n.Go(ShellSection.Keys));
        Assert.Equal("", n.FocusWanted);  // nothing remembered in Keys yet: the page's default control
        Assert.True(n.TakeDefaultFocus());
        n.Focused("bind:2:keys");
        Assert.True(n.Go(ShellSection.Mods));
        Assert.Equal("mod:hearth-home", n.FocusWanted);
        Assert.False(n.TakeFocus("mod:flame-altars"));
        Assert.False(n.TakeDefaultFocus());
        Assert.True(n.TakeFocus("mod:hearth-home"));
        Assert.False(n.TakeFocus("mod:hearth-home"));  // once
        Assert.True(n.Go(ShellSection.Keys));
        Assert.True(n.TakeFocus("bind:2:keys"));
    }

    [Fact]
    public void ReopeningRestoresTheFocusOfTheSectionItClosedOn()
    {
        var n = Opened(ShellSection.Server);
        n.Focused("window:greeting");
        n.Close();
        Assert.Null(n.FocusWanted);
        n.Open();
        Assert.True(n.TakeFocus("window:greeting"));
    }

    [Fact]
    public void BackFromAFormRestoresTheRowThatOpenedIt()
    {
        var n = Opened(ShellSection.Settings);
        n.Focused("owner:flame-altars");
        n.Push("owner/flame-altars");
        Assert.Equal(ShellEntry.Pushed, n.TakeEntry());
        Assert.True(n.TakeDefaultFocus());  // a form never seen: its first field
        n.Focused("field:radius");
        Assert.Equal(ShellBackStep.Popped, n.Back(false, false));
        Assert.Equal("", n.Route);
        Assert.Equal(ShellEntry.Returned, n.TakeEntry());
        Assert.True(n.TakeFocus("owner:flame-altars"));
        // the form's own field is remembered for the next visit
        n.Push("owner/flame-altars");
        Assert.True(n.TakeFocus("field:radius"));
    }

    [Fact]
    public void PopToRootLeavesEveryLevel()
    {
        var n = Opened(ShellSection.Settings);
        n.Push("owner/kiln");
        n.Push("owner/kiln/look");
        n.PopToRoot();
        Assert.Equal(0, n.Depth);
        Assert.False(n.Pop());
    }

    [Fact]
    public void ARememberedControlThatNeverShowsGivesWayToTheDefaultThenNothing()
    {
        var n = Opened();
        n.Focused("mod:gone");
        n.Go(ShellSection.Keys);
        n.Go(ShellSection.Mods);
        Assert.Equal("mod:gone", n.FocusWanted);
        for (var i = 0; i < ShellNav.FocusPatience; i++) n.EndFrame();
        Assert.Equal("", n.FocusWanted);
        for (var i = 0; i < ShellNav.FocusPatience; i++) n.EndFrame();
        Assert.Null(n.FocusWanted);
    }

    [Fact]
    public void ThePlayersOwnMoveWinsOverALateRestore()
    {
        var n = Opened();
        n.Focused("mod:a");
        n.Go(ShellSection.Keys);
        n.Go(ShellSection.Mods);
        n.Focused("mod:b");  // the same frame as the ask: ImGui's old focus, the restore still comes
        Assert.Equal("mod:a", n.FocusWanted);
        n.EndFrame();
        n.Focused("mod:b");  // a frame later: the player moved
        Assert.Null(n.FocusWanted);
    }
}

public sealed class BackTests
{
    private static ShellNav Opened(ShellSection? at = null)
    {
        var n = new ShellNav();
        n.Open(at);
        return n;
    }

    [Fact]
    public void TheOrderIsModalPageRouteClose()
    {
        var n = Opened(ShellSection.Settings);
        n.Push("owner/kiln");
        n.Focused("field:look");
        Assert.Equal(ShellBackStep.Modal, n.Back(modalTookIt: true, pageTookIt: true));
        Assert.Equal(ShellBackStep.Page, n.Back(false, pageTookIt: true));
        Assert.Equal(1, n.Depth);
        Assert.Equal(ShellBackStep.Popped, n.Back(false, false));
        Assert.Equal(ShellBackStep.Close, n.Back(false, false));
        Assert.True(n.IsOpen);  // the caller closes (motion, sound)
    }

    /// <summary>GitHub kiln#182: after the controller moved through the menu, Esc / B did not close it. Back moved the focus to
    /// the rail first; and Dear ImGui's own navigation clears the focus on that same Esc / B at the frame's start, so the rail
    /// had lost it before the shell looked, and every later press "moved to the rail" again (until a mouse move). Back never
    /// just moves the focus: with nothing open the first press closes, wherever the focus is.</summary>
    [Fact]
    public void ControllerBackClosesOnTheFirstPressWhereverTheFocusIs()
    {
        var n = Opened(ShellSection.Mods);
        n.Focused("mod:flame-altars");  // the controller's focus on a row of the page
        Assert.Equal(ShellBackStep.Close, n.Back(false, false));
        Assert.False(ShellNav.Unwound(ShellBackStep.Close));
    }

    [Fact]
    public void ANestedLevelClosesFirstAndTheMenuOnTheNextPress()
    {
        var n = Opened(ShellSection.Settings);
        n.Push("owner/kiln");
        n.Focused("field:look");
        Assert.Equal(ShellBackStep.Popped, n.Back(false, false));
        Assert.True(ShellNav.Unwound(ShellBackStep.Popped));
        Assert.Equal(ShellBackStep.Close, n.Back(false, false));
    }

    [Fact]
    public void BackDoesNothingWhileClosed() => Assert.Equal(ShellBackStep.None, new ShellNav().Back(true, true));
}

public sealed class MotionTests
{
    private static UiTokens Reduced()
    {
        var t = UiGameLook.Defaults();
        unsafe
        {
            for (var i = 0; i < 16; i++)
                if (i is not 6 and not 8) t.Motion[i] = 0;  // what kiln.ui.theme does with reduced motion (cooldowns stay)
        }
        t.Flags |= 1;
        return new UiTokens(t);
    }

    [Fact]
    public void OpeningRisesSixUnitsOver220Milliseconds()
    {
        var t = UiGameLook.Tokens;
        var m = new ShellMotion();
        Assert.False(m.Visible);
        m.Open(1000, t);
        var (a0, d0) = m.Pose(1000, t);
        Assert.Equal(0, a0, 3);
        Assert.Equal(6, d0, 3);
        var (aMid, dMid) = m.Pose(1110, t);
        Assert.InRange(aMid, 0.5f, 0.99f);  // the standard curve is fast early
        Assert.Equal(6 * (1 - aMid), dMid, 3);
        Assert.Equal(ShellMotion.Phase.Opening, m.State);
        Assert.Equal((1f, 0f), m.Pose(1220, t));
        Assert.Equal(ShellMotion.Phase.Open, m.State);
    }

    [Fact]
    public void ClosingEasesOutOver150Milliseconds()
    {
        var t = UiGameLook.Tokens;
        var m = new ShellMotion();
        m.Open(0, t);
        m.Pose(500, t);
        m.Close(500, t);
        Assert.True(m.Visible);
        var (aEarly, _) = m.Pose(530, t);
        Assert.InRange(aEarly, 0.9f, 1f);  // ease-in: slow at first
        var (aEnd, dEnd) = m.Pose(650, t);
        Assert.Equal(0, aEnd, 3);
        Assert.Equal(6, dEnd, 3);
        Assert.False(m.Visible);
    }

    [Fact]
    public void ACloseDuringTheOpenReversesFromWhereItWas()
    {
        var t = UiGameLook.Tokens;
        var m = new ShellMotion();
        m.Open(0, t);
        var (mid, _) = m.Pose(50, t);
        m.Close(50, t);
        var (start, _) = m.Pose(50, t);
        Assert.Equal(mid, start, 3);
        m.Open(60, t);
        var (back, _) = m.Pose(60, t);
        Assert.InRange(back, 0.01f, mid);
    }

    [Fact]
    public void ReducedMotionOpensAndClosesAtOnce()
    {
        var t = Reduced();
        var m = new ShellMotion();
        m.Open(0, t);
        Assert.Equal(ShellMotion.Phase.Open, m.State);
        Assert.Equal((1f, 0f), m.Pose(0, t));
        m.Close(0, t);
        Assert.Equal(ShellMotion.Phase.Closed, m.State);
        m.SectionChanged(0);
        Assert.Equal((1f, 0f), m.SectionPose(0, t));
    }

    [Fact]
    public void ANewSectionSettlesFromSixUnitsToTheSide()
    {
        var t = UiGameLook.Tokens;
        var m = new ShellMotion();
        Assert.Equal((1f, 0f), m.SectionPose(0, t));  // never changed: settled
        m.SectionChanged(100);
        var (a0, x0) = m.SectionPose(100, t);
        Assert.Equal(0.45f, a0, 3);
        Assert.Equal(6, x0, 3);
        Assert.Equal((1f, 0f), m.SectionPose(240, t));
    }
}

public sealed class HintTests
{
    private static readonly ShellHintWords Words = new("Sections", "Move", "Choose", "Back");

    private static string Line(IReadOnlyList<ShellHint> bar) => string.Join(" | ", bar.Select(h => h.Label));

    [Fact]
    public void KeyboardOrderIsSectionsThePagesChooseBack()
    {
        var page = new ShellHintList().Add(ShellHintAction.Search, "Search").Add(ShellHintAction.Scroll, "Scroll")
            .Add(ShellHintAction.Alt, "Settings", "S");
        var bar = ShellHints.Compose(ShellDevice.Keyboard, page, Words);
        Assert.Equal("Sections | Search | Scroll | Settings | Choose | Back", Line(bar));
        Assert.Equal(["Q", "E"], bar[0].Caps);
        Assert.Equal(["Ctrl", "F"], bar[1].Caps);
        Assert.Equal(["S"], bar[3].Caps);
        Assert.Equal(["Enter"], bar[4].Caps);
        Assert.Equal(["Esc"], bar[5].Caps);
    }

    [Fact]
    public void TheControllerAddsMoveAfterSections()
    {
        var page = new ShellHintList().Add(ShellHintAction.Scroll, "Scroll").Add(ShellHintAction.Search, "Search")
            .Add(ShellHintAction.Move, "Move");
        var bar = ShellHints.Compose(ShellDevice.Gamepad, page, Words);
        Assert.Equal("Sections | Move | Scroll | Search | Choose | Back", Line(bar));
        Assert.Equal(ShellHintAction.Prev, bar[0].Action);
        Assert.Equal(ShellHintAction.Next, bar[0].With);
    }

    [Fact]
    public void APagesConfirmOrBackWordsWinButStayAtTheEnd()
    {
        var page = new ShellHintList().Add(ShellHintAction.Back, "Cancel").Add(ShellHintAction.Confirm, "Bind");
        Assert.Equal("Sections | Bind | Cancel", Line(ShellHints.Compose(ShellDevice.Keyboard, page, Words)));
    }

    [Fact]
    public void AModalsHintsReplaceMoveAndDimSections()
    {
        // a question traps the input: Sections stays in the bar (plate 11) but dimmed, Move goes, the question's words win
        var page = new ShellHintList().Add(ShellHintAction.Confirm, "Reset").Add(ShellHintAction.Back, "Keep settings");
        var bar = ShellHints.Compose(ShellDevice.Gamepad, page, Words, modal: true);
        Assert.Equal("Sections | Reset | Keep settings", Line(bar));
        Assert.Equal((true, false, false), (bar[0].Disabled, bar[1].Disabled, bar[2].Disabled));
    }

    [Fact]
    public void SectionsDimsWhileThePageHoldsTheKeys()
    {
        // a key capture (or a text field) holds the keys: Q / E and LB / RB are its own, so Sections shows but dimmed
        var page = new ShellHintList().Add(ShellHintAction.Back, "Cancel");
        var bar = ShellHints.Compose(ShellDevice.Keyboard, page, Words, held: true);
        Assert.Equal("Sections | Choose | Cancel", Line(bar));
        Assert.Equal((true, false, false), (bar[0].Disabled, bar[1].Disabled, bar[2].Disabled));
        var list = new List<UiHint>();
        ShellHints.ToWidgets(bar, list);
        Assert.True(list[0].Disabled && list[1].Disabled);  // both halves of the pair
        Assert.False(ShellHints.Compose(ShellDevice.Keyboard, page, Words)[0].Disabled);
    }

    [Fact]
    public void TheWidgetSetsHintsPairSectionsAndJoinCaps()
    {
        var page = new ShellHintList().Add(ShellHintAction.Search, "Search").Add(ShellHintAction.Alt, "Settings", "S");
        var bar = ShellHints.Compose(ShellDevice.Keyboard, page, Words);
        var list = new List<UiHint>();
        var owner = ShellHints.ToWidgets(bar, list);
        Assert.Equal(6, list.Count);  // Sections takes two
        Assert.Equal(new UiHint(UiHintAction.Previous, "", null), list[0]);
        Assert.Equal(new UiHint(UiHintAction.Next, "Sections", null), list[1]);
        Assert.Equal(new UiHint(UiHintAction.Search, "Search", null), list[2]);
        Assert.Equal(new UiHint(UiHintAction.Alt, "Settings", "S"), list[3]);
        Assert.Equal(UiHintAction.Back, list[5].Action);
        Assert.Equal([0, 0, 1, 2, 3, 4], owner);
        var custom = new List<UiHint>();
        ShellHints.ToWidgets([new ShellHint(ShellHintAction.Search, "Find", "Ctrl Shift F")], custom);
        Assert.Equal("Ctrl+Shift+F", custom[0].Key);
    }

    [Fact]
    public void TheLastDeviceUsedWins()
    {
        var d = new ShellDeviceTracker();
        Assert.Equal(ShellDevice.Keyboard, d.Device);
        Assert.True(d.Observe(padUsed: true, keyboardOrMouseUsed: false));
        Assert.Equal(ShellDevice.Gamepad, d.Device);
        Assert.False(d.Observe(false, false));  // an idle frame changes nothing
        Assert.False(d.Observe(true, true));    // both at once: no change
        Assert.True(d.Observe(false, true));
        Assert.Equal(ShellDevice.Keyboard, d.Device);
        Assert.True(d.Observe(false, true, reported: ShellDevice.Gamepad));  // the input snapshot's word wins
    }
}

/// <summary>Session navigation history (Mouse4/Mouse5) and reopen-location memory (including Esc unwinding) —
/// GitHub kiln#299 and kiln#300.</summary>
public sealed class MenuHistoryAndReopenTests
{
    private static ShellNav Opened(ShellSection? at = null)
    {
        var n = new ShellNav();
        n.Open(at);
        return n;
    }

    [Fact]
    public void ReopenAfterEscExitFromFormRestoresOwnerFocusAndDoesNotDuplicateHistoryOrDropForward()
    {
        var n = Opened(ShellSection.Mods);
        n.VisitDetail("engine:kiln;mod:worst-map-controls");
        n.Go(ShellSection.Settings);
        n.Push("owner:worst-map-controls");
        n.Focused("field:worst-map-controls/pinSize");
        n.Go(ShellSection.Keys);
        // Walk back once so Forward (Keys) is live before Esc unwinding
        Assert.True(n.HistoryBack());
        Assert.Equal((ShellSection.Settings, "owner:worst-map-controls"), (n.Section, n.Route));
        Assert.True(n.CanGoForward());
        var countBefore = n.HistoryCount;

        // First Esc unwinds the form to Settings directory; second Esc closes the menu
        Assert.Equal(ShellBackStep.Popped, n.Back(false, false));
        Assert.Equal((ShellSection.Settings, ""), (n.Section, n.Route));
        Assert.Equal(ShellBackStep.Close, n.Back(false, false));
        n.Close(fromBack: true);

        // Reopen without an explicit destination restores the unwound form, its focus, and keeps Forward intact without duplicates
        n.Open();
        Assert.Equal(ShellSection.Settings, n.Section);
        Assert.Equal("owner:worst-map-controls", n.Route);
        Assert.Equal("field:worst-map-controls/pinSize", n.FocusWanted);
        Assert.Equal(countBefore, n.HistoryCount);
        Assert.True(n.CanGoForward());

        // Forward still reaches Keys after close and reopen
        Assert.True(n.HistoryForward());
        Assert.Equal((ShellSection.Keys, ""), (n.Section, n.Route));
    }

    [Fact]
    public void DirectCloseRestoresCurrentLocationWhereasDeliberateNavigationAfterBackingOutWins()
    {
        var n = Opened(ShellSection.Settings);
        n.Push("owner:mod-a");
        n.Focused("field:mod-a/farDown");

        // Direct close (Insert / code) restores owner:mod-a directly
        n.Close(fromBack: false);
        n.Open();
        Assert.Equal((ShellSection.Settings, "owner:mod-a"), (n.Section, n.Route));
        Assert.Equal("field:mod-a/farDown", n.FocusWanted);

        // Esc backs out to Settings directory; closing directly there (Insert) commits directory as the reopen target
        Assert.Equal(ShellBackStep.Popped, n.Back(false, false));
        Assert.Equal("", n.Route);
        n.Close(fromBack: false);
        n.Open();
        Assert.Equal((ShellSection.Settings, ""), (n.Section, n.Route));

        // Esc backs out of owner:mod-a, then user deliberately navigates to Mods -> Mods wins on Esc close + reopen
        n.Push("owner:mod-a");
        Assert.Equal(ShellBackStep.Popped, n.Back(false, false));
        n.Go(ShellSection.Mods);
        Assert.Equal(ShellBackStep.Close, n.Back(false, false));
        n.Close(fromBack: true);
        n.Open();
        Assert.Equal((ShellSection.Mods, ""), (n.Section, n.Route));
    }

    [Fact]
    public void ExplicitShortcutWinsOverRememberedReopenLocation()
    {
        var n = Opened(ShellSection.Settings);
        n.Push("owner:worst-map-controls");
        Assert.Equal(ShellBackStep.Popped, n.Back(false, false));
        Assert.Equal(ShellBackStep.Close, n.Back(false, false));
        n.Close(fromBack: true);

        // Explicit open to Keys wins over the unwound Settings form
        n.Open(ShellSection.Keys);
        Assert.Equal((ShellSection.Keys, ""), (n.Section, n.Route));
    }

    [Fact]
    public void BackAndForwardWalkAcrossModsDetailsAndSettingsAcrossClosesAndNewBranchDiscardsForward()
    {
        var n = Opened(ShellSection.Mods);
        n.SyncDetail("engine:kiln;mod:alpha");
        n.VisitDetail("engine:kiln;mod:worst-map-controls");
        // Atomic Mods -> Settings/owner:worst-map-controls jump
        using (n.BatchNavigation())
        {
            n.Go(ShellSection.Settings);
            n.Push("owner:worst-map-controls");
        }
        Assert.Equal(3, n.HistoryCount);
        Assert.Equal(2, n.HistoryIndex);

        // Mouse4 Back: Settings/owner -> Mods(worst-map-controls) -> Mods(alpha)
        Assert.True(n.HistoryBack());
        Assert.Equal((ShellSection.Mods, "", "engine:kiln;mod:worst-map-controls"), (n.Section, n.Route, n.Detail));
        Assert.True(n.HistoryBack());
        Assert.Equal((ShellSection.Mods, "", "engine:kiln;mod:alpha"), (n.Section, n.Route, n.Detail));

        // Extra Mouse4 at history root does nothing and keeps open, section, route, detail, and focus untouched
        n.Focused("mod:alpha");
        Assert.False(n.CanGoBack());
        Assert.False(n.HistoryBack());
        Assert.True(n.IsOpen);
        Assert.Equal((ShellSection.Mods, "", "engine:kiln;mod:alpha"), (n.Section, n.Route, n.Detail));
        Assert.Equal("mod:alpha", n.Remembered(ShellSection.Mods, ""));

        // Close and reopen preserves Forward branch across closes for this session
        n.Close(fromBack: false);
        n.Open();
        Assert.True(n.CanGoForward());
        Assert.True(n.HistoryForward());
        Assert.Equal((ShellSection.Mods, "", "engine:kiln;mod:worst-map-controls"), (n.Section, n.Route, n.Detail));
        Assert.True(n.HistoryForward());
        Assert.Equal((ShellSection.Settings, "owner:worst-map-controls"), (n.Section, n.Route));
        Assert.False(n.CanGoForward());

        // Go back once, then take a fresh branch -> forward branch is discarded
        Assert.True(n.HistoryBack());
        Assert.True(n.CanGoForward());
        n.Go(ShellSection.Keys);
        Assert.False(n.CanGoForward());
        Assert.Equal((ShellSection.Keys, ""), (n.Section, n.Route));
        Assert.True(n.HistoryBack());
        Assert.Equal((ShellSection.Mods, "", "engine:kiln;mod:worst-map-controls"), (n.Section, n.Route, n.Detail));
    }

    [Fact]
    public void DuplicateVisitsAndFocusChangesDoNotPolluteHistoryAndHistoryIsBounded()
    {
        var n = Opened(ShellSection.Mods);
        n.SyncDetail("engine:kiln;mod:a");
        Assert.Equal(1, n.HistoryCount);
        n.VisitDetail("engine:kiln;mod:a");  // duplicate detail ignored
        n.Focused("row:1");
        n.Focused("row:2");
        Assert.Equal(1, n.HistoryCount);

        for (var i = 0; i < ShellNav.HistoryLimit + 20; i++)
            n.VisitDetail("engine:kiln;mod:m" + i);
        Assert.Equal(ShellNav.HistoryLimit, n.HistoryCount);
        Assert.Equal(ShellNav.HistoryLimit - 1, n.HistoryIndex);
    }

    [Fact]
    public void RemovedOwnerAndRecycledModSectionAreSkippedInHistoryAndFallBackToValidParentOnReopen()
    {
        var mod0 = (ShellSection)ShellNav.Count;
        var n = Opened(ShellSection.Mods);
        n.SetModSections([mod0], reset: []);
        n.Go(ShellSection.Settings);
        n.Push("owner:vanished-mod");
        n.Go(mod0);
        n.Go(ShellSection.Keys);

        // Now vanished-mod unloads and mod0 is recycled to a new instance sequence
        var loaded = new HashSet<string>(StringComparer.Ordinal) { "kiln" };
        bool Valid(ShellLocation loc) =>
            loc.Section != ShellSection.Settings || !loc.Route.StartsWith("owner:", StringComparison.Ordinal) ||
            loaded.Contains(loc.Route[6..]);
        n.SetModSections([mod0], reset: [mod0]);

        // Back from Keys skips recycled mod0 AND unloaded owner:vanished-mod, landing on Settings directory
        Assert.True(n.HistoryBack(Valid));
        Assert.Equal((ShellSection.Settings, ""), (n.Section, n.Route));

        // Esc exit from an owner that subsequently unloads falls back to Settings directory on reopen
        loaded.Add("temp-mod");
        n.Push("owner:temp-mod");
        Assert.Equal(ShellBackStep.Popped, n.Back(false, false));
        Assert.Equal(ShellBackStep.Close, n.Back(false, false));
        n.Close(fromBack: true);
        loaded.Remove("temp-mod");
        n.Open(isValid: Valid);
        Assert.Equal((ShellSection.Settings, ""), (n.Section, n.Route));
    }

    [Fact]
    public void ProfileSwitchAndSessionRestartClearHistoryAndReopenState()
    {
        var n = new ShellNav();
        Assert.False(n.CheckProfile("/profiles/a/config"));  // first observation adopts profile without wiping
        n.Open(ShellSection.Settings);
        n.Push("owner:kiln");
        n.Focused("field:look.size");
        Assert.Equal(ShellBackStep.Popped, n.Back(false, false));
        n.Close(fromBack: true);

        // Same profile keeps session state
        Assert.False(n.CheckProfile("/profiles/a/config"));
        // Switching profile wipes session history, routes, focus, and reopen target
        Assert.True(n.CheckProfile("/profiles/b/config"));
        Assert.Equal(0, n.HistoryCount);
        Assert.False(n.CanGoBack());
        Assert.False(n.CanGoForward());
        n.Open();
        Assert.Equal((ShellSection.Mods, ""), (n.Section, n.Route));
        Assert.Null(n.Remembered(ShellSection.Settings, "owner:kiln"));

        // Explicit ResetSession (restart) also clears everything
        n.Go(ShellSection.Settings);
        n.Push("owner:kiln");
        n.Close(fromBack: false);
        n.ResetSession();
        Assert.Equal(0, n.HistoryCount);
        n.Open();
        Assert.Equal((ShellSection.Mods, ""), (n.Section, n.Route));
    }

    [Fact]
    public void SyncDetailAndAnchorDetailAreIgnoredWhileClosedDuringFadeOut()
    {
        var n = Opened(ShellSection.Mods);
        n.SyncDetail("engine:kiln;mod:alpha");
        n.Close(fromBack: false);

        // Closing-fade draw must not overwrite remembered detail or active history entry
        n.SyncDetail("engine:kiln;mod:beta");
        n.AnchorDetail("engine:kiln;mod:gamma");
        Assert.Equal("engine:kiln;mod:alpha", n.Detail);
        Assert.Equal("engine:kiln;mod:alpha", n.History[n.HistoryIndex].Detail);
    }

    [Fact]
    public void EnsureHistoryCurrentRecordsOutOfSyncOpenAndPreservesForwardWhenAlreadyCurrent()
    {
        var n = Opened(ShellSection.Mods);
        n.Go(ShellSection.Settings);
        n.Push("owner:kiln");
        Assert.True(n.HistoryBack());  // at Settings directory; Forward = [Settings/owner:kiln]
        Assert.True(n.CanGoForward());

        // Already at active history entry: EnsureHistoryCurrent must keep Forward intact and add no duplicate
        var countBefore = n.HistoryCount;
        n.EnsureHistoryCurrent();
        Assert.Equal(countBefore, n.HistoryCount);
        Assert.True(n.CanGoForward());

        // Reopen with deferred history recording onto Keys without pushing a route -> EnsureHistoryCurrent records Keys
        n.Close(fromBack: false);
        n.Open(ShellSection.Keys, recordHistory: false);
        n.EnsureHistoryCurrent();
        Assert.Equal(ShellSection.Keys, n.Section);
        Assert.True(n.HistoryBack());
        Assert.Equal((ShellSection.Settings, ""), (n.Section, n.Route));
    }
}
