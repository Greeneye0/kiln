// SPDX-License-Identifier: MIT
#pragma warning disable KILNX002  // MapTerrain (0.2.0-dev.33.18)
// MapTerrain (kiln#330): the map's heights from synthetic textures (MapTerrainModel, MapTerrainRuntime.Load over a fake
// source): the coarse lattice, the fine tiles' place and orientation, bilinear reads, the grid, the edges, missing tiles,
// the tile cache, the checks of the game's texture parts and the public calls. Not covered: the game's own textures (no
// game data here) and how the heights compare with the ground in a running game.
using Kiln;
using Xunit;

namespace MapTests;

public sealed class MapTerrainTests : IDisposable
{
    private const int N = MapTerrainModel.Nodes;
    private const int T = MapTerrainModel.TileSamples;

    public MapTerrainTests() => MapTerrainRuntime.Reset();

    public void Dispose()
    {
        MapTerrainRuntime.Source = Original;
        MapTerrainRuntime.Reset();
    }

    private static readonly MapTerrainRuntime.ISource Original = MapTerrainRuntime.Source;

    /// <summary>Coarse nodes from a function of (i, k), rows from the north.</summary>
    private static ushort[] Base(Func<int, int, int> node)
    {
        var b = new ushort[N * N];
        for (var k = 0; k < N; ++k)
            for (var i = 0; i < N; ++i)
                b[k * N + i] = (ushort)node(i, k);
        return b;
    }

    private static byte[] Flat(byte v) => Enumerable.Repeat(v, T * T).ToArray();

    private static float Metres(int raw) => raw / 65535f * MapTerrainModel.NodeRange;

    [Fact]
    public void CoarseNodesSitOnTheirLatticeLines()
    {
        var m = new MapTerrainModel(Base((i, k) => i + 2 * k), (_, _) => Flat(128));
        foreach (var (i, k) in new[] { (0, 1), (5, 7), (100, 200), (1279, 1279) })
            Assert.Equal(Metres(i + 2 * k), m.Coarse(8 * i, 8 * k - 1), 3);
        // halfway between two nodes eastwards: their mean
        Assert.Equal((Metres(5 + 14) + Metres(6 + 14)) / 2, m.Coarse(8 * 5 + 4, 8 * 7 - 1), 3);
        // past the last node: clamped
        Assert.Equal(Metres(1279 + 2 * 1279), m.Coarse(10239, 10239), 3);
    }

    [Fact]
    public void FineTilesSitWestToEastAndSouthToNorth()
    {
        // tile (x, y): x west to east, y south to north; every tile flat at its own value
        var m = new MapTerrainModel(Base((_, _) => 0), (x, y) => Flat((byte)(100 + 10 * x + y)));
        Assert.Equal(100 + 9 - 127.5f, m.HeightAt(0, 10240)!.Value, 3);          // the north-west corner: tile (0, 9)
        Assert.Equal(100 + 0 - 127.5f, m.HeightAt(0, 0)!.Value, 3);              // the south-west corner: tile (0, 0)
        Assert.Equal(100 + 90 - 127.5f, m.HeightAt(10240, 0)!.Value, 3);         // the south-east corner: tile (9, 0)
        Assert.Equal(100 + 34 - 127.5f, m.HeightAt(3 * 1024 + 500, 4 * 1024 + 300)!.Value, 3);
    }

    [Fact]
    public void ASampleIsTheCoarseHeightPlusItsOffset()
    {
        var tile = Flat(128);
        tile[10 * T + 5] = 200;                     // row 10 from the tile's north edge, column 5
        var m = new MapTerrainModel(Base((i, k) => 1000 * (i % 7) + 300 * (k % 5)), (x, y) => x == 3 && y == 0 ? tile : Flat(128));
        // tile (3, 0): the fourth from the west in the southernmost row (lattice columns 3072.., rows 9216..10239)
        var col = 3 * T + 5;
        var row = 9 * T + 10;
        var z = 10240 - row;
        Assert.Equal(m.Coarse(col, row) + 200 - 127.5f, m.HeightAt(col, z)!.Value, 3);
        Assert.Equal(m.Coarse(col + 1, row) + 0.5f, m.HeightAt(col + 1, z)!.Value, 3);
        // half a metre east: the mean of the two samples
        var mid = (m.HeightAt(col, z)!.Value + m.HeightAt(col + 1, z)!.Value) / 2;
        Assert.Equal(mid, m.HeightAt(col + 0.5, z)!.Value, 2);
    }

    [Fact]
    public void OutsideTheWorldIsNull()
    {
        var m = new MapTerrainModel(Base((_, _) => 0), (_, _) => Flat(128));
        Assert.Null(m.HeightAt(-0.01, 5));
        Assert.Null(m.HeightAt(5, 10240.01));
        Assert.Null(m.HeightAt(double.NaN, 5));
        Assert.Null(m.HeightAt(5, double.PositiveInfinity));
        Assert.NotNull(m.HeightAt(10240, 10240));
    }

    [Fact]
    public void AMissingTileIsNullAndAskedAgain()
    {
        var asks = 0;
        var ready = false;
        var m = new MapTerrainModel(Base((_, _) => 0), (_, _) => { ++asks; return ready ? Flat(130) : null; });
        Assert.Null(m.HeightAt(50, 50));
        ready = true;
        Assert.Equal(2.5f, m.HeightAt(50, 50)!.Value, 3);
        var before = asks;
        Assert.Equal(2.5f, m.HeightAt(51, 51)!.Value, 3);
        Assert.Equal(before, asks);                 // kept
    }

    [Fact]
    public void TheLastTilesUsedAreKept()
    {
        var reads = new Dictionary<(int, int), int>();
        var m = new MapTerrainModel(Base((_, _) => 0), (x, y) =>
        {
            reads[(x, y)] = reads.GetValueOrDefault((x, y)) + 1;
            return Flat(128);
        });
        for (var t = 0; t < 100; ++t) Assert.NotNull(m.HeightAt(t % 10 * 1024 + 512, t / 10 * 1024 + 512));
        Assert.Equal(MapTerrainModel.KeptTiles, m.TilesKept);
        Assert.NotNull(m.HeightAt(9 * 1024 + 512, 9 * 1024 + 512));   // the last one: kept
        Assert.Equal(1, reads[(9, 9)]);
        Assert.NotNull(m.HeightAt(512, 512));                          // the first one: read again
        Assert.Equal(2, reads[(0, 0)]);
        Assert.Equal(MapTerrainModel.KeptTiles, m.TilesKept);
    }

    [Fact]
    public void TheGridRunsFromTheNorthWestAtCellCentres()
    {
        var m = new MapTerrainModel(Base((_, _) => 0), (x, y) => Flat((byte)(100 + 10 * x + y)));
        // two columns, two rows over [-1024, 1024] x [0, 2048]: the west column lies outside the world
        var g = m.Grid(new MapWorldBounds(-1024, 0, 1024, 2048), 2, 2)!;
        Assert.True(float.IsNaN(g[0]) && float.IsNaN(g[2]));
        Assert.Equal(100 + 1 - 127.5f, g[1], 3);    // north-east cell: centre (512, 1536), tile (0, 1)
        Assert.Equal(100 + 0 - 127.5f, g[3], 3);    // south-east cell: centre (512, 512), tile (0, 0)
    }

    private sealed class FakeSource : MapTerrainRuntime.ISource
    {
        public Dictionary<string, MapTerrainRuntime.Part> Parts = new();
        public Dictionary<string, Func<byte[]?>> Blobs = new();
        public string? Why;
        public int Listed;
        public ManualResetEventSlim? Listing, Release;  // a listing that holds until the test releases it

        IReadOnlyDictionary<string, MapTerrainRuntime.Part>? MapTerrainRuntime.ISource.Parts(out string why)
        {
            ++Listed;
            Listing?.Set();
            Release?.Wait(TimeSpan.FromSeconds(30));
            why = Why ?? "";
            return Why == null ? Parts : null;
        }

        public byte[]? Blob(byte[] hash) => Blobs.GetValueOrDefault(Convert.ToHexString(hash))?.Invoke();

        /// <summary>A BC4 texture of one value: every block's two end points that value, every index 0.</summary>
        public static byte[] FlatBc4(byte v)
        {
            var d = new byte[T / 4 * (T / 4) * 8];
            for (var i = 0; i < d.Length; i += 8) d[i] = d[i + 1] = v;
            return d;
        }

        public static byte[] Hash(int n)
        {
            var h = new byte[16];
            h[0] = (byte)n;
            h[1] = (byte)(n >> 8);
            return h;
        }

        /// <summary>The whole map: a flat base at <paramref name="baseRaw"/>, every tile BC4-encoded flat at its own value.</summary>
        public static FakeSource Whole(ushort baseRaw = 32768)
        {
            var s = new FakeSource();
            var b = new byte[N * N * 2];
            for (var i = 0; i < N * N; ++i) { b[i * 2] = (byte)baseRaw; b[i * 2 + 1] = (byte)(baseRaw >> 8); }
            s.Add("_map_shader_parameters_baseHeight", N, (int)GamePixelFormat.R16Unorm, () => b, 1000);
            for (var y = 0; y < 10; ++y)
                for (var x = 0; x < 10; ++x)
                {
                    var v = (byte)(100 + 10 * x + y);
                    s.Add($"DetailHeight({x},{y})", T, (int)GamePixelFormat.BC4UnormBlock, () => FlatBc4(v), y * 10 + x);
                }
            return s;
        }

        public void Add(string name, int side, int format, Func<byte[]?> blob, int n)
        {
            var h = Hash(n);
            Parts[name] = new MapTerrainRuntime.Part(side, side, format, h);
            Blobs[Convert.ToHexString(h)] = blob;
        }
    }

    [Fact]
    public void FlatTilesAreWhatTheBc4CodecMakes()
    {
        var rgba = new byte[T * T * 4];
        for (var i = 0; i < T * T; ++i) rgba[i * 4] = 173;
        var encoded = GameTexture.Encode(rgba, T, T, GamePixelFormat.BC4UnormBlock);
        var decoded = GameTexture.Decode(FakeSource.FlatBc4(173), GamePixelFormat.BC4UnormBlock, T, T);
        Assert.Equal(GameTexture.ByteSize(GamePixelFormat.BC4UnormBlock, T, T), FakeSource.FlatBc4(173).Length);
        Assert.Equal(GameTexture.Decode(encoded, GamePixelFormat.BC4UnormBlock, T, T), decoded);
        Assert.Equal(173, decoded[12345 * 4]);
    }

    [Fact]
    public void LoadReadsTheBaseAndDecodesTheTiles()
    {
        var m = MapTerrainRuntime.Load(FakeSource.Whole(), out var why);
        Assert.Equal("", why);
        Assert.NotNull(m);
        var coarse = Metres(32768);
        Assert.Equal(coarse + 100 + 9 - 127.5f, m!.HeightAt(10, 10230)!.Value, 2);
        Assert.Equal(coarse + 100 + 56 - 127.5f, m.HeightAt(5 * 1024 + 10, 6 * 1024 + 10)!.Value, 2);
    }

    [Fact]
    public void LoadSaysWhyItCannot()
    {
        var server = new FakeSource();
        Assert.Null(MapTerrainRuntime.Load(server, out var why));
        Assert.Contains("dedicated server", why);

        var listing = new FakeSource { Why = "the game's resources cannot be read here" };
        Assert.Null(MapTerrainRuntime.Load(listing, out why));
        Assert.Equal("the game's resources cannot be read here", why);

        var other = FakeSource.Whole();
        other.Parts["_map_shader_parameters_baseHeight"] = other.Parts["_map_shader_parameters_baseHeight"] with { Format = (int)GamePixelFormat.R8Unorm };
        Assert.Null(MapTerrainRuntime.Load(other, out why));
        Assert.Contains("not in the expected form", why);

        var small = FakeSource.Whole();
        small.Parts["DetailHeight(4,4)"] = small.Parts["DetailHeight(4,4)"] with { Width = 512, Height = 512 };
        Assert.Null(MapTerrainRuntime.Load(small, out why));
        Assert.Contains("DetailHeight(4,4)", why);

        var missing = FakeSource.Whole();
        missing.Parts.Remove("DetailHeight(9,9)");
        Assert.Null(MapTerrainRuntime.Load(missing, out why));
        Assert.Contains("1 of 100", why);

        var closed = FakeSource.Whole();
        closed.Blobs[Convert.ToHexString(FakeSource.Hash(1000))] = () => null;
        Assert.Null(MapTerrainRuntime.Load(closed, out why));
        Assert.Contains("not opened", why);
    }

    [Fact]
    public void AnUnreadableTileIsNullUntilItReads()
    {
        var s = FakeSource.Whole();
        var key = Convert.ToHexString(FakeSource.Hash(0));
        var tile = s.Blobs[key];
        s.Blobs[key] = () => null;
        var m = MapTerrainRuntime.Load(s, out _)!;
        Assert.Null(m.HeightAt(10, 10));
        s.Blobs[key] = tile;
        Assert.NotNull(m.HeightAt(10, 10));
    }

    [Fact]
    public void ThePublicCallsReadThroughTheSource()
    {
        var s = FakeSource.Whole(0);
        MapTerrainRuntime.Source = s;
        Assert.True(MapTerrain.Available);
        Assert.Equal("", MapTerrain.UnavailableReason);
        Assert.Equal(new MapWorldBounds(0, 0, 10240, 10240), MapTerrain.World);
        Assert.Equal(100 + 9 - 127.5f, MapTerrain.HeightAt(1, 10239)!.Value, 2);
        Assert.Null(MapTerrain.HeightAt(-1, 0));
        var g = MapTerrain.ReadHeights(new MapWorldBounds(0, 0, 10240, 10240), 10, 10)!;
        Assert.Equal(100, g.Length);
        Assert.Equal(100 + 9 - 127.5f, g[0], 2);           // north-west
        Assert.Equal(100 + 90 - 127.5f, g[99], 2);         // south-east
        Assert.Equal(1, s.Listed);                          // listed once, then kept

        Assert.Throws<ArgumentException>(() => MapTerrain.ReadHeights(new MapWorldBounds(5, 5, 5, 6), 1, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => MapTerrain.ReadHeights(MapTerrain.World, 0, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => MapTerrain.ReadHeights(MapTerrain.World, 4097, 4096));
    }

    [Fact]
    public void AReadWhileAnotherThreadLoadsDoesNotWaitForIt()
    {
        // review of 0.2.0-dev.33.18: the game's frame must not stall behind a task's first load
        var s = FakeSource.Whole(0);
        s.Listing = new ManualResetEventSlim();
        s.Release = new ManualResetEventSlim();
        MapTerrainRuntime.Source = s;
        var loader = Task.Run(() => MapTerrain.Available);
        Assert.True(s.Listing.Wait(TimeSpan.FromSeconds(10)));
        Assert.False(MapTerrain.Available);
        Assert.Contains("another thread", MapTerrain.UnavailableReason);
        Assert.Null(MapTerrain.HeightAt(10, 10));
        Assert.Null(MapTerrain.ReadHeights(MapTerrain.World, 2, 2));
        s.Release.Set();
        Assert.True(loader.Wait(TimeSpan.FromSeconds(10)) && loader.Result);
        Assert.True(MapTerrain.Available);
        Assert.Equal(1, s.Listed);                          // the waiting calls did not list again
        Assert.Equal(100 + 9 - 127.5f, MapTerrain.HeightAt(1, 10239)!.Value, 2);
    }

    [Fact]
    public void AGridReadRowByRowIsTheModelsGrid()
    {
        MapTerrainRuntime.Source = FakeSource.Whole(0);
        var m = MapTerrainRuntime.Model(out _)!;
        var area = new MapWorldBounds(-300, 1500, 9000, 10400);
        var expected = m.Grid(area, 37, 23)!;
        Assert.Equal(expected, MapTerrain.ReadHeights(area, 37, 23));
        Assert.True(float.IsNaN(expected[0]));               // the first column is past the world's west edge
    }

    [Fact]
    public void WhereItCannotReadItSaysWhyAndWaitsBeforeAskingAgain()
    {
        var s = new FakeSource { Why = "the game's resources cannot be read here" };
        MapTerrainRuntime.Source = s;
        Assert.False(MapTerrain.Available);
        Assert.Equal("the game's resources cannot be read here", MapTerrain.UnavailableReason);
        Assert.Null(MapTerrain.HeightAt(10, 10));
        Assert.Null(MapTerrain.ReadHeights(MapTerrain.World, 2, 2));
        Assert.Equal(1, s.Listed);                          // not asked again within the retry time
    }
}
