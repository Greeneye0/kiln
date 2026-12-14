// SPDX-License-Identifier: MIT
// Villager attack choices (since 0.2.0-dev.33.3, ask S2): how a choice of VillagerAttacks.Choose starts. Kiln.Creatures asks the
// mods; a game sequence or a registered ability is started here, through the public calls a mod would make itself:
// Abilities.TryPlaySequence (its guard, the item checks and SequenceCostEvent for the villager's costs: S3) and
// Abilities.Cast (its checks, AbilityCastEvent for the cost). Installed at Kiln.Abilities' start (AbilitiesStartup).
namespace Kiln;

internal static class VillagerAttackChoicePlays
{
    /// <summary>Fills <see cref="AttackChoicePlays"/> (once; a seam a test set is kept).</summary>
    internal static void Install()
    {
        AttackChoicePlays.Sequence ??= static (actor, sequence) =>
            Abilities.TryPlaySequence(actor, sequence, SequenceOptions.Default) == SequencePlayResult.Started;
        AttackChoicePlays.Ability ??= static (actor, id) =>
            Abilities.Cast(actor, id) is { Ok: false } r ? r.Reason ?? "refused" : null;
        AttackChoicePlays.Running ??= static actor =>
            Abilities.SequenceOf(actor) is { } s ? (s.Sequence, s.TriggerTime) : null;
    }
}
