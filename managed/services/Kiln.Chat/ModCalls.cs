// SPDX-License-Identifier: MIT
namespace Kiln;

/// <summary>Per-mod ownership of callbacks held by Kiln.Chat: runs a mod's delegate in that mod's context (so
/// <c>await</c>, <c>Scheduler</c> and service ownership work as in its own handlers) and drops everything a mod
/// registered when it unloads.</summary>
internal static class ModCalls
{
    private static readonly HashSet<ModContext> Watched = new(ReferenceEqualityComparer.Instance);
    private static readonly List<Action<ModContext>> RetireHandlers = new();
    private static readonly object Lock = new();

    /// <summary>The calling mod (null: Kiln's own call), unless the call is late (code of a mod that already unloaded):
    /// then false, logged once per mod and <paramref name="api"/>, and the member does nothing
    /// (<see cref="ModContext.TryCaller(string, out ModContext?, LateCallKind)"/>). A LIVE mod's call with no mod on the
    /// thread (its own thread, a timer, an await; off the tick thread) is that mod's: the mod of <paramref name="code"/>
    /// when given (a handler it hands over), else its flow (1.0, the late-call plan's decision 3, R6), so what it adds goes
    /// when it unloads; before, it was kept as Kiln's own and never removed. On the tick thread with no mod on it, only
    /// <paramref name="code"/> names a mod (Kiln clears <c>CurrentMod</c> around its own commands and channels inside a
    /// mod's entry). Any thread.</summary>
    public static bool TryCaller(string api, out ModContext? caller, Delegate? code = null) =>
        ModContext.TryCaller(api, null, out caller, code);

    /// <summary><see cref="TryCaller"/> for a member that gives the retired instance's own call (Kiln running the mod's code
    /// as it unloads, the instance on the thread) the checks it made in 0.2.0-dev.33.23 (DECISIONS "Late calls R6", rule (b)):
    /// true with that instance, and the member makes its checks, then does nothing, logged once
    /// (<c>ModContext.LateCall</c>). <paramref name="calling"/>: the member's calling code, which names a live mod off the
    /// tick thread before its flow does.</summary>
    public static bool TryCallerOrRetired(string api, out ModContext? caller, System.Reflection.Assembly? calling = null, Delegate? code = null) =>
        ModContext.TryCallerOrRetired(api, calling, out caller, code);

    /// <summary>Registers a cleanup that runs for every mod that retires after <see cref="Watch"/>.</summary>
    public static void OnRetire(Action<ModContext> cleanup)
    {
        lock (Lock) RetireHandlers.Add(cleanup);
    }

    /// <summary>Makes sure <paramref name="mod"/>'s unload runs the cleanups. False when the mod is gone (it retired):
    /// then nothing is watched and the caller backs out of what it was about to register, since a cleanup subscribed now
    /// would never run. True for null (Kiln's own call: nothing to clean up). Any thread.</summary>
    public static bool Watch(ModContext? mod)
    {
        if (mod is null) return true;
        // Check and subscribe under one lock: a second caller that finds the mod watched knows its cleanup is subscribed.
        // (Lock, then the mod's retire lock inside TryOnRetiring: Retire never holds that one while a cleanup runs.)
        lock (Lock)
        {
            if (Watched.Contains(mod)) return true;
            if (!mod.TryOnRetiring(() => RunRetireHandlers(mod))) return false;
            Watched.Add(mod);
            return true;
        }
    }

    /// <summary>Registers what <paramref name="add"/> adds for <paramref name="mod"/>: for Kiln's own call (null) it just
    /// runs; for a mod it watches the mod and adds through <see cref="ModContext.TryRegister(Action, Action, Action)"/>, so an
    /// unload racing the call runs <paramref name="undo"/> and leaves nothing behind. <paramref name="undo"/> takes back
    /// what <paramref name="add"/> added (it may run besides the retire handlers: both must be safe together). False: the
    /// mod is gone and nothing was added.</summary>
    public static bool Register(ModContext? mod, Action add, Action undo)
    {
        if (mod is null)
        {
            add();
            return true;
        }
        return Watch(mod) && mod.TryRegister(add, undo);
    }

    private static void RunRetireHandlers(ModContext mod)
    {
        Action<ModContext>[] handlers;
        lock (Lock)
        {
            Watched.Remove(mod);
            handlers = RetireHandlers.ToArray();
        }
        foreach (var h in handlers)
        {
            try { h(mod); }
            catch (Exception e) { Backend.Current.Log(0, LogLevel.Error, $"kiln.chat: cleanup for {mod.Info.Id} threw: {e}"); }
        }
    }

    /// <summary>Runs <paramref name="action"/> as code of <paramref name="mod"/> (null = Kiln itself). Exceptions are
    /// logged to the mod's log and reported as false. With no mod, the caller's mod context stays unless
    /// <paramref name="asKiln"/> clears it (Kiln's shared commands).</summary>
    public static bool Invoke(ModContext? mod, Action action, string what, bool asKiln = false, bool skipUnavailable = false)
    {
        if (Try(mod, action, out var e, asKiln)) return true;
        if (e is null) return skipUnavailable;  // loading or unloading does not count against a handler
        if (mod is not null) mod.Log.Error(e, $"{what} threw");
        else Backend.Current.Log(0, LogLevel.Error, $"kiln.chat: {what} threw: {e}");
        return false;
    }

    /// <summary>Runs <paramref name="action"/> as code of <paramref name="mod"/>, as <see cref="Invoke"/> does, and hands
    /// an exception back in <paramref name="error"/> instead of logging it (the caller decides how often to log). False
    /// with a null <paramref name="error"/>: the mod is loading or unloading and nothing ran.</summary>
    public static bool Try(ModContext? mod, Action action, out Exception? error, bool asKiln = false)
    {
        error = null;
        if (mod is not null && !mod.Alive) return false;
        using var admission = ModAttribution.Admit(mod);
        if (admission.Refused) return false;
        using var restricted = new LibraryExecution.Suspension();
        var previousMod = ModAttribution.Capture();
        if (mod is not null || asKiln) previousMod.SwitchToScheduled(mod);
        try
        {
            action();
            return true;
        }
        catch (Exception e)
        {
            error = e;
            return false;
        }
        finally
        {
            previousMod.Restore();
        }
    }

    public static string OwnerName(ModContext? mod) => mod?.Info.Id ?? "kiln";
}
