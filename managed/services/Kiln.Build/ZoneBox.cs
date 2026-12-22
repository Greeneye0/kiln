// SPDX-License-Identifier: MIT
// gate: binder none (reads kiln.gameplay's zone checks only)
namespace Kiln;

// RespectZones for a box Kiln.Build edits without the native voxel writer (water): is any part of it inside a zone that
// denies the actor? The same rule, parts and bounds as kiln.build's native check (native/services/build/policy.cpp,
// which explains them; a change here is a change there). Both run the cases of
// native/services/build/tests/zone_box_cases.txt. Kept apart because the native one is not in kiln.build's ABI.
internal static class ZoneBox
{
    /// <summary>Zone queries one edit may ask.</summary>
    public const int Queries = 65536;

    private const double Touch = 0.01, Leaf = 0.009, Cell = 0.5;
    private const int FineParts = 256, PushTries = 16;

    public enum Answer { Free, Denied, Undecided }

    /// <summary>Whether <paramref name="action"/> is denied at a point.</summary>
    public delegate bool Point(WorldPosition at, GameplayActions action);

    /// <summary>False only when <paramref name="action"/> is denied nowhere in the sphere.</summary>
    public delegate bool Sphere(WorldPosition center, double radius, GameplayActions action);

    /// <summary>Checks the box from <paramref name="low"/> to <paramref name="high"/> for building and terraforming. Touching
    /// a zone is not being inside it. <paramref name="sphere"/> may throw <see cref="KilnUnavailableException"/> on its
    /// first call (a kiln.gameplay without the sphere check): the box's grid of points is checked instead.</summary>
    public static Answer Check(WorldPosition low, WorldPosition high, Point point, Sphere sphere, int queries = Queries)
    {
        double[] a = [low.X, low.Y, low.Z], b = [high.X, high.Y, high.Z];
        if (!a.All(double.IsFinite) || !b.All(double.IsFinite)) return Answer.Undecided;
        var all = new Part();
        for (var i = 0; i < 3; i++)
        {
            var t = Math.Min(Touch, (b[i] - a[i]) / 2);
            all.Lo[i] = a[i] + t;
            all.Hi[i] = b[i] - t;
        }
        var search = new Search(point, sphere, queries);
        var denied = search.Split(all);
        return search.Out ? Answer.Undecided : denied ? Answer.Denied : Answer.Free;
    }

    private const GameplayActions Both = GameplayActions.Build | GameplayActions.Terraform;
    private static readonly GameplayActions[] Actions = [GameplayActions.Build, GameplayActions.Terraform];

    private sealed class Part
    {
        public readonly double[] Lo = new double[3], Hi = new double[3];
        public GameplayActions Bits = Both;

        public Part Copy(GameplayActions bits)
        {
            var p = new Part { Bits = bits };
            Lo.CopyTo(p.Lo, 0);
            Hi.CopyTo(p.Hi, 0);
            return p;
        }
    }

    private sealed class Search(Point point, Sphere sphere, int left)
    {
        private readonly HashSet<(double, double, double, GameplayActions)> _allowed = new();
        private readonly int[] _tried = new int[6], _helped = new int[6];

        public bool Out { get; private set; }

        private bool Spend()
        {
            if (left <= 0)
            {
                Out = true;
                return false;
            }
            left--;
            return true;
        }

        private bool Denied(double x, double y, double z, GameplayActions bits)
        {
            if (!_allowed.Add((x, y, z, bits))) return false;
            foreach (var action in Actions)
                if ((bits & action) != 0 && Spend() && point(new(x, y, z), action)) return true;
            return false;
        }

        // `bits` without those the sphere proves free, asked until one is not
        private GameplayActions Met(WorldPosition center, double radius, GameplayActions bits)
        {
            foreach (var action in Actions)
            {
                if ((bits & action) == 0) continue;
                if (!Spend() || sphere(center, radius, action)) return bits;
                bits &= ~action;
            }
            return bits;
        }

        // spheres over `p` that keep short of the edit's face on one side, for each face the part is close to
        private GameplayActions Pushed(Part p, Part all, double[] half, GameplayActions bits, int index)
        {
            var longest = Math.Max(half[0], Math.Max(half[1], half[2]));
            for (var axis = 0; axis < 3; axis++)
                for (var side = 0; side < 2 && bits != 0; side++)
                {
                    var face = axis * 2 + side;
                    if (_helped[face] == 0 && _tried[face] >= PushTries && index % 16 != 0) continue;
                    var gap = side != 0 ? all.Hi[axis] - p.Hi[axis] : p.Lo[axis] - all.Lo[axis];
                    if (gap > longest) continue;
                    var past = gap + Touch - 0.001;
                    double e = half[(axis + 1) % 3], f = half[(axis + 2) % 3], across = e * e + f * f;
                    var reach = (across - past * past) / (2 * past);
                    if (!(reach > half[axis]) || reach > 1e9) continue;
                    double[] c = [p.Lo[0] + half[0], p.Lo[1] + half[1], p.Lo[2] + half[2]];
                    c[axis] = side != 0 ? p.Hi[axis] - reach : p.Lo[axis] + reach;
                    var before = bits;
                    bits = Met(new(c[0], c[1], c[2]), Math.Sqrt(reach * reach + across) + 1e-7, bits);
                    _tried[face]++;
                    if (bits != before) _helped[face]++;
                }
            return bits;
        }

        public bool Split(Part all)
        {
            var level = new List<Part> { all };
            var first = true;
            while (level.Count > 0)
            {
                var fine = level.All(p => p.Hi[0] - p.Lo[0] <= Cell && p.Hi[1] - p.Lo[1] <= Cell && p.Hi[2] - p.Lo[2] <= Cell);
                if (fine && (level.Count > FineParts || left < level.Count * 8L))
                {
                    foreach (var p in level)
                        for (var corner = 0; corner < 8; corner++)
                        {
                            if (Denied((corner & 1) != 0 ? p.Hi[0] : p.Lo[0], (corner & 2) != 0 ? p.Hi[1] : p.Lo[1],
                                    (corner & 4) != 0 ? p.Hi[2] : p.Lo[2], p.Bits)) return true;
                            if (Out) return false;
                        }
                    return false;
                }
                var next = new List<Part>();
                Array.Clear(_tried);
                Array.Clear(_helped);
                for (var index = 0; index < level.Count; index++)
                {
                    var p = level[index];
                    double[] half = [(p.Hi[0] - p.Lo[0]) / 2, (p.Hi[1] - p.Lo[1]) / 2, (p.Hi[2] - p.Lo[2]) / 2];
                    var center = new WorldPosition(p.Lo[0] + half[0], p.Lo[1] + half[1], p.Lo[2] + half[2]);
                    var radius = Math.Sqrt(half[0] * half[0] + half[1] * half[1] + half[2] * half[2]);
                    var bits = p.Bits;
                    if (radius > 0)
                    {
                        try
                        {
                            bits = Met(center, radius, bits);
                        }
                        catch (KilnUnavailableException) when (first)
                        {
                            return Grid(all, p.Bits);
                        }
                        if (bits == 0) continue;
                    }
                    if (Denied(center.X, center.Y, center.Z, bits)) return true;
                    if (Out) return false;
                    if (!(radius > 0) || (bits = Pushed(p, all, half, bits, index)) == 0) continue;
                    if (Out) return false;
                    if (radius <= Leaf) return true;  // a zone smaller than any point could show
                    // the whole box needs splitting: its grid first, which finds at once a zone reaching across a face
                    if (first && Grid(all, bits)) return true;
                    if (Out) return false;
                    var axis = half[0] >= half[1] && half[0] >= half[2] ? 0 : half[1] >= half[2] ? 1 : 2;
                    var from = all.Lo[axis] - Touch;
                    var middle = p.Lo[axis] + half[axis];
                    if (2 * half[axis] > Cell)
                    {
                        var edge = from + Math.Round((middle - from) / Cell, MidpointRounding.AwayFromZero) * Cell;
                        if (edge > p.Lo[axis] + Touch && edge < p.Hi[axis] - Touch) middle = edge;
                    }
                    Part low = p.Copy(bits), high = p.Copy(bits);
                    low.Hi[axis] = high.Lo[axis] = middle;
                    next.Add(low);
                    next.Add(high);
                }
                level = next;
                first = false;
            }
            return false;
        }

        // at most 9 points an axis, 4 m apart where the box allows, corners and centre included
        private bool Grid(Part p, GameplayActions bits)
        {
            int[] steps = new int[3];
            double[] size = new double[3];
            for (var i = 0; i < 3; i++)
            {
                size[i] = p.Hi[i] - p.Lo[i];
                steps[i] = Math.Clamp((int)Math.Ceiling(size[i] / 4), 1, 8);
            }
            for (var x = 0; x <= steps[0]; x++)
            for (var y = 0; y <= steps[1]; y++)
            for (var z = 0; z <= steps[2]; z++)
                if (Denied(p.Lo[0] + size[0] * x / steps[0], p.Lo[1] + size[1] * y / steps[1], p.Lo[2] + size[2] * z / steps[2], bits))
                    return true;
            return false;
        }
    }
}
