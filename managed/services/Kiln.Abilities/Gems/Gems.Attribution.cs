// SPDX-License-Identifier: MIT
namespace Kiln;

public static partial class Gems
{
    /// <summary>Resolves which player and gem caused a pre-mitigation hit (<see cref="EntityHurtEvent"/>), or null when not
    /// gem-attributed. Thread-safe.</summary>
    [AnyThread]
    public static GemAttribution? Attribute(EntityHurtEvent hit)
    {
        ArgumentNullException.ThrowIfNull(hit);
        GemDamageTracker.EnsureActivated();
        if (GemDamageTracker.TryScopeForHurt(hit) is { } scope) return scope;
        return GemDamageTracker.AttributeHit(hit.Attacker, hit.Source, hit.ImpactId, hit.Target, hit.Step);
    }

    /// <summary>Resolves which player and gem caused a post-mitigation hit (<see cref="EntityDamagedEvent"/>), or null when not
    /// gem-attributed. Works across weapon swaps, DoTs, summons, C# trigger gems, and subscribed joined clients.</summary>
    [AnyThread]
    public static GemAttribution? Attribute(EntityDamagedEvent hit)
    {
        ArgumentNullException.ThrowIfNull(hit);
        return GemDamageTracker.AttributeHit(hit.Attacker, hit.Source, hit.ImpactId, hit.Target, hit.Step);
    }

    /// <summary>Resolves which player and gem caused a <see cref="DamageCalculation"/> hit (safe inside
    /// <see cref="Combat.OnDamageCalculated"/> worker callbacks), or null when not gem-attributed.</summary>
    [AnyThread]
    public static GemAttribution? Attribute(in DamageCalculation hit) =>
        GemDamageTracker.AttributeHit(hit.Attacker, EntityId.None, hit.ImpactId, hit.Target, 0);

    /// <summary>Resolves gem attribution from hit identifiers (<paramref name="attacker"/>, <paramref name="source"/>,
    /// <paramref name="impactId"/>), or null when unknown. Thread-safe.</summary>
    [AnyThread]
    public static GemAttribution? AttributeHit(EntityId attacker, EntityId source, uint impactId) =>
        GemDamageTracker.AttributeHit(attacker, source, impactId, EntityId.None, 0);

    /// <summary>Resolves gem attribution for an impact entity, tracked buff entity, spawned hazard, or summoned creature,
    /// preserving provenance even after weapon swaps. Thread-safe.</summary>
    [AnyThread]
    public static GemAttribution? AttributeEntity(EntityId entity) =>
        GemDamageTracker.AttributeEntity(entity);

    /// <summary>Looks up gem attribution for a native or Kiln <paramref name="impactId"/> on a joined client (populated by
    /// the <c>kiln:gemdmg</c> relay while subscribed to <see cref="GemDamageEvent"/> or after
    /// <see cref="EnableClientDamageAttribution"/>). Thread-safe.</summary>
    [AnyThread]
    public static GemAttribution? AttributeClientImpact(uint impactId) =>
        GemDamageTracker.AttributeClientImpact(impactId);

    /// <summary>Opts a joined Kiln client into <c>kiln:gemdmg</c> attribution packets so <see cref="AttributeClientImpact"/>
    /// stays populated without requiring a <see cref="GemDamageEvent"/> subscription. Harmless no-op on servers.</summary>
    /// <seealso cref="ClientDamageAttributionEnabled"/>
    [AnyThread]
    public static void EnableClientDamageAttribution() =>
        GemDamageTracker.EnableLocalClientAttribution();

    /// <summary>True once <see cref="EnableClientDamageAttribution"/> ran in this process (any mod's call; it stays on). Only
    /// the switch: a <see cref="GemDamageEvent"/> subscription also asks for the packets while it lasts, without turning it
    /// on. On a server it says only that it was asked for. Any thread. Since 0.2.0-dev.33.23.</summary>
    [AnyThread]
    public static bool ClientDamageAttributionEnabled => GemDamageTracker.LocalClientAttributionSwitch;

    /// <summary>Runs <paramref name="action"/> with gem attribution for <paramref name="context"/> active so delayed or
    /// follow-up <see cref="Combat.Damage(EntityId, int, EntityId, DamageOptions)"/> / <see cref="Abilities.ApplyBuff"/> calls carry <see cref="GemDamageKind.ModHandler"/>
    /// provenance. Tick thread only.</summary>
    [TickThreadOnly]
    public static void WithAttribution(GemTriggerContext context, Action action) =>
        GemDamageTracker.WithAttributionScope(context, action);

    /// <summary>Opens an attribution scope for <paramref name="context"/> until the returned handle is disposed, preserving
    /// <see cref="GemDamageKind.ModHandler"/> provenance across <see cref="Combat.Damage(EntityId, int, EntityId, DamageOptions)"/> and <see cref="Abilities.ApplyBuff"/>
    /// calls (including across <see langword="await"/> continuations on the tick thread). Tick thread only.</summary>
    [TickThreadOnly]
    public static IDisposable BeginAttribution(GemTriggerContext context) =>
        GemDamageTracker.BeginAttributionScope(context);
}
