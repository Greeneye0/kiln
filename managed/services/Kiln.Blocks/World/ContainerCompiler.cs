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

    /// <summary>After DefineFurnitureBlock made the container (<paramref name="made"/>, passed on): its looks by contents.</summary>
    private static BlockHandle? DefineContainerLooks<T>(BlockContext ctx, Lowered low, T block, BlockHandle? made) where T : class, IBlock
    {
        if (block is not ContainerBlock c || made is not BlockHandle<ContainerBlock> handle) return made;
        var kind = low.Json["furniture"] as JsonObject;
        var looks = c.Looks is { Count: > 0 } written ? CompileLooks(ctx, written, "looks", (string?)kind?["starter"], StaysAnimated(ctx, c, (string?)kind?["starter"])) : null;
        if (looks != null && kind != null) kind["looks"] = LooksJson(looks);
        var (mod, template, shown) = (ctx.Mod.Id, handle.PlacedTemplate, ctx.Block);
        low.AfterCommit(() => ContainerLooks.SetKind(mod, template, shown, looks));
        return made;
    }

    /// <summary>Looks by contents, checked: for a container block and for any other block that gives a piece an inventory
    /// (hand the result to <see cref="ContainerLooks.SetKind"/>).</summary>
    /// <param name="path">The field they were written in.</param>
    /// <param name="starter">The game item its placed thing starts from, or null when not known.</param>
    /// <param name="animated">The placed thing is drawn with a skeleton (a lid that moves).</param>
    internal static IReadOnlyList<LookRule> CompileLooks(BlockContext ctx, IReadOnlyList<ContainerLook> looks, string path, string? starter, bool animated)
    {
        var made = new List<LookRule>(looks.Count);
        for (var i = 0; i < looks.Count; i++)
        {
            var (at, look) = ($"{path}[{i}]", looks[i]);
            if (look is null) throw new BlockError(ctx.Block, at, "a look needs its model");
            Share(look.FullAtLeast, $"{at}.fullAtLeast");
            Share(look.FullAtMost, $"{at}.fullAtMost");
            if (look is { FullAtLeast: { } low, FullAtMost: { } high } && low > high)
                throw new BlockError(ctx.Block, $"{at}.fullAtLeast", $"at least {low} and at most {high} is never so");
            if (look is { FullAtMost: 0, Holds: not null })
                ctx.Warn(at, "an empty container holds nothing, so this look never shows: leave out fullAtMost or holds");
            if (i + 1 < looks.Count && look is { FullAtLeast: null or 0, FullAtMost: null or 1, Holds: null })
                ctx.Warn(at, "it has no condition, so the looks after it never show: put it last");
            var (model, item) = LookModel(ctx, look.Model, $"{at}.model");
            if (animated && (IsGltf(look.Model) || item != null && FurnitureRigs.IsKnownRigid(item) && !(starter != null && FurnitureRigs.MatchesStarter(starter, item))))
                ctx.Warn($"{at}.model", "the container has a lid that moves, and a model without its skeleton can't take its place: it keeps its own look. Set lid.moves = false, or give the container a visual.model without a lid");
            made.Add(new LookRule(model, item, look.FullAtLeast, look.FullAtMost, look.Holds));
        }
        return made;

        void Share(double? share, string field)
        {
            if (share is { } s && !(s is >= 0 and <= 1)) throw new BlockError(ctx.Block, field, $"{s} is not a share of its slots: 0 is empty, 0.5 half full, 1 full");
        }
    }

    /// <summary>The model a look names: the reference, or the name of the item whose model it is.</summary>
    private static (GameModelRef Model, string? Item) LookModel(BlockContext ctx, string? written, string path)
    {
        const string own = "a model of the mod's own has to be on every player's game: nothing can send it (an item's look, \"item:<name>\", asks no more than kiln)";
        var text = written?.Trim() ?? "";
        if (IsGltf(text))
        {
            BlockFiles.InMod(ctx, text, path);
            ctx.Need(ClientsLevel.Mod, path, own);
            if (BlocksBridge.IsClient && BlocksBridge.ModDirectory(ctx.Mod.Id) is { Length: > 0 } dir && !File.Exists(Path.Combine(dir, "assets", "cooked", WornStem(text) + ".bin")))
                ctx.Warn(path, $"{text} is not cooked, so the container keeps its own look. Run kiln cook: a model in blocks/*.json is found by itself, one in code needs a model step in assets/cook.json");
            return (GameModelRef.Model(WornModelGuid(ctx.Mod.Id, text)), null);
        }
        if (text.StartsWith("item:", StringComparison.Ordinal))
        {
            var name = text[5..].Trim();
            if (name.Length == 0) throw new BlockError(ctx.Block, path, "\"item:\" needs an item's name");
            return (GameModelRef.None, ctx.ItemName(name, path));
        }
        if (text.StartsWith("prop:", StringComparison.Ordinal))
        {
            try { return (GameModelRef.Prop(text[5..].Trim()), null); }
            catch (ArgumentException e) { throw new BlockError(ctx.Block, path, e.Message); }
        }
        if (!Guid.TryParse(text, out var guid) || guid == Guid.Empty)
            throw new BlockError(ctx.Block, path, $"\"{text}\" is no model: give a .glb or .gltf file of the mod, \"item:<name>\", \"prop:<template name>\" or a model's GUID");
        ctx.Need(ClientsLevel.Mod, path, own);
        return (GameModelRef.Model(guid), null);
    }

    // Whether the placed container keeps its starter's lid animation, as ApplyLook decides it (PropCompiler.cs, stripModelAnimation).
    private static bool StaysAnimated(BlockContext ctx, ContainerBlock c, string? starter)
    {
        var look = c.Visual != null ? ctx.Part(c.Visual, "visual") : null;
        if (look?.Animated != null) return true;
        if (c.Lid is { Moves: false } || starter == null || FurnitureRigs.StarterRig(starter) == 0) return false;
        return look?.Model is not { } model || c.Lid is { } lid && (lid.Graph != null || lid.OpenState != null || lid.ShutState != null) ||
               model.StartsWith("item:", StringComparison.Ordinal) && FurnitureRigs.MatchesStarter(starter, model[5..].Trim());
    }

    private static JsonArray LooksJson(IReadOnlyList<LookRule> looks)
    {
        var all = new JsonArray();
        foreach (var look in looks)
        {
            var o = new JsonObject { ["model"] = look.Item != null ? "item:" + look.Item : look.Model.Kind == GameModelRefKind.Model ? look.Model.ModelId.ToString() : look.Model.Key };
            if (look.AtLeast is { } low) o["fullAtLeast"] = low;
            if (look.AtMost is { } high) o["fullAtMost"] = high;
            if (look.Holds is { } holds) o["holds"] = JsonNode.Parse(holds.ToJson());
            all.Add(o);
        }
        return all;
    }
}
