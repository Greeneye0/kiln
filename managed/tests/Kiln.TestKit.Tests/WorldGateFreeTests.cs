// SPDX-License-Identifier: MIT
// The fake world's entities live in native memory, and a task thread reads it while it holds the tick thread's world gate
// (World/EcsReadsFake.cs, EntitiesFake.Overwrite). A harness that ends frees that memory after its task workers were given
// 5 s each to stop: a worker still in a read then read freed memory, an access violation that ends the whole test run.
using TkEvents;
using Xunit;

namespace Kiln.TestKit.Tests;

public sealed class WorldGateFreeTests
{
    [Fact]
    public void An_abandoned_step_cannot_hold_disposal_forever_even_with_the_call_watchdog_off()
    {
        using var kiln = new KilnHarness(new KilnHarnessOptions { CallTimeout = Timeout.InfiniteTimeSpan });
        kiln.Step();
        kiln.Entities.Create(new WorldPosition(10, 0, 10));
        var fake = kiln.EntitiesFake!;
        kiln.GiveUp("abandoned with the world gate held");
        Task freeing;
        bool finished;
        lock (kiln.TickThread.WorldGate)
        {
            freeing = Task.Run(fake.Dispose);
            finished = freeing.Wait(TimeSpan.FromSeconds(2));
        }
        Assert.True(freeing.Wait(TimeSpan.FromSeconds(5)));
        Assert.True(finished);
    }

    [Fact]
    public void The_fake_world_frees_its_entities_only_between_task_thread_reads()
    {
        var kiln = new KilnHarness();
        using var _ = kiln;
        kiln.Load<TkEventsMod>(new ModManifest("tk-events"));
        kiln.Step();
        kiln.Entities.Create(new WorldPosition(10, 0, 10));
        var fake = kiln.EntitiesFake!;
        var gate = kiln.TickThread.WorldGate;
        using var reading = new ManualResetEventSlim();
        using var done = new ManualResetEventSlim();
        // a worker in the middle of a read: it holds the world gate
        var reader = new Thread(() =>
        {
            lock (gate)
            {
                reading.Set();
                done.Wait(TimeSpan.FromSeconds(30));
            }
        }) { IsBackground = true };
        reader.Start();
        Assert.True(reading.Wait(TimeSpan.FromSeconds(10)));
        var freeing = Task.Run(fake.Dispose);
        var freedDuringTheRead = freeing.Wait(TimeSpan.FromMilliseconds(300));
        done.Set();
        reader.Join();
        Assert.True(freeing.Wait(TimeSpan.FromSeconds(10)), "the fake world was never freed after the read");
        Assert.False(freedDuringTheRead, "the fake world's entities were freed while a task thread held the world gate to read them");
    }
}
