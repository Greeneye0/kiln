// SPDX-License-Identifier: MIT
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.Contract.Tests;

public sealed class OfferTextSyncTests
{
    [Fact]
    public void Joins_and_live_updates_share_the_same_checked_text_ids()
    {
        OfferTextSync.Text[] texts =
        [
            new(Offers.CustomVerbId("Inspect the saddle"), "Inspect the saddle"),
            new(Offers.CustomVerbId("Échanger"), "Échanger"),
        ];
        var snapshot = new OfferTextSync.Snapshot(9, 3, texts);
        var w = new NetWriter();
        snapshot.Encode(w);
        var r = new NetReader(w.ToArray());
        var message = OfferTextSync.Snapshot.Decode(ref r);
        Assert.Equal(texts, message.Texts);
        var document = JsonNode.Parse("""{"@definitions":[{"kind":"item","definition":{}}]}""")!.AsObject();
        document["@definitions"]!.AsArray().Add(new JsonObject
        {
            ["offerTexts"] = new JsonObject { ["epoch"] = 9UL, ["revision"] = 3UL, ["texts"] = snapshot.Entries() },
        });
        var fromJoin = OfferTextSync.ReadDefinitions(document)!;
        Assert.Equal(message.Epoch, fromJoin.Epoch);
        Assert.Equal(message.Revision, fromJoin.Revision);
        Assert.Equal(texts, fromJoin.Texts);
    }

    [Fact]
    public void Higher_world_epochs_and_revisions_win_and_removal_is_a_snapshot()
    {
        var earlier = new OfferTextSync.Snapshot(9, 100, [new(Offers.CustomVerbId("Old"), "Old")]);
        var removal = new OfferTextSync.Snapshot(9, 101, []);
        var nextWorld = new OfferTextSync.Snapshot(10, 0, []);
        Assert.True(removal.IsNewerThan(earlier));
        Assert.False(earlier.IsNewerThan(removal));
        Assert.False(removal.IsNewerThan(removal));
        Assert.True(nextWorld.IsNewerThan(removal));
        Assert.False(removal.IsNewerThan(nextWorld));
    }

    [Fact]
    public void Wire_rejects_bad_counts_mismatched_tags_and_duplicate_entries()
    {
        DecodeBad(new NetWriter().UInt64(1).UInt64(1).VarUInt(OfferTextSync.MaxActive + 1UL));
        DecodeBad(new NetWriter().UInt64(1).UInt64(1).VarUInt(1).UInt32(1).String("not tag one"));
        var id = Offers.CustomVerbId("Test");
        DecodeBad(new NetWriter().UInt64(1).UInt64(1).VarUInt(2).UInt32(id).String("Test").UInt32(id).String("Test"));
        Assert.False(OfferTextSync.ValidText(new string('é', 32)));
        Assert.False(OfferTextSync.ValidText("null\0byte"));
        Assert.False(OfferTextSync.ValidText("\uD800"));

        static void DecodeBad(NetWriter wire) => Assert.Throws<NetFormatException>(() =>
        {
            var reader = new NetReader(wire.ToArray());
            OfferTextSync.Snapshot.Decode(ref reader);
        });
    }
}
