// SPDX-License-Identifier: MIT
// #307: ReflectedResource one-snapshot list reads (FindIndex / GetAll), ResourceStore.Read single-copy check,
// and synthetic 10,500-entry GameKnowledgeResource (~917 KB) regressions.
using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Kiln;
using Xunit;

namespace Kiln.Api.Tests;

public sealed class ReflectedResourceListTests : KilnTest
{
    private const int KnowledgeEntries = 10_500;
    private const int VanillaKnowledgeBytes = 917_240;
    private const uint TargetKnowledgeId = 0x00ec3c3eu;
    private const int TargetKnowledgeIndex = KnowledgeEntries - 1;
    private static readonly Guid KnowledgeGuid = Guid.Parse("7a1c0de1-1111-4222-8333-444455556666");
    private static readonly Guid SmallKnowledgeGuid = Guid.Parse("7a1c0de2-1111-4222-8333-444455556666");
    private static readonly Guid RichGuid = Guid.Parse("7a1c0de3-1111-4222-8333-444455556666");
    private static readonly Guid EmptyRichGuid = Guid.Parse("7a1c0de4-1111-4222-8333-444455556666");
    private static readonly Guid SmallResourceGuid = Guid.Parse("7a1c0de5-1111-4222-8333-444455556666");

    private static readonly Guid RefA = Guid.Parse("11111111-2222-3333-4444-555555555551");
    private static readonly Guid RefB = Guid.Parse("11111111-2222-3333-4444-555555555552");
    private static readonly Guid RefC = Guid.Parse("11111111-2222-3333-4444-555555555553");

    private readonly FakeListGame _game;

    public ReflectedResourceListTests()
    {
        Overrides.ResetForTests();
        _game = new FakeListGame(Backend);
        _game.Resources[(KnowledgeGuid, FakeListGame.KnowledgeHash, 0)] =
            FakeListGame.BuildKnowledgeResource(KnowledgeEntries, VanillaKnowledgeBytes, TargetKnowledgeIndex, TargetKnowledgeId);
        _game.Resources[(SmallKnowledgeGuid, FakeListGame.KnowledgeHash, 0)] =
            FakeListGame.BuildKnowledgeResource(100, 16_384, 99, TargetKnowledgeId);
        _game.Resources[(RichGuid, FakeListGame.RichHash, 0)] = FakeListGame.BuildRichResource(empty: false);
        _game.Resources[(EmptyRichGuid, FakeListGame.RichHash, 0)] = FakeListGame.BuildRichResource(empty: true);
        _game.Resources[(SmallResourceGuid, FakeListGame.SmallHash, 0)] = FakeListGame.BuildSmallResource(10, 20, 30, 20);
    }

    public override void Dispose()
    {
        try { base.Dispose(); }
        finally
        {
            Overrides.ResetForTests();
            _game.Dispose();
        }
    }

    [Fact]
    public void One_snapshot_FindIndex_and_GetAll_bound_copies_and_allocations_independent_of_list_size()
    {
        var big = ReflectedResources.Get(KnowledgeGuid, "Test::GameKnowledgeResource")!;
        var small = ReflectedResources.Get(SmallKnowledgeGuid, "Test::GameKnowledgeResource")!;
        Assert.Equal(KnowledgeEntries, big.Count("playerKnowledge.values"));
        Assert.Equal(100, small.Count("playerKnowledge.values"));

        // Warm JIT
        Assert.Equal(TargetKnowledgeIndex, big.FindIndex("playerKnowledge.values", "id", (long)TargetKnowledgeId));
        _ = big.GetAll<long>("playerKnowledge.values", "id");
        _ = big.Bytes;

        // Single Read (r.Bytes): 1 copy, ~1x resource size allocated (second copy removed)
        _game.ResetCounters();
        var bytesAllocBefore = GC.GetAllocatedBytesForCurrentThread();
        var snapshot = big.Bytes;
        var bytesAlloc = GC.GetAllocatedBytesForCurrentThread() - bytesAllocBefore;
        Assert.Equal(VanillaKnowledgeBytes, snapshot.Length);
        Assert.Equal(1, _game.CopyCalls);
        Assert.True(_game.ReadCalls <= 2, $"expected <=2 native read calls (probe + copy), got {_game.ReadCalls}");
        Assert.Equal(VanillaKnowledgeBytes, _game.CopiedBytes);
        Assert.True(bytesAlloc < VanillaKnowledgeBytes + 65_536,
            $"ResourceStore.Read should not make a second copy: allocated {bytesAlloc} bytes for {VanillaKnowledgeBytes}-byte resource");

        // FindIndex on 10,500 entries: 1 copy, bounded allocations, exact match
        _game.ResetCounters();
        var findAllocBefore = GC.GetAllocatedBytesForCurrentThread();
        var findSw = Stopwatch.StartNew();
        var idx = big.FindIndex("playerKnowledge.values", "id", (long)TargetKnowledgeId);
        var spIdx = big.FindIndex("skillPoints", "id", (long)TargetKnowledgeId);
        findSw.Stop();
        var findAlloc = GC.GetAllocatedBytesForCurrentThread() - findAllocBefore;
        Assert.Equal(TargetKnowledgeIndex, idx);
        Assert.Equal(0, spIdx);
        Assert.Equal(2, _game.CopyCalls); // 1 per call
        Assert.Equal(2L * VanillaKnowledgeBytes, _game.CopiedBytes);
        Assert.True(findAlloc < 2L * VanillaKnowledgeBytes + 65_536,
            $"FindIndex over 10,500 entries + skillPoints allocated {findAlloc} bytes");

        // FindIndex on single 10,500-entry call vs 100-entry call: copy count is 1 for both (independent of list size)
        _game.ResetCounters();
        var findSingleAllocBefore = GC.GetAllocatedBytesForCurrentThread();
        var findSingleSw = Stopwatch.StartNew();
        Assert.Equal(TargetKnowledgeIndex, big.FindIndex("playerKnowledge.values", "id", TargetKnowledgeId));
        findSingleSw.Stop();
        var findSingleAlloc = GC.GetAllocatedBytesForCurrentThread() - findSingleAllocBefore;
        var bigCopies = _game.CopyCalls;
        var bigCalls = _game.ReadCalls;

        _game.ResetCounters();
        Assert.Equal(99, small.FindIndex("playerKnowledge.values", "id", TargetKnowledgeId));
        var smallCopies = _game.CopyCalls;
        var smallCalls = _game.ReadCalls;

        Assert.Equal(1, bigCopies);
        Assert.Equal(1, smallCopies);
        Assert.True(bigCalls <= 2 && smallCalls <= 2);

        // GetAll on 10,500 entries: 1 copy, bounded allocations (snapshot + output array only)
        _game.ResetCounters();
        var getAllAllocBefore = GC.GetAllocatedBytesForCurrentThread();
        var getAllSw = Stopwatch.StartNew();
        var allIds = big.GetAll<long>("playerKnowledge.values", "id");
        getAllSw.Stop();
        var getAllAlloc = GC.GetAllocatedBytesForCurrentThread() - getAllAllocBefore;
        Assert.Equal(KnowledgeEntries, allIds.Length);
        Assert.Equal(0x1000_0000L, allIds[0]);
        Assert.Equal((long)TargetKnowledgeId, allIds[TargetKnowledgeIndex]);
        Assert.Equal(1, _game.CopyCalls);
        Assert.Equal(VanillaKnowledgeBytes, _game.CopiedBytes);
        Assert.True(getAllAlloc < VanillaKnowledgeBytes + KnowledgeEntries * sizeof(long) + 65_536,
            $"GetAll<long> over 10,500 entries allocated {getAllAlloc} bytes");

        // Also verify skillPoints amounts
        var amounts = big.GetAll<byte>("skillPoints", "amount");
        Assert.Equal(64, amounts.Length);
        Assert.Equal((byte)1, amounts[0]);
        Assert.Equal((byte)3, amounts[1]);

        TestContext.Current.SendDiagnosticMessage(string.Create(CultureInfo.InvariantCulture,
            $"AFTER_METRICS: singleReadAlloc={bytesAlloc}, find10500Calls={bigCalls}, find10500Copies={bigCopies}, find10500Alloc={findSingleAlloc}, find10500Ms={findSingleSw.Elapsed.TotalMilliseconds:F3}, " +
            $"find10500PlusSpAlloc={findAlloc}, find10500PlusSpMs={findSw.Elapsed.TotalMilliseconds:F3}, " +
            $"getAll10500Alloc={getAllAlloc}, getAll10500Ms={getAllSw.Elapsed.TotalMilliseconds:F3}"));
    }

    [Fact]
    public void ResourceStore_Read_handles_small_empty_shrinking_growing_and_disappearing_resources()
    {
        // Small resource (<= 256 bytes): 1 native read call, 1 copy, exact size
        var small = ReflectedResources.Get(SmallResourceGuid, "Test::SmallResource")!;
        _game.ResetCounters();
        var smallBytes = small.Bytes;
        Assert.Equal(16, smallBytes.Length);
        Assert.Equal(1, _game.ReadCalls);
        Assert.Equal(1, _game.CopyCalls);

        // Mutating Bytes never mutates backing resource
        smallBytes[0] = 0xFF;
        Assert.Equal(10, small.Get<int>("nums[0]"));

        // Resource that shrinks between size probe and copy: returned buffer is trimmed to exact length
        var shrinkGuid = Guid.Parse("7a1c0de6-1111-4222-8333-444455556666");
        var initialBig = new byte[1024];
        var shrunk = new byte[300];
        for (var i = 0; i < shrunk.Length; i++) shrunk[i] = (byte)(i & 0xFF);
        _game.Resources[(shrinkGuid, FakeListGame.SmallHash, 0)] = initialBig;
        var phase = 0;
        _game.OnReadHook = (k, cap) =>
        {
            if (k.Item1 == shrinkGuid && cap < (nuint)initialBig.Length && phase++ == 0)
                _game.Resources[k] = shrunk;
        };
        _game.ResetCounters();
        var readShrunk = ResourceStore.Read(new ResourceId(shrinkGuid, FakeListGame.SmallHash, 0));
        _game.OnReadHook = null;
        Assert.NotNull(readShrunk);
        Assert.Equal(shrunk, readShrunk);
        Assert.Equal(2, _game.ReadCalls); // probe saw 1024, copy saw 300 and trimmed

        // Resource that grows once between probe and copy: retries and succeeds
        var growGuid = Guid.Parse("7a1c0de7-1111-4222-8333-444455556666");
        var grown = new byte[2048];
        for (var i = 0; i < grown.Length; i++) grown[i] = (byte)((i * 7) & 0xFF);
        _game.Resources[(growGuid, FakeListGame.SmallHash, 0)] = initialBig;
        phase = 0;
        _game.OnReadHook = (k, cap) =>
        {
            if (k.Item1 == growGuid && cap < (nuint)initialBig.Length && phase++ == 0)
                _game.Resources[k] = grown;
        };
        _game.ResetCounters();
        var readGrown = ResourceStore.Read(new ResourceId(growGuid, FakeListGame.SmallHash, 0));
        _game.OnReadHook = null;
        Assert.NotNull(readGrown);
        Assert.Equal(grown, readGrown);
        Assert.Equal(3, _game.ReadCalls); // probe saw 1024, retry saw 2048, third call copied 2048

        // Resource that disappears between probe and copy: returns null
        var vanishGuid = Guid.Parse("7a1c0de8-1111-4222-8333-444455556666");
        _game.Resources[(vanishGuid, FakeListGame.SmallHash, 0)] = initialBig;
        _game.OnReadHook = (k, cap) =>
        {
            if (k.Item1 == vanishGuid && cap < (nuint)initialBig.Length)
                _game.Resources.Remove(k);
        };
        _game.ResetCounters();
        Assert.Null(ResourceStore.Read(new ResourceId(vanishGuid, FakeListGame.SmallHash, 0)));
        Assert.Equal(2, _game.ReadCalls); // probe saw 1024, copy saw NotFound
        _game.OnReadHook = null;

        // 0-byte resource
        var zeroGuid = Guid.Parse("7a1c0de9-1111-4222-8333-444455556666");
        _game.Resources[(zeroGuid, FakeListGame.SmallHash, 0)] = [];
        var zeroRead = ResourceStore.Read(new ResourceId(zeroGuid, FakeListGame.SmallHash, 0));
        Assert.NotNull(zeroRead);
        Assert.Empty(zeroRead);
    }

    [Fact]
    public void FindIndex_and_GetAll_cover_ordering_duplicates_types_static_arrays_and_dynamic_paths()
    {
        var r = ReflectedResources.Get(RichGuid, "Test::RichResource")!;

        // Ordering & duplicates on struct BlobArray
        Assert.Equal([100u, 200u, 200u, 300u], r.GetAll<uint>("entries", "id"));
        Assert.Equal([100L, 200L, 200L, 300L], r.GetAll<long>("entries", "id.value"));
        Assert.Equal(1, r.FindIndex("entries", "id", 200));          // first match among duplicates
        Assert.Equal(1, r.FindIndex("entries", "id", 200L));
        Assert.Equal(1, r.FindIndex("entries", "id", 200u));
        Assert.Equal(1, r.FindIndex("entries", "id", "200"));
        Assert.Equal(3, r.FindIndex("entries", "id", 300));
        Assert.Equal(-1, r.FindIndex("entries", "id", 999));

        // Signed integers, u64, floats (-0.0f == 0.0f), bool (including raw byte 2), enums (including negative), bitmasks
        Assert.Equal([-5, 0, 12, -5], r.GetAll<int>("entries", "delta"));
        Assert.Equal(0, r.FindIndex("entries", "delta", -5));
        Assert.Equal([1UL, 0x9000_0000_0000_0000UL, 42UL, ulong.MaxValue], r.GetAll<ulong>("entries", "big"));
        Assert.Equal(1, r.FindIndex("entries", "big", 0x9000_0000_0000_0000UL));
        Assert.Equal(3, r.FindIndex("entries", "big", ulong.MaxValue));

        Assert.Equal([-0.0f, 1.5f, 1.5f, 3.25f], r.GetAll<float>("entries", "ratio"));
        Assert.Equal(0, r.FindIndex("entries", "ratio", 0.0f));      // -0.0f matches 0.0f
        Assert.Equal(1, r.FindIndex("entries", "ratio", 1.5));
        Assert.Equal(3, r.FindIndex("entries", "ratio", 3.25f));

        Assert.Equal([0.5, 2.25, 2.25, -4.0], r.GetAll<double>("entries", "precise"));
        Assert.Equal(1, r.FindIndex("entries", "precise", 2.25));

        Assert.Equal([false, true, true, false], r.GetAll<bool>("entries", "active")); // index 2 has raw byte 2
        Assert.Equal(1, r.FindIndex("entries", "active", true));
        Assert.Equal(0, r.FindIndex("entries", "active", false));

        // Enum with negative value (-1 = Invalid, 0 = Common, 2 = Rare, 3 = Epic)
        Assert.Equal([-1L, 0L, 2L, 3L], r.GetAll<long>("entries", "rarity"));
        Assert.Equal(0, r.FindIndex("entries", "rarity", "Invalid"));
        Assert.Equal(0, r.FindIndex("entries", "rarity", "invalid"));
        Assert.Equal(0, r.FindIndex("entries", "rarity", -1));
        Assert.Equal(2, r.FindIndex("entries", "rarity", "Rare"));
        Assert.Equal(3, r.FindIndex("entries", "rarity", 3));

        // Bitmask
        Assert.Equal([0x1u, 0x5u, 0x5u, 0x0u], r.GetAll<uint>("entries", "mask"));
        Assert.Equal(1, r.FindIndex("entries", "mask", 0x5));

        // Strings (ordinal, case-sensitive, empty string, UTF-8)
        Assert.Equal(["", "Alpha", "alpha", "Skål"], r.GetAll<string>("entries", "name"));
        Assert.Equal(0, r.FindIndex("entries", "name", ""));
        Assert.Equal(1, r.FindIndex("entries", "name", "Alpha"));
        Assert.Equal(2, r.FindIndex("entries", "name", "alpha"));
        Assert.Equal(3, r.FindIndex("entries", "name", "Skål"));
        Assert.Equal(-1, r.FindIndex("entries", "name", "ALPHA"));

        // GUIDs (by Guid and string)
        Assert.Equal([RefA, RefB, RefB, RefC], r.GetAll<Guid>("entries", "target"));
        Assert.Equal(1, r.FindIndex("entries", "target", RefB));
        Assert.Equal(3, r.FindIndex("entries", "target", RefC.ToString()));
        Assert.Equal(-1, r.FindIndex("entries", "target", Guid.Empty));

        // Direct-value lists (BlobArray<HashKey32>, BlobArray<BlobString>, StaticArray<int>)
        Assert.Equal([11u, 22u, 22u, 33u], r.GetAll<uint>("directIds"));
        Assert.Equal(1, r.FindIndex("directIds", 22));
        Assert.Equal(-1, r.FindIndex("directIds", 44));

        Assert.Equal(["red", "green", "green"], r.GetAll<string>("directNames"));
        Assert.Equal(1, r.FindIndex("directNames", "green"));
        Assert.Equal(-1, r.FindIndex("directNames", "blue"));

        var small = ReflectedResources.Get(SmallResourceGuid, "Test::SmallResource")!;
        Assert.Equal([10, 20, 30, 20], small.GetAll<int>("nums"));
        Assert.Equal(1, small.FindIndex("nums", 20));
        Assert.Equal(-1, small.FindIndex("nums", 99));

        // Dynamic paths inside list elements: BlobOptional, BlobVariant, nested BlobArray
        // entries[0].extra = unset, entries[1].extra = 50, entries[2].extra = 75, entries[3].extra = 75
        Assert.Equal(2, r.FindIndex("entries", "extra.power", 75));
        Assert.Equal(-1, r.FindIndex("entries", "extra.power", 999));
        Assert.IsType<ResourcePathMiss>(Assert.ThrowsAny<ArgumentException>(() => r.GetAll<int>("entries", "extra.power")));

        // entries[0].part = empty, entries[1].part = PartB(y=9.5), entries[2].part = PartA(x=42), entries[3].part = PartA(x=42)
        Assert.Equal(2, r.FindIndex("entries", "part.x", 42));
        Assert.Equal(1, r.FindIndex("entries", "part.y", 9.5f));
        Assert.Equal(-1, r.FindIndex("entries", "part.missing", 1));
        Assert.IsType<ResourcePathMiss>(Assert.ThrowsAny<ArgumentException>(() => r.GetAll<int>("entries", "part.x")));

        // nested BlobArray inside list elements: entries[0].sub = [], entries[1].sub = [7], entries[2].sub = [8, 9], entries[3].sub = [8]
        Assert.Equal(2, r.FindIndex("entries", "sub[0]", 8));
        Assert.Equal(2, r.FindIndex("entries", "sub[1]", 9));
        Assert.Equal(-1, r.FindIndex("entries", "sub[2]", 9));
        Assert.IsType<ResourcePathMiss>(Assert.ThrowsAny<ArgumentException>(() => r.GetAll<ushort>("entries", "sub[0]")));

        // When all elements have optional/variant set, GetAll succeeds
        Assert.Equal([10, 20], r.GetAll<int>("allSet", "extra.power"));
        Assert.Equal([3, 4], r.GetAll<int>("allSet", "part.x"));
        Assert.Equal(1, r.FindIndex("allSet", "extra.power", 20));
        Assert.Equal(1, r.FindIndex("allSet", "part.x", 4));
    }

    [Fact]
    public void Empty_lists_missing_fields_and_type_errors_are_checked_consistently()
    {
        var empty = ReflectedResources.Get(EmptyRichGuid, "Test::RichResource")!;
        var rich = ReflectedResources.Get(RichGuid, "Test::RichResource")!;

        // Valid empty lists
        Assert.Equal(0, empty.Count("entries"));
        Assert.Equal(-1, empty.FindIndex("entries", "id", 100));
        Assert.Equal(-1, empty.FindIndex("entries", "name", "Alpha"));
        Assert.Equal(-1, empty.FindIndex("directIds", 11));
        Assert.Empty(empty.GetAll<uint>("entries", "id"));
        Assert.Empty(empty.GetAll<string>("entries", "name"));
        Assert.Empty(empty.GetAll<uint>("directIds"));

        // Missing fields & bad paths fail even on empty lists
        Assert.Throws<ArgumentException>(() => empty.FindIndex("", "id", 1));
        Assert.Throws<ArgumentException>(() => empty.FindIndex("entries", "", 1));
        Assert.Throws<ArgumentException>(() => empty.GetAll<int>(""));
        Assert.Throws<ArgumentException>(() => empty.GetAll<int>("entries", ""));
        Assert.Throws<ArgumentException>(() => empty.FindIndex("entries", "nonexistent", 1));
        Assert.Throws<ArgumentException>(() => empty.GetAll<int>("entries", "nonexistent"));
        Assert.Throws<ArgumentException>(() => empty.FindIndex("entries", "extra.nonexistent", 1));
        Assert.Throws<ArgumentException>(() => empty.GetAll<int>("entries", "extra.nonexistent"));
        Assert.Throws<ArgumentException>(() => empty.FindIndex("entries", "sub[0].deeper", 1));
        Assert.Throws<ArgumentException>(() => empty.FindIndex("missingList", 1));
        Assert.Throws<ArgumentException>(() => empty.GetAll<int>("missingList"));

        // Non-list listPath & non-leaf element/field paths fail even on empty lists
        Assert.Throws<ArgumentException>(() => empty.FindIndex("scalar", 1));
        Assert.Throws<ArgumentException>(() => empty.GetAll<int>("scalar"));
        Assert.Throws<ArgumentException>(() => empty.FindIndex("label", "x"));
        Assert.Throws<ArgumentException>(() => empty.GetAll<string>("label"));
        Assert.Throws<ArgumentException>(() => empty.FindIndex("entries", 1));
        Assert.Throws<ArgumentException>(() => empty.GetAll<int>("entries"));
        Assert.Throws<ArgumentException>(() => empty.FindIndex("entries", "extra", 1));
        Assert.Throws<ArgumentException>(() => empty.GetAll<int>("entries", "extra"));
        Assert.Throws<ArgumentException>(() => empty.FindIndex("entries", "part", 1));
        Assert.Throws<ArgumentException>(() => empty.GetAll<int>("entries", "sub"));

        // Type errors in FindIndex fail even on empty lists
        Assert.Throws<ArgumentException>(() => empty.FindIndex("entries", "id", "not-a-number"));
        Assert.Throws<ArgumentException>(() => empty.FindIndex("entries", "id", -1));
        Assert.Throws<ArgumentException>(() => empty.FindIndex("entries", "id", 1L << 40));
        Assert.Throws<ArgumentException>(() => empty.FindIndex("entries", "id", 1.5));
        Assert.Throws<ArgumentException>(() => empty.FindIndex("entries", "rarity", "Mythic"));
        Assert.Throws<ArgumentException>(() => empty.FindIndex("entries", "active", 2));
        Assert.Throws<ArgumentException>(() => empty.FindIndex("entries", "ratio", float.NaN));
        Assert.Throws<ArgumentException>(() => empty.FindIndex("entries", "target", "not-a-guid"));
        Assert.Throws<ArgumentException>(() => empty.FindIndex("entries", "name", 123));
        Assert.Throws<ArgumentException>(() => empty.FindIndex<string?>("entries", "name", null));
        Assert.Throws<ArgumentException>(() => empty.FindIndex("entries", "extra.power", "bad"));

        // Type errors in GetAll<T> fail with InvalidCastException even on empty lists
        Assert.Throws<InvalidCastException>(() => empty.GetAll<string>("entries", "id"));
        Assert.Throws<InvalidCastException>(() => empty.GetAll<Guid>("entries", "id"));
        Assert.Throws<InvalidCastException>(() => empty.GetAll<bool>("entries", "id"));
        Assert.Throws<InvalidCastException>(() => empty.GetAll<int>("entries", "name"));
        Assert.Throws<InvalidCastException>(() => empty.GetAll<Guid>("entries", "name"));
        Assert.Throws<InvalidCastException>(() => empty.GetAll<int>("entries", "ratio"));
        Assert.Throws<InvalidCastException>(() => empty.GetAll<int>("entries", "active"));
        Assert.Throws<InvalidCastException>(() => empty.GetAll<string>("entries", "target"));
        Assert.Throws<InvalidCastException>(() => empty.GetAll<Guid>("entries", "extra.power"));

        // Narrowing overflow in GetAll<T>
        Assert.Throws<OverflowException>(() => rich.GetAll<byte>("entries", "id"));   // 300 > 255
        Assert.Throws<OverflowException>(() => rich.GetAll<uint>("entries", "delta")); // -5 < 0
        Assert.Throws<OverflowException>(() => rich.GetAll<long>("entries", "big"));   // 0x9000... > long.MaxValue

        // Resource gone throws KeyNotFoundException
        var goneGuid = Guid.Parse("7a1c0dea-1111-4222-8333-444455556666");
        _game.Resources[(goneGuid, FakeListGame.SmallHash, 0)] = FakeListGame.BuildSmallResource(1, 2, 3, 4);
        var gone = ReflectedResources.Get(goneGuid, "Test::SmallResource")!;
        _game.Resources.Remove((goneGuid, FakeListGame.SmallHash, 0));
        Assert.Throws<KeyNotFoundException>(() => gone.FindIndex("nums", 1));
        Assert.Throws<KeyNotFoundException>(() => gone.GetAll<int>("nums"));
    }

    [Fact]
    public void Results_are_detached_and_later_updates_appear_in_the_next_read()
    {
        var r = ReflectedResources.Get(RichGuid, "Test::RichResource")!;

        // Mutating GetAll output does not modify the backing resource
        var ids = r.GetAll<uint>("entries", "id");
        ids[0] = 999_999u;
        Assert.Equal(100u, r.Get<uint>("entries[0].id"));
        Assert.Equal(-1, r.FindIndex("entries", "id", 999_999u));

        var names = r.GetAll<string>("entries", "name");
        names[1] = "Mutated";
        Assert.Equal("Alpha", r.Get<string>("entries[1].name"));
        Assert.Equal(1, r.FindIndex("entries", "name", "Alpha"));

        // A later override write is visible on the very next FindIndex / GetAll
        var mod = NewMod("updater");
        As(mod, () =>
        {
            Assert.True(r.Set("entries[0].id", 777u).Ok);
            Assert.Equal(0, r.FindIndex("entries", "id", 777u));
            Assert.Equal([777u, 200u, 200u, 300u], r.GetAll<uint>("entries", "id"));
            Assert.True(r.Restore("entries[0].id"));
        });
        Assert.Equal(-1, r.FindIndex("entries", "id", 777u));
        Assert.Equal(0, r.FindIndex("entries", "id", 100u));

        // A later backing game update (new bytes served by kiln.assets) appears on the next read
        var updated = FakeListGame.BuildSmallResource(10, 20, 30, 20);
        BinaryPrimitives.WriteInt32LittleEndian(updated.AsSpan(8, 4), 555);
        var small = ReflectedResources.Get(SmallResourceGuid, "Test::SmallResource")!;
        Assert.Equal(-1, small.FindIndex("nums", 555));
        _game.Resources[(SmallResourceGuid, FakeListGame.SmallHash, 0)] = updated;
        Assert.Equal(2, small.FindIndex("nums", 555));
        Assert.Equal([10, 20, 555, 20], small.GetAll<int>("nums"));
    }

    [Fact]
    public void Malformed_paths_fail_consistently_including_through_variants_and_empty_lists()
    {
        var rich = ReflectedResources.Get(RichGuid, "Test::RichResource")!;
        var empty = ReflectedResources.Get(EmptyRichGuid, "Test::RichResource")!;

        string[] badFieldPaths =
        [
            "part.x[0",
            "part.x]",
            "part.[0]",
            "part.x[0]foo",
            "part.a[0]b[1]",
            "part.a[[0]",
            "part. ",
            "part. x",
            "part.x ",
            "id[0",
            "id]",
            "[0]",
            "id[0]foo",
            "id. ",
            " id",
            "extra.a.b[bad]",
        ];

        foreach (var bad in badFieldPaths)
        {
            var findRich = Assert.Throws<ArgumentException>(() => rich.FindIndex("entries", bad, 42));
            Assert.Equal(typeof(ArgumentException), findRich.GetType());
            var findEmpty = Assert.Throws<ArgumentException>(() => empty.FindIndex("entries", bad, 42));
            Assert.Equal(typeof(ArgumentException), findEmpty.GetType());
            var getEmpty = Assert.Throws<ArgumentException>(() => empty.GetAll<int>("entries", bad));
            Assert.Equal(typeof(ArgumentException), getEmpty.GetType());
            var indexer = Assert.Throws<ArgumentException>(() => rich[$"entries[0].{bad}"]);
            Assert.Equal(typeof(ArgumentException), indexer.GetType());
            var findBy = Assert.Throws<ArgumentException>(() => ReflectedResources.FindByField("Test::RichResource", $"entries[0].{bad}", 42));
            Assert.Equal(typeof(ArgumentException), findBy.GetType());
        }

        string[] badListPaths = ["entries[0", "entries]", "[0]", "entries[0]foo", "entries ", " entries", "entries . id"];
        foreach (var bad in badListPaths)
        {
            Assert.Equal(typeof(ArgumentException), Assert.Throws<ArgumentException>(() => rich.FindIndex(bad, 1)).GetType());
            Assert.Equal(typeof(ArgumentException), Assert.Throws<ArgumentException>(() => rich.GetAll<int>(bad)).GetType());
        }
    }

    [Fact]
    public void FindIndex_string_matches_UTF8_decoding_for_unpaired_surrogates_invalid_utf8_and_emoji()
    {
        var strGuid = Guid.Parse("7a1c0deb-1111-4222-8333-444455556666");
        _game.Resources[(strGuid, FakeListGame.RichHash, 0)] = FakeListGame.BuildDirectNamesResource(
        [
            [0xEF, 0xBF, 0xBD],                    // literal U+FFFD
            [0xFF],                                // invalid UTF-8 byte -> decodes to U+FFFD
            Encoding.UTF8.GetBytes("🔥"),          // valid supplementary plane surrogate pair
        ]);
        var r = ReflectedResources.Get(strGuid, "Test::RichResource")!;

        Assert.Equal(["\uFFFD", "\uFFFD", "🔥"], r.GetAll<string>("directNames"));
        Assert.Equal(-1, r.FindIndex("directNames", "\uD800"));
        Assert.Equal(-1, r.FindIndex("directNames", "\uDC00"));
        Assert.Equal(-1, r.FindIndex("directNames", "a\uD800b"));
        Assert.Equal(0, r.FindIndex("directNames", "\uFFFD"));
        Assert.Equal(2, r.FindIndex("directNames", "🔥"));
    }

    [Fact]
    public void FindByField_FindIndex_and_GetAll_agree_on_bool_and_float_edge_values_single_snapshot_and_oversized_reads()
    {
        // Query consistency: raw bool byte 2 == true and -0.0f == 0.0f across FindByField, FindIndex, GetAll, and this[]
        Assert.Contains(ReflectedResources.FindByField("Test::RichResource", "entries[2].active", true), x => x.Guid == RichGuid);
        Assert.Contains(ReflectedResources.FindByField("Test::RichResource", "entries[0].ratio", 0.0f), x => x.Guid == RichGuid);

        // One-snapshot guarantee even when the backing resource changes immediately after the snapshot copy
        var r = ReflectedResources.Get(RichGuid, "Test::RichResource")!;
        var mutated = FakeListGame.BuildRichResource(empty: true);
        var saved = _game.Resources[(RichGuid, FakeListGame.RichHash, 0)];
        try
        {
            _game.ResetCounters();
            _game.OnReadHook = (k, cap) =>
            {
                if (k.Item1 == RichGuid && cap >= (nuint)saved.Length)
                    _game.Resources[k] = mutated;
            };
            var allIds = r.GetAll<uint>("entries", "id");
            Assert.Equal([100u, 200u, 200u, 300u], allIds);
            Assert.Equal(1, _game.CopyCalls);

            // Restore and verify single snapshot for FindIndex across dynamic variant path and Describe
            _game.Resources[(RichGuid, FakeListGame.RichHash, 0)] = saved;
            _game.ResetCounters();
            Assert.Equal(2, r.FindIndex("entries", "part.x", 42));
            Assert.Equal(1, _game.CopyCalls);

            _game.Resources[(RichGuid, FakeListGame.RichHash, 0)] = saved;
            _game.ResetCounters();
            var desc = r.Describe();
            Assert.Contains("entries = [4 elements]", desc);
            Assert.Equal(1, _game.CopyCalls);
        }
        finally
        {
            _game.OnReadHook = null;
            _game.Resources[(RichGuid, FakeListGame.RichHash, 0)] = saved;
        }

        // Detached byte[] output from GetAll<byte> never mutates the backing resource
        var big = ReflectedResources.Get(KnowledgeGuid, "Test::GameKnowledgeResource")!;
        var amounts = big.GetAll<byte>("skillPoints", "amount");
        amounts[0] = 250;
        Assert.Equal((byte)1, big.Get<byte>("skillPoints[0].amount"));

        // ResourceStore.Read rejects oversized native length (> int.MaxValue) with InvalidOperationException, not OverflowException
        var badGuid = Guid.Parse("7a1c0dec-1111-4222-8333-444455556666");
        _game.Resources[(badGuid, FakeListGame.SmallHash, 0)] = FakeListGame.BuildSmallResource(1, 2, 3, 4);
        _game.OverrideReadResult = (k, _) => k.Item1 == badGuid ? (0, (nuint)int.MaxValue + 16) : null;
        try
        {
            Assert.Throws<InvalidOperationException>(() => ResourceStore.Read(new ResourceId(badGuid, FakeListGame.SmallHash, 0)));
        }
        finally
        {
            _game.OverrideReadResult = null;
        }
    }

    private sealed class FakeListGame : IDisposable
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate uint CountFn();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate nint AtFn(uint index);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate nint ByHashFn(uint hash);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate nint NameFn(NativeStr name);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int InfoFn(nint type, nint output);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int FieldFn(nint type, uint index, nint output);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int EnumFn(nint type, uint index, nint name, nint value);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int ReadFn(nint key, nint buffer, nuint capacity, nint outLength);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int ListFn(uint type, nint keys, nuint capacity, nint outCount);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int PutFn(ulong owner, nint key, nint data, nuint length, uint flags);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int RemoveFn(ulong owner, nint key);

        private sealed record Meta(string Name, GameTypeKind Kind, int Size, nint Inner, (string Name, nint Type, int Offset)[] Fields,
                                   (string, long)[] Values, uint Hash);
        private readonly Dictionary<nint, Meta> _types = new();
        private readonly List<nint> _allocations = [];
        private readonly List<Delegate> _callbacks = [];
        private readonly Dictionary<string, nint> _byName = new();
        private readonly List<FakeServiceRegistration> _services = [];

        public readonly Dictionary<(Guid, uint, uint), byte[]> Resources = new();
        public readonly List<(ulong Owner, (Guid, uint, uint) Key, byte[] Bytes)> OverridesList = [];
        public Action<(Guid, uint, uint), nuint>? OnReadHook;
        public Func<(Guid, uint, uint), nuint, (int Rc, nuint OutLen)?>? OverrideReadResult;
        public int ReadCalls, CopyCalls;
        public long CopiedBytes;

        public static readonly uint KnowledgeHash = Fnv("Test::GameKnowledgeResource");
        public static readonly uint RichHash = Fnv("Test::RichResource");
        public static readonly uint SmallHash = Fnv("Test::SmallResource");

        public void ResetCounters()
        {
            ReadCalls = 0;
            CopyCalls = 0;
            CopiedBytes = 0;
        }

        public static uint Fnv(string s)
        {
            var h = 0x811c9dc5u;
            foreach (var b in Encoding.UTF8.GetBytes(s)) h = (h ^ b) * 0x01000193u;
            return h;
        }

        private nint Alloc(int size)
        {
            var p = Marshal.AllocHGlobal(Math.Max(1, size));
            _allocations.Add(p);
            Marshal.Copy(new byte[Math.Max(1, size)], 0, p, Math.Max(1, size));
            return p;
        }

        private nint Add(string name, GameTypeKind kind, int size, nint inner = 0, (string, nint, int)[]? fields = null, (string, long)[]? values = null)
        {
            var handle = Alloc(1);
            _types[handle] = new Meta(name, kind, size, inner, fields ?? [], values ?? [], Fnv(name));
            _byName[name] = handle;
            return handle;
        }

        private static int Off<T>(string name) => (int)Marshal.OffsetOf<T>(name);

        private void Bind<T>(nint table, string member, Delegate callback)
        {
            _callbacks.Add(callback);
            Marshal.WriteIntPtr(table, Off<T>(member), Marshal.GetFunctionPointerForDelegate(callback));
        }

        private void NameAt(nint record, int offset, string text)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            var p = Alloc(bytes.Length);
            Marshal.Copy(bytes, 0, p, bytes.Length);
            Marshal.WriteIntPtr(record, offset, p);
            Marshal.WriteIntPtr(record, offset + IntPtr.Size, bytes.Length);
        }

        public FakeListGame(FakeBackend backend)
        {
            var u8 = Add("u8", GameTypeKind.U8, 1);
            var u16 = Add("u16", GameTypeKind.U16, 2);
            var i32 = Add("i32", GameTypeKind.S32, 4);
            var u32 = Add("u32", GameTypeKind.U32, 4);
            var u64 = Add("u64", GameTypeKind.U64, 8);
            var f32 = Add("f32", GameTypeKind.F32, 4);
            var f64 = Add("f64", GameTypeKind.F64, 8);
            var boolean = Add("bool", GameTypeKind.Bool, 1);
            var guid = Add("Guid", GameTypeKind.Guid, 16);
            var mask32 = Add("Test::Mask32", GameTypeKind.Bitmask32, 4, values: [("A", 0), ("B", 1), ("C", 2)]);
            var rarity = Add("Test::SignedRarity", GameTypeKind.Enum, 1, values: [("Invalid", -1), ("Common", 0), ("Rare", 2), ("Epic", 3)]);
            var hashKey = Add("Test::HashKey32", GameTypeKind.Struct, 4, fields: [("value", u32, 0)]);
            var text = Add("BlobString", GameTypeKind.BlobString, 8);

            // Synthetic GameKnowledgeResource
            var playerObj = Add("Test::PlayerKnowledgeObjectResource", GameTypeKind.Struct, 24, fields:
            [
                ("id", hashKey, 0),
                ("experienceGainId", u32, 16),
                ("unlockedSkillPoints", u8, 20),
            ]);
            var playerArr = Add("BlobArray<Test::PlayerKnowledgeObjectResource>", GameTypeKind.BlobArray, 8, inner: playerObj);
            var playerMap = Add("Test::PlayerKnowledgeMap", GameTypeKind.Struct, 24, fields: [("values", playerArr, 16)]);
            var skillPoint = Add("Test::SkillPointEntry", GameTypeKind.Struct, 8, fields: [("id", hashKey, 0), ("amount", u8, 4)]);
            var skillPointsArr = Add("BlobArray<Test::SkillPointEntry>", GameTypeKind.BlobArray, 8, inner: skillPoint);
            Add("Test::GameKnowledgeResource", GameTypeKind.Struct, 72, fields:
            [
                ("playerKnowledge", playerMap, 0x18),
                ("skillPoints", skillPointsArr, 0x38),
            ]);

            // Small resource with StaticArray<i32>[4]
            var fixedInts = Add("i32[4]", GameTypeKind.StaticArray, 16, inner: i32);
            Add("Test::SmallResource", GameTypeKind.Struct, 16, fields: [("nums", fixedInts, 0)]);

            // Rich resource covering all types, optionals, variants, nested lists
            var inner = Add("Test::RichInner", GameTypeKind.Struct, 4, fields: [("power", i32, 0)]);
            var partBase = Add("Test::RichPart", GameTypeKind.Struct, 4);
            Add("Test::RichPartA", GameTypeKind.Struct, 4, inner: partBase, fields: [("x", i32, 0)]);
            Add("Test::RichPartB", GameTypeKind.Struct, 4, inner: partBase, fields: [("y", f32, 0)]);
            var optInner = Add("BlobOptional<Test::RichInner>", GameTypeKind.BlobOptional, 4, inner: inner);
            var varPart = Add("BlobVariant<Test::RichPart>", GameTypeKind.BlobVariant, 12, inner: partBase);
            var subArr = Add("BlobArray<u16>", GameTypeKind.BlobArray, 8, inner: u16);

            // RichEntry: size 96
            // 0: id (4), 4: delta (4), 8: big (8), 16: ratio (4), 20: mask (4), 24: precise (8),
            // 32: active (1), 33: rarity (1), 36: target (16), 52: name (8), 60: extra (4), 64: part (12), 76: sub (8)
            var entry = Add("Test::RichEntry", GameTypeKind.Struct, 96, fields:
            [
                ("id", hashKey, 0),
                ("delta", i32, 4),
                ("big", u64, 8),
                ("ratio", f32, 16),
                ("mask", mask32, 20),
                ("precise", f64, 24),
                ("active", boolean, 32),
                ("rarity", rarity, 33),
                ("target", guid, 36),
                ("name", text, 52),
                ("extra", optInner, 60),
                ("part", varPart, 64),
                ("sub", subArr, 76),
            ]);
            var entriesArr = Add("BlobArray<Test::RichEntry>", GameTypeKind.BlobArray, 8, inner: entry);
            var directIdsArr = Add("BlobArray<Test::HashKey32>", GameTypeKind.BlobArray, 8, inner: hashKey);
            var directNamesArr = Add("BlobArray<BlobString>", GameTypeKind.BlobArray, 8, inner: text);
            Add("Test::RichResource", GameTypeKind.Struct, 48, fields:
            [
                ("scalar", i32, 0),
                ("label", text, 8),
                ("entries", entriesArr, 16),
                ("directIds", directIdsArr, 24),
                ("directNames", directNamesArr, 32),
                ("allSet", entriesArr, 40),
            ]);

            var types = Alloc(Marshal.SizeOf<TypesNative.Table>());
            Marshal.WriteInt32(types, Marshal.SizeOf<TypesNative.Table>());
            Bind<TypesNative.Table>(types, "TypeCount", new CountFn(() => (uint)_types.Count));
            Bind<TypesNative.Table>(types, "TypeAt", new AtFn(i => _types.Keys.ElementAt((int)i)));
            Bind<TypesNative.Table>(types, "TypeByHash", new ByHashFn(h => _types.FirstOrDefault(t => t.Value.Hash == h).Key));
            Bind<TypesNative.Table>(types, "TypeByName", new NameFn(n => _byName.GetValueOrDefault(n.ToString())));
            Bind<TypesNative.Table>(types, "TypeInfo", new InfoFn(Info));
            Bind<TypesNative.Table>(types, "TypeField", new FieldFn(Field));
            Bind<TypesNative.Table>(types, "TypeEnum", new EnumFn(EnumValue));
            Bind<TypesNative.Table>(types, "ComponentTypeCount", new CountFn(() => 0));
            _services.Add(new(backend.Tables, "kiln.types", types));

            var assets = Alloc(Marshal.SizeOf<ResourceStore.Table>() + 64);
            Marshal.WriteInt32(assets, Marshal.SizeOf<ResourceStore.Table>() + 64);
            Bind<ResourceStore.Table>(assets, "ResourceRead", new ReadFn(Read));
            Bind<ResourceStore.Table>(assets, "ResourceList", new ListFn(List));
            Bind<ResourceStore.Table>(assets, "ResourcePut", new PutFn(Put));
            Bind<ResourceStore.Table>(assets, "ResourceRemove", new RemoveFn(Remove));
            _services.Add(new(backend.Tables, "kiln.assets", assets));
            backend.Features.Add(ResourceStore.ResourcesRow);
        }

        private int Info(nint type, nint output)
        {
            if (!_types.TryGetValue(type, out var t)) return 2;
            NameAt(output, Off<TypesNative.TypeInfo>("Name"), t.Name.Split("::")[^1]);
            NameAt(output, Off<TypesNative.TypeInfo>("QualifiedName"), t.Name);
            Marshal.WriteInt32(output, Off<TypesNative.TypeInfo>("TypeSize"), t.Size);
            Marshal.WriteInt16(output, Off<TypesNative.TypeInfo>("Alignment"), 4);
            Marshal.WriteByte(output, Off<TypesNative.TypeInfo>("Kind"), (byte)t.Kind);
            Marshal.WriteInt32(output, Off<TypesNative.TypeInfo>("Hash"), (int)t.Hash);
            Marshal.WriteInt32(output, Off<TypesNative.TypeInfo>("FieldCount"), t.Kind is GameTypeKind.Enum or GameTypeKind.Bitmask32 ? t.Values.Length : t.Fields.Length);
            Marshal.WriteIntPtr(output, Off<TypesNative.TypeInfo>("Inner"), t.Inner);
            return 0;
        }

        private int Field(nint type, uint index, nint output)
        {
            if (!_types.TryGetValue(type, out var t) || index >= t.Fields.Length) return 2;
            var f = t.Fields[index];
            NameAt(output, Off<TypesNative.TypeField>("Name"), f.Name);
            Marshal.WriteIntPtr(output, Off<TypesNative.TypeField>("Type"), f.Type);
            Marshal.WriteInt64(output, Off<TypesNative.TypeField>("Offset"), f.Offset);
            return 0;
        }

        private int EnumValue(nint type, uint index, nint name, nint value)
        {
            if (!_types.TryGetValue(type, out var t) || index >= t.Values.Length) return 2;
            NameAt(name, 0, t.Values[index].Item1);
            Marshal.WriteInt64(value, t.Values[index].Item2);
            return 0;
        }

        private static (Guid, uint, uint) KeyAt(nint key)
        {
            var bytes = new byte[16];
            Marshal.Copy(key, bytes, 0, 16);
            return (new Guid(bytes), (uint)Marshal.ReadInt32(key, 16), (uint)Marshal.ReadInt32(key, 20));
        }

        private int Read(nint key, nint buffer, nuint capacity, nint outLength)
        {
            ReadCalls++;
            var k = KeyAt(key);
            if (OverrideReadResult?.Invoke(k, capacity) is { } forced)
            {
                Marshal.WriteIntPtr(outLength, unchecked((nint)forced.OutLen));
                return forced.Rc;
            }
            var bytes = OverridesList.LastOrDefault(o => o.Key == k).Bytes ?? Resources.GetValueOrDefault(k);
            OnReadHook?.Invoke(k, capacity);
            if (bytes == null) return 2;
            Marshal.WriteIntPtr(outLength, bytes.Length);
            if (capacity < (nuint)bytes.Length) return 5;
            CopyCalls++;
            CopiedBytes += bytes.Length;
            if (bytes.Length > 0) Marshal.Copy(bytes, 0, buffer, bytes.Length);
            return 0;
        }

        private int List(uint type, nint keys, nuint capacity, nint outCount)
        {
            var list = Resources.Keys.Where(k => k.Item2 == type).ToList();
            Marshal.WriteIntPtr(outCount, list.Count);
            if (capacity < (nuint)list.Count) return 5;
            for (var i = 0; i < list.Count; i++)
            {
                Marshal.Copy(list[i].Item1.ToByteArray(), 0, keys + i * 24, 16);
                Marshal.WriteInt32(keys + i * 24, 16, (int)list[i].Item2);
                Marshal.WriteInt32(keys + i * 24, 20, (int)list[i].Item3);
            }
            return 0;
        }

        private int Put(ulong owner, nint key, nint data, nuint length, uint flags)
        {
            var k = KeyAt(key);
            var bytes = new byte[(int)length];
            Marshal.Copy(data, bytes, 0, bytes.Length);
            OverridesList.RemoveAll(o => o.Owner == owner && o.Key == k);
            OverridesList.Add((owner, k, bytes));
            return 0;
        }

        private int Remove(ulong owner, nint key)
        {
            var k = KeyAt(key);
            OverridesList.RemoveAll(o => o.Owner == owner && o.Key == k);
            return 0;
        }

        public static byte[] BuildSmallResource(int a, int b, int c, int d)
        {
            var buf = new byte[16];
            BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(0, 4), a);
            BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(4, 4), b);
            BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(8, 4), c);
            BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(12, 4), d);
            return buf;
        }

        public static byte[] BuildKnowledgeResource(int entryCount, int totalSize, int targetIndex, uint targetId)
        {
            const int headerSize = 72;
            const int entriesOffset = headerSize;
            var skillPointsOffset = entriesOffset + entryCount * 24;
            var minSize = skillPointsOffset + 64 * 8;
            var size = Math.Max(totalSize, minSize);
            var data = new byte[size];
            var span = data.AsSpan();

            const int valuesField = 0x18 + 16;
            BinaryPrimitives.WriteInt32LittleEndian(span.Slice(valuesField, 4), entriesOffset - valuesField);
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(valuesField + 4, 4), (uint)entryCount);

            for (var i = 0; i < entryCount; i++)
            {
                var at = entriesOffset + i * 24;
                var id = i == targetIndex ? targetId : (uint)(0x1000_0000 + i);
                BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(at, 4), id);
                BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(at + 16, 4), (uint)(i % 10));
                data[at + 20] = (byte)(i == targetIndex ? 1 : 0);
            }

            const int spField = 0x38;
            BinaryPrimitives.WriteInt32LittleEndian(span.Slice(spField, 4), skillPointsOffset - spField);
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(spField + 4, 4), 64);
            for (var i = 0; i < 64; i++)
            {
                var at = skillPointsOffset + i * 8;
                var id = i == 0 ? targetId : (uint)(0x2000_0000 + i);
                BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(at, 4), id);
                data[at + 4] = (byte)(i == 0 ? 1 : 3);
            }
            return data;
        }

        public static byte[] BuildRichResource(bool empty)
        {
            var d = new List<byte>(new byte[48]);
            void Align4() { while ((d.Count & 3) != 0) d.Add(0); }
            void PutI32(int at, int v) => BinaryPrimitives.WriteInt32LittleEndian(CollectionsMarshal.AsSpan(d).Slice(at, 4), v);
            void PutU32(int at, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(CollectionsMarshal.AsSpan(d).Slice(at, 4), v);
            void PutU64(int at, ulong v) => BinaryPrimitives.WriteUInt64LittleEndian(CollectionsMarshal.AsSpan(d).Slice(at, 8), v);
            void PutF32(int at, float v) => BinaryPrimitives.WriteSingleLittleEndian(CollectionsMarshal.AsSpan(d).Slice(at, 4), v);
            void PutF64(int at, double v) => BinaryPrimitives.WriteDoubleLittleEndian(CollectionsMarshal.AsSpan(d).Slice(at, 8), v);
            void PutString(int fieldAt, string s)
            {
                var utf8 = Encoding.UTF8.GetBytes(s);
                if (utf8.Length == 0) return;
                Align4();
                PutI32(fieldAt, d.Count - fieldAt);
                PutU32(fieldAt + 4, (uint)utf8.Length);
                d.AddRange(utf8);
                Align4();
            }

            PutI32(0, 7);
            PutString(8, "root");
            if (empty) return d.ToArray();

            // 4 entries in `entries` (field at 16)
            Align4();
            var entriesStart = d.Count;
            PutI32(16, entriesStart - 16);
            PutU32(20, 4);
            d.AddRange(new byte[4 * 96]);

            void FillEntry(int baseAt, uint id, int delta, ulong big, float ratio, uint mask, double precise,
                           byte active, sbyte rarity, Guid target, string name, int? extraPower,
                           (bool IsA, int X, float Y)? part, ushort[] sub)
            {
                PutU32(baseAt + 0, id);
                PutI32(baseAt + 4, delta);
                PutU64(baseAt + 8, big);
                PutF32(baseAt + 16, ratio);
                PutU32(baseAt + 20, mask);
                PutF64(baseAt + 24, precise);
                d[baseAt + 32] = active;
                d[baseAt + 33] = unchecked((byte)rarity);
                target.TryWriteBytes(CollectionsMarshal.AsSpan(d).Slice(baseAt + 36, 16), bigEndian: false, out _);
                PutString(baseAt + 52, name);
                if (extraPower is { } power)
                {
                    Align4();
                    PutI32(baseAt + 60, d.Count - (baseAt + 60));
                    d.AddRange(BitConverter.GetBytes(power));
                }
                if (part is { } p)
                {
                    Align4();
                    PutU32(baseAt + 64, Fnv(p.IsA ? "Test::RichPartA" : "Test::RichPartB"));
                    PutI32(baseAt + 68, d.Count - (baseAt + 68));
                    PutU32(baseAt + 72, 4);
                    d.AddRange(p.IsA ? BitConverter.GetBytes(p.X) : BitConverter.GetBytes(p.Y));
                }
                if (sub.Length > 0)
                {
                    Align4();
                    PutI32(baseAt + 76, d.Count - (baseAt + 76));
                    PutU32(baseAt + 80, (uint)sub.Length);
                    foreach (var s in sub) d.AddRange(BitConverter.GetBytes(s));
                    Align4();
                }
            }

            FillEntry(entriesStart + 0 * 96, 100, -5, 1UL, -0.0f, 0x1u, 0.5, 0, -1, RefA, "", null, null, []);
            FillEntry(entriesStart + 1 * 96, 200, 0, 0x9000_0000_0000_0000UL, 1.5f, 0x5u, 2.25, 1, 0, RefB, "Alpha", 50, (false, 0, 9.5f), [7]);
            FillEntry(entriesStart + 2 * 96, 200, 12, 42UL, 1.5f, 0x5u, 2.25, 2, 2, RefB, "alpha", 75, (true, 42, 0f), [8, 9]);
            FillEntry(entriesStart + 3 * 96, 300, -5, ulong.MaxValue, 3.25f, 0x0u, -4.0, 0, 3, RefC, "Skål", 75, (true, 42, 0f), [8]);

            // directIds (field at 24): [11, 22, 22, 33]
            Align4();
            PutI32(24, d.Count - 24);
            PutU32(28, 4);
            foreach (var v in new uint[] { 11, 22, 22, 33 }) d.AddRange(BitConverter.GetBytes(v));

            // directNames (field at 32): ["red", "green", "green"]
            Align4();
            var namesStart = d.Count;
            PutI32(32, namesStart - 32);
            PutU32(36, 3);
            d.AddRange(new byte[3 * 8]);
            PutString(namesStart + 0, "red");
            PutString(namesStart + 8, "green");
            PutString(namesStart + 16, "green");

            // allSet (field at 40): 2 entries where extra and part(PartA) are set on every element
            Align4();
            var allSetStart = d.Count;
            PutI32(40, allSetStart - 40);
            PutU32(44, 2);
            d.AddRange(new byte[2 * 96]);
            FillEntry(allSetStart + 0 * 96, 1, 0, 0, 0, 0, 0, 0, 0, RefA, "a", 10, (true, 3, 0f), [1]);
            FillEntry(allSetStart + 1 * 96, 2, 0, 0, 0, 0, 0, 0, 0, RefB, "b", 20, (true, 4, 0f), [2]);

            return d.ToArray();
        }

        public static byte[] BuildDirectNamesResource(byte[][] rawStrings)
        {
            var d = new List<byte>(new byte[48]);
            void Align4() { while ((d.Count & 3) != 0) d.Add(0); }
            void PutI32(int at, int v) => BinaryPrimitives.WriteInt32LittleEndian(CollectionsMarshal.AsSpan(d).Slice(at, 4), v);
            void PutU32(int at, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(CollectionsMarshal.AsSpan(d).Slice(at, 4), v);

            var start = d.Count;
            PutI32(32, start - 32);
            PutU32(36, (uint)rawStrings.Length);
            d.AddRange(new byte[rawStrings.Length * 8]);
            for (var i = 0; i < rawStrings.Length; i++)
            {
                var raw = rawStrings[i];
                if (raw.Length == 0) continue;
                Align4();
                var fieldAt = start + i * 8;
                PutI32(fieldAt, d.Count - fieldAt);
                PutU32(fieldAt + 4, (uint)raw.Length);
                d.AddRange(raw);
                Align4();
            }
            return d.ToArray();
        }

        public void Dispose()
        {
            var cache = (Dictionary<nint, GameType>)typeof(GameTypes).GetField("Cache", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!.GetValue(null)!;
            lock (cache) foreach (var key in _types.Keys) cache.Remove(key);
            foreach (var service in _services) service.Dispose();
            foreach (var allocation in _allocations) Marshal.FreeHGlobal(allocation);
            GC.KeepAlive(_callbacks);
        }
    }
}
