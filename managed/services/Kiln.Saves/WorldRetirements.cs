// SPDX-License-Identifier: MIT
// Mirror of kiln.internal.world.lifetime v1's retired() and current() (native/services/world/kiln_world_lifetime_internal.h;
// Kiln-internal, checked with header.size), which kiln.saves hands Kiln.Saves (kiln_saves.h gate_table): the world objects the
// engine retired on the server, and why. The native side copies each into a bounded buffer from the game's thread; this reads
// them on the tick thread. A reader that fell behind is told how many it missed.
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>What one retirement of a world object was (KILN_WORLD_RETIREMENT_*).</summary>
internal enum RetirementCause : byte
{
    Unknown = 0,    // not placed (world teardown, a sweep, the game's loaders): the two-minute rule decides
    Destroyed = 1,  // the game destroyed it
    Unloaded = 2,   // its area unloaded
}

[StructLayout(LayoutKind.Sequential)]
internal struct Retirement
{
    public uint Entity;  // a world object's id, the generation bits as it was retired
    public RetirementCause Cause;
    public byte Reason;  // the engine's own reason byte
    public ushort Reserved;
}

/// <summary>The next retirements since the last call into <paramref name="into"/>, oldest first; <paramref name="missed"/> is
/// how many this reader never gets. False: there is nothing that could tell (no kiln.world ledger).</summary>
internal delegate bool RetirementReader(Span<Retirement> into, out int count, out uint missed);

internal static unsafe class WorldRetirementsNative
{
    private const uint Version = 1;

    [StructLayout(LayoutKind.Sequential)]
    private struct Cursor
    {
        public ulong Instance, Next;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Api
    {
        public ServiceHeader Header;
        public nint Ready;
        public delegate* unmanaged[Cdecl]<uint, uint*, int> Current;
        public nint Same, Epoch;
        public delegate* unmanaged[Cdecl]<Cursor*, Retirement*, uint, uint*, uint*, int> Retired;
    }

    private static Cursor _cursor;  // the one reader: the entity table, on the tick thread

    /// <summary>Looked up at each call (a name compare in kiln.saves and a service lookup): kiln.world publishes it after
    /// Kiln.Saves may already run, and nothing keeps a pointer into another service.</summary>
    private static Api* Table()
    {
        if (SavesNative.T == null) return null;
        var api = (Api*)SavesNative.GateTable("kiln.internal.world.lifetime"u8, Version);
        return api == null || api->Header.Size < (uint)sizeof(Api) ? null : api;
    }

    /// <summary>Whether a live entity of the server world has this id now, as the ledger knows it: true for one made since
    /// the last was retired, false for none (also while the last is still being erased). Null: no answer.</summary>
    public static bool? Reborn(uint entity)
    {
        var api = Table();
        if (api == null || api->Current == null) return null;
        uint incarnation = 0;
        return api->Current(entity, &incarnation) switch { 0 => true, 2 => false, _ => null };  // KILN_OK, KILN_ERR_NOT_FOUND
    }

    public static bool Read(Span<Retirement> into, out int count, out uint missed)
    {
        (count, missed) = (0, 0);
        var api = Table();
        if (api == null || api->Retired == null) return false;
        uint n = 0, lost = 0;
        fixed (Retirement* at = into)
        fixed (Cursor* cursor = &_cursor)
            if (api->Retired(cursor, at, (uint)into.Length, &n, &lost) != 0) return false;
        (count, missed) = ((int)Math.Min(n, (uint)into.Length), lost);
        return true;
    }
}
