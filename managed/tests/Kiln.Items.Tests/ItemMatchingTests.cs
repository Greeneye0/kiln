// SPDX-License-Identifier: MIT
// One call says whether an item is a certain one (since 1.0): Items.IdsOf, ItemId.Is, PlayerItem.Is, Items.NameOf and Items.ClassOf
// as a client that joined another's world has them: no item list of a world, the game's own data instead.
using Xunit;

#pragma warning disable KILNX033

namespace Kiln;

[Collection("game names")]
public sealed class ItemMatchingTests : IDisposable
{
    private static readonly ItemId Logs = new(722268629);          // Material_T1_Wood_Logs, "Wood Logs"
    private static readonly ItemId Fur = new(1162185590);          // Armor_T0_Fur_Chest, "Fur Chest"
    private static readonly ItemId Rogue = new(1676245323);        // two items the game calls "Rogue Chestplate"
    private static readonly ItemId RogueFound = new(3836740140);

    public ItemMatchingTests()
    {
        Reset();
        GameTextStore.UseSource(new ScriptedTexts { Why = "not read yet" });
        GameNames.LanguageOverride = () => "en-us";
        ItemMatcher.ClientOverride = true;
        GameItemCatalog.Synchronous = true;
        GameItemCatalog.IdsOverride = () => (new[] { Logs.Value, Fur.Value, Rogue.Value, RogueFound.Value }, Array.Empty<uint>());
        DefinedNames.CalledOverride = (_, _) => [];
        DefinedNames.ChangesOverride = () => 0;
    }

    public void Dispose() => Reset();

    private static void Reset()
    {
        ItemMatcher.ResetForTests();
        ItemClassReads.ResetForTests();
        GameItemCatalog.ResetForTests();
        GameNames.ResetForTests();
        GameItemTexts.ResetForTests();
        GameTextStore.ResetForTests();
        DefinedNames.ResetForTests();
    }

    [Theory]
    [InlineData("Material_T1_Wood_Logs")]
    [InlineData("material_t1_WOOD_logs")]
    [InlineData("Wood Logs")]
    [InlineData(" wood logs ")]
    [InlineData("0x2b0cf1d5")]
    [InlineData("0X2B0CF1D5")]
    [InlineData("722268629")]
    [InlineData("game:material_t1_wood_logs")]
    [InlineData("game:Material_T1_Wood_Logs")]
    public void A_joined_client_knows_an_item_by_every_name_and_by_its_id(string name)
    {
        Assert.Empty(Items.All);
        Assert.Null(Items.Lookup(name));
        Assert.Equal([Logs], Items.IdsOf(name));
        Assert.True(Logs.Is(name));
        Assert.True(new PlayerItem(Logs.Value).Is(name));
        Assert.False(Fur.Is(name));
        Assert.False(default(PlayerItem).Is(name));
    }

    [Fact]
    public void Items_that_share_the_name_players_see_all_match()
    {
        Assert.Equal([Rogue, RogueFound], Items.IdsOf("Rogue Chestplate").OrderBy(i => i.Value));
        Assert.True(Rogue.Is("rogue chestplate"));
        Assert.True(RogueFound.Is("rogue chestplate"));
        Assert.Equal([Rogue], Items.IdsOf(Items.NameOf(Rogue)));  // the internal name is one item's
    }

    [Fact]
    public void Nothing_is_no_items_name()
    {
        foreach (var none in new[] { null, "", "  ", "0", "0x0", "0xzz", "no_such_item", "my-mod:no_such_item" })
        {
            Assert.Empty(Items.IdsOf(none!));
            Assert.False(Logs.Is(none!));
        }
        Assert.False(ItemId.None.Is("0"));
    }

    [Fact]
    public void A_name_is_resolved_once_and_again_when_the_list_changes()
    {
        const string name = "Material_T1_Wood_Logs";
        for (var i = 0; i < 100; i++) Assert.True(Logs.Is(name));
        for (var i = 0; i < 100; i++) Assert.True(Logs.Is(string.Concat("Material_T1_", "Wood_Logs")));
        Assert.Equal(1, ItemMatcher.Resolved);
        GameItemCatalog.Invalidate();
        Assert.True(Logs.Is(name));
        Assert.True(Logs.Is(name));
        Assert.Equal(2, ItemMatcher.Resolved);
        var changes = 1ul;
        DefinedNames.ChangesOverride = () => changes;  // a mod defined an item
        DefinedNames.CalledOverride = (text, shown) => !shown && text == "frost_crown" ? [77u] : [];
        Assert.True(new ItemId(77).Is("frost_crown"));
        Assert.True(Logs.Is(name));
        Assert.Equal(4, ItemMatcher.Resolved);
    }

    [Fact]
    public void Asking_again_costs_no_memory()
    {
        const string known = "Material_T1_Wood_Logs", unknown = "no_such_item";
        GameItemCatalog.TextsInOverride = () => true;  // as in a running game
        Assert.True(Logs.Is(known));
        Assert.False(Logs.Is(unknown));
        var least = long.MaxValue;  // of a few rounds: another test's change of the catalog may fall into one, and a name is looked up anew then
        for (var round = 0; round < 20 && least >= 1000; round++)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 1000; i++) _ = Logs.Is(known) | Logs.Is(unknown);
            least = Math.Min(least, GC.GetAllocatedBytesForCurrentThread() - before);
        }
        Assert.True(least < 1000, $"1000 asks allocate {least} bytes; one read of Items.All {Cost(static () => _ = Items.All)}, " +
            $"of the catalog's revision {Cost(static () => _ = GameItemCatalog.Revision)}, of the new items' {Cost(static () => _ = DefinedNames.Changes())}");

        static long Cost(Action read)
        {
            read();
            var before = GC.GetAllocatedBytesForCurrentThread();
            read();
            return GC.GetAllocatedBytesForCurrentThread() - before;
        }
    }

    [Fact]
    public void Internal_and_English_names_answer_before_the_games_data_is_read()
    {
        GameItemCatalog.IdsOverride = () => null;
        Assert.False(GameItemCatalog.Ready);
        Assert.Equal([Logs], Items.IdsOf("Material_T1_Wood_Logs"));
        Assert.Equal([Fur], Items.IdsOf("Fur Chest"));
        Assert.False(ItemMatcher.Resolve("no_such_item")!.Unknown);  // nobody can say yet that there is none
        GameItemCatalog.IdsOverride = () => (new[] { Logs.Value }, Array.Empty<uint>());
        Assert.True(ItemMatcher.Resolve("no_such_item")!.Unknown);
        Assert.False(ItemMatcher.Resolve("Material_T1_Wood_Logs")!.Unknown);
        Assert.True(ItemMatcher.Resolve("0x00000007")!.Unknown);
        Assert.False(ItemMatcher.Resolve("722268629")!.Unknown);
    }

    [Fact]
    public async Task The_players_own_language_works_beside_the_English_name()
    {
        var source = new ScriptedTexts();
        source.Tables["de-de"] = new Dictionary<uint, string> { [1] = "Holzstämme" };
        GameTextStore.UseSource(source);
        GameNames.LanguageOverride = () => "de-de";
        GameLanguageSource.Override = () => "de-de";
        try
        {
            GameItemTexts.Override = i => i == Logs ? new ItemTextTags(1, 0, 0, 0) : null;
            await GameTextStore.LoadAsync("de-de", TestContext.Current.CancellationToken);
            Assert.Equal([Logs], Items.IdsOf("holzstämme"));
            Assert.Equal([Logs], Items.IdsOf("Wood Logs"));
        }
        finally
        {
            GameLanguageSource.ResetForTests();
        }
    }

    [Fact]
    public void The_first_kind_of_name_that_fits_decides()
    {
        // a mod's own item called as the game's logs are shown: the name its mod gave it comes before the names players see
        DefinedNames.CalledOverride = (text, shown) => !shown && text == "Wood Logs" ? [77u] : [];
        Assert.Equal([new ItemId(77)], Items.IdsOf("Wood Logs"));
        // two that players see under one name: the game's and a mod's
        DefinedNames.ChangesOverride = () => 1;
        DefinedNames.CalledOverride = (text, shown) => shown && text == "Wood Logs" ? [77u] : [];
        Assert.Equal([new ItemId(77), Logs], Items.IdsOf("Wood Logs"));
    }

    [Fact]
    public void An_items_internal_name_is_known_without_a_world()
    {
        Assert.Null(Items.Get(Logs));
        Assert.Equal("Material_T1_Wood_Logs", Items.NameOf(Logs));
        Assert.Equal("", Items.NameOf(ItemId.None));
        Assert.Equal("", Items.NameOf(new ItemId(7)));
    }

    [Fact]
    public void The_class_comes_from_the_games_data_where_there_is_no_world_list()
    {
        ItemClassReads.DataOverride = id => id == Fur.Value ? ItemClass.Warrior : id == Logs.Value ? ItemClass.None : null;
        Assert.Null(Items.Get(Fur));
        Assert.Equal(ItemClass.Warrior, Items.ClassOf(Fur));
        Assert.Equal(ItemClass.None, Items.ClassOf(Logs));
        Assert.Null(Items.ClassOf(new ItemId(7)));
        Assert.Null(Items.ClassOf(ItemId.None));
        var registry = new RegistryReadsFake();
        RegistryReads.Override = registry;
        try
        {
            registry.Row("items", "game:armor_t0_fur_chest", "itemClass", "Mage");  // a mod on this machine changed it
            Assert.Equal(ItemClass.Mage, Items.ClassOf(Fur));
            Assert.Equal(ItemClass.None, Items.ClassOf(Logs));
        }
        finally
        {
            RegistryReads.Override = null;
        }
    }

    [Fact]
    public void The_class_is_one_byte_of_the_items_data()
    {
        byte[] info = [9, 0, 1, 2, 3, 4];
        Assert.Equal([ItemClass.None, ItemClass.Warrior, ItemClass.Mage, ItemClass.Ranger, ItemClass.None],
            Enumerable.Range(1, 5).Select(at => ItemClassReads.ClassAt(info, at)!.Value));
        Assert.Null(ItemClassReads.ClassAt(info, 6));
        Assert.Null(ItemClassReads.ClassAt(info, -1));
    }
}
