// SPDX-License-Identifier: MIT
// A game hosting its world predicts its own player: it runs ahead of the server's states and replays ("rolls back") when
// one arrives for a tick it already ran. A character that fell out of that prediction is drawn from server states alone, so
// every late or merged server step shows as jitter until the world is joined again (the owner's session of 2026-12-22).
// Kiln says so once in kiln.log, and once when the player is predicted again. It only reads; nothing in the game changes.
//
// Few rollbacks alone are no fault. 2547 recorded minutes of players hosting their world (tick-stats.jsonl of their
// reports): at 45 client steps/s and more a healthy game has 12-60 rollbacks/s, but at 17-28 frames/s only 0-10
// (likely because each frame's state is newer there than anything the game ran), and one at exactly 60 goes down to 12.
// Nor is a cheap prediction step alone: some healthy minutes cost a third of others. Out of the prediction it is both at
// once, next to the same player's own healthy numbers: 0-4.6 rollbacks/s instead of 35-58, 0.07 ms a step instead of 0.31.
// Rollbacks without the cost say nothing either way: something else can be predicted while the player is not (the same
// day: 25.7 rollbacks/s at 0.06 ms a step).
using System.Globalization;
using System.Runtime.InteropServices;

namespace Kiln.Host;

/// <summary>The rule: the rates of one check of a few seconds in, a line or nothing out. Pure.</summary>
internal sealed class PredictionRule(PredictionHistory history)
{
    /// <summary>A check is bad when the prediction world steps at about the clock's rate (no replays on top) with almost no
    /// rollbacks, and its steps cost less than <see cref="LostCost"/> of what they cost this player while predicted. With
    /// many rollbacks at that low cost it is neither bad nor good, and teaches nothing about the player's cost.</summary>
    public const double LostStepsMin = 50, LostStepsMax = 75, LostRollbacks = 10, BackRollbacks = 20, LostCost = 0.5;
    /// <summary>Below these steps per second of the hosted server world or of the client world (which steps once a frame,
    /// 60 a second at most) few rollbacks are normal: such a check tells nothing.</summary>
    public const double ServerStepsMin = 40, ClientStepsMin = 45;
    /// <summary>Two minutes of bad checks, so a run of them holds a whole minute of tick-stats: none of the recorded healthy
    /// minutes looks like that. The line says since when, so nothing is lost by the wait.</summary>
    public const int LostChecks = 24, BackChecks = 2;

    /// <summary>One check: its end (local time) and length, the rates per second, the mean time of a prediction step, and what
    /// was seen at its end of the longest recent gap between server steps. <c>Quiet</c>: nothing can be told from it (no
    /// living local player, or one that just appeared, respawned or teleported). <c>Teleport</c>, on a quiet check: when the
    /// teleport happened that made it quiet, if one did.</summary>
    public readonly record struct Check(DateTime End, double Seconds, double Steps, double Rollbacks, double StepMs, double Server,
        double Client, bool Quiet, float GapMs = 0, float GapAgeMs = 0, DateTime? Teleport = null);

    public readonly record struct Line(bool Warning, string Text);

    private int _lost, _back;
    private bool _out, _about;  // _about: _since is a teleport's time, not the first bad check's
    private DateTime _since;
    private DateTime? _teleport;  // made the last quiet time, and no check since showed the player predicted
    private double _healthyRollbacks, _healthyMs;  // of this player in this world, the last half minute or so; 0: not seen yet
    private string _around = "";  // as it was at the first bad check of the row

    public Line? Step(in Check c)
    {
        var inv = CultureInfo.InvariantCulture;
        if (c.Quiet)
        {
            _lost = _back = 0;
            _teleport = c.Teleport;
            return null;
        }
        // a slow moment of the server or the game (or its pause menu): neither a bad check nor a good one
        if (c.Server < ServerStepsMin || c.Client < ClientStepsMin) return null;
        var cheap = c.StepMs < LostCost * _healthyMs;  // never, while this player was not seen predicted
        if (!cheap) _teleport = null;  // predicted at this check: a teleport before it is not where a loss began
        if (c.Rollbacks >= BackRollbacks)
        {
            if (cheap) return null;  // rollbacks of something else: the player's own steps cost far more
            _lost = 0;
            var weight = _healthyMs > 0 ? 0.2 : 1;
            _healthyRollbacks += weight * (c.Rollbacks - _healthyRollbacks);
            _healthyMs += weight * (c.StepMs - _healthyMs);
            if (!_out || ++_back < BackChecks) return null;
            _out = false;
            _back = 0;
            return new Line(false, string.Create(inv,
                $"prediction: the local player is predicted again after {(c.End - _since).TotalSeconds:F0} s ({c.Rollbacks:F1} rollbacks/s, {c.StepMs:F2} ms a step)"));
        }
        if (c.Rollbacks >= LostRollbacks) return null;  // in between: changes nothing
        _back = 0;
        // never seen predicted: no numbers of this player to hold it against
        if (c.Steps is < LostStepsMin or > LostStepsMax || !cheap)
        {
            _lost = 0;
            return null;
        }
        if (_out) return null;  // said already
        if (++_lost == 1)
        {
            // the check after a teleport starts half a minute late: the loss is from the teleport itself
            _about = _teleport is not null;
            _since = _teleport ?? c.End - TimeSpan.FromSeconds(c.Seconds);
            var gap = c.GapMs > 0
                ? string.Create(inv, $"longest server gap {c.GapMs:F0} ms at {c.End - TimeSpan.FromMilliseconds(c.GapAgeMs):HH:mm:ss}")
                : "no server gap measured";
            _around = string.Create(inv, $"{gap}, server {c.Server:F1} steps/s; last seen: {history.Describe()}");
        }
        if (_lost < LostChecks) return null;
        _out = true;
        return new Line(true, string.Create(inv,
            $"prediction: the local player seems to be out of the game's prediction since {(_about ? "about " : "")}{_since:HH:mm:ss} ({c.Rollbacks:F1} rollbacks/s, " +
            $"{_healthyRollbacks:F1} before; {c.StepMs:F2} ms a step, {_healthyMs:F2} before). If movement jitters, leave the world and " +
            $"join it again, or restart the game. Around that time: {_around}."));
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
    /// <summary>At most one rollback-correction summary line per minute.</summary>
    public const long CorrectionWindowMs = 60_000;
    /// <summary>Correction distance threshold (metres) matched by native tick_corrections.h.</summary>
    public const float CorrectionThresholdM = 0.25f;

    /// <summary>The core's counters since boot (steps, rollbacks, the prediction steps' time) and the longest server gap of
    /// the last minute.</summary>
    public readonly record struct Counters(ulong Server, ulong Client, ulong Prediction, ulong Rollbacks, ulong PredictionNs,
        float GapMs, float GapAgeMs);

    /// <summary>Rollback corrections of the local player over <see cref="CorrectionThresholdM"/> since the last sample, with
    /// the longest server step in the half second before the largest correction and whose handler took most of it.</summary>
    public readonly record struct Corrections(uint Count, float MaxM, float ServerStepMs, float ServerGapMs,
        float HandlerMs, string Handler);

    /// <summary>The local player: entity 0 none; <c>Dead</c> null when its health cannot be read; <c>Teleports</c> the
    /// entity's teleport counter, null when it cannot be read.</summary>
    public readonly record struct Player(uint Entity, bool? Dead, byte? Teleports);

    private PredictionRule _rule = new(history);
    private uint _entity;
    private bool _dead;
    private byte? _teleports;
    private DateTime? _teleported;  // the teleport that started the latest quiet time; null when something else did
    private long _graceUntil, _fromMs;
    private Counters _from;
    private bool _based, _quiet;

    // One-minute rollback-correction window (at most one log line a minute).
    private long _corrWindowStartMs, _corrLastLogMs;
    private uint _corrCount;
    private float _corrMaxM, _corrStepMs, _corrGapMs, _corrHandlerMs;
    private string _corrHandler = "";

    /// <summary>A new world.</summary>
    public void Reset()
    {
        history.Clear();
        _rule = new(history);
        _entity = 0;
        _dead = false;
        _teleports = null;
        _teleported = null;
        _graceUntil = 0;
        _based = false;
        _corrWindowStartMs = 0;
        _corrLastLogMs = 0;
        ClearCorrections();
    }

    public PredictionRule.Line? Sample(long ms, DateTime now, in Counters c, in Player p) =>
        Sample(ms, now, in c, in p, default, out _);

    public PredictionRule.Line? Sample(long ms, DateTime now, in Counters c, in Player p, in Corrections corrections,
        out PredictionRule.Line? correctionLine)
    {
        var quiet = Look(ms, now, in p, out var skipCorrections);
        correctionLine = UpdateCorrections(ms, skipCorrections, in corrections);
        _quiet |= quiet;
        if (!_based)
        {
            (_from, _fromMs, _based, _quiet) = (c, ms, true, quiet);
            return null;
        }
        var seconds = (ms - _fromMs) / 1000.0;
        if (seconds < CheckSeconds) return null;
        var steps = c.Prediction - _from.Prediction;
        var check = new PredictionRule.Check(now, seconds, steps / seconds, (c.Rollbacks - _from.Rollbacks) / seconds,
            steps == 0 ? 0 : (c.PredictionNs - _from.PredictionNs) / 1e6 / steps,
            (c.Server - _from.Server) / seconds, (c.Client - _from.Client) / seconds,
            // a check this long means the server world stood still for a while (nothing sampled): not a check of play
            _quiet || seconds > 3 * CheckSeconds, c.GapMs, c.GapAgeMs,
            // the last quiet check ends a check's length or so after the quiet time; a later quiet one is not the teleport's
            ms < _graceUntil + 2 * (long)(CheckSeconds * 1000) ? _teleported : null);
        (_from, _fromMs, _quiet) = (c, ms, quiet);
        return _rule.Step(in check);
    }

    /// <summary>When the hosted world closes: writes any pending correction summary (short sessions under a minute) while
    /// still obeying the at-most-once-a-minute cap.</summary>
    public PredictionRule.Line? FlushCorrections(long ms, in Corrections final = default)
    {
        if (_entity != 0 && !_dead && final.Count > 0 && float.IsFinite(final.MaxM))
            AccumulateCorrection(ms, in final);
        if (_corrCount == 0) return null;
        if (_corrLastLogMs != 0 && ms - _corrLastLogMs < CorrectionWindowMs)
        {
            ClearCorrections();
            return null;
        }
        var seconds = _corrWindowStartMs > 0 ? Math.Max(1, (int)Math.Round((ms - _corrWindowStartMs) / 1000.0)) : 1;
        var line = FormatCorrections(seconds);
        _corrLastLogMs = ms;
        _corrWindowStartMs = ms;
        ClearCorrections();
        return line;
    }

    private void AccumulateCorrection(long ms, in Corrections c)
    {
        if (_corrWindowStartMs == 0) _corrWindowStartMs = ms;
        _corrCount += c.Count;
        if (c.MaxM > _corrMaxM)
        {
            _corrMaxM = c.MaxM;
            _corrStepMs = float.IsFinite(c.ServerStepMs) && c.ServerStepMs > 0 ? c.ServerStepMs : 0;
            _corrGapMs = float.IsFinite(c.ServerGapMs) && c.ServerGapMs > 0 ? c.ServerGapMs : 0;
            _corrHandlerMs = float.IsFinite(c.HandlerMs) && c.HandlerMs > 0 ? c.HandlerMs : 0;
            _corrHandler = c.Handler ?? "";
        }
    }

    private PredictionRule.Line? UpdateCorrections(long ms, bool skipSample, in Corrections c)
    {
        if (!skipSample)
        {
            if (_corrWindowStartMs == 0) _corrWindowStartMs = ms;
            if (c.Count > 0 && float.IsFinite(c.MaxM)) AccumulateCorrection(ms, in c);
        }
        if (_corrWindowStartMs == 0 || ms - _corrWindowStartMs < CorrectionWindowMs) return null;
        if (_corrCount == 0)
        {
            _corrWindowStartMs = ms;
            return null;
        }
        if (_corrLastLogMs != 0 && ms - _corrLastLogMs < CorrectionWindowMs) return null;
        var seconds = Math.Max(1, (int)Math.Round((ms - _corrWindowStartMs) / 1000.0));
        var line = FormatCorrections(seconds);
        _corrLastLogMs = ms;
        _corrWindowStartMs = ms;
        ClearCorrections();
        return line;
    }

    private PredictionRule.Line FormatCorrections(int seconds)
    {
        var inv = CultureInfo.InvariantCulture;
        var noun = _corrCount == 1 ? "correction" : "corrections";
        var gapNote = _corrGapMs > _corrStepMs + 16f
            ? string.Create(inv, $"; server gap {_corrGapMs:F0} ms")
            : "";
        string stepPart;
        if (_corrStepMs > 0)
        {
            stepPart = !string.IsNullOrEmpty(_corrHandler)
                ? string.Create(inv, $"longest server step in the 0.5 s before: {_corrStepMs:F0} ms, {_corrHandlerMs:F0} ms in {_corrHandler}{gapNote}")
                : string.Create(inv, $"longest server step in the 0.5 s before: {_corrStepMs:F0} ms{gapNote}");
        }
        else
        {
            stepPart = "no server step ended in the 0.5 s before";
        }
        return new PredictionRule.Line(false, string.Create(inv,
            $"prediction: {_corrCount} {noun} over {CorrectionThresholdM:F2} m in {seconds} s (largest {_corrMaxM:F2} m; {stepPart})"));
    }

    private void ClearCorrections()
    {
        _corrCount = 0;
        _corrMaxM = _corrStepMs = _corrGapMs = _corrHandlerMs = 0;
        _corrHandler = "";
    }

    // True while nothing can be told from the player. `skipCorrections` is true only while the player is missing/dead
    // or on the single sample where the entity appeared, respawned, or teleported (native TeleportCount already filters
    // exact teleport ticks).
    private bool Look(long ms, DateTime now, in Player p, out bool skipCorrections)
    {
        skipCorrections = false;
        if (p.Entity == 0)
        {
            _entity = 0;
            skipCorrections = true;
            return true;
        }
        if (p.Entity != _entity)
        {
            (_entity, _dead, _teleports, _graceUntil) = (p.Entity, p.Dead == true, p.Teleports, ms + GraceMs);
            _teleported = null;
            skipCorrections = true;
            return true;
        }
        if (p.Dead is { } dead)
        {
            if (_dead && !dead)
            {
                history.Note(HistoryKind.Respawn, null, now);
                _graceUntil = ms + GraceMs;
                _teleported = null;
                skipCorrections = true;
            }
            _dead = dead;
        }
        if (p.Teleports is { } teleports)
        {
            if (_teleports is { } before && before != teleports)
            {
                history.Note(HistoryKind.Teleport, null, now);
                _graceUntil = ms + GraceMs;
                _teleported = now;
                skipCorrections = true;
            }
            _teleports = teleports;
        }
        if (p.Dead != false) skipCorrections = true;
        return p.Dead != false || ms < _graceUntil;  // unknown health counts as dead: better silent than wrong
    }
}

/// <summary>kiln.internal.tickstats.host v3's prediction_state record (native/core/src/tickstats_internal.h).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct PredictionStateNative
{
    public uint Size, Reserved;
    public ulong ServerSteps, ClientSteps, PredictionSteps, Rollbacks, PredictionNs;
    public float GapMaxMs, GapAgeMs;
}

/// <summary>kiln.internal.tickstats.host v5's prediction_corrections record (native/core/src/tickstats_internal.h).</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct PredictionCorrectionsNative
{
    public uint Size, Count;
    public float MaxM, ServerStepMs, ServerGapMs, HandlerMs;
    public uint HandlerLen, Reserved;
    public fixed byte Handler[64];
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
