// SPDX-License-Identifier: MIT
// The RespectZones check of a water edit's box (Kiln.Build's WaterWorld) on a fake kiln.gameplay table that answers as
// native/services/gameplay/zones.cpp does, over the cases kiln.build's native check runs too
// (native/services/build/tests/zone_box_cases.txt).
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace TerrainTests;

[Collection(nameof(BuildGuardTests))]
public sealed class ZoneBoxTests : IDisposable
{
    private readonly KilnHarness _kiln;
    private readonly IWaterWorld _world = Water.World;

    public ZoneBoxTests()
    {
        FakeBuildTable.Use();
        _kiln = new KilnHarness(); _kiln.Step(2); FakeBuildTable.Reset();
        Water.World = new BuildWaterWorld();
        FakeZones.Serve(sphere: true);
    }

    public void Dispose()
    {
        FakeZones.Remove();
        Water.World = _world;
        _kiln.Dispose();
    }

    private static string CasesFile => Path.Combine(AppContext.BaseDirectory, "zone_box_cases.txt");

    // metres on 0.5 m cell edges -> the box of cells between them
    private static CellBox Cells(double[] lo, double[] hi)
    {
        int Cell(double m) { var c = m / .5; Assert.Equal(Math.Round(c), c, 9); return (int)Math.Round(c); }
        return new(Cell(lo[0]), Cell(lo[1]), Cell(lo[2]),
            Cell(hi[0]) - Cell(lo[0]), Cell(hi[1]) - Cell(lo[1]), Cell(hi[2]) - Cell(lo[2]));
    }

    private string Check(CellBox box, EntityId? actor = null) => _kiln.Run(() => Water.World.Check(box,
        new() { Actor = actor ?? FakeZones.Visitor, Flags = BuildFlags.InBases | BuildFlags.RespectZones }));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]  // an older kiln.gameplay: the grid of points; only the 1 cm change holds, so no refusal is required
    public void Water_boxes_match_the_shared_zone_cases(bool sphere)
    {
        FakeZones.Serve(sphere);
        var wrong = new List<string>();
        var name = ""; var checks = 0;
        foreach (var line in File.ReadAllLines(CasesFile))
        {
            var w = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (w.Length == 0 || w[0].StartsWith('#')) continue;
            if (w[0] == "case") { name = w[1]; FakeZones.Zones.Clear(); }
            else if (w[0] == "z") FakeZones.Add(w);
            else
            {
                var n = w[2..].Select(v => double.Parse(v, CultureInfo.InvariantCulture)).ToArray();
                var got = Check(Cells(n[..3], n[3..]));
                checks++;
                var want = w[1] == "allow" ? "" : "a protected zone";
                if (sphere ? got != want : want == "" && got != "") wrong.Add($"{name}: {line} -> \"{got}\"");
            }
        }
        Assert.True(checks > 60, $"only {checks} checks ran");
        Assert.True(wrong.Count == 0, $"{wrong.Count} of {checks} wrong:\n{string.Join('\n', wrong)}");
    }

    private static FakeZones.Zone Block(double x0, double y0, double z0, double x1, double y1, double z1, bool ranked = false,
        bool allowed = false) =>
        new(FakeZones.Box, ranked, allowed, FakeZones.Build | FakeZones.Terraform, [x0, y0, z0, x1, y1, z1]);

    // the queries one water box costs (never a time); the same scenes as zone_box_test.cpp's, which the native check
    // answers with the same numbers
    private int Cost(string name, double[] lo, double[] hi, string expected, int bound, params FakeZones.Zone[] zones)
    {
        FakeZones.Zones.Clear();
        FakeZones.Zones.AddRange(zones);
        FakeZones.Points = FakeZones.Spheres = 0;
        var got = Check(Cells(lo, hi));
        var calls = FakeZones.Points + FakeZones.Spheres;
        TestContext.Current.SendDiagnosticMessage($"zone queries, {name}: {calls}");
        Assert.True(got.StartsWith(expected) && (expected != "" || got == "") && calls <= bound,
            $"{name}: \"{got}\", {calls} queries (at most {bound})");
        return calls;
    }

    [Fact]
    public void Water_zone_queries_stay_small_and_bounded()
    {
        Assert.Equal(2, Cost("no zones", [0, 0, 0], [64, 64, 64], "", 2));
        Assert.Equal(2, Cost("64 m box, no zone near", [0, 0, 0], [64, 64, 64], "", 2, Block(500, 0, 500, 520, 20, 520)));
        Assert.Equal(6, Cost("64 m box flush on a big zone's face", [0, 0, 0], [64, 64, 64], "", 32, Block(64, 0, 0, 96, 64, 64)));
        Assert.Equal(2, Cost("64 m box wholly inside a zone", [0, 0, 0], [64, 64, 64], "a protected", 4,
            Block(-10, -10, -10, 100, 100, 100)));
        Cost("200 zones, none near", [0, 0, 0], [64, 64, 64], "", 2,
            Enumerable.Range(0, 200).Select(i => Block(200 + i * 8, 0, 200, 204 + i * 8, 8, 204)).ToArray());
        // the native test's counts for these two: the two implementations split a box alike
        Assert.Equal(7234, Cost("8 m box filling the gap between two zones", [0, 0, 0], [8, 8, 8], "", 60000,
            Block(-10, 0, 0, 0, 8, 8), Block(8, 0, 0, 18, 8, 8)));
        Assert.Equal(15949, Cost("8 m plot in a town, filled to its faces", [0, 0, 0], [8, 8, 8], "", 60000,
            Block(-32, -32, -32, 64, 64, 64, ranked: true), Block(0, 0, 0, 8, 8, 8, ranked: true, allowed: true)));
        Cost("256 m x 256 m x 1 cell between two zones", [0, 0, 0], [.5, 256, 256], "the protection zones", ZoneBox.Queries,
            Block(-10, 0, 0, 0, 256, 256), Block(.5, 0, 0, 10, 256, 256));
    }
}

/// <summary>kiln.gameplay's zone_denies and zone_denies_sphere over a managed zone list, as zones.cpp answers them for
/// BUILD and TERRAFORM: plain zones deny wherever they hold, SMALLEST_WINS zones resolve among themselves, and a sphere's
/// denial is lifted only when a flagged zone that ranks before it holds the whole sphere.</summary>
internal static unsafe class FakeZones
{
    public static readonly EntityId Visitor = new(2);
    public const uint Build = 1, Terraform = 4, Interact = 8, Box = 2, Ball = 0, Pipe = 1;

    public sealed record Zone(uint Shape, bool Ranked, bool Allowed, uint Deny, double[] V)
    {
        // box: x0 y0 z0 x1 y1 z1; ball: cx cy cz r; pipe: cx cz r y0 y1
        public double Volume => Shape switch
        {
            Box => (V[3] - V[0]) * (V[4] - V[1]) * (V[5] - V[2]),
            Ball => 4.0 / 3.0 * Math.PI * V[3] * V[3] * V[3],
            _ => Math.PI * V[2] * V[2] * (V[4] - V[3]),
        };

        public bool Contains(double x, double y, double z) => Distance2(x, y, z) == 0;

        public double Distance2(double x, double y, double z)
        {
            static double Out(double v, double lo, double hi) => v < lo ? lo - v : v > hi ? v - hi : 0;
            if (Shape == Box)
            {
                double dx = Out(x, V[0], V[3]), dy = Out(y, V[1], V[4]), dz = Out(z, V[2], V[5]);
                return dx * dx + dy * dy + dz * dz;
            }
            if (Shape == Ball)
            {
                var d = Math.Sqrt((x - V[0]) * (x - V[0]) + (y - V[1]) * (y - V[1]) + (z - V[2]) * (z - V[2])) - V[3];
                return d > 0 ? d * d : 0;
            }
            var h = Math.Sqrt((x - V[0]) * (x - V[0]) + (z - V[1]) * (z - V[1])) - V[2];
            var up = Out(y, V[3], V[4]);
            return (h > 0 ? h * h : 0) + up * up;
        }

        public bool Holds(double x, double y, double z, double r)
        {
            if (Shape == Box)
                return x - r >= V[0] && x + r <= V[3] && y - r >= V[1] && y + r <= V[4] && z - r >= V[2] && z + r <= V[5];
            if (Shape == Ball)
                return Math.Sqrt((x - V[0]) * (x - V[0]) + (y - V[1]) * (y - V[1]) + (z - V[2]) * (z - V[2])) + r <= V[3];
            return Math.Sqrt((x - V[0]) * (x - V[0]) + (z - V[1]) * (z - V[1])) + r <= V[2] && y - r >= V[3] && y + r <= V[4];
        }
    }

    public static readonly List<Zone> Zones = [];
    public static int Points, Spheres;

    public static void Add(string[] w)
    {
        var shape = w[1] == "box" ? Box : w[1] == "ball" ? Ball : Pipe;
        uint deny = (w[3].Contains('B') ? Build : 0) | (w[3].Contains('T') ? Terraform : 0) | (w[3].Contains('I') ? Interact : 0);
        Zones.Add(new(shape, w[2].Contains('r'), w[2].Contains('a'), deny,
            w[4..].Select(v => double.Parse(v, CultureInfo.InvariantCulture)).ToArray()));
    }

    private static bool Before(Zone a, int ia, Zone b, int ib) => a.Volume < b.Volume || (a.Volume == b.Volume && ia > ib);
    private static bool Refuses(Zone z, uint actor, uint action) => (z.Deny & action) != 0 && !(z.Allowed && actor == Visitor.Value);

    public static uint Point(uint actor, double x, double y, double z, uint action)
    {
        var best = -1;
        for (var i = 0; i < Zones.Count; i++)
        {
            var zn = Zones[i];
            if (zn.Ranked)
            {
                if ((best < 0 || Before(zn, i, Zones[best], best)) && zn.Contains(x, y, z)) best = i;
            }
            else if (zn.Contains(x, y, z) && Refuses(zn, actor, action)) return (uint)i + 1;
        }
        return best >= 0 && Refuses(Zones[best], actor, action) ? (uint)best + 1 : 0;
    }

    public static uint Sphere(uint actor, double x, double y, double z, double r, uint action)
    {
        var holder = -1;
        for (var i = 0; i < Zones.Count; i++)
            if (Zones[i].Ranked && (holder < 0 || Before(Zones[i], i, Zones[holder], holder)) && Zones[i].Holds(x, y, z, r)) holder = i;
        if (holder >= 0 && Refuses(Zones[holder], actor, action)) holder = -1;
        for (var i = 0; i < Zones.Count; i++)
        {
            var zn = Zones[i];
            if (!Refuses(zn, actor, action) || zn.Distance2(x, y, z) > r * r) continue;
            if (holder >= 0 && zn.Ranked && Before(Zones[holder], holder, zn, i)) continue;
            return (uint)i + 1;
        }
        return 0;
    }

    // ---- the native table: ServiceHeader, then kiln_gameplay.h's entries (zone_denies at 48, zone_denies_sphere at 144) ----
    private const int Size = 152, SphereAt = 144;
    private static byte* _table;

    [StructLayout(LayoutKind.Sequential)]
    private struct Vec3 { public double X, Y, Z; }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Subscribe(ulong owner, uint mask, void* fn, void* user, ulong* handle) { *handle = 1; return 0; }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte Denies(uint player, Vec3 p, uint action, uint* zone)
    {
        Points++;
        var z = Point(player, p.X, p.Y, p.Z, action);
        *zone = z;
        return z != 0 ? (byte)1 : (byte)0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte DeniesSphere(uint player, Vec3 c, double r, uint action, uint* zone)
    {
        Spheres++;
        var z = Sphere(player, c.X, c.Y, c.Z, r, action);
        *zone = z;
        return z != 0 ? (byte)1 : (byte)0;
    }

    /// <summary>Registers the table as kiln.gameplay; with <paramref name="sphere"/> false, an older one's, whose header
    /// ends before zone_denies_sphere.</summary>
    public static void Serve(bool sphere)
    {
        Remove();
        Zones.Clear(); Points = Spheres = 0;
        if (_table == null) _table = (byte*)NativeMemory.AllocZeroed(Size);
        *(uint*)_table = sphere ? (uint)Size : SphereAt;
        *(uint*)(_table + 4) = 1;
        *(nint*)(_table + 8) = (nint)(delegate* unmanaged[Cdecl]<ulong, uint, void*, void*, ulong*, int>)&Subscribe;
        *(nint*)(_table + 48) = (nint)(delegate* unmanaged[Cdecl]<uint, Vec3, uint, uint*, byte>)&Denies;
        *(nint*)(_table + SphereAt) = (nint)(delegate* unmanaged[Cdecl]<uint, Vec3, double, uint, uint*, byte>)&DeniesSphere;
        var (kit, backend) = Kit();
        kit.GetMethod("RegisterTable", BindingFlags.Public | BindingFlags.Instance)!.Invoke(backend, ["kiln.gameplay", (nint)_table]);
    }

    /// <summary>Takes the table away again and drops Kiln.Gameplay's cached pointer to it.</summary>
    public static void Remove()
    {
        var (kit, backend) = Kit();
        ((Dictionary<string, nint>)kit.GetField("_tables", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(backend)!)
            .Remove("kiln.gameplay");
        var field = typeof(Gameplay).Assembly.GetType("Kiln.GameplayNative", true)!
            .GetField("_table", BindingFlags.NonPublic | BindingFlags.Static)!;
        field.SetValue(null, Pointer.Box(null, field.FieldType));
    }

    private static (Type, object) Kit()
    {
        var kit = typeof(KilnHarness).Assembly.GetType("Kiln.TestKit.KitBackend", true)!;
        return (kit, kit.GetProperty("Instance", BindingFlags.Public | BindingFlags.Static)!.GetValue(null)!);
    }
}
