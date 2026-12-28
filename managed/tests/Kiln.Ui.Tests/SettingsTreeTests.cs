// SPDX-License-Identifier: MIT
// The Settings page's form: the settings a [ShowWhen] setting controls, drawn under it, and the arrow before its name
// (PageSettingsTree.cs). On the fake widget table of SettingsPageTests.cs and the helpers of SettingsSectionsTests.cs.
using Kiln.FakeUi;
using Xunit;

#pragma warning disable KILNX033 // the redesign's experimental surface

namespace Kiln.SettingsPageTests;

public sealed class TreeSection
{
    public bool Enabled { get; set; }
    [ShowWhen(nameof(Motion))] public bool Early { get; set; }  // declared before what it needs
    public bool Motion { get; set; }
    public bool Between { get; set; }
    [ShowWhen(nameof(Motion))] public bool Spray { get; set; }
    [ShowWhen(nameof(Spray))] public bool Drops { get; set; }
    [ShowWhen(nameof(Drops))] public bool Tiny { get; set; }
    [ShowWhen(nameof(Tiny))] public bool Tinier { get; set; }
    public bool Last { get; set; }
}

public sealed class GreyTreeConfig
{
    public bool Glow { get; set; }
    [ShowWhen(nameof(Glow), Greyed = true)] public bool Seed { get; set; }
    public bool Mist { get; set; }
    [ShowWhen(nameof(Mist), Greyed = true)] public bool Fog { get; set; }
    [ShowWhen(nameof(Mist))] public bool Haze { get; set; }
}

public sealed class GatedConfig
{
    public bool Water { get; set; } = true;
    [ShowWhen(nameof(Water))] public TreeSection Garden { get; set; } = new();
    public TreeSection Harbour { get; set; } = new();
}

public sealed unsafe partial class SettingsRestoreAndHistoryTests
{
    // the rows drawn, "-" for each indent, "v" or ">" for the arrow
    private static string[] Drawn(PageSettings page, string section = "") =>
        page.Rows.Where(r => r.Key.StartsWith(LampMod + "/" + section, StringComparison.Ordinal))
            .Select(r => new string('-', r.Depth) + (r.Arrow is { } down ? down ? "v" : ">" : "") + r.Key[(LampMod.Length + 1 + section.Length)..]).ToArray();

    private static bool Turns(PageSettings page, string path) => page.Rows.Single(r => r.Key == LampMod + "/" + path).Turns;

    // a click on that row's arrow, and the frame after it
    private void Turn(PageSettings page, ShellPageContext ctx, string path)
    {
        var at = page.Rows.Where(r => r.Turns).ToList().FindIndex(r => r.Key == LampMod + "/" + path);
        Assert.True(at >= 0, path + " has no arrow to turn");
        var seen = 0;
        FakeUiTable.OnSpace = (w, _) => _inBodyChild && w == PageSettings.ArrowColumn && seen++ == at;
        LampFrame(page, ctx);
        FakeUiTable.OnSpace = null;
        LampFrame(page, ctx);
    }

    [Fact]
    public void Stable_enum_conditions_do_not_allocate_per_frame()
    {
        var (page, ctx, _, source, mod) = OpenLamps<LampConfig>();
        try
        {
            LampFrame(page, ctx);
            var owner = source.Owner();
            for (var i = 0; i < 20; i++) page.VisibleForTests(owner, ctx);
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 100; i++) page.VisibleForTests(owner, ctx);
            Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        }
        finally { CloseLamps(mod); }
    }

    [Fact]
    public void What_a_setting_controls_opens_under_it_in_the_class_order_and_by_itself()
    {
        var (page, ctx, config, source, mod) = OpenLamps<TreeSection>();
        try
        {
            LampFrame(page, ctx);
            Assert.Equal(["enabled", ">motion", "between", "last"], Drawn(page));
            var before = File.ReadAllText(config.FilePath);
            config.Set("motion", true);
            LampFrame(page, ctx);
            Assert.Equal(["enabled", "vmotion", "-early", "->spray", "between", "last"], Drawn(page));
            config.Set("spray", true);
            config.Set("drops", true);
            config.Set("tiny", true);
            LampFrame(page, ctx);
            // from the third level on no further indent
            Assert.Equal(["enabled", "vmotion", "-early", "-vspray", "--vdrops", "--vtiny", "--tinier", "between", "last"], Drawn(page));
            // what is saved, undone and reset goes by the config's own order
            Assert.Equal(["enabled", "early", "motion", "between", "spray", "drops", "tiny", "tinier", "last"],
                source.Owner().Fields.Select(f => f.Key[(LampMod.Length + 1)..]));
            Assert.Equal(before.Split('\n').Length, File.ReadAllText(config.FilePath).Split('\n').Length);
            config.Set("motion", false);
            LampFrame(page, ctx);
            Assert.Equal(["enabled", ">motion", "between", "last"], Drawn(page));
        }
        finally { CloseLamps(mod); }
    }

    [Fact]
    public void The_arrow_puts_away_what_the_values_use_and_gets_it_back_until_its_setting_changes()
    {
        var (page, ctx, config, _, mod) = OpenLamps<TreeSection>();
        try
        {
            LampFrame(page, ctx);
            var before = File.ReadAllText(config.FilePath);
            Assert.Equal(["enabled", ">motion", "between", "last"], Drawn(page));
            Assert.False(Turns(page, "motion"));  // the picked option uses nothing under it: a hint, no way to open it

            config.Set("motion", true);
            LampFrame(page, ctx);
            Assert.Equal(["enabled", "vmotion", "-early", "->spray", "between", "last"], Drawn(page));
            Assert.True(Turns(page, "motion"));
            Assert.False(Turns(page, "spray"));
            Turn(page, ctx, "motion");
            Assert.Equal(["enabled", ">motion", "between", "last"], Drawn(page));
            Turn(page, ctx, "motion");
            Assert.Equal(["enabled", "vmotion", "-early", "->spray", "between", "last"], Drawn(page));
            Assert.True(Changeable("early"));
            Turn(page, ctx, "motion");
            config.Set("early", true);  // another setting's value does not open it
            LampFrame(page, ctx);
            Assert.Contains(">motion", Drawn(page));

            // kept while the form is left, as a section's choice is
            ctx.PopToRoot();
            LampFrame(page, ctx);
            Assert.True(page.Open("owner:" + LampMod, ctx));
            LampFrame(page, ctx);
            LampFrame(page, ctx);
            Assert.Contains(">motion", Drawn(page));

            config.Set("motion", false);
            LampFrame(page, ctx);
            config.Set("motion", true);
            LampFrame(page, ctx);
            Assert.Contains("vmotion", Drawn(page));
            Turn(page, ctx, "motion");
            page.ResetSession();
            LampFrame(page, ctx);
            LampFrame(page, ctx);
            Assert.Contains("vmotion", Drawn(page));
            config.Set("early", false);
            config.Set("motion", false);
            Assert.Equal(before, File.ReadAllText(config.FilePath));
            Assert.Equal(0, page.Target.Revision);
        }
        finally { CloseLamps(mod); }
    }

    [Fact]
    public void Errors_restarts_and_greyed_rows_show_whatever_the_arrow_says()
    {
        var (page, ctx, config, _, mod) = OpenLamps<TreeSection>();
        try
        {
            config.Set("motion", true);
            string? wrong = null, waits = null;
            var source = new FakeOwnerSource(LampMod, "Lamps", () => ConfigFields.Of([config]).Select(f =>
                f.Key == wrong ? f with { Error = "no" } : f.Key == waits ? f with { RequiresRestart = true, Active = true } : f).ToArray());
            page.SourceOf = _ => source;
            LampFrame(page, ctx);
            Turn(page, ctx, "motion");
            Assert.Equal(["enabled", ">motion", "between", "last"], Drawn(page));
            wrong = LampMod + "/early";
            LampFrame(page, ctx);
            Assert.Equal(["enabled", "vmotion", "-early", "between", "last"], Drawn(page));  // the arrow says what shows
            Turn(page, ctx, "motion");
            Assert.Equal(["enabled", "vmotion", "-early", "->spray", "between", "last"], Drawn(page));
            Turn(page, ctx, "motion");
            wrong = null;
            waits = LampMod + "/drops";  // two levels down, its own setting put away
            LampFrame(page, ctx);
            Assert.Equal(["enabled", "vmotion", "-drops", "between", "last"], Drawn(page).Select(r => r.Replace(">drops", "drops")));
        }
        finally { CloseLamps(mod); }

        var (grey, greyCtx, greyConfig, _, greyMod) = OpenLamps<GreyTreeConfig>();
        try
        {
            LampFrame(grey, greyCtx);
            Assert.Equal(["vglow", "-seed", "vmist", "-fog"], Drawn(grey));
            Assert.False(Turns(grey, "glow"));  // nothing it could put away
            Assert.False(Turns(grey, "mist"));  // haze is not used
            greyConfig.Set("mist", true);
            LampFrame(grey, greyCtx);
            Assert.Equal(["vglow", "-seed", "vmist", "-fog", "-haze"], Drawn(grey));
            Turn(grey, greyCtx, "mist");
            Assert.Equal(["vglow", "-seed", "vmist", "-fog"], Drawn(grey));
            Turn(grey, greyCtx, "mist");
            Assert.Equal(["vglow", "-seed", "vmist", "-fog", "-haze"], Drawn(grey));
        }
        finally { CloseLamps(greyMod); }
    }

    [Fact]
    public void A_sections_condition_moves_nothing_and_its_rows_keep_to_their_own()
    {
        var (page, ctx, config, _, mod) = OpenLamps<GatedConfig>();
        try
        {
            config.Set("garden.motion", true);
            LampFrame(page, ctx);
            Assert.Equal("water", Drawn(page)[0]);  // what it needs is a section: that has a caption of its own
            Assert.Contains(Head("garden"), _selectables);
            Assert.Equal(["enabled", "vmotion", "-early", "->spray", "between", "last"], Drawn(page, "garden."));
            Assert.Equal(["enabled", ">motion", "between", "last"], Drawn(page, "harbour."));
            config.Set("water", false);
            LampFrame(page, ctx);
            Assert.Empty(Drawn(page, "garden."));
            Assert.DoesNotContain(Head("garden"), _selectables);
        }
        finally { CloseLamps(mod); }
    }

    [Fact]
    public void A_setting_whose_controller_is_not_on_the_page_stays_where_it_is()
    {
        var (page, ctx, config, _, mod) = OpenLamps<TreeSection>();
        try
        {
            config.Set("motion", true);
            config.Set("spray", true);
            var source = new FakeOwnerSource(LampMod, "Lamps", () => ConfigFields.Of([config]).Where(f => f.Key != LampMod + "/motion").ToArray());
            page.SourceOf = _ => source;
            LampFrame(page, ctx);
            Assert.Equal(["enabled", "early", "between", "vspray", "->drops", "last"], Drawn(page));
        }
        finally { CloseLamps(mod); }
    }

    [Fact]
    public void A_search_shows_every_match_without_arrows_and_going_to_one_opens_its_arrow()
    {
        var (page, ctx, config, _, mod) = OpenLamps<TreeSection>();
        try
        {
            LampFrame(page, ctx);
            page.FormTerm = "drops";
            LampFrame(page, ctx);
            Assert.Equal(["drops"], Drawn(page));
            Assert.True(Greyed("drops"));
            page.FormTerm = "";
            LampFrame(page, ctx);
            Assert.Equal(["enabled", ">motion", "between", "last"], Drawn(page));

            ctx.Nav.Focused("field:" + LampMod + "/drops");
            ctx.Nav.Close();
            LampFrame(page, ctx);
            page.Hidden();
            ctx.Nav.Open(ShellSection.Settings);
            Frames(page, ctx, 4);
            Assert.Equal(["enabled", "vmotion", "-early", "-vspray", "-->drops", "between", "last"], Drawn(page));
            Assert.Equal(Row("drops"), _lastFocusedWidgetId);

            // one that applies under an arrow the player closed: the arrow is by itself again
            config.Set("motion", true);
            LampFrame(page, ctx);
            Turn(page, ctx, "motion");
            ctx.Nav.Focused("field:" + LampMod + "/early");
            ctx.Nav.Close();
            LampFrame(page, ctx);
            page.Hidden();
            ctx.Nav.Open(ShellSection.Settings);
            Frames(page, ctx, 4);
            Assert.Contains("-early", Drawn(page));
            Assert.True(Changeable("early"));
        }
        finally { CloseLamps(mod); }
    }

    [Fact]
    public void Turning_an_arrow_moves_nothing_over_it_and_the_focus_goes_to_its_setting()
    {
        var (page, ctx, config, _, mod) = OpenLamps<TreeSection>();
        try
        {
            config.Set("motion", true);
            var source = new FakeOwnerSource(LampMod, "Lamps", () => [.. MakeFields(8, "before/"), .. ConfigFields.Of([config]), .. MakeFields(16, "after/")]);
            page.SourceOf = _ => source;
            _bodyScrollY = 200;
            _focusFieldId = Row("last");  // a row under the arrow has the focus
            LampFrame(page, ctx);
            Turn(page, ctx, "motion");
            Frames(page, ctx);
            Assert.Equal(200, _bodyScrollY, 1);
            // the option picked again from elsewhere: now the row with the focus keeps its place
            config.Set("motion", false);
            Frames(page, ctx, 30);
            config.Set("motion", true);
            Frames(page, ctx, 30);
            Assert.Equal(200 + 2 * PageSettings.FieldRow, _bodyScrollY, 1);

            _focusFieldId = Row("early");
            LampFrame(page, ctx);
            _lastFocusedWidgetId = null;
            var scroll = _bodyScrollY;
            Turn(page, ctx, "motion");
            Assert.Equal(Row("motion"), _lastFocusedWidgetId);
            Assert.Equal(LampMod + "/motion", page.Inspected);
            Assert.Equal("field:" + LampMod + "/motion", ctx.Nav.Remembered(ShellSection.Settings, "owner:" + LampMod));
            Frames(page, ctx);
            Assert.Equal(scroll, _bodyScrollY, 1);
        }
        finally { CloseLamps(mod); }
    }

    [Fact]
    public void Frames_without_a_change_make_no_new_list()
    {
        var (page, ctx, config, source, mod) = OpenLamps<TreeSection>();
        try
        {
            config.Set("motion", true);
            LampFrame(page, ctx);
            var owner = source.Owner();
            var first = page.VisibleForTests(owner, ctx);
            for (var i = 0; i < 3; i++) page.VisibleForTests(owner, ctx);
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 50; i++) Assert.Same(first, page.VisibleForTests(owner, ctx));
            Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 50 * 1000);
        }
        finally { CloseLamps(mod); }
    }
}
