// SPDX-License-Identifier: MIT
// The Sort selector of Installed Mods (kiln#309, PR #314) beyond the model's own test (LibraryTests): the order is the same in
// the game (invariant culture) and here, ties go by the mod's id, the selected mod stays through a search and back; and,
// drawn through a fake kiln.ui, its own focus key, the room the search keeps and what every language's words need.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln.FakeUi;
using Kiln.PageModsTests;
using Xunit;

#pragma warning disable KILNX033 // the redesign's own experimental surface

namespace Kiln.PageModsSortTests;

public sealed class SortOrderTests
{
    private static string[] Ids(ModsLibrary lib) => lib.Rows.Select(r => r.Mod.Id).ToArray();

    private static string[] Sorted(ModsSort sort, FakeFacts facts, params CatalogMod[] mods)
    {
        var lib = new ModsLibrary();
        lib.SetSort(sort);
        lib.Update(Fixture.Snap(mods), facts);
        return Ids(lib);
    }

    /// <summary>The game runs .NET without culture data, so letters compare by their code, upper and lower case alike: an
    /// accented letter and another alphabet come after Z. The test host has culture data; the order must not depend on it.</summary>
    [Fact]
    public void Names_order_as_they_do_in_the_game_whatever_the_players_language()
    {
        CatalogMod[] mods = [Fixture.Mod("kiln", "a", "Äther"), Fixture.Mod("kiln", "b", "zeal"), Fixture.Mod("kiln", "c", "Ярость"),
            Fixture.Mod("kiln", "d", "Map Pins"), Fixture.Mod("kiln", "e", "map-atlas"), Fixture.Mod("kiln", "f", "炎")];
        Assert.Equal(["d", "e", "b", "a", "c", "f"], Sorted(ModsSort.NameAz, new FakeFacts(), mods));
        Assert.Equal(["f", "c", "a", "b", "e", "d"], Sorted(ModsSort.NameZa, new FakeFacts(), mods));
    }

    /// <summary>Mods that compare equal go by their id, in both directions, whatever order the catalog has them in: a
    /// refresh that lists them differently does not shuffle the page.</summary>
    [Fact]
    public void Equal_names_and_authors_go_by_the_mods_id()
    {
        CatalogMod a = Fixture.Mod("kiln", "lantern-a", "Lantern"), b = Fixture.Mod("eml", "lantern-b", "lantern"), c = Fixture.Mod("xhl", "lantern-c", "LANTERN");
        foreach (var sort in new[] { ModsSort.NameAz, ModsSort.NameZa, ModsSort.AuthorAz, ModsSort.AuthorZa })
        {
            Assert.Equal(["lantern-a", "lantern-b", "lantern-c"], Sorted(sort, new FakeFacts(), c, b, a));
            Assert.Equal(["lantern-a", "lantern-b", "lantern-c"], Sorted(sort, new FakeFacts(), b, a, c));
        }
    }

    /// <summary>The selection is a mod, not a place: choosing another order while a search is on keeps it, and an author read
    /// later (the manifests come from a worker) moves its row and not the selection.</summary>
    [Fact]
    public void The_selected_mod_stays_through_an_order_chosen_in_a_search_and_authors_that_come_later()
    {
        var facts = new FakeFacts();
        CatalogMod a = Fixture.Mod("kiln", "map-atlas", "Map Atlas"), b = Fixture.Mod("kiln", "map-pins", "Map Pins"), c = Fixture.Mod("kiln", "zeal", "Zeal");
        var snap = Fixture.Snap(a, b, c);
        var lib = new ModsLibrary();
        lib.Update(snap, facts);
        lib.SetFilters("map", ModsEngine.All, ModsStateTab.All);
        lib.Update(snap, facts);
        lib.SelectIndex(1);
        lib.SetSort(ModsSort.NameZa);
        lib.Update(snap, facts);
        Assert.Equal(["map-pins", "map-atlas"], Ids(lib));
        Assert.Equal("map-pins", lib.Selected!.Mod.Id);
        Assert.Equal("map", lib.Search);

        lib.SetSort(ModsSort.AuthorAz);
        lib.Update(snap, facts);
        facts.Abouts["map-atlas"] = new ModAbout("Wren", "");
        facts.Abouts["map-pins"] = new ModAbout("Ash", "");
        facts.Stamp++;
        Assert.True(lib.Update(snap, facts));
        Assert.Equal(["map-pins", "map-atlas"], Ids(lib));
        facts.Abouts["map-pins"] = new ModAbout("Zora", "");
        facts.Stamp++;
        lib.TakeReveal();
        lib.Update(snap, facts);
        Assert.Equal(["map-atlas", "map-pins"], Ids(lib));
        Assert.Equal("map-pins", lib.Selected!.Mod.Id);
        Assert.True(lib.TakeReveal());
    }
}

/// <summary>The day a mod was added (kiln#309): the launcher's own import record of the version in use, or nothing. A folder's
/// own times are never asked.</summary>
public sealed class ImportDateTests : IDisposable
{
    private const string Hash = "kdh1:3f2a9c1d00112233445566778899aabbccddeeff00112233445566778899aabb", Entry = "1.2.0+beta+3f2a9c1d", Version = "1.2.0+beta";
    private readonly string _data = Directory.CreateTempSubdirectory("kiln-added-").FullName;

    private string Config => Path.Combine(_data, "profiles", "p1", "config");

    public void Dispose()
    {
        try { Directory.Delete(_data, true); }
        catch (IOException) { }
    }

    private static string Json(string imported, string kind = "kiln", string id = "pins", string version = Version, string hash = Hash, string format = "1") =>
        $$"""{"format": {{format}}, "kind": "{{kind}}", "id": "{{id}}", "version": "{{version}}", "hash": "{{hash}}", "imported": "{{imported}}", "size": 3}""";

    // a version in the Library: its folder and the record beside it
    private string Library(string? record, string kind = "kiln", string entry = Entry)
    {
        var folder = Path.Combine(_data, "library", kind, "pins", entry);
        Directory.CreateDirectory(folder);
        if (record is not null) File.WriteAllText(folder + ".json", record);
        return folder;
    }

    private string Placed(string kind, string version = Version, string hash = Hash)
    {
        var folder = Path.Combine(_data, "game", "mods", "pins");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, ".kiln-library.json"),
            $$"""{"format": 1, "kind": "{{kind}}", "id": "pins", "version": "{{version}}", "hash": "{{hash}}"}""");
        return folder;
    }

    [Fact]
    public void A_mod_that_runs_from_the_library_has_its_records_date()
    {
        var folder = Library(Json("2026-12-13T20:15:00Z"));
        var day = new DateTimeOffset(2026, 12, 13, 20, 15, 0, TimeSpan.Zero);
        Assert.Equal(day, ModImported.Of(folder, null));
        Assert.Equal(day, ModImported.Of(folder + "/", Config));
        Assert.Equal(day, ModImported.Of(Path.Combine(folder, "Pins"), null));  // the mod's folder inside the package
        Assert.Null(ModImported.Of(Path.Combine(folder, "a", "Pins"), null));
        // the launcher imported it again: read again
        File.WriteAllText(folder + ".json", Json("2026-12-14T08:00:00.25+01:00"));
        File.SetLastWriteTimeUtc(folder + ".json", new DateTime(2026, 12, 14, 7, 0, 1, DateTimeKind.Utc));
        Assert.Equal(new DateTimeOffset(2026, 12, 14, 7, 0, 0, 250, TimeSpan.Zero), ModImported.Of(folder, null));
    }

    /// <summary>A copy in an engine's own folder names its version in its marker; the record is in the active profile's Library,
    /// and only the one of the same files counts.</summary>
    [Fact]
    public void A_copy_the_launcher_placed_has_the_date_of_the_version_its_marker_names()
    {
        Library(Json("2026-12-13T20:15:00Z", kind: "eml"), "eml");
        var day = new DateTimeOffset(2026, 12, 13, 20, 15, 0, TimeSpan.Zero);
        Assert.Equal(day, ModImported.Of(Placed("eml"), Config));
        Assert.Null(ModImported.Of(Placed("eml"), null));
        Assert.Null(ModImported.Of(Placed("eml"), Path.Combine(_data, "config")));  // no profile's folder
        Assert.Null(ModImported.Of(Placed("xhl"), Config));
        Assert.Null(ModImported.Of(Placed("eml", version: "1.3.0"), Config));
        Assert.Null(ModImported.Of(Placed("eml", hash: Hash[..^1] + "c"), Config));  // other files under the same short name
        Assert.Null(ModImported.Of(Placed("../eml"), Config));
        Assert.Null(ModImported.Of(Placed("eml", version: "../../eml/pins/" + Version), Config));
    }

    /// <summary>Without a record of the launcher's nothing is known, however new the folder looks.</summary>
    [Fact]
    public void Nothing_else_is_a_date()
    {
        Assert.Null(ModImported.Of(null, Config));
        Assert.Null(ModImported.Of("", Config));
        Assert.Null(ModImported.Of(Library(null), Config));
        var byHand = Path.Combine(_data, "game", "kiln", "mods", "pins");
        Directory.CreateDirectory(byHand);
        Assert.Null(ModImported.Of(byHand, Config));
        foreach (var broken in new[]
        {
            "", "[]", "{", Json("2026-12-13T20:15:00Z", id: "other"), Json("2026-12-13T20:15:00Z", kind: "eml"), Json("2026-12-13T20:15:00Z", version: "1.2.0"),
            Json("2026-12-13T20:15:00Z", hash: "kdh1:" + new string('a', 64)), Json("2026-12-13T20:15:00Z", format: "2"), Json("yesterday"), Json(""),
            Json("2026-12-13T20:15:00"), Json("13.12.2026 20:15:00Z"), Json("2026-13-13T20:15:00Z"), Json("\\ud83d"), new string(' ', 70_000) + Json("2026-12-13T20:15:00Z"),
        })
        {
            var folder = Library(broken);
            Assert.True(ModImported.Of(folder, null) is null, broken.Trim());
            File.Delete(folder + ".json");
        }
    }

    [Fact]
    public void The_newest_and_oldest_added_orders_have_the_unknown_ones_last_and_the_details_show_the_day()
    {
        static DateTimeOffset Day(int day) => new(2026, 12, day, 12, 0, 0, TimeSpan.Zero);
        CatalogMod a = Fixture.Mod("kiln", "altars", "Altars") with { Imported = Day(3) }, b = Fixture.Mod("eml", "beacons", "Beacons"),
            c = Fixture.Mod("kiln", "chests", "Chests") with { Imported = Day(9) }, d = Fixture.Mod("kiln", "dawn", "Dawn") with { Imported = Day(3) },
            e = Fixture.Mod("native", "atlas", "Atlas");
        var lib = new ModsLibrary();
        var snap = Fixture.Snap(e, d, c, b, a);
        lib.SetSort(ModsSort.AddedNew);
        lib.Update(snap, new FakeFacts());
        Assert.Equal(["chests", "altars", "dawn", "atlas", "beacons"], lib.Rows.Select(r => r.Mod.Id));
        lib.SetSort(ModsSort.AddedOld);
        lib.Update(snap, new FakeFacts());
        Assert.Equal(["altars", "dawn", "chests", "atlas", "beacons"], lib.Rows.Select(r => r.Mod.Id));

        ModDetail Of(string id) => ModDetail.For(lib.Rows.First(r => r.Mod.Id == id), null, new ModDetailFacts("client", snap, [], false, null, true));
        Assert.Contains(("Added", ModImported.Day(Day(9))), Of("chests").Raw);
        Assert.Matches("^2026-12-(08|09|10)$", ModImported.Day(Day(9)));
        Assert.DoesNotContain(Of("beacons").Raw, r => r.Key == "Added");
    }
}

[Collection(UiSerial.Name)]
public sealed unsafe class SortSelectorTests : IDisposable
{
    private const string SearchId = "##kiln.mods.search", SortId = "##kiln.mods.sort", EngineId = "##kiln.mods.engine", TabsId = "##kiln.mods.state",
        Rows = "kiln.mods.library";

    private static readonly Dictionary<string, PageRect> Placed = [];
    private static PageRect _next;
    private static string? _focused, _open;
    private static bool _focusNext;
    private static string? _tookFocus;
    private static uint _last;
    private static int? _choose;
    private static float _textScale = 1;
    private static int _choices;
    private static float _controlSize;  // the control style's size as the last token override set it, in units

    private readonly IKilnBackend _previous = Backend.Current;
    private readonly WidgetsNative.Table* _widgets;
    private readonly ThemeNative.Table* _theme;
    private readonly UiDraw _ui = new();

    public SortSelectorTests()
    {
        FakeUiTable.Install();
        FakeUiTable.OnFocusKeyboardHere = _ => _focusNext = true;
        FakeUiTable.OnBeginChild = (id, w, h) => Placed["child:" + id] = new PageRect(0, 0, w, h);
        _widgets = Zeroed<WidgetsNative.Table>();
        _widgets->Place = &Place;
        _widgets->GetState = &GetState;
        _widgets->PanelBegin = &PanelBegin;
        _widgets->Search = &Search;
        _widgets->Dropdown = &Dropdown;
        _widgets->Tabs = &Tabs;
        _widgets->Button = &Button;
        FakeUiTable.Other[WidgetsNative.Service] = (nint)_widgets;
        _theme = Zeroed<ThemeNative.Table>();
        _theme->GetTokens = &NoTokens;
        _theme->TextSize = &TextSize;
        _theme->PushTokens = &PushTokens;
        _theme->GetArt = &NoArt;
        _theme->GetArtPath = &NoArtPath;
        FakeUiTable.Other[ThemeNative.Service] = (nint)_theme;
        Backend.Current = new FakeUiTable.Backend();
        Reset();
        _ui.Frame.Number = 100;
        _ui.Frame.Width = 1920;
        _ui.Frame.Height = 1080;
    }

    public void Dispose()
    {
        FakeUiTable.OnFocusKeyboardHere = null;
        FakeUiTable.OnBeginChild = null;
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
        Placed.Clear();
        KilnText.ResetForTests();
        (_focused, _open, _tookFocus, _focusNext, _last, _choose, _textScale, _choices, _controlSize) = (null, null, null, false, 0, null, 1, 0, 0);
    }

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

    // a text is half as wide as it is high for each letter (a letter of Chinese, Japanese or Korean as wide as it is high), at the
    // size asked for, else at the control style's 21 units times the player's text scale, as the widgets draw it
    private static float Width(string text, float size) =>
        text.Sum(c => c >= 0x2E80 ? 1f : 0.5f) * (size > 0 ? size : 21 * _textScale);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void TextSize(uint style, NativeStr text, float size, float* w, float* h) => (*w, *h) = (Width(text.ToString(), size), 20);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int PushTokens(ThemeNative.Override* o)
    {
        var control = (int)GameTextStyle.UiControl - UiGameLook.FirstTypeStyle;
        if ((o->TypeMask & (1u << control)) != 0) _controlSize = ((ThemeNative.TypeToken*)o->Type)[control].Size;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Place(float x0, float y0, float x1, float y1) => _next = new PageRect(x0, y0, x1 - x0, y1 - y0);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int GetState(WidgetsNative.State* s)
    {
        *s = new WidgetsNative.State { Size = (uint)sizeof(WidgetsNative.State), Result = _last };
        return 0;
    }

    private static uint Draw(string id)
    {
        Placed[id] = _next;
        if (_focusNext) _tookFocus = id;
        _focusNext = false;
        return _last = (_focused == id ? WidgetsNative.Focused : 0) | (_open == id ? WidgetsNative.Active : 0);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint Search(NativeStr id, byte* buf, nuint cap, NativeStr placeholder, uint flags, NativeStr error) => Draw(id.ToString());

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint Dropdown(NativeStr id, NativeStr label, int* index, NativeStr* choices, uint count, uint flags, NativeStr error)
    {
        var name = id.ToString();
        var r = Draw(name);
        if (name != SortId) return r;
        _choices = (int)count;
        if (_choose is not { } at) return r;
        _choose = null;
        *index = at;
        return _last = r | WidgetsNative.Changed;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint Tabs(NativeStr id, NativeStr* labels, uint count, int* selected, uint flags, NativeStr error) => Draw(id.ToString());

    // a widget's state is its own: without this the detail's buttons would answer with the tabs' state
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint Button(NativeStr id, NativeStr label, uint kind, float width, uint flags, NativeStr hint) => Draw(id.ToString());

    private static (PageMods Page, ShellPageContext Ctx) Open(float width = 1492, float height = 804)
    {
        var snap = Fixture.Snap(Fixture.Mod("kiln", "a", "Altars"), Fixture.Mod("kiln", "b", "Beacons"));
        var page = new PageMods
        {
            Source = () => snap, MenuSource = () => [], RestartSource = () => [], HasSettings = _ => false, AboutCache = new ModAboutCache(),
        };
        var nav = new ShellNav();
        nav.Open(ShellSection.Mods);
        return (page, new ShellPageContext(nav) { Content = new PageRect(0, 0, width, height), Scale = 1 });
    }

    private void Frame(PageMods page, ShellPageContext ctx)
    {
        _ui.Frame.Number++;
        _tookFocus = null;
        ctx.BeginFrame(ctx.Nav.TakeEntry());
        page.Draw(_ui, ctx);
        ctx.Nav.EndFrame();
    }

    /// <summary>The focus the shell remembers is the selector's own: leaving Mods with the Sort selector focused and coming back
    /// focuses it again, not the engine selector beside it.</summary>
    [Theory]
    [InlineData(SortId, "mods.sort")]
    [InlineData(EngineId, "mods.engine")]
    [InlineData(TabsId, "mods.state")]
    public void Each_filter_is_remembered_and_focused_again_by_its_own_key(string id, string key)
    {
        var (page, ctx) = Open();
        Frame(page, ctx);
        _focused = id;
        Frame(page, ctx);
        Assert.Equal(key, ctx.Nav.Remembered(ShellSection.Mods, ""));
        _focused = null;
        ctx.Nav.Go(ShellSection.Settings);
        ctx.Nav.EndFrame();
        ctx.Nav.Go(ShellSection.Mods);
        Frame(page, ctx);
        Assert.Equal(id, _tookFocus);
        Frame(page, ctx);
        Assert.Null(_tookFocus);  // once
    }

    private static string Locales([CallerFilePath] string path = "")
    {
        var root = Path.GetDirectoryName(path)!;
        while (!File.Exists(Path.Combine(root, "VERSION"))) root = Path.GetDirectoryName(root)!;
        return Path.Combine(root, "runtime", "locales");
    }

    // the words of a group of keys as the player reads them in the language in use
    private static string[] Words(string prefix) =>
        ModLocale.ParseText(File.ReadAllText(Path.Combine(Locales(), "en.json")), _ => { }).Keys
            .Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).Select(k => KilnText.T(k)).ToArray();

    /// <summary>The closed box shows its choice whole, at the player's text size and in every language, and the search keeps
    /// room to type in, from the widest canvas to the smallest one at the largest text.</summary>
    [Theory]
    [InlineData(1492, 1f)]
    [InlineData(1492, 1.4f)]
    [InlineData(1108, 1f)]
    [InlineData(1108, 1.4f)]
    [InlineData(852, 1f)]
    [InlineData(852, 1.4f)]
    public void The_search_and_both_selectors_have_room_in_every_language(float content, float textScale)
    {
        var locales = Locales();
        KilnText.Directory = locales;
        foreach (var file in Directory.EnumerateFiles(locales, "*.json"))
        {
            var (page, ctx) = Open(content);
            _textScale = textScale;
            KilnText.Configure(Path.GetFileNameWithoutExtension(file));
            var sorts = Words("modspage.sort.");
            string[] engines = [.. Words("modspage.engines."), "ShroudForge"];  // the longest name among the engines, the same in every language
            Frame(page, ctx);
            Assert.Equal(sorts.Length, _choices);
            var panel = MathF.Floor((content - PageMods.Gutter) * PageMods.ListShare);
            PageRect search = Placed[SearchId], sort = Placed[SortId], engine = Placed[EngineId], tabs = Placed[TabsId];
            var where = $"{Path.GetFileName(file)} {content} x{textScale}: search {search}, sort {sort}, engine {engine}";
            Assert.True(search.Width >= 200, where);
            // 13 units in, the text, then the chevron's 26.5 (kiln.ui.widgets' dropdown): whole on every canvas at the usual text
            // size but the smallest, and there and at the largest text wherever the widest of both fit the panel's line
            var widest = sorts.Max(w => Width(w, 0)) + engines.Max(w => Width(w, 0)) + 2 * 42 + 12;
            if (textScale <= 1 && content > 852 || widest <= panel - 60)
            {
                foreach (var w in sorts) Assert.True(sort.Width >= Width(w, 0) + 39.5f, $"{w} | {where}");
                foreach (var w in engines) Assert.True(engine.Width >= Width(w, 0) + 39.5f, $"{w} | {where}");
            }
            foreach (var r in new[] { search, sort, engine, tabs })
                Assert.True(r.X >= 29.5f && r.Right <= panel - 29.5f && r.Height == 47, where);
            PageRect[] all = [search, sort, engine, tabs];
            for (var i = 0; i < all.Length; i++)
                for (var j = i + 1; j < all.Length; j++)
                    Assert.False(all[i].X < all[j].Right && all[j].X < all[i].Right && all[i].Y < all[j].Bottom && all[j].Y < all[i].Bottom, where);
        }
    }

    /// <summary>A selector that may not be as wide as its longest choice (<see cref="ModListSort.Width"/>) has one size for all of
    /// them: the open list is as wide as the box and shows the longest whole, whichever is chosen.</summary>
    [Fact]
    public void A_narrow_selectors_words_are_all_as_small_as_its_longest_needs()
    {
        var (_, ctx) = Open();
        var labels = ModListSort.Labels();
        var widest = labels.Max(l => Width(l, 0));
        foreach (var mode in new[] { ModsSort.NameAz, ModsSort.NameZa })
        {
            var sort = new ModListSort(mode);
            var box = sort.Width(_ui, 1, 1000);
            Assert.Equal(widest + PageMods.SelectChrome, box);
            sort.Draw(_ui, ctx, SortId, "mods.sort", 0, 0, box, 47);
            Assert.Equal(21, _controlSize);  // room for each: the usual size
            box = sort.Width(_ui, 1, 330);
            Assert.True(box < widest + PageMods.SelectChrome);
            sort.Draw(_ui, ctx, SortId, "mods.sort", 0, 0, box, 47);
            Assert.InRange(_controlSize, 14, 20);
            Assert.All(labels, l => Assert.True(Width(l, _controlSize) <= box - PageMods.SelectChrome, $"{l} at {_controlSize} in {box}"));
        }
    }

    /// <summary>The arrange panel's rows are small rows: their name is the control style at 21 units times the player's text
    /// scale, and it is cut for that width.</summary>
    [Theory]
    [InlineData(1f, "Experience and level")]
    [InlineData(1.4f, "Experience an…")]
    public void A_narrow_hud_row_is_cut_for_the_size_it_is_drawn_at(float textScale, string shown)
    {
        var tokens = UiGameLook.Defaults();
        tokens.TextScale = textScale;
        var kit = new UiKit();
        kit.Begin(_ui);
        kit.Tokens = new UiTokens(tokens);
        var e = HudEditorModelTests.Make.Entry("fps", new UiRect(0, 0, 1, 1)) with { Title = "Experience and level" };
        Assert.Equal(shown, PageHud.RowOf(e, badge: false, kit, 211).Title);
        // smaller words, more of them
        Assert.Equal("Experience and level", PageHud.RowOf(e, badge: false, kit, 211, 15).Title);
    }

    /// <summary>Every shipped language has the words the sort order, a mod's page and the settings search brought, and the
    /// ones of the same lines and dialogs a partly translated language lacked: no line of two languages.</summary>
    [Fact]
    public void Every_shipped_language_has_the_words()
    {
        var files = Directory.GetFiles(Locales(), "*.json");
        Assert.True(files.Length >= 11);
        string[] groups = ["modspage.sort.", "modspage.detail.homepage", "modspage.detail.raw_added", "settingspage.search", "settingspage.found",
            "settingspage.form_search", "settingspage.form_none", "settingspage.empty.", "settingspage.inspector.no_match", "settingspage.reset.", "shell.confirm.reset."];
        // (a plural's forms are the language's own; every language has "other")
        var english = ModLocale.ParseText(File.ReadAllText(Path.Combine(Locales(), "en.json")), _ => { })!.Keys
            .Where(k => groups.Any(g => k.StartsWith(g, StringComparison.Ordinal)) && !k.EndsWith(".one", StringComparison.Ordinal)).ToArray();
        Assert.All(groups, g => Assert.Contains(english, k => k.StartsWith(g, StringComparison.Ordinal)));
        foreach (var file in files)
        {
            var table = ModLocale.ParseText(File.ReadAllText(file), _ => { })!;
            Assert.Equal([], english.Where(k => !table.ContainsKey(k)).Select(k => Path.GetFileName(file) + ": " + k));
        }
    }
}
