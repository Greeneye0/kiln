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
    public void A_call_waiting_in_the_menu_can_place_when_the_first_world_starts()
    {
        FakeBuildTable.Use();
        using var kit = new KilnHarness(new KilnHarnessOptions { WaitForWorldRunning = true });
        kit.Step(2);
        FakeBuildTable.Reset();
        var mod = kit.Load<TerrainFixture>(new ModManifest("placeonce-start"));
        kit.Step(2);
        Lifecycle.Phase = ServerPhase.Idle;
        var request = kit.As(mod, () => Build.PlaceOnce("camp", () => Task.FromResult(true)));
        Assert.False(request.IsCompleted);
        Lifecycle.Phase = ServerPhase.Booting;
        kit.ReportWorldRunning();
        kit.Step(3);
        Assert.True(request.IsCompleted);
        Assert.True(request.Result.Placed, request.Result.Error);
    }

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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void An_unload_or_stop_finishes_both_calls_even_when_the_edit_never_answers(bool stop)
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
        if (stop) kit.Stop();
        else kit.Unload(mod, checkCollected: false);
        Assert.True(first.IsCompleted && second.IsCompleted);
        Assert.False(first.Result.Ok);
        Assert.False(second.Result.Ok);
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
}
