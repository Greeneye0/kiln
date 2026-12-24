// SPDX-License-Identifier: MIT
// A mod's settings in the player's language: the names, descriptions, options and captions the Settings page shows for a
// mod's typed configs, from the mod's own locales/<language>.json (the files Mod.Text reads). Without a text there the page
// says what it always did: the entry's key in words (SettingsText.Humanize) and its [Comment]. Only the page's words: the
// config file, its comments and its schema snapshot stay as the mod's code wrote them. Keys: docs/kiln/config.md
// "Settings in the player's language".
namespace Kiln;

/// <summary>The words one config's settings have in its mod's locale files, in the language Kiln's menu shows
/// (<see cref="KilnLanguage.Current"/>; English while the overlay cannot draw it, <see cref="KilnLanguage.OverlayInEnglish"/>).
/// Made for each reading of the form, so another language or a <see cref="ModLocale.Reload"/> shows at the next one. Any
/// thread.</summary>
internal readonly struct SettingsWords
{
    private readonly ModLocale? _locale;  // null: the mod has no text for a setting
    private readonly string _language, _file;

    private SettingsWords(ModLocale? locale, string language, string file) => (_locale, _language, _file) = (locale, language, file);

    /// <summary>The words of <paramref name="f"/>'s settings.</summary>
    public static SettingsWords Of(ConfigFile f)
    {
        try
        {
            if (f.Owner?.Locale is { HasConfigTexts: true } locale)
                return new SettingsWords(locale, KilnText.Gated ? ModLocale.Fallback : KilnText.Language, FileOf(f));
        }
        catch (Exception) { }  // a mod that is going away: the page's own words
        return default;
    }

    /// <summary>The config's name within its mod, as its file has it: "flame-altars-menus-client" "menus-client",
    /// "flame-altars-server" "server"; "" for the mod's id alone.</summary>
    internal static string FileOf(ConfigFile f) =>
        f.Id.StartsWith(f.ModId + "-", StringComparison.OrdinalIgnoreCase) ? f.Id[(f.ModId.Length + 1)..]
        : string.Equals(f.Id, f.ModId, StringComparison.OrdinalIgnoreCase) ? "" : f.Id;

    /// <summary>A setting's name: <c>config.&lt;path&gt;.name</c>, else its key in words.</summary>
    public string Label(string path) => Find(path, ".name") ?? SettingsText.Humanize(path);

    /// <summary>What a setting does: <c>config.&lt;path&gt;.description</c>, else its <c>[Comment]</c>.</summary>
    public string? Description(ConfigEntry e) => Find(e.Path, ".description") ?? e.Comment;

    /// <summary>An option of an enum: <c>config.&lt;path&gt;.options.&lt;Option&gt;</c>, else its name in words.</summary>
    public string Option(string path, string option) => Find(path, ".options." + option) ?? SettingsText.Humanize(option);

    /// <summary>The caption of a section: each part <c>config.&lt;section&gt;.name</c>, else its key in words, joined by
    /// " · ".</summary>
    public string Section(string path)
    {
        if (_locale is null) return SettingsText.SectionWords(path);
        var words = new List<string>(2);
        for (var end = path.IndexOf('.'); ; end = path.IndexOf('.', end + 1))
        {
            words.Add(Label(end < 0 ? path : path[..end]));
            if (end < 0) return string.Join(" · ", words);
        }
    }

    /// <summary>The caption of the config itself, where a mod has several: <c>config.&lt;file&gt;/name</c>; null without
    /// one.</summary>
    public string? File() => _locale is not null && _file.Length > 0 && _locale.TryGetIn(_language, ModLocale.ConfigPrefix + _file + "/name", null, out var text) ? text : null;

    // in each language the config's own text first ("config.server/enabled.name"), then the mod's for that path in any of
    // its configs ("config.enabled.name")
    private string? Find(string path, string what)
    {
        if (_locale is null) return null;
        var key = ModLocale.ConfigPrefix + path + what;
        return _locale.TryGetIn(_language, _file.Length > 0 ? ModLocale.ConfigPrefix + _file + "/" + path + what : key, key, out var text) ? text : null;
    }
}
