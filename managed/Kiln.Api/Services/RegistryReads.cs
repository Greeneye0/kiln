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
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Unicode;

// the test projects of the readers that have no friend row in Kiln.Api.csproj (they install RegistryReads.Override)
[assembly: InternalsVisibleTo("Kiln.Quests.Tests")]
[assembly: InternalsVisibleTo("Kiln.Players.Tests")]

namespace Kiln;

/// <summary>The fields any writer changed in one registry generation, with the registry's result (registry.json's rows).
/// A field without a row holds the game's own value.</summary>
internal sealed class RegistryRows
{
    private readonly Dictionary<string, Dictionary<string, IReadOnlyDictionary<string, JsonNode?>>> _rows;

    internal RegistryRows(ulong generation, bool complete, Dictionary<string, Dictionary<string, Dictionary<string, JsonNode?>>> rows)
    {
        Generation = generation;
        Complete = complete;
        var converted = new Dictionary<string, Dictionary<string, IReadOnlyDictionary<string, JsonNode?>>>(rows.Count, StringComparer.Ordinal);
        var total = 0;
        foreach (var (reg, ids) in rows)
        {
            var convertedIds = new Dictionary<string, IReadOnlyDictionary<string, JsonNode?>>(ids.Count, StringComparer.Ordinal);
            foreach (var (id, fields) in ids)
            {
                convertedIds[id] = fields;
                total += fields.Count;
            }
            converted[reg] = convertedIds;
        }
        _rows = converted;
        Count = total;
    }

    private RegistryRows(ulong generation, bool complete, Dictionary<string, Dictionary<string, IReadOnlyDictionary<string, JsonNode?>>> rows, int count)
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
        if (_rows.TryGetValue(registry, out var ids) && ids.TryGetValue(id, out var fields))
            return fields.TryGetValue(field, out result);
        result = null;
        return false;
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
        ArgumentNullException.ThrowIfNull(json);
        if (json.Length == 0) return null;
        if (json.Length <= 340)
        {
            Span<byte> buf = stackalloc byte[Encoding.UTF8.GetMaxByteCount(json.Length)];
            var len = Encoding.UTF8.GetBytes(json, buf);
            return Parse(buf[..len], statusGeneration);
        }
        var byteCount = Encoding.UTF8.GetByteCount(json);
        var rented = ArrayPool<byte>.Shared.Rent(byteCount);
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

    /// <summary>Streaming UTF-8 parse of registry.json's body: skips heavyweight sections (writers, base, conflicts, refused,
    /// added, removed, order, schema, etc.) with zero DOM allocation and packs only kept row results into small SOH slabs,
    /// materializing <see cref="JsonNode"/> on demand.</summary>
    internal static RegistryRows? Parse(ReadOnlySpan<byte> utf8, ulong statusGeneration)
    {
        if (utf8.IsEmpty || !Utf8.IsValid(utf8))
            return null;
        try
        {
            var reader = new Utf8JsonReader(utf8);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
                return null;

            var generation = statusGeneration;
            var truncatedFields = false;
            var anyResultCut = false;
            var slabs = new SlabStore();
            var rows = new Dictionary<string, Dictionary<string, IReadOnlyDictionary<string, JsonNode?>>>(StringComparer.Ordinal);
            var totalCount = 0;

            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject)
                {
                    if (reader.Read()) return null;
                    slabs.Seal();
                    return new RegistryRows(generation, !truncatedFields && !anyResultCut, rows, totalCount);
                }

                if (reader.ValueTextEquals("generation"u8))
                {
                    if (!reader.Read()) return null;
                    if (reader.TokenType == JsonTokenType.Number && reader.TryGetUInt64(out var gv))
                        generation = gv;
                    else
                    {
                        generation = statusGeneration;
                        reader.Skip();
                    }
                }
                else if (reader.ValueTextEquals("truncated"u8))
                {
                    if (!reader.Read()) return null;
                    truncatedFields = false;
                    if (reader.TokenType == JsonTokenType.StartObject)
                    {
                        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
                        {
                            if (reader.ValueTextEquals("fields"u8))
                            {
                                if (!reader.Read()) return null;
                                if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt64(out var cut))
                                    truncatedFields = cut > 0;
                                else
                                {
                                    truncatedFields = false;
                                    reader.Skip();
                                }
                            }
                            else
                            {
                                reader.Skip();
                            }
                        }
                    }
                    else
                    {
                        reader.Skip();
                    }
                }
                else if (reader.ValueTextEquals("fields"u8))
                {
                    if (!reader.Read()) return null;
                    if (rows.Count > 0)
                    {
                        rows.Clear();
                        slabs.Reset();
                        totalCount = 0;
                    }
                    anyResultCut = false;
                    if (reader.TokenType == JsonTokenType.StartArray)
                        ReadFieldsArray(ref reader, utf8, slabs, rows, ref totalCount, ref anyResultCut);
                    else
                        reader.Skip();
                }
                else
                {
                    reader.Skip();
                }
            }
            return null;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    private static void ReadFieldsArray(
        ref Utf8JsonReader reader,
        ReadOnlySpan<byte> utf8,
        SlabStore slabs,
        Dictionary<string, Dictionary<string, IReadOnlyDictionary<string, JsonNode?>>> rows,
        ref int totalCount,
        ref bool anyResultCut)
    {
        var regInterner = new Utf8StringTable(16);
        var fieldInterner = new Utf8StringTable(64);
        var lastRegStart = 0;
        var lastRegLen = -1;
        Dictionary<string, IReadOnlyDictionary<string, JsonNode?>>? lastRegIds = null;
        var lastIdStart = 0;
        var lastIdLen = -1;
        EntryFields? lastEntry = null;

        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (reader.TokenType != JsonTokenType.StartObject)
            {
                reader.Skip();
                continue;
            }

            bool isRaw = false, isRawMap = false, resultCut = false, hasResult = false;
            int regStart = 0, regLen = -1;
            string? regEscaped = null;
            int idStart = 0, idLen = -1;
            string? idEscaped = null;
            int fieldStart = 0, fieldLen = -1;
            string? fieldEscaped = null;
            var resultToken = JsonTokenType.None;
            int resultStart = 0, resultEnd = 0;

            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                if (reader.ValueTextEquals("registry"u8))
                {
                    if (!reader.Read()) throw new JsonException();
                    ReadStringSlice(ref reader, utf8, out regStart, out regLen, out regEscaped);
                }
                else if (reader.ValueTextEquals("id"u8))
                {
                    if (!reader.Read()) throw new JsonException();
                    ReadStringSlice(ref reader, utf8, out idStart, out idLen, out idEscaped);
                }
                else if (reader.ValueTextEquals("field"u8))
                {
                    if (!reader.Read()) throw new JsonException();
                    ReadStringSlice(ref reader, utf8, out fieldStart, out fieldLen, out fieldEscaped);
                }
                else if (reader.ValueTextEquals("result"u8))
                {
                    if (!reader.Read()) throw new JsonException();
                    hasResult = true;
                    resultToken = reader.TokenType;
                    resultStart = (int)reader.TokenStartIndex;
                    reader.Skip();
                    resultEnd = (int)reader.BytesConsumed;
                }
                else if (reader.ValueTextEquals("raw"u8))
                {
                    if (!reader.Read()) throw new JsonException();
                    isRaw = reader.TokenType != JsonTokenType.Null;
                    reader.Skip();
                }
                else if (reader.ValueTextEquals("rawMap"u8))
                {
                    if (!reader.Read()) throw new JsonException();
                    isRawMap = reader.TokenType != JsonTokenType.Null;
                    reader.Skip();
                }
                else if (reader.ValueTextEquals("resultEntriesLeftOut"u8))
                {
                    if (!reader.Read()) throw new JsonException();
                    resultCut = reader.TokenType != JsonTokenType.Null;
                    reader.Skip();
                }
                else
                {
                    // Skip writers, base, applies, winner, formulaInputs, writersLeftOut, etc. without allocating.
                    reader.Skip();
                }
            }

            // the raw tier (an Advanced game member path, a raw map key) is no registry field: Kiln's readers never take it
            if (isRaw || isRawMap) continue;
            if ((regLen <= 0 && regEscaped is not { Length: > 0 }) ||
                (idLen <= 0 && idEscaped is not { Length: > 0 }) ||
                (fieldLen <= 0 && fieldEscaped is not { Length: > 0 }) ||
                !hasResult)
                continue;
            if (resultCut)
            {
                anyResultCut = true;  // a list the report cut: its result is not the whole value
                continue;
            }

            Dictionary<string, IReadOnlyDictionary<string, JsonNode?>> ids;
            var sameRegistry = false;
            if (regLen > 0 && lastRegLen == regLen && utf8.Slice(regStart, regLen).SequenceEqual(utf8.Slice(lastRegStart, lastRegLen)))
            {
                ids = lastRegIds!;
                sameRegistry = true;
            }
            else
            {
                var registry = regLen > 0 ? regInterner.GetOrAdd(utf8, regStart, regLen) : regEscaped!;
                if (!rows.TryGetValue(registry, out ids!))
                    rows[registry] = ids = new(StringComparer.Ordinal);
                lastRegStart = regStart;
                lastRegLen = regLen;
                lastRegIds = ids;
                lastIdLen = -1;
                lastEntry = null;
            }

            EntryFields entry;
            if (sameRegistry && idLen > 0 && lastIdLen == idLen && utf8.Slice(idStart, idLen).SequenceEqual(utf8.Slice(lastIdStart, lastIdLen)))
            {
                entry = lastEntry!;
            }
            else
            {
                var id = idLen > 0 ? Encoding.UTF8.GetString(utf8.Slice(idStart, idLen)) : idEscaped!;
                if (ids.TryGetValue(id, out var existing))
                {
                    entry = (EntryFields)existing;
                }
                else
                {
                    entry = new EntryFields(slabs);
                    ids[id] = entry;
                }
                lastIdStart = idStart;
                lastIdLen = idLen;
                lastEntry = entry;
            }

            var field = fieldLen > 0 ? fieldInterner.GetOrAdd(utf8, fieldStart, fieldLen) : fieldEscaped!;
            var slice = resultToken switch
            {
                JsonTokenType.Null => ResultSlice.Null,
                JsonTokenType.True => ResultSlice.True,
                JsonTokenType.False => ResultSlice.False,
                _ => slabs.Append(utf8[resultStart..resultEnd]),
            };
            if (entry.Set(field, slice)) totalCount++;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ReadStringSlice(ref Utf8JsonReader reader, ReadOnlySpan<byte> utf8, out int start, out int len, out string? escaped)
    {
        if (reader.TokenType == JsonTokenType.String)
        {
            if (!reader.ValueIsEscaped)
            {
                start = (int)reader.TokenStartIndex + 1;
                len = reader.ValueSpan.Length;
                escaped = null;
                Debug.Assert(utf8.Slice(start, len).SequenceEqual(reader.ValueSpan));
                return;
            }
            start = 0;
            len = -1;
            escaped = reader.GetString();
            return;
        }
        start = 0;
        len = -1;
        escaped = null;
        reader.Skip();
    }

    private readonly struct ResultSlice(int slab, int offset, int length)
    {
        public const int NullSlab = -1, TrueSlab = -2, FalseSlab = -3;
        public static readonly ResultSlice Null = new(NullSlab, 0, 0);
        public static readonly ResultSlice True = new(TrueSlab, 0, 0);
        public static readonly ResultSlice False = new(FalseSlab, 0, 0);

        public readonly int Slab = slab;
        public readonly int Offset = offset;
        public readonly int Length = length;
    }

    /// <summary>Packs raw UTF-8 JSON slices of kept row results into small SOH slabs (never touching LOH unless a single
    /// result exceeds 32 KiB) and materializes <see cref="JsonNode"/> lazily when read.</summary>
    private sealed class SlabStore
    {
        private const int InitialSlabSize = 256;
        private const int MaxSlabSize = 32 * 1024;
        private List<byte[]>? _slabs = [];
        private byte[]? _current;
        private int _currentIndex = -1;
        private int _pos;
        private int _nextSize = InitialSlabSize;
        private byte[][]? _sealed;

        public ResultSlice Append(ReadOnlySpan<byte> utf8Slice)
        {
            var slabs = _slabs!;
            var len = utf8Slice.Length;
            if (len > MaxSlabSize)
            {
                var dedicated = utf8Slice.ToArray();
                var idx = slabs.Count;
                slabs.Add(dedicated);
                return new ResultSlice(idx, 0, len);
            }
            if (_current is null || _current.Length - _pos < len)
            {
                var alloc = _nextSize;
                while (alloc < len) alloc = Math.Min(MaxSlabSize, alloc * 4);
                _current = new byte[alloc];
                _currentIndex = slabs.Count;
                slabs.Add(_current);
                _pos = 0;
                _nextSize = Math.Min(MaxSlabSize, alloc * 4);
            }
            var offset = _pos;
            utf8Slice.CopyTo(_current.AsSpan(offset, len));
            _pos += len;
            return new ResultSlice(_currentIndex, offset, len);
        }

        public void Reset()
        {
            _slabs ??= [];
            _slabs.Clear();
            _current = null;
            _currentIndex = -1;
            _pos = 0;
            _nextSize = InitialSlabSize;
            _sealed = null;
        }

        public void Seal()
        {
            _sealed = _slabs is { Count: > 0 } ? _slabs.ToArray() : Array.Empty<byte[]>();
            _slabs = null;
            _current = null;
        }

        public JsonNode? Materialize(ResultSlice slice) => slice.Slab switch
        {
            ResultSlice.NullSlab => null,
            ResultSlice.TrueSlab => JsonNode.Parse("true"u8),
            ResultSlice.FalseSlab => JsonNode.Parse("false"u8),
            _ => JsonNode.Parse(_sealed![slice.Slab].AsSpan(slice.Offset, slice.Length)),
        };
    }

    /// <summary>Compact immutable (after parse) per-entry field map: single inline slot for 1-field entries, tiny array for
    /// 2..8 fields, dictionary for larger entries. Materializes <see cref="JsonNode"/> lazily on read.</summary>
    private sealed class EntryFields(SlabStore slabs) : IReadOnlyDictionary<string, JsonNode?>
    {
        private const int ArrayCap = 8;
        private readonly SlabStore _slabs = slabs;
        private string? _k0;
        private ResultSlice _v0;
        private KeyValuePair<string, ResultSlice>[]? _items;
        private Dictionary<string, ResultSlice>? _dict;
        private int _count;

        public int Count => _count;

        internal bool Set(string key, ResultSlice value)
        {
            if (_dict is not null)
            {
                var before = _dict.Count;
                _dict[key] = value;
                _count = _dict.Count;
                return _count != before;
            }
            if (_count == 0)
            {
                _k0 = key;
                _v0 = value;
                _count = 1;
                return true;
            }
            if (_count == 1)
            {
                if (string.Equals(_k0, key, StringComparison.Ordinal))
                {
                    _v0 = value;
                    return false;
                }
                _items = new KeyValuePair<string, ResultSlice>[4];
                _items[0] = new(_k0!, _v0);
                _items[1] = new(key, value);
                _k0 = null;
                _v0 = default;
                _count = 2;
                return true;
            }
            var items = _items!;
            for (var i = 0; i < _count; i++)
            {
                if (string.Equals(items[i].Key, key, StringComparison.Ordinal))
                {
                    items[i] = new(key, value);
                    return false;
                }
            }
            if (_count < ArrayCap)
            {
                if (_count == items.Length)
                {
                    var bigger = new KeyValuePair<string, ResultSlice>[ArrayCap];
                    Array.Copy(items, bigger, _count);
                    _items = items = bigger;
                }
                items[_count++] = new(key, value);
                return true;
            }
            var dict = new Dictionary<string, ResultSlice>(_count + 4, StringComparer.Ordinal);
            for (var i = 0; i < _count; i++) dict[items[i].Key] = items[i].Value;
            dict[key] = value;
            _dict = dict;
            _items = null;
            _count = dict.Count;
            return true;
        }

        private bool TryGetSlice(string key, out ResultSlice slice)
        {
            ArgumentNullException.ThrowIfNull(key);
            if (_dict is not null) return _dict.TryGetValue(key, out slice);
            if (_count == 1)
            {
                if (string.Equals(_k0, key, StringComparison.Ordinal))
                {
                    slice = _v0;
                    return true;
                }
                slice = default;
                return false;
            }
            if (_items is { } items)
            {
                for (var i = 0; i < _count; i++)
                {
                    if (string.Equals(items[i].Key, key, StringComparison.Ordinal))
                    {
                        slice = items[i].Value;
                        return true;
                    }
                }
            }
            slice = default;
            return false;
        }

        public bool ContainsKey(string key) => TryGetSlice(key, out _);

        public bool TryGetValue(string key, out JsonNode? value)
        {
            if (TryGetSlice(key, out var slice))
            {
                value = _slabs.Materialize(slice);
                return true;
            }
            value = null;
            return false;
        }

        public JsonNode? this[string key] =>
            TryGetValue(key, out var value) ? value : throw new KeyNotFoundException($"The given key '{key}' was not present in the dictionary.");

        public IEnumerable<string> Keys
        {
            get
            {
                if (_dict is not null)
                {
                    foreach (var k in _dict.Keys) yield return k;
                    yield break;
                }
                if (_count == 1)
                {
                    yield return _k0!;
                    yield break;
                }
                if (_items is { } items)
                {
                    for (var i = 0; i < _count; i++) yield return items[i].Key;
                }
            }
        }

        public IEnumerable<JsonNode?> Values
        {
            get
            {
                if (_dict is not null)
                {
                    foreach (var v in _dict.Values) yield return _slabs.Materialize(v);
                    yield break;
                }
                if (_count == 1)
                {
                    yield return _slabs.Materialize(_v0);
                    yield break;
                }
                if (_items is { } items)
                {
                    for (var i = 0; i < _count; i++) yield return _slabs.Materialize(items[i].Value);
                }
            }
        }

        public IEnumerator<KeyValuePair<string, JsonNode?>> GetEnumerator()
        {
            if (_dict is not null)
            {
                foreach (var kv in _dict) yield return new KeyValuePair<string, JsonNode?>(kv.Key, _slabs.Materialize(kv.Value));
                yield break;
            }
            if (_count == 1)
            {
                yield return new KeyValuePair<string, JsonNode?>(_k0!, _slabs.Materialize(_v0));
                yield break;
            }
            if (_items is { } items)
            {
                for (var i = 0; i < _count; i++) yield return new KeyValuePair<string, JsonNode?>(items[i].Key, _slabs.Materialize(items[i].Value));
            }
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    /// <summary>Per-parse UTF-8 string interner indexed by byte slice into the active UTF-8 buffer (discarded after parse).</summary>
    private struct Utf8StringTable(int capacityPowerOfTwo)
    {
        private struct Slot
        {
            public int Start;
            public int Length;  // 0 = empty (only non-empty strings are interned)
            public uint Hash;
            public string Value;
        }

        private Slot[] _slots = new Slot[capacityPowerOfTwo];
        private int _count = 0;

        public string GetOrAdd(ReadOnlySpan<byte> utf8, int start, int length)
        {
            var span = utf8.Slice(start, length);
            var hash = HashSpan(span);
            var mask = _slots.Length - 1;
            var idx = (int)hash & mask;
            while (true)
            {
                ref var slot = ref _slots[idx];
                if (slot.Length == 0)
                {
                    var value = Encoding.UTF8.GetString(span);
                    slot.Start = start;
                    slot.Length = length;
                    slot.Hash = hash;
                    slot.Value = value;
                    _count++;
                    if (_count * 2 >= _slots.Length) Grow();
                    return value;
                }
                if (slot.Hash == hash && slot.Length == length && utf8.Slice(slot.Start, slot.Length).SequenceEqual(span))
                    return slot.Value;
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
                if (old[i].Length == 0) continue;
                var idx = (int)old[i].Hash & mask;
                while (next[idx].Length != 0) idx = (idx + 1) & mask;
                next[idx] = old[i];
            }
            _slots = next;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static uint HashSpan(ReadOnlySpan<byte> span)
        {
            unchecked
            {
                var h = 2166136261u;
                for (var i = 0; i < span.Length; i++)
                    h = (h ^ span[i]) * 16777619u;
                return h;
            }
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
        /// <summary>The ids an edit's selector names among a registry's resolved entries (kiln.registry select): the whole grammar of
        /// <c>select</c> as JSON (an id, a glob, <c>{ "id", "where", "has", "hasNot" }</c>), the ids as a JSON array.</summary>
        int SelectResolved(string registry, string selectorJson, out string text)
        {
            text = "the registry is not here";
            return Unavailable;
        }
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

    private sealed class ReportStamp(int length, ulong h0, ulong h1)
    {
        public readonly int Length = length;
        public readonly ulong H0 = h0;
        public readonly ulong H1 = h1;

        public bool Matches(int length, ulong h0, ulong h1) => Length == length && H0 == h0 && H1 == h1;
    }

    private static long _readAt;          // when registry.json was last read (Environment.TickCount64)
    private static ulong _readReport;     // the report number of that read (0: none, or a read that failed)
    private static ReportStamp? _lastReport;   // length + 128-bit hash of the UTF-8 report the published rows were read from (zero LOH retention)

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
            Volatile.Write(ref _lastReport, null);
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

    /// <summary>The ids of a registry's entries an edit's selector names (<paramref name="selectorJson"/>: a JSON string, or
    /// <c>{ "id", "where", "has", "hasNot" }</c>), on the registry's resolved values; null with the reason. Off the tick thread: the
    /// first read prepares the registry's values, which can take seconds (since 1.0).</summary>
    internal static IReadOnlyList<string>? SelectResolved(string registry, string selectorJson, out string reason)
    {
        reason = "";
        if (Backend() is not { } b)
        {
            reason = "the registry is not here";
            return null;
        }
        try
        {
            var rc = b.SelectResolved(registry, selectorJson, out var text);
            if (rc != Ok)
            {
                reason = text.Length > 0 ? text : "the registry could not answer";
                return null;
            }
            return JsonNode.Parse(text) is JsonArray a ? a.Select(x => x?.GetValue<string>() ?? "").Where(x => x.Length > 0).ToArray() : [];
        }
        catch (Exception e) when (e is System.Text.Json.JsonException or InvalidOperationException or ArgumentException or FormatException)
        {
            reason = e.Message;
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
        if (v is not JsonValue j || j.GetValueKind() != System.Text.Json.JsonValueKind.Number) return null;
        if (j.TryGetValue(out double d)) return d;
        if (j.TryGetValue(out long l)) return l;
        if (j.TryGetValue(out ulong ul)) return ul;
        if (j.TryGetValue(out float f)) return f;
        if (j.TryGetValue(out int i)) return i;
        if (j.TryGetValue(out decimal m)) return (double)m;
        return double.TryParse(j.ToJsonString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out d)
            ? d : null;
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
        var started = Stopwatch.GetTimestamp();
        byte[]? rented = null;
        int utf8Len;
        int rc;
        try
        {
            try
            {
                if (b is NativeBackend nb)
                {
                    rc = nb.ReportUtf8(out rented, out utf8Len);
                }
                else
                {
                    rc = b.Report(out var json);
                    if (rc == Ok && !string.IsNullOrEmpty(json))
                    {
                        var byteCount = json.Length <= 340 ? Encoding.UTF8.GetMaxByteCount(json.Length) : Encoding.UTF8.GetByteCount(json);
                        rented = ArrayPool<byte>.Shared.Rent(byteCount);
                        utf8Len = Encoding.UTF8.GetBytes(json, rented);
                    }
                    else
                    {
                        utf8Len = 0;
                    }
                }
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
            var utf8 = rented is not null ? rented.AsSpan(0, utf8Len) : ReadOnlySpan<byte>.Empty;
            ComputeReportHash(utf8, out var h0, out var h1);
            if (Volatile.Read(ref _lastReport) is { } prev && prev.Matches(utf8Len, h0, h1)) return;  // read again: unchanged
            var rows = RegistryRows.Parse(utf8, generation);
            if (rows is null)
            {
                LogOnce(LogLevel.Warn, "registry reads: registry.json is not a report Kiln can read: Kiln's catalogs show the game's own values");
                return;
            }
            if (!rows.Complete)
                LogOnce(LogLevel.Warn, "registry reads: registry.json left rows out (its row cap): Kiln's catalogs show the game's own value for the fields it does not name");
            var rebuilt = false;
            var stamp = new ReportStamp(utf8Len, h0, h1);
            lock (Gate)
                if (_rows is null || rows.Generation >= _rows.Generation)
                {
                    rebuilt = _rows?.Generation == rows.Generation;
                    _rows = rows;
                    Volatile.Write(ref _lastReport, stamp);
                }
            // the cost, off the tick: kiln.log names the first few generations' reads and any slow one
            var ms = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            var n = Interlocked.Increment(ref _refreshes);
            if (_override is null && (n <= 3 || ms > 50))
                Kiln.Backend.Current.Log(0, LogLevel.Info,
                    $"registry reads: generation {rows.Generation}{(rebuilt ? " (registry.json rebuilt within it)" : "")}: {rows.Count} changed field(s) read for Kiln's catalogs in {ms:0.0} ms (registry.json {utf8Len / 1024} KiB, a worker)");
        }
        finally
        {
            if (rented is { Length: > 0 }) ArrayPool<byte>.Shared.Return(rented);
        }
    }

    // Single-pass 128-bit hash over raw UTF-8 bytes (h0 = exact XXH64 seed 0, h1 = independent 64-bit lane mix).
    // Zero allocations; hashes 12.6 MiB in ~1 ms on any CPU so Refresh never retains the 25 MiB UTF-16 report string.
    internal static void ComputeReportHash(ReadOnlySpan<byte> data, out ulong h0, out ulong h1)
    {
        const ulong p1 = 11400714785074694791UL;
        const ulong p2 = 14029467366897019727UL;
        const ulong p3 = 1609587929392839161UL;
        const ulong p4 = 9650029242287828579UL;
        const ulong p5 = 2870177450012600261UL;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static ulong Round(ulong acc, ulong input)
        {
            unchecked
            {
                acc += input * p2;
                acc = BitOperations.RotateLeft(acc, 31);
                return acc * p1;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static ulong MergeRound(ulong acc, ulong val)
        {
            unchecked
            {
                val = Round(0, val);
                acc ^= val;
                return acc * p1 + p4;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static ulong Avalanche(ulong h)
        {
            unchecked
            {
                h ^= h >> 33;
                h *= p2;
                h ^= h >> 29;
                h *= p3;
                h ^= h >> 32;
                return h;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static ulong Read64(ref byte b, int offset)
        {
            var v = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref b, offset));
            return BitConverter.IsLittleEndian ? v : BinaryPrimitives.ReverseEndianness(v);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static uint Read32(ref byte b, int offset)
        {
            var v = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref b, offset));
            return BitConverter.IsLittleEndian ? v : BinaryPrimitives.ReverseEndianness(v);
        }

        unchecked
        {
            var len = data.Length;
            var offset = 0;
            ref var start = ref MemoryMarshal.GetReference(data);

            if (len >= 32)
            {
                var v1 = p1 + p2;
                var v2 = p2;
                var v3 = 0UL;
                var v4 = 0UL - p1;
                var limit = len - 32;
                do
                {
                    v1 = Round(v1, Read64(ref start, offset));
                    v2 = Round(v2, Read64(ref start, offset + 8));
                    v3 = Round(v3, Read64(ref start, offset + 16));
                    v4 = Round(v4, Read64(ref start, offset + 24));
                    offset += 32;
                }
                while (offset <= limit);

                h0 = BitOperations.RotateLeft(v1, 1) + BitOperations.RotateLeft(v2, 7)
                   + BitOperations.RotateLeft(v3, 12) + BitOperations.RotateLeft(v4, 18);
                h0 = MergeRound(h0, v1);
                h0 = MergeRound(h0, v2);
                h0 = MergeRound(h0, v3);
                h0 = MergeRound(h0, v4);

                h1 = BitOperations.RotateLeft(v4, 3) + BitOperations.RotateLeft(v3, 11)
                   + BitOperations.RotateLeft(v2, 19) + BitOperations.RotateLeft(v1, 29);
                h1 = MergeRound(h1, v4 ^ p5);
                h1 = MergeRound(h1, v2 ^ p3);
                h1 = MergeRound(h1, v3 ^ p1);
                h1 = MergeRound(h1, v1 ^ p2);
            }
            else
            {
                h0 = p5;
                h1 = p1 ^ p3;
            }

            h0 += (ulong)len;
            h1 += (ulong)len * p2;

            while (offset <= len - 8)
            {
                var k = Read64(ref start, offset);
                h0 ^= Round(0, k);
                h0 = BitOperations.RotateLeft(h0, 27) * p1 + p4;
                h1 ^= Round(p3, k);
                h1 = BitOperations.RotateLeft(h1, 23) * p2 + p5;
                offset += 8;
            }

            if (offset <= len - 4)
            {
                var k = (ulong)Read32(ref start, offset);
                h0 ^= k * p1;
                h0 = BitOperations.RotateLeft(h0, 23) * p2 + p3;
                h1 ^= k * p2;
                h1 = BitOperations.RotateLeft(h1, 19) * p3 + p4;
                offset += 4;
            }

            while (offset < len)
            {
                var b = Unsafe.Add(ref start, offset);
                h0 ^= b * p5;
                h0 = BitOperations.RotateLeft(h0, 11) * p1;
                h1 ^= b * p4;
                h1 = BitOperations.RotateLeft(h1, 13) * p3;
                offset++;
            }

            h0 = Avalanche(h0);
            h1 = Avalanche(h1 ^ BitOperations.RotateLeft(h0, 27));
        }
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

    /// <summary>For tests: whether a background report refresh worker is currently in flight.</summary>
    internal static bool IsRefreshing => Volatile.Read(ref _refreshing) != 0;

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
        public void* SchemaJson, FieldInfo, SubscribeStage, Submit, Read;
        public delegate* unmanaged[Cdecl]<uint, NativeStr, NativeStr, byte*, nuint, nuint*, int> Select;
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

        private const int MaxCopyAttempts = 8;
        private static readonly int MaxCopyBytes = Array.MaxLength - 1024;
        private int _reportBytes = 4096;  // the buffer the last report needed: a report read again fits at the first call

        /// <summary>Reads raw UTF-8 registry.json bytes directly from native into a pooled buffer (caller must return
        /// <paramref name="rented"/> to <see cref="ArrayPool{T}.Shared"/> when non-empty).</summary>
        internal int ReportUtf8(out byte[]? rented, out int length)
        {
            rented = null;
            length = 0;
            var cap = Math.Max(Volatile.Read(ref _reportBytes), 64);
            byte[]? buf = ArrayPool<byte>.Shared.Rent(cap);
            try
            {
                for (var attempt = 0; attempt < MaxCopyAttempts; attempt++)
                {
                    nuint len = 0;
                    int rc;
                    fixed (byte* b = buf) rc = _r->ReportJson(b, (nuint)buf.Length, &len);
                    if (rc != Ok && rc != BufferTooSmall) return rc;
                    if (len < (nuint)buf.Length)
                    {
                        if (rc != Ok) return Unavailable;
                        Volatile.Write(ref _reportBytes, (int)Math.Min(int.MaxValue / 2, Math.Max(4096L, (long)len + 4096L)));
                        if (len == 0) return Ok;
                        length = (int)len;
                        rented = buf;
                        buf = null;
                        return Ok;
                    }
                    if (rc != BufferTooSmall || len > (nuint)MaxCopyBytes || attempt + 1 == MaxCopyAttempts)
                        return Unavailable;
                    var next = (int)len + 1024;
                    ArrayPool<byte>.Shared.Return(buf);
                    buf = null;
                    buf = ArrayPool<byte>.Shared.Rent(next);
                }
                return Unavailable;
            }
            finally
            {
                if (buf is not null) ArrayPool<byte>.Shared.Return(buf);
            }
        }

        public int Report(out string json)
        {
            var rc = ReportUtf8(out var rented, out var len);
            if (rc != Ok)
            {
                json = "";
                return rc;
            }
            try
            {
                json = rented is not null && len > 0 ? Encoding.UTF8.GetString(rented, 0, len) : "";
                return Ok;
            }
            finally
            {
                if (rented is { Length: > 0 }) ArrayPool<byte>.Shared.Return(rented);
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

        private const uint ViewResolved = 2;  // KILN_REGISTRY_VIEW_RESOLVED

        public int SelectResolved(string registry, string selectorJson, out string text)
        {
            if (_r->Select == null)
            {
                text = "kiln.registry has no select here";
                return Unavailable;
            }
            string result = "";
            var rc = With(registry, r => With(selectorJson, s => Text((b, c, l) => _r->Select(ViewResolved, r, s, (byte*)b, c, (nuint*)l), out result)));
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
            for (var attempt = 0; attempt < MaxCopyAttempts; attempt++)
            {
                nuint len = 0;
                int rc;
                fixed (byte* pv = v)
                fixed (byte* pr = request)
                fixed (byte* b = buf)
                    rc = _v->ReadMany(new NativeStr { Ptr = pv, Len = (nuint)v.Length }, new NativeStr { Ptr = pr, Len = (nuint)request.Length }, b,
                        (nuint)buf.Length, &len);
                if (len < (nuint)buf.Length)
                {
                    if (rc != Ok)
                    {
                        reason = len > 0 ? Encoding.UTF8.GetString(buf, 0, (int)len) : "";
                        return rc == BufferTooSmall ? Unavailable : rc;
                    }
                    answer = buf.AsMemory(0, (int)len);
                    Volatile.Write(ref _manyBytes, (int)Math.Min(64L << 20, Math.Max(1L << 16, (long)len + 4096)));
                    return Ok;
                }
                if (rc == Ok)
                {
                    reason = "the answer length exceeded the buffer";
                    return Unavailable;
                }
                if (len > (nuint)MaxCopyBytes)
                {
                    reason = "the answer is too large";
                    return Unavailable;
                }
                if (attempt + 1 == MaxCopyAttempts)
                {
                    reason = "the answer kept growing";
                    return Unavailable;
                }
                buf = new byte[(int)len + 1024];  // kiln.registry.view copies the answer it made for the first call again
            }
            reason = "the answer kept growing";
            return Unavailable;
        }

        // An answer and, on a refusal, its reason: copied text that may need a second, larger call (kiln.registry.view copies the
        // answer it made for the first again, since 0.2.0-dev.32).
        private static int Text(Func<nint, nuint, nint, int> call, out string text, int first = 4096)
        {
            byte[]? buf = ArrayPool<byte>.Shared.Rent(Math.Max(first, 64));
            try
            {
                for (var attempt = 0; attempt < MaxCopyAttempts; attempt++)
                {
                    nuint len = 0;
                    int rc;
                    fixed (byte* b = buf) rc = call((nint)b, (nuint)buf.Length, (nint)(&len));
                    if (len < (nuint)buf.Length)
                    {
                        text = len > 0 ? Encoding.UTF8.GetString(buf, 0, (int)len) : "";
                        return rc == BufferTooSmall ? Unavailable : rc;
                    }
                    if (rc == Ok)
                    {
                        text = "the answer length exceeded the buffer";
                        return Unavailable;
                    }
                    if (len > (nuint)MaxCopyBytes)
                    {
                        text = "the answer is too large";
                        return Unavailable;
                    }
                    if (attempt + 1 == MaxCopyAttempts)
                    {
                        text = "the answer kept growing";
                        return Unavailable;
                    }
                    var next = (int)len + 1024;
                    ArrayPool<byte>.Shared.Return(buf);
                    buf = null;
                    buf = ArrayPool<byte>.Shared.Rent(next);
                }
                text = "the answer kept growing";
                return Unavailable;
            }
            finally
            {
                if (buf is not null) ArrayPool<byte>.Shared.Return(buf);
            }
        }

        private static int With(string a, Func<NativeStr, int> call)
        {
            ArgumentNullException.ThrowIfNull(a);
            if (a.Length <= 169)
            {
                Span<byte> buf = stackalloc byte[Encoding.UTF8.GetMaxByteCount(a.Length)];
                var len = Encoding.UTF8.GetBytes(a, buf);
                fixed (byte* p = buf) return call(new NativeStr { Ptr = p, Len = (nuint)len });
            }
            var byteCount = Encoding.UTF8.GetByteCount(a);
            var bytes = ArrayPool<byte>.Shared.Rent(byteCount);
            try
            {
                var len = Encoding.UTF8.GetBytes(a, bytes);
                fixed (byte* p = bytes) return call(new NativeStr { Ptr = p, Len = (nuint)len });
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(bytes);
            }
        }
    }
}
