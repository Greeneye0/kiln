// SPDX-License-Identifier: MIT
// A world's carried record as text (CarriedStore.Text, what Write keeps): compared byte for byte with the JsonObject of
// UTF-16 strings it was built from before, for every field and form (absent, degraded and optional fields, Unicode, deep
// and large snapshots, kept offers with records, UTF-8 text, empty and non-UTF-8 bytes), read back by the reader, refused
// by it as before when damaged, and bounded in what a large snapshot allocates. Not proven here: the store around it
// (CarriedDeliveryTests) or frame time in a live world.
using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln;

public sealed class CarriedRecordTextTests
{
    private static readonly CharacterKey Hero = new(0x1122334455667788, Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-000000000001"));
    private const ulong W = 0x1111222233334444;

    private static CarriedEntry E(uint index, string json, string key) => new(CarriedPlace.Main, index, 7, 0x0102030405060708, "sword-mod", key, json);

    private static string Nested(int depth) => new string('[', depth) + new string(']', depth);

    private static CarriedParked Opaque(string id, byte[] bytes, string reason) =>
        new(id, CarriedStore.HashOf(bytes), reason, "player 1122334455667788", 1766200000000, 5, bytes, []);

    // The text Write kept through 0676d16db3: the snapshot and a kept offer's UTF-8 text as strings of their UTF-16 copies.
    private static string FormerText(CharacterKey character, CarriedStore.Record r)
    {
        static JsonObject Parked(CarriedParked p)
        {
            var o = new JsonObject
            {
                ["id"] = p.Id, ["hash"] = p.Hash, ["reason"] = p.Reason, ["source"] = p.Source, ["unixMs"] = p.UnixMs, ["revision"] = p.Revision,
                ["records"] = new JsonArray(p.Records.Select(r => (JsonNode?)r).ToArray()),
            };
            if (p.Opaque is { } bytes)
            {
                if (CarriedStore.Utf8(bytes) is { } text) o["bytes"] = text;
                else o["bytes64"] = Convert.ToBase64String(bytes);
            }
            return o;
        }
        var o = new JsonObject
        {
            ["format"] = CarriedStore.Format,
            ["character"] = character.Id.ToString("D"),
            ["ledger"] = r.Ledger.Write(),
        };
        if (r.Last is { } last) o["snapshot"] = Encoding.UTF8.GetString(CarriedCodec.Encode(last));
        if (r.Parked.Count > 0) o["parked"] = new JsonArray(r.Parked.Select(p => (JsonNode?)Parked(p)).ToArray());
        if (r.Degraded is { } d) o["degraded"] = d;
        if (r.ChangedHere is { } changed) o["changedHere"] = changed;
        return o.ToJsonString();
    }

    // Text with characters the encoder escapes, a byte order mark, a separator, a noncharacter, a pair and controls.
    private const string Unusual = "\uFEFFé 中文 \U0001F600 <&>'+`\"\\/ \n\t\u0001\u007f\u2028\uFFFE x";

    private static CarriedStore.Record Make(string name)
    {
        var r = new CarriedStore.Record();
        void Last(IEnumerable<CarriedEntry> entries)
        {
            for (var i = 0; i < 3; i++) r.Ledger.Take(r.Ledger.Next(Hero.Id, "world-a", (ulong)(i + 1), W, [E(0, $"{i}", "h")]));
            var s = r.Ledger.Next(Hero.Id, "world-a", 9, W, entries);
            r.Ledger.Take(s);
            r.Last = s;
        }
        var tag = "{\"Count\":12,\"Tag\":\"" + new string('x', 63 * 1024) + "\"}";
        switch (name)
        {
            case "absent": r.Degraded = "generation 4: no carried pairs (refused)"; break;
            case "small": Last([E(1, """{"Count":2}""", "kills")]); break;
            case "optional":
                Last([E(1, """{"Count":2}""", "kills")]);
                r.Degraded = "wörld " + Unusual;
                r.ChangedHere = "paid change é 中文 +1 \ud800 lone";
                break;
            case "unicode": Last(Enumerable.Range(0, 16).Select(i => E(1, "\"" + new string('é', 10000) + "\"", $"entry-{i:D3}"))); r.ChangedHere = "é"; break;
            case "deep":
                Last([E(1, Nested(64), "deep"), E(2, """{"a":[1,-0,1E+05,1e-5,"\u2028<&>'+`\/"],"é\"":"\ud83d\ude00","\u0000":null}""", "forms")]);
                break;
            case "many": Last(Enumerable.Range(0, 2000).Select(i => E(0, "1", $"k{i:D5}"))); break;
            case "large": Last(Enumerable.Range(0, 64).Select(i => E(3, tag, $"entry-{i:D3}"))); break;
            case "parked":
            {
                Last([E(1, """{"Count":2}""", "kills")]);
                r.Parked.Add(new CarriedParked("00000000000000a1", new string('c', 64) + "+1", "dispute é \ud800", "test <&>", 1766200000000, 3, null,
                    ["0123456789abcdef", "fedcba9876543210"]));
                var json = new CarriedSnapshot(Hero.Id, "world-b", 1, 1, [], W, Enumerable.Range(0, 3000).Select(i => E(0, "{\"a\":\"+é\"}", $"k{i:D5}"))).Wire;
                var binary = new byte[64 * 1024];
                new Random(7).NextBytes(binary);
                binary[0] = 0xFF;
                r.Parked.Add(Opaque("00000000000000b1", json, "an unrecognized schema"));
                r.Parked.Add(Opaque("00000000000000b2", Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat(Unusual, 500))), "unicode text é"));
                r.Parked.Add(Opaque("00000000000000b3", binary, "bytes"));
                r.Parked.Add(Opaque("00000000000000b4", [], "empty"));
                r.Parked.Add(Opaque("00000000000000b5", [0xC3], "a cut character"));
                r.Parked.Add(Opaque("00000000000000b6", [0xC0, 0xAF, 0xED, 0xA0, 0x80], "an overlong slash and an encoded surrogate"));
                break;
            }
            default: throw new ArgumentException(name);
        }
        return r;
    }

    private static readonly string[] Names = ["absent", "small", "optional", "unicode", "deep", "many", "large", "parked"];

    // The items the last snapshot was made of (review 12): written in place order, read back the same and written again
    // unchanged; a damaged list is not known (null: the next copy is kept), never an unreadable record.
    [Fact]
    public void CarriedRecordTextKeepsTheItemsTheLastSnapshotWasMadeOf()
    {
        var r = Make("small");
        r.Made = new() { [(CarriedPlace.Main, 1)] = "00000000000000c2", [(CarriedPlace.Worn, 4)] = "00000000000000c1" };
        var text = CarriedStore.Text(Hero, r);
        Assert.Contains("\"made\":[[1,4,\"00000000000000c1\"],[2,1,\"00000000000000c2\"]]", text);
        var back = new CarriedStore.Record();
        CarriedStore.Read(text, Hero, back);
        Assert.Equal(r.Made, back.Made);
        Assert.Equal(text, CarriedStore.Text(Hero, back));
        foreach (var damaged in new[] { "[[2,1]]", "[[2,1,\"\"]]", "[[2,1,\"a\"],[2,1,\"b\"]]", "{}", "[[\"main\",1,\"a\"]]", "[[-1,1,\"a\"]]", "[[2,1,7]]", "[null]" })
        {
            var o = JsonNode.Parse(text)!.AsObject();
            o["made"] = JsonNode.Parse(damaged);
            var read = new CarriedStore.Record();
            CarriedStore.Read(o.ToJsonString(), Hero, read);
            Assert.True(read.Made is null, damaged);
            Assert.Equal(r.Last!.Id, read.Last!.Id);
        }
    }

    [Fact]
    public void CarriedRecordTextIsTheFormerTextForEveryFieldAndForm()
    {
        foreach (var name in Names)
        {
            var r = Make(name);
            var text = CarriedStore.Text(Hero, r);
            Assert.Equal(FormerText(Hero, r), text);
            Assert.True(text.All(c => c < 0x80), name);  // escaped as before: no character outside ASCII
        }
        // the snapshot and each UTF-8 offer read as their bytes, as an older reader reads them
        var parked = Make("parked");
        var o = JsonNode.Parse(CarriedStore.Text(Hero, parked))!.AsObject();
        Assert.Equal(parked.Last!.Wire, Encoding.UTF8.GetBytes(o["snapshot"]!.GetValue<string>()));
        var kept = o["parked"]!.AsArray();
        Assert.Equal(parked.Parked[1].Opaque, Encoding.UTF8.GetBytes(kept[1]!["bytes"]!.GetValue<string>()));
        Assert.Equal(parked.Parked[2].Opaque, Encoding.UTF8.GetBytes(kept[2]!["bytes"]!.GetValue<string>()));
        Assert.Equal(parked.Parked[3].Opaque, Convert.FromBase64String(kept[3]!["bytes64"]!.GetValue<string>()));
        Assert.Equal("", kept[4]!["bytes"]!.GetValue<string>());
        Assert.NotNull(kept[5]!["bytes64"]);
        Assert.NotNull(kept[6]!["bytes64"]);
    }

    [Fact]
    public void CarriedRecordTextReadsBackAndIsRefusedAsBefore()
    {
        foreach (var name in Names)
        {
            var r = Make(name);
            var text = CarriedStore.Text(Hero, r);
            var back = new CarriedStore.Record();
            CarriedStore.Read(text, Hero, back);
            Assert.Equal(r.Last?.Wire, back.Last?.Wire);
            Assert.Equal(r.Ledger.LastId, back.Ledger.LastId);
            Assert.Equal(r.Ledger.LastRevision, back.Ledger.LastRevision);
            Assert.Equal(r.Ledger.LastAncestry, back.Ledger.LastAncestry);
            Assert.Equal(r.Ledger.Known, back.Ledger.Known);
            Assert.Equal(r.Parked.Select(p => (p.Id, p.Hash, p.UnixMs, p.Revision, string.Join(",", p.Records))),
                back.Parked.Select(p => (p.Id, p.Hash, p.UnixMs, p.Revision, string.Join(",", p.Records))));
            Assert.Equal(r.Parked.Select(p => p.Opaque is { } b ? Convert.ToBase64String(b) : "none"),
                back.Parked.Select(p => p.Opaque is { } b ? Convert.ToBase64String(b) : "none"));
            Assert.Equal(r.Degraded is null, back.Degraded is null);
            Assert.Equal(r.ChangedHere is null, back.ChangedHere is null);
            Assert.Equal(text, CarriedStore.Text(Hero, back));  // what it reads, it writes again unchanged
        }
        // damaged as before: the same refusals of the same text
        var good = CarriedStore.Text(Hero, Make("parked"));
        Assert.Equal(FormerText(Hero, Make("parked")), good);
        string Refusal(string text)
        {
            var e = Record.Exception(() => CarriedStore.Read(text, Hero, new CarriedStore.Record()));
            return e is null ? "read" : $"{e.GetType().Name}: {e.Message}";
        }
        var snapshot = JsonNode.Parse(good)!["snapshot"]!.GetValue<string>();
        Assert.StartsWith("FormatException: its last snapshot: damaged", Refusal(good.Replace("\\u0022Count\\u0022:2", "\\u0022Count\\u0022:3")));
        Assert.StartsWith("FormatException: a kept offer's bytes do not match", Refusal(good.Replace(" x\\uFEFF", " y\\uFEFF")));
        Assert.StartsWith("FormatException: format", Refusal(good.Replace("{\"format\":1", "{\"format\":2")));
        Assert.StartsWith("FormatException: the record is for another character", Refusal(CarriedStore.Text(new CharacterKey(Hero.Account, Guid.Empty), Make("parked"))));
        Assert.Contains("\\u0022", good);  // the snapshot's quotes, escaped as its UTF-16 text's were
        Assert.Equal(Make("parked").Last!.Wire.Length, Encoding.UTF8.GetByteCount(snapshot));
    }

    // The ids a settled offer is joined by (CarriedLedger.Settle): there only when used, and one that does not read leaves the
    // offer and the rest of the record as they are.
    [Fact]
    public void CarriedRecordTextKeepsTheIdsOfKeptAndSettledOffersAndNeverFailsForThem()
    {
        var r = Make("parked");
        var before = CarriedStore.Text(Hero, r);
        Assert.DoesNotContain("\"settled\"", before);
        Assert.Null(JsonNode.Parse(before)!["parked"]![0]!["snapshot"]);
        string id = new('a', 64), other = new('b', 64);
        r.Parked[0] = r.Parked[0] with { Snapshot = id };
        r.Ledger.Settle(other, 12);
        var text = CarriedStore.Text(Hero, r);
        var back = new CarriedStore.Record();
        CarriedStore.Read(text, Hero, back);
        Assert.Equal(text, CarriedStore.Text(Hero, back));
        Assert.Equal((id, true), (back.Parked[0].Snapshot, back.Ledger.Settled(other)));
        Assert.True(back.Ledger.Joins);
        foreach (var damage in new[] { "null", "7", "[]", "{}", "\"\"", $"\"{id[1..]}\"", $"\"{id}a\"", $"\"{id.ToUpperInvariant()}\"" })
        {
            var o = JsonNode.Parse(text)!;
            o["parked"]![0]!["snapshot"] = JsonNode.Parse(damage);
            o["ledger"]!["settled"]![0]!["id"] = JsonNode.Parse(damage);
            var read = new CarriedStore.Record();
            CarriedStore.Read(o.ToJsonString(), Hero, read);
            Assert.Null(read.Parked[0].Snapshot);
            Assert.False(read.Ledger.Joins);
            Assert.Equal(before, CarriedStore.Text(Hero, read));  // nothing else changed
        }
    }

    [Fact]
    public void CarriedRecordTextOfALargeSnapshotIsNotCopiedAgain()
    {
        var r = Make("large");
        for (var warm = 0; warm < 2; warm++) CarriedStore.Text(Hero, r);  // fills the pools
        var before = GC.GetAllocatedBytesForCurrentThread();
        var text = CarriedStore.Text(Hero, r);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        TestContext.Current.TestOutputHelper?.WriteLine($"carried record: {text.Length} characters, {allocated} B allocated");
        // The text itself (two bytes a character) and little else. The former UTF-16 copy of the snapshot made it four.
        Assert.InRange(allocated, 2L * text.Length, 3L * text.Length);
    }
}
