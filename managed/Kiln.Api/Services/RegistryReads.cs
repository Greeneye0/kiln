// SPDX-License-Identifier: MIT
// Kiln's own reads of the game's definitions go through the registries (the Gate's one reader: owner decision 8, dev.32
// round 3 lane G3, out/gate-design/DESIGN.md 10.2). The old read APIs (Items.Get and ItemInfo, Creatures.Templates,
// Progression.Tree, Gameplay.Recipe, WorldProgress.LimitsAt, the gear formulas of Kiln.Content and Kiln.Blocks) answer
// with the registry's resolved value: every mod's registry edits, Kiln's older paths (data packs, Content code, boot
// documents) and other loaders' writes over the game's own data, as registry.json and the Conflicts page show it. None
// of them keeps a parser of game bytes of its own any more.
//
// Two ways in, both kiln.content's (the definitions binder):
//  - Rows: the fields any writer changed, with the registry's result (kiln.registry report_json, registry.json's body).
//    One read per registry generation, and no preparation of the registry's values: a field no row names holds the
//    game's own value, the value a service's catalog already reads from the game (its binder). kiln.registry also
//    rebuilds the rows within a generation (a write after its last report: another loader's, a Content code writer over
//    the registry's layer; "no new generation, no ready event"), so the same generation's report is read again when
//    kiln.registry's report number moves (status' report, 0.2.0-dev.32; an older one: every RecheckEveryMs) and published
//    only when it changed; readers key their caches on RegistryRows.Revision. Never waits:
//    a newer report is read on a worker while the previous rows answer (a test's backend reads at once).
//  - Stable / Advanced: one field of a registry (the resolved view) or of an advanced view (kiln.registry.view, Kiln names
//    the J1 views derive from the game's reflection). A registry's first resolved read prepares its values (seconds on a
//    data-only start): on the tick thread that is never done; the read is refused ("preparing") and Kiln prepares them on
//    a worker. Off the tick thread a read may wait for the preparation.
//  - AdvancedMany (fix-views-perf, dev.32): many fields of many entries of an advanced view in one call (kiln.registry.view
//    read_many_json), its answer parsed once (ViewBatch: JsonElement values, no parse per value). The world progress index read
//    ~110k fields one call each (31.6 s on INT3b's lab where the byte reader took 0.33 s).
// Threads: any. Everything here is Kiln-internal; mods read through RegistryViews and Registry.Read.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

// the test projects of the readers that have no friend row in Kiln.Api.csproj (they install RegistryReads.Override)
[assembly: InternalsVisibleTo("Kiln.Quests.Tests")]
[assembly: InternalsVisibleTo("Kiln.Players.Tests")]

namespace Kiln;

/// <summary>The fields any writer changed in one registry generation, with the registry's result (registry.json's rows).
/// A field without a row holds the game's own value.</summary>
internal sealed class RegistryRows
{
    private readonly Dictionary<string, Dictionary<string, Dictionary<string, JsonNode?>>> _rows;

    internal RegistryRows(ulong generation, bool complete, Dictionary<string, Dictionary<string, Dictionary<string, JsonNode?>>> rows)
    {
        Generation = generation;
        Complete = complete;
        _rows = rows;
    }

    /// <summary>The registry generation the rows are of (kiln.registry status: 1 at the start, one more at each
    /// application of the live fields and each live change).</summary>
    public ulong Generation { get; }

    /// <summary>False when registry.json left rows out (its row cap, or a list cut at its first entries): a field without a
    /// row may then still be changed.</summary>
    public bool Complete { get; }

    private static long _revisions;

    /// <summary>This read of registry.json, unique in the process (1 and up): what a reader keys its cache on. A new
    /// generation's rows have a new revision, and so have the rows of a report kiln.registry rebuilt within its generation
    /// (a write after its last report); a report read again that did not change keeps its revision.</summary>
    public ulong Revision { get; } = (ulong)Interlocked.Increment(ref _revisions);

    /// <summary>The registry's result of one field, when a row names it.</summary>
    public bool TryGet(string registry, string id, string field, out JsonNode? result)
    {
        result = null;
        return _rows.TryGetValue(registry, out var ids) && ids.TryGetValue(id, out var fields) && fields.TryGetValue(field, out result);
    }

    /// <summary>The changed fields of one entry (field path to result), or null when none changed.</summary>
    public IReadOnlyDictionary<string, JsonNode?>? Entry(string registry, string id) =>
        _rows.TryGetValue(registry, out var ids) && ids.TryGetValue(id, out var fields) ? fields : null;

    /// <summary>The ids of one registry with a changed field.</summary>
    public IEnumerable<string> Ids(string registry) => _rows.TryGetValue(registry, out var ids) ? ids.Keys : [];

    /// <summary>How many changed fields the rows name, over every registry.</summary>
    public int Count => _rows.Values.Sum(ids => ids.Values.Sum(f => f.Count));

    /// <summary>True when a field of this registry changed.</summary>
    public bool Any(string registry) => _rows.TryGetValue(registry, out var ids) && ids.Count > 0;

    /// <summary>The rows of registry.json's body (<paramref name="json"/>), or null when it is not one.</summary>
    internal static RegistryRows? Parse(string json, ulong statusGeneration)
    {
        JsonNode? doc;
        try
        {
            doc = JsonNode.Parse(json);
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
        if (doc is not JsonObject o) return null;
        var generation = o["generation"] is JsonValue g && g.TryGetValue(out ulong gv) ? gv : statusGeneration;
        var complete = true;
        if (o["truncated"] is JsonObject t && t["fields"] is JsonValue tf && tf.TryGetValue(out long cut) && cut > 0) complete = false;
        var rows = new Dictionary<string, Dictionary<string, Dictionary<string, JsonNode?>>>(StringComparer.Ordinal);
        // a member of another kind is no row (never GetValue<string>, which throws on a number or a list: this runs on a worker)
        static string? Text(JsonNode? n) => n is JsonValue v && v.TryGetValue(out string? s) ? s : null;
        foreach (var row in o["fields"] as JsonArray ?? [])
        {
            if (row is not JsonObject r) continue;
            // the raw tier (an Advanced game member path, a raw map key) is no registry field: Kiln's readers never take it
            if (r["raw"] is not null || r["rawMap"] is not null) continue;
            if (Text(r["registry"]) is not { Length: > 0 } registry || Text(r["id"]) is not { Length: > 0 } id ||
                Text(r["field"]) is not { Length: > 0 } field || !r.ContainsKey("result")) continue;
            if (r["resultEntriesLeftOut"] is not null)
            {
                complete = false;  // a list the report cut: its result is not the whole value
                continue;
            }
            if (!rows.TryGetValue(registry, out var ids)) rows[registry] = ids = new(StringComparer.Ordinal);
            if (!ids.TryGetValue(id, out var fields)) ids[id] = fields = new(StringComparer.Ordinal);
            fields[field] = r["result"]?.DeepClone();
        }
        return new RegistryRows(generation, complete, rows);
    }
}

/// <summary>Kiln's one reader of the game's definitions: the registries (rows, stable views) and the advanced views.</summary>
internal static unsafe class RegistryReads
{
    internal const int Ok = 0, InvalidArgument = 1, NotFound = 2, Unavailable = 3, WrongThread = 4, BufferTooSmall = 5;
    internal const uint PhaseStart = 4, PhaseWorldLoad = 5;

    /// <summary>The native tables, or a test's.</summary>
    internal interface IBackend
    {
        /// <summary>kiln.registry status: false when there is no registry here.</summary>
        bool Status(out uint phase, out ulong generation, out uint edits);
        /// <summary>registry.json's body for the current generation (kiln.registry report_json).</summary>
        int Report(out string json);
        /// <summary>The newest report's number (kiln.registry status' report, 0.2.0-dev.32: one more at each report the stage
        /// makes, a rebuild within a generation included), as of the last <see cref="Status"/>. false: this registry does not
        /// say (an older Kiln): the same generation's report is read again every <see cref="RecheckEveryMs"/>.</summary>
        bool ReportNumber(out ulong report)
        {
            report = 0;
            return false;
        }
        /// <summary>One field of one entry of a view (kiln.registry.view read): a registry's resolved value or an advanced
        /// view's member, as JSON; a refusal's reason in <paramref name="text"/>.</summary>
        int Read(string view, string id, string field, out string text);
        /// <summary>The ids a selector names in a view (kiln.registry.view select), as a JSON array.</summary>
        int Select(string view, string selector, out string text);
        /// <summary>Many fields of many entries of a view in one call (kiln.registry.view read_many_json, 0.2.0-dev.32): the request
        /// and the answer as kiln_registry_view.h describes them. A backend without it (a kiln.registry.view older than its 64-byte
        /// table, a test's that has none) refuses it.</summary>
        int ReadMany(string view, string request, out string text)
        {
            text = "this kiln.registry.view reads one field a call (no read_many_json: older than 0.2.0-dev.32)";
            return Unavailable;
        }
    }

    /// <summary>A test's backend instead of the native tables (null: the native ones). With it every read is made at once,
    /// on the caller's thread, and nothing is prepared on a worker.</summary>
    internal static IBackend? Override
    {
        get => _override;
        set
        {
            _override = value;
            Reset();
        }
    }

    private static IBackend? _override;
    private static readonly object Gate = new();
    private static volatile RegistryRows? _rows;
    private static long _checkedAt = long.MinValue;
    private static ulong _seenGeneration;
    private static uint _seenPhase;
    private static int _refreshing;
    private static volatile bool _prepared;
    private static int _preparing;
    private static long _prepareAfter;
    private static int _prepareFailures;
    private static readonly HashSet<string> Logged = new(StringComparer.Ordinal);

    /// <summary>How often a reader asks kiln.registry whether the generation moved (milliseconds). A test's backend is asked
    /// at every read unless <see cref="NativeRulesInTests"/>.</summary>
    internal static long CheckEveryMs = 100;

    /// <summary>How often the same generation's registry.json is read again (milliseconds; 0: at every check) from a
    /// kiln.registry that gives no report number (before 0.2.0-dev.32; with one, a report is read again when its number
    /// moves). kiln.registry rebuilds its rows without a new generation when a write lands after its last report (its
    /// later-writes look, every 2 to 10 s), so Kiln's readers follow that within about this long. A read that finds the same
    /// text publishes nothing.</summary>
    internal static long RecheckEveryMs = 10_000;

    private static long _readAt;          // when registry.json was last read (Environment.TickCount64)
    private static ulong _readReport;     // the report number of that read (0: none, or a read that failed)
    private static string? _lastReport;   // the text the published rows were read from

    /// <summary>Tests: a test's backend gets the native one's rules (asked at most every <see cref="CheckEveryMs"/>; no
    /// stable read on the tick thread before the registry's values are prepared, which is then done on a worker).</summary>
    internal static bool NativeRulesInTests;

    /// <summary>Whether the caller is on the tick thread (tests replace it).</summary>
    internal static Func<bool> OnTickThread = () => Kiln.Backend.Current.IsTickThread;

    internal static IBackend? Backend() => _override ?? NativeBackend.Instance;

    /// <summary>Forgets every cached read (tests; a test kit's harness between scenarios).</summary>
    internal static void Reset()
    {
        lock (Gate)
        {
            _rows = null;
            _lastReport = null;
            _readAt = 0;
            _readReport = 0;
            _checkedAt = long.MinValue;
            _seenGeneration = 0;
            _seenPhase = 0;
            _prepared = false;
            _prepareAfter = 0;
            _prepareFailures = 0;
            Logged.Clear();
        }
    }

    /// <summary>The registry generation last seen (0 before the registry stage ended, or without a registry). Readers key
    /// their caches on it.</summary>
    internal static ulong Generation
    {
        get
        {
            Poll();
            return _seenPhase >= PhaseStart ? _seenGeneration : 0;
        }
    }

    /// <summary>The registry's changed fields of the latest generation read, or null before the stage ended (or without a
    /// registry). Never waits for a newer generation (read on a worker meanwhile); a test's backend reads it at once.</summary>
    internal static RegistryRows? Rows
    {
        get
        {
            Poll();
            return _seenPhase >= PhaseStart ? _rows : null;
        }
    }

    /// <summary>The registry's resolved value of one field (kiln.registry.view, a stable view). On the tick thread before
    /// the registry's values were prepared this process, refused with reason "preparing" (the preparation is started on a
    /// worker; nothing waits on the tick). Off the tick thread it may wait for the preparation.</summary>
    internal static int Stable(string registry, string id, string field, out JsonNode? value, out string reason)
    {
        value = null;
        if (Backend() is not { } b)
        {
            reason = "no registry here";
            return Unavailable;
        }
        if ((_override is null || NativeRulesInTests) && !_prepared && OnTickThread())
        {
            Prepare();
            reason = "preparing";
            return Unavailable;
        }
        var rc = Read(b, registry, id, field, out value, out reason);
        // only a value proves the registry's values were prepared (a field the view does not have is refused before that)
        if (rc == Ok) _prepared = true;
        return rc;
    }

    /// <summary>One member of an advanced view's entry (kiln.registry.view: Kiln names from the game's reflection, the J1
    /// views), any thread; advanced reads never prepare a registry.</summary>
    internal static int Advanced(string view, string id, string field, out JsonNode? value, out string reason)
    {
        value = null;
        if (Backend() is not { } b)
        {
            reason = "no registry views here";
            return Unavailable;
        }
        return Read(b, view, id, field, out value, out reason);
    }

    /// <summary>The ids a selector names in a view (an id, a glob over ids, a debug name), or null with the reason.</summary>
    internal static IReadOnlyList<string>? Select(string view, string selector, out string reason)
    {
        reason = "";
        if (Backend() is not { } b)
        {
            reason = "no registry views here";
            return null;
        }
        int rc;
        string text;
        try
        {
            rc = b.Select(view, selector, out text);
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException)
        {
            reason = e.Message;
            return null;
        }
        if (rc != Ok)
        {
            reason = text;
            return null;
        }
        try
        {
            return JsonNode.Parse(text) is JsonArray a ? a.Select(x => x?.GetValue<string>() ?? "").Where(x => x.Length > 0).ToArray() : [];
        }
        catch (Exception e) when (e is System.Text.Json.JsonException or InvalidOperationException or FormatException)
        {
            reason = "the view's answer is not a list of ids";
            return null;
        }
    }

    /// <summary>The most ids one AdvancedMany call takes (kiln_registry_view.h: 65536 ids, 256 fields a call).</summary>
    internal const int MaxManyIds = 65536, MaxManyFields = 256;

    /// <summary>Many fields of many entries of an advanced view in one call (kiln.registry.view read_many_json, 0.2.0-dev.32), any
    /// thread: <paramref name="ids"/> the entries in the answer's order (Kiln ids or "guid:&lt;GUID&gt;"; null: every entry, in the
    /// view's order), each value and each refusal as <see cref="Advanced"/> gives it. Null with the reason when the call is refused
    /// (the views not open here, no such view, a request over the limits, a Kiln without the call).
    /// <paramref name="reasons"/>: each refusal's reason in the answer (false: only which fields an entry has no value of).</summary>
    internal static ViewBatch? AdvancedMany(string view, IReadOnlyList<string>? ids, IReadOnlyList<string> fields, out string reason, bool reasons = false)
    {
        if (Backend() is not { } b)
        {
            reason = "no registry views here";
            return null;
        }
        if (ids is { Count: > MaxManyIds } || fields.Count > MaxManyFields)
        {
            reason = $"at most {MaxManyIds} ids and {MaxManyFields} fields a call";
            return null;
        }
        var request = new System.Buffers.ArrayBufferWriter<byte>(64 + (ids?.Count ?? 0) * 40);
        using (var w = new Utf8JsonWriter(request))
        {
            w.WriteStartObject();
            if (ids is null) w.WriteString("ids", "*");
            else
            {
                w.WriteStartArray("ids");
                foreach (var id in ids) w.WriteStringValue(id);
                w.WriteEndArray();
            }
            w.WriteStartArray("fields");
            foreach (var f in fields) w.WriteStringValue(f);
            w.WriteEndArray();
            w.WriteBoolean("reasons", reasons);
            w.WriteEndObject();
        }
        int rc;
        string text = "";
        ReadOnlyMemory<byte> utf8 = default;
        try
        {
            // the native table's answer is parsed as the UTF-8 it is copied in (a world's batches are tens of megabytes)
            rc = b is NativeBackend nb ? nb.ReadManyUtf8(view, request.WrittenSpan, out utf8, out text)
                                       : b.ReadMany(view, Encoding.UTF8.GetString(request.WrittenSpan), out text);
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException)
        {
            reason = e.Message;
            return null;
        }
        if (rc != Ok)
        {
            reason = text.Length > 0 ? text : $"{view}: the batch did not read";
            return null;
        }
        try
        {
            reason = "";
            return utf8.IsEmpty ? ViewBatch.Parse(text, fields.Count) : ViewBatch.Parse(utf8, fields.Count);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException or KeyNotFoundException)
        {
            reason = $"{view}: the batch's answer is not of its form ({e.Message})";
            return null;
        }
    }

    /// <summary>A number of a JSON value (an int or a float), or null.</summary>
    internal static double? Number(JsonNode? v) =>
        v is JsonValue j && j.GetValueKind() == System.Text.Json.JsonValueKind.Number &&
        double.TryParse(j.ToJsonString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d)
            ? d : null;

    /// <summary>A list of numbers of a JSON value, or null when it is not one.</summary>
    internal static double[]? Numbers(JsonNode? v)
    {
        if (v is not JsonArray a) return null;
        var r = new double[a.Count];
        for (var i = 0; i < a.Count; i++)
        {
            if (Number(a[i]) is not { } d) return null;
            r[i] = d;
        }
        return r;
    }

    /// <summary>Writes a line to kiln.log once per text this process.</summary>
    internal static void LogOnce(LogLevel level, string text)
    {
        lock (Gate)
            if (!Logged.Add(text)) return;
        Kiln.Backend.Current.Log(0, level, text);
    }

    private static int Read(IBackend b, string view, string id, string field, out JsonNode? value, out string reason)
    {
        value = null;
        int rc;
        string text;
        try
        {
            rc = b.Read(view, id, field, out text);
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException)
        {
            reason = e.Message;
            return Unavailable;
        }
        if (rc != Ok)
        {
            reason = text.Length > 0 ? text : $"{view}[{id}].{field} did not read";
            return rc;
        }
        try
        {
            value = JsonNode.Parse(text);
            reason = "";
            return Ok;
        }
        catch (System.Text.Json.JsonException)
        {
            reason = $"{view}[{id}].{field}: the answer is not JSON";
            return Unavailable;
        }
    }

    // ---- the generation and the rows

    /// <summary>The registry published a generation (START, a world's application of the live fields; Kiln.Host's ready
    /// relay): its rows are read on a worker now, so a reader's first call after it already has them. Any thread, never waits.</summary>
    internal static void Kick()
    {
        Volatile.Write(ref _checkedAt, long.MinValue);
        Poll();
    }

    private static void Poll()
    {
        var b = Backend();
        if (b is null) return;
        var now = Environment.TickCount64;
        var last = Volatile.Read(ref _checkedAt);  // long.MinValue: never asked (now - MinValue would overflow)
        if ((_override is null || NativeRulesInTests) && CheckEveryMs > 0 && last != long.MinValue && now - last < CheckEveryMs) return;
        Volatile.Write(ref _checkedAt, now);
        if (!b.Status(out var phase, out var generation, out _))
        {
            _seenPhase = 0;
            return;
        }
        _seenPhase = phase;
        _seenGeneration = generation;
        if (phase < PhaseStart) return;
        // this generation's rows are read: read again when kiln.registry's report number moved (a report rebuilt within the
        // generation; 0.2.0-dev.32), or, from a registry that does not say, at the recheck
        var numbered = b.ReportNumber(out var report);
        if (_rows is { } current && current.Generation >= generation &&
            (numbered ? report == Volatile.Read(ref _readReport) : now - Volatile.Read(ref _readAt) < RecheckEveryMs)) return;
        if (_override is not null)
        {
            Volatile.Write(ref _readAt, now);
            Volatile.Write(ref _readReport, report);
            Refresh(b, generation);
            return;
        }
        if (Interlocked.CompareExchange(ref _refreshing, 1, 0) != 0) return;
        Volatile.Write(ref _readAt, now);
        Volatile.Write(ref _readReport, report);  // the number before the text: a report made meanwhile moves it again
        ThreadPool.UnsafeQueueUserWorkItem(state =>
        {
            try
            {
                Refresh(b, generation);
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                LogOnce(LogLevel.Warn, $"registry reads: registry.json could not be read ({e.GetType().Name}: {e.Message}): Kiln's catalogs keep what they read before");
            }
            finally
            {
                Volatile.Write(ref _refreshing, 0);
            }
        }, null);
    }

    private static int _refreshes;

    private static void Refresh(IBackend b, ulong generation)
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        string json;
        int rc;
        try
        {
            rc = b.Report(out json);
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException)
        {
            Volatile.Write(ref _readReport, 0);
            LogOnce(LogLevel.Warn, $"registry reads: registry.json could not be read ({e.Message}): Kiln's catalogs show the game's own values");
            return;
        }
        if (rc != Ok)  // before the stage's report (UNAVAILABLE): asked again at the next check
        {
            Volatile.Write(ref _readReport, 0);
            return;
        }
        if (string.Equals(json, Volatile.Read(ref _lastReport), StringComparison.Ordinal)) return;  // read again: unchanged
        var rows = RegistryRows.Parse(json, generation);
        if (rows is null)
        {
            LogOnce(LogLevel.Warn, "registry reads: registry.json is not a report Kiln can read: Kiln's catalogs show the game's own values");
            return;
        }
        if (!rows.Complete)
            LogOnce(LogLevel.Warn, "registry reads: registry.json left rows out (its row cap): Kiln's catalogs show the game's own value for the fields it does not name");
        var rebuilt = false;
        lock (Gate)
            if (_rows is null || rows.Generation >= _rows.Generation)
            {
                rebuilt = _rows?.Generation == rows.Generation;
                _rows = rows;
                _lastReport = json;
            }
        // the cost, off the tick: kiln.log names the first few generations' reads and any slow one
        var ms = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        var n = Interlocked.Increment(ref _refreshes);
        if (_override is null && (n <= 3 || ms > 50))
            Kiln.Backend.Current.Log(0, LogLevel.Info,
                $"registry reads: generation {rows.Generation}{(rebuilt ? " (registry.json rebuilt within it)" : "")}: {rows.Count} changed field(s) read for Kiln's catalogs in {ms:0.0} ms (registry.json {json.Length / 1024} KiB, a worker)");
    }

    // ---- the preparation of the registry's values, never on the tick thread

    private static void Prepare()
    {
        if (_prepared || Environment.TickCount64 < Volatile.Read(ref _prepareAfter)) return;
        if (Interlocked.CompareExchange(ref _preparing, 1, 0) != 0) return;
        ThreadPool.UnsafeQueueUserWorkItem(state =>
        {
            try
            {
                if (Backend() is not { } b) return;
                // any mapped field of the one-entry registry: the first resolved read prepares the registry's values (it
                // waits for a preparation kiln.content's worker already runs, and takes its base)
                var rc = Read(b, "balance", "game:balance", "levelCap", out _, out var why);
                if (rc == Ok)
                {
                    _prepared = true;
                    return;
                }
                var failures = Interlocked.Increment(ref _prepareFailures);
                Volatile.Write(ref _prepareAfter, Environment.TickCount64 + RetryDelay.Of(failures, 2000, 60000));
                if (failures == 3) LogOnce(LogLevel.Warn, $"registry reads: the registry's values could not be prepared ({why}): Kiln's readers keep the game's own values");
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                Volatile.Write(ref _prepareAfter, Environment.TickCount64 + 60000);
                LogOnce(LogLevel.Warn, $"registry reads: the registry's values could not be prepared ({e.GetType().Name}: {e.Message}): Kiln's readers keep the game's own values");
            }
            finally
            {
                Volatile.Write(ref _preparing, 0);
            }
        }, null);
    }

    /// <summary>For tests: whether the registry's values count as prepared.</summary>
    internal static bool Prepared
    {
        get => _prepared;
        set => _prepared = value;
    }

    // ---- the native tables

    [StructLayout(LayoutKind.Sequential)]
    private struct StatusRow
    {
        public uint Size, Phase;
        public ulong Generation;
        public uint Edits, Refused, Conflicts, World, Flags, Reserved;
        public ulong Report;  // since 0.2.0-dev.32 (Kiln fills it when Size, in and out, is at least 48)
    }

    /// <summary>KilnRegistryApi v1 (kiln_registry.h, 88 bytes).</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct RegistryTable
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<StatusRow*, int> Status;
        public void* SchemaJson, FieldInfo, SubscribeStage, Submit, Read, Select;
        public delegate* unmanaged[Cdecl]<byte*, nuint, nuint*, int> ReportJson;
        public void* SubscribeReady, Unsubscribe;
    }

    /// <summary>KilnRegistryViewApi v1 (kiln_registry_view.h): 48 bytes (dev.32 beta), 56 (kind_fields_json), 64 (read_many_json,
    /// fix-views-perf). Only the members a table's header size holds are read.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct ViewTable
    {
        public ServiceHeader Header;
        public void* Views, Fields;
        public delegate* unmanaged[Cdecl]<NativeStr, NativeStr, NativeStr, byte*, nuint, nuint*, int> Read;
        public delegate* unmanaged[Cdecl]<NativeStr, NativeStr, byte*, nuint, nuint*, int> Select;
        public void* Entry, KindFields;
        public delegate* unmanaged[Cdecl]<NativeStr, NativeStr, byte*, nuint, nuint*, int> ReadMany;
    }

    private const uint ViewTableV1 = 48, ViewTableMany = 64;  // the first table; the one with read_many_json

    private sealed class NativeBackend : IBackend
    {
        private static NativeBackend? _instance;
        private static readonly object Lock = new();
        private readonly RegistryTable* _r;
        private readonly ViewTable* _v;
        private readonly IKilnBackend _from;  // the backend that handed these tables out
        private NativeBackend(RegistryTable* r, ViewTable* v, IKilnBackend from)
        {
            _r = r;
            _v = v;
            _from = from;
        }

        // The tables of the backend that is current: in a game that is the core's, for the whole process. A backend that
        // replaces it (a test's next host, a harness's next scenario) gets its own tables, never the earlier one's (INT3:
        // Kiln.Host.Tests kept a disposed fake's freed table and called it from a worker about 60 s later, exit 139).
        internal static NativeBackend? Instance
        {
            get
            {
                var current = Kiln.Backend.Current;
                if (_instance is { } i && ReferenceEquals(i._from, current)) return i;
                lock (Lock)
                {
                    if (_instance is { } j && ReferenceEquals(j._from, current)) return j;
                    _instance = null;
                    var r = (RegistryTable*)current.Service("kiln.registry", 1);
                    if (r == null || r->Header.Size < (uint)sizeof(RegistryTable) || r->Status == null || r->ReportJson == null) return null;
                    var v = (ViewTable*)current.Service("kiln.registry.view", 1);
                    if (v != null && (v->Header.Size < ViewTableV1 || v->Read == null || v->Select == null)) v = null;
                    return _instance = new NativeBackend(r, v, current);
                }
            }
        }

        public bool Status(out uint phase, out ulong generation, out uint edits)
        {
            var s = new StatusRow { Size = (uint)sizeof(StatusRow) };
            phase = 0;
            generation = 0;
            edits = 0;
            if (_r->Status(&s) != Ok) return false;
            (phase, generation, edits) = (s.Phase, s.Generation, s.Edits);
            Interlocked.Exchange(ref _report, s.Size >= 48 ? (long)Math.Min(s.Report, long.MaxValue) : -1);  // an older kiln.registry fills 40 bytes: no number
            return true;
        }

        private long _report = -1;  // the last Status' report number (-1: the registry gives none)

        public bool ReportNumber(out ulong report)
        {
            var r = Volatile.Read(ref _report);
            report = r < 0 ? 0 : (ulong)r;
            return r >= 0;
        }

        private int _reportBytes = 4096;  // the buffer the last report needed: a report read again fits at the first call

        public int Report(out string json)
        {
            var rc = Text((b, c, l) => _r->ReportJson((byte*)b, c, (nuint*)l), out json, _reportBytes);
            _reportBytes = (int)Math.Min(int.MaxValue / 2, Math.Max(4096L, Encoding.UTF8.GetByteCount(json) + 4096L));
            return rc;
        }

        public int Read(string view, string id, string field, out string text)
        {
            if (_v == null)
            {
                text = "kiln.registry.view is not loaded";
                return Unavailable;
            }
            string result = "";
            var rc = With(view, v => With(id, i => With(field, f => Text((b, c, l) => _v->Read(v, i, f, (byte*)b, c, (nuint*)l), out result))));
            text = result;
            return rc;
        }

        public int Select(string view, string selector, out string text)
        {
            if (_v == null)
            {
                text = "kiln.registry.view is not loaded";
                return Unavailable;
            }
            string result = "";
            var rc = With(view, v => With(selector, s => Text((b, c, l) => _v->Select(v, s, (byte*)b, c, (nuint*)l), out result)));
            text = result;
            return rc;
        }

        private int _manyBytes = 1 << 16;  // the buffer the last batch needed: the next one's first call is that size

        public int ReadMany(string view, string request, out string text)
        {
            var rc = ReadManyUtf8(view, Encoding.UTF8.GetBytes(request), out var utf8, out text);
            if (rc == Ok) text = Encoding.UTF8.GetString(utf8.Span);
            return rc;
        }

        /// <summary>read_many_json with the answer as the UTF-8 it is copied in (<paramref name="answer"/>; a refusal's reason in
        /// <paramref name="reason"/>).</summary>
        internal int ReadManyUtf8(string view, ReadOnlySpan<byte> request, out ReadOnlyMemory<byte> answer, out string reason)
        {
            answer = default;
            reason = "";
            if (_v == null || _v->Header.Size < ViewTableMany || _v->ReadMany == null)
            {
                reason = _v == null ? "kiln.registry.view is not loaded"
                                    : "this kiln.registry.view reads one field a call (no read_many_json: older than 0.2.0-dev.32)";
                return Unavailable;
            }
            var v = Encoding.UTF8.GetBytes(view);
            var buf = new byte[Math.Max(Volatile.Read(ref _manyBytes), 64)];
            while (true)
            {
                nuint len = 0;
                int rc;
                fixed (byte* pv = v)
                fixed (byte* pr = request)
                fixed (byte* b = buf)
                    rc = _v->ReadMany(new NativeStr { Ptr = pv, Len = (nuint)v.Length }, new NativeStr { Ptr = pr, Len = (nuint)request.Length }, b,
                        (nuint)buf.Length, &len);
                if ((long)len < buf.Length)
                {
                    if (rc != Ok)
                    {
                        reason = Encoding.UTF8.GetString(buf, 0, (int)len);
                        return rc == BufferTooSmall ? Unavailable : rc;
                    }
                    answer = buf.AsMemory(0, (int)len);
                    Volatile.Write(ref _manyBytes, (int)Math.Min(64L << 20, Math.Max(1L << 16, (long)len + 4096)));
                    return Ok;
                }
                if (len > int.MaxValue - 1024)
                {
                    reason = "the answer is too large";
                    return Unavailable;
                }
                buf = new byte[(int)len + 1024];  // kiln.registry.view copies the answer it made for the first call again
            }
        }

        // An answer and, on a refusal, its reason: copied text that may need a second, larger call (kiln.registry.view copies the
        // answer it made for the first again, since 0.2.0-dev.32).
        private static int Text(Func<nint, nuint, nint, int> call, out string text, int first = 4096)
        {
            var buf = new byte[Math.Max(first, 64)];
            while (true)
            {
                nuint len = 0;
                int rc;
                fixed (byte* b = buf) rc = call((nint)b, (nuint)buf.Length, (nint)(&len));
                if ((long)len < buf.Length)
                {
                    text = Encoding.UTF8.GetString(buf, 0, (int)len);
                    return rc == BufferTooSmall ? Unavailable : rc;
                }
                if (len > int.MaxValue - 1024)
                {
                    text = "the answer is too large";
                    return Unavailable;
                }
                buf = new byte[(int)len + 1024];
            }
        }

        private static int With(string a, Func<NativeStr, int> call)
        {
            var bytes = Encoding.UTF8.GetBytes(a);
            fixed (byte* p = bytes) return call(new NativeStr { Ptr = p, Len = (nuint)bytes.Length });
        }
    }
}
