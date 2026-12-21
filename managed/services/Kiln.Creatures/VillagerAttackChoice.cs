// SPDX-License-Identifier: MIT
// Villager attack choices (since 0.2.0-dev.33.3, ask S2: alicerce's companions): a mod picks what a fighting villager does for
// each attack: the brain's own attack (his style's moves), a game sequence, a registered ability, or something the mod starts
// itself. The game's brain still decides when (range, cooldowns, his Ranger/Mage distance, VillagerFightRange); Kiln asks
// when the brain wants to start one, through kiln.creatures' attack pick on his arsenal (the game's selection answers "none
// yet" until the answer is in: docs/re/npc-internals.md 4.4), and holds the brain's own attacks while the chosen one runs.
// Runtime: VillagerAttackChoices.cs. Usage: docs/kiln/services/villager-combat.md "Choosing each attack".
namespace Kiln;

/// <summary>What <see cref="VillagerAttackChoice"/> starts.</summary>
public enum VillagerAttackChoiceKind
{
    /// <summary>The brain's own attack: one of his style's moves, as the game picks it.</summary>
    Default = 0,
    /// <summary>A game sequence (<see cref="VillagerAttackChoice.SequenceId"/>), started as
    /// <c>Abilities.TryPlaySequence(villager, sequence, SequenceOptions.Default)</c> would.</summary>
    Sequence = 1,
    /// <summary>A registered ability (<see cref="VillagerAttackChoice.AbilityId"/>), cast as <c>Abilities.Cast(villager, id)</c>
    /// would.</summary>
    Ability = 2,
    /// <summary>Nothing from Kiln: the chooser started the attack itself (or none), and the brain starts none for
    /// <see cref="VillagerAttackChoice.Hold"/>.</summary>
    Handled = 3,
}

/// <summary>What a fighting villager does for one attack: the answer of a <see cref="VillagerAttackChooser"/>. Since
/// 0.2.0-dev.33.3.</summary>
public sealed record VillagerAttackChoice
{
    /// <summary>The longest a chosen sequence or ability holds the brain's own attacks: Kiln's watchdog for one whose end it
    /// cannot see. A <see cref="Handled"/> hold is the mod's own length and has no such limit.</summary>
    public static readonly TimeSpan MaxHold = TimeSpan.FromSeconds(10);

    private VillagerAttackChoice(VillagerAttackChoiceKind kind, Guid sequence, string? ability, TimeSpan hold)
    {
        Kind = kind;
        SequenceId = sequence;
        AbilityId = ability;
        Hold = hold;
    }

    /// <summary>What it starts.</summary>
    public VillagerAttackChoiceKind Kind { get; }

    /// <summary>The game sequence (its ActorSequenceResource GUID) of a <see cref="VillagerAttackChoiceKind.Sequence"/>
    /// choice; empty otherwise.</summary>
    public Guid SequenceId { get; }

    /// <summary>The registered ability's id of an <see cref="VillagerAttackChoiceKind.Ability"/> choice; null otherwise.</summary>
    public string? AbilityId { get; }

    /// <summary>How long the brain starts no attack of its own after a <see cref="VillagerAttackChoiceKind.Handled"/> choice;
    /// zero otherwise (a sequence or an ability holds the brain while it runs).</summary>
    public TimeSpan Hold { get; }

    /// <summary>The choice in words, for logs and pickers; never null or empty.</summary>
    public string DisplayName => Kind switch
    {
        VillagerAttackChoiceKind.Sequence => "Sequence " + VillagerAttackChoices.SequenceName(SequenceId),
        VillagerAttackChoiceKind.Ability => "Ability " + AbilityId,
        VillagerAttackChoiceKind.Handled => $"Handled by the mod ({Hold.TotalSeconds:0.##} s)",
        _ => "His own attack",
    };

    /// <summary>The brain's own attack, one of his style's moves (also what a chooser's null means).</summary>
    public static VillagerAttackChoice Default { get; } = new(VillagerAttackChoiceKind.Default, Guid.Empty, null, TimeSpan.Zero);

    /// <summary>Starts a game sequence on him, as <c>Abilities.TryPlaySequence(villager, sequence, SequenceOptions.Default)</c>
    /// does: the sequence guard, and a <c>SequenceCostEvent</c> first, where a mod pays its cost or gives him the items a bow
    /// shot needs (<c>SequenceOptions.UsedItem</c>, <c>Ammunition</c>). A refused or failed start skips this attack.</summary>
    /// <exception cref="ArgumentException">An empty GUID.</exception>
    public static VillagerAttackChoice Sequence(Guid sequence) =>
        sequence == Guid.Empty
            ? throw new ArgumentException("a sequence GUID", nameof(sequence))
            : new(VillagerAttackChoiceKind.Sequence, sequence, null, TimeSpan.Zero);

    /// <summary>Casts a registered ability as him, as <c>Abilities.Cast(villager, id)</c> does (its cooldown, cost and
    /// <c>AbilityCastEvent</c>). A refused cast skips this attack.</summary>
    /// <exception cref="ArgumentException">A null or blank id.</exception>
    public static VillagerAttackChoice Ability(string id) =>
        string.IsNullOrWhiteSpace(id)
            ? throw new ArgumentException("an ability id", nameof(id))
            : new(VillagerAttackChoiceKind.Ability, Guid.Empty, id, TimeSpan.Zero);

    /// <summary>The chooser started the attack itself (<c>Abilities.TryPlaySequence</c> with his bow and arrows, its own
    /// damage, a long channel) or chose none: the brain starts no attack of its own for <paramref name="hold"/> (any length),
    /// then asks again. The hold ends early when his fight ends, or when this chooser is disposed or its mod unloads.</summary>
    /// <exception cref="ArgumentOutOfRangeException">A hold below zero.</exception>
    public static VillagerAttackChoice Handled(TimeSpan hold) =>
        hold < TimeSpan.Zero
            ? throw new ArgumentOutOfRangeException(nameof(hold), hold, "a hold of zero or more")
            : new(VillagerAttackChoiceKind.Handled, Guid.Empty, null, hold);
}

/// <summary>A fighting villager's brain wants to start an attack: what a <see cref="VillagerAttackChooser"/> is asked about.
/// Since 0.2.0-dev.33.3.</summary>
/// <param name="Fight">His fight now: the villager, his order, the brain's target, his health, his style, the mod that gave
/// the order.</param>
public sealed record VillagerAttackAsk(VillagerCombatSnapshot Fight)
{
    /// <summary>The villager's name players see; never null or empty.</summary>
    public string DisplayName => VillagerAttackChoices.NameOf(Fight.Villager.Entity);

    /// <summary>The fight order this ask was made under (VillagerFights' OrderGeneration: every Fight or Order makes a new
    /// one, even with the same order object); null for an ask Kiln did not make.</summary>
    internal object? Generation { get; init; }
}

/// <summary>Decides what a fighting villager does for this attack. Server (the host of a hosted world), tick thread,
/// between steps; called once per attack the brain wants to start, so keep it cheap. Null means
/// <see cref="VillagerAttackChoice.Default"/>.</summary>
public delegate VillagerAttackChoice? VillagerAttackChooser(VillagerAttackAsk ask);

/// <summary>Attack choices for fighting villagers (<see cref="VillagerCombat.Fight"/>): a mod picks what a villager does for
/// each attack his brain starts, a game sequence, a registered ability or the brain's own move. Since 0.2.0-dev.33.3.</summary>
/// <remarks>
/// <para>The brain keeps deciding when to attack (his target, range, cooldowns, <see cref="VillagerFightRange"/>); Kiln asks
/// the choosers when it wants to start one and, for a sequence or an ability, holds the brain's own attacks while that runs
/// (at most <see cref="VillagerAttackChoice.MaxHold"/>), then asks again at the next attack. A choice that cannot start
/// (the sequence guard, a cost refused in <c>SequenceCostEvent</c>, an ability on cooldown) skips that attack: nothing
/// half-started, the brain asks again shortly.</para>
/// <para>Order: the choosers of the mod that gave the villager his order first, then every other in the order they were
/// added; the first answer other than <see cref="VillagerAttackChoice.Default"/> wins and later ones are not asked. A
/// chooser that throws counts as Default (logged once). No chooser, or every one Default: the brain's own attack.</para>
/// <para>An ask belongs to the order the villager had when it was made. A chooser, or a <c>SequenceCostEvent</c> or
/// <c>AbilityCastEvent</c> handler of the choice, that changes his order (<see cref="VillagerCombat.Fight"/> or
/// <see cref="VillagerCombat.Order"/>, even with the same order, or <see cref="VillagerCombat.Stand"/>) ends that ask: the
/// later choosers are not asked, a choice that did not start is dropped, and his brain's next attack asks again under the
/// order he has then. A sequence or ability that did start runs on, held as usual.</para>
/// <para>Server side: it runs where the villager's brain runs, the dedicated server or the host of a hosted world, never on a
/// joined client. Kiln asks only while a chooser is registered, and only for villagers fighting with a style Kiln gave him;
/// with none registered his fight is as before. The first attacks of a new fight can be the brain's own (Kiln looks at
/// new fights twice a second).</para>
/// </remarks>
/// <example>
/// <code>
/// VillagerAttacks.Choose(ask =>
///     ask.Fight.Villager.Entity == archer
///         ? VillagerAttackChoice.Sequence(BowShot)   // items for it: a SequenceCostEvent handler sets Options.UsedItem/Ammunition
///         : null);                                    // everyone else: his own moves
/// </code>
/// </example>
public static class VillagerAttacks
{
    /// <summary>Adds a chooser; dispose the result to take it off (it also goes when the calling mod unloads). Any thread.</summary>
    /// <exception cref="ArgumentNullException">No chooser.</exception>
    public static IDisposable Choose(VillagerAttackChooser chooser)
    {
        ArgumentNullException.ThrowIfNull(chooser);
        // a late call (code of a mod that unloaded): a registration that was never listed
        if (!ModContext.TryCaller("VillagerAttacks.Choose", out var mod)) return new VillagerAttackChoices.Reg { Fn = chooser, Gone = true };
        return VillagerAttackChoices.Add(chooser, mod);
    }

    /// <summary>How many choosers are registered now.</summary>
    public static int Count => VillagerAttackChoices.Count;
}
