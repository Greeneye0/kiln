// SPDX-License-Identifier: MIT
// kiln:visuals_colors v1 (0.2.0-dev.33.28): what one creature shows, server to client only. Registered with
// required: false, so a game without Kiln and an older Kiln never hear of it. A joining player gets every coloured
// creature (the first piece clears what it had); after that only the ones that change.
using static System.Buffers.Binary.BinaryPrimitives;

namespace Kiln;

/// <summary>What one entity is to show. <see cref="FadeMs"/>: how long the way there takes. <see cref="BeatMs"/> 0:
/// steady; else <see cref="BeatAgeMs"/> is how far into its beat the server was when it wrote this.</summary>
internal readonly record struct ModelColorsRecord(uint EntityId, uint Glow, uint Tint, ushort FadeMs, ushort BeatMs,
    ushort BeatAgeMs, byte BeatLow, bool IsClear)
{
    internal static ModelColorsRecord Clear(uint entity, ushort fadeMs) => new(entity, 0, 0, fadeMs, 0, 0, 0, true);

    /// <summary>The same picture: the way there and the place in the beat do not count.</summary>
    internal bool SameLook(in ModelColorsRecord o) =>
        IsClear == o.IsClear && Glow == o.Glow && Tint == o.Tint && BeatMs == o.BeatMs && BeatLow == o.BeatLow;
}

internal static class ModelColorsWire
{
    internal const string ChannelName = "kiln:visuals_colors";
    internal const string ChannelVersion = "1";
    internal const byte FormatVersion = 1;
    internal const ushort MsgSnapshot = 1;
    internal const ushort MsgDelta = 2;
    internal const byte FlagReset = 1;
    private const byte RecordClear = 1;

    private const int HeaderBytes = 6;   // version:u8, flags:u8, count:u16, reserved:u16
    // kiln-game-value: not a game value: kiln:visuals_colors v1 record (entity:u32, glow:3, flags:u8, tint:3, low:u8, fade:u16, beat:u16, age:u16)
    private const int RecordBytes = 18;

    internal static List<byte[]> Encode(IReadOnlyList<ModelColorsRecord> records, bool reset, int maxMessageBytes)
    {
        // room for kiln.net's zero padding to 4 bytes on the game's transport, as the other visuals channels
        var limit = Math.Min(maxMessageBytes, VisualsWire.MaxMessageBytes);
        var perChunk = ((limit & ~3) - HeaderBytes) / RecordBytes;
        if (perChunk < 1) throw new ArgumentOutOfRangeException(nameof(maxMessageBytes));
        var chunks = new List<byte[]>();
        var offset = 0;
        do
        {
            var count = Math.Min(records.Count - offset, perChunk);
            var buf = new byte[HeaderBytes + count * RecordBytes];
            buf[0] = FormatVersion;
            buf[1] = reset && offset == 0 ? FlagReset : (byte)0;
            WriteUInt16LittleEndian(buf.AsSpan(2), (ushort)count);
            for (var i = 0; i < count; i++)
            {
                var r = records[offset + i];
                var at = buf.AsSpan(HeaderBytes + i * RecordBytes, RecordBytes);
                WriteUInt32LittleEndian(at, r.EntityId);
                at[4] = (byte)r.Glow;
                at[5] = (byte)(r.Glow >> 8);
                at[6] = (byte)(r.Glow >> 16);
                at[7] = r.IsClear ? RecordClear : (byte)0;
                at[8] = (byte)r.Tint;
                at[9] = (byte)(r.Tint >> 8);
                at[10] = (byte)(r.Tint >> 16);
                at[11] = r.BeatLow;
                WriteUInt16LittleEndian(at[12..], r.FadeMs);
                WriteUInt16LittleEndian(at[14..], r.BeatMs);
                WriteUInt16LittleEndian(at[16..], r.BeatAgeMs);
            }
            chunks.Add(buf);
            offset += count;
        } while (offset < records.Count);
        return chunks;
    }

    /// <summary>False for a message that is not exactly a v1 message (a trailing 0 to 3 zero bytes are the
    /// transport's).</summary>
    internal static bool TryDecode(ReadOnlySpan<byte> body, out bool reset, out ModelColorsRecord[] records)
    {
        reset = false;
        records = [];
        if (body.Length < HeaderBytes || body[0] != FormatVersion || (body[1] & ~FlagReset) != 0) return false;
        var count = ReadUInt16LittleEndian(body[2..]);
        var length = HeaderBytes + count * RecordBytes;
        if (body.Length < length || body.Length - length > 3 || body[length..].ContainsAnyExcept((byte)0)) return false;
        reset = (body[1] & FlagReset) != 0;
        var list = new ModelColorsRecord[count];
        for (var i = 0; i < count; i++)
        {
            var at = body.Slice(HeaderBytes + i * RecordBytes, RecordBytes);
            var entity = ReadUInt32LittleEndian(at);
            var flags = at[7];
            var beat = ReadUInt16LittleEndian(at[14..]);
            var age = ReadUInt16LittleEndian(at[16..]);
            if (entity == 0 || (flags & ~RecordClear) != 0 || (beat != 0 && age >= beat)) return false;
            list[i] = new ModelColorsRecord(entity,
                at[4] | (uint)at[5] << 8 | (uint)at[6] << 16,
                at[8] | (uint)at[9] << 8 | (uint)at[10] << 16,
                ReadUInt16LittleEndian(at[12..]), beat, age, at[11], flags == RecordClear);
        }
        records = list;
        return true;
    }
}
