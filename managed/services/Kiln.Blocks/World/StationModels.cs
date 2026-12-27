// SPDX-License-Identifier: MIT
using System.Globalization;

namespace Kiln;

/// <summary>Validate a station's model donor. A block can be defined on boot or in OnLoad, before either
/// registry exists. The shipped ids only preflight that case. No model GUID is baked into a station.</summary>
internal static partial class StationModels
{
    private static Dictionary<string, uint>? _shippedByName;

    /// <summary>Test hook for the live registry check.</summary>
    internal static Func<string, bool?>? LiveHasModelForTests;

    internal static int ShippedBuild => DataBuild;

    internal static BlockError Invalid(BlockContext ctx, string item) =>
        new(ctx.Block, "visual.like",
            $"\"{item}\" has no usable placed model. Choose an item that places a visible prop, supply visual.model or leave visual.like out to keep the station's model.");

    internal static void Check(BlockContext ctx, string item)
    {
        if (string.IsNullOrWhiteSpace(item) || HasModel(item) == false)
            throw Invalid(ctx, item);
    }

    private static bool? HasModel(string item)
    {
        if (!Lowered._bootLowering)
        {
            if (LiveHasModelForTests is { } test)
            {
                if (test(item) is { } live) return live;
            }
            else if (Blocks.OnTickThread() && Content.GameDataAvailable && Content.Ready)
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
        }
        return Shipped(item, RunningGame.Hosted ? RunningGame.DataBuild : DataBuild);
    }

    internal static bool? Shipped(string item, int? build)
    {
        // Never use an older catalog to refuse an item on a different game build. External items and
        // future builds still go through the native clone's item/template/component checks.
        if (build != DataBuild || string.IsNullOrEmpty(item)) return null;
        return ShippedId(item) is { } id ? WithModel.BinarySearch(id) >= 0 : null;
    }

    internal static uint? ShippedId(string item)
    {
        // Match native Registry::lookup: debug name (case-insensitive), 36-char GUID, 0x hex id, or decimal id.
        if (ShippedByName().TryGetValue(item, out var byName)) return byName;
        if (item.Length == 36 && Guid.TryParseExact(item, "D", out var guid))
        {
            var id = BlockIds.Fnv(guid);
            return ItemCatalog.Ships(id) ? id : null;
        }
        if (item.Length > 2 && item[0] == '0' && (item[1] == 'x' || item[1] == 'X') &&
            uint.TryParse(item.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var hex))
            return ItemCatalog.Ships(hex) ? hex : null;
        if (item[0] is >= '0' and <= '9' &&
            uint.TryParse(item, NumberStyles.None, CultureInfo.InvariantCulture, out var dec))
            return ItemCatalog.Ships(dec) ? dec : null;
        return null;
    }

    private static Dictionary<string, uint> ShippedByName()
    {
        if (Volatile.Read(ref _shippedByName) is { } cached) return cached;
        var map = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase);
        foreach (var (id, name) in ItemCatalog.ShippedDebugNames())
            map.TryAdd(name, id);
        Volatile.Write(ref _shippedByName, map);
        return map;
    }
}
