// SPDX-License-Identifier: MIT
// Texts per language on a spell, its eternal, a status, a perk and an ability (since 0.2.0-dev.33.23): the same map an item and a talent take
// ({ "fr": { "name", "description" }, "de": { ... } }, schema $defs/texts), on the same path. A spell and its eternal are items (ItemDefinition.Texts),
// a status and a perk are kiln.gamedata clones ("texts" beside displayName / description), and kiln.content resolves both per game language as for
// an item (newcontent.cpp pick_text: the exact key "pt-br", its primary language "pt", "en", "*"; English, the block's name and description, is "*").
// An ability is Kiln's own: AbilityDefinition.Texts, resolved the same way (UiText). This file checks what kiln.content would refuse, at load.
using System.Text.Json.Nodes;

namespace Kiln;

internal static class BlockTexts
{
    /// <summary>A language key kiln.content takes on an item and a clone: <c>"*"</c>, or 2 to 12 letters, digits, '-' and '_' that start with a letter
    /// or a digit (newcontent.cpp valid_lang after lang_key, gamedata_clones.cpp lang_ok). The schema's <c>$defs/languageKey</c>.</summary>
    internal static bool IsLanguageKey(string key) =>
        key == "*" || (key.Length is >= 2 and <= 12 && char.IsAsciiLetterOrDigit(key[0]) && key.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'));

    /// <summary>A text that is given: not null and not blank (kiln.content ignores an empty one; a blank one would show as nothing).</summary>
    private static string? Given(string? text) => string.IsNullOrWhiteSpace(text) ? null : text;

    /// <summary>What kiln.content would refuse, and what would show the wrong text, said at load: a key that is no language, a text a block of this
    /// kind has not (an item's caption, lore, ...), and a description in a language with none in English (<paramref name="english"/>, what every
    /// language without its own shows; without it they would show the starter's).</summary>
    internal static void Check(BlockContext ctx, IReadOnlyDictionary<string, ItemTexts>? texts, string? english, string what, string path = "texts")
    {
        if (texts is null) return;
        foreach (var (language, t) in texts)
        {
            var at = $"{path}.{language}";
            if (!IsLanguageKey(language))
                throw new BlockError(ctx.Block, at, $"\"{language}\" is no language key: \"fr\", \"de\", \"pt-BR\" (2 to 12 letters, digits, '-' or '_'), or \"*\" for every language");
            if (t is null) throw new BlockError(ctx.Block, at, "a language's texts are { \"name\", \"description\" }");
            var other = t.Caption != null ? "caption" : t.Lore != null ? "lore" : t.AcquisitionHint != null ? "acquisitionHint"
                : t.PrimaryAction != null ? "primaryAction" : t.SecondaryAction != null ? "secondaryAction" : t.TertiaryAction != null ? "tertiaryAction" : null;
            if (other != null) throw new BlockError(ctx.Block, $"{at}.{other}", $"{what}'s texts are a name and a description");
            if (Given(t.Description) != null && Given(english) == null)
                throw new BlockError(ctx.Block, $"{at}.description",
                    $"give {what} a description too: it is the English text, and what every language without its own shows (without it they would show the game's text it starts from)");
        }
    }

    /// <summary>The texts as an item takes them (<see cref="ItemDefinition.Texts"/>): each language's name and description that are given.
    /// Null for none.</summary>
    internal static IReadOnlyDictionary<string, ItemTexts>? ForItem(IReadOnlyDictionary<string, ItemTexts>? texts)
    {
        if (texts is not { Count: > 0 }) return null;
        var d = new Dictionary<string, ItemTexts>(StringComparer.Ordinal);
        foreach (var (language, t) in texts.OrderBy(x => x.Key, StringComparer.Ordinal))
            if (t is not null && (Given(t.Name) != null || Given(t.Description) != null))
                d[language] = new ItemTexts { Name = Given(t.Name), Description = Given(t.Description) };
        return d.Count > 0 ? d : null;
    }

    /// <summary>The texts as a clone takes them (kiln.gamedata's "texts", beside its displayName and description): <c>{ "fr": { "name", "description" } }</c>.
    /// Null for none.</summary>
    internal static JsonObject? ForClone(IReadOnlyDictionary<string, ItemTexts>? texts)
    {
        if (ForItem(texts) is not { } given) return null;
        var o = new JsonObject();
        foreach (var (language, t) in given)
        {
            var x = new JsonObject();
            if (t.Name != null) x["name"] = t.Name;
            if (t.Description != null) x["description"] = t.Description;
            o[language] = x;
        }
        return o;
    }

    /// <summary>The languages given, in order: what a block's lowered JSON lists.</summary>
    internal static JsonArray Languages(IReadOnlyDictionary<string, ItemTexts> texts) =>
        new(texts.Keys.Order(StringComparer.Ordinal).Select(k => (JsonNode?)JsonValue.Create(k)).ToArray());
}
