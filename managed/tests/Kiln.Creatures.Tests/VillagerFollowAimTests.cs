// SPDX-License-Identifier: MIT
// Living Legends #45 (0.2.0-dev.32): a follower's GoTo is aimed again at where the target is now while he walks, so he
// does not stop at the old point and idle; Villager.FollowWith's StartDistance sets him off sooner. The walk is played
// by hand here (positions set between Kiln's looks), not by the fake world's step, which lands a walk at once.
using Xunit;

namespace Kiln.CreaturesTests;

public sealed class VillagerFollowAimTests
{
    private static readonly WorldPosition Origin = new(1000, 50, 1000);
    private static readonly EntityId Player = new(7);

    private static (FakeVillagerWorld W, VillagerFollows F, Villager V) Setup()
    {
        var w = new FakeVillagerWorld();
        var v = w.Add(2001, Origin);
        w.Others[Player] = At(3);
        return (w, new VillagerFollows(w), v);
    }

    private static WorldPosition At(double x) => Origin with { X = Origin.X + x };

    private static List<string> GoTos(FakeVillagerWorld w) => [.. w.Commands.Where(c => c.StartsWith("goto"))];

    // one of Kiln's looks, after ms of the game: him and the target where the walk put them
    private static void Look(FakeVillagerWorld w, VillagerFollows f, double him, double target, long ms = 500)
    {
        w.NowMs += ms;
        w.Npcs[new EntityId(2001)].Position = At(him);
        w.Others[Player] = At(target);
        f.Pump();
    }

    [Fact]
    public void While_he_walks_the_goto_is_aimed_again_at_where_the_target_is_now()
    {
        var (w, f, v) = Setup();
        f.Follow(v, Player, 4, 40, owner: null);
        Look(w, f, 0, 10);                  // 10 m: beyond distance + 2, he sets off
        Assert.Equal([$"goto 2001 {At(10)}"], GoTos(w));
        Look(w, f, 3, 12.5);                // the player went on 2.5 m: aimed again
        Assert.Equal($"goto 2001 {At(12.5)}", GoTos(w)[^1]);
        Look(w, f, 6, 13);                  // half a metre since: the walk goes on as it is
        Assert.Equal(2, GoTos(w).Count);
        Look(w, f, 9, 14.6);                // 5.6 m away (within distance + 2) and 2.1 m on: aimed again, no stop
        Assert.Equal($"goto 2001 {At(14.6)}", GoTos(w)[^1]);
        Look(w, f, 11.5, 15);               // within distance: he lets that walk end
        Assert.Equal(3, GoTos(w).Count);
        Look(w, f, 12, 15.5);               // 3.5 m: standing by
        Look(w, f, 12, 17.5);               // 5.5 m: not yet (distance + 2 sets him off again)
        Assert.Equal(3, GoTos(w).Count);
        Look(w, f, 12, 18.5);
        Assert.Equal($"goto 2001 {At(18.5)}", GoTos(w)[^1]);
    }

    [Fact]
    public void At_his_aim_with_the_target_still_beyond_distance_he_is_aimed_again()
    {
        var (w, f, v) = Setup();
        f.Follow(v, Player, 4, 40, owner: null);
        Look(w, f, 0, 10);
        Look(w, f, 5, 11);                  // the player 1 m on, 6 m away, he 5 m short of his aim: the walk goes on
        Assert.Single(GoTos(w));
        Look(w, f, 7.5, 11.9);              // 2.5 m from his aim (he stops there), the player 1.9 m on and 4.4 m away
        Assert.Equal($"goto 2001 {At(11.9)}", GoTos(w)[^1]);
    }

    [Fact]
    public void A_stationary_target_at_an_already_reached_aim_does_not_restart_the_path()
    {
        var (w, f, v) = Setup();
        f.Follow(v, Player, 1, 40, owner: null);
        Look(w, f, 0, 10);
        Look(w, f, 7.2, 10);
        Look(w, f, 7.2, 10);
        Assert.Single(GoTos(w));
    }

    [Fact]
    public void A_standing_target_whose_position_drifts_a_little_does_not_restart_the_path()
    {
        // a standing player's (or creature's) position moves by a hair from one look to the next: no new walk each time
        var (w, f, v) = Setup();
        f.Follow(v, Player, 1, 40, owner: null);
        Look(w, f, 0, 10);
        for (var i = 1; i <= 6; i++) Look(w, f, 7.2, 10 + (i % 2 == 0 ? 0.001 : 0.02));
        Assert.Single(GoTos(w));
        // a real step on (more than a drift, less than ReAimMetres) at his aim, the target still beyond distance: aimed again
        Look(w, f, 7.2, 11);
        Assert.Equal($"goto 2001 {At(11)}", GoTos(w)[^1]);
    }

    [Fact]
    public void He_is_aimed_again_at_most_every_half_second()
    {
        var (w, f, v) = Setup();
        f.Follow(v, Player, 4, 40, owner: null);
        w.NowMs = 10_000;
        for (var i = 0; i < 20; i++) Look(w, f, i * 0.6, 10 + i * 0.7, ms: 100);  // 7 m/s for 2 s, a look every 100 ms
        Assert.InRange(GoTos(w).Count, 2, 5);
    }

    [Fact]
    public void A_follow_keeps_its_start_at_distance_plus_two()
    {
        var (w, f, v) = Setup();
        f.Follow(v, Player, 4, 40, owner: null);
        Look(w, f, 0, 5.9);
        Assert.Empty(GoTos(w));
        Look(w, f, 0, 6.1);
        Assert.Single(GoTos(w));
    }

    [Fact]
    public void A_start_distance_sets_him_off_sooner()
    {
        var (w, f, v) = Setup();
        f.Follow(v, Player, 4, 40, owner: null, start: 4.5);
        Look(w, f, 0, 4.4);
        Assert.Empty(GoTos(w));
        Look(w, f, 0, 4.7);
        Assert.Equal([$"goto 2001 {At(4.7)}"], GoTos(w));
    }

    [Fact]
    public void Without_re_aiming_it_is_the_follow_of_before()
    {
        var (w, f, v) = Setup();
        f.Follow(v, Player, 4, 40, owner: null, reAim: false);
        Look(w, f, 0, 10);
        Assert.Single(GoTos(w));
        Look(w, f, 3, 9.5, ms: 1000);       // beyond distance + 2: a GoTo at each look, once a second
        Assert.Equal(2, GoTos(w).Count);
        Look(w, f, 6, 11.5, ms: 1000);      // 5.5 m and 2.5 m on: no GoTo (within distance + 2)
        Assert.Equal(2, GoTos(w).Count);
    }

    [Fact]
    public void A_stay_is_looked_at_once_a_second_as_before()
    {
        var (w, f, v) = Setup();
        Assert.True(f.Stay(v, owner: null));
        var sent = GoTos(w).Count;
        w.Npcs[v.Entity].Position = At(10);
        w.NowMs += 600;
        f.Pump();                           // the stay's first look is a second after it began
        Assert.Equal(sent, GoTos(w).Count);
        w.NowMs += 500;
        f.Pump();
        Assert.Equal(sent + 1, GoTos(w).Count);
    }

    [Theory]
    [InlineData(4, 3.9)]                    // a start nearer than the distance
    [InlineData(4, double.NaN)]
    [InlineData(4, double.PositiveInfinity)]
    [InlineData(double.NaN, null)]
    [InlineData(-1, null)]
    public void FollowWith_refuses_options_out_of_range(double distance, double? start)
    {
        var o = new VillagerFollowOptions { Distance = distance, StartDistance = start };
        Assert.Throws<ArgumentOutOfRangeException>(() => VillagerFollows.Check(o));
        Assert.Throws<ArgumentNullException>(() => VillagerFollows.Check(null!));
    }

    [Fact]
    public void FollowWiths_defaults_are_Follows()
    {
        var o = VillagerFollowOptions.Default;
        Assert.Equal(4, o.Distance);
        Assert.Equal(40, o.CatchUp);
        Assert.Null(o.StartDistance);
        Assert.True(o.ReAim);
        VillagerFollows.Check(o);
        VillagerFollows.Check(new VillagerFollowOptions { Distance = 3, StartDistance = 3, CatchUp = 0 });
        // Distance below 1 m (non-negative) is accepted with a warning, without clamping to 1 m (W30).
        VillagerFollows.Check(new VillagerFollowOptions { Distance = 0.5, StartDistance = 0.5, CatchUp = 0 });
        VillagerFollows.Check(new VillagerFollowOptions { Distance = 0, CatchUp = 0 });
        var (w, f, v) = Setup();
        f.Follow(v, Player, 0.5, 40, owner: null, start: 0.5);
        w.Others[Player] = At(0.8);  // > 0.5 m (would NOT walk if silently clamped to 1 m)
        f.Pump();
        Assert.Single(GoTos(w));
    }
}
