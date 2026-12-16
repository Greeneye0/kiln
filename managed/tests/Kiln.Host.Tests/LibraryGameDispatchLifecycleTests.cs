// SPDX-License-Identifier: MIT
#pragma warning disable KILNX031, KILNX035, KILNX036
using Kiln.Registry;
using Xunit;

namespace Kiln.Host.Tests;

public sealed class LibraryGameDispatchLifecycleTests : LibraryGameDispatchHarness
{
    private const string HarvestId = "orchard:api.harvest";

    [Fact]
    public void DisposingLinksPromotesEarlierOverrideSkipsRemovedHooksAndBlocksNestedCalls()
    {
        Plan(
            GamePackage("orchard", provides: [
                new("api.harvest"),
                new("api.note", Effect: "query"),
            ]),
            GamePackage("alpha", uses: [
                new("orchard", "api.harvest"),
                new("orchard", "api.note", Effect: "query"),
            ]),
            GamePackage("beta", uses: [new("orchard", "api.harvest")]));

        var harvestKey = GameKey<uint, uint>(HarvestId);
        var noteKey = GameKey<uint, uint>("orchard:api.note");
        LibraryGameSource<uint, uint> source = default;
        LibraryBinding<uint, uint> noteBind = default;
        LibrarySubscription? betaBefore = null, betaOverride = null, alphaBefore = null;
        LibraryResult<uint> nestedAfterSelfDispose = default;
        var trace = new List<string>();

        Stage("orchard", api =>
        {
            source = api.Define(harvestKey, req => LibraryAnswer<uint>.Accept(req));
            api.Define(noteKey, req => LibraryAnswer<uint>.Accept(req + 100u));
        });

        Stage("alpha", api =>
        {
            noteBind = api.Bind(noteKey);
            alphaBefore = api.Before(harvestKey, req =>
            {
                trace.Add($"alphaB:{req}");
                // Dispose betaBefore before it runs; dispose self and try nested call!
                betaBefore!.Dispose();
                alphaBefore!.Dispose();
                nestedAfterSelfDispose = noteBind.TryCall(api.World, req);
                return LibraryGameChange<uint, uint>.Edit(req + 1u);
            }, priority: 50);
            api.Override(harvestKey, (req, _) => { trace.Add($"alphaOv:{req}"); return LibraryAnswer<uint>.Accept(req + 10u); });
        });

        Stage("beta", api =>
        {
            betaBefore = api.Before(harvestKey, req =>
            {
                trace.Add($"betaB-skipped:{req}");
                return LibraryGameChange<uint, uint>.Pass();
            }, priority: 10);
            betaOverride = api.Override(harvestKey, (req, _) => { trace.Add($"betaOv:{req}"); return LibraryAnswer<uint>.Accept(req + 20u); });
        });

        Publish();

        // First dispatch: alphaBefore runs, disposes betaBefore (so betaBefore is skipped) and self-disposes (nested call -> StaleGeneration),
        // betaOverride is still live winner.
        Step("orchard", api => Assert.Equal(26u, source.Dispatch(api.World, 5u).Value));
        Assert.Equal(["alphaB:5", "betaOv:6"], trace);
        Assert.Equal(LibraryStatus.StaleGeneration, nestedAfterSelfDispose.Status);
        Assert.Equal(LibraryOutcome.NeverEntered, nestedAfterSelfDispose.Outcome);
        Assert.Equal(LibraryStatus.StaleGeneration, alphaBefore!.Status);
        Assert.Equal(LibraryStatus.StaleGeneration, betaBefore!.Status);

        // Dispose betaOverride (repeated dispose must be harmless) -> alphaOverride now wins!
        betaOverride!.Dispose();
        betaOverride.Dispose();
        trace.Clear();
        Step("orchard", api => Assert.Equal(15u, source.Dispatch(api.World, 5u).Value));
        Assert.Equal(["alphaOv:5"], trace);

        // Runtime subscription added during a tick takes effect on the NEXT dispatch
        LibrarySubscription? runtimeObs = null;
        var obsValues = new List<uint>();
        Step("beta", api =>
        {
            runtimeObs = api.Observe(harvestKey, (_, reply) => obsValues.Add(reply));
            Assert.Equal(LibraryStatus.Success, runtimeObs.Status);
        });
        Step("orchard", api => Assert.Equal(15u, source.Dispatch(api.World, 5u).Value));
        Assert.Equal([15u], obsValues);
        runtimeObs!.Dispose();
        Step("orchard", api => Assert.Equal(15u, source.Dispatch(api.World, 5u).Value));
        Assert.Single(obsValues);
        Assert.Empty(Faults);
    }

    [Fact]
    public void RollbackOfActivationSetInvalidatesHandlesAndLeavesCatalogClean()
    {
        const string rbHarvest = "orchardrb:api.harvest";
        const string rbOther = "healthyrb:api.other";
        Plan(
            GamePackage("orchardrb", provides: [new("api.harvest")]),
            GamePackage("brokenrb", uses: [new("orchardrb", "api.harvest")]),
            GamePackage("healthyrb", provides: [new("api.other")]));

        var harvestKey = GameKey<uint, uint>(rbHarvest);
        var otherKey = GameKey<uint, uint>(rbOther);
        LibraryGameSource<uint, uint> escapedSource = default;
        LibraryBinding<uint, uint> escapedBind = default;
        LibrarySubscription? escapedSub = null;

        Stage("orchardrb", api => escapedSource = api.Define(harvestKey, req => LibraryAnswer<uint>.Accept(req)));
        var healthy = Stage("healthyrb", api => api.Define(otherKey, req => LibraryAnswer<uint>.Accept(req)));

        // Staged but not yet published: must not appear in catalog snapshot yet!
        Assert.DoesNotContain(LibraryGameCatalog.Snapshot(), r => r.Id is rbHarvest or rbOther);

        Assert.Throws<InvalidOperationException>(() => Stage("brokenrb", api =>
        {
            escapedBind = api.Bind(harvestKey);
            escapedSub = api.Observe(harvestKey, (_, _) => { });
            throw new InvalidOperationException("consumer setup failed");
        }));

        var failed = Finish();
        Assert.Equal(["orchardrb", "brokenrb"], failed);
        Assert.True(healthy.Ready);
        Assert.True(Owner("orchardrb").Closing);
        Assert.Equal(LibraryStatus.StaleGeneration, escapedSource.Status);
        Assert.Equal(LibraryStatus.StaleGeneration, escapedBind.Status);
        Assert.Equal(LibraryStatus.StaleGeneration, escapedSub!.Status);

        // Catalog must not contain rolled-back orchardrb, and MUST expose committed healthyrb!
        Assert.DoesNotContain(LibraryGameCatalog.Snapshot(), r => r.Id == rbHarvest);
        Assert.Single(LibraryGameCatalog.Snapshot(), r => r.Id == rbOther && r.State == "resolved");
        Assert.Empty(Owner("orchardrb").SnapshotGameFunctions());
        Assert.Single(healthy.SnapshotGameFunctions(), r => r.Id == rbOther && r.State == "resolved");
    }

    [Fact]
    public void MissingOptionalProviderReturnsUnavailableOnBindAndAllHookPhases()
    {
        Plan(GamePackage("consumer", uses: [new("orchard", "api.harvest", Optional: true)]));
        var key = GameKey<uint, uint>(HarvestId);
        LibraryBinding<uint, uint> binding = default;
        LibrarySubscription? before = null, after = null, observe = null, over = null;

        Stage("consumer", api =>
        {
            binding = api.Bind(key);
            before = api.Before(key, _ => LibraryGameChange<uint, uint>.Pass());
            after = api.After(key, (_, _) => { });
            observe = api.Observe(key, (_, _) => { });
            over = api.Override(key, (req, orig) => orig.Invoke(req));
        });
        Publish();

        Assert.Equal(LibraryStatus.Unavailable, binding.Status);
        Assert.Equal(LibraryStatus.Unavailable, before!.Status);
        Assert.Equal(LibraryStatus.Unavailable, after!.Status);
        Assert.Equal(LibraryStatus.Unavailable, observe!.Status);
        Assert.Equal(LibraryStatus.Unavailable, over!.Status);
        Step("consumer", api => Assert.Equal(LibraryStatus.Unavailable, binding.TryCall(api.World, 1u).Status));
        Assert.Empty(Faults);
    }

    [Theory]
    [InlineData("before")]
    [InlineData("override")]
    [InlineData("original")]
    [InlineData("after")]
    [InlineData("observe")]
    public void WorldChangeMidDispatchStopsChainAndReturnsStaleUncertain(string where)
    {
        Plan(
            GamePackage("orchard", provides: [new("api.harvest")]),
            GamePackage("hooks", uses: [new("orchard", "api.harvest")]));

        var key = GameKey<uint, uint>(HarvestId);
        LibraryGameSource<uint, uint> source = default;
        var reachedAfter = false;
        var reachedObserve = false;
        var reachedOriginal = false;

        Stage("orchard", api => source = api.Define(key, req =>
        {
            reachedOriginal = true;
            if (where == "original") Runtime.WorldChanged(LibraryRole.Authority, 2, "world-b");
            return LibraryAnswer<uint>.Accept(req + 1u);
        }));

        Stage("hooks", api =>
        {
            api.Before(key, _ =>
            {
                if (where == "before") Runtime.WorldChanged(LibraryRole.Authority, 2, "world-b");
                return LibraryGameChange<uint, uint>.Pass();
            });
            api.Override(key, (req, orig) =>
            {
                if (where == "override")
                {
                    Runtime.WorldChanged(LibraryRole.Authority, 2, "world-b");
                    return LibraryAnswer<uint>.Accept(req + 2u);
                }
                return orig.Invoke(req);
            });
            api.After(key, (_, _) =>
            {
                reachedAfter = true;
                if (where == "after") Runtime.WorldChanged(LibraryRole.Authority, 2, "world-b");
            });
            api.Observe(key, (_, _) =>
            {
                reachedObserve = true;
                if (where == "observe") Runtime.WorldChanged(LibraryRole.Authority, 2, "world-b");
            });
        });

        Publish();

        LibraryWorld stale = default;
        LibraryResult<uint> res = default;
        Step("orchard", api =>
        {
            stale = api.World;
            res = source.Dispatch(stale, 5u);
        });

        Assert.Equal(LibraryStatus.StaleGeneration, res.Status);
        Assert.Equal(LibraryOutcome.Uncertain, res.Outcome);
        if (where == "before")
        {
            Assert.False(reachedOriginal);
            Assert.False(reachedAfter);
            Assert.False(reachedObserve);
        }
        if (where is "override" or "original")
        {
            Assert.False(reachedAfter);
            Assert.False(reachedObserve);
        }
        if (where == "after")
        {
            Assert.True(reachedAfter);
            Assert.False(reachedObserve);
        }

        // Old world token is NeverEntered; new world token succeeds!
        Step("orchard", api =>
        {
            var oldAttempt = source.Dispatch(stale, 5u);
            Assert.Equal(LibraryStatus.StaleGeneration, oldAttempt.Status);
            Assert.Equal(LibraryOutcome.NeverEntered, oldAttempt.Outcome);
        });
        Assert.Empty(Faults);
    }

    [Theory]
    [InlineData("provider-in-original")]
    [InlineData("hook-in-before")]
    [InlineData("provider-in-override")]
    public void ConcurrentCloseWaitsForActiveAdmissionsBlocksNewCallsAndDrainsCleanly(string mode)
    {
        Plan(
            GamePackage("orchard", provides: [new("api.harvest")]),
            GamePackage("consumer", uses: [new("orchard", "api.harvest")]),
            GamePackage("tail", uses: [new("orchard", "api.harvest")]));

        var key = GameKey<uint, uint>(HarvestId);
        LibraryBinding<uint, uint> binding = default;
        using var entered = new ManualResetEventSlim();
        using var closed = new ManualResetEventSlim();
        var timeout = TimeSpan.FromSeconds(5);
        var tailAfterRan = 0;

        var provider = Stage("orchard", api => api.Define(key, req =>
        {
            if (mode == "provider-in-original")
            {
                entered.Set();
                if (!closed.Wait(timeout)) throw new TimeoutException();
            }
            return LibraryAnswer<uint>.Accept(req + 1u);
        }));

        var consumer = Stage("consumer", api =>
        {
            binding = api.Bind(key);
            if (mode == "hook-in-before")
            {
                api.Before(key, _ =>
                {
                    entered.Set();
                    if (!closed.Wait(timeout)) throw new TimeoutException();
                    return LibraryGameChange<uint, uint>.Pass();
                });
            }
            if (mode == "provider-in-override")
            {
                api.Override(key, (req, _) =>
                {
                    entered.Set();
                    if (!closed.Wait(timeout)) throw new TimeoutException();
                    return LibraryAnswer<uint>.Accept(req + 5u);
                });
            }
        });

        var tail = Stage("tail", api => api.After(key, (_, _) => tailAfterRan++));
        Publish();

        string? barrier = null;
        LibraryStatus lateAttempt = default;
        var closer = new Thread(() =>
        {
            if (!entered.Wait(timeout)) return;
            var target = mode == "hook-in-before" ? consumer : provider;
            barrier = target.Close();
            lateAttempt = binding.TryCall(default, 1u).Status;
            closed.Set();
        });
        closer.Start();

        LibraryResult<uint> result = default;
        Step("consumer", api => result = binding.TryCall(api.World, 10u));
        Assert.True(closer.Join(timeout));

        Assert.NotNull(barrier);
        Assert.Contains("active admissions", barrier);
        Assert.Equal(LibraryStatus.StaleGeneration, lateAttempt);
        // After unwind, quiescence is reached: Close returns null and Inside == 0 for every participant and member
        Assert.Null((mode == "hook-in-before" ? consumer : provider).Close());
        Assert.Equal(0, provider.Inside);
        Assert.Equal(0, consumer.Inside);
        Assert.Equal(0, tail.Inside);
        // When provider closed mid-dispatch, tailAfter was NOT entered!
        if (mode != "hook-in-before")
        {
            Assert.Equal(0, tailAfterRan);
            Assert.Equal(LibraryStatus.StaleGeneration, result.Status);
            Assert.Equal(LibraryOutcome.Uncertain, result.Outcome);
        }
        Assert.Empty(Faults);
    }

    [Fact]
    public void CatalogSnapshotTracksStatesRepeatedSubscribersOverrideOrderFaultsUnloadAndDisable()
    {
        const string catHarvest = "orchardcat:api.harvest";
        const string catPrune = "orchardcat:api.prune";
        Plan(
            GamePackage("orchardcat", provides: [
                new("api.harvest", InputShape: BoundedU32(1, 100), OutputShape: BoundedU32(1, 100)),
                new("api.prune", Effect: "query"),
            ], version: "1.2.0"),
            GamePackage("mod-a", uses: [new("orchardcat", "api.harvest", InputShape: BoundedU32(1, 100), OutputShape: BoundedU32(1, 100))]),
            GamePackage("mod-b", uses: [new("orchardcat", "api.harvest", InputShape: BoundedU32(1, 100), OutputShape: BoundedU32(1, 100))]));

        var harvestKey = GameKey<uint, uint>(catHarvest);
        var pruneKey = GameKey<uint, uint>(catPrune);
        LibraryGameSource<uint, uint> harvestSource = default;
        LibrarySubscription? aBefore = null, aAfter = null, aOv = null, bOv = null;
        var shouldFail = false;

        var provider = Stage("orchardcat", api =>
        {
            harvestSource = api.Define(harvestKey, req =>
                shouldFail ? throw new InvalidOperationException("provider fault") : LibraryAnswer<uint>.Accept(req));
            api.Define(pruneKey, req => LibraryAnswer<uint>.Accept(req));
        });
        Stage("mod-a", _ => { });
        Stage("mod-b", _ => { });
        Assert.DoesNotContain(LibraryGameCatalog.Snapshot(), r => r.Owner == "orchardcat");
        Publish();

        // Initial published state via both host snapshot and LibraryGameCatalog.Snapshot(): resolved, no subscribers or overrides
        var initial = LibraryGameCatalog.Snapshot().Where(r => r.Owner == "orchardcat").ToArray();
        Assert.Equal(2, initial.Length);
        var h0 = Assert.Single(initial, r => r.Id == catHarvest);
        Assert.Equal("orchardcat", h0.Owner);
        Assert.Equal("1.0.0", h0.Version);
        Assert.Equal(LibraryRole.Authority, h0.Role);
        Assert.Equal(AllModes, h0.Modes);
        Assert.Equal("resolved", h0.State);
        Assert.Empty(h0.Subscribers);
        Assert.Empty(h0.Overrides);

        // Add hooks (mod-a registers twice + override, mod-b registers override later)
        Step("mod-a", api =>
        {
            aBefore = api.Before(harvestKey, _ => LibraryGameChange<uint, uint>.Pass());
            aAfter = api.After(harvestKey, (_, _) => { });
            aOv = api.Override(harvestKey, (req, orig) => orig.Invoke(req));
        });
        Step("mod-b", api =>
        {
            bOv = api.Override(harvestKey, (req, orig) => orig.Invoke(req));
        });

        var hooked = Assert.Single(LibraryGameCatalog.Snapshot(), r => r.Id == catHarvest);
        Assert.Equal("hooked", hooked.State);
        Assert.Equal(["mod-a", "mod-a", "mod-a", "mod-b"], hooked.Subscribers);
        Assert.Equal(["mod-a", "mod-b"], hooked.Overrides); // registration order, winner last

        // Dispose bOv -> mod-a is sole override
        bOv!.Dispose();
        var afterDispose = Assert.Single(LibraryGameCatalog.Snapshot(), r => r.Id == catHarvest);
        Assert.Equal("hooked", afterDispose.State);
        Assert.Equal(["mod-a", "mod-a", "mod-a"], afterDispose.Subscribers);
        Assert.Equal(["mod-a"], afterDispose.Overrides);

        // Dispose remaining hooks -> returns to resolved
        aBefore!.Dispose();
        aAfter!.Dispose();
        aOv!.Dispose();
        var backToResolved = Assert.Single(LibraryGameCatalog.Snapshot(), r => r.Id == catHarvest);
        Assert.Equal("resolved", backToResolved.State);
        Assert.Empty(backToResolved.Subscribers);
        Assert.Empty(backToResolved.Overrides);

        // Fault harvest provider -> harvest becomes "faulted", prune stays "resolved"
        shouldFail = true;
        Step("orchardcat", api => Assert.Equal(LibraryStatus.ProviderFault, harvestSource.Dispatch(api.World, 5u).Status));
        var afterFault = LibraryGameCatalog.Snapshot().Where(r => r.Owner == "orchardcat").ToArray();
        Assert.Equal("faulted", Assert.Single(afterFault, r => r.Id == catHarvest).State);
        Assert.Equal("resolved", Assert.Single(afterFault, r => r.Id == catPrune).State);

        // Disable hides snapshot immediately through LibraryGameCatalog too
        provider.Mod.Disabled = true;
        Assert.DoesNotContain(LibraryGameCatalog.Snapshot(), r => r.Owner == "orchardcat");
        provider.Mod.Disabled = false;
        Assert.Equal(2, LibraryGameCatalog.Snapshot().Count(r => r.Owner == "orchardcat"));

        // Close detaches completely
        Assert.Null(provider.Close());
        Assert.Empty(provider.SnapshotGameFunctions());
        Assert.DoesNotContain(LibraryGameCatalog.Snapshot(), r => r.Owner == "orchardcat");
    }

    [Fact]
    public void DiagnosticsReportCoversGameFunctionOrderAndPartialFailureWhenBindSurvivesDisabledHook()
    {
        Plan(
            GamePackage("orchard", provides: [new("api.harvest")]),
            GamePackage("mixed", uses: [new("orchard", "api.harvest")]));

        var key = GameKey<uint, uint>(HarvestId);
        LibraryBinding<uint, uint> binding = default;

        var provider = Stage("orchard", api => api.Define(key, req => LibraryAnswer<uint>.Accept(req + 1u)));
        var consumer = Stage("mixed", api =>
        {
            binding = api.Bind(key);
            api.After(key, (_, _) => throw new InvalidOperationException("after boom"));
        });
        Publish();

        Step("mixed", api => Assert.Equal(6u, binding.TryCall(api.World, 5u).Value));
        Assert.Single(Faults);

        var reports = LibraryRuntime.Reports(Runtime, [
            new ModRecord { Key = "orchard", Directory = "orchard", State = ModState.Loaded, Manifest = provider.Mod.Manifest, Mod = provider.Mod },
            new ModRecord { Key = "mixed", Directory = "mixed", State = ModState.Loaded, Manifest = consumer.Mod.Manifest, Mod = consumer.Mod },
        ], "0.2.64", "test", ManifestSide.Server);

        var providerFact = Assert.Single(reports["orchard"].Members, m => m.Id == HarvestId);
        Assert.Equal("gameFunction", providerFact.Kind);
        Assert.Equal("Ready", providerFact.Status);
        Assert.Equal(1, providerFact.Calls);
        Assert.Single(providerFact.Order, row => row.Owner == "mixed" && row.Status == nameof(LibraryStatus.ProviderFault));

        var consumerFact = Assert.Single(reports["mixed"].Members, m => m.Id == HarvestId);
        Assert.Equal("Ready", consumerFact.Status);
        Assert.True(consumerFact.PartialFailure);
        Assert.True(consumerFact.Warn);
    }

    [Theory]
    [InlineData("before-original-world-change")]
    [InlineData("before-original-provider-close")]
    [InlineData("inside-original-world-change")]
    [InlineData("inside-original-world-change-swallowed")]
    [InlineData("self-dispose-before-original")]
    public void OverrideLifecycleRefusalOrMidOriginalWorldChangeDoesNotFaultInnocentOverride(string scenario)
    {
        Plan(
            GamePackage("orchard", provides: [new("api.harvest")]),
            GamePackage("prior", uses: [new("orchard", "api.harvest")]),
            GamePackage("wrapper", uses: [new("orchard", "api.harvest")]));

        var key = GameKey<uint, uint>(HarvestId);
        LibraryGameSource<uint, uint> source = default;
        LibrarySubscription? wrapperSub = null;
        var originalCalls = 0;
        var wrapperRuns = 0;
        var sawAcceptedFromStaleOriginal = false;
        var trigger = true;

        var provider = Stage("orchard", api => source = api.Define(key, req =>
        {
            originalCalls++;
            if (trigger && scenario is "inside-original-world-change" or "inside-original-world-change-swallowed")
                Runtime.WorldChanged(LibraryRole.Authority, 2, "world-b");
            return LibraryAnswer<uint>.Accept(req + 10u);
        }));
        Stage("prior", api => api.Override(key, (req, _) => LibraryAnswer<uint>.Accept(req + 99u)));
        Stage("wrapper", api => wrapperSub = api.Override(key, (req, orig) =>
        {
            wrapperRuns++;
            if (trigger)
            {
                if (scenario == "before-original-world-change")
                    Runtime.WorldChanged(LibraryRole.Authority, 2, "world-b");
                else if (scenario == "before-original-provider-close")
                    provider.Close();
                else if (scenario == "self-dispose-before-original")
                    wrapperSub!.Dispose();
            }
            var ans = orig.Invoke(req);
            if (trigger && scenario is "inside-original-world-change" or "inside-original-world-change-swallowed" && ans.IsAccepted())
                sawAcceptedFromStaleOriginal = true;
            if (trigger && scenario == "inside-original-world-change-swallowed")
                return LibraryAnswer<uint>.Accept(77u);
            return ans;
        }));
        Publish();

        LibraryResult<uint> res = default;
        Step("orchard", api => res = source.Dispatch(api.World, 5u));

        Assert.Equal(LibraryStatus.StaleGeneration, res.Status);
        Assert.Equal(LibraryOutcome.Uncertain, res.Outcome);
        Assert.Empty(Faults);
        Assert.False(sawAcceptedFromStaleOriginal);

        if (scenario is "before-original-world-change" or "before-original-provider-close" or "self-dispose-before-original")
            Assert.Equal(0, originalCalls);
        else
            Assert.Equal(1, originalCalls);

        if (scenario is "before-original-world-change" or "inside-original-world-change" or "inside-original-world-change-swallowed")
        {
            Assert.Equal(LibrarySubscriptionState.Ready, wrapperSub!.Readiness.State);
            trigger = false;
            Step("orchard", api =>
            {
                var next = source.Dispatch(api.World, 5u);
                Assert.True(next.Succeeded);
                Assert.Equal(15u, next.Value);
            });
            Assert.Equal(2, wrapperRuns);
        }
    }

    [Fact]
    public void RuntimeGameFunctionSubscribeEnforcesRoleAndEffectPreservation()
    {
        Plan(ManifestSide.Both,
            GamePackage("orchard", provides: [
                new("api.harvest", Effect: "mutation", Client: false),
                new("api.inspect", Effect: "query", Client: false),
                new("hud.banner", Effect: "query", Client: true, Input: "u32", Output: "bool", Units: "bannerShown"),
            ], both: true),
            GamePackage("viewer", uses: [
                new("orchard", "api.harvest", Effect: "mutation", Client: false),
                new("orchard", "api.inspect", Effect: "query", Client: false),
                new("orchard", "hud.banner", Effect: "query", Client: true, Input: "u32", Output: "bool", Units: "bannerShown"),
            ], both: true));

        var harvestKey = GameKey<uint, uint>(HarvestId);
        var inspectKey = GameKey<uint, uint>("orchard:api.inspect");
        var bannerKey = GameKey<uint, bool>("orchard:hud.banner");
        LibraryBinding<uint, uint> callHarvest = default, callInspect = default;
        var inQueryStatuses = new List<LibraryStatus>();
        var inObserveStatuses = new List<LibraryStatus>();

        Stage("orchard", api =>
        {
            api.Define(harvestKey, req => LibraryAnswer<uint>.Accept(req + 1u));
            api.Define(inspectKey, req => LibraryAnswer<uint>.Accept(req + 2u));
            api.Define(bannerKey, req => LibraryAnswer<bool>.Accept(req > 0u));
        });
        Stage("viewer", api =>
        {
            callHarvest = api.Bind(harvestKey);
            callInspect = api.Bind(inspectKey);
            api.Before(inspectKey, _ =>
            {
                inQueryStatuses.Add(api.Before(harvestKey, _ => LibraryGameChange<uint, uint>.Pass()).Status);
                inQueryStatuses.Add(api.Override(harvestKey, (r, orig) => orig.Invoke(r)).Status);
                inQueryStatuses.Add(api.Observe(harvestKey, (_, _) => { }).Status);
                return LibraryGameChange<uint, uint>.Pass();
            });
            api.Observe(harvestKey, (_, _) =>
            {
                inObserveStatuses.Add(api.Before(harvestKey, _ => LibraryGameChange<uint, uint>.Pass()).Status);
                inObserveStatuses.Add(api.Override(harvestKey, (r, orig) => orig.Invoke(r)).Status);
                inObserveStatuses.Add(api.After(harvestKey, (_, _) => { }).Status);
            });
        });
        Publish();

        Runtime.WorldChanged(LibraryRole.Client, 1, "client-world");

        Step("viewer", api => Assert.Equal(7u, callInspect.TryCall(api.World, 5u).Value), LibraryRole.Authority);
        Assert.Equal([LibraryStatus.EffectViolation, LibraryStatus.EffectViolation, LibraryStatus.EffectViolation], inQueryStatuses);

        Step("viewer", api => Assert.Equal(6u, callHarvest.TryCall(api.World, 5u).Value), LibraryRole.Authority);
        Assert.Equal([LibraryStatus.EffectViolation, LibraryStatus.EffectViolation, LibraryStatus.EffectViolation], inObserveStatuses);

        // Wrong role runtime subscribe must be rejected in both directions
        Step("viewer", api =>
        {
            Assert.Equal(LibraryStatus.WrongRole, api.Override(bannerKey, (r, orig) => orig.Invoke(r)).Status);
            using (new LibraryExecution.Observation())
                Assert.Equal(LibraryStatus.WrongThread, api.Observe(harvestKey, (_, _) => { }).Status);
        }, LibraryRole.Authority);

        Step("viewer", api =>
        {
            Assert.Equal(LibraryStatus.WrongRole, api.Before(harvestKey, _ => LibraryGameChange<uint, uint>.Pass()).Status);
            Assert.Equal(LibraryStatus.WrongRole, api.Override(harvestKey, (r, orig) => orig.Invoke(r)).Status);
        }, LibraryRole.Client);

        Assert.Empty(Faults);
    }

    [Fact]
    public void PublicRegistryFactsTrackWinnersFallbackDisableAndProviderReloadEndToEnd()
    {
        const string reloadId = "orchardreg:api.harvest";
        var providerPkg = GamePackage("orchardreg", provides: [new("api.harvest")]);
        Plan(
            providerPkg,
            GamePackage("alpha", uses: [new("orchardreg", "api.harvest")]),
            GamePackage("beta", uses: [new("orchardreg", "api.harvest")]),
            GamePackage("gamma", uses: [new("orchardreg", "api.harvest")]));

        var key = GameKey<uint, uint>(reloadId);
        LibraryGameSource<uint, uint> sourceV1 = default;
        LibraryBinding<uint, uint> bindV1 = default;
        LibrarySubscription? alphaSubV1 = null;
        var gammaShouldThrow = false;

        var providerV1 = Stage("orchardreg", api => sourceV1 = api.Define(key, req => LibraryAnswer<uint>.Accept(req + 1u)));
        var alpha = Stage("alpha", api =>
        {
            bindV1 = api.Bind(key);
            alphaSubV1 = api.Override(key, (req, _) => LibraryAnswer<uint>.Accept(req + 10u));
        });
        var beta = Stage("beta", api => api.Override(key, (req, _) => LibraryAnswer<uint>.Accept(req + 20u)));
        Stage("gamma", api => api.Override(key, (req, orig) =>
        {
            var inner = orig.Invoke(req + 1u);
            if (gammaShouldThrow) throw new InvalidOperationException("gamma boom");
            return LibraryAnswer<uint>.Accept(inner.TryGetValue(out var v) ? v + 30u : 0u);
        }));
        Publish();

        var reg = Registries.GameFunctions.Find(reloadId);
        var hooks = GameFunctions.Find(reloadId);
        Assert.NotNull(reg);
        Assert.NotNull(hooks);
        Assert.Equal("hooked", reg.State);
        Assert.Equal(3, reg.SubscriberCount);
        Assert.Equal(3, reg.OverrideCount);
        Assert.Equal(1, reg.ConflictCount);
        Assert.Equal(3, hooks.OverrideCount);
        Assert.Equal(1, hooks.ConflictCount);

        var regConflict = Assert.Single(Registries.GameFunctions.Conflicts(), c => c.FunctionId == reloadId);
        Assert.Equal("gamma", regConflict.Winner);
        Assert.Equal(["alpha", "beta"], regConflict.Losers);
        var hooksConflict = Assert.Single(GameFunctions.Conflicts(), c => c.FunctionId == reloadId);
        Assert.Equal("gamma", hooksConflict.Winner);
        Assert.Equal(["alpha", "beta"], hooksConflict.Losers);

        // Fault gamma AFTER original ran -> gamma drops out, beta immediately becomes winner!
        gammaShouldThrow = true;
        Step("orchardreg", api => Assert.Equal(7u, sourceV1.Dispatch(api.World, 5u).Value));
        var afterGammaFault = Assert.Single(Registries.GameFunctions.Conflicts(), c => c.FunctionId == reloadId);
        Assert.Equal("beta", afterGammaFault.Winner);
        Assert.Equal(["alpha"], afterGammaFault.Losers);
        Assert.Equal(2, Registries.GameFunctions.Find(reloadId)!.OverrideCount);

        // Disabling beta removes conflict immediately; alpha is sole override winner
        beta.Mod.Disabled = true;
        Assert.DoesNotContain(Registries.GameFunctions.Conflicts(), c => c.FunctionId == reloadId);
        Assert.Equal(1, Registries.GameFunctions.Find(reloadId)!.OverrideCount);
        Step("orchardreg", api => Assert.Equal(15u, sourceV1.Dispatch(api.World, 5u).Value));

        // Unload v1 and reload v2: stale handles rejected and old Dispose never touches v2
        Assert.Null(providerV1.Close());
        Assert.Null(Registries.GameFunctions.Find(reloadId));
        Assert.Null(GameFunctions.Find(reloadId));
        Assert.Equal(LibraryStatus.StaleGeneration, sourceV1.Status);
        Assert.Equal(LibraryStatus.StaleGeneration, bindV1.Status);
        Assert.Equal(LibraryStatus.StaleGeneration, alphaSubV1!.Status);

        Plan(providerPkg);
        LibraryGameSource<uint, uint> sourceV2 = default;
        Stage("orchardreg", api => sourceV2 = api.Define(key, req => LibraryAnswer<uint>.Accept(req + 100u)));
        Publish();

        // Stale v1 handle disposal and calls cannot affect v2
        alphaSubV1.Dispose();
        Step("alpha", api =>
        {
            var stale = bindV1.TryCall(api.World, 5u);
            Assert.Equal(LibraryStatus.StaleGeneration, stale.Status);
            Assert.Equal(LibraryOutcome.NeverEntered, stale.Outcome);
        });
        Step("orchardreg", api => Assert.Equal(105u, sourceV2.Dispatch(api.World, 5u).Value));

        var v2 = Registries.GameFunctions.Find(reloadId);
        Assert.NotNull(v2);
        Assert.Equal("resolved", v2.State);
        Assert.Equal(0, v2.SubscriberCount);
        Assert.Equal(0, v2.OverrideCount);
        Assert.Equal(0, v2.ConflictCount);
    }
}
