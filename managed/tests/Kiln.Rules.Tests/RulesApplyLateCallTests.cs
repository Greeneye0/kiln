// SPDX-License-Identifier: MIT
// R3c: Rules.Apply read its caller raw and subscribed the set's end with a raw Retiring +=. Code of a mod that already
// unloaded (its own thread, a timer or an await that resumed after it) left a set on the tick thread that its unload never
// ended, and with no mod on its thread applied the set as Kiln's own, with no end. Now a late Apply applies nothing and
// answers a set that has already ended; Kiln's own sets (Creative, NoClip, Unlimited Flight, rule zones) apply as before.
//
// Each runs in fresh Kiln assemblies (a collectible load context), as this project's other harness tests do: a KilnHarness
// in the test's own context leaves the kit's backend in Backend.Current for the rest of the run, where it answers "not the
// tick thread" to every later test that has no harness (in some orders 64 Creative tests failed).
extern alias rulesapi;
using System.Reflection;
using System.Runtime.Loader;
using Kiln.TestKit;
using Xunit;

namespace Kiln.Rules.Tests;

public sealed class RulesApplyLateCallTests
{
    private sealed class StartupContext() : AssemblyLoadContext(isCollectible: true)
    {
        protected override Assembly? Load(AssemblyName name) => name.Name!.StartsWith("Kiln.", StringComparison.Ordinal)
            ? LoadFromAssemblyPath(Path.Combine(Path.GetDirectoryName(typeof(RulesApplyLateCallTests).Assembly.Location)!, name.Name + ".dll"))
            : null;
    }

    private static void Isolated(string scenario)
    {
        var context = new StartupContext();
        try
        {
            context.LoadFromAssemblyPath(typeof(RulesApplyLateCallTests).Assembly.Location)
                .GetType(typeof(RulesApplyLateCallScenario).FullName!)!
                .GetMethod(scenario)!.Invoke(null, null);
        }
        catch (TargetInvocationException e) { Assert.Fail(e.InnerException!.ToString()); }
        finally { context.Unload(); }
    }

    [Fact]
    public void A_late_rule_set_applies_nothing_and_answers_an_ended_set() =>
        Isolated(nameof(RulesApplyLateCallScenario.LateRuleSet));

    [Fact]
    public void A_late_protected_teleport_starts_nothing_and_answers_a_refused_trip() =>
        Isolated(nameof(RulesApplyLateCallScenario.LateProtectedTeleport));

    [Fact]
    public void A_boot_authors_rule_set_and_trip_after_its_OnBoot_do_nothing() =>
        Isolated(nameof(RulesApplyLateCallScenario.BootAuthorAfterOnBoot));
}

// The scenarios, run in a StartupContext of their own (above).
public static class RulesApplyLateCallScenario
{
    public static void LateRuleSet()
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

    // ProtectedTeleport.To read its caller raw: code of a mod that already unloaded started a trip on the tick (its protection
    // then ended at once in 1.0, refused with a reason about the player's rules), and with no mod on the tick started one as
    // Kiln's own. Now it starts nothing and answers a trip that has ended, Refused, "the mod has unloaded", before the tick
    // check: no throw, no set, no trip.
    public static void LateProtectedTeleport()
    {
        using var k = new KilnHarness();
        var player = k.Players.Join("LateTrip");
        k.Step();
        var old = HostAccess.CreateContext(new ModInfo("late-trip", "late-trip", "1.0.0", Path.GetTempPath()), 0x7203, Path.GetTempPath());
        var trips = new System.Collections.Concurrent.ConcurrentQueue<ProtectedTrip>();
        var state = () => (rulesapi::Kiln.Rules.Active.Count, ProtectedTeleport.Of(player.Entity) is null);
        k.Run(() => LateCalls.LateCall(old, () => trips.Enqueue(ProtectedTeleport.To(player.Entity, new WorldPosition(10, 20, 30))), state));
        Assert.Equal(3, trips.Count);
        Assert.All(trips, t =>
        {
            Assert.Equal(ProtectedTripPhase.Ended, t.Phase);
            Assert.True(t.Completion.IsCompletedSuccessfully);
            Assert.Equal((ProtectedTeleportOutcome.Refused, "the mod has unloaded"), (t.Completion.Result.Outcome, t.Completion.Result.Reason));
            Assert.NotEqual(0u, t.Id);
            // the rest of the trip is inert too: nothing was read (no start, nothing moved), and there is nothing to cancel
            Assert.Equal((default(WorldPosition), default(WorldPosition), false), (t.Start, t.Completion.Result.Position, t.Recovering));
            Assert.False(k.Run(t.Cancel));
        });
        Assert.Equal(2, trips.Count(t => t.Owner == "late-trip"));
        Assert.Equal(1, trips.Count(t => t.Owner == ""));
        Assert.Equal((0, true), k.Run(state));
    }

    // A boot-time author's code after its OnBoot (a handler it left, on the tick) is late too: in 33.23 its Apply and To
    // acted; now they answer the ended set and the refused trip, with no throw and nothing left on its context.
    public static void BootAuthorAfterOnBoot()
    {
        using var k = new KilnHarness();
        var player = k.Players.Join("BootRules");
        k.Step();
        var boot = HostAccess.CreateContext(new ModInfo("boot-rules", "boot-rules", "1.0.0", Path.GetTempPath()), 0x7204, Path.GetTempPath());
        boot.EndBoot();
        var (set, trip) = k.Run(() =>
        {
            var outer = ModContext.CurrentMod;
            ModContext.CurrentMod = boot;
            try
            {
                return (rulesapi::Kiln.Rules.Apply(player.Entity, new PlayerRules { NoGlider = true }),
                        ProtectedTeleport.To(player.Entity, new WorldPosition(10, 20, 30)));
            }
            finally { ModContext.CurrentMod = outer; }
        });
        Assert.False(set.Active);
        Assert.Equal("boot-rules", set.Owner);
        Assert.Equal((ProtectedTeleportOutcome.Refused, "the mod has unloaded"), (trip.Completion.Result.Outcome, trip.Completion.Result.Reason));
        Assert.Equal(0, k.Run(() => rulesapi::Kiln.Rules.Active.Count));
        Assert.Null(ProtectedTeleport.Of(player.Entity));
        Assert.Equal(0, boot.RetiringHandlers);
    }
}
