// SPDX-License-Identifier: MIT
namespace Kiln;

/// <summary>What a Kiln edit is.</summary>
public enum BuildEditKind
{
    /// <summary>Exact cells (<see cref="Build.Write(CellBox, ReadOnlySpan{Voxel}, BuildOptions?, ReadOnlySpan{bool})"/>).</summary>
    Write = 1,
    /// <summary>A <see cref="Build.Dig"/> shape edit.</summary>
    Dig,
    /// <summary>A <see cref="Build.Add"/> shape edit.</summary>
    Add,
    /// <summary>A <see cref="Build.Flatten"/> shape edit.</summary>
    Flatten,
    /// <summary>A <see cref="Build.Smooth"/> shape edit.</summary>
    Smooth,
    /// <summary>A <see cref="Build.Paint"/> shape edit.</summary>
    Paint,
    /// <summary>A <see cref="Build.Replace"/> shape edit.</summary>
    Replace,
    /// <summary>A schematic paste (cells and props).</summary>
    Paste,
    /// <summary>One prop placed.</summary>
    PlaceProp,
    /// <summary>One prop removed.</summary>
    RemoveProp,
    /// <summary>A journal entry reverted.</summary>
    Undo,
    /// <summary>A group of edits. Since 0.2.0-dev.32.16.</summary>
    Transaction,
    /// <summary>A reverted edit reapplied. Since 0.2.0-dev.32.16.</summary>
    Redo,
    /// <summary>A simulated-water edit. Since 0.2.0-dev.32.17.</summary>
    Water,
    /// <summary>Per-entity state another Kiln service keeps, recorded on its own (a loot chest's policy:
    /// <c>LootChests.SetPolicy</c>/<c>ClearPolicy</c> with no transaction), and the <see cref="BuildEditEvent.Kind"/> each
    /// recorded state edit posts. Since 0.2.0-dev.32.17.</summary>
    State = 15,
}

/// <summary>Posted before a Kiln edit (managed API, schematics, commands) changes the world. Cancel it to stop the
/// edit: the call then returns a result with <see cref="BuildRefusal.Canceled"/>.</summary>
/// <remarks>Tick thread, inside the call that edits (before any cell or prop changes). Handlers may read
/// <see cref="Box"/> and <see cref="Actor"/>; changing them has no effect. Player edits made with the game's build
/// hammer are <c>BuildEvent</c>s of Kiln.Gameplay, not this.</remarks>
public sealed class BuildEditingEvent : CancelableEvent
{
    internal BuildEditingEvent(BuildEditKind kind, CellBox box, EntityId actor, string origin, string? label)
    {
        Kind = kind;
        Box = box;
        Actor = actor;
        Origin = origin;
        Label = label;
    }

    /// <summary>What kind of edit is about to run.</summary>
    public BuildEditKind Kind { get; }

    /// <summary>The cells the edit may change (props: the cell of the prop's position).</summary>
    public CellBox Box { get; }

    /// <summary>The player the edit is for, or none (Kiln itself).</summary>
    public EntityId Actor { get; }

    /// <summary>The mod that asked for it.</summary>
    public string Origin { get; }

    /// <summary>The label of the edit (<see cref="BuildOptions.Label"/>); null when it has none.</summary>
    public string? Label { get; }
}

/// <summary>Posted after a Kiln edit changed the world (or was refused by the world: zone, base, not loaded; or
/// <see cref="Build.WriteIfUnchanged"/> found the cells changed).</summary>
/// <remarks>Tick thread, right after the edit, before the call returns. Read-only. An undo or redo posts one for each run
/// that wrote something, also one that stopped partway (since 1.0; before, only at the end).</remarks>
public sealed class BuildEditEvent : KilnEvent
{
    private readonly bool _historyChanged;
    internal BuildEditEvent(BuildEditKind kind, CellBox box, EntityId actor, string origin, string? label, BuildResult? result,
        IReadOnlyList<EntityId> propsPlaced, IReadOnlyList<EntityId> propsRemoved, long journalId, bool historyChanged = false)
    {
        Kind = kind;
        Box = box;
        Actor = actor;
        Origin = origin;
        Label = label;
        Result = result;
        PropsPlaced = propsPlaced;
        PropsRemoved = propsRemoved;
        JournalId = journalId;
        _historyChanged = historyChanged;
    }

    /// <summary>What kind of edit it was.</summary>
    public BuildEditKind Kind { get; }

    /// <summary>The cells the edit covered (props: the cell of the prop's position). Since 1.0 an undo's or redo's is the
    /// box round everything that run of it wrote, cells, water and props (before, the first patch of cells alone).</summary>
    public CellBox Box { get; }

    /// <summary>The player the edit was for, or none (Kiln itself).</summary>
    public EntityId Actor { get; }

    /// <summary>The mod that asked for it.</summary>
    public string Origin { get; }

    /// <summary>The label of the edit (<see cref="BuildOptions.Label"/>); null when it has none.</summary>
    public string? Label { get; }

    /// <summary>The voxel part (null for prop-only edits). Since 1.0 also for an undo or a redo that changed cells: that
    /// run's own (before, always null for those).</summary>
    public BuildResult? Result { get; }

    /// <summary>The props the edit placed. They are taken from the journal entry, so the list is empty when the edit was not
    /// journaled (<see cref="BuildOptions.Journal"/> false). For an undo or a redo: the props it put back, by their new
    /// ids (since 0.2.0-dev.32.18; before, an undo listed none).</summary>
    public IReadOnlyList<EntityId> PropsPlaced { get; }

    /// <summary>The props the edit removed. Like <see cref="PropsPlaced"/> it is empty when the edit was not journaled. For
    /// an undo or a redo: the props it actually removed, by the id each had then, so a prop an earlier undo or redo put
    /// back is listed under the id it came back as (since 0.2.0-dev.32.18; before, an undo listed the ids its entry had
    /// placed, also those of props it did not remove).</summary>
    public IReadOnlyList<EntityId> PropsRemoved { get; }

    /// <summary>The journal entry (0 = not journaled).</summary>
    public long JournalId { get; }

    /// <summary>For <see cref="BuildEditKind.Undo"/> and <see cref="BuildEditKind.Redo"/>, the history entry that was
    /// undone or redone (<see cref="JournalInfo.Id"/>, <see cref="UndoResult.Id"/>); 0 for every other kind. Such an event's
    /// <see cref="JournalId"/> stays 0, which keeps "not 0" meaning a new entry. A run that stopped partway posts its own
    /// event: the entry is then still in <see cref="Build.History"/> (an undo) or <see cref="Build.RedoHistory"/> (a redo);
    /// after one that finished it is no longer there. Since 1.0.</summary>
    public long ReversedId { get; internal init; }

    /// <summary>True when cells changed (<see cref="BuildResult.Changed"/>), the edit placed or removed props, or (kind
    /// <see cref="BuildEditKind.State"/>, since 0.2.0-dev.32.17) it changed another service's state. Since 1.0 true for every
    /// undo or redo that wrote something (before, an undo of cells or water alone read false).</summary>
    public bool Changed => _historyChanged || (Result?.Changed ?? false) || PropsPlaced.Count > 0 || PropsRemoved.Count > 0;
}
