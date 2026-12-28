// SPDX-License-Identifier: MIT
// Mirror of native/core/abi/services/kiln_bodies.h (kiln.bodies v1). Blittable only; the field order is the ABI.
using System.Runtime.InteropServices;

namespace Kiln;

internal static unsafe class BodiesNative
{
    public const string Service = "kiln.bodies";
    public const uint Version = 1;

    /// <summary>KilnBodiesStore: 72 bytes.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Store
    {
        public uint Size;  // set by the caller
        public uint Open, Bodies, Places, AddedPieces, Refused;
        public ulong GameBytes, RoomBytes, UsedBytes, PeakBytes, AskedBytes, SpareBytes;
    }

    /// <summary>KilnBodiesKind: 40 bytes.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Kind
    {
        public uint Size;  // set by the caller in the first element
        public uint Count;
        public ulong Bytes, LargestBytes;
        public fixed byte Graph[16];  // game byte order (= Guid.ToByteArray())
    }

    /// <summary>KilnBodiesApi: 64 bytes.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Table
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<int> State;
        public delegate* unmanaged[Cdecl]<byte*, nuint, nuint*, int> Why;
        public delegate* unmanaged[Cdecl]<uint, Store*, int> ReadStore;
        public delegate* unmanaged[Cdecl]<uint, Kind*, uint, uint*, int> Kinds;
        public delegate* unmanaged[Cdecl]<byte*, nuint, nuint*, int> SourcesJson;
        public delegate* unmanaged[Cdecl]<NativeStr, NativeStr, byte*, int> Want;  // Kiln's own services
        public delegate* unmanaged[Cdecl]<ulong, uint, int> Ask;                   // the limits registry
    }

    /// <summary>The table, or null when the service is missing or its table is shorter than v1's.</summary>
    public static Table* Get()
    {
        var h = Services.Get<ServiceHeader>(Service, Version);
        return h != null && h->Size >= (uint)sizeof(Table) ? (Table*)h : null;
    }
}
