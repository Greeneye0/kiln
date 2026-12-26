// SPDX-License-Identifier: MIT
// The Keys page's clash rows in the side panel as controls (HadToRegister, Kiln 1.0): each row has two targets, the key cap,
// which changes that key right there (the panel stays), and the name, which takes the player to that action's cell. The
// harness is KeysPageClashTests' (this is its second part): no game, fake kiln.ui, theme and widgets tables.
using Kiln.FakeUi;
using Xunit;

#pragma warning disable KILNX033 // the redesign's experimental surface

namespace Kiln.KeysPageClashTests;

public sealed partial class KeysPageClashTests
{
    private static string NameTarget(KeyBinding b, string cell = "k") => "##kiln.clash." + b.Id + "." + cell + ".name";
    private static string CapTarget(KeyBinding b, string cell = "k") => "##kiln.clash." + b.Id + "." + cell + ".cap";
    private static string ListCell(KeyBinding b, string cell = "k") => "##kiln.keys." + b.Id + "." + cell;

    // two mods on one keyboard key (and one third on its own); the page open with a cell of the first one focused, as the
    // player has it when the panel shows that action's clash
    private void Clashing(Action<PageKeys, KeyBinding, KeyBinding> test, ShellDevice device = ShellDevice.Keyboard,
        string key = "F6", bool nav = true)
    {
        var n = Guid.NewGuid().ToString("N");
        var a = Register("row.a." + n, key, "Open altar ledger", "Row Flame Altars");
        var b = Register("row.b." + n, key, "Open settlement ledger", "Row Hearth Home");
        var page = new PageKeys();
        WithRows(page, () =>
        {
            page.SearchForTests("Row ");
            Look(page, a, device: device, nav: nav);
            test(page, a, b);
        });
    }

    private void WithRows(PageKeys page, Action test)
    {
        FakeUiTable.MenuOpen = true;
        _recording = true;
        try { test(); }
        finally
        {
            _recording = false;
            _clickButton = null;
            _clickSelectable = null;
            _tick = null;
            _focusSelectableId = null;
            _focusButton = null;
            FakeUiTable.Pressed.Clear();
            UiEngine.ResetCaptureForTests();
            FakeUiTable.MenuOpen = false;
        }
    }

    // the player looks at a cell: it has the focus for a frame, and the panel shows its action
    private void Look(PageKeys page, KeyBinding b, string cell = "k", ShellDevice device = ShellDevice.Keyboard, bool nav = true)
    {
        _focusSelectableId = ListCell(b, cell);
        Frame(page, device: device, nav: nav);
        _focusSelectableId = null;
        Frame(page, device: device, nav: nav);
    }

    private static List<string> Frame(PageKeys page, UiKey? pressed = null, ShellDevice device = ShellDevice.Keyboard, bool nav = true)
    {
        Calls.Clear();
        FakeUiTable.Pressed.Clear();
        if (pressed is { } k) FakeUiTable.Pressed.Add(k);
        DrawPageAt(page, 1920, 1080, 1, 1, 0, navVisible: nav, device: device);
        FakeUiTable.Pressed.Clear();
        return [.. Calls];
    }

    // the player activates a target (a click, Enter or A), and the page draws the frame after
    private static List<string> Activate(PageKeys page, string target, ShellDevice device = ShellDevice.Keyboard)
    {
        _clickSelectable = target;
        Frame(page, device: device);
        Assert.True(_clickSelectable is null, "not there to activate: " + target);
        return Frame(page, device: device);
    }

    // the captured press reaches ImGui too, so the page ignores presses for a moment after it: this is that moment passed
    private static void Moment() => UiEngine.ResetCaptureForTests();

    // the player presses one of the question's buttons, a moment after the captured key
    private static void Click(PageKeys page, string button, ShellDevice device = ShellDevice.Keyboard)
    {
        Moment();
        _clickButton = button;
        Frame(page, device: device);
        Assert.True(_clickButton is null, "not there to click: " + button);
    }

    // (the theories say pad or not: ShellDevice is internal, a public test method can't take it)
    private static ShellDevice Device(bool pad) => pad ? ShellDevice.Gamepad : ShellDevice.Keyboard;

    private static bool Drawn(List<string> calls, string target) => calls.Contains("cell " + target);

    private static void Focused(List<string> calls, string target) =>
        Assert.Equal("focus", CallBefore(calls, c => c == "cell " + target));

    private static bool ClashTarget(string call) => call.StartsWith("cell ##kiln.clash.", StringComparison.Ordinal);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_clash_rows_name_selects_the_action_at_its_clashing_cell(bool pad)
    {
        var device = Device(pad);
        var n = Guid.NewGuid().ToString("N");
        var a = Register("row.a." + n, "F6", "Open altar ledger", "Row Flame Altars");
        // the clashing key is its second one: the right slot of the right column
        var b = KeyBindings.RegisterSlots("row.b." + n, "F7", new Dictionary<string, string> { ["keyboard.num"] = "F6" }, null,
            "Open settlement ledger", "Row Hearth Home");
        _bindings.Add(b);
        var page = new PageKeys();
        WithRows(page, () =>
        {
            page.SearchForTests("Row ");
            Look(page, a, device: device);
            var calls = Activate(page, NameTarget(b, "k.1"), device);
            Focused(calls, ListCell(b, "k.1"));
            Assert.Equal((b.Id, KeyDevice.Keyboard, 1), page.SelectedForTests);
            Assert.False(page.Capture.Armed);
            // the panel shows that action now, and its own clash list leads back
            calls = Frame(page, device: device);
            Assert.True(Drawn(calls, NameTarget(a)));
            Assert.False(Drawn(calls, NameTarget(b, "k.1")));  // the row of the action shown is no button
            calls = Activate(page, NameTarget(a), device);
            Focused(calls, ListCell(a));
            Assert.Equal((a.Id, KeyDevice.Keyboard, 0), page.SelectedForTests);
        });
    }

    [Fact]
    public void A_clash_on_a_controller_button_leads_to_the_controller_cell()
    {
        var n = Guid.NewGuid().ToString("N");
        var a = Register("row.a." + n, "F6", "Open altar ledger", "Row Flame Altars");
        var b = Register("row.b." + n, "F7", "Open settlement ledger", "Row Hearth Home");
        Assert.True(KeyBindings.Rebind(a.Id, "Pad:Y"));
        Assert.True(KeyBindings.Rebind(b.Id, "Pad:Y"));
        var page = new PageKeys();
        WithRows(page, () =>
        {
            page.SearchForTests("Row ");
            Look(page, a, "c", ShellDevice.Gamepad);
            var calls = Activate(page, NameTarget(b, "c"), ShellDevice.Gamepad);
            Focused(calls, ListCell(b, "c"));
            Assert.Equal((b.Id, KeyDevice.Controller, 0), page.SelectedForTests);
        });
    }

    [Theory]
    [InlineData("search")]
    [InlineData("changed")]
    public void A_row_reaches_an_action_the_search_or_a_filter_hides(string hiding) => Clashing((page, a, b) =>
    {
        if (hiding == "search") page.SearchForTests("Row Flame");
        else
        {
            // the first one changed (so it stays under the filter), the second one as it came
            Assert.True(KeyBindings.Rebind(a.Id, "F8"));
            Assert.True(KeyBindings.Rebind(a.Id, "F6"));
            Assert.True(KeyBindings.Rebind(a.Id, "Pad:Y"));
            page.FilterForTests(false, true);
        }
        Look(page, a);
        Assert.DoesNotContain(page.ShownForTests.SelectMany(g => g.Actions), x => x.Id == b.Id);
        var calls = Activate(page, NameTarget(b));
        Assert.Contains(page.ShownForTests.SelectMany(g => g.Actions), x => x.Id == b.Id);
        Focused(calls, ListCell(b));
        Assert.Equal(b.Id, page.SelectedForTests.Id);
        Assert.Contains(Checks, c => c.Key.Contains(ChangedBox) && !c.Value.On);
    });

    [Fact]
    public void Only_what_hides_the_action_goes_off() => Clashing((page, a, b) =>
    {
        page.FilterForTests(true, false);  // both clash: this filter hides neither
        page.SearchForTests("Row Flame");
        Look(page, a);
        Activate(page, NameTarget(b));
        Assert.Contains(Checks, c => c.Key.Contains(ConflictsBox) && c.Value.On);
        Assert.Contains(page.ShownForTests.SelectMany(g => g.Actions), x => x.Id == b.Id);
    });

    [Fact]
    public void Rows_do_nothing_while_a_key_is_captured() => Clashing((page, a, b) =>
    {
        page.StartCapture(page.Action(a.Id)!, KeyDevice.Keyboard);
        Frame(page);
        Activate(page, NameTarget(b));
        Assert.True(page.Capture.Armed);
        Assert.Equal(a.Id, page.Capture.Id);
        Assert.Equal(a.Id, page.SelectedForTests.Id);
        Activate(page, CapTarget(b));
        Assert.Equal(a.Id, page.Capture.Id);
    });

    [Theory]
    [InlineData("name")]
    [InlineData("cap")]
    public void A_row_answers_the_question_with_Cancel_and_goes_there(string target) => Clashing((page, a, b) =>
    {
        var c = Register("row.c." + Guid.NewGuid().ToString("N"), "K", "Open the trade post", "Row Trade Post");
        page.RefreshForTests();
        page.StartCapture(page.Action(a.Id)!, KeyDevice.Keyboard);
        Frame(page);
        Assert.True(PressKey(0x4B));  // K, which the third mod has
        Frame(page);
        Assert.NotNull(page.AskedForTests);
        Moment();
        var calls = Activate(page, target == "name" ? NameTarget(c) : CapTarget(c));
        Assert.Null(page.AskedForTests);
        Assert.False(page.Capture.Armed);
        Assert.Equal("F6", a.Key.ToString());
        Assert.Equal("K", c.Key.ToString());
        Assert.Equal(c.Id, page.SelectedForTests.Id);
        Focused(calls, ListCell(c));
    });

    [Fact]
    public void A_rows_key_cap_changes_that_key_and_the_panel_stays() => Clashing((page, a, b) =>
    {
        Activate(page, CapTarget(b));
        Assert.True(page.Capture.Armed);
        Assert.Equal(b.Id, page.Capture.Id);
        Assert.Equal(KeyDevice.Keyboard, page.Capture.Device);
        var calls = Frame(page);
        Assert.True(Drawn(calls, CapTarget(b)));  // the panel still lists the first action's clash
        Assert.True(Drawn(calls, CapTarget(a)));
        Assert.Contains(DrawPageAt(page, 1920, 1080, 1, 1, 0, navVisible: true).Texts, t => t.Text == "Listening…" && t.X > 1300);
        Assert.True(PressKey(0x4B));  // K
        Frame(page);
        Assert.Equal(b.Id, page.AskedForTests!.Action.Id);
        Assert.Equal("F6", b.Key.ToString());
        Click(page, "kiln.keys.confirm");
        calls = Frame(page);
        Assert.Equal("K", b.Key.ToString());
        Assert.Equal((a.Id, KeyDevice.Keyboard, 0), page.SelectedForTests);
        Assert.DoesNotContain(calls, ClashTarget);  // solved: no row is left
    });

    [Theory]
    [InlineData("escape")]
    [InlineData("cancel")]
    [InlineData("keep")]
    [InlineData("again")]
    [InlineData("same")]
    public void Leaving_a_rows_change_leaves_all_as_it_was(string how) => Clashing((page, a, b) =>
    {
        Activate(page, CapTarget(b));
        Assert.Equal(b.Id, page.Capture.Id);
        switch (how)
        {
            case "escape":
                Assert.True(PressKey(0x1B));
                break;
            case "cancel":  // no captured key to wait out: the capture is still up
                _clickButton = "kiln.keys.cancel";
                Frame(page);
                Assert.Null(_clickButton);
                break;
            case "keep":
                Assert.True(PressKey(0x4B));
                Frame(page);
                Click(page, "kiln.keys.keepkey");
                break;
            case "same":  // the key it has: nothing is asked
                Assert.True(PressKey(0x75));  // F6
                break;
            default:  // the listening cap pressed again, as a listening cell is
                Activate(page, CapTarget(b));
                break;
        }
        Frame(page);
        var calls = Frame(page);
        Assert.False(page.Capture.Armed);
        Assert.Null(page.AskedForTests);
        Assert.Equal("F6", b.Key.ToString());
        Assert.False(b.Assignments.Any(s => s.IsOverridden));
        Assert.Equal((a.Id, KeyDevice.Keyboard, 0), page.SelectedForTests);
        Assert.True(Drawn(calls, CapTarget(b)));
    });

    // Back to the row it came from: the keyboard's or the controller's focus is on that cap again, or, the clash solved, on
    // the cell the panel shows
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void After_a_rows_change_the_focus_is_not_lost(bool solved) => Clashing((page, a, b) =>
    {
        Activate(page, CapTarget(b), ShellDevice.Gamepad);
        Assert.True(PressKey(0x4B));
        Frame(page, device: ShellDevice.Gamepad);
        Click(page, solved ? "kiln.keys.confirm" : "kiln.keys.keepkey", ShellDevice.Gamepad);
        var calls = Frame(page, device: ShellDevice.Gamepad);
        Assert.Equal(solved ? "K" : "F6", b.Key.ToString());
        Focused(calls, solved ? ListCell(a) : CapTarget(b));
    });

    [Fact]
    public void A_rows_new_key_that_clashes_again_shows_the_new_clash() => Clashing((page, a, b) =>
    {
        var c = Register("row.c." + Guid.NewGuid().ToString("N"), "K", "Open the trade post", "Row Trade Post");
        page.RefreshForTests();
        Look(page, a);
        Activate(page, CapTarget(b));
        Assert.True(PressKey(0x4B));
        Frame(page);
        Click(page, "kiln.keys.confirm");
        var calls = Frame(page);
        Assert.Equal("K", b.Key.ToString());
        Assert.Equal(a.Id, page.SelectedForTests.Id);  // the panel is still the first action's
        Assert.True(Drawn(calls, CapTarget(b)), "the changed row is gone though its new key clashes");
        Assert.True(Drawn(calls, CapTarget(c)));
        Assert.False(Drawn(calls, CapTarget(a)));
        // ... and once the player looks elsewhere it is that action's own list again
        Look(page, c);
        Look(page, a);
        Assert.DoesNotContain(Frame(page), ClashTarget);
    });

    [Fact]
    public void The_action_goes_away_while_its_row_waits() => Clashing((page, a, b) =>
    {
        Activate(page, CapTarget(b));
        Assert.Equal(b.Id, page.Capture.Id);
        b.Dispose();
        Frame(page);
        var calls = Frame(page);
        Assert.False(page.Capture.Armed);
        Assert.Null(UiEngine.CaptureId);
        Assert.Equal(a.Id, page.SelectedForTests.Id);
        Assert.DoesNotContain(calls, ClashTarget);
    });

    [Fact]
    public void A_cell_chosen_while_a_row_listens_takes_over() => Clashing((page, a, b) =>
    {
        Activate(page, CapTarget(b));
        _focusSelectableId = ListCell(a);
        Activate(page, ListCell(a));
        _focusSelectableId = null;
        Assert.Equal(a.Id, page.Capture.Id);
        Assert.True(PressKey(0x4B));
        Frame(page);
        Click(page, "kiln.keys.confirm");
        Frame(page);
        Assert.Equal("K", a.Key.ToString());
        Assert.Equal("F6", b.Key.ToString());
        Assert.Equal(a.Id, page.SelectedForTests.Id);
    });

    [Fact]
    public void A_controller_button_is_taken_from_a_row() => Clashing((page, a, b) =>
    {
        Assert.True(KeyBindings.Rebind(a.Id, "Pad:Y"));
        Assert.True(KeyBindings.Rebind(b.Id, "Pad:Y"));
        page.RefreshForTests();
        Look(page, a, "c", ShellDevice.Gamepad);
        Activate(page, CapTarget(b, "c"), ShellDevice.Gamepad);
        Assert.Equal(b.Id, page.Capture.Id);
        Assert.Equal(KeyDevice.Controller, page.Capture.Device);
        PressKey(0x20E);  // X on a controller, pressed and let go
        Frame(page, device: ShellDevice.Gamepad);
        Assert.Equal(b.Id, page.AskedForTests!.Action.Id);
        Click(page, "kiln.keys.confirm", ShellDevice.Gamepad);
        Frame(page, device: ShellDevice.Gamepad);
        Assert.Equal("Pad:X", b.PadKey.ToString());
        Assert.Equal((a.Id, KeyDevice.Controller, 0), page.SelectedForTests);
        // the controller clash is solved; the two still share their keyboard key
        Assert.DoesNotContain(Frame(page, device: ShellDevice.Gamepad), c => ClashTarget(c) && c.Contains(".c.", StringComparison.Ordinal));
    });

    [Fact]
    public void The_shown_actions_own_row_is_no_button_but_its_cap_changes_its_key() => Clashing((page, a, b) =>
    {
        var calls = Frame(page);
        Assert.False(Drawn(calls, NameTarget(a)));
        Assert.True(Drawn(calls, NameTarget(b)));
        Activate(page, CapTarget(a));
        Assert.Equal(a.Id, page.Capture.Id);
        Assert.True(PressKey(0x4B));
        Frame(page);
        Click(page, "kiln.keys.confirm");
        Frame(page);
        Assert.Equal("K", a.Key.ToString());
        Assert.Equal(a.Id, page.SelectedForTests.Id);
    });

    // a mod's key from another loader that can't be changed now: its cap is no control, and the pointer on it says why; its
    // name still leads to its row
    [Fact]
    public void A_locked_keys_cap_is_plain()
    {
        var config = Path.Combine(_tempRoot, "config");
        var schema = Directory.CreateDirectory(Path.Combine(config, ".schema", "emf"));
        File.WriteAllText(Path.Combine(schema.FullName, "demo.json"),
            """{"id":"demo","entries":[{"path":"demo.toggle","emfType":"keybind","default":"F6","label":"Toggle overlay"}]}""");
        var mod = new EmfSettingsStore.ModRef("demo", "Row Emf Demo", config);
        var a = Register("row.a." + Guid.NewGuid().ToString("N"), "F6", "Open altar ledger", "Row Flame Altars");
        EmfSettingsStore.ResetForTests();
        try
        {
            EmfSettingsStore.Mods = () => [mod];
            EmfSettingsStore.Hosting = () => false;
            EmfSettingsStore.Read(mod);
            var page = new PageKeys();
            WithRows(page, () =>
            {
                page.SearchForTests("Row ");
                Look(page, a);
                var calls = Frame(page);
                Assert.True(Drawn(calls, "##kiln.clash.emf/demo/toggle.k.name"));
                Assert.False(Drawn(calls, "##kiln.clash.emf/demo/toggle.k.cap"));
                Assert.True(Drawn(calls, CapTarget(a)));
                calls = Activate(page, "##kiln.clash.emf/demo/toggle.k.name");
                Focused(calls, "##kiln.keys.emf/demo/toggle.k");
                Assert.False(page.Capture.Armed);
            });
        }
        finally { EmfSettingsStore.ResetForTests(); }
    }

    // ---- the keyboard's and the controller's way ----

    [Fact]
    public void Left_from_shared_bindings_with_an_empty_list_returns_to_the_filter()
    {
        var id = Guid.NewGuid().ToString("N");
        var a = Register("row.a." + id, "F6", "Open altar ledger", "Row Flame Altars");
        Register("row.b." + id, "F6", "Open settlement ledger", "Row Hearth Home");
        var page = new PageKeys();
        WithRows(page, () =>
        {
            page.FilterForTests(true, true);
            _focusSelectableId = NameTarget(a);
            Frame(page);
            Assert.Null(page.SelectedForTests.Id);
            Frame(page, UiKey.Left);
            var calls = Frame(page);
            Assert.Equal("focus", CallBefore(calls, c => c.StartsWith("check ", StringComparison.Ordinal) && c.Contains(ConflictsBox)));
        });
    }

    [Theory]
    [InlineData(1280, 800)]
    [InlineData(1920, 1080)]
    public void Five_buttons_never_crowd_out_the_clash_controls(int w, int h) => Clashing((page, a, b) =>
    {
        Assert.True(KeyBindings.Rebind(a.Id, "F8"));
        Assert.True(KeyBindings.Rebind(b.Id, "F8"));
        page.RefreshForTests();
        Look(page, a);
        Calls.Clear();
        DrawPageAt(page, w, h, 1.5f, 1.4f, 0);
        Assert.Equal(5, ButtonPlaces.Count);
        Assert.Contains("cell " + NameTarget(b), Calls);
        Assert.Contains("cell " + CapTarget(b), Calls);
    });

    [Theory]
    [InlineData("en", "Mouse mode")]
    [InlineData("de", "Mausmodus")]
    public void Hud_mouse_subtitle_leaves_room_for_the_clash_and_the_other_actions_cap(string language, string subtitle)
    {
        KilnText.Directory = Path.Combine(RepoRoot(), "runtime", "locales");
        KilnText.Configure(language);
        using var hud = HudMouseKey.Register();
        var other = Register("journal.open", "F2", language == "de" ? "Notizen öffnen" : "Open notes", "Journal");
        var page = new PageKeys();
        WithRows(page, () =>
        {
            page.SearchForTests("HUD");
            _letters = true;
            _focusSelectableId = ListCell(hud);
            foreach (var (w, h) in new[] { (1280, 800), (1920, 1080), (3440, 1440) })
            foreach (var scale in new[] { 1f, 1.25f, 1.5f })
            foreach (var text in new[] { 1f, 1.2f, 1.4f })
            {
                Calls.Clear();
                var pixels = scale * Math.Min(w / 1920f, h / 1080f);
                var drawn = DrawPageAt(page, w, h, pixels, text, 0, navVisible: true).Texts;
                var layout = ShellLayout.Compute(w, h, pixels, UiGameLook.Tokens);
                var panel = SystemSplit.Of(layout.Content, layout.Scale).Info;
                var line = Assert.Single(drawn, t => t.X < panel.X && t.Text == subtitle);
                var shared = Assert.Single(drawn, t => t.X < panel.X && t.ColorToken == UiToken.Ember && t.Text.Contains("Journal"));
                if (shared.Y == line.Y) Assert.True(shared.X > line.X + subtitle.Length * line.Size * 0.6f * text * _scale);
                else Assert.True(shared.Y >= line.Y + line.Size * 1.2f * text * _scale && shared.X == line.X);
                Assert.Contains("Journal", shared.Text);
                Assert.Equal(KilnText.T("hudmouse.key"), string.Join(" ", drawn.Where(t => t.X == line.X &&
                    t.Style == (uint)GameTextStyle.UiBody && t.Y < line.Y).Select(t => t.Text)));
                var heading = Assert.Single(drawn, t => t.X >= panel.X && t.Text == subtitle && t.Size == 19);
                if (scale == 1.5f && text == 1.4f && w == 1920)
                    Assert.Single(drawn, t => t.X >= panel.X && t.Text == subtitle);
                Assert.Equal(KilnText.T("hudmouse.key"), string.Join(" ", drawn.Where(t => t.X >= panel.X &&
                    t.Style == (uint)GameTextStyle.UiWindowTitle && t.Y < heading.Y).Select(t => t.Text)));
                Assert.True(heading.Y + 19 * text * _scale < ButtonPlaces.Min(b => b.Y));
                Assert.True(Drawn(Calls, NameTarget(other)) && Drawn(Calls, CapTarget(other)),
                    $"{language} at {w}x{h}, UI {scale}, text {text}: missing Journal controls, panel read " +
                    string.Join(" | ", drawn.Where(t => t.X >= panel.X).Select(t => t.Text)));
            }
        });
    }

    [Theory]
    [InlineData("en")]
    [InlineData("de")]
    [InlineData("es")]
    [InlineData("fr")]
    [InlineData("it")]
    [InlineData("ja")]
    [InlineData("ko")]
    [InlineData("pl")]
    [InlineData("pt-BR")]
    [InlineData("ru")]
    [InlineData("zh-CN")]
    public void Hud_buttons_and_search_hint_stay_whole_in_every_language(string language)
    {
        KilnText.Directory = Path.Combine(RepoRoot(), "runtime", "locales");
        KilnText.Configure(language);
        using var hud = HudMouseKey.Register();
        var journal = Register("journal.open", "F2", "Open notes", "Journal");
        var page = new PageKeys();
        WithRows(page, () =>
        {
            _letters = true;
            _focusSelectableId = ListCell(hud);
            var labels = new[] { HudMouseKey.ModeLabel, KilnText.T("keyspage.unbind_keyboard"),
                KilnText.T("keyspage.add_key"), KilnText.T("keyspage.show_raw") };
            foreach (var (w, h) in new[] { (1280, 800), (1920, 1080), (3440, 1440) })
            for (var percent = 150; percent >= 75; percent -= 5) // Settings > Kiln, including intermediate steps
            foreach (var text in LookSettings.TextScales)
            {
                Calls.Clear();
                DrawPageAt(page, w, h, percent / 100f * Math.Min(w / 1920f, h / 1080f), text, 0, navVisible: true);
                Assert.Equal(labels.Select(Joined), Enumerable.Range(0, ButtonPlaces.Count).Select(i => Joined(ButtonText(i))));
                Assert.Contains(_searchHint, new[] { KilnText.T("keyspage.search"), KilnText.T("shell.hints.search") });
                var letters = _searchHint!.EnumerateRunes().Sum(c => c.Value >= 0x2E80 ? 1f : .6f);
                var needed = letters * UiGameLook.Tokens.TypeOf(GameTextStyle.UiPlaceholder).Size * text + 55;
                Assert.True(needed * _scale <= _searchField.X1 - _searchField.X0 + .5f, $"'{_searchHint}' overlaps the selector");
            }

            // Also check the buttons that replace those four during a change, a capture and both confirmations.
            void Check(params string[] keys)
            {
                DrawPageAt(page, 1920, 1080, 1.5f, 1.4f, 0, navVisible: true);
                var expected = keys.Select(k => Joined(KilnText.T("keyspage." + k, ("owner", "Journal"))));
                Assert.Equal(expected, Enumerable.Range(0, ButtonPlaces.Count).Select(i => Joined(ButtonText(i))));
            }
            Assert.True(KeyBindings.Rebind(journal.Id, "F8"));
            page.RefreshForTests();
            Look(page, journal);
            Check("reset", "unbind_keyboard", "add_key", "reset_owner", "show_raw");
            Click(page, "kiln.keys.raw");
            Check("reset", "unbind_keyboard", "add_key", "reset_owner", "hide_raw");
            Click(page, "kiln.keys.resetowner");
            Check("keep", "reset_group");
            Click(page, "kiln.keys.keep");
            page.AskForTests(page.Action(journal.Id)!, KeyDevice.Keyboard, KeyChord.Parse("K"));
            Check("keep_key", "confirm");
            Click(page, "kiln.keys.keepkey");
            page.StartCapture(page.Action(journal.Id)!, KeyDevice.Controller);
            Check("add_button", "cancel", "unbind_controller");
        });
    }

    [Fact]
    public void Clash_rows_stack_only_the_names_that_need_room_and_wrap_a_long_action()
    {
        var ledger = Register("ledger", "F6", "Open settlement ledger", "Flamebound Ledger");
        Register("map", "F6", "Go", "Map");
        const string longName = "Find the nearest waypoint on the settlement map";
        Register("travel", "F6", longName, "Travel");
        Register("notes", "F6", "Open notes", "Journal");
        Register("craft", "F6", "Make", "Forge");
        var page = new PageKeys();
        WithRows(page, () =>
        {
            _letters = true;
            Look(page, ledger);
            var info = SystemSplit.Of(ShellLayout.Compute(1920, 1080, 1, UiGameLook.Tokens).Content, 1).Info;
            var panel = Texts.Where(t => t.X >= info.X && t.Y >= info.Y).ToList();
            DrawnText Owner(string s) => Assert.Single(panel, t => t.Text == s && t.Style == (uint)GameTextStyle.UiSecondary && t.Size == 16);
            DrawnText Action(string s) => Assert.Single(panel, t => t.Text == s && t.Style == (uint)GameTextStyle.UiControl);
            var mod = Owner("Flamebound Ledger");
            var name = Action("Open settlement ledger");
            Assert.True(mod.X == name.X && mod.Y < name.Y);
            Assert.True(Owner("Map").X < Action("Go").X);
            var owner = Owner("Travel");
            var lines = panel.Where(t => t.Y > owner.Y && t.X == owner.X && t.Style == (uint)GameTextStyle.UiControl)
                .TakeWhile(t => t.Y < owner.Y + 115).ToArray();
            Assert.True(lines.Length >= 2);
            Assert.Equal(longName, string.Join(" ", lines.Select(t => t.Text)));
        });
    }

    // ImGui restores the current item's child on submission, cancelling any focus request in another child that
    // came before it. Keep the name focused on the return frame, as in the preview (the move lands one frame later).
    [Theory]
    [InlineData(false, UiKey.Left)]
    [InlineData(true, UiKey.GamepadDpadLeft)]
    public void Left_submits_the_focused_clash_name_before_the_destination_cell(bool pad, UiKey left) => Clashing((page, a, b) =>
    {
        var device = Device(pad);
        Look(page, a, "c", device);
        _focusSelectableId = NameTarget(b);
        Frame(page, device: device);
        Frame(page, left, device);
        var calls = Frame(page, device: device);
        Focused(calls, ListCell(a, "c"));
        var name = calls.IndexOf("cell " + NameTarget(b));
        Assert.True(name >= 0 && name < calls.IndexOf("cell " + ListCell(a, "c")), "the focused name reclaimed focus after the list cell");
    });

    [Theory]
    [InlineData(false, UiKey.Down)]
    [InlineData(true, UiKey.GamepadDpadDown)]
    public void Down_from_the_last_cap_focuses_the_first_button(bool pad, UiKey down) => Clashing((page, a, b) =>
    {
        var device = Device(pad);
        Look(page, a, "c", device);
        _focusSelectableId = CapTarget(b);
        Frame(page, device: device);
        var calls = Frame(page, down, device);
        Assert.Equal("focus", CallBefore(calls, c => c.StartsWith("button ", StringComparison.Ordinal)));
    });

    [Theory]
    [InlineData(false, UiKey.Up)]
    [InlineData(true, UiKey.GamepadDpadUp)]
    public void Up_from_the_first_button_focuses_the_last_scrolling_cap_after_the_button(bool pad, UiKey up) =>
        Clashing((page, a, b) =>
        {
            for (var i = 0; i < 4; i++) Register("other." + i, "F6", "Ledger " + i, "Row Workshop");
            page.RefreshForTests();
            var device = Device(pad);
            Look(page, a, "c", device);
            _focusButton = "kiln.keys.addkey";
            void Large()
            {
                Calls.Clear();
                DrawPageAt(page, 1920, 1080, 1.5f, 1.4f, 0, navVisible: true, device: device);
            }
            Large();
            FakeUiTable.Pressed.Add(up);
            Large();
            FakeUiTable.Pressed.Clear();
            Large();
            var last = Calls.FindLastIndex(call => ClashTarget(call) && call.EndsWith(".cap", StringComparison.Ordinal));
            var button = Calls.FindIndex(call => call.Contains("kiln.keys.addkey", StringComparison.Ordinal));
            Assert.True(button >= 0 && last > button && Calls[last - 1] == "focus", string.Join(", ", Calls));
        });

    [Theory]
    [InlineData(true, UiKey.GamepadDpadRight, UiKey.GamepadDpadLeft)]
    [InlineData(false, UiKey.Right, UiKey.Left)]
    public void Right_from_a_rows_last_cell_reaches_the_clash_rows_and_Left_goes_back(bool pad, UiKey right, UiKey left)
    {
        var device = Device(pad);
        var n = Guid.NewGuid().ToString("N");
        var a = Register("row.a." + n, "F6", "Open altar ledger", "Row Flame Altars");
        var b = Register("row.b." + n, "F6", "Open settlement ledger", "Row Hearth Home");
        var page = new PageKeys();
        WithRows(page, () =>
        {
            page.SearchForTests("Row ");
            Look(page, a, "c", device);
            _focusSelectableId = ListCell(a, "c");
            Frame(page, device: device);
            var calls = Frame(page, right, device);
            Focused(calls, CapTarget(a));  // the first row's first target: the shown action's row has its cap only
            _focusSelectableId = CapTarget(a);
            Frame(page, device: device);
            Frame(page, left, device);
            _focusSelectableId = null;
            Focused(Frame(page, device: device), ListCell(a, "c"));

            _focusSelectableId = NameTarget(b);
            Frame(page, device: device);
            Frame(page, left, device);
            _focusSelectableId = null;
            Focused(Frame(page, device: device), ListCell(a, "c"));

            // on a cap with a name beside it, Left is the name's (ImGui's own move): the page does not take it to the list
            _focusSelectableId = CapTarget(b);
            Frame(page, device: device);
            Frame(page, left, device);
            _focusSelectableId = null;
            Assert.NotEqual("focus", CallBefore(Frame(page, device: device), c => c == "cell " + ListCell(a, "c")));
        });
    }

    [Theory]
    [InlineData(true, UiKey.GamepadDpadRight)]
    [InlineData(false, UiKey.Right)]
    public void A_page_without_clashes_moves_as_before(bool pad, UiKey right)
    {
        var device = Device(pad);
        var a = Register("row.a." + Guid.NewGuid().ToString("N"), "F6", "Open altar ledger", "Row Alone");
        var page = new PageKeys();
        WithRows(page, () =>
        {
            page.SearchForTests("Row Alone");
            Look(page, a, "c", device);
            _focusSelectableId = ListCell(a, "c");
            Frame(page, device: device);
            var calls = Frame(page, right, device);
            Assert.DoesNotContain(calls, ClashTarget);
            var first = CallBefore(calls, c => c.StartsWith("button ", StringComparison.Ordinal));
            // the controller's Right goes to the first button as before; the keyboard's is ImGui's own, as before
            Assert.Equal(device == ShellDevice.Gamepad, first == "focus");
        });
    }

    // Six actions on one key at the largest Kiln size and text scale: every one is in the panel's list (it scrolls), none is
    // left out in silence
    [Fact]
    public void More_clashes_than_fit_are_all_in_the_list()
    {
        var n = Guid.NewGuid().ToString("N");
        var all = Enumerable.Range(0, 6).Select(i => Register($"row.{i}.{n}", "F6", "Open ledger " + i, "Row Mod " + i)).ToArray();
        var page = new PageKeys();
        WithRows(page, () =>
        {
            page.SearchForTests("Row Mod");
            _focusSelectableId = ListCell(all[0]);
            var children = new List<string>();
            FakeUiTable.OnBeginChild = (id, _, _) => children.Add(id);
            try
            {
                DrawPageAt(page, 1920, 1080, 1.5f, 1.4f, 0, navVisible: true);
                _focusSelectableId = null;
                Calls.Clear();
                children.Clear();
                DrawPageAt(page, 1920, 1080, 1.5f, 1.4f, 0, navVisible: true);
            }
            finally { FakeUiTable.OnBeginChild = null; }
            foreach (var b in all)
                Assert.True(Drawn([.. Calls], CapTarget(b)), "not in the list: " + b.Id);
            Assert.Contains("##kiln.keys.clashes", children);
        });
    }

    // At the largest Kiln size and text scale the panel is narrow: a row's owner stands over its action, so neither is cut to a
    // few letters; where the panel has room for nothing else too, the other actions' rows come before the shown one's
    [Theory]
    [InlineData(1920f, 1080f, 1.5f, 1.4f, true)]
    [InlineData(1280f, 800f, 1.5f, 1.4f, false)]
    public void In_a_narrow_panel_a_rows_owner_stands_over_its_action(float width, float height, float scale, float textScale,
        bool othersFirst)
    {
        var n = Guid.NewGuid().ToString("N");
        var all = Enumerable.Range(0, 6).Select(i => Register($"narrow.{i}.{n}", "F6", "Open ledger " + i, "Row Mod " + i)).ToArray();
        var page = new PageKeys();
        WithRows(page, () =>
        {
            page.SearchForTests("Row Mod");
            _focusSelectableId = ListCell(all[0]);
            DrawPageAt(page, width, height, scale, textScale, 0, navVisible: true);
            _focusSelectableId = null;
            Calls.Clear();
            var texts = DrawPageAt(page, width, height, scale, textScale, 0, navVisible: true).Texts;
            var calls = Calls.ToList();
            var layout = ShellLayout.Compute(width, height, scale, UiGameLook.Tokens);
            var info = SystemSplit.Of(layout.Content, layout.Scale).Info;
            var panel = texts.Where(t => t.X >= info.X && t.Y >= info.Y).ToArray();
            // the first row in view, whichever that is (the list scrolls)
            var owner = panel.First(t => t.Style == (uint)GameTextStyle.UiSecondary && t.Text.StartsWith("Row Mod ", StringComparison.Ordinal));
            var action = Assert.Single(panel,
                t => t.Style == (uint)GameTextStyle.UiControl && t.Text == "Open ledger " + owner.Text["Row Mod ".Length..]);
            Assert.True(action.Y > owner.Y && action.X == owner.X, $"owner at {owner.X},{owner.Y}, action at {action.X},{action.Y}");
            if (othersFirst)
                Assert.True(calls.IndexOf("cell " + CapTarget(all[1])) < calls.IndexOf("cell " + CapTarget(all[0])),
                    "the shown action's own row is first");
        });
    }
}
