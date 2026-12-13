// SPDX-License-Identifier: MIT
using System.Reflection;
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.Contract.Tests;

public sealed class OfferThreadTests : ContractTest
{
    [Fact]
    public void Offer_queries_require_the_tick_before_synchronizing_the_world()
    {
        Backend.TickThread = false;
        Assert.Throws<InvalidOperationException>(() => Offers.Status(new EntityId(2048)));
        Assert.Throws<InvalidOperationException>(() => Offers.IsActive(new EntityId(2048)));
        Assert.Throws<InvalidOperationException>(() => Offers.List());
        Backend.TickThread = true;
        Assert.Equal(OfferStatus.None, Offers.Status(new EntityId(2048)));
        Assert.Empty(Offers.List());
    }
}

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
    public void A_snapshot_received_before_the_world_binds_once()
    {
        var snapshot = new OfferTextSync.Snapshot(3, 2, []);
        var receipt = new OfferTextSync.Receipt(new NetPeer(NetNative.PeerServer), snapshot, 0);
        Assert.Null(receipt.ForWorld(0));
        var first = Assert.IsType<OfferTextSync.Receipt>(receipt.ForWorld(11));
        Assert.Same(snapshot, first.Value);
        Assert.Same(first, first.ForWorld(11));
        Assert.Null(first.ForWorld(0));
        Assert.Null(first.ForWorld(12));
        Assert.Null(first.Advance(snapshot, 12));
        var lateRevision = Assert.IsType<OfferTextSync.Receipt>(first.Advance(snapshot with { Revision = 3 }, 12));
        Assert.Null(lateRevision.ForWorld(12));
        var nextWorld = Assert.IsType<OfferTextSync.Receipt>(lateRevision.Advance(snapshot with { Epoch = 4 }, 12));
        Assert.Same(nextWorld, nextWorld.ForWorld(12));
    }

    [Fact]
    public void Wire_rejects_bad_counts_mismatched_tags_and_duplicate_entries()
    {
        DecodeBad(new NetWriter().UInt64(1).UInt64(1).VarUInt(OfferTextSync.MaxActive + 1UL));
        DecodeBad(new NetWriter().UInt64(1).UInt64(1).VarUInt(1).UInt32(1).String("not tag one"));
        var id = Offers.CustomVerbId("Test");
        DecodeBad(new NetWriter().UInt64(1).UInt64(1).VarUInt(2).UInt32(id).String("Test").UInt32(id).String("Test"));
        DecodeBad(new NetWriter().UInt64(1).UInt64(1).VarUInt(1).UInt32(Offers.CustomVerbId("\uFFFD")).Bytes([0xff]));
        DecodeBad(new NetWriter().UInt64(1).UInt64(1).VarUInt(0).Byte(1));
        DecodeBad(new NetWriter().UInt64(1).UInt64(1).VarUInt(0).Raw([0, 0, 0, 0]));
        var padded = new NetWriter().UInt64(1).UInt64(1).VarUInt(0).Raw([0, 0, 0]);
        var r = new NetReader(padded.ToArray());
        Assert.Empty(OfferTextSync.Snapshot.Decode(ref r).Texts);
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

/// <summary>Content-sync fixtures share one process with the offer tests. OfferLifecycleTests puts Lifecycle.Phase back to
/// Booting (the default) after each test, which starts a new server session. Its next custom prompt ("Inspect") is then
/// published under a real epoch and stays in OfferTextSync's served snapshot. Every later join carries an offer-text
/// <c>@definitions</c> entry that the fixtures' fake tables do not expect.</summary>
internal static class OfferTextFixture
{
    /// <summary>Starts this test with no offer texts served and no join export pending.</summary>
    internal static void ForgetServed()
    {
        OfferTextSync.StopServing();
        var pending = typeof(ContentSync).GetField("_offerJoinExport", BindingFlags.Static | BindingFlags.NonPublic)
                      ?? throw new InvalidOperationException("ContentSync._offerJoinExport not found");
        pending.SetValue(null, Enum.ToObject(pending.FieldType, 0));  // JoinExport.None
    }
}
