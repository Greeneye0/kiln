// SPDX-License-Identifier: MIT
// Optional, strictly server-to-client snapshots. No display names, pointers,
// padded ABI structs or timestamps from a different machine cross the wire.
using static System.Buffers.Binary.BinaryPrimitives;
using Row = Kiln.VisualsNative.AttachmentHide;
using Identity = Kiln.VisualsNative.AttachmentData;

namespace Kiln;

internal static unsafe class AttachmentWire
{
    internal const string Channel = "kiln:attachments";
    internal const ushort Snapshot = 1;
    internal const uint LifetimeMs = 2000;
    private const int Header = 20;
    // kiln-game-value: not a game value: kiln:attachments v1 packs six identity fields, the session, two GUIDs and remaining lifetime.
    private const int Stride = 6 * sizeof(uint) + sizeof(ulong) + 2 * 16 + sizeof(uint);
    // At most one row for each entity. The exact client engine profiles
    // bound entityManagerTable populations to 1,048,576.
    private const int MaximumEntities = 1 << 20;

    internal static bool ValidIdentity(Identity a) =>
        a.Size >= sizeof(Identity) && a.Reserved == 0 && a.Session != 0 &&
        a.Parent > 1023 && a.Child > 1023 && a.Parent != a.Child &&
        a.Incarnation != 0 && a.ParentIncarnation != 0 && a.Slot <= byte.MaxValue &&
        (a.Flags & ~VisualsNative.AttachServerSlot) is VisualsNative.AttachRigid or VisualsNative.AttachDynamic &&
        new Guid(new ReadOnlySpan<byte>(a.TemplateGuid, 16)) != Guid.Empty &&
        new Guid(new ReadOnlySpan<byte>(a.ModelGuid, 16)) != Guid.Empty;

    internal static List<byte[]> Encode(ulong revision, Row[] rows, int limit)
    {
        ArgumentOutOfRangeException.ThrowIfZero(revision);
        var perChunk = (Math.Min(limit, VisualsWire.MaxMessageBytes) - Header) / Stride;
        if (perChunk < 1) throw new ArgumentOutOfRangeException(nameof(limit));
        List<byte[]> chunks = [];
        var offset = 0;
        do
        {
            int count = Math.Min(rows.Length - offset, perChunk);
            var bytes = new byte[Header + count * Stride];
            bytes[0] = 1;
            WriteUInt16LittleEndian(bytes.AsSpan(2), (ushort)count);
            WriteUInt64LittleEndian(bytes.AsSpan(4), revision);
            WriteUInt32LittleEndian(bytes.AsSpan(12), (uint)rows.Length);
            WriteUInt32LittleEndian(bytes.AsSpan(16), (uint)offset);
            for (var i = 0; i < count; i++)
            {
                var r = rows[offset + i];
                var a = r.Attachment;
                var b = bytes.AsSpan(Header + i * Stride, Stride);
                WriteUInt32LittleEndian(b, a.Child);
                WriteUInt32LittleEndian(b[4..], a.Incarnation);
                WriteUInt32LittleEndian(b[8..], a.Parent);
                WriteUInt32LittleEndian(b[12..], a.ParentIncarnation);
                WriteUInt32LittleEndian(b[16..], a.Slot);
                WriteUInt32LittleEndian(b[20..], a.Flags);
                WriteUInt64LittleEndian(b[24..], a.Session);
                new ReadOnlySpan<byte>(a.TemplateGuid, 16).CopyTo(b[32..]);
                new ReadOnlySpan<byte>(a.ModelGuid, 16).CopyTo(b[48..]);
                WriteUInt32LittleEndian(b[64..], r.RemainingMs);
            }
            chunks.Add(bytes);
            offset += count;
        } while (offset < rows.Length);
        return chunks;
    }

    // Only an ordered, complete revision can replace a display set. An
    // incomplete update does not extend the previous revision's deadline.
    internal sealed class Receiver
    {
        private ulong _revision;
        private uint _total;
        private long _began;
        private List<Row>? _pending;

        internal bool Accept(ReadOnlySpan<byte> bytes, long now, out Row[]? completed)
        {
            completed = null;
            if (bytes.Length is < Header or > VisualsWire.MaxMessageBytes || bytes[0] != 1 || bytes[1] != 0) return false;
            var count = ReadUInt16LittleEndian(bytes[2..]);
            var revision = ReadUInt64LittleEndian(bytes[4..]);
            var total = ReadUInt32LittleEndian(bytes[12..]);
            var offset = ReadUInt32LittleEndian(bytes[16..]);
            if (revision == 0 || revision < _revision || total > MaximumEntities || offset > total ||
                count > total - offset || (count == 0 && total != 0) || bytes.Length != Header + count * Stride) return false;
            if (revision > _revision)
            {
                if (offset != 0) return false;
                _revision = revision;
                _began = now;
                _total = total;
                _pending = []; // allocate as real rows arrive, never from the announced total
            }
            var pending = _pending;
            if (pending == null || total != _total || offset != pending.Count) return false;
            var elapsed = now - _began;
            if (elapsed is < 0 or >= LifetimeMs)
            {
                _pending = null;
                return false;
            }
            for (var i = 0; i < count; i++)
            {
                var b = bytes.Slice(Header + i * Stride, Stride);
                var a = new Identity
                {
                    Size = (uint)sizeof(Identity),
                    Child = ReadUInt32LittleEndian(b),
                    Incarnation = ReadUInt32LittleEndian(b[4..]),
                    Parent = ReadUInt32LittleEndian(b[8..]),
                    ParentIncarnation = ReadUInt32LittleEndian(b[12..]),
                    Slot = ReadUInt32LittleEndian(b[16..]),
                    Flags = ReadUInt32LittleEndian(b[20..]),
                    Session = ReadUInt64LittleEndian(b[24..]),
                };
                b.Slice(32, 16).CopyTo(new Span<byte>(a.TemplateGuid, 16));
                b.Slice(48, 16).CopyTo(new Span<byte>(a.ModelGuid, 16));
                uint remaining = ReadUInt32LittleEndian(b[64..]);
                if (!ValidIdentity(a) || remaining is 0 or > LifetimeMs ||
                    (pending.Count != 0 && (a.Child <= pending[^1].Attachment.Child || a.Session != pending[0].Attachment.Session)))
                {
                    _pending = null;
                    return false;
                }
                pending.Add(new Row { Attachment = a, RemainingMs = remaining });
            }
            if (pending.Count == total)
            {
                _pending = null;
                pending.RemoveAll(r => r.RemainingMs <= elapsed);
                completed = pending.ToArray();
                foreach (ref var r in completed.AsSpan()) r.RemainingMs -= (uint)elapsed;
            }
            return true;
        }
    }
}
