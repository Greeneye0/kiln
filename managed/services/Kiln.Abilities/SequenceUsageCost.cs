// SPDX-License-Identifier: MIT
// A sequence's usage cost for actors that are not players (since 0.2.0-dev.33, ask S: alicerce's companions). A player's
// own use pays from his items and attributes the game's way; a villager or creature Kiln plays a sequence on has no such
// rules: with no cost item the game's cost payer pays nothing (0x40d00), and the items a shot consumes are the ones the
// caller gave (SequenceOptions.UsedItem/Ammunition, from the actor's own inventory). SequenceCostEvent is where a mod pays
// from a source it chooses, swaps the items, or refuses: a refusal plays nothing and changes nothing. Kiln never picks an
// inventory or a slot; with no handler the options play as given. Registered abilities pay through AbilityCastEvent.
// Usage: docs/kiln/services/abilities.md "Costs for villagers and creatures".
namespace Kiln;

/// <summary>A sequence is about to play on an actor that is not a player (a villager, an NPC, a creature) through
/// <see cref="Abilities.PlaySequence(EntityId, Guid, SequenceOptions)"/> or <see cref="Abilities.TryPlaySequence"/>,
/// nothing checked against its inventory yet and nothing paid: where a mod pays the sequence's cost from a source it
/// chooses, or refuses it. Since 0.2.0-dev.33.</summary>
/// <remarks>
/// <para>Posted on the tick thread, before every such play (a mod's own call, an attack Kiln plays for an attack-choice
/// handler), only while the event has subscribers; handlers run in <see cref="Events"/>' order (priority, then subscription
/// order) and each sees the options the previous one left. Not posted for players, nor for a registered ability's cast
/// sequence: <see cref="AbilityCastEvent"/> settles a cast's cost.</para>
/// <para>A handler may pay from anywhere it likes (an item it takes from a chest, its own mana pool) and set
/// <see cref="Options"/> to match: another of the actor's own slots as <see cref="SequenceOptions.Ammunition"/> (an arrow
/// it moved there), <see cref="SequenceOptions.UsedItemPaysCost"/> off when it paid the item's costs itself. The options
/// it leaves are checked as a caller's are: refused options play nothing (<see cref="SequencePlayResult.Refused"/>, the
/// reason in kiln.log). <see cref="CancelableEvent.Cancel"/>: the cost is refused, the sequence does not play and nothing
/// changed (<see cref="SequencePlayResult.CostRefused"/>; an attack is skipped).</para>
/// <para>No handler, or none that changes anything: the options as the caller gave them, the game's own costs: the shot
/// takes one of <see cref="SequenceOptions.Ammunition"/> (else the consumed used item), and PayUsageCost events pay the
/// used item's costs from the actor's attributes with <see cref="SequenceOptions.UsedItemPaysCost"/>, nothing
/// without.</para>
/// </remarks>
[ServerOnly]
public sealed class SequenceCostEvent : CancelableEvent, IEntityEvent
{
    private SequenceOptions _options;
    private string? _name;

    internal SequenceCostEvent(EntityId actor, Guid sequence, bool consumes, bool paysUsageCost, SequenceOptions options)
    {
        Actor = actor;
        Sequence = sequence;
        Consumes = consumes;
        PaysUsageCost = paysUsageCost;
        _options = options;
    }

    /// <summary>The actor the sequence plays on (not a player).</summary>
    public EntityId Actor { get; }

    /// <summary>The sequence (its ActorSequenceResource GUID).</summary>
    public Guid Sequence { get; }

    /// <summary>The sequence's name players would read: its readable debug name (<see cref="DisplayNames.FromDebugName"/>),
    /// else the GUID; never null or empty.</summary>
    public string DisplayName => _name ??= SequenceCost.NameOf(Sequence);

    /// <summary>True when an event of the sequence consumes an item (a shot's spawn takes one of the ammunition, else the
    /// used item), as kiln.gamedata has it now.</summary>
    public bool Consumes { get; }

    /// <summary>True when a PayUsageCost event of the sequence consumes its cost item (the item used up, as a repair kit
    /// is), as kiln.gamedata has it now.</summary>
    public bool PaysUsageCost { get; }

    /// <summary>Whether the event is about <paramref name="entity"/>: the actor (subscribe with
    /// <see cref="EventFilter.Entities"/> to see only your own villagers).</summary>
    public bool Involves(EntityId entity) => entity == Actor;

    /// <summary>The options the sequence will play with: the caller's, as earlier handlers left them. A handler may set
    /// others (checked again afterwards).</summary>
    /// <exception cref="ArgumentNullException">Null.</exception>
    public SequenceOptions Options
    {
        get => _options;
        set => _options = value ?? throw new ArgumentNullException(nameof(value));
    }
}

public static partial class Abilities
{
    /// <summary>The options after <see cref="SequenceCostEvent"/>'s handlers; null when one refused the cost. The event
    /// only while subscribed and only for an actor that is not a player (<paramref name="isPlayer"/>).</summary>
    internal static SequenceOptions? AfterCost(EntityId actor, Guid sequence, bool consumes, SequenceOptions o,
        Func<EntityId, bool> isPlayer, Func<Guid, bool> pays)
    {
        if (!Events.HasSubscribers<SequenceCostEvent>() || isPlayer(actor)) return o;
        var ev = Events.Post(new SequenceCostEvent(actor, sequence, consumes, pays(sequence), o));
        return ev.Canceled ? null : ev.Options;
    }
}

/// <summary>SequenceCostEvent's seams.</summary>
internal static class SequenceCost
{
    /// <summary>True for a player in game. An actor Kiln cannot tell about (kiln.players unavailable) counts as no
    /// player: the event comes, and its handlers see <see cref="SequenceCostEvent.Actor"/>.</summary>
    internal static Func<EntityId, bool> IsPlayer = static e =>
    {
        try
        {
            return Players.IsPlayer(e);
        }
        catch (KilnUnavailableException)
        {
            return false;
        }
    };

    /// <summary>True when a PayUsageCost event of the sequence consumes its cost item (SequenceGuard).</summary>
    internal static readonly Func<Guid, bool> Pays = static s => SequenceGuard.PayingEvent(s) is not null;

    /// <summary>A sequence's readable name: its first sub-sequence's debug name made readable, else the GUID.</summary>
    internal static string NameOf(Guid sequence)
    {
        try
        {
            if (Content.GameDataAvailable && Content.Status() is { Ready: true })
            {
                var all = Content.Sequences;
                for (var i = 0; i < all.Count; i++)
                    if (all[i].Guid == sequence && DisplayNames.FromDebugName(all[i].Name) is { Length: > 0 } name)
                        return name;
            }
        }
        catch (KilnUnavailableException)
        {
        }
        catch (InvalidOperationException)
        {
        }
        return sequence.ToString();
    }
}
