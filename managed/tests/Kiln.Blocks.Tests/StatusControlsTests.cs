// SPDX-License-Identifier: MIT
// K5 and K6 (0.2.0-dev.32.37): a status's absorb shield and its controls. The status program signals its holder when it starts and ends; Kiln keeps a shield's pool
// per holder and takes each hit's damage from it first (EntityHurtEvent); a root is move-speed -1; a stun holds a creature still.
using Xunit;

namespace Kiln.BlockTests;

public sealed class StatusControlsTests
{
    [Fact]
    public void Invisible_outline_lasts_for_the_status_on_its_player_only()
    {
        var mod = NewMod();
        var valid = new StatusBlock { Name = "Haze", Seconds = 2, Invisible = true, InvisibleOutline = "#397afe40" };
        Assert.Throws<BlockError>(() => Compiler.Lower(mod, "bad", valid with { Invisible = false }));
        Assert.Throws<BlockError>(() => Compiler.Lower(mod, "bad", valid with { InvisibleOutline = "#eeeeee00" }));
        var previous = StatusControls.Invisibility;
        var holder = new EntityId(17);
        var tag = StatusControls.TagOf(mod.Id, "haze");
        try
        {
            StatusControls.Invisibility = (_, _, _) => { };
            Compiler.Lower(mod, "haze", valid).Low.RunAfterCommitForTests();
            StatusControls.OnSignal(Signal(tag, holder));
            Assert.Equal(new Color(0x39, 0x7a, 0xfe, 0x40), InvisibleOutlines.Top(holder));
            Assert.Null(InvisibleOutlines.Top(new EntityId(18)));
        }
        finally
        {
            StatusControls.OnSignal(Signal(tag | StatusControls.EndBit, holder));
            StatusControls.Invisibility = previous;
        }
        Assert.Null(InvisibleOutlines.Top(holder));
    }

    private static ModBlocks NewMod() => ItemCompileGoldenTests.NewMod();

    private static ImpactSignalEvent Signal(uint tag, EntityId holder) =>
        new(new ImpactRef(1, 2, new EntityId(3000), holder), tag, 0, 0, BitConverter.GetBytes(holder.Value), 1);

    private static EntityHurtEvent Hit(EntityId target, int amount) => new(target, new EntityId(4000), EntityId.None, amount, 100, 100, false);

    [Fact]
    public void A_shield_takes_hits_until_its_pool_is_used_up_and_ends_with_its_status()
    {
        var tag = StatusControls.TagOf("controls-test", "shield-a");
        StatusControls.Add(tag, new StatusControls.Spec("controls-test", "shield-a", 30, null, null, false));
        var holder = new EntityId(2001);
        StatusControls.OnSignal(Signal(tag, holder));
        Assert.Equal(30, StatusControls.HeldOf(holder, tag)!.Pool);

        var first = Hit(holder, 20);
        StatusControls.OnHurt(first);
        Assert.Equal(0, first.Amount);
        Assert.Equal(10, StatusControls.HeldOf(holder, tag)!.Pool);

        var second = Hit(holder, 25);
        StatusControls.OnHurt(second);
        Assert.Equal(15, second.Amount);
        Assert.Equal(0, StatusControls.HeldOf(holder, tag)!.Pool);

        var other = Hit(new EntityId(2002), 9);   // someone without it
        StatusControls.OnHurt(other);
        Assert.Equal(9, other.Amount);

        StatusControls.OnSignal(Signal(tag | StatusControls.EndBit, holder));
        Assert.Null(StatusControls.HeldOf(holder, tag));
        var after = Hit(holder, 5);
        StatusControls.OnHurt(after);
        Assert.Equal(5, after.Amount);
        StatusControls.Forget("controls-test");
    }

    [Fact]
    public void A_new_start_fills_the_pool_again_and_forgetting_the_mod_lets_go()
    {
        var tag = StatusControls.TagOf("controls-test2", "shield-b");
        StatusControls.Add(tag, new StatusControls.Spec("controls-test2", "shield-b", 10, null, null, false));
        var holder = new EntityId(2003);
        StatusControls.OnSignal(Signal(tag, holder));
        StatusControls.OnHurt(Hit(holder, 8));
        Assert.Equal(2, StatusControls.HeldOf(holder, tag)!.Pool);
        StatusControls.OnSignal(Signal(tag, holder));
        Assert.Equal(10, StatusControls.HeldOf(holder, tag)!.Pool);
        StatusControls.Forget("controls-test2");
        Assert.Null(StatusControls.HeldOf(holder, tag));
        Assert.Null(StatusControls.SpecOf(tag));
    }

    // the seams of a stun, as a test sets them: holds counted, no game
    private sealed class FakeHolds : IDisposable
    {
        public readonly List<ulong> Taken = [], Let = [];
        public readonly HashSet<uint> Gone = [];
        private ulong _next = 100;
        private readonly Func<EntityId, StatusControls.Spec, ControlLeaseId?> _acquire = StatusControls.Acquire;
        private readonly Action<ControlLeaseId> _release = StatusControls.Release;
        private readonly Action<EntityId, StatusControls.Spec> _longStun = StatusControls.LongStun;
        private readonly Func<EntityId, bool> _inWorld = StatusControls.InWorld;

        public FakeHolds()
        {
            StatusControls.Acquire = (_, _) => { var l = new ControlLeaseId(++_next); Taken.Add(l.Value); return l; };
            StatusControls.Release = l => Let.Add(l.Value);
            StatusControls.LongStun = (_, _) => { };
            StatusControls.InWorld = e => !Gone.Contains(e.Value);
        }

        public void Dispose()
        {
            StatusControls.Acquire = _acquire;
            StatusControls.Release = _release;
            StatusControls.LongStun = _longStun;
            StatusControls.InWorld = _inWorld;
        }
    }

    [Fact]
    public void Two_stuns_share_one_hold_until_the_last_ends()
    {
        using var f = new FakeHolds();
        var a = StatusControls.TagOf("controls-stun", "daze");
        var b = StatusControls.TagOf("controls-stun", "freeze");
        StatusControls.Add(a, new StatusControls.Spec("controls-stun", "daze", null, null, null, true));
        StatusControls.Add(b, new StatusControls.Spec("controls-stun", "freeze", null, null, null, true));
        var vukah = new EntityId(5001);
        StatusControls.OnSignal(Signal(a, vukah));
        StatusControls.OnSignal(Signal(b, vukah));
        Assert.Single(f.Taken);
        StatusControls.OnSignal(Signal(a | StatusControls.EndBit, vukah));
        Assert.Empty(f.Let);                                   // the freeze still runs
        Assert.NotNull(StatusControls.HoldOf(vukah));
        StatusControls.OnSignal(Signal(b | StatusControls.EndBit, vukah));
        Assert.Equal(f.Taken, f.Let);                          // the last one lets go
        Assert.Null(StatusControls.HoldOf(vukah));
        // a player is never held: the status roots it
        StatusControls.OnSignal(Signal(a, new EntityId(3)));
        Assert.Single(f.Taken);
        StatusControls.Forget("controls-stun");
    }

    // the seams of a stun's immunity and diminishing returns: what a creature is, a clock, and the statuses taken off
    private sealed class FakeStunWorld : IDisposable
    {
        public readonly Dictionary<uint, StunImmunity> Ranks = [];
        public readonly List<(uint Holder, string Status)> TakenOff = [];
        public long Clock = 1_000_000;
        private readonly Func<EntityId, StunImmunity> _rank = StatusControls.RankOf;
        private readonly Action<EntityId, StatusControls.Spec> _takeOff = StatusControls.TakeOff;
        private readonly Func<long> _now = StatusControls.Now;

        public FakeStunWorld()
        {
            StatusControls.RankOf = e => Ranks.GetValueOrDefault(e.Value);
            StatusControls.TakeOff = (e, s) => TakenOff.Add((e.Value, s.Status));
            StatusControls.Now = () => Clock;
        }

        public void Dispose()
        {
            StatusControls.RankOf = _rank;
            StatusControls.TakeOff = _takeOff;
            StatusControls.Now = _now;
        }
    }

    [Fact]
    public void A_boss_or_an_elite_shrugs_off_a_stun_that_says_so()
    {
        using var f = new FakeHolds();
        using var w = new FakeStunWorld();
        var bosses = StatusControls.TagOf("controls-immune", "bash");
        var elites = StatusControls.TagOf("controls-immune", "slam");
        StatusControls.Add(bosses, new StatusControls.Spec("controls-immune", "bash", null, null, null, true) { Seconds = 3, Immune = StunImmunity.Boss });
        StatusControls.Add(elites, new StatusControls.Spec("controls-immune", "slam", null, null, null, true) { Seconds = 3, Immune = StunImmunity.Elite });
        EntityId boss = new(6001), elite = new(6002), grunt = new(6003);
        w.Ranks[boss.Value] = StunImmunity.Boss;
        w.Ranks[elite.Value] = StunImmunity.Elite;

        StatusControls.OnSignal(Signal(bosses, boss));         // immune: taken off, never held
        StatusControls.OnSignal(Signal(bosses, elite));        // only bosses shrug "bash" off
        StatusControls.OnSignal(Signal(elites, boss));         // "slam": elites and bosses
        StatusControls.OnSignal(Signal(elites, grunt));
        Assert.Equal([(6001u, "bash"), (6001u, "slam")], w.TakenOff);
        Assert.Null(StatusControls.HoldOf(boss));
        Assert.Null(StatusControls.HeldOf(boss, bosses));
        Assert.NotNull(StatusControls.HoldOf(elite));
        Assert.NotNull(StatusControls.HoldOf(grunt));
        StatusControls.Forget("controls-immune");
    }

    [Fact]
    public void Stuns_within_the_window_last_less_each_time_and_a_new_window_starts_over()
    {
        using var f = new FakeHolds();
        using var w = new FakeStunWorld();
        var tag = StatusControls.TagOf("controls-dr", "daze");
        StatusControls.Add(tag, new StatusControls.Spec("controls-dr", "daze", null, null, null, true)
            { Seconds = 4, Diminish = new StunDiminish { Window = 15, Factor = 0.5 } });
        var vukah = new EntityId(6010);

        // the first: its full time, which the status's own end ends
        StatusControls.OnSignal(Signal(tag, vukah));
        w.Clock += 4000;
        StatusControls.EndDiminished();
        Assert.Empty(w.TakenOff);
        StatusControls.OnSignal(Signal(tag | StatusControls.EndBit, vukah));
        Assert.Equal(f.Taken, f.Let);

        // the second, 5 s after the first started: half (2 s), then Kiln takes it off and lets go
        w.Clock += 1000;
        StatusControls.OnSignal(Signal(tag, vukah));
        Assert.NotNull(StatusControls.HoldOf(vukah));
        w.Clock += 1900;
        StatusControls.EndDiminished();
        Assert.Empty(w.TakenOff);
        w.Clock += 200;
        StatusControls.EndDiminished();
        Assert.Equal([(6010u, "daze")], w.TakenOff);
        Assert.Null(StatusControls.HoldOf(vukah));
        Assert.Equal(f.Taken, f.Let);
        StatusControls.OnSignal(Signal(tag | StatusControls.EndBit, vukah));   // the status's end, after Kiln took it off: nothing more

        // the third, still within 15 s of the first: a quarter (1 s)
        w.Clock += 1000;
        StatusControls.OnSignal(Signal(tag, vukah));
        w.Clock += 1100;
        StatusControls.EndDiminished();
        Assert.Equal(2, w.TakenOff.Count);

        // 15 s after the last: full time again
        w.Clock += 16_000;
        StatusControls.OnSignal(Signal(tag, vukah));
        w.Clock += 3900;
        StatusControls.EndDiminished();
        Assert.Equal(2, w.TakenOff.Count);
        StatusControls.Forget("controls-dr");
    }

    [Fact]
    public void A_factor_of_zero_makes_a_creature_immune_until_the_window_has_passed()
    {
        using var f = new FakeHolds();
        using var w = new FakeStunWorld();
        var tag = StatusControls.TagOf("controls-dr0", "daze");
        StatusControls.Add(tag, new StatusControls.Spec("controls-dr0", "daze", null, null, null, true)
            { Seconds = 2, Diminish = new StunDiminish { Window = 10, Factor = 0 } });
        var vukah = new EntityId(6020);
        StatusControls.OnSignal(Signal(tag, vukah));
        StatusControls.OnSignal(Signal(tag | StatusControls.EndBit, vukah));
        w.Clock += 3000;
        StatusControls.OnSignal(Signal(tag, vukah));
        Assert.Equal([(6020u, "daze")], w.TakenOff);
        Assert.Single(f.Taken);
        StatusControls.Forget("controls-dr0");
    }

    [Theory]
    [InlineData("""{ "name": "D", "seconds": 2, "controls": "root", "stunImmune": "boss" }""", "stunImmune")]
    [InlineData("""{ "name": "D", "seconds": 2, "stunDiminish": { "window": 10 } }""", "stunDiminish")]
    [InlineData("""{ "name": "D", "seconds": 2, "controls": "stun", "stunDiminish": { "window": 0 } }""", "stunDiminish.window")]
    [InlineData("""{ "name": "D", "seconds": 2, "controls": "stun", "stunDiminish": { "factor": 1 } }""", "stunDiminish.factor")]
    public void Stun_options_need_a_stun_and_sensible_numbers(string json, string field)
    {
        var e = Assert.Throws<BlockError>(() => Compiler.Lower(NewMod(), "d", BlockJson.Parse<StatusBlock>(json)));
        Assert.Equal(field, e.Field);
    }

    [Fact]
    public void A_stuns_options_reach_the_runtime_and_ranks_come_from_the_template()
    {
        var mod = NewMod();
        Compiler.Lower(mod, "daze", BlockJson.Parse<StatusBlock>("""{ "name": "Daze", "seconds": 3, "controls": "stun", "stunImmune": "elite", "stunDiminish": { "window": 12, "factor": 0.25 } }""")).Low.RunAfterCommitForTests();
        var spec = StatusControls.SpecOf(StatusControls.TagOf(mod.Id, "daze"))!;
        Assert.Equal(StunImmunity.Elite, spec.Immune);
        Assert.Equal(new StunDiminish { Window = 12, Factor = 0.25 }, spec.Diminish);
        Assert.Equal(3, spec.Seconds);
        Assert.NotEqual(Guid.Empty, spec.Buff);
        static CreatureTemplate T(string name, CreatureFlags flags = CreatureFlags.None) =>
            new(Guid.NewGuid(), name, "", CreatureKind.Enemy, flags, Faction.None, 1, 1, 0, default, default, 0, 0, 1, 1, default, default);
        Assert.Equal(StunImmunity.Boss, StatusControls.RankOfTemplate(T("Enemy_Fell_Thunderbrute", CreatureFlags.Boss)));
        Assert.Equal(StunImmunity.Boss, StatusControls.RankOfTemplate(T("Enemy_X", CreatureFlags.BossHealthBar)));
        Assert.Equal(StunImmunity.Elite, StatusControls.RankOfTemplate(T("Enemy_Skeleton_Elite_Melee01_Dungeon")));
        Assert.Equal(StunImmunity.None, StatusControls.RankOfTemplate(T("Enemy_Vukah_Melee")));
        // a name that only holds the word, a summoned beast and a player's companion are no elites; a mod's list can say otherwise
        Assert.Equal(StunImmunity.None, StatusControls.RankOfTemplate(T("Enemy_Wildbeast_Boar_Summon_Shaman_Elite_Beast")));
        Assert.Equal(StunImmunity.None, StatusControls.RankOfTemplate(T("Player_Companion_Skeleton_Elite_Melee_GemOfGreaterNecromancy", CreatureFlags.Ally)));
        Assert.Equal(StunImmunity.None, StatusControls.RankOfTemplate(T("Enemy_Test_RankProbe")));
        using (CreatureRanks.AddElite("Enemy_Test_RankProbe")) Assert.Equal(StunImmunity.Elite, StatusControls.RankOfTemplate(T("Enemy_Test_RankProbe")));
        Assert.Equal(StunImmunity.None, StatusControls.RankOfTemplate(T("Enemy_Test_RankProbe")));
        using (CreatureRanks.AddNotElite("Enemy_Test_Elite_RankProbe")) Assert.Equal(StunImmunity.None, StatusControls.RankOfTemplate(T("Enemy_Test_Elite_RankProbe")));
        StatusControls.Forget(mod.Id);
    }

    [Fact]
    public void A_stun_table_keeps_only_creatures_stunned_lately_and_nothing_of_a_mod_that_goes()
    {
        using var f = new FakeHolds();
        using var w = new FakeStunWorld();
        var tag = StatusControls.TagOf("controls-forget", "daze");
        StatusControls.Add(tag, new StatusControls.Spec("controls-forget", "daze", null, null, null, true)
            { Seconds = 4, Diminish = new StunDiminish { Window = 10, Factor = 0.5 } });
        EntityId a = new(6030), b = new(6031);
        var (stuns0, _) = StatusControls.Remembered;
        StatusControls.OnSignal(Signal(tag, a));
        StatusControls.OnSignal(Signal(tag, b));
        Assert.Equal(stuns0 + 2, StatusControls.Remembered.Stuns);
        StatusControls.Drop(a);                                // died: its stuns count against nothing
        Assert.Equal(stuns0 + 1, StatusControls.Remembered.Stuns);
        w.Clock += 11_000;                                     // quiet for longer than the window
        StatusControls.EndDiminished();
        Assert.False(StatusControls.Remembered.Stuns > stuns0);
        // a second stun inside the window waits for its early end; the mod going takes that with it
        StatusControls.OnSignal(Signal(tag, a));
        StatusControls.OnSignal(Signal(tag | StatusControls.EndBit, a));
        StatusControls.OnSignal(Signal(tag, a));
        Assert.True(StatusControls.Remembered.Ends > 0);
        StatusControls.Forget("controls-forget");
        Assert.Equal(0, StatusControls.Remembered.Ends);
    }

    [Fact]
    public void A_holder_that_dies_or_is_gone_is_let_go_and_its_id_starts_clean()
    {
        using var f = new FakeHolds();
        var stun = StatusControls.TagOf("controls-gone", "daze");
        var ward = StatusControls.TagOf("controls-gone", "ward");
        StatusControls.Add(stun, new StatusControls.Spec("controls-gone", "daze", null, null, null, true));
        StatusControls.Add(ward, new StatusControls.Spec("controls-gone", "ward", 50, null, null, false));
        var dies = new EntityId(5002);
        StatusControls.OnSignal(Signal(stun, dies));
        StatusControls.OnSignal(Signal(ward, dies));
        StatusControls.Drop(dies);                             // EntityDeathEvent, PlayerLeftEvent: no end signal may come
        Assert.Equal(f.Taken, f.Let);
        Assert.Null(StatusControls.HeldOf(dies, ward));
        var reused = Hit(dies, 10);                            // the id of something new
        StatusControls.OnHurt(reused);
        Assert.Equal(10, reused.Amount);

        var unloads = new EntityId(5003);
        StatusControls.OnSignal(Signal(stun, unloads));
        f.Gone.Add(unloads.Value);
        StatusControls.Prune();
        Assert.Equal(f.Taken, f.Let);
        Assert.Null(StatusControls.HeldOf(unloads, stun));
        StatusControls.Forget("controls-gone");
    }

    // Micro-benchmark (0.2.0-dev.32.37, "kiln blocks statuses took 1510 ms in Pre" on the owner's hosted world ~10 s after False Life and
    // Faerie Fire casts). That stall ended within 1 ms of a 1.6 s state.json write on another thread (wineserver under Wine, not this
    // code), but the runtime walked every holder of every status for each hit, each death and each holder's check: 5000 holders
    // and a prune of all of them was 25M steps. Per holder now: a hit, a death and a check look at that holder's statuses only.
    [Fact]
    public void Many_holders_cost_a_hit_a_death_and_a_prune_little()
    {
        const int holders = 5000;
        var shield = StatusControls.TagOf("controls-bench", "shield");
        var debuff = StatusControls.TagOf("controls-bench", "debuff-stun");
        StatusControls.Add(shield, new StatusControls.Spec("controls-bench", "shield", 1_000_000, null, null, false));
        StatusControls.Add(debuff, new StatusControls.Spec("controls-bench", "debuff-stun", null, null, null, true));
        using var holds = new FakeHolds();
        try
        {
            for (uint i = 0; i < holders; i++)
            {
                StatusControls.OnSignal(Signal(shield, new EntityId(50_000 + i)));
                if (i % 2 == 0) StatusControls.OnSignal(Signal(debuff, new EntityId(50_000 + i)));
            }
            var sw = System.Diagnostics.Stopwatch.StartNew();
            for (var n = 0; n < 20_000; n++)
            {
                var hit = Hit(new EntityId(50_000 + (uint)(n * 7919 % holders)), 3);
                StatusControls.OnHurt(hit);
                Assert.Equal(0, hit.Amount);
            }
            var hits = sw.Elapsed.TotalMilliseconds;
            sw.Restart();
            for (uint i = 0; i < holders / 2; i++) StatusControls.Drop(new EntityId(50_000 + i));       // deaths
            for (uint i = holders / 2; i < holders; i++) holds.Gone.Add(50_000 + i);                     // the rest despawned
            StatusControls.Prune();
            var drops = sw.Elapsed.TotalMilliseconds;
            Assert.True(hits < 250, $"20000 hits on 5000 holders took {hits:F0} ms");
            Assert.True(drops < 250, $"2500 deaths and a prune of 2500 gone holders took {drops:F0} ms");
            for (uint i = 0; i < holders; i += 499) Assert.Null(StatusControls.HeldOf(new EntityId(50_000 + i), shield));
            Assert.Equal(holds.Taken.Count, holds.Let.Count);  // every stun's hold was let go with its holder
        }
        finally
        {
            StatusControls.Forget("controls-bench");
        }
    }

    [Fact]
    public void Shields_take_a_hit_in_the_order_they_started()
    {
        var first = StatusControls.TagOf("controls-order", "zz-first");
        var second = StatusControls.TagOf("controls-order", "aa-second");
        StatusControls.Add(first, new StatusControls.Spec("controls-order", "zz-first", 10, null, null, false));
        StatusControls.Add(second, new StatusControls.Spec("controls-order", "aa-second", 10, null, null, false));
        var holder = new EntityId(5004);
        StatusControls.OnSignal(Signal(first, holder));
        StatusControls.OnSignal(Signal(second, holder));
        var hit = Hit(holder, 15);
        StatusControls.OnHurt(hit);
        Assert.Equal(0, hit.Amount);
        Assert.Equal(0, StatusControls.HeldOf(holder, first)!.Pool);
        Assert.Equal(5, StatusControls.HeldOf(holder, second)!.Pool);
        StatusControls.Forget("controls-order");
    }

    [Fact]
    public void A_cancelled_hit_takes_nothing_from_a_shield()
    {
        var tag = StatusControls.TagOf("controls-cancel", "ward");
        StatusControls.Add(tag, new StatusControls.Spec("controls-cancel", "ward", 10, null, null, false));
        var holder = new EntityId(5005);
        StatusControls.OnSignal(Signal(tag, holder));
        var hit = Hit(holder, 4);
        hit.Cancel();                                           // a handler before it (the shield runs at EventPriority.Lowest) cancelled it
        StatusControls.OnHurt(hit);
        Assert.Equal(10, StatusControls.HeldOf(holder, tag)!.Pool);
        StatusControls.Forget("controls-cancel");
    }

    [Fact]
    public void A_shield_of_some_types_takes_only_their_share()
    {
        var parts = new DamageVector([0.5f, 0, 0, 0.5f]);   // half cut, half fire
        var byType = DamageAmounts.Scale(parts, 40);
        int[] Shares() => DamageTypes.All.Select(t => byType[t]).ToArray();
        Assert.Equal(20, StatusControls.Takes(Shares(), 40, 40, [DamageType.Fire]));
        Assert.Equal(40, StatusControls.Takes(Shares(), 40, 40, [DamageType.Fire, DamageType.Cut]));
        Assert.Equal(0, StatusControls.Takes(Shares(), 40, 40, [DamageType.Ice]));
        Assert.Equal(40, StatusControls.Takes(Shares(), 40, 40, null));
        var left = Shares();
        Assert.Equal(10, StatusControls.Takes(left, 40, 10, [DamageType.Fire, DamageType.Cut]));
        Assert.Equal(10, StatusControls.Takes(left, 30, 10, null));
        Assert.Equal(10, StatusControls.Takes(left, 20, 20, [DamageType.Fire]));
    }

    [Theory]
    [InlineData(DamageType.Fire, 20, 20)]
    [InlineData(DamageType.Cut, 0, 0)]
    public void Stacked_shields_take_each_part_of_a_hit_only_once(DamageType secondType, int damage, int left)
    {
        const string mod = "controls-mixed";
        var first = StatusControls.TagOf(mod, "fire");
        var second = StatusControls.TagOf(mod, "other");
        StatusControls.Add(first, new(mod, "fire", 20, [DamageType.Fire], null, false));
        StatusControls.Add(second, new(mod, "other", 20, [secondType], null, false));
        EntityId holder = new(6200);
        try
        {
            StatusControls.OnSignal(Signal(first, holder));
            StatusControls.OnSignal(Signal(second, holder));
            var hit = new EntityHurtEvent(new CombatNative.Event { Target = holder.Value, Amount = 40 }, new DamageVector([1, 0, 0, 1]));
            StatusControls.OnHurt(hit);
            Assert.Equal(damage, hit.Amount);
            Assert.Equal(0, StatusControls.HeldOf(holder, first)!.Pool);
            Assert.Equal(left, StatusControls.HeldOf(holder, second)!.Pool);
            Assert.Equal(left, Ui.ShieldBars.Get(holder));
        }
        finally { StatusControls.Forget(mod); }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(0.5)]
    public void Ending_a_repeated_stun_also_releases_its_hold_and_bar_without_an_end_signal(double factor)
    {
        using var f = new FakeHolds();
        using var w = new FakeStunWorld();
        const string mod = "controls-stun-shield";
        var tag = StatusControls.TagOf(mod, "ward");
        StatusControls.Add(tag, new(mod, "ward", 50, null, null, true)
            { Seconds = 4, Diminish = new StunDiminish { Window = 10, Factor = factor } });
        EntityId holder = new(6201);
        try
        {
            StatusControls.OnSignal(Signal(tag, holder));
            Assert.Equal(50, Ui.ShieldBars.Get(holder));
            w.Clock += 1000;
            StatusControls.OnSignal(Signal(tag, holder));
            w.Clock += 2000;
            StatusControls.EndDiminished();
            Assert.Single(w.TakenOff);
            Assert.Null(StatusControls.HeldOf(holder, tag));
            Assert.Equal(0, Ui.ShieldBars.Get(holder));
            Assert.Equal(f.Taken, f.Let);
        }
        finally { StatusControls.Drop(holder); StatusControls.Forget(mod); }
    }

    [Fact]
    public void A_short_stun_window_does_not_erase_another_status_longer_history()
    {
        using var f = new FakeHolds();
        using var w = new FakeStunWorld();
        const string mod = "controls-windows";
        var a = StatusControls.TagOf(mod, "long");
        var b = StatusControls.TagOf(mod, "short");
        StatusControls.Add(a, new(mod, "long", null, null, null, true)
            { Seconds = 4, Diminish = new StunDiminish { Window = 20, Factor = 0.5 } });
        StatusControls.Add(b, new(mod, "short", null, null, null, true)
            { Seconds = 1, Diminish = new StunDiminish { Window = 2, Factor = 0.5 } });
        EntityId holder = new(6202);
        try
        {
            StatusControls.OnSignal(Signal(a, holder));
            StatusControls.OnSignal(Signal(a | StatusControls.EndBit, holder));
            w.Clock += 5000;
            StatusControls.OnSignal(Signal(b, holder));
            StatusControls.OnSignal(Signal(b | StatusControls.EndBit, holder));
            w.Clock += 3000;
            StatusControls.OnSignal(Signal(a, holder));   // two previous stuns during its 20 s window
            w.Clock += 1000;
            StatusControls.EndDiminished();
            Assert.Equal([(holder.Value, "long")], w.TakenOff);
        }
        finally { StatusControls.Drop(holder); StatusControls.Forget(mod); }
    }

    [Fact]
    public void A_hosted_world_drops_holders_but_keeps_the_status_for_the_next_world()
    {
        using var f = new FakeHolds();
        using var w = new FakeStunWorld();
        const string mod = "controls-world";
        var tag = StatusControls.TagOf(mod, "ward");
        StatusControls.Add(tag, new(mod, "ward", 50, null, null, true)
            { Seconds = 4, Diminish = new StunDiminish { Window = 10, Factor = 0 } });
        EntityId holder = new(6203);
        try
        {
            StatusControls.OnSignal(Signal(tag, holder));
            StatusControls.WorldEnded();
            Assert.Null(StatusControls.HeldOf(holder, tag));
            Assert.Equal(0, Ui.ShieldBars.Get(holder));
            Assert.Equal(f.Taken, f.Let);
            StatusControls.OnSignal(Signal(tag, holder));
            Assert.Empty(w.TakenOff);
            Assert.Equal(50, Ui.ShieldBars.Get(holder));
        }
        finally { StatusControls.Drop(holder); StatusControls.Forget(mod); }
    }

    [Fact]
    public void Tags_are_stable_and_never_shared()
    {
        var a = StatusControls.TagOf("controls-test3", "x");
        Assert.Equal(a, StatusControls.TagOf("controls-test3", "x"));
        Assert.NotEqual(a, StatusControls.TagOf("controls-test3", "y"));
        Assert.Equal(StatusControls.TagBit, a & 0xFFFF0000);
        Assert.Equal(0u, a & StatusControls.EndBit);
    }

    private static string Listing(ModBlocks mod, string key) => mod.Programs.Values.Single(p => p.Key == key).Listing;

    [Fact]
    public void A_shield_status_signals_its_start_and_end_and_has_an_onAbsorb_program()
    {
        var mod = NewMod();
        Compiler.Lower(mod, "ward", BlockJson.Parse<StatusBlock>(
            """{ "name": "Ward", "seconds": 10, "absorbs": { "amount": 50, "types": ["fire", "fog"], "onAbsorb": [ { "damage": { "fire": 5 } } ] } }"""));
        var status = Listing(mod, "ward.status");
        Assert.Contains("statusStarted", status);
        Assert.Contains("statusEnded", status);
        Assert.Contains("applyDamage", Listing(mod, "ward.absorb"));
    }

    [Fact]
    public void Root_and_stun_take_move_speed_and_a_stun_signals()
    {
        var mod = NewMod();
        Compiler.Lower(mod, "snare", new StatusBlock { Name = "Snare", Seconds = 3, Controls = StatusControl.Root });
        Assert.Contains("applyAttributeValue", Listing(mod, "snare.status"));
        Assert.DoesNotContain("statusStarted", Listing(mod, "snare.status"));
        Compiler.Lower(mod, "daze", BlockJson.Parse<StatusBlock>("""{ "name": "Daze", "seconds": 2, "controls": "stun" }"""));
        Assert.Contains("statusStarted", Listing(mod, "daze.status"));
        Assert.Contains("applyAttributeValue", Listing(mod, "daze.status"));
        var e = Assert.Throws<BlockError>(() => Compiler.Lower(mod, "both", new StatusBlock { Name = "B", Seconds = 1, Controls = StatusControl.Root, Modifies = { [Stat.MoveSpeed] = -0.5 } }));
        Assert.Contains("controls", e.Message);
    }

    [Theory]
    [InlineData("""{ "name": "W", "seconds": 1, "absorbs": { "amount": 0 } }""", "absorbs.amount")]
    [InlineData("""{ "name": "W", "seconds": 1, "absorbs": { "amount": 5, "types": [] } }""", "absorbs.types")]
    public void Shield_mistakes_are_refused_by_field(string json, string field)
    {
        var e = Assert.Throws<BlockError>(() => Compiler.Lower(NewMod(), "w", BlockJson.Parse<StatusBlock>(json)));
        Assert.Contains(field, e.Message);
    }

    [Fact]
    public void Long_stun_and_the_other_reactions_are_flinches()
    {
        Assert.Equal((int)HitReaction.LongStun, (int)Flinch.LongStun);
        Assert.Equal((int)HitReaction.TrapStun, (int)Flinch.TrapStun);
        Assert.Equal((int)HitReaction.ThrowIntoAir, (int)Flinch.ThrowIntoAir);
        Assert.Equal((int)HitReaction.Boss, (int)Flinch.Boss);
        Assert.Equal(Flinch.LongStun, BlockJson.Parse<EffectBlock>("""{ "flinch": "longStun" }""").Flinch);
    }

    // ---- 1.0 full player stun (kiln#423) ----

    private sealed class FakePlayerStun : IDisposable
    {
        public readonly List<uint> Staggered = [], Acquired = [], Released = [];
        public readonly HashSet<uint> Gone = [];
        private readonly Func<EntityId, StatusControls.Spec, IDisposable?> _acquirePlayer = StatusControls.AcquirePlayer;
        private readonly Action<EntityId, StatusControls.Spec> _longStun = StatusControls.LongStun;
        private readonly Func<EntityId, bool> _inWorld = StatusControls.InWorld;

        public FakePlayerStun()
        {
            StatusControls.AcquirePlayer = (e, _) =>
            {
                Acquired.Add(e.Value);
                return new DisposeCallback(() => Released.Add(e.Value));
            };
            StatusControls.LongStun = (e, _) => Staggered.Add(e.Value);
            StatusControls.InWorld = e => !Gone.Contains(e.Value);
        }

        public void Dispose()
        {
            StatusControls.AcquirePlayer = _acquirePlayer;
            StatusControls.LongStun = _longStun;
            StatusControls.InWorld = _inWorld;
        }

        private sealed class DisposeCallback(Action onDispose) : IDisposable
        {
            private int _done;
            public void Dispose() { if (Interlocked.Exchange(ref _done, 1) == 0) onDispose(); }
        }
    }

    private sealed class LogCapture(IKilnBackend inner) : IKilnBackend
    {
        public readonly List<string> Lines = [];
        public string Version => inner.Version;
        public bool IsTickThread => inner.IsTickThread;
        public bool HasFeature(string name) => inner.HasFeature(name);
        public nint Service(string name, uint minVersion) => inner.Service(name, minVersion);
        public bool OnServerWorldThread => inner.OnServerWorldThread;
        public ulong OwnerCreate(string id) => inner.OwnerCreate(id);
        public bool CanRevokeOwners => inner.CanRevokeOwners;
        public void OwnerRevoke(ulong owner) => inner.OwnerRevoke(owner);
        public void Log(ulong owner, LogLevel level, string text) => Lines.Add(text);
    }

    [Fact]
    public void Player_stun_staggers_shares_one_hold_and_cleans_up_on_every_exit()
    {
        using var ps = new FakePlayerStun();
        using var w = new FakeStunWorld();
        const string mod = "controls-player-stun";
        var a = StatusControls.TagOf(mod, "bash");
        var b = StatusControls.TagOf(mod, "petrify");
        StatusControls.Add(a, new StatusControls.Spec(mod, "bash", null, null, null, true) { StunPlayers = true, Seconds = 4, Diminish = new StunDiminish { Window = 10, Factor = 0.5 } });
        StatusControls.Add(b, new StatusControls.Spec(mod, "petrify", null, null, null, true) { StunPlayers = true, Seconds = 4 });
        var p1 = new EntityId(1);
        var p2 = new EntityId(2);
        var p3 = new EntityId(3);
        var p4 = new EntityId(4);
        try
        {
            // Overlapping stuns stagger again but share one PlayerActionHold until the last ends
            StatusControls.OnSignal(Signal(a, p1));
            StatusControls.OnSignal(Signal(b, p1));
            Assert.Equal([1u, 1u], ps.Staggered);
            Assert.Equal([1u], ps.Acquired);
            Assert.True(StatusControls.HasPlayerHold(p1));
            StatusControls.OnSignal(Signal(a | StatusControls.EndBit, p1));
            Assert.Empty(ps.Released);
            Assert.True(StatusControls.HasPlayerHold(p1));
            StatusControls.OnSignal(Signal(b | StatusControls.EndBit, p1));
            Assert.Equal([1u], ps.Released);
            Assert.False(StatusControls.HasPlayerHold(p1));

            // Death / leave (Drop) releases the player hold
            StatusControls.OnSignal(Signal(b, p2));
            Assert.True(StatusControls.HasPlayerHold(p2));
            StatusControls.Drop(p2);
            Assert.False(StatusControls.HasPlayerHold(p2));
            Assert.Contains(2u, ps.Released);

            // Prune releases a gone player's hold
            StatusControls.OnSignal(Signal(b, p3));
            ps.Gone.Add(p3.Value);
            StatusControls.Prune();
            Assert.False(StatusControls.HasPlayerHold(p3));
            Assert.Contains(3u, ps.Released);

            // WorldEnded releases all player holds
            StatusControls.OnSignal(Signal(b, p4));
            StatusControls.WorldEnded();
            Assert.False(StatusControls.HasPlayerHold(p4));
            Assert.Contains(4u, ps.Released);

            // Diminishing returns ends player stun early and releases hold
            StatusControls.OnSignal(Signal(a, p1));
            StatusControls.OnSignal(Signal(a | StatusControls.EndBit, p1));
            w.Clock += 1000;
            StatusControls.OnSignal(Signal(a, p1));  // half time = 2 s
            Assert.True(StatusControls.HasPlayerHold(p1));
            w.Clock += 2100;
            StatusControls.EndDiminished();
            Assert.False(StatusControls.HasPlayerHold(p1));
            Assert.Contains((1u, "bash"), w.TakenOff);

            // Mod unload (Forget) releases player hold
            StatusControls.OnSignal(Signal(b, p1));
            Assert.True(StatusControls.HasPlayerHold(p1));
            StatusControls.Forget(mod);
            Assert.False(StatusControls.HasPlayerHold(p1));
        }
        finally
        {
            StatusControls.Forget(mod);
        }
    }

    [Fact]
    public void Blocks_StatusOn_reports_Held_for_a_stunned_player()
    {
        using var ps = new FakePlayerStun();
        var mod = NewMod();
        mod.BootBuiltFor = new Version(1, 0, 0);
        var (handle, low, _) = Compiler.Lower(mod, "shock", new StatusBlock { Name = "Shock", Seconds = 3, Controls = StatusControl.Stun });
        low.RunAfterCommitForTests();
        var tag = StatusControls.TagOf(mod.Id, "shock");
        var player = new EntityId(5);
        try
        {
            StatusControls.OnSignal(Signal(tag, player));
            var state = AffixBlockFace.TheBlocks.StatusOn(player, handle);
            Assert.NotNull(state);
            Assert.True(state!.Held);
            StatusControls.OnSignal(Signal(tag | StatusControls.EndBit, player));
            Assert.Null(AffixBlockFace.TheBlocks.StatusOn(player, handle));
        }
        finally
        {
            StatusControls.Forget(mod.Id);
        }
    }

    [Theory]
    [InlineData("1.0.0", true, false)]
    [InlineData("1.2.0", true, false)]
    [InlineData("0.2.71", false, true)]
    [InlineData(null, false, true)]
    public void StunPlayers_defaults_by_mod_API_and_logs_once_for_0x(string? builtFor, bool expected, bool logsInfo)
    {
        var savedBackend = Backend.Current;
        var cap = new LogCapture(savedBackend);
        Backend.Current = cap;
        var mod = NewMod();
        mod.BootBuiltFor = builtFor is null ? null : Version.Parse(builtFor);
        try
        {
            Compiler.Lower(mod, "zap", new StatusBlock { Name = "Zap", Seconds = 2, Controls = StatusControl.Stun }).Low.RunAfterCommitForTests();
            var spec = StatusControls.SpecOf(StatusControls.TagOf(mod.Id, "zap"))!;
            Assert.Equal(expected, spec.StunPlayers);
            if (logsInfo)
                Assert.Single(cap.Lines, l => l.Contains("stunPlayers") && l.Contains("before 1.0"));
            else
                Assert.DoesNotContain(cap.Lines, l => l.Contains("stunPlayers"));
        }
        finally
        {
            Backend.Current = savedBackend;
            StatusControls.Forget(mod.Id);
        }
    }

    [Theory]
    [InlineData("0.2.71", true)]
    [InlineData("1.0.0", false)]
    public void Explicit_StunPlayers_overrides_the_mod_API_default_without_logging(string builtFor, bool explicitValue)
    {
        var savedBackend = Backend.Current;
        var cap = new LogCapture(savedBackend);
        Backend.Current = cap;
        var mod = NewMod();
        mod.BootBuiltFor = Version.Parse(builtFor);
        try
        {
            var json = $$"""{ "name": "Zap", "seconds": 2, "controls": "stun", "stunPlayers": {{(explicitValue ? "true" : "false")}} }""";
            Compiler.Lower(mod, "zap", BlockJson.Parse<StatusBlock>(json)).Low.RunAfterCommitForTests();
            var spec = StatusControls.SpecOf(StatusControls.TagOf(mod.Id, "zap"))!;
            Assert.Equal(explicitValue, spec.StunPlayers);
            Assert.DoesNotContain(cap.Lines, l => l.Contains("stunPlayers"));
        }
        finally
        {
            Backend.Current = savedBackend;
            StatusControls.Forget(mod.Id);
        }
    }

    [Fact]
    public void StunPlayers_is_refused_on_a_non_stun_status()
    {
        var e = Assert.Throws<BlockError>(() => Compiler.Lower(NewMod(), "snare",
            BlockJson.Parse<StatusBlock>("""{ "name": "S", "seconds": 2, "controls": "root", "stunPlayers": true }""")));
        Assert.Equal("stunPlayers", e.Field);
    }
}
