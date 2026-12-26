// SPDX-License-Identifier: MIT
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Kiln.Host;

/// <summary>The start's file checks (a package's entries, its unpacked files, a boot mod's inputs) on several cores. What
/// is checked and what is refused stay as in a loop over them in order.</summary>
internal static class OnCores
{
    /// <summary>This much of a file is read at once.</summary>
    internal const int Piece = 4 << 20;

    // Held while a piece of a large file is read, never while it is hashed. On a hard disk several large files read at once
    // make it jump between them, far slower than one after another; the hashing is what the cores are for.
    private static readonly object Disk = new();

    /// <summary>One worker's memory for a piece of a file: outside the managed heap, made at the first use, gone with the
    /// loop.</summary>
    internal sealed unsafe class Buffer : IDisposable
    {
        private void* _at;
        public Span<byte> Piece => new(_at == null ? (_at = NativeMemory.Alloc(OnCores.Piece)) : _at, OnCores.Piece);
        public void Dispose()
        {
            NativeMemory.Free(_at);
            _at = null;
        }
    }

    /// <summary>Fills <paramref name="into"/> from a large file, in turn with the other workers. How much there was.</summary>
    internal static int ReadInTurn(Stream file, Span<byte> into)
    {
        lock (Disk) return file.ReadAtLeast(into, into.Length, throwOnEndOfStream: false);
    }

    internal static int ReadInTurn(Microsoft.Win32.SafeHandles.SafeFileHandle file, Span<byte> into, long at)
    {
        var done = 0;
        lock (Disk)
            for (int n; done < into.Length && (n = RandomAccess.Read(file, into[done..], at + done)) > 0;) done += n;
        return done;
    }

    /// <summary>The SHA-256 of what <paramref name="file"/> holds from its position on, and how much that was. A file of
    /// more than one piece is read in turn.</summary>
    internal static (byte[] Sha256, long Length) Hash(Stream file, Buffer buffer)
    {
        var piece = buffer.Piece;
        var large = file.Length > piece.Length;
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long length = 0;
        for (int n; (n = large ? ReadInTurn(file, piece) : file.Read(piece)) > 0; length += n) digest.AppendData(piece[..n]);
        return (digest.GetHashAndReset(), length);
    }

    /// <summary>Runs <paramref name="job"/> for 0 to <paramref name="count"/> - 1, the calling thread among the workers:
    /// what is larger than a piece (<paramref name="size"/>) first, the biggest before all, so none of them is left alone at
    /// the end; the rest in order, as it lies on the disk. When jobs throw, what comes out is what the lowest of them threw:
    /// every job below it has run, as before a loop's first error.</summary>
    public static void For(int count, Func<int, long> size, Action<int> job) => For(count, size, (i, _) => job(i));

    /// <summary>The same, with a <see cref="Buffer"/> for each worker.</summary>
    public static void For(int count, Func<int, long> size, Action<int, Buffer> job)
    {
        var workers = Math.Min(count, Environment.ProcessorCount);
        if (workers <= 1)
        {
            using var buffer = new Buffer();
            for (var i = 0; i < count; i++) job(i, buffer);
            return;
        }
        var order = Enumerable.Range(0, count).OrderByDescending(i => size(i) is var s && s > Piece ? s : 0).ToArray();
        var errors = new ExceptionDispatchInfo?[count];
        var failed = int.MaxValue;  // the lowest job that threw
        var next = -1;
        Parallel.For(0, workers, _ =>
        {
            using var buffer = new Buffer();
            for (int at; (at = Interlocked.Increment(ref next)) < order.Length;)
            {
                var i = order[at];
                if (i > Volatile.Read(ref failed)) continue;
                try { job(i, buffer); }
                catch (Exception e)
                {
                    errors[i] = ExceptionDispatchInfo.Capture(e);
                    for (var seen = Volatile.Read(ref failed); i < seen;)
                    {
                        var was = Interlocked.CompareExchange(ref failed, i, seen);
                        if (was == seen) break;
                        seen = was;
                    }
                }
            }
        });
        if (failed != int.MaxValue) errors[failed]!.Throw();
    }
}
