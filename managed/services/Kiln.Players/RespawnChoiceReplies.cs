// SPDX-License-Identifier: MIT
namespace Kiln;

/// <summary>Read back a tracked write on the server step, independent of the caller's synchronization context.
/// A mod's scheduler discards posts after unload. The returned task must still settle.</summary>
internal sealed class RespawnChoiceReplies
{
    private sealed record Pending(long Session, ModContext? Mod, Task<RespawnChoiceWrite> Write,
        Func<RespawnChoiceWrite, RespawnChoiceResult> Read, TaskCompletionSource<RespawnChoiceResult> Source);

    private readonly List<Pending> _waiting = [];

    internal static RespawnChoiceReplies Start()
    {
        var replies = new RespawnChoiceReplies();
        var caller = ModContext.CurrentMod;
        ModContext.CurrentMod = null;
        try
        {
            Events.On<ServerStoppingEvent>(_ => replies.Stop());
            ServiceTick.Add("kiln.players preferred altar", (in TickInfo _) =>
            {
                if (replies._waiting.Count == 0) return;
                // The host can lose the server without receiving a world-destroy event.
                if (Lifecycle.Phase == ServerPhase.Idle) replies.Stop();
                else if (Backend.Current.OnServerWorldThread) replies.Pump(Lifecycle.ServerSession);
            });
        }
        finally { ModContext.CurrentMod = caller; }
        return replies;
    }

    internal bool PendingIn(long session) => _waiting.Exists(p => p.Session == session);

    internal Task<RespawnChoiceResult> Track(long session, Task<RespawnChoiceWrite> write,
        Func<RespawnChoiceWrite, RespawnChoiceResult> read)
    {
        var source = new TaskCompletionSource<RespawnChoiceResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        _waiting.Add(new(session, ModContext.CurrentMod, write, read, source));
        return source.Task;
    }

    internal void Pump(long session)
    {
        for (var i = _waiting.Count - 1; i >= 0; i--)
        {
            var p = _waiting[i];
            var retired = p.Session != session || p.Mod is { Alive: false } or { Unloading: true };
            if (!retired && !p.Write.IsCompleted) continue;
            _waiting.RemoveAt(i);
            try
            {
                p.Source.TrySetResult(retired || !p.Write.IsCompletedSuccessfully
                    ? RespawnChoiceCore.Unconfirmed("the world, owner or write ended before confirmation")
                    : p.Read(p.Write.Result));
            }
            catch (Exception ex)
            {
                p.Source.TrySetResult(RespawnChoiceCore.Unconfirmed($"the altar could not be read back: {ex.Message}"));
            }
        }
    }

    internal void Stop()
    {
        foreach (var p in _waiting)
            p.Source.TrySetResult(RespawnChoiceCore.Unconfirmed("the server world stopped before confirmation"));
        _waiting.Clear();
    }
}
