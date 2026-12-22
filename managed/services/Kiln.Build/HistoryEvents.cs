// SPDX-License-Identifier: MIT
// Since 1.0 every run of an undo or redo that wrote something posts one BuildEditEvent: a run that finished, and one that
// stopped partway (a refusal, a cancellation, a timeout or another exception, its mod unloading, the server stopping). Its
// box and counts are that run's own, so the events of one entry's runs add up to what was written. As before 1.0, a run
// that finished posts one also when it wrote nothing.
namespace Kiln;

internal sealed partial class JournalReversal
{
    // What the current run has written. The result's counts are the whole reversal's, over every run of it.
    private sealed class RunWrites(int placed, int removed, int states)
    {
        internal readonly int Placed = placed, Removed = removed, States = states;  // the inverse's counts when it began
        internal CellBox? Box, CellsBox;
        internal long Cells;
        internal int Blocks;
        internal bool Verified = true, Kept;
        internal double Milliseconds;

        // Before the write, so that an exception out of it (which leaves unknown what was written) is not passed over.
        internal void Reached(CellBox box) => Box = Box is { } b ? BoxSet.Join(b, box) : box;
    }
    private RunWrites _run = new(0, 0, 0);

    internal void BeginRun() => _run = new(Inverse.Placed.Count, Inverse.Removed.Count, Inverse.States.Count);

    /// <summary>The current run as an event; null when it wrote nothing and has not finished.</summary>
    internal BuildEditEvent? RunEvent(string origin, bool finished)
    {
        var placed = Inverse.Placed.Skip(_run.Placed).ToList();
        var removed = Inverse.Removed.Skip(_run.Removed).ToList();
        foreach (var id in placed)
            if (Inverse.PlacedCell(id) is { } cell) _run.Reached(new(cell.X, cell.Y, cell.Z, 1, 1, 1));
        foreach (var p in removed)
        {
            var cell = Build.CellOf(p.Position);
            _run.Reached(new(cell.X, cell.Y, cell.Z, 1, 1, 1));
        }
        var wrote = _run.Box is not null || placed.Count > 0 || removed.Count > 0 || Inverse.States.Count > _run.States;
        if (!wrote && !finished) return null;
        var cells = _run.CellsBox is { } box
            ? new BuildResult(_run.Cells, _run.Blocks, _run.Verified, _run.Kept, box, _run.Milliseconds) : null;
        return new(redo ? BuildEditKind.Redo : BuildEditKind.Undo, _run.Box ?? default, EntityId.None, origin,
            (redo ? "redo " : "undo ") + entry.Label, cells, placed, removed.ConvertAll(p => p.Entity), 0, historyChanged: wrote)
            { ReversedId = entry.Id };
    }
}

public static partial class Build
{
    // The end of a run that began to write: history keeps what is left with the entry, then its event goes out, while the
    // run still has the turn (an undo a handler asks for waits for it).
    private static void Settle(HistoryRun run)
    {
        if (run.Reversal is not { } reversal || run.Overtaken) return;
        var finished = reversal.Recorded;  // (recording a redo that the owner's edits have dropped does not finish it)
        Journal.Stopped(reversal);  // (nothing once recorded)
        // (another session: the listeners of this one have nothing to do with the old world)
        if (run.Session != Lifecycle.ServerSession || !Events.HasSubscribers<BuildEditEvent>()) return;
        if (reversal.RunEvent(run.Origin, finished) is { } e) Events.Post(e);
    }

    // Once a run: when it returns or throws, or earlier when its continuation may never come back (HistoryRun.Retired,
    // EndHistory).
    internal static void Leave(HistoryRun run)
    {
        if (run.Left) return;
        run.Left = true;
        try { Settle(run); }
        finally { run.Queue.Release(run); }
    }
}
