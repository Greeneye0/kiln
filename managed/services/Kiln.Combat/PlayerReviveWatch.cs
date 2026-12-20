// SPDX-License-Identifier: MIT
// PlayerDownedEvent, PlayerRevivedEvent and PlayerGaveUpEvent (since 0.2.0-dev.33.23) from kiln.combat's DIED, REVIVED and
// RESPAWNED. A downed player is back when the game clears the Dead state (RESPAWNED, as before): after a revive (the game's
// RevivedPlayerEvent, REVIVED) or a respawn. The two reports come from different places in the game's step (the revive
// program's event queue, the actor's state), so either can come first by a step or two: a player who is back with no
// revive within WindowSteps listener calls of it gave up.
namespace Kiln;

/// <summary>Tells a revive from a give-up for downed players. Pure (the caller posts the events); tick thread.</summary>
internal sealed class PlayerReviveWatch
{
    private sealed class Downed
    {
        public ulong DownedStep, Since;
        public bool Revived;
        public CombatNative.Event? Back;
        public ulong BackAt;
    }

    /// <summary>A player down for longer than this many listener calls and never back (left the game) is forgotten.</summary>
    internal const ulong ForgetAfter = 24 * 60 * 60;

    private readonly Dictionary<uint, Downed> _downed = new();

    internal int Count => _downed.Count;

    /// <summary>A player went down at listener call <paramref name="now"/>. A give-up still waiting for its window (the
    /// player is down again within it) is decided at once and returned.</summary>
    public PlayerGaveUpEvent? OnDowned(in CombatNative.Event e, ulong now)
    {
        PlayerGaveUpEvent? gave = null;
        if (_downed.TryGetValue(e.Target, out var d) && d is { Revived: false, Back: { } back }) gave = new PlayerGaveUpEvent(back, d.DownedStep);
        _downed[e.Target] = new Downed { DownedStep = e.Step, Since = now };
        return gave;
    }

    /// <summary>A revive of the player was reported: a downed player back or about to be is not a give-up.</summary>
    public void OnRevived(uint player)
    {
        if (!_downed.TryGetValue(player, out var d)) return;
        if (d.Back is not null) _downed.Remove(player);
        else d.Revived = true;
    }

    /// <summary>The player's Dead state cleared at listener call <paramref name="now"/>.</summary>
    public void OnBack(in CombatNative.Event e, ulong now)
    {
        if (!_downed.TryGetValue(e.Target, out var d)) return;  // not seen going down: nothing to tell
        if (d.Revived)
        {
            _downed.Remove(e.Target);
            return;
        }
        d.Back = e;
        d.BackAt = now;
    }

    /// <summary>The give-ups whose window ended by listener call <paramref name="now"/>; forgets players gone for long.</summary>
    public List<PlayerGaveUpEvent>? Due(ulong now)
    {
        if (_downed.Count == 0) return null;
        List<PlayerGaveUpEvent>? due = null;
        List<uint>? drop = null;
        foreach (var (player, d) in _downed)
        {
            if (d.Back is { } back && now - d.BackAt >= (ulong)PlayerGaveUpEvent.WindowSteps)
            {
                (due ??= []).Add(new PlayerGaveUpEvent(back, d.DownedStep));
                (drop ??= []).Add(player);
            }
            else if (d.Back is null && now - d.Since > ForgetAfter)
                (drop ??= []).Add(player);
        }
        if (drop is not null)
            foreach (var p in drop) _downed.Remove(p);
        return due;
    }

    /// <summary>Forgets everyone (the world closed, or give-ups cannot be told on this build).</summary>
    public void Clear() => _downed.Clear();
}
