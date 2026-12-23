// SPDX-License-Identifier: MIT
// Since 1.0: the cells Kiln's own edits opened in the last ticks. For some ticks after a cell is cut the game's water does
// not see it: an add there takes nothing, or puts the water a cell up, where it runs off (measured on 33.26: 4 to 6 ticks).
// Every writer of kiln.build here notes the box of the cells it opened, and Water.Fill and Water.Pour wait before they
// write where such a box is this young. Tick thread.
namespace Kiln;

internal static class RecentCuts
{
    /// <summary>The ticks a cut is waited out, as undo, redo and rollback do.</summary>
    internal const int Ticks = 8;

    // One reused set of boxes a tick, cleared and reused Ticks ticks later: bounded (at most Ticks sets of BoxSet.Max
    // boxes each, zero heap allocation per write or lookup after warmup), and nothing older is looked at.
    private static readonly (ulong Step, CellBox Bounds, BoxSet? Boxes)[] Cuts = new (ulong, CellBox, BoxSet?)[Ticks];
    private static long _session;
    private static int _generation;
    // Highest step + Ticks of any noted cut: ReadyAt returns 0 in O(1) when no cut is young.
    private static ulong _readyUntil;

    /// <summary>A cell water can be in (fill == 0 and material &lt; 128).</summary>
    internal static bool Open(Voxel v) => (v.Raw & 0xFF80) == 0;

    /// <summary>Notes the cells a write opened. <paramref name="cells"/>: the new values, in the box's order;
    /// <paramref name="mask"/>: empty, or true where written; <paramref name="was"/>: the cells before, or empty when not
    /// known (then every open cell written counts).</summary>
    internal static void Note(CellBox box, ReadOnlySpan<Voxel> cells, ReadOnlySpan<bool> mask, ReadOnlySpan<Voxel> was)
    {
        int x0 = int.MaxValue, y0 = int.MaxValue, z0 = int.MaxValue, x1 = int.MinValue, y1 = int.MinValue, z1 = int.MinValue;
        var hasMask = !mask.IsEmpty;
        var hasWas = !was.IsEmpty;
        for (int z = 0, i = 0; z < box.SizeZ; z++)
        for (var y = 0; y < box.SizeY; y++)
        for (var x = 0; x < box.SizeX; x++, i++)
        {
            if ((cells[i].Raw & 0xFF80) != 0) continue;
            if (hasMask && !mask[i]) continue;
            if (hasWas && (was[i].Raw & 0xFF80) == 0) continue;
            if (x < x0) x0 = x;
            if (x > x1) x1 = x;
            if (y < y0) y0 = y;
            if (y > y1) y1 = y;
            if (z < z0) z0 = z;
            if (z > z1) z1 = z;
        }
        if (x1 >= x0) Note(new CellBox(box.X + x0, box.Y + y0, box.Z + z0, x1 - x0 + 1, y1 - y0 + 1, z1 - z0 + 1));
    }

    /// <summary>Notes a box whose cells may all have been opened.</summary>
    internal static void Note(CellBox box)
    {
        if (box.IsEmpty) return;
        Forget();
        var step = ServiceTick.Step;
        ref var slot = ref Cuts[step % Ticks];
        if (slot.Boxes is null) slot = (step, box, new BoxSet());
        else if (slot.Step != step || slot.Boxes.Count == 0) { slot.Boxes.Clear(); slot.Step = step; slot.Bounds = box; }
        else slot.Bounds = BoxSet.Join(slot.Bounds, box);
        slot.Boxes.Add(box);
        var until = step + Ticks;
        if (until > _readyUntil) _readyUntil = until;
    }

    /// <summary>The step from which water may be written in <paramref name="reach"/>: past the current one while a cut
    /// there is young, 0 when none is.</summary>
    internal static ulong ReadyAt(CellBox reach)
    {
        Forget();
        var now = ServiceTick.Step;
        if (now >= _readyUntil) return 0;
        ulong ready = 0;
        foreach (var (step, bounds, boxes) in Cuts)
        {
            if (boxes is null || boxes.Count == 0 || step > now || now - step >= Ticks || step + Ticks <= ready) continue;
            if (!BoxSet.Intersects(bounds, reach)) continue;
            foreach (var cut in boxes.Span)
                if (BoxSet.Intersects(cut, reach)) { ready = step + Ticks; break; }
        }
        return ready;
    }

    // A world or service-tick generation that ended takes its cuts with it.
    private static void Forget()
    {
        if (_session == Lifecycle.ServerSession && _generation == ServiceTick.Generation) return;
        foreach (var (_, _, boxes) in Cuts) boxes?.Clear();
        _readyUntil = 0;
        _session = Lifecycle.ServerSession;
        _generation = ServiceTick.Generation;
    }
}
