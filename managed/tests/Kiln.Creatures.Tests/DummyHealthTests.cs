// SPDX-License-Identifier: MIT
// Regression for /creature dummy on a 99 HP scavenger. The kit concludes all the hits a Pre released together, then
// delivers their damage records before the next batch of pending hits, as kiln.combat does.
using Kiln;
using Kiln.TestKit;
using Xunit;
using N = Kiln.DecisionsNative;

namespace Kiln.CreaturesTests;

[CollectionDefinition("DummyHealth", DisableParallelization = true)]
public sealed class DummyHealthCollection;

[Collection("DummyHealth")]
public sealed class DummyHealthTests : IDisposable
{
    private sealed class Serials : IEntitySerialSource
    {
        public ulong Current = 1;
        public bool TryGetSerial(EntityId entity, out ulong serial) { serial = Current; return true; }
    }

    private readonly Serials _serials = new();
    private readonly IEntitySerialSource? _old = IdentitySources.Entities;
    private readonly KilnHarness _kit;
    private readonly EntityId _dummy;
    private readonly List<EntityId> _deaths = [];
    private readonly IDisposable _death;

    public DummyHealthTests()
    {
        FakeTables.Features([DeathDecisions.Row]);
        DeathDecisions.Ensure();
        _kit = new KilnHarness();
        _kit.Step(2);
        IdentitySources.Entities = _serials;
        _kit.Decisions.Model.SupportedHookKinds = 1ul << (int)N.KindDeath;
        _dummy = Enemy();
        _death = Events.On<EntityDeathEvent>(e => _deaths.Add(e.Victim));
    }

    private EntityId Enemy()
    {
        var e = _kit.Entities.Create(new WorldPosition(1, 2, 3));
        _kit.Combat.SetHealth(e, 99, 99);
        return e;
    }

    private void Arm() => HealthFloors.SetDummy(EntityRef.Of(_dummy));

    private void Ready()
    {
        _kit.Run(() =>
        {
            HealthFloors.RequireDummy();
            Arm();
        });
        _kit.Step(); // the fake's v1 listener returns its interest here
        Assert.True(_kit.Run(() => Combat.Status?.Holding));
    }

    public void Dispose()
    {
        _death.Dispose();
        _kit.Run(HealthFloors.ClearAll);
        _kit.Step();
        _kit.Dispose();
        IdentitySources.Entities = _old;
    }

    [Fact]
    public void Four_dummies_take_back_to_back_high_hits_and_refill_after_the_hits_land()
    {
        EntityId[] dummies = [_dummy, Enemy(), Enemy(), Enemy()];
        _kit.Run(() => { foreach (var e in dummies) HealthFloors.SetDummy(EntityRef.Of(e)); });
        _kit.Step();
        for (var i = 0; i < 5; i++)
        {
            foreach (var e in dummies) _kit.Combat.HitWithImpact(e, 390, default, default, 100u + (uint)i);
            _kit.Step();
        }
        _kit.Step();
        Assert.Empty(_deaths);
        Assert.Equal(20, _kit.Combat.Hits.Count);
        Assert.All(_kit.Combat.Hits, h => Assert.Equal((FakeHitState.Applied, 99, 1), (h.State, h.Health.Before, h.Health.After)));
        foreach (var e in dummies) Assert.True(_kit.Combat.Health(e) is { Current: 99, Max: 99, Dead: false });
    }

    [Fact]
    public void Simultaneous_held_hits_share_one_budget_and_next_step_has_a_fresh_one()
    {
        Ready();
        var ordinary = Enemy();
        _kit.Combat.Hit(_dummy, 60);
        _kit.Combat.Hit(_dummy, 260);
        _kit.Combat.Hit(_dummy, 390);
        _kit.Combat.Hit(ordinary, 390);
        _kit.Step();
        _kit.Combat.Hit(_dummy, 390);
        _kit.Step(2);
        Assert.Equal([ordinary], _deaths);
        Assert.Equal([60, 38, 0, 390, 98], _kit.Combat.Hits.Select(h => h.Amount));
        Assert.True(_kit.Combat.Health(_dummy) is { Current: 99, Dead: false });
    }

    [Fact]
    public void Kiln_damage_shares_the_held_hit_budget_and_a_normal_floor_never_refills()
    {
        Ready();
        var normal = Enemy();
        _kit.Run(() => HealthFloors.Set(normal, 25, false));
        _kit.Combat.Hit(_dummy, 40);
        _kit.Step();
        _kit.Run(() =>
        {
            _ = Combat.Damage(_dummy, 100);
            _ = Combat.Damage(normal, 60);
            _ = Combat.Damage(normal, 60);
        });
        _kit.Step(2);
        Assert.Empty(_deaths);
        Assert.Equal([40, 58, 60, 14], _kit.Combat.Hits.Select(h => h.Amount));
        Assert.Equal(99, _kit.Combat.Health(_dummy)!.Current);
        Assert.Equal(25, _kit.Combat.Health(normal)!.Current);
    }

    [Fact]
    public void A_lethal_loss_outside_the_hit_pipeline_is_held_only_for_the_dummy()
    {
        Ready();
        var other = Enemy();
        _kit.Run(() => HealthFloors.Set(other, 1, true)); // a regular min-health 1 refill
        _kit.Step();
        var interest = _kit.Decisions.Model.InterestOf(N.KindDeath);
        Assert.False(interest.All);
        Assert.Equal([_dummy.Value], interest.Ids);
        // The kit has no game death program. Feed the boundary's request to the real dispatcher and apply the verdict.
        _kit.Decisions.Model.Finisher = a =>
        {
            if (a.Allow) return new(DecisionTerminal.Allowed);
            _kit.CombatFake!.Set(a.Subject.Value, a.SurvivalHealth, out var applied);
            return new(DecisionTerminal.Prevented, null, 0, applied);
        };
        _kit.Combat.SetHealth(_dummy, 0, 99);
        Assert.Equal(FakeTables.Ok, _kit.Decisions.Model.Capture(N.KindDeath, _dummy.Value, 0, new byte[24], 0, 0, out var id));
        _kit.Step();
        var outcome = Assert.Single(_kit.Decisions.Outcomes, r => r.Id == id);
        Assert.Equal(DecisionTerminal.Prevented, outcome.Status);
        Assert.Equal(99, _kit.Combat.Health(_dummy)!.Current);
        _kit.Run(() => HealthFloors.Clear(_dummy));
        _kit.Step();
        Assert.Empty(_kit.Decisions.Model.InterestOf(N.KindDeath).Ids);
        _kit.Combat.Hit(_dummy, 390);
        _kit.Step(2);
        Assert.Equal([_dummy], _deaths);
    }

    [Fact]
    public void Recycled_id_cannot_inherit_a_pending_refill_or_a_death_guard()
    {
        Ready();
        _kit.Run(() =>
        {
            var hit = Events.Post(new EntityHurtEvent(_dummy, default, default, 260, 99, 99, false));
            Assert.Equal(98, hit.Amount);
            _serials.Current++;
            _kit.Combat.SetHealth(_dummy, 20, 99);
            var dying = Events.Post(new EntityDyingEvent(default, new(_dummy.Value, true, 1, 2, 0, 0), 0, 99));
            Assert.False(dying.Canceled);
        });
        _kit.Step();
        Assert.Equal(20, _kit.Combat.Health(_dummy)!.Current);
        _kit.Combat.Hit(_dummy, 390);
        _kit.Step(2);
        Assert.Equal([_dummy], _deaths);
    }

    [Fact]
    public void Direct_area_and_burn_ticks_observe_the_live_health_and_repeated_refills()
    {
        Ready();
        _kit.Run(() =>
        {
            int Pending(int n, AttackCategories kind) => Events.Post(new EntityHurtEvent(new CombatNative.Event
            {
                Target = _dummy.Value, Amount = n, HealthBefore = 99, HealthMax = 99, AttackCategory = (byte)kind
            }, default)).Amount;
            Assert.Equal(29, Pending(29, AttackCategories.Magic));
            Assert.Equal(69, Pending(260, AttackCategories.Area | AttackCategories.Magic));
        });
        _kit.Step();
        for (int i = 0; i < 12; i++)
        {
            _kit.Combat.Hit(_dummy, 25);
            _kit.Step();
        }
        _kit.Step();
        Assert.Empty(_deaths);
        Assert.Equal(99, _kit.Combat.Health(_dummy)!.Current);
        Assert.All(_kit.Combat.Hits, h => Assert.Equal((FakeHitState.Applied, 25), (h.State, h.Amount)));
    }

    [Fact]
    public void A_mod_cannot_take_the_guard_with_it_and_replacing_the_floor_ends_the_guard()
    {
        var mod = _kit.Load<CreatureSpawnCommandTests.EmptyTestMod>(new ModManifest("dummy-holder"));
        _kit.Step();
        _kit.As(mod, Arm);
        _kit.Unload(mod);
        _kit.Step();
        Assert.Equal([_dummy.Value], _kit.Decisions.Model.InterestOf(N.KindDeath).Ids);
        _kit.Run(() => HealthFloors.Set(_dummy, 1, true));
        _kit.Step();
        Assert.Empty(_kit.Decisions.Model.InterestOf(N.KindDeath).Ids);
        _kit.Combat.Hit(_dummy, 260);
        _kit.Step(2);
        Assert.Empty(_deaths);
        Assert.Equal(99, _kit.Combat.Health(_dummy)!.Current);
    }

    [Fact]
    public void A_missing_death_hook_refuses_dummies_but_ordinary_floors_still_work()
    {
        _kit.Decisions.Model.SupportedHookKinds = 0;
        _kit.Run(() =>
        {
            Assert.Throws<CommandException>(HealthFloors.RequireDummy);
            HealthFloors.Set(_dummy, 25, false);
            Assert.Throws<KilnUnavailableException>(Arm);
            Assert.Equal((25, false), HealthFloors.Of(_dummy));
        });
    }

    [Fact]
    public void A_world_stop_ends_every_guard()
    {
        Ready();
        _kit.Run(() => Events.Post(new ServerStoppingEvent(_kit.CurrentStep, "world-stopping")));
        Assert.Null(HealthFloors.Of(_dummy));
        _kit.Step();
        Assert.Empty(_kit.Decisions.Model.InterestOf(N.KindDeath).Ids);
    }

    [Fact]
    public void A_low_dummy_left_at_one_by_a_non_hit_loss_can_take_the_next_hit()
    {
        Ready();
        _kit.Combat.SetHealth(_dummy, 1, 99);
        _kit.Combat.Hit(_dummy, 260);
        _kit.Step(2);
        Assert.Equal(98, Assert.Single(_kit.Combat.Hits).Amount);
        Assert.Equal(99, _kit.Combat.Health(_dummy)!.Current);
        _kit.Combat.SetHealth(_dummy, 25, 99);
        _kit.Step(30);
        Assert.Equal(99, _kit.Combat.Health(_dummy)!.Current);
    }
}
