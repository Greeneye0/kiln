// SPDX-License-Identifier: MIT
// Chest lookups and ChestLootedEvent's sampling without a game (WorldIndex.cs, ChestWatch): an invented world of one chest per
// chunk that counts its chunk reads. No wait for the index, the chests kept by the boss scan, what a lookup reads before it,
// a chunk that does not read, and each emptied chest told once.
using System.Collections.Concurrent;
using Xunit;

namespace Kiln.QuestTests;

/// <summary>40 x 40 chunks with one chest in the middle of each; its loot id is the chunk's number + 1.</summary>
internal sealed class FakeChestWorld : IWorldData
{
    public const int Width = 40, Global = Width * Width;
    private readonly Guid _chest = Guid.NewGuid();

    /// <summary>The index's build waits here (open unless a test closes it).</summary>
    public readonly ManualResetEventSlim IndexGate = new(true);
    /// <summary>The boss scan waits here at its first chunk and goes on when it opens (open unless a test closes it).</summary>
    public readonly ManualResetEventSlim ScanGate = new(true);
    /// <summary>The chunks that do not read.</summary>
    public readonly ConcurrentDictionary<int, bool> Broken = new();
    /// <summary>Every read of a regular chunk, in order, with the thread that made it.</summary>
    public readonly ConcurrentQueue<(int Part, int Thread)> Reads = new();

    public string Route => "fake";

    public List<QueryRecord> Queries()
    {
        IndexGate.Wait(TimeSpan.FromMinutes(1));
        return [];
    }

    public WorldIndex.SceneInfo? Scene() => new(Guid.Empty, Width, Global, "fake");

    public IEnumerable<Guid> Templates() => [_chest];

    public TemplateData? Template(Guid g) => g != _chest ? null
        : new(g, "LootChest_Test", [Fnv.Component("RandomLootContainer"), Fnv.Component("InventoryEmptyState")], [], 0, 0, null, false);

    public (Guid[] Templates, List<ScenePlacement> Placements) Chunk(WorldIndex.SceneInfo scene, int part, bool all, Func<Guid, bool>? want, bool withLoot)
    {
        if (part == Global) return ([], []);
        Reads.Enqueue((part, Environment.CurrentManagedThreadId));
        if (want is not null) ScanGate.Wait(TimeSpan.FromMinutes(1));   // only the scan looks for templates
        if (Broken.ContainsKey(part)) throw new InvalidDataException($"chunk {part} is broken (test)");
        return ([_chest], [new ScenePlacement(part, 0, _chest, Centre(part), [], null, LootId(part))]);
    }

    public static int Part(int cx, int cz) => cz * Width + cx;
    public static uint LootId(int part) => (uint)part + 1;
    public static WorldPosition Centre(int part) => new(part % Width * 256 + 128, 10, part / Width * 256 + 128);
    public static WorldPosition Centre(int cx, int cz) => Centre(Part(cx, cz));

    public int ReadsOf(int part) => Reads.Count(r => r.Part == part);
    public int ReadsOnThisThread => Reads.Count(r => r.Thread == Environment.CurrentManagedThreadId);
}

[Collection("Flame service")]   // WorldIndex is static, as the other services these tests use
public sealed class WorldChestsTests : IDisposable
{
    private FakeChestWorld? _fake;

    public void Dispose()
    {
        _fake?.IndexGate.Set();
        _fake?.ScanGate.Set();
        WorldIndex.Reset();
    }

    private FakeChestWorld NewWorld()
    {
        WorldIndex.Reset();
        _fake = new FakeChestWorld();
        WorldIndex.Source = new MemoryResources();
        WorldIndex.Data = _fake;
        return _fake;
    }

    private static void Scanned() =>
        Assert.True(WorldIndex.Wait(bosses: true, TimeSpan.FromSeconds(60)), string.Join("; ", WorldIndex.Problems));

    /// <summary>The places are listed and the scan stands at chunk 0 until its gate opens.</summary>
    private FakeChestWorld ScanningWorld(params int[] broken)
    {
        var fake = NewWorld();
        fake.ScanGate.Reset();
        foreach (var part in broken) fake.Broken[part] = true;
        Assert.True(WorldIndex.Wait(bosses: false, TimeSpan.FromSeconds(60)));
        var until = DateTime.UtcNow + TimeSpan.FromSeconds(30);   // only ends a test that would otherwise never end
        while (fake.Reads.IsEmpty)
        {
            Assert.True(DateTime.UtcNow < until, "the scan did not start");
            Thread.Sleep(5);
        }
        return fake;
    }

    [Fact]
    public void A_lookup_while_the_index_builds_answers_empty_without_waiting()
    {
        var fake = NewWorld();
        fake.IndexGate.Reset();
        var at = FakeChestWorld.Centre(1, 1);
        (int Near, bool ById, bool Pending)? answer = null;
        var call = new Thread(() => answer = (WorldIndex.ChestsNear(at, 10).Count, WorldIndex.ChestById(42, at) is not null, WorldIndex.ChestsPending(at, 10))) { IsBackground = true };
        call.Start();

        Assert.True(call.Join(TimeSpan.FromSeconds(10)), "the lookup waited for the index");   // the old code: 30 s
        Assert.Equal((0, false, true), answer);
        Assert.Equal(WorldIndexState.Building, WorldIndex.PlacesState);

        fake.IndexGate.Set();
        Assert.True(WorldIndex.Wait(bosses: false, TimeSpan.FromSeconds(60)));
        Assert.Equal(FakeChestWorld.LootId(FakeChestWorld.Part(1, 1)), Assert.Single(WorldIndex.ChestsNear(at, 10)).P.LootId);
    }

    [Fact]
    public void After_the_boss_scan_no_lookup_reads_a_chunk()
    {
        var fake = NewWorld();
        Scanned();
        Assert.Equal(FakeChestWorld.Global, fake.Reads.Count);   // every chunk once

        for (var part = 0; part < FakeChestWorld.Global; part++)
            Assert.Equal(FakeChestWorld.LootId(part), Assert.Single(WorldIndex.ChestsNear(FakeChestWorld.Centre(part), 10)).P.LootId);
        var at = FakeChestWorld.Centre(12, 12);
        Assert.Equal(9, WorldIndex.ChestsNear(at, 370).Count);   // the corner chests are 362 m off
        Assert.Equal(FakeChestWorld.Part(12, 12), WorldIndex.ChestsNear(at, 370)[0].P.Chunk);
        Assert.NotNull(WorldIndex.ChestById(FakeChestWorld.LootId(FakeChestWorld.Part(13, 12)), at));
        Assert.Null(WorldIndex.ChestById(FakeChestWorld.LootId(FakeChestWorld.Part(13, 13)), at));   // past 256 m
        Assert.False(WorldIndex.ChestsPending(at, 370));
        Assert.Equal(FakeChestWorld.Global, fake.Reads.Count);
        Assert.Equal(0, fake.ReadsOnThisThread);
    }

    [Fact]
    public void Before_the_scan_a_lookup_reads_its_chunk_once_and_the_scan_takes_the_ones_around_it_next()
    {
        var fake = ScanningWorld();
        var at = FakeChestWorld.Centre(20, 20);

        Assert.Single(WorldIndex.ChestsNear(at, 10));
        Assert.Single(WorldIndex.ChestsNear(at, 10));
        Assert.NotNull(WorldIndex.ChestById(FakeChestWorld.LootId(FakeChestWorld.Part(20, 20)), at));
        Assert.Equal(1, fake.ReadsOnThisThread);

        fake.ScanGate.Set();
        Scanned();
        var scan = fake.Reads.Where(r => r.Thread != Environment.CurrentManagedThreadId).Select(r => r.Part).ToList();
        Assert.Equal(Enumerable.Range(0, FakeChestWorld.Global), scan.Order());   // each once
        var around = from cz in Enumerable.Range(19, 3) from cx in Enumerable.Range(19, 3) select FakeChestWorld.Part(cx, cz);
        Assert.Equal(around, scan.Skip(1).Take(9).Order());
    }

    [Fact]
    public void A_chunk_that_does_not_read_is_reported_once_and_read_again_only_after_a_while()
    {
        var broken = FakeChestWorld.Part(3, 3);
        var fake = NewWorld();
        fake.Broken[broken] = true;
        Scanned();   // the scan goes on past it
        Assert.Contains($"chunk {broken}", Assert.Single(WorldIndex.Problems));
        var at = FakeChestWorld.Centre(broken);

        Assert.False(WorldIndex.ChestsPending(at, 10));   // nothing to wait for
        Assert.Throws<InvalidDataException>(() => WorldIndex.ChestsNear(at, 10));
        Assert.Throws<InvalidDataException>(() => WorldIndex.ChestsNear(at, 10));
        Assert.Equal(1, fake.ReadsOf(broken));
        Assert.Single(WorldIndex.ChestsNear(FakeChestWorld.Centre(4, 3), 10));

        WorldIndex.ChestChunks[broken] = WorldIndex.ChestChunks[broken] with { RetryAt = 0 };   // the while is over
        Assert.Throws<InvalidDataException>(() => WorldIndex.ChestsNear(at, 10));
        WorldIndex.ChestChunks[broken] = WorldIndex.ChestChunks[broken] with { RetryAt = 0 };
        fake.Broken.Clear();
        Assert.Single(WorldIndex.ChestsNear(at, 10));
        Assert.Equal(3, fake.ReadsOf(broken));
        Assert.Single(WorldIndex.Problems);
    }

    // ---- ChestLootedEvent ----

    private readonly ChestWatch _watch = new();
    private readonly List<ChestLootedEvent> _told = [];
    private readonly Dictionary<EntityId, WorldPosition> _at = [];
    private EntityId _nearest = new(7);

    private void Sample(params (EntityId, bool?)[] chests) =>
        _watch.Sample(chests, e => _at.TryGetValue(e, out var p) ? p : null, _ => _nearest, _told.Add);

    [Fact]
    public void An_emptied_chest_is_told_once()
    {
        NewWorld();
        Scanned();
        EntityId placed = new(1), other = new(2), full = new(3), emptyAtFirst = new(4);
        _at[placed] = FakeChestWorld.Centre(5, 5);
        _at[other] = _at[full] = _at[emptyAtFirst] = new WorldPosition(10, 10, 10);   // no placed chest there

        Sample((placed, false), (other, false), (full, false), (emptyAtFirst, true));
        Sample((placed, null), (other, false), (full, false), (emptyAtFirst, true));   // one that did not read keeps its state
        Assert.Empty(_told);
        Sample((placed, true), (other, true), (full, false), (emptyAtFirst, true));
        Sample((placed, true), (other, true), (full, false), (emptyAtFirst, true));

        Assert.Equal([(placed, FakeChestWorld.LootId(FakeChestWorld.Part(5, 5))), (other, 0u)], _told.Select(e => (e.Chest.Entity, e.Chest.LootId)));
        Assert.All(_told, e => Assert.True(e.Chest is { Looted: true, Opened: true } && e.NearestPlayer == new EntityId(7)));
        Sample((placed, false));
        Sample((placed, true));   // filled and emptied again
        Assert.Equal(3, _told.Count);
    }

    [Fact]
    public void A_chest_emptied_before_the_scan_came_to_it_is_told_later_once_even_when_it_was_unloaded()
    {
        var fake = ScanningWorld();
        var chest = new EntityId(1);
        _at[chest] = FakeChestWorld.Centre(30, 30);
        Sample((chest, false));
        Sample((chest, true));
        Sample((chest, true));
        Assert.Empty(_told);
        _at.Clear();
        _nearest = default;   // the player left, and the area with them
        Sample();
        Assert.Empty(_told);

        fake.ScanGate.Set();
        Scanned();
        Sample();
        Sample();
        var e = Assert.Single(_told);
        Assert.Equal(FakeChestWorld.LootId(FakeChestWorld.Part(30, 30)), e.Chest.LootId);
        Assert.Equal((new EntityId(1), new EntityId(7)), (e.Chest.Entity, e.NearestPlayer));
        Assert.Equal(0, fake.ReadsOnThisThread);
    }

    [Fact]
    public void An_emptied_chest_whose_area_does_not_read_is_told_without_its_loot_id()
    {
        NewWorld().Broken[FakeChestWorld.Part(3, 3)] = true;
        Scanned();
        var chest = new EntityId(1);
        _at[chest] = FakeChestWorld.Centre(3, 3);
        Sample((chest, false));
        Sample((chest, true));
        Assert.Equal(0u, Assert.Single(_told).Chest.LootId);
    }
}
