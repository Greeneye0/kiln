// SPDX-License-Identifier: MIT
namespace Kiln;

public static unsafe partial class Abilities
{
    /// <summary>Enables deterministic owner resolution for game-spawned allies, totems, skulls, buffs, and impacts,
    /// activating snapshot capture in <c>Kiln.Abilities</c> and connecting <c>Kiln.Combat</c>'s owner resolver when
    /// available. Server only (dedicated server or hosted client world). Since 0.2.0-dev.32.30.</summary>
    [ServerOnly]
    [AnyThread]
    public static void EnableOwnerResolution() => HitCauseTracker.EnsureActive();

    /// <summary>Resolves the transitive owning player of <paramref name="entity"/> through captured spawn chains
    /// (<see cref="Spawn.OwnerPlayerOf"/>), snapshotted transient impacts/buffs, and live ECS parent/root links.
    /// Returns <see cref="EntityId.None"/> when non-player, unknown, or on a joined client.
    /// Since 0.2.0-dev.32.30.</summary>
    [ServerOnly]
    [AnyThread]
    public static EntityId OwnerPlayerOf(EntityId entity)
    {
        if (HitCauseTracker.IsJoinedClient()) return EntityId.None;
        HitCauseTracker.EnsureActive();
        if (entity.IsNone) return EntityId.None;
        if (entity.IsPlayer) return entity;
        var sp = Spawn.OwnerPlayerOf(entity);
        return !sp.IsNone ? sp : HitCauseTracker.TryGetCachedOwner(entity);
    }

    /// <summary>Resolves the cause attribution (item id, skill id, kind, owner player, template, and non-null display name)
    /// for a damaged hit event. Since 0.2.0-dev.32.30.</summary>
    [ServerOnly]
    [AnyThread]
    public static HitCause CauseOf(EntityDamagedEvent hit)
    {
        ArgumentNullException.ThrowIfNull(hit);
        if (HitCauseTracker.IsJoinedClient()) return HitCause.UnknownFor(EntityId.None, EntityId.None, hit.ProgramId);
        HitCauseTracker.EnsureActive();
        return HitCauseTracker.Resolve(hit.Attacker, hit.Source, hit.ImpactId, hit.ProgramId, hit.Target, hit.Step);
    }

    /// <summary>Resolves the cause attribution for a pending hit event (<see cref="EntityHurtEvent"/>).
    /// Since 0.2.0-dev.32.30.</summary>
    [ServerOnly]
    [AnyThread]
    public static HitCause CauseOf(EntityHurtEvent hit)
    {
        ArgumentNullException.ThrowIfNull(hit);
        if (HitCauseTracker.IsJoinedClient()) return HitCause.UnknownFor(EntityId.None, EntityId.None, hit.ProgramId);
        HitCauseTracker.EnsureActive();
        return HitCauseTracker.Resolve(hit.Attacker, hit.Source, hit.ImpactId, hit.ProgramId, hit.Target, hit.Step, hit);
    }

    /// <summary>Resolves the cause attribution inside a synchronous damage calculation callback.
    /// Since 0.2.0-dev.32.30.</summary>
    [ServerOnly]
    [AnyThread]
    public static HitCause CauseOf(in DamageCalculation hit)
    {
        if (HitCauseTracker.IsJoinedClient()) return HitCause.UnknownFor(EntityId.None, EntityId.None, hit.ProgramId);
        HitCauseTracker.EnsureActive();
        return HitCauseTracker.Resolve(hit.Attacker, hit.Source, hit.ImpactId, hit.ProgramId, hit.Target, 0);
    }

    /// <summary>Resolves the cause attribution from raw hit identifiers (attacker entity, source/impact entity,
    /// impact instance id, and optional impact program id). Since 0.2.0-dev.32.30.</summary>
    [ServerOnly]
    [AnyThread]
    public static HitCause CauseOf(EntityId attacker, EntityId source, uint impactId, uint programId = 0)
    {
        if (HitCauseTracker.IsJoinedClient()) return HitCause.UnknownFor(EntityId.None, EntityId.None, programId);
        HitCauseTracker.EnsureActive();
        return HitCauseTracker.Resolve(attacker, source, impactId, programId);
    }
}
