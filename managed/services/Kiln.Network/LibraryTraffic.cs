// SPDX-License-Identifier: MIT
// The two ends run on their respective service threads. The v1 query never chooses a
// method by name, carries a CLR object or uses the engine's untagged Fragment path.
using System.Buffers.Binary;

namespace Kiln;

internal delegate bool LibraryDecode<T>(ReadOnlySpan<byte> bytes, out T value);
internal delegate bool LibraryExecute<T, R>(T value, out R result);

/// <summary>One direction pair for one completed challenge. Inbound and outbound sequences
/// are independent. Ordered reliable delivery needs at most one partial message per direction.</summary>
internal sealed class LibraryTraffic
{
    internal const int Part = 256, Limit = 16 * Part, QueueLimit = 8;
    private const int Header = 48;
    private readonly Guid _challenge, _activation;
    private readonly ushort _receive, _send;
    private Func<bool>? _current;
    private readonly Queue<byte[]> _waiting = new();
    private uint _nextIn = 1, _nextOut = 1;
    private byte[]? _partial;
    private int _filled;
    private bool _sending;

    internal LibraryTraffic(byte[] grant, bool server, Func<bool> current)
    {
        _challenge = new Guid(grant.AsSpan(16, 16));
        _activation = new Guid(grant.AsSpan(LibraryProtocol.ChallengeBytes, 16));
        _receive = server ? LibraryProtocol.Request : LibraryProtocol.Reply;
        _send = server ? LibraryProtocol.Reply : LibraryProtocol.Request;
        _current = current;
    }

    internal bool Current
    {
        get
        {
            if (_current is null) return false;
            if (_current()) return true;
            Close();
            return false;
        }
    }

    internal void Close()
    {
        _current = null;
        _partial = null;
        _waiting.Clear();
        _filled = 0;
    }

    internal bool Send(ReadOnlySpan<byte> message, Func<ushort, byte[], bool> send)
    {
        if (!Current || _sending || message.Length is 0 or > Limit || _nextOut == 0) return false;
        _sending = true;
        var sequence = _nextOut++;
        try
        {
            var count = (message.Length + Part - 1) / Part;
            for (var index = 0; index < count; ++index)
            {
                if (!Current) return false;
                var chunk = message.Slice(index * Part, Math.Min(Part, message.Length - index * Part));
                var frame = new byte[Header + chunk.Length];
                _challenge.TryWriteBytes(frame);
                _activation.TryWriteBytes(frame.AsSpan(16));
                BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(32), sequence);
                BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(36), (ushort)message.Length);
                BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(38), (ushort)index);
                BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(40), (ushort)count);
                BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(42), (ushort)chunk.Length);
                BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(44), _send);
                BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(46), 1);
                chunk.CopyTo(frame.AsSpan(Header));
                if (send(_send, frame)) continue;
                // We cannot know which prefix arrived. Never reuse the sequence or
                // complete a later frame across that gap. A fresh exchange is required.
                Close();
                return false;
            }
            return Current;
        }
        catch { Close(); throw; }
        finally { _sending = false; }
    }

    internal bool Accept(ushort id, ReadOnlySpan<byte> frame)
    {
        if (!Current || id != _receive || frame.Length < Header || _nextIn == 0 ||
            new Guid(frame[..16]) != _challenge || new Guid(frame.Slice(16, 16)) != _activation ||
            BinaryPrimitives.ReadUInt32LittleEndian(frame[32..]) != _nextIn ||
            BinaryPrimitives.ReadUInt16LittleEndian(frame[44..]) != id ||
            BinaryPrimitives.ReadUInt16LittleEndian(frame[46..]) != 1) return false;
        var total = BinaryPrimitives.ReadUInt16LittleEndian(frame[36..]);
        var index = BinaryPrimitives.ReadUInt16LittleEndian(frame[38..]);
        var count = BinaryPrimitives.ReadUInt16LittleEndian(frame[40..]);
        var size = BinaryPrimitives.ReadUInt16LittleEndian(frame[42..]);
        if (total is 0 or > Limit || count != (total + Part - 1) / Part ||
            index >= count || index * Part != _filled || size != Math.Min(Part, total - _filled) ||
            frame.Length - Header - size is < 0 or > 3 || frame[(Header + size)..].IndexOfAnyExcept((byte)0) >= 0 ||
            _partial is not null && _partial.Length != total) return false;
        _partial ??= new byte[total];
        frame.Slice(Header, size).CopyTo(_partial.AsSpan(_filled));
        _filled += size;
        if (_filled < total) return true;
        var completed = _partial;
        _partial = null;
        _filled = 0;
        ++_nextIn;
        if (_waiting.Count == QueueLimit) return false; // drop without admitting a replay
        _waiting.Enqueue(completed);
        return true;
    }

    internal Delivery? Take() => Current && _waiting.TryDequeue(out var bytes) ? new(this, bytes) : null;

    // The host may have already taken work for a later tick. Queue purging alone
    // cannot revoke that delivery. Its one-shot guard follows it all the way to commit.
    internal sealed class Delivery(LibraryTraffic origin, byte[] bytes)
    {
        private int _taken;
        internal bool Dispatch<T, R>(LibraryDecode<T> decode, LibraryExecute<T, R> execute, Func<R, bool> commit) =>
            Interlocked.Exchange(ref _taken, 1) == 0 && origin.Current &&
            decode(bytes, out var request) && origin.Current &&
            execute(request, out var result) && origin.Current && commit(result);
    }
}
