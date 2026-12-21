// SPDX-License-Identifier: MIT
namespace Kiln;

/// <summary>A static event of Kiln.Replication whose handlers belong to the mod that added them: they go when that mod
/// unloads, and a late add (code of a mod that already unloaded: its own thread, a timer, or an await that resumes after the
/// unload) adds nothing. A handler added with no mod on the thread (a live mod's own thread, a timer, an await) is the mod's
/// whose code it is (since 1.0; before, Kiln's own for the process). Raising it is unchanged: the handlers run in order on the
/// raising thread, as a plain event's do, read without a lock. Before 1.0 <see cref="Replication.Touched"/> and <see cref="Replication.Injected"/> were plain events, and
/// every handler (with its mod's code) stayed for the process.</summary>
/// <remarks>Each handler added is kept as its own entries (one per delegate of its invocation list) with the mod that added
/// it, so a mod's unload takes out exactly the entries that mod added and still holds, never an equal delegate another mod (or
/// Kiln) added. <c>-=</c> works as on a plain event (the last run of entries equal to the handler's invocation list), taking
/// the caller's own entries first: a mod's <c>-=</c> never takes out another mod's equal delegate while it holds one of its
/// own, which its unload would then take out as well. A late <c>-=</c> takes out nothing (what its mod added went at its
/// unload). The per-mod cleanup holds the event weakly, so the event of an extension that went (with its handlers) is never
/// kept by a mod still loaded.</remarks>
internal sealed class OwnedEvent<T>(string api) where T : Delegate
{
    private readonly object _gate = new();
    private readonly HashSet<ModContext> _watched = new(ReferenceEqualityComparer.Instance);
    private Entry[] _entries = [];  // under _gate; what _handlers is made of, in order
    private T? _handlers;

    internal sealed class Entry(Delegate handler, ModContext? owner)
    {
        internal Delegate Handler { get; } = handler;

        /// <summary>The mod that added it (null: Kiln's own code, no mod).</summary>
        internal ModContext? Owner { get; } = owner;
    }

    /// <summary>The handlers now (null: none); invoke it as a plain event's field.</summary>
    internal T? Handlers => Volatile.Read(ref _handlers);

    /// <summary>The handlers now with the mod that added each, in order (empty: none): for a raise that runs each handler as
    /// its own mod (<see cref="ReplicatedExtension{T}.RaiseChanged"/>). Read without a lock, as <see cref="Handlers"/>.</summary>
    internal Entry[] Entries => Volatile.Read(ref _entries);

    /// <summary>How many delegates it holds now (tests).</summary>
    internal int Count
    {
        get
        {
            lock (_gate) return _entries.Length;
        }
    }

    internal void Add(T? handler)
    {
        // With no mod on the thread (a live mod's own thread, a timer, an await), the handler is the mod's whose code it is
        // (1.0, decision 3), so its unload takes it out; before, it was kept as Kiln's own for the process.
        if (handler is null || !ModContext.TryCaller(api, null, out var mod, handler)) return;
        var added = Array.ConvertAll(handler.GetInvocationList(), d => new Entry(d, mod));
        if (mod is null)
        {
            lock (_gate) Publish([.. _entries, .. added]);  // Kiln's own: kept for the process, as before
            return;
        }
        // One cleanup a mod (it takes out every entry the mod holds), then the add; an unload racing it undoes exactly this
        // add. A mod that went gone since TryCaller adds nothing, logged once as the late call it is.
        if (!Watch(mod) || !mod.TryRegister(() => { lock (_gate) Publish([.. _entries, .. added]); }, () => Drop(added)))
            ModContext.LateCall(api, mod);
    }

    internal void Remove(T? handler)
    {
        // a late -= (code of a mod that already unloaded) takes out nothing: its own entries went at its unload, and an equal
        // delegate left is another mod's (or Kiln's)
        if (handler is null || !ModContext.TryCaller(api, null, out var mod, handler)) return;
        var run = handler.GetInvocationList();
        lock (_gate)
        {
            // as Delegate.Remove (the last run of entries equal to the handler's invocation list), the caller's own first
            var at = LastRun(run, mod, own: true);
            if (at < 0) at = LastRun(run, null, own: false);
            if (at >= 0) Publish([.. _entries[..at], .. _entries[(at + run.Length)..]]);
        }
    }

    // Under _gate: where the last run of entries equal to run starts (all of owner's when own), or -1.
    private int LastRun(Delegate[] run, ModContext? owner, bool own)
    {
        for (var i = _entries.Length - run.Length; i >= 0; i--)
        {
            var k = 0;
            while (k < run.Length && _entries[i + k].Handler.Equals(run[k]) && (!own || ReferenceEquals(_entries[i + k].Owner, owner))) k++;
            if (k == run.Length) return i;
        }
        return -1;
    }

    // Subscribes the mod's cleanup once, under the gate: a second add that finds the mod watched knows the cleanup is
    // subscribed (_gate, then the mod's retire lock inside TryOnRetiring; Retire never holds that one while a cleanup runs).
    private bool Watch(ModContext mod)
    {
        lock (_gate)
        {
            if (_watched.Contains(mod)) return true;
            if (!mod.TryOnRetiring(DropLater(new WeakReference<OwnedEvent<T>>(this), mod))) return false;
            _watched.Add(mod);
            return true;
        }
    }

    // Static, so the cleanup captures the event only weakly: an extension's Changed event goes with its extension, whichever
    // mod's cleanup is still subscribed (a static event is held by its field anyway).
    private static Action DropLater(WeakReference<OwnedEvent<T>> ev, ModContext mod) => () =>
    {
        if (ev.TryGetTarget(out var e)) e.DropOwnedBy(mod);
    };

    private void DropOwnedBy(ModContext mod)
    {
        lock (_gate)
        {
            Publish(Array.FindAll(_entries, e => !ReferenceEquals(e.Owner, mod)));
            _watched.Remove(mod);
        }
    }

    private void Drop(Entry[] added)
    {
        lock (_gate) Publish(Array.FindAll(_entries, e => Array.IndexOf(added, e) < 0));
    }

    // Under _gate. The raising side reads _handlers (or _entries) alone (no lock), in the order of the entries.
    private void Publish(Entry[] entries)
    {
        Volatile.Write(ref _entries, entries);
        Volatile.Write(ref _handlers, (T?)Delegate.Combine(Array.ConvertAll(entries, e => e.Handler)));
    }
}
