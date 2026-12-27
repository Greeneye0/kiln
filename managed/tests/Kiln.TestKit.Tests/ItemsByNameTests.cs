// SPDX-License-Identifier: MIT
// A certain piece on the kit, by name or id, on a dedicated server, a host and a joined client: what SeenGear and PlayerItem answer.
using Xunit;

namespace Kiln.TestKit.Tests;

public sealed class ItemsByNameMod : Mod;

public sealed class ItemsByNameTests
{
    private static KilnHarness On(HarnessSide side) => new(new KilnHarnessOptions { Side = side });

    private static SeenGear Seen(ItemId item) =>
        new(VisualSlot.Head, SeenGearState.OnBody, item, new EntityId(1), new EntityId(1), Slot.Head);

    [Theory]
    [InlineData(HarnessSide.DedicatedServer)]
    [InlineData(HarnessSide.HostingClient)]
    [InlineData(HarnessSide.JoinedClient)]
    public void A_piece_is_known_by_name_and_id_on_every_side(HarnessSide side)
    {
        using var kiln = On(side);
        var cap = kiln.Items.AddItem("Armor_Test_Cap", 1, ItemCategory.Equipment, gear: true);
        var crown = kiln.Items.AddItem("names-mod.frost_crown", 1, ItemCategory.Equipment, gear: true);
        kiln.Items.SetItemClass(cap, ItemClass.Ranger);
        kiln.Load<ItemsByNameMod>(new ModManifest("names-mod"));
        kiln.Boot();
        kiln.Step(2);
        kiln.Run(() =>
        {
            Assert.Equal(side != HarnessSide.JoinedClient, Items.All.Count > 0);
            foreach (var name in new[] { "Armor_Test_Cap", "armor_test_cap", cap.ToString(), cap.Value.ToString() })
            {
                Assert.True(Seen(cap).Is(name), name);
                Assert.True(new PlayerItem(cap.Value).Is(name), name);
                Assert.False(Seen(crown).Is(name), name);
            }
            foreach (var name in new[] { "names-mod:frost_crown", "frost_crown", "names-mod.frost_crown" })
                Assert.True(Seen(crown).Is(name), name);
            Assert.Equal("Armor_Test_Cap", Seen(cap).Name);
            Assert.False(string.IsNullOrEmpty(Seen(cap).DisplayName));
            Assert.Contains("Armor_Test_Cap", Seen(cap).ToString());
            Assert.Equal(ItemClass.Ranger, Items.ClassOf(cap));
            Assert.Equal(ItemClass.None, Items.ClassOf(crown));
            Assert.Null(Items.ClassOf(new ItemId(7)));
            Assert.Equal(side == HarnessSide.JoinedClient, Items.Get(cap) is null);
            return 0;
        });
    }

    [Fact]
    public void Nothing_seen_is_nothing_and_has_a_name()
    {
        using var kiln = On(HarnessSide.JoinedClient);
        var cap = kiln.Items.AddItem("Armor_Test_Cap", 1, ItemCategory.Equipment, gear: true);
        kiln.Boot();
        kiln.Step(2);
        kiln.Run(() =>
        {
            var empty = new SeenGear(VisualSlot.Head, SeenGearState.Empty, default, default, default, Slot.Root);
            Assert.Equal(("Nothing", "", false), (empty.DisplayName, empty.Name, empty.Is("Armor_Test_Cap")));
            var unknown = empty with { State = SeenGearState.Unknown, Item = cap };
            Assert.Equal(("Nothing", "", false), (unknown.DisplayName, unknown.Name, unknown.Is("Armor_Test_Cap")));
            var wing = new SeenGear(VisualSlot.Glider, SeenGearState.OwnEntity, default, new EntityId(5), new EntityId(5), Slot.Root);
            Assert.Equal(("Unnamed", "", false), (wing.DisplayName, wing.Name, wing.Is("Armor_Test_Cap")));
            Assert.False(string.IsNullOrEmpty(Seen(new ItemId(7)).DisplayName));  // an item nobody knows
            return 0;
        });
    }

    [Theory]
    [InlineData(HarnessSide.DedicatedServer)]
    [InlineData(HarnessSide.JoinedClient)]
    public void A_name_no_item_has_is_one_warning(HarnessSide side)
    {
        var typo = "Armor_Test_Cpa_" + side;  // a name is warned about once per process
        using var kiln = On(side);
        var cap = kiln.Items.AddItem("Armor_Test_Cap", 1, ItemCategory.Equipment, gear: true);
        kiln.Boot();
        kiln.Step(2);
        kiln.Run(() =>
        {
            for (var i = 0; i < 5; i++) Assert.False(cap.Is(typo));
            Assert.Empty(Items.IdsOf("Armor_Other_Typo"));  // the caller sees that there is none: no warning
            return 0;
        });
        kiln.Items.AddItem("Armor_Test_Hat", 1, ItemCategory.Equipment, gear: true);  // the list changes: asked again, not said again
        kiln.Run(() => cap.Is(typo));
        Assert.Single(kiln.Logs, l => l.Level == LogLevel.Warn && l.Text.Contains($"\"{typo}\"", StringComparison.Ordinal));
        Assert.DoesNotContain(kiln.Logs, l => l.Text.Contains("Armor_Other_Typo", StringComparison.Ordinal));
    }

    [Fact]
    public void The_cosmetic_piece_is_seen_and_the_armour_is_worn()
    {
        using var kiln = new KilnHarness();
        var cap = kiln.Items.AddItem("Armor_Test_Cap", 1, ItemCategory.Equipment, gear: true);
        var hat = kiln.Items.AddItem("Vanity_Test_Hat", 1, ItemCategory.Equipment, gear: true);
        kiln.Boot();
        var player = kiln.Players.Join("Ada");
        kiln.Visuals.Wear(player.Entity, VisualSlot.Head, hat);
        kiln.Step(8);
        kiln.Run(() =>
        {
            var seen = Visuals.Seen(player.Entity, VisualSlot.Head);
            Assert.True(seen.Is("Vanity_Test_Hat"));
            Assert.False(seen.Is("Armor_Test_Cap"));
            Assert.True(new PlayerItem(cap.Value).Is("Armor_Test_Cap"));
            return 0;
        });
    }
}
