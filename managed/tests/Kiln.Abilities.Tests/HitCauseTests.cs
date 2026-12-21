// SPDX-License-Identifier: MIT
using System.Linq;
using System.Reflection;
using Kiln.TestKit;
using Xunit;

namespace Kiln.AbilitiesTests;

[Collection("HitCauseTracker")]
public sealed class HitCauseTests : IDisposable
{
    private const uint SharedTotemProgramId = 996880756u;  // fire + ice totem shots share one program id

    public HitCauseTests()
    {
        HitCauseTracker.ResetForTest(deactivate: true);
        Spawn.SetOwnerTestSeams(null, null, null, null);
    }

    public void Dispose()
    {
        HitCauseTracker.ResetForTest(deactivate: true);
        Spawn.SetOwnerTestSeams(null, null, null, null);
    }

    [Fact]
    public void Fire_and_ice_totems_sharing_program_id_distinguish_cleanly()
    {
        var fireItem = new ItemId(10001);
        var iceItem = new ItemId(10002);
        var player1 = new EntityId(1);
        var player2 = new EntityId(2);
        var fireProj = new EntityId(2001);
        var fireTotem = new EntityId(2002);
        var fireShot = new EntityId(2003);
        var iceProj = new EntityId(2011);
        var iceTotem = new EntityId(2012);
        var iceShot = new EntityId(2013);

        HitCauseTracker.TestItemDisplayNameResolver = id => id == fireItem ? "Fire Totem Spell" : id == iceItem ? "Ice Totem Spell" : null;
        Abilities.EnableOwnerResolution();

        // Simulate multi-hop creation events observed by HitCauseTracker (even before hits fire).
        Spawn.EmitOwnerEventForTest(new EntitySpawnedByOwnerEvent(
            player1, player1, fireProj, Guid.NewGuid(), "Projectile_Thrown_Totem_Fire", fireItem, 0, 0, 0, 1, Spawn.OwnerFlagBrokenHierarchy, 10));
        Spawn.EmitOwnerEventForTest(new EntitySpawnedByOwnerEvent(
            player1, fireProj, fireTotem, Guid.NewGuid(), "Player_Ally_Totem_Projectile_Fire", fireItem, 51, 0x1eddccf9, 0, 2, Spawn.OwnerFlagBrokenHierarchy, 11));
        Spawn.EmitOwnerEventForTest(new EntitySpawnedByOwnerEvent(
            player1, fireTotem, fireShot, Guid.NewGuid(), "Generic_Empty", fireItem, 77, SharedTotemProgramId, 0, 2, 0, 12));

        Spawn.EmitOwnerEventForTest(new EntitySpawnedByOwnerEvent(
            player2, player2, iceProj, Guid.NewGuid(), "Projectile_Thrown_Totem_Ice", iceItem, 0, 0, 0, 1, Spawn.OwnerFlagBrokenHierarchy, 10));
        Spawn.EmitOwnerEventForTest(new EntitySpawnedByOwnerEvent(
            player2, iceProj, iceTotem, Guid.NewGuid(), "Player_Ally_Totem_Projectile_Ice", iceItem, 52, 0x22222222, 0, 2, Spawn.OwnerFlagBrokenHierarchy, 11));
        Spawn.EmitOwnerEventForTest(new EntitySpawnedByOwnerEvent(
            player2, iceTotem, iceShot, Guid.NewGuid(), "Generic_Empty", iceItem, 88, SharedTotemProgramId, 0, 2, 0, 12));

        // Shots arrive with Attacker = totem entity itself (Impact.Root = totem), Source = vanished shot entity, generic template.
        var fireCause = Abilities.CauseOf(fireTotem, fireShot, 77, SharedTotemProgramId);
        var iceCause = Abilities.CauseOf(iceTotem, iceShot, 88, SharedTotemProgramId);

        Assert.Equal(player1, fireCause.OwnerPlayer);
        Assert.Equal(HitCauseKind.Summon, fireCause.Kind);
        Assert.Equal(fireItem, fireCause.Item);
        Assert.Equal(0u, fireCause.SkillId);
        Assert.Equal(SharedTotemProgramId, fireCause.ProgramId);
        Assert.Equal("Player_Ally_Totem_Projectile_Fire", fireCause.TemplateName);
        Assert.Equal("Fire Totem Spell", fireCause.DisplayName);
        Assert.Equal(fireShot, fireCause.OriginEntity);

        Assert.Equal(player2, iceCause.OwnerPlayer);
        Assert.Equal(HitCauseKind.Summon, iceCause.Kind);
        Assert.Equal(iceItem, iceCause.Item);
        Assert.Equal(SharedTotemProgramId, iceCause.ProgramId);
        Assert.Equal("Player_Ally_Totem_Projectile_Ice", iceCause.TemplateName);
        Assert.Equal("Ice Totem Spell", iceCause.DisplayName);
    }

    [Fact]
    public void Direct_weapon_skips_generic_template_and_uses_item_display_name()
    {
        var sword = new ItemId(30001);
        var player = new EntityId(1);
        var impactEnt = new EntityId(4001);
        HitCauseTracker.TestItemDisplayNameResolver = id => id == sword ? "Sunforged Sword" : null;
        Abilities.EnableOwnerResolution();

        HitCauseTracker.RecordSyntheticSnapshot(new HitCauseTracker.SourceSnap
        {
            Entity = impactEnt,
            Spawner = player,
            OwnerPlayer = player,
            Item = sword,
            ImpactId = 410,
            ProgramId = 0x11223344,
            TemplateName = "Base_Impact_Equipment",
        });

        var cause = Abilities.CauseOf(player, impactEnt, 410, 0x11223344);
        Assert.Equal(player, cause.OwnerPlayer);
        Assert.Equal(HitCauseKind.Direct, cause.Kind);
        Assert.Equal(sword, cause.Item);
        Assert.Equal(0u, cause.SkillId);
        Assert.Null(cause.TemplateName);
        Assert.Equal("Sunforged Sword", cause.DisplayName);
    }

    [Fact]
    public void Skill_impact_sets_skill_kind_and_skill_id()
    {
        var player = new EntityId(3);
        var impactEnt = new EntityId(4100);
        HitCauseTracker.TestSkillDisplayNameResolver = id => id == 0x81d8b64f ? "Blink Attack" : null;
        Abilities.EnableOwnerResolution();

        HitCauseTracker.RecordSyntheticSnapshot(new HitCauseTracker.SourceSnap
        {
            Entity = impactEnt,
            Spawner = player,
            OwnerPlayer = player,
            SkillId = 0x81d8b64f,
            ImpactId = 411,
            ProgramId = 0x55667788,
            TemplateName = "Generic_Empty",
        });

        var cause = Abilities.CauseOf(player, impactEnt, 411, 0x55667788);
        Assert.Equal(player, cause.OwnerPlayer);
        Assert.Equal(HitCauseKind.Skill, cause.Kind);
        Assert.Equal(ItemId.None, cause.Item);
        Assert.Equal(0x81d8b64fu, cause.SkillId);
        Assert.Null(cause.TemplateName);
        Assert.Equal("Blink Attack", cause.DisplayName);
    }

    [Fact]
    public void Perk_proc_and_gem_effects_classify_accurately()
    {
        var player = new EntityId(4);
        var armor = new ItemId(50001);
        var perkEnt = new EntityId(4201);
        var procImpact = new EntityId(4202);
        var gem = new ItemId(50002);
        var gemImpact = new EntityId(4203);
        var gemBurst = new EntityId(4204);

        HitCauseTracker.TestItemDisplayNameResolver = id => id == armor ? "Warden Breastplate" : id == gem ? "Gem of Thunder" : null;
        Abilities.EnableOwnerResolution();
        HitCauseTracker.RecordEquipmentForTest(player, armor, new EntityId(4200), perkEntity: perkEnt, perkId: 99, gemItem: gem, gemEntity: gemImpact);

        // Perk proc impact spawned from perkEntity (transient entity resolved through equipment snapshot).
        HitCauseTracker.RecordSyntheticSnapshot(new HitCauseTracker.SourceSnap
        {
            Entity = procImpact,
            Spawner = perkEnt,
            OwnerPlayer = player,
            Item = armor,
            ImpactId = 420,
            IsProc = true,
            PerkId = 99,
            TemplateName = "Base_Impact_Equipment",
        });
        var proc = Abilities.CauseOf(player, procImpact, 420, 0);
        Assert.Equal(HitCauseKind.Proc, proc.Kind);
        Assert.Equal(armor, proc.Item);
        Assert.Equal(0u, proc.SkillId);
        Assert.Equal("Warden Breastplate", proc.DisplayName);

        // Gem effect spawned directly by gemImpact.
        HitCauseTracker.RecordSyntheticSnapshot(new HitCauseTracker.SourceSnap
        {
            Entity = gemBurst,
            Spawner = gemImpact,
            OwnerPlayer = player,
            Item = gem,
            ImpactId = 421,
            IsGem = true,
            TemplateName = "Generic_Empty",
        });
        var gemCause = Abilities.CauseOf(player, gemBurst, 421, 0);
        Assert.Equal(HitCauseKind.Gem, gemCause.Kind);
        Assert.Equal(gem, gemCause.Item);
        Assert.Equal("Gem of Thunder", gemCause.DisplayName);
    }

    // The Poisoned status used by the shelter lab. Its later six-point hits name the buff as source.
    private const uint Poisoned = 0xc1c49a48;

    private static unsafe void ApplyStatus(ImpactRef caster, EntityId target, byte result = 1, byte error = 0)
    {
        var ev = new AbilitiesNative.Event
        {
            Kind = AbilitiesNative.EvNative, NativeHash = AbilitiesNative.Fnv("ApplyBuff"), Argc = 5,
            Step = 20, Self = caster.Self.Value, Root = caster.Root.Value, ImpactId = caster.ImpactId,
            ProgramId = caster.ProgramId, Result = result, Error = error,
        };
        ev.Args[0] = 0xFFFF0000;
        ev.ArgSizes[0] = 16;
        Abilities.BuffRefOf(Poisoned).TryWriteBytes(new Span<byte>(ev.Value, 16));
        ev.Args[1] = 0xFFFF0001;
        ev.ArgValues[1] = target.Value;
        AbilitiesDispatch.Deliver(&ev, 1);
    }

    private static (HitCause Hurt, HitCause Damaged) Hit(ImpactRef source, EntityId target, ulong step)
    {
        var e = new CombatNative.Event
        {
            Kind = CombatNative.Hurt, Source = source.Self.Value, Attacker = source.Root.Value,
            Target = target.Value, Part = target.Value, ImpactId = source.ImpactId, ProgramId = source.ProgramId,
            Step = step, Amount = 6, HealthBefore = 100, HealthAfter = 94, HealthMax = 100,
        };
        var hurt = Abilities.CauseOf(new EntityHurtEvent(e, default));
        e.Kind = CombatNative.Damaged;
        return (hurt, Abilities.CauseOf(new EntityDamagedEvent(e, default)));
    }

    [Theory]
    [InlineData("Base_Impact_Equipment", 1, 0)]
    [InlineData("Projectile_Fireball_III", 1, 0)]
    [InlineData("Projectile_Fireball_III", 0, 0)]
    [InlineData("Base_Impact_Equipment", 0, 24)]
    public void Applying_a_status_does_not_turn_the_hit_or_its_next_shot_into_a_tick(string template, byte result, byte error)
    {
        var player = new EntityId(5);
        var target = new EntityId(9001);
        var caster = new ImpactRef(600, 0xAAAA, new EntityId(2050), player);
        var item = new ItemId(10001);
        Abilities.EnableOwnerResolution();
        HitCauseTracker.TestItemDisplayNameResolver = _ => template;
        Spawn.EmitOwnerEventForTest(new EntitySpawnedByOwnerEvent(player, player, caster.Self, Guid.NewGuid(),
            template, item, caster.ImpactId, caster.ProgramId, 0, 1, 0, 20));
        Assert.Equal(HitCauseKind.Direct, Hit(caster, target, 20).Hurt.Kind);
        ApplyStatus(caster, target, result, error);
        var (pending, landed) = Hit(caster, target, 20);
        Assert.Equal(HitCauseKind.Direct, pending.Kind);
        Assert.Equal(HitCauseKind.Direct, landed.Kind);
        Assert.Equal(item, landed.Item);
        Assert.Equal(HitCauseKind.Direct, Abilities.CauseOf(player, EntityId.None, caster.ImpactId).Kind);
        Assert.Equal(HitCauseKind.Direct, Abilities.CauseOf(player, caster.Self, 0).Kind);
        HitCauseTracker.RecordImpactStarted(602, 0xBBBB, new EntityId(2060), caster.Self, player);
        Assert.Equal(HitCauseKind.Direct, Abilities.CauseOf(player, new EntityId(2060), 602).Kind);
    }

    [Fact]
    public void Only_the_resolved_buff_entity_and_its_own_impact_are_periodic()
    {
        var player = new EntityId(5);
        var target = new EntityId(9001);
        var caster = new ImpactRef(600, 0xAAAA, new EntityId(2050), player);
        var poison = new ImpactRef(601, 0xBBBB, new EntityId(2051), player);
        var item = new ItemId(10001);
        var find = GemDamageTracker.ResolveBuffEntityHook;
        var impact = GemDamageTracker.ResolveImpactOfHook;
        try
        {
            HitCauseTracker.IsTickThread = static () => true;
            HitCauseTracker.TestItemDisplayNameResolver = _ => "Fireball III";
            Abilities.EnableOwnerResolution();
            GemDamageTracker.ResolveBuffEntityHook = (t, id) =>
                t == target && id == Poisoned ? poison.Self : EntityId.None;
            GemDamageTracker.ResolveImpactOfHook = e => e == poison.Self ? poison.ImpactId : 0;
            Spawn.EmitOwnerEventForTest(new EntitySpawnedByOwnerEvent(player, player, caster.Self, Guid.NewGuid(),
                "Projectile_Fireball_III", item, caster.ImpactId, caster.ProgramId, 0, 1, 0, 20));
            ApplyStatus(caster, target, result: 0);
            Assert.Equal(HitCauseKind.Direct, Hit(poison, target, 21).Damaged.Kind);
            ApplyStatus(caster, target);
            var (hurt, tick) = Hit(poison, target, 22);
            Assert.Equal(HitCauseKind.DoT, hurt.Kind);
            Assert.Equal(HitCauseKind.DoT, tick.Kind);
            Assert.Equal(player, tick.OwnerPlayer);
            Assert.Equal(item, tick.Item);
            Assert.Equal(poison.ProgramId, tick.ProgramId);
            Assert.Equal(poison.Self, tick.OriginEntity);
            Assert.Equal(HitCauseKind.Direct, Hit(caster, target, 22).Damaged.Kind);
            HitCauseTracker.RecordImpactStarted(poison.ImpactId, poison.ProgramId, poison.Self, caster.Self, player);
            Assert.Equal(HitCauseKind.DoT, Hit(poison, target, 23).Hurt.Kind);
            Assert.Equal(HitCauseKind.DoT, Abilities.CauseOf(player, EntityId.None, poison.ImpactId).Kind);
        }
        finally
        {
            GemDamageTracker.ResolveBuffEntityHook = find;
            GemDamageTracker.ResolveImpactOfHook = impact;
        }
    }

    [Fact]
    public void A_reused_impact_id_cannot_carry_a_buff_over_to_an_unrelated_hit()
    {
        var player = new EntityId(5);
        var caster = new ImpactRef(600, 0xAAAA, new EntityId(2050), player);
        var buff = new EntityId(2051);
        const uint buffImpact = 601;
        Abilities.EnableOwnerResolution();
        HitCauseTracker.RecordBuffSource(caster, buff, buffImpact);
        HitCauseTracker.RecordImpactStarted(buffImpact, 0xBBBB, buff, caster.Self, player);
        Assert.Equal(HitCauseKind.DoT, Abilities.CauseOf(player, buff, buffImpact).Kind);
        // Hurt can arrive before the replacement's ImpactStarted. Source or program contradict the old snapshot.
        Assert.Equal(HitCauseKind.Direct, Abilities.CauseOf(player, caster.Self, buffImpact, 0xBBBB).Kind);
        Assert.Equal(HitCauseKind.Direct, Abilities.CauseOf(player, EntityId.None, buffImpact, 0xAAAA).Kind);
        Assert.Equal(HitCauseKind.Direct, Abilities.CauseOf(player, buff, 602, 0xAAAA).Kind);
        Assert.Equal(HitCauseKind.DoT, Abilities.CauseOf(player, EntityId.None, buffImpact, 0xBBBB).Kind);
        // An unstarted instance has no impact id to match. Its entity id alone cannot label a later spawn.
        var recycled = new EntityId(2052);
        HitCauseTracker.RecordBuffSource(caster, recycled, 0);
        Assert.Equal(HitCauseKind.DoT, Abilities.CauseOf(player, recycled, 0).Kind);
        HitCauseTracker.RecordImpactStarted(602, 0xAAAA, recycled, player, player);
        Assert.Equal(HitCauseKind.Direct, Abilities.CauseOf(player, recycled, 602).Kind);
    }

    [Fact]
    public void The_buffs_own_impact_can_start_before_its_slot_is_visible()
    {
        var player = new EntityId(5);
        var buff = new EntityId(2051);
        var component = GemDamageTracker.HasBuffComponentHook;
        try
        {
            HitCauseTracker.IsTickThread = static () => true;
            GemDamageTracker.HasBuffComponentHook = self => self == buff;
            Abilities.EnableOwnerResolution();
            HitCauseTracker.RecordImpactStarted(601, 0xBBBB, buff, EntityId.None, player);
            HitCauseTracker.IsTickThread = static () => false;
            GemDamageTracker.HasBuffComponentHook = _ => throw new InvalidOperationException("off-thread ECS read");
            Assert.Equal(HitCauseKind.DoT, Abilities.CauseOf(player, buff, 601).Kind);
            Assert.Equal(HitCauseKind.Direct, Abilities.CauseOf(player, EntityId.None, 600).Kind);
        }
        finally
        {
            GemDamageTracker.HasBuffComponentHook = component;
        }
    }

    private static unsafe HitCause CalcCause(EntityId attacker, EntityId source, uint impactId, uint programId, EntityId target)
    {
        var h = new DamageNative.Hit
        {
            Size = (uint)sizeof(DamageNative.Hit),
            Attacker = attacker.Value,
            Target = target.Value,
            ImpactId = impactId,
            ProgramId = programId,
            Source = source.Value,
        };
        var calc = new DamageCalculation(&h);
        return Abilities.CauseOf(in calc);
    }

    [Fact]
    public void DamageCalculation_and_player_source_ticks_keep_direct_vs_periodic_distinct()
    {
        var player = new EntityId(5);
        var enemyA = new EntityId(9001);
        var enemyB = new EntityId(9002);
        var fireball = new ItemId(10003);
        var explosion = new ImpactRef(600, 0x7a120ee8u, new EntityId(2050), player);
        var burnA = new ImpactRef(601, 0x72c71373u, new EntityId(2051), player);
        var burnB = new ImpactRef(602, 0x72c71373u, new EntityId(2052), player);
        var find = GemDamageTracker.ResolveBuffEntityHook;
        var impact = GemDamageTracker.ResolveImpactOfHook;
        try
        {
            HitCauseTracker.IsTickThread = static () => true;
            HitCauseTracker.TestItemDisplayNameResolver = id => id == fireball ? "Fireball III" : null;
            Abilities.EnableOwnerResolution();
            Spawn.EmitOwnerEventForTest(new EntitySpawnedByOwnerEvent(player, player, explosion.Self, Guid.NewGuid(),
                "Explosion_Player_Spell_Fireball_3", fireball, explosion.ImpactId, explosion.ProgramId, 0, 1, 0, 20));

            // Slot is visible before impact_initialize assigns the buff's impact id.
            GemDamageTracker.ResolveBuffEntityHook = (t, id) =>
                id == Poisoned ? (t == enemyA ? burnA.Self : t == enemyB ? burnB.Self : EntityId.None) : EntityId.None;
            GemDamageTracker.ResolveImpactOfHook = _ => 0;
            ApplyStatus(explosion, enemyA);

            // First DoT tick inside DamageCalculation before buff ImpactStarted arrives must use hit.Source.
            var firstCalcTick = CalcCause(player, burnA.Self, burnA.ImpactId, burnA.ProgramId, enemyA);
            Assert.Equal(HitCauseKind.DoT, firstCalcTick.Kind);
            Assert.Equal(fireball, firstCalcTick.Item);

            // Now bind buffA with its own impact id and program; a direct hit reusing that impact id via DamageCalculation
            // must be rejected by hit.Source even before the buff's program id was known.
            HitCauseTracker.RecordBuffSource(explosion, burnB.Self, burnB.ImpactId);
            var reusedInCalc = CalcCause(player, explosion.Self, burnB.ImpactId, explosion.ProgramId, enemyB);
            Assert.Equal(HitCauseKind.Direct, reusedInCalc.Kind);

            // A buff tick whose HitCandidate.Source is the caster player still resolves as DoT when both
            // impact id and program id match the buff, while a player swing reusing that impact id without
            // the buff's program stays Direct.
            HitCauseTracker.RecordImpactStarted(burnB.ImpactId, burnB.ProgramId, burnB.Self, explosion.Self, player);
            var playerSourceTick = Abilities.CauseOf(player, player, burnB.ImpactId, burnB.ProgramId);
            Assert.Equal(HitCauseKind.DoT, playerSourceTick.Kind);
            Assert.Equal(burnB.Self, playerSourceTick.OriginEntity);
            Assert.Equal(HitCauseKind.Direct, Abilities.CauseOf(player, player, burnB.ImpactId, 0).Kind);
            Assert.Equal(HitCauseKind.Direct, Abilities.CauseOf(player, player, burnB.ImpactId, explosion.ProgramId).Kind);
        }
        finally
        {
            GemDamageTracker.ResolveBuffEntityHook = find;
            GemDamageTracker.ResolveImpactOfHook = impact;
        }
    }

    [Fact]
    public void Recycled_non_buff_entity_and_cross_caster_refresh_do_not_corrupt_buff_attribution()
    {
        var player1 = new EntityId(1);
        var player2 = new EntityId(2);
        var fireball = new ItemId(10001);
        var sword = new ItemId(10002);
        var gem = new ItemId(10009);
        var recycled = new EntityId(2051);
        var caster1 = new ImpactRef(600, 0xAAAA, new EntityId(2050), player1);
        var caster2 = new ImpactRef(610, 0xCCCC, new EntityId(2060), player2);
        Abilities.EnableOwnerResolution();

        // Entity 2051 was previously a gem/mod entity before despawning and being recycled for an unstarted buff.
        HitCauseTracker.RecordSyntheticSnapshot(new HitCauseTracker.SourceSnap
        {
            Entity = recycled,
            Spawner = player2,
            OwnerPlayer = player2,
            Item = gem,
            SkillId = 42,
            ImpactId = 500,
            ProgramId = 0x9999,
            IsGem = true,
            IsMod = true,
            TemplateName = "Player_Ally_Totem_Projectile_Fire",
        });
        HitCauseTracker.RecordSyntheticSnapshot(new HitCauseTracker.SourceSnap
        {
            Entity = caster1.Self,
            Spawner = player1,
            OwnerPlayer = player1,
            Item = fireball,
            ImpactId = caster1.ImpactId,
            ProgramId = caster1.ProgramId,
        });
        HitCauseTracker.RecordBuffSource(caster1, recycled, 0);
        var freshTick = Abilities.CauseOf(player1, recycled, 601, 0xBBBB);
        Assert.Equal(HitCauseKind.DoT, freshTick.Kind);
        Assert.Equal(player1, freshTick.OwnerPlayer);
        Assert.Equal(fireball, freshTick.Item);

        // Cross-caster ResetTime refresh on an already-running buff keeps the running buff's owner/item/origin.
        var runningBuff = new EntityId(2070);
        HitCauseTracker.RecordSyntheticSnapshot(new HitCauseTracker.SourceSnap
        {
            Entity = caster2.Self,
            Spawner = player2,
            OwnerPlayer = player2,
            Item = sword,
            ImpactId = caster2.ImpactId,
            ProgramId = caster2.ProgramId,
            IsGem = true,
            IsMod = true,
        });
        HitCauseTracker.RecordBuffSource(caster1, runningBuff, 701);
        HitCauseTracker.RecordImpactStarted(701, 0x72c71373u, runningBuff, caster1.Self, player1);
        HitCauseTracker.RecordBuffSource(caster2, runningBuff, 701);
        var afterRefresh = Abilities.CauseOf(player1, runningBuff, 701, 0x72c71373u);
        Assert.Equal(HitCauseKind.DoT, afterRefresh.Kind);
        Assert.Equal(player1, afterRefresh.OwnerPlayer);
        Assert.Equal(fireball, afterRefresh.Item);

        // Another player reusing impactId 701 with no source cannot inherit player1's buff.
        var otherPlayerHit = Abilities.CauseOf(player2, EntityId.None, 701, 0);
        Assert.Equal(HitCauseKind.Direct, otherPlayerHit.Kind);
        Assert.Equal(player2, otherPlayerHit.OwnerPlayer);
    }

    [Fact]
    public void Recycled_dead_projectile_parent_as_buff_cannot_turn_direct_fireball_explosion_into_dot()
    {
        var player = new EntityId(5);
        var target = new EntityId(9001);
        var fireball = new ItemId(10003);
        var projectile = new EntityId(2049);
        var explosion = new ImpactRef(600, 0x7a120ee8u, new EntityId(2050), player);
        Abilities.EnableOwnerResolution();

        Spawn.EmitOwnerEventForTest(new EntitySpawnedByOwnerEvent(player, player, projectile, Guid.NewGuid(),
            "Projectile_Player_Staff_Fireball_3", fireball, 599, 0x1d4402efu, 0, 1, 0, 19));
        Spawn.EmitOwnerEventForTest(new EntitySpawnedByOwnerEvent(player, projectile, explosion.Self, Guid.NewGuid(),
            "Explosion_Player_Spell_Fireball_3", fireball, explosion.ImpactId, explosion.ProgramId, 0, 2, 0, 20));

        // Projectile despawned and its entity id (2049) was recycled for the Burning buff spawned by explosion (2050).
        HitCauseTracker.RecordBuffSource(explosion, projectile, 601);

        var (directHurt, directDamaged) = Hit(explosion, target, 20);
        Assert.Equal(HitCauseKind.Direct, directHurt.Kind);
        Assert.Equal(HitCauseKind.Direct, directDamaged.Kind);
        Assert.Equal(fireball, directDamaged.Item);

        var dotTick = Abilities.CauseOf(player, projectile, 601, 0x72c71373u);
        Assert.Equal(HitCauseKind.DoT, dotTick.Kind);
        Assert.Equal(fireball, dotTick.Item);

        // A real buff created BEFORE spawning a child hazard still propagates DoT to that child.
        var realBuff = new EntityId(2080);
        var childHazard = new EntityId(2081);
        HitCauseTracker.RecordBuffSource(explosion, realBuff, 620);
        Spawn.EmitOwnerEventForTest(new EntitySpawnedByOwnerEvent(player, realBuff, childHazard, Guid.NewGuid(),
            "Generic_Empty", ItemId.None, 621, 0xDDDD, 0, 2, 0, 21));
        Assert.Equal(HitCauseKind.DoT, Abilities.CauseOf(player, childHazard, 621, 0xDDDD).Kind);
    }

    private sealed class TickBackend : IKilnBackend
    {
        public string Version => "0.0.0";
        public bool IsTickThread => true;
        public bool HasFeature(string name) => false;
        public void Log(ulong owner, LogLevel level, string text) { }
        public nint Service(string name, uint minVersion) => 0;
    }

    [Fact]
    public void Late_slot_perk_applier_live_buff_and_world_stop_behave_cleanly()
    {
        var player = new EntityId(5);
        var enemy = new EntityId(9001);
        var dagger = new ItemId(10010);
        var perkEnt = new EntityId(2090);
        var buffEnt = new EntityId(2091);
        var perkImpact = new ImpactRef(630, 0x4abf7534u, perkEnt, player);
        var savedBackend = Backend.Current;
        var find = GemDamageTracker.ResolveBuffEntityHook;
        var impact = GemDamageTracker.ResolveImpactOfHook;
        var comp = GemDamageTracker.HasBuffComponentHook;
        try
        {
            Backend.Current = new TickBackend();
            HitCauseTracker.IsTickThread = static () => true;
            Abilities.EnableOwnerResolution();
            // Perk entity known only through equipment snapshot (not ByEntity/ByImpact).
            HitCauseTracker.RecordEquipmentForTest(player, dagger, new EntityId(2089), perkEntity: perkEnt, perkId: 77);

            // ApplyBuff arrives while slot is still empty -> queued, resolved when buff starts.
            var slotReady = false;
            GemDamageTracker.ResolveBuffEntityHook = (t, id) => slotReady && t == enemy && id == Poisoned ? buffEnt : EntityId.None;
            GemDamageTracker.ResolveImpactOfHook = e => slotReady && e == buffEnt ? 631u : 0u;
            GemDamageTracker.HasBuffComponentHook = e => e == new EntityId(2095) || e == buffEnt;

            ApplyStatus(perkImpact, enemy);
            slotReady = true;
            HitCauseTracker.RecordImpactStarted(631, 0x0f6f5e4au, buffEnt, EntityId.None, player);

            var tick = Abilities.CauseOf(player, buffEnt, 631, 0x0f6f5e4au);
            Assert.Equal(HitCauseKind.DoT, tick.Kind);
            Assert.Equal(player, tick.OwnerPlayer);
            Assert.Equal(dagger, tick.Item);

            // Late SpawnEvent for the buff entity (non-Buff_ template, impactId 0) must not wipe IsDoT or impactId.
            Spawn.EmitOwnerEventForTest(new EntitySpawnedByOwnerEvent(player, perkEnt, buffEnt, Guid.NewGuid(),
                "Status_Poison_Runtime", ItemId.None, 0, 0, 0, 2, 0, 25));
            Assert.Equal(HitCauseKind.DoT, Abilities.CauseOf(player, buffEnt, 631, 0x0f6f5e4au).Kind);

            // Uncached live buff entity on tick thread (e.g. active before EnableOwnerResolution or non-applyBuff caller).
            Assert.Equal(HitCauseKind.DoT, Abilities.CauseOf(player, new EntityId(2095), 0, 0).Kind);

            // World stop clears per-world snapshots even before Lifecycle.ServerSession increments.
            Events.Post(new ServerStoppingEvent(30, "world-stopping"));
            Assert.Equal(HitCauseKind.Direct, Abilities.CauseOf(player, EntityId.None, 631, 0x0f6f5e4au).Kind);
        }
        finally
        {
            Backend.Current = savedBackend;
            GemDamageTracker.ResolveBuffEntityHook = find;
            GemDamageTracker.ResolveImpactOfHook = impact;
            GemDamageTracker.HasBuffComponentHook = comp;
        }
    }

    [Fact]
    public void Multi_target_fireball_direct_hits_repeated_dot_ticks_mod_applier_and_stale_src_recovery()
    {
        var player = new EntityId(5);
        var enemyA = new EntityId(9001);
        var enemyB = new EntityId(9002);
        var fireball = new ItemId(10003);
        var sword = new ItemId(10004);
        var explosion = new ImpactRef(600, 0x7a120ee8u, new EntityId(2050), player);
        var burnA = new ImpactRef(601, 0x72c71373u, new EntityId(2051), player);
        var burnB = new ImpactRef(602, 0x72c71373u, new EntityId(2052), player);
        var modCaster = new ImpactRef(610, 0xEEEEu, new EntityId(2060), player);
        var modBuff = new EntityId(2061);
        var find = GemDamageTracker.ResolveBuffEntityHook;
        var impact = GemDamageTracker.ResolveImpactOfHook;
        try
        {
            HitCauseTracker.IsTickThread = static () => true;
            HitCauseTracker.TestItemDisplayNameResolver = id => id == fireball ? "Fireball III" : id == sword ? "Iron Sword" : null;
            Abilities.EnableOwnerResolution();
            Spawn.EmitOwnerEventForTest(new EntitySpawnedByOwnerEvent(player, player, explosion.Self, Guid.NewGuid(),
                "Explosion_Player_Spell_Fireball_3", fireball, explosion.ImpactId, explosion.ProgramId, 0, 1, 0, 20));

            // Enemy A slot is visible right away; Enemy B slot arrives one tick later via OnTick flush.
            var enemyBReady = false;
            GemDamageTracker.ResolveBuffEntityHook = (t, id) =>
                id != Poisoned ? EntityId.None :
                t == enemyA ? burnA.Self :
                t == enemyB && enemyBReady ? burnB.Self : EntityId.None;
            GemDamageTracker.ResolveImpactOfHook = e =>
                e == burnA.Self ? burnA.ImpactId :
                e == burnB.Self && enemyBReady ? burnB.ImpactId :
                e == modBuff ? 611u : 0u;

            ApplyStatus(explosion, enemyA);
            ApplyStatus(explosion, enemyB);
            enemyBReady = true;
            HitCauseTracker.OnTick(21);

            // Both direct AoE impacts stay Direct; repeated periodic ticks on both targets resolve as DoT with Fireball III.
            Assert.Equal(HitCauseKind.Direct, Hit(explosion, enemyA, 20).Damaged.Kind);
            Assert.Equal(HitCauseKind.Direct, Hit(explosion, enemyB, 20).Damaged.Kind);
            for (ulong tickStep = 22; tickStep <= 24; tickStep++)
            {
                var a = Hit(burnA, enemyA, tickStep).Damaged;
                var b = Hit(burnB, enemyB, tickStep).Damaged;
                Assert.Equal(HitCauseKind.DoT, a.Kind);
                Assert.Equal(fireball, a.Item);
                Assert.Equal(burnA.Self, a.OriginEntity);
                Assert.Equal(HitCauseKind.DoT, b.Kind);
                Assert.Equal(fireball, b.Item);
                Assert.Equal(burnB.Self, b.OriginEntity);
            }

            // A mod-spawned applier keeps Mod origin on the applied buff even when not yet in ByEntity.
            Spawn.SetOwnerTestSeams(
                e => e == modCaster.Self ? player : EntityId.None,
                null,
                (EntityId e, out SpawnOwnerRecord rec) =>
                {
                    if (e == burnA.Self)
                    {
                        // Simulate burnA's entity id recycled to a new direct melee swing in native kiln.spawn.
                        rec = new SpawnOwnerRecord(burnA.Self, player, player, 1, 0, sword, 650, 0xAAAA, 0, 1,
                            Guid.Empty, "Base_Impact_Equipment", 30);
                        return true;
                    }
                    rec = default;
                    return false;
                },
                e => e == modCaster.Self);
            HitCauseTracker.RecordBuffSource(modCaster, modBuff, 611);
            Assert.Equal(HitCauseKind.Mod, Abilities.CauseOf(player, modBuff, 611, 0xFFFF).Kind);

            // Stale buff on src (burnA with impactId 601) does not block Spawn.TryGetOwnerInfo recovery for impact 650,
            // and leaves burnA's ByImpact[601] intact for delayed ticks.
            var recoveredDirect = Abilities.CauseOf(player, burnA.Self, 650, 0xAAAA);
            Assert.Equal(HitCauseKind.Direct, recoveredDirect.Kind);
            Assert.Equal(sword, recoveredDirect.Item);
            Assert.Equal(HitCauseKind.DoT, Abilities.CauseOf(player, burnA.Self, burnA.ImpactId, burnA.ProgramId).Kind);
        }
        finally
        {
            GemDamageTracker.ResolveBuffEntityHook = find;
            GemDamageTracker.ResolveImpactOfHook = impact;
        }
    }

    [Fact]
    public void World_change_rearms_native_observe_and_joined_client_returns_none_and_unknown()
    {
        var player = new EntityId(1);
        var enemy = new EntityId(9001);
        var buff = new EntityId(2051);
        var caster = new ImpactRef(600, 0xAAAA, new EntityId(2050), player);
        var savedPhase = Lifecycle.Phase;
        var calls = 0;
        var observedHashes = new List<uint>();
        var result = AbilitiesNative.Unavailable;
        try
        {
            HitCauseTracker.IsTickThread = static () => true;
            HitCauseTracker.TestNativeObserve = h =>
            {
                calls++;
                observedHashes.Add(h);
                return result;
            };

            // Early boot returns Unavailable: must NOT latch and must retry on tick once natives are ready.
            Abilities.EnableOwnerResolution();
            Assert.Equal(1, calls);
            HitCauseTracker.OnTick(1);
            Assert.Equal(2, calls);

            result = AbilitiesNative.Ok;
            HitCauseTracker.OnTick(2);
            Assert.Equal(3, calls);
            HitCauseTracker.OnTick(3);
            Assert.Equal(3, calls);
            Assert.All(observedHashes, h => Assert.Equal(BuffImmunities.ApplyBuffHash, h));

            // Record a buff in World 1, transition to Idle without ServerStoppingEvent: cache clears and observe re-arms.
            HitCauseTracker.RecordBuffSource(caster, buff, 601);
            Assert.Equal(HitCauseKind.DoT, Abilities.CauseOf(player, buff, 601).Kind);

            Lifecycle.Phase = ServerPhase.Idle;
            Assert.Equal(HitCauseKind.Direct, Abilities.CauseOf(player, EntityId.None, 601).Kind);
            Assert.Equal(4, calls);

            // Boot World 2 (Lifecycle.ServerSession increments): cache clears and observe re-arms again.
            Lifecycle.Phase = ServerPhase.Running;
            HitCauseTracker.RecordBuffSource(caster, buff, 603);
            Assert.Equal(HitCauseKind.DoT, Abilities.CauseOf(player, buff, 603).Kind);
            Lifecycle.Phase = ServerPhase.Booting;
            Assert.Equal(HitCauseKind.Direct, Abilities.CauseOf(player, EntityId.None, 603).Kind);
            Assert.Equal(5, calls);

            // Joined client returns EntityId.None / HitCauseKind.Unknown while still throwing on null events.
            HitCauseTracker.RecordBuffSource(caster, buff, 602);
            HitCauseTracker.IsJoinedClient = static () => true;
            Assert.Equal(EntityId.None, Abilities.OwnerPlayerOf(player));
            Assert.Equal(EntityId.None, Abilities.OwnerPlayerOf(buff));
            Assert.Equal(HitCauseKind.Unknown, Abilities.CauseOf(player, buff, 602).Kind);
            var calc = CalcCause(player, buff, 602, 0xBBBB, enemy);
            Assert.Equal(HitCauseKind.Unknown, calc.Kind);
            var (hurt, damaged) = Hit(new ImpactRef(602, 0xBBBB, buff, player), enemy, 40);
            Assert.Equal(HitCauseKind.Unknown, hurt.Kind);
            Assert.Equal(HitCauseKind.Unknown, damaged.Kind);
            Assert.Throws<ArgumentNullException>(() => Abilities.CauseOf((EntityDamagedEvent)null!));
            Assert.Throws<ArgumentNullException>(() => Abilities.CauseOf((EntityHurtEvent)null!));
        }
        finally
        {
            Lifecycle.Phase = savedPhase;
        }
    }

    [Fact]
    public void Buff_dot_inherits_owner_and_parent_item()
    {
        var player = new EntityId(5);
        var fireItem = new ItemId(10001);
        var totem = new EntityId(2050);
        HitCauseTracker.TestItemDisplayNameResolver = id => id == fireItem ? "Fire Totem Spell" : null;
        Abilities.EnableOwnerResolution();

        HitCauseTracker.RecordSyntheticSnapshot(new HitCauseTracker.SourceSnap
        {
            Entity = totem,
            Spawner = player,
            OwnerPlayer = player,
            Item = fireItem,
            TemplateName = "Player_Ally_Totem_Projectile_Fire",
            IsSummon = true,
        });
        HitCauseTracker.RecordBuffSource(new ImpactRef(600, 0xAAAA, totem, player), new EntityId(2051), 601);

        // DoT ticks later after impact entity despawned, resolved by impactId 601.
        var dot = Abilities.CauseOf(totem, EntityId.None, 601, 0xDEADBEEF);
        Assert.Equal(player, dot.OwnerPlayer);
        Assert.Equal(HitCauseKind.DoT, dot.Kind);
        Assert.Equal(fireItem, dot.Item);
        Assert.Equal(0u, dot.SkillId);
        Assert.Equal("Fire Totem Spell", dot.DisplayName);
    }

    // 33.25 (runtime-3325): an observed native's Impact.Root is read at the call, so the ImpactBuffEvent of a program that ends
    // its entity in that step (an area's explosion applying a burn) names its caster where the next Pre's read gave None. In
    // the applier's attribution the root is the last resort: it fills an owner nothing else gave and never replaces one.
    [Fact]
    public void A_one_shot_appliers_root_fills_a_missing_owner_and_never_replaces_one()
    {
        var caster = new EntityId(1);
        var other = new EntityId(2);
        Abilities.EnableOwnerResolution();

        // The area's entity has no snapshot and no spawn record. With the root the next Pre read (None), its burn had no owner;
        // with the root read at the call, the burn names the caster.
        HitCauseTracker.RecordBuffSource(new ImpactRef(620, 0xA1EAu, new EntityId(2080), EntityId.None), new EntityId(2081), 621);
        Assert.True(Abilities.CauseOf(EntityId.None, new EntityId(2081), 621).OwnerPlayer.IsNone);
        var burn = new EntityId(2083);
        HitCauseTracker.RecordBuffSource(new ImpactRef(622, 0xA1EAu, new EntityId(2082), caster), burn, 623);
        var tick = Abilities.CauseOf(EntityId.None, burn, 623);
        Assert.Equal(HitCauseKind.DoT, tick.Kind);
        Assert.Equal(caster, tick.OwnerPlayer);

        // An owner the applier's own snapshot gives stays, whatever its root says.
        var owned = new EntityId(2084);
        HitCauseTracker.RecordSyntheticSnapshot(new HitCauseTracker.SourceSnap
        {
            Entity = owned,
            Spawner = caster,
            OwnerPlayer = caster,
            ImpactId = 624,
            ProgramId = 0xA1EAu,
        });
        HitCauseTracker.RecordBuffSource(new ImpactRef(624, 0xA1EAu, owned, other), new EntityId(2085), 625);
        Assert.Equal(caster, Abilities.CauseOf(EntityId.None, new EntityId(2085), 625).OwnerPlayer);

        // Another player's one-shot refreshing the running burn: the burn keeps its caster.
        HitCauseTracker.RecordImpactStarted(623, 0x72c71373u, burn, new EntityId(2082), caster);
        HitCauseTracker.RecordBuffSource(new ImpactRef(626, 0xA1EAu, new EntityId(2086), other), burn, 623);
        var refreshed = Abilities.CauseOf(EntityId.None, burn, 623, 0x72c71373u);
        Assert.Equal(HitCauseKind.DoT, refreshed.Kind);
        Assert.Equal(caster, refreshed.OwnerPlayer);
    }

    [Fact]
    public void Mod_origin_and_unknown_fallbacks_never_return_null_display_name()
    {
        var player = new EntityId(1);
        var modEntity = new EntityId(4300);
        Spawn.SetOwnerTestSeams(
            e => e == modEntity ? player : EntityId.None,
            null,
            null,
            e => e == modEntity);
        Abilities.EnableOwnerResolution();

        var modCause = Abilities.CauseOf(player, modEntity, 0, 0);
        Assert.Equal(HitCauseKind.Mod, modCause.Kind);
        Assert.Equal("Mod", modCause.DisplayName);

        var unkCause = Abilities.CauseOf(EntityId.None, new EntityId(77777), 0, 0);
        Assert.Equal(HitCauseKind.Unknown, unkCause.Kind);
        Assert.Equal("Unknown", unkCause.DisplayName);
    }

    [Fact]
    public void Cache_is_inactive_until_used_bounded_and_resets_cleanly()
    {
        Assert.False(HitCauseTracker.IsActive);
        Abilities.EnableOwnerResolution();
        Assert.True(HitCauseTracker.IsActive);

        for (uint i = 1; i <= HitCauseTracker.MaxSnapshots + 250; i++)
        {
            HitCauseTracker.RecordSyntheticSnapshot(new HitCauseTracker.SourceSnap
            {
                Entity = new EntityId(10000 + i),
                Spawner = new EntityId(1),
                OwnerPlayer = new EntityId(1),
                Item = new ItemId(500 + (i % 10)),
            });
        }
        // Eviction drops the oldest entry (10001) while keeping recent ones.
        Assert.Equal(EntityId.None, HitCauseTracker.TryGetCachedOwner(new EntityId(10001)));
        Assert.Equal(new EntityId(1), HitCauseTracker.TryGetCachedOwner(new EntityId(10000 + HitCauseTracker.MaxSnapshots + 250)));

        HitCauseTracker.ResetForTest(deactivate: true);
        Assert.False(HitCauseTracker.IsActive);
        Assert.Equal(EntityId.None, HitCauseTracker.TryGetCachedOwner(new EntityId(10000 + HitCauseTracker.MaxSnapshots + 250)));
    }

    [Fact]
    public void Same_step_impact_before_pre_drain_inherits_parent_totem_from_native_owner_info()
    {
        var fireItem = new ItemId(10001);
        var player1 = new EntityId(1);
        var fireTotem = new EntityId(2060);
        var shot = new EntityId(2061);
        HitCauseTracker.TestItemDisplayNameResolver = id => id == fireItem ? "Fire Totem Spell" : null;
        Spawn.SetOwnerTestSeams(
            e => e == fireTotem ? player1 : EntityId.None,
            e => e == fireTotem ? player1 : EntityId.None,
            (EntityId e, out SpawnOwnerRecord rec) =>
            {
                if (e == fireTotem)
                {
                    rec = new SpawnOwnerRecord(fireTotem, player1, player1, 2, 0, fireItem, 51, 0x1eddccf9, 0, 1,
                        Guid.Empty, "Player_Ally_Totem_Projectile_Fire", 11);
                    return true;
                }
                rec = default;
                return false;
            });

        Abilities.EnableOwnerResolution();
        // Simulate same-step StartImpact before Pre has drained EntitySpawnedByOwnerEvent for fireTotem.
        // In Combat.OnDamageCalculated, hit.Attacker is root owner player1 (not fireTotem) and Source is EntityId.None.
        HitCauseTracker.RecordImpactStarted(9001, SharedTotemProgramId, shot, fireTotem, player1);

        var cause = Abilities.CauseOf(player1, EntityId.None, 9001, SharedTotemProgramId);
        Assert.Equal(player1, cause.OwnerPlayer);
        Assert.Equal(HitCauseKind.Summon, cause.Kind);
        Assert.Equal(fireItem, cause.Item);
        Assert.Equal("Player_Ally_Totem_Projectile_Fire", cause.TemplateName);
        Assert.Equal("Fire Totem Spell", cause.DisplayName);
    }

    [Fact]
    public void SourceSnap_is_immutable_and_concurrent_readers_do_not_race_with_buff_updates()
    {
        var nonInitFields = typeof(HitCauseTracker.SourceSnap)
            .GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .Where(f => !f.IsInitOnly)
            .ToArray();
        Assert.Empty(nonInitFields);

        var player = new EntityId(5);
        var fireItem = new ItemId(10001);
        var totem = new EntityId(2070);
        HitCauseTracker.TestItemDisplayNameResolver = id => id == fireItem ? "Fire Totem Spell" : null;
        Abilities.EnableOwnerResolution();

        HitCauseTracker.RecordSyntheticSnapshot(new HitCauseTracker.SourceSnap
        {
            Entity = totem,
            Spawner = player,
            OwnerPlayer = player,
            Item = fireItem,
            TemplateName = "Player_Ally_Totem_Projectile_Fire",
            IsSummon = true,
        });
        var applier = new ImpactRef(600, SharedTotemProgramId, totem, player);
        HitCauseTracker.RecordBuffSource(applier, new EntityId(9001), 601);

        using var cts = new CancellationTokenSource();
        Exception? readerError = null;
        var readers = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
        {
            try
            {
                while (!cts.IsCancellationRequested)
                {
                    var c = Abilities.CauseOf(totem, EntityId.None, 601, SharedTotemProgramId);
                    if (c.DisplayName is null) throw new InvalidOperationException("DisplayName was null");
                    var o = Abilities.OwnerPlayerOf(totem);
                    if (o.IsNone) throw new InvalidOperationException("Owner lost under concurrent reads");
                }
            }
            catch (Exception ex)
            {
                Interlocked.CompareExchange(ref readerError, ex, null);
            }
        })).ToArray();

        for (var i = 0; i < 200; i++)
        {
            HitCauseTracker.RecordBuffSource(applier, new EntityId(9001), 601);
            HitCauseTracker.RecordEquipmentForTest(player, fireItem, new EntityId(4300 + (uint)(i % 16)));
        }
        cts.Cancel();
        Task.WaitAll(readers);
        Assert.Null(readerError);
    }

    [Fact]
    public void Off_tick_resolution_skips_tick_only_items_service_calls()
    {
        var tickReads = 0;
        HitCauseTracker.IsTickThread = () =>
        {
            Interlocked.Increment(ref tickReads);
            return false;
        };
        var player = new EntityId(1);
        var item = new ItemId(0x2b0cf1d5u);
        var ent = new EntityId(4400);
        Abilities.EnableOwnerResolution();
        HitCauseTracker.RecordSyntheticSnapshot(new HitCauseTracker.SourceSnap
        {
            Entity = ent,
            Spawner = player,
            OwnerPlayer = player,
            Item = item,
            ImpactId = 441,
            TemplateName = "Base_Impact_Equipment",
        });
        var before = Volatile.Read(ref tickReads);
        var cause = Abilities.CauseOf(player, ent, 441, 0);
        Assert.False(string.IsNullOrWhiteSpace(cause.DisplayName));
        Assert.True(Volatile.Read(ref tickReads) > before, "off-tick check must gate Items.Get path");
    }

    [Fact]
    public void EndToEnd_thrown_totem_EntityDamagedEvent_populates_OwnerPlayer_ImpactId_ProgramId_DamageByType_and_CauseOf_distinguishes_fire_vs_ice()
    {
        var fireItem = new ItemId(10001);
        var iceItem = new ItemId(10002);
        var player1 = new EntityId(1);
        var player2 = new EntityId(2);
        var fireProj = new EntityId(2001);
        var fireTotem = new EntityId(2002);
        var fireShot = new EntityId(2003);
        var iceProj = new EntityId(2011);
        var iceTotem = new EntityId(2012);
        var iceShot = new EntityId(2013);
        var enemy = new EntityId(9001);

        var prevResolver = Combat.OwnerPlayerResolver;
        Combat.OwnerPlayerResolver = null;
        try
        {
            HitCauseTracker.TestItemDisplayNameResolver = id => id == fireItem ? "Fire Totem Spell" : id == iceItem ? "Ice Totem Spell" : null;
            Abilities.EnableOwnerResolution();
            Assert.NotNull(Combat.OwnerPlayerResolver);

            Spawn.EmitOwnerEventForTest(new EntitySpawnedByOwnerEvent(
                player1, player1, fireProj, Guid.NewGuid(), "Projectile_Thrown_Totem_Fire", fireItem, 0, 0, 0, 1, Spawn.OwnerFlagBrokenHierarchy, 10));
            Spawn.EmitOwnerEventForTest(new EntitySpawnedByOwnerEvent(
                player1, fireProj, fireTotem, Guid.NewGuid(), "Player_Ally_Totem_Projectile_Fire", fireItem, 51, 0x1eddccf9, 0, 2, Spawn.OwnerFlagBrokenHierarchy, 11));
            Spawn.EmitOwnerEventForTest(new EntitySpawnedByOwnerEvent(
                player1, fireTotem, fireShot, Guid.NewGuid(), "Generic_Empty", fireItem, 77, SharedTotemProgramId, 0, 2, 0, 12));

            Spawn.EmitOwnerEventForTest(new EntitySpawnedByOwnerEvent(
                player2, player2, iceProj, Guid.NewGuid(), "Projectile_Thrown_Totem_Ice", iceItem, 0, 0, 0, 1, Spawn.OwnerFlagBrokenHierarchy, 10));
            Spawn.EmitOwnerEventForTest(new EntitySpawnedByOwnerEvent(
                player2, iceProj, iceTotem, Guid.NewGuid(), "Player_Ally_Totem_Projectile_Ice", iceItem, 52, 0x22222222, 0, 2, Spawn.OwnerFlagBrokenHierarchy, 11));
            Spawn.EmitOwnerEventForTest(new EntitySpawnedByOwnerEvent(
                player2, iceTotem, iceShot, Guid.NewGuid(), "Generic_Empty", iceItem, 88, SharedTotemProgramId, 0, 2, 0, 12));

            var fireWeights = new float[DamageTypes.Count];
            fireWeights[(int)DamageType.Fire] = 40f;
            var iceWeights = new float[DamageTypes.Count];
            iceWeights[(int)DamageType.Ice] = 30f;

            CombatNative.Event rawFire;
            CombatNative.Event rawIce;
            unsafe
            {
                rawFire = new CombatNative.Event
                {
                    Size = (uint)sizeof(CombatNative.Event),
                    Kind = CombatNative.Damaged,
                    Id = 7001,
                    Target = enemy.Value,
                    Part = enemy.Value,
                    Attacker = fireTotem.Value,
                    Source = fireShot.Value,
                    Amount = 40,
                    HealthBefore = 100,
                    HealthAfter = 60,
                    HealthMax = 100,
                    ImpactId = 77,
                    ProgramId = SharedTotemProgramId,
                    Step = 12,
                };
                rawIce = new CombatNative.Event
                {
                    Size = (uint)sizeof(CombatNative.Event),
                    Kind = CombatNative.Damaged,
                    Id = 7002,
                    Target = enemy.Value,
                    Part = enemy.Value,
                    Attacker = iceTotem.Value,
                    Source = iceShot.Value,
                    Amount = 30,
                    HealthBefore = 60,
                    HealthAfter = 30,
                    HealthMax = 100,
                    ImpactId = 88,
                    ProgramId = SharedTotemProgramId,
                    Step = 12,
                };
            }

            var fireDamaged = new EntityDamagedEvent(rawFire, new DamageVector(fireWeights));
            var iceDamaged = new EntityDamagedEvent(rawIce, new DamageVector(iceWeights));

            Assert.Equal(player1, fireDamaged.OwnerPlayer);
            Assert.Equal(77u, fireDamaged.ImpactId);
            Assert.Equal(SharedTotemProgramId, fireDamaged.ProgramId);
            Assert.Equal(40, fireDamaged.DamageByType[DamageType.Fire]);
            Assert.Equal(0, fireDamaged.DamageByType[DamageType.Ice]);

            Assert.Equal(player2, iceDamaged.OwnerPlayer);
            Assert.Equal(88u, iceDamaged.ImpactId);
            Assert.Equal(SharedTotemProgramId, iceDamaged.ProgramId);
            Assert.Equal(30, iceDamaged.DamageByType[DamageType.Ice]);
            Assert.Equal(0, iceDamaged.DamageByType[DamageType.Fire]);

            var fireCause = Abilities.CauseOf(fireDamaged);
            var iceCause = Abilities.CauseOf(iceDamaged);

            Assert.Equal(player1, fireCause.OwnerPlayer);
            Assert.Equal(HitCauseKind.Summon, fireCause.Kind);
            Assert.Equal(fireItem, fireCause.Item);
            Assert.Equal("Fire Totem Spell", fireCause.DisplayName);
            Assert.Equal("Player_Ally_Totem_Projectile_Fire", fireCause.TemplateName);

            Assert.Equal(player2, iceCause.OwnerPlayer);
            Assert.Equal(HitCauseKind.Summon, iceCause.Kind);
            Assert.Equal(iceItem, iceCause.Item);
            Assert.Equal("Ice Totem Spell", iceCause.DisplayName);
            Assert.Equal("Player_Ally_Totem_Projectile_Ice", iceCause.TemplateName);
        }
        finally
        {
            Combat.OwnerPlayerResolver = prevResolver;
        }
    }

    [Fact]
    public void AutoWired_Combat_OwnerPlayerResolver_resolves_Spawn_owner_even_while_HitCauseTracker_is_inactive()
    {
        var player1 = new EntityId(1);
        var totem = new EntityId(2555);
        var enemy = new EntityId(9002);
        var prevResolver = Combat.OwnerPlayerResolver;
        Combat.OwnerPlayerResolver = null;
        try
        {
            Assert.False(HitCauseTracker.IsActive);
            Spawn.SetOwnerTestSeams(e => e == totem ? player1 : EntityId.None, null, null);
            HitCauseTracker.HookCombatOwnerResolver();
            Assert.NotNull(Combat.OwnerPlayerResolver);
            Assert.False(HitCauseTracker.IsActive);

            CombatNative.Event raw;
            unsafe
            {
                raw = new CombatNative.Event
                {
                    Size = (uint)sizeof(CombatNative.Event),
                    Kind = CombatNative.Damaged,
                    Target = enemy.Value,
                    Attacker = totem.Value,
                    Source = totem.Value,
                    Amount = 15,
                    HealthBefore = 100,
                    HealthAfter = 85,
                    HealthMax = 100,
                    ImpactId = 515,
                    ProgramId = SharedTotemProgramId,
                };
            }
            var damaged = new EntityDamagedEvent(raw);
            Assert.Equal(player1, damaged.OwnerPlayer);
            Assert.False(HitCauseTracker.IsActive);
        }
        finally
        {
            Combat.OwnerPlayerResolver = prevResolver;
        }
    }

    [Fact]
    public void AutoWired_Combat_OwnerPlayerResolver_resolves_Spawn_Source_and_Attacker_fallback_while_inactive()
    {
        var player1 = new EntityId(1);
        var player2 = new EntityId(2);
        var totem1 = new EntityId(2555);
        var shot1 = new EntityId(2556);
        var totem2 = new EntityId(2557);
        var shot2 = new EntityId(2558);
        var enemy = new EntityId(9002);
        var prevResolver = Combat.OwnerPlayerResolver;
        Combat.OwnerPlayerResolver = null;
        try
        {
            Assert.False(HitCauseTracker.IsActive);
            Spawn.SetOwnerTestSeams(e =>
                e == shot1 ? player1 :
                e == totem2 ? player2 : EntityId.None,
                null, null);
            HitCauseTracker.HookCombatOwnerResolver();
            Assert.NotNull(Combat.OwnerPlayerResolver);
            Assert.False(HitCauseTracker.IsActive);

            CombatNative.Event rawSourceHit;
            CombatNative.Event rawAttackerFallbackHit;
            CombatNative.Event rawEnemyHit;
            unsafe
            {
                rawSourceHit = new CombatNative.Event
                {
                    Size = (uint)sizeof(CombatNative.Event),
                    Kind = CombatNative.Damaged,
                    Target = enemy.Value,
                    Attacker = totem1.Value,
                    Source = shot1.Value,
                    Amount = 15,
                    HealthBefore = 100,
                    HealthAfter = 85,
                    HealthMax = 100,
                    ImpactId = 515,
                    ProgramId = SharedTotemProgramId,
                };
                rawAttackerFallbackHit = rawSourceHit with
                {
                    Attacker = totem2.Value,
                    Source = shot2.Value,
                };
                rawEnemyHit = rawSourceHit with
                {
                    Attacker = enemy.Value,
                    Source = shot2.Value,
                };
            }

            Assert.Equal(player1, new EntityDamagedEvent(rawSourceHit).OwnerPlayer);
            Assert.Equal(player2, new EntityDamagedEvent(rawAttackerFallbackHit).OwnerPlayer);
            Assert.Equal(EntityId.None, new EntityDamagedEvent(rawEnemyHit).OwnerPlayer);
            Assert.False(HitCauseTracker.IsActive);
        }
        finally
        {
            Combat.OwnerPlayerResolver = prevResolver;
        }
    }

    private sealed class InteropGemWorld(EntityId player) : IGemWorld
    {
        public readonly List<GemImpactRow> Rows = [];
        public readonly Dictionary<uint, GemItemRead> Entities = [];
        public readonly List<ItemInfo> Catalog = [];
        public IReadOnlyList<ItemInfo> Items() => Catalog;
        public long CatalogKey() => 1;
        public GemData? Data(ItemInfo item) => null;
        public IReadOnlySet<uint> ModItems() => new HashSet<uint>();
        public IReadOnlyList<GemImpactRow>? Impacts(EntityId holder) => holder == player ? Rows : null;
        public IReadOnlyList<GemItemRead?> ReadEntities(IReadOnlyList<uint> pides) =>
            pides.Select<uint, GemItemRead?>(p => Entities.TryGetValue(p, out var r) ? r : null).ToList();
        public GemItemRead? Read(ItemInstanceRef item) =>
            Entities.TryGetValue(item.Entity.Id.Value, out var r) && r.Item == item ? r : null;
        public IReadOnlyList<GemItemRead>? ReadHolder(EntityId holder) => null;
        public IReadOnlyList<EntityId> Players() => [player];
        public EntityId ParentImpact(EntityId impact) => EntityId.None;
    }

    [Fact]
    public void GemDamageTracker_interoperability_attributes_swapped_weapon_dot_and_mod_handler_as_gem_cause()
    {
        var savedWorld = GemReads.World;
        var prevResolver = Combat.OwnerPlayerResolver;
        GemDamageTracker.ResetForTests();
        GemReads.Forget();
        try
        {
            using var kiln = new KilnHarness();
            var ada = kiln.Players.Join("Ada", 76561198000010200);
            var wolf = kiln.Entities.Create(new WorldPosition(4, 0, 0));
            kiln.Combat.SetHealth(wolf, 200, 200);
            kiln.Step();

            var fireGem = new ItemId(0x75000011u);
            var sparkGem = new ItemId(0x75000012u);
            var sword = new ItemId(0x75000099u);
            var gemImpact = kiln.Entities.Create();
            var carrier = kiln.Entities.Create();
            var gemEntity = kiln.Entities.Create();
            var buffEntity = kiln.Entities.Create();
            const uint gemApplyImpactId = 0x10008801u;
            const uint buffTickImpactId = 0x10008802u;

            var world = new InteropGemWorld(ada.Entity);
            world.Catalog.Add(new ItemInfo(fireGem, "T1_Gem_GemOfFire", "Gem of Fire", 1, ItemCategory.WeaponGem, ItemRarity.Common, false, 1, 105, 0, 0, Guid.NewGuid()));
            var carrierRef = new ItemInstanceRef(new EntityRef(carrier, 1), sword);
            world.Rows.Add(new GemImpactRow((int)GemImpactSlot.Held, carrier.Value, sword, gemImpact, gemEntity));
            world.Entities[carrier.Value] = new GemItemRead(carrierRef, fireGem, 5, 0);
            GemReads.World = world;

            Abilities.EnableOwnerResolution();
            GemDamageTracker.EnsureActivated();
            GemDamageTracker.ResolveBuffEntityHook = (target, _) => target == wolf ? buffEntity : EntityId.None;
            GemDamageTracker.ResolveImpactOfHook = e => e == buffEntity ? buffTickImpactId : e == gemImpact ? gemApplyImpactId : 0;

            // 1) Swapped-weapon gem DoT: gem applies burning debuff, weapon is swapped out, DoT ticks later.
            var gemRef = new ImpactRef(gemApplyImpactId, 0xAAAA, gemImpact, ada.Entity);
            var buffGuid = Guid.NewGuid();
            var argHandles = new uint[5];
            var values = new uint[5];
            var offsets = new byte[5];
            var sizes = new byte[5];
            Array.Fill(offsets, (byte)0xFF);
            argHandles[0] = 0xFFFF0000u;
            offsets[0] = 0;
            sizes[0] = 16;
            argHandles[1] = 0xFFFF0001u;
            values[1] = wolf.Value;
            offsets[1] = 16;
            sizes[1] = 4;
            byte[] payload = [.. buffGuid.ToByteArray(), .. BitConverter.GetBytes(wolf.Value)];
            var buffSnap = new NativeSnapshot
            {
                Hash = 0x91f30b26u,
                Impact = gemRef,
                Step = kiln.CurrentStep,
                Args = argHandles,
                Values = values,
                Offsets = offsets,
                Sizes = sizes,
                Payload = payload,
            };
            kiln.Run(() =>
            {
                GemDamageTracker.OnImpactStarted(gemRef, kiln.CurrentStep);
                GemDamageTracker.OnImpactNative(new ImpactBuffEvent(buffSnap), kiln.CurrentStep);
                GemDamageTracker.OnImpactEnded(gemRef, kiln.CurrentStep);
            });

            // Weapon is unequipped/swapped away before the DoT ticks.
            world.Rows.Clear();
            world.Entities.Clear();
            kiln.Step();

            CombatNative.Event dotRaw;
            unsafe
            {
                dotRaw = new CombatNative.Event
                {
                    Size = (uint)sizeof(CombatNative.Event),
                    Kind = CombatNative.Damaged,
                    Id = 8001,
                    Target = wolf.Value,
                    Part = wolf.Value,
                    Attacker = ada.Entity.Value,
                    Source = buffEntity.Value,
                    Amount = 18,
                    HealthBefore = 200,
                    HealthAfter = 182,
                    HealthMax = 200,
                    ImpactId = buffTickImpactId,
                    ProgramId = 0xBBBB,
                    Step = kiln.CurrentStep,
                };
            }
            var dotDamaged = new EntityDamagedEvent(dotRaw);
            var dotCause = Abilities.CauseOf(dotDamaged);
            Assert.Equal(ada.Entity, dotCause.OwnerPlayer);
            Assert.Equal(HitCauseKind.Gem, dotCause.Kind);
            Assert.Equal(fireGem, dotCause.Item);
            Assert.Equal("Gem of Fire", dotCause.DisplayName);

            // 2) ModHandler trigger gem via Gems.WithAttribution -> synchronous EntityHurtEvent + Combat.Damage EntityDamagedEvent.
            var sparkDef = new GemDefinition
            {
                Id = "test:spark",
                BaseOn = "T1_Gem_GemOfFire",
                DisplayName = "Spark Gem",
            };
            var ctx = new GemTriggerContext
            {
                Definition = sparkDef,
                Trigger = GemTriggerKind.Hit,
                Player = ada.Entity,
                Slot = GemImpactSlot.Held,
                Carrier = carrierRef,
                Gem = sparkGem,
                Level = 7,
                Impact = gemImpact,
            };

            var damagedEvents = new List<EntityDamagedEvent>();
            using var subDmg = Events.On<EntityDamagedEvent>(damagedEvents.Add);

            kiln.Run(() =>
            {
                Gems.WithAttribution(ctx, () =>
                {
                    var hurt = new EntityHurtEvent(wolf, ada.Entity, EntityId.None, 25, 182, 200, isPlayer: false);
                    var hurtCause = Abilities.CauseOf(hurt);
                    Assert.Equal(ada.Entity, hurtCause.OwnerPlayer);
                    Assert.Equal(HitCauseKind.Gem, hurtCause.Kind);
                    Assert.Equal(sparkGem, hurtCause.Item);
                    Assert.Equal("Spark Gem", hurtCause.DisplayName);

                    _ = Combat.Damage(wolf, 25, ada.Entity);
                });
            });

            kiln.Step();
            var modDamaged = Assert.Single(damagedEvents, d => d.Amount == 25);
            var modCause = Abilities.CauseOf(modDamaged);
            Assert.Equal(ada.Entity, modCause.OwnerPlayer);
            Assert.Equal(HitCauseKind.Gem, modCause.Kind);
            Assert.Equal(sparkGem, modCause.Item);
            Assert.Equal("Spark Gem", modCause.DisplayName);
        }
        finally
        {
            GemDamageTracker.ResetForTests();
            GemReads.Forget();
            GemReads.World = savedWorld;
            Combat.OwnerPlayerResolver = prevResolver;
        }
    }
}
