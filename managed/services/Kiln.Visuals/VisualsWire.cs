// SPDX-License-Identifier: MIT
// Compact binary protocol for the internal replication channels (Server -> Client): kiln:visuals carries format 1 frames,
// kiln:visuals2 (since 0.2.0-dev.32.35) format 2 frames, which add KEEP entries and three colours after an entry with the
// COLORS flag, kiln:visuals3 (since 0.2.0-dev.33) format 3 frames, which add the body slots (Skin .. Beard, 8..12) with a
// 16-bit slot mask in snapshots, and kiln:visuals4 (since 0.2.0-dev.33, char-3-parts) format 4 frames, which add the 13
// humanoid body-part slots (BodyHead .. BodyFeet, 13..25) with a 32-bit slot mask in snapshots. A peer that lacks a channel
// (an older Kiln) never gets its frames: kiln.net sends a channel's messages only to peers that have it, and the server
// gives such a peer the newest format it reads with what that format cannot say left out (body parts for formats 1..3;
// body slots for formats 1 and 2; colours and KEEP entries for format 1; docs/kiln/services/visuals.md, Replication).
// Every decode validates lengths, version, flags, slots, modes, and bounds before returning so malformed, truncated, or
// oversized frames never throw unhandled exceptions or leave partial state; a format 1 frame is held to format 1's rules.
using System.Buffers.Binary;

namespace Kiln;

internal readonly record struct VisualsWireSlot(byte Slot, byte Mode, byte SyncFlags, uint ItemId, uint DyeItemId,
    VisualsNative.ColorsData Colors = default);

internal readonly record struct VisualsWireEntity(uint EntityId, uint SlotMask, VisualsWireSlot[] Slots);

internal readonly record struct VisualsWireChange(uint EntityId, byte Slot, byte Mode, byte SyncFlags, uint ItemId, uint DyeItemId,
    VisualsNative.ColorsData Colors = default);

internal static class VisualsWire
{
    public const string ChannelName = "kiln:visuals";
    public const string ChannelNameV2 = "kiln:visuals2";
    public const string ChannelNameV3 = "kiln:visuals3";
    public const string ChannelNameV4 = "kiln:visuals4";
    public const string ChannelVersion = "1";

    public const ushort MsgSnapshot = 1;
    public const ushort MsgDelta = 2;
    public const ushort MsgClearEntity = 3;

    public const byte FormatVersion = 1;
    public const byte FormatVersionV2 = 2;
    public const byte FormatVersionV3 = 3;
    public const byte FormatVersionV4 = 4;
    public const byte SnapshotFlagReset = 1;

    public const int MaxMessageBytes = 64 * 1024;
    public const int MaxEntitiesPerMessage = 512;
    public const int MaxChangesPerDelta = 512;
    public const int HeaderBytes = 4;

    private const int ColorBytes = 12;          // color0..2, format 2 only
    private const int MaxSlotBytes = 2 + 4 + 4 + ColorBytes; // mode(1) + flags(1) + itemId(4) + dyeItemId(4) + colours(12)
    private const int MaxChangeBytes = 4 + 1 + 1 + 1 + 4 + 4 + ColorBytes;

    /// <summary>Static 4-byte empty reset snapshot (zero allocations when a client joins with no overrides active).</summary>
    public static readonly byte[] EmptyResetSnapshot = [FormatVersion, SnapshotFlagReset, 0, 0];

    /// <summary>True when the message body ends at <paramref name="end"/> or only kiln.net's 4-byte zero padding follows.</summary>
    public static bool EndsAt(ReadOnlySpan<byte> body, int end)
    {
        if (end < 0 || end > body.Length) return false;
        if (end == body.Length) return true;
        return body.Length % 4 == 0 && body.Length - end <= 3 && body[end..].IndexOfAnyExcept((byte)0) < 0;
    }

    private static int Padded(int limit) => (limit + 3) & ~3;

    private static bool KnownVersion(byte version) =>
        version is FormatVersion or FormatVersionV2 or FormatVersionV3 or FormatVersionV4;

    /// <summary>The slots a frame of <paramref name="version"/> carries: body slots need format 3, body parts format 4.</summary>
    public static int SlotLimit(byte version) => version switch
    {
        FormatVersionV4 => VisualsNative.SlotCount,
        FormatVersionV3 => VisualsNative.V3SlotCount,
        _ => VisualsNative.LegacySlotCount,
    };

    /// <summary>Snapshot entity header: id (4) and the slot mask (1 byte in v1/v2, 2 in v3, 4 in v4).</summary>
    private static int EntityHeaderBytes(byte version) => version switch
    {
        FormatVersionV4 => 8,
        FormatVersionV3 => 6,
        _ => 5,
    };

    /// <summary>The largest entity a frame of <paramref name="version"/> can carry (the smallest chunk limit).</summary>
    private static int MaxEntityBytes(byte version) => EntityHeaderBytes(version) + SlotLimit(version) * MaxSlotBytes;

    /// <summary>The bytes after an entry's mode and flags: item (ITEM), dye (OVERRIDE_DYE on ITEM or KEEP), colours.</summary>
    private static int EntryTailBytes(byte mode, byte flags)
    {
        if (mode is not ((byte)VisualsNative.ModeItem or (byte)VisualsNative.ModeKeep)) return 0;
        var n = mode == VisualsNative.ModeItem ? 4 : 0;
        if ((flags & VisualsNative.FlagOverrideDye) != 0) n += 4;
        if ((flags & VisualsNative.FlagColors) != 0) n += ColorBytes;
        return n;
    }

    private static int SlotPayloadBytes(byte mode, byte flags) => 2 + EntryTailBytes(mode, flags);

    private static int ChangePayloadBytes(byte mode, byte flags) => 7 + EntryTailBytes(mode, flags);

    private static bool ValidSyncFlags(byte mode, byte flags, byte version)
    {
        var mask = version >= FormatVersionV2 ? VisualsNative.SyncFlagsMaskV2 : VisualsNative.SyncFlagsMask;
        if ((flags & ~mask) != 0) return false;
        if (mode == VisualsNative.ModeNone) return flags == 0;
        if (mode == VisualsNative.ModeHide) return (flags & (VisualsNative.FlagOverrideDye | VisualsNative.FlagColors)) == 0;
        if (mode == VisualsNative.ModeItem || (mode == VisualsNative.ModeKeep && version >= FormatVersionV2))
        {
            if ((flags & VisualsNative.FlagClearDye) != 0 && (flags & VisualsNative.FlagOverrideDye) != 0) return false;
            return true;
        }
        return false;
    }

    /// <summary>A format 1 reader's view of an entry: no colours, and a KEEP entry (which format 1 cannot say) is none.</summary>
    private static (byte Mode, byte Flags) Downgrade(byte mode, byte flags) =>
        mode == VisualsNative.ModeKeep ? ((byte)VisualsNative.ModeNone, (byte)0) : (mode, (byte)(flags & VisualsNative.SyncFlagsMask));

    private static int WriteEntryTail(Span<byte> buf, int at, byte mode, byte flags, uint itemId, uint dyeItemId,
        in VisualsNative.ColorsData colors)
    {
        if (mode is not ((byte)VisualsNative.ModeItem or (byte)VisualsNative.ModeKeep)) return at;
        if (mode == VisualsNative.ModeItem)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(buf.Slice(at, 4), itemId);
            at += 4;
        }
        if ((flags & VisualsNative.FlagOverrideDye) != 0)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(buf.Slice(at, 4), dyeItemId);
            at += 4;
        }
        if ((flags & VisualsNative.FlagColors) != 0)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(buf.Slice(at, 4), colors.Color0);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.Slice(at + 4, 4), colors.Color1);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.Slice(at + 8, 4), colors.Color2);
            at += ColorBytes;
        }
        return at;
    }

    /// <summary>Validates an entry's tail at <paramref name="at"/> (moving past it). False when it is cut short or an id is 0.</summary>
    private static bool SkipEntryTail(ReadOnlySpan<byte> body, ref int at, byte mode, byte flags)
    {
        if (mode is not ((byte)VisualsNative.ModeItem or (byte)VisualsNative.ModeKeep)) return true;
        if (mode == VisualsNative.ModeItem)
        {
            if (body.Length - at < 4 || BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(at, 4)) == 0) return false;
            at += 4;
        }
        if ((flags & VisualsNative.FlagOverrideDye) != 0)
        {
            if (body.Length - at < 4 || BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(at, 4)) == 0) return false;
            at += 4;
        }
        if ((flags & VisualsNative.FlagColors) != 0)
        {
            if (body.Length - at < ColorBytes) return false;
            at += ColorBytes;
        }
        return true;
    }

    private static void ReadEntryTail(ReadOnlySpan<byte> body, ref int at, byte mode, byte flags, out uint itemId, out uint dyeId,
        out VisualsNative.ColorsData colors)
    {
        itemId = 0;
        dyeId = 0;
        colors = default;
        if (mode is not ((byte)VisualsNative.ModeItem or (byte)VisualsNative.ModeKeep)) return;
        if (mode == VisualsNative.ModeItem)
        {
            itemId = BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(at, 4));
            at += 4;
        }
        if ((flags & VisualsNative.FlagOverrideDye) != 0)
        {
            dyeId = BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(at, 4));
            at += 4;
        }
        if ((flags & VisualsNative.FlagColors) != 0)
        {
            colors = new VisualsNative.ColorsData(
                BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(at, 4)),
                BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(at + 4, 4)),
                BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(at + 8, 4)));
            at += ColorBytes;
        }
    }

    // ---- Encoding ----

    public static List<byte[]> EncodeSnapshotChunks(IReadOnlyList<VisualsWireEntity> entities, int maxMessageBytes = MaxMessageBytes,
        byte version = FormatVersion)
    {
        var limit = Math.Clamp(maxMessageBytes, HeaderBytes + MaxEntityBytes(version), MaxMessageBytes);
        var chunks = new List<byte[]>(1);
        if (version != FormatVersionV4) entities = DowngradeSnapshot(entities, version);
        if (entities.Count == 0)
        {
            chunks.Add(version == FormatVersion ? EmptyResetSnapshot : [version, SnapshotFlagReset, 0, 0]);
            return chunks;
        }

        var index = 0;
        var first = true;
        while (index < entities.Count)
        {
            var start = index;
            var bytes = HeaderBytes;
            var count = 0;
            while (index < entities.Count && count < MaxEntitiesPerMessage)
            {
                var e = entities[index];
                var entitySize = EntityHeaderBytes(version);
                for (var i = 0; i < e.Slots.Length; i++)
                    entitySize += SlotPayloadBytes(e.Slots[i].Mode, e.Slots[i].SyncFlags);
                if (count > 0 && bytes + entitySize > limit) break;
                bytes += entitySize;
                count++;
                index++;
            }

            var buf = new byte[bytes];
            buf[0] = version;
            buf[1] = first ? SnapshotFlagReset : (byte)0;
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(2, 2), (ushort)count);
            var at = HeaderBytes;
            for (var i = start; i < start + count; i++)
            {
                var e = entities[i];
                BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(at, 4), e.EntityId);
                at += 4;
                if (version == FormatVersionV4)
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(at, 4), e.SlotMask);
                    at += 4;
                }
                else if (version == FormatVersionV3)
                {
                    BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(at, 2), (ushort)e.SlotMask);
                    at += 2;
                }
                else
                {
                    buf[at++] = (byte)e.SlotMask;
                }
                for (var s = 0; s < e.Slots.Length; s++)
                {
                    var slot = e.Slots[s];
                    buf[at++] = slot.Mode;
                    buf[at++] = slot.SyncFlags;
                    at = WriteEntryTail(buf, at, slot.Mode, slot.SyncFlags, slot.ItemId, slot.DyeItemId, slot.Colors);
                }
            }
            chunks.Add(buf);
            first = false;
        }
        return chunks;
    }

    /// <summary>The snapshot a format 1, 2 or 3 reader gets: slots past <see cref="SlotLimit"/> left out; for format 1 also
    /// KEEP slots, and colours dropped (an entity left with no slot is left out).</summary>
    private static IReadOnlyList<VisualsWireEntity> DowngradeSnapshot(IReadOnlyList<VisualsWireEntity> entities, byte version)
    {
        List<VisualsWireEntity>? result = null;
        var v1 = version == FormatVersion;
        var slotLimit = SlotLimit(version);
        for (var i = 0; i < entities.Count; i++)
        {
            var e = entities[i];
            var needs = false;
            foreach (var slot in e.Slots)
            {
                needs |= slot.Slot >= slotLimit;
                if (v1) needs |= slot.Mode == VisualsNative.ModeKeep || (slot.SyncFlags & ~VisualsNative.SyncFlagsMask) != 0;
            }
            if (!needs)
            {
                result?.Add(e);
                continue;
            }
            if (result is null)
            {
                result = new List<VisualsWireEntity>(entities.Count);
                for (var j = 0; j < i; j++) result.Add(entities[j]);
            }
            var kept = new List<VisualsWireSlot>(e.Slots.Length);
            uint mask = 0;
            foreach (var slot in e.Slots)
            {
                if (slot.Slot >= slotLimit) continue;
                if (v1 && slot.Mode == VisualsNative.ModeKeep) continue;
                kept.Add(v1 ? slot with { SyncFlags = (byte)(slot.SyncFlags & VisualsNative.SyncFlagsMask), Colors = default } : slot);
                mask |= 1u << slot.Slot;
            }
            if (mask != 0) result.Add(new VisualsWireEntity(e.EntityId, mask, kept.ToArray()));
        }
        return result ?? entities;
    }

    public static List<byte[]> EncodeDeltaChunks(IReadOnlyList<VisualsWireChange> changes, int maxMessageBytes = MaxMessageBytes,
        byte version = FormatVersion)
    {
        var limit = Math.Clamp(maxMessageBytes, HeaderBytes + MaxChangeBytes, MaxMessageBytes);
        var chunks = new List<byte[]>(1);
        if (version != FormatVersionV4) changes = FilterChangesForVersion(changes, version);
        if (changes.Count == 0) return chunks;

        var index = 0;
        while (index < changes.Count)
        {
            var start = index;
            var bytes = HeaderBytes;
            var count = 0;
            while (index < changes.Count && count < MaxChangesPerDelta)
            {
                var c = changes[index];
                var (mode, flags) = version == FormatVersion ? Downgrade(c.Mode, c.SyncFlags) : (c.Mode, c.SyncFlags);
                var size = ChangePayloadBytes(mode, flags);
                if (count > 0 && bytes + size > limit) break;
                bytes += size;
                count++;
                index++;
            }

            var buf = new byte[bytes];
            buf[0] = version;
            buf[1] = 0;
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(2, 2), (ushort)count);
            var at = HeaderBytes;
            for (var i = start; i < start + count; i++)
            {
                var c = changes[i];
                var (mode, flags) = version == FormatVersion ? Downgrade(c.Mode, c.SyncFlags) : (c.Mode, c.SyncFlags);
                BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(at, 4), c.EntityId);
                at += 4;
                buf[at++] = c.Slot;
                buf[at++] = mode;
                buf[at++] = flags;
                at = WriteEntryTail(buf, at, mode, flags, c.ItemId, c.DyeItemId, c.Colors);
            }
            chunks.Add(buf);
        }
        return chunks;
    }

    /// <summary>The changes a format 1, 2 or 3 reader gets: slots past <see cref="SlotLimit"/> left out.</summary>
    private static IReadOnlyList<VisualsWireChange> FilterChangesForVersion(IReadOnlyList<VisualsWireChange> changes, byte version)
    {
        var slotLimit = SlotLimit(version);
        List<VisualsWireChange>? result = null;
        for (var i = 0; i < changes.Count; i++)
        {
            if (changes[i].Slot < slotLimit)
            {
                result?.Add(changes[i]);
                continue;
            }
            if (result is null)
            {
                result = new List<VisualsWireChange>(changes.Count);
                for (var j = 0; j < i; j++) result.Add(changes[j]);
            }
        }
        return result ?? changes;
    }

    public static List<byte[]> EncodeClearEntityChunks(ReadOnlySpan<uint> entityIds, int maxMessageBytes = MaxMessageBytes,
        byte version = FormatVersion)
    {
        var limit = Math.Clamp(maxMessageBytes, HeaderBytes + 4, MaxMessageBytes);
        var maxPerChunk = Math.Min(MaxEntitiesPerMessage, (limit - HeaderBytes) / 4);
        var chunks = new List<byte[]>(1);
        if (entityIds.IsEmpty) return chunks;

        var index = 0;
        while (index < entityIds.Length)
        {
            var count = Math.Min(maxPerChunk, entityIds.Length - index);
            var buf = new byte[HeaderBytes + count * 4];
            buf[0] = version;
            buf[1] = 0;
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(2, 2), (ushort)count);
            var at = HeaderBytes;
            for (var i = 0; i < count; i++)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(at, 4), entityIds[index + i]);
                at += 4;
            }
            chunks.Add(buf);
            index += count;
        }
        return chunks;
    }

    // ---- Hardened Decoding (atomic validation before allocation / apply) ----

    public static bool TryDecodeSnapshot(ReadOnlySpan<byte> body, int maxMessageBytes, out bool reset,
        out List<VisualsNative.OverrideEntry>? entries) =>
        TryDecodeSnapshot(body, maxMessageBytes, out reset, out entries, out _);

    /// <summary>Decodes a format 1, 2, 3 or 4 snapshot. <paramref name="colors"/> is null when no entry has colours, else
    /// parallel to <paramref name="entries"/>.</summary>
    public static bool TryDecodeSnapshot(ReadOnlySpan<byte> body, int maxMessageBytes, out bool reset,
        out List<VisualsNative.OverrideEntry>? entries, out List<VisualsNative.ColorsData>? colors)
    {
        reset = false;
        entries = null;
        colors = null;
        var limit = Math.Min(maxMessageBytes, MaxMessageBytes);
        if (body.Length < HeaderBytes || body.Length > Padded(limit)) return false;
        var version = body[0];
        if (!KnownVersion(version)) return false;
        var flags = body[1];
        if ((flags & ~SnapshotFlagReset) != 0) return false;
        var entityCount = BinaryPrimitives.ReadUInt16LittleEndian(body.Slice(2, 2));
        if (entityCount > MaxEntitiesPerMessage) return false;

        reset = (flags & SnapshotFlagReset) != 0;
        if (entityCount == 0)
            return reset && EndsAt(body, HeaderBytes);

        // Pass 1: validate every byte and count total slot entries without allocating on bad frames.
        var at = HeaderBytes;
        var totalSlots = 0;
        var anyColors = false;
        var slotLimit = SlotLimit(version);
        for (var e = 0; e < entityCount; e++)
        {
            if (body.Length - at < EntityHeaderBytes(version)) return false;
            var entityId = BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(at, 4));
            at += 4;
            var mask = ReadMask(body, ref at, version);
            if (entityId == 0 || mask == 0 || mask >> slotLimit != 0) return false;

            for (var slot = 0; slot < slotLimit; slot++)
            {
                if ((mask & (1u << slot)) == 0) continue;
                if (body.Length - at < 2) return false;
                var mode = body[at++];
                var sFlags = body[at++];
                if (mode is not ((byte)VisualsNative.ModeItem or (byte)VisualsNative.ModeHide or (byte)VisualsNative.ModeKeep)) return false;
                if (!ValidSyncFlags(mode, sFlags, version)) return false;
                if (!ValidSlotForMode(slot, mode, sFlags)) return false;
                if (!SkipEntryTail(body, ref at, mode, sFlags)) return false;
                anyColors |= (sFlags & VisualsNative.FlagColors) != 0;
                totalSlots++;
            }
        }
        if (!EndsAt(body, at)) return false;

        // Pass 2: materialize validated entries (check duplicate entity ids in the same frame).
        var seen = new HashSet<uint>(entityCount);
        var list = new List<VisualsNative.OverrideEntry>(totalSlots);
        var colorList = anyColors ? new List<VisualsNative.ColorsData>(totalSlots) : null;
        at = HeaderBytes;
        for (var e = 0; e < entityCount; e++)
        {
            var entityId = BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(at, 4));
            at += 4;
            if (!seen.Add(entityId)) return false;
            var mask = ReadMask(body, ref at, version);
            for (var slot = 0; slot < slotLimit; slot++)
            {
                if ((mask & (1u << slot)) == 0) continue;
                var mode = body[at++];
                var sFlags = body[at++];
                ReadEntryTail(body, ref at, mode, sFlags, out var itemId, out var dyeId, out var c);
                list.Add(Entry(entityId, (uint)slot, mode, sFlags, itemId, dyeId));
                colorList?.Add(c);
            }
        }

        entries = list;
        colors = colorList;
        return true;
    }

    private static uint ReadMask(ReadOnlySpan<byte> body, ref int at, byte version)
    {
        if (version == FormatVersionV4)
        {
            var mask = BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(at, 4));
            at += 4;
            return mask;
        }
        if (version == FormatVersionV3)
        {
            var mask = BinaryPrimitives.ReadUInt16LittleEndian(body.Slice(at, 2));
            at += 2;
            return mask;
        }
        return body[at++];
    }

    public static bool TryDecodeDelta(ReadOnlySpan<byte> body, int maxMessageBytes, out List<VisualsNative.OverrideEntry>? entries) =>
        TryDecodeDelta(body, maxMessageBytes, out entries, out _);

    /// <summary>Decodes a format 1, 2, 3 or 4 delta. <paramref name="colors"/> is null when no entry has colours, else
    /// parallel to <paramref name="entries"/>.</summary>
    public static bool TryDecodeDelta(ReadOnlySpan<byte> body, int maxMessageBytes, out List<VisualsNative.OverrideEntry>? entries,
        out List<VisualsNative.ColorsData>? colors)
    {
        entries = null;
        colors = null;
        var limit = Math.Min(maxMessageBytes, MaxMessageBytes);
        if (body.Length < HeaderBytes || body.Length > Padded(limit)) return false;
        var version = body[0];
        if (!KnownVersion(version) || body[1] != 0) return false;
        var count = BinaryPrimitives.ReadUInt16LittleEndian(body.Slice(2, 2));
        if (count == 0 || count > MaxChangesPerDelta) return false;
        var maxMode = version >= FormatVersionV2 ? VisualsNative.ModeKeep : VisualsNative.ModeHide;
        var slotLimit = SlotLimit(version);

        // Pass 1: validate every record before allocating.
        var at = HeaderBytes;
        var anyColors = false;
        for (var i = 0; i < count; i++)
        {
            if (body.Length - at < 7) return false;
            var entityId = BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(at, 4));
            at += 4;
            var slot = body[at++];
            var mode = body[at++];
            var sFlags = body[at++];
            if (entityId == 0 || slot >= slotLimit || mode > maxMode) return false;
            if (!ValidSyncFlags(mode, sFlags, version)) return false;
            if (!ValidSlotForMode(slot, mode, sFlags)) return false;
            if (!SkipEntryTail(body, ref at, mode, sFlags)) return false;
            anyColors |= (sFlags & VisualsNative.FlagColors) != 0;
        }
        if (!EndsAt(body, at)) return false;

        // Pass 2: materialize.
        var list = new List<VisualsNative.OverrideEntry>(count);
        var colorList = anyColors ? new List<VisualsNative.ColorsData>(count) : null;
        at = HeaderBytes;
        for (var i = 0; i < count; i++)
        {
            var entityId = BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(at, 4));
            at += 4;
            var slot = body[at++];
            var mode = body[at++];
            var sFlags = body[at++];
            ReadEntryTail(body, ref at, mode, sFlags, out var itemId, out var dyeId, out var c);
            list.Add(Entry(entityId, slot, mode, sFlags, itemId, dyeId));
            colorList?.Add(c);
        }
        entries = list;
        colors = colorList;
        return true;
    }

    /// <summary>kiln.visuals' own rules per slot: KEEP and colours not on the glider; skin, eyebrows and eyes a colour only
    /// (KEEP with COLORS and nothing else); hair and beard no dye or animation-set flags; body parts no KEEP, dyes, colours or
    /// animation-set flags.</summary>
    private static bool ValidSlotForMode(int slot, byte mode, byte flags)
    {
        if (slot == (int)VisualSlot.Glider)
            return mode != VisualsNative.ModeKeep && (flags & VisualsNative.FlagColors) == 0;
        if (VisualsNative.IsBodyColorSlot((uint)slot))
            return mode == VisualsNative.ModeNone || (mode == VisualsNative.ModeKeep && flags == VisualsNative.FlagColors);
        if (VisualsNative.IsBodyStyleSlot((uint)slot))
            return (flags & (VisualsNative.FlagOverrideDye | VisualsNative.FlagClearDye | VisualsNative.FlagPreserveAnimSets)) == 0;
        if (VisualsNative.IsBodyPartSlot((uint)slot))
            return mode != VisualsNative.ModeKeep &&
                   (flags & (VisualsNative.FlagOverrideDye | VisualsNative.FlagClearDye | VisualsNative.FlagPreserveAnimSets | VisualsNative.FlagColors)) == 0;
        return true;
    }

    private static unsafe VisualsNative.OverrideEntry Entry(uint entityId, uint slot, byte mode, byte flags, uint itemId, uint dyeId) =>
        new()
        {
            Size = (uint)sizeof(VisualsNative.OverrideEntry),
            EntityId = entityId,
            Slot = slot,
            Mode = mode,
            ItemId = itemId,
            DyeItemId = dyeId,
            Flags = flags,
            Priority = 0,
        };

    public static bool TryDecodeClearEntity(ReadOnlySpan<byte> body, int maxMessageBytes, out uint[]? entityIds)
    {
        entityIds = null;
        var limit = Math.Min(maxMessageBytes, MaxMessageBytes);
        if (body.Length < HeaderBytes || body.Length > Padded(limit)) return false;
        if (!KnownVersion(body[0]) || body[1] != 0) return false;
        var count = BinaryPrimitives.ReadUInt16LittleEndian(body.Slice(2, 2));
        if (count == 0 || count > MaxEntitiesPerMessage) return false;

        var end = HeaderBytes + count * 4;
        if (!EndsAt(body, end)) return false;

        for (var i = 0; i < count; i++)
        {
            if (BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(HeaderBytes + i * 4, 4)) == 0)
                return false;
        }

        var ids = new uint[count];
        for (var i = 0; i < count; i++)
            ids[i] = BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(HeaderBytes + i * 4, 4));
        entityIds = ids;
        return true;
    }
}
