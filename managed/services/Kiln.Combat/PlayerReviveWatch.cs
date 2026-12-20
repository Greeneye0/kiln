// SPDX-License-Identifier: MIT
// PlayerDownedEvent, PlayerRevivedEvent and PlayerGaveUpEvent (since 0.2.0-dev.33.23) from kiln.combat's DIED, REVIVED and
// RESPAWNED, kiln.gameplay's TeleportEvent and the player's action sequence. A downed player is back when the game clears
// the Dead state (RESPAWNED, as before), which its death program does at its next run once Health > 0, whatever raised it:
//  - a revive (the game's revive program, or Kiln's copy of its tail for Players.Revive): RevivedPlayerEvent, REVIVED;
//  - a respawn (the player gave up): the game plays its action sequence Player_Respawn, which teleports them to their
//    flame altar or bed (TeleportToTargetEvent; kiln.gameplay's TeleportEvent);
//  - a heal (any write of Health > 0: Combat.Heal/SetHealth, a heal effect, the game's own heals): none of these.
// The reports come from different places in the game's step (the revive program's event queue, the actor's state, the
// Teleport component, the actor's current sequence), so they can come in any order within a step or two. Kiln decides
// WindowSteps listener calls after the player is back: a revive in that time is a revive (posted when it comes), else a
// respawn sequence or a teleport seen while they were down or in that time is a give-up, else a heal.
namespace Kiln;

/// <summary>Tells a revive, a give-up and a heal apart for downed players. Pure (the caller posts the events and reads the
/// game); tick thread.</summary>
internal sealed class PlayerReviveWatch
{
    private sealed class Downed
    {
        public ulong DownedStep, NextLook;
        public bool Revived, Teleported, Respawning;
        public CombatNative.Event? Back;
        public ulong BackAt;
    }

    /// <summary>Every this many listener calls a downed player who is not back yet is looked for: one who is not in the game
    /// any more (left while down) is forgotten. One who stays down, however long, is kept.</summary>
    internal const ulong PresenceEvery = 24;

    /// <summary>A Players.Revive that sent no RevivedPlayerEvent within this many listener calls (the player stood up
    /// first, or the program stood down) is forgotten.</summary>
    internal const ulong KilnReviveFor = 2 * PlayerGaveUpEvent.WindowSteps;

    private readonly Dictionary<uint, Downed> _downed = new();
    // (player, the reviver Kiln named: 0 for none) -> the listener call Kiln's revive started
    private readonly Dictionary<(uint Player, uint Reviver), ulong> _kilnRevives = new();

    internal int Count => _downed.Count + _kilnRevives.Count;

    /// <summary>A player went down at listener call <paramref name="now"/>. A decision still waiting for its window (the
    /// player is down again within it) is made at once and returned: a give-up or a heal.</summary>
    public KilnEvent? OnDowned(in CombatNative.Event e, ulong now)
    {
        KilnEvent? decided = null;
        if (_downed.TryGetValue(e.Target, out var d) && d is { Revived: false, Back: { } back })
            decided = Decide(d, in back);
        _downed[e.Target] = new Downed { DownedStep = e.Step, NextLook = now + PresenceEvery };
        return decided;
    }

    private static KilnEvent Decide(Downed d, in CombatNative.Event back) =>
        d.Teleported || d.Respawning ? new PlayerGaveUpEvent(back, d.DownedStep) : new PlayerRevivedEvent(back, PlayerReviveKind.Heal);

    /// <summary>Kiln started a Players.Revive of <paramref name="player"/> naming <paramref name="reviver"/> (0: none) at
    /// listener call <paramref name="now"/>: a RevivedPlayerEvent for that pair that follows is Kiln's.</summary>
    public void OnKilnRevive(uint player, uint reviver, ulong now) => _kilnRevives[(player, reviver)] = now;

    /// <summary>A revive of the player by <paramref name="reviver"/> (0: none) was reported (REVIVED) at listener call
    /// <paramref name="now"/>: which kind it is. A downed player back or about to be is not a give-up or a heal.</summary>
    public PlayerReviveKind OnRevived(uint player, uint reviver, ulong now)
    {
        var kind = _kilnRevives.TryGetValue((player, reviver), out var at) && now - at <= KilnReviveFor
            ? PlayerReviveKind.KilnRevive
            : PlayerReviveKind.Revive;
        if (_kilnRevives.Count != 0)
        {
            List<(uint, uint)>? mine = null;
            foreach (var key in _kilnRevives.Keys)
                if (key.Player == player) (mine ??= []).Add(key);
            if (mine is not null)
                foreach (var key in mine) _kilnRevives.Remove(key);  // the others of this player stood down
        }
        if (_downed.TryGetValue(player, out var d))
        {
            if (d.Back is not null) _downed.Remove(player);
            else d.Revived = true;
        }
        return kind;
    }

    /// <summary>The game is teleporting the player (kiln.gameplay's TeleportEvent): for a downed player, the respawn's move
    /// to their altar or bed, while they are down or in the window after.</summary>
    public void OnTeleport(uint player)
    {
        if (_downed.TryGetValue(player, out var d) && !d.Revived) d.Teleported = true;
    }

    /// <summary>The player's Dead state cleared at listener call <paramref name="now"/>. <paramref name="respawning"/> reads
    /// whether the game's respawn sequence runs for them now; it is asked only for a player Kiln watches.</summary>
    public void OnBack(in CombatNative.Event e, ulong now, Func<uint, bool> respawning)
    {
        if (!_downed.TryGetValue(e.Target, out var d)) return;  // not seen going down: nothing to tell
        if (d.Revived)
        {
            _downed.Remove(e.Target);
            return;
        }
        d.Back = e;
        d.BackAt = now;
        d.Respawning |= respawning(e.Target);
    }

    /// <summary>The decisions whose window ended by listener call <paramref name="now"/>: a give-up
    /// (<see cref="PlayerGaveUpEvent"/>) or a heal (<see cref="PlayerRevivedEvent"/>, kind Heal). In the window
    /// <paramref name="respawning"/> is read for each player back; <paramref name="present"/> says whether a player who is
    /// still down is in the game (null: not asked). Also forgets Kiln revives that sent nothing.</summary>
    public List<KilnEvent>? Due(ulong now, Func<uint, bool>? respawning = null, Func<uint, bool>? present = null)
    {
        if (_kilnRevives.Count != 0)
        {
            List<(uint, uint)>? old = null;
            foreach (var (key, at) in _kilnRevives)
                if (now - at > KilnReviveFor) (old ??= []).Add(key);
            if (old is not null)
                foreach (var key in old) _kilnRevives.Remove(key);
        }
        if (_downed.Count == 0) return null;
        List<KilnEvent>? due = null;
        List<uint>? drop = null;
        foreach (var (player, d) in _downed)
        {
            if (d.Back is { } back)
            {
                if (!d.Respawning && respawning is not null && respawning(player)) d.Respawning = true;
                if (now - d.BackAt >= (ulong)PlayerGaveUpEvent.WindowSteps)
                {
                    (due ??= []).Add(Decide(d, in back));
                    (drop ??= []).Add(player);
                }
            }
            else if (present is not null && now >= d.NextLook)
            {
                d.NextLook = now + PresenceEvery;
                if (!present(player)) (drop ??= []).Add(player);
            }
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
