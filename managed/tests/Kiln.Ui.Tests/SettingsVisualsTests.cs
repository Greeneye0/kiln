// SPDX-License-Identifier: MIT
// Visual pickers and units for typed config settings (SettingsVisuals.cs; lane C6 of the in-game UI redesign, plate 16): an
// enum whose options all carry [Swatch] is swatches, one whose options all name a known [ItemIcon] item is item slots (named by
// the item), a mixed or partly tagged one or an unknown item stays the drop-down (logged once); the tiles wrap to a second line
// and past two lines are the drop-down again; units after a no-break space; a tile choice is one Undo step; a locked setting
// keeps its visual (drawn disabled); the config file is the same as without the tags. No game.
using Kiln.FakeUi;
using Xunit;

#pragma warning disable KILNX033 // the redesign's experimental surface and the display tags under test

namespace Kiln.SettingsVisualsTests;

public enum CompassColour { [Swatch("#F5C558")] Gold, [Swatch("#93CDDB")] Frost, [Swatch("#BE9CDB")] Heather, [Swatch("#A5C890")] Leaf }
public enum MixedTags { [Swatch("#F5C558")] Gold, [ItemIcon("Material_T1_Resin")] Resin }
public enum PartColour { [Swatch("#F5C558")] Gold, Frost }
public enum Offering
{
    [ItemIcon("Material_T1_Flame_Essence_Spark")] Spark,
    [ItemIcon("Material_T1_Resin")] Resin,
    [ItemIcon("0x6efc6fe1")] Amber,
}
public enum Unknown { [ItemIcon("Material_T1_Flame_Essence_Spark")] Spark, [ItemIcon("No_Such_Item")] Nothing }

public sealed class Looks
{
    public CompassColour CompassColour { get; set; } = CompassColour.Gold;
    public Offering TrackedOffering { get; set; } = Offering.Spark;
    public MixedTags Mixed { get; set; } = MixedTags.Gold;
    public PartColour Part { get; set; } = PartColour.Gold;
    public Unknown Unknown { get; set; } = Unknown.Spark;
    [Range(40, 240, 10, Unit = "m")] public int TrackingRadius { get; set; } = 160;
    [Range(0, 1, 0.05, Unit = "%")] public double Share { get; set; } = 0.5;
    [Synced] public CompassColour ServerColour { get; set; } = CompassColour.Frost;
}

public sealed class TilesAndUnitsTests
{
    [Theory]
    // 845 units: the plate's form row at 1080p; 45 % of it holds 9 swatches (pitch 40) or 7 slots (pitch 55) a line
    [InlineData(4, SettingTiles.Swatch, 845, 4, 1)]
    [InlineData(9, SettingTiles.Swatch, 845, 9, 1)]
    [InlineData(10, SettingTiles.Swatch, 845, 9, 2)]
    [InlineData(18, SettingTiles.Swatch, 845, 9, 2)]
    [InlineData(4, SettingTiles.Slot, 845, 4, 1)]
    [InlineData(8, SettingTiles.Slot, 845, 7, 2)]
    [InlineData(14, SettingTiles.Slot, 845, 7, 2)]
    public void Tiles_fill_a_line_then_wrap_to_a_second(int count, float tile, float row, int perLine, int lines)
    {
        var l = SettingTiles.Layout(count, tile, row * SettingTiles.RowShare);
        Assert.NotNull(l);
        Assert.Equal((perLine, lines), (l.Value.PerLine, l.Value.Lines));
        Assert.True(l.Value.Width <= row * SettingTiles.RowShare);
    }

    [Theory]
    [InlineData(19, SettingTiles.Swatch, 845)]   // past two lines: the drop-down
    [InlineData(15, SettingTiles.Slot, 845)]
    [InlineData(0, SettingTiles.Slot, 845)]
    [InlineData(3, SettingTiles.Slot, 40)]       // not even one tile fits
    public void Past_two_lines_it_is_the_drop_down(int count, float tile, float row) =>
        Assert.Null(SettingTiles.Layout(count, tile, row * SettingTiles.RowShare));

    [Fact]
    public void Tiles_sit_on_their_lines_and_the_second_line_adds_to_the_row()
    {
        var l = SettingTiles.Layout(10, SettingTiles.Swatch, 380)!.Value;
        Assert.Equal((0f, 0f), l.At(0));
        Assert.Equal((40f, 0f), l.At(1));
        Assert.Equal((0f, 40f), l.At(9));
        Assert.Equal(9 * 32 + 8 * 8, l.Width);
        Assert.Equal(72, l.Height);
        var f = new SettingField
        {
            Key = "c", Label = "C", Kind = SettingControl.Choice, Visual = SettingVisual.Swatches,
            Choices = [.. Enumerable.Range(0, 10).Select(i => new SettingChoice("O" + i, "O" + i) { Swatch = new Color(1, 2, 3) })],
        };
        Assert.Equal(40, SettingTiles.ExtraHeight(f, 845));
        Assert.Equal(0, SettingTiles.ExtraHeight(f with { Choices = f.Choices.Take(4).ToArray() }, 845));
        Assert.Null(SettingTiles.Of(f with { Visual = SettingVisual.None }, 845));   // a drop-down
    }

    [Fact]
    public void A_settings_row_is_one_compact_line_and_grows_only_for_a_note_tiles_or_an_error()
    {
        // 0.2.0-dev.32.3 (HadToRegister): 48 units for a name and its picker (was 78 for every row), 62 with a note under the
        // name, a tile block's height and its margins when taller, an error's line under the row; the text scale grows the
        // text's lines, not the tiles
        Assert.Equal(48, PageSettings.FieldRowUnits(false, false, 0));
        Assert.True(PageSettings.FieldRowUnits(false, false, 0) <= 78 * 0.62f);   // at least 38 % lower than before
        Assert.Equal(62, PageSettings.FieldRowUnits(true, false, 0));
        Assert.Equal(48, PageSettings.FieldRowUnits(false, false, SettingTiles.Swatch));       // one line of swatches fits
        Assert.Equal(62, PageSettings.FieldRowUnits(true, false, SettingTiles.Slot));          // and one of item slots
        Assert.Equal(72 + 14, PageSettings.FieldRowUnits(true, false, 72));                    // two lines of swatches
        Assert.Equal(48 + 22, PageSettings.FieldRowUnits(false, true, 0));
        Assert.Equal(48 * 1.5f, PageSettings.FieldRowUnits(false, false, 0, 1.5f));
        Assert.Equal(72 + 14, PageSettings.FieldRowUnits(false, false, 72, 1.1f));
        // the pickers fit a one-line row with a margin over and under them
        Assert.True(PageSettings.ControlRow + 2 * 6 <= PageSettings.FieldRow);
    }

    [Fact]
    public void The_directory_puts_Kiln_on_one_line_and_lists_mods_in_one_line_rows()
    {
        // HadToRegister 12-01 (option c, his pick): Kiln's two owners side by side on one 48-unit line instead of two 82-unit
        // rows, and the mod rows one line of 48 units (was 82), so about twice as many mods show
        Assert.Equal(48, PageSettings.KilnTile);
        Assert.Equal(PageSettings.FieldRow, PageSettings.ModRow);
        Assert.True(PageSettings.ModRow <= 82 * 0.6f);
        // the mod's icon stays clearly visible: its slot (the icon and a 2-unit frame each side) keeps a margin in the row
        Assert.True(PageSettings.ModIcon >= 32);
        Assert.True(PageSettings.ModIcon + 2 * 2 + 2 * 4 <= PageSettings.ModRow);
    }

    [Fact]
    public void A_directory_line_drops_its_count_before_it_cuts_the_name()
    {
        // kiln.ui.widgets' row cuts the name off where the columns on its right begin (at the largest Kiln size and text scale
        // Kiln's tile showed "Ki" beside "8 settings" and Modified): the count goes first, then the name ends in "…"
        static float W(string text, GameTextStyle style, float size) => text.Length * 10;  // 10 pixels a letter
        // a tile at 1 pixel a unit: 13 + 22 + 12 on the left, 13 + 24 + 12 + 2 on the right, Modified's badge 36 + 80 and 12
        Assert.Equal(("Kiln", "8 settings"), PageSettings.FitLine("Kiln", "8 settings", "Modified", true, true, 552, 1, 1, W));
        Assert.Equal(("Kiln", (string?)null), PageSettings.FitLine("Kiln", "8 settings", "Modified", true, true, 300, 1, 1, W));
        var cut = PageSettings.FitLine("Kiln", "8 settings", "Modified", true, true, 250, 1, 1, W);
        Assert.Equal(("K…", (string?)null), cut);
        // a tile without its picture has no icon space: its name has those 34 units too
        Assert.Equal(("Kiln", "8 settings"), PageSettings.FitLine("Kiln", "8 settings", "Modified", true, false, 360, 1, 1, W));
        Assert.Equal(("Kiln", (string?)null), PageSettings.FitLine("Kiln", "8 settings", "Modified", true, true, 360, 1, 1, W));
        // a mod row: 13 + 38 + 15 on the left, the badge's column at least 147 and the count's at least 54
        const string name = "Ashen Roads: Inventory, Crafting and Storage Overhaul";
        Assert.Equal((name, "10 settings"), PageSettings.FitLine(name, "10 settings", "Modified", false, true, 1000, 1, 1, W));
        Assert.Equal((name, "10 settings"), PageSettings.FitLine(name, "10 settings", null, false, true, 780, 1, 1, W));
        var row = PageSettings.FitLine(name, "10 settings", "Modified", false, true, 780, 1, 1, W);
        Assert.Null(row.Count);
        Assert.EndsWith("…", row.Title);
        Assert.True(W(row.Title, GameTextStyle.UiListName, 0) <= 780 - (13 + 38 + 15 + 13 + 24 + 12 + 2) - (147 + 12));
        // the units are pixels at the scale given
        Assert.Equal(("Kiln", "8 settings"), PageSettings.FitLine("Kiln", "8 settings", "Modified", true, true, 552 * 1.5f, 1.5f, 1, W));
        // the widget draws a badge's words and a tile's name at the player's text scale (a size given is measured as given)
        static float Sized(string text, GameTextStyle style, float size) => text.Length * (size > 0 ? size : 20) / 2;
        Assert.Equal(("Kiln", "8 settings"), PageSettings.FitLine("Kiln", "8 settings", "Modified", true, true, 390, 1, 1, Sized));
        Assert.Equal(("Kiln", (string?)null), PageSettings.FitLine("Kiln", "8 settings", "Modified", true, true, 390, 1, 1.4f, Sized));
    }

    [Fact]
    public void The_inspector_names_and_explains_a_setting_one_step_down_the_type_scale()
    {
        // HadToRegister 12-01: the description needed a scroll bar; the name is a subsection title (30 units, was the window
        // title's 43) and what it does is control text (21 units, was the body's 24)
        Assert.Equal(GameTextStyle.UiSubsection, SettingsInspector.TitleStyle);
        Assert.Equal(GameTextStyle.UiControl, SettingsInspector.AboutStyle);
        // plate 16's line gap between the name and what it does is kept: 11 units with the old type (51 between the middles of
        // 43 x 1.10 and 24 x 1.36), within a unit of it with the new (30 x 1.15 and 21 x 1.26)
        var oldGap = 51 - (43 * 1.10f + 24 * 1.36f) / 2;
        var newGap = SettingsInspector.TitleToAbout - (30 * 1.15f + 21 * 1.26f) / 2;
        Assert.InRange(newGap - oldGap, -1f, 1f);
        // seven lines of what it does take at least 40 units less than before
        Assert.True(7 * 24 * 1.36f - 7 * 21 * 1.26f >= 40);
    }

    [Fact]
    public void A_row_has_a_second_line_only_for_a_lock_a_next_launch_change_or_a_chosen_tile()
    {
        var toggle = new SettingField { Key = "t", Label = "Looting", Kind = SettingControl.Toggle, Value = true, Default = true };
        Assert.Null(PageSettings.NoteOf(toggle, true, null));
        Assert.Equal("Server-locked", PageSettings.NoteOf(toggle with { Locked = "Server-locked" }, true, null));
        Assert.NotNull(PageSettings.NoteOf(toggle with { RequiresRestart = true }, true, null));
        // a change waiting for the next launch: its Needs restart badge sits beside the name, no line of its own
        Assert.Null(PageSettings.NoteOf(toggle with { RequiresRestart = true, Value = false, Active = true }, false, null));
        var swatches = new SettingField
        {
            Key = "c", Label = "Compass colour", Kind = SettingControl.Choice, Visual = SettingVisual.Swatches, Value = "Frost", Default = "Gold",
            Choices = [new("Gold", "Gold") { Swatch = new Color(1, 1, 1) }, new("Frost", "Frost") { Swatch = new Color(2, 2, 2) }],
        };
        Assert.Equal("Frost", PageSettings.NoteOf(swatches, "Frost", SettingTiles.Of(swatches, 845)));
    }

    [Fact]
    public void The_needs_restart_badge_sits_beside_the_name_only_where_both_fit_left_of_the_picker()
    {
        // 1080p at 100 %: "Chest range" (127) and the badge (152) beside a slider, 624 units of room
        Assert.True(PageSettings.BadgeBeside(127, 152, 624, 12));
        // a long name keeps 40 % of the room or more, cut, the badge beside it
        Assert.True(PageSettings.BadgeBeside(560, 152, 624, 12));
        // the smallest canvas (Kiln size 150 % at 1080p, 203 units of room): the name would be cut to "Ches..." and the badge
        // run into the slider, so it goes under the name
        Assert.False(PageSettings.BadgeBeside(127, 152, 203, 12));
        // a short name still fits whole beside it there
        Assert.True(PageSettings.BadgeBeside(30, 152, 203, 12));
        // beside: what is left for the name never goes below 0, the badge never past the room
        foreach (var (label, badge, room) in new[] { (127f, 152f, 624f), (560f, 152f, 624f), (30f, 152f, 203f), (0f, 152f, 164f) })
            if (PageSettings.BadgeBeside(label, badge, room, 12)) Assert.True(room - badge - 12 >= 0);
    }

    [Fact]
    public void A_sliders_nudge_buttons_take_their_room_from_its_track_in_a_narrow_row_not_from_the_name()
    {
        // ControlWidth reads nothing of the UI for a slider
        var f = new SettingField { Key = "r", Label = "Chest range", Kind = SettingControl.Slider, Min = 0, Max = 100, Step = 5 };
        // 1080p at 100 %: an 866-unit row, the slider and its - / + buttons' 56 units (274)
        Assert.Equal(218 + PageSettings.SliderNudgeUnits, PageSettings.ControlWidth(null!, f, null, 866, 1));
        Assert.Equal(2 * (218 + PageSettings.SliderNudgeUnits), PageSettings.ControlWidth(null!, f, null, 2 * 866, 2));
        // the smallest canvas (Kiln size 150 % at 1080p): a 445-unit row. Half of it, so the name keeps about the 203 units it
        // had before the buttons (274 would leave it 147: "Frames a second", "Background opacity" cut)
        var narrow = PageSettings.ControlWidth(null!, f, null, 445, 1);
        Assert.Equal(222.5f, narrow);
        Assert.True(445 - narrow - 24 >= 198);
        // ... with the track still well over two knobs (the slider's floor): 2 pads, the value's gap and 52 units, the buttons
        Assert.True(narrow - 2 * 9 - 14 - 52 - PageSettings.SliderNudgeUnits >= 80);
        // never narrower than the slider alone
        Assert.Equal(218f, PageSettings.ControlWidth(null!, f, null, 300, 1));
    }

    [Fact]
    public void A_unit_follows_its_number_after_a_no_break_space()
    {
        Assert.Equal(" m", SettingsText.UnitSuffix("m"));
        Assert.Equal(" m", SettingsText.UnitSuffix(" m "));
        Assert.Equal("%", SettingsText.UnitSuffix("%"));
        Assert.Equal("°", SettingsText.UnitSuffix("°"));
        Assert.Equal("", SettingsText.UnitSuffix(null));
        Assert.Equal("", SettingsText.UnitSuffix("  "));
        var f = new SettingField { Key = "r", Label = "R", Kind = SettingControl.Slider, Min = 40, Max = 240, Step = 10, Unit = SettingsText.UnitSuffix("m") };
        Assert.Equal("180 m", SettingsText.Number(f, 180));
        Assert.Equal("40–240 m", SettingsText.Range(f));
        Assert.Equal("%.0f m", SettingsText.SliderFormat(f));
        Assert.Equal("%.0f m", WidgetsNative.SliderFormat(SettingsText.SliderFormat(f)));   // the widget's format filter keeps it
        Assert.Equal([("Current", "180 m"), ("Default", "160 m"), ("Range", "40–240 m"), ("Increment", "10 m")],
            SettingsFacts.Value(f with { Default = 160.0 }, 180.0));
    }

    [Fact]
    public void A_swatch_or_item_setting_lists_its_choices_as_tiles_not_words()
    {
        var swatches = new SettingField
        {
            Key = "c", Label = "Compass colour", Kind = SettingControl.Choice, Visual = SettingVisual.Swatches, Value = "Gold", Default = "Gold",
            Choices = [new("Gold", "Gold") { Swatch = new Color(0xf5, 0xc5, 0x58) }, new("Frost", "Frost") { Swatch = new Color(0x93, 0xcd, 0xdb) }],
        };
        Assert.Equal([("Current", "Gold"), ("Default", "Gold")], SettingsFacts.Value(swatches, "Gold"));
        Assert.Equal([("Current", "Gold"), ("Default", "Gold"), ("Choices", "Gold · Frost")],
            SettingsFacts.Value(swatches with { Visual = SettingVisual.None }, "Gold"));
    }

    private sealed class Store : ISettingsTarget
    {
        public readonly List<(string Key, object Value)> Sets = [];
        public void Set(string owner, string key, object value) => Sets.Add((key, value));
    }

    [Fact]
    public void A_tile_choice_is_one_undo_step_and_a_locked_setting_takes_none()
    {
        var e = new SettingsEditor();
        var s = new Store();
        var colour = new SettingField
        {
            Key = "colour", Label = "Compass colour", Kind = SettingControl.Choice, Visual = SettingVisual.Swatches, Value = "Gold", Default = "Gold",
            Choices = [new("Gold", "Gold") { Swatch = new Color(1, 1, 1) }, new("Frost", "Frost") { Swatch = new Color(2, 2, 2) }],
        };
        e.Change(s, "altars", colour, "Frost", false, 0);   // what the tile's click does (as the drop-down's choice)
        Assert.Equal([("colour", (object)"Frost")], s.Sets);
        Assert.Equal(1, e.History.Count("altars"));
        Assert.True(e.Undo(s, "altars", 5000));
        Assert.Equal(("colour", (object)"Gold"), s.Sets[^1]);
        e.Change(s, "altars", colour with { Locked = "Server-locked" }, "Frost", false, 6000);
        Assert.Equal(2, s.Sets.Count);
        Assert.False(e.History.CanUndo("altars"));
    }
}

[Collection(UiSerial.Name)]
public sealed class VisualSourceTests : IDisposable
{
    private const string Mod = "flame-altars";
    private readonly IKilnBackend _previous = Backend.Current;
    private readonly string _previousRoot = KilnPaths.Root;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "kiln-settingsvisuals-" + Guid.NewGuid().ToString("N"));
    private readonly ModContext _mod;
    private readonly ConfigFile _file;
    private readonly List<string> _warned = [];
    private readonly Func<string, ItemId?> _lookup = SettingItems.Lookup;
    private readonly Func<ItemId, string?> _name = SettingItems.NameOf;
    private readonly Func<ItemId, ItemRarity?> _rarity = SettingItems.RarityOf;

    private static readonly Dictionary<string, (uint Id, string Name, ItemRarity? Rarity)> Catalog = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Material_T1_Flame_Essence_Spark"] = (0x5b9329b8, "Spark", null),
        ["Material_T1_Resin"] = (0xf4f57bb1, "Resin", ItemRarity.Common),
        ["0x6efc6fe1"] = (0x6efc6fe1, "Amber", ItemRarity.Rare),
    };

    public VisualSourceTests()
    {
        FakeUiTable.Install();
        Backend.Current = new FakeUiTable.Backend();
        UiNative.ResetForTests();
        Directory.CreateDirectory(Path.Combine(_root, "config"));
        KilnPaths.Root = _root;
        KilnPaths.Config = null!;
        Config.Reset();
        ConfigScreens.ResetForTests();
        SettingsOwners.ResetForTests();
        SettingItems.Reset();
        SettingItems.Lookup = text => Catalog.TryGetValue(text, out var c) ? new ItemId(c.Id) : null;
        SettingItems.NameOf = id => Catalog.Values.FirstOrDefault(c => c.Id == id.Value).Name;
        SettingItems.RarityOf = id => Catalog.Values.FirstOrDefault(c => c.Id == id.Value).Rarity;
        _mod = HostAccess.CreateContext(new ModInfo(Mod, "Flame Altars", "1.0.0", _root), 0, _root);
        var previous = HostAccess.Current;
        HostAccess.Current = _mod;
        try { Config.Register<Looks>(); }
        finally { HostAccess.Current = previous; }
        _file = Config.All.Single(f => f.ModId == Mod);
    }

    public void Dispose()
    {
        SettingItems.Lookup = _lookup;
        SettingItems.NameOf = _name;
        SettingItems.RarityOf = _rarity;
        SettingItems.Reset();
        ConfigScreens.ResetForTests();
        SettingsOwners.ResetForTests();
        _mod.Retire();
        Config.Reset();
        KilnPaths.Root = _previousRoot;
        KilnPaths.Config = null!;
        Backend.Current = _previous;
        UiNative.ResetForTests();
        FakeUiTable.Free();
        try { Directory.Delete(_root, true); }
        catch (IOException) { }
    }

    private SettingField Field(string path) => SettingsOwners.Source(Mod)!.Owner().Fields.Single(f => f.Key == _file.Id + "/" + path);

    private ConfigEntry Entry(string path) => _file.Entries.Single(e => e.Path == path);

    [Fact]
    public void All_swatches_are_swatches_and_all_known_items_are_item_slots_named_by_the_item()
    {
        var colour = Field("compassColour");
        Assert.Equal((SettingControl.Choice, SettingVisual.Swatches), (colour.Kind, colour.Visual));
        Assert.Equal(["Gold", "Frost", "Heather", "Leaf"], colour.Choices.Select(c => c.Label));
        Assert.Equal(new Color(0xf5, 0xc5, 0x58), colour.Choices[0].Swatch);
        Assert.Equal("Gold", colour.Value);   // the value stays the option's name
        var offering = Field("trackedOffering");
        Assert.Equal(SettingVisual.Items, offering.Visual);
        Assert.Equal(["Spark", "Resin", "Amber"], offering.Choices.Select(c => c.Label));
        Assert.Equal(["Spark", "Resin", "Amber"], offering.Choices.Select(c => c.Value));
        Assert.Equal([0x5b9329b8u, 0xf4f57bb1u, 0x6efc6fe1u], offering.Choices.Select(c => c.Item.Value));
        Assert.Equal(new Color?[] { null, new Color(0xa1, 0xae, 0x96), new Color(0x78, 0xa1, 0xdb) }, offering.Choices.Select(c => c.Rarity));
        Assert.Equal("Resin", SettingsText.Value(offering, "Resin"));
    }

    [Fact]
    public void A_mixed_or_partly_tagged_enum_stays_a_drop_down()
    {
        Assert.Equal(SettingVisual.None, Field("mixed").Visual);
        Assert.Equal(["Gold", "Resin"], Field("mixed").Choices.Select(c => c.Label));
        Assert.Equal(SettingVisual.None, Field("part").Visual);
        Assert.All(Field("part").Choices, c => Assert.Null(c.Swatch));
    }

    [Fact]
    public void An_unknown_item_keeps_the_drop_down_and_is_logged_once_naming_the_mod_and_setting()
    {
        var (visual, choices) = SettingVisuals.Of(Entry("unknown"), () => "Flame Altars (flame-altars): setting 'Unknown'", _warned.Add);
        Assert.Equal(SettingVisual.None, visual);
        Assert.Equal(["Spark", "Nothing"], choices.Select(c => c.Label));
        SettingVisuals.Of(Entry("unknown"), () => "Flame Altars (flame-altars): setting 'Unknown'", _warned.Add);
        var line = Assert.Single(_warned);
        Assert.Contains("Flame Altars (flame-altars): setting 'Unknown'", line);
        Assert.Contains("\"No_Such_Item\" of option Nothing", line);
        Assert.Equal(SettingVisual.None, Field("unknown").Visual);
    }

    [Fact]
    public void An_item_is_its_debug_name_in_any_case_never_a_display_name()
    {
        var previous = SettingItems.WorldLookup;
        try
        {
            var crate = new ItemInfo(new ItemId(0x1234abcd), "my-mod.crate", "Stout Crate", 20, ItemCategory.Materials, ItemRarity.Common,
                IsGear: false, LevelMin: 0, LevelMax: 0, EquipSlot: 0, Flags: 0, Guid: Guid.Empty);
            var resin = new ItemInfo(new ItemId(0xf4f57bb1), "Material_T1_Resin", "Resin", 50, ItemCategory.Materials, ItemRarity.Common,
                IsGear: false, LevelMin: 0, LevelMax: 0, EquipSlot: 0, Flags: 0, Guid: Guid.Empty);
            // as Items.Lookup answers in a host's world: debug names in any case, and display names too
            SettingItems.WorldLookup = text => text.ToLowerInvariant() switch
            {
                "my-mod.crate" or "stout crate" => crate,
                "material_t1_resin" or "resin" => resin,
                _ => null,
            };
            Assert.Equal(new ItemId(0xf4f57bb1), SettingItems.LookupItem("material_t1_resin"));  // the catalog Kiln ships, any case
            Assert.Equal(new ItemId(0x1234abcd), SettingItems.LookupItem("My-Mod.Crate"));        // a mod's new item, by its debug name
            // a display name would be item slots in the host's world only (a list in the main menu, on a joined client): never
            Assert.Null(SettingItems.LookupItem("Resin"));
            Assert.Null(SettingItems.LookupItem("Stout Crate"));
        }
        finally
        {
            SettingItems.WorldLookup = previous;
        }
    }

    // a number names an item of the shipped list also when that entry has no name of its own (a character look: since
    // 0.2.0-dev.32.9 its name column, the debug name, is no name), as it did before
    [Fact]
    public void An_item_number_of_the_shipped_list_is_an_item_without_a_name_too()
    {
        Assert.Equal(new ItemId(3039438419), SettingItems.LookupItem("3039438419"));  // VC_Beard01_full
        Assert.Equal(new ItemId(3039438419), SettingItems.LookupItem("0xb52a2653"));
        Assert.Equal(new ItemId(3039438419), SettingItems.LookupItem("vc_beard01_full"));
        Assert.Null(SettingItems.LookupItem("0x00000001"));
    }

    [Fact]
    public void Units_reach_the_slider_and_Kilns_percent_stays_attached()
    {
        Assert.Equal(" m", Field("trackingRadius").Unit);
        Assert.Equal("180 m", SettingsText.Number(Field("trackingRadius"), 180));
        Assert.Equal("%", Field("share").Unit);
        Assert.Equal("", Field("compassColour").Unit);
    }

    [Fact]
    public void A_server_locked_swatch_setting_keeps_its_swatches_drawn_disabled()
    {
        using (var held = System.Text.Json.JsonDocument.Parse("""{ "serverColour": "Heather" }"""))
            _file.ApplyServerValues(held.RootElement, initial: true);
        var f = Field("serverColour");
        Assert.False(f.Editable);
        Assert.Equal(SettingVisual.Swatches, f.Visual);
        Assert.Equal("Heather", f.Value);
    }

    [Fact]
    public void A_tile_choice_saves_the_options_name_and_undo_puts_it_back()
    {
        var before = File.ReadAllText(_file.FilePath);
        var e = new SettingsEditor();
        var target = new SettingsOwners.Target();
        e.Change(target, Mod, Field("compassColour"), "Heather", false, 0);
        ConfigScreens.RunCommits();
        Assert.Equal(CompassColour.Heather, _file.Get("compassColour"));
        var saved = File.ReadAllText(_file.FilePath);
        Assert.Contains("\"compassColour\": \"Heather\"", saved);
        Assert.DoesNotContain("#BE9CDB", saved, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(before.Replace("\"compassColour\": \"Gold\"", "\"compassColour\": \"Heather\"", StringComparison.Ordinal), saved);
        Assert.True(e.Undo(target, Mod, 5000));
        ConfigScreens.RunCommits();
        Assert.Equal(CompassColour.Gold, _file.Get("compassColour"));
        Assert.Equal(before, File.ReadAllText(_file.FilePath));
    }
}
