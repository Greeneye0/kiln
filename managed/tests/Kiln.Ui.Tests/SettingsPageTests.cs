// SPDX-License-Identifier: MIT
// The Kiln shell's Settings section without drawing (SettingsForm.cs, KilnSettingsPage.cs, SettingsInspector.cs' facts,
// UiSettingsActions.cs; lane C3 of the in-game UI redesign, plates 02, 16, 17): a key's words, numbers and ranges, line
// wrapping; the Modified / Needs restart markers; the directory's search and order; live apply with one Undo step per gesture,
// Undo, Reset to defaults keeping locked values; a mod's configs as fields and a change saved through ConfigScreens' tick;
// Settings > Kiln (kiln.json's new game-look keys); mods' action rows; the page's routes. No game.
using Kiln.FakeUi;
using Xunit;

#pragma warning disable KILNX033 // the redesign's experimental surface

namespace Kiln.SettingsPageTests;

public enum PinPriority
{
    NearestAltar = 0,
    HighestLevel = 1,
    PinnedAltar = 2,
}

public sealed class MapSection
{
    [Comment("Mark your pinned Flame Altar on the compass.")]
    public bool ShowAltarPins { get; set; } = true;

    [Comment("Choose how far from a Flame Altar its compass pin remains visible.")]
    [Range(40, 240, 10), RequiresRestart]
    public int TrackingRadius { get; set; } = 160;

    public PinPriority PinPriority { get; set; } = PinPriority.NearestAltar;
}

public sealed class AltarConfig
{
    public MapSection MapAndCompass { get; set; } = new();

    [Range(0, 1, 0.05)]
    public double GlowStrength { get; set; } = 0.5;

    [Range(1, 10, SoftMax = true)]
    public int LedgerPages { get; set; } = 3;

    public TimeSpan Refresh { get; set; } = TimeSpan.FromSeconds(30);

    public string Greeting { get; set; } = "Well met";
}

public sealed class KilnOwnConfig
{
    public bool MainMenuFooter { get; set; } = true;
}

// The test assembly's namespace Kiln.Ui (GameTextStyleTests) hides the class Kiln.Ui here: its public method through reflection.
internal static class UiApi
{
    private static readonly System.Reflection.MethodInfo Add =
        typeof(UiSettingsActions).Assembly.GetType("Kiln.Ui")!.GetMethod("AddSettingsActions")!;

    public static IDisposable AddSettingsActions(string modId, UiSettingsActions actions)
    {
        try { return (IDisposable)Add.Invoke(null, [modId, actions])!; }
        catch (System.Reflection.TargetInvocationException e) when (e.InnerException is { } inner)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(inner);
            throw;
        }
    }
}

public sealed class TextTests
{
    [Theory]
    [InlineData("trackingRadius", "Tracking radius")]
    [InlineData("mapAndCompass.trackingRadius", "Tracking radius")]
    [InlineData("max_FPS", "Max FPS")]
    [InlineData("DimOnly", "Dim only")]
    [InlineData("HTTPServer", "HTTP server")]
    [InlineData("useDLSS", "Use DLSS")]
    [InlineData("fsr3Mode", "Fsr3 mode")]
    [InlineData("menus", "Menus")]
    [InlineData("pin-priority", "Pin priority")]
    [InlineData("", "")]
    [InlineData("slot2Count", "Slot2 count")]
    [InlineData("maxHP", "Max HP")]
    [InlineData("größeDerKarte", "Größe der karte")]
    [InlineData("rules.pvp.friendlyFire", "Friendly fire")]
    [InlineData("frost-edge", "Frost edge")]
    public void A_key_reads_as_words(string key, string words) => Assert.Equal(words, SettingsText.Humanize(key));

    [Theory]
    [InlineData("\"mapAndCompass.trackingRadius\" must be in [40, 240] (got 300)", "Tracking radius must be in [40, 240] (got 300)")]
    [InlineData("flame-altars-client: 'mapAndCompass.trackingRadius' is the server's value while you are connected (synced); it can be changed after leaving",
        "Tracking radius is the server's value while you are connected (synced); it can be changed after leaving")]
    [InlineData("flame-altars-client: 'MapAndCompass.TrackingRadius' was not changed: cannot write C:/k/config/f.json: denied",
        "Tracking radius was not changed: cannot write C:/k/config/f.json: denied")]
    [InlineData("invalid value", "Invalid value")]
    public void A_refusal_reads_in_words_without_the_raw_ids(string error, string words) =>
        Assert.Equal(words, SettingsText.Reason(error, "flame-altars-client", "mapAndCompass.trackingRadius", "Tracking radius"));

    [Fact]
    public void A_value_typed_past_a_soft_end_is_kept_and_a_slider_value_snaps_to_the_step()
    {
        // [Range(0, 1, 0.05, SoftMax = true)] on a double: the inspector's exact value may pass the soft end
        var haze = new ConfigEntry("haze", "float", null, 0.5, 0.5, 0.5, 0, 1, [], false, false) { Step = 0.05, SoftMax = true };
        Assert.Equal(1.5, ConfigFields.FromSetting(haze, 1.5));
        Assert.Equal(0.35, ConfigFields.FromSetting(haze, 0.33));
        var pages = new ConfigEntry("pages", "int", null, 3, 3, 3, 1, 10, [], false, false) { SoftMax = true };
        Assert.Equal(25, ConfigFields.FromSetting(pages, 25.0));
    }

    [Fact]
    public void Numbers_ranges_and_the_slider_format_carry_the_unit()
    {
        var f = new SettingField { Key = "r", Label = "Radius", Kind = SettingControl.Slider, Min = 40, Max = 240, Step = 10, Unit = " m" };
        Assert.Equal("180 m", SettingsText.Number(f, 180));
        Assert.Equal("40–240 m", SettingsText.Range(f));
        Assert.Equal("%.0f m", SettingsText.SliderFormat(f));
        var pct = f with { Unit = "%", Digits = 1, SoftMax = true };
        Assert.Equal("%.1f%%", SettingsText.SliderFormat(pct));
        Assert.Equal("40.0–240.0% (higher values can be typed)", SettingsText.Range(pct));
        Assert.Equal(2, SettingsText.DigitsOf(0.05));
        Assert.Equal(0, SettingsText.DigitsOf(10));
        Assert.Equal(1, SettingsText.DigitsOf(0.5));
    }

    [Fact]
    public void A_value_in_words()
    {
        var toggle = new SettingField { Key = "t", Label = "T", Kind = SettingControl.Toggle };
        Assert.Equal("On", SettingsText.Value(toggle, true));
        Assert.Equal("Off", SettingsText.Value(toggle, false));
        Assert.Equal("Off · On", SettingsText.ChoiceList(toggle));
        var choice = new SettingField
        {
            Key = "c", Label = "C", Kind = SettingControl.Choice,
            Choices = [new("NearestAltar", "Nearest altar"), new("PinnedAltar", "Pinned altar")],
        };
        Assert.Equal("Pinned altar", SettingsText.Value(choice, "pinnedaltar"));
        Assert.Equal("Highest level", SettingsText.Value(choice, "HighestLevel"));  // not offered (any more): its words
        Assert.Equal("Nearest altar · Pinned altar", SettingsText.ChoiceList(choice));
    }

    [Fact]
    public void Lines_wrap_at_spaces_and_keep_breaks()
    {
        static float Width(string s) => s.Length;
        Assert.Equal(["Choose how far", "from a Flame", "Altar its pin"], SettingsText.Wrap("Choose how far from a Flame Altar its pin", 14, Width));
        Assert.Equal(["Supercalifragilistic", "is long"], SettingsText.Wrap("Supercalifragilistic is long", 10, Width));
        Assert.Equal(["One", "Two"], SettingsText.Wrap("One\nTwo", 40, Width));
        Assert.Empty(SettingsText.Wrap("", 40, Width));
    }
}

public sealed class ModelTests
{
    private static SettingField F(string key, object? value, object? def, string? locked = null, bool restart = false, object? active = null) => new()
    {
        Key = key, Label = key, Kind = value is bool ? SettingControl.Toggle : value is double ? SettingControl.Slider : SettingControl.Text,
        Value = value, Default = def, Locked = locked, RequiresRestart = restart, Active = active,
    };

    [Fact]
    public void Needs_restart_comes_before_modified_and_a_locked_value_never_counts()
    {
        Assert.Equal(SettingsMarker.None, SettingsMarkers.Of([F("a", true, true), F("b", 2.0, 2.0)]));
        Assert.Equal(SettingsMarker.None, SettingsMarkers.Of([F("a", true, false, locked: "Server-locked")]));
        Assert.Equal(SettingsMarker.None, SettingsMarkers.Of([F("a", "x", null)]));  // no default: nothing to differ from
        Assert.Equal(SettingsMarker.Modified, SettingsMarkers.Of([F("a", true, false)]));
        Assert.Equal(SettingsMarker.NeedsRestart,
            SettingsMarkers.Of([F("a", true, false), F("r", 180.0, 160.0, restart: true, active: 160.0)]));
        // saved for the next launch, and the next launch came: running what was saved
        Assert.Equal(SettingsMarker.Modified, SettingsMarkers.Of([F("r", 180.0, 160.0, restart: true, active: 180.0)]));
    }

    private static SettingsOwner O(string id, string name, SettingsOwnerKind kind, string? mod = null, int order = int.MaxValue) =>
        new(id, name, kind, [], mod, Order: order);

    [Fact]
    public void The_directory_lists_Kiln_then_Graphics_then_the_mods_in_load_order_and_searches_names_and_ids()
    {
        SettingsOwner[] owners =
        [
            O("lantern-keeper", "Lantern Keeper", SettingsOwnerKind.Mod, "lantern-keeper"),
            O("graphics", "Graphics", SettingsOwnerKind.Graphics),
            O("journal", "Cartographer’s Journal", SettingsOwnerKind.Mod, "journal", 3),
            O("flame-altars", "Flame Altars", SettingsOwnerKind.Mod, "flame-altars", 0),
            O("kiln", "Kiln", SettingsOwnerKind.Kiln, "kiln"),
            O("hearth", "Hearth & Home", SettingsOwnerKind.Mod, "hearth", 2),
            O("ashen", "Ashen Routes", SettingsOwnerKind.Mod, "ashen"),
        ];
        var (kiln, mods) = SettingsDirectory.Filter(owners, "");
        Assert.Equal(["kiln", "graphics"], kiln.Select(o => o.Id));
        // load order (plate 02), then the ones no load order knows by name
        Assert.Equal(["flame-altars", "hearth", "journal", "ashen", "lantern-keeper"], mods.Select(o => o.Id));
        (kiln, mods) = SettingsDirectory.Filter(owners, "  LANTERN ");
        Assert.Empty(kiln);
        Assert.Equal(["lantern-keeper"], mods.Select(o => o.Id));
        (_, mods) = SettingsDirectory.Filter(owners, "flame-al");  // the id too
        Assert.Equal(["flame-altars"], mods.Select(o => o.Id));
        (kiln, mods) = SettingsDirectory.Filter(owners, "zzz");
        Assert.Empty(kiln);
        Assert.Empty(mods);
    }

    private static SettingField L(string key, string label, string? section = null, string raw = "") =>
        new() { Key = key, Label = label, Section = section, RawId = raw, Kind = SettingControl.Toggle, Value = true, Default = true };

    private static SettingsOwner Chests() => new("chests", "Treasure Tweaks", SettingsOwnerKind.Mod,
    [
        L("loot/hideWorld", "Hide world chests", "Loot", "hideWorldChests"),
        L("loot/hideDungeon", "Hide dungeon chests", "Loot"),
        L("map/radius", "Marker radius", "Map"),
        L("map/Pins", "Show pins", "Map"),
    ], "ttweaks");

    [Fact]
    public void A_setting_matches_by_its_label_its_group_caption_and_its_keys_in_any_case_and_never_by_its_description()
    {
        var f = L("loot/hideWorld", "Hide world chests", "Loot Rules", "hideWorldChests") with { Description = "Hides every treasure box" };
        Assert.True(SettingsDirectory.FieldMatches(f, ""));
        Assert.True(SettingsDirectory.FieldMatches(f, "  "));
        Assert.True(SettingsDirectory.FieldMatches(f, "WORLD CH"));
        Assert.True(SettingsDirectory.FieldMatches(f, "loot rules"));
        Assert.True(SettingsDirectory.FieldMatches(f, "loot/hide"));
        Assert.True(SettingsDirectory.FieldMatches(f, "hideworldchests"));
        Assert.False(SettingsDirectory.FieldMatches(f, "treasure"));
        Assert.False(SettingsDirectory.FieldMatches(f, "radius"));
    }

    // a setting as ConfigFields.Field names it: the key "<file>/<path>", the raw id "<file> · <path>"
    private static SettingField C(string file, string path, string label, string? section = null) => L(file + "/" + path, label, section, file + " · " + path);

    private static SettingsOwner WorstMap() => new("worst-map-controls", "The Worst Map Mod", SettingsOwnerKind.Mod,
    [
        C("worst-map-controls", "zoom.speed", "Zoom speed", "Zoom"),
        C("worst-map-controls", "filters.hideOpened", "Hide opened chests", "Filters"),
        C("worst-map-controls", "route.snap", "Snap routes", "Routes"),
        C("worst-map-controls", "route.toChest", "Route to the nearest chest", "Routes"),
        C("worst-map-controls", "route.maxDist", "Longest route", "Routes"),
    ], "worst-map-controls");

    /// <summary>A config's every key begins with its file's name, which is the mod's id: a word of the id says nothing about
    /// one setting. What follows it is the setting's own name in the file.</summary>
    [Fact]
    public void The_name_of_the_file_a_setting_is_in_is_not_the_settings_own()
    {
        var o = WorstMap();
        foreach (var term in new[] { "map", "worst", "controls", "worst-map-controls", "worst-map-controls/" })
            Assert.Empty(SettingsDirectory.MatchingFields(o.Fields, term));
        Assert.Equal(["worst-map-controls/route.maxDist"], SettingsDirectory.MatchingFields(o.Fields, "MAXDIST").Select(f => f.Key));
        Assert.Equal(["worst-map-controls/route.maxDist"], SettingsDirectory.MatchingFields(o.Fields, "route.max").Select(f => f.Key));
        Assert.Equal(["worst-map-controls/route.maxDist"], SettingsDirectory.MatchingFields(o.Fields, "worst-map-controls/route.maxDist").Select(f => f.Key));
        Assert.Equal(["worst-map-controls/route.maxDist"], SettingsDirectory.MatchingFields(o.Fields, "worst-map-controls · route.maxDist").Select(f => f.Key));
        // Kiln's own: its file is kiln.json
        var look = L("look.text", "Text size", "Look", "kiln.json · ui.textScale");
        Assert.False(SettingsDirectory.FieldMatches(look, "kiln"));
        Assert.True(SettingsDirectory.FieldMatches(look, "textscale"));
    }

    /// <summary>Greeneye's example (kiln#301): "chest" lists the mod with both settings, and its form opens on both, each under
    /// its own caption.</summary>
    [Fact]
    public void Chest_finds_both_of_the_worst_map_mods_settings_under_their_captions()
    {
        var o = WorstMap();
        var (_, mods) = SettingsDirectory.Filter([Chests(), o], " Chest ");
        Assert.Equal(["worst-map-controls", "chests"], mods.Select(m => m.Id));
        Assert.Equal(["Hide opened chests", "Route to the nearest chest"], SettingsDirectory.FoundBy(o, "chest"));
        Assert.True(SettingsDirectory.CarriesTerm(o, "chest"));
        Assert.Equal([("Filters", "Hide opened chests"), ("Routes", "Route to the nearest chest")],
            SettingsDirectory.MatchingFields(o.Fields, "chest").Select(f => (f.Section!, f.Label)));
        Assert.False(SettingsDirectory.CarriesTerm(o, "worst map"));  // its name: the whole form
    }

    /// <summary>A setting only its name in the file found says that name, or the player sees no reason for the row.</summary>
    [Fact]
    public void A_setting_found_only_by_its_key_names_the_key()
    {
        var o = WorstMap();
        Assert.Equal(["Longest route (route.maxDist)"], SettingsDirectory.FoundBy(o, "maxdist"));
        Assert.Equal(["Hide world chests (hideWorldChests)"], SettingsDirectory.FoundBy(Chests(), "worldchests"));
        Assert.Equal(["Snap routes", "Route to the nearest chest", "Longest route"], SettingsDirectory.FoundBy(o, "route"));
    }

    [Fact]
    public void An_owner_matches_through_a_setting_and_keeps_the_directorys_order()
    {
        SettingsOwner[] owners =
        [
            Chests(),
            new("chest-finder", "Chest Finder", SettingsOwnerKind.Mod, [L("a", "Show finder")], "chest-finder", Order: 5),
            new("kiln", "Kiln", SettingsOwnerKind.Kiln, [L("menus", "Show menus")], "kiln"),
            new("ashen", "Ashen Routes", SettingsOwnerKind.Mod, [L("b", "Draw routes")], "ashen", Order: 1),
        ];
        var (kiln, mods) = SettingsDirectory.Filter(owners, "chest");
        Assert.Empty(kiln);
        // the load order decides as without a search; the one found only through its settings has none, so it comes last
        Assert.Equal(["chest-finder", "chests"], mods.Select(o => o.Id));
        (kiln, mods) = SettingsDirectory.Filter(owners, "SHOW");
        Assert.Equal(["kiln"], kiln.Select(o => o.Id));
        Assert.Equal(["chest-finder", "chests"], mods.Select(o => o.Id));  // "Show finder", "Show pins"
        (_, mods) = SettingsDirectory.Filter(owners, "zzz");
        Assert.Empty(mods);
    }

    [Fact]
    public void A_row_names_the_settings_that_found_it_only_when_its_name_did_not()
    {
        var o = Chests();
        Assert.Equal(["Hide world chests", "Hide dungeon chests"], SettingsDirectory.FoundBy(o, "chests"));
        Assert.Equal(["Hide world chests"], SettingsDirectory.FoundBy(o, " world "));
        Assert.Equal(["Hide world chests", "Hide dungeon chests"], SettingsDirectory.FoundBy(o, "loot"));  // the group caption
        Assert.Equal(["Hide world chests"], SettingsDirectory.FoundBy(o, "hide", max: 1));
        Assert.Empty(SettingsDirectory.FoundBy(o, "treasure"));  // its name has it
        Assert.Empty(SettingsDirectory.FoundBy(o, "TTWEAK"));  // its mod id has it
        Assert.Empty(SettingsDirectory.FoundBy(o, ""));
        Assert.Empty(SettingsDirectory.FoundBy(o, "zzz"));
    }

    [Fact]
    public void The_found_line_ends_in_an_ellipsis_where_the_row_has_no_more_room()
    {
        static float W(string text, GameTextStyle style, float size) => text.Length * 10;
        var labels = new[] { "Hide world chests", "Hide dungeon chests", "Hide ship chests" };
        var whole = PageSettings.FitFound(labels, 4000, 1, W);
        Assert.Contains("Hide world chests, Hide dungeon chests, Hide ship chests", whole);
        var cut = PageSettings.FitFound(labels, 700, 1, W);
        Assert.EndsWith("…", cut);
        Assert.True(W(cut, GameTextStyle.UiSecondary, 0) <= 700 - 342);  // the icon, chevron, count and badge columns stay free
        Assert.Equal("…", PageSettings.FitFound(labels, 10, 1, W));
    }

    [Fact]
    public void An_action_row_stays_under_a_term_when_its_caption_or_a_button_has_it()
    {
        Assert.True(SettingsDirectory.ActionsMatch(null, ["Apply to lanterns"], ""));
        Assert.True(SettingsDirectory.ActionsMatch(null, ["Apply to lanterns", "Restore lanterns"], " LANTERN"));
        Assert.True(SettingsDirectory.ActionsMatch("Lantern tools", ["Go"], "tools"));
        Assert.False(SettingsDirectory.ActionsMatch(null, ["Apply to lanterns"], "chest"));
        Assert.False(SettingsDirectory.ActionsMatch(null, [], "chest"));
    }

    [Fact]
    public void A_term_in_the_settings_and_not_the_name_is_carried_into_the_form()
    {
        var o = Chests();
        Assert.True(SettingsDirectory.CarriesTerm(o, "chests"));
        Assert.True(SettingsDirectory.CarriesTerm(o, " loot "));
        Assert.False(SettingsDirectory.CarriesTerm(o, "tweaks"));  // its name: the form shows everything
        Assert.False(SettingsDirectory.CarriesTerm(o, "treasure"));
        Assert.False(SettingsDirectory.CarriesTerm(o, ""));
        Assert.False(SettingsDirectory.CarriesTerm(o, "zzz"));
    }

    [Fact]
    public void The_forms_search_keeps_the_matching_settings_in_their_order_and_everything_for_a_blank_term()
    {
        var o = Chests();
        Assert.Same(o.Fields, SettingsDirectory.MatchingFields(o.Fields, ""));
        Assert.Equal(["loot/hideWorld", "loot/hideDungeon"], SettingsDirectory.MatchingFields(o.Fields, "CHEST").Select(f => f.Key));
        // a group's caption keeps its whole group
        Assert.Equal(["map/radius", "map/Pins"], SettingsDirectory.MatchingFields(o.Fields, "map").Select(f => f.Key));
        Assert.Equal(["map/Pins"], SettingsDirectory.MatchingFields(o.Fields, "pin").Select(f => f.Key));
        Assert.Empty(SettingsDirectory.MatchingFields(o.Fields, "zzz"));
    }

    [Fact]
    public void A_mod_named_like_one_of_Kilns_own_owners_keeps_its_own_id()
    {
        Assert.Equal("flame-altars", SettingsOwners.IdOf("flame-altars"));
        Assert.Equal("mod:graphics", SettingsOwners.IdOf("graphics"));
        Assert.Equal("mod:kiln", SettingsOwners.IdOf("kiln"));
    }

    private sealed class Store : ISettingsTarget
    {
        public readonly Dictionary<string, object> Values = [];
        public readonly List<(string Key, object Value)> Sets = [];

        public void Set(string owner, string key, object value)
        {
            Values[owner + "/" + key] = value;
            Sets.Add((key, value));
        }
    }

    private static readonly SettingField Radius = new()
    {
        Key = "radius", Label = "Tracking radius", Kind = SettingControl.Slider, Value = 160.0, Default = 160.0, Min = 40, Max = 240, Step = 10,
    };

    [Fact]
    public void A_change_applies_at_once_and_Undo_takes_it_back()
    {
        var e = new SettingsEditor();
        var s = new Store();
        var pins = new SettingField { Key = "pins", Label = "Show altar pins", Kind = SettingControl.Toggle, Value = true, Default = true };
        Assert.False(e.History.CanUndo("altars"));
        e.Change(s, "altars", pins, false, false, 0);
        Assert.Equal(false, s.Values["altars/pins"]);
        Assert.True(e.History.CanUndo("altars"));
        Assert.False(e.History.CanUndo("hearth"));  // per owner
        Assert.True(e.Undo(s, "altars", 10));
        Assert.Equal(true, s.Values["altars/pins"]);
        Assert.False(e.Undo(s, "altars", 20));
    }

    [Fact]
    public void A_slider_drag_is_held_and_applied_once_as_one_undo_step()
    {
        var e = new SettingsEditor();
        var s = new Store();
        e.Change(s, "altars", Radius, 170.0, true, 0);
        e.Change(s, "altars", Radius, 190.0, true, 16);
        Assert.Empty(s.Sets);                                      // a drag shows, it does not apply yet
        Assert.Equal(190.0, e.Shown("altars", Radius));
        Assert.True(e.Holding("altars", "radius"));
        e.End(s, "altars", "radius", 32);
        Assert.Equal([("radius", (object)190.0)], s.Sets);
        Assert.Equal(160.0, e.Shown("altars", Radius));             // the field's own value now (the source has 190)
        Assert.Equal(1, e.History.Count("altars"));
        e.Undo(s, "altars", 5000);
        Assert.Equal(160.0, s.Values["altars/radius"]);
    }

    [Fact]
    public void A_live_drag_applies_as_it_moves_and_Esc_puts_it_back()
    {
        var e = new SettingsEditor();
        var s = new Store();
        var opacity = Radius with { Key = "opacity", LiveDrag = true, Value = 100.0, Default = 100.0 };
        e.Change(s, "kiln", opacity, 90.0, true, 0);
        e.Change(s, "kiln", opacity, 80.0, true, 16);
        Assert.Equal(80.0, s.Values["kiln/opacity"]);
        Assert.Equal(0, e.History.Count("kiln"));
        e.Cancel(s, "kiln", "opacity");
        Assert.Equal(100.0, s.Values["kiln/opacity"]);
        Assert.False(e.HoldingAny);
        Assert.Equal(0, e.History.Count("kiln"));
    }

    [Fact]
    public void Wheel_notches_close_together_are_one_step_and_a_pause_starts_another()
    {
        var e = new SettingsEditor();
        var s = new Store();
        e.Change(s, "altars", Radius, 170.0, false, 0);
        e.Change(s, "altars", Radius with { Value = 170.0 }, 180.0, false, 300);
        e.Change(s, "altars", Radius with { Value = 180.0 }, 190.0, false, 600);
        Assert.Equal(1, e.History.Count("altars"));
        e.Change(s, "altars", Radius with { Value = 190.0 }, 200.0, false, 600 + SettingsHistory.MergeMs + 1);
        Assert.Equal(2, e.History.Count("altars"));
        e.Undo(s, "altars", 5000);
        Assert.Equal(190.0, s.Values["altars/radius"]);
        e.Undo(s, "altars", 5000);
        Assert.Equal(160.0, s.Values["altars/radius"]);            // the first value of the merged step
    }

    [Fact]
    public void Another_field_changing_applies_a_held_gesture_first()
    {
        var e = new SettingsEditor();
        var s = new Store();
        e.Change(s, "altars", Radius, 200.0, true, 0);
        var pins = new SettingField { Key = "pins", Label = "Pins", Kind = SettingControl.Toggle, Value = true, Default = true };
        e.Change(s, "altars", pins, false, false, 10);
        Assert.Equal([("radius", (object)200.0), ("pins", false)], s.Sets);
        Assert.Equal(2, e.History.Count("altars"));
    }

    [Fact]
    public void A_locked_field_takes_no_change_and_the_same_value_records_nothing()
    {
        var e = new SettingsEditor();
        var s = new Store();
        e.Change(s, "altars", Radius with { Locked = "Server-locked" }, 200.0, false, 0);
        e.Change(s, "altars", Radius, 160.0, false, 0);
        Assert.Empty(s.Sets);
        Assert.False(e.History.CanUndo("altars"));
    }

    [Fact]
    public void Reset_to_defaults_keeps_locked_values_and_is_one_undo_step()
    {
        var e = new SettingsEditor();
        var s = new Store();
        SettingField[] fields =
        [
            Radius with { Value = 180.0 },
            new() { Key = "pins", Label = "Pins", Kind = SettingControl.Toggle, Value = false, Default = true },
            new() { Key = "limit", Label = "World altar limit", Kind = SettingControl.Slider, Value = 6.0, Default = 4.0, Locked = "Server-locked" },
            new() { Key = "note", Label = "Note", Kind = SettingControl.Text, Value = "hi", Default = null },
            new() { Key = "mode", Label = "Mode", Kind = SettingControl.Choice, Value = "a", Default = "a" },
        ];
        Assert.Equal(["radius", "pins"], SettingsEditor.ResetPlan(fields).Select(f => f.Key));
        Assert.Equal(2, e.Reset(s, "altars", fields, 0));
        Assert.Equal(160.0, s.Values["altars/radius"]);
        Assert.Equal(true, s.Values["altars/pins"]);
        Assert.False(s.Values.ContainsKey("altars/limit"));
        Assert.Equal(1, e.History.Count("altars"));
        Assert.True(e.Undo(s, "altars", 10));
        Assert.Equal(180.0, s.Values["altars/radius"]);
        Assert.Equal(false, s.Values["altars/pins"]);
    }

    [Fact]
    public void The_history_keeps_its_last_steps()
    {
        var h = new SettingsHistory();
        for (var i = 0; i < SettingsHistory.Depth + 5; i++) h.Record("o", "k" + i, i, i * 10_000);
        Assert.Equal(SettingsHistory.Depth, h.Count("o"));
        Assert.Equal("k" + (SettingsHistory.Depth + 4), h.Pop("o")![0].Key);
    }

    [Fact]
    public void The_inspector_explains_a_slider_a_choice_and_a_pending_restart()
    {
        var radius = Radius with { Unit = " m", Value = 180.0, RequiresRestart = true, Active = 160.0, Who = SettingWho.Player };
        Assert.Equal([("Current", "180 m"), ("Default", "160 m"), ("Range", "40–240 m"), ("Increment", "10 m")], SettingsFacts.Value(radius, 180.0));
        Assert.Equal([("Changed by", "Player"), ("Takes effect", "Next launch")], SettingsFacts.Scope(radius));
        Assert.Equal("Active this session · 160 m", SettingsFacts.Pending(radius));
        Assert.Null(SettingsFacts.Pending(radius with { Value = 160.0 }));
        var light = new SettingField
        {
            Key = "light", Label = "Lantern light", Kind = SettingControl.Choice, Value = "MoonWhite", Default = "WarmAmber", Who = SettingWho.Server,
            Choices = [new("WarmAmber", "Warm amber"), new("MoonWhite", "Moon white"), new("ShroudBlue", "Shroud blue")],
        };
        Assert.Equal([("Current", "Moon white"), ("Default", "Warm amber"), ("Choices", "Warm amber · Moon white · Shroud blue")],
            SettingsFacts.Value(light, light.Value));
        Assert.Equal([("Changed by", "Server host"), ("Takes effect", "Immediately")], SettingsFacts.Scope(light));
    }
}

[Collection(UiSerial.Name)]
public sealed class SourceTests : IDisposable
{
    private const string Mod = "flame-altars";
    private readonly IKilnBackend _previous = Backend.Current;
    private readonly string _previousRoot = KilnPaths.Root;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "kiln-settingspage-" + Guid.NewGuid().ToString("N"));
    private readonly ModContext _mod;
    private readonly ConfigFile _file;

    public SourceTests()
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
        SettingsActions.ResetForTests();
        PlayerLook.ResetForTests();
        PlayerLook.PathOverride = Path.Combine(_root, "kiln.json");
        _mod = HostAccess.CreateContext(new ModInfo(Mod, "Flame Altars", "1.0.0", _root), 0, _root);
        var previous = HostAccess.Current;
        HostAccess.Current = _mod;
        try { Config.Register<AltarConfig>(); }
        finally { HostAccess.Current = previous; }
        _file = Config.All.Single(f => f.ModId == Mod);
    }

    public void Dispose()
    {
        ConfigScreens.ResetForTests();
        SettingsOwners.ResetForTests();
        SettingsActions.ResetForTests();
        PlayerLook.ResetForTests();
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

    private SettingsOwner Altars() => SettingsOwners.Source(Mod)!.Owner();

    private SettingField Field(string path) => Altars().Fields.Single(f => f.Key == _file.Id + "/" + path);

    [Fact]
    public void A_mods_config_becomes_visual_pickers_with_words_sections_and_defaults()
    {
        var o = Altars();
        Assert.Equal("Flame Altars", o.Name);
        Assert.Equal(SettingsOwnerKind.Mod, o.Kind);
        Assert.Equal(7, o.Fields.Count);
        var pins = Field("mapAndCompass.showAltarPins");
        Assert.Equal(("Show altar pins", "Map and compass", SettingControl.Toggle, (object?)true, (object?)true),
            (pins.Label, pins.Section, pins.Kind, pins.Value, pins.Default));
        Assert.Equal("Mark your pinned Flame Altar on the compass.", pins.Description);
        var radius = Field("mapAndCompass.trackingRadius");
        Assert.Equal((SettingControl.Slider, 40.0, 240.0, 10.0, 0, true), (radius.Kind, radius.Min, radius.Max, radius.Step, radius.Digits, radius.RequiresRestart));
        Assert.Equal(160.0, radius.Value);
        Assert.False(radius.RestartPending);
        var priority = Field("mapAndCompass.pinPriority");
        Assert.Equal(SettingControl.Choice, priority.Kind);
        Assert.Equal(["Nearest altar", "Highest level", "Pinned altar"], priority.Choices.Select(c => c.Label));
        Assert.Equal("NearestAltar", priority.Value);
        var glow = Field("glowStrength");
        Assert.Equal((SettingControl.Slider, 0.05, 2, "General"), (glow.Kind, glow.Step, glow.Digits, glow.Section));  // not under "Map and compass"
        Assert.True(Field("ledgerPages").SoftMax);
        var refresh = Field("refresh");
        Assert.Equal((SettingControl.Text, "30s"), (refresh.Kind, refresh.Value));
        Assert.Contains("duration", refresh.Hint);
        Assert.Equal("Well met", Field("greeting").Value);
        Assert.Equal(_file.Id + " · mapAndCompass.trackingRadius", radius.RawId);  // the raw id, for "# Show raw ID" only
        Assert.Equal(SettingsMarker.None, o.Marker);
    }

    [Fact]
    public void A_value_being_typed_applies_when_the_page_is_left()
    {
        long now = 1000;
        ConfigScreens.Clock = () => now;
        var page = new PageSettings();
        page.Editor.Change(page.Target, Mod, Field("greeting"), "Hail", inGesture: true, 0);  // typed, no Enter yet
        Assert.Equal("Well met", _file.Get("greeting"));
        page.Hidden();  // the section changed or the menu closed
        Assert.False(page.Editor.HoldingAny);
        ConfigScreens.RunCommits(all: false);  // the next tick: the burst wait is over
        Assert.Equal("Hail", _file.Get("greeting"));
        Assert.Equal("Hail", Field("greeting").Value);  // and the next visit shows it
    }

    [Fact]
    public void A_change_shows_at_once_and_the_tick_saves_it()
    {
        var src = SettingsOwners.Source(Mod)!;
        Assert.True(src.Set(_file.Id + "/mapAndCompass.showAltarPins", false));
        Assert.Equal(false, Field("mapAndCompass.showAltarPins").Value);   // shown before the tick ran
        Assert.Equal(true, _file.Get("mapAndCompass.showAltarPins"));
        Assert.True(ConfigScreens.Waiting);
        ConfigScreens.RunCommits();                                        // the tick
        Assert.Equal(false, _file.Get("mapAndCompass.showAltarPins"));
        Assert.Equal(SettingsMarker.Modified, Altars().Marker);
        Assert.True(src.Set(_file.Id + "/mapAndCompass.pinPriority", "PinnedAltar"));
        Assert.True(src.Set(_file.Id + "/glowStrength", 0.30000001192092896));  // a float slider's value: snapped to the step
        Assert.True(src.Set(_file.Id + "/greeting", "Hail"));
        ConfigScreens.RunCommits();
        Assert.Equal(PinPriority.PinnedAltar, _file.Get("mapAndCompass.pinPriority"));
        Assert.Equal(0.3, _file.Get("glowStrength"));
        Assert.Equal("Hail", _file.Get("greeting"));
        Assert.False(src.Set("nope/x", true));
        Assert.False(src.Set(_file.Id + "/nothing", true));
    }

    [Fact]
    public void Steps_close_together_are_saved_once_with_the_last_value()
    {
        // wheel notches, a held arrow key, a held pad direction: each step shows at once, the file is written (and the mod told)
        // at most once per LiveDelayMs with the last value, not once per step
        var saves = 0;
        _file.Changed += _ => saves++;
        var now = 10_000L;
        ConfigScreens.Clock = () => now;
        try
        {
            var src = SettingsOwners.Source(Mod)!;
            var key = _file.Id + "/glowStrength";
            src.Set(key, 0.55);
            now += 50;
            src.Set(key, 0.6);
            now += 50;
            src.Set(key, 0.65);
            Assert.Equal(0.65, Field("glowStrength").Value);           // shown at once
            ConfigScreens.RunCommits(all: false);                      // the tick, 100 ms after the first step
            Assert.Equal((0, 0.5), (saves, (double)_file.Get("glowStrength")!));
            now += ConfigScreens.LiveDelayMs;
            ConfigScreens.RunCommits(all: false);
            Assert.Equal((1, 0.65), (saves, (double)_file.Get("glowStrength")!));
            Assert.Equal(0.65, Field("glowStrength").Value);
            src.Set(key, 0.7);                                         // a later step: saved on its own
            ConfigScreens.RunCommits();                                // everything now (the tests' tick)
            Assert.Equal((2, 0.7), (saves, (double)_file.Get("glowStrength")!));
        }
        finally
        {
            ConfigScreens.Clock = null;
        }
    }

    [Fact]
    public void A_config_entry_takes_effect_when_a_world_runs_while_no_tick_does()
    {
        // no world (the main menu, these tests): the tick that applies and saves config edits does not run
        Assert.False(ConfigScreens.Ticking);
        Assert.Equal(("Takes effect", "When a world runs"), SettingsFacts.Scope(Field("glowStrength"))[1]);
        Assert.Equal(("Takes effect", "Next launch"), SettingsFacts.Scope(Field("mapAndCompass.trackingRadius"))[1]);
        var kiln = SettingsOwners.Source("kiln")!.Owner();
        Assert.Equal(("Takes effect", "Immediately"), SettingsFacts.Scope(kiln.Fields.Single(f => f.Key == "look.sounds"))[1]);  // kiln.json
    }

    [Fact]
    public void A_launch_time_value_is_saved_and_waits_for_the_next_launch()
    {
        var src = SettingsOwners.Source(Mod)!;
        src.Set(_file.Id + "/mapAndCompass.trackingRadius", 180.0);
        ConfigScreens.RunCommits();
        var radius = Field("mapAndCompass.trackingRadius");
        Assert.Equal(180.0, radius.Value);         // what is saved: what the next launch runs
        Assert.Equal(160.0, radius.Active);        // what runs this session
        Assert.True(radius.RestartPending);
        Assert.Equal(SettingsMarker.NeedsRestart, Altars().Marker);
        Assert.Equal("Active this session · 160", SettingsFacts.Pending(radius));
    }

    [Fact]
    public void A_refused_value_shows_its_reason_and_the_entry_keeps_its_value()
    {
        var src = SettingsOwners.Source(Mod)!;
        src.Set(_file.Id + "/refresh", "not a duration");
        ConfigScreens.RunCommits();
        var refresh = Field("refresh");
        Assert.Equal("30s", refresh.Value);
        Assert.NotNull(refresh.Error);
        Assert.DoesNotContain(_file.Id, refresh.Error);           // in words: no config id, no quoted key path
        Assert.DoesNotContain("\"refresh\"", refresh.Error);
        Assert.DoesNotContain("'refresh'", refresh.Error);
        src.Set(_file.Id + "/refresh", "5m");   // changed again: the reason goes
        Assert.Null(Field("refresh").Error);
        ConfigScreens.RunCommits();
        Assert.Equal(TimeSpan.FromMinutes(5), _file.Get("refresh"));
    }

    [Fact]
    public void A_value_past_a_soft_end_is_typed_in_the_inspector()
    {
        var src = SettingsOwners.Source(Mod)!;
        Assert.Equal(25.0, src.Typed(_file.Id + "/ledgerPages", "25"));
        Assert.Null(src.Typed(_file.Id + "/ledgerPages", "0"));   // under the hard low end
        Assert.Null(src.Typed(_file.Id + "/ledgerPages", "lots"));
    }

    [Fact]
    public void Undo_and_reset_go_through_the_source()
    {
        var e = new SettingsEditor();
        var target = new SettingsOwners.Target();
        var pins = Field("mapAndCompass.showAltarPins");
        e.Change(target, Mod, pins, false, false, 0);
        ConfigScreens.RunCommits();
        Assert.Equal(false, _file.Get("mapAndCompass.showAltarPins"));
        Assert.Equal(1, e.Reset(target, Mod, Altars().Fields, 10));
        ConfigScreens.RunCommits();
        Assert.Equal(true, _file.Get("mapAndCompass.showAltarPins"));
        e.Undo(target, Mod, 20);
        ConfigScreens.RunCommits();
        Assert.Equal(false, _file.Get("mapAndCompass.showAltarPins"));
    }

    [Fact]
    public void The_directory_lists_Kiln_and_every_mod_with_settings_or_actions()
    {
        using var row = UiApi.AddSettingsActions("lantern-keeper", new UiSettingsActions { Buttons = [new("Apply to lanterns", () => { })] });
        var all = SettingsOwners.All();
        Assert.Equal("kiln", all[0].Id);
        Assert.DoesNotContain(all, o => o.Id == "graphics");   // no graphics tools in this kiln.ui
        Assert.Contains(all, o => o.Id == Mod && o.Fields.Count == 7);
        var lanterns = all.Single(o => o.Id == "lantern-keeper");
        Assert.Equal((0, true, false), (lanterns.Fields.Count, lanterns.HasActions, lanterns.HasPage));
        Assert.Null(SettingsOwners.Source("no-such-mod"));
        SettingsOwners.GraphicsListed = true;
        Assert.Contains(SettingsOwners.All(), o => o.Id == "graphics" && o.Fields.Count > 0);
    }

    [Fact]
    public void Settings_Kiln_has_the_look_the_game_look_and_Kilns_own_configs()
    {
        var previous = HostAccess.Current;
        HostAccess.Current = null;
        try { Config.Register<KilnOwnConfig>(ConfigKind.Client, "menus"); }
        finally { HostAccess.Current = previous; }
        var kiln = SettingsOwners.Source("kiln")!.Owner();
        var keys = kiln.Fields.Select(f => f.Key).ToArray();
        Assert.Equal(["look.look", "look.opacity", "look.size", "look.text_scale", "look.equipment_manager", "look.sounds", "look.reduced_motion", "look.glyphs", "look.rumble",
            "look.language", "menu.kiln_shown", "overlay.memory_check", "menus-client/mainMenuFooter"], keys);
        var footer = kiln.Fields[^1];
        Assert.Equal(("Main menu footer", "Menus"), (footer.Label, footer.Section));
        var text = kiln.Fields.Single(f => f.Key == "look.text_scale");
        Assert.Equal((80.0, 140.0, 20.0, 100.0, "%"), (text.Min, text.Max, text.Step, text.Value, text.Unit));
        var glyphs = kiln.Fields.Single(f => f.Key == "look.glyphs");
        Assert.Equal(["Automatic (Xbox style for now)", "Xbox", "PlayStation", "Nintendo Switch"], glyphs.Choices.Select(c => c.Label));
        Assert.Equal(SettingsMarker.None, kiln.Marker);

        var src = SettingsOwners.Source("kiln")!;
        Assert.False(kiln.Fields.Single(f => f.Key == "look.equipment_manager").RequiresRestart);
        var told = new List<bool>();
        void Hear() => told.Add(PlayerLook.Current.EquipmentManager);
        PlayerLook.EquipmentManagerChanged += Hear;
        try
        {
            Assert.True(src.Set("look.equipment_manager", true));
            Assert.True(src.Set("look.sounds", true));
            Assert.True(src.Set("look.equipment_manager", false));
            Assert.True(src.Set("look.equipment_manager", true));
        }
        finally { PlayerLook.EquipmentManagerChanged -= Hear; }
        Assert.Equal([true, false, true], told);
        Assert.True(src.Set("look.sounds", false));
        Assert.True(src.Set("look.text_scale", 120.0));
        Assert.True(src.Set("look.glyphs", "playstation"));
        Assert.True(src.Set("look.size", 125.0));
        var cur = PlayerLook.Current;
        Assert.Equal((false, 1.2f, "playstation", 1.25f), (cur.Sounds, cur.TextScale, cur.Glyphs, cur.Scale));
        Assert.Equal(UiGlyphFamily.PlayStation, cur.GlyphFamily);
        Assert.Equal(SettingsMarker.Modified, src.Owner().Marker);
        Assert.False(src.Set("look.nothing", true));
    }

    [Fact]
    public void Settings_Kiln_has_the_rumble_switch_and_its_strength_while_on()
    {
        var src = SettingsOwners.Source("kiln")!;
        var fields = src.Owner().Fields;
        var rumble = fields.Single(f => f.Key == "look.rumble");
        Assert.Equal(("Controller rumble", SettingControl.Toggle, "kiln.json · ui.rumble"), (rumble.Label, rumble.Kind, rumble.RawId));
        Assert.Equal(false, rumble.Value);  // off: as the game on PC
        Assert.Contains("Steam Input", rumble.Description);
        Assert.DoesNotContain(fields, f => f.Key == "look.rumble_strength");  // only while it is on
        Assert.DoesNotContain(fields, f => f.Key == "look.rumble_quiet_ms");

        Assert.True(src.Set("look.rumble", true));
        Assert.True(PlayerLook.Current.Rumble);
        var strength = src.Owner().Fields.Single(f => f.Key == "look.rumble_strength");
        Assert.Equal(SettingControl.Choice, strength.Kind);  // a picker, not a text field
        Assert.Equal(["25%", "50%", "75%", "100%", "150%", "200%"], strength.Choices.Select(c => c.Label));
        Assert.Equal(["0.25", "0.5", "0.75", "1", "1.5", "2"], strength.Choices.Select(c => c.Value));
        Assert.Equal("1", strength.Value);
        Assert.Equal("1", strength.Default);
        Assert.True(src.Set("look.rumble_strength", "1.5"));
        Assert.Equal(1.5f, PlayerLook.Current.RumbleStrength);
        Assert.Equal("1.5", src.Owner().Fields.Single(f => f.Key == "look.rumble_strength").Value);
        Assert.False(src.Set("look.rumble_strength", "loud"));
        var quiet = src.Owner().Fields.Single(f => f.Key == "look.rumble_quiet_ms");
        Assert.Equal("300", quiet.Value);
        Assert.Equal("300", quiet.Default);
        Assert.Contains(quiet.Choices, c => c.Value == "50" && c.Label == "50 ms");
        Assert.True(src.Set("look.rumble_quiet_ms", "100"));
        Assert.Equal(100, PlayerLook.Current.RumbleQuietMs);
        Assert.False(src.Set("look.rumble_quiet_ms", "10"));
        Assert.False(src.Set("look.rumble_quiet_ms", "-50"));
        Assert.False(src.Set("look.rumble_quiet_ms", " 100"));
        Assert.False(src.Set("look.rumble_quiet_ms", "100.5"));
        Assert.False(src.Set("look.rumble_quiet_ms", "999999999999"));
        Assert.False(src.Set("look.rumble_quiet_ms", "oops"));
        // A custom value from kiln.json appears in sorted order and stays selected until reset.
        PlayerLook.Use(PlayerLook.Current with { RumbleQuietMs = 175 });
        var customQuiet = src.Owner().Fields.Single(f => f.Key == "look.rumble_quiet_ms");
        Assert.Equal("175", customQuiet.Value);
        Assert.Equal(["50", "100", "150", "175", "200", "300", "500", "1000"], customQuiet.Choices.Select(c => c.Value));
        Assert.True(src.Set("look.rumble_quiet_ms", "100"));
        Assert.True(src.Set("look.rumble", false));
        Assert.Equal(100, PlayerLook.Current.RumbleQuietMs);
        Assert.Equal((false, 1.5f), (PlayerLook.Current.Rumble, PlayerLook.Current.RumbleStrength));  // the strength is kept
    }

    [Fact]
    public void The_backdrops_blur_setting_shows_with_the_look()
    {
        var previous = HostAccess.Current;
        HostAccess.Current = null;
        try { Config.Register<BackdropFixture>(ConfigKind.Client, "backdrop"); }
        finally { HostAccess.Current = previous; }
        var kiln = SettingsOwners.Source("kiln")!.Owner();
        var blur = kiln.Fields.Single(f => f.Key == "backdrop-client/blurBehindMenus");
        Assert.Equal(("Blur behind menus", "Appearance", SettingControl.Choice), (blur.Label, blur.Section, blur.Kind));
        Assert.Equal(["On", "Dim only", "Off"], blur.Choices.Select(c => c.Label));
        Assert.Single(kiln.Fields, f => f.Key == "backdrop-client/blurBehindMenus");  // not again under "Backdrop"
        Assert.True(kiln.Fields.ToList().FindIndex(f => f.Key == "backdrop-client/blurBehindMenus") <
                    kiln.Fields.ToList().FindIndex(f => f.Key == "look.sounds"));
    }

    public enum BlurFixture
    {
        On = 0,
        DimOnly = 1,
        Off = 2,
    }

    public sealed class BackdropFixture
    {
        public BlurFixture BlurBehindMenus { get; set; } = BlurFixture.On;
    }

    [Fact]
    public void Action_rows_belong_to_their_mod_and_go_with_it()
    {
        var ran = 0;
        var light = "Warm amber";
        var actions = new UiSettingsActions
        {
            Description = "Relight the nearby lanterns.",
            Buttons =
            [
                new("Apply to lanterns", () => ran++) { Kind = UiButtonKind.Primary },
                new("Restore lanterns", () => throw new InvalidOperationException("no")) { Enabled = () => throw new InvalidOperationException("boom") },
            ],
            Status = () => "Nearby lanterns · " + light,
        };
        var previous = HostAccess.Current;
        HostAccess.Current = _mod;
        IDisposable h;
        try { h = UiApi.AddSettingsActions(Mod, actions); }
        finally { HostAccess.Current = previous; }
        var row = Assert.Single(SettingsActions.Of(Mod));
        Assert.True(SettingsActions.Run(row, actions.Buttons[0]));
        Assert.Equal(1, ran);
        Assert.False(SettingsActions.Run(row, actions.Buttons[1]));   // it threw: logged to the mod, the menu goes on
        Assert.True(SettingsActions.Enabled(row, actions.Buttons[0]));
        Assert.False(SettingsActions.Enabled(row, actions.Buttons[1])); // a throwing Enabled disables the button
        Assert.Equal("Nearby lanterns · Warm amber", SettingsActions.Status(row));
        Assert.True(Altars().HasActions);
        h.Dispose();
        h.Dispose();
        Assert.Empty(SettingsActions.Of(Mod));
        HostAccess.Current = _mod;
        try { UiApi.AddSettingsActions(Mod, actions); }
        finally { HostAccess.Current = previous; }
        _mod.Retire();                                                   // the mod unloads: its rows go
        Assert.Empty(SettingsActions.Of(Mod));
        Assert.Throws<ArgumentException>(() => UiApi.AddSettingsActions(" ", actions));
        Assert.Throws<ArgumentNullException>(() => new UiSettingsAction("x", null!));
    }

    [Fact]
    public void An_action_row_reads_its_buttons_once_and_refuses_a_null_button()
    {
        // the page draws a snapshot: a list the mod changes later (from any thread) cannot fault the Settings page
        var list = new List<UiSettingsAction> { new("Relight", () => { }), new("Restore", () => { }) };
        using var h = UiApi.AddSettingsActions(Mod, new UiSettingsActions { Buttons = list });
        list.Clear();
        var row = Assert.Single(SettingsActions.Of(Mod));
        Assert.Equal(["Relight", "Restore"], row.Buttons.Select(b => b.Label));
        Assert.Throws<ArgumentException>(() => UiApi.AddSettingsActions(Mod, new UiSettingsActions { Buttons = [null!] }));
        Assert.Throws<ArgumentException>(() => UiApi.AddSettingsActions(Mod, new UiSettingsActions { Buttons = null! }));
        Assert.Single(SettingsActions.Of(Mod));
    }

    [Fact]
    public void A_failing_callback_is_logged_once_and_the_row_shows_an_error()
    {
        var backend = (FakeUiTable.Backend)Backend.Current;
        int enabledCalls = 0, statusCalls = 0, clicks = 0;
        var actions = new UiSettingsActions
        {
            Buttons =
            [
                new("Relight", () => { clicks++; throw new InvalidOperationException("relight broke"); })
                {
                    Enabled = () => { enabledCalls++; throw new InvalidOperationException("enabled broke"); },
                },
                new("Restore", () => { }),
            ],
            Status = () => { statusCalls++; throw new InvalidOperationException("status broke"); },
        };
        var previous = HostAccess.Current;
        HostAccess.Current = _mod;
        try { UiApi.AddSettingsActions(Mod, actions); }
        finally { HostAccess.Current = previous; }
        var row = Assert.Single(SettingsActions.Of(Mod));
        Assert.Null(SettingsActions.ErrorOf(row));
        for (var frame = 0; frame < 10; frame++)
        {
            Assert.False(SettingsActions.Enabled(row, row.Buttons[0]));  // a throwing Enabled: the button disabled
            Assert.True(SettingsActions.Enabled(row, row.Buttons[1]));
            Assert.Null(SettingsActions.Status(row));
        }
        Assert.Equal((1, 1), (enabledCalls, statusCalls));                 // not asked again every frame
        Assert.NotNull(SettingsActions.ErrorOf(row));                      // the row says something went wrong
        Assert.False(SettingsActions.Run(row, row.Buttons[0]));
        Assert.False(SettingsActions.Run(row, row.Buttons[0]));
        Assert.Equal(2, clicks);                                           // each press is the player's: it runs
        int Logged(string what)
        {
            lock (backend.Logs) return backend.Logs.Count(l => l.Contains(what, StringComparison.Ordinal));
        }
        Assert.Equal((1, 1, 1), (Logged("enabled broke"), Logged("status broke"), Logged("relight broke")));  // once each
        Assert.True(SettingsActions.Run(row, row.Buttons[1]));
    }

    [Fact]
    public void An_action_row_added_off_the_tick_thread_still_goes_with_its_mod()
    {
        // off the tick thread the caller is not known (ModContext.CurrentMod is per thread): the row's owner is the mod whose
        // code its callbacks are, so the unload removes it and nothing calls into the unloaded mod
        var actions = new UiSettingsActions { Buttons = [new("Relight", () => { })] };
        Assert.Null(SettingsActions.OwnerOf(actions));                     // the test's lambdas are no mod's code
        using (UiApi.AddSettingsActions(Mod, actions)) Assert.Null(Assert.Single(SettingsActions.Of(Mod)).Owner);
        // a mod that is already gone when its row comes in: refused, nothing left behind. From its own thread (no mod on it)
        // nothing throws: an exception nobody catches there ends the game
        _mod.Retire();
        SettingsActions.Add(Mod, actions, _mod);
        Assert.Empty(SettingsActions.Of(Mod));
        ModContext.CurrentMod = _mod;
        try { Assert.Throws<InvalidOperationException>(() => SettingsActions.Add(Mod, actions, _mod)); }
        finally { ModContext.CurrentMod = null; }
        Assert.Empty(SettingsActions.Of(Mod));
    }

    [Fact]
    public void The_shell_hosts_this_page_in_Settings() =>
        Assert.IsType<PageSettings>(KilnShell.Provided(ShellSection.Settings));

    [Fact]
    public void The_page_opens_an_owner_by_target_and_back_goes_to_the_directory()
    {
        var nav = new ShellNav();
        nav.Open(ShellSection.Settings);
        var ctx = new ShellPageContext(nav);
        var page = new PageSettings();
        Assert.True(page.Open("owner:" + Mod, ctx));
        Assert.Equal("owner:" + Mod, nav.Route);
        Assert.Equal(Mod, PageSettings.OwnerOf(nav.Route));
        Assert.True(page.Open("owner:kiln", ctx));                     // another owner: the directory, then it
        Assert.Equal(1, nav.Depth);
        Assert.Equal("owner:kiln", nav.Route);
        Assert.False(page.Open("engine:kiln", ctx));
        Assert.Equal("owner:kiln", nav.Route);                         // not a Settings target: the form stays
        Assert.False(page.Back(ctx));                                  // the shell pops the form
        Assert.Equal(ShellBackStep.Popped, nav.Back(false, false));
        Assert.Equal("", nav.Route);
        Assert.Equal("owner:kiln", nav.Remembered(ShellSection.Settings, ""));  // ... and focuses the row of the owner it showed
        Assert.Null(PageSettings.OwnerOf(""));
        Assert.True(page.Open("owner:" + Mod, ctx));
        Assert.False(page.Open("owner:no-such-mod", ctx));             // an owner that is gone: the directory, not a stale form
        Assert.Equal("", nav.Route);
    }

    [Fact]
    public void Back_with_the_inspector_focused_leaves_the_form_at_once()
    {
        // GitHub kiln#182: the inspector beside the form is where the focus is, not a level: Back never just moves the focus
        var nav = new ShellNav();
        nav.Open(ShellSection.Settings);
        var ctx = new ShellPageContext(nav);
        var page = new PageSettings();
        Assert.True(page.Open("owner:" + Mod, ctx));
        page.Inspected = _file.Id + "/glowStrength";                    // "# Show raw ID" or the exact value may have the focus
        Assert.False(page.Back(ctx));                                   // the shell pops the form
        Assert.Equal("owner:" + Mod, nav.Route);
    }

    [Fact]
    public void An_open_form_is_read_again_after_a_change_a_save_or_a_short_while_not_every_frame()
    {
        var page = new PageSettings();
        var src = SettingsOwners.Source(Mod)!;
        var a = page.FormOwner(src, 1000);
        Assert.Same(a, page.FormOwner(src, 1000 + PageSettings.FormRefreshMs / 2));   // the next frames: as read
        _file.Set("glowStrength", 0.25);                                              // changed elsewhere (the mod, a reload)
        var b = page.FormOwner(src, 1000 + PageSettings.FormRefreshMs);               // seen within FormRefreshMs
        Assert.NotSame(a, b);
        Assert.Equal(0.25, b.Fields.Single(f => f.Key == _file.Id + "/glowStrength").Value);
        page.Editor.Change(new SettingsOwners.Target(), Mod, b.Fields.Single(f => f.Key == _file.Id + "/greeting"), "Hail", false, 1300);
        Assert.Same(b, page.FormOwner(src, 1301));  // a change through another target is not this page's
        page.Editor.Change(page.Target, Mod, b.Fields.Single(f => f.Key == _file.Id + "/greeting"), "Well met!", false, 1302);
        var c = page.FormOwner(src, 1303);                                            // this page's change: at once
        Assert.Equal("Well met!", c.Fields.Single(f => f.Key == _file.Id + "/greeting").Value);
        ConfigScreens.RunCommits();                                                   // the tick saved it: read again
        Assert.NotSame(c, page.FormOwner(src, 1304));
    }

    [Fact]
    public void The_directory_reads_one_owner_a_frame_not_all_of_them()
    {
        var page = new PageSettings();
        var first = page.Owners(0);
        Assert.Equal(["kiln", Mod], first.Select(o => o.Id));
        _file.Set("mapAndCompass.showAltarPins", false);
        // the next frames read one owner each, in turn: the mod's row shows its marker within a frame per owner
        var seen = Enumerable.Range(1, 2).Select(i => page.Owners(i).Single(o => o.Id == Mod).Marker).ToArray();
        Assert.Contains(SettingsMarker.Modified, seen);
    }

    [Fact]
    public void One_definition_says_whether_a_mod_has_anything_in_Settings()
    {
        Assert.True(UiEngine.HasSettingsFor(Mod));                      // a typed config
        Assert.True(UiEngine.HasSettingsFor("kiln"));
        Assert.False(UiEngine.HasSettingsFor("lantern-keeper"));
        Assert.False(UiEngine.HasSettingsFor(""));
        using (UiApi.AddSettingsActions("lantern-keeper", new UiSettingsActions { Buttons = [new("Relight", () => { })] }))
        {
            Assert.True(UiEngine.HasSettingsFor("lantern-keeper"));     // an action row
            Assert.NotNull(SettingsOwners.Source("lantern-keeper"));
        }
        Assert.False(UiEngine.HasSettingsFor("lantern-keeper"));
        Assert.Null(SettingsOwners.Source("lantern-keeper"));
        Assert.DoesNotContain(SettingsOwners.All(), o => o.Id == "lantern-keeper");
    }

    [Fact]
    public void A_mod_Kiln_does_not_know_is_named_in_words_not_by_its_id()
    {
        using var row = UiApi.AddSettingsActions("lantern-keeper", new UiSettingsActions { Buttons = [new("Relight", () => { })] });
        Assert.Equal("Lantern keeper", SettingsOwners.All().Single(o => o.Id == "lantern-keeper").Name);
        Assert.Equal("Flame Altars", SettingsOwners.ModName(Mod));   // the manifest's name wins
    }
}

[Collection(UiSerial.Name)]
public sealed class GameLookSettingsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "kiln-gamelook-" + Guid.NewGuid().ToString("N"));

    public GameLookSettingsTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        PlayerLook.ResetForTests();
        try { Directory.Delete(_dir, true); }
        catch (IOException) { }
    }

    [Fact]
    public void Kilnjson_reads_the_text_scale_sounds_motion_and_glyphs_clamped()
    {
        Assert.Equal(LookSettings.Default, PlayerLook.Parse("{\"ui\": {}}"));
        var s = PlayerLook.Parse("""{ "ui": { "text_scale": 1.25, "sounds": false, "reduced_motion": true, "glyphs": "PlayStation" } }""");
        Assert.Equal((1.2f, false, true, "playstation"), (s.TextScale, s.Sounds, s.ReducedMotion, s.Glyphs));
        s = PlayerLook.Parse("""{ "ui": { "text_scale": 9, "sounds": "no", "glyphs": "gamecube" } }""");
        Assert.Equal((1.4f, true, "auto"), (s.TextScale, s.Sounds, s.Glyphs));
        Assert.Equal(0.8f, LookSettings.TextScaleOf(0.1f));
        Assert.Equal(1f, LookSettings.TextScaleOf(float.NaN));
        Assert.Equal(UiGlyphFamily.Switch, (LookSettings.Default with { Glyphs = "switch" }).GlyphFamily);
    }

    [Fact]
    public void A_change_that_waits_for_its_save_is_written_when_a_mod_unloads_or_the_game_quits()
    {
        var path = Path.Combine(_dir, "kiln.json");
        PlayerLook.PathOverride = path;
        PlayerLook.Change(LookSettings.Default with { TextScale = 1.2f });   // saved half a second later by a worker
        PlayerLook.FlushSave();                                              // UiEngine.Retire: now
        Assert.Contains("\"text_scale\": 1.2", File.ReadAllText(path));
        Assert.Equal(1.2f, PlayerLook.Read(path).TextScale);
        PlayerLook.FlushSave();                                              // nothing waits: nothing written
    }

    [Fact]
    public void Kilnjson_gets_the_new_keys_only_once_one_is_set()
    {
        const string file = """
            {
              // Kiln
              "ui": { "look": "game", "theme": "", "background": 0.55, "opacity": 1, "scale": 1 }
            }
            """;
        Assert.Equal(file, PlayerLook.Splice(file, LookSettings.Default));  // nothing new set: the file as it was
        var text = PlayerLook.Splice(file, LookSettings.Default with { TextScale = 1.2f, ReducedMotion = true });
        Assert.Contains("// Kiln", text);
        Assert.Contains("\"text_scale\": 1.2", text);
        Assert.Contains("\"reduced_motion\": true", text);
        Assert.DoesNotContain("\"sounds\"", text);
        Assert.DoesNotContain("\"glyphs\"", text);
        var back = PlayerLook.Parse(text);
        Assert.Equal((1.2f, true), (back.TextScale, back.ReducedMotion));
        // back to the default: the key the file has keeps its place with the default value
        text = PlayerLook.Splice(text, LookSettings.Default);
        Assert.Contains("\"text_scale\": 1", text);
        Assert.Contains("\"reduced_motion\": false", text);
        Assert.Equal(LookSettings.Default, PlayerLook.Parse(text));
    }
}

// Back inside an owner's form, on top of the Kiln shell's own hold (UiWidgets.HeldBack: a game-look widget that had the press):
// the exact value being typed (Esc cancels only the edit), then the form (the directory; the inspector having the focus is no
// level: GitHub kiln#182), then the shell closes from the directory. The real UiDraw wrapper over a fake
// kiln.ui.widgets text field that answers the result bits the test scripts; ShellKeys.Press and the page's Back as
// KilnShell.Input and DoBack run them.
[Collection(UiSerial.Name)]
public sealed unsafe class BackOrderTests : IDisposable
{
    private static uint _answer;

    [System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static uint TextField(NativeStr id, NativeStr label, byte* buf, nuint cap, NativeStr placeholder, uint flags, NativeStr error) =>
        _answer;

    private readonly IKilnBackend _previous;
    private readonly WidgetsNative.Table* _table;
    private readonly UiDraw _ui = new();

    public BackOrderTests()
    {
        _previous = Backend.Current;
        FakeUiTable.Install();
        _table = (WidgetsNative.Table*)System.Runtime.InteropServices.NativeMemory.AllocZeroed((nuint)sizeof(WidgetsNative.Table));
        _table->Header = new ServiceHeader { Size = (uint)sizeof(WidgetsNative.Table), Version = 1 };
        _table->TextField = &TextField;
        FakeUiTable.Other[WidgetsNative.Service] = (nint)_table;
        Backend.Current = new FakeUiTable.Backend();
        UiNative.ResetForTests();
        ThemeNative.ResetForTests();
        WidgetsNative.ResetForTests();
        _ui.Frame.Number = 5000;  // past any frame another test noted widgets in
    }

    public void Dispose()
    {
        Backend.Current = _previous;
        UiNative.ResetForTests();
        ThemeNative.ResetForTests();
        WidgetsNative.ResetForTests();
        FakeUiTable.Free();
        System.Runtime.InteropServices.NativeMemory.Free(_table);
    }

    // One frame with Esc: the inspector's exact-value field answers `answer`, then the shell's keys and Back as it runs them
    private ShellBackStep Esc(ShellNav nav, ShellPageContext ctx, PageSettings page, uint answer)
    {
        _ui.Frame.Number++;
        _answer = answer;
        var exact = "250";
        _ui.TextBox("##exact", ref exact, "", 32);
        var (back, _) = ShellKeys.Press(_ui.FrameNumber, pageHolds: false, pageHeld: false, modal: false, claimed: true, gameDialogWas: false,
            escape: true, padB: false, backClicked: false, queued: 0, lb: false, rb: false, stepClicked: false);
        return back ? nav.Back(modalTookIt: false, pageTookIt: page.Back(ctx)) : ShellBackStep.None;
    }

    [Fact]
    public void Esc_goes_from_the_exact_value_to_the_form_then_the_directory_then_closes()
    {
        var nav = new ShellNav();
        nav.Open(ShellSection.Settings);
        var ctx = new ShellPageContext(nav);
        var page = new PageSettings();
        nav.Push("owner:kiln");
        page.Inspected = "look.size";                         // the exact value's field has the focus
        _ui.Frame.Number++;
        _answer = WidgetsNative.Active | WidgetsNative.Focused;
        var typed = "250";
        _ui.TextBox("##exact", ref typed, "", 32);              // being typed in
        Assert.Equal(ShellBackStep.None, Esc(nav, ctx, page, WidgetsNative.Cancelled | WidgetsNative.Focused));  // the edit only
        Assert.Equal("owner:kiln", nav.Route);
        // the inspector still has the focus: where the focus is, is no level (GitHub kiln#182), the form is
        Assert.Equal(ShellBackStep.Popped, Esc(nav, ctx, page, WidgetsNative.Focused)); // the form: the directory
        Assert.Equal("", nav.Route);
        Assert.Equal(ShellBackStep.Close, Esc(nav, ctx, page, 0));                      // the directory: the shell closes
    }
}

/// <summary>Reset to defaults asks Kiln's confirmation in the shell (plate 11's words); the form's bar asks only where no Kiln
/// surface is open. Clear UI placement asks the same way (no delete path without asking).</summary>
[Collection(UiSerial.Name)]
public sealed class ResetAsksTests : IDisposable
{
    private readonly IKilnBackend _previous = Backend.Current;

    public ResetAsksTests()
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
    public void ResetAsksInTheShellAndRunsOnlyOnTheAction()
    {
        ConfirmPanel.Observe(ConfirmHost.Shell, shellOpen: true);
        var page = new PageSettings();
        var reset = 0;
        page.AskReset("Flame Altars", () => reset++);
        Assert.False(page.AsksResetInBar);
        Assert.Equal("Reset Flame Altars settings?", ConfirmPanel.Current!.Question.Title);
        ConfirmPanel.Choose(false);
        Assert.Equal(0, reset);
        page.AskReset("Flame Altars", () => reset++);
        Assert.NotNull(ConfirmPanel.Current);  // the panel shows it (as its frame does), then the player answers
        ConfirmPanel.Choose(true);
        Assert.Equal(1, reset);
    }

    [Fact]
    public void WithoutAKilnSurfaceTheFormsBarAsks()
    {
        var page = new PageSettings();
        var reset = 0;
        page.AskReset("Flame Altars", () => reset++);
        Assert.True(page.AsksResetInBar);
        Assert.Equal(0, reset);
    }

    [Fact]
    public void ClearPlacementAsksInTheShellAndRunsOnlyOnTheAction()
    {
        ConfirmPanel.Observe(ConfirmHost.Shell, shellOpen: true);
        var page = new PageSettings();
        var cleared = 0;
        page.AskClearPlacement("Flame Altars", () => cleared++);
        Assert.False(page.AsksPlacementInBar);
        Assert.Equal("Clear UI placement for Flame Altars?", ConfirmPanel.Current!.Question.Title);
        Assert.Equal(("Keep placement", "Clear placement", ConfirmTone.Destructive),
            (ConfirmPanel.Current.Question.Safe, ConfirmPanel.Current.Question.Act, ConfirmPanel.Current.Question.Tone));
        ConfirmPanel.Choose(false);
        Assert.Equal(0, cleared);
        page.AskClearPlacement("Flame Altars", () => cleared++);
        Assert.NotNull(ConfirmPanel.Current);  // the panel shows it (as its frame does), then the player answers
        ConfirmPanel.Choose(true);
        Assert.Equal(1, cleared);
    }

    [Fact]
    public void WithoutAKilnSurfaceTheFormsBarAsksThePlacementQuestion()
    {
        var page = new PageSettings();
        var cleared = 0;
        page.AskClearPlacement("Flame Altars", () => cleared++);
        Assert.True(page.AsksPlacementInBar);
        Assert.Equal(0, cleared);
    }
}

/// <summary>Settings form scroll, selection, and focus restoration across Esc/Insert closes, Mouse4/Mouse5 history,
/// missing fields, unloaded mods, scale changes, active edits, and profile switches (GitHub kiln#299 and kiln#300).</summary>
[Collection(UiSerial.Name)]
public sealed unsafe partial class SettingsRestoreAndHistoryTests : IDisposable
{
    private const string LongMod = "worst-map-controls";

    private static string? _focusFieldId;
    private static string? _hoverFieldId;
    private static string? _lastFocusedWidgetId;
    private static bool _focusNextPending;
    private static bool _simulateAlwaysCenterJump;
    private static float _bodyScrollY;
    private static float _bodyScrollMaxY = 1600f;
    private static float _bodyWindowH = 400f;
    private static float _bodyWindowW = 860f;
    private static int _slotTiles;  // the form's tiles drawn this frame (item slots; a swatch is one with its colour)
    private static float _lastCursorY;
    private static bool _inBodyChild;
    private static float? _pendingImGuiScrollTarget;
    private static uint _lastToggleBits;
    private static readonly List<string> DrawnFieldIds = [];
    private static readonly List<string> DrawnButtons = [];  // the labels with their ids, as the page gives them
    private static string? _clickButton;
    private static bool _searchFocused;

    [System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static uint Button(NativeStr id, NativeStr label, uint kind, float width, uint flags, NativeStr hint)
    {
        var s = id.ToString();
        DrawnButtons.Add(s);
        _lastToggleBits = 0;
        if (s != _clickButton || (flags & WidgetsNative.FDisabled) != 0) return 0;
        _clickButton = null;
        return _lastToggleBits = WidgetsNative.Clicked;
    }

    [System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static uint SearchBox(NativeStr id, byte* buf, nuint cap, NativeStr placeholder, uint flags, NativeStr error) =>
        _lastToggleBits = _searchFocused ? WidgetsNative.Focused : 0;

    [System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static byte PanelBegin(NativeStr id, uint style, float w, float h) => 1;

    [System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static int GetWidgetState(WidgetsNative.State* s)
    {
        if (s == null) return 1;
        s->Result = _lastToggleBits;
        return 0;
    }

    [System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static uint Toggle(NativeStr id, NativeStr label, byte* value, uint flags, NativeStr hint)
    {
        var s = id.ToString();
        if (_inBodyChild) DrawnFieldIds.Add(s);
        if (_focusNextPending)
        {
            _focusNextPending = false;
            _lastFocusedWidgetId = s;
            if (_simulateAlwaysCenterJump)
                _pendingImGuiScrollTarget = 620f;  // simulates ImGui SetKeyboardFocusHere(AlwaysCenterY) on Appearing
        }
        uint bits = 0;
        if (s == _focusFieldId) bits |= WidgetsNative.Focused;
        if (s == _hoverFieldId) bits |= WidgetsNative.Hovered;
        _lastToggleBits = bits;
        return bits;
    }

    [System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static nint Zero() => 0;

    [System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static uint ItemSlot(NativeStr id, ulong image, uint rarity, uint flags, NativeStr error)
    {
        if (_inBodyChild) _slotTiles++;
        return 0;
    }

    private sealed class FakeOwnerSource(string id, string name, Func<IReadOnlyList<SettingField>> fields, SettingsOwnerKind kind = SettingsOwnerKind.Mod)
        : ISettingsSource
    {
        public readonly List<(string Key, object Value)> Writes = [];
        public int NotesAsked;

        public SettingsOwner Owner() => new(id, name, kind, fields(), ModId: id);
        public bool Set(string key, object value) { Writes.Add((key, value)); return true; }
        public object? Typed(string key, string text) => null;
        public IReadOnlyList<string> Notes()
        {
            NotesAsked++;
            return [];
        }
    }

    private readonly IKilnBackend _previous = Backend.Current;
    private readonly string _previousRoot = KilnPaths.Root;
    private readonly string? _previousConfig = (string?)typeof(KilnPaths).GetField("_config", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)?.GetValue(null);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "kiln-settings-restore-" + Guid.NewGuid().ToString("N"));
    private readonly WidgetsNative.Table* _table;
    private readonly UiDraw _ui = new();

    public SettingsRestoreAndHistoryTests()
    {
        FakeUiTable.Install();
        var size = sizeof(WidgetsNative.Table2);
        _table = (WidgetsNative.Table*)System.Runtime.InteropServices.NativeMemory.AllocZeroed((nuint)size);
        _table->Header = new ServiceHeader { Size = (uint)size, Version = 1 };
        var slots = (nint*)((byte*)_table + sizeof(ServiceHeader));
        for (var i = 0; i < (size - sizeof(ServiceHeader)) / sizeof(nint); i++)
            slots[i] = (nint)(delegate* unmanaged[Cdecl]<nint>)&Zero;
        _table->PanelBegin = &PanelBegin;
        _table->GetState = &GetWidgetState;
        _table->Toggle = &Toggle;
        _table->Button = &Button;
        _table->Search = &SearchBox;
        _table->ItemSlot = &ItemSlot;
        FakeUiTable.Other[WidgetsNative.Service] = (nint)_table;
        Backend.Current = new FakeUiTable.Backend();
        UiNative.ResetForTests();
        ThemeNative.ResetForTests();
        WidgetsNative.ResetForTests();
        ConfirmPanel.ResetForTests();
        UiPlacements.ResetForTests();
        UiPlacements.Debounce = TimeSpan.FromHours(1);  // the tests flush themselves
        _ui.Frame.Number = 9000;

        _focusFieldId = _hoverFieldId = _lastFocusedWidgetId = null;
        _focusNextPending = false;
        _simulateAlwaysCenterJump = false;
        _bodyScrollY = 0f;
        _bodyScrollMaxY = 1600f;
        _bodyWindowH = 400f;
        _bodyWindowW = 860f;
        _slotTiles = 0;
        _lastCursorY = 0f;
        _inBodyChild = false;
        _pendingImGuiScrollTarget = null;
        _lastToggleBits = 0;
        DrawnFieldIds.Clear();
        DrawnButtons.Clear();
        _clickButton = null;
        _searchFocused = false;

        var childStack = new Stack<string>();
        FakeUiTable.OnBeginChild = (id, w, h) =>
        {
            childStack.Push(id);
            if (id == "kiln.settings.body")
            {
                _inBodyChild = true;
                if (_pendingImGuiScrollTarget is { } next)
                {
                    _bodyScrollY = Math.Clamp(next, 0f, _bodyScrollMaxY);
                    _pendingImGuiScrollTarget = null;
                }
            }
        };
        FakeUiTable.OnEndChild = () =>
        {
            if (childStack.Count > 0 && childStack.Pop() == "kiln.settings.body")
                _inBodyChild = false;
        };
        FakeUiTable.OnSetCursorPos = (_, y) =>
        {
            if (_inBodyChild) _lastCursorY = y;
        };
        FakeUiTable.OnScrollHereY = ratio =>
        {
            if (!_inBodyChild) return;
            var target = ratio <= 0.01f ? 0f : _lastCursorY + 0.5f - _bodyWindowH / 2f;
            _pendingImGuiScrollTarget = Math.Max(0f, target);
        };
        FakeUiTable.OnFocusKeyboardHere = _ =>
        {
            if (_inBodyChild) _focusNextPending = true;
        };
        FakeUiTable.CustomCursor = c =>
        {
            if (!_inBodyChild)
            {
                c.WindowX = 356;
                c.WindowY = 154;
                c.WindowWidth = 900;
                c.WindowHeight = 760;
                return c;
            }
            c.WindowX = 376;
            c.WindowY = 291;
            c.WindowWidth = _bodyWindowW;
            c.WindowHeight = _bodyWindowH;
            c.AvailWidth = _bodyWindowW;
            c.AvailHeight = _bodyWindowH;
            c.X = 0;
            c.Y = 0;
            c.ScreenX = 376;
            c.ScreenY = 291 - _bodyScrollY;
            c.ScrollY = _bodyScrollY;
            c.ScrollMaxY = _bodyScrollMaxY;
            return c;
        };

        Directory.CreateDirectory(Path.Combine(_root, "profile-a"));
        Directory.CreateDirectory(Path.Combine(_root, "profile-b"));
        KilnPaths.Root = _root;
        KilnPaths.Config = Path.Combine(_root, "profile-a");
    }

    public void Dispose()
    {
        ConfirmPanel.ResetForTests();
        UiPlacements.ResetForTests();
        KilnPaths.Root = _previousRoot;
        KilnPaths.Config = _previousConfig!;
        Backend.Current = _previous;
        UiNative.ResetForTests();
        ThemeNative.ResetForTests();
        WidgetsNative.ResetForTests();
        FakeUiTable.Free();
        System.Runtime.InteropServices.NativeMemory.Free(_table);
        try { Directory.Delete(_root, true); }
        catch (IOException) { }
    }

    private static List<SettingField> MakeFields(int count, string prefix = LongMod + "/opt") =>
        Enumerable.Range(0, count).Select(i => new SettingField
        {
            Key = $"{prefix}{i:D2}",
            Label = $"Option {i:D2}",
            Kind = SettingControl.Toggle,
            Value = false,
            Default = false,
        }).ToList();

    private void DrawFrame(PageSettings page, ShellPageContext ctx, double nowMs, float scale = 1f)
    {
        _ui.Frame.Number++;
        _lastToggleBits = 0;
        _slotTiles = 0;
        DrawnFieldIds.Clear();
        DrawnButtons.Clear();
        ctx.Scale = scale;
        ctx.NowMs = nowMs;
        ctx.BeginFrame(ctx.Nav.TakeEntry());
        page.Draw(_ui, ctx);
        ctx.Nav.EndFrame();
    }

    [Fact]
    public void The_forms_search_draws_the_matches_keeps_the_inspected_one_shown_and_is_dropped_on_leaving_the_form()
    {
        var fields = MakeFields(30);
        fields[3] = fields[3] with { Label = "Hide world chests", Section = "Loot" };
        fields[25] = fields[25] with { Label = "Hide dungeon chests", Section = "Loot" };
        var src = new FakeOwnerSource(LongMod, "Worst Map Controls", () => fields);
        var nav = new ShellNav();
        nav.Open(ShellSection.Settings);
        var ctx = new ShellPageContext(nav) { Content = new PageRect(356, 154, 1492, 804) };
        var page = new PageSettings { SourceOf = id => id == LongMod ? src : null };
        Assert.True(page.Open("owner:" + LongMod, ctx));

        _bodyScrollY = 300f;
        DrawFrame(page, ctx, 100);
        DrawFrame(page, ctx, 116);
        Assert.True(DrawnFieldIds.Count > 2);  // the rows in view, not the matches only
        Assert.Equal(fields[0].Key, page.Inspected);
        Assert.Equal(300f, page.SavedOwnerState(LongMod)!.Value.ScrollUnits, 1);
        var hints = new ShellHintList();
        page.Hints(hints, ctx);
        Assert.Contains(hints.Items, h => h.Action == ShellHintAction.Search);  // the form has the search too

        // a term: only its matches are drawn, the inspected setting the first of them, the saved scroll (of the whole form) kept
        page.FormTerm = " CHESTS ";
        _bodyScrollY = 0f;
        DrawFrame(page, ctx, 132);
        Assert.Equal(["##" + fields[3].Key, "##" + fields[25].Key], DrawnFieldIds);
        Assert.Equal(fields[3].Key, page.Inspected);
        Assert.Equal(300f, page.SavedOwnerState(LongMod)!.Value.ScrollUnits, 1);

        // nothing matches: no field, nothing inspected, no throw
        page.FormTerm = "zzz";
        DrawFrame(page, ctx, 148);
        Assert.Empty(DrawnFieldIds);
        Assert.Null(page.Inspected);
        Assert.Null(page.Failed);

        // a cleared term brings the whole list back
        page.FormTerm = "";
        DrawFrame(page, ctx, 164);
        Assert.True(DrawnFieldIds.Count > 2);
        Assert.NotNull(page.Inspected);

        // leaving the form drops its term
        page.FormTerm = "chests";
        DrawFrame(page, ctx, 180);
        Assert.Equal(ShellBackStep.Popped, nav.Back(false, false));
        DrawFrame(page, ctx, 196);
        Assert.Equal("", nav.Route);
        Assert.Equal("", page.FormTerm);
    }

    private (PageSettings Page, ShellPageContext Ctx, ShellNav Nav, List<SettingField> Fields) OpenChestForm() => OpenChestForm(out _);

    private (PageSettings Page, ShellPageContext Ctx, ShellNav Nav, List<SettingField> Fields) OpenChestForm(out FakeOwnerSource src,
        SettingsOwnerKind kind = SettingsOwnerKind.Mod)
    {
        var fields = MakeFields(40);
        fields[3] = fields[3] with { Label = "Hide world chests", Section = "Loot" };
        fields[25] = fields[25] with { Label = "Hide dungeon chests", Section = "Loot" };
        var source = src = new FakeOwnerSource(LongMod, "The Worst Map Mod", () => fields, kind);
        var nav = new ShellNav();
        nav.Open(ShellSection.Settings);
        var ctx = new ShellPageContext(nav) { Content = new PageRect(356, 154, 1492, 804) };
        var page = new PageSettings { SourceOf = id => id == LongMod ? source : null };
        Assert.True(page.Open("owner:" + LongMod, ctx));
        return (page, ctx, nav, fields);
    }

    private void Frames(PageSettings page, ShellPageContext ctx, int count = 5)
    {
        for (var i = 0; i < count; i++) DrawFrame(page, ctx, ctx.NowMs + 16);
    }

    /// <summary>Clearing the term brings the whole form back as it was: its scroll and the setting explained beside it.</summary>
    [Fact]
    public void Clearing_the_forms_search_returns_to_the_place_and_setting_before_it()
    {
        var (page, ctx, _, fields) = OpenChestForm();
        _bodyScrollY = 900f;
        _focusFieldId = "##" + fields[24].Key;
        Frames(page, ctx, 2);
        Assert.Equal(fields[24].Key, page.Inspected);
        _focusFieldId = null;

        page.FormTerm = "chests";
        Frames(page, ctx);
        Assert.Equal(0f, _bodyScrollY);  // the matches start at the top
        Assert.Equal(fields[3].Key, page.Inspected);
        page.FormTerm = "chest";  // another term
        Frames(page, ctx);
        page.FormTerm = "";
        Frames(page, ctx);
        Assert.Equal(900f, _bodyScrollY, 1);
        Assert.Equal(fields[24].Key, page.Inspected);
        Assert.False(page.HasPendingScroll);
    }

    /// <summary>A match the player went to is where they are: it stays explained and in view with the term cleared, and when the
    /// form is left from its search and opened again.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_match_the_player_went_to_stays_in_view_in_the_whole_form(bool leave)
    {
        var (page, ctx, nav, fields) = OpenChestForm();
        Frames(page, ctx, 2);
        page.FormTerm = "chests";
        Frames(page, ctx);
        _focusFieldId = "##" + fields[25].Key;
        Frames(page, ctx, 2);
        Assert.Equal(fields[25].Key, page.Inspected);
        _focusFieldId = null;
        if (leave)
        {
            Assert.Equal(ShellBackStep.Popped, nav.Back(false, false));
            Frames(page, ctx, 1);
            Assert.True(page.Open("owner:" + LongMod, ctx));
        }
        else page.FormTerm = "";
        Frames(page, ctx);
        Assert.Equal(fields[25].Key, page.Inspected);
        Assert.Contains("##" + fields[25].Key, DrawnFieldIds);
        Assert.InRange(_bodyScrollY, 25 * PageSettings.FieldRow - _bodyWindowH, 25 * PageSettings.FieldRow + 40);  // (two captions over it)
        Assert.False(page.HasPendingScroll);
    }

    /// <summary>Leaving the form from its search without choosing a match: the next visit is where the form was before it.</summary>
    [Fact]
    public void A_form_left_from_its_search_opens_again_where_it_was_before()
    {
        var (page, ctx, nav, fields) = OpenChestForm();
        _bodyScrollY = 900f;
        _focusFieldId = "##" + fields[24].Key;
        Frames(page, ctx, 2);
        _focusFieldId = null;
        page.FormTerm = "chests";
        Frames(page, ctx);
        Assert.Equal(ShellBackStep.Popped, nav.Back(false, false));
        Frames(page, ctx, 1);
        Assert.Equal(fields[24].Key, page.SavedOwnerState(LongMod)!.Value.Inspected);
        Assert.True(page.Open("owner:" + LongMod, ctx));
        Frames(page, ctx);
        Assert.Equal("", page.FormTerm);
        Assert.Equal(900f, _bodyScrollY, 1);
        Assert.Equal(fields[24].Key, page.Inspected);
    }

    /// <summary>The search box is never what the menu opens on: its focus would start typing.</summary>
    [Fact]
    public void The_forms_search_is_remembered_as_the_setting_beside_it()
    {
        var (page, ctx, nav, fields) = OpenChestForm();
        _searchFocused = true;
        Frames(page, ctx, 2);
        Assert.Equal("field:" + fields[0].Key, nav.Remembered(ShellSection.Settings, "owner:" + LongMod));
        page.FormTerm = "dungeon";
        Frames(page, ctx, 2);
        Assert.Equal("field:" + fields[25].Key, nav.Remembered(ShellSection.Settings, "owner:" + LongMod));
        page.FormTerm = "zzz";
        Frames(page, ctx, 2);
        Assert.Equal("back", nav.Remembered(ShellSection.Settings, "owner:" + LongMod));
    }

    /// <summary>A row that only its name in the file found says that name under its own.</summary>
    [Fact]
    public void A_row_found_by_its_key_shows_the_key_before_its_note()
    {
        var (page, ctx, _, fields) = OpenChestForm();
        fields[7] = fields[7] with { RequiresRestart = true };
        Frames(page, ctx, 1);
        page.FormTerm = "OPT07";
        Frames(page, ctx);
        Assert.Equal(["##" + fields[7].Key], DrawnFieldIds);
        Assert.Equal("opt07 · " + PageSettings.NoteOf(fields[7], false, null), page.RowNote(fields[7], false, null));
        page.FormTerm = "option 07";  // its label has it: nothing to explain
        Frames(page, ctx);
        Assert.Equal(["##" + fields[7].Key], DrawnFieldIds);
        Assert.Equal(PageSettings.NoteOf(fields[7], false, null), page.RowNote(fields[7], false, null));
    }

    /// <summary>Reset is of the whole form: under a term that hides some of what it changes, the question says how many.</summary>
    [Fact]
    public void Reset_under_a_search_says_how_many_hidden_settings_it_changes()
    {
        var (page, ctx, _, fields) = OpenChestForm();
        foreach (var i in new[] { 3, 8, 9 }) fields[i] = fields[i] with { Value = true };
        Assert.Equal(2, SettingsDirectory.HiddenBy(SettingsEditor.ResetPlan(fields), " chests "));
        Assert.Equal(0, SettingsDirectory.HiddenBy(SettingsEditor.ResetPlan(fields), "  "));
        ConfirmPanel.Observe(ConfirmHost.Shell, shellOpen: true);

        string Ask(string term)
        {
            page.FormTerm = term;
            Frames(page, ctx, 2);
            _clickButton = "Reset to defaults";
            Frames(page, ctx, 1);
            Assert.Null(_clickButton);
            var body = ConfirmPanel.Current!.Question.Body;
            ConfirmPanel.ResetForTests();
            ConfirmPanel.Observe(ConfirmHost.Shell, shellOpen: true);
            return body;
        }

        Frames(page, ctx, 1);
        var plain = Ask("");
        Assert.Equal(plain + " This also resets 2 settings your search hides.", Ask("chests"));
        Assert.Equal(plain, Ask("opt"));  // it hides nothing the reset changes
        fields[9] = fields[9] with { Value = false };
        page.Hidden();
        Assert.Equal(plain + " This also resets 1 setting your search hides.", Ask("chests"));
    }

    /// <summary>What is not a setting: a mod's notes hide under a term, a row of buttons (Kiln's HUD row too) stays where one of
    /// its words has the term.</summary>
    [Fact]
    public void Notes_hide_and_rows_of_buttons_stay_only_where_their_words_have_the_term()
    {
        var (page, ctx, _, _) = OpenChestForm(out var src);
        using (UiApi.AddSettingsActions(LongMod, new UiSettingsActions { Caption = "Lantern tools", Buttons = [new("Apply to lanterns", () => { })] }))
        {
            bool Row() => DrawnButtons.Any(b => b.StartsWith("Apply to lanterns", StringComparison.Ordinal));
            Frames(page, ctx, 2);
            Assert.True(Row());
            Assert.True(src.NotesAsked > 0);
            page.FormTerm = " chests ";
            src.NotesAsked = 0;
            Frames(page, ctx, 2);
            Assert.False(Row());
            Assert.Equal(0, src.NotesAsked);
            page.FormTerm = " TOOLS ";
            Frames(page, ctx, 2);
            Assert.True(Row());
            Assert.Empty(DrawnFieldIds);
            page.FormTerm = "  ";
            Frames(page, ctx, 2);
            Assert.True(Row());
            Assert.True(src.NotesAsked > 0);
        }
    }

    [Fact]
    public void Kilns_hud_row_is_found_by_its_words()
    {
        var (page, ctx, _, _) = OpenChestForm(out _, SettingsOwnerKind.Kiln);
        bool Hud() => DrawnButtons.Any(b => b.EndsWith("##hud", StringComparison.Ordinal));
        Frames(page, ctx, 2);
        Assert.True(Hud());
        page.FormTerm = "chests";
        Frames(page, ctx, 2);
        Assert.False(Hud());
        page.FormTerm = "hud";
        Frames(page, ctx, 2);
        Assert.True(Hud());
        Assert.Empty(DrawnFieldIds);
    }

    /// <summary>Spaces alone are no search: the form is whole, and the menu opened again is where it was.</summary>
    [Fact]
    public void Spaces_in_the_forms_search_keep_the_saved_scroll()
    {
        var (page, ctx, nav, fields) = OpenChestForm();
        Frames(page, ctx, 1);  // the form is entered (with no term of its own)
        page.FormTerm = "  ";
        _bodyScrollY = 900f;
        Frames(page, ctx, 2);
        Assert.True(DrawnFieldIds.Count > 2);
        nav.Close(fromBack: false);
        page.Hidden();
        _bodyScrollY = 0f;
        nav.Open(isValid: loc => page.IsValidLocation(loc.Route, loc.Detail));
        Frames(page, ctx);
        Assert.Equal(900f, _bodyScrollY, 1);
        Assert.Equal(fields[0].Key, page.Inspected);
    }

    /// <summary>Open settings on the Mods page shows the mod's whole form, also when it is the form left open under a term.</summary>
    [Fact]
    public void Opening_the_form_from_another_page_shows_all_of_it()
    {
        var (page, ctx, nav, _) = OpenChestForm();
        Frames(page, ctx, 2);
        page.FormTerm = "chests";
        Frames(page, ctx);
        Assert.Equal(2, DrawnFieldIds.Count);
        nav.Go(ShellSection.Mods);
        page.Hidden();
        nav.Go(ShellSection.Settings);
        Assert.Equal("owner:" + LongMod, nav.Route);
        Assert.True(page.Open("owner:" + LongMod, ctx));
        Frames(page, ctx);
        Assert.Equal("", page.FormTerm);
        Assert.True(DrawnFieldIds.Count > 2);
    }

    /// <summary>The menu closed and opened again keeps the term, its matches and the one inspected (as the rest of the place).</summary>
    [Fact]
    public void Reopening_the_menu_keeps_the_forms_search_and_the_match_inspected()
    {
        var (page, ctx, nav, fields) = OpenChestForm();
        _bodyScrollY = 900f;
        Frames(page, ctx, 2);
        page.FormTerm = "chests";
        Frames(page, ctx);
        _focusFieldId = "##" + fields[25].Key;
        Frames(page, ctx, 2);
        Assert.Equal(fields[25].Key, page.Inspected);
        nav.Close(fromBack: false);
        page.Hidden();
        _focusFieldId = null;
        nav.Open(isValid: loc => page.IsValidLocation(loc.Route, loc.Detail));
        Frames(page, ctx);
        Assert.Equal("chests", page.FormTerm);
        Assert.Equal(["##" + fields[3].Key, "##" + fields[25].Key], DrawnFieldIds);
        Assert.Equal(fields[25].Key, page.Inspected);
        Assert.Equal(900f, page.SavedOwnerState(LongMod)!.Value.ScrollUnits, 1);
    }

    [Fact]
    public void RestoreScrollPixels_scales_and_clamps_for_UI_scale_and_text_scale_changes()
    {
        Assert.Equal(480f, PageSettings.RestoreScrollPixels(480f, 1f, 1f, 1f, 1500f), 2);
        Assert.Equal(720f, PageSettings.RestoreScrollPixels(480f, 1f, 1.5f, 1f, 2500f), 2);
        Assert.Equal(600f, PageSettings.RestoreScrollPixels(480f, 1f, 1f, 1.25f, 2500f), 2);
        Assert.Equal(200f, PageSettings.RestoreScrollPixels(480f, 1f, 1.5f, 1.25f, 200f), 2);  // clamped to shorter form
        Assert.Equal(0f, PageSettings.RestoreScrollPixels(480f, 1f, 1f, 1f, 0f));
        Assert.Equal(0f, PageSettings.RestoreScrollPixels(float.NaN, 1f, 1f, 1f, 500f));
        Assert.Equal(0f, PageSettings.RestoreScrollPixels(-50f, 1f, 1f, 1f, 500f));
    }

    [Fact]
    public void Offscreen_selection_and_scroll_survive_Esc_close_closing_fade_stationary_hover_and_reopen_and_Mouse4_at_root_is_noop()
    {
        var fields = MakeFields(40);
        var src = new FakeOwnerSource(LongMod, "Worst Map Controls", () => fields);
        var nav = new ShellNav();
        nav.Open(ShellSection.Settings);
        var ctx = new ShellPageContext(nav) { Content = new PageRect(356, 154, 1492, 804) };
        var page = new PageSettings { SourceOf = id => id == LongMod ? src : null };
        Assert.True(page.Open("owner:" + LongMod, ctx));

        // Scroll far down to an offscreen setting (field 30) and focus it
        var targetKey = fields[30].Key;
        _bodyScrollY = 1100f;
        _focusFieldId = "##" + targetKey;
        DrawFrame(page, ctx, 100);
        Assert.Equal(targetKey, page.Inspected);
        Assert.Equal("field:" + targetKey, nav.Remembered(ShellSection.Settings, "owner:" + LongMod));
        Assert.Equal(1100f, page.SavedOwnerState(LongMod)!.Value.ScrollUnits, 1);

        // Esc 1 unwinds the form to Settings directory; draw directory frame; Esc 2 closes menu
        Assert.Equal(ShellBackStep.Popped, nav.Back(false, false));
        _focusFieldId = null;
        DrawFrame(page, ctx, 120);
        Assert.Equal("", nav.Route);
        Assert.Equal(ShellBackStep.Close, nav.Back(false, false));
        nav.Close(fromBack: true);
        page.Hidden();

        // Closing fade draws while nav.IsOpen == false must not overwrite saved scroll or selection
        _bodyScrollY = 0f;
        DrawFrame(page, ctx, 140);
        Assert.Equal(targetKey, page.SavedOwnerState(LongMod)!.Value.Inspected);
        Assert.Equal(1100f, page.SavedOwnerState(LongMod)!.Value.ScrollUnits, 1);

        // Reopen without explicit destination: even with a stationary pointer hovering field 0 and ImGui's AlwaysCenterY
        // focus-scroll jump on frame 1, the page restores owner, offscreen inspected field, keyboard focus, and exact scroll!
        _hoverFieldId = "##" + fields[0].Key;
        _simulateAlwaysCenterJump = true;
        _lastFocusedWidgetId = null;
        nav.Open(isValid: loc => page.IsValidLocation(loc.Route, loc.Detail));
        Assert.Equal((ShellSection.Settings, "owner:" + LongMod), (nav.Section, nav.Route));
        DrawFrame(page, ctx, 200);  // frame 1: restores focus to field 30 and queues scroll to 1100
        Assert.Equal("##" + targetKey, _lastFocusedWidgetId);
        Assert.Equal(targetKey, page.Inspected);
        Assert.Contains("##" + targetKey, DrawnFieldIds);  // offscreen row kept & drawn on frame 1

        _simulateAlwaysCenterJump = false;
        DrawFrame(page, ctx, 216);  // frame 2: re-asserts exact 1100 scroll after AlwaysCenterY
        DrawFrame(page, ctx, 232);  // frame 3: settles at 1100
        Assert.Equal(1100f, _bodyScrollY, 1);
        Assert.Equal(targetKey, page.Inspected);
        Assert.False(page.HasPendingScroll);

        // Direct Insert close + closing fade + reopen also preserves scroll & selection
        nav.Close(fromBack: false);
        page.Hidden();
        _bodyScrollY = 0f;
        DrawFrame(page, ctx, 250);  // fade frame
        nav.Open(isValid: loc => page.IsValidLocation(loc.Route, loc.Detail));
        for (var i = 0; i < 4; i++) DrawFrame(page, ctx, 270 + i * 16);
        Assert.Equal(1100f, _bodyScrollY, 1);
        Assert.Equal(targetKey, page.Inspected);

        // Reopen at changed scale (1.5x): restored scroll scales proportionally and clamps cleanly
        nav.Close(fromBack: false);
        page.Hidden();
        _bodyScrollY = 0f;
        _bodyScrollMaxY = 2600f;
        nav.Open(isValid: loc => page.IsValidLocation(loc.Route, loc.Detail));
        for (var i = 0; i < 4; i++) DrawFrame(page, ctx, 400 + i * 16, scale: 1.5f);
        Assert.Equal(1650f, _bodyScrollY, 1);

        // Extra Mouse4 at history root leaves menu open with zero route, focus, or scroll change
        Assert.True(nav.HistoryBack(loc => page.IsValidLocation(loc.Route, loc.Detail)));  // back to Settings directory
        Assert.False(nav.CanGoBack());
        nav.Focused("owner:" + LongMod);
        var routeBefore = nav.Route;
        var focusBefore = nav.Remembered(ShellSection.Settings, routeBefore);
        Assert.False(nav.HistoryBack(loc => page.IsValidLocation(loc.Route, loc.Detail)));
        Assert.True(nav.IsOpen);
        Assert.Equal(routeBefore, nav.Route);
        Assert.Equal(focusBefore, nav.Remembered(ShellSection.Settings, routeBefore));
        Assert.Equal(1100f, page.SavedOwnerState(LongMod)!.Value.ScrollUnits, 1);
    }

    [Fact]
    public void Removed_mod_and_missing_field_recover_cleanly_without_stale_owner_state()
    {
        var fields = MakeFields(40);
        FakeOwnerSource? live = new(LongMod, "Worst Map Controls", () => fields);
        var nav = new ShellNav();
        nav.Open(ShellSection.Settings);
        var ctx = new ShellPageContext(nav) { Content = new PageRect(356, 154, 1492, 804) };
        var page = new PageSettings { SourceOf = id => id == LongMod ? live : null };
        Assert.True(page.Open("owner:" + LongMod, ctx));

        _bodyScrollY = 1200f;
        _focusFieldId = "##" + fields[30].Key;
        DrawFrame(page, ctx, 100);
        Assert.Equal(fields[30].Key, page.Inspected);

        // Shrink owner fields (remove field 30 and drop count to 12) while closed -> field & focus recover and scroll clamps
        nav.Close(fromBack: false);
        page.Hidden();
        _focusFieldId = null;
        fields = MakeFields(12);
        _bodyScrollY = 0f;
        _bodyScrollMaxY = 192f;
        nav.Open(isValid: loc => page.IsValidLocation(loc.Route, loc.Detail));
        for (var i = 0; i < 4; i++) DrawFrame(page, ctx, 200 + i * 16);
        Assert.Equal(fields[0].Key, page.Inspected);
        Assert.Equal("##" + fields[0].Key, _lastFocusedWidgetId);
        Assert.InRange(_bodyScrollY, 0f, 192f);

        // Unload mod while closed (after Esc exit) -> reopens on Settings directory with no stale saved owner state
        Assert.Equal(ShellBackStep.Popped, nav.Back(false, false));
        Assert.Equal(ShellBackStep.Close, nav.Back(false, false));
        nav.Close(fromBack: true);
        page.Hidden();
        live = null;
        nav.Open(isValid: loc => page.IsValidLocation(loc.Route, loc.Detail));
        Assert.Equal((ShellSection.Settings, ""), (nav.Section, nav.Route));
        Assert.Null(page.SavedOwnerState(LongMod));
    }

    [Fact]
    public void Active_edit_commits_once_and_reset_confirm_cancels_safely_and_profile_switch_clears_state()
    {
        var fields = MakeFields(25);
        var src = new FakeOwnerSource(LongMod, "Worst Map Controls", () => fields);
        var nav = new ShellNav();
        nav.Open(ShellSection.Settings);
        var ctx = new ShellPageContext(nav) { Content = new PageRect(356, 154, 1492, 804) };
        var page = new PageSettings { SourceOf = id => id == LongMod ? src : null };
        Assert.True(page.Open("owner:" + LongMod, ctx));
        _bodyScrollY = 500f;
        DrawFrame(page, ctx, 100);

        // Held gesture flushes ONCE across Back + route change + Hidden (zero double save or unintended edit)
        var writes = 0;
        var target = new RecordingTarget(() => writes++);
        var slider = new SettingField { Key = "r", Label = "Radius", Kind = SettingControl.Slider, Value = 10.0, Default = 10.0, Min = 0, Max = 100 };
        page.Editor.Change(target, LongMod, slider, 42.0, inGesture: true, nowMs: 110);
        Assert.Equal(0, writes);
        page.Editor.Flush(target, 120);
        page.Editor.Flush(target, 130);  // second flush (e.g. Hidden after Back) is a no-op
        Assert.Equal(1, writes);
        Assert.True(page.Editor.History.CanUndo(LongMod));

        // Bar reset confirmation cancels safely on Back and clears on Hidden without running reset
        var resets = 0;
        page.AskReset("Worst Map Controls", () => resets++);
        Assert.True(page.AsksResetInBar);
        Assert.True(page.Back(ctx));
        Assert.False(page.AsksResetInBar);
        Assert.Equal(0, resets);
        page.AskReset("Worst Map Controls", () => resets++);
        page.Hidden();
        Assert.False(page.AsksResetInBar);
        Assert.Equal(0, resets);

        // Profile switch resets saved scroll/selection and undo history, and scrolls fresh visit back to top
        KilnPaths.Config = Path.Combine(_root, "profile-b");
        _bodyScrollY = 500f;  // stale ImGui window scroll from previous profile
        DrawFrame(page, ctx, 200);
        DrawFrame(page, ctx, 216);
        Assert.False(page.Editor.History.CanUndo(LongMod));
        Assert.Equal(0f, _bodyScrollY, 1);
    }

    [Fact]
    public void The_clear_placement_button_shows_only_with_entries_asks_first_and_clears_only_that_mod()
    {
        var (page, ctx, _, _) = OpenChestForm();
        Frames(page, ctx, 2);
        // nothing remembered for the mod: no button (not a disabled one)
        Assert.DoesNotContain("Clear UI placement", DrawnButtons);
        UiPlacements.Put(LongMod, window: true, "Spell list", new UiPlacements.Entry(0.5f, 0.5f, 300, 200));
        UiPlacements.Put("other-mod", window: false, "Atlas", new UiPlacements.Entry(0.2f, 0.2f, 100, 100));
        Frames(page, ctx, 1);
        Assert.Contains("Clear UI placement", DrawnButtons);

        // the click never deletes straight: Kiln's question comes first, and the safe choice keeps everything
        ConfirmPanel.Observe(ConfirmHost.Shell, shellOpen: true);
        _clickButton = "Clear UI placement";
        Frames(page, ctx, 1);
        Assert.Null(_clickButton);  // the button was drawn and clicked
        Assert.Equal("Clear UI placement for The Worst Map Mod?", ConfirmPanel.Current!.Question.Title);
        ConfirmPanel.Choose(false);
        Assert.NotNull(UiPlacements.Get(LongMod, window: true, "Spell list"));

        // on the action: the mod's entries go (windows and screens), the other mod stays. RemoveMod leaves the write to the
        // debounce worker (the callback runs on the render thread, where Flush is not allowed), so the test flushes it.
        _clickButton = "Clear UI placement";
        Frames(page, ctx, 1);
        Assert.Equal("Clear placement", ConfirmPanel.Current!.Question.Act);
        ConfirmPanel.Choose(true);
        UiPlacements.Flush();
        Assert.Null(UiPlacements.Get(LongMod, window: true, "Spell list"));
        Assert.NotNull(UiPlacements.Get("other-mod", window: false, "Atlas"));
        var file = File.ReadAllText(Path.Combine(_root, "profile-a", "ui-placement.json"));
        Assert.DoesNotContain(LongMod, file, StringComparison.Ordinal);
        Assert.Contains("other-mod", file, StringComparison.Ordinal);
        // and with nothing left to clear, the button is gone again
        Frames(page, ctx, 1);
        Assert.DoesNotContain("Clear UI placement", DrawnButtons);
    }

    [Fact]
    public void Closing_fade_pointer_hover_never_mutates_inspected_setting_or_saved_state()
    {
        var fields = MakeFields(20);
        var src = new FakeOwnerSource(LongMod, "Worst Map Controls", () => fields);
        var nav = new ShellNav();
        nav.Open(ShellSection.Settings);
        var ctx = new ShellPageContext(nav) { Content = new PageRect(356, 154, 1492, 804) };
        var page = new PageSettings { SourceOf = id => id == LongMod ? src : null };
        Assert.True(page.Open("owner:" + LongMod, ctx));

        _bodyScrollY = 420f;
        _focusFieldId = "##" + fields[12].Key;
        DrawFrame(page, ctx, 100);
        Assert.Equal(fields[12].Key, page.Inspected);

        // Close shell: closing fade draws with nav.IsOpen == false while pointer moves over another row
        nav.Close(fromBack: false);
        page.Hidden();
        _focusFieldId = null;
        _hoverFieldId = "##" + fields[1].Key;
        DrawFrame(page, ctx, 116);
        Assert.Equal(fields[12].Key, page.Inspected);
        Assert.Equal(fields[12].Key, page.SavedOwnerState(LongMod)!.Value.Inspected);
        Assert.Equal(420f, page.SavedOwnerState(LongMod)!.Value.ScrollUnits, 1);
    }

    // kiln#340, the form's side: a colour setting of 18 swatches in a body 815 wide at scale 1 (rows 791 units wide without the
    // scroll bar, 775 with it): 9 swatches a line fit the first (two lines), only 8 the second (three: the drop-down). Laid out
    // leaving the bar's gutter either way (PageSettings.ScrollGutter), the row is the same picker whether or not the form
    // scrolls, and the bar, once it comes, stays (before: two lines of tiles without the bar and a drop-down with it, so the
    // bar came and went every frame while that row crossed the view's height).
    [Fact]
    public void Form_340_tiles_keep_their_lines_whether_or_not_the_form_scrolls()
    {
        var colour = new SettingField
        {
            Key = LongMod + "/trail", Label = "Trail colour", Kind = SettingControl.Choice, Visual = SettingVisual.Swatches,
            Value = "O0", Default = "O0",
            Choices = [.. Enumerable.Range(0, 18).Select(i => new SettingChoice("O" + i, "O" + i) { Swatch = new Color(1, 2, 3) })],
        };
        var fields = MakeFields(3);
        fields.Add(colour);
        var src = new FakeOwnerSource(LongMod, "Worst Map Controls", () => fields);
        var nav = new ShellNav();
        nav.Open(ShellSection.Settings);
        var ctx = new ShellPageContext(nav) { Content = new PageRect(356, 154, 1492, 804) };
        var page = new PageSettings { SourceOf = id => id == LongMod ? src : null };
        Assert.True(page.Open("owner:" + LongMod, ctx));
        _bodyWindowW = 815f;
        _bodyWindowH = 2000f;
        var endY = 0f;
        FakeUiTable.OnSetCursorPos = (_, y) =>
        {
            if (_inBodyChild) endY = Math.Max(endY, y);
        };
        var now = 100.0;
        (int Tiles, float ContentHeight) Frame(float scrollMaxY)
        {
            _bodyScrollMaxY = scrollMaxY;
            endY = 0f;
            DrawFrame(page, ctx, now += 16);
            return (_slotTiles, endY + 16f);  // the region's content ends with a 16-unit item
        }
        for (var i = 0; i < 3; i++) Frame(0f);  // the form settles (its first focus)
        var still = Frame(0f);
        var scrolled = Frame(5f);
        Assert.Equal(0, still.Tiles);  // 8 a line with the gutter left out: three lines, so the drop-down
        Assert.Equal(still, scrolled);  // the same picker and the same height either way

        // as Dear ImGui does: a frame's scroll range is the last frame's content less the view (3 pixels shorter than it)
        var viewH = still.ContentHeight - 3f;
        _bodyWindowH = viewH;
        var scrollMax = 0f;
        var bars = "";
        for (var frame = 0; frame < 12; frame++)
        {
            var (_, contentH) = Frame(scrollMax);
            bars += scrollMax > 0f ? '|' : '.';
            scrollMax = Math.Max(0f, contentH - viewH);
        }
        Assert.Equal("." + new string('|', 11), bars);

        // a form 15 units wider fits 9 a line with the gutter left out: two lines of tiles, with the bar or without it
        _bodyWindowW = 830f;
        _bodyWindowH = 2000f;
        for (var i = 0; i < 2; i++) Frame(0f);
        var wideStill = Frame(0f);
        var wideScrolled = Frame(5f);
        Assert.Equal(18, wideStill.Tiles);
        Assert.Equal(wideStill, wideScrolled);
    }

    private sealed class RecordingTarget(Action onSet) : ISettingsTarget
    {
        public void Set(string owner, string key, object value) => onSet();
    }
}

/// <summary>The form's bar on a narrow form (1280 x 720 at a 150 % Kiln size: the bar is 468 units wide): Undo, Reset to
/// defaults and Clear UI placement stay inside the form panel, Clear UI placement on a second row under Undo (the bar a row
/// taller, the fields over it a row shorter), the bar's placement question and its "(saved when a world runs)" note are never
/// cut past the panel's edge; on a wide form the three stay on one row. A fake kiln.ui.theme measures the labels (UI buttons
/// 9 pixels a character, secondary text 7) and a fake kiln.ui.widgets records where each button is put.</summary>
[Collection(UiSerial.Name)]
public sealed unsafe class SettingsBarLayoutTests : IDisposable
{
    private const string Mod = "worst-map-controls";
    private const float Left = 356, Top = 154, Height = 760;  // the form panel's inside, in pixels (s = 1)
    private const float ButtonPx = 9, SecondaryPx = 7;

    private static float _windowWidth;
    private static (float X, float Y) _cursorAt;
    private static readonly List<(string Label, float X, float Y)> Buttons = [];
    private static readonly List<(float X, float Y, string Text)> Texts = [];
    private static readonly Dictionary<string, float> ChildHeights = [];
    private static string? _click;

    [System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static uint Button(NativeStr id, NativeStr label, uint kind, float width, uint flags, NativeStr hint)
    {
        var s = id.ToString();
        Buttons.Add((s, _cursorAt.X, _cursorAt.Y));
        if (s != _click || (flags & WidgetsNative.FDisabled) != 0) return 0;
        _click = null;
        return WidgetsNative.Clicked;
    }

    [System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static byte PanelBegin(NativeStr id, uint style, float w, float h) => 1;

    [System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static int GetWidgetState(WidgetsNative.State* s) => 1;

    [System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static int FailTokens(ThemeNative.Tokens* t) => 1;

    [System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static int ThemeText(uint style, float x, float y, NativeStr text, float size, uint flags, uint layer)
    {
        Texts.Add((x, y, text.ToString()));
        return 0;
    }

    [System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static void ThemeTextSize(uint style, NativeStr text, float size, float* w, float* h)
    {
        *w = Width(text.ToString(), (GameTextStyle)style);
        *h = 18;
    }

    [System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static nint Zero() => 0;

    private static float Width(string text, GameTextStyle style) =>
        new System.Globalization.StringInfo(text).LengthInTextElements * (style == GameTextStyle.UiButton ? ButtonPx : SecondaryPx);

    /// <summary>A compact button's width as kiln.ui.widgets draws it (widgets_state.h button_width): the label and 19 units
    /// each side, at least 120 units.</summary>
    private static float ButtonWidth(string label) => Math.Max(120, Width(label, GameTextStyle.UiButton) + 38);

    private sealed class Source(Func<IReadOnlyList<SettingField>> fields) : ISettingsSource
    {
        public SettingsOwner Owner() => new(Mod, "Worst Map Controls", SettingsOwnerKind.Mod, fields(), ModId: Mod);
        public bool Set(string key, object value) => true;
        public object? Typed(string key, string text) => null;
        public IReadOnlyList<string> Notes() => [];
    }

    private readonly IKilnBackend _previous = Backend.Current;
    private readonly string _previousRoot = KilnPaths.Root;
    private readonly string? _previousConfig = (string?)typeof(KilnPaths).GetField("_config", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)?.GetValue(null);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "kiln-settings-bar-" + Guid.NewGuid().ToString("N"));
    private readonly WidgetsNative.Table* _widgets;
    private readonly ThemeNative.Table* _theme;
    private readonly UiDraw _ui = new();

    public SettingsBarLayoutTests()
    {
        FakeUiTable.Install();
        var size = sizeof(WidgetsNative.Table2);
        _widgets = (WidgetsNative.Table*)System.Runtime.InteropServices.NativeMemory.AllocZeroed((nuint)size);
        _widgets->Header = new ServiceHeader { Size = (uint)size, Version = 1 };
        _widgets->PanelBegin = &PanelBegin;
        _widgets->GetState = &GetWidgetState;
        _widgets->Button = &Button;
        FillZeroSlots((byte*)_widgets, size);
        _theme = (ThemeNative.Table*)System.Runtime.InteropServices.NativeMemory.AllocZeroed((nuint)sizeof(ThemeNative.Table));
        _theme->Header = new ServiceHeader { Size = (uint)sizeof(ThemeNative.Table), Version = 1 };
        _theme->GetTokens = &FailTokens;
        _theme->Text = &ThemeText;
        _theme->TextSize = &ThemeTextSize;
        FillZeroSlots((byte*)_theme, sizeof(ThemeNative.Table));
        FakeUiTable.Other[WidgetsNative.Service] = (nint)_widgets;
        FakeUiTable.Other[ThemeNative.Service] = (nint)_theme;
        Backend.Current = new FakeUiTable.Backend();
        UiNative.ResetForTests();
        ThemeNative.ResetForTests();
        WidgetsNative.ResetForTests();
        ConfirmPanel.ResetForTests();
        UiPlacements.ResetForTests();
        UiPlacements.Debounce = TimeSpan.FromHours(1);
        _ui.Frame.Number = 5000;
        Buttons.Clear();
        Texts.Clear();
        ChildHeights.Clear();
        _click = null;
        _cursorAt = default;

        // one window for the whole form (its panel's inside): a button's place is where the page last put the cursor
        FakeUiTable.CustomCursor = c =>
        {
            c.WindowX = Left;
            c.WindowY = Top;
            c.WindowWidth = _windowWidth;
            c.WindowHeight = Height;
            c.AvailWidth = _windowWidth;
            c.AvailHeight = Height;
            c.ScreenX = Left;
            c.ScreenY = Top;
            return c;
        };
        FakeUiTable.OnSetCursorPos = (x, y) => _cursorAt = (x + Left, y + Top);
        FakeUiTable.OnBeginChild = (id, w, h) => ChildHeights[id] = h;

        Directory.CreateDirectory(Path.Combine(_root, "profile"));
        KilnPaths.Root = _root;
        KilnPaths.Config = Path.Combine(_root, "profile");
    }

    public void Dispose()
    {
        ConfirmPanel.ResetForTests();
        UiPlacements.ResetForTests();
        KilnPaths.Root = _previousRoot;
        KilnPaths.Config = _previousConfig!;
        Backend.Current = _previous;
        UiNative.ResetForTests();
        ThemeNative.ResetForTests();
        WidgetsNative.ResetForTests();
        FakeUiTable.Free();
        System.Runtime.InteropServices.NativeMemory.Free(_widgets);
        System.Runtime.InteropServices.NativeMemory.Free(_theme);
        try { Directory.Delete(_root, true); }
        catch (IOException) { }
    }

    private static void FillZeroSlots(byte* table, int totalBytes)
    {
        var slots = (nint*)(table + sizeof(ServiceHeader));
        for (var i = 0; i < (totalBytes - sizeof(ServiceHeader)) / sizeof(nint); i++)
            if (slots[i] == 0) slots[i] = (nint)(delegate* unmanaged[Cdecl]<nint>)&Zero;
    }

    private (PageSettings Page, ShellPageContext Ctx) OpenForm()
    {
        var fields = Enumerable.Range(0, 12).Select(i => new SettingField
        {
            Key = $"{Mod}/opt{i:D2}", Label = $"Option {i:D2}", Kind = SettingControl.Toggle, Value = false, Default = false,
        }).ToList();
        var src = new Source(() => fields);
        var nav = new ShellNav();
        nav.Open(ShellSection.Settings);
        var ctx = new ShellPageContext(nav) { Content = new PageRect(Left, Top, 1492, 804) };
        var page = new PageSettings { SourceOf = id => id == Mod ? src : null };
        Assert.True(page.Open("owner:" + Mod, ctx));
        return (page, ctx);
    }

    private void Frame(PageSettings page, ShellPageContext ctx)
    {
        _ui.Frame.Number++;
        Buttons.Clear();
        Texts.Clear();
        ChildHeights.Clear();
        ctx.Scale = 1;
        ctx.NowMs += 16;
        ctx.BeginFrame(ctx.Nav.TakeEntry());
        page.Draw(_ui, ctx);
        ctx.Nav.EndFrame();
    }

    private static (string Label, float X, float Y) Drawn(string label) => Buttons.Single(b => b.Label == label);

    // every button inside the bar's run (30 units in from each side of the panel's inside) and above the panel's bottom
    private static void InsidePanel(float width, params string[] labels)
    {
        foreach (var label in labels)
        {
            var (_, x, y) = Drawn(label);
            Assert.True(x >= Left + 30 - 0.5f, $"{label} starts at {x}, left of the bar");
            Assert.True(x + ButtonWidth(label) <= Left + width - 30 + 0.5f, $"{label} ends at {x + ButtonWidth(label)}, past {Left + width - 30}");
            Assert.True(y + 40 <= Top + Height - 0.5f, $"{label} ends at {y + 40}, under the panel");
        }
    }

    [Fact]
    public void At_1280x720_and_150_percent_Clear_UI_placement_wraps_under_Undo_and_every_button_stays_inside_the_panel()
    {
        Assert.Equal(1f, ShellLayout.Fit(1280, 720, 1.5f));  // a 150 % Kiln size gives way to the 1280 x 720 canvas: s = 1
        _windowWidth = 468 + 60;  // the bar: 468 units
        var (page, ctx) = OpenForm();
        Frame(page, ctx);
        // nothing remembered for the mod: Undo and Reset to defaults on one row, the bar its usual height
        Assert.DoesNotContain(Buttons, b => b.Label == "Clear UI placement");
        InsidePanel(_windowWidth, "Undo", "Reset to defaults");
        Assert.Equal(Drawn("Undo").Y, Drawn("Reset to defaults").Y);
        var oneRow = ChildHeights["kiln.settings.body"];

        UiPlacements.Put(Mod, window: true, "Atlas", new UiPlacements.Entry(0.5f, 0.5f, 300, 200));
        Frame(page, ctx);
        // Undo + Reset to defaults + Clear UI placement do not fit 468 units: the third starts a row of its own under Undo
        Assert.True(ButtonWidth("Undo") + ButtonWidth("Reset to defaults") + ButtonWidth("Clear UI placement") + 20 > 468);
        InsidePanel(_windowWidth, "Undo", "Reset to defaults", "Clear UI placement");
        var (_, undoX, undoY) = Drawn("Undo");
        Assert.Equal(undoY, Drawn("Reset to defaults").Y);
        Assert.Equal((undoX, undoY + PageSettings.BarRow), (Drawn("Clear UI placement").X, Drawn("Clear UI placement").Y));
        Assert.True(Drawn("Reset to defaults").X > undoX);  // the order the keyboard and controller walk: Undo, Reset, Clear
        Assert.Equal(["Undo", "Reset to defaults", "Clear UI placement"],
            Buttons.Select(b => b.Label).Where(l => l is "Undo" or "Reset to defaults" or "Clear UI placement"));
        // the bar is a row taller, the fields over it a row shorter
        Assert.Equal(oneRow - PageSettings.BarRow, ChildHeights["kiln.settings.body"], 1);

        // the click on the second row still asks (no Kiln surface here: the bar's own question)
        _click = "Clear UI placement";
        Frame(page, ctx);
        Assert.Null(_click);
        Assert.True(page.AsksPlacementInBar);
    }

    [Fact]
    public void On_a_wide_form_the_three_buttons_stay_on_one_row()
    {
        _windowWidth = 930;  // 1920 x 1080 at 100 %
        var (page, ctx) = OpenForm();
        Frame(page, ctx);
        var oneRow = ChildHeights["kiln.settings.body"];
        UiPlacements.Put(Mod, window: false, "Atlas", new UiPlacements.Entry(0.5f, 0.5f, 300, 200));
        Frame(page, ctx);
        InsidePanel(_windowWidth, "Undo", "Reset to defaults", "Clear UI placement");
        var (_, undoX, undoY) = Drawn("Undo");
        var (_, resetX, resetY) = Drawn("Reset to defaults");
        var (_, clearX, clearY) = Drawn("Clear UI placement");
        Assert.Equal((undoY, undoY), (resetY, clearY));
        Assert.Equal(undoX + ButtonWidth("Undo") + 10, resetX, 1);
        Assert.Equal(resetX + ButtonWidth("Reset to defaults") + 10, clearX, 1);
        Assert.Equal(oneRow, ChildHeights["kiln.settings.body"], 1);  // the bar keeps its height
    }

    [Fact]
    public void The_bar_s_placement_question_at_468_units_puts_its_words_whole_on_their_own_row()
    {
        _windowWidth = 468 + 60;
        var (page, ctx) = OpenForm();
        UiPlacements.Put(Mod, window: true, "Atlas", new UiPlacements.Entry(0.5f, 0.5f, 300, 200));
        Frame(page, ctx);
        var wrapped = ChildHeights["kiln.settings.body"];
        _click = "Clear UI placement";
        Frame(page, ctx);
        Assert.True(page.AsksPlacementInBar);
        Frame(page, ctx);
        InsidePanel(_windowWidth, "Keep placement", "Clear placement");
        var (_, keepX, keepY) = Drawn("Keep placement");
        Assert.Equal(keepY, Drawn("Clear placement").Y);
        const string ask = "Clear remembered window positions for Worst Map Controls?";
        var words = Texts.Single(t => t.Text.StartsWith("Clear remembered", StringComparison.Ordinal));
        Assert.Equal(ask, words.Text);  // whole, not cut to a few letters beside the buttons
        Assert.Equal(keepX, words.X);   // on the row under them
        Assert.True(words.Y > keepY + 40);
        Assert.True(words.X + Width(ask, GameTextStyle.UiSecondary) <= Left + _windowWidth - 30);
        Assert.Equal(wrapped, ChildHeights["kiln.settings.body"], 1);  // the bar does not change height while it asks

        // keep: nothing is cleared
        _click = "Keep placement";
        Frame(page, ctx);
        Assert.False(page.AsksPlacementInBar);
        Assert.True(UiPlacements.HasEntries(Mod));
    }

    [Theory]
    [InlineData("(saved when a world runs)")]
    [InlineData("(wird gespeichert, wenn eine Welt läuft)")]
    [InlineData("(se guarda cuando hay un mundo en marcha)")]
    public void The_saved_later_note_is_cut_to_the_room_left_on_its_row(string note)
    {
        // the bar at 468 units without Clear UI placement: the note after Reset to defaults has only what is left of the row
        float left = Left + 30, right = Left + 468 + 30;
        float[] two = [ButtonWidth("Undo"), ButtonWidth("Reset to defaults")];
        var (slots, rows) = PageSettings.BarRows(two, left, right, 1);
        Assert.Equal(1, rows);
        var (x, row, room) = PageSettings.BarNote(new PageSettings.BarPlan(null, ["Undo", "Reset to defaults"], two, slots, rows), right, 1);
        Assert.Equal((0, left + two[0] + 10 + two[1] + 18), (row, x));
        var shown = SettingsDraw.Fit(_ui, note, GameTextStyle.UiSecondary, room);
        Assert.True(x + Width(shown, GameTextStyle.UiSecondary) <= right, $"'{shown}' runs past the panel");
        if (Width(note, GameTextStyle.UiSecondary) > room) Assert.EndsWith("…", shown, StringComparison.Ordinal);

        // with Clear UI placement wrapped under Undo, the note follows it on the second row, with room for all of it
        float[] three = [.. two, ButtonWidth("Clear UI placement")];
        (slots, rows) = PageSettings.BarRows(three, left, right, 1);
        Assert.Equal(2, rows);
        (x, row, room) = PageSettings.BarNote(new PageSettings.BarPlan(Mod, ["Undo", "Reset to defaults", "Clear UI placement"], three, slots, rows), right, 1);
        Assert.Equal(1, row);
        shown = SettingsDraw.Fit(_ui, note, GameTextStyle.UiSecondary, room);
        Assert.True(x + Width(shown, GameTextStyle.UiSecondary) <= right, $"'{shown}' runs past the panel");
        if (note.StartsWith("(saved", StringComparison.Ordinal)) Assert.Equal(note, shown);  // English: whole
    }
}
