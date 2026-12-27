// SPDX-License-Identifier: MIT
// This game's native tables for parts in mods' places (kiln.visuals, body_places.cpp): the loaded mods' parts, each
// character's list, and what native says about a place. Colours become the game's values (0xAABBGGRR) here.
namespace Kiln;

internal static unsafe class BodyPartNative
{
    /// <summary>The most parts, and the most regions, one character's list holds.</summary>
    internal const int MaxList = 255;

    /// <summary>Sentinel returned by <see cref="WriteCode"/> when native lacks the placed-parts table.</summary>
    internal const int NoTable = -1;

    private static readonly object Gate = new();
    private static ulong _owner;
    private static int _noTableLogged, _refusedLogged;

    private static ulong Owner()
    {
        lock (Gate)
        {
            if (_owner == 0) _owner = Backend.Current.OwnerCreate("kiln.visuals.body_parts");
            return _owner;
        }
    }

    /// <summary>Plain-words explanation of why native kiln.visuals did not take placed parts or a character's list.</summary>
    internal static string DescribeFailure(int code, string? capabilityReason, bool forDefs) => code switch
    {
        NoTable when forDefs =>
            "native kiln.visuals has no table for parts in mods' places (an older core): they are not drawn here",
        NoTable =>
            "some parts in mods' places are not drawn here: native kiln.visuals has no table for them (an older core)",
        VisualsNative.ErrUnavailable when !string.IsNullOrWhiteSpace(capabilityReason) =>
            $"parts in mods' places are not drawn here: {BodyPlaces.Capability} is off ({capabilityReason}; see kiln/state/capabilities.json)",
        VisualsNative.ErrUnavailable =>
            $"parts in mods' places are not drawn here: {BodyPlaces.Capability} is unavailable on this game build or held by policy (see kiln/state/capabilities.json)",
        VisualsNative.ErrBufferTooSmall when forDefs =>
            "parts in mods' places are not drawn here: native kiln.visuals reached its part definition limit",
        VisualsNative.ErrBufferTooSmall =>
            "some parts in mods' places are not drawn here: native kiln.visuals holds lists for too many characters (1024 limit)",
        VisualsNative.ErrInvalidArgument =>
            "parts in mods' places could not be sent to native kiln.visuals (invalid argument)",
        VisualsNative.ErrRevoked =>
            "parts in mods' places could not be sent to native kiln.visuals (owner was retired)",
        _ =>
            $"native kiln.visuals refused the parts in mods' places (result {code})",
    };

    private static string? CapabilityReasonText()
    {
        try
        {
            var cap = Capabilities.Get(BodyPlaces.Capability);
            return cap.State != CapabilityState.Available && !string.IsNullOrWhiteSpace(cap.ReasonText)
                ? cap.ReasonText
                : null;
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>Replaces the parts native draws from (after a commit of blocks; an empty list: none).</summary>
    internal static void SetDefs(IReadOnlyList<PlacedPartDef> defs)
    {
        var t = VisualsNative.TPlaced;
        if (t == null)
        {
            if (defs.Count != 0) Once(ref _noTableLogged, DescribeFailure(NoTable, null, forDefs: true));
            return;
        }
        var models = new VisualsNative.PlacedModelData[defs.Sum(d => d.Models.Count)];
        var regions = new VisualsNative.GuidBytes[defs.Sum(d => d.Regions.Count)];
        var rows = new VisualsNative.PlacedPartDefData[defs.Count];
        fixed (VisualsNative.PlacedModelData* m = models)
        fixed (VisualsNative.GuidBytes* g = regions)
        fixed (VisualsNative.PlacedPartDefData* r = rows)
        {
            var (model, region) = (0, 0);
            for (var i = 0; i < defs.Count; i++)
            {
                var d = defs[i];
                r[i] = new VisualsNative.PlacedPartDefData
                {
                    Item = d.Item, Place = d.Place, HiddenWith = d.HiddenWith, HiddenBy = d.HiddenBy,
                    HiddenFor = d.HiddenFor, Flags = d.Flags, Hides = d.Hides, AddsFits = d.AddsFits,
                    Models = m + model, ModelCount = (uint)d.Models.Count,
                    Regions = g + region, RegionCount = (uint)d.Regions.Count,
                };
                foreach (var v in d.Models)
                    m[model++] = new VisualsNative.PlacedModelData
                    {
                        Fits = v.Fits, Model = VisualsNative.GuidBytes.Of(v.Model), BoneSet = v.BoneSet,
                    };
                foreach (var shape in d.Regions) g[region++] = VisualsNative.GuidBytes.Of(shape);
            }
            var code = t->PlacedPartDefs(Owner(), r, (uint)rows.Length, (uint)sizeof(VisualsNative.PlacedPartDefData));
            if (code != VisualsNative.Ok && defs.Count != 0)
            {
                var why = code == VisualsNative.ErrUnavailable ? CapabilityReasonText() : null;
                Once(ref _refusedLogged, DescribeFailure(code, why, forDefs: true));
            }
        }
    }

    /// <summary>Writes one character's whole list into native's table (null: none). Returns <see cref="VisualsNative.Ok"/>,
    /// <see cref="NoTable"/>, or the native error code.</summary>
    internal static int WriteCode(uint entity, PlacedDraw? draw)
    {
        var t = VisualsNative.TPlaced;
        if (t == null) return NoTable;
        if (draw != null && draw.Parts.Any(r => r.Rigid != null))
        {
            // On older native services, keep ordinary places but don't reinterpret a weapon as a skinned part.
            if (((VisualsNative.Table*)t)->Header.Size < sizeof(VisualsNative.TableWings))
                return WriteCode(entity, draw with { Parts = draw.Parts.Where(r => r.Rigid == null).ToArray() });
            var extended = new VisualsNative.RigidPartData[Math.Min(draw.Parts.Count, MaxList)];
            for (var i = 0; i < extended.Length; ++i)
            {
                var row = draw.Parts[i];
                ref var x = ref extended[i];
                x.Part = Row(row);
                if (row.Rigid is not { } rigid) continue;
                x.Part.Flags |= 8;
                x.Model = VisualsNative.GuidBytes.Of(rigid.Model);
                x.Joint = rigid.Joint;
                x.Offset = rigid.Offset;
                x.Rotation = rigid.Rotation;
                x.Scale = rigid.Scale;
            }
            var shapes = draw.Regions.Take(MaxList).Select(VisualsNative.GuidBytes.Of).ToArray();
            fixed (VisualsNative.RigidPartData* p = extended)
            fixed (VisualsNative.GuidBytes* s = shapes)
                return t->PlacedParts(Owner(), entity, (VisualsNative.PlacedPartData*)p, (uint)extended.Length,
                    (uint)sizeof(VisualsNative.RigidPartData), s, (uint)shapes.Length);
        }
        var rows = new VisualsNative.PlacedPartData[Math.Min(draw?.Parts.Count ?? 0, MaxList)];
        for (var i = 0; i < rows.Length; i++) rows[i] = Row(draw!.Parts[i]);
        var regions = new VisualsNative.GuidBytes[Math.Min(draw?.Regions.Count ?? 0, MaxList)];
        for (var i = 0; i < regions.Length; i++) regions[i] = VisualsNative.GuidBytes.Of(draw!.Regions[i]);
        fixed (VisualsNative.PlacedPartData* r = rows)
        fixed (VisualsNative.GuidBytes* g = regions)
            return t->PlacedParts(Owner(), entity, r, (uint)rows.Length, (uint)sizeof(VisualsNative.PlacedPartData),
                g, (uint)regions.Length);
    }

    /// <summary>Writes one character's whole list into native's table (null: none). False when native can't take it.</summary>
    internal static bool Write(uint entity, PlacedDraw? draw) => Write(entity, draw, out _);

    /// <summary>Writes one character's whole list into native's table (null: none), reporting a plain-words failure reason.</summary>
    internal static bool Write(uint entity, PlacedDraw? draw, out string? failure)
    {
        var code = WriteCode(entity, draw);
        if (code == VisualsNative.Ok)
        {
            failure = null;
            return true;
        }
        var why = code == VisualsNative.ErrUnavailable ? CapabilityReasonText() : null;
        failure = DescribeFailure(code, why, forDefs: false);
        return false;
    }

    /// <summary>What native says about the part in one place of a character.</summary>
    internal static PlacedPartState State(uint entity, uint place)
    {
        var t = VisualsNative.TPlaced;
        if (t == null) return PlacedPartState.Unavailable;
        var rows = new VisualsNative.PlacedStateData[MaxList];
        uint count = 0;
        fixed (VisualsNative.PlacedStateData* r = rows)
            if (t->PlacedPartState(entity, r, MaxList, &count) != VisualsNative.Ok) return PlacedPartState.Unavailable;
        for (var i = 0; i < Math.Min(count, MaxList); i++)
            if (rows[i].Place == place)
                return rows[i].State <= (uint)PlacedPartState.Unavailable
                    ? (PlacedPartState)rows[i].State
                    : PlacedPartState.Unavailable;
        return PlacedPartState.NotLoaded;
    }

    /// <summary>A row as native takes it: the colours that are set, in the game's order.</summary>
    internal static VisualsNative.PlacedPartData Row(in PlacedRow r) => new()
    {
        Place = r.Place, Item = r.Item, Flags = r.Flags & 7,
        Color0 = (r.Flags & 1) != 0 ? Keen(r.Color0) : 0,
        Color1 = (r.Flags & 2) != 0 ? Keen(r.Color1) : 0,
        Color2 = (r.Flags & 4) != 0 ? Keen(r.Color2) : 0,
    };

    /// <summary>0xRRGGBB as the game keeps a colour (0xAABBGGRR), opaque.</summary>
    internal static uint Keen(uint rgb) => 0xFF000000u | (rgb & 0x0000FF00u) | (rgb >> 16 & 0xFF) | ((rgb & 0xFF) << 16);

    private static void Once(ref int logged, string text)
    {
        if (Interlocked.Exchange(ref logged, 1) == 0) Backend.Current.Log(0, LogLevel.Warn, "looks: " + text);
    }
}
