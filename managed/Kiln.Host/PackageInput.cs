// SPDX-License-Identifier: MIT
using System.Security.Cryptography;

namespace Kiln.Host;

/// <summary>One open package. Entry readers have independent positions, and can outlive publication of the cache.
/// File handles allow replacement. The seekable stream overload borrows its caller's stream.</summary>
internal sealed class PackageInput(Stream source, bool owns)
{
    private int _users = 1;

    internal void Release()
    {
        if (Interlocked.Decrement(ref _users) == 0 && owns) source.Dispose();
    }

    internal Stream Slice(long start, long length, byte[][]? blocks = null)
    {
        Interlocked.Increment(ref _users);
        return new SliceStream(this, start, length, blocks);
    }

    internal void Read(long at, Span<byte> into)
    {
        if (source is FileStream file)
        {
            while (!into.IsEmpty)
            {
                int n = RandomAccess.Read(file.SafeFileHandle, into, at);
                if (n == 0) throw new EndOfStreamException();
                at += n;
                into = into[n..];
            }
        }
        else lock (source)
        {
            source.Position = at;
            source.ReadExactly(into);
        }
    }

    // During admission and recovery a consumer can stop at any byte. Check a whole block before handing out
    // even one byte of it. Validation and unpacking already check the entire entry and need no block buffer.
    private sealed class SliceStream(PackageInput input, long start, long length, byte[][]? blocks) : Stream
    {
        private PackageInput? _held = input;
        private readonly OnCores.Buffer _buffer = new();
        private long _position, _cached = -1;
        public override bool CanRead => _held != null;
        public override bool CanSeek => CanRead;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position
        {
            get => _position;
            set => _position = value >= 0 ? value : throw new IOException("negative package entry position");
        }

        public override int Read(byte[] array, int offset, int count) => Read(array.AsSpan(offset, count));
        public override int Read(Span<byte> dest)
        {
            var file = _held ?? throw new ObjectDisposedException(nameof(SliceStream));
            if (_position >= length || dest.IsEmpty) return 0;
            var at = start + _position;
            var n = (int)Math.Min(Math.Min(length - _position, ModPackage.Block), dest.Length);
            if (blocks == null) file.Read(at, dest[..n]);
            else
            {
                var index = at / ModPackage.Block;
                var offset = (int)(at % ModPackage.Block);
                var piece = _buffer.Piece;
                if (_cached != index)
                {
                    _cached = -1;
                    var begin = index * ModPackage.Block;
                    var size = (int)Math.Min(piece.Length, file.Length - begin);
                    if (size <= offset) throw Changed();
                    file.Read(begin, piece[..size]);
                    if (!SHA256.HashData(piece[..size]).AsSpan().SequenceEqual(blocks[index])) throw Changed();
                    _cached = index;
                }
                n = Math.Min(n, piece.Length - offset);
                piece.Slice(offset, n).CopyTo(dest);
            }
            _position += n;
            return n;
        }

        public override long Seek(long offset, SeekOrigin origin) => Position = checked(offset + (origin switch
        {
            SeekOrigin.Begin => 0, SeekOrigin.Current => Position, SeekOrigin.End => length,
            _ => throw new ArgumentOutOfRangeException(nameof(origin))
        }));

        public override void Flush() { }
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (Interlocked.Exchange(ref _held, null) is { } file)
            {
                _buffer.Dispose();
                file.Release();
            }
            base.Dispose(disposing);
        }
        ~SliceStream() => Dispose(false);
    }

    internal long Length => source.Length;
    internal const string ChangedMessage = "package changed while reading";
    internal static IOException Changed(Exception? cause = null) => new(ChangedMessage, cause);
    internal static bool WasChanged(Exception e) => e is EndOfStreamException ||
        e.Message == ChangedMessage || e.Message == "invalid .kiln zip: " + ChangedMessage;
}
