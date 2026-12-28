// SPDX-License-Identifier: MIT
// Two reads of the world map (since 1.0; kiln#453 point 8): its marker filters and the player arrows it draws. Both are
// copied when a mod asks and never by themselves (native/core/src/services/ui_map_reads.cpp). The public contract is
// docs/kiln/services/map.md "Filters and player arrows". Testable: MapCanvasNative.TableOverride.
using System.Numerics;

namespace Kiln;

/// <summary>One row of the world map's marker filters: a marker type and whether the player has it switched on. Since
/// 1.0.</summary>
/// <param name="Icon">The marker type, the same ids as <see cref="Markers.Icons"/>.</param>
/// <param name="DisplayName">The name of a mod's own type (<see cref="MapMarkerTypes"/>), or one made from the game's type name ("Well Plant"), never null or empty.</param>
/// <param name="Section">The section of the filter menu it is in: the game's own number, which only says what belongs
/// together. The same number as <see cref="MapMarkerTypeSpec.Section"/>.</param>
/// <param name="On">The player has it switched on.</param>
public sealed record MapFilterState(MarkerIcon Icon, string DisplayName, int Section, bool On);

/// <summary>One player arrow of the world map, where the game draws it. The game keeps no name and no player id with it
/// (<see cref="Players"/> has those). Since 1.0.</summary>
/// <param name="Position">Where it is, metres; beside a marker, the marker's place.</param>
/// <param name="IsOwn">This player's.</param>
/// <param name="AtMarker">Not where the player is: the small arrow the game draws beside a marker the player is counted
/// at.</param>
/// <param name="MarkerOffset">With <paramref name="AtMarker"/>: how far beside the marker, in the game's UI units, y down;
/// else 0.</param>
public sealed record MapPlayerArrow(WorldPosition Position, bool IsOwn, bool AtMarker, Vector2 MarkerOffset);

public static partial class Map
{
    /// <summary><see cref="Filters"/> can be read here (capability <c>map.filters</c>). Since 1.0.</summary>
    [AnyThread, CapabilityGuard("map.filters")]
    public static bool FiltersAvailable => MapReadCalls.Available(MapCaps.Filters, "marker filters", out _);

    /// <summary>Why <see cref="FiltersAvailable"/> is false, in plain words; "" when it is true. Since 1.0.</summary>
    [AnyThread]
    public static string FiltersUnavailableReason =>
        MapReadCalls.Available(MapCaps.Filters, "marker filters", out var why) ? "" : why;

    /// <summary>The world map's marker filters as the player has them now, in the game's order; also with the map closed. A
    /// marker type without a row is always shown. Null without a client world and where they are not read
    /// (<see cref="FiltersAvailable"/>). Read only: Kiln changes none of the player's filters. On the game's main thread.
    /// Since 1.0.</summary>
    /// <exception cref="InvalidOperationException">Not on the game's main thread.</exception>
    [ClientMainThread]
    public static IReadOnlyList<MapFilterState>? Filters => MapReadCalls.Filters();

    /// <summary><see cref="PlayerArrows"/> can be read here (capability <c>map.players</c>). Since 1.0.</summary>
    [AnyThread, CapabilityGuard("map.players")]
    public static bool PlayerArrowsAvailable => MapReadCalls.Available(MapCaps.Players, "player arrows", out _);

    /// <summary>Why <see cref="PlayerArrowsAvailable"/> is false, in plain words; "" when it is true. Since 1.0.</summary>
    [AnyThread]
    public static string PlayerArrowsUnavailableReason =>
        MapReadCalls.Available(MapCaps.Players, "player arrows", out var why) ? "" : why;

    /// <summary>The player arrows as the world map draws them now, this player's and the others', built by the game's own
    /// function at the call; also with the map closed. Null without a client world and where they are not read
    /// (<see cref="PlayerArrowsAvailable"/>). Ask at most once a frame. On the game's main thread. Since 1.0.</summary>
    /// <exception cref="InvalidOperationException">Not on the game's main thread.</exception>
    /// <seealso cref="TintPlayerArrows"/>
    [ClientMainThread]
    public static IReadOnlyList<MapPlayerArrow>? PlayerArrows => MapReadCalls.Players();
}

internal static unsafe class MapReadCalls
{
    /// <summary>The slots are there and the row is on; else why not.</summary>
    internal static bool Available(string capability, string what, out string why)
    {
        why = MapHoldNative.Missing(what);
        if (why.Length > 0) return false;
        if (Capabilities.Is(capability)) return true;
        why = Capabilities.Get(capability).ReasonText is { Length: > 0 } text ? text : $"{capability} is not available on this game build";
        return false;
    }

    private static MapHoldNative.Table* Table() => MapHoldNative.Missing("map reads").Length > 0 ? null : MapHoldNative.T;

    internal static IReadOnlyList<MapFilterState>? Filters()
    {
        var t = Table();
        if (t == null) return null;
        var rows = stackalloc MapHoldNative.Filter[MapHoldNative.FilterMax];
        uint n = 0;
        if (!Read(t->Filters(rows, MapHoldNative.FilterMax, &n), "Map.Filters")) return null;
        var list = new MapFilterState[Math.Min(n, (uint)MapHoldNative.FilterMax)];
        var names = MapMarkerTypeStore.Names();
        for (var i = 0; i < list.Length; i++)
        {
            var icon = new MarkerIcon(rows[i].Type);
            var name = names.GetValueOrDefault(icon.Id) ?? MapHoverMarkers.NameOf(0, icon).Item1;
            list[i] = new MapFilterState(icon, name, rows[i].Category, rows[i].On != 0);
        }
        return Array.AsReadOnly(list);
    }

    internal static IReadOnlyList<MapPlayerArrow>? Players()
    {
        var t = Table();
        if (t == null) return null;
        var rows = stackalloc MapHoldNative.Player[MapHoldNative.PlayerMax];
        uint n = 0;
        if (!Read(t->Players(rows, MapHoldNative.PlayerMax, &n), "Map.PlayerArrows")) return null;
        var list = new MapPlayerArrow[Math.Min(n, (uint)MapHoldNative.PlayerMax)];
        for (var i = 0; i < list.Length; i++)
        {
            ref var r = ref rows[i];
            list[i] = new MapPlayerArrow(new WorldPosition(r.X, r.Y, r.Z), (r.Flags & MapHoldNative.PlayerOwn) != 0,
                (r.Flags & MapHoldNative.PlayerAtMarker) != 0, new Vector2(r.OffsetX, r.OffsetY));
        }
        return Array.AsReadOnly(list);
    }

    // a full list (BufferTooSmall) still gave the rows there was room for
    private static bool Read(int rc, string api) =>
        rc != MapNative.WrongThread ? rc is MapNative.Ok or MapNative.BufferTooSmall : throw MapHoldNative.NotMainThread(api);
}
