// SPDX-License-Identifier: MIT
// The Settings page's form with [ShowWhen] and [Collapsed] (PageSettingsSections.cs): what is greyed out or left out, what a
// closed section draws, says and remembers, and where the focus goes. On the fake widget table of SettingsPageTests.cs.
using Kiln.FakeUi;
using Xunit;

#pragma warning disable KILNX033 // the redesign's experimental surface

namespace Kiln.SettingsPageTests;

public enum LampMotion { Still, Fountain, Cascade }

public sealed class LampSection
{
    public LampMotion Motion { get; set; }
    [ShowWhen(nameof(Motion), LampMotion.Fountain, LampMotion.Cascade, Greyed = true)] public bool High { get; set; }
    [ShowWhen(nameof(High), Greyed = true)] public bool Higher { get; set; }
    public bool OwnLook { get; set; }
    [ShowWhen(nameof(OwnLook))] public bool Glow { get; set; }
}

public sealed class LampConfig
{
    public LampSection First { get; set; } = new();
    [Collapsed] public LampSection Second { get; set; } = new();
}

public sealed class OneLampConfig
{
    [Collapsed] public LampSection Only { get; set; } = new();
}

public sealed class DraftConfig
{
    public string Mode { get; set; } = "plain";
    [ShowWhen(nameof(Mode), "custom", Greyed = true)] public bool Custom { get; set; }
}

public sealed class MovingConfig
{
    [ShowWhen(nameof(Enabled))] public bool Detail { get; set; } = true;
    public bool Enabled { get; set; } = true;
}

public sealed unsafe partial class SettingsRestoreAndHistoryTests
{
    [Fact]
    public void A_focused_caption_that_disappears_returns_to_the_section_switch()
    {
        var (page, ctx, config, _, mod) = OpenLamps<GatedConfig>();
        try
        {
            LampFrame(page, ctx);
            FakeUiTable.FocusedSelectable = Head("garden");
            LampFrame(page, ctx);
            Assert.Equal("section:" + LampMod + "/garden", ctx.Nav.Remembered(ShellSection.Settings, "owner:" + LampMod));
            FakeUiTable.FocusedSelectable = _lastFocusedWidgetId = null;
            config.Set("water", false);
            LampFrame(page, ctx);
            Assert.DoesNotContain(Head("garden"), _selectables);
            Assert.Equal(Row("water"), _lastFocusedWidgetId);
            Assert.Equal("field:" + LampMod + "/water", ctx.Nav.Remembered(ShellSection.Settings, "owner:" + LampMod));
        }
        finally { FakeUiTable.FocusedSelectable = null; CloseLamps(mod); }
    }

    [Fact]
    public void A_menu_save_keeps_unseen_file_edits_in_hidden_greyed_and_folded_rows()
    {
        var (page, ctx, config, _, mod) = OpenLamps<LampConfig>();
        try
        {
            LampFrame(page, ctx);
            ConfigScreens.SetLive(config, "first.ownLook", true);
            var file = config.FilePath;
            var text = File.ReadAllText(file).Replace("\"glow\": false", "\"glow\": true")
                .Replace("\"high\": false", "\"high\": true");
            File.WriteAllText(file, text);  // the watcher has not run before the menu's queued save
            ConfigScreens.RunCommits();
            config.Reload();
            Assert.Equal(true, config.Get("first.ownLook"));
            Assert.Equal(true, config.Get("first.high"));
            Assert.Equal(true, config.Get("second.high"));
            Assert.Equal(true, config.Get("second.glow"));
            LampFrame(page, ctx);
            Assert.True(Greyed("first.high"));
            Assert.False(Changeable("second.glow"));
        }
        finally { ConfigScreens.ResetForTests(); CloseLamps(mod); }
    }

    [Fact]
    public void A_menu_save_does_not_replace_a_half_written_file()
    {
        var (_, _, config, _, mod) = OpenLamps<LampConfig>();
        try
        {
            ConfigScreens.SetLive(config, "first.ownLook", true);
            File.WriteAllText(config.FilePath, "{");
            ConfigScreens.RunCommits();
            Assert.Equal("{", File.ReadAllText(config.FilePath));
            Assert.NotNull(ConfigScreens.ErrorOf(config, "first.ownLook"));
            Assert.Equal(false, config.Get("first.ownLook"));
        }
        finally { ConfigScreens.ResetForTests(); CloseLamps(mod); }
    }

    [Fact]
    public void A_disappearing_focused_row_returns_focus_to_the_switch_and_retains_its_value()
    {
        var (page, ctx, config, source, mod) = OpenLamps<MovingConfig>();
        try
        {
            config.Set("detail", false);
            _focusFieldId = Row("detail");
            LampFrame(page, ctx);
            Assert.Equal(LampMod + "/detail", page.Inspected);
            _focusFieldId = _lastFocusedWidgetId = null;
            config.Set("enabled", false);
            LampFrame(page, ctx);
            Assert.False(Greyed("detail") || Changeable("detail"));
            Assert.Equal(Row("enabled"), _lastFocusedWidgetId);
            Assert.Equal(LampMod + "/enabled", page.Inspected);
            Assert.Equal("field:" + LampMod + "/enabled", ctx.Nav.Remembered(ShellSection.Settings, "owner:" + LampMod));
            Assert.Equal(false, config.Get("detail"));
            Assert.Equal(0, page.Target.Revision);
            Assert.Equal(2, SettingsEditor.ResetPlan(source.Owner().Fields).Count);
            page.Editor.Reset(page.Target, LampMod, source.Owner().Fields, ctx.NowMs);
            ConfigScreens.RunCommits();
            Assert.Equal(true, config.Get("detail"));
            Assert.True(page.Editor.Undo(page.Target, LampMod, ctx.NowMs + 1000));
            ConfigScreens.RunCommits();
            Assert.Equal(false, config.Get("detail"));
        }
        finally { ConfigScreens.ResetForTests(); CloseLamps(mod); }
    }

    [Fact]
    public void A_setting_declared_before_the_one_it_needs_opens_under_it_and_the_switch_stays_in_its_place()
    {
        var (page, ctx, config, _, mod) = OpenLamps<MovingConfig>();
        try
        {
            config.Set("enabled", false);
            var source = new FakeOwnerSource(LampMod, "Lamps", () =>
                [.. MakeFields(5, "before/"), .. ConfigFields.Of([config]), .. MakeFields(16, "after/")]);
            page.SourceOf = _ => source;
            _bodyWindowH = 176;
            _bodyScrollY = 200;
            _focusFieldId = Row("enabled");
            LampFrame(page, ctx);
            var before = _bodyScrollY;
            config.Set("enabled", true);
            LampFrame(page, ctx);
            Frames(page, ctx);
            Assert.Equal(before, _bodyScrollY, 1);
            Assert.True(Changeable("detail"));
            Assert.Equal(LampMod + "/enabled", page.Inspected);
        }
        finally { CloseLamps(mod); }
    }

    private static readonly List<string> Marks = [];

    [System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static void LampDivider(NativeStr label, NativeStr mark)
    {
        if (_inBodyChild) Marks.Add(mark.ToString().Trim());
    }

    private const string LampMod = "lamp-mod";
    private readonly List<string> _selectables = [];
    private string? _press;

    private (PageSettings Page, ShellPageContext Ctx, ConfigFile Config, FakeOwnerSource Source, ModContext Mod) OpenLamps<T>() where T : class, new()
    {
        Config.Reset();
        KilnText.ResetForTests();
        var mod = HostAccess.CreateContext(new ModInfo(LampMod, "Lamps", "1.0.0", _root), 0, _root);
        var before = HostAccess.Current;
        HostAccess.Current = mod;
        ConfigFile config;
        try { config = Config.Register<T>(); }
        finally { HostAccess.Current = before; }
        var source = new FakeOwnerSource(LampMod, "Lamps", () => ConfigFields.Of([config]));
        var nav = new ShellNav();
        nav.Open(ShellSection.Settings);
        var ctx = new ShellPageContext(nav) { Content = new PageRect(356, 154, 1492, 804) };
        var page = new PageSettings { SourceOf = id => id == LampMod ? source : null };
        FakeUiTable.OnSelectable = label =>
        {
            if (_inBodyChild) _selectables.Add(label);
            if (_focusNextPending && _inBodyChild)
            {
                _focusNextPending = false;
                _lastFocusedWidgetId = label;
            }
            if (label != _press) return false;
            _press = null;
            return true;
        };
        Assert.True(page.Open("owner:" + LampMod, ctx));
        return (page, ctx, config, source, mod);
    }

    private void LampFrame(PageSettings page, ShellPageContext ctx)
    {
        Marks.Clear();
        _table->Divider = &LampDivider;
        _selectables.Clear();
        DrawFrame(page, ctx, ctx.NowMs + 300);
        Assert.Null(page.Failed);
    }

    private static void CloseLamps(ModContext mod)
    {
        mod.Retire();
        Config.Reset();
    }

    private static string Row(string path) => "##" + LampMod + "/" + path;
    private static string Head(string section) => "##section:" + LampMod + "/" + section;
    private bool Greyed(string path) => _selectables.Contains(Row(path));
    private static bool Changeable(string path) => DrawnFieldIds.Contains(Row(path));

    [Fact]
    public void Two_configs_with_the_same_caption_fold_independently()
    {
        var (page, ctx, config, _, mod) = OpenLamps<OneLampConfig>();
        try
        {
            var before = HostAccess.Current;
            HostAccess.Current = mod;
            ConfigFile other;
            try { other = Config.Register<OneLampConfig>(ConfigKind.Client); }
            finally { HostAccess.Current = before; }
            var source = new FakeOwnerSource(LampMod, "Lamps", () => ConfigFields.Of([config, other]));
            page.SourceOf = _ => source;
            LampFrame(page, ctx);
            Assert.Contains(Head("only"), _selectables);
            var second = "##section:" + other.Id + "/only";
            Assert.Contains(second, _selectables);
            _press = second;
            LampFrame(page, ctx);
            LampFrame(page, ctx);
            Assert.False(Changeable("only.ownLook"));
            Assert.Contains("##" + other.Id + "/only.ownLook", DrawnFieldIds);
        }
        finally { CloseLamps(mod); }
    }

    [Fact]
    public void A_closed_section_marks_errors_and_restarts_even_when_the_setting_would_be_hidden()
    {
        var (page, ctx, config, _, mod) = OpenLamps<LampConfig>();
        try
        {
            config.Set("second.glow", true);
            LampFrame(page, ctx);
            Assert.DoesNotContain("Modified", Marks);
            var source = new FakeOwnerSource(LampMod, "Lamps", () => ConfigFields.Of([config])
                .Select(f => f.Key == LampMod + "/second.glow" ? f with { Error = "no", RequiresRestart = true, Active = false } : f).ToArray());
            page.SourceOf = _ => source;
            LampFrame(page, ctx);
            Assert.Contains("Invalid value · Needs restart", Marks);
            _press = Head("second");
            LampFrame(page, ctx);
            LampFrame(page, ctx);
            Assert.True(Greyed("second.glow")); // the warning stays readable after opening it
            Assert.False(Changeable("second.glow"));
        }
        finally { CloseLamps(mod); }
    }

    [Fact]
    public void Closing_over_the_focused_control_hands_keyboard_focus_to_its_caption()
    {
        var (page, ctx, _, _, mod) = OpenLamps<LampConfig>();
        try
        {
            _focusFieldId = Row("first.ownLook");
            LampFrame(page, ctx);
            _lastFocusedWidgetId = null;
            _press = Head("first");
            LampFrame(page, ctx);
            _focusFieldId = null;
            LampFrame(page, ctx);
            Assert.Equal("section:" + LampMod + "/first", ctx.Nav.Remembered(ShellSection.Settings, "owner:" + LampMod));
            Assert.Equal(Head("first"), _lastFocusedWidgetId);
        }
        finally { CloseLamps(mod); }
    }

    [Fact]
    public void Jumping_into_a_closed_section_reveals_the_target_even_with_saved_scroll()
    {
        var (page, ctx, _, _, mod) = OpenLamps<LampConfig>();
        try
        {
            _bodyWindowH = 100;
            LampFrame(page, ctx);
            ctx.Nav.Focused("field:" + LampMod + "/second.ownLook");
            ctx.Nav.Close();
            LampFrame(page, ctx);
            page.Hidden();
            ctx.Nav.Open(ShellSection.Settings);
            Frames(page, ctx, 7);
            Assert.True(_bodyScrollY > 100, $"scroll stayed at {_bodyScrollY}");
            Assert.Equal(LampMod + "/second.ownLook", page.Inspected);
        }
        finally { CloseLamps(mod); }
    }

    [Fact]
    public void A_server_lock_temporarily_overrides_a_draft_for_display_without_changing_the_file()
    {
        var (page, ctx, config, source, mod) = OpenLamps<DraftConfig>();
        try
        {
            var before = File.ReadAllText(config.FilePath);
            var mode = source.Owner().Fields[0];
            LampFrame(page, ctx); // enter the form before starting a gesture in it
            page.Editor.Change(page.Target, LampMod, mode, "custom", true, ctx.NowMs);
            using var state = System.Text.Json.JsonDocument.Parse("""{"mode":"plain"}""");
            config.ApplyServerValues(state.RootElement, all: true);
            Assert.Equal("plain", page.Editor.Shown(LampMod, source.Owner().Fields[0]));
            LampFrame(page, ctx);
            Assert.True(Greyed("custom"));
            Assert.Equal("plain", page.Editor.Shown(LampMod, source.Owner().Fields[0]));
            config.ClearServerValues();
            Assert.Equal("custom", page.Editor.Shown(LampMod, source.Owner().Fields[0]));
            page.Editor.Cancel(page.Target, LampMod, mode.Key);
            Assert.Equal(before, File.ReadAllText(config.FilePath));
        }
        finally { CloseLamps(mod); }
    }

    [Fact]
    public void A_setting_that_is_not_used_is_greyed_out_with_its_line_and_follows_the_value_shown()
    {
        var (page, ctx, config, source, mod) = OpenLamps<LampConfig>();
        LampFrame(page, ctx);
        Assert.True(Greyed("first.high"));      // drawn as a locked row: it can have the focus, never change
        Assert.False(Changeable("first.high"));
        Assert.True(Greyed("first.higher"));    // what it needs is not used itself
        Assert.False(Greyed("first.glow") || Changeable("first.glow"));  // hidden by default
        var owner = source.Owner();
        var high = page.Dressed(owner, owner.Fields.Single(f => f.Key == LampMod + "/first.high"), out _);
        Assert.Equal(("Only with Motion: Fountain / Cascade", true), (high.Locked, high.Unused));
        Assert.True(Changeable("first.ownLook"));
        // Reset still takes it and its Modified mark is its own
        Assert.All(source.Owner().Fields, f => Assert.True(f.Editable));

        // the value held by a gesture counts before it is saved
        var look = source.Owner().Fields.Single(f => f.Key == LampMod + "/first.ownLook");
        page.Editor.Change(new SettingsOwners.Target(), LampMod, look, true, true, ctx.NowMs);
        LampFrame(page, ctx);
        Assert.True(Changeable("first.glow"));
        page.Editor.Cancel(new SettingsOwners.Target(), LampMod, look.Key);
        LampFrame(page, ctx);
        Assert.False(Changeable("first.glow"));

        // a saved one, from anywhere
        config.Set("first.motion", "Cascade");
        LampFrame(page, ctx);
        Assert.True(Changeable("first.high"));
        Assert.True(Greyed("first.higher"));
        config.Set("first.high", true);
        LampFrame(page, ctx);
        Assert.True(Changeable("first.higher"));
        CloseLamps(mod);
    }

    [Fact]
    public void The_line_names_what_is_missing_first_in_the_forms_words()
    {
        var by = new SettingField { Key = "a/m", Label = "Bewegung", Kind = SettingControl.Choice, Choices = [new("Still", "Ruhe"), new("Fountain", "Quelle"), new("Cascade", "Fall")] };
        Assert.Equal("Only with Bewegung: Quelle / Fall", SettingsText.Needs(by, new ConfigCondition("m", [LampMotion.Fountain, LampMotion.Cascade], false)));
        Assert.Equal("Only with Bewegung: Ruhe / Quelle / Fall",
            SettingsText.Needs(by, new ConfigCondition("m", [LampMotion.Still, LampMotion.Fountain, LampMotion.Cascade], false)));
        Assert.Equal("Only with Glow: On", SettingsText.Needs(null, new ConfigCondition("a.glow", [true], false)));
        var slider = new SettingField { Key = "a/s", Label = "Size", Kind = SettingControl.Slider, Digits = 1, Unit = " m" };
        Assert.Equal("Only with Size: 0.5 m", SettingsText.Needs(slider, new ConfigCondition("s", [0.5f], false)));
    }

    [Fact]
    public void A_search_finds_a_setting_that_is_left_out_and_shows_it_greyed_out()
    {
        var (page, ctx, _, _, mod) = OpenLamps<LampConfig>();
        LampFrame(page, ctx);
        page.FormTerm = "glow";
        LampFrame(page, ctx);
        Assert.True(Greyed("first.glow"));
        Assert.True(Greyed("second.glow"));  // in a closed section too
        Assert.DoesNotContain(_selectables, l => l.StartsWith("##section:", StringComparison.Ordinal));
        page.FormTerm = "";
        LampFrame(page, ctx);
        Assert.False(Greyed("first.glow") || Greyed("second.glow"));
        Assert.False(Changeable("second.motion") || Changeable("second.ownLook"));  // closed as before
        CloseLamps(mod);
    }

    [Fact]
    public void A_section_opens_and_closes_by_its_caption_and_stays_so_until_the_session_ends()
    {
        var (page, ctx, _, _, mod) = OpenLamps<LampConfig>();
        LampFrame(page, ctx);
        Assert.Contains(Head("first"), _selectables);
        Assert.Contains(Head("second"), _selectables);
        Assert.True(Changeable("first.ownLook"));
        Assert.False(Changeable("second.ownLook"));

        _press = Head("second");
        LampFrame(page, ctx);
        LampFrame(page, ctx);
        Assert.True(Changeable("second.ownLook"));
        Assert.Equal("section:" + LampMod + "/second", ctx.Nav.Remembered(ShellSection.Settings, "owner:" + LampMod));

        _press = Head("first");
        LampFrame(page, ctx);
        LampFrame(page, ctx);
        Assert.False(Changeable("first.ownLook"));

        // the form left and opened again
        ctx.PopToRoot();
        LampFrame(page, ctx);
        Assert.True(page.Open("owner:" + LampMod, ctx));
        LampFrame(page, ctx);
        LampFrame(page, ctx);
        Assert.False(Changeable("first.ownLook"));
        Assert.True(Changeable("second.ownLook"));

        page.ResetSession();
        LampFrame(page, ctx);
        LampFrame(page, ctx);
        Assert.True(Changeable("first.ownLook"));
        Assert.False(Changeable("second.ownLook"));
        CloseLamps(mod);
    }

    [Fact]
    public void A_form_with_one_section_has_no_caption_to_press_and_shows_it_open()
    {
        var (page, ctx, _, _, mod) = OpenLamps<OneLampConfig>();
        LampFrame(page, ctx);
        Assert.DoesNotContain(_selectables, l => l.StartsWith("##section:", StringComparison.Ordinal));
        Assert.True(Changeable("only.ownLook"));
        CloseLamps(mod);
    }

    [Fact]
    public void A_jump_to_a_setting_opens_its_section_and_a_caption_can_have_the_focus()
    {
        var (page, ctx, _, _, mod) = OpenLamps<LampConfig>();
        LampFrame(page, ctx);
        _press = Head("first");
        LampFrame(page, ctx);

        // both closed: the page's first control is the first caption
        ctx.Nav.Focused("section:" + LampMod + "/gone");
        ctx.Nav.Close();
        LampFrame(page, ctx);
        page.Hidden();
        ctx.Nav.Open(ShellSection.Settings);
        _lastFocusedWidgetId = null;
        LampFrame(page, ctx);
        LampFrame(page, ctx);
        Assert.Equal(Head("first"), _lastFocusedWidgetId);

        // the menu opened again on a setting in the closed one
        ctx.Nav.Focused("field:" + LampMod + "/second.ownLook");
        ctx.Nav.Close();
        LampFrame(page, ctx);
        page.Hidden();
        ctx.Nav.Open(ShellSection.Settings);
        LampFrame(page, ctx);
        LampFrame(page, ctx);
        Assert.True(Changeable("second.ownLook"));
        Assert.False(Changeable("first.ownLook"));
        CloseLamps(mod);
    }

    [Fact]
    public void The_inspector_keeps_explaining_a_setting_whose_section_closed_and_the_search_box_remembers_the_caption()
    {
        var (page, ctx, _, _, mod) = OpenLamps<LampConfig>();
        LampFrame(page, ctx);
        Assert.Equal(LampMod + "/first.motion", page.Inspected);
        _press = Head("first");
        LampFrame(page, ctx);
        LampFrame(page, ctx);
        Assert.Equal(LampMod + "/first.motion", page.Inspected);
        _searchFocused = true;
        LampFrame(page, ctx);
        Assert.Equal("section:" + LampMod + "/first", ctx.Nav.Remembered(ShellSection.Settings, "owner:" + LampMod));
        CloseLamps(mod);
    }

    [Fact]
    public void A_closed_section_says_what_is_off_its_default_refused_or_waiting_for_a_restart()
    {
        var plain = new SettingField { Key = "a", Label = "A", Kind = SettingControl.Toggle, Value = false, Default = false };
        var changed = plain with { Value = true };
        var restart = changed with { RequiresRestart = true, Active = false };
        var error = plain with { Error = "no" };
        Assert.Null(PageSettings.SectionMark([plain, plain], 0, 2));
        Assert.Equal("Modified", PageSettings.SectionMark([plain, changed], 0, 2));
        Assert.Null(PageSettings.SectionMark([plain, changed], 0, 1));  // its own fields only
        Assert.Equal("Modified", PageSettings.SectionMark([changed with { Locked = "needs", Unused = true }], 0, 1));
        Assert.Null(PageSettings.SectionMark([changed with { Locked = "Set by the server" }], 0, 1));
        Assert.Equal("Needs restart", PageSettings.SectionMark([changed, restart], 0, 2));
        Assert.Equal("Invalid value", PageSettings.SectionMark([changed, error], 0, 2));
        Assert.Equal("Invalid value · Needs restart", PageSettings.SectionMark([restart, error], 0, 2));
    }

    [Fact]
    public void Only_the_marked_sections_close_with_the_switch_off()
    {
        PageSettings.EverySectionCloses = false;
        try
        {
            var (page, ctx, _, _, mod) = OpenLamps<LampConfig>();
            LampFrame(page, ctx);
            Assert.DoesNotContain(Head("first"), _selectables);
            Assert.Contains(Head("second"), _selectables);
            CloseLamps(mod);
        }
        finally { PageSettings.EverySectionCloses = true; }
    }
}
