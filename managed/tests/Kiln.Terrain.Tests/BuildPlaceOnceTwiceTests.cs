// SPDX-License-Identifier: MIT
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace TerrainTests;

// PlaceOnce read its record, waited for the edit (a paste waits for tiles over several ticks) and wrote the record only
// after it: a second call with the key meanwhile (a player-joined handler, two players joining) placed it again.
[Collection(nameof(BuildGuardTests))]
public sealed class BuildPlaceOnceTwiceTests
{
    [Fact]
    public void An_edit_cannot_wait_for_its_own_placement_through_another_key()
    {
        FakeBuildTable.Use();
        using var kit = new KilnHarness();
        kit.Step(2);
        FakeBuildTable.Reset();
        var mod = kit.Load<TerrainFixture>(new ModManifest("placeonce-nested"));
        kit.Step(2);
        PlaceOnceResult? nested = null;
        var first = kit.As(mod, () => Build.PlaceOnce("camp", async () =>
        {
            var second = await Build.PlaceOnce("gate", async () =>
            {
                nested = await Build.PlaceOnce("camp", () => Task.FromResult(true));
                return true;
            });
            return second.Placed;
        }));
        kit.Step(5);
        Assert.True(first.IsCompleted);
        Assert.True(first.Result.Placed);
        Assert.False(nested!.Ok);
        Assert.NotEmpty(nested.Reason!);
    }

    [Fact]
    public void Two_edits_that_ask_for_each_others_key_both_finish()
    {
        FakeBuildTable.Use();
        using var kit = new KilnHarness();
        kit.Step(2);
        FakeBuildTable.Reset();
        var mod = kit.Load<TerrainFixture>(new ModManifest("placeonce-cross"));
        kit.Step(2);
        var go = new TaskCompletionSource<bool>();
        PlaceOnceResult? gateFromCamp = null, campFromGate = null;
        var camp = kit.As(mod, () => Build.PlaceOnce("camp", async () =>
        {
            await go.Task;
            gateFromCamp = await Build.PlaceOnce("gate", () => Task.FromResult(true));
            return true;
        }));
        var gate = kit.As(mod, () => Build.PlaceOnce("gate", async () =>
        {
            await go.Task;
            campFromGate = await Build.PlaceOnce("camp", () => Task.FromResult(true));
            return true;
        }));
        go.SetResult(true);
        kit.StepUntil(() => camp.IsCompleted && gate.IsCompleted, 40);
        Assert.True(camp.Result.Placed);
        Assert.True(gate.Result.Placed);
        Assert.False(gateFromCamp!.Ok && campFromGate!.Ok);
    }

    [Fact]
    public void An_unload_finishes_both_calls_even_when_the_edit_never_answers()
    {
        FakeBuildTable.Use();
        using var kit = new KilnHarness();
        kit.Step(2);
        FakeBuildTable.Reset();
        var mod = kit.Load<TerrainFixture>(new ModManifest("placeonce-unload"));
        kit.Step(2);
        var slow = new TaskCompletionSource<bool>();
        var first = kit.As(mod, () => Build.PlaceOnce("camp", () => slow.Task));
        var second = kit.As(mod, () => Build.PlaceOnce("camp", () => Task.FromResult(true)));
        kit.Unload(mod, checkCollected: false);
        Assert.True(first.IsCompleted && second.IsCompleted);
        Assert.False(first.Result.Ok);
        Assert.False(second.Result.Ok);
    }

    [Fact]
    public void Stopping_answers_both_calls_and_a_late_success_cannot_record_or_place_again()
    {
        FakeBuildTable.Use();
        using var kit = new KilnHarness();
        kit.Step(2);
        FakeBuildTable.Reset();
        var mod = kit.Load<TerrainFixture>(new ModManifest("placeonce-stop"));
        kit.Step(2);
        var slow = new TaskCompletionSource<bool>();
        var first = kit.As(mod, () => Build.PlaceOnce("camp", () => slow.Task));
        var second = kit.As(mod, () => Build.PlaceOnce("camp", () => Task.FromResult(true)));
        kit.Run(() => Events.Post(new ServerStoppingEvent(kit.CurrentStep, "SIGINT")));
        Assert.True(first.IsCompleted && second.IsCompleted);
        Assert.False(first.Result.Ok);
        Assert.False(second.Result.Ok);
        slow.SetResult(true);
        kit.Step(5);
        Assert.False(kit.As(mod, () => Build.WasPlaced("camp")));
    }

    [Fact]
    public void A_busy_key_times_out_only_the_waiter_and_keeps_the_first_edit_exclusive()
    {
        FakeBuildTable.Use();
        using var kit = new KilnHarness();
        kit.Step(2);
        FakeBuildTable.Reset();
        var mod = kit.Load<TerrainFixture>(new ModManifest("placeonce-busy"));
        kit.Step(2);
        var slow = new TaskCompletionSource<bool>();
        var first = kit.As(mod, () => Build.PlaceOnce("camp", () => slow.Task));
        var limit = Build.PlaceOnceBusyLimitMs;
        Assert.Equal(300_000, limit);
        try
        {
            Build.PlaceOnceBusyLimitMs = 0;
            for (var i = 0; i < 2; i++)
            {
                var second = kit.As(mod, () => Build.PlaceOnce("camp", () => Task.FromResult(true)));
                Assert.True(second.IsCompleted);
                Assert.Contains("still running", second.Result.Error);
                Assert.False(first.IsCompleted);
            }
        }
        finally { Build.PlaceOnceBusyLimitMs = limit; }
        slow.SetResult(true);
        kit.StepUntil(() => first.IsCompleted, 40);
        Assert.True(first.Result.Placed);
    }

    [Fact]
    public void A_waiter_can_place_after_a_failed_edit()
    {
        FakeBuildTable.Use();
        using var kit = new KilnHarness();
        kit.Step(2);
        FakeBuildTable.Reset();
        var mod = kit.Load<TerrainFixture>(new ModManifest("placeonce-failure"));
        kit.Step(2);
        var slow = new TaskCompletionSource<bool>();
        var first = kit.As(mod, () => Build.PlaceOnce("camp", () => slow.Task));
        var second = kit.As(mod, () => Build.PlaceOnce("camp", () => Task.FromResult(true)));
        slow.SetResult(false);
        kit.StepUntil(() => first.IsCompleted && second.IsCompleted, 40);
        Assert.False(first.Result.Ok);
        Assert.True(second.Result.Placed);
    }

    [Fact]
    public void A_second_call_while_the_first_still_places_waits_and_places_nothing()
    {
        FakeBuildTable.Use();
        using var kit = new KilnHarness();
        kit.Step(2);
        FakeBuildTable.Reset();
        var mod = kit.Load<TerrainFixture>(new ModManifest("placeonce-twice"));
        kit.Step(2);
        var ran = 0;
        var slow = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Func<Task<bool>> edit = () => { ran++; return slow.Task; };

        var first = kit.As(mod, () => Build.PlaceOnce("camp", edit));
        kit.Step(3);
        var second = kit.As(mod, () => Build.PlaceOnce("camp", edit));
        kit.Step(3);
        slow.SetResult(true);
        kit.StepUntil(() => first.IsCompleted && second.IsCompleted, 40);

        Assert.Equal(1, ran);
        Assert.True(first.Result.Placed);
        Assert.False(second.Result.Placed);
        Assert.True(second.Result.AlreadyPlaced);
    }

    [Fact]
    public void A_nested_placement_does_not_wait_on_itself()
    {
        FakeBuildTable.Use();
        using var kit = new KilnHarness();
        kit.Step(2);
        FakeBuildTable.Reset();
        var mod = kit.Load<TerrainFixture>(new ModManifest("placeonce-nested"));
        kit.Step(2);
        var ran = 0;
        var first = kit.As(mod, () => Build.PlaceOnce("camp", async () =>
        {
            ran++;
            var nested = await Build.PlaceOnce("camp", () => { ran++; return Task.FromResult(true); });
            return !nested.Placed;
        }));
        kit.StepUntil(() => first.IsCompleted, 40);
        Assert.True(first.Result.Placed);
        Assert.Equal(1, ran);
    }

    [Fact]
    public void A_pending_edit_and_its_waiter_cannot_commit_in_the_next_world()
    {
        FakeBuildTable.Use();
        using var kit = new KilnHarness();
        kit.Step(2);
        FakeBuildTable.Reset();
        var mod = kit.Load<TerrainFixture>(new ModManifest("placeonce-world"));
        kit.Step(2);
        var slow = new TaskCompletionSource<bool>();
        var ran = 0;
        Func<Task<bool>> edit = () => { ran++; return slow.Task; };
        var first = kit.As(mod, () => Build.PlaceOnce("camp", edit));
        var second = kit.As(mod, () => Build.PlaceOnce("camp", edit));
        kit.Step(2);
        Lifecycle.Phase = ServerPhase.Booting;
        Lifecycle.Phase = ServerPhase.Running;
        slow.SetResult(true);
        kit.StepUntil(() => first.IsCompleted && second.IsCompleted, 60);
        Assert.False(first.Result.Ok);
        Assert.False(second.Result.Ok);
        Assert.False(kit.As(mod, () => Build.WasPlaced("camp")));
        Assert.Equal(1, ran);
    }
}
