// SPDX-License-Identifier: MIT
// Binary wire codec and hardening tests for the internal kiln:visuals v1 protocol (format 3, body slots: VisualsBodySlotsTests).
using System.Buffers.Binary;
using Kiln;
using Xunit;

namespace VisualsTests;

public sealed class VisualsWireTests
{
    [Fact]
    public void Empty_snapshot_uses_static_4_byte_frame_and_decodes_without_allocating_entries()
    {
        var chunks = VisualsWire.EncodeSnapshotChunks([]);
        var frame = Assert.Single(chunks);
        Assert.Same(VisualsWire.EmptyResetSnapshot, frame);
        Assert.Equal(4, frame.Length);

        Assert.True(VisualsWire.TryDecodeSnapshot(frame, VisualsWire.MaxMessageBytes, out var reset, out var entries));
        Assert.True(reset);
        Assert.Null(entries);
    }

    [Fact]
    public void Snapshot_round_trips_show_dye_hide_and_flags()
    {
        VisualsWireEntity[] entities =
        [
            new(100, (byte)((1 << (int)VisualSlot.Head) | (1 << (int)VisualSlot.Shield) | (1 << (int)VisualSlot.Glider)),
                [
                    new((byte)VisualSlot.Head, (byte)VisualsNative.ModeItem,
                        (byte)(VisualsNative.FlagApplyWhenEmpty | VisualsNative.FlagOverrideDye), 0x1111u, 0x2222u),
                    new((byte)VisualSlot.Shield, (byte)VisualsNative.ModeHide, (byte)VisualsNative.FlagNone, 0u, 0u),
                    new((byte)VisualSlot.Glider, (byte)VisualsNative.ModeItem, (byte)VisualsNative.FlagClearDye, 0x3333u, 0u),
                ]),
            new(205, (byte)(1 << (int)VisualSlot.MainHand),
                [
                    new((byte)VisualSlot.MainHand, (byte)VisualsNative.ModeItem, (byte)VisualsNative.FlagPreserveAnimSets, 0x4444u, 0u),
                ]),
        ];

        var chunks = VisualsWire.EncodeSnapshotChunks(entities);
        var frame = Assert.Single(chunks);
        Assert.True(VisualsWire.TryDecodeSnapshot(frame, VisualsWire.MaxMessageBytes, out var reset, out var decoded));
        Assert.True(reset);
        Assert.NotNull(decoded);
        Assert.Equal(4, decoded!.Count);

        Assert.Equal(100u, decoded[0].EntityId);
        Assert.Equal((uint)VisualSlot.Head, decoded[0].Slot);
        Assert.Equal(VisualsNative.ModeItem, decoded[0].Mode);
        Assert.Equal(0x1111u, decoded[0].ItemId);
        Assert.Equal(0x2222u, decoded[0].DyeItemId);
        Assert.Equal(VisualsNative.FlagApplyWhenEmpty | VisualsNative.FlagOverrideDye, decoded[0].Flags);

        Assert.Equal(100u, decoded[1].EntityId);
        Assert.Equal((uint)VisualSlot.Shield, decoded[1].Slot);
        Assert.Equal(VisualsNative.ModeHide, decoded[1].Mode);
        Assert.Equal(0u, decoded[1].ItemId);

        Assert.Equal(100u, decoded[2].EntityId);
        Assert.Equal((uint)VisualSlot.Glider, decoded[2].Slot);
        Assert.Equal(0x3333u, decoded[2].ItemId);
        Assert.Equal(VisualsNative.FlagClearDye, decoded[2].Flags);

        Assert.Equal(205u, decoded[3].EntityId);
        Assert.Equal((uint)VisualSlot.MainHand, decoded[3].Slot);
        Assert.Equal(0x4444u, decoded[3].ItemId);
        Assert.Equal(VisualsNative.FlagPreserveAnimSets, decoded[3].Flags);
    }

    [Fact]
    public void Snapshot_chunks_large_sets_with_reset_only_on_first_chunk()
    {
        var entities = new List<VisualsWireEntity>(30);
        for (uint i = 1; i <= 30; i++)
        {
            entities.Add(new VisualsWireEntity(i, (byte)(1 << (int)VisualSlot.Head),
                [new((byte)VisualSlot.Head, (byte)VisualsNative.ModeItem, (byte)VisualsNative.FlagOverrideDye, 1000u + i, 2000u + i)]));
        }

        // Small chunk cap forces multiple chunks.
        var chunks = VisualsWire.EncodeSnapshotChunks(entities, maxMessageBytes: 120);
        Assert.True(chunks.Count >= 3);

        var total = 0;
        for (var i = 0; i < chunks.Count; i++)
        {
            Assert.True(VisualsWire.TryDecodeSnapshot(chunks[i], VisualsWire.MaxMessageBytes, out var reset, out var entries));
            Assert.Equal(i == 0, reset);
            Assert.NotNull(entries);
            total += entries!.Count;
        }
        Assert.Equal(30, total);
    }

    [Fact]
    public void Delta_and_clear_entity_round_trip_including_4_byte_zero_padding()
    {
        VisualsWireChange[] changes =
        [
            new(55, (byte)VisualSlot.UpperBody, (byte)VisualsNative.ModeItem, (byte)VisualsNative.FlagOverrideDye, 0xAAAAu, 0xBBBBu),
            new(55, (byte)VisualSlot.Feet, (byte)VisualsNative.ModeHide, 0, 0, 0),
            new(55, (byte)VisualSlot.Arms, (byte)VisualsNative.ModeNone, 0, 0, 0),
        ];

        var deltaFrame = Assert.Single(VisualsWire.EncodeDeltaChunks(changes));
        // Pad to 4-byte multiple as kiln.net's game transport does.
        var padded = new byte[(deltaFrame.Length + 3) & ~3];
        deltaFrame.CopyTo(padded, 0);

        Assert.True(VisualsWire.TryDecodeDelta(padded, VisualsWire.MaxMessageBytes, out var decoded));
        Assert.NotNull(decoded);
        Assert.Equal(3, decoded!.Count);
        Assert.Equal(0xAAAAu, decoded[0].ItemId);
        Assert.Equal(0xBBBBu, decoded[0].DyeItemId);
        Assert.Equal(VisualsNative.ModeHide, decoded[1].Mode);
        Assert.Equal(VisualsNative.ModeNone, decoded[2].Mode);

        var clearFrame = Assert.Single(VisualsWire.EncodeClearEntityChunks([10u, 20u, 30u]));
        Assert.True(VisualsWire.TryDecodeClearEntity(clearFrame, VisualsWire.MaxMessageBytes, out var ids));
        Assert.Equal([10u, 20u, 30u], ids!);
    }

    [Fact]
    public void Hardened_decoders_reject_truncated_malformed_unknown_slot_bad_flags_and_oversized_frames()
    {
        // Truncated headers
        Assert.False(VisualsWire.TryDecodeSnapshot([], VisualsWire.MaxMessageBytes, out _, out _));
        Assert.False(VisualsWire.TryDecodeSnapshot([1, 1, 0], VisualsWire.MaxMessageBytes, out _, out _));
        Assert.False(VisualsWire.TryDecodeDelta([1, 0, 1], VisualsWire.MaxMessageBytes, out _));
        Assert.False(VisualsWire.TryDecodeClearEntity([1, 0, 1], VisualsWire.MaxMessageBytes, out _));

        // Bad format version (1 is kiln:visuals', 2 kiln:visuals2's, 3 kiln:visuals3's, 4 kiln:visuals4's)
        Assert.False(VisualsWire.TryDecodeSnapshot([5, 1, 0, 0], VisualsWire.MaxMessageBytes, out _, out _));
        Assert.False(VisualsWire.TryDecodeDelta([5, 0, 1, 0, 1, 0, 0, 0, 0, 0, 0], VisualsWire.MaxMessageBytes, out _));
        Assert.False(VisualsWire.TryDecodeClearEntity([5, 0, 1, 0, 1, 0, 0, 0], VisualsWire.MaxMessageBytes, out _));
        Assert.False(VisualsWire.TryDecodeSnapshot([0, 1, 0, 0], VisualsWire.MaxMessageBytes, out _, out _));

        // Bad snapshot flags / reserved byte
        Assert.False(VisualsWire.TryDecodeSnapshot([1, 2, 0, 0], VisualsWire.MaxMessageBytes, out _, out _));
        Assert.False(VisualsWire.TryDecodeDelta([1, 1, 1, 0, 1, 0, 0, 0, 0, 0, 0], VisualsWire.MaxMessageBytes, out _));
        Assert.False(VisualsWire.TryDecodeClearEntity([1, 1, 1, 0, 1, 0, 0, 0], VisualsWire.MaxMessageBytes, out _));

        // Zero count on Delta and ClearEntity
        Assert.False(VisualsWire.TryDecodeDelta([1, 0, 0, 0], VisualsWire.MaxMessageBytes, out _));
        Assert.False(VisualsWire.TryDecodeClearEntity([1, 0, 0, 0], VisualsWire.MaxMessageBytes, out _));

        // Oversized count (> 512)
        var tooMany = new byte[4];
        tooMany[0] = 1;
        BinaryPrimitives.WriteUInt16LittleEndian(tooMany.AsSpan(2, 2), 513);
        Assert.False(VisualsWire.TryDecodeSnapshot(tooMany, VisualsWire.MaxMessageBytes, out _, out _));
        Assert.False(VisualsWire.TryDecodeDelta(tooMany, VisualsWire.MaxMessageBytes, out _));
        Assert.False(VisualsWire.TryDecodeClearEntity(tooMany, VisualsWire.MaxMessageBytes, out _));

        // Oversized buffer beyond limit
        var huge = new byte[VisualsWire.MaxMessageBytes + 8];
        huge[0] = 1;
        Assert.False(VisualsWire.TryDecodeSnapshot(huge, VisualsWire.MaxMessageBytes, out _, out _));
        Assert.False(VisualsWire.TryDecodeDelta(huge, VisualsWire.MaxMessageBytes, out _));
        Assert.False(VisualsWire.TryDecodeClearEntity(huge, VisualsWire.MaxMessageBytes, out _));

        // Unknown slot (>= 8) in Delta
        byte[] badSlot = [1, 0, 1, 0, 5, 0, 0, 0, 8, (byte)VisualsNative.ModeHide, 0];
        Assert.False(VisualsWire.TryDecodeDelta(badSlot, VisualsWire.MaxMessageBytes, out _));

        // Invalid mode (3) in Delta and ModeNone (0) in Snapshot
        byte[] badMode = [1, 0, 1, 0, 5, 0, 0, 0, 0, 3, 0];
        Assert.False(VisualsWire.TryDecodeDelta(badMode, VisualsWire.MaxMessageBytes, out _));
        byte[] snapNoneMode = [1, 1, 1, 0, 5, 0, 0, 0, 1, 0, 0];
        Assert.False(VisualsWire.TryDecodeSnapshot(snapNoneMode, VisualsWire.MaxMessageBytes, out _, out _));

        // LOCAL_PREVIEW flag (0x10) or unknown bit (0x80) rejected on wire
        byte[] localPreviewFlag = [1, 0, 1, 0, 5, 0, 0, 0, 0, (byte)VisualsNative.ModeHide, (byte)VisualsNative.FlagLocalPreview];
        Assert.False(VisualsWire.TryDecodeDelta(localPreviewFlag, VisualsWire.MaxMessageBytes, out _));

        // ClearDye + OverrideDye together rejected
        byte[] conflictDye = [1, 0, 1, 0, 5, 0, 0, 0, 0, (byte)VisualsNative.ModeItem,
            (byte)(VisualsNative.FlagClearDye | VisualsNative.FlagOverrideDye), 9, 0, 0, 0, 10, 0, 0, 0];
        Assert.False(VisualsWire.TryDecodeDelta(conflictDye, VisualsWire.MaxMessageBytes, out _));

        // Zero itemId on ModeItem / zero dyeId on OverrideDye / zero entityId
        byte[] zeroItem = [1, 0, 1, 0, 5, 0, 0, 0, 0, (byte)VisualsNative.ModeItem, 0, 0, 0, 0, 0];
        Assert.False(VisualsWire.TryDecodeDelta(zeroItem, VisualsWire.MaxMessageBytes, out _));
        byte[] zeroDye = [1, 0, 1, 0, 5, 0, 0, 0, 0, (byte)VisualsNative.ModeItem, (byte)VisualsNative.FlagOverrideDye, 9, 0, 0, 0, 0, 0, 0, 0];
        Assert.False(VisualsWire.TryDecodeDelta(zeroDye, VisualsWire.MaxMessageBytes, out _));
        byte[] zeroEntity = [1, 0, 1, 0, 0, 0, 0, 0];
        Assert.False(VisualsWire.TryDecodeClearEntity(zeroEntity, VisualsWire.MaxMessageBytes, out _));

        // Duplicate entityId in snapshot rejected
        byte[] dupSnap = [1, 1, 2, 0,
            5, 0, 0, 0, 1, (byte)VisualsNative.ModeHide, 0,
            5, 0, 0, 0, 2, (byte)VisualsNative.ModeHide, 0];
        Assert.False(VisualsWire.TryDecodeSnapshot(dupSnap, VisualsWire.MaxMessageBytes, out _, out _));

        // Non-zero trailing garbage rejected
        byte[] trailingGarbage = [1, 1, 0, 0, 0, 0, 0, 9];
        Assert.False(VisualsWire.TryDecodeSnapshot(trailingGarbage, VisualsWire.MaxMessageBytes, out _, out _));

        // Truncated halfway through itemId
        var valid = Assert.Single(VisualsWire.EncodeDeltaChunks([new(5, 0, (byte)VisualsNative.ModeItem, 0, 99, 0)]));
        for (var len = 0; len < valid.Length; len++)
            Assert.False(VisualsWire.TryDecodeDelta(valid.AsSpan(0, len), VisualsWire.MaxMessageBytes, out _));

        // Empty snapshot without reset flag rejected
        Assert.False(VisualsWire.TryDecodeSnapshot([1, 0, 0, 0], VisualsWire.MaxMessageBytes, out _, out _));

        // Non-zero trailing byte inside 4-byte padded delta/clear rejected, and 4 extra zero bytes rejected
        byte[] badDeltaPad = [1, 0, 1, 0, 5, 0, 0, 0, 0, (byte)VisualsNative.ModeHide, 0, 7];
        Assert.False(VisualsWire.TryDecodeDelta(badDeltaPad, VisualsWire.MaxMessageBytes, out _));
        byte[] overPaddedSnap = [1, 1, 0, 0, 0, 0, 0, 0];
        Assert.False(VisualsWire.TryDecodeSnapshot(overPaddedSnap, VisualsWire.MaxMessageBytes, out _, out _));
    }

    [Fact]
    public void Snapshot_chunks_over_100_and_over_512_entities_round_trip_cleanly()
    {
        const int totalEntities = 600;
        var entities = new List<VisualsWireEntity>(totalEntities);
        for (uint i = 1; i <= totalEntities; i++)
        {
            entities.Add(new VisualsWireEntity(
                i,
                (byte)((1 << (int)VisualSlot.Head) | (1 << (int)VisualSlot.Glider)),
                [
                    new((byte)VisualSlot.Head, (byte)VisualsNative.ModeItem, (byte)VisualsNative.FlagOverrideDye, 1000u + i, 2000u + i),
                    new((byte)VisualSlot.Glider, (byte)VisualsNative.ModeItem, 0, 3000u + i, 0u),
                ]));
        }

        // First test full-size wire limit (forces chunking at MaxEntitiesPerMessage = 512)
        var fullChunks = VisualsWire.EncodeSnapshotChunks(entities);
        Assert.True(fullChunks.Count >= 2);
        var seen = new HashSet<uint>();
        for (var i = 0; i < fullChunks.Count; i++)
        {
            Assert.True(VisualsWire.TryDecodeSnapshot(fullChunks[i], VisualsWire.MaxMessageBytes, out var reset, out var entries));
            Assert.Equal(i == 0, reset);
            Assert.NotNull(entries);
            foreach (var e in entries!) seen.Add(e.EntityId);
        }
        Assert.Equal(totalEntities, seen.Count);

        // Next test smaller message cap (forces >10 chunks across 600 entities)
        var smallChunks = VisualsWire.EncodeSnapshotChunks(entities, maxMessageBytes: 512);
        Assert.True(smallChunks.Count > 10);
        seen.Clear();
        for (var i = 0; i < smallChunks.Count; i++)
        {
            Assert.True(VisualsWire.TryDecodeSnapshot(smallChunks[i], 512, out var reset, out var entries));
            Assert.Equal(i == 0, reset);
            Assert.NotNull(entries);
            foreach (var e in entries!) seen.Add(e.EntityId);
        }
        Assert.Equal(totalEntities, seen.Count);
    }
}
