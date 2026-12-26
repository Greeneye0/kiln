// SPDX-License-Identifier: MIT
// The server stopping while the game's data is still being read on a background thread (33.35): the world progress index,
// the world finds (since 1.0) and the knowledge categories end between two reads, the stop waits for the one read in flight, nothing is reported as failed,
// whoever waits is answered at once, and the next world reads it all. A slow source: one read stands until the test lets it go.
using System.Collections.Concurrent;
using System.Reflection;
using Xunit;

namespace Kiln.QuestTests;

/// <summary>A 4 x 4 scene and four templates; the read named <see cref="Hold"/> stands until <see cref="Go"/> is
/// released, and then fails when <see cref="HeldFails"/> (the game closed its data under it).</summary>
internal class SlowWorld : IWorldData
{
    private const int Width = 4, Global = Width * Width;
    private readonly Guid[] _templates = [Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()];

    public volatile string Hold = "";
    public volatile bool HeldFails;
    public readonly ManualResetEventSlim Reading = new();
    public readonly SemaphoreSlim Go = new(0);
    public readonly ConcurrentQueue<string> Reads = new();

    private void Read(string what)
    {
        Reads.Enqueue(what);
        if (what != Hold) return;
        Hold = "";   // once: the next world's build reads through
        Reading.Set();
        Go.Wait(TimeSpan.FromMinutes(1));
        if (HeldFails) throw new InvalidDataException("the game closed its data");
    }

    public string Route => "fake";
    public List<QueryRecord> Queries() { Read("queries"); return []; }
    public WorldIndex.SceneInfo? Scene() => new(Guid.Empty, Width, Global, "fake");
    public IEnumerable<Guid> Templates() => _templates;
    public TemplateData? Template(Guid g) { Read($"template {Array.IndexOf(_templates, g)}"); return null; }

    public (Guid[] Templates, List<ScenePlacement> Placements) Chunk(WorldIndex.SceneInfo scene, int part, bool all, Func<Guid, bool>? want, bool withLoot)
    {
        Read($"chunk {part}");
        return ([], []);
    }
}

/// <summary>As <see cref="SlowWorld"/>, but no batch of templates reads: each is read by itself.</summary>
internal sealed class SingleReads : SlowWorld, IWorldData
{
    Dictionary<Guid, TemplateData?> IWorldData.Templates(IReadOnlyCollection<Guid> guids) => throw new InvalidDataException("no batch");
}

/// <summary>Sources that are read at once, and a world whose knowledge objects are not there until <see cref="World"/>.</summary>
internal sealed class NoWorldYet : IKnowledgeCategoryInputs
{
    public volatile bool World, NeedsPlaces;
    public readonly ManualResetEventSlim Asked = new(), Comes = new(true);
    public int Reads;

    public void Read(KnowledgeCategoryBuilder build, List<KnowledgeCategorySource> sources, Action<string> step)
    {
        Interlocked.Increment(ref Reads);
        // as the game's sources: the index's places are waited for, and without them the categories are Partial
        sources.Add(new KnowledgeCategorySource("fake", true, 0, ""));
        if (!Comes.IsSet) Asked.Set();
        Comes.Wait(TimeSpan.FromMinutes(1));   // reset by a test: a read that does not come back
        if (!NeedsPlaces) return;
        Asked.Set();
        sources.Add(new KnowledgeCategorySource("places", WorldIndex.Wait(bosses: false, TimeSpan.FromMinutes(1)), 0, ""));
    }

    public bool Objects(out IReadOnlyList<(uint Id, KnowledgeObjectFlags Flags)>? world, out IReadOnlyList<(uint Id, KnowledgeObjectFlags Flags)>? player,
        out string? off)
    {
        world = player = null;
        off = null;
        Asked.Set();
        if (!World) return false;
        world = [];
        player = [];
        return true;
    }
}

[Collection("Flame service")]   // WorldIndex, the categories' index and the server's phase are static
public sealed class WorldIndexStopTests : IDisposable
{
    private SlowWorld _world = new();
    private readonly NoWorldYet _inputs = new();
    private readonly ServerPhase _phase = Lifecycle.Phase;

    public WorldIndexStopTests()
    {
        WorldIndex.Reset();
        KnowledgeCategoryIndex.ResetForTests();
        WorldIndex.Source = new MemoryResources();
        WorldIndex.Data = _world;
        Phase(ServerPhase.Running);
    }

    public void Dispose()
    {
        _world.Go.Release(8);
        _inputs.Comes.Set();
        _inputs.World = true;   // a read still waiting for a world ends here, so the reset below can wait for it
        Phase(_phase);
        KnowledgeCategoryIndex.Inputs = null;
        KnowledgeCategoryIndex.ResetForTests();
        WorldIndex.Reset();
    }

    private static void Phase(ServerPhase phase) => typeof(Lifecycle).GetProperty(nameof(Lifecycle.Phase))!.GetSetMethod(true)!.Invoke(null, [phase]);

    // as the host does it (Entry.BeginStop, Entry.WorldEvent): the phase first, then the event
    private static void ServerStops()
    {
        Phase(ServerPhase.Stopping);
        Events.Post((ServerStoppingEvent)Activator.CreateInstance(typeof(ServerStoppingEvent), BindingFlags.NonPublic | BindingFlags.Instance,
            null, [1UL, "test"], null)!);
    }

    /// <summary>Stops the server while the read named <paramref name="hold"/> is in flight, which ends 300 ms later: the stop
    /// returns only then.</summary>
    private void StopDuring(string hold)
    {
        Assert.True(_world.Reading.Wait(TimeSpan.FromSeconds(60)), $"no read '{hold}'");
        var ended = false;
        var release = new Thread(() =>
        {
            Thread.Sleep(300);
            ended = true;
            _world.Go.Release();
        }) { IsBackground = true };
        release.Start();
        ServerStops();
        var returned = ended;
        release.Join();
        Assert.True(returned, "the stop returned while a read of the game's data was in flight");
    }

    private void NoReadFollows(string last)
    {
        Thread.Sleep(200);   // the old code goes on reading
        Assert.Equal(last, _world.Reads.Last());
        Assert.Empty(WorldIndex.Problems);
    }

    [Fact]
    public void The_server_stopping_ends_the_boss_scan_between_two_reads()
    {
        _world.Hold = "chunk 2";
        WorldIndex.EnsureStarted();
        bool? waited = null;
        var waiter = new Thread(() => waited = WorldIndex.Wait(bosses: true, TimeSpan.FromMinutes(1))) { IsBackground = true };
        waiter.Start();

        StopDuring("chunk 2");

        Assert.True(waiter.Join(TimeSpan.FromSeconds(10)), "a waiter is still waiting after the stop");
        Assert.False(waited);
        NoReadFollows("chunk 2");
        Assert.Equal(WorldIndexState.Ready, WorldIndex.PlacesState);
        Assert.Equal(WorldIndexState.NotStarted, WorldIndex.BossesState);

        // a lookup on the stopping server starts nothing: the game closes its data next
        Assert.Null(WorldIndex.Bosses);
        Assert.False(WorldIndex.Wait(bosses: true, TimeSpan.FromMinutes(1)));
        NoReadFollows("chunk 2");

        // a player's own world: back to the menu, and the next ask builds it
        Phase(ServerPhase.Idle);
        Assert.True(WorldIndex.Wait(bosses: true, TimeSpan.FromSeconds(60)), string.Join("; ", WorldIndex.Problems));
        Assert.NotNull(WorldIndex.Bosses);
        Assert.Equal(WorldIndexState.Ready, WorldIndex.PlacesState);
    }

    [Fact]
    public void A_stop_inside_a_batch_of_templates_ends_before_the_next_one()
    {
        _world.Hold = "template 1";
        WorldIndex.EnsureStarted();

        StopDuring("template 1");

        NoReadFollows("template 1");
        Assert.Equal(WorldIndexState.NotStarted, WorldIndex.BossesState);
    }

    [Fact]
    public void A_stop_before_the_places_are_listed_leaves_them_for_the_next_world()
    {
        _world.Hold = "queries";
        WorldIndex.EnsureStarted();

        StopDuring("queries");

        NoReadFollows("queries");
        Assert.Equal(WorldIndexState.NotStarted, WorldIndex.PlacesState);
        Assert.False(WorldIndex.Wait(bosses: false, TimeSpan.FromMinutes(1)));
        Phase(ServerPhase.Idle);
        Assert.True(WorldIndex.Wait(bosses: false, TimeSpan.FromSeconds(60)), string.Join("; ", WorldIndex.Problems));
    }

    [Fact]
    public async Task The_server_stopping_ends_the_category_read_and_the_next_ask_reads_again()
    {
        KnowledgeCategoryIndex.Inputs = _inputs;
        KnowledgeCategoryIndex.EnsureStarted();
        var waiting = KnowledgeCategoryIndex.WhenDone(TimeSpan.FromMinutes(1));
        Assert.True(_inputs.Asked.Wait(TimeSpan.FromSeconds(60)));

        ServerStops();
        var report = await waiting.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Equal(KnowledgeCategoryState.Reading, report.State);
        Assert.Contains("the server stopped", report.Reason);
        // an ask on the stopping server starts nothing and is answered at once
        KnowledgeCategoryIndex.EnsureStarted();
        Assert.Equal(KnowledgeCategoryState.Reading, (await KnowledgeCategoryIndex.WhenDone(TimeSpan.FromMinutes(1))).State);
        Assert.Equal(1, _inputs.Reads);

        Phase(ServerPhase.Idle);
        _inputs.World = true;
        KnowledgeCategoryIndex.EnsureStarted();
        Assert.Equal(KnowledgeCategoryState.Ready, (await KnowledgeCategoryIndex.WhenDone(TimeSpan.FromSeconds(60))).State);
        Assert.Equal(2, _inputs.Reads);
    }

    // What the read in flight says while the game closes its data is no fact about the data: nothing of it is kept.
    [Fact]
    public void A_template_that_failed_for_the_stop_is_read_again_by_the_next_world()
    {
        WorldIndex.Data = _world = new SingleReads { Hold = "template 1", HeldFails = true };
        WorldIndex.EnsureStarted();
        Assert.True(_world.Reading.Wait(TimeSpan.FromSeconds(60)));
        var problems = WorldIndex.Problems.Count;   // the batch that did not read, before the stop

        StopDuring("template 1");

        Assert.Equal(problems, WorldIndex.Problems.Count);
        Phase(ServerPhase.Idle);
        Assert.True(WorldIndex.Wait(bosses: true, TimeSpan.FromSeconds(60)), string.Join("; ", WorldIndex.Problems));
        Assert.Equal(2, _world.Reads.Count(r => r == "template 1"));
    }

    [Fact]
    public void A_last_chunk_that_failed_for_the_stop_leaves_no_half_list_and_no_failed_chunk()
    {
        _world.Hold = "chunk 0";   // the global chunk, the scan's last, is also the places' first: held only once the scan runs
        WorldIndex.EnsureStarted();
        Assert.True(_world.Reading.Wait(TimeSpan.FromSeconds(60)));
        _world.Reading.Reset();
        _world.HeldFails = false;
        _world.Hold = "chunk 16";
        _world.Go.Release();
        Assert.True(_world.Reading.Wait(TimeSpan.FromSeconds(60)));
        _world.HeldFails = true;

        StopDuring("chunk 16");

        NoReadFollows("chunk 16");
        Assert.Equal(WorldIndexState.NotStarted, WorldIndex.BossesState);
        Assert.Null(WorldIndex.Bosses);
        Assert.DoesNotContain(WorldIndex.ChestChunks, c => c.Value.Error is not null);
    }

    // The two reads end together: the categories wait for the index's places, and an index that ended first would leave them
    // Partial for every later world.
    [Fact]
    public async Task Categories_that_wait_for_the_places_at_the_stop_do_not_keep_an_answer_without_them()
    {
        _world.Hold = "queries";
        WorldIndex.EnsureStarted();   // first: its stop comes first too
        _inputs.NeedsPlaces = _inputs.World = true;
        KnowledgeCategoryIndex.Inputs = _inputs;
        KnowledgeCategoryIndex.EnsureStarted();
        Assert.True(_inputs.Asked.Wait(TimeSpan.FromSeconds(60)));

        StopDuring("queries");

        Assert.Equal(KnowledgeCategoryState.Reading, KnowledgeCategoryIndex.Report.State);
        Phase(ServerPhase.Idle);
        KnowledgeCategoryIndex.EnsureStarted();
        Assert.Equal(KnowledgeCategoryState.Ready, (await KnowledgeCategoryIndex.WhenDone(TimeSpan.FromSeconds(60))).State);
    }

    // Reads that do not come back: the stop leaves both behind after one StopWait (Kiln holds the stop signal for 5 s, the mods'
    // own stop included), and what comes back later changes nothing of the next world's build.
    [Fact]
    public void A_read_left_behind_by_the_stop_changes_nothing_of_the_next_build()
    {
        var first = _world;
        first.Hold = "chunk 2";
        first.HeldFails = true;
        WorldIndex.EnsureStarted();
        Assert.True(first.Reading.Wait(TimeSpan.FromSeconds(60)));
        _inputs.Comes.Reset();
        KnowledgeCategoryIndex.Inputs = _inputs;
        KnowledgeCategoryIndex.EnsureStarted();
        Assert.True(_inputs.Asked.Wait(TimeSpan.FromSeconds(60)));

        var took = System.Diagnostics.Stopwatch.StartNew();
        ServerStops();
        Assert.InRange(took.Elapsed, GameReads.StopWait - TimeSpan.FromMilliseconds(100), GameReads.StopWait + TimeSpan.FromSeconds(1.5));
        Assert.Equal(WorldIndexState.NotStarted, WorldIndex.BossesState);

        WorldIndex.Data = _world = new SlowWorld { Hold = "chunk 5" };
        Phase(ServerPhase.Running);
        WorldIndex.EnsureStarted();
        Assert.True(_world.Reading.Wait(TimeSpan.FromSeconds(60)));
        first.Go.Release();
        _inputs.Comes.Set();
        Thread.Sleep(200);
        Assert.Equal(KnowledgeCategoryState.Reading, KnowledgeCategoryIndex.Report.State);
        Assert.Equal(WorldIndexState.Building, WorldIndex.BossesState);
        Assert.Empty(WorldIndex.Problems);
        Assert.Equal("chunk 2", first.Reads.Last());
        _world.Go.Release();
        Assert.True(WorldIndex.Wait(bosses: true, TimeSpan.FromSeconds(60)), string.Join("; ", WorldIndex.Problems));
    }

    // The world finds read on a thread of their own, through the same route (since 1.0). In the second case the read in flight
    // fails, as when the game closed its data under it.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_server_stopping_ends_the_world_finds_and_the_next_ask_reads_the_rest(bool fails)
    {
        Assert.True(WorldIndex.Wait(bosses: true, TimeSpan.FromSeconds(60)));
        _world.HeldFails = fails;
        _world.Hold = "chunk 2";
        var ready = WorldFinds.WhenReady(TimeSpan.FromMinutes(1));

        StopDuring("chunk 2");

        Assert.False(await ready.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        NoReadFollows("chunk 2");
        // an ask on the stopping server starts nothing
        Assert.Equal(WorldIndexState.NotStarted, WorldFinds.State);
        Assert.False(await WorldFinds.WhenReady(TimeSpan.FromMinutes(1)).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        NoReadFollows("chunk 2");
        Assert.Equal([0, 1], PlacedIndex.Current.Chunks.Keys.Order());

        var read = _world.Reads.Count;
        Phase(ServerPhase.Idle);
        Assert.True(await WorldFinds.WhenReady(TimeSpan.FromSeconds(60)), string.Join("; ", WorldIndex.Problems));
        Assert.Equal(17, PlacedIndex.Current.Chunks.Count);
        Assert.DoesNotContain(PlacedIndex.Current.Chunks, c => c.Value.Error is not null);
        Assert.Equal("chunk 2", _world.Reads.ElementAt(read));   // what was read stays
    }

    // The stop sets the places back, which the world finds wait for: no failure, or they would stay off for every later world.
    [Fact]
    public async Task World_finds_that_wait_for_the_places_at_the_stop_do_not_fail()
    {
        _world.Hold = "queries";
        var ready = WorldFinds.WhenReady(TimeSpan.FromMinutes(1));

        StopDuring("queries");

        Assert.False(await ready.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        Assert.Equal(WorldIndexState.NotStarted, WorldFinds.State);
        Phase(ServerPhase.Idle);
        Assert.True(await WorldFinds.WhenReady(TimeSpan.FromSeconds(60)), string.Join("; ", WorldIndex.Problems));
    }

    [Fact]
    public async Task World_finds_left_behind_by_the_stop_change_nothing_of_the_next_ones()
    {
        Assert.True(WorldIndex.Wait(bosses: true, TimeSpan.FromSeconds(60)));
        _world.Hold = "chunk 2";
        _ = WorldFinds.State;
        Assert.True(_world.Reading.Wait(TimeSpan.FromSeconds(60)));
        var left = PlacedIndex.Current;

        ServerStops();   // the read does not come back within the stop's wait
        Phase(ServerPhase.Running);
        Assert.True(await WorldFinds.WhenReady(TimeSpan.FromSeconds(60)), string.Join("; ", WorldIndex.Problems));
        _world.Go.Release();
        Thread.Sleep(200);
        Assert.NotSame(left, PlacedIndex.Current);
        Assert.Equal([0, 1], left.Chunks.Keys.Order());
        Assert.Equal(WorldIndexState.Ready, WorldFinds.State);
        Assert.Empty(WorldIndex.Problems);
    }
}
