// SPDX-License-Identifier: MIT
namespace Kiln;

/// <summary>Shipped skeleton rig groups for animated container and prop starters so Visual.Model = "item:&lt;name&gt;"
/// keeps a matching starter's animation graph while mismatched or rigid models strip it.</summary>
internal static partial class FurnitureRigs
{
    internal static int ShippedBuild => DataBuild;

    private static ushort Lookup(ReadOnlySpan<uint> ids, ReadOnlySpan<ushort> rigs, uint id)
    {
        var i = ids.BinarySearch(id);
        return i >= 0 ? rigs[i] : (ushort)0;
    }

    internal static ushort StarterRig(string? item) =>
        item != null && StationModels.ShippedId(item) is { } id ? Lookup(StarterIds, StarterRigIds, id) : (ushort)0;

    internal static ushort IconRig(string? item) =>
        item != null && StationModels.ShippedId(item) is { } id ? Lookup(IconIds, IconRigIds, id) : (ushort)0;

    internal static ushort GraphRig(Guid graph) => Lookup(GraphIds, GraphRigIds, BlockIds.Fnv(graph));

    /// <summary>True when <paramref name="modelItem"/>'s iconModel carries the exact same skeleton rig as
    /// <paramref name="starterItem"/>'s animation graph.</summary>
    internal static bool MatchesStarter(string starterItem, string modelItem)
    {
        var s = StarterRig(starterItem);
        return s != 0 && s == IconRig(modelItem);
    }

    /// <summary>True when <paramref name="modelItem"/>'s iconModel carries the exact same skeleton rig as
    /// <paramref name="graph"/> (or <paramref name="starterItem"/>'s graph when <paramref name="graph"/> is null).</summary>
    internal static bool MatchesGraph(string starterItem, Guid? graph, string modelItem)
    {
        var g = graph is { } explicitGraph ? GraphRig(explicitGraph) : StarterRig(starterItem);
        return g != 0 && g == IconRig(modelItem);
    }

    /// <summary>True when <paramref name="item"/> is a known shipped item whose iconModel has no skeleton (rigid).</summary>
    internal static bool IsKnownRigid(string item) =>
        StationModels.ShippedId(item) is { } id && SkinnedIconIds.BinarySearch(id) < 0;
}
