// SPDX-License-Identifier: MIT
// How the world map looks (since 1.0; kiln#453 points 6 to 8): the colour and opacity of the layer the game draws over the
// unexplored area, and a tint for the player arrows. kiln.map changes them inside the game's own draw of the map screen
// (native/core/src/services/ui_map_look.cpp); a map canvas keeps the game's look. The public contract is
// docs/kiln/services/map.md "The unexplored area's look" and "Player arrows". Testable: MapCanvasNative.TableOverride.
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Kiln;

/// <summary>How the world map shows the unexplored area (<see cref="MapFog.SetLook"/>). A value left out (null) stays the
/// game's or another mod's. Since 1.0.</summary>
/// <param name="Color">Its colour (the alpha is not used: that is <paramref name="Opacity"/>), or null. The game's is a
/// dark grey (<see cref="MapFog.GameLook"/>).</param>
/// <param name="Opacity">From 0 (the terrain shows everywhere) to 1 (the game's), or null.</param>
public sealed record MapFogLook(Color? Color = null, float? Opacity = null);

/// <summary>A tint for the world map's player arrows (<see cref="Map.TintPlayerArrows"/>): the game's picture times this
/// colour, so white is the game's own look and an alpha below 255 makes the arrow see-through. Null leaves that arrow as it
/// is. Since 1.0.</summary>
/// <param name="Own">This player's arrow, or null.</param>
/// <param name="Others">The other players' arrows, all of them, or null.</param>
public sealed record MapArrowTint(Color? Own = null, Color? Others = null);

public static partial class Map
{
    /// <summary><see cref="TintPlayerArrows"/> works on this client and game version (capability <c>map.arrow_tint</c>).
    /// <see cref="PlayerArrowTintUnavailableReason"/> says why not. Since 1.0.</summary>
    [AnyThread, CapabilityGuard("map.arrow_tint")]
    public static bool PlayerArrowTintAvailable => MapLookRuntime.Can(MapHoldNative.LookOwnArrow, out _);

    /// <summary>Why <see cref="PlayerArrowTintAvailable"/> is false, in plain words; "" when it is true. Since 1.0.</summary>
    [AnyThread]
    public static string PlayerArrowTintUnavailableReason => MapLookRuntime.Can(MapHoldNative.LookOwnArrow, out var why) ? "" : why;

    /// <summary>Tints the player arrows on the world map until the handle is disposed or the mod unloads. The newest tint
    /// shows, for this player's arrow and for the others' each on its own. Any thread. Since 1.0.</summary>
    /// <param name="tint">The tint: at least one of its two colours.</param>
    /// <returns>Dispose it to take the tint away.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="tint"/> is null.</exception>
    /// <exception cref="ArgumentException">Both colours are null.</exception>
    /// <exception cref="KilnUnavailableException">Tints do not work here (<see cref="PlayerArrowTintAvailable"/>).</exception>
    /// <seealso cref="PlayerArrowTint"/>
    [AnyThread, RequiresCapability("map.arrow_tint")]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static IDisposable TintPlayerArrows(MapArrowTint tint)
    {
        ArgumentNullException.ThrowIfNull(tint);
        if (tint.Own is null && tint.Others is null) throw new ArgumentException("a tint needs at least one colour", nameof(tint));
        var late = !ModContext.TryCallerOrRetired("Map.TintPlayerArrows", Assembly.GetCallingAssembly(), out var mod);
        return MapLookRuntime.Set(MapLookRuntime.Of(tint), MapCaps.ArrowTint, "Map.TintPlayerArrows", mod, late);
    }

    /// <summary>The tint the player arrows have now, every mod's together (white: the game's own look), or null where tints do
    /// not work (<see cref="PlayerArrowTintAvailable"/>). Since 1.0.</summary>
    /// <seealso cref="TintPlayerArrows"/>
    [AnyThread]
    public static MapArrowTint? PlayerArrowTint => MapLookRuntime.ArrowTint();
}

/// <summary>One look a mod set.</summary>
internal sealed class MapLook(ModContext? mod, string api) : IDisposable
{
    internal readonly object Gate = new();
    private bool _disposed;

    internal ModContext? Mod { get; } = mod;
    internal ulong Handle { get; set; }  // kiln.map's, 0 when there is none

    public void Dispose() => MapLookRuntime.Remove(this);

    public override string ToString() => api;

    internal bool MarkGone()
    {
        lock (Gate)
        {
            if (_disposed) return false;
            return _disposed = true;
        }
    }
}

internal static unsafe class MapLookRuntime
{
    private static readonly MapModItems<MapLook> Mine = new(Remove, "map look", "MapFog.SetLook");

    private static bool Read(out MapHoldNative.LookInfo info, out string why)
    {
        info = default;
        why = MapHoldNative.Missing("map looks");
        if (why.Length > 0) return false;
        MapHoldNative.LookInfo i = default;
        i.Size = (uint)sizeof(MapHoldNative.LookInfo);
        var rc = MapHoldNative.T->ReadLook(0, &i);
        info = i;
        if (rc != MapNative.Ok) why = $"kiln.map's looks answered {rc}";
        return rc == MapNative.Ok;
    }

    /// <summary>All of <paramref name="parts"/> work here; else why not.</summary>
    internal static bool Can(uint parts, out string why)
    {
        if (!Read(out var i, out why)) return false;
        if ((i.Available & parts) == parts) return true;
        why = MapNative.TextOf(i.Reason, MapNative.ReasonBytes) is { Length: > 0 } r ? r : "this part of the map's look is off";
        return false;
    }

    internal static MapHoldNative.Look Of(MapFogLook look)
    {
        var l = new MapHoldNative.Look { Size = (uint)sizeof(MapHoldNative.Look) };
        if (look.Color is { } c)
        {
            l.Flags |= MapHoldNative.LookFogColour;
            (l.FogRed, l.FogGreen, l.FogBlue) = (c.R / 255f, c.G / 255f, c.B / 255f);
        }
        if (look.Opacity is { } o)
        {
            l.Flags |= MapHoldNative.LookFogOpacity;
            l.FogOpacity = o;
        }
        return l;
    }

    internal static MapHoldNative.Look Of(MapArrowTint tint)
    {
        var l = new MapHoldNative.Look { Size = (uint)sizeof(MapHoldNative.Look) };
        if (tint.Own is { } own) (l.Flags, l.OwnArrow) = (l.Flags | MapHoldNative.LookOwnArrow, Packed(own));
        if (tint.Others is { } others) (l.Flags, l.OtherArrows) = (l.Flags | MapHoldNative.LookOtherArrows, Packed(others));
        return l;
    }

    // the map's draw keeps red in the low byte and alpha in the high one
    private static uint Packed(Color c) => c.R | ((uint)c.G << 8) | ((uint)c.B << 16) | ((uint)c.A << 24);

    private static Color Unpacked(uint v) => new((byte)v, (byte)(v >> 8), (byte)(v >> 16), (byte)(v >> 24));

    private static byte Channel(float v) => (byte)Math.Clamp(MathF.Round(v * 255f), 0f, 255f);

    internal static MapFogLook? FogLook() =>
        Read(out var i, out _) && (i.Available & (MapHoldNative.LookFogColour | MapHoldNative.LookFogOpacity)) != 0
            ? new MapFogLook(new Color(Channel(i.Look.FogRed), Channel(i.Look.FogGreen), Channel(i.Look.FogBlue)), i.Look.FogOpacity)
            : null;

    internal static MapArrowTint? ArrowTint() =>
        Read(out var i, out _) && (i.Available & (MapHoldNative.LookOwnArrow | MapHoldNative.LookOtherArrows)) != 0
            ? new MapArrowTint(Unpacked(i.Look.OwnArrow), Unpacked(i.Look.OtherArrows))
            : null;

    internal static MapLook Set(MapHoldNative.Look look, string cap, string api, ModContext? mod, bool late)
    {
        var item = new MapLook(mod, api);
        MapLook Nothing(string why)
        {
            item.MarkGone();
            if (why.Length > 0) MapCalls.Log(LogLevel.Warn, $"{api} does nothing because {why}");
            return item;
        }

        if (late || (mod is { Alive: false } && ModContext.LateCall(api, mod))) return Nothing("");  // logged already
        if (!Can(look.Flags, out var off)) throw new KilnUnavailableException(cap, off);
        var owner = MapCanvasNative.OwnerOf(mod);
        if (owner == 0) return Nothing("it has no native owner (called outside a mod)");
        int rc;
        lock (item.Gate)
        {
            ulong handle = 0;
            rc = MapHoldNative.T->LookSet(owner, &look, &handle);
            if (rc == MapNative.Ok) item.Handle = handle;
        }
        switch (rc)
        {
            case MapNative.Ok when item.Handle != 0:
                Mine.Watch(mod, item);
                return item;
            case MapNative.InvalidArgument: throw new ArgumentException($"kiln.map refused the values of {api}");
            case MapNative.Revoked: return Nothing("");
            default: throw new KilnUnavailableException(cap, Can(look.Flags, out var why) ? $"kiln.map answered {rc}" : why);
        }
    }

    internal static void Remove(MapLook item)
    {
        var rc = MapNative.Ok;
        lock (item.Gate)
        {
            if (!item.MarkGone()) return;
            var h = item.Handle;
            item.Handle = 0;
            var t = MapHoldNative.T;
            if (h != 0 && t != null) rc = t->LookRemove(h);
        }
        Mine.Forget(item.Mod, item);
        if (rc != MapNative.Ok && rc != MapNative.NotFound) MapCalls.Log(LogLevel.Warn, $"ending {item} answered {rc}");
    }

    internal static void ResetForTests() => Mine.Clear();
}
