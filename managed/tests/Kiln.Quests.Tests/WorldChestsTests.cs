// SPDX-License-Identifier: MIT
// Chest lookups without a game (WorldIndexChests.cs): an invented world of one chest per chunk that counts its chunk reads.
// No wait for the index, one read per chunk, the read-ahead around the players, what is kept, and a chunk that does not read.
using System.Collections.Concurrent;
using Xunit;

namespace Kiln.QuestTests;

/// <summary>40 x 40 chunks with one chest in the middle of each; its loot id is the chunk's number + 1.</summary>
internal sealed class FakeChestWorld : IWorldData
{
    public const int Width = 40;
    private readonly Guid _chest = Guid.NewGuid();

    /// <summary>The index's build waits here (open unless a test closes it).</summary>
    public readonly ManualResetEventSlim IndexGate = new(true);
    /// <summary>A chunk's chest read waits here (open unless a test closes it).</summary>
    public readonly ManualResetEventSlim ChunkGate = new(true);
    /// <summary>The chunks that do not read.</summary>
    public readonly ConcurrentDictionary<int, bool> Broken = new();
    /// <summary>Every chest read of a chunk, with the thread that made it.</summary>
    public readonly ConcurrentQueue<(int Part, int Thread, string? Name)> Reads = new();

    public string Route => "fake";

    public List<QueryRecord> Queries()
    {
        IndexGate.Wait(TimeSpan.FromMinutes(1));
        return [];
    }

    public WorldIndex.SceneInfo? Scene() => new(Guid.Empty, Width, Width * Width, "fake");

    public IEnumerable<Guid> Templates() => [_chest];

    public TemplateData? Template(Guid g) => g != _chest ? null
        : new(g, "LootChest_Test", [Fnv.Component("RandomLootContainer"), Fnv.Component("InventoryEmptyState")], [], 0, 0, null, false);

    public (Guid[] Templates, List<ScenePlacement> Placements) Chunk(WorldIndex.SceneInfo scene, int part, bool all, Func<Guid, bool>? want, bool withLoot)
    {
        if (!withLoot) return ([], []);   // the places' and the bosses' reads of the index's build
        Reads.Enqueue((part, Environment.CurrentManagedThreadId, Thread.CurrentThread.Name));
        ChunkGate.Wait(TimeSpan.FromMinutes(1));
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
        _fake?.ChunkGate.Set();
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

    private FakeChestWorld ReadyWorld()
    {
        var fake = NewWorld();
        Assert.True(WorldIndex.Wait(bosses: true, TimeSpan.FromSeconds(60)), string.Join("; ", WorldIndex.Problems));
        return fake;
    }

    // the timeout only ends a test that would otherwise never end
    private static void Eventually(Func<bool> done, string what)
    {
        var until = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (!done())
        {
            Assert.True(DateTime.UtcNow < until, "timed out waiting for " + what);
            Thread.Sleep(5);
        }
    }

    private static Thread Start(Action run)
    {
        var thread = new Thread(() => run()) { IsBackground = true };
        thread.Start();
        return thread;
    }

    [Fact]
    public void A_lookup_while_the_index_builds_answers_empty_without_waiting()
    {
        var fake = NewWorld();
        fake.IndexGate.Reset();
        var at = FakeChestWorld.Centre(1, 1);
        (int Near, bool ById, bool Ready, bool Pending)? answer = null;
        var call = Start(() => answer = (WorldIndex.ChestsNear(at, 10).Count, WorldIndex.ChestById(42, at) is not null,
            WorldIndex.ChestsReady(at, 10), WorldIndex.ChestsPending(at, 10)));

        Assert.True(call.Join(TimeSpan.FromSeconds(10)), "the lookup waited for the index");   // the old code: 30 s
        Assert.Equal((0, false, false, true), answer);
        Assert.Equal(WorldIndexState.Building, WorldIndex.PlacesState);
        WorldIndex.ReadAhead();   // nothing to read ahead yet

        fake.IndexGate.Set();
        Assert.True(WorldIndex.Wait(bosses: false, TimeSpan.FromSeconds(60)));
        Assert.Equal(FakeChestWorld.LootId(FakeChestWorld.Part(1, 1)), Assert.Single(WorldIndex.ChestsNear(at, 10)).P.LootId);
    }

    [Fact]
    public void Two_threads_asking_for_one_chunk_read_it_once()
    {
        var fake = ReadyWorld();
        fake.ChunkGate.Reset();
        var at = FakeChestWorld.Centre(1, 1);
        var found = new ConcurrentQueue<int>();
        var first = Start(() => found.Enqueue(WorldIndex.ChestsNear(at, 10).Count));
        Eventually(() => fake.Reads.Count == 1, "the first read");
        var second = Start(() => found.Enqueue(WorldIndex.ChestsNear(at, 10).Count));
        Eventually(() => fake.Reads.Count == 2 || (second.ThreadState & ThreadState.WaitSleepJoin) != 0, "the second lookup");

        fake.ChunkGate.Set();
        first.Join();
        second.Join();
        Assert.Single(fake.Reads);
        Assert.Equal([1, 1], found);
    }

    [Fact]
    public void The_chunks_around_the_players_are_read_ahead_and_a_lookup_near_them_reads_nothing()
    {
        var fake = ReadyWorld();
        var here = FakeChestWorld.Centre(3, 3);
        var there = FakeChestWorld.Centre(30, 30);
        WorldIndex.PlayerPositions = () => [here, there];

        WorldIndex.ReadAhead();
        Eventually(() => fake.Reads.Count == 18, "the chunks around both players");

        Assert.All(fake.Reads, r => Assert.Equal("kiln chest reader", r.Name));
        Assert.Equal(9, fake.Reads.Count(r => r.Part % FakeChestWorld.Width is >= 2 and <= 4 && r.Part / FakeChestWorld.Width is >= 2 and <= 4));
        Assert.Equal([FakeChestWorld.Part(3, 3), FakeChestWorld.Part(30, 30)], fake.Reads.Take(2).Select(r => r.Part).Order());   // nearest first
        Assert.Equal(9, WorldIndex.ChestsNear(here, 370).Count);   // the corner chests are 362 m off
        Assert.Single(WorldIndex.ChestsNear(there, 100));
        Assert.NotNull(WorldIndex.ChestById(FakeChestWorld.LootId(FakeChestWorld.Part(31, 30)), there));
        Assert.Equal(18, fake.Reads.Count);
        Assert.Equal(0, fake.ReadsOnThisThread);
    }

    [Fact]
    public void The_read_ahead_follows_a_player_and_reads_only_what_is_new()
    {
        var fake = ReadyWorld();
        var at = FakeChestWorld.Centre(3, 3);
        WorldIndex.PlayerPositions = () => [at];
        WorldIndex.ReadAhead();
        Eventually(() => fake.Reads.Count == 9, "the first nine");

        at = FakeChestWorld.Centre(4, 3);
        WorldIndex.ReadAhead();
        Eventually(() => fake.Reads.Count == 12, "the next row");

        Assert.Equal([FakeChestWorld.Part(5, 2), FakeChestWorld.Part(5, 3), FakeChestWorld.Part(5, 4)], fake.Reads.Skip(9).Select(r => r.Part).Order());
        Assert.True(WorldIndex.ChestsReady(at, 256));
        Assert.Equal(12, fake.Reads.Count);
    }

    [Fact]
    public void A_chunk_read_is_kept_however_many_are_read_after_it()
    {
        var fake = ReadyWorld();
        var home = FakeChestWorld.Centre(3, 3);
        WorldIndex.PlayerPositions = () => [home];
        WorldIndex.ReadAhead();
        Eventually(() => fake.Reads.Count == 9, "the player's chunks");

        // 100 chunks far away (the old cache held 32, first in, first out)
        for (var i = 0; i < 100; i++) Assert.Single(WorldIndex.ChestsNear(FakeChestWorld.Centre(10 + i % 20, 10 + i / 20), 10));
        Assert.Equal(9, WorldIndex.ChestsNear(home, 370).Count);
        Assert.Equal(109, fake.Reads.Count);
    }

    [Fact]
    public void Chests_not_ready_are_read_in_the_background_and_are_ready_after()
    {
        var fake = ReadyWorld();
        var at = FakeChestWorld.Centre(7, 7);
        fake.ChunkGate.Reset();

        Assert.False(WorldIndex.ChestsReady(at, 10));
        Assert.True(WorldIndex.ChestsPending(at, 10));
        fake.ChunkGate.Set();
        Eventually(() => WorldIndex.ChestsReady(at, 10), "the background read");

        Assert.False(WorldIndex.ChestsPending(at, 10));
        Assert.Single(WorldIndex.ChestsNear(at, 10));
        Assert.Single(fake.Reads);
        Assert.Equal(0, fake.ReadsOnThisThread);
    }

    [Fact]
    public async Task Waiting_for_chests_reads_them_off_the_calling_thread()
    {
        var fake = ReadyWorld();
        var at = FakeChestWorld.Centre(8, 8);
        var caller = Environment.CurrentManagedThreadId;

        Assert.True(await WorldProgress.WhenChestsReady(at, 200));   // 200 m from a chunk's middle: nine chunks

        Assert.Equal(9, fake.Reads.Count);
        Assert.DoesNotContain(fake.Reads, r => r.Thread == caller);
        Assert.True(WorldProgress.ChestsReady(at, 200));
        Assert.Single(WorldIndex.ChestsNear(at, 200));
        Assert.Equal(9, fake.Reads.Count);
    }

    [Fact]
    public void A_chest_by_id_reads_only_as_far_as_it_must()
    {
        var fake = ReadyWorld();
        var at = FakeChestWorld.Centre(12, 12);

        Assert.NotNull(WorldIndex.ChestById(FakeChestWorld.LootId(FakeChestWorld.Part(12, 12)), at));
        Assert.Single(fake.Reads);
        Assert.NotNull(WorldIndex.ChestById(FakeChestWorld.LootId(FakeChestWorld.Part(13, 12)), at));   // 256 m: the next chunk's middle
        Assert.Null(WorldIndex.ChestById(FakeChestWorld.LootId(FakeChestWorld.Part(13, 13)), at));      // its corner chest is past 256 m
        Assert.Null(WorldIndex.ChestById(999_999, at));
        Assert.Equal(9, fake.Reads.Count);
    }

    [Fact]
    public async Task A_chunk_that_does_not_read_is_reported_once_and_the_reader_goes_on()
    {
        var fake = ReadyWorld();
        var broken = FakeChestWorld.Part(3, 3);
        fake.Broken[broken] = true;
        WorldIndex.ChunkRetry = TimeSpan.FromHours(1);
        var at = FakeChestWorld.Centre(3, 3);
        WorldIndex.PlayerPositions = () => [at];

        WorldIndex.ReadAhead();
        Eventually(() => fake.Reads.Count == 9 && WorldIndex.Problems.Count > 0, "all nine, the broken one first");
        Assert.Contains($"chunk {broken} of the world scene did not read", Assert.Single(WorldIndex.Problems));

        // inside the retry time: no read again, by the read-ahead or a lookup, and nothing waits for it
        WorldIndex.ReadAhead();
        Assert.False(WorldIndex.ChestsReady(at, 10));
        Assert.False(WorldIndex.ChestsPending(at, 10));
        Assert.Throws<InvalidDataException>(() => WorldIndex.ChestsNear(at, 10));
        Assert.Throws<InvalidDataException>(() => WorldIndex.ChestsNear(at, 10));
        Assert.False(await WorldProgress.WhenChestsReady(at, 10));
        Assert.Equal(1, fake.ReadsOf(broken));

        // after it: read again, reported no second time, and the same reader still takes what comes
        WorldIndex.ChunkRetry = TimeSpan.Zero;
        var far = FakeChestWorld.Centre(20, 20);
        WorldIndex.PlayerPositions = () => [far];
        WorldIndex.ReadAhead();
        Eventually(() => fake.Reads.Count == 18, "the reader's next nine");
        Assert.Throws<InvalidDataException>(() => WorldIndex.ChestsNear(FakeChestWorld.Centre(3, 3), 10));   // still within the hour
        fake.Broken.Clear();
        var other = FakeChestWorld.Part(25, 25);
        fake.Broken[other] = true;
        Assert.Throws<InvalidDataException>(() => WorldIndex.ChestsNear(FakeChestWorld.Centre(other), 10));
        fake.Broken.Clear();
        Assert.Single(WorldIndex.ChestsNear(FakeChestWorld.Centre(other), 10));   // retry time 0: read again
        Assert.Equal(2, fake.ReadsOf(other));
        Assert.Equal(2, WorldIndex.Problems.Count);   // one line a chunk
    }
}
