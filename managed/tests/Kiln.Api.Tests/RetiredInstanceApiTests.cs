// SPDX-License-Identifier: MIT
// R6 (DECISIONS 12-21 1:53 PM, "the retired instance keeps its 33.23 throw everywhere", and 4:01 PM rule (b)): Kiln.Api's
// own members that R1-R3 moved behind ModContext.TryCaller give the retired instance's own call (Kiln running the mod's code
// as it unloads, the instance on the thread) 0.2.0-dev.33.23's checks and their throws again, and then do nothing, logged
// once; the late shapes (its own thread, a timer, an await, a boot author after OnBoot) keep the "did nothing" answer.
// GameEvents.Post's shapes: GameEventLookupTests; GameSystems.SetEnabled past its checks: ReflectedSafetyTests.
using Kiln.TestKit;
using Xunit;

namespace Kiln.Api.Tests;

public sealed class RetiredInstanceApiTests : KilnTest
{
    // C7: GameSystems.SetEnabled reached its name and service checks for the retired instance (33.23 GameTypes.cs:587-596:
    // the tick check, then Find ?? ArgumentException, then "kiln.types is not running"). With no kiln.types here, Find finds
    // nothing, so the name check throws first, as it did in 33.23.
    [Fact]
    public void GameSystems_SetEnabled_throws_33_23s_name_check_for_the_retired_instance_and_does_nothing_late()
    {
        var live = NewMod("switcher");
        Assert.Equal("no system named 'fall_damage_infliction'",
            Assert.Throws<ArgumentException>(() => As(live, () => GameSystems.SetEnabled("fall_damage_infliction", false))).Message);
        var old = NewMod("old-switcher");
        old.Retire();
        // the retired instance on the tick and on a worker (this fake's every thread is the tick thread)
        LateCalls.LateCall(old, () => GameSystems.SetEnabled("fall_damage_infliction", false),
            LateCallShapes.OnTick | LateCallShapes.DeadOnWorker, refused: static e => e is ArgumentException { Message: "no system named 'fall_damage_infliction'" });
        Assert.Throws<ArgumentException>(() => As(old, () => GameSystems.SetEnabled("fall_damage_infliction", false)));
        Assert.Equal(0, As(old, GameSystems.TurnAllOn));
        Assert.True(Backend.Logged("old-switcher: GameSystems.TurnAllOn was called after the mod unloaded, so it did nothing"));
        // its own thread, a timer, an await: nothing, no throw, logged once
        LateCalls.LateCall(old, () => GameSystems.SetEnabled("fall_damage_infliction", false), LateCallShapes.NullUnderFlow, refused: static _ => false);
        LateCalls.LateCall(old, () => Assert.Equal(0, GameSystems.TurnAllOn()), LateCallShapes.NullUnderFlow, refused: static _ => false);
        Assert.True(Backend.Logged("old-switcher: GameSystems.SetEnabled was called after the mod unloaded, so it did nothing"));
        // a boot author's code after its OnBoot: late as well
        var boot = NewMod("boot-switcher");
        boot.EndBoot();
        As(boot, () => GameSystems.SetEnabled("fall_damage_infliction", false));
        Assert.True(Backend.Logged("boot-switcher: GameSystems.SetEnabled was called after its OnBoot returned, so it did nothing"));
    }
}
