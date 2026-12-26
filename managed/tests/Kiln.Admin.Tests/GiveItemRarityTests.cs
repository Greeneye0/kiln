// SPDX-License-Identifier: MIT
using Kiln.Admin;
using Kiln;
using Xunit;

namespace Kiln.Admin.Tests;

/// <summary>give_item's rarity (Ops.ParseRarity).</summary>
public sealed class GiveItemRarityTests
{
    /// <summary>A number no rarity has ("7"), or a list ("Rare,Epic", which Enum.TryParse combines into another rarity),
    /// is refused by give_item with the rarities it takes: it was handed to the game's item code, which refused the number
    /// with a message that named no rarity, and gave the combined one.</summary>
    [Theory]
    [InlineData("7")]
    [InlineData("255")]
    [InlineData("Rare,Epic")]
    [InlineData("Common, Legendary")]
    public void A_rarity_that_is_none_of_the_five_is_refused(string text)
    {
        var e = Assert.Throws<AdminError>(() => Ops.ParseRarity(text));
        Assert.Contains("Legendary", e.Message);
    }

    [Theory]
    [InlineData("rare", ItemRarity.Rare)]
    [InlineData("LEGENDARY", ItemRarity.Legendary)]
    [InlineData("Common", ItemRarity.Common)]
    public void A_rarity_name_in_any_case_is_taken(string text, ItemRarity want) => Assert.Equal(want, Ops.ParseRarity(text));
}
