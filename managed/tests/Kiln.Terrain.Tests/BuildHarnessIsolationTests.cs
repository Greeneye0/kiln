// SPDX-License-Identifier: MIT
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace TerrainTests;

// Build.ConfigureJobs is process-wide and outlived the harness that made the call. A test that ended on a small budget
// (BuildJobGroupingTests, BuildJobsTests and WaterTests set 2 cells a tick) slowed every undo, redo and job of the tests
// after it, and which tests those were followed from xunit's test order, which hashes the test assembly's path: the same
// build passed here and timed out on win1 (BuildPatchTests' undo tests, "still false after 40 steps"). A new harness
// starts at the default budget, whatever the last one left.
[Collection(nameof(BuildGuardTests))]
public sealed class BuildHarnessIsolationTests : IDisposable
{
    private const int B = FakeBuildTable.Block;

    public void Dispose() => FakeBuildTable.PatchRows(false);

    // A harness of its own that ends on the tiny budget, as the tests that set one do (they never put the default back).
    private static void LeaveTinyBudget()
    {
        FakeBuildTable.Use();
        using var left = new KilnHarness();
        left.Step(2);
        left.Run(() => Build.ConfigureJobs(new BuildJobSettings { CellsPerTick = 2, MinimumTicksPerSecond = 0 }));
        Assert.Equal(2, Build.JobSettings.CellsPerTick);
    }

    [Fact]
    public void A_new_harness_starts_at_the_default_job_budget_whatever_the_last_one_left()
    {
        LeaveTinyBudget();
        FakeBuildTable.Use();
        using var kiln = new KilnHarness();
        Assert.Equal(new BuildJobSettings(), Build.JobSettings);
    }

    [Fact]
    public void An_undo_in_the_next_test_is_not_paced_by_the_budget_the_last_test_left()
    {
        LeaveTinyBudget();
        FakeBuildTable.Use();
        FakeBuildTable.PatchRows(false);
        using var kiln = new KilnHarness();
        kiln.Capabilities.Override("build.read", true);
        kiln.Capabilities.Override("build.write", true);
        kiln.Step(2);
        FakeBuildTable.Reset();  // as every Build test starts, and nothing sets the budget after it
        const string owner = "player:96100";
        var box = new CellBox(8 * B, 13 * B, 8 * B, B, B, B);  // one engine block: 512 cells, 256 ticks at 2 cells a tick
        kiln.Run(() => Build.Write(box, Enumerable.Repeat(Voxel.Of(6), B * B * B).ToArray(), new BuildOptions { Actor = new EntityId(96100) }));
        Assert.Single(Build.History(owner));
        var undo = kiln.Run(() => Build.Undo(owner));
        kiln.StepUntil(() => undo.IsCompleted, 40);  // the same bound as BuildPatchTests' undo helper
        Assert.True(undo.Result!.Complete);
        Assert.All(kiln.Run(() => Build.Read(box)), v => Assert.Equal(Voxel.Air, v));
    }
}
