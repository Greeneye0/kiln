// SPDX-License-Identifier: MIT
using Kiln;
using Xunit;

namespace UiInventoryTestSuite;

public sealed class OfferTextDeliveryTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Dropped_live_prompt_updates_and_removals_are_retried(bool removal)
    {
        var snapshot = new OfferTextSync.Snapshot(3, 7, removal ? [] : [new(OfferTextSync.TagId("Trade"), "Trade")]);
        var sent = new OfferTextSync.Delivery(snapshot, 100, false);
        Assert.False(sent.Due(snapshot, 101));
        Assert.True(sent.Due(snapshot with { Revision = 8 }, 101));
        Assert.False(sent.Due(snapshot, 2099));
        Assert.True(sent.Due(snapshot, 2100));
        var retry = sent with { QueuedAt = 2100 };
        Assert.False(retry.Due(snapshot, 2101));
        Assert.True(retry.Confirm(new(2, 7)).Due(snapshot, 4100));
        Assert.True(retry.Confirm(new(3, 6)).Due(snapshot, 4100));
        var confirmed = retry.Confirm(new(3, 7));
        Assert.False(confirmed.Due(snapshot, 60_100));
        Assert.True(confirmed.Due(snapshot with { Epoch = 4, Revision = 1 }, 2101));
    }

    [Fact]
    public void Prompt_receipts_require_exactly_one_world_and_revision()
    {
        static OfferTextSync.Ack Read(NetWriter writer)
        {
            var reader = new NetReader(writer.ToArray());
            return OfferTextSync.Ack.Decode(ref reader);
        }
        Assert.Equal(new OfferTextSync.Ack(7, 3), Read(new NetWriter().UInt64(7).UInt64(3)));
        Assert.Throws<NetFormatException>(() => Read(new NetWriter().UInt64(0).UInt64(3)));
        Assert.Throws<NetFormatException>(() => Read(new NetWriter().UInt64(7).UInt64(3).Byte(0)));
    }
}
