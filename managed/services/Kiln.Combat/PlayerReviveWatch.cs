// SPDX-License-Identifier: MIT
// PlayerDownedEvent, PlayerRevivedEvent and PlayerGaveUpEvent (since 0.2.0-dev.33.23) from kiln.combat's DIED, REVIVED and
// RESPAWNED and kiln.gameplay's TeleportEvent. A downed player is back when the game clears the Dead state (RESPAWNED, as
// before), which its death program does at its next run once Health > 0, whatever raised it:
//  - a revive (the game's revive program, or Kiln's copy of its tail for Players.Revive): RevivedPlayerEvent, REVIVED;
//  - a respawn (the player gave up): the game teleports them to their flame altar or bed (TeleportEvent);
//  - a heal (any write of Health > 0: Combat.Heal/SetHealth, a heal effect, the game's own heals): neither.
// The reports come from different places in the game's step (the revive program's event queue, the actor's state, the
// Teleport component), so they can come in any order within a step or two: a player back with no revive and no teleport
// within WindowSteps listener calls of it was healed.
namespace Kiln;

/// <summary>Tells a revive, a give-up and a heal apart for downed players. Pure (the caller posts the events); tick
/// thread.</summary>
internal sealed class PlayerReviveWatch
{
    private sealed class Downed
    {
        public ulong DownedStep, Since;
        public bool Revived, Teleported;
        public CombatNative.Event? Back;
        public ulong BackAt;
    }

    /// <summary>A player down for longer than this many listener calls and never back (left the game) is forgotten.</summary>
    internal const ulong ForgetAfter = 24 * 60 * 60;

    /// <summary>A Players.Revive that sent no RevivedPlayerEvent within this many listener calls (the player stood up
    /// first, or the program stood down) is forgotten.</summary>
    internal const ulong KilnReviveFor = 2 * PlayerGaveUpEvent.WindowSteps;

    private readonly Dictionary<uint, Downed> _downed = new();
    private readonly Dictionary<uint, ulong> _kilnRevives = new();

    internal int Count => _downed.Count + _kilnRevives.Count;

    /// <summary>A player went down at listener call <paramref name="now"/>. A decision still waiting for its window (the
    /// player is down again within it) is made at once and returned: a heal (a PlayerRevivedEvent) or a give-up.</summary>
    public KilnEvent? OnDowned(in CombatNative.Event e, ulong now)
    {
        KilnEvent? decided = null;
        if (_downed.TryGetValue(e.Target, out var d) && d is { Revived: false, Back: { } back })
            decided = d.Teleported ? new PlayerGaveUpEvent(back, d.DownedStep) : new PlayerRevivedEvent(back, PlayerReviveKind.Heal);
        _downed[e.Target] = new Downed { DownedStep = e.Step, Since = now };
        return decided;
    }

    /// <summary>Kiln started a Players.Revive of <paramref name="player"/> at listener call <paramref name="now"/>: the
    /// RevivedPlayerEvent that follows is Kiln's.</summary>
    public void OnKilnRevive(uint player, ulong now) => _kilnRevives[player] = now;

    /// <summary>A revive of the player was reported (REVIVED) at listener call <paramref name="now"/>: which kind it is.
    /// A downed player back or about to be is not a give-up or a heal.</summary>
    public PlayerReviveKind OnRevived(uint player, ulong now)
    {
        var kind = _kilnRevives.Remove(player, out var at) && now - at <= KilnReviveFor ? PlayerReviveKind.KilnRevive : PlayerReviveKind.Revive;
        if (_downed.TryGetValue(player, out var d))
        {
            if (d.Back is not null) _downed.Remove(player);
            else d.Revived = true;
        }
        return kind;
    }

    /// <summary>The game is teleporting the player (kiln.gameplay's TeleportEvent): for a downed player, the respawn's move
    /// to their altar or bed. Returns the give-up when they were back already.</summary>
    public PlayerGaveUpEvent? OnTeleport(uint player)
    {
        if (!_downed.TryGetValue(player, out var d) || d.Revived) return null;
        if (d.Back is { } back)
        {
            _downed.Remove(player);
            return new PlayerGaveUpEvent(back, d.DownedStep);
        }
        d.Teleported = true;
        return null;
    }

    /// <summary>The player's Dead state cleared at listener call <paramref name="now"/>. Returns the give-up when the
    /// respawn's teleport came first.</summary>
    public PlayerGaveUpEvent? OnBack(in CombatNative.Event e, ulong now)
    {
        if (!_downed.TryGetValue(e.Target, out var d)) return null;  // not seen going down: nothing to tell
        if (d.Revived)
        {
            _downed.Remove(e.Target);
            return null;
        }
        if (d.Teleported)
        {
            _downed.Remove(e.Target);
            return new PlayerGaveUpEvent(e, d.DownedStep);
        }
        d.Back = e;
        d.BackAt = now;
        return null;
    }

    /// <summary>The heals whose window ended by listener call <paramref name="now"/> (PlayerRevivedEvent, kind Heal);
    /// forgets players gone for long and Kiln revives that sent nothing.</summary>
    public List<PlayerRevivedEvent>? Due(ulong now)
    {
        if (_kilnRevives.Count != 0)
        {
            List<uint>? old = null;
            foreach (var (p, at) in _kilnRevives)
                if (now - at > KilnReviveFor) (old ??= []).Add(p);
            if (old is not null)
                foreach (var p in old) _kilnRevives.Remove(p);
        }
        if (_downed.Count == 0) return null;
        List<PlayerRevivedEvent>? due = null;
        List<uint>? drop = null;
        foreach (var (player, d) in _downed)
        {
            if (d.Back is { } back && now - d.BackAt >= (ulong)PlayerGaveUpEvent.WindowSteps)
            {
                (due ??= []).Add(new PlayerRevivedEvent(back, PlayerReviveKind.Heal));
                (drop ??= []).Add(player);
            }
            else if (d.Back is null && now - d.Since > ForgetAfter)
                (drop ??= []).Add(player);
        }
        if (drop is not null)
            foreach (var p in drop) _downed.Remove(p);
        return due;
    }

    /// <summary>Forgets the downed players (the world closed, or heals and give-ups cannot be told now). Kiln revives
    /// stay: they only name a revive's kind.</summary>
    public void Clear() => _downed.Clear();

    /// <summary>Forgets everything.</summary>
    public void ClearAll()
    {
        _downed.Clear();
        _kilnRevives.Clear();
    }
}
