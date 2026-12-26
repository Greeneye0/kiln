// SPDX-License-Identifier: MIT
// The inputs of a pose's blend: declared (DefinePlayerPose), set (SetPoseInput) and read back (PoseInputOf), and when a pose or a
// creature's sequence begins (AnimationStart), over a fake kiln.playeranim table that plays one sequence of one player and one of each creature.
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Kiln.TestKit;
using Xunit;
using Native = Kiln.PlayerAnimNative;

namespace Kiln.PlayerAnimTests;

public sealed unsafe class PoseInputTests
{
    private const string ModId = "sway-mod";
    private static readonly uint Side = Input(ModId, "side"), Ahead = Input(ModId, "ahead");
    private static readonly EntityId Rider = new(1), Horse = new(5000);

    private static ulong _session, _layout;
    private static uint _calls;
    private static long _clock;           // nanoseconds, what a ticket gets as its time
    private static bool _playing, _queue; // _queue: a request waits for the game's next step instead of playing at once
    private static Native.Ticket _active, _pending;
    private static int _numbersRc, _defineRc;
    private static string _report = "", _json = "";
    private static readonly Dictionary<uint, Native.Ticket> Creatures = []; // what each plays
    private static readonly List<(Native.Ticket Ticket, (uint, double)[] Numbers)> Sent = [];

    private static void LastIs(double side, double ahead) => Assert.Equal(new[] { (Side, side), (Ahead, ahead) }, Sent[^1].Numbers);

    private static uint Input(string mod, string name) => PlayerAnimStates.IdOf(PlayerAnimStates.Derive(mod, "input", name));

    [Fact]
    public void The_id_of_an_input_is_the_one_a_creatures_graph_would_have()
    {
        // tools/animcook: fnv_guid(derive("sway-mod", "input", "side"))
        Assert.Equal(PlayerAnimStates.GuidOf(ModId, "side"), PlayerAnimStates.Derive(ModId, "state", "side"));
        Assert.NotEqual(PlayerAnimStates.IdOf(PlayerAnimStates.GuidOf(ModId, "side")), Side);
        Assert.NotEqual(Side, Input("other", "side"));
    }

    [Fact]
    public void Inputs_come_with_the_first_step_of_the_pose_and_each_change_is_sent_at_once() => Run((kiln, mod) =>
    {
        var pose = kiln.As(mod, () =>
        {
            var request = PlayerAnimStates.RequestPose(Rider, "sway");
            Assert.True(request.Ok, request.Reason);
            Assert.Equal(0f, PlayerAnimStates.PoseInputOf(request.Lease!, "side"));
            Assert.True(PlayerAnimStates.SetPoseInput(request.Lease!, "side", 0.25f));
            Assert.True(PlayerAnimStates.SetPoseInput(request.Lease!, "ahead", -0.5f));
            return request.Lease!;
        });
        Assert.Empty(Sent);
        kiln.Step();
        Assert.Equal(_active, Assert.Single(Sent).Ticket);
        LastIs(0.25f, -0.5f);
        kiln.Step();
        kiln.Step();
        Assert.Single(Sent);
        Assert.Equal(AnimationPlaybackStatus.Playing, kiln.As(mod, () => pose.Status));

        kiln.As(mod, () =>
        {
            for (var i = 1; i <= 5; i++) Assert.True(PlayerAnimStates.SetPoseInput(pose, "side", i));
            Assert.Equal(6, Sent.Count);
            Assert.True(PlayerAnimStates.SetPoseInput(pose, "side", 5));
            Assert.Equal(6, Sent.Count);
            Assert.Equal(5f, PlayerAnimStates.PoseInputOf(pose, "side"));
        });
        LastIs(5f, -0.5f);
        Assert.Equal(1u, _calls);
    });

    [Fact]
    public void A_pose_that_comes_back_after_an_action_gets_its_inputs_again() => Run((kiln, mod) =>
    {
        var pose = kiln.As(mod, () => PlayerAnimStates.RequestPose(Rider, "sway").Lease!);
        kiln.As(mod, () => PlayerAnimStates.SetPoseInput(pose, "side", 0.25f));
        kiln.Step(2);
        var first = _active;
        _active = new(999, 1, 5); // the game plays a hit reaction
        kiln.Step(2);
        kiln.As(mod, () => Assert.True(PlayerAnimStates.SetPoseInput(pose, "side", 0.75f)));
        Assert.Single(Sent);
        _playing = false;
        _active = default;
        kiln.Step(2);
        Assert.NotEqual(first, _active);
        Assert.Equal(2, Sent.Count);
        Assert.Equal(_active, Sent[1].Ticket);
        LastIs(0.75f, 0f);
    });

    [Fact]
    public void Two_poses_keep_their_own_inputs() => Run((kiln, mod) =>
    {
        var (low, high) = kiln.As(mod, () =>
        {
            var a = PlayerAnimStates.RequestPose(Rider, "sway").Lease!;
            PlayerAnimStates.SetPoseInput(a, "side", 1);
            return (a, PlayerAnimStates.RequestPose(Rider, "sway", 5).Lease!);
        });
        kiln.As(mod, () => PlayerAnimStates.SetPoseInput(high, "side", 2));
        kiln.Step(2);
        Assert.Single(Sent);
        LastIs(2f, 0f);
        kiln.As(mod, () => ActorAnimations.Release(high));
        kiln.Step(2);
        LastIs(1f, 0f);
        Assert.Equal(1f, kiln.As(mod, () => PlayerAnimStates.PoseInputOf(low, "side")));
        Assert.Null(kiln.As(mod, () => PlayerAnimStates.PoseInputOf(high, "side")));
    });

    [Fact]
    public void What_cannot_be_set_says_so() => Run((kiln, mod) =>
    {
        var other = kiln.Load<ProbeMod>(new ModManifest("other"));
        var (pose, still) = kiln.As(mod, () => (PlayerAnimStates.RequestPose(Rider, "sway").Lease!, PlayerAnimStates.RequestPose(Rider, "plain").Lease!));
        kiln.Step(2);
        kiln.As(mod, () =>
        {
            Assert.Contains("\"sdie\"", Assert.Throws<ArgumentException>(() => PlayerAnimStates.SetPoseInput(pose, "sdie", 1)).Message);
            Assert.Throws<ArgumentException>(() => PlayerAnimStates.SetPoseInput(still, "side", 1));
            Assert.Null(PlayerAnimStates.PoseInputOf(pose, "sdie"));
            Assert.Null(PlayerAnimStates.PoseInputOf(still, "side"));
            Assert.False(PlayerAnimStates.SetPoseInput(pose, "side", float.NaN));
        });
        Assert.False(kiln.As(other, () => PlayerAnimStates.SetPoseInput(pose, "side", 1)));
        Assert.Null(kiln.As(other, () => PlayerAnimStates.PoseInputOf(pose, "side")));
        kiln.As(mod, () => ActorAnimations.Release(pose));
        Assert.False(kiln.As(mod, () => PlayerAnimStates.SetPoseInput(pose, "side", 1)));
        Assert.Empty(Sent);
    });

    [Fact]
    public void Without_the_inputs_the_pose_plays_on() => Run((kiln, mod) =>
    {
        _numbersRc = 3;
        var pose = kiln.As(mod, () => PlayerAnimStates.RequestPose(Rider, "sway").Lease!);
        kiln.As(mod, () => Assert.True(PlayerAnimStates.SetPoseInput(pose, "side", 1)));
        kiln.Step(2);
        Assert.False(kiln.As(mod, () => PlayerAnimStates.SetPoseInput(pose, "side", 2)));
        kiln.Step();
        Assert.Equal(AnimationPlaybackStatus.Playing, kiln.As(mod, () => pose.Status));
        Assert.Single(Sent);
    });

    [Theory]
    [InlineData(101)]
    [InlineData(103)]
    [InlineData(4)]
    public void An_input_that_cannot_be_sent_in_this_step_is_sent_in_the_next(int rc) => Run((kiln, mod) =>
    {
        var pose = kiln.As(mod, () => PlayerAnimStates.RequestPose(Rider, "sway").Lease!);
        kiln.Step(2);
        _numbersRc = rc;
        kiln.As(mod, () => Assert.True(PlayerAnimStates.SetPoseInput(pose, "side", 1)));
        _numbersRc = 0;
        Sent.Clear();
        kiln.Step();
        Assert.Single(Sent);
        LastIs(1f, 0f);
        _layout++; // on a horse: other components, the same player
        kiln.As(mod, () => Assert.True(PlayerAnimStates.SetPoseInput(pose, "side", 2)));
        Assert.Equal(2, Sent.Count);
    });

    [Fact]
    public void A_native_side_without_the_new_rows_plays_poses_as_before() => Run((kiln, mod) =>
    {
        var pose = kiln.As(mod, () => PlayerAnimStates.RequestPose(Rider, "sway"));
        Assert.True(pose.Ok, pose.Reason);
        kiln.Step(2);
        Assert.Equal(AnimationPlaybackStatus.Playing, kiln.As(mod, () => pose.Lease!.Status));
        Assert.Throws<ArgumentException>(() => kiln.As(mod, () => PlayerAnimStates.SetPoseInput(pose.Lease!, "side", 1)));
    }, size: (uint)sizeof(Native.Table) - 3 * (uint)sizeof(nint));

    [Fact]
    public void A_request_that_waits_for_an_action_of_the_games_says_so() => Run((kiln, mod) =>
    {
        const string waits = "the character is playing an action of the game's own; this starts when that ends";
        (_active, _playing) = (new(999, 1, 6), true); // the game's own action
        var (first, second) = kiln.As(mod, () =>
            (PlayerAnimStates.RequestPose(Rider, "sway").Lease!, PlayerAnimStates.RequestPose(Rider, "fall").Lease!));
        kiln.Step(3);
        kiln.As(mod, () =>
        {
            Assert.Equal((AnimationPlaybackStatus.Waiting, waits), (first.Status, first.Reason));
            // The other one waits for the first, not for the game.
            Assert.Equal((AnimationPlaybackStatus.Waiting, (string?)null), (second.Status, second.Reason));
        });

        (_active, _playing) = (default, false);
        kiln.Step(2);
        kiln.As(mod, () => Assert.Equal((AnimationPlaybackStatus.Playing, (string?)null), (first.Status, first.Reason)));

        _active = new(999, 2, 7); // the game cuts in while it plays, and it waits again
        _playing = true;
        kiln.Step(2);
        kiln.As(mod, () => Assert.Equal((AnimationPlaybackStatus.Waiting, waits), (first.Status, first.Reason)));

        kiln.As(mod, () =>
        {
            ActorAnimations.Release(first);
            Assert.Equal((AnimationPlaybackStatus.Released, (string?)null), (first.Status, first.Reason));
        });
        kiln.Step();
        kiln.As(mod, () => Assert.Equal((AnimationPlaybackStatus.Waiting, waits), (second.Status, second.Reason)));
    });

    [Fact]
    public void A_pose_that_plays_once_keeps_its_start_when_it_comes_back() => Run((kiln, mod) =>
    {
        _clock = 5_000_000_000;
        var pose = kiln.As(mod, () => PlayerAnimStates.RequestPose(Rider, "fall").Lease!);
        kiln.Step(3);
        Assert.Equal((_active, 1), (Assert.Single(Sent).Ticket, Sent[0].Numbers.Length));
        Assert.Equal((Native.StartNumber, 5.0), Sent[0].Numbers[0]);
        (_active, _clock) = (new(999, 1, 6), 9_000_000_000); // the game plays a hit reaction
        kiln.Step(2);
        (_playing, _active) = (false, default);
        kiln.Step(2);
        Assert.Equal(2, Sent.Count);
        Assert.Equal((_active, 9_000_000_000), (Sent[1].Ticket, _active.Time));
        Assert.Equal((Native.StartNumber, 5.0), Assert.Single(Sent[1].Numbers));
        Assert.Equal(AnimationPlaybackStatus.Playing, kiln.As(mod, () => pose.Status));
        // Asked for again, it is another one.
        kiln.As(mod, () =>
        {
            ActorAnimations.Release(pose);
            Assert.True(PlayerAnimStates.RequestPose(Rider, "fall").Ok);
        });
        kiln.Step(3);
        Assert.Equal((Native.StartNumber, 9.0), Assert.Single(Sent[^1].Numbers));
    });

    [Fact]
    public void A_start_nobody_saw_is_not_kept() => Run((kiln, mod) =>
    {
        (_clock, _queue) = (5_000_000_000, true);
        Assert.True(kiln.As(mod, () => PlayerAnimStates.RequestPose(Rider, "fall").Ok));
        kiln.Step();
        Assert.Equal((_pending, (Native.StartNumber, 5.0)), (Assert.Single(Sent).Ticket, Assert.Single(Sent[0].Numbers)));
        (_pending, _active, _playing) = (default, new(999, 1, 6), true); // an action of the game's was faster
        kiln.Step(2);
        (_playing, _active, _queue, _clock) = (false, default, false, 9_000_000_000);
        kiln.Step(2);
        Assert.Equal((_active, (Native.StartNumber, 9.0)), (Sent[^1].Ticket, Assert.Single(Sent[^1].Numbers)));
    });

    [Fact]
    public void A_timed_blend_gets_its_start_with_its_inputs() => Run((kiln, mod) =>
    {
        _clock = 2_500_000_000;
        var pose = kiln.As(mod, () => PlayerAnimStates.RequestPose(Rider, "swing").Lease!);
        kiln.Step(2);
        Assert.Equal(new[] { (Native.StartNumber, 2.5), (Side, 0.0), (Ahead, 0.0) }, Assert.Single(Sent).Numbers);
        _clock = 3_000_000_000;
        kiln.As(mod, () => Assert.True(PlayerAnimStates.SetPoseInput(pose, "ahead", 1)));
        Assert.Equal(new[] { (Native.StartNumber, 2.5), (Side, 0.0), (Ahead, 1.0) }, Sent[^1].Numbers);
        Assert.Equal(2, Sent.Count);
    });

    private static void LastStart(double seconds) => Assert.Equal((Native.StartNumber, seconds), Assert.Single(Sent[^1].Numbers));

    [Fact]
    public void A_pose_begins_where_the_mod_says() => Run((kiln, mod) =>
    {
        _clock = 10_000_000_000;
        var pose = kiln.As(mod, () =>
        {
            Assert.Equal(TimeSpan.FromSeconds(10), AnimationStart.Now.At);
            var request = PlayerAnimStates.RequestPoseFrom(Rider, "fall", AnimationStart.Ago(TimeSpan.FromSeconds(1.5)));
            Assert.True(request.Ok, request.Reason);
            Assert.Equal(TimeSpan.FromSeconds(8.5), ActorAnimations.StartOf(request.Lease!)!.Value.At);
            return request.Lease!;
        });
        _clock = 11_000_000_000; // the pose is only played now, and still began at 8.5
        kiln.Step(2);
        Assert.Single(Sent);
        LastStart(8.5);
        (_playing, _active) = (false, default);
        kiln.Step(2);
        Assert.Equal(2, Sent.Count);
        LastStart(8.5);

        kiln.As(mod, () =>
        {
            Assert.True(ActorAnimations.SetStart(pose, AnimationStart.In(TimeSpan.FromSeconds(0.25))));
            LastStart(11.25);
            Assert.True(ActorAnimations.SetStart(pose, default)); // now
            LastStart(11);
            Assert.Equal(new AnimationStart { At = TimeSpan.FromSeconds(11) }, ActorAnimations.StartOf(pose));
            Assert.Equal(4, Sent.Count);
        });
        Assert.Equal(2u, _calls);
        kiln.As(mod, () => ActorAnimations.Release(pose));
        Assert.Null(kiln.As(mod, () => ActorAnimations.StartOf(pose)));
        Assert.False(kiln.As(mod, () => ActorAnimations.SetStart(pose, default)));
    });

    [Fact]
    public void A_start_beyond_the_clock_stays_at_its_end() => Run((kiln, mod) =>
    {
        _clock = 10_000_000_000;
        kiln.As(mod, () =>
        {
            Assert.Equal(TimeSpan.MaxValue, AnimationStart.In(TimeSpan.MaxValue).At);
            Assert.Equal(TimeSpan.MaxValue, AnimationStart.Ago(TimeSpan.MinValue).At);
            Assert.Equal(TimeSpan.MinValue + TimeSpan.FromSeconds(10), AnimationStart.In(TimeSpan.MinValue).At);
        });
        var pose = kiln.As(mod, () => PlayerAnimStates.RequestPoseFrom(Rider, "fall", AnimationStart.In(TimeSpan.MaxValue)).Lease!);
        kiln.Step(2);
        LastStart(long.MaxValue / 1e9); // not a moment long ago
        Assert.True(kiln.As(mod, () => ActorAnimations.SetStart(pose, new AnimationStart { At = TimeSpan.MinValue })));
        LastStart(long.MinValue / 1e9);
    });

    [Fact]
    public void A_start_is_exact_after_three_months() => Run((kiln, mod) =>
    {
        _clock = 7_776_000_123_400_000; // a float would be half a second off
        kiln.As(mod, () => PlayerAnimStates.RequestPoseFrom(Rider, "fall", AnimationStart.Ago(TimeSpan.FromSeconds(0.1))));
        kiln.Step(2);
        var (id, seconds) = Assert.Single(Sent[^1].Numbers);
        Assert.Equal(Native.StartNumber, id);
        Assert.Equal(7_776_000.0234, seconds, 1e-6);
    });

    [Fact]
    public void Without_a_start_it_is_known_once_the_pose_plays() => Run((kiln, mod) =>
    {
        _clock = 4_000_000_000;
        var (none, given) = kiln.As(mod, () => (PlayerAnimStates.RequestPose(Rider, "fall").Lease!, PlayerAnimStates.RequestPoseFrom(Rider, "swing", default).Lease!));
        Assert.Equal(default(AnimationStart), kiln.As(mod, () => ActorAnimations.StartOf(none)));
        kiln.Step(2);
        Assert.Equal(TimeSpan.FromSeconds(4), kiln.As(mod, () => ActorAnimations.StartOf(none))!.Value.At);
        Assert.Null(kiln.As(mod, () => ActorAnimations.StartOf(given))!.Value.At); // still waits
        kiln.As(mod, () => ActorAnimations.Release(none));
        _clock = 6_000_000_000;
        kiln.Step(3);
        Assert.Equal((Native.StartNumber, 6.0), Sent[^1].Numbers[0]);
    });

    [Fact]
    public void A_pose_without_the_clock_takes_no_start() => Run((kiln, mod) =>
    {
        kiln.As(mod, () =>
        {
            var request = PlayerAnimStates.RequestPoseFrom(Rider, "sway", AnimationStart.Now);
            Assert.False(request.Ok);
            Assert.Contains("Timed", request.Reason);
            var plain = PlayerAnimStates.RequestPose(Rider, "sway").Lease!;
            Assert.Null(ActorAnimations.StartOf(plain));
            Assert.Contains("Timed", Assert.Throws<ArgumentException>(() => ActorAnimations.SetStart(plain, default)).Message);
        });
        _clock = 0; // the core cannot say
        Assert.Equal(default, kiln.As(mod, () => AnimationStart.In(TimeSpan.FromSeconds(1))));
        Assert.Throws<InvalidOperationException>(() => AnimationStart.Now);
    });

    [Fact]
    public void A_start_that_cannot_be_shown_says_so() => Run((kiln, mod) =>
    {
        _numbersRc = 3;
        var pose = kiln.As(mod, () => PlayerAnimStates.RequestPoseFrom(Rider, "fall", AnimationStart.Now).Lease!);
        kiln.Step(2);
        Assert.False(kiln.As(mod, () => ActorAnimations.SetStart(pose, default)));
        Assert.Equal(AnimationPlaybackStatus.Playing, kiln.As(mod, () => pose.Status));
    });

    [Fact]
    public void One_clock_drives_a_part_of_a_player_or_creature_clip() => Run((kiln, mod) =>
    {
        var pose = new PlayerAnimPose("middle") { Clip = "x", From = 1, To = 2, Speed = .5f };
        Assert.Equal(PlayerAnimStateStatus.Pending, Declare(kiln, mod, pose).Status);
        Assert.EndsWith("\"timed\":true,\"part\":{\"from\":1,\"to\":2,\"speed\":0.5}}}", _json);
        var state = PlayerAnimStates.Find(ModId, "middle")!;
        Assert.Equal((1f, (float?)2f, .5f, true, (bool?)true), (state.From, state.To, state.Speed, state.Timed, state.Loop));
        Assert.Equal(PlayerAnimStateStatus.Pending, Declare(kiln, mod, pose with { Loop = false, From = 2, To = 1 }).Status);
        Assert.EndsWith("\"loop\":false,\"part\":{\"from\":2,\"to\":1,\"speed\":0.5}}}", _json);
        var part = new AnimationClipPart(Guid.NewGuid(), 2, 1, .5f, true);
        bool Define(AnimationClipPart p) => InBoot(kiln, mod, boot =>
            ActorAnimations.DefineSequencePart(boot, "return", Guid.NewGuid(), TimeSpan.FromSeconds(4), p));
        Assert.True(Define(part));
        Assert.EndsWith("\"from\":2,\"to\":1,\"speed\":0.5,\"loop\":true}}", _json);
        Assert.Equal(part, ActorAnimations.FindSequence(ModId, "return")!.Part);
        var rest = new AnimationClipPart(Guid.NewGuid(), 1.5f);
        Assert.Equal((1.5f, (float?)null, 1f, false), (rest.From, rest.To, rest.Speed, rest.Loop));
        Assert.True(InBoot(kiln, mod, boot => ActorAnimations.DefineSequencePart(boot, "rest", Guid.NewGuid(), TimeSpan.FromSeconds(4), rest)));
        Assert.EndsWith("\"from\":1.5,\"speed\":1,\"loop\":false}}", _json);
        Assert.Equal(rest, ActorAnimations.FindSequence(ModId, "rest")!.Part);
        Assert.Throws<ArgumentException>(() => Define(part with { To = float.PositiveInfinity }));
        Assert.Throws<ArgumentException>(() => Define(part with { From = float.NaN }));
        Assert.Throws<ArgumentException>(() => Define(part with { Speed = 0 }));
    });

    [Fact]
    public void Bad_sections_do_not_reach_the_service() => Run((kiln, mod) =>
    {
        var p = new PlayerAnimPose("middle") { Clip = "x", From = 1, To = 2 };
        foreach (var bad in new[] { p with { Speed = float.NaN }, p with { From = float.PositiveInfinity }, p with { To = float.NaN } })
            Assert.Throws<ArgumentOutOfRangeException>(() => Declare(kiln, mod, bad));
        foreach (var bad in new[] { p with { From = 2 }, p with { To = -1 }, p with { Speed = 0 }, p with { Speed = -1 },
            p with { Sync = true }, Sway with { From = 1 } })
            Assert.Equal(PlayerAnimStateStatus.Refused, Declare(kiln, mod, bad).Status);
        Assert.Equal("", _json);
    });

    private static readonly Guid Buck = new("55555555-5555-5555-5555-555555555555");
    private const string BuckJson = "{\"mod\":\"sway-mod\",\"generation\":7,\"name\":\"buck\",\"state\":\"55555555-5555-5555-5555-555555555555\",\"duration\":96";

    private static bool Sequence(KilnHarness kiln, ModHandle mod, bool timed, string name = "buck") => InBoot(kiln, mod, boot => timed
        ? ActorAnimations.DefineTimedSequence(boot, name, Buck, TimeSpan.FromSeconds(1.6))
        : ActorAnimations.DefineSequence(boot, name, Buck, TimeSpan.FromSeconds(1.6)));

    [Fact]
    public void A_creature_and_a_player_begin_at_one_moment() => Run((kiln, mod) =>
    {
        _clock = 8_000_000_000;
        Assert.True(Sequence(kiln, mod, timed: true));
        Assert.Equal(BuckJson + ",\"timed\":true}", _json);
        var (horse, rider) = kiln.As(mod, () =>
        {
            var start = AnimationStart.In(TimeSpan.FromSeconds(0.25));
            return (ActorAnimations.PlayFrom(Horse, "buck", start).Lease!, PlayerAnimStates.RequestPoseFrom(Rider, "fall", start).Lease!);
        });
        _clock = 8_100_000_000;
        kiln.Step(3);
        Assert.Equal(2, Sent.Count);
        Assert.Contains(Sent, s => s.Ticket == Creatures[Horse.Value]);
        Assert.Contains(Sent, s => s.Ticket == _active);
        Assert.All(Sent, s => Assert.Equal((Native.StartNumber, 8.25), Assert.Single(s.Numbers)));
        kiln.As(mod, () =>
        {
            Assert.Equal(TimeSpan.FromSeconds(8.25), ActorAnimations.StartOf(horse)!.Value.At);
            Assert.Equal(ActorAnimations.StartOf(horse), ActorAnimations.StartOf(rider));
            Assert.True(ActorAnimations.SetStart(horse, AnimationStart.Now));
            Assert.Equal((Creatures[Horse.Value], 3), (Sent[^1].Ticket, Sent.Count));
            LastStart(8.1);
        });
    });

    [Fact]
    public void A_timed_sequence_without_a_start_begins_when_it_is_played() => Run((kiln, mod) =>
    {
        Sequence(kiln, mod, timed: true);
        _clock = 4_000_000_000;
        var first = kiln.As(mod, () => ActorAnimations.Play(Horse, "buck").Lease!);
        kiln.Step(2);
        LastStart(4);
        kiln.As(mod, () => ActorAnimations.Release(first));
        kiln.Step(2);
        _clock = 6_000_000_000;
        kiln.As(mod, () => Assert.True(ActorAnimations.PlayFrom(Horse, "buck", default).Ok));
        kiln.Step(2);
        Assert.Equal(2, Sent.Count);
        LastStart(6);
    });

    [Fact]
    public void A_sequence_without_a_start_says_so() => Run((kiln, mod) =>
    {
        Assert.True(Sequence(kiln, mod, timed: false, "rear"));
        Assert.Equal(BuckJson.Replace("\"buck\"", "\"rear\"") + "}", _json); // as before
        kiln.As(mod, () =>
        {
            var refused = ActorAnimations.PlayFrom(Horse, "rear", AnimationStart.Now);
            Assert.False(refused.Ok);
            Assert.Contains("DefineTimedSequence", refused.Reason);
            Assert.Contains("RequestPoseFrom", ActorAnimations.PlayFrom(Rider, "rear", AnimationStart.Now).Reason);
            var plain = ActorAnimations.Play(Horse, "rear").Lease!;
            Assert.Null(ActorAnimations.StartOf(plain));
            Assert.Contains("DefineTimedSequence", Assert.Throws<ArgumentException>(() => ActorAnimations.SetStart(plain, default)).Message);
        });
        kiln.Step(2);
        Assert.NotEqual(default, Creatures[Horse.Value]);
        Assert.Empty(Sent);
    });

    [Fact]
    public void An_older_native_side_takes_no_sequence_with_a_start() => Run((kiln, mod) =>
    {
        Assert.False(Sequence(kiln, mod, timed: true, "late"));
        Assert.Equal("", _json);
        Assert.True(Sequence(kiln, mod, timed: false, "late"));
    }, size: (uint)sizeof(Native.Table) - 3 * (uint)sizeof(nint));

    private static readonly PlayerAnimPose Sway = new("sway")
    {
        BlendIn = 0.5f,
        Blend = new PlayerAnimBlend
        {
            Input = "side",
            Clips = { ["-1"] = "left", ["1"] = "right" },
            Nested = { ["0"] = new PlayerAnimBlend { Input = "ahead", Clips = { ["-1"] = "back", ["1"] = "front" }, Smoothing = -1, Circular = false } },
        },
    };

    [Fact]
    public void A_blend_is_declared_as_the_file_writes_it() => Run((kiln, mod) =>
    {
        var answer = Declare(kiln, mod, Sway);
        Assert.Equal(PlayerAnimStateStatus.Pending, answer.Status);
        Assert.Equal((ModId, "sway", PlayerAnimStates.GuidOf(ModId, "sway")), (answer.Mod, answer.Name, answer.Guid));
        Assert.Equal("{\"mod\":\"sway-mod\",\"generation\":7,\"name\":\"sway\",\"pose\":{\"blend\":{\"input\":\"side\",\"clips\":{\"-1\":\"left\",\"1\":\"right\"," +
            "\"0\":{\"blend\":{\"input\":\"ahead\",\"clips\":{\"-1\":\"back\",\"1\":\"front\"},\"circular\":false,\"smoothing\":-1}}}}," +
            "\"like\":\"SM_Main/Parry_FullBody\",\"kind\":\"pose\",\"blendIn\":0.5}}", _json);
        Declare(kiln, mod, new PlayerAnimPose("seat") { Clip = "sit" });
        Assert.Equal("{\"mod\":\"sway-mod\",\"generation\":7,\"name\":\"seat\",\"pose\":{\"clip\":\"sit\",\"like\":\"SM_Main/Parry_FullBody\",\"kind\":\"pose\",\"blendIn\":0.15}}", _json);
        foreach (var (pose, tail) in new[]
        {
            (new PlayerAnimPose("seat") { Clip = "sit", Loop = false }, ",\"loop\":false}}"),
            (new PlayerAnimPose("seat") { Clip = "sit", Timed = true }, ",\"timed\":true}}"),
            (new PlayerAnimPose("seat") { Clip = "sit", Sync = false }, "}}"),
        })
        {
            Assert.Equal(PlayerAnimStateStatus.Pending, Declare(kiln, mod, pose).Status);
            Assert.EndsWith("\"blendIn\":0.15" + tail, _json);
        }
    });

    // The native side reads this text in test_service.cpp and puts the graph its player-states.json twin puts.
    [Fact]
    public void A_synced_pose_is_written_as_the_file_writes_it() => Run((kiln, mod) =>
    {
        Assert.Equal(PlayerAnimStateStatus.Pending, Declare(kiln, mod, new PlayerAnimPose("walk") { Clip = "x", Sync = true }).Status);
        Assert.Equal("{\"mod\":\"sway-mod\",\"generation\":7,\"name\":\"walk\",\"pose\":{\"clip\":\"x\",\"like\":\"SM_Main/Parry_FullBody\"," +
            "\"kind\":\"pose\",\"blendIn\":0,\"sync\":true}}", _json);
    });

    [Fact]
    public void Only_a_synced_pose_has_no_fade_of_its_own()
    {
        var walk = new PlayerAnimPose("walk") { Clip = "x" };
        Assert.Equal(0.15f, walk.BlendIn);
        Assert.Equal(0f, (walk with { Sync = true }).BlendIn);
        Assert.Equal(0.15f, new PlayerAnimPose("walk") { BlendIn = 0.15f, Sync = true }.BlendIn); // what the author says counts,
        Assert.Equal(0.05f, new PlayerAnimPose("walk") { Sync = true, BlendIn = 0.05f }.BlendIn); // in either order
        Assert.Equal(0.3f, (walk with { BlendIn = 0.3f, Sync = false }).BlendIn);
    }

    [Fact]
    public void A_state_says_whether_it_begins_in_the_stride() => Run((kiln, mod) =>
    {
        Assert.False(PlayerAnimStates.Find(ModId, "seat")!.Sync);
        Assert.True(PlayerAnimStates.Find(ModId, "walk-synced")!.Sync);
    });

    [Fact]
    public void An_older_native_side_takes_no_pose_with_a_start() => Run((kiln, mod) =>
    {
        Assert.Equal(PlayerAnimStateStatus.Pending, Declare(kiln, mod, new PlayerAnimPose("seat") { Clip = "sit" }).Status);
        foreach (var pose in new[] { new PlayerAnimPose("seat") { Clip = "sit", Loop = false }, new PlayerAnimPose("seat") { Clip = "sit", Timed = true } })
            Assert.Equal((PlayerAnimStateStatus.Refused, "the player animation runtime is unavailable"), (Declare(kiln, mod, pose).Status, Declare(kiln, mod, pose).Reason));
    }, size: (uint)sizeof(Native.Table) - 3 * (uint)sizeof(nint));

    [Fact]
    public void A_declaration_that_is_refused_says_why() => Run((kiln, mod) =>
    {
        void Refused(PlayerAnimPose pose, string reason)
        {
            var answer = Declare(kiln, mod, pose);
            Assert.Equal((PlayerAnimStateStatus.Refused, reason), (answer.Status, answer.Reason));
        }
        Refused(new PlayerAnimPose("sway"), "a pose needs a clip or a blend");
        Refused(Sway with { Clip = "x" }, "a pose has a clip or a blend, not both");
        Refused(Sway with { Blend = Sway.Blend! with { Clips = new Dictionary<string, string> { ["0"] = "still" } } }, "blend: \"0\" has a clip and a blend");
        Assert.Equal("", _json);
        _defineRc = 1;
        _report = "{\"states\":{\"sway\":{\"status\":\"refused\",\"reason\":\"sway-mod/sway: blend: a blend mixes two clips or more\"}}}";
        Refused(Sway with { Blend = new PlayerAnimBlend { Input = "side" } }, "sway-mod/sway: blend: a blend mixes two clips or more");
        Assert.Equal("declare player poses inside this mod's OnBoot",
            kiln.As(mod, () => PlayerAnimStates.DefinePlayerPose(Frame(), new PlayerAnimPose("seat") { Clip = "sit" })).Reason);
        Assert.Throws<ArgumentOutOfRangeException>(() => Declare(kiln, mod, Sway with { BlendIn = -1 }));
        Assert.Throws<ArgumentException>(() => Declare(kiln, mod, Sway with { Name = "a/b" }));
        // blendIn above 5 and blends 5 to 8 deep are forwarded (native merge warns)
        _defineRc = 0; _report = "";
        Assert.Equal(PlayerAnimStateStatus.Pending, Declare(kiln, mod, Sway with { BlendIn = 6 }).Status);
        var deep = new PlayerAnimBlend { Input = "side", Clips = { ["-1"] = "left", ["1"] = "right" } };
        for (var i = 0; i < 7; i++)
            deep = new PlayerAnimBlend { Input = "side", Clips = { ["1"] = "right" }, Nested = { ["0"] = deep } };
        Assert.Equal(PlayerAnimStateStatus.Pending, Declare(kiln, mod, new PlayerAnimPose("deep-sway") { Blend = deep }).Status);
        deep = new PlayerAnimBlend { Input = "side", Clips = { ["1"] = "right" }, Nested = { ["0"] = deep } };
        Refused(new PlayerAnimPose("deep-sway") { Blend = deep }, TooDeep);
    });

    [Fact]
    public void A_blend_the_native_side_could_not_be_told_is_refused() => Run((kiln, mod) =>
    {
        void Refused(PlayerAnimBlend blend, string reason)
        {
            var answer = Declare(kiln, mod, new PlayerAnimPose("sway") { Blend = blend });
            Assert.Equal((PlayerAnimStateStatus.Refused, reason), (answer.Status, answer.Reason));
        }
        PlayerAnimBlend Side() => new() { Input = "side", Clips = { ["-1"] = "left", ["1"] = "right" } };
        foreach (var smoothing in new[] { double.NaN, double.PositiveInfinity })
            Refused(Side() with { Smoothing = smoothing }, "blend: smoothing: -1 (none) or more, and finite at game precision");
        Refused(Side() with { Clips = null! }, "blend: a blend, its Clips or its Nested is null");
        Refused(Side() with { Nested = new Dictionary<string, PlayerAnimBlend> { ["0"] = null! } }, "blend 0: a blend, its Clips or its Nested is null");
        Assert.Equal("", _json);
    });

    private const string TooDeep =
        "blend 0 0 0 0 0 0 0 0: blends go 8 deep at most: each one more takes room in the game's fixed pose stack, and the game does not check its end";

    [Fact]
    public void A_blend_that_holds_itself_is_refused() => Run((kiln, mod) =>
    {
        var blend = new PlayerAnimBlend { Input = "side", Clips = { ["-1"] = "left", ["1"] = "right" } };
        blend.Nested["0"] = blend;
        var answer = Declare(kiln, mod, new PlayerAnimPose("sway") { Blend = blend });
        Assert.Equal((PlayerAnimStateStatus.Refused, TooDeep), (answer.Status, answer.Reason));
        Assert.Equal("", _json);
    });

    private static BootContext Frame()
    {
        var frame = typeof(DefineTests).GetMethod("Frame", BindingFlags.Static | BindingFlags.NonPublic)!;
        return (BootContext)frame.Invoke(null, [ModId, 7ul, true, true])!;
    }

    private static PlayerAnimDefineResult Declare(KilnHarness kiln, ModHandle mod, PlayerAnimPose pose) =>
        InBoot(kiln, mod, boot => PlayerAnimStates.DefinePlayerPose(boot, pose));

    private static T InBoot<T>(KilnHarness kiln, ModHandle mod, Func<BootContext, T> declare) => kiln.As(mod, () =>
    {
        var current = typeof(BootContext).Assembly.GetType("Kiln.BootFrame")!.GetField("Current", BindingFlags.Static | BindingFlags.NonPublic)!;
        var boot = Frame();
        current.SetValue(null, boot);
        try { return declare(boot); }
        finally { current.SetValue(null, null); }
    });

    private static void Run(Action<KilnHarness, ModHandle> body, uint size = 0)
    {
        using var kiln = new KilnHarness();
        var mod = kiln.Load<ProbeMod>(new ModManifest(ModId));
        kiln.Boot();
        var pool = typeof(KilnHarness).GetProperty("TaskPool", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(kiln)!;
        _session = (ulong)pool.GetType().GetProperty("ServerSession")!.GetValue(pool)!;
        _layout = 1;
        _calls = 0;
        _playing = _queue = false;
        _clock = 100;
        _active = _pending = default;
        _numbersRc = _defineRc = 0;
        _report = "{}";
        _json = "";
        Sent.Clear();
        Creatures.Clear();
        Native.Table table = default;
        *(uint*)&table = size == 0 ? (uint)sizeof(Native.Table) : size;
        ((uint*)&table)[1] = Native.Version;
        *(nint*)&table.ModState = (nint)(delegate* unmanaged[Cdecl]<Str, Str, Native.State*, int>)&ModState;
        *(nint*)&table.DefineJson = (nint)(delegate* unmanaged[Cdecl]<Str, byte*, nuint, nuint*, int>)&Define;
        *(nint*)&table.PoseInfo = (nint)(delegate* unmanaged[Cdecl]<Str, Str, Native.PoseInfo*, int>)&PoseInfo;
        table.Capture = &Capture;
        table.Locomotion = &Locomotion;
        table.SequenceAsset = &SequenceAsset;
        table.SequenceFrame = &SequenceFrame;
        table.SequenceChange = &SequenceChange;
        table.PoseNumbers = &PoseNumbers;
        table.Clock = &Clock;
        using var scope = new AnimationTableScope(kiln, (nint)(&table));
        body(kiln, mod);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Str { public byte* Ptr; public nuint Len; }

    private static bool Same(Native.Target* t) => t->Layout == _layout;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ModState(Str mod, Str name, Native.State* state)
    {
        state->Status = (uint)PlayerAnimStateStatus.Live;
        state->Kind = (uint)PlayerAnimStateKind.Pose;
        *(Str*)((byte*)state + 32) = mod;
        *(Str*)((byte*)state + 48) = name;
        var pose = Encoding.UTF8.GetString(name.Ptr, (int)name.Len);
        if (pose == "walk-synced") state->Sync = 1;
        if (pose == "middle")
        {
            state->ClipFrom = 1;
            state->ClipTo = 2;
            state->ClipSpeed = .5f;
            state->PlaybackFlags = 7;
        }
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Define(Str text, byte* output, nuint capacity, nuint* length)
    {
        _json = Encoding.UTF8.GetString(text.Ptr, (int)text.Len);
        var report = Encoding.UTF8.GetBytes(_report);
        if (length != null) *length = (nuint)report.Length;
        if (output != null) report.CopyTo(new Span<byte>(output, (int)capacity));
        return _defineRc;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int PoseInfo(Str mod, Str name, Native.PoseInfo* info)
    {
        if (info->Size != sizeof(Native.PoseInfo)) return 1;
        info->Start = info->Count = 0;
        var pose = Encoding.UTF8.GetString(name.Ptr, (int)name.Len);
        if (pose is "fall" or "swing") info->Start = 77;
        if (pose is not ("sway" or "swing")) return 0;
        info->Count = 2;
        info->Numbers[0] = Side;
        info->Numbers[1] = Ahead;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int PoseNumbers(Native.Target* target, Native.Ticket* ticket, Native.Number* numbers, uint count)
    {
        if (!Same(target)) return 101;
        if (target->Entity != Rider.Value ? *ticket != Creatures.GetValueOrDefault(target->Entity) : *ticket != _active && *ticket != _pending) return 105;
        var values = new (uint, double)[count];
        for (var i = 0; i < count; i++) values[i] = (numbers[i].Id, numbers[i].Value);
        Sent.Add((*ticket, values));
        return _numbersRc;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Clock(long* now)
    {
        *now = _clock;
        return _clock > 0 ? 0 : 3;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Capture(uint actor, Native.Target* target)
    {
        *target = new(actor, 1, _session, _layout, 1);
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Locomotion(Native.Target* target, uint* idle, uint* move, uint* newIdle, uint* newMove) => 3;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SequenceAsset(byte* guid, uint* duration)
    {
        *duration = 3600;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SequenceFrame(Native.Target* target, Native.Frame* frame)
    {
        if (!Same(target)) return 101;
        if (target->Entity != Rider.Value)
        {
            var plays = Creatures.GetValueOrDefault(target->Entity);
            *frame = new Native.Frame { Active = plays, Playing = plays.Id != 0 ? 1u : 0u };
            return 0;
        }
        *frame = new Native.Frame { Active = _active, Pending = _pending, Playing = _playing ? 1u : 0u };
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SequenceChange(Native.Target* target, uint asset, Native.Ticket* expected, Native.Ticket* queued)
    {
        if (!Same(target)) return 101;
        if (target->Entity != Rider.Value)
        {
            if (*expected != Creatures.GetValueOrDefault(target->Entity)) return 105;
            *queued = Creatures[target->Entity] = asset == 0 ? default : new Native.Ticket(asset, ++_calls, _clock);
            return 0;
        }
        if (expected->Id != 0 ? *expected != _active : _playing) return 105;
        var ticket = asset == 0 ? default : new Native.Ticket(asset, ++_calls, _clock);
        if (_queue) _pending = ticket;
        else (_playing, _active) = (asset != 0, ticket);
        *queued = ticket;
        return 0;
    }
}
