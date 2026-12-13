// SPDX-License-Identifier: MIT
// The toast at the first main menu when mods did not start (ModStartNotice): its words (the count, at most three names, where to
// look), and when it is armed.
using System.Reflection;
using Xunit;

namespace Kiln.ModStartNoticeTests;

public sealed class ModStartNoticeTests : IDisposable
{
    private const string Where = "See Mods in the Kiln menu, or the launcher's Play page.";

    public ModStartNoticeTests()
    {
        KilnText.ResetForTests();
        KilnText.Directory = Path.Combine(Root(), "runtime", "locales");
        KilnText.Configure("en");
    }

    public void Dispose() => KilnText.ResetForTests();

    [Fact]
    public void Template_warning_names_creators_without_calling_them_failed_mods()
    {
        const string report = """{"base":{"templateAdvisory":{"count":85,"packages":["wilds","beasts","bear","extra"]}}}""";
        var text = ModStartNotice.TemplateWarning(report);
        Assert.NotNull(text);
        Assert.Contains("85", text);
        Assert.Contains("wilds, beasts, bear and 1 more", text);
        Assert.Contains("before loading", text);
        Assert.DoesNotContain("did not start", text);
    }

    [Theory]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("{")]
    [InlineData("""{"base":{"writer":"kiln-eml"}}""")]
    [InlineData("""{"base":{"templateAdvisory":{"count":-1,"packages":["wilds"]}}}""")]
    [InlineData("""{"base":{"templateAdvisory":{"count":85,"packages":["bad\nname"]}}}""")]
    public void Absent_or_malformed_template_warnings_are_ignored(string report) =>
        Assert.Null(ModStartNotice.TemplateWarning(report));

    private static string Root([System.Runtime.CompilerServices.CallerFilePath] string source = "")
    {
        var d = Path.GetDirectoryName(source);
        while (d is not null && !File.Exists(Path.Combine(d, "VERSION"))) d = Path.GetDirectoryName(d);
        return d ?? throw new InvalidOperationException("no repository above " + source);
    }

    [Theory]
    [InlineData("en", "A, B, C and 2 more")]
    [InlineData("de", "A, B, C und 2 weitere")]
    [InlineData("es", "A, B, C y 2 más")]
    [InlineData("fr", "A, B, C et 2 de plus")]
    [InlineData("it", "A, B, C e altre 2")]
    [InlineData("ja", "A, B, C、ほか 2 個")]
    [InlineData("ko", "A, B, C 외 2개")]
    [InlineData("pl", "A, B, C i jeszcze 2")]
    [InlineData("pt-BR", "A, B, C e mais 2")]
    [InlineData("ru", "A, B, C и ещё 2")]
    [InlineData("zh-CN", "A, B, C，另有 2 个")]
    public void Every_locale_has_the_split_text_without_english_or_key_fallback(string language, string fiveNames)
    {
        var table = ModLocale.ParseText(File.ReadAllText(Path.Combine(KilnText.Directory, language + ".json")), _ => { });
        Assert.NotNull(table);
        Assert.True(table.ContainsKey("modstart.names_more.other"), language + " lacks modstart.names_more.other");
        KilnText.Configure(language);
        var warning = ModStartNotice.TemplateWarning("""{"base":{"templateAdvisory":{"count":72,"packages":["A","B","C","D","E"]}}}""");
        Assert.Equal(ModLocale.Fill(table["modstart.template_risk"], [new Dictionary<string, object?> { ["count"] = 72 }]) +
            "\n" + fiveNames + "\n" + table["modstart.template_action"], warning);
        foreach (var count in new[] { 1, 3, 5 })
        {
            var lines = ModStartNotice.Text(new[] { "A", "B", "C", "D", "E" }.Take(count).ToArray())!.Split('\n');
            var form = KilnText.PluralForm(language, count);
            var title = table.GetValueOrDefault("modstart.title." + form) ?? table["modstart.title.other"];
            Assert.Equal(ModLocale.Fill(title, [new Dictionary<string, object?> { ["count"] = count }]), lines[0]);
            Assert.Equal(count == 5 ? fiveNames : string.Join(", ", new[] { "A", "B", "C" }.Take(count)), lines[1]);
            Assert.Equal(table["modstart.where"], lines[2]);
            Assert.Equal(3, lines.Length);
            Assert.DoesNotContain("modstart.", string.Join('\n', lines));
        }
    }

    [Fact]
    public void One_toast_says_how_many_and_where_to_look()
    {
        Assert.Null(ModStartNotice.Text([]));
        Assert.Equal("Kiln: 1 mod did not start.\nHollow Halls Progression\n" + Where, ModStartNotice.Text(["Hollow Halls Progression"]));
    }

    /// <summary>(notice-dup, 32.11: the player asked, the owner OK'd) at most three names, then "and N more"; the whole
    /// list stays on the Mods page.</summary>
    [Fact]
    public void The_toast_names_at_most_three_mods_then_how_many_more()
    {
        Assert.Equal("Kiln: 3 mods did not start.\nHollow Halls Progression, Find, Unlock Map Markers\n" + Where,
            ModStartNotice.Text(["Hollow Halls Progression", "Find", "Unlock Map Markers"]));
        Assert.Equal("Kiln: 5 mods did not start.\nHollow Halls Progression, Find, Unlock Map Markers and 2 more\n" + Where,
            ModStartNotice.Text(["Hollow Halls Progression", "Find", "Unlock Map Markers", "Vein Mining", "Auto Loot"]));
        Assert.Equal("Kiln: 4 mods did not start.\nA, B, C and 1 more\n" + Where, ModStartNotice.Text(["A", "B", "C", "D"]));
    }

    /// <summary>The names are under the title, in the toast's body: kiln.ui.chrome draws the body a size smaller than the
    /// title (window_skin.h kToastBody 18 under kToastTitle 24, the UI_SECONDARY text style); the title is the count.</summary>
    [Fact]
    public void The_names_are_the_toasts_body_a_size_under_its_title()
    {
        var text = ModStartNotice.Text(["Hollow Halls Progression", "Find", "Unlock Map Markers", "Vein Mining", "Auto Loot"])!;
        var (title, body) = UiToastsLook.Split(text);
        Assert.Equal("Kiln: 5 mods did not start.", title);
        Assert.StartsWith("Hollow Halls Progression, Find, Unlock Map Markers and 2 more\n", body);
        var item = new ToastItem(text, ToastKind.Warning, ModStartNotice.Seconds, HudAnchor.BottomRight, DateTime.UtcNow);
        Assert.Equal(title, item.Title);
        Assert.Equal(body, item.Body);
    }

    /// <summary>A row's name, else its id; the rows that need attention, in the Mods page's order.</summary>
    [Fact]
    public void The_names_are_the_rows_that_need_attention()
    {
        CatalogMod Row(string id, string name, ModRunState state, bool missing = false) =>
            new() { Engine = "greeneye", Id = id, Name = name, State = state, Missing = missing };
        var names = ModStartNotice.Names([Row("ok", "Fine", ModRunState.Loaded), Row("find", "Find", ModRunState.Failed),
            Row("hhp", "", ModRunState.Failed), Row("gone", "Gone", ModRunState.Loaded, missing: true)]);
        Assert.Equal(["Find", "hhp", "Gone"], names);
    }

    /// <summary>A client's mods load in the menu and Kiln.Ui may start after the main menu is up: the main menu at Kiln.Ui's
    /// start arms the notice as the arrival there does; a build whose screens Kiln does not read is in the menu too.</summary>
    [Fact]
    public void Armed_at_the_main_menu_whether_kiln_ui_starts_before_or_on_it()
    {
        Assert.True(ModStartNotice.AtStart(true, ScreenKind.MainMenu));
        Assert.False(ModStartNotice.AtStart(true, ScreenKind.Title));
        Assert.True(ModStartNotice.AtStart(false, ScreenKind.None));
        Assert.True(ModStartNotice.Arrives(ScreenKind.Title, ScreenKind.MainMenu));
        Assert.True(ModStartNotice.Arrives(ScreenKind.Loading, ScreenKind.MainMenu));
        Assert.False(ModStartNotice.Arrives(ScreenKind.MainMenu, ScreenKind.MainMenu));
        Assert.False(ModStartNotice.Arrives(ScreenKind.MainMenu, ScreenKind.Loading));
    }

    /// <summary>Kiln.Ui's start (UiEngine.EnsureStarted) calls ModStartNotice.Start right after Ui.Screens.Start, which reads
    /// the screen it starts at. (EnsureStarted itself is not run here: its IL says what it calls.)</summary>
    [Fact]
    public void Kiln_ui_start_checks_the_screen_it_starts_at()
    {
        var ensure = typeof(UiEngine).GetMethod(nameof(UiEngine.EnsureStarted), BindingFlags.Public | BindingFlags.Static)!;
        var il = ensure.GetMethodBody()!.GetILAsByteArray()!;
        var calls = new List<MethodBase>();
        for (var i = 0; i + 4 < il.Length; i++)
        {
            if (il[i] is not (0x28 or 0x6F)) continue;  // call, callvirt
            var token = BitConverter.ToInt32(il, i + 1);
            if ((token >>> 24) is not (0x06 or 0x0A or 0x2B)) continue;
            try { calls.Add(ensure.Module.ResolveMethod(token)!); }
            catch (Exception e) when (e is ArgumentException or BadImageFormatException) { continue; }
            i += 4;
        }
        var screens = calls.FindIndex(m => m.DeclaringType?.FullName == "Kiln.Ui+Screens" && m.Name == "Start");  // Kiln.Ui is also a namespace here
        Assert.True(screens >= 0, "EnsureStarted no longer calls Ui.Screens.Start");
        Assert.True(screens + 1 < calls.Count && calls[screens + 1].DeclaringType == typeof(ModStartNotice) && calls[screens + 1].Name == nameof(ModStartNotice.Start),
            "EnsureStarted does not call ModStartNotice.Start right after Ui.Screens.Start");
    }
}
