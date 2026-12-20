// SPDX-License-Identifier: MIT
// A Hold's Leash (since 1.0, VillagerFights.Leash.cs): a guard lets an enemy go that leaves it, walks back to his post and takes on others.
using Xunit;

namespace Kiln.Blocks.Tests;

public sealed partial class VillagerFightTests
{
    private static readonly EntityId Wolf = new(4002);
    private static readonly VillagerFightOrder.Hold Guard = new(Home);  // the defaults: Radius 15, Leash 30

    private static WorldPosition East(double metres) => Home with { X = Home.X + metres };

    private static (Game G, VillagerFights F, ModContext Mod) OnGuard(VillagerFightOrder? order = null)
    {
        var (g, f, mod) = Setup();
        var r = f.Fight(V(Gunther), order ?? Guard, new VillagerFightOptions(), mod);
        Assert.True(r.Ok, r.Reason);
        g.Calls.Clear();
        return (g, f, mod);
    }

    private static void Next(Game g, VillagerFights f, long ms = VillagerFights.PumpMs)
    {
        g.Now += ms;
        f.Pump();
    }

    // the game's pick among the enemies that stand in the world: the nearest to him he does not ignore
    private static void Pick(Game g, EntityId guard, params EntityId[] enemies)
    {
        if (g.Targets.ContainsKey(guard)) return;
        var seen = enemies.Where(x => g.Positions.ContainsKey(x) && !g.Dead.Contains(x) && !g.Marks.Contains((guard, x))).ToList();
        if (seen.Count > 0) g.Targets[guard] = seen.MinBy(x => g.Positions[x].DistanceTo(g.Positions[guard]));
    }

    [Fact]
    public void AGuardLetsAnEnemyGoThatLeavesHisLeashWalksBackAndTakesOnAnother()
    {
        var (g, f, _) = OnGuard();
        g.Positions[Gunther] = East(27);
        g.Positions[Vukah] = East(29.9);
        g.Targets[Gunther] = Vukah;
        Next(g, f);
        Assert.Empty(g.Calls);  // on the leash: his fight
        g.Positions[Vukah] = East(30.1);
        Next(g, f);
        Assert.Equal([$"ignore {Gunther} {Vukah}", $"leave {Gunther} {Vukah}", $"return to post {Home}"], g.Calls);  // and walks back at once
        // another one near the post, on his way there: his fight, though the first still stands where it stood
        g.Positions[Wolf] = East(10);
        Pick(g, Gunther, Vukah, Wolf);
        Assert.Equal(Wolf, g.Targets[Gunther]);
        g.Calls.Clear();
        for (var i = 0; i < 40; i++) Next(g, f);
        Assert.Empty(g.Calls);
        // and the first one once it comes to him
        g.Targets.Remove(Gunther);
        g.Positions.Remove(Wolf);
        g.Positions[Gunther] = Home;
        g.Positions[Vukah] = East(12);
        Next(g, f);
        Pick(g, Gunther, Vukah);
        Assert.Equal(Vukah, g.Targets[Gunther]);
        Next(g, f);
        Assert.Equal([$"see {Gunther} {Vukah}"], g.Calls);
    }

    [Fact]
    public void TheLeashIsMeasuredFromThePostInAStraightLineAsTheGameDoes()
    {
        var (g, f, _) = OnGuard();
        g.Positions[Gunther] = East(20);
        g.Positions[Vukah] = East(20) with { Y = Home.Y + 23 };  // 20 across and 23 up: 30.5 m
        g.Targets[Gunther] = Vukah;
        Next(g, f);
        Assert.Contains((Gunther, Vukah), g.Marks);
    }

    [Theory]
    [InlineData(1_000)]
    [InlineData(4_000)]
    [InlineData(12_000)]
    public void AnEnemyThatWalksToAndFroAcrossTheEdgeTurnsHimRoundOnce(int periodMs)
    {
        var (g, f, _) = OnGuard();
        g.Positions[Gunther] = East(20);
        for (var t = 0; t < 300_000; t += (int)VillagerFights.PumpMs)
        {
            g.Positions[Vukah] = East(30 * (0.95 + 0.1 * Math.Sin(2 * Math.PI * t / periodMs)));  // 85 % to 105 % of his leash
            Pick(g, Gunther, Vukah);
            Next(g, f);
        }
        Assert.Single(g.Calls, c => c.StartsWith("ignore "));
        Assert.Single(g.Calls, c => c.StartsWith("leave "));
        Assert.DoesNotContain(g.Calls, c => c.StartsWith("see "));
    }

    [Fact]
    public void AnEnemyThatComesBackIsHisAgainAtOnceWellInsideAndNearTheEdgeOnceItHasStayed()
    {
        var (g, f, _) = OnGuard();
        g.Positions[Vukah] = East(31);
        g.Targets[Gunther] = Vukah;
        Next(g, f);
        Assert.Contains((Gunther, Vukah), g.Marks);
        g.Positions[Vukah] = East(24.1);
        Next(g, f);
        Assert.Contains((Gunther, Vukah), g.Marks);
        g.Positions[Vukah] = East(24);
        Next(g, f);
        Assert.Empty(g.Marks);

        g.Positions[Vukah] = East(31);
        g.Targets[Gunther] = Vukah;
        Next(g, f);
        g.Positions[Vukah] = East(29);
        Next(g, f);  // inside from here on
        Next(g, f, VillagerFights.LeashBackAfterMs - VillagerFights.PumpMs);
        Assert.Contains((Gunther, Vukah), g.Marks);
        g.Positions[Vukah] = East(31);  // out again: the time starts over
        Next(g, f);
        g.Positions[Vukah] = East(29);
        Next(g, f);
        Next(g, f, VillagerFights.LeashBackAfterMs - VillagerFights.PumpMs);
        Assert.Contains((Gunther, Vukah), g.Marks);
        Next(g, f);
        Assert.Empty(g.Marks);
    }

    private static (Game G, VillagerFights F, ModContext Mod) Marked()
    {
        var all = OnGuard();
        all.G.Positions[Vukah] = East(31);
        all.G.Targets[Gunther] = Vukah;
        Next(all.G, all.F);
        Assert.Equal([(Gunther, Vukah)], all.G.Marks);
        return all;
    }

    [Fact]
    public void WhatHeIgnoresGoesWithHisOrder()
    {
        foreach (var next in new VillagerFightOrder[]
                 {
                     new VillagerFightOrder.Hold(Home, 15, 31), new VillagerFightOrder.Hold(East(1)), new VillagerFightOrder.Watch(Home),
                     new VillagerFightOrder.Escort(Player), new VillagerFightOrder.Attack(Vukah),
                 })
        {
            var (g, f, mod) = Marked();
            g.Foes.Add((Vukah, East(31)));
            Assert.True(f.Order(V(Gunther), next, mod).Ok);
            Assert.Empty(g.Marks);
        }
        var stood = Marked();
        Assert.True(stood.F.Stand(Gunther, stood.Mod).Ok);
        Assert.Empty(stood.G.Marks);

        var downed = Marked();
        downed.F.OnDowned(Gunther, Wolf);
        Assert.Empty(downed.G.Marks);

        var unloaded = Marked();
        unloaded.G.Retired[unloaded.Mod]();
        Assert.Empty(unloaded.G.Marks);

        var gone = Marked();
        gone.G.Positions.Remove(Gunther);
        Next(gone.G, gone.F);
        Assert.Empty(gone.G.Marks);

        var walked = Marked();  // his walk (GoTo) ended with him gone and his id another entity's: only the order it saw is forgotten
        Assert.Null(walked.F.ForgetWalkOrder(Gunther, new object()));
        Assert.NotEmpty(walked.G.Marks);
        walked.F.ForgetWalkOrder(Gunther, walked.F.WalkView(Gunther)!.Value.Generation!)!();
        Assert.Empty(walked.G.Marks);

        var refused = Marked();  // the game refuses a part of his next order: he is a civilian without one
        refused.G.CombatThrows = () => "features: unavailable";
        Assert.False(refused.F.Order(V(Gunther), new VillagerFightOrder.Hold(Home, 15, 31), refused.Mod).Ok);
        Assert.Empty(refused.G.Marks);
    }

    [Fact]
    public void TheSameOrderSentAgainGoesOn()
    {
        // a mod that sends its Hold every second: each time he would turn to the enemy beyond his leash again
        var (g, f, mod) = Marked();
        for (var i = 0; i < 30; i++)
        {
            Assert.True(f.Fight(V(Gunther), new VillagerFightOrder.Hold(Home), new VillagerFightOptions(), mod).Ok);
            Pick(g, Gunther, Vukah);
            Next(g, f, 1000);
        }
        Assert.Single(g.Calls, c => c.StartsWith("leave "));
    }

    [Fact]
    public void AnEnemyThatIsGoneOrDeadIsForgottenAndItsIdMeansNobodyAfterwards()
    {
        var (g, f, _) = Marked();
        g.Dead.Add(Vukah);
        Next(g, f);
        Assert.Empty(g.Marks);

        (g, f, _) = Marked();
        g.Positions.Remove(Vukah);
        Next(g, f);
        Assert.Empty(g.Marks);

        // alive, but the game cannot say where it is: gone for this as well, not taken for one at the world's origin
        (g, f, _) = Marked();
        g.Unplaced.Add(Vukah);
        Next(g, f);
        Assert.Empty(g.Marks);

        // the id names another enemy before Kiln looks again: kiln.npcai dropped the mark with the first one, so he may pick it, and
        // where it stands beyond the leash as well it is marked anew
        (g, f, _) = Marked();
        g.Marks.Clear();
        g.Targets[Gunther] = Vukah;
        Next(g, f);
        Assert.Equal([(Gunther, Vukah)], g.Marks);
        Assert.Equal(2, g.Calls.Count(c => c.StartsWith("leave ")));
    }

    [Fact]
    public void OneGuardsLeashIsHisAlone()
    {
        var (g, f, mod) = Marked();
        var other = NewMod("town-watch");
        Assert.True(f.Fight(V(Hannah), new VillagerFightOrder.Hold(East(20)), new VillagerFightOptions(), other).Ok);
        g.Targets[Hannah] = Vukah;  // 11 m from her post
        for (var i = 0; i < 10; i++) Next(g, f);
        Assert.Equal([(Gunther, Vukah)], g.Marks);
        Assert.Equal(Vukah, g.Targets[Hannah]);
        Assert.True(f.Stand(Hannah, other).Ok);
        Assert.Equal([(Gunther, Vukah)], g.Marks);
        Assert.True(f.Stand(Gunther, mod).Ok);
        Assert.Empty(g.Marks);
    }

    [Fact]
    public void WithoutALeashNothingOfItRuns()
    {
        foreach (var order in new VillagerFightOrder[]
                 {
                     new VillagerFightOrder.Hold(Home, Leash: double.PositiveInfinity), new VillagerFightOrder.Hold(Home, Leash: 1e300),
                     new VillagerFightOrder.Watch(Home),
                 })
        {
            var (g, f, _) = OnGuard();
            g.Foes.Add((Wolf, East(5)));
            Assert.True(f.Fight(V(Gunther), order, new VillagerFightOptions(), f.Get(Gunther) is null ? null : g.Retired.Keys.Single()).Ok);
            Next(g, f, VillagerFights.WatchMs);  // a Watch: his alarm
            g.Calls.Clear();
            g.Positions[Gunther] = East(400);
            g.Positions[Vukah] = East(500);
            g.Targets[Gunther] = Vukah;
            var reads = g.PositionReads;
            for (var i = 0; i < 20; i++) Next(g, f);
            Assert.Empty(g.Calls);
            Assert.Equal(20, g.PositionReads - reads);  // his own place, as before
            Assert.Empty(g.Marks);
        }
    }

    [Fact]
    public void TheGameIsToldTheLeashAndAWatchHasNone()
    {
        var (g, f, mod) = Setup();
        Assert.True(f.Fight(V(Gunther), new VillagerFightOrder.Hold(Home, 10, 5000), new VillagerFightOptions(), mod).Ok);
        Assert.Contains($"post {Home} 10 5000", g.Calls);  // no upper limit of Kiln's
        g.Foes.Add((Vukah, East(5)));
        Assert.True(f.Fight(V(Gunther), new VillagerFightOrder.Watch(Home), new VillagerFightOptions(), mod).Ok);
        Next(g, f, VillagerFights.WatchMs);
        Assert.Contains(g.Calls, c => c == $"post {Home} 25 {double.PositiveInfinity}");
        Assert.Contains("EnemySettings.maxTargetDistanceToHomeZone", GameVillagerCombat.Holds(Guard, new VillagerFightOptions(), fighting: true));
        foreach (var free in new VillagerFightOrder[] { new VillagerFightOrder.Hold(Home, Leash: double.PositiveInfinity), new VillagerFightOrder.Watch(Home) })
            Assert.DoesNotContain("EnemySettings.maxTargetDistanceToHomeZone", GameVillagerCombat.Holds(free, new VillagerFightOptions(), fighting: true));
        Assert.DoesNotContain("EnemySettings.maxTargetDistanceToHomeZone", GameVillagerCombat.Holds(Guard, new VillagerFightOptions(), fighting: false));
    }

    // ---- his own leash (NpcBlock.AI's, VillagerFights.OwnLeash) ----

    [Fact]
    public void HisOwnLeashCountsInAHoldWhereItIsTheShorter()
    {
        var (g, f, mod) = Setup();
        var mind = new object();
        f.OwnLeash(Gunther, mind, 20);  // before any order
        Assert.True(f.Fight(V(Gunther), Guard, new VillagerFightOptions(), mod).Ok);
        Assert.Contains($"post {Home} 15 20", g.Calls);
        Assert.Contains("EnemySettings.maxTargetDistanceToHomeZone", f.OrderHolds(Gunther)!);
        g.Positions[Vukah] = East(21);
        g.Targets[Gunther] = Vukah;
        Next(g, f);
        Assert.Equal([(Gunther, Vukah)], g.Marks);
        Assert.True(f.Ignores(Gunther, Vukah));
        // another one's word does not take it off, his mind's does: the order's 30 m again, and inside that the enemy is his again
        f.OwnLeash(Gunther, new object(), null);
        Assert.DoesNotContain(g.Calls, c => c.StartsWith("leash ", StringComparison.Ordinal));
        f.OwnLeash(Gunther, mind, null);
        Assert.Equal($"leash {Gunther} 30", g.Calls[^1]);
        Next(g, f);
        Assert.Empty(g.Marks);
        Assert.False(f.Ignores(Gunther, Vukah));
        f.OwnLeash(Gunther, mind, 50);  // the longer of the two changes nothing
        Assert.Equal($"leash {Gunther} 30", g.Calls[^1]);
    }

    [Fact]
    public void HisOwnLeashHoldsHimInAWatchAndGoesWithIt()
    {
        var (g, f, mod) = Setup();
        var mind = new object();
        g.Foes.Add((Wolf, East(5)));
        Assert.True(f.Fight(V(Gunther), new VillagerFightOrder.Watch(Home), new VillagerFightOptions(), mod).Ok);
        f.OwnLeash(Gunther, mind, 40);
        Assert.DoesNotContain(g.Calls, c => c.StartsWith("leash ", StringComparison.Ordinal));  // a civilian now: at his alarm
        Next(g, f, VillagerFights.WatchMs);
        Assert.Contains($"post {Home} 25 40", g.Calls);
        Assert.Contains("EnemySettings.maxTargetDistanceToHomeZone", f.OrderHolds(Gunther)!);  // a Watch's own: his leash alone
        g.Positions[Vukah] = East(41);
        g.Targets[Gunther] = Vukah;
        Next(g, f);
        Assert.Equal([(Gunther, Vukah)], g.Marks);
        f.OwnLeash(Gunther, mind, null);   // no limit any more
        Assert.Equal($"leash {Gunther} {double.PositiveInfinity}", g.Calls[^1]);
        Assert.DoesNotContain("EnemySettings.maxTargetDistanceToHomeZone", f.OrderHolds(Gunther)!);
        Next(g, f);
        Assert.Empty(g.Marks);
        g.Targets[Gunther] = Vukah;
        Next(g, f);
        Assert.Empty(g.Marks);
    }

    [Fact]
    public void InAnEscortItCountsFromThePlayerWhereverTheyAre()
    {
        var (g, f, mod) = Setup();
        var mind = new object();
        g.Positions[Player] = East(100);
        Assert.True(f.Fight(V(Gunther), new VillagerFightOrder.Escort(Player), new VillagerFightOptions(), mod).Ok);
        f.OwnLeash(Gunther, mind, 25);
        Assert.DoesNotContain(g.Calls, c => c.StartsWith("leash ", StringComparison.Ordinal));  // the game has none for an escort
        g.Positions[Vukah] = East(120);
        g.Targets[Gunther] = Vukah;
        Next(g, f);
        Assert.Empty(g.Marks);             // 20 m from the player, 120 from his home
        g.Positions[Player] = East(90);    // the player walks on
        Next(g, f);
        Assert.Equal([(Gunther, Vukah)], g.Marks);
        g.Positions[Player] = East(110);   // and back
        Next(g, f);
        Assert.Empty(g.Marks);
        g.Positions[Player] = East(90);
        g.Targets[Gunther] = Vukah;
        Next(g, f);
        Assert.NotEmpty(g.Marks);
        f.OwnLeash(Gunther, mind, null);
        Next(g, f);
        Assert.Empty(g.Marks);
        Assert.DoesNotContain("EnemySettings.maxTargetDistanceToHomeZone", f.OrderHolds(Gunther)!);
    }

    [Fact]
    public void AnAttackOrderGoesAsFarAsItsEnemyDoes()
    {
        var (g, f, mod) = Setup();
        f.OwnLeash(Gunther, new object(), 10);
        g.Positions[Vukah] = East(80);
        Assert.True(f.Fight(V(Gunther), new VillagerFightOrder.Attack(Vukah), new VillagerFightOptions(), mod).Ok);
        g.Targets[Gunther] = Vukah;
        for (var i = 0; i < 8; i++) Next(g, f);
        Assert.Empty(g.Marks);
        Assert.Equal(Vukah, g.Targets[Gunther]);
    }

    [Fact]
    public void HisOwnLeashIsForThisWorldOnly()
    {
        var (g, f, mod) = Setup();
        f.OwnLeash(Gunther, new object(), 20);
        g.World++;  // the next world: the id is somebody else's
        Assert.True(f.Fight(V(Gunther), Guard, new VillagerFightOptions(), mod).Ok);
        Assert.Contains($"post {Home} 15 30", g.Calls);
    }

    [Theory]
    [InlineData(14.9)]
    [InlineData(0)]
    [InlineData(-30)]
    [InlineData(double.NaN)]
    [InlineData(double.NegativeInfinity)]
    public void ALeashBelowTheRadiusIsRefusedByName(double leash)
    {
        var (_, f, mod) = Setup();
        var x = Assert.Throws<ArgumentOutOfRangeException>(() => f.Fight(V(Gunther), new VillagerFightOrder.Hold(Home, 15, leash), new VillagerFightOptions(), mod));
        Assert.Equal("Leash", x.ParamName);
        Assert.Contains("Radius (15)", x.Message);
    }

    [Fact]
    public void WhereHeCannotBeMadeToIgnoreOneHeKeepsTheTargetTheGameGivesHim()
    {
        // forgetting alone would make him pick it again, four times a second
        var (g, f, _) = OnGuard();
        g.MarksHere = false;
        g.Positions[Vukah] = East(31);
        g.Targets[Gunther] = Vukah;
        for (var i = 0; i < 10; i++) Next(g, f);
        Assert.Empty(g.Calls);
        Assert.Equal(Vukah, g.Targets[Gunther]);
    }
}
