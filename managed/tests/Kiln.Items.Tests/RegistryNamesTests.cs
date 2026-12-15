// SPDX-License-Identifier: MIT
// dev.32 displayname-reg: the resolvers Kiln.Items and Kiln.Content register for Kiln.Api's table of registry entry names.
// Kiln.Items: items, loot, stations and the itemInfo view, by the items registry's id rule (the world's item list, else the
// catalog Kiln ships), named by ItemNames' chain. Kiln.Content: recipes (the first result's name, the recipe's text), buffs
// (the game's text), and the game-thread lists of recipes and perks read once when a name is first asked for (at once on the
// game's thread, else at the next service tick), and again at most every 30 s on a miss. Item ids and names are items.tsv's.
using Xunit;

namespace Kiln;

[Collection("game names")]
public sealed class RegistryNamesTests : IDisposable
{
    private static readonly ItemId Logs = new(722268629);      // Material_T1_Wood_Logs, "Wood Logs" in items.tsv
    private static readonly ItemId Copper = new(731732847);    // Material_T2_Ore_Copper, "Copper Ore"

    public RegistryNamesTests() => Reset();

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
        DisplayNames.EntryProvidersEnabled = false;
        ItemRegistryNames.ResetForTests();
        ContentRegistryNames.ResetForTests();
    }

    private static ItemInfo Info(ItemId id, string name, Guid guid = default) =>
        new(id, name, null, 100, ItemCategory.Materials, ItemRarity.Common, false, 1, 1, 0, 0, guid);

    [Fact]
    public void The_items_registry_s_ids_follow_its_rule()
    {
        var first = Info(new ItemId(10), "Material_T1_Sand", Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001"));
        var later = Info(new ItemId(11), "material_t1_SAND", Guid.Parse("bbbbbbbb-0000-4000-8000-000000000002"));
        var nameless = Info(new ItemId(0x2b0c0001), "");
        var ids = ItemRegistryNames.Index([first, later, nameless]);
        Assert.Equal(10u, ids["game:material_t1_sand"]);                     // the first holder keeps the name
        Assert.Equal(10u, ids["game:material_t1_sand~aaaaaaaa"]);
        Assert.Equal(11u, ids["game:material_t1_sand~bbbbbbbb"]);
        Assert.Equal(0x2b0c0001u, ids["game:item_2b0c0001"]);
    }

    [Fact]
    public void An_item_s_entry_has_the_item_s_name_from_the_world_s_list_else_the_shipped_catalog()
    {
        ItemRegistryNames.ListOverride = () => [Info(Logs, "Material_T1_Wood_Logs")];
        ItemRegistryNames.Register();
        Assert.Equal(("Wood Logs", DisplayNameSource.Catalog), DisplayNames.Entry("items", "game:material_t1_wood_logs"));
        Assert.Equal(("Wood Logs", DisplayNameSource.Catalog), DisplayNames.Entry("loot", "game:material_t1_wood_logs"));
        Assert.Equal(("Wood Logs", DisplayNameSource.Catalog), DisplayNames.Entry("items", "game:item_2b0cf1d5"));   // by its id
        // a game client without a world's list: the catalog Kiln ships has the debug names
        Assert.Equal(("Copper Ore", DisplayNameSource.Catalog), DisplayNames.Entry("items", "game:material_t2_ore_copper"));
        Assert.Equal(Copper.Value, ItemRegistryNames.IdOf("game:material_t2_ore_copper"));
        // an id no list has: the name made from the id
        Assert.Null(ItemRegistryNames.Item("my-mod:stout_logs"));
        Assert.Equal(("Stout Logs", DisplayNameSource.Derived), DisplayNames.Entry("items", "my-mod:stout_logs"));
    }

    // 0.2.0-dev.32.37 (lane G): an item a registry add made is found by its Kiln id (its definition's registryId) and named by the
    // name its add gave it; without one (and no readable text of its like item) by its Kiln id, never its internal debug name
    [Fact]
    public void A_registry_added_item_is_named_by_its_given_name_else_by_its_kiln_id()
    {
        var lance = new ItemId(0x7a000001);
        var plain = new ItemId(0x7a000002);
        ItemRegistryNames.ListOverride = () => [Info(Logs, "Material_T1_Wood_Logs"), Info(lance, "Kiln_Registry_items_aaaa"), Info(plain, "Kiln_Registry_items_bbbb")];
        DefinedNames.RegistryItemOverride = id => id switch { "my-mod:frost_lance" => lance.Value, "my-mod:plain_logs" => plain.Value, _ => null };
        DefinedNames.Override = (id, _) => id == lance.Value ? "Frost Lance" : null;
        ItemRegistryNames.Register();
        Assert.Equal(lance.Value, ItemRegistryNames.IdOf("my-mod:frost_lance"));
        Assert.Equal(("Frost Lance", DisplayNameSource.Mod), DisplayNames.Entry("items", "my-mod:frost_lance"));
        Assert.Null(ItemRegistryNames.Item("my-mod:plain_logs"));
        Assert.Equal(("Plain Logs", DisplayNameSource.Derived), DisplayNames.Entry("items", "my-mod:plain_logs"));
    }

    // an unnamed added item keeps its base item's name tag, so its name is the base's (a game client shows that text)
    [Fact]
    public void A_registry_added_item_without_a_name_is_named_like_its_base()
    {
        var plain = new ItemId(0x7a000002);
        ItemRegistryNames.ListOverride = () => [Info(Logs, "Material_T1_Wood_Logs"), Info(plain, "Kiln_Registry_items_bbbb")];
        DefinedNames.RegistryItemOverride = id => id == "my-mod:plain_logs" ? plain.Value : null;
        DefinedNames.Override = (_, _) => null;
        DefinedNames.RootBaseOverride = id => id == plain.Value ? Logs.Value : null;
        ItemRegistryNames.Register();
        Assert.Equal(("Wood Logs", DisplayNameSource.Catalog), DisplayNames.Entry("items", "my-mod:plain_logs"));
        Assert.Equal("Wood Logs", ItemNames.Of(plain).Name);
    }

    [Fact]
    public void A_station_is_named_by_its_item_else_by_its_workshop_s_text()
    {
        GameLanguageSource.Override = () => "en-us";
        DisplayNames.EnglishOverride = tag => tag == 30 ? "Alchemist's Station" : null;
        GameNames.UseForTests(GameNameLayout.Measured, new(), new() { [0x2a] = (30, 0), [0x2b] = (0, Logs.Value) }, new(), "en-us", texts: null);
        ItemRegistryNames.ListOverride = () => [Info(Logs, "Material_T1_Wood_Logs")];
        ItemRegistryNames.Register();
        Assert.Equal(("Wood Logs", DisplayNameSource.Catalog), DisplayNames.Entry("stations", "game:material_t1_wood_logs"));
        Assert.Equal(("Alchemist's Station", DisplayNameSource.Game), DisplayNames.Entry("stations", "game:station_0000002a"));
        Assert.Equal(("Wood Logs", DisplayNameSource.Catalog), DisplayNames.Entry("stations", "game:station_0000002b"));  // its workshop's item
        Assert.Equal(("Station 0000002c", DisplayNameSource.Derived), DisplayNames.Entry("stations", "game:station_0000002c"));
    }

    [Fact]
    public void A_recipe_by_its_id_is_named_by_its_first_result_else_its_text_and_a_buff_by_the_game()
    {
        GameLanguageSource.Override = () => "en-us";
        DisplayNames.EnglishOverride = tag => tag switch { 31 => "Plank Recipe", 20 => "Chill", _ => null };
        GameNames.UseForTests(GameNameLayout.Measured, new(), new(), new() { [0x51] = (31, Logs.Value), [0x52] = (31, 0) }, "en-us", texts: null);
        GameNameTags.Buffs.UseForTests(new() { [0x1a2b3c4d] = 20 });
        ContentRegistryNames.TickOverride = () => true;
        ContentRegistryNames.ReadOverride = () => null;   // kiln.content not ready: no lists
        ContentRegistryNames.Register();
        Assert.Equal(("Wood Logs", DisplayNameSource.Catalog), DisplayNames.Entry("recipes", "game:recipe_00000051"));
        Assert.Equal(("Plank Recipe", DisplayNameSource.Game), DisplayNames.Entry("recipes", "game:recipe_00000052"));
        Assert.Equal(("Chill", DisplayNameSource.Game), DisplayNames.Entry("buffs", "game:buff_1a2b3c4d"));
        // Receipt precedes client Pre. A read in between must not cache the original forever.
        bool applied = false;
        DisplayNames.StockBuffLabel = (id, desc, _) => applied && !desc && id == 0x1a2b3c4d ? "Bitter Cold" : null;
        Assert.Equal(("Chill", DisplayNameSource.Game), DisplayNames.Entry("buffs", "game:buff_1a2b3c4d"));
        applied = true;
        Assert.Equal(("Bitter Cold", DisplayNameSource.Mod), DisplayNames.Entry("buffs", "game:buff_1a2b3c4d"));
        applied = false;
        Assert.Equal(("Chill", DisplayNameSource.Game), DisplayNames.Entry("buffs", "game:buff_1a2b3c4d"));
        Assert.Equal(("Buff 00000099", DisplayNameSource.Derived), DisplayNames.Entry("buffs", "game:buff_00000099"));
        Assert.Equal(("Frost Nova", DisplayNameSource.Derived), DisplayNames.Entry("buffs", "my-mod:frost_nova"));
        Assert.Equal(("Damage Ice", DisplayNameSource.Derived), DisplayNames.Entry("perks", "game:perk_damage_ice"));
        Assert.Equal(("Building 0000000f", DisplayNameSource.Derived), DisplayNames.Entry("materials", "game:building_0000000f"));
    }

    [Fact]
    public void The_game_thread_lists_are_read_once_when_first_asked_and_again_at_most_every_30_s()
    {
        long now = 5;
        var reads = 0;
        var empty = new ContentRegistryNames.Lists(new Dictionary<string, ContentEntry>(), new Dictionary<string, GameDataEntry>(), new Dictionary<string, GameDataEntry>());
        ContentRegistryNames.Clock = () => now;
        ContentRegistryNames.ReadOverride = () => { reads++; return empty; };
        var onTick = false;
        ContentRegistryNames.TickOverride = () => onTick;
        Assert.Null(ContentRegistryNames.Perk("game:perk_damage_ice"));   // off the game's thread: read at the next service tick
        Assert.Equal(0, reads);
        Assert.Null(ContentRegistryNames.Perk("game:perk_damage_ice"));   // that read is pending: nothing more is asked
        ContentRegistryNames.ResetForTests();
        ContentRegistryNames.Clock = () => now;
        ContentRegistryNames.ReadOverride = () => { reads++; return empty; };
        onTick = true;
        ContentRegistryNames.TickOverride = () => onTick;
        Assert.Null(ContentRegistryNames.Perk("game:perk_damage_ice"));   // on the game's thread: read at once
        Assert.Equal(1, reads);
        Assert.Null(ContentRegistryNames.Recipe("game:plank"));
        Assert.Equal(1, reads);                                           // a miss within 30 s reads nothing
        now += ContentRegistryNames.RereadMs;
        Assert.Null(ContentRegistryNames.Recipe("game:plank"));
        Assert.Equal(2, reads);
    }

    [Fact]
    public void Content_lists_are_indexed_by_the_registries_id_rule()
    {
        var ids = ContentRegistryNames.Index<string>(
        [
            ("Recipe_Plank", 1, Guid.Parse("11111111-0000-4000-8000-000000000001"), "plank"),
            ("recipe_PLANK", 2, Guid.Parse("22222222-0000-4000-8000-000000000002"), "plank2"),
            ("", 3, Guid.Empty, "nameless"),
        ], static (id, _) => $"recipe_{id:x8}");
        Assert.Equal("plank", ids["game:recipe_plank"]);
        Assert.Equal("plank2", ids["game:recipe_plank~22222222"]);
        Assert.Equal("nameless", ids["game:recipe_00000003"]);
    }
}
