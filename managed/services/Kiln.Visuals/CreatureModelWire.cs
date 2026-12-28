// SPDX-License-Identifier: MIT
// kiln:models (since 0.2.0-dev.33.28): the model each changed creature is drawn with, and its variant id, server -> Kiln
// clients. Frames (little-endian): u8 format (1), u8 flags, u16 count, then the rows.
//   1 Snapshot: rows. Flags bit 0 (Reset): the first frame of a snapshot; the client's list becomes exactly the rows.
//   2 Set: rows (each replaces that entity's row).
//   3 Clear: entity u32 each (back to the own model, no variant).
// A row: entity u32, template GUID, model GUID (all zero: its own, the row carries a variant only), variant length u8,
// then that many bytes of UTF-8. Every decode checks everything before it returns; a bad frame changes nothing.
using System.Buffers.Binary;
using System.Text;

namespace Kiln;

/// <summary>One changed creature: what the server says it is drawn with.</summary>
internal readonly record struct CreatureModelRow(uint Entity, Guid Template, Guid Model, string? Variant);

internal static class CreatureModelWire
{
    public const string Channel = "kiln:models";
    public const string ChannelVersion = "1";
    public const byte Format = 1;
    public const ushort MsgSnapshot = 1, MsgSet = 2, MsgClear = 3;
    public const byte FlagReset = 1;
    public const int HeaderBytes = 4;
    internal const int FixedRowBytes = 4 + 16 + 16 + 1;
    public const int MaxVariantBytes = 64;
    public const int MaxRows = 4096;
    public const int MaxMessageBytes = 64 * 1024;

    private static readonly UTF8Encoding Utf8 = new(false, throwOnInvalidBytes: true);

    /// <summary>A variant id as it is sent: null when there is none or it is longer than a row holds.</summary>
    public static string? Sendable(string? variant) =>
        string.IsNullOrEmpty(variant) || Encoding.UTF8.GetByteCount(variant) > MaxVariantBytes ? null : variant;

    /// <summary>A snapshot in frames: the first has <see cref="FlagReset"/> (an empty snapshot is one empty reset frame).</summary>
    public static List<byte[]> EncodeSnapshot(IReadOnlyList<CreatureModelRow> rows, int limit)
    {
        var frames = Frames(rows, limit, FlagReset);
        if (frames.Count == 0) frames.Add(Header(new byte[HeaderBytes], FlagReset, 0));
        return frames;
    }

    /// <summary>Set frames for <paramref name="rows"/>.</summary>
    public static List<byte[]> EncodeSet(IReadOnlyList<CreatureModelRow> rows, int limit) => Frames(rows, limit, 0);

    private static List<byte[]> Frames(IReadOnlyList<CreatureModelRow> rows, int limit, byte first)
    {
        var frames = new List<byte[]>();
        var room = Math.Min(limit, MaxMessageBytes);
        for (var at = 0; at < rows.Count;)
        {
            var size = HeaderBytes;
            var n = 0;
            while (at + n < rows.Count)
            {
                var next = FixedRowBytes + Encoding.UTF8.GetByteCount(Sendable(rows[at + n].Variant) ?? "");
                if (n > 0 && size + next > room) break;
                size += next;
                n++;
            }
            var b = Header(new byte[size], frames.Count == 0 ? first : (byte)0, n);
            var o = HeaderBytes;
            for (var i = 0; i < n; i++)
            {
                var r = rows[at + i];
                BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(o), r.Entity);
                r.Template.TryWriteBytes(b.AsSpan(o + 4));
                r.Model.TryWriteBytes(b.AsSpan(o + 20));
                var len = Encoding.UTF8.GetBytes(Sendable(r.Variant) ?? "", b.AsSpan(o + FixedRowBytes));
                b[o + 36] = (byte)len;
                o += FixedRowBytes + len;
            }
            frames.Add(b);
            at += n;
        }
        return frames;
    }

    /// <summary>Clear frames for <paramref name="entities"/>.</summary>
    public static List<byte[]> EncodeClear(IReadOnlyList<uint> entities, int limit)
    {
        var per = Math.Max(1, (Math.Min(limit, MaxMessageBytes) - HeaderBytes) / 4);
        var frames = new List<byte[]>();
        for (var at = 0; at < entities.Count; at += per)
        {
            var n = Math.Min(per, entities.Count - at);
            var b = Header(new byte[HeaderBytes + n * 4], 0, n);
            for (var i = 0; i < n; i++) BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(HeaderBytes + i * 4), entities[at + i]);
            frames.Add(b);
        }
        return frames;
    }

    private static byte[] Header(byte[] b, byte flags, int count)
    {
        b[0] = Format;
        b[1] = flags;
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(2), (ushort)count);
        return b;
    }

    /// <summary>Reads a Snapshot or Set frame. False (and nothing out) when anything is off.</summary>
    public static bool TryDecodeRows(ReadOnlySpan<byte> body, bool snapshot, out bool reset, out CreatureModelRow[] rows)
    {
        reset = false;
        rows = [];
        if (!TryHeader(body, out var flags, out var count) || count > MaxRows) return false;
        if (flags != 0 && !(snapshot && flags == FlagReset)) return false;
        if (count == 0 && flags != FlagReset) return false;
        var list = new CreatureModelRow[count];
        var o = HeaderBytes;
        for (var i = 0; i < count; i++)
        {
            if (body.Length - o < FixedRowBytes) return false;
            var entity = BinaryPrimitives.ReadUInt32LittleEndian(body[o..]);
            var template = new Guid(body.Slice(o + 4, 16));
            var model = new Guid(body.Slice(o + 20, 16));
            int len = body[o + 36];
            o += FixedRowBytes;
            if (entity == 0 || template == Guid.Empty || len > MaxVariantBytes || body.Length - o < len) return false;
            string? variant = null;
            if (len > 0)
            {
                try { variant = Utf8.GetString(body.Slice(o, len)); }
                catch (DecoderFallbackException) { return false; }
            }
            if (model == Guid.Empty && variant is null) return false;
            o += len;
            list[i] = new CreatureModelRow(entity, template, model, variant);
        }
        if (!VisualsWire.EndsAt(body, o)) return false;
        reset = flags == FlagReset;
        rows = list;
        return true;
    }

    /// <summary>Reads a Clear frame.</summary>
    public static bool TryDecodeClear(ReadOnlySpan<byte> body, out uint[] entities)
    {
        entities = [];
        if (!TryHeader(body, out var flags, out var count) || flags != 0 || count == 0) return false;
        if (!VisualsWire.EndsAt(body, HeaderBytes + count * 4)) return false;
        var list = new uint[count];
        for (var i = 0; i < count; i++)
        {
            list[i] = BinaryPrimitives.ReadUInt32LittleEndian(body[(HeaderBytes + i * 4)..]);
            if (list[i] == 0) return false;
        }
        entities = list;
        return true;
    }

    private static bool TryHeader(ReadOnlySpan<byte> body, out byte flags, out int count)
    {
        flags = 0;
        count = 0;
        if (body.Length < HeaderBytes || body.Length > MaxMessageBytes || body[0] != Format) return false;
        flags = body[1];
        count = BinaryPrimitives.ReadUInt16LittleEndian(body[2..]);
        return true;
    }
}
