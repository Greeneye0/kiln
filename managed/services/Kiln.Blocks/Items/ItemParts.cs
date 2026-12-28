// SPDX-License-Identifier: MIT
// Resolving what a block names, whichever way it was written: a part inline or by handle, name or a premade's key; an item of this mod, another mod's, or the game's.
using System.Reflection;

namespace Kiln;

internal static class ItemParts
{
    private static IEnumerable<T> Premades<T>() where T : class =>
        typeof(T).GetField("All", BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null) as T[] ?? [];

    private static string KindOf(Type t) => t.Name.Replace("Block", "").ToLowerInvariant();

    /// <summary>A block by name, compiling it first when a data file defines it later. As BlockContext's own, for every kind of block.</summary>
    public static BlockHandle? Find(this BlockContext ctx, string name, string path)
    {
        var colon = name.IndexOf(':');
        if (colon <= 0) return FindLocal(ctx, name, path);
        var (mod, local) = (name[..colon], name[(colon + 1)..]);
        if (mod == ctx.Mod.Id && FindLocal(ctx, local, path) is { } own) return own;
        if (Blocks.Find(local, mod) is { } other) return other;
        ctx.ThrowIfLeftOut(name, path);
        throw new BlockError(ctx.Block, path, $"no block \"{local}\" in mod {mod} (is it loaded before this one?)");
    }

    private static BlockHandle? FindLocal(BlockContext ctx, string name, string path)
    {
        if (ctx.Mod.TryHandle(name, out var h)) return h;
        ctx.ThrowIfLeftOut(name, path);
        return ctx.Mod.Authored.Pending.TryGetValue(name, out var pending) ? ctx.Compile(pending, name, path) : null;
    }

    /// <summary>What a part-typed field means.</summary>
    public static T Part<T>(this BlockContext ctx, PartRef<T> r, string path) where T : class, IBlock
    {
        if (r is null or { Name: null, Inline: null })
            throw new BlockError(ctx.Block, path, $"a {KindOf(typeof(T))} block or its name is required");
        if (r.Name == null) return r.Inline!;
        foreach (var p in Premades<T>())
            if (p is IPremade m && m.Key == r.Name) return p;
        var h = ctx.Find(r.Name, path);
        if (h is BlockHandle<T> typed) return typed.Block;
        if (h != null) throw new BlockError(ctx.Block, path, $"\"{r.Name}\" is a {KindOf(h.BlockType)}; this field takes a {KindOf(typeof(T))}");
        var own = ctx.Mod.Handles.Where(x => x.Value is BlockHandle<T>).Select(x => x.Key);
        var keys = Premades<T>().OfType<IPremade>().Select(p => p.Key).Concat(own).Order();
        throw new BlockError(ctx.Block, path, $"no {KindOf(typeof(T))} \"{r.Name}\"; there are: {string.Join(", ", keys)}");
    }

    /// <summary>An item's name in the game: a block of this mod or another's, or a game item, as written.</summary>
    public static string ItemName(this BlockContext ctx, ItemRef r, string path)
    {
        var h = ctx.Find(r.Value, path);
        if (h == null) return r.Value;
        if (h is BlockHandle<ToolMaterialPoolBlock> or BlockHandle<EffectBlock> or BlockHandle<StatusBlock> or BlockHandle<VfxBlock> or BlockHandle<VisualBlock> or BlockHandle<OnHitBlock> or BlockHandle<WeaponStats> or BlockHandle<ArmorStats> or BlockHandle<WeaponClass> or BlockHandle<ArmorSlot> or BlockHandle<ArmorSet> or BlockHandle<WornLook> or BlockHandle<PlacementBlock> or BlockHandle<ComfortBlock> or BlockHandle<ProcessingBlock> or BlockHandle<MenuBlock> or BlockHandle<PerkBlock> or BlockHandle<AbilityBlock> or BlockHandle<TalentBlock> or BlockHandle<TalentTreeBlock> or BlockHandle<TriggerBlock> or BlockHandle<LootTableBlock> or BlockHandle<RecipeBlock> or BlockHandle<QuestBlock> or BlockHandle<DialogueBlock> or BlockHandle<GuideBlock> or BlockHandle<WindowBlock> or BlockHandle<HudLineBlock> or BlockHandle<KeyBindingBlock> or BlockHandle<AffixBlock> or BlockHandle<AffixPoolBlock> or BlockHandle<RarityRollBlock> or BlockHandle<RarityUpgradeBlock>)
            throw new BlockError(ctx.Block, path, $"\"{r.Value}\" is a {KindOf(h.BlockType)}, not an item");
        return h.GameName;
    }

    /// <summary>A resolved hit/kill trigger: its effects and which targets count.</summary>
    internal readonly record struct HitSpec(IReadOnlyList<EffectRef> Effects, TriggerTargets Targets = TriggerTargets.All)
    {
        public static readonly HitSpec Empty = new([], TriggerTargets.All);
        public int Count => Effects.Count;
    }

    /// <summary>The effects a hit field means. A name is an on-hit block or a single effect.</summary>
    public static IReadOnlyList<EffectRef> Hits(this BlockContext ctx, HitsRef? r, string path) => ctx.HitsSpec(r, path).Effects;

    /// <summary>The effects and target filter a hit field means.</summary>
    internal static HitSpec HitsSpec(this BlockContext ctx, HitsRef? r, string path)
    {
        if (r == null) return HitSpec.Empty;
        if (r.Part is not { } part) return new(r.ToList(), TriggerTargets.All);
        if (part.Name is { } name && ctx.Find(name, path) is BlockHandle<EffectBlock>) return new([(EffectRef)name], TriggerTargets.All);
        var block = ctx.Part(part, path);
        if (!Enum.IsDefined(block.Targets))
            throw new BlockError(ctx.Block, $"{path}.targets", $"{block.Targets} is not a target filter (all, creatures, objects)");
        // shown where a hit lands: the same as an effect that only shows it
        IReadOnlyList<EffectRef> effects = block.Vfx == null ? block.Effects : [.. block.Effects, new EffectBlock { Vfx = block.Vfx }];
        return new(effects, block.Targets);
    }

    /// <summary>Where a recipe is crafted: what kiln.content takes for it, the menu that lists it when that isn't the workshop's own,
    /// the item that places the station or summons the villager, and whether it is a timed station or NPC workshop.</summary>
    public static ResolvedStation StationOf(this BlockContext ctx, StationRef r, string path)
    {
        var v = r.Value;
        if (v == Stations.Hand || v.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) return new(v, null, null);
        // a block of the mod's own with that name comes first
        if (v == Stations.GemForge && !ctx.Has(v)) return new(GemForgeRecipes.Workshop, GemForgeRecipes.Menu, GemForgeRecipes.Item);
        var h = ctx.Find(v, path);
        if (h is StationHandle s) return new(s.Station, s.Menu, s.Item, NeedsTime: s.Timed && s.MenuStation?.Own == true);
        if (h is NpcHandle npc)
        {
            if (npc.Station is not { } station)
                throw new BlockError(ctx.Block, path, $"\"{v}\" is a villager with no workshop: set roster.ownWorkshop (or roster.workshop) on it");
            return new(station, npc.Menu, npc.SummonItemName, NeedsTime: false, IsNpc: npc.HasOwnWorkshop,
                WorkshopNameTag: npc.HasOwnWorkshop && npc.WorkshopLabelTag != 0 ? npc.WorkshopLabelTag : null);
        }
        if (h != null) throw new BlockError(ctx.Block, path, $"\"{v}\" is a {KindOf(h.BlockType)}, not a station or villager");
        var own = ctx.Mod.Handles.Where(x => x.Value is StationHandle or NpcHandle { Station: not null }).Select(x => x.Key).Order();
        throw new BlockError(ctx.Block, path, $"\"{v}\" is not a station: say \"hand\", \"gem-forge\", a workshop's 0x id (GameWorkshops), or a station or villager block; this mod has: {string.Join(", ", own)}");
    }
}

internal readonly record struct ResolvedStation(string Station, string? Menu, string? Item, bool NeedsTime = false, bool IsNpc = false, uint? WorkshopNameTag = null);
