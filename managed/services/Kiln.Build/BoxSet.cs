// SPDX-License-Identifier: MIT
// A bounded set of cell boxes that together cover everything added to it, and as little else as is cheap (Kiln 1.0): a
// history entry keeps one (JournalInfo.Boxes), and the zone questions of a reversal ask its joined boxes before the parts.
namespace Kiln;

internal sealed class BoxSet
{
    /// <summary>How many boxes at most. Past it the two whose joined box adds the fewest cells become one.</summary>
    internal const int Max = 64;

    // _boxes[0.._count). For each, the other it joins most cheaply (_with) and what that adds (_adds), so that finding the
    // cheapest pair does not compare every pair again at each add (thousands of scattered parts come in one edit).
    private CellBox[] _boxes = new CellBox[4];
    private long[] _adds = new long[4];
    private int[] _with = new int[4];
    private int _count;

    internal int Count => _count;
    internal void Clear() => _count = 0;
    internal ReadOnlySpan<CellBox> Span => _boxes.AsSpan(0, _count);
    internal IReadOnlyList<CellBox> Boxes => new ArraySegment<CellBox>(_boxes, 0, _count);

    internal void Add(CellBox box)
    {
        if (box.IsEmpty) return;
        for (var i = 0; i < _count; i++)
            if (Join(_boxes[i], box).Count == _boxes[i].Count) return;  // inside one already
        // joined while joining adds no cell beyond the two (neighbours of one shape, a box round an older one)
        for (var i = 0; i < _count;)
        {
            if (Added(_boxes[i], box) > 0) { i++; continue; }
            box = Join(_boxes[i], box); RemoveAt(i); i = 0;
        }
        Insert(box);
        if (_count <= Max) return;
        var a = 0;
        for (var i = 1; i < _count; i++)
            if (_adds[i] < _adds[a]) a = i;
        var b = _with[a];
        var joined = Join(_boxes[a], _boxes[b]);
        RemoveAt(Math.Max(a, b)); RemoveAt(Math.Min(a, b));
        Add(joined);  // it may take others in
    }

    private void Insert(CellBox box)
    {
        if (_count == _boxes.Length)
        {
            var size = Math.Min(_count * 2, Max + 1);
            Array.Resize(ref _boxes, size); Array.Resize(ref _adds, size); Array.Resize(ref _with, size);
        }
        var n = _count++;
        _boxes[n] = box; _adds[n] = long.MaxValue; _with[n] = -1;
        for (var i = 0; i < n; i++)
        {
            var added = Added(_boxes[i], box);
            if (added < _adds[n]) { _adds[n] = added; _with[n] = i; }
            if (added < _adds[i]) { _adds[i] = added; _with[i] = n; }
        }
    }

    // The last box takes the freed place.
    private void RemoveAt(int at)
    {
        var last = --_count;
        _boxes[at] = _boxes[last]; _adds[at] = _adds[last]; _with[at] = _with[last];
        for (var i = 0; i < _count; i++)
        {
            if (_with[i] == at) Cheapest(i);  // its partner is the one removed
            else if (_with[i] == last) _with[i] = at;
        }
    }

    private void Cheapest(int of)
    {
        _adds[of] = long.MaxValue; _with[of] = -1;
        for (var i = 0; i < _count; i++)
            if (i != of && Added(_boxes[i], _boxes[of]) is var added && added < _adds[of]) { _adds[of] = added; _with[of] = i; }
    }

    // The cells the box round both holds beyond the two.
    private static long Added(CellBox a, CellBox b) => Join(a, b).Count - a.Count - b.Count + Shared(a, b);

    private static long Shared(CellBox a, CellBox b)
    {
        long x = Math.Min(a.X + a.SizeX, b.X + b.SizeX) - Math.Max(a.X, b.X);
        long y = Math.Min(a.Y + a.SizeY, b.Y + b.SizeY) - Math.Max(a.Y, b.Y);
        long z = Math.Min(a.Z + a.SizeZ, b.Z + b.SizeZ) - Math.Max(a.Z, b.Z);
        return x <= 0 || y <= 0 || z <= 0 ? 0 : x * y * z;
    }

    internal static bool Intersects(CellBox a, CellBox b) =>
        !a.IsEmpty && !b.IsEmpty
        && a.X < (long)b.X + b.SizeX && b.X < (long)a.X + a.SizeX
        && a.Y < (long)b.Y + b.SizeY && b.Y < (long)a.Y + a.SizeY
        && a.Z < (long)b.Z + b.SizeZ && b.Z < (long)a.Z + a.SizeZ;

    internal static CellBox Join(CellBox a, CellBox b)
    {
        int x = Math.Min(a.X, b.X), y = Math.Min(a.Y, b.Y), z = Math.Min(a.Z, b.Z);
        return new(x, y, z, Math.Max(a.X + a.SizeX, b.X + b.SizeX) - x, Math.Max(a.Y + a.SizeY, b.Y + b.SizeY) - y,
            Math.Max(a.Z + a.SizeZ, b.Z + b.SizeZ) - z);
    }
}
