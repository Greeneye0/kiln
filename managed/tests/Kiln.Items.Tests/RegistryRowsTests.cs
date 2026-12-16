// SPDX-License-Identifier: MIT
// RegistryRows.Parse, Kiln's reader of registry.json's rows (dev.32 G3), on a report it does not expect: Refresh parses on a
// ThreadPool worker, where an exception would end the game's process, so a row of another shape is no row and a body that
// is not a report is null (review-gate-g3).
using System.Collections;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Kiln;
using Xunit;

namespace Kiln.ItemsTests;

public sealed class RegistryRowsTests
{
    [Fact]
    public void A_row_of_another_shape_is_left_out_and_never_throws()
    {
        var rows = RegistryRows.Parse("""{"generation":2,"fields":[{"registry":5,"id":"game:a","field":"maxStack","result":1},{"registry":"items","id":["x"],"field":"maxStack","result":1},{"registry":"items","id":"game:b","field":{"p":1},"result":1},{"registry":"items","id":"game:c","field":"maxStack","result":7}],"truncated":{"fields":"many"}}""", 2);
        Assert.NotNull(rows);
        Assert.Equal(["game:c"], rows!.Ids("items"));
        Assert.Equal(2ul, rows.Generation);
        Assert.True(rows.Complete);
        var odd = RegistryRows.Parse("""{"generation":"three","fields":{"not":"a list"}}""", 3)!;
        Assert.Equal(3ul, odd.Generation);
        Assert.Equal(0, odd.Count);
        Assert.Null(RegistryRows.Parse("[1, 2]", 1));
    }

    [Fact]
    public void Streaming_parse_handles_all_json_value_types_and_edge_cases()
    {
        const string json = """
        {
            "format": 1,
            "generation": 7,
            "base": {"origin": "archive", "nested": [1, 2, {"deep": true}]},
            "order": [{"mod": "ember", "version": "1.0.0"}],
            "fields": [
                {"registry":"items","id":"game:wood","field":"intVal","result":1000,"writers":[{"kind":"registry","mod":"ember","value":1000}]},
                {"registry":"items","id":"game:wood","field":"negVal","result":-42},
                {"registry":"items","id":"game:wood","field":"bigVal","result":9000000000},
                {"registry":"items","id":"game:wood","field":"floatVal","result":0.15000000596046448},
                {"registry":"items","id":"game:wood","field":"sciVal","result":1.5e-3},
                {"registry":"items","id":"game:wood","field":"trueVal","result":true},
                {"registry":"items","id":"game:wood","field":"falseVal","result":false},
                {"registry":"items","id":"game:wood","field":"nullVal","result":null},
                {"registry":"items","id":"game:wood","field":"emptyStr","result":""},
                {"registry":"items","id":"game:wood","field":"plainStr","result":"epic"},
                {"registry":"items","id":"game:wood","field":"escStr","result":"line1\n\"quoted\"\u2603"},
                {"registry":"items","id":"game:wood","field":"utf8Str","result":"Äpfel ⚔"},
                {"registry":"items","id":"game:wood","field":"emptyArr","result":[]},
                {"registry":"items","id":"game:wood","field":"numArr","result":[1, 2.5, -3]},
                {"registry":"items","id":"game:wood","field":"nestedArr","result":[1, [2, 3], "x", null, true]},
                {"registry":"items","id":"game:wood","field":"emptyObj","result":{}},
                {"registry":"items","id":"game:wood","field":"nestedObj","result":{"a":1,"b":{"c":[true,false,null]}}},
                {"registry":"items","id":"game:wood","field":"missingResult","writers":[]}
            ],
            "conflicts": [{"text": "ignored"}],
            "refused": [{"reason": "ignored"}],
            "added": [],
            "removed": [],
            "truncated": {"fields": 0}
        }
        """;

        var rows = RegistryRows.Parse(Encoding.UTF8.GetBytes(json), 0)!;
        Assert.NotNull(rows);
        Assert.Equal(7ul, rows.Generation);
        Assert.True(rows.Complete);
        Assert.Equal(17, rows.Count);
        Assert.True(rows.Any("items"));
        Assert.False(rows.Any("creatures"));

        Assert.True(rows.TryGet("items", "game:wood", "intVal", out var intVal));
        Assert.Equal(1000, intVal!.GetValue<int>());
        Assert.Equal(1000L, intVal.GetValue<long>());
        Assert.Equal(1000.0, RegistryReads.Number(intVal));
        Assert.True(intVal.AsValue().TryGetValue<JsonElement>(out var intEl) && intEl.GetInt32() == 1000);

        Assert.True(rows.TryGet("items", "game:wood", "negVal", out var negVal));
        Assert.Equal(-42, negVal!.GetValue<int>());

        Assert.True(rows.TryGet("items", "game:wood", "bigVal", out var bigVal));
        Assert.Equal(9_000_000_000L, bigVal!.GetValue<long>());

        Assert.True(rows.TryGet("items", "game:wood", "floatVal", out var floatVal));
        Assert.Equal(0.15000000596046448, RegistryReads.Number(floatVal));

        Assert.True(rows.TryGet("items", "game:wood", "sciVal", out var sciVal));
        Assert.Equal(0.0015, RegistryReads.Number(sciVal));

        Assert.True(rows.TryGet("items", "game:wood", "trueVal", out var trueVal));
        Assert.True(trueVal!.GetValue<bool>());
        Assert.True(trueVal.AsValue().TryGetValue<JsonElement>(out var trueEl) && trueEl.GetBoolean());

        Assert.True(rows.TryGet("items", "game:wood", "falseVal", out var falseVal));
        Assert.False(falseVal!.GetValue<bool>());

        Assert.True(rows.TryGet("items", "game:wood", "nullVal", out var nullVal));
        Assert.Null(nullVal);
        Assert.True(rows.Entry("items", "game:wood")!.ContainsKey("nullVal"));
        Assert.Null(rows.Entry("items", "game:wood")!["nullVal"]);

        Assert.True(rows.TryGet("items", "game:wood", "emptyStr", out var emptyStr));
        Assert.Equal("", emptyStr!.GetValue<string>());

        Assert.True(rows.TryGet("items", "game:wood", "plainStr", out var plainStr));
        Assert.Equal("epic", plainStr!.GetValue<string>());

        Assert.True(rows.TryGet("items", "game:wood", "escStr", out var escStr));
        Assert.Equal("line1\n\"quoted\"\u2603", escStr!.GetValue<string>());

        Assert.True(rows.TryGet("items", "game:wood", "utf8Str", out var utf8Str));
        Assert.Equal("Äpfel ⚔", utf8Str!.GetValue<string>());

        Assert.True(rows.TryGet("items", "game:wood", "emptyArr", out var emptyArr));
        Assert.Empty(emptyArr!.AsArray());

        Assert.True(rows.TryGet("items", "game:wood", "numArr", out var numArr));
        Assert.Equal([1.0, 2.5, -3.0], RegistryReads.Numbers(numArr));

        Assert.True(rows.TryGet("items", "game:wood", "nestedArr", out var nestedArr));
        var arr = nestedArr!.AsArray();
        Assert.Equal(5, arr.Count);
        Assert.Equal(3, arr[1]!.AsArray()[1]!.GetValue<int>());
        Assert.Equal("x", arr[2]!.GetValue<string>());
        Assert.Null(arr[3]);
        Assert.True(arr[4]!.GetValue<bool>());

        Assert.True(rows.TryGet("items", "game:wood", "emptyObj", out var emptyObj));
        Assert.Empty(emptyObj!.AsObject());

        Assert.True(rows.TryGet("items", "game:wood", "nestedObj", out var nestedObj));
        Assert.Equal(1, nestedObj!["a"]!.GetValue<int>());
        Assert.False(nestedObj["b"]!["c"]![1]!.GetValue<bool>());
        Assert.Null(nestedObj["b"]!["c"]![2]);

        Assert.False(rows.TryGet("items", "game:wood", "missingResult", out _));
    }

    [Fact]
    public void Streaming_parse_respects_property_order_duplicates_raw_and_truncation_semantics()
    {
        // result before registry/id/field, raw/rawMap null vs non-null, escaped keys/values, duplicate rows, non-contiguous entries
        const string json = """
        {
            "generation": 12,
            "fields": [
                {"result": 111, "field": "maxStack", "id": "game:a", "registry": "items", "raw": null, "rawMap": null, "resultEntriesLeftOut": null},
                {"result": 222, "registry": "items", "id": "game:b", "field": "maxStack", "raw": false},
                {"result": 333, "registry": "items", "id": "game:c", "field": "maxStack", "rawMap": "k"},
                {"result": [1], "registry": "items", "id": "game:rawcut", "field": "list", "raw": true, "resultEntriesLeftOut": 5},
                {"\u0072egistry": "items", "\u0069d": "game:a", "\u0066ield": "rarity", "\u0072esult": "rare"},
                {"registry": "items", "id": "game:other", "field": "maxStack", "result": 10},
                {"registry": "items", "id": "game:a", "field": "maxStack", "result": 1, "result": 555},
                {"registry": "items", "id": "game:a\u0062c", "field": "max\u0053tack", "result": 99},
                {"registry": "items", "registry": 5, "id": "game:bad", "field": "maxStack", "result": 1},
                {"registry": "", "id": "game:empty", "field": "maxStack", "result": 1},
                null,
                42,
                ["not-an-object"]
            ],
            "truncated": {"fields": 0}
        }
        """;

        var rows = RegistryRows.Parse(json, 1)!;
        Assert.Equal(12ul, rows.Generation);
        Assert.True(rows.Complete); // raw+resultEntriesLeftOut was skipped at raw before marking incomplete
        Assert.Equal(4, rows.Count); // game:a(maxStack=555, rarity="rare"), game:other(maxStack=10), game:abc(maxStack=99)

        Assert.True(rows.TryGet("items", "game:a", "maxStack", out var aStack));
        Assert.Equal(555, aStack!.GetValue<int>());
        Assert.True(rows.TryGet("items", "game:a", "rarity", out var aRarity));
        Assert.Equal("rare", aRarity!.GetValue<string>());
        Assert.True(rows.TryGet("items", "game:abc", "maxStack", out var abcStack));
        Assert.Equal(99, abcStack!.GetValue<int>());
        Assert.False(rows.TryGet("items", "game:b", "maxStack", out _));
        Assert.False(rows.TryGet("items", "game:c", "maxStack", out _));
        Assert.False(rows.TryGet("items", "game:bad", "maxStack", out _));

        // Non-raw row with resultEntriesLeftOut: 0 (non-null!) marks Complete=false and skips the row
        var cutZero = RegistryRows.Parse("""{"generation":2,"fields":[{"registry":"items","id":"game:a","field":"x","result":[1],"resultEntriesLeftOut":0}]}""", 0)!;
        Assert.False(cutZero.Complete);
        Assert.Equal(0, cutZero.Count);

        // Truncated after fields marks Complete=false
        var truncAfter = RegistryRows.Parse("""{"fields":[{"registry":"items","id":"game:a","field":"maxStack","result":5}],"truncated":{"fields":3}}""", 9)!;
        Assert.Equal(9ul, truncAfter.Generation);
        Assert.False(truncAfter.Complete);
        Assert.Equal(1, truncAfter.Count);

        // Duplicate top-level "fields" and "generation" (last wins, matching JsonObject)
        var dupTop = RegistryRows.Parse("""{"generation":5,"generation":"bad","fields":[{"registry":"items","id":"game:old","field":"maxStack","result":1}],"fields":[{"registry":"items","id":"game:new","field":"maxStack","result":2}]}""", 8)!;
        Assert.Equal(8ul, dupTop.Generation);
        Assert.Equal(1, dupTop.Count);
        Assert.False(dupTop.TryGet("items", "game:old", "maxStack", out _));
        Assert.True(dupTop.TryGet("items", "game:new", "maxStack", out var nv));
        Assert.Equal(2, nv!.GetValue<int>());

        // Invalid JSON / trailing tokens / premature EOF -> null
        Assert.Null(RegistryRows.Parse("", 1));
        Assert.Null(RegistryRows.Parse("   ", 1));
        Assert.Null(RegistryRows.Parse("null", 1));
        Assert.Null(RegistryRows.Parse("{} {}", 1));
        Assert.Null(RegistryRows.Parse("{} trailing", 1));
        Assert.Null(RegistryRows.Parse("""{"fields":[""", 1));
        Assert.Null(RegistryRows.Parse("""{"generation":1,"bad":nope}""", 1));
    }

    [Fact]
    public void Entry_dictionary_contract_across_small_medium_and_large_field_counts()
    {
        foreach (var fieldCount in new[] { 1, 2, 4, 8, 9, 15 })
        {
            var sb = new StringBuilder();
            sb.Append("""{"generation":3,"fields":[""");
            for (var i = 0; i < fieldCount; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append($$"""{"registry":"items","id":"game:e","field":"f{{i}}","result":{{i * 10}}}""");
            }
            // Duplicate overwrite of first field to exercise overwrite at each tier
            sb.Append(""",""");
            sb.Append("""{"registry":"items","id":"game:e","field":"f0","result":999}""");
            sb.Append("]}");

            var rows = RegistryRows.Parse(sb.ToString(), 0)!;
            Assert.Equal(fieldCount, rows.Count);
            var entry = rows.Entry("items", "game:e")!;
            Assert.Equal(fieldCount, entry.Count);
            Assert.True(entry.ContainsKey("f0"));
            Assert.False(entry.ContainsKey("missing"));
            Assert.Equal(999, entry["f0"]!.GetValue<int>());
            for (var i = 1; i < fieldCount; i++)
            {
                Assert.True(entry.TryGetValue($"f{i}", out var v));
                Assert.Equal(i * 10, v!.GetValue<int>());
            }
            Assert.Throws<KeyNotFoundException>(() => _ = entry["missing"]);
            Assert.Throws<ArgumentNullException>(() => _ = entry.ContainsKey(null!));
            Assert.Throws<ArgumentNullException>(() => _ = entry.TryGetValue(null!, out _));

            var keys = entry.Keys.OrderBy(k => k, StringComparer.Ordinal).ToArray();
            var expectedKeys = Enumerable.Range(0, fieldCount).Select(i => $"f{i}").OrderBy(k => k, StringComparer.Ordinal).ToArray();
            Assert.Equal(expectedKeys, keys);
            Assert.Equal(fieldCount, entry.Values.Count());

            var pairs = entry.ToDictionary(kv => kv.Key, kv => kv.Value!.GetValue<int>(), StringComparer.Ordinal);
            Assert.Equal(fieldCount, pairs.Count);
            Assert.Equal(999, pairs["f0"]);
            var nonGenericCount = 0;
            foreach (var _ in (IEnumerable)entry) nonGenericCount++;
            Assert.Equal(fieldCount, nonGenericCount);
        }
    }

    [Fact]
    public void Report_hash_matches_xxh64_vectors_and_detects_single_byte_changes()
    {
        // Official XXH64(seed = 0) test vectors for h0 (< 32 and >= 32 bytes)
        RegistryReads.ComputeReportHash([], out var emptyH0, out _);
        Assert.Equal(0xEF46DB3751D8E999UL, emptyH0);

        RegistryReads.ComputeReportHash("a"u8, out var aH0, out _);
        Assert.Equal(0xD24EC4F1A98C6E5BUL, aH0);

        RegistryReads.ComputeReportHash("abc"u8, out var abcH0, out _);
        Assert.Equal(0x44BC2CF5AD770999UL, abcH0);

        RegistryReads.ComputeReportHash("Nobody inspects the spammish repetition"u8, out var longH0, out _);
        Assert.Equal(0xFBCEA83C8A378BF1UL, longH0);

        var seq64 = Enumerable.Range(0, 64).Select(i => (byte)i).ToArray();
        RegistryReads.ComputeReportHash(seq64, out var seq64H0, out _);
        Assert.Equal(0xF7C67301DB6713F0UL, seq64H0);

        var seq101 = Enumerable.Range(0, 101).Select(i => (byte)i).ToArray();
        RegistryReads.ComputeReportHash(seq101, out var seq101H0, out _);
        Assert.Equal(0xE99038495F85381EUL, seq101H0);

        // Single-bit flip sensitivity across every tail/lane boundary
        foreach (var len in new[] { 1, 3, 4, 7, 8, 15, 31, 32, 33, 63, 64, 65, 1024 })
        {
            var buf = new byte[len];
            for (var i = 0; i < len; i++) buf[i] = (byte)((i * 37 + 13) & 0xFF);
            RegistryReads.ComputeReportHash(buf, out var baseH0, out var baseH1);
            foreach (var pos in new[] { 0, len / 2, len - 1 }.Distinct())
            {
                buf[pos] ^= 0x01;
                RegistryReads.ComputeReportHash(buf, out var flipH0, out var flipH1);
                buf[pos] ^= 0x01;
                Assert.True(flipH0 != baseH0 || flipH1 != baseH1, $"len={len} pos={pos} collision");
            }
        }
    }

    [Fact]
    public void Synthetic_multi_megabyte_report_matches_semantics_with_minimal_allocations()
    {
        var utf8 = BuildSyntheticKrWv6tReport(fieldCount: 7715, out var expectedKept);
        Assert.True(utf8.Length >= 10 * 1024 * 1024, $"Expected >= 10 MiB realistic report, got {utf8.Length} bytes");

        // Warm up JIT/caches once
        var warmup = RegistryRows.Parse(utf8, 4)!;
        Assert.NotNull(warmup);
        RegistryReads.ComputeReportHash(utf8.AsSpan(0, 64), out _, out _);

        // Verify hash allocates 0 bytes on 12+ MiB payload
        var hashBefore = GC.GetAllocatedBytesForCurrentThread();
        RegistryReads.ComputeReportHash(utf8, out var h0, out var h1);
        var hashAlloc = GC.GetAllocatedBytesForCurrentThread() - hashBefore;
        Assert.Equal(0L, hashAlloc);
        RegistryReads.ComputeReportHash(utf8, out var h0b, out var h1b);
        Assert.Equal((h0, h1), (h0b, h1b));

        // Measure streaming parse allocations over 12+ MiB payload (old JsonNode.Parse + string + DeepClone was ~115 MiB)
        var parseBefore = GC.GetAllocatedBytesForCurrentThread();
        var rows = RegistryRows.Parse(utf8, 4)!;
        var parseAlloc = GC.GetAllocatedBytesForCurrentThread() - parseBefore;

        Assert.NotNull(rows);
        Assert.Equal(4ul, rows.Generation);
        Assert.True(rows.Complete);
        Assert.Equal(expectedKept, rows.Count);
        Assert.True(rows.Any("items"));
        Assert.True(rows.Any("creatures"));
        Assert.True(rows.Any("skills"));
        Assert.True(rows.Any("recipes"));
        Assert.True(rows.Any("loot"));

        // Verify semantic parity across all represented value kinds
        Assert.True(rows.TryGet("items", "game:item_0000", "maxStack", out var stack0));
        Assert.Equal(1000, stack0!.GetValue<int>());
        Assert.True(rows.TryGet("items", "game:item_0000", "rarity", out var rarity0));
        Assert.Equal("epic", rarity0!.GetValue<string>());
        Assert.True(rows.TryGet("creatures", "game:mob_0001", "scale", out var scale1));
        Assert.Equal(1.25, RegistryReads.Number(scale1));
        Assert.True(rows.TryGet("skills", "game:skill_00000002", "cost", out var cost2));
        Assert.Equal(4, cost2!.GetValue<int>());
        Assert.True(rows.TryGet("recipes", "game:recipe_0003", "inputs", out var inputs3));
        Assert.Equal(2, inputs3!.AsArray().Count);
        Assert.True(rows.TryGet("loot", "game:drop_0004", "meta", out var meta4));
        Assert.True(meta4!["enabled"]!.GetValue<bool>());
        Assert.True(rows.TryGet("items", "game:item_0005", "nullable", out var null5));
        Assert.Null(null5);
        Assert.False(rows.TryGet("items", "game:raw_0000", "keen::ItemInfo/maxStackSize", out _));

        // Streaming parse must allocate far less than the raw JSON size (< 4 MiB for a > 10 MiB report; typically ~1 MiB)
        Assert.True(parseAlloc < 4L * 1024 * 1024,
            $"Expected streaming parse of {utf8.Length / (1024.0 * 1024.0):0.0} MiB report to allocate < 4 MiB, allocated {parseAlloc / (1024.0 * 1024.0):0.00} MiB");
    }

    [Fact]
    public async Task Mutation_isolation_and_concurrent_reads_never_corrupt_snapshot()
    {
        const string json = """
        {
            "generation": 9,
            "fields": [
                {"registry":"items","id":"game:one","field":"meta","result":{"a":1,"tags":["x","y"]}},
                {"registry":"items","id":"game:med","field":"f0","result":{"n":10}},
                {"registry":"items","id":"game:med","field":"f1","result":[1,2,3]},
                {"registry":"items","id":"game:med","field":"f2","result":true},
                {"registry":"items","id":"game:big","field":"k0","result":{"v":0}},
                {"registry":"items","id":"game:big","field":"k1","result":[10,20]},
                {"registry":"items","id":"game:big","field":"k2","result":"hello"},
                {"registry":"items","id":"game:big","field":"k3","result":3},
                {"registry":"items","id":"game:big","field":"k4","result":4},
                {"registry":"items","id":"game:big","field":"k5","result":5},
                {"registry":"items","id":"game:big","field":"k6","result":6},
                {"registry":"items","id":"game:big","field":"k7","result":7},
                {"registry":"items","id":"game:big","field":"k8","result":8},
                {"registry":"items","id":"game:big","field":"k9","result":null}
            ]
        }
        """;

        var rows = RegistryRows.Parse(json, 0)!;

        // Caller mutating returned JsonObject / JsonArray must never corrupt cached snapshot
        Assert.True(rows.TryGet("items", "game:one", "meta", out var obj1));
        obj1!.AsObject()["a"] = 999;
        obj1["tags"]!.AsArray().Add("mutated");
        obj1.AsObject()["injected"] = true;

        Assert.True(rows.TryGet("items", "game:one", "meta", out var obj2));
        Assert.NotSame(obj1, obj2);
        Assert.Equal(1, obj2!["a"]!.GetValue<int>());
        Assert.Equal(2, obj2["tags"]!.AsArray().Count);
        Assert.False(obj2.AsObject().ContainsKey("injected"));

        // Entry indexer, Values, and GetEnumerator also return fresh isolated nodes
        var med = rows.Entry("items", "game:med")!;
        var arr1 = med["f1"]!.AsArray();
        arr1.Clear();
        Assert.Equal(3, med["f1"]!.AsArray().Count);
        foreach (var v in med.Values)
            if (v is JsonObject jo) jo["n"] = -1;
        Assert.Equal(10, med["f0"]!["n"]!.GetValue<int>());

        // Concurrent readers mutating their own returned nodes never race or corrupt state
        var tasks = Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
        {
            for (var i = 0; i < 200; i++)
            {
                Assert.True(rows.TryGet("items", "game:one", "meta", out var o));
                Assert.Equal(1, o!["a"]!.GetValue<int>());
                o.AsObject()["a"] = i;

                var big = rows.Entry("items", "game:big")!;
                var b0 = big["k0"]!.AsObject();
                Assert.Equal(0, b0["v"]!.GetValue<int>());
                b0["v"] = i;

                var b1 = big["k1"]!.AsArray();
                Assert.Equal(2, b1.Count);
                b1.Add(i);

                var seen = 0;
                foreach (var kv in big)
                {
                    if (kv.Key == "k9") Assert.Null(kv.Value);
                    seen++;
                }
                Assert.Equal(10, seen);
            }
        })).ToArray();
        await Task.WhenAll(tasks);

        // Snapshot remains pristine after all concurrent mutations
        Assert.True(rows.TryGet("items", "game:big", "k0", out var finalK0));
        Assert.Equal(0, finalK0!["v"]!.GetValue<int>());
        Assert.True(rows.TryGet("items", "game:big", "k1", out var finalK1));
        Assert.Equal(2, finalK1!.AsArray().Count);
    }

    [Fact]
    public void Streaming_parse_handles_surrogates_escapes_whitespace_duplicates_large_slices_and_invalid_utf8()
    {
        // Escaped quotes, backslashes, surrogate pairs, leading/trailing whitespace, duplicate flags (last wins), dedicated >32 KiB slab
        var largeString = new string('L', 40_000);
        var json = "  \n\t " + $$$"""
        {
            "generation": 4,
            "truncated": {"fields": 5},
            "truncated": {"fields": 2, "fields": 0},
            "fields": [
                {"registry":"it\"em\\s","id":"game:\uD83D\uDE00\"q\"","field":"f\\1\uD83D\uDE00","result":"val \"q\" \\ \uD83D\uDE00"},
                {"registry":"items","id":"game:unraw","field":"x","raw":true,"raw":null,"rawMap":"k","rawMap":null,"resultEntriesLeftOut":5,"resultEntriesLeftOut":null,"result":   42   },
                {"registry":"items","id":"game:dupobj","field":"meta","result":{"a":1,"a":2}},
                {"registry":"items","id":"game:bigslice","field":"blob","result":"{{{largeString}}}"},
                {"registry":"items","id":"game:afterbig","field":"small","result":7}
            ]
        }
        """ + "  \r\n ";

        var rows = RegistryRows.Parse(json, 1)!;
        Assert.NotNull(rows);
        Assert.Equal(4ul, rows.Generation);
        Assert.True(rows.Complete);
        Assert.Equal(5, rows.Count);

        Assert.True(rows.TryGet("it\"em\\s", "game:\U0001F600\"q\"", "f\\1\U0001F600", out var escRes));
        Assert.Equal("val \"q\" \\ \U0001F600", escRes!.GetValue<string>());

        Assert.True(rows.TryGet("items", "game:unraw", "x", out var unraw));
        Assert.Equal(42, unraw!.GetValue<int>());

        Assert.True(rows.TryGet("items", "game:dupobj", "meta", out var dupObj));
        // Parity with .NET 10 JsonNode.Parse: nested JsonObject rejects duplicate keys on dictionary init
        Assert.Throws<ArgumentException>(() => _ = dupObj!["a"]);

        Assert.True(rows.TryGet("items", "game:bigslice", "blob", out var bigSlice));
        Assert.Equal(largeString, bigSlice!.GetValue<string>());

        Assert.True(rows.TryGet("items", "game:afterbig", "small", out var afterBig));
        Assert.Equal(7, afterBig!.GetValue<int>());

        // Unpaired surrogate escape in id / property name -> null (never throws InvalidOperationException on worker)
        Assert.Null(RegistryRows.Parse("""{"fields":[{"registry":"items","id":"game:\uD800","field":"x","result":1}]}""", 1));
        Assert.Null(RegistryRows.Parse("""{"fields":[{"\uD800":1,"registry":"items","id":"game:a","field":"x","result":1}]}""", 1));

        // Invalid raw UTF-8 bytes in id, escaped id, or result -> null (never throws or poisons SlabStore)
        var badIdBytes = Encoding.UTF8.GetBytes("""{"fields":[{"registry":"items","id":"game:X","field":"x","result":1}]}""");
        badIdBytes[Array.IndexOf(badIdBytes, (byte)'X')] = 0xFF;
        Assert.Null(RegistryRows.Parse(badIdBytes, 1));

        var badEscIdBytes = Encoding.UTF8.GetBytes("""{"fields":[{"registry":"items","id":"game:\nX","field":"x","result":1}]}""");
        badEscIdBytes[Array.IndexOf(badEscIdBytes, (byte)'X')] = 0xFF;
        Assert.Null(RegistryRows.Parse(badEscIdBytes, 1));

        var badResultBytes = Encoding.UTF8.GetBytes("""{"fields":[{"registry":"items","id":"game:a","field":"x","result":"X"}]}""");
        badResultBytes[Array.IndexOf(badResultBytes, (byte)'X')] = 0xFF;
        Assert.Null(RegistryRows.Parse(badResultBytes, 1));
    }

    [Fact]
    public void Number_handles_all_numeric_types_and_edge_cases()
    {
        // Parsed JsonNode values
        Assert.Equal(42.0, RegistryReads.Number(JsonNode.Parse("42")));
        Assert.Equal(-7.5, RegistryReads.Number(JsonNode.Parse("-7.5")));
        Assert.Equal((double)long.MaxValue, RegistryReads.Number(JsonNode.Parse("9223372036854775807")));
        Assert.Equal((double)long.MinValue, RegistryReads.Number(JsonNode.Parse("-9223372036854775808")));
        Assert.Equal((double)ulong.MaxValue, RegistryReads.Number(JsonNode.Parse("18446744073709551615")));
        Assert.Equal(0.0015, RegistryReads.Number(JsonNode.Parse("1.5e-3")));
        Assert.Equal(1e20, RegistryReads.Number(JsonNode.Parse("1e20")));
        Assert.Equal(double.PositiveInfinity, RegistryReads.Number(JsonNode.Parse("1e500")));
        Assert.Equal(double.NegativeInfinity, RegistryReads.Number(JsonNode.Parse("-1e500")));

        // Directly constructed JsonValue primitives (used by tests and fakes)
        Assert.Equal(123.0, RegistryReads.Number(JsonValue.Create(123)));
        Assert.Equal((double)long.MaxValue, RegistryReads.Number(JsonValue.Create(long.MaxValue)));
        Assert.Equal((double)ulong.MaxValue, RegistryReads.Number(JsonValue.Create(ulong.MaxValue)));
        Assert.Equal(1.25, RegistryReads.Number(JsonValue.Create(1.25f)));
        Assert.Equal(123.456, RegistryReads.Number(JsonValue.Create(123.456m)));
        Assert.Equal((double)decimal.MaxValue, RegistryReads.Number(JsonValue.Create(decimal.MaxValue)));
        Assert.Equal(5.0, RegistryReads.Number(JsonValue.Create((short)5)));
        Assert.Equal(9.0, RegistryReads.Number(JsonValue.Create((byte)9)));
        Assert.True(double.IsNaN(RegistryReads.Number(JsonValue.Create(double.NaN))!.Value));
        Assert.Equal(double.PositiveInfinity, RegistryReads.Number(JsonValue.Create(double.PositiveInfinity)));
        Assert.True(double.IsNaN(RegistryReads.Number(JsonValue.Create(float.NaN))!.Value));
        Assert.Equal(double.NegativeInfinity, RegistryReads.Number(JsonValue.Create(float.NegativeInfinity)));

        // Non-numbers (including numeric strings, matching prior behavior) -> null
        Assert.Null(RegistryReads.Number(null));
        Assert.Null(RegistryReads.Number(JsonNode.Parse("\"42\"")));
        Assert.Null(RegistryReads.Number(JsonValue.Create("3.14")));
        Assert.Null(RegistryReads.Number(JsonNode.Parse("true")));
        Assert.Null(RegistryReads.Number(JsonValue.Create(false)));
        Assert.Null(RegistryReads.Number(JsonNode.Parse("{}")));
        Assert.Null(RegistryReads.Number(JsonNode.Parse("[]")));
    }

    private static byte[] BuildSyntheticKrWv6tReport(int fieldCount, out int expectedKept)
    {
        using var ms = new MemoryStream(14 * 1024 * 1024);
        using var w = new Utf8JsonWriter(ms);
        w.WriteStartObject();
        w.WriteNumber("format", 1);
        w.WriteNumber("pid", 12345);
        w.WriteString("written", "2026-12-16T14:00:00Z");
        w.WriteNumber("generation", 4);
        w.WriteString("phase", "worldLoad");
        w.WriteStartObject("base");
        w.WriteString("origin", "archive");
        w.WriteString("writer", "game");
        w.WriteEndObject();
        w.WriteStartArray("order");
        for (var i = 0; i < 9; i++)
        {
            w.WriteStartObject();
            w.WriteString("mod", $"mod-{i}");
            w.WriteString("version", "1.0.0");
            w.WriteString("editsHash", new string('a', 64));
            w.WriteEndObject();
        }
        w.WriteEndArray();

        w.WriteStartArray("fields");
        expectedKept = 0;
        var filler = new string('x', 220);
        for (var i = 0; i < fieldCount; i++)
        {
            w.WriteStartObject();
            w.WriteString("applies", "now");
            w.WriteStartObject("base");
            w.WriteString("origin", "archive");
            w.WriteNumber("value", i);
            w.WriteEndObject();

            var isRaw = (i % 50) == 49;
            if (isRaw)
            {
                w.WriteString("field", "keen::ItemInfo/maxStackSize");
                w.WriteString("id", $"game:raw_{i / 50:D4}");
                w.WriteBoolean("raw", true);
                w.WriteString("registry", "items");
                w.WriteNumber("result", 999);
            }
            else
            {
                expectedKept++;
                switch (i % 7)
                {
                    case 0:
                        w.WriteString("field", "maxStack");
                        w.WriteString("id", $"game:item_{i / 7:D4}");
                        w.WriteString("registry", "items");
                        w.WriteNumber("result", 1000 + (i % 10));
                        break;
                    case 1:
                        w.WriteString("field", "rarity");
                        w.WriteString("id", $"game:item_{i / 7:D4}");
                        w.WriteString("registry", "items");
                        w.WriteString("result", "epic");
                        break;
                    case 2:
                        w.WriteString("field", "scale");
                        w.WriteString("id", $"game:mob_{i / 7 + 1:D4}");
                        w.WriteString("registry", "creatures");
                        w.WriteNumber("result", 1.25);
                        break;
                    case 3:
                        w.WriteString("field", "cost");
                        w.WriteString("id", $"game:skill_{i / 7 + 2:x8}");
                        w.WriteString("registry", "skills");
                        w.WriteNumber("result", 4);
                        break;
                    case 4:
                        w.WriteString("field", "inputs");
                        w.WriteString("id", $"game:recipe_{i / 7 + 3:D4}");
                        w.WriteString("registry", "recipes");
                        w.WriteStartArray("result");
                        w.WriteNumberValue(10);
                        w.WriteNumberValue(20);
                        w.WriteEndArray();
                        break;
                    case 5:
                        w.WriteString("field", "meta");
                        w.WriteString("id", $"game:drop_{i / 7 + 4:D4}");
                        w.WriteString("registry", "loot");
                        w.WriteStartObject("result");
                        w.WriteBoolean("enabled", true);
                        w.WriteNumber("weight", 2.5);
                        w.WriteEndObject();
                        break;
                    default:
                        w.WriteString("field", "nullable");
                        w.WriteString("id", $"game:item_{i / 7 + 5:D4}");
                        w.WriteString("registry", "items");
                        w.WriteNull("result");
                        break;
                }
            }

            w.WriteString("winner", "ember");
            // Heavyweight writers chain (the dominant weight of real 12.6 MiB registry.json reports)
            w.WriteStartArray("writers");
            for (var k = 0; k < 4; k++)
            {
                w.WriteStartObject();
                w.WriteString("certainty", "certain");
                w.WriteNumber("generation", 1);
                w.WriteString("kind", "registry");
                w.WriteString("mod", $"mod-{k}");
                w.WriteNumber("n", i * 4 + k);
                w.WriteString("source", $"mods/mod-{k}/data/edits-{i % 16}.json:{filler}");
                w.WriteString("stage", "alter");
                w.WriteNumber("value", 1000 + k);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }
        w.WriteEndArray();

        // Heavyweight conflicts/refused sections (ignored by RegistryReads)
        w.WriteStartArray("conflicts");
        for (var i = 0; i < 500; i++)
        {
            w.WriteStartObject();
            w.WriteString("field", $"items[game:item_{i:D4}].maxStack");
            w.WriteString("kind", "overridden");
            w.WriteString("winner", "mod-1");
            w.WriteString("loser", "mod-0");
            w.WriteString("text", $"conflict detail {i}: {filler}");
            w.WriteEndObject();
        }
        w.WriteEndArray();
        w.WriteStartArray("refused");
        w.WriteEndArray();
        w.WriteStartArray("added");
        w.WriteEndArray();
        w.WriteStartArray("removed");
        w.WriteEndArray();
        w.WriteStartObject("truncated");
        w.WriteNumber("fields", 0);
        w.WriteNumber("conflicts", 0);
        w.WriteEndObject();
        w.WriteEndObject();
        w.Flush();
        return ms.ToArray();
    }
}
