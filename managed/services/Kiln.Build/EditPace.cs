// SPDX-License-Identifier: MIT
// An own pace (BuildOptions.CellsPerTick / MillisecondsPerTick): a job's and, since 1.0, that of the undo and redo of its
// history entry, or what BuildHistoryOptions sets for one call. One clock and one way to cut slices for both.
using System.Diagnostics;

namespace Kiln;

// Never both null (Of): no own pace is the server's.
internal sealed record EditPace(int? Cells, double? Milliseconds)
{
    // Stopwatch ticks now; a test sets its own.
    internal static Func<long> Clock = Stopwatch.GetTimestamp;

    // One slice is one native write: kiln_build.h bounds a write to 4,194,304 cells (voxel.cpp box_ok, kMaxCells), a limit
    // of the native call, not a pace. A bigger budget runs several slices.
    internal const int MaxSliceCells = 1 << 22;

    internal static EditPace? Of(int? cells, double? milliseconds) => cells is null && milliseconds is null ? null : new(cells, milliseconds);

    // Any count from 1 and any finite time above 0; no upper bound.
    internal static void Check(int? cells, double? milliseconds, string whose)
    {
        if (cells is < 1)
            throw new ArgumentOutOfRangeException("options", cells, $"{whose}CellsPerTick must be at least 1 (null sets none)");
        if (milliseconds is double ms && !(double.IsFinite(ms) && ms > 0))
            throw new ArgumentOutOfRangeException("options", ms, $"{whose}MillisecondsPerTick must be finite and above 0 (null sets no time bound)");
    }

    // The cells of a tick: no cell bound when only its time paces it.
    internal int PerTick => Cells ?? int.MaxValue;

    // The next slice's budget out of what the tick has left. A time-paced edit's slices are at most the server's
    // CellsPerTick (or one whole engine block, when that is more, so no slice after the first has to split one), so the
    // clock, checked between slices, is looked at often. It caps a slice, never the tick: more slices follow until the
    // time (or CellsPerTick) is used.
    internal int Slice(int left)
    {
        var slice = Math.Min(left, MaxSliceCells);
        if (Milliseconds is null) return slice;
        long edge = Build.BlockEdge;
        var block = (int)Math.Min(edge * edge * edge, MaxSliceCells);
        return Math.Min(slice, Math.Max(Build.JobSettings.CellsPerTick, block));
    }

    // The clock at the start of a tick's work, and whether its time has gone since.
    internal long Start() => Milliseconds is null ? 0 : Clock();
    internal bool TimeUp(long started) => Milliseconds is double ms && Stopwatch.GetElapsedTime(started, Clock()).TotalMilliseconds >= ms;
}
