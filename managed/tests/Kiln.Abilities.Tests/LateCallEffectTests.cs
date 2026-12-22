// SPDX-License-Identifier: MIT
// Kiln 1.0, late calls: code of a mod that already unloaded grants no immunity, changes no healing and adds no buff tag, so no
// player stays immune or weakened because of a mod that is gone. What a live mod adds with no mod on the thread goes when it
// unloads.
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace Kiln.AbilitiesTests;

public sealed class LateCallEffectTests : IDisposable
{
    private const uint Buff = 0x0badf00d;  // no game buff: no tags and no name of its own
    private static readonly EntityId Creature = new(5000);
    private static readonly BuffTag Tag = new("late-test");

    public LateCallEffectTests()
    {
        BuffHealing.BuffsOverride = _ => [Buff];
        BuffTags.NameOverride = _ => null;
    }

    public void Dispose()
    {
        BuffHealing.BuffsOverride = null;
        BuffTags.NameOverride = null;
    }

    private static bool Tagged() => BuffTags.Of(Buff).Contains(Tag);

    [Fact]
    public void A_late_immunity_grant_holds_nothing()
    {
        using var backend = new LateTickBackend();
        var old = LateMods.New("late-immunity");
        var before = Abilities.ImmunitiesInForce().Count;
        LateCalls.LateCall(old, () =>
        {
            Assert.False(Abilities.GrantImmunity(Creature, Buff).Active);
            Assert.False(Abilities.GrantImmunityForAll(Buff).Active);
        }, () => Abilities.ImmunitiesInForce().Count, LateCallShapes.NullUnderFlow);
        Assert.Equal(before, Abilities.ImmunitiesInForce().Count);
    }

    // Kiln running the mod's code as it unloads: a lane kept for it now would never be forgotten, and would hold the mod
    [Fact]
    public void A_mod_that_unloaded_gets_no_explosion_lane_of_its_own()
    {
        using var backend = new LateTickBackend();
        var mod = LateMods.New("late-lane");
        var kilns = ExplosionWorld.Lane();
        HostAccess.Current = mod;
        try
        {
            Assert.Same(mod, ExplosionWorld.Lane());
            mod.Retire();
            var handlers = mod.RetiringHandlers;
            Assert.Same(kilns, ExplosionWorld.Lane());
            Assert.Equal(handlers, mod.RetiringHandlers);
        }
        finally
        {
            HostAccess.Current = null;
        }
    }

    private sealed class NoNatives : IImmunityNatives
    {
        public IDisposable? Attach(NativeWrapHandler handler, out string? why)
        {
            why = "no game";
            return null;
        }

        public void Log(string text) { }
    }

    [Fact]
    public void The_immunities_keep_none_of_a_gone_mod()
    {
        var set = new BuffImmunities(new NoNatives());
        var old = LateMods.New("gone-immunity");
        old.Retire();
        var handlers = old.RetiringHandlers;
        var immunity = set.Grant(Creature, Buff, old);
        Assert.False(immunity.Active);
        Assert.Equal(BuffImmunityEnd.OwnerUnloaded, immunity.EndedBy);
        Assert.Empty(set.Active);
        Assert.False(set.IsImmune(Creature.Value, Buff));
        Assert.Equal(handlers, old.RetiringHandlers);
    }

    [Fact]
    public void Late_healing_and_tag_adds_change_nothing()
    {
        using var backend = new LateTickBackend();
        var old = LateMods.New("late-effects");
        LateCalls.LateCall(old, () =>
        {
            Abilities.AddHealingReceivedWhile(Buff, -0.5);
            BuffTags.Add(Buff, Tag);
        }, () => (BuffHealing.Sum(Creature), Tagged()));
        Assert.Equal((0.0, false), (BuffHealing.Sum(Creature), Tagged()));
        backend.AssertRetiredSaid(old, "Abilities.AddHealingReceivedWhile", "BuffTags.Add");
    }

    [Fact]
    public void A_live_mods_adds_with_no_mod_on_the_thread_go_when_it_unloads()
    {
        using var backend = new LateTickBackend();
        var mod = LateMods.New("live-effects");
        var before = BuffHealing.Sum(Creature);
        LateMods.OwnCode(mod, typeof(OwnEffects), nameof(OwnEffects.Add), Buff, "late-test");
        Assert.Equal((before - 0.5, true), (BuffHealing.Sum(Creature), Tagged()));
        mod.Retire();
        Assert.Equal((before, false), (BuffHealing.Sum(Creature), Tagged()));
    }
}

public static class OwnEffects
{
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    public static void Add(uint buff, string tag)
    {
        Abilities.AddHealingReceivedWhile(buff, -0.5);
        BuffTags.Add(buff, new BuffTag(tag));
    }
}
