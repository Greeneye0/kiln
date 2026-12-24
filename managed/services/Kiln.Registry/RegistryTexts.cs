// SPDX-License-Identifier: MIT
// Displayed texts for registry additions and supported stock entries. The name and description can be supplied per
// language, as kiln.content's definitions take texts (an item's displayName / description / texts). The IR's "name" and
// "description" (native ir.h text_set_of): a lone every-language text is written as a plain string, the rest as an object.
using System.Collections;
using System.Text.Json.Nodes;

namespace Kiln.Registry;

/// <summary>A text players see, in every language or per language: <c>new RegistryText("Frost Lance") { ["de"] = "Frostlanze" }</c>.
/// A language key is <c>"en"</c>, <c>"de"</c>, <c>"pt-BR"</c> (case and <c>_</c> or <c>-</c> do not matter), or <c>"*"</c> for every
/// language; the game's language picks its own key, then its primary language (<c>"pt"</c>), then <c>"en"</c>, then <c>"*"</c>;
/// when none match, the original stock text or the base entry's text applies. A plain string converts to the every-language text
/// (<c>"*"</c>): in a later edit it replaces what earlier mods gave in any language, while an object with language keys changes only
/// the languages it names. Since
/// 0.2.0-dev.32.37.</summary>
public sealed class RegistryText : IEnumerable<KeyValuePair<string, string>>
{
    /// <summary>The longest name or description of an item, a perk or a buff, in UTF-8 bytes (kiln.content's longest name).
    /// A lore note's title and text have no such limit.</summary>
    public const int MaxBytes = 4096;

    private readonly SortedDictionary<string, string> _texts = new(StringComparer.Ordinal);

    /// <summary>No text yet: give one per language (<c>new RegistryText { ["en"] = "Frost Lance", ["de"] = "Frostlanze" }</c>).</summary>
    public RegistryText() { }

    /// <summary>The text in every language (<c>"*"</c>).</summary>
    /// <exception cref="ArgumentException">The text is empty.</exception>
    public RegistryText(string text) => this["*"] = text;

    /// <summary>The text of a language key (null: none of its own). Setting null takes the language's text away.</summary>
    /// <exception cref="ArgumentException">The key is not a language key, or the text is empty.</exception>
    public string? this[string language]
    {
        get => _texts.TryGetValue(Key(language), out var text) ? text : null;
        set
        {
            var key = Key(language);
            if (value is null)
            {
                _texts.Remove(key);
                return;
            }
            if (value.Length == 0) throw new ArgumentException("a shown text is not empty (leave it out to keep the text there is)", nameof(value));
            _texts[key] = value;
        }
    }

    /// <summary>Adds a language's text (a collection initializer: <c>new RegistryText { { "en", "Lance" }, { "de", "Lanze" } }</c>).</summary>
    public void Add(string language, string text) => this[language] = text;

    /// <summary>The texts by language key, lower case (<c>"*"</c>: every language).</summary>
    public IReadOnlyDictionary<string, string> Languages => _texts;

    /// <summary>Whether no language has a text.</summary>
    public bool IsEmpty => _texts.Count == 0;

    /// <summary>The text in every language.</summary>
    public static implicit operator RegistryText(string text) => new(text);

    /// <inheritdoc/>
    public IEnumerator<KeyValuePair<string, string>> GetEnumerator() => _texts.GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    /// <summary>The every-language text, else the English one, else the first; for messages.</summary>
    public override string ToString() => this["*"] ?? this["en"] ?? _texts.Values.FirstOrDefault() ?? "";

    internal JsonNode ToJson()
    {
        if (_texts.Count == 1 && _texts.ContainsKey("*")) return JsonValue.Create(_texts["*"])!;
        var o = new JsonObject();
        foreach (var (k, v) in _texts) o[k] = v;
        return o;
    }

    // ir.cpp text_set_of's rule: lower case, '_' as '-'; "*" or 2..12 of a-z, 0-9 and '-' (not first)
    internal static string Key(string language)
    {
        ArgumentNullException.ThrowIfNull(language);
        var k = language.Trim().Replace('_', '-').ToLowerInvariant();
        var ok = k == "*" || (k.Length is >= 2 and <= 12 && k[0] != '-' && k.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-'));
        return ok ? k : throw new ArgumentException($"\"{language}\" is not a language key (\"en\", \"de\", \"pt-BR\", \"*\")", nameof(language));
    }
}

/// <summary>Name and description for a registry addition or an exact stock entry that supports text edits.
/// An omitted slot keeps the existing text. Since 0.2.0-dev.32.37.</summary>
/// <remarks>Declare stock edits in a GameStart Alter or Final pass (a lore note's also with <c>Registries.Change</c> while the
/// game runs). Each client needs the corresponding
/// <c>registry.&lt;registry&gt;.game_texts</c> capability to display them in its current language. Stock
/// items, perks, buffs and lore notes support per-entry text edits. Clients without Kiln see the original stock text. An
/// item's, perk's or buff's text is at most <see cref="RegistryText.MaxBytes"/> bytes; a lore note's has no limit.</remarks>
public sealed record RegistryTexts
{
    /// <summary>The name players see.</summary>
    public RegistryText? Name { get; init; }

    /// <summary>The description players see (an item's tooltip text, a perk's or a buff's description).</summary>
    public RegistryText? Description { get; init; }

    /// <summary>A nonempty label for this edit, available on either side. Uses an English name, a wildcard name,
    /// then the first nonblank translation. A description-only or empty edit gets a generic label. This reads
    /// only the supplied texts, so it also works before the game loads its language table. Since 0.2.0-dev.33.3.</summary>
    public string DisplayName
    {
        get
        {
            if (Name is { } name)
            {
                if (name["en"] is { } english && !string.IsNullOrWhiteSpace(english)) return english;
                if (name["*"] is { } fallback && !string.IsNullOrWhiteSpace(fallback)) return fallback;
                foreach (var value in name.Languages.Values)
                    if (!string.IsNullOrWhiteSpace(value)) return value;
            }
            return Description is null ? "Entry texts" : "Entry description";
        }
    }

    // the IR's members: "name" / "description"; an empty text set is refused (nothing to give)
    internal void WriteTo(JsonObject edit, string parameter)
    {
        if (Name is null && Description is null) throw new ArgumentException("give a Name, a Description or both", parameter);
        var limited = edit["registry"]?.GetValue<string>() != "lore";  // a lore note's text is as long as it is
        foreach (var (slot, text) in new[] { ("name", Name), ("description", Description) })
        {
            if (text is null) continue;
            if (text.IsEmpty) throw new ArgumentException($"the {slot} has no text in any language", parameter);
            if (limited && text.Languages.Values.Any(t => System.Text.Encoding.UTF8.GetByteCount(t) > RegistryText.MaxBytes))
                throw new ArgumentException($"the {slot} is at most {RegistryText.MaxBytes} bytes", parameter);
            edit[slot] = text.ToJson();
        }
    }
}
