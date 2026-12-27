// SPDX-License-Identifier: MIT
// Mirror of the joint-attached hit shapes rows of kiln.creatures' table (native/core/abi/services/kiln_creatures.h,
// appended at offset 536 since mod API 0.2.80). The mirror ends after them, at 576; the table goes on.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace Kiln;

internal static unsafe class HitShapesNative
{
    public const string Service = "kiln.creatures";
    public const uint Version = 1;
    public const int Ok = 0, InvalidArgument = 1, NotFound = 2, Unavailable = 3, WrongThread = 4, BufferTooSmall = 5;

    [StructLayout(LayoutKind.Sequential)]
    public struct PartDesc
    {
        public uint Size;
        public uint PartEntity;
        public ushort JointIndex;
        public byte Enabled;
        public byte Reserved;
        public float DamageFactor;
        public float RestPosX, RestPosY, RestPosZ;
        public float RestRotX, RestRotY, RestRotZ, RestRotW;
        public fixed byte Name[64];
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct PartState
    {
        public uint Size;
        public uint PartEntity;
        public ushort JointIndex;
        public byte Enabled;
        public byte Active;
        public float DamageFactor;
        public fixed byte Name[64];
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Status
    {
        public uint Size;
        public byte Available;
        public byte HookInstalled;
        public byte R0, R1;
        public uint Creatures;
        public uint Parts;
        public ulong Exports;
    }

    [StructLayout(LayoutKind.Explicit, Size = 576)]
    public struct Table
    {
        [FieldOffset(0)] public ServiceHeader Header;
        [FieldOffset(536)] public delegate* unmanaged[Cdecl]<ulong, uint, PartDesc*, uint, int> Bind;
        [FieldOffset(544)] public delegate* unmanaged[Cdecl]<uint, int> Unbind;
        [FieldOffset(552)] public delegate* unmanaged[Cdecl]<uint, NativeStr, byte, uint*, int> SetEnabled;
        [FieldOffset(560)] public delegate* unmanaged[Cdecl]<uint, PartState*, uint, uint*, int> Get;
        [FieldOffset(568)] public delegate* unmanaged[Cdecl]<Status*, int> GetStatus;
    }

    public static Table* Get()
    {
        var t = Services.Get<Table>(Service, Version);
        return t != null && t->Header.Size >= (uint)sizeof(Table) && t->Bind != null && t->Unbind != null &&
               t->SetEnabled != null && t->Get != null && t->GetStatus != null
            ? t
            : null;
    }

    public static void WriteName(byte* dst, string? name)
    {
        new Span<byte>(dst, 64).Clear();
        if (string.IsNullOrEmpty(name)) return;
        var bytes = Encoding.UTF8.GetBytes(name);
        var n = Math.Min(bytes.Length, 63);
        bytes.AsSpan(0, n).CopyTo(new Span<byte>(dst, 64));
    }

    public static string? ReadName(in PartState state)
    {
        ref var r = ref Unsafe.AsRef(in state);
        var span = MemoryMarshal.CreateReadOnlySpan(ref r.Name[0], 64);
        var nul = span.IndexOf((byte)0);
        if (nul >= 0) span = span[..nul];
        return span.Length == 0 ? null : Encoding.UTF8.GetString(span);
    }
}
