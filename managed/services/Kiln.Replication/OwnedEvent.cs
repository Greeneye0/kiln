// SPDX-License-Identifier: MIT
namespace Kiln;

/// <summary>A static event of Kiln.Replication whose handlers belong to the mod that added them: they go when that mod
/// unloads, and a late add (code of a mod that already unloaded: its own thread, a timer, or an await that resumes after the
/// unload) adds nothing. Raising it is unchanged: the handlers run in order on the raising thread, as a plain event's do, read
/// without a lock. Before 1.0 <see cref="Replication.Touched"/> and <see cref="Replication.Injected"/> were plain events, and
/// every handler (with its mod's code) stayed for the process.</summary>
/// <remarks>Each handler added is kept as its own entries (one per delegate of its invocation list) with the mod that added
/// it, so a mod's unload takes out exactly the entries that mod added and still holds, never an equal delegate another mod (or
/// Kiln) added. <c>-=</c> works as on a plain event: it takes out the last run of entries equal to the handler's invocation
/// list.</remarks>
internal sealed class OwnedEvent<T>(string api) where T : Delegate
{
    private readonly object _gate = new();
    private readonly HashSet<ModContext> _watched = new(ReferenceEqualityComparer.Instance);
    private Entry[] _entries = [];  // under _gate; what _handlers is made of, in order
    private T? _handlers;

    private sealed class Entry(Delegate handler, ModContext? owner)
    {
        internal Delegate Handler { get; } = handler;
        internal ModContext? Owner { get; } = owner;
    }

    /// <summary>The handlers now (null: none); invoke it as a plain event's field.</summary>
    internal T? Handlers => Volatile.Read(ref _handlers);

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
        if (handler is null || !ModContext.TryCaller(api, out var mod)) return;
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
        if (handler is null) return;
        var run = handler.GetInvocationList();
        lock (_gate)
        {
            // as Delegate.Remove: the last run of entries equal to the handler's invocation list
            for (var i = _entries.Length - run.Length; i >= 0; i--)
            {
                var k = 0;
                while (k < run.Length && _entries[i + k].Handler.Equals(run[k])) k++;
                if (k < run.Length) continue;
                Publish([.. _entries[..i], .. _entries[(i + run.Length)..]]);
                return;
            }
        }
    }

    // Subscribes the mod's cleanup once, under the gate: a second add that finds the mod watched knows the cleanup is
    // subscribed (_gate, then the mod's retire lock inside TryOnRetiring; Retire never holds that one while a cleanup runs).
    private bool Watch(ModContext mod)
    {
        lock (_gate)
        {
            if (_watched.Contains(mod)) return true;
            if (!mod.TryOnRetiring(() => DropOwnedBy(mod))) return false;
            _watched.Add(mod);
            return true;
        }
    }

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

    // Under _gate. The raising side reads _handlers alone (no lock), in the order of the entries.
    private void Publish(Entry[] entries)
    {
        _entries = entries;
        Volatile.Write(ref _handlers, (T?)Delegate.Combine(Array.ConvertAll(entries, e => e.Handler)));
    }
}
