// SPDX-License-Identifier: MIT
using Xunit;

namespace Kiln.Contract.Tests;

public sealed class VillagerWalkHostedTests : ContractTest
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_first_idle_tick_retires_pending_work_without_a_destroy_event(bool altar)
    {
        var phase = Lifecycle.Phase;
        try
        {
            Lifecycle.Phase = ServerPhase.Running;
            var home = new WorldPosition(0, 0, 0);
            var cancels = 0;
            var walks = new VillagerWalks
            {
                HooksWorldStop = true, ServerLive = () => Lifecycle.Phase == ServerPhase.Running,
                Can = _ => true, PositionOf = _ => home, NpcOf = _ => 42, IncarnationOf = _ => 1,
                StateOf = _ => VillagerState.Idle, FightOf = _ => null, TeleportsOf = _ => null,
                CanPause = (_, _) => true, Hold = _ => { }, HeldForWalk = _ => true, Unhold = _ => { },
                HomeOf = _ => home, LeashOf = _ => 51, CancelPath = _ => cancels++,
                RequestPath = (_, _, _) => (5, new TaskCompletionSource<QueryPathResult>().Task),
            };
            var replies = RespawnChoiceReplies.Start();
            var pending = replies.Track(Lifecycle.ServerSession, new TaskCompletionSource<RespawnChoiceWrite>().Task,
                _ => throw new InvalidOperationException("a closed world cannot be read back"));
            var walk = walks.Start(new Villager(new EntityId(41), 42), new WorldPosition(5, 0, 0), 1);
            Assert.Equal(VillagerWalkState.PathPending, walk.State);
            Backend.ServerWorldThread = false;
            Step();
            Assert.False(walk.Completion.IsCompleted);
            Assert.False(pending.IsCompleted);
            Lifecycle.Phase = ServerPhase.Idle;
            Step();
            if (altar)
            {
                Assert.True(pending.IsCompletedSuccessfully);
                Assert.True((await pending).Uncertain);
            }
            else Assert.Equal(VillagerWalkState.Interrupted, walk.State);
            Assert.Equal(0, cancels);
        }
        finally { Lifecycle.Phase = phase; }
    }
}
