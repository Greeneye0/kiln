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
using System.Buffers;
using System.Buffers.Binary;
using System.Collections;
using System.Numerics;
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
    private readonly Dictionary<string, Dictionary<string, EntryFields>> _rows;

    private RegistryRows(ulong generation, bool complete, Dictionary<string, Dictionary<string, EntryFields>> rows, int count)
    {
        Generation = generation;
        Complete = complete;
        _rows = rows;
        Count = count;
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
    public int Count { get; }

    /// <summary>True when a field of this registry changed.</summary>
    public bool Any(string registry) => _rows.TryGetValue(registry, out var ids) && ids.Count > 0;

    /// <summary>The rows of registry.json's body (<paramref name="json"/>), or null when it is not one.</summary>
    internal static RegistryRows? Parse(string json, ulong statusGeneration)
    {
        if (json is null) return null;
        var maxBytes = Encoding.UTF8.GetMaxByteCount(json.Length);
        if (maxBytes <= 1024)
        {
            Span<byte> stack = stackalloc byte[1024];
            var len = Encoding.UTF8.GetBytes(json, stack);
            return Parse(stack[..len], statusGeneration);
        }
        var rented = ArrayPool<byte>.Shared.Rent(maxBytes);
        try
        {
            var len = Encoding.UTF8.GetBytes(json, rented);
            return Parse(rented.AsSpan(0, len), statusGeneration);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    /// <summary>Streams UTF-8 registry.json directly with <see cref="Utf8JsonReader"/>, skipping ignored sections
    /// (writers, base, conflicts, refused, added, removed, order, etc.) with zero DOM allocation and packing kept
    /// non-trivial result slices into small SOH slabs materialized lazily on read.</summary>
    internal static RegistryRows? Parse(ReadOnlySpan<byte> utf8, ulong statusGeneration)
    {
        if (utf8.IsEmpty) return null;
        try
        {
            var reader = new Utf8JsonReader(utf8, isFinalBlock: true, state: default);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) return null;

            var generation = statusGeneration;
            var truncatedCut = false;
            var anyCutResult = false;
            var totalCount = 0;
            var rows = new Dictionary<string, Dictionary<string, EntryFields>>(StringComparer.Ordinal);
            var slabs = new SlabStore();
            var keyStrings = new Utf8StringTable();
            var sawFields = false;

            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject) break;
                if (reader.TokenType != JsonTokenType.PropertyName) return null;

                if (reader.ValueTextEquals("generation"u8))
                {
                    if (!reader.Read()) return null;
                    if (reader.TokenType == JsonTokenType.Number && reader.TryGetUInt64(out var gv))
                        generation = gv;
                    else
                    {
                        generation = statusGeneration;
                        SkipIfContainer(ref reader);
                    }
                }
                else if (reader.ValueTextEquals("truncated"u8))
                {
                    truncatedCut = false;
                    if (!reader.Read()) return null;
                    if (reader.TokenType == JsonTokenType.StartObject)
                        truncatedCut = ParseTruncatedObject(ref reader);
                    else
                        SkipIfContainer(ref reader);
                }
                else if (reader.ValueTextEquals("fields"u8))
                {
                    if (sawFields)
                    {
                        // Duplicate root "fields" property: match JsonObject last-wins semantics.
                        rows.Clear();
                        totalCount = 0;
                        anyCutResult = false;
                        slabs = new SlabStore();
                    }
                    sawFields = true;
                    if (!reader.Read()) return null;
                    if (reader.TokenType == JsonTokenType.StartArray)
                        ParseFieldsArray(ref reader, utf8, rows, slabs, ref keyStrings, ref totalCount, ref anyCutResult);
                    else
                        SkipIfContainer(ref reader);
                }
                else
                {
                    // Skip heavyweight unused top-level properties (conflicts, refused, added, removed, order, schema, regmap, etc.)
                    reader.Skip();
                }
            }

            // Reject truncated root object or trailing non-whitespace tokens after the root object.
            if (reader.TokenType != JsonTokenType.EndObject || reader.Read()) return null;

            slabs.Freeze();
            return new RegistryRows(generation, !truncatedCut && !anyCutResult, rows, totalCount);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void SkipIfContainer(ref Utf8JsonReader reader)
    {
        if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
            reader.Skip();
    }

    private static bool ParseTruncatedObject(ref Utf8JsonReader reader)
    {
        var cut = false;
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject) return cut;
            if (reader.TokenType != JsonTokenType.PropertyName) throw new JsonException();
            if (reader.ValueTextEquals("fields"u8))
            {
                if (!reader.Read()) throw new JsonException();
                if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt64(out var n))
                    cut = n > 0;
                else
                {
                    cut = false;
                    SkipIfContainer(ref reader);
                }
            }
            else
            {
                reader.Skip();
            }
        }
        throw new JsonException();
    }

    private readonly struct StringToken(int rawStart, int rawLength, bool hasEscapes, bool valid)
    {
        public readonly int RawStart = rawStart;
        public readonly int RawLength = rawLength;
        public readonly bool HasEscapes = hasEscapes;
        public readonly bool Valid = valid;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static StringToken CaptureString(ref Utf8JsonReader reader)
    {
        var tokenStart = (int)reader.TokenStartIndex;
        var tokenEnd = (int)reader.BytesConsumed;
        var innerStart = tokenStart + 1;
        var innerLen = tokenEnd - tokenStart - 2;
        if (innerLen <= 0) return default;
        var escaped = reader.ValueSpan.IndexOf((byte)'\\') >= 0;
        return escaped
            ? new StringToken(tokenStart, tokenEnd - tokenStart, hasEscapes: true, valid: true)
            : new StringToken(innerStart, innerLen, hasEscapes: false, valid: true);
    }

    private enum RowProp : byte { Skip = 0, Registry, Id, Field, Result, Raw, RawMap, ResultEntriesLeftOut }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static RowProp ClassifyRowProperty(ref Utf8JsonReader reader)
    {
        var span = reader.ValueSpan;
        if (span.IndexOf((byte)'\\') < 0)
        {
            return span.Length switch
            {
                2 => span.SequenceEqual("id"u8) ? RowProp.Id : RowProp.Skip,
                3 => span.SequenceEqual("raw"u8) ? RowProp.Raw : RowProp.Skip,
                5 => span.SequenceEqual("field"u8) ? RowProp.Field : RowProp.Skip,
                6 => span.SequenceEqual("result"u8) ? RowProp.Result
                    : span.SequenceEqual("rawMap"u8) ? RowProp.RawMap : RowProp.Skip,
                8 => span.SequenceEqual("registry"u8) ? RowProp.Registry : RowProp.Skip,
                20 => span.SequenceEqual("resultEntriesLeftOut"u8) ? RowProp.ResultEntriesLeftOut : RowProp.Skip,
                _ => RowProp.Skip,
            };
        }
        if (reader.ValueTextEquals("registry"u8)) return RowProp.Registry;
        if (reader.ValueTextEquals("id"u8)) return RowProp.Id;
        if (reader.ValueTextEquals("field"u8)) return RowProp.Field;
        if (reader.ValueTextEquals("result"u8)) return RowProp.Result;
        if (reader.ValueTextEquals("raw"u8)) return RowProp.Raw;
        if (reader.ValueTextEquals("rawMap"u8)) return RowProp.RawMap;
        if (reader.ValueTextEquals("resultEntriesLeftOut"u8)) return RowProp.ResultEntriesLeftOut;
        return RowProp.Skip;
    }

    private static string DecodeString(ReadOnlySpan<byte> utf8, in StringToken tok)
    {
        if (!tok.HasEscapes) return Encoding.UTF8.GetString(utf8.Slice(tok.RawStart, tok.RawLength));
        var sub = new Utf8JsonReader(utf8.Slice(tok.RawStart, tok.RawLength), isFinalBlock: true, state: default);
        if (!sub.Read() || sub.TokenType != JsonTokenType.String) throw new JsonException();
        return sub.GetString() ?? "";
    }

    private static void ParseFieldsArray(
        ref Utf8JsonReader reader,
        ReadOnlySpan<byte> utf8,
        Dictionary<string, Dictionary<string, EntryFields>> rows,
        SlabStore slabs,
        ref Utf8StringTable keyStrings,
        ref int totalCount,
        ref bool anyCutResult)
    {
        // Adjacent rows almost always share registry and id: keep last-seen references and raw UTF-8 offsets
        // so repeated ids avoid both string allocation and hash-table bloat.
        string? lastReg = null;
        Dictionary<string, EntryFields>? lastRegIds = null;
        string? lastId = null;
        int lastIdOff = 0, lastIdLen = -1;
        EntryFields? lastEntry = null;

        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndArray) return;
            if (reader.TokenType != JsonTokenType.StartObject)
            {
                SkipIfContainer(ref reader);
                continue;
            }

            var rawNonNull = false;
            var rawMapNonNull = false;
            var leftOutNonNull = false;
            var hasResult = false;
            var resultToken = JsonTokenType.None;
            var resultStart = 0;
            var resultLength = 0;
            StringToken regTok = default, idTok = default, fieldTok = default;

            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject) break;
                if (reader.TokenType != JsonTokenType.PropertyName) throw new JsonException();

                switch (ClassifyRowProperty(ref reader))
                {
                    case RowProp.Registry:
                        if (!reader.Read()) throw new JsonException();
                        if (reader.TokenType == JsonTokenType.String) regTok = CaptureString(ref reader);
                        else { regTok = default; SkipIfContainer(ref reader); }
                        break;
                    case RowProp.Id:
                        if (!reader.Read()) throw new JsonException();
                        if (reader.TokenType == JsonTokenType.String) idTok = CaptureString(ref reader);
                        else { idTok = default; SkipIfContainer(ref reader); }
                        break;
                    case RowProp.Field:
                        if (!reader.Read()) throw new JsonException();
                        if (reader.TokenType == JsonTokenType.String) fieldTok = CaptureString(ref reader);
                        else { fieldTok = default; SkipIfContainer(ref reader); }
                        break;
                    case RowProp.Result:
                        if (!reader.Read()) throw new JsonException();
                        hasResult = true;
                        resultToken = reader.TokenType;
                        resultStart = (int)reader.TokenStartIndex;
                        SkipIfContainer(ref reader);
                        resultLength = (int)reader.BytesConsumed - resultStart;
                        break;
                    case RowProp.Raw:
                        if (!reader.Read()) throw new JsonException();
                        rawNonNull = reader.TokenType != JsonTokenType.Null;
                        SkipIfContainer(ref reader);
                        break;
                    case RowProp.RawMap:
                        if (!reader.Read()) throw new JsonException();
                        rawMapNonNull = reader.TokenType != JsonTokenType.Null;
                        SkipIfContainer(ref reader);
                        break;
                    case RowProp.ResultEntriesLeftOut:
                        if (!reader.Read()) throw new JsonException();
                        leftOutNonNull = reader.TokenType != JsonTokenType.Null;
                        SkipIfContainer(ref reader);
                        break;
                    default:
                        // Skip heavyweight ignored row members (writers, base, applies, winner, formulaInputs, writersLeftOut, etc.)
                        reader.Skip();
                        break;
                }
            }

            if (reader.TokenType != JsonTokenType.EndObject) throw new JsonException();

            // Semantic parity with legacy JsonNode.Parse filter order:
            // 1. raw / rawMap rows are ignored without affecting Complete.
            if (rawNonNull || rawMapNonNull) continue;
            // 2. Missing / non-string / empty registry, id, field or missing result are ignored without affecting Complete.
            if (!regTok.Valid || !idTok.Valid || !fieldTok.Valid || !hasResult) continue;
            // 3. resultEntriesLeftOut marks Complete = false and skips the row.
            if (leftOutNonNull)
            {
                anyCutResult = true;
                continue;
            }

            var registry = keyStrings.Intern(utf8, regTok);
            var field = keyStrings.Intern(utf8, fieldTok);
            if (registry.Length == 0 || field.Length == 0) continue;

            var stored = resultToken switch
            {
                JsonTokenType.Null => StoredResult.Null,
                JsonTokenType.True => StoredResult.True,
                JsonTokenType.False => StoredResult.False,
                _ => slabs.Store(utf8.Slice(resultStart, resultLength)),
            };

            Dictionary<string, EntryFields> ids;
            if (ReferenceEquals(registry, lastReg) && lastRegIds is not null)
            {
                ids = lastRegIds;
            }
            else
            {
                if (!rows.TryGetValue(registry, out ids!))
                    rows[registry] = ids = new Dictionary<string, EntryFields>(StringComparer.Ordinal);
                lastReg = registry;
                lastRegIds = ids;
                lastId = null;
                lastIdLen = -1;
                lastEntry = null;
            }

            EntryFields entry;
            if (!idTok.HasEscapes && lastIdLen == idTok.RawLength && lastEntry is not null &&
                utf8.Slice(lastIdOff, lastIdLen).SequenceEqual(utf8.Slice(idTok.RawStart, idTok.RawLength)))
            {
                entry = lastEntry;
            }
            else
            {
                var id = DecodeString(utf8, idTok);
                if (id.Length == 0) continue;
                if (ReferenceEquals(id, lastId) && lastEntry is not null)
                {
                    entry = lastEntry;
                }
                else
                {
                    if (!ids.TryGetValue(id, out entry!))
                        ids[id] = entry = new EntryFields(slabs);
                    lastId = id;
                    lastEntry = entry;
                    if (!idTok.HasEscapes) { lastIdOff = idTok.RawStart; lastIdLen = idTok.RawLength; }
                    else { lastIdLen = -1; }
                }
            }

            if (entry.Set(field, stored)) totalCount++;
        }
        throw new JsonException();
    }

    // ---- Compact SOH result storage ----

    private enum ResultKind : byte { Null = 0, True = 1, False = 2, Slab = 3 }

    private readonly struct StoredResult
    {
        public static readonly StoredResult Null = new(ResultKind.Null, 0, 0, 0);
        public static readonly StoredResult True = new(ResultKind.True, 0, 0, 0);
        public static readonly StoredResult False = new(ResultKind.False, 0, 0, 0);

        public readonly int SlabIndex;
        public readonly int Offset;
        public readonly int Length;
        public readonly ResultKind Kind;

        private StoredResult(ResultKind kind, int slabIndex, int offset, int length)
        {
            Kind = kind;
            SlabIndex = slabIndex;
            Offset = offset;
            Length = length;
        }

        public static StoredResult FromSlab(int slabIndex, int offset, int length) =>
            new(ResultKind.Slab, slabIndex, offset, length);

        public JsonNode? Materialize(SlabStore slabs) => Kind switch
        {
            ResultKind.Null => null,
            ResultKind.True => JsonNode.Parse("true"u8),
            ResultKind.False => JsonNode.Parse("false"u8),
            _ => JsonNode.Parse(slabs.GetSpan(SlabIndex, Offset, Length)),
        };
    }

    /// <summary>Packs raw UTF-8 JSON result slices into small SOH slabs (4 KiB -> 8 KiB -> 16 KiB -> max 32 KiB per slab,
    /// strictly below the 85 KiB LOH threshold). An individual result exceeding 32 KiB gets its own dedicated buffer.</summary>
    private sealed class SlabStore
    {
        private const int InitialSlabBytes = 4 * 1024;
        private const int MaxSlabBytes = 32 * 1024;

        private List<byte[]>? _building;
        private byte[][] _slabs = [];
        private int _currentIndex = -1;
        private int _currentOffset;
        private int _nextCapacity = InitialSlabBytes;

        public StoredResult Store(ReadOnlySpan<byte> slice)
        {
            var len = slice.Length;
            _building ??= [];

            if (len > MaxSlabBytes)
            {
                var dedicated = GC.AllocateUninitializedArray<byte>(len);
                slice.CopyTo(dedicated);
                var idx = _building.Count;
                _building.Add(dedicated);
                return StoredResult.FromSlab(idx, 0, len);
            }

            if (_currentIndex < 0 || _building[_currentIndex].Length - _currentOffset < len)
            {
                var cap = Math.Max(_nextCapacity, len);
                if (cap > MaxSlabBytes) cap = MaxSlabBytes;
                var slab = GC.AllocateUninitializedArray<byte>(cap);
                _currentIndex = _building.Count;
                _building.Add(slab);
                _currentOffset = 0;
                if (_nextCapacity < MaxSlabBytes) _nextCapacity = Math.Min(MaxSlabBytes, _nextCapacity * 2);
            }

            var target = _building[_currentIndex];
            var off = _currentOffset;
            slice.CopyTo(target.AsSpan(off, len));
            _currentOffset = off + len;
            return StoredResult.FromSlab(_currentIndex, off, len);
        }

        public void Freeze()
        {
            if (_building is null) return;
            _slabs = _building.ToArray();
            _building = null;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ReadOnlySpan<byte> GetSpan(int slabIndex, int offset, int length)
        {
            var arr = _building is not null ? _building[slabIndex] : _slabs[slabIndex];
            return arr.AsSpan(offset, length);
        }
    }

    /// <summary>Compact per-entry field map (inline single slot for 1 field, small array for 2–8 fields, dictionary for &gt;8 fields)
    /// that materializes <see cref="JsonNode"/> lazily on read without <c>DeepClone()</c>. Mutated only during <see cref="Parse(ReadOnlySpan{byte}, ulong)"/>.</summary>
    private sealed class EntryFields(SlabStore slabs) : IReadOnlyDictionary<string, JsonNode?>
    {
        private const int ArrayLimit = 8;

        private readonly SlabStore _slabs = slabs;
        private int _count;
        private string? _singleKey;
        private StoredResult _singleVal;
        private (string Key, StoredResult Val)[]? _array;
        private Dictionary<string, StoredResult>? _dict;

        /// <summary>Sets <paramref name="key"/> to <paramref name="val"/>. Returns true when a new key was added.</summary>
        internal bool Set(string key, StoredResult val)
        {
            if (_count == 0)
            {
                _singleKey = key;
                _singleVal = val;
                _count = 1;
                return true;
            }

            if (_count == 1)
            {
                if (ReferenceEquals(_singleKey, key) || string.Equals(_singleKey, key, StringComparison.Ordinal))
                {
                    _singleVal = val;
                    return false;
                }
                _array = new (string, StoredResult)[4];
                _array[0] = (_singleKey!, _singleVal);
                _array[1] = (key, val);
                _singleKey = null;
                _singleVal = default;
                _count = 2;
                return true;
            }

            if (_array is not null)
            {
                for (var i = 0; i < _count; i++)
                {
                    var k = _array[i].Key;
                    if (ReferenceEquals(k, key) || string.Equals(k, key, StringComparison.Ordinal))
                    {
                        _array[i] = (k, val);
                        return false;
                    }
                }
                if (_count < ArrayLimit)
                {
                    if (_count == _array.Length)
                        Array.Resize(ref _array, ArrayLimit);
                    _array[_count++] = (key, val);
                    return true;
                }
                var dict = new Dictionary<string, StoredResult>(16, StringComparer.Ordinal);
                for (var i = 0; i < _count; i++) dict[_array[i].Key] = _array[i].Val;
                dict[key] = val;
                _dict = dict;
                _array = null;
                _count++;
                return true;
            }

            var existed = _dict!.ContainsKey(key);
            _dict[key] = val;
            if (!existed) _count++;
            return !existed;
        }

        public int Count => _count;

        public JsonNode? this[string key] =>
            TryGetValue(key, out var value) ? value : throw new KeyNotFoundException($"The given key '{key}' was not present in the dictionary.");

        public bool ContainsKey(string key)
        {
            ArgumentNullException.ThrowIfNull(key);
            return TryFind(key, out _);
        }

        public bool TryGetValue(string key, out JsonNode? value)
        {
            ArgumentNullException.ThrowIfNull(key);
            if (TryFind(key, out var stored))
            {
                value = stored.Materialize(_slabs);
                return true;
            }
            value = null;
            return false;
        }

        private bool TryFind(string key, out StoredResult stored)
        {
            if (_count == 1)
            {
                if (ReferenceEquals(_singleKey, key) || string.Equals(_singleKey, key, StringComparison.Ordinal))
                {
                    stored = _singleVal;
                    return true;
                }
                stored = default;
                return false;
            }
            if (_array is not null)
            {
                for (var i = 0; i < _count; i++)
                {
                    var k = _array[i].Key;
                    if (ReferenceEquals(k, key) || string.Equals(k, key, StringComparison.Ordinal))
                    {
                        stored = _array[i].Val;
                        return true;
                    }
                }
                stored = default;
                return false;
            }
            if (_dict is not null) return _dict.TryGetValue(key, out stored);
            stored = default;
            return false;
        }

        public IEnumerable<string> Keys
        {
            get
            {
                if (_count == 1) yield return _singleKey!;
                else if (_array is not null)
                {
                    for (var i = 0; i < _count; i++) yield return _array[i].Key;
                }
                else if (_dict is not null)
                {
                    foreach (var k in _dict.Keys) yield return k;
                }
            }
        }

        public IEnumerable<JsonNode?> Values
        {
            get
            {
                if (_count == 1) yield return _singleVal.Materialize(_slabs);
                else if (_array is not null)
                {
                    for (var i = 0; i < _count; i++) yield return _array[i].Val.Materialize(_slabs);
                }
                else if (_dict is not null)
                {
                    foreach (var v in _dict.Values) yield return v.Materialize(_slabs);
                }
            }
        }

        public IEnumerator<KeyValuePair<string, JsonNode?>> GetEnumerator()
        {
            if (_count == 1) yield return new KeyValuePair<string, JsonNode?>(_singleKey!, _singleVal.Materialize(_slabs));
            else if (_array is not null)
            {
                for (var i = 0; i < _count; i++)
                    yield return new KeyValuePair<string, JsonNode?>(_array[i].Key, _array[i].Val.Materialize(_slabs));
            }
            else if (_dict is not null)
            {
                foreach (var kv in _dict)
                    yield return new KeyValuePair<string, JsonNode?>(kv.Key, kv.Value.Materialize(_slabs));
            }
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    /// <summary>Per-parse UTF-8 string intern table with a 1-slot last-seen fast path, storing offsets directly into the
    /// source UTF-8 buffer so repeated registry/id/field names allocate only once per unique string.</summary>
    private struct Utf8StringTable
    {
        private struct Slot
        {
            public uint Hash;
            public int Offset;
            public int Length;
            public string? Value;
        }

        private Slot[] _slots;
        private int _count;
        private int _lastOffset;
        private int _lastLength;
        private string? _lastValue;

        public Utf8StringTable()
        {
            _slots = new Slot[64];
            _count = 0;
            _lastOffset = 0;
            _lastLength = -1;
            _lastValue = null;
        }

        public string Intern(ReadOnlySpan<byte> utf8, in StringToken tok)
        {
            if (tok.HasEscapes)
            {
                var sub = new Utf8JsonReader(utf8.Slice(tok.RawStart, tok.RawLength), isFinalBlock: true, state: default);
                if (!sub.Read() || sub.TokenType != JsonTokenType.String) throw new JsonException();
                return sub.GetString() ?? "";
            }

            var slice = utf8.Slice(tok.RawStart, tok.RawLength);
            if (_lastLength == tok.RawLength && _lastValue is not null && utf8.Slice(_lastOffset, _lastLength).SequenceEqual(slice))
                return _lastValue;

            var hash = HashUtf8(slice);
            var mask = _slots.Length - 1;
            var idx = (int)(hash & (uint)mask);
            while (true)
            {
                ref var slot = ref _slots[idx];
                if (slot.Value is null)
                {
                    var created = Encoding.UTF8.GetString(slice);
                    slot.Hash = hash;
                    slot.Offset = tok.RawStart;
                    slot.Length = tok.RawLength;
                    slot.Value = created;
                    _count++;
                    if (_count * 10 >= _slots.Length * 7) Grow();
                    _lastOffset = tok.RawStart;
                    _lastLength = tok.RawLength;
                    _lastValue = created;
                    return created;
                }
                if (slot.Hash == hash && slot.Length == tok.RawLength && utf8.Slice(slot.Offset, slot.Length).SequenceEqual(slice))
                {
                    _lastOffset = tok.RawStart;
                    _lastLength = tok.RawLength;
                    _lastValue = slot.Value;
                    return slot.Value;
                }
                idx = (idx + 1) & mask;
            }
        }

        private void Grow()
        {
            var old = _slots;
            var next = new Slot[old.Length * 2];
            var mask = next.Length - 1;
            for (var i = 0; i < old.Length; i++)
            {
                if (old[i].Value is null) continue;
                var idx = (int)(old[i].Hash & (uint)mask);
                while (next[idx].Value is not null) idx = (idx + 1) & mask;
                next[idx] = old[i];
            }
            _slots = next;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static uint HashUtf8(ReadOnlySpan<byte> data)
        {
            var h = 2166136261u;
            for (var i = 0; i < data.Length; i++)
                h = (h ^ data[i]) * 16777619u;
            return h;
        }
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

    private readonly record struct ReportStamp(int Length, ulong H0, ulong H1);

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
    /// content publishes nothing.</summary>
    internal static long RecheckEveryMs = 10_000;

    private static long _readAt;          // when registry.json was last read (Environment.TickCount64)
    private static ulong _readReport;     // the report number of that read (0: none, or a read that failed)
    private static bool _hasLastStamp;    // zero-LOH unchanged report detection (replaces retained _lastReport string)
    private static ReportStamp _lastStamp;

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
            _hasLastStamp = false;
            _lastStamp = default;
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
    internal static double? Number(JsonNode? v)
    {
        if (v is not JsonValue j || j.GetValueKind() != JsonValueKind.Number) return null;
        if (j.TryGetValue(out double d)) return d;
        if (j.TryGetValue(out long l)) return l;
        if (j.TryGetValue(out ulong ul)) return ul;
        if (j.TryGetValue(out int i)) return i;
        if (j.TryGetValue(out decimal m)) return (double)m;
        if (j.TryGetValue(out float f)) return f;
        if (j.TryGetValue(out JsonElement el) && el.TryGetDouble(out var ed)) return ed;
        return double.TryParse(j.ToJsonString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var parsed)
            ? parsed : null;
    }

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

    // ---- single-pass 128-bit report hash (h0 = XXH64 seed 0, h1 = independent lane mix) ----

    private const ulong Prime64_1 = 0x9E3779B185EBCA87UL;
    private const ulong Prime64_2 = 0xC2B2AE3D27D4EB4FUL;
    private const ulong Prime64_3 = 0x165667B19E3779F9UL;
    private const ulong Prime64_4 = 0x85EBCA77C2B2AE63UL;
    private const ulong Prime64_5 = 0x27D4EB2F165667C5UL;
    private const ulong Seed1 = 0x9E3779B97F4A7C15UL;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong XxhRound(ulong acc, ulong input) =>
        unchecked(BitOperations.RotateLeft(acc + input * Prime64_2, 31) * Prime64_1);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong XxhMergeRound(ulong acc, ulong val)
    {
        unchecked
        {
            acc ^= XxhRound(0, val);
            return acc * Prime64_1 + Prime64_4;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong XxhAvalanche(ulong h)
    {
        unchecked
        {
            h ^= h >> 33;
            h *= Prime64_2;
            h ^= h >> 29;
            h *= Prime64_3;
            h ^= h >> 32;
            return h;
        }
    }

    /// <summary>Computes a single-pass, zero-allocation 128-bit content hash over raw UTF-8 report bytes:
    /// <paramref name="h0"/> is exact XXH64 (seed 0) and <paramref name="h1"/> is an independent seeded lane mix.</summary>
    internal static void ComputeReportHash(ReadOnlySpan<byte> data, out ulong h0, out ulong h1)
    {
        unchecked
        {
            var len = data.Length;
            var offset = 0;
            ulong acc0, acc1;

            if (len >= 32)
            {
                var v1 = Prime64_1 + Prime64_2;
                var v2 = Prime64_2;
                var v3 = 0UL;
                var v4 = 0UL - Prime64_1;

                var w1 = Seed1 + Prime64_1 + Prime64_2;
                var w2 = Seed1 + Prime64_2;
                var w3 = Seed1;
                var w4 = Seed1 - Prime64_1;

                var limit = len - 32;
                ref var start = ref MemoryMarshal.GetReference(data);
                while (offset <= limit)
                {
                    var k1 = ReadUInt64LE(ref start, offset);
                    var k2 = ReadUInt64LE(ref start, offset + 8);
                    var k3 = ReadUInt64LE(ref start, offset + 16);
                    var k4 = ReadUInt64LE(ref start, offset + 24);

                    v1 = XxhRound(v1, k1);
                    v2 = XxhRound(v2, k2);
                    v3 = XxhRound(v3, k3);
                    v4 = XxhRound(v4, k4);

                    w1 = XxhRound(w1, k2 ^ Prime64_3);
                    w2 = XxhRound(w2, k3 ^ Prime64_4);
                    w3 = XxhRound(w3, k4 ^ Prime64_5);
                    w4 = XxhRound(w4, k1 ^ Prime64_1);

                    offset += 32;
                }

                acc0 = BitOperations.RotateLeft(v1, 1) + BitOperations.RotateLeft(v2, 7) +
                       BitOperations.RotateLeft(v3, 12) + BitOperations.RotateLeft(v4, 18);
                acc0 = XxhMergeRound(acc0, v1);
                acc0 = XxhMergeRound(acc0, v2);
                acc0 = XxhMergeRound(acc0, v3);
                acc0 = XxhMergeRound(acc0, v4);

                acc1 = BitOperations.RotateLeft(w1, 1) + BitOperations.RotateLeft(w2, 7) +
                       BitOperations.RotateLeft(w3, 12) + BitOperations.RotateLeft(w4, 18);
                acc1 = XxhMergeRound(acc1, w1);
                acc1 = XxhMergeRound(acc1, w2);
                acc1 = XxhMergeRound(acc1, w3);
                acc1 = XxhMergeRound(acc1, w4);
            }
            else
            {
                acc0 = Prime64_5;
                acc1 = Seed1 + Prime64_5;
            }

            acc0 += (ulong)len;
            acc1 += (ulong)len;

            ref var baseRef = ref MemoryMarshal.GetReference(data);
            while (offset + 8 <= len)
            {
                var k = ReadUInt64LE(ref baseRef, offset);
                acc0 ^= XxhRound(0, k);
                acc0 = BitOperations.RotateLeft(acc0, 27) * Prime64_1 + Prime64_4;

                acc1 ^= XxhRound(0, k ^ Prime64_2);
                acc1 = BitOperations.RotateLeft(acc1, 27) * Prime64_1 + Prime64_4;
                offset += 8;
            }

            if (offset + 4 <= len)
            {
                var k4 = (ulong)ReadUInt32LE(ref baseRef, offset);
                acc0 ^= k4 * Prime64_1;
                acc0 = BitOperations.RotateLeft(acc0, 23) * Prime64_2 + Prime64_3;

                acc1 ^= (k4 ^ 0xA5A55A5AUL) * Prime64_1;
                acc1 = BitOperations.RotateLeft(acc1, 23) * Prime64_2 + Prime64_3;
                offset += 4;
            }

            while (offset < len)
            {
                var b = (ulong)Unsafe.Add(ref baseRef, offset);
                acc0 ^= b * Prime64_5;
                acc0 = BitOperations.RotateLeft(acc0, 11) * Prime64_1;

                acc1 ^= (b ^ 0x5AUL) * Prime64_5;
                acc1 = BitOperations.RotateLeft(acc1, 11) * Prime64_1;
                offset++;
            }

            h0 = XxhAvalanche(acc0);
            h1 = XxhAvalanche(acc1);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong ReadUInt64LE(ref byte start, int offset)
    {
        var v = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref start, offset));
        return BitConverter.IsLittleEndian ? v : BinaryPrimitives.ReverseEndianness(v);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint ReadUInt32LE(ref byte start, int offset)
    {
        var v = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref start, offset));
        return BitConverter.IsLittleEndian ? v : BinaryPrimitives.ReverseEndianness(v);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ReportStamp StampOf(ReadOnlySpan<byte> utf8)
    {
        ComputeReportHash(utf8, out var h0, out var h1);
        return new ReportStamp(utf8.Length, h0, h1);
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
        if (b is NativeBackend nb)
        {
            byte[]? rented;
            int length;
            int rc;
            try
            {
                rc = nb.ReportUtf8(out rented, out length);
            }
            catch (Exception e) when (e is InvalidOperationException or ArgumentException)
            {
                Volatile.Write(ref _readReport, 0);
                LogOnce(LogLevel.Warn, $"registry reads: registry.json could not be read ({e.Message}): Kiln's catalogs show the game's own values");
                return;
            }
            if (rc != Ok || rented is null)  // before the stage's report (UNAVAILABLE): asked again at the next check
            {
                Volatile.Write(ref _readReport, 0);
                return;
            }
            try
            {
                RefreshUtf8(rented.AsSpan(0, length), generation, started);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
            return;
        }

        string json;
        int testRc;
        try
        {
            testRc = b.Report(out json);
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException)
        {
            Volatile.Write(ref _readReport, 0);
            LogOnce(LogLevel.Warn, $"registry reads: registry.json could not be read ({e.Message}): Kiln's catalogs show the game's own values");
            return;
        }
        if (testRc != Ok)  // before the stage's report (UNAVAILABLE): asked again at the next check
        {
            Volatile.Write(ref _readReport, 0);
            return;
        }
        json ??= "";
        var maxBytes = Encoding.UTF8.GetMaxByteCount(json.Length);
        var buf = ArrayPool<byte>.Shared.Rent(Math.Max(maxBytes, 1));
        try
        {
            var len = Encoding.UTF8.GetBytes(json, buf);
            RefreshUtf8(buf.AsSpan(0, len), generation, started);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buf);
        }
    }

    private static void RefreshUtf8(ReadOnlySpan<byte> utf8, ulong generation, long started)
    {
        var stamp = StampOf(utf8);
        lock (Gate)
            if (_hasLastStamp && _lastStamp == stamp) return;  // read again: unchanged (zero LOH retention)
        var rows = RegistryRows.Parse(utf8, generation);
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
                _lastStamp = stamp;
                _hasLastStamp = true;
            }
        // the cost, off the tick: kiln.log names the first few generations' reads and any slow one
        var ms = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        var n = Interlocked.Increment(ref _refreshes);
        if (_override is null && (n <= 3 || ms > 50))
            Kiln.Backend.Current.Log(0, LogLevel.Info,
                $"registry reads: generation {rows.Generation}{(rebuilt ? " (registry.json rebuilt within it)" : "")}: {rows.Count} changed field(s) read for Kiln's catalogs in {ms:0.0} ms (registry.json {utf8.Length / 1024} KiB, a worker)");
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

        /// <summary>Reads kiln.registry report_json directly into a pooled UTF-8 buffer owned by the caller on <see cref="Ok"/>
        /// (must be returned to <see cref="ArrayPool{T}.Shared"/> in a finally).</summary>
        internal int ReportUtf8(out byte[]? rented, out int length)
        {
            rented = null;
            length = 0;
            var buf = ArrayPool<byte>.Shared.Rent(Math.Max(Volatile.Read(ref _reportBytes), 4096));
            try
            {
                while (true)
                {
                    nuint len = 0;
                    int rc;
                    fixed (byte* b = buf) rc = _r->ReportJson(b, (nuint)buf.Length, &len);
                    if ((long)len < buf.Length)
                    {
                        if (rc != Ok) return rc == BufferTooSmall ? Unavailable : rc;
                        length = (int)len;
                        Volatile.Write(ref _reportBytes, (int)Math.Min(int.MaxValue / 2, Math.Max(4096L, (long)len + 4096L)));
                        rented = buf;
                        buf = null;  // ownership transferred to caller
                        return Ok;
                    }
                    if (len > int.MaxValue - 1024) return Unavailable;
                    var next = (int)len + 1024;
                    var old = buf;
                    buf = null;
                    ArrayPool<byte>.Shared.Return(old);
                    buf = ArrayPool<byte>.Shared.Rent(next);
                }
            }
            finally
            {
                if (buf is not null) ArrayPool<byte>.Shared.Return(buf);
            }
        }

        /// <summary>Lazily decodes report_json to a string on demand (e.g. Conflicts page, ModStartNotice) without retaining it.</summary>
        public int Report(out string json)
        {
            var rc = ReportUtf8(out var buf, out var len);
            if (rc != Ok || buf is null)
            {
                json = "";
                return rc;
            }
            try
            {
                json = Encoding.UTF8.GetString(buf, 0, len);
                return Ok;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buf);
            }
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
        // answer it made for the first again, since 0.2.0-dev.32). Pooled via ArrayPool<byte>.Shared.
        private static int Text(Func<nint, nuint, nint, int> call, out string text, int first = 4096)
        {
            var buf = ArrayPool<byte>.Shared.Rent(Math.Max(first, 64));
            try
            {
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
                    var next = (int)len + 1024;
                    var old = buf;
                    buf = null;
                    ArrayPool<byte>.Shared.Return(old);
                    buf = ArrayPool<byte>.Shared.Rent(next);
                }
            }
            finally
            {
                if (buf is not null) ArrayPool<byte>.Shared.Return(buf);
            }
        }

        private static int With(string a, Func<NativeStr, int> call)
        {
            var max = Encoding.UTF8.GetMaxByteCount(a.Length);
            if (max <= 256)
            {
                byte* stack = stackalloc byte[256];
                var n = Encoding.UTF8.GetBytes(a, new Span<byte>(stack, 256));
                return call(new NativeStr { Ptr = stack, Len = (nuint)n });
            }
            var rented = ArrayPool<byte>.Shared.Rent(max);
            try
            {
                var n = Encoding.UTF8.GetBytes(a, rented);
                fixed (byte* p = rented) return call(new NativeStr { Ptr = p, Len = (nuint)n });
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }
}
