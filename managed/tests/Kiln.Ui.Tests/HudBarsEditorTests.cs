// SPDX-License-Identifier: MIT
// The player's bars in the HUD editor, without a game: the editor's draft and its lease (HudBarsEditor), what is pushed to the
// table and when (PlayerBarEdits with a fake table) and what the page may offer (BarEditsRule).
using Kiln.FakeUi;
using Kiln.HudArrangeTests;
using Xunit;

#pragma warning disable KILNX033 // the redesign's experimental surface

namespace Kiln.HudBarsTests;

public sealed class BarsEditorTests
{
    private sealed class FakeBackend : IBarsBackend
    {
        public BarsLayout Saved = BarsLayout.None;
        public readonly List<BarsLayout?> Previews = [];
        public readonly List<BarsLayout> Writes = [];
        public BarEditsSupport Support_ = new(true, true, "", "");

        public BarsLayout ReadSaved() => Saved;
        public void WriteSaved(BarsLayout layout)
        {
            Writes.Add(layout);
            Saved = layout;
        }
        public void Preview(BarsLayout? layout) => Previews.Add(layout);
        public BarEditsSupport Support() => Support_;
    }

    private readonly FakeBackend _backend = new();
    private FakeLease? _lease;
    private int _begins;
    private bool _busy;

    private HudBarsEditor Make() => new(_backend, () =>
    {
        _begins++;
        return _busy ? null : _lease = new FakeLease();
    });

    [Fact]
    public void TheFirstChangeTakesTheLeaseAndShowsTheDraftAsKilnsBars()
    {
        var e = Make();
        Assert.False(e.Dirty);
        Assert.False(e.HoldsLease);
        Assert.Equal(HudEditResult.Done, e.Edit(l => BarsOps.Move(l, HudBar.Health, 5, 0)));
        Assert.True(e.Dirty);
        Assert.True(e.HoldsLease);
        Assert.Equal(1, _begins);
        Assert.Equal(5, e.Layout.Health.X);
        Assert.Equal(0, _backend.Saved.Health.X);  // nothing saved yet
        Assert.Equal(e.Layout, _backend.Previews[^1]);
        e.Edit(l => BarsOps.Move(l, HudBar.Health, 6, 0));
        Assert.Equal(1, _begins);  // one lease for the whole draft
        Assert.Equal(6, _backend.Previews[^1]!.Health.X);
    }

    [Fact]
    public void AnotherEditorHoldingTheLeaseMeansBusyAndNothingChanges()
    {
        _busy = true;
        var e = Make();
        Assert.Equal(HudEditResult.Busy, e.Edit(l => BarsOps.SetHidden(l, HudBar.Mana, true)));
        Assert.False(e.Dirty);
        Assert.Empty(_backend.Previews);
        Assert.True(e.Layout.IsEmpty);
    }

    [Fact]
    public void ApplySavesTheDraftEndsTheLeaseAndShowsTheSavedLayout()
    {
        var e = Make();
        e.Edit(l => BarsOps.SetStatusUp(l, true));
        Assert.True(e.Apply());
        Assert.Equal([BarsLayout.None with { StatusUp = true }], _backend.Writes);
        Assert.True(_lease!.Applied);
        Assert.False(e.HoldsLease);
        Assert.False(e.Dirty);
        Assert.Null(_backend.Previews[^1]);  // the saved layout is Kiln's own set again
        Assert.Equal(true, e.Layout.StatusUp);
    }

    [Fact]
    public void DiscardPutsTheSavedLayoutBackAndEndsTheLeaseWithoutSaving()
    {
        _backend.Saved = BarsLayout.None with { Mana = new BarEdit(Dy: 3) };
        var e = Make();
        e.Edit(l => BarsOps.Move(l, HudBar.Mana, 9, 9));
        e.Discard();
        Assert.Empty(_backend.Writes);
        Assert.True(_lease!.Cancelled);
        Assert.Null(_backend.Previews[^1]);
        Assert.Equal(new BarEdit(Dy: 3), e.Layout.Mana);
        Assert.False(e.Dirty);
        e.Discard();  // nothing to drop: no more calls
        Assert.Equal(2, _backend.Previews.Count);
    }

    [Fact]
    public void ResetStagesTheEmptyLayoutAndApplyingItClearsTheSection()
    {
        _backend.Saved = BarsLayout.None with { Health = new BarEdit(Hidden: true), Panel = 0x01020300 };
        var e = Make();
        e.Edit(BarsOps.ResetAll);
        Assert.True(e.Dirty);
        Assert.True(_backend.Previews[^1]!.IsEmpty);  // the owner-0 set is cleared at once
        Assert.True(e.Apply());
        Assert.True(_backend.Saved.IsEmpty);
    }

    [Fact]
    public void ChangingBackToTheSavedLayoutLetsTheLeaseGo()
    {
        var e = Make();
        e.Edit(l => BarsOps.SetHidden(l, HudBar.Stamina, true));
        e.Edit(l => BarsOps.SetHidden(l, HudBar.Stamina, false));
        Assert.False(e.Dirty);
        Assert.False(e.HoldsLease);
        Assert.True(_lease!.Cancelled);
        Assert.Null(_backend.Previews[^1]);
    }

    [Fact]
    public void ALeaseTakenAwayMeansApplySavesNothingAndTheDraftGoes()
    {
        var e = Make();
        e.Edit(l => BarsOps.SetHidden(l, HudBar.Stamina, true));
        _lease!.Held = false;
        Assert.False(e.Apply());
        Assert.Empty(_backend.Writes);
        Assert.False(e.Dirty);
        Assert.Null(_backend.Previews[^1]);
    }

    [Fact]
    public void AChangeThatChangesNothingTakesNoLease()
    {
        var e = Make();
        Assert.Equal(HudEditResult.Done, e.Edit(l => l));
        Assert.Equal(0, _begins);
    }

    [Fact]
    public void ALostLeaseDropsTheStaleDraftAndPreviewBeforeReturningBusyOrSyncing()
    {
        var e = Make();
        Assert.Equal(HudEditResult.Done, e.Edit(l => BarsOps.Move(l, HudBar.Health, 12, 0)));
        Assert.True(e.HoldsLease);
        _lease!.Held = false;
        Assert.False(e.HoldsLease);
        _busy = true;
        Assert.Equal(HudEditResult.Busy, e.Edit(l => BarsOps.Move(l, HudBar.Mana, 4, 0)));
        Assert.False(e.Dirty);
        Assert.False(e.HoldsLease);
        Assert.Null(_backend.Previews[^1]);
        Assert.Equal(BarsLayout.None, e.Layout);

        // Sync also clears a lost lease when no edit is attempted
        _busy = false;
        Assert.Equal(HudEditResult.Done, e.Edit(l => BarsOps.SetHidden(l, HudBar.Stamina, true)));
        _lease!.Held = false;
        e.Sync();
        Assert.False(e.Dirty);
        Assert.Null(_backend.Previews[^1]);
    }
}

[Collection(UiSerial.Name)]
public sealed class PlayerBarEditsTests : IDisposable
{
    private sealed class FakeNative : IBarEditsNative
    {
        public bool Has_ = true;
        public int Rc;
        public BarEditsStatus? Status_ = new(3, "ready");
        public readonly List<(NativeBarEdit[] Edits, NativeBarsLayout? Layout)> Calls = [];

        public bool HasCall => Has_;
        public int Set(NativeBarEdit[] edits, NativeBarsLayout? layout)
        {
            Calls.Add((edits, layout));
            return Rc;
        }
        public BarEditsStatus? Status() => Status_;
    }

    private readonly string _previous = KilnPaths.Config;
    private readonly IKilnBackend _backend = Backend.Current;
    private readonly string _root = Directory.CreateTempSubdirectory("kiln-bars-push-").FullName;
    private readonly FakeNative _native = new();
    private bool _world, _subscribed;

    public PlayerBarEditsTests()
    {
        Backend.Current = new FakeUiTable.Backend();
        KilnPaths.Config = _root;
        HudLayouts.ResetForTests();
        HudLayouts.Debounce = TimeSpan.FromHours(1);
        HudLayouts.Load();
        PlayerBarEdits.ResetForTests();
        PlayerBarEdits.Native = _native;
        PlayerBarEdits.InWorld = () => _world;
        PlayerBarEdits.SubscribeTick = () => _subscribed = true;
    }

    public void Dispose()
    {
        PlayerBarEdits.ResetForTests();
        HudLayouts.ResetForTests();
        KilnPaths.Config = _previous == Path.Combine(KilnPaths.Root, "config") ? null! : _previous;
        Backend.Current = _backend;
        Directory.Delete(_root, true);
    }

    private static readonly BarsLayout Moved = BarsLayout.None with { Health = new BarEdit(7, 8) };

    [Fact]
    public void ThePlayerWithNoBarsNeverTouchesTheTable()
    {
        PlayerBarEdits.Startup();
        Assert.True(_subscribed);
        for (var i = 0; i < 5; i++) PlayerBarEdits.Tick();
        _world = true;
        PlayerBarEdits.Tick();
        Assert.Empty(_native.Calls);
        Assert.Equal(0, PlayerBarEdits.Pushes);
    }

    [Fact]
    public void ASavedLayoutIsPushedOnceAsOwnerZerosSet()
    {
        HudLayouts.WriteBars(Moved);
        PlayerBarEdits.Tick();
        PlayerBarEdits.Tick();
        var call = Assert.Single(_native.Calls);
        Assert.Equal(7f, call.Edits[0].Dx);
        Assert.Null(call.Layout);
    }

    [Fact]
    public void TheEditorsPreviewWinsOverTheSavedLayoutAndLeavingItBringsTheSavedOneBack()
    {
        HudLayouts.WriteBars(Moved);
        PlayerBarEdits.Tick();
        var draft = Moved with { Health = new BarEdit(99, 8) };
        PlayerBarEdits.Preview(draft);
        PlayerBarEdits.Tick();
        Assert.Equal(99f, _native.Calls[^1].Edits[0].Dx);
        PlayerBarEdits.Preview(null);
        PlayerBarEdits.Tick();
        Assert.Equal(7f, _native.Calls[^1].Edits[0].Dx);
        Assert.Equal(3, _native.Calls.Count);
    }

    [Fact]
    public void ResetClearsKilnsSetWithCountZeroAndNoLayout()
    {
        HudLayouts.WriteBars(Moved);
        PlayerBarEdits.Tick();
        PlayerBarEdits.Preview(BarsLayout.None);
        PlayerBarEdits.Tick();
        var clear = _native.Calls[^1];
        Assert.Empty(clear.Edits);
        Assert.Null(clear.Layout);
        PlayerBarEdits.Tick();
        Assert.Equal(2, _native.Calls.Count);
    }

    [Fact]
    public void AProfileThatHasBarsIsAppliedWhenItIsSwitchedTo()
    {
        var other = Directory.CreateTempSubdirectory("kiln-bars-push-other-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(other, HudLayouts.FileName), """{"version":1,"mods":{},"bars":{"mana":{"dy":11}}}""");
            KilnPaths.Config = other;
            PlayerBarEdits.Tick();
            Assert.Equal(11f, Assert.Single(_native.Calls).Edits[0].Dy);
            KilnPaths.Config = _root;  // a profile with none: Kiln's set is dropped
            PlayerBarEdits.Tick();
            Assert.Empty(_native.Calls[^1].Edits);
        }
        finally
        {
            KilnPaths.Config = _root;
            HudLayouts.ResetForTests();
            Directory.Delete(other, true);
        }
    }

    [Fact]
    public void ANewWorldPushesTheLayoutAgain()
    {
        HudLayouts.WriteBars(Moved);
        PlayerBarEdits.Tick();
        _world = true;
        PlayerBarEdits.Tick();
        PlayerBarEdits.Tick();
        _world = false;
        PlayerBarEdits.Tick();
        _world = true;
        PlayerBarEdits.Tick();
        Assert.Equal(3, _native.Calls.Count);
    }

    [Fact]
    public void ARefusalIsNotAskedAgainUntilTheLayoutChangesAndIsSaidInTheSupport()
    {
        _native.Rc = 3;  // KILN_ERR_UNAVAILABLE
        _native.Status_ = new(0, "ui.player_bar_edits is off: symbol-missing");
        HudLayouts.WriteBars(Moved);
        PlayerBarEdits.Tick();
        PlayerBarEdits.Tick();
        Assert.Single(_native.Calls);
        var s = PlayerBarEdits.Support();
        Assert.False(s.Bars);
        Assert.False(s.Panel);
        Assert.Equal("ui.player_bar_edits is off: symbol-missing", s.BarsWhy);
        PlayerBarEdits.Preview(Moved with { Health = new BarEdit(1, 1) });
        PlayerBarEdits.Tick();
        Assert.Equal(2, _native.Calls.Count);
    }

    [Fact]
    public void AnOlderTableIsNeverCalledAndNothingThrows()
    {
        _native.Has_ = false;
        HudLayouts.WriteBars(Moved);
        PlayerBarEdits.Tick();
        PlayerBarEdits.Preview(Moved with { Panel = 1 });
        PlayerBarEdits.Tick();
        Assert.Empty(_native.Calls);
        var s = PlayerBarEdits.Support();
        Assert.True(s.None);
        Assert.Equal("This Kiln core is older than the bar edits (0.2.0-dev.33.5).", s.BarsWhy);
    }

    [Fact]
    public void LookingAtTheSupportBeforeAnyEditNeverReadsTheTableStatus()
    {
        var s = PlayerBarEdits.Support();
        _ = s;
        Assert.Empty(_native.Calls);
    }

    [Fact]
    public void ClearingAfterARefusalKeepsTheRefusalUntilANonEmptySetSucceeds()
    {
        _native.Rc = 3;  // KILN_ERR_UNAVAILABLE
        _native.Status_ = new(0, "ui.player_bar_edits is off: symbol-missing");
        PlayerBarEdits.Preview(Moved);
        PlayerBarEdits.Tick();
        Assert.False(PlayerBarEdits.Support().Bars);
        // discarding pushes an empty clear, which kiln-core accepts with OK even when install failed
        _native.Rc = 0;
        PlayerBarEdits.Preview(null);
        PlayerBarEdits.Tick();
        var afterClear = PlayerBarEdits.Support();
        Assert.False(afterClear.Bars);
        Assert.Equal("ui.player_bar_edits is off: symbol-missing", afterClear.BarsWhy);
        // a later non-empty set that succeeds clears the refusal (Support then falls back to capability checks, not the stale refusal)
        _native.Status_ = new(3, "ready");
        PlayerBarEdits.Preview(Moved);
        PlayerBarEdits.Tick();
        Assert.NotEqual("ui.player_bar_edits is off: symbol-missing", PlayerBarEdits.Support().BarsWhy);
    }

    [Fact]
    public void ShutdownClearsOwnerZeroOnlyWhenEditsWerePushed()
    {
        PlayerBarEdits.Shutdown();
        Assert.Empty(_native.Calls);  // untouched when nothing was pushed
        HudLayouts.WriteBars(Moved);
        PlayerBarEdits.Tick();
        Assert.Single(_native.Calls);
        PlayerBarEdits.Shutdown();
        Assert.Equal(2, _native.Calls.Count);
        Assert.Empty(_native.Calls[^1].Edits);
        Assert.Null(_native.Calls[^1].Layout);
    }

    [Fact]
    public void TheStatusIsReadOnceASecondAfterAnEditWentIn()
    {
        var now = 1000L;
        PlayerBarEdits.Clock = () => now;
        var reads = 0;
        var native = new CountingNative(() => reads++);
        PlayerBarEdits.Native = native;
        HudLayouts.WriteBars(Moved);
        PlayerBarEdits.Tick();
        PlayerBarEdits.Support();
        PlayerBarEdits.Support();
        Assert.Equal(1, reads);
        now += 1500;
        PlayerBarEdits.Support();
        Assert.Equal(2, reads);
    }

    private sealed class CountingNative(Action read) : IBarEditsNative
    {
        public bool HasCall => true;
        public int Set(NativeBarEdit[] edits, NativeBarsLayout? layout) => 0;
        public BarEditsStatus? Status()
        {
            read();
            return new BarEditsStatus(3, "ready");
        }
    }
}

public sealed class BarEditsRuleTests
{
    private static BarEditsSupport Assess(bool has = true, bool bars = true, bool panel = true, bool installed = false, BarEditsStatus? status = null,
        string? refusal = null) =>
        BarEditsRule.Assess(has, bars, bars ? "ui.player_bar_edits is available." : "ui.player_bar_edits is unavailable: symbol ui/X missing", panel,
            panel ? "" : "ui.player_bar_panel is unavailable: its call site did not resolve", installed, status, refusal);

    [Fact]
    public void WhenTheTableAndTheRowsAreThereBothWorkBeforeAnythingWentIn()
    {
        var s = Assess();
        Assert.True(s.Bars);
        Assert.True(s.Panel);
        Assert.Empty(s.Reasons);
    }

    [Fact]
    public void ATableWithoutTheCallMeansNeitherAndSaysSo()
    {
        var s = Assess(has: false);
        Assert.True(s.None);
        Assert.Contains("older", s.BarsWhy);
        Assert.Single(s.Reasons);
    }

    [Fact]
    public void ARowThatIsOffTurnsOffJustItsPart()
    {
        var panelOff = Assess(panel: false);
        Assert.True(panelOff.Bars);
        Assert.False(panelOff.Panel);
        Assert.Contains("call site", panelOff.PanelWhy);
        var barsOff = Assess(bars: false);
        Assert.False(barsOff.Bars);
        Assert.True(barsOff.Panel);
        Assert.Contains("symbol ui/X", barsOff.BarsWhy);
    }

    [Fact]
    public void OnceHooksWentInTheTablesStatusSaysWhichPartWorks()
    {
        Assert.True(Assess(installed: true, status: new(3, "ready")).Panel);
        var barsOnly = Assess(installed: true, status: new(1, "ready; ui.player_bar_panel is off: the panel's call did not resolve"));
        Assert.True(barsOnly.Bars);
        Assert.False(barsOnly.Panel);
        Assert.Contains("panel's call did not resolve", barsOnly.PanelWhy);
        var none = Assess(installed: true, status: new(0, ""));
        Assert.True(none.None);
        Assert.Equal("Kiln could not turn the bar edits on.", none.BarsWhy);
    }

    [Fact]
    public void AStatusIsNotLookedAtBeforeAnEditWentIn()
    {
        Assert.True(Assess(installed: false, status: new(0, "ready")).Bars);
    }

    [Fact]
    public void ARefusalOfTheTableTurnsBothOffWithItsWords()
    {
        var s = Assess(installed: true, status: new(3, "ready"), refusal: "this client build has no verified build record");
        Assert.True(s.None);
        Assert.Equal("this client build has no verified build record", s.BarsWhy);
    }

    [Fact]
    public void APlainReadyStatusWithZeroEditBitsFallsBackToTheOffMessage()
    {
        var s = Assess(installed: true, status: new(0, "ready"));
        Assert.True(s.None);
        Assert.Equal("Kiln could not turn the bar edits on.", s.BarsWhy);
    }
}
