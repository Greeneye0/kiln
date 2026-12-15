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

    /// <summary>The mod whose code is calling right now (null outside mod code).</summary>
    public static ModContext? Caller => ModContext.CurrentMod;

    /// <summary>Registers a cleanup that runs for every mod that retires after <see cref="Watch"/>.</summary>
    public static void OnRetire(Action<ModContext> cleanup)
    {
        lock (Lock) RetireHandlers.Add(cleanup);
    }

    /// <summary>Makes sure <paramref name="mod"/>'s unload runs the cleanups.</summary>
    public static void Watch(ModContext? mod)
    {
        if (mod is null) return;
        lock (Lock)
        {
            if (!Watched.Add(mod)) return;
        }
        mod.Retiring += () =>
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
        };
    }

    /// <summary>Runs <paramref name="action"/> as code of <paramref name="mod"/> (null = Kiln itself). Exceptions are
    /// logged to the mod's log and reported as false. With no mod, the caller's mod context stays unless
    /// <paramref name="asKiln"/> clears it (Kiln's shared commands).</summary>
    public static bool Invoke(ModContext? mod, Action action, string what, bool asKiln = false)
    {
        if (Try(mod, action, out var e, asKiln)) return true;
        if (e is null) return false;  // the mod is unloading: not called
        if (mod is not null) mod.Log.Error(e, $"{what} threw");
        else Backend.Current.Log(0, LogLevel.Error, $"kiln.chat: {what} threw: {e}");
        return false;
    }

    /// <summary>Runs <paramref name="action"/> as code of <paramref name="mod"/>, as <see cref="Invoke"/> does, and hands
    /// an exception back in <paramref name="error"/> instead of logging it (the caller decides how often to log). False
    /// with a null <paramref name="error"/>: the mod is unloading and nothing ran.</summary>
    public static bool Try(ModContext? mod, Action action, out Exception? error, bool asKiln = false)
    {
        error = null;
        if (mod is not null && !mod.Alive) return false;
        var previousContext = SynchronizationContext.Current;
        var previousMod = ModAttribution.Capture();
        var swap = mod is not null || asKiln;
        if (swap)
        {
            SynchronizationContext.SetSynchronizationContext(mod?.Scheduler.SynchronizationContext);
            previousMod.SwitchTo(mod);
        }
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
            if (swap)
            {
                previousMod.Restore();
                SynchronizationContext.SetSynchronizationContext(previousContext);
            }
        }
    }

    public static string OwnerName(ModContext? mod) => mod?.Info.Id ?? "kiln";
}
