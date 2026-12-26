// SPDX-License-Identifier: MIT
using System.Runtime.CompilerServices;
using System.Text.Json;
using Xunit;

namespace Kiln.Rules.Tests;

// The creative menu's Items page (Jace 12-01, 0.2.0-dev.32.8: rows named VC_Beard01_full, the window clipped): what an item
// is called, which items each category chip lists, and that every word the rebuilt window asks for is there. The layout
// itself is drawn by the UI preview's creative scenes (tools/ui-preview, CreativeScenes.cs).
public sealed class CreativeMenuItemsTests
{
    private static CreativeItem Item(uint id, string name, string label, ItemCategory category, bool gear = false) =>
        new(id, name, label, category, ItemRarity.Common, gear, 1, 1, gear ? 1 : 50);

    // ---- names ----

    [Fact]
    public void AnItemWithoutATextIsNeverShownByItsDebugName()
    {
        // a 0.2.0-dev.32.8 server sends the debug name as the label (its catalog row named the item by it)
        var beard = Item(3039438419, "VC_Beard01_full", "VC_Beard01_full", ItemCategory.Customization);
        Assert.Equal("Beard: Full", CreativeMenu.ItemName(beard, null));
        Assert.Equal("Beard: Full", CreativeMenu.ItemName(beard, "VC_Beard01_full"));  // nor the game's own copy of it
        var curtain = Item(2, "VC_Beard02_chincurtain", "VC_Beard02_chincurtain", ItemCategory.Customization);
        Assert.Equal("Beard: Chin Curtain", CreativeMenu.ItemName(curtain, null));
    }

    [Fact]
    public void ThePlayersOwnNameComesFirstThenTheServersThenOneMadeFromTheDebugName()
    {
        var logs = Item(722268629, "Material_T1_Wood_Logs", "Wood Logs", ItemCategory.Materials);
        Assert.Equal("Holzstämme", CreativeMenu.ItemName(logs, "Holzstämme"));  // the game's text in the player's language
        Assert.Equal("Wood Logs", CreativeMenu.ItemName(logs, null));
        Assert.Equal("Wood Logs", CreativeMenu.ItemName(logs, ""));
        var unnamed = Item(5, "Material_T2_Ore_Copper", "Material_T2_Ore_Copper", ItemCategory.Materials);
        Assert.Equal("Copper Ore (T2)", CreativeMenu.ItemName(unnamed, null));
        var nothing = Item(0x1a2b3c4d, "", "", ItemCategory.Materials);
        Assert.Equal("Item 1a2b3c4d", CreativeMenu.ItemName(nothing, null));
    }

    // ---- the category chips ----

    [Fact]
    public void AllListsEverythingButCharacterLooksWhichHaveAChipOfTheirOwn()
    {
        var sword = Item(1, "Weapon_T3_1H_Sword_01", "Stonewrought Sword", ItemCategory.Weapons, gear: true);
        var beard = Item(2, "VC_Beard01_full", "VC_Beard01_full", ItemCategory.Customization);
        var logs = Item(3, "Material_T1_Wood_Logs", "Wood Logs", ItemCategory.Materials);
        Assert.True(CreativeMenu.ChipShows(0, sword));
        Assert.True(CreativeMenu.ChipShows(0, logs));
        Assert.False(CreativeMenu.ChipShows(0, beard));
        var looks = CreativeMenu.ChipOf(ItemCategory.Customization);
        Assert.Equal(CreativeMenu.ChipKeys.Count - 1, looks);  // the last chip
        Assert.True(CreativeMenu.ChipShows(looks, beard));
        Assert.False(CreativeMenu.ChipShows(looks, logs));
    }

    [Fact]
    public void WithoutEquipmentLeavesOutGearButKeepsToolsAndSupplies()
    {
        const int noEquipment = 1;
        Assert.False(CreativeMenu.ChipShows(noEquipment, Item(1, "w", "Sword", ItemCategory.Weapons, gear: true)));
        Assert.False(CreativeMenu.ChipShows(noEquipment, Item(2, "a", "Shirt", ItemCategory.Equipment, gear: true)));
        Assert.False(CreativeMenu.ChipShows(noEquipment, Item(3, "g", "Gem", ItemCategory.WeaponGem)));
        Assert.False(CreativeMenu.ChipShows(noEquipment, Item(4, "VC_Hair04_bald", "VC_Hair04_bald", ItemCategory.Customization)));
        Assert.True(CreativeMenu.ChipShows(noEquipment, Item(5, "t", "Pickaxe", ItemCategory.Tools, gear: true)));
        Assert.True(CreativeMenu.ChipShows(noEquipment, Item(6, "m", "Wood Logs", ItemCategory.Materials)));
        Assert.True(CreativeMenu.ChipShows(noEquipment, Item(7, "b", "Arrows", ItemCategory.Ammunition)));
    }

    [Fact]
    public void EveryCategoryHasItsChipAndEachChipListsOnlyItsCategory()
    {
        foreach (var c in Enum.GetValues<ItemCategory>())
        {
            var chip = CreativeMenu.ChipOf(c);
            Assert.True(chip >= 2, c.ToString());
            Assert.True(CreativeMenu.ChipShows(chip, Item(1, "x", "X", c)));
            var other = c == ItemCategory.Materials ? ItemCategory.Weapons : ItemCategory.Materials;
            Assert.False(CreativeMenu.ChipShows(chip, Item(2, "y", "Y", other)));
        }
    }

    // ---- taking ----

    // a double click on Take (or on a backpack slot) is one take; a second click a moment later is another
    [Fact]
    public void ADoubleClickTakesOnce()
    {
        Assert.True(CreativeMenu.GiveDue(10_000, long.MinValue / 2));  // the first take
        Assert.False(CreativeMenu.GiveDue(10_000 + 120, 10_000));       // a double click's second click
        Assert.False(CreativeMenu.GiveDue(10_000 + CreativeMenu.GiveGapMs - 1, 10_000));
        Assert.True(CreativeMenu.GiveDue(10_000 + CreativeMenu.GiveGapMs, 10_000));
    }

    // ---- words ----

    // Kiln's English texts (runtime/locales/en.json), flattened to their keys
    private static Dictionary<string, string> English([CallerFilePath] string source = "")
    {
        var d = Path.GetDirectoryName(source);
        while (d is not null && !File.Exists(Path.Combine(d, "VERSION"))) d = Path.GetDirectoryName(d);
        var table = new Dictionary<string, string>(StringComparer.Ordinal);
        using var doc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(d!, "runtime", "locales", "en.json")));
        void Walk(string prefix, JsonElement e)
        {
            foreach (var p in e.EnumerateObject())
            {
                var key = prefix.Length == 0 ? p.Name : prefix + "." + p.Name;
                if (p.Value.ValueKind == JsonValueKind.Object) Walk(key, p.Value);
                else table[key] = p.Value.GetString()!;
            }
        }
        Walk("", doc.RootElement);
        return table;
    }

    [Fact]
    public void EveryWordTheWindowAsksForIsThere()
    {
        string[] keys =
        [
            .. CreativeMenu.ChipKeys, "creative.items.found_only", "creative.items.empty_hint", "creative.items.clear",
            "creative.items.looks_note", "creative.items.skill_point_note", "creative.items.journey_tip", "creative.items.search", "creative.items.of", "creative.items.pick",
            "creative.items.previous", "creative.items.next", "creative.item.take", "creative.item.place", "creative.backpack.put_back",
            "shell.hints.sections", "shell.hints.move", "shell.hints.choose", "shell.hints.back", "shell.hints.search",
        ];
        var en = English();
        foreach (var key in keys) Assert.True(en.ContainsKey(key), key);
        Assert.Equal("Character looks", en["creative.category.customization"]);
        Assert.Equal("Without equipment", en[CreativeMenu.ChipKeys[1]]);
        Assert.Equal("Character looks", CreativeMenu.CategoryName(ItemCategory.Customization));
    }
}
