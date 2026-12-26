// SPDX-License-Identifier: MIT
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>Distances in metres where an effect starts fading and disappears. Since 1.0.</summary>
/// <param name="Min">From this distance in metres on, the effect fades.</param>
/// <param name="Max">From this distance in metres on, the effect isn't drawn.</param>
public readonly record struct VfxDistance(float Min, float Max);

/// <summary>A loaded effect's distances on this client. Wanted is the newest hold, OwnHold is this mod's.
/// Either can be null. Shown changes at the next render stage. Since 1.0.</summary>
/// <param name="Game">The game's own distances for this effect.</param>
/// <param name="Shown">The distances the effect is drawn with now.</param>
/// <param name="Wanted">The distances of the newest hold of any mod, or null without one.</param>
/// <param name="OwnHold">The distances your mod holds, or null without a hold of its own.</param>
public readonly record struct VfxDrawDistance(VfxDistance Game, VfxDistance Shown, VfxDistance? Wanted, VfxDistance? OwnHold);

public static unsafe partial class Vfx
{
    /// <summary>Reads a loaded effect's draw distances, or null when unavailable. Client only. Since 1.0.</summary>
    [AnyThread, MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static VfxDrawDistance? DrawDistance(VfxId vfx)
    {
        if (!ModContext.TryCaller("Vfx.DrawDistance", Assembly.GetCallingAssembly(), out var mod)) return null;
        var table = VfxNative.Culling;
        if (table == null || table->ReadDistance == null) return null;
        var guid = vfx.Guid;
        VfxNative.CullingInfo info = new() { Size = (uint)sizeof(VfxNative.CullingInfo) };
        if (guid == Guid.Empty || table->ReadDistance(mod?.Owner ?? 0, &guid, &info) != VfxNative.Ok) return null;
        return new(info.Game, info.Shown, info.Held != 0 ? info.Wanted : null, info.Own != 0 ? info.Mine : null);
    }

    /// <summary>Requests a draw range in metres for every instance of this effect on this client. The newest hold wins.
    /// True means queued, including for a resource still loading. Ends on release, unload or world exit. Since 1.0.</summary>
    [AnyThread, MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static bool SetDrawDistance(VfxId vfx, float min, float max)
    {
        if (!float.IsFinite(min) || !float.IsFinite(max) || min < 0 || min > max ||
            !ModContext.TryCaller("Vfx.SetDrawDistance", Assembly.GetCallingAssembly(), out var mod) || mod is null) return false;
        var table = VfxNative.Culling;
        if (table == null || table->SetDistance == null) return false;
        var guid = vfx.Guid;
        return guid != Guid.Empty && table->SetDistance(mod.Owner, &guid, min, max) == VfxNative.Ok;
    }

    /// <summary>Releases this mod's hold. The previous hold or the game's pair returns on the next frame. Since 1.0.</summary>
    [AnyThread, MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static bool ClearDrawDistance(VfxId vfx)
    {
        if (!ModContext.TryCaller("Vfx.ClearDrawDistance", Assembly.GetCallingAssembly(), out var mod) || mod is null) return false;
        var table = VfxNative.Culling;
        if (table == null || table->ClearDistance == null) return false;
        var guid = vfx.Guid;
        return guid != Guid.Empty && table->ClearDistance(mod.Owner, &guid) == VfxNative.Ok;
    }
}

internal static unsafe partial class VfxNative
{
    [StructLayout(LayoutKind.Sequential)]
    public struct CullingInfo
    {
        public uint Size, Held, Own;
        public VfxDistance Game, Shown, Wanted, Mine;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct CullingTable
    {
        public UsageTable Usage;
        public delegate* unmanaged[Cdecl]<ulong, Guid*, CullingInfo*, int> ReadDistance;
        public delegate* unmanaged[Cdecl]<ulong, Guid*, float, float, int> SetDistance;
        public delegate* unmanaged[Cdecl]<ulong, Guid*, int> ClearDistance;
    }

    public static CullingTable* Culling
    {
        get
        {
            var t = T;
            return t != null && t->Header.Size >= sizeof(CullingTable) ? (CullingTable*)t : null;
        }
    }
}
