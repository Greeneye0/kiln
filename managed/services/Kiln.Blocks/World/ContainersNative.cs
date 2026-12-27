// SPDX-License-Identifier: MIT
// kiln.internal.containers v1 (native/services/items/containers_internal.h): Kiln-internal, checked with the build stamp.
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>One refused try as kiln-items reports it.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct ContainerRefusal
{
    public uint Container, Player, Item, Kinds;
    public ulong Step;
}

/// <summary>The filters in the game's inventory transaction.</summary>
internal interface IContainerFilters
{
    int SetKind(Guid template, uint[] items);
    int DropKind(Guid template);
    int SetPlaced(uint entity, uint[] items);
    int DropPlaced(uint entity);
    /// <summary>Null: no such entity in the server's world.</summary>
    bool? Accepts(uint entity, uint item);
    ContainerRefusal[] TakeRefusals();
    /// <summary>Null: filters apply; else why not.</summary>
    string? Off();
}

internal sealed unsafe class ContainersNative : IContainerFilters
{
    internal const string Service = "kiln.internal.containers";
    internal const int Ok = 0;
    private const uint Unavailable = 2;  // KILN_CONTAINERS_UNAVAILABLE

    [StructLayout(LayoutKind.Sequential)]
    private struct Table
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<byte*, uint*, uint, int> SetKind;
        public delegate* unmanaged[Cdecl]<byte*, int> DropKind;
        public delegate* unmanaged[Cdecl]<uint, uint*, uint, int> SetPlaced;
        public delegate* unmanaged[Cdecl]<uint, int> DropPlaced;
        public delegate* unmanaged[Cdecl]<uint, uint, uint*, int> Accepts;
        public delegate* unmanaged[Cdecl]<ContainerRefusal*, uint, uint> TakeRefusals;
        public delegate* unmanaged[Cdecl]<void> Clear;
        public delegate* unmanaged[Cdecl]<byte*, uint, uint> Status;
    }

    private static Table* T
    {
        get
        {
            var t = (Table*)BlocksBridge.ServiceTable(Service, 1);
            return t != null && t->Header.Size >= (uint)sizeof(Table) ? t : null;
        }
    }

    private const int NotHere = 3;  // any nonzero: Off says why

    public int SetKind(Guid template, uint[] items)
    {
        var g = template.ToByteArray();
        fixed (byte* pg = g)
        fixed (uint* pi = items)
            return T is var t && t != null ? t->SetKind(pg, pi, (uint)items.Length) : NotHere;
    }

    public int DropKind(Guid template)
    {
        var g = template.ToByteArray();
        fixed (byte* pg = g) return T is var t && t != null ? t->DropKind(pg) : NotHere;
    }

    public int SetPlaced(uint entity, uint[] items)
    {
        fixed (uint* pi = items) return T is var t && t != null ? t->SetPlaced(entity, pi, (uint)items.Length) : NotHere;
    }

    public int DropPlaced(uint entity) => T is var t && t != null ? t->DropPlaced(entity) : NotHere;

    public bool? Accepts(uint entity, uint item)
    {
        uint yes = 1;
        return T is var t && t != null && t->Accepts(entity, item, &yes) == Ok ? yes != 0 : null;
    }

    public ContainerRefusal[] TakeRefusals()
    {
        var t = T;
        if (t == null) return [];
        var rows = stackalloc ContainerRefusal[32];
        var n = (int)Math.Min(t->TakeRefusals(rows, 32), 32);
        return n == 0 ? [] : new ReadOnlySpan<ContainerRefusal>(rows, n).ToArray();
    }

    public string? Off()
    {
        var t = T;
        if (t == null) return "this kiln-items has no container filters (an older one, or not loaded)";
        var why = stackalloc byte[256];
        return t->Status(why, 256) == Unavailable ? Marshal.PtrToStringUTF8((nint)why) is { Length: > 0 } text ? text : "not on this game build" : null;
    }
}
