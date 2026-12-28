// SPDX-License-Identifier: MIT
// A cloak (1.0): a CosmeticBlock for CosmeticSlot.Cloak (only a look) or an ArmorBlock for ArmorSlot.Cloak (with stats). The
// game has no equipment type for one, so the item has none (equipment.slot Invalid, as the cosmetic glider's), goes in Kiln's
// own slot (CloakSlots.cs), and
//  - its look is a part in Kiln's place kiln:cloak, lowered as a body part's is (BodyPartBlocks.cs);
//  - what it gives (stats, OnHitTaken) is one program of its own that Kiln runs on the wearer (CloakRuntime.cs): the game's
//    equipment program only runs for the game's own slots.
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Kiln;

internal static partial class Compiler
{
    /// <summary>The look of a cloak on its item. <see cref="CommitCloak"/> gives it to the drawing side.</summary>
    private static PlacedLook ApplyCloak(Draft d, WornLook look, string owner, string path, bool tinted)
    {
        var ctx = d.Ctx;
        d.Fields["equipment.slot"] = "Invalid";
        CheckWorn(ctx, look);
        var shown = ApplyPlacedLook(d, look, owner, path);
        // a model of the mod's own has its own colours: the starter's would tint it
        if (!tinted && look.Like == null && look.Model is { } m && !m.StartsWith("item:", StringComparison.Ordinal))
            d.Fields["itemColorCombinationSetup.isSet"] = false;
        if (look.Vfx is not { } effect) return shown;
        var vfx = WornEffect.Lower(ctx, effect, owner, $"{path}.vfx", CosmeticSlot.Cloak);
        var worn = (JsonObject)d.Low.Json["worn"]!;
        worn["vfx"] = JsonSerializer.SerializeToNode(effect, BlockJson.SharedOptions);
        worn["vfxSlots"] = Names(vfx.Slots.Select(s => s.ToString()));
        var item = BlockIds.Fnv(d.Guid);
        d.Low.AfterCommit(() => WornVfx.Register(ctx.Mod, item, CosmeticSlot.Cloak, vfx));
        return shown;
    }

    /// <summary>The item goes in Kiln's slot, and its look in Kiln's place, while the mod's blocks are there.</summary>
    private static void CommitCloak(Draft d, PlacedLook shown, string name, string displayName)
    {
        var item = BlockIds.Fnv(d.Guid);
        d.Low.CloakItem = true;
        var asker = d.Ctx.Mod.Authored;   // a plan's stage asks for the mod it is for
        var part = shown.In(d.Ctx.Mod.Id, name, item, CloakSlots.Place, displayName, 0, 0, Fit.None, 0);
        d.Low.Json["placedPart"] = new JsonObject { ["place"] = CloakSlots.Place };
        d.Low.AfterCommit(() =>
        {
            CloakSlots.AskFor(asker, new ItemId(item));
            BodyPlaceCatalog.Register(part);
        });
    }

    /// <summary>The look an ArmorBlock says for its cloak: Look, its set's, or what its Visual is like.</summary>
    private static (WornLook Look, string Owner, string Path) CloakLook(BlockContext ctx, ArmorBlock a, ArmorSlot slot, out PartRef<VisualBlock>? visual)
    {
        visual = a.Visual ?? slot.Visual;
        if (a.Look != null) return (ctx.Part(a.Look, "look"), WornOwner(ctx, a.Look), "look");
        if (visual == null && SetLook(ctx, a.Set, slot) is { } fromSet)
        {
            var (v, worn, owner) = ResolveArmorLook(ctx, fromSet, "set.cloak");
            if (worn != null)
                return (worn, fromSet.Worn is { Name: null } && a.Set?.Name is { } set && set.IndexOf(':') is > 0 and var colon ? set[..colon] : owner, "set.cloak");
            visual = v;
        }
        if (visual != null)
        {
            var path = a.Visual != null ? "visual" : "slot.visual";
            var v = ctx.Part(visual, path);
            if (v.Like != null || v.Model != null) return (new WornLook { Like = v.Like, Model = v.Model }, ctx.Mod.Id, path);
        }
        throw new BlockError(ctx.Block, "look", "a cloak says what it looks like on the back: look, with a model of yours or like (a game item with a cloak)");
    }

    /// <summary>A cloak's enhancement slots: the ones it names, never the starter's. Without perks it has none, and its rarity is
    /// the one it says.</summary>
    private static void CloakPerks(Draft d, IReadOnlyList<PerkRef>? perks, Rarity rarity)
    {
        var named = perks?.Any(p => p.Value is { Length: > 0 } and not "none") == true;
        if (named) PerkSlots(d, perks, rarity, 0, null, "perks", "stats.rarity");
        d.Perks ??= new string?[5];
        for (var i = named ? perks!.Count : 0; i < d.Perks.Length; i++) d.Perks[i] = "none";
        if (!named) return;
        for (var i = 0; i < perks!.Count; i++)
        {
            if (perks[i].Value is not { Length: > 0 } v || v == "none" || v.Contains(':') && !v.StartsWith("item:", StringComparison.Ordinal)) continue;
            if (d.Ctx.Find(v, $"perks[{i}]") is not BlockHandle<PerkBlock>)
                d.Ctx.Warn($"perks[{i}]", $"\"{v}\" is not a perk of a mod (a PerkBlock). The game runs its own perks only for its own equipment slots, so on a cloak this one is shown and does nothing");
        }
    }

    /// <summary>What wearing the cloak gives, as one program on the wearer: its armour, its bonuses (each on the game's attributes
    /// the item config stands for, or the mod's own) and what a hit the wearer takes does.</summary>
    private static void CloakProgram(BlockContext ctx, Lowered low, string key, Guid item, string game, ArmorStats stats,
        IReadOnlyDictionary<Stat, double> mod, ItemParts.HitSpec taken)
    {
        var gives = CloakStats(stats, mod);
        Guid? runs = null;
        if (gives.Count > 0 || taken.Count > 0)
        {
            var (program, blob, _, listing) = EffectEmitter.FollowerProgram(ctx, $"{key}.worn", gives, 1, null, "", null, "",
                [], [], taken.Effects, onHitTakenTargets: taken.Targets);
            low.Program(program, $"{key}.worn", blob, listing);
            if (ResistOverflow.Adds(gives)) low.AfterCommit(ResistOverflow.Need);
            low.Json["wornProgram"] = program.ToString();
            runs = program;
        }
        low.AfterCommit(() => CloakRuntime.Add(ctx.Mod, BlockIds.Fnv(item), runs, game));
    }

    internal static Dictionary<Stat, double> CloakStats(ArmorStats stats, IReadOnlyDictionary<Stat, double> mod)
    {
        var gives = new Dictionary<Stat, double>();
        void Add(Stat stat, double value)
        {
            var sum = gives.GetValueOrDefault(stat) + value;
            if (sum == 0) gives.Remove(stat);
            else gives[stat] = sum;
        }
        void Armor(AttributeId attribute, int? points) => Add(Stat.Of(attribute), points ?? 0);
        Armor(GameAttributes.ArmorPoints_Physical_Adder, stats.Physical);
        Armor(GameAttributes.ArmorPoints_Magical_Adder, stats.Magical);
        if (stats.Resist is { } r)
        {
            Armor(GameAttributes.ArmorPoints_Cut_Adder, r.Cut);
            Armor(GameAttributes.ArmorPoints_Pierce_Adder, r.Pierce);
            Armor(GameAttributes.ArmorPoints_Blunt_Adder, r.Blunt);
            Armor(GameAttributes.ArmorPoints_Fire_Adder, r.Fire);
            Armor(GameAttributes.ArmorPoints_Ice_Adder, r.Ice);
            Armor(GameAttributes.ArmorPoints_Fog_Adder, r.Shroud);
            Armor(GameAttributes.ArmorPoints_Lightning_Adder, r.Lightning);
        }
        foreach (var (bonus, value) in stats.Bonus ?? new Dictionary<EquipBonus, double>())
            if (bonus.ModStat is null)
                foreach (var attribute in bonus.Attributes)
                {
                    var stat = Stat.Of(attribute);
                    Add(stat, stat.Whole ? Math.Round(value * bonus.Scale) : value * bonus.Scale);
                }
        foreach (var (stat, value) in mod) Add(stat, value);
        return gives;
    }
}
