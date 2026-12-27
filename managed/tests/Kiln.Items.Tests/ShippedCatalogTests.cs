// SPDX-License-Identifier: MIT
// The item catalog Kiln ships (Kiln.Items' embedded Data/items.tsv, made by Data/gen_items_tsv.py from a client's own item
// data): the English names a dedicated server shows (its game data has no texts) and the item ids a game without a world's
// item list knows. It must know the newest game build's items (since 0.2.0-dev.32.7: Enshrouded Patch #2, game data
// 1314962) and keep the rows of items an older build still has.
using Xunit;

namespace Kiln;

public sealed class ShippedCatalogTests
{
    [Theory]
    [InlineData(3435927287u, "Animal_Pet_Piglet_01_CozyWinterDLC", "Pipsqueak")]                 // Winter Hearth's pet
    [InlineData(1434284689u, "Weapon_TX_2H_Bow_Fishing", "Ambergris Bow")]                      // the fishing weapon set
    [InlineData(2632583590u, "Ring_TX_Fishing", "Rosy Pearl Ring")]
    [InlineData(2203741158u, "Weapon_T2-TX_2H_Mace_Enemy_Scavenger_Heavy_DeepForest", "Scatterbomb Bat")]  // a mini-boss's drop
    [InlineData(1953112972u, "Prop_DLCDelivery_CozyWinter26_Complete_Container", "Winter Hearth Pack Items")]
    [InlineData(1140666474u, "Material_T2_Piglet_Feeding_CozyWinter_DLC", "Piglet Food")]
    public void Knows_the_items_of_Patch_2(uint id, string debug, string name)
    {
        Assert.Contains((id, debug), ItemCatalog.ShippedDebugNames());
        Assert.Equal(name, ItemCatalog.ShippedName(id));
    }

    [Fact]
    public void Keeps_items_an_older_build_still_has()
    {
        // removed by Patch #2; servers still on 26430253 or older saves may still hold them, marked "older" in items.tsv
        Assert.Contains((528166824u, "Food_T3_CritterBug_Bait"), ItemCatalog.ShippedDebugNames());
        Assert.Equal("Critter Bait", ItemCatalog.ShippedName(528166824));
        Assert.Contains((1843136640u, "Consumable_Potion_Flask_Fog_Survival_Flask_T5"), ItemCatalog.ShippedDebugNames());
        Assert.Equal("Greater Shroud Survival Flask", ItemCatalog.ShippedName(1843136640));

        var marked = new Dictionary<uint, bool>();
        using var s = typeof(Items).Assembly.GetManifestResourceStream("Kiln.Items.items.tsv");
        Assert.NotNull(s);
        using var r = new StreamReader(s);
        while (r.ReadLine() is { } line)
        {
            if (line.Length == 0 || line[0] == '#') continue;
            var f = line.Split('\t');
            Assert.True(f.Length is 4 or 5, line);
            if (f.Length == 5) Assert.Equal("older", f[4]);
            marked[uint.Parse(f[0], System.Globalization.CultureInfo.InvariantCulture)] = f.Length == 5;
        }
        Assert.True(marked[528166824u]);
        Assert.True(marked[1843136640u]);
        Assert.False(marked[1782997504u]);  // T1 Shroud Survival Flask: in the current game build
        Assert.False(marked[209497692u]);   // T3 Greater Shroud Survival Flask: in the current game build
    }

    // gen_items_tsv.py writes the debug name where the game has no text (the character looks and some 115 others): no name,
    // so a DisplayName goes on to the name made from the debug name instead of showing VC_Beard01_full (Jace, 12-01)
    [Fact]
    public void A_debug_name_in_the_name_column_is_no_name()
    {
        Assert.Contains((3039438419u, "VC_Beard01_full"), ItemCatalog.ShippedDebugNames());
        Assert.Null(ItemCatalog.ShippedName(3039438419));
        var placeholders = 0;
        foreach (var (id, debug) in ItemCatalog.ShippedDebugNames())
        {
            var name = ItemCatalog.ShippedName(id);
            Assert.NotEqual(debug, name);
            if (name is null) placeholders++;
        }
        Assert.InRange(placeholders, 100, 400);
        Assert.Equal("Beard: Full", ItemNames.Of(3039438419, ItemCatalog.ShippedName(3039438419), "VC_Beard01_full").Name);
        // still an item of the list (a setting's item number, SettingItems.LookupItem)
        Assert.True(ItemCatalog.Ships(3039438419));
        Assert.False(ItemCatalog.Ships(1));
    }

    // every entry without a name of its own (the character looks and the 115 others: test and retired items, build-tool
    // presets, abilities) gets a readable derived name: never its debug name, never empty, no underscores, the same each time
    [Fact]
    public void An_entry_without_a_name_gets_a_readable_derived_one()
    {
        foreach (var (id, debug) in ItemCatalog.ShippedDebugNames())
        {
            if (ItemCatalog.ShippedName(id) is not null) continue;
            var (name, source) = ItemNames.Of(id, null, debug);
            Assert.Equal(DisplayNameSource.Derived, source);
            Assert.False(string.IsNullOrWhiteSpace(name), debug);
            Assert.NotEqual(debug, name);
            Assert.DoesNotContain('_', name);
            Assert.Equal(name, ItemNames.Of(id, null, debug).Name);
        }
        Assert.Equal("Climbing Claws", ItemNames.Of(1549647644, null, "Tool_ClimbingClaws").Name);
    }

    [Fact]
    public void Names_are_the_newest_texts()
    {
        Assert.Equal("Projectile Launcher", ItemCatalog.ShippedName(2799025465));   // Prop_Logic_Trap_Lightning, "Lightning Trap" before Patch #2
        Assert.Equal("Wood Logs", ItemCatalog.ShippedName(722268629));
    }
}
