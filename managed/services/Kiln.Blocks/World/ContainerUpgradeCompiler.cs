// SPDX-License-Identifier: MIT
// What a container block can be upgraded to (since 1.0): its two offers become two recipes of the game, which the storage window
// shows and the player pays, and ContainerUpgrades hands them to kiln-items by the template the block places. Nothing of it is on
// the template: the game's own UpgradeStorage there would turn the piece into one of the game's chests.
using System.Text.Json.Nodes;

namespace Kiln;

internal static partial class Compiler
{
    // The game's own recipe for "make this chest crafting stock": no workshop, nothing to know first. The copy belongs to a workshop
    // that no station has, so no crafting menu lists it and nobody crafts the bigger container by hand for the upgrade's price.
    internal const string UpgradeRecipeBase = "Prop_Storage_Enchant_to_24_T1";
    internal static readonly string UpgradeWorkshop = $"workshop:{BlockIds.Derive("kiln", "workshop", "container-upgrades")}";
    private const int UpgradeNeeds = 8;  // the game's request has room for eight choices of ingredient

    private static void LowerUpgrades(BlockContext ctx, Lowered low, string name, ContainerBlock c, Guid template)
    {
        var key = c.Was ?? name;
        var kind = low.Json["furniture"] as JsonObject;
        UpgradeOffer? bigger = null, stock = null;
        ContainerBlock? becomes = null;
        if (c.Upgrade is { } up)
        {
            if (up.To is not { Value.Length: > 0 } to)
                throw new BlockError(ctx.Block, "upgrade.to", "say which container block it becomes. To keep the piece and make it crafting stock, use stockUpgrade");
            var target = (Made(ctx.Mod, to.Value) ?? ctx.Find(to.Value, "upgrade.to")) as BlockHandle<ContainerBlock>
                ?? throw new BlockError(ctx.Block, "upgrade.to", $"\"{to.Value}\" is no container block: an upgrade puts a container of a mod there, with its look and its slots");
            if (target.Mod == ctx.Mod.Id && (target.Block.Was ?? target.Name) == key) throw new BlockError(ctx.Block, "upgrade.to", "it is this container itself");
            becomes = target.Block;
            bigger = new(UpgradeRecipe(ctx, low, $"{key}.upgrade", $"{ctx.Mod.Id}.{name}.upgrade", up, "upgrade", target.GameName),
                BlockIds.Derive(target.Mod, "template", $"{becomes.Was ?? target.Name}.prop"), target.Id, up);
            if (kind is not null) kind["upgrade"] = Shown(up, bigger, target.ToString());
        }
        if (c.StockUpgrade is { } on)
        {
            if (on.To is not null) throw new BlockError(ctx.Block, "stockUpgrade.to", "this upgrade keeps the piece: leave \"to\" out, or use upgrade for another container");
            if (c.CraftingStock == true || (c.CraftingStock is null && c.AreaDeposit == true))
                throw new BlockError(ctx.Block, "stockUpgrade", "it is crafting stock from the start (craftingStock, areaDeposit): there is nothing to pay for");
            var self = $"{ctx.Mod.Id}.{name}";
            stock = new(UpgradeRecipe(ctx, low, $"{key}.stock-upgrade", $"{self}.stock-upgrade", on, "stockUpgrade", self), template, 0, on);
            if (kind is not null) kind["stockUpgrade"] = Shown(on, stock, null);
        }
        // the author's own UpgradeStorage on the template stands, unless the block has upgrades of its own
        if (bigger is null && stock is null && c.TweakPlaced.Keys.Any(k => k.StartsWith("UpgradeStorage", StringComparison.Ordinal))) return;
        var (mod, block, slots, later) = (ctx.Mod, ctx.Block, c.Slots, becomes?.Slots);
        low.AfterCommit(() => BlockRuntime.AddReady(mod, _ =>
        {
            void Say(string text)
            {
                text = $"block {block}, {text}";
                lock (mod.Warnings)
                {
                    if (mod.Warnings.Contains(text)) return;
                    mod.Warnings.Add(text);
                }
                mod.ReportDirty = true;
                BlocksBridge.Log(LogLevel.Warn, $"blocks: {mod.Id}: {text}");
            }
            var offer = bigger;
            if (offer is not null && UpgradeProblem(slots ?? TemplateSays(template).Slots, later ?? TemplateSays(offer.Template).Slots) is { } problem)
            {
                offer = null;
                Say($"upgrade: not offered: {problem}");
            }
            var own = stock;
            if (own is not null && TemplateSays(template).Stock)
            {
                own = null;
                Say("stockUpgrade: not offered: what it starts from is crafting stock already");
            }
            if (ContainerUpgrades.SetKind(mod.Id, template, block, offer, own) is { } off && (offer ?? own) is not null) Say($"upgrade: not offered: {off}");
        }));
    }

    /// <summary>A block by the name its item has in the game, which is what a handle turns into; null: no loaded mod made it.</summary>
    private static BlockHandle? Made(ModBlocks mod, string item) =>
        mod.Handles.Values.Concat(Blocks.AllMods.Where(m => m != mod).SelectMany(m => m.Handles.Values))
            .FirstOrDefault(h => h is BlockHandle<ContainerBlock> && string.Equals(h.GameName, item, StringComparison.Ordinal));

    /// <summary>Why the upgrade would not keep every item; null: it does.</summary>
    internal static string? UpgradeProblem(int? now, int? then) =>
        now is null || then is null ? "how many slots the two have could not be read from the game's data; say slots on both"
        : then < now ? $"the other container has {then} slots and this one {now}: items would have no slot there"
        : now <= PageSlots ? $"a container of {PageSlots} slots or fewer keeps its items in itself, and they would go with it: give this one more than {PageSlots}"
        : null;

    private const int PageSlots = 8;  // the first page of an inventory; a container with no more has it in its own entity

    /// <summary>What a container's template says: how many slots it has (null: it does not say), and whether it is crafting stock.</summary>
    internal static Func<Guid, (int? Slots, bool Stock)> TemplateSays = ReadTemplate;

    internal static (int? Slots, bool Stock) ReadTemplate(Guid template)
    {
        if (Content.Templates.Get(template.ToString()) is not { } t) return default;
        int? slots = null;
        foreach (var part in new[] { "InventorySetup", "InventorySetupOverwrite" })  // the second counts, as when it is placed
            if (HasComponent(t, part) && (t.GetJson(part) as JsonObject)?["genericSlotCount"] is JsonValue v && v.TryGetValue<int>(out var n) && n > 0) slots = n;
        return (slots, HasComponent(t, "InventoryCraftingStock"));
    }

    private static Guid UpgradeRecipe(BlockContext ctx, Lowered low, string key, string name, ContainerUpgrade up, string path, string makes)
    {
        if (up.Needs.Count == 0) throw new BlockError(ctx.Block, $"{path}.needs", "say what it costs: the game shows no upgrade that costs nothing");
        if (up.Needs.Count > UpgradeNeeds) ctx.Warn($"{path}.needs", $"{up.Needs.Count} kinds of item: the game's upgrade carries the player's choice for {UpgradeNeeds}, more is untested");
        var inputs = new List<RecipeIngredient>();
        foreach (var (what, count) in up.Needs)
        {
            if (count is < 1 or > 65535) throw new BlockError(ctx.Block, $"{path}.needs[{what}]", $"{count} is outside 1..65535");
            inputs.Add(new RecipeIngredient(ctx.ItemName(what, $"{path}.needs[{what}]"), count));
        }
        var guid = BlockIds.Derive(ctx.Mod.Id, "recipe", key);
        low.Recipe(new RecipeDefinition
        {
            Guid = guid, Name = name, BaseOn = UpgradeRecipeBase, Station = UpgradeWorkshop, Inputs = inputs, Outputs = [new RecipeIngredient(makes, 1)],
        });
        return guid;
    }

    private static JsonObject Shown(ContainerUpgrade up, UpgradeOffer offer, string? to)
    {
        var o = new JsonObject { ["needs"] = new JsonObject(up.Needs.Select(n => KeyValuePair.Create(n.Key.Value, (JsonNode?)JsonValue.Create(n.Value)))), ["recipe"] = offer.Recipe.ToString() };
        if (to is not null) o["to"] = to;
        return o;
    }
}
