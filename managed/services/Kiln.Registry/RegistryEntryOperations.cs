// SPDX-License-Identifier: MIT
using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Nodes;
namespace Kiln.Registry;

/// <summary>Entry creation and visibility, available only on the registries that support them.
/// GameStart intent is retained for each world; later entry points return RestartRequired.</summary>
/// <remarks>Since 0.2.0-dev.32 every mod-made entry goes through one definition path: an added entry is made by the same
/// back-end Kiln's older APIs use (a kiln.gamedata clone for creatures, impacts, buffs, perks and abilities, a kiln.skills node
/// for skills, a kiln.content definition for items and recipes), and what those older APIs and blocks define is a registry
/// entry too (registry.json lists it under its mod's Kiln id, and other mods' registry edits reach it).</remarks>
[RegistryThreadOnly]
public static class RegistryEntryOperations
{
    /// <summary>Adds a new item under the current mod's stable id, inheriting a stable entry's shape and values.
    /// Configure typed fields here; Kiln translates identifiers and never deletes existing saved copies.</summary>
    [RequiresCapability("registry.items.add")]
    public static void AddLike(this RegistryEntries<ItemEntry> entries, RegistryId id, RegistryId like, Action<ItemEntry> configure)
    {
        ArgumentNullException.ThrowIfNull(entries); entries.AddLikeCore(id, like, configure);
    }
    /// <summary>Adds a recipe under the current mod's stable id, inheriting the source recipe's station and requirements.</summary>
    [RequiresCapability("registry.recipes.add")]
    public static void AddLike(this RegistryEntries<RecipeEntry> entries, RegistryId id, RegistryId like, Action<RecipeEntry> configure)
    {
        ArgumentNullException.ThrowIfNull(entries); entries.AddLikeCore(id, like, configure);
    }
    /// <summary>Adds a recipe at a station: a game station, or one a mod adds (<see cref="AddLike(RegistryEntries{StationEntry}, RegistryId, RegistryId, RegistryId, Action{StationEntry})"/>,
    /// whose recipes are the recipes that name it). Its requirements start as the like recipe's.</summary>
    [RequiresCapability("registry.recipes.add")]
    public static void AddLike(this RegistryEntries<RecipeEntry> entries, RegistryId id, RegistryId like, RegistryId station, Action<RecipeEntry> configure)
    {
        ArgumentNullException.ThrowIfNull(entries);
        if (station.Value is null) throw new ArgumentException("station is a stations Kiln id", nameof(station));
        entries.AddLikeCore(id, like, configure, new JsonObject { ["station"] = station.Value });
    }
    /// <summary>Adds a creature: a copy of a game creature's template under the current mod's stable id, with its components,
    /// behaviour and values; the fields set here are this entry's own. A copy of another added creature is refused.</summary>
    [RequiresCapability("registry.creatures.add")]
    public static void AddLike(this RegistryEntries<CreatureEntry> entries, RegistryId id, RegistryId like, Action<CreatureEntry> configure)
    {
        ArgumentNullException.ThrowIfNull(entries); entries.AddLikeCore(id, like, configure);
    }
    /// <summary>Adds a buff: a copy of a game buff's record (its program, configs and look) under the current mod's stable id.</summary>
    [RequiresCapability("registry.buffs.add")]
    public static void AddLike(this RegistryEntries<BuffEntry> entries, RegistryId id, RegistryId like, Action<BuffEntry> configure)
    {
        ArgumentNullException.ThrowIfNull(entries); entries.AddLikeCore(id, like, configure);
    }
    /// <summary>Adds a perk: a copy of a game perk under the current mod's stable id; items name it in their perks.</summary>
    [RequiresCapability("registry.perks.add")]
    public static void AddLike(this RegistryEntries<PerkEntry> entries, RegistryId id, RegistryId like, Action<PerkEntry> configure)
    {
        ArgumentNullException.ThrowIfNull(entries); entries.AddLikeCore(id, like, configure);
    }
    /// <summary>Adds an ability: a copy of a game ability's timed sequence under the current mod's stable id.</summary>
    [RequiresCapability("registry.abilities.add")]
    public static void AddLike(this RegistryEntries<AbilityEntry> entries, RegistryId id, RegistryId like, Action<AbilityEntry> configure)
    {
        ArgumentNullException.ThrowIfNull(entries); entries.AddLikeCore(id, like, configure);
    }
    /// <summary>Adds an impact: a copy of a game impact's template (a projectile or an area) under the current mod's stable id;
    /// it runs its like's program.</summary>
    [RequiresCapability("registry.impacts.add")]
    public static void AddLike(this RegistryEntries<ImpactEntry> entries, RegistryId id, RegistryId like, Action<ImpactEntry> configure)
    {
        ArgumentNullException.ThrowIfNull(entries); entries.AddLikeCore(id, like, configure);
    }
    /// <summary>Adds a skill-tree node like a game node (its effect, kind, class and levels), linked as its like node is. The tree
    /// is built with it when the world loads; a character's save stays valid with or without the mod (a node that is gone is
    /// taken off before the game checks the tree). A node like a root of the tree is refused.</summary>
    [RequiresCapability("registry.skills.add")]
    public static void AddLike(this RegistryEntries<SkillNodeEntry> entries, RegistryId id, RegistryId like, Action<SkillNodeEntry> configure)
    {
        ArgumentNullException.ThrowIfNull(entries); entries.AddLikeCore(id, like, configure);
    }
    /// <summary>Adds a skill-tree node like a game node, linked with <paramref name="links"/> (game nodes or nodes a mod adds): it
    /// can be unlocked once one of them is.</summary>
    [RequiresCapability("registry.skills.add")]
    public static void AddLike(this RegistryEntries<SkillNodeEntry> entries, RegistryId id, RegistryId like, IReadOnlyList<RegistryId> links, Action<SkillNodeEntry> configure)
    {
        ArgumentNullException.ThrowIfNull(entries); ArgumentNullException.ThrowIfNull(links);
        if (links.Count == 0 || links.Any(l => l.Value is null)) throw new ArgumentException("an added node needs at least one link, each a skills Kiln id", nameof(links));
        entries.AddLikeCore(id, like, configure, new JsonObject { ["links"] = new JsonArray(links.Select(l => (JsonNode?)JsonValue.Create(l.Value)).ToArray()) });
    }
    /// <summary>Makes an item the current mod adds drop as random loot like another item (its labels, rarities and where it
    /// drops), with the stack sizes set here. The id is the item's: the item must be added by the same mod.</summary>
    [RequiresCapability("registry.loot.add")]
    public static void AddLike(this RegistryEntries<ItemLootEntry> entries, RegistryId id, RegistryId like, Action<ItemLootEntry> configure)
    {
        ArgumentNullException.ThrowIfNull(entries); entries.AddLikeCore(id, like, configure);
    }
    /// <summary>Adds a crafting station of the mod's own, placed by <paramref name="item"/> (an item a mod adds); the recipes that
    /// name it as their station are its recipes.</summary>
    [RequiresCapability("registry.stations.add")]
    public static void AddLike(this RegistryEntries<StationEntry> entries, RegistryId id, RegistryId like, RegistryId item, Action<StationEntry> configure)
    {
        ArgumentNullException.ThrowIfNull(entries);
        if (item.Value is null) throw new ArgumentException("item is an items Kiln id", nameof(item));
        entries.AddLikeCore(id, like, configure, new JsonObject { ["item"] = item.Value });
    }
    /// <summary>Adds a drop table of the current mod's own: a copy of a game drop table (its stacks, with their counts and chances)
    /// under the mod's stable id, so the game's table never changes. Its stacks are edited like any table's in
    /// <paramref name="configure"/> and later stages: counts, chances and weights, and stacks appended with
    /// <c>Entries.AppendNew()</c>. A crop's growth stage the mod clones through kiln.gamedata names it by its id in
    /// <c>DefaultInventory.defaultInventory</c>. A copy of another added table is refused.</summary>
    [RequiresCapability("registry.drops.add")]
    public static void AddLike(this RegistryEntries<DropTableEntry> entries, RegistryId id, RegistryId like, Action<DropTableEntry> configure)
    {
        ArgumentNullException.ThrowIfNull(entries); entries.AddLikeCore(id, like, configure);
    }
    /// <summary>Adds a new item as <see cref="AddLike(RegistryEntries{ItemEntry}, RegistryId, RegistryId, Action{ItemEntry})"/> does,
    /// with its own name and description (<paramref name="texts"/>; one left null shows the like item's): Kiln clients show them in
    /// tooltips, the inventory, crafting and the HUD. Since 0.2.0-dev.32.37.</summary>
    /// <example><code>stage.Items.AddLike(new("my-mod:frost_lance"), new("game:ammo_t1_spell_ice_bolt_lvl5"),
    ///     new RegistryTexts { Name = new("Frost Lance") { ["de"] = "Frostlanze" }, Description = "A lance of ice." }, item =&gt; { });</code></example>
    /// <exception cref="ArgumentException"><paramref name="texts"/> gives neither a name nor a description.</exception>
    [RequiresCapability("registry.items.add")]
    public static void AddLike(this RegistryEntries<ItemEntry> entries, RegistryId id, RegistryId like, RegistryTexts texts, Action<ItemEntry> configure)
    {
        ArgumentNullException.ThrowIfNull(entries); ArgumentNullException.ThrowIfNull(texts); entries.AddLikeCore(id, like, configure, texts: texts);
    }
    /// <summary>Adds a perk like a game perk with its own name and description (one left null shows the like perk's): Kiln clients
    /// show them where the game shows the perk's (an item's tooltip). Since 0.2.0-dev.32.37.</summary>
    /// <exception cref="ArgumentException"><paramref name="texts"/> gives neither a name nor a description.</exception>
    [RequiresCapability("registry.perks.add")]
    public static void AddLike(this RegistryEntries<PerkEntry> entries, RegistryId id, RegistryId like, RegistryTexts texts, Action<PerkEntry> configure)
    {
        ArgumentNullException.ThrowIfNull(entries); ArgumentNullException.ThrowIfNull(texts); entries.AddLikeCore(id, like, configure, texts: texts);
    }
    /// <summary>Adds a buff like a game buff with its own name and description (one left null shows the like buff's): Kiln clients
    /// show them where the game shows the buff's (the HUD's status icons). Since 0.2.0-dev.32.37.</summary>
    /// <exception cref="ArgumentException"><paramref name="texts"/> gives neither a name nor a description.</exception>
    [RequiresCapability("registry.buffs.add")]
    public static void AddLike(this RegistryEntries<BuffEntry> entries, RegistryId id, RegistryId like, RegistryTexts texts, Action<BuffEntry> configure)
    {
        ArgumentNullException.ThrowIfNull(entries); ArgumentNullException.ThrowIfNull(texts); entries.AddLikeCore(id, like, configure, texts: texts);
    }
    /// <summary>Changes the name and description of the items <paramref name="pattern"/> selects (an id or a glob), in the alter or
    /// final pass: items a mod added through the registry, this mod's or another's. A text left null stays as it is; an object replaces
    /// only the languages it names, while a plain string (every language, <c>"*"</c>) replaces what earlier mods gave in any language. A game item, or one an older API or a block defined, is refused with the reason
    /// (its texts are the game's, or its definition's). GameStart only: a later entry point's edit is RestartRequired, since the
    /// added item's definition carries its texts. Since 0.2.0-dev.32.37.</summary>
    /// <exception cref="ArgumentException"><paramref name="texts"/> gives neither a name nor a description.</exception>
    public static void SetTexts(this RegistryEntries<ItemEntry> entries, string pattern, RegistryTexts texts)
    {
        ArgumentNullException.ThrowIfNull(entries); entries.SetTextsCore(pattern, texts);
    }
    /// <summary>Changes the name and description of the perks <paramref name="pattern"/> selects, as
    /// <see cref="SetTexts(RegistryEntries{ItemEntry}, string, RegistryTexts)"/> does for items. Since 0.2.0-dev.32.37.</summary>
    /// <exception cref="ArgumentException"><paramref name="texts"/> gives neither a name nor a description.</exception>
    public static void SetTexts(this RegistryEntries<PerkEntry> entries, string pattern, RegistryTexts texts)
    {
        ArgumentNullException.ThrowIfNull(entries); entries.SetTextsCore(pattern, texts);
    }
    /// <summary>Changes the name and description of the buffs <paramref name="pattern"/> selects, as
    /// <see cref="SetTexts(RegistryEntries{ItemEntry}, string, RegistryTexts)"/> does for items. Since 0.2.0-dev.32.37.</summary>
    /// <exception cref="ArgumentException"><paramref name="texts"/> gives neither a name nor a description.</exception>
    public static void SetTexts(this RegistryEntries<BuffEntry> entries, string pattern, RegistryTexts texts)
    {
        ArgumentNullException.ThrowIfNull(entries); entries.SetTextsCore(pattern, texts);
    }
    /// <summary>Sets the name or description of one item by exact ID during GameStart Alter or Final.
    /// Other items sharing the original text keep it. The client chooses its current language, then its primary
    /// language, English and finally <c>*</c>. If none match, it uses the original translation. For the same
    /// slot and language the later mod wins, and the conflict report names both; a plain string (every language, <c>"*"</c>)
    /// replaces what earlier mods gave in any language, while an object changes only the languages it names. Registry additions take a
    /// regular text edit. Later entry points return RestartRequired. Since 0.2.0-dev.33.3.</summary>
    /// <remarks>Declare shared edits on both peers. The client reports presentation support through
    /// <c>registry.items.game_texts</c> and needs a verified mapping for every requested slot. If a slot
    /// is refused, the item keeps its original texts. The client applies accepted edits on its world step.
    /// Unloading a code owner withdraws its contributions on the next client step. Restart to change file
    /// declarations. A dedicated server compares shared edits and leaves game records unchanged. Server-side
    /// mods with <c>"clients": "kiln"</c> can send translations to joining Kiln clients via content sync.
    /// Installed edits take priority per language. <c>Items.DisplayName</c>, <c>Items.DisplayNameIn</c> and
    /// <c>Items.Description</c> use the active item texts before the shipped ones.</remarks>
    /// <example><code>stage.Items.SetTexts(RegistryId.Game("ammo_t1_spell_ice_bolt_lvl5"), new RegistryTexts { Name = "Frost Lance" });</code></example>
    /// <param name="entries">The item entries in this Alter or Final pass.</param>
    /// <param name="id">One exact game or registry-added item ID.</param>
    /// <param name="texts">The name, description or both. Omitted slots keep their existing texts.</param>
    /// <exception cref="ArgumentNullException">The entries or texts are null.</exception>
    /// <exception cref="ArgumentException"><paramref name="id"/> is the default value, or <paramref name="texts"/> gives neither a
    /// name nor a description.</exception>
    public static void SetTexts(this RegistryEntries<ItemEntry> entries, RegistryId id, RegistryTexts texts)
    {
        ArgumentNullException.ThrowIfNull(entries); entries.SetTextsCore(id, texts);
    }
    /// <summary>Sets the name or description of one perk by exact ID during GameStart Alter or Final.
    /// Other perks sharing the original text keep it, and perk clones inherit the unmodified stock tag.
    /// A plain string replaces what earlier mods gave in any language; an object changes only the languages it names.
    /// Check <c>registry.perks.game_texts</c> for client presentation support. Server-side mods with
    /// <c>"clients": "kiln"</c> sync stock perk translations to compatible joining clients. Since 0.2.0-dev.33.3.</summary>
    /// <param name="entries">The perk entries in this Alter or Final pass.</param>
    /// <param name="id">One exact game or registry-added perk ID.</param>
    /// <param name="texts">The name, description or both. Omitted slots keep their existing texts.</param>
    /// <exception cref="ArgumentNullException">The entries or texts are null.</exception>
    /// <exception cref="ArgumentException"><paramref name="id"/> is the default value, or <paramref name="texts"/> gives neither a
    /// name nor a description.</exception>
    public static void SetTexts(this RegistryEntries<PerkEntry> entries, RegistryId id, RegistryTexts texts)
    {
        ArgumentNullException.ThrowIfNull(entries); entries.SetTextsCore(id, texts);
    }
    /// <summary>Sets the name or description of one buff by exact ID during GameStart Alter or Final.
    /// Other buffs sharing the original text keep it, and buff clones inherit the unmodified stock tag.
    /// A plain string replaces what earlier mods gave in any language; an object changes only the languages it names.
    /// Check <c>registry.buffs.game_texts</c> for client presentation support. Server-side mods with
    /// <c>"clients": "kiln"</c> sync stock buff translations to compatible joining clients. Since 0.2.0-dev.33.3.</summary>
    /// <param name="entries">The buff entries in this Alter or Final pass.</param>
    /// <param name="id">One exact game or registry-added buff ID.</param>
    /// <param name="texts">The name, description or both. Omitted slots keep their existing texts.</param>
    /// <exception cref="ArgumentNullException">The entries or texts are null.</exception>
    /// <exception cref="ArgumentException"><paramref name="id"/> is the default value, or <paramref name="texts"/> gives neither a
    /// name nor a description.</exception>
    public static void SetTexts(this RegistryEntries<BuffEntry> entries, RegistryId id, RegistryTexts texts)
    {
        ArgumentNullException.ThrowIfNull(entries); entries.SetTextsCore(id, texts);
    }
    /// <summary>Replaces the title (<see cref="RegistryTexts.Name"/>) and the text (<see cref="RegistryTexts.Description"/>) of one
    /// lore note, wherever the game shows it: the note's window in the world and its page in the journal. Each language and each of
    /// the two apart; what is left out, and every language not given (without <c>"en"</c> or <c>"*"</c>), shows the game's own.
    /// A plain string is every language's: it replaces what an earlier mod gave in any language.
    /// The game's markup works, and a text has no length limit of Kiln's own. In Alter or Final at the start, or while a world runs
    /// with <c>Registries.Change</c> (reverting it brings back what showed before). Saves are not touched: which pages a player
    /// found stays as it is. A server-only mod's texts reach the joining Kiln players. Since 0.2.0-dev.33.30.</summary>
    /// <example><code>stage.Lore.SetTexts(RegistryId.Game("lore_1a2b3c4d"), new RegistryTexts { Name = "A New Title", Description = "A new text." });</code></example>
    /// <param name="entries">The lore entries in this Alter or Final pass.</param>
    /// <param name="id">A note's id (<see cref="LoreNotes"/> lists them).</param>
    /// <param name="texts">The title, the text or both.</param>
    /// <exception cref="ArgumentNullException">The entries or texts are null.</exception>
    /// <exception cref="ArgumentException"><paramref name="id"/> is the default value, or <paramref name="texts"/> gives neither a
    /// name nor a description.</exception>
    public static void SetTexts(this RegistryEntries<LoreEntry> entries, RegistryId id, RegistryTexts texts)
    {
        ArgumentNullException.ThrowIfNull(entries); entries.SetTextsCore(id, texts);
    }
    /// <summary>Hides matching items from loot, drops and recipes. Copies already in inventories, equipment or containers stay usable.
    /// Refused whole for an item when drop exclusion is unproven or would leave an unsafe all-zero group.</summary>
    [RequiresCapability("registry.items.remove")]
    public static void Remove(this RegistryEntries<ItemEntry> entries, string pattern)
    {
        ArgumentNullException.ThrowIfNull(entries); entries.RemoveCore(pattern);
    }
    /// <summary>Hides matching recipes from station lists and the crafting menu; recipe data is retained.</summary>
    [RequiresCapability("registry.recipes.remove")]
    public static void Remove(this RegistryEntries<RecipeEntry> entries, string pattern)
    {
        ArgumentNullException.ThrowIfNull(entries); entries.RemoveCore(pattern);
    }
    /// <summary>Disables matching random-loot entries without removing their items or existing copies.</summary>
    [RequiresCapability("registry.loot.remove")]
    public static void Remove(this RegistryEntries<ItemLootEntry> entries, string pattern)
    {
        ArgumentNullException.ThrowIfNull(entries); entries.RemoveCore(pattern);
    }
}
