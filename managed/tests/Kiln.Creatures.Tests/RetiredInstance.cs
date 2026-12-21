// SPDX-License-Identifier: MIT
// The shapes of late calls R6 (DECISIONS 12-21 "the retired instance keeps its 33.23 throw everywhere"; "Late calls R6: the
// retired instance keeps 33.23's checks and throws, then does nothing") for Kiln.Creatures' tests: a call with a given mod on
// the thread (the retired instance on the tick, T, or on a worker, Tw; a live mod off the tick; a boot author after OnBoot) and
// its answer as text, so a test compares exact answers. LateCalls (Kiln.TestKit/Shared) checks that nothing changed.
using System.Runtime.ExceptionServices;
using Kiln;
using Xunit;

namespace Kiln.CreaturesTests;

internal static class RetiredInstance
{
    /// <summary>The call's answer, or "{exception type}: {message}" when it threw.</summary>
    internal static string Try(Func<string> call)
    {
        try { return call(); }
        catch (Exception e) { return $"{e.GetType().Name}: {e.Message}"; }
    }

    /// <summary>"done", or "{exception type}: {message}" when it threw.</summary>
    internal static string Try(Action call) => Try(() => { call(); return "done"; });

    /// <summary>The call with <paramref name="mod"/> on this thread and its flow (null: none).</summary>
    internal static T Under<T>(ModContext? mod, Func<T> call)
    {
        var outer = ModContext.CurrentMod;
        var previous = ModAttribution.Enter(mod);
        ModContext.CurrentMod = mod;
        try { return call(); }
        finally
        {
            ModContext.CurrentMod = outer;
            ModAttribution.Restore(previous);
        }
    }

    /// <summary><see cref="Under{T}"/> for a call without an answer.</summary>
    internal static void Under(ModContext? mod, Action call) => Under(mod, () => { call(); return 0; });

    /// <summary>The call on a thread of its own with <paramref name="mod"/> on it and its flow; rethrows what it threw.</summary>
    internal static T OnWorker<T>(ModContext? mod, Func<T> call)
    {
        T answer = default!;
        Exception? error = null;
        var worker = new Thread(() =>
        {
            try { answer = Under(mod, call); }
            catch (Exception e) { error = e; }
        }) { IsBackground = true, Name = "kiln retired-instance test" };
        worker.Start();
        Assert.True(worker.Join(TimeSpan.FromSeconds(30)), "the worker did not return");
        if (error is not null) ExceptionDispatchInfo.Throw(error);
        return answer;
    }

    /// <summary><see cref="OnWorker{T}"/> for a call without an answer.</summary>
    internal static void OnWorker(ModContext? mod, Action call) => OnWorker(mod, () => { call(); return 0; });

    /// <summary>The tick refusal of <c>Services.RequireTickThread</c> off the tick, after boot.</summary>
    internal static string TickRefusal(string api) => $"{api} must be called on the tick thread (use Scheduler.Post)";
}
