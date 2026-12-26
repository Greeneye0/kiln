// SPDX-License-Identifier: MIT
// kiln.preview v2, native/core/abi/services/kiln_preview.h. No engine pointers enter the managed surface.
using System.Runtime.InteropServices;
using System.Text;

namespace Kiln;

internal static unsafe class PreviewNative
{
    internal const string Service = "kiln.preview";
    internal const string NoBackend = "the character preview backend is not in this build yet";
    [StructLayout(LayoutKind.Sequential)]
    internal struct Info
    {
        public uint Size, State, Reason, Width, Height, Player;
        public ulong Session, Frame;
        public fixed byte Detail[128];
    }
    [StructLayout(LayoutKind.Sequential)]
    internal struct Status
    {
        public uint Size, Installed, LiveHandles;
        public fixed byte Detail[128];
    }
    [StructLayout(LayoutKind.Sequential)]
    internal struct Table
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<ulong, uint, uint, ulong*, int> Create;
        public delegate* unmanaged[Cdecl]<ulong, uint, uint, int> Resize;
        public delegate* unmanaged[Cdecl]<ulong, Info*, int> GetInfo;
        public delegate* unmanaged[Cdecl]<ulong, int> Release;
        public delegate* unmanaged[Cdecl]<ulong, ulong*, int> Image;
        public delegate* unmanaged[Cdecl]<Status*, int> GetStatus;
    }
    /// <summary>v2 (0.2.0-dev.32.30): appends set_rotation at offset 56 (64 bytes total).</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct TableV2
    {
        public Table Base;
        public delegate* unmanaged[Cdecl]<ulong, float, int> SetRotation;
    }
    [StructLayout(LayoutKind.Sequential)]
    internal struct EntityTable
    {
        public TableV2 Base;
        public delegate* unmanaged[Cdecl]<ulong, uint, uint, uint, ulong*, int> CreateEntity;
    }
    [StructLayout(LayoutKind.Sequential)]
    internal struct Snapshot
    {
        internal uint Size, Player;
        internal double X, Y, Z;
        internal System.Numerics.Quaternion Rotation;
        internal System.Numerics.Vector3 Scale;
        internal uint JointCount, ModelCount;
        internal fixed byte Models[64 * 16];
        internal fixed float Matrices[256 * 16];
    }
    [StructLayout(LayoutKind.Sequential)]
    internal struct PoseTable
    {
        internal EntityTable Base;
        internal delegate* unmanaged[Cdecl]<Snapshot*, int> LocalSilhouette;
    }
    internal static int Pose(Snapshot* outPose)
    {
        var t = T;
        return HasEntity(t) && t->Header.Size >= sizeof(PoseTable) && ((PoseTable*)t)->LocalSilhouette != null ?
            ((PoseTable*)t)->LocalSilhouette(outPose) : 3; // KILN_ERR_UNAVAILABLE
    }
    internal static bool HasEntity(Table* t) =>
        t != null && t->Header.Version >= 2 && t->Header.Size >= sizeof(EntityTable) && ((EntityTable*)t)->CreateEntity != null;

    private static Lazy<nint> _address = new(() => (nint)Services.Get<Table>(Service, 1));
    internal static Table* T
    {
        get
        {
            var t = (Table*)Volatile.Read(ref _address).Value;
            return t != null && t->Header.Version >= 1 && t->Header.Size >= sizeof(Table) && t->Create != null &&
                t->Resize != null && t->GetInfo != null && t->Release != null && t->Image != null && t->GetStatus != null ? t : null;
        }
    }
    internal static int? TrySetRotation(Table* t, ulong handle, float radians)
    {
        if (t == null || t->Header.Version < 2 || t->Header.Size < (uint)sizeof(TableV2)) return null;
        var fn = ((TableV2*)t)->SetRotation;
        return fn == null ? null : fn(handle, radians);
    }
    internal static bool BackendInstalled => ReadStatus() is { Installed: not 0 };
    internal static Status? ReadStatus()
    {
        var t = T;
        if (t == null) return null;
        Status status = default; status.Size = (uint)sizeof(Status);
        return t->GetStatus(&status) == 0 ? status : null;
    }
    internal static string DetailOf(in Info info)
    {
        fixed (byte* p = info.Detail) return Text(p);
    }
    internal static string DetailOf(in Status status)
    {
        fixed (byte* p = status.Detail) return Text(p);
    }
    private static string Text(byte* p)
    {
        var n = 0;
        while (n < 128 && p[n] != 0) n++;
        return Encoding.UTF8.GetString(p, n);
    }
    internal static void ResetForTests() => Volatile.Write(ref _address, new Lazy<nint>(() => (nint)Services.Get<Table>(Service, 1)));
}
