// SPDX-License-Identifier: MIT
// Settings that hold items ([ItemPicker]): the value's texts and changes (SettingItemLists), what the item page lists
// (SettingItemRows), and the page itself over a fake UI: opened from the setting's row, a press adds, removes or chooses, Back
// closes it before the form.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln.FakeUi;
using Kiln.WidgetsTests;
using Xunit;

#pragma warning disable KILNX033 // the redesign's experimental surface

namespace Kiln.SettingItemsTests;

public sealed class LootConfig
{
    [Comment("Never picked up."), ItemPicker]
    public List<string> Skip { get; set; } = ["Consumable_Potion_Mana_T5"];

    [ItemPicker("Materials", "Hats", "9")]
    public uint Bait { get; set; }

    [ItemPicker]
    public string Tool { get; set; } = "Consumable_Potion_Mana_T5";
}

[Collection(UiSerial.Name)]
public sealed unsafe class ItemSettingTests : IDisposable
{
    private const string Mod = "loot-rules";
    private const string Potion = "Consumable_Potion_Mana_T5";
    private static readonly SettingItemSpec Many = new(true, false, false, []);
    private static readonly SettingItemSpec Ids = new(true, true, false, []);
    private static readonly SettingItemSpec One = new(false, false, true, []);
    private static readonly SettingItemSpec OneId = new(false, true, true, []);

    private static readonly List<(string Id, string Title, string? Trailing, string? Badge)> Rows = [];
    private static readonly List<string> Buttons = [];
    private static readonly List<string> Focused = [];
    private static string? _press;       // the row or button to press in the next frame
    private static string? _type;        // what is typed in the item search in the next frame
    private static bool _focusNext;
    private static int _view = -1;       // the view to pick in the next frame
    private static uint _state;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nint Zero() => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte PanelBegin(NativeStr id, uint style, float w, float h) => 1;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int GetState(WidgetsNative.State* s)
    {
        if (s != null) s->Result = _state;
        return s == null ? 1 : 0;
    }

    private static uint Pressed(string id)
    {
        if (_focusNext) Focused.Add(id);
        _focusNext = false;
        _state = 0;
        if (_press is null || !id.Contains(_press, StringComparison.Ordinal)) return 0;
        _press = null;
        return _state = WidgetsNative.Clicked;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint Button(NativeStr id, NativeStr label, uint kind, float width, uint flags, NativeStr hint)
    {
        var name = id.ToString();
        Buttons.Add(((flags & WidgetsNative.FDisabled) != 0 ? "-" : "") + name);
        return Pressed(name);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint Search(NativeStr id, byte* buf, nuint cap, NativeStr placeholder, uint flags, NativeStr error)
    {
        _state = 0;
        if (_type is null || !id.ToString().Contains("items.search", StringComparison.Ordinal)) return 0;
        var bytes = System.Text.Encoding.UTF8.GetBytes(_type);
        _type = null;
        bytes.CopyTo(new Span<byte>(buf, (int)cap));
        buf[bytes.Length] = 0;
        return _state = WidgetsNative.Changed;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint Dropdown(NativeStr id, NativeStr label, int* index, NativeStr* items, uint count, uint flags, NativeStr hint)
    {
        _state = 0;
        if (_view < 0 || !id.ToString().Contains("items.view", StringComparison.Ordinal)) return 0;
        *index = _view;
        _view = -1;
        return _state = WidgetsNative.Changed;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte ListBegin(NativeStr id, uint count, float height, WidgetsNative.ListState* s)
    {
        s->First = s->FirstFull = 0;
        s->Last = s->LastFull = (int)count - 1;
        s->Count = count;
        return 1;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void ListEnd(WidgetsNative.ListState* s) { }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint ListRow(NativeStr id, WidgetsNative.Row* row, uint flags)
    {
        var name = id.ToString();
        Rows.Add((name, row->Title.ToString() ?? "", row->Trailing.ToString(), row->Badge.ToString()));
        return (row->RowFlags & WidgetsNative.RowCaption) != 0 ? 0 : Pressed(name);
    }

    private readonly IKilnBackend _previous = Backend.Current;
    private readonly string _previousRoot = KilnPaths.Root;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "kiln-settingitems-" + Guid.NewGuid().ToString("N"));
    private readonly WidgetsNative.Table* _table;
    private readonly ModContext _mod;
    private readonly ConfigFile _file;
    private readonly UiDraw _ui = new();
    private readonly ShellNav _nav = new();
    private readonly ShellPageContext _ctx;
    private readonly PageSettings _page = new();

    public ItemSettingTests()
    {
        FakeUiTable.Install();
        var size = sizeof(WidgetsNative.Table2);
        _table = (WidgetsNative.Table*)NativeMemory.AllocZeroed((nuint)size);
        _table->Header = new ServiceHeader { Size = (uint)size, Version = 1 };
        var slots = (nint*)((byte*)_table + sizeof(ServiceHeader));
        for (var i = 0; i < (size - sizeof(ServiceHeader)) / sizeof(nint); i++) slots[i] = (nint)(delegate* unmanaged[Cdecl]<nint>)&Zero;
        _table->PanelBegin = &PanelBegin;
        _table->GetState = &GetState;
        _table->Button = &Button;
        _table->Search = &Search;
        _table->Dropdown = &Dropdown;
        _table->ListBegin = &ListBegin;
        _table->ListEnd = &ListEnd;
        _table->ListRow = &ListRow;
        FakeUiTable.Other[WidgetsNative.Service] = (nint)_table;
        FakeUiTable.OnFocusKeyboardHere = _ => _focusNext = true;
        FakeUiTable.CustomCursor = c =>
        {
            (c.WindowX, c.WindowY, c.WindowWidth, c.WindowHeight) = (356, 154, 900, 760);
            return c;
        };
        Backend.Current = new FakeUiTable.Backend();
        UiNative.ResetForTests();
        ThemeNative.ResetForTests();
        WidgetsNative.ResetForTests();
        Directory.CreateDirectory(Path.Combine(_root, "config"));
        KilnPaths.Root = _root;
        KilnPaths.Config = null!;
        Config.Reset();
        ConfigScreens.ResetForTests();
        SettingsOwners.ResetForTests();
        SettingItems.Reset();
        CatalogSeed.Use();
        Rows.Clear();
        Buttons.Clear();
        Focused.Clear();
        (_press, _type, _view, _state, _focusNext) = (null, null, -1, 0, false);
        _mod = HostAccess.CreateContext(new ModInfo(Mod, "Loot Rules", "1.0.0", _root), 0, _root);
        var previous = HostAccess.Current;
        HostAccess.Current = _mod;
        try { Config.Register<LootConfig>(); }
        finally { HostAccess.Current = previous; }
        _file = Config.All.Single(f => f.ModId == Mod);
        _ui.Frame.Number = 12000;
        _nav.Open(ShellSection.Settings);
        _ctx = new ShellPageContext(_nav) { Content = new PageRect(356, 154, 1492, 804), Scale = 1 };
    }

    public void Dispose()
    {
        GameItemCatalog.ResetForTests();
        SettingItems.Reset();
        ConfigScreens.ResetForTests();
        SettingsOwners.ResetForTests();
        _mod.Retire();
        Config.Reset();
        KilnPaths.Root = _previousRoot;
        KilnPaths.Config = null!;
        Backend.Current = _previous;
        UiNative.ResetForTests();
        ThemeNative.ResetForTests();
        WidgetsNative.ResetForTests();
        FakeUiTable.Free();
        NativeMemory.Free(_table);
        try { Directory.Delete(_root, true); }
        catch (IOException) { }
    }

    private SettingField Field(string path) => SettingsOwners.Source(Mod)!.Owner().Fields.Single(f => f.Key == _file.Id + "/" + path);

    private void Frame()
    {
        Rows.Clear();
        Buttons.Clear();
        _ui.Frame.Number++;
        _ctx.NowMs += 1500;  // past the time in which changes of one setting are one Undo step, and a form is read again
        _ctx.BeginFrame(_nav.TakeEntry());
        _page.Draw(_ui, _ctx);
        _nav.EndFrame();
        Assert.Null(_page.Failed);
    }

    private void Press(string what)
    {
        _press = what;
        Frame();
        Assert.Null(_press);  // it was there
        Frame();
    }

    // the values as the mod has them, after the tick that saves the changes
    private LootConfig Saved
    {
        get
        {
            ConfigScreens.RunCommits();
            return (LootConfig)_file.ValueObject;
        }
    }

    private string Skip => string.Join(",", Saved.Skip);

    // ---- the value

    [Fact]
    public void A_list_is_read_and_written_as_the_entrys_own_text()
    {
        Assert.Equal(["a", "0x1"], SettingItemLists.Parse(Many, "[\"a\", \"0x1\"]"));
        Assert.Equal(["7", "8"], SettingItemLists.Parse(Ids, "[7, 8]"));
        Assert.Empty(SettingItemLists.Parse(Many, "[]"));
        Assert.Empty(SettingItemLists.Parse(Many, ""));
        Assert.Empty(SettingItemLists.Parse(Many, "[\"a\""));  // cannot be read
        Assert.Empty(SettingItemLists.Parse(One, " "));
        Assert.Empty(SettingItemLists.Parse(OneId, "0"));
        Assert.Equal("[\"a\", \"b\"]", SettingItemLists.Format(Many, ["a", "b"]));
        Assert.Equal("[7, 8]", SettingItemLists.Format(Ids, ["7", "8"]));
        Assert.Equal("", SettingItemLists.Format(One, []));
        Assert.Equal("0", SettingItemLists.Format(OneId, []));
        // a text with a quote or a backslash comes back as it was, through the entry too
        string[] odd = ["a\"b", @"c\d", "e\nf"];
        var text = SettingItemLists.Format(Many, odd);
        Assert.Equal(odd, SettingItemLists.Parse(Many, text));
        Assert.True(_file.TrySet("skip", text, out var error), error);
        Assert.Equal(odd, Saved.Skip);
        Assert.Equal(odd, SettingItemLists.Parse(Many, Field("skip").Value));
    }

    [Fact]
    public void An_item_is_added_once_and_removed_by_any_of_its_names()
    {
        var logs = new ItemId(CatalogSeed.Logs);
        var name = SettingItemLists.TextOf(Many, logs);
        Assert.Equal(GameItemCatalog.Get(logs)!.DebugName, name);
        Assert.Equal(CatalogSeed.Logs.ToString(), SettingItemLists.TextOf(Ids, logs));
        Assert.Equal("0x0000dead", SettingItemLists.TextOf(Many, new ItemId(CatalogSeed.Unknown)));  // not one Kiln ships: its id
        var v = SettingItemLists.With(Many, "[\"NoSuchItem\"]", logs);
        Assert.Equal($"[\"NoSuchItem\", \"{name}\"]", v);
        Assert.Equal(v, SettingItemLists.With(Many, v, logs));
        Assert.True(SettingItemLists.Has(Many, v, logs));
        // the file named it twice, by name and by id: gone at once, the text no item has stays
        var twice = $"[\"0x{CatalogSeed.Logs:x8}\", \"NoSuchItem\", \"{name}\"]";
        Assert.Equal("[\"NoSuchItem\"]", SettingItemLists.Without(Many, twice, name));
        Assert.Equal("[]", SettingItemLists.Without(Many, "[\"NoSuchItem\"]", "NoSuchItem"));
        Assert.Equal(name, SettingItemLists.With(One, Potion, logs));
    }

    [Fact]
    public void The_words_name_a_few_items_and_count_the_rest()
    {
        Assert.Equal("No item", SettingItemLists.Words(Many, "[]"));
        Assert.Equal("No item", SettingItemLists.ButtonWords(Many, "[]"));
        Assert.Equal("Superior Mana Potion · NoSuchItem", SettingItemLists.Words(Many, $"[\"{Potion}\", \"NoSuchItem\"]"));
        Assert.Equal("a · b · c · +2", SettingItemLists.Words(Many, "[\"a\", \"b\", \"c\", \"d\", \"e\"]"));
        Assert.Equal("5 items", SettingItemLists.ButtonWords(Many, "[\"a\", \"b\", \"c\", \"d\", \"e\"]"));
        Assert.Equal("1 item", SettingItemLists.ButtonWords(Many, "[\"a\"]"));
        Assert.Equal("Superior Mana Potion", SettingItemLists.ButtonWords(One, Potion));
    }

    [Fact]
    public void The_entries_become_item_settings()
    {
        var skip = Field("skip");
        Assert.Equal((SettingControl.Items, true, false, false), (skip.Kind, skip.Items!.Many, skip.Items.Ids, skip.Items.CanClear));
        Assert.Null(skip.Hint);  // no "[...]" to type
        Assert.Equal("Superior Mana Potion", SettingsText.Value(skip, skip.Default));
        var bait = Field("bait");
        Assert.Equal((SettingControl.Items, false, true, true), (bait.Kind, bait.Items!.Many, bait.Items.Ids, bait.Items.CanClear));
        Assert.Equal([ItemCategory.Materials], bait.Items.Categories);  // "Hats" and "9" are none
        Assert.False(Field("tool").Items!.CanClear);  // its default is an item: Reset gives it back, "none" is not offered
    }

    // ---- the rows

    [Fact]
    public void The_page_lists_what_is_chosen_and_a_search_every_item()
    {
        var rows = new SettingItemRows();
        rows.Open();
        var value = $"[\"NoSuchItem\", \"{Potion}\"]";
        Assert.True(rows.ShowsChosen(Many));
        Assert.Equal([("Superior Mana Potion", true), ("NoSuchItem", true)], rows.Rows(Many, value).Select(r => (r.Name, r.Chosen)));
        Assert.Null(rows.Rows(Many, value)[1].Id);
        Assert.Equal(["Chosen (2)", "All items"], rows.Views(Many, value).Take(2));
        Assert.Same(rows.Rows(Many, value), rows.Rows(Many, value));  // made once

        rows.SetSearch(Many, "o");
        Assert.Equal(1, rows.View);  // the view says that every item is searched
        var found = rows.Rows(Many, value);
        Assert.Contains(found, r => r.Id?.Value == CatalogSeed.Logs && !r.Chosen);
        Assert.Contains(found, r => r.Id?.Value == CatalogSeed.Potion && r.Chosen);
        Assert.Equal(rows.Captions, found.Select((r, i) => (r, i)).Where(x => x.r.Caption is not null).Select(x => x.i));
        rows.SetSearch(Many, "");
        Assert.True(rows.ShowsChosen(Many));

        // a category picked stays through a search; back in "Chosen" a new search looks everywhere again
        var materials = Array.IndexOf(rows.Views(Many, value), UiItemPicker.CategoryName(ItemCategory.Materials));
        rows.View = materials;
        rows.SetSearch(Many, "zzz");
        Assert.Empty(rows.Rows(Many, value));
        rows.SetSearch(Many, "");
        Assert.Equal(materials, rows.View);
        Assert.Equal(2, rows.Rows(Many, value).Count);
        Assert.Empty(rows.Captions);  // one category: no caption
    }

    [Fact]
    public void A_setting_offers_only_its_categories()
    {
        var spec = new SettingItemSpec(false, true, true, [ItemCategory.Materials]);
        var rows = new SettingItemRows();
        rows.Open();
        Assert.Equal(["All items"], rows.Views(spec, "0"));  // one category needs no choice
        Assert.Equal([CatalogSeed.Ore, CatalogSeed.Logs], rows.Rows(spec, "0").Select(r => r.Id!.Value.Value));
        rows.SetSearch(spec, "potion");
        Assert.Empty(rows.Rows(spec, "0"));
    }

    [Fact]
    public void Items_of_one_name_say_which_they_are()
    {
        var twins = ItemCatalog.ShippedDebugNames().Where(x => x.Debug is "Armor_T6_Ranger_Sniper_Arms" or "Armor_T6_Ranger_Sniper_Arms_Loot").ToArray();
        Assert.Equal(2, twins.Length);
        CatalogSeed.Use(twins[0].Id, twins[1].Id, CatalogSeed.Logs);
        var rows = new SettingItemRows();
        rows.Open();
        rows.View = 1;
        var all = rows.Rows(Many, "[]").Where(r => r.Caption is null).ToList();
        Assert.Single(all.Where(r => r.Note is not null).Select(r => r.Name).Distinct());
        Assert.Equal(twins.Select(x => x.Debug).Order(), all.Select(r => r.Note).OfType<string>().Order());
        Assert.Null(all.Single(r => r.Id!.Value.Value == CatalogSeed.Logs).Note);
        Assert.True(rows.HasNotes);
        rows.SetSearch(Many, "logs");
        Assert.Single(rows.Rows(Many, "[]"));
        Assert.False(rows.HasNotes);
    }

    [Fact]
    public void A_long_name_keeps_its_room_before_the_icons()
    {
        var f = Field("skip");
        var value = "[" + string.Join(", ", Enumerable.Repeat("\"" + Potion + "\"", 9)) + "]";
        Assert.Equal(PageSettings.ItemIcons, PageSettings.ItemsIcons(f, value, 1000, 1));
        Assert.Equal(2, PageSettings.ItemsIcons(f, value, 2 * (PageSettings.ItemIconSize + PageSettings.ItemIconGap), 1));
        Assert.Equal(0, PageSettings.ItemsIcons(f, value, -50, 1));
        Assert.Equal(0, PageSettings.ItemsIcons(f, "[]", 1000, 1));
    }

    // ---- the page

    [Fact]
    public void A_list_is_changed_from_its_row_and_back_closes_the_page_before_the_form()
    {
        Assert.True(_page.Open("owner:" + Mod, _ctx));
        Frame();
        var skip = Field("skip").Key;
        Assert.Contains("1 item###" + skip, Buttons);
        Press("1 item###" + skip);
        Assert.Equal(skip, _page.ItemsOf);
        Assert.Equal(skip, _page.Inspected);  // still explained beside it
        var chosen = Assert.Single(Rows);
        Assert.Equal(("Superior Mana Potion", "Remove", "Chosen"), (chosen.Title, chosen.Trailing, chosen.Badge));
        Assert.Contains(chosen.Id, Focused);  // where the keyboard and controller start

        _type = "wood";
        Frame();
        Frame();
        Press("item." + CatalogSeed.Logs);
        Assert.Equal(Potion + "," + GameItemCatalog.Get(new ItemId(CatalogSeed.Logs))!.DebugName, Skip);
        Assert.Contains(Rows, r => r.Id.EndsWith(CatalogSeed.Logs.ToString(), StringComparison.Ordinal) && r.Trailing == "Remove");  // still listed
        Press("item." + CatalogSeed.Logs);
        Assert.Equal(Potion, Skip);
        Press("Undo");
        Assert.Contains(",", Skip);  // each press is a step of its own
        Press("Remove all");
        Assert.Equal("", Skip);
        Assert.Equal(skip, _page.ItemsOf);
        Assert.Contains("-Remove all", Buttons);
        Press("Undo");

        Focused.Clear();
        Assert.True(_page.Back(_ctx));  // the page
        Frame();
        Assert.Null(_page.ItemsOf);
        Assert.Equal("owner:" + Mod, _nav.Route);
        Assert.Contains("2 items###" + skip, Focused);  // on the setting's button again
        Assert.False(_page.Back(_ctx));  // then the form
    }

    [Fact]
    public void Two_presses_before_the_next_save_are_both_kept()
    {
        Assert.True(_page.Open("owner:" + Mod, _ctx));
        Frame();
        Press("1 item##");
        _view = 1;  // every item
        Frame();
        Frame();
        foreach (var id in new[] { CatalogSeed.Logs, CatalogSeed.Ore })
        {
            _press = "item." + id;
            _ctx.NowMs -= 1490;  // 10 ms after the frame before
            Frame();
            Assert.Null(_press);
        }
        Assert.Equal(3, Skip.Split(',').Length);
    }

    [Fact]
    public void One_item_is_chosen_with_one_press_and_can_be_none()
    {
        Assert.True(_page.Open("owner:" + Mod, _ctx));
        Frame();
        var bait = Field("bait").Key;
        Press("No item###" + bait);
        Assert.Equal(bait, _page.ItemsOf);
        Assert.Equal(2, Rows.Count);  // materials only
        Assert.Contains("-No item", Buttons);
        Press("item." + CatalogSeed.Ore);
        Assert.Null(_page.ItemsOf);
        Assert.Equal(CatalogSeed.Ore, Saved.Bait);
        Press("##" + bait);
        Press("No item");
        Assert.Null(_page.ItemsOf);
        Assert.Equal(0u, Saved.Bait);
        // a setting whose default is an item has no "No item"
        Press("##" + Field("tool").Key);
        Assert.Equal(2, Buttons.Count(b => b.TrimStart('-') is "Done" or "Undo" or "No item"));
        Press("Done");
        Assert.Null(_page.ItemsOf);
        Assert.Equal(Potion, Saved.Tool);
    }

    [Fact]
    public void Leaving_the_form_closes_the_page()
    {
        Assert.True(_page.Open("owner:" + Mod, _ctx));
        Frame();
        Press("1 item##");
        Assert.NotNull(_page.ItemsOf);
        _nav.PopToRoot();
        Frame();
        Assert.Null(_page.ItemsOf);
        Assert.True(_page.Open("owner:" + Mod, _ctx));
        Frame();
        Assert.Null(_page.ItemsOf);
    }

    // ---- review regressions (red-first)

    [Fact]
    public void Categories_reject_signed_numbers_and_comma_combinations()
    {
        var warnings = new List<string>();
        var entry = new ConfigEntry("bait", "int", null, 0u, 0u, 0u, null, null, [], false, false)
        {
            ItemCategories = ["+9", "Materials, Consumables", "Materials"],
            ItemIds = true,
        };
        var spec = SettingItemLists.Of(entry, () => "loot-rules: bait", warnings.Add)!;
        Assert.Equal([ItemCategory.Materials], spec.Categories);
        Assert.Equal(2, warnings.Count);
        Assert.Contains(warnings, w => w.Contains("\"+9\"", StringComparison.Ordinal));
        Assert.Contains(warnings, w => w.Contains("\"Materials, Consumables\"", StringComparison.Ordinal));
    }

    [Fact]
    public void Search_finds_items_by_hex_or_decimal_id()
    {
        var rows = new SettingItemRows();
        rows.Open();
        rows.View = 1;  // All items
        rows.SetSearch(Many, "0x" + CatalogSeed.Potion.ToString("x8"));
        var byHex = rows.Rows(Many, "[]").Where(r => r.Caption is null).ToList();
        Assert.Single(byHex);
        Assert.Equal(CatalogSeed.Potion, byHex[0].Id!.Value.Value);

        rows.SetSearch(Many, CatalogSeed.Logs.ToString());
        var byDec = rows.Rows(Many, "[]").Where(r => r.Caption is null).ToList();
        Assert.Single(byDec);
        Assert.Equal(CatalogSeed.Logs, byDec[0].Id!.Value.Value);

        // in Chosen too
        rows.View = 0;
        rows.SetSearch(Many, "0x" + CatalogSeed.Potion.ToString("x8"));
        rows.View = 0;
        var inChosen = rows.Rows(Many, $"[\"{Potion}\"]");
        Assert.Single(inChosen);
        Assert.Equal(CatalogSeed.Potion, inChosen[0].Id!.Value.Value);
    }

    [Fact]
    public void Mod_item_known_only_to_catalog_round_trips_and_retries_after_catalog_loads()
    {
        // Before the catalog loads, a mod item's id misses and is negatively cached; once the catalog loads (even within RetryMs),
        // it must resolve without staying pinned as "Not in this game" — including a mod item inheriting its base item's name.
        const uint modItem = 0xdeadbeef;
        var hex = "0xdeadbeef";
        var now = 1000L;
        var prevClock = SettingItems.Clock;
        try
        {
            SettingItems.Clock = () => now;
            DefinedNames.ResetForTests();
            GameItemCatalog.ResetForTests();
            GameItemCatalog.Synchronous = true;
            GameItemCatalog.IdsOverride = () => null;
            SettingItems.Reset();
            Assert.Null(SettingItemLists.IdOf(hex));  // cached miss while catalog not ready

            // Now the catalog loads with a mod item inheriting its base item's name (Items.DisplayName returns null, catalog knows it)
            now += 100;  // well inside SettingItems.RetryMs (5000 ms)
            GameItemCatalog.ResetForTests();
            GameItemCatalog.Synchronous = true;
            GameItemCatalog.TextsInOverride = () => true;
            DefinedNames.RootBaseOverride = id => id == modItem ? CatalogSeed.Logs : null;
            GameItemCatalog.IdsOverride = () => ([CatalogSeed.Logs], [modItem]);
            Assert.True(GameItemCatalog.Ready);
            Assert.True(GameItemCatalog.Get(new ItemId(modItem))?.Named);
            Assert.Equal(hex, SettingItemLists.TextOf(Many, new ItemId(modItem)));
            Assert.Equal(new ItemId(modItem), SettingItemLists.IdOf(hex));
        }
        finally
        {
            DefinedNames.ResetForTests();
            SettingItems.Clock = prevClock;
        }
    }

    [Fact]
    public void Parse_and_views_are_cached_between_frames()
    {
        var list = "[\"a\", \"b\", \"c\", \"d\"]";
        var first = SettingItemLists.Parse(Many, list);
        var second = SettingItemLists.Parse(Many, list);
        Assert.Same(first, second);

        var rows = new SettingItemRows();
        rows.Open();
        var v1 = rows.Views(Many, list);
        var v2 = rows.Views(Many, list);
        Assert.Same(v1, v2);
    }

    [Fact]
    public void Rapid_presses_are_each_their_own_undo_step_and_undo_stays_on_this_setting()
    {
        // Change another setting (tool) first on the form, then open Skip's item page.
        Assert.True(_page.Open("owner:" + Mod, _ctx));
        Frame();
        _page.Editor.Change(_page.Target, Mod, Field("tool"), SettingItemLists.TextOf(One, new ItemId(CatalogSeed.Logs)), false, _ctx.NowMs);
        Frame();
        Assert.True(_page.Editor.History.CanUndo(Mod));

        Press("1 item###" + Field("skip").Key);
        Assert.Equal(Field("skip").Key, _page.ItemsOf);
        // Undo must be disabled on the item page because the last change belongs to another setting ("tool")
        Assert.Contains("-Undo", Buttons);

        // Two rapid presses (50 ms apart, well inside SettingsHistory.MergeMs = 1000 ms) must each be their own undo step
        _view = 1;
        Frame();
        Frame();
        _press = "item." + CatalogSeed.Logs;
        _ctx.NowMs -= 1450;  // +50 ms net
        Frame();
        Assert.Null(_press);
        _press = "item." + CatalogSeed.Ore;
        _ctx.NowMs -= 1450;  // +50 ms net
        Frame();
        Assert.Null(_press);
        Assert.Equal(3, Skip.Split(',').Length);

        // One Undo removes only Ore, keeping Logs
        Press("Undo");
        Assert.Equal(2, Skip.Split(',').Length);
        Assert.Contains(GameItemCatalog.Get(new ItemId(CatalogSeed.Logs))!.DebugName!, Skip);

        // Second Undo removes Logs; now Undo is disabled again (cannot undo "tool" from Skip's page) and focus moves to Done
        Focused.Clear();
        Press("Undo");
        Assert.Equal(Potion, Skip);
        Assert.Contains("-Undo", Buttons);
        Assert.Contains("Done", Focused);

        // Back to the form: Undo still undoes "tool"
        Assert.True(_page.Back(_ctx));
        Frame();
        Assert.True(_page.Editor.History.CanUndo(Mod));
        Assert.True(_page.Editor.Undo(_page.Target, Mod, _ctx.NowMs));
        Assert.Equal(Potion, Saved.Tool);
    }

    [Fact]
    public void Remove_all_outside_chosen_and_empty_search_in_chosen_move_focus_to_done()
    {
        Assert.True(_page.Open("owner:" + Mod, _ctx));
        Frame();
        Press("1 item###" + Field("skip").Key);
        _view = 1;  // All items
        Frame();
        Frame();
        Focused.Clear();
        Press("Remove all");
        Assert.Equal("", Skip);
        Assert.Contains("-Remove all", Buttons);
        Assert.Contains("Done", Focused);

        // Restore two items, filter Chosen so only one matches, remove it -> 0 rows visible -> Done gets focus
        Press("Undo");
        _view = 1;
        Frame();
        Frame();
        Press("item." + CatalogSeed.Logs);
        _type = "potion";
        Frame();
        _view = 0;  // Chosen with "potion" still typed
        Frame();
        Frame();
        Assert.Single(Rows);
        Focused.Clear();
        Press("item." + CatalogSeed.Potion);
        Assert.Empty(Rows);
        Assert.Contains("Done", Focused);
    }

    [Fact]
    public void Loading_catalog_does_not_trap_focus_on_done()
    {
        GameItemCatalog.ResetForTests();
        GameItemCatalog.Synchronous = true;
        GameItemCatalog.IdsOverride = () => null;  // not ready yet
        Assert.True(_page.Open("owner:" + Mod, _ctx));
        Frame();
        Press("No item###" + Field("bait").Key);
        Assert.Contains("Done", Focused);  // focused once on open
        Focused.Clear();
        Frame();
        Assert.DoesNotContain("Done", Focused);  // must NOT re-focus Done every frame while loading
    }

    [Fact]
    public void External_file_edit_while_page_is_open_is_not_clobbered_by_a_quick_click()
    {
        Assert.True(_page.Open("owner:" + Mod, _ctx));
        Frame();
        Press("1 item###" + Field("skip").Key);
        _view = 1;  // All items
        Frame();
        Frame();

        // External edit writes Logs to the file and reloads it; click Ore only 50 ms later (within FormRefreshMs = 250 ms)
        var logsName = GameItemCatalog.Get(new ItemId(CatalogSeed.Logs))!.DebugName!;
        var oreName = GameItemCatalog.Get(new ItemId(CatalogSeed.Ore))!.DebugName!;
        File.WriteAllText(_file.FilePath, $$"""{ "skip": ["{{Potion}}", "{{logsName}}"] }""");
        _file.Reload();

        _press = "item." + CatalogSeed.Ore;
        _ctx.NowMs -= 1450;  // +50 ms net (< 250 ms FormRefreshMs)
        Frame();
        Assert.Null(_press);
        var saved = Saved.Skip;
        Assert.Contains(Potion, saved);
        Assert.Contains(logsName, saved);
        Assert.Contains(oreName, saved);
    }

    [Fact]
    public void Opening_and_closing_writes_nothing_and_quoted_handles_unicode_and_escapes()
    {
        var before = File.ReadAllText(_file.FilePath);
        Assert.True(_page.Open("owner:" + Mod, _ctx));
        Frame();
        Press("1 item###" + Field("skip").Key);
        Assert.True(_page.Back(_ctx));
        Frame();
        ConfigScreens.RunCommits();
        Assert.Equal(before, File.ReadAllText(_file.FilePath));
        Assert.False(_page.Editor.History.CanUndo(Mod));

        // ConfigScreens.Quoted round-trips quotes, backslashes, line breaks and non-Latin letters
        string[] texts = ["Äpfel \"gut\"", @"剣\盾", "Зелье\n1", "물약\r\n\"최상\"", "обычный текст"];
        var formatted = SettingItemLists.Format(Many, texts);
        Assert.Equal(texts, SettingItemLists.Parse(Many, formatted));
        Assert.True(_file.TrySet("skip", formatted, out var err), err);
        Assert.Equal(texts, Saved.Skip);
        Assert.Equal(texts, SettingItemLists.Parse(Many, Field("skip").Value));
    }

    public sealed class ExtraLootConfig
    {
        [Synced, ItemPicker]
        public List<string> ServerSkip { get; set; } = ["Consumable_Potion_Mana_T5", "OtherMod_One"];

        [Personal("your filter", ServerReads = true), ItemPicker]
        public string Preferred { get; set; } = "";
    }

    [Fact]
    public void Synced_locked_personal_no_icons_and_two_forms_work_safely()
    {
        var other = HostAccess.CreateContext(new ModInfo("other-loot", "Other Loot", "1.0.0", _root), 0, _root);
        var prev = HostAccess.Current;
        var prevPic = SettingItems.Picture;
        HostAccess.Current = other;
        ConfigFile otherFile;
        try { otherFile = Config.Register<ExtraLootConfig>(); }
        finally { HostAccess.Current = prev; }
        try
        {
            // Server locks ServerSkip
            using (var doc = System.Text.Json.JsonDocument.Parse("""{ "serverSkip": ["Consumable_Potion_Mana_T5"] }"""))
                otherFile.ApplyServerValues(doc.RootElement, initial: true);

            // No icons in this game build: drawing must never throw
            SettingItems.Picture = _ => null;

            // Open form 1 (Mod), open Skip's item page, close it, then open form 2 (other-loot)
            Assert.True(_page.Open("owner:" + Mod, _ctx));
            Frame();
            Press("1 item###" + Field("skip").Key);
            Assert.NotNull(_page.ItemsOf);
            Assert.True(_page.Open("owner:other-loot", _ctx));
            Frame();
            Assert.Null(_page.ItemsOf);

            var fields = SettingsOwners.Source("other-loot")!.Owner().Fields;
            var synced = fields.Single(f => f.Key == otherFile.Id + "/serverSkip");
            Assert.False(synced.Editable);
            _page.OpenItems(synced, synced.Value);
            Assert.Null(_page.ItemsOf);  // locked setting never opens the picker

            var personal = fields.Single(f => f.Key == otherFile.Id + "/preferred");
            Assert.False(string.IsNullOrEmpty(personal.Note));  // ServerReads note carried to inspector
            Press("No item###" + personal.Key);
            Assert.Equal(personal.Key, _page.ItemsOf);
            Press("item." + CatalogSeed.Logs);
            Assert.Null(_page.ItemsOf);
            ConfigScreens.RunCommits();
            Assert.Equal(GameItemCatalog.Get(new ItemId(CatalogSeed.Logs))!.DebugName, ((ExtraLootConfig)otherFile.ValueObject).Preferred);
        }
        finally
        {
            SettingItems.Picture = prevPic;
            other.Retire();
        }
    }

    [Fact]
    public void Narrow_rows_drop_the_redundant_column_so_item_names_stay_readable()
    {
        Assert.True(_file.TrySet("skip", $"[\"{Potion}\", \"NoSuchItem\"]", out var err), err);
        Assert.True(_page.Open("owner:" + Mod, _ctx));
        Frame();
        Press("2 items###" + Field("skip").Key);

        // Simulate a narrow panel at the largest menu size (150%): Chosen drops the redundant Chosen badge (keeping Remove),
        // unknown items keep the "Not in this game" badge (dropping Remove), and All items keeps the Chosen badge (dropping Remove).
        var prevCursor = FakeUiTable.CustomCursor;
        try
        {
            FakeUiTable.CustomCursor = c =>
            {
                (c.WindowX, c.WindowY, c.WindowWidth, c.WindowHeight) = (356, 154, 520, 760);
                return c;
            };
            _ctx.Scale = 1.5f;
            Frame();
            var known = Rows.Single(r => r.Title == "Superior Mana Potion");
            Assert.Equal("Remove", known.Trailing);
            Assert.True(string.IsNullOrEmpty(known.Badge));
            var unknown = Rows.Single(r => r.Title == "NoSuchItem");
            Assert.True(string.IsNullOrEmpty(unknown.Trailing));
            Assert.Equal("Not in this game", unknown.Badge);

            _view = 1;  // All items
            Frame();
            Frame();
            var inAll = Rows.Single(r => r.Title == "Superior Mana Potion");
            Assert.True(string.IsNullOrEmpty(inAll.Trailing));
            Assert.Equal("Chosen", inAll.Badge);
            var unchosen = Rows.Single(r => r.Title == "Wood Logs");
            Assert.Equal("Add", unchosen.Trailing);
            Assert.True(string.IsNullOrEmpty(unchosen.Badge));
        }
        finally
        {
            FakeUiTable.CustomCursor = prevCursor;
            _ctx.Scale = 1f;
        }
    }
}
