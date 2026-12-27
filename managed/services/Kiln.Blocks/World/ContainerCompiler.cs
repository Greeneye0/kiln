// SPDX-License-Identifier: MIT
// A container block's settings that Kiln keeps to itself (since 1.0): no field of the game's says them, so nothing of them is on
// the template. ContainerRules holds them, by the template the block places.
using System.Text.Json.Nodes;

namespace Kiln;

internal static partial class Compiler
{
    /// <summary>After DefineFurnitureBlock made the container (<paramref name="made"/>, passed on): what players may put in, and what it can be upgraded to.</summary>
    private static BlockHandle? DefineContainerRules<T>(BlockContext ctx, Lowered low, string name, T block, BlockHandle? made) where T : class, IBlock
    {
        if (block is not ContainerBlock c || made is null) return made;
        var template = BlockIds.Derive(ctx.Mod.Id, "template", $"{c.Was ?? name}.prop");
        var (mod, shown, accepts) = (ctx.Mod.Id, ctx.Block, c.Accepts);
        if (accepts is not null && low.Json["furniture"] is JsonObject kind) kind["accepts"] = JsonNode.Parse(accepts.ToJson());
        low.AfterCommit(() => ContainerRules.SetKind(mod, template, shown, accepts));
        LowerUpgrades(ctx, low, name, c, template);
        return made;
    }
}
