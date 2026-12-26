// SPDX-License-Identifier: MIT
using System.Runtime.InteropServices;

namespace Kiln.Host;

/// <summary>A mod package's bytes, outside the managed heap: a package can be hundreds of MB, and the heap is every mod's.
/// Freed once nothing holds it (the <see cref="ModPackage"/>, or a stream it handed out, which keeps this handle alive, so
/// a stream left open across a reload or an unload never reads freed memory), or at once by Dispose for a package that did
/// not read. The GC is told the size (AddMemoryPressure): the small handle alone would never ask for the collection that
/// frees a replaced snapshot.</summary>
internal sealed unsafe class PackageMemory : SafeBuffer
{
    public PackageMemory(int length) : base(ownsHandle: true)
    {
        SetHandle((nint)NativeMemory.Alloc((nuint)length));
        Initialize((ulong)length);
        Length = length;
        Interlocked.Add(ref _held, length);
        if (length > 0) GC.AddMemoryPressure(length);
    }

    private static long _held;
    /// <summary>The bytes of every package snapshot not yet freed, for the memory line.</summary>
    internal static long Held => Interlocked.Read(ref _held);

    public int Length { get; }
    /// <summary>Tests: the native memory is back.</summary>
    internal bool Freed { get; private set; }

    /// <summary>For reading the snapshot in and checking it, while the caller holds this object; a stream reads through the
    /// handle instead.</summary>
    public Span<byte> Span => new((void*)handle, Length);

    protected override bool ReleaseHandle()
    {
        NativeMemory.Free((void*)handle);
        Interlocked.Add(ref _held, -Length);
        if (Length > 0) GC.RemoveMemoryPressure(Length);
        Freed = true;
        return true;
    }
}
