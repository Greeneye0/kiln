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
