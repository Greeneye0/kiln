// SPDX-License-Identifier: MIT
// Since 1.0. A pool levels out while it is drained, and water poured into one column runs on into columns whose turn has
// not come. A reversal that goes cell by cell and never past the recorded level then leaves part of the recorded volume
// undone. What the level kept from its cell is moved at the end, over the entry's own columns: poured into the lowest
// surface first, up to the highest surface recorded in its connected area, or drawn from the highest first, down to the
// lowest. Only recorded volume and never more of it; every write is asked about like any other water step and is part of
// the reversal's record.
namespace Kiln;

internal sealed partial class JournalReversal
{
    // One of the entry's columns in one direction.
    private sealed class SweptColumn
    {
        internal int X, Z;
        internal int Bottom = int.MaxValue, Top = int.MinValue;  // the span of its patches' boxes (Top exclusive)
        internal int Low = int.MaxValue, High = int.MinValue;    // the cells that held water (High exclusive)
        // Surfaces the patches recorded before their writes, in units above cell 0 (y * 256 + the cell's); null: dry. Held:
        // the highest. First: of the first patch that saw the column, before water that came back could be seen there.
        internal long? Held, First;
        internal bool Seen;
        internal bool Adds, Removes;  // the reversal writes water into it, takes water out of it
        internal long Target;   // the surface it may be brought to
        internal int Reach;     // the exclusive top of the cells looked at
        internal long Surface;  // as last looked at
        internal WaterRules[] Rules = [];
        internal WaterPatch? Record;  // what this run has written there and not yet put in the inverse
        internal CellBox Span => new(X, Bottom, Z, 1, Top - Bottom, 1);
        internal CellBox Looked => new(X, Low, Z, 1, Reach - Low, 1);
        internal SweptColumn For(long target, int reach) =>
            new() { X = X, Z = Z, Bottom = Bottom, Top = Top, Low = Low, High = High, Rules = Rules, Target = target, Reach = reach };
    }

    // One direction of the move: its columns are looked at, put in order, then written in that order; water flows while a
    // pass walks them, so another pass follows while one still moves water.
    private sealed class WaterSweep(bool pour, List<SweptColumn> columns)
    {
        internal readonly bool Pour = pour;
        internal readonly List<SweptColumn> Columns = columns;
        internal readonly List<string> Why = new();  // why a column was passed over
        internal bool Looking = true;
        internal int Next, Pass = 1;
        internal long Moved;  // units this pass
    }

    // A pass places most of what is left; a later one finds the room that flowing water has opened again since.
    private const int SweepPasses = 8;

    // Water the level kept the reversal from restoring cell by cell (or the game took less of), in units.
    private long _toPour, _toDraw;
    private bool _swept = entry.Water.Count == 0;
    private readonly List<WaterSweep> _sweeps = new();
    private readonly List<SweptColumn> _unrecorded = new();  // columns with a Record
    private (List<SweptColumn> Pour, List<SweptColumn> Draw)? _plan;

    // The columns of both directions, from the patches as they were recorded: worked out before the first water step
    // changes any credit.
    private (List<SweptColumn> Pour, List<SweptColumn> Draw) Plan => _plan ??= PlanSweeps(entry.Water);

    private static (List<SweptColumn>, List<SweptColumn>) PlanSweeps(IReadOnlyList<WaterPatch> patches)
    {
        var found = new Dictionary<(int X, int Z), SweptColumn>();
        var all = new List<SweptColumn>();
        foreach (var p in patches)
        {
            if (!found.TryGetValue((p.Box.X, p.Box.Z), out var c))
            {
                found[(p.Box.X, p.Box.Z)] = c = new() { X = p.Box.X, Z = p.Box.Z };
                all.Add(c);
            }
            c.Bottom = Math.Min(c.Bottom, p.Box.Y);
            c.Top = Math.Max(c.Top, p.Box.Y + p.Box.SizeY);
            if (p.Rules.Length > 0) c.Rules = WaterRules.Merge(c.Rules, p.Rules);
            long? surface = null;
            var saw = false;
            for (var i = 0; i < p.Credits.Length; i++)
            {
                // (a cell with neither water nor credit: dry, or one a reversal's record did not write)
                if (p.Before[i] == 0 && p.After[i] == 0 && p.Credits[i] == 0) continue;
                var y = p.Box.Y + i;
                saw = true;
                c.Low = Math.Min(c.Low, y);
                c.High = Math.Max(c.High, y + 1);
                if (p.Before[i] > 0) surface = y * (long)Water.UnitsPerCell + p.Before[i];
                c.Adds |= p.Credits[i] < 0;
                c.Removes |= p.Credits[i] > 0;
            }
            if (surface is { } top) c.Held = Math.Max(c.Held ?? long.MinValue, top);
            if (saw && !c.Seen) { c.Seen = true; c.First = surface; }
        }
        all.RemoveAll(c => c.High == int.MinValue);
        var pour = new List<SweptColumn>();
        var draw = new List<SweptColumn>();
        foreach (var area in Areas(all))
        {
            var highest = area.Max(c => c.Held);  // null: the area was dry before
            var lowest = area.Min(c => c.First ?? c.Low * (long)Water.UnitsPerCell);
            var reach = area.Max(c => c.High);
            foreach (var c in area)
            {
                if (c.Adds && highest is { } up)
                {
                    var target = Math.Min(up, c.Top * (long)Water.UnitsPerCell);
                    var cells = (int)((target + Water.UnitsPerCell - 1) / Water.UnitsPerCell);
                    pour.Add(c.For(target, Math.Min(c.Top, Math.Max(c.High, cells))));
                }
                if (c.Removes) draw.Add(c.For(Math.Max(lowest, c.Low * (long)Water.UnitsPerCell), Math.Min(c.Top, reach)));
            }
        }
        return (pour, draw);
    }

    // Columns side by side whose water overlapped in height: water moves between them.
    private static IEnumerable<List<SweptColumn>> Areas(List<SweptColumn> columns)
    {
        var at = columns.ToDictionary(c => (c.X, c.Z));
        var seen = new HashSet<SweptColumn>();
        var next = new Stack<SweptColumn>();
        foreach (var first in columns)
        {
            if (!seen.Add(first)) continue;
            var area = new List<SweptColumn>();
            next.Push(first);
            while (next.TryPop(out var c))
            {
                area.Add(c);
                foreach (var side in new[] { (c.X - 1, c.Z), (c.X + 1, c.Z), (c.X, c.Z - 1), (c.X, c.Z + 1) })
                    if (at.TryGetValue(side, out var o) && Math.Max(o.Low, c.Low) < Math.Min(o.High, c.High) && seen.Add(o))
                        next.Push(o);
            }
            yield return area;
        }
    }

    // What the main pass left to move, decided when its last patch is done. The same measure as an incomplete result:
    // a sampling's few units are not worth a walk over the columns.
    private void BeginSweeps()
    {
        if (WaterShort(_toDraw, _waterRecorded)) _sweeps.Add(new(false, Plan.Draw));  // drawing first, as the main pass
        if (WaterShort(_toPour, _waterRecorded)) _sweeps.Add(new(true, Plan.Pour));
        _swept = _sweeps.Count == 0;
    }

    private long Left(WaterSweep s) => s.Pour ? _toPour : _toDraw;

    // One step: one column looked at or written (the water pace counts it).
    private int StepSweep(HistoryGate? gate)
    {
        var s = _sweeps[0];
        if (Left(s) <= 0 || s.Next >= s.Columns.Count)
        {
            EndPass(s);
            return 1;
        }
        var c = s.Columns[s.Next];
        var (units, why) = Kiln.Water.World.Sample(c.Looked);
        if (units is null && why is "BudgetExceeded" or "FrameBudget" or "WorldNotReady")
        { WaitingForWater = true; return 0; }
        if (units is null) { s.Why.Add(why); s.Next++; return 1; }
        var surface = c.Low * (long)Water.UnitsPerCell;
        for (var i = units.Length - 1; i >= 0; i--)
            if (units[i] > 0) { surface = (c.Low + i) * (long)Water.UnitsPerCell + units[i]; break; }
        if (s.Looking) { c.Surface = surface; s.Next++; return 1; }

        var room = s.Pour ? c.Target - surface : surface - c.Target;
        var n = (int)Math.Min(Math.Min(room, Left(s)), int.MaxValue);
        if (n <= 0) { s.Next++; return 1; }
        // the cells the write reaches: up from the surface, or down from it
        var from = (int)Math.Floor((s.Pour ? surface : surface - n) / (double)Water.UnitsPerCell);
        var to = (int)Math.Ceiling((s.Pour ? surface + n : surface) / (double)Water.UnitsPerCell);
        var cells = new CellBox(c.X, from, c.Z, 1, Math.Max(1, to - from), 1);
        if (gate?.RefusesNow(HistoryBox.Of(HistoryPart.Footprint(cells)), HistoryPart.Ground) is { } no)
        { Denied = no; return 0; }
        if (Refusal(c.Rules, cells) is { Length: > 0 } refusal) { s.Why.Add(refusal); s.Next++; return 1; }

        // the record first, as every water step (an exception out of the write never loses it)
        if (c.Record is null)
        {
            Inverse.Water.EnsureCapacity(Inverse.Water.Count + _unrecorded.Count + 1);
            _unrecorded.EnsureCapacity(_unrecorded.Count + 1);
            var height = c.Top - c.Bottom;
            c.Record = new(c.Span, new ushort[height], new ushort[height]) { Rules = c.Rules };
            _unrecorded.Add(c);
        }
        Note(c, units, surface, s.Pour, n, 1);
        // the cell the game is asked at: the one the water goes on, or the top of what is there
        var aim = (int)Math.Floor((s.Pour ? surface : surface - 1) / (double)Water.UnitsPerCell);
        var center = Kiln.Water.Center(new(c.X, aim, c.Z));
        var radius = Kiln.Water.World.Grid.CellSize / 2;
        var result = s.Pour
            ? Kiln.Water.Writes.Add(center, n, radius, false)
            : Kiln.Water.Writes.Remove(center, n, radius);
        if (result.Status is WaterStatus.ChunkNotLoaded or WaterStatus.NotReady or WaterStatus.Budget && result.Units == 0)
        {
            Note(c, units, surface, s.Pour, n, -1);
            WaitingForWater = true; return 0;
        }
        var moved = Math.Clamp(result.Units, 0, n);
        if (moved != n) { Note(c, units, surface, s.Pour, n, -1); Note(c, units, surface, s.Pour, moved, 1); }
        if (s.Pour) _toPour -= moved; else _toDraw -= moved;
        s.Moved += moved;
        _waterRestored += moved; _waterMissing -= moved;
        if (result.Status != WaterStatus.Ok) s.Why.Add(Kiln.Water.Reason(result.Status));
        s.Next++;
        return 1;
    }

    // The end of looking (the columns go in order of their surfaces) or of a pass of writes.
    private void EndPass(WaterSweep s)
    {
        if (Left(s) > 0 && s.Looking)
        {
            var ordered = s.Pour ? s.Columns.OrderBy(c => c.Surface).ToList() : s.Columns.OrderByDescending(c => c.Surface).ToList();
            s.Columns.Clear();
            s.Columns.AddRange(ordered);
            s.Looking = false; s.Next = 0;
        }
        else if (Left(s) > 0 && s.Moved > 0 && s.Pass < SweepPasses)
        {
            s.Pass++; s.Moved = 0;
            s.Looking = true; s.Next = 0;
        }
        else
        {
            if (Left(s) > 0)
                foreach (var why in s.Why) Incomplete(why);
            _sweeps.RemoveAt(0);
            if (_sweeps.Count > 0) return;
            AddWaterRecord();
            _swept = true;
        }
    }

    // `amount` units written at the column's surface (poured up from it, or drawn down from it) go into its record cell by
    // cell, as the write's own cells would: sign 1 adds them, -1 takes them back.
    private static void Note(SweptColumn c, ushort[] looked, long surface, bool pour, int amount, int sign)
    {
        var record = c.Record!;
        var left = amount;
        var y = (int)Math.Floor((pour ? surface : surface - 1) / (double)Water.UnitsPerCell);
        for (; left > 0 && y >= c.Low && y < c.Top; y += pour ? 1 : -1)
        {
            var level = y - c.Low < looked.Length ? looked[y - c.Low] : (ushort)0;  // above what was looked at: dry
            var take = Math.Min(left, pour ? Water.UnitsPerCell - level : level);
            if (take <= 0) continue;
            left -= take;
            var i = y - c.Bottom;
            if (record.Credits[i] == 0) record.Before[i] = level;
            record.Credits[i] += sign * (pour ? take : -take);
            record.After[i] = (ushort)Math.Clamp((long)record.Before[i] + record.Credits[i], 0, ushort.MaxValue);
            if (record.Credits[i] == 0) record.Before[i] = record.After[i] = 0;
        }
    }

    // The columns still to be moved over, as the gate asks about them before the first write.
    private void SweepParts(List<HistoryPart> parts)
    {
        if (_swept) return;
        foreach (var c in Plan.Draw.Concat(Plan.Pour))
        {
            var asked = HistoryPart.Footprint(c.Looked);
            parts.Add(new(asked, HistoryPart.Ground, () => [HistoryBox.Of(asked)]));
        }
    }
}
