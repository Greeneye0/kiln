// SPDX-License-Identifier: MIT
// A "while in a state" block remembers, per player, whether its status is on: kept by the player's slot entity, the next
// player in the slot inherited it. Joining in the state, they never got the status (it was "on" already); joining with a
// status their save kept from a state they had left, it was never taken. The memory is the player's session's now.
using Xunit;

namespace Kiln.BlockTests;

public sealed class PlayerTriggerHeldTests
{
    private static readonly Guid Give = Guid.NewGuid();

    [Fact]
    public void The_next_player_in_a_slot_is_given_or_taken_the_status_on_their_own()
    {
        var held = new Dictionary<(uint, Guid), (bool On, ulong Joined)>();
        Assert.True(PlayerTriggers.Changes(held, 3, Give, joined: 100, on: true));   // Alice enters: given
        Assert.False(PlayerTriggers.Changes(held, 3, Give, joined: 100, on: true));  // still in it: nothing
        Assert.True(PlayerTriggers.Changes(held, 3, Give, joined: 900, on: true));   // Bob, slot 3, in the state: given too
        Assert.True(PlayerTriggers.Changes(held, 3, Give, joined: 900, on: false));  // Bob leaves the state: taken
        Assert.True(PlayerTriggers.Changes(held, 3, Give, joined: 1500, on: false)); // Carol joins with it in her save: taken
    }

    [Fact]
    public void Players_gone_from_the_roster_are_forgotten()
    {
        var held = new Dictionary<(uint, Guid), (bool On, ulong Joined)> { [(3, Give)] = (true, 100), [(4, Give)] = (true, 200) };
        PlayerTriggers.Prune(held, [4u]);
        Assert.Equal([(4u, Give)], held.Keys);
    }
}
