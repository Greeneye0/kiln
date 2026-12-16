// SPDX-License-Identifier: MIT
// RegistryRows.Parse, Kiln's reader of registry.json's rows (dev.32 G3; streaming UTF-8 parser & SOH slabs in 33.9),
// on a report it does not expect and on realistic multi-MB reports: Refresh parses on a ThreadPool worker, where an
// exception would end the game's process, so a row of another shape is no row and a body that is not a report is null.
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
    public void All_JSON_value_kinds_round_trip_with_exact_parity()
    {
        var json = """
            {
              "generation": 9,
              "fields": [
                {"registry":"items","id":"game:v","field":"zero","result":0},
                {"registry":"items","id":"game:v","field":"negInt","result":-42},
                {"registry":"items","id":"game:v","field":"bigInt","result":9223372036854775807},
                {"registry":"items","id":"game:v","field":"bigUlong","result":18446744073709551615},
                {"registry":"items","id":"game:v","field":"float","result":1.25},
                {"registry":"items","id":"game:v","field":"sciPos","result":1.5e10},
                {"registry":"items","id":"game:v","field":"sciNeg","result":-2.5E-4},
                {"registry":"items","id":"game:v","field":"boolTrue","result":true},
                {"registry":"items","id":"game:v","field":"boolFalse","result":false},
                {"registry":"items","id":"game:v","field":"nullVal","result":null},
                {"registry":"items","id":"game:v","field":"emptyStr","result":""},
                {"registry":"items","id":"game:v","field":"plainStr","result":"epic"},
                {"registry":"items","id":"game:v","field":"escapedStr","result":"a\"b\\c\nd\te\u00e9"},
                {"registry":"items","id":"game:v","field":"utf8Str","result":"café 🔥"},
                {"registry":"items","id":"game:v","field":"emptyArr","result":[]},
                {"registry":"items","id":"game:v","field":"numArr","result":[1, 2.5, -3, 4e2]},
                {"registry":"items","id":"game:v","field":"nestedArr","result":[1, "two", {"three":[true, false, null]}]},
                {"registry":"items","id":"game:v","field":"emptyObj","result":{}},
                {"registry":"items","id":"game:v","field":"nestedObj","result":{"enabled":true,"tags":["a","b"],"meta":{"x":7}}}
              ],
              "truncated":{"fields":0}
            }
            """;

        var rows = RegistryRows.Parse(Encoding.UTF8.GetBytes(json), 0);
        Assert.NotNull(rows);
        Assert.Equal(9ul, rows!.Generation);
        Assert.True(rows.Complete);
        Assert.Equal(19, rows.Count);

        var legacy = (JsonObject)JsonNode.Parse(json)!;
        foreach (var item in legacy["fields"]!.AsArray())
        {
            var obj = item!.AsObject();
            var field = obj["field"]!.GetValue<string>();
            var expected = obj["result"];
            Assert.True(rows.TryGet("items", "game:v", field, out var actual), $"missing field {field}");
            Assert.True(JsonNode.DeepEquals(expected, actual), $"mismatch on field {field}");
        }

        // Typed reads and RegistryReads.Number / Numbers zero-alloc fast paths
        Assert.True(rows.TryGet("items", "game:v", "negInt", out var negInt));
        Assert.Equal(-42, negInt!.GetValue<int>());
        Assert.Equal(-42.0, RegistryReads.Number(negInt));

        Assert.True(rows.TryGet("items", "game:v", "bigInt", out var bigInt));
        Assert.Equal(long.MaxValue, bigInt!.GetValue<long>());

        Assert.True(rows.TryGet("items", "game:v", "bigUlong", out var bigUlong));
        Assert.Equal(ulong.MaxValue, bigUlong!.GetValue<ulong>());

        Assert.True(rows.TryGet("items", "game:v", "float", out var flt));
        Assert.Equal(1.25, RegistryReads.Number(flt));

        Assert.True(rows.TryGet("items", "game:v", "sciPos", out var sciPos));
        Assert.Equal(1.5e10, RegistryReads.Number(sciPos));

        Assert.True(rows.TryGet("items", "game:v", "sciNeg", out var sciNeg));
        Assert.Equal(-2.5e-4, RegistryReads.Number(sciNeg)!.Value, 12);

        Assert.True(rows.TryGet("items", "game:v", "boolTrue", out var bTrue));
        Assert.True(bTrue!.GetValue<bool>());
        Assert.Null(RegistryReads.Number(bTrue));

        Assert.True(rows.TryGet("items", "game:v", "boolFalse", out var bFalse));
        Assert.False(bFalse!.GetValue<bool>());

        Assert.True(rows.TryGet("items", "game:v", "nullVal", out var nVal));
        Assert.Null(nVal);
        Assert.False(rows.TryGet("items", "game:v", "doesNotExist", out _));

        Assert.True(rows.TryGet("items", "game:v", "escapedStr", out var esc));
        Assert.Equal("a\"b\\c\nd\te\u00e9", esc!.GetValue<string>());

        Assert.True(rows.TryGet("items", "game:v", "utf8Str", out var u8));
        Assert.Equal("café 🔥", u8!.GetValue<string>());

        Assert.True(rows.TryGet("items", "game:v", "numArr", out var numArr));
        var nums = RegistryReads.Numbers(numArr);
        Assert.NotNull(nums);
        Assert.Equal([1.0, 2.5, -3.0, 400.0], nums!);

        // Lazy materialization returns independent nodes (mutating one does not corrupt stored rows)
        Assert.True(rows.TryGet("items", "game:v", "nestedObj", out var obj1));
        obj1!.AsObject()["enabled"] = false;
        Assert.True(rows.TryGet("items", "game:v", "nestedObj", out var obj2));
        Assert.True(obj2!.AsObject()["enabled"]!.GetValue<bool>());
    }

    [Fact]
    public void Key_order_duplicates_raw_filters_truncated_and_malformed_json_match_legacy_parity()
    {
        // Reversed/mixed keys, ignored heavyweight sections, raw/rawMap/resultEntriesLeftOut, duplicate keys, escapes
        var json = """
            {
              "conflicts": [{"field":"x","text":"conflict"}],
              "writers": [{"mod":"m"}],
              "base": {"origin":"archive"},
              "refused": [{"reason":"no"}],
              "added": ["a"],
              "removed": ["b"],
              "order": ["m1","m2"],
              "schema": {"v":1},
              "regmap": {"k":"v"},
              "truncated": {"other": 99, "fields": 0},
              "fields": [
                {
                  "writers": [{"mod":"a","value":1},{"mod":"b","value":2}],
                  "result": 500,
                  "field": "maxStack",
                  "id": "game:wood",
                  "\u0072egistry": "items",
                  "raw": null,
                  "rawMap": null,
                  "resultEntriesLeftOut": null
                },
                {
                  "registry": "items",
                  "id": "game:wood",
                  "field": "maxStack",
                  "result": 1000
                },
                {
                  "registry": "items",
                  "id": "game:raw_skip",
                  "field": "f",
                  "result": 1,
                  "raw": true,
                  "resultEntriesLeftOut": 10
                },
                {
                  "registry": "items",
                  "id": "game:rawmap_skip",
                  "field": "f",
                  "result": 1,
                  "rawMap": {"k": 1},
                  "resultEntriesLeftOut": 10
                },
                {
                  "registry": "items",
                  "id": "game:dup_clear",
                  "field": "esc\\f",
                  "raw": true,
                  "raw": null,
                  "result": 11,
                  "result": 22
                },
                {
                  "registry": "items",
                  "id": "game:empty_field",
                  "field": "",
                  "result": 99
                },
                {
                  "registry": "items",
                  "id": "game:no_result",
                  "field": "maxStack"
                }
              ],
              "generation": 12
            }
            """;

        var rows = RegistryRows.Parse(json, 1)!;
        Assert.Equal(12ul, rows.Generation);
        Assert.True(rows.Complete); // raw/rawMap rows with resultEntriesLeftOut do NOT flip Complete
        Assert.Equal(2, rows.Count); // duplicate (items, game:wood, maxStack) counts once, last wins
        Assert.True(rows.TryGet("items", "game:wood", "maxStack", out var stack));
        Assert.Equal(1000, stack!.GetValue<int>());
        Assert.True(rows.TryGet("items", "game:dup_clear", "esc\\f", out var dup));
        Assert.Equal(22, dup!.GetValue<int>());
        Assert.False(rows.TryGet("items", "game:raw_skip", "f", out _));
        Assert.False(rows.TryGet("items", "game:rawmap_skip", "f", out _));
        Assert.False(rows.TryGet("items", "game:empty_field", "", out _));
        Assert.False(rows.TryGet("items", "game:no_result", "maxStack", out _));

        // Duplicate root properties (last wins)
        var dupRoot = RegistryRows.Parse(
            """{"generation":3,"generation":8,"truncated":{"fields":5},"truncated":{"fields":0},"fields":[{"registry":"items","id":"game:old","field":"a","result":1}],"fields":[{"registry":"items","id":"game:new","field":"b","result":2}]}""",
            0)!;
        Assert.Equal(8ul, dupRoot.Generation);
        Assert.True(dupRoot.Complete);
        Assert.Equal(1, dupRoot.Count);
        Assert.False(dupRoot.TryGet("items", "game:old", "a", out _));
        Assert.True(dupRoot.TryGet("items", "game:new", "b", out var bVal));
        Assert.Equal(2, bVal!.GetValue<int>());

        // Malformed JSON cases all return null without throwing
        foreach (var bad in new[]
        {
            "",
            "   ",
            "null",
            "true",
            "123",
            "\"str\"",
            "[]",
            "{",
            """{"generation":1""",
            """{"generation":1,"fields":[{"registry":"items","id":"a","field":"b","result":1}""",
            """{"generation":1} trailing""",
            """{"writers":[invalid],"generation":1}""",
            """{"generation":1,"fields":[{"registry":"items","id":"a","field":"b","result":1,}]}""",
        })
        {
            Assert.Null(RegistryRows.Parse(bad, 1));
        }
    }

    [Fact]
    public void EntryFields_satisfies_IReadOnlyDictionary_contract_across_all_storage_tiers()
    {
        // Exercise inline (1), small array (2..4, 5..8), and dictionary (9..15) tiers + >32 KiB dedicated slab result
        var bigString = new string('Z', 40_000);
        for (var fieldCount = 1; fieldCount <= 15; fieldCount++)
        {
            using var ms = new MemoryStream();
            using (var w = new Utf8JsonWriter(ms))
            {
                w.WriteStartObject();
                w.WriteNumber("generation", (ulong)fieldCount);
                w.WriteStartArray("fields");
                for (var f = 0; f < fieldCount; f++)
                {
                    w.WriteStartObject();
                    w.WriteString("registry", "items");
                    w.WriteString("id", "game:e");
                    w.WriteString("field", $"f{f}");
                    if (f == 0 && fieldCount == 15) w.WriteString("result", bigString);
                    else if (f == fieldCount - 1) w.WriteNull("result");
                    else w.WriteNumber("result", f * 10);
                    w.WriteEndObject();
                }
                // Also overwrite f0 once to verify duplicate update in every tier
                w.WriteStartObject();
                w.WriteString("registry", "items");
                w.WriteString("id", "game:e");
                w.WriteString("field", "f0");
                if (fieldCount == 15) w.WriteString("result", bigString);
                else if (fieldCount == 1) w.WriteNull("result");
                else w.WriteNumber("result", 999);
                w.WriteEndObject();
                w.WriteEndArray();
                w.WriteEndObject();
            }

            var rows = RegistryRows.Parse(ms.ToArray(), 0)!;
            Assert.Equal(fieldCount, rows.Count);
            var entry = rows.Entry("items", "game:e");
            Assert.NotNull(entry);
            Assert.Equal(fieldCount, entry!.Count);
            Assert.Equal(fieldCount, entry.Keys.Count());
            Assert.Equal(fieldCount, entry.Values.Count());

            var pairs = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
            foreach (var kv in entry) pairs[kv.Key] = kv.Value;
            Assert.Equal(fieldCount, pairs.Count);

            var nonGenericCount = 0;
            foreach (var _ in (IEnumerable)entry) nonGenericCount++;
            Assert.Equal(fieldCount, nonGenericCount);

            for (var f = 0; f < fieldCount; f++)
            {
                var key = $"f{f}";
                Assert.True(entry.ContainsKey(key));
                Assert.True(entry.TryGetValue(key, out var val));
                var indexed = entry[key];
                Assert.True(JsonNode.DeepEquals(val, indexed));
                if (f == 0 && fieldCount == 15) Assert.Equal(bigString, val!.GetValue<string>());
                else if (f == fieldCount - 1) Assert.Null(val);
                else if (f == 0) Assert.Equal(999, val!.GetValue<int>());
                else Assert.Equal(f * 10, val!.GetValue<int>());
            }

            Assert.False(entry.ContainsKey("missing"));
            Assert.False(entry.TryGetValue("missing", out _));
            Assert.Throws<KeyNotFoundException>(() => _ = entry["missing"]);
            Assert.Throws<ArgumentNullException>(() => entry.ContainsKey(null!));
            Assert.Throws<ArgumentNullException>(() => entry.TryGetValue(null!, out _));
        }
    }

    [Fact]
    public void ComputeReportHash_matches_official_XXH64_vectors_and_detects_single_bit_flips()
    {
        // Official XXH64 (seed = 0) reference vectors
        AssertXxh64(""u8, 0xEF46DB3751D8E999UL);
        AssertXxh64("a"u8, 0xD24EC4F1A98C6E5BUL);
        AssertXxh64("abc"u8, 0x44BC2CF5AD770999UL);
        AssertXxh64("abcd"u8, 0xDE0327B0D25D92CCUL);
        AssertXxh64("message digest"u8, 0x066ED728FCEEB3BEUL);
        AssertXxh64("Nobody inspects the spammish repetition"u8, 0xFBCEA83C8A378BF1UL);

        // Official xxHash 101-byte sanity buffer (exercises multi-stripe 32B loop + 4B + 1B tail)
        var sanity = new byte[101];
        uint bg = 2654435761U;
        for (var i = 0; i < sanity.Length; i++)
        {
            sanity[i] = (byte)(bg >> 24);
            bg = unchecked(bg * bg);
        }
        AssertXxh64(sanity, 0x0EAB543384F878ADUL);

        // Single-bit flip sensitivity across lengths <32, 31, 32, 33, 64, 512
        foreach (var len in new[] { 1, 7, 15, 31, 32, 33, 64, 512 })
        {
            var data = new byte[len];
            for (var i = 0; i < len; i++) data[i] = (byte)((i * 37 + 13) & 0xFF);
            RegistryReads.ComputeReportHash(data, out var base0, out var base1);

            for (var pos = 0; pos < len; pos += Math.Max(1, len / 16))
            {
                for (var bit = 0; bit < 8; bit++)
                {
                    data[pos] ^= (byte)(1 << bit);
                    RegistryReads.ComputeReportHash(data, out var f0, out var f1);
                    data[pos] ^= (byte)(1 << bit);
                    Assert.NotEqual(base0, f0);
                    Assert.NotEqual(base1, f1);
                }
            }
        }

        // Zero managed allocations on ComputeReportHash
        var big = new byte[65_536];
        RegistryReads.ComputeReportHash(big, out _, out _); // warm JIT
        var before = GC.GetAllocatedBytesForCurrentThread();
        RegistryReads.ComputeReportHash(big, out var a0, out var a1);
        RegistryReads.ComputeReportHash(big, out var b0, out var b1);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        Assert.Equal((a0, a1), (b0, b1));

        static void AssertXxh64(ReadOnlySpan<byte> input, ulong expected)
        {
            RegistryReads.ComputeReportHash(input, out var h0, out _);
            Assert.Equal(expected, h0);
        }
    }

    [Fact]
    public void Synthetic_KR_WV6T_multi_megabyte_report_matches_legacy_and_bounds_allocations()
    {
        const int fieldCount = 7715;
        var utf8 = BuildSyntheticReport(fieldCount);
        Assert.True(utf8.Length > 10 * 1024 * 1024, $"expected >10 MiB report, got {utf8.Length}");

        // Warm JIT
        var warm = RegistryRows.Parse(utf8, 4);
        Assert.NotNull(warm);

        var allocBefore = GC.GetAllocatedBytesForCurrentThread();
        var rows = RegistryRows.Parse(utf8, 4);
        var allocBytes = GC.GetAllocatedBytesForCurrentThread() - allocBefore;

        Assert.NotNull(rows);
        Assert.Equal(4ul, rows!.Generation);
        Assert.True(rows.Complete);
        Assert.Equal(fieldCount, rows.Count);

        // Verify parity across all 7 result kinds and all 5 registries
        for (var i = 0; i < fieldCount; i++)
        {
            var reg = (i % 5) switch { 0 => "items", 1 => "creatures", 2 => "skills", 3 => "recipes", _ => "loot" };
            var id = $"game:e_{i / 2:D4}";
            var fld = (i % 7) switch { 0 => "maxStack", 1 => "rarity", 2 => "scale", 3 => "cost", 4 => "inputs", 5 => "meta", _ => "nullable" };
            Assert.True(rows.TryGet(reg, id, fld, out var val), $"missing {reg}[{id}].{fld}");
            switch (i % 7)
            {
                case 0: Assert.Equal(1000 + (i % 10), val!.GetValue<int>()); break;
                case 1: Assert.Equal("epic", val!.GetValue<string>()); break;
                case 2: Assert.Equal(1.25, RegistryReads.Number(val)); break;
                case 3: Assert.Equal(4, val!.GetValue<int>()); break;
                case 4:
                    var arrNums = RegistryReads.Numbers(val);
                    Assert.NotNull(arrNums);
                    Assert.Equal([10.0, 20.0], arrNums!);
                    break;
                case 5: Assert.True(val!.AsObject()["enabled"]!.GetValue<bool>()); break;
                default: Assert.Null(val); break;
            }
        }

        // Legacy string + JsonNode.Parse + DeepClone allocated ~69 MiB for this payload; streaming parser stays well under 6 MiB.
        Assert.True(allocBytes < 6L * 1024 * 1024, $"expected <6 MiB managed allocation for {utf8.Length / (1024 * 1024)} MiB report, got {allocBytes / (1024.0 * 1024.0):F2} MiB");
    }

    private static byte[] BuildSyntheticReport(int fieldCount)
    {
        using var ms = new MemoryStream(14 * 1024 * 1024);
        using var w = new Utf8JsonWriter(ms);
        w.WriteStartObject();
        w.WriteNumber("format", 1);
        w.WriteNumber("generation", 4);
        w.WriteStartArray("fields");
        var filler = new string('x', 220);
        for (var i = 0; i < fieldCount; i++)
        {
            w.WriteStartObject();
            w.WriteString("applies", "now");
            w.WriteStartObject("base");
            w.WriteString("origin", "archive");
            w.WriteNumber("value", i);
            w.WriteEndObject();
            w.WriteString("field", (i % 7) switch { 0 => "maxStack", 1 => "rarity", 2 => "scale", 3 => "cost", 4 => "inputs", 5 => "meta", _ => "nullable" });
            w.WriteString("id", $"game:e_{i / 2:D4}");
            w.WriteString("registry", (i % 5) switch { 0 => "items", 1 => "creatures", 2 => "skills", 3 => "recipes", _ => "loot" });
            switch (i % 7)
            {
                case 0: w.WriteNumber("result", 1000 + (i % 10)); break;
                case 1: w.WriteString("result", "epic"); break;
                case 2: w.WriteNumber("result", 1.25); break;
                case 3: w.WriteNumber("result", 4); break;
                case 4: w.WriteStartArray("result"); w.WriteNumberValue(10); w.WriteNumberValue(20); w.WriteEndArray(); break;
                case 5: w.WriteStartObject("result"); w.WriteBoolean("enabled", true); w.WriteEndObject(); break;
                default: w.WriteNull("result"); break;
            }
            w.WriteStartArray("writers");
            for (var k = 0; k < 4; k++)
            {
                w.WriteStartObject();
                w.WriteString("certainty", "certain");
                w.WriteString("kind", "registry");
                w.WriteString("mod", $"mod-{k}");
                w.WriteString("source", $"mods/mod-{k}/data/edits-{i % 16}.json:{filler}");
                w.WriteNumber("value", 1000 + k);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }
        w.WriteEndArray();
        w.WriteStartArray("conflicts");
        for (var i = 0; i < 500; i++)
        {
            w.WriteStartObject();
            w.WriteString("field", $"items[game:e_{i:D4}].maxStack");
            w.WriteString("text", $"conflict {i}: {filler}");
            w.WriteEndObject();
        }
        w.WriteEndArray();
        w.WriteStartObject("truncated");
        w.WriteNumber("fields", 0);
        w.WriteEndObject();
        w.WriteEndObject();
        w.Flush();
        return ms.ToArray();
    }
}
