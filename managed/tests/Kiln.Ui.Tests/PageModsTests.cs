// SPDX-License-Identifier: MIT
// The Kiln shell's Mods page without a game (PageModsModel.cs; lane C2, DESIGN.md "Browsing a long library", plates 01 and
// 15): the search over names, authors and ids; the engine selector's groups; the state tabs (one state per package, Needs
// restart before On, do-not-save kept with its package); the catalog's order kept through every filter; the range counter
// "12–19 of 46"; the selection kept across a refresh, the first match after a filter change, an open's mod selected once
// the list has it; the detail per kind of mod (Kiln, a failed Kiln mod naming its missing requirement, ShroudForge's switch,
// a mod's own menu entry, an engine without a manifest); the manifests' authors and descriptions; names never shown as ids.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Kiln.FakeUi;
using Xunit;

#pragma warning disable KILNX033 // the redesign's experimental surface

namespace Kiln.PageModsTests;

internal sealed class FakeFacts : IModsFacts
{
    public long Stamp { get; set; }
    public HashSet<string> Restart { get; } = [];
    public Dictionary<string, ModAbout> Abouts { get; } = [];
    public Dictionary<string, SfiWarning> Warnings { get; } = [];

    public bool NeedsRestart(CatalogMod m) => Restart.Contains(m.Id);
    public ModAbout? About(CatalogMod m) => Abouts.TryGetValue(m.Id, out var a) ? a : null;
    public SfiWarning? DoNotSave(CatalogMod m) => Warnings.TryGetValue(m.Id, out var w) ? w : null;
}

internal static class Fixture
{
    public static CatalogMod Mod(string engine, string id, string name, ModRunState state = ModRunState.Loaded, int load = -1,
        string version = "1.0.0", string side = "", string? reason = null, string? help = null, bool missing = false,
        IReadOnlyList<ModDependency>? deps = null, bool warn = false, string? folder = null) => new()
    {
        Engine = engine, Id = id, Name = name, State = state, LoadIndex = load, Version = version, Side = side, Reason = reason,
        Help = help, Missing = missing, Dependencies = deps ?? [], Warn = warn, Folder = folder,
    };

    private static long _version;

    public static CatalogSnapshot Snap(params CatalogMod[] mods) =>
        new() { Mods = mods, Version = Interlocked.Increment(ref _version), Side = "client" };

    /// <summary>The design's review profile's 46 mods (plate 15): 6 named ones and 40 more over five engines.</summary>
    public static CatalogSnapshot FortySix(out FakeFacts facts)
    {
        facts = new FakeFacts();
        var mods = new List<CatalogMod>();
        string[] engines = ["kiln", "shroudforge", "eml", "xhl", "dllmod"];
        for (var i = 0; i < 46; i++)
        {
            var engine = engines[i % 5];
            var id = "mod-" + i.ToString("00");
            mods.Add(Mod(engine, id, "Mod " + i.ToString("00"), i % 9 == 4 ? ModRunState.Disabled : ModRunState.Loaded, i));
            facts.Abouts[id] = new ModAbout(i == 14 ? "Greyhaven" : "Maker " + (i % 5), "");
        }
        return Snap([.. mods]);
    }
}

public sealed class LibraryTests
{
    private static readonly CatalogMod Altars = Fixture.Mod("kiln", "flame-altars", "Flame Altars", load: 0, version: "1.4.2", side: "both");
    private static readonly CatalogMod Native = Fixture.Mod("native", "carryon", "CarryOn.dll");
    private static readonly CatalogMod Satchel = Fixture.Mod("shroudforge", "satchel", "Wayfarer's Satchel", ModRunState.Disabled);
    private static readonly CatalogMod Lantern = Fixture.Mod("eml", "lantern", "Lantern Keeper");
    private static readonly CatalogMod Orchard = Fixture.Mod("xhl", "orchard", "Orchard Calendar");
    private static readonly CatalogMod Beasts = Fixture.Mod("emf", "beasts", "Beastmaster");
    private static readonly CatalogMod Orders = Fixture.Mod("kiln", "workshop-orders", "Workshop Orders", ModRunState.Failed, reason: "Needs Workshop Library.");
    private static readonly CatalogMod Gone = Fixture.Mod("kiln", "gone", "Gone Mod", ModRunState.NotLoaded, missing: true);
    private static readonly CatalogMod Later = Fixture.Mod("kiln", "later", "Later", ModRunState.Waiting);

    private static (ModsLibrary Lib, FakeFacts Facts, CatalogSnapshot Snap) Make()
    {
        var facts = new FakeFacts();
        facts.Abouts["flame-altars"] = new ModAbout("Iona Vale", "Keep a ledger of your Flame Altars.");
        facts.Abouts["lantern"] = new ModAbout("Greyhaven", "");
        var lib = new ModsLibrary();
        var snap = Fixture.Snap(Altars, Native, Orders, Gone, Later, Lantern, Orchard, Satchel, Beasts);
        lib.Update(snap, facts);
        return (lib, facts, snap);
    }

    private static string[] Ids(ModsLibrary lib) => lib.Rows.Select(r => r.Mod.Id).ToArray();

    [Fact]
    public void EveryModInTheCatalogsOrderWithTheInstalledCount()
    {
        var (lib, _, _) = Make();
        Assert.Equal(["flame-altars", "carryon", "workshop-orders", "gone", "later", "lantern", "orchard", "satchel", "beasts"], Ids(lib));
        Assert.Equal(9, lib.Total);
        Assert.Equal(0, lib.SelectedIndex);
        Assert.Equal(ModManagerLogic.KeyOf(Altars), lib.SelectedKey);
        Assert.True(lib.TakeTop());  // the first list starts at its first row
    }

    [Fact]
    public void TheSearchFindsNamesAuthorsAndIdsWithEveryWord()
    {
        var (lib, facts, snap) = Make();
        lib.SetFilters("altars", ModsEngine.All, ModsStateTab.All);
        lib.Update(snap, facts);
        Assert.Equal(["flame-altars"], Ids(lib));
        lib.SetFilters("GREYHAVEN", ModsEngine.All, ModsStateTab.All);  // an author, any case
        lib.Update(snap, facts);
        Assert.Equal(["lantern"], Ids(lib));
        lib.SetFilters("workshop orders", ModsEngine.All, ModsStateTab.All);
        lib.Update(snap, facts);
        Assert.Equal(["workshop-orders"], Ids(lib));
        lib.SetFilters("flame orders", ModsEngine.All, ModsStateTab.All);  // every word must match
        lib.Update(snap, facts);
        Assert.Empty(lib.Rows);
        Assert.Equal(-1, lib.SelectedIndex);
        Assert.Null(lib.SelectedKey);
        Assert.True(lib.Filtered);
        Assert.True(lib.ClearFilters());
        lib.Update(snap, facts);
        Assert.Equal(9, lib.Rows.Count);
        Assert.False(lib.Filtered);
    }

    [Fact]
    public void AnAuthorReadLaterBecomesSearchable()
    {
        var (lib, facts, snap) = Make();
        lib.SetFilters("kestrel", ModsEngine.All, ModsStateTab.All);
        lib.Update(snap, facts);
        Assert.Empty(lib.Rows);
        facts.Abouts["satchel"] = new ModAbout("Kestrel", "");
        facts.Stamp++;
        Assert.True(lib.Update(snap, facts));
        Assert.Equal(["satchel"], Ids(lib));
        Assert.Equal("Kestrel · ShroudForge", lib.Rows[0].Subtitle);
    }

    [Theory]
    [InlineData((int)ModsEngine.Kiln, new[] { "flame-altars", "carryon", "workshop-orders", "gone", "later" })]
    [InlineData((int)ModsEngine.ShroudForge, new[] { "satchel" })]
    [InlineData((int)ModsEngine.Eml, new[] { "lantern" })]
    [InlineData((int)ModsEngine.Xhl, new[] { "orchard" })]
    [InlineData((int)ModsEngine.Other, new[] { "beasts" })]
    public void TheEngineSelectorGroupsByEmblemFamily(int engine, string[] ids)
    {
        var (lib, facts, snap) = Make();
        lib.SetFilters("", (ModsEngine)engine, ModsStateTab.All);
        lib.Update(snap, facts);
        Assert.Equal(ids, Ids(lib));
    }

    [Fact]
    public void TheStateTabsListOneStatePerPackage()
    {
        var (lib, facts, snap) = Make();
        facts.Restart.Add("flame-altars");
        facts.Stamp++;
        string[] Tab(ModsStateTab t)
        {
            lib.SetFilters("", ModsEngine.All, t);
            lib.Update(snap, facts);
            return Ids(lib);
        }
        Assert.Equal(["carryon", "later", "lantern", "orchard", "beasts"], Tab(ModsStateTab.On));  // waiting is on: it starts
        Assert.Equal(["satchel"], Tab(ModsStateTab.Off));
        Assert.Equal(["workshop-orders", "gone"], Tab(ModsStateTab.Error));  // failed, and a missing folder
        Assert.Equal(["flame-altars"], Tab(ModsStateTab.NeedsRestart));  // not under On too
        Assert.Equal(9, Tab(ModsStateTab.All).Length);
        Assert.Equal(["workshop-orders", "gone"], Tab(ModsStateTab.Error));
    }

    [Fact]
    public void StatesAndBadges()
    {
        Assert.Equal(ModPackageState.On, ModsRules.StateOf(Altars, false));
        Assert.Equal(ModPackageState.NeedsRestart, ModsRules.StateOf(Altars, true));
        Assert.Equal(ModPackageState.Error, ModsRules.StateOf(Orders, true));  // an error is not hidden by a restart
        Assert.Equal(ModPackageState.Error, ModsRules.StateOf(Gone, false));
        Assert.Equal(ModPackageState.Off, ModsRules.StateOf(Satchel, true));
        Assert.Equal(ModPackageState.On, ModsRules.StateOf(Later, false));
        Assert.Equal(("On", UiTone.Ok), ModsRules.Badge(ModPackageState.On, null));
        Assert.Equal(("Off", UiTone.Neutral), ModsRules.Badge(ModPackageState.Off, null));
        Assert.Equal(("Error", UiTone.Bad), ModsRules.Badge(ModPackageState.Error, null));
        Assert.Equal(("Needs restart", UiTone.Warn), ModsRules.Badge(ModPackageState.NeedsRestart, null));
        var save = new SfiWarning("satchel", "Satchel", true, SfiPresence.NotApplied, true, 1, "Saving loses items.");
        var off = save with { SaveSensitive = false };
        Assert.Equal(("Do not save", UiTone.Bad), ModsRules.Badge(ModPackageState.Off, save));
        Assert.Equal(("Off this start", UiTone.Warn), ModsRules.Badge(ModPackageState.Off, off));
    }

    [Fact]
    public void ADoNotSavePackageKeepsItsWarningInItsRow()
    {
        var (lib, facts, snap) = Make();
        facts.Warnings["satchel"] = new SfiWarning("satchel", "Satchel", false, SfiPresence.DataAppliedRuntimeStopped, true, 3, "Do not save now.");
        facts.Stamp++;
        lib.Update(snap, facts);
        var row = lib.Rows.Single(r => r.Mod.Id == "satchel");
        Assert.Equal("Do not save", row.Badge);
        Assert.Equal(UiTone.Bad, row.Tone);
        Assert.Equal(ModPackageState.Off, row.State);  // the tabs still list it as off
        Assert.NotNull(row.DoNotSave);
    }

    [Fact]
    public void RowsShowNamesAuthorAndEngineNeverRawIds()
    {
        var (lib, _, _) = Make();
        var altars = lib.Rows[0];
        Assert.Equal("Flame Altars", altars.Title);
        Assert.Equal("Iona Vale · Kiln", altars.Subtitle);
        var native = lib.Rows[1];
        Assert.Equal("CarryOn", native.Title);  // a file name in words
        Assert.Equal("Native DLL", native.Subtitle);  // no author known yet: the engine alone, singular
        Assert.Equal("Beastmaster", lib.Rows[^1].Title);
        Assert.Equal("EMF", lib.Rows[^1].Subtitle);
        Assert.Equal("Flame Altars", ModsRules.DisplayName(Fixture.Mod("kiln", "flame-altars", "flame-altars")));
        Assert.Equal("Dye Ledger", ModsRules.DisplayName(Fixture.Mod("xhl", "dye_ledger", "")));
        Assert.Equal("my-mod v2", ModsRules.DisplayName(Fixture.Mod("kiln", "x", "my-mod v2")));  // a written name stays
        Assert.Equal("Workshop Library", ModsRules.Words("workshop-library"));
        Assert.Equal("CarryOn", ModsRules.Words("CarryOn"));
    }

    [Fact]
    public void TheSelectionStaysWithItsModAcrossARefresh()
    {
        var (lib, facts, _) = Make();
        lib.TakeTop();
        lib.SelectIndex(5);  // Lantern Keeper
        Assert.Equal("lantern", lib.Selected!.Mod.Id);
        // a refresh where a mod above it went: the same mod, at its new index, scrolled into view
        var snap2 = Fixture.Snap(Altars, Native, Orders, Later, Lantern, Orchard, Satchel, Beasts);
        Assert.True(lib.Update(snap2, facts));
        Assert.Equal("lantern", lib.Selected!.Mod.Id);
        Assert.Equal(4, lib.SelectedIndex);
        Assert.True(lib.TakeReveal());
        Assert.False(lib.TakeTop());  // a refresh does not jump to the top
        // the same list again: nothing to rebuild
        Assert.False(lib.Update(snap2, facts));
        // the selected mod is gone: the first row
        var snap3 = Fixture.Snap(Altars, Native, Orchard);
        lib.Update(snap3, facts);
        Assert.Equal(0, lib.SelectedIndex);
        Assert.Equal("flame-altars", lib.Selected!.Mod.Id);
    }

    /// <summary>The Sort selector orders the list by the names it shows or by author (then name; mods without a known
    /// author last in both directions). It keeps the filters and the selected mod, and Load order is the catalog's order
    /// again.</summary>
    [Fact]
    public void TheSortOrdersTheListAndKeepsTheFiltersAndTheSelectedMod()
    {
        CatalogMod pins = Fixture.Mod("kiln", "pins", "map pins", load: 0), altars = Fixture.Mod("kiln", "altars", "Altars", load: 1),
            zeal = Fixture.Mod("kiln", "zeal", "Zeal", load: 2), satchel = Fixture.Mod("shroudforge", "satchel", "Satchel"),
            orchard = Fixture.Mod("xhl", "orchard", "Orchard");
        var facts = new FakeFacts();
        facts.Abouts["pins"] = new ModAbout("Wren", "");
        facts.Abouts["zeal"] = new ModAbout("iona vale", "");
        facts.Abouts["satchel"] = new ModAbout("Iona Vale", "");
        facts.Abouts["altars"] = new ModAbout("Fern", "");
        var snap = Fixture.Snap(pins, altars, zeal, satchel, orchard);
        var lib = new ModsLibrary();
        lib.Update(snap, facts);
        string[] Ids() => [.. lib.Rows.Select(r => r.Mod.Id)];
        string[] catalog = Ids();
        Assert.Equal(ModsSort.LoadOrder, lib.Sort);
        lib.SelectIndex(Array.IndexOf(catalog, "zeal"));
        lib.TakeReveal();
        lib.TakeTop();

        Assert.True(lib.SetSort(ModsSort.NameAz));
        Assert.False(lib.SetSort(ModsSort.NameAz));  // the same order: nothing to rebuild
        Assert.True(lib.Update(snap, facts));
        Assert.Equal(["altars", "pins", "orchard", "satchel", "zeal"], Ids());  // "map pins": no regard to case
        Assert.Equal("zeal", lib.Selected?.Mod.Id);  // the selected mod stays, and is brought into view where it went
        Assert.True(lib.TakeReveal());
        Assert.False(lib.TakeTop());

        lib.SetSort(ModsSort.NameZa);
        lib.Update(snap, facts);
        Assert.Equal(["zeal", "satchel", "orchard", "pins", "altars"], Ids());

        lib.SetSort(ModsSort.AuthorAz);
        lib.Update(snap, facts);
        Assert.Equal(["altars", "satchel", "zeal", "pins", "orchard"], Ids());  // Fern; Iona Vale twice, by name; Wren; none
        lib.SetSort(ModsSort.AuthorZa);
        lib.Update(snap, facts);
        Assert.Equal(["pins", "satchel", "zeal", "altars", "orchard"], Ids());  // the mod without an author still last

        // a filter keeps the order, and the order keeps the filter
        lib.SetFilters("", ModsEngine.Kiln, ModsStateTab.All);
        lib.Update(snap, facts);
        Assert.Equal(["pins", "zeal", "altars"], Ids());
        lib.SetSort(ModsSort.NameAz);
        lib.Update(snap, facts);
        Assert.Equal(["altars", "pins", "zeal"], Ids());
        Assert.Equal(ModsEngine.Kiln, lib.Engine);
        lib.ClearFilters();
        lib.Update(snap, facts);
        Assert.Equal(ModsSort.NameAz, lib.Sort);

        lib.SetSort(ModsSort.LoadOrder);
        lib.Update(snap, facts);
        Assert.Equal(catalog, Ids());
        Assert.False(lib.SetSort((ModsSort)99));
        // the load position a detail names is the catalog's, whatever the list's order
        Assert.Equal(2, lib.Rows.First(r => r.Mod.Id == "zeal").Mod.LoadIndex);
    }

    [Fact]
    public void AFilterChangeStartsAtTheFirstMatch()
    {
        var (lib, facts, snap) = Make();
        lib.TakeTop();
        lib.SelectIndex(6);
        Assert.False(lib.SetFilters("", ModsEngine.All, ModsStateTab.All));  // the same filters: nothing changes
        Assert.True(lib.SetFilters("", ModsEngine.Kiln, ModsStateTab.All));
        lib.Update(snap, facts);
        Assert.Equal(0, lib.SelectedIndex);
        Assert.True(lib.TakeTop());
        Assert.False(lib.TakeTop());  // once
    }

    [Fact]
    public void AnOpenSelectsItsModOnceTheListHasIt()
    {
        var lib = new ModsLibrary();
        var facts = new FakeFacts();
        lib.Want("shroudforge", "satchel");  // ShroudForge's F9 before the first list landed
        Assert.Equal(ModsEngine.ShroudForge, lib.Engine);
        lib.Update(CatalogSnapshot.Empty, facts);
        Assert.Null(lib.SelectedKey);
        lib.Update(Fixture.Snap(Altars, Satchel, Fixture.Mod("shroudforge", "clock", "Shroud Clock")), facts);
        Assert.Equal("satchel", lib.Selected!.Mod.Id);
        Assert.True(lib.TakeReveal());
        // a mod the list does not have: the wish ends, the first row is selected
        lib.Want(null, "nothing");
        lib.Update(Fixture.Snap(Altars, Satchel), facts);
        Assert.Equal(ModsEngine.All, lib.Engine);
        Assert.Equal(0, lib.SelectedIndex);
    }

    /// <summary>An open on the filters the page already shows (ShroudForge's F9 again, a mod's toggle_modloader() naming the
    /// mod whose notice came, a "mod:" target on the default filters) still selects its mod: nothing else changed, so the
    /// list had no other reason to rebuild.</summary>
    [Fact]
    public void AnOpenOnTheFiltersAlreadyShownStillSelectsItsMod()
    {
        var lib = new ModsLibrary();
        var facts = new FakeFacts();
        var clock = Fixture.Mod("shroudforge", "clock", "Shroud Clock");
        var snap = Fixture.Snap(Altars, Satchel, clock);
        lib.Want("shroudforge", null);
        lib.Update(snap, facts);
        Assert.Equal("satchel", lib.Selected!.Mod.Id);
        lib.TakeTop();
        lib.Want("shroudforge", "clock");  // the same filters, the same list
        lib.Update(snap, facts);
        Assert.Equal("clock", lib.Selected!.Mod.Id);
        Assert.True(lib.TakeReveal());
        lib.ClearFilters();
        lib.Update(snap, facts);
        Assert.Equal("flame-altars", lib.Selected!.Mod.Id);
        lib.Want(null, "clock");  // "mod:clock" on the default filters
        lib.Update(snap, facts);
        Assert.Equal("clock", lib.Selected!.Mod.Id);
        // a mod the list does not have: the selection stays where the player left it
        lib.Want(null, "nothing");
        lib.Update(snap, facts);
        Assert.Equal("clock", lib.Selected!.Mod.Id);
    }

    /// <summary>A mod Kiln does not load itself but its own loader runs is not shown as Off: an XHL-Core plugin while
    /// XHL-Core started (the catalog says so with no help to act on: ModCatalogTests.Xhl_companions_say_xhl_core_started_when_it_did),
    /// a ShroudForge mod while ShroudForge's own loader runs them ("external": SfiCatalog). A mod that is not loaded for
    /// another reason says "Not loaded" (the catalog's word), listed with the Off ones; "Off" is a switched-off mod.</summary>
    [Fact]
    public void ModsTheirOwnLoaderRunsAreNotShownOff()
    {
        var core = Fixture.Mod("xhl", "chest", "Remote Chest", ModRunState.NotLoaded,
            reason: "Placed in the game's mods folder for XHL-Core. XHL-Core started with the game, and it loads this plugin itself, not Kiln.") with { Word = "placed" };
        Assert.Equal(ModPackageState.On, ModsRules.StateOf(core, false));
        Assert.Equal(ModPackageState.On, ModsRules.StateOf(core with { Word = "found", Source = "folder" }, false));
        var noCore = core with { Help = "Requires XHL-Core: only that separately installed host loads it." };
        Assert.Equal(ModPackageState.NotLoaded, ModsRules.StateOf(noCore, false));
        Assert.Equal(ModPackageState.Error, ModsRules.StateOf(core with { Missing = true }, false));
        Assert.Equal(ModPackageState.Off, ModsRules.StateOf(core with { State = ModRunState.Disabled }, false));
        var external = Fixture.Mod("shroudforge", "satchel", "Satchel", ModRunState.NotLoaded) with { Word = "external" };
        Assert.Equal(ModPackageState.On, ModsRules.StateOf(external, false));
        var otherSide = Fixture.Mod("shroudforge", "s", "S", ModRunState.NotLoaded) with { Word = "other side" };
        Assert.Equal(ModPackageState.NotLoaded, ModsRules.StateOf(otherSide, false));
        Assert.Equal(("Not loaded", UiTone.Neutral), ModsRules.Badge(ModPackageState.NotLoaded, null));
        Assert.True(ModsRules.InTab(ModPackageState.NotLoaded, ModsStateTab.Off));
        Assert.False(ModsRules.InTab(ModPackageState.NotLoaded, ModsStateTab.On));

        var lib = new ModsLibrary();
        lib.SetFilters("", ModsEngine.All, ModsStateTab.On);
        lib.Update(Fixture.Snap(core, noCore with { Id = "lone" }, external, otherSide), new FakeFacts());
        Assert.Equal(["chest", "satchel"], Ids(lib));
        Assert.All(lib.Rows, r => Assert.Equal("On", r.Badge));
    }

    /// <summary>Names and versions come from mods' own manifests: shown as one plain line (no line breaks, control or
    /// direction characters), bounded, never empty; "%" and "##" are only text.</summary>
    [Fact]
    public void ManifestNamesAndVersionsAreShownAsPlainBoundedLines()
    {
        var evil = Fixture.Mod("kiln", "evil", "Evil\r\nName\u0007\twith‮ tabs " + new string('w', 2000), version: "1.0\n" + new string('9', 500));
        var name = ModsRules.DisplayName(evil);
        Assert.StartsWith("Evil Name with tabs ww", name);
        Assert.True(name.Length <= ModsRules.MaxName + 1, name.Length.ToString());
        Assert.DoesNotContain(name, c => char.IsControl(c) || c == '‮');
        var version = ModsRules.VersionText(evil);
        Assert.StartsWith("1.0 999", version);
        Assert.True(version.Length <= ModsRules.MaxVersion + 1, version.Length.ToString());
        Assert.Equal("100% ##fun %s", ModsRules.DisplayName(Fixture.Mod("kiln", "x", "100% ##fun %s")));
        // a mod's menu entry naming Kiln's main action: never ImGui's id syntax, one line
        Assert.Equal("Open # # # #x", ModsRules.ButtonWords("Open ####x"));
        Assert.Equal("Open # #x ledger", ModsRules.ButtonWords("Open ##x\nledger"));
        Assert.DoesNotContain("##", ModsRules.ButtonWords("a###b##c#####"));
        Assert.Equal("?", ModsRules.DisplayName(Fixture.Mod("kiln", "", "\u0007 \n")));
        Assert.Equal("Fallback", ModsRules.DisplayName(Fixture.Mod("kiln", "fallback", "\n\u0001")));  // nothing left: the id in words
        var lib = new ModsLibrary();
        lib.Update(Fixture.Snap(evil), new FakeFacts());
        Assert.Equal(version, lib.Rows[0].Version);
        Assert.Equal(name, lib.Rows[0].Title);
    }

    [Fact]
    public void TheKilnModsNamesAreASet()
    {
        var (lib, _, _) = Make();
        Assert.Contains("Flame Altars", lib.KilnNames);
        Assert.Contains("Workshop Orders", lib.KilnNames);
        Assert.DoesNotContain("Lantern Keeper", lib.KilnNames);
    }

    [Fact]
    public void ThePlayersChoiceEndsAnOpensWish()
    {
        var lib = new ModsLibrary();
        var facts = new FakeFacts();
        lib.Want("shroudforge", "satchel");
        lib.SetFilters("altars", ModsEngine.All, ModsStateTab.All);
        lib.Update(Fixture.Snap(Altars, Satchel), facts);
        Assert.Equal("flame-altars", lib.Selected!.Mod.Id);
    }

    [Fact]
    public void FortySixModsAndThePlatesRange()
    {
        var snap = Fixture.FortySix(out var facts);
        var lib = new ModsLibrary();
        lib.Update(snap, facts);
        Assert.Equal(46, lib.Rows.Count);
        // plate 15: rows 12-19 intersect the viewport (0-based 11..18), Lantern Keeper (row 15) selected
        Assert.Equal("12–19 of 46", ModsRules.RangeText(11, 18, lib.Rows.Count));
        Assert.Equal("1–7 of 46", ModsRules.RangeText(0, 6, 46));  // plate 01
        Assert.Equal("0 of 46", ModsRules.RangeText(-1, -1, 46));
        Assert.Equal("0 of 0", ModsRules.RangeText(-1, -1, 0));
        Assert.Equal("46–46 of 46", ModsRules.RangeText(45, 50, 46));  // never past the count
        lib.SetFilters("greyhaven", ModsEngine.All, ModsStateTab.All);
        lib.Update(snap, facts);
        Assert.Equal("1–1 of 1", ModsRules.RangeText(0, 0, lib.Rows.Count));
    }

    [Fact]
    public void TargetsAndRestart()
    {
        Assert.True(ModsRules.TryParseTarget("engine:shroudforge;mod:sf-id", out var e, out var m));
        Assert.Equal(("shroudforge", "sf-id"), (e, m));
        Assert.True(ModsRules.TryParseTarget("mod:flame-altars", out e, out m));
        Assert.Equal((null, "flame-altars"), (e, m));
        Assert.True(ModsRules.TryParseTarget("engine:eml", out e, out m));
        Assert.Equal(("eml", null), (e, m));
        Assert.False(ModsRules.TryParseTarget("owner:kiln", out _, out _));
        Assert.False(ModsRules.TryParseTarget("", out _, out _));
        Assert.False(ModsRules.TryParseTarget("engine:", out _, out _));

        ConfigEntry Entry(string path, object? value, object? file, bool restart) =>
            new(path, "int", null, 0, value, file, null, null, [], restart, false);
        var pending = ModsRules.RestartPending([
            ("flame-altars", [Entry("radius", 160, 200, true)]),
            ("hearth", [Entry("limit", 5, 6, false)]),          // live: applies now, no restart
            ("dye-ledger", [Entry("size", 3, 3, true)]),        // saved = running
        ]);
        Assert.Equal(["flame-altars"], pending);
    }
}

public sealed class DetailTests
{
    private static ModDetail For(CatalogMod m, ModAbout? about = null, CatalogSnapshot? snap = null, IReadOnlyList<GameMenuRow>? entries = null,
        bool settings = false, bool? switchOn = null, bool raw = false, bool restart = false, SfiWarning? dns = null)
    {
        var facts = new FakeFacts();
        if (about is not null) facts.Abouts[m.Id] = about;
        if (restart) facts.Restart.Add(m.Id);
        if (dns is not null) facts.Warnings[m.Id] = dns;
        var s = snap ?? Fixture.Snap(m);
        var lib = new ModsLibrary();
        lib.Update(s, facts);
        var row = lib.Rows.Single(r => r.Mod.Id == m.Id);
        return ModDetail.For(row, facts.About(m), new ModDetailFacts("client", s, entries ?? [], settings, switchOn, raw));
    }

    /// <summary>"Copy path" puts the mod's whole place on the clipboard (a folder; the file of a mod that is one DLL),
    /// says "Copied" for a moment for that mod only, "Could not copy" when the clipboard refused, and nothing when no
    /// place is known.</summary>
    [Fact]
    public void CopyPathPutsTheWholePathOnTheClipboard()
    {
        var folder = @"C:\Program Files (x86)\Steam\steamapps\common\Enshrouded\kiln\mods\a-mod-with-a-long-folder-name-that-wraps";
        var m = Fixture.Mod("kiln", "flame-altars", "Flame Altars", folder: folder);
        var dll = Fixture.Mod("xhl", "orchard", "Orchard", folder: @"C:\game\xhl\mods\Orchard.dll");
        var none = Fixture.Mod("kiln", "nowhere", "Nowhere");
        var lib = new ModsLibrary();
        lib.Update(Fixture.Snap(m, dll, none), new FakeFacts());
        ModsRow row = lib.Rows.First(r => r.Mod.Id == m.Id), dllRow = lib.Rows.First(r => r.Mod.Id == dll.Id), noneRow = lib.Rows.First(r => r.Mod.Id == none.Id);
        var copied = new List<string>();
        var ok = true;
        long now = 10_000;
        var page = new PageMods { CopyText = t => { copied.Add(t); return ok; }, NowMs = () => now };

        Assert.Equal(folder, For(m).Path);
        Assert.False(page.CopiedLately(row));
        Assert.True(page.CopyPath(row, For(m)));
        Assert.Equal([folder], copied);
        Assert.True(page.CopiedLately(row));
        Assert.False(page.CopiedLately(dllRow));  // the other mod's line still offers the copy
        now += PageMods.CopiedMs;
        Assert.False(page.CopiedLately(row));

        Assert.True(page.CopyPath(dllRow, For(dll)));  // one DLL: the file's name with it
        Assert.EndsWith("Orchard.dll", copied[^1]);

        Assert.Null(For(none).Path);
        Assert.False(page.CopyPath(noneRow, For(none)));
        Assert.Equal(2, copied.Count);

        ok = false;  // the clipboard refused: the line says so for a moment, and never "Copied"
        now += 60_000;
        Assert.False(page.CopyFailedLately(row));
        Assert.False(page.CopyPath(row, For(m)));
        Assert.False(page.CopiedLately(row));
        Assert.True(page.CopyFailedLately(row));
        Assert.False(page.CopyFailedLately(dllRow));
        now += PageMods.CopiedMs;
        Assert.False(page.CopyFailedLately(row));
        ok = true;  // and a copy that works after it says "Copied" again
        Assert.True(page.CopyPath(row, For(m)));
        Assert.True(page.CopiedLately(row));
        Assert.False(page.CopyFailedLately(row));
    }

    [Fact]
    public void AKilnModWithItsAuthorDescriptionAndLoadOrder()
    {
        var m = Fixture.Mod("kiln", "flame-altars", "Flame Altars", load: 0, version: "1.4.2", side: "both", folder: "/game/kiln/mods/flame-altars");
        var d = For(m, new ModAbout("Iona Vale", "Keep a ledger of your Flame Altars."), settings: true);
        Assert.Equal("Kiln mod", d.Caption);
        Assert.Equal("Flame Altars", d.Title);
        Assert.Equal("By Iona Vale   ·   Version 1.4.2", d.Byline);
        Assert.Equal("Keep a ledger of your Flame Altars.", d.Description);
        Assert.Equal(("On", UiTone.Ok), (d.Badge, d.Tone));
        Assert.Null(d.Problem);
        Assert.Equal([("Runs on", "Game and server"), ("Load order", "Position 1")], d.Pairs);
        Assert.Equal(ModPrimaryAction.Installation, d.Primary);
        Assert.Equal("View installation", d.PrimaryLabel);
        Assert.False(d.InstallationAction);  // the main action already is it
        Assert.True(d.Settings);
        // the ids and paths only on demand: they are in Raw, which the page shows when asked
        Assert.Contains(("Mod id", "flame-altars"), d.Raw);
        Assert.Contains(("Folder", "/game/kiln/mods/flame-altars"), d.Raw);
        Assert.DoesNotContain(d.Pairs, p => p.Value.Contains("flame-altars"));
        Assert.Equal(ModCatalog.EngineAbout("kiln"), d.EngineNotes);
        Assert.Equal("Hide installation", For(m, raw: true).PrimaryLabel);
    }

    [Fact]
    public void AFailedKilnModNamesItsMissingRequirement()
    {
        var m = Fixture.Mod("kiln", "workshop-orders", "Workshop Orders", ModRunState.Failed, version: "0.9.5", side: "server",
            reason: "Needs Workshop Library 1.0 or newer, which is not installed.", help: "Install it in the Kiln launcher.",
            deps: [new ModDependency("kiln", "*", false), new ModDependency("workshop-library", ">=1.0", false), new ModDependency("extras", "*", true)]);
        var d = For(m);
        Assert.Equal(("Error", UiTone.Bad), (d.Badge, d.Tone));
        Assert.Equal("Needs Workshop Library 1.0 or newer, which is not installed.", d.Problem);
        Assert.Equal("Install it in the Kiln launcher.", d.Help);
        Assert.Equal(UiTone.Bad, d.ProblemTone);
        Assert.Equal([("Runs on", "Your world only"), ("Missing requirement", "Workshop Library")], d.Pairs);
        Assert.Equal("View error", d.PrimaryLabel);
        Assert.Equal("Version 0.9.5", d.Byline);  // no author known
        Assert.Equal(3, d.Needs.Count);
        Assert.Equal(UiTone.Bad, d.Needs[1].Tone);
        Assert.Equal(UiTone.Info, d.Needs[2].Tone);  // optional and absent: not an error
        Assert.Contains("Workshop Library", d.Needs[1].Text);
        // a failure without a reason still says so
        Assert.Equal("This mod did not load.", For(Fixture.Mod("kiln", "x", "X", ModRunState.Failed)).Problem);
    }

    [Fact]
    public void ADependencyThatIsInstalledShowsItsName()
    {
        var lib = Fixture.Mod("kiln", "workshop-library", "Workshop Library", ModRunState.Disabled);
        var m = Fixture.Mod("kiln", "orders", "Orders", ModRunState.Failed, deps: [new ModDependency("workshop-library", "*", false)]);
        var d = For(m, snap: Fixture.Snap(m, lib));
        Assert.Contains(("Missing requirement", "Workshop Library"), d.Pairs);
        Assert.Equal("Workshop Library: missing", d.Needs[0].Text);
    }

    [Fact]
    public void AShroudForgePackagesMainActionIsItsSwitch()
    {
        var m = Fixture.Mod("shroudforge", "satchel", "Wayfarer's Satchel", ModRunState.Disabled, version: "1.0.6", side: "client");
        var d = For(m, new ModAbout("Fern & Flint", "Group supplies for the road."), switchOn: false);
        Assert.Equal("ShroudForge mod", d.Caption);
        Assert.Equal(("Off", UiTone.Neutral), (d.Badge, d.Tone));
        Assert.Equal(ModPrimaryAction.Enable, d.Primary);
        Assert.Equal("Enable mod", d.PrimaryLabel);
        Assert.True(d.InstallationAction);
        Assert.Equal("View installation", d.InstallationLabel);
        Assert.Equal([("Runs on", "Game only")], d.Pairs);  // no load order outside Kiln's own mods
        Assert.False(d.Settings);
        var on = For(m with { State = ModRunState.Loaded }, switchOn: true);
        Assert.Equal((ModPrimaryAction.Disable, "Disable mod"), (on.Primary, on.PrimaryLabel));
        // no switch here (not read yet, a Library copy): the installation
        Assert.Equal(ModPrimaryAction.Installation, For(m, switchOn: null).Primary);
    }

    private static EmfFacts Emf(bool enabled = true, bool offInProfile = false, params string[] needs) => new("/cfg", enabled, offInProfile, needs);

    /// <summary>An EMF mod's switch (12-06, Nexus 301: EMF's own Mods tab is gone under Kiln): ShroudForge's Enable / Disable,
    /// saved in kiln-emf's ini for the next start. A drop-in of emf/mods and a profile entry that is on get the working
    /// switch; one the launcher's profile has off shows it disabled and says where to turn it on.</summary>
    [Fact]
    public void AnEmfModsMainActionIsItsSwitch()
    {
        var next = ("Switching it on or off takes effect at the next game start.", UiTone.Neutral);
        var drop = Fixture.Mod("emf", "loose", "Loose", ModRunState.Disabled) with { Emf = Emf(false) };
        var d = For(drop, switchOn: false);
        Assert.Equal((ModPrimaryAction.Enable, "Enable mod", false), (d.Primary, d.PrimaryLabel, d.PrimaryDisabled));
        Assert.True(d.InstallationAction);
        Assert.Equal([next], d.SwitchNotes);

        var on = Fixture.Mod("emf", "kill_counter", "Kill Counter") with { Emf = Emf(true, false, "lua") };
        d = For(on, switchOn: true);
        Assert.Equal((ModPrimaryAction.Disable, "Disable mod", false), (d.Primary, d.PrimaryLabel, d.PrimaryDisabled));
        Assert.Equal([next], d.SwitchNotes);

        var off = Fixture.Mod("emf", "bounty", "Bounty", ModRunState.Disabled) with { Emf = Emf(false, true) };
        d = For(off, switchOn: false);
        Assert.Equal((ModPrimaryAction.Enable, "Enable mod", true), (d.Primary, d.PrimaryLabel, d.PrimaryDisabled));
        Assert.Equal([("Switched off in the profile: turn it on in the Kiln launcher (Profiles)", UiTone.Warn)], d.SwitchNotes);

        // its ini not read yet, or a kiln-emf that names no config folder: the installation, no switch
        Assert.Equal(ModPrimaryAction.Installation, For(drop, switchOn: null).Primary);
        Assert.Equal(ModPrimaryAction.Installation, For(drop with { Emf = null }, switchOn: false).Primary);
        Assert.Empty(For(drop with { Emf = null }, switchOn: false).SwitchNotes);
        Assert.Equal(ModPrimaryAction.Installation, For(drop with { Id = "../loose" }, switchOn: false).Primary);
    }

    /// <summary>EMF's Lua host and other mods that mods need: one line names the mods that stop with it (switched on, needing
    /// it directly or through another), not a question.</summary>
    [Fact]
    public void SwitchingOffEmfsLuaHostNamesTheModsThatStopWithIt()
    {
        var lua = Fixture.Mod("emf", "lua", "Lua") with { Emf = Emf() };
        var kc = Fixture.Mod("emf", "kill_counter", "Kill Counter") with { Emf = Emf(true, false, "lua") };
        var surge = Fixture.Mod("emf", "infested_elixir_wells", "Shroudsurge") with { Emf = Emf(true, false, "LUA") };
        var extras = Fixture.Mod("emf", "kc_extras", "Kill Counter Extras") with { Emf = Emf(true, false, "kill_counter") };
        var bounty = Fixture.Mod("emf", "bounty", "Bounty", ModRunState.Disabled) with { Emf = Emf(false, false, "lua") };
        var kiln = Fixture.Mod("kiln", "lua-tools", "Lua Tools", deps: [new ModDependency("lua", "*", false)]);
        var snap = Fixture.Snap(lua, kc, surge, extras, bounty, kiln);
        var d = For(lua, snap: snap, switchOn: true);
        Assert.Equal(2, d.SwitchNotes.Count);
        Assert.Equal(("Mods that need it stop when it is off: Kill Counter, Shroudsurge, Kill Counter Extras", UiTone.Warn), d.SwitchNotes[1]);
        Assert.Equal(d.SwitchNotes, For(lua, snap: snap, switchOn: false).SwitchNotes);  // said while it is off too
        Assert.Single(For(surge, snap: snap, switchOn: true).SwitchNotes);  // nothing needs it
    }

    [Fact]
    public void AModsOwnMenuEntryIsItsMainAction()
    {
        var m = Fixture.Mod("kiln", "flame-altars", "Flame Altars", load: 0);
        GameMenuRow e1 = new(7, MenuLocation.PauseMenu, "Open altar ledger", "Flame Altars", true, false),
            e2 = new(8, MenuLocation.PauseMenu, "Pin nearest altar", "Flame Altars", false, false);
        var d = For(m, entries: [e1, e2], settings: true);
        Assert.Equal(ModPrimaryAction.MenuEntry, d.Primary);
        Assert.Equal("Open altar ledger", d.PrimaryLabel);
        Assert.Same(e1, d.PrimaryEntry);
        Assert.Equal([e2], d.MoreEntries);
        Assert.True(d.InstallationAction);
        Assert.True(d.Settings);
    }

    /// <summary>A manifest's "url" is the mod's own page in its detail: an https link only, named "View on Nexus Mods"
    /// for Nexus and by its host for any other site; the byline stays, and a mod without one has no line.</summary>
    [Fact]
    public void AManifestsUrlIsTheModsPageInItsDetail()
    {
        var nexus = ModAboutCache.Parse(Encoding.UTF8.GetBytes(
            """{"authors": ["GreeneyeDS"], "url": "https://www.nexusmods.com/enshrouded/mods/220"}"""));
        Assert.Equal("https://www.nexusmods.com/enshrouded/mods/220", nexus.Url);
        var m = Fixture.Mod("kiln", "worst-map", "The Worst Map Mod", version: "1.3.73");
        var d = For(m, nexus);
        Assert.Equal("By GreeneyeDS   ·   Version 1.3.73", d.Byline);
        Assert.Equal(("https://www.nexusmods.com/enshrouded/mods/220", "View on Nexus Mods"), (d.Homepage, d.HomepageLabel));
        Assert.Equal("Open github.com", For(m, new ModAbout("", "", "https://github.com/someone/a-mod")).HomepageLabel);
        Assert.Equal("Open notnexusmods.com", ModDetail.HomepageWords("https://notnexusmods.com/enshrouded/mods/220"));

        // a link alone is something to show; nothing else of the manifest is needed
        Assert.Equal(new ModAbout("", "", "https://example.org/mod"), ModAboutCache.Parse(Encoding.UTF8.GetBytes("""{"url": " https://example.org/mod "}""")));
        // not https, not absolute, a user name, a space, a control character, too long, not a string: no link
        foreach (var bad in new[]
        {
            "\"http://example.org/mod\"", "\"file:///C:/Windows/notepad.exe\"", "\"javascript:alert(1)\"", "\"www.nexusmods.com/enshrouded/mods/220\"",
            "\"https://user:pw@example.org/\"", "\"https://example.org/a b\"", "\"https://example.org/a\u0007\"", "\"https://example.org/a\u202Eb\"",
            "\"https://example.org\\a\"", "\"https://example.org/" + new string('a', ModAboutCache.MaxUrl) + "\"", "42", "\"\"",
        })
            Assert.Equal("", ModAboutCache.Parse(Encoding.UTF8.GetBytes("{\"author\": \"A\", \"url\": " + bad + "}")).Url);

        var none = For(m, new ModAbout("GreeneyeDS", ""));
        Assert.Null(none.Homepage);
        Assert.Equal("", none.HomepageLabel);

        var opened = new List<string>();
        var page = new PageMods { OpenUrl = url => { opened.Add(url); return true; } };
        Assert.True(page.OpenHomepage(d));
        Assert.False(page.OpenHomepage(none));
        Assert.Equal(["https://www.nexusmods.com/enshrouded/mods/220"], opened);
    }

    [Fact]
    public void AnEngineWithoutAManifestDescribesItself()
    {
        var m = Fixture.Mod("set", "tweaks", "tweaks", version: "");
        var d = For(m, ModAbout.None);
        Assert.Equal("SET mod", d.Caption);
        Assert.Equal("Tweaks", d.Title);  // an id-only name in words
        Assert.Equal("", d.Byline);
        Assert.Equal(ModCatalog.EngineAbout("set"), d.Description);
        Assert.Empty(d.Pairs);
        Assert.Equal("Native DLL mod", For(Fixture.Mod("native", "n", "N")).Caption);
        // the engine's own note this start goes with the ids and paths
        var xhl = Fixture.Mod("xhl", "garden", "Garden Rows", ModRunState.NotLoaded);
        var snap = Fixture.Snap(xhl) with { Engines = [new CatalogEngine { Kind = "xhl", Name = "XHL", Note = "XHL-Core is not installed." }] };
        Assert.Equal(ModCatalog.EngineAbout("xhl") + " XHL-Core is not installed.", For(xhl, snap: snap).EngineNotes);
    }

    [Fact]
    public void ProblemsAndRestartsAreSaidFirst()
    {
        var waiting = For(Fixture.Mod("kiln", "w", "W", ModRunState.Waiting, reason: "Loads with your world."));
        Assert.Equal(("Loads with your world.", UiTone.Info), (waiting.Problem, waiting.ProblemTone));
        Assert.Equal(("On", UiTone.Ok), (waiting.Badge, waiting.Tone));
        var warn = For(Fixture.Mod("shroudforge", "s", "S", reason: "Its last change did not apply.", warn: true));
        Assert.Equal(UiTone.Warn, warn.ProblemTone);
        var restart = For(Fixture.Mod("kiln", "r", "R", load: 2), restart: true);
        Assert.Equal(("Needs restart", UiTone.Warn), (restart.Badge, restart.Tone));
        Assert.Null(restart.Problem);  // the badge says it (plate 01): no box
        var helpOnly = For(Fixture.Mod("kiln", "h", "H", ModRunState.Disabled, help: "Turn it on in the launcher."));
        Assert.Equal("", helpOnly.Problem);
        Assert.Equal("Turn it on in the launcher.", helpOnly.Help);
        var dns = new SfiWarning("p", "P", true, SfiPresence.NotApplied, false, 1, "Off this start.");
        Assert.Same(dns, For(Fixture.Mod("shroudforge", "p", "P", ModRunState.Disabled), dns: dns).DoNotSave);
    }
}

public sealed class AboutTests
{
    private static ModAbout Parse(string json) => ModAboutCache.Parse(Encoding.UTF8.GetBytes(json));

    [Fact]
    public void ManifestsGiveAuthorsAndDescription()
    {
        Assert.Equal(new ModAbout("Iona Vale", "A ledger."), Parse("""{"authors": ["Iona Vale"], "description": "A ledger."}"""));
        Assert.Equal(new ModAbout("Ash, Iron", ""), Parse("""{"authors": ["Ash", " ", "Iron", 3]}"""));
        Assert.Equal(new ModAbout("Kestrel", ""), Parse("""{"authors": "Kestrel"}"""));
        Assert.Equal(new ModAbout("Rowan", ""), Parse("""{"author": "Rowan"}"""));
        Assert.Equal(new ModAbout("Two", "x"), Parse("""{"authors": ["Two"], "author": "One", "description": "x"}"""));
        // comments, trailing commas and a byte order mark, as Windows editors and mod authors write them
        var bom = new byte[] { 0xEF, 0xBB, 0xBF }.Concat(Encoding.UTF8.GetBytes("{ // hi\n \"author\": \"Linden\", }")).ToArray();
        Assert.Equal(new ModAbout("Linden", ""), ModAboutCache.Parse(bom));
        Assert.Same(ModAbout.None, Parse("[1, 2]"));
        Assert.Same(ModAbout.None, Parse("{ broken"));
        Assert.Same(ModAbout.None, Parse("""{"name": "x"}"""));
        Assert.Same(ModAbout.None, Parse("""{"description": "\ud83d"}"""));  // a lone surrogate: nothing to show
    }

    [Fact]
    public void TextIsCleanedAndBounded()
    {
        var d = Parse("{\"description\": \"Line one\\t  goes\\r\\n\\n\\n\\nLine two\\u0007.\"}");
        Assert.Equal("Line one goes\n\nLine two.", d.Description);
        var a = Parse("{\"authors\": [\"A\\nB\"]}");
        Assert.Equal("A B", a.Authors);
        var longText = new string('x', 5000);
        Assert.Equal(ModAboutCache.MaxDescription, Parse($"{{\"description\": \"{longText}\"}}").Description.Length);
        Assert.Equal(ModAboutCache.MaxAuthors, Parse($"{{\"author\": \"{longText}\"}}").Authors.Length);
        // direction overrides and invisible format characters out (they would turn or hide the rest of the line)
        Assert.Equal("AB C", Parse("{\"author\": \"A\\u202EB\\u200B \\u2066C\"}").Authors);
    }

    /// <summary>A manifest read that throws on the worker (a reader Kiln did not expect to fail) leaves the mod with
    /// nothing to show, once: the page goes on, and the mod is not read again every refresh.</summary>
    [Fact]
    public void AReadThatThrowsOnTheWorkerLeavesNothingToShow()
    {
        var reads = 0;
        var cache = new ModAboutCache((_, _) =>
        {
            Interlocked.Increment(ref reads);
            throw new InvalidOperationException("boom");
        });
        var m = Fixture.Mod("kiln", "a", "A", folder: Path.GetTempPath());
        cache.Want([m]);
        cache.WaitForReads();
        Assert.Same(ModAbout.None, cache.Get(m));
        cache.Want([m]);
        cache.WaitForReads();
        Assert.Equal(1, reads);
    }

    /// <summary>A manifest larger than the bound is not read (a corrupt or huge file never stalls the worker).</summary>
    [Fact]
    public void AHugeManifestIsNotRead()
    {
        var dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "kiln-modabout-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var big = "{\"author\": \"Big\", \"description\": \"" + new string('x', ModAboutCache.MaxBytes) + "\"}";
            File.WriteAllText(Path.Combine(dir, "kiln.mod.json"), big);
            Assert.Same(ModAbout.None, ModAboutCache.Read("kiln", dir));
            File.WriteAllText(Path.Combine(dir, "kiln.mod.json"), "{\"author\": \"Small\"}");
            Assert.Equal("Small", ModAboutCache.Read("kiln", dir).Authors);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    [Fact]
    public void TheCacheReadsOnAWorkerOncePerMod()
    {
        var root = Path.Combine(Path.GetTempPath(), "kiln-modabout-" + Guid.NewGuid().ToString("N"));
        try
        {
            var kiln = Directory.CreateDirectory(Path.Combine(root, "altars")).FullName;
            File.WriteAllText(Path.Combine(kiln, "kiln.mod.json"), """{"id": "altars", "authors": ["Iona Vale"], "description": "Ledger."}""");
            var sf = Directory.CreateDirectory(Path.Combine(root, "satchel")).FullName;
            File.WriteAllText(Path.Combine(sf, "mod.json"), """{"id": "satchel", "author": "Fern & Flint"}""");
            var reads = 0;
            var cache = new ModAboutCache((e, f) =>
            {
                Interlocked.Increment(ref reads);
                return ModAboutCache.Read(e, f);
            });
            CatalogMod a = Fixture.Mod("kiln", "altars", "Altars", folder: kiln), s = Fixture.Mod("shroudforge", "satchel", "Satchel", folder: sf),
                set = Fixture.Mod("set", "t", "T", folder: root), nofolder = Fixture.Mod("kiln", "n", "N");
            Assert.Null(cache.Get(a));  // not read yet
            Assert.Same(ModAbout.None, cache.Get(set));  // SET has no manifest Kiln reads here
            Assert.Same(ModAbout.None, cache.Get(nofolder));
            var stamp = cache.Stamp;
            cache.Want([a, s, set, nofolder, a]);
            cache.WaitForReads();
            Assert.Equal(new ModAbout("Iona Vale", "Ledger."), cache.Get(a));
            Assert.Equal(new ModAbout("Fern & Flint", ""), cache.Get(s));
            Assert.NotEqual(stamp, cache.Stamp);
            Assert.Equal(2, reads);
            cache.Want([a, s]);  // known: nothing read again
            cache.WaitForReads();
            Assert.Equal(2, reads);
            Assert.Same(ModAbout.None, ModAboutCache.Read("eml", Path.Combine(root, "missing")));
        }
        finally
        {
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
    }

    /// <summary>A manifest written again while the game runs (a mod reload, an author editing it) is read again at the
    /// next refresh, and only that one: the page shows the new authors and description without a game restart.</summary>
    [Fact]
    public void ARefreshReadsAManifestAgainWhenTheFileChanged()
    {
        var root = Path.Combine(Path.GetTempPath(), "kiln-modabout-" + Guid.NewGuid().ToString("N"));
        try
        {
            var kiln = Directory.CreateDirectory(Path.Combine(root, "altars")).FullName;
            var manifest = Path.Combine(kiln, "kiln.mod.json");
            File.WriteAllText(manifest, """{"id": "altars", "authors": ["Iona Vale"], "description": "Ledger."}""");
            var sf = Directory.CreateDirectory(Path.Combine(root, "satchel")).FullName;
            File.WriteAllText(Path.Combine(sf, "mod.json"), """{"id": "satchel", "author": "Fern & Flint"}""");
            var late = Directory.CreateDirectory(Path.Combine(root, "late")).FullName;
            var reads = 0;
            var cache = new ModAboutCache((e, f) =>
            {
                Interlocked.Increment(ref reads);
                return ModAboutCache.Read(e, f);
            });
            CatalogMod a = Fixture.Mod("kiln", "altars", "Altars", folder: kiln), s = Fixture.Mod("shroudforge", "satchel", "Satchel", folder: sf),
                l = Fixture.Mod("eml", "late", "Late", folder: late);
            cache.Refresh();  // nothing known yet: a refresh reads nothing (Want does)
            cache.WaitForReads();
            Assert.Equal(0, reads);
            cache.Want([a, s, l]);
            cache.WaitForReads();
            Assert.Equal(3, reads);
            Assert.Same(ModAbout.None, cache.Get(l));
            var stamp = cache.Stamp;
            cache.Refresh();  // no file changed: nothing read, nothing rebuilt
            cache.WaitForReads();
            Assert.Equal(3, reads);
            Assert.Equal(stamp, cache.Stamp);

            File.WriteAllText(manifest, """{"id": "altars", "authors": ["Iona Vale"], "description": "A ledger of every altar."}""");
            File.WriteAllText(Path.Combine(late, "mod.json"), """{"id": "late", "author": "Wren"}""");  // a manifest that came later
            cache.Refresh();
            cache.WaitForReads();
            Assert.Equal(new ModAbout("Iona Vale", "A ledger of every altar."), cache.Get(a));
            Assert.Equal(new ModAbout("Wren", ""), cache.Get(l));
            Assert.Equal(new ModAbout("Fern & Flint", ""), cache.Get(s));
            Assert.Equal(5, reads);
            Assert.NotEqual(stamp, cache.Stamp);

            stamp = cache.Stamp;
            File.Delete(manifest);  // gone: the last readable words stay, and the detail says the file is missing
            cache.Refresh();
            cache.WaitForReads();
            Assert.Equal(new ModAbout("Iona Vale", "A ledger of every altar."), cache.Get(a));
            Assert.Equal(ModAboutFailureKind.Missing, cache.Failure(a)?.Kind);
            Assert.NotEqual(stamp, cache.Stamp);
        }
        finally
        {
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
    }
}

public sealed class PagePlumbingTests
{
    [Fact]
    public void TheModsPageIsPluggedIntoTheShell()
    {
        var page = KilnShell.Provided(ShellSection.Mods);
        Assert.IsType<PageMods>(page);
        Assert.Same(page, KilnShell.PageFor(ShellSection.Mods));
        Assert.Equal(ShellSection.Mods, page.Section);
        Assert.Equal(0, page.Badge);
    }

    [Fact]
    public void ItsHintsFollowTheDevice()
    {
        var page = new PageMods();
        var ctx = new ShellPageContext(new ShellNav());
        var list = new ShellHintList();
        page.Hints(list, ctx);
        // without kiln.ui.widgets (no game here) it is today's page's: Search and Scroll
        Assert.Equal([ShellHintAction.Search, ShellHintAction.Scroll], list.Items.Select(h => h.Action));
    }

    [Fact]
    public void ItKnowsTheEngineAndModTargets()
    {
        var page = new PageMods();
        var ctx = new ShellPageContext(new ShellNav());
        Assert.False(page.Open("owner:kiln", ctx));
        Assert.True(page.Open("engine:shroudforge;mod:satchel", ctx));
        ModManagerHost.Page.CancelRequest();  // without widgets today's page took it: leave nothing pending for other tests
    }
}

/// <summary>ShroudForge's key (F9) with the redesign's Mods page in the shell: it opens the shell on Mods with the ShroudForge
/// filter, closes it while that is what the page shows, and switches to it while the page shows another filter (the old
/// page's filter no longer follows the shell's Mods page: the page answers for itself, PageMods.Shows).</summary>
[Collection(UiSerial.Name)]
public sealed class ShroudForgeKeyTests : IDisposable
{
    private readonly IKilnBackend _previous;
    private readonly PageMods _page = (PageMods)KilnShell.Provided(ShellSection.Mods)!;

    public ShroudForgeKeyTests()
    {
        _previous = Backend.Current;
        FakeUiTable.Install();
        Backend.Current = new FakeUiTable.Backend();
        UiNative.ResetForTests();
        ModManagerHost.Page.CancelRequest();
        _page.DrewForTests();
    }

    public void Dispose()
    {
        _page.DrewForTests(false);
        _page.Library.ClearFilters();
        ModManagerHost.Page.CancelRequest();
        KilnShell.ResetForTests();
        Backend.Current = _previous;
        UiNative.ResetForTests();
        FakeUiTable.Free();
    }

    // the shell takes the key's request to its Mods page (KilnShell.TakeRequests -> PageMods.Open)
    private void ShellTakesRequest()
    {
        KilnShell.SetForTests(open: true, section: ShellSection.Mods);
        var t = ModManagerHost.Page.TakeRequestTarget();
        Assert.NotNull(t);
        _page.Library.Want(t.Value.Engine, t.Value.Mod);
    }

    [Fact]
    public void F9_opens_on_ShroudForge_closes_while_it_shows_and_switches_from_another_filter()
    {
        ShroudForgeMenu.Toggle();
        Assert.True(FakeUiTable.MenuOpen);
        ShellTakesRequest();
        Assert.Equal(ModsEngine.ShroudForge, _page.Library.Engine);
        Assert.True(PageMods.Shows("shroudforge"));
        ShroudForgeMenu.Toggle();  // it shows ShroudForge: the press closes
        Assert.False(FakeUiTable.MenuOpen);

        // open again, then the player picks All engines: the press switches back to ShroudForge instead of closing
        ShroudForgeMenu.Toggle();
        ShellTakesRequest();
        _page.Library.SetFilters("", ModsEngine.All, ModsStateTab.All);
        Assert.False(PageMods.Shows("shroudforge"));
        ShroudForgeMenu.Toggle();
        Assert.True(FakeUiTable.MenuOpen);
        Assert.Equal("shroudforge", ModManagerHost.Page.PendingRequest);
        ShellTakesRequest();
        Assert.Equal(ModsEngine.ShroudForge, _page.Library.Engine);

        // on another section the press shows ShroudForge, whatever the Mods page showed
        KilnShell.SetForTests(open: true, section: ShellSection.Settings);
        ShroudForgeMenu.Toggle();
        Assert.True(FakeUiTable.MenuOpen);
        Assert.Equal("shroudforge", ModManagerHost.Page.PendingRequest);
    }

    [Fact]
    public void Shell_reset_forgets_the_previous_widget_page_before_the_first_legacy_F9_frame()
    {
        _page.Library.Want("eml", null);
        Assert.False(PageMods.Shows("shroudforge"));
        KilnShell.ResetForTests();
        ShroudForgeMenu.Toggle();
        Assert.True(FakeUiTable.MenuOpen);
        ModManagerHost.Page.TakeRequest();
        ShroudForgeMenu.Toggle();
        Assert.False(FakeUiTable.MenuOpen);
        Assert.Null(PageMods.Shows("shroudforge"));
    }

    [Fact]
    public void Without_the_widgets_todays_page_answers()
    {
        _page.DrewForTests(false);
        Assert.Null(PageMods.Shows("shroudforge"));
        _page.DrewForTests();
        _page.Library.Want("eml", null);
        Assert.False(PageMods.Shows("shroudforge"));
        Assert.True(PageMods.Shows("eml"));
    }
}

/// <summary>The Mods page's Settings button asks the Settings page's one definition (UiEngine.HasSettingsFor): a mod with only
/// an action row (Ui.AddSettingsActions) has settings too, not only a mod with a typed config.</summary>
[Collection(UiSerial.Name)]
public sealed class SettingsButtonTests
{
    [Fact]
    public void AnActionRowAloneGivesTheModItsSettingsButton()
    {
        const string id = "mods-page-actions-only";
        var page = new PageMods();
        Assert.False(page.HasSettings(id));
        using (Kiln.SettingsPageTests.UiApi.AddSettingsActions(id, new UiSettingsActions { Buttons = [new("Apply", () => { })] }))
            Assert.True(page.HasSettings(id));
        Assert.False(page.HasSettings(id));
        Assert.True(page.HasSettings("kiln"));  // Kiln's own settings always
    }

    private static ModsRow Row(string engine, string id) =>
        new(Fixture.Mod(engine, id, id), id, ModPackageState.On, id, "", "", UiTone.Neutral, null, "1.0.0");

    [Fact]
    public void AnEmfModWithSettingsOfItsOwnGetsTheButtonAndOpensItsOwner()
    {
        var page = new PageMods { HasSettings = id => id is "kill_counter" or "kiln" };
        Assert.Equal("kill_counter", page.SettingsOf(Row("emf", "kill_counter")));  // the Settings page's owner id for it
        Assert.Null(page.SettingsOf(Row("emf", "no_settings")));
        Assert.Null(page.SettingsOf(Row("shroudforge", "kill_counter")));  // only Kiln and EMF mods have a form here
        Assert.Equal(SettingsOwners.IdOf("kiln"), page.SettingsOf(Row("kiln", "kiln")));  // "mod:kiln", not the bare id
    }
}

/// <summary>Disable asks Kiln's confirmation in the shell (ConfirmPanel) with words for what it really does, and switches only
/// on the action button; without a surface to ask in it does nothing (never unasked).</summary>
[Collection(UiSerial.Name)]
public sealed class DisableAsksTests : IDisposable
{
    private readonly IKilnBackend _previous = Backend.Current;

    public DisableAsksTests()
    {
        FakeUiTable.Install();
        Backend.Current = new FakeUiTable.Backend();
        UiNative.ResetForTests();
        ConfirmPanel.ResetForTests();
    }

    public void Dispose()
    {
        ConfirmPanel.ResetForTests();
        Backend.Current = _previous;
        UiNative.ResetForTests();
        FakeUiTable.Free();
    }

    [Fact]
    public void DisableSwitchesOnlyOnTheActionButton()
    {
        ConfirmPanel.Observe(ConfirmHost.Shell, shellOpen: true);
        var switched = 0;
        Assert.True(PageMods.AskThen(PageMods.ModAsk.Disable, "Busy Hands", () => switched++));
        Assert.Equal(0, switched);
        var q = ConfirmPanel.Current!.Question;
        Assert.Equal("Disable Busy Hands?", q.Title);
        Assert.StartsWith("Busy Hands is switched off in its own ShroudForge settings.", q.Body);
        Assert.Contains("the launcher sets this switch from the profile", q.Body);
        Assert.Equal(("Keep enabled", "Disable mod"), (q.Safe, q.Act));
        ConfirmPanel.Choose(false);  // Keep enabled
        Assert.Equal(0, switched);
        PageMods.AskThen(PageMods.ModAsk.Disable, "Busy Hands", () => switched++);
        Assert.NotNull(ConfirmPanel.Current);  // the panel shows it (as its frame does), then the player answers
        ConfirmPanel.Choose(true);   // Disable mod
        Assert.Equal(1, switched);
    }

    [Fact]
    public void WithoutAKilnSurfaceNothingIsSwitchedUnasked()
    {
        var switched = 0;
        Assert.False(PageMods.AskThen(PageMods.ModAsk.Disable, "Busy Hands", () => switched++));
        Assert.Equal(0, switched);
        Assert.Equal(0, ConfirmPanel.WaitingForTests);  // and nothing waits to be asked later
        ConfirmPanel.Observe(ConfirmHost.Shell, shellOpen: true);  // the next press, the shell's surface up: asked
        Assert.True(PageMods.AskThen(PageMods.ModAsk.Disable, "Busy Hands", () => switched++));
        Assert.Equal(0, switched);
    }
}

/// <summary>Double-clicking a mod row in the Mods library opens its Settings page (using the same condition and navigation
/// path as the Settings button), while single-clicks, slow clicks, cross-row clicks, mods without settings, modals and
/// keyboard / controller activations only select or leave the route alone.</summary>
[Collection(UiSerial.Name)]
public sealed unsafe class RowDoubleClickTests : IDisposable
{
    private static string? _clickRowKey;
    private static uint _clickResult;
    private static uint _lastResult;
    private static float _lastMinX, _lastMinY, _lastMaxX, _lastMaxY;
    private static int _tabOverride = -1;
    private static uint _tabResult;
    private static float _pointerX = 100, _pointerY = 140;
    private static byte _pointerValid = 1;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Place(float x0, float y0, float x1, float y1) { }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int GetState(WidgetsNative.State* s)
    {
        if (s->Size < (uint)sizeof(WidgetsNative.State)) return 1;
        *s = default;
        s->Size = (uint)sizeof(WidgetsNative.State);
        s->Result = _lastResult;
        s->X0 = _lastMinX;
        s->Y0 = _lastMinY;
        s->X1 = _lastMaxX;
        s->Y1 = _lastMaxY;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int GetInput(WidgetsNative.Input* i) => 1;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SetGlyphs(uint family) => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint Button(NativeStr id, NativeStr label, uint kind, float width, uint flags, NativeStr error)
    {
        _lastResult = 0;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint Toggle(NativeStr id, NativeStr label, byte* v, uint flags, NativeStr error)
    {
        _lastResult = 0;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint Check(NativeStr id, NativeStr label, byte* v, uint flags, NativeStr error)
    {
        _lastResult = 0;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint Slider(NativeStr id, NativeStr label, float* v, float min, float max, float step, NativeStr format, uint flags,
        NativeStr error)
    {
        _lastResult = 0;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint Dropdown(NativeStr id, NativeStr label, int* index, NativeStr* choices, uint count, uint flags, NativeStr error)
    {
        _lastResult = 0;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint TextField(NativeStr id, NativeStr label, byte* buf, nuint cap, NativeStr placeholder, uint flags, NativeStr error)
    {
        _lastResult = 0;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint Search(NativeStr id, byte* buf, nuint cap, NativeStr placeholder, uint flags, NativeStr error)
    {
        _lastResult = 0;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint Tabs(NativeStr id, NativeStr* labels, uint count, int* selected, uint flags, NativeStr error)
    {
        var r = _tabResult;
        if (_tabOverride >= 0)
        {
            *selected = _tabOverride;
            _tabOverride = -1;
            r |= WidgetsNative.Changed;
        }
        _lastResult = r;
        return r;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Divider(NativeStr caption, NativeStr trailing) { }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint ValueRow(NativeStr key, NativeStr value, uint flags)
    {
        _lastResult = 0;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint Badge(NativeStr text, uint tone, uint flags)
    {
        _lastResult = 0;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint Hint(uint action, NativeStr label)
    {
        _lastResult = 0;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint InfoTip(NativeStr text, uint flags, NativeStr error) => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void FocusRing(float x0, float y0, float x1, float y1) { }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte PanelBegin(NativeStr id, uint style, float w, float h) => 1;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void PanelEnd() { }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte ListBegin(NativeStr id, uint count, float rowUnits, WidgetsNative.ListState* s)
    {
        _lastResult = 0;
        s->Request = 0;
        s->Count = count;
        if (count == 0)
        {
            s->First = s->Last = s->FirstFull = s->LastFull = -1;
            s->Selected = -1;
            s->Flags = WidgetsNative.ListAtTop | WidgetsNative.ListAtBottom | WidgetsNative.ListFits;
            return 0;
        }
        s->First = s->FirstFull = 0;
        s->Last = s->LastFull = (int)count - 1;
        if (s->Selected < 0 || s->Selected >= (int)count) s->Selected = 0;
        s->Flags = WidgetsNative.ListAtTop | WidgetsNative.ListAtBottom | WidgetsNative.ListFits;
        return 1;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void ListEnd(WidgetsNative.ListState* s) => _lastResult = 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint ListRow(NativeStr id, WidgetsNative.Row* row, uint flags)
    {
        (_lastMinX, _lastMinY, _lastMaxX, _lastMaxY) = (20, 100, 500, 182);
        var hit = _clickRowKey is not null && id.ToString() == _clickRowKey;
        _lastResult = hit ? _clickResult : 0;
        return _lastResult;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint Card(NativeStr id, WidgetsNative.Card* card, uint flags)
    {
        _lastResult = 0;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint ItemSlot(NativeStr id, ulong image, uint rarity, uint flags, NativeStr error)
    {
        _lastResult = 0;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint Meter(NativeStr id, float fraction, NativeStr label, uint flags, NativeStr error)
    {
        _lastResult = 0;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int HintBar(WidgetsNative.Hint* hints, uint count) => -1;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte PointerFn(UiNative.Pointer* outPtr)
    {
        if (outPtr == null || outPtr->Size < (uint)sizeof(UiNative.Pointer)) return 0;
        *outPtr = new UiNative.Pointer
        {
            Size = outPtr->Size,
            Flags = _pointerValid != 0 ? UiNative.PointerValid : 0u,
            X = _pointerX,
            Y = _pointerY,
        };
        return 1;
    }

    private readonly IKilnBackend _previous;
    private readonly WidgetsNative.Table* _table;
    private readonly UiNative.TableDrag* _drag;
    private readonly UiDraw _ui = new();

    private static readonly CatalogMod PlainKiln = Fixture.Mod("kiln", "plain-kiln", "Plain Kiln");
    private static readonly CatalogMod Altars = Fixture.Mod("kiln", "flame-altars", "Flame Altars");
    private static readonly CatalogMod Hearth = Fixture.Mod("kiln", "hearth-home", "Hearth & Home");
    private static readonly CatalogMod Satchel = Fixture.Mod("shroudforge", "satchel", "Wayfarer's Satchel");

    public RowDoubleClickTests()
    {
        _previous = Backend.Current;
        FakeUiTable.Install();
        _table = (WidgetsNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(WidgetsNative.Table));
        _table->Header = new ServiceHeader { Size = (uint)sizeof(WidgetsNative.Table), Version = 1 };
        _table->Place = &Place;
        _table->GetState = &GetState;
        _table->GetInput = &GetInput;
        _table->SetGlyphs = &SetGlyphs;
        _table->Button = &Button;
        _table->Toggle = &Toggle;
        _table->Check = &Check;
        _table->Slider = &Slider;
        _table->Dropdown = &Dropdown;
        _table->TextField = &TextField;
        _table->Search = &Search;
        _table->Tabs = &Tabs;
        _table->Divider = &Divider;
        _table->ValueRow = &ValueRow;
        _table->Badge = &Badge;
        _table->Hint = &Hint;
        _table->InfoTip = &InfoTip;
        _table->FocusRing = &FocusRing;
        _table->PanelBegin = &PanelBegin;
        _table->PanelEnd = &PanelEnd;
        _table->ListBegin = &ListBegin;
        _table->ListEnd = &ListEnd;
        _table->ListRow = &ListRow;
        _table->CardFn = &Card;
        _table->ItemSlot = &ItemSlot;
        _table->Meter = &Meter;
        _table->HintBar = &HintBar;

        _drag = (UiNative.TableDrag*)NativeMemory.AllocZeroed((nuint)sizeof(UiNative.TableDrag));
        ((UiNative.Table*)_drag)->Header = new ServiceHeader { Size = (uint)sizeof(UiNative.TableDrag), Version = 7 };
        _drag->PointerFn = &PointerFn;
        UiNative.DragOverride = _drag;

        FakeUiTable.Other[WidgetsNative.Service] = (nint)_table;
        Backend.Current = new FakeUiTable.Backend();
        UiNative.ResetForTests();
        ThemeNative.ResetForTests();
        WidgetsNative.ResetForTests();
        KilnShell.ResetForTests();
        ConfirmPanel.ResetForTests();
        _clickRowKey = null;
        _clickResult = 0;
        _lastResult = 0;
        _tabOverride = -1;
        _tabResult = 0;
        _pointerX = 100;
        _pointerY = 140;
        _pointerValid = 1;
        _ui.Frame.Number = 100;
        _ui.Frame.Width = 1920;
        _ui.Frame.Height = 1080;
    }

    public void Dispose()
    {
        _clickRowKey = null;
        _tabOverride = -1;
        _tabResult = 0;
        FakeUiTable.Pressed.Clear();
        UiNative.DragOverride = null;
        ConfirmPanel.ResetForTests();
        KilnShell.ResetForTests();
        Backend.Current = _previous;
        UiNative.ResetForTests();
        ThemeNative.ResetForTests();
        WidgetsNative.ResetForTests();
        FakeUiTable.Free();
        NativeMemory.Free(_drag);
        NativeMemory.Free(_table);
    }

    private static PageMods MakePage(Func<string, bool>? hasSettings = null, params CatalogMod[] mods)
    {
        var snap = Fixture.Snap(mods);
        var page = new PageMods
        {
            Source = () => snap,
            MenuSource = () => [],
            RestartSource = () => [],
        };
        if (hasSettings is not null) page.HasSettings = hasSettings;
        return page;
    }

    private static ShellPageContext MakeContext(out ShellNav nav)
    {
        nav = new ShellNav();
        nav.Open(ShellSection.Mods);
        return new ShellPageContext(nav)
        {
            Content = new PageRect(0, 0, 1400, 800),
            Scale = 1,
            Device = ShellDevice.Keyboard,
            NavVisible = false,
        };
    }

    private void Step(PageMods page, ShellPageContext ctx, double nowMs, CatalogMod? clickMod = null,
        uint result = WidgetsNative.Clicked | WidgetsNative.Hovered)
    {
        _ui.Frame.Number++;
        ctx.BeginFrame(ctx.Nav.TakeEntry());
        ctx.NowMs = nowMs;
        _clickRowKey = clickMod is null ? null : ModManagerLogic.KeyOf(clickMod);
        _clickResult = clickMod is null ? 0u : result;
        page.Draw(_ui, ctx);
        ctx.Nav.EndFrame();
    }

    [Fact]
    public void Double_clicking_a_mod_with_settings_selects_it_and_opens_its_settings_page()
    {
        var page = MakePage(null, PlainKiln, Altars, Satchel);
        var ctx = MakeContext(out var nav);
        using var actions = Kiln.SettingsPageTests.UiApi.AddSettingsActions(Altars.Id, new UiSettingsActions { Buttons = [new("Apply", () => { })] });

        Step(page, ctx, 100);
        Assert.Equal(PlainKiln.Id, page.Library.Selected!.Mod.Id);
        Assert.Null(ctx.Requested);

        Step(page, ctx, 1000, Altars);
        Assert.Equal(1, page.Library.SelectedIndex);
        Assert.Equal(Altars.Id, page.Library.Selected!.Mod.Id);
        Assert.Null(ctx.Requested);

        Step(page, ctx, 1200, Altars);
        Assert.Equal(1, page.Library.SelectedIndex);
        Assert.Equal(Altars.Id, page.Library.Selected!.Mod.Id);
        Assert.Equal((ShellSection.Settings, "owner:" + Altars.Id), ctx.Requested);

        // Verify the exact same navigation target opens the mod's form on PageSettings.
        var settings = new PageSettings();
        var (section, target) = ctx.Requested!.Value;
        Assert.True(nav.Go(section, ShellEntry.Requested));
        Assert.True(settings.Open(target!, ctx));
        Assert.Equal(ShellSection.Settings, nav.Section);
        Assert.Equal("owner:" + Altars.Id, nav.Route);
    }

    [Fact]
    public void Single_clicking_or_clicking_slowly_only_selects_without_opening_settings()
    {
        var page = MakePage(id => id == Altars.Id, PlainKiln, Altars);
        var ctx = MakeContext(out _);

        Step(page, ctx, 100);
        Step(page, ctx, 1000, Altars);
        Assert.Equal(Altars.Id, page.Library.Selected!.Mod.Id);
        Assert.Null(ctx.Requested);

        // Idle frames without clicking do not navigate.
        Step(page, ctx, 1050);
        Step(page, ctx, 1100);
        Assert.Null(ctx.Requested);

        // Second click past DoubleClickMs only refreshes the selection timestamp without opening settings.
        Step(page, ctx, 1000 + PageMods.DoubleClickMs + 1, Altars);
        Assert.Equal(Altars.Id, page.Library.Selected!.Mod.Id);
        Assert.Null(ctx.Requested);

        // A quick third click after the slow second click counts as a double-click.
        Step(page, ctx, 1000 + PageMods.DoubleClickMs + 150, Altars);
        Assert.Equal((ShellSection.Settings, "owner:" + Altars.Id), ctx.Requested);
    }

    [Fact]
    public void Double_clicking_a_mod_without_settings_selects_it_and_stays_on_the_mods_page()
    {
        // Even if HasSettings returned true for a non-Kiln id, SettingsOf gates on Engine == "kiln", matching the Settings button.
        var page = MakePage(id => id is "flame-altars" or "satchel", Altars, PlainKiln, Satchel);
        var ctx = MakeContext(out var nav);

        Step(page, ctx, 100);
        Assert.Equal(Altars.Id, page.Library.Selected!.Mod.Id);

        Step(page, ctx, 1000, PlainKiln);
        Step(page, ctx, 1150, PlainKiln);
        Assert.Equal(1, page.Library.SelectedIndex);
        Assert.Equal(PlainKiln.Id, page.Library.Selected!.Mod.Id);
        Assert.Null(ctx.Requested);
        Assert.Equal(ShellSection.Mods, nav.Section);

        Step(page, ctx, 2000, Satchel);
        Step(page, ctx, 2150, Satchel);
        Assert.Equal(2, page.Library.SelectedIndex);
        Assert.Equal(Satchel.Id, page.Library.Selected!.Mod.Id);
        Assert.Null(ctx.Requested);
        Assert.Equal(ShellSection.Mods, nav.Section);
    }

    [Fact]
    public void Fast_clicks_across_different_mods_do_not_open_settings()
    {
        var page = MakePage(id => id is "flame-altars" or "hearth-home", PlainKiln, Altars, Hearth);
        var ctx = MakeContext(out _);

        Step(page, ctx, 100);
        Step(page, ctx, 1000, Altars);
        Assert.Null(ctx.Requested);

        Step(page, ctx, 1120, Hearth);
        Assert.Equal(Hearth.Id, page.Library.Selected!.Mod.Id);
        Assert.Null(ctx.Requested);

        Step(page, ctx, 1240, Altars);
        Assert.Equal(Altars.Id, page.Library.Selected!.Mod.Id);
        Assert.Null(ctx.Requested);
    }

    [Fact]
    public void Gamepad_keyboard_modal_or_non_hovered_activations_do_not_trigger_double_click()
    {
        var page = MakePage(id => id == Altars.Id, PlainKiln, Altars);
        var ctx = MakeContext(out _);

        Step(page, ctx, 100);

        // Gamepad A twice quickly only selects.
        ctx.Device = ShellDevice.Gamepad;
        ctx.NavVisible = true;
        Step(page, ctx, 1000, Altars);
        Step(page, ctx, 1150, Altars);
        Assert.Equal(Altars.Id, page.Library.Selected!.Mod.Id);
        Assert.Null(ctx.Requested);

        // Keyboard nav / Enter twice quickly only selects.
        ctx.Device = ShellDevice.Keyboard;
        ctx.NavVisible = true;
        FakeUiTable.Pressed.Add(UiKey.Enter);
        Step(page, ctx, 2000, Altars);
        Step(page, ctx, 2150, Altars);
        Assert.Null(ctx.Requested);
        FakeUiTable.Pressed.Clear();
        ctx.NavVisible = false;

        // Modal up behind a confirmation ignores row double-clicks.
        ctx.BeginFrame(ShellEntry.None);
        ctx.ModalUp = true;
        ctx.NowMs = 3000;
        _ui.Frame.Number++;
        _clickRowKey = ModManagerLogic.KeyOf(Altars);
        _clickResult = WidgetsNative.Clicked | WidgetsNative.Hovered;
        page.Draw(_ui, ctx);
        ctx.Nav.EndFrame();
        ctx.BeginFrame(ShellEntry.None);
        ctx.ModalUp = true;
        ctx.NowMs = 3150;
        _ui.Frame.Number++;
        page.Draw(_ui, ctx);
        ctx.Nav.EndFrame();
        Assert.Null(ctx.Requested);

        // Activation without pointer hover, with invalid pointer, via nav Active (e.g. Space/KeypadEnter), or with pointer outside the row
        // does not count as a mouse double-click.
        Step(page, ctx, 4000, Altars, WidgetsNative.Clicked);
        Step(page, ctx, 4150, Altars, WidgetsNative.Clicked);
        Assert.Null(ctx.Requested);

        _pointerValid = 0;
        Step(page, ctx, 4500, Altars, WidgetsNative.Clicked | WidgetsNative.Hovered);
        Step(page, ctx, 4650, Altars, WidgetsNative.Clicked | WidgetsNative.Hovered);
        Assert.Null(ctx.Requested);
        _pointerValid = 1;

        Step(page, ctx, 4800, Altars, WidgetsNative.Clicked | WidgetsNative.Hovered | WidgetsNative.Active);
        Step(page, ctx, 4950, Altars, WidgetsNative.Clicked | WidgetsNative.Hovered | WidgetsNative.Active);
        Assert.Null(ctx.Requested);

        _pointerX = 800;
        _pointerY = 800;
        Step(page, ctx, 5000, Altars, WidgetsNative.Clicked | WidgetsNative.Hovered);
        Step(page, ctx, 5150, Altars, WidgetsNative.Clicked | WidgetsNative.Hovered);
        Assert.Null(ctx.Requested);

        _pointerX = 100;
        _pointerY = 140;
        Step(page, ctx, 6000, Altars);
        Step(page, ctx, 6150, Altars);
        Assert.Equal((ShellSection.Settings, "owner:" + Altars.Id), ctx.Requested);
    }

    [Fact]
    public void Leaving_the_page_or_changing_filters_clears_a_pending_click()
    {
        var page = MakePage(id => id == Altars.Id, PlainKiln, Altars);
        var ctx = MakeContext(out _);

        Step(page, ctx, 100);
        Step(page, ctx, 1000, Altars);
        page.Hidden();
        Step(page, ctx, 1120, Altars);
        Assert.Null(ctx.Requested);

        // Clicking a filter control between two clicks on the same row clears the first click.
        Step(page, ctx, 2000, Altars);
        _tabResult = WidgetsNative.Clicked;
        _tabOverride = (int)ModsStateTab.On;
        Step(page, ctx, 2080);
        _tabResult = 0;
        Step(page, ctx, 2160, Altars);
        Assert.Null(ctx.Requested);

        // Moving the pointer off the row and back within DoubleClickMs clears the pending click.
        Step(page, ctx, 3000, Altars);
        _pointerX = 800;
        _pointerY = 800;
        Step(page, ctx, 3080);
        _pointerX = 100;
        _pointerY = 140;
        Step(page, ctx, 3160, Altars);
        Assert.Null(ctx.Requested);

        // Keyboard nav / modal appearing between two clicks clears the pending click.
        Step(page, ctx, 4000, Altars);
        ctx.NavVisible = true;
        Step(page, ctx, 4050);
        ctx.NavVisible = false;
        Step(page, ctx, 4120, Altars);
        Assert.Null(ctx.Requested);
    }

    [Fact]
    public void Already_selected_row_and_clock_zero_or_nonfinite_behave_cleanly()
    {
        var page = MakePage(id => id == PlainKiln.Id, PlainKiln, Altars);
        var ctx = MakeContext(out _);

        // First click at NowMs == 0 on an already-selected row; second click at 150ms opens settings.
        Step(page, ctx, 0);
        Assert.Equal(PlainKiln.Id, page.Library.Selected!.Mod.Id);
        Step(page, ctx, 0, PlainKiln);
        Assert.Null(ctx.Requested);
        Step(page, ctx, 150, PlainKiln);
        Assert.Equal((ShellSection.Settings, "owner:" + PlainKiln.Id), ctx.Requested);

        // Non-finite timestamps neither open settings nor poison subsequent real clicks.
        Step(page, ctx, double.NaN, PlainKiln);
        Assert.Null(ctx.Requested);
        Step(page, ctx, 1000, PlainKiln);
        Assert.Null(ctx.Requested);
        Step(page, ctx, 1150, PlainKiln);
        Assert.Equal((ShellSection.Settings, "owner:" + PlainKiln.Id), ctx.Requested);
    }
}
