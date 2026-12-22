// SPDX-License-Identifier: MIT
// A bounded set of cell boxes that together cover everything added to it, and as little else as is cheap (Kiln 1.0): the
// zone questions of a reversal ask these joined boxes before the parts themselves.
namespace Kiln;

internal sealed class BoxSet
{
    /// <summary>How many boxes at most. Past it the two whose joined box adds the fewest cells become one.</summary>
    internal const int Max = 64;

    private readonly List<CellBox> _boxes = new();

    internal IReadOnlyList<CellBox> Boxes => _boxes;

    internal void Add(CellBox box)
    {
        if (box.IsEmpty) return;
        foreach (var b in _boxes)
            if (Volume(Join(b, box)) == Volume(b)) return;  // inside one already
        // joined while joining adds no cell beyond the two (neighbours of one shape, a box round an older one)
        for (var i = 0; i < _boxes.Count;)
        {
            var joined = Join(_boxes[i], box);
            if (Added(_boxes[i], box) > 0) { i++; continue; }
            box = joined; _boxes.RemoveAt(i); i = 0;
        }
        _boxes.Add(box);
        if (_boxes.Count > Max) JoinCheapest();
    }

    private void JoinCheapest()
    {
        int a = 0, b = 1;
        var least = long.MaxValue;
        for (var i = 0; i < _boxes.Count; i++)
        for (var j = i + 1; j < _boxes.Count; j++)
        {
            var added = Added(_boxes[i], _boxes[j]);
            if (added < least) { least = added; a = i; b = j; }
        }
        var joined = Join(_boxes[a], _boxes[b]);
        _boxes.RemoveAt(b); _boxes.RemoveAt(a);
        Add(joined);  // it may take others in
    }

    // The cells the box round both holds beyond the two.
    private static long Added(CellBox a, CellBox b) => Volume(Join(a, b)) - Volume(a) - Volume(b) + Shared(a, b);

    private static long Volume(CellBox b) => b.Count;

    private static long Shared(CellBox a, CellBox b)
    {
        long x = Math.Min(a.X + a.SizeX, b.X + b.SizeX) - Math.Max(a.X, b.X);
        long y = Math.Min(a.Y + a.SizeY, b.Y + b.SizeY) - Math.Max(a.Y, b.Y);
        long z = Math.Min(a.Z + a.SizeZ, b.Z + b.SizeZ) - Math.Max(a.Z, b.Z);
        return x <= 0 || y <= 0 || z <= 0 ? 0 : x * y * z;
    }

    internal static bool Intersects(CellBox a, CellBox b) => Shared(a, b) > 0;

    internal static CellBox Join(CellBox a, CellBox b)
    {
        int x = Math.Min(a.X, b.X), y = Math.Min(a.Y, b.Y), z = Math.Min(a.Z, b.Z);
        return new(x, y, z, Math.Max(a.X + a.SizeX, b.X + b.SizeX) - x, Math.Max(a.Y + a.SizeY, b.Y + b.SizeY) - y,
            Math.Max(a.Z + a.SizeZ, b.Z + b.SizeZ) - z);
    }
}
