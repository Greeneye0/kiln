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
}
