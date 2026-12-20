// SPDX-License-Identifier: MIT
// Names for players of registry entries, stations, recipes, gems, props, voxel materials and selected entities (since
// 0.2.0-dev.31.35): ContentEntry, GameDataEntry, VoxelMaterial, StationInfo / ClientStationInfo / StationRecipe, StationStack,
// GemInfo, PlacedProp, SchematicProp and SelectedEntity. The chain: the game's text -> Kiln's shipped names -> the mod's -> a
// derived name; never null (the types whose DisplayName could be null or "" before are never either since then).
// Scripted texts and tables; items.tsv's ids and names.
using System.Numerics;
using System.Text;
using Xunit;

namespace Kiln.Blocks.Tests;

public sealed class DisplayNameTests : IDisposable
{
    private static readonly ItemId Logs = new(722268629);      // Material_T1_Wood_Logs, "Wood Logs" in items.tsv
    private static readonly ItemId Copper = new(731732847);    // Material_T2_Ore_Copper, "Copper Ore"

    private sealed class Texts(string? why = null) : IGameTextSource
    {
        public readonly Dictionary<string, Dictionary<uint, string>> Tables = new(StringComparer.Ordinal);
        public string? Unavailable => why;
        public IReadOnlyList<string> Languages => why is null ? [.. Tables.Keys] : [];

        public Dictionary<uint, string>? Read(string language, out string reason)
        {
            reason = Tables.ContainsKey(language) ? "" : GameTextStore.NotShipped(language, Languages);
            return Tables.TryGetValue(language, out var t) ? new Dictionary<uint, string>(t) : null;
        }
    }

    public DisplayNameTests()
    {
        Reset();
        // a dedicated server without a Kiln catalog unless a test says otherwise: no game texts at all
        GameTextStore.UseSource(new Texts(GameTextStore.ServerReason));
        GameLanguageSource.Override = () => "en-us";
    }

    public void Dispose()
    {
        Reset();
        GameLanguageSource.ResetForTests();
    }

    private static void Reset()
    {
        GameTextStore.ResetForTests();
        GameItemTexts.ResetForTests();
        GameNames.ResetForTests();
        DefinedNames.ResetForTests();
        DisplayNames.ResetForTests();
        DisplayNames.EnglishOverride = _ => null;
        GameDataCloneNames.Override = null;
    }

    private static async Task Client(Dictionary<uint, string> german)
    {
        var t = new Texts();
        t.Tables["de-de"] = german;
        GameTextStore.UseSource(t);
        GameLanguageSource.Override = () => "de-de";
        await GameTextStore.LoadAsync("de-de", default);
    }

    private static unsafe ContentEntry Entry(ContentRegistry registry, uint id, string name)
    {
        var bytes = Encoding.UTF8.GetBytes(name);
        fixed (byte* p = bytes)
        {
            var e = new ContentNative.Entry { Size = (uint)sizeof(ContentNative.Entry), Kind = (uint)registry.Kind, Id = id, Name = new NativeStr { Ptr = p, Len = (nuint)bytes.Length } };
            return new ContentEntry(registry, in e);
        }
    }

    private static unsafe GameDataEntry Data(GameDataSection section, uint id, string name, bool clone = false, Guid guid = default)
    {
        var bytes = Encoding.UTF8.GetBytes(name);
        fixed (byte* p = bytes)
        {
            var e = new GameDataNative.Entry
            {
                Size = (uint)sizeof(GameDataNative.Entry), Section = (uint)section, Id = id,
                Flags = clone ? GameDataNative.Clone : 0u, Name = new NativeStr { Ptr = p, Len = (nuint)bytes.Length },
            };
            guid.TryWriteBytes(new Span<byte>(e.Guid, 16));
            return new GameDataEntry(section, in e);
        }
    }

    // ---- registry entries --------------------------------------------------------------------------------------------

    [Fact]
    public void A_content_entry_is_named_as_its_item_or_recipe_or_from_its_debug_name()
    {
        var logs = Entry(Content.Items, Logs.Value, "Material_T1_Wood_Logs");
        Assert.Equal("Wood Logs", logs.DisplayName);                    // the shipped name on a server without texts
        Assert.Equal(DisplayNameSource.Catalog, logs.DisplayNameSource);
        Assert.Equal("Copper Ore", Entry(Content.Loot, Copper.Value, "Material_T2_Ore_Copper").DisplayName);

        // a game recipe: its first result's name, else the recipe's own name text
        GameNames.UseForTests(GameNameLayout.Measured, new(), new(), new() { [0x77] = (0, Logs.Value), [0x78] = (9, 0) }, "en-us", null);
        DisplayNames.EnglishOverride = tag => tag == 9 ? "Charcoal Batch" : null;
        Assert.Equal("Wood Logs", Entry(Content.Recipes, 0x77, "Recipe_Wood_Logs").DisplayName);
        Assert.Equal(("Charcoal Batch", DisplayNameSource.Game), (Entry(Content.Recipes, 0x78, "Recipe_Charcoal").DisplayName,
            Entry(Content.Recipes, 0x78, "Recipe_Charcoal").DisplayNameSource));

        var drops = Entry(Content.Drops, 0x12, "DefaultInventory_Enemy_Vukah_Melee");
        Assert.Equal("Default Inventory Enemy Vukah Melee", drops.DisplayName);
        Assert.Equal(DisplayNameSource.Derived, drops.DisplayNameSource);
        Assert.Equal("Drops 00000012", Entry(Content.Drops, 0x12, "").DisplayName);   // never empty
    }

    [Fact]
    public async Task A_gamedata_entry_is_named_by_the_game_by_its_mod_or_from_its_name()
    {
        var perk = Guid.NewGuid();
        GameNameTags.Buffs.UseForTests(new() { [0xb1] = 20 });
        DisplayNames.ResourceTagOverride = (g, type) => g == perk && type == "keen::Perk" ? 21 : null;
        await Client(new() { [20] = "Kälte", [21] = "Scharfe Klinge" });
        Assert.Equal("Kälte", Data(GameDataSection.Buffs, 0xb1, "buff_000000b1").DisplayName);
        Assert.Equal(DisplayNameSource.Game, Data(GameDataSection.Buffs, 0xb1, "buff_000000b1").DisplayNameSource);
        Assert.Equal("Scharfe Klinge", Data(GameDataSection.Perks, 0xc1, "Perk_KeenEdge", guid: perk).DisplayName);

        GameDataCloneNames.Override = (id, lang) => id == 0xd1 ? $"Frostbiss ({lang})" : null;
        var clone = Data(GameDataSection.Buffs, 0xd1, "mymod_Frostbite", clone: true);
        Assert.Equal("Frostbiss (de-de)", clone.DisplayName);
        Assert.Equal(DisplayNameSource.Mod, clone.DisplayNameSource);

        var template = Data(GameDataSection.Templates, 0xe1, "Enemy_Vukah_Melee");
        Assert.Equal("Vukah Melee", template.DisplayName);
        Assert.Equal(DisplayNameSource.Derived, template.DisplayNameSource);
        Assert.Equal("Wood Logs", Data(GameDataSection.Items, Logs.Value, "Material_T1_Wood_Logs").DisplayName);
    }

    [Fact]
    public async Task A_gamedata_entry_is_named_in_a_language_a_mods_status_or_perk_by_its_texts()
    {
        // GameDataEntry.DisplayNameIn (0.2.0-dev.33.23): what a server mod names a player's status in, with Players.LanguageOf
        GameDataCloneNames.Override = (id, lang) => id is 0xd1 or 0xd2 ? lang switch { "fr-fr" => "Engelure", "de-de" => "Frostbiss", _ => "Frostbite" } : null;
        var status = Data(GameDataSection.Buffs, 0xd1, "mymod_Frostbite", clone: true);
        var perk = Data(GameDataSection.Perks, 0xd2, "mymod_Frostbite_Perk", clone: true);
        Assert.Equal("Engelure", status.DisplayNameIn("fr-FR"));        // on a dedicated server (no game texts) as well
        Assert.Equal("Frostbiss", status.DisplayNameIn("de_DE"));
        Assert.Equal("Frostbite", status.DisplayNameIn("ja-jp"));
        Assert.Equal("Frostbite", status.DisplayNameIn(null));           // the game's language: as DisplayName
        Assert.Equal(status.DisplayName, status.DisplayNameIn(""));
        Assert.Equal("Engelure", perk.DisplayNameIn("fr-fr"));
        Assert.Equal(DisplayNameSource.Mod, status.DisplayNameSource);

        // a game buff: the game's text of that language
        GameNameTags.Buffs.UseForTests(new() { [0xb1] = 20 });
        await Client(new() { [20] = "Kälte" });
        Assert.Equal("Kälte", Data(GameDataSection.Buffs, 0xb1, "buff_000000b1").DisplayNameIn("de-de"));
        Assert.Equal("Frostbiss", status.DisplayNameIn(null));           // the client's game shows German
    }

    [Fact]
    public void A_clone_definition_names_itself_in_a_language()
    {
        const string json = """{"displayName":"Frostbite","texts":{"de":{"name":"Frostbiss"},"fr-fr":{"name":"Engelure"},"*":{"name":"Frost"}}}""";
        Assert.Equal("Frostbiss", GameDataCloneNames.NameIn(json, "de-de"));
        Assert.Equal("Engelure", GameDataCloneNames.NameIn(json, "fr-fr"));
        Assert.Equal("Frostbite", GameDataCloneNames.NameIn(json, "ja-jp"));     // displayName before "*"
        Assert.Equal("Frost", GameDataCloneNames.NameIn("""{"texts":{"*":{"name":"Frost"}}}""", "ja-jp"));
        Assert.Null(GameDataCloneNames.NameIn("""{"texts":{"de":{"name":"  "}}}""", "de-de"));
        Assert.Null(GameDataCloneNames.NameIn("not json", "de-de"));
    }

    [Fact]
    public void A_voxel_material_is_its_label_or_a_name_made_from_its_key()
    {
        var m = new VoxelMaterial(12, VoxelMaterialKind.Terrain, Guid.Empty, "TerrainStone", Copper, 8, [], null, 1, null, VoxelMaterialLabelSource.None);
        Assert.Equal("Terrain Stone", m.DisplayName);
        Assert.Equal(DisplayNameSource.Derived, m.DisplayNameSource);
        Assert.Equal("Cell 12", (m with { Name = "Cell12" }).DisplayName);
        var labelled = m with { Label = "Copper Ore", LabelSource = VoxelMaterialLabelSource.LootItem };
        Assert.Equal("Copper Ore", labelled.DisplayName);
        Assert.Equal(DisplayNameSource.Catalog, labelled.DisplayNameSource);  // the loot item's name is Kiln's shipped one here
    }

    // ---- stations, recipes, gems, props, selected entities -----------------------------------------------------------

    [Fact]
    public void Stations_and_recipes_have_a_display_name_that_is_never_empty()
    {
        var station = new StationInfo(new EntityId(5), 0x1a2b3c4d, default, default, -1, default, false, false, default, 0, 0, [], 0,
            TimeSpan.Zero, 0, null, null, [], [], [], false, "T1_Charcoal_Kiln_Factory");
        Assert.Equal("Charcoal Kiln Factory (T1)", station.DisplayName);  // not known: made from the template (null before the flip)
        Assert.Equal(DisplayNameSource.Derived, station.DisplayNameSource);
        Assert.Equal("Workshop 1a2b3c4d", (station with { Template = null }).DisplayName);
        Assert.Equal("Charcoal Kiln", (station with { DisplayName = "Charcoal Kiln" }).DisplayName);
        Assert.Equal(DisplayNameSource.Game, (station with { DisplayName = "Charcoal Kiln" }).DisplayNameSource);
        Assert.Equal(station, station with { });                         // equality: the known name, not the made one

        var recipe = new StationRecipe(0x77, 0x1a2b3c4d, [], [new StationStack(Logs, 2)], TimeSpan.FromSeconds(3), 0, true) { Name = "Recipe_Wood_Logs" };
        Assert.Equal("Recipe Wood Logs", recipe.DisplayName);
        Assert.Equal(DisplayNameSource.Derived, recipe.DisplayNameSource);
        Assert.Equal("Wood Logs", (recipe with { DisplayName = "Wood Logs" }).DisplayName);
        Assert.Equal(DisplayNameSource.Catalog, (recipe with { DisplayName = "Wood Logs" }).DisplayNameSource);  // its output's shipped name
        Assert.Equal("Recipe 00000077", (recipe with { Name = null }).DisplayName);

        var client = new ClientStationInfo(new EntityId(5), 0x1a2b3c4d, 0, default, default, default, default, [], false, 0, 0, 0, false,
            null, null, null, null, null, 0);
        Assert.Equal("Workshop 1a2b3c4d", client.DisplayName);          // the game's names are not read here (null before the flip)
        Assert.Equal(DisplayNameSource.Derived, client.DisplayNameSource);

        Assert.Equal("Wood Logs", new StationStack(Logs, 2).DisplayName);
        Assert.Equal(DisplayNameSource.Catalog, new StationStack(Logs, 2).DisplayNameSource);
        Assert.Equal("Nothing", new StationStack(ItemId.None, 0).DisplayName);  // never empty (owner)
    }

    [Fact]
    public void A_gem_is_named_as_its_item_or_by_its_mod()
    {
        var game = new GemInfo(Copper, "Material_T2_Ore_Copper", "Copper Ore", ItemRarity.Common, 1, 1, Guid.Empty, new Dictionary<uint, GemConfigValue>(), false);
        Assert.Equal("Copper Ore", game.DisplayName);
        Assert.Equal(DisplayNameSource.Catalog, game.DisplayNameSource);
        var mine = new GemInfo(new ItemId(0xdead), "mymod_Gem_Frost", "Gem of Frostbite", ItemRarity.Rare, 1, 1, Guid.Empty,
            new Dictionary<uint, GemConfigValue>(), true);
        Assert.Equal("Gem of Frostbite", mine.DisplayName);
        Assert.Equal(DisplayNameSource.Mod, mine.DisplayNameSource);
        Assert.Equal("Mymod Gem Frost", (mine with { DisplayName = null }).DisplayName);  // never null since 0.2.0-dev.31.35
        Assert.Equal(DisplayNameSource.Derived, (mine with { DisplayName = null }).DisplayNameSource);
    }

    [Fact]
    public void A_prop_is_named_as_its_item_its_template_or_its_template_name()
    {
        var chest = new PlacedProp(new EntityId(9), Guid.NewGuid(), "Prop_Chest_Wood_T1", default, Quaternion.Identity, Vector3.One, Logs.Value,
            TemplateKind.Prop, default);
        Assert.Equal("Wood Logs", chest.DisplayName);
        Assert.Equal(DisplayNameSource.Catalog, chest.DisplayNameSource);
        Assert.Equal("Chest Wood (T1)", (chest with { ItemId = 0 }).DisplayName);
        Assert.Equal(DisplayNameSource.Derived, (chest with { ItemId = 0 }).DisplayNameSource);
        var inSchematic = new SchematicProp(Guid.NewGuid(), "Prop_Torch_Wall_T2", Vector3.Zero, Quaternion.Identity, uint.MaxValue);
        Assert.Equal("Wall Torch (T2)", inSchematic.DisplayName);       // a kind noun behind its qualifier
        Assert.Equal("Wood Logs", (inSchematic with { ItemId = Logs.Value }).DisplayName);
    }

    [Fact]
    public void A_selected_entity_is_a_players_name_the_catalogs_or_its_template_name()
    {
        var wolf = new SelectedEntity(new EntityId(0x2a), null, "Animal_Wolf_T2", null, TemplateKind.Creature, null);
        Assert.Equal("Wolf (T2)", wolf.DisplayName);                     // never null since 0.2.0-dev.31.35
        Assert.Equal(DisplayNameSource.Derived, wolf.DisplayNameSource);
        Assert.Equal("Wolf", (wolf with { DisplayName = "Wolf" }).DisplayName);
        Assert.Equal(DisplayNameSource.Catalog, (wolf with { DisplayName = "Wolf" }).DisplayNameSource);
        Assert.Equal("Entity 0000002a", (wolf with { TemplateName = null }).DisplayName);
        Assert.Equal("Unnamed", default(SelectedEntity).DisplayName);
        Assert.Equal(new SelectedEntity(new EntityId(0x2a), null, "Animal_Wolf_T2", null, TemplateKind.Creature, null), wolf);
    }
}
