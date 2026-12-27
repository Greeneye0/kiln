// SPDX-License-Identifier: MIT
// PadTriggers on the test kit (1.0.0, issue 401): a test sets the effect that the game requests
// (KilnHarness.Input.SetGameTrigger). The kit has no triggers, so a mod can't start an effect.
using Xunit;

namespace Kiln.TestKit.Tests;

public sealed class PadTriggersKitTests
{
    [Fact]
    public void The_games_effect_reaches_a_mod()
    {
        using var kiln = new KilnHarness();
        kiln.Step();
        kiln.Input.SetGameTrigger(GameTriggerEffect.BowCharging);
        var got = new List<GameTriggerChange>();
        var sub = kiln.Run(() => PadTriggers.OnGameEffect(got.Add));
        kiln.Input.SetGameTrigger(GameTriggerEffect.BowCharging);  // the same effect: the new subscriber still gets its first call
        Assert.Equal(GameTriggerEffect.BowCharging, Assert.Single(got).Effect);
        kiln.Input.SetGameTrigger(GameTriggerEffect.BowFire);
        kiln.Input.SetGameTrigger(GameTriggerEffect.BowFire, enabled: false);
        Assert.Equal([(GameTriggerEffect.BowFire, true), (GameTriggerEffect.BowFire, false)], got.Skip(1).Select(c => (c.Effect, c.Enabled)));
        Assert.DoesNotContain(got, c => c.Gap);
        sub.Dispose();
        kiln.Input.SetGameTrigger(GameTriggerEffect.None);
        Assert.Equal(3, got.Count);
    }

    [Fact]
    public void World_change_releases_the_request_and_keeps_the_setting()
    {
        using var kiln = new KilnHarness();
        kiln.Step();
        var got = new List<GameTriggerChange>();
        using var sub = kiln.Run(() => PadTriggers.OnGameEffect(got.Add));
        kiln.Input.SetGameTrigger(GameTriggerEffect.BowCharging, enabled: false);
        kiln.Input.WorldChange();
        Assert.Equal((GameTriggerEffect.None, false), (got[^1].Effect, got[^1].Enabled));
        int count = got.Count;
        kiln.Input.WorldChange();
        Assert.Equal(count, got.Count);  // no second release of the same request
    }

    [Fact]
    public void A_mod_can_not_start_an_effect()
    {
        using var kiln = new KilnHarness();
        Assert.False(kiln.Run(() => PadTriggers.Set(0, PadTrigger.R2, PadTriggerEffect.Resistance(0, 1), TimeSpan.Zero)).IsValid);
        Assert.False(kiln.Run(() => PadTriggers.State()).Available);
    }
}
