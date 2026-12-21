// SPDX-License-Identifier: MIT
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace Kiln;

/// <summary>Tracks each calling mod so everything it installs is revoked when it unloads.</summary>
internal static class HooksGate
{
    private static readonly ConcurrentDictionary<ModContext, ModHooks> Tracked = new();

    /// <summary>Taken by every hook install and by a context's retire (Hooks.Forget), so neither sees the other half
    /// done. Never taken on the dispatch path.</summary>
    internal static readonly object Lifecycle = new();

    /// <summary>The refusal for a context that has unloaded (its code may still run: a handler in flight, a timer).</summary>
    public static InvalidOperationException Retired(string api, ModContext mod) =>
        new($"{api}: mod '{mod.Info.Id}' has unloaded; an unloaded mod cannot install hooks");

    internal static InvalidOperationException Unloading(string api, ModContext mod) =>
        new($"{api}: mod '{mod.Info.Id}' is unloading; it cannot install hooks");

    internal static void RequireOpen(string api, ModContext mod)
    {
        if (!mod.Alive) throw Retired(api, mod);
        if (mod.Unloading) throw Unloading(api, mod);
    }

    internal sealed class ModHooks
    {
        public bool SymbolsLoaded;
        // Threads currently inside one of this mod's handlers (reverse P/Invoke from game threads). Drained before
        // the mod's collectible load context is torn down, so the runtime never has to suspend a game thread that is
        // executing code in the context being unloaded.
        public readonly StrongBox<long> InFlight = new(0);
    }

    /// <summary>The calling mod. A late call (code of a mod that already unloaded: its thread, a timer, an await; logged once)
    /// whose thread names the gone mod gets it, and the member's own refusal of an unloaded mod answers (an install throws
    /// <see cref="Retired"/>); with no mod on its thread it is refused, saying that the mod has unloaded (it threw "must be
    /// called from a mod" before 1.0).</summary>
    public static ModContext RequireMod(string api)
    {
        if (!ModContext.TryCaller(api, out var mod))
            return mod ?? throw new InvalidOperationException($"{api}: the mod has unloaded; it is called by code of the mod that outlived it (a thread, a timer or an await)");
        return mod ?? throw new InvalidOperationException($"{api} must be called from a mod (on the tick thread or in OnLoad)");
    }

    /// <summary>Ensures the mod's hooks are torn down on unload; returns its tracker.</summary>
    public static ModHooks Track(ModContext mod)
        => Tracked.GetOrAdd(mod, m =>
        {
            var mh = new ModHooks();
            m.UnloadStarting += () => CloseAdmission(m, mh);
            // refused for a gone mod (a retired one never runs it; a boot author whose OnBoot ended is never retired): nothing is
            // subscribed on it
            _ = m.TryOnRetiring(() => Retire(m, mh));
            return mh;
        });

    private static string? CloseAdmission(ModContext mod, ModHooks mh)
    {
        // Removing registrations closes typed dispatch admission (increment, then dictionary recheck). Installs
        // share Forget's lifecycle lock and refuse ModContext.Unloading, even for a mod's first hook.
        Hooks.Forget(mod);
        GameFunctions.Forget(mod);
        var left = Interlocked.Read(ref mh.InFlight.Value);
        return left == 0 ? null : $"{left} call(s) still inside hook handlers (kiln.hooks)";
    }

    private static void Retire(ModContext mod, ModHooks mh)
    {
        unsafe
        {
            var t = HooksNative.T;
            if (t != null) t->RevokeOwner(mod.Owner);  // native: restore all patches (and drop anything else under it)
            GameFunctionsNative.RevokeOwner(mod.Owner);
        }
        // Clear the mod's registrations so no new dispatch enters its handlers, and revoke their links (they are under
        // the mod id's own hooks owner, HookCookies.Owner, so RevokeOwner above does not take them).
        Hooks.Forget(mod);
        GameFunctions.Forget(mod);
        Tracked.TryRemove(mod, out _);
        // Use the tracker captured by this cleanup: an install racing retirement may have already untracked it.
        // Wait for any game thread still inside this mod's handlers to leave before its context is unloaded. New calls
        // can no longer reach them (chains emptied, dictionary cleared), so this drains in microseconds.
        var sw = Stopwatch.StartNew();
        while (Interlocked.Read(ref mh.InFlight.Value) > 0 && sw.ElapsedMilliseconds < DrainWaitMs)
            Thread.SpinWait(64);
        var left = Interlocked.Read(ref mh.InFlight.Value);
        if (left == 0)
        {
            if (mh.SymbolsLoaded) Symbols.UnloadShipped(mod);
            return;
        }
        // A handler still runs (blocked or slow) on a game thread. The unload goes on (no new call reaches the mod), but
        // what the running call may still use stays: the mod's fragment (its symbols and descriptor statuses) and this
        // tracker, until the count is 0. Polled off the unload path, for as long as it takes.
        try { mod.Log.Warn($"hooks: {left} handler call(s) of this mod still running {DrainWaitMs} ms after it unloaded; its symbols stay loaded until they return"); }
        catch { /* the warning is all it is */ }
        _ = Task.Run(async () =>
        {
            while (Interlocked.Read(ref mh.InFlight.Value) > 0) await Task.Delay(DrainPollMs).ConfigureAwait(false);
            if (mh.SymbolsLoaded) Symbols.UnloadShipped(mod);
        });
    }

    /// <summary>How long a retire waits for the mod's handler calls in flight before it lets the unload go on (and
    /// keeps polling off the unload path; seam for tests).</summary>
    internal static int DrainWaitMs = 1000;

    internal static int DrainPollMs = 50;

    internal static ModHooks Current(ModContext mod) => Tracked.TryGetValue(mod, out var mh) ? mh : Track(mod);

    /// <summary>Drops the tracker of a context that retired while one of its installs ran (its Retiring list was taken
    /// before Track joined it), so the tracker does not keep the context alive.</summary>
    internal static void Untrack(ModContext mod)
    {
        if (!mod.Alive) Tracked.TryRemove(mod, out _);
    }
}
