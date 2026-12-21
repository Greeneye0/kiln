// SPDX-License-Identifier: MIT
// R3c: Rules.Apply read its caller raw and subscribed the set's end with a raw Retiring +=. Code of a mod that already
// unloaded (its own thread, a timer or an await that resumed after it) left a set on the tick thread that its unload never
// ended, and with no mod on its thread applied the set as Kiln's own, with no end. Now a late Apply applies nothing and
// answers a set that has already ended; Kiln's own sets (Creative, NoClip, Unlimited Flight, rule zones) apply as before.
extern alias rulesapi;
using Kiln.TestKit;
using Xunit;

namespace Kiln.Rules.Tests;

public sealed class RulesApplyLateCallTests
{
    [Fact]
    public void A_late_rule_set_applies_nothing_and_answers_an_ended_set()
    {
        using var k = new KilnHarness();
        var player = k.Players.Join("LateRules");
        k.Step();
        var old = HostAccess.CreateContext(new ModInfo("late-rules", "late-rules", "1.0.0", Path.GetTempPath()), 0x7202, Path.GetTempPath());
        var answers = new System.Collections.Concurrent.ConcurrentQueue<rulesapi::Kiln.RuleSet>();
        var state = () => rulesapi::Kiln.Rules.Active.Count;
        k.Run(() =>
        {
            LateCalls.LateCall(old, () => answers.Enqueue(rulesapi::Kiln.Rules.Apply(player.Entity, new PlayerRules { NoGlider = true })), state);
            LateCalls.LateCall(old, () => answers.Enqueue(rulesapi::Kiln.Rules.Apply(RuleScope.ForPlayer(player.Entity),
                new PlayerRules { NoFallDamage = true }, TimeSpan.FromMinutes(1), "late")), state);
        });
        Assert.Equal(6, answers.Count);
        Assert.All(answers, s => Assert.False(s.Active));
        Assert.Equal(4, answers.Count(s => s.Owner == "late-rules"));  // the shapes whose thread names the gone mod
        Assert.Equal(2, answers.Count(s => s.Owner == ""));            // a thread of it with no mod on it
        Assert.Equal(0, k.Run(state));

        // Kiln's own set (no mod on the thread, as a rule zone's) still applies and ends as before
        var own = k.Run(() => rulesapi::Kiln.Rules.Apply(player.Entity, new PlayerRules { NoGlider = true }, label: "kiln-own"));
        Assert.True(own.Active);
        Assert.Equal("kiln", own.Owner);
        k.Run(own.Dispose);
        Assert.False(own.Active);
    }
}
