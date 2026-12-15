// SPDX-License-Identifier: MIT
using Kiln;
using Xunit;
using Row = Kiln.VisualsNative.AttachmentHide;

namespace VisualsTests;

public sealed unsafe class AttachmentWireTests
{
    private static Row Make(uint child)
    {
        Row r = default;
        r.Attachment.Size = (uint)sizeof(VisualsNative.AttachmentData);
        r.Attachment.Parent = 5000;
        r.Attachment.ParentIncarnation = 70;
        r.Attachment.Child = child;
        r.Attachment.Incarnation = 900;
        r.Attachment.Session = 11;
        r.Attachment.Slot = 8;
        r.Attachment.Flags = VisualsNative.AttachServerSlot | VisualsNative.AttachDynamic;
        r.Attachment.TemplateGuid[15] = 42;
        r.Attachment.ModelGuid[11] = 8;
        r.RemainingMs = 501;
        return r;
    }

    [Fact]
    public void Whole_revisions_only_expire_in_flight_and_clear_without_replaying_prior_rows()
    {
        var rx = new AttachmentWire.Receiver();
        var packets = AttachmentWire.Encode(10, [Make(6001), Make(6002), Make(6003)], 100);
        Assert.Equal(3, packets.Count);
        Assert.False(rx.Accept(packets[1], 0, out _));
        Assert.True(rx.Accept(packets[0], 10, out var rows));
        Assert.Null(rows);
        Assert.False(rx.Accept(packets[2], 11, out _));
        Assert.True(rx.Accept(packets[1], 20, out rows));
        Assert.Null(rows);
        Assert.True(rx.Accept(packets[2], 26, out rows));
        Assert.Equal(3, rows!.Length);
        var r = rows[2];
        Assert.Equal(485u, r.RemainingMs);
        Assert.Equal(6003u, r.Attachment.Child);
        Assert.Equal(42, r.Attachment.TemplateGuid[15]);
        Assert.Equal(8, r.Attachment.ModelGuid[11]);
        Assert.False(rx.Accept(packets[0], 30, out _));
        var more = AttachmentWire.Encode(11, [Make(6010), Make(6011)], 100);
        Assert.True(rx.Accept(more[0], 40, out rows));
        Assert.Null(rows);
        var clear = Assert.Single(AttachmentWire.Encode(12, [], 100));
        Assert.True(rx.Accept(clear, 50, out rows));
        Assert.Empty(rows!);
        Assert.False(rx.Accept(more[1], 51, out _));
        Assert.False(rx.Accept(clear, 52, out _));
        var slow = AttachmentWire.Encode(13, [Make(6001), Make(6002)], 100);
        Assert.True(rx.Accept(slow[0], 55, out _));
        Assert.True(rx.Accept(slow[1], 600, out rows));
        Assert.Empty(rows!);
    }

    [Fact]
    public void Invalid_frames_never_publish_a_partial_update()
    {
        var packet = Assert.Single(AttachmentWire.Encode(1, [Make(6000)], 100));
        for (var n = 0; n < packet.Length; ++n)
            Assert.False(new AttachmentWire.Receiver().Accept(packet.AsSpan(0, n), 5, out _));
        var other = Make(6001);
        other.Attachment.Session = 12;
        var stale = Make(6001);
        stale.Attachment.Incarnation = 0;
        var unbounded = Make(6001);
        unbounded.RemainingMs = uint.MaxValue;
        var flags = Make(6001);
        flags.Attachment.Flags |= 0x80000000;
        foreach (var second in new[] { Make(6000), Make(1), Make(5000), other, stale, unbounded, flags })
        {
            var mixed = Assert.Single(AttachmentWire.Encode(2, [Make(6000), second], 1024));
            Assert.False(new AttachmentWire.Receiver().Accept(mixed, 5, out var rows));
            Assert.Null(rows);
        }
        packet[15] = 0xff;
        Assert.False(new AttachmentWire.Receiver().Accept(packet, 5, out _));
    }
}
