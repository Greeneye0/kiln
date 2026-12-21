// SPDX-License-Identifier: MIT
// The terrain heights the game's world map is drawn from (kiln#330, 0.2.0-dev.33.17, experimental KILNX002). Read-only,
// from the client's own data through kiln.assets: the UI texture parts `_map_shader_parameters_baseHeight` (R16, 1280 x
// 1280 coarse nodes 8 m apart, value / 65535 * 4096 m) and `DetailHeight(x,y)` (BC4, 10 x 10 tiles of 1024 x 1024: one
// 8-bit offset a metre, byte - 127.5 m; tile x west to east, y south to north). The recipe is the launcher's
// (crates/kiln-manage/src/gameart/map.rs, launcher/src/admin/map/gamemap.ts). Contract: docs/kiln/services/map.md
// "Terrain heights".
using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;

namespace Kiln;

/// <summary>The terrain heights the game's world map is drawn from, in metres, on a game client: the world's own ground
/// as the game ships it (one height a metre), not caves, overhangs, player building or terraforming. Read-only. Since
/// 0.2.0-dev.33.17 (kiln#330), experimental (<c>KILNX002</c>): read with the launcher's recipe from the game's map data.
/// Compared with the ground in the game on 0.2.0-dev.33.24: half of 1,050 points within 0.55 m, 90 % within 2 m; flat
/// ground is about half a metre above these heights (<see cref="HeightAt"/>).</summary>
/// <remarks>The first call looks the map's textures up among the game's UI textures and loads the coarse heights (about
/// 3 MB); each 1024 m tile of fine heights is decoded when a read first needs it (1 MB each; the 32 used last are kept).
/// Both take a moment, so make the first calls from a task, not the game's frame. Every member works on any thread and
/// never waits for another thread's first load (it answers "not available" meanwhile); a grid is read row by row, so
/// other threads' reads wait at most for one row.</remarks>
[Experimental("KILNX002", UrlFormat = "https://github.com/frostdev-ops/kiln/blob/main/docs/kiln/modding/analyzers.md#kilnx002")]
public static class MapTerrain
{
    /// <summary>The world the heights cover: x (east) and z (north) from 0 to 10,240 m.</summary>
    [AnyThread]
    public static MapWorldBounds World => new(0, 0, MapTerrainModel.WorldMetres, MapTerrainModel.WorldMetres);

    /// <summary>The most heights one <see cref="ReadHeights"/> returns (4096 x 4096).</summary>
    public const int MaxGridCells = 4096 * 4096;

    /// <summary>Whether the heights can be read here: a game client whose map data Kiln found in the expected form. The
    /// first call looks for it (and loads the coarse heights; asked again 10 s after a miss). False on a dedicated server
    /// (it has no map textures), while the game has not opened its data yet, while another thread is loading it, and when
    /// this game build's map data has another form; <see cref="UnavailableReason"/> says why.</summary>
    [AnyThread]
    public static bool Available => MapTerrainRuntime.Model(out _) != null;

    /// <summary>Why <see cref="Available"/> is false, in plain words; "" when it is true.</summary>
    [AnyThread]
    public static string UnavailableReason => MapTerrainRuntime.Model(out var why) != null ? "" : why;

    /// <summary>The terrain height at world position (<paramref name="x"/>, <paramref name="z"/>) in metres, the scale of
    /// <see cref="WorldPosition.Y"/> (the launcher's admin map reads the same data for its teleport heights), bilinear
    /// between the four nearest one-metre samples. The ground a player stands on is a median 0.48 m higher where it is
    /// flat; at a cliff edge the two can differ by metres (<c>Queries.GroundBelow</c> measures the ground itself on the
    /// server). Null outside <see cref="World"/> (or a coordinate that is not finite), while the heights cannot be read
    /// (<see cref="UnavailableReason"/>) and while the game cannot give the spot's 1024 m tile yet.</summary>
    /// <param name="x">Metres east.</param>
    /// <param name="z">Metres north.</param>
    [AnyThread]
    public static float? HeightAt(double x, double z)
    {
        var model = MapTerrainRuntime.Model(out _);
        if (model == null) return null;
        lock (model) return model.HeightAt(x, z);
    }

    /// <summary>The heights over <paramref name="area"/> as a grid of <paramref name="columns"/> x <paramref name="rows"/>
    /// cells, row by row from the north-west (the order of an image's pixels), each the height at its cell's centre as
    /// <see cref="HeightAt"/> gives it, <see cref="float.NaN"/> outside <see cref="World"/>. Null while the heights cannot be
    /// read (<see cref="UnavailableReason"/>) and while the game cannot give one of the area's 1024 m tiles yet. A big grid
    /// takes seconds (4096 x 4096 is 16.8 million heights, plus the tiles it decodes): read it in a task.</summary>
    /// <param name="area">The world rectangle; it may reach past <see cref="World"/>.</param>
    /// <param name="columns">Cells west to east, at least 1.</param>
    /// <param name="rows">Cells north to south, at least 1.</param>
    /// <exception cref="ArgumentException"><paramref name="area"/> is empty or not finite.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="columns"/> or <paramref name="rows"/> is below 1, or
    /// the grid has more than <see cref="MaxGridCells"/> cells.</exception>
    [AnyThread]
    public static float[]? ReadHeights(MapWorldBounds area, int columns, int rows)
    {
        if (!area.IsValid) throw new ArgumentException("the area must be finite and have an area", nameof(area));
        ArgumentOutOfRangeException.ThrowIfLessThan(columns, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(rows, 1);
        if ((long)columns * rows > MaxGridCells)
            throw new ArgumentOutOfRangeException(nameof(columns), $"a grid has at most {MaxGridCells} cells");
        var model = MapTerrainRuntime.Model(out _);
        if (model == null) return null;
        // a row at a time: a big grid never holds the model (and another thread's HeightAt) for more than one row
        var heights = new float[columns * rows];
        for (var j = 0; j < rows; ++j)
            lock (model)
                if (!model.GridRow(area, columns, rows, j, heights)) return null;
        return heights;
    }
}

/// <summary>The heights from the map's two textures: pure (host-tested). Not thread-safe: callers lock it.</summary>
internal sealed class MapTerrainModel
{
    public const int WorldMetres = 10240;
    public const int Nodes = 1280;        // coarse nodes a side
    public const int NodeMetres = 8;
    public const float NodeRange = 4096f; // metres at 65535
    public const int Tiles = 10;          // fine tiles a side
    public const int TileSamples = 1024;  // one a metre
    public const float FineMiddle = 127.5f;
    public const int KeptTiles = 32;

    private readonly ushort[] _base;
    private readonly Func<int, int, byte[]?> _tile;   // (x west to east, y south to north) -> 1024 x 1024 bytes, rows from the north
    private readonly byte[]?[] _tiles = new byte[]?[Tiles * Tiles];
    private readonly LinkedList<int> _used = new();   // tile indexes, the one used last first
    private readonly Dictionary<int, LinkedListNode<int>> _usedAt = [];

    /// <param name="baseHeights">1280 x 1280 coarse samples, rows from the north.</param>
    /// <param name="tile">A fine tile by its game name's (x, y), or null when it cannot be read now (asked again later).</param>
    public MapTerrainModel(ushort[] baseHeights, Func<int, int, byte[]?> tile)
    {
        if (baseHeights.Length != Nodes * Nodes) throw new ArgumentException("1280 x 1280 coarse heights", nameof(baseHeights));
        _base = baseHeights;
        _tile = tile;
    }

    /// <summary>Tiles decoded now (tests).</summary>
    public int TilesKept => _usedAt.Count;

    /// <summary>The coarse height at a point of the metre lattice (column from the west, row from the north): bilinear
    /// between nodes; node (i, k) sits on lattice sample (8i, 8k - 1).</summary>
    public float Coarse(double col, double row)
    {
        var x = col / NodeMetres;
        var y = (row + 1) / NodeMetres;
        var ix = Math.Floor(x);
        var iy = Math.Floor(y);
        var fx = (float)(x - ix);
        var fy = (float)(y - iy);
        float Node(double nx, double ny)
        {
            var cx = (int)Math.Clamp(nx, 0, Nodes - 1);
            var cy = (int)Math.Clamp(ny, 0, Nodes - 1);
            return _base[cy * Nodes + cx] / 65535f * NodeRange;
        }
        return (Node(ix, iy) * (1 - fx) + Node(ix + 1, iy) * fx) * (1 - fy) +
               (Node(ix, iy + 1) * (1 - fx) + Node(ix + 1, iy + 1) * fx) * fy;
    }

    /// <summary>The height of lattice sample (col, row), both 0 to 10239; null when its tile cannot be read now.</summary>
    public float? Sample(int col, int row)
    {
        var fine = Fine(col / TileSamples, row / TileSamples);
        if (fine == null) return null;
        return Coarse(col, row) + fine[(row % TileSamples) * TileSamples + col % TileSamples] - FineMiddle;
    }

    /// <summary>Bilinear between the four samples around world (x, z); null outside the world or when a tile is missing.</summary>
    public float? HeightAt(double x, double z)
    {
        if (!double.IsFinite(x) || !double.IsFinite(z) || x < 0 || z < 0 || x > WorldMetres || z > WorldMetres) return null;
        const int last = WorldMetres - 1;
        var col = Math.Min(x, last);
        var row = Math.Min(WorldMetres - z, last);
        var c0 = (int)Math.Floor(col);
        var r0 = (int)Math.Floor(row);
        var fx = (float)(col - c0);
        var fy = (float)(row - r0);
        var c1 = Math.Min(c0 + 1, last);
        var r1 = Math.Min(r0 + 1, last);
        if (Sample(c0, r0) is not { } a || Sample(c1, r0) is not { } b || Sample(c0, r1) is not { } c || Sample(c1, r1) is not { } d)
            return null;
        return (a * (1 - fx) + b * fx) * (1 - fy) + (c * (1 - fx) + d * fx) * fy;
    }

    /// <summary>The grid of <see cref="MapTerrain.ReadHeights"/>; null when a tile it needs cannot be read now.</summary>
    public float[]? Grid(MapWorldBounds area, int columns, int rows)
    {
        var heights = new float[columns * rows];
        for (var j = 0; j < rows; ++j)
            if (!GridRow(area, columns, rows, j, heights)) return null;
        return heights;
    }

    /// <summary>Row <paramref name="j"/> (from the north) of that grid into <paramref name="heights"/>; false when a tile it
    /// needs cannot be read now.</summary>
    public bool GridRow(MapWorldBounds area, int columns, int rows, int j, float[] heights)
    {
        var cw = area.Width / columns;
        var z = area.MaxZ - (j + 0.5) * (area.Depth / rows);
        for (var i = 0; i < columns; ++i)
        {
            var x = area.MinX + (i + 0.5) * cw;
            if (x < 0 || z < 0 || x > WorldMetres || z > WorldMetres)
            {
                heights[j * columns + i] = float.NaN;
                continue;
            }
            if (HeightAt(x, z) is not { } h) return false;
            heights[j * columns + i] = h;
        }
        return true;
    }

    /// <summary>The fine tile holding lattice tile (column, row from the north), read on first use; the last
    /// <see cref="KeptTiles"/> used stay.</summary>
    private byte[]? Fine(int tx, int tyNorth)
    {
        var index = tyNorth * Tiles + tx;
        if (_usedAt.TryGetValue(index, out var node))
        {
            if (_used.First != node)
            {
                _used.Remove(node);
                _used.AddFirst(node);
            }
            return _tiles[index];
        }
        var bytes = _tile(tx, Tiles - 1 - tyNorth);
        if (bytes == null || bytes.Length < TileSamples * TileSamples) return null;
        if (_usedAt.Count >= KeptTiles)
        {
            var oldest = _used.Last!;
            _used.RemoveLast();
            _usedAt.Remove(oldest.Value);
            _tiles[oldest.Value] = null;
        }
        _tiles[index] = bytes;
        _usedAt[index] = _used.AddFirst(index);
        return bytes;
    }
}

/// <summary>Finds and reads the map's height textures through kiln.assets (the game's UI texture resources).</summary>
internal static partial class MapTerrainRuntime
{
    private const string TextureType = "keen::UiTextureResource";
    private const string BaseName = "_map_shader_parameters_baseHeight";
    private const int RetryMs = 10_000;

    /// <summary>One texture part: its size, pixel format and content hash.</summary>
    internal readonly record struct Part(int Width, int Height, int Format, byte[] Hash);

    /// <summary>The map's textures by name and a blob read: the game's (kiln.assets), or a test's.</summary>
    internal interface ISource
    {
        /// <summary>The parts named BaseName and DetailHeight(x,y); null with a reason when they cannot be listed now.</summary>
        IReadOnlyDictionary<string, Part>? Parts(out string why);

        byte[]? Blob(byte[] hash);
    }

    private static readonly object Gate = new();
    private static volatile MapTerrainModel? _model;
    private static string _why = "";
    private static long _retryAt;

    /// <summary>Tests: the source to read instead of the game's (reset clears what was loaded).</summary>
    internal static ISource Source { get; set; } = new GameSource();

    internal static void Reset()
    {
        lock (Gate)
        {
            _model = null;
            _why = "";
            _retryAt = 0;
        }
    }

    /// <summary>The loaded heights, or null with the reason. Loads on the first call (and 10 s after a miss); a call
    /// while another thread loads does not wait for it (the game's frame must not stall behind a task's first read).</summary>
    internal static MapTerrainModel? Model(out string why)
    {
        if (_model is { } loaded)
        {
            why = "";
            return loaded;
        }
        if (!Monitor.TryEnter(Gate))
        {
            why = "the map's heights are being read on another thread; ask again in a moment";
            return null;
        }
        try
        {
            if (_model is { } m)
            {
                why = "";
                return m;
            }
            var now = Environment.TickCount64;
            if (_retryAt != 0 && now < _retryAt)
            {
                why = _why;
                return null;
            }
            var model = Load(Source, out _why);
            _retryAt = model == null ? now + RetryMs : 0;
            _model = model;
            why = _why;
            return model;
        }
        finally
        {
            Monitor.Exit(Gate);
        }
    }

    [GeneratedRegex(@"^DetailHeight\((\d),(\d)\)$", RegexOptions.CultureInvariant)]
    private static partial Regex DetailName();

    internal static MapTerrainModel? Load(ISource source, out string why)
    {
        var parts = source.Parts(out why);
        if (parts == null) return null;
        if (!parts.TryGetValue(BaseName, out var b))
        {
            why = "this game has no map height data here (a dedicated server has none)";
            return null;
        }
        if (b.Width != MapTerrainModel.Nodes || b.Height != MapTerrainModel.Nodes || b.Format != (int)GamePixelFormat.R16Unorm)
        {
            why = $"this game build's map heights are not in the expected form ({b.Width} x {b.Height}, format {b.Format})";
            return null;
        }
        var tiles = new byte[]?[MapTerrainModel.Tiles * MapTerrainModel.Tiles];
        foreach (var (name, p) in parts)
        {
            var m = DetailName().Match(name);
            if (!m.Success) continue;
            if (p.Width != MapTerrainModel.TileSamples || p.Height != MapTerrainModel.TileSamples || p.Format != (int)GamePixelFormat.BC4UnormBlock)
            {
                why = $"this game build's map heights are not in the expected form ({name}: {p.Width} x {p.Height}, format {p.Format})";
                return null;
            }
            tiles[(m.Groups[2].Value[0] - '0') * MapTerrainModel.Tiles + (m.Groups[1].Value[0] - '0')] = p.Hash;
        }
        var missing = tiles.Count(t => t == null);
        if (missing != 0)
        {
            why = $"this game build's map heights are not in the expected form ({missing} of 100 fine tiles missing)";
            return null;
        }
        var blob = source.Blob(b.Hash);
        const int baseBytes = MapTerrainModel.Nodes * MapTerrainModel.Nodes * 2;
        if (blob == null || blob.Length < baseBytes)
        {
            why = "the game has not opened its map data yet";
            return null;
        }
        var heights = new ushort[MapTerrainModel.Nodes * MapTerrainModel.Nodes];
        for (var i = 0; i < heights.Length; ++i) heights[i] = BinaryPrimitives.ReadUInt16LittleEndian(blob.AsSpan(i * 2));
        why = "";
        return new MapTerrainModel(heights, (x, y) => Tile(source, tiles[y * MapTerrainModel.Tiles + x]!));
    }

    /// <summary>A fine tile's offsets: the BC4 level 0 decoded, its red channel.</summary>
    private static byte[]? Tile(ISource source, byte[] hash)
    {
        const int side = MapTerrainModel.TileSamples;
        var blob = source.Blob(hash);
        if (blob == null || blob.Length < GameTexture.ByteSize(GamePixelFormat.BC4UnormBlock, side, side)) return null;
        var rgba = GameTexture.Decode(blob, GamePixelFormat.BC4UnormBlock, side, side);
        var red = new byte[side * side];
        for (var i = 0; i < red.Length; ++i) red[i] = rgba[i * 4];
        return red;
    }

    /// <summary>The game's UI textures through kiln.assets' resource reads.</summary>
    private sealed class GameSource : ISource
    {
        public IReadOnlyDictionary<string, Part>? Parts(out string why)
        {
            if (!ReflectedResources.Available)
            {
                why = "the game's resources cannot be read here (kiln.assets or its resource reads are off)";
                return null;
            }
            if (GameTypes.Find(TextureType) == null)
            {
                why = "this game has no UI textures here (a dedicated server has none)";
                return null;
            }
            var found = new Dictionary<string, Part>(StringComparer.Ordinal);
            try
            {
                foreach (var r in ReflectedResources.All(TextureType))
                {
                    byte[] d;
                    try
                    {
                        d = r.Bytes;
                    }
                    catch (KeyNotFoundException)
                    {
                        continue;
                    }
                    if (ResourceLayout.Read(d, ResourceLayout.Locate(d, r.Type, "debugName"), "debugName") is not string name ||
                        (name != BaseName && !DetailName().IsMatch(name)) || found.ContainsKey(name)) continue;
                    var size = ResourceLayout.Locate(d, r.Type, "size");
                    var format = ResourceLayout.Locate(d, r.Type, "format");
                    var hash = ResourceLayout.Locate(d, r.Type, "data.hash");
                    if (size.Type.Size < 8 || hash.Type.Size != 16 || format.Type.Size is not (1 or 2 or 4))
                        throw new InvalidDataException($"{TextureType}'s fields have another form");
                    var f = format.Type.Size switch
                    {
                        1 => d[format.Offset],
                        2 => BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(format.Offset)),
                        _ => (int)BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(format.Offset)),
                    };
                    found[name] = new Part((int)BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(size.Offset)),
                        (int)BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(size.Offset + 4)), f, d.AsSpan(hash.Offset, 16).ToArray());
                }
            }
            catch (Exception e) when (e is ArgumentException or InvalidDataException or NotSupportedException)
            {
                why = $"this game build's UI textures are not in the expected form ({e.Message})";
                return null;
            }
            why = "";
            return found;
        }

        public byte[]? Blob(byte[] hash) => ResourceStore.ReadBlob(hash);
    }
}
