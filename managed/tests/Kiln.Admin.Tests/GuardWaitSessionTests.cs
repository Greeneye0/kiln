// SPDX-License-Identifier: MIT
// Progression and knowledge changes wait up to 3 s for the player's game to latch its Steam guard. Done to the player's
// entity after that wait, they went to whoever had the slot by then: an admin's XP, skill points or knowledge for a player
// who left landed on the next one. The change happens only for the same session (handle and join step).
using Kiln;
using Xunit;

namespace Kiln.Admin.Tests;

public sealed class GuardWaitSessionTests
{
    private static Player In(uint handle, ulong joined) =>
        new() { Entity = new EntityId(3), Name = "p", Handle = handle, JoinedStep = joined, State = PlayerState.InGame };

    [Fact]
    public void Only_the_same_session_of_the_slot_counts_after_the_wait()
    {
        var alice = In(7, 1000);
        Assert.True(Ops.SameSession(alice, In(7, 1000)));
        Assert.False(Ops.SameSession(alice, In(8, 5000)));    // Bob has slot 3 now
        Assert.False(Ops.SameSession(alice, In(7, 5000)));    // Alice again, but rejoined: another session
        Assert.False(Ops.SameSession(alice, alice with { Entity = new EntityId(4) }));
        Assert.False(Ops.SameSession(alice with { SteamId = 1 }, alice with { SteamId = 2 }));
        Assert.False(Ops.SameSession(alice, null));            // gone
        Assert.False(Ops.SameSession(alice, alice with { State = PlayerState.Joining }));
    }
}
