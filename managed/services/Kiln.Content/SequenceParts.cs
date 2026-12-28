// SPDX-License-Identifier: MIT
using System.Text.Json.Nodes;
namespace Kiln;

/// <summary>Older games and a change to the first part of a sequence that has several. The content state names that part by the sequence's plain GUID, which a game
/// with a Kiln before 0.2.0-dev.33.42 takes for every part, as in a data pack: it applies the whole state, then reports each value a later part has no place for as
/// an error, and a server with added buffs refused the player for that. The server knows these errors beforehand (kiln.content lists them) and takes an answer
/// with them, and no other, as applied.</summary>
internal static class SequenceParts
{
    /// <summary>In the exported document only: sequence GUID -> path -> the errors, in an older game's words (kiln.content gd_export). Never sent.</summary>
    internal const string Key = "@parts";

    /// <summary>An apply's report has at most this many errors, and so does the count in a game's answer (packs.cpp apply_result_json, since 0.2.0-dev.29).</summary>
    internal const int Reported = 8;

    /// <summary>How many of them the answer shows (<see cref="ContentSync.MakeApplyAck"/>).</summary>
    private const int Shown = 4;

    private const string Section = "sequences";

    /// <summary>Server: the document to send, without <see cref="Key"/>. Without any, the document as it was, byte for byte. The sequences an older game reports
    /// errors for go last in it: an answer counts only the first <see cref="Reported"/> and shows fewer, and an error of anything else then comes before them.
    /// <paramref name="older"/>: all the errors such a game finds, in its order; two lists where one that reads
    /// <see cref="UncheckedReferences"/> finds others than one that does not.</summary>
    internal static string Apart(string json, out IReadOnlyList<IReadOnlyList<string>> older)
    {
        older = [];
        if (!json.Contains("\"" + Key + "\"", StringComparison.Ordinal) || JsonNode.Parse(json) is not JsonObject doc) return json;
        if (!doc.Remove(Key, out var node) || node is not JsonObject parts) return doc.ToJsonString();
        if (doc[Section] is JsonObject sent)
        {
            foreach (var id in sent.Select(x => x.Key).Where(parts.ContainsKey).ToList()) MoveLast(sent, id);
            // a later part's own values after them: an older game puts the first part's there, and the last one stays
            foreach (var id in sent.Select(x => x.Key).Where(k => k.IndexOf('#') is > 0 and var at && parts.ContainsKey(k[..at])).ToList()) MoveLast(sent, id);
            MoveLast(doc, Section);
        }
        var lists = new List<IReadOnlyList<string>> { Errors(doc, parts) };
        if (doc.ContainsKey(UncheckedReferences.Key))
        {
            var whole = doc.DeepClone().AsObject();
            UncheckedReferences.Back(whole);
            var errors = Errors(whole, parts);
            if (!errors.SequenceEqual(lists[0])) lists.Add(errors);
        }
        older = lists.Where(l => l.Count > 0).ToList();
        return doc.ToJsonString();
    }

    private static void MoveLast(JsonObject o, string key)
    {
        if (o.Remove(key, out var value)) o.Add(key, value);
    }

    /// <summary>What an older game's apply of <paramref name="doc"/> reports: as kiln.content's gd_pack_sections, by entry, sorted, each once, 20 at most.</summary>
    private static List<string> Errors(JsonObject doc, JsonObject parts)
    {
        var all = new List<string>();
        if (doc[Section] is not JsonObject sent) return all;
        foreach (var (id, body) in sent)
        {
            if (parts[id] is not JsonObject paths || body is not JsonObject values) continue;
            var lines = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var (path, _) in values)
                if (paths[path] is JsonArray says)
                    lines.UnionWith(says.Select(x => (string?)x).OfType<string>());
            all.AddRange(lines.Take(20));
            if (lines.Count > 20) all.Add($"... and {lines.Count - 20} more");
        }
        return all;
    }

    /// <summary>Whether the errors in a failed answer are the ones an older game finds in the state it got, all of them and no other: as many as it reports, and
    /// each one shown among them. <paramref name="programs"/>: this game may report <see cref="ContentSync.OlderClientProgramRefresh"/> before them. Pure (tests).</summary>
    internal static bool Explain(ContentSync.AckMsg a, IReadOnlyList<IReadOnlyList<string>> older, bool programs)
    {
        const string first = ContentSync.OlderClientProgramRefresh + "; ";
        return a.Result == 1 && older.Any(errors => Same(a.Errors, a.Detail, errors, Shown) ||
            programs && a.Errors > 0 && a.Detail.StartsWith(first, StringComparison.Ordinal) && Same(a.Errors - 1, a.Detail[first.Length..], errors, Shown - 1));
    }

    private static bool Same(uint count, string detail, IReadOnlyList<string> errors, int shown)
    {
        if (count != errors.Count && count != Math.Min(errors.Count, Reported)) return false;  // before 0.2.0-dev.29 a report had them all
        var open = new HashSet<string>(errors, StringComparer.Ordinal);
        for (var left = Math.Min(errors.Count, shown); left > 0; left--)
        {
            var end = left > 1 ? "; " : "";
            if (open.FirstOrDefault(e => left > 1 ? detail.StartsWith(e + end, StringComparison.Ordinal) : detail == e) is not { } hit) return false;
            open.Remove(hit);
            detail = detail[(hit.Length + end.Length)..];
        }
        return true;
    }
}
