// SPDX-License-Identifier: MIT
// What a guard did (since 0.2.0-dev.33.42): a hit it took (HitBlockedEvent, a broken guard included) and a parry
// (AttackParriedEvent). kiln.combat reads both from the game's own HitEvent and ParryEvent after the step that made them;
// nothing is held and nothing can be changed here. docs/kiln/services/combat.md "Blocks and parries".
namespace Kiln;

/// <summary>A guard took a hit: somebody was blocking, and the hit cost them stamina instead of health. It comes after the
/// hit, at the next step; it holds nothing and changes nothing (<see cref="EntityHurtEvent"/> is the event to change a hit
/// in). Players and creatures that guard both raise it. A hit that also broke the guard is this same event with
/// <see cref="GuardBroken"/> true, never a second one. Server and host only: to show something to players, play it from the
/// server (<c>Vfx.PlayOn</c>, <c>Audio.Play</c>). Since 0.2.0-dev.33.42.</summary>
/// <remarks>
/// <para>A blocked hit raises no <see cref="EntityDamagedEvent"/>, because no health changed. That is as it was
/// before.</para>
/// <para>A hit that several parts of one body take is one event. Two attackers in the same step are two. A mod's own hit
/// raises it when it can be blocked and was (<see cref="DamageOptions.Blockable"/>).</para>
/// <para>Not posted where <see cref="CombatStatus.Blocks"/> is false (capability <c>combat.blocks</c>).</para>
/// </remarks>
/// <example><code>
/// Events.On&lt;HitBlockedEvent&gt;(e =&gt;
/// {
///     if (e.IsPlayer) Vfx.PlayAt(e.GuardBroken ? guardBreak : blockFlash, e.Position);
/// });
/// </code></example>
public sealed class HitBlockedEvent : KilnEvent, IEntityEvent
{
    private readonly uint _weaponCategory;

    /// <summary>For event filters (<see cref="EventFilter"/>): who blocked, the attacker or the source.</summary>
    public bool Involves(EntityId entity) => !entity.IsNone && (Blocker == entity || Attacker == entity || Source == entity);

    internal HitBlockedEvent(in CombatNative.Event e)
    {
        Blocker = new EntityId(e.Target);
        Attacker = new EntityId(e.Attacker);
        Source = new EntityId(e.Source);
        OwnerPlayer = Combat.ResolveOwnerPlayer(Attacker, Source, e.ImpactId);
        StaminaCost = Math.Max(0, e.Stamina);
        GuardBroken = e.Cause != 0;
        GuardMaterial = HitMaterial.FromId(e.MaterialB);
        SourceMaterial = HitMaterial.FromId(e.MaterialA);
        AttackCategory = e.AttackCategory;
        _weaponCategory = e.WeaponCategoryId;
        IsPlayer = e.IsPlayer != 0;
        ImpactId = e.ImpactId;
        Position = new WorldPosition(e.Position.X, e.Position.Y, e.Position.Z);
        Step = e.Step;
    }

    /// <summary>Who blocked: a player or a creature.</summary>
    public EntityId Blocker { get; }
    /// <summary>Who dealt the hit (the player for player hits, the creature for creature hits); None when the game names
    /// nobody (a trap, a spell without an owner).</summary>
    public EntityId Attacker { get; }
    /// <summary>What the hit came from directly: a weapon, a projectile, a spell or the attacker itself.</summary>
    public EntityId Source { get; }
    /// <summary>The player behind the hit: <see cref="Attacker"/> when it is a player, or the owner of a summoned creature
    /// Kiln knows; None otherwise.</summary>
    public EntityId OwnerPlayer { get; }
    /// <summary>The stamina the hit took from the blocker, as the game's record of the hit has it; 0 when it cost
    /// none.</summary>
    public int StaminaCost { get; }
    /// <summary>The hit also broke the guard: no stamina was left. The same event as the block, not a second one.</summary>
    public bool GuardBroken { get; }
    /// <summary>What the hit struck: the material of the shield or the weapon that blocked. The game picks the sound and the
    /// sparks of the block by it. Null when the hit names none.</summary>
    public HitMaterial? GuardMaterial { get; }
    /// <summary>What hit: the material of the attacker's weapon, claw or arrow. Null when the hit names none.</summary>
    public HitMaterial? SourceMaterial { get; }
    /// <summary>The kind of attack as the raw number the game uses (typed: <see cref="Attacks"/>).</summary>
    public byte AttackCategory { get; }
    /// <summary>The kinds of attack the hit belongs to: melee, ranged, magic and the others.
    /// <c>e.Attacks.HasFlag(AttackCategories.Melee)</c>.</summary>
    public AttackCategories Attacks => (AttackCategories)AttackCategory;
    /// <summary>The class of the weapon that hit (<c>"Great Sword"</c>); null when the hit names none (most creatures) or the
    /// game's classes are not known here (<see cref="ActionSpeed.WeaponCategories"/>).</summary>
    public WeaponCategory? WeaponCategory => ActionSpeedClasses.ByCategory(_weaponCategory) is { } c ? new WeaponCategory(c.Name) : null;
    /// <summary>True when a player blocked.</summary>
    public bool IsPlayer { get; }
    /// <summary>The engine's impact instance id (one swing or projectile); 0 when none.</summary>
    public uint ImpactId { get; }
    /// <summary>Where the hit met the guard (metres).</summary>
    public WorldPosition Position { get; }
    /// <summary>The sim step the block was reported for.</summary>
    public ulong Step { get; }
}

/// <summary>A player parried an attack: the attacker's swing was stopped. It comes after the parry, at the next step, and
/// changes nothing. The game sends no hit for a parried attack, so no <see cref="HitBlockedEvent"/> and no
/// <see cref="EntityHurtEvent"/> belongs to it. Server and host only: the game does not tell the other players' games. Since
/// 0.2.0-dev.33.42.</summary>
/// <remarks>Not posted where <see cref="CombatStatus.Parries"/> is false (capability <c>combat.parries</c>).</remarks>
public sealed class AttackParriedEvent : KilnEvent, IEntityEvent
{
    /// <summary>For event filters (<see cref="EventFilter"/>): who parried or whose attack it was.</summary>
    public bool Involves(EntityId entity) => !entity.IsNone && (Parrier == entity || Attacker == entity);

    internal AttackParriedEvent(in CombatNative.Event e)
    {
        Parrier = new EntityId(e.Target);
        Attacker = new EntityId(e.Attacker);
        StaminaDrain = Math.Max(0, e.Stamina);
        IsPlayer = e.IsPlayer != 0;
        Position = new WorldPosition(e.Position.X, e.Position.Y, e.Position.Z);
        Step = e.Step;
    }

    /// <summary>Who parried.</summary>
    public EntityId Parrier { get; }
    /// <summary>Whose attack was parried.</summary>
    public EntityId Attacker { get; }
    /// <summary>The stamina drain the game's event names. The event does not say who pays it, and Kiln has not seen it in a
    /// game: read the two entities' stamina (<see cref="Attributes"/>) when it matters.</summary>
    public int StaminaDrain { get; }
    /// <summary>True when a player parried.</summary>
    public bool IsPlayer { get; }
    /// <summary>Where the one who parried stands (metres). The game's event has no place of its own.</summary>
    public WorldPosition Position { get; }
    /// <summary>The sim step the parry was reported for.</summary>
    public ulong Step { get; }
}
