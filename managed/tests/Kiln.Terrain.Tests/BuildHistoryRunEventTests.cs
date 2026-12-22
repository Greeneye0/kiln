// SPDX-License-Identifier: MIT
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace TerrainTests;

// Since 1.0 each run of an undo or redo that wrote something posts one BuildEditEvent with that run's own box and counts,
// also a run that stopped partway. Actors 95400-95420; the water ones are WaterTests' (96341-96345).
[Collection(nameof(BuildGuardTests))]
public sealed class BuildHistoryRunEventTests
{
    private static readonly CellBox Big = new(64, 104, 64, 16, 16, 32);  // 8192 cells: four ticks at 2048

    private static KilnHarness Start()
    {
        FakeBuildTable.Use();
        var kiln = new KilnHarness();
        kiln.Step(2);
        FakeBuildTable.Reset();
        kiln.Run(() => Build.ConfigureJobs(new BuildJobSettings { CellsPerTick = 2048, MinimumTicksPerSecond = 0 }));
        return kiln;
    }

    private static void Fill(KilnHarness kiln, uint actor) =>
        kiln.Run(() => Build.Write(Big, Enumerable.Repeat(Voxel.Of(3), (int)Big.Count).ToArray(), new() { Actor = new(actor) }));

    private sealed record Heard(BuildEditEvent Event, bool InHistory, bool InRedo);

    // What a listener hears, and where it finds the entry then.
    private static IDisposable Listen(KilnHarness kiln, List<Heard> heard) => kiln.Run(() => Events.On<BuildEditEvent>(e =>
    {
        if (e.Kind is not (BuildEditKind.Undo or BuildEditKind.Redo)) return;
        heard.Add(new(e, Build.History().Any(h => h.Id == e.ReversedId), Build.RedoHistory().Any(h => h.Id == e.ReversedId)));
    }));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_run_that_stopped_says_what_it_wrote_and_the_next_only_the_rest(bool redo)
    {
        using var kiln = Start();
        using var zones = new TestZones();
        var actor = redo ? 95401u : 95400u;
        Fill(kiln, actor);
        var owner = $"player:{actor}";
        if (redo)
        {
            var undone = kiln.Run(() => Build.Undo(owner));
            kiln.StepUntil(() => undone.IsCompleted, 20);
        }
        var id = (redo ? Build.RedoHistory(owner) : Build.History(owner))[0].Id;
        var heard = new List<Heard>();
        using var listener = Listen(kiln, heard);
        var options = new BuildHistoryOptions { Actor = new(actor), RespectZones = true };
        Task<UndoResult?> Run() => kiln.Run(() => redo ? Build.RedoWith(owner, null, options) : Build.UndoWith(owner, null, options));

        var first = Run();
        kiln.Step();
        Assert.False(first.IsCompleted);
        zones.Add(5, new(0, 0, 0), new(200, 200, 200));
        kiln.StepUntil(() => first.IsCompleted, 5);
        Assert.Equal(BuildRefusal.Zone, first.Result!.Refusal);
        var stopped = Assert.Single(heard);
        Assert.Equal((redo ? BuildEditKind.Redo : BuildEditKind.Undo, id, 0L), (stopped.Event.Kind, stopped.Event.ReversedId, stopped.Event.JournalId));
        Assert.True(stopped.Event.Changed);
        Assert.Equal(first.Result.CellsRestored, stopped.Event.Result!.CellsChanged);
        Assert.InRange(stopped.Event.Result.CellsChanged, 1, 8191);
        Assert.Equal(stopped.Event.Result.CellsChanged, stopped.Event.Box.Count);
        // it stopped: the entry is still where it was
        Assert.Equal((!redo, redo), (stopped.InHistory, stopped.InRedo));

        zones.Clear();
        heard.Clear();
        var second = Run();
        kiln.StepUntil(() => second.IsCompleted, 20);
        Assert.True(second.Result!.Complete, second.Result.Reason);
        Assert.Equal(8192, second.Result.CellsRestored);  // the result is of both runs
        var finished = Assert.Single(heard);
        Assert.Equal(id, finished.Event.ReversedId);
        Assert.Equal(8192, finished.Event.Result!.CellsChanged + stopped.Event.Result.CellsChanged);
        Assert.False(BoxesMeet(finished.Event.Box, stopped.Event.Box));
        // it finished: the entry has gone over to the other list
        Assert.Equal((redo, !redo), (finished.InHistory, finished.InRedo));
        Reset(kiln);
    }

    private static bool BoxesMeet(CellBox a, CellBox b) =>
        a.X < b.X + b.SizeX && b.X < a.X + a.SizeX && a.Y < b.Y + b.SizeY && b.Y < a.Y + a.SizeY && a.Z < b.Z + b.SizeZ && b.Z < a.Z + a.SizeZ;

    [Fact]
    public async Task A_run_that_wrote_nothing_and_stopped_says_nothing()
    {
        using var kiln = Start();
        using var zones = new TestZones();
        Fill(kiln, 95402);
        zones.Add(5, new(0, 0, 0), new(200, 200, 200));
        var heard = new List<Heard>();
        using var listener = Listen(kiln, heard);
        var refused = (await kiln.Run(() => Build.UndoWith("player:95402", null, new() { Actor = new(95402), RespectZones = true })))!;
        Assert.Equal(BuildRefusal.Zone, refused.Refusal);
        Assert.Empty(heard);
        Reset(kiln);
    }

    [Fact]
    public void A_run_that_times_out_or_meets_a_server_stop_says_what_it_wrote()
    {
        using var kiln = Start();
        Fill(kiln, 95403);
        var heard = new List<Heard>();
        using var listener = Listen(kiln, heard);
        var undo = kiln.Run(() => Build.Undo("player:95403", TimeSpan.Zero));
        FakeBuildTable.Loaded = false;
        kiln.StepUntil(() => undo.IsCompleted, 10);
        FakeBuildTable.Loaded = true;
        Assert.IsType<BuildException>(undo.Exception!.InnerException);
        Assert.Equal(2048, Assert.Single(heard).Event.Result!.CellsChanged);
        heard.Clear();
        undo = kiln.Run(() => Build.Undo("player:95403"));
        Assert.False(undo.IsCompleted);
        kiln.Run(() => Build.ConfigureJobs(new BuildJobSettings()));
        kiln.Stop();
        Assert.True(undo.IsFaulted);
        Assert.InRange(Assert.Single(heard).Event.Result!.CellsChanged, 1, 6143);
    }

    [Fact]
    public async Task An_undo_of_cells_alone_counts_as_a_change()
    {
        using var kiln = Start();
        var box = Big with { SizeZ = 1 };
        kiln.Run(() => Build.Write(box, Enumerable.Repeat(Voxel.Of(3), 256).ToArray(), new() { Actor = new(95404) }));
        var heard = new List<Heard>();
        using var listener = Listen(kiln, heard);
        await kiln.Run(() => Build.Undo("player:95404"));
        var e = Assert.Single(heard).Event;
        Assert.True(e.Changed);
        Assert.Equal((256L, box, box), (e.Result!.CellsChanged, e.Result.Box, e.Box));
        Reset(kiln);
    }

    private static void Reset(KilnHarness kiln) => kiln.Run(() => Build.ConfigureJobs(new BuildJobSettings()));
}

public sealed partial class WaterTests
{
    private static IDisposable Listen(KilnHarness kiln, List<BuildEditEvent> heard) => kiln.Run(() => Events.On<BuildEditEvent>(e =>
    {
        if (e.Kind is BuildEditKind.Undo or BuildEditKind.Redo) heard.Add(e);
    }));

    [Fact]
    public async Task An_undo_whose_mod_unloads_while_it_waits_for_water_says_what_it_wrote()
    {
        using var kiln = Start(out var f);
        var mod = kiln.Load<TerrainFixture>(new ModManifest("run-event-unload"));
        kiln.Step(2);
        await kiln.As(mod, () => Water.Fill(Box));
        var heard = new List<BuildEditEvent>();
        using var listener = Listen(kiln, heard);
        f.SampleRefusal = BottomStalls;
        f.WaitTask = new TaskCompletionSource().Task;
        var undo = kiln.As(mod, () => Build.Undo());
        Assert.False(undo.IsCompleted);
        Assert.Empty(heard);
        kiln.Unload(mod, checkCollected: false);
        var e = Assert.Single(heard);
        Assert.Equal((BuildEditKind.Undo, "run-event-unload", Box with { Y = Box.Y + 1, SizeY = 1 }), (e.Kind, e.Origin, e.Box));
        Assert.True(e.Changed);
        Assert.Null(e.Result);  // no cells
        f.SampleRefusal = null; f.WaitTask = null; heard.Clear();
        var next = await kiln.Run(() => Build.Undo("run-event-unload"));
        Assert.True(next!.Complete, next.Reason);
        Assert.Equal(Box with { SizeY = 1 }, Assert.Single(heard).Box);
    }

    [Fact]
    public async Task An_undo_that_waits_for_water_when_the_server_stops_says_what_it_wrote()
    {
        using var kiln = Start(out var f);
        await kiln.Run(() => Water.Fill(Box, new() { Actor = new(96341) }));
        var heard = new List<BuildEditEvent>();
        using var listener = Listen(kiln, heard);
        f.SampleRefusal = BottomStalls;
        var wait = new TaskCompletionSource();
        f.WaitTask = wait.Task;
        var undo = kiln.Run(() => Build.Undo("player:96341"));
        Assert.False(undo.IsCompleted);
        kiln.Stop();
        Assert.Equal(Box with { Y = Box.Y + 1, SizeY = 1 }, Assert.Single(heard).Box);
        wait.SetResult();
        await Assert.ThrowsAsync<BuildException>(() => undo);
        Assert.Single(heard);
    }

    // A redo that had begun, then a run of it that has written nothing when an edit of the owner drops it from redo.
    [Fact]
    public async Task A_run_of_a_dropped_redo_that_wrote_nothing_says_nothing()
    {
        using var kiln = Start(out var f);
        const string owner = "player:96342";
        await kiln.Run(() => Water.Fill(Box, new() { Actor = new(96342) }));
        await kiln.Run(() => Build.Undo(owner));
        using CancellationTokenSource first = new(), second = new();
        f.WaterWriting = first.Cancel;
        var begun = (await kiln.Run(() => Build.RedoWith(owner, null, new() { CancellationToken = first.Token })))!;
        Assert.Equal((BuildRefusal.Canceled, 1.0), (begun.Refusal, begun.WaterRestored));
        f.WaterWriting = null;
        var heard = new List<BuildEditEvent>();
        using var listener = Listen(kiln, heard);
        f.SampleRefusal = _ => "FrameBudget";
        var wait = new TaskCompletionSource();
        f.WaitTask = wait.Task;
        var redo = kiln.Run(() => Build.RedoWith(owner, null, new() { CancellationToken = second.Token }));
        Assert.False(redo.IsCompleted);
        kiln.Run(() => Build.Write(new CellBox(96, 104, 64, 1, 1, 1), [Voxel.Of(2)], new() { Actor = new(96342) }));
        second.Cancel();
        wait.SetResult();
        Assert.Equal(BuildRefusal.Canceled, (await redo)!.Refusal);
        Assert.Empty(heard);
        Assert.Empty(Build.RedoHistory(owner));
        Assert.Equal(2, Build.History(owner).Count);  // the edit, and what the first run had put back
    }
}
