// SPDX-License-Identifier: MIT
// Late calls into Kiln.Build (Kiln 1.0): code of a mod that already unloaded must not edit the world, and it must not
// revert or place again what the next load of the same mod id did.
extern alias kbuild;
using System.Runtime.CompilerServices;
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace TerrainTests;

// Its OnUnload runs what a test sets: a live mod's cleanup. (The harness loads the mod from a copy of this assembly, so the
// test hands it over through AppContext.)
public sealed class LateBuildFixture : Mod
{
    internal const string Cleanup = "late-build-fixture.unload";
    public override void OnUnload() => (AppContext.GetData(Cleanup) as Action)?.Invoke();
}

[Collection(nameof(BuildGuardTests))]
public sealed class BuildLateCallTests
{
    // OnTick and the mod's own thread: these members are tick-only, so the dead instance on a worker gets 33.23's tick throw.
    private const LateCallShapes Shapes = LateCallShapes.OnTick | LateCallShapes.NullUnderFlow;
    private static ulong _owner = 0x7200;

    private static ModContext NewMod(string id) =>
        HostAccess.CreateContext(new ModInfo(id, id, "1.0.0", Path.GetTempPath()), _owner++, Path.GetTempPath());

    private static string World() =>
        $"{FakeBuildTable.Get(Own.Min)} {FakeBuildTable.Get(Later.Min)} {FakeBuildTable.LastPlaced} {Build.History().Count} " +
        $"{Build.RedoHistory().Count} {Build.HistoryDepth("kiln").Entries}";

    // The line the dead instance's own call logs (it runs first, and Kiln logs once per member): not the own-thread one.
    private static void AssertRetiredLine(KilnHarness kit, string call) =>
        Assert.True(kit.HasLog(call + " was called after the mod unloaded, so it did nothing. Kiln was still running"), kit.DumpLogs());

    private static void Done(Task<UndoResult?> undo)
    {
        Assert.True(undo.IsCompletedSuccessfully, undo.Exception?.ToString());
        Assert.Null(undo.Result);
    }

    private static readonly CellBox Big = new(64, 104, 64, 16, 16, 32);  // 8192 cells: several ticks at 2048 a tick
    private static readonly CellBox Own = new(96, 104, 64, 1, 1, 1);
    private static readonly CellBox Later = new(100, 104, 64, 1, 1, 1);
    private static readonly Guid Stool = new("7a1c0b1e-0000-4000-8000-000000000001");

    private static KilnHarness Start()
    {
        FakeBuildTable.Use();
        var kit = new KilnHarness();
        kit.Step(2);
        FakeBuildTable.Reset();
        kit.Run(() => Build.ConfigureJobs(new BuildJobSettings { CellsPerTick = 2048, MinimumTicksPerSecond = 0 }));
        return kit;
    }

    private static void Reset(KilnHarness kit) => kit.Run(() => Build.ConfigureJobs(new BuildJobSettings()));

    // Kiln running the code of an instance that unloaded: it is the thread's mod and the flow.
    private static T AsRetired<T>(ModContext old, Func<T> call)
    {
        var outer = ModContext.CurrentMod;
        var flow = ModAttribution.Enter(old);
        ModContext.CurrentMod = old;
        try { return call(); }
        finally
        {
            ModContext.CurrentMod = outer;
            ModAttribution.Restore(flow);
        }
    }

    private static Schematic Outpost() => new(1, 1, 1, [Voxel.Of(2)],
        [new(Stool, "Stool", new(.5f, .25f, .5f), System.Numerics.Quaternion.Identity, 71)], anchor: new(0, 0, 0));

    [Fact]
    public async Task A_retired_instance_that_places_once_after_its_reload_places_nothing_twice()
    {
        using var kit = Start();
        var first = kit.Load<TerrainFixture>(new ModManifest("late-placeonce"));
        kit.Step(2);
        var old = first.Context;
        var next = kit.Reload(first, checkCollected: false);
        var at = kit.Run(() => Build.CenterOf(Own.Min));
        var before = FakeBuildTable.LastPlaced.Value;

        await kit.Run(() => AsRetired(old, () => Build.PlaceOnce("outpost", Outpost(), at)));
        await kit.As(next, () => Build.PlaceOnce("outpost", Outpost(), at));

        Assert.Equal(1u, FakeBuildTable.LastPlaced.Value - before);
        Reset(kit);
    }

    [Fact]
    public void An_undo_of_an_unloaded_mod_still_queued_leaves_the_next_loads_edit()
    {
        using var kit = Start();
        var mod = kit.Load<TerrainFixture>(new ModManifest("late-undo"));
        kit.Step(2);
        kit.As(mod, () => Build.Write(Own, [Voxel.Of(3)]));
        kit.Run(() => Build.Write(Big, Enumerable.Repeat(Voxel.Of(3), 8192).ToArray(), new() { Actor = new EntityId(95100) }));
        var busy = kit.Run(() => Build.Undo("player:95100"));  // takes several ticks
        var queued = kit.As(mod, () => Build.Undo());          // waits for its turn
        Assert.False(busy.IsCompleted);

        var next = kit.Reload(mod, checkCollected: false);
        kit.As(next, () => Build.Write(Later, [Voxel.Of(7)]));
        kit.StepUntil(() => busy.IsCompleted, 40);
        kit.Step(3);

        Assert.Equal(Voxel.Of(7), FakeBuildTable.Get(Later.Min));
        Reset(kit);
    }

    [Fact]
    public async Task An_undo_of_an_unloaded_mod_after_its_reload_leaves_the_next_loads_edit()
    {
        using var kit = Start();
        var first = kit.Load<TerrainFixture>(new ModManifest("late-undo-after"));
        kit.Step(2);
        var old = first.Context;
        var next = kit.Reload(first, checkCollected: false);
        kit.As(next, () => Build.Write(Later, [Voxel.Of(7)]));

        await kit.Run(() => AsRetired(old, () => Build.Undo()));

        Assert.Equal(Voxel.Of(7), FakeBuildTable.Get(Later.Min));
        Reset(kit);
    }

    [Fact]
    public void A_late_transaction_takes_no_edit()
    {
        using var kit = Start();
        var mod = NewMod("late-tx");
        kit.Run(() => LateCalls.LateCall(mod, () =>
        {
            using var tx = Build.BeginTransaction();
            if (ModContext.CurrentMod is null) return;  // its own thread: Build.Write is tick-only, as in 33.23
            Assert.True(Build.Write(Own, [Voxel.Of(3)], tx.Options).Refused);
        }, World, Shapes));
        Reset(kit);
    }

    [Fact]
    public void A_late_job_is_done_before_it_starts_and_edits_nothing()
    {
        using var kit = Start();
        var mod = NewMod("late-job");
        var asked = 0;
        var before = kit.Run(World);
        kit.Run(() => LateCalls.LateCall(mod, () =>
        {
            var job = Build.StartJob(Own, (_, _) => { asked++; return Voxel.Of(3); });
            Assert.True(job.Completed.IsCompletedSuccessfully);
            Assert.True(job.Completed.Result.Canceled);
            job.Hold().Dispose();
            job.Cancel();
        }, World, Shapes));
        kit.Step(5);
        Assert.Equal((before, 0), (kit.Run(World), asked));
        Reset(kit);
    }

    [Fact]
    public void A_late_patch_job_leaves_the_set_for_another()
    {
        FakeBuildTable.Use();
        FakeBuildTable.PatchRows(true);
        try
        {
            using var kit = Start();
            kit.Capabilities.Override("build.read", true);
            kit.Capabilities.Override("build.write", true);
            var mod = NewMod("late-patch");
            var set = kit.Run(() => new BuildPatchSet(Build.Grid!));
            set.Add(Own.Min, Voxel.Of(3));
            kit.Run(() => LateCalls.LateCall(mod, () =>
            {
                var late = Build.StartPatchJob(set);
                Assert.True(late.Completed.IsCompletedSuccessfully);
                Assert.True(late.Completed.Result.Canceled);
            }, World, Shapes));
            var job = kit.Run(() => Build.StartPatchJob(set));
            kit.StepUntil(() => job.Completed.IsCompleted, 20);
            Assert.Equal(Voxel.Of(3), FakeBuildTable.Get(Own.Min));
            Reset(kit);
        }
        finally { FakeBuildTable.PatchRows(false); }
    }

    [Fact]
    public void A_late_hold_keeps_no_job_open()
    {
        using var kit = Start();
        var mod = NewMod("late-hold");
        var job = kit.Run(() =>
        {
            var started = Build.StartJob(Own, (_, _) => Voxel.Of(3));
            LateCalls.LateCall(mod, () => started.Hold(), Shapes);
            return started;
        });
        kit.StepUntil(() => job.Completed.IsCompleted, 20);
        Assert.True(job.Completed.Result.Succeeded);
        AssertRetiredLine(kit, "late-hold: BuildJob.Hold");
        Reset(kit);
    }

    [Fact]
    public void Late_history_calls_change_nothing()
    {
        using var kit = Start();
        var mod = NewMod("late-history");
        kit.Run(() => Build.Write(Own, [Voxel.Of(3)]));
        kit.Run(() => Build.Write(Later, [Voxel.Of(7)]));
        kit.Run(() => Build.Undo());  // something to redo
        var id = Build.History("kiln")[0].Id;
        kit.Run(() => LateCalls.LateCall(mod, () =>
        {
            Done(Build.Undo("*"));
            Done(Build.UndoEntry(id));
            Done(Build.Redo("*"));
            Build.ConfigureHistory(new BuildHistoryDepth { Entries = 1 }, "kiln");
        }, World, Shapes));
        foreach (var api in (string[])["Undo", "UndoEntry", "Redo", "ConfigureHistory"]) AssertRetiredLine(kit, $"late-history: Build.{api}");
        Reset(kit);
    }

    [Fact]
    public void Late_placing_runs_no_edit_and_places_nothing()
    {
        using var kit = Start();
        var mod = NewMod("late-place");
        var ran = 0;
        var at = kit.Run(() => Build.CenterOf(Own.Min));
        kit.Run(() => LateCalls.LateCall(mod, () =>
        {
            var edit = Build.PlaceOnce("late-edit", () => { ran++; return Task.FromResult(true); });
            var paste = Build.PlaceOnce("late-paste", Outpost(), at);
            Assert.True(edit.IsCompletedSuccessfully && paste.IsCompletedSuccessfully);
            Assert.False(edit.Result.Ok || paste.Result.Ok);
        }, () => $"{World()} {ran}", Shapes));
        Reset(kit);
    }

    // The mod's own thread only: the test kit cannot switch build.structures on (no kiln.gamedata), so the dead instance on
    // the tick gets Require's throw, as in 33.23, before the late check.
    [Fact]
    public void Late_structure_calls_do_nothing()
    {
        using var kit = Start();
        var mod = NewMod("late-structure");
        kit.Run(() => LateCalls.LateCall(mod, () =>
        {
            Assert.Equal(StructureRefusal.ModUnloaded, Build.PlaceStructure("late-structure:tower").Result.Refusal);
            Assert.Empty(Build.RaiseStructureEvent("rain").Result);
            Assert.False(Build.ForgetStructure("late-structure:tower"));
        }, World, LateCallShapes.NullUnderFlow));
        Reset(kit);
    }

    // A reversal that stopped waits in history for the next run. Nothing of it keeps the mod that started it: neither its
    // load context (the kit's unload checks that) nor its retired context.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_stopped_reversal_that_nobody_finishes_does_not_keep_its_mod(bool redo)
    {
        using var kit = Start();
        var context = StopAndUnload(kit, redo);
        AssertCollected(context);
        Reset(kit);
    }

    internal static void AssertCollected(WeakReference context)
    {
        for (var i = 0; i < 20 && context.IsAlive; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        Assert.False(context.IsAlive, "history still holds the unloaded mod's context");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]  // the mod's handle and its task stay in this frame
    private static WeakReference StopAndUnload(KilnHarness kit, bool redo)
    {
        var mod = kit.Load<LateBuildFixture>(new ModManifest(redo ? "late-stopped-redo" : "late-stopped-undo"));
        kit.Step(2);
        kit.As(mod, () => Build.Write(Big, Enumerable.Repeat(Voxel.Of(3), 8192).ToArray()));
        if (redo)
        {
            var undone = kit.As(mod, () => Build.Undo());
            kit.StepUntil(() => undone.IsCompleted, 20);
        }
        var stopped = kit.As(mod, () => redo ? Build.Redo(null, TimeSpan.Zero) : Build.Undo(null, TimeSpan.Zero));
        FakeBuildTable.Loaded = false;
        kit.StepUntil(() => stopped.IsCompleted, 20);
        FakeBuildTable.Loaded = true;
        Assert.IsType<BuildException>(stopped.Exception!.InnerException);
        var context = new WeakReference(mod.Context);
        kit.Unload(mod);
        return context;
    }

    [Fact]
    public void An_undo_asked_from_OnUnload_is_the_mods_cleanup_and_runs_on_its_own_entries()
    {
        using var kit = Start();
        var mod = kit.Load<LateBuildFixture>(new ModManifest("late-cleanup"));
        kit.Step(2);
        kit.As(mod, () => Build.Write(Own, [Voxel.Of(3)]));
        kit.Run(() => Build.Write(Big, Enumerable.Repeat(Voxel.Of(3), 8192).ToArray(), new() { Actor = new EntityId(95101) }));
        var busy = kit.Run(() => Build.Undo("player:95101"));  // takes several ticks
        Task<UndoResult?>? cleanup = null;
        AppContext.SetData(LateBuildFixture.Cleanup, (Action)(() => cleanup = Build.Undo()));
        try
        {
            var next = kit.Reload(mod, checkCollected: false);
            AppContext.SetData(LateBuildFixture.Cleanup, null);
            kit.As(next, () => Build.Write(Later, [Voxel.Of(7)]));
            kit.StepUntil(() => busy.IsCompleted, 40);
            kit.Step(3);  // the cleanup's turn (its task's own continuation went to the unloaded mod's scheduler)
        }
        finally { AppContext.SetData(LateBuildFixture.Cleanup, null); }

        Assert.NotNull(cleanup);
        Assert.Equal(Voxel.Air, FakeBuildTable.Get(Own.Min));
        Assert.Equal(Voxel.Of(7), FakeBuildTable.Get(Later.Min));
        Reset(kit);
    }
}
