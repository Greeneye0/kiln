// SPDX-License-Identifier: MIT
namespace Kiln;

/// <summary>How <see cref="Abilities.PlaySequence(EntityId, Guid, SequenceOptions)"/> starts a sequence.</summary>
public sealed record SequenceOptions
{
    /// <summary>Abort what the actor is doing (ExternalAbortAndOverride), hold the keep-alive states.</summary>
    public static readonly SequenceOptions Default = new();

    /// <summary>ExternalTrigger (the trigger the game's emotes use), hold the keep-alive states.</summary>
    public static readonly SequenceOptions Queue = new() { AbortCurrent = false };

    /// <summary>Abort the actor's current sequence (trigger ExternalAbortAndOverride, as fall damage does); false =
    /// ExternalTrigger (as emotes do). Default true.</summary>
    public bool AbortCurrent { get; init; } = true;

    /// <summary>Hold the states the sequence's KeepAlive and Loop events wait for (InRangeCombat, InRangeCombatShooting,
    /// ...: what a player's held input sets), so input-gated sequences such as staff casts and bow shots play to the
    /// end instead of stopping at their first keep-alive check; each loop body plays once. The states go into the
    /// running sequence's own state mask (replicated) and are taken back as soon as the last check has passed. No
    /// effect on sequences without keep-alive events (melee attacks, emotes). Default true.</summary>
    public bool HoldInputs { get; init; } = true;

    /// <summary>The item the sequence plays with, from the actor's own inventory (a bow, a staff): the trigger context's used
    /// item, as the game's own hand use writes it, so a sequence whose events consume an item (a bow shot's
    /// SpawnEntityEvent) can play on any actor with an inventory, villagers included (<see cref="Abilities.TryPlaySequence"/>
    /// says what refused it). Null (the default): none, and such a sequence is refused as before. Since 0.2.0-dev.33.3.
    /// Since 0.2.0-dev.33.17 (kiln#339) the item goes in as the game's own attack gives it: its item entity (so a weapon
    /// hits with its level) and the entity tags of its sequence entry for this sequence (which an attack's hits require),
    /// for players and villagers alike.</summary>
    public SequenceItem? UsedItem { get; init; }

    /// <summary>The used item's ammunition, from the actor's own inventory (arrows for a bow): the trigger context's
    /// <c>usedAmmunition</c>, which a ranged shot spawns and takes one of. Only with <see cref="UsedItem"/>, and only an
    /// item of the ammunition type the used item takes. Null (the default): none. Since 0.2.0-dev.33.3. Since
    /// 0.2.0-dev.33.17 the entity tags come from the ammunition's sequence entry when it has one for the sequence (else the
    /// used item's), after the used item's equipment tag, as the game's ranged trigger gives them (an arrow's tag is the one
    /// its spawn requires).</summary>
    public SequenceItem? Ammunition { get; init; }

    /// <summary>The used item is the trigger context's cost item too, as the game's hand use makes it: the sequence's
    /// PayUsageCost events pay the item's own costs (its stamina or mana; an actor without that attribute pays nothing).
    /// Default false. Since 0.2.0-dev.33.3.</summary>
    public bool UsedItemPaysCost { get; init; }
}
