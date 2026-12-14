// SPDX-License-Identifier: MIT
// Villager attack choices (since 0.2.0-dev.33.3, ask S2): Kiln.Creatures asks a mod what a fighting villager does for an
// attack, and a sequence or a registered ability is Kiln.Abilities' to start, which Kiln.Creatures does not reference.
// Kiln.Abilities fills these at its start (AbilitiesStartup: VillagerAttackChoicePlays.Install), as it fills
// Combat.OwnerPlayerResolver. Null: Kiln.Abilities is not here, and such a choice is refused (the attack is skipped).
namespace Kiln;

internal static class AttackChoicePlays
{
    /// <summary>Starts a game sequence on the actor (Abilities.TryPlaySequence with SequenceOptions.Default, a
    /// SequenceCostEvent first for an actor that is not a player): true when it started. Tick thread, between steps.</summary>
    internal static Func<EntityId, Guid, bool>? Sequence;

    /// <summary>Casts a registered ability as the actor (Abilities.Cast): null when it was cast, else why not. Tick thread.</summary>
    internal static Func<EntityId, string, string?>? Ability;

    /// <summary>The actor's current action sequence (its id, 0 for none, and its trigger time), or null when it has no
    /// Actor. Tick thread.</summary>
    internal static Func<EntityId, (uint Sequence, long TriggerTime)?>? Running;
}
