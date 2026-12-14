// SPDX-License-Identifier: MIT
// Progression.CheckBuild (respec-apis): the managed face of kiln.progression's plan. The native planner and its read-only
// copy are host-tested (native/services/players/tests: progression_plan_test, progression_refresh_runtime_test); here the
// call it makes, the answer it gives and the refusals, through CheckBuild's native seam.
using Xunit;

namespace Kiln.PlayerTests;

public sealed class ProgressionCheckBuildTests : IDisposable
{
    private sealed class Backend(bool tick) : IKilnBackend
    {
        public string Version => "test";
        public bool IsTickThread => tick;
        public bool HasFeature(string name) => false;
        public void Log(ulong owner, LogLevel level, string text) { }
        public nint Service(string name, uint minVersion) => 0;
    }

    private readonly IKilnBackend _previous = Kiln.Backend.Current;
    private uint _player, _flags;
    private bool _oldNative;  // answers as a kiln-players older than 0.2.0-dev.33.2 does: the flags come back 0
    private Progression.NativePlanEntry[] _sent = [];

    public ProgressionCheckBuildTests() => Kiln.Backend.Current = new Backend(tick: true);

    public void Dispose()
    {
        Progression.PlanHook = null;
        Kiln.Backend.Current = _previous;
    }

    private void Answer(int rc, Progression.NativePlanResult r, params uint[] order) =>
        Progression.PlanHook = (player, build, flags) =>
        {
            _player = player;
            _sent = build;
            _flags = flags;
            var o = new uint[2048];
            order.CopyTo(o, 0);
            r.Flags = _oldNative ? 0 : flags & Progression.PlanAssumeReset;  // what the native honoured
            return (rc, r, o);
        };

    [Fact]
    public void An_ok_plan_gives_the_unlock_order_and_the_points()
    {
        Answer(0, new Progression.NativePlanResult { Problem = 0, Need = 9, Have = 12, Steps = 3 }, 0x10u, 0x11u, 0x11u);
        var c = Progression.CheckBuild(new EntityId(2), [new SkillBuildNode(0x11, 2), new SkillBuildNode(0x10, 1)]);
        Assert.True(c.Ok);
        Assert.True(((IKilnResult)c).Ok);
        Assert.Null(((IKilnResult)c).Reason);
        Assert.Equal(SkillBuildProblem.None, c.Problem);
        Assert.Equal([0x10u, 0x11u, 0x11u], c.Order);
        Assert.Equal((9, 12), (c.PointsNeeded, c.PointsHave));
        Assert.Equal("", c.Reason);
        Assert.Equal("", c.NodeDisplayName);
        // what went to kiln.progression: the player and the build as given
        Assert.Equal(2u, _player);
        Assert.Equal([(0x11u, 2u), (0x10u, 1u)], _sent.Select(e => (e.Node, e.Level)));
    }

    [Fact]
    public void Each_problem_names_its_node_and_says_why()
    {
        Answer(0, new Progression.NativePlanResult { Problem = 7, Node = 0xc01ee111, Level = 0, Current = 1 });
        var reset = Progression.CheckBuild(new EntityId(1), [new SkillBuildNode(0x10, 1)]);
        Assert.False(reset.Ok);
        Assert.Equal(SkillBuildProblem.NeedsReset, reset.Problem);
        Assert.Equal((0xc01ee111u, 0, 1), (reset.Node, reset.Level, reset.CurrentLevel));
        Assert.Contains("reset the skill tree first", reset.Reason);
        Assert.Equal(reset.Reason, ((IKilnResult)reset).Reason);
        Assert.Empty(reset.Order);
        Assert.False(string.IsNullOrEmpty(reset.NodeDisplayName));

        Answer(0, new Progression.NativePlanResult { Problem = 5, Node = 0x11, Level = 4, MaxLevel = 3 });
        var level = Progression.CheckBuild(new EntityId(1), [new SkillBuildNode(0x11, 4)]);
        Assert.Equal((SkillBuildProblem.BadLevel, 3), (level.Problem, level.MaxLevel));
        Assert.Contains("levels 1 to 3", level.Reason);

        Answer(0, new Progression.NativePlanResult { Problem = 9, Need = 40, Have = 31, Steps = 12 }, 1u, 2u);
        var points = Progression.CheckBuild(new EntityId(1), [new SkillBuildNode(1, 1)]);
        Assert.Equal((SkillBuildProblem.NotEnoughPoints, 40, 31), (points.Problem, points.PointsNeeded, points.PointsHave));
        Assert.Empty(points.Order);  // no order unless it is ok
        Assert.Contains("needs 40 skill points; the player has 31", points.Reason);

        Answer(0, new Progression.NativePlanResult { Problem = 8, Node = 0x30 });
        Assert.Contains("not linked", Progression.CheckBuild(new EntityId(1), [new SkillBuildNode(0x30, 1)]).Reason);
        Answer(0, new Progression.NativePlanResult { Problem = 3, Node = 0x99 });
        Assert.Equal(SkillBuildProblem.UnknownNode, Progression.CheckBuild(new EntityId(1), [new SkillBuildNode(0x99, 1)]).Problem);
        Answer(0, new Progression.NativePlanResult { Problem = 1 });
        Assert.Equal(SkillBuildProblem.NotAPlayer, Progression.CheckBuild(new EntityId(9), []).Problem);
        Answer(0, new Progression.NativePlanResult { Problem = 77 });  // a newer native's problem: unavailable, not a crash
        Assert.Equal(SkillBuildProblem.Unavailable, Progression.CheckBuild(new EntityId(1), []).Problem);
    }

    [Fact]
    public void Refusals_throw_before_or_from_kiln_progression()
    {
        Answer(0, default);
        Assert.Throws<ArgumentNullException>(() => Progression.CheckBuild(new EntityId(1), null!));
        var big = Enumerable.Range(1, Progression.MaxBuildNodes + 1).Select(i => new SkillBuildNode((uint)i, 1)).ToArray();
        Assert.Throws<ArgumentException>(() => Progression.CheckBuild(new EntityId(1), big));
        Answer(3, default);  // KILN_ERR_UNAVAILABLE: the skill tree does not work on this build
        var off = Assert.Throws<KilnUnavailableException>(() => Progression.CheckBuild(new EntityId(1), []));
        Assert.Equal("kiln.progression", off.Capability);
        Kiln.Backend.Current = new Backend(tick: false);
        Answer(0, default);
        Assert.Throws<InvalidOperationException>(() => Progression.CheckBuild(new EntityId(1), []));
    }

    [Fact]
    public void Without_kiln_progression_it_names_the_service()
    {
        Progression.PlanHook = null;
        var e = Assert.Throws<KilnUnavailableException>(() => Progression.CheckBuild(new EntityId(1), [new SkillBuildNode(1, 1)]));
        Assert.Equal("kiln.progression", e.Capability);
    }

    [Fact]
    public void ScratchSkillErrorsNameTheCallingOperation()
    {
#pragma warning disable KILNX001 // Verify the existing diagnostics API's refusal as well as the server profile path.
        var diagnostics = Assert.Throws<KilnUnavailableException>(() => Progression.Diagnostics.Simulate([]));
#pragma warning restore KILNX001
        Assert.StartsWith("Progression.Simulate:", diagnostics.Reason);
        var profile = Assert.Throws<KilnUnavailableException>(() =>
            Progression.ServerCharacterSkillCost(new Dictionary<uint, byte> { [1] = 1 }));
        Assert.StartsWith("Progression.ServerCharacterSkillCost:", profile.Reason);
    }

    [Fact]
    public void Build_nodes_and_checks_have_the_standard_display_name_contract()
    {
        Answer(0, new Progression.NativePlanResult { Problem = 3, Node = 0x99 });
        var check = Progression.CheckBuild(new EntityId(1), [new SkillBuildNode(0x99, 1)]);
        foreach (object value in new object[] { new SkillBuildNode(0x99, 1), check,
                     new SkillBuildCheck(new EntityId(1), SkillBuildProblem.None, 0, 0, 0, 0, 0, 0, [], "") })
        {
            var name = value.GetType().GetProperty("DisplayName");
            Assert.NotNull(name);
            Assert.False(string.IsNullOrWhiteSpace(Assert.IsType<string>(name.GetValue(value))));
            var source = value.GetType().GetProperty("DisplayNameSource");
            Assert.NotNull(source);
            Assert.IsType<DisplayNameSource>(source.GetValue(value));
        }
    }

    [Fact]
    public void The_plan_mirrors_and_appended_table_slot_match_the_native_header()
    {
        Assert.Equal(8, System.Runtime.InteropServices.Marshal.SizeOf<Progression.NativePlanEntry>());
        Assert.Equal(48, System.Runtime.InteropServices.Marshal.SizeOf<Progression.NativePlanResult>());
        Assert.Equal((nint)24, System.Runtime.InteropServices.Marshal.OffsetOf<Progression.NativePlanResult>("Need"));
        Assert.Equal((nint)40, System.Runtime.InteropServices.Marshal.OffsetOf<Progression.NativePlanResult>("Steps"));
        var tail = typeof(Progression).GetNestedType("TableTail", System.Reflection.BindingFlags.NonPublic)!;
        Assert.Equal((nint)104, System.Runtime.InteropServices.Marshal.OffsetOf(tail, "Plan"));
        Assert.Equal(112, System.Runtime.InteropServices.Marshal.SizeOf(tail));
    }

    [Fact]
    public void Both_check_overloads_are_tick_thread_members_of_kiln_progression()
    {
        var overloads = typeof(Progression).GetMethods().Where(m => m.Name == nameof(Progression.CheckBuild)).ToArray();
        Assert.Equal(2, overloads.Length);  // the two-argument one stays: a compiled mod calls it by its signature
        foreach (var m in overloads)
        {
            Assert.NotNull(m.GetCustomAttributes(typeof(TickThreadOnlyAttribute), false).SingleOrDefault());
            var cap = (RequiresCapabilityAttribute)m.GetCustomAttributes(typeof(RequiresCapabilityAttribute), false).Single();
            Assert.Equal("kiln.progression", cap.Name);
        }
        Assert.Contains(overloads, m => m.GetParameters().Select(p => p.ParameterType).SequenceEqual(
            [typeof(EntityId), typeof(IReadOnlyList<SkillBuildNode>)]));
    }

    // ---- 0.2.0-dev.33.2: CheckBuild(player, build, assumeReset: true), the check against an empty tree ----

    [Fact]
    public void A_default_call_is_the_check_it_always_was()
    {
        Answer(0, new Progression.NativePlanResult { Problem = 0, Need = 9, Have = 12, Steps = 2 }, 0x10u, 0x11u);
        var plain = Progression.CheckBuild(new EntityId(2), [new SkillBuildNode(0x10, 1), new SkillBuildNode(0x11, 1)]);
        Assert.Equal(0u, _flags);  // no flag sent to kiln.progression
        Assert.False(plain.AssumedReset);
        var explicitOff = Progression.CheckBuild(new EntityId(2), [new SkillBuildNode(0x10, 1), new SkillBuildNode(0x11, 1)], assumeReset: false);
        Assert.Equal(0u, _flags);
        Assert.Equal((plain.Problem, plain.PointsNeeded, plain.PointsHave, plain.AssumedReset), (explicitOff.Problem, explicitOff.PointsNeeded, explicitOff.PointsHave, explicitOff.AssumedReset));
        Assert.Equal(plain.Order, explicitOff.Order);
        Assert.True(plain.Ok);

        // a tree that needs a reset still says so, and an older native (flags never honoured) is fine without the option
        _oldNative = true;
        Answer(0, new Progression.NativePlanResult { Problem = 7, Node = 0x10, Level = 0, Current = 1 });
        var reset = Progression.CheckBuild(new EntityId(2), [new SkillBuildNode(0x11, 1)]);
        Assert.Equal(SkillBuildProblem.NeedsReset, reset.Problem);
        Assert.False(reset.AssumedReset);
    }

    [Fact]
    public void An_empty_tree_check_asks_for_the_flag_and_accepts_a_valid_path_from_the_root()
    {
        // root 0x01 - 0x10 - 0x11 (two levels): the order after a reset, counted from 0 of the player's 12
        Answer(0, new Progression.NativePlanResult { Problem = 0, Need = 5, Have = 12, Steps = 3 }, 0x10u, 0x11u, 0x11u);
        var c = Progression.CheckBuild(new EntityId(2), [new SkillBuildNode(0x11, 2), new SkillBuildNode(0x10, 1)], assumeReset: true);
        Assert.Equal(Progression.PlanAssumeReset, _flags);
        Assert.Equal(2u, _player);
        Assert.Equal([(0x11u, 2u), (0x10u, 1u)], _sent.Select(e => (e.Node, e.Level)));  // the build as given
        Assert.True(c.Ok);
        Assert.True(c.AssumedReset);
        Assert.Equal([0x10u, 0x11u, 0x11u], c.Order);
        Assert.Equal((5, 12), (c.PointsNeeded, c.PointsHave));
        Assert.Equal("", c.Reason);
        Assert.Null(((IKilnResult)c).Reason);
    }

    [Fact]
    public void An_empty_tree_check_refuses_a_node_whose_prerequisites_are_not_in_the_build()
    {
        Answer(0, new Progression.NativePlanResult { Problem = 8, Node = 0x30 });
        var c = Progression.CheckBuild(new EntityId(2), [new SkillBuildNode(0x30, 1)], assumeReset: true);
        Assert.False(c.Ok);
        Assert.True(c.AssumedReset);
        Assert.Equal((SkillBuildProblem.NotConnected, 0x30u), (c.Problem, c.Node));
        Assert.Empty(c.Order);
        Assert.Contains("not linked to a root through the rest of the build", c.Reason);
        Assert.DoesNotContain("player's tree", c.Reason);  // the player's own tree is not part of this check
        // the same problem against the player's tree is worded as before
        Answer(0, new Progression.NativePlanResult { Problem = 8, Node = 0x30 });
        Assert.Contains("rest of the build or the player's tree", Progression.CheckBuild(new EntityId(2), [new SkillBuildNode(0x30, 1)]).Reason);
    }

    [Fact]
    public void An_empty_tree_check_refuses_a_build_that_costs_more_than_all_the_points()
    {
        Answer(0, new Progression.NativePlanResult { Problem = 9, Need = 40, Have = 31, Steps = 12 }, 1u, 2u);
        var c = Progression.CheckBuild(new EntityId(2), [new SkillBuildNode(1, 1)], assumeReset: true);
        Assert.False(c.Ok);
        Assert.True(c.AssumedReset);
        Assert.Equal((SkillBuildProblem.NotEnoughPoints, 40, 31), (c.Problem, c.PointsNeeded, c.PointsHave));
        Assert.Empty(c.Order);
        Assert.Contains("needs 40 skill points; the player has 31", c.Reason);
    }

    [Fact]
    public void An_empty_tree_check_keeps_the_other_refusals_and_the_argument_checks()
    {
        Answer(0, new Progression.NativePlanResult { Problem = 3, Node = 0x99 });
        Assert.Equal(SkillBuildProblem.UnknownNode, Progression.CheckBuild(new EntityId(1), [new SkillBuildNode(0x99, 1)], assumeReset: true).Problem);
        Answer(0, new Progression.NativePlanResult { Problem = 6, Node = 0x77 });
        Assert.Equal(SkillBuildProblem.ShadowNode, Progression.CheckBuild(new EntityId(1), [new SkillBuildNode(0x77, 1)], assumeReset: true).Problem);
        Answer(0, new Progression.NativePlanResult { Problem = 1 });
        Assert.Equal(SkillBuildProblem.NotAPlayer, Progression.CheckBuild(new EntityId(9), [], assumeReset: true).Problem);
        Assert.Throws<ArgumentNullException>(() => Progression.CheckBuild(new EntityId(1), null!, assumeReset: true));
        var big = Enumerable.Range(1, Progression.MaxBuildNodes + 1).Select(i => new SkillBuildNode((uint)i, 1)).ToArray();
        Assert.Throws<ArgumentException>(() => Progression.CheckBuild(new EntityId(1), big, assumeReset: true));
        Answer(3, default);  // KILN_ERR_UNAVAILABLE: the skill tree does not work on this build
        Assert.Throws<KilnUnavailableException>(() => Progression.CheckBuild(new EntityId(1), [], assumeReset: true));
        Kiln.Backend.Current = new Backend(tick: false);
        Answer(0, default);
        Assert.Throws<InvalidOperationException>(() => Progression.CheckBuild(new EntityId(1), [], assumeReset: true));
    }

    [Fact]
    public void An_older_native_that_would_check_the_players_own_tree_is_refused_not_trusted()
    {
        _oldNative = true;  // ignores the flag: the answer would be NeedsReset or OK for the tree the player has now
        Answer(0, new Progression.NativePlanResult { Problem = 7, Node = 0x10, Level = 0, Current = 1 });
        var e = Assert.Throws<KilnUnavailableException>(() =>
            Progression.CheckBuild(new EntityId(1), [new SkillBuildNode(0x11, 1)], assumeReset: true));
        Assert.Equal("kiln.progression", e.Capability);
        Assert.Contains("0.2.0-dev.33.2", e.Reason);
        // the same old native, no option: unchanged
        Assert.Equal(SkillBuildProblem.NeedsReset, Progression.CheckBuild(new EntityId(1), [new SkillBuildNode(0x11, 1)]).Problem);
    }

    [Fact]
    public void Without_kiln_progression_the_empty_tree_check_names_the_service()
    {
        Progression.PlanHook = null;
        var e = Assert.Throws<KilnUnavailableException>(() =>
            Progression.CheckBuild(new EntityId(1), [new SkillBuildNode(1, 1)], assumeReset: true));
        Assert.Equal("kiln.progression", e.Capability);
    }

    [Fact]
    public void The_flags_field_sits_where_the_reserved_word_was()
    {
        Assert.Equal((nint)44, System.Runtime.InteropServices.Marshal.OffsetOf<Progression.NativePlanResult>("Flags"));
        Assert.Equal(48, System.Runtime.InteropServices.Marshal.SizeOf<Progression.NativePlanResult>());
        Assert.Equal(1u, Progression.PlanAssumeReset);
    }
}
