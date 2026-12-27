// SPDX-License-Identifier: MIT
using Xunit;

namespace Kiln.AbilitiesTests;

/// <summary>The summon table without a game (0.2.0-dev.32.37): a summon goes with its caster (dead, gone, left), its mod and the
/// world, at its lifetime's end; a cap replaces the oldest or refuses, with what programs reserved in the same step counted; an id the
/// game gave to another entity since is left alone; nothing stays in memory for a summon that is gone. The native in a program and
/// the game's answers are the lab's (mods/tests/summon-lifecycle-test).</summary>
public sealed class SummonTableTests
{
    private sealed class FakeWorld : ISummonWorld
    {
        public long NowMs { get; set; } = 10_000;
        public readonly Dictionary<uint, (bool Dead, Guid Template, long Spawn)> Live = new();
        public readonly List<uint> Destroyed = new();
        private long _spawns;

        // locked: the concurrency test's casts add from several threads while the tick thread reads
        public EntityId Add(uint id, bool dead = false)
        {
            lock (Live) Live[id] = (dead, Guid.NewGuid(), ++_spawns);
            return new EntityId(id);
        }

        public bool Exists(EntityId e) { lock (Live) return Live.ContainsKey(e.Value); }
        public bool Dead(EntityId e) { lock (Live) return Live.TryGetValue(e.Value, out var x) && x.Dead; }
        public (Guid Template, long? SpawnTime)? Stamp(EntityId e) { lock (Live) return Live.TryGetValue(e.Value, out var x) ? (x.Template, x.Spawn) : null; }

        public bool Destroy(EntityId e)
        {
            lock (Live)
            {
                if (!Live.Remove(e.Value)) return false;
                Destroyed.Add(e.Value);
                return true;
            }
        }
    }

    private readonly FakeWorld _w = new();
    private readonly SummonTable _t;
    private readonly EntityId _caster;

    public SummonTableTests()
    {
        _t = new SummonTable(_w);
        _caster = _w.Add(1);
    }

    private void Sweep()
    {
        _w.NowMs += SummonTable.SweepMs;
        _t.Tick();
    }

    private uint Rule(int? max = null, SummonOverflow onMax = SummonOverflow.ReplaceOldest, int count = 1, SummonDespawn with = SummonDespawn.Caster,
        double? lifetime = null, string group = "mod:imps") =>
        _t.AddRule(new SummonRule(group, count, max, onMax, with, lifetime, "mod"));

    // what a program does: asks for room (with a cap), spawns, hands each summon over; the tick thread adds them between steps
    private bool Cast(uint rule, uint impact, params uint[] spawned)
    {
        if (!_t.Room(impact, _caster, rule)) return false;
        foreach (var s in spawned) _t.Queue(_w.Add(s), _caster, rule, impact);
        return true;
    }

    [Fact]
    public void A_tracked_summon_is_counted_for_its_caster_oldest_first_and_can_be_let_go()
    {
        var a = _w.Add(5000);
        var b = _w.Add(5001);
        Assert.True(_t.Track(a, _caster, "g", SummonDespawn.Caster, null, null));
        Assert.True(_t.Track(b, _caster, "g", SummonDespawn.Caster, null, null));
        Assert.False(_t.Track(_caster, _caster, "g", SummonDespawn.Caster, null, null));  // not its own summon
        Assert.False(_t.Track(new EntityId(3), _caster, "g", SummonDespawn.Caster, null, null)); // never a player
        Assert.Equal(2, _t.Count(_caster, "g"));
        Assert.Equal(2, _t.Count(_caster, null));
        Assert.Equal([a, b], _t.Of(_caster, "g"));
        Assert.Equal(_caster, _t.OwnerOf(a));
        Assert.True(_t.Release(a));
        Assert.Equal([b], _t.Of(_caster, null));
        Assert.Equal(EntityId.None, _t.OwnerOf(a));
        Assert.True(_w.Exists(a));  // let go, not destroyed
    }

    [Fact]
    public void Summons_go_when_their_caster_leaves_and_never_ones_are_let_go()
    {
        var rule = Rule();
        var never = Rule(with: SummonDespawn.Never, group: "mod:pets");
        Cast(rule, 7, 5000, 5001);
        Cast(never, 8, 6000);
        _t.Tick();
        Assert.Equal(3, _t.Tracked);
        Assert.Equal(2, _t.OwnerLeft(_caster));
        Assert.Equal([5000u, 5001u], _w.Destroyed);
        Assert.True(_w.Exists(new EntityId(6000)));
        Assert.Equal(0, _t.Tracked);
    }

    [Fact]
    public void Summons_go_when_their_caster_dies_or_is_gone_at_the_next_sweep()
    {
        var rule = Rule();
        Cast(rule, 7, 5000);
        _t.Tick();
        Sweep();
        Assert.Empty(_w.Destroyed);
        _w.Live[1] = _w.Live[1] with { Dead = true };  // the game's dead state
        Sweep();
        Assert.Equal([5000u], _w.Destroyed);

        var other = _w.Add(2);
        _t.Track(_w.Add(5001), other, "g", SummonDespawn.Caster, null, null);
        _w.Live.Remove(2);                              // the caster entity is gone
        Sweep();
        Assert.Equal([5000u, 5001u], _w.Destroyed);
        Assert.Equal(0, _t.Tracked);
    }

    [Fact]
    public void A_cap_that_replaces_keeps_the_newest()
    {
        var rule = Rule(max: 2);
        Cast(rule, 7, 5000);
        Cast(rule, 8, 5001);
        Cast(rule, 9, 5002);  // replaceOldest always summons
        _t.Tick();
        Assert.Equal([5000u], _w.Destroyed);
        Assert.Equal([new EntityId(5001), new EntityId(5002)], _t.Of(_caster, "mod:imps"));
    }

    [Fact]
    public void A_cap_that_refuses_counts_what_programs_reserved_in_the_same_step()
    {
        var rule = Rule(max: 2, onMax: SummonOverflow.Refuse);
        Assert.True(_t.Room(7, _caster, rule));
        Assert.True(_t.Room(8, _caster, rule));
        Assert.False(_t.Room(9, _caster, rule));  // two reserved, none tracked yet: the third does not fit
        _t.Queue(_w.Add(5000), _caster, rule, 7);
        _t.Queue(_w.Add(5001), _caster, rule, 8);
        _t.Tick();
        Assert.Equal(2, _t.Count(_caster, "mod:imps"));
        Assert.False(Cast(rule, 10, 5002));
        Assert.Empty(_w.Destroyed);                // the ones there stay
        _w.Destroy(new EntityId(5000));             // one dies
        Sweep();
        Assert.True(Cast(rule, 11, 5003));          // room again
    }

    [Fact]
    public void A_reservation_that_is_never_tracked_lets_go_and_a_failed_spawn_frees_it_at_once()
    {
        var rule = Rule(max: 1, onMax: SummonOverflow.Refuse);
        Assert.True(_t.Room(7, _caster, rule));
        Assert.False(_t.Room(8, _caster, rule));
        _w.NowMs += SummonTable.ReservationMs + 1;  // the instance stopped between its check and its spawn
        Assert.True(_t.Room(9, _caster, rule));
        _t.Queue(EntityId.None, _caster, rule, 9);  // the spawn failed: none
        _t.Tick();
        Assert.Equal(0, _t.Count(_caster, null));
        Assert.True(_t.Room(10, _caster, rule));
    }

    [Fact]
    public void A_refusing_cap_counts_a_cast_s_whole_count()
    {
        var rule = Rule(max: 3, onMax: SummonOverflow.Refuse, count: 2);
        Assert.True(Cast(rule, 7, 5000, 5001));
        _t.Tick();
        Assert.False(Cast(rule, 8, 5002, 5003));  // 2 + 2 > 3
        Assert.Equal(2, _t.Count(_caster, null));
    }

    [Fact]
    public void A_lifetime_ends_at_a_sweep()
    {
        var rule = Rule(lifetime: 1.0);
        Cast(rule, 7, 5000);
        _t.Tick();
        Sweep();
        Assert.Empty(_w.Destroyed);
        _w.NowMs += 1000;
        Sweep();
        Assert.Equal([5000u], _w.Destroyed);
        Assert.Equal(0, _t.Tracked);
    }

    [Fact]
    public void A_summon_that_is_gone_is_forgotten_and_a_reused_id_is_left_alone()
    {
        var rule = Rule();
        Cast(rule, 7, 5000, 5001);
        _t.Tick();
        _w.Destroy(new EntityId(5000));
        _w.Destroyed.Clear();
        Sweep();
        Assert.Equal(1, _t.Tracked);                 // gone: no entry left
        _w.Live.Remove(5001);
        _w.Add(5001);                                 // the game gave 5001 to another entity before the sweep saw it
        Assert.Equal(0, _t.OwnerLeft(_caster));
        Assert.Empty(_w.Destroyed);
        Assert.True(_w.Exists(new EntityId(5001)));
    }

    [Fact]
    public void A_mod_s_unload_and_the_world_s_end_take_their_summons()
    {
        var rule = Rule();
        Cast(rule, 7, 5000);
        _t.Track(_w.Add(5001), _caster, "other", SummonDespawn.Caster, null, "other-mod");
        _t.Tick();
        Assert.Equal(1, _t.ModEnded("mod"));
        Assert.Null(_t.RuleOf(rule));                // its rules go with it
        Assert.Equal([5000u], _w.Destroyed);
        Assert.Equal(1, _t.WorldEnded());
        Assert.Equal([5000u, 5001u], _w.Destroyed);
        Assert.False(_t.HasWork);
    }

    [Fact]
    public void Despawn_by_name_takes_a_group_or_all_never_ones_too()
    {
        _t.Track(_w.Add(5000), _caster, "a", SummonDespawn.Never, null, null);
        _t.Track(_w.Add(5001), _caster, "b", SummonDespawn.Caster, null, null);
        Assert.Equal(1, _t.Despawn(_caster, "a"));
        Assert.Equal(1, _t.Despawn(_caster, null));
        Assert.Equal([5000u, 5001u], _w.Destroyed);
    }

    [Fact]
    public void MakeRoom_replaces_or_refuses_for_a_mod_s_own_summons()
    {
        _t.Track(_w.Add(5000), _caster, "g", SummonDespawn.Caster, null, null);
        _t.Track(_w.Add(5001), _caster, "g", SummonDespawn.Caster, null, null);
        Assert.False(_t.MakeRoom(_caster, "g", 2, 1, SummonOverflow.Refuse));
        Assert.True(_t.MakeRoom(_caster, "g", 3, 1, SummonOverflow.Refuse));
        Assert.True(_t.MakeRoom(_caster, "g", 2, 1, SummonOverflow.ReplaceOldest));
        Assert.Equal([5000u], _w.Destroyed);
        Assert.Equal([new EntityId(5001)], _t.Of(_caster, "g"));
    }

    [Fact]
    public void A_mod_s_own_cap_on_a_block_s_group_counts_what_programs_reserved()
    {
        var rule = Rule(max: 2, onMax: SummonOverflow.Refuse);
        Assert.True(_t.Room(7, _caster, rule));         // a program reserved one, not handed over yet
        Assert.True(_t.MakeRoom(_caster, "mod:imps", 2, 1, SummonOverflow.Refuse));
        Assert.False(_t.MakeRoom(_caster, "mod:imps", 2, 2, SummonOverflow.Refuse));
        Assert.True(_t.MakeRoom(_caster, "mod:imps", 2, 2, SummonOverflow.ReplaceOldest));  // nothing live to take: no throw
        Assert.Empty(_w.Destroyed);
    }

    [Fact]
    public void A_tracked_program_summon_goes_to_the_rule_s_hook_once()
    {
        var seen = new List<(EntityId, string)>();
        _t.OnTracked = (e, r) => seen.Add((e, r.Group));
        var rule = _t.AddRule(new SummonRule("mod:allies", 1, null, SummonOverflow.ReplaceOldest, SummonDespawn.Never, null, "mod", NoLoot: true));
        Cast(rule, 7, 5000);
        _t.Queue(EntityId.None, _caster, rule, 8);  // a failed spawn: no hook
        _t.Tick();
        Assert.Equal([(new EntityId(5000), "mod:allies")], seen);
        Assert.True(_t.RuleOf(rule)!.NoLoot);
    }

    [Fact]
    public void A_summon_that_dies_is_forgotten_not_destroyed_and_a_refusing_cap_has_room_again()
    {
        var rule = Rule(max: 1, onMax: SummonOverflow.Refuse);
        Assert.True(Cast(rule, 7, 5000));
        _t.Tick();
        Assert.False(Cast(rule, 8, 5001));             // full
        _w.Live[5000] = _w.Live[5000] with { Dead = true };  // killed: its body stays in the world, with its loot
        Sweep();
        Assert.Equal(0, _t.Count(_caster, "mod:imps"));
        Assert.Empty(_w.Destroyed);                     // the body is the game's
        Assert.True(Cast(rule, 9, 5002));
        _t.Tick();
        _w.Live[1] = _w.Live[1] with { Dead = true };  // the caster dies: the live one goes, the body is not touched
        Sweep();
        Assert.Equal([5002u], _w.Destroyed);
        Assert.True(_w.Exists(new EntityId(5000)));
    }

    [Fact]
    public void A_program_pair_keeps_its_owner_while_the_game_initializes_health_on_a_sweep_tick()
    {
        var died = new List<EntityId>();
        _t.OnNoLootDied = died.Add;
        var rule = _t.AddRule(new SummonRule("mod:wolves", 2, 2, SummonOverflow.Refuse, SummonDespawn.Caster, null, "mod", NoLoot: true));
        Assert.True(_t.Room(7, _caster, rule));
        var pair = new[] { _w.Add(8743, dead: true), _w.Add(8744, dead: true) };
        foreach (var wolf in pair) _t.Queue(wolf, _caster, rule, 7);
        Sweep();
        Assert.Equal(pair, _t.Of(_caster, "mod:wolves"));
        Assert.False(_t.Room(8, _caster, rule));
        foreach (var wolf in pair)
        {
            Assert.Equal(_caster, _t.OwnerOf(wolf));
            _w.Live[wolf.Value] = _w.Live[wolf.Value] with { Dead = false };
        }
        _t.Tick();
        Sweep();
        Assert.Empty(died);
        Assert.Equal(2, _t.Despawn(_caster, null));
        Assert.Equal([8743u, 8744u], _w.Destroyed);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_program_summon_still_dead_next_tick_frees_its_cap_and_reports_loot_once(bool due)
    {
        var died = new List<EntityId>();
        _t.OnNoLootDied = died.Add;
        if (!due) _t.Tick();
        var rule = _t.AddRule(new SummonRule("mod:ally", 1, 1, SummonOverflow.Refuse, SummonDespawn.Caster, null, "mod", NoLoot: true));
        var ally = _w.Add(5000, dead: true);
        _t.Queue(ally, _caster, rule, 7);
        _t.Tick();
        Assert.Empty(died);
        _t.Tick(); // same millisecond, one game step later
        Assert.Equal([ally], died);
        Assert.True(_t.Room(8, _caster, rule));
        Sweep();
        Assert.Single(died);
        Assert.Empty(_w.Destroyed);
    }

    [Fact]
    public void A_new_summon_can_be_a_caster_without_losing_its_own_summons()
    {
        var rule = Rule();
        var parent = _w.Add(5000, dead: true);
        _t.Queue(parent, _caster, rule, 7);
        _t.Queue(_w.Add(5001), parent, rule, 8);
        Sweep();
        Assert.Equal(1, _t.Count(parent, null));
        _w.Live[5000] = _w.Live[5000] with { Dead = false };
        Sweep();
        Assert.Empty(_w.Destroyed);
        _w.Live[5000] = _w.Live[5000] with { Dead = true };
        Sweep();
        Assert.Equal([5001u], _w.Destroyed);
    }

    [Fact]
    public void A_replacement_does_not_inherit_a_queued_summons_first_health_check()
    {
        var died = new List<EntityId>();
        _t.OnNoLootDied = died.Add;
        var rule = _t.AddRule(new SummonRule("mod:ally", 1, null, SummonOverflow.ReplaceOldest, SummonDespawn.Caster, null, "mod", NoLoot: true));
        _t.Queue(_w.Add(5000, dead: true), _caster, rule, 7);
        _t.Queue(_w.Add(5001, dead: true), _caster, rule, 7);
        _t.Tick();
        _w.Add(5000, dead: true); // same id, different stamp
        var other = _w.Add(2);
        _t.Track(_w.Add(5001, dead: true), other, "private", SummonDespawn.Caster, null, null);
        _t.Tick();
        Assert.Empty(died);
        Assert.Equal(0, _t.Count(_caster, null));
        Assert.Equal(1, _t.Count(other, null));
        Assert.Empty(_w.Destroyed);
    }

    [Fact]
    public void A_death_hook_fault_does_not_strand_other_first_health_checks_or_queued_summons()
    {
        var faults = new List<Exception>();
        var died = new List<EntityId>();
        _t.HookFault = faults.Add;
        _t.OnNoLootDied = id =>
        {
            died.Add(id);
            if (id.Value == 5000) throw new InvalidOperationException("drop hook");
        };
        var rule = _t.AddRule(new SummonRule("mod:allies", 1, 2, SummonOverflow.Refuse, SummonDespawn.Caster, null, "mod", NoLoot: true));
        var a = _w.Add(5000, dead: true);
        var b = _w.Add(5001, dead: true);
        _t.Queue(a, _caster, rule, 7);
        _t.Queue(b, _caster, rule, 8);
        _t.Tick();
        var other = _w.Add(5002);
        _t.Queue(other, _caster, Rule(), 9);
        _t.Tick();
        Assert.Equal([a, b], died);
        Assert.Equal("drop hook", Assert.Single(faults).Message);
        Assert.True(_t.Room(10, _caster, rule));
        Assert.Equal(_caster, _t.OwnerOf(other));
        Sweep();
        Assert.Equal([a, b], died);
        Assert.Empty(_w.Destroyed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_sweep_must_not_destroy_a_summon_retracked_by_an_earlier_death_hook(bool expired)
    {
        var rule = _t.AddRule(new SummonRule("mod:allies", 1, null, SummonOverflow.ReplaceOldest, SummonDespawn.Caster, null, "mod", NoLoot: true));
        var first = _w.Add(5000);
        var second = _w.Add(5001);
        var newOwner = _w.Add(2);
        _t.Queue(first, _caster, rule, 7);
        _t.Tick();
        _t.Track(second, _caster, "old", SummonDespawn.Caster, expired ? 0.1 : null, null);
        _t.Tick();
        _w.Live[5000] = _w.Live[5000] with { Dead = true };
        if (!expired) _w.Live.Remove(_caster.Value);
        _t.OnNoLootDied = _ => _t.Track(second, newOwner, "new", SummonDespawn.Caster, null, null);
        Sweep();
        Assert.Equal(newOwner, _t.OwnerOf(second));
        Assert.True(_w.Exists(second));
        Assert.Empty(_w.Destroyed);
    }

    [Fact]
    public void A_pending_health_check_ends_with_its_mod_and_cannot_follow_a_direct_track()
    {
        var died = new List<EntityId>();
        _t.OnNoLootDied = died.Add;
        var rule = _t.AddRule(new SummonRule("mod:allies", 1, null, SummonOverflow.ReplaceOldest, SummonDespawn.Never, null, "mod", NoLoot: true));
        var summon = _w.Add(5000, dead: true);
        _t.Queue(summon, _caster, rule, 7);
        _t.Tick();
        Assert.True(_t.IsNoLoot(summon));
        Assert.Equal(0, _t.ModEnded("mod"));
        Assert.False(_t.IsNoLoot(summon));
        _t.Track(summon, _caster, "direct", SummonDespawn.Caster, null, "other");
        _t.Tick();
        Assert.Equal(_caster, _t.OwnerOf(summon));
        Sweep();
        Assert.Equal(EntityId.None, _t.OwnerOf(summon));
        Assert.Empty(_w.Destroyed);
        Assert.Empty(died);
    }

    [Fact]
    public void A_reused_id_keeps_its_drops_even_before_the_next_sweep()
    {
        var rule = _t.AddRule(new SummonRule("mod:allies", 1, null, SummonOverflow.ReplaceOldest, SummonDespawn.Caster, null, "mod", NoLoot: true));
        Cast(rule, 7, 5000);
        _t.Tick();
        Assert.True(_t.IsNoLoot(new EntityId(5000)));
        var different = _w.Add(5000, dead: true);
        Assert.False(_t.IsNoLoot(different));
    }

    [Fact]
    public void A_NoLoot_summon_found_dead_goes_to_the_drops_hook_once()
    {
        var died = new List<EntityId>();
        _t.OnNoLootDied = died.Add;
        var loot = _t.AddRule(new SummonRule("mod:allies", 1, null, SummonOverflow.ReplaceOldest, SummonDespawn.Caster, null, "mod", NoLoot: true));
        var plain = Rule();
        Cast(loot, 7, 5000);
        Cast(plain, 8, 5001);
        _t.Tick();
        Assert.True(_t.IsNoLoot(new EntityId(5000)));
        Assert.False(_t.IsNoLoot(new EntityId(5001)));
        _w.Live[5000] = _w.Live[5000] with { Dead = true };
        _w.Live[5001] = _w.Live[5001] with { Dead = true };
        Sweep();
        Sweep();
        Assert.Equal([new EntityId(5000)], died);
        Assert.False(_t.IsNoLoot(new EntityId(5000)));
    }

    [Fact]
    public void A_reused_id_is_forgotten_at_the_sweep_and_no_longer_counted()
    {
        var rule = Rule(max: 1, onMax: SummonOverflow.Refuse);
        Cast(rule, 7, 5000);
        _t.Tick();
        _w.Live.Remove(5000);
        _w.Add(5000);                                   // another entity has the id before a sweep saw the summon go
        Sweep();
        Assert.Equal(0, _t.Tracked);
        Assert.Empty(_w.Destroyed);
        Assert.True(Cast(rule, 8, 5001));
    }

    [Fact]
    public void A_hook_that_throws_is_reported_and_the_queue_goes_on()
    {
        var faults = new List<Exception>();
        _t.OnTracked = (e, _) => { if (e.Value == 5000) throw new NullReferenceException("hook"); };
        _t.HookFault = faults.Add;
        var rule = Rule(max: 1);
        Cast(rule, 7, 5000);
        Cast(rule, 8, 5001);
        _t.Tick();
        Assert.Single(faults);
        Assert.Equal([new EntityId(5001)], _t.Of(_caster, "mod:imps"));  // tracked, and the cap still replaced the oldest
        Assert.Equal([5000u], _w.Destroyed);
    }

    [Fact]
    public void Concurrent_casts_never_get_past_a_refusing_cap_while_the_tick_thread_adds_them()
    {
        const int max = 3;
        var rule = Rule(max: max, onMax: SummonOverflow.Refuse);
        var next = 10_000;
        var over = 0;
        using var stop = new CancellationTokenSource();
        var tick = Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                _t.Tick();
                if (_t.Count(_caster, "mod:imps") > max) Interlocked.Increment(ref over);
            }
        });
        Parallel.For(0, 4000, new ParallelOptions { MaxDegreeOfParallelism = 8 }, i =>
        {
            if (_t.Room((uint)i, _caster, rule)) _t.Queue(_w.Add((uint)Interlocked.Increment(ref next)), _caster, rule, (uint)i);
        });
        stop.Cancel();
        tick.Wait();
        _t.Tick();
        Assert.Equal(0, over);
        Assert.Equal(max, _t.Count(_caster, "mod:imps"));
    }

    [Fact]
    public void The_runtime_does_nothing_off_the_server_world_s_thread()
    {
        // a game client's service tick runs in its main menu and on its client world too: no native registration (the core answers
        // WRONG_THREAD and a refusal is not retried), and no sweep over the client world's entities
        var saved = SummonRuntime.Table;
        try
        {
            SummonRuntime.Table = _t;
            var rule = Rule();
            Cast(rule, 7, 5000);
            SummonRuntime.Tick(serverWorld: false);
            Assert.Equal(0, _t.Tracked);
            SummonRuntime.Tick(serverWorld: true);
            Assert.Equal(1, _t.Tracked);
        }
        finally
        {
            SummonRuntime.Table = saved;
        }
    }

    [Fact]
    public void Two_groups_with_one_key_are_reported()
    {
        _t.AddRule(new SummonRule("mod:a", 1, null, SummonOverflow.ReplaceOldest, SummonDespawn.Caster, null, "mod"), out var none);
        Assert.Null(none);
        _t.AddRule(new SummonRule("mod:a", 2, null, SummonOverflow.ReplaceOldest, SummonDespawn.Caster, null, "mod"), out none);
        Assert.Null(none);                              // the same block compiled again
        // "mod:b9599" and "mod:b770684" have one FNV-1a-32 (0xfff988cb): the later rule is used, and the runtime warns
        var key = _t.AddRule(new SummonRule("mod:b9599", 1, null, SummonOverflow.ReplaceOldest, SummonDespawn.Caster, null, "mod"), out none);
        Assert.Equal(0xfff988cbu, key);
        Assert.Null(none);
        _t.AddRule(new SummonRule("mod:b770684", 1, null, SummonOverflow.ReplaceOldest, SummonDespawn.Caster, null, "mod"), out var clash);
        Assert.Equal("mod:b9599", clash?.Group);
    }

    [Fact]
    public void The_native_is_Kiln_s_own_and_typed()
    {
        Assert.Equal("kiln.Summon", SummonRuntime.NativeName);
        Assert.Contains("kiln.Summon", Abilities.Natives.KilnOwned);
        Assert.Equal(0xd7289858u, AbilitiesNative.Fnv(SummonRuntime.NativeName));
        Assert.Equal(["uint32", "ecs.EntityId", "ecs.EntityId", "uint32"], SummonRuntime.NativeArgs.Select(a => a.Type));
        Assert.True(SummonRuntime.NativeArgs[2].Optional);
    }

    [Fact]
    public void A_reused_id_does_not_count_as_NoLoot_before_the_next_sweep()
    {
        var loot = _t.AddRule(new SummonRule("mod:allies", 1, null, SummonOverflow.ReplaceOldest, SummonDespawn.Caster, null, "mod", NoLoot: true));
        Cast(loot, 7, 5000);
        _t.Tick();
        Assert.True(_t.IsNoLoot(new EntityId(5000)));
        var replacement = _w.Add(5000, dead: true);
        Assert.False(_t.IsNoLoot(replacement));
    }
}
