// SPDX-License-Identifier: MIT
// The terrain blast's warm-up (TerrainWarmup): the core runs once against a world that does nothing, only when an
// installed mod calls Terrain.Damage.
using Kiln;
using Xunit;

namespace Kiln.AbilitiesTests;

public sealed class TerrainWarmupTests
{
    [Fact]
    public async Task TheRehearsalGoesThroughEveryStepOfABlast()
    {
        var rehearsal = TerrainWarmup.Rehearse();
        Assert.True(rehearsal.IsCompletedSuccessfully);  // nothing of a game to wait for
        var result = await rehearsal;
        Assert.True(result.Confirmed, result.Reason);
    }

    [Fact]
    public async Task ItRunsOnceAndOnlyWhenAModDamagesTerrain()
    {
        try
        {
            FirstUse.TerrainDamage = false;
            TerrainWarmup.StartIfExpected();
            Assert.Null(TerrainWarmup.Started);
            await TerrainWarmup.Warm();  // every method it compiles can be: nothing throws
            FirstUse.TerrainDamage = true;
            TerrainWarmup.StartIfExpected();
            var started = TerrainWarmup.Started;
            Assert.NotNull(started);
            await started;
            TerrainWarmup.StartIfExpected();
            Assert.Same(started, TerrainWarmup.Started);
        }
        finally
        {
            FirstUse.TerrainDamage = false;
            TerrainWarmup.Started = null;
        }
    }
}
