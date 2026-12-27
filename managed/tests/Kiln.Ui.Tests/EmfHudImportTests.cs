// SPDX-License-Identifier: MIT
// A player's EMF HUD layout read once into Kiln's (EmfHudImport.cs): the converter on its own (every mapping, the clamps, the
// fields that are dropped one by one, a newer format, names in any case, EMF's own example), EMF's file-name rule and the ini
// value, and the run-once rules over a fake host (the marker, a profile with a layout, no measurement yet, no file, a read-only
// layout file, stacks whose boxes are not known). No game.
using System.Text.Json;
using Kiln.FakeUi;
using Xunit;

namespace Kiln.EmfHudImportTests;

public sealed class ConvertTests
{
    private const string Example = """
        {"format":1,"name":"Default","build":1317040,
         "vitals_order":["mana","health","stamina"],"buffs_up":true,
         "colours":{"health":{"fill":"#ff4040","end":"#ff9090","damage":"#ffc0a0"},"mana":{"empty":"#00000000"},"panel":"#20202080"},
         "elements":{"playerStatusParent":{"x":5,"y":-2.5,"scale":1.25,"hidden":false},
                     "bar:mana":{"x":1,"y":0,"scale":1,"hidden":false},
                     "lines:top_right":{"x":-3,"y":4,"scale":0.8,"hidden":false}}}
        """;

    private static HudPanelKey Key(string part) => new("@kiln", "game-" + part);

    [Fact]
    public void The_example_of_the_format_comes_out_as_each_mapping_says()
    {
        var r = EmfHudImport.Convert(Example, 1920);
        Assert.Null(r.Refusal);
        // a game part: percent of the UI space, 1080 high and 1920 wide here
        var vitals = Assert.Single(r.Parts);
        Assert.Equal(Key("vitals"), vitals.Key);
        Assert.Equal(new HudPanelLayout(HudAnchor.TopLeft, 96, -27, 1.25f, false), vitals.Value);
        // the bars: whole units, the order, the status list, the colours (an end colour is the fill's end)
        Assert.Equal(new BarOrder(HudBar.Mana, HudBar.Health, HudBar.Stamina), r.Bars.Order);
        Assert.Equal(true, r.Bars.StatusUp);
        Assert.Equal(19f, r.Bars.Mana.Dx);
        Assert.Equal(0f, r.Bars.Mana.Dy);
        Assert.Null(r.Bars.Mana.Hidden);
        Assert.Equal(0x00000001u, r.Bars.Mana.Empty);  // "#00000000": see-through, kept apart from Kiln's "the game's alpha"
        Assert.Equal(0xFF404000u, r.Bars.Health.Fill);
        Assert.Equal(0xFF909000u, r.Bars.Health.FillEnd);
        Assert.Equal(0xFFC0A000u, r.Bars.Health.Damage);
        Assert.Equal(0x20202080u, r.Bars.Panel);
        Assert.Null(r.Bars.Health.Dx);
        // a stack: the scale only; its place is a note
        Assert.Equal(new EmfHudStack(0.8f, false), Assert.Single(r.Stacks).Value);
        Assert.Equal(HudAnchor.TopRight, Assert.Single(r.Stacks).Key);
        Assert.Contains(r.Notes, n => n.StartsWith("lines:top_right") && n.Contains("not imported"));
    }

    [Fact]
    public void The_width_is_the_UI_spaces_and_the_height_is_always_1080()
    {
        const string text = """{"format":1,"elements":{"doActionbar":{"x":10,"y":10},"bar:stamina":{"x":-10,"y":-10}}}""";
        var wide = EmfHudImport.Convert(text, 2520);
        Assert.Equal(new HudPanelLayout(HudAnchor.TopLeft, 252, 108), wide.Parts[Key("hotbar")]);
        Assert.Equal(-252f, wide.Bars.Stamina.Dx);
        Assert.Equal(-108f, wide.Bars.Stamina.Dy);
        var narrow = EmfHudImport.Convert(text, 1440);
        Assert.Equal(new HudPanelLayout(HudAnchor.TopLeft, 144, 108), narrow.Parts[Key("hotbar")]);
        Assert.Equal(-144f, narrow.Bars.Stamina.Dx);
    }

    [Fact]
    public void Each_of_the_14_scopes_is_its_game_part_and_names_are_read_in_any_case()
    {
        var ids = Enum.GetValues<GameHudPart>().Where(GameHudPartsPlan.IsPlayPart).Select(GameHudPartsPlan.Name).ToArray();
        Assert.Equal(14, EmfHudImport.PartScopes.Length);
        var elements = string.Join(",", EmfHudImport.PartScopes.Select((s, i) => $"\"{(i % 2 == 0 ? s.ToUpperInvariant() : s)}\":{{\"x\":{i + 1},\"y\":0}}"));
        var r = EmfHudImport.Convert("{\"format\":1,\"elements\":{" + elements + "}}", 1000);
        Assert.Equal(14, r.Parts.Count);
        for (var i = 0; i < 14; i++) Assert.Equal((i + 1) * 10f, r.Parts[Key(ids[i])].OffsetX);
        Assert.Equal(["vitals", "buffs", "hotbar", "compass", "shroud", "quests", "oxygen", "loot", "boss", "crosshair", "chat", "notifications", "multitool", "stamina_ring"], ids);
        var bars = EmfHudImport.Convert("""{"format":1,"elements":{"Bar:Health":{"x":1},"BAR:MANA":{"hidden":true},"lines:BOTTOM_LEFT":{"hidden":true}}}""", 1000);
        Assert.Equal(10f, bars.Bars.Health.Dx);
        Assert.Equal(true, bars.Bars.Mana.Hidden);
        Assert.Equal(new EmfHudStack(1, true), bars.Stacks[HudAnchor.BottomLeft]);
    }

    [Fact]
    public void An_element_at_the_defaults_makes_no_entry_and_a_hidden_part_keeps_its_place()
    {
        var r = EmfHudImport.Convert("""{"format":1,"elements":{"chatParent":{"x":0,"y":0,"scale":1,"hidden":false},"bossRoot":{"hidden":true}}}""", 1920);
        Assert.Equal(new HudPanelLayout(HudAnchor.TopLeft, 0, 0, 1, true), Assert.Single(r.Parts).Value);
        Assert.Equal(Key("boss"), Assert.Single(r.Parts).Key);
        Assert.True(EmfHudImport.Convert("""{"format":1,"elements":{}}""", 1920).IsEmpty);
        Assert.True(EmfHudImport.Convert("""{"format":1}""", 1920).IsEmpty);
    }

    [Fact]
    public void Offsets_and_scales_are_clamped_as_EMF_and_Kiln_clamp_them()
    {
        var r = EmfHudImport.Convert("""{"format":1,"elements":{"lootLogRoot":{"x":250,"y":-250,"scale":9},"bossRoot":{"scale":0.1},"chatParent":{"x":12.3456,"scale":1.23456}}}""", 1920);
        Assert.Equal(new HudPanelLayout(HudAnchor.TopLeft, 1920, -1080, 2f), r.Parts[Key("loot")]);  // 100 percent of the space, the scale at most 2
        Assert.Equal(0.5f, r.Parts[Key("boss")].Scale);
        Assert.Equal(12.35f / 100 * 1920, r.Parts[Key("chat")].OffsetX, 0.01);  // EMF rounds to hundredths
        Assert.Equal(1.23f, r.Parts[Key("chat")].Scale);
        Assert.Contains(r.Notes, n => n.Contains("lootLogRoot.x") && n.Contains("outside"));
        // Kiln's own limit of a move is 4000 units, whatever the width
        var big = EmfHudImport.Convert("""{"format":1,"elements":{"chatParent":{"x":100,"y":100},"bar:health":{"x":-100}}}""", 9000);
        Assert.Equal(4000f, big.Parts[Key("chat")].OffsetX);
        Assert.Equal(-4000f, big.Bars.Health.Dx);
    }

    [Fact]
    public void A_bad_field_drops_only_itself()
    {
        var r = EmfHudImport.Convert("""
            {"format":1,"vitals_order":["mana","mana","health"],"buffs_up":"yes",
             "colours":{"health":{"fill":"red","end":"#ff9090","bogus":"#000000"},"nobody":{"fill":"#000000"},"mana":"x","panel":5},
             "elements":{"playerStatusParent":{"x":"left","y":10,"scale":"big","hidden":"no"},
                         "doActionbar":5,"unknownPart":{"x":1},"bar:health":{"x":1,"y":2,"scale":2}}}
            """, 1000);
        Assert.Null(r.Refusal);
        Assert.Equal(new HudPanelLayout(HudAnchor.TopLeft, 0, 108), Assert.Single(r.Parts).Value);  // only y was good
        Assert.Null(r.Bars.Order);
        Assert.Null(r.Bars.StatusUp);
        Assert.Null(r.Bars.Health.Fill);
        Assert.Equal(0xFF909000u, r.Bars.Health.FillEnd);
        Assert.Null(r.Bars.Panel);
        Assert.Equal(10f, r.Bars.Health.Dx);
        Assert.Equal(22f, r.Bars.Health.Dy);  // 2 percent of 1080, rounded
        foreach (var part in new[] { "playerStatusParent.x", "playerStatusParent.scale", "playerStatusParent.hidden", "doActionbar", "unknownPart", "vitals_order", "buffs_up",
                     "colours.health.fill", "unknown part \"bogus\"", "colours: unknown bar \"nobody\"", "colours.mana", "colours.panel", "bar:health.scale" })
            Assert.Contains(r.Notes, n => n.Contains(part));
    }

    [Fact]
    public void Colours_take_game_as_unset_a_missing_hash_and_both_alpha_spellings()
    {
        var r = EmfHudImport.Convert("""
            {"format":1,"colours":{"health":{"fill":"game","empty":"102030","damage":"#10203040","heal":"#102030"},
                                    "stamina":{"FILL":"#aabbcc","End":"GAME"},"panel":"Game"}}
            """, 1000);
        Assert.Null(r.Bars.Health.Fill);
        Assert.Equal(0x10203000u, r.Bars.Health.Empty);
        Assert.Equal(0x10203040u, r.Bars.Health.Damage);
        Assert.Equal(0x10203000u, r.Bars.Health.Heal);
        Assert.Equal(0xAABBCC00u, r.Bars.Stamina.Fill);
        Assert.Null(r.Bars.Stamina.FillEnd);
        Assert.Null(r.Bars.Panel);
        Assert.DoesNotContain(r.Notes, n => n.Contains("not a colour"));
    }

    [Fact]
    public void The_default_order_is_no_order_and_a_good_one_in_any_case_is_kept()
    {
        Assert.Null(EmfHudImport.Convert("""{"format":1,"vitals_order":["health","mana","stamina"]}""", 1000).Bars.Order);
        var r = EmfHudImport.Convert("""{"format":1,"vitals_order":["Stamina","HEALTH","mana"],"buffs_up":false}""", 1000);
        Assert.Equal(new BarOrder(HudBar.Stamina, HudBar.Health, HudBar.Mana), r.Bars.Order);
        Assert.Null(r.Bars.StatusUp);  // false is the game's
    }

    [Fact]
    public void Stacks_take_scale_and_hide_but_never_a_place()
    {
        var r = EmfHudImport.Convert("""{"format":1,"elements":{"lines:top_right":{"x":-3,"y":4},"lines:bottom_right":{"scale":1.5},"lines:bottom_left":{"hidden":true,"scale":0.25}}}""", 1000);
        Assert.False(r.Stacks.ContainsKey(HudAnchor.TopRight));  // a place alone is nothing to import
        Assert.Equal(new EmfHudStack(1.5f, false), r.Stacks[HudAnchor.BottomRight]);
        Assert.Equal(new EmfHudStack(0.5f, true), r.Stacks[HudAnchor.BottomLeft]);
        Assert.Empty(r.Parts);
        Assert.True(r.Bars.IsEmpty);
    }

    [Theory]
    [InlineData("""{"format":2,"elements":{"chatParent":{"x":5}}}""", "newer EMF")]
    [InlineData("""{"format":99}""", "newer EMF")]
    [InlineData("""{"format":0}""", "not a HUD layout format")]
    [InlineData("""{"elements":{}}""", "no \"format\"")]
    [InlineData("""{"format":"1"}""", "not a number")]
    [InlineData("""[1,2]""", "not a JSON object")]
    [InlineData("""{"format":1,""", "not JSON")]
    [InlineData("", "not JSON")]
    public void A_file_that_is_no_layout_of_this_format_imports_nothing_and_says_why(string text, string why)
    {
        var r = EmfHudImport.Convert(text, 1920);
        Assert.Contains(why, r.Refusal);
        Assert.True(r.IsEmpty);
    }

    [Fact]
    public void A_layout_over_the_size_limit_or_with_no_width_is_refused()
    {
        var big = "{\"format\":1,\"pad\":\"" + new string('x', 70_000) + "\"}";
        Assert.Contains("64 KB", EmfHudImport.Convert(big, 1920).Refusal);
        Assert.NotNull(EmfHudImport.Convert("""{"format":1}""", 0).Refusal);
        Assert.NotNull(EmfHudImport.Convert("""{"format":1}""", float.NaN).Refusal);
    }

    [Fact]
    public void A_repeated_name_keeps_the_last_and_trailing_commas_and_comments_are_forgiven()
    {
        var r = EmfHudImport.Convert("""
            {"format":1, /* made by hand */
             "colours":{"Panel":"#20202080","panel":"game"},
             "elements":{"chatParent":{"x":1},"CHATPARENT":{"x":2},
                         "bossRoot":{"hidden":true},"BOSSROOT":{"x":0,"y":0,"scale":1,"hidden":false},
                         "lines:top_right":{"scale":1.5},"LINES:TOP_RIGHT":{"scale":1},},}
            """, 1000);
        Assert.Equal(20f, r.Parts[Key("chat")].OffsetX);
        Assert.False(r.Parts.ContainsKey(Key("boss")));
        Assert.False(r.Stacks.ContainsKey(HudAnchor.TopRight));
        Assert.Null(r.Bars.Panel);

        // A later bad panel colour also clears an earlier spelling, matching EMF's layout.cpp and bar slots.
        var badPanel = EmfHudImport.Convert("""{"format":1,"colours":{"Panel":"#20202080","panel":5}}""", 1000);
        Assert.Null(badPanel.Bars.Panel);
        Assert.Contains(badPanel.Notes, n => n.Contains("colours.panel"));

        // Non-finite numbers (1e309) and negative zero are handled cleanly without throwing or writing -0.
        var edge = EmfHudImport.Convert("""{"format":1,"elements":{"chatParent":{"x":1e309,"y":-0.0,"scale":1e309,"hidden":true}}}""", 1000);
        Assert.Equal(0f, edge.Parts[Key("chat")].OffsetX);
        Assert.False(float.IsNegative(edge.Parts[Key("chat")].OffsetY));
        Assert.Equal(1f, edge.Parts[Key("chat")].Scale);
        Assert.Contains(edge.Notes, n => n.Contains("chatParent.x"));
        Assert.Contains(edge.Notes, n => n.Contains("chatParent.scale"));
    }

    [Theory]
    [InlineData(1920f, 96f, 0f, -32f)]   // 16:9
    [InlineData(2520f, 126f, 0f, -32f)]  // 21:9
    [InlineData(3840f, 192f, 0f, -32f)]  // 32:9
    [InlineData(1728f, 86.4f, 0f, -32f)] // 16:10
    [InlineData(1440f, 72f, 0f, -32f)]   // 4:3
    public void Real_EMF_layout_to_json_fixture_converts_accurately_across_aspect_ratios(float width, float vitalsX, float manaDx, float manaDy)
    {
        // Exact format written by EMF v0.6.22 layout_to_json() (src/core/hud_editor/layout.cpp).
        const string emfWritten = """
            {
              "format": 1,
              "name": "Default",
              "build": 1287369,
              "vitals_order": ["mana", "health", "stamina"],
              "buffs_up": true,
              "colours": {"health": {"fill": "#ff4040"}, "mana": {"empty": "#00000000"}, "panel": "#20202080"},
              "elements": {
                "playerStatusParent": {"x": 5, "y": -2.5, "scale": 1, "hidden": false},
                "compassSurvivalMeterParent": {"x": 0, "y": 0, "scale": 1, "hidden": true},
                "bar:mana": {"x": 0, "y": -3, "scale": 1, "hidden": false},
                "lines:bottom_left": {"x": 2, "y": -5, "scale": 1.5, "hidden": false}
              }
            }
            """;
        var r = EmfHudImport.Convert(emfWritten, width);
        Assert.Null(r.Refusal);
        Assert.Equal(2, r.Parts.Count);
        Assert.Equal(vitalsX, r.Parts[Key("vitals")].OffsetX, 0.01f);
        Assert.Equal(-27f, r.Parts[Key("vitals")].OffsetY, 0.01f);
        Assert.Equal(new HudPanelLayout(HudAnchor.TopLeft, 0, 0, 1, true), r.Parts[Key("compass")]);
        Assert.Equal(new BarOrder(HudBar.Mana, HudBar.Health, HudBar.Stamina), r.Bars.Order);
        Assert.Equal(true, r.Bars.StatusUp);
        Assert.Equal(manaDx, r.Bars.Mana.Dx);
        Assert.Equal(manaDy, r.Bars.Mana.Dy);
        Assert.Equal(0xFF404000u, r.Bars.Health.Fill);
        Assert.Equal(0x00000001u, r.Bars.Mana.Empty);
        Assert.Equal(0x20202080u, r.Bars.Panel);
        Assert.Equal(new EmfHudStack(1.5f, false), r.Stacks[HudAnchor.BottomLeft]);
        Assert.Contains(r.Notes, n => n.StartsWith("lines:bottom_left") && n.Contains("not imported"));
    }

    [Fact]
    public void An_escape_that_is_no_text_refuses_instead_of_throwing()
    {
        var r = EmfHudImport.Convert("{\"format\":1,\"elements\":{\"\\ud800\":{\"x\":1}}}", 1000);
        Assert.NotNull(r);  // either the bad name is skipped or the file is refused; it never throws
    }

    [Theory]
    [InlineData("Default", "default")]
    [InlineData("  My Layout! ", "my-layout")]
    [InlineData("a  b--c", "a-b-c")]
    [InlineData("Before reset", "before-reset")]
    [InlineData("---", "profile-")]
    [InlineData("con", "con-profile")]
    [InlineData("LPT1", "lpt1-profile")]
    [InlineData("x_y.z", "x-y-z")]
    public void The_slug_is_EMFs_profile_slug(string name, string slug)
    {
        var got = EmfHudImport.Slug(name);
        if (slug == "profile-") Assert.StartsWith(slug, got);
        else Assert.Equal(slug, got);
    }

    [Fact]
    public void A_name_outside_ASCII_gets_the_hash_of_its_lower_cased_bytes_after_it()
    {
        // fnv1a32 of "caf\xC3\xA9" (the ASCII letters lower-cased, the bytes of the accent as they are), as profiles.cpp computes it
        uint h = 0x811c9dc5u;
        foreach (var b in new byte[] { (byte)'c', (byte)'a', (byte)'f', 0xC3, 0xA9 }) h = (h ^ b) * 0x01000193u;
        Assert.Equal("caf-" + h.ToString("x8"), EmfHudImport.Slug("Café"));
        Assert.Equal("caf-" + h.ToString("x8"), EmfHudImport.Slug("CAFÉ".Replace("É", "é")));
        Assert.StartsWith("profile-", EmfHudImport.Slug("日本"));
        Assert.Equal("default", EmfHudImport.Slug("Default"));
    }

    [Theory]
    [InlineData("[hud_editor]\nactive_layout=Night\n", "Night")]
    [InlineData("[Hud_Editor]\r\nACTIVE_LAYOUT = My Layout ; the one for the night\r\n", "My Layout")]
    [InlineData("; a comment\n[core]\nactive_layout=Wrong\n[hud_editor]\nshow_outlines=1\nactive_layout=Right\n", "Right")]
    [InlineData("[hud_editor]\nactive_layout=\n", null)]
    [InlineData("[other]\nactive_layout=Nope\n", null)]
    [InlineData("\uFEFF[hud_editor]\nactive_layout=Bom\n", "Bom")]
    [InlineData("", null)]
    public void The_active_layout_is_read_from_the_hud_editor_section_of_the_ini(string ini, string? name)
    {
        Assert.Equal(name, EmfHudImport.ActiveLayoutName(ini));
    }
}

internal sealed class FakeHost : IEmfHudImportHost
{
    public string Profile { get; set; } = "profile-a";
    public bool LayoutReadOnly { get; set; }
    public bool HasPartsOrBars { get; set; }
    public bool HasPartsOrBarsDraft { get; set; }
    public bool Marker;
    public string? MarkerText;
    public string? Active;
    public readonly Dictionary<string, string> Files = new(StringComparer.Ordinal);  // slug -> text
    public float? Width;
    public int Loads, Wants, MarkerWrites, ReadsOfFiles;
    public bool WriteFails;
    public readonly HashSet<HudAnchor> KnownBoxes = [];
    public readonly HashSet<HudAnchor> OverriddenBoxes = [];
    public readonly HashSet<HudAnchor> DraftBoxes = [];
    public HudLayouts.ImportWriteResult? ForcePartsResult;
    public IReadOnlyDictionary<HudPanelKey, HudPanelLayout>? PartsApplied;
    public BarsLayout? BarsApplied;
    public readonly List<(HudAnchor, float, bool)> StacksApplied = [];
    public readonly List<string> Logs = [];

    public void LoadProfile() => Loads++;
    public bool MarkerExists(string profile) => Marker;
    public bool WriteMarker(string profile, string json)
    {
        MarkerWrites++;
        if (WriteFails || profile != Profile) return false;
        Marker = true;
        MarkerText = json;
        return true;
    }
    public string? ActiveLayoutName() => Active;
    public string? ReadLayout(string slug, out string path)
    {
        ReadsOfFiles++;
        path = $"game/emf/hud/{slug}.json";
        return Files.GetValueOrDefault(slug);
    }
    public float? MeasuredWidth() => Width;
    public void WantMeasurement() => Wants++;
    public HudLayouts.ImportWriteResult ApplyParts(string profile, IReadOnlyDictionary<HudPanelKey, HudPanelLayout> parts, BarsLayout bars)
    {
        if (ForcePartsResult is { } forced) return forced;
        if (profile != Profile || LayoutReadOnly) return HudLayouts.ImportWriteResult.Aborted;
        if (HasPartsOrBars) return HudLayouts.ImportWriteResult.ExistingLayout;
        PartsApplied = parts;
        BarsApplied = bars;
        HasPartsOrBars = parts.Count > 0 || !bars.IsEmpty;
        return HudLayouts.ImportWriteResult.Written;
    }
    public HudPanels.LineBoxLookResult ApplyStack(string profile, HudAnchor anchor, float scale, bool hidden)
    {
        if (profile != Profile || LayoutReadOnly) return HudPanels.LineBoxLookResult.Unavailable;
        if (!KnownBoxes.Contains(anchor)) return HudPanels.LineBoxLookResult.NotDrawn;
        if (DraftBoxes.Contains(anchor)) return HudPanels.LineBoxLookResult.HasDraft;
        if (OverriddenBoxes.Contains(anchor)) return HudPanels.LineBoxLookResult.HasOverride;
        StacksApplied.Add((anchor, scale, hidden));
        return HudPanels.LineBoxLookResult.Saved;
    }
    public void Log(string line) => Logs.Add(line);
}

public sealed class RunTests
{
    private const string Layout = """{"format":1,"elements":{"playerStatusParent":{"x":5,"y":-2.5,"scale":1.25},"bar:mana":{"x":1},"lines:top_right":{"scale":0.8}}}""";
    private readonly FakeHost _host = new() { Width = 1920 };
    private readonly EmfHudImportRun _run;

    public RunTests() => _run = new EmfHudImportRun(_host);

    private JsonElement Marker() => JsonDocument.Parse(_host.MarkerText!).RootElement;

    [Fact]
    public void The_layout_is_read_once_and_the_marker_says_what_came_from_where()
    {
        _host.Files["default"] = Layout;
        _run.Tick();
        Assert.Equal(new HudPanelLayout(HudAnchor.TopLeft, 96, -27, 1.25f), Assert.Single(_host.PartsApplied!).Value);
        Assert.Equal(19f, _host.BarsApplied!.Mana.Dx);
        var marker = Marker();
        Assert.Equal("imported", marker.GetProperty("result").GetString());
        Assert.Equal("game/emf/hud/default.json", marker.GetProperty("source").GetString());
        Assert.Equal("Default", marker.GetProperty("layout").GetString());
        Assert.Equal(["game-vitals"], marker.GetProperty("gameParts").EnumerateArray().Select(e => e.GetString()).ToArray());
        Assert.True(marker.GetProperty("bars").GetBoolean());
        Assert.Equal(1920, marker.GetProperty("uiWidth").GetSingle());
        var log = Assert.Single(_host.Logs);
        Assert.Contains("1 game part(s)", log);
        Assert.Contains("default.json", log);
        // once: nothing more happens, however often it is ticked
        var reads = _host.ReadsOfFiles;
        _run.Tick();
        _run.Tick();
        Assert.Equal(reads, _host.ReadsOfFiles);
        Assert.Equal(1, _host.MarkerWrites);
        Assert.Single(_host.Logs);
        Assert.Equal("profile-a", _run.DoneFor);
    }

    [Fact]
    public void A_marker_that_exists_stops_everything()
    {
        _host.Marker = true;
        _host.Files["default"] = Layout;
        _run.Tick();
        Assert.Null(_host.PartsApplied);
        Assert.Equal(0, _host.MarkerWrites);
        Assert.Equal(0, _host.ReadsOfFiles);
        Assert.Equal(0, _host.Wants);
    }

    [Fact]
    public void A_profile_with_a_layout_of_its_own_is_left_alone_and_never_asked_again()
    {
        _host.HasPartsOrBars = true;
        _host.Files["default"] = Layout;
        _run.Tick();
        Assert.Null(_host.PartsApplied);
        Assert.Equal("existing-layout", Marker().GetProperty("result").GetString());
        Assert.Equal(0, _host.ReadsOfFiles);
        _host.HasPartsOrBars = false;  // the player resets everything later: still nothing is imported
        _host.Marker = true;
        _run.Tick();
        Assert.Null(_host.PartsApplied);
    }

    [Fact]
    public void Nothing_is_imported_before_the_UI_space_is_measured_and_the_measurement_is_asked_for()
    {
        _host.Files["default"] = Layout;
        _host.Width = null;
        _run.Tick();
        _run.Tick();
        Assert.Null(_host.PartsApplied);
        Assert.Equal(0, _host.MarkerWrites);
        Assert.Equal(2, _host.Wants);
        Assert.Equal(1, _host.ReadsOfFiles);  // the file was read once, not at every tick
        _host.Width = 2520;
        _run.Tick();
        Assert.Equal(126f, _host.PartsApplied!.Single().Value.OffsetX);  // 5 percent of 2520
        Assert.Equal(1, _host.MarkerWrites);
    }

    [Fact]
    public void No_layout_file_is_a_marker_and_no_log_line_and_nothing_asks_for_a_measurement()
    {
        _run.Tick();
        Assert.Equal("no-layout", Marker().GetProperty("result").GetString());
        Assert.Empty(_host.Logs);
        Assert.Equal(0, _host.Wants);
        Assert.Null(_host.PartsApplied);
    }

    [Fact]
    public void The_active_layout_of_the_ini_is_looked_for_by_its_slug_then_default()
    {
        _host.Active = "My Night Layout";
        _host.Files["my-night-layout"] = """{"format":1,"elements":{"bossRoot":{"hidden":true}}}""";
        _host.Files["default"] = Layout;
        _run.Tick();
        Assert.Equal("game-boss", Assert.Single(_host.PartsApplied!).Key.Id);
        Assert.Equal("My Night Layout", Marker().GetProperty("layout").GetString());
    }

    [Fact]
    public void An_active_layout_with_no_file_falls_back_to_default()
    {
        _host.Active = "Gone";
        _host.Files["default"] = Layout;
        _run.Tick();
        Assert.Equal("game-vitals", Assert.Single(_host.PartsApplied!).Key.Id);
        Assert.Equal("game/emf/hud/default.json", Marker().GetProperty("source").GetString());
    }

    [Fact]
    public void A_newer_format_imports_nothing_logs_why_and_still_marks_the_profile()
    {
        _host.Files["default"] = """{"format":2,"elements":{"bossRoot":{"hidden":true}}}""";
        _run.Tick();
        Assert.Null(_host.PartsApplied);
        var marker = Marker();
        Assert.Equal("refused", marker.GetProperty("result").GetString());
        Assert.Contains("newer EMF", marker.GetProperty("reason").GetString());
        Assert.Contains("newer EMF", Assert.Single(_host.Logs));
    }

    [Fact]
    public void A_layout_with_nothing_in_it_is_marked_nothing()
    {
        _host.Files["default"] = """{"format":1,"elements":{}}""";
        _run.Tick();
        Assert.Equal("nothing", Marker().GetProperty("result").GetString());
    }

    [Fact]
    public void A_layout_file_that_could_not_be_read_means_nothing_is_done_and_no_marker_is_written()
    {
        _host.LayoutReadOnly = true;
        _host.Files["default"] = Layout;
        _run.Tick();
        Assert.Null(_host.PartsApplied);
        Assert.Equal(0, _host.MarkerWrites);
        Assert.Equal(0, _host.ReadsOfFiles);
        Assert.Equal("profile-a", _run.DoneFor);  // not looked at again this start
    }

    [Fact]
    public void A_line_box_is_scaled_only_when_its_default_place_is_known()
    {
        _host.Files["default"] = """{"format":1,"elements":{"lines:top_right":{"scale":0.8},"lines:bottom_left":{"hidden":true}}}""";
        _host.KnownBoxes.Add(HudAnchor.BottomLeft);
        _run.Tick();
        Assert.Equal([(HudAnchor.BottomLeft, 1f, true)], _host.StacksApplied);
        var marker = Marker();
        Assert.Equal(["BottomLeft"], marker.GetProperty("lineBoxes").EnumerateArray().Select(e => e.GetString()).ToArray());
        Assert.Equal(["TopRight"], marker.GetProperty("lineBoxesLeftOut").EnumerateArray().Select(e => e.GetString()).ToArray());
        Assert.Equal("imported", marker.GetProperty("result").GetString());
        Assert.Contains("1 left out", Assert.Single(_host.Logs));
    }

    [Fact]
    public void A_marker_that_cannot_be_written_is_logged_and_the_run_still_ends()
    {
        _host.WriteFails = true;
        _host.Files["default"] = Layout;
        _run.Tick();
        Assert.Contains(_host.Logs, l => l.Contains("could not write"));
        _run.Tick();
        Assert.Equal(1, _host.MarkerWrites);
    }

    [Fact]
    public void Another_profile_is_a_new_run()
    {
        _host.Files["default"] = Layout;
        _run.Tick();
        Assert.Equal(1, _host.MarkerWrites);
        _host.Profile = "profile-b";
        _host.Marker = false;
        _host.HasPartsOrBars = false;
        _run.Tick();
        Assert.Equal(2, _host.MarkerWrites);
        Assert.Equal("profile-b", _run.DoneFor);
    }

    [Fact]
    public void Active_game_part_or_bar_draft_defers_import_until_apply_or_cancel()
    {
        _host.Files["default"] = Layout;
        _host.HasPartsOrBarsDraft = true;
        _run.Tick();
        Assert.Null(_host.PartsApplied);
        Assert.Equal(0, _host.MarkerWrites);
        Assert.Null(_run.DoneFor);

        // User applies their own edits: import stops with existing-layout.
        _host.HasPartsOrBarsDraft = false;
        _host.HasPartsOrBars = true;
        _run.Tick();
        Assert.Null(_host.PartsApplied);
        Assert.Equal("existing-layout", Marker().GetProperty("result").GetString());
    }

    [Fact]
    public void When_every_stack_is_omitted_and_no_parts_or_bars_exist_marker_reports_nothing_and_accurate_log()
    {
        _host.Files["default"] = """{"format":1,"elements":{"lines:top_right":{"scale":0.8},"lines:bottom_left":{"hidden":true}}}""";
        _host.KnownBoxes.Add(HudAnchor.TopRight);
        _host.OverriddenBoxes.Add(HudAnchor.TopRight);
        _run.Tick();
        Assert.Empty(_host.StacksApplied);
        var marker = Marker();
        Assert.Equal("nothing", marker.GetProperty("result").GetString());
        Assert.Empty(marker.GetProperty("lineBoxes").EnumerateArray());
        Assert.Equal(["TopRight", "BottomLeft"], marker.GetProperty("lineBoxesLeftOut").EnumerateArray().Select(e => e.GetString()).ToArray());
        Assert.Contains(marker.GetProperty("notes").EnumerateArray().Select(e => e.GetString()), n => n!.Contains("TopRight") && n.Contains("saved layout"));
        var log = Assert.Single(_host.Logs);
        Assert.Contains("2 left out: 1 not drawn yet, 1 already customised or being arranged", log);
    }
}

[Collection(UiSerial.Name)]
public sealed class LiveHostTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("emf-hud-import-").FullName;
    private readonly string _config;
    private readonly string _previous = KilnPaths.Config;
    private readonly EmfHudImportRun.LiveHost _host = new();

    public LiveHostTests()
    {
        _config = Path.Combine(_root, "config");
        Directory.CreateDirectory(_config);
        KilnPaths.Config = _config;
        EmfHudImportRun.LiveHost.GameDir = () => Path.Combine(_root, "game");
        Directory.CreateDirectory(Path.Combine(_root, "game", "emf", "hud"));
        HudLayouts.ResetForTests();
        HudLayouts.Debounce = TimeSpan.FromHours(1);
    }

    public void Dispose()
    {
        HudLayouts.ResetForTests();
        KilnPaths.Config = _previous == Path.Combine(KilnPaths.Root, "config") ? null! : _previous;
        EmfHudImportRun.LiveHost.GameDir = static () => KilnPaths.Server;
        Directory.Delete(_root, true);
    }

    [Fact]
    public void The_marker_is_a_file_under_emf_in_the_profiles_config_folder()
    {
        Assert.False(_host.MarkerExists(_config));
        Assert.True(_host.WriteMarker(_config, "{\"format\":1}\n"));
        Assert.True(_host.MarkerExists(_config));
        Assert.True(File.Exists(Path.Combine(_config, "emf", "hud-import.json")));
        Assert.Empty(Directory.GetFiles(Path.Combine(_config, "emf"), "*.tmp"));
        Assert.False(_host.WriteMarker(Path.Combine(_root, "other-profile"), "{\"format\":1}\n"));
    }

    [Fact]
    public void EMFs_ini_and_layout_files_are_read_in_any_encoding_and_never_changed()
    {
        var emf = Path.Combine(_root, "game", "emf");
        File.WriteAllText(Path.Combine(emf, "emf_core.ini"), "[hud_editor]\r\nactive_layout=Night\r\n", System.Text.Encoding.Unicode);  // UTF-16 with its mark
        File.WriteAllText(Path.Combine(emf, "hud", "night.json"), "{\"format\":1}", new System.Text.UTF8Encoding(true));
        Assert.Equal("Night", _host.ActiveLayoutName());
        var text = _host.ReadLayout("night", out var path);
        Assert.Equal("{\"format\":1}", text);
        Assert.EndsWith("night.json", path);
        Assert.Null(_host.ReadLayout("missing", out _));
        File.WriteAllBytes(Path.Combine(emf, "hud", "big.json"), new byte[EmfHudImport.MaxBytes + 1]);
        Assert.Null(_host.ReadLayout("big", out _));
        Assert.Equal("{\"format\":1}", File.ReadAllText(Path.Combine(emf, "hud", "night.json")).TrimStart('\uFEFF'));
    }

    [Fact]
    public void An_unreadable_layout_file_of_the_profile_is_read_only_and_a_missing_one_is_not()
    {
        _host.LoadProfile();
        Assert.False(_host.LayoutReadOnly);
        Assert.False(_host.HasPartsOrBars);
        HudLayouts.ResetForTests();
        File.WriteAllText(Path.Combine(_config, HudLayouts.FileName), "{ not json");
        _host.LoadProfile();
        Assert.True(_host.LayoutReadOnly);
    }

    [Fact]
    public void Parts_and_bars_go_through_the_layout_store_and_count_as_the_profiles_own_layout()
    {
        _host.LoadProfile();
        Assert.Equal(HudLayouts.ImportWriteResult.Written,
            _host.ApplyParts(_config, new Dictionary<HudPanelKey, HudPanelLayout> { [new("@kiln", "game-vitals")] = new(HudAnchor.TopLeft, 10, 20, 1.5f) },
                BarsLayout.None));
        Assert.True(_host.HasPartsOrBars);
        Assert.Equal(new HudPanelLayout(HudAnchor.TopLeft, 10, 20, 1.5f), HudLayouts.Read(new("@kiln", "game-vitals")));
        // Second apply sees existing game part and refuses at point of application.
        Assert.Equal(HudLayouts.ImportWriteResult.ExistingLayout,
            _host.ApplyParts(_config, new Dictionary<HudPanelKey, HudPanelLayout> { [new("@kiln", "game-vitals")] = new(HudAnchor.TopLeft, 99, 99, 1f) },
                BarsLayout.None));
        Assert.Equal(new HudPanelLayout(HudAnchor.TopLeft, 10, 20, 1.5f), HudLayouts.Read(new("@kiln", "game-vitals")));
        HudLayouts.ResetForTests();
        _host.LoadProfile();
        Assert.False(_host.HasPartsOrBars);
        Assert.Equal(HudLayouts.ImportWriteResult.Written,
            _host.ApplyParts(_config, new Dictionary<HudPanelKey, HudPanelLayout>(), BarsOps.SetStatusUp(BarsLayout.None, true)));
        Assert.True(_host.HasPartsOrBars);
        HudLayouts.Flush();
    }
}

[Collection(UiSerial.Name)]
public sealed class LineBoxOwnershipRegressionTests : IDisposable
{
    private readonly IKilnBackend _previousBackend = Backend.Current;
    private readonly bool _previousReady = UiEngine.HudReady;
    private readonly string _previousConfig = KilnPaths.Config;
    private readonly string _root = Directory.CreateTempSubdirectory("emf-hud-repro-").FullName;
    private readonly string _config;
    private readonly string _gameDir;
    private static ulong _frame = 91000;

    public LineBoxOwnershipRegressionTests()
    {
        _config = Path.Combine(_root, "profile-a");
        _gameDir = Path.Combine(_root, "game");
        Directory.CreateDirectory(_config);
        Directory.CreateDirectory(Path.Combine(_gameDir, "emf", "hud"));
        FakeUiTable.Install();
        Backend.Current = new FakeUiTable.Backend();
        UiNative.ResetForTests();
        UiEngine.HudReady = true;
        KilnPaths.Config = _config;
        EmfHudImportRun.LiveHost.GameDir = () => _gameDir;
        HudLayouts.ResetForTests();
        HudLayouts.Debounce = TimeSpan.FromHours(1);
        HudPanels.ResetGameParts();
        HudPanels.SyncLines([]);
        EmfHudImportRun.ResetForTests();
    }

    public void Dispose()
    {
        HudPanels.SyncLines([]);
        HudPanels.ResetGameParts();
        HudLayouts.ResetForTests();
        EmfHudImportRun.ResetForTests();
        EmfHudImportRun.LiveHost.GameDir = static () => KilnPaths.Server;
        KilnPaths.Config = _previousConfig == Path.Combine(KilnPaths.Root, "config") ? null! : _previousConfig;
        UiEngine.HudReady = _previousReady;
        Backend.Current = _previousBackend;
        UiNative.ResetForTests();
        FakeUiTable.Free();
        Directory.Delete(_root, true);
    }

    private static void DrawLineBoxes(params HudAnchor[] anchors)
    {
        var lines = anchors.Select((a, i) => new HudLine("l" + i, a, null)).ToArray();
        HudPanels.SyncLines(lines);
        HudPanels.Plan(new UiViewport(1920, 1080, 1), ++_frame, false);
        foreach (var a in anchors)
        {
            var rect = a switch
            {
                HudAnchor.TopRight => new UiRect(1740, 80, 150, 40),
                HudAnchor.BottomRight => new UiRect(1740, 960, 150, 40),
                _ => new UiRect(30, 960, 150, 40),
            };
            HudPanels.LineDrawn(a, new HudBox(rect, rect, 1f, 1f));
        }
    }

    [Fact]
    public void Profile_with_only_saved_moved_or_hidden_line_box_preserves_its_entire_layout_on_import()
    {
        var movedKey = new HudPanelKey("@kiln", "hud-lines-TopRight");
        var hiddenKey = new HudPanelKey("@kiln", "hud-lines-BottomLeft");
        var movedSaved = new HudPanelLayout(HudAnchor.TopLeft, 320, 140, 1.35f, false);
        var hiddenSaved = new HudPanelLayout(HudAnchor.BottomLeft, 48, -90, 1.1f, true);
        HudLayouts.Load();
        HudLayouts.Write(new Dictionary<HudPanelKey, HudPanelLayout?>
        {
            [movedKey] = movedSaved,
            [hiddenKey] = hiddenSaved,
        });
        HudLayouts.Flush();

        // Reload fresh as on restart: only hud-lines-* exist (no game parts, no bars, no marker).
        HudLayouts.ResetForTests();
        HudLayouts.Debounce = TimeSpan.FromHours(1);
        HudLayouts.Load();
        Assert.False(new EmfHudImportRun.LiveHost().HasPartsOrBars);
        Assert.False(File.Exists(Path.Combine(_config, "emf", EmfHudImportRun.MarkerName)));

        // TopRight (moved), BottomLeft (hidden), and BottomRight (untouched positive control) are all live before import.
        DrawLineBoxes(HudAnchor.TopRight, HudAnchor.BottomLeft, HudAnchor.BottomRight);
        HudPanels.SyncGameParts([], 1920, 1080, true, measured: true);

        File.WriteAllText(Path.Combine(_gameDir, "emf", "hud", "default.json"), """
            {"format":1,"elements":{
                "lines:top_right":{"x":-5,"y":5,"scale":0.75,"hidden":true},
                "lines:bottom_left":{"scale":1.5,"hidden":false},
                "lines:bottom_right":{"scale":1.25,"hidden":true}
            }}
            """);

        EmfHudImportRun.Live.Tick();

        // Existing saved line box overrides must be preserved completely (position, anchor, scale, hidden).
        Assert.Equal(movedSaved, HudLayouts.Read(movedKey));
        Assert.Equal(hiddenSaved, HudLayouts.Read(hiddenKey));
        Assert.Equal(movedSaved, HudPanels.LineLayout(HudAnchor.TopRight));
        Assert.Equal(hiddenSaved, HudPanels.LineLayout(HudAnchor.BottomLeft));

        // Positive control: untouched measured BottomRight receives the non-default scale & hidden at Kiln's default offsets.
        var brOptions = Assert.IsType<HudPanelOptions>(HudPanels.LineBoxOptions(HudAnchor.BottomRight));
        Assert.Equal(new HudPanelLayout(HudAnchor.BottomRight, brOptions.OffsetX, brOptions.OffsetY, 1.25f, true),
            HudLayouts.Read(new HudPanelKey("@kiln", "hud-lines-BottomRight")));

        // Marker accurately records applied vs kept line boxes and why.
        var markerPath = Path.Combine(_config, "emf", EmfHudImportRun.MarkerName);
        using var markerDoc = JsonDocument.Parse(File.ReadAllText(markerPath));
        var root = markerDoc.RootElement;
        Assert.Equal("imported", root.GetProperty("result").GetString());
        Assert.Equal(["BottomRight"], root.GetProperty("lineBoxes").EnumerateArray().Select(e => e.GetString()).ToArray());
        Assert.Equal(["TopRight", "BottomLeft"], root.GetProperty("lineBoxesLeftOut").EnumerateArray().Select(e => e.GetString()).ToArray());
        var notes = root.GetProperty("notes").EnumerateArray().Select(e => e.GetString()!).ToArray();
        Assert.Contains(notes, n => n.Contains("TopRight") && n.Contains("saved layout"));
        Assert.Contains(notes, n => n.Contains("BottomLeft") && n.Contains("saved layout"));
    }

    [Fact]
    public void Active_arrangement_draft_on_a_live_line_box_is_preserved_on_import()
    {
        var key = new HudPanelKey("@kiln", "hud-lines-TopRight");
        HudLayouts.Load();
        DrawLineBoxes(HudAnchor.TopRight);
        HudPanels.SyncGameParts([], 1920, 1080, true, measured: true);

        using var lease = Assert.IsType<HudArrangement>(HudPanels.BeginForKiln());
        var snap = Assert.Single(Hud.Panels, p => p.LineGroup == HudAnchor.TopRight);
        var draft = new HudPanelLayout(HudAnchor.TopLeft, 250, 90, 1.4f, false);
        Assert.True(lease.SetLayout(snap, draft));

        File.WriteAllText(Path.Combine(_gameDir, "emf", "hud", "default.json"), """
            {"format":1,"elements":{"lines:top_right":{"scale":0.7,"hidden":true}}}
            """);

        EmfHudImportRun.Live.Tick();

        // Draft stays active and no EMF override was written underneath it.
        Assert.Equal(draft, HudPanels.LineLayout(HudAnchor.TopRight));
        Assert.Null(HudLayouts.Read(key));
        using (var markerDoc = JsonDocument.Parse(File.ReadAllText(Path.Combine(_config, "emf", EmfHudImportRun.MarkerName))))
        {
            var root = markerDoc.RootElement;
            Assert.Equal("nothing", root.GetProperty("result").GetString());
            Assert.Empty(root.GetProperty("lineBoxes").EnumerateArray());
            Assert.Equal(["TopRight"], root.GetProperty("lineBoxesLeftOut").EnumerateArray().Select(e => e.GetString()).ToArray());
            Assert.Contains(root.GetProperty("notes").EnumerateArray().Select(e => e.GetString()!),
                n => n.Contains("TopRight") && n.Contains("arrangement draft"));
        }
        var backend = (FakeUiTable.Backend)Backend.Current;
        lock (backend.Logs)
        {
            var log = Assert.Single(backend.Logs, l => l.Contains("read once into this profile"));
            Assert.DoesNotContain("not drawn yet", log);
            Assert.Contains("already customised or being arranged", log);
        }
        // Canceling restores the untouched default, never the EMF look.
        Assert.True(lease.Cancel());
        Assert.Null(HudPanels.LineLayout(HudAnchor.TopRight));
        Assert.Null(HudLayouts.Read(key));
    }

    [Fact]
    public void Absent_line_box_at_import_stays_untouched_when_it_appears_later()
    {
        var key = new HudPanelKey("@kiln", "hud-lines-BottomLeft");
        HudLayouts.Load();
        DrawLineBoxes(HudAnchor.TopRight);  // BottomLeft is NOT live yet
        HudPanels.SyncGameParts([], 1920, 1080, true, measured: true);

        const string emfJson = """
            {"format":1,"elements":{
                "lines:top_right":{"scale":0.8,"hidden":false},
                "lines:bottom_left":{"scale":1.5,"hidden":true}
            }}
            """;
        var layoutPath = Path.Combine(_gameDir, "emf", "hud", "default.json");
        File.WriteAllText(layoutPath, emfJson);

        EmfHudImportRun.Live.Tick();

        Assert.NotNull(HudLayouts.Read(new HudPanelKey("@kiln", "hud-lines-TopRight")));
        Assert.Null(HudLayouts.Read(key));

        // BottomLeft appears later (one pass only: it must stay untouched across ticks and restart).
        DrawLineBoxes(HudAnchor.TopRight, HudAnchor.BottomLeft);
        EmfHudImportRun.Live.Tick();
        EmfHudImportRun.ResetForTests();
        EmfHudImportRun.Live.Tick();

        Assert.Null(HudLayouts.Read(key));
        Assert.Null(HudPanels.LineLayout(HudAnchor.BottomLeft));
        // EMF file on disk was never modified.
        Assert.Equal(emfJson, File.ReadAllText(layoutPath));
    }

    [Fact]
    public void User_edit_while_waiting_for_measurement_is_preserved_and_never_overwritten()
    {
        var key = new HudPanelKey("@kiln", "hud-lines-TopRight");
        HudLayouts.Load();
        DrawLineBoxes(HudAnchor.TopRight);
        File.WriteAllText(Path.Combine(_gameDir, "emf", "hud", "default.json"), """
            {"format":1,"elements":{
                "playerStatusParent":{"x":5,"y":0},
                "lines:top_right":{"scale":0.7,"hidden":true}
            }}
            """);

        // Tick 1: waiting for UI space measurement.
        Assert.Null(HudPanels.MeasuredGameWidth());
        EmfHudImportRun.Live.Tick();
        Assert.False(File.Exists(Path.Combine(_config, "emf", EmfHudImportRun.MarkerName)));

        // While waiting, the user moves and saves TopRight via the HUD editor.
        var userSaved = new HudPanelLayout(HudAnchor.TopLeft, 410, 120, 1.2f, false);
        using (var lease = Assert.IsType<HudArrangement>(HudPanels.BeginForKiln()))
        {
            var snap = Assert.Single(Hud.Panels, p => p.LineGroup == HudAnchor.TopRight);
            Assert.True(lease.SetLayout(snap, userSaved));
            Assert.True(lease.Apply());
        }

        // Measurement arrives on Tick 2: game part imports, user's line box override is preserved.
        HudPanels.SyncGameParts([], 1920, 1080, true, measured: true);
        EmfHudImportRun.Live.Tick();

        Assert.Equal(new HudPanelLayout(HudAnchor.TopLeft, 96, 0), HudLayouts.Read(new HudPanelKey("@kiln", "game-vitals")));
        Assert.Equal(userSaved, HudLayouts.Read(key));
        Assert.Equal(userSaved, HudPanels.LineLayout(HudAnchor.TopRight));
    }

    [Fact]
    public void Profile_switch_while_waiting_for_measurement_preserves_both_profiles_and_checks_ownership_at_apply()
    {
        var profileB = Path.Combine(_root, "profile-b");
        Directory.CreateDirectory(profileB);
        var key = new HudPanelKey("@kiln", "hud-lines-TopRight");
        var profileBSaved = new HudPanelLayout(HudAnchor.BottomRight, -120, -80, 1.3f, true);

        // Pre-populate Profile B with ONLY a saved hud-lines-TopRight override.
        KilnPaths.Config = profileB;
        HudLayouts.Load();
        HudLayouts.Write(new Dictionary<HudPanelKey, HudPanelLayout?> { [key] = profileBSaved });
        HudLayouts.Flush();

        // Start on Profile A (empty), draw TopRight, wait for measurement.
        KilnPaths.Config = _config;
        HudLayouts.ResetForTests();
        HudLayouts.Debounce = TimeSpan.FromHours(1);
        HudLayouts.Load();
        DrawLineBoxes(HudAnchor.TopRight);

        File.WriteAllText(Path.Combine(_gameDir, "emf", "hud", "default.json"), """
            {"format":1,"elements":{
                "playerStatusParent":{"x":10,"y":0},
                "lines:top_right":{"scale":0.75,"hidden":false}
            }}
            """);

        EmfHudImportRun.Live.Tick();
        Assert.False(File.Exists(Path.Combine(_config, "emf", EmfHudImportRun.MarkerName)));

        // Switch to Profile B while waiting for measurement (resets game parts measurement per 55ef75d84).
        KilnPaths.Config = profileB;
        HudPanels.ResetGameParts();
        EmfHudImportRun.Live.Tick();  // still waits for Profile B's own measurement
        Assert.False(File.Exists(Path.Combine(profileB, "emf", EmfHudImportRun.MarkerName)));

        // Measurement arrives on Profile B: Profile B imports vitals, preserves its own hud-lines-TopRight, and leaves Profile A untouched.
        HudPanels.SyncGameParts([], 2520, 1080, true, measured: true);
        EmfHudImportRun.Live.Tick();

        Assert.Equal(new HudPanelLayout(HudAnchor.TopLeft, 252, 0), HudLayouts.Read(new HudPanelKey("@kiln", "game-vitals")));
        Assert.Equal(profileBSaved, HudLayouts.Read(key));
        Assert.True(File.Exists(Path.Combine(profileB, "emf", EmfHudImportRun.MarkerName)));
        Assert.False(File.Exists(Path.Combine(_config, "emf", EmfHudImportRun.MarkerName)));

        // Direct point-of-application ownership check: stale expectedProfile is refused by both ApplyParts and TrySaveLineBoxLook.
        var host = new EmfHudImportRun.LiveHost();
        Assert.Equal(HudLayouts.ImportWriteResult.Aborted,
            host.ApplyParts(_config, new Dictionary<HudPanelKey, HudPanelLayout> { [new("@kiln", "game-boss")] = new(HudAnchor.TopLeft, 1, 1) }, BarsLayout.None));
        Assert.Equal(HudPanels.LineBoxLookResult.Unavailable,
            host.ApplyStack(_config, HudAnchor.TopRight, 0.6f, false));
        Assert.Null(HudLayouts.Read(new HudPanelKey("@kiln", "game-boss")));
        Assert.Equal(profileBSaved, HudLayouts.Read(key));
    }
}
