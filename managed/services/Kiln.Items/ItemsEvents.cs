// SPDX-License-Identifier: MIT
// Kiln.Items on the event bus: ItemsGivenEvent, ItemsTakenEvent, the gear events (docs/kiln/events.md).
namespace Kiln;

/// <summary>Base of <see cref="ItemsGivenEvent"/> and <see cref="ItemsTakenEvent"/>: a Kiln.Items transaction
/// finished with something moved (Done or Partial, not a dry run). Posted on the tick thread when the transaction
/// completes (Pre of the step after it ran), before the caller's task continues. Not cancelable (it already
/// happened). Items players move themselves do not raise it.</summary>
public abstract class ItemsTransactionEvent : KilnEvent
{
    private protected ItemsTransactionEvent(ItemsResult result, string origin)
    {
        Result = result;
        Origin = origin;
    }

    /// <summary>The result of the transaction.</summary>
    public ItemsResult Result { get; }

    /// <summary>The inventory owner (player, chest, NPC).</summary>
    public EntityId Target => Result.Entity;

    /// <summary>The item that was given or taken.</summary>
    public ItemId Item => Result.Item;

    /// <summary>How many were given / taken.</summary>
    public int Count => Result.Done;

    /// <summary>Id of the mod that asked ("kiln" outside mod code).</summary>
    public string Origin { get; }

    /// <summary>The item from the catalog (null when unknown).</summary>
    public ItemInfo? Info => Items.Get(Item);
}

/// <summary>Kiln.Items gave items (see <see cref="ItemsTransactionEvent"/>).</summary>
public sealed class ItemsGivenEvent : ItemsTransactionEvent
{
    internal ItemsGivenEvent(ItemsResult result, string origin) : base(result, origin) { }
    /// <summary>The count, the item, the receiver and the mod, for logs.</summary>
    public override string ToString() => $"given {Count} x {Item} to {Target} by {Origin}";
}

/// <summary>Kiln.Items took items (see <see cref="ItemsTransactionEvent"/>).</summary>
public sealed class ItemsTakenEvent : ItemsTransactionEvent
{
    internal ItemsTakenEvent(ItemsResult result, string origin) : base(result, origin) { }
    /// <summary>The count, the item, the owner and the mod, for logs.</summary>
    public override string ToString() => $"taken {Count} x {Item} from {Target} by {Origin}";
}

/// <summary>Base of the gear events. On the tick thread, Kiln posts individual perk changes once confirmed and
/// saved. It posts changes from <see cref="Items.SetRarity"/>, <see cref="Items.SetEnhancements"/>,
/// <see cref="Items.SetLevel"/> and upgrades when their result arrives in the step after the write. The gear watch
/// reports the game's changes as it sees them, reading one player's inventory per step while there are subscribers.
/// A handler that changes the same item again gets its own event in a later step. Changes have already taken effect
/// and cannot be cancelled. Capability <c>items.gear.read</c>.</summary>
[ServerOnly]
public abstract class GearEvent : KilnEvent
{
    private protected GearEvent(GearState before, GearState after, GearChangeSource source, string origin)
    {
        Before = before;
        After = after;
        Source = source;
        Origin = origin;
    }

    /// <summary>The item.</summary>
    public ItemInstanceRef Item => After.Item;

    /// <summary>The item before the change.</summary>
    public GearState Before { get; }

    /// <summary>The item after it.</summary>
    public GearState After { get; }

    /// <summary>What made the change.</summary>
    public GearChangeSource Source { get; }

    /// <summary>Id of the mod that wrote it ("kiln" outside mod code; "game" for <see cref="GearChangeSource.Game"/>).</summary>
    public string Origin { get; }
}

/// <summary>An item's enhancement slots, unlocked enhancements, perk choices, level or repaired durability changed.
/// Posted before <see cref="GearRarityChangedEvent"/> and <see cref="GearEnhancedEvent"/> for the same change.</summary>
public sealed class GearChangedEvent : GearEvent
{
    internal GearChangedEvent(GearState before, GearState after, GearChangeSource source, string origin) : base(before, after, source, origin) { }

    /// <summary>What changed between <see cref="GearEvent.Before"/> and <see cref="GearEvent.After"/>.</summary>
    public GearChanges Changed => GearEvents.Diff(Before, After);

    /// <summary>The change in one line, for a log.</summary>
    public override string ToString() => $"gear changed ({Source} by {Origin}): {Before} -> {After}";
}

/// <summary>An item's rarity changed (its enhancement slots): see <see cref="GearEvent"/>. Also when the game's own
/// change was seen (<see cref="GearChangeSource.Game"/>).</summary>
public sealed class GearRarityChangedEvent : GearEvent
{
    internal GearRarityChangedEvent(GearState before, GearState after, GearChangeSource source, string origin) : base(before, after, source, origin) { }

    /// <summary>The rarity before.</summary>
    public ItemRarity From => Before.Rarity;

    /// <summary>The rarity now.</summary>
    public ItemRarity To => After.Rarity;

    /// <summary>The change in one line, for a log.</summary>
    public override string ToString() => $"gear rarity {From} -> {To} of {Item} ({Source} by {Origin})";
}

/// <summary>How many of an item's enhancements are unlocked changed: a player unlocked one at the workbench
/// (<see cref="GearChangeSource.Game"/>), <see cref="Items.SetEnhancements"/>, or a lower rarity took unlocked slots away
/// (see <see cref="GearEvent"/>).</summary>
public sealed class GearEnhancedEvent : GearEvent
{
    internal GearEnhancedEvent(GearState before, GearState after, GearChangeSource source, string origin) : base(before, after, source, origin) { }

    /// <summary>Unlocked before.</summary>
    public int From => Before.Unlocked;

    /// <summary>Unlocked now.</summary>
    public int To => After.Unlocked;

    /// <summary>The change in one line, for a log.</summary>
    public override string ToString() => $"gear enhancements {From} -> {To} of {Item} ({Source} by {Origin})";
}

/// <summary>Posts the gear events (one change-notice queue per kind, keyed by the item).</summary>
internal static class GearEvents
{
    internal static readonly ChangeNotices<GearChangedEvent, ItemInstanceRef> ChangedNotices = new("kiln.items gear");
    internal static readonly ChangeNotices<GearRarityChangedEvent, ItemInstanceRef> RarityNotices = new("kiln.items gear rarity");
    internal static readonly ChangeNotices<GearEnhancedEvent, ItemInstanceRef> EnhancedNotices = new("kiln.items gear enhancements");

    /// <summary>What differs between two reads of one item (pure).</summary>
    internal static GearChanges Diff(GearState before, GearState after)
    {
        var c = GearChanges.None;
        if (before.Enhancements != after.Enhancements || before.Unlocked != after.Unlocked) c |= GearChanges.Enhancements;
        if (before.Level != after.Level) c |= GearChanges.Level;
        if (before.ConfigOverrides is { } oldValues && after.ConfigOverrides is { } newValues &&
            !ConfigNative.Same(oldValues, newValues)) c |= GearChanges.Configs;
        for (int i = 0; i < Math.Min(before.Perks.Count, after.Perks.Count); ++i)
            if (before.Perks[i].PerkName != after.Perks[i].PerkName || before.Perks[i].IsOverridden != after.Perks[i].IsOverridden)
                c |= GearChanges.Perks;
        if (before.Durability != after.Durability) c |= GearChanges.Durability;
        return c;
    }

    /// <summary>Some events of these kinds have subscribers (the gear watch reads only then).</summary>
    internal static bool Wanted =>
        Events.HasSubscribers<GearChangedEvent>() || Events.HasSubscribers<GearRarityChangedEvent>() || Events.HasSubscribers<GearEnhancedEvent>();

    /// <summary>A change took (tick thread): its events, only for what changed. Never throws.</summary>
    internal static void Changed(ItemInstanceRef item, GearState before, GearState after, GearChangeSource source, string origin)
    {
        try
        {
            if (Diff(before, after) == GearChanges.None) return;
            var subject = item.Entity.Id;
            if (Events.HasSubscribers<GearChangedEvent>()) ChangedNotices.Post(item, new GearChangedEvent(before, after, source, origin), subject);
            if (before.Rarity != after.Rarity && Events.HasSubscribers<GearRarityChangedEvent>())
                RarityNotices.Post(item, new GearRarityChangedEvent(before, after, source, origin), subject);
            if (before.Unlocked != after.Unlocked && Events.HasSubscribers<GearEnhancedEvent>())
                EnhancedNotices.Post(item, new GearEnhancedEvent(before, after, source, origin), subject);
        }
        catch (Exception e)
        {
            Backend.Current.Log(0, LogLevel.Error, $"kiln.items: posting a gear event failed: {e.Message}");
        }
    }
}

internal static class ItemsEvents
{
    internal static void Completed(bool take, ItemsResult result, ModContext? mod)
    {
        if (!result.Succeeded || result.DryRun || result.Done <= 0) return;
        if (take ? !Events.HasSubscribers<ItemsTakenEvent>() : !Events.HasSubscribers<ItemsGivenEvent>()) return;
        var origin = mod?.Info.Id ?? "kiln";
        KilnEvent ev = take ? new ItemsTakenEvent(result, origin) : new ItemsGivenEvent(result, origin);
        try
        {
            if (Game.IsTickThread) Events.Post(ev);
            else Events.Enqueue(ev);
        }
        catch (Exception e)
        {
            Backend.Current.Log(0, LogLevel.Error, $"kiln.items: posting {ev.GetType().Name} failed: {e.Message}");
        }
    }
}
