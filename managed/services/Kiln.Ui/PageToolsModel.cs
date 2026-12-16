// SPDX-License-Identifier: MIT
// The Tools page's model (lane C4, plate 06; DESIGN.md: "Overlay and developer windows -> Tools -> Log / Hooks / Status.
// Keep test toast, surface statistics and service health."), without drawing: kiln.log's lines as rows (time, words,
// source, level), the hooks report (kiln/state/hooks.json) as counts by owner, and the names of the sources. Pure apart from
// KilnLogTail's file reads (a worker's). Any thread.
using System.Globalization;
using System.Text;
using System.Text.Json;

#pragma warning disable KILNX033 // the redesign's own use of its experimental surface (tones, hint actions)

namespace Kiln;

/// <summary>The level of a log line.</summary>
internal enum LogRowLevel
{
    Info = 0,
    Warning = 1,
    Error = 2,
}

/// <summary>One kiln.log line.</summary>
/// <param name="Time">"13:55:10" (its clock time).</param>
/// <param name="Level">Its level.</param>
/// <param name="Source">Who wrote it, in words ("Kiln", a mod's name, "EMF plugin").</param>
/// <param name="Text">What it says.</param>
internal readonly record struct LogRow(string Time, LogRowLevel Level, string Source, string Text);

/// <summary>Reads kiln.log's lines ("[I 13:55:10.066] [kiln] text").</summary>
internal static class KilnLogLines
{
    /// <summary>A line as a row; null for a line of another form (a continuation is kept as Info from Kiln).</summary>
    public static LogRow? Parse(string line, Func<string, string?> modName)
    {
        if (string.IsNullOrWhiteSpace(line)) return null;
        var s = line.TrimEnd('\r');
        if (s.Length < 4 || s[0] != '[' || s[2] != ' ') return new LogRow("", LogRowLevel.Info, KilnText.T("toolspage.kiln"), Clip(s));
        var close = s.IndexOf(']');
        if (close < 3) return new LogRow("", LogRowLevel.Info, KilnText.T("toolspage.kiln"), Clip(s));
        var level = s[1] switch { 'E' or 'F' => LogRowLevel.Error, 'W' => LogRowLevel.Warning, _ => LogRowLevel.Info };
        var time = s[3..close];
        var dot = time.IndexOf('.');
        if (dot > 0) time = time[..dot];
        var rest = s[(close + 1)..].TrimStart();
        var source = "";
        if (rest.StartsWith('['))
        {
            var end = rest.IndexOf(']');
            if (end > 0)
            {
                source = rest[1..end];
                rest = rest[(end + 1)..].TrimStart();
            }
        }
        return new LogRow(time, level, SourceName(source, modName), Clip(rest));
    }

    private static string Clip(string s) => s.Length > 300 ? s[..300] + "…" : s;

    /// <summary>Who wrote a line, in words: "kiln" -> Kiln, a mod's id -> its name, "plugin:kiln-emf.dll" -> "Emf plugin".</summary>
    public static string SourceName(string source, Func<string, string?> modName)
    {
        if (source.Length == 0 || source.Equals("kiln", StringComparison.OrdinalIgnoreCase)) return KilnText.T("toolspage.kiln");
        var colon = source.IndexOf(':');
        if (colon > 0)
        {
            var kind = source[..colon];
            var file = Path.GetFileNameWithoutExtension(source[(colon + 1)..]);
            if (file.StartsWith("kiln-", StringComparison.OrdinalIgnoreCase)) file = file[5..];
            var name = modName(file) ?? TextFit.Humanize(file);
            return kind switch
            {
                "plugin" or "early" => KilnText.T("toolspage.source.plugin", ("name", name)),
                "native" => KilnText.T("toolspage.source.native", ("name", name)),
                "service" => KilnText.T("toolspage.source.service", ("name", name)),
                _ => name,
            };
        }
        return modName(source) ?? TextFit.Humanize(source);
    }
}

/// <summary>Follows kiln.log from its last 64 KiB, keeping its last <see cref="MaxRows"/> lines. Not thread-safe: one reader
/// (a worker) at a time; <see cref="Rows"/> is a snapshot any thread may read.</summary>
internal sealed class KilnLogTail
{
    public const int MaxRows = 400;
    private const int TailBytes = 64 * 1024, MaxReadPerPass = 1 << 20, MaxPartial = 16 * 1024;
    private readonly LinkedList<LogRow> _rows = new();
    private readonly StringBuilder _partial = new();
    private readonly Decoder _utf8 = new UTF8Encoding(false, false).GetDecoder();
    private long _offset = -1;
    private bool _skipFirst;

    /// <summary>The rows, oldest first.</summary>
    public volatile LogRow[] Rows = [];

    /// <summary>Reads what was added to <paramref name="path"/> since the last pass (a file shorter than before is read from
    /// its tail again; one that grew by more than a pass reads in, the Log tab back after a long time or a flood of lines,
    /// from its tail too: the rows are the newest lines at once, never megabytes read in steps).</summary>
    public void Pass(string path, Func<string, string?> modName)
    {
        if (!File.Exists(path)) return;
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.None);
        var len = fs.Length;
        if (_offset < 0 || len < _offset || len - _offset > MaxReadPerPass)
        {
            _offset = Math.Max(0, len - TailBytes);
            _skipFirst = _offset > 0;
            _partial.Clear();
            _utf8.Reset();
            _rows.Clear();
            if (len == 0) Rows = [];
        }
        if (len == _offset) return;
        fs.Seek(_offset, SeekOrigin.Begin);
        var budget = (int)Math.Min(len - _offset, MaxReadPerPass);
        var buf = new byte[Math.Min(budget, 64 * 1024)];
        var chars = new char[buf.Length + 4];
        var text = new StringBuilder();
        while (budget > 0)
        {
            var n = fs.Read(buf, 0, Math.Min(budget, buf.Length));
            if (n <= 0) break;
            _offset += n;
            budget -= n;
            text.Append(chars, 0, _utf8.GetChars(buf, 0, n, chars, 0, flush: false));
        }
        Append(text.ToString(), modName);
    }

    /// <summary>Adds text: whole lines become rows, the rest waits for the next pass.</summary>
    public void Append(string chunk, Func<string, string?> modName)
    {
        _partial.Append(chunk);
        var s = _partial.ToString();
        var last = s.LastIndexOf('\n');
        if (last < 0)
        {
            if (_partial.Length <= MaxPartial)
            {
                // A replacement with only a partial first line has no visible rows yet.
                if (_rows.Count == 0) Rows = [];
                return;
            }
            _partial.Clear();  // a runaway line: shown cut
            last = s.Length;
            s += "\n";
        }
        else _partial.Clear().Append(s, last + 1, s.Length - last - 1);
        foreach (var line in s[..last].Split('\n'))
        {
            if (_skipFirst)
            {
                _skipFirst = false;  // the tail started mid-line
                continue;
            }
            if (KilnLogLines.Parse(line, modName) is not { } row) continue;
            _rows.AddLast(row);
            if (_rows.Count > MaxRows) _rows.RemoveFirst();
        }
        Rows = [.. _rows];
    }
}

/// <summary>Counts of canonical game functions reported in hooks.json when available.</summary>
/// <param name="Registered">Canonical game functions registered.</param>
/// <param name="Resolved">Functions resolved on this game build.</param>
/// <param name="Hooked">Functions with an installed native hook.</param>
/// <param name="Subscribers">Active phase and tap subscribers.</param>
/// <param name="Overrides">Active override subscribers.</param>
/// <param name="Conflicts">Functions with multiple active overrides.</param>
/// <param name="Faults">Functions currently marked faulted.</param>
internal sealed record GameFunctionsSummary(int Registered, int Resolved, int Hooked, int Subscribers, int Overrides, int Conflicts, int Faults);

// Keep the runtime's logical subscriptions separate from the underlying hooks.json counts.
internal sealed record CommunityFunction(string Id, string State, int Hooks, string[] Overrides)
{
    internal static CommunityFunction[] Snapshot() => LibraryGameCatalog.Snapshot()
        .Select(row => new CommunityFunction(row.Id, row.State, row.Subscribers.Length, row.Overrides))
        .OrderBy(row => row.Id, StringComparer.Ordinal).ToArray();
}

/// <summary>What kiln/state/hooks.json says: the game functions Kiln and others hook, by owner.</summary>
/// <param name="Targets">Game functions with a hook.</param>
/// <param name="Links">Hooks on them (every owner's).</param>
/// <param name="Patches">Code patches in the game's code.</param>
/// <param name="Foreign">Hooks other tools put there (outside Kiln).</param>
/// <param name="Overlaps">Places two owners patch.</param>
/// <param name="Owners">Hooks per owner (in words), the most first.</param>
internal sealed record HooksSummary(int Targets, int Links, int Patches, int Foreign, int Overlaps, IReadOnlyList<(string Owner, int Links)> Owners)
{
    /// <summary>Summary of the game functions registry from hooks.json when present, else null.</summary>
    public GameFunctionsSummary? GameFunctions { get; init; }

    /// <summary>Distinct canonical game function names reported on hook targets, in order.</summary>
    public IReadOnlyList<string> TargetGameFunctions { get; init; } = [];

    /// <summary>The summary of hooks.json's text, or null when it is not one.</summary>
    public static HooksSummary? Read(string json, Func<string, string?> modName)
    {
        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 32 });
            var r = doc.RootElement;
            if (r.ValueKind != JsonValueKind.Object) return null;
            int targets = 0, links = 0;
            var owners = new Dictionary<string, int>(StringComparer.Ordinal);
            var targetFuncSeen = new HashSet<string>(StringComparer.Ordinal);
            var targetFuncs = new List<string>();
            if (r.TryGetProperty("targets", out var t) && t.ValueKind == JsonValueKind.Array)
                foreach (var x in t.EnumerateArray())
                {
                    targets++;
                    if (x.ValueKind != JsonValueKind.Object) continue;
                    if (targetFuncs.Count < 512 && x.TryGetProperty("gameFunction", out var gfProp) && gfProp.ValueKind == JsonValueKind.String)
                    {
                        var gfName = gfProp.GetString()?.Trim();
                        if (!string.IsNullOrEmpty(gfName) && targetFuncSeen.Add(gfName))
                            targetFuncs.Add(gfName);
                    }
                    if (!x.TryGetProperty("links", out var ls) || ls.ValueKind != JsonValueKind.Array) continue;
                    foreach (var l in ls.EnumerateArray())
                    {
                        links++;
                        var who = l.ValueKind == JsonValueKind.Object && l.TryGetProperty("owner", out var o) && o.ValueKind == JsonValueKind.String
                            ? o.GetString() ?? "" : "";
                        var name = OwnerName(who, modName);
                        owners[name] = owners.GetValueOrDefault(name) + 1;
                    }
                }
            var patches = r.TryGetProperty("codePatches", out var cp) && cp.ValueKind == JsonValueKind.Object && cp.TryGetProperty("total", out var tot) &&
                          tot.TryGetInt32(out var n) ? n : 0;
            var foreign = r.TryGetProperty("foreign", out var f) && f.ValueKind == JsonValueKind.Array ? f.GetArrayLength() : 0;
            var overlaps = r.TryGetProperty("overlaps", out var ov) && ov.ValueKind == JsonValueKind.Array ? ov.GetArrayLength() : 0;
            GameFunctionsSummary? gameFunctions = null;
            if (r.TryGetProperty("gameFunctions", out var gf) && gf.ValueKind == JsonValueKind.Object &&
                gf.TryGetProperty("counts", out var counts) && counts.ValueKind == JsonValueKind.Object)
            {
                gameFunctions = new GameFunctionsSummary(
                    CountOf(counts, "registered"),
                    CountOf(counts, "resolved"),
                    CountOf(counts, "hooked"),
                    CountOf(counts, "subscribers"),
                    CountOf(counts, "overrides"),
                    CountOf(counts, "conflicts"),
                    CountOf(counts, "faults"));
            }
            return new HooksSummary(targets, links, patches, foreign, overlaps,
                owners.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key, StringComparer.CurrentCultureIgnoreCase).Select(kv => (kv.Key, kv.Value)).ToArray())
            {
                GameFunctions = gameFunctions,
                TargetGameFunctions = targetFuncs,
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static int CountOf(JsonElement o, string name) =>
        o.TryGetProperty(name, out var v) && v.TryGetInt32(out var n) && n >= 0 ? n : 0;

    /// <summary>A hook's owner in words ("kiln" -> Kiln, "service:kiln-markers.dll" -> "Markers service", "mod:x" -> its name).</summary>
    public static string OwnerName(string who, Func<string, string?> modName)
    {
        if (who.Length == 0) return KilnText.T("toolspage.unknown_owner");
        if (who.Equals("kiln", StringComparison.OrdinalIgnoreCase)) return KilnText.T("toolspage.kiln");
        var colon = who.IndexOf(':');
        if (colon < 0) return modName(who) ?? TextFit.Humanize(who);
        var kind = who[..colon];
        var file = Path.GetFileNameWithoutExtension(who[(colon + 1)..]);
        if (file.StartsWith("kiln-", StringComparison.OrdinalIgnoreCase)) file = file[5..];
        var name = modName(file) ?? TextFit.Humanize(file);
        return kind switch
        {
            "service" => KilnText.T("toolspage.source.service", ("name", name)),
            "plugin" or "early" or "hooks" => KilnText.T("toolspage.source.plugin", ("name", name)),
            "native" => KilnText.T("toolspage.source.native", ("name", name)),
            _ => name,
        };
    }
}

/// <summary>Small words of the Tools page.</summary>
internal static class ToolsWords
{
    /// <summary>A count in the player's digits.</summary>
    public static string N(long n) => n.ToString("N0", CultureInfo.CurrentCulture);
}
