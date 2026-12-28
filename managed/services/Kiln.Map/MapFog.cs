// SPDX-License-Identifier: MIT
// The explored map (the game's fog of war) and the map's zoom steps (0.2.0-dev.32.13, lane gel-native-map): wraps kiln.map
// v3 (native/core/abi/services/kiln_map.h). Guided by Worst Map (GreeneyeDS, worst-map-mod-enshrouded, MIT): its fog
// reader, its discover-range scale, its reveal round the player and its sliding zoom window; Kiln's are mechanisms a mod
// drives, not Worst Map's features. The explored map is the player's progress, kept with the character on this client:
// a read changes nothing, a reveal is permanent (docs/kiln/services/map.md, "The explored map").
// Testable: MapFogCalls' overrides, MapControl.MainThreadOverride, MapRuntime.IsClientOverride.
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>Why a <see cref="MapFog.Reveal"/> did nothing. Since 0.2.0-dev.32.13.</summary>
public enum MapFogRefusal
{
    /// <summary>Not refused: the game painted the disc.</summary>
    None = 0,

    /// <summary>Not available on this game build or Kiln (<see cref="MapFog.UnavailableReason"/>), or it went off after a
    /// fault.</summary>
    Unavailable = 1,

    /// <summary>No explored map now: no client world (the main menu, loading).</summary>
    NotInWorld = 2,

    /// <summary>The client session changed before the game painted it (another world, or back to the main menu).</summary>
    StaleSession = 3,

    /// <summary>The game's discover did not run in Kiln's wait (10 seconds: the game paused or the player not spawned).</summary>
    NotSeen = 4,

    /// <summary>Called on a dedicated server: the explored map is a game client's.</summary>
    NotOnClient = 5,

    /// <summary>Called off the game's main thread (use a mod tick, <c>Client.Post</c> or a map callback).</summary>
    WrongThread = 6,

    /// <summary>Kiln's limit of open reveals (256, every mod together) is reached: try again when one ended.</summary>
    QueueFull = 7,
}

/// <summary>The end of a <see cref="MapFog.Reveal"/>: painted, or refused with the reason (nothing was painted then). Since
/// 0.2.0-dev.32.13.</summary>
/// <param name="Refusal"><see cref="MapFogRefusal.None"/> when the game painted the disc.</param>
/// <param name="Message">What happened, or why not, in words (never null).</param>
public sealed record MapFogRevealResult(MapFogRefusal Refusal, string Message)
{
    /// <summary>The game painted the disc.</summary>
    public bool Ok => Refusal == MapFogRefusal.None;

    /// <summary>Why not (the message, else the refusal), or null when it was painted.</summary>
    public string? Reason => Ok ? null : Message.Length > 0 ? Message : Refusal.ToString();

    /// <inheritdoc/>
    public override string ToString() => Ok ? $"revealed ({Message})" : $"not revealed: {Refusal} ({Reason})";
}

/// <summary>The explored map's grid: square texels of <see cref="TexelMetres"/>, <see cref="Width"/> east by
/// <see cref="Height"/> south, row 0 at the map's north edge (as the map shows it). The game paints, uploads and saves it in
/// tiles of <see cref="TileTexels"/> by <see cref="TileTexels"/> texels. Since 0.2.0-dev.32.13.</summary>
/// <param name="Session">The client session it is of.</param>
/// <param name="TexelMetres">Metres a texel's side.</param>
/// <param name="WorldDepth">Metres the map covers north: row 0's north edge is at Z = this.</param>
/// <param name="Width">Texels east (columns).</param>
/// <param name="Height">Texels south (rows).</param>
/// <param name="TileTexels">Texels a tile's side.</param>
public sealed record MapFogGrid(ulong Session, double TexelMetres, double WorldDepth, int Width, int Height, int TileTexels)
{
    /// <summary>The texel a world position lies in (it may be outside the grid: see <see cref="Contains"/>).</summary>
    public (int Column, int Row) TexelOf(WorldPosition position) =>
        ((int)Math.Floor(position.X / TexelMetres), (int)Math.Floor((WorldDepth - position.Z) / TexelMetres));

    /// <summary>The world position at the middle of a texel (height 0).</summary>
    public WorldPosition CenterOf(int column, int row) =>
        new((column + 0.5) * TexelMetres, 0, WorldDepth - (row + 0.5) * TexelMetres);

    /// <summary>The texel is on the grid.</summary>
    public bool Contains(int column, int row) => column >= 0 && row >= 0 && column < Width && row < Height;
}

/// <summary>A copy of the explored map (or of a part of it) at one moment: one byte a texel, 0 unexplored to 255 explored
/// (the game paints soft edges). Immutable. Since 0.2.0-dev.32.13.</summary>
public sealed class MapFogMask
{
    private readonly byte[] _texels;

    internal MapFogMask(MapFogGrid grid, int column, int row, int width, int height, byte[] texels)
    {
        Grid = grid;
        Column = column;
        Row = row;
        Width = width;
        Height = height;
        _texels = texels;
    }

    /// <summary>The value at or above which <see cref="IsExplored(WorldPosition, byte)"/> counts a texel explored by default
    /// (a quarter: Worst Map's choice for its minimap; the game's own map draws the soft edge between).</summary>
    public const byte ExploredThreshold = 64;

    /// <summary>The grid it is of.</summary>
    public MapFogGrid Grid { get; }

    /// <summary>The grid column of this copy's first column.</summary>
    public int Column { get; }

    /// <summary>The grid row of this copy's first row.</summary>
    public int Row { get; }

    /// <summary>Columns in this copy.</summary>
    public int Width { get; }

    /// <summary>Rows in this copy.</summary>
    public int Height { get; }

    /// <summary>The texels, row by row (north first), <see cref="Width"/> bytes a row. Texels off the grid are 0.</summary>
    public ReadOnlySpan<byte> Texels => _texels;

    /// <summary>The texel at a grid column and row; 0 outside this copy.</summary>
    public byte this[int column, int row]
    {
        get
        {
            int c = column - Column, r = row - Row;
            return c >= 0 && r >= 0 && c < Width && r < Height ? _texels[r * Width + c] : (byte)0;
        }
    }

    /// <summary>The texel under a world position (0 outside this copy).</summary>
    public byte ValueAt(WorldPosition position)
    {
        var (c, r) = Grid.TexelOf(position);
        return this[c, r];
    }

    /// <summary>The texel under a world position is at least <paramref name="threshold"/> (default
    /// <see cref="ExploredThreshold"/>).</summary>
    public bool IsExplored(WorldPosition position, byte threshold = ExploredThreshold) => ValueAt(position) >= threshold;

    /// <summary>The share of this copy's texels at least <paramref name="threshold"/>, from 0 to 1.</summary>
    public double ExploredFraction(byte threshold = ExploredThreshold)
    {
        if (_texels.Length == 0) return 0;
        var n = 0;
        foreach (var b in _texels)
            if (b >= threshold) n++;
        return (double)n / _texels.Length;
    }
}

/// <summary>The explored map (the game's fog of war) on this client: read it, reveal a disc of it, and scale the range the
/// game reveals round the player. Since 0.2.0-dev.32.13.</summary>
/// <remarks>
/// <para><b>Progress data.</b> The explored map is the player's progress: the game paints it round the local player and
/// saves it with the character on this client. There is no server copy: a dedicated server has no explored map and no
/// server decides what a client has explored, so these calls work only on a game client and act on that player's
/// character. <see cref="Read()"/> changes nothing. <see cref="Reveal"/> and <see cref="ScaleDiscoveryRange"/> change
/// the saved progress for good (the game has no un-explore): a mod should reveal only what its player chose to, and say so
/// in its description. Every reveal is logged in kiln.log with the mod that asked.</para>
/// <para>Capabilities: <c>map.fog</c> (<see cref="CanRead"/>) and <c>map.fog.reveal</c> (<see cref="CanReveal"/>), sigdb
/// features with their measured game builds; without them the game's own explored map works as without Kiln.</para>
/// <para>Guided by Worst Map (GreeneyeDS, worst-map-mod-enshrouded, MIT).</para>
/// </remarks>
[ClientOnly]
public static class MapFog
{
    /// <summary>The largest <see cref="Reveal"/> radius in metres (one disc, one call of the game's discover; a larger area
    /// is several reveals).</summary>
    public const double MaxRevealRadius = MapNative.RevealRadiusMax;

    /// <summary>The smallest <see cref="ScaleDiscoveryRange"/> scale.</summary>
    public const float MinRangeScale = MapNative.FogRangeMin;

    /// <summary>The largest <see cref="ScaleDiscoveryRange"/> scale.</summary>
    public const float MaxRangeScale = MapNative.FogRangeMax;

    /// <summary>The largest side of one <see cref="Read(int, int, int, int)"/>, in texels.</summary>
    public const int MaxReadSide = 4096;

    /// <summary>The explored map can be read here (capability <c>map.fog</c>).</summary>
    [AnyThread, CapabilityGuard("map.fog")]
    public static bool CanRead => MapFogCalls.Info(out _) is { } f && (f.Flags & MapNative.FogReadOn) != 0;

    /// <summary><see cref="Reveal"/> and <see cref="ScaleDiscoveryRange"/> work here (capability
    /// <c>map.fog.reveal</c>).</summary>
    [AnyThread, CapabilityGuard("map.fog.reveal")]
    public static bool CanReveal => MapFogCalls.Info(out _) is { } f && (f.Flags & MapNative.FogRevealOn) != 0;

    /// <summary>Why reading or revealing is not available here ("" when both are).</summary>
    [AnyThread]
    public static string UnavailableReason => MapFogCalls.Info(out var why) is { } f
        ? (f.Flags & (MapNative.FogReadOn | MapNative.FogRevealOn)) == (MapNative.FogReadOn | MapNative.FogRevealOn) ? "" : f.Reason
        : why;

    /// <summary>The explored map's grid now, or null without a client world (the main menu, loading) or where it is not
    /// read (<see cref="CanRead"/>).</summary>
    [AnyThread]
    public static MapFogGrid? Grid => MapFogCalls.Info(out _) is { Present: true } f ? f.Grid : null;

    /// <summary>The unrounded explored-map extent, X east and Y north in metres, or null before a current-session
    /// native extent is captured. Unlike the allocated texel grid, excludes tile padding. Since mod API 0.2.47.</summary>
    [AnyThread]
    public static unsafe System.Numerics.Vector2? WorldExtent => MapNative.ReadFogExtentFrom(MapNative.T);


    /// <summary>The scale of the game's discovery range in force (1: the game's own; see
    /// <see cref="ScaleDiscoveryRange"/>).</summary>
    [AnyThread]
    public static float DiscoveryRangeScale => MapFogCalls.Info(out _) is { } f ? f.RangeScale : 1f;

    /// <summary>A copy of the whole explored map now (a few hundred KB at most), or null without a client world. On the
    /// game's main thread (a mod tick, <c>Client.Post</c>, a map callback).</summary>
    /// <exception cref="KilnUnavailableException"><c>map.fog</c> is off here (<see cref="UnavailableReason"/>), or the
    /// read faulted (it is off for the session then).</exception>
    /// <exception cref="InvalidOperationException">Not on the game's main thread.</exception>
    [ClientMainThread, RequiresCapability("map.fog")]
    public static MapFogMask? Read() =>
        MapFogCalls.Info(out _) is { Present: true } f && f.Grid.Width > 0 && f.Grid.Height > 0
            ? Read(0, 0, Math.Min(f.Grid.Width, MaxReadSide), Math.Min(f.Grid.Height, MaxReadSide))
            : ReadCheck();

    /// <summary>A copy of the square of the explored map round a disc (the texels it touches), or null without a client
    /// world. On the game's main thread.</summary>
    /// <exception cref="ArgumentException"><paramref name="center"/>'s X or Z is not finite, or
    /// <paramref name="radius"/> is not a positive finite number.</exception>
    /// <exception cref="KilnUnavailableException">As <see cref="Read()"/>.</exception>
    /// <exception cref="InvalidOperationException">Not on the game's main thread.</exception>
    [ClientMainThread, RequiresCapability("map.fog")]
    public static MapFogMask? Read(WorldPosition center, double radius)
    {
        CheckCenter(center);
        if (!double.IsFinite(radius) || radius <= 0)
            throw new ArgumentOutOfRangeException(nameof(radius), radius, "a positive number of metres");
        if (MapFogCalls.Info(out _) is not { Present: true } f) return ReadCheck();
        var g = f.Grid;
        var (c0, r0) = g.TexelOf(new WorldPosition(center.X - radius, 0, center.Z + radius));
        var (c1, r1) = g.TexelOf(new WorldPosition(center.X + radius, 0, center.Z - radius));
        c0 = Math.Clamp(c0, 0, g.Width - 1);
        r0 = Math.Clamp(r0, 0, g.Height - 1);
        c1 = Math.Clamp(c1, 0, g.Width - 1);
        r1 = Math.Clamp(r1, 0, g.Height - 1);
        return Read(c0, r0, Math.Min(c1 - c0 + 1, MaxReadSide), Math.Min(r1 - r0 + 1, MaxReadSide));
    }

    /// <summary>A copy of the texels of columns [<paramref name="column"/>, + <paramref name="width"/>) and rows
    /// [<paramref name="row"/>, + <paramref name="height"/>) of <see cref="Grid"/> (texels off the grid read 0), or null
    /// without a client world. On the game's main thread.</summary>
    /// <exception cref="ArgumentOutOfRangeException">A negative column or row, or a width or height not in 1 ..
    /// <see cref="MaxReadSide"/>.</exception>
    /// <exception cref="KilnUnavailableException">As <see cref="Read()"/>.</exception>
    /// <exception cref="InvalidOperationException">Not on the game's main thread.</exception>
    [ClientMainThread, RequiresCapability("map.fog")]
    public static MapFogMask? Read(int column, int row, int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(column);
        ArgumentOutOfRangeException.ThrowIfNegative(row);
        if (width is < 1 or > MaxReadSide) throw new ArgumentOutOfRangeException(nameof(width), width, $"1 to {MaxReadSide}");
        if (height is < 1 or > MaxReadSide) throw new ArgumentOutOfRangeException(nameof(height), height, $"1 to {MaxReadSide}");
        var info = MapFogCalls.Info(out var why);
        if (info is null || (info.Flags & MapNative.FogReadOn) == 0)
            throw new KilnUnavailableException(MapFogCalls.ReadCap, info?.Reason is { Length: > 0 } r ? r : why);
        var bytes = new byte[width * height];
        var rc = MapFogCalls.ReadTexels((uint)column, (uint)row, (uint)width, (uint)height, bytes);
        return rc switch
        {
            MapNative.Ok when info.Present => new MapFogMask(info.Grid, column, row, width, height, bytes),
            MapNative.Ok or MapNative.NotFound => null,
            MapNative.WrongThread => throw new InvalidOperationException(
                "MapFog.Read runs on the game's main thread (a mod tick, Client.Post or a map callback)"),
            MapNative.Internal => throw new KilnUnavailableException(MapFogCalls.ReadCap,
                "reading the explored map faulted: it is off for this session (kiln.log says why)"),
            _ => throw new KilnUnavailableException(MapFogCalls.ReadCap, MapFogCalls.Info(out var w)?.Reason is { Length: > 0 } t ? t : w),
        };
    }

    /// <summary>Reveals a disc of the explored map with the game's own discover, as the player walking there would: the
    /// player's progress, saved with the character and never undone (see the remarks of <see cref="MapFog"/>). Kiln calls
    /// the game's discover after the game's own call of the next client step (one reveal a step, so the game uploads few
    /// tiles a frame); the task completes on the game's main thread after the UI frame that ended it. Logged in kiln.log
    /// with the mod that asked. On the game's main thread.</summary>
    /// <param name="center">The disc's centre (<see cref="WorldPosition.Y"/> is not used).</param>
    /// <param name="radius">Metres, more than 0 and at most <see cref="MaxRevealRadius"/>.</param>
    /// <exception cref="ArgumentException"><paramref name="center"/>'s X or Z is not finite, or
    /// <paramref name="radius"/> is out of range.</exception>
    [ClientOnly]
    public static Task<MapFogRevealResult> Reveal(WorldPosition center, double radius)
    {
        CheckCenter(center);
        if (!double.IsFinite(radius) || radius <= 0 || radius > MaxRevealRadius)
            throw new ArgumentOutOfRangeException(nameof(radius), radius, $"more than 0 and at most {MaxRevealRadius} metres");
        return MapFogCalls.Reveal(center, radius);
    }

    /// <summary>Scales the range the game reveals round the local player at each step (the game's own discovery range
    /// times <paramref name="scale"/>) until the handle is disposed or the mod unloads. One scale per mod (a new call
    /// replaces the mod's earlier one); the newest mod's scale wins. What it reveals stays revealed (see the remarks of
    /// <see cref="MapFog"/>). Any thread.</summary>
    /// <param name="scale"><see cref="MinRangeScale"/> to <see cref="MaxRangeScale"/>; 1 is the game's own range.</param>
    /// <returns>Dispose it to give the game's own range back (if it is still this mod's newest scale).</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="scale"/> is out of range or not finite.</exception>
    /// <exception cref="KilnUnavailableException"><c>map.fog.reveal</c> is off here.</exception>
    [AnyThread, RequiresCapability("map.fog.reveal")]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static IDisposable ScaleDiscoveryRange(float scale)
    {
        if (!float.IsFinite(scale) || scale < MinRangeScale || scale > MaxRangeScale)
            throw new ArgumentOutOfRangeException(nameof(scale), scale, $"{MinRangeScale} to {MaxRangeScale} (1: the game's own range)");
        // a late call sets nothing; a live mod's own thread is that mod's, so its unload gives the range back
        var late = !ModContext.TryCallerOrRetired("MapFog.ScaleDiscoveryRange", Assembly.GetCallingAssembly(), out var mod);
        return MapFogCalls.SetRange(scale, mod, late);
    }

    /// <summary><see cref="SetLook"/> works on this client and game version (capability <c>map.fog_look</c>).
    /// <see cref="SetLookUnavailableReason"/> says why not. Since 1.0.</summary>
    [AnyThread, CapabilityGuard("map.fog_look")]
    public static bool CanSetLook => MapLookRuntime.Can(MapHoldNative.LookFogColour | MapHoldNative.LookFogOpacity, out _);

    /// <summary>Why <see cref="CanSetLook"/> is false, in plain words; "" when it is true. Since 1.0.</summary>
    [AnyThread]
    public static string SetLookUnavailableReason =>
        MapLookRuntime.Can(MapHoldNative.LookFogColour | MapHoldNative.LookFogOpacity, out var why) ? "" : why;

    /// <summary>How the game itself shows the unexplored area: a dark grey, fully opaque. Since 1.0.</summary>
    // kiln-game-value: kept: the grey of ui/MapFogColour (sigdb map/fog.grey, checked by map_hold_look_sigdb_test.py)
    public static MapFogLook GameLook { get; } = new(new Color(43, 43, 43), 1f);

    /// <summary>Changes how the world map shows the unexplored area, until the handle is disposed or the mod unloads: only the
    /// picture, never what the player has explored (<see cref="Reveal"/> does that). The newest look shows, its colour and its
    /// opacity each on its own. Map canvases keep the game's look. Any thread. Since 1.0.</summary>
    /// <param name="look">The colour, the opacity or both.</param>
    /// <returns>Dispose it to take the look away.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="look"/> is null.</exception>
    /// <exception cref="ArgumentException">Neither a colour nor an opacity, or an opacity outside 0 to 1.</exception>
    /// <exception cref="KilnUnavailableException">Looks do not work here (<see cref="CanSetLook"/>).</exception>
    /// <seealso cref="Look"/>
    [AnyThread, RequiresCapability("map.fog_look")]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static IDisposable SetLook(MapFogLook look)
    {
        ArgumentNullException.ThrowIfNull(look);
        if (look.Color is null && look.Opacity is null) throw new ArgumentException("a look needs a colour or an opacity", nameof(look));
        if (look.Opacity is { } o && !(o >= 0f && o <= 1f)) throw new ArgumentException("the opacity must be from 0 to 1", nameof(look));
        var late = !ModContext.TryCallerOrRetired("MapFog.SetLook", Assembly.GetCallingAssembly(), out var mod);
        return MapLookRuntime.Set(MapLookRuntime.Of(look), MapCaps.FogLook, "MapFog.SetLook", mod, late);
    }

    /// <summary>How the world map shows the unexplored area now, every mod's look together (both values set), or null where
    /// looks do not work (<see cref="CanSetLook"/>). Since 1.0.</summary>
    /// <seealso cref="SetLook"/>
    /// <seealso cref="GameLook"/>
    [AnyThread]
    public static MapFogLook? Look => MapLookRuntime.FogLook();

    private static void CheckCenter(WorldPosition center)
    {
        if (!double.IsFinite(center.X) || !double.IsFinite(center.Z))
            throw new ArgumentException("X and Z must be finite numbers", nameof(center));
    }

    // no grid now: null without a client world, else the read's own refusal
    private static MapFogMask? ReadCheck()
    {
        var info = MapFogCalls.Info(out var why);
        if (info is null || (info.Flags & MapNative.FogReadOn) == 0)
            throw new KilnUnavailableException(MapFogCalls.ReadCap, info?.Reason is { Length: > 0 } r ? r : why);
        return null;
    }
}

public static partial class Map
{
    /// <summary>The largest number of scales <see cref="SetZoomSteps"/> takes. Since 0.2.0-dev.32.13.</summary>
    public const int MaxZoomSteps = MapNative.ZoomStepsMax;

    /// <summary><see cref="SetZoomSteps"/> works here (capability <c>map.zoom</c>). Since 0.2.0-dev.32.13.</summary>
    [AnyThread, CapabilityGuard("map.zoom")]
    public static bool CanSetZoomSteps => MapFogCalls.Info(out _) is { } f && (f.Flags & MapNative.FogZoomSteps) != 0;

    /// <summary>Gives the map other zoom steps than the game's (its own are 2, 4, 8 and 16 on the measured builds, in the
    /// game's unit: the zoom is the scale times the map's fit-to-screen scale), until the handle is disposed or the mod
    /// unloads. The game's map has room for a few steps only, so Kiln shows a window of the list and slides it by one when
    /// the zoom reaches the window's first or last step, keeping the zoom where it is (Worst Map's sliding window). Written
    /// at the next frame that draws the map. One list per mod (a new call replaces the mod's earlier one); the newest mod's
    /// list wins. <see cref="MapState.ZoomStep"/> and <see cref="CenterOn"/>'s zoom step count the steps of the window
    /// that shows. Any thread. <see cref="ZoomSteps"/> reads the mod's list back. Since 0.2.0-dev.32.13.</summary>
    /// <param name="scales">2 to <see cref="MaxZoomSteps"/> scales from the widest view (the smallest) to the closest,
    /// each larger than the one before.</param>
    /// <returns>Dispose it to give the game's own steps back (if it is still this mod's newest list).</returns>
    /// <exception cref="ArgumentException">Fewer than 2 or more than <see cref="MaxZoomSteps"/> scales, a scale not a
    /// positive finite number, or scales not rising.</exception>
    /// <exception cref="KilnUnavailableException"><c>map.zoom</c> is off here.</exception>
    /// <seealso cref="ZoomSteps"/>
    [AnyThread, RequiresCapability("map.zoom")]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static IDisposable SetZoomSteps(params float[] scales)
    {
        ArgumentNullException.ThrowIfNull(scales);
        if (scales.Length is < 2 or > MapNative.ZoomStepsMax)
            throw new ArgumentException($"2 to {MapNative.ZoomStepsMax} scales", nameof(scales));
        for (var i = 0; i < scales.Length; i++)
        {
            if (!float.IsFinite(scales[i]) || scales[i] <= 0)
                throw new ArgumentException($"scale {i} ({scales[i]}) is not a positive number", nameof(scales));
            if (i > 0 && scales[i] <= scales[i - 1])
                throw new ArgumentException("the scales must rise, from the widest view to the closest", nameof(scales));
        }
        // a late call sets nothing; a live mod's own thread is that mod's, so its unload gives the steps back
        var late = !ModContext.TryCallerOrRetired("Map.SetZoomSteps", Assembly.GetCallingAssembly(), out var mod);
        return MapFogCalls.SetZoom(scales, mod, late);
    }

    /// <summary>The calling mod's zoom steps: the scales of its newest <see cref="SetZoomSteps"/> while that call's handle
    /// is held, as it gave them (the game's unit, widest view first), or null when it has none (it never set a list, it
    /// disposed its newest handle, even with an older one still held, it is unloading, or <c>map.zoom</c> was off when it
    /// called, as on a dedicated server). The mod's own list, not the one the map shows: when several mods set one, the newest
    /// mod's wins (<see cref="MapState.ZoomStepCount"/> counts the steps of the window that shows). Code outside a mod reads
    /// Kiln.Map's own. Any thread. Since 1.0.</summary>
    /// <seealso cref="SetZoomSteps"/>
    [AnyThread]
    public static IReadOnlyList<float>? ZoomSteps
    {
        // the mod whose code reads, as the one that set them (its own thread too); a late call reads none
        [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
        get => ModContext.TryReader("Map.ZoomSteps", Assembly.GetCallingAssembly(), out var reader) ? MapFogCalls.ZoomOf(reader) : null;
    }
}

/// <summary>kiln.map v3's fog() answer (KilnMapFog).</summary>
internal sealed record MapFogData(uint Flags, MapFogGrid Grid, float RangeScale, uint RevealsPending, uint ZoomStepsRoom, string Reason)
{
    public bool Present => (Flags & MapNative.FogPresent) != 0;
}

internal static unsafe class MapFogCalls
{
    public const string ReadCap = "map.fog", RevealCap = "map.fog.reveal", ZoomCap = "map.zoom";

    /// <summary>Tests: fog()'s answer (null: kiln.map v3 not here).</summary>
    internal static Func<MapFogData?>? InfoOverride;

    /// <summary>Tests: fog_read (column, row, width, height, out) -> rc.</summary>
    internal static Func<uint, uint, uint, uint, byte[], int>? ReadOverride;

    /// <summary>Tests: fog_reveal (owner, request, done) -> (rc, id).</summary>
    internal static Func<ulong, MapNative.Reveal, Action<MapNative.Result>, (int Rc, ulong Id)>? RevealOverride;

    /// <summary>Tests: fog_range (owner, scale) -> rc and zoom_steps (owner, scales) -> rc.</summary>
    internal static Func<ulong, float, int>? RangeOverride;
    internal static Func<ulong, float[], int>? ZoomOverride;

    private static readonly object Lock = new();
    private static readonly Dictionary<long, (ModContext? Mod, TaskCompletionSource<MapFogRevealResult> Tcs)> Reveals = new();
    private static readonly HashSet<ModContext> Watched = new();
    private static readonly Dictionary<(ulong Owner, int Kind), object> Newest = new();  // each owner's newest handle

    /// <summary>Tests: the newest handles held.</summary>
    internal static int HeldCount
    {
        get { lock (Lock) return Newest.Count; }
    }
    private static long _next;
    private static ulong _owner;

    private static bool IsClient() => MapRuntime.IsClientOverride?.Invoke() ?? (Client.Available && Client.IsClient);

    private static bool OnMainThread() =>
        MapControl.MainThreadOverride?.Invoke() ?? (Client.Available && Client.IsClientThread);

    internal static MapFogData? Info(out string why)
    {
        why = "";
        if (InfoOverride is { } o)
        {
            var d = o();
            if (d is null) why = "kiln.map v3 is not available (test)";
            return d;
        }
        if (!IsClient())
        {
            why = "the explored map is a game client's";
            return null;
        }
        var t = MapNative.T3;
        if (t == null)
        {
            why = MapNative.T == null ? "kiln.map is not here (no kiln-core)" : "this kiln-core's kiln.map is older than v3 (0.2.0-dev.32.13)";
            return null;
        }
        MapNative.Fog f = default;
        f.Size = (uint)sizeof(MapNative.Fog);
        var rc = t->ReadFog(&f);
        var reason = MapNative.TextOf(f.Reason, MapNative.ReasonBytes);
        if (rc != MapNative.Ok)
        {
            why = reason.Length > 0 ? reason : $"kiln.map's fog answered {rc}";
            return null;
        }
        var grid = new MapFogGrid(f.Session, f.TexelMetres, f.WorldDepth, (int)f.Width, (int)f.Height, (int)f.TileTexels);
        return new MapFogData(f.Flags, grid, f.RangeScale, f.RevealsPending, f.ZoomStepsRoom, reason);
    }

    internal static int ReadTexels(uint column, uint row, uint width, uint height, byte[] into)
    {
        if (ReadOverride is { } o) return o(column, row, width, height, into);
        var t = MapNative.T3;
        if (t == null) return MapNative.Unavailable;
        fixed (byte* p = into) return t->FogRead(column, row, width, height, p, width);
    }

    // the mod's own native owner (retired at its unload: kiln.map drops its scale, list and open reveals), else Kiln.Map's
    private static ulong OwnerOf(ModContext? mod) => mod is { Owner: not 0 } ? mod.Owner : Own();

    private static ulong Own()
    {
        if (_owner == 0) _owner = Backend.Current.OwnerCreate("kiln.map");
        return _owner;
    }

    private static Task<MapFogRevealResult> Refuse(MapFogRefusal why, string text) =>
        Task.FromResult(new MapFogRevealResult(why, text));

    internal static Task<MapFogRevealResult> Reveal(WorldPosition center, double radius)
    {
        // asked first, so a late call is logged whatever it is refused for below; reveals are the main thread's
        var late = !ModContext.TryCallerOrRetired("MapFog.Reveal", out var mod);
        if (!IsClient()) return Refuse(MapFogRefusal.NotOnClient, "the explored map is a game client's");
        if (!OnMainThread())
            return Refuse(MapFogRefusal.WrongThread, "call it on the game's main thread (a mod tick, Client.Post or a map callback)");
        var info = Info(out var why);
        if (info is null || (info.Flags & MapNative.FogRevealOn) == 0)
            return Refuse(MapFogRefusal.Unavailable, info?.Reason is { Length: > 0 } r ? r : why.Length > 0 ? why : "map.fog.reveal is off");
        if (late) return Refuse(MapFogRefusal.Unavailable, "the mod has unloaded");
        if (mod is { Alive: false })
        {
            ModContext.LateCall("MapFog.Reveal", mod);
            return Refuse(MapFogRefusal.Unavailable, "the mod is unloading");
        }
        var q = new MapNative.Reveal { Size = (uint)sizeof(MapNative.Reveal), Session = info.Grid.Session, X = center.X, Z = center.Z, Radius = radius };
        var tcs = new TaskCompletionSource<MapFogRevealResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var key = Interlocked.Increment(ref _next);
        lock (Lock) Reveals[key] = (mod, tcs);
        if (!Watch(mod))
        {
            lock (Lock) Reveals.Remove(key);
            ModContext.LateCall("MapFog.Reveal", mod);
            return Refuse(MapFogRefusal.Unavailable, "the mod has unloaded");
        }
        int rc;
        ulong id;
        if (RevealOverride is { } o)
        {
            (rc, id) = o(OwnerOf(mod), q, r => Finish(key, r));
        }
        else
        {
            var t = MapNative.T3;
            ulong got = 0;
            rc = t == null ? MapNative.Unavailable : t->FogReveal(OwnerOf(mod), &q, &OnDone, (void*)key, &got);
            id = got;
        }
        if (rc == MapNative.Ok && id != 0) return tcs.Task;
        lock (Lock) Reveals.Remove(key);
        return rc switch
        {
            MapNative.BufferTooSmall => Refuse(MapFogRefusal.QueueFull, "256 reveals are open already (every mod together): try again when one ended"),
            MapNative.WrongThread => Refuse(MapFogRefusal.WrongThread, "not the game's main thread"),
            MapNative.Revoked => Refuse(MapFogRefusal.Unavailable, "the mod is unloading"),
            MapNative.Unavailable => Refuse(MapFogRefusal.Unavailable, Info(out var w)?.Reason is { Length: > 0 } t2 ? t2 : w),
            _ => Refuse(MapFogRefusal.Unavailable, $"kiln.map refused the reveal ({rc})"),
        };
    }

    internal static MapFogRefusal RefusalOf(uint why) => why switch
    {
        MapNative.WhyNoFog => MapFogRefusal.NotInWorld,
        4 => MapFogRefusal.StaleSession,  // KILN_MAP_WHY_STALE_SESSION
        7 => MapFogRefusal.NotSeen,       // KILN_MAP_WHY_NOT_SEEN
        _ => MapFogRefusal.Unavailable,
    };

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnDone(MapNative.Result* r, void* user)
    {
        try
        {
            if (r != null && r->Size >= sizeof(MapNative.Result)) Finish((long)user, *r);
        }
        catch (Exception e)
        {
            MapCalls.Log(LogLevel.Error, $"a reveal's result could not be delivered: {e.Message}");
        }
    }

    private static void Finish(long key, MapNative.Result r)
    {
        TaskCompletionSource<MapFogRevealResult> tcs;
        lock (Lock)
        {
            if (!Reveals.Remove(key, out var p)) return;  // the mod unloaded first
            tcs = p.Tcs;
        }
        var text = MapNative.TextOf(r.Reason, MapNative.ReasonBytes);
        tcs.TrySetResult(new MapFogRevealResult(r.Status == MapNative.Done ? MapFogRefusal.None : RefusalOf(r.Why), text));
    }

    // a mod's unload cancels its open reveals' tasks (kiln.map drops them with the mod's owner). False: the mod went since
    // the caller check, so nothing is to be revealed
    private static bool Watch(ModContext? mod)
    {
        if (mod is null) return true;
        lock (Lock)
        {
            if (Watched.Contains(mod)) return !mod.Gone;
            if (!mod.TryOnRetiring(() => Retire(mod))) return false;
            Watched.Add(mod);
        }
        return true;
    }

    private static void Retire(ModContext mod)
    {
        List<TaskCompletionSource<MapFogRevealResult>> gone = [];
        lock (Lock)
        {
            Watched.Remove(mod);
            foreach (var (k, p) in Reveals.ToArray())
                if (ReferenceEquals(p.Mod, mod)) { Reveals.Remove(k); gone.Add(p.Tcs); }
            // its range and zoom: kiln.map drops them with the owner, and their handles go here
            if (mod.Owner != 0)
                foreach (var k in Newest.Keys.Where(k => k.Owner == mod.Owner).ToList()) Newest.Remove(k);
        }
        foreach (var t in gone) t.TrySetCanceled();
    }

    private const int RangeKind = 1, ZoomKind = 2;

    /// <summary>What a late call's setting answers: disposing it does nothing.</summary>
    private sealed class Nothing : IDisposable
    {
        internal static readonly Nothing Handle = new();

        public void Dispose() { }
    }

    internal static IDisposable SetRange(float scale, ModContext? mod, bool late)
    {
        lock (Lock)
        {
            if (Setting("MapFog.ScaleDiscoveryRange", RevealCap, MapNative.FogRevealOn, mod, late) is not { } owner) return Nothing.Handle;
            var rc = Range(owner, scale);
            // the mod went between the check above and the call
            if (rc == MapNative.Revoked && mod is { Gone: true } && ModContext.LateCall("MapFog.ScaleDiscoveryRange", mod)) return Nothing.Handle;
            Check(rc, RevealCap);
            return Hold(owner, RangeKind, () => Range(owner, 1f));
        }
    }

    private static int Range(ulong owner, float scale)
    {
        if (RangeOverride is { } o) return o(owner, scale);
        var t = MapNative.T3;
        return t == null ? MapNative.Unavailable : t->FogRange(owner, scale);
    }

    internal static IDisposable SetZoom(float[] scales, ModContext? mod, bool late)
    {
        lock (Lock)
        {
            if (Setting("Map.SetZoomSteps", ZoomCap, MapNative.FogZoomSteps, mod, late) is not { } owner) return Nothing.Handle;
            var rc = Zoom(owner, (float[])scales.Clone());
            if (rc == MapNative.Revoked && mod is { Gone: true } && ModContext.LateCall("Map.SetZoomSteps", mod)) return Nothing.Handle;
            Check(rc, ZoomCap);
            return Hold(owner, ZoomKind, () => Zoom(owner, []), Array.AsReadOnly((float[])scales.Clone()));
        }
    }

    /// <summary>Map.ZoomSteps: the list of <paramref name="mod"/>'s newest zoom handle still held (null: Kiln.Map's own),
    /// or null. The owner as <see cref="OwnerOf"/> picks it, but never creates Kiln.Map's: before Kiln.Map made one,
    /// nothing was set under it.</summary>
    internal static IReadOnlyList<float>? ZoomOf(ModContext? mod)
    {
        if (mod is { Alive: false }) return null;  // kiln.map dropped the retired owner's list
        lock (Lock)
        {
            var owner = mod is { Owner: not 0 } ? mod.Owner : _owner;
            return Newest.TryGetValue((owner, ZoomKind), out var h) ? ((Handle)h).Value as IReadOnlyList<float> : null;
        }
    }

    private static int Zoom(ulong owner, float[] scales)
    {
        if (ZoomOverride is { } o) return o(owner, scales);
        var t = MapNative.T3;
        if (t == null) return MapNative.Unavailable;
        fixed (float* p = scales) return t->ZoomSteps(owner, scales.Length == 0 ? null : p, (uint)scales.Length);
    }

    // the owner a setting is made under, after the capability's check; null for a late call, which sets nothing (also a mod
    // that went since its lookup, on a thread of its own: only the retired instance's own call throws "is unloading")
    private static ulong? Setting(string api, string cap, uint flag, ModContext? mod, bool late)
    {
        var info = Info(out var why);
        if (info is null || (info.Flags & flag) == 0)
            throw new KilnUnavailableException(cap, info?.Reason is { Length: > 0 } r ? r : why);
        if (late) return null;
        // the mod's unload takes its newest handle back (Retire), as a reveal's
        if (mod is { Alive: false } || !Watch(mod))
        {
            if (ModContext.RunsHere(mod)) throw new KilnUnavailableException(cap, "the mod is unloading");
            ModContext.LateCall(api, mod!);
            return null;
        }
        return OwnerOf(mod);
    }

    private static void Check(int rc, string cap)
    {
        switch (rc)
        {
            case MapNative.Ok: return;
            case MapNative.InvalidArgument: throw new ArgumentException($"kiln.map refused the {cap} setting (an argument it does not take)");
            case MapNative.Revoked: throw new KilnUnavailableException(cap, "the mod is unloading");
            default: throw new KilnUnavailableException(cap, Info(out var w)?.Reason is { Length: > 0 } t ? t : w.Length > 0 ? w : $"kiln.map answered {rc}");
        }
    }

    private static IDisposable Hold(ulong owner, int kind, Func<int> drop, object? value = null)
    {
        var h = new Handle(owner, kind, drop, value);
        Newest[(owner, kind)] = h; // SetRange / SetZoom hold Lock across the native update and publication.
        return h;
    }

    private sealed class Handle(ulong owner, int kind, Func<int> drop, object? value) : IDisposable
    {
        private int _done;

        /// <summary>What the setting gave, for its read (SetZoom: the scales).</summary>
        public object? Value { get; } = value;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) != 0) return;
            lock (Lock)
            {
                if (!Newest.TryGetValue((owner, kind), out var h) || !ReferenceEquals(h, this)) return;  // a newer one replaced it
                Newest.Remove((owner, kind));
                try
                {
                    if (drop() is var rc && rc != MapNative.Ok && rc != MapNative.Revoked)
                        MapCalls.Log(LogLevel.Warn, $"giving the game's own back answered {rc}");
                }
                catch (Exception e)
                {
                    MapCalls.Log(LogLevel.Warn, $"giving the game's own back failed: {e.Message}");
                }
            }
        }
    }

    internal static void ResetForTests()
    {
        lock (Lock)
        {
            Reveals.Clear();
            Watched.Clear();
            Newest.Clear();
        }
        InfoOverride = null;
        ReadOverride = null;
        RevealOverride = null;
        RangeOverride = null;
        ZoomOverride = null;
    }
}
