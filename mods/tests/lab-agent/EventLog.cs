// SPDX-License-Identifier: MIT
using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace LabBotTest;

/// <summary>What happened on this server since it started, in order: one JSON object per event, with <c>event</c>,
/// <c>step</c> and <c>utc</c> first. Every event is handed to <c>write</c> as one line at once (events.jsonl) and kept here
/// for the scripts that wait for one. No game type is used here: Kiln.Network.Tests compiles this file.</summary>
/// <param name="write">Gets each line, with its line feed.</param>
/// <param name="utcNow">The time now.</param>
/// <param name="before">How many lines events.jsonl has already (the mod was loaded again): the numbers go on after them.</param>
internal sealed partial class EventLog(Action<string> write, Func<DateTime> utcNow, long before = 0)
{
    /// <summary>How many events a script can still ask for; the file has them all.</summary>
    internal const int Kept = 20000;

    private static readonly HashSet<string> OwnFields = ["event", "step", "utc", "n", "start", "who"];
    private readonly List<JsonObject> _events = [];
    private readonly long _first = before;
    private long _gone = before;  // the events up to this number are only in the file

    /// <summary>The server step now.</summary>
    internal ulong Step { get; set; }

    /// <summary>The number of the last event: its line in events.jsonl, from 1.</summary>
    internal long Last => _gone + _events.Count;

    /// <summary>The number up to which events after <paramref name="since"/> are no longer kept here; null when all are.</summary>
    internal long? Forgotten(long since) => _gone > _first && since < _gone ? _gone : null;

    /// <summary>Notes an event; returns its number.</summary>
    /// <exception cref="ArgumentException">A name or field scenarios could not use.</exception>
    internal long Add(string name, JsonObject? fields = null)
    {
        if (!Name().IsMatch(name) && name is not ("mark" or "fault"))  // the agent's own two without a point (labs/EVENTS.md)
            throw new ArgumentException($"'{name}' is no event name: lower-case words with a point between them, such as 'part-moves.done'");
        var line = new JsonObject
        {
            ["event"] = name, ["step"] = Step, ["utc"] = utcNow().ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture),
        };
        foreach (var (key, value) in fields ?? new JsonObject())
        {
            if (OwnFields.Contains(key)) throw new ArgumentException($"event '{name}': the field '{key}' is the log's own");
            line[key] = value?.DeepClone();
        }
        _events.Add(line);
        write(line.ToJsonString() + "\n");
        if (_events.Count > Kept)
        {
            _events.RemoveRange(0, Kept / 10);
            _gone += Kept / 10;
        }
        return Last;
    }

    /// <summary>Refuses a number no event has had yet: a script that waits from there would wait for nothing.</summary>
    /// <exception cref="ArgumentException"><paramref name="since"/> is after the last event.</exception>
    internal long Known(long since) => since <= Last ? since
        : throw new ArgumentException($"there is no event {since} yet, the last is {Last} (a number from before the server started again?)");

    /// <summary>The events after number <paramref name="since"/>, oldest first.</summary>
    internal IEnumerable<(long N, JsonObject Event)> After(long since)
    {
        for (var i = Math.Max(0, since - _gone); i < _events.Count; i++) yield return (_gone + i + 1, _events[(int)i]);
    }

    /// <summary>The last events in a few words, for the message of a wait that ended in vain.</summary>
    internal string Tail(int count) =>
        _events.Count == 0 ? "none" : string.Join(", ", _events.TakeLast(count).Select(e => $"{e["event"]} (step {e["step"]})"));

    /// <summary>Whether <paramref name="e"/> is called <paramref name="name"/> and has every field of
    /// <paramref name="where"/> with that value.</summary>
    internal static bool Is(JsonObject e, string name, JsonObject? where) =>
        (string?)e["event"] == name && (where is null || where.All(w => Same(e[w.Key], w.Value)));

    // 16 and 16.0 are the same number: one side is a script's JSON, the other this server's uint or double
    private static bool Same(JsonNode? a, JsonNode? b) =>
        Number(a) is { } x && Number(b) is { } y ? x == y : JsonNode.DeepEquals(a, b);

    private static double? Number(JsonNode? n) =>
        n is JsonValue && n.GetValueKind() == System.Text.Json.JsonValueKind.Number ? double.Parse(n.ToJsonString(), CultureInfo.InvariantCulture) : null;

    [GeneratedRegex(@"^[a-z0-9][a-z0-9_-]*(\.[a-z0-9_-]+)+$")]
    private static partial Regex Name();
}

/// <summary>A script waiting for <c>count</c> events of one of the <c>names</c> after event <c>since</c>. Events that came
/// before the question count, so a script can act first and ask afterwards.</summary>
internal sealed class EventWait(IReadOnlyList<string> names, JsonObject? where, int count, long since, double within)
{
    private readonly JsonArray _found = [];
    private long _new;  // looked at since the question
    private double _waited;

    /// <summary>Looks at what is new in <paramref name="log"/>, <paramref name="seconds"/> after the last look. The answer
    /// when the wait is over (all came, or the time is up), else null.</summary>
    internal JsonObject? Look(EventLog log, double seconds)
    {
        _waited += seconds;
        foreach (var (n, e) in log.After(since + _new))
        {
            _new = n - since;
            if (!names.Any(name => EventLog.Is(e, name, where))) continue;
            var found = (JsonObject)e.DeepClone();
            found["n"] = n;
            _found.Add(found);
            if (_found.Count == count) return new JsonObject { ["events"] = _found, ["last"] = n };
        }
        if (_waited < within) return null;
        return new JsonObject
        {
            ["ok"] = false, ["timeout"] = true, ["events"] = _found, ["last"] = since + _new,
            ["error"] = $"no {(count == 1 ? "" : $"{count} times ")}'{string.Join("' or '", names)}'{(where is { Count: > 0 } ? " with " + where.ToJsonString() : "")} within {within:0.#} s " +
                        $"after event {since}: {_found.Count} of {count} came. The last events: {log.Tail(6)}" +
                        (log.Forgotten(since) is { } gone ? $". Those up to event {gone} are only in events.jsonl" : ""),
        };
    }
}
