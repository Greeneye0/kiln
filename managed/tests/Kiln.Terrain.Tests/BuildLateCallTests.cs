// SPDX-License-Identifier: MIT
// Late calls into Kiln.Build (Kiln 1.0): code of a mod that already unloaded must not edit the world, and it must not
// revert or place again what the next load of the same mod id did.
extern alias kbuild;
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace TerrainTests;

[Collection(nameof(BuildGuardTests))]
public sealed class BuildLateCallTests
{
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
    public void PROBE_a_place_once_edit_the_unload_cut_off_is_run_again()
    {
        using var kit = Start();
        var mod = kit.Load<TerrainFixture>(new ModManifest("probe-cut"));
        kit.Step(2);
        var before = FakeBuildTable.LastPlaced.Value;
        var at = kit.Run(() => Build.CenterOf(Own.Min));
        async Task<bool> Edit(ModContext m)
        {
            Build.PlaceProp(Stool, at);
            await m.Scheduler.NextTick();
            return true;
        }
        var c1 = mod.Context;
        _ = kit.As(mod, () => Build.PlaceOnce("cut", () => Edit(c1)));
        var next = kit.Reload(mod, checkCollected: false);
        var c2 = next.Context;
        var again = kit.As(next, () => Build.PlaceOnce("cut", () => Edit(c2)));
        kit.StepUntil(() => again.IsCompleted, 10);
        Assert.Equal(2u, FakeBuildTable.LastPlaced.Value - before);
        Reset(kit);
    }
}
