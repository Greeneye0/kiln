// SPDX-License-Identifier: MIT
using System.Reflection;
using System.Runtime.InteropServices;
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace TerrainTests;

// Since 0.2.0-dev.33.2: Build.KeptChunks, the snapshot of the 16 m chunks Kiln keeps in its save regions, over the fake
// kiln.build table's kept_chunks (FakeBuildTable.KeptRows). The store itself (its order, its world, its flags) is tested
// natively in native/services/build/tests/regions_test.cpp; here is what the managed call makes of the rows.
[Collection(nameof(BuildGuardTests))]
public sealed class BuildKeptChunksTests : IDisposable
{
    private const uint Known = 1, InBase = 2;  // KILN_BUILD_KEPT_BASE_KNOWN, KILN_BUILD_KEPT_IN_BASE

    public void Dispose() => FakeBuildTable.KeptRows(false);

    private static KilnHarness Start(bool kept = true)
    {
        FakeBuildTable.Use();
        FakeBuildTable.KeptRows(kept);
        var kiln = new KilnHarness();
        kiln.Step(2);
        return kiln;
    }

    private static void Seed(params (int X, int Y, int Z, uint Flags)[] chunks)
    {
        FakeBuildTable.KeptStore.Clear();
        FakeBuildTable.KeptStore.AddRange(chunks);
    }

    [Fact]
    public void The_list_matches_the_stores_contents_for_a_few_seeded_chunks()
    {
        using var kiln = Start();
        Seed((-1, 3, 5, 0), (0, 0, 0, Known | InBase), (2, 0, 0, Known), (9, 9, 9, Known | InBase));
        var list = kiln.Run(() => Build.KeptChunks());
        Assert.Equal(4, list.Count);
        Assert.Equal([(-1, 3, 5), (0, 0, 0), (2, 0, 0), (9, 9, 9)], list.Select(c => (c.X, c.Y, c.Z)));
        // what the game's region list said at the last save: unknown, a base saves it, only Kiln's boxes save it
        Assert.Equal([(bool?)null, true, false, true], list.Select(c => c.SavedByBase));
        // a chunk's cells: 32 a side from 32 * its coordinates (16 m)
        Assert.Equal(new CellBox(-32, 96, 160, 32, 32, 32), list[0].Bounds);
        Assert.Equal(new CellBox(64, 0, 0, 32, 32, 32), list[2].Bounds);
        Assert.Equal(32, KeptChunk.Cells);
    }

    [Fact]
    public void It_is_empty_when_nothing_is_kept()
    {
        using var kiln = Start();
        Seed();
        var list = kiln.Run(() => Build.KeptChunks());
        Assert.Empty(list);
    }

    [Fact]
    public void It_is_a_copy_changing_it_does_not_touch_the_store_and_the_store_does_not_change_it()
    {
        using var kiln = Start();
        Seed((0, 0, 0, Known), (1, 0, 0, Known | InBase));
        var first = kiln.Run(() => Build.KeptChunks());
        var second = kiln.Run(() => Build.KeptChunks());
        Assert.NotSame(first, second);
        Assert.Equal(first, second);
        // read-only: the copy cannot be written through its interface, and a cast to a list or an array fails or changes only itself
        var asList = Assert.IsAssignableFrom<IList<KeptChunk>>(first);
        Assert.Throws<NotSupportedException>(() => asList.Add(new KeptChunk(5, 5, 5, null)));
        Assert.Throws<NotSupportedException>(() => asList[0] = new KeptChunk(7, 7, 7, null));
        Assert.Throws<NotSupportedException>(() => asList.Clear());
        Assert.Equal(2, FakeBuildTable.KeptStore.Count);
        Assert.Equal((0, 0, 0), (FakeBuildTable.KeptStore[0].X, FakeBuildTable.KeptStore[0].Y, FakeBuildTable.KeptStore[0].Z));
        // a chunk kept after the snapshot is not in it, and is in the next one; a released one stays in the old snapshot
        FakeBuildTable.KeptStore.Add((4, 4, 4, 0));
        FakeBuildTable.KeptStore.RemoveAt(0);
        Assert.Equal(2, first.Count);
        Assert.Equal((0, 0, 0), (first[0].X, first[0].Y, first[0].Z));
        var third = kiln.Run(() => Build.KeptChunks());
        Assert.Equal([(1, 0, 0), (4, 4, 4)], third.Select(c => (c.X, c.Y, c.Z)));
    }

    [Fact]
    public void More_chunks_than_one_buffer_holds_are_all_listed()
    {
        using var kiln = Start();
        var seeded = Enumerable.Range(0, 1000).Select(i => (i % 10, i / 100, i / 10 % 10, i % 3 == 0 ? Known | InBase : 0u)).ToArray();
        Seed(seeded);
        var list = kiln.Run(() => Build.KeptChunks());
        Assert.Equal(1000, list.Count);
        Assert.Equal(seeded.Select(c => (c.Item1, c.Item2, c.Item3)), list.Select(c => (c.X, c.Y, c.Z)));
        // flags without BASE_KNOWN say nothing about bases, whatever IN_BASE holds
        Assert.Equal(seeded.Select(c => c.Item4 == 0 ? (bool?)null : true), list.Select(c => c.SavedByBase));
    }

    [Fact]
    public void A_store_that_grew_between_the_count_and_the_copy_is_asked_again()
    {
        using var kiln = Start();
        Seed((0, 0, 0, Known));
        // the count call (1) sees one; before the copy (2) a hundred more arrive: 101 do not fit the buffer made for one
        FakeBuildTable.KeptOnCall = call =>
        {
            if (call == 2) FakeBuildTable.KeptStore.AddRange(Enumerable.Range(1, 100).Select(i => (i, 0, 0, 0u)));
        };
        var list = kiln.Run(() => Build.KeptChunks());
        Assert.Equal(101, list.Count);
        Assert.True(FakeBuildTable.KeptCalls >= 3);
    }

    [Fact]
    public void A_native_refusal_is_a_BuildException_and_a_wrong_thread_is_refused_first()
    {
        using var kiln = Start();
        Seed((0, 0, 0, Known));
        FakeBuildTable.KeptCode = 3;  // KILN_ERR_UNAVAILABLE: no save regions hooked, or no server world
        var e = kiln.Run(() => Assert.Throws<BuildException>(() => Build.KeptChunks()));
        Assert.Equal(3, e.Code);
        Assert.Contains("kept_chunks", e.Message);
        FakeBuildTable.KeptCode = 0;
        // not on the tick thread: the thread check comes before the table is asked
        FakeBuildTable.KeptCalls = 0;
        Assert.Throws<InvalidOperationException>(() => Build.KeptChunks());
        Assert.Equal(0, FakeBuildTable.KeptCalls);
    }

    [Fact]
    public void An_older_table_without_the_member_names_the_service()
    {
        using var kiln = Start(kept: false);  // the table of 0.2.0-dev.32.18: 136 bytes advertised, no kept_chunks
        var e = kiln.Run(() => Assert.Throws<KilnUnavailableException>(() => Build.KeptChunks()));
        Assert.Equal("kiln.build", e.Capability);
        Assert.Contains("0.2.0-dev.33.2", e.Reason);
        FakeBuildTable.PatchRows(true);  // 240 bytes: the patch rows, but not kept_chunks
        var e2 = kiln.Run(() => Assert.Throws<KilnUnavailableException>(() => Build.KeptChunks()));
        Assert.Equal("kiln.build", e2.Capability);
    }

    [Fact]
    public void It_is_a_tick_thread_member_of_kiln_build_and_the_rows_match_the_native_header()
    {
        var m = typeof(Build).GetMethod(nameof(Build.KeptChunks))!;
        Assert.NotNull(m.GetCustomAttributes(typeof(TickThreadOnlyAttribute), false).SingleOrDefault());
        var cap = (RequiresCapabilityAttribute)m.GetCustomAttributes(typeof(RequiresCapabilityAttribute), false).Single();
        Assert.Equal("kiln.build", cap.Name);
        var native = typeof(Build).Assembly.GetType("Kiln.BuildKeptNative", throwOnError: true)!;
        var row = native.GetNestedType("Row", BindingFlags.Public | BindingFlags.NonPublic)!;
        Assert.Equal(16, Marshal.SizeOf(row));
        Assert.Equal((nint)12, Marshal.OffsetOf(row, "Flags"));
        var table = native.GetNestedType("TableKept", BindingFlags.Public | BindingFlags.NonPublic)!;
        Assert.Equal((nint)240, Marshal.OffsetOf(table, "KeptChunks"));
        Assert.Equal(248, Marshal.SizeOf(table));
    }
}
