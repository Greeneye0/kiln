// SPDX-License-Identifier: MIT
// The entities near a point that have a component (since mod API 0.2.80): kiln.queries entities_with_by (offset 232) starts from
// kiln.world's find of the component, so it reads positions only of the entities that have it.
using System.Runtime.InteropServices;
using System.Text;

namespace Kiln;

internal static unsafe partial class QueriesNative
{
    // 1.0's row at offset 224 (the entities whose collider overlaps a sphere or a box): not in this release, nothing calls it.
    [StructLayout(LayoutKind.Sequential)]
    internal struct CollidersTail
    {
        public UsageTail Previous;
        public nint CollidersBy;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct EntitiesWithTail
    {
        public CollidersTail Previous;
        public delegate* unmanaged[Cdecl]<ulong, NativeStr, EntityRequest*, uint*, uint, EntityResult*, int> EntitiesWithBy;
    }

    internal static EntitiesWithTail* EntitiesWith
    {
        get
        {
            var t = (EntitiesWithTail*)T;
            return t != null && ((Table*)t)->Header.Size >= (uint)sizeof(EntitiesWithTail) && t->EntitiesWithBy != null ? t : null;
        }
    }
}

public static unsafe partial class Queries
{
    /// <summary>As <see cref="EntitiesInSphere"/>, of the entities that also have the per-entity component
    /// <paramref name="component"/> (a name as <see cref="World.Find"/> takes it), nearest first. The answer is that
    /// call's with the others left out. Only the entities that have the component have their position read, so in a
    /// crowded place it costs far less than asking for everything and looking at each. The thing itself is looked at, not
    /// its template. A component the world does not know gives nothing. A late call after mod unload returns
    /// <c>Ok = false</c>, <c>OwnerRetired</c> without throwing. Tick thread, server world. Since mod API 0.2.80 (0.2.0-dev.33.37).</summary>
    /// <exception cref="ArgumentException"><paramref name="component"/> is null or empty, a number is not finite,
    /// <paramref name="radius"/> is below 0, or <paramref name="max"/> is not 1 to <see cref="MaxEntities"/>.</exception>
    /// <exception cref="KilnUnavailableException"><c>queries.overlap_origins</c> is off, or kiln.queries is older than mod API 0.2.80.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread, or inside a world program's update, a wrap
    /// stage or a game system hook.</exception>
    [ServerOnly, TickThreadOnly, RequiresCapability("queries.overlap_origins")]
    public static EntityQueryResult EntitiesInSphereWith(string component, WorldPosition center, double radius, EntityId exclude = default, int max = MaxEntities)
    {
        const string api = "Queries.EntitiesInSphereWith";
        if (!ModContext.TryCaller(api, out _)) return new EntityQueryResult(false, "OwnerRetired", [], 0, false);
        ArgumentException.ThrowIfNullOrEmpty(component);
        if (!double.IsFinite(radius) || radius < 0) throw new ArgumentException($"{api}: radius {radius} is not a finite number of 0 or more", nameof(radius));
        return Overlap(new QueriesNative.EntityRequest { Shape = QueriesNative.Sphere, Center = new(center), Radius = radius, Exclude = exclude.Value }, center, max, api, component);
    }

    private static int EntitiesWithCall(string component, QueriesNative.EntityRequest* request, uint[] ids, QueriesNative.EntityResult* result)
    {
        var table = QueriesNative.EntitiesWith;
        if (table == null)
            throw ServiceCaps.Unavailable(QueriesCaps.OverlapOrigins, "this kiln.queries is older than mod API 0.2.80 and cannot search by component");
        var name = Encoding.UTF8.GetBytes(component);
        fixed (byte* n = name)
        fixed (uint* p = ids)
            return table->EntitiesWithBy(Services.CallerOwner, new NativeStr { Ptr = n, Len = (nuint)name.Length }, request, p, (uint)ids.Length, result);
    }
}
