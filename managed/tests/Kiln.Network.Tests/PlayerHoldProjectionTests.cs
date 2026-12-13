// SPDX-License-Identifier: MIT
using Xunit;
using Projection = Kiln.PlayerHoldProjection;

namespace Kiln;

public sealed class PlayerHoldProjectionTests
{
    private static readonly Projection.Snapshot Initial = new(2, (uint)PlayerActions.Movement, 23, 8, 944, 0);

    [Theory]
    [InlineData(0u)]
    [InlineData((uint)(PlayerActions.Movement | PlayerActions.Glider))]
    public void Full_mask_has_a_fixed_wire_shape(uint actions)
    {
        var snapshot = Initial with { Actions = actions };
        var writer = new NetWriter();
        snapshot.Encode(writer);

        Assert.Equal(40, writer.Length);
        Assert.Equal(snapshot, DecodeSnapshot(writer.ToArray()));
    }

    [Theory]
    [InlineData(0u, 1u, 2ul, 3ul, 4ul, false)]
    [InlineData(1u, 0x80u, 2ul, 3ul, 4ul, false)]
    [InlineData(1u, 1u, 0ul, 3ul, 4ul, false)]
    [InlineData(1u, 1u, 2ul, 0ul, 4ul, false)]
    [InlineData(1u, 1u, 2ul, 3ul, 0ul, false)]
    [InlineData(1u, 1u, 2ul, 3ul, 4ul, true)]
    public void Invalid_snapshot_fields_or_trailing_bytes_are_refused(uint player, uint actions, ulong revision,
        ulong world, ulong connection, bool extra)
    {
        var writer = new NetWriter();
        new Projection.Snapshot(player, actions, revision, world, connection, 0).Encode(writer);
        if (extra) writer.Byte(0);

        Assert.Throws<NetFormatException>(() => DecodeSnapshot(writer.ToArray()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Acknowledgement_has_a_fixed_wire_shape(bool installed)
    {
        var ack = new Projection.Acknowledgement(Initial, 13, 4, installed);
        var writer = new NetWriter();
        ack.Encode(writer);

        Assert.Equal(57, writer.Length);
        Assert.Equal(ack, DecodeAck(writer.ToArray()));
    }

    [Theory]
    [InlineData(0ul, 4ul, (byte)1, false)]
    [InlineData(13ul, 0ul, (byte)1, false)]
    [InlineData(13ul, 4ul, (byte)2, false)]
    [InlineData(13ul, 4ul, (byte)1, true)]
    public void Invalid_acknowledgement_fields_are_refused(ulong session, ulong sequence, byte installed, bool extra)
    {
        var writer = new NetWriter();
        Initial.Encode(writer);
        writer.UInt64(session).UInt64(sequence).Byte(installed);
        if (extra) writer.Byte(0);

        Assert.Throws<NetFormatException>(() => DecodeAck(writer.ToArray()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Acknowledgement_accepts_game_transport_four_byte_zero_padding(bool installed)
    {
        var ack = new Projection.Acknowledgement(Initial, 13, 4, installed);
        var writer = new NetWriter();
        ack.Encode(writer);
        writer.Byte(0).Byte(0).Byte(0); // kiln.net pads 8 + 57 = 65 bytes to 68 (60-byte body)

        Assert.Equal(60, writer.Length);
        Assert.True(writer.Length <= Projection.ChannelMaxMessageBytes);
        Assert.Equal(ack, DecodeAck(writer.ToArray()));

        var badNonZero = writer.ToArray();
        badNonZero[^1] = 1;
        Assert.Throws<NetFormatException>(() => DecodeAck(badNonZero));

        var badTooLong = new byte[64];
        writer.ToArray().CopyTo(badTooLong, 0);
        Assert.Throws<NetFormatException>(() => DecodeAck(badTooLong));
    }

    [Fact]
    public void Dropped_masks_and_receipts_retry_until_the_exact_hold_or_clear_is_installed()
    {
        var peer = new Projection.PeerProjection();
        var client = new Projection.ClientProjection();
        long now = 0;
        foreach (var snapshot in new[] { Initial, Initial with { Revision = 24, Actions = 0 } })
        {
            peer.Published(snapshot, snapshot.Actions == 0 ? 0ul : 17ul, now);
            // The first frame is lost after the sender accepts it.
            Assert.False(peer.RetryDue(now + Projection.RetryMs - 1));
            now += Projection.RetryMs;
            Assert.True(peer.RetryDue(now));
            peer.Published(peer.Sent, peer.NewestHold, now);
            client.Receive(peer.Sent);
            Assert.Equal(snapshot, client.Pending);
            client.Installed(snapshot, 13);
            Assert.Equal(snapshot, client.Due(now)!.Value.Snapshot);
            client.Queued(now); // the first reply is also lost
            Assert.Null(client.Due(now));
            now += Projection.RetryMs;
            Assert.True(peer.RetryDue(now));
            client.Receive(peer.Sent);
            Assert.Equal(snapshot, client.Pending);
            client.Installed(snapshot, 13);
            var ack = client.Due(now)!.Value;
            Assert.True(peer.Accepts(ack));
            peer.Confirmed(ack);
            client.Queued(now);
            Assert.False(peer.RetryDue(now + 60_000));
        }
        Assert.Null(client.Applied);
        client.Receive(Initial);
        client.Receive(Initial with { Revision = 24 });
        Assert.Null(client.Pending);
    }

    [Fact]
    public void Lost_installation_is_repeated_until_the_server_echoes_its_sequence()
    {
        var peer = new Projection.PeerProjection();
        var client = new Projection.ClientProjection();
        peer.Published(Initial, 17, 0);
        client.Receive(Initial);
        client.Installed(Initial, 13);
        peer.Confirmed(client.Due(0)!.Value);
        client.Queued(0);
        client.Lost(Initial);
        var loss = client.Due(1)!.Value;
        client.Queued(1); // dropped
        Assert.Null(client.Due(Projection.RetryMs));
        Assert.Equal(loss, client.Due(1 + Projection.RetryMs));
        client.Receive(Initial);
        Assert.Null(client.Pending);
        Assert.True(peer.Accepts(loss));
        peer.Confirmed(loss);
        Assert.True(peer.NeedsRefresh);
        Assert.False(peer.RetryDue(60_000));
        var fresh = Initial with { Revision = 24, SeenClientSequence = peer.LastSequence };
        peer.Published(fresh, 17, 1000);
        client.Receive(fresh);
        Assert.Equal(fresh, client.Pending);
        client.Installed(fresh, 14);
        Assert.True(peer.Accepts(client.Due(1000)!.Value));
        client.Queued(1000);
        Assert.Null(client.Due(60_000));
    }

    [Fact]
    public void A_clear_can_be_acknowledged_but_cannot_report_a_lost_hold()
    {
        var clear = Initial with { Actions = 0, Revision = 24 };
        var sent = new Projection.PeerProjection { Sent = clear };
        var ack = new Projection.Acknowledgement(clear, 13, 5, true);
        var writer = new NetWriter();
        ack.Encode(writer);
        Assert.Equal(ack, DecodeAck(writer.ToArray()));
        Assert.True(sent.Accepts(ack));
        writer = new NetWriter();
        (ack with { Installed = false }).Encode(writer);
        Assert.Throws<NetFormatException>(() => DecodeAck(writer.ToArray()));
        Assert.False(sent.Accepts(ack with { Installed = false }));
    }

    [Fact]
    public void Stale_or_mismatched_installations_cannot_confirm_a_current_snapshot()
    {
        var sent = new Projection.PeerProjection { Sent = Initial };
        var ack = new Projection.Acknowledgement(Initial, 13, 4, true);
        Assert.True(sent.Accepts(ack));
        sent.Confirmed(ack);
        Assert.False(sent.Accepts(ack));
        Assert.False(sent.Accepts(ack with { Sequence = 5, ClientSession = 12 }));
        Assert.False(sent.Accepts(ack with { Sequence = 5, Snapshot = Initial with { Connection = 945 } }));
        Assert.False(sent.Accepts(ack with { Sequence = 5, Snapshot = Initial with { World = 9 } }));
        Assert.False(sent.Accepts(ack with { Sequence = 5, Snapshot = Initial with { Entity = 3 } }));
        Assert.False(sent.Accepts(ack with { Sequence = 5, Snapshot = Initial with { Actions = (uint)PlayerActions.Glider } }));
        var next = Initial with { Revision = 24 };
        sent.Sent = next;
        Assert.False(sent.Accepts(ack with { Sequence = 5 }));
        Assert.True(sent.Accepts(new(next, 13, 5, true)));
    }

    [Fact]
    public void Losing_an_installed_world_revokes_a_previous_confirmation_with_a_newer_snapshot_in_flight()
    {
        var sent = new Projection.PeerProjection { Sent = Initial };
        sent.Confirmed(new(Initial, 13, 4, true));
        sent.Sent = Initial with { Revision = 24 };

        var lost = new Projection.Acknowledgement(Initial, 13, 5, false);
        Assert.True(sent.Accepts(lost));
        sent.Confirmed(lost);
        Assert.False(sent.Accepts(lost));
        Assert.False(sent.Accepts(lost with { Sequence = 6, Snapshot = Initial with { World = 9 } }));
        Assert.True(sent.Accepts(new(sent.Sent, 14, 6, true)));
    }

    [Fact]
    public void A_replacement_client_world_requires_a_snapshot_that_follows_its_loss_message()
    {
        Assert.True(Initial.CanInstallAfter(0));
        Assert.False(Initial.CanInstallAfter(5));
        Assert.False((Initial with { Revision = 24 }).CanInstallAfter(5));
        Assert.True((Initial with { Revision = 25, SeenClientSequence = 5 }).CanInstallAfter(5));
        Assert.True((Initial with { Actions = 0 }).CanInstallAfter(5));

        var sent = new Projection.PeerProjection { Sent = Initial };
        sent.Confirmed(new(Initial, 13, 4, true));
        sent.Confirmed(new(Initial, 13, 5, false));
        Assert.True(sent.NeedsRefresh);
        Assert.Equal(5ul, sent.LastSequence);
    }

    private static Projection.Snapshot DecodeSnapshot(byte[] bytes)
    {
        var reader = new NetReader(bytes);
        return Projection.Snapshot.Decode(ref reader);
    }

    private static Projection.Acknowledgement DecodeAck(byte[] bytes)
    {
        var reader = new NetReader(bytes);
        return Projection.Acknowledgement.Decode(ref reader);
    }
}
