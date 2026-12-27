// SPDX-License-Identifier: MIT
// A weapon's OnHit program entity, kept with its serial: when the weapon is put away only that program goes (its id can be
// another entity's by then: the program dies with its area or its wielder, and the game hands ids out again), and a
// program gone while the weapon is held is started again (it stayed known and never restarted).
using Kiln;
using Xunit;

namespace Kiln.BlockTests;

public sealed class OnHitSweepTests
{
    private static readonly (uint, uint) Held = (1, 0xabc), PutAway = (2, 0xabc), HeldGone = (3, 0xabc), PutAwayGone = (4, 0xabc);

    [Fact]
    public void The_next_world_starts_without_the_last_worlds_programs()
    {
        var running = (Dictionary<(uint, uint), EntityRef>)typeof(BlockRuntime)
            .GetField("Running", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!.GetValue(null)!;
        BlockRuntime.CheckProgramWorld(1);
        try
        {
            running[Held] = new EntityRef(new EntityId(5001), 8);
            BlockRuntime.CheckProgramWorld(2);
            Assert.False(running.ContainsKey(Held));
        }
        finally { running.Remove(Held); }
    }

    [Fact]
    public void A_program_without_a_serial_is_never_destroyed_by_slot_alone()
    {
        var running = new Dictionary<(uint, uint), EntityRef> { [PutAway] = new(new EntityId(5000), 0) };
        BlockRuntime.Sweep(running, new HashSet<(uint, uint)>(), _ => true, _ => Assert.Fail("unverified entity destroyed"));
        Assert.Empty(running);
    }

    [Fact]
    public void Only_live_programs_of_weapons_put_away_are_destroyed_and_gone_ones_are_forgotten()
    {
        var live = new EntityRef(new EntityId(5000), 7);
        var running = new Dictionary<(uint, uint), EntityRef>
        {
            [Held] = new EntityRef(new EntityId(5001), 8),
            [PutAway] = live,
            [HeldGone] = new EntityRef(new EntityId(5002), 9),
            [PutAwayGone] = new EntityRef(new EntityId(5003), 10),  // its id is a chest's now
        };
        var alive = new HashSet<EntityRef> { running[Held], live };
        var destroyed = new List<EntityRef>();
        BlockRuntime.Sweep(running, new HashSet<(uint, uint)> { Held, HeldGone }, alive.Contains, destroyed.Add);
        Assert.Equal([live], destroyed);
        Assert.Equal([Held], running.Keys);  // the held weapon whose program went starts it again (not known any more)
    }

    [Fact]
    public void A_steady_sweep_does_not_allocate_a_snapshot_on_each_pass()
    {
        var running = new Dictionary<(uint, uint), EntityRef>();
        for (uint i = 1; i <= 500; i++) running.Add((i, 1), new EntityRef(new EntityId(5000 + i), i));
        var seen = running.Keys.ToHashSet();
        void Pass() => BlockRuntime.Sweep(running, seen, static _ => true, static _ => throw new InvalidOperationException());
        Pass();
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 20; i++) Pass();
        var cost = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0, cost);
        Assert.Equal(500, running.Count);
    }

    [Fact]
    public void A_destroy_callback_can_restart_another_program_during_the_sweep()
    {
        var first = new EntityRef(new EntityId(5000), 7);
        var second = new EntityRef(new EntityId(5001), 8);
        var replacement = new EntityRef(new EntityId(5002), 9);
        var running = new Dictionary<(uint, uint), EntityRef> { [PutAway] = first, [PutAwayGone] = second };
        BlockRuntime.Sweep(running, new HashSet<(uint, uint)>(), _ => true, e =>
        {
            if (e == first) running[PutAwayGone] = replacement;
        });
        Assert.Equal(replacement, running[PutAwayGone]);
    }

    [Fact]
    public void An_unavailable_destroy_does_not_interrupt_the_other_weapons()
    {
        var running = new Dictionary<(uint, uint), EntityRef>
        {
            [PutAway] = new EntityRef(new EntityId(5000), 7),
            [PutAwayGone] = new EntityRef(new EntityId(5001), 8),
        };
        var handled = new List<uint>();
        BlockRuntime.Sweep(running, new HashSet<(uint, uint)>(), _ => true, e =>
        {
            if (e.Serial == 7) throw new KilnUnavailableException("identity.entities");
            handled.Add(e.Id.Value);
        });
        Assert.Equal([5001u], handled);
        Assert.Empty(running);
    }
}
