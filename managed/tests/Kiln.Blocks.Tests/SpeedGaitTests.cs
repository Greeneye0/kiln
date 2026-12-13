// SPDX-License-Identifier: MIT
using System.Numerics;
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

    [Theory]
    [InlineData(11U)]
    [InlineData(12U)]
    public void Gait_names_cannot_alias_idle_or_each_other_in_the_cooked_graph(uint id)
    {
        var states = new Dictionary<string, uint>(States) { ["trot"] = id };
        var error = Assert.Throws<BlockError>(() => SpeedGaits.Resolve(Context(), Bands, states));
        Assert.Equal("animation.gaits[1].state", error.Field);
    }

    [Theory]
    [InlineData("states")]
    [InlineData("states[trot]")]
    [InlineData("states[trot].blend.clips")]
    public void Invalid_gait_clips_report_the_animation_field(string field)
    {
        var clip = field == "states[trot].blend.clips" ? new Clip { Blend = new BlendSpace { Clips = null! } } : null;
        var animation = new AnimationBlock
        {
            Clips = "horse.gltf", Idle = "Idle", Gaits = [new("trot", 1, .75)],
            States = field == "states" ? null! : new Dictionary<AnimState, Clip> { ["trot"] = clip! },
        };
        var error = Assert.Throws<BlockError>(() => Compiler.Lower(new ModBlocks("gait-test", 1), "horse", animation));
        Assert.Equal(field, error.Field);
    }

    [Theory]
    [InlineData("input", "blend.input")]
    [InlineData("clip", "blend.clips[1]")]
    [InlineData("both", "blend")]
    [InlineData("overflow", "blend.clips")]
    public void Blend_states_require_an_input_and_named_clips_at_finite_positions(string fault, string field)
    {
        var blend = new BlendSpace
        {
            Input = fault == "input" ? " " : "direction",
            Clips = new Dictionary<string, string> { ["0"] = "A", [fault == "overflow" ? "1e90" : "1"] = fault == "clip" ? null! : "B" },
        };
        var animation = new AnimationBlock
        {
            Clips = "horse.gltf", Idle = "Idle",
            States = new Dictionary<AnimState, Clip> { ["trot"] = new() { Name = fault == "both" ? "Trot" : null, Blend = blend } },
        };
        var error = Assert.Throws<BlockError>(() => Compiler.Lower(new ModBlocks("blend-test", 1), "horse", animation));
        Assert.Equal($"states[trot].{field}", error.Field);
    }

    [Theory]
    [InlineData(double.NaN, 0, "speed")]
    [InlineData(double.PositiveInfinity, 0, "speed")]
    [InlineData(double.MaxValue, 0, "speed")]
    [InlineData(double.Epsilon, 0, "speed")]
    [InlineData(1, double.NaN, "blendIn")]
    [InlineData(1, double.PositiveInfinity, "blendIn")]
    [InlineData(1, double.MaxValue, "blendIn")]
    public void Gaits_require_finite_clip_timing(double speed, double blendIn, string field)
    {
        var animation = new AnimationBlock
        {
            Clips = "horse.gltf", Idle = "Idle", Gaits = [new("trot", 1, .75)],
            States = new Dictionary<AnimState, Clip> { ["trot"] = new("Trot") { Speed = speed, BlendIn = blendIn } },
        };
        var error = Assert.Throws<BlockError>(() => Compiler.Lower(new ModBlocks("gait-test", 1), "horse", animation));
        Assert.Equal($"states[trot].{field}", error.Field);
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

    [Fact]
    public void Turn_in_place_states_select_turn_left_and_turn_right_with_hysteresis_and_yield_to_movement()
    {
        var statesWithTurns = new Dictionary<string, uint>(States)
        {
            ["turn_left"] = 21,
            ["turn_right"] = 22,
        };
        var profile = SpeedGaits.Resolve(Context(), Bands, statesWithTurns)!;
        Assert.Equal(21U, profile.TurnLeft);
        Assert.Equal(22U, profile.TurnRight);

        var selection = new SpeedGaitSelection(profile);
        Assert.Equal(11U, selection.ObserveMotion(0, 0));
        Assert.Equal(11U, selection.ObserveMotion(0, 17.9));
        Assert.Equal(22U, selection.ObserveMotion(0, 18.0));  // enters turn_right
        Assert.Equal(22U, selection.ObserveMotion(0, 10.0));  // hysteresis holds turn_right
        Assert.Equal(11U, selection.ObserveMotion(0, 9.9));   // returns to Idle

        Assert.Equal(21U, selection.ObserveMotion(0, -18.0)); // enters turn_left
        Assert.Equal(21U, selection.ObserveMotion(0, -10.0)); // hysteresis holds turn_left
        Assert.Equal(22U, selection.ObserveMotion(0, 20.0));  // immediate reversal to turn_right

        // Moving into a linear gait overrides turn-in-place cleanly.
        Assert.Equal(12U, selection.ObserveMotion(1.0, 115.0));
        Assert.Equal(12U, selection.ObserveMotion(0.8, 115.0));
        // Stopping while still turning resumes turn_right.
        Assert.Equal(22U, selection.ObserveMotion(0.2, 115.0));

        // Graphs without turn_left/turn_right fall back cleanly to Idle.
        var plainProfile = SpeedGaits.Resolve(Context(), Bands, States)!;
        Assert.Null(plainProfile.TurnLeft);
        Assert.Null(plainProfile.TurnRight);
        var plainSelection = new SpeedGaitSelection(plainProfile);
        Assert.Equal(11U, plainSelection.ObserveMotion(0, 115.0));
        Assert.Equal(11U, plainSelection.ObserveMotion(0, -115.0));
    }

    [Fact]
    public void Yaw_sampling_handles_wraparound_and_six_tick_window()
    {
        var sample = new GroundSpeedSample();
        var body = new ControlBodyKey(4, 9, new EntityId(27));
        var pos = new WorldPosition(10, 0, 20);

        // Positive wrap across 360 -> 0 (turning right at 120 deg/s = 2 deg per 60 Hz tick).
        Assert.Null(sample.MeasureMotion(body, 1, 1, 1, pos, 358));
        var right = sample.MeasureMotion(body, 1, 2, 1, pos, 0)!.Value;
        Assert.Equal(0, right.Speed, 10);
        Assert.Equal(120, right.YawDegreesPerSecond, 8);

        // Batched ticks and straddling the 6-tick yaw window.
        var cont = sample.MeasureMotion(body, 1, 3, 3, pos, 6)!.Value;
        Assert.Equal(120, cont.YawDegreesPerSecond, 8);
        var straddle = sample.MeasureMotion(body, 1, 4, 4, pos, 10)!.Value;
        // Last 6 ticks: 2 ticks of the 3-tick interval (+4 deg) + 4 ticks (+4 deg) = +8 deg over 6 ticks = 80 deg/s.
        Assert.Equal(80, straddle.YawDegreesPerSecond, 8);

        // Negative wrap across 0 -> 360 (turning left at -180 deg/s = -3 deg per tick).
        sample.Reset();
        Assert.Null(sample.MeasureMotion(body, 1, 10, 1, pos, 2));
        var left = sample.MeasureMotion(body, 1, 11, 1, pos, 359)!.Value;
        Assert.Equal(-180, left.YawDegreesPerSecond, 8);
    }

    [Fact]
    public void Entity_transform_yaw_sign_matches_turn_left_and_turn_right_across_north_wraparound()
    {
        var statesWithTurns = new Dictionary<string, uint>(States)
        {
            ["turn_left"] = 21,
            ["turn_right"] = 22,
        };
        var profile = SpeedGaits.Resolve(Context(), Bands, statesWithTurns)!;
        var body = new ControlBodyKey(4, 9, new EntityId(27));
        var pos = new WorldPosition(10, 0, 20);

        static double TransformYaw(float yawRad) =>
            new EntityTransform(default, Quaternion.CreateFromAxisAngle(Vector3.UnitY, yawRad), Vector3.One).YawDegrees;

        // Turning LEFT (A key: CCW from above, facing North +Z -> West -X) decreases EntityTransform.YawDegrees across 0 -> 360.
        var sample = new GroundSpeedSample();
        var selection = new SpeedGaitSelection(profile);
        uint leftState = 0;
        for (ulong step = 1; step <= 8; step++)
        {
            // -2 deg per 60 Hz tick = -120 deg/s, crossing 0 -> 358 -> 356 ...
            var yawRad = (4f - 2f * step) * MathF.PI / 180f;
            if (sample.MeasureMotion(body, 1, step, 1, pos, TransformYaw(yawRad)) is { } motion)
                leftState = selection.ObserveMotion(motion.Speed, motion.YawDegreesPerSecond);
        }
        Assert.Equal(21U, leftState); // turn_left

        // Turning RIGHT (D key: CW from above, facing West-of-North -> East-of-North) increases EntityTransform.YawDegrees across 360 -> 0.
        sample.Reset();
        selection.Reset();
        uint rightState = 0;
        for (ulong step = 10; step <= 18; step++)
        {
            var yawRad = (-4f + 2f * (step - 10)) * MathF.PI / 180f;
            if (sample.MeasureMotion(body, 1, step, 1, pos, TransformYaw(yawRad)) is { } motion)
                rightState = selection.ObserveMotion(motion.Speed, motion.YawDegreesPerSecond);
        }
        Assert.Equal(22U, rightState); // turn_right
    }

    [Fact]
    public void Smooth_gait_and_turn_transitions_resist_chatter_handle_partial_turn_graphs_and_reset_cleanly()
    {
        var statesWithTurns = new Dictionary<string, uint>(States)
        {
            ["turn_left"] = 21,
            ["turn_right"] = 22,
        };
        var profile = SpeedGaits.Resolve(Context(), Bands, statesWithTurns)!;
        var selection = new SpeedGaitSelection(profile);

        // Oscillating inside the Walk hysteresis band [0.75, 1.0) after entering Walk must not chatter back to Idle.
        Assert.Equal(12U, selection.ObserveMotion(1.05, 0));
        foreach (var speed in new[] { 0.99, 0.80, 0.76, 0.95, 0.75 })
            Assert.Equal(12U, selection.ObserveMotion(speed, 45.0));

        // Non-finite yaw falls back to Idle when stationary and clears turn memory.
        Assert.Equal(22U, selection.ObserveMotion(0, 25.0));
        Assert.Equal(11U, selection.ObserveMotion(0, double.NaN));
        Assert.Equal(11U, selection.ObserveMotion(0, 12.0)); // turn memory cleared, below enter threshold

        // Reset clears both linear gait band and turn direction.
        Assert.Equal(15U, selection.ObserveMotion(7.0, 0));
        selection.Reset();
        Assert.Equal(11U, selection.ObserveMotion(0.8, 0));

        // Partial turn graphs (only turn_left or only turn_right) fall back cleanly to Idle in the missing direction.
        var leftOnly = new SpeedGaitSelection(SpeedGaits.Resolve(Context(), Bands,
            new Dictionary<string, uint>(States) { ["turn_left"] = 21 })!);
        Assert.Equal(21U, leftOnly.ObserveMotion(0, -25.0));
        Assert.Equal(11U, leftOnly.ObserveMotion(0, 25.0));

        var rightOnly = new SpeedGaitSelection(SpeedGaits.Resolve(Context(), Bands,
            new Dictionary<string, uint>(States) { ["turn_right"] = 22 })!);
        Assert.Equal(22U, rightOnly.ObserveMotion(0, 25.0));
        Assert.Equal(11U, rightOnly.ObserveMotion(0, -25.0));

        // WrapSignedDegrees and non-finite GroundSpeedSample inputs.
        Assert.Equal(180.0, GroundSpeedSample.WrapSignedDegrees(180.0), 10);
        Assert.Equal(180.0, GroundSpeedSample.WrapSignedDegrees(-180.0), 10);
        Assert.Equal(180.0, GroundSpeedSample.WrapSignedDegrees(540.0), 10);
        Assert.Equal(-90.0, GroundSpeedSample.WrapSignedDegrees(270.0), 10);
        Assert.Equal(0.0, GroundSpeedSample.WrapSignedDegrees(360.0), 10);

        var track = new GroundSpeedSample();
        var body = new ControlBodyKey(4, 9, new EntityId(27));
        Assert.Null(track.MeasureMotion(body, 1, 1, 1, new WorldPosition(0, 0, 0), 0));
        Assert.Null(track.MeasureMotion(body, 1, 2, 1, new WorldPosition(1, 0, 0), double.NaN));
        // Non-finite sample reset history, so next valid tick establishes a new baseline rather than computing a jump.
        Assert.Null(track.MeasureMotion(body, 1, 3, 1, new WorldPosition(100, 0, 0), 10));
        var recovered = track.MeasureMotion(body, 1, 4, 1, new WorldPosition(100.1, 0, 0), 11)!.Value;
        Assert.Equal(6.0, recovered.Speed, 8);
        Assert.Equal(60.0, recovered.YawDegreesPerSecond, 8);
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
