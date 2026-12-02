// SPDX-License-Identifier: MIT
using Xunit;

namespace Kiln;

public sealed class PlayerHoldProjectionTests
{
    [Theory]
    [InlineData(0u)]
    [InlineData((uint)(PlayerActions.Movement | PlayerActions.Glider))]
    public void Full_mask_has_a_fixed_wire_shape(uint actions)
    {
        var snapshot = new PlayerHoldProjection.Snapshot(2, actions, 23);
        var writer = new NetWriter();
        snapshot.Encode(writer);

        Assert.Equal(16, writer.Length);
        Assert.Equal(snapshot, Decode(writer.ToArray()));
    }

    [Theory]
    [InlineData(0u, 1u, 2ul, false)]
    [InlineData(1u, 0x80u, 2ul, false)]
    [InlineData(1u, 1u, 0ul, false)]
    [InlineData(1u, 1u, 3ul, true)]
    public void Invalid_entity_action_revision_or_trailing_bytes_are_refused(uint player, uint actions, ulong revision, bool extra)
    {
        var writer = new NetWriter().UInt32(player).UInt32(actions).UInt64(revision);
        if (extra) writer.Byte(0);
        Assert.Throws<NetFormatException>(() => Decode(writer.ToArray()));
    }

    private static PlayerHoldProjection.Snapshot Decode(byte[] bytes)
    {
        var reader = new NetReader(bytes);
        return PlayerHoldProjection.Snapshot.Decode(ref reader);
    }
}
