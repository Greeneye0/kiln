// SPDX-License-Identifier: MIT
namespace Kiln;

/// <summary>A gait on an authored animation graph, selected from measured horizontal speed.</summary>
/// <param name="State">The case-sensitive state name on the cooked graph.</param>
/// <param name="EnterAt">Select this gait at this speed or faster, in metres per second.</param>
/// <param name="LeaveBelow">On a decrease, leave this gait below this speed in metres per second.</param>
public sealed record AnimationGaitBlock(string State, double EnterAt, double LeaveBelow);

internal sealed record GaitProfile(
    uint Idle,
    (uint State, double EnterAt, double LeaveBelow)[] Bands,
    uint? TurnLeft = null,
    uint? TurnRight = null);

internal static class SpeedGaits
{
    internal static void Validate(BlockContext ctx, IReadOnlyList<AnimationGaitBlock>? bands, string path)
    {
        if (bands == null) return;
        var names = new HashSet<string>(StringComparer.Ordinal) { "Idle" };
        double enter = 0, leave = 0;
        for (var i = 0; i < bands.Count; i++)
        {
            var band = bands[i];
            var at = $"{path}[{i}]";
            if (band == null || string.IsNullOrWhiteSpace(band.State) || !names.Add(band.State))
                throw new BlockError(ctx.Block, $"{at}.state", "a distinct moving state; Idle is selected below the first gait");
            if (!double.IsFinite(band.EnterAt) || band.EnterAt <= enter)
                throw new BlockError(ctx.Block, $"{at}.enterAt", "positive and increasing in metres per second");
            if (!double.IsFinite(band.LeaveBelow) || band.LeaveBelow <= leave || band.LeaveBelow >= band.EnterAt)
                throw new BlockError(ctx.Block, $"{at}.leaveBelow", "positive and increasing, below this gait's enterAt");
            enter = band.EnterAt;
            leave = band.LeaveBelow;
        }
    }

    internal static GaitProfile? Resolve(BlockContext ctx, IReadOnlyList<AnimationGaitBlock>? bands, IReadOnlyDictionary<string, uint> states)
    {
        if (bands is not { Count: > 0 }) return null;
        const string path = "animation.gaits";
        Validate(ctx, bands, path);
        if (!states.TryGetValue("Idle", out var idle) || idle == 0)
            throw new BlockError(ctx.Block, path, "the cooked graph needs a usable Idle state");
        var used = new HashSet<uint> { idle };
        var resolved = new (uint, double, double)[bands.Count];
        for (var i = 0; i < bands.Count; i++)
        {
            var band = bands[i];
            if (!states.TryGetValue(band.State, out var state) || state == 0)
                throw new BlockError(ctx.Block, $"{path}[{i}].state", $"'{band.State}' is absent from the cooked graph");
            if (!used.Add(state))
                throw new BlockError(ctx.Block, $"{path}[{i}].state", $"'{band.State}' shares its cooked state ID with Idle or an earlier gait");
            resolved[i] = (state, band.EnterAt, band.LeaveBelow);
        }
        uint? turnLeft = states.TryGetValue("turn_left", out var tl) && tl != 0 ? tl : null;
        uint? turnRight = states.TryGetValue("turn_right", out var tr) && tr != 0 ? tr : null;
        return new GaitProfile(idle, resolved, turnLeft, turnRight);
    }
}

internal sealed class SpeedGaitSelection(GaitProfile profile)
{
    internal const double TurnEnterDegPerSec = 18.0;
    internal const double TurnLeaveDegPerSec = 10.0;
    private int _index = -1;
    private int _turn;

    internal uint Observe(double metresPerSecond) => ObserveMotion(metresPerSecond, 0);

    internal uint ObserveMotion(double metresPerSecond, double yawDegreesPerSecond)
    {
        while (_index < profile.Bands.Length - 1 && metresPerSecond >= profile.Bands[_index + 1].EnterAt) _index++;
        while (_index >= 0 && metresPerSecond < profile.Bands[_index].LeaveBelow) _index--;
        if (_index >= 0)
        {
            _turn = 0;
            return profile.Bands[_index].State;
        }

        if (!double.IsFinite(yawDegreesPerSecond))
        {
            _turn = 0;
            return profile.Idle;
        }

        if (_turn > 0)
        {
            if (yawDegreesPerSecond < TurnLeaveDegPerSec) _turn = 0;
        }
        else if (_turn < 0)
        {
            if (yawDegreesPerSecond > -TurnLeaveDegPerSec) _turn = 0;
        }

        if (_turn == 0)
        {
            if (yawDegreesPerSecond >= TurnEnterDegPerSec && profile.TurnRight is not null) _turn = 1;
            else if (yawDegreesPerSecond <= -TurnEnterDegPerSec && profile.TurnLeft is not null) _turn = -1;
        }

        return _turn switch
        {
            > 0 when profile.TurnRight is { } right => right,
            < 0 when profile.TurnLeft is { } left => left,
            _ => profile.Idle,
        };
    }

    internal void Reset()
    {
        _index = -1;
        _turn = 0;
    }
}

internal sealed class GroundSpeedSample
{
    private const int WindowTicks = 12; // 200 ms in the game's 60 Hz clock.
    private const int YawWindowTicks = 6; // 100 ms in the game's 60 Hz clock for responsive turn-in-place triggers.
    private (ControlBodyKey Body, ulong Transition, ulong Step, WorldPosition Position, double YawDegrees)? _last;
    private readonly Queue<(double Distance, uint ClockDelta)> _intervals = new();
    private readonly Queue<(double DeltaYaw, uint ClockDelta)> _yawIntervals = new();
    private long _clockTicks, _yawClockTicks;
    private double _travel, _yawTravel;

    internal static double WrapSignedDegrees(double delta)
    {
        var wrapped = delta % 360.0;
        if (wrapped > 180.0) wrapped -= 360.0;
        else if (wrapped <= -180.0) wrapped += 360.0;
        return wrapped;
    }

    internal double? Measure(ControlBodyKey body, ulong transition, ulong step, uint clockDelta, WorldPosition position) =>
        MeasureMotion(body, transition, step, clockDelta, position, 0)?.Speed;

    internal (double Speed, double YawDegreesPerSecond)? MeasureMotion(
        ControlBodyKey body, ulong transition, ulong step, uint clockDelta, WorldPosition position, double yawDegrees)
    {
        if (!double.IsFinite(position.X) || !double.IsFinite(position.Y) || !double.IsFinite(position.Z) || !double.IsFinite(yawDegrees))
        {
            Reset();
            return null;
        }
        var previous = _last;
        if (previous is { } same && same.Body == body && same.Transition == transition && step <= same.Step) return null;
        _last = (body, transition, step, position, yawDegrees);
        if (previous is not { } prior || prior.Body != body || prior.Transition != transition || step - prior.Step != 1 || clockDelta == 0)
        {
            ClearWindow();
            return null;
        }
        var distance = double.Hypot(position.X - prior.Position.X, position.Z - prior.Position.Z);
        var deltaYaw = WrapSignedDegrees(yawDegrees - prior.YawDegrees);
        if (!double.IsFinite(_travel + distance) || !double.IsFinite(_yawTravel + deltaYaw))
        {
            ClearWindow();
            return null;
        }

        _intervals.Enqueue((distance, clockDelta));
        _clockTicks += clockDelta;
        _travel += distance;
        while (_intervals.TryPeek(out var interval) && _clockTicks - interval.ClockDelta >= WindowTicks)
        {
            _intervals.Dequeue();
            _clockTicks -= interval.ClockDelta;
            _travel -= interval.Distance;
        }

        _yawIntervals.Enqueue((deltaYaw, clockDelta));
        _yawClockTicks += clockDelta;
        _yawTravel += deltaYaw;
        while (_yawIntervals.TryPeek(out var yawInterval) && _yawClockTicks - yawInterval.ClockDelta >= YawWindowTicks)
        {
            _yawIntervals.Dequeue();
            _yawClockTicks -= yawInterval.ClockDelta;
            _yawTravel -= yawInterval.DeltaYaw;
        }

        // When the oldest interval straddles the time window, include only its in-window share.
        var excess = Math.Max(0, _clockTicks - WindowTicks);
        var oldest = _intervals.Peek();
        var covered = _travel - oldest.Distance * ((double)excess / oldest.ClockDelta);
        var speed = Math.Max(covered, 0) * (60.0 / (_clockTicks - excess));

        var yawExcess = Math.Max(0, _yawClockTicks - YawWindowTicks);
        var oldestYaw = _yawIntervals.Peek();
        var yawCovered = _yawTravel - oldestYaw.DeltaYaw * ((double)yawExcess / oldestYaw.ClockDelta);
        var yawRate = yawCovered * (60.0 / (_yawClockTicks - yawExcess));
        return double.IsFinite(speed) && double.IsFinite(yawRate) ? (speed, yawRate) : null;
    }

    internal void Reset()
    {
        _last = null;
        ClearWindow();
    }

    private void ClearWindow()
    {
        _intervals.Clear();
        _yawIntervals.Clear();
        _clockTicks = 0;
        _yawClockTicks = 0;
        _travel = 0;
        _yawTravel = 0;
    }
}
