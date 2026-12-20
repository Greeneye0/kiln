// SPDX-License-Identifier: MIT
// Texts per language on a spell, its eternal, a status, a perk and an ability (0.2.0-dev.33.23, sailia's More Spells ask: French and German): the same
// "texts" map an item and a talent take, on the same path. Each block is written as a mod writes it (blocks/*.json), and what kiln.content is handed
// (an item's define() JSON, a clone's definition) is read per game language by kiln.content's own rule (newcontent.cpp pick_text, below): a French and a
// German text show, and English (the block's name and description) shows for a language the block does not give and for a text a language leaves out.
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.BlockTests;

[Collection("volleys")]  // spells lower deliveries (Volleys' statics), as EternalOverrideTests
public sealed class BlockTextsTests
{
    // French: a name and a description; German: a name only (its description is the English one); nothing in Japanese (all English)
    private const string Texts = """
        "texts": { "fr": { "name": "Engelure", "description": "Gelé jusqu'aux os." }, "de": { "name": "Frostbiss" } }
        """;

    private const string Bolt = """ "cast": { "manaCost": 10 }, "delivery": { "type": "projectile", "onHit": [ { "damage": { "ice": 20 } } ] } """;
    private const string Heal = """ "delivery": { "type": "projectile", "onHit": [ { "heal": 1 } ] } """;

    /// <summary>What a language shows of a definition's slot ("name" or "description"), as kiln.content chooses it: newcontent.cpp keeps the definition's
    /// displayName / description as "*" and each language's text by its key ("pt_BR" -> "pt-br"), then pick_text takes that key, its primary language,
    /// "en", then "*". Null: none of the definition's (a clone shows its base's).</summary>
    private static string? Shown(JsonNode def, string slot, string language)
    {
        var set = new Dictionary<string, string>(StringComparer.Ordinal);
        if (def[slot == "name" ? "displayName" : slot] is JsonValue english && english.GetValue<string>() is { Length: > 0 } e) set["*"] = e;
        foreach (var (key, text) in def["texts"]?.AsObject() ?? new JsonObject())
            if (text?[slot] is JsonValue v && v.GetValue<string>() is { Length: > 0 } t) set[key.ToLowerInvariant().Replace('_', '-')] = t;
        if (set.TryGetValue(language, out var x)) return x;
        var dash = language.IndexOf('-');
        if (dash > 0 && set.TryGetValue(language[..dash], out x)) return x;
        return set.GetValueOrDefault("en") ?? set.GetValueOrDefault("*");
    }

    private sealed class Capture : Lowered.ILoweredSink
    {
        public readonly List<ItemDefinition> Items = [];
        public readonly List<(string Section, JsonObject Def)> Clones = [];
        public void Program(ulong owner, Guid guid, byte[] blob) { }
        public void Clone(ulong owner, string section, JsonObject def) => Clones.Add((section, def));
        public void Item(ulong owner, ItemDefinition d) => Items.Add(d);
        public void Recipe(ulong owner, RecipeDefinition d) { }
    }

    /// <summary>A block as blocks/*.json gives it, lowered, and what its commit hands to kiln.content.</summary>
    private static (Capture Sent, JsonObject Lowered) Commit<T>(string name, string json) where T : class, IBlock
    {
        var low = Compiler.Lower(ItemCompileGoldenTests.NewMod(), name, BlockJson.Parse<T>(json)).Low;
        var sent = new Capture();
        var (prior, boot) = (Lowered._sinkOverride, Lowered._bootLowering);
        (Lowered._sinkOverride, Lowered._bootLowering) = (sent, true);   // the registrations only: nothing waits for a running game
        try
        {
            low.CommitRegistrations();
        }
        finally
        {
            (Lowered._sinkOverride, Lowered._bootLowering) = (prior, boot);
        }
        return (sent, low.Json);
    }

    /// <summary>The JSON kiln.content's define() gets for an item (NewContent.ToJson).</summary>
    private static JsonObject Defined(ItemDefinition d) => NewContent.ToJson(d);

    private static void FrenchGermanEnglish(JsonNode def, string name, string? description)
    {
        Assert.Equal("Engelure", Shown(def, "name", "fr-fr"));
        Assert.Equal("Gelé jusqu'aux os.", Shown(def, "description", "fr-fr"));
        Assert.Equal("Engelure", Shown(def, "name", "fr-ca"));          // the primary language's
        Assert.Equal("Frostbiss", Shown(def, "name", "de-de"));
        Assert.Equal(description, Shown(def, "description", "de-de"));  // German gives no description: the English one
        Assert.Equal(name, Shown(def, "name", "ja-jp"));                // a language the block does not give: English
        Assert.Equal(description, Shown(def, "description", "ja-jp"));
        Assert.Equal(name, Shown(def, "name", "en-us"));
    }

    [Fact]
    public void A_spell_shows_its_name_and_description_in_french_and_german_and_english_elsewhere()
    {
        var (sent, lowered) = Commit<SpellBlock>("chill", $$"""{ "name": "Chill", "description": "Frozen to the bone.", {{Texts}}, {{Bolt}} }""");
        var item = Defined(Assert.Single(sent.Items));
        FrenchGermanEnglish(item, "Chill", "Frozen to the bone.");
        Assert.Equal(["de", "fr"], lowered["items"]![0]!["texts"]!.AsArray().Select(x => (string)x!));   // `kiln blocks` lists them
    }

    [Fact]
    public void An_eternal_shows_its_own_texts_and_takes_the_spells_description_per_language()
    {
        // its own name in French and German; no description of its own: the spell's, per language
        var (sent, _) = Commit<SpellBlock>("chill", $$"""
            { "name": "Chill", "description": "Frozen to the bone.", {{Texts}}, {{Bolt}},
              "eternal": { "level": 45, "texts": { "fr": { "name": "Engelure éternelle" }, "de": { "name": "Ewiger Frostbiss" } } } }
            """);
        Assert.Equal(2, sent.Items.Count);
        var twin = Defined(sent.Items.Single(i => i.Name.EndsWith("-eternal", StringComparison.Ordinal)));
        Assert.Equal("Engelure éternelle", Shown(twin, "name", "fr-fr"));
        Assert.Equal("Ewiger Frostbiss", Shown(twin, "name", "de-de"));
        Assert.Equal("Eternal Chill", Shown(twin, "name", "ja-jp"));
        Assert.Equal("Gelé jusqu'aux os.", Shown(twin, "description", "fr-fr"));   // the spell's French description
        Assert.Equal("Frozen to the bone.", Shown(twin, "description", "de-de"));
        Assert.Equal("Frozen to the bone.", Shown(twin, "description", "ja-jp"));

        // a description of its own: its texts' and its English one, nothing of the spell's
        (sent, _) = Commit<SpellBlock>("chill", $$"""
            { "name": "Chill", "description": "Frozen to the bone.", {{Texts}}, {{Bolt}},
              "eternal": { "level": 45, "name": "Deep Chill", "description": "Never thaws.", {{Texts}} } }
            """);
        twin = Defined(sent.Items.Single(i => i.Name.EndsWith("-eternal", StringComparison.Ordinal)));
        FrenchGermanEnglish(twin, "Deep Chill", "Never thaws.");
    }

    [Fact]
    public void A_status_shows_its_buff_bar_texts_in_french_and_german_and_english_elsewhere()
    {
        var (sent, lowered) = Commit<StatusBlock>("frostbite", $$"""{ "name": "Frostbite", "description": "Frozen to the bone.", "seconds": 4, {{Texts}} }""");
        var (section, def) = Assert.Single(sent.Clones, c => c.Section == "buffs");
        FrenchGermanEnglish(def, "Frostbite", "Frozen to the bone.");
        Assert.Equal("Engelure", GameDataCloneNames.NameIn(def.ToJsonString(), "fr-fr"));   // the name mods read (GameDataEntry.DisplayName, DisplayNameIn) follows
        Assert.Equal("Frostbite", GameDataCloneNames.NameIn(def.ToJsonString(), "ja-jp"));
        Assert.True(JsonNode.DeepEquals(def["texts"], lowered["buffs"]![0]!["texts"]));
    }

    [Fact]
    public void A_status_without_a_description_has_none_in_any_language()
    {
        var (sent, _) = Commit<StatusBlock>("frostbite", """{ "name": "Frostbite", "seconds": 4, "texts": { "fr": { "name": "Engelure" } } }""");
        var def = sent.Clones.Single(c => c.Section == "buffs").Def;
        Assert.Equal("Engelure", Shown(def, "name", "fr-fr"));
        Assert.Null(Shown(def, "description", "fr-fr"));
        Assert.NotNull(def["fields"]!["description"]);   // the loca tag no table has: none, not the look's
    }

    [Fact]
    public void A_perk_shows_its_tooltip_texts_in_french_and_german_and_english_elsewhere()
    {
        var (sent, _) = Commit<PerkBlock>("deep-freeze", $$"""{ "name": "Frostbite", "description": "Frozen to the bone.", "modifies": { "max-health": 5 }, "value": "5", {{Texts}} }""");
        var def = sent.Clones.Single(c => c.Section == "perks").Def;
        FrenchGermanEnglish(def, "Frostbite", "Frozen to the bone.");
        Assert.Equal("Frostbiss", GameDataCloneNames.NameIn(def.ToJsonString(), "de-de"));
    }

    [Fact]
    public void An_ability_carries_its_texts_per_language()
    {
        var (_, lowered) = Commit<AbilityBlock>("frostbite", $$"""{ "name": "Frostbite", "description": "Frozen to the bone.", {{Heal}}, {{Texts}} }""");
        Assert.Equal(["de", "fr"], lowered["ability"]!["texts"]!.AsArray().Select(x => (string)x!));
    }

    [Theory]
    [InlineData("statuses", """{ "name": "S", "seconds": 4, "texts": { "fr": { "caption": "x" } } }""", "texts.fr.caption")]
    [InlineData("statuses", """{ "name": "S", "seconds": 4, "texts": { "f": { "name": "x" } } }""", "texts.f")]
    [InlineData("statuses", """{ "name": "S", "seconds": 4, "texts": { "fr fr": { "name": "x" } } }""", "texts.fr fr")]
    [InlineData("statuses", """{ "name": "S", "seconds": 4, "texts": { "fr": { "description": "x" } } }""", "texts.fr.description")]
    [InlineData("perks", """{ "name": "P", "modifies": { "max-health": 5 }, "texts": { "de": { "description": "x" } } }""", "texts.de.description")]
    [InlineData("abilities", """{ "name": "A", "delivery": { "type": "projectile", "onHit": [ { "heal": 1 } ] }, "texts": { "de": { "description": "x" } } }""", "texts.de.description")]
    public void A_text_kiln_content_would_refuse_or_show_wrong_is_refused_at_load(string section, string json, string field)
    {
        var e = Assert.Throws<BlockError>(() => section switch
        {
            "statuses" => Commit<StatusBlock>("t", json),
            "perks" => Commit<PerkBlock>("t", json),
            _ => Commit<AbilityBlock>("t", json),
        });
        Assert.Equal(field, e.Field);
    }

    [Fact]
    public void A_spell_and_its_eternal_refuse_a_description_with_no_english_one()
    {
        var spell = Assert.Throws<BlockError>(() => Commit<SpellBlock>("s", $$"""{ "name": "S", "texts": { "fr": { "description": "x" } }, {{Bolt}} }"""));
        Assert.Equal("texts.fr.description", spell.Field);
        var twin = Assert.Throws<BlockError>(() => Commit<SpellBlock>("s", $$"""{ "name": "S", {{Bolt}}, "eternal": { "texts": { "fr": { "description": "x" } } } }"""));
        Assert.Equal("eternal.texts.fr.description", twin.Field);
        // the spell's description is the twin's English one: its French one may go with it
        Commit<SpellBlock>("s", $$"""{ "name": "S", "description": "d", {{Bolt}}, "eternal": { "texts": { "fr": { "description": "x" } } } }""");
    }

    [Fact]
    public void A_perk_whose_stats_say_its_description_takes_a_description_per_language()
    {
        var (sent, _) = Commit<PerkBlock>("p", """{ "name": "P", "modifies": { "max-health": 5, "max-mana": 5 }, "texts": { "de": { "description": "Mehr Leben und Mana" } } }""");
        var def = sent.Clones.Single(c => c.Section == "perks").Def;
        Assert.Equal("Mehr Leben und Mana", Shown(def, "description", "de-de"));
        Assert.NotNull(Shown(def, "description", "fr-fr"));   // the stats' English text
    }
}
