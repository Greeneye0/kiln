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
    public void A_rebuilt_while_block_applies_the_status_again()
    {
        var who = new Player { Entity = new EntityId(3), Handle = 1, JoinedStep = 100, State = PlayerState.InGame };
        const string mod = "reload-held";
        try
        {
            PlayerTriggers.AddWhile(mod, default, Give, Guid.NewGuid());
            Assert.True(PlayerTriggers.Changes(who, Give, true));
            Assert.False(PlayerTriggers.Changes(who, Give, true));
            PlayerTriggers.Forget(mod);
            PlayerTriggers.AddWhile(mod, default, Give, Guid.NewGuid());
            Assert.True(PlayerTriggers.Changes(who, Give, true));
        }
        finally { PlayerTriggers.Forget(mod); }
    }

    [Fact]
    public void A_trigger_cooldown_does_not_follow_a_slot_or_a_previous_world()
    {
        using var phase = new ServerPhaseScope();
        var times = new Dictionary<uint, (long, PlayerTriggers.Session)>();
        var a = new Player { Entity = new EntityId(3), Handle = 1, JoinedStep = 100, State = PlayerState.InGame };
        var b = a with { Handle = 2, JoinedStep = 120 };
        var duration = TimeSpan.FromMinutes(1);
        Assert.True(PlayerTriggers.Cooled(times, duration, a, 1));
        Assert.False(PlayerTriggers.Cooled(times, duration, a, 2));
        Assert.True(PlayerTriggers.Cooled(times, duration, b, 3));
        Lifecycle.Phase = ServerPhase.Booting;
        Assert.True(PlayerTriggers.Cooled(times, duration, b, 4));
        Assert.Single(times);
    }

    [Fact]
    public void The_next_player_in_a_slot_is_given_or_taken_the_status_on_their_own()
    {
        using var phase = new ServerPhaseScope();
        var held = new Dictionary<(uint, Guid), (bool, PlayerTriggers.Session)>();
        Assert.True(PlayerTriggers.Changes(held, 3, Give, joined: 100, on: true));   // Alice enters: given
        Assert.False(PlayerTriggers.Changes(held, 3, Give, joined: 100, on: true));  // still in it: nothing
        Assert.True(PlayerTriggers.Changes(held, 3, Give, joined: 900, on: true));   // Bob, slot 3, in the state: given too
        Assert.True(PlayerTriggers.Changes(held, 3, Give, joined: 900, on: false));  // Bob leaves the state: taken
        Assert.True(PlayerTriggers.Changes(held, 3, Give, joined: 1500, on: false)); // Carol joins with it in her save: taken
        Lifecycle.Phase = ServerPhase.Booting;
        Assert.True(PlayerTriggers.Changes(held, 3, Give, joined: 1500, on: false));
    }

    [Fact]
    public void Players_gone_from_the_roster_are_forgotten()
    {
        var held = new Dictionary<(uint, Guid), (bool, PlayerTriggers.Session)> { [(3, Give)] = (true, default), [(4, Give)] = (true, default) };
        PlayerTriggers.Prune(held, [4u]);
        Assert.Equal([(4u, Give)], held.Keys);
    }
}
