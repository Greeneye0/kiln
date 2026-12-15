// SPDX-License-Identifier: MIT
// The HUD page's player bars, without a game: the rows of the list and the page's rules (PageHudModel) with the bar editor's draft.
using Kiln.FakeUi;
using Xunit;

#pragma warning disable KILNX033 // the redesign's experimental surface

namespace Kiln.HudBarsTests;

public sealed class BarsPageRulesTests
{
    private static HudInputs Play(Func<HudInputs, HudInputs>? change = null)
    {
        var i = new HudInputs(true, false, "", true, ScreenKind.InGame, true, "", true, false, false);
        return change is null ? i : change(i);
    }

    [Fact]
    public void TheBarsCanBeEditedWhereTheHudCanBeArrangedAndNoOtherEditorHasIt()
    {
        var i = Play();
        Assert.True(PageHudModel.CanEditBars(i, PageHudModel.Assess(i)));
        var pause = Play(x => x with { Screen = ScreenKind.PauseMenu });
        Assert.True(PageHudModel.CanEditBars(pause, PageHudModel.Assess(pause)));  // the bars need no screen of their own
        var off = Play(x => x with { HudAvailable = false });
        Assert.False(PageHudModel.CanEditBars(off, PageHudModel.Assess(off)));
        var nowhere = Play(x => x with { InWorld = false });
        Assert.False(PageHudModel.CanEditBars(nowhere, PageHudModel.Assess(nowhere)));
        var mods = Play(x => x with { EditorOpen = true, EditorIsKiln = false });
        Assert.False(PageHudModel.CanEditBars(mods, PageHudModel.Assess(mods)));
    }

    [Fact]
    public void WhileTheBarsDraftHoldsTheLeaseTheBarsStayEditableAndTheOtherEditsWaitForApply()
    {
        var i = Play(x => x with { EditorOpen = true, EditorIsKiln = true, BarsDraft = true });
        var a = PageHudModel.Assess(i);
        Assert.True(PageHudModel.CanEditBars(i, a));
        Assert.False(a.CanEdit);
        Assert.False(a.CanArrange);
        Assert.Equal(HudReason.BarsPending, a.Notes[0].Reason);
        Assert.Equal("You have unsaved changes to the player bars. Apply or discard them first.", PageHud.NoteText(a.Notes[0]));
    }

    [Fact]
    public void TheArrangeModeOpenWithoutADraftIsNotTheBarsDraft()
    {
        var i = Play(x => x with { EditorOpen = true, EditorIsKiln = true, BarsDraft = false });
        Assert.False(PageHudModel.CanEditBars(i, PageHudModel.Assess(i)));
    }

    [Fact]
    public void BarRowsNameTheBarAndSayWhatTheyHold()
    {
        var l = BarsLayout.None with { Mana = new BarEdit(3, 0, true, Fill: 0x01010100), Order = new BarOrder(HudBar.Mana, HudBar.Health, HudBar.Stamina), Panel = 5, StatusUp = true };
        var ok = new BarEditsSupport(true, true, "", "");
        var mana = PageHud.BarRowOf("bar:mana", l, ok);
        Assert.Equal("Mana bar", mana.Title);
        Assert.Equal("Moved, Recoloured, Order changed", mana.Trailing);
        Assert.Equal("Hidden", mana.Badge);
        var health = PageHud.BarRowOf("bar:health", l, ok);
        Assert.Equal("Order changed", health.Trailing);
        Assert.Null(health.Badge);
        var all = PageHud.BarRowOf(PageHud.AllKey, l, ok);
        Assert.Equal("Panel and status list", all.Title);
        Assert.Equal("Panel colour, Status list up", all.Trailing);
        var off = PageHud.BarRowOf("bar:health", l, new BarEditsSupport(false, false, "x", "x"));
        Assert.Equal("Not available", off.Trailing);
        var panelOnly = PageHud.BarRowOf(PageHud.AllKey, l, new BarEditsSupport(false, true, "x", ""));
        Assert.Equal("Panel colour, Status list up", panelOnly.Trailing);
    }

    [Fact]
    public void RowKeysAreTheBarsAndTheOnePanelRow()
    {
        Assert.Equal(HudBar.Mana, PageHud.BarOf("bar:mana"));
        Assert.Null(PageHud.BarOf(PageHud.AllKey));
        Assert.True(PageHud.IsBarKey(PageHud.AllKey));
        Assert.False(PageHud.IsBarKey(PageHud.BarCaptionKey));
        Assert.False(PageHud.IsBarKey("@kiln/game-vitals"));
        Assert.False(PageHud.IsBarKey(null));
    }

    [Fact]
    public void StepperTipsExplainPauseMenuAndWrapAcrossLines()
    {
        var hint = KilnText.T("widgets.stepper.hint");
        foreach (var key in new[] { "hudbars.right_tip", "hudbars.down_tip" })
        {
            var tip = KilnText.T(key);
            Assert.Contains("pause menu", tip, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("closes", tip, StringComparison.OrdinalIgnoreCase);
            Assert.Contains('\n', tip);
            var combined = $"{tip} ({hint})";
            // InfoTip does not auto-wrap: each explicit line stays compact enough to fit even at 150% UI scale
            foreach (var line in combined.Split('\n'))
                Assert.True(line.Length <= 100, $"{key} line too wide ({line.Length} chars): {line}");
        }
    }
}

[Collection(UiSerial.Name)]
public sealed class BarsPageLifecycleTests : IDisposable
{
    private readonly IBarsBackend _backend = PageHud.BarsBackend;
    private readonly Func<IHudLease?> _begin = PageHud.BeginLease;

    public BarsPageLifecycleTests() => ConfirmPanel.ResetForTests();

    public void Dispose()
    {
        PageHud.BarsBackend = _backend;
        PageHud.BeginLease = _begin;
        ConfirmPanel.ResetForTests();
    }

    private sealed class MemBackend : IBarsBackend
    {
        public BarsLayout Saved = BarsLayout.None;
        public BarsLayout? Previewed;
        public BarsLayout ReadSaved() => Saved;
        public void WriteSaved(BarsLayout layout) => Saved = layout;
        public void Preview(BarsLayout? layout) => Previewed = layout;
        public BarEditsSupport Support() => new(true, true, "", "");
    }

    [Fact]
    public void LeavingTheHudPageWithdrawsItsDiscardConfirmationAndDropsTheDraft()
    {
        var backend = new MemBackend();
        var lease = new Kiln.HudArrangeTests.FakeLease();
        PageHud.BarsBackend = backend;
        PageHud.BeginLease = () => lease;
        ConfirmPanel.Observe(ConfirmHost.Shell, shellOpen: true);

        var page = new PageHud();
        Assert.Equal(HudEditResult.Done, page.BarsEditor.Edit(l => BarsOps.Move(l, HudBar.Health, 15, 0)));
        var req = page.AskDiscardBars();
        Assert.NotNull(req);
        Assert.False(req.Done);
        Assert.Same(req, ConfirmPanel.Current);

        page.Hidden();
        Assert.True(req.Done);
        Assert.False(page.BarsEditor.Dirty);
        Assert.True(lease.Cancelled);
        Assert.Null(backend.Previewed);
    }
}
