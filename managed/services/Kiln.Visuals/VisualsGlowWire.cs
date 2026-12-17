// SPDX-License-Identifier: MIT
// Internal kiln:visuals_glow v1 wire codec (0.2.0-dev.33.10, kiln#325): strictly server-to-client replication of
// per-entity held-weapon mesh glows. Registered with required: false so vanilla clients and older Kiln clients ignore
// it safely.
using static System.Buffers.Binary.BinaryPrimitives;

namespace Kiln;

internal readonly record struct GlowWireRecord(uint EntityId, uint Rgb, float Intensity, float PulseSpeed, float PulseMinFactor)
{
    public bool IsClear => Intensity == 0f;

    public WeaponGlow ToGlow() => new(
        new Color((byte)(Rgb >> 16), (byte)(Rgb >> 8), (byte)Rgb),
        Intensity,
        PulseSpeed,
        PulseMinFactor,
        ClearOnUnequip: false,
        Priority: 0);

    public static GlowWireRecord FromGlow(uint entityId, in WeaponGlow glow) =>
        new(entityId, glow.Rgb24, glow.Intensity, glow.PulseSpeed, glow.PulseSpeed > 0f ? glow.PulseMinFactor : 1f);

    public static GlowWireRecord Clear(uint entityId) => new(entityId, 0u, 0f, 0f, 0f);
}

internal static class VisualsGlowWire
{
    internal const string ChannelName = "kiln:visuals_glow";
    internal const string ChannelVersion = "1";
    internal const byte FormatVersion = 1;
    internal const ushort MsgSnapshot = 1;
    internal const ushort MsgDelta = 2;

    internal const byte FlagReset = 1;

    private const int HeaderBytes = 6;   // version:u8, flags/reserved:u8, count:u16 LE, reserved:u16 LE
    // kiln-game-value: not a game value: kiln:visuals_glow v1 record size (entity:u32, rgb:u32, intensity:f32, pulseSpeed:f32, pulseMin:f32)
    private const int RecordBytes = 20;

    internal static List<byte[]> EncodeSnapshotChunks(IReadOnlyList<GlowWireRecord> records, int maxMessageBytes)
    {
        var limit = Math.Min(maxMessageBytes, VisualsWire.MaxMessageBytes);
        // Reserve room for kiln.net's 4-byte zero padding on the real game transport (native/services/net/session_io.cpp).
        var perChunk = ((limit & ~3) - HeaderBytes) / RecordBytes;
        if (perChunk < 1) throw new ArgumentOutOfRangeException(nameof(maxMessageBytes));

        var chunks = new List<byte[]>();
        if (records.Count == 0)
        {
            var empty = new byte[HeaderBytes];
            empty[0] = FormatVersion;
            empty[1] = FlagReset;
            chunks.Add(empty);
            return chunks;
        }

        var offset = 0;
        var first = true;
        while (offset < records.Count)
        {
            var count = Math.Min(records.Count - offset, perChunk);
            var buf = new byte[HeaderBytes + count * RecordBytes];
            buf[0] = FormatVersion;
            buf[1] = first ? FlagReset : (byte)0;
            WriteUInt16LittleEndian(buf.AsSpan(2), (ushort)count);
            WriteUInt16LittleEndian(buf.AsSpan(4), 0);
            for (var i = 0; i < count; i++)
                WriteRecord(buf.AsSpan(HeaderBytes + i * RecordBytes, RecordBytes), records[offset + i]);
            chunks.Add(buf);
            offset += count;
            first = false;
        }
        return chunks;
    }

    internal static List<byte[]> EncodeDeltaChunks(IReadOnlyList<GlowWireRecord> changes, int maxMessageBytes)
    {
        var limit = Math.Min(maxMessageBytes, VisualsWire.MaxMessageBytes);
        // Reserve room for kiln.net's 4-byte zero padding on the real game transport (native/services/net/session_io.cpp).
        var perChunk = ((limit & ~3) - HeaderBytes) / RecordBytes;
        if (perChunk < 1) throw new ArgumentOutOfRangeException(nameof(maxMessageBytes));

        var chunks = new List<byte[]>();
        var offset = 0;
        while (offset < changes.Count)
        {
            var count = Math.Min(changes.Count - offset, perChunk);
            var buf = new byte[HeaderBytes + count * RecordBytes];
            buf[0] = FormatVersion;
            buf[1] = 0;
            WriteUInt16LittleEndian(buf.AsSpan(2), (ushort)count);
            WriteUInt16LittleEndian(buf.AsSpan(4), 0);
            for (var i = 0; i < count; i++)
                WriteRecord(buf.AsSpan(HeaderBytes + i * RecordBytes, RecordBytes), changes[offset + i]);
            chunks.Add(buf);
            offset += count;
        }
        return chunks;
    }

    internal static bool TryDecodeSnapshot(ReadOnlySpan<byte> body, int maxMessageBytes, out bool reset,
        out List<GlowWireRecord>? records)
    {
        reset = false;
        records = null;
        if (body.Length < HeaderBytes || body.Length > Math.Min(maxMessageBytes, VisualsWire.MaxMessageBytes))
            return false;
        if (body[0] != FormatVersion) return false;
        var flags = body[1];
        if ((flags & ~FlagReset) != 0) return false;
        var count = ReadUInt16LittleEndian(body[2..]);
        if (ReadUInt16LittleEndian(body[4..]) != 0) return false;
        if (!VisualsWire.EndsAt(body, HeaderBytes + count * RecordBytes)) return false;

        reset = (flags & FlagReset) != 0;
        var list = new List<GlowWireRecord>(count);
        for (var i = 0; i < count; i++)
        {
            if (!TryReadRecord(body.Slice(HeaderBytes + i * RecordBytes, RecordBytes), allowClear: false, out var rec))
                return false;
            list.Add(rec);
        }
        records = list;
        return true;
    }

    internal static bool TryDecodeDelta(ReadOnlySpan<byte> body, int maxMessageBytes, out List<GlowWireRecord>? changes)
    {
        changes = null;
        if (body.Length < HeaderBytes || body.Length > Math.Min(maxMessageBytes, VisualsWire.MaxMessageBytes))
            return false;
        if (body[0] != FormatVersion || body[1] != 0) return false;
        var count = ReadUInt16LittleEndian(body[2..]);
        if (ReadUInt16LittleEndian(body[4..]) != 0) return false;
        if (!VisualsWire.EndsAt(body, HeaderBytes + count * RecordBytes)) return false;

        var list = new List<GlowWireRecord>(count);
        for (var i = 0; i < count; i++)
        {
            if (!TryReadRecord(body.Slice(HeaderBytes + i * RecordBytes, RecordBytes), allowClear: true, out var rec))
                return false;
            list.Add(rec);
        }
        changes = list;
        return true;
    }

    private static void WriteRecord(Span<byte> dst, in GlowWireRecord rec)
    {
        WriteUInt32LittleEndian(dst, rec.EntityId);
        WriteUInt32LittleEndian(dst[4..], rec.Rgb & 0x00FFFFFFu);
        WriteSingleLittleEndian(dst[8..], rec.Intensity);
        WriteSingleLittleEndian(dst[12..], rec.PulseSpeed);
        WriteSingleLittleEndian(dst[16..], rec.PulseMinFactor);
    }

    private static bool TryReadRecord(ReadOnlySpan<byte> src, bool allowClear, out GlowWireRecord rec)
    {
        rec = default;
        var entityId = ReadUInt32LittleEndian(src);
        var rgb = ReadUInt32LittleEndian(src[4..]);
        var intensity = ReadSingleLittleEndian(src[8..]);
        var pulseSpeed = ReadSingleLittleEndian(src[12..]);
        var pulseMin = ReadSingleLittleEndian(src[16..]);
        if (entityId == 0 || (rgb & 0xFF000000u) != 0) return false;
        if (!float.IsFinite(intensity) || !float.IsFinite(pulseSpeed) || !float.IsFinite(pulseMin)) return false;
        if (intensity == 0f)
        {
            if (!allowClear || rgb != 0u || pulseSpeed != 0f || pulseMin != 0f) return false;
            rec = GlowWireRecord.Clear(entityId);
            return true;
        }
        if (intensity < 0f || pulseSpeed < 0f || pulseMin < 0f || pulseMin > 1f) return false;
        rec = new GlowWireRecord(entityId, rgb, intensity, pulseSpeed, pulseMin);
        return true;
    }
}
