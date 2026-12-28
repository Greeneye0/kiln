// SPDX-License-Identifier: MIT
// A mod's settings in the player's language (SettingsWords.cs): names, descriptions, options and captions from the mod's
// locales/<language>.json, in the language of Kiln's menu, in English while the overlay cannot draw it, and the page's own
// words (the key, the [Comment]) where no file has a text. The config file stays as without them. No game.
using Kiln.FakeUi;
using Xunit;


namespace Kiln.SettingsWordsTests;

public enum Pickup { TakeAll, LeaveRest, Never }
public enum Offering { [ItemIcon("Material_T1_Flame_Essence_Spark")] Spark, [ItemIcon("Material_T1_Resin")] Resin }

public sealed class LootSettings
{
    [Comment("Picks up what lies near you.")] public bool Enabled { get; set; } = true;
    [Range(1, 50, 1, Unit = "m")] public int Radius { get; set; } = 15;
    public Pickup Mode { get; set; } = Pickup.TakeAll;
    public Offering Offering { get; set; } = Offering.Spark;
    [Comment("Limits for each item.")] public LimitSettings Limits { get; set; } = new();
}

public sealed class LimitSettings
{
    [Comment("How many of each item you keep.")] public string YourLimit { get; set; } = "1000";
    public CurrencySettings Currency { get; set; } = new();
}

public sealed class CurrencySettings
{
    public bool Runes { get; set; } = true;
}

public sealed class ShopSettings
{
    public SignSettings Sign { get; set; } = new();
}

public sealed class SignSettings
{
    public string Name { get; set; } = "Ada's";
}

public sealed class RuleSettings
{
    [Comment("Players may use it here.")] public bool Enabled { get; set; } = true;
    [Range(1, 50)] public int Radius { get; set; } = 50;
}

public sealed class SpecialKeySettings
{
    [ConfigKey("Max Radius"), Comment("Outer reach.")]
    public int MaxRadius { get; set; } = 10;

    [ConfigKey("sub.dot")]
    public bool SubDot { get; set; } = true;

    [Personal("your comfort", ServerReads = true), Comment("How strongly it shakes.")]
    public int Shake { get; set; } = 5;
}

public sealed class WorldRuleSettings
{
    [Comment("Keep fires lit in this world.")] public bool EternalFire { get; set; } = true;
}

public sealed class StarTint
{
    public int Tint { get; set; }
    public bool Enabled { get; set; }
}

public sealed class StarFountain
{
    public bool Enabled { get; set; } = true;
    public StarMood Mode { get; set; }
    public StarTint Colour { get; set; } = new();
}

public enum StarMood { Calm, Wild }

public sealed class StarSettings
{
    public bool Enabled { get; set; }
    public StarFountain Red { get; set; } = new();
    public StarFountain Blue { get; set; } = new();
}

[Collection(UiSerial.Name)]
public sealed class SettingsWordsTests : IDisposable
{
    private const string Mod = "loot-rules";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "kiln-settings-words-" + Guid.NewGuid().ToString("N"));
    private readonly string _previousRoot = KilnPaths.Root;
    private readonly IKilnBackend _previous = Backend.Current;
    private readonly FakeUiTable.Backend _backend = new();
    private readonly Func<string, ItemId?> _lookup = SettingItems.Lookup;
    private readonly Func<ItemId, string?> _name = SettingItems.NameOf;
    private readonly ModContext _mod;

    public SettingsWordsTests()
    {
        FakeUiTable.Install();
        Backend.Current = _backend;
        UiNative.ResetForTests();
        Directory.CreateDirectory(Path.Combine(_root, "config"));
        Directory.CreateDirectory(Path.Combine(_root, "locales"));
        KilnPaths.Root = _root;
        KilnPaths.Config = null!;
        KilnText.ResetForTests();
        Config.Reset();
        ConfigScreens.ResetForTests();
        SettingsOwners.ResetForTests();
        SettingItems.Reset();
        SettingItems.Lookup = text => new ItemId(text == "Material_T1_Resin" ? 2u : 1u);
        SettingItems.NameOf = id => id.Value == 2 ? "Harz" : "Funke";
        _mod = HostAccess.CreateContext(new ModInfo(Mod, "Loot Rules", "1.0.0", _root), 0, _root);
    }

    public void Dispose()
    {
        SettingItems.Lookup = _lookup;
        SettingItems.NameOf = _name;
        SettingItems.Reset();
        ConfigScreens.ResetForTests();
        SettingsOwners.ResetForTests();
        _mod.Retire();
        Config.Reset();
        GameLanguageSource.ResetForTests();
        KilnText.ResetForTests();
        KilnPaths.Root = _previousRoot;
        KilnPaths.Config = null!;
        Backend.Current = _previous;
        UiNative.ResetForTests();
        FakeUiTable.Free();
        try { Directory.Delete(_root, true); }
        catch (IOException) { }
    }

    private void Locale(string file, string json) => File.WriteAllText(Path.Combine(_root, "locales", file), json);

    private ConfigFile Register<T>(ConfigKind kind = ConfigKind.Client, string? name = null, ModContext? owner = null) where T : class, new()
    {
        var previous = HostAccess.Current;
        HostAccess.Current = owner ?? _mod;
        try { return Config.Register<T>(kind, name); }
        finally { HostAccess.Current = previous; }
    }

    private ConfigFile RegisterWorld<T>(string? name = null) where T : class, new()
    {
        var previous = HostAccess.Current;
        HostAccess.Current = _mod;
        try { return Config.RegisterWorld<T>(name); }
        finally { HostAccess.Current = previous; }
    }

    private static SettingsOwner Owner() => SettingsOwners.Source(Mod)!.Owner();

    private static SettingField Field(string path) => Owner().Fields.Single(f => f.Key.EndsWith("/" + path, StringComparison.Ordinal));

    private const string German = """
        {
          "config": {
            "enabled": { "name": "Automatisch aufheben", "description": "Hebt auf, was in deiner Nähe liegt." },
            "mode": { "name": "Verhalten", "options": { "TakeAll": "Alles nehmen", "LeaveRest": "Rest liegen lassen" } },
            "offering": { "name": "Opfergabe", "options": { "Spark": "wird nicht gebraucht" } },
            "limits": {
              "name": "Grenzen", "description": "Grenzen pro Gegenstand.",
              "yourLimit": { "name": "Deine Grenze", "description": "So viele von jedem Gegenstand {{höchstens}} behältst du." },
              "currency": { "name": "Währung", "runes": { "name": "Runen" } }
            }
          }
        }
        """;

    [Fact]
    public void Settings_texts_bound_layout_work_and_remove_direction_overrides_without_changing_mod_text()
    {
        var longText = new string('界', 10000);
        Locale("en.json", "{\"config.enabled.name\":\"Valid\",\"config.enabled.description\":\"Short\"}");
        Locale("de.json", System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["config.enabled.name"] = longText, ["config.enabled.description"] = longText,
            ["config.radius.name"] = "前\u202e後\u2069\u2028値\u2029{{0}}",
            ["config.missing\n\u202eother.name"] = "unused",
        }));
        Register<LootSettings>();
        KilnText.Configure("de");
        var owner = Owner();
        var enabled = owner.Fields.Single(f => f.Key.EndsWith("/enabled", StringComparison.Ordinal));
        Assert.Equal("Valid", enabled.Label);
        Assert.Equal("Short", enabled.Description);
        Assert.Equal("前後 値 {0}", owner.Fields.Single(f => f.Key.EndsWith("/radius", StringComparison.Ordinal)).Label);
        Assert.Equal(longText, _mod.Locale.GetIn("de", "config.enabled.name"));
        Assert.Contains(_backend.Logs, l => l.Contains("config.missing other.name", StringComparison.Ordinal));
    }

    [Fact]
    public void Names_descriptions_options_and_captions_are_the_mods_in_the_menus_language()
    {
        Locale("de.json", German);
        Register<LootSettings>();
        KilnText.Configure("de");

        var enabled = Field("enabled");
        Assert.Equal(("Automatisch aufheben", "Hebt auf, was in deiner Nähe liegt."), (enabled.Label, enabled.Description));
        var mode = Field("mode");
        Assert.Equal("Verhalten", mode.Label);
        Assert.Equal(["Alles nehmen", "Rest liegen lassen", "Never"], mode.Choices.Select(c => c.Label));  // no text: its name in words
        Assert.Equal(["TakeAll", "LeaveRest", "Never"], mode.Choices.Select(c => c.Value));                // the value stays the option's name
        Assert.Equal("Alles nehmen", SettingsText.Value(mode, "TakeAll"));
        var limit = Field("limits.yourLimit");
        Assert.Equal("Grenzen pro Gegenstand.", limit.SectionDescription);
        Assert.Equal(("Deine Grenze", "Grenzen"), (limit.Label, limit.Section));
        Assert.Equal("So viele von jedem Gegenstand {höchstens} behältst du.", limit.Description);          // braces as in Mod.Text
        Assert.Equal("Grenzen · Währung", Field("limits.currency.runes").Section);
    }

    [Fact]
    public void An_option_shown_as_an_item_keeps_the_items_name()
    {
        Locale("de.json", German);
        Register<LootSettings>();
        KilnText.Configure("de");
        Assert.Equal(["Funke", "Harz"], Field("offering").Choices.Select(c => c.Label));
    }

    [Fact]
    public void Without_a_text_the_page_says_what_it_did_before()
    {
        Locale("de.json", German);
        Register<LootSettings>();
        KilnText.Configure("fr");  // neither fr.json nor en.json
        Assert.Equal(("Enabled", "Picks up what lies near you."), (Field("enabled").Label, Field("enabled").Description));
        Assert.Equal(["Take all", "Leave rest", "Never"], Field("mode").Choices.Select(c => c.Label));
        Assert.Equal("Limits for each item.", Field("limits.yourLimit").SectionDescription);
        Assert.Equal("Limits · Currency", Field("limits.currency.runes").Section);
        KilnText.Configure("de");
        Assert.Equal(("Radius", null), (Field("radius").Label, Field("radius").Description));  // German has none for this one
    }

    [Fact]
    public void A_text_the_language_lacks_or_leaves_blank_is_english_then_the_codes()
    {
        Locale("en.json", """{ "config": { "enabled": { "name": "Pick up for me" }, "radius": { "name": "Reach" } } }""");
        Locale("de.json", """{ "config": { "enabled": { "name": " ", "description": "" }, "radius": { "name": "Reichweite" } } }""");
        Register<LootSettings>();
        KilnText.Configure("de");
        Assert.Equal(("Pick up for me", "Picks up what lies near you."), (Field("enabled").Label, Field("enabled").Description));
        Assert.Equal("Reichweite", Field("radius").Label);
        KilnText.Configure("en");
        Assert.Equal("Reach", Field("radius").Label);  // English names of its own work the same way
    }

    [Fact]
    public void They_follow_kilns_menu_not_the_game_and_are_english_while_the_menu_cannot_draw_the_script()
    {
        Locale("en.json", """{ "config": { "enabled": { "name": "Pick up for me" } } }""");
        Locale("de.json", German);
        Locale("ja.json", """{ "config": { "enabled": { "name": "自動で拾う" } } }""");
        Register<LootSettings>();
        GameLanguageSource.Override = () => "de-de";
        KilnText.Configure("ja");
        Assert.Equal("自動で拾う", Field("enabled").Label);
        KilnText.Glyphs(false);
        try { Assert.Equal("Pick up for me", Field("enabled").Label); }
        finally { KilnText.Glyphs(true); }
        Assert.Equal("自動で拾う", Field("enabled").Label);
    }

    [Fact]
    public void Two_configs_share_a_path_and_may_have_words_and_a_caption_of_their_own()
    {
        Locale("en.json", """{ "config": { "server/enabled": { "name": "Allowed on this server" } } }""");
        Locale("de.json", """
            { "config": {
                "client/name": "Für dich", "server/name": "Für alle",
                "enabled": { "name": "Eingeschaltet" }, "radius": { "name": "Reichweite" },
                "server/radius": { "name": "Größte Reichweite", "description": "Weiter kommt hier niemand." }
            } }
            """);
        var client = Register<LootSettings>();
        var server = Register<RuleSettings>(ConfigKind.Server);
        KilnText.Configure("de");
        var fields = Owner().Fields;
        SettingField Of(ConfigFile f, string path) => fields.Single(x => x.Key == f.Id + "/" + path);
        Assert.Equal(("Reichweite", "Für dich"), (Of(client, "radius").Label, Of(client, "radius").Section));
        Assert.Equal(("Größte Reichweite", "Für alle"), (Of(server, "radius").Label, Of(server, "radius").Section));
        Assert.Equal("Weiter kommt hier niemand.", Of(server, "radius").Description);
        // a German text for the path in any config, before the English one for this config
        Assert.Equal("Eingeschaltet", Of(server, "enabled").Label);
        KilnText.Configure("en");
        fields = Owner().Fields;
        Assert.Equal(("Allowed on this server", "Server"), (Of(server, "enabled").Label, Of(server, "enabled").Section));
        Assert.Equal("Enabled", Of(client, "enabled").Label);
    }

    [Fact]
    public void A_setting_called_name_in_a_section_with_a_caption_has_its_keys_with_dots()
    {
        Locale("de.json", """{ "config": { "sign": { "name": "Schild" }, "sign.name.name": "Name des Ladens" } }""");
        Register<ShopSettings>();
        KilnText.Configure("de");
        Assert.Equal(("Name des Ladens", "Schild"), (Field("sign.name").Label, Field("sign.name").Section));
    }

    [Fact]
    public void The_search_finds_a_setting_by_its_translated_words_and_still_by_its_key()
    {
        Locale("de.json", German);
        Register<LootSettings>();
        KilnText.Configure("de");
        var owner = Owner();
        Assert.Equal(["Verhalten"], SettingsDirectory.FoundBy(owner, "verhalt"));
        Assert.Equal(["Deine Grenze", "Runen"], SettingsDirectory.FoundBy(owner, "grenzen"));       // the group's caption
        Assert.Equal(["Deine Grenze (limits.yourLimit)"], SettingsDirectory.FoundBy(owner, "yourLimit"));
    }

    [Fact]
    public void The_file_and_the_offline_snapshot_are_the_same_in_every_language()
    {
        Locale("de.json", German);
        KilnText.Configure("de");
        var file = Register<LootSettings>();
        Assert.Equal("Automatisch aufheben", Field("enabled").Label);
        ConfigScreens.SetLive(file, "mode", "Never");
        file.Set("limits.yourLimit", "250");
        var text = File.ReadAllText(file.FilePath);
        Assert.Contains("Picks up what lies near you.", text, StringComparison.Ordinal);
        Assert.Contains("\"yourLimit\": \"250\"", text, StringComparison.Ordinal);
        foreach (var german in new[] { "Hebt auf", "Automatisch", "Alles nehmen", "Grenze" })
            Assert.DoesNotContain(german, text, StringComparison.Ordinal);
        foreach (var schema in Directory.EnumerateFiles(Path.Combine(_root, "config"), "*.json", SearchOption.AllDirectories))
            Assert.DoesNotContain("Automatisch", File.ReadAllText(schema), StringComparison.Ordinal);
    }

    [Fact]
    public void Locale_files_read_again_show_at_the_next_reading_of_the_form()
    {
        Locale("de.json", """{ "greeting": "Hallo" }""");  // a mod with texts, none for its settings
        Register<LootSettings>();
        KilnText.Configure("de");
        Assert.Equal("Enabled", Field("enabled").Label);
        Locale("de.json", German);
        _mod.Locale.Reload();
        Assert.Equal("Automatisch aufheben", Field("enabled").Label);
    }

    [Fact]
    public void Open_form_and_directory_refresh_immediately_on_language_glyph_and_locale_reload()
    {
        Locale("en.json", """{ "config": { "enabled": { "name": "Pick up for me" } } }""");
        Locale("de.json", German);
        Locale("ja.json", """{ "config": { "enabled": { "name": "自動で拾う" } } }""");
        Register<LootSettings>();
        var page = new PageSettings();
        var src = SettingsOwners.Source(Mod)!;
        const double now = 1000;

        KilnText.Configure("en");
        Assert.Equal("Pick up for me", page.FormOwner(src, now).Fields.Single(f => f.Key.EndsWith("/enabled", StringComparison.Ordinal)).Label);
        Assert.Equal("Pick up for me", page.Owners(now).Single(o => o.Id == Mod).Fields.Single(f => f.Key.EndsWith("/enabled", StringComparison.Ordinal)).Label);

        // Switching menu language refreshes both the open form and directory at the same timestamp (< 250 ms)
        KilnText.Configure("de");
        Assert.Equal("Automatisch aufheben", page.FormOwner(src, now).Fields.Single(f => f.Key.EndsWith("/enabled", StringComparison.Ordinal)).Label);
        Assert.Equal("Automatisch aufheben", page.Owners(now).Single(o => o.Id == Mod).Fields.Single(f => f.Key.EndsWith("/enabled", StringComparison.Ordinal)).Label);

        // OverlayInEnglish (glyph gate) toggling refreshes immediately too
        KilnText.Configure("ja");
        Assert.Equal("自動で拾う", page.FormOwner(src, now).Fields.Single(f => f.Key.EndsWith("/enabled", StringComparison.Ordinal)).Label);
        KilnText.Glyphs(false);
        try
        {
            Assert.Equal("Pick up for me", page.FormOwner(src, now).Fields.Single(f => f.Key.EndsWith("/enabled", StringComparison.Ordinal)).Label);
            Assert.Equal("Pick up for me", page.Owners(now).Single(o => o.Id == Mod).Fields.Single(f => f.Key.EndsWith("/enabled", StringComparison.Ordinal)).Label);
        }
        finally { KilnText.Glyphs(true); }
        Assert.Equal("自動で拾う", page.FormOwner(src, now).Fields.Single(f => f.Key.EndsWith("/enabled", StringComparison.Ordinal)).Label);

        // Reloading the mod's locale files refreshes immediately too
        KilnText.Configure("de");
        Assert.Equal("Automatisch aufheben", page.FormOwner(src, now).Fields.Single(f => f.Key.EndsWith("/enabled", StringComparison.Ordinal)).Label);
        Locale("de.json", """{ "config": { "enabled": { "name": "Sofort einsammeln" } } }""");
        _mod.Locale.Reload();
        Assert.Equal("Sofort einsammeln", page.FormOwner(src, now).Fields.Single(f => f.Key.EndsWith("/enabled", StringComparison.Ordinal)).Label);
        Assert.Equal("Sofort einsammeln", page.Owners(now).Single(o => o.Id == Mod).Fields.Single(f => f.Key.EndsWith("/enabled", StringComparison.Ordinal)).Label);
    }

    [Fact]
    public void Open_form_refreshes_immediately_when_a_mod_reloads_and_a_retiring_mod_does_not_read_locales()
    {
        Locale("de.json", """{ "config": { "enabled": { "name": "Alt" } } }""");
        var first = Register<LootSettings>();
        KilnText.Configure("de");
        var page = new PageSettings();
        var src = SettingsOwners.Source(Mod)!;
        const double now = 1000;
        Assert.Equal("Alt", page.FormOwner(src, now).Fields.Single(f => f.Key.EndsWith("/enabled", StringComparison.Ordinal)).Label);

        // Mod unloads and reloads with updated locale texts at the same timestamp
        _mod.Retire();
        Assert.Equal("Enabled", SettingsWords.Of(first).Label("enabled"));  // retiring mod falls back to code words without reading
        Locale("de.json", """{ "config": { "enabled": { "name": "Neu" } } }""");
        var reloaded = HostAccess.CreateContext(new ModInfo(Mod, "Loot Rules", "1.0.1", _root), 1, _root);
        try
        {
            Register<LootSettings>(owner: reloaded);
            Assert.Equal("Neu", page.FormOwner(src, now).Fields.Single(f => f.Key.EndsWith("/enabled", StringComparison.Ordinal)).Label);
        }
        finally { reloaded.Retire(); }
    }

    [Fact]
    public void Control_characters_and_line_breaks_are_cleaned_in_single_line_texts_and_kept_in_descriptions()
    {
        Locale("en.json", """{ "config": { "radius": { "name": "Reach" } } }""");
        Locale("de.json", """
            { "config": {
                "client/name": "Für\ndich",
                "enabled": {
                  "name": "Auto\nPick\r\n\tUp\u0000 {0} 100% ##id",
                  "description": "Erste Zeile.\r\nZweite\u0000 Zeile {0} 100% ##id"
                },
                "radius": { "name": "\u0000" },
                "mode": { "options": { "TakeAll": "Alles\nnehmen" } },
                "limits": { "name": "Meine\r\nGrenzen" }
            } }
            """);
        Register<LootSettings>();
        Register<RuleSettings>(ConfigKind.Server);
        KilnText.Configure("de");

        var clientFields = Owner().Fields.Where(f => f.Key.StartsWith(Mod + "-client/", StringComparison.Ordinal)).ToList();
        var enabled = clientFields.Single(f => f.Key.EndsWith("/enabled", StringComparison.Ordinal));
        Assert.Equal("Auto Pick Up {0} 100% ##id", enabled.Label);
        Assert.Equal("Erste Zeile.\nZweite Zeile {0} 100% ##id", enabled.Description);
        Assert.Equal("Für dich", enabled.Section);
        Assert.Equal("Reach", clientFields.Single(f => f.Key.EndsWith("/radius", StringComparison.Ordinal)).Label);
        Assert.Equal("Alles nehmen", clientFields.Single(f => f.Key.EndsWith("/mode", StringComparison.Ordinal)).Choices[0].Label);
        Assert.Equal("Meine Grenzen", clientFields.Single(f => f.Key.EndsWith("/limits.yourLimit", StringComparison.Ordinal)).Section);
    }

    [Fact]
    public void Unmatched_config_key_logs_one_hint_to_the_mods_log_and_ignores_other_mod_texts()
    {
        Locale("de.json", """
            { "config": {
                "saved": "Gespeichert!",
                "enabled": { "name": "Aktiv" },
                "enabld": { "name": "Tippfehler" },
                "mode": { "options": { "TakeAl": "Tippfehler Option" } },
                "limits": { "description": "Was du behältst" },
                "radius": "Name vergessen"
            } }
            """);
        Register<LootSettings>();
        KilnText.Configure("de");

        _ = Owner();
        _ = Owner();  // reading again does not log a second time
        var hints = _backend.Logs.Where(l => l.Contains("match no setting", StringComparison.Ordinal)).ToList();
        Assert.Single(hints);
        Assert.StartsWith("Info:", hints[0], StringComparison.Ordinal);
        Assert.Contains("config.enabld.name", hints[0], StringComparison.Ordinal);
        Assert.Contains("config.mode.options.TakeAl", hints[0], StringComparison.Ordinal);
        Assert.Contains("config.radius", hints[0], StringComparison.Ordinal);
        Assert.DoesNotContain("config.saved", hints[0], StringComparison.Ordinal);
        Assert.DoesNotContain("config.enabled.name", hints[0], StringComparison.Ordinal);
        Assert.DoesNotContain("config.limits", hints[0], StringComparison.Ordinal);  // the launcher shows a section's description

        // Reloading with valid keys logs no new hint
        Locale("de.json", German);
        _mod.Locale.Reload();
        _ = Owner();
        Assert.Single(_backend.Logs, l => l.Contains("match no setting", StringComparison.Ordinal));
    }

    [Fact]
    public void Broken_locale_files_and_non_text_values_fall_back_with_a_warning()
    {
        Locale("en.json", """
            { "config": {
                "enabled": { "name": 42, "description": ["not", "a", "text"] },
                "radius": { "name": null }
            } }
            """);
        Locale("de.json", "{ broken json");
        Register<LootSettings>();
        KilnText.Configure("de");

        var enabled = Field("enabled");
        Assert.Equal("42", enabled.Label);                           // numbers stringify as in ModLocale
        Assert.Equal("Picks up what lies near you.", enabled.Description);  // array ignored -> [Comment]
        Assert.Equal("Radius", Field("radius").Label);               // null ignored -> code words
        Assert.Contains(_backend.Logs, l => l.Contains("de.json", StringComparison.Ordinal));
        Assert.Contains(_backend.Logs, l => l.Contains("is not a text", StringComparison.Ordinal));
    }

    [Fact]
    public void Special_keys_per_world_configs_refusals_and_server_reads_notes_work_with_translations()
    {
        Locale("de.json", """
            { "config": {
                "Max Radius": { "name": "Größter Radius" },
                "sub.dot.name": "Punkt-Schlüssel",
                "shake": { "name": "Kamerawackeln", "description": "Stärke des Wackelns." },
                "world/name": "Weltregeln",
                "world/eternalFire": { "name": "Ewiges Feuer" }
            } }
            """);
        var special = Register<SpecialKeySettings>();
        var world = RegisterWorld<WorldRuleSettings>();
        var rules = Register<RuleSettings>(ConfigKind.Server);
        KilnText.Configure("de");

        var fields = Owner().Fields;
        SettingField Of(ConfigFile f, string path) => fields.Single(x => x.Key == f.Id + "/" + path);
        Assert.Equal("Größter Radius", Of(special, "Max Radius").Label);
        Assert.Equal("Punkt-Schlüssel", Of(special, "sub.dot").Label);
        var shake = Of(special, "shake");
        Assert.Equal("Kamerawackeln", shake.Label);
        Assert.Equal("Stärke des Wackelns.", shake.Description);
        Assert.False(string.IsNullOrEmpty(shake.Note));              // [Personal(ServerReads = true)] keeps its note
        Assert.Equal(("Ewiges Feuer", "Weltregeln"), (Of(world, "eternalFire").Label, Of(world, "eternalFire").Section));

        // Refused value error uses the translated setting label
        Locale("de.json", """{ "config": { "server/radius": { "name": "Maximaler Radius" } } }""");
        _mod.Locale.Reload();
        ConfigScreens.SetLive(rules, "radius", 999);
        ConfigScreens.RunCommits(all: true);
        var refused = Field("radius").Error;
        Assert.NotNull(refused);
        Assert.StartsWith("Maximaler Radius", refused, StringComparison.Ordinal);
    }

    [Fact]
    public void A_star_text_counts_in_every_section_and_the_exact_one_wins_within_a_language()
    {
        Locale("en.json", """
            { "config": {
                "*.enabled": { "name": "Switched on", "description": "Whether it runs." },
                "client/*.enabled": { "name": "Switched on here" },
                "client/red.enabled": { "name": "Red here" },
                "red.enabled": { "name": "Red on" },
                "*.mode": { "name": "Mode", "options": { "Wild": "Very wild" } },
                "blue.mode": { "name": "Blue mode" },
                "*.colour": { "name": "Colour" },
                "*.tint": { "name": "Tint" },
                "*.colour.tint": { "name": "Colour tint" }
            } }
            """);
        Register<StarSettings>();
        KilnText.Configure("en");
        Assert.Equal("Red here", Field("red.enabled").Label);          // file and exact
        Assert.Equal("Switched on here", Field("blue.enabled").Label);  // file and star before the plain star
        Assert.Equal("Whether it runs.", Field("blue.enabled").Description);
        Assert.Equal("Blue mode", Field("blue.mode").Label);
        Assert.Equal("Mode", Field("red.mode").Label);
        Assert.Equal(["Calm", "Very wild"], Field("blue.mode").Choices.Select(c => c.Label));
        Assert.Equal("Colour tint", Field("red.colour.tint").Label);    // the longest tail
        Assert.Equal("Red · Colour", Field("red.colour.tint").Section);
        Assert.Equal("Enabled", Field("enabled").Label);                // outside every section: no star
    }

    [Fact]
    public void A_star_text_in_the_players_language_is_before_an_exact_english_one()
    {
        Locale("en.json", """{ "config": { "red.enabled": { "name": "Red on" } } }""");
        Locale("de.json", """{ "config": { "*.enabled": { "name": "Eingeschaltet" } } }""");
        Register<StarSettings>();
        KilnText.Configure("de");
        Assert.Equal("Eingeschaltet", Field("red.enabled").Label);
    }

    [Fact]
    public void A_star_text_that_matches_no_section_is_named_and_a_used_one_is_not()
    {
        Locale("en.json", """
            { "config": {
                "*.enabled": { "name": "Switched on" }, "client/*.tint": { "name": "Tint" }, "*.mode": { "options": { "Wild": "Very wild" } },
                "*.colour": { "name": "Colour" }, "*.enabld": { "name": "Typo" }, "server/*.enabled": { "name": "No such file" }
            } }
            """);
        Register<StarSettings>();
        KilnText.Configure("en");
        _ = Owner();
        var hint = Assert.Single(_backend.Logs, l => l.Contains("match no setting", StringComparison.Ordinal));
        Assert.Contains("2 key(s)", hint, StringComparison.Ordinal);
        Assert.Contains("config.*.enabld.name", hint, StringComparison.Ordinal);
        Assert.Contains("config.server/*.enabled.name", hint, StringComparison.Ordinal);
    }
}

/// <summary>Layout checks for translated settings at large UI and text scales: inspector key/value pairs never overlap,
/// clip keys, or overflow left/right; locked choice values and long section captions stay inside the form row.</summary>
[Collection(UiSerial.Name)]
public sealed unsafe class SettingsTranslatedLayoutTests : IDisposable
{
    private const string Mod = "tidy-pockets";
    private const float Left = 200, Top = 120, Height = 800;

    private static float _windowWidth, _charPx, _lineH, _titleScale = 1f;
    private static float _placeX0, _placeY0, _placeX1, _placeY1;
    private static bool _inBody;
    private static readonly Stack<float> TitleScales = new();
    private static readonly List<(float X, float Y, float Width, string Text, GameTextStyle Style, bool InBody)> Texts = [];
    private static readonly List<(string Key, string Value, float X0, float X1)> ValueRows = [];
    private static readonly List<(string Caption, string Mark, bool InBody)> Dividers = [];

    [System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static void Place(float x0, float y0, float x1, float y1) => (_placeX0, _placeY0, _placeX1, _placeY1) = (x0, y0, x1, y1);

    [System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static byte PanelBegin(NativeStr id, uint style, float w, float h) => 1;

    [System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static int GetWidgetState(WidgetsNative.State* s) => 1;

    [System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static void Divider(NativeStr caption, NativeStr trailing) => Dividers.Add((caption.ToString(), trailing.ToString(), _inBody));

    [System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static uint ValueRow(NativeStr key, NativeStr value, uint flags)
    {
        ValueRows.Add((key.ToString(), value.ToString(), _placeX0, _placeX1));
        return 0;
    }

    [System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static int FakeTokens(ThemeNative.Tokens* t)
    {
        *t = default;
        t->Size = (uint)sizeof(ThemeNative.Tokens);
        t->Revision = 1;
        t->TextScale = 1f;
        var types = (ThemeNative.TypeToken*)t->Type;
        void Set(GameTextStyle style, float size, float lh, UiToken color) =>
            types[(int)style - UiGameLook.FirstTypeStyle] = new ThemeNative.TypeToken { Size = size, LineHeight = lh, Color = (byte)color };
        Set(GameTextStyle.UiScreenTitle, 46, 1.10f, UiToken.Ink);
        Set(GameTextStyle.UiSubsection, 30, 1.15f, UiToken.Ink);
        Set(GameTextStyle.UiBody, 24, 1.36f, UiToken.Ink);
        Set(GameTextStyle.UiControl, 21, 1.26f, UiToken.Ink);
        Set(GameTextStyle.UiSecondary, 18, 1.26f, UiToken.Sub);
        Set(GameTextStyle.UiCaption, 16, 1.20f, UiToken.Sub);
        return 0;
    }

    [System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static int PushTokens(ThemeNative.Override* o)
    {
        TitleScales.Push(_titleScale);
        var idx = (int)SettingsInspector.TitleStyle - UiGameLook.FirstTypeStyle;
        if (o != null && (o->TypeMask & (1u << idx)) != 0)
        {
            var sz = ((ThemeNative.TypeToken*)o->Type)[idx].Size;
            if (sz > 0) _titleScale = sz / 30f;
        }
        return 0;
    }

    [System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static void PopTokens()
    {
        if (TitleScales.Count > 0) _titleScale = TitleScales.Pop();
    }

    [System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static int ThemeText(uint style, float x, float y, NativeStr text, float size, uint flags, uint layer)
    {
        var s = text.ToString();
        var st = (GameTextStyle)style;
        Texts.Add((x, y, Measure(s, st), s, st, _inBody));
        return 0;
    }

    [System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static void ThemeTextSize(uint style, NativeStr text, float size, float* w, float* h)
    {
        *w = Measure(text.ToString(), (GameTextStyle)style);
        *h = _lineH;
    }

    [System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static nint Zero() => 0;

    private static float Measure(string text, GameTextStyle style)
    {
        var factor = style == GameTextStyle.UiSubsection ? 1.45f * _titleScale
            : style == GameTextStyle.UiCaption ? 0.85f
            : style == GameTextStyle.UiSecondary ? 0.8f : 1f;
        return new System.Globalization.StringInfo(text).LengthInTextElements * _charPx * factor;
    }

    private sealed class Source(Func<IReadOnlyList<SettingField>> fields) : ISettingsSource
    {
        public SettingsOwner Owner() => new(Mod, "Tidy Pockets", SettingsOwnerKind.Mod, fields(), ModId: Mod);
        public bool Set(string key, object value) => true;
        public object? Typed(string key, string text) => null;
        public IReadOnlyList<string> Notes() => [];
    }

    private readonly IKilnBackend _previous = Backend.Current;
    private readonly WidgetsNative.Table* _widgets;
    private readonly ThemeNative.Table* _theme;
    private readonly UiDraw _ui = new();

    public SettingsTranslatedLayoutTests()
    {
        FakeUiTable.Install();
        var size = sizeof(WidgetsNative.Table2);
        _widgets = (WidgetsNative.Table*)System.Runtime.InteropServices.NativeMemory.AllocZeroed((nuint)size);
        _widgets->Header = new ServiceHeader { Size = (uint)size, Version = 1 };
        _widgets->Place = &Place;
        _widgets->PanelBegin = &PanelBegin;
        _widgets->GetState = &GetWidgetState;
        _widgets->Divider = &Divider;
        _widgets->ValueRow = &ValueRow;
        FillZeroSlots((byte*)_widgets, size);
        _theme = (ThemeNative.Table*)System.Runtime.InteropServices.NativeMemory.AllocZeroed((nuint)sizeof(ThemeNative.Table));
        _theme->Header = new ServiceHeader { Size = (uint)sizeof(ThemeNative.Table), Version = 1 };
        _theme->GetTokens = &FakeTokens;
        _theme->PushTokens = &PushTokens;
        _theme->Pop = &PopTokens;
        _theme->Text = &ThemeText;
        _theme->TextSize = &ThemeTextSize;
        FillZeroSlots((byte*)_theme, sizeof(ThemeNative.Table));
        FakeUiTable.Other[WidgetsNative.Service] = (nint)_widgets;
        FakeUiTable.Other[ThemeNative.Service] = (nint)_theme;
        Backend.Current = new FakeUiTable.Backend();
        UiNative.ResetForTests();
        ThemeNative.ResetForTests();
        WidgetsNative.ResetForTests();
        KilnText.ResetForTests();
        _ui.Frame.Number = 6000;
        _titleScale = 1f;
        TitleScales.Clear();
        Texts.Clear();
        ValueRows.Clear();
        Dividers.Clear();
        _inBody = false;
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
        FakeUiTable.OnBeginChild = (id, _, _) => { if (id == "kiln.settings.body") _inBody = true; };
        FakeUiTable.OnEndChild = () => _inBody = false;
    }

    public void Dispose()
    {
        KilnText.ResetForTests();
        Backend.Current = _previous;
        UiNative.ResetForTests();
        ThemeNative.ResetForTests();
        WidgetsNative.ResetForTests();
        FakeUiTable.Free();
        System.Runtime.InteropServices.NativeMemory.Free(_widgets);
        System.Runtime.InteropServices.NativeMemory.Free(_theme);
    }

    private static void FillZeroSlots(byte* table, int totalBytes)
    {
        var slots = (nint*)(table + sizeof(ServiceHeader));
        for (var i = 0; i < (totalBytes - sizeof(ServiceHeader)) / sizeof(nint); i++)
            if (slots[i] == 0) slots[i] = (nint)(delegate* unmanaged[Cdecl]<nint>)&Zero;
    }

    [Fact]
    public void Inspector_pairs_do_not_overlap_clip_keys_or_overflow_at_large_scale()
    {
        _windowWidth = 420;  // x0 = Left + 35, x1 = Left + 385, column width w = 350
        _charPx = 12;        // wide glyphs (150% UI scale + 140% text scale)
        _lineH = 36;
        float x0 = Left + 35, x1 = Left + _windowWidth - 35;

        var field = new SettingField
        {
            Key = Mod + "/theRest",
            Label = "Was mit dem Rest geschieht",
            Description = "Kurze Erklärung.",
            Kind = SettingControl.Choice,
            Value = "Unbroken",
            Default = "Chest",
            RequiresRestart = true,
            Choices =
            [
                new("Stay", "Bleibt liegen"),
                new("Chest", "Kommt in die Truhe"),
                new("Unbroken", "SuperlangerWertOhneLeerzeichen"),
            ],
        };
        var owner = new SettingsOwner(Mod, "Tidy Pockets", SettingsOwnerKind.Mod, [field], ModId: Mod);
        var nav = new ShellNav();
        nav.Open(ShellSection.Settings);
        var ctx = new ShellPageContext(nav) { Scale = 1, Content = new PageRect(Left, Top, 1280, 720) };
        var inspector = new SettingsInspector();
        inspector.Draw(_ui, ctx, UiGameLook.Tokens, owner, field, field.Value, (_, _) => { }, (_, _) => null, _windowWidth, Height);

        // Any row passed to ValueRow must leave room for the full key + gap without clipping key or overflowing left
        foreach (var (key, value, rx0, rx1) in ValueRows)
        {
            var keyW = Measure(key, GameTextStyle.UiControl);
            var valW = Measure(value, GameTextStyle.UiControl);
            Assert.True(keyW + 18 + valW <= (rx1 - rx0) + 0.5f,
                $"ValueRow clips key '{key}' ({keyW}px) against '{value}' ({valW}px) in {rx1 - rx0}px");
        }

        // Every UiControl line drawn directly by the inspector must stay within [x0, x1] and never overlap another on its line
        var lines = Texts.Where(t => t.Style == GameTextStyle.UiControl).ToList();
        Assert.NotEmpty(lines);
        foreach (var line in lines)
        {
            Assert.True(line.X >= x0 - 0.5f, $"'{line.Text}' starts at {line.X}, left of {x0}");
            Assert.True(line.X + line.Width <= x1 + 0.5f, $"'{line.Text}' ends at {line.X + line.Width}, right of {x1}");
        }
        for (var i = 0; i < lines.Count; i++)
            for (var j = i + 1; j < lines.Count; j++)
                if (Math.Abs(lines[i].Y - lines[j].Y) < 10)
                {
                    var aEnd = lines[i].X + lines[i].Width;
                    var bEnd = lines[j].X + lines[j].Width;
                    Assert.True(aEnd <= lines[j].X + 0.5f || bEnd <= lines[i].X + 0.5f,
                        $"'{lines[i].Text}' [{lines[i].X}..{aEnd}] overlaps '{lines[j].Text}' [{lines[j].X}..{bEnd}] at y={lines[i].Y}");
                }
    }

    [Fact]
    public void Inspector_title_scales_down_and_stays_inside_column_at_large_scale()
    {
        _windowWidth = 290;  // x0 = Left + 35, x1 = Left + 255, column width w = 220 (tight 150% UI + 140% text scale)
        _charPx = 16;        // "Höchstmenge" at full UiSubsection (1.45x) is 11 * 23.2 = 255px > 220px
        _lineH = 40;
        float x0 = Left + 35, x1 = Left + _windowWidth - 35;

        var inspector = new SettingsInspector();
        var nav = new ShellNav();
        nav.Open(ShellSection.Settings);
        var ctx = new ShellPageContext(nav) { Scale = 1, Content = new PageRect(Left, Top, 1280, 720) };

        // Normal long German title: scales down so both compound words appear whole inside [x0, x1]
        var field = new SettingField
        {
            Key = Mod + "/keep.mostOfEach",
            Label = "Höchstmenge je Gegenstand",
            Description = "Kurze Erklärung.",
            Kind = SettingControl.Slider,
            Value = 1000.0,
            Default = 1000.0,
            Min = 0,
            Max = 5000,
            Step = 50,
        };
        var owner = new SettingsOwner(Mod, "Tidy Pockets", SettingsOwnerKind.Mod, [field], ModId: Mod);
        inspector.Draw(_ui, ctx, UiGameLook.Tokens, owner, field, field.Value, (_, _) => { }, (_, _) => null, _windowWidth, Height);
        var titleLines = Texts.Where(t => t.Style == SettingsInspector.TitleStyle).ToList();
        Assert.NotEmpty(titleLines);
        Assert.Contains(titleLines, l => l.Text.Contains("Höchstmenge", StringComparison.Ordinal));
        Assert.Contains(titleLines, l => l.Text.Contains("Gegenstand", StringComparison.Ordinal));
        foreach (var line in titleLines)
            Assert.True(line.X + line.Width <= x1 + 0.5f, $"title '{line.Text}' ends at {line.X + line.Width}, past {x1}");

        // Extreme unbroken compound word that still exceeds w at minimum size: fitted inside [x0, x1]
        Texts.Clear();
        var huge = field with { Label = "Gegenstandshöchstmengenbeschränkung" };
        inspector.Draw(_ui, ctx, UiGameLook.Tokens, owner, huge, huge.Value, (_, _) => { }, (_, _) => null, _windowWidth, Height);
        var hugeLines = Texts.Where(t => t.Style == SettingsInspector.TitleStyle).ToList();
        Assert.NotEmpty(hugeLines);
        foreach (var line in hugeLines)
            Assert.True(line.X + line.Width <= x1 + 0.5f, $"huge title '{line.Text}' ends at {line.X + line.Width}, past {x1}");
    }

    [Fact]
    public void A_long_closed_caption_and_its_warnings_share_the_available_width()
    {
        _windowWidth = 360;
        _charPx = 14;
        _lineH = 28;
        var field = new SettingField
        {
            Key = Mod + "/one", Label = "表示", Section = new string('界', 60), SectionStartsClosed = true,
            Kind = SettingControl.Toggle, Default = false, Value = true, Active = false, RequiresRestart = true, Error = "invalid",
        };
        var src = new Source(() => [field, field with { Key = Mod + "/two", Section = "別", SectionStartsClosed = false }]);
        var nav = new ShellNav();
        nav.Open(ShellSection.Settings);
        var ctx = new ShellPageContext(nav) { Scale = 1, Content = new PageRect(Left, Top, 1280, 720) };
        var page = new PageSettings { SourceOf = id => id == Mod ? src : null };
        Assert.True(page.Open("owner:" + Mod, ctx));
        ctx.BeginFrame(ctx.Nav.TakeEntry());
        page.Draw(_ui, ctx);
        ctx.Nav.EndFrame();

        var first = Dividers.First(d => d.InBody);
        Assert.StartsWith("界", first.Caption, StringComparison.Ordinal);
        Assert.NotEmpty(first.Mark);
        var width = Measure(first.Caption, GameTextStyle.UiCaption) + Measure(first.Mark, GameTextStyle.UiSecondary);
        var room = _windowWidth - 24 - 18 - 40;  // body padding, disclosure arrow and rule
        Assert.True(width <= room + 0.5f, $"'{first.Caption}' and '{first.Mark}' need {width}px in {room}px");
    }

    [Fact]
    public void Locked_choice_values_and_long_section_captions_fit_inside_the_form_row()
    {
        _windowWidth = 560;  // form body x0 = Left + 12, x1 = Left + 548 (width 536)
        _charPx = 11;
        _lineH = 28;
        float x0 = Left + 12, x1 = Left + _windowWidth - 12;

        const string longSection = "Einstellungen für das automatische Einsammeln aller Gegenstände in der Nähe";
        const string longChoice = "Eine außergewöhnlich lange übersetzte Auswahlmöglichkeit für diese Einstellung";
        var field = new SettingField
        {
            Key = Mod + "/mode",
            Label = "Automatisch aufheben",
            Section = longSection,
            SectionDescription = "Grenzen pro Gegenstand.",
            Kind = SettingControl.Choice,
            Value = "Long",
            Default = "Long",
            Locked = "Server-locked",
            Choices = [new("Long", longChoice)],
        };
        var src = new Source(() => [field]);
        var nav = new ShellNav();
        nav.Open(ShellSection.Settings);
        var ctx = new ShellPageContext(nav) { Scale = 1, Content = new PageRect(Left, Top, 1280, 720) };
        var page = new PageSettings { SourceOf = id => id == Mod ? src : null };
        Assert.True(page.Open("owner:" + Mod, ctx));
        ctx.BeginFrame(ctx.Nav.TakeEntry());
        page.Draw(_ui, ctx);
        ctx.Nav.EndFrame();

        Assert.Contains(Texts, t => t.InBody && t.Text == field.SectionDescription);
        // Long translated section caption fits within the form body width
        var sec = Dividers.Single(d => d.InBody).Caption;
        Assert.True(Measure(sec, GameTextStyle.UiCaption) <= x1 - x0 + 0.5f,
            $"section divider '{sec}' ({Measure(sec, GameTextStyle.UiCaption)}px) exceeds {x1 - x0}px");

        // Locked choice value fits in the right column without colliding with the setting label
        var label = Texts.Single(t => t.InBody && t.Style == GameTextStyle.UiBody);
        var lockedVal = Texts.Single(t => t.InBody && t.Style == GameTextStyle.UiControl);
        var labelEnd = label.X + label.Width;
        var valEnd = lockedVal.X + lockedVal.Width;
        Assert.True(lockedVal.X >= labelEnd + 10, $"locked value '{lockedVal.Text}' at {lockedVal.X} collides with label '{label.Text}' ending at {labelEnd}");
        Assert.True(valEnd <= x1 + 0.5f, $"locked value '{lockedVal.Text}' ends at {valEnd}, past {x1}");
    }
}
