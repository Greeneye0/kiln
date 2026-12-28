// SPDX-License-Identifier: MIT
// Combat events on Kiln's event bus (Forge: LivingAttackEvent/LivingHurtEvent/LivingDamageEvent, LivingHealEvent,
// LivingDeathEvent, PlayerEvent.PlayerRespawnEvent). All are posted on the tick thread, in Pre (before the sim step),
// and only built while someone subscribes. docs/kiln/services/combat.md has the timing details.
namespace Kiln;

/// <summary>Where a hit or a death came from.</summary>
public enum CombatOrigin
{
    /// <summary>The engine's own hits: weapons, spells, AI attacks, traps.</summary>
    Game = 0,
    /// <summary>A <see cref="Combat"/> call (Damage, Kill, Heal).</summary>
    Kiln = 1,
    /// <summary>No hit Kiln saw: fall damage, drowning, <see cref="Combat.SetHealth"/>, the game's own scripts.</summary>
    Other = 2,
}

/// <summary>The engine's HitEventFlags (what the hit was).</summary>
[Flags]
public enum HitFlags : uint
{
    /// <summary>No flags set.</summary>
    None = 0,
    /// <summary>The target blocked the hit.</summary>
    Blocked = 0x1,
    /// <summary>The target parried the hit.</summary>
    Parried = 0x2,
    /// <summary>The hit broke the target's block.</summary>
    BlockBroken = 0x4,
    /// <summary>A critical hit.</summary>
    Crit = 0x8,
    /// <summary>A visceral hit (the engine's Visceral flag).</summary>
    Visceral = 0x10,
    /// <summary>A hit from behind.</summary>
    Backstab = 0x20,
    /// <summary>The hit landed on a weak spot.</summary>
    Weakspot = 0x40,
    /// <summary>A skill shot, as the engine flags it.</summary>
    SkillShot = 0x80,
    /// <summary>The hit met a resistance of the target (the engine's Resistance flag).</summary>
    Resistance = 0x100,
    /// <summary>The target is immune to the hit.</summary>
    Immune = 0x200,
    /// <summary>The hit was ineffective (the engine's Ineffective flag).</summary>
    Ineffective = 0x400,
    /// <summary>The hit took the target from above 0 health to 0 or below.</summary>
    KillingBlow = 0x2000,
    /// <summary>The hit heals instead of damaging.</summary>
    Healing = 0x4000,
    /// <summary>The hit landed on terrain.</summary>
    Terrain = 0x8000,
    /// <summary>The hit landed on a building.</summary>
    Building = 0x10000,
    /// <summary>The hit interrupts the target's current action.</summary>
    ForceInterrupt = 0x800000,
}

/// <summary>The engine's hit reaction (impact::HitReactionType): how hard the target staggers.</summary>
public enum HitReaction : ushort
{
    /// <summary>No reaction: the target does not stagger.</summary>
    None = 0,
    /// <summary>A very light stagger.</summary>
    VeryLight = 1,
    /// <summary>A light stagger.</summary>
    Light = 2,
    /// <summary>A medium stagger.</summary>
    Medium = 3,
    /// <summary>A heavy stagger.</summary>
    Heavy = 4,
    /// <summary>The stagger of a boss hit.</summary>
    Boss = 5,
    /// <summary>A long stun.</summary>
    LongStun = 6,
    /// <summary>The stun of a trap.</summary>
    TrapStun = 7,
    /// <summary>The target is thrown into the air.</summary>
    ThrowIntoAir = 9,
}

/// <summary>The kinds of attack a hit belongs to: the game's AttackCategoryMask, a bit per kind (most hits carry one). Read
/// from the hit's own record, so the same on <see cref="PendingHitEvent.Attacks"/>, <see cref="EntityDamagedEvent.Attacks"/>
/// and a hit-dealt trigger's filter. Since 0.2.0-dev.32.37.</summary>
[Flags]
public enum AttackCategories : byte
{
    /// <summary>No kind: a <see cref="Combat.Damage(EntityId, int, EntityId, DamageOptions)"/> hit (without a damage kind), or a hit the game gave none.</summary>
    None = 0,
    /// <summary>A melee attack: swords, axes, hammers, daggers, fists, and creatures' bites and swipes.</summary>
    Melee = 0x1,
    /// <summary>A ranged attack: arrows and thrown weapons.</summary>
    Ranged = 0x2,
    /// <summary>A magic attack: staffs, wands and spells.</summary>
    Magic = 0x4,
    /// <summary>A tool's hit (an axe or pickaxe at work).</summary>
    Tool = 0x8,
    /// <summary>The game's Other kind. Kiln's building blocks mark the hits of their triggered effects with it (an
    /// <c>OnHit</c>, <c>OnKill</c> or <c>OnHitTaken</c> effect, a status's programs, an ability's delivery), so that a trigger
    /// on hits does not run on what a trigger did. A spell's or a Kiln weapon's own delivery hits are not marked (since
    /// 0.2.0-dev.32.37): they carry their kind, as the game's spell hits do.</summary>
    Other = 0x10,
    /// <summary>An area attack (an explosion, a spell's blast); most also carry the kind that made them.</summary>
    Area = 0x20,
    /// <summary>A skill shot, as the game's mask names it.</summary>
    SkillShot = 0x40,
}

/// <summary>Names of <see cref="AttackCategories"/> for players. Since 0.2.0-dev.32.37.</summary>
public static class AttackCategoryNames
{
    /// <summary>The kinds as players read them, in English, never null or empty: "Melee", "Magic, Area", "None".</summary>
    public static string DisplayName(this AttackCategories attacks)
    {
        if (attacks == AttackCategories.None) return "None";
        var parts = new List<string>();
        foreach (var (bit, name) in Names)
            if ((attacks & bit) != 0) parts.Add(name);
        var rest = (byte)attacks & ~0x7F;
        if (rest != 0) parts.Add($"0x{rest:x2}");
        return string.Join(", ", parts);
    }

    private static readonly (AttackCategories Bit, string Name)[] Names =
    [
        (AttackCategories.Melee, "Melee"), (AttackCategories.Ranged, "Ranged"), (AttackCategories.Magic, "Magic"), (AttackCategories.Tool, "Tool"),
        (AttackCategories.Other, "Other"), (AttackCategories.Area, "Area"), (AttackCategories.SkillShot, "Skill Shot"),
    ];
}

/// <summary>Common fields of a hit that is about to apply (<see cref="EntityHurtEvent"/>, <see cref="EntityHealEvent"/>).</summary>
public abstract class PendingHitEvent : CancelableEvent, IEntityEvent
{
    /// <summary>For event filters (<see cref="EventFilter"/>): the target, the part hit, the attacker or the source, the
    /// four entities kiln.combat's hold also tests (a hit an entity deals is about it too). Since 0.2.0-dev.27.</summary>
    public bool Involves(EntityId entity) => !entity.IsNone && (Target == entity || Part == entity || Attacker == entity || Source == entity);

    private int _amount;
    private uint _materialA, _materialB;
    // the two words of the hit's record as handlers leave them (OnEvents writes them back)
    internal uint MaterialA => _materialA;
    internal uint MaterialB => _materialB;

    // A creature floor reserves its share of the remaining health at Lowest. A later handler may give
    // points back by reducing or canceling this hit, but cannot spend the other pending hits' shares.
    internal int? FloorReservation { get; set; }

    internal PendingHitEvent(in CombatNative.Event e)
    {
        Target = new EntityId(e.Target);
        Part = new EntityId(e.Part);
        Attacker = new EntityId(e.Attacker);
        Source = new EntityId(e.Source);
        _amount = OriginalAmount = e.Amount;
        HealthBefore = e.HealthBefore;
        HealthMax = e.HealthMax;
        Flags = (HitFlags)e.HitFlags;
        DamageTypes = e.DamageTypes;
        Reaction = (HitReaction)e.Reaction;
        AttackCategory = e.AttackCategory;
        WeaponCategory = e.WeaponCategory;
        Origin = (CombatOrigin)e.Origin;
        IsPlayer = e.IsPlayer != 0;
        ImpactId = e.ImpactId;
        ProgramId = e.ProgramId;
        _materialA = e.MaterialA;
        _materialB = e.MaterialB;
        HitShapeName = CombatNative.ReadHitShapeName(in e);
        HitShapeDamageFactor = CombatNative.ReadHitShapeDamageFactor(in e);
        OwnerPlayer = Combat.ResolveOwnerPlayer(Attacker, Source, ImpactId);
        Position = new WorldPosition(e.Position.X, e.Position.Y, e.Position.Z);
        Step = e.Step;
    }

    // Kiln's own hit (Combat.Damage, Kill, Heal), posted inside the call: the entities kiln.combat's record of it names
    // (t_damage: target and root target the target, root source the attacker, source the given one or else the attacker)
    internal PendingHitEvent(EntityId target, EntityId attacker, EntityId source, int amount, int healthBefore, int healthMax, bool isPlayer)
    {
        Target = Part = target;
        Attacker = attacker;
        Source = source.IsNone ? attacker : source;
        _amount = OriginalAmount = amount;
        HealthBefore = healthBefore;
        HealthMax = healthMax;
        Origin = CombatOrigin.Kiln;
        IsPlayer = isPlayer;
        HitShapeDamageFactor = 1f;
        OwnerPlayer = Combat.ResolveOwnerPlayer(Attacker, Source, ImpactId);
    }

    /// <summary>The entity whose health changes (a creature, not its weakspot).</summary>
    public EntityId Target { get; }
    /// <summary>The entity the hit landed on (a weakspot or body part); equals <see cref="Target"/> otherwise.</summary>
    public EntityId Part { get; }
    /// <summary>The root attacker (the player for player hits, the creature for creature hits); None if unknown.</summary>
    public EntityId Attacker { get; }
    /// <summary>The direct source: weapon, projectile, spell or the attacker itself.</summary>
    public EntityId Source { get; }

    /// <summary>Health points the hit changes, as a positive number. Handlers may change it (0 = a hit without
    /// effect: the target still reacts). Negative values count as 0. Once a creature health floor has reserved
    /// damage for this hit, later handlers can lower it or cancel it but cannot increase it beyond that reservation.</summary>
    public int Amount
    {
        get => _amount;
        set => _amount = Math.Clamp(value, 0, FloorReservation ?? int.MaxValue);
    }

    /// <summary>The amount the engine (or the Combat call) produced, before any handler.</summary>
    public int OriginalAmount { get; }
    /// <summary>The target's health when the event was built (-1 unknown, e.g. a destructible prop without Health yet).</summary>
    public int HealthBefore { get; }
    /// <summary>The target's maximum health when the event was built (-1 when unknown).</summary>
    public int HealthMax { get; }
    /// <summary>The engine's hit flags: what kind of hit this is (blocked, critical, backstab and so on).</summary>
    public HitFlags Flags { get; }
    /// <summary>The engine's damage type mask (Cut, Pierce, Blunt, Fire, Ice, ...; bit order of DamageSetup).</summary>
    public ushort DamageTypes { get; }
    /// <summary>How hard the hit makes the target stagger, as the engine decided it. Hits that push or stagger also raise an
    /// <see cref="EntityKnockbackEvent"/>, where the reaction can be changed.</summary>
    public HitReaction Reaction { get; }
    /// <summary>The engine's attack category of the hit, as the raw number the game uses: its AttackCategoryMask (typed:
    /// <see cref="Attacks"/>).</summary>
    public byte AttackCategory { get; }
    /// <summary>The kinds of attack the hit belongs to (melee, ranged, magic, ...): <see cref="AttackCategory"/> typed.
    /// <c>e.Attacks.HasFlag(AttackCategories.Melee)</c>. Since 0.2.0-dev.32.37.</summary>
    public AttackCategories Attacks => (AttackCategories)AttackCategory;
    /// <summary>The engine's weapon category of the hit, as the raw number the game uses.</summary>
    public byte WeaponCategory { get; }
    /// <summary>Where the hit came from: the engine or a <see cref="Combat"/> call.</summary>
    public CombatOrigin Origin { get; }
    /// <summary>True when the target is a player.</summary>
    public bool IsPlayer { get; }
    /// <summary>The engine's impact instance id (one swing or projectile).</summary>
    public uint ImpactId { get; }
    /// <summary>Program hash for the engine damage calculation call when <c>kiln.combat.damage</c> is active; 0 for Kiln true damage or when unavailable.</summary>
    public uint ProgramId { get; }
    /// <summary>Player entity responsible for the hit (<see cref="Attacker"/> when it is a player, or a resolved summon owner); <see cref="EntityId.None"/> otherwise.</summary>
    public EntityId OwnerPlayer { get; }
    /// <summary>Hit point (metres).</summary>
    public WorldPosition Position { get; }
    /// <summary>Sim step in which the engine produced the hit.</summary>
    public ulong Step { get; }

    /// <summary>What was hit, as the game sees it: armour, flesh, leather, wood. The game picks the hit's sound and sparks
    /// by it (together with <see cref="SourceMaterial"/>), on every player's game. A creature's is its template's (or the
    /// hit part's); a player's is that of the chest armour they are seen in (leather without one), or of the shield or
    /// weapon that blocked. Null when not known (<see cref="Combat.Damage(EntityId, int, EntityId, DamageOptions)"/>
    /// hits and heals that are no hit carry none). Write it before the hit applies to change its sound and sparks: <c>e.TargetMaterial =
    /// HitMaterial.PlateArmour;</c>. It changes nothing about the damage. Since 0.2.0-dev.33.28.</summary>
    public HitMaterial? TargetMaterial
    {
        get => HitMaterial.FromId(_materialB);
        set => _materialB = value?.Id ?? 0;
    }

    /// <summary>What hit: the material of the weapon, claw or arrow, the other half of what the game picks the hit's sound
    /// and sparks by. Null when not known. Writable like <see cref="TargetMaterial"/>. Since 0.2.0-dev.33.28.</summary>
    public HitMaterial? SourceMaterial
    {
        get => HitMaterial.FromId(_materialA);
        set => _materialA = value?.Id ?? 0;
    }

    /// <summary>Name of the custom hit shape that received the hit, or <c>null</c> when the hit did not land on a named
    /// custom hit shape. Since mod API 0.2.80 (0.2.0-dev.33.37).</summary>
    public string? HitShapeName { get; }

    /// <summary>Damage factor configured on the custom hit shape that received the hit (already applied to
    /// <see cref="OriginalAmount"/> and <see cref="Amount"/>; handlers can still adjust <see cref="Amount"/> or cancel).
    /// Defaults to <c>1</c> when no custom hit shape was hit. Since mod API 0.2.80 (0.2.0-dev.33.37).</summary>
    public float HitShapeDamageFactor { get; }
}

/// <summary>An entity is about to take damage from a hit (Forge: LivingAttackEvent + LivingHurtEvent +
/// LivingDamageEvent in one). Cancel it and the hit never happens (no health change, no reaction, no HitEvent);
/// change <see cref="PendingHitEvent.Amount"/> to change the damage.</summary>
/// <remarks>
/// Game hits: while anything subscribes, Kiln holds every entity hit for one sim step (17 ms at 60 steps a
/// second) so the handlers run on the tick thread before it applies; with no subscriber hits are untouched.
/// <see cref="Combat.Damage(EntityId, int, EntityId, DamageOptions)"/> hits fire this synchronously inside the call (a hit with a damage kind,
/// <see cref="Combat.DamageOfKind(EntityId, int, DamageType, EntityId, DamageOptions)"/>, is a game hit, held like the others). Hits that bypass the hit pipeline are not
/// seen: fall damage has its own <see cref="EntityFallEvent"/>; drowning and other direct losses only
/// <see cref="EntityDeathEvent"/> / <see cref="Combat.SetInvulnerable"/>.
/// Damage is "true damage" here: armour and resistances were already applied by the engine.
/// Every landed tick of a zone spell raises it (since 0.2.0-dev.32.9; before, only the first tick did).
/// </remarks>
public sealed class EntityHurtEvent : PendingHitEvent
{
    private readonly DamageVector _damageParts;
    internal DamageVector DamageParts => _damageParts;

    internal EntityHurtEvent(in CombatNative.Event e) : this(e, DamageNative.Parts(e.Id)) { }

    internal EntityHurtEvent(in CombatNative.Event e, DamageVector damageParts) : base(e)
    {
        Lethal = e.Lethal != 0;
        _damageParts = damageParts;
    }

    internal EntityHurtEvent(EntityId target, EntityId attacker, EntityId source, int amount, int healthBefore, int healthMax, bool isPlayer)
        : base(target, attacker, source, amount, healthBefore, healthMax, isPlayer) =>
        Lethal = healthBefore > 0 && amount >= healthBefore;

    /// <summary>This blow was offered for this target a step or two ago and did not land: a handler canceled it, or the target is
    /// in god mode. The game counts a target as hit only when it applies the hit, so it offers such a blow again, step after step,
    /// while the blow lasts. False on the first offer, and for a
    /// <see cref="Combat.Damage(EntityId, int, EntityId, DamageOptions)"/> hit.
    /// <para>To end a blow instead, set <see cref="PendingHitEvent.Amount"/> to 0 and do not cancel: the game then applies a hit
    /// of 0 and counts the target as hit, so the blow is over. Its reaction and push-back still come;
    /// <see cref="EntityKnockbackEvent"/> can take them out.</para>
    /// <para>A repeat still applies unless you cancel it too: decide about cancelling every time, and do what should happen once
    /// for a blow (a sound, a cost, a count) only when this is false.</para>
    /// <para>One blow is one <see cref="PendingHitEvent.ImpactId"/> on one <see cref="PendingHitEvent.Target"/>. A zone
    /// spell, or one of the few creature attacks that strike again on a timer, is offered in every step while you cancel it, so
    /// its later strikes are marked too. A blow that comes again after a pause of more than two steps (damage over time) is a new
    /// one. Since 0.2.0-dev.33.31.</para></summary>
    public bool IsRepeat { get; internal init; }

    /// <summary>Read-only whole damage points per type, using the engine's post-armour proportions and
    /// largest-remainder rounding (<see cref="DamageAmounts"/>). The total equals <see cref="PendingHitEvent.Amount"/>
    /// after calculation handlers and this event's amount edits; canceled events read 0. Zone ticks included. Unknown
    /// proportions (Kiln true damage or an unavailable damage-calculation hook) are <see cref="DamageAmounts.Unattributed"/>,
    /// never guessed from a weapon. This is the pending hit's amount, not health actually lost after overkill or other
    /// later hit guards. Since 0.2.0-dev.32.9.</summary>
    public DamageAmounts DamageByType => DamageAmounts.Scale(_damageParts, Canceled ? 0 : Amount);

    /// <summary>The original amount would kill the target (cancel or lower it to keep the target alive).</summary>
    public bool Lethal { get; }
}

/// <summary>What healed an entity (<see cref="EntityHealEvent.Cause"/>).</summary>
public enum HealCause
{
    /// <summary>A healing hit through the hit pipeline (spells, healing projectiles). Held one step like hurt hits.</summary>
    Hit = 0,
    /// <summary><see cref="Combat.Heal"/>.</summary>
    Kiln = 1,
    /// <summary>The game's natural regeneration (health_recharge, also regen buffs that raise its rate). Held one step:
    /// cancel = the points are not added, Amount writable.</summary>
    Regeneration = 2,
    /// <summary>An effect that adds Health directly (the impact native changeAttributeValue: potions, food, skills).
    /// Reported in the Pre after it applied (the client saw it): cancel = Kiln takes it back, a lower or higher Amount
    /// is corrected; never below 1 health for an entity that was alive.</summary>
    Attribute = 3,
}

/// <summary>An entity is about to be healed (Forge: LivingHealEvent): healing hits (spells), natural regeneration,
/// effects that add health directly (potions, food), and <see cref="Combat.Heal"/>; see <see cref="Cause"/>.
/// Cancelable; <see cref="PendingHitEvent.Amount"/> is writable.</summary>
public sealed class EntityHealEvent : PendingHitEvent
{
    internal EntityHealEvent(in CombatNative.Event e) : base(e) => Cause = (HealCause)e.Cause;

    internal EntityHealEvent(EntityId target, int amount, int healthBefore, int healthMax, bool isPlayer)
        : base(target, EntityId.None, EntityId.None, amount, healthBefore, healthMax, isPlayer) => Cause = HealCause.Kiln;

    /// <summary>What heals the entity: a healing hit, <see cref="Combat.Heal"/>, natural regeneration or an effect that adds
    /// health directly.</summary>
    public HealCause Cause { get; }

    /// <summary>Projected health after the heal applies, capped at <see cref="PendingHitEvent.HealthMax"/> when positive
    /// (and never below <see cref="PendingHitEvent.HealthBefore"/> if already above max); returns
    /// <see cref="PendingHitEvent.HealthBefore"/> when <see cref="CancelableEvent.Canceled"/>, or -1 when health is unknown.
    /// Recomputed dynamically as handlers change <see cref="PendingHitEvent.Amount"/> or cancel.</summary>
    public int HealthAfter
    {
        get
        {
            if (HealthBefore < 0) return -1;
            if (Canceled) return HealthBefore;
            var sum = (long)HealthBefore + Math.Max(0, Amount);
            if (HealthMax > 0) return (int)Math.Max((long)HealthBefore, Math.Min((long)HealthMax, sum));
            return sum > int.MaxValue ? int.MaxValue : (int)sum;
        }
    }

    /// <summary>Actual health points gained after the maximum-health cap (0 when <see cref="CancelableEvent.Canceled"/>; equals
    /// <see cref="PendingHitEvent.Amount"/> when health is unknown). Recomputed dynamically.</summary>
    public int EffectiveAmount => HealthBefore >= 0 && HealthAfter >= 0
        ? Math.Max(0, HealthAfter - HealthBefore)
        : (Canceled ? 0 : Math.Max(0, Amount));

    /// <summary>Healing points lost above <see cref="PendingHitEvent.HealthMax"/> (0 when <see cref="CancelableEvent.Canceled"/>).
    /// Note that for <see cref="HealCause.Attribute"/> the engine clamps before Kiln reads the delta, so
    /// <see cref="Overheal"/> starts at 0 unless a handler increases <see cref="PendingHitEvent.Amount"/>. Recomputed
    /// dynamically.</summary>
    public int Overheal => Canceled ? 0 : Math.Max(0, Amount - EffectiveAmount);
}

/// <summary>A hit is about to push an entity back or make it stagger (Forge: LivingKnockBackEvent). Posted after the
/// hit's <see cref="EntityHurtEvent"/> (not at all when that was canceled), for the same held game hits, and inside
/// <see cref="Combat.Damage(EntityId, int, EntityId, DamageOptions)"/> for Kiln hits with a push-back or reaction. Cancel: no push-back and no hit reaction
/// (the damage still applies). <see cref="Strength"/>, <see cref="Direction"/> and <see cref="Reaction"/> are
/// writable.</summary>
/// <remarks>How far a strength pushes is up to the target's own logic (enemies turn it into an impulse, players into
/// a stagger); without a player near, creatures are not simulated and do not move.</remarks>
public sealed class EntityKnockbackEvent : CancelableEvent, IEntityEvent
{
    /// <summary>For event filters (<see cref="EventFilter"/>): the target, the part hit, the attacker or the source. Since 0.2.0-dev.27.</summary>
    public bool Involves(EntityId entity) => !entity.IsNone && (Target == entity || Part == entity || Attacker == entity || Source == entity);

    private int _strength;

    internal EntityKnockbackEvent(in CombatNative.Event e)
    {
        Target = new EntityId(e.Target);
        Part = new EntityId(e.Part);
        Attacker = new EntityId(e.Attacker);
        Source = new EntityId(e.Source);
        _strength = OriginalStrength = e.PushBack;
        Direction = OriginalDirection = new System.Numerics.Vector3((float)e.Direction.X, (float)e.Direction.Y, (float)e.Direction.Z);
        Reaction = OriginalReaction = (HitReaction)e.Reaction;
        Flags = (HitFlags)e.HitFlags;
        Origin = (CombatOrigin)e.Origin;
        IsPlayer = e.IsPlayer != 0;
        ImpactId = e.ImpactId;
        Position = new WorldPosition(e.Position.X, e.Position.Y, e.Position.Z);
        Step = e.Step;
        Id = e.Id;
        HitShapeName = CombatNative.ReadHitShapeName(in e);
        HitShapeDamageFactor = CombatNative.ReadHitShapeDamageFactor(in e);
    }

    internal EntityKnockbackEvent(EntityId target, EntityId attacker, EntityId source, int strength, HitReaction reaction, bool isPlayer)
    {
        Target = Part = target;
        Attacker = attacker;
        Source = source.IsNone ? attacker : source;
        _strength = OriginalStrength = strength;
        Reaction = OriginalReaction = reaction;
        Origin = CombatOrigin.Kiln;
        IsPlayer = isPlayer;
        HitShapeDamageFactor = 1f;
    }

    internal ulong Id { get; }

    /// <summary>The entity whose health the hit changes (a creature, not its weakspot).</summary>
    public EntityId Target { get; }
    /// <summary>The entity the hit landed on (a weakspot or body part); equals <see cref="Target"/> otherwise.</summary>
    public EntityId Part { get; }
    /// <summary>The root attacker (the player for player hits, the creature for creature hits); None if unknown.</summary>
    public EntityId Attacker { get; }
    /// <summary>The direct source: weapon, projectile, spell or the attacker itself.</summary>
    public EntityId Source { get; }

    /// <summary>Push-back force 0..255 (the engine's pushBackForce). Writable; clamped.</summary>
    public int Strength
    {
        get => _strength;
        set => _strength = Math.Clamp(value, 0, 255);
    }

    /// <summary>The push-back force the engine produced, before any handler changed <see cref="Strength"/>.</summary>
    public int OriginalStrength { get; }

    /// <summary>The hit direction the push follows (attacker → target). Writable; normalised when applied (a zero
    /// vector keeps the original). Not used by <see cref="Combat.Damage(EntityId, int, EntityId, DamageOptions)"/> hits (they push away from the attacker).</summary>
    public System.Numerics.Vector3 Direction { get; set; }

    /// <summary>The hit direction the engine produced, before any handler changed <see cref="Direction"/>.</summary>
    public System.Numerics.Vector3 OriginalDirection { get; }

    /// <summary>How hard the target staggers. Writable.</summary>
    public HitReaction Reaction { get; set; }

    /// <summary>The hit reaction the engine produced, before any handler changed <see cref="Reaction"/>.</summary>
    public HitReaction OriginalReaction { get; }
    /// <summary>The engine's hit flags of the hit.</summary>
    public HitFlags Flags { get; }
    /// <summary>Where the hit came from: the engine or a <see cref="Combat"/> call.</summary>
    public CombatOrigin Origin { get; }
    /// <summary>True when the target is a player.</summary>
    public bool IsPlayer { get; }
    /// <summary>The engine's impact instance id (one swing or projectile).</summary>
    public uint ImpactId { get; }
    /// <summary>The hit point (metres).</summary>
    public WorldPosition Position { get; }
    /// <summary>The sim step the engine produced the hit in.</summary>
    public ulong Step { get; }
    /// <summary>Name of the custom hit shape that received the hit, or <c>null</c> when the hit did not land on a named
    /// custom hit shape. Since mod API 0.2.80 (0.2.0-dev.33.37).</summary>
    public string? HitShapeName { get; }
    /// <summary>Damage factor configured on the custom hit shape that received the hit, or <c>1</c> when none. Since mod API 0.2.80 (0.2.0-dev.33.37).</summary>
    public float HitShapeDamageFactor { get; }
}

/// <summary>An entity is about to take fall damage (Forge: LivingFallEvent). The game's fall damage bypasses hits
/// (fall_damage_infliction writes Health directly), so <see cref="EntityHurtEvent"/> never sees it. Kiln holds it for
/// one step (17 ms at 60 steps a second) while anything subscribes; the game then applies the decided damage.
/// Cancel: no damage and no hard-landing stagger. <see cref="Damage"/> is writable (0 = cancel).</summary>
/// <remarks>Entities in god mode (<see cref="Combat.SetInvulnerable"/>) arrive canceled. The game computes the damage
/// as a fraction of max health from the fall height between the entity's own start and lethal distances.</remarks>
public sealed class EntityFallEvent : CancelableEvent, IEntityEvent
{
    /// <summary>For event filters (<see cref="EventFilter"/>): the entity that fell. Since 0.2.0-dev.27.</summary>
    public bool Involves(EntityId entity) => !entity.IsNone && (Entity == entity);

    private int _damage;

    internal EntityFallEvent(in CombatNative.Event e)
    {
        Entity = new EntityId(e.Target);
        Distance = e.FallDistance;
        DamageFraction = e.FallFraction;
        _damage = OriginalDamage = e.Amount;
        HealthBefore = e.HealthBefore;
        HealthMax = e.HealthMax;
        Lethal = e.Lethal != 0;
        IsPlayer = e.IsPlayer != 0;
        Position = new WorldPosition(e.Position.X, e.Position.Y, e.Position.Z);
        Step = e.Step;
    }

    /// <summary>The entity that fell.</summary>
    public EntityId Entity { get; }
    /// <summary>Metres fallen (the game's detected fall distance).</summary>
    public float Distance { get; }
    /// <summary>The game's damage as a fraction of max health (1 = lethal from full health).</summary>
    public float DamageFraction { get; }

    /// <summary>Health points the fall takes. Writable (>= 0; 0 cancels).</summary>
    public int Damage
    {
        get => _damage;
        set => _damage = Math.Max(0, value);
    }

    /// <summary>The damage the game computed, before any handler changed <see cref="Damage"/>.</summary>
    public int OriginalDamage { get; }
    /// <summary>The entity's health when the event was built.</summary>
    public int HealthBefore { get; }
    /// <summary>The entity's maximum health when the event was built.</summary>
    public int HealthMax { get; }
    /// <summary>The original damage would kill.</summary>
    public bool Lethal { get; }
    /// <summary>True when the entity is a player.</summary>
    public bool IsPlayer { get; }
    /// <summary>Where the entity is (metres).</summary>
    public WorldPosition Position { get; }
    /// <summary>The sim step the fall was reported for.</summary>
    public ulong Step { get; }
}

/// <summary>A hit changed an entity's health (after the fact; observe only). One event per entity whose Health
/// changed: a hit on a weakspot that propagates to its creature reports the creature, and the weak spot too when it has
/// health of its own (each level of the hit that changed, the same <see cref="ImpactId"/> and <see cref="RootTarget"/>). To
/// count hits (a heal per hit, a stack per hit), skip the weak spot's own event: <c>if (e.IsWeakSpot) return;</c>, or count
/// one per (<see cref="ImpactId"/>, <see cref="RootTarget"/>).</summary>
public sealed class EntityDamagedEvent : KilnEvent, IEntityEvent
{
    private readonly DamageVector _damageParts;

    /// <summary>For event filters (<see cref="EventFilter"/>): the target, the attacker or the source. Since 0.2.0-dev.27.</summary>
    public bool Involves(EntityId entity) => !entity.IsNone && (Target == entity || Attacker == entity || Source == entity);

    internal EntityDamagedEvent(in CombatNative.Event e) : this(e, default) { }

    internal EntityDamagedEvent(in CombatNative.Event e, DamageVector damageParts)
    {
        Target = new EntityId(e.Target);
        RootTarget = e.Part != 0 ? new EntityId(e.Part) : Target;
        Attacker = new EntityId(e.Attacker);
        Source = new EntityId(e.Source);
        Amount = e.Amount;
        HealthBefore = e.HealthBefore;
        HealthAfter = e.HealthAfter;
        HealthMax = e.HealthMax;
        Flags = (HitFlags)e.HitFlags;
        Origin = (CombatOrigin)e.Origin;
        IsPlayer = e.IsPlayer != 0;
        ImpactId = e.ImpactId;
        ProgramId = e.ProgramId;
        _damageParts = damageParts;
        OwnerPlayer = Combat.ResolveOwnerPlayer(Attacker, Source, ImpactId);
        Position = new WorldPosition(e.Position.X, e.Position.Y, e.Position.Z);
        Step = e.Step;
        RawLethal = e.Lethal != 0;
        TargetMaterial = HitMaterial.FromId(e.MaterialB);
        SourceMaterial = HitMaterial.FromId(e.MaterialA);
        Reaction = (HitReaction)e.Reaction;
        PushBack = e.PushBack;
        AttackCategory = e.AttackCategory;
        HitShapeName = CombatNative.ReadHitShapeName(in e);
        HitShapeDamageFactor = CombatNative.ReadHitShapeDamageFactor(in e);
    }

    /// <summary>The entity whose health changed: the creature, or for a hit on a weak spot with health of its own, the weak
    /// spot in one event and the creature in the next (<see cref="RootTarget"/>).</summary>
    public EntityId Target { get; }
    /// <summary>The creature the hit belongs to: the root of the weak spot or body part that was hit, <see cref="Target"/>
    /// for a hit on the creature itself. The same on every event of one hit, so (<see cref="ImpactId"/>, RootTarget) is one
    /// hit. Since 0.2.0-dev.32.37.</summary>
    public EntityId RootTarget { get; }
    /// <summary>This event is a weak spot's (or another body part's) own: <see cref="Target"/> is the part that was hit and has
    /// health of its own, <see cref="RootTarget"/> its creature, whose event for the same hit comes too. False on the creature's
    /// event and for a hit on the creature itself. <c>if (e.IsWeakSpot) return;</c> counts each hit once. Since
    /// 0.2.0-dev.32.37.</summary>
    public bool IsWeakSpot => Target != RootTarget;
    /// <summary>The root attacker (the player for player hits, the creature for creature hits); None if unknown.</summary>
    public EntityId Attacker { get; }
    /// <summary>The direct source: weapon, projectile, spell or the attacker itself.</summary>
    public EntityId Source { get; }
    /// <summary>Player entity responsible for the hit (<see cref="Attacker"/> when it is a player, or a resolved summon owner); <see cref="EntityId.None"/> otherwise.</summary>
    public EntityId OwnerPlayer { get; }
    /// <summary>The hit reaction the hit applied with (after <see cref="EntityKnockbackEvent"/> handlers).</summary>
    public HitReaction Reaction { get; }
    /// <summary>The push-back force the hit applied with (after <see cref="EntityKnockbackEvent"/> handlers).</summary>
    public int PushBack { get; }
    /// <summary>The engine's attack category of the hit, as the raw number the game uses: its AttackCategoryMask, the same
    /// byte as the hit's <see cref="PendingHitEvent.AttackCategory"/> (typed: <see cref="Attacks"/>). 0 for a
    /// <see cref="Combat.Damage(EntityId, int, EntityId, DamageOptions)"/> hit. Since 0.2.0-dev.32.37.</summary>
    public byte AttackCategory { get; }
    /// <summary>The kinds of attack the hit belongs to: melee, ranged (a bow, a thrown weapon) or magic (a staff, a wand,
    /// a spell), and the game's other bits (<see cref="AttackCategories"/>). The same classification as the hit's
    /// <see cref="EntityHurtEvent"/>. <c>if (e.Attacks.HasFlag(AttackCategories.Magic)) ...</c>. Since 0.2.0-dev.32.37.</summary>
    public AttackCategories Attacks => (AttackCategories)AttackCategory;
    /// <summary>Health lost (positive) or gained (negative).</summary>
    public int Amount { get; }
    /// <summary>The engine's impact instance id (one swing or projectile); 0 when none.</summary>
    public uint ImpactId { get; }
    /// <summary>Program hash for the engine damage calculation call when <c>kiln.combat.damage</c> is active; 0 for Kiln true damage or when unavailable.</summary>
    public uint ProgramId { get; }
    /// <summary>Read-only whole damage points per type, scaled from post-armour proportions to actual health lost
    /// (<see cref="Amount"/>, including overkill clamping). Returns 0 when <see cref="Amount"/> is 0 or negative or when
    /// <see cref="Flags"/> includes <see cref="HitFlags.Healing"/>; <see cref="DamageAmounts.Unattributed"/> for Kiln true
    /// damage or when <c>kiln.combat.damage</c> is unavailable.</summary>
    public DamageAmounts DamageByType => DamageAmounts.Scale(_damageParts, (Flags & HitFlags.Healing) != 0 ? 0 : Amount);
    /// <summary>The target's health before the hit.</summary>
    public int HealthBefore { get; }
    /// <summary>The target's health after the hit.</summary>
    public int HealthAfter { get; }
    /// <summary>The target's maximum health.</summary>
    public int HealthMax { get; }
    /// <summary>The engine's hit flags of the hit.</summary>
    public HitFlags Flags { get; }
    /// <summary>What was hit, as the game sees it: <c>if (e.TargetMaterial?.IsArmour == true) // sparks, else dust</c>. The
    /// material the hit's sound and sparks went by (<see cref="PendingHitEvent.TargetMaterial"/>); null when not known
    /// (a <see cref="Combat.Damage(EntityId, int, EntityId, DamageOptions)"/> hit). Since 0.2.0-dev.33.28.</summary>
    public HitMaterial? TargetMaterial { get; }
    /// <summary>What hit: the material of the weapon, claw or arrow (<see cref="PendingHitEvent.SourceMaterial"/>); null
    /// when not known. Since 0.2.0-dev.33.28.</summary>
    public HitMaterial? SourceMaterial { get; }
    /// <summary>This hit took the target from above 0 to 0 or below.</summary>
    public bool KillingBlow => (Flags & HitFlags.KillingBlow) != 0;
    /// <summary>Where the hit came from: the engine or a <see cref="Combat"/> call.</summary>
    public CombatOrigin Origin { get; }
    /// <summary>True when the target is a player.</summary>
    public bool IsPlayer { get; }
    /// <summary>The hit point (metres).</summary>
    public WorldPosition Position { get; }
    /// <summary>The sim step the hit was reported for.</summary>
    public ulong Step { get; }
    /// <summary>Name of the custom hit shape that received the hit, or <c>null</c> when the hit did not land on a named
    /// custom hit shape. Since mod API 0.2.80 (0.2.0-dev.33.37).</summary>
    public string? HitShapeName { get; }
    /// <summary>Damage factor configured on the custom hit shape that received the hit, or <c>1</c> when none. Since mod API 0.2.80 (0.2.0-dev.33.37).</summary>
    public float HitShapeDamageFactor { get; }
    internal bool RawLethal { get; }
}

/// <summary>An entity died (Forge: LivingDeathEvent; here observe only): the game's EntityDiedEvent, posted in the
/// Pre after the game's death program ran. To keep something alive, cancel the lethal <see cref="EntityHurtEvent"/>
/// (<see cref="EntityHurtEvent.Lethal"/>) or use <see cref="Combat.SetInvulnerable"/>: by the time a death is reported
/// the game has already marked the actor dead and other programs (XP, quests, loot) consume the same event.</summary>
public sealed class EntityDeathEvent : KilnEvent, IEntityEvent
{
    /// <summary>For event filters (<see cref="EventFilter"/>): the victim, the killer or the source. Since 0.2.0-dev.27.</summary>
    public bool Involves(EntityId entity) => !entity.IsNone && (Victim == entity || Killer == entity || Source == entity);

    internal EntityDeathEvent(in CombatNative.Event e)
    {
        Victim = new EntityId(e.Target);
        Killer = new EntityId(e.Attacker);
        Source = new EntityId(e.Source);
        Origin = (CombatOrigin)e.Origin;
        Flags = (HitFlags)e.HitFlags;
        IsPlayer = e.IsPlayer != 0;
        Position = new WorldPosition(e.Position.X, e.Position.Y, e.Position.Z);
        Health = e.HealthAfter;
        Step = e.Step;
    }

    /// <summary>The entity that died.</summary>
    public EntityId Victim { get; }
    /// <summary>Root attacker of the killing blow (a player, a creature) when the death came from a hit Kiln saw;
    /// None for deaths without a hit (fall damage, SetHealth(0), scripts).</summary>
    public EntityId Killer { get; }
    /// <summary>The killing blow's direct source (weapon, projectile).</summary>
    public EntityId Source { get; }
    /// <summary>Game/Kiln: the killing blow was a hit of that origin; Other: no hit.</summary>
    public CombatOrigin Origin { get; }
    /// <summary>Flags of the killing blow (KillingBlow is always set when there was one).</summary>
    public HitFlags Flags { get; }
    /// <summary>True when the victim is a player.</summary>
    public bool IsPlayer { get; }
    /// <summary>Where the victim was when the death was reported (metres).</summary>
    public WorldPosition Position { get; }
    /// <summary>The victim's health when the death was reported.</summary>
    public int Health { get; }
    /// <summary>The sim step the death was reported for.</summary>
    public ulong Step { get; }
}

/// <summary>A dead player is alive again (Forge: PlayerRespawnEvent): respawned at a flame altar / bed, revived by
/// another player, or healed where they lay. Detected when the game clears the player's dead state (its Health is back
/// above 0). <see cref="PlayerRevivedEvent"/> and <see cref="PlayerGaveUpEvent"/> (since 0.2.0-dev.33.23) say which.</summary>
public sealed class PlayerRespawnEvent : KilnEvent, IEntityEvent
{
    /// <summary>For event filters (<see cref="EventFilter"/>): the player. Since 0.2.0-dev.27.</summary>
    public bool Involves(EntityId entity) => !entity.IsNone && (Player == entity);

    internal PlayerRespawnEvent(in CombatNative.Event e)
    {
        Player = new EntityId(e.Target);
        Health = e.HealthAfter;
        HealthMax = e.HealthMax;
        Position = new WorldPosition(e.Position.X, e.Position.Y, e.Position.Z);
        Step = e.Step;
    }

    /// <summary>The player that is alive again.</summary>
    public EntityId Player { get; }
    /// <summary>The player's health after the respawn.</summary>
    public int Health { get; }
    /// <summary>The player's maximum health.</summary>
    public int HealthMax { get; }
    /// <summary>Where the player is (metres).</summary>
    public WorldPosition Position { get; }
    /// <summary>The sim step the respawn was reported for.</summary>
    public ulong Step { get; }
}

/// <summary>A player went down (since 0.2.0-dev.33.23): the game marked them Dead. They wait for a friend's revive, a heal
/// (any heal stands a downed player up on the spot) or their own respawn: <see cref="PlayerRevivedEvent"/> or
/// <see cref="PlayerGaveUpEvent"/> says which. Posted with the player's <see cref="EntityDeathEvent"/>, in the same step.
/// <c>Players.IsDowned</c> reads the state.</summary>
public sealed class PlayerDownedEvent : KilnEvent, IEntityEvent
{
    /// <summary>For event filters (<see cref="EventFilter"/>): the player, the killer or the source.</summary>
    public bool Involves(EntityId entity) => !entity.IsNone && (Player == entity || Killer == entity || Source == entity);

    internal PlayerDownedEvent(in CombatNative.Event e)
    {
        Player = new EntityId(e.Target);
        Killer = new EntityId(e.Attacker);
        Source = new EntityId(e.Source);
        Origin = (CombatOrigin)e.Origin;
        Position = new WorldPosition(e.Position.X, e.Position.Y, e.Position.Z);
        Step = e.Step;
    }

    /// <summary>The player that went down.</summary>
    public EntityId Player { get; }
    /// <summary>Root attacker of the killing blow when it was a hit Kiln saw; None otherwise (a fall, drowning, the shroud,
    /// SetHealth(0)).</summary>
    public EntityId Killer { get; }
    /// <summary>The killing blow's direct source (weapon, projectile).</summary>
    public EntityId Source { get; }
    /// <summary>Game/Kiln: the killing blow was a hit of that origin; Other: no hit.</summary>
    public CombatOrigin Origin { get; }
    /// <summary>Where the player went down (metres).</summary>
    public WorldPosition Position { get; }
    /// <summary>The sim step the death was reported for.</summary>
    public ulong Step { get; }
}

/// <summary>How a downed player got back up (<see cref="PlayerRevivedEvent.Kind"/>; since 0.2.0-dev.33.23).</summary>
public enum PlayerReviveKind
{
    /// <summary>The game's revive: a friend finished holding revive on them (the game's RevivedPlayerEvent).</summary>
    Revive = 0,
    /// <summary>A mod's <c>Players.Revive</c>: the game's revive outcome without the hold (the same RevivedPlayerEvent).</summary>
    KilnRevive = 1,
    /// <summary>A heal: their health came back above zero where they lay, with no revive and no respawn. Any heal does
    /// it: <see cref="Combat.Heal"/>, <see cref="Combat.SetHealth"/>, a heal effect, the game's own heals.</summary>
    Heal = 2,
}

/// <summary>Names of <see cref="PlayerReviveKind"/> for players. Since 0.2.0-dev.33.23.</summary>
public static class PlayerReviveKindNames
{
    /// <summary>The kind as players read it, in English: "Revived by a friend", "Revived by a mod", "Healed back up".</summary>
    public static string DisplayName(this PlayerReviveKind kind) => kind switch
    {
        PlayerReviveKind.Revive => "Revived by a friend",
        PlayerReviveKind.KilnRevive => "Revived by a mod",
        PlayerReviveKind.Heal => "Healed back up",
        _ => $"Revive kind {(int)kind}",
    };
}

/// <summary>A downed player is back up where they lay (since 0.2.0-dev.33.23), and <see cref="Kind"/> says how: the game's
/// revive (a friend held revive), a mod's <c>Players.Revive</c> (both send the game's RevivedPlayerEvent, posted in the
/// step after the revive ran; <see cref="PlayerReviveKind.KilnRevive"/> when a <c>Players.Revive</c> started for that
/// player naming that reviver), or a heal (their health came back above zero with no revive and no respawn; posted
/// <see cref="PlayerGaveUpEvent.WindowSteps"/> steps after the downed state cleared, when no revive came and the player
/// neither ran the game's respawn nor was teleported in that window). A <see cref="PlayerRespawnEvent"/> for the same
/// player comes too, as before. Revives are off where <see cref="CombatStatus.Revives"/> is false (capability
/// <c>combat.revives</c>); heals also need kiln.gameplay's teleport events (to tell a heal from a respawn) and are not
/// posted without them.</summary>
public sealed class PlayerRevivedEvent : KilnEvent, IEntityEvent
{
    /// <summary>For event filters (<see cref="EventFilter"/>): the player or the reviver.</summary>
    public bool Involves(EntityId entity) => !entity.IsNone && (Player == entity || Reviver == entity);

    internal PlayerRevivedEvent(in CombatNative.Event e, PlayerReviveKind kind)
    {
        Player = new EntityId(e.Target);
        Reviver = kind == PlayerReviveKind.Heal ? default : new EntityId(e.Attacker);
        Kind = kind;
        Health = e.HealthAfter;
        HealthMax = e.HealthMax;
        Position = new WorldPosition(e.Position.X, e.Position.Y, e.Position.Z);
        Step = e.Step;
    }

    /// <summary>The revived player.</summary>
    public EntityId Player { get; }
    /// <summary>How they got back up: a friend's revive, a mod's revive, or a heal.</summary>
    public PlayerReviveKind Kind { get; }
    /// <summary>Who revived them: the friend who held revive, the reviver a mod named; None for a revive without one and
    /// for a heal (Kiln does not track who healed).</summary>
    public EntityId Reviver { get; }
    /// <summary>The player's health when the revive was reported (-1 unknown).</summary>
    public int Health { get; }
    /// <summary>The player's maximum health (-1 unknown).</summary>
    public int HealthMax { get; }
    /// <summary>Where the player is (metres).</summary>
    public WorldPosition Position { get; }
    /// <summary>The sim step the revive was reported for (for a heal: the step the downed state cleared).</summary>
    public ulong Step { get; }
}

/// <summary>A downed player gave up and respawned (since 0.2.0-dev.33.23), at a flame altar or bed: the only way back in
/// a world of one. Kiln tells it from a revive and a heal by the game's respawn: when the downed state cleared, or within
/// <see cref="WindowSteps"/> steps after, the player played the game's respawn sequence (Player_Respawn) or the game
/// teleported them (kiln.gameplay's <c>TeleportEvent</c>, from the moment they went down),
/// and no revive came. Posted when that window ends, so a revive in it wins. A mod that teleports a downed player and then
/// heals them gets this event too; a downed player who leaves the game gets neither event. Not posted where
/// <see cref="CombatStatus.Revives"/> is false or kiln.gameplay's teleport events are not available.</summary>
public sealed class PlayerGaveUpEvent : KilnEvent, IEntityEvent
{
    /// <summary>The steps Kiln waits after a downed player is back for a revive, the game's respawn or its teleport,
    /// before it calls it a heal (<see cref="PlayerReviveKind.Heal"/>) or a give-up (this event).</summary>
    public const int WindowSteps = 12;

    /// <summary>For event filters (<see cref="EventFilter"/>): the player.</summary>
    public bool Involves(EntityId entity) => !entity.IsNone && Player == entity;

    internal PlayerGaveUpEvent(in CombatNative.Event back, ulong downedStep)
    {
        Player = new EntityId(back.Target);
        Health = back.HealthAfter;
        HealthMax = back.HealthMax;
        Position = new WorldPosition(back.Position.X, back.Position.Y, back.Position.Z);
        Step = back.Step;
        DownedStep = downedStep;
    }

    /// <summary>The player.</summary>
    public EntityId Player { get; }
    /// <summary>The player's health when they were back (-1 unknown).</summary>
    public int Health { get; }
    /// <summary>The player's maximum health (-1 unknown).</summary>
    public int HealthMax { get; }
    /// <summary>Where the player was when the downed state cleared (metres): where they lay, or already the respawn
    /// point, depending on which the game did first.</summary>
    public WorldPosition Position { get; }
    /// <summary>The sim step the player was back.</summary>
    public ulong Step { get; }
    /// <summary>The sim step the player went down.</summary>
    public ulong DownedStep { get; }
}

/// <summary>A loot container appeared at a corpse (Forge: LivingDropsEvent, one event per container): an entity of a
/// LootContainer_* template with the game's DestroyOnLoot tag (the loot spot / bag the game spawns for a killed creature) within 4 m of
/// the victim within 30 s of its death, or the corpse itself once it turned into loot (it has an Inventory). One event per
/// container: a container near several corpses is the nearest one's (the latest death on a tie; since 0.2.0-dev.32.37).
/// Cancel to remove the container (it is destroyed, with its items). To change the items, use Kiln.Items on
/// <see cref="Container"/> (read, give, take: it is an ordinary inventory). Posted in Pre, about 1 s after the container
/// appeared, or (since 0.2.0-dev.32.37) earlier, just before the game handles a player's first open of it when that comes
/// first. Most enemy containers (59 of the game's 84) fill on that first open; the others filled when they appeared (see
/// <see cref="Filled"/>). Before a container fills, <see cref="LootLevel"/>, <see cref="LootNode"/> and
/// <see cref="LootTier"/> change what it fills with (since 0.2.0-dev.32.37).</summary>
/// <remarks>The game spawns loot from the creature's death sequence, which only runs near a player: a creature killed
/// where no player is has no loot (and no game EntityDiedEvent) until one comes near. This event is for what a dead creature
/// leaves. What is gathered (a crop, a tree, a rock, dug ground, a broken barrel) is Kiln.Items' <c>Gathering.OnReward</c>:
/// it has the items themselves in a list, before they exist.</remarks>
public sealed class EntityDropsEvent : CancelableEvent, IEntityEvent
{
    /// <summary>For event filters (<see cref="EventFilter"/>): the victim, the container or the killer. Since 0.2.0-dev.27.</summary>
    public bool Involves(EntityId entity) => !entity.IsNone && (Victim == entity || Container == entity || Killer == entity);

    internal EntityDropsEvent(in CombatNative.Event e)
    {
        Victim = new EntityId(e.Target);
        Container = new EntityId(e.Part);
        Killer = new EntityId(e.Attacker);
        Position = new WorldPosition(e.Position.X, e.Position.Y, e.Position.Z);
        Step = e.Step;
    }

    /// <summary>The entity whose death produced the container.</summary>
    public EntityId Victim { get; }
    /// <summary>The loot container entity (may equal <see cref="Victim"/> when the corpse itself became loot).</summary>
    public EntityId Container { get; }
    /// <summary>The root attacker of the killing blow when Kiln saw one; None otherwise.</summary>
    public EntityId Killer { get; }
    /// <summary>Where the container is (metres).</summary>
    public WorldPosition Position { get; }
    /// <summary>The sim step the container was reported for.</summary>
    public ulong Step { get; }

    /// <summary>The container has filled its items already: it filled when it appeared (it does not wait for a player), or
    /// a player has opened it. Until then <see cref="LootLevel"/>, <see cref="LootNode"/> and <see cref="LootTier"/> change
    /// what it fills with. Tick thread. Since 0.2.0-dev.32.37.</summary>
    [TickThreadOnly]
    public bool Filled => LootContainerFill.Filled(Container);

    /// <summary>The container's level (its Level), 0 when it has none: the item level of its drop-table items, and the level
    /// its random items start from (a <c>randomLoot</c> table's level modes apply on top). A creature's death container
    /// takes the creature's level as it appears. Setting it before the container fills (<see cref="Filled"/>) changes
    /// the level it fills with; the value is kept to at least 1 and to the container's level maximum, and a container with
    /// no level ignores it (read it back). Each item's own level range still bounds its level. Tick thread. Since
    /// 0.2.0-dev.32.37.</summary>
    [TickThreadOnly]
    public int LootLevel
    {
        get => LootContainerFill.Level(Container);
        set => LootContainerFill.SetLevel(Container, value);
    }

    /// <summary>The scene loot node the container rolls with (a <c>LootContainerId</c>), 0 when it has none: the place whose
    /// random-loot table (a <c>randomLoot</c> <c>game:world_*</c> entry) applies to it. That table's loot tags pick which
    /// tagged groups of its drop table drop (an enemy table's tier groups follow the area this way) and which random items
    /// can roll, and its level and rarity modes apply to its random items. A death container has the node the game gave it,
    /// which follows the area it dropped in. Setting it before the container fills makes it fill as if it were at that node: the last 8 hex
    /// digits of a <c>game:world_&lt;guid&gt;_&lt;node&gt;</c> id are a node of that table, and this property read on a
    /// container at another place gives that place's. A container with no node ignores it (read it back). Tick thread.
    /// Since 0.2.0-dev.32.37.</summary>
    [TickThreadOnly]
    public uint LootNode
    {
        get => LootContainerFill.Node(Container);
        set => LootContainerFill.SetNode(Container, value);
    }

    /// <summary>How many tiers the container's drop table has: its groups that drop only where the loot node's table carries
    /// one of their loot tags, in the game's order (the order <c>drops</c> lists its entries in). An enemy table such as
    /// <c>game:lootcontainer_enemy_fogger_ranger</c> has seven, scrap to celestium arrows; 0 when it has none (or Kiln cannot
    /// read it). Tick thread. Since 0.2.0-dev.32.37.</summary>
    [TickThreadOnly]
    public int LootTiers => LootTierTables.TiersOf(Container)?.Length ?? 0;

    /// <summary>The tier (1 to <see cref="LootTiers"/>) the container's loot node picks, 0 when it picks none (or the label
    /// table decides). Setting it before the container fills gives the container the loot node of the world that picks that
    /// tier and no other (the first such node: <see cref="LootNode"/> reads it back), so its drop table drops that tier's
    /// group, and its random items roll as at that place; a value above <see cref="LootTiers"/> is the highest tier, below 1
    /// the lowest, and a container whose table has no tiers ignores it. The item level stays <see cref="LootLevel"/>'s. Tick
    /// thread. Since 0.2.0-dev.32.37.</summary>
    [TickThreadOnly]
    public int LootTier
    {
        get
        {
            if (LootTierTables.TiersOf(Container) is not { Length: > 0 } tiers || LootTierTables.World() is not { } world) return 0;
            var table = world.TableOf(LootNode);
            return table < 0 ? 0 : LootTierTables.TierOf(tiers, world.Tables[table]);
        }
        set
        {
            if (LootTierTables.TiersOf(Container) is not { Length: > 0 } tiers || LootTierTables.World() is not { } world) return;
            var node = LootTierTables.NodeFor(tiers, Math.Clamp(value, 1, tiers.Length), world);
            if (node != 0) LootNode = node;
        }
    }
}
