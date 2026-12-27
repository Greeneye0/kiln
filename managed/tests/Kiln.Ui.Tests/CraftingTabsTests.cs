// SPDX-License-Identifier: MIT
// Ui.Crafting's tabs (0.2.0-dev.33.23, mod API 0.2.71; the More Spells school headings) against a fake kiln.craftmenu v2 table
// (kiln_ui.h): AddSubcategoryTo calls set_add_to with the tab's handle and the calling mod's native owner (kiln.log's refusals at a
// rebuild name the mod by it); a subcategory or a disposed tab as the target, a native refusal and an older kiln.content each give
// null and ONE warning naming the mod and the tab, and nothing native is asked; the read-backs on CraftingMenuAddition; Tabs parses
// the tabs JSON (the game's tabs, a mod's, a native plugin's; their lists) and never throws. The planning, the menu's memory and the
// native refusals are native's (native/services/content/tests/menugroup_test.cpp, craft_tabs).
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Kiln;
using Xunit;

namespace UiCraftingTabsTestSuite;

internal static unsafe class FakeCraft
{
    public static UiNative.CraftMenuTable* Table;
    public static readonly List<(string Kind, ulong Owner, uint Workshop, int Index, ulong Tab, string Label, uint[] Recipes)> Calls = [];
    public static readonly List<ulong> Removed = [];
    public static int AddRc, AddToRc, TabsRc;
    public static string TabsJson = "{\"tabs\":[]}";
    private static ulong _next = 100;

    public static void Install(bool v2 = true)
    {
        Free();
        Table = (UiNative.CraftMenuTable*)NativeMemory.AllocZeroed((nuint)sizeof(UiNative.CraftMenuTable));
        // a v1 kiln.content's table ends after describe
        Table->Header = new ServiceHeader { Size = v2 ? (uint)sizeof(UiNative.CraftMenuTable) : 8u + 5u * 8u, Version = v2 ? 2u : 1u };
        Table->SetAdd = &SetAdd;
        Table->TabAdd = &TabAdd;
        Table->Remove = &Remove;
        Table->Describe = &Describe;
        if (v2)
        {
            Table->SetAddTo = &SetAddTo;
            Table->Tabs = &Tabs;
        }
        Calls.Clear();
        Removed.Clear();
        AddRc = AddToRc = TabsRc = 0;
        TabsJson = "{\"tabs\":[]}";
    }

    public static void Free()
    {
        if (Table != null) NativeMemory.Free(Table);
        Table = null;
    }

    private static int Record(string kind, ulong owner, uint workshop, int index, ulong tab, NativeStr label, uint* r, uint n, ulong* o, int rc)
    {
        var ids = new uint[n];
        for (var i = 0; i < n; i++) ids[i] = r[i];
        Calls.Add((kind, owner, workshop, index, tab, label.ToString(), ids));
        if (rc != 0) return rc;
        *o = ++_next;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SetAdd(ulong owner, uint ws, int tab, NativeStr label, uint* r, uint n, ulong* o) =>
        Record("set", owner, ws, tab, 0, label, r, n, o, AddRc);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int TabAdd(ulong owner, uint ws, int icon, NativeStr label, uint* r, uint n, ulong* o) =>
        Record("tab", owner, ws, icon, 0, label, r, n, o, AddRc);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SetAddTo(ulong owner, ulong tab, NativeStr label, uint* r, uint n, ulong* o) =>
        Record("setTo", owner, 0, -1, tab, label, r, n, o, AddToRc);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Remove(ulong h)
    {
        Removed.Add(h);
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Describe(uint ws, byte* b, nuint cap, nuint* len)
    {
        *len = 0;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Tabs(uint ws, byte* b, nuint cap, nuint* len)
    {
        var bytes = Encoding.UTF8.GetBytes(TabsJson);
        *len = (nuint)bytes.Length;
        if (TabsRc != 0) return TabsRc;
        if (b == null || cap <= (nuint)bytes.Length) return 5;  // KILN_ERR_BUFFER_TOO_SMALL
        Marshal.Copy(bytes, 0, (nint)b, bytes.Length);
        b[bytes.Length] = 0;
        return 0;
    }

    public sealed class Backend(bool withTable = true) : IKilnBackend
    {
        public readonly List<string> Warnings = [];
        public string Version => "test";
        public bool IsTickThread => true;
        public bool HasFeature(string name) => false;
        public void Log(ulong owner, LogLevel level, string text)
        {
            if (level == LogLevel.Warn && text.Contains("crafting menu")) lock (Warnings) Warnings.Add(text);
        }
        public nint Service(string name, uint minVersion) => name == "kiln.craftmenu" && withTable ? (nint)Table : 0;
    }
}

[Collection(Kiln.FakeUi.UiSerial.Name)]
public sealed unsafe class CraftingTabsTests : IDisposable
{
    private const uint Alchemist = 0xc86873f9;
    private readonly IKilnBackend _previous;
    private FakeCraft.Backend _backend = null!;

    public CraftingTabsTests()
    {
        _previous = Backend.Current;
        FakeCraft.Install();
        Use(new FakeCraft.Backend());
    }

    private void Use(FakeCraft.Backend b)
    {
        _backend = b;
        Backend.Current = b;
        UiNative.ResetForTests();
    }

    public void Dispose()
    {
        UiNative.ResetForTests();
        Backend.Current = _previous;
        FakeCraft.Free();
    }

    private static ModContext Mod(string id, ulong owner) =>
        HostAccess.CreateContext(new ModInfo(id, id, "1.0.0", Path.GetTempPath()), owner, Path.GetTempPath());

    private static T As<T>(ModContext mod, Func<T> f)
    {
        var previous = HostAccess.Current;
        HostAccess.Current = mod;
        try { return f(); }
        finally { HostAccess.Current = previous; }
    }

    private static string Hex(Guid g) => Convert.ToHexString(g.ToByteArray()).ToLowerInvariant();

    [Fact]
    public void The_table_mirrors_the_header()
    {
        // v2 (0.2.0-dev.33.23) appends set_add_to and tabs after describe; v1's slots stay where they were
        Assert.Equal(64, sizeof(UiNative.CraftMenuTable));
        Assert.Equal(48, (int)Marshal.OffsetOf<UiNative.CraftMenuTable>(nameof(UiNative.CraftMenuTable.SetAddTo)));
        Assert.Equal(56, (int)Marshal.OffsetOf<UiNative.CraftMenuTable>(nameof(UiNative.CraftMenuTable.Tabs)));
    }

    [Fact]
    public void AddSubcategoryTo_asks_set_add_to_with_the_tabs_handle_and_the_mods_owner_and_reads_back()
    {
        var mod = Mod("more-spells", 42);
        var (tab, core) = As(mod, () =>
        {
            var t = Ui.Crafting.AddTab(Alchemist, "Spells", [], iconFromTab: 1);
            return (t, Ui.Crafting.AddSubcategoryTo(t!, UiText.Of(("en", "Core"), ("de", "Kern")), [1u, 2u, 2u, 3u]));
        });
        Assert.NotNull(tab);
        Assert.NotNull(core);
        Assert.Equal(2, FakeCraft.Calls.Count);
        var (kind, owner, ws, index, _, label, recipes) = FakeCraft.Calls[0];
        Assert.Equal(("tab", 42ul, Alchemist, 1, "{\"*\":\"Spells\"}"), (kind, owner, ws, index, label));
        Assert.Empty(recipes);
        var to = FakeCraft.Calls[1];
        Assert.Equal(("setTo", 42ul), (to.Kind, to.Owner));
        Assert.Equal([1u, 2u, 3u], to.Recipes);
        Assert.Contains("\"de\":\"Kern\"", to.Label);
        // the read-backs: what was given, and where
        Assert.False(core!.IsTab);
        Assert.Equal(Alchemist, core.Workshop);
        Assert.Same(tab, core.InTab);
        Assert.Equal("Kern", core.Label.For("de-de"));
        Assert.Equal([1u, 2u, 3u], core.Recipes);
        Assert.Equal("Spells", tab!.Label.For("en-us"));
        Assert.Equal("Spells", tab.DisplayName);  // no game here: the game's language reads as en-us
        Assert.Equal("Core", core.DisplayName);
        Assert.Null(tab.InTab);
        // never empty: a label with no text names the kind
        Assert.Equal(("Mod tab", "Mod subcategory"), (new CraftingMenuAddition { IsTab = true }.DisplayName, new CraftingMenuAddition().DisplayName));
        Assert.Empty(_backend.Warnings);
    }

    [Fact]
    public void AddTab_takes_a_recipe_id_0_and_hands_it_on()
    {
        // the game skips that id while it fills a list; a mod may give its tab's own list only that
        var tab = As(Mod("spell-mod", 42), () => Ui.Crafting.AddTab(Alchemist, "Spells", [0u]));
        Assert.NotNull(tab);
        Assert.Equal([0u], Assert.Single(FakeCraft.Calls).Recipes);
        Assert.Equal([0u], tab!.Recipes);
        Assert.Empty(_backend.Warnings);
    }

    [Fact]
    public void A_subcategory_or_a_disposed_tab_as_the_target_is_refused_with_one_warning_naming_the_mod_and_the_tab()
    {
        var mod = Mod("more-spells", 42);
        var tab = As(mod, () => Ui.Crafting.AddTab(Alchemist, "Spells", [], 1))!;
        var core = As(mod, () => Ui.Crafting.AddSubcategoryTo(tab, "Core", [1u]))!;
        var calls = FakeCraft.Calls.Count;

        Assert.Null(As(mod, () => Ui.Crafting.AddSubcategoryTo(core, "Inner", [2u])));
        var w = Assert.Single(_backend.Warnings);
        Assert.Contains("mod 'more-spells'", w);
        Assert.Contains("for tab 'Core'", w);
        Assert.Contains("not a tab", w);

        tab.Dispose();
        Assert.Null(As(mod, () => Ui.Crafting.AddSubcategoryTo(tab, "Late", [3u])));
        Assert.Equal(2, _backend.Warnings.Count);
        Assert.Contains("for tab 'Spells'", _backend.Warnings[1]);
        Assert.Contains("disposed", _backend.Warnings[1]);
        Assert.Equal(calls, FakeCraft.Calls.Count);  // nothing native was asked
        Assert.Throws<ArgumentNullException>(() => Ui.Crafting.AddSubcategoryTo(null!, "x", []));
    }

    [Fact]
    public void A_native_refusal_is_null_and_one_warning_naming_the_mod_and_the_tab()
    {
        var mod = Mod("more-spells", 42);
        FakeCraft.AddRc = 2;  // NOT_FOUND: no tab 12 there
        Assert.Null(As(mod, () => Ui.Crafting.AddSubcategory(Alchemist, 12, "Late", [5u])));
        var w = Assert.Single(_backend.Warnings);
        Assert.Contains("mod 'more-spells'", w);
        Assert.Contains("subcategory 'Late' for tab 12 of workshop 0xc86873f9", w);
        Assert.Contains("Ui.Crafting.Tabs(0xc86873f9)", w);

        FakeCraft.AddRc = 3;  // UNAVAILABLE: the menu holds no more tabs (or the extension is off on this build: the same code)
        Assert.Null(As(mod, () => Ui.Crafting.AddTab(Alchemist, "Third", [])));
        Assert.Contains("tab 'Third' for workshop 0xc86873f9 refused: that menu already has the most tabs", _backend.Warnings[1]);
        Assert.Contains("or the crafting menu extension is off on this game build", _backend.Warnings[1]);

        FakeCraft.AddRc = 0;
        var tab = As(mod, () => Ui.Crafting.AddTab(Alchemist, "Spells", []))!;
        FakeCraft.AddToRc = 3;  // the tab is full
        Assert.Null(As(mod, () => Ui.Crafting.AddSubcategoryTo(tab, "Fifth", [6u])));
        Assert.Contains("subcategory 'Fifth' for tab 'Spells'", _backend.Warnings[2]);
        Assert.Contains("the most lists", _backend.Warnings[2]);

        FakeCraft.AddRc = 2;  // NOT_FOUND: only -1 of the negative indices means a tab (0.2.0-dev.33.23)
        Assert.Null(As(mod, () => Ui.Crafting.AddSubcategory(Alchemist, -2, "Minus", [7u])));
        Assert.Contains("subcategory 'Minus' for tab -2 of workshop 0xc86873f9 refused: that menu has no tab -2", _backend.Warnings[3]);
        Assert.Equal(4, _backend.Warnings.Count);
        Assert.Equal(-2, FakeCraft.Calls[^1].Index);  // native decides; managed passes the index as given
    }

    [Fact]
    public void An_older_kiln_content_keeps_AddTab_and_refuses_AddSubcategoryTo_with_a_warning_and_reads_no_tabs()
    {
        FakeCraft.Install(v2: false);
        Use(new FakeCraft.Backend());
        var mod = Mod("more-spells", 42);
        var tab = As(mod, () => Ui.Crafting.AddTab(Alchemist, "Spells", [1u]));
        Assert.NotNull(tab);
        Assert.Null(As(mod, () => Ui.Crafting.AddSubcategoryTo(tab!, "Core", [2u])));
        Assert.Contains("predates AddSubcategoryTo", Assert.Single(_backend.Warnings));
        Assert.Single(FakeCraft.Calls);
        Assert.Empty(Ui.Crafting.Tabs(Alchemist));
    }

    [Fact]
    public void Tabs_reads_the_games_tabs_a_mods_and_a_native_plugins_with_their_lists()
    {
        var mod = Mod("more-spells", 42);
        var tab = As(mod, () => Ui.Crafting.AddTab(Alchemist, UiText.Of(("en", "Spells"), ("de", "Zauber")), [], 1))!;
        var core = As(mod, () => Ui.Crafting.AddSubcategoryTo(tab, UiText.Of(("en", "Core"), ("de", "Kern")), [1u]))!;
        var ammo = CraftingGroupRef.Parse(CraftingGroups.Alchemist.Ammo).Group;
        var list = Guid.Parse("51be23a7-616d-4158-96ed-815a47e1d507");
        var kilnGroup = Guid.Parse("01020304-0506-4708-890a-0b0c0d0e0f10");
        FakeCraft.TabsJson =
            $$"""
            {"tabs":[
              {"index":0,"group":"{{Hex(ammo)}}","labelTag":0,"kiln":0,"sets":[
                {"id":"{{new string('0', 32)}}","labelTag":0,"kiln":0},
                {"id":"{{Hex(list)}}","labelTag":0,"kiln":0}]},
              {"index":1,"group":"{{Hex(kilnGroup)}}","labelTag":77,"kiln":{{tab.Handle}},"label":"{\"en\":\"Spells\",\"de\":\"Zauber\"}","sets":[
                {"id":"{{Hex(list)}}","labelTag":78,"kiln":{{core.Handle}},"label":"{\"*\":\"Core\"}"}]},
              {"index":2,"group":"{{Hex(kilnGroup)}}","labelTag":79,"kiln":999,"label":"{\"en\":\"Native\"}","sets":[
                {"id":"{{new string('0', 32)}}","labelTag":0,"kiln":999}]}
            ],"refused":[],"maxTabs":15,"maxSets":28}
            """;
        var tabs = Ui.Crafting.Tabs(Alchemist, "de");
        Assert.Equal(3, tabs.Count);
        var game = tabs[0];
        Assert.Equal((Alchemist, 0, ammo, true, (string?)null), (game.Workshop, game.Index, game.Group, game.IsGame, game.Mod));
        Assert.Equal("Ammo", game.DisplayName);  // no game texts here: the CraftingGroups constant's word, with the reason
        Assert.Equal(DisplayNameSource.Derived, game.Label.DisplayNameSource);
        Assert.Equal(2, game.Subcategories.Count);
        Assert.Equal((0, Guid.Empty, "Unassorted"), (game.Subcategories[0].Index, game.Subcategories[0].Id, game.Subcategories[0].DisplayName));
        Assert.Equal(list, game.Subcategories[1].Id);

        var spells = tabs[1];
        Assert.Equal((1, "more-spells", false), (spells.Index, spells.Mod, spells.IsGame));
        Assert.Equal(("Zauber", DisplayNameSource.Mod, 77u), (spells.DisplayName, spells.Label.DisplayNameSource, spells.Label.LocaId));
        var heading = Assert.Single(spells.Subcategories);
        Assert.Equal(("Kern", "more-spells"), (heading.DisplayName, heading.Mod));  // the managed label, in German

        var native = tabs[2];
        Assert.Equal(("kiln", "Native"), (native.Mod, native.DisplayName));  // not a managed mod's: the label from the JSON
        Assert.Equal("Unassorted", Assert.Single(native.Subcategories).DisplayName);
        Assert.Equal("[1] Zauber (more-spells)", spells.ToString());
    }

    [Fact]
    public void Tabs_never_throws()
    {
        FakeCraft.TabsJson = "not json";
        Assert.Empty(Ui.Crafting.Tabs(Alchemist));
        FakeCraft.TabsJson = "{\"tabs\":7}";
        Assert.Empty(Ui.Crafting.Tabs(Alchemist));
        FakeCraft.TabsJson = "{\"tabs\":[{\"index\":0}]}";  // fields missing: defaults, still a tab
        Assert.Single(Ui.Crafting.Tabs(Alchemist));
        FakeCraft.TabsRc = 2;  // NOT_FOUND: no such workshop
        Assert.Empty(Ui.Crafting.Tabs(0x1234));
        Use(new FakeCraft.Backend(withTable: false));
        Assert.Empty(Ui.Crafting.Tabs(Alchemist));
        Assert.Null(Ui.Crafting.AddSubcategoryTo(new CraftingMenuAddition(), "x", []));  // no menu extension: null, as AddTab
    }
}
