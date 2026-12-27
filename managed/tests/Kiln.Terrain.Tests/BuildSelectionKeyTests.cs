// SPDX-License-Identifier: MIT
// /build's selection is kept per player: by the player's entity id it was the next player's too, who got that id (a new
// login, or the next world), and /build capture saved a box they never set.
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace TerrainTests;

[Collection(nameof(BuildGuardTests))]
public sealed class BuildSelectionKeyTests
{
    [Fact]
    public void A_new_world_with_the_same_player_serial_starts_without_a_selection()
    {
        BuildCommands.SerialOverride = _ => 7;
        try
        {
            string FirstKey()
            {
                using var kit = new KilnHarness();
                kit.Step(2);
                return BuildCommands.SelectionKey(true, new EntityId(5), "");
            }
            Assert.NotEqual(FirstKey(), FirstKey());
        }
        finally { BuildCommands.SerialOverride = null; }
    }

    [Fact]
    public void A_selection_is_not_the_next_players_with_the_same_entity()
    {
        var player = new EntityId(5);
        ulong serial = 1;
        BuildCommands.SerialOverride = _ => serial;
        try
        {
            var first = BuildCommands.SelectionKey(true, player, "");
            Assert.Equal(first, BuildCommands.SelectionKey(true, player, ""));  // the same player: the same selection
            serial = 2;                                                          // another login under the id
            Assert.NotEqual(first, BuildCommands.SelectionKey(true, player, ""));
            Assert.Equal("console", BuildCommands.SelectionKey(false, EntityId.None, "console"));
        }
        finally
        {
            BuildCommands.SerialOverride = null;
        }
    }
}
