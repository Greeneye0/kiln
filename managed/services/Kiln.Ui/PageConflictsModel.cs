// SPDX-License-Identifier: MIT
// The Conflicts page's model (lane C4, plate 05; DESIGN.md: "Conflicts -> The Gate. Group overlapping edits by named
// record, show contributors in applied order, and identify the effective writer and value."), without drawing: the
// registry report (kiln.registry report_json, the body of kiln/state/registry.json, docs/kiln/services/gate.md "The
// report") read into the records two or more mods change, by name: the entry's name, the field in words, the mods by their
// names in the order they applied, which one is in effect, its value, and why. The raw place ("items[game:x].maxStack")
// is kept for the raw-ID view only. Pure: the tests give report texts and names of their own. Any thread.
using System.Globalization;
using System.Text.Json;

#pragma warning disable KILNX033 // the redesign's own use of its experimental surface (tones, hint actions)

namespace Kiln;

/// <summary>One change of a record, in applied order.</summary>
/// <param name="Who">The mod (or other writer) by name.</param>
/// <param name="WhoId">Its id as the report names it (the raw-ID view).</param>
/// <param name="Value">The value it set, in words; "" when the report gives none (a live hold).</param>
/// <param name="Effective">This change is the one in effect.</param>
/// <param name="BeforeKiln">The value from before Kiln (an archive row: a package's start-up pass, below every Kiln writer), shown in
/// the history as that, never as an owner of the record.</param>
internal readonly record struct GateChange(string Who, string WhoId, string Value, bool Effective, bool BeforeKiln = false);

/// <summary>A record two or more mods change (the value from before Kiln is no mod: compose.cpp note_row).</summary>
/// <param name="Area">What kind of record, in words (the registry: "Items", "Balance").</param>
/// <param name="Title">The entry's name and the field in words ("Wood logs · Max stack").</param>
/// <param name="Changes">Every change in applied order (the effective one last, as the registry applies them).</param>
/// <param name="Result">The value in effect, in words ("" for a live value).</param>
/// <param name="Why">Why that value is the one in effect.</param>
/// <param name="Raw">The report's place of the field ("balance[game:balance].altarsPerFlameLevel").</param>
/// <param name="Live">A live value (the Gate's holds on world state), not a definition.</param>
/// <param name="Detail">The registry's own sentence about the overlap (developer words, shown with the raw place), or "".</param>
internal sealed record GateRecord(string Area, string Title, IReadOnlyList<GateChange> Changes, string Result, string Why, string Raw, bool Live,
    string Detail = "")
{
    /// <summary>The mods' names (each once, in applied order; the value from before Kiln left out).</summary>
    public IEnumerable<string> Mods => Changes.Where(c => !c.BeforeKiln).Select(c => c.Who).Distinct();

    /// <summary>The mods' names joined for a card's second line, the one applied last (in effect) first (plate 05; made once).</summary>
    public string ModsLine { get; } = string.Join("  ·  ", Enumerable.Reverse(Changes).Where(c => !c.BeforeKiln).Select(c => c.Who).Distinct());

    /// <summary>How many of the changes are mods' (the value from before Kiln left out).</summary>
    public int ModChanges { get; } = Changes.Count(c => !c.BeforeKiln);

    /// <summary>The effective change, or null (live values compose).</summary>
    public GateChange? Winner => Changes.Any(c => c.Effective) ? Changes.Last(c => c.Effective) : null;
}

/// <summary>Reads a registry report into the Conflicts page's records.</summary>
internal static class ConflictsModel
{
    /// <summary>The most records the page lists.</summary>
    public const int MaxRecords = 500;

    /// <summary>The records of <paramref name="json"/> with changes from two or more owners (or a line of the report's own
    /// conflicts[] between two of them: a refused or yielded edit): definitions first (in the report's order), then live values.
    /// The value from before Kiln (an archive row, or a replayed package's value standing in for one) is no owner, as in the
    /// native rule (compose.cpp note_row), and a line against it lists nothing. <paramref name="modName"/> names a mod id the
    /// catalog knows (null: the id in words). Null when the text is not a report this reads.</summary>
    public static IReadOnlyList<GateRecord>? Read(string json, Func<string, string?> modName)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 64 });
        }
        catch (JsonException)
        {
            return null;
        }
        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            var reasons = Reasons(root);
            var standIns = StandIns(root);
            var list = new List<GateRecord>();
            if (root.TryGetProperty("fields", out var fields) && fields.ValueKind == JsonValueKind.Array)
                foreach (var f in fields.EnumerateArray())
                {
                    if (list.Count >= MaxRecords) break;
                    if (Field(f, reasons, standIns, modName) is { } r) list.Add(r);
                }
            if (root.TryGetProperty("instance", out var live) && live.ValueKind == JsonValueKind.Array)
                foreach (var f in live.EnumerateArray())
                {
                    if (list.Count >= MaxRecords) break;
                    if (Live(f, modName) is { } r) list.Add(r);
                }
            if (root.TryGetProperty("gameFunctions", out var gf) && gf.ValueKind == JsonValueKind.Object &&
                gf.TryGetProperty("conflicts", out var gfConflicts) && gfConflicts.ValueKind == JsonValueKind.Array)
                foreach (var c in gfConflicts.EnumerateArray())
                {
                    if (list.Count >= MaxRecords) break;
                    if (GameFunctionConflict(c, modName) is { } r) list.Add(r);
                }
            return list;
        }
    }

    // The native registry report and the process-local library catalog have different lifetimes.
    // Take a new snapshot on every refresh. A missing or stale file must not hide a live override.
    internal static IReadOnlyList<GateRecord>? Read(string? json, Func<string, string?> modName,
        IReadOnlyList<CommunityFunction> community)
    {
        var report = json is null ? null : Read(json, modName);
        if (community.Count == 0 || report?.Count >= MaxRecords) return report;
        var rows = report?.ToList() ?? [];
        foreach (var entry in community)
        {
            if (rows.Count >= MaxRecords) break;
            var owners = entry.Overrides;
            if (owners.Length < 2) continue;
            var winner = "mod:" + owners[^1];
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { winner };
            var losers = new List<string>();
            foreach (var owner in owners)
            {
                if (losers.Count >= 64) break;
                var label = "mod:" + owner;
                if (seen.Add(label)) losers.Add(label);
            }
            if (losers.Count != 0)
                rows.Add(OverrideRow(entry.Id, entry.Id, winner, losers, modName));
        }
        return rows;
    }

    // one line of conflicts[]: its two sides as the report names them (a writer's who; "" for none) and its words
    private readonly record struct ReportLine(string Winner, string Loser, string Text);

    // conflicts[]: the registry's own lines about a field's overlap (developer words: the raw view), by the field's place, in
    // the report's order
    private static Dictionary<string, List<ReportLine>> Reasons(JsonElement root)
    {
        var d = new Dictionary<string, List<ReportLine>>(StringComparer.Ordinal);
        if (!root.TryGetProperty("conflicts", out var c) || c.ValueKind != JsonValueKind.Array) return d;
        foreach (var x in c.EnumerateArray())
        {
            if (x.ValueKind != JsonValueKind.Object || (x.TryGetProperty("raw", out var raw) && raw.ValueKind == JsonValueKind.True)) continue;
            if (Str(x, "field") is not { } field || Str(x, "text") is not { Length: > 0 } text) continue;
            if (!d.TryGetValue(field, out var lines)) d[field] = lines = new List<ReportLine>(1);
            lines.Add(new ReportLine(Str(x, "winner") ?? "", Str(x, "loser") ?? "", text));
        }
        return d;
    }

    // effect replay's stand-in writers: their mod ids ("replay.sf.<id>") -> the package each stands in for ("shroudforge:<id>";
    // "" when the report does not say). From the replayed packages of replay[] and every writer row marked "standIn" (a stand-in
    // that yielded on a field has no row there, only a line); a Kiln mod's own id is never read so (a start with a mod of that id
    // refuses the replay)
    private static Dictionary<string, string> StandIns(JsonElement root)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (root.TryGetProperty("replay", out var rp) && rp.ValueKind == JsonValueKind.Array)
            foreach (var x in rp.EnumerateArray())
                if (Str(x, "state") == "replayed" && Str(x, "mod") is { Length: > 0 } mod) d[mod] = Str(x, "who") ?? "";
        if (root.TryGetProperty("fields", out var fs) && fs.ValueKind == JsonValueKind.Array)
            foreach (var f in fs.EnumerateArray())
                if (f.ValueKind == JsonValueKind.Object && f.TryGetProperty("writers", out var ws) && ws.ValueKind == JsonValueKind.Array)
                    foreach (var w in ws.EnumerateArray())
                        if (w.ValueKind == JsonValueKind.Object && w.TryGetProperty("standIn", out var si) && si.ValueKind == JsonValueKind.True &&
                            Str(w, "mod") is { Length: > 0 } m)
                            d.TryAdd(m, "");
        return d;
    }

    private static GateRecord? Field(JsonElement f, Dictionary<string, List<ReportLine>> reasons, Dictionary<string, string> standIns,
        Func<string, string?> modName)
    {
        if (f.ValueKind != JsonValueKind.Object) return null;
        // an Advanced member path (the raw tier) names no player-facing field; a raw map key's own chain ("rawMap", dev.32 R2d)
        // is listed with its key in words (FieldWords), the key itself only in the raw-ID view (Raw)
        if (f.TryGetProperty("raw", out var raw) && raw.ValueKind == JsonValueKind.True) return null;
        if (Str(f, "registry") is not { Length: > 0 } registry || Str(f, "id") is not { Length: > 0 } id || Str(f, "field") is not { Length: > 0 } field)
            return null;
        if (!f.TryGetProperty("writers", out var ws) || ws.ValueKind != JsonValueKind.Array) return null;
        var writers = ws.EnumerateArray().Where(w => w.ValueKind == JsonValueKind.Object).ToArray();
        var place = registry + "[" + id + "]." + field;
        // the archive's rows are the value from before Kiln (a hosted journal past its time limit puts its unnamed bucket on
        // every field of the entry): never another writer, so never an overlap on their own (HadToRegister, 32.3)
        var owners = writers.Where(w => !BeforeKiln(w)).Select(Owner).Where(o => o.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        // a line of the registry's lists a record only between two writers that are not the value from before Kiln: a registry
        // edit over an archive row has a line of its own ("... wrote this entry in the game's archive before Kiln; <mod>'s edit
        // wins (D1)"), and one over (or a stand-in yielding to) a replayed package's value too, and neither is a second mod
        var lines = reasons.GetValueOrDefault(place);
        var line = lines is null ? null : Overlap(lines, writers, standIns);
        if (owners < 2 && line is null) return null;
        var detail = line?.Text ?? (lines is { Count: > 0 } ? lines[0].Text : "");
        var winner = f.TryGetProperty("winner", out var win) && win.ValueKind == JsonValueKind.String ? win.GetString() : null;
        // the effective change: the writer the report names the winner, else the last applied
        var at = -1;
        for (var i = writers.Length - 1; i >= 0 && winner is not null; i--)
            if (Str(writers[i], "who") == winner || Str(writers[i], "mod") == winner)
            {
                at = i;
                break;
            }
        if (winner is not null && at < 0) at = writers.Length - 1;
        var changes = new List<GateChange>(writers.Length);
        for (var i = 0; i < writers.Length; i++)
        {
            var w = writers[i];
            var who = Owner(w);
            var value = w.TryGetProperty("value", out var v) ? Value(v) : w.TryGetProperty("op", out var op) ? Value(op) : "";
            // a stand-in by the package it stands in for ("Big sand (ShroudForge)"), never its replay id
            var name = IsStandIn(w) ? Name(Package(who, standIns), modName) : Name(who, modName);
            changes.Add(new GateChange(name, who, value, i == at, BeforeKiln(w)));
        }
        var entry = Str(f, "displayName") is { Length: > 0 } dn ? Clean(dn) : TextFit.Humanize(id);
        var fieldWords = FieldWords(field);
        var title = string.Equals(entry, fieldWords, StringComparison.CurrentCultureIgnoreCase) ? entry : entry + " · " + fieldWords;
        var result = f.TryGetProperty("result", out var res) ? Value(res) : "";
        var why = winner is null ? KilnText.T("conflictspage.why.base")
            : KilnText.T("conflictspage.why.order", ("mod", at >= 0 ? changes[at].Who : ""));
        return new GateRecord(TextFit.Humanize(registry), title, changes, result, why, place, false, detail.Length > 0 ? Clean(detail) : "");
    }

    // the first line between two writers neither of which is the value from before Kiln on this field (an archive row's
    // package, a stand-in), or null. A writer that is also on the field as a mod's own row is no value from before Kiln
    private static ReportLine? Overlap(List<ReportLine> lines, JsonElement[] writers, Dictionary<string, string> standIns)
    {
        var before = new HashSet<string>(standIns.Keys, StringComparer.OrdinalIgnoreCase);
        foreach (var w in writers)
            if (BeforeKiln(w))
            {
                if (Str(w, "who") is { Length: > 0 } who) before.Add(who);
                if (Str(w, "mod") is { Length: > 0 } mod) before.Add(mod);
            }
        foreach (var w in writers)
            if (!BeforeKiln(w))
            {
                if (Str(w, "who") is { Length: > 0 } who) before.Remove(who);
                if (Str(w, "mod") is { Length: > 0 } mod) before.Remove(mod);
            }
        foreach (var l in lines)
            if (!before.Contains(l.Winner) && !before.Contains(l.Loser)) return l;
        return null;
    }

    private static bool IsStandIn(JsonElement w) => w.TryGetProperty("standIn", out var si) && si.ValueKind == JsonValueKind.True;

    // the package a stand-in's mod id stands in for: replay[]'s "who", else the id's own form ("replay.sf.<id>" ->
    // "shroudforge:<id>", "replay.eml.<id>" -> "eml:<id>"), else the id
    private static string Package(string mod, Dictionary<string, string> standIns)
    {
        if (standIns.TryGetValue(mod, out var who) && who.Length > 0) return who;
        if (mod.StartsWith("replay.sf.", StringComparison.OrdinalIgnoreCase) && mod.Length > 10) return "shroudforge:" + mod[10..];
        if (mod.StartsWith("replay.eml.", StringComparison.OrdinalIgnoreCase) && mod.Length > 11) return "eml:" + mod[11..];
        return mod;
    }

    // instance[]: a live field (the Gate's holds and writes on world state) two or more mods write; they compose in load order
    private static GateRecord? Live(JsonElement f, Func<string, string?> modName)
    {
        if (f.ValueKind != JsonValueKind.Object || Str(f, "registry") is not { Length: > 0 } registry || Str(f, "field") is not { Length: > 0 } field)
            return null;
        if (!f.TryGetProperty("writers", out var ws) || ws.ValueKind != JsonValueKind.Array) return null;
        // a writer that was removed (its mod unloaded, nothing of it is in the value any more) is no side of a conflict
        var whos = ws.EnumerateArray().Where(w => w.ValueKind == JsonValueKind.Object && !(w.TryGetProperty("removed", out var gone) && gone.ValueKind == JsonValueKind.True))
            .Select(w => Str(w, "who") ?? "").Where(w => w.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (whos.Length < 2) return null;
        var changes = whos.Select(w => new GateChange(Name(w, modName), w, "", false)).ToArray();
        return new GateRecord(KilnText.T("conflictspage.live_area", ("area", TextFit.Humanize(registry))), FieldWords(field), changes, "",
            KilnText.T("conflictspage.why.live"), registry + "." + field, true);
    }

    // gameFunctions.conflicts[]: two or more mods overriding the same canonical game function; never exposes raw symbols or addresses
    private static GateRecord? GameFunctionConflict(JsonElement c, Func<string, string?> modName)
    {
        if (c.ValueKind != JsonValueKind.Object) return null;
        var id = Str(c, "function");
        var winner = Str(c, "winner");
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(winner)) return null;
        if (!c.TryGetProperty("losers", out var losersEl) || losersEl.ValueKind != JsonValueKind.Array) return null;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { winner };
        var losers = new List<string>();
        foreach (var item in losersEl.EnumerateArray())
        {
            if (losers.Count >= 64) break;
            string? who = item.ValueKind switch
            {
                JsonValueKind.String => item.GetString(),
                JsonValueKind.Object => Str(item, "owner"),
                _ => null,
            };
            if (!string.IsNullOrWhiteSpace(who) && seen.Add(who))
                losers.Add(who);
        }
        return losers.Count == 0 ? null : OverrideRow(id, Str(c, "displayName"), winner, losers, modName);
    }

    private static GateRecord OverrideRow(string id, string? dn, string winner, List<string> losers,
        Func<string, string?> modName)
    {
        var changes = new List<GateChange>(losers.Count + 1);
        foreach (var loser in losers)
            changes.Add(new GateChange(Name(loser, modName), loser, "", false));
        var winnerName = Name(winner, modName);
        changes.Add(new GateChange(winnerName, winner, "", true));
        var title = !string.IsNullOrWhiteSpace(dn) ? Clean(dn) : TextFit.Humanize(id);
        var why = KilnText.T("conflictspage.why.order", ("mod", winnerName));
        var raw = "gameFunctions[" + Clean(id) + "]";
        var detail = Clean(winnerName + " overrides " + string.Join(", ", changes.Take(losers.Count).Select(x => x.Who)));
        return new GateRecord(TextFit.Humanize("gameFunctions"), title, changes, "", why, raw, false, detail);
    }

    // a row of the value from before Kiln: the archive's (a package's start-up pass, report.cpp "archiveWriter"), or a replayed
    // package's recorded value standing in for it ("standIn"); compose.cpp note_row counts neither as another writer
    private static bool BeforeKiln(JsonElement w) => Str(w, "kind") == "archiveWriter" || IsStandIn(w);

    // a writer's owner: its mod's id, else the report's who (a package, a loader's sub-owner)
    private static string Owner(JsonElement w) => Str(w, "mod") is { Length: > 0 } m ? m : Str(w, "who") ?? "";

    /// <summary>A writer in words: a mod the catalog knows by its name; a package of another loader by its id and the loader; the
    /// unnamed start-up pass of a loader ("shroudforge-hosted:unattributed", archive_journal.h) in a sentence; anything else its id
    /// in words.</summary>
    public static string Name(string who, Func<string, string?> modName)
    {
        if (who.Length == 0) return KilnText.T("conflictspage.game");
        var id = who;
        var slash = id.IndexOf('/');
        if (slash > 0) id = id[..slash];  // "more-flame-altars/altars": the mod and its patch
        var colon = id.IndexOf(':');
        if (colon > 0)
        {
            var kind = id[..colon];
            var rest = id[(colon + 1)..];
            if (rest == "unattributed")
                return kind switch
                {
                    "shroudforge-hosted" or "shroudforge" or "sfi" => KilnText.T("conflictspage.unattributed.shroudforge"),
                    "kiln-eml" or "eml" => KilnText.T("conflictspage.unattributed.eml"),
                    _ => KilnText.T("conflictspage.unattributed.loader", ("loader", Loader(kind))),
                };
            if (kind is "mod" or "kiln" && modName(rest) is { } n0) return n0;
            if (modName(rest) is { } n1) return n1;
            return kind switch
            {
                "shroudforge" or "sfi" or "shroudforge-hosted" => KilnText.T("conflictspage.package", ("name", TextFit.Humanize(rest)), ("loader", "ShroudForge")),
                "eml" or "kiln-eml" => KilnText.T("conflictspage.package", ("name", TextFit.Humanize(rest)), ("loader", "EML")),
                "emf" => KilnText.T("conflictspage.package", ("name", TextFit.Humanize(rest)), ("loader", "EMF")),
                "service" => KilnText.T("conflictspage.kiln_service", ("name", TextFit.Humanize(rest.Replace(".dll", "").Replace("kiln-", "")))),
                _ => TextFit.Humanize(rest),
            };
        }
        return modName(id) ?? TextFit.Humanize(id);
    }

    // a loader's name from a writer kind: "emf" -> "EMF", "kiln-xyz-hosted" -> "Xyz"
    private static string Loader(string kind)
    {
        var k = kind;
        if (k.StartsWith("kiln-", StringComparison.Ordinal)) k = k[5..];
        if (k.EndsWith("-hosted", StringComparison.Ordinal)) k = k[..^7];
        return k switch
        {
            "emf" => "EMF",
            "eml" => "EML",
            "shroudforge" or "sfi" => "ShroudForge",
            "" => TextFit.Humanize(kind),
            _ => TextFit.Humanize(k),
        };
    }

    /// <summary>A field path in words: "altarsPerFlameLevel" -> "Altars per flame level"; "entries[3].chance" -> "Entries 4 ·
    /// chance"; a raw map key (registry.json "rawMap", dev.32 R2d: "configs.0x765574f2") -> "Unnamed entry of Configs" (the key
    /// is no name: the raw-ID view has it).</summary>
    public static string FieldWords(string field)
    {
        if (KeyMap(field) is { } map) return KilnText.T("conflictspage.unnamed_key", ("map", FieldWords(map)));
        var parts = field.Split('.', StringSplitOptions.RemoveEmptyEntries);
        var words = new List<string>(parts.Length);
        foreach (var p in parts)
        {
            var name = p;
            string? index = null;
            var b = p.IndexOf('[');
            if (b > 0 && p.EndsWith(']'))
            {
                name = p[..b];
                var inner = p[(b + 1)..^1];
                index = int.TryParse(inner, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? (n + 1).ToString(CultureInfo.CurrentCulture) : null;
            }
            var w = TextFit.Humanize(name);
            if (words.Count > 0) w = w.ToLower(CultureInfo.CurrentCulture);
            words.Add(index is null ? w : w + " " + index);
        }
        return string.Join(" · ", words);
    }

    // a raw map key's field ("configs.0x765574f2", report.cpp is_map_key: the map's path, a dot, "0x" and 8 hex digits): the
    // map's path, else null. Any key reads so, also on a row without "rawMap" (an older report, a live row)
    private static string? KeyMap(string field)
    {
        var dot = field.LastIndexOf('.');
        if (dot <= 0 || field.Length - dot - 1 != 10 || field[dot + 1] != '0' || (field[dot + 2] | 0x20) != 'x') return null;
        for (var i = dot + 3; i < field.Length; i++)
            if (!char.IsAsciiHexDigit(field[i])) return null;
        return field[..dot];
    }

    /// <summary>A report value in words: a number, a word, On / Off, an entry a reference names (by its name in words, as a
    /// record's title names an entry), a short list, or how many values a long one has.</summary>
    public static string Value(JsonElement v)
    {
        switch (v.ValueKind)
        {
            case JsonValueKind.Number:
                return v.TryGetDouble(out var d) ? Num(d) : v.GetRawText();
            case JsonValueKind.String:
                var s = v.GetString() ?? "";
                return EntryId(s) ? TextFit.Humanize(s) : Clean(s);
            case JsonValueKind.True:
                return KilnText.T("conflictspage.on");
            case JsonValueKind.False:
                return KilnText.T("conflictspage.off");
            case JsonValueKind.Null:
                return KilnText.T("conflictspage.none_value");
            case JsonValueKind.Array:
                var n = v.GetArrayLength();
                if (n == 0) return KilnText.T("conflictspage.empty_list");
                if (n <= 4 && v.EnumerateArray().All(x => x.ValueKind is JsonValueKind.Number or JsonValueKind.String or JsonValueKind.True or JsonValueKind.False))
                    return string.Join(", ", v.EnumerateArray().Select(Value));
                var first = v.EnumerateArray().First();
                return first.ValueKind is JsonValueKind.Number or JsonValueKind.String
                    ? KilnText.T("conflictspage.list_from", ("first", Value(first)), ("count", n))
                    : KilnText.Plural("conflictspage.list", n);
            case JsonValueKind.Object:
                return KilnText.Plural("conflictspage.record", v.EnumerateObject().Count());
            default:
                return "";
        }
    }

    // a Kiln entry id, the value of a reference ("game:workbench"; declared.cpp entry_id_ok: "<mod or game>:<name>", lower case),
    // with a letter in its name so a value such as "12:30" stays as it is
    private static bool EntryId(string s)
    {
        var colon = s.IndexOf(':');
        if (colon <= 0 || colon + 1 >= s.Length || s.Length > 256 || !(char.IsAsciiLetterLower(s[0]) || char.IsAsciiDigit(s[0]))) return false;
        var letter = false;
        for (var i = 0; i < s.Length; i++)
        {
            if (i == colon) continue;
            var c = s[i];
            if (!(char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '_' or '.' or '-')) return false;
            letter |= i > colon && char.IsAsciiLetterLower(c);
        }
        return letter;
    }

    private static string Num(double d) =>
        Math.Abs(d - Math.Round(d)) < 1e-9 && Math.Abs(d) < 1e15 ? ((long)Math.Round(d)).ToString(CultureInfo.CurrentCulture)
                                                                   : d.ToString("0.###", CultureInfo.CurrentCulture);

    private static string? Str(JsonElement o, string name) =>
        o.ValueKind == JsonValueKind.Object && o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    // control characters out, and a native detail (an address) hidden, as the launcher's report reader does
    internal static string Clean(string s)
    {
        if (s.Length > 400) s = s[..400] + "…";
        var sb = new System.Text.StringBuilder(s.Length);
        foreach (var ch in s)
            if (!char.IsControl(ch) && ch is not ('​' or '‎' or '‏' or '‪' or '‫' or '‬' or '‭' or '‮' or '﻿'))
                sb.Append(ch);
        return System.Text.RegularExpressions.Regex.Replace(sb.ToString(), @"(?<!\.)\b0x[\da-fA-F]{6,}\b", "…");
    }
}
