// SPDX-License-Identifier: MIT
namespace Kiln;

/// <summary>A static event of Kiln.Replication whose handlers belong to the mod that added them: they go when that mod
/// unloads, and a late add (code of a mod that already unloaded: its own thread, a timer, or an await that resumes after the
/// unload) adds nothing. Raising it is unchanged: the handlers run in order on the raising thread, as a plain event's do.
/// Before 1.0 <see cref="Replication.Touched"/> and <see cref="Replication.Injected"/> were plain events, and every handler
/// (with its mod's code) stayed for the process.</summary>
internal sealed class OwnedEvent<T>(string api) where T : Delegate
{
    private readonly object _gate = new();
    private T? _handlers;

    /// <summary>The handlers now (null: none); invoke it as a plain event's field.</summary>
    internal T? Handlers => Volatile.Read(ref _handlers);

    internal void Add(T? handler)
    {
        if (handler is null || !ModContext.TryCaller(api, out var mod)) return;
        if (mod is null)
        {
            Combine(handler);  // Kiln's own: kept for the process, as before
            return;
        }
        // undo and the cleanup may both run (an unload racing the add): each removes one copy, and the mod is gone then, so
        // none of its copies should stay anyway
        mod.TryRegister(() => Combine(handler), () => Remove(handler), () => Remove(handler));
    }

    internal void Remove(T? handler)
    {
        if (handler is null) return;
        lock (_gate) Volatile.Write(ref _handlers, (T?)Delegate.Remove(_handlers, handler));
    }

    private void Combine(T handler)
    {
        lock (_gate) Volatile.Write(ref _handlers, (T?)Delegate.Combine(_handlers, handler));
    }
}
