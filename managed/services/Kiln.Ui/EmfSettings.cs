// SPDX-License-Identifier: MIT
// EMF mods' own settings on the Kiln menu's Settings page (docs/kiln/emf.md "Settings", docs/kiln/kiln-menu.md "Settings").
// kiln-emf writes what each loaded EMF mod declares to <configDir>/.schema/emf/<id>.json (native/plugins/emf/src/settings.cpp
// settings_write_schema; docs/kiln/launcher/contracts.md 5.5) and keeps the values in <configDir>/emf/<id>.ini. This file
// reads both into the form's fields (EmfSchema, EmfSettingFields). A change goes one of two ways while the game runs.
// With kiln-emf's private service "kiln.emf.settings" (EmfSettingsService.cs): `set` on the writer thread, the answer's code
// in the player's words, and the values read from kiln-emf itself whenever the service's generation moves (no ini file, no
// pending value that times out: only what is being sent shows in place of the value). Without it (an older kiln-emf): its
// console command `set <mod> <key> <value>`, appended to <game>/emf/commands.txt (commands.cpp; taken every 500 ms while a
// server world steps, that is a world this player hosts); kiln-emf writes the ini itself after a successful set, and until
// then the value just sent shows (EmfSettingsStore).
// Threads: the page asks on the render thread and never reads a file there: the schema (and without the service the ini) is
// read on a worker at most once a second per mod (as EmfSwitchUi does); a change is sent by one writer thread.
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Kiln;

/// <summary>How a setting's value is edited here, from its EMF type: bool a switch, a number with a range a slider, a choice
/// or a select a drop-down, anything else (keys, colours, texts, numbers without a range) a text.</summary>
internal sealed record EmfSettingDef
{
    /// <summary>The key in the ini and in `set` (the schema's path without "&lt;id&gt;.").</summary>
    public required string Key { get; init; }

    /// <summary>EMF's type: bool, int, float, slider, choice, select, keybind, color or text.</summary>
    public required string EmfType { get; init; }

    public string Label { get; init; } = "";
    public string? Help { get; init; }
    public string? Group { get; init; }

    /// <summary>The default in stored form (1/0, a number, a choice's index, a select's option, #rrggbb, a key name).</summary>
    public string Default { get; init; } = "";

    public bool RequiresRestart { get; init; }

    /// <summary>A keybind that acts on its own object (mod.json "shared": true): the Keys page never counts it as a clash.</summary>
    public bool Shared { get; init; }

    public double? Min { get; init; }
    public double? Max { get; init; }
    public double? Step { get; init; }

    /// <summary>The numbers are whole (the schema's type "int").</summary>
    public bool Whole { get; init; }

    /// <summary>A choice's labels; its stored value is the index.</summary>
    public IReadOnlyList<string> Choices { get; init; } = [];

    /// <summary>A select's options: the stored value and its label.</summary>
    public IReadOnlyList<SettingChoice> Options { get; init; } = [];

    public int MaxLength { get; init; } = 256;

    public SettingControl Control => EmfType switch
    {
        "bool" => SettingControl.Toggle,
        "int" or "float" or "slider" when Min is { } lo && Max is { } hi && hi > lo && (!Whole || hi - lo <= 100_000) => SettingControl.Slider,
        "choice" when Choices.Count > 0 => SettingControl.Choice,
        "select" when Options.Count > 0 => SettingControl.Choice,
        _ => SettingControl.Text,
    };

    /// <summary>The picker's choices: a choice's indices with its labels, or a select's options.</summary>
    internal IReadOnlyList<SettingChoice> Pickable => EmfType == "choice"
        ? Choices.Select((c, i) => new SettingChoice(i.ToString(CultureInfo.InvariantCulture), c)).ToArray()
        : Options;

    internal bool IsNumber => EmfType is "int" or "float" or "slider";
}

/// <summary>One EMF mod's settings: what its schema declares and the values its ini has (stored form, any key's case).</summary>
internal sealed record EmfModSettings(string Id, string Name, IReadOnlyList<EmfSettingDef> Defs, IReadOnlyDictionary<string, string> Values,
    long ReadAtMs, string Kind = "", uint Gen = 0);

/// <summary>A schema file read: the mod's name and its settings (never `enabled`: the Mods page owns that switch). Kind: the file's
/// "kind" ("client", "server" or "common": the mod's side, "common" for both and for none given).</summary>
internal sealed record EmfSchema(string Name, IReadOnlyList<EmfSettingDef> Defs, string Kind = "")
{
    public const int MaxBytes = 1 << 20;

    // a key as kiln-emf takes it (settings.cpp parse_def): 1-48 of A-Z a-z 0-9 _ . -
    internal static bool ValidKey(string key) =>
        key.Length is > 0 and <= 48 && key.All(c => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '_' or '.' or '-');

    /// <summary>The settings of the schema <paramref name="json"/> of mod <paramref name="id"/>; null when it is no schema of this
    /// mod (not JSON, another format or id, no entries). Entries it cannot use are left out. Never throws.</summary>
    public static EmfSchema? Parse(string id, ReadOnlySpan<byte> json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json.ToArray(), new JsonDocumentOptions { MaxDepth = 16, AllowTrailingCommas = true });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (Num(root, "format") is { } format && format != 1) return null;
            if (Str(root, "id") is { } sid && !string.Equals(sid, id, StringComparison.OrdinalIgnoreCase)) return null;
            if (!root.TryGetProperty("entries", out var entries) || entries.ValueKind != JsonValueKind.Array) return null;
            var defs = new List<EmfSettingDef>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var e in entries.EnumerateArray())
            {
                if (defs.Count >= 512) break;
                if (e.ValueKind != JsonValueKind.Object || Def(id, e) is not { } d || !seen.Add(d.Key)) continue;
                defs.Add(d);
            }
            return new EmfSchema(Str(root, "name") is { Length: > 0 } name ? name : id, defs, Str(root, "kind")?.ToLowerInvariant() ?? "");
        }
        catch (Exception)  // a half-written or odd file is no schema: the mod has no settings to show
        {
            return null;
        }
    }

    private static string? Str(JsonElement o, string name) =>
        o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static double? Num(JsonElement o, string name) =>
        o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d) && double.IsFinite(d) ? d : null;

    private static List<string> Strings(JsonElement o, string name)
    {
        var l = new List<string>();
        if (o.TryGetProperty(name, out var a) && a.ValueKind == JsonValueKind.Array)
            foreach (var x in a.EnumerateArray())
                if (x.ValueKind == JsonValueKind.String && x.GetString() is { } s) l.Add(s);
        return l;
    }

    private static EmfSettingDef? Def(string id, JsonElement e)
    {
        if (Str(e, "path") is not { } path || !path.StartsWith(id + ".", StringComparison.OrdinalIgnoreCase)) return null;
        var key = path[(id.Length + 1)..];
        if (string.Equals(key, "enabled", StringComparison.OrdinalIgnoreCase) || !ValidKey(key)) return null;
        var kind = Str(e, "type")?.ToLowerInvariant();
        var type = Str(e, "emfType")?.ToLowerInvariant() ?? kind switch { "bool" => "bool", "int" => "int", "float" => "float", "enum" => "select", _ => "text" };
        if (type == "key") type = "keybind";
        var whole = kind == "int" || type is "int" or "choice";
        var labels = Strings(e, "optionLabels");
        var options = Strings(e, "options").Select((o, i) => new SettingChoice(o, i < labels.Count ? labels[i] : o)).ToArray();
        var choices = Strings(e, "choices");
        if (type == "choice" && choices.Count == 0 || type == "select" && options.Length == 0) return null;  // kiln-emf refuses such a mod's entry too
        var comment = Str(e, "comment");
        var help = Str(e, "help") is { Length: > 0 } h ? h
            : comment is not null && comment.IndexOf(": ", StringComparison.Ordinal) is var at and >= 0 && at + 2 < comment.Length ? comment[(at + 2)..] : null;
        double? min = Num(e, "min"), max = Num(e, "max");
        return new EmfSettingDef
        {
            Key = key, EmfType = type, Label = Str(e, "label") is { Length: > 0 } label ? label : SettingsText.Humanize(key),
            Help = help, Group = Str(e, "group") is { Length: > 0 } g ? g : null,
            Shared = type == "keybind" && e.TryGetProperty("shared", out var sh) && sh.ValueKind == JsonValueKind.True,
            Default = DefaultOf(e, type, whole, min, options), RequiresRestart = e.TryGetProperty("requiresRestart", out var r) && r.ValueKind == JsonValueKind.True,
            Min = min, Max = max, Step = Num(e, "step") is { } st && st > 0 ? st : null, Whole = whole, Choices = choices, Options = options,
            MaxLength = Num(e, "maxLength") is { } ml ? (int)Math.Clamp(ml, 1, 256) : 256,
        };
    }

    // the default in stored form (settings.cpp parse_def's rules when the schema has none)
    private static string DefaultOf(JsonElement e, string type, bool whole, double? min, IReadOnlyList<SettingChoice> options)
    {
        if (e.TryGetProperty("default", out var d))
            switch (d.ValueKind)
            {
                case JsonValueKind.True: return "1";
                case JsonValueKind.False: return "0";
                case JsonValueKind.Number when d.TryGetDouble(out var n) && double.IsFinite(n): return EmfSettingRules.Format(n, whole);
                case JsonValueKind.String: return d.GetString() ?? "";
            }
        return type switch
        {
            "bool" or "choice" => "0",
            "int" or "float" or "slider" => EmfSettingRules.Format(min ?? 0, whole),
            "select" when options.Count > 0 => options[0].Value,
            _ => "",
        };
    }
}

/// <summary>What a value may be, as kiln-emf checks it (settings.cpp normalize), so a refusal is said here before a command is sent.</summary>
internal static class EmfSettingRules
{
    /// <summary>A number in stored form: whole numbers plain, others with at most ten significant digits.</summary>
    public static string Format(double v, bool whole) =>
        whole ? ((long)Math.Round(v, MidpointRounding.AwayFromZero)).ToString(CultureInfo.InvariantCulture) : v.ToString("G10", CultureInfo.InvariantCulture);

    internal static bool? Bool(string? s) => s?.Trim().ToLowerInvariant() switch
    {
        "1" or "true" or "yes" or "on" => true,
        "0" or "false" or "no" or "off" => false,
        _ => null,
    };

    internal static double? Number(string? s) =>
        double.TryParse(s?.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && double.IsFinite(v) ? v : null;

    /// <summary>The value the form's picker gives (bool, double, string) in stored form; false and the reason (plain words)
    /// when kiln-emf would refuse it or it cannot be sent as a command line. <paramref name="viaCommand"/> false: the value goes
    /// to kiln.emf.settings, which takes a text as it is (quotes, runs of spaces) and checks it itself.</summary>
    public static bool TryStore(EmfSettingDef d, object? value, out string stored, out string why, bool viaCommand = true)
    {
        (stored, why) = ("", "");
        // a line break would start a second command (a number's parser would shrug it off as white space)
        if (value is string raw && raw.AsSpan().ContainsAny('\r', '\n')) return Refuse(out why, "why_breaks");
        switch (d.Control)
        {
            case SettingControl.Toggle:
                if (value is not bool b) return Refuse(out why, "why_switch");
                stored = b ? "1" : "0";
                return true;
            case SettingControl.Slider:
                return TryNumber(d, value, out stored, out why);
            case SettingControl.Choice when d.EmfType == "choice":
            {
                var n = value switch { string s => Number(s), double x => x, int i => i, _ => null };
                if (n is not { } idx || idx != Math.Floor(idx) || idx < 0 || idx >= d.Choices.Count) return Refuse(out why, "why_choice");
                stored = ((long)idx).ToString(CultureInfo.InvariantCulture);
                return true;
            }
            case SettingControl.Choice:
                if (value is not string o || !d.Options.Any(x => x.Value == o)) return Refuse(out why, "why_option");
                stored = o;
                return true;
        }
        if (d.IsNumber) return TryNumber(d, value is string t ? (object?)Number(t) : value, out stored, out why);
        if (value is not string text) return Refuse(out why, "why_text");
        if (!viaCommand)
        {
            (stored, why) = (text, "");
            return true;
        }
        return TryText(d, text, out stored, out why);
    }

    // the reason in the player's language (a key under emf.settings)
    private static bool Refuse(out string why, string key, params (string Name, object? Value)[] values)
    {
        why = KilnText.T("emf.settings." + key, values);
        return false;
    }

    private static bool TryNumber(EmfSettingDef d, object? value, out string stored, out string why)
    {
        stored = "";
        var v = value switch { double n => n, float f => f, int i => i, long l => l, string s => Number(s), _ => null };
        if (v is not { } x0 || !double.IsFinite(x0)) return Refuse(out why, "why_number");
        var x = x0;
        // as kiln-emf: an int field takes no fraction; a slider snaps to its step counted from its minimum (0 when it has none),
        // half way rounds away from zero, and a whole slider is rounded to a whole number only when stored
        if (d.EmfType == "int" && x != Math.Floor(x)) return Refuse(out why, "why_whole");
        if (d.EmfType == "slider" && d.Step is > 0 and var step)
        {
            var lo = d.Min ?? 0;
            x = lo + Math.Round((x - lo) / step, MidpointRounding.AwayFromZero) * step;
        }
        if (d.Min is { } min && x < min - 1e-9 * Math.Max(1, Math.Abs(min))) return Refuse(out why, "why_min", ("min", Format(min, d.Whole)));
        if (d.Max is { } max && x > max + 1e-9 * Math.Max(1, Math.Abs(max))) return Refuse(out why, "why_max", ("max", Format(max, d.Whole)));
        if (Math.Abs(x) > 999999999999999.0) return Refuse(out why, "why_range");
        // a value within the slack is the bound itself (settings.cpp refuses -1e-11 for a minimum of 0; it never gets "-1E-11")
        if (d.Min is { } lower && x < lower) x = lower;
        if (d.Max is { } upper && x > upper) x = upper;
        stored = Format(x, d.Whole);
        why = "";
        return true;
    }

    // a key name is free text here (kiln-emf checks it); a colour is #rrggbb (#rgb is widened); no line breaks, no quote (the
    // command line's own), runs of spaces as one (the command line joins them so)
    private static bool TryText(EmfSettingDef d, string text, out string stored, out string why)
    {
        stored = "";
        if (text.AsSpan().ContainsAny('\r', '\n')) return Refuse(out why, "why_breaks");
        if (text.Any(char.IsControl)) return Refuse(out why, "why_control");
        if (text.Contains('"')) return Refuse(out why, "why_quote");
        var t = string.Join(' ', text.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        if (d.EmfType == "color")
        {
            t = t.ToLowerInvariant();
            if (t.Length == 4 && t[0] == '#') t = "#" + t[1] + t[1] + t[2] + t[2] + t[3] + t[3];
            if (t.Length != 7 || t[0] != '#' || !t.Skip(1).All(Uri.IsHexDigit)) return Refuse(out why, "why_color");
        }
        else if (Encoding.UTF8.GetByteCount(t) > 256 || d.EmfType == "text" && (t.Length > d.MaxLength || Encoding.UTF8.GetByteCount(t) > d.MaxLength * 4))
            return Refuse(out why, "why_long");
        stored = t;
        why = "";
        return true;
    }

    /// <summary>The same value, as stored (a number within a rounding error, a colour in any case, a choice's index).</summary>
    public static bool Same(EmfSettingDef d, string? a, string? b)
    {
        if (a is null || b is null) return a is null && b is null;
        return d.EmfType switch
        {
            "bool" => Bool(a) is { } x && Bool(b) is { } y && x == y,
            "int" or "float" or "slider" or "choice" => Number(a) is { } p && Number(b) is { } q ? Math.Abs(p - q) <= 1e-9 * Math.Max(1, Math.Max(Math.Abs(p), Math.Abs(q))) : a == b,
            "color" => string.Equals(a, b, StringComparison.OrdinalIgnoreCase),
            _ => string.Equals(a, b, StringComparison.Ordinal),
        };
    }
}

/// <summary>The settings as the form's fields.</summary>
internal static class EmfSettingFields
{
    /// <summary>The fields of <paramref name="m"/> with <paramref name="values"/> (stored form; a key it lacks has the default).
    /// <paramref name="locked"/>: why none can be changed now, or null. <paramref name="errorOf"/>: why a key's last change was
    /// refused, or null.</summary>
    public static List<SettingField> Of(EmfModSettings m, IReadOnlyDictionary<string, string> values, string? locked, Func<string, string?>? errorOf = null)
    {
        var fields = new List<SettingField>();
        foreach (var d in m.Defs)
        {
            var kind = d.Control;
            var raw = values.TryGetValue(d.Key, out var v) ? v : d.Default;
            var field = new SettingField
            {
                Key = d.Key, Label = d.Label, Description = d.Help, Section = d.Group, Kind = kind,
                Value = Shown(d, kind, raw), Default = Shown(d, kind, d.Default), RequiresRestart = d.RequiresRestart,
                Locked = locked, Who = m.Kind == "client" && locked is null ? SettingWho.Player : SettingWho.Host,
                Error = errorOf?.Invoke(d.Key), RawId = "emf/" + m.Id + ".ini · " + d.Key,
            };
            fields.Add(kind switch
            {
                SettingControl.Slider => field with
                {
                    Min = d.Min!.Value, Max = d.Max!.Value, Step = d.Step ?? (d.Whole ? 1 : 0), Digits = Digits(d),
                },
                SettingControl.Choice => field with { Choices = d.Pickable },
                SettingControl.Text => field with { Hint = HintOf(d) },
                _ => field,
            });
        }
        // an entry outside every group among grouped ones would read as part of the group drawn before it
        if (fields.Any(f => f.Section is not null) && fields.Any(f => f.Section is null))
            for (var i = 0; i < fields.Count; i++)
                if (fields[i].Section is null) fields[i] = fields[i] with { Section = KilnText.T("settingspage.general") };
        return fields;
    }

    private static int Digits(EmfSettingDef d)
    {
        if (d.Whole) return 0;
        // a slider stands on its minimum plus whole steps, so the minimum's decimals count with the step's; the maximum and the
        // default are shown as they are written
        var digits = 0;
        foreach (var x in new[] { d.Step, d.Min, d.Max, EmfSettingRules.Number(d.Default) })
            if (x is { } v && double.IsFinite(v)) digits = Math.Max(digits, SettingsText.DigitsOf(Math.Abs(v)));
        if (d.Step is > 0) return digits;
        var span = d.Max!.Value - d.Min!.Value;
        return Math.Max(digits, span >= 100 ? 0 : span >= 10 ? 1 : 2);
    }

    private static string? HintOf(EmfSettingDef d) => d.EmfType switch
    {
        "keybind" => KilnText.T("emf.settings.hint_key"),  // the text says the Keys page has it too
        "color" => KilnText.T("emf.settings.hint_color"),
        "text" => KilnText.T("emf.settings.hint_text", ("max", d.MaxLength)),
        "int" or "float" or "slider" => KilnText.T("emf.settings.hint_number"),
        _ => null,
    };

    // a stored value as the field's: bool, double (clamped to the range as kiln-emf clamps an ini), a choice's value, a text
    private static object? Shown(EmfSettingDef d, SettingControl kind, string raw)
    {
        switch (kind)
        {
            case SettingControl.Toggle:
                return EmfSettingRules.Bool(raw) ?? EmfSettingRules.Bool(d.Default) ?? false;
            case SettingControl.Slider:
            {
                var n = EmfSettingRules.Number(raw) ?? EmfSettingRules.Number(d.Default) ?? d.Min!.Value;
                return Math.Clamp(n, d.Min!.Value, d.Max!.Value);
            }
            case SettingControl.Choice:
            {
                var pick = d.Pickable;
                foreach (var c in pick)
                    if (d.EmfType == "choice" ? EmfSettingRules.Number(raw) is { } i && EmfSettingRules.Number(c.Value) == i : c.Value == raw) return c.Value;
                if (d.EmfType == "select")
                    foreach (var c in pick)
                        if (string.Equals(c.Value, raw, StringComparison.OrdinalIgnoreCase) || string.Equals(c.Label, raw, StringComparison.OrdinalIgnoreCase)) return c.Value;
                return d.Default == raw || pick.Count == 0 ? raw : Shown(d, kind, d.Default);
            }
            default:
                return d.EmfType == "color" ? raw.ToLowerInvariant() : raw;
        }
    }
}

/// <summary>Where a change goes: kiln-emf's `set` command (the only way to change a value in a running game).</summary>
internal interface IEmfSettingsChannel
{
    /// <summary>Sends `set &lt;mod&gt; &lt;key&gt; &lt;value&gt;` (the value in stored form). False and the reason when it could not be
    /// sent; true means sent, not applied: kiln-emf takes it a moment later and a refusal there goes to kiln.log.</summary>
    bool Submit(string mod, string key, string value, out string why);

    /// <summary>Commands sent are still waiting to be taken (the world does not step right now: the pause menu of a world
    /// hosted offline stops it). Worker threads only.</summary>
    bool Waiting() => false;
}

/// <summary>The channel kiln-emf reads: <c>&lt;game&gt;/emf/commands.txt</c>, one command per line, run as an admin. kiln-emf takes
/// the whole file by renaming it (commands.cpp commands_poll_files) while a server world steps. A line is added with one
/// write, after a line break when the file does not end in one, and the file is held (no sharing for deleting or renaming)
/// only for that write, so kiln-emf's rename waits for the next look and never moves a file this is writing; a file taken
/// before this opens it is made again.</summary>
internal sealed class EmfCommandFile(Func<string> gameDir) : IEmfSettingsChannel
{
    /// <summary>A file kiln-emf did not take (no hosted world steps) never grows past this.</summary>
    public const int MaxQueued = 64 * 1024;

    public string PathOf() => Path.Combine(gameDir(), "emf", "commands.txt");

    // kiln-emf leaves a file of no bytes where it is (commands_poll_files takes only a file that has some), so that is not waiting
    public bool Waiting()
    {
        try
        {
            var info = new FileInfo(PathOf());
            return info.Exists && info.LinkTarget is null && (info.Attributes & FileAttributes.ReparsePoint) == 0 && info.Length > 0;
        }
        catch (Exception) { return false; }
    }

    /// <summary>The command's line, without its line break. An empty value is "" (the line's words are split at spaces).</summary>
    public static string LineOf(string mod, string key, string value)
    {
        if (!EmfIni.ValidId(mod)) throw new ArgumentException("not an EMF mod id", nameof(mod));
        if (!EmfSchema.ValidKey(key)) throw new ArgumentException("not a setting key", nameof(key));
        if (value.Any(char.IsControl) || value.Contains('"')) throw new ArgumentException("no line breaks, control characters or quotes", nameof(value));
        return "set " + mod + " " + key + " " + (value.Length == 0 ? "\"\"" : value);
    }

    public bool Submit(string mod, string key, string value, out string why)
    {
        why = "";
        string line;
        try { line = LineOf(mod, key, value); }
        catch (ArgumentException)  // LineOf's own words are the developer's; the player gets one
        {
            why = KilnText.T("emf.settings.why_line");
            return false;
        }
        try
        {
            Append(PathOf(), line);
            return true;
        }
        catch (Refused x)
        {
            why = KilnText.T("emf.settings." + x.Key);
            return false;
        }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException)
        {
            why = KilnText.T("emf.settings.why_write", ("why", x.Message));
            return false;
        }
    }

    // a refusal that another try would not change
    private sealed class Refused(string key) : IOException(key)
    {
        public string Key { get; } = key;
    }

    /// <summary>Tests: how the file is opened (the retries are for what the system answers while kiln-emf renames the file).</summary>
    internal static Func<string, FileStream> Open = static path => new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);

    private static void Append(string path, string line)
    {
        // the emf folder is checked before it is made: a link there would put the file where kiln-emf does not look
        var dir = new DirectoryInfo(Path.GetDirectoryName(path)!);
        if (dir.LinkTarget is not null || (dir.Exists && (dir.Attributes & FileAttributes.ReparsePoint) != 0)) throw new Refused("why_link");
        dir.Create();
        var info = new FileInfo(path);
        if (info.LinkTarget is not null || (info.Exists && (info.Attributes & FileAttributes.ReparsePoint) != 0) || Directory.Exists(path))
            throw new Refused("why_link");
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                // OpenOrCreate: a file kiln-emf renamed away is simply made again. FileShare.Read: nobody renames or deletes it meanwhile.
                using var fs = Open(path);
                var length = fs.Length;
                if (length > MaxQueued) throw new Refused("why_queued");
                var lf = false;
                if (length > 0)
                {
                    fs.Seek(length - 1, SeekOrigin.Begin);
                    lf = fs.ReadByte() != '\n';
                }
                var bytes = new UTF8Encoding(false).GetBytes((lf ? "\n" : "") + line + "\n");
                fs.Seek(length, SeekOrigin.Begin);
                try
                {
                    fs.Write(bytes);
                    fs.Flush(true);
                }
                catch (Exception)  // never leave half a line
                {
                    try { fs.SetLength(length); }
                    catch (Exception) { }
                    throw;
                }
                return;
            }
            catch (Exception x) when (attempt < 5 && x is IOException or UnauthorizedAccessException && x is not Refused)
            {
                // kiln-emf has it for a moment, or has just renamed it and the system still counts it as deleted (Windows and Wine
                // answer "access denied" for that moment): a few more tries, then say so
                Thread.Sleep(10 * (attempt + 1));
            }
        }
    }
}

/// <summary>Where the page's EMF settings come from: which mods have some, their last read values, the change just sent per
/// key and the last refusal per key. Tests set the seams.</summary>
internal static class EmfSettingsStore
{
    /// <summary>The mod's name in the directory and its files' folder.</summary>
    /// <param name="Folder">The mod's own folder (its mod.json), where the catalog knows it.</param>
    internal readonly record struct ModRef(string Id, string Name, string ConfigDir, string? Folder = null);

    /// <summary>How long a change just sent shows while the ini still has the old value, counted from when kiln-emf took the
    /// command (while it waits to be taken, as under an offline world's pause menu, the change keeps showing).</summary>
    internal const long PendingMs = 3000;

    /// <summary>How often a mod's files are read while the page asks.</summary>
    internal const long ReadEveryMs = 1000;


    // seams: tests and the preview
    internal static Func<IReadOnlyList<ModRef>> Mods = CatalogMods;
    internal static Func<string> GameDir = static () => KilnPaths.Server;
    internal static Func<bool> Hosting = HostingNow;
    internal static Func<long> Clock = static () => Environment.TickCount64;
    internal static IEmfSettingsChannel Channel = new EmfCommandFile(static () => GameDir());
    /// <summary>kiln-emf's kiln.emf.settings, or null (an older kiln-emf): then a change goes through <see cref="Channel"/> and the
    /// values are the ini's. Asked on every use (a miss is remembered for a few seconds, a table found for good).</summary>
    internal static Func<IEmfSettingsService?> Service = EmfSettingsNative.Find;
    /// <summary>Runs the read a page's ask starts (a worker; a test holds it to run it, or not, where it says).</summary>
    internal static Action<Action> Background = static work => _ = Task.Run(work);

    private sealed class Entry
    {
        public EmfModSettings? Current;
        public EmfSchema? Schema;
        public (long Ticks, long Length)? Stamp;
        public Dictionary<string, string> Values = new(StringComparer.OrdinalIgnoreCase);
        public long ReadAtMs;
        public bool Seen, Reading;
        // with the service: the generation the values were read at, and the schema they were read for (a new schema reads again)
        public uint Gen;
        public bool FromService;
        public EmfSchema? ValuesSchema;
    }

    private static readonly object Lock = new();
    private static readonly Dictionary<string, Entry> Entries = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, (string Stored, long SetAtMs, long UntilMs)> Pending = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, string> Errors = new(StringComparer.OrdinalIgnoreCase);
    // with the service: what is being sent per key (until kiln-emf has answered), so a slider does not jump back meanwhile
    private static readonly Dictionary<string, (string Stored, long Id, bool Answered, uint AnsweredGen)> InFlight = new(StringComparer.OrdinalIgnoreCase);
    private static long _jobs;
    // A generation starts a read. Its completion and the writer's replies can change the visible rows
    // without another generation, including refusals that leave the native store unchanged.
    private static int _revision;
    internal static int Revision => Volatile.Read(ref _revision);
    private static (long Version, ModRef[] Refs) _refs = (-1, []);
    private static bool _waiting;  // the channel's last answer: a command still waits to be taken (a page opened again asks before the read is done)
    private static long _sent;  // counts the sends that set _waiting: a read that began before the last one has an older answer

    // the catalog's EMF mods that have a config folder (kiln-emf's emf.json) and that kiln-emf loaded in this session; the last
    // list is kept per snapshot
    private static IReadOnlyList<ModRef> CatalogMods()
    {
        var s = ModCatalog.Snapshot(TimeSpan.FromSeconds(30));
        lock (Lock)
        {
            if (_refs.Version == s.Version && _refs.Version >= 0) return _refs.Refs;
            var refs = ListedMods(s);
            _refs = (s.Version, refs);
            return refs;
        }
    }

    /// <summary>The snapshot's EMF mods the page lists: those kiln-emf loaded in this session (its emf.json status "loaded", a
    /// native mod, or "script", a Lua mod that runs). A mod that is switched off, refused, failed, still pending or not reported
    /// is not: its schema file may be left from an earlier run, and `set` cannot reach a mod that is not loaded. A mod switched
    /// on that applies at the next start is not loaded yet either.</summary>
    internal static ModRef[] ListedMods(CatalogSnapshot s) =>
        s.Mods.Where(m => m.Engine == "emf" && m.State == ModRunState.Loaded && m.Word is ("loaded" or "script")
                          && m.Emf is { ConfigDir.Length: > 0 } && EmfIni.ValidId(m.Id))
            .Select(m => new ModRef(m.Id, m.Name, m.Emf!.ConfigDir, m.Folder)).ToArray();

    // a server world steps here: the game this player hosts, or a dedicated server. In the main menu, while loading and as a
    // guest in someone else's world none does, and kiln-emf would never take the file.
    private static bool HostingNow()
    {
        try { return Client.Available && (Client.IsHosting || Client.IsDedicatedServer); }
        catch (Exception) { return false; }
    }

    internal static void ResetForTests()
    {
        lock (Lock)
        {
            Entries.Clear();
            Pending.Clear();
            Errors.Clear();
            InFlight.Clear();
            _refs = (-1, []);
            _waiting = false;
            _sent = 0;
        }
        Background = static work => _ = Task.Run(work);
        EmfCommandFile.Open = static path => new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
        Mods = CatalogMods;
        GameDir = static () => KilnPaths.Server;
        Hosting = HostingNow;
        Clock = static () => Environment.TickCount64;
        Channel = new EmfCommandFile(static () => GameDir());
        Service = EmfSettingsNative.Find;
        EmfSettingsNative.ResetForTests();
        SubmitInline = false;
    }

    private static string KeyOf(string id, string key) => id + "/" + key;

    /// <summary>The mod's settings as last read; null when it is no EMF mod here, has none, or has not been read yet (a read
    /// starts on a worker when the last one is older than a second). Any thread.</summary>
    public static EmfModSettings? Get(string modId)
    {
        ModRef? mod = null;
        try
        {
            foreach (var r in Mods())
                if (string.Equals(r.Id, modId, StringComparison.OrdinalIgnoreCase))
                {
                    mod = r;
                    break;
                }
        }
        catch (Exception) { }
        if (mod is not { } r0) return null;
        Entry e;
        var start = false;
        var svc = ServiceNow();
        var gen = svc?.Generation ?? 0;  // a lock-free read: a change in the game starts the read at once, not within a second
        lock (Lock)
        {
            if (!Entries.TryGetValue(r0.Id, out e!)) Entries[r0.Id] = e = new Entry();
            if (!e.Reading && (!e.Seen || Clock() - e.ReadAtMs > ReadEveryMs || svc is not null && (!e.FromService || e.Gen != gen))) start = e.Reading = true;
        }
        if (start) Background(() => Read(r0));
        lock (Lock) return e.Current;
    }

    public static bool Has(string modId) => Get(modId) is { Defs.Count: > 0 };

    /// <summary>The EMF mods that have at least one setting besides `enabled`.</summary>
    public static IReadOnlyList<string> ModIds()
    {
        var ids = new List<string>();
        try
        {
            foreach (var r in Mods())
                if (Has(r.Id)) ids.Add(r.Id);
        }
        catch (Exception) { }
        return ids;
    }

    /// <summary>Reads the mod's schema and ini now (the worker's job; tests call it). Never throws: a missing, odd or refused
    /// file means no settings (schema) or the defaults (ini).</summary>
    internal static void Read(ModRef mod)
    {
        Entry e;
        long started, sentThen;
        lock (Lock)
        {
            if (!Entries.TryGetValue(mod.Id, out e!)) Entries[mod.Id] = e = new Entry();
            e.Reading = true;
            // taken before the files are read: a change made while they are read is newer than this read, whatever it shows
            started = Clock();
            sentThen = _sent;
        }
        EmfSchema? schema = null;
        Dictionary<string, string>? values = null;
        var svc = ServiceNow();
        var gen = svc?.Generation ?? 0;  // before the values: a change made while they are read moves it past this, and the next ask reads again
        var fromService = svc is not null;
        try
        {
            schema = SchemaOf(mod, e);
            if (schema is { Defs.Count: > 0 })
            {
                if (svc is not null)
                {
                    bool same;
                    lock (Lock) same = e.FromService && e.Gen == gen && ReferenceEquals(e.ValuesSchema, schema);
                    // the values kiln-emf holds, read again only when its generation (or the schema) moved: no ini file
                    if (!same)
                    {
                        values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        foreach (var d in schema.Defs)
                            if (svc.TryGet(mod.Id, d.Key, out var v)) values[d.Key] = v;
                    }
                }
                else
                {
                    try { values = EmfIni.ReadValues(mod.ConfigDir, mod.Id) ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase); }
                    catch (Exception) { }  // a link, UTF-16, a large or busy file: the values read last (the defaults at first)
                }
            }
        }
        catch (Exception) { schema = null; }
        var waiting = false;
        try { waiting = svc is null && Channel.Waiting(); }
        catch (Exception) { }
        finally
        {
            lock (Lock)
            {
                // a command kiln-emf has not taken yet is no refusal: what was sent keeps showing until it is taken
                // a send since this read began knows better (its command waits): the older answer does not replace it
                if (_sent == sentThen) _waiting = waiting;
                if (waiting)
                    foreach (var k in Pending.Keys.ToArray())
                        Pending[k] = Pending[k] with { UntilMs = Clock() + PendingMs };
                var changed = values is not null || !ReferenceEquals(e.Schema, schema);
                e.Schema = schema;
                if (values is not null) e.Values = values;
                e.FromService = fromService;
                if (fromService)
                {
                    e.Gen = gen;
                    e.ValuesSchema = schema;
                }
                e.ReadAtMs = started;
                e.Seen = true;
                e.Reading = false;
                e.Current = schema is { Defs.Count: > 0 }
                    ? new EmfModSettings(mod.Id, schema.Name == mod.Id && mod.Name.Length > 0 ? mod.Name : schema.Name, schema.Defs, e.Values, e.ReadAtMs, schema.Kind, e.Gen)
                    : null;
                if (changed) Interlocked.Increment(ref _revision);
            }
        }
    }

    // the schema file, parsed again only when its time or size changed
    private static EmfSchema? SchemaOf(ModRef mod, Entry e)
    {
        if (!EmfIni.ValidId(mod.Id)) return null;
        var path = Path.Combine(mod.ConfigDir, ".schema", "emf", mod.Id + ".json");
        // as EmfSwitch: the folders on the way are no links (above the config folder the player's layout is theirs)
        foreach (var d in new[] { mod.ConfigDir, Path.Combine(mod.ConfigDir, ".schema"), Path.Combine(mod.ConfigDir, ".schema", "emf") })
        {
            var dir = new DirectoryInfo(d);
            if (dir.LinkTarget is not null || (dir.Exists && (dir.Attributes & FileAttributes.ReparsePoint) != 0)) return null;
        }
        var info = new FileInfo(path);
        if (!info.Exists || info.LinkTarget is not null || (info.Attributes & FileAttributes.ReparsePoint) != 0 || info.Length > EmfSchema.MaxBytes) return null;
        var stamp = (info.LastWriteTimeUtc.Ticks, info.Length);
        lock (Lock)
            if (e.Stamp == stamp && e.Schema is { } known) return known;
        byte[] bytes;
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            if (fs.Length > EmfSchema.MaxBytes) return null;
            bytes = new byte[fs.Length];
            fs.ReadExactly(bytes);
        }
        var schema = EmfSchema.Parse(mod.Id, bytes);
        // a schema written before kiln-emf knew "shared" has none: mod.json says (read with the schema, not each second)
        if (schema is not null && schema.Defs.Any(d => d.EmfType == "keybind" && !d.Shared) && EmfKeys.SharedInManifest(mod.Folder) is { Count: > 0 } shared)
            schema = schema with { Defs = schema.Defs.Select(d => d.EmfType == "keybind" && shared.Contains(d.Key) ? d with { Shared = true } : d).ToArray() };
        lock (Lock) e.Stamp = schema is null ? null : stamp;
        return schema;
    }

    /// <summary>The values to show. With the service: kiln-emf's own values, and a change that is being sent in place of the old
    /// value until kiln-emf has answered and the values were read at its new generation (no time limit: nothing is guessed).
    /// Without it: the ini's, with a change just sent in place of the old value until the ini shows it (read after the change)
    /// or <see cref="PendingMs"/> are over.</summary>
    public static Dictionary<string, string> Shown(EmfModSettings m)
    {
        var shown = new Dictionary<string, string>(m.Values, StringComparer.OrdinalIgnoreCase);
        var now = Clock();
        var service = ServiceNow() is not null;
        lock (Lock)
            foreach (var d in m.Defs)
            {
                var k = KeyOf(m.Id, d.Key);
                if (service)
                {
                    if (!InFlight.TryGetValue(k, out var f)) continue;
                    if (f.Answered && (int)(m.Gen - f.AnsweredGen) >= 0) InFlight.Remove(k);
                    else shown[d.Key] = f.Stored;
                    continue;
                }
                if (!Pending.TryGetValue(k, out var p)) continue;
                var ini = m.Values.TryGetValue(d.Key, out var v) ? v : d.Default;
                if (now >= p.UntilMs && !_waiting || m.ReadAtMs > p.SetAtMs && EmfSettingRules.Same(d, ini, p.Stored)) Pending.Remove(k);
                else shown[d.Key] = p.Stored;
            }
        return shown;
    }

    /// <summary>Why the last change of the key was refused; null: it was not.</summary>
    public static string? ErrorOf(string modId, string key)
    {
        lock (Lock) return Errors.TryGetValue(KeyOf(modId, key), out var why) ? why : null;
    }

    /// <summary>Why the mod's settings cannot be changed now; null: they can (a server world steps here).</summary>
    public static string? LockedNow() => Hosting() ? null : KilnText.T("emf.settings.locked");

    /// <summary>Why <paramref name="m"/>'s settings cannot be changed now; null: they can. As kiln-emf decides it (kiln.emf.settings
    /// answers locked by the mod's side): where a server world runs here (a hosted world, a dedicated server) every mod's; elsewhere
    /// (the main menu, a guest) only a client mod's, and only with the service (the command file is taken only while a server world
    /// steps). kiln-emf has the last word: this is what the form shows before it is asked.</summary>
    public static string? LockedFor(EmfModSettings? m) =>
        Hosting() || m is { Kind: "client" } && ServiceNow() is not null ? null : KilnText.T("emf.settings.locked");

    private static IEmfSettingsService? ServiceNow()
    {
        try { return Service(); }
        catch (Exception) { return null; }
    }

    /// <summary>kiln-emf's generation of its settings, 0 without the service. Any thread, no lock: a page that caches what it read
    /// asks this every frame to know when to read again.</summary>
    public static uint Generation => ServiceNow()?.Generation ?? 0;

    /// <summary>Takes the refusals off the fields (the form is locked: what was refused before no longer says anything).</summary>
    internal static void ClearErrors(string modId)
    {
        lock (Lock)
        {
            if (Errors.Count == 0) return;
            var prefix = modId + "/";
            var before = Errors.Count;
            foreach (var k in Errors.Keys)
                if (k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) Errors.Remove(k);
            if (before != Errors.Count) Interlocked.Increment(ref _revision);
        }
    }

    /// <summary>Tests: send on the calling thread (the page's changes go to the writer thread).</summary>
    internal static bool SubmitInline;

    // Svc: the service this change goes to (null: the command file); Def: for the words of a refusal
    private readonly record struct Job(string Mod, string Key, string Stored, long SetAtMs, EmfSettingDef Def, IEmfSettingsService? Svc, long Id);

    private static readonly System.Collections.Concurrent.BlockingCollection<Job> Outbox = new();
    private static int _writer;
    private static int _queued;  // changes handed to the writer thread and not sent yet (the one being sent too)
    private static readonly object SentLock = new();

    private static void Refused(string k, string why)
    {
        var error = KilnText.T("emf.settings.not_changed", ("why", why));
        lock (Lock)
        {
            Errors[k] = error;
            Interlocked.Increment(ref _revision);
        }
    }

    /// <summary>A change of <paramref name="d"/> from the form: checked now (False and the reason on the field when refused), then
    /// shown at once and sent by the writer thread, in the order the changes came. A send that fails takes the value off again
    /// and puts the reason on the field.</summary>
    public static bool Change(EmfModSettings m, EmfSettingDef d, object value)
    {
        var k = KeyOf(m.Id, d.Key);
        string why;
        var svc = ServiceNow();
        // with the service kiln-emf decides what is locked (Send maps its answer); the command file is taken only in a hosted world
        if (svc is null && LockedNow() is { } locked) why = locked;
        else if (EmfSettingRules.TryStore(d, value, out var stored, out why, viaCommand: svc is null))
        {
            var now = Clock();
            var inline = SubmitInline;
            Job job;
            lock (Lock)
            {
                var id = ++_jobs;
                job = new Job(m.Id, d.Key, stored, now, d, svc, id);
                if (svc is null) Pending[k] = (stored, now, now + PendingMs);
                else InFlight[k] = (stored, id, false, 0);
                Errors.Remove(k);
                Interlocked.Increment(ref _revision);
                // Keep the unbounded queue in the same order as the edits, even across callers.
                if (!inline)
                {
                    Interlocked.Increment(ref _queued);
                    Outbox.Add(job);
                }
            }
            if (inline) Send(job);
            else if (Interlocked.Exchange(ref _writer, 1) == 0) new Thread(Writer) { IsBackground = true, Name = "kiln emf settings" }.Start();
            return true;
        }
        Refused(k, why);
        return false;
    }

    private static void Writer()
    {
        foreach (var job in Outbox.GetConsumingEnumerable())
        {
            try { Send(job); }
            finally
            {
                lock (SentLock)
                {
                    Interlocked.Decrement(ref _queued);
                    Monitor.PulseAll(SentLock);
                }
            }
        }
    }

    // a change to the service: its answer's code is the player's text, a success waits for the values at the new generation
    private static void SendToService(Job job)
    {
        var k = KeyOf(job.Mod, job.Key);
        int code;
        var why = "";
        try { code = job.Svc!.Set(job.Mod, job.Key, job.Stored, out why); }
        catch (Exception x)  // the one writer must not end
        {
            (code, why) = (-1, x.Message);
        }
        uint at = 0;
        string? error = null;
        if (code == EmfSettingsNative.Ok)
        {
            try { at = job.Svc!.Generation; }
            catch (Exception) { }
        }
        else error = KilnText.T("emf.settings.not_changed", ("why", EmfSettingsRefusal.Text(code, job.Def, why)));
        lock (Lock)
        {
            if (!InFlight.TryGetValue(k, out var f) || f.Id != job.Id) return;
            // Change cleared the old error. Any error now belongs to a newer edit rejected locally.
            if (error is null) InFlight[k] = f with { Answered = true, AnsweredGen = at };
            else
            {
                InFlight.Remove(k);
                Errors.TryAdd(k, error);
            }
            Interlocked.Increment(ref _revision);
        }
    }

    private static void Send(Job job)
    {
        if (job.Svc is not null)
        {
            SendToService(job);
            return;
        }
        var k = KeyOf(job.Mod, job.Key);
        string why;
        try
        {
            if (Channel.Submit(job.Mod, job.Key, job.Stored, out why))
            {
                var waiting = false;
                try { waiting = Channel.Waiting(); }
                catch (Exception) { }
                lock (Lock)
                {
                    _waiting = waiting;
                    _sent++;
                    Errors.Remove(k);  // an older write of the key that failed leaves no refusal after this newer one went through
                }
                return;
            }
        }
        catch (Exception x)  // the one writer must not end
        {
            why = x.Message;
        }
        lock (Lock)
            if (Pending.TryGetValue(k, out var p) && p.SetAtMs == job.SetAtMs && p.Stored == job.Stored) Pending.Remove(k);  // a newer change stays
        Refused(k, why);
    }

    /// <summary>Tests: waits until the writer thread has sent everything queued.</summary>
    internal static void Flush()
    {
        var until = Environment.TickCount64 + 5000;
        lock (SentLock)
            while (Volatile.Read(ref _queued) > 0 && Environment.TickCount64 < until) Monitor.Wait(SentLock, 50);
    }
}

/// <summary>An EMF mod's page on the Settings page: its settings from kiln-emf's schema and ini, changed through its console.</summary>
internal sealed class EmfSettingsSource(string modId) : ISettingsSource
{
    public SettingsOwner Owner()
    {
        var m = EmfSettingsStore.Get(modId);
        var locked = EmfSettingsStore.LockedFor(m);
        if (locked is not null) EmfSettingsStore.ClearErrors(modId);
        var fields = m is null ? [] : EmfSettingFields.Of(m, EmfSettingsStore.Shown(m), locked, key => EmfSettingsStore.ErrorOf(modId, key));
        return new SettingsOwner(SettingsOwners.IdOf(modId), m?.Name ?? SettingsOwners.ModName(modId), SettingsOwnerKind.Mod, fields, modId,
            Order: SettingsOwners.LoadOrder(modId));
    }

    public bool Set(string key, object value) =>
        EmfSettingsStore.Get(modId) is { } m && m.Defs.FirstOrDefault(d => d.Key == key) is { } d && EmfSettingsStore.Change(m, d, value);
}
