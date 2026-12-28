// SPDX-License-Identifier: MIT
// Blocks, broken guards and parries on the kit (since Kiln 1.0): Kiln.Combat's own code on what the test says a guard did.
using Xunit;

namespace Kiln.TestKit.Tests;

public sealed class GuardFakeMod : Mod;

/// <summary>What the mod's handlers got. The lists are the test's: a mod's own class is loaded a second time, in the mod's context.</summary>
public sealed class GuardSeen
{
    public readonly List<HitBlockedEvent> Blocks = [];
    public readonly List<AttackParriedEvent> Parries = [];
    public readonly List<EntityDamagedEvent> Hits = [];
}

public sealed class GuardFakeTests
{
    private static (KilnHarness Kiln, GuardSeen Mod, FakePlayer Ada, EntityId Wolf) Start()
    {
        var kiln = new KilnHarness();
        var mod = kiln.Load<GuardFakeMod>(new ModManifest("guard-fake"));
        kiln.Boot();
        kiln.Step();
        var seen = new GuardSeen();
        kiln.As(mod, () =>
        {
            Events.On<HitBlockedEvent>(seen.Blocks.Add);
            Events.On<AttackParriedEvent>(seen.Parries.Add);
            Events.On<EntityDamagedEvent>(seen.Hits.Add);
        });
        var ada = kiln.Players.Join("Ada", position: new WorldPosition(1, 2, 3));
        kiln.Step();  // from here on the player has an entity
        var wolf = kiln.Entities.Create(new WorldPosition(4, 0, 0));
        kiln.Combat.SetHealth(ada.Entity, 150, 150);
        kiln.Combat.SetHealth(wolf, 100, 100);
        kiln.Step(2);
        return (kiln, seen, ada, wolf);
    }

    [Fact]
    public void A_block_and_a_broken_guard_are_one_event_each_and_no_damage()
    {
        var (kiln, mod, ada, wolf) = Start();
        using var _ = kiln;
        kiln.Combat.Block(ada.Entity, wolf, 25, guardMaterial: HitMaterial.PlateArmour, sourceMaterial: HitMaterial.Leather,
            position: new WorldPosition(1.5, 3, 3));
        kiln.Step();
        var e = Assert.Single(mod.Blocks);
        Assert.Equal((ada.Entity, wolf, wolf, 25, false, true), (e.Blocker, e.Attacker, e.Source, e.StaminaCost, e.GuardBroken, e.IsPlayer));
        Assert.Equal((HitMaterial.PlateArmour, HitMaterial.Leather), (e.GuardMaterial, e.SourceMaterial));
        Assert.Equal(AttackCategories.Melee, e.Attacks);
        Assert.Null(e.WeaponCategory);
        Assert.Equal(new WorldPosition(1.5, 3, 3), e.Position);
        Assert.NotEqual(0u, e.ImpactId);
        Assert.True(e.Involves(ada.Entity) && e.Involves(wolf) && !e.Involves(default));

        // a creature behind its guard, hit by a player, and the guard breaks: one event, and the hitter is its player
        kiln.Combat.Block(wolf, ada.Entity, 40, guardBroken: true);
        kiln.Step();
        Assert.Equal(2, mod.Blocks.Count);
        e = mod.Blocks[1];
        Assert.Equal((wolf, true, false, ada.Entity), (e.Blocker, e.GuardBroken, e.IsPlayer, e.OwnerPlayer));
        Assert.Null(e.GuardMaterial);

        // a trap: nobody behind it, and the blocker's own place
        kiln.Combat.Block(ada.Entity);
        kiln.Step();
        Assert.Equal((EntityId.None, EntityId.None, 0), (mod.Blocks[2].Attacker, mod.Blocks[2].OwnerPlayer, mod.Blocks[2].StaminaCost));
        Assert.Equal(new WorldPosition(1, 2, 3), mod.Blocks[2].Position);

        kiln.Step(3);
        Assert.Equal(3, mod.Blocks.Count);
        Assert.Empty(mod.Hits);
        Assert.Empty(mod.Parries);
        Assert.Equal((150, 100), (kiln.Combat.Health(ada.Entity)!.Current, kiln.Combat.Health(wolf)!.Current));
    }

    [Fact]
    public void A_parry_names_both_and_is_no_block()
    {
        var (kiln, mod, ada, wolf) = Start();
        using var _ = kiln;
        kiln.Combat.Parry(ada.Entity, wolf, 30);
        kiln.Step(2);
        var e = Assert.Single(mod.Parries);
        Assert.Equal((ada.Entity, wolf, 30, true, new WorldPosition(1, 2, 3)), (e.Parrier, e.Attacker, e.StaminaDrain, e.IsPlayer, e.Position));
        Assert.True(e.Involves(wolf) && e.Involves(ada.Entity));
        Assert.Empty(mod.Blocks);
        Assert.Empty(mod.Hits);
    }

    [Fact]
    public void The_step_is_the_Pre_that_reports_the_guard_events()
    {
        var (kiln, mod, ada, wolf) = Start();
        using var _ = kiln;
        kiln.Combat.Block(ada.Entity, wolf);
        kiln.Combat.Parry(ada.Entity, wolf);
        kiln.Step();
        Assert.Equal(kiln.CurrentStep, Assert.Single(mod.Blocks).Step);
        Assert.Equal(kiln.CurrentStep, Assert.Single(mod.Parries).Step);
    }

    [Theory]
    [InlineData("combat.deaths", false, false)]
    [InlineData("combat.blocks", false, true)]
    [InlineData("combat.parries", true, false)]
    public void Only_available_guard_readers_deliver(string feature, bool blocks, bool parries)
    {
        var (kiln, mod, ada, wolf) = Start();
        using var _ = kiln;
        kiln.Capabilities.Override(feature, false);
        kiln.Combat.Block(ada.Entity, wolf);
        kiln.Combat.Parry(ada.Entity, wolf);
        kiln.Step();
        var status = kiln.Run(() => Combat.Status)!;
        Assert.Equal((blocks, parries, blocks, parries),
            (status.Blocks, status.Parries, mod.Blocks.Count > 0, mod.Parries.Count > 0));
        kiln.Capabilities.ClearOverride(feature);
        kiln.Combat.Block(ada.Entity, wolf);
        kiln.Combat.Parry(ada.Entity, wolf);
        kiln.Step();
        Assert.Equal((blocks ? 2 : 1, parries ? 2 : 1), (mod.Blocks.Count, mod.Parries.Count));
    }

    [Fact]
    public void A_filter_lets_only_its_players_blocks_through()
    {
        var (kiln, mod, ada, wolf) = Start();
        using var _ = kiln;
        var bo = kiln.Players.Join("Bo");
        kiln.Step();
        var mine = new List<HitBlockedEvent>();
        kiln.Run(() => Events.On<HitBlockedEvent>(mine.Add, EventFilter.ForEntity(ada.Entity)));
        kiln.Combat.Block(ada.Entity, wolf);
        kiln.Combat.Block(bo.Entity, wolf);
        kiln.Step();
        Assert.Equal(2, mod.Blocks.Count);
        Assert.Equal(ada.Entity, Assert.Single(mine).Blocker);
    }

    [Fact]
    public void Nothing_that_was_there_starts_to_fire_for_a_block()
    {
        using var kiln = new KilnHarness();
        var bystander = kiln.Load<GuardFakeMod>(new ModManifest("guard-bystander"));
        kiln.Boot();
        kiln.Step();
        var hits = new List<EntityDamagedEvent>();  // only the damage: nobody asks for blocks
        kiln.As(bystander, () => Events.On<EntityDamagedEvent>(hits.Add));
        var ada = kiln.Players.Join("Ada");
        kiln.Step();
        var wolf = kiln.Entities.Create(default);
        kiln.Combat.SetHealth(ada.Entity, 150, 150);
        kiln.Step(2);
        kiln.Combat.Block(ada.Entity, wolf, 25, guardBroken: true);
        kiln.Combat.Parry(ada.Entity, wolf);
        kiln.Step(3);
        Assert.Empty(hits);
        Assert.True(kiln.Run(() => Combat.Status) is { Blocks: true, Parries: true });
        Assert.Equal(CapabilityState.Available, kiln.Run(() => Capabilities.Get("combat.blocks")).State);
        Assert.Equal(CapabilityState.Available, kiln.Run(() => Capabilities.Get("combat.parries")).State);
    }

    [Fact]
    public void A_players_body_material_is_what_the_test_says_and_null_until_then()
    {
        using var kiln = new KilnHarness();
        kiln.Boot();
        var ada = kiln.Players.Join("Ada");
        var bo = kiln.Players.Join("Bo");
        kiln.Step();
        Assert.Null(kiln.Run(() => Combat.BodyMaterial(ada.Entity)));
        kiln.Combat.SetBodyMaterial(ada.Entity, HitMaterial.ChainMail);
        Assert.Equal(HitMaterial.ChainMail, kiln.Run(() => Combat.BodyMaterial(ada.Entity)));
        Assert.True(kiln.Run(() => Combat.BodyMaterial(ada.Entity))!.Value.IsArmour);
        Assert.Null(kiln.Run(() => Combat.BodyMaterial(bo.Entity)));
        Assert.Null(kiln.Run(() => Combat.BodyMaterial(default)));
        kiln.Combat.SetBodyMaterial(ada.Entity, null);
        Assert.Null(kiln.Run(() => Combat.BodyMaterial(ada.Entity)));
    }
}
