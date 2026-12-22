// SPDX-License-Identifier: MIT
// Where a history entry changes the world (JournalInfo.Box / Boxes, since 1.0). Kept with the entry and grown as parts are
// added: the cells each patch changes, the cell of each prop, and (folded in at the next look, as a water edit fills its
// patches after adding them) the water cells. Only taking a part back makes it walk the parts again.
using System.Collections.ObjectModel;

namespace Kiln;

internal sealed partial class JournalEntry
{
    private BoxSet? _bounds;
    // The cell each placed prop went to, for one whose state could not be read.
    private Dictionary<EntityId, CellPos>? _placedAt;
    private int _boundedWater;  // Water[0.._boundedWater) is in _bounds
    private bool _boundsStale;
    private ReadOnlyCollection<CellBox>? _boxes;

    private void Bound(CellBox box)
    {
        (_bounds ??= new()).Add(box);
        _boxes = null;
    }

    private void BoundCell(CellPos c) => Bound(new(c.X, c.Y, c.Z, 1, 1, 1));

    private CellBox? BoundCells(CellBox box, Voxel[] before, Voxel[] after)
    {
        var changed = HistoryPart.Round(box, box, i => before[i] != after[i]);
        if (changed is { } cells) Bound(cells);
        return changed;
    }

    // The cell a placed prop went to; null when neither the placement nor its state says.
    internal CellPos? PlacedCell(EntityId id) =>
        _placedAt is not null && _placedAt.TryGetValue(id, out var cell) ? cell
        : PlacedState.TryGetValue(id, out var p) ? Build.CellOf(p.Position) : null;

    private void BoundPlaced(EntityId id)
    {
        if (PlacedCell(id) is { } cell) BoundCell(cell);
    }

    // The column of cells a water patch changes.
    private void BoundWater(WaterPatch patch)
    {
        int first = -1, last = -1;
        for (var i = 0; i < patch.Credits.Length; i++)
        {
            if (patch.Credits[i] == 0 && patch.Before[i] == patch.After[i]) continue;
            if (first < 0) first = i;
            last = i;
        }
        if (first >= 0) Bound(patch.Box with { Y = patch.Box.Y + first, SizeY = last - first + 1 });
    }

    // A water patch that may be in _bounds already has been written to again.
    internal void WaterChanged() => _boundedWater = 0;

    // Together they cover everything the entry changes; empty when nothing of it has a place in the world.
    internal IReadOnlyList<CellBox> Boxes
    {
        get
        {
            if (_boundsStale)
            {
                _boundsStale = false; _bounds = null; _boxes = null; _boundedWater = 0;
                foreach (var (box, before, after) in Cells) BoundCells(box, before, after);
                foreach (var id in Placed) BoundPlaced(id);
                foreach (var p in Removed) BoundCell(Build.CellOf(p.Position));
            }
            for (; _boundedWater < Water.Count; _boundedWater++) BoundWater(Water[_boundedWater]);
            return _boxes ??= _bounds is null ? ReadOnlyCollection<CellBox>.Empty : Array.AsReadOnly(_bounds.Boxes.ToArray());
        }
    }

    // The box round all of them; null when there are none.
    internal static CellBox? Around(IReadOnlyList<CellBox> boxes)
    {
        if (boxes.Count == 0) return null;
        var around = boxes[0];
        for (var i = 1; i < boxes.Count; i++) around = BoxSet.Join(around, boxes[i]);
        return around;
    }
}
