// SPDX-License-Identifier: MIT
namespace Kiln;

// Since 0.2.0-dev.32.18: which of an entry's cell patches can overlap a box, so composing a new patch (JournalEntry.Compose)
// does not scan every patch. Build.ApplyPatches and patch jobs journal one patch per engine block, so a big paste adds
// thousands of patches to one entry (or to a transaction's, through Append), and a scan of every earlier patch per
// addition was quadratic. The index maps buckets of cells to the patches whose box touches them; a patch that overlaps the
// box shares a bucket with it, so the candidates hold every overlapping patch. They are visited in patch order, as the
// scan visited them, so the composed result is the same, cell for cell (BuildPatchTests compares it with the scan).
internal sealed partial class JournalEntry
{
    // below this many patches the scan is cheaper than the index
    private const int IndexFrom = 32;
    // cells per bucket edge: a few engine blocks
    private const int BucketCells = 32;

    private Dictionary<(int X, int Y, int Z), List<int>>? _buckets;
    private int _bucketed;  // Cells[0.._bucketed) are in _buckets (Cells only grows where it is indexed: AddCells is its one
    // writer; DropCells is for a reversal's Literal record, which composes nothing and so is never indexed)
    private List<int>? _candidates;

    // The indices of the patches whose box shares a bucket with box, ascending and once each; null: scan every patch.
    private List<int>? Candidates(CellBox box)
    {
        if (Cells.Count < IndexFrom || box.IsEmpty) return null;
        if (_buckets is null || _bucketed > Cells.Count) { _buckets = new(); _bucketed = 0; }
        for (; _bucketed < Cells.Count; _bucketed++)
        {
            var b = Cells[_bucketed].Box;
            if (b.IsEmpty) continue;
            var (lo, hi) = Buckets(b);
            for (var z = lo.Z; z <= hi.Z; z++)
            for (var y = lo.Y; y <= hi.Y; y++)
            for (var x = lo.X; x <= hi.X; x++)
            {
                if (!_buckets.TryGetValue((x, y, z), out var list)) _buckets[(x, y, z)] = list = new();
                list.Add(_bucketed);
            }
        }
        var found = _candidates ??= new();
        found.Clear();
        var (qlo, qhi) = Buckets(box);
        for (var z = qlo.Z; z <= qhi.Z; z++)
        for (var y = qlo.Y; y <= qhi.Y; y++)
        for (var x = qlo.X; x <= qhi.X; x++)
            if (_buckets.TryGetValue((x, y, z), out var list)) found.AddRange(list);
        if (found.Count < 2) return found;
        found.Sort();
        var unique = 1;
        for (var i = 1; i < found.Count; i++)
            if (found[i] != found[unique - 1]) found[unique++] = found[i];
        found.RemoveRange(unique, found.Count - unique);
        return found;
    }

    // Whether the reversal of this entry puts something solid into the cell (a box of one).
    internal bool PutsSolid(CellBox cell)
    {
        var candidates = Candidates(cell);
        for (int k = 0, n = candidates?.Count ?? Cells.Count; k < n; k++)
        {
            var (box, before, after) = Cells[candidates?[k] ?? k];
            if (cell.X < box.X || cell.X >= box.End.X || cell.Y < box.Y || cell.Y >= box.End.Y || cell.Z < box.Z || cell.Z >= box.End.Z) continue;
            var i = box.Index(cell.X - box.X, cell.Y - box.Y, cell.Z - box.Z);
            if (before[i].IsSolid && before[i] != after[i]) return true;
        }
        return false;
    }

    private static ((int X, int Y, int Z) Lo, (int X, int Y, int Z) Hi) Buckets(CellBox b) =>
        ((Floor(b.X), Floor(b.Y), Floor(b.Z)),
         (Floor((int)Math.Min(int.MaxValue, (long)b.X + b.SizeX - 1)), Floor((int)Math.Min(int.MaxValue, (long)b.Y + b.SizeY - 1)),
          Floor((int)Math.Min(int.MaxValue, (long)b.Z + b.SizeZ - 1))));

    private static int Floor(int v) => (int)(v >= 0 ? v / BucketCells : -((-(long)v + BucketCells - 1) / BucketCells));
}
