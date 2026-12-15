// SPDX-License-Identifier: MIT
// "Copy path" in a mod's installation details (kiln#305, PR #312), drawn through a fake kiln.ui: which row has the action,
// the text given to the clipboard, both ways to the details, the words after a copy and after a refused one, and the languages.
// The same drawing shows the line to the mod's own page (kiln#298, PR #313): its words whole, also a long site's, and the
// language changed while it is open.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln.FakeUi;
using Kiln.PageModsTests;
using Xunit;

#pragma warning disable KILNX033 // the redesign's own experimental surface

namespace Kiln.PageModsCopyPathTests;

[Collection(UiSerial.Name)]
public sealed unsafe class PageModsCopyPathTests : IDisposable
{
    private const string CopyId = "##kiln.mods.copypath", ToggleId = "##kiln.mods.details", PrimaryId = "###kiln.mods.primary",
        HomepageId = "##kiln.mods.homepage";

    // what was drawn this frame, in order: "row:<key>=<value>", "copy", "text:<words>", "button:<words><id>"
    private static readonly List<string> Drawn = [];
    private static readonly List<(string Text, float X, UiToken? Ink)> Words = [];
    private static readonly Stack<UiToken?> Inks = new();
    private static string? _click;
    private static float _width = 600, _itemY, _itemW, _itemH, _homepageH;
    private static bool _focusCopy, _lastWasCopy;

    private readonly IKilnBackend _previous = Backend.Current;
    private readonly WidgetsNative.Table* _widgets;
    private readonly ThemeNative.Table* _theme;
    private readonly UiDraw _ui = new();
    private readonly List<string> _copied = [];
    private bool _clipboard = true;
    private long _now = 10_000;

    public PageModsCopyPathTests()
    {
        FakeUiTable.Install();
        FakeUiTable.CustomCursor = c => c with { AvailWidth = _width, WindowY = 0, WindowHeight = 400 };
        FakeUiTable.Table->Base.SelectableEx = &Selectable;
        FakeUiTable.Table->Base.GetItem = &GetItem;
        _widgets = Zeroed<WidgetsNative.Table>();
        _widgets->Button = &Button;
        _widgets->ValueRow = &ValueRow;
        _widgets->PanelBegin = &PanelBegin;
        FakeUiTable.Other[WidgetsNative.Service] = (nint)_widgets;
        _theme = Zeroed<ThemeNative.Table>();
        _theme->GetTokens = &NoTokens;
        _theme->PushTokens = &PushTokens;
        _theme->Pop = &Pop;
        _theme->Text = &DrawText;
        _theme->TextSize = &TextSize;
        _theme->GetArt = &NoArt;
        _theme->GetArtPath = &NoArtPath;
        FakeUiTable.Other[ThemeNative.Service] = (nint)_theme;
        Backend.Current = new FakeUiTable.Backend();
        Reset();
        (_click, _width, _itemY, _focusCopy, _lastWasCopy) = (null, 600, 0, false, false);
        _ui.Frame.Number = 100;
        _ui.Frame.Width = 1920;
        _ui.Frame.Height = 1080;
    }

    public void Dispose()
    {
        FakeUiTable.CustomCursor = null;
        KilnShell.ResetForTests();
        Backend.Current = _previous;
        Reset();
        FakeUiTable.Free();
        NativeMemory.Free(_widgets);
        NativeMemory.Free(_theme);
    }

    private static void Reset()
    {
        UiNative.ResetForTests();
        ThemeNative.ResetForTests();
        WidgetsNative.ResetForTests();
        KilnShell.ResetForTests();
        KilnText.ResetForTests();
        Drawn.Clear();
        Words.Clear();
        Inks.Clear();
    }

    // a service table whose every slot does nothing and answers 0
    private static T* Zeroed<T>() where T : unmanaged
    {
        var t = (byte*)NativeMemory.AllocZeroed((nuint)sizeof(T));
        *(ServiceHeader*)t = new ServiceHeader { Size = (uint)sizeof(T), Version = 1 };
        var slots = (nint*)(t + sizeof(ServiceHeader));
        for (var i = 0; i < (sizeof(T) - sizeof(ServiceHeader)) / sizeof(nint); i++)
            slots[i] = (nint)(delegate* unmanaged[Cdecl]<nint>)&Nothing;
        return (T*)t;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nint Nothing() => 0;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte PanelBegin(NativeStr id, uint style, float w, float h) => 1;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int NoTokens(ThemeNative.Tokens* t) => 1;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int NoArt(uint art, ThemeNative.Art* a) => 1;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int NoArtPath(NativeStr path, ThemeNative.Art* a) => 1;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int PushTokens(ThemeNative.Override* o)
    {
        UiToken? ink = null;
        var types = (ThemeNative.TypeToken*)o->Type;
        for (var i = 0; i < ThemeNative.TypeStyles && ink is null; i++)
            if ((o->TypeMask & (1u << i)) != 0) ink = (UiToken)types[i].Color;
        Inks.Push(ink);
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Pop() => Inks.TryPop(out _);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int DrawText(uint style, float x, float y, NativeStr text, float size, uint flags, uint layer)
    {
        var words = text.ToString();
        Drawn.Add("text:" + words);
        Words.Add((words, x, Inks.TryPeek(out var ink) ? ink : null));
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void TextSize(uint style, NativeStr text, float size, float* w, float* h) => (*w, *h) = (8 * text.ToString().Length, 16);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint ValueRow(NativeStr key, NativeStr value, uint flags)
    {
        Drawn.Add($"row:{key}={value}");
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint Button(NativeStr id, NativeStr label, uint kind, float width, uint flags, NativeStr error)
    {
        Drawn.Add("button:" + id);
        if (_click is null || !id.ToString().EndsWith(_click, StringComparison.Ordinal)) return 0;
        _click = null;
        return WidgetsNative.Clicked;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte Selectable(NativeStr label, byte selected, uint flags, float w, float h)
    {
        var id = label.ToString();
        _lastWasCopy = id == CopyId;
        (_itemW, _itemH) = (w, h);
        if (_lastWasCopy) Drawn.Add("copy");
        if (id == HomepageId)
        {
            Drawn.Add("homepage");
            _homepageH = h;
        }
        if (_click != id) return 0;
        _click = null;
        return 1;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void GetItem(UiNative.Item* it)
    {
        var size = it->Size;
        *it = new UiNative.Item { Size = size, MinY = _itemY, MaxX = _itemW, MaxY = _itemY + _itemH, Visible = 1, Focused = _lastWasCopy && _focusCopy ? (byte)1 : (byte)0 };
    }

    private (PageMods Page, ShellPageContext Ctx) Open(params CatalogMod[] mods)
    {
        var snap = Fixture.Snap(mods);
        var page = new PageMods
        {
            Source = () => snap, MenuSource = () => [], RestartSource = () => [], HasSettings = _ => false, AboutCache = new ModAboutCache(),
            CopyText = t => { _copied.Add(t); return _clipboard; },
            NowMs = () => _now,
        };
        var nav = new ShellNav();
        nav.Open(ShellSection.Mods);
        return (page, new ShellPageContext(nav) { Content = new PageRect(0, 0, 1400, 800), Scale = 1 });
    }

    private void Frame(PageMods page, ShellPageContext ctx, string? click = null)
    {
        Drawn.Clear();
        Words.Clear();
        _click = click;
        _ui.Frame.Number++;
        ctx.BeginFrame(ctx.Nav.TakeEntry());
        page.Draw(_ui, ctx);
        ctx.Nav.EndFrame();
        Assert.Null(_click);  // what the test pressed was there
    }

    // the words on the copy action's line, with their ink
    private static (string Text, float X, UiToken? Ink) CopyWords()
    {
        var at = Drawn.IndexOf("copy");
        Assert.True(at >= 0, "no Copy path action was drawn");
        var words = Drawn[at + 1];
        return Words.Last(w => "text:" + w.Text == words);
    }

    private static int Actions => Drawn.Count(x => x == "copy");

    private static CatalogMod Mod(string id, string? folder, string engine = "chain") => Fixture.Mod(engine, id, "Mod " + id, folder: folder);

    /// <summary>The whole path as the catalog has it goes to the clipboard, once per press, from the details the main action
    /// opens: one that fits on its row and one the pane wraps, with spaces, Unicode, its separators and a DLL's file name.</summary>
    [Theory]
    [InlineData(@"C:\g\m")]
    [InlineData(@"D:\Spiele & Mods\Enshrouded — Прохождение\кiln 模组\mods\a very long folder name  with two spaces\еще одна папка\CarryOn.Module.v2.dll")]
    [InlineData("/home/player/.local/share/Steam/steamapps/common/Enshrouded/kiln/mods/a-mod-with-a-long-folder-name-that-wraps/")]
    public void The_whole_path_is_copied_once_and_the_details_stay_open(string folder)
    {
        var (page, ctx) = Open(Mod("one", folder), Mod("two", @"C:\other"));
        Frame(page, ctx);
        Assert.Equal(0, Actions);
        Frame(page, ctx, PrimaryId);  // View installation
        Frame(page, ctx);
        Assert.Equal(1, Actions);
        Assert.Equal("Copy path", CopyWords().Text);
        Assert.Empty(_copied);

        Frame(page, ctx, CopyId);
        Assert.Equal([folder], _copied);
        Frame(page, ctx);
        Assert.Equal("Copied", CopyWords().Text);
        Assert.Equal([folder], _copied);
        Assert.Equal("one", page.Library.Selected!.Mod.Id);
        Assert.Equal("", ctx.Route);
        _now += PageMods.CopiedMs;
        Frame(page, ctx);
        Assert.Equal("Copy path", CopyWords().Text);
    }

    /// <summary>The same action under the quiet "Show the folder and ids" line, where the main button does something else.</summary>
    [Fact]
    public void The_quiet_details_line_shows_the_same_action()
    {
        var (page, ctx) = Open(Mod("altars", "/mods/altars", "kiln"));
        page.MenuSource = () => [new GameMenuRow(1, MenuLocation.PauseMenu, "Open ledger", "Mod altars", true, false)];
        Frame(page, ctx);
        Frame(page, ctx, ToggleId);
        Frame(page, ctx, CopyId);
        Assert.Equal(["/mods/altars"], _copied);
        Frame(page, ctx, ToggleId);
        Frame(page, ctx);
        Assert.Equal(0, Actions);
    }

    /// <summary>The folder's row is the model's, not the row whose text looks like it: a plugin that is named by its file can
    /// have an id that reads the same.</summary>
    [Fact]
    public void Only_the_folders_row_has_the_action()
    {
        var (page, ctx) = Open(Mod("dinput8.dll", "dinput8.dll"));
        Frame(page, ctx);
        Frame(page, ctx, PrimaryId);
        Frame(page, ctx);
        Assert.Equal(1, Actions);
        Assert.Equal("row:Folder=dinput8.dll", Drawn[Drawn.IndexOf("copy") - 1]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void A_mod_without_a_known_place_has_no_action(string? folder)
    {
        var (page, ctx) = Open(Mod("none", folder));
        Frame(page, ctx);
        Frame(page, ctx, PrimaryId);
        Frame(page, ctx);
        Assert.Contains("row:Mod id=none", Drawn);
        Assert.Equal(0, Actions);
    }

    /// <summary>A refused copy says so in the warning ink, also right after one that worked; the next press tries again.</summary>
    [Fact]
    public void A_refused_copy_says_so_and_the_next_press_tries_again()
    {
        var (page, ctx) = Open(Mod("one", "/mods/one"));
        Frame(page, ctx);
        Frame(page, ctx, PrimaryId);
        Frame(page, ctx, CopyId);
        _clipboard = false;
        Frame(page, ctx, CopyId);
        _focusCopy = true;
        Frame(page, ctx);
        var refused = CopyWords();
        Assert.Equal(("Could not copy", UiToken.Bad), (refused.Text, refused.Ink));
        _clipboard = true;
        Frame(page, ctx, CopyId);
        Frame(page, ctx);
        Assert.Equal("Copied", CopyWords().Text);
        Assert.Equal(3, _copied.Count);
    }

    /// <summary>The words belong to the copy just made: another mod, closed details or a closed page forget them, so coming
    /// straight back never says "Copied" for a copy the player did not just make there.</summary>
    [Theory]
    [InlineData("mod")]
    [InlineData("details")]
    [InlineData("page")]
    public void Leaving_the_copied_row_forgets_its_words(string how)
    {
        var (page, ctx) = Open(Mod("one", "/mods/one"), Mod("two", "/mods/two"));
        Frame(page, ctx);
        Frame(page, ctx, PrimaryId);
        Frame(page, ctx, CopyId);
        Frame(page, ctx);
        Assert.Equal("Copied", CopyWords().Text);
        _now += 100;
        switch (how)
        {
            case "mod":
                page.Library.SelectIndex(1);
                Frame(page, ctx);
                page.Library.SelectIndex(0);
                break;
            case "details":
                Frame(page, ctx, PrimaryId);
                Frame(page, ctx, PrimaryId);
                break;
            case "page":
                ctx.Nav.Close();
                page.Hidden();
                ctx.Nav.Open(ShellSection.Mods);
                break;
        }
        Frame(page, ctx);
        Assert.Equal("Copy path", CopyWords().Text);
    }

    /// <summary>In a narrow pane with large text the words start inside the line, never left of it over the pane's edge.</summary>
    [Fact]
    public void Words_wider_than_the_pane_stay_inside_it()
    {
        _width = 60;
        var (page, ctx) = Open(Mod("one", "/mods/one"));
        Frame(page, ctx);
        Frame(page, ctx, PrimaryId);
        _clipboard = false;
        Frame(page, ctx, CopyId);
        Frame(page, ctx);
        Assert.True(CopyWords().X >= 0, $"the words start at {CopyWords().X}");
    }

    /// <summary>The details open under the description: an action below the pane's edge comes into view then, or the arrows
    /// and the pad would never find it. Later the player scrolls as they like, and one already in view moves nothing.</summary>
    [Theory]
    [InlineData(700, true)]
    [InlineData(100, false)]
    public void Opening_the_details_brings_the_action_into_view_once(float y, bool hidden)
    {
        var scrolls = new List<float>();
        FakeUiTable.OnScrollHereY = scrolls.Add;
        _itemY = y;
        var (page, ctx) = Open(Mod("one", "/mods/one"));
        Frame(page, ctx);
        Frame(page, ctx, PrimaryId);
        Assert.Empty(scrolls);
        Frame(page, ctx);
        Assert.Equal(hidden ? [1f] : [], scrolls);
        for (var i = 0; i < 5; i++) Frame(page, ctx);
        scrolls.Clear();
        for (var i = 0; i < 5; i++) Frame(page, ctx);
        Assert.Empty(scrolls);
    }

    /// <summary>The main action keeps its id when its words change (View / Hide installation): with another one the keyboard's
    /// and the pad's focus would be lost at each press, far from the action it just showed.</summary>
    [Fact]
    public void The_main_action_keeps_its_id_when_its_words_change()
    {
        var (page, ctx) = Open(Mod("one", "/mods/one"));
        Frame(page, ctx);
        Assert.Contains("button:View installation" + PrimaryId, Drawn);
        Frame(page, ctx, PrimaryId);
        Frame(page, ctx);
        Assert.Contains("button:Hide installation" + PrimaryId, Drawn);
    }

    // a mod whose manifest names `url` as its page, read into the page's cache
    private CatalogMod ModWithPage(PageMods page, string root, string url)
    {
        File.WriteAllText(Path.Combine(root, "kiln.mod.json"), $$"""{"id": "pins", "url": "{{url}}"}""");
        var mod = Mod("pins", root, "kiln");
        page.AboutCache.RefreshForCommand([mod], "pins").GetAwaiter().GetResult();
        Assert.Equal(url, page.AboutCache.Get(mod)!.Url);
        return mod;
    }

    // the lines drawn on the homepage line, as many as hold `label` without its spaces
    private static List<string> HomepageWords(string label)
    {
        var at = Drawn.IndexOf("homepage");
        Assert.True(at >= 0, "no homepage line was drawn");
        var lines = new List<string>();
        for (var i = at + 1; i < Drawn.Count && Drawn[i].StartsWith("text:", StringComparison.Ordinal) && lines.Sum(l => l.Replace(" ", "").Length) < label.Replace(" ", "").Length; i++)
            lines.Add(Drawn[i]["text:".Length..]);
        return lines;
    }

    /// <summary>The line names the site the browser would open, so a long name goes on over lines: cut short, the part that
    /// says whose site it is (its end) would be missing. Each line fits the pane and the pressed area holds them all.</summary>
    [Theory]
    [InlineData(600)]
    [InlineData(200)]
    public void The_homepage_line_names_a_long_site_whole(float width)
    {
        _width = width;
        var host = string.Join('.', Enumerable.Repeat("www-nexusmods-com-enshrouded-mods-of-a-very-long-name", 3)) + ".example.org";
        var root = Directory.CreateTempSubdirectory("kiln-homepage-line-").FullName;
        try
        {
            var (page, ctx) = Open();
            var mod = ModWithPage(page, root, "https://" + host + "/mod");
            page.Source = () => Fixture.Snap(mod);
            var opened = new List<string>();
            page.OpenUrl = u => { opened.Add(u); return true; };
            Frame(page, ctx);
            Frame(page, ctx);
            var lines = HomepageWords("Open " + host);
            Assert.Equal("Open" + host, string.Concat(lines).Replace(" ", ""));
            Assert.All(lines, l => Assert.True(8 * l.Length <= width - 8 + 1.5f, l));
            Assert.True(lines.Count > 1 && _homepageH >= 16 * lines.Count, $"{lines.Count} lines in {_homepageH}");
            Frame(page, ctx, HomepageId);
            Assert.Equal(["https://" + host + "/mod"], opened);
        }
        finally { Directory.Delete(root, true); }
    }

    /// <summary>The language changed while the mod's details are open: the line says it in the new one at once.</summary>
    [Fact]
    public void The_homepage_line_follows_the_language()
    {
        var root = Directory.CreateTempSubdirectory("kiln-homepage-line-").FullName;
        try
        {
            KilnText.Directory = Locales();
            var (page, ctx) = Open();
            var mod = ModWithPage(page, root, "https://www.nexusmods.com/enshrouded/mods/220");
            page.Source = () => Fixture.Snap(mod);
            Frame(page, ctx);
            Assert.Equal(["View on Nexus Mods"], HomepageWords("View on Nexus Mods"));
            foreach (var language in new[] { "de", "ja", "en" })
            {
                KilnText.Configure(language);
                var words = ModLocale.ParseText(File.ReadAllText(Path.Combine(Locales(), language + ".json")), _ => { })!["modspage.detail.homepage_nexus"];
                Assert.Equal(language == "en", words == "View on Nexus Mods");
                Frame(page, ctx);
                Assert.Equal(words, string.Join(' ', HomepageWords(words)));
            }
        }
        finally { Directory.Delete(root, true); }
    }

    private static string Locales()
    {
        var root = Path.GetDirectoryName(Source())!;
        while (!File.Exists(Path.Combine(root, "VERSION"))) root = Path.GetDirectoryName(root)!;
        return Path.Combine(root, "runtime", "locales");
    }

    [Fact]
    public void Every_shipped_language_has_the_words()
    {
        var files = Directory.GetFiles(Locales(), "*.json");
        Assert.True(files.Length >= 11);
        foreach (var file in files)
        {
            var table = ModLocale.ParseText(File.ReadAllText(file), _ => { });
            foreach (var key in new[] { "copy_path", "path_copied", "path_not_copied" })
                Assert.True(table.ContainsKey("modspage.detail." + key), $"{Path.GetFileName(file)} is missing '{key}'");
        }
    }

    private static string Source([CallerFilePath] string path = "") => path;
}
