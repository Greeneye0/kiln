// SPDX-License-Identifier: MIT
// Build.TryRemoveProp and BuildOptions.KeepFilledContainers (since 0.2.0-dev.32.18): a removal that says why it did not
// happen, and a switch that never destroys items with a prop. The items check reads the prop's inventory on the tick, right
// before the game destroys the prop, so nothing can come between the check and the removal (a mod that checks first and
// removes later leaves room for a player, a handler or the game to fill it). Kiln.Items is read through JournalItems.IO,
// the seam Build's history already uses (tests replace it).
namespace Kiln;

/// <summary>Why <see cref="Build.TryRemoveProp"/> did not remove a prop. Since 0.2.0-dev.32.18.</summary>
public enum PropRemoveRefusal
{
    /// <summary>The prop was removed.</summary>
    None = 0,
    /// <summary>No entity has that id (it is gone already). An entity that exists but is not a prop kiln.build removes (a
    /// creature, a villager) is not a refusal: <see cref="Build.TryRemoveProp"/> throws, as <see cref="Build.RemoveProp"/>
    /// does.</summary>
    NotFound = 1,
    /// <summary>A <see cref="BuildEditingEvent"/> handler canceled the removal.</summary>
    Canceled = 2,
    /// <summary><see cref="BuildOptions.KeepFilledContainers"/>: the prop's inventory holds items, so it was left where it
    /// is (<see cref="PropRemoveResult.FilledSlots"/> says how many slots).</summary>
    HoldsItems = 3,
    /// <summary><see cref="BuildOptions.KeepFilledContainers"/>: what the prop's inventory holds could not be read (the
    /// capability <c>kiln.items</c> is off, or the game has not set the inventory up yet, as for a prop placed this tick),
    /// so it was left where it is. A prop with no inventory on either the template or the live piece can still be removed.</summary>
    ItemsUnreadable = 4,
    /// <summary><see cref="BuildFlags.RespectZones"/>: a protection zone denies the actor breaking there, or the zones could
    /// not be checked (<see cref="PropRemoveResult.Zone"/>), so the prop was left where it is. Since 1.0.</summary>
    Zone = 5,
}

/// <summary>What <see cref="Build.TryRemoveProp"/> did. Since 0.2.0-dev.32.18.</summary>
/// <param name="Entity">The entity that was asked for.</param>
/// <param name="Refusal">Why the prop is still there; <see cref="PropRemoveRefusal.None"/> when it was removed.</param>
/// <param name="Prop">The prop as it was read right before the removal (removed or left); null with
/// <see cref="PropRemoveRefusal.NotFound"/> when no prop had the id.</param>
/// <param name="FilledSlots">With <see cref="PropRemoveRefusal.HoldsItems"/>: how many of the prop's inventory slots held
/// items; otherwise 0.</param>
public sealed record PropRemoveResult(EntityId Entity, PropRemoveRefusal Refusal, PlacedProp? Prop, int FilledSlots) : IKilnResult
{
    // why the inventory could not be read (ItemsUnreadable), for Reason
    internal string? Why { get; init; }

    /// <summary>With <see cref="PropRemoveRefusal.Zone"/>: the denying zone, <see cref="uint.MaxValue"/> when the zones
    /// could not be checked; otherwise 0. Since 1.0.</summary>
    public uint Zone { get; init; }

    /// <summary>The prop was removed (<see cref="Refusal"/> is <see cref="PropRemoveRefusal.None"/>).</summary>
    public bool Ok => Refusal == PropRemoveRefusal.None;

    /// <summary>Why the prop was not removed, in words (<see cref="Refusal"/> is the code); null when <see cref="Ok"/>.</summary>
    public string? Reason => Refusal switch
    {
        PropRemoveRefusal.None => null,
        PropRemoveRefusal.NotFound => $"no prop has the entity id {Entity.Value} (gone already)",
        PropRemoveRefusal.Canceled => "a BuildEditingEvent handler canceled the removal",
        PropRemoveRefusal.HoldsItems =>
            $"{DisplayName} holds items ({FilledSlots} {(FilledSlots == 1 ? "slot" : "slots")}), so it was left where it is (BuildOptions.KeepFilledContainers)",
        PropRemoveRefusal.ItemsUnreadable =>
            $"what {DisplayName} holds could not be read ({Why ?? "unknown"}), so it was left where it is (BuildOptions.KeepFilledContainers)",
        PropRemoveRefusal.Zone when Zone == uint.MaxValue =>
            $"the protection zones there could not be checked, so {DisplayName} was left where it is",
        PropRemoveRefusal.Zone => $"a protection zone denies removing {DisplayName} (zone {Zone})",
        _ => Refusal.ToString(),
    };

    /// <summary>What players call the prop, never null or empty: <see cref="PlacedProp.DisplayName"/> of
    /// <see cref="Prop"/>, else a name made from the entity id ("Entity 0000002a").</summary>
    /// <remarks>Any thread.</remarks>
    public string DisplayName => Prop?.DisplayName ?? $"Entity {Entity.Value:x8}";
}

public static partial class Build
{
    /// <summary>Removes a prop as <see cref="RemoveProp"/> does, and says why when it does not: no such prop, a
    /// <see cref="BuildEditingEvent"/> handler canceled it, <see cref="BuildOptions.KeepFilledContainers"/> left a prop
    /// that holds items (or whose items could not be read), or (since 1.0) <see cref="BuildFlags.RespectZones"/> refused it.
    /// <see cref="RemoveProp"/> answers the same call with <see cref="PropRemoveResult.Ok"/>. Since
    /// 0.2.0-dev.32.18.</summary>
    /// <remarks>With <see cref="BuildOptions.KeepFilledContainers"/> an inventory the game has not set up yet always stays
    /// (<see cref="PropRemoveRefusal.ItemsUnreadable"/>; fail closed, so no items are ever destroyed), although the journal
    /// records nothing for one.</remarks>
    /// <param name="entity">The prop (any static entity; never creatures, villagers or players).</param>
    /// <param name="options">Journal, transaction, actor, label and <see cref="BuildOptions.KeepFilledContainers"/>, as for
    /// <see cref="RemoveProp"/>.</param>
    /// <returns>What happened; never null.</returns>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    /// <exception cref="ArgumentException">The options name a transaction they cannot join, or the entity is a creature or a
    /// villager, which kiln.build never removes (as for <see cref="RemoveProp"/>).</exception>
    /// <exception cref="BuildException">kiln.build could not remove it (the world is not running, or a zone or base refused
    /// it), as for <see cref="RemoveProp"/>.</exception>
    [TickThreadOnly]
    [RequiresCapability("kiln.build")]
    public static PropRemoveResult TryRemoveProp(EntityId entity, BuildOptions? options = null)
    {
        Ensure("Build.RemoveProp");
        return RemovePropChecked(entity, options ?? BuildOptions.Default);
    }

    // RemoveProp and TryRemoveProp. The order is RemoveProp's before 0.2.0-dev.32.18: the prop, the editing event, the
    // journal entry, the removal. The items check (KeepFilledContainers) comes last, right before the game's destroy.
    internal static PropRemoveResult RemovePropChecked(EntityId entity, BuildOptions o)
    {
        var info = Prop(entity);
        if (info is null) return new(entity, PropRemoveRefusal.NotFound, null, 0);
        var box = new CellBox(CellOf(info.Position).X, CellOf(info.Position).Y, CellOf(info.Position).Z, 1, 1, 1);
        if (!Editing(BuildEditKind.RemoveProp, box, o)) return new(entity, PropRemoveRefusal.Canceled, info, 0);
        // RespectZones (since 1.0): asked for what a player's own dismantling is checked for, after the editing event, as the
        // other edits' zone checks come after it
        if ((o.Flags & BuildFlags.RespectZones) != 0 && ZoneOfProps(o.Actor, [info.Position], GameplayActions.Break) is var zone and not 0)
            return new(entity, PropRemoveRefusal.Zone, info, 0) { Zone = zone };
        var entry = o.Journal ? Journal.Begin(BuildEditKind.RemoveProp, o) : null;
        if (o.KeepFilledContainers && KeptFilled(info) is { } kept) return kept;
        try
        {
            if (!RemovePropCore(info, entry)) return new(entity, PropRemoveRefusal.NotFound, info, 0);
        }
        catch (BuildException) when (Prop(entity) is null) { Removed(); throw; }  // gone although the answer was an error (since 1.0)
        Removed();
        return new(entity, PropRemoveRefusal.None, info, 0);

        void Removed()
        {
            Finish(BuildEditKind.RemoveProp, box, o, null, entry);
            JournalStates.Removed(entity, o.Transaction);  // an open transaction that placed it forgets it (since 0.2.0-dev.32.17)
        }
    }

    // KeepFilledContainers (since 0.2.0-dev.32.18): the refusal for a prop whose inventory holds items or cannot be read, or
    // null when it may go (it has no inventory, or every slot is empty). "Has an inventory" is the journal's own rule
    // (JournalItems.Snapshot): on a failed read both the template and the live piece must be known to have no inventory.
    // An inventory the game has not set up yet cannot
    // be told empty (its slots are not meaningful until then), so it is kept as unreadable.
    internal static PropRemoveResult? KeptFilled(PlacedProp p)
    {
        InventoryContents? c;
        try { c = JournalItems.IO.Read(p.Entity); }
        catch (Exception e) when (e is NotSupportedException or InvalidOperationException)
        {
            if (JournalItems.NoInventory(p)) return null;
            return new(p.Entity, PropRemoveRefusal.ItemsUnreadable, p, 0) { Why = e.Message };
        }
        if (c is null) return null;
        if (!c.Initialized)
            return new(p.Entity, PropRemoveRefusal.ItemsUnreadable, p, 0) { Why = "its inventory is not set up yet; try again on a later tick" };
        var filled = c.UsedSlots;
        return filled > 0 ? new PropRemoveResult(p.Entity, PropRemoveRefusal.HoldsItems, p, filled) : null;
    }
}
