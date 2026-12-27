// SPDX-License-Identifier: MIT
using Kiln.TestKit;
using Xunit;

namespace Kiln.Admin.Tests;

public sealed class GuardChangeTests
{
    public sealed class Owner : Mod { }

    [Fact]
    public void A_waiting_change_never_reaches_the_next_player_in_the_slot() =>
        GodReleaseTests.RunIsolated(nameof(Reuse), typeof(GuardChangeTests));

    public static void Reuse()
    {
        using var k = new KilnHarness();
        var mod = k.Load<Owner>(new ModManifest("guard-test"));
        var first = k.Players.Join("first");
        k.Step(2);
        Ops.TickScheduler = mod.Context.Scheduler;
        var original = k.Run(() => Players.Find(first.Entity)!);
        var pending = new TaskCompletionSource<GuardOutcome>();
        ulong changed = 0;
        async Task Change(Player requested)
        {
            await pending.Task;
            await Ops.TickThread();
            Ops.StillThere(requested);
            changed = Players.Find(requested.Entity)!.SteamId;
        }
        var task = k.As(mod, () => Change(original));
        first.Leave();
        k.Step();
        var next = k.Players.Join("next");
        k.Step(2);
        Assert.Equal(first.Entity, next.Entity);
        k.Run(() =>
        {
            Assert.Throws<CommandException>(() => Ops.StillThere(original, command: true));
            Assert.Throws<AdminError>(() => Ops.StillThere(original));
            Assert.False(Ops.SameTarget(first.Entity, original));
            Assert.True(Ops.SameTarget(EntityId.None, null));
            Assert.False(Ops.SameTarget(first.Entity, null));
            Assert.True(Ops.SameTarget(next.Entity, Players.Find(next.Entity)));
            pending.SetResult(GuardOutcome.UnprotectedVanilla);
        });
        k.StepUntil(() => task.IsCompleted, 30);
        Assert.Equal(0UL, changed);
        Assert.IsType<AdminError>(task.Exception?.GetBaseException());
    }
}
