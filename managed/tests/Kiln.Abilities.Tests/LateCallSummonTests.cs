// SPDX-License-Identifier: MIT
// Kiln 1.0, late calls: code of a mod that already unloaded tracks no summon and adds no summon rule, and what a live mod
// tracks with no mod on the thread goes when it unloads.
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace Kiln.AbilitiesTests;

public sealed class LateCallSummonTests : IDisposable
{
    private sealed class EverythingLives : ISummonWorld
    {
        public long NowMs => 10_000;
        public bool Exists(EntityId entity) => true;
        public bool Dead(EntityId entity) => false;
        public (Guid Template, long? SpawnTime)? Stamp(EntityId entity) => (Guid.Empty, 1);
        public bool Destroy(EntityId entity) => true;
    }

    private readonly SummonTable _table = SummonRuntime.Table;
    private readonly bool _autoStart = SummonRuntime.AutoStart;

    public LateCallSummonTests()
    {
        SummonRuntime.AutoStart = false;
        SummonRuntime.Table = new SummonTable(new EverythingLives());
    }

    public void Dispose()
    {
        SummonRuntime.Table = _table;
        SummonRuntime.AutoStart = _autoStart;
    }

    [Fact]
    public void A_late_track_tracks_nothing()
    {
        using var backend = new LateTickBackend();
        var old = LateMods.New("late-summon");
        LateCalls.LateCall(old, () => Assert.False(Summons.Track(new EntityId(5011), new EntityId(1))), () => SummonRuntime.Table.Tracked);
        backend.AssertRetiredSaid(old, "Summons.Track");
        Assert.Equal(0, SummonRuntime.Table.Tracked);
    }

    [Fact]
    public void A_gone_mod_adds_no_summon_rule()
    {
        using var backend = new LateTickBackend();
        var old = LateMods.New("late-summon-rule");
        var rule = new SummonRule("late-summon-rule:imps", 1, 2, SummonOverflow.ReplaceOldest, SummonDespawn.Caster, null, old.Info.Id);
        LateCalls.LateCall(old, () => Assert.Equal(rule.Key, SummonRuntime.Rule(rule)), () => SummonRuntime.Table.RuleOf(rule.Key) is not null,
            LateCallShapes.OnTick | LateCallShapes.DeadOnWorker);
        Assert.Null(SummonRuntime.Table.RuleOf(rule.Key));
    }

    [Fact]
    public void A_live_mods_summon_goes_when_it_unloads_also_tracked_with_no_mod_on_the_thread()
    {
        using var backend = new LateTickBackend();
        var mod = LateMods.New("live-summon");
        Assert.Equal(true, LateMods.OwnCode(mod, typeof(OwnSummons), nameof(OwnSummons.Track), 5011u));
        // counted where 0.2.0-dev.33.23 counted it: the group of a call with no mod on the thread
        Assert.Equal(1, Summons.Count(new EntityId(1), ""));
        mod.Retire();
        Assert.Equal(0, SummonRuntime.Table.Tracked);
    }
}

public static class OwnSummons
{
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    public static bool Track(uint summon) => Summons.Track(new EntityId(summon), new EntityId(1));
}
