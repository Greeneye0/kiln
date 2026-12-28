// SPDX-License-Identifier: MIT
// New items and recipes (Forge's DeferredRegister): the managed face of kiln.content v3 define / definitions
// (native/services/content/newcontent.cpp; usage: docs/kiln/services/content.md "New items and recipes").
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Kiln;

/// <summary>
/// A new item: a clone of an existing item (<see cref="BaseOn"/>: its model, icon, behaviour and stats) under a fixed
/// GUID of its own, with its own debug name, texts and field values. Register it with
/// <c>Content.Items.Register(def)</c>, best in <c>OnLoad</c>.
/// </summary>
/// <remarks>
/// <para>The item id is FNV-1a over the GUID (the game's own ItemId), so the server and every client that registers
/// the same definition agree on it, and saved stacks find the item again after a restart. Never change the GUID of a
/// released item: saves store the id.</para>
/// <para>Install the mod on the server and on the clients (<c>"side": "both"</c>): the client needs the definition to
/// show the item (name, icon, tooltip) and the recipe.</para>
/// </remarks>
public sealed record ItemDefinition
{
    /// <summary>The fixed GUID of the item (never change it once released).</summary>
    public required Guid Guid { get; init; }

    /// <summary>The debug name (<c>A-Z a-z 0-9 _ - .</c>), unique: how packs, recipes and admin tools name the item.</summary>
    public required string Name { get; init; }

    /// <summary>The item to clone: debug name (<c>Weapon_T1_1H_SwordEpic_01</c>), <c>"0x…"</c> id or GUID.</summary>
    public required string BaseOn { get; init; }

    /// <summary>The name players see (all languages). Null: the base item's.</summary>
    public string? DisplayName { get; init; }

    /// <summary>The tooltip description. Null: the base item's. Empty: none.</summary>
    public string? Description { get; init; }

    /// <summary>Where to get it, in the tooltip (all languages). Null: nothing: a new item does not take the base's.</summary>
    public string? Source { get; init; }

    /// <summary>The lore text. Null: the base item's.</summary>
    public string? Lore { get; init; }

    /// <summary>Field values that differ from the base item, by path (<c>"damageSetup.dmgMod"</c> = 1.5,
    /// <c>"rarity"</c> = "Legendary", <c>"maxStackSize"</c> = 1): numbers, bools, enum names, string arrays for flag
    /// sets. The paths are the registry's (<c>Content.Items.Fields</c>); identity fields cannot be set.
    /// Gear: <c>"rarity"</c> and <c>"itemLevelRange.minLevel"</c> say what the item is; it is made exactly so, as its recipe
    /// tooltip shows. docs/kiln/services/content.md "Rarity, level and perks of new gear".</summary>
    public IReadOnlyDictionary<string, object>? Fields { get; init; }

    /// <summary>Opt-in for a rolled loot item: keeps the base's <c>generateRarity</c> and level range (a loot weapon: levels
    /// 1..55), so a level or rarity passed by a loot roll or <c>Gear</c> is used. Without one the game makes the lowest allowed
    /// rarity and rolls a level, so do not give such an item a recipe. By default (false) a new item has a fixed rarity and
    /// one level, like the game's crafted gear.</summary>
    public bool RolledLoot { get; init; }

    /// <summary>The game item players without this item see in its place (a vanilla client, a Kiln client that lacks
    /// this mod's content): debug name, <c>"0x…"</c> id or GUID of a game item of the same kind. Null: such players see
    /// an empty slot where this item is.</summary>
    public string? VanillaLook { get; init; }

    // ---- texts per language ----

    /// <summary>Texts per language (<c>"en"</c>, <c>"de"</c>, <c>"pt-BR"</c>, <c>"*"</c> = every language). A game
    /// language without its own entry uses its primary language ("pt" for pt-BR), then <c>"en"</c>, then
    /// <see cref="DisplayName"/> / <see cref="Description"/> / <see cref="Lore"/>. Texts not given stay the base item's, except <see cref="ItemTexts.AcquisitionHint"/>.</summary>
    public IReadOnlyDictionary<string, ItemTexts>? Texts { get; init; }

    // ---- kitbash: references to resources the game already loaded ----

    /// <summary>The model: <c>"item:&lt;name&gt;"</c> takes another item's whole visual setup (held / worn model,
    /// visual entity, model offsets, hide mask, collection model); a model GUID sets the equipment model only.</summary>
    public string? Model { get; init; }

    /// <summary>A worn item's models for what the character wears and is, the game's <c>equipment.visualModels</c>: the client draws the first entry whose <c>Mask</c> (keen::BlendShapeMask) is
    /// exactly the raised flags it looks at, and the plain model otherwise. <c>Model</c>: a model GUID, or <c>"item:&lt;name&gt;.equipment.visualModel"</c>. Null: the base's.</summary>
    public IReadOnlyList<(uint Mask, string Model)>? VisualModels { get; init; }

    /// <summary>The icon: <c>"item:&lt;name&gt;"</c> (another item's icon and icon setup), an item GUID, or a PNG file
    /// (relative to the mod's folder; drawn by kiln.assets on Kiln clients that have the mod, the base's icon until then).
    /// A PNG is never sent: with <c>clients: kiln</c> a player without the mod gets the item with the base's icon. Null: the
    /// base item's.</summary>
    public string? Icon { get; init; }

    /// <summary>With a PNG <see cref="Icon"/>: the item (<c>"item:&lt;name&gt;"</c>) whose icon shows wherever the PNG doesn't (a player
    /// without the file, until it is served, a bad file). Null: the base's. Kiln.Blocks sets it, to the icon of the item a look is like.</summary>
    internal string? IconFallback { get; init; }

    /// <summary>Perk slots (up to 5): a perk GUID, <c>"item:&lt;name&gt;"</c> (that item's perk in the same slot),
    /// <c>"none"</c>, or null to keep the base's slot.</summary>
    public IReadOnlyList<string?>? Perks { get; init; }

    /// <summary>The weapon category (skills and bonuses that apply to a weapon type): <c>"item:&lt;name&gt;"</c> or a
    /// weapon category GUID.</summary>
    public string? WeaponType { get; init; }

    /// <summary>Other reference fields by path (<c>"equipment.impactEntity"</c>, <c>"equipment.program"</c>,
    /// <c>"pidEntity"</c>, ...): <c>"item:&lt;name&gt;"</c>, <c>"item:&lt;name&gt;.&lt;path&gt;"</c>, a GUID, <c>"none"</c>.</summary>
    public IReadOnlyDictionary<string, string>? Refs { get; init; }

    // ---- distribution ----

    /// <summary>Random loot: the item can be rolled in containers and world pickups like <see cref="ItemLoot.Like"/>.</summary>
    public ItemLoot? Loot { get; init; }

    /// <summary>Drop tables (enemy drops, fixed chests) that get a stack of this item.</summary>
    public IReadOnlyList<ItemDrop>? Drops { get; init; }

    /// <summary>The item id this definition gets (FNV-1a of the GUID).</summary>
    public uint Id => NewContent.IdOf(Guid);
}

/// <summary>The texts of an item in one language. Null: not given (the next fallback, or the base item's).</summary>
public sealed record ItemTexts
{
    /// <summary>The item's name.</summary>
    public string? Name { get; init; }
    /// <summary>The line under the name (the item's kind, e.g. "One-Handed Sword").</summary>
    public string? Caption { get; init; }
    /// <summary>The item's description.</summary>
    public string? Description { get; init; }
    /// <summary>The item's lore text.</summary>
    public string? Lore { get; init; }
    /// <summary>Where to get it (shown for items the player does not have yet). Not given in any language: none, not the base item's.</summary>
    public string? AcquisitionHint { get; init; }
    /// <summary>The action hints (e.g. "Attack", "Block").</summary>
    public string? PrimaryAction { get; init; }
    /// <summary>The hint for the secondary action.</summary>
    public string? SecondaryAction { get; init; }
    /// <summary>The hint for the tertiary action.</summary>
    public string? TertiaryAction { get; init; }
}

/// <summary>Random loot of a new item: rolled where <see cref="Like"/> is (its rarities, label groups, stack sizes),
/// with this item's own stack sizes when given.</summary>
public sealed record ItemLoot
{
    /// <summary>The game item whose loot entry is copied (null: the definition's base).</summary>
    public string? Like { get; init; }
    /// <summary>The fewest items of a rolled stack; null: the copied entry's.</summary>
    public int? StackMin { get; init; }
    /// <summary>The most items of a rolled stack; null: the copied entry's.</summary>
    public int? StackMax { get; init; }
}

/// <summary>A stack of a new item added to a drop table (a <c>DefaultInventoryResource</c>).</summary>
/// <param name="Table">The table's GUID, or a glob over table GUIDs; or <c>like:&lt;item&gt;</c>: every table that
/// drops that item (the new stack goes next to it).</param>
public sealed record ItemDrop(string Table)
{
    /// <summary>The fewest items the stack drops (default 1).</summary>
    public int CountMin { get; init; } = 1;
    /// <summary>The most items the stack drops (default 1).</summary>
    public int CountMax { get; init; } = 1;
    /// <summary>spawnProbability, 0..1.</summary>
    public double Chance { get; init; } = 1;
    /// <summary>Weight in a selector group (one stack of the group is picked by weight).</summary>
    public double Weight { get; init; } = 1;
}

/// <summary>How a new recipe is unlocked in the crafting UI.</summary>
public enum RecipeUnlock
{
    /// <summary>No knowledge needed: the station lists it once the player knows one of its ingredients (the game's
    /// rule for recipes without a requirement). That is not "listed from the start": for most raw materials the game
    /// counts an ingredient as known only after the player has picked it up (other items are known from the start). Use
    /// <see cref="RecipeDefinition.UnlockedBy"/> <c>"start"</c> to list a recipe from the start.</summary>
    Always = 0,

    /// <summary>The base recipe's knowledge requirement (EMF observed that a copied requirement may keep the recipe
    /// hidden: some requirements are tied to the original recipe's id).</summary>
    LikeBase = 1,
}

/// <summary>One ingredient or result of a <see cref="RecipeDefinition"/>.</summary>
/// <param name="Item">Item (debug name, <c>"0x…"</c> id, GUID, or the <see cref="ItemDefinition.Name"/> of a new item).</param>
/// <param name="Category">Inputs only: an input category id (<c>RecipeStack.Category</c> of a game recipe), "any item of
/// that category"; then <paramref name="Item"/> is null.</param>
/// <param name="Count">How many.</param>
public readonly record struct RecipeIngredient(string? Item, int Count, uint Category = 0)
{
    /// <summary>An ingredient: <paramref name="count"/> of the item <paramref name="item"/>.</summary>
    public static RecipeIngredient Of(string item, int count) => new(item, count);
    /// <summary>An input: <paramref name="count"/> of any item of the input category
    /// <paramref name="category"/>.</summary>
    public static RecipeIngredient OfCategory(uint category, int count) => new(null, count, category);
    /// <summary>An ingredient from an <c>(item, count)</c> pair, so <c>Inputs = [("Material_T1_Wood_Logs", 2)]</c>
    /// works.</summary>
    public static implicit operator RecipeIngredient((string Item, int Count) x) => new(x.Item, x.Count);
}

/// <summary>
/// A new recipe: ingredients and results at a station, copied from <see cref="BaseOn"/> (station, level, props,
/// cooking, …) or made for <see cref="Station"/>. Register it with <c>Content.Recipes.Register(def)</c>.
/// </summary>
public sealed record RecipeDefinition
{
    /// <summary>The fixed GUID of the recipe (the recipe id is FNV-1a of it).</summary>
    public required Guid Guid { get; init; }

    /// <summary>The debug name, unique.</summary>
    public required string Name { get; init; }

    /// <summary>A recipe to copy (debug name, <c>"0x…"</c> id, GUID): its station and requirements. Optional when
    /// <see cref="Station"/> is given.</summary>
    public string? BaseOn { get; init; }

    /// <summary>Where it is crafted: a recipe whose station to use, a workshop id (<c>"0x…"</c>), <c>"hand"</c> (the
    /// player's own crafting menu), or <c>"workshop:&lt;guid&gt;"</c>: a workshop of a mod's own, whose id is FNV-1a of the GUID, new if nothing
    /// has it yet. Since 1.0 also <c>"gem-forge"</c>: the game's Gem Forges, all of them, in a crafting menu every mod's recipes there share
    /// (then leave out <see cref="Menu"/>, <see cref="StationItem"/>, <see cref="NpcWorkshop"/> and <see cref="WorkshopNameTag"/>). Without
    /// <see cref="BaseOn"/> the recipe has no level / comfort / prop needs.</summary>
    public string? Station { get; init; }

    /// <summary>The workshop (<c>"0x…"</c>) whose crafting menu lists it, when that is not the one it is crafted at. Null: its own. At a
    /// <c>"workshop:&lt;guid&gt;"</c> of a mod's own, the menu whose tabs that workshop's own menu takes: a player's game lists the recipes of such a
    /// workshop in a menu of their own, laid out as this one.</summary>
    public string? Menu { get; init; }

    /// <summary>At a <c>"workshop:&lt;guid&gt;"</c> of a mod's own: the item (name or GUID) that places its station. A player's game names the
    /// workshop after it: the title over the station's recipe list and its screen. Null: the <see cref="Menu"/> workshop's name.</summary>
    public string? StationItem { get; init; }

    /// <summary>At a <c>"workshop:&lt;guid&gt;"</c> of a mod's own: marks the client's <c>WorkshopResource</c> as an NPC workshop
    /// (<c>isNpc = 1</c>), so the crafting UI checks the owning villager's unlock and shows the craftsman requirement. False (default):
    /// a regular station workshop. Requires <see cref="Station"/> to be <c>"workshop:&lt;guid&gt;"</c>. Since 1.0.</summary>
    public bool NpcWorkshop { get; init; }

    /// <summary>At a <c>"workshop:&lt;guid&gt;"</c> of a mod's own: the <c>LocaTagId</c> written into <c>WorkshopResource.name</c>,
    /// overriding the default title taken from <see cref="StationItem"/> (used for a villager's profession label). Null: default.
    /// Non-zero when set; requires <see cref="Station"/> to be <c>"workshop:&lt;guid&gt;"</c>. Since 1.0.</summary>
    public uint? WorkshopNameTag { get; init; }

    /// <summary>The tab (and subcategory) of the game's crafting menu that lists it, one the game already has: a <see cref="CraftingGroups"/> constant
    /// (<c>CraftingGroups.Carpenter.Essentials</c>). Its workshop must be the menu the recipe shows in: its station's, or <see cref="Menu"/>.
    /// Null: kiln.content picks the place (beside its base recipe, or recipes making the same kind of item). When a player's menu has no such tab
    /// the recipe is listed where kiln.content would put it, and the definition says so in its warnings. Since 0.2.0-dev.30.5 (mod API 0.2.14).</summary>
    public CraftingGroupRef? MenuGroup { get; init; }

    /// <summary>Keeps the game's "crafted once" tracking of the recipe: its completion query reads flag 2 of the player's knowledge of the recipe id,
    /// as the game's own recipes do. That knowledge has to be in the game's knowledge table (a Kiln.Blocks <c>KnowledgeBlock</c> with
    /// <c>Trigger = KnowledgeTrigger.Craft</c> puts it there). False (the default): no tracking, the query is cleared. Since 0.2.0-dev.30.5 (mod API 0.2.14).</summary>
    public bool TrackCrafted { get; init; }

    /// <summary>What a craft takes.</summary>
    public required IReadOnlyList<RecipeIngredient> Inputs { get; init; }
    /// <summary>What a craft makes.</summary>
    public required IReadOnlyList<RecipeIngredient> Outputs { get; init; }

    /// <summary>The crafting duration (timed stations). Null: the template's.</summary>
    public TimeSpan? Duration { get; init; }

    /// <summary>
    /// The recipe's tank water, in water charges per craft (the game's own <c>waterCharges</c>; one charge is 64 of the game's
    /// water units), what the recipe screen shows as its "Water" row: "Water 92 / 2" is 92 charges at hand and 2 a craft.
    /// The game takes it when a craft starts, after the ingredients. At one of the six stations with a tank (Seedbed, 150
    /// charges; Oven, Cooking Station, Laboratory and Coffee Brewer, 100; Beehive, 50) it comes from the station's own
    /// tank, which the player fills with a watering can or the station's Fill; a recipe there that asks more than the tank
    /// holds never starts. In a crafting menu (<c>"hand"</c>, the Workbench, the Kitchen, an NPC's) it comes from the
    /// player and the base: the crafter's water containers, then the base's wells and barrels. A factory station without
    /// a tank never starts a recipe that asks water. A whole number 0..1023. Null: the template's water (the
    /// <see cref="BaseOn"/> recipe's; none for a recipe with only a <see cref="Station"/>); 0 clears a base's. Not the
    /// game's old "Water" canteen item: as an ingredient a craft takes that item, never tank water. Sent as the
    /// definition's <c>"water"</c>, the key a data pack's recipe uses. Code mods used <c>Fields["waterCharges"]</c> for it
    /// before; give one or the other (both, or a value outside 0..1023: <see cref="ArgumentException"/> at
    /// <c>Register</c>). Since 0.2.0-dev.30.3 (mod API 0.2.13).
    /// </summary>
    /// <example><code>
    /// Content.Recipes.Register(new RecipeDefinition
    /// {
    ///     Guid = new("1f0c8a52-3b7e-4d21-9a6c-2e5d8b4f7a10"), Name = "MyMod_Herb_Tea", Station = "0x6b8247d6", Water = 5,
    ///     Inputs = [("Food_T7_raw_herb_Thyme", 2)], Outputs = [("Food_T7_dish_hydration_ThymeTea", 1)],
    /// });
    /// </code></example>
    public int? Water { get; init; }

    /// <summary>How the recipe is unlocked in the crafting UI (default <see cref="RecipeUnlock.Always"/>).</summary>
    public RecipeUnlock Unlock { get; init; } = RecipeUnlock.Always;

    /// <summary>What unlocks the recipe, said in words, in place of <see cref="Unlock"/> (leave that at
    /// <see cref="RecipeUnlock.Always"/>). Sent as the definition's <c>"unlockedBy"</c>, the key a data pack's recipe uses:
    /// <list type="bullet">
    /// <item><c>"start"</c>: listed from the start, also before the player has picked anything up.</item>
    /// <item><c>"knowledge:&lt;name&gt;"</c>: a player who has that knowledge: your mod's (<c>quests/*.json</c>), another mod's
    /// (<c>"knowledge:other-mod:name"</c>) or any knowledge by its id (<c>"knowledge:0x…"</c>).</item>
    /// <item><c>"pickup:&lt;item&gt;"</c>, or several as <c>"pickup:a,b,c"</c>: a player who has picked up one of those items at least
    /// once (an item's name, <c>"0x…"</c> id or GUID, as for <see cref="Inputs"/>). With several, the player's game looks for the one
    /// the player has, a moment after the first pickup of it.</item>
    /// </list>
    /// Only the crafting menu reads it. A player whose Kiln is older than 1.0 lists the recipe as <see cref="RecipeUnlock.Always"/>.
    /// Null (the default): <see cref="Unlock"/> says. Since 1.0.</summary>
    /// <example><code>
    /// Content.Recipes.Register(new RecipeDefinition
    /// {
    ///     Guid = new("2b6a0f3d-5c11-4f0e-9a52-7d0c1e9b4a21"), Name = "MyMod_Flint_Axe", Station = "0xbddd74e6",
    ///     UnlockedBy = "pickup:Material_T1_Stone", Inputs = [("Material_T1_Stone", 3)], Outputs = [("Tool_Axe_T1", 1)],
    /// });
    /// </code></example>
    public string? UnlockedBy { get; init; }

    /// <summary>A recipe name (most recipes show their result's name). Null: none.</summary>
    public string? DisplayName { get; init; }

    /// <summary>Other RecipeInfo fields by path (<c>"level"</c>, <c>"isCookingRecipe"</c>, …).</summary>
    public IReadOnlyDictionary<string, object>? Fields { get; init; }

    /// <summary>Crafting props that must be near the station, added to those a <see cref="BaseOn"/> recipe asks for: each one's id and its place in the game's table of crafting props (the bit of
    /// <c>requiredPropsMask</c>). A prop of a mod's own is in kiln.worldtables' table: <c>WorldTables.CraftingProps</c>.</summary>
    public IReadOnlyList<RecipeProp>? Props { get; init; }

    /// <summary>The recipe id this definition gets (FNV-1a of the GUID).</summary>
    public uint Id => NewContent.IdOf(Guid);
}

/// <summary>A crafting prop a recipe asks for: its <see cref="Id"/> (<c>keen::CraftingPropId</c>, FNV-1a of its GUID) and its <see cref="Index"/>, the bit in the mask (0..63).</summary>
/// <param name="Id">The prop's id.</param>
/// <param name="Index">The prop's place in the game's table of crafting props, 0..63.</param>
public readonly record struct RecipeProp(uint Id, int Index);

/// <summary>A registered definition, as kiln.content reports it.</summary>
/// <param name="State"><c>defined</c> / <c>unchanged</c> / <c>redefined</c> / <c>adopted</c> right after Register;
/// in <see cref="NewContent.Definitions"/>: <c>pending</c> (no world loaded yet), <c>registered</c>, <c>orphaned</c>
/// (its owner went away: kept until restart), <c>error</c>.</param>
/// <param name="Worlds">The worlds whose registries hold it (<c>server</c>, <c>client</c>).</param>
/// <param name="Problem">Why it is not (yet) in a world, if it is not.</param>
/// <param name="Kind">Whether it is an item or a recipe.</param>
/// <param name="Guid">The definition's GUID.</param>
/// <param name="Id">The id it has in the game: the item's or the recipe's id.</param>
/// <param name="Name">The definition's name.</param>
/// <param name="Owner">The owner that registered it, as kiln.content reports it; null right after
/// <c>Register</c>.</param>
public sealed record ContentDefinition(ContentKind Kind, Guid Guid, uint Id, string Name, string State,
    IReadOnlyList<string> Worlds, string? Owner, string? Problem)
{
    /// <summary>The id of the mod that defined it (its code or its data pack); for a placeholder, the missing mod's.</summary>
    public string? Mod { get; init; }

    /// <summary>A placeholder "[Missing: mod:item]" that keeps saved stacks of an item whose mod is gone.</summary>
    public bool IsPlaceholder { get; init; }

    /// <summary>The item's mod is here, but the world that keeps the saves did not take the item (<see cref="Problem"/> says why).
    /// With <see cref="IsPlaceholder"/> its stand-in is there, and this is the stand-in's entry.</summary>
    internal bool Refused { get; init; }

    /// <summary>Parts of the definition that were skipped (a kitbash reference that is not loaded, ...).</summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];

    /// <summary>The normalized definition (the data-pack form).</summary>
    public string? DefinitionJson { get; init; }

    /// <summary>A recipe's <see cref="RecipeDefinition.UnlockedBy"/> words (<c>"unlockedBy"</c> of the definition); null for a
    /// recipe without them, for an item, and while <see cref="DefinitionJson"/> is not given (right after Register). Since 1.0.</summary>
    public string? UnlockedBy => Kind == ContentKind.Recipes && DefinitionJson is { } text && JsonNode.Parse(text)?["unlockedBy"] is JsonValue v
                                 && v.TryGetValue(out string? words) ? words : null;

    /// <summary>The kind, the name, the id, the state and the worlds, for logs.</summary>
    public override string ToString() => $"{Kind} {Name} (0x{Id:x8}, {State}{(Worlds.Count > 0 ? " in " + string.Join("+", Worlds) : "")})";
}

/// <summary>New items and recipes: <c>Content.Items.Register(new ItemDefinition { … })</c>,
/// <c>Content.Recipes.Register(new RecipeDefinition { … })</c>, <see cref="Definitions"/>.</summary>
/// <remarks>
/// <para>Lifecycle (Forge: DeferredRegister + missing mappings): a definition made before the world loads is inserted
/// when the registries load, before the save is read; made later, it is in at the next tick (at once on the tick
/// thread once the registries are ready). It is inserted again into every new world (a client's next hosted or joined
/// session). When the mod unloads, its items stay registered until the server restarts (stacks of them are kept, never
/// cut) and its recipes leave their station; registering the same GUIDs again (a reload) adopts them. After a restart
/// without the mod the game drops stacks of the unknown items when it loads the save (vanilla behaviour).</para>
/// <para>Call from mod code (the definition belongs to the calling mod). Any thread.</para>
/// </remarks>
public static unsafe class NewContent
{
    /// <summary>The service supports new content (kiln.content v3 on a build with feature <c>content.new</c>).</summary>
    public static bool Available => Content.T is var t && t != null && t->Header.Version >= 3 && t->Define != null;

    /// <summary>FNV-1a-32 over the GUID's 16 bytes (memory order): the game's ItemId / RecipeId of that GUID.</summary>
    public static uint IdOf(Guid guid)
    {
        Span<byte> b = stackalloc byte[16];
        guid.TryWriteBytes(b);
        var h = 0x811c9dc5u;
        foreach (var x in b) h = (h ^ x) * 0x01000193u;
        return h;
    }

    /// <summary>The workshop whose crafting menu a recipe shows in, when its definition says it: its <see cref="RecipeDefinition.Menu"/>, a station
    /// <c>"0x…"</c>, or <c>"hand"</c> (0). Null: a station by name or a recipe's, which only the game knows.</summary>
    internal static uint? MenuWorkshop(RecipeDefinition def)
    {
        static uint? Hex(string? s) => s is { Length: > 2 } && s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                                       && uint.TryParse(s.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var v) ? v : null;
        if (Hex(def.Menu) is { } menu) return menu;
        if (GemForgeRecipes.Is(def.Station)) return Hex(GemForgeRecipes.Menu);
        if (string.Equals(def.Station, "hand", StringComparison.OrdinalIgnoreCase)) return 0;
        return def.Station?.StartsWith("workshop:", StringComparison.Ordinal) == true ? null : Hex(def.Station);
    }

    /// <summary>Registers a new item as the calling mod's (see <see cref="ItemDefinition"/>).</summary>
    /// <remarks>A late call (code of a mod that already unloaded: its thread, a timer, an await that resumed after the
    /// unload; logged once) registers nothing, not even as Kiln: the definition's <see cref="ContentDefinition.State"/> is
    /// <c>error</c> and its <see cref="ContentDefinition.Problem"/> says why.</remarks>
    /// <exception cref="ArgumentException">The definition is invalid (the message says why).</exception>
    [RequiresCapability("content.new")]
    public static ContentDefinition Register(ItemDefinition def) =>
        Content.TryOwner("NewContent.Register", out var owner, out var mod, retired: () =>
        {
            // the unloading instance's own call: 0.2.0-dev.33.23's checks before kiln.content (Register(def, owner) without
            // keeping the look-alike), then nothing is registered
            _ = def.VanillaLook;
            _ = ToJson(def);
            Table($"Content.{ContentKind.Items}.Register");
        }) ? Register(def, owner, mod) : NotRegistered(ContentKind.Items, def?.Guid, def?.Name);

    /// <summary>Registers a new item as a given owner (Kiln.Blocks: a data-only mod's blocks).</summary>
    internal static ContentDefinition Register(ItemDefinition def, ulong owner, ModContext? mod = null)
    {
        // the look is the defined item's: a register the game refuses (another mod's GUID, a bad field) throws first and
        // leaves the look that item has
        var defined = Define(ContentKind.Items, ToJson(def), owner);
        lock (LookOwners)
        {
            if (mod is { Gone: true }) return defined;
            if (def.VanillaLook is { } look && !string.IsNullOrWhiteSpace(look))
            {
                LookOwners[def.Guid] = owner;
                VanillaLooks[def.Guid] = look.Trim();
            }
            else
            {
                LookOwners.Remove(def.Guid);
                VanillaLooks.TryRemove(def.Guid, out _);
            }
        }
        return defined;
    }

    /// <summary>The declared look-alikes of new items (ItemDefinition.VanillaLook), by GUID: what Kiln.Replication's item
    /// remap shows players who lack the item.</summary>
    internal static readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, string> VanillaLooks = new();
    private static readonly Dictionary<Guid, ulong> LookOwners = new();

    internal static void ForgetLooks(ulong owner)
    {
        lock (LookOwners)
            foreach (var (guid, current) in LookOwners.ToArray())
                if (current == owner)
                {
                    LookOwners.Remove(guid);
                    VanillaLooks.TryRemove(guid, out _);
                }
    }

    /// <summary>The JSON kiln.content's define() takes for a new item (also what a boot generation's IR carries, chapter 08).</summary>
    internal static JsonObject ToJson(ItemDefinition def)
    {
        ArgumentNullException.ThrowIfNull(def);
        var j = new JsonObject
        {
            ["guid"] = def.Guid.ToString("D"),
            ["name"] = def.Name,
            ["base"] = def.BaseOn,
        };
        if (def.DisplayName != null) j["displayName"] = def.DisplayName;
        if (def.Description != null) j["description"] = def.Description;
        if (def.Lore != null) j["lore"] = def.Lore;
        if (def.Source != null) j["source"] = def.Source;
        (def.Fields as FieldValues)?.Require("items", $"item {def.Name}");
        if (def.Fields is { Count: > 0 }) j["fields"] = FieldsJson(def.Fields);
        if (def.Texts is { Count: > 0 })
        {
            var t = new JsonObject();
            foreach (var (lang, x) in def.Texts)
            {
                var o = new JsonObject();
                void Put(string k, string? v) { if (v != null) o[k] = v; }
                Put("name", x.Name); Put("caption", x.Caption); Put("description", x.Description); Put("lore", x.Lore);
                Put("acquisitionHint", x.AcquisitionHint); Put("primaryAction", x.PrimaryAction);
                Put("secondaryAction", x.SecondaryAction); Put("tertiaryAction", x.TertiaryAction);
                t[lang] = o;
            }
            j["texts"] = t;
        }
        if (def.RolledLoot) j["rolledLoot"] = true;
        if (def.Model != null) j["model"] = def.Model;
        if (def.VisualModels != null) j["visualModels"] = new JsonArray(def.VisualModels.Select(v => (JsonNode)new JsonObject { ["mask"] = v.Mask, ["model"] = v.Model }).ToArray());
        if (def.Icon != null) j["icon"] = IconPath(def.Icon);
        if (def.IconFallback != null && IsPng(def.Icon)) j[FallbackKey] = def.IconFallback;
        if (def.Perks != null) j["perks"] = new JsonArray(def.Perks.Select(p => p == null ? null : (JsonNode)JsonValue.Create(p)!).ToArray());
        if (def.WeaponType != null) j["weaponType"] = def.WeaponType;
        if (def.Refs is { Count: > 0 })
        {
            var r = new JsonObject();
            foreach (var (k, v) in def.Refs) r[k] = v;
            j["refs"] = r;
        }
        if (def.Loot != null)
        {
            var l = new JsonObject();
            if (def.Loot.Like != null) l["like"] = def.Loot.Like;
            if (def.Loot.StackMin != null) l["stackSizeMin"] = def.Loot.StackMin;
            if (def.Loot.StackMax != null) l["stackSizeMax"] = def.Loot.StackMax;
            j["loot"] = l;
        }
        if (def.Drops is { Count: > 0 })
            j["drops"] = new JsonArray(def.Drops.Select(d => (JsonNode)new JsonObject
            {
                ["table"] = d.Table, ["countMin"] = d.CountMin, ["countMax"] = d.CountMax, ["chance"] = d.Chance, ["weight"] = d.Weight,
            }).ToArray());
        return j;
    }

    /// <summary>A definition's <see cref="ItemDefinition.IconFallback"/>. Kiln's own key: kiln.content keeps it with the definition, and it is never
    /// sent (<see cref="SharedIcons"/> sends its value as the icon) nor in the data-pack form's schema.</summary>
    internal const string FallbackKey = "iconFallback";

    internal static bool IsPng(string? icon) => icon != null && icon.EndsWith(".png", StringComparison.OrdinalIgnoreCase);

    // a PNG icon relative to the calling mod's folder -> absolute (kiln.assets reads it)
    private static string IconPath(string icon)
    {
        if (!IsPng(icon) || Path.IsPathRooted(icon)) return icon;
        var mod = ModContext.CurrentMod;
        return mod == null ? icon : Path.GetFullPath(Path.Combine(ModFiles.ContentDirectory(mod.Info.Directory), icon));
    }

    /// <summary>Registers a new recipe as the calling mod's (see <see cref="RecipeDefinition"/>).</summary>
    /// <remarks>A late call (code of a mod that already unloaded) registers nothing: as <see cref="Register(ItemDefinition)"/>.</remarks>
    [RequiresCapability("content.new")]
    public static ContentDefinition Register(RecipeDefinition def) =>
        Content.TryOwner("NewContent.Register", out var owner, out _, retired: () =>
        {
            // the unloading instance's own call: 0.2.0-dev.33.23's checks before kiln.content, then nothing is registered
            _ = ToJson(def);
            Table($"Content.{ContentKind.Recipes}.Register");
        }) ? Register(def, owner) : NotRegistered(ContentKind.Recipes, def?.Guid, def?.Name);

    /// <summary>Registers a new recipe as a given owner (Kiln.Blocks: a data-only mod's blocks).</summary>
    internal static ContentDefinition Register(RecipeDefinition def, ulong owner) => Define(ContentKind.Recipes, ToJson(def), owner);

    /// <summary>The JSON kiln.content's define() takes for a new recipe (also what a boot generation's IR carries, chapter 08).</summary>
    internal static JsonObject ToJson(RecipeDefinition def)
    {
        ArgumentNullException.ThrowIfNull(def);
        var j = new JsonObject { ["guid"] = def.Guid.ToString("D"), ["name"] = def.Name };
        if (def.BaseOn != null) j["base"] = def.BaseOn;
        if (def.Station != null) j["station"] = def.Station;
        if (def.Menu != null) j["menu"] = def.Menu;
        if (def.StationItem != null) j["stationItem"] = def.StationItem;
        if (def.NpcWorkshop)
        {
            if (def.Station?.StartsWith("workshop:", StringComparison.Ordinal) != true)
                throw new ArgumentException($"recipe {def.Name}: NpcWorkshop requires Station to be \"workshop:<guid>\"");
            j["npcWorkshop"] = true;
        }
        if (def.WorkshopNameTag is { } workshopTag)
        {
            if (workshopTag == 0)
                throw new ArgumentException($"recipe {def.Name}: WorkshopNameTag must not be 0");
            if (def.Station?.StartsWith("workshop:", StringComparison.Ordinal) != true)
                throw new ArgumentException($"recipe {def.Name}: WorkshopNameTag requires Station to be \"workshop:<guid>\"");
            j["workshopNameTag"] = $"0x{workshopTag:x8}";
        }
        if (def.TrackCrafted) j["trackCrafted"] = true;
        if (def.MenuGroup is { } group)
        {
            if (group.Group == Guid.Empty) throw new ArgumentException($"recipe {def.Name}: MenuGroup names no tab: use a CraftingGroups constant");
            if (MenuWorkshop(def) is { } shown && shown != group.Workshop)
                throw new ArgumentException($"recipe {def.Name}: MenuGroup {group} is a tab of workshop 0x{group.Workshop:x8}'s menu, and the recipe shows in 0x{shown:x8}'s");
            j["menuGroup"] = group.ToString();
        }
        j["inputs"] = Stacks(def.Inputs);
        j["outputs"] = Stacks(def.Outputs);
        if (def.Duration is { } d) j["duration"] = d.TotalSeconds;
        if (def.Water is { } water) j["water"] = WaterOf(def, water);
        j["unlock"] = def.Unlock == RecipeUnlock.LikeBase ? "base" : "always";
        if (def.UnlockedBy is { } by)
        {
            if (def.Unlock == RecipeUnlock.LikeBase)
                throw new ArgumentException($"recipe {def.Name}: UnlockedBy says what unlocks it: leave Unlock at Always");
            j["unlockedBy"] = by;
        }
        if (def.DisplayName != null) j["displayName"] = def.DisplayName;
        (def.Fields as FieldValues)?.Require("recipes", $"recipe {def.Name}");
        if (def.Fields is { Count: > 0 }) j["fields"] = FieldsJson(def.Fields);
        if (def.Props is { Count: > 0 })
            j["props"] = new JsonArray(def.Props.Select(x => (JsonNode)new JsonObject { ["id"] = x.Id, ["index"] = x.Index }).ToArray());
        return j;
    }

    /// <summary>Registers a definition given in the data-pack form (one entry of an <c>"add"</c> list).</summary>
    /// <remarks>A late call (code of a mod that already unloaded) registers nothing: as <see cref="Register(ItemDefinition)"/>
    /// (the answer names the GUID and the name when the JSON has them).</remarks>
    [RequiresCapability("content.new")]
    public static ContentDefinition RegisterJson(ContentKind kind, string json)
    {
        if (!ModContext.TryCallerOrRetired("NewContent.RegisterJson", out _)) return NotRegistered(kind, json);  // late: before any check
        // 0.2.0-dev.33.23 read the JSON before it looked for the calling mod
        var definition = JsonNode.Parse(json) as JsonObject ?? throw new ArgumentException("a JSON object is expected");
        // the unloading instance's own call: 33.23's last check before kiln.content, then nothing is registered
        if (!Content.TryOwner("NewContent.RegisterJson", out var owner, out _, retired: () => Table($"Content.{kind}.Register")))
            return NotRegistered(kind, json);
        return Define(kind, definition, owner);
    }

    /// <summary>The <see cref="ContentDefinition.Problem"/> of a late register.</summary>
    internal const string LateProblem = "the calling mod has unloaded (a late call): nothing was registered";

    // A late register's answer: nothing registered, not even as Kiln, and nothing of the definition kept.
    private static ContentDefinition NotRegistered(ContentKind kind, Guid? guid, string? name) =>
        new(kind, guid ?? Guid.Empty, IdOf(guid ?? Guid.Empty), name ?? "", "error", [], null, LateProblem);

    private static ContentDefinition NotRegistered(ContentKind kind, string? json)
    {
        static string? Text(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
        string? guid = null, name = null;
        try
        {
            var j = json is null ? null : JsonNode.Parse(json) as JsonObject;
            guid = Text(j?["guid"]);
            name = Text(j?["name"]);
        }
        catch (Exception e) when (e is JsonException or ArgumentException or InvalidOperationException) { }  // no JSON, a key twice, no valid text
        return NotRegistered(kind, Guid.TryParse(guid, out var g) ? g : null, name);
    }

    /// <summary>Every definition (of every mod and data pack) with its state.</summary>
    [RequiresCapability("content.new")]
    public static IReadOnlyList<ContentDefinition> Definitions()
    {
        var t = Table("NewContent.Definitions");
        var list = new List<ContentDefinition>();
        using var doc = JsonDocument.Parse(ContentNative.ReadText(t->Definitions));
        foreach (var e in doc.RootElement.EnumerateArray())
        {
            var worlds = e.TryGetProperty("worlds", out var w) ? w.EnumerateArray().Select(x => x.GetString() ?? "").ToList() : [];
            list.Add(new ContentDefinition(e.GetProperty("kind").GetString() == "item" ? ContentKind.Items : ContentKind.Recipes,
                Guid.Parse(e.GetProperty("guid").GetString()!), ParseId(e.GetProperty("id").GetString()),
                e.GetProperty("name").GetString() ?? "", e.GetProperty("state").GetString() ?? "", worlds,
                e.TryGetProperty("owner", out var o) ? o.GetString() : null,
                e.TryGetProperty("error", out var er) ? er.GetString() : null)
            {
                Mod = e.TryGetProperty("mod", out var m) && m.GetString() is { Length: > 0 } ms ? ms : null,
                IsPlaceholder = e.TryGetProperty("placeholder", out var ph) && ph.ValueKind == JsonValueKind.True,
                Refused = e.TryGetProperty("refused", out var re) && re.ValueKind == JsonValueKind.True,
                Warnings = e.TryGetProperty("warnings", out var ws) ? ws.EnumerateArray().Select(x => x.GetString() ?? "").ToList() : [],
                DefinitionJson = e.TryGetProperty("definition", out var dj) ? dj.GetRawText() : null,
            });
        }
        return list;
    }

    /// <summary>Whether Kiln's own periodic readers of the list have to read it again: it is large JSON, built under the
    /// store lock. <paramref name="seen"/> is the <paramref name="now"/> of their last completed read. The revision is
    /// kiln.internal.registry v6's export revision: it moves with a definition's body, owner, orphan and placeholder state
    /// and world registration, not with warnings, errors or icon states. Without v6 the list always counts as moved.</summary>
    /// <param name="seen">The revision of the last completed read, null before the first.</param>
    /// <param name="now">To record once this read has done its work; take it before reading the list.</param>
    internal static bool DefinitionsMoved(ulong? seen, out ulong? now)
    {
        now = GameDataMissing.TryReadExportRevision(out var revision) ? revision : null;
        return now is null || now != seen;
    }

    /// <summary>Placeholders "[Missing: mod:item]" registered for items whose mod is gone (missing content).</summary>
    [RequiresCapability("content.new")]
    public static IReadOnlyList<ContentDefinition> Placeholders() => Definitions().Where(d => d.IsPlaceholder && d.State != "orphaned").ToList();

    /// <summary>kiln.content v4's info: game languages, reference pools, placeholders (JSON; "{}" before v4).</summary>
    public static string InfoJson()
    {
        var t = Content.T;
        if (!ContentNative.Has(t, 4) || t->Info == null) return "{}";
        return ContentNative.ReadText(t->Info);
    }

    /// <summary>(definitions, placeholders) for <see cref="Content.Status"/>; (0, 0) when unavailable.</summary>
    internal static (int Definitions, int Placeholders) Counts()
    {
        if (!Available) return (0, 0);
        try
        {
            using var doc = JsonDocument.Parse(DefinitionsJson());
            int n = 0, p = 0;
            foreach (var e in doc.RootElement.EnumerateArray())
            {
                n++;
                if (e.TryGetProperty("placeholder", out var ph) && ph.ValueKind == JsonValueKind.True &&
                    e.GetProperty("state").GetString() != "orphaned") p++;
            }
            return (n, p);
        }
        catch (Exception)
        {
            return (0, 0);
        }
    }

    /// <summary>The definitions as kiln.content's JSON (for admin tools).</summary>
    [RequiresCapability("content.new")]
    public static string DefinitionsJson()
    {
        var t = Table("NewContent.DefinitionsJson");
        return ContentNative.ReadText(t->Definitions);
    }

    // ------------------------------------------------------------------------------------------- internals -----

    private static ContentNative.Table* Table(string api)
    {
        var t = Content.T;
        if (t == null) throw ContentCaps.Off(ContentCaps.Service, "kiln.content is not available");
        if (t->Header.Version < 3 || t->Define == null) throw ContentCaps.Off(ContentCaps.New, $"{api}: kiln.content has no new-content support (v{t->Header.Version})");
        return t;
    }

    /// <summary>Defines as a Kiln owner (content sync, missing-content placeholders): any thread.</summary>
    internal static ContentDefinition Define(ContentKind kind, JsonObject j, ulong owner)
    {
        var t = Table($"Content.{kind}.Register");
        var text = j.ToJsonString();
        const int cap = 4096;
        var buf = stackalloc byte[cap];
        nuint len = 0;
        int rc;
        using (var s = new ContentNative.Utf8(text)) rc = t->Define(owner, (uint)kind, s.Str, buf, cap, &len);
        var rep = ContentNative.Text(buf, cap);
        string? error = null, state = null, warning = null, id = null;
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrEmpty(rep) ? "{}" : rep);
            var r = doc.RootElement;
            if (r.TryGetProperty("error", out var e)) error = e.GetString();
            if (r.TryGetProperty("state", out var st)) state = st.GetString();
            if (r.TryGetProperty("warning", out var w)) warning = w.GetString();
            if (r.TryGetProperty("id", out var i)) id = i.GetString();
        }
        catch (JsonException) { }
        if (rc == ContentNative.Unavailable) throw ContentCaps.Off(ContentCaps.New, $"{kind} register: {error ?? "unavailable on this build"}");
        if (rc != ContentNative.Ok) throw new ArgumentException($"{kind} register {(string?)j["name"]}: {error ?? ContentNative.Message(rc)}");
        var guid = Guid.Parse((string)j["guid"]!);
        // its name and description answer from the definition at once (ContentNames keys the listing by the GUID's id)
        if (kind == ContentKind.Items) ContentNames.Defined(IdOf(guid));
        return new ContentDefinition(kind, guid, id != null ? ParseId(id) : IdOf(guid), (string)j["name"]!, state ?? "defined", [], null, warning);
    }

    internal static uint ParseId(string? s) =>
        s != null && s.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? uint.Parse(s[2..], NumberStyles.HexNumber) : 0;

    private static JsonArray Stacks(IReadOnlyList<RecipeIngredient> list)
    {
        var a = new JsonArray();
        foreach (var s in list)
        {
            var o = new JsonObject { ["count"] = s.Count };
            if (s.Category != 0) o["category"] = "0x" + s.Category.ToString("x8");
            else o["item"] = s.Item ?? throw new ArgumentException("a recipe ingredient needs an item or a category");
            a.Add(o);
        }
        return a;
    }

    /// <summary>The most water a recipe asks (kiln.content's recipe_water.h: 1,023 charges is the most a container shows
    /// exactly; the game's own recipes ask 1 to 10, its tanks hold 50 to 150).</summary>
    internal const int MaxWater = 1023;

    // RecipeDefinition.Water: the definition's "water", as a data pack's recipe gives it (kiln.content's recipe_water.h parses
    // it and writes RecipeInfo.waterCharges after a station-only recipe's requirements are cleared). Checked here as well,
    // so the mod gets the error at Register. Fields["waterCharges"] beside it is refused: kiln.content applies "fields"
    // after "water", so one would silently win over the other.
    private static long WaterOf(RecipeDefinition def, int water)
    {
        if (water is < 0 or > MaxWater)
            throw new ArgumentException($"recipe {def.Name}: Water must be a whole number of water charges per craft, 0..{MaxWater} (it is {water})");
        if (def.Fields is { } f && f.ContainsKey("waterCharges"))
            throw new ArgumentException($"recipe {def.Name}: give Water or Fields[\"waterCharges\"], not both");
        return water;
    }

    private static JsonObject FieldsJson(IReadOnlyDictionary<string, object> fields)
    {
        var o = new JsonObject();
        foreach (var (k, v) in fields)
            o[k] = v switch
            {
                bool b => JsonValue.Create(b),
                string s => JsonValue.Create(s),
                JsonNode n => n.DeepClone(),
                Enum e => JsonValue.Create(e.ToString()),
                IEnumerable<string> names => new JsonArray(names.Select(n => (JsonNode)JsonValue.Create(n)!).ToArray()),
                TimeSpan ts => JsonValue.Create(ts.TotalSeconds),
                IConvertible c when v is float or double or decimal => JsonValue.Create(c.ToDouble(CultureInfo.InvariantCulture)),
                IConvertible c => JsonValue.Create(c.ToInt64(CultureInfo.InvariantCulture)),
                _ => throw new ArgumentException($"field {k}: unsupported value type {v?.GetType().Name ?? "null"}"),
            };
        return o;
    }
}

/// <summary><c>Content.Items.Register(…)</c> / <c>Content.Recipes.Register(…)</c>.</summary>
public static class ContentRegistryDefinitions
{
    /// <summary>Registers a new item (<paramref name="registry"/> must be <c>Content.Items</c>).</summary>
    [RequiresCapability("content.new")]
    public static ContentDefinition Register(this ContentRegistry registry, ItemDefinition def) =>
        registry.Kind == ContentKind.Items ? NewContent.Register(def) : throw new ArgumentException("items are registered in Content.Items");

    /// <summary>Registers a new recipe (<paramref name="registry"/> must be <c>Content.Recipes</c>).</summary>
    [RequiresCapability("content.new")]
    public static ContentDefinition Register(this ContentRegistry registry, RecipeDefinition def) =>
        registry.Kind == ContentKind.Recipes ? NewContent.Register(def) : throw new ArgumentException("recipes are registered in Content.Recipes");
}
