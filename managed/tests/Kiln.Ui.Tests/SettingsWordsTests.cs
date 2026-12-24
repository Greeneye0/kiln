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
    public LimitSettings Limits { get; set; } = new();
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

[Collection(UiSerial.Name)]
public sealed class SettingsWordsTests : IDisposable
{
    private const string Mod = "loot-rules";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "kiln-settings-words-" + Guid.NewGuid().ToString("N"));
    private readonly string _previousRoot = KilnPaths.Root;
    private readonly IKilnBackend _previous = Backend.Current;
    private readonly Func<string, ItemId?> _lookup = SettingItems.Lookup;
    private readonly Func<ItemId, string?> _name = SettingItems.NameOf;
    private readonly ModContext _mod;

    public SettingsWordsTests()
    {
        FakeUiTable.Install();
        Backend.Current = new FakeUiTable.Backend();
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

    private ConfigFile Register<T>(ConfigKind kind = ConfigKind.Client, string? name = null) where T : class, new()
    {
        var previous = HostAccess.Current;
        HostAccess.Current = _mod;
        try { Config.Register<T>(kind, name); }
        finally { HostAccess.Current = previous; }
        return Config.All.Last(f => f.ModId == Mod);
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
              "name": "Grenzen",
              "yourLimit": { "name": "Deine Grenze", "description": "So viele von jedem Gegenstand {{höchstens}} behältst du." },
              "currency": { "name": "Währung", "runes": { "name": "Runen" } }
            }
          }
        }
        """;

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
}
