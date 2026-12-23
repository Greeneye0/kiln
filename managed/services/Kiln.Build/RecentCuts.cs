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

    // One set of boxes a tick, its place used again Ticks ticks later: bounded, and nothing older is looked at.
    private static readonly (ulong Step, BoxSet? Boxes)[] Cuts = new (ulong, BoxSet?)[Ticks];
    private static long _session;

    /// <summary>A cell water can be in.</summary>
    internal static bool Open(Voxel v) => v.IsAir && !v.IsBuilding;

    /// <summary>Notes the cells a write opened. <paramref name="cells"/>: the new values, in the box's order;
    /// <paramref name="mask"/>: empty, or true where written; <paramref name="was"/>: the cells before, or empty when not
    /// known (then every open cell written counts).</summary>
    internal static void Note(CellBox box, ReadOnlySpan<Voxel> cells, ReadOnlySpan<bool> mask, ReadOnlySpan<Voxel> was)
    {
        int x0 = int.MaxValue, y0 = int.MaxValue, z0 = int.MaxValue, x1 = int.MinValue, y1 = int.MinValue, z1 = int.MinValue;
        for (int z = 0, i = 0; z < box.SizeZ; z++)
        for (var y = 0; y < box.SizeY; y++)
        for (var x = 0; x < box.SizeX; x++, i++)
        {
            if (!Open(cells[i]) || !mask.IsEmpty && !mask[i] || !was.IsEmpty && Open(was[i])) continue;
            x0 = Math.Min(x0, x); x1 = Math.Max(x1, x);
            y0 = Math.Min(y0, y); y1 = Math.Max(y1, y);
            z0 = Math.Min(z0, z); z1 = Math.Max(z1, z);
        }
        if (x1 >= x0) Note(new CellBox(box.X + x0, box.Y + y0, box.Z + z0, x1 - x0 + 1, y1 - y0 + 1, z1 - z0 + 1));
    }

    /// <summary>Notes a box whose cells may all have been opened.</summary>
    internal static void Note(CellBox box)
    {
        Forget();
        var step = ServiceTick.Step;
        ref var slot = ref Cuts[step % Ticks];
        if (slot.Boxes is null || slot.Step != step) slot = (step, new BoxSet());
        slot.Boxes!.Add(box);
    }

    /// <summary>The step from which water may be written in <paramref name="reach"/>: past the current one while a cut
    /// there is young, 0 when none is.</summary>
    internal static ulong ReadyAt(CellBox reach)
    {
        Forget();
        var now = ServiceTick.Step;
        ulong ready = 0;
        foreach (var (step, boxes) in Cuts)
        {
            if (boxes is null || step > now || now - step >= Ticks || step + Ticks <= ready) continue;
            foreach (var cut in boxes.Boxes)
                if (BoxSet.Intersects(cut, reach)) { ready = step + Ticks; break; }
        }
        return ready;
    }

    // A world that ended takes its cuts with it.
    private static void Forget()
    {
        if (_session == Lifecycle.ServerSession) return;
        Array.Clear(Cuts);
        _session = Lifecycle.ServerSession;
    }
}
