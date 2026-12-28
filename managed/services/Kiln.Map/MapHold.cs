// SPDX-License-Identifier: MIT
// The held map, a marker a mod points at, the selected marker and the hover card (since 1.0; kiln#453 points 1, 4 and 8).
// kiln.map holds the map in the game's own frame (native/core/src/services/ui_map_hold.cpp); this side makes the handle,
// ends it with its mod and reads the state back each time, since kiln.map also ends one on its own (the map closed,
// another world). MapHold and MapPointer are two public faces of one MapHoldItem. The public contract is docs/kiln/services/map.md "Holding the map" and "The selected marker".
// Testable: MapCanvasNative.TableOverride (a fake kiln.map), MapRuntime.IsClientOverride.
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Kiln;

/// <summary>Which marker of the world map is meant: the nearest one to <paramref name="Position"/> within
/// <see cref="Radius"/> that fits <see cref="Icon"/> and <see cref="MarkerId"/>. The game rebuilds its marker list all the
/// time, so a marker is named by what it is and where, not by a handle. Kiln's own markers are in that list too. With
/// <see cref="IsPlace"/> the place itself is meant, not a marker. Since 1.0.</summary>
/// <param name="Position">Where to look, or the place, metres (<see cref="WorldPosition.Y"/> is not used).</param>
/// <seealso cref="Map.PointAt"/>
/// <seealso cref="Map.Select"/>
public sealed record MapMarkerPick(WorldPosition Position)
{
    /// <summary>The largest <see cref="Radius"/>, metres.</summary>
    public const double MaxRadius = 1000;

    /// <summary>How far from <see cref="Position"/> the marker may be, metres: more than 0, at most
    /// <see cref="MaxRadius"/>. Default 8.</summary>
    public double Radius { get; init; } = 8;

    /// <summary>Only a marker of this type, or null for any.</summary>
    public MarkerIcon? Icon { get; init; }

    /// <summary>Only the marker with this id (<see cref="MapGameMarker.MarkerId"/>), or 0 for any.</summary>
    public uint MarkerId { get; init; }

    /// <summary>Not a marker but the free place at <see cref="Position"/>, as when the player clicks where the map has no
    /// marker. For <see cref="Map.Select"/> only: a place has no hover card to point at. <see cref="Radius"/>,
    /// <see cref="Icon"/> and <see cref="MarkerId"/> do not count then.</summary>
    /// <seealso cref="Place"/>
    public bool IsPlace { get; init; }

    /// <summary>The free place at <paramref name="position"/> (<see cref="IsPlace"/>), for <see cref="Map.Select"/>.</summary>
    /// <param name="position">Where, metres (<see cref="WorldPosition.Y"/> is not used).</param>
    public static MapMarkerPick Place(WorldPosition position) => new(position) { IsPlace = true };

    /// <summary>The marker the cursor was on (<see cref="MapView.GameMarker"/>).</summary>
    /// <param name="marker">The game's marker.</param>
    /// <exception cref="ArgumentNullException"><paramref name="marker"/> is null.</exception>
    public static MapMarkerPick Of(MapGameMarker marker)
    {
        ArgumentNullException.ThrowIfNull(marker);
        return new MapMarkerPick(marker.Position) { Icon = marker.Icon, MarkerId = marker.MarkerId };
    }

    /// <summary>A marker or a free place read from the map (<see cref="Map.Selection"/>, <see cref="Map.Card"/>).</summary>
    /// <param name="marker">The marker or place.</param>
    /// <exception cref="ArgumentNullException"><paramref name="marker"/> is null.</exception>
    public static MapMarkerPick Of(MapMarkerEntry marker)
    {
        ArgumentNullException.ThrowIfNull(marker);
        if (marker.IsPlace) return Place(marker.Position);
        return new MapMarkerPick(marker.Position)
        {
            Icon = marker.Icon == MarkerIcon.None ? null : marker.Icon,
            MarkerId = marker.MarkerId,
        };
    }
}

/// <summary>One entry of the world map's marker list as it was read: the game's own marker, a Kiln marker or a free place
/// the player clicked. A value: it does not follow the marker. Since 1.0.</summary>
public sealed record MapMarkerEntry
{
    internal MapMarkerEntry(MarkerIcon icon, WorldPosition position, uint markerId, uint nameTag, bool isPlace,
        string displayName, DisplayNameSource displayNameSource)
    {
        Icon = icon;
        Position = position;
        MarkerId = markerId;
        NameTag = nameTag;
        IsPlace = isPlace;
        DisplayName = displayName;
        DisplayNameSource = displayNameSource;
    }

    /// <summary>Its marker type, the same ids as <see cref="Markers.Icons"/>.</summary>
    public MarkerIcon Icon { get; }

    /// <summary>Where it is, metres (height 0 where the game keeps none).</summary>
    public WorldPosition Position { get; }

    /// <summary>The game's id of the marker, 0 for some (a Kiln marker has none).</summary>
    public uint MarkerId { get; }

    /// <summary>The game's number of its name's text, or 0: the same number as <see cref="MapGameMarkerRow.LocaId"/> and a
    /// rule's <see cref="MapMarkerRule.NameTag"/>.</summary>
    public uint NameTag { get; }

    /// <summary>Not a marker: a free place on the map the player clicked.</summary>
    public bool IsPlace { get; }

    /// <summary>Its name for players, never null or empty: a mod's own type's name, the game's text of <see cref="NameTag"/>, else one made from its
    /// icon's name, else "Map marker" ("Place on the map" for a free place). <see cref="MapCard.Title"/> is what the map's
    /// card says.</summary>
    public string DisplayName { get; }

    /// <summary>Where <see cref="DisplayName"/> came from.</summary>
    public DisplayNameSource DisplayNameSource { get; }

    internal const string PlaceName = "Place on the map";

    internal static MapMarkerEntry? From(in MapHoldNative.Marker m)
    {
        if ((m.Flags & (MapHoldNative.MarkerFound | MapHoldNative.MarkerPlace)) == 0) return null;
        var icon = new MarkerIcon(m.Type);
        var place = (m.Flags & MapHoldNative.MarkerPlace) != 0;
        var (name, source) = place ? (PlaceName, DisplayNameSource.Derived) :
            MapMarkerTypeStore.Names().TryGetValue(icon.Id, out var own) ? (own, DisplayNameSource.Mod) :
            MapHoverMarkers.NameOf(m.Name, icon);
        return new MapMarkerEntry(icon, new WorldPosition(m.X, m.Y, m.Z), m.Id, m.Name, place, name, source);
    }
}

/// <summary>The menu the world map itself has open. Since 1.0.</summary>
public enum MapScreenMenu
{
    /// <summary>None.</summary>
    None = 0,

    /// <summary>Its list of markers to choose from.</summary>
    MarkerList = 1,

    /// <summary>Its marker filters.</summary>
    Filters = 2,

    /// <summary>The selected marker's or place's own menu.</summary>
    Marker = 3,

    /// <summary>The pin editor.</summary>
    PinEditor = 4,

    /// <summary>One this Kiln does not know.</summary>
    Other = 255,
}

/// <summary>What the open world map has selected (<see cref="Map.Selection"/>). Since 1.0.</summary>
/// <param name="Marker">The selected marker or free place, or null with none.</param>
/// <param name="Menu">The map's menu that is open.</param>
public sealed record MapSelection(MapMarkerEntry? Marker, MapScreenMenu Menu);

/// <summary>The world map's hover card (<see cref="Map.Card"/>): the texts the game shows beside the marker under the
/// cursor, in the player's language. Since 1.0.</summary>
/// <param name="Marker">The marker the card is about.</param>
/// <param name="Title">Its title: for a quest marker the name the map gives the pin. Never empty.</param>
/// <param name="Text">The lines under it, "" with none.</param>
public sealed record MapCard(MapMarkerEntry Marker, string Title, string Text);

/// <summary>What a <see cref="MapHold"/> does now. Since 1.0.</summary>
public enum MapHoldState
{
    /// <summary>It ended: disposed, the map closed, another world, its mod unloaded, or it never took effect.
    /// <see cref="MapHold.Reason"/> says which.</summary>
    Ended = 0,

    /// <summary>It is there and does not act now: before the next map frame, or while a menu of the map is open.</summary>
    Waiting = 1,

    /// <summary>It acts.</summary>
    Active = 2,
}

/// <summary>What a <see cref="MapPointer"/> does now. Since 1.0.</summary>
public enum MapPointerState
{
    /// <summary>It ended: disposed, the map closed, another world, its mod unloaded, or it never took effect.
    /// <see cref="MapPointer.Reason"/> says which.</summary>
    Ended = 0,

    /// <summary>It is there and shows nothing now: before the next map frame, while a menu of the map is open, while the cursor
    /// is on another marker, while its marker is not on the map, or while a newer pointer shows.</summary>
    Waiting = 1,

    /// <summary>It shows its marker's card.</summary>
    Active = 2,
}

/// <summary>The world map held by <see cref="Map.Hold"/>. It ends with <see cref="Dispose"/>, when the map closes, when the
/// player changes world, when its mod unloads and after 30 seconds with no mouse button down. Any thread. Since
/// 1.0.</summary>
/// <seealso cref="Map.IsHeld"/>
public sealed class MapHold : IDisposable
{
    private readonly MapHoldItem _item;

    internal MapHold(MapHoldItem item) => _item = item;

    /// <summary>What it does now, read from kiln.map at the call.</summary>
    [AnyThread]
    public MapHoldState State => MapHoldRuntime.StateOf(_item);

    /// <summary><see cref="State"/> is not <see cref="MapHoldState.Ended"/>: end the drag when it turns false.</summary>
    [AnyThread]
    public bool IsAlive => State != MapHoldState.Ended;

    /// <summary>Why it ended ("the map is not open", "the map closed ..."), in plain words; "" while
    /// <see cref="IsAlive"/>.</summary>
    [AnyThread]
    public string Reason => MapHoldRuntime.ReasonOf(_item);

    /// <summary>Ends it. After the last hold the map takes input again a few frames later, so that letting go of the mouse
    /// button at the end of a drag clicks nothing. Calling it again does nothing.</summary>
    [AnyThread]
    public void Dispose() => MapHoldRuntime.Remove(_item);

    /// <inheritdoc/>
    public override string ToString() => _item.ToString();
}

/// <summary>A marker a mod points at (<see cref="Map.PointAt"/>). It ends with <see cref="Dispose"/>, when the map closes,
/// when the player changes world and when its mod unloads. Any thread. Since 1.0.</summary>
/// <seealso cref="Map.Card"/>
public sealed class MapPointer : IDisposable
{
    private readonly MapHoldItem _item;

    internal MapPointer(MapHoldItem item, MapMarkerPick marker) => (_item, Marker) = (item, marker);

    /// <summary>The marker pointed at.</summary>
    public MapMarkerPick Marker { get; }

    /// <summary>What it does now, read from kiln.map at the call.</summary>
    [AnyThread]
    public MapPointerState State => (MapPointerState)MapHoldRuntime.StateOf(_item);  // the same three values

    /// <summary><see cref="State"/> is not <see cref="MapPointerState.Ended"/>.</summary>
    [AnyThread]
    public bool IsAlive => State != MapPointerState.Ended;

    /// <summary>Why it ended ("the map is not open", "the map closed ..."), in plain words; "" while
    /// <see cref="IsAlive"/>.</summary>
    [AnyThread]
    public string Reason => MapHoldRuntime.ReasonOf(_item);

    /// <summary>Takes the card away. Calling it again does nothing.</summary>
    [AnyThread]
    public void Dispose() => MapHoldRuntime.Remove(_item);

    /// <inheritdoc/>
    public override string ToString() => _item.ToString();
}

/// <summary>What <see cref="MapHold"/> and <see cref="MapPointer"/> stand for: one entry of kiln.map's hold list.</summary>
internal sealed class MapHoldItem(ModContext? mod, MapMarkerPick? marker)
{
    internal readonly object Gate = new();
    private volatile bool _disposed;
    private volatile string _reason = "";

    internal ModContext? Mod { get; } = mod;
    internal MapMarkerPick? Marker { get; } = marker;  // null: the held map
    internal ulong Handle { get; set; }  // kiln.map's, 0 when there is none
    internal bool IsDisposed => _disposed;
    internal string Reason => _reason;

    public override string ToString() => Marker is { } m
        ? $"map pointer at {m.Position.X:0.#}, {m.Position.Z:0.#}"
        : "map hold";

    internal bool MarkGone(string reason)
    {
        lock (Gate)
        {
            if (_disposed) return false;
            _reason = reason;
            _disposed = true;
            return true;
        }
    }
}

public static partial class Map
{
    /// <summary><see cref="Hold"/> works on this client and game version (capability <c>map.hold</c>).
    /// <see cref="HoldUnavailableReason"/> says why not. Since 1.0.</summary>
    [AnyThread, CapabilityGuard("map.hold")]
    public static bool HoldAvailable => MapHoldRuntime.Read(MapHoldNative.KindInput, out _, out _);

    /// <summary>Why <see cref="HoldAvailable"/> is false, in plain words; "" when it is true. Since 1.0.</summary>
    [AnyThread]
    public static string HoldUnavailableReason => MapHoldRuntime.Read(MapHoldNative.KindInput, out _, out var why) ? "" : why;

    /// <summary>A mod (any) holds the world map now. Since 1.0.</summary>
    /// <seealso cref="Hold"/>
    [AnyThread]
    public static bool IsHeld => MapHoldRuntime.Read(MapHoldNative.KindInput, out var state, out _) && state != MapHoldNative.StateNone;

    /// <summary>Holds the open world map while the calling mod drags something over it: the map does not move, zoom or
    /// glide, a click sets no pin and opens no marker's menu, with the mouse and with the controller. The cursor keeps
    /// moving, <see cref="View"/>, <see cref="CursorPosition"/> and <see cref="Clicked"/> work as before, and the map can
    /// still be closed. Several holds add up: the map is free after the last one. It never blocks the player for good: a
    /// hold ends when the map closes, when the player changes world and when the mod unloads. An active hold with no
    /// mouse button down expires after 30 seconds, including on a controller. A menu of the map that is
    /// open already keeps its input, and the hold waits. Since 1.0.</summary>
    /// <returns>The hold: dispose it when the drag ends. With the map closed it is <see cref="MapHoldState.Ended"/> at
    /// once, with a <see cref="MapHold.Reason"/>.</returns>
    /// <exception cref="KilnUnavailableException">The map can't be held here (<see cref="HoldAvailable"/>).</exception>
    /// <seealso cref="IsHeld"/>
    /// <seealso cref="MapHold.State"/>
    [AnyThread, RequiresCapability("map.hold")]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static MapHold Hold()
    {
        // a late call's hold has ended already, as a retired mod's; a live mod's own thread is that mod's
        var late = !ModContext.TryCallerOrRetired("Map.Hold", Assembly.GetCallingAssembly(), out var mod);
        return new MapHold(MapHoldRuntime.Add(null, "Map.Hold", mod, late));
    }

    /// <summary><see cref="PointAt"/>, <see cref="Select"/> and <see cref="Selection"/> work on this client and game version
    /// (capability <c>map.select</c>). <see cref="MarkerSelectionUnavailableReason"/> says why not. Since 1.0.</summary>
    [AnyThread, CapabilityGuard("map.select")]
    public static bool MarkerSelectionAvailable => MapHoldRuntime.Read(MapHoldNative.KindPoint, out _, out _);

    /// <summary>Why <see cref="MarkerSelectionAvailable"/> is false, in plain words; "" when it is true. Since 1.0.</summary>
    [AnyThread]
    public static string MarkerSelectionUnavailableReason =>
        MapHoldRuntime.Read(MapHoldNative.KindPoint, out _, out var why) ? "" : why;

    /// <summary>Makes the open map show its hover card for one marker as if the cursor were on it, for example for the row
    /// the player points at in a mod's own list. The player's cursor goes first: while it is on another marker, that one's
    /// card shows. While the pointer shows, <see cref="MapView.GameMarker"/> and <see cref="Card"/> name the marker too. A
    /// marker that is not on the map (yet) is waited for. With several pointers the newest shows. It ends when the map closes,
    /// when the player changes world and when the mod unloads. Since 1.0.</summary>
    /// <param name="marker">Which marker.</param>
    /// <returns>The pointer: dispose it to take the card away. With the map closed it is
    /// <see cref="MapPointerState.Ended"/> at once, with a <see cref="MapPointer.Reason"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="marker"/> is null.</exception>
    /// <exception cref="ArgumentException">Its position is not finite, its radius is out of range, or it is a free place
    /// (<see cref="MapMarkerPick.IsPlace"/>), which has no card.</exception>
    /// <exception cref="KilnUnavailableException">This does not work here
    /// (<see cref="MarkerSelectionAvailable"/>).</exception>
    /// <seealso cref="MapView.GameMarker"/>
    /// <seealso cref="MapPointer.State"/>
    [AnyThread, RequiresCapability("map.select")]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static MapPointer PointAt(MapMarkerPick marker)
    {
        MapHoldRuntime.Check(marker, nameof(marker));
        if (marker.IsPlace) throw new ArgumentException("a free place has no hover card to point at", nameof(marker));
        var late = !ModContext.TryCallerOrRetired("Map.PointAt", Assembly.GetCallingAssembly(), out var mod);
        return new MapPointer(MapHoldRuntime.Add(marker, "Map.PointAt", mod, late), marker);
    }

    /// <summary>What the open world map has selected now, and which of its menus is open; null while the map is not open or
    /// where this is not read (<see cref="MarkerSelectionAvailable"/>). On the game's main thread. Since 1.0.</summary>
    /// <exception cref="InvalidOperationException">Not on the game's main thread.</exception>
    /// <seealso cref="Select"/>
    [ClientMainThread]
    public static MapSelection? Selection => MapHoldRuntime.Selection();

    /// <summary>Selects a marker or a free place (<see cref="MapMarkerPick.Place"/>) on the open map as a click there does:
    /// the map opens the marker's or the place's menu in its next frame. On the game's main thread. Since 1.0.</summary>
    /// <param name="marker">Which marker, or the place.</param>
    /// <returns>Whether it worked, and why not: <see cref="MapControlRefusal.NotOpen"/>,
    /// <see cref="MapControlRefusal.NotOnMap"/> (no marker there fits, or the place is outside the map),
    /// <see cref="MapControlRefusal.Busy"/> (the player is in the map's filters, its marker list or the pin editor),
    /// <see cref="MapControlRefusal.WrongThread"/> or <see cref="MapControlRefusal.Unavailable"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="marker"/> is null.</exception>
    /// <exception cref="ArgumentException">Its position is not finite, or its radius is out of range.</exception>
    /// <seealso cref="Selection"/>
    /// <seealso cref="ClearSelection"/>
    [ClientMainThread]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static MapControlResult Select(MapMarkerPick marker)
    {
        MapHoldRuntime.Check(marker, nameof(marker));
        var late = !ModContext.TryCallerOrRetired("Map.Select", Assembly.GetCallingAssembly(), out var mod);
        return MapHoldRuntime.Select(marker, MapOperation.Select, mod, late);
    }

    /// <summary>Selects nothing on the open map and closes the selected marker's menu. On the game's main thread. Since
    /// 1.0.</summary>
    /// <returns>Whether it worked, and why not.</returns>
    /// <seealso cref="Selection"/>
    /// <seealso cref="Select"/>
    [ClientMainThread]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static MapControlResult ClearSelection()
    {
        var late = !ModContext.TryCallerOrRetired("Map.ClearSelection", Assembly.GetCallingAssembly(), out var mod);
        return MapHoldRuntime.Select(null, MapOperation.ClearSelection, mod, late);
    }

    /// <summary>The world map's hover card can be read here (capability <c>map.card</c>). Since 1.0.</summary>
    [AnyThread, CapabilityGuard("map.card")]
    public static bool CardAvailable => MapHoldRuntime.CardAvailable(out _);

    /// <summary>Why <see cref="CardAvailable"/> is false, in plain words; "" when it is true. Since 1.0.</summary>
    [AnyThread]
    public static string CardUnavailableReason => MapHoldRuntime.CardAvailable(out var why) ? "" : why;

    /// <summary>The hover card the map showed in its last frame, with the texts as the player reads them (a name a mod gave
    /// the marker included); null with no card, with the map closed and where it is not read
    /// (<see cref="CardAvailable"/>). Kiln starts to copy the texts at the first read, so that one answers null. Any thread.
    /// Since 1.0.</summary>
    /// <seealso cref="PointAt"/>
    /// <seealso cref="MapView.GameMarker"/>
    [AnyThread]
    public static MapCard? Card => MapHoldRuntime.Card();
}

internal static unsafe class MapHoldRuntime
{
    private static readonly MapModItems<MapHoldItem> Mine = new(Remove, "map hold", "Map.Hold");

    internal static void Check(MapMarkerPick? marker, string param)
    {
        ArgumentNullException.ThrowIfNull(marker, param);
        var p = marker.Position;
        if (!double.IsFinite(p.X) || !double.IsFinite(p.Z) || Math.Abs(p.X) > MapCanvasNative.EdgeMax || Math.Abs(p.Z) > MapCanvasNative.EdgeMax)
            throw new ArgumentException("the marker's X and Z must be finite numbers within 10 000 km", param);
        // as the native side takes it: a float above 0
        if (!marker.IsPlace && (!double.IsFinite(marker.Radius) || (float)marker.Radius <= 0 || marker.Radius > MapMarkerPick.MaxRadius))
            throw new ArgumentException($"the radius must be more than 0 and at most {MapMarkerPick.MaxRadius} metres", param);
    }

    // no type, no id and no radius is kiln.map's word for the free place
    private static MapHoldNative.Pick PickOf(MapMarkerPick m) => new()
    {
        Size = (uint)sizeof(MapHoldNative.Pick),
        Type = m.IsPlace ? 0 : m.Icon?.Id ?? 0,
        Marker = m.IsPlace ? 0 : m.MarkerId,
        Radius = m.IsPlace ? 0 : (float)m.Radius,
        X = m.Position.X,
        Z = m.Position.Z,
    };

    /// <summary>What applies now for a kind of hold; false with the reason where it is off.</summary>
    internal static bool Read(uint kind, out uint state, out string why)
    {
        state = MapHoldNative.StateOff;
        var what = kind == MapHoldNative.KindInput ? "map holds" : "marker selection";
        why = MapHoldNative.Missing(what);
        if (why.Length > 0) return false;
        var i = new MapHoldNative.HoldInfo { Size = (uint)sizeof(MapHoldNative.HoldInfo), Kind = kind };
        var rc = MapHoldNative.T->ReadHold(0, &i);
        if (rc != MapNative.Ok)
        {
            why = $"kiln.map's {what} answered {rc}";
            return false;
        }
        state = i.State;
        if (state != MapHoldNative.StateOff) return true;
        why = MapNative.TextOf(i.Reason, MapNative.ReasonBytes) is { Length: > 0 } r ? r : $"{what} are off";
        return false;
    }

    internal static MapHoldItem Add(MapMarkerPick? marker, string api, ModContext? mod, bool late)
    {
        var hold = new MapHoldItem(mod, marker);
        MapHoldItem Ended(string reason, bool warn)
        {
            hold.MarkGone(reason);
            if (warn) MapCalls.Log(LogLevel.Warn, $"{api} does nothing because {reason}");
            return hold;
        }

        if (late || (mod is { Alive: false } && ModContext.LateCall(api, mod))) return Ended(ModGone, false);
        var (kind, cap) = marker is null ? (MapHoldNative.KindInput, MapCaps.Hold) : (MapHoldNative.KindPoint, MapCaps.Select);
        if (!Read(kind, out _, out var why)) throw new KilnUnavailableException(cap, why);
        var owner = MapCanvasNative.OwnerOf(mod);
        if (owner == 0) return Ended("it has no native owner (called outside a mod)", true);
        // kiln.map ended these itself (the map closed): their handles are only dropped here
        Mine.DropExpired(static h => !Known(h));
        int rc;
        lock (hold.Gate)
        {
            ulong handle = 0;
            var pick = marker is null ? default : PickOf(marker);
            rc = MapHoldNative.T->Hold(owner, marker is null ? null : &pick, &handle);
            if (rc == MapNative.Ok) hold.Handle = handle;
        }
        switch (rc)
        {
            case MapNative.Ok when hold.Handle != 0:
                Mine.Watch(mod, hold);
                return hold;
            case MapNative.NotFound: return Ended("the map is not open", false);
            case MapNative.Revoked: return Ended(ModGone, false);
            case MapNative.InvalidArgument: throw new ArgumentException("kiln.map refused the marker", nameof(marker));
            default: throw new KilnUnavailableException(cap, Read(kind, out _, out var off) ? $"kiln.map answered {rc}" : off);
        }
    }

    private const string ModGone = "the mod unloaded";

    // kiln.map still has it, whatever it reads (a fault that turned holds off keeps the handle: the unload ends it)
    private static bool Known(MapHoldItem hold)
    {
        var t = MapHoldNative.T;
        var i = new MapHoldNative.HoldInfo { Size = (uint)sizeof(MapHoldNative.HoldInfo) };
        return hold.Handle != 0 && t != null && t->ReadHold(hold.Handle, &i) != MapNative.NotFound;
    }

    internal static MapHoldState StateOf(MapHoldItem hold)
    {
        var handle = hold.Handle;
        var t = MapHoldNative.T;
        if (hold.IsDisposed || handle == 0 || t == null) return MapHoldState.Ended;
        var i = new MapHoldNative.HoldInfo { Size = (uint)sizeof(MapHoldNative.HoldInfo) };
        if (t->ReadHold(handle, &i) != MapNative.Ok) return MapHoldState.Ended;
        return i.State switch
        {
            MapHoldNative.StateActive => MapHoldState.Active,
            MapHoldNative.StateWaiting => MapHoldState.Waiting,
            _ => MapHoldState.Ended,
        };
    }

    /// <summary>Why it ended; "" while it has not.</summary>
    internal static string ReasonOf(MapHoldItem hold) =>
        StateOf(hold) != MapHoldState.Ended ? "" :
        hold.IsDisposed ? hold.Reason :
        Known(hold) && !Read(hold.Marker is null ? MapHoldNative.KindInput : MapHoldNative.KindPoint, out _, out var off) ? off :
        hold.Marker is null ? "the map closed, the player left the world, or no mouse button was down for 30 seconds" :
        "the map closed, or the player left the world";

    internal static void Remove(MapHoldItem hold)
    {
        var rc = MapNative.Ok;
        lock (hold.Gate)
        {
            if (!hold.MarkGone(hold.Mod is { Alive: false } ? ModGone : "it was disposed")) return;
            var h = hold.Handle;
            hold.Handle = 0;
            var t = MapHoldNative.T;
            if (h != 0 && t != null) rc = t->HoldRemove(h);
        }
        Mine.Forget(hold.Mod, hold);
        // not found: kiln.map ended it already (the map closed)
        if (rc != MapNative.Ok && rc != MapNative.NotFound) MapCalls.Log(LogLevel.Warn, $"ending {hold} answered {rc}");
    }

    internal static MapSelection? Selection()
    {
        var t = MapHoldNative.Missing("marker selection").Length > 0 ? null : MapHoldNative.T;
        if (t == null) return null;
        var s = new MapHoldNative.Selection { Size = (uint)sizeof(MapHoldNative.Selection) };
        return t->Selected(&s) switch
        {
            MapNative.Ok => new MapSelection(MapMarkerEntry.From(in s.Selected), MenuOf(s.Menu)),
            MapNative.WrongThread => throw MapHoldNative.NotMainThread("Map.Selection"),
            _ => null,
        };
    }

    private static MapScreenMenu MenuOf(uint menu) => menu <= (uint)MapScreenMenu.PinEditor ? (MapScreenMenu)menu : MapScreenMenu.Other;

    internal static MapControlResult Select(MapMarkerPick? marker, MapOperation op, ModContext? mod, bool late)
    {
        MapControlResult No(MapControlRefusal r, string text) => new(op, r, text);
        if (late || (mod is { Alive: false } && ModContext.LateCall($"Map.{op}", mod)))
            return No(MapControlRefusal.Unavailable, "the mod has unloaded");
        if (!MapCanvasNative.IsClient()) return No(MapControlRefusal.NotOnClient, "the world map is a game client's");
        if (!Read(MapHoldNative.KindPoint, out _, out var off)) return No(MapControlRefusal.Unavailable, off);
        var owner = MapCanvasNative.OwnerOf(mod);
        if (owner == 0) return No(MapControlRefusal.Unavailable, "it has no native owner (called outside a mod)");
        uint why = 0;
        var pick = marker is null ? default : PickOf(marker);
        var rc = MapHoldNative.T->Select(owner, marker is null ? null : &pick, &why);
        return (rc, why) switch
        {
            (MapNative.Ok, _) => No(MapControlRefusal.None,
                marker is null ? "nothing is selected" : marker.IsPlace ? "the place is selected" : "the marker is selected"),
            (MapNative.WrongThread, _) =>
                No(MapControlRefusal.WrongThread, "call it on the game's main thread (a mod tick, Client.Post or a map callback)"),
            (MapNative.Revoked, _) => No(MapControlRefusal.Unavailable, "the mod is unloading"),
            (MapNative.NotFound, MapHoldNative.WhyNotOpen) => No(MapControlRefusal.NotOpen, "the map is not open"),
            (MapNative.NotFound, MapHoldNative.WhyNotSeen) => No(MapControlRefusal.NotOnMap,
                marker is { IsPlace: true } ? "the place is outside the map" : "no marker on the map fits"),
            (MapNative.NotFound, MapHoldNative.WhyBusy) =>
                No(MapControlRefusal.Busy, "the player is in the map's filters, its marker list or the pin editor"),
            (MapNative.InvalidArgument, _) => throw new ArgumentException("kiln.map refused the marker", nameof(marker)),
            _ => No(MapControlRefusal.Unavailable, $"kiln.map answered {rc}"),
        };
    }

    private static int ReadCard(MapHoldNative.Card* c)
    {
        var t = MapHoldNative.Missing("hover card").Length > 0 ? null : MapHoldNative.T;
        if (t == null) return MapNative.Unavailable;
        c->Size = (uint)sizeof(MapHoldNative.Card);
        return t->ReadCard(c);
    }

    internal static bool CardAvailable(out string why) => MapReadCalls.Available(MapCaps.Card, "hover card", out why);

    internal static MapCard? Card()
    {
        MapHoldNative.Card c = default;
        if (ReadCard(&c) != MapNative.Ok || MapMarkerEntry.From(in c.Marker) is not { } marker) return null;
        var title = MapNative.TextOf(c.Title, MapHoldNative.TitleBytes);
        return title.Length == 0 ? null : new MapCard(marker, title, MapNative.TextOf(c.Text, MapHoldNative.TextBytes));
    }

    internal static void ResetForTests() => Mine.Clear();
}
