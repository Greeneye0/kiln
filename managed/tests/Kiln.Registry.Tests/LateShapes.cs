// SPDX-License-Identifier: MIT
// The late-call shapes of out/v1-late-r3c-review/REVIEW.md, each with its exact answer, for the registry tests: the retired
// instance's own call on the tick (T) and on a worker (Tw), no mod on a worker (W) and on the tick (Wt) under the gone mod's
// flow (T, Tw and W through the kit's LateCalls.LateCall, which also checks that nothing changed and nothing was subscribed on
// the retired mod), a boot-time author after its OnBoot on a worker (Bw), and any mod or none on this thread.
using Kiln;
using Xunit;

namespace Kiln.RegistryTests;

internal static class LateShapes
{
    /// <summary>What a call answered, or the exception it threw ("RegistryContextException: the mod retired").</summary>
    internal static string Try(Func<string> call)
    {
        try { return call(); }
        catch (Exception e) { return $"{e.GetType().Name}: {e.Message}"; }
    }

    /// <summary>The answers of T, Tw, W and Wt, in that order. Retires <paramref name="old"/> (the kit does).</summary>
    internal static List<string> Retired<TState>(ModContext old, Func<string> call, Func<TState> state)
    {
        var answers = new List<string>();
        foreach (var shape in new[] { Kiln.TestKit.LateCallShapes.OnTick, Kiln.TestKit.LateCallShapes.DeadOnWorker, Kiln.TestKit.LateCallShapes.NullUnderFlow })
        {
            string? answer = null;
            Kiln.TestKit.LateCalls.LateCall(old, () => answer = Try(call), state, shape);
            answers.Add(answer!);
        }
        var before = state();
        answers.Add(Under(old, null, call));
        Assert.Equal(before, state());
        return answers;
    }

    /// <summary>The call with <paramref name="mod"/> on this thread (null: none) and <paramref name="flow"/>'s flow.</summary>
    internal static string Under(ModContext? flow, ModContext? mod, Func<string> call)
    {
        var outer = ModContext.CurrentMod;
        var previous = ModAttribution.Enter(flow);
        ModContext.CurrentMod = mod;
        try { return Try(call); }
        finally
        {
            ModContext.CurrentMod = outer;
            ModAttribution.Restore(previous);
        }
    }

    /// <summary>The call on a worker thread of its own, with <paramref name="mod"/> on it (null: none) and its flow.</summary>
    internal static string OnWorker(ModContext? mod, Func<string> call)
    {
        string? answer = null;
        var worker = new Thread(() => answer = Under(mod, mod, call));
        worker.Start();
        Assert.True(worker.Join(TimeSpan.FromSeconds(30)));
        return answer!;
    }
}
