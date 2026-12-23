// SPDX-License-Identifier: MIT
// Prepared block writes (since 0.2.0-dev.32.18): BuildPatchSet, Build.ApplyPatches, Build.ReadInto, Build.Snapshot and the
// mirror of kiln.build's write_blocks (native/core/abi/services/kiln_build.h, "Prepared block writes"). Patch jobs are in
// PatchJobs.cs. Usage: docs/kiln/services/build.md ("Prepared block writes").
using System.Buffers;
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>Cell changes prepared ahead (on any thread), binned into the engine's commit blocks, for
/// <see cref="Build.ApplyPatches"/> or <see cref="Build.StartPatchJob"/>. Fill it on a worker (each Add takes the set's
/// lock), then apply it on the tick thread: the game's writer then reads, changes and commits only the blocks the set
/// touches, each once. A cell added with an expected value is a compare-and-write: it is written only while the world still
/// holds that value when its block commits. A cell that changed since is left as it is and counted in
/// <see cref="BuildPatchProgress.CellsKept"/> if it differs from the requested value. A cell added without one is written as given. Adding a cell again replaces
/// what the set held for it; a cell whose expected value equals its new value changes nothing, so the set drops it (and what
/// it held for that cell). The first apply seals the set (later Adds throw <see cref="InvalidOperationException"/>); its
/// blocks then go in the order the set first touched them. Kiln sets no limit on a set's size: it holds a few bytes per cell
/// of every block it touches, the caller's memory. Since 0.2.0-dev.32.18.</summary>
public sealed class BuildPatchSet
{
    // A block's cells go in arrays of edge^3 and in one native block record; Build's box bound (Build.CheckBox: 4 Mi cells)
    // caps a block at 128 cells per edge (2 Mi cells).
    private const int MaxEdge = 128;
    // kiln.build's coordinate bound (native/services/build/voxel.cpp box_ok): every block lies inside -2^24..2^24 cells.
    private const long Bound = 1L << 24;
    // KilnBuildBlockWrite.modes (KILN_BUILD_CELL_*)
    internal const byte Leave = 0, Write = 1, Expect = 2;

    internal sealed class Block(CellPos origin, int cells)
    {
        public readonly CellPos Origin = origin;
        public readonly Voxel[] After = new Voxel[cells];
        public readonly byte[] Modes = new byte[cells];
        public Voxel[]? Expected;
        public int Count;  // cells not Leave
    }

    private readonly object _lock = new();
    private readonly Dictionary<CellPos, int> _index = new();  // block origin -> _blocks; dropped when sealed
    private readonly List<Block> _blocks = new();
    private CellPos _lastOrigin;
    private int _lastAt = -1;
    private long _cells;
    private int _nonEmpty;
    private int _x0 = int.MaxValue, _y0 = int.MaxValue, _z0 = int.MaxValue, _x1 = int.MinValue, _y1 = int.MinValue, _z1 = int.MinValue;
    private bool _boundsStale;  // a cell was dropped: the inclusive corners above may be loose
    private bool _sealed, _byCalls, _byJob, _applying;
    private int _next;          // the next block to apply
    private long _cellsDone, _changed, _kept;
    private bool _verified = true;
    private bool _lastWaiting;  // the last apply's
    private BuildRefusal _lastRefusal;
    private uint _lastZone;

    /// <summary>An empty set for the blocks of <paramref name="grid"/> (<see cref="Build.Grid"/>; its
    /// <see cref="VoxelGrid.BlockEdge"/> bins the cells).</summary>
    /// <exception cref="ArgumentException">The grid reports no commit block, or
    /// one above 128 cells per edge.</exception>
    public BuildPatchSet(VoxelGrid grid)
    {
        ArgumentNullException.ThrowIfNull(grid);
        if (grid.BlockEdge is <= 0 or > MaxEdge)
            throw new ArgumentException($"the grid reports a commit block of {grid.BlockEdge} cells per edge; patch sets need 1 to {MaxEdge}", nameof(grid));
        BlockEdge = grid.BlockEdge;
        CellsPerBlock = BlockEdge * BlockEdge * BlockEdge;
    }

    /// <summary>The commit block's edge in cells that the set bins into (the grid's <see cref="VoxelGrid.BlockEdge"/>).</summary>
    public int BlockEdge { get; }

    internal int CellsPerBlock { get; }

    /// <summary>One cell: <paramref name="after"/>, or, with <paramref name="expected"/>, <paramref name="after"/> only while the
    /// world still holds <paramref name="expected"/> when its block commits. Any thread.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The cell's block lies outside kiln.build's coordinates (2^24 cells from
    /// the origin on each axis).</exception>
    /// <exception cref="InvalidOperationException">The set is being applied.</exception>
    [AnyThread]
    public void Add(CellPos cell, Voxel after, Voxel? expected = null)
    {
        CheckBlocks(cell.X, cell.Y, cell.Z, cell.X, cell.Y, cell.Z, nameof(cell));
        lock (_lock)
        {
            ThrowIfSealed();
            Put(cell.X, cell.Y, cell.Z, after, expected.HasValue, expected.GetValueOrDefault());
        }
    }

    /// <summary>The cells of a box, in the box's order (x fastest): <paramref name="after"/>, each only while the world still
    /// holds its <paramref name="expected"/> value when given (a <see cref="BuildSnapshot.Expected"/> or a
    /// <see cref="Build.Read"/> of the box), and only where <paramref name="mask"/> is true when given. All of the box or
    /// none of it goes in. Any thread.</summary>
    /// <exception cref="ArgumentException">The box is empty, or a span does not have one value per cell of it.</exception>
    /// <exception cref="ArgumentOutOfRangeException">A block of the box lies outside kiln.build's coordinates (2^24 cells from
    /// the origin on each axis).</exception>
    /// <exception cref="InvalidOperationException">The set is being applied.</exception>
    [AnyThread]
    public void Add(CellBox box, ReadOnlySpan<Voxel> after, ReadOnlySpan<Voxel> expected = default, ReadOnlySpan<bool> mask = default)
    {
        if (box.IsEmpty) throw new ArgumentException($"cell box {box} is empty", nameof(box));
        // Check before multiplying: an oversized box can wrap CellBox.Count even inside the coordinate bound.
        if (box.SizeX > after.Length / box.SizeY / box.SizeZ || after.Length != box.Count)
            throw new ArgumentException($"{after.Length} cells do not fit box {box}", nameof(after));
        if (!expected.IsEmpty && expected.Length != box.Count)
            throw new ArgumentException($"{expected.Length} expected cells for a box of {box.Count}", nameof(expected));
        if (!mask.IsEmpty && mask.Length != box.Count) throw new ArgumentException($"{mask.Length} mask values for a box of {box.Count}", nameof(mask));
        CheckBlocks(box.X, box.Y, box.Z, (long)box.X + box.SizeX - 1, (long)box.Y + box.SizeY - 1, (long)box.Z + box.SizeZ - 1, nameof(box));
        var hasExpected = !expected.IsEmpty;
        lock (_lock)
        {
            ThrowIfSealed();
            for (int z = 0, i = 0; z < box.SizeZ; z++)
            for (var y = 0; y < box.SizeY; y++)
            for (var x = 0; x < box.SizeX; x++, i++)
            {
                if (!mask.IsEmpty && !mask[i]) continue;
                Put(box.X + x, box.Y + y, box.Z + z, after[i], hasExpected, hasExpected ? expected[i] : default);
            }
        }
    }

    /// <summary>The blocks that hold a cell of the set. Any thread.</summary>
    public int Blocks { get { lock (_lock) return _sealed ? _blocks.Count : _nonEmpty; } }

    /// <summary>The cells the set holds. Any thread.</summary>
    public long Cells { get { lock (_lock) return _cells; } }

    /// <summary>The smallest box holding every cell of the set; empty (all zero) for an empty set. Any thread.</summary>
    public CellBox Bounds { get { lock (_lock) return BoundsLocked(); } }

    /// <summary>The totals of the applies so far (every <see cref="Build.ApplyPatches"/> call, or the patch job's slices).
    /// Any thread.</summary>
    public BuildPatchProgress Progress
    {
        get
        {
            lock (_lock)
            {
                var total = _sealed ? _blocks.Count : _nonEmpty;
                return new(_next, total - _next, _changed, _kept, _verified, _lastWaiting, _lastRefusal, _lastZone);
            }
        }
    }

    /// <summary>Never-null UI name.</summary>
    public string DisplayName { get { lock (_lock) return $"{_cells} cells in {(_sealed ? _blocks.Count : _nonEmpty)} blocks"; } }

    private static long Down(long v, int edge) => v >= 0 ? v / edge * edge : -((-v + edge - 1) / edge) * edge;

    private void CheckBlocks(long x0, long y0, long z0, long x1, long y1, long z1, string param)
    {
        if (Down(x0, BlockEdge) < -Bound || Down(y0, BlockEdge) < -Bound || Down(z0, BlockEdge) < -Bound ||
            Down(x1, BlockEdge) + BlockEdge > Bound || Down(y1, BlockEdge) + BlockEdge > Bound || Down(z1, BlockEdge) + BlockEdge > Bound)
            throw new ArgumentOutOfRangeException(param, $"cells {x0},{y0},{z0} to {x1},{y1},{z1} reach a block outside kiln.build's coordinates (2^24 cells from the origin)");
    }

    private void ThrowIfSealed()
    {
        if (_sealed) throw new InvalidOperationException("the set is being applied; no cell can be added (make a new set)");
    }

    private void Put(int x, int y, int z, Voxel after, bool hasExpected, Voxel expected)
    {
        var origin = new CellPos((int)Down(x, BlockEdge), (int)Down(y, BlockEdge), (int)Down(z, BlockEdge));
        var drop = hasExpected && after == expected;
        int at;
        if (_lastAt >= 0 && origin == _lastOrigin) at = _lastAt;
        else if (!_index.TryGetValue(origin, out at))
        {
            if (drop) return;  // nothing held, nothing to hold
            at = _blocks.Count;
            _blocks.Add(new Block(origin, CellsPerBlock));
            _index.Add(origin, at);
        }
        _lastOrigin = origin; _lastAt = at;
        var block = _blocks[at];
        var k = ((z - origin.Z) * BlockEdge + (y - origin.Y)) * BlockEdge + (x - origin.X);
        var had = block.Modes[k] != Leave;
        if (drop)
        {
            if (!had) return;
            block.Modes[k] = Leave;
            if (--block.Count == 0) _nonEmpty--;
            _cells--;
            _boundsStale = true;
            return;
        }
        block.After[k] = after;
        if (hasExpected) { (block.Expected ??= new Voxel[CellsPerBlock])[k] = expected; block.Modes[k] = Expect; }
        else block.Modes[k] = Write;
        if (had) return;
        if (block.Count++ == 0) _nonEmpty++;
        _cells++;
        Grow(x, y, z);
    }

    private void Grow(int x, int y, int z)
    {
        if (x < _x0) _x0 = x;
        if (y < _y0) _y0 = y;
        if (z < _z0) _z0 = z;
        if (x > _x1) _x1 = x;
        if (y > _y1) _y1 = y;
        if (z > _z1) _z1 = z;
    }

    private CellBox BoundsLocked()
    {
        if (_boundsStale)
        {
            _boundsStale = false;
            _x0 = _y0 = _z0 = int.MaxValue; _x1 = _y1 = _z1 = int.MinValue;
            foreach (var b in _blocks)
                if (b.Count > 0) Grow(b, 0, CellsPerBlock);
        }
        return _cells == 0 ? default : new CellBox(_x0, _y0, _z0, _x1 - _x0 + 1, _y1 - _y0 + 1, _z1 - _z0 + 1);
    }

    // the cells of a block that are not Leave widen the corners
    private void Grow(Block b, int from, int to)
    {
        for (var k = from; k < to; k++)
        {
            if (b.Modes[k] == Leave) continue;
            Grow(b.Origin.X + k % BlockEdge, b.Origin.Y + k / BlockEdge % BlockEdge, b.Origin.Z + k / (BlockEdge * BlockEdge));
        }
    }

    // ---- applying (tick thread, Build.ApplyPatchStep) ----

    internal void ClaimCalls()
    {
        lock (_lock)
        {
            if (_byJob) throw new InvalidOperationException("a build job applies this set (Build.StartPatchJob); ApplyPatches cannot apply it too");
            _byCalls = true;
            SealLocked();
        }
    }

    /// <summary>Throws as <see cref="ClaimJob"/> would, and claims nothing.</summary>
    internal void CheckJobClaim()
    {
        lock (_lock)
            if (_byJob || _byCalls) throw new InvalidOperationException("this set is already being applied; make a new set for another job");
    }

    internal void ClaimJob()
    {
        lock (_lock)
        {
            CheckJobClaim();
            _byJob = true;
            SealLocked();
        }
    }

    // BuildEditingEvent and BuildEditEvent handlers run on the tick and can call ApplyPatches again.
    internal void EnterStep()
    {
        lock (_lock)
        {
            if (_applying) throw new InvalidOperationException("this patch set is already being applied in the current call");
            _applying = true;
        }
    }

    internal void LeaveStep() { lock (_lock) _applying = false; }

    private void SealLocked()
    {
        if (_sealed) return;
        _sealed = true;
        _blocks.RemoveAll(b => b.Count == 0);
        _index.Clear();
        _lastAt = -1;
    }

    internal bool Finished { get { lock (_lock) return _sealed && _next >= _blocks.Count; } }

    // cells of the blocks applied so far
    internal long CellsDone { get { lock (_lock) return _cellsDone; } }

    /// <summary>The next blocks to apply: at most <paramref name="max"/>, from <paramref name="first"/>.</summary>
    internal int NextChunk(int max, out int first)
    {
        lock (_lock)
        {
            first = _next;
            return (int)Math.Min(max, _blocks.Count - _next);
        }
    }

    internal CellPos OriginAt(int i) { lock (_lock) return _blocks[i].Origin; }

    internal bool HasExpected(int first, int count)
    {
        lock (_lock)
        {
            for (var i = first; i < first + count; i++)
                if (_blocks[i].Expected is not null) return true;
            return false;
        }
    }

    /// <summary>Fills the native buffers of blocks first..first+count and returns the box of their cells.</summary>
    internal CellBox Fill(int first, int count, int[] origins, Voxel[] cells, byte[] modes, Voxel[]? expected)
    {
        lock (_lock)
        {
            int x0 = int.MaxValue, y0 = int.MaxValue, z0 = int.MaxValue, x1 = int.MinValue, y1 = int.MinValue, z1 = int.MinValue;
            var per = CellsPerBlock;
            for (var i = 0; i < count; i++)
            {
                var b = _blocks[first + i];
                origins[3 * i] = b.Origin.X; origins[3 * i + 1] = b.Origin.Y; origins[3 * i + 2] = b.Origin.Z;
                Array.Copy(b.After, 0, cells, i * per, per);
                Array.Copy(b.Modes, 0, modes, i * per, per);
                if (expected is not null && b.Expected is not null) Array.Copy(b.Expected, 0, expected, i * per, per);
                for (var k = 0; k < per; k++)
                {
                    if (b.Modes[k] == Leave) continue;
                    int x = b.Origin.X + k % BlockEdge, y = b.Origin.Y + k / BlockEdge % BlockEdge, z = b.Origin.Z + k / (BlockEdge * BlockEdge);
                    if (x < x0) x0 = x;
                    if (y < y0) y0 = y;
                    if (z < z0) z0 = z;
                    if (x > x1) x1 = x;
                    if (y > y1) y1 = y;
                    if (z > z1) z1 = z;
                }
            }
            return new CellBox(x0, y0, z0, x1 - x0 + 1, y1 - y0 + 1, z1 - z0 + 1);
        }
    }

    /// <summary>Moves past the <paramref name="done"/> blocks from <paramref name="first"/> that a native call finished.</summary>
    internal void Advance(int first, int done, long changed, long kept, bool verified, bool waiting)
    {
        lock (_lock)
        {
            if (first != _next) throw new InvalidOperationException("the set was applied by two callers at once");
            for (var i = 0; i < done; i++) _cellsDone += _blocks[first + i].Count;
            _next += done;
            _changed += changed;
            _kept += kept;
            _verified &= verified;
            _lastWaiting = waiting;
            _lastRefusal = BuildRefusal.None;
            _lastZone = 0;
        }
    }

    // the last apply's wait or refusal, for Progress
    internal void Note(bool waiting, BuildRefusal refusal, uint zone)
    {
        lock (_lock) { _lastWaiting = waiting; _lastRefusal = refusal; _lastZone = zone; }
    }
}

/// <summary>Where a <see cref="BuildPatchSet"/> stands: what <see cref="Build.ApplyPatches"/> returns after each call, and
/// <see cref="BuildPatchSet.Progress"/>. The counts are totals over the set's applies so far; <see cref="Waiting"/> and
/// <see cref="Refusal"/> are the last call's. Since 0.2.0-dev.32.18.</summary>
public sealed class BuildPatchProgress
{
    private readonly uint _zone;

    internal BuildPatchProgress(int applied, int left, long changed, long kept, bool verified, bool waiting, BuildRefusal refusal, uint zone)
    {
        BlocksApplied = applied; BlocksLeft = left; CellsChanged = changed; CellsKept = kept; Verified = verified;
        Waiting = waiting; Refusal = refusal; _zone = zone;
    }

    /// <summary>Blocks applied so far (read, set, committed when a cell changed, read back).</summary>
    public int BlocksApplied { get; }

    /// <summary>Blocks still to apply.</summary>
    public int BlocksLeft { get; }

    /// <summary>Cells changed in applied blocks so far, using the intended changes if read-back failed.</summary>
    public long CellsChanged { get; }

    /// <summary>Cells added with an expected value that the world no longer held when their block committed, so they were left
    /// as they are. Cells that already hold the requested value are excluded.</summary>
    public long CellsKept { get; }

    /// <summary>Every block applied so far read back as it was written.</summary>
    public bool Verified { get; }

    /// <summary>The last call stopped at a block whose voxel tiles are not loaded; they are asked for (they arrive within a few
    /// seconds), so calling again a few steps later goes on. The blocks before it went.</summary>
    public bool Waiting { get; }

    /// <summary>Why the last call wrote nothing: <see cref="BuildRefusal.Zone"/> or <see cref="BuildRefusal.Base"/> (a block's
    /// changed cells; nothing of the call was written and the set stays where it was), <see cref="BuildRefusal.Canceled"/>
    /// (a <see cref="BuildEditingEvent"/> handler); <see cref="BuildRefusal.None"/> otherwise.</summary>
    public BuildRefusal Refusal { get; }

    /// <summary>True when the last call was refused (<see cref="Refusal"/> is not <see cref="BuildRefusal.None"/>).</summary>
    public bool Refused => Refusal != BuildRefusal.None;

    /// <summary>The set is applied: no block is left.</summary>
    public bool Done => BlocksLeft == 0;

    /// <summary>Why the last call stopped short, in words: its refusal, or the tiles it waits for; empty otherwise. Never
    /// null.</summary>
    public string Reason => Refusal switch
    {
        BuildRefusal.Zone when _zone == uint.MaxValue => "the protection zones there could not be checked",
        BuildRefusal.Zone => $"a protection zone denies the edit (zone {_zone})",
        BuildRefusal.Base when _zone == 0 => "the player-base mapping is unavailable or unreadable",
        BuildRefusal.Base => $"a block touches a player base (altar {_zone})",
        BuildRefusal.Canceled => "a BuildEditingEvent handler canceled the edit",
        BuildRefusal.None => Waiting ? "waiting for voxel tiles to stream in (asked for)" : "",
        _ => Refusal.ToString(),
    };

    /// <summary>Never-null UI name.</summary>
    public string DisplayName => $"{BlocksApplied}/{BlocksApplied + BlocksLeft} blocks, {CellsChanged} cells changed" +
        (CellsKept > 0 ? $", {CellsKept} kept" : "") + (Reason.Length > 0 ? $" ({Reason})" : "");
}

/// <summary>The cells of a box as they were when <see cref="Build.Snapshot"/> read them on the tick. Immutable, so usable on
/// any thread: prepare a <see cref="BuildPatchSet"/> from it on a worker, with its cells as the expected values, and only
/// what nobody changed since is written. Since 0.2.0-dev.32.18.</summary>
public sealed class BuildSnapshot
{
    private readonly Voxel[] _cells;

    internal BuildSnapshot(CellBox box, VoxelGrid grid, Voxel[] cells)
    {
        Box = box; Grid = grid; _cells = cells;
    }

    /// <summary>The box read.</summary>
    public CellBox Box { get; }

    /// <summary>The grid the cells belong to (its <see cref="VoxelGrid.BlockEdge"/> is what a <see cref="BuildPatchSet"/>
    /// made from it bins into).</summary>
    public VoxelGrid Grid { get; }

    /// <summary>The cells, in the box's order (x fastest).</summary>
    public ReadOnlySpan<Voxel> Cells => _cells;

    /// <summary>The cell at <paramref name="cell"/> (cell coordinates, inside <see cref="Box"/>).</summary>
    /// <exception cref="ArgumentOutOfRangeException">The cell is outside the box.</exception>
    [AnyThread]
    public Voxel At(CellPos cell)
    {
        if (!Box.Contains(cell)) throw new ArgumentOutOfRangeException(nameof(cell), $"cell {cell} is outside the snapshot's box {Box}");
        return _cells[Box.Index(cell.X - Box.X, cell.Y - Box.Y, cell.Z - Box.Z)];
    }

    /// <summary>Copies the cells (the box's order) to the start of <paramref name="destination"/>, which needs room for
    /// all of them.</summary>
    /// <exception cref="ArgumentException">The destination is shorter than the box.</exception>
    [AnyThread]
    public void CopyTo(Span<Voxel> destination)
    {
        if (destination.Length < _cells.Length)
            throw new ArgumentException($"{destination.Length} cells of room for a box of {_cells.Length}", nameof(destination));
        _cells.CopyTo(destination);
    }

    /// <summary>A new array of the cells of <paramref name="box"/> (inside <see cref="Box"/>), in its order: the expected values
    /// of a compare-and-write of that box (<see cref="BuildPatchSet.Add(CellBox, ReadOnlySpan{Voxel}, ReadOnlySpan{Voxel}, ReadOnlySpan{bool})"/>,
    /// <see cref="Build.WriteIfUnchanged"/>).</summary>
    /// <exception cref="ArgumentException">The box is empty or not inside the snapshot's box.</exception>
    [AnyThread]
    public Voxel[] Expected(CellBox box)
    {
        if (box.IsEmpty || !Box.Contains(box.Min) || !Box.Contains(new CellPos(box.End.X - 1, box.End.Y - 1, box.End.Z - 1)))
            throw new ArgumentException($"box {box} is empty or not inside the snapshot's box {Box}", nameof(box));
        var result = new Voxel[box.Count];
        var k = 0;
        for (var z = 0; z < box.SizeZ; z++)
        for (var y = 0; y < box.SizeY; y++, k += box.SizeX)
            Array.Copy(_cells, Box.Index(box.X - Box.X, box.Y - Box.Y + y, box.Z - Box.Z + z), result, k, box.SizeX);
        return result;
    }

    /// <summary>Never-null UI name.</summary>
    public string DisplayName => $"{_cells.Length} cells at {Box}";
}

// Mirror of kiln_build.h's prepared block writes (since 0.2.0-dev.32.18): KilnBuildBlockWrite (88 bytes),
// KilnBuildBlockResult (48 bytes) and write_blocks at offset 232 of the table (240 bytes).
internal static unsafe class BuildPatchNative
{
    [StructLayout(LayoutKind.Sequential)]
    public struct BlockWrite
    {
        public uint Size, Flags, Edge, Count;
        public int* Origins;
        public ushort* Cells;
        public byte* Modes;
        public ushort* Expected;
        public ushort* Before;
        public ushort* After;
        public uint Actor, Reserved;
        public NativeStr OriginMod;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct BlockResult
    {
        public uint Size, Flags, Done, BlocksWritten;
        public ulong CellsChanged, CellsKept;
        public uint Zone, At;
        public double Milliseconds;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct TableBlocks
    {
        public BuildNative.TableZones Zones;
        public delegate* unmanaged[Cdecl]<ulong, BlockWrite*, BlockResult*, int> WriteBlocks;
    }

    /// <summary>The table with write_blocks when this kiln.build has it, else null.</summary>
    public static TableBlocks* Blocks(BuildNative.Table* t) =>
        t != null && t->Header.Size >= (uint)sizeof(TableBlocks) && sizeof(BlockWrite) == 88 && sizeof(BlockResult) == 48
            && ((TableBlocks*)t)->WriteBlocks != null
            ? (TableBlocks*)t : null;
}

public static partial class Build
{
    /// <summary>The row of prepared block writes (<see cref="ApplyPatches"/>, <see cref="StartPatchJob"/>): kiln.build has
    /// write_blocks (0.2.0-dev.32.18). Since 0.2.0-dev.32.18.</summary>
    internal const string PatchesCapability = "build.patches";

    /// <summary>Whether <see cref="ApplyPatches"/> and <see cref="StartPatchJob"/> can run: capability <c>build.patches</c>
    /// (kiln.build's block writer, 0.2.0-dev.32.18 or later) and the rows of the reads and writes it makes,
    /// <c>build.read</c> and <c>build.write</c>. Since 0.2.0-dev.32.18.</summary>
    [AnyThread, CapabilityGuard(PatchesCapability, "build.read", "build.write")]
    public static unsafe bool PatchesAvailable
    {
        get
        {
            Rows.Ensure();
            return BuildPatchNative.Blocks(T) != null && Capabilities.Is(PatchesCapability) && Capabilities.Is("build.read") && Capabilities.Is("build.write");
        }
    }

    /// <summary>Reads the cells of a box (x fastest) into the caller's buffer, which needs room for
    /// <see cref="CellBox.Count"/> cells (more is left as it was). Allocates nothing, so a loop that reuses one buffer makes
    /// no garbage. False when a tile is not loaded: it is asked for, and the buffer holds what is loaded (as
    /// <see cref="TryRead"/>). Since 0.2.0-dev.32.18.</summary>
    /// <exception cref="ArgumentException">The box is empty or too big (<see cref="Read"/>'s bounds), or the buffer is shorter
    /// than the box.</exception>
    [TickThreadOnly]
    [RequiresCapability("kiln.build")]
    public static unsafe bool ReadInto(CellBox box, Span<Voxel> cells)
    {
        var t = Require("Build.ReadInto");
        CheckBox(box);
        if (cells.Length < box.Count) throw new ArgumentException($"{cells.Length} cells of room for a box of {box.Count}", nameof(cells));
        int* o = stackalloc int[3] { box.X, box.Y, box.Z };
        uint* d = stackalloc uint[3] { (uint)box.SizeX, (uint)box.SizeY, (uint)box.SizeZ };
        int rc;
        fixed (Voxel* p = cells) rc = t->Read(o, d, (ushort*)p, (nuint)box.Count);
        if (rc == BuildNative.Unavailable)
        {
            t->Ready(o, d);  // ask for the tiles
            return false;
        }
        Check(rc, "read");
        return true;
    }

    /// <summary>Reads a box on the tick into an immutable <see cref="BuildSnapshot"/> that any thread may read. Throws
    /// <see cref="BuildException"/> when a tile is not loaded (as <see cref="Read"/>). Since 0.2.0-dev.32.18.</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.build")]
    public static BuildSnapshot Snapshot(CellBox box)
    {
        var cells = Read(box);
        return new BuildSnapshot(box, G, cells);
    }

    /// <summary>Applies the next blocks of a <see cref="BuildPatchSet"/>, at most <paramref name="maxBlocks"/>, in one native
    /// call. Per block, the game's writer reads it, sets the set's cells (a cell with an expected value only while the world
    /// still holds it), commits it once when a cell changed and reads it back. Call again (a later step, say) for the next
    /// blocks until <see cref="BuildPatchProgress.Done"/>: <paramref name="maxBlocks"/> is the pace, the caller's choice, and
    /// Kiln sets no limit on it (a block is <see cref="BuildPatchSet.BlockEdge"/> cubed cells, and a call takes longer with
    /// more of them). A set is applied by these calls or by one <see cref="StartPatchJob"/>, not both.
    /// <para>Each call is one edit: one <see cref="BuildEditingEvent"/> and one <see cref="BuildEditEvent"/> (kind
    /// <see cref="BuildEditKind.Write"/>) over the box of its blocks' cells, and one history entry. Pass a transaction's
    /// <see cref="BuildTransaction.Options"/> to join it, so the whole set undoes as one edit. Build's rules hold: player
    /// bases (<see cref="BuildFlags.InBases"/>) and zones (<see cref="BuildFlags.RespectZones"/>) are checked on every block's
    /// changed cells before anything commits, and a refusal writes nothing of the call (the set stays where it was); the save
    /// rule (<see cref="BuildFlags.Transient"/>, <see cref="BuildFlags.GameSave"/>) as for <see cref="Write"/>. The call stops
    /// at the first block whose voxel tiles are not loaded and asks for them (<see cref="BuildPatchProgress.Waiting"/>;
    /// unloaded tiles found before editing post no events). <see cref="BuildFlags.Unloaded"/> can skip streaming for a
    /// block whose cells have no expected values. It never waits,
    /// so <see cref="BuildOptions.LoadTimeout"/> plays no part (the caller calls again; a <see cref="StartPatchJob"/> waits
    /// up to its LoadTimeout). Since 0.2.0-dev.32.18.</para></summary>
    /// <param name="set">The cells to write.</param>
    /// <param name="maxBlocks">The most blocks this call applies; at least 1.</param>
    /// <param name="options">How to write (journal, flags, actor, label; a transaction's options to join it), or null for the
    /// defaults.</param>
    /// <returns>The set's progress after the call.</returns>
    /// <exception cref="ArgumentException">A dry run (there is none), or a set made for another block edge than this world's
    /// grid, or transient flags combined with Unloaded or GameSave.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxBlocks"/> is below 1.</exception>
    /// <exception cref="InvalidOperationException">A build job or a call already in progress applies the set.</exception>
    /// <exception cref="KilnUnavailableException"><see cref="PatchesAvailable"/> is false.</exception>
    /// <exception cref="BuildException">A native read, write or save-region error. When journaling, finished blocks and
    /// any changes that can be read from a partially committed block are recorded before the error is thrown.</exception>
    [TickThreadOnly, RequiresCapability(PatchesCapability), RequiresCapability("build.read"), RequiresCapability("build.write")]
    public static BuildPatchProgress ApplyPatches(BuildPatchSet set, int maxBlocks, BuildOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(set);
        if (maxBlocks < 1) throw new ArgumentOutOfRangeException(nameof(maxBlocks), "a call applies at least one block");
        Ensure("Build.ApplyPatches");
        if (!PatchesAvailable) throw ServiceCaps.Unavailable(PatchesCapability, "block patches cannot be applied on this game build");
        var o = options ?? BuildOptions.Default;
        if ((o.Flags & BuildFlags.DryRun) != 0) throw new ArgumentException("ApplyPatches has no dry run", nameof(options));
        CheckPatchFlags(o);
        o.Transaction?.Validate(o);
        CheckEdge(set);
        set.ClaimCalls();
        ApplyPatchStep(set, maxBlocks, o);
        return set.Progress;
    }

    private static void CheckPatchFlags(BuildOptions options)
    {
        if ((options.Flags & BuildFlags.Transient) != 0 && (options.Flags & (BuildFlags.Unloaded | BuildFlags.GameSave)) != 0)
            throw new ArgumentException("a transient patch requires loaded writes and cannot use GameSave", nameof(options));
    }

    private static void CheckEdge(BuildPatchSet set)
    {
        var edge = G.BlockEdge;
        if (set.BlockEdge != edge)
            throw new ArgumentException($"the set's blocks have an edge of {set.BlockEdge} cells, this world's grid has {edge}", nameof(set));
    }

    // What one native call of a set's blocks did (ApplyPatches, a patch job's slice).
    internal readonly record struct PatchStep(int Done, long Changed, bool Waiting, bool Verified, BuildRefusal Refusal, uint Zone)
    {
        public bool Refused => Refusal != BuildRefusal.None;
    }

    // The next blocks of the set (at most maxBlocks) in one write_blocks call: the edit's events, its history entry (one patch
    // per changed block, whole; into o's transaction when it has one) and the set's progress.
    internal static PatchStep ApplyPatchStep(BuildPatchSet set, int maxBlocks, BuildOptions o)
    {
        set.EnterStep();
        try
        {
            var step = ApplyPatchStepCore(set, maxBlocks, o);
            if (step.Done == 0) set.Note(step.Waiting, step.Refusal, step.Zone);
            return step;
        }
        finally { set.LeaveStep(); }
    }

    private static unsafe PatchStep ApplyPatchStepCore(BuildPatchSet set, int maxBlocks, BuildOptions o)
    {
        var t = Require("Build.ApplyPatches");
        var table = BuildPatchNative.Blocks(t);
        if (table == null) throw ServiceCaps.Unavailable(PatchesCapability, "kiln.build is older than the block-patch writer (0.2.0-dev.32.18)");
        CheckEdge(set);
        int edge = set.BlockEdge, per = set.CellsPerBlock;
        // One call's buffers are .NET arrays (at most Array.MaxLength elements); the blocks beyond go in the next call.
        var count = set.NextChunk(Math.Min(maxBlocks, Array.MaxLength / Math.Max(per, 3)), out var first);
        if (count == 0) return new(0, 0, false, true, BuildRefusal.None, 0);
        o.Transaction?.Validate(o);
        // The first block's tiles, asked for without posting events: a caller that polls each step while they stream in
        // posts nothing until they are there.
        if ((o.Flags & BuildFlags.Unloaded) == 0)
        {
            var at = set.OriginAt(first);
            int* ro = stackalloc int[3] { at.X, at.Y, at.Z };
            uint* rd = stackalloc uint[3] { (uint)edge, (uint)edge, (uint)edge };
            var ready = t->Ready(ro, rd);
            if (ready == BuildNative.Unavailable) return new(0, 0, true, true, BuildRefusal.None, 0);
            Check(ready, "check patch tiles");
        }
        var n = count * per;
        var origins = new int[3 * count];
        var cells = ArrayPool<Voxel>.Shared.Rent(n);
        var modes = ArrayPool<byte>.Shared.Rent(n);
        var expected = set.HasExpected(first, count) ? ArrayPool<Voxel>.Shared.Rent(n) : null;
        var before = ArrayPool<Voxel>.Shared.Rent(n);
        var after = ArrayPool<Voxel>.Shared.Rent(n);
        try
        {
            var bounds = set.Fill(first, count, origins, cells, modes, expected);
            if (!Editing(BuildEditKind.Write, bounds, o)) return new(0, 0, false, true, BuildRefusal.Canceled, 0);
            var entry = o.Journal ? Journal.Begin(BuildEditKind.Write, o, composeChangesOnly: true) : null;
            var originBytes = System.Text.Encoding.UTF8.GetBytes(Caller);
            BuildPatchNative.BlockWrite w = default;
            w.Size = (uint)sizeof(BuildPatchNative.BlockWrite);
            w.Flags = (uint)o.Flags;
            w.Edge = (uint)edge;
            w.Count = (uint)count;
            w.Actor = o.Actor.Value;
            BuildPatchNative.BlockResult r = default;
            r.Size = (uint)sizeof(BuildPatchNative.BlockResult);
            r.At = uint.MaxValue;  // an ABI failure before the native writer fills the result identifies no block
            int rc;
            fixed (int* po = origins)
            fixed (Voxel* pc = cells)
            fixed (byte* pm = modes)
            fixed (Voxel* pe = expected)
            fixed (Voxel* pb = before)
            fixed (Voxel* pa = after)
            fixed (byte* ob = originBytes)
            {
                w.Origins = po; w.Cells = (ushort*)pc; w.Modes = pm; w.Expected = (ushort*)pe; w.Before = (ushort*)pb; w.After = (ushort*)pa;
                w.OriginMod = new NativeStr { Ptr = ob, Len = (nuint)originBytes.Length };
                rc = table->WriteBlocks(Services.CallerOwner, &w, &r);
            }
            if (rc == BuildNative.Revoked && (r.Flags & (BuildNative.RZone | BuildNative.RBase)) != 0)
            {
                // checked on every block before any commit: nothing of the call was written
                var refusal = (r.Flags & BuildNative.RZone) != 0 ? BuildRefusal.Zone : BuildRefusal.Base;
                set.Note(false, refusal, r.Zone);
                Finish(BuildEditKind.Write, bounds, o, new BuildResult(0, 0, false, false, bounds, 0, refusal, r.Zone), entry);
                return new(0, 0, false, true, refusal, r.Zone);
            }
            if (rc != BuildNative.Ok && rc != BuildNative.Internal) Check(rc, "apply patches");
            var done = (int)Math.Min(r.Done, (uint)count);
            for (var i = 0; i < done; i++)
            {
                var was = before.AsSpan(i * per, per);
                var now = after.AsSpan(i * per, per);
                if (was.SequenceEqual(now)) continue;
                RecentCuts.Note(BlockBox(origins, i, edge), now, default, was);
                entry?.AddCells(BlockBox(origins, i, edge), was.ToArray(), now.ToArray());
            }
            // the block the writer faulted at may hold cells it opened
            if (rc == BuildNative.Internal && r.At < (uint)count) RecentCuts.Note(BlockBox(origins, (int)r.At, edge));
            var kept = (r.Flags & BuildNative.RKept) != 0;
            if (rc == BuildNative.Internal)
            {
                // The writer faulted at block r.At (UINT32_MAX: before anything was written). The blocks before it are done;
                // what it changed of the faulted block is recorded too, so undo (or a job's rollback) restores it.
                set.Advance(first, done, (long)r.CellsChanged, (long)r.CellsKept, false, false);
                if (entry is not null && r.At < (uint)count)
                {
                    var box = BlockBox(origins, (int)r.At, edge);
                    var was = before.AsSpan((int)r.At * per, per).ToArray();
                    try
                    {
                        if (TryRead(box, out var observed) && !observed.AsSpan().SequenceEqual(was)) entry.AddCells(box, was, observed);
                    }
                    catch (BuildException) { /* the tiles may have gone: the done blocks are still recorded */ }
                }
                if (done > 0 || entry?.HasContent == true)
                    Finish(BuildEditKind.Write, bounds, o,
                        new BuildResult((long)r.CellsChanged, (int)r.BlocksWritten, false, kept, bounds, r.Milliseconds), entry);
                if (r.At >= (uint)count) Check(rc, "apply patches");
                throw new BuildException($"kiln.build apply patches: the voxel writer faulted at block {BlockBox(origins, (int)r.At, edge).Min}; voxel writes are off (see kiln.log)", rc);
            }
            var verified = (r.Flags & BuildNative.RVerified) != 0;
            var waiting = (r.Flags & BuildNative.RNotLoaded) != 0;
            set.Advance(first, done, (long)r.CellsChanged, (long)r.CellsKept, verified, waiting);
            if (done > 0)
                Finish(BuildEditKind.Write, bounds, o, new BuildResult((long)r.CellsChanged, (int)r.BlocksWritten, verified, kept, bounds, r.Milliseconds), entry);
            return new(done, (long)r.CellsChanged, waiting, verified, BuildRefusal.None, 0);
        }
        finally
        {
            ArrayPool<Voxel>.Shared.Return(cells);
            ArrayPool<byte>.Shared.Return(modes);
            if (expected is not null) ArrayPool<Voxel>.Shared.Return(expected);
            ArrayPool<Voxel>.Shared.Return(before);
            ArrayPool<Voxel>.Shared.Return(after);
        }
    }

    private static CellBox BlockBox(int[] origins, int i, int edge) => new(origins[3 * i], origins[3 * i + 1], origins[3 * i + 2], edge, edge, edge);
}
