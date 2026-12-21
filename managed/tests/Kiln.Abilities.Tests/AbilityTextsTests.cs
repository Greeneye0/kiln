// SPDX-License-Identifier: MIT
// An ability's texts per language (0.2.0-dev.33.23): AbilityDefinition.Texts, read by NameIn and DescriptionIn as an item's texts are chosen (the
// language, its primary language, "en", "*", else the English DisplayName and Description); the Keys page's text and the chat's answer to a cast by
// command (in the caster's language, Players.LanguageOf).
using Kiln;
using Xunit;

namespace Kiln.AbilitiesTests;

public sealed class AbilityTextsTests
{
    private static AbilityDefinition Frost(string? description = "Frozen to the bone.") => new()
    {
        Id = "frost.bite", DisplayName = "Frostbite", Description = description, OnCast = _ => Task.CompletedTask,
        Texts = new Dictionary<string, ItemTexts>
        {
            ["fr"] = new() { Name = "Engelure", Description = "Gelé jusqu'aux os." },
            ["de"] = new() { Name = "Frostbiss" },
            ["pt_BR"] = new() { Name = "Queimadura de gelo", Description = "   " },
        },
    };

    [Fact]
    public void Its_name_and_description_show_in_french_and_german_and_english_elsewhere()
    {
        var d = Frost();
        Assert.Equal("Engelure", d.NameIn("fr-fr"));
        Assert.Equal("Engelure", d.NameIn("fr-ca"));
        Assert.Equal("Gelé jusqu'aux os.", d.DescriptionIn("fr-fr"));
        Assert.Equal("Frostbiss", d.NameIn("de-de"));
        Assert.Equal("Frozen to the bone.", d.DescriptionIn("de-de"));   // German gives no description: the English one
        Assert.Equal("Queimadura de gelo", d.NameIn("pt-br"));            // "pt_BR" as an item's key
        Assert.Equal("Frozen to the bone.", d.DescriptionIn("pt-br"));    // a blank text is none
        Assert.Equal("Frostbite", d.NameIn("ja-jp"));
        Assert.Equal("Frozen to the bone.", d.DescriptionIn("ja-jp"));
        Assert.Equal("Frostbite", d.NameIn(null));
        Assert.Equal("Frostbite", d.Name);
    }

    [Fact]
    public void Without_texts_or_a_description_it_reads_as_before()
    {
        var plain = new AbilityDefinition { Id = "frost.bite", DisplayName = "Frostbite", OnCast = _ => Task.CompletedTask };
        Assert.Equal("Frostbite", plain.NameIn("fr-fr"));
        Assert.Null(plain.DescriptionIn("fr-fr"));
        Assert.Equal("frost.bite", new AbilityDefinition { Id = "frost.bite", OnCast = _ => Task.CompletedTask }.NameIn("de-de"));
        Assert.Null(Frost(description: null).DescriptionIn("fr-fr"));
    }

    [Fact]
    public void The_keys_page_says_its_description_else_its_name_in_the_language()
    {
        Assert.Equal("Gelé jusqu'aux os.", AbilityRegistry.KeyText(Frost(), "fr-fr"));
        Assert.Equal("Frostbiss", AbilityRegistry.KeyText(Frost(description: null), "de-de"));
        Assert.Equal("Frostbite", AbilityRegistry.KeyText(Frost(description: null), "ja-jp"));
    }

    [Fact]
    public void The_keys_page_follows_the_games_language_when_it_changes()
    {
        // Ui.Screens.Changed with another LanguageId: its first frame, or the player's setting (whatever Kiln's own ui.language is)
        var english = GameScreen.None with { LanguageId = 1 };   // en-us
        var french = english with { LanguageId = 5 };            // fr-fr
        Assert.Equal("en-us", AbilityRegistry.RelabelFor(GameScreen.None, english));
        Assert.Equal("fr-fr", AbilityRegistry.RelabelFor(english, french));
        Assert.Null(AbilityRegistry.RelabelFor(french, french with { Frame = 9, Kind = ScreenKind.Inventory }));   // another screen, the same language
        Assert.Equal("Gelé jusqu'aux os.", AbilityRegistry.KeyText(Frost(), AbilityRegistry.RelabelFor(english, french)));
    }

    [Fact]
    public void The_chat_answers_a_cast_in_the_casters_language()
    {
        var ok = new CastResult(true, null, TimeSpan.Zero);
        var refused = new CastResult(false, "not ready", TimeSpan.FromSeconds(3));
        Assert.Equal("Engelure: cast", AbilityRegistry.CastReplyText(Frost(), "frost.bite", ok, "fr-fr"));
        Assert.Equal("Frostbiss: not ready", AbilityRegistry.CastReplyText(Frost(), "frost.bite", refused, "de-de"));
        Assert.Equal("Frostbite: cast", AbilityRegistry.CastReplyText(Frost(), "frost.bite", ok, null));   // an older client, the console
        Assert.Equal("frost.bite: cast", AbilityRegistry.CastReplyText(null, "frost.bite", ok, "fr-fr"));
    }
}
