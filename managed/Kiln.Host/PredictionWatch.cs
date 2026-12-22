// SPDX-License-Identifier: MIT
// A game hosting its world predicts its own player: the game replays ("rolls back") for every server state it receives,
// tens of times a second. A character that fell out of that prediction is drawn from server states alone, so every late or
// merged server step shows as jitter until the world is joined again (the owner's session of 2026-12-22: 40-53
// rollbacks/s when healthy, 0-4.6 at about 60 steps/s once out). Kiln says so once in kiln.log, and once when the player is
// predicted again. It only reads; nothing in the game changes.
using System.Globalization;
using System.Runtime.InteropServices;

namespace Kiln.Host;

/// <summary>The rule: the rates of one check of a few seconds in, a line or nothing out. Pure.</summary>
internal sealed class PredictionRule(PredictionHistory history)
{
    /// <summary>A check is bad when the prediction world steps at about the server's rate (no replays on top) with almost no
    /// rollbacks, while the server world runs well enough and the client world steps.</summary>
    public const double LostStepsMin = 50, LostStepsMax = 75, LostRollbacks = 10, BackRollbacks = 20, ServerStepsMin = 40;
    public const int LostChecks = 3, BackChecks = 2;

    /// <summary>One check: its end (local time) and length, the rates per second, and what was seen at its end of the
    /// longest recent gap between server steps. <c>Quiet</c>: nothing can be told from it (no living local player, or one
    /// that just appeared, respawned or teleported).</summary>
    public readonly record struct Check(DateTime End, double Seconds, double Steps, double Rollbacks, double Server,
        bool ClientStepping, bool Quiet, float GapMs = 0, float GapAgeMs = 0);

    public readonly record struct Line(bool Warning, string Text);

    private int _lost, _back;
    private bool _out;
    private DateTime _since;
    private string _before = "";  // as it was at the first bad check of the row

    public Line? Step(in Check c)
    {
        var inv = CultureInfo.InvariantCulture;
        // a paused or struggling server world, or a client world that stands still, says nothing about the player
        if (c.Quiet || c.Server < ServerStepsMin || !c.ClientStepping)
        {
            _lost = _back = 0;
            return null;
        }
        if (c.Rollbacks >= BackRollbacks)
        {
            _lost = 0;
            if (!_out || ++_back < BackChecks) return null;
            _out = false;
            _back = 0;
            return new Line(false, string.Create(inv,
                $"prediction: the local player is predicted again after {(c.End - _since).TotalSeconds:F0} s ({c.Rollbacks:F1} rollbacks/s)"));
        }
        if (c.Rollbacks >= LostRollbacks) return null;  // in between: changes nothing
        _back = 0;
        if (c.Steps is < LostStepsMin or > LostStepsMax)
        {
            _lost = 0;
            return null;
        }
        if (_out) return null;  // said already
        if (++_lost == 1)
        {
            _since = c.End - TimeSpan.FromSeconds(c.Seconds);
            var gap = c.GapMs > 0
                ? string.Create(inv, $"longest server gap {c.GapMs:F0} ms at {c.End - TimeSpan.FromMilliseconds(c.GapAgeMs):HH:mm:ss}")
                : "no server gap measured";
            _before = string.Create(inv, $"{gap}, server {c.Server:F1} steps/s; last: {history.Describe()}");
        }
        if (_lost < LostChecks) return null;
        _out = true;
        return new Line(true, string.Create(inv,
            $"prediction: the local player seems to be out of the game's prediction since {_since:HH:mm:ss} ({c.Steps:F1} steps/s, " +
            $"{c.Rollbacks:F1} rollbacks/s; healthy is 40 or more). Movement may jitter; rejoining the world should clear it. " +
            $"Before it: {_before}."));
    }
}

/// <summary>Turns what Kiln.Host reads about once a second (the core's counters, the local player) into the rule's checks,
/// and keeps quiet while nothing can be told. Pure; one world's, on the server world's thread.</summary>
internal sealed class PredictionWatch(PredictionHistory history)
{
    public const int EverySteps = 60;  // the host reads about once a second
    public const double CheckSeconds = 5;
    /// <summary>After the local player's entity appears, respawns or teleports: the game loads there.</summary>
    public const long GraceMs = 30_000;

    /// <summary>The core's counters since boot and the longest server gap of the last minute.</summary>
    public readonly record struct Counters(ulong Server, ulong Client, ulong Prediction, ulong Rollbacks, float GapMs, float GapAgeMs);

    /// <summary>The local player: entity 0 none; <c>Dead</c> null when its health cannot be read; <c>Teleports</c> the
    /// entity's teleport counter, null when it cannot be read.</summary>
    public readonly record struct Player(uint Entity, bool? Dead, byte? Teleports);

    private PredictionRule _rule = new(history);
    private uint _entity;
    private bool _dead;
    private byte? _teleports;
    private long _graceUntil, _fromMs;
    private Counters _from;
    private bool _based, _quiet;

    /// <summary>A new world.</summary>
    public void Reset()
    {
        history.Clear();
        _rule = new(history);
        _entity = 0;
        _dead = false;
        _teleports = null;
        _graceUntil = 0;
        _based = false;
    }

    public PredictionRule.Line? Sample(long ms, DateTime now, in Counters c, in Player p)
    {
        var quiet = Look(ms, now, in p);
        _quiet |= quiet;
        if (!_based)
        {
            (_from, _fromMs, _based, _quiet) = (c, ms, true, quiet);
            return null;
        }
        var seconds = (ms - _fromMs) / 1000.0;
        if (seconds < CheckSeconds) return null;
        var check = new PredictionRule.Check(now, seconds,
            (c.Prediction - _from.Prediction) / seconds, (c.Rollbacks - _from.Rollbacks) / seconds,
            (c.Server - _from.Server) / seconds, c.Client > _from.Client,
            // a check this long means the server world stood still for a while (nothing sampled): not a check of play
            _quiet || seconds > 3 * CheckSeconds, c.GapMs, c.GapAgeMs);
        (_from, _fromMs, _quiet) = (c, ms, quiet);
        return _rule.Step(in check);
    }

    // True while nothing can be told from the player.
    private bool Look(long ms, DateTime now, in Player p)
    {
        if (p.Entity == 0)
        {
            _entity = 0;
            return true;
        }
        if (p.Entity != _entity)
        {
            (_entity, _dead, _teleports, _graceUntil) = (p.Entity, p.Dead == true, p.Teleports, ms + GraceMs);
            return true;
        }
        if (p.Dead is { } dead)
        {
            if (_dead && !dead)
            {
                history.Note(HistoryKind.Respawn, null, now);
                _graceUntil = ms + GraceMs;
            }
            _dead = dead;
        }
        if (p.Teleports is { } teleports)
        {
            if (_teleports is { } before && before != teleports)
            {
                history.Note(HistoryKind.Teleport, null, now);
                _graceUntil = ms + GraceMs;
            }
            _teleports = teleports;
        }
        return p.Dead != false || ms < _graceUntil;  // unknown health counts as dead: better silent than wrong
    }
}

/// <summary>kiln.internal.tickstats.host v3's prediction_state record (native/core/src/tickstats_internal.h).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct PredictionStateNative
{
    public uint Size, Reserved;
    public ulong ServerSteps, ClientSteps, PredictionSteps, Rollbacks;
    public float GapMaxMs, GapAgeMs;
}

/// <summary>The head of kiln.combat's table and its health record (native/core/abi/services/kiln_combat.h).</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct CombatHealthTable
{
    public uint Size, Version;
    public delegate* unmanaged[Cdecl]<uint, CombatHealthNative*, int> Health;
}

[StructLayout(LayoutKind.Sequential)]
internal struct CombatHealthNative
{
    public uint Size;
    public int Current, Max;
    public byte Dead, HasActor, Invulnerable, Reserved;
}
