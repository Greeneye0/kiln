// SPDX-License-Identifier: MIT
// A mod's settings in the player's language: the names, descriptions, options and captions the Settings page shows for a
// mod's typed configs, from the mod's own locales/<language>.json (the files Mod.Text reads). Without a text there the page
// says what it always did: the entry's key in words (SettingsText.Humanize) and its [Comment]. Only the page's words: the
// config file, its comments and its schema snapshot stay as the mod's code wrote them. Keys: docs/kiln/config.md
// "Settings in the player's language".
using System.Runtime.CompilerServices;

namespace Kiln;

/// <summary>The words one config's settings have in its mod's locale files, in the language Kiln's menu shows
/// (<see cref="KilnLanguage.Current"/>; English while the overlay cannot draw it, <see cref="KilnLanguage.OverlayInEnglish"/>).
/// Made for each reading of the form, so another language or a <see cref="ModLocale.Reload"/> shows at the next one. Any
/// thread.</summary>
internal readonly struct SettingsWords
{
    private readonly ModLocale? _locale;  // null: the mod has no text for a setting
    private readonly string _language, _file;
    private readonly bool _stars;  // some file has a text for a setting in every section (config.*.<setting>)

    private SettingsWords(ModLocale? locale, string language, string file) =>
        (_locale, _language, _file, _stars) = (locale, language, file, locale?.HasStarTexts == true);

    /// <summary>The mod has at least one <c>config.*</c> text in its locale files.</summary>
    public bool HasTexts => _locale is not null;

    /// <summary>The words of <paramref name="f"/>'s settings.</summary>
    public static SettingsWords Of(ConfigFile f)
    {
        try
        {
            if (f.Owner is { Alive: true, Locale: { HasConfigTexts: true } locale })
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
    public string Label(string path) => Find(path, ".name", singleLine: true) ?? SettingsText.Humanize(path);

    /// <summary>What a setting does: <c>config.&lt;path&gt;.description</c>, else its <c>[Comment]</c>.</summary>
    public string? Description(ConfigEntry e) => Find(e.Path, ".description", singleLine: false) ?? e.Comment;

    public string? SectionDescription(ConfigFile file, string path) =>
        Find(path, ".description", singleLine: false) ?? file.SectionComment(path);

    /// <summary>An option of an enum: <c>config.&lt;path&gt;.options.&lt;Option&gt;</c>, else its name in words.</summary>
    public string Option(string path, string option) => Find(path, ".options." + option, singleLine: true) ?? SettingsText.Humanize(option);

    /// <summary>The caption of a section: each part <c>config.&lt;section&gt;.name</c>, else its key in words, joined by
    /// " · ".</summary>
    public string Section(string path)
    {
        if (_locale is null) return SettingsText.SectionWords(path);
        var end = path.IndexOf('.');
        if (end < 0) return Label(path);
        var words = new List<string>(2) { Label(path[..end]) };
        for (end = path.IndexOf('.', end + 1); ; end = path.IndexOf('.', end + 1))
        {
            words.Add(Label(end < 0 ? path : path[..end]));
            if (end < 0) return string.Join(" · ", words);
        }
    }

    /// <summary>The caption of the config itself, where a mod has several: <c>config.&lt;file&gt;/name</c>; null without
    /// one.</summary>
    public string? File() => _locale is not null && _file.Length > 0 &&
        _locale.TryGetIn(_language, ModLocale.ConfigPrefix + _file + "/name", null, out var text, singleLine: true) ? text : null;

    // in each language the config's own text first ("config.server/enabled.name"), then the mod's for that path in any of
    // its configs ("config.enabled.name"), then the ones for the setting in every section, in the same order
    private string? Find(string path, string what, bool singleLine)
    {
        if (_locale is null) return null;
        var key = ModLocale.ConfigPrefix + path + what;
        return _locale.TryGetIn(_language, _file.Length > 0 ? ModLocale.ConfigPrefix + _file + "/" + path + what : key,
            _file.Length > 0 ? key : null, out var text, singleLine, _stars ? Stars(_file, path, what) : null) ? text : null;
    }

    // "fountain.colour.tint": config.<file>/*.colour.tint, config.<file>/*.tint, config.*.colour.tint, config.*.tint; none for a
    // setting outside every section
    private static List<string>? Stars(string file, string path, string what)
    {
        if (path.IndexOf('.') < 0) return null;
        var keys = new List<string>(4);
        if (file.Length > 0) AddStars(keys, ModLocale.ConfigPrefix + file + "/", path, what);
        AddStars(keys, ModLocale.ConfigPrefix, path, what);
        return keys;
    }

    private static void AddStars(ICollection<string> keys, string prefix, string path, string what)
    {
        for (var dot = path.IndexOf('.'); dot >= 0; dot = path.IndexOf('.', dot + 1)) keys.Add(prefix + "*" + path[dot..] + what);
    }

    private sealed class CheckedState(string[] fileIds)
    {
        public string[] FileIds { get; } = fileIds;

        public bool Same(IReadOnlyList<ConfigFile> files)
        {
            if (FileIds.Length != files.Count) return false;
            for (var i = 0; i < files.Count; i++)
                if (!string.Equals(FileIds[i], files[i].Id, StringComparison.Ordinal)) return false;
            return true;
        }
    }

    private static readonly ConditionalWeakTable<object, CheckedState> Checked = new();

    /// <summary>Logs one hint to the mod's log when a <c>config.*</c> key in its locale files matches no registered setting
    /// of the mod (a typo in the path, case, config file prefix or option name, or a setting path written without
    /// <c>.name</c>). Checked once per loaded locale tables and set of registered configs; unrelated <c>config.*</c> keys a
    /// mod uses with <see cref="Mod.Text"/> are left alone.</summary>
    internal static void CheckUnused(IReadOnlyList<ConfigFile> files)
    {
        if (files.Count == 0) return;
        try
        {
            var owner = files[0].Owner;
            if (owner is not { Alive: true, Locale.HasConfigTexts: true }) return;
            for (var i = 1; i < files.Count; i++)
                if (!ReferenceEquals(files[i].Owner, owner)) return;
            var (token, keys) = owner.Locale.ConfigKeysInfo;
            if (keys.Length == 0) return;
            if (Checked.TryGetValue(token, out var seen) && seen.Same(files)) return;

            var valid = new HashSet<string>(StringComparer.Ordinal);
            var bare = new HashSet<string>(StringComparer.Ordinal);
            var ids = new string[files.Count];
            for (var i = 0; i < files.Count; i++)
            {
                var f = files[i];
                ids[i] = f.Id;
                var file = FileOf(f);
                var filePrefix = file.Length > 0 ? ModLocale.ConfigPrefix + file + "/" : null;
                if (filePrefix is not null) valid.Add(filePrefix + "name");
                foreach (var e in f.Entries)
                {
                    AddPath(valid, bare, ModLocale.ConfigPrefix, e);
                    if (filePrefix is not null) AddPath(valid, bare, filePrefix, e);
                }
            }
            lock (Checked)
            {
                if (Checked.TryGetValue(token, out seen) && seen.Same(files)) return;
                Checked.AddOrUpdate(token, new CheckedState(ids));
            }

            List<string>? unmatched = null;
            foreach (var key in keys)
                if (!valid.Contains(key) && LooksLikeSettingKey(key, bare))
                    (unmatched ??= []).Add(ModLocale.CleanSettingText(key, singleLine: true) ?? "…");
            if (unmatched is not { Count: > 0 }) return;

            var shown = unmatched.Count <= 5
                ? string.Join(", ", unmatched)
                : $"{string.Join(", ", unmatched.Take(5))} and {unmatched.Count - 5} more";
            owner.Log.Write(LogLevel.Info,
                $"settings texts in locales/: {unmatched.Count} key(s) match no setting ({shown}); check the path's case, config file prefix and .name / .description / .options.<Option>");
        }
        catch (Exception) { }  // a mod unloading or an unreadable config: never fail the form
    }

    private static void AddPath(HashSet<string> valid, HashSet<string> bare, string prefix, ConfigEntry e)
    {
        var path = e.Path;
        bare.Add(prefix + path);
        valid.Add(prefix + path + ".name");
        valid.Add(prefix + path + ".description");
        foreach (var opt in e.Options) valid.Add(prefix + path + ".options." + opt);
        AddStars(bare, prefix, path, "");
        AddStars(valid, prefix, path, ".name");
        AddStars(valid, prefix, path, ".description");
        foreach (var opt in e.Options) AddStars(valid, prefix, path, ".options." + opt);
        for (var dot = path.IndexOf('.'); dot > 0; dot = path.IndexOf('.', dot + 1))
        {
            var sec = path[..dot];
            bare.Add(prefix + sec);
            valid.Add(prefix + sec + ".name");
            valid.Add(prefix + sec + ".description");
            AddStars(bare, prefix, sec, "");
            AddStars(valid, prefix, sec, ".name");
            AddStars(valid, prefix, sec, ".description");
        }
    }

    private static bool LooksLikeSettingKey(string key, HashSet<string> bare) =>
        key.EndsWith(".name", StringComparison.Ordinal) ||
        key.EndsWith(".description", StringComparison.Ordinal) ||
        key.EndsWith("/name", StringComparison.Ordinal) ||
        key.Contains(".options.", StringComparison.Ordinal) ||
        key.IndexOf('/', ModLocale.ConfigPrefix.Length) >= 0 ||
        bare.Contains(key);
}
