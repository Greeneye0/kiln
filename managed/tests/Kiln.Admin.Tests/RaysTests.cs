// SPDX-License-Identifier: MIT
// /rays (since 1.0, kiln#387): the tally that adds up the ray budget's readings, one a step, and the command on the test
// kit's kiln.queries, where a mod's rays and refusals are real (the fake has no ray time).
using Kiln.TestKit;
using Xunit;

namespace Kiln.Admin.Tests;

public sealed class RaysTests
{
    private static readonly TimeSpan Quarter = TimeSpan.FromSeconds(0.25);

    private static RayUse Use(string name, string? modId, int rays, int refused, int us) =>
        new(name, modId, rays, refused, TimeSpan.FromMicroseconds(us));

    private static RayReading Step(ulong step, params RayUse[] users) => new(step, users.Sum(u => u.Rays), users.Sum(u => u.Refused),
        TimeSpan.FromMicroseconds(users.Sum(u => u.Time.TotalMicroseconds)), 64, TimeSpan.FromMicroseconds(500), users);

    [Fact]
    public void Each_step_counts_once_and_the_users_add_up_with_the_most_rays_first()
    {
        var t = new RayTally(TimeSpan.FromSeconds(1));
        Assert.False(t.Add(Quarter, Step(10, Use("Kiln", null, 1, 0, 10), Use("Ray test", "ray-test", 2, 1, 20))));
        Assert.False(t.Add(Quarter, Step(10, Use("Kiln", null, 1, 0, 10), Use("Ray test", "ray-test", 2, 1, 20))));  // read twice
        Assert.False(t.Add(Quarter, null));  // a step without a reading
        Assert.True(t.Add(Quarter, Step(11, Use("Ray test", "ray-test", 4, 0, 40), Use("Owner 7", null, 0, 2, 0))));
        Assert.Equal(
        [
            "rays in 1.0 s (2 steps): 7 rays, 3 refused, 70 µs ray time (a step may use 64 rays and 500 µs)",
            "the budget ran out in 2 of 2 steps",
            "busiest step 11: 4 rays, 2 refused, 40 µs",
            "  Ray test (ray-test): 6 rays, 1 refused, 60 µs",
            "  Kiln: 1 ray, 0 refused, 10 µs",
            "  Owner 7: 0 rays, 2 refused, 0 µs",
        ], t.Lines());
    }

    [Fact]
    public void A_mod_named_as_its_id_is_shown_once_and_long_times_in_milliseconds()
    {
        var t = new RayTally(Quarter);
        Assert.True(t.Add(Quarter, Step(3, Use("tool", "tool", 64, 0, 12_500))));
        Assert.Equal("  tool: 64 rays, 0 refused, 12.5 ms", t.Lines().Last());
        Assert.EndsWith("(a step may use 64 rays and 500 µs)", t.Lines().First());
        Assert.Equal("the budget never ran out", t.Lines().ElementAt(1));
    }

    [Fact]
    public void Steps_without_rays_say_none_were_used_and_no_reading_says_so()
    {
        var quiet = new RayTally(Quarter);
        quiet.Add(Quarter, Step(5));
        Assert.Equal(["rays in 0.3 s (1 step): none used (a step may use 64 rays and 500 µs)"], quiet.Lines());
        var none = new RayTally(Quarter);
        none.Add(Quarter, null);
        none.Add(Quarter, Step(0));  // a world's first step: nothing finished yet
        Assert.Equal(["rays: no reading in 0.5 s: no world runs, or kiln.queries has no ray budget here"], none.Lines());
    }

    [Fact]
    public void More_users_than_shown_end_in_one_line()
    {
        var t = new RayTally(Quarter);
        t.Add(Quarter, Step(2, [.. Enumerable.Range(1, RayTally.MaxUsersShown + 3).Select(i => Use($"Mod {i}", $"mod-{i}", 100 - i, 0, 1))]));
        var lines = t.Lines().ToList();
        Assert.Equal("  Mod 1 (mod-1): 99 rays, 0 refused, 1 µs", lines[3]);
        Assert.Equal("  and 3 more", lines[^1]);
        Assert.Equal(3 + RayTally.MaxUsersShown + 1, lines.Count);
    }

    // ---------------------------------------------------------------------------------------------- the command
    // In a harness, each in its own load context as this project's other harness tests: a harness in the shared one
    // makes Kiln.Saves look present to GameRestartHostTests, which runs beside it.

    [Fact]
    public void The_command_adds_up_the_next_seconds_and_replies_once_to_the_admin() =>
        GodReleaseTests.RunIsolated(nameof(RaysScenarios.Command), typeof(RaysScenarios));

    [Fact]
    public void Where_the_answer_would_be_lost_the_command_says_so_at_once() =>
        GodReleaseTests.RunIsolated(nameof(RaysScenarios.WhereNobodyWaits), typeof(RaysScenarios));

    [Fact]
    public void Seconds_outside_1_to_60_are_refused() =>
        GodReleaseTests.RunIsolated(nameof(RaysScenarios.SecondsOutOfRange), typeof(RaysScenarios));
}

public static class RaysScenarios
{
    public sealed class RayAdmin : Mod
    {
        public override void OnLoad() => Commands.RegisterAll(new RayCommands(Context.Tick, Context.Scheduler, Queries.RayUsage));
    }

    public sealed class Caster : Mod { }

    private static readonly WorldPosition A = new(10, 50, 10);

    public static void Command()
    {
        using var kiln = new KilnHarness();
        kiln.Queries.Voxels = _ => FakeVoxelAnswer.Clear;
        kiln.Queries.MaxRaysPerStep = 1;
        kiln.Load<RayAdmin>(new ModManifest("ray-admin"));
        var caster = kiln.Load<Caster>(new ModManifest("ray-test") { Name = "Ray test" });
        var ada = kiln.Players.Join("Ada", 76561198000000001UL, PlayerPermissions.KickBan, position: A);
        kiln.Step(2);
        var started = kiln.RunCommand(ada, "rays 1");
        Assert.Null(started.Error);
        for (var i = 0; i < 3; i++)
        {
            Assert.True(kiln.As(caster, () => Queries.GroundBelow(A)).Ok);
            Assert.Equal("BudgetExceeded", kiln.As(caster, () => Queries.GroundBelow(A)).Reason);
            kiln.Step();
        }
        kiln.StepUntil(() => ada.Chat.Any(l => l.Text.Contains("rays in", StringComparison.Ordinal)), maxSteps: 100);
        var said = ada.Chat.Select(l => l.Text).ToList();
        Assert.Contains(said, l => l.StartsWith("[Server] rays in 1.0 s (", StringComparison.Ordinal) && l.Contains("): 3 rays, 3 refused, 0 µs ray time (a step may use 1 ray and 500 µs)", StringComparison.Ordinal));
        Assert.Contains(said, l => l.StartsWith("[Server] the budget ran out in 3 of ", StringComparison.Ordinal));
        Assert.Contains("[Server]   Ray test (ray-test): 3 rays, 3 refused, 0 µs", said);
        Assert.Single(said, l => l.Contains("rays in", StringComparison.Ordinal));
    }

    // The console folder writes a command's result after 10 s with or without its reply; a dashboard's line does not wait at all.
    public static void WhereNobodyWaits()
    {
        using var kiln = new KilnHarness();
        kiln.Load<RayAdmin>(new ModManifest("ray-admin"));
        var ada = kiln.Players.Join("Ada", 76561198000000001UL, PlayerPermissions.KickBan, position: A);
        kiln.Step();
        Assert.Contains("at most 8 from the console", kiln.RunCommand("rays 9").Error, StringComparison.Ordinal);
        Assert.Null(kiln.RunCommand("rays 8").Error);
        Assert.Null(kiln.RunCommand("rays").Error);
        Assert.Contains("a dashboard does not wait", kiln.RunCommand(CommandSource.Remote("dashboard"), "rays").Error, StringComparison.Ordinal);
        Assert.Null(kiln.RunCommand(ada, "rays 60").Error);
    }

    public static void SecondsOutOfRange()
    {
        using var kiln = new KilnHarness();
        kiln.Load<RayAdmin>(new ModManifest("ray-admin"));
        var ada = kiln.Players.Join("Ada", 76561198000000001UL, PlayerPermissions.KickBan, position: A);
        kiln.Step();
        foreach (var line in new[] { "rays 0", "rays 61" })
            Assert.Contains("seconds: 1 to 60", kiln.RunCommand(ada, line).Error, StringComparison.Ordinal);
    }
}
