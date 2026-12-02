// SPDX-License-Identifier: MIT
namespace Kiln;

/// <summary>A gait on an authored animation graph, selected from measured horizontal speed.</summary>
/// <param name="State">The case-sensitive state name on the cooked graph.</param>
/// <param name="EnterAt">Select this gait at this speed or faster, in metres per second.</param>
/// <param name="LeaveBelow">On a decrease, leave this gait below this speed in metres per second.</param>
public sealed record AnimationGaitBlock(string State, double EnterAt, double LeaveBelow);

internal sealed record GaitProfile(uint Idle, (uint State, double EnterAt, double LeaveBelow)[] Bands);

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
        var resolved = new (uint, double, double)[bands.Count];
        for (var i = 0; i < bands.Count; i++)
        {
            var band = bands[i];
            if (!states.TryGetValue(band.State, out var state) || state == 0)
                throw new BlockError(ctx.Block, $"{path}[{i}].state", $"'{band.State}' is absent from the cooked graph");
            resolved[i] = (state, band.EnterAt, band.LeaveBelow);
        }
        return new GaitProfile(idle, resolved);
    }
}

internal sealed class SpeedGaitSelection(GaitProfile profile)
{
    private int _index = -1;

    internal uint Observe(double metresPerSecond)
    {
        while (_index < profile.Bands.Length - 1 && metresPerSecond >= profile.Bands[_index + 1].EnterAt) _index++;
        while (_index >= 0 && metresPerSecond < profile.Bands[_index].LeaveBelow) _index--;
        return _index < 0 ? profile.Idle : profile.Bands[_index].State;
    }

    internal void Reset() => _index = -1;
}

internal sealed class GroundSpeedSample
{
    private const int WindowTicks = 12; // 200 ms in the game's 60 Hz clock.
    private (ControlBodyKey Body, ulong Transition, ulong Step, WorldPosition Position)? _last;
    private readonly Queue<(double Distance, uint ClockDelta)> _intervals = new();
    private long _clockTicks;
    private double _travel;

    internal double? Measure(ControlBodyKey body, ulong transition, ulong step, uint clockDelta, WorldPosition position)
    {
        if (!double.IsFinite(position.X) || !double.IsFinite(position.Y) || !double.IsFinite(position.Z))
        {
            Reset();
            return null;
        }
        var previous = _last;
        if (previous is { } same && same.Body == body && same.Transition == transition && step <= same.Step) return null;
        _last = (body, transition, step, position);
        if (previous is not { } prior || prior.Body != body || prior.Transition != transition || step - prior.Step != 1 || clockDelta == 0)
        {
            ClearWindow();
            return null;
        }
        var distance = double.Hypot(position.X - prior.Position.X, position.Z - prior.Position.Z);
        if (!double.IsFinite(_travel + distance))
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

        // When the oldest interval straddles the time window, include only its in-window share.
        var excess = Math.Max(0, _clockTicks - WindowTicks);
        var oldest = _intervals.Peek();
        var covered = _travel - oldest.Distance * ((double)excess / oldest.ClockDelta);
        var speed = Math.Max(covered, 0) * (60.0 / (_clockTicks - excess));
        return double.IsFinite(speed) ? speed : null;
    }

    internal void Reset()
    {
        _last = null;
        ClearWindow();
    }

    private void ClearWindow()
    {
        _intervals.Clear();
        _clockTicks = 0;
        _travel = 0;
    }
}
