// SPDX-License-Identifier: MIT
// Item blocks -> what the services take: an item definition, its recipe, its loot; config values and tooltip rows as rules; a cast or use sequence where the item
// needs its own. Which game item a block starts from is chosen here, never by the author. What it derives:
//  - the crafted-item rule: the tooltip reads rarity and itemLevelRange.minLevel, a craft uses generateRarity and a level roll, so gear gets generateRarity off and one
//    level, and the perk slot its rarity needs (docs/kiln/services/content.md "Rarity, level and perks of new gear"; lint KL406).
//  - tooltip values: the game's own formulas are solved for the number written, by Kiln.Content's GearMath (the one C# solver, G6b).
//  - stack sizes, and what clients it takes (Kind picks; a model of the mod's own takes clients "mod", a PNG icon asks no more than the item).
using System.Text.Json.Nodes;

namespace Kiln;

internal static partial class Compiler
{
    // The game's armour: round((gradient * level + offset) * distribution[kind]) (client 0xe6dfe0, keen::BalancingTable +0x2a0 armorSetup). Checked at ready (ItemChecks).
    // Forwarders only (G6b): the blocks solve with GearMath itself; these names stay for the code and tests that use them.
    internal static float ArmorOffset => GearMath.ArmorOffset;
    internal static float ArmorGradient => GearMath.ArmorGradient;
    private const uint ConfigLevel = 0x17147b63, RowDuration = 0x86a75e07, RowHealth = 0xf38b388c, RowItemLevel = 0x88fbd16d;
    // A food item's own time for the status it gives (PrimerBuffDuration, a Time in seconds). Eaten, the game gives the status for this long, not for the
    // status's defaultLifeTime; the tooltip's Duration row follows it. Every food starter has one (Honey: 60 s).
    private const uint ConfigFoodDuration = 0xbee6d4a9;
    private const string ConfigStamina = "StaminaCost";

    internal static double ArmorShare(int armor, int level) => GearMath.ArmorShare(armor, level);

    /// <summary>The blocks of this file. Null: not one of them.</summary>
    private static BlockHandle? DefineItemBlock<T>(BlockContext ctx, Lowered low, string name, T block) where T : class, IBlock
    {
        BlockCapabilities.Ensure();
        return DefineItemBlockNow(ctx, low, name, block);
    }

    private static BlockHandle? DefineItemBlockNow<T>(BlockContext ctx, Lowered low, string name, T block) where T : class, IBlock => block switch
    {
        WeaponBlock w => DefineWeapon(ctx, low, name, w),
        WandBlock w => DefineWand(ctx, low, name, w),
        ArmorBlock a => DefineArmor(ctx, low, name, a),
        ItemBlock i => DefineItem(ctx, low, name, i),
        VisualBlock v => Part(ctx, low, name, v, CheckVisual),
        OnHitBlock h => Part(ctx, low, name, h, CheckHits),
        WeaponStats s => Part(ctx, low, name, s, CheckWeaponStats),
        ArmorStats s => Part(ctx, low, name, s, CheckArmorStats),
        WeaponClass c => Part(ctx, low, name, c, (x, b) => ClassOf(x, b, "like")),
        ArmorSlot c => Part(ctx, low, name, c, (x, b) => SlotOf(x, b, "like")),
        ArmorSet s => Part(ctx, low, name, s, null),
        WornLook l => Part(ctx, low, name, l, CheckWornPart),
        CosmeticBlock c => DefineCosmetic(ctx, low, name, c),
        LootTableBlock t => DefineLootTable(ctx, low, name, t),
        RecipeBlock r => DefineRecipeBlock(ctx, low, name, r),
        _ => DefineWorldBlock(ctx, low, name, block),
    };

    /// <summary>The class a block names for its item (ItemInfo.itemClassAlignment). One rule for every kind of item block, before the author's own Tweak; a block that names none
    /// writes nothing, so the item keeps the class of the item it is made from.</summary>
    private static void NameItemClass(BlockContext ctx, Lowered low, string item, IBlock block)
    {
        var named = block switch
        {
            WeaponBlock w => w.ItemClass,
            WandBlock w => w.ItemClass,
            ArmorBlock a => a.ItemClass,
            CosmeticBlock c => c.ItemClass,
            _ => null,
        };
        if (named is not { } cls) return;
        if (!Enum.IsDefined(cls)) throw new BlockError(ctx.Block, "itemClass", $"{(int)cls} is not a class; there are {string.Join(", ", Enum.GetNames<ItemClass>())}");
        low.Rules("items", item, new JsonObject { ["itemClassAlignment"] = cls.ToString() });
    }

    // A part has no resource of its own: it is checked where it was written, and compiled where it is used.
    private static BlockHandle Part<T>(BlockContext ctx, Lowered low, string name, T part, Action<BlockContext, T>? check) where T : class, IBlock
    {
        check?.Invoke(ctx, part);
        low.Json["part"] = name;
        return new BlockHandle<T>(ctx.Mod.Id, name, BlockIds.Derive(ctx.Mod.Id, "part", name), name, part);
    }

    // ---- what every item has -----------------------------------------------------------------------------------

    /// <summary>An item being put together.</summary>
    private sealed class Draft(BlockContext ctx, Lowered low, string key, string name, string starter)
    {
        public readonly BlockContext Ctx = ctx;
        public readonly Lowered Low = low;
        public readonly string Key = key, Name = name, Starter = starter;
        public readonly string Game = $"{ctx.Mod.Id}.{name}";
        /// <summary>The derived GUID, or the block's legacy identity (set right after the draft is made).</summary>
        public Guid Guid = BlockIds.Derive(ctx.Mod.Id, "item", key);
        public readonly Dictionary<string, object> Fields = new();
        public readonly Dictionary<string, string> Refs = new();
        public readonly JsonObject Rules = new();
        /// <summary>References by name or to a clone: kiln.gamedata's item paths, when content is ready.</summary>
        public readonly JsonObject DataRules = new();
        /// <summary>The tooltip's rows, replacing the starter's. Applied before the configs: a config's change follows to a row of the list it finds, so a config that had a row
        /// only in the starter's list must not leave a value behind for it.</summary>
        public JsonArray? Rows;
        public string? Model, Icon;
        /// <summary>What shows where <see cref="Icon"/>'s PNG isn't: the icon of the item the look is like. Null: the starter's.</summary>
        public string? IconFallback;
        /// <summary>The look says how it is carried: a consumable's model is held only then.</summary>
        public bool Carried;
        /// <summary>A worn item's models for what the character wears and is: the game's <c>equipment.visualModels</c>.</summary>
        public List<(uint Mask, string Model)>? VisualModels;
        public string?[]? Perks;
        public ItemLoot? Loot;
        public List<ItemDrop>? Drops;
        public bool Rolled;
        public IReadOnlyDictionary<string, ItemTexts>? Texts;
        /// <summary>What it is held in: none (a material, armor), one hand, or both (daggers). A look's animated model is for what is held.</summary>
        public HeldIn Held;
        /// <summary>A glider: its look's moving model and effect are its wing's (GliderWings.cs), not something held.</summary>
        public bool Glides;
        /// <summary>The game item players without this mod see in its place (ItemBlock.VanillaLook).</summary>
        public string? VanillaLook;

        public void Commit(string displayName, string? description, string? source = null)
        {
            Low.Item(new ItemDefinition
            {
                Guid = Guid, Name = Game, BaseOn = Starter, DisplayName = displayName, Description = description ?? "", Source = source, Fields = Fields, Refs = Refs,
                Model = Model, Icon = Icon, IconFallback = IconFallback, Perks = Perks, Loot = Loot, Drops = Drops, RolledLoot = Rolled, Texts = Texts, VisualModels = VisualModels,
                VanillaLook = VanillaLook,
            });
            var parts = new JsonObject();
            if (Model != null) parts["model"] = Model;
            if (Icon != null) parts["icon"] = Icon;
            if (Perks != null) parts["perks"] = new JsonArray(Perks.Select(p => (JsonNode?)(p == null ? null : JsonValue.Create(p))).ToArray());
            if (Loot != null) parts["loot"] = new JsonObject { ["like"] = Loot.Like, ["stackMin"] = Loot.StackMin, ["stackMax"] = Loot.StackMax };
            if (Drops != null) parts["drops"] = new JsonArray(Drops.Select(d => (JsonNode)new JsonObject { ["table"] = d.Table, ["countMin"] = d.CountMin, ["countMax"] = d.CountMax, ["chance"] = d.Chance, ["weight"] = d.Weight }).ToArray());
            if (Rolled) parts["rolled"] = true;
            if (Texts != null) parts["texts"] = new JsonArray(Texts.Keys.Order().Select(k => (JsonNode)JsonValue.Create(k)).ToArray());
            if (parts.Count > 0) Low.Json["itemParts"] = parts;
            var rules = new JsonObject();
            if (Rows != null) rules["uiValues"] = Rows;
            foreach (var (k, v) in Rules) rules[k] = v?.DeepClone();
            Low.ItemRules(Game, rules);     // also what makes kiln.content's words about this item come back to the author, by name, when content is ready
            if (DataRules.Count > 0)
            {
                Low.AfterCommit(() => BlockRuntime.AddRules(Ctx.Mod, "itemdata", Game, DataRules));
                Low.Json["itemDataRules"] = DataRules.DeepClone();
            }
            ItemChecks.Once(Low);
        }
    }

    /// <summary>A look's icon. A PNG is drawn by the games that have the file, and asks nothing of the others (no <see cref="BlockContext.Need"/>): they get the item
    /// with the icon it has without the picture, its Like's or its starter's, which every game has. A refused PNG leaves that icon too.</summary>
    private static void SetIcon(Draft d, string icon, string path, string owner)
    {
        var without = d.Icon is { } before && BlockIcons.IsPng(before) ? d.IconFallback : d.Icon;  // a class's look may have set a PNG before the block's own
        if (BlockIcons.ItemIcon(d.Ctx, icon, path, owner) is not { } shown) return;
        d.Icon = shown;
        d.IconFallback = BlockIcons.IsPng(shown) ? without : null;
    }

    private static string RequireName(BlockContext ctx, string name, string what) =>
        string.IsNullOrWhiteSpace(name) ? throw new BlockError(ctx.Block, "name", $"{what} needs a name players can read") : name;

    private static void CheckLevel(BlockContext ctx, int level, string path)
    {
        if (level is < 1 or > 55) throw new BlockError(ctx.Block, path, $"{level} is outside the game's item levels 1..55");
    }

    // ---- the crafted-item rule ----------------------------------------------------------------------------------

    /// <summary>Gear is made exactly as its tooltip shows: one level, one rarity. <c>Rolled</c> is the opt-out for loot that scales, and it refuses a recipe, whose tooltip would then lie.</summary>
    private static void Gear(Draft d, Rarity rarity, int level, LootBlock? loot, RecipeBlock? recipe)
    {
        if (loot is { Rolled: true })
        {
            if (recipe != null) throw new BlockError(d.Ctx.Block, "loot.rolled", "a rolled item comes out of a craft at the lowest rarity and a random level, while the recipe tooltip shows otherwise: give it a recipe or roll it, not both (KL406)");
            d.Rolled = true;
            d.Fields["rarity"] = rarity.ToString();
            d.Fields["generateRarity"] = true;
            d.Fields["itemLevelRange.minLevel"] = level;
            d.Fields["itemLevelRange.maxLevel"] = 55;
            return;
        }
        d.Fields["rarity"] = rarity.ToString();
        d.Fields["generateRarity"] = false;
        d.Fields["itemLevelRange.minLevel"] = level;
        d.Fields["itemLevelRange.maxLevel"] = level;
    }

    /// <summary>Enhancement slots. An item's rarity is its perk count less one, so the slot its rarity needs must be filled, or it comes out a rank lower.
    /// With a class's perk source (<paramref name="perksFrom"/>) every slot is filled, up to legendary's, whatever the item's own rarity: a rarity roll
    /// at creation, an anvil or a forge can raise it, and the game reads the slot of the rarity it ends up with. The item itself still shows its own rarity.</summary>
    private static void PerkSlots(Draft d, IReadOnlyList<PerkRef>? perks, Rarity rarity, int starterSlots, string? perksFrom, string path, string rarityPath)
    {
        var slots = new string?[5];
        var any = false;
        if (perks != null)
        {
            if (perks.Count > 5) throw new BlockError(d.Ctx.Block, path, $"{perks.Count} perks: an item has 5 enhancement slots");
            for (var i = 0; i < perks.Count; i++)
            {
                if (perks[i].Value is not { Length: > 0 } v) continue;
                if (v == "none" || v.StartsWith("item:", StringComparison.Ordinal) || Guid.TryParse(v, out _))
                {
                    slots[i] = v;
                    any = true;
                }
                // a perk by name resolves when content is ready, a clone's too
                else d.DataRules[$"perkReferences[{i}]"] = d.Ctx.Find(v, $"{path}[{i}]") is BlockHandle<PerkBlock> block ? block.GameName : v;
            }
        }
        var top = (int)rarity;
        for (var i = 0; perks != null && i < perks.Count && i <= top; i++)
            if (perks[i].Value == "none") throw new BlockError(d.Ctx.Block, $"{path}[{i}]", $"{rarity} has {top + 1} enhancements, so slot {i} can't be empty: it would come out a rank lower");
        // without a perk source only the item's own rarity can be filled; with one, every rarity it can be raised to
        var fill = perksFrom != null ? (int)Rarity.Legendary : top;
        for (var i = starterSlots; i <= fill; i++)
        {
            // a slot above the item's own rarity left empty on purpose stays empty
            if (i > top && perks != null && i < perks.Count && perks[i].Value == "none") continue;
            var mine = perks != null && i < perks.Count && perks[i].Value is { Length: > 0 } v && v != "none";
            if (mine)
            {
                // named when content is ready: until then the class's perk holds the slot, or the item would be registered with a gap at its rarity
                if (perksFrom != null && d.DataRules.ContainsKey($"perkReferences[{i}]"))
                {
                    slots[i] = "item:" + perksFrom;
                    any = true;
                }
                continue;
            }
            if (perksFrom == null)
                throw new BlockError(d.Ctx.Block, rarityPath, $"{rarity} needs {top + 1} enhancement slots and this has {starterSlots}: name a perk for slot {i} in perks, or lower the rarity");
            slots[i] = "item:" + perksFrom;
            any = true;
        }
        if (any) d.Perks = slots;
    }

    // ---- the parts ----------------------------------------------------------------------------------------------

    /// <summary>The game's one-handed axe with a light: its visual template carries a model, a slot attachment in the right hand and a VFX.</summary>
    private const string HeldVfxStarter = "Visuals_Axe_02_Light";

    // The lit axe supplies the components and the old default offset. As for a moving look, the starter supplies the hand
    // when content is ready. A pair has one visual per hand under a single equipment entity.
    private static void HeldVfx(Draft d, VfxRef vfx, string path)
    {
        var ctx = d.Ctx;
        // A game before 0.2.0-dev.33.42 may already have .held based on the axe. A registered clone cannot change its base.
        var suffix = d.Held == HeldIn.BothHands ? "held.pair" : "held";
        var template = $"{d.Game}.{suffix}";
        Guid Id(string child = "") => BlockIds.Derive(ctx.Mod.Id, "template", $"{d.Key}.{suffix}{child}");
        var guid = Id();
        void CloneHand(string name, Guid id, VfxRef? effect, Slot slot)
        {
            var (fields, add) = HeldEffect(ctx, effect, path, name, slot);
            var own = Guid.TryParse(d.Model, out _);
            if (own) fields["ModelResource.model"] = d.Model;
            d.Low.Clone("templates", id, name, HeldVfxStarter, fields, addComponents: add);
            if (!own)
            {
                var from = d.Model is { } im && im.StartsWith("item:", StringComparison.Ordinal) ? im[5..] : d.Starter;
                d.Low.TemplateRules(name, new JsonObject { ["ModelResource.model"] = $"item:{from}.iconModel" });
            }
        }
        if (d.Held == HeldIn.BothHands)
        {
            CloneHand($"{template}.r", Id(".r"), ForDagger(vfx, left: false), Slot.Root);
            CloneHand($"{template}.l", Id(".l"), ForDagger(vfx, left: true), Slot.Root);
            d.Low.Clone("templates", guid, template, AnimatedPairStarter, new JsonObject());
        }
        else CloneHand(template, guid, vfx, Slot.HandR);
        if (d.Held != HeldIn.None)
            PlaceHeld(d, path, template, new RigidLook(vfx.Slot is null or VfxSlot.Weapon, d.Model == null));
        d.Refs["equipment.visualEntity"] = guid.ToString();
        d.Low.Json["held"] = new JsonObject { ["template"] = template, ["vfx"] = vfx.Name };
    }

    // A consumable is held in no hand: its starter has no visual template. With a model of the mod's own, a look that says how it is carried ("None" is a
    // way too: without "carry" a model made to lie on the ground stays there, as before 33.28) and nothing that has given it a template already (a VFX,
    // moving parts, the block's own tweak), it gets one: the lit axe's template with the model in the right hand and the VFX taken off.
    private static void HeldModel(Draft d, FieldValues tweak)
    {
        if (!d.Carried || d.Model is not { } model || !Guid.TryParse(model, out _) || d.Refs.ContainsKey("equipment.visualEntity") || tweak.ContainsKey("equipment.visualEntity")) return;
        var template = $"{d.Game}.held";
        var guid = BlockIds.Derive(d.Ctx.Mod.Id, "template", $"{d.Key}.held");
        d.Low.Clone("templates", guid, template, HeldVfxStarter, new JsonObject { ["ModelResource.model"] = model }, removeComponents: ["VfxComponent", "VfxComponentResource"]);
        d.Refs["equipment.visualEntity"] = guid.ToString();
        d.Low.Json["held"] = new JsonObject { ["template"] = template };
    }

    private static void CheckVisual(BlockContext ctx, VisualBlock v)
    {
        if (v.Vfx is { } vfx) VfxData.Lower(ctx, vfx, "vfx", Slot.HandR);
        if (v.Animated is { } a) AnimatedParts(ctx, a, "animated", twoHands: true, graphNeeded: false);  // a glider's look needs no graph; what holds it asks where it is used
        if (v.Tint is { } t && !IsColour(t)) throw new BlockError(ctx.Block, "tint", $"\"{t}\" is not a colour: #rrggbb");
    }

    private static bool IsColour(string t) => t.Length == 7 && t[0] == '#' && t.Skip(1).All(Uri.IsHexDigit);

    /// <summary>"#rrggbb" as the game's keen::Color, opaque: 0xAABBGGRR, red in the low byte (docs/re/client-render.md).</summary>
    private static uint KeenColour(string t)
    {
        var rgb = Convert.ToUInt32(t[1..], 16);
        return 0xff000000u | (rgb & 0xff) << 16 | (rgb & 0xff00) | rgb >> 16;
    }

    private static void CheckHits(BlockContext ctx, OnHitBlock h)
    {
        if (!Enum.IsDefined(h.Targets)) throw new BlockError(ctx.Block, "targets", $"{h.Targets} is not a target filter (all, creatures, objects)");
        if (h.Vfx != null) VfxData.Lower(ctx, h.Vfx, "vfx");
    }

    private static void CheckWeaponStats(BlockContext ctx, WeaponStats s)
    {
        CheckLevel(ctx, s.Level, "level");
        if (s.Power is < 0) throw new BlockError(ctx.Block, "power", $"{s.Power} is less than 0");
        if (s.Block is < 0 or > 1) throw new BlockError(ctx.Block, "block", $"{s.Block} is outside 0..1");
        if (s.StaminaCost is < 0) throw new BlockError(ctx.Block, "staminaCost", $"{s.StaminaCost} is less than 0");
    }

    private static void CheckArmorStats(BlockContext ctx, ArmorStats s)
    {
        CheckLevel(ctx, s.Level, "level");
        if (s.Physical is < 0) throw new BlockError(ctx.Block, "physical", $"{s.Physical} is less than 0");
        if (s.Magical is < 0) throw new BlockError(ctx.Block, "magical", $"{s.Magical} is less than 0");
        CheckArmorResist(ctx, s, "resist");
    }

    private static void CheckArmorResist(BlockContext ctx, ArmorStats stats, string path)
    {
        if (stats.Resist is not { } r) return;
        foreach (var (field, value) in new[] { ("cut", r.Cut), ("pierce", r.Pierce), ("blunt", r.Blunt), ("fire", r.Fire), ("ice", r.Ice), ("shroud", r.Shroud), ("lightning", r.Lightning) })
            if (value is < 0) ctx.Tolerate($"{path}.{field}", $"{value} must be at least 0; it is used as written: armour below 0 against that kind");
    }

    private static void ApplyVisual(Draft d, PartRef<VisualBlock>? part, string path, bool armor = false)
    {
        if (part == null) return;
        var ctx = d.Ctx;
        var v = ctx.Part(part, path);
        if (v.Like is { } like)
        {
            var n = ctx.ItemName(like, $"{path}.like");
            d.Model = "item:" + n;
            d.Icon = "item:" + n;
        }
        if (v.Model is { } model)
        {
            if (model.EndsWith(".glb", StringComparison.OrdinalIgnoreCase) || model.EndsWith(".gltf", StringComparison.OrdinalIgnoreCase))
                throw new BlockError(ctx.Block, $"{path}.model", $"\"{model}\": a glTF is cooked before it can be named here: add a model step to assets/cook.json, serve it from assets/assets.json, and give its GUID (docs/kiln/modding/models.md)");
            d.Model = model;
            if (Guid.TryParse(model, out _)) ctx.Need(ClientsLevel.Mod, $"{path}.model", "a model of the mod's own has to be on every player's game: nothing can send it (an item's look, \"item:<name>\", asks no more than kiln)");
        }
        if (v.Icon is { } icon)
        {
            var owner = part.Name is { } n && n.IndexOf(':') is > 0 and var colon ? n[..colon] : ctx.Mod.Id;
            SetIcon(d, icon, $"{path}.icon", owner);
        }
        if (v.Dropped is { } dropped) d.Refs["iconModel"] = "item:" + ctx.ItemName(dropped, $"{path}.dropped");
        // A model of the mod's own lies on the ground as itself, unless Dropped names another; an "item:" model or Like takes
        // the other item's ground model with its look (the bundle copies iconModel).
        else if (v.Model is { } own && Guid.TryParse(own, out _)) d.Refs["iconModel"] = own;
        if (v.Tint is { } t)
        {
            if (!IsColour(t)) throw new BlockError(ctx.Block, $"{path}.tint", $"\"{t}\" is not a colour: #rrggbb");
            d.Fields["itemColorCombinationSetup.color0"] = (double)KeenColour(t);
            d.Fields["itemColorCombinationSetup.isSet"] = true;
        }
        if (v.Carry is { } carry) (d.Fields["equipment.primaryAnimationSet"], d.Carried) = (carry.Key, true);
        if (d.Glides) return;
        if (v.Animated is { } animated) AnimatedHeld(d, v, animated, $"{path}.animated");
        else if (v.Vfx is { } held)
        {
            if (armor) ctx.Warn($"{path}.vfx", "this effect is for a held item. For worn armor, use look.vfx. The armor still loads without this effect.");
            else HeldVfx(d, held, $"{path}.vfx");
        }
    }

    private static void ApplyLoot(Draft d, LootBlock? l)
    {
        if (l == null) return;
        var ctx = d.Ctx;
        if (l.StackMin is < 1) throw new BlockError(ctx.Block, "loot.stackMin", $"{l.StackMin} is less than 1");
        if (l.StackMax < l.StackMin) throw new BlockError(ctx.Block, "loot.stackMax", $"{l.StackMax} is less than stackMin {l.StackMin}");
        // without stackMin, 0.2.0-dev.30.6 passed it on: the game's roll orders the two bounds (from it up to the copied entry's smallest stack)
        if (l.StackMax is < 1) ctx.Tolerate("loot.stackMax", $"{l.StackMax} is less than 1; it goes to the game as written: a roll from it up to the copied entry's smallest stack");
        if (l.Like is { } like) d.Loot = new ItemLoot { Like = ctx.ItemName(like, "loot.like"), StackMin = l.StackMin, StackMax = l.StackMax };
        else if (l.StackMin != null || l.StackMax != null) throw new BlockError(ctx.Block, "loot.like", "stack sizes are for random loot: say which item's rolls it joins");
        if (l.Tables is not { Count: > 0 } tables)
        {
            if (l.Like == null && !l.Rolled) throw new BlockError(ctx.Block, "loot", "this loot goes nowhere: give it like, or tables");
            return;
        }
        d.Drops = new();
        for (var i = 0; i < tables.Count; i++)
        {
            var t = tables[i];
            var p = $"loot.tables[{i}]";
            if ((t.Table == null) == (t.DropsLike == null)) throw new BlockError(ctx.Block, p, "say table (a table's GUID) or dropsLike (an item), one of them");
            if (t.CountMin < 1) throw new BlockError(ctx.Block, $"{p}.countMin", $"{t.CountMin} is less than 1");
            if (t.CountMax < t.CountMin) throw new BlockError(ctx.Block, $"{p}.countMax", $"{t.CountMax} is less than countMin {t.CountMin}");
            if (t.Chance is < 0 or > 1) throw new BlockError(ctx.Block, $"{p}.chance", $"{t.Chance} is outside 0..1");
            if (t.Weight < 0) throw new BlockError(ctx.Block, $"{p}.weight", $"{t.Weight} is less than 0");
            d.Drops.Add(new ItemDrop(t.Table ?? "like:" + ctx.ItemName(t.DropsLike!.Value, $"{p}.dropsLike")) { CountMin = t.CountMin, CountMax = t.CountMax, Chance = t.Chance, Weight = t.Weight });
        }
    }

    // ---- recipes ------------------------------------------------------------------------------------------------

    private static void DefineRecipe(BlockContext ctx, Lowered low, string key, string item, RecipeBlock r)
    {
        if (r.Output != null) throw new BlockError(ctx.Block, "recipe.output", "this recipe makes this block: output is for a station's list of recipes");
        LowerRecipe(ctx, low, key, item + ".recipe", item, r, "recipe", null, false, r.Sheltered);
    }

    // ---- weapons ------------------------------------------------------------------------------------------------

    private static WeaponClass ClassOf(BlockContext ctx, WeaponClass c, string path)
    {
        if (c.Like == null)
            return c.Starter != null ? c : throw new BlockError(ctx.Block, path, $"a class starts from a premade: {string.Join(", ", WeaponClass.All.Select(x => x.Key))}");
        var start = WeaponClass.All.FirstOrDefault(x => x.Key == c.Like)
                   ?? throw new BlockError(ctx.Block, path, $"\"{c.Like}\" is not a class; there are {string.Join(", ", WeaponClass.All.Select(x => x.Key))}");
        return start with { Visual = c.Visual ?? start.Visual, Stats = c.Stats ?? start.Stats, Perks = c.Perks ?? start.Perks };
    }

    private static void WeaponFields(Draft d, WeaponClass cls, WeaponStats stats, IReadOnlyList<PerkRef>? perks, PartRef<VisualBlock>? visual, LootBlock? loot, RecipeBlock? recipe, DamageBlock? damage, int? power)
    {
        var ctx = d.Ctx;
        CheckLevel(ctx, stats.Level, "stats.level");
        if (power is < 0) throw new BlockError(ctx.Block, "stats.power", $"{power} is less than 0");
        if (stats.Block is < 0 or > 1) throw new BlockError(ctx.Block, "stats.block", $"{stats.Block} is outside 0..1");
        Gear(d, stats.Rarity, stats.Level, loot, recipe);
        if (damage != null)
        {
            AddDamageFields(d.Fields, damage, stats.Level);
            if (damage.Total <= 0 && power == null) throw new BlockError(ctx.Block, "stats.damage", "none of it hurts: give it a kind that does, or a power");
        }
        if (power is { } p)
        {
            d.Fields["damageSetup.speedMod"] = 1.0;
            d.Fields["damageSetup.dmgMod"] = GearMath.DmgModFor(p, stats.Level);
        }
        if (stats.Block is { } block) d.Fields["blockSetup.quality"] = block;
        if (stats.StaminaCost is { } stamina)
        {
            if (stamina < 0) throw new BlockError(ctx.Block, "stats.staminaCost", $"{stamina} is less than 0");
            d.Rules[$"impactValues.{ConfigStamina}"] = stamina;
        }
        d.Held = cls.Key == WeaponClass.Daggers.Key ? HeldIn.BothHands : HeldIn.OneHand;
        // a roll can give it any rarity, so every slot has to be filled (a class with a perk source fills them all anyway)
        PerkSlots(d, perks ?? cls.Perks, loot is { Rolled: true } ? Rarity.Legendary : stats.Rarity, cls.PerksFrom != null ? 1 : 5, cls.PerksFrom, "perks", "stats.rarity");
        ApplyVisual(d, visual ?? cls.Visual, visual != null ? "visual" : "class.visual");
        ApplyLoot(d, loot);
    }

    private static BlockHandle DefineWeapon(BlockContext ctx, Lowered low, string name, WeaponBlock w)
    {
        RequireName(ctx, w.Name, "a weapon");
        var cls = ClassOf(ctx, ctx.Part(w.Class, "class"), "class");
        if (cls.Key == WeaponClass.Wand.Key) throw new BlockError(ctx.Block, "class", "a wand's attacks are spells of its own: use a wand block (wands in JSON), with its primary attack");
        var key = w.Was ?? name;
        var d = new Draft(ctx, low, key, name, cls.Starter!);
        var stats = w.Stats != null ? ctx.Part(w.Stats, "stats") : cls.Stats != null ? ctx.Part(cls.Stats, "class.stats") : new WeaponStats();
        MaxHealthShares.Refuse(ctx, stats.Damage, "stats.damage");
        var power = stats.Power ?? (stats.Damage != null ? (int)Math.Round(stats.Damage.Total) : null);
        WeaponFields(d, cls, stats, w.Perks, w.Visual, w.Loot, w.Recipe, stats.Damage, power);
        // the starter's rows stay: the block's go into them by row id when content is ready (GearStats.cs)
        var rows = new List<JsonObject>();
        var modBonus = new Dictionary<Stat, double>();
        WeaponNumbers(d, cls, stats, rows, wand: false, modBonus);
        if (rows.Count > 0)
        {
            var merge = new JsonArray(rows.Select(r => (JsonNode)r).ToArray());
            var game = d.Game;
            low.AfterCommit(() => GearRuntime.AddRowMerge(ctx.Mod, game, merge));
            low.Json["rowMerge"] = merge.DeepClone();
        }
        d.Commit(w.Name, w.Description, w.Source);
        if (w.Moves != null) LowerMoves(d, w.Name, cls, w.Moves);
        Hosted(ctx, low, key, d.Guid, d.Game, ctx.HitsSpec(w.OnHit, "onHit"), ctx.HitsSpec(w.OnKill, "onKill"), ItemParts.HitSpec.Empty);
        ModBonuses(ctx, low, d.Guid, modBonus);
        if (w.Recipe != null) DefineRecipe(ctx, low, key, d.Game, w.Recipe);
        return new BlockHandle<WeaponBlock>(ctx.Mod.Id, name, d.Guid, d.Game, w);
    }

    // ---- wands --------------------------------------------------------------------------------------------------

    // The item's sequence slots on a wand starter: Primary, SpecialAbility, Primary while evading, Heavy while airborne, Heavy.
    private const int WandPrimary = 0, WandSpecial = 1, WandEvading = 2, WandAirborne = 3, WandHeavy = 4;

    private static BlockHandle DefineWand(BlockContext ctx, Lowered low, string name, WandBlock w)
    {
        RequireName(ctx, w.Name, "a wand");
        var cls = w.Class != null ? ClassOf(ctx, ctx.Part(w.Class, "class"), "class") : WeaponClass.Wand;
        var key = w.Was ?? name;
        var mod = ctx.Mod.Id;
        var d = new Draft(ctx, low, key, name, cls.Starter!);
        var stats = w.Stats != null ? ctx.Part(w.Stats, "stats") : cls.Stats != null ? ctx.Part(cls.Stats, "class.stats") : new WeaponStats();
        MaxHealthShares.Refuse(ctx, stats.Damage, "stats.damage");

        // a wand's own attacks roll its overcharge on every hit, as the game's wand projectiles do (only when it has one: else their programs are as before)
        var overcharge = stats.Overcharge is > 0;
        var first = LowerWandAttack(ctx, low, key, name, "primary", w.Primary, WandMoves.Bolt, main: true, overcharge);
        var primary = first.Sequence;
        var heavy = w.Heavy != null ? LowerWandAttack(ctx, low, key, name, "heavy", w.Heavy, WandMoves.Heavy, main: false, overcharge).Sequence : primary;
        var special = w.Special != null ? LowerWandAttack(ctx, low, key, name, "special", w.Special, WandMoves.Special, main: false, overcharge).Sequence : primary;
        var mainHit = first.Emitter.PrimaryDamage;

        // A real cast's main damage comes from the item, not the program (docs/re/abilities.md §2): the wand's power is its primary's number, in its kinds.
        var hurts = (int)Math.Round(mainHit?.Total ?? 0);
        if (stats.Power is { } said && mainHit != null && said != hurts)
            throw new BlockError(ctx.Block, "stats.power", $"{said}, while the primary attack's main damage says {hurts}: a wand's power is that number. Leave power out, or make them the same");
        var power = stats.Power ?? (mainHit != null ? hurts : null);
        WeaponFields(d, cls, stats, w.Perks, w.Visual, w.Loot, w.Recipe, mainHit ?? stats.Damage, power);
        d.Rules[$"sequences[{WandPrimary}].sequence"] = primary;
        d.Rules[$"sequences[{WandEvading}].sequence"] = primary;
        d.Rules[$"sequences[{WandHeavy}].sequence"] = heavy;
        d.Rules[$"sequences[{WandAirborne}].sequence"] = heavy;
        d.Rules[$"sequences[{WandSpecial}].sequence"] = special;
        // What the starter's rows said is the starter's: the tooltip says what this wand's primary does. The mana regeneration it gave is not this block's.
        d.Rules["impactValues.0x4e133b42"] = 0;
        var rows = new JsonArray { Row(RowMana, "Normal", w.Primary.Cast.ManaCost) };
        if (first.Emitter.FirstRadius is { } r) rows.Add(Row(RowRadius, "Float", (int)Math.Round(r * 100)));
        if (first.Emitter.FirstStatusSeconds is { } secs) rows.Add(Row(RowDebuffDuration, "Duration", (int)Math.Round(secs * 1000)));
        // the game's own "Multishot" row: the projectiles past one that the primary sends (its spread shot, its multishot)
        if (first.Shots > 1) rows.Add(Row(RowMultishot, "Normal", first.Shots - 1, true));
        var numbers = new List<JsonObject>();
        var modBonus = new Dictionary<Stat, double>();
        WeaponNumbers(d, cls, stats, numbers, wand: true, modBonus);
        foreach (var row in numbers) rows.Add(row);
        d.Rows = rows;
        d.Commit(w.Name, w.Description, w.Source);
        Hosted(ctx, low, key, d.Guid, d.Game, ctx.HitsSpec(w.OnHit, "onHit"), ctx.HitsSpec(w.OnKill, "onKill"), ItemParts.HitSpec.Empty);
        ModBonuses(ctx, low, d.Guid, modBonus);
        if (w.Recipe != null) DefineRecipe(ctx, low, key, d.Game, w.Recipe);
        return new BlockHandle<WandBlock>(mod, name, d.Guid, d.Game, w);
    }

    /// <summary>One attack: its flight, and a clone of the motion that sends it. No ammo item: the sequence names the template itself, so the attack does not depend on what the
    /// cast's trigger context carries, as an empty SpawnEntityEvent would (docs/re/abilities.md §2).</summary>
    private static (string Sequence, EffectEmitter Emitter, int Shots) LowerWandAttack(BlockContext ctx, Lowered low, string key, string name, string slot, WandAttack a, WandMoves motion, bool main,
        bool overcharge = false)
    {
        var mod = ctx.Mod.Id;
        var moves = a.Moves ?? motion;
        // JSON's object with no like: the attack's own motion, with what it changes
        if (moves.Key.Length == 0) moves = motion with { Animation = moves.Animation, HitAt = moves.HitAt };
        if (moves.HitAt is { } hit && a.Cast.ReleaseAt is { } release && Math.Abs(hit - release) > 1e-9)
            throw new BlockError(ctx.Block, $"{slot}.moves.hitAt", $"{hit} s, while cast.releaseAt says {release} s: both are the moment the attack leaves the wand. Give one of them, or the same number");
        var moved = moves.Animation != null || moves.HitAt != null ? CheckMove(ctx, moves.Animation, null, moves.HitAt, null, $"{slot}.moves") : null;
        if (a.Cast.ManaCost < 0) throw new BlockError(ctx.Block, $"{slot}.cast.manaCost", $"{a.Cast.ManaCost} is less than 0");
        if (a.Cast.ReleaseAt is <= 0) throw new BlockError(ctx.Block, $"{slot}.cast.releaseAt", $"{a.Cast.ReleaseAt} must be more than 0");
        if (a.Cast.Charges != null) throw new BlockError(ctx.Block, $"{slot}.cast.charges", "a wand has no charges: its attacks are its own");
        if (a.Cast.Channel != null) throw new BlockError(ctx.Block, $"{slot}.cast.channel", "a held cast is a staff spell's (SpellBlock): a wand's attack is not held");
        if (a.Cast.Aim != null || a.Cast.AimRadius != null || a.Cast.AimRange != null)
            throw new BlockError(ctx.Block, $"{slot}.cast.{(a.Cast.Aim != null ? "aim" : a.Cast.AimRadius != null ? "aimRadius" : "aimRange")}", "the ground ring is a staff spell's (SpellBlock): a wand's attack is aimed along the view");
        if (a.Cast.ChargeSeconds != null) throw new BlockError(ctx.Block, $"{slot}.cast.chargeSeconds", "a wand's charge time is its stats.chargeTime");
        if (a.Cast.StaminaCost < 0) throw new BlockError(ctx.Block, $"{slot}.cast.staminaCost", $"{a.Cast.StaminaCost} is less than 0");
        if (a.Cast.Animation is { } animation && animation != CastAnimation.FastBolt) throw new BlockError(ctx.Block, $"{slot}.cast.animation", "that is a staff's: a wand's motion is its attack's moves");
        if (a.Multishot is < 1 or > 255) throw new BlockError(ctx.Block, $"{slot}.multishot", $"{a.Multishot} is outside 1..255");
        // Each of the motion's own shots (the first Shots of Fires; the rest are skill-gated, as Arcane Proliferation's) sends Multishot projectiles,
        // and the attack's damage is split between them all, as the game's spread wands halve theirs (their projectiles' AttackMod 0.5).
        var each = a.Multishot ?? 1;
        var projectiles = Math.Max(1, moves.Shots) * each;
        var lowered = LowerDelivery(ctx, low, $"{key}.{slot}", $"{name}.{slot}", a.Delivery, $"{slot}.delivery", primary: main,
            hits: new HitScale(projectiles > 1 ? 1f / projectiles : 1f, overcharge),
            volley: (null, BlockIds.Derive(mod, "sequence", $"{key}.{slot}")), ownHits: true);
        var seqName = $"{mod}.{name}.{slot}";
        // The attack's VFX takes the place of the motion's first VFX event, at its time.
        var seqFields = a.Cast.Vfx is { } vfx ? VfxData.Notifier(ctx, VfxData.Lower(ctx, vfx, $"{slot}.cast.vfx", Slot.HandR), seqName) : new JsonObject();
        low.Clone("sequences", BlockIds.Derive(mod, "sequence", $"{key}.{slot}"), seqName, moves.Sequence, seqFields);
        // A clone can name another clone once both are registered: a rule, not a field. A time and a cost are ordinary values.
        var rules = new JsonObject();
        var template = lowered.PlacedEntity.ToString();
        foreach (var i in moves.Fires)
        {
            rules[$"events[SpawnEntityEvent#{i}].templateReference"] = template;
            rules[$"events[SpawnEntityEvent#{i}].ignoreSpawnVelocity"] = true;
            rules[$"events[SpawnEntityEvent#{i}].spawnVelocity.z"] = (double)lowered.Speed;
            rules[$"events[SpawnEntityEvent#{i}].requiredEntityTag"] = "none";
        }
        foreach (var i in moves.Silenced) rules[$"events[SpawnEntityEvent#{i}].chance"] = 0;
        if (each > 1)
            foreach (var i in moves.Fires.Take(Math.Max(1, moves.Shots)))
            {
                rules[$"events[SpawnEntityEvent#{i}].minSpawnCount"] = each;
                rules[$"events[SpawnEntityEvent#{i}].maxSpawnCount"] = each;
                // a fan: each projectile a yaw of its own, up to 5 degrees a projectile to either side
                rules[$"events[SpawnEntityEvent#{i}].randomOrientationOffset.minY"] = -5.0 * (each - 1);
                rules[$"events[SpawnEntityEvent#{i}].randomOrientationOffset.maxY"] = 5.0 * (each - 1);
            }
        if (a.Cast.ManaCost > 0) rules["events[PayUsageCost#0].impactValues.0xaf236ece"] = a.Cast.ManaCost;
        if (a.Cast.StaminaCost > 0) rules["events[PayUsageCost#0].impactValues.0x727d7f78"] = a.Cast.StaminaCost;
        // Last, and all of the motion's shots, the silenced too, so that they keep their order: a time change re-sorts the events, and [Type#k] counts in the current order,
        // also where a client applies them. Moved later, the last goes first and each move leaves the earlier ones where they are; moved earlier, the other way round.
        // With moves.hitAt the whole motion is retimed when content is ready (MoveTiming), its shots landing on it; releaseAt alone moves the shots only.
        if (a.Cast.ReleaseAt is { } at && moves.HitAt == null)
        {
            var shots = moves.Fires.Concat(moves.Silenced).Order();
            foreach (var i in at >= moves.ReleaseSeconds ? shots.Reverse() : shots) rules[$"events[SpawnEntityEvent#{i}].time"] = at;
        }
        low.AfterCommit(() => BlockRuntime.AddRules(ctx.Mod, "sequences", seqName, rules));
        (low.Json["sequenceRules"] ??= new JsonObject()).AsObject()[slot] = rules.DeepClone();
        if (moved != null || moves.HitAt != null) CastMoves(ctx, low, $"{slot}.moves", seqName, moves.Key, moves.Sequence, moved, moves.HitAt, e => e.Type == "SpawnEntityEvent" && moves.Fires.Contains(e.K));
        return (seqName, lowered.Emitter, projectiles);
    }

    // ---- armor --------------------------------------------------------------------------------------------------

    private static ArmorSlot SlotOf(BlockContext ctx, ArmorSlot c, string path)
    {
        if (c.Like == null)
            return c.Starter != null ? c : throw new BlockError(ctx.Block, path, $"a slot starts from a premade: {string.Join(", ", ArmorSlot.All.Select(x => x.Key))}");
        var start = ArmorSlot.All.FirstOrDefault(x => x.Key == c.Like)
                   ?? throw new BlockError(ctx.Block, path, $"\"{c.Like}\" is not a slot; there are {string.Join(", ", ArmorSlot.All.Select(x => x.Key))}");
        return start with { Visual = c.Visual ?? start.Visual, Stats = c.Stats ?? start.Stats };
    }

    private static BlockHandle DefineArmor(BlockContext ctx, Lowered low, string name, ArmorBlock a)
    {
        RequireName(ctx, a.Name, "a piece of armor");
        var slot = SlotOf(ctx, ctx.Part(a.Slot, "slot"), "slot");
        var key = a.Was ?? name;
        var stats = a.Stats != null ? ctx.Part(a.Stats, "stats") : slot.Stats != null ? ctx.Part(slot.Stats, "slot.stats") : new ArmorStats();
        CheckLevel(ctx, stats.Level, "stats.level");
        if (stats.Physical is < 0) throw new BlockError(ctx.Block, "stats.physical", $"{stats.Physical} is less than 0");
        if (stats.Magical is < 0) throw new BlockError(ctx.Block, "stats.magical", $"{stats.Magical} is less than 0");
        CheckArmorResist(ctx, stats, "stats.resist");

        var d = new Draft(ctx, low, key, name, slot.Starter!);

        Gear(d, stats.Rarity, stats.Level, a.Loot, a.Recipe);
        void Armor(string field, int? n)
        {
            if (n is { } v) d.Fields[$"armorSetup.distribution.{field}"] = GearMath.ArmorShare(v, stats.Level);
        }
        Armor("physical", stats.Physical);
        Armor("magical", stats.Magical);
        if (stats.Resist is { } r)
        {
            Armor("cut", r.Cut); Armor("pierce", r.Pierce); Armor("blunt", r.Blunt);
            Armor("fire", r.Fire); Armor("ice", r.Ice); Armor("fog", r.Shroud); Armor("lightning", r.Lightning);
        }
        d.Rules[$"impactValues.0x{ConfigLevel:x8}"] = stats.Level;     // the tooltip's Item Level row follows it

        // What the starter gives that the block does not say is not given. The tooltip says what this piece does.
        var bonus = stats.Bonus?.ToList() ?? [];
        foreach (var c in slot.ClearConfigs)
            if (!bonus.Any(b => string.Equals(b.Key.Config, c, StringComparison.OrdinalIgnoreCase))) d.Rules[$"impactValues.{c}"] = 0;
        var rows = new JsonArray { Row($"0x{RowItemLevel:x8}", "Normal", stats.Level) };
        // a mod's own attribute (EquipBonus.Of) is the item's mod attribute bonus (ModBonuses), the game's configs and rows go into the item
        var modBonus = new Dictionary<Stat, double>();
        var bonusRows = new List<JsonObject>();
        Bonuses(d, stats.Bonus, "stats.bonus", bonusRows, modBonus);
        foreach (var row in bonusRows) rows.Add(row);
        d.Rows = rows;
        PlacedLook? cloak = null;
        if (slot.Key == ArmorSlot.Cloak.Key)
        {
            CloakPerks(d, a.Perks, stats.Rarity);
            var (look, owner, path) = CloakLook(ctx, a, slot, out var visual);
            ApplyVisual(d, visual, a.Visual != null ? "visual" : "slot.visual", armor: true);
            cloak = ApplyCloak(d, look, owner, path, tinted: visual != null && ctx.Part(visual, "visual").Tint != null);
        }
        else
        {
            PerkSlots(d, a.Perks, stats.Rarity, 5, null, "perks", "stats.rarity");
            ArmorLooks(d, a, slot);
        }
        ApplyLoot(d, a.Loot);
        d.Commit(a.Name, a.Description, a.Source);
        var taken = ctx.HitsSpec(a.OnHitTaken, "onHitTaken");
        if (cloak != null)
        {
            CommitCloak(d, cloak, name, a.Name);
            CloakProgram(ctx, low, key, d.Guid, d.Game, stats, modBonus, taken);
        }
        else Hosted(ctx, low, key, d.Guid, d.Game, ItemParts.HitSpec.Empty, ItemParts.HitSpec.Empty, taken);
        ModBonuses(ctx, low, d.Guid, modBonus);
        if (a.Recipe != null) DefineRecipe(ctx, low, key, d.Game, a.Recipe);
        return new BlockHandle<ArmorBlock>(ctx.Mod.Id, name, d.Guid, d.Game, a);
    }

    private static ArmorLook? SetLook(BlockContext ctx, PartRef<ArmorSet>? set, ArmorSlot slot)
    {
        if (set == null) return null;
        var s = ctx.Part(set, "set");
        return slot.Key switch { "head" => s.Head, "chest" => s.Chest, "arms" => s.Arms, "legs" => s.Legs, "feet" => s.Feet, "cloak" => s.Cloak, _ => null };
    }

    // ---- items --------------------------------------------------------------------------------------------------

    /// <summary>The most charges a water container can hold and still show players what it has: the game sends them charges × 64 as a 16-bit number,
    /// which stops at 65,535 (1,023 × 64 = 65,472). Lab: a can of 1,024 has 65,536 on the server and shows 65,535.</summary>
    internal const int MaxHolds = 1023;
    /// <summary>With <see cref="ItemBlock.LargeHolds"/>: the game keeps a container's water as charges × 64 in a u32 on the server.</summary>
    internal const int MaxLargeHolds = 65535;
    /// <summary><see cref="ItemBlock.Flow"/>'s range. At 8 a can moves 256 a step (4 charges), the fill and pour programs' own default.</summary>
    internal const double MinFlow = 0.25, MaxFlow = 8;
    /// <summary>Volume (0xd8f493f3), read from the used item: what one step moves, filling or pouring, at open water (programs ac68f1d4, 408ae9a0) and at a prop
    /// (TransferFuelEvent, actor_interaction). A Sint32: the event reads it raw (docs/re/items.md, "Water containers").</summary>
    private const uint ConfigVolume = 0xd8f493f3;

    // A torch's burn time: the tooltip's Duration row reads it (TimeImpactConfig, seconds).
    private const uint ConfigBurnTime = 0x45ab43e7, ConfigRakePower = 0xadb211a3, ConfigHookRange = 0xb78235f8, ConfigHookRange2 = 0xf76c843c;

    private static void ApplyTool(Draft d, ItemBlock b)
    {
        var ctx = d.Ctx;
        var t = b.Tool!;
        var c = t.Harvests;
        void Not(bool has, string field, string why)
        {
            if (has) throw new BlockError(ctx.Block, $"tool.{field}", $"a {c.Key} has no {field}: {why}");
        }
        Not(t.Power != null && c.Use is not (ToolUse.Harvest or ToolUse.Flatten), "power", "that is for an axe, a pickaxe, a sieve or a rake");
        Not(t.Range != null && c.Use is not (ToolUse.Flatten or ToolUse.Hook), "range", "that is for a rake or a grappling hook");
        Not(t.Durability != null && c.Use != ToolUse.Light, "durability", "only the game's torches burn down over time; the game wears the others by its own rule (the world's durability setting), with no number of the item's own");
        Not(t.BreaksInto != null && !c.Gear && c.Use != ToolUse.Light, "breaksInto", "it has no durability to run out");
        Not(t.Fishing != null && c.Use != ToolUse.Fish, "fishing", "that is for a fishing rod");
        if (t.WearPerDebit is { } wear)
        {
            Not(!c.Gear, "wearPerDebit", "the game debits durability per use only on a tool with a level and enhancement slots (a torch burns down: durability)");
            if (wear is < 0 or > ToolWearRuntime.MaxCost) throw new BlockError(ctx.Block, "tool.wearPerDebit", $"{wear} is outside 0..{ToolWearRuntime.MaxCost}");
            // a server's behaviour, not content: nothing of it is in what the block lowers to for players' games. Set once the block is committed, where a server world runs
            var (blocks, block, item) = (ctx.Mod, ctx.Block, BlockIds.Fnv(d.Guid));
            d.Low.Json["toolWear"] = new JsonObject { ["perDebit"] = wear };
            d.Low.AfterCommit(() => ToolWearRuntime.Add(blocks, block, item, wear));
        }
        if (c.Gear)
        {
            // an axe, a pickaxe, a sieve, a rake: an item entity with a level, a rarity and enhancement slots
            var rarity = b.Rarity ?? Rarity.Common;
            var lvl = b.Level ?? 1;
            Gear(d, rarity, lvl, b.Loot, b.Recipe);
            PerkSlots(d, null, rarity, c.Slots, null, "perks", "rarity");
            d.Rules[$"impactValues.0x{ConfigLevel:x8}"] = lvl;
        }
        else
        {
            if (b.Rarity is { } rarity) d.Fields["rarity"] = rarity.ToString();
            if (b.Loot is { Rolled: true }) throw new BlockError(ctx.Block, "loot.rolled", $"a {c.Key} has no level or enhancements to roll");
            if (b.Level is { } lvl)
            {
                d.Fields["itemLevelRange.minLevel"] = lvl;
                d.Fields["itemLevelRange.maxLevel"] = lvl;
            }
        }
        if (t.Power is { } p)
        {
            if (p <= 0) throw new BlockError(ctx.Block, "tool.power", $"{p} must be more than 0");
            if (c.Use == ToolUse.Flatten)
            {
                // the strength the rake's program flattens with; the tooltip's second row shows it
                d.Rules[$"impactValues.0x{ConfigRakePower:x8}"] = p;
            }
            else
            {
                var f = (double)p / c.MainPower;
                d.Fields["damageSetup.distribution.woodDamage"] = (int)Math.Round(c.WoodDamage * f);
                d.Fields["damageSetup.distribution.stoneDamage"] = (int)Math.Round(c.StoneDamage * f);
                d.Fields["damageSetup.distribution.metalDamage"] = (int)Math.Round(c.MetalDamage * f);
                if (c.Digs)
                {
                    // How deep it digs by the hardness of what it hits (Pickaxe T1 to T7 in the game's own data: 80..100, 65..100, 50..100, 30..90, 10..80).
                    string[] hard = ["softDamage", "slightlyHardDamage", "moderatelyHardDamage", "hardDamage", "veryHardDamage"];
                    int[] at1 = [80, 65, 50, 30, 10];
                    for (var i = 0; i < 5; i++)
                    {
                        var dig = (int)Math.Min(100, Math.Round(at1[i] * f));
                        d.Rules[$"impactValues.0x928ebfe3.value.{hard[i]}"] = dig;
                        d.Rules[$"impactValues.0x6e279a98.value.{hard[i]}"] = dig * 7;
                    }
                }
            }
        }
        if (t.StaminaCost is { } stamina)
        {
            if (stamina < 0) throw new BlockError(ctx.Block, "tool.staminaCost", $"{stamina} is less than 0");
            if (c.Use is ToolUse.Fish or ToolUse.Light) throw new BlockError(ctx.Block, "tool.staminaCost", $"a {c.Key} costs no stamina to use");
            d.Rules[$"impactValues.{ConfigStamina}"] = stamina;
        }
        if (t.Range is { } range)
        {
            if (double.IsNaN(range) || range <= 0 || range > 32) throw new BlockError(ctx.Block, "tool.range", $"{range} is outside 0..32 metres");
            if (c.Use == ToolUse.Flatten)
            {
                d.Rules["impactValues.RangeTerraforming"] = range;
                d.Rules["impactValues.RangeTerraformingFlatten"] = range;
                // the box the cursor shows where it will flatten
                d.DataRules["equipment.placementColliders[0].dataArray[0].shape.halfSize.x"] = range;
                d.DataRules["equipment.placementColliders[0].dataArray[0].shape.halfSize.z"] = range;
                d.DataRules["equipment.placementColliders[0].joltObjects[0].hash"] = (double)BlockIds.Fnv(BlockIds.Derive(ctx.Mod.Id, "collider", $"{d.Key}:rake:{BitConverter.DoubleToInt64Bits(range):x16}"));
            }
            else
            {
                d.Rules[$"impactValues.0x{ConfigHookRange:x8}"] = range;
                d.Rules[$"impactValues.0x{ConfigHookRange2:x8}"] = range;
            }
        }
        if (t.Durability is { } seconds)
        {
            if (!double.IsFinite(seconds) || seconds <= 0 || seconds > int.MaxValue) throw new BlockError(ctx.Block, "tool.durability", $"{seconds} must be more than 0 seconds and at most {int.MaxValue}");
            d.Rules[$"impactValues.0x{ConfigBurnTime:x8}"] = seconds;
            // the torch's second row is its Duration, which doesn't follow the config by itself
            d.DataRules["uiValues[1].value"] = (int)Math.Round(seconds);
        }
        if (t.BreaksInto is { } into)
        {
            // a reference by GUID: an item of a mod has its own now, a game item's is known when content is ready
            var target = ctx.ItemName(into, "tool.breaksInto");
            // (kiln.content takes a new item's GUID once that item is in the registry; kiln.gamedata only the game's loaded items)
            if (ctx.Find(into.Value, "tool.breaksInto") is { } own) d.Refs["exchangeOnBroken"] = own.Guid.ToString();
            else
            {
                var mod = ctx.Mod;
                var block = ctx.Block;
                var game = d.Game;
                d.Low.AfterCommit(() => BlockRuntime.AddReady(mod, problem =>
                {
                    if (Content.ItemData.Get(target) is not { } item) problem($"block {block}, tool.breaksInto: {RunningGame.NoNamed("item", target)}");
                    else BlockRuntime.AddRules(mod, "itemdata", game, new JsonObject { ["exchangeOnBroken"] = item.Guid.ToString() });
                }));
            }
            d.Low.Json["breaksInto"] = target;
        }
        if (t.Fishing is { } fish)
        {
            if (fish.Strength is { } st)
            {
                if (!double.IsFinite(st) || st <= 0 || st > float.MaxValue) throw new BlockError(ctx.Block, "tool.fishing.strength", $"{st} must be more than 0 and fit a finite float");
                d.Rules["impactValues.FishingStrength"] = st;
            }
            if (fish.Endurance is { } en)
            {
                if (!double.IsFinite(en) || en <= 0 || en > float.MaxValue) throw new BlockError(ctx.Block, "tool.fishing.endurance", $"{en} must be more than 0 and fit a finite float");
                d.Rules["impactValues.FishingEndurance"] = en;
            }
        }
    }

    private static ItemKind KindOf(ItemBlock b) => b.Kind
        ?? (b.Tool != null ? ItemKind.Tool : b.Ammo != null ? ItemKind.Ammo : b.Feeds != null ? ItemKind.Food : b.Heals != null || b.OnUse != null ? ItemKind.Consumable : ItemKind.Material);

    private static BlockHandle DefineItem(BlockContext ctx, Lowered low, string name, ItemBlock b)
    {
        RequireName(ctx, b.Name, "an item");
        var kind = KindOf(b);
        void Only(bool has, string field, params ItemKind[] kinds)
        {
            if (has && !kinds.Contains(kind)) throw new BlockError(ctx.Block, field, $"a {kind.Key} has no {field}: that is for a {string.Join(" or ", kinds.Select(x => x.Key))}");
        }
        Only(b.Heals != null, "heals", ItemKind.Consumable, ItemKind.Food);
        Only(b.OnUse != null, "onUse", ItemKind.Consumable, ItemKind.Food);
        Only(b.Feeds != null, "feeds", ItemKind.Food);
        Only(b.OnEat != null, "onEat", ItemKind.Consumable, ItemKind.Food);
        Only(b.CanEat != null, "canEat", ItemKind.Consumable, ItemKind.Food);
        Only(b.Fuel != null, "fuel", ItemKind.Material);
        Only(b.Comfort != null, "comfort", ItemKind.Material);
        Only(b.Tool != null, "tool", ItemKind.Tool);
        Only(b.Ammo != null, "ammo", ItemKind.Ammo);
        Only(b.Holds != null, "holds", ItemKind.WateringCan, ItemKind.WaterPouch);
        Only(b.Flow != null, "flow", ItemKind.WateringCan, ItemKind.WaterPouch);
        if (kind == ItemKind.Tool && b.Tool == null) throw new BlockError(ctx.Block, "tool", "a tool says what it harvests");
        if (kind == ItemKind.Food && b.Feeds == null) throw new BlockError(ctx.Block, "feeds", "food says what status eating it gives");
        if (kind == ItemKind.Consumable && b.Heals == null && b.OnUse == null) throw new BlockError(ctx.Block, "onUse", "using this would do nothing: give it heals or onUse");
        if (b.Heals is <= 0) throw new BlockError(ctx.Block, "heals", $"{b.Heals} must be more than 0");
        if (b.Fuel is <= 0) throw new BlockError(ctx.Block, "fuel", $"{b.Fuel} must be more than 0");
        if (b.Comfort is < 0) throw new BlockError(ctx.Block, "comfort", $"{b.Comfort} is less than 0");
        if (b.Stack is < 1 or > 65535) throw new BlockError(ctx.Block, "stack", $"{b.Stack} is outside 1..65535");
        if ((kind == ItemKind.Tool || kind.HoldsWater) && b.Stack is > 1) throw new BlockError(ctx.Block, "stack", $"a {kind.Key} has an item entity of its own: it does not stack");
        if (b.LargeHolds && b.Holds == null) throw new BlockError(ctx.Block, "largeHolds", "largeHolds says holds may go past 1,023: give holds");
        if (b.LargeHolds ? b.Holds is < 1 or > MaxLargeHolds : b.Holds is < 1 or > MaxHolds)
            throw new BlockError(ctx.Block, "holds", b.LargeHolds
                ? $"{b.Holds} is outside 1..{MaxLargeHolds}"
                : $"{b.Holds} is outside 1..{MaxHolds}: a player's game is sent a container's water as charges × 64 in 16 bits, which stop at 65,535, " +
                  $"so above {MaxHolds} charges it would show the container full until it is down to {MaxHolds} (largeHolds lifts the limit for a mod " +
                  "that sends Kiln players the true value)");
        if (b.Flow is { } fl && (double.IsNaN(fl) || fl < MinFlow || fl > MaxFlow))
            throw new BlockError(ctx.Block, "flow", $"{fl} is outside {MinFlow}..{MaxFlow}: a multiple of the game's own rate");
        if (b.Level is { } level) CheckLevel(ctx, level, "level");

        var key = b.Was ?? name;
        var mod = ctx.Mod.Id;
        var healPotion = kind == ItemKind.Consumable && b.Heals != null;
        var starter = kind == ItemKind.Tool ? b.Tool!.Harvests.Starter : healPotion ? "Consumable_Potion_Health_T1" : kind.Starter;
        var held = kind == ItemKind.Tool ? HeldIn.OneHand : kind == ItemKind.Ammo || kind.HoldsWater ? HeldIn.RigidOnly : HeldIn.None;
        var d = new Draft(ctx, low, key, name, starter) { Texts = b.Texts, Held = held, VanillaLook = b.VanillaLook, Glides = b.Tool?.Harvests.Use == ToolUse.Glide };
        d.Guid = LegacyIdentities.Claim(ctx, "item", b.Identity, "identity", d.Guid);
        if (b.Stack is { } stack) d.Fields["maxStackSize"] = stack;
        ApplyVisual(d, b.Visual, "visual");
        var wing = d.Glides ? ApplyWing(d, b) : null;
        if (kind.HandLess) HeldModel(d, b.Tweak);
        ApplyLoot(d, b.Loot);
        if (kind.Water is { } water && b.Holds is { } holds)
        {
            // The water is in the item's own entity, from a template every can (or pouch) of the game shares: a clone of it holds this much, and the
            // game's own keep theirs. The game keeps charges × 64 (docs/re/items.md, "Water containers").
            var holder = BlockIds.Derive(mod, "template", $"{key}.water");
            low.Clone("templates", holder, $"{mod}.{name}.water", water, new JsonObject { ["FuelSetup.maxFuelCharges"] = holds });
            d.Refs["pidEntity"] = holder.ToString();
        }
        if (kind.HoldsWater && b.Flow is { } flow)
            d.Rules[$"impactValues.0x{ConfigVolume:x8}"] = Math.Max(1, (int)Math.Round(kind.Volume * flow));   // Volume: the fill and pour programs move this much a step

        if (kind == ItemKind.Tool) ApplyTool(d, b);
        else
        {
            if (b.Rarity is { } rarity) d.Fields["rarity"] = rarity.ToString();
            if (b.Loot is { Rolled: true }) throw new BlockError(ctx.Block, "loot.rolled", "only gear rolls a level and a rarity");
        }

        if (kind == ItemKind.Ammo)
        {
            var lvl = b.Level ?? 1;
            d.Fields["itemLevelRange.minLevel"] = lvl;
            d.Fields["itemLevelRange.maxLevel"] = lvl;
            if (b.Ammo is { } am)
            {
                if (am.Power is < 0) throw new BlockError(ctx.Block, "ammo.power", $"{am.Power} is less than 0");
                MaxHealthShares.Refuse(ctx, am.Damage, "ammo.damage");
                if (am.Damage != null) AddDamageFields(d.Fields, am.Damage, lvl);
                if (am.Power is { } p)
                {
                    d.Fields["damageSetup.speedMod"] = 1.0;
                    d.Fields["damageSetup.dmgMod"] = GearMath.DmgModFor(p, lvl);
                }
                if (am.Delivery != null)
                {
                    var flight = LowerDelivery(ctx, low, key, name, am.Delivery, "ammo.delivery", volley: (d.Guid, null), ownHits: true);
                    d.Refs["equipment.placedEntity"] = flight.PlacedEntity.ToString();
                    d.Fields["equipment.placedEntityLocalSpawnVelocity.z"] = LaunchSpeed(flight, channel: false);  // with a zero, the bow's
                }
            }
        }
        else if (b.Level is { } lv && kind != ItemKind.Tool)
        {
            d.Fields["itemLevelRange.minLevel"] = lv;
            d.Fields["itemLevelRange.maxLevel"] = lv;
        }

        if (b.Fuel is { } fuel)
        {
            d.Fields["fuelSetup.burnTime"] = fuel;
            d.Fields["fuelSetup.energyOutput"] = 1000;
            d.Fields["fuelSetup.isSet"] = true;
        }
        if (b.Comfort is { } comfort)
        {
            d.Fields["comfortSetup.comfortAmount"] = comfort;
            d.Fields["comfortSetup.isSet"] = true;
        }

        if (b.Heals is { } heals) d.Rules["impactValues.0xbbe4bf53"] = heals;     // HealthChange: the game's use programs read it, and the tooltip's Health row follows it
        var useSequence = kind == ItemKind.Food ? "UseItem_Food_Buff" : healPotion ? "UseItem_Potion_Health" : "UseItem_Potion_Antidote_RemovePoison";
        var clone = kind == ItemKind.Food || b.OnUse != null;
        var sequence = $"{mod}.{name}.use";
        var seqRules = new JsonObject();
        if (kind == ItemKind.Food)
        {
            var (status, seconds) = ctx.Status(b.Feeds!, "feeds");
            var buff = $"0x{BlockIds.Fnv(status):x8}";
            seqRules["events[ApplyBuffEvent#0].buffTypeOverride"] = status.ToString();
            d.DataRules["equipment.appliedBuff"] = status.ToString();
            d.Rules[$"impactValues.0x{ConfigFoodDuration:x8}"] = seconds > 0 ? seconds : PlayerTriggers.WhileSeconds;
            var rows = new JsonArray { Row($"0x{RowDuration:x8}", "Duration", (int)Math.Round(seconds * 1000)) };
            if (b.Heals is { } hp) rows.Add(Row($"0x{RowHealth:x8}", "Normal", hp));
            d.Rows = rows;
            low.AfterCommit(() => BlockRuntime.AddRules(ctx.Mod, "buffs", buff, new JsonObject { ["slot"] = "Food" }));
        }
        if (clone)
        {
            var fields = new JsonObject();
            if (b.OnUse is { Count: > 0 } onUse)
            {
                var effects = onUse;
                if (b.Heals is { } h) effects = [new EffectBlock { Heal = h }, .. onUse];    // the program takes over from the game's, which read the config
                var (program, blob, _, listing) = EffectEmitter.SelfProgram(ctx, $"{key}.use", effects, "onUse");
                low.Program(program, $"{key}.use", blob, listing);
                fields["events[SpawnImpact#0].impact"] = program.ToString();
                // A potion that is only OnUse starts from the antidote, which has no rows: the tooltip says what a use gives, as the game's potions do.
                // A heal potion keeps the Health row its HealthChange config fills.
                if (kind == ItemKind.Consumable && b.Heals == null && UseRows(ctx, onUse) is { } useRows) d.Rows = useRows;
            }
            low.Clone("sequences", BlockIds.Derive(mod, "sequence", $"{key}.use"), sequence, useSequence, fields);
            if (seqRules.Count > 0) low.AfterCommit(() => BlockRuntime.AddRules(ctx.Mod, "sequences", sequence, seqRules));
            d.Rules["sequences[0].sequence"] = sequence;
        }

        d.Commit(b.Name, b.Description, b.Source);
        PlayerTriggers.DefineForItem(ctx, low, key, d.Game, b);
        if (b.Recipe != null) DefineRecipe(ctx, low, key, d.Game, b.Recipe);
        return new BlockHandle<ItemBlock>(mod, name, d.Guid, d.Game, b) { Wing = wing };
    }

    /// <summary>The tooltip rows of what using an item always gives its user: the Health, Mana and Stamina the game's potions show (signed, as theirs).
    /// An effect with a <see cref="EffectBlock.Chance"/> is not promised; an area's effects are for others. Null: nothing to show.</summary>
    private static JsonArray? UseRows(BlockContext ctx, IReadOnlyList<EffectRef> onUse)
    {
        int health = 0, mana = 0, stamina = 0;
        void Add(IReadOnlyList<EffectRef>? effects, string path)
        {
            if (effects == null) return;
            for (var i = 0; i < effects.Count; i++)
            {
                var e = ctx.Effect(effects[i], $"{path}[{i}]");
                if (e.Chance != null) continue;
                health += (e.Heal ?? 0) + (e.Restores?.Health ?? 0);
                mana += e.Restores?.Mana ?? 0;
                stamina += e.Restores?.Stamina ?? 0;
                Add(e.Then, $"{path}[{i}].then");
            }
        }
        Add(onUse, "onUse");
        var rows = new JsonArray();
        foreach (var (bonus, value) in new[] { (EquipBonus.Health, health), (EquipBonus.Mana, mana), (EquipBonus.Stamina, stamina) })
            if (value != 0)
            {
                var row = Row($"0x{bonus.Row:x8}", "Normal", value);
                row["isSigned"] = true;
                rows.Add(row);
            }
        return rows.Count > 0 ? rows : null;
    }

    // ---- what follows the wielder ----------------------------------------------------------------------------------

    private static void Hosted(BlockContext ctx, Lowered low, string key, Guid item, string game, ItemParts.HitSpec onHit, ItemParts.HitSpec onKill,
        ItemParts.HitSpec onHitTaken)
    {
        if (onHit.Count == 0 && onKill.Count == 0 && onHitTaken.Count == 0) return;
        // (before 0.2.0-dev.32.37's item bonuses a mod attribute's gear bonus was applied here, by this program; it is the item's data now:
        // ModBonuses, GearStats.cs)
        var (program, blob, _, listing) = EffectEmitter.WielderProgram(ctx, $"{key}.onhit",
            onHit.Effects, "onHit", onKill.Effects, "onKill", onHitTaken.Effects, "onHitTaken",
            onHitTargets: onHit.Targets, onKillTargets: onKill.Targets, onHitTakenTargets: onHitTaken.Targets);
        low.Program(program, $"{key}.onhit", blob, listing);
        low.Json["onHitProgram"] = program.ToString();
        low.AfterCommit(() => BlockRuntime.AddWeapon(ctx.Mod, BlockIds.Fnv(item), program, game));
    }
}

/// <summary>The game numbers armour follows from: read once through the balance registry (balance.gear.armorOffset and
/// armorGradient, the Gate's one reader), and a game update that changes them is reported rather than silently changing what
/// authors wrote.</summary>
internal static class ItemChecks
{
    private static bool _hooked;

    public static void Once(Lowered low)
    {
        low.AfterCommit(() =>
        {
            if (_hooked) return;
            _hooked = true;
            BlocksBridge.OnReady(() =>
            {
                BlockRuntime.CheckCurve(damage: false, armor: true);
                return true;
            });
        });
    }
}
