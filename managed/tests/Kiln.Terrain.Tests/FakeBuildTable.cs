// SPDX-License-Identifier: MIT
// A fake kiln.build native table (native/core/abi/services/kiln_build.h) for this test process, so Kiln.Build's own
// managed code runs offline: Build.Read, Build.Write and Build.WriteIfUnchanged with their real BuildEditingEvent and
// BuildEditEvent. The test kit has no fake of kiln.build; this one models only ready, read and write_cells on flat ground
// (stone below y 100, air above) and is published under the kit's backend the first time a test asks for it.
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln;

namespace TerrainTests;

internal static unsafe class FakeBuildTable
{
    public const int GroundY = 100;

    private const int Ok = 0, Unavailable = 3;
    private const uint RChanged = 1u << 0, RVerified = 1u << 1;

    [StructLayout(LayoutKind.Sequential)]
    private struct Table
    {
        public uint Size, Version;
        public delegate* unmanaged[Cdecl]<void*, int> GetStatus;
        public delegate* unmanaged[Cdecl]<void*, int> GetGrid;
        public delegate* unmanaged[Cdecl]<int*, uint*, int> Ready;
        public delegate* unmanaged[Cdecl]<int*, uint*, ushort*, nuint, int> Read;
        public delegate* unmanaged[Cdecl]<WriteArgs*, ResultArgs*, int> WriteCells;
        // shape_box and shape (a box dig only), prop_place, prop_remove, props_in_box, prop_info, bases, item_material, item_template, keep,
        // release: never reached by these tests
        public fixed ulong Rest[25]; // allocate the optional rows through kept_chunks (248 bytes), normally advertise the original 136-byte prefix
    }

    // KilnBuildWrite (72 bytes)
    [StructLayout(LayoutKind.Sequential)]
    private struct WriteArgs
    {
        public uint Size, Flags;
        public fixed int Origin[3];
        public fixed uint Dims[3];
        public ushort* Cells;
        public byte* Mask;
        public uint Actor, Reserved;
        public byte* OriginMod;
        public nuint OriginModLength;
    }

    // KilnBuildResult (56 bytes)
    [StructLayout(LayoutKind.Sequential)]
    private struct ResultArgs
    {
        public uint Size, Flags;
        public ulong CellsChanged;
        public uint BlocksWritten, Zone;
        public fixed int BoxOrigin[3];
        public fixed uint BoxDims[3];
        public double Milliseconds;
    }

    private static readonly object Lock = new();
    private static readonly Dictionary<(int, int, int), ushort> Cells = new();
    private static bool _loaded = true;
    private static int _commits;
    private static Table* _table;

    /// <summary>Publishes the table for this process (once). Kiln.Build keeps the first table pointer it was given, so
    /// this must run before anything in the process asked for kiln.build: these tests are the only ones that do.</summary>
    public static void Use()
    {
        lock (Lock)
        {
            // the templates' own scales as game data has them (kiln.gamedata is not in the test kit): TemplateScales, else 1
            Build.TemplateScale = static g => { lock (Lock) return TemplateScales.TryGetValue(g, out var s) ? s : 1f; };
            // no prop holds items unless a test says so (FakeJournalItems.ContainerTemplates)
            JournalItems.IO = new FakeJournalItems();
            if (_table != null) return;
            Assert(sizeof(WriteArgs) == 72 && sizeof(ResultArgs) == 56, "the mirrors of KilnBuildWrite and KilnBuildResult");
            var t = (Table*)NativeMemory.AllocZeroed((nuint)sizeof(Table));
            t->Size = 136;
            t->Version = 1;
            t->GetStatus = &Unavailable1;
            t->GetGrid = &GridFn;
            *((nint*)((byte*)t + 64)) = (nint)(delegate* unmanaged[Cdecl]<byte*, uint*, int>)&PlaceFn;
            *((nint*)((byte*)t + 72)) = (nint)(delegate* unmanaged[Cdecl]<uint, int>)&RemoveFn;
            *((nint*)((byte*)t + 88)) = (nint)(delegate* unmanaged[Cdecl]<uint, byte*, int>)&InfoFn;
            // props_in_box (since 0.2.0-dev.32.18, BuildKeepFilledTests: a paste's ClearProps lists the props in its box)
            *((nint*)((byte*)t + 80)) = (nint)(delegate* unmanaged[Cdecl]<Vec, Vec, uint, byte*, nuint, nuint*, int>)&PropsInBoxFn;
            t->Ready = &ReadyFn;
            t->Read = &ReadFn;
            t->WriteCells = &WriteFn;
            *((nint*)((byte*)t + 48)) = (nint)(delegate* unmanaged[Cdecl]<byte*, int*, uint*, int>)&ShapeBoxFn;
            *((nint*)((byte*)t + 56)) = (nint)(delegate* unmanaged[Cdecl]<byte*, ResultArgs*, int>)&ShapeFn;
            *((nint*)((byte*)t + 96)) = (nint)(delegate* unmanaged[Cdecl]<BuildNative.Base*, nuint, nuint*, int>)&BasesFn;
            *((nint*)((byte*)t + 128)) = (nint)(delegate* unmanaged[Cdecl]<int*, uint*, ulong*, int>)&ReleaseFn;
            var kit = typeof(Kiln.TestKit.KilnHarness).Assembly.GetType("Kiln.TestKit.KitBackend", throwOnError: true)!;
            var backend = kit.GetProperty("Instance", BindingFlags.Public | BindingFlags.Static)!.GetValue(null)!;
            kit.GetMethod("RegisterTable", BindingFlags.Public | BindingFlags.Instance)!.Invoke(backend, ["kiln.build", (nint)t]);
            _table = t;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Vec { public double X, Y, Z; }
    public static uint BlockRequestSize, BlockFlags, FindFlags;
    /// <summary>KilnBuildWrite.flags of the last write_cells call.</summary>
    public static uint LastWriteFlags;
    /// <summary>Cells the last write_cells call addressed (every cell without a mask, else the mask's true cells).</summary>
    public static long LastWriteAddressed;
    /// <summary>prop_info answers "not found" while set (a prop not queryable right after it was placed).</summary>
    public static bool HidePropInfo;
    internal static IReadOnlyList<PlayerBase> WaterBases = [];
    internal static bool BaseReadsAvailable = true;
    internal static int? BasesResultOverride;
    internal static int BasesCalls;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int BasesFn(BuildNative.Base* data, nuint capacity, nuint* count)
    {
        BasesCalls++;
        if (BasesResultOverride is { } code) return code;
        if (!BaseReadsAvailable) return Unavailable;
        *count = (nuint)WaterBases.Count;
        for (var i = 0; i < Math.Min((int)capacity, WaterBases.Count); i++)
        {
            var b = WaterBases[i];
            data[i].Altar = b.Altar.Value; data[i].Center = new(b.Center);
            data[i].Half = new(b.Half.X, b.Half.Y, b.Half.Z);
        }
        return data == null || capacity >= *count ? Ok : BuildNative.BufferTooSmall;
    }
    public static bool FailAfterFirstCell, FailWrites;
    public static bool LoseReadback, DenyDryProp, UnverifiedWrite;
    public static int FailPlaceAfter = -1;
    /// <summary>From this many RespectZones writes on, kiln.build's zone check cannot answer (-1: never).</summary>
    public static int ZoneAfterWrites = -1;
    public static double TerrainScale, TerrainExpiry, SphereRadius, SphereMargin, SphereMinimum;
    public static byte SelectionFirst;
    public static uint BreakRefusalCode;
    public static bool BreakWriterVerified = true;
    public static void BlockRows(bool enabled)
    {
        BreakRefusalCode = 0; BreakWriterVerified = true;
        Use(); _table->Size = enabled ? 184u : 136u;
        *((nint*)((byte*)_table + 160)) = (nint)(delegate* unmanaged[Cdecl]<Vec, byte*, int>)&BlockAtFn;
        *((nint*)((byte*)_table + 168)) = (nint)(delegate* unmanaged[Cdecl]<Vec, Vec, uint, byte*, int>)&FindWallFn;
        *((nint*)((byte*)_table + 176)) = (nint)(delegate* unmanaged[Cdecl]<byte*, byte*, int>)&BreakBoxFn;
    }
    /// <summary>Advertises the table through zone_query (since 0.2.0-dev.32.17, 232 bytes) or back the original prefix.</summary>
    public static void ZoneRows(bool enabled)
    {
        ZoneAnswer = 0; ZoneCode = Ok; ZoneCalls = 0;
        Use(); _table->Size = enabled ? 232u : 136u;
        *((nint*)((byte*)_table + 224)) = (nint)(delegate* unmanaged[Cdecl]<byte*, int>)&ZoneQueryFn;
    }
    /// <summary>Advertises the table through write_blocks (since 0.2.0-dev.32.18, 240 bytes; the block and zone rows with it)
    /// or back the original prefix. The patch knobs go back to their defaults.</summary>
    public static void PatchRows(bool enabled)
    {
        BlockRows(enabled); ZoneRows(enabled);
        lock (Lock)
        {
            PatchNotLoadedAt = -1; PatchRefusal = 0; PatchRefusalZone = 0; PatchFaultAt = -1;
            PatchCalls = 0; PatchBlocks = 0; LastPatchOwner = 0; LastPatchFlags = 0; LastPatchCount = 0;
        }
        _table->Size = enabled ? 240u : 136u;
        *((nint*)((byte*)_table + 232)) = (nint)(delegate* unmanaged[Cdecl]<ulong, byte*, byte*, int>)&WriteBlocksFn;
    }
    public static void ClearPatchSlot() => *((nint*)((byte*)_table + 232)) = 0;

    /// <summary>Advertises the table through kept_chunks (since 0.2.0-dev.33.2, 248 bytes; the patch rows with it) or back the
    /// original prefix. The fake's store of kept chunks is emptied and its knobs go back to their defaults.</summary>
    public static void KeptRows(bool enabled)
    {
        PatchRows(enabled);
        lock (Lock)
        {
            KeptStore.Clear(); KeptCode = Ok; KeptCalls = 0; KeptOnCall = null;
        }
        _table->Size = enabled ? 248u : 136u;
        *((nint*)((byte*)_table + 240)) = enabled ? (nint)(delegate* unmanaged[Cdecl]<byte*, nuint, nuint*, int>)&KeptChunksFn : 0;
    }
    /// <summary>The fake's kept-chunk store: each chunk's coordinates and KILN_BUILD_KEPT_* flags, in the order the fake lists them.</summary>
    public static readonly List<(int X, int Y, int Z, uint Flags)> KeptStore = [];
    /// <summary>kept_chunks answers this code instead of the list (0 ok), and counts its calls; <see cref="KeptOnCall"/> runs
    /// under the fake's lock at the start of a call (its number from 1), so a test can change the store between two of them.</summary>
    public static int KeptCode, KeptCalls;
    public static Action<int>? KeptOnCall;

    // kept_chunks (kiln_build.h): *count = how many; up to capacity written; BUFFER_TOO_SMALL when `out` could not hold them
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int KeptChunksFn(byte* output, nuint capacity, nuint* count)
    {
        const int InvalidArgument = 1, BufferTooSmall = 5;
        lock (Lock)
        {
            KeptCalls++;
            KeptOnCall?.Invoke(KeptCalls);
            if (count == null || (output == null && capacity != 0)) return InvalidArgument;
            if (KeptCode != Ok) { *count = 0; return KeptCode; }
            *count = (nuint)KeptStore.Count;
            for (var i = 0; i < KeptStore.Count && (nuint)i < capacity && output != null; i++)
            {
                var (x, y, z, flags) = KeptStore[i];
                *(int*)(output + i * 16) = x; *(int*)(output + i * 16 + 4) = y; *(int*)(output + i * 16 + 8) = z;
                *(uint*)(output + i * 16 + 12) = flags;
            }
            return output != null && capacity < (nuint)KeptStore.Count ? BufferTooSmall : Ok;
        }
    }

    /// <summary>write_blocks: the block (index in the call) whose tiles are not loaded, -1 none (also not loaded while
    /// <see cref="Loaded"/> is false).</summary>
    public static int PatchNotLoadedAt = -1;
    /// <summary>write_blocks refuses the call at its first changed block with these KILN_BUILD_R_* bits (ZONE 1&lt;&lt;2, BASE
    /// 1&lt;&lt;3) and this zone or altar; 0: no refusal.</summary>
    public static uint PatchRefusal, PatchRefusalZone;
    /// <summary>write_blocks: the writer faults at the n-th changed block of a call (0 = the first), after setting that
    /// block's first changed cell; -1 none.</summary>
    public static int PatchFaultAt = -1;
    /// <summary>write_blocks calls, the blocks they were given, and the last call's owner, flags and block count.</summary>
    public static int PatchCalls;
    public static long PatchBlocks;
    public static ulong LastPatchOwner;
    public static uint LastPatchFlags, LastPatchCount;

    // write_blocks (kiln_build.h "Prepared block writes"): per block in order, read, set (EXPECT cells only while the world
    // holds the expected value), commit when a cell changed, read back; zone/base refusals before any commit. Bases and
    // zones themselves are not modelled: PatchRefusal stands in for them.
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int WriteBlocksFn(ulong owner, byte* w, byte* r)
    {
        const int InvalidArgument = 1, Revoked = 6, Internal = 7;
        const uint RChangedBit = 1u << 0, RVerifiedBit = 1u << 1, RNotLoaded = 1u << 4, RKept = 1u << 6;
        const uint FDryRun = 1u << 4, FTransient = 1u << 5, FGameSave = 1u << 6, FUnloaded = 1u << 3;
        lock (Lock)
        {
            if (*(uint*)w < 88 || *(uint*)r < 48) return InvalidArgument;
            new Span<byte>(r + 4, 44).Clear();
            *(uint*)(r + 36) = uint.MaxValue;  // at
            uint flags = *(uint*)(w + 4), edge = *(uint*)(w + 8), count = *(uint*)(w + 12);
            var origins = *(int**)(w + 16);
            var cells = *(ushort**)(w + 24);
            var modes = *(byte**)(w + 32);
            var expected = *(ushort**)(w + 40);
            var before = *(ushort**)(w + 48);
            var after = *(ushort**)(w + 56);
            PatchCalls++; PatchBlocks += count; LastPatchOwner = owner; LastPatchFlags = flags; LastPatchCount = count;
            if (edge != Block || *(uint*)(w + 68) != 0 || (flags & FDryRun) != 0 || (flags & FTransient) != 0 && (flags & (FUnloaded | FGameSave)) != 0)
                return InvalidArgument;
            if (count == 0) { *(uint*)(r + 36) = 0; return Ok; }
            if (origins == null || cells == null) return InvalidArgument;
            const int per = Block * Block * Block;
            var seen = new HashSet<(int, int, int)>();
            for (var i = 0; i < count; i++)
            {
                int ox = origins[3 * i], oy = origins[3 * i + 1], oz = origins[3 * i + 2];
                if (ox % Block != 0 || oy % Block != 0 || oz % Block != 0 || !seen.Add((ox, oy, oz))) return InvalidArgument;
            }
            var expects = modes == null && expected != null;
            if (modes != null)
                for (var k = 0L; k < (long)count * per; k++)
                {
                    if (modes[k] > 2) return InvalidArgument;
                    expects |= modes[k] == 2;
                }
            if (expects && expected == null) return InvalidArgument;
            var unloaded = (flags & FUnloaded) != 0;
            var old = new ushort[count * per];
            var cur = new ushort[count * per];
            var changed = new int[count];
            var kept = new int[count];
            var ready = (int)count;
            for (var i = 0; i < count; i++)
            {
                var compare = expects && (modes == null || new ReadOnlySpan<byte>(modes + i * per, per).Contains((byte)2));
                if ((!unloaded || compare) && (!_loaded || i == PatchNotLoadedAt))
                {
                    ready = i; *(uint*)(r + 4) |= RNotLoaded; break;
                }
                int ox = origins[3 * i], oy = origins[3 * i + 1], oz = origins[3 * i + 2];
                for (var k = 0; k < per; k++)
                {
                    var at = i * per + k;
                    old[at] = cur[at] = At(ox + k % Block, oy + k / Block % Block, oz + k / (Block * Block));
                    if (before != null) before[at] = old[at];
                    var mode = modes != null ? modes[at] : expected != null ? (byte)2 : (byte)1;
                    if (mode == 0) continue;
                    if (mode == 2 && old[at] != expected[at]) { if (old[at] != cells[at]) kept[i]++; continue; }
                    if (old[at] == cells[at]) continue;
                    cur[at] = cells[at];
                    changed[i]++;
                }
            }
            var dirty = Enumerable.Range(0, ready).Where(i => changed[i] > 0).ToList();
            if (PatchRefusal != 0 && dirty.Count > 0)
            {
                *(uint*)(r + 4) = PatchRefusal; *(uint*)(r + 32) = PatchRefusalZone; *(uint*)(r + 36) = (uint)dirty[0];
                return Revoked;
            }
            var faulted = -1;
            uint written = 0;
            for (var j = 0; j < dirty.Count; j++)
            {
                var i = dirty[j];
                int ox = origins[3 * i], oy = origins[3 * i + 1], oz = origins[3 * i + 2];
                for (var k = 0; k < per; k++)
                {
                    var at = i * per + k;
                    if (cur[at] == old[at]) continue;
                    Set((ox + k % Block, oy + k / Block % Block, oz + k / (Block * Block)), cur[at]);
                    if (j == PatchFaultAt) break;  // the fault: this block's first changed cell went in, the rest did not
                }
                if (j == PatchFaultAt) { faulted = i; break; }
                written++;
                _blockCommits++;
            }
            var done = faulted >= 0 ? faulted : ready;
            if (written > 0) { *(uint*)(r + 4) |= RChangedBit; if ((flags & (FTransient | FGameSave)) == 0) *(uint*)(r + 4) |= RKept; _commits++; }
            for (var i = 0; i < done; i++)
                for (var k = 0; k < per; k++)
                {
                    var at = i * per + k;
                    if (after != null) after[at] = At(origins[3 * i] + k % Block, origins[3 * i + 1] + k / Block % Block, origins[3 * i + 2] + k / (Block * Block));
                }
            *(uint*)(r + 4) |= RVerifiedBit;
            *(uint*)(r + 8) = (uint)done;
            *(uint*)(r + 12) = written;
            ulong c = 0, kk = 0;
            for (var i = 0; i < done; i++) { c += (ulong)changed[i]; kk += (ulong)kept[i]; }
            *(ulong*)(r + 16) = c; *(ulong*)(r + 24) = kk;
            *(uint*)(r + 36) = faulted >= 0 ? (uint)faulted : (uint)done;
            return faulted >= 0 ? Internal : Ok;
        }
    }

    /// <summary>What zone_query answers (KILN_BUILD_ZONE_* bits) and returns.</summary>
    public static uint ZoneAnswer;
    public static int ZoneCode;
    /// <summary>zone_query's last request: size, then no-build min/max and bounds min/max (x, y, z each).</summary>
    public static uint ZoneSize;
    public static double[] ZoneBoxes = new double[12];
    public static int ZoneCalls;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ZoneQueryFn(byte* q)
    {
        ZoneCalls++;
        ZoneSize = *(uint*)q;
        for (var i = 0; i < 12; i++) ZoneBoxes[i] = *(double*)(q + 8 + 8 * i);
        *(uint*)(q + 4) = ZoneCode == Ok ? ZoneAnswer : 0;
        return ZoneCode;
    }
    private static int BlockInfoFn(byte* p)
    {
        new Span<byte>(p + 4, 60).Clear();
        *(uint*)(p + 8) = 2; *(uint*)(p + 12) = 143; *(int*)(p + 24) = 2;
        *(int*)(p + 28) = 500; *(int*)(p + 32) = 7; *(double*)(p + 40) = .25;
        return 0;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int BlockAtFn(Vec _, byte* p) => BlockInfoFn(p);
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FindWallFn(Vec _, Vec __, uint flags, byte* p) { FindFlags = flags; return BlockInfoFn(p); }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int BreakBoxFn(byte* q, byte* r)
    {
        BlockRequestSize = *(uint*)q; BlockFlags = *(uint*)(q + 4);
        TerrainScale = *(double*)(q + 120); TerrainExpiry = *(double*)(q + 128);
        SphereRadius = *(double*)(q + 160); SphereMargin = *(double*)(q + 168); SphereMinimum = *(double*)(q + 176);
        var selection = *(byte**)(q + 88); SelectionFirst = selection == null ? (byte)0 : selection[0];
        new Span<byte>(r + 4, 132).Clear(); *(uint*)(r + 8) = 3;
        *(ulong*)(r + 16) = 1; *(ulong*)(r + 24) = 1; *(ulong*)(r + 32) = 1;
        *(uint*)(r + 4) = BreakRefusalCode;
        *(uint*)(r + 80) = 56; *(uint*)(r + 84) = BreakWriterVerified ? 67u : 65u; *(uint*)(r + 96) = 1;
        return BreakRefusalCode == 0 ? 0 : 7;
    }

    // ---- cuts ----
    /// <summary>The step each cell was last opened at (solid or a building block before, air after), by a write through this
    /// table or by <see cref="Pickaxe"/>: what a test's water world needs to take nothing right after a cut.</summary>
    public static readonly Dictionary<(int, int, int), ulong> CutAt = [];
    /// <summary>The step a cut is noted with; a test that steps a harness gives its step.</summary>
    public static Func<ulong> Now = static () => 0;
    /// <summary>write_cells refuses with these KILN_BUILD_R_* bits (ZONE 1&lt;&lt;2, BASE 1&lt;&lt;3) and this zone or altar; 0: no
    /// refusal. Cleared by <see cref="Reset"/>.</summary>
    public static uint CellRefusal, CellRefusalZone;

    private static bool Solid(ushort raw) => !new Voxel(raw).IsAir || new Voxel(raw).IsBuilding;

    private static void Set((int, int, int) at, ushort raw)
    {
        if (Solid(At(at.Item1, at.Item2, at.Item3)) && !Solid(raw)) CutAt[at] = Now();
        Cells[at] = raw;
    }

    /// <summary>A player's pickaxe: the cells of a box turn to air without kiln.build.</summary>
    public static void Pickaxe(CellBox box)
    {
        lock (Lock)
            for (var z = 0; z < box.SizeZ; z++)
            for (var y = 0; y < box.SizeY; y++)
            for (var x = 0; x < box.SizeX; x++)
                Set((box.X + x, box.Y + y, box.Z + z), 0);
    }

    /// <summary>Flat ground again, tiles loaded, no commits counted.</summary>
    public static void Reset()
    {
        lock (Lock)
        {
            Cells.Clear(); Props.Clear(); TemplateScales.Clear(); WaterBases = []; BaseReadsAvailable = true; BasesResultOverride = null; BasesCalls = 0;
            FailAfterFirstCell = FailWrites = HidePropInfo = LoseReadback = DenyDryProp = UnverifiedWrite = false;
            ZoneAfterWrites = -1; FailRemoveAfter = -1; ReleaseCalls = 0;
            FailPlaceAfter = -1;
            PatchNotLoadedAt = -1; PatchRefusal = 0; PatchRefusalZone = 0; PatchFaultAt = -1;
            _loaded = true;
            _commits = 0;
            _blockCommits = 0; _writeBoxes.Clear();
            CutAt.Clear(); CellRefusal = CellRefusalZone = 0; Now = static () => 0;
        }
    }

    /// <summary>Whether the tiles are there; false: ready and read answer "unavailable".</summary>
    public static bool Loaded
    {
        get { lock (Lock) return _loaded; }
        set { lock (Lock) _loaded = value; }
    }

    /// <summary>Calls of write_cells that changed a cell.</summary>
    public static int Commits { get { lock (Lock) return _commits; } }

    /// <summary>The commit block edge the fake grid reports (KilnBuildGrid.block), as the native writer's.</summary>
    public const int Block = 8;

    /// <summary>Blocks committed: per write_cells call, the <see cref="Block"/>-aligned blocks holding a changed cell, as
    /// the native writer commits only those (native/services/build/voxel.cpp). A block written by two calls counts twice.</summary>
    public static long BlockCommits { get { lock (Lock) return _blockCommits; } }

    /// <summary>The box of each write_cells call since <see cref="Reset"/>, in call order.</summary>
    public static CellBox[] WriteBoxes { get { lock (Lock) return _writeBoxes.ToArray(); } }

    /// <summary>Forgets the counted block commits and write boxes (the world stays).</summary>
    public static void ResetCounts() { lock (Lock) { _blockCommits = 0; _writeBoxes.Clear(); _commits = 0; } }

    private static long _blockCommits;
    private static readonly List<CellBox> _writeBoxes = new();
    private static int Down(int v) => (int)Math.Floor(v / (double)Block);

    public static Voxel Get(CellPos at) { lock (Lock) return new Voxel(At(at.X, at.Y, at.Z)); }

    private static ushort At(int x, int y, int z) => Cells.TryGetValue((x, y, z), out var v) ? v : y < GroundY ? Voxel.Of(1).Raw : (ushort)0;

    private static void Assert(bool ok, string what)
    {
        if (!ok) throw new InvalidOperationException($"FakeBuildTable: {what} do not match kiln_build.h");
    }

    private static readonly Dictionary<uint, byte[]> Props = new();
    private static uint _nextProp = 100000;
    public static void MoveProp(EntityId id) { fixed (byte* p = Props[id.Value]) *(double*)(p + 24) += 1; }
    /// <summary>Gives a prop a uniform non-unit scale (KilnBuildPropInfo.scale at +64), as World.SetTransformScale would.</summary>
    public static void ScaleProp(EntityId id, float s) { fixed (byte* p = Props[id.Value]) *(float*)(p + 64) = *(float*)(p + 68) = *(float*)(p + 72) = s; }
    /// <summary>Gives a prop a non-uniform scale (KilnBuildPropInfo.scale at +64).</summary>
    public static void ScaleProp(EntityId id, float x, float y, float z) { fixed (byte* p = Props[id.Value]) { *(float*)(p + 64) = x; *(float*)(p + 68) = y; *(float*)(p + 72) = z; } }
    /// <summary>The last prop prop_place made, and the KilnBuildProp.size and .scale it was asked with.</summary>
    public static EntityId LastPlaced => new(_nextProp);
    public static uint LastPlaceSize;
    public static float LastPlaceScale;
    /// <summary>Templates with a scale of their own (a ScaleComponent's uniformScale), the scale a prop placed without
    /// one gets. Cleared by <see cref="Reset"/>.</summary>
    public static readonly Dictionary<Guid, float> TemplateScales = new();
    /// <summary>A placed prop's scale (KilnBuildPropInfo.scale), as prop_info reports it.</summary>
    public static System.Numerics.Vector3 ScaleOf(EntityId id)
    {
        fixed (byte* p = Props[id.Value]) return new(*(float*)(p + 64), *(float*)(p + 68), *(float*)(p + 72));
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int GridFn(void* data)
    {
        var p = (byte*)data;
        new Span<byte>(p + 4, 84).Clear();
        *(uint*)(p + 4) = 6; *(double*)(p + 8) = .5;
        *(int*)(p + 52) = 20480; *(int*)(p + 56) = 8192; *(int*)(p + 60) = 20480;
        *(uint*)(p + 64) = 256;
        *(uint*)(p + 80) = Block; // KilnBuildGrid.block: the writer's commit block, as the native grid reports it
        return Ok;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int PlaceFn(byte* p, uint* id)
    {
        *id = 0;
        if ((*(uint*)(p + 4) & BuildNative.FDryRun) != 0) return DenyDryProp ? BuildNative.Revoked : Ok;
        if (FailPlaceAfter == 0) return BuildNative.Revoked;
        if (FailPlaceAfter > 0) FailPlaceAfter--;
        *id = ++_nextProp;
        var bytes = new byte[216];
        fixed (byte* q = bytes)
        {
            *(uint*)q = 216; *(uint*)(q + 4) = *id;
            new ReadOnlySpan<byte>(p + 8, 16).CopyTo(new Span<byte>(q + 8, 16));
            new ReadOnlySpan<byte>(p + 40, 40).CopyTo(new Span<byte>(q + 24, 40));
            // since 0.2.0-dev.32.17: KilnBuildProp.scale at +104 (size 112), the absolute uniform scale; 0 or a v1 request
            // (size 104) = the template's own (its ScaleComponent's, TemplateScales; 1 without one)
            LastPlaceSize = *(uint*)p;
            LastPlaceScale = LastPlaceSize >= 108 ? *(float*)(p + 104) : 0;
            var own = TemplateScales.TryGetValue(new Guid(new ReadOnlySpan<byte>(p + 8, 16)), out var t) ? t : 1f;
            var s = LastPlaceScale == 0 ? own : LastPlaceScale;
            *(float*)(q + 64) = *(float*)(q + 68) = *(float*)(q + 72) = s;
            *(uint*)(q + 76) = *(uint*)(p + 80) == uint.MaxValue ? 0 : *(uint*)(p + 80);
        }
        Props[*id] = bytes;
        return Ok;
    }
    /// <summary>prop_remove removes the prop and then answers "internal" this many removals from now (-1: never), as a
    /// removal whose answer is lost.</summary>
    public static int FailRemoveAfter = -1;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int RemoveFn(uint id)
    {
        if (!Props.Remove(id)) return 2;
        if (FailRemoveAfter < 0 || FailRemoveAfter-- > 0) return Ok;
        FailRemoveAfter = -1;
        return 7;
    }

    /// <summary>Calls of release.</summary>
    public static int ReleaseCalls;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ReleaseFn(int* origin, uint* dims, ulong* released)
    {
        ReleaseCalls++;
        *released = 3;
        return Ok;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int InfoFn(uint id, byte* p)
    {
        if (HidePropInfo || !Props.TryGetValue(id, out var bytes)) return 2;
        bytes.CopyTo(new Span<byte>(p, 216));
        return Ok;
    }

    // props_in_box: the props whose position lies in [lo, hi]; with the Placed filter (1) only those with an item
    // (UsedItem), whose KilnBuildPropInfo.flags (+84) say Placed, as kiln.build's do. Not sorted by distance. A count above
    // the capacity makes Build.Props ask again with room for all.
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int PropsInBoxFn(Vec lo, Vec hi, uint filter, byte* buffer, nuint capacity, nuint* count)
    {
        nuint n = 0;
        foreach (var bytes in Props.Values)
            fixed (byte* q = bytes)
            {
                double x = *(double*)(q + 24), y = *(double*)(q + 32), z = *(double*)(q + 40);
                if (x < lo.X || x > hi.X || y < lo.Y || y > hi.Y || z < lo.Z || z > hi.Z) continue;
                var item = *(uint*)(q + 76);
                if ((filter & 1) != 0 && item == 0) continue;
                if (n < capacity)
                {
                    var at = buffer + (long)n * 216;
                    bytes.CopyTo(new Span<byte>(at, 216));
                    *(uint*)(at + 84) = item != 0 ? 1u : 0u;
                }
                n++;
            }
        *count = n;
        return Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Unavailable1(void* _) => Unavailable;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ReadyFn(int* origin, uint* dims)
    {
        lock (Lock) return _loaded ? Ok : Unavailable;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ReadFn(int* origin, uint* dims, ushort* cells, nuint count)
    {
        lock (Lock)
        {
            if (!_loaded) return Unavailable;
            var box = new CellBox(origin[0], origin[1], origin[2], (int)dims[0], (int)dims[1], (int)dims[2]);
            for (var z = 0; z < box.SizeZ; z++)
            for (var y = 0; y < box.SizeY; y++)
            for (var x = 0; x < box.SizeX; x++)
                cells[box.Index(x, y, z)] = At(box.X + x, box.Y + y, box.Z + z);
            return Ok;
        }
    }

    // shape_box of a box (KilnBuildShape: op +8, center +16, half +40), in half-metre cells
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ShapeBoxFn(byte* s, int* origin, uint* dims)
    {
        for (var a = 0; a < 3; a++)
        {
            double center = *(double*)(s + 16 + 8 * a), half = *(double*)(s + 40 + 8 * a);
            origin[a] = (int)Math.Floor((center - half) / .5);
            dims[a] = (uint)((int)Math.Ceiling((center + half) / .5) - origin[a]);
        }
        return Ok;
    }

    // shape: box dig and box replace (matching shapes.cpp); other operations are not modelled
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ShapeFn(byte* s, ResultArgs* r)
    {
        var sh = (BuildNative.Shape*)s;
        var op = (ShapeOp)sh->Op;
        if (op is not (ShapeOp.Dig or ShapeOp.Replace)) return 1;
        var dry = (sh->Flags & BuildNative.FDryRun) != 0;
        var low = stackalloc int[3];
        var size = stackalloc int[3];
        for (var a = 0; a < 3; a++)
        {
            double center = *(double*)(s + 16 + 8 * a), half = *(double*)(s + 40 + 8 * a);
            low[a] = (int)Math.Floor((center - half) / .5);
            size[a] = (int)Math.Ceiling((center + half) / .5) - low[a];
        }
        lock (Lock)
        {
            ulong changed = 0;
            for (var z = 0; z < size[2]; z++)
            for (var y = 0; y < size[1]; y++)
            for (var x = 0; x < size[0]; x++)
            {
                var at = (low[0] + x, low[1] + y, low[2] + z);
                var cur = At(at.Item1, at.Item2, at.Item3);
                ushort next;
                if (op == ShapeOp.Dig)
                {
                    if (cur == 0) continue;
                    next = 0;
                }
                else
                {
                    var v = new Voxel(cur);
                    if (v.Material != sh->FromMaterial) continue;
                    // matches native/services/build/shapes.cpp:172 (fill == 0 becomes air)
                    next = v.Fill != 0 ? Voxel.Of(sh->Material, v.Fill).Raw : (ushort)0;
                    if (next == cur) continue;
                }
                changed++;
                if (!dry) Set(at, next);
            }
            r->Flags = dry ? (changed == 0 ? RVerified : BuildNative.RDryRun)
                : (changed > 0 ? RChanged | RVerified : RVerified);
            r->CellsChanged = changed;
            return Ok;
        }
    }

    // write_cells: the masked cells of the box (every cell without a mask); flags CHANGED and VERIFIED as the native
    // writer sets them. Dry runs count differences without committing. Bases and zones are not modelled.
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int WriteFn(WriteArgs* w, ResultArgs* r)
    {
        lock (Lock)
        {
            LastWriteFlags = w->Flags;
            LastWriteAddressed = 0;
            for (var k = 0; k < (long)w->Dims[0] * w->Dims[1] * w->Dims[2]; k++)
                if (w->Mask == null || w->Mask[k] != 0) LastWriteAddressed++;
            if (FailWrites) { r->Flags = 0; r->CellsChanged = 0; return 7; }
            if (!_loaded)
            {
                r->Flags = 1u << 4; // KILN_BUILD_R_NOT_LOADED
                return Unavailable;
            }
            var box = new CellBox(w->Origin[0], w->Origin[1], w->Origin[2], (int)w->Dims[0], (int)w->Dims[1], (int)w->Dims[2]);
            var dry = (w->Flags & BuildNative.FDryRun) != 0;
            if (CellRefusal != 0) { r->Flags = CellRefusal; r->CellsChanged = 0; r->Zone = CellRefusalZone; return BuildNative.Revoked; }
            // the native asks before the commit, and only for a write that respects zones (a rollback does not)
            if (!dry && (w->Flags & BuildNative.FRespectZones) != 0 && ZoneAfterWrites >= 0 && ZoneAfterWrites-- == 0)
            { ZoneAfterWrites = 0; r->Flags = BuildNative.RZone; r->CellsChanged = 0; r->Zone = uint.MaxValue; return BuildNative.Revoked; }
            if (!dry) _writeBoxes.Add(box);
            ulong changed = 0;
            var blocks = new HashSet<(int, int, int)>();
            for (var z = 0; z < box.SizeZ; z++)
            for (var y = 0; y < box.SizeY; y++)
            for (var x = 0; x < box.SizeX; x++)
            {
                var i = box.Index(x, y, z);
                if (w->Mask != null && w->Mask[i] == 0) continue;
                var at = (box.X + x, box.Y + y, box.Z + z);
                if (At(at.Item1, at.Item2, at.Item3) == w->Cells[i]) continue;
                changed++;
                if (dry) continue;
                Set(at, w->Cells[i]);
                blocks.Add((Down(at.Item1), Down(at.Item2), Down(at.Item3)));
                if (FailAfterFirstCell)
                { FailAfterFirstCell = false; r->Flags = 0; r->CellsChanged = changed; _blockCommits += blocks.Count; return 7; }
            }
            if (dry) { r->CellsChanged = changed; r->Flags = changed == 0 ? RVerified : BuildNative.RDryRun; return Ok; }
            _blockCommits += blocks.Count;
            if (changed > 0) _commits++;
            if (LoseReadback) _loaded = false;
            r->Flags = changed > 0 ? RChanged | (UnverifiedWrite ? 0 : RVerified) : RVerified;
            r->CellsChanged = changed;
            return Ok;
        }
    }
}
