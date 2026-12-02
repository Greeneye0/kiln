// SPDX-License-Identifier: MIT
using Xunit;

namespace Kiln.BlockTests;

public sealed class SpeedGaitTests
{
    private static readonly IReadOnlyDictionary<string, uint> States = new Dictionary<string, uint>
    {
        ["Idle"] = 11, ["Walk"] = 12, ["trot"] = 13, ["Run"] = 14, ["Sprint"] = 15,
    };

    private static readonly AnimationGaitBlock[] Bands =
    [
        new("Walk", 1, .75), new("trot", 2.5, 2), new("Run", 4, 3.5), new("Sprint", 6, 5.5),
    ];

    private static BlockContext Context() => new(new ModBlocks("speed-gaits-test", 1), "creature horse");

    [Fact]
    public void Slow_ramp_selects_each_gait_once_and_uses_the_separate_exit_threshold()
    {
        var profile = SpeedGaits.Resolve(Context(), Bands, States)!;
        var selection = new SpeedGaitSelection(profile);
        var speed = Enumerable.Range(0, 81).Select(i => i * .1).ToArray();
        var ascent = speed.Select(selection.Observe).DistinctAdjacent().ToArray();
        Assert.Equal(new uint[] { 11, 12, 13, 14, 15 }, ascent);

        var descent = speed.Reverse().Select(selection.Observe).DistinctAdjacent().ToArray();
        Assert.Equal(new uint[] { 15, 14, 13, 12, 11 }, descent);
        Assert.Equal(15U, selection.Observe(6));
        Assert.Equal(15U, selection.Observe(5.5));
        Assert.Equal(14U, selection.Observe(5.49));
        Assert.Equal(14U, selection.Observe(5.99));
        Assert.Equal(15U, selection.Observe(6));
    }

    [Fact]
    public void Rejects_out_of_order_thresholds_and_states_absent_from_the_actual_graph()
    {
        var ctx = Context();
        var wrongThreshold = new[] { Bands[0], Bands[1] with { LeaveBelow = .5 } };
        var bad = Assert.Throws<BlockError>(() => SpeedGaits.Resolve(ctx, wrongThreshold, States));
        Assert.Equal("animation.gaits[1].leaveBelow", bad.Field);

        var missing = new[] { Bands[0], Bands[1] with { State = "no-such-state" } };
        bad = Assert.Throws<BlockError>(() => SpeedGaits.Resolve(ctx, missing, States));
        Assert.Equal("animation.gaits[1].state", bad.Field);
    }

    [Fact]
    public void Speed_sampling_uses_horizontal_distance_and_rejects_gaps_or_identity_changes()
    {
        var track = new GroundSpeedSample();
        var body = new ControlBodyKey(4, 9, new EntityId(27));
        Assert.Null(track.Measure(body, 1, 100, 3, new WorldPosition(100, 1, 200)));
        Assert.Equal(10, track.Measure(body, 1, 101, 3, new WorldPosition(100.3, 901, 200.4))!.Value, 10);
        Assert.Null(track.Measure(body, 1, 103, 3, new WorldPosition(120, 1, 200.4)));
        Assert.Null(track.Measure(body, 2, 104, 3, new WorldPosition(121, 1, 200.4)));
        Assert.Null(track.Measure(body with { BodyGeneration = 10 }, 2, 105, 3, new WorldPosition(90, 1, 300)));
        Assert.Null(track.Measure(body with { BodyGeneration = 10 }, 2, 106, 0, new WorldPosition(91, 1, 300)));
    }

    [Fact]
    public void Speed_weights_motion_by_elapsed_game_time_across_batched_steps()
    {
        var sample = new GroundSpeedSample();
        var body = new ControlBodyKey(4, 9, new EntityId(27));
        Assert.Null(sample.Measure(body, 1, 1, 1, new WorldPosition(0, 0, 0)));
        Assert.Equal(6, sample.Measure(body, 1, 2, 1, new WorldPosition(.1, 0, 0))!.Value, 10);
        Assert.Equal(3, sample.Measure(body, 1, 3, 3, new WorldPosition(.2, 0, 0))!.Value, 10);

        // An old interval is included only as far as it overlaps the last 12 game ticks.
        Assert.Equal(4.0 / 3, sample.Measure(body, 1, 4, 10, new WorldPosition(.4, 0, 0))!.Value, 10);
        Assert.Null(sample.Measure(body, 2, 5, 1, new WorldPosition(100, 0, 0)));
        Assert.Equal(6, sample.Measure(body, 2, 6, 1, new WorldPosition(100.1, 0, 0))!.Value, 10);
    }
}

internal static class SpeedGaitTestEnumerable
{
    internal static IEnumerable<uint> DistinctAdjacent(this IEnumerable<uint> values)
    {
        uint? previous = null;
        foreach (var value in values)
        {
            if (value == previous) continue;
            previous = value;
            yield return value;
        }
    }
}
