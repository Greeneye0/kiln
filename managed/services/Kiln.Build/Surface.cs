// SPDX-License-Identifier: MIT
// Read-only, cell-cube previews. All world access stays in Build.Read/Load; the codec is independent of the game.
using System.Buffers.Binary;

namespace Kiln;

/// <summary>Cell classes a surface mask selects. Since 0.2.0-dev.32.16.</summary>
[Flags]
public enum BuildSurfaceClasses
{
    /// <summary>Select nothing.</summary>
    None = 0,
    /// <summary>Empty cells, including zero-fill terrain but not zero-paint buildings.</summary>
    Air = 1,
    /// <summary>Terrain with nonzero material and fill.</summary>
    Terrain = 2,
    /// <summary>Building blocks, including zero-paint blocks.</summary>
    Building = 4,
    /// <summary>Terrain and building blocks.</summary>
    Occupied = Terrain | Building,
    /// <summary>Every cell class.</summary>
    All = Air | Occupied,
}

/// <summary>Intersection of class, material and surface filters. Since 0.2.0-dev.32.16.</summary>
public sealed class BuildSurfaceMask
{
    /// <summary>Cell classes to select; default occupied terrain and buildings.</summary>
    public BuildSurfaceClasses Classes { get; init; } = BuildSurfaceClasses.Occupied;
    /// <summary>Raw material ids to select. Empty means any; supply category lists such as ores yourself.</summary>
    public IReadOnlyList<byte> Materials { get; init; } = [];
    /// <summary>Select only cells next to air, intersected with the other filters.</summary>
    public bool SurfaceOnly { get; init; }
    /// <summary>A non-null label for this filter.</summary>
    public string DisplayName => $"{Classes}{(SurfaceOnly ? " surface" : "")}";
}

/// <summary>Outward direction from a selected cell. Since 0.2.0-dev.32.16.</summary>
public enum BuildFaceDirection
{
    /// <summary>Negative x.</summary>
    NegativeX,
    /// <summary>Positive x.</summary>
    PositiveX,
    /// <summary>Negative y (down).</summary>
    NegativeY,
    /// <summary>Positive y (up).</summary>
    PositiveY,
    /// <summary>Negative z.</summary>
    NegativeZ,
    /// <summary>Positive z.</summary>
    PositiveZ,
}

/// <summary>A face of a selected cell, not an interpolated terrain polygon. Since 0.2.0-dev.32.16.</summary>
/// <param name="Cell">The selected cell, always inside the requested box.</param>
/// <param name="Direction">Direction toward the opposite occupancy (air for occupied cells, occupied for air).</param>
/// <param name="Material">The selected cell's raw material id.</param>
/// <param name="Kind">The selected cell's material class.</param>
public readonly record struct BuildSurfaceFace(CellPos Cell, BuildFaceDirection Direction, byte Material, BuildBlockKind Kind)
{
    /// <summary>A non-null label for this face.</summary>
    public string DisplayName => $"{Cell} {Direction} {Kind} m{Material}";
}

/// <summary>Bounded surface snapshot with compact, independently decodable pages. Since 0.2.0-dev.32.16.</summary>
public sealed class BuildSurface
{
    internal BuildSurface(CellBox box, int total, BuildSurfaceFace[] faces)
    {
        Box = box; TotalFaces = total; Faces = Array.AsReadOnly(faces);
    }
    /// <summary>The selection, excluding neighbour cells read for occlusion.</summary>
    public CellBox Box { get; }
    /// <summary>Exact number of faces before applying the caller's budget.</summary>
    public int TotalFaces { get; }
    /// <summary>Faces retained in z/y/x order, then negative/positive x, y, z.</summary>
    public IReadOnlyList<BuildSurfaceFace> Faces { get; }
    /// <summary>True when the face budget omitted faces; even, deterministic sampling, not a truncated prefix.</summary>
    public bool Thinned => Faces.Count < TotalFaces;
    /// <summary>A non-null label for the snapshot.</summary>
    public string DisplayName => $"{Faces.Count}/{TotalFaces} faces in {Box}";

    /// <summary>The surface <see cref="Build.Surface"/> returns, made from cells the caller already read: no world access,
    /// so it runs on any thread (in a Kiln task, say), and for the same cells it equals Build.Surface's result face for
    /// face (same order, same thinning). <paramref name="cellsWithShell"/> holds the box grown by one cell on every side,
    /// x fastest, then y, then z: the cells of <c>new CellBox(box.X - 1, box.Y - 1, box.Z - 1, box.SizeX + 2,
    /// box.SizeY + 2, box.SizeZ + 2)</c> in the order one <see cref="Build.Read"/> of that box returns them. Only the box
    /// and the six one-cell slabs on its faces are looked at; the shell's 12 edges and 8 corners may hold anything.
    /// Since 0.2.0-dev.32.18.</summary>
    /// <param name="box">The selection, with the same rules as <see cref="Build.Surface"/> (at most 4096 cells per axis and
    /// 4,194,304 cells, the bound the KFS1 pages decode).</param>
    /// <param name="cellsWithShell">The box and its one-cell shell, as above.</param>
    /// <param name="mask">Which cells to show.</param>
    /// <param name="faceBudget">At most this many faces are kept, sampled evenly; zero counts only.</param>
    /// <exception cref="ArgumentException">The box is empty, too big or its shell leaves the cell coordinates, or
    /// <paramref name="cellsWithShell"/> does not hold exactly the shell box's cells.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="mask"/> or its Materials is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">Unknown class bits in the mask, or a negative budget.</exception>
    [AnyThread]
    public static BuildSurface FromCells(CellBox box, ReadOnlySpan<Voxel> cellsWithShell, BuildSurfaceMask mask, int faceBudget = 50_000)
    {
        Build.CheckSurface(box, mask, faceBudget);
        var shell = Build.ShellCells(box);
        if (cellsWithShell.Length != shell)
            throw new ArgumentException($"cellsWithShell holds {cellsWithShell.Length} cells; box {box} with its one-cell shell has {shell}", nameof(cellsWithShell));
        return Build.SurfaceOf(box, cellsWithShell, mask, faceBudget);
    }

    /// <summary>Compact binary pages of at most this many bytes, minimum 54. Leave room for your NetChannel message's
    /// envelope and pace sends yourself. Empty snapshots still emit one header. No network or world access.</summary>
    [AnyThread]
    public IEnumerable<byte[]> Pages(int maxPageBytes = 60_000)
    {
        // checked here, at the call, not at the first MoveNext of the lazy sequence
        if (maxPageBytes < BuildSurfacePage.HeaderBytes + BuildSurfacePage.FaceBytes)
            throw new ArgumentOutOfRangeException(nameof(maxPageBytes), "a surface page needs at least 54 bytes");
        return Encode((maxPageBytes - BuildSurfacePage.HeaderBytes) / BuildSurfacePage.FaceBytes);
    }

    private IEnumerable<byte[]> Encode(int perPage)
    {
        var offset = 0;
        do
        {
            var count = Math.Min(perPage, Faces.Count - offset);
            var bytes = new byte[BuildSurfacePage.HeaderBytes + count * BuildSurfacePage.FaceBytes];
            BuildSurfacePage.EncodeHeader(bytes, Box, TotalFaces, Faces.Count, offset, count);
            for (var i = 0; i < count; i++)
            {
                var face = Faces[offset + i];
                var p = bytes.AsSpan(BuildSurfacePage.HeaderBytes + i * BuildSurfacePage.FaceBytes);
                BinaryPrimitives.WriteInt32LittleEndian(p, Box.Index(face.Cell.X - Box.X, face.Cell.Y - Box.Y, face.Cell.Z - Box.Z));
                p[4] = (byte)((int)face.Direction | ((int)face.Kind << 3));
                p[5] = face.Material;
            }
            yield return bytes;
            offset += count;
        } while (offset < Faces.Count);
    }
}

/// <summary>One compact surface page, decoded without game access. Since 0.2.0-dev.32.16.</summary>
public sealed class BuildSurfacePage
{
    internal const int HeaderBytes = 48, FaceBytes = 6;
    private const int Magic = 0x3153464b; // Kiln's KFS1 wire version, not a game value
    private BuildSurfacePage(CellBox box, int total, int retained, int offset, BuildSurfaceFace[] faces)
    {
        Box = box; TotalFaces = total; RetainedFaces = retained; Offset = offset; Faces = Array.AsReadOnly(faces);
    }
    /// <summary>The original selection.</summary>
    public CellBox Box { get; }
    /// <summary>Exact number of faces before thinning.</summary>
    public int TotalFaces { get; }
    /// <summary>Number of faces across all pages after thinning.</summary>
    public int RetainedFaces { get; }
    /// <summary>Index of this page's first face in the retained list.</summary>
    public int Offset { get; }
    /// <summary>Decoded world-cell faces in this page.</summary>
    public IReadOnlyList<BuildSurfaceFace> Faces { get; }
    /// <summary>Whether the original query omitted faces for its budget.</summary>
    public bool Thinned => RetainedFaces < TotalFaces;
    /// <summary>A non-null label for the page.</summary>
    public string DisplayName => $"faces {Offset}+{Faces.Count}/{RetainedFaces} in {Box}";

    internal static void EncodeHeader(Span<byte> bytes, CellBox box, int total, int retained, int offset, int count)
    {
        int[] fields = [Magic, box.X, box.Y, box.Z, box.SizeX, box.SizeY, box.SizeZ, total, retained, offset, count, 0];
        for (var i = 0; i < fields.Length; i++) BinaryPrimitives.WriteInt32LittleEndian(bytes[(i * 4)..], fields[i]);
    }

    /// <summary>Validates and decodes KFS1 bytes. Throws ArgumentException for unknown versions, malformed counts,
    /// coordinates, class/direction codes or trailing bytes. Does not assemble pages or trust a remote request id.</summary>
    [AnyThread]
    public static BuildSurfacePage Decode(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < HeaderBytes) throw InvalidPage();
        Span<int> h = stackalloc int[12];
        for (var i = 0; i < h.Length; i++) h[i] = BinaryPrimitives.ReadInt32LittleEndian(bytes[(i * 4)..]);
        var box = new CellBox(h[1], h[2], h[3], h[4], h[5], h[6]);
        Build.CheckBox(box);
        if (h[0] != Magic || h[11] != 0 || h[7] < 0 || h[7] > box.Count * 6 || h[8] < 0 || h[8] > h[7] ||
            h[9] < 0 || h[9] > h[8] || h[10] < 0 || h[10] > h[8] - h[9] ||
            (h[10] == 0 && (h[8] != 0 || h[9] != 0)) ||
            HeaderBytes + (long)h[10] * FaceBytes != bytes.Length ||
            (long)box.X + box.SizeX - 1 > int.MaxValue || (long)box.Y + box.SizeY - 1 > int.MaxValue ||
            (long)box.Z + box.SizeZ - 1 > int.MaxValue) throw InvalidPage();
        var faces = new BuildSurfaceFace[h[10]];
        for (var i = 0; i < faces.Length; i++)
        {
            var p = bytes[(HeaderBytes + i * FaceBytes)..];
            var index = BinaryPrimitives.ReadInt32LittleEndian(p);
            var direction = (BuildFaceDirection)(p[4] & 7);
            var kind = (BuildBlockKind)(p[4] >> 3);
            var material = p[5];
            if (index < 0 || index >= box.Count || direction > BuildFaceDirection.PositiveZ || kind > BuildBlockKind.Building ||
                (kind == BuildBlockKind.Building) != Voxel.Of(material).IsBuilding ||
                (kind == BuildBlockKind.Terrain && material == 0)) throw InvalidPage();
            faces[i] = new(new(box.X + index % box.SizeX, box.Y + index / box.SizeX % box.SizeY,
                box.Z + index / (box.SizeX * box.SizeY)), direction, material, kind);
        }
        return new(box, h[7], h[8], h[9], faces);
    }
    private static ArgumentException InvalidPage() => new("invalid KFS1 surface page", "bytes");
}

public static partial class Build
{
    /// <summary>The read-only surface extractor and build.read are available. Since 0.2.0-dev.32.16.</summary>
    [AnyThread, CapabilityGuard(Caps.Surface)]
    public static bool SurfaceAvailable
    {
        get { Rows.Ensure(); return Available && Capabilities.Is("build.read") && Capabilities.Is(Caps.Surface); }
    }

    /// <summary>Reads faces of masked cells plus their immediate neighbours, on the server tick. No writes. Missing
    /// tiles throw BuildException; unavailable build.read throws KilnUnavailableException. Budget zero counts only.
    /// To do the face work off the tick, read the box with its one-cell shell here and pass it to
    /// <see cref="BuildSurface.FromCells"/> (since 0.2.0-dev.32.18) on any thread: the result is the same.
    /// Since 0.2.0-dev.32.16.</summary>
    [TickThreadOnly, RequiresCapability(Caps.Surface)]
    public static BuildSurface Surface(CellBox box, BuildSurfaceMask mask, int faceBudget = 50_000)
    {
        Services.RequireTickThread("Build.Surface");
        var boxes = SurfaceBoxes(box, mask, faceBudget);
        if (!SurfaceAvailable) throw ServiceCaps.Unavailable(Caps.Surface, Capabilities.Why("build.read"));
        var reads = boxes.Select(Read).ToArray();
        // Laid out as BuildSurface.FromCells takes cells, so both share one face pass: the box grown by one cell, its six
        // face slabs from the neighbour reads. The shell's edges and corners are never read, by either.
        int sx = box.SizeX, sy = box.SizeY, sz = box.SizeZ, gx = sx + 2, gxy = gx * (sy + 2);
        var cells = new Voxel[ShellCells(box)];
        for (var z = 0; z < sz; z++)
        {
            var layer = (z + 1) * gxy;
            for (var y = 0; y < sy; y++)
            {
                var row = layer + (y + 1) * gx;
                Array.Copy(reads[0], box.Index(0, y, z), cells, row + 1, sx);
                cells[row] = reads[1][z * sy + y];            // x - 1
                cells[row + sx + 1] = reads[2][z * sy + y];   // x + SizeX
            }
            Array.Copy(reads[3], z * sx, cells, layer + 1, sx);                 // y - 1
            Array.Copy(reads[4], z * sx, cells, layer + (sy + 1) * gx + 1, sx); // y + SizeY
        }
        for (var y = 0; y < sy; y++)
        {
            Array.Copy(reads[5], y * sx, cells, (y + 1) * gx + 1, sx);                   // z - 1
            Array.Copy(reads[6], y * sx, cells, (sz + 1) * gxy + (y + 1) * gx + 1, sx);  // z + SizeZ
        }
        return SurfaceOf(box, cells, mask, faceBudget);
    }

    // The cells of the box grown by one on every side (at most about 12.6 M for a box Build.CheckBox allows).
    internal static int ShellCells(CellBox box) => (box.SizeX + 2) * (box.SizeY + 2) * (box.SizeZ + 2);

    // The face pass of Surface and BuildSurface.FromCells (since 0.2.0-dev.32.18 one pass for both): cells is the box grown
    // by one cell on every side, x fastest. Pure: no world access, any thread.
    internal static BuildSurface SurfaceOf(CellBox box, ReadOnlySpan<Voxel> cells, BuildSurfaceMask mask, int faceBudget)
    {
        bool[]? materials = null;
        if (mask.Materials.Count > 0)
        {
            materials = new bool[256];
            foreach (var m in mask.Materials) materials[m] = true;
        }
        var total = FacePass(box, cells, mask, materials, null, 0);
        var faces = new BuildSurfaceFace[Math.Min(total, faceBudget)];
        if (faces.Length > 0) FacePass(box, cells, mask, materials, faces, total);
        return new(box, total, faces);
    }

    // With faces null, counts the faces; otherwise keeps faces.Length of the total in z/y/x order, then negative/positive
    // x, y, z, the ordinal floor(i * total / budget) for the i-th kept face, spreading samples across the complete order.
    private static int FacePass(CellBox box, ReadOnlySpan<Voxel> cells, BuildSurfaceMask mask, bool[]? materials,
        BuildSurfaceFace[]? faces, int total)
    {
        int gx = box.SizeX + 2, gxy = gx * (box.SizeY + 2);
        ReadOnlySpan<int> step = [-1, 1, -gx, gx, -gxy, gxy];  // BuildFaceDirection order
        int count = 0, ordinal = 0, retained = 0;
        for (var z = 0; z < box.SizeZ; z++)
        for (var y = 0; y < box.SizeY; y++)
        {
            var i = (z + 1) * gxy + (y + 1) * gx + 1;
            for (var x = 0; x < box.SizeX; x++, i++)
            {
                var cell = cells[i];
                var kind = SurfaceKind(cell);
                if ((mask.Classes & (BuildSurfaceClasses)(1 << (int)kind)) == 0 || (materials is not null && !materials[cell.Material])) continue;
                var air = kind == BuildBlockKind.Air;
                // Surface-only means next to air, even when the caller explicitly selects air cells. An enclosed
                // air cavity has faces against solids but is not next to air, so it does not pass this filter.
                if (mask.SurfaceOnly && air)
                {
                    var nextToAir = false;
                    for (var d = 0; d < 6 && !nextToAir; d++) nextToAir = SurfaceKind(cells[i + step[d]]) == BuildBlockKind.Air;
                    if (!nextToAir) continue;
                }
                for (var d = 0; d < 6; d++)
                {
                    if (air == (SurfaceKind(cells[i + step[d]]) == BuildBlockKind.Air)) continue;
                    if (faces is null) count++;
                    else
                    {
                        if (retained < faces.Length && ordinal == (long)retained * total / faces.Length)
                            faces[retained++] = new(new(box.X + x, box.Y + y, box.Z + z), (BuildFaceDirection)d, cell.Material, kind);
                        ordinal++;
                    }
                }
            }
        }
        return count;
    }

    /// <summary>Waits for the box and its immediate neighbour slabs with one shared timeout, then calls Surface.
    /// Default timeout 20 seconds; waits run on the existing Build.Load tick scheduler. Since 0.2.0-dev.32.16. The timeout
    /// reads as Build.Load's: since 0.2.0-dev.32.18 one longer than the clock's dates reach (such as
    /// <see cref="TimeSpan.MaxValue"/>) and <see cref="Timeout.InfiniteTimeSpan"/> wait without an end (before, the first
    /// threw <see cref="ArgumentOutOfRangeException"/> and the second had already run out); any other negative timeout has
    /// already run out.</summary>
    [TickThreadOnly, RequiresCapability(Caps.Surface)]
    public static async Task<BuildSurface> SurfaceAsync(CellBox box, BuildSurfaceMask mask, int faceBudget = 50_000, TimeSpan? timeout = null)
    {
        Services.RequireTickThread("Build.SurfaceAsync");
        var boxes = SurfaceBoxes(box, mask, faceBudget);
        if (!SurfaceAvailable) throw ServiceCaps.Unavailable(Caps.Surface, Capabilities.Why("build.read"));
        // One deadline for all seven boxes, as in Load.
        var until = Until(Build.Elapsed, timeout ?? TimeSpan.FromSeconds(20));
        foreach (var part in boxes)
            if (!await Load(part, Left(until)))
                throw new BuildException($"voxel tiles under surface {box} and its neighbours did not load", BuildNative.Unavailable);
        return Surface(box, mask, faceBudget);
    }

    // The same occupancy rule as block_ops.cpp classify(), using the existing Voxel representation.
    private static BuildBlockKind SurfaceKind(Voxel v) => v.IsBuilding ? BuildBlockKind.Building :
        v.Material != 0 && !v.IsAir ? BuildBlockKind.Terrain : BuildBlockKind.Air;

    private static CellBox[] SurfaceBoxes(CellBox box, BuildSurfaceMask mask, int budget)
    {
        CheckSurface(box, mask, budget);
        return [box,
            new(box.X - 1, box.Y, box.Z, 1, box.SizeY, box.SizeZ), new(box.X + box.SizeX, box.Y, box.Z, 1, box.SizeY, box.SizeZ),
            new(box.X, box.Y - 1, box.Z, box.SizeX, 1, box.SizeZ), new(box.X, box.Y + box.SizeY, box.Z, box.SizeX, 1, box.SizeZ),
            new(box.X, box.Y, box.Z - 1, box.SizeX, box.SizeY, 1), new(box.X, box.Y, box.Z + box.SizeZ, box.SizeX, box.SizeY, 1)];
    }

    // The argument rules of Surface, SurfaceAsync and BuildSurface.FromCells. Pure: any thread.
    internal static void CheckSurface(CellBox box, BuildSurfaceMask mask, int budget)
    {
        CheckBox(box);
        ArgumentNullException.ThrowIfNull(mask);
        ArgumentNullException.ThrowIfNull(mask.Materials);
        if ((mask.Classes & ~BuildSurfaceClasses.All) != 0) throw new ArgumentOutOfRangeException(nameof(mask), "unknown surface class bits");
        if (budget < 0) throw new ArgumentOutOfRangeException(nameof(budget));
        if (box.X == int.MinValue || box.Y == int.MinValue || box.Z == int.MinValue ||
            (long)box.X + box.SizeX > int.MaxValue || (long)box.Y + box.SizeY > int.MaxValue ||
            (long)box.Z + box.SizeZ > int.MaxValue) throw new ArgumentException("surface neighbours exceed cell coordinates", nameof(box));
    }
}
