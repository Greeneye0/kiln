// SPDX-License-Identifier: MIT
using System.Runtime.InteropServices;

namespace Kiln;

// Internal to Kiln.Build, which applies its water edit rules before calling the setter.
internal static unsafe partial class QueriesNative
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct Lake
    {
        public uint Size, Id, Columns, Keep, AverageUnits, TargetUnits;
        public double AverageY, TargetY;
        public Vec3 Min, Max;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct LakeListResult
    {
        public uint Size, Ok, Status, Written, Total, Reserved;
        public NativeStr Reason;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct LakeRequest
    {
        public uint Size, Id, Flags, Reserved;
        public double SurfaceY;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct LakeSetResult
    {
        public uint Size, Ok, Status, Reserved;
        public NativeStr Reason;
        public Lake Lake;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct LakeTail
    {
        public VolumeTail Previous;
        public nint Coverage;
        public delegate* unmanaged[Cdecl]<ulong, Lake*, uint, LakeListResult*, int> List;
        public delegate* unmanaged[Cdecl]<ulong, LakeRequest*, LakeSetResult*, int> Set;
    }

    private static LakeTail* LakeTable
    {
        get
        {
            var t = (LakeTail*)T;
            return t != null && ((Table*)t)->Header.Size >= sizeof(LakeTail) && t->List != null && t->Set != null ? t : null;
        }
    }

    internal static bool LakesAvailable => Capabilities.Is(QueriesCaps.WaterLakes) && LakeTable != null;

    private static bool Finite(Vec3 v) => double.IsFinite(v.X) && double.IsFinite(v.Y) && double.IsFinite(v.Z);

    private static bool ValidRow(in Lake row) =>
        row.Size == sizeof(Lake) && row.Id is >= 1 and <= ushort.MaxValue && row.Keep <= 1 &&
        double.IsFinite(row.AverageY) && double.IsFinite(row.TargetY) &&
        Finite(row.Min) && Finite(row.Max) &&
        row.Min.X < row.Max.X && row.Min.Y < row.Max.Y && row.Min.Z < row.Max.Z;

    private static string? LakeReason(int rc, uint ok, uint status, NativeStr reason, bool hasHeight) => rc switch
    {
        Ok when ok == 1 && status == 0 => null,
        Ok or WrongThread when reason.Len != 0 => reason.ToString(),
        WrongThread => "WrongThread",
        InvalidArgument => hasHeight ? "InvalidLakeHeight" : "InvalidLakeRequest",
        Unavailable => "LakeServiceUnavailable",
        _ => "LakeQueryFailed",
    };

    internal static (Lake[] Rows, string? Reason) ReadLakes()
    {
        var t = LakeTable;
        if (t == null || !Capabilities.Is(QueriesCaps.WaterLakes)) return ([], "LakeServiceUnavailable");
        // Avoid a second frame charge in the common case. Refuse a changing or truncated second walk.
        Span<Lake> buffer = stackalloc Lake[16];
        for (var attempt = 0; attempt < 2; ++attempt)
        {
            var result = new LakeListResult { Size = (uint)sizeof(LakeListResult) };
            int rc;
            fixed (Lake* p = buffer) rc = t->List(Services.CallerOwner, p, (uint)buffer.Length, &result);
            var why = LakeReason(rc, result.Ok, result.Status, result.Reason, hasHeight: false);
            if (why != null) return ([], why);
            if (result.Total > 65536 || result.Written != Math.Min(result.Total, (uint)buffer.Length) ||
                (attempt != 0 && result.Total != buffer.Length)) break;
            if (result.Total == result.Written)
            {
                var rows = buffer[..(int)result.Written];
                foreach (ref readonly var row in rows)
                    if (!ValidRow(in row)) return ([], "InvalidLakeRecord");
                return (rows.ToArray(), null);
            }
            if (attempt == 0) buffer = new Lake[result.Total];
        }
        return ([], "IncompleteLakeList");
    }

    internal static (Lake Row, string? Reason) ChangeLake(uint id, double? surfaceY)
    {
        var t = LakeTable;
        if (t == null || !Capabilities.Is(QueriesCaps.WaterLakes)) return (default, "LakeServiceUnavailable");
        var request = new LakeRequest { Size = (uint)sizeof(LakeRequest), Id = id,
            Flags = surfaceY.HasValue ? 1u : 0, SurfaceY = surfaceY.GetValueOrDefault() };
        var result = new LakeSetResult { Size = (uint)sizeof(LakeSetResult) };
        var rc = t->Set(Services.CallerOwner, &request, &result);
        var why = LakeReason(rc, result.Ok, result.Status, result.Reason, hasHeight: surfaceY.HasValue);
        if (why == null && (!ValidRow(in result.Lake) || result.Lake.Id != id || result.Lake.Keep != request.Flags))
            why = "InvalidLakeRecord";
        return (result.Lake, why);
    }
}
