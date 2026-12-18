// SPDX-License-Identifier: MIT
// Kiln's own confirmation without a game (ConfirmPanel.cs, lane C5; PLAN.md 5.2): the routing decision (a Kiln surface open
// now: the panel; else the caller's presenter, nothing kept), exactly one answer per request (also when the shell closes,
// which answers the safe choice, and when a withdrawal races an answer), the safe choice first and focused, the action's
// stone per tone, the shell's modal hook and its Back, Escape over a full-screen screen, and the words' scrolling view.
using Xunit;

#pragma warning disable KILNX033 // the redesign's experimental surface (UiButtonKind)

namespace Kiln.ConfirmPanelTests;

[Collection(FakeUi.UiSerial.Name)]
public sealed class ConfirmPanelTests : IDisposable
{
    private readonly IKilnBackend _previous = Backend.Current;

    // the panel recounts kiln.ui's frame demand: through this class's fake table, never a table another class freed
    public ConfirmPanelTests()
    {
        FakeUi.FakeUiTable.Install();
        Backend.Current = new FakeUi.FakeUiTable.Backend();
        UiNative.ResetForTests();
        ConfirmPanel.ResetForTests();
    }

    public void Dispose()
    {
        ConfirmPanel.ResetForTests();
        Backend.Current = _previous;
        UiNative.ResetForTests();
        FakeUi.FakeUiTable.Free();
    }

    private static ConfirmQuestion Q(string title = "Reset Flame Altars settings?", ConfirmTone tone = ConfirmTone.Destructive) =>
        new(title, "Restore the editable settings?", "Keep settings", "Reset to defaults", tone);

    private static (ConfirmRequest Request, List<bool> Answers) Req(ConfirmQuestion? q = null)
    {
        var answers = new List<bool>();
        return (new ConfirmRequest(q ?? Q(), a => { lock (answers) answers.Add(a); }), answers);
    }

    [Fact]
    public void WithNoKilnSurfaceTheRequestGoesToTheOtherPresenterAndNothingStays()
    {
        var (r, answers) = Req();
        Assert.False(ConfirmPanel.SurfaceOpen);
        Assert.False(ConfirmPanel.TryPresent(r));
        Assert.Equal(0, ConfirmPanel.WaitingForTests);
        Assert.Null(ConfirmPanel.Current);
        ConfirmPanel.Observe(ConfirmHost.None);
        Assert.Empty(answers);
        Assert.False(r.Done);  // still the caller's to present
        Assert.Null(ConfirmPanel.Ask(Q(), _ => throw new InvalidOperationException("never answered")));
    }

    [Theory]
    [InlineData((int)ConfirmHost.Shell)]
    [InlineData((int)ConfirmHost.Screens)]
    public void WhileAKilnSurfaceIsOpenThePanelTakesIt(int host)
    {
        ConfirmPanel.Observe((ConfirmHost)host);
        Assert.True(ConfirmPanel.SurfaceOpen);
        var (r, answers) = Req();
        Assert.True(ConfirmPanel.TryPresent(r));
        Assert.Same(r, ConfirmPanel.Current);
        Assert.Same(r, ConfirmPanel.Current);  // the same one until it is answered
        Assert.Empty(answers);
    }

    [Fact]
    public void AnAnswerIsDeliveredExactlyOnce()
    {
        ConfirmPanel.Observe(ConfirmHost.Shell);
        var (r, answers) = Req();
        ConfirmPanel.TryPresent(r);
        Assert.Same(r, ConfirmPanel.Current);
        ConfirmPanel.Choose(true);
        ConfirmPanel.Choose(false);  // nothing shown any more
        Assert.False(r.Answer(false));
        Assert.False(r.Withdraw());  // the answer came first
        ConfirmPanel.Observe(ConfirmHost.None);
        Assert.Equal([true], answers);
        Assert.True(r.Done);
        Assert.Null(ConfirmPanel.Current);
    }

    [Fact]
    public void TheShellClosingAnswersTheShownAndTheWaitingQuestionsWithTheSafeChoice()
    {
        ConfirmPanel.Observe(ConfirmHost.Shell);
        var (a, answersA) = Req();
        var (b, answersB) = Req();
        ConfirmPanel.TryPresent(a);
        ConfirmPanel.TryPresent(b);
        Assert.Same(a, ConfirmPanel.Current);
        ConfirmPanel.Observe(ConfirmHost.None);
        Assert.Equal([false], answersA);
        Assert.Equal([false], answersB);
        Assert.Equal(0, ConfirmPanel.WaitingForTests);
        Assert.Null(ConfirmPanel.Current);
        ConfirmPanel.Observe(ConfirmHost.None);  // once only
        Assert.Single(answersA);
        Assert.Single(answersB);
    }

    [Fact]
    public void QuestionsShowOneAtATimeInOrder()
    {
        ConfirmPanel.Observe(ConfirmHost.Shell);
        var (a, answersA) = Req();
        var (b, answersB) = Req();
        ConfirmPanel.TryPresent(a);
        ConfirmPanel.TryPresent(b);
        Assert.Same(a, ConfirmPanel.Current);
        ConfirmPanel.Choose(false);
        Assert.Same(b, ConfirmPanel.Current);
        ConfirmPanel.Choose(true);
        Assert.Equal([false], answersA);
        Assert.Equal([true], answersB);
    }

    [Fact]
    public void AWithdrawnQuestionIsNeverAnsweredAndIsSkipped()
    {
        ConfirmPanel.Observe(ConfirmHost.Shell);
        var (a, answersA) = Req();
        var (b, _) = Req();
        ConfirmPanel.TryPresent(a);
        ConfirmPanel.TryPresent(b);
        Assert.Same(a, ConfirmPanel.Current);
        Assert.True(a.Withdraw());   // shown, then taken away (a token, an unload)
        Assert.Same(b, ConfirmPanel.Current);
        ConfirmPanel.Observe(ConfirmHost.None);
        Assert.Empty(answersA);
        Assert.False(a.Answer(true));
        var (c, _) = Req();
        c.Withdraw();
        ConfirmPanel.Observe(ConfirmHost.Shell);
        Assert.False(ConfirmPanel.TryPresent(c));  // a finished request is not taken
    }

    [Fact]
    public void TheSafeChoiceComesFirstAndHasTheFocus()
    {
        var buttons = ConfirmPanel.Buttons(Q());
        Assert.Equal(2, buttons.Length);
        Assert.Equal(("Keep settings", UiButtonKind.Secondary, false, true), buttons[0]);
        Assert.Equal(("Reset to defaults", UiButtonKind.Destructive, true, false), buttons[1]);
        Assert.Single(buttons, b => b.DefaultFocus);
    }

    [Theory]
    [InlineData((int)ConfirmTone.Destructive, UiButtonKind.Destructive)]
    [InlineData((int)ConfirmTone.Main, UiButtonKind.Primary)]  // gold trim only for a main non-destructive action
    [InlineData((int)ConfirmTone.Plain, UiButtonKind.Secondary)]
    public void TheActionGetsItsTonesStone(int tone, UiButtonKind kind)
    {
        var buttons = ConfirmPanel.Buttons(Q(tone: (ConfirmTone)tone));
        Assert.Equal(kind, buttons[1].Kind);
        Assert.Equal(UiButtonKind.Secondary, buttons[0].Kind);
        Assert.True(buttons[0].DefaultFocus);
    }

    [Fact]
    public void AModsQuestionMapsYesToTheActionAndNoToTheSafeChoice()
    {
        var q = ConfirmQuestion.FromMod("Burn it?", "The letter is gone.", "Burn", "Keep", "Letters");
        Assert.Equal(("Burn", "Keep", ConfirmTone.Destructive), (q.Act, q.Safe, q.Tone));
        Assert.Contains("Letters", q.Kicker, StringComparison.Ordinal);
        Assert.DoesNotContain("{mod}", ConfirmQuestion.FromMod("t", "b", "y", "n", null).Kicker, StringComparison.Ordinal);
    }

    [Fact]
    public void KilnsOwnQuestionsHaveTheirWords()
    {
        var q = ConfirmQuestion.ResetSettings("Flame Altars");
        Assert.Equal("Reset Flame Altars settings?", q.Title);
        Assert.Equal(("Keep settings", "Reset to defaults", ConfirmTone.Destructive), (q.Safe, q.Act, q.Tone));
        var c = ConfirmQuestion.ClearPlacement("Flame Altars");
        Assert.Equal("Clear UI placement for Flame Altars?", c.Title);
        Assert.Equal(("Keep placement", "Clear placement", ConfirmTone.Destructive), (c.Safe, c.Act, c.Tone));
        Assert.Contains("Flame Altars", c.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("shell.confirm", c.Title + c.Body + c.Safe + c.Act, StringComparison.Ordinal);  // no raw keys
        foreach (var x in new[] { ConfirmQuestion.DisableMod("Busy Hands"), ConfirmQuestion.RemoveMod("Busy Hands") })
        {
            Assert.Contains("Busy Hands", x.Title, StringComparison.Ordinal);
            Assert.DoesNotContain("shell.confirm", x.Title + x.Body + x.Safe + x.Act, StringComparison.Ordinal);  // no raw keys
        }
    }

    [Fact]
    public void TheShellsModalHookIsThePanelAndItsBackIsTheSafeChoice()
    {
        var modal = KilnShell.Modal;
        Assert.IsType<ConfirmPanel.ShellLayer>(modal);
        Assert.False(modal!.Active);
        Assert.False(modal.Back());
        ConfirmPanel.Observe(ConfirmHost.Shell);
        var (r, answers) = Req();
        ConfirmPanel.Ask(r.Question, a => answers.Add(a));
        Assert.True(modal.Active);
        Assert.True(modal.Back());
        Assert.False(modal.Active);
        Assert.Equal([false], answers);
        ConfirmPanel.TryPresent(Req().Request);
        ConfirmPanel.Observe(ConfirmHost.Screens);  // a full-screen screen over the shell draws it instead
        Assert.False(modal.Active);
    }

    [Fact]
    public void EscapeBelongsToTheConfirmationOnlyOverAScreenWithAQuestionShown()
    {
        Assert.False(ConfirmPanel.KeyBack());
        ConfirmPanel.Observe(ConfirmHost.Screens);
        Assert.False(ConfirmPanel.KeyBack());  // nothing shown: the screen's own Escape
        ConfirmPanel.TryPresent(Req().Request);
        Assert.NotNull(ConfirmPanel.Current);
        Assert.True(ConfirmPanel.KeyBack());
        ConfirmPanel.Observe(ConfirmHost.Screens);  // the next frame: the press survives the frame's surface check
        Assert.True(ConfirmPanel.TakeBack());
        Assert.False(ConfirmPanel.TakeBack());     // once
        Assert.NotNull(ConfirmPanel.Current);
        ConfirmPanel.Observe(ConfirmHost.Screens);
        Assert.True(ConfirmPanel.KeyBack());       // still shown frames later: Escape is still the confirmation's
        ConfirmPanel.ResetForTests();
        ConfirmPanel.Observe(ConfirmHost.Shell);
        ConfirmPanel.TryPresent(Req().Request);
        Assert.NotNull(ConfirmPanel.Current);
        Assert.False(ConfirmPanel.KeyBack());  // in the shell Esc / B come through the shell's Back
    }

    [Fact]
    public async Task RequestsRacingTheShellClosingAreEachAnsweredOnceOrLeftToTheOtherPresenter()
    {
        for (var round = 0; round < 50; round++)
        {
            ConfirmPanel.ResetForTests();
            ConfirmPanel.Observe(ConfirmHost.Shell);
            var made = new List<(ConfirmRequest R, List<bool> A, bool Taken)>();
            using var gate = new ManualResetEventSlim();
            var askers = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
            {
                gate.Wait(TestContext.Current.CancellationToken);
                for (var i = 0; i < 25; i++)
                {
                    var (r, a) = Req();
                    // The shell closes at once on a quiet machine; on a busy one the closing thread comes late, and the askers fill
                    // MaxWaiting (64) first: the 65th is refused (nothing of it stays here), as the other presenter's is.
                    bool taken;
                    try { taken = ConfirmPanel.TryPresent(r); }
                    catch (InvalidOperationException e) when (e.Message.Contains("questions wait already", StringComparison.Ordinal)) { taken = false; }
                    lock (made) made.Add((r, a, taken));
                }
            }, TestContext.Current.CancellationToken)).ToArray();
            gate.Set();
            ConfirmPanel.Observe(ConfirmHost.None);  // the shell closes meanwhile
            await Task.WhenAll(askers);
            ConfirmPanel.Observe(ConfirmHost.None);
            foreach (var (r, a, taken) in made)
            {
                if (taken) Assert.Equal([false], a);  // the panel's: the safe answer, once
                else
                {
                    Assert.Empty(a);       // the other presenter's: nothing here
                    Assert.False(r.Done);
                }
            }
        }
    }

    [Fact]
    public void AnEscapeForOneQuestionNeverAnswersTheNextOne()
    {
        ConfirmPanel.Observe(ConfirmHost.Screens);
        var (a, answersA) = Req();
        var (b, answersB) = Req();
        ConfirmPanel.TryPresent(a);
        Assert.Same(a, ConfirmPanel.Current);
        Assert.True(ConfirmPanel.KeyBack());  // Escape over a ...
        Assert.True(a.Withdraw());            // ... which its mod takes away before the next frame
        ConfirmPanel.Observe(ConfirmHost.Screens);
        Assert.Null(ConfirmPanel.Current);
        ConfirmPanel.TryPresent(b);           // minutes later, another question
        Assert.Same(b, ConfirmPanel.Current);
        Assert.False(ConfirmPanel.TakeBack());  // that press was a's: b was never seen
        Assert.Empty(answersA);
        Assert.Empty(answersB);

        // the same when the question the press was for got its answer from a click in that frame
        var (c, answersC) = Req();
        ConfirmPanel.TryPresent(c);
        Assert.True(ConfirmPanel.KeyBack());  // over b
        ConfirmPanel.Choose(true);            // b's action was clicked in the same frame
        Assert.Same(c, ConfirmPanel.Current);
        Assert.False(ConfirmPanel.TakeBack());
        Assert.Equal([true], answersB);
        Assert.Empty(answersC);
    }

    [Fact]
    public void KilnsOwnQuestionComesBeforeTheModsWaitingOnes()
    {
        ConfirmPanel.Observe(ConfirmHost.Shell);
        var (m1, _) = Req();
        var (m2, _) = Req();
        ConfirmPanel.TryPresent(m1);
        ConfirmPanel.TryPresent(m2);
        Assert.Same(m1, ConfirmPanel.Current);
        var own = ConfirmPanel.Ask(Q("Remove Busy Hands?"), _ => { });  // the player's own click (Mods: Remove)
        Assert.NotNull(own);
        ConfirmPanel.Choose(false);
        Assert.Same(own, ConfirmPanel.Current);  // not behind every question the mods queued
        ConfirmPanel.Choose(false);
        Assert.Same(m2, ConfirmPanel.Current);
    }

    [Fact]
    public void AtMost64ModQuestionsWaitAndWithdrawnOnesDoNotCount()
    {
        ConfirmPanel.Observe(ConfirmHost.Shell);
        var made = Enumerable.Range(0, 64).Select(_ => Req().Request).ToList();
        foreach (var r in made) Assert.True(ConfirmPanel.TryPresent(r));
        var (over, answers) = Req();
        Assert.Throws<InvalidOperationException>(() => ConfirmPanel.TryPresent(over));  // as the game's dialog refuses
        Assert.False(over.Done);
        Assert.Equal(64, ConfirmPanel.WaitingForTests);
        made[10].Withdraw();
        made[20].Withdraw();
        Assert.True(ConfirmPanel.TryPresent(over));  // a withdrawn question holds no place
        Assert.True(ConfirmPanel.TryPresent(Req().Request));
        Assert.Throws<InvalidOperationException>(() => ConfirmPanel.TryPresent(Req().Request));
        Assert.Equal(64, ConfirmPanel.WaitingForTests);
        Assert.NotNull(ConfirmPanel.Ask(Q(), _ => { }));  // Kiln's own question still gets in
        ConfirmPanel.Observe(ConfirmHost.None);
        Assert.Equal([false], answers);
    }

    [Fact]
    public void OverAFullScreenScreenOnTheShellTheShellsBackAnswersAndThePressCountsOnce()
    {
        var modal = KilnShell.Modal!;
        ConfirmPanel.Observe(ConfirmHost.Screens, shellOpen: true);
        var (a, answersA) = Req();
        var (b, answersB) = Req();
        ConfirmPanel.TryPresent(a);
        ConfirmPanel.TryPresent(b);
        Assert.True(modal.Active);              // the shell gives it Back (it does not draw it: the screens' panel does)
        Assert.True(ConfirmPanel.KeyBack());    // the window thread saw that Escape too
        Assert.True(modal.Back());              // the shell's Back: a answered, nothing unwinds or closes
        Assert.Equal([false], answersA);
        Assert.Same(b, ConfirmPanel.Current);
        Assert.False(ConfirmPanel.ScreenBack(padB: true));  // neither that Escape nor that B answers b as well
        Assert.Empty(answersB);
        ConfirmPanel.Observe(ConfirmHost.Screens);  // the shell closed under the screen
        Assert.False(modal.Active);
        Assert.True(ConfirmPanel.ScreenBack(padB: true));   // now B over the screen is the panel's own
    }

    [Fact]
    public void KilnKeepsFramesComingWhileAQuestionIsHeld()
    {
        Assert.Equal(0u, ConfirmPanel.Demand);
        ConfirmPanel.Observe(ConfirmHost.Screens);
        var (r, answers) = Req();
        ConfirmPanel.TryPresent(r);
        Assert.Equal(1u, ConfirmPanel.Demand);  // the screen may close with nothing else on screen: a frame must still come
        ConfirmPanel.Observe(ConfirmHost.None);
        Assert.Equal([false], answers);
        Assert.Equal(0u, ConfirmPanel.Demand);
        Assert.False(ConfirmPanel.TryPresent(Req().Request));
        Assert.Equal(0u, ConfirmPanel.Demand);
    }

    [Theory]
    [InlineData("Burn##it", "Burn#\u200B#it")]
    [InlineData("Burn###it", "Burn#\u200B#\u200B#it")]   // an odd run leaves no "##" either
    [InlineData("####", "#\u200B#\u200B#\u200B#")]
    [InlineData("100% sure", "100% sure")]
    public void DearImGuisButtonShowsTheWordsWithoutAnIdMarker(string words, string shown)
    {
        Assert.Equal(shown, ConfirmPanel.VisibleText(words));
        Assert.DoesNotContain("##", ConfirmPanel.VisibleText(words), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Busy Hands asks", 100, "Busy Hands asks")]
    [InlineData("Kiln Equipment Weapons Armor asks", 20, "Kiln Equipment We...")]
    [InlineData("Kiln asks", 2, "...")]
    [InlineData("e\u0301e\u0301e\u0301e\u0301", 6, "e\u0301...")]  // never between a letter and its accent
    public void TheCaptionIsCutToItsRoom(string text, float width, string shown) =>
        Assert.Equal(shown, ConfirmPanel.Fit(text, width, x => x.Length));

    [Fact]
    public void TheChoicesShowTheModsWordsExactlyWithAStableId()
    {
        using var widgets = new FakeButtons();
        FakeButtons.Answer = 1;  // clicked
        Assert.True(ConfirmPanel.ActionButton("kiln.confirm.act", "Burn ### 100%##x", UiButtonKind.Destructive,
            new UiWidgetOptions { DefaultFocus = true, Width = 170 }));
        Assert.Equal(("kiln.confirm.act", "Burn ### 100%##x", (uint)UiButtonKind.Destructive), FakeButtons.Last);
        FakeButtons.Answer = 0;
        Assert.False(ConfirmPanel.ActionButton("kiln.confirm.safe", "Keep", UiButtonKind.Secondary, default));
    }

    // kiln.ui.widgets with only its button (its other slots unused here)
    private sealed unsafe class FakeButtons : IDisposable
    {
        public static uint Answer;
        public static (string Id, string Label, uint Kind) Last;
        private readonly WidgetsNative.Table* _table;

        // beside the class's fake kiln.ui table (its constructor installed it and the backend)
        public FakeButtons()
        {
            _table = (WidgetsNative.Table*)System.Runtime.InteropServices.NativeMemory.AllocZeroed((nuint)sizeof(WidgetsNative.Table));
            _table->Header = new ServiceHeader { Size = (uint)sizeof(WidgetsNative.Table), Version = 1 };
            _table->Button = &Button;
            FakeUi.FakeUiTable.Other[WidgetsNative.Service] = (nint)_table;
            WidgetsNative.ResetForTests();
        }

        [System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
        private static uint Button(NativeStr id, NativeStr label, uint kind, float width, uint flags, NativeStr error)
        {
            Last = (id.ToString(), label.ToString(), kind);
            return Answer;
        }

        public void Dispose()
        {
            FakeUi.FakeUiTable.Other.Remove(WidgetsNative.Service);
            WidgetsNative.ResetForTests();
            System.Runtime.InteropServices.NativeMemory.Free(_table);
        }
    }

    [Fact]
    public void ThePanelSitsWhereThePlateHasIt()
    {
        // plate 11 at 1920x1080 (1 pixel a unit): the panel 635 x 399 centred on the display, the hint bar from 996
        Assert.Equal((642f, 340f), ConfirmPanel.Place(1920, 1080, 996, 635, 399, 40));
        // a tall panel moves up off the hint bar, never above the top margin
        Assert.Equal((642f, 76f), ConfirmPanel.Place(1920, 1080, 996, 635, 880, 40));
        Assert.Equal((642f, 40f), ConfirmPanel.Place(1920, 1080, 996, 635, 1000, 40));
        // 4K at 2 pixels a unit: the same place, twice the pixels
        Assert.Equal((1285f, 681f), ConfirmPanel.Place(3840, 2160, 1992, 1270, 798, 80));
    }

    [Fact]
    public void LinesAndChoicesHaveThePlatesSizes()
    {
        Assert.Equal(38 * 1.1f, ConfirmPanel.LineBox(38, 1.1f, 1, 30), 3);   // h2: 38 at 1.1
        Assert.Equal(23 * 1.36f * 2, ConfirmPanel.LineBox(23, 1.36f, 2, 40), 3);  // p: 23 at 1.36, at 2 pixels a unit
        Assert.Equal(38 * 1.1f, ConfirmPanel.LineBox(38, 1.1f, 1, 46), 3);   // the font's taller box is centred, not stacked
        Assert.Equal(80, ConfirmPanel.LineBox(23, 1.36f, 1, 80), 3);         // a far taller font gets its own height
        Assert.Equal(160, ConfirmPanel.ButtonWidth(122, 1), 3);              // "Keep settings": 19 each side
        Assert.Equal(120, ConfirmPanel.ButtonWidth(20, 1), 3);               // "OK": a target still
    }

    [Fact]
    public void TheSafeChoiceShowsItsFocusOutlineFromTheFirstFrameAndNeverTwice()
    {
        Assert.False(ConfirmPanel.RingOff(fresh: true, navKey: false, wasOff: true));   // a new question: the panel draws it
        Assert.False(ConfirmPanel.RingOff(fresh: false, navKey: false, wasOff: false)); // the pointer away, frames later: still
        Assert.True(ConfirmPanel.RingOff(fresh: false, navKey: true, wasOff: false));   // an arrow, Tab or the d-pad: ImGui's own
        Assert.True(ConfirmPanel.RingOff(fresh: false, navKey: false, wasOff: true));   // and it stays ImGui's for that question
    }

    [Fact]
    public void EnterTakesTheChoiceWithTheRingWhenNoNavigationKeyWasUsedAndNotOnTheFirstFrame()
    {
        // after a mouse drag (the arrange mode) Dear ImGui's own highlight is off and would ignore Enter
        Assert.True(ConfirmPanel.EnterTakes(fresh: false, ringShown: true, enterPressed: true, defaultFocus: true));
        Assert.False(ConfirmPanel.EnterTakes(fresh: true, ringShown: true, enterPressed: true, defaultFocus: true));    // the press that asked the question
        Assert.False(ConfirmPanel.EnterTakes(fresh: false, ringShown: false, enterPressed: true, defaultFocus: true));  // ImGui's outline: ImGui takes it
        Assert.False(ConfirmPanel.EnterTakes(fresh: false, ringShown: true, enterPressed: false, defaultFocus: true));
        // never confirms the action/destructive choice (an aborted mouse press on it can move NavId without a navigation key)
        Assert.False(ConfirmPanel.EnterTakes(fresh: false, ringShown: true, enterPressed: true, defaultFocus: false));
    }

    [Fact]
    public void ScreenBackIgnoresGamepadBOnAQuestionsFirstFrame()
    {
        ConfirmPanel.Observe(ConfirmHost.Screens);
        ConfirmPanel.TryPresent(Req().Request);
        Assert.NotNull(ConfirmPanel.Current);
        // the B press that asked the question (e.g. leaving the dirty HUD arrange mode) must not also dismiss it that frame
        Assert.False(ConfirmPanel.ScreenBack(padB: true, fresh: true));
        Assert.True(ConfirmPanel.ScreenBack(padB: true, fresh: false));
    }

    [Fact]
    public void EveryKilnConfirmQuestionFocusesTheSafeChoiceByDefault()
    {
        ConfirmQuestion[] all =
        [
            ConfirmQuestion.ResetSettings("Flame Altars"),
            ConfirmQuestion.ClearPlacement("Flame Altars"),
            ConfirmQuestion.DisableMod("Busy Hands"),
            ConfirmQuestion.RemoveMod("Busy Hands"),
            ConfirmQuestion.HideKiln("Insert"),
            ConfirmQuestion.FromMod("Delete?", "Gone forever.", "Delete", "Keep", "Test Mod"),
            new("Discard your HUD changes?", "Body", "Keep arranging", "Discard", ConfirmTone.Destructive),
        ];
        foreach (var q in all)
        {
            var buttons = ConfirmPanel.Buttons(q);
            Assert.Equal(2, buttons.Length);
            Assert.False(buttons[0].Act);
            Assert.True(buttons[0].DefaultFocus);
            Assert.True(buttons[1].Act);
            Assert.False(buttons[1].DefaultFocus);
        }
    }

    [Fact]
    public void TheCrestShowsThePatternAtItsOwnAspect()
    {
        // a 512 x 512 pattern drawn 660 wide behind a 559 x 64 crest: centred across, 57 % down
        var (u0, v0, u1, v1) = ConfirmPanel.PatternCrop(559, 64, 660, 512, 512);
        Assert.Equal(50.5f / 660, u0, 4);
        Assert.Equal(609.5f / 660, u1, 4);
        Assert.Equal((660 - 64) * 0.57f / 660, v0, 4);
        Assert.Equal(64f / 660, v1 - v0, 4);  // no stretching: as tall a share as the crest is of the drawn pattern
        Assert.Equal((0f, 0f, 1f, 1f), ConfirmPanel.PatternCrop(559, 64, 0, 512, 512));
    }

    [Theory]
    [InlineData(200, 500, 800, 200, false)]   // fits
    [InlineData(600, 900, 800, 500, true)]    // 100 too tall: the words' view gives it up and scrolls
    [InlineData(600, 2000, 800, 80, true)]    // never under the minimum view
    [InlineData(50, 2000, 800, 50, false)]    // short words in a too-small display: no scrolling for nothing
    public void LongWordsScrollInsideThePanel(float words, float panel, float max, float view, bool scrolls)
    {
        Assert.Equal((view, scrolls), ConfirmPanel.WordsView(words, panel, max));
    }
}
