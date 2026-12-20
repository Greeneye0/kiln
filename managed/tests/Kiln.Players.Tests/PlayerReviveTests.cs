// SPDX-License-Identifier: MIT
// Players.Revive and Players.IsDowned (since 0.2.0-dev.33.23): the argument rules, the result, and what reaches the runner
// (Kiln.Abilities' revive program) over StartRevive's seams. The game's own revive is the lab's.
using Xunit;

namespace Kiln.PlayerTests;

public sealed class PlayerReviveTests
{
    private static readonly EntityId Ada = new(101), Bo = new(102), Wolf = new(301);

    private sealed class Runner
    {
        public readonly List<(EntityId Player, float Share, EntityId Reviver)> Calls = [];

        public Task<PlayerReviveResult> Run(EntityId player, float share, EntityId reviver)
        {
            Calls.Add((player, share, reviver));
            return Task.FromResult(new PlayerReviveResult(player, true, null, 75, 150));
        }
    }

    private static Task<PlayerReviveResult> Start(Runner? runner, EntityId player, EntityId reviver = default, bool? downed = true) =>
        Players.StartRevive(player, 0.5f, reviver, runner is null ? null : runner.Run, p => p == Ada || p == Bo, _ => downed);

    [Theory]
    [InlineData(0f)]
    [InlineData(-0.25f)]
    [InlineData(1.01f)]
    [InlineData(float.NaN)]
    [InlineData(float.PositiveInfinity)]
    public void A_share_that_is_not_above_0_and_at_most_1_is_refused(float share)
    {
        var e = Assert.Throws<ArgumentOutOfRangeException>(() => Players.CheckReviveArguments(Ada, share));
        Assert.Equal("healthShare", e.ParamName);
    }

    [Fact]
    public void No_player_is_refused_and_any_share_up_to_all_is_taken()
    {
        Assert.Equal("player", Assert.Throws<ArgumentException>(() => Players.CheckReviveArguments(EntityId.None, 0.5f)).ParamName);
        Players.CheckReviveArguments(Ada, 1f);
        Players.CheckReviveArguments(Ada, 0.001f);
    }

    [Fact]
    public async Task A_downed_player_goes_to_the_runner_with_the_share_and_the_reviver()
    {
        var runner = new Runner();
        var r = await Start(runner, Ada, Bo);
        Assert.Equal([(Ada, 0.5f, Bo)], runner.Calls);
        Assert.True(r.Ok);
        Assert.Null(r.Reason);
        Assert.Equal((75, 150), (r.Health, r.HealthMax));
        Assert.Equal("Revived", r.DisplayName);
        Assert.Equal($"Revived {Ada} (75/150 health)", r.ToString());
    }

    [Fact]
    public async Task A_player_who_revives_themselves_is_a_revive_with_no_reviver()
    {
        var runner = new Runner();
        await Start(runner, Ada, Ada);
        await Start(runner, Ada);
        Assert.Equal([(Ada, 0.5f, EntityId.None), (Ada, 0.5f, EntityId.None)], runner.Calls);
    }

    [Fact]
    public async Task A_player_who_is_not_downed_or_not_a_player_is_a_result_that_says_why_and_runs_nothing()
    {
        var runner = new Runner();
        var standing = await Start(runner, Ada, downed: false);
        Assert.Equal((false, Players.NotDownedText), (standing.Ok, standing.Reason));
        var unread = await Start(runner, Ada, downed: null);
        Assert.Equal((false, Players.NotDownedText), (unread.Ok, unread.Reason));
        var wolf = await Start(runner, Wolf);
        Assert.Equal((false, Players.NotPlayerText), (wolf.Ok, wolf.Reason));
        Assert.Empty(runner.Calls);
        Assert.Equal("Not revived", wolf.DisplayName);
        Assert.Equal($"Not revived {Wolf}: {Players.NotPlayerText}", wolf.ToString());
        Assert.Equal((-1, -1), (wolf.Health, wolf.HealthMax));
    }

    [Fact]
    public async Task Without_Kiln_Abilities_nothing_runs_the_revive_and_the_result_says_so()
    {
        var r = await Start(null, Ada);
        Assert.False(r.Ok);
        Assert.Contains("Kiln.Abilities", r.Reason);
    }

    [Fact]
    public void Nobody_is_downed_and_the_row_has_the_players_name()
    {
        Assert.False(Players.IsDowned(EntityId.None));
        Assert.Equal("players.revive", Players.ReviveCapability);
        var revive = typeof(Players).GetMethod(nameof(Players.Revive))!;
        Assert.Equal(Players.ReviveCapability,
            ((RequiresCapabilityAttribute)Attribute.GetCustomAttribute(revive, typeof(RequiresCapabilityAttribute))!).Name);
        Assert.NotNull(Attribute.GetCustomAttribute(revive, typeof(ServerOnlyAttribute)));
        Assert.NotNull(Attribute.GetCustomAttribute(revive, typeof(TickThreadOnlyAttribute)));
    }
}
