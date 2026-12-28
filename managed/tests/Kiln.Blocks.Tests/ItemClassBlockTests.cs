using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.BlockTests;

/// <summary>The class an item block names (ItemInfo.itemClassAlignment): one rule on the item it makes, nothing when it names none.</summary>
public sealed class ItemClassBlockTests
{
    private static JsonObject Lower<T>(T block) where T : class, IBlock =>
        Compiler.Lower(new ModBlocks("item-class-test", 1) { ManifestClients = "mod" }, "it", block).Low.Json;

    private static string? Named(JsonObject low) => (string?)low["itemsRules"]?["itemClassAlignment"];

    private static T Json<T>(string json) => JsonSerializer.Deserialize<T>(json, BlockJson.SharedOptions)!;

    private static readonly WandAttack Bolt = new()
    {
        Cast = new CastBlock { ManaCost = 4 },
        Delivery = new ProjectileBlock { OnHit = [new EffectBlock { Damage = new DamageBlock { Ice = 12 } }] },
    };

    [Theory]
    [InlineData(ItemClass.None, "None")]
    [InlineData(ItemClass.Warrior, "Warrior")]
    [InlineData(ItemClass.Mage, "Mage")]
    [InlineData(ItemClass.Ranger, "Ranger")]
    public void Every_item_block_can_name_a_class_in_the_games_word(ItemClass cls, string game)
    {
        Assert.Equal(game, Named(Lower(new ArmorBlock { Name = "Robe", Slot = ArmorSlot.Chest, ItemClass = cls })));
        Assert.Equal(game, Named(Lower(new WeaponBlock { Name = "Blade", Class = WeaponClass.Sword, ItemClass = cls })));
        Assert.Equal(game, Named(Lower(new WandBlock { Name = "Twig", Primary = Bolt, ItemClass = cls })));
        Assert.Equal(game, Named(Lower(new CosmeticBlock { Name = "Hood", Slot = CosmeticSlot.Head, Look = new WornLook { Like = "Vanity_TX_Hunter_Helmet" }, ItemClass = cls })));
    }

    [Fact]
    public void A_block_that_names_none_writes_nothing_so_the_item_keeps_its_neighbours()
    {
        Assert.Null(Lower(new ArmorBlock { Name = "Robe", Slot = ArmorSlot.Chest })["itemsRules"]);
        Assert.Null(Lower(new WeaponBlock { Name = "Blade", Class = WeaponClass.Sword })["itemsRules"]);
    }

    [Fact]
    public void Json_names_it_in_small_letters_and_a_mistake_lists_the_names()
    {
        Assert.Equal(ItemClass.Mage, Json<ArmorBlock>("""{ "name": "Robe", "slot": "chest", "itemClass": "mage" }""").ItemClass);
        Assert.Null(Json<ArmorBlock>("""{ "name": "Robe", "slot": "chest" }""").ItemClass);
        var e = Assert.Throws<JsonException>(() => Json<ArmorBlock>("""{ "name": "Robe", "slot": "chest", "itemClass": "wizard" }"""));
        Assert.Contains("none, warrior, mage, ranger", e.Message);
    }

    [Fact]
    public void A_number_that_is_no_class_is_the_authors_mistake()
    {
        var e = Assert.Throws<BlockError>(() => Lower(new ArmorBlock { Name = "Robe", Slot = ArmorSlot.Chest, ItemClass = (ItemClass)9 }));
        Assert.Equal("itemClass", e.Field);
    }
}
