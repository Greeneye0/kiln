// SPDX-License-Identifier: MIT
// Native interop for kiln.internal.body_physics v1 (native/core/abi/services/kiln_body_physics.h, char-1b2-body):
// server Jolt colliders, server/client movement collider config & step height, and local client 3C camera scaling.
using System.Runtime.InteropServices;

namespace Kiln;

internal static unsafe class BodyPhysicsNative
{
    public const string Service = "kiln.internal.body_physics";
    public const uint Version = 1;
    public const uint Replace = 1;
    public const uint ScopeServer = 0;
    public const uint ScopeClient = 1;
    public const int Ok = 0;

    /// <summary>KilnBodyPhysicsShape: one entity's physics and camera factors (16 B). All 1: removes the entity.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct PhysicsRow
    {
        public uint Entity;
        public float Colliders;
        public float Step;
        public float Camera;

        public static PhysicsRow Of(BodyShapeRow r) => new()
        {
            Entity = r.Entity,
            Colliders = r.Shape.ColliderFactor,
            Step = r.Shape.StepFactor,
            Camera = r.Shape.CameraFactor,
        };
    }

    /// <summary>KilnBodyPhysicsApi v1 (24 B).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Table
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<ulong, uint, PhysicsRow*, uint, uint, uint, int> SetShapes;
        public delegate* unmanaged[Cdecl]<ulong, int> ClearOwner;
    }

    private static Table* _table;
    private static bool _looked;

    static BodyPhysicsNative() => ServiceCaps.WhenFound(Service, Reset);

    public static Table* T
    {
        get
        {
            if (!_looked)
            {
                var t = Services.Get<Table>(Service, Version);
                _table = t != null && t->Header.Version >= Version && t->Header.Size >= (uint)sizeof(Table) &&
                         t->SetShapes != null
                    ? t
                    : null;
                _looked = true;
            }
            return _table;
        }
    }

    internal static void Reset()
    {
        _table = null;
        _looked = false;
    }

    public static bool SetShapes(ulong owner, uint scope, IReadOnlyList<BodyShapeRow> rows, bool replace)
    {
        var t = T;
        if (t == null || owner == 0) return false;
        var native = new PhysicsRow[rows.Count];
        for (var i = 0; i < rows.Count; i++) native[i] = PhysicsRow.Of(rows[i]);
        fixed (PhysicsRow* p = native)
            return t->SetShapes(owner, scope, p, (uint)native.Length, (uint)sizeof(PhysicsRow),
                replace ? Replace : 0u) == Ok;
    }
}
