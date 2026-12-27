// SPDX-License-Identifier: MIT
// Session-only, per-owner history. Reversals journal only what they actually changed, so redo never touches a conflict.
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Kiln;

/// <summary>One recorded edit.</summary>
/// <param name="Id">The entry's id.</param>
/// <param name="Owner">The mod id or the actor key returned by <see cref="Build.JournalOwner"/>.</param>
/// <param name="Label">The edit's label.</param>
/// <param name="Kind">The edit kind.</param>
/// <param name="At">When the edit started.</param>
/// <param name="Cells">Recorded cells.</param>
/// <param name="PropsPlaced">Placed props.</param>
/// <param name="PropsRemoved">Removed props.</param>
public sealed record JournalInfo(long Id, string Owner, string Label, BuildEditKind Kind, DateTimeOffset At, long Cells,
    int PropsPlaced, int PropsRemoved)
{
    /// <summary>The box round everything in <see cref="Boxes"/>, so it may cover ground the entry never touched; null when
    /// the entry has no place in the world. Since 1.0.</summary>
    public CellBox? Box { get; init; }
    /// <summary>Boxes that together cover everything the entry changes: the cells, the water and the cell of each prop, and
    /// little else. Cells it changes are never left out; nearby parts are joined, and there are at most 64 boxes, so a
    /// widely scattered entry's boxes cover some ground between its parts. Empty (never null) for an entry with no place in
    /// the world, such as another service's state alone. An undo's redo entry covers what the undo wrote. Since 1.0.</summary>
    public IReadOnlyList<CellBox> Boxes { get; init; } = [];
}

/// <summary>What an undo (or redo) restored. Complete is false for conflicts or unverified writes.</summary>
/// <param name="Id">The history entry id.</param>
/// <param name="Label">The original edit label.</param>
/// <param name="CellsRestored">Cells written back.</param>
/// <param name="CellsKept">Conflicting cells left alone.</param>
/// <param name="PropsRemoved">Props removed by this reversal.</param>
/// <param name="PropsRestored">Props restored by this reversal.</param>
/// <param name="Complete">All changes succeeded without conflicts. For water edits, live simulation flow can lose volume
/// while water moves or drains; any shortfall of at least 1% of recorded water or 1 full cell (or nothing restored of
/// recorded water) sets <see cref="Complete"/> to false. Check <see cref="WaterRestored"/>, <see cref="WaterMissing"/>,
/// <see cref="Refusal"/> and <see cref="Reason"/> rather than treating false as a failed undo.</param>
public sealed record UndoResult(long Id, string Label, long CellsRestored, long CellsKept, int PropsRemoved, int PropsRestored,
    bool Complete)
{
    /// <summary>Why <see cref="Complete"/> is false, in words (cells left alone, a prop that changed since, a prop put
    /// back without the scale it had: since 0.2.0-dev.32.17 only one that is not uniform, or one other than its
    /// template's own while <c>build.prop_scale</c> is off; since 0.2.0-dev.32.18 a removed container's items that could
    /// not be read or put back, or a container left alone because its items changed since); empty when complete. Never
    /// null. Since 0.2.0-dev.32.16.</summary>
    public string Reason { get; init; } = "";
    /// <summary>Full-cell volume restored (added or removed) by this reversal. Since 0.2.0-dev.32.17.</summary>
    public double WaterRestored { get; init; }
    /// <summary>Recorded full-cell volume that could not be restored after flow, drainage or a refusal. A shortfall under
    /// 1% of the water the edit recorded and under one cell still counts as <see cref="UndoResult.Complete"/>; any larger
    /// one, or nothing restored of recorded water, does not.
    /// Since 0.2.0-dev.32.17.</summary>
    public double WaterMissing { get; init; }
    /// <summary>Why the reversal was refused or stopped (<see cref="BuildHistoryOptions"/>): <see cref="BuildRefusal.Zone"/>,
    /// <see cref="BuildRefusal.Base"/> or <see cref="BuildRefusal.Canceled"/>; <see cref="BuildRefusal.None"/> otherwise.
    /// Since 1.0.</summary>
    public BuildRefusal Refusal { get; init; }
    /// <summary>The denying zone (<see cref="BuildRefusal.Zone"/>) or the base's altar (<see cref="BuildRefusal.Base"/>);
    /// <see cref="uint.MaxValue"/> when the zones or bases could not be checked. Since 1.0.</summary>
    public uint Zone { get; init; }
    /// <summary>The box of the part that was refused; null when nothing was. Since 1.0.</summary>
    public CellBox? RefusedAt { get; init; }
}

/// <summary>Per-owner bounds across undo and redo combined. Entries = 0 disables retention; the cell bound never evicts the
/// owner's newest entry.
/// Since 0.2.0-dev.32.16.</summary>
public sealed record BuildHistoryDepth
{
    /// <summary>Maximum entries (default 64).</summary>
    public int Entries { get; init; } = 64;
    /// <summary>Maximum recorded cells (default 24 Mi cells).</summary>
    public long Cells { get; init; } = 24L << 20;
    /// <summary>Never-null human-readable name.</summary>
    public string DisplayName => $"{Entries} edits, {Cells} cells";
}

internal sealed partial class JournalEntry(BuildEditKind kind, string owner, bool composeChangesOnly = false)
{
    private readonly bool _composeChangesOnly = composeChangesOnly;
    public long Id;
    public string Owner { get; } = owner;
    public BuildEditKind Kind { get; } = kind;
    public string Label = "";
    public DateTimeOffset At = DateTimeOffset.UtcNow;
    // the server world it was made in: the journal lasts one (Journal.SameWorld)
    public readonly long Session = Lifecycle.ServerSession;
    public readonly List<(CellBox Box, Voxel[] Before, Voxel[] After)> Cells = new();
    // Since 1.0: the own pace of the job that made it, which its undo and redo keep (null: the server's). A job owns its
    // transaction and takes none, so an entry has at most one.
    public EditPace? Pace;
    public readonly List<EntityId> Placed = new();
    public readonly Dictionary<EntityId, PlacedProp> PlacedState = new();
    public readonly List<PlacedProp> Removed = new();
    public IReadOnlyList<EntityId> RemovedIds => Removed.Select(r => r.Entity).ToList();
    public readonly List<WaterPatch> Water = new();
    public long WaterUnknownUnits;
    // Since 0.2.0-dev.32.18 (JournalItems.cs): the items each removed container held, by the id it had; and for a container
    // this entry's reversal put back, what it held right after (null: not known), compared before it is removed again.
    public readonly Dictionary<EntityId, JournalInventory> RemovedItems = new();
    // The loot a removed container is put back with (Build.LootToKeep), where that is not its template's own. Since 1.0.
    public Dictionary<EntityId, (PropLoot Loot, uint Node)>? RemovedLoot;
    public (PropLoot Loot, uint Node) LootOfRemoved(EntityId entity) =>
        RemovedLoot is not null && RemovedLoot.TryGetValue(entity, out var loot) ? loot : (PropLoot.Template, 0u);
    public readonly Dictionary<EntityId, (string? After, ulong Serial)> PlacedItems = new();
    // Since 1.0: the reversal of this entry a run has begun and history has not recorded. The next run of the entry goes on
    // with it, so nothing is written or put back twice and its inverse stays whole.
    internal JournalReversal? Reversal;
    public bool HasContent => Cells.Count > 0 || Placed.Count > 0 || Removed.Count > 0 || Water.Count > 0 || WaterUnknownUnits > 0
        || States.Count > 0;
    public long CellCount => Cells.Sum(c => (long)c.Before.Length) + Water.Sum(c => (long)c.Before.Length)
        + (WaterUnknownUnits + Kiln.Water.UnitsPerCell - 1) / Kiln.Water.UnitsPerCell;

    // Patches by column: a big fill's undo or a large grouped fill adds thousands of patches, and a scan of every
    // patch per addition would be quadratic. Rebuilt when Water was changed directly (Add/RemoveAll on an edit's entry).
    private Dictionary<(int X, int Z), List<WaterPatch>>? _waterColumns;
    private int _waterIndexed = -1;

    public void AddWater(WaterPatch patch)
    {
        // A reversal's record is kept as written (since 1.0): its patches hold no shared credit, and adding one (room
        // reserved before the write) must not fail half way.
        if (Literal) { Water.Add(patch); return; }
        if (_waterColumns is null || _waterIndexed != Water.Count)
        {
            _waterColumns = new();
            foreach (var w in Water) WaterColumn(w.Box).Add(w);
        }
        var column = WaterColumn(patch.Box);
        // As for voxel patches, compose overlapping grouped calls to first-before/final-after, not intermediate water.
        foreach (var old in column)
        {
            var lo = Math.Max(old.Box.Y, patch.Box.Y); var hi = Math.Min(old.Box.End.Y, patch.Box.End.Y);
            var moved = false;
            for (var y = lo; y < hi; y++)
            {
                var i = y - old.Box.Y; var j = y - patch.Box.Y;
                if (old.Credits[i] == 0) continue;
                patch.Before[j] = old.Before[i]; old.After[i] = old.Before[i];
                patch.Credits[j] = (int)Math.Clamp((long)patch.Credits[j] + old.Credits[i], -int.MaxValue, int.MaxValue);
                old.Credits[i] = 0; moved = true;
            }
            // The moved credit is reversed under the rules of every edit that contributed to it.
            if (moved) { patch.Rules = WaterRules.Merge(patch.Rules, old.Rules); old.UpdateDirections(); }
        }
        patch.UpdateDirections();
        column.Add(patch);
        Water.Add(patch);
        _waterIndexed = Water.Count;
    }
    private List<WaterPatch> WaterColumn(CellBox box)
    {
        if (!_waterColumns!.TryGetValue((box.X, box.Z), out var list)) _waterColumns[(box.X, box.Z)] = list = new();
        return list;
    }

    // An undo/redo's own record (JournalReversal.Inverse): each patch keeps what its write did, never composed with the
    // patches before it. A reversal writes each cell at most once (the changed cells of an entry's patches never overlap),
    // so there is nothing to compose; and since 0.2.0-dev.32.18 a reversal goes over several ticks, so another edit can
    // land on a cell it already restored before a later slice of an overlapping patch reads that cell again. Composed,
    // that slice would record the restored value as its before and the other edit's value as its after, and a redo would
    // then overwrite the other edit.
    public bool Literal;

    // Compose overlapping patches: the first before and final after win. Older overlap becomes a no-op. This prevents
    // undo of an intermediate value written later by somebody else (A->B->C, now B must not be reverted to A).
    // Returns the box round the cells it changes; null when it changes none.
    public CellBox? AddCells(CellBox box, Voxel[] before, Voxel[] after) => AddCells(box, before, after, _composeChangesOnly);

    private CellBox? AddCells(CellBox box, Voxel[] before, Voxel[] after, bool changesOnly)
    {
        if (!Literal) Compose(box, before, changesOnly ? after : null);
        Cells.Add((box, before, after));
        return BoundCells(box, before, after);
    }

    private void Compose(CellBox box, Voxel[] before, Voxel[]? after)
    {
        // Since 0.2.0-dev.32.18 only the patches that can overlap the box, in patch order (null: every patch; JournalIndex.cs)
        var candidates = Candidates(box);
        for (int k = 0, n = candidates?.Count ?? Cells.Count; k < n; k++)
        {
            var old = Cells[candidates?[k] ?? k];
            var x0 = Math.Max(box.X, old.Box.X); var x1 = Math.Min(box.End.X, old.Box.End.X);
            var y0 = Math.Max(box.Y, old.Box.Y); var y1 = Math.Min(box.End.Y, old.Box.End.Y);
            var z0 = Math.Max(box.Z, old.Box.Z); var z1 = Math.Min(box.End.Z, old.Box.End.Z);
            for (var z = z0; z < z1; z++)
            for (var y = y0; y < y1; y++)
            for (var x = x0; x < x1; x++)
            {
                var i = old.Box.Index(x - old.Box.X, y - old.Box.Y, z - old.Box.Z);
                if (old.Before[i] == old.After[i]) continue;
                var j = box.Index(x - box.X, y - box.Y, z - box.Z);
                // Prepared blocks include untouched cells. An intervening edit on one must still win on undo.
                if (after is not null && before[j] == after[j]) continue;
                before[j] = old.Before[i];
                old.After[i] = old.Before[i];
            }
        }
    }

    // at: where it was placed, when the caller knows (else its state says).
    public void AddPlaced(EntityId id, WorldPosition? at = null)
    {
        Placed.Add(id);
        NotePlaced(id, at);
    }

    // The state of a placed prop whose id is in Placed already.
    internal void NotePlaced(EntityId id, WorldPosition? at = null)
    {
        if (Build.Prop(id) is { } p) PlacedState[id] = p;
        if (at is { } w) (_placedAt ??= new())[id] = Build.CellOf(w);
        BoundPlaced(id);
    }

    // Takes back the newest cell patch or removal a reversal recorded ahead of a write that did nothing.
    internal void DropCells() { Cells.RemoveAt(Cells.Count - 1); _boundsStale = true; }
    internal void DropRemoved(PlacedProp p, int states)
    {
        _boundsStale = true;
        Removed.RemoveAt(Removed.Count - 1);
        RemovedItems.Remove(p.Entity);
        RemovedLoot?.Remove(p.Entity);
        States.RemoveRange(states, States.Count - states);
    }

    // states, items: what goes with the prop (since 0.2.0-dev.32.18; JournalStates.OnRemoval, JournalItems.Snapshot),
    // recorded with its removal.
    public void AddRemoved(PlacedProp p, List<JournalStatePatch>? states = null, JournalInventory? items = null,
        (PropLoot Loot, uint Node) loot = default)
    {
        // Placed then removed in one entry: neither is recorded, nor state patches or items on it (JournalStates.cs).
        if (ForgetPlaced(p.Entity)) return;
        if (states is not null) States.AddRange(states);
        if (items is not null) RemovedItems[p.Entity] = items;
        if (loot.Loot != PropLoot.Template) (RemovedLoot ??= new())[p.Entity] = loot;
        Removed.Add(p);
        BoundCell(Build.CellOf(p.Position));
    }

    public void Append(JournalEntry other)
    {
        foreach (var c in other.Cells) AddCells(c.Box, c.Before, c.After, other._composeChangesOnly);
        foreach (var w in other.Water) AddWater(w);
        WaterUnknownUnits += other.WaterUnknownUnits;
        foreach (var id in other.Placed)
        {
            Placed.Add(id);
            if (other.PlacedState.TryGetValue(id, out var p)) PlacedState[id] = p;
            if (other._placedAt is not null && other._placedAt.TryGetValue(id, out var cell)) (_placedAt ??= new())[id] = cell;
            BoundPlaced(id);
            if (other.PlacedItems.TryGetValue(id, out var items)) PlacedItems[id] = items;
        }
        States.AddRange(other.States);
        foreach (var p in other.Removed)
            AddRemoved(p, null, other.RemovedItems.GetValueOrDefault(p.Entity), other.LootOfRemoved(p.Entity));
    }
}

internal static class Journal
{
    private static readonly List<JournalEntry> _entries = new(), _redos = new();
    private static readonly Dictionary<string, BuildHistoryDepth> _depths = new();
    private static readonly Dictionary<string, long> _revisions = new();
    private static long _session = long.MinValue;

    // The journal lasts one server world: every use goes through these, and the first one in another world (a host that
    // left world A and loaded world B in the same process) starts it empty, so nothing of A is listed or undone in B.
    private static List<JournalEntry> Entries { get { SameWorld(); return _entries; } }
    private static List<JournalEntry> Redos { get { SameWorld(); return _redos; } }
    private static Dictionary<string, BuildHistoryDepth> Depths { get { SameWorld(); return _depths; } }
    private static Dictionary<string, long> Revisions { get { SameWorld(); return _revisions; } }

    internal static void SameWorld()
    {
        var session = Lifecycle.ServerSession;
        if (session == _session) return;
        if (_session != long.MinValue) Clear();
        _session = session;
    }
    private static long _next = 1;
    public static string OwnerOf(BuildOptions o) => o.Actor.IsNone ? Build.Caller : ActorKey.Of(o.Actor).JournalOwner;

    // Older mods and admin clients pass player:<entity>. Resolve it once at the call, before a reversal can
    // queue behind another one. Never use a slot alias as the stored key of a known player.
    public static string? ResolveOwner(string? owner)
    {
        const string prefix = "player:";
        if (owner != null && owner.StartsWith(prefix, StringComparison.Ordinal) &&
            uint.TryParse(owner.AsSpan(prefix.Length), System.Globalization.NumberStyles.None, null, out var id) &&
            new EntityId(id) is { IsPlayer: true } player)
            return ActorKey.Of(player).JournalOwner;
        return owner;
    }

    public static JournalEntry Begin(BuildEditKind kind, BuildOptions o, bool composeChangesOnly = false)
    {
        o.Transaction?.Validate(o);
        return new(kind, OwnerOf(o), composeChangesOnly);
    }
    public static BuildHistoryDepth Depth(string owner) => Depths.GetValueOrDefault(owner) ?? new();
    public static long Revision(string owner) => Revisions.GetValueOrDefault(owner);
    public static void Edited(string owner)
    {
        // A redo that stopped partway is dropped with the others; what it had already put back keeps its undo.
        var partly = Redos.Where(e => e.Owner == owner && e.Reversal is { Stopped: true }).ToList();
        Redos.RemoveAll(e => e.Owner == owner);
        foreach (var e in partly)
            if (e.Reversal!.Partial() is { } done) { e.Reversal.Recorded = true; Entries.Add(Named(e, done)); }
        Revisions[owner] = Revision(owner) + 1;
    }
    public static long Commit(JournalEntry e, string label)
    {
        e.Id = _next++; e.Label = label;
        if (e.Session != Lifecycle.ServerSession) return e.Id;  // begun in the last world: its journal is gone
        Edited(e.Owner);
        Entries.Add(e); Trim(e.Owner);
        return e.Id;
    }
    // A synchronous site transaction reserves before its first mutation. Nothing can re-enter
    // managed mod code between this check and commit. Account for every other owner's newest
    // entry, which TrimServer cannot evict, including those on the redo stack.
    internal static bool CanRetainSite(string owner, long cells)
    {
        var depth = Depth(owner);
        if (depth.Entries == 0 || cells > depth.Cells) return false;
        var available = Build.JobSettings.HistoryCells;
        foreach (var group in Entries.Concat(Redos).Where(e => e.Owner != owner).GroupBy(e => e.Owner))
        {
            available -= group.MaxBy(e => e.Id)!.CellCount;
            if (available < cells) return false;
        }
        return available >= cells;
    }

    public static void Check(BuildHistoryDepth depth)
    {
        if (depth.Entries < 0 || depth.Cells < 0) throw new ArgumentOutOfRangeException(nameof(depth));
    }
    public static void Configure(string owner, BuildHistoryDepth depth)
    {
        Check(depth);
        Depths[owner] = depth; Trim(owner);
    }
    // The server-wide bound (BuildJobSettings.HistoryCells) across every owner: globally oldest entries go first, but
    // never an owner's newest entry, so no owner loses its last undo to another owner's edits.
    internal static void TrimServer()
    {
        var cap = Build.JobSettings.HistoryCells;
        var all = Entries.Concat(Redos).OrderBy(e => e.Id).ToList();
        var total = all.Sum(e => e.CellCount);
        if (total <= cap) return;
        var newest = all.GroupBy(e => e.Owner).Select(g => g.Last()).ToHashSet();
        foreach (var e in all)
        {
            if (total <= cap) break;
            if (newest.Contains(e)) continue;
            Entries.Remove(e); Redos.Remove(e); total -= e.CellCount;
        }
    }
    private static void Trim(string owner)
    {
        var d = Depth(owner);
        var all = Entries.Concat(Redos).Where(e => e.Owner == owner).OrderBy(e => e.Id).ToList();
        long cells = all.Sum(e => e.CellCount);
        // As before 0.2.0-dev.32.16, the cell bound never evicts an owner's newest entry (one big paste stays undoable);
        // only an explicit Entries = 0 retains nothing.
        while (all.Count > d.Entries || (all.Count > 1 && cells > d.Cells))
        {
            var e = all[0]; all.RemoveAt(0); cells -= e.CellCount;
            Entries.Remove(e); Redos.Remove(e);
        }
        TrimServer();
        JournalStates.Prune(Entries.Concat(Redos));  // identities history put back, kept while an entry names them
    }
    public static IReadOnlyList<JournalInfo> List(string? owner, bool redo = false) => (redo ? Redos : Entries)
        .Where(e => owner is null || e.Owner == owner)
        .Select(Info).Reverse().ToList();
    private static JournalInfo Info(JournalEntry e)
    {
        var boxes = e.Boxes;
        return new(e.Id, e.Owner, e.Label, e.Kind, e.At, e.CellCount, e.Placed.Count, e.Removed.Count)
            { Box = JournalEntry.Around(boxes), Boxes = boxes };
    }
    public static JournalEntry? Last(string? owner, bool redo = false) => (redo ? Redos : Entries).LastOrDefault(e => owner is null || e.Owner == owner);
    public static JournalEntry? Find(long id) => Entries.FirstOrDefault(e => e.Id == id);
    public static JournalEntry? FindRedo(long id) => Redos.FirstOrDefault(e => e.Id == id);
    public static bool Holds(JournalEntry e, bool redo) => (redo ? Redos : Entries).Contains(e);
    // For an unloading mod's own cleanup (HistoryRun.Only): among the entries there were when it unloaded.
    public static HashSet<long> Ids() => Entries.Concat(Redos).Select(e => e.Id).ToHashSet();
    public static JournalEntry? LastOf(HashSet<long> ids, string? owner, bool redo) =>
        (redo ? Redos : Entries).LastOrDefault(e => ids.Contains(e.Id) && (owner is null || e.Owner == owner));
    public static void Reversed(JournalEntry e, JournalEntry inverse, bool redo, long revision)
    {
        if (e.Session != Lifecycle.ServerSession) return;  // an entry of the last world: its journal is gone
        var keep = inverse.HasContent && (redo || Revision(e.Owner) == revision);
        var to = redo ? Entries : Redos;
        if (keep) to.EnsureCapacity(to.Count + 1);  // room first: nothing after the entry leaves can lose the inverse
        e.Reversal = null;
        (redo ? Redos : Entries).Remove(e);
        if (keep)
        {
            to.Add(Named(e, inverse));
            Trim(e.Owner);
        }
    }
    // A run ended before history recorded its reversal: the entry keeps it for the next run (JournalEntry.Reversal). A
    // redo the owner's edits have dropped meanwhile has no next run, so what it put back is recorded now.
    public static void Stopped(JournalReversal reversal)
    {
        if (reversal.Recorded) return;
        reversal.Stopped = true;
        if (reversal.Entry.Session != Lifecycle.ServerSession) return;  // stopped by its world's end: nothing of it is kept
        if (reversal.IsRedo && !Redos.Contains(reversal.Entry) && reversal.Partial() is { } done)
        {
            reversal.Recorded = true;  // once
            Entries.Add(Named(reversal.Entry, done));
            Trim(done.Owner);
        }
    }
    private static JournalEntry Named(JournalEntry e, JournalEntry inverse)
    {
        inverse.Id = e.Id; inverse.Label = e.Label; inverse.At = e.At; inverse.Pace = e.Pace;
        return inverse;
    }
    public static void Clear() { _entries.Clear(); _redos.Clear(); _depths.Clear(); _revisions.Clear(); JournalStates.Clear(); }
}

// Shared by undo/redo and job rollback. Each cell slice is a compare-and-write on the tick thread; the only mod callback
// between reading and writing is a BasePermission, and what that changed is read again and left alone. Its inverse contains
// only actual changes, never cells skipped as conflicts.
internal sealed partial class JournalReversal
{
    private readonly JournalEntry entry;
    private readonly bool redo;
    private int _waterPatch = -1, _waterStep;
    private bool _drawDone, _pourDone;
    private long _waterRestored, _waterMissing;
    // The water this reversal is to restore, in units: every patch's credit and the volume the edit could not sample.
    private readonly long _waterRecorded;
    private WaterPatch? _waterInverse; // the current column's redo/undo record, added once the column is done
    internal bool WaitingForWater { get; private set; }
    // This run is a BuildTransaction.Rollback: its event and its words say so.
    internal bool RollingBack;
    internal readonly JournalEntry Inverse;  // JournalEntry.Literal
    private int _patch;
    private CellSlabs? _cells;  // the current patch's slices, whole engine blocks (since 0.2.0-dev.32.18)

    internal JournalReversal(JournalEntry entry, bool redo = false)
    {
        this.entry = entry;
        this.redo = redo;
        _waterMissing = entry.WaterUnknownUnits;
        _waterRecorded = entry.WaterUnknownUnits;
        Inverse = new(entry.Kind, entry.Owner) { Literal = true };
        _patch = entry.Cells.Count - 1;
        _moves = new Moves[entry.Water.Count];
        bool hasDraw = false, hasPour = false;
        for (var i = 0; i < entry.Water.Count; i++)
        {
            var p = entry.Water[i];
            var moves = Moves.None;
            foreach (var credit in p.Credits)
            {
                if (credit > 0) { hasDraw = true; moves |= Moves.Removes; _waterRecorded += credit; }
                else if (credit < 0) { hasPour = true; moves |= Moves.Adds; _waterRecorded -= (long)credit; }
            }
            if (p.Directions is { } dir)
                foreach (var d in dir) moves |= d < 0 ? Moves.Adds : d > 0 ? Moves.Removes : Moves.None;
            else if (moves == Moves.None)
                for (var j = 0; moves == Moves.None && j < p.Credits.Length; j++)
                    moves = p.After[j] < p.Before[j] ? Moves.Adds : p.After[j] > p.Before[j] ? Moves.Removes : Moves.None;
            if (moves == (Moves.Adds | Moves.Removes) && p.Directions is null) p.UpdateDirections();
            _moves[i] = moves;
        }
        _drawDone = !hasDraw;
        _pourDone = !hasPour;
        if (!_drawDone) StartWaterPass(pour: false);
        else if (!_pourDone) StartWaterPass(pour: true);
    }
    // The last step wrote nothing because the rest of the caller's budget holds no whole block (and it allowed no split).
    internal bool NeedsRoom { get; private set; }
    // The last step was a water step (one cell of a column), not a voxel slice: callers pace water steps on their own.
    internal bool StepWasWater { get; private set; }
    private bool _props;
    private long _restored, _kept;
    // Since 1.0: for some ticks after the cells under it are cut the game's add takes nothing, or lets the water run off
    // (measured on 33.26: 4 to 6 ticks). A reversal that has cut cells waits before its first water step, and asks again,
    // a tick later each time, when an add into an open cell (or one whose voxel tile is gone) still takes nothing. One that
    // cut nothing never waits.
    private const int SettleTicks = RecentCuts.Ticks;
    internal const int AsksPerCell = 8, AsksInAll = 32;
    private int _settle, _asked, _askedInAll;
    private bool _cut;
    /// <summary>The last step did nothing: this tick is one to let pass (<see cref="Settled"/>).</summary>
    internal bool WaitingToSettle { get; private set; }
    internal void Settled() { if (_settle > 0) _settle--; }
    private static bool Open(Voxel v) => RecentCuts.Open(v);
    // The removed props this reversal has put back, by the id each had (a run that goes on puts none back twice).
    private readonly HashSet<EntityId> _done = new();
    // The last step wrote nothing because the gate refused its part.
    internal HistoryRefusal? Denied { get; private set; }
    private bool _complete = true;
    private readonly List<string> _why = new();
    // Since 0.2.0-dev.32.18 (JournalItems.cs): the containers this reversal put back whose items are being given back.
    private readonly List<(EntityId Container, Task<JournalItems.Outcome> Task)> _restores = new();
    private bool _itemsDone;
    /// <summary>The props are back and the items of a container put back are still being given back (they wait for its
    /// inventory, then a tick or two for the gives).</summary>
    internal bool WaitingForItems { get; private set; }
    /// <summary>How long a container put back may take to set up its inventory before its items are given up on.</summary>
    internal TimeSpan ItemsTimeout { get; set; } = TimeSpan.FromSeconds(20);
    // Since 1.0, for the history (JournalEntry.Reversal): the turn that writes it (a number, not the run: a reversal that
    // waits in history holds no run and, through it, no mod), whether that turn ended first, and whether history has
    // recorded it.
    internal int Turn;
    internal bool Stopped, Recorded;
    internal JournalEntry Entry => entry;
    internal bool IsRedo => redo;
    /// <summary>What this reversal has done so far, as an entry of the other list; null when nothing.</summary>
    internal JournalEntry? Partial()
    {
        AddWaterRecord();
        return Inverse.HasContent ? Inverse : null;
    }

    private void AddWaterRecord()
    {
        if (_waterInverse is not null && Array.Exists(_waterInverse.Credits, c => c != 0)) Inverse.AddWater(_waterInverse);
        _waterInverse = null;
        foreach (var c in _unrecorded)
            if (Array.Exists(c.Record!.Credits, units => units != 0)) Inverse.AddWater(c.Record);  // it stays the column's record
            else c.Record = null;
        _unrecorded.Clear();
    }
    internal bool Done => _drawDone && _patch < 0 && _props && _pourDone && _itemsDone;
    internal UndoResult Result
    {
        get
        {
            var why = new List<string>();
            if (_kept > 0) why.Add($"{_kept} cells changed since and were left alone");
            // Short by less than 1% of the recorded water and less than a cell still counts as complete (allows for tiny
            // leveling remainders and older undo records); WaterMissing still says how much. Nothing restored of recorded
            // water is never complete (a small pour that flowed away).
            var shortfall = WaterShort(_waterMissing, _waterRecorded) || _waterRestored == 0 && _waterRecorded > 0;
            if (shortfall) why.Add("some water had flowed or drained away since, or could not be restored");
            why.AddRange(_why);
            if (!_complete && why.Count == 0) why.Add("a restored write did not read back as written");
            return Counts(_complete && _kept == 0 && !shortfall, why);
        }
    }
    private UndoResult Counts(bool complete, List<string> why) =>
        new(entry.Id, entry.Label, _restored, _kept, Inverse.Removed.Count, Inverse.Placed.Count, complete)
        {
            Reason = string.Join("; ", why), WaterRestored = _waterRestored / (double)Kiln.Water.UnitsPerCell,
            WaterMissing = _waterMissing / (double)Kiln.Water.UnitsPerCell,
        };

    // The answer of a run the gate or its token stopped: history does not record it, so the entry keeps what is left.
    internal UndoResult Refused(HistoryRefusal no)
    {
        var started = Partial() is not null;
        List<string> why = [HistoryRefusal.Words(no.Refusal, no.Zone)
            + (!started ? "; nothing was written"
                : RollingBack ? "; it stopped there, and the next Rollback goes on"
                : "; it stopped there, and the next undo or redo of this entry goes on")];
        if (_kept > 0) why.Add($"{_kept} cells changed since and were left alone");
        why.AddRange(_why);
        return Counts(false, why) with { Refusal = no.Refusal, Zone = no.Zone, RefusedAt = no.At };
    }
    private void Incomplete(string why) { _complete = false; if (!_why.Contains(why)) _why.Add(why); }
    // A reversal short of its recorded water by at least max(1 unit, min(one cell, 1% of what was recorded)) is not
    // complete. In integers: 1% is compared as missing x 100 against recorded.
    internal static bool WaterShort(long missing, long recorded) =>
        missing >= 1 && (missing >= Kiln.Water.UnitsPerCell || missing * 100 >= recorded);

    // split: budget is the caller's whole per-tick budget, so a block bigger than it may go in parts (CellSlabs).
    // gate: asked right before each write (null: a job's rollback, and calls without options).
    internal int Step(int budget, bool split = true, HistoryGate? gate = null)
    {
        WaitingForWater = false; WaitingForItems = false; WaitingToSettle = false;
        NeedsRoom = false; StepWasWater = false; Denied = null;
        // Same order for undo, redo and rollback (since 1.0): draw recorded water out, then cells, then props, then pour.
        if (!_drawDone) return StepWaterTurn(gate);
        if (_patch >= 0)
        {
            var c = entry.Cells[_patch];
            _cells ??= new(c.Box, Build.BlockEdge);
            if (!_cells.TryNext(budget, split, out var box)) { NeedsRoom = true; return 0; }
            if (!Build.IsLoaded(box)) return 0;
            var now = Build.Read(box);
            var before = CellSlabs.Cut(c.Box, c.Before, box);  // the recorded arrays themselves when the slice is the patch
            var after = CellSlabs.Cut(c.Box, c.After, box);
            var count = (int)box.Count;
            var mask = new bool[count];
            var left = 0L;  // counted once the slice is passed: a refused or failed one is gone through again
            for (var k = 0; k < count; k++)
            {
                if (before[k] == after[k]) continue;
                if (now[k] == after[k]) mask[k] = now[k] != before[k];
                else if (now[k] != before[k]) left++;
            }
            if (gate is not null && mask.Contains(true))
            {
                var calls = gate.Calls;
                if (gate.RefusesNow(HistoryBox.Of(HistoryPart.Round(box, box, k => mask[k])!.Value), HistoryPart.Ground) is { } no)
                { Denied = no; return 0; }
                if (gate.Calls != calls)
                {
                    var asked = now;
                    now = Build.Read(box);
                    for (var k = 0; k < count; k++)
                        if (mask[k] && now[k] != asked[k]) { mask[k] = false; if (now[k] != before[k]) left++; }
                }
            }
            if (mask.Contains(true))
            {
                // The record first (since 1.0): an exception after the write (out of memory included) never loses it.
                var written = (Voxel[])now.Clone();
                for (var k = 0; k < count; k++)
                    if (mask[k]) written[k] = before[k];
                var (reached, cellsReached) = (_run.Box, _run.CellsBox);
                if (Inverse.AddCells(box, now, written) is { } changing)
                {
                    _run.Reached(changing);
                    _run.CellsBox = cellsReached is { } c0 ? BoxSet.Join(c0, changing) : changing;
                }
                _run.Writing = box;
                var r = Build.WriteCore(box, before, mask, new BuildOptions { Flags = BuildFlags.InBases, Journal = false }, null);
                _run.Writing = null;
                if (!r.Changed) { Inverse.DropCells(); (_run.Box, _run.CellsBox) = (reached, cellsReached); }
                else
                {
                    _run.Slices = _run.Slices is { } s0 ? BoxSet.Join(s0, box) : box;
                    _run.Cells += r.CellsChanged; _run.Blocks += r.BlocksWritten; _run.Milliseconds += r.Milliseconds;
                    _run.Verified &= r.Verified; _run.Kept |= r.Kept;
                    if (!r.Verified) Build.Read(box).CopyTo(written, 0);  // what reads back, not what was asked
                }
                _restored += r.CellsChanged;
                // said once a run, however many slices meet the same thing
                if (r.Refused) Incomplete($"some cells could not be written back: {r.Reason}");
                else if (!r.Verified) Incomplete("some written cells read back differently");
                for (var k = 0; r.Changed && k < count; k++)
                    if (mask[k] && Open(before[k]) && !Open(now[k])) { _cut = true; _settle = SettleTicks; break; }
            }
            _kept += left;
            _cells.Advance(box);
            if (_cells.Finished) { _patch--; _cells = null; }
            return count;
        }
        if (!_props)
        {
            // Asked first, then looked at (again): a BasePermission is a mod's code and may change a prop.
            HashSet<EntityId>? asked = null;
            if (gate is not null)
            {
                List<PlacedProp> removing = Removals(null), putting = PutBacks(null);
                if (gate.RefusesNow([.. removing.Select(p => HistoryPart.Prop(p.Position, GameplayActions.Break)),
                    .. putting.Select(p => HistoryPart.Prop(p.Position, GameplayActions.Build))]) is { } no) { Denied = no; return 0; }
                asked = [.. removing.Concat(putting).Select(p => p.Entity)];
            }
            var whys = new List<string>();
            var kept = new HashSet<EntityId>();
            var remove = Removals((id, why) =>
            {
                whys.Add(why); kept.Add(id);
                if (JournalStates.AliasOf(id) is { } alias) kept.Add(alias);
            });
            var back = PutBacks(whys.Add);
            if (asked is not null)
                foreach (var p in remove.Concat(back).Where(p => !asked.Contains(p.Entity)).ToList())
                {
                    if (remove.Remove(p)) kept.Add(p.Entity); else back.Remove(p);
                    whys.Add("a prop changed while it was asked about and was left alone");
                }
            foreach (var why in whys) Incomplete(why);
            var states = new JournalStateReversal(entry, Inverse, Incomplete);  // a chest's policy goes before the chest
            // room for the records first (since 1.0): none can then fail after its prop was removed or placed
            Inverse.Removed.EnsureCapacity(Inverse.Removed.Count + remove.Count);
            Inverse.Placed.EnsureCapacity(Inverse.Placed.Count + back.Count);
            _done.EnsureCapacity(_done.Count + back.Count);
            // Decide which props stay before reversing any state: a refused removal must keep its loot, lock and timers.
            states.Before(kept);
            foreach (var p in remove)
                if (!Build.RemovePropCore(p, Inverse)) Incomplete("a placed prop could not be removed");
            foreach (var p in back)
            {
                // A prop comes back at the scale it had (since 0.2.0-dev.32.18; 0.2.0-dev.32.17: only a scale Kiln set). A
                // scale a placement cannot set is put back at the template's own, and the result says so rather than
                // hiding the loss.
                var (scale, lost) = Build.PutBackScale(p);
                var recorded = Inverse.Placed.Count;
                EntityId id;
                try
                {
                    id = PutBack(p, scale);
                }
                finally
                {
                    if (Inverse.Placed.Count > recorded) _done.Add(p.Entity);
                }
                if (id.IsNone) { Incomplete("a removed prop could not be put back"); continue; }
                states.PutBack(p.Entity, id);
                // and its items, once the game has set up its inventory (since 0.2.0-dev.32.18; JournalItems.cs). What it
                // holds is not known until its restore ends (StepItems): until then the inverse leaves it alone.
                if (entry.RemovedItems.TryGetValue(p.Entity, out var items))
                {
                    Inverse.PlacedItems[id] = default;
                    _restores.Add((id, JournalItems.Restore(id, p.DisplayName, items, Build.Until(Build.Elapsed, ItemsTimeout))));
                }
                if (lost is not null) Incomplete($"a removed prop ({p.DisplayName}) was put back at its template's own scale: {lost}");
            }
            states.After();
            _props = true;
        }
        if (!_pourDone) return StepWaterTurn(gate);
        return StepItems();
    }

    // A removed prop as it was, a container with the loot state it had (Build.LootToKeep).
    private EntityId PutBack(PlacedProp p, float? scale)
    {
        EntityId Place(PropLoot choice, uint from) =>
            Build.PlacePropCore(p.Template, null, p.Position, p.Rotation, p.ItemId == 0 ? uint.MaxValue : p.ItemId,
                new BuildOptions { Flags = BuildFlags.InBases | BuildFlags.AllowAltars, Journal = false, Scale = scale, Loot = choice, LootNode = from }, Inverse);
        var (loot, node) = entry.LootOfRemoved(p.Entity);
        if (loot == PropLoot.Template) return Place(loot, 0);
        try { return Place(loot, node); }
        catch (BuildException e) when (e.Code == BuildNative.Unavailable)
        {
            // This game build takes no loot choice: the container itself is not lost over it. (No world: this throws too.)
            var id = Place(PropLoot.Template, 0);
            Incomplete($"a container ({p.DisplayName}) was put back with its template's own loot: this game build takes no loot choice");
            return id;
        }
    }

    // The water's turn: the recorded patches, then what the water level kept them from (JournalWaterSweep.cs).
    private int StepWaterTurn(HistoryGate? gate)
    {
        if (_settle > 0) { WaitingToSettle = true; return 0; }
        StepWasWater = true;
        if (_waterPatch >= 0) return StepWater(gate);
        if (_sweep is not null) return StepSweep(gate);
        BeginSweep(Pouring);  // the step that ended the pass could not work the walk out (out of memory)
        return 1;
    }

    // The placed props this reversal would remove now; keep hears of each it leaves, and why. Read only.
    private List<PlacedProp> Removals(Action<EntityId, string>? keep)
    {
        var remove = new List<PlacedProp>();
        foreach (var id in entry.Placed)
        {
            // Or the prop an undo/redo put it back as, if still what was placed (since 0.2.0-dev.32.17; JournalStates.cs).
            var p = JournalStates.PlacedNow(id, entry.PlacedState.GetValueOrDefault(id), out var moved);
            if (moved is not null) { keep?.Invoke(id, moved); continue; }
            if (p is null) continue;
            // A prop changed since (a later change wins) is kept. With no state readable at placement, identity alone
            // decides, as before 0.2.0-dev.32.16.
            if (p.Entity == id && entry.PlacedState.TryGetValue(id, out var expected) && p != expected)
            { keep?.Invoke(id, "a placed prop changed since and was left alone"); continue; }
            // A container whose items this history put back is removed again only while it holds exactly those (since
            // 0.2.0-dev.32.18): items put in or taken out since are a later change, which wins. An original placement has
            // no restored items: leave it alone if it now holds any (or they cannot be checked).
            if (entry.PlacedItems.TryGetValue(id, out var items))
            {
                // PlacedNow checked an alias against its own stamp. The old stamp belongs to the original id alone.
                if (JournalItems.Changed(p.Entity, items.After, p.Entity == id ? items.Serial : 0) is { } changed) { keep?.Invoke(id, changed); continue; }
            }
            else if (Build.KeptFilled(p) is { } filled) { keep?.Invoke(id, filled.Reason!); continue; }
            remove.Add(p);
        }
        return remove;
    }

    // The removed props this reversal would put back now. A still-existing identity is never duplicated.
    private List<PlacedProp> PutBacks(Action<string>? leave)
    {
        var back = new List<PlacedProp>();
        foreach (var p in entry.Removed)
        {
            if (_done.Contains(p.Entity)) continue;
            if (Build.Prop(p.Entity) is not null) { leave?.Invoke("a removed prop's identity exists again and was left alone"); continue; }
            back.Add(p);
        }
        return back;
    }

    // The items of the containers put back: done once every restore has ended (each ends itself: given, refused, or its
    // container's inventory not ready in time). What a container holds right after goes into the inverse, for its redo.
    private int StepItems()
    {
        if (_itemsDone) return 0;
        foreach (var r in _restores)
            if (!r.Task.IsCompleted) { WaitingForItems = true; return 0; }
        foreach (var (container, task) in _restores)
        {
            var o = task.IsCompletedSuccessfully ? task.Result
                : new JournalItems.Outcome([$"the items of a container put back could not all be given back ({task.Exception?.GetBaseException().Message ?? "canceled"})"], null);
            foreach (var why in o.Why) Incomplete(why);
            if (Inverse.Placed.Contains(container)) Inverse.PlacedItems[container] = (o.After, o.Serial);
        }
        JournalStates.StampAliases(Inverse);
        _itemsDone = true;
        return 0;
    }

    /// <summary>Stops waiting for the items still being given back: each container left is named in the result, and
    /// redo leaves it alone (its items are not known).</summary>
    internal void GiveUpItems(string why)
    {
        if (_itemsDone) return;
        foreach (var (container, task) in _restores)
        {
            if (task.IsCompleted) continue;
            Incomplete(why);
            if (Inverse.Placed.Contains(container)) Inverse.PlacedItems[container] = default;
        }
        _restores.RemoveAll(r => !r.Task.IsCompleted);
        StepItems();
    }

    private int StepWater(HistoryGate? gate)
    {
        // Unchanged cells and cells of the other pass are skipped by SkipWater, so a tall column costs only its wet cells.
        var patch = entry.Water[_waterPatch];
        var cell = WaterCell;
        var box = patch.Box with { Y = patch.Box.Y + cell, SizeY = 1 };
        var before = patch.Before[cell];
        var credit = patch.Credits[cell];
        var amount = Math.Abs(credit);
        var sample = Kiln.Water.World.Sample(box);
        if (sample.Units is null && Later(sample.Reason)) { WaitingForWater = true; return 0; }
        if (sample.Units is null) { _waterMissing += amount; Incomplete(sample.Reason); }
        else
        {
            var now = sample.Units[0];
            // Removing cannot take more than the recorded addition still present. Adding never overwrites a
            // later volume: restore only the missing part up to the recorded before level.
            var desired = credit > 0 ? Math.Min(amount, now) : Math.Min(amount, Math.Max(0, before - now));
            // Direct game calls skip the game's own protection checks, and a base or zone may have appeared since the
            // edit. Re-apply the edit's rules to this write's footprint before every call, as the edit itself did.
            // The reversal's own question (BuildHistoryOptions) stops the run here; the edit's rules below only leave this
            // water where it is.
            var calls = gate?.Calls;
            if (desired > 0 && gate?.RefusesNow(HistoryBox.Of(HistoryPart.Footprint(box)), HistoryPart.Ground) is { } no)
            { Denied = no; return 0; }
            if (gate?.Calls != calls)  // a BasePermission may have changed this very water
            {
                if (Kiln.Water.World.Sample(box).Units is not { } again) { WaitingForWater = true; return 0; }
                now = again[0];
                desired = Math.Min(desired, credit > 0 ? now : Math.Max(0, before - now));
            }
            // (asked also where the level leaves nothing to do here: what a rule refuses is not moved elsewhere)
            var refusal = Refusal(patch.Rules, box);
            if (refusal.Length > 0) { _waterMissing += amount; if (desired > 0) Incomplete(refusal); }
            else
            {
                if (desired > 0 && credit < 0 && BuiltSince(box)) desired = 0;  // left to the walk
                // The record and the consumed volume are in place before the write (since 1.0): an exception out of it (out
                // of memory included) leaves a redo what was written. A reversal that stops later (a timeout, an unload, a
                // job's partial rollback kept as history) must never reverse this volume a second time.
                WaterPatch? inverse = null;
                if (desired > 0)
                {
                    if (_waterInverse is null)
                    {
                        Inverse.Water.EnsureCapacity(Inverse.Water.Count + 1);  // the record's room, before the write too
                        _waterInverse = new(patch.Box, new ushort[patch.Before.Length], new ushort[patch.Before.Length]) { Rules = patch.Rules };
                    }
                    inverse = _waterInverse;
                    Reversed(patch, inverse, cell, credit, now, desired);
                }
                var reached = _run.Box;
                if (desired > 0) _run.Reached(box);
                var result = desired == 0 ? (WaterStatus.Ok, 0) : credit > 0
                    ? Kiln.Water.Writes.Remove(Kiln.Water.Center(box.Min), desired, Kiln.Water.World.Grid.CellSize / 2)
                    : Kiln.Water.Writes.Add(Kiln.Water.Center(box.Min), desired, Kiln.Water.World.Grid.CellSize / 2, false);
                if (result.Item1 is WaterStatus.ChunkNotLoaded or WaterStatus.NotReady or WaterStatus.Budget && result.Item2 == 0)
                {
                    if (inverse is not null) Reversed(patch, inverse, cell, credit, now, 0);
                    _run.Box = reached;
                    WaitingForWater = true; return 0;
                }
                if (_cut && inverse is not null && credit < 0 && result is (WaterStatus.Ok, 0) && _asked < AsksPerCell
                    && _askedInAll < AsksInAll && (!Kiln.Water.World.IsLoaded(box) || Open(Kiln.Water.World.Read(box)[0])))
                {
                    Reversed(patch, inverse, cell, credit, now, 0);
                    _run.Box = reached;
                    _asked++; _askedInAll++;
                    _settle = 1; WaitingToSettle = true; return 0;
                }
                var changed = Math.Clamp(result.Item2, 0, desired);
                if (inverse is not null) Reversed(patch, inverse, cell, credit, now, changed);
                if (changed == 0) _run.Box = reached;
                _waterRestored += changed; _waterMissing += amount - changed;
                if (result.Item1 != WaterStatus.Ok) Incomplete(Kiln.Water.Reason(result.Item1));
                else (credit < 0 ? _toPour : _toDraw).Add(patch, cell, amount - changed);
            }
        }
        NextWaterCell();
        return 1;
    }

    // Whether somebody has filled the cell with something solid since: the game would pour onto that, above the old surface.
    // (What this reversal itself puts there is not that, and one filled in part may have shared its room with the water.)
    private bool BuiltSince(CellBox cell) =>
        Kiln.Water.World.IsLoaded(cell) && Kiln.Water.World.Read(cell)[0].IsSolid && !entry.PutsSolid(cell);

    // `units` of the cell's credit reversed: the entry's patch keeps the rest, the inverse what the write does.
    private static void Reversed(WaterPatch patch, WaterPatch inverse, int cell, int credit, ushort now, int units)
    {
        patch.Credits[cell] = credit > 0 ? credit - units : credit + units;
        var next = (ushort)(credit > 0 ? now - units : now + units);
        inverse.Before[cell] = units == 0 ? (ushort)0 : now;
        inverse.After[cell] = units == 0 ? (ushort)0 : next;
        inverse.Credits[cell] = units == 0 ? 0 : next - now;
    }

    private bool Pouring => _drawDone;
    private static bool Matches(int credit, bool pour) => pour ? credit < 0 : credit > 0;

    // The cell the current step reverses. The game's Remove lowers a column's surface and its Add stacks on it, whatever
    // cell they aim at (kw-lab, server 27054986): draw goes top-down and pour bottom-up, so each step's sample is the cell
    // the game changes. Walked bottom-up, a filled column's undo took half of it (the upper cells read dry first).
    private int WaterCell => Pouring ? _waterStep : entry.Water[_waterPatch].Credits.Length - 1 - _waterStep;

    private void StartWaterPass(bool pour)
    {
        _waterPatch = entry.Water.Count - 1;
        _waterStep = 0;
        SkipWater(pour);
    }

    private void SkipWater(bool pour)
    {
        while (_waterPatch >= 0)
        {
            var patch = entry.Water[_waterPatch];
            var len = patch.Credits.Length;
            while (_waterStep < len && !Matches(patch.Credits[pour ? _waterStep : len - 1 - _waterStep], pour)) _waterStep++;
            if (_waterStep < len) return;
            AddWaterRecord();  // (first: should it fail, this patch is still the current one)
            _waterPatch--; _waterStep = 0;
        }
        BeginSweep(pour);
    }

    private void NextWaterCell()
    {
        _asked = 0;
        _waterStep++;
        SkipWater(Pouring);
    }

    private static string Refusal(WaterRules[] recorded, CellBox cell)
    {
        // The half-cell-radius write can reach the neighbouring columns, as Fill's pour can: check that fringe too.
        var footprint = cell with { X = cell.X - 1, Z = cell.Z - 1, SizeX = 3, SizeZ = 3 };
        foreach (var rules in recorded.Length > 0 ? recorded : [WaterRules.Default])
            if (Kiln.Water.World.Check(footprint, rules.Options) is { Length: > 0 } why) return why;
        return "";
    }
}

public static partial class Build
{
    // The scale undo/redo puts a removed prop back at, and why it is lost when it is. Null: the template's own, untouched
    // (no build.prop_scale, nothing kept beside the save). Since 0.2.0-dev.32.18 a prop comes back at the scale it had when
    // it was removed (read from the game then), whoever set it: Kiln (BuildOptions.Scale, World.SetTransformScale) or the
    // game (a scattered prop's random size). 0.2.0-dev.32.17 restored only the scales Kiln set. A scale that is its
    // template's own (game data: the template's ScaleComponent, else 1) needs nothing. A placement sets one uniform scale,
    // and only while build.prop_scale is on.
    internal static (float? Scale, string? Lost) PutBackScale(PlacedProp p)
    {
        var s = p.Scale;
        var uniform = s.X == s.Y && s.Y == s.Z && float.IsFinite(s.X) && s.X > 0f;
        if (!uniform) return (null, $"its scale {s.X:0.###}x{s.Y:0.###}x{s.Z:0.###} is not uniform (a placement sets one)");
        // A scale Kiln keeps beside the save is restored as such. Any other scale that is the template's own comes back
        // untouched; when the template's own cannot be read, the scale is put back as it was.
        if (!TransformScaleKeeper.SetByKiln(p.Entity) && TemplateScale(p.Template) is { } own && SameScale(s.X, own)) return (null, null);
        if (!PropScaleAvailable)
            return (null, $"its scale {s.X:0.###} needs {Caps.PropScale}, which is off ({Capabilities.Why(Caps.PropScale)})");
        return (s.X, null);
    }

    private static bool SameScale(float a, float b) => Math.Abs(a - b) <= 1e-4f * Math.Max(1f, Math.Abs(b));

    // A template's own scale (its ScaleComponent's uniformScale; 1 without one), from kiln.gamedata. Null when it cannot be
    // read: the prop's scale is then put back as it was (an explicit scale). Tests replace it.
    internal static Func<Guid, float?> TemplateScale = static template =>
    {
        try
        {
            if (!Capabilities.Is("kiln.gamedata") || Content.Templates.Get(template.ToString("D")) is not { } t) return null;
            try { return (float)t.GetNumber("ScaleComponent.uniformScale"); }
            catch (KeyNotFoundException) { return 1f; }  // no ScaleComponent: the game's default transform scale
        }
        catch (Exception e) when (e is InvalidOperationException or NotSupportedException or ArgumentException or FormatException
            or KeyNotFoundException)
        {
            return null;
        }
    };

    /// <summary>The session journal, newest first (all owners, or one owner from <see cref="JournalOwner"/>).</summary>
    public static IReadOnlyList<JournalInfo> History(string? owner = null) => Journal.List(Journal.ResolveOwner(owner));
    /// <summary>The owner of edits with these options. Since 0.2.0-dev.33.38 a known player account keeps its history across
    /// reconnects in this world run. With no account or Steam id a player's history lasts for that login.</summary>
    public static string JournalOwner(BuildOptions? options = null) => Journal.OwnerOf(options ?? BuildOptions.Default);
    /// <summary>Redo history in application order, next first. Since 0.2.0-dev.32.16.</summary>
    public static IReadOnlyList<JournalInfo> RedoHistory(string? owner = null) => Journal.List(Journal.ResolveOwner(owner), true);
    /// <summary>Gets an owner's combined undo/redo retention limits. Since 0.2.0-dev.32.16.</summary>
    public static BuildHistoryDepth HistoryDepth(string? owner = null) => Journal.Depth(Journal.ResolveOwner(owner) ?? Caller);
    /// <summary>Sets one owner's combined retention bounds, evicting oldest entries immediately. Since 0.2.0-dev.32.16.</summary>
    /// <remarks>A late call (the calling mod has unloaded) changes nothing. Since 1.0.</remarks>
    [TickThreadOnly, MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static void ConfigureHistory(BuildHistoryDepth depth, string? owner = null)
    {
        if (!ModContext.TryCallerOrRetired("Build.ConfigureHistory", Assembly.GetCallingAssembly(), out var mod)) return;
        Services.RequireTickThread("Build.ConfigureHistory");
        ArgumentNullException.ThrowIfNull(depth);
        Journal.Check(depth);
        if (ModContext.LateCall("Build.ConfigureHistory", mod)) return;  // the retired instance
        Journal.Configure(Journal.ResolveOwner(owner) ?? Caller, depth);
    }
    /// <summary>Reverts the newest entry of the calling mod, the supplied owner, or anyone ("*"). Loads tiles first.
    /// Since 0.2.0-dev.32.18 it goes at the job pace: at most <see cref="BuildJobSettings.CellsPerTick"/> cells a tick, in
    /// whole engine blocks, so a large entry finishes over several ticks (one that fits finishes in the call, as before).
    /// Since 1.0 the entry of a job that had its own pace (<see cref="BuildOptions.CellsPerTick"/>,
    /// <see cref="BuildOptions.MillisecondsPerTick"/>) keeps it, and <see cref="BuildHistoryOptions"/> can set one.
    /// Undos and redos queue in call order and never interleave: the entry is chosen when this one's turn comes, so two
    /// calls take the two newest entries. Cells changed between steps are kept, as cells changed since the edit are.
    /// Since 1.0 an undo or redo that stops partway (a timeout, its mod unloading) is finished by the next one of that
    /// entry, and what both did is redone or undone as one.</summary>
    /// <remarks>A late call (the calling mod has unloaded) answers null and changes nothing, and so does a call whose mod
    /// unloads before it has written anything. One asked from <see cref="Mod.OnUnload"/> is the mod's own cleanup: it still
    /// runs, on the entries there were at the unload. Since 1.0.</remarks>
    [TickThreadOnly, RequiresCapability("kiln.build"), MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static Task<UndoResult?> Undo(string? owner = null, TimeSpan? timeout = null) =>
        UndoFor("Build.Undo", Assembly.GetCallingAssembly(), owner, timeout, null);
    // async as before 0.2.0-dev.32.16: a refusal faults the returned task (as in UndoEntry and Redo)
    private static async Task<UndoResult?> UndoFor(string api, Assembly calling, string? owner, TimeSpan? timeout, HistoryGate? gate)
    {
        if (!ModContext.TryCallerOrRetired(api, calling, out var caller)) return null;
        Ensure(api);
        gate?.CheckArguments();
        if (ModContext.LateCall(api, caller)) return null;  // the retired instance
        var who = owner == "*" ? null : Journal.ResolveOwner(owner) ?? Caller;
        return await ReverseEntry(only => only is null ? Journal.Last(who) : Journal.LastOf(only, who, false), false, timeout, caller, gate);
    }
    /// <summary>Reverts a journal entry by id. Paced and queued like <see cref="Undo"/> (since 0.2.0-dev.32.18).</summary>
    /// <remarks>Late calls as <see cref="Undo"/>. Since 1.0.</remarks>
    [TickThreadOnly, RequiresCapability("kiln.build"), MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static Task<UndoResult?> UndoEntry(long id, TimeSpan? timeout = null) =>
        UndoEntryFor("Build.UndoEntry", Assembly.GetCallingAssembly(), id, timeout, null);
    private static async Task<UndoResult?> UndoEntryFor(string api, Assembly calling, long id, TimeSpan? timeout, HistoryGate? gate)
    {
        if (!ModContext.TryCallerOrRetired(api, calling, out var caller)) return null;
        Ensure(api);
        gate?.CheckArguments();
        if (ModContext.LateCall(api, caller)) return null;
        return await ReverseEntry(only => only is null || only.Contains(id) ? Journal.Find(id) : null, false, timeout, caller, gate);
    }
    /// <summary>Reapplies only changes an undo actually restored, and only where those values/prop identities still match.
    /// A new edit by that owner clears redo. Since 0.2.0-dev.32.16. Paced and queued like <see cref="Undo"/> (since
    /// 0.2.0-dev.32.18).</summary>
    /// <remarks>Late calls as <see cref="Undo"/>. Since 1.0.</remarks>
    [TickThreadOnly, RequiresCapability("build.transactions"), MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static Task<UndoResult?> Redo(string? owner = null, TimeSpan? timeout = null) =>
        RedoFor("Build.Redo", Assembly.GetCallingAssembly(), owner, timeout, null);
    private static async Task<UndoResult?> RedoFor(string api, Assembly calling, string? owner, TimeSpan? timeout, HistoryGate? gate)
    {
        if (!ModContext.TryCallerOrRetired(api, calling, out var caller)) return null;
        Ensure(api);
        gate?.CheckArguments();
        if (ModContext.LateCall(api, caller)) return null;
        var who = owner == "*" ? null : Journal.ResolveOwner(owner) ?? Caller;
        return await ReverseEntry(only => only is null ? Journal.Last(who, true) : Journal.LastOf(only, who, true), true, timeout, caller, gate);
    }

    /// <summary><see cref="Undo(string?, TimeSpan?)"/> as <paramref name="options"/> say: asking protected zones and player
    /// bases first, and stopped by their token. A refusal or a cancellation is the answer, not an exception:
    /// <see cref="UndoResult.Refusal"/>, <see cref="UndoResult.Zone"/> and <see cref="UndoResult.RefusedAt"/> say what, and
    /// the counts how far it got. Refused before the first write, nothing changed and the entry stays in history; stopped
    /// later, the entry keeps what is left and the next undo of it goes on. Since 1.0.</summary>
    /// <remarks>Late calls as <see cref="Undo(string?, TimeSpan?)"/>.</remarks>
    [TickThreadOnly, RequiresCapability("kiln.build"), MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static Task<UndoResult?> UndoWith(string? owner, TimeSpan? timeout, BuildHistoryOptions options) =>
        UndoFor("Build.UndoWith", Assembly.GetCallingAssembly(), owner, timeout, new HistoryGate(options));
    /// <summary><see cref="UndoEntry(long, TimeSpan?)"/> as <paramref name="options"/> say; see
    /// <see cref="UndoWith(string?, TimeSpan?, BuildHistoryOptions)"/>. Since 1.0.</summary>
    [TickThreadOnly, RequiresCapability("kiln.build"), MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static Task<UndoResult?> UndoEntryWith(long id, TimeSpan? timeout, BuildHistoryOptions options) =>
        UndoEntryFor("Build.UndoEntryWith", Assembly.GetCallingAssembly(), id, timeout, new HistoryGate(options));
    /// <summary><see cref="Redo(string?, TimeSpan?)"/> as <paramref name="options"/> say; see
    /// <see cref="UndoWith(string?, TimeSpan?, BuildHistoryOptions)"/>. Since 1.0.</summary>
    [TickThreadOnly, RequiresCapability("build.transactions"), MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static Task<UndoResult?> RedoWith(string? owner, TimeSpan? timeout, BuildHistoryOptions options) =>
        RedoFor("Build.RedoWith", Assembly.GetCallingAssembly(), owner, timeout, new HistoryGate(options));

    /// <summary>Whether the undo of the entry <paramref name="id"/> (or its redo, when it is on the redo list) would be
    /// refused now, asked as the run asks before its first write: the zones with <see cref="BuildHistoryOptions.RespectZones"/>,
    /// the bases with <see cref="BuildHistoryOptions.BasePermission"/>, and a canceled token. It answers at once, writes
    /// nothing and waits for no turn. It does not look for cells changed since (those a reversal leaves alone), and a zone
    /// or base that appears after the answer still stops the run. An exception from the permission reaches the caller.
    /// Since 1.0.</summary>
    /// <remarks>A late call (the calling mod has unloaded) answers not ok.</remarks>
    [TickThreadOnly, RequiresCapability("kiln.build"), MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static UndoCheckResult CheckUndo(long id, BuildHistoryOptions options)
    {
        var late = new UndoCheckResult(id, false, false, BuildRefusal.None, 0, null) { Why = "the calling mod has unloaded" };
        if (!ModContext.TryCallerOrRetired("Build.CheckUndo", Assembly.GetCallingAssembly(), out var mod)) return late;
        Ensure("Build.CheckUndo");
        ArgumentNullException.ThrowIfNull(options);
        EditPace.Check(options.CellsPerTick, options.MillisecondsPerTick, "");
        if (ModContext.LateCall("Build.CheckUndo", mod)) return late;  // the retired instance
        var redo = false;
        var e = Journal.Find(id);
        if (e is null) redo = (e = Journal.FindRedo(id)) is not null;
        if (e is null) return new(id, false, false, BuildRefusal.None, 0, null);
        var gate = new HistoryGate(options) { Mod = mod };
        var no = gate.Canceled ? HistoryRefusal.Canceled : gate.Refuses(e.Reversal ?? new JournalReversal(e, redo));
        return new(id, true, redo, no?.Refusal ?? BuildRefusal.None, no?.Zone ?? 0, no?.At) { Label = e.Label };
    }

    private static HistoryQueue _history = new();
    internal static HistoryQueue CurrentHistory => _history;

    // BuildTransaction.Rollback (since 1.0): an open group reversed as an undo reverses a history entry, in the same queue,
    // and recorded nowhere.
    internal static Task<UndoResult?> RollBack(BuildTransaction transaction, TimeSpan? timeout, ModContext? caller, HistoryGate? gate) =>
        ReverseEntry(_ => transaction.IsOpen ? transaction.Entry : null, false, timeout, caller, gate, transaction);

    // Since 0.2.0-dev.32.18 undo and redo go at the job pace (BuildJobSettings.CellsPerTick a tick, whole engine blocks;
    // since 1.0 the entry's own job pace, or the call's: EditPace) and one at a time, in call order, across every owner. A
    // reversal that has used its cells for this tick waits on Kiln's own job pump (HistoryWait), not a mod's scheduler,
    // which drops queued continuations when its mod unloads. Water steps keep their own pace (WaterStepsPerTick) and, until the
    // run has waited on the pump once (OnPump), their wait (Water.World.NextTick), as before.
    internal const int WaterStepsPerTick = 128;
    private static async Task<UndoResult?> ReverseEntry(Func<HashSet<long>?, JournalEntry?> select, bool redo, TimeSpan? timeout,
        ModContext? caller, HistoryGate? gate, BuildTransaction? rolling = null)
    {
        EnsurePump();
        var session = Lifecycle.ServerSession;
        var origin = Caller;
        var mod = ModContext.CurrentMod;
        var lifetime = mod ?? caller;  // (an await with no mod on its thread: the mod whose code asks)
        // A rollback waits on Kiln's pump only (Pumped): a mod's scheduler drops what it has queued when the mod unloads,
        // and the open group would never be closed.
        var run = new HistoryRun(_history, mod, cleanup: lifetime?.Unloading == true)
            { Gate = gate, Session = session, Origin = origin, Pumped = rolling is not null };
        if (gate is not null) gate.Mod = lifetime;
        if (lifetime is not null && !lifetime.TryOnRetiring(run.Retired)) return null;
        try
        {
            rolling?.RollbackStarted();
            if (!run.Queue.TryEnter(run)) await new HistoryWait(run);
            if (run.Dropped) return null;  // its mod unloaded while it waited: the newest entry may be the next load's
            // (the queue ends at a server stop; the session and phase are checked once there is something to reverse, as before)
            if (run.Queue.Ended) throw new BuildException("history: the server world ended before the reversal began", BuildNative.Unavailable);
            var e = select(run.Only);
            if (e is null) return null;
            // canceled while it waited for its turn (or before): nothing is written
            if (gate?.Canceled == true) return (e.Reversal ?? new JournalReversal(e, redo)).Refused(HistoryRefusal.Canceled);
            var revision = Journal.Revision(e.Owner);
            var limit = timeout ?? TimeSpan.FromSeconds(20);
            foreach (var c in e.Cells)
            {
                var since = Build.Elapsed;
                while (!IsLoaded(c.Box))
                {
                    if (Build.Elapsed - since >= limit)
                        throw new BuildException($"history: the voxel tiles under {c.Box} did not load", BuildNative.Unavailable);
                    await new HistoryWait(run);
                    if (run.Dropped) return null;
                    if (Ended(run, session)) throw new BuildException("history: the server world ended during reversal", BuildNative.Unavailable);
                    if (gate?.Canceled == true) return (e.Reversal ?? new JournalReversal(e, redo)).Refused(HistoryRefusal.Canceled);
                }
            }
            Ensure("Build history");
            // A run that stopped partway left its reversal with the entry: this one goes on with it (JournalEntry.Reversal).
            // Every part is asked about before this run keeps or writes anything: a refusal leaves history as it was.
            var next = e.Reversal ?? new JournalReversal(e, redo);
            var no = gate?.Refuses(next);
            if (run.Dropped) return null;  // a BasePermission that ended its own mod: nothing has been written
            if (no is { } refused) return next.Refused(refused);
            // Loading can yield, and a BasePermission is a mod's code: an edit/configuration may have evicted or
            // invalidated this record in the meantime.
            if (rolling is null ? !Journal.Holds(e, redo) : !rolling.IsOpen) return null;
            var reversal = run.Reversal = e.Reversal = next;
            reversal.RollingBack = rolling is not null;
            // Once: history takes the reversal (for a rollback the group is closed and history takes nothing).
            void Record()
            {
                if (reversal.Recorded) return;
                if (rolling is null) Journal.Reversed(e!, reversal.Inverse, redo, revision);
                else rolling.RolledBack();
                reversal.Recorded = true;
            }
            run.Took = ++reversal.Turn; reversal.Stopped = false; reversal.ItemsTimeout = timeout ?? TimeSpan.FromSeconds(20);
            reversal.BeginRun();
            var waitStart = Build.Elapsed;
            TimeSpan? tilesSince = null;
            var waterSteps = 0;
            // The call's own pace, else the one the entry's edit had (since 1.0); null: the server's job pace, as before.
            var pace = gate?.Pace ?? e.Pace;
            var left = pace?.PerTick ?? _jobSettings.CellsPerTick;
            var started = pace?.Start() ?? 0;
            while (!reversal.Done)
            {
                if (Ended(run, session))
                    throw new BuildException("history: the server world ended during reversal", BuildNative.Unavailable);
                // (once history has recorded it everything is written: only the gives of a container's items are awaited)
                if (gate?.Canceled == true && !reversal.Recorded) return reversal.Refused(HistoryRefusal.Canceled);
                var budget = Math.Max(left, 0);
                // Jobs pause while the server is behind (TickSlow). A reversal goes on, so that it never hangs, but one with
                // a pace of its own goes no faster than the server's then, one slice a tick (since 1.0).
                var slowed = pace is not null && TickSlow;
                var slice = pace?.Slice(budget) ?? budget;
                if (slowed) slice = Math.Min(slice, _jobSettings.CellsPerTick);
                // (the first slice of a tick may split a block the whole tick's cells cannot hold)
                var count = reversal.Step(slice, left >= (pace?.PerTick ?? _jobSettings.CellsPerTick), gate);
                if (reversal.Denied is { } denied) return reversal.Refused(denied);
                if (count == 0 && !reversal.Done)
                {
                    if (reversal.WaitingForItems)
                    {
                        // Everything but the gives is done: history records the reversal now (the inverse leaves each
                        // container whose items are not known yet alone), so that nothing (the calling mod unloading
                        // while the gives run, which drops this method's continuation and gives up its turn: ItemsTick)
                        // leaves the entry to be reversed, and its props and items put back, a second time by the run
                        // that gets the turn. Since 0.2.0-dev.32.18.
                        Record();
                        // A restore ends itself (its container's inventory not ready by ItemsTimeout, else a tick or two
                        // for the gives); this bound only stops a give whose answer never comes.
                        if (Build.Elapsed - waitStart >= Twice(limit))
                            reversal.GiveUpItems("the items of a container put back were not all given back in time");
                        else if (run.Cleanup || run.Pumped) await new HistoryWait(run);
                        else await ItemsTick(run);
                        if (run.Gone) return null;
                        continue;
                    }
                    if (reversal.WaitingToSettle)
                    {
                        await new HistoryWait(run);
                        reversal.Settled();
                        waitStart = Build.Elapsed;
                        waterSteps = 0;
                        left = pace?.PerTick ?? _jobSettings.CellsPerTick;
                        started = pace?.Start() ?? 0;
                        continue;
                    }
                    if (reversal.WaitingForWater)
                    {
                        if (Build.Elapsed - waitStart >= limit)
                            throw new BuildException("history: that water isn't loaded yet (timed out)", BuildNative.Unavailable);
                        waterSteps = 0;
                        if (OnPump(run)) await new HistoryWait(run); else await WaterTick(run);
                        if (run.Gone) return null;  // the next run goes on with it
                        started = pace?.Start() ?? 0;
                        continue;
                    }
                    // This tick's cells are used (or what is left holds no whole block): go on next tick.
                    if (!reversal.NeedsRoom)
                    {
                        // A voxel tile streamed out between steps: wait for it, as for the first load.
                        tilesSince ??= Build.Elapsed;
                        if (Build.Elapsed - tilesSince.Value >= limit)
                            throw new BuildException("history: a voxel tile unloaded during reversal", BuildNative.Unavailable);
                    }
                    await new HistoryWait(run);
                    waterSteps = 0;
                    left = pace?.PerTick ?? _jobSettings.CellsPerTick;
                    started = pace?.Start() ?? 0;
                    continue;
                }
                waitStart = Build.Elapsed; tilesSince = null;
                if (!reversal.StepWasWater)
                {
                    left -= count;
                    if (slowed || pace?.TimeUp(started) == true) left = 0;  // (time: checked between slices, as a job's)
                }
                // Bound water reversal work too, including histories joined to ordinary voxel transactions.
                else if (++waterSteps >= WaterStepsPerTick && !reversal.Done)
                {
                    waterSteps = 0;
                    if (OnPump(run)) await new HistoryWait(run); else await WaterTick(run);
                    if (run.Gone) return null;
                    started = pace?.Start() ?? 0;
                }
            }
            Record();
            return reversal.Result;
        }
        finally
        {
            // Whether it finished or stopped: history, then the run's event, then the next turn (HistoryEvents.cs).
            if (lifetime is not null) lifetime.Retiring -= run.Retired;
            Leave(run);
            rolling?.RollbackEnded();
        }
    }

    // Twice a timeout, held inside TimeSpan's range (its limit, not Kiln's): TimeSpan.MaxValue ("until it is done", as
    // Build.Load takes it) stays a wait without an end; doubled, it threw OverflowException.
    // Timeout.InfiniteTimeSpan (a job's LoadTimeout may be it since 0.2.0-dev.32.18) is no end too, not a wait already over.
    private static TimeSpan Twice(TimeSpan t) =>
        t == Timeout.InfiniteTimeSpan ? TimeSpan.MaxValue : t.Ticks > long.MaxValue / 2 ? TimeSpan.MaxValue : t.Ticks < long.MinValue / 2 ? TimeSpan.MinValue : TimeSpan.FromTicks(t.Ticks * 2);

    private static bool Ended(HistoryRun run, long session) =>
        run.Queue.Ended || session != Lifecycle.ServerSession || Lifecycle.Phase is ServerPhase.Stopping or ServerPhase.Idle;

    // Whether the run's next water wait is on Kiln's pump too (HistoryWait). A run the pump has resumed once (its turn, a
    // slice of blocks, the ticks after a cut) goes on outside its mod's SynchronizationContext, and the mod's scheduler
    // completes its tasks inside it: .NET would then go on in the thread pool, where the game's water can't be read.
    private static bool OnPump(HistoryRun run) => run.Cleanup || run.Pumped || run.Mod is not null && SynchronizationContext.Current is null;

    // A water step's wait, as before 0.2.0-dev.32.18: the starting mod's scheduler, else Kiln's service tick. A mod's
    // scheduler drops the continuation when the mod unloads; the run then gives up its turn (HistoryRun.Retired), so if it
    // ever comes back it queues for the turn again rather than interleave with the run that has it.
    // (An undo asked from a mod's OnUnload is its cleanup and has to finish: since 1.0 that one waits on Kiln's pump.)
    private static async Task WaterTick(HistoryRun run)
    {
        run.Away = true;
        run.ModWait = run.Mod is not null;
        var previous = ModAttribution.Capture();
        previous.SwitchTo(run.Mod);
        Task tick;
        try { tick = Kiln.Water.World.NextTick(); }
        finally { previous.Restore(); }
        await tick;
        run.Away = run.ModWait = false;
        if (run.Left) return;
        // (an ended queue: the caller's next check fails the run)
        if (!run.Queue.Ended && !run.Queue.Holds(run) && !run.Queue.TryEnter(run)) await new HistoryWait(run);
    }

    // The wait for the gives of a container put back (since 0.2.0-dev.32.18; JournalItems.cs): JournalItems.IO's next
    // tick, awaited in the caller's context, so the starting mod's scheduler drops the continuation when that mod unloads.
    // As for water, the run then gives up its turn (HistoryRun.Retired), and never holds the queue for good: its entry is
    // in history before this wait (ReverseEntry), so the run that gets the turn never reverses it a second time, and the
    // restores go on on Kiln's own ticks (JournalItems.Restore). A continuation that does come back (no mod scheduler
    // under it) queues for the turn again before it goes on.
    private static async Task ItemsTick(HistoryRun run)
    {
        run.Away = true;
        run.ModWait = run.Mod is not null;
        await JournalItems.IO.NextTick();
        run.Away = run.ModWait = false;
        if (run.Left) return;
        // (an ended queue: the caller's next check fails the run)
        if (!run.Queue.Ended && !run.Queue.Holds(run) && !run.Queue.TryEnter(run)) await new HistoryWait(run);
    }

    // Resumes the reversals that waited for this tick, each as the mod that started it (Kiln once that mod unloaded).
    private static void RunHistorySteps()
    {
        var due = _history.TakeDue();
        if (due is null) return;
        foreach (var (run, resume) in due)
        {
            var previous = ModAttribution.Capture();
            previous.SwitchTo(run.Mod);
            try { resume(); }
            finally { previous.Restore(); }
        }
    }

    // A server stop: every waiting reversal resumes now and fails (Ended), so none runs in a later session.
    private static void EndHistory()
    {
        var ended = _history;
        _history = new();
        // One that waits elsewhere (water, a container's items) comes back in another session or never: it ends here.
        var away = ended.Holder is { Away: true } holder ? holder : null;
        var parked = ended.End();
        if (away is not null) Leave(away);
        foreach (var (run, resume) in parked)
        {
            var previous = ModAttribution.Capture();
            previous.SwitchTo(run.Mod);
            try { resume(); }
            finally { previous.Restore(); }
        }
    }
}

// One undo/redo in the history queue (since 0.2.0-dev.32.18).
internal sealed class HistoryRun(HistoryQueue queue, ModContext? mod, bool cleanup)
{
    internal readonly HistoryQueue Queue = queue;
    // The mod that started it, while loaded: its steps run as that mod (null: as Kiln).
    internal ModContext? Mod = mod;
    // Asked from its mod's OnUnload.
    internal bool Cleanup => cleanup;
    // Waits on Kiln's pump only, never on its mod's scheduler or context (BuildTransaction.Rollback).
    internal bool Pumped;
    internal long Session;
    internal string Origin = "";  // the caller, for its event
    // It waits for another tick than the pump's (WaterTick, ItemsTick): a server stop does not resume it.
    internal bool Away;
    // It waits on that mod's scheduler (WaterTick) or in its context (ItemsTick), which drop the continuation when it unloads.
    internal bool ModWait;
    // It has ended: history has what it did and its event is out (Build.Leave). Should its continuation come back
    // after all, it answers null, or as every run of an ended queue.
    internal bool Left;
    internal bool Gone => Overtaken || Left && !Queue.Ended;
    internal Action? Resume;  // parked while it waits for its turn
    internal JournalReversal? Reversal;  // what it writes; null until it starts
    internal int Took;  // the turn of that reversal it took (JournalReversal.Turn)
    // Another run has gone on with the reversal this one began.
    internal bool Overtaken => Reversal is { } r && r.Turn != Took;
    // Since 1.0, at its mod's unload, when it has not started: a run the mod asked for answers null, one asked from its
    // OnUnload (its cleanup) still runs, on the entries there were then.
    internal bool Dropped;
    internal HashSet<long>? Only;
    // What it asks before it writes (BuildHistoryOptions); null for the calls without options.
    internal HistoryGate? Gate;
    internal void Retired()
    {
        Mod = null;
        Gate?.Unloaded();
        if (Reversal is null)
        {
            if (cleanup) Only = Journal.Ids();
            else Dropped = true;
        }
        // That mod's scheduler drops the water or items wait's continuation: give the turn to the next run.
        if (ModWait) Build.Leave(this);
    }
}

// The undo/redo queue of one server session: one run holds the turn; the rest wait in call order. Tick thread only.
internal sealed class HistoryQueue
{
    private readonly Queue<HistoryRun> _waiting = new();
    private List<(HistoryRun Run, Action Resume)> _due = [];
    private HistoryRun? _holder;
    internal bool Ended { get; private set; }

    internal HistoryRun? Holder => _holder;
    internal bool Holds(HistoryRun run) => ReferenceEquals(_holder, run);

    internal bool TryEnter(HistoryRun run)
    {
        if (!Ended && _holder is null && _waiting.Count == 0) { _holder = run; return true; }
        _waiting.Enqueue(run);
        return false;
    }

    // A run waits: for its turn (it is queued), else for the next tick. False once the queue ended (a server stop).
    internal bool Park(HistoryRun run, Action resume)
    {
        if (Ended) return false;
        if (Holds(run)) _due.Add((run, resume));
        else run.Resume = resume;
        return true;
    }

    // Resumes a run of an ended queue at the next tick, where its check fails it.
    internal void Later(HistoryRun run, Action resume) => _due.Add((run, resume));

    // Idempotent: only the holder gives the turn away, to the run queued first.
    internal void Release(HistoryRun run)
    {
        if (!Holds(run)) return;
        _holder = null;
        if (Ended || _waiting.Count == 0) return;
        var next = _waiting.Dequeue();
        _holder = next;
        if (next.Resume is { } resume) { next.Resume = null; _due.Add((next, resume)); }
    }

    internal List<(HistoryRun Run, Action Resume)>? TakeDue()
    {
        if (_due.Count == 0) return null;
        var due = _due;
        _due = [];
        return due;
    }

    internal List<(HistoryRun Run, Action Resume)> End()
    {
        Ended = true;
        _holder = null;
        var all = TakeDue() ?? [];
        while (_waiting.TryDequeue(out var run))
            if (run.Resume is { } resume) { run.Resume = null; all.Add((run, resume)); }
        return all;
    }
}

// Awaits Kiln's job pump: the next tick, or the run's turn in the history queue.
internal readonly struct HistoryWait(HistoryRun run) : System.Runtime.CompilerServices.ICriticalNotifyCompletion
{
    public HistoryWait GetAwaiter() => this;
    public bool IsCompleted => false;
    public void GetResult() { }
    public void OnCompleted(Action continuation) => UnsafeOnCompleted(continuation);
    public void UnsafeOnCompleted(Action continuation)
    {
        Build.EnsurePump();
        if (!run.Queue.Park(run, continuation)) Build.CurrentHistory.Later(run, continuation);
    }
}
