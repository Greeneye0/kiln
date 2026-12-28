// SPDX-License-Identifier: MIT
// An item's class (since Kiln 1.0): from the catalog, through the record a mod built before it uses, and beside a skill node's.
using Xunit;

namespace Kiln.TestKit.Tests;

public sealed class ItemClassTests
{
    [Fact]
    public void An_items_class_is_in_the_catalog_and_none_without_one()
    {
        using var kiln = new KilnHarness();
        var robe = kiln.Items.AddItem("Armor_Mage_Chest", 1, ItemCategory.Equipment, gear: true, levelMin: 1, levelMax: 5);
        var cape = kiln.Items.AddItem("Vanity_Chest", 1, ItemCategory.Equipment);
        kiln.Items.SetItemClass(robe, ItemClass.Mage);
        kiln.Boot();
        kiln.Step(2);
        Assert.Equal(ItemClass.Mage, kiln.Run(() => Items.Get(robe)?.Class));
        Assert.Equal(ItemClass.None, kiln.Run(() => Items.Get(cape)?.Class));
        Assert.Null(kiln.Run(() => Items.Get(new ItemId(12345))?.Class));
        Assert.Equal([robe], kiln.Run(() => Items.All.Where(i => i.Class == ItemClass.Mage).Select(i => i.Id).ToArray()));
        Assert.Throws<ArgumentException>(() => kiln.Items.SetItemClass(new ItemId(12345), ItemClass.Mage));
    }

    // what a mod built before the property does with the record: make one, copy it, take it apart, compare
    [Fact]
    public void The_record_works_as_before_and_keeps_the_class_in_a_copy()
    {
        ItemInfo Make() => new(new ItemId(1), "Robe", null, 1, ItemCategory.Equipment, ItemRarity.Common, true, 1, 5, 14, 2, Guid.Empty);
        var made = Make();
        Assert.Equal(ItemClass.None, made.Class);
        Assert.Equal(made, Make());
        var robe = made with { Class = ItemClass.Mage };
        Assert.NotEqual(made, robe);
        Assert.Equal(ItemClass.Mage, (robe with { MaxStack = 3 }).Class);
        var (id, name, _, _, _, _, _, _, _, slot, _, _) = robe;
        Assert.Equal((1u, "Robe", (byte)14), (id.Value, name, slot));
    }

    [Theory]
    [InlineData(0, ItemClass.Warrior)]
    [InlineData(1, ItemClass.Mage)]
    [InlineData(2, ItemClass.Ranger)]
    [InlineData(3, ItemClass.None)]
    [InlineData(7, ItemClass.None)]
    [InlineData(-1, ItemClass.None)]
    public void A_skill_nodes_class_is_not_an_items_number(int node, ItemClass item)
    {
        Assert.Equal(item, ItemClassNames.FromSkillNode(node));
        Assert.NotEqual((ItemClass)(byte)node, ItemClassNames.FromSkillNode(node));  // what a cast would make of it
    }

    [Fact]
    public void Every_class_has_a_name_to_show()
    {
        Assert.Equal(["None", "Warrior", "Mage", "Ranger"], Enum.GetValues<ItemClass>().Select(c => c.DisplayName()));
        Assert.Equal("None", ((ItemClass)99).DisplayName());
    }
}
