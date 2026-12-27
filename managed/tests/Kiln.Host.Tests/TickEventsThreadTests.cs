// SPDX-License-Identifier: MIT
using Kiln;
using Xunit;

namespace Kiln.Host.Tests;

/// <summary>Context.Tick's Pre and Post subscriptions from several threads at once.</summary>
public sealed class TickEventsThreadTests
{
    [Fact]
    public void A_change_inside_a_handler_takes_effect_on_the_next_dispatch_in_subscription_order()
    {
        var tick = new TickEvents();
        var calls = new List<int>();
        void First(in TickInfo t)
        {
            calls.Add(1);
            tick.Pre -= First;
            tick.Pre += (in TickInfo _) => calls.Add(3);
        }
        tick.Pre += First;
        tick.Pre += (in TickInfo _) => calls.Add(2);
        tick.RaisePre(default);
        tick.RaisePre(default);
        Assert.Equal([1, 2, 2, 3], calls);
    }

    [Fact]
    public void Concurrent_game_log_subscriptions_are_kept()
    {
        var log = new GameLogEvents();
        const int threads = 6;
        using var start = new Barrier(threads);
        var calls = 0;
        var all = Enumerable.Range(0, threads).Select(_ => new Thread(() =>
        {
            Action<LogLevel, string> listen = (level, text) => calls++;
            for (var i = 0; i < 100; i++)
            {
                start.SignalAndWait();
                log.Line += listen;
            }
        })).ToArray();
        foreach (var thread in all) thread.Start();
        foreach (var thread in all) thread.Join();
        log.Raise(LogLevel.Info, "test");
        Assert.Equal(threads * 100, calls);
    }

    /// <summary>Handlers added on several threads at once (a mod's continuation on the thread pool while another one
    /// subscribes on the tick thread) are all kept: the accessors combined the list without a compare-and-swap, so two at
    /// once could lose one, which then never ran.</summary>
    [Fact]
    public void Tick_handlers_added_and_removed_on_several_threads_at_once_are_all_kept()
    {
        var tick = new TickEvents();
        const int threads = 8;
        var calls = 0;
        using var start = new Barrier(threads);
        var all = Enumerable.Range(0, threads).Select(_ => new Thread(() =>
        {
            TickHandler kept = (in TickInfo t) => Interlocked.Increment(ref calls);
            TickHandler churn = (in TickInfo t) => Interlocked.Add(ref calls, 1000);
            start.SignalAndWait();
            tick.Pre += kept;
            tick.Post += kept;
            for (var i = 0; i < 20000; i++)
            {
                tick.Pre += churn;
                tick.Pre -= churn;
                tick.Post += churn;
                tick.Post -= churn;
            }
        })).ToList();
        all.ForEach(t => t.Start());
        all.ForEach(t => t.Join());
        tick.RaisePre(default);
        tick.RaisePost(default);
        Assert.Equal(2 * threads, calls);
    }
}
