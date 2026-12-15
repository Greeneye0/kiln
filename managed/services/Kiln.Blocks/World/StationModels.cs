// SPDX-License-Identifier: MIT
namespace Kiln;

/// <summary>Validate a station's model donor. A block can be defined on boot or in OnLoad, before either
/// registry exists. The shipped ids only preflight that case. No model GUID is baked into a station.</summary>
internal static partial class StationModels
{
    internal static void Check(BlockContext ctx, string item)
    {
        if (string.IsNullOrWhiteSpace(item) || HasModel(item) == false)
            throw new BlockError(ctx.Block, "visual.like",
                $"\"{item}\" has no usable placed model. Choose an item that places a visible prop, supply visual.model or leave visual.like out to keep the station's model.");
    }

    private static bool? HasModel(string item)
    {
        if (!Lowered._bootLowering && Blocks.OnTickThread() && Content.GameDataAvailable && Content.Ready)
        {
            // copyComponents follows the item's current placedEntity, then takes the original donor component.
            try
            {
                if (Content.ItemData.Get(item) is { } donor)
                {
                    var placed = donor.Get("equipment.placedEntity").Guid;
                    return placed != Guid.Empty && Content.Templates.Get(placed) is { } template &&
                        template.Original("ModelResource.model").Guid != Guid.Empty;
                }
            }
            catch (Exception ex) when (ex is KeyNotFoundException or ArgumentException) { return false; }
        }
        return Shipped(item, RunningGame.Hosted ? RunningGame.DataBuild : DataBuild);
    }

    internal static bool? Shipped(string item, int? build)
    {
        // Never use an older catalog to refuse an item on a different game build. External items and
        // future builds still go through the native clone's item/template/component checks.
        if (build != DataBuild) return null;
        foreach (var (id, name) in ItemCatalog.ShippedDebugNames())
            if (string.Equals(name, item, StringComparison.Ordinal))
                return WithModel.BinarySearch(id) >= 0;
        return null;
    }
}
