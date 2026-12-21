// SPDX-License-Identifier: MIT
namespace Kiln;

/// <summary>Per-mod ownership of what Kiln.Network holds for mods (channels, handlers): runs a mod's delegate as that
/// mod and drops everything a mod registered when it unloads. (Same pattern as Kiln.Chat's.)</summary>
internal static class NetModCalls
{
    private static readonly HashSet<ModContext> Watched = new(ReferenceEqualityComparer.Instance);
    private static readonly List<Action<ModContext>> RetireHandlers = new();
    private static readonly object Lock = new();

    /// <summary>The mod whose code is calling right now (null outside mod code), read raw: a late call of an unloaded mod
    /// still reads that mod (or null under its flow). Left for Kiln's own registrations (<see cref="NetAdmission"/>, called by
    /// Kiln's services, never by a mod) and the "is a mod calling" checks of the library session. A member a mod calls reads
    /// its caller with <see cref="TryCaller"/>.</summary>
    public static ModContext? Caller => ModContext.CurrentMod;

    /// <summary>The calling mod (null: Kiln's own call), unless the call is late (code of a mod that already unloaded: its
    /// thread, a timer, or an await that resumes after the unload): then false, logged once per mod and <paramref name="api"/>,
    /// and the member does nothing (<see cref="ModContext.TryCaller"/>).</summary>
    /// <remarks>The seam for the live-mod half (the 1.0 late-call plan's decision 3, lane R6): a LIVE mod's call with no mod
    /// on the thread (its own thread or task, under its live flow) reads null here, so what it registers is kept as Kiln's
    /// own, as before 1.0's late-call work. R6 resolves that caller here (its flow or its calling code) so every member below
    /// files it under the mod; nothing else in Kiln.Network needs to change for it.</remarks>
    public static bool TryCaller(string api, out ModContext? caller) => ModContext.TryCaller(api, out caller);

    public static void OnRetire(Action<ModContext> cleanup)
    {
        lock (Lock) RetireHandlers.Add(cleanup);
    }

    /// <summary>Makes sure <paramref name="mod"/>'s unload runs the cleanups. False when the mod is gone (it retired, or a
    /// boot author's OnBoot returned): then nothing is watched and the caller backs out of what it was about to register,
    /// since a cleanup subscribed now would never run. True for null (Kiln's own call: nothing to clean up). Any thread.</summary>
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
            catch (Exception e) { Backend.Current.Log(0, LogLevel.Error, $"kiln.network: cleanup for {mod.Info.Id} threw: {e}"); }
        }
    }

    /// <summary>Runs <paramref name="action"/> as code of <paramref name="mod"/> (null = Kiln). Exceptions are logged
    /// and reported as false.</summary>
    public static bool Invoke(ModContext? mod, Action action, string what)
    {
        if (mod is not null && !mod.Alive) return false;
        using var admission = ModAttribution.Admit(mod);
        if (admission.Refused) return false;
        var previousMod = ModAttribution.Capture();
        previousMod.SwitchToScheduled(mod);
        try
        {
            action();
            return true;
        }
        catch (Exception e)
        {
            if (mod is not null) mod.Log.Error(e, $"{what} threw");
            else Backend.Current.Log(0, LogLevel.Error, $"kiln.network: {what} threw: {e}");
            return false;
        }
        finally
        {
            previousMod.Restore();
        }
    }
}

/// <summary>Handlers owned by mods (removed when their mod unloads).</summary>
internal sealed class OwnedHandlers<T> where T : Delegate
{
    private readonly object _lock = new();
    private (T Handler, ModContext? Owner)[] _items = [];

    public OwnedHandlers() => NetModCalls.OnRetire(mod =>
    {
        lock (_lock) _items = _items.Where(i => !ReferenceEquals(i.Owner, mod)).ToArray();
    });

    /// <summary>Adds <paramref name="handler"/> for the calling mod (removed when it unloads). A late call (code of a mod
    /// that already unloaded: its thread, a timer, or an await that resumes after the unload) adds nothing and holds none of
    /// the mod's code, not even as Kiln's own.</summary>
    /// <param name="handler">The handler; null adds nothing.</param>
    /// <param name="api">The member as the late-call log line names it (<c>Network.ServerReady</c>).</param>
    public void Add(T? handler, string api)
    {
        if (handler is null || !NetModCalls.TryCaller(api, out var owner)) return;
        // undo: the mod went gone while it was added, so none of its handlers stays (what its retire handler does as well)
        NetModCalls.Register(owner,
            () => { lock (_lock) _items = [.. _items, (handler, owner)]; },
            () => { lock (_lock) _items = _items.Where(i => !ReferenceEquals(i.Owner, owner)).ToArray(); });
    }

    /// <summary>How many handlers are held now (tests).</summary>
    internal int Count
    {
        get
        {
            lock (_lock) return _items.Length;
        }
    }

    public void Remove(T? handler)
    {
        if (handler is null) return;
        lock (_lock)
        {
            var i = Array.FindLastIndex(_items, x => x.Handler == handler);
            if (i >= 0) _items = _items.Where((_, k) => k != i).ToArray();
        }
    }

    public void Raise(Action<T> call, string what)
    {
        (T, ModContext?)[] items;
        lock (_lock) items = _items;
        foreach (var (h, owner) in items) NetModCalls.Invoke(owner, () => call(h), what);
    }
}
