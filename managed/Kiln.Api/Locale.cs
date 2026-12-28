// SPDX-License-Identifier: MIT
// Mod localisation (ShroudForge's locales/*.json, i18n.get and locale(); Enshwick's texts per language and language()). A
// mod ships its strings in <mod folder>/locales/<language>.json; Mod.Text(key, args) answers in the language of the game,
// falling back to the language's main variety and then to English. A dedicated server answers in English. Usage:
// docs/kiln/modding/lifecycle.md.
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Kiln;

/// <summary>
/// A mod's strings in the languages it ships: one JSON file per language in <c>locales/</c> beside <c>kiln.mod.json</c>
/// (<c>en.json</c>, <c>de.json</c>, <c>pt-BR.json</c>). Get it as <see cref="ModContext.Locale"/>; <see cref="Mod.Text"/>
/// is the short way to ask.
/// </summary>
/// <remarks>
/// <para>File format: one JSON object (comments and trailing commas are fine). Values are strings. A nested object makes
/// dotted keys: <c>{ "shop": { "buy": "Buy" } }</c> is <c>shop.buy</c>. Placeholders are <c>{0}</c> (the first argument),
/// <c>{name}</c> (a named value, see <see cref="Get"/>) and <c>{count:N0}</c> (a format for numbers). <c>{{</c> and <c>}}</c>
/// write a brace.</para>
/// <para>Which text answers: the file of the game's language (<see cref="Game.Language"/>, "de-de"), then of its main
/// variety ("de"), then <c>en</c>. A few regional languages look in a closer relative first (<see cref="LookupOrder"/>).
/// A key no file has comes back as the key itself, so a missing text shows up on screen, and is logged once.</para>
/// <para>Any thread. The files are read when first needed and again on <see cref="Reload"/> or a mod reload.</para>
/// </remarks>
public sealed class ModLocale
{
    /// <summary>The language every other falls back to.</summary>
    public const string Fallback = "en";

    /// <summary>A locale file larger than this is not read (logged): texts, not data.</summary>
    public const int MaxFileBytes = 1 << 20;

    private const int MaxFiles = 64, MaxReported = 256;

    private static readonly Regex Tag = new("^[a-z]{2,3}(-[a-z0-9]{2,8})*$", RegexOptions.CultureInvariant);

    private readonly string _modId;
    private readonly string _directory;
    private readonly Logger? _log;
    private readonly ModFiles? _files;
    private readonly object _lock = new();
    private readonly HashSet<string> _reported = new(StringComparer.Ordinal);
    private volatile Tables? _tables;
    private static long _revision;

    /// <summary>Counts every <see cref="Reload"/> of any mod's locale files (any thread): Kiln.Ui's Settings page reads
    /// open forms and directory rows again at once instead of waiting for its next refresh tick.</summary>
    internal static long Revision => Interlocked.Read(ref _revision);

    internal ModLocale(string modId, string directory, Logger? log, ModFiles? files = null)
    {
        _modId = modId;
        _directory = directory;
        _log = log;
        _files = files;
    }

    /// <summary>The <c>locales</c> folder (it need not exist).</summary>
    public string Directory => _directory;

    /// <summary>The languages that have a file, as lower-case tags ("de", "pt-br"), sorted.</summary>
    public IReadOnlyList<string> Languages => Load().Languages;

    /// <summary>Every key any file has, sorted.</summary>
    public IReadOnlyList<string> Keys => Load().Keys;

    /// <summary>The text of <paramref name="key"/> in the language of the game (<see cref="Game.Language"/>), with its
    /// placeholders filled. <paramref name="args"/>: values for <c>{0}</c>, <c>{1}</c>; or one dictionary
    /// (<c>IReadOnlyDictionary&lt;string, object?&gt;</c>) or one object (<c>new { count = 3 }</c>) for <c>{count}</c>.
    /// A placeholder without a value stays as written.</summary>
    public string Get(string key, params object?[] args) => GetIn(Game.Language, key, args);

    /// <summary>Like <see cref="Get"/> for another language, e.g. one a player chose in your own settings.</summary>
    public string GetIn(string language, string key, params object?[] args)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (TryGetRaw(language, key, out var text)) return args.Length == 0 && text.IndexOf('{') < 0 && text.IndexOf('}') < 0 ? text : Fill(text, args);
        Report(key, language);
        return key;
    }

    /// <summary>The text of <paramref name="key"/> in the language of the game, placeholders as written. False when no
    /// file has it.</summary>
    public bool TryGet(string key, out string text) => TryGetRaw(Game.Language, key, out text);

    /// <summary>Some file in the game language's lookup order has <paramref name="key"/>.</summary>
    public bool Has(string key) => TryGetRaw(Game.Language, key, out _);

    /// <summary>Keys under this prefix are a mod's settings in the player's language (Kiln.Ui's Settings page,
    /// docs/kiln/config.md "Settings in the player's language").</summary>
    internal const string ConfigPrefix = "config.";

    /// <summary>Some file has a <c>config.*.&lt;setting&gt;</c> text, for a setting in every section.</summary>
    internal bool HasStarTexts => Load().StarTexts;

    /// <summary>Some file has a key under <see cref="ConfigPrefix"/>.</summary>
    internal bool HasConfigTexts => Load().ConfigTexts;

    /// <summary>The loaded tables token and every <c>config.*</c> key across all locale files (empty when none).</summary>
    internal (object Token, string[] Keys) ConfigKeysInfo
    {
        get
        {
            var t = Load();
            return (t, t.ConfigKeys);
        }
    }

    /// <summary>The Settings page: the text of <paramref name="key"/> as <see cref="GetIn"/> gives it, but a text left blank
    /// counts as missing and a key no file has is false and not logged: the page has words of its own then.
    /// <paramref name="general"/>: a second key, asked in each language after the first, before the next language is.
    /// <paramref name="stars"/>: more keys, asked in their order after those two, also before the next language.
    /// <paramref name="singleLine"/>: line breaks and tabs become single spaces (for labels, options and captions;
    /// descriptions keep line breaks).</summary>
    internal bool TryGetIn(string language, string key, string? general, out string text, bool singleLine = false,
        IReadOnlyList<string>? stars = null)
    {
        var t = Load();
        foreach (var tag in t.Chain(language))
            if (t.ByLanguage.TryGetValue(tag, out var table) &&
                (Clean(table, key, singleLine) ?? (general is null ? null : Clean(table, general, singleLine)) ?? Star(table)) is { } clean)
            {
                text = clean.IndexOf('{') < 0 && clean.IndexOf('}') < 0 ? clean : Fill(clean, []);
                return true;
            }
        text = "";
        return false;

        string? Star(Dictionary<string, string> table)
        {
            if (stars is null) return null;
            foreach (var star in stars)
                if (Clean(table, star, singleLine) is { } found) return found;
            return null;
        }
    }

    private static string? Clean(Dictionary<string, string> table, string key, bool singleLine) =>
        table.TryGetValue(key, out var raw) ? CleanSettingText(raw, singleLine) : null;

    // A locale file can be a megabyte. Bound the work of filling, measuring and wrapping one setting, including
    // repeated wildcard texts. Oversize translations fall through to the next language, like a blank translation.
    internal static string? CleanSettingText(string raw, bool singleLine)
    {
        if (raw.Length == 0 || raw.Length > (singleLine ? 1024 : 4096)) return null;
        static bool Direction(char c) => c is '\u061c' or '\u200e' or '\u200f' or >= '\u202a' and <= '\u202e' or >= '\u2066' and <= '\u2069';
        static bool Separator(char c) => c is '\u0085' or '\u2028' or '\u2029';
        var dirty = char.IsWhiteSpace(raw[0]) || char.IsWhiteSpace(raw[^1]);
        if (!dirty)
            for (var i = 0; i < raw.Length; i++)
                if (char.IsControl(raw[i]) || Direction(raw[i]) || Separator(raw[i])) { dirty = true; break; }
        if (!dirty) return raw;
        var sb = new StringBuilder(raw.Length);
        var space = false;
        for (var i = 0; i < raw.Length; i++)
        {
            var c = raw[i];
            if (Direction(c)) continue;
            if (Separator(c)) c = '\n';
            if (singleLine)
            {
                if (c is '\r' or '\n' or '\t' or ' ')
                {
                    if (sb.Length > 0 && !space) { sb.Append(' '); space = true; }
                }
                else if (!char.IsControl(c))
                {
                    sb.Append(c);
                    space = false;
                }
            }
            else if (c == '\r')
            {
                if (i + 1 < raw.Length && raw[i + 1] == '\n') i++;
                sb.Append('\n');
            }
            else if (c == '\n') sb.Append('\n');
            else if (c == '\t') sb.Append(' ');
            else if (!char.IsControl(c)) sb.Append(c);
        }
        var s = sb.ToString().Trim();
        return s.Length > 0 ? s : null;
    }

    /// <summary>The keys the English file has that <paramref name="language"/> has no text for in its own files: its file
    /// and its main variety's ("de-at" and "de"), without English. A language without a file is owed every key; English
    /// is owed none. What a translator still has to do; the lint rule KL212 reports the same.</summary>
    public IReadOnlyList<string> Missing(string language)
    {
        var t = Load();
        if (!t.ByLanguage.TryGetValue(Fallback, out var english)) return [];
        var tag = Normalize(language);
        if (tag == Fallback || tag.StartsWith("en-", StringComparison.Ordinal)) return [];  // English itself
        var own = LookupOrder(tag).Where(x => x is not (Fallback or "en-us")).ToArray();
        return english.Keys.Where(k => !own.Any(x => t.ByLanguage.TryGetValue(x, out var table) && table.ContainsKey(k)))
            .Order(StringComparer.Ordinal).ToArray();
    }

    /// <summary>Reads the files again.</summary>
    public void Reload()
    {
        lock (_lock) _reported.Clear();
        _tables = null;
        Load();
        Interlocked.Increment(ref _revision);
    }

    /// <summary>The language tags tried for <paramref name="language"/>, in order: the language itself, its closest
    /// relatives, its main variety, English. "de-de" gives <c>de-de, de, en, en-us</c>; "es-mx" gives
    /// <c>es-mx, es-419, es, en, en-us</c>; "nb-no" gives <c>nb-no, nb, no, en, en-us</c>.</summary>
    public static IReadOnlyList<string> LookupOrder(string language)
    {
        var l = Normalize(language);
        var chain = new List<string>(6);
        void Add(string t)
        {
            if (!chain.Contains(t)) chain.Add(t);
        }
        Add(l);
        var dash = l.IndexOf('-');
        var primary = dash > 0 ? l[..dash] : l;
        if (l is "es-mx") Add("es-419");  // Latin American Spanish before Spain's
        Add(primary);
        if (primary is "nb") Add("no");  // Norwegian has two codes in the game
        else if (primary is "no") Add("nb");
        Add(Fallback);
        Add("en-us");
        return chain;
    }

    /// <summary>"pt_BR", "PT-br" and " pt-br " are all "pt-br". Empty gives "en-us".</summary>
    public static string Normalize(string? language)
    {
        var s = (language ?? "").Trim().Replace('_', '-').ToLowerInvariant();
        return s.Length == 0 ? "en-us" : s;
    }

    // ---------------------------------------------------------------------------------------------- internals ----

    internal static ModLocale Of(ModContext mod) => new(mod.Info.Id, mod.Info.Directory.Length == 0 ? "" : System.IO.Path.Combine(mod.Info.Directory, "locales"),
        mod.Log, mod.Files.IsPackage ? mod.Files : null); // folder locales keep their existing filesystem/link behaviour

    private bool TryGetRaw(string language, string key, out string text)
    {
        var t = Load();
        foreach (var tag in t.Chain(language))
            if (t.ByLanguage.TryGetValue(tag, out var table) && table.TryGetValue(key, out text!)) return true;
        text = "";
        return false;
    }

    private void Report(string key, string language)
    {
        lock (_lock)
            if (_reported.Count >= MaxReported || !_reported.Add(key)) return;
        var t = Load();
        var why = t.Languages.Length == 0 ? $"the mod has no locales/*.json ({_directory})" : $"no file of {string.Join(", ", ModLocale.LookupOrder(language))} has it (files: {string.Join(", ", t.Languages)})";
        Write(LogLevel.Warn, $"text '{key}' of mod {_modId}: {why}; showing the key");
    }

    private void Write(LogLevel level, string text)
    {
        if (_log is not null) _log.Write(level, text);
        else Backend.Current.Log(0, level, text);
    }

    private Tables Load()
    {
        if (_tables is { } have) return have;
        lock (_lock)
        {
            if (_tables is { } again) return again;
            return _tables = Read();
        }
    }

    private Tables Read()
    {
        var by = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        try
        {
            var files = _files is not null ? _files.Enumerate("locales").Where(p => p.EndsWith(".json", StringComparison.OrdinalIgnoreCase) && !p["locales/".Length..].Contains('/'))
                : _directory.Length > 0 && System.IO.Directory.Exists(_directory) ? System.IO.Directory.EnumerateFiles(_directory, "*.json").Order(StringComparer.Ordinal) : [];
            foreach (var file in files)
                {
                    if (by.Count >= MaxFiles)
                    {
                        Write(LogLevel.Warn, $"locales of mod {_modId}: more than {MaxFiles} files; the rest are ignored");
                        break;
                    }
                    var tag = Normalize(System.IO.Path.GetFileNameWithoutExtension(file));
                    if (!Tag.IsMatch(tag))
                    {
                        Write(LogLevel.Warn, $"locale file {System.IO.Path.GetFileName(file)} of mod {_modId}: the name must be a language tag (en, de, pt-BR); ignored");
                        continue;
                    }
                    if (by.ContainsKey(tag))
                    {
                        Write(LogLevel.Warn, $"locale file {System.IO.Path.GetFileName(file)} of mod {_modId}: the language {tag} has a file already; ignored");
                        continue;
                    }
                    var table = ReadFile(file);
                    if (table is not null) by[tag] = table;
                }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Write(LogLevel.Warn, $"locales of mod {_modId} ({_directory}) cannot be read: {e.Message}");
        }
        return new Tables(by);
    }

    private Dictionary<string, string>? ReadFile(string file)
    {
        var name = System.IO.Path.GetFileName(file);
        try
        {
            byte[]? bytes = null;
            if (_files is not null)
            {
                using var input = _files.Open(file);
                var buffer = new byte[MaxFileBytes + 1];
                var n = 0;
                while (n < buffer.Length && input.Read(buffer.AsSpan(n)) is var read && read > 0) n += read;
                bytes = buffer[..n];
            }
            if ((bytes?.Length ?? new FileInfo(file).Length) > MaxFileBytes)
            {
                Write(LogLevel.Warn, $"locale file {name} of mod {_modId} is larger than {MaxFileBytes / 1024} KiB; ignored");
                return null;
            }
            string text;
            if (bytes is null) text = File.ReadAllText(file, Encoding.UTF8);
            else
            {
                using var reader = new StreamReader(new MemoryStream(bytes), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                text = reader.ReadToEnd();
            }
            using var doc = JsonDocument.Parse(text, ConfigSchema.ReadOptions);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                Write(LogLevel.Warn, $"locale file {name} of mod {_modId} must hold one {{ ... }} object; ignored");
                return null;
            }
            var table = new Dictionary<string, string>(StringComparer.Ordinal);
            Flatten(doc.RootElement, "", table, key => Write(LogLevel.Warn, $"locale file {name} of mod {_modId}: '{key}' is not a text; ignored"));
            return table;
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            Write(LogLevel.Warn, $"locale file {name} of mod {_modId} cannot be read: {e.Message}; ignored");
            return null;
        }
    }

    private static void Flatten(JsonElement obj, string prefix, Dictionary<string, string> into, Action<string> notText)
    {
        foreach (var p in obj.EnumerateObject())
        {
            var key = prefix.Length == 0 ? p.Name : prefix + "." + p.Name;
            switch (p.Value.ValueKind)
            {
                case JsonValueKind.String:
                    into[key] = p.Value.GetString() ?? "";
                    break;
                case JsonValueKind.Object:
                    Flatten(p.Value, key, into, notText);
                    break;
                case JsonValueKind.Number:
                case JsonValueKind.True:
                case JsonValueKind.False:
                    into[key] = p.Value.ToString();
                    break;
                default:
                    notText(key);
                    break;
            }
        }
    }

    /// <summary>Kiln's own texts (<see cref="KilnText"/>): the table of one language as its file was read (dotted keys),
    /// or null when no file has <paramref name="language"/> exactly.</summary>
    internal IReadOnlyDictionary<string, string>? TableOf(string language) =>
        Load().ByLanguage.TryGetValue(Normalize(language), out var table) ? table : null;

    /// <summary>Kiln's own texts: one locale file's text (the same format as a file in <c>locales/</c>) as a table of
    /// dotted keys; null when it is not one JSON object. <paramref name="warn"/> hears what was skipped and why.</summary>
    internal static Dictionary<string, string>? ParseText(string json, Action<string> warn)
    {
        try
        {
            using var doc = JsonDocument.Parse(json, ConfigSchema.ReadOptions);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                warn("it must hold one { ... } object");
                return null;
            }
            var table = new Dictionary<string, string>(StringComparer.Ordinal);
            Flatten(doc.RootElement, "", table, key => warn($"'{key}' is not a text; ignored"));
            return table;
        }
        catch (JsonException e)
        {
            warn(e.Message);
            return null;
        }
    }

    /// <summary>Fills <c>{0}</c>, <c>{name}</c>, <c>{name:format}</c>; <c>{{</c> and <c>}}</c> are braces.</summary>
    internal static string Fill(string template, object?[] args)
    {
        var sb = new StringBuilder(template.Length + 16);
        for (var i = 0; i < template.Length; i++)
        {
            var c = template[i];
            if (c == '{' && i + 1 < template.Length && template[i + 1] == '{')
            {
                sb.Append('{');
                i++;
            }
            else if (c == '}' && i + 1 < template.Length && template[i + 1] == '}')
            {
                sb.Append('}');
                i++;
            }
            else if (c == '{' && template.IndexOf('}', i + 1) is var end and > 0)
            {
                var token = template.AsSpan(i + 1, end - i - 1);
                var colon = token.IndexOf(':');
                var name = (colon >= 0 ? token[..colon] : token).Trim().ToString();
                var spec = colon >= 0 ? token[(colon + 1)..].ToString() : null;
                if (name.Length > 0 && TryValue(name, args, out var value) && Text(value, spec) is { } filled) sb.Append(filled);
                else sb.Append(template, i, end - i + 1);
                i = end;
            }
            else sb.Append(c);
        }
        return sb.ToString();
    }

    // A bad format in a translation ("{0:Q}") or a value whose ToString throws must not throw out of Mod.Text (it runs in
    // a mod's tick): the value is written without the format, or the placeholder stays as written.
    private static string? Text(object? v, string? spec)
    {
        try
        {
            return v switch
            {
                null => "",
                IFormattable f => f.ToString(spec, CultureInfo.InvariantCulture),
                _ => v.ToString() ?? "",
            };
        }
        catch (FormatException) when (spec is not null)
        {
            return Text(v, null);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static bool TryValue(string name, object?[] args, out object? value)
    {
        value = null;
        if (name.All(char.IsAsciiDigit))
        {
            if (!int.TryParse(name, CultureInfo.InvariantCulture, out var n) || n >= args.Length) return false;
            value = args[n];
            return true;
        }
        if (args.Length != 1 || args[0] is null) return false;
        switch (args[0])
        {
            case IReadOnlyDictionary<string, object?> ro:
                foreach (var (k, v) in ro)
                    if (string.Equals(k, name, StringComparison.OrdinalIgnoreCase))
                    {
                        value = v;
                        return true;
                    }
                return false;
            case IDictionary<string, object?> rw:
                foreach (var (k, v) in rw)
                    if (string.Equals(k, name, StringComparison.OrdinalIgnoreCase))
                    {
                        value = v;
                        return true;
                    }
                return false;
            case string or IFormattable:
                return false;
            default:
            {
                // an object's property: new { count = 3 }. No cache: a static one would pin a mod's types.
                var p = args[0]!.GetType().GetProperty(name, System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.IgnoreCase);
                if (p is null || p.GetIndexParameters().Length > 0 || p.GetMethod is null) return false;
                try
                {
                    value = p.GetValue(args[0]);
                }
                catch (Exception)
                {
                    return false;  // the getter threw: the placeholder stays as written
                }
                return true;
            }
        }
    }

    private sealed class Tables
    {
        private readonly Dictionary<string, string[]> _chains = new(StringComparer.Ordinal);

        internal Tables(Dictionary<string, Dictionary<string, string>> byLanguage)
        {
            ByLanguage = byLanguage;
            Languages = byLanguage.Keys.Order(StringComparer.Ordinal).ToArray();
            Keys = byLanguage.Values.SelectMany(t => t.Keys).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            ConfigKeys = Keys.Where(k => k.StartsWith(ConfigPrefix, StringComparison.Ordinal)).ToArray();
            StarTexts = ConfigKeys.Any(k => k.StartsWith(ConfigPrefix + "*.", StringComparison.Ordinal) || k.Contains("/*.", StringComparison.Ordinal));
        }

        internal Dictionary<string, Dictionary<string, string>> ByLanguage { get; }
        internal string[] Languages { get; }
        internal string[] Keys { get; }
        internal string[] ConfigKeys { get; }
        internal bool ConfigTexts => ConfigKeys.Length > 0;
        internal bool StarTexts { get; }

        internal string[] Chain(string language)
        {
            var l = Normalize(language);
            lock (_chains)
            {
                if (!_chains.TryGetValue(l, out var chain))
                {
                    if (_chains.Count > 64) _chains.Clear();  // a language per call would be a bug of the caller's
                    _chains[l] = chain = LookupOrder(l).ToArray();
                }
                return chain;
            }
        }
    }
}

/// <summary>Where the game's language comes from.</summary>
internal static class GameLanguageSource
{
    /// <summary>Tests: what the game would say.</summary>
    internal static Func<string?>? Override;

    private static Func<string>? _client;
    private static bool _clientTried;

    /// <summary>"en-us" on a dedicated server (and in a client that cannot say); on a client the language of the game's texts
    /// as kiln.ui reads it from the game (Kiln.Ui's <c>GameLanguage.Current</c>, "de-de"). The client's value is read through
    /// reflection, so a mod that never loads Kiln.Ui does not load it for this.</summary>
    internal static string Current()
    {
        if (Override is { } o) return ModLocale.Normalize(o());
        if (Mods.Side != ModSide.Client) return "en-us";
        if (!_clientTried)
        {
            _clientTried = true;
            try
            {
                var p = Type.GetType("Kiln.GameLanguage, Kiln.Ui")?.GetProperty("Current", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
                if (p?.GetGetMethod() is { } getter) _client = getter.CreateDelegate<Func<string>>();
            }
            catch (Exception e)
            {
                Backend.Current.Log(0, LogLevel.Warn, $"the game's language is not available: {e.Message}; mod texts use English");
            }
        }
        try
        {
            return _client is { } read ? ModLocale.Normalize(read()) : "en-us";
        }
        catch (Exception)
        {
            return "en-us";
        }
    }

    internal static void ResetForTests()
    {
        Override = null;
        _client = null;
        _clientTried = false;
    }
}
