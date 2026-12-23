// SPDX-License-Identifier: MIT
// The size of the player's own map pins (GitHub issue 330): a multiple of the game's size for the pins the player placed.
// Wraps kiln.markers.map v4 (native/core/abi/services/kiln_markers_map.h, kiln-markers.dll), which hooks the game's map
// pin draw. After Worst Map (GreeneyeDS, worst-map-mod-enshrouded, MIT). Nothing is stored. Testable: MapPinSizeCalls.
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Kiln;

/// <summary>The size of the player's own pins on this client's world map: the pins the player placed. Kiln's markers and
/// the game's own markers keep their size, also the ones that use a pin's icon. A mod that puts its own dots on the map
/// can make the player's pins small while they are on. Nothing is saved: a size goes with its handle, its mod or the game
/// session. Since 1.0.0.</summary>
/// <remarks>
/// <para>Experimental (KILNX002): not yet seen in a game.</para>
/// <para>The pin's hover and click area does not follow the drawn size.</para>
/// <para>Capability: <c>markers.map_pin_size</c> (<see cref="Available"/>: kiln-markers' hook on the game's map pin draw,
/// on measured game builds). After Worst Map (GreeneyeDS, worst-map-mod-enshrouded, MIT).</para>
/// </remarks>
[ClientOnly]
[System.Diagnostics.CodeAnalysis.Experimental("KILNX002", UrlFormat = "https://github.com/frostdev-ops/kiln/blob/main/docs/kiln/modding/analyzers.md#kilnx002")]
public static class MapPinSize
{
    /// <summary><see cref="SetScale"/> works here (capability <c>markers.map_pin_size</c>).</summary>
    [AnyThread, CapabilityGuard("markers.map_pin_size")]
    public static bool Available => MapPinSizeCalls.Can(out _);

    /// <summary>Why the pins' size cannot be changed here ("" when it can).</summary>
    [AnyThread]
    public static string UnavailableReason => MapPinSizeCalls.Can(out var why) ? "" : why;

    /// <summary>The scale in force, of whichever mod set it: a multiple of the game's size. 1 is the game's size, also
    /// where <see cref="Available"/> is false. Any thread.</summary>
    [AnyThread]
    public static double Scale => MapPinSizeCalls.Scale();

    /// <summary>Sets this mod's size for the player's own pins, in place of one it set before, until the handle is disposed
    /// or the mod unloads. With several mods the newest set scale counts; when it goes, the one before comes back, else
    /// the game's size. Any thread; the next drawing of the map has it.</summary>
    /// <param name="scale">A multiple of the game's size: 0.5 draws the pins half as large, 1 as the game does.</param>
    /// <returns>Dispose it to drop this mod's size (if it is still this mod's newest).</returns>
    /// <exception cref="ArgumentException"><paramref name="scale"/> is not a finite number above 0 that fits in a float.</exception>
    /// <exception cref="KilnUnavailableException"><c>markers.map_pin_size</c> is off here (see
    /// <see cref="UnavailableReason"/>).</exception>
    /// <seealso cref="Scale"/>
    [AnyThread, RequiresCapability("markers.map_pin_size")]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]  // GetCallingAssembly: the mod whose size this is
    public static IDisposable SetScale(double scale)
    {
        // the game draws with a float: a number outside what it holds is no size either
        if (!double.IsFinite(scale) || !(scale > 0) || !float.IsFinite((float)scale) || !((float)scale > 0))
            throw new ArgumentException("a finite number above 0 that fits in a float", nameof(scale));
        // a late call changes nothing; a live mod's own thread is that mod's, so its unload drops the size
        var late = !ModContext.TryCallerOrRetired("MapPinSize.SetScale", Assembly.GetCallingAssembly(), out var mod);
        return MapPinSizeCalls.Set(scale, mod, late);
    }
}

internal static unsafe class MapPinSizeCalls
{
    public const string Cap = "markers.map_pin_size";

    /// <summary>Tests: the capability's state instead of the registry's.</summary>
    internal static Func<(bool On, string Why)>? CapOverride;

    /// <summary>Tests: set_pin_scale (owner, scale) -> rc and pin_scale -> the scale in force.</summary>
    internal static Func<ulong, double, int>? SetOverride;
    internal static Func<double>? ScaleOverride;

    private static readonly object Lock = new();
    private static readonly Dictionary<ulong, object> Newest = new();
    private static readonly HashSet<ModContext> Watched = new();
    private static ulong _owner;

    private static void Retire(ModContext mod)
    {
        lock (Lock)
        {
            Watched.Remove(mod);
            if (mod.Owner != 0) Newest.Remove(mod.Owner);
        }
    }

    internal static bool Can(out string why)
    {
        if (CapOverride is { } o)
        {
            (var on, why) = o();
            return on;
        }
        if (!(MapRuntime.IsClientOverride?.Invoke() ?? (Client.Available && Client.IsClient)))
        {
            why = "the map's pins are a game client's";
            return false;
        }
        if (MapNative.M4 == null)
        {
            why = MapNative.Markers == null ? "kiln.markers.map is not here (no kiln-markers.dll)" : "this kiln-markers.dll's kiln.markers.map is older than v4 (1.0)";
            return false;
        }
        if (Capabilities.Is(Cap))
        {
            why = "";
            return true;
        }
        why = Capabilities.Why(Cap) is { Length: > 0 } w ? w : $"{Cap} is off";
        return false;
    }

    internal static double Scale()
    {
        if (!Can(out _)) return 1;
        if (ScaleOverride is { } o) return o();
        var t = MapNative.M4;
        double scale = 1;
        return t != null && t->PinScale(&scale) == MapNative.Ok ? scale : 1;
    }

    private static ulong Own()
    {
        if (_owner == 0) _owner = Backend.Current.OwnerCreate("kiln.map");
        return _owner;
    }

    /// <summary>What a late call's size answers: disposing it does nothing.</summary>
    private sealed class Nothing : IDisposable
    {
        internal static readonly Nothing Handle = new();

        public void Dispose() { }
    }

    internal static IDisposable Set(double scale, ModContext? mod, bool late)
    {
        const string api = "MapPinSize.SetScale";
        lock (Lock)
        {
            if (!Can(out var why)) throw new KilnUnavailableException(Cap, why);
            if (late) return Nothing.Handle;
            if (mod is { Alive: false } || (mod is not null && !Watched.Contains(mod) && !mod.TryOnRetiring(() => Retire(mod))))
            {
                // the retired instance's own call; a mod that went since its lookup, on a thread of its own, changes nothing
                if (ModContext.RunsHere(mod)) throw new KilnUnavailableException(Cap, "the mod is unloading");
                ModContext.LateCall(api, mod);
                return Nothing.Handle;
            }
            if (mod is not null) Watched.Add(mod);
            // the mod's own native owner (retired at its unload: kiln-markers drops its size), else Kiln.Map's
            var owner = mod is { Owner: not 0 } ? mod.Owner : Own();
            var rc = Call(owner, scale);
            switch (rc)
            {
                case MapNative.Ok: break;
                case MapNative.InvalidArgument: throw new ArgumentException("kiln-markers refused the scale", nameof(scale));
                case MapNative.Revoked:
                    // the mod went between the check above and the call
                    if (mod is { Gone: true } && ModContext.LateCall(api, mod)) return Nothing.Handle;
                    throw new KilnUnavailableException(Cap, "the mod is unloading");
                default: throw new KilnUnavailableException(Cap, Can(out var w) ? $"kiln-markers answered {rc}" : w);
            }
            var h = new Handle(owner);
            Newest[owner] = h;
            return h;
        }
    }

    private static int Call(ulong owner, double scale)
    {
        if (SetOverride is { } o) return o(owner, scale);
        var t = MapNative.M4;
        return t == null ? MapNative.Unavailable : t->SetPinScale(owner, scale);
    }

    private sealed class Handle(ulong owner) : IDisposable
    {
        private int _done;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) != 0) return;
            lock (Lock)
            {
                if (!Newest.TryGetValue(owner, out var h) || !ReferenceEquals(h, this)) return;  // a newer size replaced this one
                Newest.Remove(owner);
                try
                {
                    if (Call(owner, 0) is var rc && rc != MapNative.Ok && rc != MapNative.Revoked)
                        MapCalls.Log(LogLevel.Warn, $"dropping the map pins' size answered {rc}");
                }
                catch (Exception e)
                {
                    MapCalls.Log(LogLevel.Warn, $"dropping the map pins' size failed: {e.Message}");
                }
            }
        }
    }

    internal static void ResetForTests()
    {
        lock (Lock)
        {
            Newest.Clear();
            Watched.Clear();
        }
        CapOverride = null;
        SetOverride = null;
        ScaleOverride = null;
    }
}
