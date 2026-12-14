// SPDX-License-Identifier: MIT
// Villager combat's events (since 0.2.0-dev.31.33, mod API 0.2.30). Posted on the tick thread after the change. Hits and
// kills by and on a fighting villager are kiln.combat's damage and death events, with him as the attacker or the victim.
namespace Kiln;

/// <summary>Why a villager's fight changed (<see cref="VillagerCombatChangedEvent.Reason"/>).</summary>
public enum VillagerCombatChange
{
    /// <summary>His mod's order (<see cref="VillagerCombat.Fight"/>, <see cref="VillagerCombat.Order"/>).</summary>
    Order,
    /// <summary>His mod stood him down (<see cref="VillagerCombat.Stand"/>).</summary>
    Stand,
    /// <summary>A hostile came near the post he watches: he fights.</summary>
    Alarm,
    /// <summary>No hostile was near his post for the order's calm time: a civilian again.</summary>
    Calm,
    /// <summary>A lethal hit downed him.</summary>
    Downed,
    /// <summary>He is up again after a downing (<see cref="VillagerRecoveredEvent"/>).</summary>
    Recovered,
    /// <summary>The player he escorted left the world: he stands down.</summary>
    PlayerLeft,
    /// <summary>What he attacked is gone or dead: he stands down.</summary>
    TargetGone,
    /// <summary>The mod that ordered him unloaded: he stands down.</summary>
    ModUnloaded,
    /// <summary>He is gone from the world (his order is forgotten; no villager to stand down).</summary>
    Gone,
    /// <summary>The game refused a part of the brain switch after the order was taken (a sleeper's switch waits for him to
    /// get up; a recovery switches him back; a new <see cref="VillagerCombat.Fight"/> or <see cref="VillagerCombat.Order"/>
    /// replaced the order he had): he is a civilian again. An <see cref="VillagerFightOrder.Watch"/> stays his and
    /// he keeps watching; any other order is gone (<see cref="VillagerCombatChangedEvent.Order"/> null).
    /// <see cref="VillagerCombatChangedEvent.Refusal"/> and <see cref="VillagerCombatChangedEvent.RefusalReason"/> say why.
    /// Since 0.2.0-dev.31.35 (mod API 0.2.32).</summary>
    Refused,
}

/// <summary>A villager's fight changed: his mode, his order, or both. Posted after the change, on the tick thread.</summary>
[ServerOnly, TickThreadOnly]
public sealed class VillagerCombatChangedEvent : KilnEvent
{
    internal VillagerCombatChangedEvent(Villager villager, VillagerCombatMode from, VillagerCombatMode to, VillagerFightOrder? order,
        VillagerCombatChange reason, ModInfo? owner, VillagerCombatRefusal refusal = VillagerCombatRefusal.None,
        string? refusalReason = null)
    {
        Refusal = refusal;
        RefusalReason = refusalReason;
        Villager = villager;
        From = from;
        To = to;
        Order = order;
        Reason = reason;
        Owner = owner;
    }

    /// <summary>The villager.</summary>
    public Villager Villager { get; }
    /// <summary>His mode before.</summary>
    public VillagerCombatMode From { get; }
    /// <summary>His mode now.</summary>
    public VillagerCombatMode To { get; }
    /// <summary>His order now (null: none; he is a civilian of his own).</summary>
    public VillagerFightOrder? Order { get; }
    /// <summary>Why.</summary>
    public VillagerCombatChange Reason { get; }
    /// <summary>The mod whose order it is or was.</summary>
    public ModInfo? Owner { get; }
    /// <summary>Why Kiln refused his order after taking it (<see cref="VillagerCombatChange.Refused"/>);
    /// <see cref="VillagerCombatRefusal.None"/> for every other change. Since 0.2.0-dev.31.35 (mod API 0.2.32).</summary>
    public VillagerCombatRefusal Refusal { get; }
    /// <summary>The refusal in words, for a log line (<see cref="VillagerCombatChange.Refused"/>); null for every other change.
    /// Since 0.2.0-dev.31.35 (mod API 0.2.32).</summary>
    public string? RefusalReason { get; }
    /// <summary>The villager and the change, for a log line.</summary>
    public override string ToString() => RefusalReason is { } why
        ? $"{Villager}: {From} -> {To} ({Reason}: {why})"
        : $"{Villager}: {From} -> {To} ({Reason})";
}

/// <summary>A lethal hit downed a fighting villager (kiln.combat kept him at 1 health): his mod may choose what comes next,
/// here, for him alone, by setting <see cref="Then"/>; it starts as his <see cref="VillagerFightOptions.Downed"/> policy's.
/// The policy's time and recover health stay. Posted on the tick thread, a step or two after the hit.</summary>
[ServerOnly, TickThreadOnly]
public sealed class VillagerDowningEvent : KilnEvent
{
    private VillagerDownedOutcome _then;

    internal VillagerDowningEvent(Villager villager, EntityId attacker, VillagerDownedPolicy policy, ModInfo? owner)
    {
        Villager = villager;
        Attacker = attacker;
        Policy = policy;
        Owner = owner;
        _then = policy.Then;
    }

    /// <summary>The villager.</summary>
    public Villager Villager { get; }
    /// <summary>Who hit him (None: unknown).</summary>
    public EntityId Attacker { get; }
    /// <summary>His policy.</summary>
    public VillagerDownedPolicy Policy { get; }
    /// <summary>The mod whose order he fought for.</summary>
    public ModInfo? Owner { get; }

    /// <summary>What he does once he is up (<see cref="VillagerDownedOutcome.StayDown"/>: he stays down until his mod stands
    /// him up or orders him again).</summary>
    /// <exception cref="ArgumentOutOfRangeException">Not an outcome.</exception>
    public VillagerDownedOutcome Then
    {
        get => _then;
        set => _then = Enum.IsDefined(value) ? value : throw new ArgumentOutOfRangeException(nameof(value), value, "not an outcome");
    }

    /// <summary>The villager and his outcome, for a log line.</summary>
    public override string ToString() => $"{Villager}: downed by {Attacker}, then {Then}";
}

/// <summary>A downed villager is up again, at his recover health: a civilian going home, or fighting on.</summary>
[ServerOnly, TickThreadOnly]
public sealed class VillagerRecoveredEvent : KilnEvent
{
    internal VillagerRecoveredEvent(Villager villager, VillagerDownedOutcome outcome, int health, ModInfo? owner)
    {
        Villager = villager;
        Outcome = outcome;
        Health = health;
        Owner = owner;
    }

    /// <summary>The villager.</summary>
    public Villager Villager { get; }
    /// <summary>What he does now: <see cref="VillagerDownedOutcome.GoHome"/> (a civilian) or
    /// <see cref="VillagerDownedOutcome.Recover"/> (fighting on); <see cref="VillagerDownedOutcome.StayDown"/> when his mod
    /// stood him up or ordered him again.</summary>
    public VillagerDownedOutcome Outcome { get; }
    /// <summary>His health now.</summary>
    public int Health { get; }
    /// <summary>The mod whose order he fought for.</summary>
    public ModInfo? Owner { get; }
    /// <summary>The villager and his outcome, for a log line.</summary>
    public override string ToString() => $"{Villager}: up ({Outcome}, health {Health})";
}

/// <summary>A fighting villager's combat target changed: he picked one, dropped it, or changed to another. Kiln looks at his target
/// about four times a second (<see cref="VillagerCombatSnapshot.Target"/>) for every villager with an order of a mod
/// (<see cref="VillagerCombat.Fight"/>, also a <see cref="VillagerFightOrder.Watch"/> still a civilian, or a downed one), and posts
/// one event per change it sees, whoever made it: the game's own pick, the mod's <see cref="VillagerFightOrder.Attack"/>, a
/// <see cref="VillagerCombat.ClearTarget"/>. Two changes inside one look (a target gone and another picked before the next look)
/// are one event from the first to the last. A villager no mod ordered is not looked at (<see cref="CreatureTargetEvent"/> is the
/// event of every creature with enemy AI). Nothing is read while no handler exists; the first look after one is added only takes
/// the target he has, so the first event is the first change after it.
/// <para>A handler may answer at once: <c>Factions.RelatePair(e.Villager.Entity, e.Target, Relation.Neutral, 30)</c> and
/// <see cref="VillagerCombat.ClearTarget"/> to keep him off a peaceful animal. Posted on the tick thread, after the change; every
/// mod's handlers see it (<see cref="Owner"/> says whose order he fights for); a handler goes with its mod at unload. Server side.
/// Since 0.2.0-dev.33.2.</para></summary>
[ServerOnly, TickThreadOnly]
public sealed class VillagerTargetChangedEvent : KilnEvent
{
    internal VillagerTargetChangedEvent(Villager villager, EntityId previous, EntityId target, ModInfo? owner)
    {
        Villager = villager;
        Previous = previous;
        Target = target;
        Owner = owner;
    }

    /// <summary>The villager.</summary>
    public Villager Villager { get; }
    /// <summary>The target he had at Kiln's last look (<see cref="EntityId.None"/>: none).</summary>
    public EntityId Previous { get; }
    /// <summary>The target he has now (<see cref="EntityId.None"/>: none; he lost it or dropped it).</summary>
    public EntityId Target { get; }
    /// <summary>The mod whose order he fights for.</summary>
    public ModInfo? Owner { get; }
    /// <summary>He had no target and has one now.</summary>
    public bool Acquired => Previous.IsNone && !Target.IsNone;
    /// <summary>He has no target now.</summary>
    public bool Lost => Target.IsNone;
    /// <summary>The villager and his change, for a log line (no live world read).</summary>
    public override string ToString() => $"villager {Villager.Entity}: target {Previous} -> {Target}";  // no live world read
}
