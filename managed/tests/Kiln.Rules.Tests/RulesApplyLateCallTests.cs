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

    internal static void Isolated(string scenario, Type? scenarios = null)
    {
        var context = new StartupContext();
        try
        {
            context.LoadFromAssemblyPath(typeof(RulesApplyLateCallTests).Assembly.Location)
                .GetType((scenarios ?? typeof(RulesApplyLateCallScenario)).FullName!)!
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
    public void The_retired_instances_rule_set_and_trip_get_33_23s_checks_and_then_do_nothing() =>
        Isolated(nameof(RulesApplyLateCallScenario.RetiredInstanceChecks));

    [Fact]
    public void A_boot_authors_rule_set_and_trip_after_its_OnBoot_do_nothing() =>
        Isolated(nameof(RulesApplyLateCallScenario.BootAuthorAfterOnBoot));

    [Fact]
    public void NoClip_and_creative_mode_are_not_turned_on_for_a_mod_that_already_unloaded() =>
        Isolated(nameof(RulesApplyLateCallScenario.LateNoClipAndCreative));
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
        var answers = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var state = () => rulesapi::Kiln.Rules.Active.Count;
        void Answer(Func<rulesapi::Kiln.RuleSet> apply)
        {
            try { var s = apply(); answers.Enqueue($"{s.Active} {s.Owner}"); }
            catch (InvalidOperationException e) when (e.Message.Contains("must run on the tick thread", StringComparison.Ordinal)) { answers.Enqueue("tick"); }
        }
        k.Run(() =>
        {
            LateCalls.LateCall(old, () => Answer(() => rulesapi::Kiln.Rules.Apply(player.Entity, new PlayerRules { NoGlider = true })), state);
            LateCalls.LateCall(old, () => Answer(() => rulesapi::Kiln.Rules.Apply(RuleScope.ForPlayer(player.Entity),
                new PlayerRules { NoFallDamage = true }, TimeSpan.FromMinutes(1), "late")), state);
        });
        // the retired instance on the tick: an ended set of the gone mod; on a worker: 0.2.0-dev.33.23's tick assertion (R6,
        // rule (b)); a thread of the gone mod with no mod on it: an ended set, no owner
        Assert.Equal(["False late-rules", "tick", "False ", "False late-rules", "tick", "False "], answers);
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
    // check: no throw, no set, no trip. The retired instance's own call on the tick gets 33.23's checks first, so where the
    // capability is off (as in this harness) it throws 33.23's KilnUnavailableException (R6, rule (b)).
    public static void LateProtectedTeleport()
    {
        using var k = new KilnHarness();
        var player = k.Players.Join("LateTrip");
        k.Step();
        var old = HostAccess.CreateContext(new ModInfo("late-trip", "late-trip", "1.0.0", Path.GetTempPath()), 0x7203, Path.GetTempPath());
        var trips = new System.Collections.Concurrent.ConcurrentQueue<ProtectedTrip>();
        var ticks = 0;
        var unavailable = 0;
        var available = k.Run(() => ProtectedTeleport.Available);
        var state = () => (rulesapi::Kiln.Rules.Active.Count, ProtectedTeleport.Of(player.Entity) is null);
        k.Run(() => LateCalls.LateCall(old, () =>
        {
            try { trips.Enqueue(ProtectedTeleport.To(player.Entity, new WorldPosition(10, 20, 30))); }
            catch (InvalidOperationException e) when (e.Message.Contains("must run on the tick thread", StringComparison.Ordinal)) { Interlocked.Increment(ref ticks); }
            catch (KilnUnavailableException e) when (e.Capability == ProtectedTeleport.Capability) { Interlocked.Increment(ref unavailable); }
        }, state));
        Assert.Equal(1, ticks);  // the retired instance on a worker: 0.2.0-dev.33.23's tick assertion (R6, rule (b))
        Assert.Equal(available ? (2, 0) : (1, 1), (trips.Count, unavailable));  // the retired instance on the tick: 33.23's checks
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
        Assert.Equal(available ? 1 : 0, trips.Count(t => t.Owner == "late-trip"));
        Assert.Equal(1, trips.Count(t => t.Owner == ""));
        Assert.Equal((0, true), k.Run(state));
    }

    // R6 (DECISIONS "Late calls R6", rule (b); For R6 B17, B18, C20): code Kiln runs for a mod as it unloads (the retired
    // instance on the tick) gets Apply's and To's 0.2.0-dev.33.23 checks and their throws (a value out of range, a target
    // outside the world, the capability), then applies and starts nothing, logged once: 33.23 applied a set, and started a
    // trip whose protection was a set, that nothing removed.
    public static void RetiredInstanceChecks()
    {
        using var k = new KilnHarness();
        var player = k.Players.Join("RetiredRules");
        k.Step();
        var old = HostAccess.CreateContext(new ModInfo("retired-rules", "retired-rules", "1.0.0", Path.GetTempPath()), 0x7205, Path.GetTempPath());
        var thrown = new List<string>();
        var answers = new List<string>();
        var state = () => (rulesapi::Kiln.Rules.Active.Count, ProtectedTeleport.Of(player.Entity) is null);
        var available = k.Run(() => ProtectedTeleport.Available);
        k.Run(() => LateCalls.LateCall(old, () =>
        {
            try { rulesapi::Kiln.Rules.Apply(player.Entity, new PlayerRules { DigDamage = -1 }); }
            catch (ArgumentException e) { thrown.Add(e.Message); }
            try { ProtectedTeleport.To(player.Entity, new WorldPosition(double.NaN, 0, 0)); }
            catch (ArgumentException e) { thrown.Add(e.Message); }
            var set = rulesapi::Kiln.Rules.Apply(player.Entity, new PlayerRules { NoGlider = true });
            answers.Add($"{set.Active} {set.Owner}");
            try { answers.Add(ProtectedTeleport.To(player.Entity, new WorldPosition(10, 20, 30)).Completion.Result.Reason ?? ""); }
            catch (KilnUnavailableException e) { answers.Add(e.Capability); }
        }, state, LateCallShapes.OnTick));
        Assert.Equal(2, thrown.Count);
        Assert.Contains("digDamage: -1 is not a multiplier", thrown[0]);
        Assert.Contains("is not finite or is outside the world", thrown[1]);
        Assert.Equal(["False retired-rules", available ? "the mod has unloaded" : ProtectedTeleport.Capability], answers);
        Assert.Equal((0, true), k.Run(state));
    }

    // NoClip.Set, NoClip.SetQuietly and Creative.Set turn on a set of Kiln's own, whoever asked. Asked by a mod that already
    // unloaded (its own unload code, a boot author after its OnBoot, a thread of it) they turn nothing on and say so: Ok
    // false, a reason, a message, the late line. Turning off is a clean-up and still acts, and a live mod's call is as before.
    public static void LateNoClipAndCreative()
    {
        using var k = new KilnHarness();
        File.WriteAllText(Path.Combine(k.ConfigDirectory, "rules.json"), """{ "allowNoClip": true }""");
        k.Capabilities.Override(NoClip.Capability, true);
        var ada = k.Players.Join("Ada", rights: PlayerPermissions.KickBan);
        k.Step();
        // the synthetic native rules and hosting-client tables of the Unlimited Flight tests
        var environment = typeof(UnlimitedFlightScenario).GetNestedType("Environment", BindingFlags.NonPublic)!;
        using var env = (IDisposable)Activator.CreateInstance(environment, [ada.Entity, uint.MaxValue, ClientState.Hosting])!;
        k.Run(() => RulesRuntime.TrackCharacter(ada.Entity, true));
        var state = () => (rulesapi::Kiln.Rules.Active.Count, Creative.IsOn(ada.Entity), ada.Chat.Count);
        (string Name, string Reason, Func<bool, IKilnResult> Set)[] calls =
        [
            ("NoClip.Set", "unloaded", on => NoClip.Set(ada.Entity, on)),
            ("NoClip.SetQuietly", "unloaded", on => NoClip.SetQuietly(ada.Entity, on)),
            ("Creative.Set", "Creative mode stays as it is for Ada: the mod that asked has unloaded.", on => Creative.Set(ada.Entity, on)),
        ];
        var boot = HostAccess.CreateContext(new ModInfo("boot-switch", "boot-switch", "1.0.0", Path.GetTempPath()), 0x7206, Path.GetTempPath());
        boot.EndBoot();
        foreach (var (name, reason, set) in calls)
        {
            var answers = new System.Collections.Concurrent.ConcurrentQueue<IKilnResult>();
            var ticks = 0;
            void On()
            {
                try { answers.Enqueue(set(true)); }
                catch (InvalidOperationException e) when (e.Message.Contains("must run on the tick thread", StringComparison.Ordinal)) { Interlocked.Increment(ref ticks); }
            }
            var old = HostAccess.CreateContext(new ModInfo("late-switch", "late-switch", "1.0.0", Path.GetTempPath()), 0x7207, Path.GetTempPath());
            k.Run(() => LateCalls.LateCall(old, On, state));
            k.Run(() => As(boot, () => { On(); return 0; }));
            // the retired instance on a worker keeps 0.2.0-dev.33.23's tick assertion; the other three shapes answer
            Assert.Equal((3, 1), (answers.Count, ticks));
            Assert.All(answers, a => Assert.Equal((false, reason), (a.Ok, a.Reason)));
            Assert.All(answers.OfType<NoClipResult>(), a => Assert.Equal((false, "the mod that asked has unloaded"), (a.On, a.Message.Split(": ")[1].TrimEnd('.'))));
            Assert.All(answers.OfType<CreativeResult>(), a => Assert.False(a.On));
            Assert.Equal((0, false), k.Run(() => (rulesapi::Kiln.Rules.Active.Count, Creative.IsOn(ada.Entity))));

            // a live mod turns it on, and its unload code still turns it off
            var live = HostAccess.CreateContext(new ModInfo("live-switch", "live-switch", "1.0.0", Path.GetTempPath()), 0x7208, Path.GetTempPath());
            var on = k.Run(() => As(live, () => set(true)));
            Assert.True(on.Ok, name + ": " + on.Reason);
            Assert.Equal(1, k.Run(() => rulesapi::Kiln.Rules.Active.Count));
            live.Retire();
            Assert.Equal(1, k.Run(() => rulesapi::Kiln.Rules.Active.Count));  // Kiln's own: it outlives the mod
            // while it is on, NoClip's answer says it is
            if (name != "Creative.Set") Assert.True(((NoClipResult)k.Run(() => As(live, () => set(true)))).On);
            Assert.True(k.Run(() => As(live, () => set(false))).Ok);
            Assert.Equal(0, k.Run(() => rulesapi::Kiln.Rules.Active.Count));
        }

        static T As<T>(ModContext mod, Func<T> call)
        {
            var outer = ModContext.CurrentMod;
            ModContext.CurrentMod = mod;
            try { return call(); }
            finally { ModContext.CurrentMod = outer; }
        }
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
