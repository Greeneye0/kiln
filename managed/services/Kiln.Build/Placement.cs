// SPDX-License-Identifier: MIT
// The game's own placement-zone checks (since 0.2.0-dev.32.17): kiln.build's zone_query (native/services/build/placement.cpp,
// sigdb feature build.placement) and the boxes the game's build cursor tests for an item at a spot, from the item's own
// data read by name (equipment.placementAABBmin/max, placementNoBuildZones, checkInhibitBuild, ...). Evidence:
// docs/re/build.md section 7, "Placement checks". docs/kiln/services/build.md "Placement checks".
using System.Numerics;
using System.Text.Json.Nodes;

namespace Kiln;

/// <summary>What the game's placement-zone checks found for a box (<see cref="Build.CheckPlacementZones"/>). Since
/// 0.2.0-dev.32.17.</summary>
[Flags]
public enum PlacementZones
{
    /// <summary>Every zone check passed.</summary>
    None = 0,

    /// <summary>The no-build box crosses one of the world's no-build zones (the game's no-build list). The game refuses it
    /// for an item whose <c>equipment.checkInhibitBuild</c> is <c>Strict</c>.</summary>
    NoBuild = 1,

    /// <summary>The no-build box crosses a no-build zone the game keeps around NPCs. The game refuses it for an item whose
    /// <c>equipment.checkInhibitBuild</c> is <c>Lenient</c> or <c>Strict</c>.</summary>
    NoBuildStrict = 2,

    /// <summary>A corner of the placement box lies outside the world's playable area. The game refuses every item there.</summary>
    OutsidePlayableArea = 4,
}

/// <summary>An item placed at a spot, checked the way the game's build cursor checks it before it places the item: the
/// boxes it tests and what the game's zone checks found (<see cref="Build.CheckPlacement"/>). Since 0.2.0-dev.32.17.</summary>
public sealed record PlacementCheck
{
    /// <summary>The item's name.</summary>
    public string Item { get; init; } = "";

    /// <summary>The item's id.</summary>
    public uint ItemId { get; init; }

    /// <summary>What players call the item, never null or empty: the game's text for it, else a name made from
    /// <see cref="Item"/>. <see cref="DisplayNameSource"/> says which.</summary>
    public string DisplayName => DisplayNames.Item(ItemId, Item).Name;

    /// <summary>Where <see cref="DisplayName"/> comes from.</summary>
    public DisplayNameSource DisplayNameSource => DisplayNames.Item(ItemId, Item).Source;

    /// <summary>The placement box's low corner: the item's <c>equipment.placementAABBmin/max</c> turned by the rotation, at
    /// the position (world metres).</summary>
    public WorldPosition BoundsMin { get; init; }

    /// <summary>The placement box's high corner.</summary>
    public WorldPosition BoundsMax { get; init; }

    /// <summary>The low corner of the box tested against the no-build zones: the placement box grown by the item's
    /// <c>equipment.placementNoBuildZones</c> shapes.</summary>
    public WorldPosition NoBuildMin { get; init; }

    /// <summary>The high corner of the box tested against the no-build zones.</summary>
    public WorldPosition NoBuildMax { get; init; }

    /// <summary>Everything the game's zone checks found.</summary>
    public PlacementZones Zones { get; init; }

    /// <summary>The findings the game refuses this item for: <see cref="PlacementZones.OutsidePlayableArea"/>, and the
    /// no-build zones its <c>equipment.checkInhibitBuild</c> names (<c>None</c>: neither, <c>Lenient</c>: the strict ones,
    /// <c>Strict</c> or a value Kiln does not know: both).</summary>
    public PlacementZones Refused { get; init; }

    /// <summary>True when the game refuses none of it (<see cref="Refused"/> is <see cref="PlacementZones.None"/>).</summary>
    public bool Ok => Refused == PlacementZones.None;

    /// <summary>The item's <c>equipment.checkInhibitBuild</c> (<c>None</c>, <c>Lenient</c> or <c>Strict</c> on the builds so
    /// far).</summary>
    public string InhibitCheck { get; init; } = "";

    /// <summary>The item's <c>equipment.buildZoneRequired</c>: the game places it only inside a player base's build zone (not
    /// checked here; <see cref="Build.Bases"/> has the zones).</summary>
    public bool BuildZoneRequired { get; init; }

    /// <summary>The item's <c>equipment.requiresAltarSlot</c>: it founds a base (a Flame Altar) and counts against the
    /// world's altar limit (<see cref="Build.BaseLimits"/>).</summary>
    public bool RequiresAltarSlot { get; init; }

    /// <summary>The item's <c>equipment.cursorConfig.allowWaterPlacement</c>: the game places it in water.</summary>
    public bool WaterAllowed { get; init; }
}

public static partial class Build
{
    /// <summary>The capability of <see cref="CheckPlacementZones"/> and <see cref="CheckPlacement"/>: the game's no-build
    /// query and playable-area test resolve on this build and kiln.build has them (0.2.0-dev.32.17 or later).</summary>
    public const string PlacementCapability = "build.placement";

    /// <summary>True when <see cref="CheckPlacementZones"/> and <see cref="CheckPlacement"/> work here
    /// (<see cref="PlacementCapability"/>). Since 0.2.0-dev.32.17.</summary>
    [AnyThread]
    public static unsafe bool PlacementAvailable => BuildNative.Zones(T) != null && Capabilities.Is(PlacementCapability);

    /// <summary>The game's own placement-zone checks for a box, the two its build cursor runs before it places an item: the
    /// world's no-build zones (and the ones around NPCs) against <paramref name="noBuildMin"/>..<paramref name="noBuildMax"/>,
    /// and the playable area at both corners of <paramref name="boundsMin"/>..<paramref name="boundsMax"/>. The game's code
    /// answers; Kiln adds no rule. <see cref="CheckPlacement"/> computes both boxes from an item's own data. Since
    /// 0.2.0-dev.32.17.</summary>
    /// <returns>What the checks found; <see cref="PlacementZones.None"/> when every one passed.</returns>
    /// <exception cref="ArgumentException">A coordinate is NaN or infinite, or a box's low corner is above its high one.</exception>
    /// <exception cref="KilnUnavailableException"><see cref="PlacementCapability"/> is off here.</exception>
    /// <exception cref="BuildException">No server world runs, or the game's code faulted (see kiln.log).</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    [TickThreadOnly]
    [RequiresCapability(PlacementCapability)]
    public static unsafe PlacementZones CheckPlacementZones(WorldPosition noBuildMin, WorldPosition noBuildMax, WorldPosition boundsMin,
        WorldPosition boundsMax)
    {
        Box(noBuildMin, noBuildMax, nameof(noBuildMin));
        Box(boundsMin, boundsMax, nameof(boundsMin));
        var t = BuildNative.Zones(Require("Build.CheckPlacementZones"));
        if (t == null || !Capabilities.Is(PlacementCapability))
        {
            Rows.Ensure();
            throw ServiceCaps.Unavailable(PlacementCapability, t == null
                ? "kiln.build is older than the placement checks (0.2.0-dev.32.17)"
                : "the game's no-build query or playable-area test does not resolve on this game build");
        }
        var q = new BuildNative.ZoneQuery
        {
            Size = (uint)sizeof(BuildNative.ZoneQuery), NoBuildMin = new(noBuildMin), NoBuildMax = new(noBuildMax),
            BoundsMin = new(boundsMin), BoundsMax = new(boundsMax),
        };
        Check(t->ZoneQuery(&q), "zone_query");
        return ZonesOf(q.Result);
    }

    /// <summary>Places nothing: checks <paramref name="item"/> at <paramref name="position"/> turned by
    /// <paramref name="rotation"/> the way the game's build cursor checks it, with the boxes it computes from the item's own
    /// data (<see cref="PlacementCheck"/>) and the game's zone checks (<see cref="CheckPlacementZones"/>). The checks a
    /// player's cursor adds for the player (reach, permission, materials, enemies near, the altar limit, what occupies the
    /// spot, the slope a client sees) are not part of it. Since 0.2.0-dev.32.17.</summary>
    /// <param name="item">The item, as <see cref="Content.ItemData"/> finds it: its name (<c>Prop_Building_T0_FlameAltar_Small_Build_Base</c>),
    /// <c>0x</c> id or GUID.</param>
    /// <param name="position">Where the item's origin goes (world metres).</param>
    /// <param name="rotation">Its rotation (normalised here; identity when zero).</param>
    /// <exception cref="ArgumentException"><paramref name="item"/> is no item, or a coordinate is NaN or infinite.</exception>
    /// <exception cref="KilnUnavailableException"><see cref="PlacementCapability"/> or <c>kiln.gamedata</c> is off here.</exception>
    /// <exception cref="BuildException">No server world runs, or the game's code faulted (see kiln.log).</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    [TickThreadOnly]
    [RequiresCapability(PlacementCapability)]
    public static PlacementCheck CheckPlacement(string item, WorldPosition position, Quaternion rotation)
    {
        ArgumentException.ThrowIfNullOrEmpty(item);
        if (!double.IsFinite(position.X) || !double.IsFinite(position.Y) || !double.IsFinite(position.Z))
            throw new ArgumentException("the position must be finite", nameof(position));
        var data = PlacementData.Read(item);
        var (lo, hi, nlo, nhi) = PlacementGeometry.Boxes(data, position, rotation);
        var zones = CheckPlacementZones(nlo, nhi, lo, hi);
        return new PlacementCheck
        {
            Item = data.Name, ItemId = data.Id, BoundsMin = lo, BoundsMax = hi, NoBuildMin = nlo, NoBuildMax = nhi, Zones = zones,
            Refused = PlacementGeometry.Refused(zones, data.InhibitCheck), InhibitCheck = data.InhibitCheck,
            BuildZoneRequired = data.BuildZoneRequired, RequiresAltarSlot = data.RequiresAltarSlot, WaterAllowed = data.WaterAllowed,
        };
    }

    internal static PlacementZones ZonesOf(uint result) =>
        ((result & BuildNative.ZoneLenient) != 0 ? PlacementZones.NoBuild : 0) |
        ((result & BuildNative.ZoneStrict) != 0 ? PlacementZones.NoBuildStrict : 0) |
        ((result & BuildNative.ZoneOutside) != 0 ? PlacementZones.OutsidePlayableArea : 0);

    private static void Box(WorldPosition lo, WorldPosition hi, string name)
    {
        // correctness only: the game takes these as f32 and 32.32 fixed point; NaN/inf or an inverted box has no meaning
        if (!double.IsFinite(lo.X) || !double.IsFinite(lo.Y) || !double.IsFinite(lo.Z) || !double.IsFinite(hi.X) ||
            !double.IsFinite(hi.Y) || !double.IsFinite(hi.Z))
            throw new ArgumentException("box coordinates must be finite", name);
        if (lo.X > hi.X || lo.Y > hi.Y || lo.Z > hi.Z) throw new ArgumentException("a box's low corner is above its high corner", name);
    }
}

/// <summary>One shape of an item's <c>equipment.placementNoBuildZones</c> (the game's <c>TriggerShape</c>).</summary>
/// <param name="Kind">The shape's kind by the game's name: <c>Box</c> (half extents <c>rangeX/Y/Z</c> / 2, turned) or
/// <c>Range</c> (<c>rangeX</c> on every axis); the cursor skips any other.</param>
internal sealed record PlacementShape(string Kind, Vector3 Range, Vector3 LocalOffset, Vector3 WorldOffset, Quaternion Orientation);

/// <summary>An item's placement fields, read by name from kiln.gamedata (offline tests build them by hand).</summary>
internal sealed record PlacementData(string Name, uint Id, Vector3 AabbMin, Vector3 AabbMax, IReadOnlyList<PlacementShape> Shapes,
    string InhibitCheck, bool BuildZoneRequired, bool RequiresAltarSlot, bool WaterAllowed)
{
    private const string Eq = "equipment.";

    [TickThreadOnly]
    public static PlacementData Read(string item)
    {
        var e = Content.ItemData.Get(item) ?? throw new ArgumentException(Content.ItemData.Count > 0
            ? $"no item '{item}'"
            : $"the game's items are not read yet, so '{item}' cannot be looked up: try again in a moment", nameof(item));
        Vector3 V(string p) => new((float)e.GetNumber(p + ".x"), (float)e.GetNumber(p + ".y"), (float)e.GetNumber(p + ".z"));
        var shapes = new List<PlacementShape>();
        // [*] fans out to one node per element; an empty list has none
        JsonArray kinds;
        try
        {
            kinds = e.GetJson(Eq + "placementNoBuildZones.shapes[*].shape") as JsonArray ?? [];
        }
        catch (KeyNotFoundException)
        {
            kinds = [];  // an item without the list (a build without the field) has no no-build shapes
        }
        for (var i = 0; i < kinds.Count; i++)
        {
            var s = $"{Eq}placementNoBuildZones.shapes[{i}].";
            var q = s + "offset.orientationOffset.";
            shapes.Add(new PlacementShape(e.Get(s + "shape").Name ?? "",
                new Vector3((float)e.GetNumber(s + "rangeX"), (float)e.GetNumber(s + "rangeY"), (float)e.GetNumber(s + "rangeZ")),
                V(s + "offset.localOffset"), V(s + "offset.worldOffset"),
                new Quaternion((float)e.GetNumber(q + "x"), (float)e.GetNumber(q + "y"), (float)e.GetNumber(q + "z"), (float)e.GetNumber(q + "w"))));
        }
        return new PlacementData(e.Name, e.Id, V(Eq + "placementAABBmin"), V(Eq + "placementAABBmax"), shapes,
            e.Get(Eq + "checkInhibitBuild").Name ?? "", e.Get(Eq + "buildZoneRequired").Bool, e.Get(Eq + "requiresAltarSlot").Bool,
            e.Get(Eq + "cursorConfig.allowWaterPlacement").Bool);
    }
}

/// <summary>The boxes the game's build cursor tests for an item (pure; the offline tests use it). docs/re/build.md
/// section 7, "Placement checks": the placement box is the item's AABB turned and moved to the position; the no-build box
/// starts as that box and takes in each no-build shape at the item's transform with the shape's offset (local offset
/// turned, world offset added, orientation after the item's): a <c>Range</c> shape as its centre plus and minus
/// <c>rangeX</c>, a <c>Box</c> shape as the bounds of the turned box of half extents range / 2.</summary>
internal static class PlacementGeometry
{
    internal static (WorldPosition Min, WorldPosition Max, WorldPosition NoBuildMin, WorldPosition NoBuildMax) Boxes(PlacementData d,
        WorldPosition position, Quaternion rotation)
    {
        var rot = rotation == default ? Quaternion.Identity : Quaternion.Normalize(rotation);
        // the game works in f32 around the item; the position is added in double so far-off spots keep their metres
        var (lo, hi) = Turned(d.AabbMin, d.AabbMax, rot, Vector3.Zero);
        var (nlo, nhi) = (lo, hi);
        foreach (var s in d.Shapes)
        {
            var centre = Vector3.Transform(s.LocalOffset, rot) + s.WorldOffset;
            switch (s.Kind)
            {
                case "Range":
                    nlo = Vector3.Min(nlo, centre - new Vector3(s.Range.X));
                    nhi = Vector3.Max(nhi, centre + new Vector3(s.Range.X));
                    break;
                case "Box":
                    var o = s.Orientation == default ? Quaternion.Identity : Quaternion.Normalize(s.Orientation);
                    var half = s.Range * 0.5f;
                    var (blo, bhi) = Turned(-half, half, rot * o, centre);
                    nlo = Vector3.Min(nlo, blo);
                    nhi = Vector3.Max(nhi, bhi);
                    break;
            }
        }
        WorldPosition At(Vector3 v) => new(position.X + v.X, position.Y + v.Y, position.Z + v.Z);
        return (At(lo), At(hi), At(nlo), At(nhi));
    }

    /// <summary>What the game refuses an item for, from the zone findings and its <c>checkInhibitBuild</c>.</summary>
    internal static PlacementZones Refused(PlacementZones zones, string inhibitCheck)
    {
        var zoneKinds = inhibitCheck switch
        {
            "None" => PlacementZones.None,
            "Lenient" => PlacementZones.NoBuildStrict,
            _ => PlacementZones.NoBuild | PlacementZones.NoBuildStrict,  // Strict, or a value Kiln does not know: the cursor's full check
        };
        return zones & (zoneKinds | PlacementZones.OutsidePlayableArea);
    }

    // the bounds of the box lo..hi turned by q, moved by at
    private static (Vector3 Lo, Vector3 Hi) Turned(Vector3 lo, Vector3 hi, Quaternion q, Vector3 at)
    {
        var min = new Vector3(float.MaxValue);
        var max = new Vector3(float.MinValue);
        for (var i = 0; i < 8; i++)
        {
            var c = Vector3.Transform(new Vector3((i & 1) == 0 ? lo.X : hi.X, (i & 2) == 0 ? lo.Y : hi.Y, (i & 4) == 0 ? lo.Z : hi.Z), q) + at;
            min = Vector3.Min(min, c);
            max = Vector3.Max(max, c);
        }
        return (min, max);
    }
}
