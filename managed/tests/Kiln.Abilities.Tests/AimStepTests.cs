// SPDX-License-Identifier: MIT
// The cost of a step of kiln.AimPoint's cache and what it answers while it keeps the list of creatures between steps
// (AimScan, 0.2.0-dev.33.28: asked for all of it every step, the cache took 1 ms and 128 KB of every server step).
using System.Numerics;
using Xunit;

namespace Kiln.AbilitiesTests;

[Collection("aim step")]
public sealed class AimStepTests
{
    private static AimEntry Entry => AimCache.EntryOf(AimStepWorld.Caster)!;

    // steps until the cache has asked the world who has a Faction again, at 16 ms each
    private const int LookSteps = (int)(AimScan.CacheLookMs / 16) + 1;

    private static AimStepWorld World_(params float[] ranges)
    {
        var w = new AimStepWorld();
        foreach (var range in ranges) AimCache.Want(range);
        return w;
    }

    [Fact]
    public void A_step_with_1500_creatures_asks_the_world_now_and_then_and_allocates_little()
    {
        using var w = World_(20, 30, 40, 60);
        AimStepWorld.Scatter(1500, 250);
        for (var i = 0; i < 100; i++) w.Step();

        const int steps = 600;
        AimStepWorld.ResetCounts();
        var bytes = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < steps; i++) w.Step();
        bytes = GC.GetAllocatedBytesForCurrentThread() - bytes;

        // who has a Faction: a few times a second, not every step
        Assert.InRange(AimStepWorld.Finds, steps / LookSteps - 1, steps / LookSteps + 1);
        // places: all of them at a look, else only those near the view
        Assert.InRange(AimStepWorld.Places / (double)steps, 100, 200);
        Assert.InRange(bytes / (double)steps, 0, 5_000);
        Assert.NotNull(AimCache.EntryOf(AimStepWorld.Caster));
    }

    [Fact]
    public void The_first_creature_along_the_view_is_the_aim()
    {
        using var w = World_(40);
        AimStepWorld.Set(100, new WorldPosition(0, 0, 10));
        AimStepWorld.Set(101, new WorldPosition(0, 0, 20));
        w.Step();
        Assert.Equal(new EntityId(100), Entry.Body!.Value.Entity);
        Assert.Equal(9.5, Entry.Body!.Value.Distance, 4);
    }

    [Fact]
    public void A_creature_that_walked_into_the_view_since_the_last_look_is_found_where_it_stands()
    {
        using var w = World_(40);
        AimStepWorld.Set(100, new WorldPosition(8, 0, 10));
        w.Step();
        Assert.Null(Entry.Body);
        AimStepWorld.Set(100, new WorldPosition(0, 0, 12));
        AimStepWorld.ResetCounts();
        w.Step();
        Assert.Equal(0, AimStepWorld.Finds);  // no new look: its place was read at the cast
        Assert.Equal(new WorldPosition(0, 0, 12), Entry.Body!.Value.Feet);
    }

    [Fact]
    public void A_new_creature_stops_the_view_at_the_next_look()
    {
        using var w = World_(40);
        w.Step();
        AimStepWorld.Set(100, new WorldPosition(0, 0, 10));
        w.Step();
        Assert.Null(Entry.Body);
        for (var i = 0; i < LookSteps; i++) w.Step();
        Assert.Equal(new EntityId(100), Entry.Body!.Value.Entity);
    }

    [Fact]
    public void A_creature_that_is_gone_or_whose_id_went_elsewhere_stops_nothing()
    {
        using var w = World_(40);
        AimStepWorld.Set(100, new WorldPosition(0, 0, 10));
        AimStepWorld.Set(101, new WorldPosition(0, 0, 14));
        w.Step();
        Assert.Equal(new EntityId(100), Entry.Body!.Value.Entity);
        AimStepWorld.Remove(100);
        w.Step();
        Assert.Equal(new EntityId(101), Entry.Body!.Value.Entity);
        AimStepWorld.Set(101, new WorldPosition(200, 0, 14));  // the id is another entity now, far from the view
        w.Step();
        Assert.Null(Entry.Body);
    }

    [Fact]
    public void Players_AimPoint_sees_the_world_as_it_is_at_the_call()
    {
        using var w = World_(40);
        var start = new WorldPosition(0, 1.5, 0);
        AimEntityHit? Met() => AimQueries.World.FirstBody(new EntityId(AimStepWorld.Caster), start, Vector3.UnitZ, 40);
        Assert.Null(Met());
        AimStepWorld.Set(100, new WorldPosition(0, 0, 10));
        Assert.Equal(new EntityId(100), Met()!.Value.Entity);
        AimStepWorld.Set(101, new WorldPosition(0, 0, 6));
        Assert.Equal(new EntityId(101), Met()!.Value.Entity);
        AimStepWorld.Remove(101);
        Assert.Equal(new EntityId(100), Met()!.Value.Entity);
    }

    [Fact]
    public void Creatures_that_moved_less_than_the_slack_are_met_as_if_every_one_were_read()
    {
        using var w = new AimStepWorld();
        AimStepWorld.Remove(AimStepWorld.Caster);  // the creatures only: each has a body of its own here
        var random = new Random(7);
        double Next(double from, double to) => from + (to - from) * random.NextDouble();
        var bodies = new Dictionary<EntityId, AimBody>();
        var at = new Dictionary<EntityId, WorldPosition>();
        for (uint id = 100; id < 700; id++)
        {
            var feet = new WorldPosition(Next(-60, 60), Next(-20, 20), Next(-60, 60));
            var big = random.Next(5) == 0;
            bodies[new EntityId(id)] = new AimBody(big ? Next(1, 4) : 0.5, big ? Next(2, 10) : 2);
            at[new EntityId(id)] = feet;
            AimStepWorld.Set(id, feet);
        }
        var scan = new AimScan(long.MaxValue);  // one look, at the first call
        scan.Near(default, default, Vector3.UnitZ, 1, 0, 0);
        foreach (var id in at.Keys.ToList())
        {
            // anywhere within the slack, straight up to all of it
            var move = Vector3.Normalize(new Vector3((float)Next(-1, 1), (float)Next(-1, 1), (float)Next(-1, 1)))
                * (float)(random.Next(2) == 0 ? AimScan.MoveSlack - 0.01 : Next(0, AimScan.MoveSlack));
            at[id] = new WorldPosition(at[id].X + move.X, at[id].Y + move.Y, at[id].Z + move.Z);
            AimStepWorld.Set(id.Value, at[id]);
        }
        var everyone = at.Select(kv => (kv.Key, kv.Value)).ToList();
        var met = 0;
        for (var i = 0; i < 2000; i++)
        {
            var start = new WorldPosition(Next(-40, 40), Next(-10, 10), Next(-40, 40));
            var dir = Vector3.Normalize(new Vector3((float)Next(-1, 1), (float)Next(-0.5, 0.5), (float)Next(-1, 1)));
            var length = Next(1, 80);
            var all = AimEntities.First(start, dir, length, everyone, e => bodies[e]);
            var near = scan.Near(default, start, dir, length, 1, (ulong)i + 1);
            var some = AimEntities.First(start, dir, length, near, e => bodies[e]);
            Assert.Equal(all?.Entity, some?.Entity);
            Assert.Equal(all?.Distance, some?.Distance);
            if (all is not null) met++;
        }
        Assert.InRange(met, 200, 2000);  // the comparison met bodies, not only empty rays
    }

    [Fact]
    public void The_ranges_of_a_player_are_picked_as_before_when_many_are_asked_for()
    {
        using var w = new AimStepWorld();
        foreach (var r in new[] { 5f, 10f, 15f, 20f, 25f, 30f, 35f, 40f })
        {
            w.Now += 1;
            AimCache.Want(r);
        }
        w.Now += 1;
        AimCache.Touch(3, 90);
        w.Now += 1;
        AimCache.Touch(3, 80);
        // its own calls' two, then the four most recently wanted by blocks, shortest first
        Assert.Equal([25f, 30f, 35f, 40f, 80f, 90f], AimCache.RangesFor(3));
        Assert.Equal([15f, 20f, 25f, 30f, 35f, 40f], AimCache.RangesFor(4));  // no own calls: the blocks' six
    }
}
