// SPDX-License-Identifier: MIT
// Build.KeptChunks (since 0.2.0-dev.33.2): the managed face of kiln.build's kept_chunks, the list behind
// BuildStatus.KeptChunks. Usage: docs/kiln/services/build.md ("The kept chunks").
using System.Collections.ObjectModel;
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>One 16 m chunk of the terrain Kiln keeps in its save regions (<see cref="Build.KeptChunks"/>): the chunk's place,
/// and whether the game's own bases save it. Since 0.2.0-dev.33.2.</summary>
/// <remarks>Kiln stores the chunk's coordinates and nothing else about it: not which mod or player edited it, and no
/// "temporary" mark (a <see cref="BuildFlags.Transient"/> edit keeps no chunk at all). A mod that needs those keeps its own
/// record, as Kiln Shaper does.</remarks>
/// <param name="X">The chunk's x coordinate: its cells start at <c>X * <see cref="Cells"/></c>.</param>
/// <param name="Y">The chunk's y coordinate.</param>
/// <param name="Z">The chunk's z coordinate.</param>
/// <param name="SavedByBase">Whether the game's own region list saves the chunk whole, as of the last world save since the world
/// loaded: true, a base's zone covers it, so Kiln adds no box (no extra Flame Altar) for it; false, only one of Kiln's boxes
/// saves it; null, no save has read that list yet (or it could not be read). A later save can say otherwise: a base that
/// moved, shrank or went.</param>
public readonly record struct KeptChunk(int X, int Y, int Z, bool? SavedByBase)
{
    /// <summary>The cells along a chunk's edge: 32, that is 16 m at the 0.5 m cell size (<see cref="VoxelGrid.CellSize"/>).</summary>
    public const int Cells = 32;

    /// <summary>The chunk's cells: low corner <c>(X, Y, Z) * <see cref="Cells"/></c>, <see cref="Cells"/> on each side.</summary>
    public CellBox Bounds => new(X * Cells, Y * Cells, Z * Cells, Cells, Cells, Cells);
}

internal static unsafe class BuildKeptNative
{
    // KilnBuildKeptChunk (16 bytes): the chunk's coordinates and KILN_BUILD_KEPT_* flags
    [StructLayout(LayoutKind.Sequential)]
    public struct Row
    {
        public int X, Y, Z;
        public uint Flags;
    }

    // KILN_BUILD_KEPT_*
    public const uint BaseKnown = 1u << 0, InBase = 1u << 1;

    // since 0.2.0-dev.33.2: kept_chunks at offset 240 (the table is 248 bytes with it)
    [StructLayout(LayoutKind.Sequential)]
    public struct TableKept
    {
        public BuildPatchNative.TableBlocks Blocks;
        public delegate* unmanaged[Cdecl]<Row*, nuint, nuint*, int> KeptChunks;
    }

    /// <summary>The table with kept_chunks when this kiln.build has it, else null.</summary>
    public static TableKept* Kept(BuildNative.Table* t) =>
        t != null && t->Header.Size >= (uint)sizeof(TableKept) && sizeof(Row) == 16 && ((TableKept*)t)->KeptChunks != null
            ? (TableKept*)t : null;

    public static KeptChunk ToChunk(in Row r) =>
        new(r.X, r.Y, r.Z, (r.Flags & BaseKnown) == 0 ? null : (r.Flags & InBase) != 0);
}

public static partial class Build
{
    /// <summary>A snapshot of the 16 m chunks Kiln keeps in its save regions: the chunks its own edits touched (unless
    /// <see cref="BuildFlags.Transient"/>) and the boxes added with <see cref="Keep"/>, minus what <see cref="Release"/>
    /// forgot. Their number is <see cref="BuildStatus.KeptChunks"/>. Each chunk carries its place and whether the game's bases
    /// save it (<see cref="KeptChunk.SavedByBase"/>), so a mod can see where its edits are saved and how many extra Flame
    /// Altars Kiln's boxes add, instead of estimating. Since 0.2.0-dev.33.2.</summary>
    /// <remarks>
    /// <para>Read only, and a copy: the list is built from the store under its lock, in ascending (x, y, z) order, and does not
    /// change when the store does, and changing it (it is read-only) touches nothing. Nothing is kept or released, and no
    /// chunk is added by asking. Tick thread. The store belongs to the world that is running: another world has its own list,
    /// and a first call after a start reads the world's file.</para>
    /// <para>The store holds coordinates only. There is no owner and no "temporary" mark per chunk (see <see cref="KeptChunk"/>).
    /// Kiln's boxes group neighbouring chunks, so the number of boxes is not the number of chunks.</para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">Not on the tick thread.</exception>
    /// <exception cref="BuildException">The save regions are not hooked on this build, or no server world runs
    /// (<see cref="BuildStatus.Persist"/> says the first).</exception>
    /// <exception cref="KilnUnavailableException">kiln.build is not here, or is older than 0.2.0-dev.33.2.</exception>
    [TickThreadOnly]
    [RequiresCapability("kiln.build")]
    public static unsafe IReadOnlyList<KeptChunk> KeptChunks()
    {
        var t = Require("Build.KeptChunks");
        var table = BuildKeptNative.Kept(t);
        if (table == null)
            throw ServiceCaps.Unavailable(Caps.Service, "kiln.build is older than 0.2.0-dev.33.2: it has no list of the kept chunks");
        // ask how many there are, then copy; the store may have grown in between (a tick-thread write cannot, but be exact): ask again
        nuint n = 0;
        BuildNative.CheckKept(table->KeptChunks(null, 0, &n));
        for (var attempt = 0; ; attempt++)
        {
            var rows = new BuildKeptNative.Row[checked((int)n) + 16];
            nuint total = 0;
            int rc;
            fixed (BuildKeptNative.Row* p = rows) rc = table->KeptChunks(p, (nuint)rows.Length, &total);
            if (rc == BuildNative.BufferTooSmall && attempt < 3)
            {
                n = total;
                continue;
            }
            BuildNative.CheckKept(rc);
            var list = new KeptChunk[checked((int)total)];
            for (var i = 0; i < list.Length; i++) list[i] = BuildKeptNative.ToChunk(rows[i]);
            return new ReadOnlyCollection<KeptChunk>(list);
        }
    }
}
