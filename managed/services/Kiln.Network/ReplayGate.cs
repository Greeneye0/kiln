// SPDX-License-Identifier: MIT
// Effect replay at the join (0.2.0-dev.32, J3c; docs/kiln/network.md "Effect replay at the join"). A ShroudForge or EML package whose Lua
// a game update broke can be replayed from its recorded effect, opted in per package on each side
// (docs/kiln/modding/registries/README.md "Effect replay"). Each side's start knows, per package its change journal lists, whether the
// package ran, was replayed (and from which record) or failed and was not replayed; HELLO and WELCOME carry that as one handshake property,
// and the server names every package that one side replays and the other does not, so the player is told which package and what to do
// instead of only "registry boot values differ". Mechanism, not policy: a difference alone never refuses a join. The server (network.json
// replaySync) or a mod (Network.ReplaySync) can turn on replay sync: a joining Kiln client then opts in, in its own opt-in file, each
// package the server replays that it has a record of, and is told a restart applies it (it replays from its own record; a record is
// never sent).
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Kiln;

internal static partial class ReplayGate
{
    /// <summary>The handshake property: <c>1:</c> then <c>&lt;who&gt;=r:&lt;16 hex&gt;</c> (replayed, the digest of the recorded effect: its fields and values), <c>=a</c> (its Lua
    /// ran) or <c>=f</c> (its Lua failed and it is not replayed), comma-separated in ordinal order of who (<c>shroudforge:&lt;id&gt;</c>,
    /// <c>eml:&lt;id&gt;</c>); a list cut to <see cref="MaxValueBytes"/> lists a prefix and ends in the part <c>+</c>. <c>1:</c> alone: the
    /// start lists no package. Absent: an older Kiln, or a start whose stage did not run.</summary>
    internal const string Key = "kiln.registry.replay";
    /// <summary>WELCOME: <c>1</c> when the server's replay sync is on.</summary>
    internal const string SyncKey = "kiln.registry.replay.sync";
    internal const int MaxValueBytes = 2048;

    internal enum State { Ran, Replayed, Failed }
    internal readonly record struct Package(State State, string Record);

    [GeneratedRegex("^(shroudforge|eml):[A-Za-z0-9._-]{1,80}$")]
    private static partial Regex WhoPattern();

    /// <summary>Tests: this process's encoded property instead of Kiln.Host's.</summary>
    internal static Func<string?>? TestSource;
    private static Func<string?>? _host;

    private static string? HostValue()
    {
        try
        {
            if (_host is null)
            {
                var host = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "Kiln.Host");
                var method = host?.GetType("Kiln.Host.BootFingerprint")?.GetMethod("ReplayCurrent", BindingFlags.Static | BindingFlags.NonPublic, Type.EmptyTypes);
                if (method?.ReturnType == typeof(string)) _host = method.CreateDelegate<Func<string?>>();
            }
            return _host?.Invoke();
        }
        catch (Exception) { return null; }
    }

    private static int _cutLogged;

    /// <summary>This process's property value for one frame, or null when its start has none (an older native service, no stage).</summary>
    internal static string? Own() => Own(out _);

    /// <summary>The same, and <paramref name="whole"/>: every package, for a handshake that goes in parts and for this side's own
    /// comparison.</summary>
    internal static string? Own(out string? whole)
    {
        whole = null;
        try
        {
            if (TestSource is { } test) return test() is { } v && Decode(v) is not null ? whole = v : null;
            if (HostValue() is not { } json) return null;
            using var doc = JsonDocument.Parse(json);
            var value = FromSync(doc.RootElement, out var left);
            whole = left > 0 ? FromSync(doc.RootElement, out _, int.MaxValue) : value;
            if (left > 0)
                HandshakeNotes.Say(() =>
                {
                    if (Interlocked.Exchange(ref _cutLogged, 1) == 0)
                        NetEngine.Log(LogLevel.Warn, $"effect replay: {left} package(s) do not fit the handshake ({MaxValueBytes} bytes): they are not compared at the join");
                });
            return value;
        }
        catch (Exception) { return null; }
    }

    /// <summary>The property's value from the registry's start snapshot's <c>replaySync</c> object
    /// (<c>{"format": 1, "packages": [{"who", "state": "ran"|"replayed"|"failed", "record"}]}</c>): null when it is not one. Whole entries
    /// within <paramref name="maxBytes"/>: a list that does not fit is a prefix of the ordinal order ending in the part <c>+</c>;
    /// <paramref name="left"/>: how many did not fit (they are not compared, and the peer knows nothing of them).</summary>
    internal static string? FromSync(JsonElement sync, out int left, int maxBytes = MaxValueBytes)
    {
        left = 0;
        if (sync.ValueKind != JsonValueKind.Object ||
            !sync.TryGetProperty("format", out var f) || f.ValueKind != JsonValueKind.Number || f.GetInt32() != 1 ||
            !sync.TryGetProperty("packages", out var list) || list.ValueKind != JsonValueKind.Array) return null;
        var rows = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var p in list.EnumerateArray())
        {
            if (p.ValueKind != JsonValueKind.Object || !p.TryGetProperty("who", out var w) || w.GetString() is not { } who || !WhoPattern().IsMatch(who) ||
                !p.TryGetProperty("state", out var s)) continue;
            var record = p.TryGetProperty("record", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() : null;
            var code = s.GetString() switch
            {
                "ran" => "a",
                "failed" => "f",
                "replayed" when record is { Length: 16 } && record.AsSpan().IndexOfAnyExcept("0123456789abcdef") < 0 => "r:" + record,
                _ => null,
            };
            if (code != null) rows.TryAdd(who, code);
        }
        var all = new StringBuilder("1:");
        foreach (var (who, code) in rows) all.Append(all.Length > 2 ? "," : "").Append(who).Append('=').Append(code);
        if (all.Length <= maxBytes) return all.ToString();
        // review-j3c: cut to its budget, a prefix of the ordinal order ending in the marker "+": the peer then knows that a package
        // after the last one listed is not known, never that this side does not have it
        var sb = new StringBuilder("1:");
        var listed = 0;
        foreach (var (who, code) in rows)
        {
            var cost = (listed == 0 ? 0 : 1) + who.Length + 1 + code.Length;
            if (sb.Length + cost > maxBytes - 2) break;
            if (listed > 0) sb.Append(',');
            sb.Append(who).Append('=').Append(code);
            listed++;
        }
        left = rows.Count - listed;
        return sb.Append(listed == 0 ? "+" : ",+").ToString();
    }

    /// <summary>A peer's property back: who -> state. Null: absent, malformed or another version (compares nothing).</summary>
    internal static Dictionary<string, Package>? Decode(string? value) => Decode(value, out _);

    /// <summary>The same, and <paramref name="cutAfter"/>: for a list cut to its budget (it ends in the part <c>+</c>), the last package
    /// it lists ("" when none): a package after it in ordinal order is not known on that side. Null when the list is whole.</summary>
    internal static Dictionary<string, Package>? Decode(string? value, out string? cutAfter)
    {
        cutAfter = null;
        if (value is null || !value.StartsWith("1:", StringComparison.Ordinal)) return null;  // as long as its frame or its whole allowed
        var d = new Dictionary<string, Package>(StringComparer.Ordinal);
        var parts = value[2..].Split(',', StringSplitOptions.RemoveEmptyEntries);
        string? last = null;
        for (var i = 0; i < parts.Length; i++)
        {
            var part = parts[i];
            if (part == "+" && i == parts.Length - 1)
            {
                cutAfter = last ?? "";
                break;
            }
            var eq = part.LastIndexOf('=');
            if (eq <= 0) return null;
            var who = part[..eq];
            var code = part[(eq + 1)..];
            if (!WhoPattern().IsMatch(who) || d.ContainsKey(who)) return null;
            Package? p = code switch
            {
                "a" => new Package(State.Ran, ""),
                "f" => new Package(State.Failed, ""),
                _ when code.StartsWith("r:", StringComparison.Ordinal) && code.Length == 18 && code.AsSpan(2).IndexOfAnyExcept("0123456789abcdef") < 0 =>
                    new Package(State.Replayed, code[2..]),
                _ => null,
            };
            if (p is null) return null;
            d[who] = p.Value;
            if (last is null || string.CompareOrdinal(who, last) > 0) last = who;
        }
        return d;
    }

    /// <summary>A package a side's cut list does not reach (review-j3c): not listed, and after the last one it lists, so that side's state of
    /// it is not known (never "does not have that package").</summary>
    private static bool Unknown(string who, bool listed, string? cutAfter) => !listed && cutAfter is not null && string.CompareOrdinal(who, cutAfter) > 0;

    /// <summary>"big_stacks (ShroudForge package)", as the Conflicts page names one.</summary>
    internal static string Label(string who)
    {
        var colon = who.IndexOf(':');
        var kind = who[..colon] == "eml" ? "EML package" : "ShroudForge package";
        return $"{who[(colon + 1)..]} ({kind})";
    }

    /// <summary>One sentence per package that one side replays and the other does not (or both replay from different records), for
    /// the player (WELCOME warnings) and the server's log. Empty when either side sent nothing (an older peer) or they agree.
    /// <paramref name="sync"/>: the server's replay sync is on (the client follows it: a restart applies it). <paramref name="all"/>:
    /// a line for every package (for a WELCOME that can go in parts), not <see cref="MaxLines"/>.</summary>
    internal static List<string> Differences(string? server, string? client, bool sync, bool all = false)
    {
        var lines = new List<string>();
        var s = Decode(server, out var sCut);
        var c = Decode(client, out var cCut);
        if (s is null || c is null) return lines;
        var names = new List<string>();
        foreach (var who in s.Keys.Union(c.Keys).OrderBy(k => k, StringComparer.Ordinal))
        {
            var hs = s.TryGetValue(who, out var sp);
            var hc = c.TryGetValue(who, out var cp);
            if (Unknown(who, hs, sCut) || Unknown(who, hc, cCut)) continue;  // past a side's cut (review-j3c): not known there
            var sr = hs && sp.State == State.Replayed;
            var cr = hc && cp.State == State.Replayed;
            var name = Label(who);
            var count = lines.Count;
            if (sr && cr)
            {
                if (sp.Record != cp.Record)
                    lines.Add($"Effect replay differs: this server and your game replay different recorded effects of {name} (their recorded values differ). " +
                              "Its values on your game may differ from the server's.");
            }
            else if (sr)
            {
                var yours = !hc ? "your game does not have that package"
                          : cp.State == State.Ran ? "its Lua ran on your game instead"
                          : "your game does not replay it (not opted in there, or no record of it)";
                lines.Add($"Effect replay differs: this server replays the recorded effect of {name}, whose Lua does not run on its game build; {yours}. " +
                          (sync ? "This server syncs effect replay: your game opts it in too; restart the game to replay it."
                                : "To match the server, opt it in on your game (Kiln Launcher, Conflicts page, Effect replay) and restart the game."));
            }
            else if (cr)
            {
                var theirs = !hs ? "this server does not have that package"
                           : sp.State == State.Ran ? "its Lua runs on the server"
                           : "the server does not replay it (not opted in there, or no record of it)";
                lines.Add($"Effect replay differs: your game replays the recorded effect of {name}; {theirs}. Its values on your game may differ from the server's.");
            }
            if (lines.Count > count) names.Add(name);
        }
        return all ? lines : Bounded(lines, names);
    }

    /// <summary>The most lines <see cref="Differences"/> gives (review-j3c): WELCOME is one frame (with the mods, channels and properties,
    /// within the transport's 8000 bytes), and a warning over 2048 bytes does not decode on the client, so many differing packages
    /// once kept a joining player out. The first packages are named in full, one more line names the rest.</summary>
    internal const int MaxLines = 4;
    /// <summary>The bytes those lines take at most, together.</summary>
    internal const int MaxLinesBytes = 2048;

    private static List<string> Bounded(List<string> lines, List<string> names)
    {
        if (lines.Count <= MaxLines) return lines;
        var kept = lines.Take(MaxLines - 1).ToList();
        var rest = names.Skip(MaxLines - 1).ToList();
        var budget = MaxLinesBytes - kept.Sum(l => Encoding.UTF8.GetByteCount(l));
        const string tail = ". The Conflicts page (Effect replay) on each side shows what it replays.";
        var sb = new StringBuilder($"Effect replay differs for {rest.Count} more package(s) too: ");
        var named = 0;
        foreach (var n in rest)
        {
            var add = (named == 0 ? "" : ", ") + n;
            var more = rest.Count - named - 1;
            if (Encoding.UTF8.GetByteCount(sb.ToString() + add + (more > 0 ? $" and {more} more" : "") + tail) > budget) break;
            sb.Append(add);
            named++;
        }
        if (named < rest.Count) sb.Append(named == 0 ? $"{rest.Count} of them" : $" and {rest.Count - named} more");
        kept.Add(sb.Append(tail).ToString());
        return kept;
    }

    // ---- replay sync (the client's side) ----

    /// <summary>Tests: the opt-in file's path instead of <c>kiln/data/content/registry/replay/opt-in.json</c>.</summary>
    internal static string? TestOptInPath;
    internal static string OptInPath() => TestOptInPath ?? Path.Combine(KilnPaths.Root, "data", "content", "registry", "replay", "opt-in.json");

    /// <summary>A joined client of a server whose replay sync is on: every package the server replays that this game has a record of is
    /// opted in in this game's own opt-in file (the others it holds are kept; a file it cannot read is never written over). The server's
    /// sync wins over the player's own choice: a package this game opted out of (false) is opted in too (owner decision, 0.2.0-dev.32). Returns the line for the player (null: nothing
    /// to change). The start's stage reads the file, so a restart applies it; this game replays from its own record of the package.</summary>
    internal static string? Follow(string? server, out string? error)
    {
        error = null;
        var s = Decode(server);
        if (s is null) return null;
        // review-j3c: only a package this game has a record of (a server's list never opts in anything else; nothing is fetched)
        var want = s.Where(kv => kv.Value.State == State.Replayed && HasRecord(kv.Key)).Select(kv => kv.Key).OrderBy(k => k, StringComparer.Ordinal).ToList();
        if (want.Count == 0) return null;
        var path = OptInPath();
        JsonObject doc;
        try
        {
            if (File.Exists(path))
            {
                var node = JsonNode.Parse(File.ReadAllText(path));
                if (node is not JsonObject o || o["format"]?.GetValue<int>() != 1 || o["packages"] is not JsonObject)
                    return Fail(out error, $"{path} is not an effect replay opt-in file this Kiln reads: it is left as it is");
                doc = o;
            }
            else doc = new JsonObject { ["format"] = 1, ["packages"] = new JsonObject() };
        }
        catch (Exception e)
        {
            return Fail(out error, $"{path} cannot be read ({e.Message}): it is left as it is");
        }
        var packages = (JsonObject)doc["packages"]!;
        var added = new List<string>();
        foreach (var who in want)
        {
            if (packages[who] is JsonValue v && v.TryGetValue<bool>(out var on) && on) continue;
            packages[who] = true;
            added.Add(who);
        }
        if (added.Count == 0) return null;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, doc.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n");
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception e)
        {
            return Fail(out error, $"{path} could not be written ({e.Message})");
        }
        var names = string.Join(", ", added.Select(Label));
        return $"This server syncs effect replay: your game now opts in {names} as the server does; restart the game to replay {(added.Count == 1 ? "it" : "them")} " +
               "(from your game's own record; without one nothing is replayed)";
    }

    /// <summary>The stand-in mod id of a package, as the native stage names it and its record (replay.cpp mod_id_of): <c>replay.sf.&lt;id&gt;</c>
    /// or <c>replay.eml.&lt;id&gt;</c> in lower case; an id with a capital letter, or one too long, cut and told apart by 8 hex digits of the
    /// SHA-256 of <paramref name="who"/>.</summary>
    internal static string ModIdOf(string who)
    {
        var colon = who.IndexOf(':');
        var kind = colon < 0 ? "" : who[..colon];
        var raw = colon < 0 ? who : who[(colon + 1)..];
        var id = "replay." + (kind == "eml" ? "eml." : "sf.") + raw.ToLowerInvariant();
        if (raw.Any(char.IsAsciiLetterUpper) || id.Length > 64)
            id = id[..Math.Min(id.Length, 55)] + "." + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(who)))[..8].ToLowerInvariant();
        return id;
    }

    /// <summary>This game keeps a record of the package's effect (<c>replay/&lt;mod id&gt;.json</c> beside the opt-in file).</summary>
    internal static bool HasRecord(string who)
    {
        try { return File.Exists(Path.Combine(Path.GetDirectoryName(OptInPath())!, ModIdOf(who) + ".json")); }
        catch (Exception) { return false; }
    }

    private static string? Fail(out string? error, string why)
    {
        error = why;
        return null;
    }
}
